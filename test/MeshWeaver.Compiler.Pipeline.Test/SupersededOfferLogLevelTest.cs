using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh.Services;
using Xunit;
using static MeshWeaver.Graph.Configuration.PrebuiltAssemblySeeder;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// MeshWeaver#9045 — a prebuilt bundle OLDER than the build a type already serves, verified on the
/// live sources, is declined quietly (<see cref="PrebuiltAssemblySeeder.IsSupersededOffer"/>):
/// measured 824 "DECLINED before writing … Rebake this package" Warnings in 6 h on the public
/// instance for types whose record read AdoptedVerified at the newer, matching build. Every case
/// the rule cannot decide keeps the Warning.
/// </summary>
public class SupersededOfferLogLevelTest
{
    private const string Live = "656d417ce24da342";

    private static NodeTypeDefinition Verified(string? adoptedVersion = "4.5.0", string? adoptedFingerprint = Live,
        BuildProvenance provenance = BuildProvenance.AdoptedVerified) => new()
    {
        BuildProvenance = provenance,
        AdoptedModuleVersion = adoptedVersion,
        AdoptedSourceFingerprint = adoptedFingerprint,
        CurrentSourceFingerprint = Live,
        CurrentModuleVersion = "4.5.0",
    };

    /// <summary>THE MEASURED CASE: 4.4.1 offered to a type serving 4.5.0 verified on the live sources.</summary>
    [Theory]
    [InlineData("4.4.1")]
    [InlineData("4.5")]
    [InlineData("v3.9.9")]
    [InlineData("4.4.1-ci.12")]
    public void OlderOffer_OverAVerifiedMatchingBuild_IsSuperseded(string offered)
        => Assert.True(IsSupersededOffer(Verified(adoptedVersion: "4.5.1"), offered, Live));

    /// <summary>Negative controls — the Warning (and its rebake advice) stays.</summary>
    [Theory]
    [InlineData("4.5.0")]               // same version: not older
    [InlineData("4.6.0")]               // NEWER offer whose fingerprint disagrees: a real stale bake
    [InlineData("221c6c286785ddf2")]    // a content hash: not a version, undecidable
    [InlineData("12ab")]                // digits then letters: a word, undecidable
    [InlineData(" ")]                   // blank: undecidable
    [InlineData("4.5.0-ci.1")]          // CORE-ONLY: a pre-release of the adopted 4.5.0 compares equal, not older (#9508)
    [InlineData("4.5.0.1")]             // four parts: not a SemVer core, undecidable
    [InlineData("vv4.4.1")]             // ONE leading v, as MajorOf reads it: undecidable
    [InlineData(null)]
    public void OfferNotOlder_OrUndecidable_KeepsTheWarning(string? offered)
        => Assert.False(IsSupersededOffer(Verified(), offered, Live));

    /// <summary>The adopted build is NOT verified on the live sources: the decline may need action.</summary>
    [Fact]
    public void AdoptedFingerprintDisagreesWithLive_KeepsTheWarning()
        => Assert.False(IsSupersededOffer(Verified(adoptedFingerprint: "05e0244a02cd4108"), "4.4.1", Live));

    /// <summary>Matching fingerprints are not enough: the record must carry the VERIFIED verdict.</summary>
    [Theory]
    [InlineData(BuildProvenance.AdoptedUnverified)]
    [InlineData(BuildProvenance.StaleAdopted)]
    [InlineData(BuildProvenance.AdoptionRefused)]
    [InlineData(BuildProvenance.Compiled)]
    public void NotVerified_EvenWithMatchingFingerprints_KeepsTheWarning(BuildProvenance provenance)
        => Assert.False(IsSupersededOffer(Verified(provenance: provenance), "4.4.1", Live));

    /// <summary>A version part that is not a plain number (a sign, a space) is undecidable.</summary>
    [Theory]
    [InlineData("4.+4.1")]
    [InlineData("4. 4.1")]
    [InlineData("4.4.1.0")]
    public void AnUnparseableOffer_KeepsTheWarning(string offered)
        => Assert.False(IsSupersededOffer(Verified(), offered, Live));

    /// <summary>A compiled build (no adoption recorded) has no adopted version to be older than.</summary>
    [Fact]
    public void NothingAdopted_KeepsTheWarning()
        => Assert.False(IsSupersededOffer(new NodeTypeDefinition { CurrentSourceFingerprint = Live }, "4.4.1", Live));
}
