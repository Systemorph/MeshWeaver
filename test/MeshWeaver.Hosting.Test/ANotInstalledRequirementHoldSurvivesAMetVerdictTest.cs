using System;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 A NOT-INSTALLED requirement hold (stamped by <c>PackageRequirementInstallGate</c>) is never
/// cleared by the loaded-module floor gate's "met" verdict.
///
/// <para><b>Measured on the control instance, 2026-12-18.</b> An update of Essentials requiring a
/// package the source does not offer was held correctly, yet the install record lost the hold at
/// the start of every reconcile pass and got it back three seconds later: the floor gate judges a
/// requirement only against a loaded or landed module, a dependency that is not installed has
/// neither, so it answered "met" and <see cref="PackageDependencyFloorGate.ClearMetHold"/> erased
/// the hold. The requirement gate then saw no hold on the record and said the same hold at Error
/// as a new one — one Error line and two record writes per pass, on every replica.</para>
/// </summary>
public class ANotInstalledRequirementHoldSurvivesAMetVerdictTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton(new PluginCatalogOptions { InstallPreInstalledPackages = false }));

    private static PackageManifest Candidate => new()
    {
        Id = "Essentials", Name = "Essentials", Kind = PackageKind.NodeRepo,
        Version = "4.1.9", ReleasedVersion = "4.1.9", ModuleVersion = "e2",
        Requires = ["Approvals@^4.0.0"],
    };

    private static string NotInstalledHold => PackageDependencyFloorGate.HeldSentence(Candidate,
        new UnmetPackageDependency("Approvals@^4.0.0", "Approvals", "", "")
        {
            NotInstalledBecause = "the package source does not offer 'Approvals'",
        });

    private static string LoadedHold => PackageDependencyFloorGate.HeldSentence(Candidate,
        new UnmetPackageDependency("Approvals@^4.0.0", "Approvals", "MeshWeaver.Approvals", "3.9.0"));

    /// <summary>Which dependency holds a met verdict ends — every one but the not-installed hold. Pure.</summary>
    [Fact]
    public void OnlyAHoldTheFloorGateJudges_IsClearedByItsMetVerdict()
    {
        Assert.True(PackageDependencyFloorGate.IsDependencyHold(NotInstalledHold));
        Assert.False(PackageDependencyFloorGate.ClearedByAMetLoadedVerdict(NotInstalledHold));

        Assert.True(PackageDependencyFloorGate.ClearedByAMetLoadedVerdict(LoadedHold));
        Assert.True(PackageDependencyFloorGate.ClearedByAMetLoadedVerdict(
            PackageDependencyFloorGate.HeldSentence(Candidate,
                new UnmetPackageDependency("Approvals@^4.0.0", "Approvals", "", "") { Unjudged = "no reading" })));

        Assert.False(PackageDependencyFloorGate.ClearedByAMetLoadedVerdict(null));
        Assert.False(PackageDependencyFloorGate.ClearedByAMetLoadedVerdict(""));
        Assert.False(PackageDependencyFloorGate.ClearedByAMetLoadedVerdict("held: needs platform ≥ 4.0.1"));
    }

    /// <summary>
    /// THE reproduction over the real store: the record carries a not-installed hold; the met
    /// verdict's clear leaves it on the record and hands the decision the record WITH the hold, so
    /// the requirement gate sees an unchanged hold (said at Information). The negative control: a
    /// loaded-module hold on the same record is cleared.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AMetVerdict_KeepsANotInstalledHold_AndClearsALoadedOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var writer = Mesh.GetHostedHub(new Address("test-writer", "holds"), c => c.AddData());

        var held = await Seed("Essentials", NotInstalledHold);
        var handedOn = await PackageDependencyFloorGate.ClearMetHold(writer, held, logger: null)
            .Should().Within(TestTimeouts.Convergence).Emit("the clear answers once", ct);
        Assert.Equal(NotInstalledHold, handedOn.HeldUpdate);
        Assert.Equal(NotInstalledHold, await StoredHold("Essentials"));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Information,
            PackageRequirementInstallGate.HoldLogLevel(handedOn, Candidate,
                new UnmetPackageDependency("Approvals@^4.0.0", "Approvals", "", "")
                {
                    NotInstalledBecause = "the package source does not offer 'Approvals'",
                }));

        var loaded = await Seed("Chat", LoadedHold);
        var cleared = await PackageDependencyFloorGate.ClearMetHold(writer, loaded, logger: null)
            .Should().Within(TestTimeouts.Convergence).Emit("the clear answers once", ct);
        Assert.Null(cleared.HeldUpdate);
        Assert.Null(await StoredHold("Chat"));
    }

    private async Task<PackageManifest> Seed(string id, string hold)
    {
        var record = Candidate with { Id = id, Name = id, ModuleVersion = "e1", Version = "4.0.7", ReleasedVersion = "4.0.7", HeldUpdate = hold };
        await Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() => NodeFactory.CreateNode(
            new MeshNode(id, PackageInstaller.InstalledPartition)
            {
                NodeType = PackageInstaller.PackageNodeType,
                Name = id,
                State = MeshNodeState.Active,
                Content = record,
            })).Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return record;
    }

    private Task<string?> StoredHold(string id) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() => ReadNode($"{PackageInstaller.InstalledPartition}/{id}"))
            .Select(n => n?.ContentAs<PackageManifest>(Mesh.JsonSerializerOptions)?.HeldUpdate)
            .Take(1)
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);
}
