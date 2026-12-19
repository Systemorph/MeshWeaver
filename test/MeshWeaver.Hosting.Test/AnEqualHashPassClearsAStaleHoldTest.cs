using System;
using System.Reactive.Linq;
using MeshWeaver.Fixture;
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
/// #9295 - a sync hold ("landed X, not Y") stamped while the registry served Y stood for weeks after
/// the registry served X itself: Decide's equal-hash gate returned before any path that clears a hold.
/// Measured on memex 2026-12-19 (Ops/Modules/memex v4397): MyAi, Publish and Video had
/// moduleVersion = servedModuleVersion and were still held since 2026-11-27 / 2026-12-02.
/// </summary>
public class AnEqualHashPassClearsAStaleHoldTest(ITestOutputHelper output)
    : MeshWeaver.Hosting.Monolith.TestBase.MonolithMeshTestBase(output)
{
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder).AddPluginCatalog();

    private static string RecordPath(string id) => $"{PackageInstaller.InstalledPartition}/{id}";

    private static PackageManifest Manifest(string id, string hash) => new()
    {
        Id = id, Name = id, Source = "Plugins", Version = "4.0.4", TargetPartition = id,
        Kind = PackageKind.NodeRepo, ModuleVersion = hash, UpdatePolicy = PackageUpdatePolicy.Auto,
    };

    private const string StaleHold = "held: 4.0.2 - 'MyAi' is kept by its sync source, which has landed x1, "
        + "not y1; converges when the sync lands it (the seal for this platform)";

    private const string PluginsRepo = "Systemorph/MeshWeaver.Plugins";
    private const string OtherRepo = "Systemorph/SomeOtherRepository";

    private sealed class SilentSource : IPackageSource
    {
        public IObservable<System.Collections.Generic.IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
            Observable.Return((System.Collections.Generic.IReadOnlyList<PackageManifest>)[]);

        public IObservable<System.Collections.Generic.IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Throw<System.Collections.Generic.IReadOnlyList<PackageFile>>(
                new InvalidOperationException("an equal-hash pass must fetch nothing"));
    }

    private System.Threading.Tasks.Task<PackageManifest> Live(string id, Func<PackageManifest, bool> until,
        System.Threading.CancellationToken ct) =>
        Mesh.GetMeshNodeStream(RecordPath(id))
            .Select(n => n?.ContentAs<PackageManifest>(Mesh.JsonSerializerOptions))
            .OfType<PackageManifest>()
            .Where(until)
            .Take(1)
            .Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>Negative control (pure): only a hold on a record AT the candidate's content is stale.</summary>
    [Fact]
    public void OnlyAHoldAtTheCandidatesContent_IsStale()
    {
        var record = Manifest("MyAi", "x1") with { HeldUpdate = StaleHold };
        Assert.True(PackageUpdateReconciler.HoldsForAnotherCandidate(record, Manifest("MyAi", "x1")));
        Assert.False(PackageUpdateReconciler.HoldsForAnotherCandidate(record, Manifest("MyAi", "y1")));
        Assert.False(PackageUpdateReconciler.HoldsForAnotherCandidate(record with { HeldUpdate = null }, Manifest("MyAi", "x1")));
    }

    /// <summary>Negative control (pure): only a pass that speaks for the record's origin clears it -
    /// the unbound registry lane, or a pass bound to the origin the record was installed from.</summary>
    [Fact]
    public void OnlyAPassForTheRecordsOrigin_ClearsIt()
    {
        Assert.True(PackageUpdateReconciler.SpeaksForTheRecord(PluginsRepo, passOrigin: null));
        Assert.True(PackageUpdateReconciler.SpeaksForTheRecord(null, passOrigin: null));
        Assert.True(PackageUpdateReconciler.SpeaksForTheRecord(PluginsRepo, PluginsRepo));
        Assert.False(PackageUpdateReconciler.SpeaksForTheRecord(PluginsRepo, OtherRepo));
        Assert.False(PackageUpdateReconciler.SpeaksForTheRecord(null, PluginsRepo));
    }

    /// <summary>THE reproduction, over the real reconciler on a real mesh: fails on main (the hold
    /// survives the equal-hash gate), passes with the fix.</summary>
    [Fact(Timeout = 120_000)]
    public async System.Threading.Tasks.Task AnEqualHashPass_ClearsTheHoldAndItsSince()
    {
        var ct = TestContext.Current.CancellationToken;
        var record = Manifest("StaleHoldPkg", "x1") with { HeldUpdate = StaleHold, HeldSince = DateTimeOffset.UtcNow.AddDays(-17) };
        await InstallRecordGate.Write(Mesh, MeshNode.FromPath(RecordPath(record.Id)) with
            {
                NodeType = PackageInstaller.PackageNodeType, Name = record.Id, State = MeshNodeState.Active, Content = record,
            }, PackageRecordWriteIntent.CreateAllowed, NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);

        // The precondition: the stored record carries the hold before the pass, so a write path that
        // dropped holds could not make this test pass on main.
        var stored = await Live(record.Id, _ => true, ct);
        Assert.Equal(StaleHold, stored.HeldUpdate);
        Assert.NotNull(stored.HeldSince);

        await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                PackageUpdateReconciler.ReconcileInstalled(Mesh, new SilentSource(), "HEAD",
                    [Manifest("StaleHoldPkg", "x1")], "test", NullLogger.Instance))
            .Timeout(TestTimeouts.Convergence).Await(ct);

        var live = await Live(record.Id, m => m.HeldUpdate is null, ct);
        Assert.Null(live.HeldSince);
        Assert.Null(live.HeldUpdateDispatch);
        Assert.Equal("x1", live.ModuleVersion);
    }
}