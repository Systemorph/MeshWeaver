using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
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
/// <b>#10488: a rolling update can lose a living replica's entry in the grain directory.</b>
///
/// <para>The sequence, on the directory production runs (<c>LocalGrainDirectory</c>):</para>
/// <list type="number">
/// <item>Silo H holds the entry of a hub that lives on silo O.</item>
/// <item>A new silo N joins and takes over the part of the ring that holds the entry. H queues the
/// hand-over.</item>
/// <item>H leaves before the hand-over ran. A stopping silo drops it.</item>
/// </list>
/// <para>Orleans makes O drop and re-create only the activations whose entry the LEAVING silo held. By O's
/// own ring that is N, not H. So O keeps its activation, and nothing says that its entry is gone.</para>
///
/// <para>The hand-over is held by taking the lock Orleans runs it under. In production the same gap is
/// however long the hand-over waits on a silo that is about to stop.</para>
/// </summary>
public class AHandOverLostInARollIsRepairedByTheOwnerTest(AHandOverLostInARollIsRepairedByTheOwnerTest.Cluster mesh)
    : IClassFixture<AHandOverLostInARollIsRepairedByTheOwnerTest.Cluster>
{
    private const int Owner = 0;
    private const int Hubs = 200;

    [Fact(Timeout = 240_000)]
    public async Task TheHubIsReachableAgain_WithoutAFurtherMembershipChange()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 3; i++)
            mesh.DefaultDirectoryIsDistributed(i).Should().BeFalse("production runs LocalGrainDirectory");
        var routing = (OrleansRoutingService)mesh.Hub(Owner).ServiceProvider.GetRequiredService<IRoutingService>();
        var factory = mesh.Silo(Owner).GetRequiredService<IGrainFactory>();
        var received = new Subject<Address>();
        var registrations = new List<IDisposable>();
        var hubs = new List<(Address Address, GrainId Grain, SiloAddress? Holder)>();
        try
        {
            // Many hubs, because the new silo's place on the ring is known only once it has joined.
            for (var i = 0; i < Hubs; i++)
            {
                var address = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"roll-{Guid.NewGuid():N}");
                registrations.Add(routing.RegisterStream(address, (d, _) =>
                {
                    if (d.Message is PingResponse or RawJson)
                        received.OnNext(address);
                    return Observable.Return(d.Processed());
                }));
                await (routing.PodHubClaimSettled(address) ?? Observable.Return(Unit.Default))
                    .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the claim lands", ct);
                var grain = factory.GetGrain<IPodHubGrain>(address.ToString()).GetGrainId();
                hubs.Add((address, grain, PodHubRoles.DirectoryPartition(mesh, Owner, grain).Owner));
            }

            var addresses = Enumerable.Range(0, 3)
                .Select(i => mesh.Silo(i).GetRequiredService<ILocalSiloDetails>().SiloAddress).ToArray();
            foreach (var silo in new[] { 1, 2 })
                await HoldHandOvers(silo);

            // Join silos until one takes over entries that silo 1 or 2 holds, and not the owner's.
            (Address Address, GrainId Grain, SiloAddress? Holder)[] moved = [];
            var holder = -1;
            for (var attempt = 0; attempt < 5 && holder < 0; attempt++)
            {
                var joined = (await mesh.Cluster.StartAdditionalSiloAsync()).SiloAddress;
                await PodHubRoles.SeesStatus(mesh, Owner, joined, SiloStatus.Active)
                    .Should().Within(TestTimeouts.CrossSilo).Emit("the owner sees the new silo", ct);
                await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
                    .Where(_ => hubs.Any(h => joined.Equals(PodHubRoles.DirectoryPartition(mesh, Owner, h.Grain).Owner)))
                    .Take(1).Should().Within(TestTimeouts.CrossSilo).Emit("the new silo takes a part of the ring", ct);
                moved = hubs.Where(h => joined.Equals(PodHubRoles.DirectoryPartition(mesh, Owner, h.Grain).Owner)
                                        && (addresses[1].Equals(h.Holder) || addresses[2].Equals(h.Holder))).ToArray();
                if (moved.Length > 0)
                    holder = Array.IndexOf(addresses, moved[0].Holder);
            }
            holder.Should().BePositive("a joining silo must have taken entries over from silo 1 or 2");

            await mesh.Drain(holder).WaitAsync(TestTimeouts.CrossSilo, ct);
            await PodHubRoles.SeesStatus(mesh, Owner, addresses[holder], SiloStatus.Dead)
                .Should().Within(TestTimeouts.CrossSilo).Emit("the owner has seen the old holder leave", ct);

            // The hub asks a responder on the remaining silo and never gets an answer: the incident.
            var hub = moved[0].Address;
            var other = holder == 1 ? 2 : 1;
            var responderRouting = (OrleansRoutingService)mesh.Hub(other).ServiceProvider.GetRequiredService<IRoutingService>();
            var responder = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"answer-{Guid.NewGuid():N}");
            var refused = new Subject<Unit>();
            registrations.Add(responderRouting.RegisterStream(responder, (d, _) =>
            {
                if (d.Message is DeliveryFailure { TargetUnserved: true })
                    refused.OnNext(Unit.Default);
                if (d.Message is PingRequest)
                    responderRouting.DeliverMessage(new MessageDelivery<PingResponse>(
                            new PingResponse(), new PostOptions(responder).ResponseFor(d),
                            System.Text.Json.JsonSerializerOptions.Default).Package())
                        .Subscribe(_ => { }, _ => { });
                return Observable.Return(d.Processed());
            }));
            await (responderRouting.PodHubClaimSettled(responder) ?? Observable.Return(Unit.Default))
                .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the responder's claim lands", ct);

            var router = factory.GetGrain<IRoutingGrain>("default");
            var answered = received.Where(a => a == hub).Take(1).Replay();
            using var listening = answered.Connect();
            using var pinging = Observable.Interval(TimeSpan.FromMilliseconds(250))
                .Select(_ => Observable.FromAsync(() => router.RouteMessage(new MessageDelivery<PingRequest>(
                        new PingRequest(), new PostOptions(hub).WithTarget(responder),
                        System.Text.Json.JsonSerializerOptions.Default)))
                    .Select(_ => Unit.Default)
                    .Catch<Unit, Exception>(_ => Observable.Empty<Unit>()))
                .Concat().Subscribe();

            await refused.Take(1).Should().Within(TimeSpan.FromSeconds(10)).Emit(
                "the hand-over was lost, so an answer to the hub is refused, or this case lost nothing", ct);
            await answered.Should().Within(TimeSpan.FromSeconds(30)).Emit(
                "the owner lives and is told that its answers are refused, so it must register its hub again "
                + "without a further membership change (#10488)", ct);
        }
        finally
        {
            registrations.ForEach(r => r.Dispose());
        }
    }

    /// <summary>Takes the lock under which silo <paramref name="silo"/>'s directory runs its hand-overs, for good.</summary>
    private async Task HoldHandOvers(int silo)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = Type.GetType("Orleans.Runtime.GrainDirectory.LocalGrainDirectory, Orleans.Runtime")
                   ?? throw new InvalidOperationException("Orleans no longer has LocalGrainDirectory.");
        var manager = type.GetProperty("HandoffManager", any)?.GetValue(mesh.Silo(silo).GetRequiredService(type))
                      ?? throw new InvalidOperationException("Orleans' LocalGrainDirectory no longer has HandoffManager.");
        var gate = manager.GetType().GetField("executorLock", any)?.GetValue(manager)
                   ?? throw new InvalidOperationException("Orleans' hand-over manager no longer has executorLock.");
        var taken = gate.GetType().GetMethod("LockAsync", any, Type.EmptyTypes)?.Invoke(gate, null);
        await (taken switch
        {
            Task task => task,
            ValueTask<IDisposable> value => value.AsTask(),
            _ => throw new InvalidOperationException($"Orleans' AsyncLock.LockAsync now returns {taken?.GetType()}."),
        });
    }

    /// <summary>Three silos on production's directory, no memory stream.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => 3;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(MultiSiloClaimHoldConfigurator);

        /// <inheritdoc />
        protected override bool UsesDistributedGrainDirectory => false;
    }
}
