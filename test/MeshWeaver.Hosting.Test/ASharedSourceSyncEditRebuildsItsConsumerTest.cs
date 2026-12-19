using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 The GitSync update channel for a SHARED-SOURCE-ONLY edit, end to end (MeshWeaver#9256). The type
/// <c>{Space}/App/Run</c> owns no source of its own; it declares <c>shared=@{Space}/App/Source</c>.
/// Commit B changes ONLY <c>App/Source/code.cs</c>. The sync must route that one written path into
/// <c>ReleaseAffectedNodeTypes</c> (GitHubSyncService, the "recompile what the sync changed" step), whose
/// closure names the <c>shared=</c> consumer, so the consumer's record names a NEW build — Ok and not
/// dirty — without anyone calling the release by hand.
///
/// <para>Scenario 13 of <c>MeshWeaver.Updates.Test</c> (<c>SharedSourceUpdateTest</c>) proves the closure
/// when the release is called DIRECTLY; scenario 14 drives the package installer. Neither proves the
/// GitSync import routes a shared-source-only edit into the release: a regression there (the written
/// paths missing the shared Code node, or the release step skipped) would leave every consumer on its
/// stale build while both stay green. The repo client answers the compare between the two staged trees,
/// so the import at B is diff-scoped and writes the shared file alone — asserted, so the type node itself
/// being rewritten can never be what makes this pass.</para>
/// </summary>
public class ASharedSourceSyncEditRebuildsItsConsumerTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string RepoUrl = "https://github.com/test/shared-source-sync";
    private const string CommitA = "5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a";
    private const string CommitB = "6b6b6b6b6b6b6b6b6b6b6b6b6b6b6b6b6b6b6b6b";

    private static readonly TimeSpan Step = TimeSpan.FromSeconds(90);

    private readonly StagedRepoClient repoClient = new();

    private static string UserId => TestUsers.Admin.ObjectId
        ?? throw new InvalidOperationException("the test admin carries no object id");

    private string Space = "";
    private string TypePath => $"{Space}/App/Run";
    private string SharedPath => $"{Space}/App/Source/code";

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddGitHubSyncTypes()
            .ConfigureServices(services =>
            {
                services.AddGitHubSyncServices();
                return services.AddSingleton<IGitHubRepoClient>(repoClient);
            });

    private GitHubSyncService Sync => Mesh.ServiceProvider.GetRequiredService<GitHubSyncService>();

    [Fact(Timeout = 300_000)]
    public async Task ASharedSourceOnlyCommit_RebuildsTheSharedConsumer_ThroughTheSync()
    {
        var ct = TestContext.Current.CancellationToken;
        Space = "SharedSync" + Guid.NewGuid().ToString("N")[..8];
        repoClient.Stage(CommitA, Tree("N"));
        repoClient.Stage(CommitB, Tree("N1"));

        await Armed(ct);
        await Sync.ReimportAtCommit(Space, CommitA, UserId).Timeout(TestTimeouts.CrossSilo).Await(ct);

        // Build N: the import at A wrote the type and its shared source, and the same release step
        // compiles it. (The test identity holds no Update on a synced space, so it cannot request a
        // release itself — and must not be granted one.)
        var n = await DefinitionWhere(
            d => d.CompilationStatus == CompilationStatus.Ok && !string.IsNullOrEmpty(d.LatestAssemblyPath),
            "the sync of commit A must compile build N from the shared source", ct);
        Output.WriteLine($"build N: {n.LatestAssemblyPath}");

        // ── commit B: ONLY the shared source moved ──
        var atB = await Sync.ReimportAtCommit(Space, CommitB, UserId).Timeout(TestTimeouts.CrossSilo).Await(ct);
        Output.WriteLine($"import at B wrote: {string.Join(", ", atB.WrittenPaths)}; pruned: {string.Join(", ", atB.PrunedPaths)}");
        atB.WrittenPaths.Should().Contain(SharedPath, "commit B changes the shared source");
        atB.WrittenPaths.Should().NotContain(TypePath,
            "the consumer itself is untouched at B — only the shared= edge can reach it");

        var n1 = await DefinitionWhere(
            d => d.CompilationStatus == CompilationStatus.Ok
                 && !d.IsDirty
                 && !string.IsNullOrEmpty(d.LatestAssemblyPath)
                 && !string.Equals(d.LatestAssemblyPath, n.LatestAssemblyPath, StringComparison.Ordinal),
            "the sync of a shared-source-only commit must release the shared= consumer into a NEW build", ct);
        Output.WriteLine($"build N1: {n1.LatestAssemblyPath}");
    }

    private Task<NodeTypeDefinition> DefinitionWhere(
        Func<NodeTypeDefinition, bool> predicate, string because, CancellationToken ct)
        => Mesh.GetWorkspace().GetMeshNodeStream(TypePath)
            .Select(node => node?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions))
            .OfType<NodeTypeDefinition>()
            .Where(predicate)
            .Take(1)
            .Should().Within(Step).Emit(because, cancellationToken: ct);

    private static string Code(string marker) => $$"""
        // <meshweaver>
        // Id: code
        // DisplayName: code
        // </meshweaver>

        public static class SharedSyncProbe
        {
            public const string Marker = "MARKER_{{marker}}";
        }
        """;

    private IReadOnlyList<RepoFile> Tree(string marker) =>
    [
        new("index.json", """{"nodeType":"Space","name":"Shared-source sync space","content":{}}"""),
        new("App.json",
            """{"$type":"MeshNode","id":"App","name":"App","nodeType":"Markdown","content":{"$type":"MarkdownContent","content":"# app"}}"""),
        new("App/Source/code.cs", Code(marker)),
        new("App/Run.json",
            $$$"""
            {"$type":"MeshNode","id":"Run","name":"Run","nodeType":"NodeType","state":"Active",
             "content":{"$type":"NodeTypeDefinition","description":"shared-source sync probe",
                        "sources":["namespace:Source scope:subtree","shared=@{{{Space}}}/App/Source"]}}
            """),
    ];

    private async Task Armed(CancellationToken ct)
    {
        await NodeFactory.CreateNode(new MeshNode(Space)
        {
            NodeType = "Space",
            Name = "Shared-source sync space",
            State = MeshNodeState.Active,
            Content = new Space(),
        }).Timeout(TestTimeouts.Convergence).Await(ct);
        var configNode = await Sync
            .SaveConfig(Space, RepoUrl, "main", null, createBranchIfMissing: false, createRepoIfMissing: false)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var credentials = Mesh.ServiceProvider.GetRequiredService<GitHubCredentialService>();
        foreach (var owner in new[] { configNode.CreatedBy, UserId }.OfType<string>().Where(o => o.Length > 0).Distinct())
            await credentials
                .Save(owner, new GitHubToken("ghp_test_token", null, "bearer", "repo", null), "octocat")
                .Timeout(TestTimeouts.Convergence).Await(ct);
    }

    /// <summary>The GitHub transport: a staged tree per commit and the compare between two staged trees,
    /// answered as GitHub does (so the import at B is diff-scoped). Everything else throws.</summary>
    private sealed class StagedRepoClient : IGitHubRepoClient
    {
        private ImmutableDictionary<string, IReadOnlyList<RepoFile>> trees =
            ImmutableDictionary<string, IReadOnlyList<RepoFile>>.Empty;

        public void Stage(string commit, IReadOnlyList<RepoFile> files)
            => ImmutableInterlocked.Update(ref trees, map => map.SetItem(commit, files));

        public IObservable<RepoSnapshot> Fetch(
            string repositoryUrl, string commitish, string? subdirectory, string accessToken)
            => trees.TryGetValue(commitish, out var files)
                ? Observable.Return(new RepoSnapshot(commitish, [.. files]))
                : Observable.Throw<RepoSnapshot>(new NotSupportedException(
                    $"ASharedSourceSyncEditRebuildsItsConsumerTest staged no tree for '{commitish}'."));

        public IObservable<IReadOnlyList<string>?> GetChangedPaths(
            string repositoryUrl, string baseSha, string headSha, string? subdirectory, string accessToken)
        {
            if (!trees.TryGetValue(baseSha, out var before) || !trees.TryGetValue(headSha, out var after))
                return Observable.Return<IReadOnlyList<string>?>(null);
            var was = before.ToDictionary(f => f.Path, f => f.Content, StringComparer.Ordinal);
            var now = after.ToDictionary(f => f.Path, f => f.Content, StringComparer.Ordinal);
            IReadOnlyList<string> changed = was.Keys.Union(now.Keys)
                .Where(path => was.GetValueOrDefault(path) != now.GetValueOrDefault(path))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
            return Observable.Return<IReadOnlyList<string>?>(changed);
        }

        public IObservable<GitHubPushResult> Push(GitHubPushRequest request) => NotUsed<GitHubPushResult>();

        public IObservable<GitHubBranchResult> CreateBranch(GitHubCreateBranchRequest request)
            => NotUsed<GitHubBranchResult>();

        public IObservable<GitHubPullRequestInfo> OpenPullRequest(GitHubOpenPullRequestRequest request)
            => NotUsed<GitHubPullRequestInfo>();

        public IObservable<GitHubPullRequestInfo> GetPullRequestStatus(
            string repositoryUrl, int number, string accessToken) => NotUsed<GitHubPullRequestInfo>();

        public IObservable<IReadOnlyList<GitHubIssue>> ListIssues(
            string repositoryUrl, GitHubIssueState? state, string accessToken)
            => NotUsed<IReadOnlyList<GitHubIssue>>();

        public IObservable<GitHubIssue> GetIssue(string repositoryUrl, int number, string accessToken)
            => NotUsed<GitHubIssue>();

        public IObservable<GitHubIssue> CreateIssue(GitHubCreateIssueRequest request) => NotUsed<GitHubIssue>();

        public IObservable<GitHubIssueComment> CommentIssue(
            string repositoryUrl, int number, string body, string accessToken)
            => NotUsed<GitHubIssueComment>();

        public IObservable<GitHubIssue> SetIssueState(
            string repositoryUrl, int number, GitHubIssueState state, string accessToken)
            => NotUsed<GitHubIssue>();

        public IObservable<IReadOnlyList<GitHubPullRequestSummary>> ListPullRequests(
            string repositoryUrl, PullRequestStatus? state, string accessToken)
            => NotUsed<IReadOnlyList<GitHubPullRequestSummary>>();

        public IObservable<GitHubPullRequestDetail> GetPullRequestDetail(
            string repositoryUrl, int number, string accessToken) => NotUsed<GitHubPullRequestDetail>();

        public IObservable<GitHubIssueComment> CommentPullRequest(
            string repositoryUrl, int number, string body, string accessToken)
            => NotUsed<GitHubIssueComment>();

        public IObservable<GitHubMergeResult> MergePullRequest(GitHubMergePullRequestRequest request)
            => NotUsed<GitHubMergeResult>();

        private static IObservable<T> NotUsed<T>() => Observable.Throw<T>(new NotSupportedException(
            "ASharedSourceSyncEditRebuildsItsConsumerTest's repo client answers only Fetch and GetChangedPaths."));
    }
}
