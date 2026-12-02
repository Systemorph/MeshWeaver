using System;
using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 A delivery that reaches a grain-hosted hub from ANOTHER silo runs as the identity the
/// delivery itself carries, and as nothing else.
///
/// <para>The delivery's <see cref="IMessageDelivery.AccessContext"/> crosses the silo boundary
/// inside the envelope. Anything ambient on the calling side (an Orleans <c>RequestContext</c>
/// value, an <c>AsyncLocal</c>) is a property of the calling FLOW, and a flow is reused: a hub's
/// drain runs many turns on one flow, and a shared cached emission runs many callers'
/// continuations on one thread. An ambient value left by one call must therefore never decide the
/// identity of the next.</para>
///
/// <para>Two silos, one node: the node's grain is placed on exactly one of them, so issuing the same
/// call from BOTH silos guarantees one leg crosses silos without knowing the placement.</para>
///
/// <para>See Doc/Architecture/AccessContextPropagation → "A turn inherits nothing".</para>
/// </summary>
public class ARemoteGrainCallCarriesOnlyItsOwnIdentityTest(RemoteIdentityProbeFixture fixture)
    : IClassFixture<RemoteIdentityProbeFixture>
{
    private static readonly AccessContext Carol = new() { ObjectId = "carol", Name = "Carol" };
    private static readonly AccessContext Bob = new() { ObjectId = "bob", Name = "Bob" };

    private static IServiceProvider SiloServices(TestCluster cluster, int index)
        => ((InProcessSiloHandle)cluster.Silos[index]).SiloHost.Services;

    private static async Task<string> CreateProbeNodeAsync(IMessageHub mesh, CancellationToken ct)
    {
        var ns = $"remote-identity-{Guid.NewGuid():N}"[..28];
        var create = await mesh
            .Observe(new CreateNodeRequest(new MeshNode("Probe", ns)
            {
                NodeType = "Markdown",
                Name = "Probe",
                State = MeshNodeState.Active,
            }), o => o.WithTarget(mesh.Address))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        create.Message.Success.Should().BeTrue(create.Message.Error ?? "");
        return $"{ns}/Probe";
    }

    /// <summary>
    /// bob's delivery reaches the grain while the calling flow still carries carol in its Orleans
    /// <c>RequestContext</c> (left there by an earlier call on the same flow). The grain-side turn
    /// must see bob: the envelope's identity, never the stale ambient one.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task The_grain_side_turn_runs_as_the_deliverys_identity_not_a_stale_ambient_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var cluster = fixture.Cluster;
        cluster.Silos.Count.Should().BeGreaterThanOrEqualTo(2, "one of the two legs has to CROSS silos");
        var path = await CreateProbeNodeAsync(fixture.PrimarySiloMeshHub, ct);

        for (var silo = 0; silo < 2; silo++)
        {
            var services = SiloServices(cluster, silo);
            var mesh = services.GetRequiredService<IMessageHub>();
            var grains = services.GetRequiredService<IGrainFactory>();
            var marker = $"stale-{silo}-{Guid.NewGuid():N}";
            var seen = RemoteIdentityProbeSink.For(marker);

            await Task.Run(() =>
            {
                // What an earlier call on this flow left behind.
                RequestContext.Set("UserId", Carol.ObjectId);
                RequestContext.Set("UserName", Carol.Name);
                var delivery = new MessageDelivery<RemoteIdentityProbe>(
                        mesh.Address, new Address(path), new RemoteIdentityProbe(marker), mesh.JsonSerializerOptions)
                    { AccessContext = Bob };
                return grains.GetGrain<IMessageHubGrain>(path).DeliverMessage(delivery);
            }, ct);

            var observed = await seen.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
            observed.Delivery.Should().Be("bob",
                because: $"silo {silo}: the delivery carries bob. An ambient value of the calling flow " +
                         "is no statement about this delivery and must never replace its identity");
            observed.Context.Should().Be("bob", because: $"silo {silo}: the turn runs as its delivery's user");
            observed.Circuit.Should().NotBe("carol");
        }
    }

    /// <summary>
    /// A routed dispatch must leave nothing of its identity on the calling flow: carol's delivery is
    /// routed through the silo's router on a flow, and that flow then carries no carol. Otherwise
    /// the next delivery the same flow routes (a hub drain runs many turns on one flow), when it
    /// carries no identity of its own, is presented to the remote grain as carol.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task A_routed_dispatch_leaves_no_identity_on_the_calling_flow()
    {
        var ct = TestContext.Current.CancellationToken;
        var cluster = fixture.Cluster;
        var path = await CreateProbeNodeAsync(fixture.PrimarySiloMeshHub, ct);

        for (var silo = 0; silo < 2; silo++)
        {
            var services = SiloServices(cluster, silo);
            var mesh = services.GetRequiredService<IMessageHub>();
            var routing = services.GetRequiredService<IRoutingService>();
            var marker = $"route-{silo}-{Guid.NewGuid():N}";
            var seen = RemoteIdentityProbeSink.For(marker);

            var leftOnFlow = await Task.Run(() =>
            {
                var delivery = new MessageDelivery<RemoteIdentityProbe>(
                        mesh.Address, new Address(path), new RemoteIdentityProbe(marker), mesh.JsonSerializerOptions)
                    { AccessContext = Carol };
                using (routing.DeliverMessage(delivery).Subscribe(_ => { }, _ => { }))
                    return RequestContext.Get("UserId") as string;
            }, ct);

            var observed = await seen.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
            observed.Delivery.Should().Be("carol", because: "the routed delivery itself carries carol");
            leftOnFlow.Should().BeNull(
                because: $"silo {silo}: carol's identity belongs to carol's delivery. Left in the calling " +
                         "flow's RequestContext, it rides every later grain call that flow makes");
        }
    }
}

/// <summary>A probe a node hub answers by recording the identity its turn sees.</summary>
/// <param name="Marker">Names the call, so each fact reads only its own observation.</param>
public sealed record RemoteIdentityProbe(string Marker);

/// <summary>What the grain-side turn saw.</summary>
/// <param name="Delivery">The delivery's own identity.</param>
/// <param name="Context">The ambient request identity during the turn.</param>
/// <param name="Circuit">The ambient circuit identity during the turn.</param>
public sealed record RemoteIdentityObservation(string? Delivery, string? Context, string? Circuit);

/// <summary>Process-wide sink: both silos of the in-process cluster record into it.</summary>
public static class RemoteIdentityProbeSink
{
    private static readonly ConcurrentDictionary<string, ReplaySubject<RemoteIdentityObservation>> Seen = new();

    /// <summary>What the turn for <paramref name="marker"/> saw, replayed.</summary>
    /// <param name="marker">The call's marker.</param>
    public static IObservable<RemoteIdentityObservation> For(string marker) => Subject(marker);

    internal static void Record(string marker, RemoteIdentityObservation observation) =>
        Subject(marker).OnNext(observation);

    private static ReplaySubject<RemoteIdentityObservation> Subject(string marker) =>
        Seen.GetOrAdd(marker, _ => new ReplaySubject<RemoteIdentityObservation>(1));
}

/// <summary>Two silos whose node hubs answer <see cref="RemoteIdentityProbe"/>.</summary>
public class RemoteIdentityProbeFixture : TwoSiloCacheUpdateFixture
{
    /// <inheritdoc />
    protected override Type SiloConfiguratorType => typeof(RemoteIdentityProbeConfigurator);
}

/// <summary>Registers the probe type on every hub and its handler on every node hub.</summary>
public class RemoteIdentityProbeConfigurator : TwoSiloConfigurator
{
    /// <inheritdoc />
    protected override MeshBuilder ConfigureAdditional(MeshBuilder builder) =>
        builder
            .ConfigureHub(c => c.WithTypes(typeof(RemoteIdentityProbe)))
            .ConfigureDefaultNodeHub(c => c
                .WithTypes(typeof(RemoteIdentityProbe))
                .WithHandler<RemoteIdentityProbe>((hub, delivery) =>
                {
                    var access = hub.ServiceProvider.GetService<AccessService>();
                    RemoteIdentityProbeSink.Record(delivery.Message.Marker, new RemoteIdentityObservation(
                        delivery.AccessContext?.ObjectId,
                        access?.Context?.ObjectId,
                        access?.CircuitContext?.ObjectId));
                    return delivery.Processed();
                }));
}
