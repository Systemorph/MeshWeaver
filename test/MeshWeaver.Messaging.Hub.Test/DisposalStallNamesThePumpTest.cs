using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// The stall verdict must MEASURE what it asserts (#3593).
///
/// <para><b>The shape that had no verdict.</b> On 2026-09-06 a memex-cloud pod produced 47
/// simultaneous <c>DISPOSAL DEADLOCK DETECTED</c> lines, every one of them ending
/// <i>"No turn is executing on this hub, so the stall is in a hosted hub or a join it is waiting
/// on"</i> — for hubs still at <c>RunLevel=Started</c>, which have not reached the child-disposal
/// phase and are therefore waiting on no child and no join. The taxonomy had a hole (queue
/// non-empty, drain latched, nothing dequeued) and the hole fell through into the "stalled below"
/// bucket, so 47 reports sent every reader to children that were not the problem.</para>
///
/// <para><b>Why the neighbouring suites could not catch it.</b> Every wedge
/// <see cref="DisposalStallWatchdogTest"/> and <see cref="DisposalDeadlockDiagnosticsTest"/> build
/// is a HANDLER holding the action block — <c>CurrentMessage != null</c> — so the branch whose
/// message this test pins (<c>CurrentMessage == null</c> while the drain flag is latched) had never
/// been exercised by anything. This test builds that state directly: a hub whose
/// <see cref="TaskScheduler"/> stops delivering threads after the hub has finished starting, so the
/// drain that <c>Dispose()</c>'s own <c>ShutdownRequest</c> schedules is queued and never runs.</para>
///
/// <para><b>What is NOT claimed.</b> This does not assert that disposal completes — it cannot, and
/// asserting it would be asserting the wedge is fixed. The subject is the VERDICT: with the pump
/// frozen, the report must name the pump and must not attribute the stall to a child.</para>
/// </summary>
public class DisposalStallNamesThePumpTest : HubTestBase
{
    private readonly VerdictCapture capture = new();

    public DisposalStallNamesThePumpTest(ITestOutputHelper output) : base(output)
    {
        Services.AddLogging(l => l.Services.AddSingleton<ILoggerProvider>(capture));
    }

    private record Ping : IRequest<Pong>;

    private record Pong;

    [Fact(Timeout = 120_000)]
    public async Task ADrainThatIsScheduledAndNeverRuns_IsNamedAsThePump_NotAsAChild()
    {
        var scheduler = new PausableTaskScheduler();
        var victim = (MessageHub)Mesh.GetHostedHub(new Address("victim", "pump-never-drains"), c => c
            .WithTaskScheduler(scheduler)
            .WithPostingIdentity(PostingIdentity.System)
            .WithHandler<Ping>((h, d) =>
            {
                h.Post(new Pong(), o => o.ResponseFor(d));
                return d.Processed();
            }), HostedHubCreation.Always)!;

        try
        {
            // Bring-up must COMPLETE first. Dispose() cancels an unfinished initialization outright
            // (RunLevel < Started), which is a different path and a different verdict — a test that
            // froze the scheduler before this point would be measuring that instead.
            await victim.Observe(new Ping(), o => o.WithTarget(victim.Address))
                .Should().Within(TestTimeouts.Quick)
                .Emit("the hub must answer once, on its own scheduler, before that scheduler is frozen", cancellationToken: TestContext.Current.CancellationToken);
            victim.RunLevel.Should().Be(MessageHubRunLevel.Started,
                "the wedge under test is a STARTED hub whose pump stops turning — not a hub that "
                + "never finished starting");

            await PumpIsIdle(victim);

            // From here the scheduler accepts tasks and runs none. Dispose() posts its
            // ShutdownRequest, the turn loop latches `draining` and schedules exactly one DrainOne
            // onto this scheduler — which holds it. Queue depth 1, drain latched, nothing dequeued,
            // nothing on the block: the production shape, reproduced.
            scheduler.Pause();
            victim.Dispose();

            var verdict = await FirstVerdict(TestTimeouts.Convergence);
            Output.WriteLine(verdict);

            verdict.Should().Contain("THE PUMP IS NOT TURNING",
                "the queued ShutdownRequest was never handed to the pipeline, so the finding is "
                + "THIS hub's turn scheduling — the verdict has to say so");
            verdict.Should().Contain("drainsInFlight=0",
                "`exec` used to be a hard-coded literal 0 that no reader could distinguish from a "
                + "measurement; the field now counts drain bodies actually executing, and reading "
                + "zero here is what says the scheduled drain never ran");
            // 🚨 The second half of #3593. drainsInFlight=0 alone does not say WHY nothing is
            // running: "the scheduler took a drain and never ran it" and "the latch is set and
            // nothing was ever scheduled" both read zero, and they have opposite owners. This
            // scheduler ACCEPTED the drain — GetScheduledTasks holds it — so the report must say
            // so as a measurement rather than assert it.
            verdict.Should().Contain("drainsAwaitingScheduler=1",
                "exactly one drain was handed to this scheduler and it is still holding it, which "
                + "is the fact that distinguishes a dead scheduler from a leaked latch");
            verdict.Should().Contain("the turn scheduler ACCEPTED",
                "the MECHANISM clause must name the scheduler as the owner of this stall — the "
                + "line used to assert 'a drain is scheduled on this hub's TaskScheduler' without "
                + "anything measuring it");
            verdict.Should().NotContain("defect in MessageService.ScheduleDrainOne",
                "the pump did its job here: it scheduled the drain. Blaming the pump for a "
                + "scheduler that will not run work is the same misattribution as blaming a child");
            verdict.Should().Contain("NO turn was dequeued",
                "turnsCompleted counts HANDLER completions and is blind to a turn that never "
                + "reached a handler — the dequeue counter is what separates a pump that never "
                + "started from one wedged inside a handler");
            verdict.Should().NotContain("the stall is in a hosted hub or a join it is waiting on",
                "this hub has not reached the child-disposal phase, so it is waiting on no child "
                + "and no join. That sentence was printed 47 times about exactly this state "
                + "(#3593) and is the misattribution under repair");
            verdict.Should().Contain(victim.Address.ToString(),
                "the verdict must name the hub, so a reproduction knows where to look");
        }
        finally
        {
            // Releasing the scheduler lets the held drain run, so the ShutdownRequest is processed
            // and the hub tears down through its ordinary phases. Without this the fixture's own
            // dispose would hang on a hub this test deliberately froze.
            scheduler.Resume();
        }

        await victim.DisposalCompleted.FirstOrDefaultAsync().Await(TestContext.Current.CancellationToken).WaitAsync(TestTimeouts.Convergence, TestContext.Current.CancellationToken);
        victim.RunLevel.Should().Be(MessageHubRunLevel.Dead,
            "the wedge is in the scheduler, not in the hub — once turns are delivered again the "
            + "teardown completes normally, which is why this PR claims a nameable wedge and not a "
            + "fixed one");
    }

    /// <summary>
    /// 🚨 <b>A PARENT's recursive snapshot must name a child's unstarted drain (#5820).</b>
    ///
    /// <para>#5820 is a parent parked at <c>DisposeHostedHubs</c> whose verdict says the stall is in
    /// a hosted hub and that "the diagnostics below name it". The child line below it read
    /// <c>Queue(buffer=2,deferred=0,drainsInFlight=0,openGates=1,draining=True)</c> — which is
    /// EITHER a drain the pool accepted and never ran (M1, starvation) OR a latch with nothing
    /// outstanding (M3), and the recursive snapshot did not print the one counter that separates
    /// them. <b>Fails on code without the field</b>: the child line never carries it.</para>
    ///
    /// <para>🚨 <b>Ordered by the CONDITION, never by a reading that can precede it</b>
    /// (rbuergi/Feedback/disposal-stall-snapshot-test-races-runlevel). The first cut waited for the
    /// counter alone and then asserted the parent's level — but a frozen child can hold a drain
    /// before its parent is ever disposed (any delivery reaching it after the pause), so that wait
    /// returned while the parent was still <c>Quiescing</c>, and core #5943's shard went red on one
    /// run and green on the next. Here that state is PRODUCED: the child holds a drain before the
    /// parent is disposed, and a responder on its own paused scheduler holds the parent in
    /// <c>Quiescing</c> on an unanswered request. The test asserts the trap is armed (the counter is
    /// already visible at <c>Quiescing</c>), releases the responder, and only then waits — through
    /// <c>RunLevelChanged</c> — for <c>DisposeHostedHubs</c> and for the child's disposal.
    /// Negative control: the counter-only wait fails here on every run, reading
    /// <c>RunLevel=Quiescing</c>.</para>
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AParentsSnapshot_NamesAChildDrainTheSchedulerHasNotStarted()
    {
        var childScheduler = new PausableTaskScheduler();
        var responderScheduler = new PausableTaskScheduler();
        var ct = TestContext.Current.CancellationToken;
        var parent = (MessageHub)Mesh.GetHostedHub(new Address("parent", "hosts-starved-child"), c => c
            .WithPostingIdentity(PostingIdentity.System), HostedHubCreation.Always)!;
        var child = (MessageHub)parent.GetHostedHub(new Address("sync", "starved-child"), c => c
            .WithTaskScheduler(childScheduler)
            .WithPostingIdentity(PostingIdentity.System)
            .WithHandler<Ping>((h, d) =>
            {
                h.Post(new Pong(), o => o.ResponseFor(d));
                return d.Processed();
            }), HostedHubCreation.Always)!;
        var responder = (MessageHub)Mesh.GetHostedHub(new Address("responder", "holds-parent-quiescing"), c => c
            .WithTaskScheduler(responderScheduler)
            .WithPostingIdentity(PostingIdentity.System)
            .WithHandler<Ping>((h, d) =>
            {
                h.Post(new Pong(), o => o.ResponseFor(d));
                return d.Processed();
            }), HostedHubCreation.Always)!;
        IDisposable? heldRequest = null;

        try
        {
            await child.Observe(new Ping(), o => o.WithTarget(child.Address))
                .Should().Within(TestTimeouts.Quick)
                .Emit("the child must answer once, on its own scheduler, before that scheduler is frozen",
                    cancellationToken: ct);
            await responder.Observe(new Ping(), o => o.WithTarget(responder.Address))
                .Should().Within(TestTimeouts.Quick)
                .Emit("the responder must be Started before its scheduler is frozen", cancellationToken: ct);
            child.RunLevel.Should().Be(MessageHubRunLevel.Started);

            // The child holds a drain BEFORE its parent is disposed — the state the counter-only
            // wait returned early on.
            await PumpIsIdle(child);
            childScheduler.Pause();
            child.Post(new Ping(), o => o.WithTarget(child.Address));
            var childLine = $"Hub {child.Address} ";
            await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
                .Select(_ => child.GetDisposalDiagnostics())
                .Should().Within(TestTimeouts.Convergence)
                .Match(s => s.Contains("drainsAwaitingScheduler=1)", StringComparison.Ordinal),
                    "PRECONDITION: the frozen child already holds an unstarted drain", ct);

            // The parent owes itself a reply the frozen responder cannot give yet, so its Quiescing
            // phase waits on that callback instead of passing in a millisecond.
            await PumpIsIdle(responder);
            responderScheduler.Pause();
            heldRequest = parent.Observe(new Ping(), o => o.WithTarget(responder.Address))
                .Subscribe(_ => { }, _ => { });

            parent.Dispose();
            await parent.RunLevelChanged
                .Should().Within(TestTimeouts.Convergence)
                .Match(level => level == MessageHubRunLevel.Quiescing,
                    "PRECONDITION: the parent is held in Quiescing on its unanswered request", ct);

            // The trap is armed: at Quiescing the parent's snapshot ALREADY names the child's drain,
            // so a wait keyed on that counter cannot tell this phase from the one under test.
            var atQuiescing = parent.GetDisposalDiagnostics();
            atQuiescing.Should().Contain($"Hub {parent.Address} RunLevel=Quiescing");
            atQuiescing.Split('\n').Should().Contain(l => l.Contains(childLine, StringComparison.Ordinal)
                                                        && l.Contains("drainsAwaitingScheduler=1)", StringComparison.Ordinal),
                "PRECONDITION: the counter is visible before the parent reaches DisposeHostedHubs — "
                + "otherwise this test cannot tell an ordered wait from a lucky one");

            responderScheduler.Resume();

            // Wait on the CONDITION: the parent has entered the phase whose verdict appends this
            // snapshot …
            await parent.RunLevelChanged
                .Should().Within(TestTimeouts.Convergence)
                .Match(level => level == MessageHubRunLevel.DisposeHostedHubs,
                    "the parent must reach DisposeHostedHubs — the #5820 shape is a parent waiting "
                    + "there on its child", ct);

            // … and has disposed the child (DisposeHostedHubs sets the level, THEN disposes the
            // children in the same turn, so the level alone can still precede Disposal=Pending).
            var snapshot = await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
                .Select(_ => parent.GetDisposalDiagnostics())
                .Should().Within(TestTimeouts.Convergence)
                .Match(s => s.Split('\n').Any(l => l.Contains(childLine, StringComparison.Ordinal)
                                                   && l.Contains("Disposal=Pending", StringComparison.Ordinal)),
                    "the parent's DisposeHostedHubs turn disposes its hosted child", ct);
            Output.WriteLine(snapshot);

            snapshot.Should().Contain($"Hub {parent.Address} RunLevel=DisposeHostedHubs",
                "the parent cannot leave DisposeHostedHubs while its child's drain is held");
            snapshot.Split('\n').Should().Contain(l => l.Contains(childLine, StringComparison.Ordinal)
                                                     && l.Contains("drainsAwaitingScheduler=1)", StringComparison.Ordinal),
                "the parent's snapshot must name the child's drain the scheduler accepted and has "
                + "not started — the counter #5820's child line lacked");
        }
        finally
        {
            responderScheduler.Resume();
            childScheduler.Resume();
            heldRequest?.Dispose();
        }

        await parent.DisposalCompleted.FirstOrDefaultAsync().Await(ct)
            .WaitAsync(TestTimeouts.Convergence, ct);
        parent.RunLevel.Should().Be(MessageHubRunLevel.Dead,
            "once the child's scheduler delivers threads again the whole tree tears down normally — the "
            + "stall was the scheduler's, which is what the snapshot now says");

        // The responder is this test's own hub at mesh scope; it leaves with the test, not with
        // whatever the fixture tears down later.
        responder.Dispose();
        await responder.DisposalCompleted.FirstOrDefaultAsync().Await(ct)
            .WaitAsync(TestTimeouts.Convergence, ct);
        responder.RunLevel.Should().Be(MessageHubRunLevel.Dead);
    }

    /// <summary>
    /// 🚨 <b>A schedule that FAILS must release the drain latch (#3593).</b>
    ///
    /// <para><c>draining == true</c> is read by every disposal verdict as <i>"a drain is running or
    /// queued"</i>. It is set inside the turn gate and the schedule happens outside it, so a throw
    /// from <c>Task.Factory.StartNew</c> used to leave the flag set with nothing outstanding — and
    /// because <c>KickDrain</c> returns immediately whenever the flag is set, the pump was then
    /// frozen for the life of the hub, silently. The fingerprint is exactly the one #3593 reports
    /// (queue non-empty, <c>draining=true</c>, <c>drainsInFlight=0</c>, nothing dequeued), with the
    /// verdict blaming a scheduler that had never been asked.</para>
    ///
    /// <para><b>Fails on unfixed code:</b> the pump stays latched after the refusal, so the message
    /// posted once the scheduler recovers is never dequeued and the response never comes.</para>
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ASchedulerThatRefusesADrain_DoesNotLeaveThePumpLatched()
    {
        var scheduler = new RefusingTaskScheduler();
        var victim = (MessageHub)Mesh.GetHostedHub(new Address("victim", "pump-refused-schedule"), c => c
            .WithTaskScheduler(scheduler)
            .WithPostingIdentity(PostingIdentity.System)
            .WithHandler<Ping>((h, d) =>
            {
                h.Post(new Pong(), o => o.ResponseFor(d));
                return d.Processed();
            }), HostedHubCreation.Always)!;

        // Bring-up on a working scheduler, for the same reason as the test above.
        await victim.Observe(new Ping(), o => o.WithTarget(victim.Address))
            .Should().Within(TestTimeouts.Quick)
            .Emit("the hub must answer once before its scheduler starts refusing", cancellationToken: TestContext.Current.CancellationToken);

        // Every schedule from here throws. The post latches `draining`, the schedule fails, and the
        // latch must come back off — otherwise nothing this hub is ever sent can be processed again.
        await PumpIsIdle(victim);
        scheduler.Refuse();
        victim.Post(new Ping(), o => o.WithTarget(victim.Address));

        scheduler.Refusals.Should().BeGreaterThan(0,
            "PRECONDITION: the scheduler must actually have refused — otherwise this test measures "
            + "an ordinary post and would pass with the latch leak still present");

        // The recovery, and the whole point: a pump whose latch was released can be driven again.
        scheduler.Accept();
        await victim.Observe(new Ping(), o => o.WithTarget(victim.Address))
            .Should().Within(TestTimeouts.Convergence)
            .Emit("a refused schedule must not latch the pump: once the scheduler accepts work "
                + "again the hub processes messages normally. A leaked latch makes every later "
                + "KickDrain return immediately, so this request would never be dequeued", cancellationToken: TestContext.Current.CancellationToken);

        victim.Dispose();
        await victim.DisposalCompleted.FirstOrDefaultAsync().Await(TestContext.Current.CancellationToken).WaitAsync(TestTimeouts.Convergence, TestContext.Current.CancellationToken);
        victim.RunLevel.Should().Be(MessageHubRunLevel.Dead);
    }

    /// <summary>
    /// A <see cref="TaskScheduler"/> that can be told to THROW on queue rather than to hold —
    /// the second failure mode of a real scheduler (a completed
    /// <c>ConcurrentExclusiveSchedulerPair</c>, a torn-down activation) and the one that used to
    /// leak the drain latch.
    /// </summary>
    private sealed class RefusingTaskScheduler : TaskScheduler
    {
        private readonly Lock gate = new();
        private bool refusing;
        private int refusals;

        /// <summary>How many schedules were refused — the test's precondition.</summary>
        public int Refusals => Volatile.Read(ref refusals);

        public void Refuse()
        {
            lock (gate)
                refusing = true;
        }

        public void Accept()
        {
            lock (gate)
                refusing = false;
        }

        protected override void QueueTask(Task task)
        {
            lock (gate)
            {
                if (refusing)
                {
                    Interlocked.Increment(ref refusals);
                    throw new InvalidOperationException(
                        "this scheduler is not accepting work (models a completed scheduler pair "
                        + "or a torn-down Orleans activation)");
                }
            }
            ThreadPool.UnsafeQueueUserWorkItem(_ => TryExecuteTask(task), null);
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }

    /// <summary>
    /// Waits until the hub's pump has released its drain latch, the precondition of every
    /// <see cref="PausableTaskScheduler.Pause"/> and <see cref="RefusingTaskScheduler.Refuse"/>
    /// here. Both withhold the NEXT drain; they do not stop one that is running, and a running drain
    /// takes further turns without going back to its scheduler. The bring-up reply reaches the test from inside such a drain, so a pause straight
    /// after it can leave that drain to take the turn the test means to freeze — for a disposal, the
    /// <c>ShutdownRequest</c>: the hub then tears down normally and there is no stall to name.
    /// </summary>
    private static async Task PumpIsIdle(MessageHub hub) =>
        await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L)
            .Select(_ => hub.GetDisposalDiagnostics())
            .Should().Within(TestTimeouts.Convergence)
            .Match(s => s.Contains("draining=False", StringComparison.Ordinal),
                "PRECONDITION: the bring-up drain must have ended before its scheduler is paused",
                TestContext.Current.CancellationToken);

    private async Task<string> FirstVerdict(TimeSpan within) =>
        await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .Where(_ => !capture.Entries.IsEmpty)
            .Select(_ => capture.Entries.First())
            .FirstAsync()
            .Timeout(within)
            .Await(TestContext.Current.CancellationToken);

    /// <summary>
    /// A <see cref="TaskScheduler"/> that can be told to stop delivering threads.
    ///
    /// <para>While running it hands every queued task straight to the thread pool. Once
    /// <see cref="Pause"/> is called it keeps accepting tasks and executes none of them, which is
    /// the whole lever: <c>MessageService.ScheduleDrainOne</c> is the ONLY user of a hub's
    /// configured scheduler, so a paused scheduler means "a drain was scheduled and has not run" —
    /// nothing else about the hub is altered.</para>
    ///
    /// <para>🚨 No <c>SemaphoreSlim</c>, no <c>ManualResetEventSlim</c>, no <c>Task.Delay</c>, no
    /// bridge: the pause is a <c>volatile int</c> read under the same plain lock that guards the
    /// held queue, so <see cref="Pause"/> cannot race a concurrent <see cref="QueueTask"/> into
    /// running-anyway or into being dropped. Nothing here waits on anything.</para>
    /// </summary>
    private sealed class PausableTaskScheduler : TaskScheduler
    {
        private readonly Lock gate = new();
        private readonly Queue<Task> held = new();
        private bool paused;

        /// <summary>Stop delivering threads. Tasks already executing run to completion.</summary>
        public void Pause()
        {
            lock (gate)
                paused = true;
        }

        /// <summary>Deliver threads again, flushing everything held while paused.</summary>
        public void Resume()
        {
            Task[] flush;
            lock (gate)
            {
                paused = false;
                flush = held.ToArray();
                held.Clear();
            }
            foreach (var task in flush)
                Dispatch(task);
        }

        protected override void QueueTask(Task task)
        {
            lock (gate)
            {
                if (paused)
                {
                    held.Enqueue(task);
                    return;
                }
            }
            Dispatch(task);
        }

        // Inlining would let the CALLER's thread run the drain, which is precisely the delivery
        // this test withholds. Always false — the hub must be given a thread or get nothing.
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks()
        {
            lock (gate)
                return held.ToArray();
        }

        private void Dispatch(Task task) =>
            ThreadPool.UnsafeQueueUserWorkItem(_ => TryExecuteTask(task), null);
    }

    /// <summary>Captures every Error-level stall verdict, whatever shape it takes.</summary>
    private sealed class VerdictCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capturing(Entries);

        public void Dispose() { }

        private sealed class Capturing(ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Error)
                    return;
                var message = formatter(state, exception);
                if (message.Contains("DISPOSAL DEADLOCK DETECTED", StringComparison.Ordinal)
                    || message.Contains("[DISPOSE-WEDGE]", StringComparison.Ordinal))
                    sink.Enqueue(message);
            }
        }
    }
}
