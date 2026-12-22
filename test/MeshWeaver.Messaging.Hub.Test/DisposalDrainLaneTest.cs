using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// A hub's teardown must not depend on the thread pool's queue (#5799).
///
/// <para>A hosted hub's pump drains on <see cref="TaskScheduler.Default"/>, so its
/// <c>ShutdownRequest</c> waited behind every work item the pool had queued. On a backlogged pool
/// (memex-cloud heartbeats read <c>poolPending=2865</c>, <c>69,012</c>, <c>113,021</c>) the drain sat
/// unstarted for the whole stall budget — <c>THE PUMP IS NOT TURNING</c>, 1,224 times. Making the pool
/// faster (seven earlier changes) could not remove that dependency; running the teardown on the mesh's
/// own <see cref="DisposalDrainLane"/> does.</para>
///
/// <para><b>What this builds.</b> The pool's global queue is filled with far more spinning work items
/// than it has workers (the pool injects a thread only every second or so, so none of them can reach
/// the back of that queue during the test), then a started hub is disposed. Its shutdown must still run
/// — on a lane thread — while every one of those items is still queued or spinning.</para>
/// </summary>
public class DisposalDrainLaneTest : HubTestBase
{
    public DisposalDrainLaneTest(ITestOutputHelper output) : base(output)
    {
        // The mesh's teardown services — including the disposal lane — on the root container, where
        // MeshBuilder puts them; hosted hubs resolve it from there.
        Services.AddIoPools();
    }

    private record Ping : IRequest<Pong>;

    private record Pong;

    private int release;
    private int probeRan;

    [Fact(Timeout = 120_000)]
    public async Task ADisposingHub_ReachesQuiescing_WhileThePoolIsBacklogged()
    {
        var hub = (MessageHub)Mesh.GetHostedHub(new Address("victim", "disposal-lane"), c => c
            .WithPostingIdentity(PostingIdentity.System)
            .WithHandler<Ping>((h, d) =>
            {
                h.Post(new Pong(), o => o.ResponseFor(d));
                return d.Processed();
            }), HostedHubCreation.Always)!;

        await hub.Observe(new Ping(), o => o.WithTarget(hub.Address))
            .Should().Within(TestTimeouts.Quick)
            .Emit("the hub must be fully started before its disposal is put under test",
                cancellationToken: TestContext.Current.CancellationToken);

        // Read at the instant the hub advances, on the thread that advanced it: had the pool got round to the
        // probe queued BEHIND the spinners below, and was this a pool thread? The advance then RELEASES the
        // pool itself. Without that release this test hung on its own backlog: its continuation is a pool
        // work item too, and when the advance landed after the await below had subscribed, that item queued
        // behind every spinner until the test timed out.
        var advance = hub.RunLevelChanged
            .Where(level => level >= MessageHubRunLevel.Quiescing)
            .Take(1)
            .Select(_ => (
                PoolReachedTheProbe: Volatile.Read(ref probeRan) == 1,
                OnPoolThread: Thread.CurrentThread.IsThreadPoolThread))
            .Do(_ => Volatile.Write(ref release, 1))
            .Replay(1);
        using var connection = advance.Connect();

        // Far more spinners than the pool will ever inject threads for during the test: FIFO order
        // keeps anything queued after them waiting. They all give up at ONE shared deadline, past the
        // bound of the wait below, so a hub that never advances fails that wait instead of leaving its
        // verdict queued behind them. Released by the advance, or in the finally.
        var spinners = Math.Max(500, Environment.ProcessorCount * 100);
        var giveUpAt = Environment.TickCount64 + (long)(TestTimeouts.Quick + TimeSpan.FromSeconds(5)).TotalMilliseconds;
        try
        {
            for (var i = 0; i < spinners; i++)
                ThreadPool.QueueUserWorkItem(_ =>
                    SpinWait.SpinUntil(
                        () => Volatile.Read(ref release) == 1 || Environment.TickCount64 >= giveUpAt));
            // Where anything the shutdown put on the pool would stand: behind all of them.
            ThreadPool.QueueUserWorkItem(_ => Volatile.Write(ref probeRan, 1));

            hub.Dispose();

            var (poolReachedTheProbe, onPoolThread) = await advance.Should().Within(TestTimeouts.Quick)
                .Emit("Dispose() must not queue the hub's shutdown behind the thread pool's backlog — it "
                    + "runs on the mesh's dedicated disposal lane (#5799)",
                    cancellationToken: TestContext.Current.CancellationToken);
            poolReachedTheProbe.Should().BeFalse(
                "the pool had not reached a work item queued before Dispose() — so it was saturated, and a "
                + "shutdown queued on it could not have run either");
            onPoolThread.Should().BeFalse("the shutdown runs on a thread of the disposal lane");
        }
        finally
        {
            Volatile.Write(ref release, 1);
        }

        await hub.DisposalCompleted.Should().Within(TestTimeouts.Convergence)
            .Emit("teardown completes", cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The mass-teardown shape of the 2026-11-28 memex-cloud recurrence (#5799), at the scheduler level
    /// where it is deterministic: a few lane threads held by blocking turns (below the cap) must not
    /// starve the other ~300 queued drains, and the lane's own state — what a stall verdict now names —
    /// reads the held threads and the queue while it is loaded.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task BlockedLaneSlots_BelowTheCap_DoNotStarveTheQueuedDrains_AndTheStateIsReadable()
    {
        using var lane = new DisposalDrainLane();
        const int blocked = 8;
        const int queued = 300;
        // No hand-woven gate (HandWovenGateRatchetGuard): the blockers hold their lane thread by
        // spinning on a flag, and the test learns they started from a counter.
        var release = 0;
        var started = 0;
        try
        {
            var holders = Enumerable.Range(0, blocked).Select(_ => Task.Factory.StartNew(() =>
            {
                Interlocked.Increment(ref started);
                SpinWait.SpinUntil(() => Volatile.Read(ref release) == 1, TestTimeouts.Convergence);
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, lane.Scheduler)).ToArray();
            SpinWait.SpinUntil(() => Volatile.Read(ref started) == blocked, TestTimeouts.Quick)
                .Should().BeTrue("the blockers occupy lane threads");

            var drains = Enumerable.Range(0, queued).Select(_ => Task.Factory.StartNew(
                () => Thread.CurrentThread.Name, CancellationToken.None,
                TaskCreationOptions.DenyChildAttach | TaskCreationOptions.PreferFairness, lane.Scheduler)).ToArray();

            var names = await Task.WhenAll(drains).WaitAsync(TestTimeouts.Quick, TestContext.Current.CancellationToken);
            names.Should().OnlyContain(n => n == DisposalDrainLane.ThreadName,
                "every queued drain ran on a lane thread although {0} slots stayed blocked", blocked);

            var state = lane.DescribeState();
            state.Should().Contain("liveThreads=").And.Contain("tasksQueued=0");
            holders.Should().OnlyContain(h => !h.IsCompleted, "the blockers were held the whole time");
        }
        finally
        {
            Volatile.Write(ref release, 1);
        }
    }

    /// <summary>
    /// A dispose action whose store I/O is slow must not hold a lane thread: its leaf runs on the I/O
    /// pool (<c>IIoPool.Invoke</c>), so the lane's drain ends and the thread is free while the I/O is
    /// still outstanding (#5799 recurrence — memex-cloud's 30 s Npgsql timeout on a dispose action).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ADisposeActionDoingSlowIo_DoesNotHoldALaneThread()
    {
        var lane = (DisposalDrainLane)Mesh.ServiceProvider.GetRequiredService<IDisposalDrainScheduler>();
        var pool = Mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>().Get(IoPoolNames.Blob);
        // The leaf signals the test through an AsyncSubject it completes; the test releases the leaf
        // through the class's volatile `release` flag, polled under a bounded SpinUntil.
        var ioStarted = new System.Reactive.Subjects.AsyncSubject<System.Reactive.Unit>();

        var hub = (MessageHub)Mesh.GetHostedHub(new Address("victim", "disposal-lane-slow-io"), c => c
            .WithPostingIdentity(PostingIdentity.System)
            .WithHandler<Ping>((h, d) =>
            {
                h.Post(new Pong(), o => o.ResponseFor(d));
                return d.Processed();
            }), HostedHubCreation.Always)!;
        hub.RegisterForDisposal(_ => pool.Invoke(async ct =>
        {
            ioStarted.OnNext(System.Reactive.Unit.Default);
            ioStarted.OnCompleted();
            // The slow store call: holds a POOL task until released, never a lane thread.
            await Task.Run(() => SpinWait.SpinUntil(() => Volatile.Read(ref release) == 1, TestTimeouts.Convergence), ct);
        }));

        await hub.Observe(new Ping(), o => o.WithTarget(hub.Address))
            .Should().Within(TestTimeouts.Quick)
            .Emit("the hub must be fully started before its disposal is put under test",
                cancellationToken: TestContext.Current.CancellationToken);

        try
        {
            hub.Dispose();
            await ioStarted.Should().Within(TestTimeouts.Quick)
                .Emit("the dispose action's I/O must have started",
                    cancellationToken: TestContext.Current.CancellationToken);

            SpinWait.SpinUntil(() => lane.ActiveDrains == 0, TestTimeouts.Quick)
                .Should().BeTrue("with the dispose action's I/O still outstanding, no drain may still be running on the disposal lane: the I/O leaf runs on the pool, "
                    + "so a lane turn never blocks on the network");
            Volatile.Read(ref release).Should().Be(0,"the lane was free while the I/O was STILL slow");
        }
        finally
        {
            Volatile.Write(ref release, 1);
        }

        await hub.DisposalCompleted.Should().Within(TestTimeouts.Convergence)
            .Emit("teardown completes", cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A lane whose threads are all held by turns that have been running past the stuck threshold is
    /// LOUD: a Warning names the turns holding them. A drain that blocks is reported with the message
    /// it is executing.
    /// </summary>
    [Fact]
    public void AStuckLane_WarnsNamingTheBlockingTurns()
    {
        var sink = new CapturingLoggerFactory();
        using var lane = new DisposalDrainLane(sink, stuckAfter: TimeSpan.Zero);
        var tracked = Enumerable.Range(0, DisposalDrainLane.MaxThreads)
            .Select(i => lane.TrackDrain("victim/blocked-" + i, () => "ShutdownRequest")).ToArray();

        lane.NoteQueued("victim/starved");

        foreach (var t in tracked) t.Dispose();
        sink.Warnings.Should().ContainSingle()
            .Which.Should().Contain("victim/starved").And.Contain("ShutdownRequest")
            .And.Contain("victim/blocked-0").And.Contain("stuck");
        sink.Informations.Should().BeEmpty();
    }

    /// <summary>
    /// A mass teardown fills the lane for milliseconds (memex-cloud 2026-11-26: 64 <c>sync/*</c> hubs,
    /// oldest holder 13-185 ms). That is the bound working, not a stall: Information, never Warning.
    /// </summary>
    [Fact]
    public void ABurstFillingTheLane_IsReportedAsAbsorbed_NotAsAWarning()
    {
        var sink = new CapturingLoggerFactory();
        using var lane = new DisposalDrainLane(sink, stuckAfter: TimeSpan.FromHours(1), sustainedAfter: TimeSpan.FromHours(1));
        var tracked = Enumerable.Range(0, DisposalDrainLane.MaxThreads)
            .Select(i => lane.TrackDrain("sync/burst-" + i, () => "ShutdownRequest")).ToArray();

        lane.NoteQueued("sync/waiting");

        foreach (var t in tracked) t.Dispose();
        sink.Warnings.Should().BeEmpty("a lane whose holders all started moments ago is draining, not blocked");
        sink.Informations.Should().ContainSingle()
            .Which.Should().Contain("sync/waiting").And.Contain("burst absorbed").And.Contain("sync/burst-0");
    }

    /// <summary>
    /// Churn: every drain is young, but the lane stays full past the sustained threshold. That is
    /// reported as stuck too — Information is the ceiling only for a burst that ends.
    /// </summary>
    [Fact]
    public void ALaneThatStaysFull_IsEscalatedToAWarning_EvenWhenEveryDrainIsYoung()
    {
        var sink = new CapturingLoggerFactory();
        using var lane = new DisposalDrainLane(sink, stuckAfter: TimeSpan.FromHours(1),
            sustainedAfter: TimeSpan.FromMilliseconds(150));
        var first = Enumerable.Range(0, DisposalDrainLane.MaxThreads)
            .Select(i => lane.TrackDrain("sync/a-" + i, () => "ShutdownRequest")).ToArray();
        lane.NoteQueued("sync/first");
        SpinWait.SpinUntil(() => false, TimeSpan.FromMilliseconds(300));
        // The earlier drains finished and fresh ones took their threads: no holder is old.
        foreach (var t in first) t.Dispose();
        var second = Enumerable.Range(0, DisposalDrainLane.MaxThreads)
            .Select(i => lane.TrackDrain("sync/b-" + i, () => "ShutdownRequest")).ToArray();
        lane.NoteQueued("sync/second");
        foreach (var t in second) t.Dispose();

        sink.Informations.Should().ContainSingle().Which.Should().Contain("sync/first");
        sink.Warnings.Should().ContainSingle().Which.Should().Contain("sync/second").And.Contain("stuck");
    }

    /// <summary>The two levels are throttled separately: a burst must not hide a stuck lane.</summary>
    [Fact]
    public void ABurstReport_DoesNotSuppressALaterStuckWarning()
    {
        var sink = new CapturingLoggerFactory();
        using var lane = new DisposalDrainLane(sink, stuckAfter: TimeSpan.FromMilliseconds(150), sustainedAfter: TimeSpan.FromHours(1));
        var tracked = Enumerable.Range(0, DisposalDrainLane.MaxThreads)
            .Select(i => lane.TrackDrain("sync/h-" + i, () => "ShutdownRequest")).ToArray();

        lane.NoteQueued("sync/first");
        SpinWait.SpinUntil(() => false, TimeSpan.FromMilliseconds(300));
        lane.NoteQueued("sync/second");

        foreach (var t in tracked) t.Dispose();
        sink.Informations.Should().ContainSingle();
        sink.Warnings.Should().ContainSingle().Which.Should().Contain("sync/second");
    }

    /// <summary>
    /// The finished-drain counter the stall detector reads to tell a lane that is MOVING from one that
    /// is stalled (#8709): one per tracked drain that ends, never twice for the same drain.
    /// </summary>
    [Fact]
    public void FinishedDrains_AreCountedOncePerDrain()
    {
        using var lane = new DisposalDrainLane();
        lane.DrainsCompleted.Should().Be(0);
        var a = lane.TrackDrain("sync/a", () => null);
        var b = lane.TrackDrain("sync/b", () => null);
        lane.DrainsCompleted.Should().Be(0, "a running drain has not finished");
        a.Dispose();
        a.Dispose();
        lane.DrainsCompleted.Should().Be(1, "a second Dispose of the same drain counts nothing");
        b.Dispose();
        lane.DrainsCompleted.Should().Be(2);
        lane.DescribeState().Should().Contain("drainsCompleted=2");
    }

    [Fact]
    public void ALaneWithFreeThreads_DoesNotWarn()
    {
        var sink = new CapturingLoggerFactory();
        using var lane = new DisposalDrainLane(sink);
        using var one = lane.TrackDrain("victim/a", () => null);
        lane.NoteQueued("victim/b");
        sink.Warnings.Should().BeEmpty();
    }

    private sealed class CapturingLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Warnings { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> Informations { get; } = new();
        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Capture(Warnings, Informations);
        public void Dispose() { }

        private sealed class Capture(System.Collections.Concurrent.ConcurrentQueue<string> sink,
            System.Collections.Concurrent.ConcurrentQueue<string> info)
            : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
                    sink.Enqueue(formatter(state, exception));
                else if (logLevel == Microsoft.Extensions.Logging.LogLevel.Information)
                    info.Enqueue(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task TheLane_RunsTasksOnItsOwnNamedThreads_NotThePool()
    {
        using var lane = new DisposalDrainLane();
        var task = Task.Factory.StartNew(
            () => (Thread.CurrentThread.IsThreadPoolThread, Thread.CurrentThread.Name),
            CancellationToken.None, TaskCreationOptions.DenyChildAttach, lane.Scheduler);
        var (isPool, name) = await task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        isPool.Should().BeFalse();
        name.Should().Be(DisposalDrainLane.ThreadName);
    }
}
