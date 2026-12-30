using System.Diagnostics;
using System.Globalization;

namespace MeshWeaver.Hosting;

/// <summary>
/// Counts what re-deciding the open per-user reads costs (MeshWeaver#5388): how often a permission input
/// announced a snapshot, how many of those held the data it already held, how many re-checks that queued
/// on the ThreadPool, and how long the re-checks kept a pool thread.
///
/// <para>Measurement only. It never decides, delays, drops or reorders a re-check. Counting a signal
/// allocates nothing; a re-check that runs costs one small object, its stopwatch
/// (<see cref="Measured{T}"/>).</para>
///
/// <para>The totals count from process start, so two lines subtract. They name no path and no user.
/// Printed beside each <c>[POOLPAUSE]</c> line, where the question is asked.</para>
/// </summary>
internal sealed class ReadRecheckCounters
{
    // Which thread is announcing a repeat. An announcement is delivered synchronously, so a re-check
    // queued on this thread meanwhile was queued by it.
    private readonly ThreadLocal<bool> announcingRepeat = new();
    private long snapshots;
    private long repeatedSnapshots;
    private long droppedRepeats;
    private long queuedOnOpen;
    private long queuedBySnapshot;
    private long queuedByRepeat;
    private long queuedByCommit;
    private long ran;
    private long answeredLater;
    private long busyTicks;
    private long longestTicks;

    /// <summary>Announced snapshots of permission inputs.</summary>
    public long Snapshots => Interlocked.Read(ref snapshots);

    /// <summary>The announced snapshots that held the data of the one before.</summary>
    public long RepeatedSnapshots => Interlocked.Read(ref repeatedSnapshots);

    /// <summary>Re-checks queued by an announced snapshot.</summary>
    public long QueuedBySnapshot => Interlocked.Read(ref queuedBySnapshot);

    /// <summary>Frames that wrote again what a permission input already held, dropped before anyone re-decided
    /// (MeshWeaver#10462). The proof that the drop is at work while <see cref="RepeatedSnapshots"/> stays low.</summary>
    public long DroppedRepeats => Interlocked.Read(ref droppedRepeats);

    /// <summary>Counts one dropped frame.</summary>
    public void RepeatDropped() => Interlocked.Increment(ref droppedRepeats);

    /// <summary>The part of <see cref="QueuedBySnapshot"/> a repeated snapshot queued.</summary>
    public long QueuedByRepeat => Interlocked.Read(ref queuedByRepeat);

    /// <summary>Re-checks that started; a queued one that a newer signal replaced never does.</summary>
    public long Ran => Interlocked.Read(ref ran);

    /// <summary>The time the re-checks held their thread, delivery of the answer not included.</summary>
    public TimeSpan Busy => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref busyTicks));

    /// <summary>Counts one snapshot around its announcement, so what the announcement queues is attributed to it.</summary>
    /// <param name="repeated">Whether it held the data of the one before.</param>
    /// <param name="announce">The announcement, called exactly once.</param>
    public void Snapshot(bool repeated, Action announce)
    {
        Interlocked.Increment(ref snapshots);
        if (!repeated)
        {
            announce();
            return;
        }

        Interlocked.Increment(ref repeatedSnapshots);
        announcingRepeat.Value = true;
        try
        {
            announce();
        }
        finally
        {
            announcingRepeat.Value = false;
        }
    }

    /// <summary>Counts the re-check every opened read starts with.</summary>
    public void QueuedOnOpen() => Interlocked.Increment(ref queuedOnOpen);

    /// <summary>Counts a re-check an announced snapshot queued.</summary>
    public void OnSnapshotSignal()
    {
        Interlocked.Increment(ref queuedBySnapshot);
        if (announcingRepeat.Value)
            Interlocked.Increment(ref queuedByRepeat);
    }

    /// <summary>Counts a re-check an access commit, or a gap in the commit feed, queued.</summary>
    public void OnCommitSignal() => Interlocked.Increment(ref queuedByCommit);

    /// <summary>The totals as one line, or empty before the first re-check was queued.</summary>
    /// <returns>The line, led by a line break.</returns>
    public string Render()
    {
        var opened = Interlocked.Read(ref queuedOnOpen);
        return opened == 0
            ? ""
            : Environment.NewLine + string.Create(CultureInfo.InvariantCulture,
                $"  [READRECHECK] since start: snapshots={Snapshots} repeated={RepeatedSnapshots} dropped={DroppedRepeats} "
                + $"queued: open={opened} bySnapshot={QueuedBySnapshot} (byRepeat={QueuedByRepeat}) byCommit={Interlocked.Read(ref queuedByCommit)} "
                + $"ran={Ran} answeredLater={Interlocked.Read(ref answeredLater)} busy={Busy.TotalMilliseconds:0}ms "
                + $"longest={Stopwatch.GetElapsedTime(0, Interlocked.Read(ref longestTicks)).TotalMilliseconds:0.0}ms");
    }

    private void Finished(long ticks, bool answered)
    {
        Interlocked.Add(ref busyTicks, ticks);
        if (!answered)
            Interlocked.Increment(ref answeredLater);
        var seen = Interlocked.Read(ref longestTicks);
        while (ticks > seen)
        {
            var current = Interlocked.CompareExchange(ref longestTicks, ticks, seen);
            if (current == seen)
                break;
            seen = current;
        }
    }

    /// <summary>
    /// One re-check with its stopwatch; subscribed once. The clock runs from the subscription to the first
    /// answer, or to the end of the subscribe call when the answer comes later. So it reads the thread time
    /// of the check, neither the wait for a late answer nor what the reader does with the answer.
    /// </summary>
    internal sealed class Measured<T>(ReadRecheckCounters counters, IObservable<T> check) : IObservable<T>, IObserver<T>
    {
        private IObserver<T>? reader;
        private long started;
        private int stopped;

        public IDisposable Subscribe(IObserver<T> observer)
        {
            reader = observer;
            Interlocked.Increment(ref counters.ran);
            started = Stopwatch.GetTimestamp();
            var subscription = check.SubscribeSafe(this);
            Stop(answered: false);
            return subscription;
        }

        public void OnNext(T value)
        {
            Stop(answered: true);
            reader?.OnNext(value);
        }

        public void OnError(Exception error)
        {
            Stop(answered: true);
            reader?.OnError(error);
        }

        public void OnCompleted()
        {
            Stop(answered: true);
            reader?.OnCompleted();
        }

        private void Stop(bool answered)
        {
            if (Interlocked.Exchange(ref stopped, 1) == 0)
                counters.Finished(Stopwatch.GetTimestamp() - started, answered);
        }
    }
}

/// <summary>Puts <see cref="ReadRecheckCounters"/> on a re-check.</summary>
internal static class ReadRecheckMeasurement
{
    /// <summary>The same check, with its thread time counted. Subscribe it once.</summary>
    /// <param name="check">The check.</param>
    /// <param name="counters">Where it is counted.</param>
    /// <returns>The measured check: the same answers, in the same order, on the same threads.</returns>
    public static IObservable<T> MeasuredBy<T>(this IObservable<T> check, ReadRecheckCounters counters) =>
        new ReadRecheckCounters.Measured<T>(counters, check);
}
