using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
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
}
