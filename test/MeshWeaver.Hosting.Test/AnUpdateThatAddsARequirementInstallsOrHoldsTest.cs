using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 An UPDATE that adds a <c>requires</c> entry for a package the instance has not installed
/// (measured 2026-11-29: Underwriting 4.2.0 adding <c>Process</c>) installs the requirement first,
/// leaves before dependents, or is HELD naming it — it never lands beside an unmet requirement.
/// Pure Rx over <see cref="PackageRequirementInstallGate"/>'s seams: no mesh.
/// </summary>
public class AnUpdateThatAddsARequirementInstallsOrHoldsTest
{
    private static PackageManifest Pkg(string id, string hash, params string[] requires) => new()
    {
        Id = id, Name = id, Kind = PackageKind.NodeRepo, ModuleVersion = hash, Requires = [.. requires],
    };

    private sealed class Source(params PackageManifest[] listed) : IPackageSource
    {
        public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
            Observable.Return((IReadOnlyList<PackageManifest>)listed);

        public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Return((IReadOnlyList<PackageFile>)[]);
    }

    private sealed class FaultingSource : IPackageSource
    {
        public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
            Observable.Throw<IReadOnlyList<PackageManifest>>(new InvalidOperationException("listing down"));

        public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
            Observable.Return((IReadOnlyList<PackageFile>)[]);
    }

    private sealed class Rig(IEnumerable<PackageManifest> installed, Func<PackageManifest, bool>? failInstall = null)
    {
        private readonly Dictionary<string, PackageManifest> records = installed.ToDictionary(p => p.Id);
        public List<string> Installed { get; } = [];
        public List<UnmetPackageDependency> Holds { get; } = [];
        public int Proceeded { get; private set; }

        public PackageRequirementInstallGate.Seams Seams => new(
            id => Observable.Return(records.GetValueOrDefault(id)),
            dep =>
            {
                if (failInstall?.Invoke(dep) == true)
                    return Observable.Throw<InstallResult>(new InvalidOperationException("boom"));
                Installed.Add(dep.Id);
                records[dep.Id] = dep;
                return Observable.Return(new InstallResult(1, 1));
            },
            (_, _, unmet) => { Holds.Add(unmet); return Observable.Return(Unit.Default); });

        public IObservable<InstallResult> Proceed() =>
            Observable.Defer(() => { Proceeded++; return Observable.Return(new InstallResult(5, 5)); });
    }

    private static Task<InstallResult> Run(Rig rig, IPackageSource source, PackageManifest candidate) =>
        PackageRequirementInstallGate.Ensure(source, "main", candidate, null, rig.Proceed, rig.Seams)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnUpdateAddingAnUninstalledRequirement_InstallsItAndItsLeavesFirst_ThenProceeds()
    {
        var leaf = Pkg("Leaf", "l1");
        var process = Pkg("Process", "p1", "Leaf@^1.0.0");
        var update = Pkg("Underwriting", "u2", "Process@^1.0.0");
        var rig = new Rig([Pkg("Underwriting", "u1")]);

        var result = await Run(rig, new Source(update, process, leaf), update);

        Assert.Equal(["Leaf", "Process"], rig.Installed);
        Assert.Equal(1, rig.Proceeded);
        Assert.Empty(rig.Holds);
        Assert.Equal(5, result.Total);
    }

    [Fact]
    public async Task ARequirementThatCannotBeInstalled_HoldsTheUpdate_NamingTheDependency()
    {
        var update = Pkg("Underwriting", "u2", "Process@^1.0.0");
        foreach (var (source, failing) in new (IPackageSource, bool)[]
                 {
                     (new Source(update), false),                       // not offered by the source
                     (new Source(update, Pkg("Process", "p1")), true),  // offered, install faults
                 })
        {
            var rig = new Rig([Pkg("Underwriting", "u1")], failing ? _ => true : null);

            var result = await Run(rig, source, update);

            Assert.Equal(0, rig.Proceeded);
            Assert.Equal(new InstallResult(0, 0), result);
            var hold = Assert.Single(rig.Holds);
            Assert.Equal("Process", hold.Dependency);
            Assert.NotNull(hold.NotInstalledBecause);
            var sentence = PackageDependencyFloorGate.HeldSentence(update, hold);
            Assert.Contains("'Process'", sentence);
            Assert.True(PackageDependencyFloorGate.IsDependencyHold(sentence));
        }
    }

    [Fact]
    public async Task NoNewRequirement_ChangesNothing()
    {
        var process = Pkg("Process", "p1");
        var update = Pkg("Underwriting", "u2", "Process@^1.0.0");

        // requirement already installed: straight through
        var rig = new Rig([Pkg("Underwriting", "u1", "Process@^1.0.0"), process]);
        await Run(rig, new Source(update, process), update);
        Assert.Equal(1, rig.Proceeded);
        Assert.Empty(rig.Installed);
        Assert.Empty(rig.Holds);

        // a package that requires nothing, and a FRESH install (no record), proceed untouched too
        var plain = Pkg("Plain", "x2");
        var rig2 = new Rig([Pkg("Plain", "x1")]);
        await Run(rig2, new Source(plain), plain);
        var fresh = Pkg("Fresh", "f1", "Process@^1.0.0");
        await Run(rig2, new Source(fresh, process), fresh);
        Assert.Equal(2, rig2.Proceeded);
        Assert.Empty(rig2.Installed);
        Assert.Empty(rig2.Holds);
    }

    [Fact]
    public async Task AFailedListing_HoldsWithATruthfulReason_NotNotOffered()
    {
        var update = Pkg("Underwriting", "u2", "Process@^1.0.0");
        var rig = new Rig([Pkg("Underwriting", "u1")]);

        await Run(rig, new FaultingSource(), update);

        var hold = Assert.Single(rig.Holds);
        Assert.Contains("listing", hold.NotInstalledBecause);
        Assert.DoesNotContain("does not offer", hold.NotInstalledBecause);
        Assert.Equal(0, rig.Proceeded);
    }
}
