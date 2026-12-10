using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Documentation.Test;

/// <summary>
/// 🚨 <b>GHSA-jhxf-6qff-p2jg / CVE-2026-128145 stays fixed on BOTH carriers.</b>
///
/// <para>The advisory (published 2026-12-10, High — validating crafted JSON or CBOR input burns CPU)
/// hits two different things, and a fix for one says nothing about the other:</para>
/// <list type="number">
/// <item><b>The package</b> <c>Microsoft.Bcl.Cryptography</c> 10.0.0..10.0.15 and 11.0.0. It reaches
/// MeshWeaver.Plugins at 10.0.2 through <c>Microsoft.IdentityModel.Tokens</c>; no project here
/// resolves it, so nothing in THIS repository's restore ever reports it. Every Plugins build unit
/// that contains Snowflake or PostgreSql.Test failed restore with <c>error NU1903</c> the morning it
/// was published. The lift is the <c>PackageVersion</c> pin plus the versionless direct reference in
/// <c>test/Directory.Build.props</c> (which the Plugins <c>*.Test</c> projects import).</item>
/// <item><b>The shared framework</b> 11.0.0 (System.Text.Json, System.Formats.Cbor). No pin reaches
/// it; the portal-ai base image's runtime does, and that base is content-tagged, so only an edit
/// to its directory rebuilds it. The Dockerfile's <c>DOTNET_RUNTIME_FLOOR</c> is that edit.</item>
/// </list>
/// <para>Either can be undone by an ordinary-looking change — a pin "tidied" back to the transitive
/// version, the orphan-looking direct reference deleted, the floor lowered — and nothing else fails,
/// because core never restores the package. That is what this pins.</para>
/// </summary>
public class BclCryptographyAdvisoryFloorGuard
{
    private static readonly Version PatchedPackage = new(11, 0, 1);
    private static readonly Version PatchedRuntime = new(11, 0, 1);

    /// <summary>The advisory's affected ranges for the package: 10.0.0..10.0.15 and exactly 11.0.0.</summary>
    internal static bool IsAffected(Version v) =>
        (v.Major == 10 && v.Minor == 0 && v.Build <= 15) || v == new Version(11, 0, 0);

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(RepoPaths.Root, relative));

    [Fact]
    public void TheCentralPinIsOutsideTheAffectedRange()
    {
        var m = Regex.Match(Read("Directory.Packages.props"),
            @"<PackageVersion\s+Include=""Microsoft\.Bcl\.Cryptography""\s+Version=""([^""]+)""");
        Assert.True(m.Success,
            "Directory.Packages.props no longer pins Microsoft.Bcl.Cryptography — MeshWeaver.Plugins' "
            + "Microsoft.IdentityModel.Tokens consumers fall back to 10.0.2 (GHSA-jhxf-6qff-p2jg) and every "
            + "unit containing them fails restore with NU1903.");
        var v = Version.Parse(m.Groups[1].Value);
        Assert.False(IsAffected(v), $"Microsoft.Bcl.Cryptography is pinned at {v}, inside the advisory's range.");
        Assert.True(v >= PatchedPackage, $"Microsoft.Bcl.Cryptography {v} is below the patched {PatchedPackage} on the net11.0 line.");
    }

    [Fact]
    public void TheTestTreeLiftsTheTransitive()
    {
        // A bare PackageVersion is INERT for a transitive-only package (transitive pinning is unset);
        // the versionless direct reference is what moves the graph for every project importing this file.
        Assert.Matches(
            @"<PackageReference\s+Include=""Microsoft\.Bcl\.Cryptography""\s+PrivateAssets=""all""\s*/>",
            Read(Path.Combine("test", "Directory.Build.props")));
    }

    [Fact]
    public void ThePortalAiBaseRefusesAnAffectedRuntime()
    {
        var dockerfile = Read(Path.Combine("deploy", "base-images", "portal-ai", "Dockerfile"));
        var m = Regex.Match(dockerfile, @"^\s*ARG\s+DOTNET_RUNTIME_FLOOR\s*=\s*(\S+)\s*$", RegexOptions.Multiline);
        Assert.True(m.Success, "deploy/base-images/portal-ai/Dockerfile no longer declares ARG DOTNET_RUNTIME_FLOOR.");
        var floor = Version.Parse(m.Groups[1].Value);
        Assert.True(floor >= PatchedRuntime, $"the base's runtime floor {floor} admits the affected runtime 11.0.0.");
        // The ARG alone asserts nothing: the RUN step that compares the resolved runtime against it must follow.
        Assert.Contains("$DOTNET_RUNTIME_FLOOR", dockerfile[m.Index..], StringComparison.Ordinal);
        Assert.Contains("Microsoft.NETCore.App", dockerfile[m.Index..], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("10.0.2", true)]
    [InlineData("10.0.15", true)]
    [InlineData("10.0.16", false)]
    [InlineData("11.0.0", true)]
    [InlineData("11.0.1", false)]
    public void TheRangeMatchesTheAdvisory(string version, bool affected) =>
        Assert.Equal(affected, IsAffected(Version.Parse(version)));
}
