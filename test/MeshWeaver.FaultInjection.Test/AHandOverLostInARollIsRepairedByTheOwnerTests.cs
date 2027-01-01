using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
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
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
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
        try
        {
            var silos = Enumerable.Range(0, 3)
                .Select(i => mesh.Silo(i).GetRequiredService<ILocalSiloDetails>().SiloAddress).ToArray();

            // A hub whose entry silo 1 or 2 holds. Of many names, the one furthest behind its holder on the
            // ring, because the new silo has to be placed between the two.
            var (hub, grain, holder) = Enumerable.Range(0, 1000)
                .Select(_ => new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"roll-{Guid.NewGuid():N}"))
                .Select(a => (Address: a, Grain: factory.GetGrain<IPodHubGrain>(a.ToString()).GetGrainId()))
                .Select(h => (h.Address, h.Grain, Holder: Array.IndexOf(silos, PodHubRoles.DirectoryPartition(mesh, Owner, h.Grain).Owner)))
                .Where(h => h.Holder is 1 or 2)
                .MaxBy(h => (long)Position(h.Grain) - silos[h.Holder].GetConsistentHashCode());
            holder.Should().BePositive("silo 1 and silo 2 hold a part of the ring");

            registrations.Add(routing.RegisterStream(hub, (d, _) =>
            {
                if (d.Message is PingResponse or RawJson)
                    received.OnNext(hub);
                return Observable.Return(d.Processed());
            }));
            await (routing.PodHubClaimSettled(hub) ?? Observable.Return(Unit.Default))
                .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the claim lands", ct);
            await HoldHandOvers(holder);

            // A silo's hash is its place on the ring, and it takes the part from there to the next silo. Left
            // to chance, that part can be too small to hold any hub (#10522), so the place is chosen: between
            // the holder and the hub.
            mesh.PlaceNextSilo(silos[holder].GetConsistentHashCode(), Position(grain));
            var joined = (await mesh.Cluster.StartAdditionalSiloAsync()).SiloAddress;
            foreach (var silo in new[] { Owner, holder })
                await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
                    .Where(_ => joined.Equals(PodHubRoles.DirectoryPartition(mesh, silo, grain).Owner))
                    .Take(1).Should().Within(TestTimeouts.CrossSilo).Emit($"silo {silo} sees the new silo take the hub's entry over", ct);

            await mesh.Drain(holder).WaitAsync(TestTimeouts.CrossSilo, ct);
            await PodHubRoles.SeesStatus(mesh, Owner, silos[holder], SiloStatus.Dead)
                .Should().Within(TestTimeouts.CrossSilo).Emit("the owner has seen the old holder leave", ct);

            // The hub asks a responder on the remaining silo and never gets an answer: the incident.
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
            await answered.Should().Within(TestTimeouts.CrossSilo).Emit(
                "the owner lives and is told that its answers are refused, so it must register its hub again "
                + "without a further membership change (#10488)", ct);
        }
        finally
        {
            registrations.ForEach(r => r.Dispose());
        }
    }

    /// <summary>Where the grain's entry lies on the ring: the silo with the nearest hash at or below it holds it.</summary>
    private static int Position(GrainId grain) => unchecked((int)grain.GetUniformHashCode());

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
        private (int After, int UpTo)? place;

        /// <summary>The silo that joins next gets a hash above <paramref name="after"/>, at most <paramref name="upTo"/>.</summary>
        public void PlaceNextSilo(int after, int upTo) => place = (after, upTo);

        /// <inheritdoc />
        protected override void ConfigureSiloServices(string siloName, IServiceCollection services)
        {
            if (place is { } range)
                services.AddSingleton<ILocalSiloDetails>(sp => new PlacedSilo(siloName,
                    sp.GetRequiredService<IOptions<ClusterOptions>>().Value.ClusterId,
                    sp.GetRequiredService<IOptions<EndpointOptions>>().Value, range));
        }

        /// <inheritdoc />
        protected override int SiloCount => 3;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(MultiSiloClaimHoldConfigurator);

        /// <inheritdoc />
        protected override bool UsesDistributedGrainDirectory => false;
    }

    /// <summary>
    /// A silo's own address, with a generation that gives it a hash in <paramref name="range"/>. Its port is new to
    /// the cluster, so any generation is valid.
    /// </summary>
    private sealed class PlacedSilo(string name, string clusterId, EndpointOptions endpoint, (int After, int UpTo) range)
        : ILocalSiloDetails
    {
        public string Name => name;
        public string ClusterId => clusterId;
        public string DnsHostName => Dns.GetHostName();

        public SiloAddress SiloAddress { get; } = Enumerable.Range(SiloAddress.AllocateNewGeneration(), 50_000_000)
            .Select(generation => SiloAddress.New(endpoint.AdvertisedIPAddress, endpoint.SiloPort, generation))
            .First(a => a.GetConsistentHashCode() > range.After && a.GetConsistentHashCode() <= range.UpTo);

        public SiloAddress GatewayAddress { get; } = SiloAddress.New(endpoint.AdvertisedIPAddress, endpoint.GatewayPort, 0);
    }
}
