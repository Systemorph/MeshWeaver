using System.Collections.Immutable;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh.Services;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🚨 A held build is never replaced by an OLDER or an unprovable bundle. Measured on a client test
/// instance (2026-11-29), one underwriting NodeType, three record versions:
/// <list type="bullet">
/// <item>v446: adopted the 4.4.0 bundle, fingerprint <c>5f3aab2f9346e588</c>
///   (<see cref="BuildProvenance.AdoptedVerified"/>);</item>
/// <item>v459: an installed dependency's sources moved the live fingerprint to <c>f9a81269efac0e43</c>;
///   the record went <see cref="BuildProvenance.StaleAdopted"/>, holding and serving 4.4.0 under a
///   delivery hold, which is correct;</item>
/// <item>v461: an OLDER, fingerprint-less 4.3.0 bundle (MVID <c>77740d87…</c>) replaced it, and the
///   owner's legacy branch stamped it <see cref="BuildProvenance.AdoptedUnverified"/>, with no
///   stale-adoption bound and no hold. The instance served pre-4.4.0 code while the record's current
///   module version read 4.4.0.</item>
/// </list>
/// The replay is <see cref="Replay_V446_V459_V461_TheOlderLegacyBundleIsRefused"/>; each rule then
/// has its own case and a NEGATIVE CONTROL, so no rule can pass by refusing everything.
/// </summary>
public class AHeldBuildIsNeverDowngradedTest
{
    private const string V440Mvid = "9f97c17a92fd41f4bdff8ee15535c08a";
    private const string V430Mvid = "77740d87e7dd49b692c4f48f9b6921d0";
    private const string AdoptedFingerprint = "5f3aab2f9346e588";
    private const string MovedFingerprint = "f9a81269efac0e43";

    private static readonly ImmutableDictionary<string, long> LiveSources =
        ImmutableDictionary<string, long>.Empty
            .Add("Underwriting/Submission/Source/Submission", 1)
            .Add("Process/Source/ProcessBook", 2);

    /// <summary>v446 — the 4.4.0 bundle adopted and verified.</summary>
    private static NodeTypeDefinition V446() => new()
    {
        CompilationStatus = CompilationStatus.Ok,
        LastCompiledVersion = 446,
        LatestAssemblyCollection = "local",
        LatestAssemblyPath = "Underwriting_Submission/v446-c004e001-030c2e6559e0.dll",
        LatestAssemblyMvid = V440Mvid,
        CompiledFrameworkVersion = PrebuiltAssemblySeeder.LiveFrameworkMvid,
        BuildProvenance = BuildProvenance.AdoptedVerified,
        AdoptedSourceFingerprint = AdoptedFingerprint,
        CurrentSourceFingerprint = AdoptedFingerprint,
        AdoptedModuleVersion = "4.4.0",
        BuiltModuleVersion = "4.4.0",
        BuiltModuleVersionMvid = V440Mvid,
        CurrentModuleVersion = "4.4.0",
        CompiledSources = LiveSources,
        CurrentSourceVersions = LiveSources,
    };

    /// <summary>v459 — the source moved; the 4.4.0 build is held and serving (non-compiling mesh).</summary>
    private static NodeTypeDefinition V459() => V446() with
    {
        BuildProvenance = BuildProvenance.StaleAdopted,
        CurrentSourceFingerprint = MovedFingerprint,
        CompiledSources = null,
        DeliveryHoldReason = "Serving the last build this mesh holds (module version 4.4.0) waiting for a bundle",
    };

    /// <summary>What the 4.3.0 legacy seed wrote for v461 (the coordinates and the adoption
    /// fields), before the owner's stamp judged it.</summary>
    private static NodeTypeDefinition V461Seeded() => V459() with
    {
        LastCompiledVersion = 461,
        LatestAssemblyPath = "Underwriting_Submission/v461-c004e001-9983bab35862.dll",
        LatestAssemblyMvid = V430Mvid,
        AdoptedSourceFingerprint = null,
        AdoptedModuleVersion = "4.3.0",
        BuiltModuleVersion = "4.3.0",
        BuiltModuleVersionMvid = V430Mvid,
        RequestedSourceStampAt = System.DateTimeOffset.UtcNow,
    };

    private static string? Kept(NodeTypeDefinition standing, string mvid, string? fingerprint, string? version)
        => PrebuiltAssemblySeeder.StandingBuildKept(standing, storeHasBytes: true, mvid, null, fingerprint, version);

    // ── The replay ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Replay_V446_V459_V461_TheOlderLegacyBundleIsRefused()
    {
        // v446: the verified 4.4.0 build is kept against the same bytes (premise).
        Kept(V446(), V440Mvid, AdoptedFingerprint, "4.4.0").Should().NotBeNull("the premise: v446 serves 4.4.0");

        // v459 → v461: the 4.3.0 legacy bundle arrives over the StaleAdopted 4.4.0 hold.
        var reason = Kept(V459(), V430Mvid, fingerprint: null, version: "4.3.0");
        reason.Should().NotBeNull("the held 4.4.0 build must keep serving; the 4.3.0 bundle is a downgrade");
        reason.Should().Contain("4.4.0").And.Contain("4.3.0", "the refusal names both versions");

        // And had the seed landed anyway, the owner's stamp must not call it AdoptedUnverified.
        var judged = NodeTypeCompilationHelpers.ApplyAdoptedSourceStamp(
            V461Seeded(), LiveSources, canCompileLocally: false);
        judged.BuildProvenance.Should().NotBe(BuildProvenance.AdoptedUnverified,
            "a legacy bundle OLDER than the live source is proven behind, not of unknown provenance");
        judged.BuildProvenance.Should().Be(BuildProvenance.StaleAdopted);
        judged.DeliveryHoldReason.Should().NotBeNullOrEmpty("the record says it is held");
    }

    [Fact]
    public void ARefusal_IsReportedAsARefusal_AndANoOpKeepIsNot()
    {
        PrebuiltAssemblySeeder.JudgeStandingBuild(V459(), true, V430Mvid, null, null, "4.3.0")
            .Refused.Should().BeTrue("the seeder logs this one at Information");
        var noOp = PrebuiltAssemblySeeder.JudgeStandingBuild(V446(), true, V440Mvid, null, AdoptedFingerprint, "4.4.0");
        noOp.Reason.Should().NotBeNull("the premise: the same bytes under the same stamp are kept");
        noOp.Refused.Should().BeFalse("a re-stamp no-op is not a refusal (Debug)");
    }

    // ── Rule 1: never downgrade ─────────────────────────────────────────────────────────────

    [Fact]
    public void AnOlderBundle_IsRefused_EvenWithAMatchingFingerprint()
        => Kept(V446(), "other", AdoptedFingerprint, "4.3.9").Should().NotBeNull();

    [Fact]
    public void AnOlderBundle_IsRefused_OverAnUnverifiedBuild()
    {
        var standing = V446() with { BuildProvenance = BuildProvenance.AdoptedUnverified, AdoptedSourceFingerprint = null };
        Kept(standing, "other", null, "4.3.0").Should().NotBeNull("a lower module version never replaces the held one");
        Kept(standing, "other", null, "4.5.0").Should().BeNull("NEGATIVE CONTROL: a newer bundle over an unverified build is adopted");
    }

    [Fact]
    public void AnOlderBundle_IsRefused_OverAPendingRecord()
        => Kept(V446() with { CompilationStatus = CompilationStatus.Pending }, "other", null, "4.3.0")
            .Should().NotBeNull("older bytes never settle a record, whatever its status (#4413 is about the same bytes)");

    [Fact]
    public void UnknownVersions_AreNotADowngrade()
    {
        var standing = V446() with
        {
            BuildProvenance = BuildProvenance.AdoptedUnverified, AdoptedSourceFingerprint = null,
            AdoptedModuleVersion = null, BuiltModuleVersion = null, BuiltModuleVersionMvid = null,
        };
        PrebuiltAssemblySeeder.HeldBuildOutranks(standing, null, "4.3.0").Should().BeNull();
        PrebuiltAssemblySeeder.HeldBuildOutranks(V446() with { BuildProvenance = BuildProvenance.AdoptedUnverified, AdoptedSourceFingerprint = null }, null, null)
            .Should().BeNull("an unknown incoming version is not proven lower");
    }

    [Fact]
    public void TheSameBytes_AreLeftToTheReStampRules()
        => Kept(V446() with { BuildProvenance = BuildProvenance.AdoptedUnverified, AdoptedSourceFingerprint = null, CompilationStatus = CompilationStatus.Pending },
                V440Mvid, null, "4.3.0")
            .Should().BeNull("the bytes already serving are never 'downgraded' by themselves; #4413 settles them");

    [Fact]
    public void AMissingStoreBuild_IsNotHeld()
        => PrebuiltAssemblySeeder.StandingBuildKept(V459(), storeHasBytes: false, V430Mvid, null, null, "4.3.0")
            .Should().BeNull("bytes this process cannot load are no build to protect — any bundle beats none");

    // ── Rule 2: a legacy bundle never replaces a fingerprinted build ───────────────────────

    [Fact]
    public void ALegacyBundle_DoesNotReplaceAFingerprintedStaleBuild_EvenWhenNewer()
        => Kept(V459(), "other", null, "4.5.0").Should().NotBeNull();

    [Fact]
    public void ALegacyBundle_StillReplacesALegacyBuild()
        => Kept(V446() with { BuildProvenance = BuildProvenance.AdoptedUnverified, AdoptedSourceFingerprint = null },
                "other", null, "4.4.0")
            .Should().BeNull("NEGATIVE CONTROL: between two unprovable builds of one version the rule says nothing");

    // ── Rule 3: a StaleAdopted hold keeps serving until it is lifted ───────────────────────

    [Fact]
    public void TheHold_IsLifted_ByAMatchingBundleAtTheSameOrANewerVersion()
    {
        Kept(V459(), "other", MovedFingerprint, "4.4.0").Should().BeNull("a rebake of the live source at 4.4.0 lifts it");
        Kept(V459(), "other", MovedFingerprint, "4.4.1").Should().BeNull();
    }

    [Fact]
    public void TheHold_IsNotLifted_ByAMismatchedFingerprint()
        => Kept(V459(), "other", "0000000000000000", "4.4.1").Should().NotBeNull();

    [Fact]
    public void TheHold_IsNotLifted_ByAMatchingBundleOfAnOlderOrUnknownVersion()
    {
        Kept(V459(), "other", MovedFingerprint, "4.3.0").Should().NotBeNull();
        Kept(V459(), "other", MovedFingerprint, null).Should().NotBeNull("an unknown version cannot be shown not lower");
    }

    [Fact]
    public void TheHold_FallsBackToTheAdoptedVersion_ForARecordWithoutTheBuiltPair()
    {
        var older = V459() with { BuiltModuleVersion = null, BuiltModuleVersionMvid = null };
        Kept(older, "other", null, "4.3.0").Should().NotBeNull();
        PrebuiltAssemblySeeder.HeldModuleVersion(older).Should().Be("4.4.0");
    }

    // ── The owner's stamp: a legacy bundle behind the source is StaleAdopted ────────────────

    [Fact]
    public void LegacyBundleBehindTheSource_IsStaleAdopted_AndDispatchesWhereACompileMayRun()
    {
        var d = NodeTypeCompilationHelpers.ApplyAdoptedSourceStamp(V461Seeded(), LiveSources, canCompileLocally: true);
        d.BuildProvenance.Should().Be(BuildProvenance.StaleAdopted);
        d.CompilationStatus.Should().Be(CompilationStatus.Pending, "the live source is compiled where a compile may run");
        d.CompiledSources.Should().BeNull("IsDirty reads true: the bytes are not of the live source");
    }

    [Fact]
    public void LegacyBundleBehindTheSource_PastTheBound_IsRefused()
        => NodeTypeCompilationHelpers.ApplyAdoptedSourceStamp(
                V461Seeded() with { AdoptedModuleVersion = "4.0.0", CurrentModuleVersion = "4.40" },
                LiveSources, canCompileLocally: false, maxMinorVersionsBehind: 5)
            .BuildProvenance.Should().Be(BuildProvenance.AdoptionRefused,
                "the stale-adoption bound now applies to a legacy bundle too");

    [Theory]
    [InlineData("4.4.0", "4.4")]
    [InlineData("4.4.2", "4.4")]
    [InlineData(null, "4.4")]
    [InlineData("4.3.0", null)]
    public void LegacyBundleNotBehindTheSource_StaysAdoptedUnverified(string? adopted, string? current)
        => NodeTypeCompilationHelpers.ApplyAdoptedSourceStamp(
                V461Seeded() with { AdoptedModuleVersion = adopted, CurrentModuleVersion = current },
                LiveSources, canCompileLocally: false)
            .BuildProvenance.Should().Be(BuildProvenance.AdoptedUnverified,
                "NEGATIVE CONTROL: provenance unknown is still unknown when nothing proves the bundle behind");
}
