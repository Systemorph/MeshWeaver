using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Reactive.Assertions;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>The pull-request operations of a GitSynced Space (create branch, open the draft pull
/// request, merge, mirror issues) are authorized by the click and executed as System — the same
/// trigger as commit, update and check.</b> MeshWeaver#8928 / #8926.
///
/// <para><b>What happened.</b> A space author opened a pull-request draft and pressed Submit. The
/// activity was refused: <c>OpenPullRequestOnGitHub</c> created <c>{space}/_Activity/{id}</c> as the
/// CALLER. A Space whose sync names a repository is system-owned, so no real principal holds write
/// there, and the create was denied for everyone except System — a platform admin included, although
/// the refusal text of the sibling operations says "ask a platform admin".</para>
///
/// <para><b>What is measured.</b> Each operation, triggered by the platform admin on a synced Space,
/// answers an activity path under that Space instead of an access refusal (against the pre-fix code
/// it is refused). A signed-in user with no rights on the Space and no platform role is still refused
/// and nothing is written, and a Space with no sync config is still refused before anything runs.
/// Whether a person-authored Space should keep commit authority is a separate owner decision
/// (#8926) that this does not change.</para>
/// </summary>
public class AGitHubPullRequestOperationRunsAsSystemTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string RepoUrl = "https://github.com/test/pr-operations-as-system";

    private readonly FetchOnlyRepoClient repoClient = new();

    /// <summary>The DevLogin user of the test base — a platform admin.</summary>
    private static string AdminId => TestUsers.Admin.ObjectId!;

    /// <summary>A signed-in user with no grant on the Space and no platform role.</summary>
    private const string OutsiderId = "PrOperationsOutsider";

    /// <inheritdoc />
    /// <remarks>ConfigureMeshBase, not base.ConfigureMesh: the latter grants Public→Admin on every
    /// default partition, which would make the outsider an administrator and the refusal fact vacuous.
    /// The admin's own grant is the DevLogin root Admin, as on a dev mesh.</remarks>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder)
            .AddMeshNodes(TestUsers.DevLoginAdminAccess())
            .AddGitHubSyncTypes()
            .ConfigureServices(services =>
            {
                services.AddGitHubSyncServices();
                return services.AddSingleton<IGitHubRepoClient>(repoClient);
            });

    private GitHubSyncService Sync => Mesh.ServiceProvider.GetRequiredService<GitHubSyncService>();

    private GitHubCredentialService Credentials =>
        Mesh.ServiceProvider.GetRequiredService<GitHubCredentialService>();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();

    /// <summary>The four pull-request operations, by name, as the GUI calls them.</summary>
    public static TheoryData<string> Operations => new() { "branch", "open", "merge", "issues" };

    private IObservable<string> Run(string operation, string space, string userId, Action<string> onCreated)
        => operation switch
        {
            "branch" => Mesh.CreateBranchOnGitHub(space, "feature/x", "main", userId, onCreated),
            "open" => Mesh.OpenPullRequestOnGitHub(space, $"{space}/_PullRequest/draft", userId, onCreated),
            "merge" => Mesh.MergePullRequestOnGitHub(space, 1, GitHubMergeMethod.Merge, userId, onCreated),
            "issues" => Mesh.SyncIssuesFromGitHub(space, userId, onActivityCreated: onCreated),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Operations))]
    public async Task APlatformAdmin_RunsTheOperation_OnASyncedSpace(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var space = await SyncedSpace("PrOps", ct);

        var outcome = await Trigger(AdminId, onCreated => Run(operation, space, AdminId, onCreated), ct);

        outcome.Error.Should().BeNull(
            $"a platform admin may run '{operation}' on a synced Space: the click authorizes and System "
            + "executes, as for commit — the caller-identity create of the activity is what was refused");
        outcome.ActivityPath.Should().StartWith($"{space}/_Activity/");
        outcome.CreatedCallbacks.Should().Equal([outcome.ActivityPath!]);

        // Let the run end (it fails at the stub transport) so teardown waits on nothing.
        var log = await Mesh.GetWorkspace().GetMeshNodeStream(outcome.ActivityPath!)
            .Select(n => n?.ContentAs<ActivityLog>(Mesh.JsonSerializerOptions))
            .Where(l => l is not null && l.Status != ActivityStatus.Running)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(ct);
        Output.WriteLine($"{operation} activity ended {log!.Status}");
    }

    [Fact(Timeout = 120_000)]
    public async Task ThePremise_TheAdminIsAPlatformAdmin_AndTheOutsiderHoldsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var space = await SyncedSpace("PrOpsPremise", ct);
        (await Mesh.IsGlobalAdmin(AdminId).Take(1).Timeout(TestTimeouts.Convergence).Await(ct))
            .Should().BeTrue("the admin facts rest on the DevLogin user being a platform admin");
        (await Mesh.IsGlobalAdmin(OutsiderId).Take(1).Timeout(TestTimeouts.Convergence).Await(ct))
            .Should().BeFalse("the refusal facts rest on the outsider holding no platform role");
        (await Mesh.CheckPermission(space, OutsiderId, Permission.Read).Take(1)
                .Timeout(TestTimeouts.Convergence).Await(ct))
            .Should().BeFalse($"the outsider holds no grant on '{space}'");
    }

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Operations))]
    public async Task AUserWithoutRights_IsRefused_AndNothingIsWritten(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var space = await SyncedSpace("PrOpsDenied", ct);

        var outcome = await Trigger(OutsiderId, onCreated => Run(operation, space, OutsiderId, onCreated), ct);

        outcome.Error.Should().BeOfType<UnauthorizedAccessException>(
            $"a user with no grant on '{space}' and no platform role must not get '{operation}' run as System");
        outcome.CreatedCallbacks.Should().BeEmpty();
        await AssertNoActivity(space, ct);
    }

    [Theory(Timeout = 120_000)]
    [MemberData(nameof(Operations))]
    public async Task ASpaceWithNoSyncConfig_IsRefused_AndNothingIsWritten(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var space = await CreateSpace("PrOpsUnsynced", ct);

        var outcome = await Trigger(AdminId, onCreated => Run(operation, space, AdminId, onCreated), ct);

        outcome.Error.Should().BeOfType<InvalidOperationException>(
            "the System elevation rests on the target being a synced Space (#4933)");
        outcome.Error!.Message.Should().Contain($"'{space}'");
        outcome.CreatedCallbacks.Should().BeEmpty();
        await AssertNoActivity(space, ct);
    }

    private sealed record TriggerOutcome(
        string? ActivityPath, Exception? Error, ImmutableList<string> CreatedCallbacks);

    private async Task<TriggerOutcome> Trigger(
        string userId, Func<Action<string>, IObservable<string>> operation, CancellationToken cancellationToken)
    {
        var created = ImmutableList<string>.Empty;
        void OnCreated(string path) => ImmutableInterlocked.Update(ref created, list => list.Add(path));

        Task<(string? Path, Exception? Error)> answered;
        using (Access.SwitchAccessContext(new AccessContext { ObjectId = userId, Name = userId }))
            answered = operation(OnCreated)
                .Take(1)
                .Select(path => ((string?)path, (Exception?)null))
                .Catch((Exception ex) => Observable.Return(((string?)null, (Exception?)ex)))
                .Timeout(TestTimeouts.CrossSilo)
                .Await(cancellationToken);
        var (activityPath, error) = await answered;
        Output.WriteLine(error is null
            ? $"activity: {activityPath}"
            : $"refused: {error.GetType().Name}: {error.Message}");
        return new TriggerOutcome(activityPath, error, created);
    }

    private async Task AssertNoActivity(string space, CancellationToken cancellationToken)
    {
        var children = await Storage.ListChildPaths($"{space}/_Activity")
            .Take(1)
            .Timeout(TestTimeouts.Convergence)
            .Await(cancellationToken);
        children.NodePaths.Should().BeEmpty($"a refused trigger writes nothing under '{space}/_Activity'");
    }

    private async Task<string> CreateSpace(string prefix, CancellationToken cancellationToken)
    {
        var space = prefix + Guid.NewGuid().ToString("N")[..8];
        await NodeFactory.CreateNode(new MeshNode(space)
        {
            NodeType = "Space",
            Name = "Pull-request operations space",
            State = MeshNodeState.Active,
            Content = new Space(),
        }).Timeout(TestTimeouts.Convergence).Await(cancellationToken);
        return space;
    }

    private async Task<string> SyncedSpace(string prefix, CancellationToken cancellationToken)
    {
        var space = await CreateSpace(prefix, cancellationToken);
        var configNode = await Sync
            .SaveConfig(space, RepoUrl, "main", null,
                createBranchIfMissing: false, createRepoIfMissing: false)
            .Timeout(TestTimeouts.Convergence).Await(cancellationToken);

        foreach (var owner in new[] { configNode.CreatedBy, AdminId }
                     .Where(o => !string.IsNullOrEmpty(o)).Distinct())
            await Credentials
                .Save(owner!, new GitHubToken("ghp_test_token", null, "bearer", "repo", null), "octocat")
                .Timeout(TestTimeouts.Convergence).Await(cancellationToken);
        return space;
    }

    /// <summary>The GitHub transport, reduced to the one call the control's import makes. Everything
    /// else throws.</summary>
    private sealed class FetchOnlyRepoClient : IGitHubRepoClient
    {
        private ImmutableList<string> requested = ImmutableList<string>.Empty;

        /// <summary>Every commitish a fetch has asked for, in order.</summary>
        public ImmutableList<string> Requested => requested;

        public IObservable<RepoSnapshot> Fetch(
            string repositoryUrl, string commitish, string? subdirectory, string accessToken)
        {
            ImmutableInterlocked.Update(ref requested, list => list.Add(commitish));
            return Observable.Return(new RepoSnapshot(commitish, Array.Empty<RepoFile>()));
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

        private static IObservable<T> NotUsed<T>() => Observable.Throw<T>(
            new NotSupportedException("AGitHubPullRequestOperationRunsAsSystemTest's repo client answers only Fetch."));
    }
}
