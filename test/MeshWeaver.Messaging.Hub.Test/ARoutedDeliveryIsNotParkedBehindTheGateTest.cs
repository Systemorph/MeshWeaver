using System;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// MeshWeaver#10132: a delivery a ROUTE has already taken is finished on this hub, so the hub's
/// initialization gates must not park a copy of it.
///
/// <para>A route handler may take a delivery addressed to the hub itself: a data hub hands every
/// stream frame it receives to the <c>sync/{id}</c> sub-hub of its mirror and returns
/// <c>Forwarded</c>. The gate then parked that same delivery on the hub as well. Each parked copy
/// had no work left to do, but it counted against the deferral cap, so a starting hub with enough
/// inbound frames logged <c>GATE-STUCK</c> and refused real requests.</para>
/// </summary>
public class ARoutedDeliveryIsNotParkedBehindTheGateTest(ITestOutputHelper output) : HubTestBase(output)
{
    private const string Gate = "test-gate";

    /// <summary>Taken by the route handler below, as a stream frame is by its mirror.</summary>
    private record Routed(int N);

    /// <summary>Taken by no route: it waits for the gate.</summary>
    private record Plain(int N);

    /// <summary>A request that waits for the gate and is then answered.</summary>
    private record Ask : IRequest<Answer>;

    private record Answer;

    /// <summary>Mirror of the internal <c>MessageService.MaxDeferredMessages</c>.</summary>
    private const int Cap = 512;

    private readonly ReplaySubject<int> routed = new();
    private readonly ReplaySubject<int> handled = new();
    private int routedCount;
    private Action<IMessageHub, Routed> onRouted = (_, _) => { };

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => configuration
            .WithTypes(typeof(Routed), typeof(Plain), typeof(Ask), typeof(Answer))
            .WithInitializationGate(Gate, _ => false)
            .WithRoutes(routes => routes.WithHandler((delivery, _) =>
            {
                if (delivery.Message is not Routed message)
                    return Observable.Return(delivery);
                routed.OnNext(Interlocked.Increment(ref routedCount));
                onRouted(routes.Hub, message);
                return Observable.Return(delivery.Forwarded());
            }))
            .WithHandler<Plain>((_, delivery) =>
            {
                handled.OnNext(delivery.Message.N);
                return delivery.Processed();
            })
            .WithHandler<Ask>((hub, delivery) =>
            {
                hub.Post(new Answer(), o => o.ResponseFor(delivery));
                return delivery.Processed();
            });

    private static int DeferredDepth(IMessageHub hub)
        => Regex.Matches(hub.GetDisposalDiagnostics(), @"deferred=(\d+)")
            .Select(m => int.Parse(m.Groups[1].Value))
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>
    /// More routed deliveries than the cap holds, then one request. The request must wait for the
    /// gate and be answered when it opens.
    ///
    /// <para><b>Fail-without:</b> the routed copies fill the cap, and the request is refused with
    /// <c>Unavailable</c>.</para>
    /// </summary>
    [Fact]
    public async Task RoutedDeliveries_DoNotUseUpTheCap_AndARequestIsAnsweredWhenTheGateOpens()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = GetHost();
        const int posts = Cap + 50;
        for (var i = 0; i < posts; i++)
            host.Post(new Routed(i), o => o.WithTarget(host.Address));

        var answer = new ReplaySubject<Answer>();
        using var asked = host.Observe<Answer>(new Ask(), o => o.WithTarget(host.Address))
            .Subscribe(d => answer.OnNext(d.Message), answer.OnError);

        // Turns run in order, so this one parks after the request has taken its turn.
        host.Post(new Plain(1), o => o.WithTarget(host.Address));
        await Observable.Interval(TestTimeouts.Quick / 100)
            .StartWith(0L)
            .Select(_ => DeferredDepth(host))
            .Where(depth => depth >= 2)
            .Take(1)
            .Timeout(TestTimeouts.Quick)
            .Await(ct);

        DeferredDepth(host).Should().Be(2,
            "only the request and the plain message wait for the gate; every routed delivery is finished");
        Volatile.Read(ref routedCount).Should().Be(posts, "each one reached its route");

        host.OpenGate(Gate).Should().BeTrue();
        await answer.Should().Within(TestTimeouts.Quick)
            .Emit("the request was parked, not refused, and the gate is open", ct);
    }

    /// <summary>
    /// The gate opens while a routed delivery's turn is running, which puts an OLDER parked message
    /// back at the head of the queue. The routed delivery must not be queued again: it would be
    /// routed a second time.
    ///
    /// <para><b>Fail-without:</b> the route sees the delivery twice.</para>
    /// </summary>
    [Fact]
    public async Task ARoutedDelivery_IsRoutedOnce_WhenTheGateOpensDuringItsTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        onRouted = (hub, _) => hub.OpenGate(Gate);
        var host = GetHost();

        host.Post(new Plain(1), o => o.WithTarget(host.Address));
        host.Post(new Routed(1), o => o.WithTarget(host.Address));
        // Runs after everything above, a second routing included.
        await handled.Where(n => n == 1).Should().Within(TestTimeouts.Quick)
            .Emit("the parked message runs once the gate is open", ct);
        host.Post(new Plain(2), o => o.WithTarget(host.Address));
        await handled.Where(n => n == 2).Should().Within(TestTimeouts.Quick)
            .Emit("the queue has drained", ct);

        Volatile.Read(ref routedCount).Should().Be(1, "a delivery a route has taken is not routed again");
    }
}
