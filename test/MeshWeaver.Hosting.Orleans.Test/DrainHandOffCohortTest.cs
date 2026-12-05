using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Metadata;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// MeshWeaver#8765: a draining silo hands its instance singletons to the REPLACEMENT cohort — the
/// silos of the build the most recently started candidate runs — never to a silo of the build that is
/// leaving. Measured on the control instance 2026-12-04: the fleet-watch sweeper was handed to an
/// outgoing-build pod that could not load its NodeType, and the sweep stood still for about 13 minutes
/// while two replacement pods were Active.
/// </summary>
public class DrainHandOffCohortTest
{
    private const string Old = "4.0.14928+aaaaaaa";
    private const string New = "4.0.14943+bbbbbbb";

    private static SiloAddress Silo(int host, int generation) =>
        SiloAddress.FromParsableString($"10.0.0.{host}:11111@{generation}");

    /// <summary>
    /// A key whose plain rendezvous pick is an OLD-build silo — so a case that passes proves the cohort
    /// rule overrode the hash, not that the hash happened to agree.
    /// </summary>
    private static string KeyWhoseRendezvousPicksAnOldSilo(
        IReadOnlyCollection<SiloAddress> all, ISet<SiloAddress> old) =>
        Enumerable.Range(0, 1000).Select(i => $"Hosting/Singleton{i}")
            .First(key => old.Contains(DrainHandOffTarget.Choose(key, all)!));

    /// <summary>The incident's shape: two outgoing silos, two replacements; the pick is a replacement.</summary>
    [Fact]
    public void DuringARoll_TheSingletonGoesToTheReplacementBuild_EvenWhereTheHashPrefersAnOutgoingSilo()
    {
        var old1 = Silo(1, 100);
        var old2 = Silo(2, 110);
        var new1 = Silo(3, 500);
        var new2 = Silo(4, 520);
        SiloAddress[] all = [old1, old2, new1, new2];
        var builds = new Dictionary<SiloAddress, string?>
        {
            [old1] = Old, [old2] = Old, [new1] = New, [new2] = New,
        };
        var key = KeyWhoseRendezvousPicksAnOldSilo(all, new HashSet<SiloAddress> { old1, old2 });

        var target = DrainHandOffTarget.Choose(key, all, s => builds[s]);

        target.Should().BeOneOf(new[] { new1, new2 },
            "the newest candidate runs the incoming build, so only that build's silos are eligible");
        DrainHandOffTarget.Choose(key, all.Reverse(), s => builds[s]).Should().Be(target,
            "every process still ranks the candidates for one address the same way");
    }

    /// <summary>A roll BACK: the replacement build carries the LOWER version and is still the cohort.</summary>
    [Fact]
    public void DuringARollBack_TheCohortIsTheNewestStartedSilos_NotTheHighestVersion()
    {
        var leaving = Silo(1, 100);
        var incoming = Silo(2, 900);
        var builds = new Dictionary<SiloAddress, string?> { [leaving] = New, [incoming] = Old };
        foreach (var key in new[] { "a", "b", "Hosting/PlatformBuilds", "x/y/z" })
            DrainHandOffTarget.Choose(key, [leaving, incoming], s => builds[s]).Should().Be(incoming);
    }

    /// <summary>One build across the cluster: the pick is exactly the plain rendezvous pick.</summary>
    [Fact]
    public void WithOneBuild_ThePickIsThePlainRendezvousPick()
    {
        var silos = Enumerable.Range(1, 6).Select(i => Silo(i, 100 + i)).ToArray();
        foreach (var key in new[] { "Hosting/PlatformBuilds", "a/b", "x" })
            DrainHandOffTarget.Choose(key, silos, _ => New).Should().Be(DrainHandOffTarget.Choose(key, silos));
    }

    /// <summary>
    /// The first roll onto this rule: the outgoing silos publish no build at all. The silos that DO
    /// publish one are the only eligible ones, whichever started last.
    /// </summary>
    [Fact]
    public void ASiloThatPublishesNoBuild_IsEligibleOnlyWhenNoBuildIsKnown()
    {
        var unknownNewest = Silo(1, 999);
        var unknownOld = Silo(2, 100);
        var known = Silo(3, 500);
        SiloAddress[] all = [unknownNewest, unknownOld, known];
        var builds = new Dictionary<SiloAddress, string?> { [unknownNewest] = null, [unknownOld] = null, [known] = New };
        foreach (var key in new[] { "a", "b", "c", "Hosting/PlatformBuilds" })
            DrainHandOffTarget.Choose(key, all, s => builds[s]).Should().Be(known);

        foreach (var key in new[] { "a", "b", "c" })
            DrainHandOffTarget.Choose(key, all, _ => null).Should().Be(DrainHandOffTarget.Choose(key, all),
                "with no build known the rule is exactly the previous one");
    }

    /// <summary>No candidate, no target — the address stays where it is.</summary>
    [Fact]
    public void NoCandidate_NoTarget() =>
        DrainHandOffTarget.Choose("k", [], _ => New).Should().BeNull();

    /// <summary>The manifest reader: present, absent silo, absent grain, absent key, blank value.</summary>
    [Fact]
    public void BuildOf_ReadsThePublishedProperty_AndNothingElse()
    {
        var silo = Silo(1, 1);
        var other = Silo(2, 2);
        var grainType = GrainType.Create("meshhub");
        var foreign = GrainType.Create("other");
        ClusterManifest Manifest(Dictionary<string, string> properties) => new(
            MajorMinorVersion.Zero,
            ImmutableDictionary<SiloAddress, GrainManifest>.Empty.Add(silo, new GrainManifest(
                ImmutableDictionary<GrainType, GrainProperties>.Empty.Add(grainType,
                    new GrainProperties(properties.ToImmutableDictionary(StringComparer.Ordinal))),
                ImmutableDictionary<GrainInterfaceType, GrainInterfaceProperties>.Empty)));

        var published = Manifest(new() { [PlatformBuildGrainPropertyAttribute.Key] = New });
        PlatformBuildGrainPropertyAttribute.BuildOf(published, silo, grainType).Should().Be(New);
        PlatformBuildGrainPropertyAttribute.BuildOf(published, other, grainType).Should().BeNull();
        PlatformBuildGrainPropertyAttribute.BuildOf(published, silo, foreign).Should().BeNull();
        PlatformBuildGrainPropertyAttribute.BuildOf(Manifest(new()), silo, grainType).Should().BeNull();
        PlatformBuildGrainPropertyAttribute.BuildOf(
            Manifest(new() { [PlatformBuildGrainPropertyAttribute.Key] = " " }), silo, grainType).Should().BeNull();
        PlatformBuildGrainPropertyAttribute.BuildOf(null, silo, grainType).Should().BeNull();
    }
}

/// <summary>
/// The publication end to end: every silo of a real cluster learns the build every OTHER silo runs
/// from the grain manifest it already exchanges (MeshWeaver#8765).
/// </summary>
public class PlatformBuildInTheGrainManifestTest(TwoSiloCacheUpdateFixture fixture)
    : IClassFixture<TwoSiloCacheUpdateFixture>
{
    /// <summary>Silo A reads silo B's build for the hub grain type, and it is this process's build.</summary>
    [Fact(Timeout = 120_000)]
    public async Task EachSilo_ReadsThePeersPlatformBuild_FromTheGrainManifest()
    {
        var ct = TestContext.Current.CancellationToken;
        var cluster = fixture.Cluster;
        var siloA = DrainTestSteps.SiloServices(cluster, 0);
        var peer = cluster.Silos[1].SiloAddress;
        var manifests = siloA.GetRequiredService<IClusterManifestProvider>();
        var grainType = siloA.GetRequiredService<GrainTypeResolver>().GetGrainType(typeof(MessageHubGrain));

        await Observable.Interval(TimeSpan.FromMilliseconds(100))
            .Select(_ => PlatformBuildGrainPropertyAttribute.BuildOf(manifests.Current, peer, grainType))
            .Where(build => build is not null)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("silo A learns the build silo B publishes", ct);

        PlatformBuildGrainPropertyAttribute.BuildOf(manifests.Current, peer, grainType)
            .Should().Be(PlatformBuildInfo.PlatformVersion,
                "both silos run in this process, so the published build is this process's own");
    }
}
