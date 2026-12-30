using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// While an instance rolls, processes on two platforms reconcile one install record. The floor-hold note
/// named the platform of the process that wrote it, so each process took the other's note for a changed
/// hold, wrote its own and sent the blocking ticket again, past the once-a-day limit (MeshWeaver#10317).
/// The passes here are the production reconciler over a real mesh; <see cref="running"/> is the platform of
/// the process whose pass it is. Asserted are the stored version of the record and the tickets sent.
/// </summary>
public class TwoPlatformsAgreeOnTheFloorHoldTest(ITestOutputHelper output)
    : MeshWeaver.Hosting.Monolith.TestBase.MonolithMeshTestBase(output)
{
    private const string Installed = "4.0.150";
    private const string Newer = "4.0.151";
    private const string OldPlatform = "4.0.17262";
    private const string NewPlatform = "4.0.17290";
    private const string Floor = "4.0.17300";

    private string running = OldPlatform;
    private readonly Landed landed = new();
    private readonly Inbox inbox = new();
    private readonly Modules modules = new();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddPluginCatalog()
        .ConfigureServices(services => services
            .AddSingleton<IPartitionSourceTracking>(landed)
            .AddSingleton<IPackageHoldDispatch>(inbox)
            .AddSingleton<ILoadedPackageModules>(modules)
            // Transient: every floor decision reads the platform of the process whose turn it is.
            .AddTransient(_ => new RunningPlatformVersionOverride(running)));

    /// <summary>The partition is sync-owned; its sync source has landed <see cref="Hash"/>.</summary>
    private sealed class Landed : IPartitionSourceTracking
    {
        public string Hash { get; set; } = HashOf(Installed);

        public bool Tracked { get; set; } = true;

        public IObservable<bool> IsTracked(string partition) => Observable.Return(Tracked);

        public IObservable<SyncedModuleVersions> SyncedModules(string partition) =>
            Observable.Return(SyncedModuleVersions.Of([new KeyValuePair<string, string>(partition, Hash)]));
    }

    /// <summary>The modules the processes have loaded; none unless a test says so.</summary>
    private sealed class Modules : ILoadedPackageModules
    {
        public ImmutableDictionary<string, LoadedPackageModule> Loaded { get; set; } =
            ImmutableDictionary<string, LoadedPackageModule>.Empty;

        public IObservable<ImmutableDictionary<string, LoadedPackageModule>> Read() => Observable.Return(Loaded);
    }

    private sealed class Inbox : IPackageHoldDispatch
    {
        public bool Refuses { get; set; }

        public ImmutableList<PackageHoldTicket> Tickets { get; private set; } = [];

        public IObservable<string> Dispatch(IMessageHub hub, PackageHoldTicket ticket) => Observable.Defer(() =>
        {
            Tickets = Tickets.Add(ticket);
            return Refuses
                ? Observable.Throw<string>(new InvalidOperationException("the inbox refused it"))
                : Observable.Return("accepted by the test inbox");
        });
    }

    private sealed class NothingToFetch : IPackageSource
    {
        public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
            Observable.Return((IReadOnlyList<PackageManifest>)[]);

        public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Throw<IReadOnlyList<PackageFile>>(new InvalidOperationException("a held package is never fetched"));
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
                Content = Listed(id, Installed),
            }, PackageRecordWriteIntent.CreateAllowed, NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private int ownWrites;

    private async Task Write(string id, Func<PackageManifest, PackageManifest> change, CancellationToken ct)
    {
        ownWrites++;
        await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                Mesh.GetMeshNodeStream(RecordPath(id)).Update<PackageManifest>(change).Take(1))
            .Timeout(TestTimeouts.Convergence).Await(ct);
    }

    /// <summary>
    /// The record once everything written before this call has reached the store the passes read from, and
    /// how many versions the PASSES have added. A marker written through the same owner proves the first;
    /// this test's own writes are counted out of the second.
    /// </summary>
    private async Task<(long Version, PackageManifest Record)> Stored(string id, CancellationToken ct)
    {
        var mark = $"mark {ownWrites + 1}";
        await Write(id, r => r with { Description = mark }, ct);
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
        return (version - ownWrites, record);
    }

    /// <summary>One update pass of a process on <paramref name="platform"/>.</summary>
    private async Task<(long Version, PackageManifest Record)> Pass(string platform, PackageManifest listed, CancellationToken ct)
    {
        running = platform;
        await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                PackageUpdateReconciler.ReconcileInstalled(
                    Mesh, new NothingToFetch(), "HEAD", [listed], "test", NullLogger.Instance, null))
            .Timeout(TestTimeouts.Convergence).Await(ct);
        return await Stored(listed.Id, ct);
    }

    private async Task Alternate(PackageManifest listed, CancellationToken ct)
    {
        for (var round = 0; round < 3; round++)
        {
            await Pass(NewPlatform, listed, ct);
            await Pass(OldPlatform, listed, ct);
        }
    }

    /// <summary>The measured case, and its control: one process passing repeatedly.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(NewPlatform)]
    [InlineData(OldPlatform)]
    public async Task OneHold_IsWrittenAndTicketedOnce_WhateverPlatformsReconcileIt(string other)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = other == OldPlatform ? "SamePlatform" : "TwoPlatforms";
        await Install(id, ct);
        var before = await Stored(id, ct);
        var candidate = Listed(id, Newer, Floor);

        var held = await Pass(OldPlatform, candidate, ct);
        Assert.Equal(before.Version + 1, held.Version);
        Assert.StartsWith($"held: {Newer} needs platform ≥ {Floor}", held.Record.HeldUpdate);
        Assert.NotNull(held.Record.HeldUpdateDispatchedAt);
        Assert.Equal(OldPlatform, Assert.Single(inbox.Tickets).Running);

        for (var round = 0; round < 3; round++)
        {
            await Pass(other, candidate, ct);
            await Pass(OldPlatform, candidate, ct);
        }

        var after = await Stored(id, ct);
        Assert.Equal(held.Version, after.Version);
        Assert.Equal(held.Record.HeldUpdate, after.Record.HeldUpdate);
        Assert.Equal(held.Record.HeldSince, after.Record.HeldSince);
        Assert.Single(inbox.Tickets);
        // True for both platforms, and still true once the roll is over.
        Assert.DoesNotContain(OldPlatform, after.Record.HeldUpdate);
        Assert.DoesNotContain(NewPlatform, after.Record.HeldUpdate);
    }

    /// <summary>Another version, then another floor for it: each is written and ticketed at once, once.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARealChange_IsWrittenAndTicketedAtOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "Changed";
        await Install(id, ct);
        var first = await Pass(OldPlatform, Listed(id, Newer, Floor), ct);

        var version = await Pass(NewPlatform, Listed(id, "4.0.152", Floor), ct);
        Assert.StartsWith("held: 4.0.152 ", version.Record.HeldUpdate);
        Assert.Equal(first.Version + 1, version.Version);
        Assert.Equal(2, inbox.Tickets.Count);

        var floor = await Pass(OldPlatform, Listed(id, "4.0.152", "4.0.17400"), ct);
        Assert.Contains("4.0.17400", floor.Record.HeldUpdate);
        Assert.Equal(version.Version + 1, floor.Version);
        Assert.Equal(3, inbox.Tickets.Count);

        await Alternate(Listed(id, "4.0.152", "4.0.17400"), ct);
        Assert.Equal(floor.Version, (await Stored(id, ct)).Version);
        Assert.Equal(3, inbox.Tickets.Count);
    }

    /// <summary>The roll reaches the floor: the note goes with the update, or gives way to the reason that is left.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenTheRollMeetsTheFloor_TheNoteEndsOnTheFirstPass(bool theSyncLandedIt)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = theSyncLandedIt ? "RolledAndLanded" : "RolledNotLanded";
        await Install(id, ct);
        var candidate = Listed(id, Newer, Floor);
        await Pass(OldPlatform, candidate, ct);
        await Pass(NewPlatform, candidate, ct);
        if (theSyncLandedIt)
            landed.Hash = HashOf(Newer);

        var rolled = await Pass(Floor, candidate, ct);

        Assert.False(PackagePlatformFloorGate.IsFloorHold(rolled.Record.HeldUpdate), rolled.Record.HeldUpdate);
        Assert.Null(rolled.Record.HeldUpdateDispatchedAt);
        Assert.Equal(theSyncLandedIt ? HashOf(Newer) : HashOf(Installed), rolled.Record.ModuleVersion);
        Assert.Equal(theSyncLandedIt, rolled.Record.HeldUpdate is null);
        Assert.Single(inbox.Tickets);
    }

    /// <summary>
    /// The roll reaches the floor while a process on the older platform still runs: the newer one ends the floor
    /// hold, by a sync hold or by a reminder, and the older one leaves that decision alone.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task WhileTheRollMeetsTheFloor_TheOlderPlatformDoesNotStateItAgain(bool syncOwned, bool theOlderPassedFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = $"Rolling{(syncOwned ? "Synced" : "Reminded")}{(theOlderPassedFirst ? "OldFirst" : "NewFirst")}";
        landed.Tracked = syncOwned;
        await Install(id, ct);
        if (!syncOwned)
            // Stamped as an administrator's choice: PackageAutoUpdateMigration moves an unstamped one to Auto at boot.
            await Write(id, r => r with
            {
                UpdatePolicy = PackageUpdatePolicy.Notify, AutoUpdate = false, UpdatePolicySetAt = DateTimeOffset.UtcNow,
            }, ct);
        var candidate = Listed(id, Newer, Floor);
        if (theOlderPassedFirst)
            await Pass(OldPlatform, candidate, ct);
        var before = await Stored(id, ct);

        var met = await Pass(Floor, candidate, ct);
        Assert.Equal(syncOwned, met.Record.HeldUpdate?.Contains("is kept by its sync source") == true);
        // The hold gives way to the next one in ONE write; the other is the marker that the reminder was told.
        if (syncOwned)
            Assert.Equal(before.Version + 2, met.Version);
        // A reminder that met no floor hold leaves nothing for the older process to read: it states its hold
        // once, and the newer one ends it once.
        var settled = met;
        if (!syncOwned && !theOlderPassedFirst)
        {
            await Pass(OldPlatform, candidate, ct);
            settled = await Pass(Floor, candidate, ct);
        }

        for (var round = 0; round < 3; round++)
        {
            await Pass(OldPlatform, candidate, ct);
            await Pass(Floor, candidate, ct);
        }

        var after = await Stored(id, ct);
        Assert.Equal(settled.Version, after.Version);
        Assert.Equal(settled.Record.HeldUpdate, after.Record.HeldUpdate);
        Assert.Equal(settled.Record.HeldSince, after.Record.HeldSince);
        Assert.Equal(syncOwned && !theOlderPassedFirst ? 0 : 1, inbox.Tickets.Count);
    }

    /// <summary>The newer platform meets the floor and then holds for a dependency: that hold replaces the floor
    /// hold in one write, and the older platform leaves it alone too.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADependencyHoldAfterAMetFloor_IsLeftAloneByTheOlderPlatform(bool theOlderPassedFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = theOlderPassedFirst ? "DependentOldFirst" : "DependentNewFirst";
        landed.Tracked = false;
        modules.Loaded = modules.Loaded.SetItem("Other", new LoadedPackageModule("Other.Module", "1.0.0"));
        await Install(id, ct);
        var candidate = Listed(id, Newer, Floor) with { Requires = ["Other@^2.0.0"] };
        if (theOlderPassedFirst)
            await Pass(OldPlatform, candidate, ct);
        var before = await Stored(id, ct);

        var held = await Pass(Floor, candidate, ct);
        Assert.True(PackageDependencyFloorGate.IsDependencyHold(held.Record.HeldUpdate), held.Record.HeldUpdate);
        Assert.Equal(before.Version + 1, held.Version);

        for (var round = 0; round < 3; round++)
        {
            await Pass(OldPlatform, candidate, ct);
            await Pass(Floor, candidate, ct);
        }

        var after = await Stored(id, ct);
        Assert.Equal(held.Version, after.Version);
        Assert.Equal(held.Record.HeldUpdate, after.Record.HeldUpdate);
        Assert.Equal(held.Record.HeldSince, after.Record.HeldSince);
        Assert.Equal(theOlderPassedFirst ? 1 : 0, inbox.Tickets.Count);
    }

    /// <summary>The instance went back to the older platform for good, or the floor was raised: the hold is stated.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMetFloor_DoesNotSilenceARollBackOrARaisedFloor(bool rolledBack)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = rolledBack ? "WentBack" : "Raised";
        const string raised = "4.0.17400";
        await Install(id, ct);
        var met = await Pass(Floor, Listed(id, Newer, Floor), ct);
        Assert.Equal($"{Newer} needs platform ≥ {Floor}", met.Record.FloorMet);
        if (rolledBack)
            await Write(id, r => r with { FloorMetAt = DateTimeOffset.UtcNow.AddHours(-25) }, ct);

        var held = await Pass(OldPlatform, Listed(id, Newer, rolledBack ? Floor : raised), ct);

        Assert.StartsWith($"held: {Newer} needs platform ≥ {(rolledBack ? Floor : raised)}", held.Record.HeldUpdate);
        Assert.Single(inbox.Tickets);
    }

    /// <summary>A day later the ticket is sent again, once for the instance and not once per platform.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ADayLater_TheTicketIsSentOnceMore()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "NextDay";
        await Install(id, ct);
        var candidate = Listed(id, Newer, Floor);
        var held = await Pass(OldPlatform, candidate, ct);
        await Write(id, r => r with { HeldUpdateDispatchedAt = DateTimeOffset.UtcNow.AddHours(-25) }, ct);
        await Stored(id, ct);

        await Alternate(candidate, ct);

        var after = await Stored(id, ct);
        Assert.Equal(2, inbox.Tickets.Count);
        Assert.Equal(held.Version + 1, after.Version);
        Assert.Equal(held.Record.HeldSince, after.Record.HeldSince);
    }

    /// <summary>A ticket nobody accepted is tried on every pass, and the record says so once.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARefusedTicket_IsRetried_AndWrittenOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "Refused";
        await Install(id, ct);
        var candidate = Listed(id, Newer, Floor);
        inbox.Refuses = true;
        var held = await Pass(OldPlatform, candidate, ct);
        Assert.StartsWith("NOT dispatched", held.Record.HeldUpdateDispatch);

        await Alternate(candidate, ct);
        Assert.Equal(held.Version, (await Stored(id, ct)).Version);
        Assert.Equal(7, inbox.Tickets.Count);

        inbox.Refuses = false;
        var accepted = await Pass(NewPlatform, candidate, ct);
        Assert.NotNull(accepted.Record.HeldUpdateDispatchedAt);
        Assert.Equal(held.Version + 1, accepted.Version);
    }

    /// <summary>
    /// The roll that brings this build: the processes it replaces still write the old wording, which names
    /// their platform. It is the same hold, so it is left alone and takes the new wording with its next ticket.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ANoteInTheOldWording_IsTheSameHold_AndIsReplacedWithTheNextTicket()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "OldWording";
        const string old = $"held: {Newer} needs platform ≥ {Floor}, running {OldPlatform} — updates when the platform rolls";
        await Install(id, ct);
        var candidate = Listed(id, Newer, Floor);
        await Write(id, r => r with
        {
            HeldUpdate = old, HeldSince = DateTimeOffset.UtcNow.AddHours(-1),
            HeldUpdateDispatchedAt = DateTimeOffset.UtcNow.AddHours(-1), HeldUpdateDispatch = "accepted",
        }, ct);
        var before = await Stored(id, ct);

        await Alternate(candidate, ct);
        var after = await Stored(id, ct);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(old, after.Record.HeldUpdate);
        Assert.Empty(inbox.Tickets);

        await Write(id, r => r with { HeldUpdateDispatchedAt = DateTimeOffset.UtcNow.AddHours(-25) }, ct);
        await Stored(id, ct);
        var next = await Pass(NewPlatform, candidate, ct);
        Assert.DoesNotContain("running", next.Record.HeldUpdate);
        Assert.Equal(Floor, PackagePlatformFloorGate.HeldFloorOf(next.Record.HeldUpdate));
        Assert.Equal(Newer, PackagePlatformFloorGate.HeldVersionOf(next.Record.HeldUpdate));
        Assert.Single(inbox.Tickets);
    }

    /// <summary>Two processes decide on the same reading: the second does not write the hold a second time.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AHoldDecidedOnAnOlderReading_IsNotWrittenTwice()
    {
        var ct = TestContext.Current.CancellationToken;
        const string id = "Concurrent";
        await Install(id, ct);
        var read = (await Stored(id, ct)).Record;
        var candidate = Listed(id, Newer, Floor);
        var held = await Pass(OldPlatform, candidate, ct);

        running = NewPlatform;
        await PackagePlatformFloorGate.RecordHold(
                Mesh, candidate, read, PackagePlatformFloorGate.Evaluate(Mesh, candidate), NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);

        var after = await Stored(id, ct);
        Assert.Equal(held.Version, after.Version);
        Assert.Equal(held.Record.HeldUpdateDispatchedAt, after.Record.HeldUpdateDispatchedAt);
    }
}
