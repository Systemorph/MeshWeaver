using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Two update passes reconcile one install record: the registry pass (unbound) and the pass over the
/// watched repository the package was installed from (bound). When their listings differ, the pass that
/// listed another version stamped the "held" note and the pass that listed the installed version cleared
/// it, for as long as the process ran. Every write stores a full copy of the record. The passes here are the
/// production reconciler over a real mesh; what is asserted is the stored version of the record.
///
/// <para>The same holds for the record's requirements. A repository raises a requirement in a package's
/// <c>index.json</c> before its <c>manifest.lock</c> is settled, so for a while two listings carry one
/// content hash and different requirements, and each pass corrected the record to its own.</para>
/// </summary>
public class TwoUpdatePassesAgreeOnTheHoldNoteTest(ITestOutputHelper output)
    : MeshWeaver.Hosting.Monolith.TestBase.MonolithMeshTestBase(output)
{
    private const string Repository = "github.com/example/packages";
    private const string Installed = "4.0.150";

    private readonly Landed landed = new();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddPluginCatalog()
        .ConfigureServices(services => services
            .AddSingleton<IPartitionSourceTracking>(landed)
            .AddSingleton(new RunningPlatformVersionOverride("4.0.17000")));

    /// <summary>The partition is sync-owned; its sync source has landed <see cref="Hash"/>.</summary>
    private sealed class Landed : IPartitionSourceTracking
    {
        public string Hash { get; set; } = HashOf(Installed);

        public IObservable<bool> IsTracked(string partition) => Observable.Return(true);

        public IObservable<SyncedModuleVersions> SyncedModules(string partition) =>
            Observable.Return(SyncedModuleVersions.Of([new KeyValuePair<string, string>(partition, Hash)]));
    }

    private sealed class NothingToFetch : IPackageSource
    {
        public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
            Observable.Return((IReadOnlyList<PackageManifest>)[]);

        public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Throw<IReadOnlyList<PackageFile>>(new InvalidOperationException("a sync-owned package is never fetched"));
    }

    private static string HashOf(string version) => $"hash-of-{version}";

    private static PackageManifest Listed(string id, string version, string? floor = null) => new()
    {
        Id = id, Name = id, Source = "Plugins", Version = version, TargetPartition = id, MinMeshVersion = floor,
        Kind = PackageKind.NodeRepo, ModuleVersion = HashOf(version), UpdatePolicy = PackageUpdatePolicy.Auto, AutoUpdate = true,
    };

    private static string RecordPath(string id) => $"{PackageInstaller.InstalledPartition}/{id}";

    private async Task Install(string id, CancellationToken ct) =>
        await InstallRecordGate.Write(Mesh, MeshNode.FromPath(RecordPath(id)) with
            {
                NodeType = PackageInstaller.PackageNodeType, Name = id, State = MeshNodeState.Active,
                Content = Listed(id, Installed) with { Origin = Repository },
            }, PackageRecordWriteIntent.CreateAllowed, NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private int marks;

    /// <summary>
    /// The record once everything written before this call has reached the store the passes read from,
    /// and how many versions the PASSES have added. A marker is written behind them through the same
    /// owner, so its arrival proves theirs; the markers' own versions are counted out.
    /// </summary>
    private async Task<(long Version, PackageManifest Record)> Stored(string id, CancellationToken ct)
    {
        var mark = $"mark {++marks}";
        await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                Mesh.GetMeshNodeStream(RecordPath(id)).Update<PackageManifest>(r => r with { Description = mark }).Take(1))
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var (version, record) = await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Select(_ => storage.Read(RecordPath(id), Mesh.JsonSerializerOptions).Take(1))
            .Concat()
            .OfType<MeshNode>()
            .Select(n => (n.Version, Record: n.ContentAs<PackageManifest>(Mesh.JsonSerializerOptions)))
            .Where(read => read.Record?.Description == mark)
            .Take(1)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        Assert.NotNull(record);
        return (version - marks, record);
    }

    private async Task<(long Version, PackageManifest Record)> Pass(
        PackageManifest listed, InstallOriginBinding? binding, CancellationToken ct)
    {
        await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                PackageUpdateReconciler.ReconcileInstalled(
                    Mesh, new NothingToFetch(), "HEAD", [listed], "test", NullLogger.Instance, binding))
            .Timeout(TestTimeouts.Convergence).Await(ct);
        return await Stored(listed.Id, ct);
    }

    private Task<(long Version, PackageManifest Record)> RegistryPass(PackageManifest listed, CancellationToken ct) =>
        Pass(listed, null, ct);

    private Task<(long Version, PackageManifest Record)> RepositoryPass(PackageManifest listed, CancellationToken ct) =>
        Pass(listed, new InstallOriginBinding(Repository, _ => Observable.Return(
            new OriginCensus(ImmutableSortedSet<string>.Empty, ImmutableSortedSet<string>.Empty))), ct);

    /// <summary>The measured case: one pass still lists an OLDER version than the one installed.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOlderListing_HoldsNothing_AndWritesNothing(bool theRepositoryIsBehind)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = theRepositoryIsBehind ? "RepositoryBehind" : "RegistryBehind";
        await Install(id, ct);
        var before = await Stored(id, ct);
        var (registry, repository) = theRepositoryIsBehind ? (Installed, "4.0.47") : ("4.0.47", Installed);

        for (var round = 0; round < 3; round++)
        {
            Assert.Null((await RepositoryPass(Listed(id, repository), ct)).Record.HeldUpdate);
            Assert.Null((await RegistryPass(Listed(id, registry), ct)).Record.HeldUpdate);
        }

        Assert.Equal(before.Version, (await Stored(id, ct)).Version);
    }

    /// <summary>A package that IS held says so once, whichever pass found the newer version, until the sync lands it.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewerListing_IsHeld_WrittenOnce_AndEndsWhenTheSyncLandsIt(bool theRepositoryIsAhead)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = theRepositoryIsAhead ? "RepositoryAhead" : "RegistryAhead";
        const string newer = "4.0.151";
        await Install(id, ct);
        var (registry, repository) = theRepositoryIsAhead ? (Installed, newer) : (newer, Installed);

        await RepositoryPass(Listed(id, repository), ct);
        var held = await RegistryPass(Listed(id, registry), ct);
        Assert.StartsWith($"held: {newer} ", held.Record.HeldUpdate);
        Assert.NotNull(held.Record.HeldSince);

        for (var round = 0; round < 3; round++)
        {
            await RepositoryPass(Listed(id, repository), ct);
            await RegistryPass(Listed(id, registry), ct);
        }
        var later = await Stored(id, ct);
        Assert.Equal(held.Version, later.Version);
        Assert.Equal(held.Record.HeldUpdate, later.Record.HeldUpdate);

        landed.Hash = HashOf(newer);
        var adopted = theRepositoryIsAhead
            ? await RepositoryPass(Listed(id, newer), ct)
            : await RegistryPass(Listed(id, newer), ct);
        Assert.Null(adopted.Record.HeldUpdate);
        Assert.Null(adopted.Record.HeldSince);
        Assert.Equal(HashOf(newer), adopted.Record.ModuleVersion);
        // The pass that is now behind neither holds nor takes the record back.
        var behind = theRepositoryIsAhead
            ? await RegistryPass(Listed(id, Installed), ct)
            : await RepositoryPass(Listed(id, Installed), ct);
        Assert.Equal(adopted.Version, behind.Version);
    }

    /// <summary>The pass that stated the hold ends it when its own listing no longer carries the newer version.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AWithdrawnVersion_EndsItsHold()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "Withdrawn";
        await Install(id, ct);
        Assert.NotNull((await RepositoryPass(Listed(id, "4.0.151"), ct)).Record.HeldUpdate);
        Assert.NotNull((await RegistryPass(Listed(id, Installed), ct)).Record.HeldUpdate);

        var ended = await RepositoryPass(Listed(id, Installed), ct);
        Assert.Null(ended.Record.HeldUpdate);
        Assert.Null(ended.Record.HeldSince);
    }

    /// <summary>Both passes list a newer version, but not the same one: the note names the newest, once.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TwoNewerListings_NameTheNewest_WrittenOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "BothAhead";
        await Install(id, ct);
        await RegistryPass(Listed(id, "4.0.151"), ct);
        var held = await RepositoryPass(Listed(id, "4.0.152"), ct);
        Assert.StartsWith("held: 4.0.152 ", held.Record.HeldUpdate);

        for (var round = 0; round < 3; round++)
        {
            await RegistryPass(Listed(id, "4.0.151"), ct);
            await RepositoryPass(Listed(id, "4.0.152"), ct);
        }
        var later = await Stored(id, ct);
        Assert.Equal(held.Version, later.Version);
        Assert.Equal(held.Record.HeldUpdate, later.Record.HeldUpdate);
    }

    /// <summary>The pass that stated the hold is gone: a remaining pass ends the note once it lists something newer.</summary>
    [Fact(Timeout = 120_000)]
    public async Task WhenTheStatingPassNoLongerRuns_ANewerListingReplacesItsNote()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "OwnerGone";
        await Install(id, ct);
        await RepositoryPass(Listed(id, "4.0.151"), ct);
        Assert.StartsWith("held: 4.0.151 ", (await RegistryPass(Listed(id, Installed), ct)).Record.HeldUpdate);
        Assert.StartsWith("held: 4.0.152 ", (await RegistryPass(Listed(id, "4.0.152"), ct)).Record.HeldUpdate);
    }

    /// <summary>A pass that read the record before another pass stated a newer hold does not overwrite it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AHoldDecidedOnAnOlderReading_DoesNotOverwriteANewerOne()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "Interleaved";
        await Install(id, ct);
        var read = (await Stored(id, ct)).Record;
        var held = await RepositoryPass(Listed(id, "4.0.152"), ct);

        var older = Listed(id, "4.0.151", floor: "4.0.17001");
        await PackagePlatformFloorGate.RecordHold(Mesh, older, read, PackagePlatformFloorGate.Evaluate(Mesh, older),
            NullLogger.Instance, "registry").Timeout(TestTimeouts.Convergence).Await(ct);
        await PackageDependencyFloorGate.RecordHold(Mesh, older, read,
            new UnmetPackageDependency("Other@^2.0.0", "Other", "Other.Module", "1.0.0"),
            NullLogger.Instance, "registry").Timeout(TestTimeouts.Convergence).Await(ct);

        var after = await Stored(id, ct);
        Assert.Equal(held.Record.HeldUpdate, after.Record.HeldUpdate);
        Assert.Equal(held.Version, after.Version);
    }

    /// <summary>The platform-floor hold follows the same rule: the pass at the installed version does not end it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AFloorHold_IsNotEndedByThePassAtTheInstalledVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "FloorHeld";
        await Install(id, ct);
        var held = await RepositoryPass(Listed(id, "4.0.151", floor: "4.0.17001"), ct);
        Assert.True(PackagePlatformFloorGate.IsFloorHold(held.Record.HeldUpdate), held.Record.HeldUpdate);

        var after = await RegistryPass(Listed(id, Installed), ct);
        Assert.Equal(held.Record.HeldUpdate, after.Record.HeldUpdate);
        Assert.Equal(held.Version, after.Version);
    }

    /// <summary>
    /// What the real source lists for a repository whose <c>index.json</c> declares <paramref name="requires"/>
    /// while its <c>manifest.lock</c> was written over <paramref name="locked"/>.
    /// </summary>
    private async Task<PackageManifest> ListedFrom(string id, string version, string requires, string locked, CancellationToken ct)
    {
        static string Index(string id, string requires) =>
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["id"] = id, ["name"] = id, ["nodeType"] = "Space",
                ["content"] = new Dictionary<string, object> { ["requires"] = new[] { requires } },
            });
        var manifest = JsonSerializer.Serialize(new
        {
            module = id, moduleVersion = HashOf(version), version,
            files = new Dictionary<string, string>
            {
                [$"{id}/index.json"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Index(id, locked)))),
            },
        });
        var source = new NodeRepoPackageSource(
            (_, _, _, _) => Observable.Return(new RepoSnapshot("abc", [
                new RepoFile($"{id}/index.json", Index(id, requires)),
                new RepoFile($"{id}/manifest.lock", manifest)])),
            "https://github.com/example/packages");
        var listed = Assert.Single(await source.ListPackages("main").Timeout(TestTimeouts.Convergence).Await(ct));
        Assert.Equal([requires], listed.Requires);
        Assert.Equal(HashOf(version), listed.ModuleVersion);
        return listed with { Source = "Plugins" };
    }

    /// <summary>The listing as an instance reads it from the registry.</summary>
    private static PackageManifest OverTheWire(PackageManifest listed) =>
        Assert.Single(PluginRegistryPayloads.ParseList(PluginRegistryPayloads.List([listed])).Packages);

    private const string Old = "AI@^4.18.0";
    private const string Raised = "AI@^4.20.0";

    private async Task<(long Version, PackageManifest Record)> InstallStating(string id, string requires, CancellationToken ct)
    {
        await Install(id, ct);
        await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                Mesh.GetMeshNodeStream(RecordPath(id)).Update<PackageManifest>(r => r with { Requires = [requires] }).Take(1))
            .Timeout(TestTimeouts.Convergence).Await(ct);
        return await Stored(id, ct);
    }

    /// <summary>The measured case: a requirement raised ahead of its lock does not reach the record, whichever
    /// pass lists it, and the passes write nothing.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequirementAheadOfItsLock_WritesNothing(bool theRepositoryIsAhead)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = theRepositoryIsAhead ? "RequiresRepositoryAhead" : "RequiresRegistryAhead";
        var before = await InstallStating(id, Old, ct);
        var settled = await ListedFrom(id, Installed, Old, Old, ct);
        var ahead = await ListedFrom(id, Installed, Raised, Old, ct);
        var (registry, repository) = theRepositoryIsAhead ? (settled, ahead) : (ahead, settled);

        for (var round = 0; round < 3; round++)
        {
            await RepositoryPass(repository, ct);
            await RegistryPass(OverTheWire(registry), ct);
        }

        var after = await Stored(id, ct);
        Assert.Equal([Old], after.Record.Requires);
        Assert.Equal(before.Version, after.Version);
    }

    /// <summary>A record that states other requirements than its content is still corrected, once, whichever pass runs first.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordStatingOtherRequirements_IsCorrectedOnce(bool theAheadPassRunsFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = theAheadPassRunsFirst ? "CorrectedAheadFirst" : "CorrectedSettledFirst";
        var before = await InstallStating(id, Raised, ct);
        var settled = OverTheWire(await ListedFrom(id, Installed, Old, Old, ct));
        var ahead = await ListedFrom(id, Installed, Raised, Old, ct);

        for (var round = 0; round < 3; round++)
        {
            if (theAheadPassRunsFirst)
                await RepositoryPass(ahead, ct);
            await RegistryPass(settled, ct);
            if (!theAheadPassRunsFirst)
                await RepositoryPass(ahead, ct);
        }

        var after = await Stored(id, ct);
        Assert.Equal([Old], after.Record.Requires);
        Assert.Equal(before.Version + 1, after.Version);
    }

    /// <summary>Once the raised requirement is published under its own hash, the first pass that lists it
    /// brings it to the record, and the pass that is behind does not take it back.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APublishedRequirement_ArrivesWithTheFirstPass(bool theRepositoryListsItFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = theRepositoryListsItFirst ? "PublishedRepository" : "PublishedRegistry";
        const string next = "4.0.151";
        await InstallStating(id, Old, ct);
        await RepositoryPass(await ListedFrom(id, Installed, Raised, Old, ct), ct);

        var published = await ListedFrom(id, next, Raised, Raised, ct);
        var behind = await ListedFrom(id, Installed, Old, Old, ct);
        landed.Hash = HashOf(next);
        var arrived = theRepositoryListsItFirst
            ? await RepositoryPass(published, ct)
            : await RegistryPass(OverTheWire(published), ct);
        Assert.Equal([Raised], arrived.Record.Requires);
        Assert.Equal(HashOf(next), arrived.Record.ModuleVersion);

        var after = theRepositoryListsItFirst
            ? await RegistryPass(OverTheWire(behind), ct)
            : await RepositoryPass(behind, ct);
        Assert.Equal([Raised], after.Record.Requires);
        Assert.Equal(arrived.Version, after.Version);
    }
}
