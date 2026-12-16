using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Orleans.Test;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// <b>#8891: a pod-hub claim that the grain directory no longer holds is re-asserted by its OWNER
/// as soon as a router reports a refused reply to it. It does not wait for the next cluster
/// membership change.</b>
///
/// <para><b>What production measured.</b> Public instance, 2026-12-16. An old pod finished its
/// drain at 06:33Z. One live pod's <c>cache/{meshId}</c> then had its directory entry held by a
/// throw-away <c>IPodHubGrain</c> activation on another live pod. The throw-away was created by
/// prefer-local placement. Two routers refused every reply to that cache hub ("no silo in this
/// cluster is currently serving that hub") from 06:34 to 08:26. The owner's streams gave up, so the
/// plugin registry answered instance-key resolution with <c>503</c> 6,427 times. The refused-reply
/// carrier (#7842) told the owner each time. The claim still believed it had landed, and it re-asserts
/// only on a membership change. That change came at 08:28, when a new pod joined, and it healed
/// everything at once.</para>
///
/// <para><b>The fault, through a real seam, with NO membership change.</b> Two multi-silo silos (no
/// memory stream, so the claim is the only inbound transport). The asker on silo 0 claims its address
/// normally. Then its claim activation is deactivated through Orleans' own
/// <see cref="IGrainManagementExtension"/>, which is what a directory partition loss does to it. The
/// directory then holds no entry, and the owner's claim still believes it landed. A responder on
/// silo 1 answers each ping with a correlated reply. Silo 1's router places a throw-away activation
/// on itself, finds no local route there, and refuses the reply.</para>
///
/// <para><b>Assertion.</b> First, a reply is REFUSED: the responder is NACKed with
/// <c>TargetUnserved</c>. This proves the premise, that the claim really was stranded. Then, with
/// pings still flowing and the membership unchanged, a reply REACHES the asker within
/// <see cref="Prompt"/>. Only the owner re-asserting its claim can do that.</para>
///
/// <para><b>Negative control</b> (measured locally, recorded in
/// <c>Doc/Architecture/PodHubClaimReassertion</c>): with the carrier's report call removed, the
/// refusal is observed and no reply reaches the asker within <see cref="Prompt"/>.</para>
/// </summary>
public class AStrandedClaimIsReassertedOnARefusedReplyTest(AStrandedClaimIsReassertedOnARefusedReplyTest.Cluster mesh)
    : IClassFixture<AStrandedClaimIsReassertedOnARefusedReplyTest.Cluster>
{
    private const int Asker = 0;
    private const int Responder = 1;

    /// <summary>
    /// Long against one refused reply, one report and one claim round (a few grain calls each).
    /// Far shorter than any membership change this case could be waiting for, because there is none.
    /// </summary>
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);

    /// <summary>How often the asker pings while the case runs.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromMilliseconds(250);

    [Fact(Timeout = 120_000)]
    public async Task AReplyRefusedByAStrandedClaim_MakesTheOwnerReclaimItsAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        var askerRouting = mesh.Hub(Asker).ServiceProvider.GetRequiredService<IRoutingService>()
            .Should().BeOfType<OrleansRoutingService>().Subject;
        var responderRouting = mesh.Hub(Responder).ServiceProvider.GetRequiredService<IRoutingService>()
            .Should().BeOfType<OrleansRoutingService>().Subject;
        askerRouting.HasMemoryStream.Should().BeFalse(
            "with a memory stream a refused pod-hub delivery falls back to the stream and this case would prove nothing");

        // ── The responder on silo 1: answers every ping with a correlated, packaged reply ───────────
        var responder = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"answer-{Guid.NewGuid():N}");
        var refusals = new Subject<IMessageDelivery>();
        using var responderRegistration = responderRouting.RegisterStream(responder, (d, _) =>
        {
            if (d.Message is DeliveryFailure { TargetUnserved: true })
                refusals.OnNext(d);
            if (d.Message is PingRequest)
                responderRouting.DeliverMessage(new MessageDelivery<PingResponse>(
                        new PingResponse(), new PostOptions(responder).ResponseFor(d),
                        System.Text.Json.JsonSerializerOptions.Default).Package())
                    .Subscribe(_ => { }, _ => { });
            return Observable.Return(d.Processed());
        });
        await (responderRouting.PodHubClaimSettled(responder) ?? Observable.Return(Unit.Default))
            .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the responder's claim lands", ct);

        // ── The asker on silo 0: claims normally ────────────────────────────────────────────────────
        var asker = new Address(OrleansTestMeshExtensions.SiloHostedStreamRoutedType, $"asker-{Guid.NewGuid():N}");
        var answers = new Subject<IMessageDelivery>();
        using var registration = askerRouting.RegisterStream(asker, (d, _) =>
        {
            if (d.Sender == responder && d.Message is PingResponse or RawJson)
                answers.OnNext(d);
            return Observable.Return(d.Processed());
        });
        await (askerRouting.PodHubClaimSettled(asker) ?? Observable.Return(Unit.Default))
            .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the asker's claim lands", ct);

        // ── Strand it: the directory loses the claim, and membership does not change ────────────────
        var grains = mesh.Silo(Asker).GetRequiredService<IGrainFactory>();
        await grains.GetGrain<IPodHubGrain>(asker.ToString()).AsReference<IGrainManagementExtension>()
            .DeactivateOnIdle().AsTask().WaitAsync(TestTimeouts.Convergence, ct);

        // Pings keep flowing for the rest of the case. Straight to the asker silo's routing grain: the
        // ungated shape every existing refused-reply case uses.
        var router = grains.GetGrain<IRoutingGrain>("default");
        using var pinging = Observable.Interval(PingInterval)
            .Select(_ => Observable.FromAsync(() => router.RouteMessage(new MessageDelivery<PingRequest>(
                new PingRequest(), new PostOptions(asker).WithTarget(responder),
                System.Text.Json.JsonSerializerOptions.Default)))
                .Select(_ => Unit.Default)
                .Catch<Unit, Exception>(_ => Observable.Empty<Unit>()))
            .Concat()
            .Subscribe();

        // PREMISE: the claim really is stranded. A reply to the asker was refused on silo 1.
        await refusals.Take(1).Should().Within(Prompt).Emit(
            $"a reply to '{asker}' must be refused on silo {Responder} once its claim activation is gone, "
            + "or this case stranded nothing", ct);

        // THE FIX: the refusal reaches the owner through its silo's carrier, the owner re-asserts, and a
        // later reply is delivered. Nothing else can heal it here: there is no membership change.
        await answers.Take(1).Should().Within(Prompt).Emit(
            $"the owner of '{asker}' was told its reply was refused, so it must re-assert its claim and a later "
            + "reply must reach it, with no cluster membership change in between (#8891)", ct);
    }

    /// <summary>Two multi-silo silos (no memory stream).</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => 2;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(MultiSiloClaimHoldConfigurator);
    }
}
