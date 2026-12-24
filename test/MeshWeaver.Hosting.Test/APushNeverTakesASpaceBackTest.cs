using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using MeshWeaver.Utils;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A push never takes a Space back</b> (<c>Doc/Architecture/SourcesSyncOnPush</c>, "A late
/// delivery"). A webhook delivery can be stored and arrive days after its push; importing it at its own
/// commit replaced everything that had landed since, and stayed until the next branch reconcile.
///
/// <para>Every case first brings a Space to <see cref="Held"/>, then delivers ONE push and reads the ref
/// the import asks GitHub for. A case that must fetch nothing ends on a later push that must fetch
/// (<see cref="SentinelSha"/>), never on a fixed window.</para>
/// </summary>
public class APushNeverTakesASpaceBackTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string RepoFullName = "test/push-order";
    private const string RepoUrl = $"https://github.com/{RepoFullName}";

    private const string Oldest = "1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a";
    private const string Held = "2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b";
    private const string Newest = "3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c";

    /// <summary>A commit no history here contains: a rewritten or unrelated one.</summary>
    private const string Unrelated = "4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d";

    /// <summary>A push newer than everything else; its fetch settles a "nothing was fetched" case.</summary>
    private const string SentinelSha = "5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e";

    private readonly RecordingRepoClient repoClient = new();

    /// <summary>The DevLogin user the test base logs in.</summary>
    private static string UserId => TestUsers.Admin.ObjectId!;

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddGitHubSyncTypes()
            .ConfigureServices(services =>
            {
                services.AddGitHubSyncServices();
                // Last registration wins: the recording client replaces the git/Octokit transport.
                services.AddSingleton<IGitHubRepoClient>(repoClient);
                return services;
            });

    private GitHubSyncService Sync => Mesh.ServiceProvider.GetRequiredService<GitHubSyncService>();

    private GitHubCredentialService Credentials =>
        Mesh.ServiceProvider.GetRequiredService<GitHubCredentialService>();

    private GitHubWebhookProcessor Webhooks =>
        Mesh.ServiceProvider.GetRequiredService<GitHubWebhookProcessor>();

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    /// <summary>The defect: a push whose commit the Space already contains imports nothing.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ALatePush_OlderThanWhatTheSpaceHolds_ImportsNothing()
    {
        await SpaceAt(Held, "Late", TestContext.Current.CancellationToken);

        var nothing = NothingFetchedBeforeTheSentinel("the Space already contains the pushed commit");
        (await Deliver(Oldest)).Should().Be(0, "an older push has nothing to bring");
        (await Deliver(SentinelSha)).Should().Be(1, "a newer push still selects the source");
        await nothing;
    }

    /// <summary>The control: a push on top of what the Space holds imports at its own commit — which is
    /// also what a deliberate revert is, a new commit that restores older content.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APushOnTopOfWhatTheSpaceHolds_ImportsAtItsOwnCommit()
    {
        await SpaceAt(Held, "OnTop", TestContext.Current.CancellationToken);
        repoClient.Head = SentinelSha;

        await DeliverAndExpect(Newest, Newest, "it contains the held commit, so it lands as pushed");
    }

    /// <summary>A push that can not be ordered against the held commit is replaced by the branch's current
    /// head: a diverged history, and a comparison that fails.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(Unrelated, false)]
    [InlineData(Oldest, true)]
    public async Task APushThatCannotBeOrdered_ImportsTheBranchsHead(string pushed, bool compareFails)
    {
        await SpaceAt(Held, "Unordered", TestContext.Current.CancellationToken);
        repoClient.CompareFails = compareFails;

        await DeliverAndExpect(pushed, Newest, "the head is right whatever the order of the two commits was");
    }

    /// <summary>A force push may take the branch BACK on purpose: the older commit is then its head.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AForcePushBackToAnOlderCommit_IsFollowed()
    {
        await SpaceAt(Held, "Forced", TestContext.Current.CancellationToken);
        repoClient.Head = Oldest;

        await DeliverAndExpect(Oldest, Oldest, "the branch itself was moved back", forced: true);
    }

    /// <summary>…and a LATE force push is not: the branch has moved on, so its head lands.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ALateForcePush_ImportsTheBranchsHead()
    {
        await SpaceAt(Held, "LateForced", TestContext.Current.CancellationToken);

        await DeliverAndExpect(Oldest, Newest, "the branch no longer points at the forced commit", forced: true);
    }

    /// <summary>No order and no head: nothing is imported, and the branch reconcile asks again.</summary>
    [Fact(Timeout = 120_000)]
    public async Task APushThatCannotBeOrdered_AndNoHead_ImportsNothing()
    {
        await SpaceAt(Held, "NoHead", TestContext.Current.CancellationToken);
        repoClient.Head = "";

        var nothing = NothingFetchedBeforeTheSentinel("neither the order nor the head is known");
        (await Deliver(Unrelated)).Should().Be(0);
        (await Deliver(SentinelSha)).Should().Be(1);
        await nothing;
    }

    /// <summary>A Space moved to another branch: what it held says nothing about the new branch, so the
    /// first push of that branch brings its head — even a commit the old branch contained.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ASpaceSwitchedToAnotherBranch_TakesThatBranchsHead()
    {
        var space = await SpaceAt(Held, "Switched", TestContext.Current.CancellationToken, branch: "feature");
        (await Deliver(Oldest)).Should().Be(0, "a push to main does not concern a Space on another branch");
        await Sync.SaveConfig(space, RepoUrl, "main", null, createBranchIfMissing: false, createRepoIfMissing: false)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        await ConfigReads(space, c => c.Branch == "main");

        await DeliverAndExpect(Oldest, Newest, "the held commit was read from the other branch");
    }

    /// <summary>Two Spaces of one owner at the same commit, one of them pointed at another folder since: its
    /// neighbour's "already newer" does not answer for it, whichever config was written — and so read — last.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASourceWhoseFolderChanged_IsNotSkippedWithItsNeighbour(bool neighbourLast)
    {
        var neighbour = await SpaceAt(Held, "Neighbour", TestContext.Current.CancellationToken);
        var changed = await SpaceAt(Held, "Changed", TestContext.Current.CancellationToken);
        await Folder(changed, "other");
        if (neighbourLast)
        {
            // There and back: the neighbour's configuration is the one it attempted with, written last.
            await Folder(neighbour, "elsewhere");
            await Folder(neighbour, null);
        }

        var head = Fetches(Newest, "what the Space held came from another folder, so the branch's head lands");
        (await Deliver(Oldest)).Should().BeGreaterThan(0);
        await head;

        async Task Folder(string space, string? folder)
        {
            await Sync.SaveConfig(space, RepoUrl, "main", folder,
                    createBranchIfMissing: false, createRepoIfMissing: false)
                .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
            await ConfigReads(space, c => c.Subdirectory == folder);
        }
    }

    /// <summary>An import that NAMES a proven or sealed commit is not a push and still lands on an older one.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnImportAtANamedCommit_MayStillGoBack()
    {
        var space = await SpaceAt(Held, "Named", TestContext.Current.CancellationToken);
        var fetched = Fetches(Oldest, "the caller named that commit");

        await Mesh.UpdateToProvenCommitFromGitHub(space, UserId, commitSha: Oldest)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        (await fetched).Should().Be(Oldest);
    }

    private async Task<string> SpaceAt(
        string sha, string prefix, CancellationToken cancellationToken, string branch = "main")
    {
        var space = await Arrange(prefix, cancellationToken, branch);
        await Mesh.UpdateToProvenCommitFromGitHub(space, UserId, commitSha: sha)
            .Timeout(TestTimeouts.Convergence).Await(cancellationToken);
        await ConfigReads(space, c => c.LastSyncCommitSha == sha);
        return space;
    }

    /// <summary>Waits until the processor's own source — the config QUERY — shows the state.</summary>
    private Task ConfigReads(string space, Func<GitHubSyncConfig, bool> expected)
        => Observable.Interval(50.Milliseconds()).StartWith(0L)
            .SelectMany(_ => MeshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{GitHubSyncService.ConfigPath(space)}"))
                .Take(1))
            .Where(c => c.Items.Any(n =>
                n.ContentAs<GitHubSyncConfig>(Mesh.JsonSerializerOptions) is { } config && expected(config)))
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence * 2)
            .Await(TestContext.Current.CancellationToken);

    private Task<int> Deliver(string sha, bool forced = false)
        => Anonymously(() => Webhooks.Process("push", PushPayload(sha, forced)));

    private async Task DeliverAndExpect(string pushed, string imported, string because, bool forced = false)
    {
        // The FIRST fetch decides: an import of the pushed commit followed by the head is still the defect.
        var first = repoClient.FetchedRefs.Should().Within(TestTimeouts.Convergence * 2).Emit(because);
        (await Deliver(pushed, forced)).Should().Be(1, because);
        (await first).Should().Be(imported, because);
    }

    private Task<string> Fetches(string sha, string because)
        => repoClient.FetchedRefs.Where(r => r == sha)
            .Should().Within(TestTimeouts.Convergence * 2).Emit(because);

    private Task NothingFetchedBeforeTheSentinel(string because)
        => repoClient.FetchedRefs.Where(r => r != SentinelSha)
            .Should().Within(TestTimeouts.Convergence * 2)
            .NotEmitBefore(repoClient.FetchedRefs.Where(r => r == SentinelSha), because,
                TestContext.Current.CancellationToken);

    // ── arrangement ──────────────────────────────────────────────────────────

    private async Task<string> Arrange(
        string prefix, CancellationToken cancellationToken, string branch = "main")
    {
        var space = prefix + Guid.NewGuid().ToString("N")[..8];
        await NodeFactory.CreateNode(new MeshNode(space)
        {
            NodeType = "Space",
            Name = prefix,
            State = MeshNodeState.Active,
            Content = new Space(),
        }).Timeout(TestTimeouts.Convergence).Await(cancellationToken);

        var configNode = await Sync
            .SaveConfig(space, RepoUrl, branch, null,
                createBranchIfMissing: false, createRepoIfMissing: false)
            .Timeout(TestTimeouts.Convergence).Await(cancellationToken);

        // The import authenticates as the sync config's CREATOR — seed the credential for exactly
        // the identity the production path will resolve.
        var syncOwner = configNode.CreatedBy is { Length: > 0 } creator ? creator : UserId;
        await Credentials
            .Save(syncOwner, new GitHubToken("ghp_test_token", null, "bearer", "repo", null), "octocat")
            .Timeout(TestTimeouts.Convergence).Await(cancellationToken);

        // The processor selects from an eventually-consistent QUERY of the configs.
        await Observable.Interval(50.Milliseconds()).StartWith(0L)
            .SelectMany(_ => MeshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{GitHubSyncService.ConfigPath(space)}"))
                .Take(1))
            .Where(c => c.Items.Count > 0)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(cancellationToken);
        return space;
    }

    /// <summary>
    /// 🚨 The webhook request is ANONYMOUS — its authorization is the verified HMAC signature — and the
    /// reconcile runs on a timer with no user. Every ambient identity is dropped so the processor's
    /// own System impersonation is what carries the lookups and the writes.
    /// </summary>
    private async Task<int> Anonymously(Func<IObservable<int>> work)
    {
        var accessService = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        accessService.ClearHostIdentity();
        accessService.SetHostIdentity(null);
        accessService.SetContext(null);
        try
        {
            return await work().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        }
        finally
        {
            accessService.SetHostIdentity(new AccessContext { ObjectId = UserId, Name = TestUsers.Admin.Name });
        }
    }

    private static JsonElement PushPayload(string afterSha, bool forced = false) => JsonDocument.Parse($$"""
        {
          "ref": "refs/heads/main",
          "before": "0123456789abcdef0123456789abcdef01234567",
          "after": "{{afterSha}}",
          "forced": {{(forced ? "true" : "false")}},
          "repository": { "full_name": "{{RepoFullName}}", "default_branch": "main" },
          "commits": [ { "added": ["Page.md"], "modified": [], "removed": [] } ],
          "size": 1
        }
        """).RootElement;

    /// <summary>
    /// The GitHub transport, reduced to the three questions these tests ask: which ref did an import
    /// fetch, what does the branch point at, and does one commit contain another. Everything else throws.
    ///
    /// <para>🚨 <see cref="FetchedRefs"/> is HOT, not replaying: the negative controls assert that NO
    /// fetch follows a step, and a replaying subject would hand them an earlier step's fetch.</para>
    /// </summary>
    private sealed class RecordingRepoClient : IGitHubRepoClient
    {
        private readonly Subject<string> fetched = new();

        /// <summary>Every commitish a fetch asks for, as it happens.</summary>
        public IObservable<string> FetchedRefs => fetched;

        /// <summary>What the branch points at, for the reconcile's ref lookup.</summary>
        public string Head { get; set; } = Newest;

        /// <summary>The branch's history, oldest first; a commit outside it is contained in nothing.</summary>
        public ImmutableList<string> History { get; set; } = [Oldest, Held, Newest, SentinelSha];

        /// <summary>Whether the comparison fails instead of answering.</summary>
        public bool CompareFails { get; set; }

        public IObservable<RepoSnapshot> Fetch(
            string repositoryUrl, string commitish, string? subdirectory, string accessToken)
            // Defer: the fetch is what SUBSCRIBING costs, so it is recorded there.
            => Observable.Defer(() =>
            {
                fetched.OnNext(commitish);
                // One real page at the requested sha, so the import LANDS and records the commit.
                return Observable.Return(new RepoSnapshot(commitish, ImmutableList.Create(
                    new RepoFile("Page.md", "---\nNodeType: Markdown\nName: Page\n---\n\nA page.\n"))));
            });

        public IObservable<string> GetHeadSha(string repositoryUrl, string commitish, string accessToken)
            => Observable.Return(Head);

        public IObservable<bool> IsAncestor(
            string repositoryUrl, string ancestorSha, string descendantRef, string accessToken)
            => Observable.Defer(() => CompareFails
                ? Observable.Throw<bool>(new InvalidOperationException("compare failed"))
                : Observable.Return(History.IndexOf(ancestorSha) is >= 0 and var a
                                    && History.IndexOf(descendantRef) >= a));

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
            new NotSupportedException(
                "APushNeverTakesASpaceBackTest's repo client answers only Fetch, GetHeadSha and IsAncestor."));
    }
}
