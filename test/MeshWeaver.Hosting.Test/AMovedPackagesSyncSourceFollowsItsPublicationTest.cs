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
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The rule of <see cref="SyncSourceFollowsPublication"/>, pure — every arm. Measured shape: on the
/// company instance <c>Crm/_GitSync</c> still named the archived repository Crm had left, while the
/// registry published Crm from the plugins repository; the update lane held every newer Crm forever.
/// </summary>
public class SyncSourceFollowsPublicationRuleTest
{
    private const string Old = "https://github.com/test/old-home";
    private const string New = "https://github.com/test/new-home";
    private const string Fork = "https://github.com/acme/new-home-fork";

    private static PackageManifest Candidate(string? repo = New, string? folder = "Crm") => new()
    {
        Id = "Crm", Version = "4.3.0", ModuleVersion = "b", RepositoryUrl = repo, SourceFolder = folder,
    };

    private static PackageManifest Record(string? repo = null) => new()
    {
        Id = "Crm", Version = "4.2.0", ModuleVersion = "a", RepositoryUrl = repo,
    };

    private static GitHubSyncConfig Sync(string url, string? subdirectory = null) => new()
    {
        RepositoryUrl = url, Subdirectory = subdirectory, Branch = "main",
        LastSyncCommitSha = "1111", LastAttemptedCommitSha = "1111",
        Direction = SyncDirection.ImportOnly, Ignore = ["*.tmp"],
    };

    private static readonly IReadOnlySet<string> ListsNewOnly =
        SyncSourceFollowsPublication.ListedRepositories([Candidate()]);

    [Fact]
    public void AnArchivedFormerHome_IsRepointedToThePublication()
    {
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(), Sync(Old), ListsNewOnly, syncRepositoryArchived: true);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.Repoint, d.Outcome);
        Assert.Equal(New, d.RepositoryUrl);
        Assert.Equal("Crm", d.Subdirectory);
        Assert.Contains("archived", d.Reason);
    }

    [Fact]
    public void ARecordInstalledFromTheOldHome_IsEvidenceEnough_WithoutGitHub()
    {
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(Old), Sync(Old), ListsNewOnly, syncRepositoryArchived: null);
        Assert.True(d.Repoints);
        Assert.Contains("installed from test/old-home", d.Reason);
    }

    [Fact]
    public void AnUnrelatedCustomSource_IsLeftAlone()
    {
        // Live (not archived) and never the package's publication: somebody's own source.
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(New), Sync("https://github.com/acme/crm-custom"),
            ListsNewOnly, syncRepositoryArchived: false);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.LeftUnrelatedSource, d.Outcome);
        Assert.Contains("Store/Provision", d.Reason);

        var unknown = SyncSourceFollowsPublication.Decide(Candidate(), Record(), Sync("https://github.com/acme/crm-custom"),
            ListsNewOnly, syncRepositoryArchived: null);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.LeftUnrelatedSource, unknown.Outcome);
    }

    [Fact]
    public void AForkTheRegistryAlsoLists_IsNeverTouched_EvenWithEveryOtherSignal()
    {
        var listing = SyncSourceFollowsPublication.ListedRepositories(
            [Candidate(), new PackageManifest { Id = "Other", RepositoryUrl = Fork }]);
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(Fork), Sync(Fork, "Crm"), listing, syncRepositoryArchived: true);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.LeftListedSource, d.Outcome);
    }

    [Fact]
    public void ThePublicationsOwnRepositoryAtAnotherFolder_IsAListedSource_AndLeftAlone()
    {
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(New), Sync(New, "Elsewhere"), ListsNewOnly, true);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.LeftListedSource, d.Outcome);
    }

    [Fact]
    public void ASourceThatAlreadyFollows_IsIdempotent()
    {
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(Old), Sync(New + ".git", "Crm/"), ListsNewOnly, true);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.AlreadyFollows, d.Outcome);
    }

    [Fact]
    public void NoPublicationRepository_OrNoImportingSource_DecidesNothing()
    {
        Assert.Equal(SyncSourceFollowsPublication.Outcome.NotApplicable,
            SyncSourceFollowsPublication.Decide(Candidate(repo: null), Record(Old), Sync(Old), ListsNewOnly, true).Outcome);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.NotApplicable,
            SyncSourceFollowsPublication.Decide(Candidate(), Record(Old), null, ListsNewOnly, true).Outcome);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.NotApplicable,
            SyncSourceFollowsPublication.Decide(Candidate(), Record(Old),
                Sync(Old) with { Direction = SyncDirection.ExportOnly }, ListsNewOnly, true).Outcome);
    }

    [Fact]
    public void ATwoWaySource_IsNeverMovedUnattended()
    {
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(Old), Sync(Old) with { TwoWay = true }, ListsNewOnly, true);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.LeftTwoWaySource, d.Outcome);
    }

    [Fact]
    public void AnUnidentifiableSourceUrl_IsLeftAlone_AndSaysSo()
    {
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(Old), Sync("not-a-repository"), ListsNewOnly, true);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.LeftUnidentifiedSource, d.Outcome);
        Assert.Contains("could not be identified", d.Reason);
        Assert.DoesNotContain("registry also lists", d.Reason);
    }

    [Fact]
    public void ARepointWritesRepositoryAndFolder_ClearsTheOldBaselines_AndKeepsEverythingElse()
    {
        var current = Sync(Old);
        var d = SyncSourceFollowsPublication.Decide(Candidate(), Record(Old), current, ListsNewOnly, null);
        var after = SyncSourceFollowsPublication.Repointed(current, d);
        Assert.Equal(New, after.RepositoryUrl);
        Assert.Equal("Crm", after.Subdirectory);
        Assert.Null(after.LastSyncCommitSha);
        Assert.Null(after.LastAttemptedCommitSha);
        Assert.Equal("main", after.Branch);
        Assert.Equal(SyncDirection.ImportOnly, after.Direction);
        Assert.Equal(["*.tmp"], after.Ignore!);
    }
}

/// <summary>
/// 🚨 End to end through the real GitSync import and the real unattended update lane: a package whose
/// <c>_GitSync</c> still names the ARCHIVED repository it moved away from is re-pointed to the
/// repository the registry publishes it from, the next import lands the newer version, and the
/// install record then adopts it. A custom source with no such evidence is left exactly as it is.
/// Negative control (measured): without the re-point the record stays at 4.2.0 and the config at the
/// old repository — the hold that kept Crm at 4.2 on the company instance.
/// </summary>
public class AMovedPackagesSyncSourceFollowsItsPublicationTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string OldRepo = "https://github.com/test/archived-home";
    private const string NewRepo = "https://github.com/test/plugins-home";
    private const string CustomRepo = "https://github.com/acme/custom-home";
    private const string CommitA = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string CommitB = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const string HashA = "aaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbb";
    private const string RunningPlatform = "4.0.14827";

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
                // The company instance's shape on 2026-12-03: platform 4.0.14827. The existing tests'
                // candidates declare no floor, so only the floor-held test below is affected.
                services.AddSingleton(new RunningPlatformVersionOverride(RunningPlatform));
                return services.AddSingleton<IGitHubRepoClient>(repos);
            });

    private GitHubSyncService Sync => Mesh.ServiceProvider.GetRequiredService<GitHubSyncService>();

    [Fact(Timeout = 300_000)]
    public async Task APackageMovedOffAnArchivedRepository_IsRepointed_AndThenUpdatesToTheNewerVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        space = "Moved" + Guid.NewGuid().ToString("N")[..8];
        repos.Stage(OldRepo, CommitA, Tree("Note A", HashA));
        repos.Stage(NewRepo, CommitB, Tree("Note B", HashB));
        repos.Archive(OldRepo);

        await Armed(OldRepo, ct);
        await Sync.ReimportAtCommit(space, CommitA, UserId).Timeout(TestTimeouts.CrossSilo).Await(ct);
        await ConfigWhen(c => c.LastSyncCommitSha == CommitA, ct);
        await WriteRecord(ct);

        // ── a pass that reads one repository's listing (a bound pass) cannot establish rule 3: no write ──
        var bound = await SyncSourceFollowsPublication.Reconcile(Mesh, Candidate(), await Record(ct), null, null)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.Equal(SyncSourceFollowsPublication.Outcome.NotApplicable, bound.Outcome);
        Assert.Equal(OldRepo, (await ConfigWhen(_ => true, ct)).RepositoryUrl);

        // ── the unattended update lane: the sync source names the archived old home ──
        var first = await UpdatePass(ct);
        var repointed = await ConfigWhen(c => c.RepositoryUrl == NewRepo, ct);
        Assert.Equal(space, repointed.Subdirectory);
        Assert.Null(repointed.LastSyncCommitSha);
        Assert.Contains(first, l => l.Contains("RE-POINTED") && l.Contains("archived"));
        Assert.Equal("4.2.0", (await Record(ct)).Version);

        // ── idempotent: a second pass writes nothing ──
        var second = await UpdatePass(ct);
        Assert.DoesNotContain(second, l => l.Contains("RE-POINTED"));

        // ── the next import (the seal reconcile's, in production) reads the NEW home ──
        await Sync.ReimportAtCommit(space, CommitB, UserId).Timeout(TestTimeouts.CrossSilo).Await(ct);
        await ConfigWhen(c => c.LastSyncCommitSha == CommitB, ct);
        Assert.Contains((NewRepo, CommitB, (string?)space), repos.Fetched);

        // ── and the update lane adopts the version the sync landed ──
        await UpdatePass(ct);
        var adopted = await RecordWhen(r => r.Version == "4.3.0", ct);
        Assert.Equal(HashB, adopted.ModuleVersion);
    }

    /// <summary>
    /// 🚨 Which repository a package syncs from never depends on whether its next version's floor is
    /// met (maintainer, 2026-12-03). Measured on the company instance: Crm 4.4.1 declared floor
    /// 4.0.14836, the instance ran 4.0.14827, the floor gate returned before the re-point, and
    /// Crm/_GitSync stayed on the archived repository for a whole roll cycle. Here the same shape:
    /// the sync source is re-pointed, and the UPDATE stays held on the floor. Negative control
    /// (measured): with the re-point after the floor gate, the config stays on the old repository.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task AFloorHeldPackage_IsStillRepointed_AndItsUpdateStaysHeld()
    {
        var ct = TestContext.Current.CancellationToken;
        space = "Held" + Guid.NewGuid().ToString("N")[..8];
        repos.Stage(OldRepo, CommitA, Tree("Note A", HashA));
        repos.Archive(OldRepo);

        await Armed(OldRepo, ct);
        await Sync.ReimportAtCommit(space, CommitA, UserId).Timeout(TestTimeouts.CrossSilo).Await(ct);
        await ConfigWhen(c => c.LastSyncCommitSha == CommitA, ct);
        await WriteRecord(ct);

        var lines = await UpdatePass(ct, minMeshVersion: "4.0.14836");

        Assert.Contains(lines, l => l.Contains("RE-POINTED"));
        var repointed = await ConfigWhen(c => c.RepositoryUrl == NewRepo, ct);
        Assert.Equal(space, repointed.Subdirectory);
        var record = await RecordWhen(r => r.HeldUpdate is not null, ct);
        Assert.Equal("4.2.0", record.Version);
        Assert.Equal(HashA, record.ModuleVersion);
        Assert.Contains("4.0.14836", record.HeldUpdate);
    }

    [Fact(Timeout = 300_000)]
    public async Task AnUnrelatedCustomSource_IsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        space = "Custom" + Guid.NewGuid().ToString("N")[..8];
        repos.Stage(CustomRepo, CommitA, Tree("Note A", HashA));

        await Armed(CustomRepo, ct);
        await Sync.ReimportAtCommit(space, CommitA, UserId).Timeout(TestTimeouts.CrossSilo).Await(ct);
        await ConfigWhen(c => c.LastSyncCommitSha == CommitA, ct);
        await WriteRecord(ct, installedFrom: NewRepo);

        var lines = await UpdatePass(ct);

        Assert.Contains(lines, l => l.Contains("left alone"));
        Assert.DoesNotContain(lines, l => l.Contains("RE-POINTED"));
        var config = await ConfigWhen(_ => true, ct);
        Assert.Equal(CustomRepo, config.RepositoryUrl);
        Assert.Equal(CommitA, config.LastSyncCommitSha);
        Assert.Equal("4.2.0", (await Record(ct)).Version);
    }

    private PackageManifest Candidate(string? minMeshVersion = null) => new()
    {
        MinMeshVersion = minMeshVersion,
        Id = space, Name = space, Kind = PackageKind.NodeRepo, TargetPartition = space, SourceFolder = space,
        Version = "4.3.0", ModuleVersion = HashB, RepositoryUrl = NewRepo, Source = "Plugins",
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
                        Version = "4.2.0", ModuleVersion = HashA, RepositoryUrl = installedFrom,
                        UpdatePolicy = PackageUpdatePolicy.Auto, AutoUpdate = true,
                    },
                }))
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private async Task<IReadOnlyList<string>> UpdatePass(CancellationToken ct, string? minMeshVersion = null)
    {
        var log = new CapturingLogger();
        await PackageUpdateReconciler.ReconcileInstalled(Mesh, new NoSource(), "HEAD", [Candidate(minMeshVersion)], "test", log)
            .Timeout(TestTimeouts.CrossSilo).Await(ct);
        foreach (var line in log.Lines)
            Output.WriteLine(line);
        return log.Lines;
    }

    private Task<PackageManifest> Record(CancellationToken ct) => RecordWhen(_ => true, ct);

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

    private IReadOnlyList<RepoFile> Tree(string note, string moduleVersion) =>
    [
        new("index.json", """{"nodeType":"Space","name":"Moved package"}"""),
        new("manifest.lock", $$$"""{"module":"{{{space}}}","moduleVersion":"{{{moduleVersion}}}","files":{}}"""),
        new("Note.json", $$$"""{"$type":"MeshNode","id":"Note","name":"{{{note}}}","nodeType":"Markdown","state":"Active"}"""),
    ];

    private async Task Armed(string repositoryUrl, CancellationToken ct)
    {
        await NodeFactory.CreateNode(new MeshNode(space)
        {
            NodeType = "Space", Name = "Moved package", State = MeshNodeState.Active, Content = new Space(),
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

    /// <summary>The GitHub transport: a staged tree per (repository, commit), an archived flag per
    /// repository, and a record of every fetch. Everything else throws.</summary>
    private sealed class ReposByUrl : IGitHubRepoClient
    {
        private ImmutableDictionary<(string, string), IReadOnlyList<RepoFile>> trees =
            ImmutableDictionary<(string, string), IReadOnlyList<RepoFile>>.Empty;
        private ImmutableHashSet<string> archived = ImmutableHashSet<string>.Empty;
        private ImmutableList<(string Repo, string Commit, string? Subdirectory)> fetched = [];

        public ImmutableList<(string Repo, string Commit, string? Subdirectory)> Fetched => fetched;

        public void Stage(string repo, string commit, IReadOnlyList<RepoFile> files)
            => ImmutableInterlocked.Update(ref trees, m => m.SetItem((repo.ToLowerInvariant(), commit), files));

        public void Archive(string repo) => ImmutableInterlocked.Update(ref archived, s => s.Add(repo.ToLowerInvariant()));

        public IObservable<bool?> IsArchived(string repositoryUrl, string accessToken)
            => Observable.Return<bool?>(archived.Contains(repositoryUrl.ToLowerInvariant()));

        public IObservable<RepoSnapshot> Fetch(string repositoryUrl, string commitish, string? subdirectory, string accessToken)
        {
            ImmutableInterlocked.Update(ref fetched, l => l.Add((repositoryUrl, commitish, subdirectory)));
            return trees.TryGetValue((repositoryUrl.ToLowerInvariant(), commitish), out var files)
                ? Observable.Return(new RepoSnapshot(commitish, [.. files]))
                : Observable.Throw<RepoSnapshot>(new NotSupportedException(
                    $"no tree staged for {repositoryUrl} at '{commitish}'."));
        }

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
            new NotSupportedException("AMovedPackagesSyncSourceFollowsItsPublicationTest's repo client answers only Fetch and IsArchived."));
    }
}
