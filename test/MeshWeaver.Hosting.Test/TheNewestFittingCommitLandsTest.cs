using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#10258 — when the newest commit of a package needs a newer platform (or its floor is not
/// stamped yet), the import lands the newest OLDER commit whose floor is stamped and met, and never one
/// that does not contain everything this Space has already begun to write. Through the real import on a
/// real mesh; only the GitHub transport and the newer-platform reading are staged.
/// </summary>
public class TheNewestFittingCommitLandsTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string RepoUrl = "https://github.com/test/newest-fitting";
    private const string CommitA = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string CommitB = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const string CommitC = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
    private const string CommitD = "d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4";
    private const string Newer = "4.0.16902";
    private const string Floor = "4.0.16849";

    private const string Running = "4.0.16883";
    private const string TooNew = "4.0.16901";

    private readonly RecordingRepoClient repoClient = new();
    private readonly FakeNewerPlatform newer = new();

    private static string UserId => TestUsers.Admin.ObjectId
        ?? throw new InvalidOperationException("The test admin has no id.");

    private string Space = "";
    private string TypePath => $"{Space}/Widget";
    private string SourcePath => $"{TypePath}/Source/WidgetView";

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddGitHubSyncTypes()
            .ConfigureServices(services =>
            {
                services.AddGitHubSyncServices();
                services.AddSingleton<IGitHubRepoClient>(repoClient);
                return services.AddSingleton<INewerPlatformReading>(newer);
            });

    private GitHubSyncService Sync => Mesh.ServiceProvider.GetRequiredService<GitHubSyncService>();

    private const string CodeA = "class WidgetView { }";
    private const string CodeB = "class WidgetView { int second; }";
    private const string CodeC = "class WidgetView { int third; }";
    private const string CodeD = "class WidgetView { int fourth; }";

    /// <summary>The newest commit is not stamped; the one before it is, and it lands. The verdict about
    /// the newest commit stays on the record, so no trigger reads it again before something changes.</summary>
    [Fact(Timeout = 300_000)]
    public async Task AnOlderStampedCommitLands_WhenTheNewestIsHeld()
    {
        var ct = TestContext.Current.CancellationToken;
        await LandedAtA(ct);
        repoClient.Stage(CommitB, Stamped(CodeB));
        repoClient.Stage(CommitC, Unstamped(CodeC));

        await Import(CommitC, ct);

        (await SourceTextWhen(t => t.Contains(CodeB), ct)).Should().Contain(CodeB, "B is the newest commit whose floor is stamped and met");
        var config = await Config(ct);
        config.LastSyncCommitSha.Should().Be(CommitB);
        config.LastAttemptedCommitSha.Should().Be(CommitC);
        config.LastSyncOutcome.Should().Be(GitHubSyncService.DeclinedOutcome);
        config.LastAttemptDeclinedUnder.Should().NotBeNullOrEmpty("the triggers skip C until its condition changes");
        (config.ModuleVersions?.GetValueOrDefault("Floor")).Should().Be(TreeVersionOf(Stamped(CodeB)), "the Space holds B's tree");

        // Once nothing holds the newest commit any more, it lands as before.
        newer.Set(null);
        await Import(CommitC, ct);
        (await SourceTextWhen(t => t.Contains(CodeC), ct)).Should().Contain(CodeC);
        (await Config(ct)).LastSyncCommitSha.Should().Be(CommitC);
    }

    /// <summary>A stamped commit whose floor the running platform does not meet is passed over.</summary>
    [Fact(Timeout = 300_000)]
    public async Task ACommitThatNeedsANewerPlatform_IsPassedOver()
    {
        var ct = TestContext.Current.CancellationToken;
        await LandedAtA(ct);
        repoClient.Stage(CommitB, Stamped(CodeB));
        repoClient.Stage(CommitC, Stamped(CodeC, floor: TooNew));
        repoClient.Stage(CommitD, Unstamped(CodeD, floor: TooNew));

        await Import(CommitD, ct);

        (await SourceTextWhen(t => t.Contains(CodeB), ct)).Should().Contain(CodeB);
        (await Config(ct)).LastSyncCommitSha.Should().Be(CommitB);
    }

    /// <summary>A commit that cannot be judged is passed over: it hides no older one that fits.</summary>
    [Fact(Timeout = 300_000)]
    public async Task ACommitThatCannotBeJudged_IsPassedOver()
    {
        var ct = TestContext.Current.CancellationToken;
        await LandedAtA(ct);
        repoClient.Stage(CommitB, Stamped(CodeB));
        repoClient.Stage(CommitC, [.. Stamped(CodeC).Where(f => f.Path != "index.json")]);
        repoClient.Stage(CommitD, Unstamped(CodeD));

        await Import(CommitD, ct);

        (await SourceTextWhen(t => t.Contains(CodeB), ct)).Should().Contain(CodeB, "C has no index.json, and B fits");
        (await Config(ct)).LastSyncCommitSha.Should().Be(CommitB);
    }

    /// <summary>GitHub not answering says nothing about a commit: nothing older is taken in its place, and
    /// the next pass searches again.</summary>
    [Fact(Timeout = 300_000)]
    public async Task WhenGitHubDoesNotAnswer_NothingLands_AndTheNextPassSearchesAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await LandedAtA(ct);
        repoClient.Stage(CommitB, Stamped(CodeB));
        repoClient.Stage(CommitC, Stamped(CodeC));
        repoClient.Stage(CommitD, Unstamped(CodeD));
        repoClient.NotAnswering = CommitC;

        await Import(CommitD, ct);

        (await SourceText(ct)).Should().Contain(CodeA, "C may fit, so B is not taken in its place");
        var config = await Config(ct);
        config.LastSyncCommitSha.Should().Be(CommitA);
        config.LastAttemptDeclinedUnder.Should().BeNull("no trigger may skip D as settled");
        config.LastSyncNote.Should().Contain("could not be read", "the record says that the search is still owed");

        repoClient.NotAnswering = null;
        await Import(CommitD, ct);
        (await SourceTextWhen(t => t.Contains(CodeC), ct)).Should().Contain(CodeC);
        config = await Config(ct);
        config.LastSyncCommitSha.Should().Be(CommitC);
        config.LastSyncNote.Should().NotContain("could not be read", "the search got its answer");
    }

    /// <summary>An older commit fits, but its import breaks off: the record says so, and the next pass
    /// tries it again.</summary>
    [Fact(Timeout = 300_000)]
    public async Task WhenTheOlderCommitsImportBreaksOff_TheRecordSaysSo_AndTheNextPassTriesAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await LandedAtA(ct);
        repoClient.Stage(CommitB, Stamped(CodeB));
        repoClient.Stage(CommitC, Unstamped(CodeC));
        repoClient.FetchedOnlyOnce = CommitB;

        await Import(CommitC, ct);

        var config = await Config(ct);
        config.LastSyncCommitSha.Should().Be(CommitA);
        config.LastAttemptDeclinedUnder.Should().BeNull("no trigger may skip C as settled");
        config.LastSyncNote.Should().Contain($"The import of {CommitB[..8]}").And.Contain("did not finish");

        repoClient.FetchedOnlyOnce = null;
        await Import(CommitC, ct);
        (await SourceTextWhen(t => t.Contains(CodeB), ct)).Should().Contain(CodeB);
        config = await Config(ct);
        config.LastSyncCommitSha.Should().Be(CommitB);
        config.LastSyncNote.Should().NotContain("did not finish");
    }

    /// <summary>🚨 Never backwards: a Space that already holds a newer commit keeps it, although an older
    /// stamped commit would fit.</summary>
    [Fact(Timeout = 300_000)]
    public async Task ASpaceThatHoldsANewerCommit_KeepsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await LandedAtA(ct);
        repoClient.Stage(CommitB, Stamped(CodeB));
        repoClient.Stage(CommitC, Unstamped(CodeC));
        newer.Set(null);
        await Import(CommitC, ct);
        (await SourceTextWhen(t => t.Contains(CodeC), ct)).Should().Contain(CodeC);

        newer.Set(Newer);
        repoClient.Stage(CommitD, Unstamped(CodeD));
        await Import(CommitD, ct);

        (await SourceText(ct)).Should().Contain(CodeC, "B is older than what the Space holds");
        (await Config(ct)).LastSyncCommitSha.Should().Be(CommitC);
    }

    /// <summary>🚨 Never backwards, second route: an import of a newer commit that wrote and did not
    /// finish leaves the baseline behind. What it began to write is on the record and counts.</summary>
    [Fact(Timeout = 300_000)]
    public async Task ACommitAnUnfinishedImportBeganToWrite_IsNotReplacedByAnOlderOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await LandedAtA(ct);
        repoClient.Stage(CommitB, Stamped(CodeB));
        repoClient.Stage(CommitC, Unstamped(CodeC));
        repoClient.Stage(CommitD, Unstamped(CodeD));
        await Mesh.GetWorkspace().GetMeshNodeStream(GitHubSyncService.ConfigPath(Space))
            .Update(node => node with
            {
                Content = (node.ContentAs<GitHubSyncConfig>(Mesh.JsonSerializerOptions)
                           ?? throw new InvalidOperationException("The sync config is not readable.")) with
                {
                    LastWriteCommitSha = CommitC,
                },
            }).Timeout(TestTimeouts.Convergence).Await(ct);

        await Import(CommitD, ct);

        (await SourceText(ct)).Should().Contain(CodeA, "nothing older than C may be written any more");
        (await Config(ct)).LastSyncCommitSha.Should().Be(CommitA);
    }

    /// <summary>A package with a compiled module waits: its sources must not run ahead of its module,
    /// of which the registry serves only the newest version.</summary>
    [Fact(Timeout = 300_000)]
    public async Task APackageWithACompiledModule_Waits()
    {
        var ct = TestContext.Current.CancellationToken;
        await LandedAtA(ct);
        repoClient.Stage(CommitB, Stamped(CodeB, module: "Some.Module"));
        repoClient.Stage(CommitC, Unstamped(CodeC, module: "Some.Module"));

        await Import(CommitC, ct);

        (await SourceText(ct)).Should().Contain(CodeA);
        (await Config(ct)).LastSyncCommitSha.Should().Be(CommitA);
    }

    private async Task LandedAtA(CancellationToken ct)
    {
        Space = "Fitting" + Guid.NewGuid().ToString("N")[..8];
        await Armed(ct);
        newer.Set(Newer);
        repoClient.Stage(CommitA, Stamped(CodeA));
        await Import(CommitA, ct);
        (await SourceTextWhen(t => t.Contains(CodeA), ct)).Should().Contain(CodeA);
        (await Config(ct)).LastSyncCommitSha.Should().Be(CommitA);
    }

    private async Task Import(string commit, CancellationToken ct)
    {
        attemptedFrom = DateTimeOffset.UtcNow;
        await Sync.ReimportAtCommit(Space, commit, UserId).Timeout(TestTimeouts.CrossSilo).Await(ct);
        attempted = commit;
    }

    private string attempted = "";
    private DateTimeOffset attemptedFrom;

    /// <summary>The record the last <see cref="Import"/> left. The read answers from a copy that can still
    /// be the previous one just after the write, and a second import of the same commit leaves the same
    /// commit there, so the time of the attempt decides.</summary>
    private Task<GitHubSyncConfig> Config(CancellationToken ct)
        => ConfigWhenOrCurrent(c => c.LastAttemptedCommitSha == attempted && c.LastSyncAttemptAt >= attemptedFrom, ct);

    private static IReadOnlyList<RepoFile> Stamped(string code, string floor = Floor, string? module = null)
        => Tree(code, StampOf(code, floor, module), floor, module);

    private static IReadOnlyList<RepoFile> Unstamped(string code, string floor = Floor, string? module = null)
        => Tree(code, "stamped-for-other-content", floor, module);

    private static string TreeVersionOf(IReadOnlyList<RepoFile> tree)
        => ModuleSyncDecision.Read(tree).Single().EffectiveVersion
           ?? throw new InvalidOperationException("The staged tree states no version.");

    private static string StampOf(string code, string floor, string? module)
        => ModuleFloorWitness.ContentHash(
            Tree(code, "unused", floor, module)
                .Where(f => f.Path != ModuleFloorWitness.FileName)
                .Select(f => (f.Path, Encoding.UTF8.GetBytes(f.Content))),
            Manifest)
           ?? throw new InvalidOperationException("The staged tree has no content hash.");

    private const string Manifest =
        """{"module":"Floor","moduleVersion":"0000000000000000","files":{"Floor/index.json":"recomputed"}}""";

    private static IReadOnlyList<RepoFile> Tree(string code, string witnessHash, string floor, string? module) =>
    [
        new("index.json",
            $$$"""{"nodeType":"Space","name":"Newest-fitting space","content":{"minMeshVersion":"{{{floor}}}"{{{(module is null ? "" : $",\"module\":\"{module}\"")}}}}}"""),
        new("manifest.lock", Manifest),
        new(ModuleFloorWitness.FileName,
            $$$"""{"schema":"mw-mesh-floor/1","contentHash":"{{{witnessHash}}}","verifiedOn":"4.0.16849"}"""),
        new("Widget.json",
            """
            {"$type":"MeshNode","id":"Widget","name":"Widget","nodeType":"NodeType","state":"Active",
             "content":{"$type":"NodeTypeDefinition","description":"newest-fitting fixture"}}
            """),
        new("Widget/Source/WidgetView.cs",
            $"""
            // <meshweaver>
            // Id: WidgetView
            // DisplayName: Widget View
            // </meshweaver>

            {code}
            """),
    ];

    private async Task Armed(CancellationToken ct)
    {
        await NodeFactory.CreateNode(new MeshNode(Space)
        {
            NodeType = "Space",
            Name = "Newest-fitting space",
            State = MeshNodeState.Active,
            Content = new Space(),
        }).Timeout(TestTimeouts.Convergence).Await(ct);
        var configNode = await Sync
            .SaveConfig(Space, RepoUrl, "main", null, createBranchIfMissing: false, createRepoIfMissing: false)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var credentials = Mesh.ServiceProvider.GetRequiredService<GitHubCredentialService>();
        foreach (var owner in new[] { configNode.CreatedBy, UserId }.Where(o => !string.IsNullOrEmpty(o)).Distinct())
            await credentials
                .Save(owner!, new GitHubToken("ghp_test_token", null, "bearer", "repo", null), "octocat")
                .Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private async Task<GitHubSyncConfig> ConfigWhenOrCurrent(Func<GitHubSyncConfig, bool> predicate, CancellationToken ct)
    {
        var configs = Mesh.GetWorkspace().GetMeshNodeStream(GitHubSyncService.ConfigPath(Space))
            .Select(n => n?.ContentAs<GitHubSyncConfig>(Mesh.JsonSerializerOptions))
            .OfType<GitHubSyncConfig>();
        return await configs.Where(predicate).FirstAsync()
            .Timeout(TestTimeouts.Convergence, configs.FirstAsync())
            .Timeout(TestTimeouts.CrossSilo)
            .Await(ct);
    }

    private Task<string> SourceText(CancellationToken ct) => SourceTextWhen(_ => true, ct);

    private async Task<string> SourceTextWhen(Func<string, bool> predicate, CancellationToken ct)
        => await Mesh.GetWorkspace().GetMeshNodeStream(SourcePath)
            .Select(n => n?.ContentAs<CodeConfiguration>(Mesh.JsonSerializerOptions)?.Code)
            .OfType<string>()
            .Where(code => code.Length > 0 && predicate(code))
            .FirstAsync()
            .Timeout(TestTimeouts.CrossSilo)
            .Await(ct);

    /// <summary>The newer-platform reading, set by the test.</summary>
    private sealed class FakeNewerPlatform : INewerPlatformReading
    {
        private readonly BehaviorSubject<string?> current = new(null);

        public string? RunningPlatform => Running;

        public void Set(string? version) => current.OnNext(version);

        public IObservable<string?> NewerPlatform(IMessageHub hub) => current.Take(1);
    }

    /// <summary>The GitHub transport, serving a staged tree per commit. Everything else throws, so a
    /// future caller is told rather than served a fake answer.</summary>
    private sealed class RecordingRepoClient : IGitHubRepoClient
    {
        private ImmutableDictionary<string, IReadOnlyList<RepoFile>> trees =
            ImmutableDictionary<string, IReadOnlyList<RepoFile>>.Empty;

        /// <summary>The staged commits, oldest first: one straight line of history.</summary>
        private ImmutableList<string> history = [];

        /// <summary>The commit whose files GitHub does not answer for now, or null.</summary>
        public string? NotAnswering { get; set; }

        /// <summary>The commit whose tree is served once, for the search, and not again for the import.</summary>
        public string? FetchedOnlyOnce { get; set; }

        private int fetchesOfIt;

        public void Stage(string commit, IReadOnlyList<RepoFile> files)
        {
            ImmutableInterlocked.Update(ref trees, map => map.SetItem(commit, files));
            ImmutableInterlocked.Update(ref history, list => list.Add(commit));
        }

        public IObservable<IReadOnlyList<string>> ListCommitsTouching(
            string repositoryUrl, string filePath, string headSha, string accessToken)
            => Observable.Return<IReadOnlyList<string>>(
                [.. history.Take(history.IndexOf(headSha) + 1).Reverse()]);

        public IObservable<bool> IsAncestor(
            string repositoryUrl, string ancestorSha, string descendantRef, string accessToken)
            => Observable.Return(history.IndexOf(ancestorSha) is >= 0 and var a
                                 && a <= history.IndexOf(descendantRef));

        public IObservable<string> GetFileText(
            string repositoryUrl, string filePath, string commitish, string accessToken)
            => commitish == NotAnswering
                ? Observable.Throw<string>(new GitHubRateLimitExceededException(
                    System.Net.HttpStatusCode.Forbidden, "API rate limit exceeded"))
                : trees[commitish].SingleOrDefault(f => f.Path == filePath) is { } file
                    ? Observable.Return(file.Content)
                    : Observable.Throw<string>(new GitHubNotFoundException());

        public IObservable<RepoSnapshot> Fetch(
            string repositoryUrl, string commitish, string? subdirectory, string accessToken)
            => commitish == FetchedOnlyOnce && Interlocked.Increment(ref fetchesOfIt) > 1
                ? Observable.Throw<RepoSnapshot>(new System.Net.Http.HttpRequestException("connection reset"))
                : trees.TryGetValue(commitish, out var files)
                ? Observable.Return(new RepoSnapshot(commitish, [.. files]))
                : Observable.Throw<RepoSnapshot>(new NotSupportedException(
                    $"TheNewestFittingCommitLandsTest staged no tree for '{commitish}'."));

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
                "TheNewestFittingCommitLandsTest's repo client answers only reads."));
    }
}
