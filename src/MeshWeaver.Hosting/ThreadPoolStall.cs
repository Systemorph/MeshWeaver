using System.Globalization;
using System.Text;

namespace MeshWeaver.Hosting;

/// <summary>
/// Reads the managed stacks of this process's ThreadPool workers — the frames a stalled pool's
/// workers are standing in. Implemented where the stack reader lives (the Orleans connection's
/// <c>BlockedThreadStacks</c>, one <c>Normal</c> minidump of this process read back with ClrMD);
/// a host that registers none simply gets no <c>[POOLSTALL]</c> stacks, and the heartbeat says so.
/// </summary>
public interface IThreadPoolWorkerStacks
{
    /// <summary>
    /// One entry per ThreadPool worker thread: its frames, innermost first, one per line. Blocking
    /// (it writes and reads a dump of the process), so it is called only from the heartbeat's own
    /// dedicated thread. Throws when the dump cannot be written or read — the caller reports why.
    /// </summary>
    /// <returns>The workers' stacks.</returns>
    IReadOnlyList<string> CaptureWorkerStacks();

    /// <summary>
    /// The pool workers' stacks AND every other managed thread's, from ONE dump — the other threads are
    /// where a lock the workers wait on may be held (a timer thread, a scheduler thread), so the
    /// <c>[POOLSTALL]</c> line can name the candidate holder (MeshWeaver#5388). The default answers the
    /// workers alone and reports the other threads as NOT READ (null), so a reader that cannot see them
    /// keeps working and the line does not mistake "not read" for "read, and no holder there".
    /// Blocking, and throws, exactly as <see cref="CaptureWorkerStacks"/>.
    /// </summary>
    /// <returns>The workers' stacks and the other threads' stacks.</returns>
    ThreadPoolStacks CaptureStacks() => new(CaptureWorkerStacks(), null);
}

/// <summary>
/// What one <c>[POOLSTALL]</c> capture read: every ThreadPool worker's stack, and every other managed
/// thread's. Each entry is one thread's frames, innermost first, one <c>at …</c> per line.
/// </summary>
/// <param name="Workers">The ThreadPool worker threads' stacks.</param>
/// <param name="OtherThreads">Every other live managed thread's stack — where a lock holder may stand — or
/// null when the reader did not read them (an empty list means it read them and there were none).</param>
public sealed record ThreadPoolStacks(IReadOnlyList<string> Workers, IReadOnlyList<string>? OtherThreads);

/// <summary>
/// The <c>[POOLSTALL]</c> reading (MeshWeaver#5388): when a whole heartbeat period passes in which
/// the ThreadPool finished NOTHING while work sat queued, the heartbeat captures every pool worker's
/// stack once and prints them grouped by their top frames, so the frame that held the pool is named
/// by the stall itself. A second trigger, <see cref="ShouldCaptureQueueDelay"/>, captures when a probe
/// work item has waited in the queue past <see cref="QueueDelayCaptureThreshold"/> — the stall of a
/// pool that IS completing work, but too slowly to drain a burst queued ahead of everything else.
///
/// <para>🚨 <b>Why this exists.</b> The 2026-11-02 08:58Z stall on memex-cloud (21.95&#160;s and
/// 24.27&#160;s <c>LocalSiloHealthMonitor</c> readings) left a heartbeat that was ON TIME
/// (<c>gap=10.0x s</c>, so neither a machine pause nor a crash dump), GC at ~8&#160;% of wall time, and
/// 69 pool threads with <c>poolCompleted(+0)</c> and <c>poolPending</c> climbing past 20,000 for most
/// of 50&#160;s — genuine starvation. Nothing in the log could say what those 69 threads were doing:
/// the process exited cleanly after its drain, so no dump exists, and no governed action can take the
/// stacks of a live pod. A stall that cannot name its frame is re-filed, re-triaged and re-guessed
/// every time; this makes the next one name it.</para>
///
/// <para><b>Cost.</b> One <c>Normal</c> minidump (thread stacks and module data, no heap) suspends the
/// process for about a second on a small process; it runs at most once per <see cref="CaptureCooldown"/>,
/// and only on a tick whose pool already made no progress for a whole period. 🚨 The suspension GROWS with
/// the process: on memex-cloud on 2026-12-10 a capture at a ~4.9 GiB heap wrote 540 MB and suspended the
/// runtime 6.7 s (Orleans: "Runtime Platform stalled for 00:00:06.7", 0 s of it GC), queries missed their
/// 15 s bound right after and disposal-stall verdicts counted the frozen seconds; on 2026-12-18 one took
/// 7.6 s. The queue-delay trigger fires on a pool that IS serving, so above
/// <see cref="StackCaptureHeapLimitBytes"/> the line is written WITHOUT stacks, saying why
/// (<see cref="StackCaptureRefusal"/>, MeshWeaver#9576).</para>
/// </summary>
public static class ThreadPoolStall
{
    /// <summary>The least time between two captures in one process. A stall that persists is one stall.</summary>
    public static readonly TimeSpan CaptureCooldown = TimeSpan.FromMinutes(30);

    /// <summary>The managed heap above which no stack dump is taken: the dump's suspension grows with the
    /// process (≈1 s at well under 1 GiB, 6.7 s at ~4.9 GiB), and a multi-second freeze of a serving
    /// process costs more than the stacks are worth (MeshWeaver#9576).</summary>
    public const long StackCaptureHeapLimitBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// Why the workers' stacks must NOT be captured at <paramref name="heapBytes"/>, or null when they may.
    /// The text becomes the line's <c>failure</c>, so a skipped capture is said, never silent.
    /// </summary>
    /// <param name="heapBytes">The managed heap at the capture (<see cref="ProcessLivenessSample.HeapBytes"/>).</param>
    /// <returns>The refusal, or null to capture.</returns>
    public static string? StackCaptureRefusal(long heapBytes) =>
        heapBytes <= StackCaptureHeapLimitBytes
            ? null
            : string.Create(CultureInfo.InvariantCulture,
                $"{RefusalPrefix}the managed heap is {heapBytes / (1024.0 * 1024 * 1024):0.00} GiB, above the {StackCaptureHeapLimitBytes / (1024 * 1024 * 1024)} GiB at which a dump suspends the process for seconds (MeshWeaver#9576)");

    /// <summary>Opens every <see cref="StackCaptureRefusal"/>, so <see cref="Render"/> prints a capture the
    /// policy REFUSED apart from one that was attempted and failed: an operator counting "could NOT be read"
    /// lines counts capture failures only.</summary>
    private const string RefusalPrefix = "not captured: ";

    /// <summary>How many of a worker's innermost frames decide which group it belongs to.</summary>
    public const int FramesPerGroup = 12;

    /// <summary>How many groups the line prints, largest first; the rest are counted.</summary>
    public const int MaxGroups = 8;

    /// <summary>
    /// How many distinct OUTER continuations of one group are printed in full. Workers sharing their
    /// innermost frames can have been called from different places — that caller is what the capture
    /// exists to name, so each distinct one is printed once, most frequent first; the rest are counted.
    /// </summary>
    public const int MaxCallersPerGroup = 4;

    /// <summary>How many candidate lock holders one lock site prints in full; the rest are counted.</summary>
    public const int MaxHoldersPerLockSite = 4;

    /// <summary>
    /// The line's budget in characters. Full stacks can be deep (an Rx chain runs to well over a
    /// hundred frames), so the line is bounded as a whole rather than per stack: groups are appended
    /// largest first until the next one would not fit, and the rest are counted. 96&#160;000 characters
    /// sits well under Loki's default 256&#160;KB line limit, and the line is written at most once per
    /// <see cref="CaptureCooldown"/> per process.
    /// </summary>
    public const int MaxLineChars = 96_000;

    /// <summary>
    /// True when the pool finished no work item in the whole period this reading spans while work was
    /// queued at BOTH ends of it — the starvation shape, as opposed to an idle pool (nothing queued) or
    /// a busy one (completions climbing). False on the first tick, which has no period to judge.
    ///
    /// <para>🚨 <b>Queued at the START too, not only now.</b> An idle pool also completes nothing in a
    /// period, and a work item queued milliseconds before the sample makes it read "pending &gt; 0" —
    /// a healthy hand-off, not a stall. Requiring work already pending at the previous tick means the
    /// queue went a whole period without the pool finishing anything, which an idle-to-queued
    /// transition cannot produce.</para>
    /// </summary>
    /// <param name="previous">The previous tick's sample, or null on the first tick.</param>
    /// <param name="reading">The tick's reading.</param>
    /// <returns>Whether the pool made no progress with work waiting for the whole period.</returns>
    public static bool MadeNoProgress(ProcessLivenessSample? previous, ProcessLivenessReading reading) =>
        previous is { ThreadPoolPending: > 0 }
        && reading.ThreadPoolCompletedDelta == 0
        && reading.Current.ThreadPoolPending > 0;

    /// <summary>
    /// Whether this tick captures: the pool made no progress, and the last capture (if any) is at
    /// least <see cref="CaptureCooldown"/> behind on the heartbeat's monotonic clock.
    /// </summary>
    /// <param name="previous">The previous tick's sample, or null on the first tick.</param>
    /// <param name="reading">The tick's reading.</param>
    /// <param name="lastCapture">The heartbeat clock at the last capture, or null if none was taken.</param>
    /// <returns>Whether to capture now.</returns>
    public static bool ShouldCapture(
        ProcessLivenessSample? previous, ProcessLivenessReading reading, TimeSpan? lastCapture) =>
        MadeNoProgress(previous, reading) && CooledDown(reading.Current.Elapsed, lastCapture);

    /// <summary>
    /// How long a probe work item may wait in the queue before the heartbeat captures. Half of the
    /// 10&#160;s at which <c>LocalSiloHealthMonitor</c>'s stall reading is filed as an incident, so the
    /// capture is taken WHILE such a stall is still building, not after it has drained.
    /// </summary>
    public static readonly TimeSpan QueueDelayCaptureThreshold = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether this moment captures on queue delay: a probe work item has waited at least
    /// <see cref="QueueDelayCaptureThreshold"/> without starting, and the last capture (if any) is at
    /// least <see cref="CaptureCooldown"/> behind. This catches the stall <see cref="MadeNoProgress"/>
    /// cannot see — a queue the pool IS draining, but too slowly for the items behind the burst
    /// (MeshWeaver#5388: <c>poolPending=11196 poolCompleted(+9310)</c> under a 15.6&#160;s Orleans stall).
    /// </summary>
    /// <param name="probeWait">How long the outstanding probe has been queued without starting.</param>
    /// <param name="now">The heartbeat's monotonic clock.</param>
    /// <param name="lastCapture">The heartbeat clock at the last capture, or null if none was taken.</param>
    /// <returns>Whether to capture now.</returns>
    public static bool ShouldCaptureQueueDelay(TimeSpan probeWait, TimeSpan now, TimeSpan? lastCapture) =>
        probeWait >= QueueDelayCaptureThreshold && CooledDown(now, lastCapture);

    private static bool CooledDown(TimeSpan now, TimeSpan? lastCapture) =>
        lastCapture is not { } last || now - last >= CaptureCooldown;

    /// <summary>
    /// The <c>[POOLSTALL]</c> line: the tick's pool reading, then the workers' stacks grouped by their
    /// innermost <see cref="FramesPerGroup"/> frames, largest group first — the group holding most of
    /// the pool is the candidate for what held it. Each group prints its shared inner frames once and
    /// then every distinct OUTER continuation in full, so the caller that led the workers there is
    /// named: the 2026-11-07 capture cut every stack at 12 frames and so named the Rx gate the workers
    /// waited on but not who called into it.
    ///
    /// <para><b>Lock holders.</b> A group whose workers wait to enter a monitor names its LOCK SITE — the
    /// first frame outward of the <c>System.Threading.Monitor</c> enter frames — and then every captured
    /// thread (worker or, from <paramref name="otherThreads"/>, not) that is INSIDE that same method
    /// without waiting to enter it there. Those are the candidate holders: candidates, never proof. A
    /// <c>Normal</c> minidump carries no sync-block table (measured: ClrMD enumerates zero sync blocks
    /// from one, while a dump WITH heap names the owner but is hundreds of MB and suspends the process
    /// in proportion to the heap), and a thread inside the same method may hold another instance's gate.</para>
    /// </summary>
    /// <param name="reading">The stalled tick's reading.</param>
    /// <param name="stacks">The workers' stacks, or null when none could be captured.</param>
    /// <param name="failure">Why no stacks were captured, when <paramref name="stacks"/> is null.</param>
    /// <param name="otherThreads">The process's other managed threads' stacks, searched for lock holders;
    /// null when they were not read, which the line then says instead of blaming the holder's location.</param>
    /// <param name="census">What the queue held at the capture, printed as the line's last section; null
    /// when no census was taken.</param>
    /// <returns>The line.</returns>
    public static string Describe(
        ProcessLivenessReading reading, IReadOnlyList<string>? stacks, string? failure,
        IReadOnlyList<string>? otherThreads = null, ThreadPoolQueueCensus? census = null)
    {
        var current = reading.Current;
        var line = new StringBuilder(4096)
            .Append(CultureInfo.InvariantCulture, $"[POOLSTALL] tick={current.TickSeq}: the ThreadPool completed no work item in the last ")
            .Append(CultureInfo.InvariantCulture, $"{Seconds(reading.Gap ?? reading.Period)} with {current.ThreadPoolPending} queued over ")
            .Append(CultureInfo.InvariantCulture, $"{current.ThreadPoolThreads} thread(s)");
        return Render(line, stacks, failure, otherThreads) + census?.Render();
    }

    /// <summary>
    /// The <c>[POOLSTALL]</c> line for a QUEUE-DELAY capture (<see cref="ShouldCaptureQueueDelay"/>): the
    /// probe's wait and the pool's state at the moment of capture, then the same stack groups as
    /// <see cref="Describe"/>. The workers' stacks here name what the pool was busy with while the queue
    /// backed up — the items it was draining too slowly, or the frame some of its workers were parked in.
    /// </summary>
    /// <param name="current">A sample taken at the moment of capture.</param>
    /// <param name="probeWait">How long the probe work item had waited without starting.</param>
    /// <param name="stacks">The workers' stacks, or null when none could be captured.</param>
    /// <param name="failure">Why no stacks were captured, when <paramref name="stacks"/> is null.</param>
    /// <param name="otherThreads">The process's other managed threads' stacks, or null when not read.</param>
    /// <param name="census">What the queue held at the capture — the backlog whose delay this line reports —
    /// printed as the line's last section; null when no census was taken.</param>
    /// <returns>The line.</returns>
    public static string DescribeQueueDelay(
        ProcessLivenessSample current, TimeSpan probeWait, IReadOnlyList<string>? stacks, string? failure,
        IReadOnlyList<string>? otherThreads = null, ThreadPoolQueueCensus? census = null)
    {
        var line = new StringBuilder(4096)
            .Append(CultureInfo.InvariantCulture, $"[POOLSTALL] tick={current.TickSeq}: a probe work item queued {Seconds(probeWait)} ago ")
            .Append("had not started (the queue delay Orleans' LocalSiloHealthMonitor reports as a stall), with ")
            .Append(CultureInfo.InvariantCulture, $"{current.ThreadPoolPending} queued over {current.ThreadPoolThreads} thread(s) ")
            .Append(CultureInfo.InvariantCulture, $"and {current.ThreadPoolCompleted} completed since start");
        return Render(line, stacks, failure, otherThreads) + census?.Render();
    }

    private static string Render(
        StringBuilder line, IReadOnlyList<string>? stacks, string? failure, IReadOnlyList<string>? otherThreads)
    {
        if (stacks is null && failure is not null && failure.StartsWith(RefusalPrefix, StringComparison.Ordinal))
            return line
                .Append(" — no stack dump was taken by policy (")
                .Append(failure, RefusalPrefix.Length, failure.Length - RefusalPrefix.Length)
                .Append("), so this line cannot name the frame that held the pool.").ToString();
        if (stacks is null)
            return line
                .Append(" — the workers' stacks could NOT be read (")
                .Append(failure ?? "no stack reader is registered in this host")
                .Append("), so this line cannot name the frame that held the pool.").ToString();
        if (stacks.Count == 0)
            return line.Append(
                " — the capture found NO ThreadPool worker thread in the dump, so this line cannot name the frame "
                + "that held the pool.").ToString();

        var workers = stacks.Select(stack => Frames(stack).ToArray()).ToArray();
        var everyThread = workers.Concat((otherThreads ?? []).Select(stack => Frames(stack).ToArray())).ToArray();
        var groups = workers
            .GroupBy(frames => string.Join(Environment.NewLine, frames.Take(FramesPerGroup)), StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .ToArray();

        var idle = workers.Count(IsIdleWorker);
        line.Append(CultureInfo.InvariantCulture, $". {stacks.Count} worker stack(s) in {groups.Length} distinct shape(s), ")
            .Append(CultureInfo.InvariantCulture, $"{idle} of them IDLE (parked in the pool's own semaphore, waiting to be handed work — ")
            .Append(idle == 0
                ? "every worker was busy), "
                : string.Create(CultureInfo.InvariantCulture,
                    $"so only {stacks.Count - idle} worker(s) were running while the queue waited; an idle shape is NOT what held the pool), "))
            .Append(CultureInfo.InvariantCulture, $"largest first (grouped by the innermost {FramesPerGroup} frames, each distinct caller in full; ")
            .Append(otherThreads is null
                ? "the other threads were NOT read, so only pool workers are searched for lock holders):"
                : string.Create(CultureInfo.InvariantCulture, $"{otherThreads.Count} other thread(s) searched for lock holders):"));

        var printed = 0;
        foreach (var group in groups.Take(MaxGroups))
        {
            var rendered = RenderGroup(group.ToArray(), everyThread, otherThreadsRead: otherThreads is not null);
            if (line.Length + rendered.Length > MaxLineChars)
                break;
            line.Append(rendered);
            printed++;
        }

        if (groups.Length > printed)
            line.Append(Environment.NewLine)
                .Append(CultureInfo.InvariantCulture, $"  … {groups.Length - printed} more shape(s) holding ")
                .Append(CultureInfo.InvariantCulture, $"{groups.Skip(printed).Sum(group => group.Count())} worker(s)")
                .Append(printed < Math.Min(groups.Length, MaxGroups)
                    ? string.Create(CultureInfo.InvariantCulture, $" — not printed: the line's {MaxLineChars}-character budget is spent.")
                    : ".");
        return line.ToString();
    }

    /// <summary>One group: its shared inner frames, each distinct outer caller, and its lock site's candidate holders.</summary>
    private static string RenderGroup(IReadOnlyList<string[]> members, IReadOnlyList<string[]> everyThread, bool otherThreadsRead)
    {
        var text = new StringBuilder();
        text.Append(Environment.NewLine).Append(CultureInfo.InvariantCulture, $"  ×{members.Count}:");
        foreach (var frame in members[0].Take(FramesPerGroup))
            text.Append(Environment.NewLine).Append("     at ").Append(frame);

        var callers = members
            .GroupBy(frames => string.Join(Environment.NewLine, frames.Skip(FramesPerGroup)), StringComparer.Ordinal)
            .Where(caller => caller.Key.Length > 0)
            .OrderByDescending(caller => caller.Count())
            .ThenBy(caller => caller.Key, StringComparer.Ordinal)
            .ToArray();
        foreach (var caller in callers.Take(MaxCallersPerGroup))
        {
            text.Append(Environment.NewLine).Append(CultureInfo.InvariantCulture, $"     -> ×{caller.Count()} called from:");
            foreach (var frame in caller.First().Skip(FramesPerGroup))
                text.Append(Environment.NewLine).Append("        at ").Append(frame);
        }
        if (callers.Length > MaxCallersPerGroup)
            text.Append(Environment.NewLine).Append(CultureInfo.InvariantCulture,
                $"     -> … {callers.Length - MaxCallersPerGroup} more caller(s) of {callers.Skip(MaxCallersPerGroup).Sum(c => c.Count())} worker(s).");

        if (LockSite(members[0]) is not { } site)
            return text.ToString();
        var holders = everyThread
            .Where(frames => IsInsideWithoutWaiting(frames, site))
            .GroupBy(frames => string.Join(Environment.NewLine, frames), StringComparer.Ordinal)
            .OrderByDescending(holder => holder.Count())
            .ThenBy(holder => holder.Key, StringComparer.Ordinal)
            .ToArray();
        text.Append(Environment.NewLine).Append("     LOCK waiting to enter a monitor at ").Append(site).Append(": ")
            .Append(holders.Length == 0
                ? otherThreadsRead
                    ? "NO captured thread is inside that method without waiting there — every managed thread was read, "
                      + "so the holder is in native code or left the method still holding the lock; a Normal dump records no monitor owner."
                    : "NO pool worker is inside that method without waiting there — and the other threads were NOT read, "
                      + "so a holder on a non-pool thread (a timer, a scheduler) cannot be named by this capture."
                : holders.Sum(h => h.Count()).ToString(CultureInfo.InvariantCulture)
                  + " thread(s) are inside it without waiting there — the candidate holder(s) "
                  + "(a Normal dump records no monitor owner, so a candidate may hold another instance's gate):");
        foreach (var holder in holders.Take(MaxHoldersPerLockSite))
        {
            text.Append(Environment.NewLine).Append(CultureInfo.InvariantCulture, $"     LOCK ×{holder.Count()} candidate holder:");
            foreach (var frame in holder.First())
                text.Append(Environment.NewLine).Append("        at ").Append(frame);
        }
        if (holders.Length > MaxHoldersPerLockSite)
            text.Append(Environment.NewLine).Append(CultureInfo.InvariantCulture,
                $"     LOCK … {holders.Length - MaxHoldersPerLockSite} more candidate holder shape(s).");
        return text.ToString();
    }

    /// <summary>
    /// The method a waiter is trying to enter a monitor in: the first frame outward of its innermost
    /// <c>System.Threading.Monitor</c> enter frames that is not itself a <c>Monitor</c> frame. Null when
    /// the stack does not wait on a monitor within its innermost <see cref="FramesPerGroup"/> frames.
    /// </summary>
    /// <param name="frames">The stack, innermost first.</param>
    /// <returns>The lock site, or null.</returns>
    internal static string? LockSite(IReadOnlyList<string> frames)
    {
        var enter = -1;
        for (var i = 0; i < Math.Min(frames.Count, FramesPerGroup); i++)
            if (IsMonitorFrame(frames[i]) && frames[i].Contains("Enter", StringComparison.Ordinal))
                enter = i;
        if (enter < 0)
            return null;
        for (var i = enter + 1; i < frames.Count; i++)
            if (!IsMonitorFrame(frames[i]))
                return frames[i];
        return null;
    }

    /// <summary>Whether a thread is inside <paramref name="site"/> and NOT waiting to enter a monitor there.</summary>
    private static bool IsInsideWithoutWaiting(IReadOnlyList<string> frames, string site)
    {
        for (var i = 0; i < frames.Count; i++)
            if (string.Equals(frames[i], site, StringComparison.Ordinal))
                return i == 0 || !IsMonitorFrame(frames[i - 1]);
        return false;
    }

    /// <summary>
    /// Whether a worker is IDLE: its innermost frames are the pool's own wait for work
    /// (<c>LowLevelLifoSemaphore</c>) directly under the pool's own worker loop, with no work item between.
    ///
    /// <para>🚨 <b>Why the line counts these by name.</b> The 2026-11-11 14:40:57Z capture on memex-cloud
    /// (MeshWeaver#5388) printed its largest shape, <c>×20</c> of 44 workers, as exactly this stack — and
    /// it was read as twenty workers busy in a hub handler, because the group header and the frames that
    /// followed it were read apart. Twenty idle workers beside 69,012 queued items is the opposite
    /// finding: the pool was not short of threads, it was running fewer of them than it had.</para>
    /// </summary>
    /// <param name="frames">The worker's frames, innermost first.</param>
    /// <returns>Whether the worker was parked waiting for work.</returns>
    internal static bool IsIdleWorker(IReadOnlyList<string> frames)
    {
        // The pool's wait into native code sits on top as runtime transition frames (InlinedCallFrame):
        // the capture prints those by frame name, never by the P/Invoke ClrMD may attach to them.
        var i = 0;
        while (i < frames.Count && IsRuntimeFrame(frames[i]))
            i++;
        var semaphore = i;
        // .NET 10/11 parks a worker as LowLevelThreadBlocker.Wait → LowLevelLifoSemaphore.Block →
        // WaitAsWaiter/WaitSlow; earlier runtimes as LowLevelLifoSemaphore.WaitNative/WaitForSignal. Both
        // are the pool's own wait (2026-11-24: every memex capture printed "0 of them IDLE" while 17-51 of
        // 28-60 workers stood in the blocker, because only the semaphore name was recognised).
        while (i < frames.Count && IsPoolWaitFrame(frames[i]))
            i++;
        return i > semaphore
            && i < frames.Count
            && frames[i].StartsWith("System.Threading.PortableThreadPool+WorkerThread.", StringComparison.Ordinal);
    }

    private static bool IsPoolWaitFrame(string frame) =>
        frame.StartsWith("System.Threading.LowLevelLifoSemaphore", StringComparison.Ordinal)
        || frame.StartsWith("System.Threading.LowLevelThreadBlocker", StringComparison.Ordinal);

    /// <summary>
    /// The queue depth at which the heartbeat logs a <c>[POOLQUEUE]</c> census line without waiting for a
    /// probe item to be delayed 5 s: a <c>[POOLSTALL]</c> capture is rate-limited to one per
    /// <see cref="CaptureCooldown"/>, so a pod whose pool backed up many times an hour named its queue once.
    /// </summary>
    public const int QueueCensusPendingThreshold = 2_000;

    /// <summary>The least time between two <c>[POOLQUEUE]</c> census lines in one process.</summary>
    public static readonly TimeSpan QueueCensusCooldown = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Whether this tick logs a queue census: the queue holds at least
    /// <see cref="QueueCensusPendingThreshold"/> items and the last census (if any) is at least
    /// <see cref="QueueCensusCooldown"/> behind. No stack dump is involved — the census reads the queue only.
    /// </summary>
    /// <param name="pending">Work items queued, from the tick's sample.</param>
    /// <param name="now">The heartbeat's monotonic clock.</param>
    /// <param name="lastCensus">The heartbeat clock at the last census, or null if none was logged.</param>
    /// <returns>Whether to log a census now.</returns>
    public static bool ShouldLogQueueCensus(long pending, TimeSpan now, TimeSpan? lastCensus) =>
        pending >= QueueCensusPendingThreshold
        && (lastCensus is not { } last || now - last >= QueueCensusCooldown);

    /// <summary>
    /// Whether a captured frame is a RUNTIME frame — a transition into native code such as
    /// <c>InlinedCallFrame</c> — rather than a managed method. The capture prints a managed method by its
    /// signature, which always carries a parameter list, and a runtime frame by its frame name alone (see
    /// <c>BlockedThreadStacks.RenderFrame</c>), so a frame without a parameter list is a runtime frame. A
    /// thread whose innermost frame is one has left managed code: it is IN its native call.
    /// </summary>
    /// <param name="frame">One captured frame, with or without its leading <c>at </c>.</param>
    /// <returns>Whether it is a runtime frame.</returns>
    public static bool IsRuntimeFrame(string frame) =>
        !frame.Contains('(', StringComparison.Ordinal);

    private static bool IsMonitorFrame(string frame) =>
        frame.StartsWith("System.Threading.Monitor.", StringComparison.Ordinal);

    private static IEnumerable<string> Frames(string stack) =>
        stack.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(frame => frame.StartsWith("at ", StringComparison.Ordinal) ? frame[3..] : frame)
            .Where(frame => frame.Length > 0);

    private static string Seconds(TimeSpan value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value.TotalSeconds:0.00}s");
}
