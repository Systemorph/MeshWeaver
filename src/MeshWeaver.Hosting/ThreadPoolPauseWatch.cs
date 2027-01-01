using System.Globalization;
using System.Text;

namespace MeshWeaver.Hosting;

/// <summary>
/// Says WHY the ThreadPool started work late, in one <c>[POOLPAUSE]</c> line per pause of at least
/// <see cref="Threshold"/> (MeshWeaver#5388).
///
/// <para><b>Why it exists.</b> Orleans' <c>LocalSiloHealthMonitor</c> logs every start that is more than
/// a second late as ".NET Thread Pool execution stalled for N s" and names three possible causes at once:
/// blocked threads, a long garbage collection, a stopped machine. The <c>[POOLSTALL]</c> capture answers
/// that only from <see cref="ThreadPoolStall.QueueDelayCaptureThreshold"/> (5 s) on, so a pause of one to
/// five seconds was logged with no cause at all.</para>
///
/// <para><b>How the causes are told apart.</b> Between queueing a probe item and seeing it start, the
/// watch compares three things: the GC pause time the runtime added, how late the heartbeat's OWN
/// thread woke (it is not a pool thread, so a busy or blocked pool cannot delay it), and how many work
/// items the pool finished. A cause is named only when it covers at least half of the pause; the
/// numbers are always printed, so the reader can check the sentence.</para>
///
/// <para>Owned by the heartbeat's dedicated thread, the only caller of <see cref="Observe"/>.</para>
/// </summary>
/// <param name="slice">How long the heartbeat thread asks to sleep between two observations.</param>
/// <param name="takeCensus">Reads what the queue holds.</param>
/// <param name="use">What the process did meanwhile, printed at the end of the line.</param>
/// <param name="readHolders">Reads what holds the pool's threads, at the same moment as the census.</param>
internal sealed class ThreadPoolPauseWatch(
    TimeSpan slice, Func<ThreadPoolQueueCensus> takeCensus, PauseUse? use = null, Func<string>? readHolders = null)
{
    /// <summary>The shortest pause reported: the same second above which Orleans logs its own line.</summary>
    public static readonly TimeSpan Threshold = TimeSpan.FromSeconds(1);

    private ProcessLivenessSample? baseline;
    private ProcessLivenessSample? lastWaiting;
    private TimeSpan lastObserved;
    private TimeSpan longestStop;
    private ThreadPoolQueueCensus? census;
    private string? holders;
    private TimeSpan? lastCensus;

    /// <summary>Takes one observation and answers the line for a pause that has just ended, or null.</summary>
    /// <param name="sample">The process's counters now.</param>
    /// <param name="waiting">How long the outstanding probe has waited (<see cref="ThreadPoolQueueProbe.Poll"/>).</param>
    /// <param name="finished">The finished probe's wait (<see cref="ThreadPoolQueueProbe.FinishedWait"/>), or null.</param>
    /// <returns>The line, or null.</returns>
    public string? Observe(ProcessLivenessSample sample, TimeSpan waiting, TimeSpan? finished)
    {
        if (baseline is not { } from)
        {
            baseline = sample;
            lastObserved = sample.Elapsed;
            use?.Restart(sample.Elapsed);
            return null;
        }

        var stop = sample.Elapsed - lastObserved - slice;
        lastObserved = sample.Elapsed;
        if (stop > longestStop)
            longestStop = stop;

        if (finished is not { } waited)
        {
            lastWaiting = sample;
            // Read while the queue is still backed up; once the item has started, what delayed it is gone.
            if (waiting >= Threshold && census is null
                && (lastCensus is not { } last || sample.Elapsed - last >= ThreadPoolStall.QueueCensusCooldown))
            {
                lastCensus = sample.Elapsed;
                // Before the census, which walks the whole queue: a pause is short.
                holders = readHolders?.Invoke();
                census = takeCensus();
            }
            return null;
        }

        // A process that stops while no probe is queued delays no probe, yet Orleans' timer is late all the same.
        var line = waited >= Threshold || longestStop >= Threshold
            ? Describe(from, lastWaiting ?? sample, sample, waited, longestStop, use?.Render(sample.Elapsed) + holders, census)
            : null;
        use?.Restart(sample.Elapsed);
        baseline = sample;
        lastWaiting = null;
        longestStop = TimeSpan.Zero;
        census = null;
        holders = null;
        return line;
    }

    /// <param name="from">The counters when the probe was queued.</param>
    /// <param name="during">The last counters read while it still waited. What the pool finished is counted
    /// up to here only: the moment a block ends, everything behind it finishes at once.</param>
    /// <param name="to">The counters once it had started.</param>
    /// <param name="waited">How long the probe waited.</param>
    /// <param name="stopped">The heartbeat thread's longest late wake-up in that time.</param>
    /// <param name="use">The rendered <see cref="PauseUse"/> and <see cref="PoolThreadHolders"/>, as far as they were read.</param>
    /// <param name="census">What the queue held, or null when it was not read.</param>
    private static string Describe(
        ProcessLivenessSample from, ProcessLivenessSample during, ProcessLivenessSample to, TimeSpan waited, TimeSpan stopped,
        string? use, ThreadPoolQueueCensus? census)
    {
        var pause = waited > stopped ? waited : stopped;
        var gcPause = to.TotalGcPause - from.TotalGcPause;
        var completed = during.ThreadPoolCompleted - from.ThreadPoolCompleted;
        var line = new StringBuilder(512)
            .Append(CultureInfo.InvariantCulture, $"[POOLPAUSE] {Seconds(pause)}: ")
            .Append(Cause(pause, gcPause, stopped, poolWasHeld: completed < during.ThreadPoolThreads))
            .Append(CultureInfo.InvariantCulture, $" probeWait={Seconds(waited)} heartbeatThreadStopped={Seconds(stopped)}")
            .Append(CultureInfo.InvariantCulture, $" gcPause=+{Seconds(gcPause)} gen0=+{to.Gen0 - from.Gen0}")
            .Append(CultureInfo.InvariantCulture, $" gen1=+{to.Gen1 - from.Gen1} gen2=+{to.Gen2 - from.Gen2}")
            .Append(CultureInfo.InvariantCulture, $" poolCompleted=+{completed} poolPending={from.ThreadPoolPending}->{during.ThreadPoolPending}")
            .Append(CultureInfo.InvariantCulture, $" poolThreads={from.ThreadPoolThreads}->{during.ThreadPoolThreads}");
        return line.Append(use) + census?.Render();
    }

    private static string Cause(TimeSpan pause, TimeSpan gcPause, TimeSpan stopped, bool poolWasHeld) =>
        gcPause >= pause / 2
            ? "garbage collection stopped the process."
            : stopped >= pause / 2
                ? "the whole process was stopped, and garbage collection does not account for it "
                  + "(a process dump, CPU throttling or a stopped machine)."
                : poolWasHeld
                    ? "the process was running, but the ThreadPool finished fewer items than it has threads: its threads were blocked or in long work."
                    : "the process was running and the ThreadPool was finishing work: its queue was longer than it could start in time.";

    private static string Seconds(TimeSpan value) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, value.TotalSeconds):0.00}s");
}
