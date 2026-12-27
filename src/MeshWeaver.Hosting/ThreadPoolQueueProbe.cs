namespace MeshWeaver.Hosting;

/// <summary>
/// Measures how long a work item waits in the ThreadPool's queue before it starts — the quantity
/// Orleans' <c>LocalSiloHealthMonitor</c> reports as ".NET Thread Pool execution stalled for N s"
/// (MeshWeaver#5388). One probe item is in the queue at a time: <see cref="Poll"/> queues a fresh one
/// as soon as the previous one has started, and otherwise answers how long the outstanding one has
/// been waiting.
///
/// <para>🚨 <b>Why the counters alone were not enough.</b> The <c>[POOLSTALL]</c> capture first fired
/// only on a heartbeat period in which the pool completed NOTHING with work queued at both ends. On
/// memex-cloud pod <c>…5cf7b87497-4l9xx</c> (2026-11-09 22:55Z) Orleans logged stalls of 15.6&#160;s and
/// 10.1&#160;s while the heartbeat read <c>poolPending=11196 poolCompleted(+9310)</c> and
/// <c>poolPending=11813 poolCompleted(+1284)</c>: a burst of ~11,000 queued items that 32 threads were
/// still draining. Each period completed SOMETHING, so the capture never fired, and five of the six
/// stalls logged after the capture shipped left no frames. A queue that drains too slowly delays
/// every item behind it exactly as a parked pool does; this probe measures that delay directly.</para>
///
/// <para>Owned by the heartbeat's dedicated thread, which is the only caller of <see cref="Poll"/>.
/// The start time is the one value shared with a pool thread, written once per probe.</para>
/// </summary>
/// <param name="enqueue">Queues a callback on the ThreadPool and answers whether it was queued. The
/// production one is <see cref="ThreadPool.UnsafeQueueUserWorkItem(WaitCallback, object?)"/>, which puts
/// the item on the GLOBAL queue — where a timer's callback, and so the Orleans health monitor's, also waits.</param>
/// <param name="clock">The clock <see cref="Poll"/> is asked on, read by the item itself as it starts, so
/// a wait that begins and ends between two polls is still measured. Null measures up to the poll that
/// notices the start.</param>
internal sealed class ThreadPoolQueueProbe(Func<Action, bool> enqueue, Func<TimeSpan>? clock = null)
{
    /// <summary>A probe on the real ThreadPool.</summary>
    /// <param name="clock">The clock the caller polls on, or null.</param>
    public ThreadPoolQueueProbe(Func<TimeSpan>? clock = null)
        : this(static callback => ThreadPool.UnsafeQueueUserWorkItem(RunCallback, callback), clock)
    {
    }

    private static void RunCallback(object? state)
    {
        if (state is Action callback)
            callback();
    }

    private TimeSpan? queuedAt;
    private Probe? outstanding;

    /// <summary>
    /// How long the previous probe waited in the queue, when the last <see cref="Poll"/> found it
    /// started; null when that poll found it still waiting, or had none to look at.
    /// </summary>
    public TimeSpan? FinishedWait { get; private set; }

    /// <summary>
    /// Queues a probe if none is outstanding, and answers how long the outstanding one has waited
    /// without starting — <see cref="TimeSpan.Zero"/> when it has started (or was just queued).
    /// </summary>
    /// <param name="now">The heartbeat's monotonic clock.</param>
    /// <returns>How long the outstanding probe has been queued without starting.</returns>
    public TimeSpan Poll(TimeSpan now)
    {
        FinishedWait = null;
        if (outstanding is { } probe && queuedAt is { } since)
        {
            var started = Volatile.Read(ref probe.StartedAtTicks);
            if (started == NotStarted)
                return now - since;
            FinishedWait = (clock is null ? now : TimeSpan.FromTicks(started)) - since;
            outstanding = null;
        }

        var next = new Probe();
        if (!enqueue(() => Volatile.Write(ref next.StartedAtTicks, clock?.Invoke().Ticks ?? 0)))
        {
            // Not queued, so it can never start: holding it would grow a wait no queue imposed and
            // file a spurious capture. The next poll tries again.
            outstanding = null;
            queuedAt = null;
            return TimeSpan.Zero;
        }

        queuedAt = now;
        outstanding = next;
        return TimeSpan.Zero;
    }

    private const long NotStarted = -1;

    private sealed class Probe
    {
        public long StartedAtTicks = NotStarted;
    }
}
