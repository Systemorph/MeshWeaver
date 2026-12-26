#pragma warning disable CS1591

using System.Collections.Immutable;
using System.Linq;
using MeshWeaver.GitSync;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// <see cref="GateShardPlan"/> — the fan-out that took the node-repo gate off its 30-minute cap
/// (the portal/nodeops tax of MeshWeaver#2543, paid once per install). Two properties have to hold,
/// and each has a way of failing SILENTLY, which is why they are asserted rather than argued:
///
/// <list type="number">
/// <item>the slices are a DISJOINT COVER of the discovered set — a package assigned to no shard is
/// a package nobody gated, and the aggregate job's receipts check is what catches it in CI, but it
/// can only catch what the plan actually emits;</item>
/// <item>every shard MOUNTS the forward dependency closure of its own slice — a shard missing a
/// dependency fails its installs and reports a CONTENT-shaped error with a sharding cause.</item>
/// </list>
/// </summary>
public class GateShardPlanTest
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

    private static GateShardPlan.Assignment Assign(
        IReadOnlyList<PackageManifest> packages, int index, int total, params string[] upstream)
    {
        var ordered = LocalNodeRepo.OrderByDependencies(packages, NoFiles);
        return GateShardPlan.Assign(
            ordered, LocalNodeRepo.DependencyMap(packages, NoFiles), new GateShard(index, total),
            upstream.ToImmutableHashSet(StringComparer.Ordinal));
    }

    /// <summary>The population of #10270: 17 packages of the repo, 38 seeded from an upstream. Every
    /// repo package needs two upstreams, and the upstreams chain, so they interleave in the order.</summary>
    private static (PackageManifest[] Packages, string[] Upstream) SeededRepo()
    {
        var upstream = Enumerable.Range(0, 38).Select(i => $"U{i:D2}").ToArray();
        var packages = upstream
            .Select((id, i) => i < 19 ? Package(id) : Package(id, upstream[i - 19]))
            .Concat(Enumerable.Range(0, 17).Select(i =>
                Package($"P{i:D2}", upstream[2 * i], upstream[2 * i + 1])))
            .ToArray();
        return (packages, upstream);
    }

    // ── the parse: a malformed shard must be refused, never silently read as "everything" ──

    [Theory]
    [InlineData("2/4", 2, 4)]
    [InlineData("1/1", 1, 1)]
    public void Parse_AcceptsTheOneBasedForm(string value, int index, int total)
    {
        var (shard, problem) = GateShard.Parse(value);
        Assert.Null(problem);
        Assert.Equal(new GateShard(index, total), shard);
    }

    [Theory]
    [InlineData("4")]        // no total — would otherwise read as shard 4 of everything
    [InlineData("0/4")]      // 0-based off-by-one: the whole first slice would go ungated
    [InlineData("5/4")]      // past the end: an empty slice that looks like a shard doing its share
    [InlineData("2/0")]      // no shards at all
    [InlineData("a/b")]
    public void Parse_RefusesAnythingElse(string value)
    {
        var (shard, problem) = GateShard.Parse(value);
        Assert.Null(shard);
        Assert.NotNull(problem);
    }

    // ── the cover ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void EveryPackageIsGatedByExactlyOneShard()
    {
        var packages = Enumerable.Range(0, 17).Select(i => Package($"P{i:D2}")).ToArray();
        var gated = Enumerable.Range(1, 4)
            .SelectMany(i => Assign(packages, i, 4).Gated.Select(p => p.Id))
            .ToList();

        Assert.Equal(packages.Length, gated.Count);          // no package gated twice
        Assert.Equal(
            packages.Select(p => p.Id).OrderBy(id => id),
            gated.OrderBy(id => id));                        // and none left out
    }

    [Fact]
    public void ShardsAreBalancedToWithinOnePackage()
    {
        // Equal COUNTS is the whole weighting policy — measured on MeshWeaver.Plugins run
        // 33758875713, it lands within 0.4 min of a perfect oracle at every shard count from 2 to
        // 6, while every structural proxy (files, NodeType count, test bytes) loses to it. So the
        // one thing to assert is that the counts really are equal.
        var packages = Enumerable.Range(0, 17).Select(i => Package($"P{i:D2}")).ToArray();
        var counts = Enumerable.Range(1, 4).Select(i => Assign(packages, i, 4).Gated.Count).ToList();
        Assert.True(counts.Max() - counts.Min() <= 1, $"counts were {string.Join(",", counts)}");
    }

    [Fact]
    public void MoreShardsThanPackagesLeavesTheExtraShardsEmpty_NotDuplicated()
    {
        var packages = new[] { Package("A"), Package("B") };
        Assert.Equal(["A"], Assign(packages, 1, 4).Gated.Select(p => p.Id));
        Assert.Equal(["B"], Assign(packages, 2, 4).Gated.Select(p => p.Id));
        Assert.Empty(Assign(packages, 3, 4).Gated);
        Assert.Empty(Assign(packages, 4, 4).Gated);
    }

    /// <summary>
    /// 🚨 A seeded upstream package is installed, never judged, so it must take no place in a slice.
    /// It did: 55 packages were sliced, the shards judged the repo's 17, and the fold refused the run
    /// with "38 fell between the slices" (MeshWeaver#10270).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(12)]
    public void WithASeed_TheSlicesCoverExactlyTheReposOwnPackages(int total)
    {
        var (packages, upstream) = SeededRepo();
        var own = packages.Select(p => p.Id).Except(upstream).OrderBy(id => id).ToArray();
        var shards = Enumerable.Range(1, total).Select(i => Assign(packages, i, total, upstream)).ToList();

        Assert.Equal(own, shards.SelectMany(s => s.Gated).Select(p => p.Id).OrderBy(id => id));
        Assert.All(shards, s => Assert.Equal(own.Length, s.Discovered));
        var counts = shards.Select(s => s.Gated.Count).ToList();
        Assert.True(counts.Max() - counts.Min() <= 1, $"counts were {string.Join(",", counts)}");
    }

    [Fact]
    public void WithASeed_AShardInstallsTheUpstreamsItsSliceReaches_AndNamesThemApart()
    {
        // Leaf (the repo's) → Base (upstream) → Root (upstream); Other is an upstream nothing here needs,
        // Sibling is the repo's own and gated on the other shard.
        var packages = new[]
        {
            Package("Leaf", "Base", "Sibling"), Package("Sibling"),
            Package("Base", "Root"), Package("Root"), Package("Other"),
        };
        var shard = Assign(packages, 2, 2, "Base", "Root", "Other");

        Assert.Equal(["Leaf"], shard.Gated.Select(p => p.Id));
        Assert.Equal(["Sibling"], shard.Support.Select(p => p.Id));
        Assert.Equal(["Base", "Root"], shard.Upstream.Select(p => p.Id).OrderBy(id => id));
        Assert.DoesNotContain("Other", shard.Installed.Select(p => p.Id));
        var order = shard.Installed.Select(p => p.Id).ToList();
        Assert.True(order.IndexOf("Root") < order.IndexOf("Base") && order.IndexOf("Base") < order.IndexOf("Leaf"),
            string.Join(" → ", order));
    }

    // ── the closure ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AShardMountsItsSlicesDependencies_ButDoesNotGateThem()
    {
        // Order: Base → Leaf (the requires edge). With two shards, position 0 (Base) is shard 1's
        // and position 1 (Leaf) is shard 2's — so shard 2 must MOUNT Base without gating it.
        var packages = new[] { Package("Leaf", "Base"), Package("Base") };
        var shard = Assign(packages, 2, 2);

        Assert.Equal(["Leaf"], shard.Gated.Select(p => p.Id));
        Assert.Equal(["Base"], shard.Support.Select(p => p.Id));
        Assert.Equal(["Base", "Leaf"], shard.Installed.Select(p => p.Id));
    }

    [Fact]
    public void TheClosureIsTransitive()
    {
        // Top → Middle → Bottom. A shard that mounted only the DIRECT dependency would fail its
        // install one level down, and the error would name the content rather than the sharding.
        var packages = new[]
        {
            Package("Top", "Middle"), Package("Middle", "Bottom"), Package("Bottom"),
        };
        var shard = Assign(packages, 3, 3);   // position 2 in Bottom → Middle → Top is "Top"

        Assert.Equal(["Top"], shard.Gated.Select(p => p.Id));
        Assert.Equal(["Bottom", "Middle"], shard.Support.Select(p => p.Id));
    }

    [Fact]
    public void TheInstallListKeepsTheRunsDependencyOrder()
    {
        // 🚨 Never the slice's own order and never alphabetical: a support package has to land
        // BEFORE the package that needs it, or the install is refused with the dependency's type
        // "not registered".
        var packages = new[] { Package("Aaa", "Zzz"), Package("Zzz") };
        var shard = Assign(packages, 1, 1);
        Assert.Equal(["Zzz", "Aaa"], shard.Installed.Select(p => p.Id));
    }

    [Fact]
    public void OneShardOfOneGatesEverythingAndSupportsNothing()
    {
        var packages = new[] { Package("Leaf", "Base"), Package("Base") };
        var shard = Assign(packages, 1, 1);
        Assert.Equal(["Base", "Leaf"], shard.Gated.Select(p => p.Id));
        Assert.Empty(shard.Support);
    }

    // ── the receipt ─────────────────────────────────────────────────────────────────────────

    // ── packages the change does not reach (--support): installed where needed, gated by nobody ──

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void PackagesTheChangeDoesNotReach_AreGatedByNoShard_AndTheSlicesStillCoverTheRest(int total)
    {
        var packages = new[] { Package("Store"), Package("AI", "Store"), Package("Crm", "AI"), Package("Mail"), Package("X", "Mail") };
        var ordered = LocalNodeRepo.OrderByDependencies(packages, NoFiles);
        var shards = Enumerable.Range(1, total).Select(i => GateShardPlan.Assign(
            ordered, LocalNodeRepo.DependencyMap(packages, NoFiles), new GateShard(i, total), [], ["Store", "AI"])).ToList();

        Assert.Equal(["Crm", "Mail", "X"], shards.SelectMany(s => s.Gated.Select(p => p.Id)).Order());
        Assert.All(shards, s => Assert.Equal(3, s.Discovered));
        // The shard holding Crm installs both, in dependency order, although nobody gates them.
        var crm = shards.Single(s => s.Gated.Any(p => p.Id == "Crm"));
        Assert.Equal(["Store", "AI"], crm.NotReached.Select(p => p.Id));
        Assert.Equal(["Store", "AI", "Crm"], crm.Installed.Select(p => p.Id).Where(id => id is "Store" or "AI" or "Crm"));
    }

    [Fact]
    public void NoSupportList_GatesEveryPackage()
    {
        var packages = new[] { Package("Store"), Package("AI", "Store") };
        var ordered = LocalNodeRepo.OrderByDependencies(packages, NoFiles);
        var all = GateShardPlan.Assign(ordered, LocalNodeRepo.DependencyMap(packages, NoFiles), new GateShard(1, 1), []);
        Assert.Equal(["Store", "AI"], all.Gated.Select(p => p.Id));
        Assert.Empty(all.NotReached);
        // A name that is no mounted package takes nothing out of the gate.
        var unknown = GateShardPlan.Assign(
            ordered, LocalNodeRepo.DependencyMap(packages, NoFiles), new GateShard(1, 1), [], ["Gone"]);
        Assert.Equal(["Store", "AI"], unknown.Gated.Select(p => p.Id));
    }

    [Fact]
    public void DescribeNamesThePackagesTheChangeDoesNotReachApart()
    {
        var packages = new[] { Package("Store"), Package("AI", "Store"), Package("Crm", "AI") };
        var ordered = LocalNodeRepo.OrderByDependencies(packages, NoFiles);
        var line = GateShardPlan.Describe(new GateShard(2, 2), GateShardPlan.Assign(
            ordered, LocalNodeRepo.DependencyMap(packages, NoFiles), new GateShard(2, 2), [], ["Store"]));
        Assert.Equal("shard 2/2: gating 1 of 2 discovered package(s) — Crm; installing 1 support package(s) gated on "
                     + "another shard: AI; installing 1 package(s) this change does not reach, gated by no shard: Store", line);
    }

    [Fact]
    public void DescribeNamesTheDiscoveredTotalAndBothSets()
    {
        // The aggregate job parses this line from every shard's log and refuses a run whose slices
        // do not cover the discovered set. It therefore has to carry the TOTAL (so a shard that
        // discovered a different tree is detectable) and the slice by NAME.
        var packages = new[] { Package("Leaf", "Base"), Package("Base") };
        var line = GateShardPlan.Describe(new GateShard(2, 2), Assign(packages, 2, 2));

        Assert.Contains("shard 2/2", line);
        Assert.Contains("gating 1 of 2 discovered package(s)", line);
        Assert.Contains("Leaf", line);
        Assert.Contains("Base", line);
    }

    /// <summary>
    /// The whole line, verbatim: gate-shard-merge.py parses it, and its self-test holds this same
    /// text (RECEIPT_WITH_UPSTREAM), so the writer and the reader cannot drift apart unnoticed.
    /// </summary>
    [Fact]
    public void DescribeCountsTheReposPackages_AndNamesTheUpstreamsSeparately()
    {
        var packages = new[] { Package("Leaf", "Base", "Sibling"), Package("Sibling"), Package("Base") };
        Assert.Equal(
            "shard 2/2: gating 1 of 2 discovered package(s) — Leaf; installing 1 support package(s) "
            + "gated on another shard: Sibling; installing 1 upstream package(s) gated by the repo that owns them: Base",
            GateShardPlan.Describe(new GateShard(2, 2), Assign(packages, 2, 2, "Base")));
    }
}
