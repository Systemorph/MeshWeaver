using System;
using System.Threading;
using System.Reactive;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Orleans.Test;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// <b>#10488: a healthy claim stays as it is when a refusal is reported by mistake.</b>
///
/// <para>A refusal can be wrong: another silo can hold a stale address. The owner asks the directory, finds
/// itself, and leaves its activation alone. This matters because ending a healthy activation is not free:
/// measured while this was built, a sender without a cached address took the directory entry in that moment.
/// Here another silo posts without pause, and the hub holds a subscription to a node on that silo. Every
/// message must arrive, and the subscription must go on without being opened again.</para>
/// </summary>
public class AHealthyClaimSurvivesAMistakenRefusalTest(AHealthyClaimSurvivesAMistakenRefusalTest.Cluster mesh)
    : IClassFixture<AHealthyClaimSurvivesAMistakenRefusalTest.Cluster>
{
    private const int Owner = 0;
    private const int Other = 1;

    [Fact(Timeout = 180_000)]
    public async Task TheActivationStays_AndNoMessageOrSubscriptionIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        mesh.DefaultDirectoryIsDistributed(Owner).Should().BeFalse("production runs LocalGrainDirectory");

        // A node that lives on the other silo.
        var ns = $"renewal-{Guid.NewGuid():N}";
        var node = new Address($"{ns}/Doc");
        var otherAccess = mesh.Silo(Other).GetRequiredService<AccessService>();
        await otherAccess.RunAsSystem(() => mesh.Silo(Other).GetRequiredService<IMeshService>().CreateNode(
                new MeshNode("Doc", ns) { Name = "v0", NodeType = "Markdown", State = MeshNodeState.Active }))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is created", ct);
        await otherAccess.RunAsSystem(() => mesh.Hub(Other).NodeOperationIssuingHub()
                .Observe(new PingRequest(), o => o.WithTarget(node)))
            .Should().Within(TestTimeouts.Convergence).Emit("the node answers", ct);
        mesh.Hub(Other).GetHostedHub(node, HostedHubCreation.Never).Should().NotBeNull(
            "the node must live on the other silo, so that its changes cross the directory");

        // The hub whose claim is renewed, with its local route tapped.
        var routing = (OrleansRoutingService)mesh.Hub(Owner).ServiceProvider.GetRequiredService<IRoutingService>();
        var address = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"renewed-{Guid.NewGuid():N}");
        var arrived = new ConcurrentDictionary<string, byte>();
        var hub = mesh.Hub(Owner).GetHostedHub(address, config => config
                .WithPostingIdentity(PostingIdentity.System)
                .AddData()
                .WithInitialization(h => h.RegisterForDisposal(((IRoutingService)routing).RegisterStream(h.Address,
                    (SyncDelivery)(delivery =>
                    {
                        arrived.TryAdd(delivery.Id, 0);
                        return h.DeliverMessage(delivery);
                    })))),
            HostedHubCreation.Always);
        Assert.NotNull(hub);
        await (routing.PodHubClaimSettled(address) ?? Observable.Return(Unit.Default))
            .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the claim lands", ct);

        var opened = 0;
        var names = Observable.Defer(() =>
            {
                Interlocked.Increment(ref opened);
                return mesh.Silo(Owner).GetRequiredService<AccessService>().RunAsSystem(() =>
                    (IObservable<ChangeItem<MeshNode>>)((Workspace)hub.GetWorkspace())
                    .GetRemoteStreamUnchecked<MeshNode, MeshNodeReference>(node, new MeshNodeReference()));
            })
            .Select(change => change.Value?.Name).Replay();
        using var subscription = names.Connect();
        await names.Should().Within(TestTimeouts.Convergence).Match(n => n == "v0", "the subscription is open", ct);

        // Traffic without pause, from the other silo: posts to the hub, and changes of the node.
        var posted = new ConcurrentQueue<string>();
        using var posting = Observable.Interval(TimeSpan.FromMilliseconds(2)).Subscribe(_ =>
        {
            if (mesh.Hub(Other).Post(new PingRequest(), o => o.WithTarget(address)) is { } delivery)
                posted.Enqueue(delivery.Id);
        });
        var version = 0;
        using var changing = Observable.Interval(TimeSpan.FromMilliseconds(50))
            .Select(_ => otherAccess.RunAsSystem(() => mesh.Hub(Other).GetWorkspace().GetMeshNodeStream(node.ToString())
                    .Update(n => n with { Name = $"v{Interlocked.Increment(ref version)}" }))
                .Select(_ => Unit.Default).Catch<Unit, Exception>(_ => Observable.Empty<Unit>()))
            .Concat().Subscribe();

        // Two refusals, further apart than the cool-down, so that each of them starts a round.
        var before = Activation(address);
        Assert.NotNull(before);
        for (var refusal = 0; refusal < 2; refusal++)
        {
            routing.ReportRefusedReply(address).Should().BeTrue("the address is claimed here");
            await Task.Delay(OrleansRoutingService.RefusedReplyReclaimCooldown + TimeSpan.FromSeconds(1), ct);
        }
        Activation(address).Should().Be(before, "the directory names this silo, so the activation is left alone");
        posting.Dispose();
        changing.Dispose();

        var last = Volatile.Read(ref version);
        TestContext.Current.TestOutputHelper?.WriteLine($"posted {posted.Count}, node changes {last}");
        posted.Count.Should().BeGreaterThan(500, "traffic must have run while the refusals were handled");
        await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .Select(_ => posted.Count(id => !arrived.ContainsKey(id)))
            .Should().Within(TimeSpan.FromSeconds(10)).Match(missing => missing == 0,
                "every message must reach the hub", ct);
        await names.Should().Within(TimeSpan.FromSeconds(10)).Match(n => n == $"v{last}",
            "the subscription must deliver the last change", ct);
        opened.Should().Be(1, "it is still the first subscription");
    }

    /// <summary>The id of the claim's activation on the owner's silo; <c>null</c> when there is none.</summary>
    private ActivationId? Activation(Address address)
    {
        var services = mesh.Silo(Owner);
        var grain = services.GetRequiredService<IGrainFactory>().GetGrain<IPodHubGrain>(address.ToString()).GetGrainId();
        var directory = (IEnumerable<KeyValuePair<GrainId, IGrainContext>>)services.GetRequiredService(
            Type.GetType("Orleans.Runtime.ActivationDirectory, Orleans.Runtime", throwOnError: true)!);
        return directory.Where(a => a.Key.Equals(grain)).Select(a => (ActivationId?)a.Value.ActivationId).FirstOrDefault();
    }

    /// <summary>Two silos on production's directory, no memory stream.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => 2;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(MultiSiloClaimHoldConfigurator);

        /// <inheritdoc />
        protected override bool UsesDistributedGrainDirectory => false;
    }
}
