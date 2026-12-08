using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// MeshWeaver#8765, second occurrence (public instance, 2026-12-08 06:32–06:44Z): a module generation
/// raising the Hosting package's platform floor went live while the fleet-watch sweeper's address lived on
/// an OUTGOING-build pod. That pod could not load the type, so the activation served only the below-floor
/// card; every self-heal recycle re-placed it on the same pod, and the sweep stood still until that pod
/// drained, although two replacement pods were Active. The drain hand-off (#8775) never ran: nothing was
/// draining.
///
/// <para>The rule pinned here: a below-floor activation is MARKED (the overlay's
/// <see cref="HostDrainExtensions.LeaveWhenBelowFloor"/>), and the grain hands a marked address to a silo of
/// the replacement cohort whose build is KNOWN and is not this process's own
/// (<see cref="DrainHandOffTarget.ChooseAnotherBuild"/>) — never to a silo of the same build, which is below
/// the same floor.</para>
///
/// <para><b>Negative controls</b> (each verified by reverting it): without <c>.LeaveWhenBelowFloor()</c> in
/// <c>WithBelowPackageFloorOverlay</c> the overlay case fails at the mark; with <c>ChooseAnotherBuild</c>
/// returning the plain cohort pick the same-build and unknown-build cases fail.</para>
/// </summary>
public class BelowFloorActivationLeavesForANewerBuildTest : HubTestBase
{
    private const string Old = "4.0.15135+aaaaaaa";
    private const string New = "4.0.15147+bbbbbbb";

    private static SiloAddress Silo(int host, int generation) =>
        SiloAddress.FromParsableString($"10.0.0.{host}:11111@{generation}");

    /// <summary>Registers the process-wide signal the way the mesh does (one singleton).</summary>
    /// <param name="output">The xUnit output helper.</param>
    public BelowFloorActivationLeavesForANewerBuildTest(ITestOutputHelper output) : base(output)
    {
        Services.AddSingleton<HostDrainSignal>();
    }

    /// <summary>The incident's cluster: this old-build pod, one more old, two replacements — the pick is a replacement.</summary>
    [Fact]
    public void ABelowFloorActivation_OnAnOutgoingPod_GoesToTheReplacementBuild()
    {
        var otherOld = Silo(2, 110);
        var new1 = Silo(3, 500);
        var new2 = Silo(4, 520);
        SiloAddress[] candidates = [otherOld, new1, new2];
        var builds = new Dictionary<SiloAddress, string?> { [otherOld] = Old, [new1] = New, [new2] = New };

        foreach (var key in Enumerable.Range(0, 50).Select(i => $"Hosting/Singleton{i}").Append("Hosting/PlatformBuilds"))
            DrainHandOffTarget.ChooseAnotherBuild(key, candidates, s => builds[s], Old)
                .Should().BeOneOf(new[] { new1, new2 }, "only a silo of the newer build can load the type");
    }

    /// <summary>Only same-build peers (no roll in flight): the address stays — they are below the same floor.</summary>
    [Fact]
    public void WithOnlySameBuildPeers_TheAddressStays()
    {
        SiloAddress[] peers = [Silo(2, 110), Silo(3, 120)];
        foreach (var key in new[] { "a", "Hosting/PlatformBuilds", "x/y" })
            DrainHandOffTarget.ChooseAnotherBuild(key, peers, _ => Old, Old).Should().BeNull(
                "moving to a silo of this process's build cannot meet the floor this process misses");
    }

    /// <summary>A peer of unknown build is never a below-floor target, and no peer at all is no target.</summary>
    [Fact]
    public void AnUnknownBuild_OrNoPeer_IsNoTarget()
    {
        SiloAddress[] unknown = [Silo(2, 900)];
        DrainHandOffTarget.ChooseAnotherBuild("k", unknown, _ => null, Old).Should().BeNull(
            "an unknown build may be below the same floor");
        DrainHandOffTarget.ChooseAnotherBuild("k", [], _ => New, Old).Should().BeNull();
        DrainHandOffTarget.ChooseAnotherBuild("k", [Silo(3, 900)], _ => Old, "").Should().BeNull(
            "a process that cannot name its own build cannot tell a newer build from its own");
    }

    /// <summary>
    /// When THIS process is the replacement build and only outgoing peers remain, the cohort is this
    /// process's own build — the address stays rather than moving to an older build.
    /// </summary>
    [Fact]
    public void OnTheNewestBuild_TheAddressDoesNotMoveToAnOlderOne()
    {
        var newer = Silo(3, 500);
        var older = Silo(2, 100);
        var builds = new Dictionary<SiloAddress, string?> { [newer] = New, [older] = Old };
        foreach (var key in new[] { "a", "b", "Hosting/PlatformBuilds" })
            DrainHandOffTarget.ChooseAnotherBuild(key, [newer, older], s => builds[s], New).Should().BeNull(
                "the newest-started peer runs this process's own build, which is the cohort");
    }

    /// <summary>
    /// The overlay a below-floor replica serves MARKS its hub with the process's signal, a hub without it
    /// is not marked, and the mark ends with the hub.
    /// </summary>
    [Fact]
    public async Task TheBelowFloorOverlay_MarksItsHub_AndTheMarkEndsWithTheHub()
    {
        var ct = TestContext.Current.CancellationToken;
        var signal = Mesh.ServiceProvider.GetRequiredService<HostDrainSignal>();
        var overlay = NodeTypeEnrichmentHelpers.WithBelowPackageFloorOverlay(
            MeshNode.FromPath("Hosting/PlatformBuilds"), "Hosting/PlatformBuildInbox", "v1",
            "package 'Hosting' requires platform ≥ 4.0.15142; this instance runs 4.0.15135", null);
        overlay.HubConfiguration.Should().NotBeNull();

        var marked = Mesh.GetHostedHub(new Address("below-floor", "1"), overlay.HubConfiguration!);
        var plain = Mesh.GetHostedHub(new Address("meets-floor", "1"), c => c);

        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Where(_ => signal.IsBelowFloor(marked.Address))
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the overlay's initialization marks the hub below the floor", ct);
        signal.IsBelowFloor(plain.Address).Should().BeFalse("a hub that loaded its type is not marked");
        signal.MustLeave(marked.Address).Should().BeFalse("the mark is not a drain: no drain began");

        marked.Dispose();
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Where(_ => !signal.IsBelowFloor(marked.Address))
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the mark is cleared when the marked hub is disposed", ct);
    }
}
