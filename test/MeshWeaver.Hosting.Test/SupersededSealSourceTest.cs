using System.Collections.Generic;
using MeshWeaver.GitSync;
using MeshWeaver.Hosting;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9441 — a sealed source whose every package another sealed source of the same identity
/// seals at a NEWER version is passed over by the reconcile, so the archived repository of a package
/// that moved is no longer asked for on every pass (which logged a <c>matched NONE</c> Warning each
/// time). Every way the rule could over-match keeps the previous behaviour, and each has a case here.
/// </summary>
public class SupersededSealSourceTest
{
    private static SealedSource Source(string name, string repo, bool isSealed = true, bool listed = true,
        params (string Package, string? Version)[] packages) =>
        new(name, repo, "76cdb553bd256f6cbc4b27caea5f139505787790", isSealed, isSealed ? null : "no sentinel")
        {
            PackagesListed = listed,
            Packages = [.. System.Linq.Enumerable.Select(packages,
                p => new SealedPackage(p.Package, p.Package + ".zip", null, p.Version, false))],
        };

    private static readonly SealedSource Moved =
        Source("crm", "Systemorph/MeshWeaver.Crm", packages: ("Crm", "4.0.3"));

    private static SealedSource Plugins(params (string, string?)[] packages) =>
        Source("plugins", "Systemorph/MeshWeaver.Plugins", packages: packages);

    [Fact]
    public void ASourceWhosePackageIsSealedNewerElsewhere_IsPassedOver()
    {
        var all = new List<SealedSource> { Moved, Plugins(("Crm", "4.1.7"), ("Store", "3.2.0")) };
        SealedSyncReconcile.IsSuperseded(Moved, all).Should().BeTrue();
        SealedSyncReconcile.SupersededSources(all, all).Should().ContainSingle()
            .Which.Source.Should().Be("crm", "the newer source itself is still reconciled");
    }

    [Fact]
    public void VersionsCompareNumerically()
    {
        var old = Source("crm", "Systemorph/MeshWeaver.Crm", packages: ("Crm", "4.9.0"));
        SealedSyncReconcile.IsSuperseded(old, [old, Plugins(("Crm", "4.13.1-ci.5"))]).Should().BeTrue();
    }

    [Fact]
    public void EqualOrOlderVersionsElsewhere_DoNotSupersede()
    {
        SealedSyncReconcile.IsSuperseded(Moved, [Moved, Plugins(("Crm", "4.0.3"))]).Should().BeFalse();
        SealedSyncReconcile.IsSuperseded(Moved, [Moved, Plugins(("Crm", "3.9.9"))]).Should().BeFalse();
    }

    [Fact]
    public void ASourceThatStillSealsOnePackageOfItsOwn_IsReconciled()
    {
        var two = Source("crm", "Systemorph/MeshWeaver.Crm", packages: [("Crm", "4.0.3"), ("Leads", "1.0.0")]);
        SealedSyncReconcile.IsSuperseded(two, [two, Plugins(("Crm", "4.1.7"))]).Should().BeFalse();
    }

    [Fact]
    public void AnUnknownVersionOnEitherSide_KeepsTheSource()
    {
        var unknown = Source("crm", "Systemorph/MeshWeaver.Crm", packages: ("Crm", null));
        SealedSyncReconcile.IsSuperseded(unknown, [unknown, Plugins(("Crm", "4.1.7"))]).Should().BeFalse();
        SealedSyncReconcile.IsSuperseded(Moved, [Moved, Plugins(("Crm", "not-a-version"))]).Should().BeFalse();
    }

    [Fact]
    public void WithoutAPerPackageListing_OrUnsealed_NothingIsPassedOver()
    {
        var unlisted = Source("crm", "Systemorph/MeshWeaver.Crm", listed: false, packages: ("Crm", "4.0.3"));
        SealedSyncReconcile.IsSuperseded(unlisted, [unlisted, Plugins(("Crm", "4.1.7"))]).Should().BeFalse();

        var empty = Source("crm", "Systemorph/MeshWeaver.Crm");
        SealedSyncReconcile.IsSuperseded(empty, [empty, Plugins(("Crm", "4.1.7"))]).Should().BeFalse();

        var unsealedRival = Source("plugins", "Systemorph/MeshWeaver.Plugins", isSealed: false, packages: ("Crm", "4.1.7"));
        SealedSyncReconcile.IsSuperseded(Moved, [Moved, unsealedRival]).Should().BeFalse(
            "only a SEALED rival can stand in for the source");
    }

    [Fact]
    public void ASourceNeverSupersedesItself()
    {
        var self = Source("crm", "Systemorph/MeshWeaver.Crm", packages: [("Crm", "4.0.3"), ("Crm", "4.1.0")]);
        SealedSyncReconcile.IsSuperseded(self, [self]).Should().BeFalse();
    }
}
