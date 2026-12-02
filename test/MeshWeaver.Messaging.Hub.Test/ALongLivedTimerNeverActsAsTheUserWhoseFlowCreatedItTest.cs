using System.Collections.Concurrent;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// 🚨 A timer, thread or event loop that OUTLIVES the request that created it must never act as
/// that request's user.
///
/// <para><b>The mechanism under test.</b> <see cref="AccessService.Context"/> is an
/// <c>AsyncLocal</c>; a <see cref="System.Threading.Timer"/> (and with it every Rx default-scheduler
/// timer) and a started <see cref="Thread"/> capture the creating flow's
/// <see cref="ExecutionContext"/> and run every later callback under it. carol's turn lazily starts
/// a hub-lifetime ticker; bob then asks the hub to notify him on the next tick. The tick posts the
/// notification without an explicit identity, so the post pipeline resolves it from the ambient —
/// which, on a timer created in carol's turn, is carol: bob's notification goes out with carol's
/// rights.</para>
///
/// <para>The first fact proves the probe SEES the capture (a raw Rx timer leaks carol), so the
/// fixed facts' green is not the absence of a measurement. See
/// Doc/Architecture/AccessContextPropagation → "A long-lived timer inherits nothing".</para>
/// </summary>
public class ALongLivedTimerNeverActsAsTheUserWhoseFlowCreatedItTest(ITestOutputHelper output) : HubTestBase(output)
{
    private static readonly AccessContext Carol = new() { ObjectId = "carol", Name = "Carol" };
    private static readonly AccessContext Bob = new() { ObjectId = "bob", Name = "Bob" };

    /// <summary>carol's request: start the hub's ticker (lazily, on first use).</summary>
    private sealed record StartTicker(string Mode);
    /// <summary>bob's request: notify bob on the next tick.</summary>
    private sealed record NotifyMe;
    /// <summary>The un-attributed post the tick makes on bob's behalf.</summary>
    private sealed record Notification;

    private readonly ReplaySubject<string?> notificationStampedAs = new();
    private readonly ConcurrentQueue<IDisposable> tickers = new();
    private int pending;

    private MessageHubConfiguration Configure(MessageHubConfiguration configuration)
        => configuration
            .WithTypes(typeof(StartTicker), typeof(NotifyMe), typeof(Notification))
            .WithHandler<StartTicker>((hub, request) =>
            {
                // Runs in carol's turn, Context = carol.
                var scheduler = request.Message.Mode switch
                {
                    "raw" => DefaultScheduler.Instance,
                    "flow-free" => FlowFree.Default,
                    "event-loop" => (IScheduler)FlowFree.EventLoop("timer-identity-test"),
                    _ => throw new ArgumentException(request.Message.Mode),
                };
                tickers.Enqueue(Observable.Interval(TimeSpan.FromMilliseconds(50), scheduler)
                    .Subscribe(_ =>
                    {
                        if (Interlocked.Exchange(ref pending, 0) == 1)
                            hub.Post(new Notification(), o => o.WithTarget(hub.Address));
                    }));
                if (scheduler is IDisposable owned) tickers.Enqueue(owned);
                return request.Processed();
            })
            .WithHandler<NotifyMe>((_, request) =>
            {
                Interlocked.Exchange(ref pending, 1);
                return request.Processed();
            })
            .WithHandler<Notification>((_, request) =>
            {
                notificationStampedAs.OnNext(request.AccessContext?.ObjectId);
                return request.Processed();
            });

    private async Task<string?> RunAsync(string mode)
    {
        var host = GetHost(c => Configure(c).WithPostingIdentity(PostingIdentity.User));
        var ct = TestContext.Current.CancellationToken;
        try
        {
            host.Post(new StartTicker(mode), o => o.WithTarget(host.Address).WithAccessContext(Carol));
            host.Post(new NotifyMe(), o => o.WithTarget(host.Address).WithAccessContext(Bob));
            // A refused notification never arrives: "nothing within 2 s" is the fail-closed answer.
            return await notificationStampedAs.FirstAsync()
                .Timeout(2.Seconds(), Observable.Return<string?>("(refused)")).Await(ct);
        }
        finally
        {
            while (tickers.TryDequeue(out var t)) t.Dispose();
        }
    }

    /// <summary>
    /// The hazard, measured: a raw Rx timer created in carol's turn runs its tick as carol. This is
    /// what the probe must be able to see for the facts below to mean anything.
    /// </summary>
    [Fact]
    public async Task A_raw_timer_created_in_carols_turn_ticks_as_carol()
    {
        var stamped = await RunAsync("raw");
        stamped.Should().Be("carol",
            because: "System.Threading.Timer captures the creating flow's ExecutionContext. If this " +
                     "stops holding, the facts below no longer prove anything and must be rebuilt");
    }

    /// <summary>A timer on <see cref="FlowFree.Default"/> never posts as carol on bob's behalf.</summary>
    [Fact]
    public async Task A_flow_free_timer_created_in_carols_turn_never_posts_as_carol()
    {
        var stamped = await RunAsync("flow-free");
        stamped.Should().NotBe("carol",
            because: "the ticker outlives carol's request and serves bob. Stamping carol hands carol's " +
                     "rights to bob's notification");
    }

    /// <summary>
    /// An event loop first touched in carol's turn: its thread is started flow-free at creation, so
    /// no item queued onto it later runs as carol.
    /// </summary>
    [Fact]
    public async Task A_flow_free_event_loop_first_touched_in_carols_turn_never_posts_as_carol()
    {
        var stamped = await RunAsync("event-loop");
        stamped.Should().NotBe("carol");
    }
}
