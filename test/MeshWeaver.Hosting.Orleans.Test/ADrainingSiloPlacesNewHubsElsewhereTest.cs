using System;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime.Placement;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// (#9479) During a roll the outgoing pod stays <c>Active</c> for its whole drain, and its live circuits
/// keep asking for nodes. A per-node hub activated from there must come up on a silo that stays,
/// or it serves the outgoing build until the pod is gone — a recycle included.
/// </summary>
public class ADrainingSiloPlacesNewHubsElsewhereTest(TwoSiloCacheUpdateFixture fixture)
    : IClassFixture<TwoSiloCacheUpdateFixture>
{
    /// <summary>
    /// A node recycled and re-opened from silo B comes back on B while B is healthy (the control), on A
    /// once B drains, and on B again when A drains too, because then there is nowhere better.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ANodeOpenedFromADrainingSilo_ComesUpOnTheSiloThatStays()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(170));
        var ct = deadline.Token;
        var cluster = fixture.Cluster;
        var siloA = DrainTestSteps.SiloServices(cluster, 0);
        var siloB = DrainTestSteps.SiloServices(cluster, 1);
        siloB.GetRequiredKeyedService<IPlacementDirector>(
                typeof(global::Orleans.Runtime.PreferLocalPlacement))
            .Should().BeOfType<DrainAwarePreferLocalPlacementDirector>("the silo runs the platform's director");

        var ns = $"drain-placement-{Guid.NewGuid():N}";
        var healthy = await DrainTestSteps.NodeOn(siloB, ns, "Healthy", ct);
        var moved = await DrainTestSteps.NodeOn(siloB, ns, "Moved", ct);
        var noChoice = await DrainTestSteps.NodeOn(siloB, ns, "NoChoice", ct);

        await ReopenFrom(siloB, healthy, ct);
        DrainTestSteps.Hosts(siloB, healthy).Should().BeTrue("NEGATIVE CONTROL: a healthy silo still places its own hubs");

        await DrainTestSteps.BeginDrainSeenBy(siloB, cluster.Silos[1].SiloAddress, [siloA], ct);
        await ReopenFrom(siloB, moved, ct);
        // B first: a hub on the leaving silo and a hub that is nowhere are different defects.
        DrainTestSteps.Hosts(siloB, moved).Should().BeFalse("the hub does not come up on the silo that is leaving");
        DrainTestSteps.Hosts(siloA, moved).Should().BeTrue("the hub comes up on the silo that stays");
        DrainTestSteps.Hosts(siloB, noChoice).Should().BeTrue("a hub that is already up is not moved by the drain");

        await DrainTestSteps.BeginDrainSeenBy(siloA, cluster.Silos[0].SiloAddress, [siloB], ct);
        await ReopenFrom(siloB, noChoice, ct);
        DrainTestSteps.Hosts(siloB, noChoice).Should().BeTrue("with every silo draining the hub is placed here as before");
    }

    /// <summary>Recycles the node and opens it again, both from <paramref name="silo"/>.</summary>
    private static async Task ReopenFrom(IServiceProvider silo, string path, CancellationToken ct)
    {
        var hub = silo.GetRequiredService<IMessageHub>().NodeOperationIssuingHub();
        var access = silo.GetRequiredService<AccessService>();
        // Every node here is up on this silo. Its hub must be GONE before the ping: the recycle's own read can
        // be answered while the old activation still winds down, and that one refuses the ping.
        var old = silo.GetRequiredService<IMessageHub>().GetHostedHub(new Address(path), HostedHubCreation.Never);
        Assert.NotNull(old);
        await access.RunAsSystem(() => hub.RecycleNode(path, reason: "test: re-place the hub"))
            .DefaultIfEmpty().LastAsync().Timeout(TestTimeouts.CrossSilo).Await(ct);
        await old.DisposalCompleted.DefaultIfEmpty().LastAsync().Timeout(TestTimeouts.CrossSilo).Await(ct);
        await access.RunAsSystem(() => hub.Observe(new PingRequest(), o => o.WithTarget(new Address(path))))
            .Should().Within(TestTimeouts.CrossSilo)
            .Emit($"{path} answers after its recycle", ct);
    }
}

/// <summary>
/// The way around the placement director (#9479): a message that already names the draining silo never asks
/// for a placement, and Orleans creates the missing activation on the silo it names. Its own cluster,
/// because a drain cannot be undone.
/// </summary>
public class ADrainingSiloKeepsNoHubItIsAddressedForTest(TwoSiloCacheUpdateFixture fixture)
    : IClassFixture<TwoSiloCacheUpdateFixture>
{
    /// <summary>
    /// Silo A pings the node while it lives on B, and so remembers B. The node's activation then ends while B
    /// drains, and A pings again. The hub must still come up on A.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ANodeReachedThroughAStaleAddress_ComesUpOnTheSiloThatStays()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(170));
        var ct = deadline.Token;
        var cluster = fixture.Cluster;
        var siloA = DrainTestSteps.SiloServices(cluster, 0);
        var siloB = DrainTestSteps.SiloServices(cluster, 1);

        var path = await DrainTestSteps.NodeOn(siloB, $"drain-stale-{Guid.NewGuid():N}", "Stale", ct);
        await Ping(siloA, path, ct);
        DrainTestSteps.Hosts(siloB, path).Should().BeTrue("the precondition: silo A reached the hub on B");

        await DrainTestSteps.BeginDrainSeenBy(siloB, cluster.Silos[1].SiloAddress, [siloA], ct);
        await EndActivation(siloB, path, ct);
        DrainTestSteps.Hosts(siloB, path).Should().BeFalse("the precondition: nothing hosts the node now");

        await Ping(siloA, path, ct);
        DrainTestSteps.Hosts(siloB, path).Should().BeFalse("a leaving silo brings up no new hub, whoever addressed it");
        DrainTestSteps.Hosts(siloA, path).Should().BeTrue("the hub comes up on the silo that stays");
    }

    /// <summary>Disposes the hub on <paramref name="silo"/> and waits until its activation is completely gone.</summary>
    private static async Task EndActivation(IServiceProvider silo, string path, CancellationToken ct)
    {
        var mesh = silo.GetRequiredService<IMessageHub>();
        var old = mesh.GetHostedHub(new Address(path), HostedHubCreation.Never);
        Assert.NotNull(old);
        var gone = old.Configuration.Get<GrainDeactivationCompleted>();
        Assert.NotNull(gone);
        silo.GetRequiredService<AccessService>().RunAsSystem(() => Observable.Defer(() => Observable.Return(
                mesh.NodeOperationIssuingHub().Post(
                    new DisposeRequest { Reason = "test: end the activation" }, o => o.WithTarget(new Address(path))))))
            .Subscribe();
        await gone.Deactivated.DefaultIfEmpty().LastAsync().Timeout(TestTimeouts.CrossSilo).Await(ct);
    }

    private static async Task Ping(IServiceProvider silo, string path, CancellationToken ct)
    {
        var hub = silo.GetRequiredService<IMessageHub>().NodeOperationIssuingHub();
        await silo.GetRequiredService<AccessService>()
            .RunAsSystem(() => hub.Observe(new PingRequest(), o => o.WithTarget(new Address(path))))
            .Should().Within(TestTimeouts.CrossSilo)
            .Emit($"{path} answers", ct);
    }
}
