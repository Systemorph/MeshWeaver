using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A starting process installs a package at its source's configured ref, and moments later its
/// <see cref="PluginUpdateWatcher"/> replays the last recorded green build, an EARLIER commit. The content
/// differs, so the watcher used to install the older release over the newer one, and the safety net, which
/// re-reads that same build, left it there (MeshWeaver#10317). Here the production watcher runs over a
/// configured source whose repository holds one release per commit.
/// </summary>
public class AnUnattendedUpdateNeverGoesBackTest(ITestOutputHelper output)
    : MeshWeaver.Hosting.Monolith.TestBase.MonolithMeshTestBase(output)
{
    private const string Package = "Guided";
    private const string RecordPath = $"{PackageInstaller.InstalledPartition}/{Package}";
    private const string Repository = "https://github.com/acme/packages";
    private const string Origin = "github.com/acme/packages";
    private const string Older = "4.1.6";
    private const string Newer = "4.1.7";
    private const string Newest = "4.1.8";

    private readonly Repo repo = new();
    private readonly Tracking tracking = new();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddPluginCatalog()
        .AddGitHubSyncTypes()
        .ConfigureServices(services => services
            .AddSingleton<IGitHubRepoClient>(repo)
            .AddSingleton<IPartitionSourceTracking>(tracking)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["PluginCatalog:Sources:0:Name"] = "Plugins",
                    ["PluginCatalog:Sources:0:RepoPath"] = Repository,
                    ["PluginCatalog:Sources:0:Ref"] = "main",
                }).Build()));

    /// <summary>No sync source keeps the partition; <see cref="BeforeTheInstall"/> runs once, between a pass's
    /// decision and its install.</summary>
    private sealed class Tracking : IPartitionSourceTracking
    {
        private Func<IObservable<Unit>>? before;

        public Func<IObservable<Unit>>? BeforeTheInstall { set => before = value; }

        public IObservable<bool> IsTracked(string partition) => Observable.Defer(() =>
            Interlocked.Exchange(ref before, null) is { } act ? act().Select(_ => false) : Observable.Return(false));
    }

    /// <summary>A repository with one release of the package at each ref.</summary>
    private sealed class Repo : IGitHubRepoClient
    {
        private ImmutableDictionary<string, (string? Version, string Text)> refs =
            ImmutableDictionary<string, (string? Version, string Text)>.Empty;

        /// <summary>Puts a release at <paramref name="gitRef"/>; its content and hash are its text's.</summary>
        public void Put(string gitRef, string? version, string? text = null) =>
            refs = refs.SetItem(gitRef, (version, text ?? $"text of {version}"));

        public IObservable<RepoSnapshot> Fetch(
            string repositoryUrl, string commitish, string? subdirectory, string accessToken)
        {
            if (!refs.TryGetValue(commitish, out var release))
                return Observable.Return(new RepoSnapshot($"commit-{commitish}", []));
            var (version, text) = release;
            var index = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["$type"] = "MeshNode", ["id"] = Package, ["namespace"] = "", ["name"] = Package,
                ["nodeType"] = "Space", ["content"] = new Dictionary<string, object> { ["$type"] = "Space" },
            });
            var guide = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["$type"] = "MeshNode", ["id"] = "Guide", ["namespace"] = Package, ["name"] = text,
                ["nodeType"] = "Markdown",
                ["content"] = new Dictionary<string, object> { ["$type"] = "MarkdownContent", ["content"] = text },
            });
            var manifest = new Dictionary<string, object>
            {
                ["module"] = Package, ["moduleVersion"] = $"hash of {text}",
                ["files"] = new Dictionary<string, string>
                {
                    [$"{Package}/index.json"] = "index", [$"{Package}/Guide.json"] = $"guide {text}",
                },
            };
            if (version is not null)
                manifest["version"] = version;
            return Observable.Return(new RepoSnapshot($"commit-{commitish}",
            [
                new RepoFile($"{Package}/index.json", index),
                new RepoFile($"{Package}/Guide.json", guide),
                new RepoFile($"{Package}/manifest.lock", JsonSerializer.Serialize(manifest)),
            ]));
        }

        private static IObservable<T> NotUsed<T>() =>
            Observable.Throw<T>(new NotSupportedException("this repository only answers Fetch"));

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
    }

    private Task<T> AsSystem<T>(Func<IObservable<T>> run, CancellationToken ct) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(run)
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private IPackageSource Source(string? origin = Origin) =>
        InstallOrigin.Bind(new NodeRepoPackageSource(repo.Fetch, Repository), origin);

    /// <summary>The one install funnel: the boot install (no intent) or a person's click.</summary>
    private IObservable<InstallResult> InstallAt(string gitRef, string? intent = null, string? origin = Origin)
    {
        var source = Source(origin);
        return source.ListPackages(gitRef).Take(1).SelectMany(listed => CatalogLayoutAreas.InstallOrUpdate(
            Mesh, source, gitRef, Assert.Single(listed) with { WriteIntent = intent }, NullLogger.Instance));
    }

    private int ownWrites;

    private async Task Change(Func<PackageManifest, PackageManifest> change, CancellationToken ct)
    {
        ownWrites++;
        await AsSystem(() => Mesh.GetMeshNodeStream(RecordPath).Update<PackageManifest>(change).Take(1), ct);
    }

    /// <summary>The record and the package's page once every write before this call is in the store; the
    /// version counts out this test's own writes.</summary>
    private async Task<(long Version, PackageManifest Record, string? Page)> Stored(CancellationToken ct)
    {
        var mark = $"mark {ownWrites + 1}";
        await Change(r => r with { Description = mark }, ct);
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var (version, record) = await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Select(_ => storage.Read(RecordPath, Mesh.JsonSerializerOptions).Take(1)).Concat()
            .OfType<MeshNode>()
            .Select(n => (n.Version, Record: n.ContentAs<PackageManifest>(Mesh.JsonSerializerOptions)))
            .Where(read => read.Record?.Description == mark)
            .Take(1).Timeout(TestTimeouts.Convergence).Await(ct);
        var page = await storage.Read($"{Package}/Guide", Mesh.JsonSerializerOptions)
            .Take(1).Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.NotNull(record);
        return (version - ownWrites, record, page?.Name);
    }

    private static void Holds((long Version, PackageManifest Record, string? Page) at, string version, string? text = null)
    {
        Assert.Equal(version, at.Record.ReleasedVersion);
        Assert.Equal(text ?? $"text of {version}", at.Page);
        Assert.Equal($"hash of {at.Page}", at.Record.ModuleVersion);
    }

    /// <summary>What the webhook records when the repository's build at <paramref name="gitRef"/> is green.</summary>
    private async Task GreenBuild(string gitRef, CancellationToken ct)
    {
        var path = BuildCompletion.PathFor("acme", "packages");
        var node = MeshNode.FromPath(path) with
        {
            NodeType = BuildCompletion.NodeType, Name = "build", State = MeshNodeState.Active,
            Content = new BuildCompletion { RepositoryUrl = Repository, HeadSha = gitRef, Branch = "main" },
        };
        var response = await AsSystem(() => NodeFactory.CreateOrUpdateNode(node).Take(1), ct);
        Assert.NotNull(response);
    }

    private PluginUpdateWatcher Watcher => Mesh.ServiceProvider.GetRequiredService<PluginUpdateWatcher>();

    /// <summary>One safety-net pass; it runs behind every pass a green build queued before it.</summary>
    private Task SafetyNet(CancellationToken ct) => Watcher.ReconcileNow().Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>The start of a process: installed at the source's tip, the last green build older.</summary>
    private async Task<(long Version, PackageManifest Record, string? Page)> Started(CancellationToken ct, string? installed = Newer)
    {
        repo.Put("older", Older);
        repo.Put("tip", installed);
        await AsSystem(() => InstallAt("tip"), ct);
        await Change(r => r with { UpdatePolicy = PackageUpdatePolicy.Auto, AutoUpdate = true }, ct);
        Watcher.Start();
        return await Stored(ct);
    }

    /// <summary>The measured case, then every later pass, then the builds that follow.</summary>
    [Fact(Timeout = 180_000)]
    public async Task AReplayedOlderBuild_IsSkipped_SaidOnce_AndTheNextNewerBuildIsTaken()
    {
        var ct = TestContext.Current.CancellationToken;
        Holds(await Started(ct), Newer);

        await GreenBuild("older", ct);
        await SafetyNet(ct);
        var skipped = await Stored(ct);
        Holds(skipped, Newer);
        Assert.Contains(Older, skipped.Record.OlderListingSkipped);
        Assert.Contains(Newer, skipped.Record.OlderListingSkipped);

        for (var pass = 0; pass < 3; pass++)
            await SafetyNet(ct);
        var later = await Stored(ct);
        Assert.Equal(skipped.Version, later.Version);
        Assert.Equal(skipped.Record.OlderListingSkipped, later.Record.OlderListingSkipped);

        // The build of what is installed turns green: nothing to do.
        await GreenBuild("tip", ct);
        await SafetyNet(ct);
        Assert.Equal(skipped.Version, (await Stored(ct)).Version);

        repo.Put("next", Newest);
        await GreenBuild("next", ct);
        await SafetyNet(ct);
        var next = await Stored(ct);
        Holds(next, Newest);
        Assert.Null(next.Record.OlderListingSkipped);
    }

    /// <summary>A person's install of an older version, and a source configured to an older branch, are taken.
    /// The first is also how a version that does not load is rolled back: no lane goes back by itself.</summary>
    [Theory(Timeout = 180_000)]
    [InlineData(PackageRecordWriteIntent.Person)]
    [InlineData(null)]
    public async Task ADeliberateStepBack_IsTaken(string? intent)
    {
        var ct = TestContext.Current.CancellationToken;
        await Started(ct);
        await GreenBuild("older", ct);
        await SafetyNet(ct);

        await AsSystem(() => InstallAt("older", intent), ct);

        var back = await Stored(ct);
        Holds(back, Older);
        Assert.Null(back.Record.OlderListingSkipped);
        // The pass at the same build agrees with it.
        await SafetyNet(ct);
        Assert.Equal(back.Version, (await Stored(ct)).Version);
    }

    /// <summary>The registry pass: an older listing is refused while the repository the package came from is
    /// still watched, and taken once the operator has moved the package to another source.</summary>
    [Theory(Timeout = 180_000)]
    [InlineData(Origin, Newer)]
    [InlineData("github.com/acme/abandoned", Older)]
    public async Task AnotherSourcesOlderListing_IsTakenOnlyWhenTheFormerSourceIsGone(string installedFrom, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await Started(ct);
        await Change(r => r with { Origin = installedFrom }, ct);
        var registry = Source("registry:https://registry.example.com");
        var listed = await registry.ListPackages("older").Take(1).Timeout(TestTimeouts.Convergence).Await(ct);

        await AsSystem(() => PackageUpdateReconciler.ReconcileInstalled(
            Mesh, registry, "older", listed, "test", NullLogger.Instance), ct);

        Holds(await Stored(ct), expected);
    }

    /// <summary>The number does not say which is older: the content decides, as before.</summary>
    [Theory(Timeout = 180_000)]
    [InlineData(Newer, Newer)]
    [InlineData(Newer, null)]
    [InlineData(null, Older)]
    [InlineData(Newer, "nightly")]
    public async Task EqualOrUnreadableVersions_AreDecidedByContent(string? installed, string? built)
    {
        var ct = TestContext.Current.CancellationToken;
        await Started(ct, installed);
        repo.Put("rebuilt", built, "other text");

        await GreenBuild("rebuilt", ct);
        await SafetyNet(ct);

        var taken = await Stored(ct);
        Assert.Equal("other text", taken.Page);
        Assert.Equal("hash of other text", taken.Record.ModuleVersion);
        Assert.Null(taken.Record.OlderListingSkipped);
    }

    /// <summary>A pass decided on an update, and before it installs, the boot install lands a newer version.</summary>
    [Fact(Timeout = 180_000)]
    public async Task AnUpdateOvertakenBeforeItsInstall_DoesNotReplaceTheNewerOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await Started(ct);
        repo.Put("next", Newest);
        repo.Put("tip", "4.1.9");
        tracking.BeforeTheInstall = () => InstallAt("tip").Select(_ => Unit.Default);

        await GreenBuild("next", ct);
        await SafetyNet(ct);

        Holds(await Stored(ct), "4.1.9");
    }

    /// <summary>A package set to remind is not offered an older version as an update.</summary>
    [Fact(Timeout = 180_000)]
    public async Task AnOlderBuild_IsNotOfferedAsAnUpdate()
    {
        var ct = TestContext.Current.CancellationToken;
        await Started(ct);
        // Stamped as an administrator's choice: PackageAutoUpdateMigration moves an unstamped one to Auto at boot.
        await Change(r => r with
        {
            UpdatePolicy = PackageUpdatePolicy.Notify, AutoUpdate = false, UpdatePolicySetAt = DateTimeOffset.UtcNow,
        }, ct);

        await GreenBuild("older", ct);
        await SafetyNet(ct);

        var after = await Stored(ct);
        Holds(after, Newer);
        Assert.Null(after.Record.NotifiedModuleVersion);
        Assert.NotNull(after.Record.OlderListingSkipped);
    }

    /// <summary>
    /// A record whose source is gone may go back, and "gone" is only known once every watched repository has been
    /// read: before that, a pass must not take a catalog's repository for one nobody watches any more.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task UntilTheWatchedRepositoriesAreRead_NoSourceCountsAsGone()
    {
        var ct = TestContext.Current.CancellationToken;
        const string gone = "https://github.com/acme/gone";
        using var starting = new PluginUpdateWatcher(Mesh);
        Assert.True(starting.MayWatch(gone));

        starting.Start();

        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Where(_ => !starting.MayWatch(gone))
            .Take(1).Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.True(starting.MayWatch(Origin));
    }

    /// <summary>A failed read of the catalog nodes is asked again after a wait, and the answer completes the set.</summary>
    [Fact(Timeout = 180_000)]
    public async Task AFailedReadOfTheCatalogs_IsRetriedAfterAWait()
    {
        var ct = TestContext.Current.CancellationToken;
        const string gone = "github.com/acme/gone";
        var reads = 0;
        var waits = new ConcurrentQueue<int>();
        using var starting = new PluginUpdateWatcher(Mesh)
        {
            ReadCatalogs = () => Interlocked.Increment(ref reads) <= 2
                ? Observable.Throw<IReadOnlyList<MeshNode>>(new InvalidOperationException("the catalogs cannot be read"))
                : Observable.Return<IReadOnlyList<MeshNode>>([]),
            CatalogRetryDelay = retry =>
            {
                waits.Enqueue(retry);
                return TimeSpan.FromMilliseconds(200);
            },
        };

        starting.Start();
        Assert.Equal(1, Volatile.Read(ref reads));
        Assert.True(starting.MayWatch(gone));

        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Where(_ => !starting.MayWatch(gone))
            .Take(1).Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.Equal(3, Volatile.Read(ref reads));
        Assert.Equal([1, 2], waits);
        Assert.True(starting.MayWatch(Origin));
    }

    /// <summary>The waits grow and stay bounded, however long the read keeps failing.</summary>
    [Fact]
    public void TheWaitBetweenCatalogReads_GrowsToHalfAnHour()
    {
        using var watcher = new PluginUpdateWatcher(Mesh);
        Assert.Equal(TimeSpan.FromSeconds(30), watcher.CatalogRetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(60), watcher.CatalogRetryDelay(2));
        Assert.Equal(TimeSpan.FromMinutes(30), watcher.CatalogRetryDelay(8));
        Assert.Equal(TimeSpan.FromMinutes(30), watcher.CatalogRetryDelay(int.MaxValue));
    }

    /// <summary>The test host starts the hosted watcher and these tests start it again: a green build is still
    /// one reaction.</summary>
    [Fact(Timeout = 180_000)]
    public async Task StartingTwice_ReactsToAGreenBuildOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var log = new Said();
        using var twice = new PluginUpdateWatcher(Mesh, log);
        twice.Start();
        twice.Start();

        await GreenBuild("first", ct);
        await log.Until("built green at first", ct);
        await GreenBuild("second", ct);
        await log.Until("built green at second", ct);

        Assert.Equal(1, log.Count("built green at first"));
        Assert.Equal(1, log.Count("built green at second"));
    }

    private sealed class Said : ILogger<PluginUpdateWatcher>
    {
        private readonly ConcurrentQueue<string> lines = new();

        public int Count(string text) => lines.Count(line => line.Contains(text, StringComparison.Ordinal));

        public Task Until(string text, CancellationToken ct) => Observable.Interval(TimeSpan.FromMilliseconds(20))
            .StartWith(0L).Where(_ => Count(text) > 0).Take(1).Timeout(TestTimeouts.Convergence).Await(ct);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Enqueue(formatter(state, exception));
    }

    /// <summary>A listing without a released version names only its series, which is no older release.</summary>
    [Fact]
    public void ASeriesWithoutARelease_IsNotOlderThanTheInstalledRelease()
    {
        var installed = new PackageManifest { Id = Package, Version = "4.1.0", ReleasedVersion = Newer };
        Assert.False(PackageHoldAuthority.StepsBack(installed, new PackageManifest { Id = Package, Version = "4.1.0" }));
        Assert.True(PackageHoldAuthority.StepsBack(installed, new PackageManifest { Id = Package, Version = "4.0.0" }));
        Assert.True(PackageHoldAuthority.StepsBack(installed, new PackageManifest { Id = Package, Version = "4.1.0", ReleasedVersion = Older }));
        Assert.False(PackageHoldAuthority.StepsBack(installed, new PackageManifest { Id = Package, Version = "4.1.0", ReleasedVersion = Newest }));
        // A series is the lowest version in it, so a release below the series of a record without one is older.
        var seriesOnly = new PackageManifest { Id = Package, Version = "5.0.0" };
        Assert.True(PackageHoldAuthority.StepsBack(seriesOnly, new PackageManifest { Id = Package, Version = "4.19.0", ReleasedVersion = "4.19.9" }));
        Assert.False(PackageHoldAuthority.StepsBack(seriesOnly, new PackageManifest { Id = Package, Version = "5.0.0", ReleasedVersion = "5.0.3" }));
    }
}
