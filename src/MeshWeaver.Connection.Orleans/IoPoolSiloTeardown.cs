using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace MeshWeaver.Connection.Orleans;

/// <summary>
/// Drains and disposes the mesh's <see cref="IoPoolRegistry"/> as part of SILO SHUTDOWN, and does
/// not let the silo proceed until the join has actually happened.
///
/// <para><b>Why the silo, when a hosted service already drains the mesh.</b>
/// <c>MeshTeardownHostedService</c> runs in <c>StoppedAsync</c> — deliberately, so the mesh
/// outlives Kestrel and every other <c>StopAsync</c>. But the Orleans silo is itself a hosted
/// service, so it stops BEFORE that: by the time the mesh drain runs, every grain has already
/// deactivated, and <c>MessageHubGrain.OnDeactivateAsync</c> calls
/// <c>loadContext.Unload()</c> on each grain's collectible ALC. A pooled I/O leaf still executing
/// that ALC's compiled types when it unloads is the native use-after-unload SIGSEGV — a crash at
/// or near process exit, after every test has passed (issue #613). The grain's own comment
/// asserted "Silo SHUTDOWN is safe (MeshTeardownHostedService drains the whole mesh …)"; the
/// ordering above is why that was not true.</para>
///
/// <para><b>Stage, and why it stops LAST.</b> Orleans starts observers in ascending stage order
/// and stops them in DESCENDING order, so subscribing LOW means stopping LATE. This subscribes at
/// <see cref="ServiceLifecycleStage.First"/> so its <c>OnStop</c> runs after the grain catalog has
/// deactivated everything — the grains get their full, ungated chance to flush final state through
/// the pools — and only then is the pool cancelled and joined. Draining EARLY would be the
/// opposite mistake: <see cref="IoPool.Drain"/> is terminal, so every grain's shutdown write would
/// be cancelled out from under it.</para>
///
/// <para>Pairs with the grain no longer unloading its ALC when the reason is silo shutdown: the
/// process is going away, so an unload buys nothing there and is precisely the window this
/// crash lives in. Belt and braces — this join makes the unload safe wherever it still happens.</para>
///
/// <para>🚨 <b>Everything the stop needs is captured on <c>OnStart</c>, because the container is
/// NOT guaranteed to outlive the stop.</b> The registry used to be resolved lazily inside
/// <c>OnStop</c> on the reasoning that "the container is still alive during OnStop". That holds only
/// on the ORDERLY shutdown path. When host STARTUP is aborted — a rollout replacing a pod that is
/// still starting — <c>Host.StartAsync</c> throws, and <c>RunAsync</c>'s <c>finally</c> goes
/// straight to <c>host.DisposeAsync()</c>: no <c>IHostedService.StopAsync</c> runs, no
/// <c>IHostedLifecycleService.StoppedAsync</c> runs, and the root provider is disposed while the
/// already-started silo is still stopping. This observer then resolved from a dead DI container
/// <c>LifetimeScope</c> and threw <see cref="ObjectDisposedException"/> from the one method whose
/// whole job is to make the release safe — issues #1898 and #1899, both on the same pod and second
/// as the aborted startup that caused them (#1897).</para>
///
/// <para>The repair is the ordering, not a <c>catch</c>: a swallowed
/// <see cref="ObjectDisposedException"/> would make the drain silently not happen, which is the
/// use-after-unload SIGSEGV with its only attribution removed. Capturing at
/// <see cref="ServiceLifecycleStage.First"/> — the stage that starts FIRST, when the container is
/// provably alive — and using the capture at the stop that runs LAST means the join needs nothing
/// from DI at all, on either shutdown path. Same rule
/// <c>MeshTeardownExtensions.TeardownAsync</c> already states: <i>capture mesh-scoped teardown
/// services while the scope is still ALIVE — never resolve DI once disposal has begun.</i></para>
///
/// <para>Note this deliberately does NOT assume the drain faces a settled silo (#1868: a hub build
/// constructs other hubs, so a disposal races a TREE of constructions). It cancels and joins
/// whatever the pools hold, and reports what did not unwind.</para>
/// </summary>
public sealed class IoPoolSiloTeardown(
    IServiceProvider services,
    ILogger<IoPoolSiloTeardown> logger)
    : ILifecycleParticipant<ISiloLifecycle>, ILifecycleObserver
{
    /// <summary>Bounded so a leaf that ignores its token cannot hang silo shutdown; it is reported
    /// instead. Matches <c>MeshTeardownHostedService</c>'s budget.
    ///
    /// <para>The fallback only: the budget comes from <see cref="IoPoolRegistry.SiloJoinBudget"/>
    /// (default 30 s, unchanged) so a TEST can let it EXPIRE and read the report that expiry
    /// produces — the only place the offending pool and leaf are named (#2480).</para></summary>
    private static readonly TimeSpan DefaultJoinBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the stop waits for the stacks of the leaves that outlived the join (#7277): one dump of
    /// the process and one read of it. Past it the stop goes on and says the stacks did not arrive.
    /// </summary>
    internal static readonly TimeSpan StackCaptureBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long the stop waits for accepted writes WITHOUT any of them moving: no hub disposal settled,
    /// no write lane started or finished a write, and none is executing on the store (MeshWeaver#9543,
    /// #9684). Past it whatever is left is stuck, and the stop goes on and names it. A write the store is
    /// executing is not stuck — one statement can take the database longer than this — and is waited for
    /// up to the cap below.
    ///
    /// <para>🚨 <b>The bound of the whole observer is this plus the join budget — 45 s — and does not
    /// grow.</b> While writes keep moving, or one is executing, the wait may run on, but only into the join's time: up to half
    /// of it (15 + 15 = 30 s), and the join that follows gets what is left, never less than the other
    /// half. Test seam (<c>InternalsVisibleTo</c>).</para>
    /// </summary>
    internal TimeSpan DisposalBudget { private get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The stack reader — mesh-scoped (this observer is a silo singleton), holding the DAC pin for the
    /// process. Test seam (<c>InternalsVisibleTo</c>): a reader with no DAC makes every capture fail.
    /// </summary>
    internal BlockedThreadStacks Stacks { private get; init; } = new();

    // Captured on OnStart while the container is provably alive, read on OnStop which may run
    // AFTER the container is gone (see the type remarks). Volatile because start and stop are
    // different lifecycle turns on different threads with no lock between them.
    private volatile IoPoolRegistry? _registry;
    private volatile bool _captured;

    /// <inheritdoc />
    public void Participate(ISiloLifecycle observer) =>
        // First ⇒ started first, STOPPED LAST (Orleans stops in descending stage order).
        observer.Subscribe(nameof(IoPoolSiloTeardown), ServiceLifecycleStage.First, this);

    // 🚨 The ONE DI resolution in this type, and it happens at the FIRST silo stage — the earliest
    // moment the container is provably alive. OnStop must never resolve: see the type remarks for
    // the aborted-startup path that disposes the container without ever running an ordered
    // shutdown. Not `async` either — there is nothing to await; the capture is synchronous.
    Task ILifecycleObserver.OnStart(CancellationToken cancellationToken)
    {
        _registry = services.GetService<IoPoolRegistry>();
        _captured = true;
        return Task.CompletedTask;
    }

    // 🚨 NOT `async`, and nothing here awaits. AGENTS.md: everything is IObservable<T> end-to-end —
    // compose and Subscribe, never await. The single Task exists only because ILifecycleObserver
    // demands one, and it is produced by ONE .ToTask() at the boundary.
    //
    // 🚨 THAT Task IS GENUINELY REQUIRED, and it was re-verified rather than inherited from the
    // IMessageHub.DisposalCompleted documentation that turned out to be wrong (#2301). Orleans'
    // Orleans.ILifecycleObserver declares `Task OnStop(CancellationToken)`; the silo AWAITS what it
    // returns, and that await IS the guarantee that the silo does not release over live pool
    // threads. There is no observable-shaped overload to move to.
    //
    // 🚨 THE DEADLOCK QUESTION FIRST — "whose thread am I blocking, and does the signal I am
    // waiting for need it?" Here: NOBODY'S. This method composes and RETURNS; it never awaits, so
    // no scheduler is held while registry.Disposed is pending. The wait sits at the OUTERMOST
    // edge, which is the whole rule: a Task that is HANDED to the API demanding it is safe, a Task
    // that you then `await` in the middle of your own work is how #2301 parked the grain scheduler
    // its next wait needed. (/async skill, Rule 1a: subscribe, hand back a Task, do not await
    // inside the turn.)
    //
    // 🚨 The wait is ReactiveCompletion.ObserveCompletion, never Rx's own observable-to-Task
    // bridge (maintainer, 2026-08-30: "no ToTask ever"). This paragraph used to argue the bridge
    // was safe HERE because IoPoolRegistry.Disposed is an AsyncSubject<int> that fires once and
    // cannot fault afterwards — but the signal handed to the wait is not that subject, it is the
    // COMPOSITION below (.Timeout / .Catch / .Do / .Select), and this file's own rule already
    // said: where a signal can emit and then fault — anything composed, merged, or polled — use
    // ObserveCompletion, which keeps its error arm attached after the task settles AND completes
    // with RunContinuationsAsynchronously so Orleans' shutdown continuation is never resumed
    // inline on the last pool leaf's unwinding thread.
    //
    // The remaining secondary property, still checked:
    //   • every fault is observed BEFORE the wait — the .Catch below is inside the composition, so
    //     nothing can fault past it into an unobserved task;
    //   • the .Timeout is a REPORTED budget on a join, not a silent race: expiry lands in Report(joined: false)
    //     as a LogError naming the consequence. It is the weaker class #2488 lists at 4–5, kept
    //     because a silo that never releases is worse than one that releases loudly.
    //
    // Orleans awaits the returned Task, which is what holds the silo back until the pools report.
    // That is the whole guarantee, and it costs no thread: nothing is parked here, the completion
    // arrives on whichever thread the last leaf unwinds on.
    Task ILifecycleObserver.OnStop(CancellationToken cancellationToken)
    {
        if (!_captured)
        {
            // Orleans only stops observers whose start completed, so this is not expected — but a
            // teardown that did not run must SAY so rather than return like a clean join. Silence
            // here would leave a later use-after-unload SIGSEGV with no attribution at all.
            logger.LogError(
                "IoPoolSiloTeardown: OnStop ran without OnStart, so no IoPoolRegistry was ever "
                + "captured — pooled I/O has NOT been drained and the silo is releasing over "
                + "whatever is still in flight. Do not resolve it here: on an aborted startup the "
                + "container is already disposed (#1898).");
            return Task.CompletedTask;
        }

        // Read the capture — never a resolve. The container may already be disposed by now.
        var registry = _registry;
        if (registry is null)
            // Nothing registered pooled I/O in this container (a silo without the mesh services),
            // so there is genuinely nothing to drain. Distinct from the case above: this one is a
            // real no-op, not an unrun teardown.
            return Task.CompletedTask;

        logger.LogInformation(
            "IoPoolSiloTeardown: draining pooled I/O before the silo releases (in-flight={InFlight})",
            registry.TotalInFlight);

        // Read off the captured registry — never resolved here (see the type remarks).
        var budget = registry.SiloJoinBudget > TimeSpan.Zero ? registry.SiloJoinBudget : DefaultJoinBudget;

        // 🚨 THE HUB DISPOSALS FIRST (MeshWeaver#9543). A grain's OnDeactivateAsync starts its
        // hub's dispose and returns at once, so when the catalog has deactivated every grain their
        // dispose FLUSHES (the final save of pending state) are still queued on the serial write
        // lanes. Disposing the registry then refused every one of them ("Write lane … was disposed
        // before this write's turn") and the pending state was lost — about 33,000 refusals a day on
        // the control instance, one burst per pod stop. Let the tracked disposals settle, bounded,
        // while the lanes and pools are still alive; only then cancel and join.
        //
        // 🚨 AND THE LANES' OWN QUEUES (MeshWeaver#9684), for as long as they MOVE: one partition's hubs
        // flush one at a time through one lane, so a flat bound refused the tail of a long queue while the
        // store was still taking it.
        var stopping = System.Diagnostics.Stopwatch.StartNew();
        var total = DisposalBudget + budget;
        return registry.WhenAcceptedWritesSettled(DisposalBudget, DisposalBudget + budget / 2)
            .Do(left =>
            {
                if (left.StillRunning.Count > 0)
                    logger.LogError(
                        "IoPoolSiloTeardown: {Count} hub disposal(s) did not finish within {Waited} — their "
                        + "dispose flush is refused by the lane disposal that follows and its pending state is "
                        + "NOT saved: {Owners}. Lanes holding writes: {LaneCount}. Pools: {Pools}",
                        left.StillRunning.Count, left.Waited,
                        string.Join(", ", left.StillRunning.Take(20)) + (left.StillRunning.Count > 20 ? ", …" : ""),
                        left.HeldLanes.Count, Pools());
                if (left.HeldLanes.Count > 0)
                    logger.LogError(
                        "IoPoolSiloTeardown: {Writes} accepted write(s) had not run after {Waited} — the lane "
                        + "disposal that follows refuses the queued ones and they are NOT saved, and cancels the "
                        + "executing ones, which are saved only if the store committed them first: {Lanes}. "
                        + "Paths: {Paths}. Pools: {Pools}",
                        left.HeldLanes.Sum(lane => Running(lane) + lane.Waiting), left.Waited,
                        string.Join(", ", left.HeldLanes.Take(20).Select(Describe))
                        + (left.HeldLanes.Count > 20 ? ", …" : ""),
                        // What to look at afterwards: nothing else holds these states (#9684).
                        left.HeldPaths.Count == 0
                            ? "(not named by their callers)"
                            : string.Join(", ", left.HeldPaths.Take(50)) + (left.HeldPaths.Count > 50 ? ", …" : ""),
                        Pools());

                static int Running(SerialWriteLaneReading lane) => lane.InFlight + lane.WaitingForSlot;

                // WHY a lane still holds writes (MeshWeaver#9543): its write is executing on the store, or
                // it has its turn but no pool slot — the pools' readings then say which one is full. Lanes
                // that hold nothing while hubs are still running mean the hubs wait for something else.
                static string Describe(SerialWriteLaneReading lane) =>
                    $"{lane.Name} ({lane.InFlight} executing{(lane.HeadIsDelete ? " (a delete)" : "")}, "
                    + $"{lane.WaitingForSlot} waiting for a pool slot, {lane.Waiting} queued)";

                string Pools() => string.Join(", ", registry.Snapshot()
                    .Where(pool => pool.InFlight > 0 || pool.Waiting > 0)
                    .Select(pool => $"{pool.Name} ({pool.InFlight} of {pool.MaxConcurrency} in use, {pool.Waiting} waiting)")
                    .DefaultIfEmpty("all idle"));
            })
            // 🚨 Whatever went wrong above, the disposal below still runs (MeshWeaver#10030): a fault here
            // used to skip it, leaving every lane and pool live under a released silo. The wait itself only
            // reads counters; what can throw is the REPORT — an ILogger rethrows its providers' failures.
            .Catch<IoPoolRegistry.StopSettlement, Exception>(ex =>
            {
                try
                {
                    logger.LogError(ex,
                        "IoPoolSiloTeardown: waiting for the accepted writes, or reporting what was left of them, "
                        + "failed — writes may have been given up without being named; the stop goes on");
                }
                catch (Exception logFailure)
                {
                    // The logger is what failed. The container's own output is the last channel left.
                    Console.Error.WriteLine(
                        $"IoPoolSiloTeardown: the stop goes on after {ex}; logging that failed too: {logFailure}");
                }
                return Observable.Return(new IoPoolRegistry.StopSettlement([], [], stopping.Elapsed));
            })
            .SelectMany(_ =>
            {
                // What the wait above took beyond its own budget comes off the join, so the two together
                // stay inside the bound they always had.
                var remaining = total - stopping.Elapsed;
                var join = remaining < budget ? remaining : budget;
                // Dispose CANCELS every leaf and RETURNS — a live change-feed leaf never completes on
                // its own, so a wait-without-cancel would burn the budget and then release over live
                // work. It does not join; Disposed is what completes once the last leaf has unwound.
                registry.Dispose();
                return registry.Disposed
                    .Timeout(join)
                    // A timeout means a leaf never unwound. Report it as a failed join rather than
                    // faulting: shutdown must continue, and the log below is the only attribution a
                    // later SIGSEGV gets.
                    .Select(_ => (Joined: true, Join: join))
                    .Catch<(bool Joined, TimeSpan Join), Exception>(_ => Observable.Return((Joined: false, Join: join)));
            })
            .Do(_ =>
            {
                // A disposal that registered after the wait closed was waited for by nobody: its
                // flush may have met a disposed lane. Count it loudly rather than lose it quietly.
                var late = registry.LateDisposalRegistrations;
                if (late > 0)
                    logger.LogError(
                        "IoPoolSiloTeardown: {Late} hub disposal(s) registered after the stop's wait had "
                        + "closed — nothing waited for their dispose flush, which may have been refused",
                        late);
            })
            .SelectMany(end => Report(end.Joined, registry, end.Join))
            .FirstAsync()
            .ObserveCompletion(
                ex => logger.LogError(ex,
                    "IoPoolSiloTeardown: the drain signal faulted AFTER the join settled — "
                    + "reported, not orphaned"));
    }

    /// <summary>
    /// The teardown's verdict. <paramref name="joined"/> is <c>false</c> when the join budget
    /// expired, <c>true</c> when every pool reported.
    ///
    /// <para>🚨 <b>There are exactly TWO outcomes, and that is by construction.</b> A pool's
    /// <c>Disposed</c> fires only once its last leaf has unwound, so it carries no residual: live
    /// work that outlives the join makes the aggregate NEVER fire, which is the timeout branch — not
    /// a third "N leaves survived" branch, which this method used to carry and which could never be
    /// reached (MeshWeaver.Feedback#24). The timeout branch is therefore the ONLY attribution a
    /// subsequent SIGSEGV gets, and it must NAME the pool and the leaf: the per-pool record rides
    /// each pool's own <c>Disposed</c>, a signal a pool whose leaf never unwinds never publishes, so
    /// <see cref="IoPoolRegistry.UnreportedResiduals"/> reads the pools the join was waiting on
    /// directly (#2480 — 18 occurrences of a bare sentence before it did).</para>
    /// </summary>
    private IObservable<Unit> Report(bool joined, IoPoolRegistry registry, TimeSpan budget)
    {
        if (joined)
        {
            logger.LogInformation("IoPoolSiloTeardown: pooled I/O joined — no pool thread is running");
            return Observable.Return(Unit.Default);
        }

        // Never downgrade this: the silo is about to release (and any remaining ALC to unload) over
        // a thread still in that code.
        var stuck = registry.UnreportedResiduals();
        logger.LogError(
            "IoPoolSiloTeardown: pooled I/O did not finish within {Budget} — the silo is "
            + "releasing over live work. A leaf ignored its cancellation token; fix the leaf, "
            + "do not widen the budget. Did NOT report: {Stuck}.",
            budget,
            stuck.Count == 0
                // Not a clean join: the budget DID expire. Every pool having reported while the
                // aggregate never fired is a defect in the registry's own Zip, not in a leaf —
                // so it must read as the different finding it is rather than as no finding.
                ? "(no pool is still holding a leaf — every pool reported, yet the aggregate "
                  + "join never completed: that is a defect in IoPoolRegistry.Dispose's Zip, "
                  + "NOT a leaf ignoring its token)"
                : string.Join(" | ", stuck));
        return ReportBlockedStacks(stuck, registry);
    }

    /// <summary>
    /// 🚨 For every SYNCHRONOUS leaf that outlived the join, the stack of the thread it is holding —
    /// read ONCE, from one dump of this process (<see cref="BlockedThreadStacks"/>), and logged as one
    /// Warning per leaf beside the expiry above (#7277).
    ///
    /// <para><b>Why.</b> A synchronous leaf (a blocking leaf, or a <c>SubscribeThroughPool</c>
    /// subscribe) holds its thread until it returns and takes no token, so the expiry's site — one
    /// <c>MeshQuery</c> fan-out type for every query in the process — and its "ignored its cancellation
    /// token" wording cannot say what it is waiting on. Its thread's stack can: the blocking frame is
    /// at the top. An async leaf holds no thread, so it has no stack to read.</para>
    ///
    /// <para>Bounded by <see cref="StackCaptureBudget"/> and run on its own thread, never a pool's —
    /// every pool is disposed by now. A capture that fails or does not arrive in time is said so, per
    /// leaf, with the thread it was after; it never fails the stop.</para>
    /// </summary>
    private IObservable<Unit> ReportBlockedStacks(IReadOnlyList<IoPoolRegistry.PoolResidual> stuck, IoPoolRegistry registry)
    {
        var leaves = stuck
            .SelectMany(r => r.SynchronousLeaves.Select(leaf => (r.Pool, Leaf: leaf)))
            .ToArray();
        if (leaves.Length == 0)
            return Observable.Return(Unit.Default);
        var threads = leaves.Select(l => l.Leaf.ManagedThreadId).Distinct().ToArray();
        return Observable.Start(() => Stacks.Capture(threads), NewThreadScheduler.Default)
            .Timeout(StackCaptureBudget)
            .Do(byThread =>
            {
                foreach (var (pool, leaf) in leaves)
                {
                    // 🚨 The thread id names a thread, not the leaf: a leaf that returned between the
                    // expiry's snapshot and the dump handed its thread back, and the stack read from
                    // it is then whatever that thread ran next. The ticket is the leaf's own, and a
                    // synchronous leaf holds its thread for as long as the ticket lives — live both
                    // before and after the dump means the stack is the leaf's.
                    if (!registry.IsLeafInFlight(pool, leaf))
                    {
                        logger.LogWarning(
                            "IoPoolSiloTeardown: the {Pool} leaf {Site} outlived the join on managed thread {Thread} "
                            + "but returned before its stack could be read — the dump's stack of that thread is "
                            + "NOT attributed to it",
                            pool, leaf.Site, leaf.ManagedThreadId);
                        continue;
                    }
                    logger.LogWarning(
                        "IoPoolSiloTeardown: the {Pool} leaf {Site} still holds managed thread {Thread} after the join "
                        + "expired — the frame it is stuck in is at the top of that thread's stack, read once from a "
                        + "dump of this process:{Stack}",
                        pool, leaf.Site, leaf.ManagedThreadId,
                        byThread.TryGetValue(leaf.ManagedThreadId, out var stack) ? stack : " (not in the capture)");
                }
            })
            .Select(_ => Unit.Default)
            .Catch<Unit, Exception>(ex =>
            {
                foreach (var (pool, leaf) in leaves)
                {
                    // The same ticket check as above: a leaf that returned meanwhile does not "still
                    // hold" anything, whether or not the capture worked.
                    if (!registry.IsLeafInFlight(pool, leaf))
                    {
                        logger.LogWarning(
                            "IoPoolSiloTeardown: the {Pool} leaf {Site} outlived the join on managed thread {Thread} "
                            + "but returned before its stack could be read — the dump's stack of that thread is "
                            + "NOT attributed to it",
                            pool, leaf.Site, leaf.ManagedThreadId);
                        continue;
                    }
                    logger.LogWarning(
                        "IoPoolSiloTeardown: the {Pool} leaf {Site} still holds managed thread {Thread} after the join "
                        + "expired, and its stack could not be read ({Reason}) — read it from a dump of this pod with "
                        + "AnalyzeDump (clrstack) instead",
                        pool, leaf.Site, leaf.ManagedThreadId,
                        ex is TimeoutException
                            ? $"the capture did not finish within {StackCaptureBudget}"
                            : $"{ex.GetType().Name}: {ex.Message}");
                }
                return Observable.Return(Unit.Default);
            });
    }
}

/// <summary>DI wiring for <see cref="IoPoolSiloTeardown"/>.</summary>
public static class IoPoolSiloTeardownExtensions
{
    /// <summary>
    /// Registers <see cref="IoPoolSiloTeardown"/> as a silo lifecycle participant, so pooled I/O is
    /// cancelled and JOINED — bounded — before the silo releases.
    ///
    /// <para>"Joined" is the behaviour callers must plan for: <c>OnStop</c> returns a Task that
    /// completes only once every pool has reported, so Orleans genuinely holds shutdown until then.
    /// It is not fire-and-forget. The join costs no thread (the body is a reactive composition, not
    /// an await), and it is bounded by <c>JoinBudget</c>: on timeout the residual is logged as an
    /// error and shutdown proceeds rather than hanging. (Copilot review, #1903.)</para>
    /// </summary>
    /// <param name="services">The service collection to add the participant to.</param>
    /// <returns>The same service collection for further chaining.</returns>
    public static IServiceCollection AddIoPoolSiloTeardown(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(IoPoolSiloTeardown)))
            return services;
        services.AddSingleton<IoPoolSiloTeardown>();
        services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(sp =>
            sp.GetRequiredService<IoPoolSiloTeardown>());
        return services;
    }
}
