using System.Collections.Concurrent;
using System.Reactive.Concurrency;
using System.Reactive.Linq;

namespace MeshWeaver.Messaging;

/// <summary>
/// The ONE process-wide ticker behind every hub's disposal stall detector (Systemorph/MeshWeaver#8827,
/// #8828) — the same consolidation #5388 made for the stale-callback scan
/// (<see cref="StaleCallbackScanRegistry"/>), applied to the teardown side.
///
/// <para><b>The shape this removes.</b> Each disposing hub used to arm its own
/// <c>Observable.Timer(8 s, 8 s)</c> at <c>Dispose()</c>. That is one <c>System.Threading.Timer</c> per
/// hub, and every firing is a ThreadPool work item — plus a second one for the verdict's
/// <c>ObserveOn</c>. Hubs torn down in one wave (an Orleans activation-collection sweep deactivates
/// thousands of grains in the same second) armed in the same second, so their first ticks landed in
/// the same second too. Measured on memex-cloud 2026-12-10 18:29Z: a wave of grain deactivations began
/// at 18:29:35, and the queue census at 18:29:45.741 read <b>3,793 of 5,499</b> queued items as
/// <c>PeriodicTimer → MessageHub.&lt;Dispose&gt;</c> — eight seconds after the wave, exactly the watchdog's
/// budget. The pool went from 0 to 2,587 pending in one heartbeat, then to 7,923; every query fan-in
/// on the replica missed its 15 s Initial bound (#8827) and 42 hubs' own watchdogs then read the
/// starved pool as "THE PUMP IS NOT TURNING" (#8828). The detector built to explain a stall was the
/// flood that caused it.</para>
///
/// <para><b>The fix is one timer.</b> A disposing hub ARMS a watch here; every progress signal moves the
/// watch's deadline out by the budget; ONE tick every <see cref="Resolution"/> walks the watches on ONE
/// pool item and runs the verdict for each watch whose deadline has passed, sequentially. N disposing
/// hubs cost one timer and one work item per tick instead of 2N work items in the same instant. The
/// verdicts themselves are unchanged; a verdict fires between <c>budget</c> and
/// <c>budget + resolution</c> after the last progress (it was exactly <c>budget</c>), and repeats every
/// budget while the stall persists, as before.</para>
///
/// <para><b>Off the progress path.</b> <see cref="Watch.Progress"/> is a lock-free swap of an immutable
/// state — no verdict, no lock, no scheduling runs on the thread that reported progress (which holds the
/// emitting hub's own <c>locker</c>), so the lock-order inversion the previous <c>ObserveOn</c> guarded
/// against cannot arise.</para>
///
/// <para><b>The budget is RUNNING time (#9996).</b> While the garbage collector pauses the process, no hub can
/// make progress, so a pause does not count: a watch's deadline moves out by the pause time that passed since its
/// last progress. Without that, a process that spent 83 % of its time in collections had about 1.4 s of every
/// 8 s budget to run in, and healthy teardowns were reported as deadlocks seconds before it ran out of memory.
/// A real stall is still judged, after a full budget of time in which the process could run.</para>
/// </summary>
public sealed class DisposalWatchdogRegistry
{
    /// <summary>How often the shared ticker looks: the granularity of a verdict's lateness.</summary>
    public static readonly TimeSpan DefaultResolution = TimeSpan.FromSeconds(1);

    /// <summary>The process-wide registry every hub's teardown arms its watch with.</summary>
    public static DisposalWatchdogRegistry Shared { get; } =
        new(DefaultResolution, MessageHub.DisposalWatchdogTimeout);

    private readonly IScheduler scheduler;
    private readonly Func<TimeSpan> totalPause;
    private readonly ConcurrentDictionary<long, Watch> watches = new();
    private readonly object timerGate = new();
    private IDisposable? timer;
    private long nextId;
    private int timersStarted;
    private int ticking;

    /// <summary>Creates a registry. Applications use <see cref="Shared"/>; the scheduler is for tests.</summary>
    /// <param name="resolution">How often the ticker walks the watches.</param>
    /// <param name="budget">How long a watch may see no progress before its verdict runs.</param>
    /// <param name="scheduler">The clock and timer; <see cref="DefaultScheduler"/> when null.</param>
    public DisposalWatchdogRegistry(TimeSpan resolution, TimeSpan budget, IScheduler? scheduler = null)
        : this(resolution, budget, scheduler, GC.GetTotalPauseDuration)
    {
    }

    /// <summary>The same, with the process's accumulated pause time given (tests).</summary>
    /// <param name="resolution">How often the ticker walks the watches.</param>
    /// <param name="budget">How long a watch may see no progress before its verdict runs.</param>
    /// <param name="scheduler">The clock and timer; <see cref="DefaultScheduler"/> when null.</param>
    /// <param name="totalPause">How long the process has been paused in total, never decreasing.</param>
    public DisposalWatchdogRegistry(TimeSpan resolution, TimeSpan budget, IScheduler? scheduler, Func<TimeSpan> totalPause)
    {
        this.totalPause = totalPause;
        Resolution = resolution;
        Budget = budget;
        this.scheduler = scheduler ?? DefaultScheduler.Instance;
    }

    /// <summary>How often the ticker walks the watches.</summary>
    public TimeSpan Resolution { get; }

    /// <summary>How long a watch may see no progress before its verdict runs.</summary>
    public TimeSpan Budget { get; }

    /// <summary>How many timers this registry has started: one per busy period (the ticker stops when the
    /// last watch is disposed), however many watches were armed in it. The number the one-timer invariant
    /// is pinned on.</summary>
    public int TimersStarted => Volatile.Read(ref timersStarted);

    /// <summary>The live (armed, not yet disposed) watches.</summary>
    public int Count => watches.Count;

    /// <summary>
    /// Arms a watch: <paramref name="onStall"/> runs, with the last progress description, once no
    /// progress has been reported for <see cref="Budget"/> — and again every budget while that stays
    /// so. Dispose the watch when the teardown completes. The registry holds the watch (and so the
    /// callback) strongly until then.
    /// </summary>
    /// <param name="onStall">The verdict; must not block for long — it runs on the shared tick.</param>
    /// <param name="initialProgress">The progress description the watch starts from.</param>
    /// <returns>The watch: report progress on it, dispose it to stop watching.</returns>
    public Watch Arm(Action<string> onStall, string initialProgress)
    {
        var id = Interlocked.Increment(ref nextId);
        var watch = new Watch(this, id, onStall, new WatchState(initialProgress, scheduler.Now + Budget, totalPause()));
        watches[id] = watch;
        EnsureTimer();
        return watch;
    }

    /// <summary>
    /// Starts the ticker unless it runs. Always under the gate, and always AFTER the watch was added: the
    /// idle stop in <see cref="StopIfIdle"/> checks emptiness under the same gate, so a watch is never left
    /// armed with no ticker.
    /// </summary>
    private void EnsureTimer()
    {
        lock (timerGate)
        {
            if (timer is not null) return;
            Interlocked.Increment(ref timersStarted);
            timer = Observable.Interval(Resolution, scheduler).Subscribe(_ => Tick());
        }
    }

    /// <summary>
    /// Stops the ticker once nothing is armed, so an idle process pays no tick; the next
    /// <see cref="Arm"/> starts it again.
    /// </summary>
    private void StopIfIdle()
    {
        lock (timerGate)
        {
            if (!watches.IsEmpty || timer is null) return;
            timer.Dispose();
            timer = null;
        }
    }

    /// <summary>Whether the ticker is running now.</summary>
    public bool TimerRunning
    {
        get { lock (timerGate) return timer is not null; }
    }

    /// <summary>One walk over the armed watches. Internal so a test can drive it without a clock.</summary>
    internal void Tick()
    {
        // An overlapping tick (a walk that outlasted the resolution) is skipped, never run beside the
        // first: every watch's verdicts stay serial, as they were under the per-hub ObserveOn.
        if (Interlocked.CompareExchange(ref ticking, 1, 0) != 0) return;
        try
        {
            var now = scheduler.Now;
            var paused = totalPause();
            foreach (var watch in watches.Values)
                watch.CheckAt(now, paused);
        }
        finally
        {
            Volatile.Write(ref ticking, 0);
        }
        StopIfIdle();
    }

    /// <param name="LastProgress">What moved last.</param>
    /// <param name="Deadline">When the budget ends if the process is never paused.</param>
    /// <param name="PausedAtStart">The process's total pause time when this budget started.</param>
    internal sealed record WatchState(string LastProgress, DateTimeOffset Deadline, TimeSpan PausedAtStart);

    /// <summary>One hub's armed stall detector.</summary>
    public sealed class Watch : IDisposable
    {
        private readonly DisposalWatchdogRegistry owner;
        private readonly long id;
        private readonly Action<string> onStall;
        private WatchState state;
        private int disposed;

        internal Watch(DisposalWatchdogRegistry owner, long id, Action<string> onStall, WatchState state)
        {
            this.owner = owner;
            this.id = id;
            this.onStall = onStall;
            this.state = state;
        }

        /// <summary>Reports progress: the stall budget restarts from now. Lock-free; runs no verdict.</summary>
        /// <param name="description">What moved.</param>
        public void Progress(string description)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            Volatile.Write(ref state, new WatchState(description, owner.scheduler.Now + owner.Budget, owner.totalPause()));
        }

        internal void CheckAt(DateTimeOffset now, TimeSpan paused)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            var seen = Volatile.Read(ref state);
            // Time in which the process was paused is no time without progress (#9996).
            if (now < seen.Deadline + (paused - seen.PausedAtStart)) return;
            // The next verdict is one budget later. A Progress that lands before the compare-exchange
            // wins (the exchange fails, no verdict). One that lands after it replaced the state the
            // exchange wrote, so it is read again right before the verdict and still wins. Only a
            // Progress inside the few instructions between that re-read and the call can no longer stop
            // the verdict — which then reports the stall that was true when it was decided.
            var next = seen with { Deadline = now + owner.Budget, PausedAtStart = paused };
            if (!ReferenceEquals(Interlocked.CompareExchange(ref state, next, seen), seen))
                return;
            if (!ReferenceEquals(Volatile.Read(ref state), next) || Volatile.Read(ref disposed) != 0)
                return;
            try { onStall(seen.LastProgress); }
            catch { /* a diagnostic: one hub's failed verdict must not stop the others */ }
        }

        /// <summary>Stops watching. Idempotent.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            owner.watches.TryRemove(id, out _);
        }
    }
}
