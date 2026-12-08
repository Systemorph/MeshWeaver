using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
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

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>
    /// 🚨 A hold is said at Error when it is NEW and at Information when the install record already
    /// carries this exact hold — measured on the control instance: one unchanged hold, re-decided on
    /// every reconcile pass of every replica, wrote 1,201 identical Error lines in seven days. A hold
    /// whose sentence changes (another version or requirement) is a new fact and is Error again.
    /// </summary>
    [Fact]
    public async Task AHoldTheRecordAlreadyCarries_IsSaidAtInformation_ANewOneAtError()
    {
        var update = Pkg("Essentials", "e2", "Approvals@^4.0.0");
        var unmet = new UnmetPackageDependency("Approvals@^4.0.0", "Approvals", "", "")
        {
            NotInstalledBecause = "the package source does not offer 'Approvals'",
        };
        var sentence = PackageDependencyFloorGate.HeldSentence(update, unmet);

        // First pass: the record carries no hold yet → Error.
        var fresh = new RecordingLogger();
        var rig = new Rig([Pkg("Essentials", "e1")]);
        await PackageRequirementInstallGate.Ensure(new Source(update), "main", update, fresh, rig.Proceed, rig.Seams)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        var said = Assert.Single(fresh.Entries, e => e.Message.Contains("is HELD", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Error, said.Level);
        Assert.Equal(sentence, PackageDependencyFloorGate.HeldSentence(update, Assert.Single(rig.Holds)));

        // Every later pass: the record already carries that hold → Information, and it is still stamped.
        var repeat = new RecordingLogger();
        var heldRig = new Rig([Pkg("Essentials", "e1") with { HeldUpdate = sentence }]);
        await PackageRequirementInstallGate.Ensure(new Source(update), "main", update, repeat, heldRig.Proceed, heldRig.Seams)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        Assert.Equal(LogLevel.Information,
            Assert.Single(repeat.Entries, e => e.Message.Contains("is HELD", StringComparison.Ordinal)).Level);
        Assert.Single(heldRig.Holds);
        Assert.DoesNotContain(repeat.Entries, e => e.Level >= LogLevel.Error);

        // A DIFFERENT hold over a record carrying the old one (a newer version) is new → Error.
        var newer = Pkg("Essentials", "e3", "Approvals@^4.0.0") with { Version = "4.1.2" };
        var moved = new RecordingLogger();
        var movedRig = new Rig([Pkg("Essentials", "e1") with { HeldUpdate = sentence }]);
        await PackageRequirementInstallGate.Ensure(new Source(newer), "main", newer, moved, movedRig.Proceed, movedRig.Seams)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        Assert.Equal(LogLevel.Error,
            Assert.Single(moved.Entries, e => e.Message.Contains("is HELD", StringComparison.Ordinal)).Level);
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

    private static Task<InstallResult> Run(
        Rig rig, IPackageSource source, PackageManifest candidate, Func<PackageRequirementInstallGate.Seams, PackageRequirementInstallGate.Seams> seams) =>
        PackageRequirementInstallGate.Ensure(source, "main", candidate, null, rig.Proceed, seams(rig.Seams))
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    /// <summary>
    /// 🚨 The AUTHORITY a new commercial requirement is installed under: a principal recorded on the
    /// install record (a person's click long ago) or nobody is NOT carried over to a NEW commercial
    /// package unattended — the update holds, names it and asks for one package.provision-set, and
    /// nothing of the closure is installed (not even its free leaf).
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("roland")]
    public async Task ACommercialNewRequirement_UnderARecordedPersonOrNobody_HoldsTheUpdate_InstallingNothing(string? principal)
    {
        var leaf = Pkg("Leaf", "l1");
        var process = Pkg("Process", "p1", "Leaf@^1.0.0") with { Price = 100m };
        var update = Pkg("Underwriting", "u2", "Process@^1.0.0") with { WriteIntent = PackageRecordWriteIntent.Restamp };
        var rig = new Rig([Pkg("Underwriting", "u1")]);

        var result = await Run(rig, new Source(update, process, leaf), update, s => s with { Principal = principal });

        Assert.Equal(0, rig.Proceeded);
        Assert.Empty(rig.Installed);
        Assert.Equal(new InstallResult(0, 0), result);
        var hold = Assert.Single(rig.Holds);
        Assert.Equal("Process", hold.Dependency);
        Assert.Contains("package.provision-set", hold.NotInstalledBecause);
        Assert.Contains("'Process'", PackageDependencyFloorGate.HeldSentence(update, hold));
    }

    /// <summary>A person PRESENT at the action (an Update click) is asked at the install itself — the
    /// entitlement gate decides, as it does for the click's own closure.</summary>
    [Fact]
    public async Task ACommercialNewRequirement_UnderAPersonClickingUpdate_IsInstalledFirst()
    {
        var process = Pkg("Process", "p1") with { Price = 100m };
        var update = Pkg("Underwriting", "u2", "Process@^1.0.0") with { WriteIntent = PackageRecordWriteIntent.Person };
        var rig = new Rig([Pkg("Underwriting", "u1")]);

        await Run(rig, new Source(update, process), update, s => s with { Principal = "roland" });

        Assert.Equal(["Process"], rig.Installed);
        Assert.Equal(1, rig.Proceeded);
        Assert.Empty(rig.Holds);
    }

    /// <summary>Under the deployment configuration the commercial requirements are ADMITTED into its set
    /// (a requirement of a package it names) and then installed; under a governed activity they are
    /// tried, and the entitlement gate admits them only when it was signed for them.</summary>
    [Theory]
    [InlineData("deployment-config:memex-cloud", true)]
    [InlineData("Governance/Activities/a1", false)]
    public async Task ACommercialNewRequirement_UnderAPerPackageVerifiedPrincipal_IsInstalledFirst(string principal, bool admits)
    {
        var process = Pkg("Process", "p1") with { Price = 100m };
        var update = Pkg("Underwriting", "u2", "Process@^1.0.0") with { WriteIntent = PackageRecordWriteIntent.Restamp };
        var rig = new Rig([Pkg("Underwriting", "u1")]);
        var admitted = new List<string>();

        await Run(rig, new Source(update, process), update, s => s with
        {
            Principal = principal,
            AdmitByConfiguration = (requiring, reqs) =>
            {
                admitted.AddRange(reqs.Select(r => $"{requiring.Id}->{r.Id}"));
                return () => admitted.Clear();
            },
        });

        Assert.Equal(["Process"], rig.Installed);
        Assert.Equal(1, rig.Proceeded);
        Assert.Equal(admits ? ["Underwriting->Process"] : [], admitted);
    }

    /// <summary>The configuration's admission between boots: only for a package it authorizes, keyed by source.</summary>
    [Fact]
    public void TheDeploymentConfiguration_AdmitsANewRequirementOfAPackageItNames_AndNothingElse()
    {
        var authority = new DeploymentConfigAuthority(new PluginCatalogOptions
        {
            InstanceId = "i1", InstallByDefault = ["Reinsurance/Underwriting"],
        });
        var process = new PackageManifest { Id = "Process", Source = "Plugins", Price = 10m };
        Assert.Null(authority.Because(process));

        authority.AdmitRequirementsOf(new PackageManifest { Id = "Other", Source = "Reinsurance" }, [process]);
        Assert.Null(authority.Because(process));

        var undo = authority.AdmitRequirementsOf(new PackageManifest { Id = "Underwriting", Source = "Reinsurance" }, [process]);
        Assert.Contains("required by 'Underwriting'", authority.Because(process));
        Assert.Null(authority.WhyNot(authority.Principal, process));
        Assert.Null(authority.Because(process with { Source = "Elsewhere" }));

        // The undo removes exactly what that admission added…
        undo();
        Assert.Null(authority.Because(process));

        // …and never a key that was admitted before it.
        var underwriting = new PackageManifest { Id = "Underwriting", Source = "Reinsurance" };
        authority.AdmitRequirementsOf(underwriting, [process]);
        var second = authority.AdmitRequirementsOf(underwriting, [process, process with { Id = "Rules" }]);
        second();
        Assert.Contains("required by 'Underwriting'", authority.Because(process));
        Assert.Null(authority.Because(process with { Id = "Rules" }));
    }

    /// <summary>
    /// 🚨 An admission is UNDONE when the update holds after it (review on #8669): a requirement of a
    /// version that never landed must not stay authorized by the configuration until the next boot.
    /// </summary>
    [Fact]
    public async Task AnAdmissionIsUndone_WhenALaterRequirementFailsAndTheUpdateHolds()
    {
        var process = Pkg("Process", "p1", "Leaf@^1.0.0") with { Price = 100m };
        var leaf = Pkg("Leaf", "l1");
        var update = Pkg("Underwriting", "u2", "Process@^1.0.0") with { WriteIntent = PackageRecordWriteIntent.Restamp };
        // Leaf (installed first) succeeds; Process fails — the update holds.
        var rig = new Rig([Pkg("Underwriting", "u1")], dep => dep.Id == "Process");
        var admitted = 0;
        var undone = 0;

        await Run(rig, new Source(update, process, leaf), update, s => s with
        {
            Principal = "deployment-config:memex-cloud",
            AdmitByConfiguration = (_, _) => { admitted++; return () => undone++; },
        });

        Assert.Equal(0, rig.Proceeded);
        Assert.Equal("Process", Assert.Single(rig.Holds).Dependency);
        Assert.Equal(1, admitted);
        Assert.Equal(1, undone);
    }

    /// <summary>
    /// The governed-activity principal is verified PER PACKAGE (review question on #8669): the gate
    /// installs a requirement through the funnel with the activity as principal, and the entitlement
    /// gate admits it only when the activity was signed for THAT package
    /// (<see cref="PackageEntitlement.WhyNotAuthorizingActivity"/>) — an activity signed for the
    /// requiring package alone refuses the new requirement; a set naming it admits it.
    /// </summary>
    [Fact]
    public void AGovernedActivitySignedOnlyForTheDependent_DoesNotAuthorizeItsNewRequirement()
    {
        const string path = "Governance/Activities/a";
        var process = new PackageManifest { Id = "Process", Source = "Plugins", Price = 100m };
        GovernedActivityFacts Facts(string standard, string input, string value) =>
            new(path, "Governance/Standards/" + standard, "Done",
                System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add(input, value))
            {
                NodeType = PackageEntitlement.GovernedActivityNodeType,
                ConsumedSignatures = 1,
            };

        Assert.NotNull(PackageEntitlement.WhyNotAuthorizingActivity(
            Facts(PackageEntitlement.PackageProvisionStandard, PackageEntitlement.PackageInput, "Underwriting"), path, process));
        Assert.Null(PackageEntitlement.WhyNotAuthorizingActivity(
            Facts(PackageEntitlement.PackageProvisionSetStandard, PackageEntitlement.PackageSetInput, "Process, Underwriting"),
            path, process));
    }
}
