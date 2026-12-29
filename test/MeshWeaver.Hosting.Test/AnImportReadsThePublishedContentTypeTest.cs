using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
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
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// An import reads a file against the content type its NodeType PUBLISHES, not against an older
/// build this process still holds (MeshWeaver#10438). A release reaches the process's registry only
/// when an instance activates here, so on a process where none did, a file using a property the new
/// build added was refused although the type had been compiled long before.
///
/// <para>Two real builds of one type, no hub of it activated in between: the registry holds the
/// first, the record names the second.</para>
/// </summary>
public class AnImportReadsThePublishedContentTypeTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string RepoUrl = "https://github.com/test/published-type";
    private const string HeadSha = "10438abc0000000000000000000000000000abcd";
    private static readonly TimeSpan PerTypeBudget = TimeSpan.FromMinutes(3);

    private readonly SnapshotRepoClient repoClient = new();
    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];
    private string TypeId => $"Page{suffix}";
    private string TypePath => $"{TestPartition}/{TypeId}";
    private string ContentTypeName => $"PageContent{suffix}";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddGitHubSyncTypes()
        .ConfigureServices(services =>
        {
            services.AddGitHubSyncServices();
            services.AddSingleton<IGitHubRepoClient>(repoClient);
            return services.AddSingleton<ContentTypeOnDemandRegistration>();
        });

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();
    private IMeshContentTypeRegistry Registry => Mesh.ServiceProvider.GetRequiredService<IMeshContentTypeRegistry>();
    private ContentTypeOnDemandRegistration OnDemand =>
        Mesh.ServiceProvider.GetRequiredService<ContentTypeOnDemandRegistration>();
    private GitHubSyncService Sync => Mesh.ServiceProvider.GetRequiredService<GitHubSyncService>();
    private GitHubCredentialService Credentials => Mesh.ServiceProvider.GetRequiredService<GitHubCredentialService>();
    private static string UserId => TestUsers.Admin.ObjectId!;

    /// <summary>The added property is imported; a property no build has is still refused.</summary>
    [Fact(Timeout = 480_000)]
    public async Task APropertyTheNewBuildAdded_IsImported_AndAnUnknownOneIsStillRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        // Something here still uses the first build, as a node read earlier or a hub bound to it does
        // on a portal. Without a user the runtime collects it, and the registry then holds no build.
        var inUse = await HoldTheOldBuildWhileTheRecordNamesTheNew(ct);
        var space = await ArmedSpace(ct);
        Registry.TryResolveByNodeType(TypePath, out var before).Should().BeTrue();
        before.Should().BeSameAs(inUse, "CONTROL: the import starts with the first build registered");

        repoClient.Files = [PageFile("\"heroImage\":\"hero.png\"")];
        var imported = await Import(space, ct);
        imported.Exception.Should().BeNull(
            "the published build has the property: " + imported.Exception?.Message);
        (await ContentOf($"{space}/Home", ct)).GetProperty("heroImage").GetString().Should().Be("hero.png");

        repoClient.Files = [PageFile("\"heroImag\":\"typo.png\"")];
        var refused = await Import(space, ct);
        refused.Exception.Should().NotBeNull("no build of the type has this property");
        refused.Exception!.Message.Should().Contain("heroImag");
        GC.KeepAlive(inUse);
    }

    private RepoFile PageFile(string member) => new("Home.json",
        $$$"""{"id":"Home","nodeType":"{{{TypePath}}}","content":{"$type":"{{{ContentTypeName}}}","label":"x",{{{member}}} }}""");

    private Task<System.Reactive.Notification<StaticRepoImportResult>> Import(string space, CancellationToken ct) =>
        Sync.ReimportAtCommit(space, HeadSha, UserId).Materialize().FirstAsync()
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private async Task<Type> HoldTheOldBuildWhileTheRecordNamesTheNew(CancellationToken ct)
    {
        await MeshService.CreateNode(new MeshNode(TypeId, TestPartition)
        {
            NodeType = MeshNode.NodeTypePath, Name = TypeId, State = MeshNodeState.Active,
            Content = new NodeTypeDefinition { Configuration = $"config => config.WithContentType<{ContentTypeName}>()" },
        }).Timeout(TestTimeouts.Convergence).Await(ct);
        await MeshService.CreateNode(new MeshNode("Main", $"{TypePath}/Source")
        {
            NodeType = "Code", State = MeshNodeState.Active, Content = Source(""),
        }).Timeout(TestTimeouts.Convergence).Await(ct);

        var first = await Bake(null, ct);
        (await OnDemand.EnsureRegistered(Mesh, TypePath).Timeout(PerTypeBudget).Await(ct))
            .Status.Should().Be(ContentTypeRegistrationStatus.Registered);
        Registry.TryResolveByNodeType(TypePath, out var held).Should().BeTrue();

        await Mesh.GetWorkspace().GetMeshNodeStream($"{TypePath}/Source/Main")
            .Update(node => node with { Content = Source("public string? HeroImage { get; init; }") })
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        var second = await Bake(first, ct);
        second.Should().NotBe(first);

        Registry.TryResolveByNodeType(TypePath, out var current).Should().BeTrue();
        current.Should().BeSameAs(held);
        held.GetProperty("HeroImage").Should().BeNull(
            "CONTROL: a release alone does not reach the registry, so this process holds the first build");
        return held;
    }

    private CodeConfiguration Source(string added) => new()
    {
        Language = "csharp",
        Code = $"public record {ContentTypeName} {{ public string? Label {{ get; init; }} {added} }}",
    };

    private async Task<DynamicTypePreWarmer.DynamicTypes> Enumerate(
        Func<NodeTypeDefinition, bool> state, string because, CancellationToken cancellationToken)
        => await Observable.Interval(200.Milliseconds()).StartWith(0L)
            .SelectMany(_ => MeshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{TypePath}").AsSystem())
                .Take(1))
            .Select(change => DynamicTypePreWarmer.DynamicTypesOf(change.Items, Mesh.JsonSerializerOptions, null))
            .Where(types => types.Definitions.TryGetValue(TypePath, out var d) && d is not null && state(d))
            .FirstAsync()
            .Should().Within(TestTimeouts.Convergence).Emit(because, cancellationToken);

    /// <summary>Bakes the type the way the gated sweep does — a direct compile, no hub activation.</summary>
    private async Task<string> Bake(string? previousMvid, CancellationToken cancellationToken)
    {
        var enumerated = await Enumerate(_ => true, "the sweep enumerates the type", cancellationToken);
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var sets = await NodeTypeBatchBake
            .ResolveSources(MeshService, access, enumerated.Definitions, [TypePath], null)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the batched discovery pass must establish the source set", cancellationToken);
        var outcome = await NodeTypeBatchBake
            .BakeOne(Mesh, enumerated.Nodes[TypePath], sets.TryGetValue(TypePath, out var set) ? set : [],
                PerTypeBudget, null)
            .Should().Within(PerTypeBudget + TimeSpan.FromMinutes(1))
            .Emit("BakeOne always reaches exactly one outcome", cancellationToken);
        outcome.Status.Should().Be(PreWarmStatus.Compiled, outcome.Detail ?? "(no detail)");
        var built = await Enumerate(
            d => !string.IsNullOrEmpty(d.LatestAssemblyMvid) && d.LatestAssemblyMvid != previousMvid,
            "the bake's build stamp lands on the NodeType record", cancellationToken);
        return built.Definitions[TypePath]!.LatestAssemblyMvid!;
    }

    /// <summary>The stored node's content as JSON, read from the authoritative node stream (the
    /// import has completed, so the node exists).</summary>
    private async Task<JsonElement> ContentOf(string path, CancellationToken ct)
    {
        var node = await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n?.Content is not null)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(ct);
        var json = JsonSerializer.Serialize(node!.Content, Mesh.JsonSerializerOptions);
        Output.WriteLine($"{path}: {json}");
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private async Task<string> ArmedSpace(CancellationToken ct)
    {
        var space = "Import" + Guid.NewGuid().ToString("N")[..8];
        await NodeFactory.CreateNode(new MeshNode(space)
        {
            NodeType = "Space",
            Name = "Import target",
            State = MeshNodeState.Active,
            Content = new Space(),
        }).Timeout(TestTimeouts.Convergence).Await(ct);

        var configNode = await Sync
            .SaveConfig(space, RepoUrl, "main", null,
                createBranchIfMissing: false, createRepoIfMissing: false)
            .Timeout(TestTimeouts.Convergence).Await(ct);

        var syncOwner = configNode.CreatedBy is { Length: > 0 } creator ? creator : UserId;
        await Credentials
            .Save(syncOwner, new GitHubToken("ghp_test_token", null, "bearer", "repo", null), "octocat")
            .Timeout(TestTimeouts.Convergence).Await(ct);
        return space;
    }

    /// <summary>The transport reduced to Fetch: it serves the files the test sets.</summary>
    private sealed class SnapshotRepoClient : IGitHubRepoClient
    {
        public IReadOnlyList<RepoFile> Files { get; set; } = Array.Empty<RepoFile>();

        public IObservable<RepoSnapshot> Fetch(
            string repositoryUrl, string commitish, string? subdirectory, string accessToken)
            => Observable.Return(new RepoSnapshot(commitish, Files));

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
            string repositoryUrl, int number, string accessToken)
            => NotUsed<GitHubPullRequestDetail>();
        public IObservable<GitHubIssueComment> CommentPullRequest(
            string repositoryUrl, int number, string body, string accessToken)
            => NotUsed<GitHubIssueComment>();
        public IObservable<GitHubMergeResult> MergePullRequest(GitHubMergePullRequestRequest request)
            => NotUsed<GitHubMergeResult>();

        private static IObservable<T> NotUsed<T>() => Observable.Throw<T>(
            new NotSupportedException("this test's transport answers only Fetch"));
    }
}
