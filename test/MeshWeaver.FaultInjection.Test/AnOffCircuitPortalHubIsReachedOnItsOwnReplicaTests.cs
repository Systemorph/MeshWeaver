using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.AspNetCore.Portal;
using MeshWeaver.Hosting.Orleans.Test;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// <b>#10200 — a request a replica issues OUTSIDE a Blazor circuit gets its answer, wherever its
/// target lives.</b>
///
/// <para><b>The defect.</b> Off a circuit (HTTP middleware, server-side render, API controllers)
/// <see cref="PortalApplication"/> issued every request from <c>portal/{userId}</c> or
/// <c>portal/anonymous</c> — the SAME address in every replica. An address names one hub in the
/// cluster, so the answer went to whichever replica the router looked at first: the replica that
/// hosted the target delivered it to its OWN hub of that name, where nobody waited, and the asker
/// timed out after 60 s although the handler had run and answered.</para>
///
/// <para><b>The case.</b> Two multi-silo silos, each with the portal hub a real
/// <see cref="PortalApplication"/> builds outside a circuit, and one target on silo 0. The same
/// request from each silo must be answered. Silo 0's answer is the positive control (same process);
/// silo 1's is the one that was lost.</para>
/// </summary>
public class AnOffCircuitPortalHubIsReachedOnItsOwnReplicaTest(
    AnOffCircuitPortalHubIsReachedOnItsOwnReplicaTest.Cluster mesh)
    : IClassFixture<AnOffCircuitPortalHubIsReachedOnItsOwnReplicaTest.Cluster>
{
    private const int TargetSilo = 0;
    private const int OtherSilo = 1;

    [Fact(Timeout = 120_000)]
    public async Task ARequestFromEachReplica_IsAnsweredOnThatReplica()
    {
        var ct = TestContext.Current.CancellationToken;
        var targetRouting = Routing(TargetSilo);
        targetRouting.HasMemoryStream.Should().BeFalse(
            "production's multi-silo shape has no memory stream; with one, an answer could take a path production lacks");

        var target = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"target-{Guid.NewGuid():N}");
        // A real hub: it answers a ping the way every hub does, with a correlated reply to the sender.
        var targetHub = mesh.Hub(TargetSilo).GetHostedHub(target, config => config
            .WithInitialization(hub => hub.RegisterForDisposal(((IRoutingService)targetRouting).RegisterStream(hub))));
        targetHub.Should().NotBeNull();
        await (targetRouting.PodHubClaimSettled(target) ?? Observable.Return(Unit.Default))
            .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the target's claim lands", ct);

        // Both replicas hold their off-circuit hub BEFORE either asks — the steady state of a portal
        // that has served one request on each replica.
        using var onTarget = Portal(TargetSilo);
        using var onOther = Portal(OtherSilo);

        await Ping(onTarget.Hub, target).Should().Within(TestTimeouts.CrossSilo)
            .Emit("positive control: the replica that hosts the target is answered in process", ct);
        await Ping(onOther.Hub, target).Should().Within(TestTimeouts.CrossSilo)
            .Emit("the OTHER replica's request was handled, and its answer must reach that replica (#10200)", ct);
    }

    /// <summary>
    /// Within one process the off-circuit scopes of one viewer still share ONE hub — the reason the
    /// fallback address exists at all (a hub per request is what it replaced).
    /// </summary>
    [Fact]
    public void OffCircuitScopesOfOneReplica_ShareOneHub()
    {
        using var first = Portal(TargetSilo);
        using var second = Portal(TargetSilo);
        second.Hub.Should().BeSameAs(first.Hub);
    }

    private OrleansRoutingService Routing(int silo) =>
        mesh.Hub(silo).ServiceProvider.GetRequiredService<IRoutingService>()
            .Should().BeOfType<OrleansRoutingService>().Subject;

    private static IObservable<IMessageDelivery<PingResponse>> Ping(IMessageHub hub, Address target) =>
        hub.Observe(new PingRequest(), o => o.WithTarget(target)
            .WithAccessContext(new AccessContext { ObjectId = "asker" })).Take(1);

    /// <summary>What an HTTP request scope builds: no circuit id, no circuit user.</summary>
    private PortalApplication Portal(int silo) => new(
        mesh.Hub(silo),
        mesh.Hub(silo).ServiceProvider.GetRequiredService<IRoutingService>(),
        DispatchProxy.Create<INavigationService, NoNavigation>(),
        new CircuitContextAccessor(),
        new PortalErrorSink());

    /// <summary>No case here navigates; a call is a mistake in the test and says so.</summary>
    public class NoNavigation : DispatchProxy
    {
        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException($"{targetMethod?.Name} is not expected in this case.");
    }

    /// <summary>Two multi-silo silos that can host a portal hub.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => 2;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(PortalSiloConfigurator);
    }

    /// <summary>The multi-silo shape plus the layout client a portal hub is configured from.</summary>
    public class PortalSiloConfigurator : MultiSiloClaimHoldConfigurator
    {
        /// <inheritdoc />
        protected override MeshBuilder ConfigureAdditional(MeshBuilder builder) =>
            builder.ConfigureHub(hub => hub.AddLayoutClient());
    }
}
