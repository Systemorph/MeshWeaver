#pragma warning disable CS1591

using System.Collections.Immutable;
using System.Linq;
using MeshWeaver.GitSync;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// <see cref="SeedPackages.NeededUpstream"/> — a satellite's gate installs the upstream packages its
/// own packages REACH, never the whole upstream publication. The guard for "a satellite's gate time
/// is constant as the upstream adds packages": an upstream package nothing reaches is not installed,
/// however many there are; a transitive one is; a ranged <c>requires</c> is an edge.
/// </summary>
public class SeedInstallsOnlyTheClosureTest
{
    private static PackageManifest Package(string id, params string[] requires) =>
        new()
        {
            Id = id,
            Name = id,
            Kind = PackageKind.NodeRepo,
            TargetPartition = id,
            SourceFolder = id,
            Version = "sha",
            Requires = requires.ToImmutableList(),
        };

    private static readonly RepoSnapshot NoFiles = new("sha", []);

    private static ImmutableHashSet<string> Ids(params string[] ids) =>
        ids.ToImmutableHashSet(System.StringComparer.Ordinal);

    [Fact]
    public void AnUpstreamNothingReaches_IsNotInstalled_ATransitiveOneIs()
    {
        // Own: Treaty → Crm@^4 (upstream) → Store (upstream). Games and TvHome are upstream and
        // reached by nothing — the AppleMusic/Games/ThreeBody shape measured on Reinsurance.
        var packages = new[]
        {
            Package("Treaty", "Crm@^4.0.0"),
            Package("Crm", "Store@^4.0.0"),
            Package("Store"),
            Package("Games", "Store"),
            Package("TvHome"),
        };
        var needed = SeedPackages.NeededUpstream(
            packages, NoFiles, Ids("Crm", "Store", "Games", "TvHome"));
        Assert.Equal(["Crm", "Store"], needed.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void AddingUpstreamPackages_ChangesNothingTheRepoInstalls()
    {
        var own = Package("Treaty", "Store");
        var small = SeedPackages.NeededUpstream(
            [own, Package("Store"), Package("A")], NoFiles, Ids("Store", "A"));
        var upstream = Enumerable.Range(0, 200).Select(i => Package($"U{i:000}", "Store")).ToList();
        var large = SeedPackages.NeededUpstream(
            [own, Package("Store"), Package("A"), .. upstream], NoFiles,
            Ids(["Store", "A", .. upstream.Select(p => p.Id)]));
        Assert.Equal(small.OrderBy(x => x), large.OrderBy(x => x));
        Assert.Equal(["Store"], large.ToArray());
    }

    [Fact]
    public void NoSeed_NothingIsNeeded()
    {
        Assert.Empty(SeedPackages.NeededUpstream([Package("Treaty")], NoFiles, Ids()));
    }
}
