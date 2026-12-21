using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 Reproducer for issue #9447: an instance whose record mounts its OWN (live, non-archived)
/// git repository as a package's source receives the registry's build of that package instead,
/// and the nodes that exist only in the mounted repository go missing. Shape mirrors the report:
/// the mounted repository R1 holds the package (content hash A, a node only in R1); the registry
/// lists the same package id from R2 at a different content hash. The unattended registry lane
/// must leave the mounted source alone: no re-point, no adoption, R1's node survives.
/// Negative control (measured against main): the unbound registry lane calls
/// SyncSourceFollowsPublication.Reconcile, which re-points the _GitSync from R1 to R2 whenever
/// the registry lists R1 for no package and the record was installed from R1 - the re-point
/// clears both commit baselines, so the next import of R2 prunes R1-only nodes and the record
/// then adopts R2's version. This test asserts that does NOT happen, and so fails on main.
/// </summary>
public class AMountedSourceIsLeftToTheRecordTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string MountRepo = "https://github.com/acme/esl-own-source";
    private const string RegistryRepo = "https://github.com/test/plugins-home";
    private const string CommitA = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string HashA = "aaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbb";

    private readonly ReposByUrl repos = new();
    private string space = "";

    private static string UserId => TestUsers.Admin.ObjectId!;

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .AddGitHubSyncTypes()
            .ConfigureServices(services =>
            {
                services.AddGitHubSyncServices();
                return services.AddSingleton<IGitHubRepoClient>(repos);
            });

    private GitHubSyncService Sync => Mesh.ServiceProvider.GetRequiredService<GitHubSyncService>();

    [Fact(Timeout = 300_000)]
    public async Task ARecordThatMountsItsOwnLiveSource_IsLeftAloneByTheRegistryLane()
    {
        var ct = TestContext.Current.CancellationToken;
        space = "Mount" + Guid.NewGuid().ToString("N")[..8];
        repos.Stage(MountRepo, CommitA, Tree("Only in the mounted source"));

        await Armed(MountRepo, ct);
        await Sync.ReimportAtCommit(space, CommitA, UserId).Timeout(TestTimeouts.CrossSilo).Await(ct);
        await ConfigWhen(c => c.LastSyncCommitSha == CommitA, ct);
        await WriteRecord(ct, installedFrom: MountRepo);

        var lines = await UpdatePass(ct);

        Assert.Contains(lines, l => l.Contains("left alone"));
        Assert.DoesNotContain(lines, l => l.Contains("RE-POINTED"));
        var config = await ConfigWhen(_ => true, ct);
        Assert.Equal(MountRepo, config.RepositoryUrl);
        Assert.Equal(CommitA, config.LastSyncCommitSha);
        var record = await RecordWhen(_ => true, ct);
        Assert.Equal("4.22.0", record.Version);
        Assert.Equal(HashA, record.ModuleVersion);
    }

    private PackageManifest Candidate() => new()
    {
        Id = space, Name = space, Kind = PackageKind.NodeRepo, TargetPartition = space, SourceFolder = space,
        Version = "4.23.1", ModuleVersion = HashB, RepositoryUrl = RegistryRepo, Source = "Plugins",
    };

    private Task WriteRecord(CancellationToken ct, string? installedFrom = null) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() => NodeFactory.CreateOrUpdateNode(
                MeshNode.FromPath($"{PackageInstaller.InstalledPartition}/{space}") with
                {
                    NodeType = PackageInstaller.PackageNodeType,
                    Name = space,
                    State = MeshNodeState.Active,
                    Content = new PackageManifest
                    {
                        Id = space, Name = space, Source = "Plugins", TargetPartition = space,
                        Version = "4.22.0", ModuleVersion = HashA, RepositoryUrl = installedFrom,
                        UpdatePolicy = PackageUpdatePolicy.Auto, AutoUpdate = true,
                    },
                }))
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private async Task<IReadOnlyList<string>> UpdatePass(CancellationToken ct)
    {
        var log = new CapturingLogger();
        await PackageUpdateReconciler.ReconcileInstalled(Mesh, new NoSource(), "HEAD", [Candidate()], "test", log)
            .Timeout(TestTimeouts.CrossSilo).Await(ct);
        foreach (var line in log.Lines)
            Output.WriteLine(line);
        return log.Lines;
    }

    private async Task<PackageManifest> RecordWhen(Func<PackageManifest, bool> predicate, CancellationToken ct)
    {
        var records = Mesh.GetWorkspace().GetMeshNodeStream($"{PackageInstaller.InstalledPartition}/{space}")
            .Select(n => n?.ContentAs<PackageManifest>(Mesh.JsonSerializerOptions))
            .Where(r => r is not null)
            .Select(r => r!);
        return await records.Where(predicate).FirstAsync()
            .Timeout(TestTimeouts.Convergence, records.FirstAsync())
            .Timeout(TestTimeouts.CrossSilo)
            .Await(ct);
    }

    private async Task<GitHubSyncConfig> ConfigWhen(Func<GitHubSyncConfig, bool> predicate, CancellationToken ct)
    {
        var configs = Mesh.GetWorkspace().GetMeshNodeStream(GitHubSyncService.ConfigPath(space))
            .Where(n => n is not null && n.ContentAs<GitHubSyncConfig>(Mesh.JsonSerializerOptions) is not null)
            .Select(n => n!.ContentAs<GitHubSyncConfig>(Mesh.JsonSerializerOptions)!);
        return await configs.Where(predicate).FirstAsync()
            .Timeout(TestTimeouts.Convergence, configs.FirstAsync())
            .Timeout(TestTimeouts.CrossSilo)
            .Await(ct);
    }

    private IReadOnlyList<RepoFile> Tree(string note) =>
    [
        new("index.json", """{"nodeType":"Space","name":"Mounted package"}"""),
        new("manifest.lock", $$$"""{"module":"{{{space}}}","moduleVersion":"{{{"aaaaaaaaaaaaaaaa"}}}","files":{}}"""),
        new("Note.json", $$$"""{"$type":"MeshNode","id":"Note","name":"{{{note}}}","nodeType":"Markdown","state":"Active"}"""),
    ];

    private async Task Armed(string repositoryUrl, CancellationToken ct)
    {
        await NodeFactory.CreateNode(new MeshNode(space)
        {
            NodeType = "Space", Name = "Mounted package", State = MeshNodeState.Active, Content = new Space(),
        }).Timeout(TestTimeouts.Convergence).Await(ct);
        var configNode = await Sync
            .SaveConfig(space, repositoryUrl, "main", null, createBranchIfMissing: false, createRepoIfMissing: false)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var credentials = Mesh.ServiceProvider.GetRequiredService<GitHubCredentialService>();
        foreach (var owner in new[] { configNode.CreatedBy, UserId }.Where(o => !string.IsNullOrEmpty(o)).Distinct())
            await credentials
                .Save(owner!, new GitHubToken("ghp_test_token", null, "bearer", "repo", null), "octocat")
                .Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private sealed class NoSource : IPackageSource
    {
        public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
            Observable.Return((IReadOnlyList<PackageManifest>)[]);

        public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Return((IReadOnlyList<PackageFile>)[]);
    }

    /// <summary>The GitHub transport: a staged tree per (repository, commit), and a record of every
    /// fetch. Everything else throws. NOTE: nothing is ever archived here - the mounted source stays live.</summary>
    private sealed class ReposByUrl : IGitHubRepoClient
    {
        private ImmutableDictionary<(string, string), IReadOnlyList<RepoFile>> trees =
            ImmutableDictionary<(string, string), IReadOnlyList<RepoFile>>.Empty;

        public void Stage(string repo, string commit, IReadOnlyList<RepoFile> files)
            => ImmutableInterlocked.Update(ref trees, m => m.SetItem((repo.ToLowerInvariant(), commit), files));

        public IObservable<bool?> IsArchived(string repositoryUrl, string accessToken)
            => Observable.Return<bool?>(false);

        public IObservable<RepoSnapshot> Fetch(string repositoryUrl, string commitish, string? subdirectory, string accessToken)
            => trees.TryGetValue((repositoryUrl.ToLowerInvariant(), commitish), out var files)
                ? Observable.Return(new RepoSnapshot(commitish, [.. files]))
                : Observable.Throw<RepoSnapshot>(new NotSupportedException(
                    $"no tree staged for {repositoryUrl} at '{commitish}'."));

        public IObservable<GitHubPushResult> Push(GitHubPushRequest request) => NotUsed<GitHubPushResult>();
        public IObservable<GitHubBranchResult> CreateBranch(GitHubCreateBranchRequest request) => NotUsed<GitHubBranchResult>();
        public IObservable<GitHubPullRequestInfo> OpenPullRequest(GitHubOpenPullRequestRequest request) => NotUsed<GitHubPullRequestInfo>();
        public IObservable<GitHubPullRequestInfo> GetPullRequestStatus(string repositoryUrl, int number, string accessToken) => NotUsed<GitHubPullRequestInfo>();
        public IObservable<IReadOnlyList<GitHubIssue>> ListIssues(string repositoryUrl, GitHubIssueState? state, string accessToken) => NotUsed<IReadOnlyList<GitHubIssue>>();
        public IObservable<GitHubIssue> GetIssue(string repositoryUrl, int number, string accessToken) => NotUsed<GitHubIssue>();
        public IObservable<GitHubIssue> CreateIssue(GitHubCreateIssueRequest request) => NotUsed<GitHubIssue>();
        public IObservable<GitHubIssueComment> CommentIssue(string repositoryUrl, int number, string body, string accessToken) => NotUsed<GitHubIssueComment>();
        public IObservable<GitHubIssue> SetIssueState(string repositoryUrl, int number, GitHubIssueState state, string accessToken) => NotUsed<GitHubIssue>();
        public IObservable<IReadOnlyList<GitHubPullRequestSummary>> ListPullRequests(string repositoryUrl, PullRequestStatus? state, string accessToken) => NotUsed<IReadOnlyList<GitHubPullRequestSummary>>();
        public IObservable<GitHubPullRequestDetail> GetPullRequestDetail(string repositoryUrl, int number, string accessToken) => NotUsed<GitHubPullRequestDetail>();
        public IObservable<GitHubIssueComment> CommentPullRequest(string repositoryUrl, int number, string body, string accessToken) => NotUsed<GitHubIssueComment>();
        public IObservable<GitHubMergeResult> MergePullRequest(GitHubMergePullRequestRequest request) => NotUsed<GitHubMergeResult>();

        private static IObservable<T> NotUsed<T>() => Observable.Throw<T>(
            new NotSupportedException("AMountedSourceIsLeftToTheRecordTest's repo client answers only Fetch and IsArchived."));
    }
}
