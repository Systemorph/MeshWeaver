using System.Collections.Immutable;
using System.Diagnostics;
using System.Reactive.Linq;

namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// Where ONE admitted store write stands: queued in a <see cref="SerialWriteLane"/>, running on it, or in
/// no lane at all. A delete that waits for the write reads it to tell a write that is waiting its turn
/// from one that is stuck (MeshWeaver#10447).
///
/// <para><b>Why per write.</b> Lane readings alone cannot say WHOSE write moved. A write stuck outside
/// every lane would look alive as long as any unrelated lane kept serving others.</para>
///
/// <para><b>How it is carried.</b> As <see cref="StoreWriteTurn"/> is: ambient while the write is
/// subscribed. Where the context does not reach, the write reads as "in no lane", which earns no patience:
/// the delete then gives up after one stage budget, as it did before.</para>
/// </summary>
public sealed class StoreWritePlace
{
    private static readonly AsyncLocal<StoreWritePlace?> Ambient = new();

    private ImmutableList<Entry> _entries = ImmutableList<Entry>.Empty;
    private long _transitions;
    private int _over;
    // What the lane entries that are over spent, by phase. Written once per entry, when it leaves.
    private readonly object _spentGate = new();
    private StoreWriteWaits _spent;

    /// <summary>
    /// Subscribes <paramref name="write"/> with this place as the ambient one, until the write is over. Cold.
    /// </summary>
    /// <typeparam name="T">The write's result.</typeparam>
    /// <param name="write">The cold store write.</param>
    /// <returns>The same write.</returns>
    public IObservable<T> Track<T>(IObservable<T> write)
        => Observable.Create<T>(observer =>
        {
            var previous = Ambient.Value;
            Ambient.Value = this;
            try
            {
                return write.Finally(() => Volatile.Write(ref _over, 1)).Subscribe(observer);
            }
            finally
            {
                Ambient.Value = previous;
            }
        });

    /// <summary>Records that the write being subscribed here is queued in <paramref name="lane"/>.</summary>
    /// <param name="lane">The lane it entered.</param>
    /// <returns>The entry, or <c>null</c> when no tracked write is being subscribed.</returns>
    internal static Entry? Enter(SerialWriteLane lane)
    {
        if (Ambient.Value is not { } place || Volatile.Read(ref place._over) != 0)
            return null;
        var entry = new Entry(place, lane);
        ImmutableInterlocked.Update(ref place._entries, entries => entries.Add(entry));
        Interlocked.Increment(ref place._transitions);
        return entry;
    }

    /// <summary>Where the write stands right now.</summary>
    internal Reading Read()
        => new(Interlocked.Read(ref _transitions),
            Volatile.Read(ref _entries)
                .Select(entry => new Position(entry, entry.IsRunning, entry.Lane.QueueMark))
                .ToImmutableArray());

    /// <summary>
    /// How long the write has spent in each place so far, over every lane it entered (MeshWeaver#9572).
    /// Time in no lane is not in it: the caller has the write's total and the rest is "elsewhere".
    /// </summary>
    /// <returns>The time per place, the still open lane entries included.</returns>
    public StoreWriteWaits Waits()
    {
        // Under the gate, so an entry that leaves meanwhile is counted once: open or closed, never both.
        lock (_spentGate)
            return Volatile.Read(ref _entries).Aggregate(_spent, (sum, entry) => sum + entry.Spent());
    }

    /// <summary>One stay of the write in one lane.</summary>
    internal sealed class Entry(StoreWritePlace place, SerialWriteLane lane)
    {
        private int _running;
        // The stopwatch reading at which each phase began; 0 while it has not. Every phase is entered at
        // most once, in this order, so a phase lasts until the next one that began.
        private readonly long _queuedAt = Stopwatch.GetTimestamp();
        private long _slotWaitAt;
        private long _startedAt;
        private long _returnedAt;

        /// <summary>The write's turn has come; it now waits for a slot of the write budget.</summary>
        public void AwaitSlot() => Interlocked.CompareExchange(ref _slotWaitAt, Stopwatch.GetTimestamp(), 0);

        /// <summary>The store has answered (or failed); what follows is the caller's own work on that answer.</summary>
        public void Returned()
        {
            if (IsRunning)
                Interlocked.CompareExchange(ref _returnedAt, Stopwatch.GetTimestamp(), 0);
        }

        /// <summary>What this stay has spent per phase until now.</summary>
        public StoreWriteWaits Spent()
        {
            // Read last phase first: one that begins between two reads is then missing as a whole,
            // never present without the phase before it.
            var returned = Interlocked.Read(ref _returnedAt);
            var started = Interlocked.Read(ref _startedAt);
            var slotWait = Interlocked.Read(ref _slotWaitAt);
            var now = Stopwatch.GetTimestamp();
            return new StoreWriteWaits(
                Between(_queuedAt, slotWait, started, returned, now),
                Between(slotWait, started, returned, now),
                Between(started, returned, now),
                Between(returned, now));

            static TimeSpan Between(long from, params ReadOnlySpan<long> ends)
            {
                if (from == 0)
                    return TimeSpan.Zero;
                foreach (var end in ends)
                    if (end != 0)
                        return Stopwatch.GetElapsedTime(from, end);
                return TimeSpan.Zero;
            }
        }

        public SerialWriteLane Lane => lane;

        public bool IsRunning => Volatile.Read(ref _running) != 0;

        /// <summary>The write has its slot and runs on the store.</summary>
        public void Start()
        {
            Interlocked.CompareExchange(ref _startedAt, Stopwatch.GetTimestamp(), 0);
            Volatile.Write(ref _running, 1);
            Interlocked.Increment(ref place._transitions);
        }

        /// <summary>The write's turn is over.</summary>
        public void Leave()
        {
            lock (place._spentGate)
            {
                if (ImmutableInterlocked.Update(ref place._entries, entries => entries.Remove(this)))
                    place._spent += Spent();
            }
            Interlocked.Increment(ref place._transitions);
        }
    }

    /// <summary>One lane entry at one sample.</summary>
    internal readonly record struct Position(
        Entry Entry, bool Running, (long Admitted, long Finished, long BudgetAdmissions) Mark);

    /// <summary>The write at one sample.</summary>
    internal readonly record struct Reading(long Transitions, ImmutableArray<Position> Positions)
    {
        /// <summary>
        /// Whether the write came closer to its end since <paramref name="previous"/>: it entered, started
        /// in or left a lane, or it is only queued and every lane it is queued in served somebody. A write
        /// that is RUNNING, or in no lane, and did neither has not moved.
        /// </summary>
        public bool AdvancedSince(Reading previous)
            => Transitions != previous.Transitions
               || (Positions.Length > 0 && Positions.All(now => MovedInQueue(now, previous)));

        /// <summary>The write in words, for the message of a delete that gave up on it.</summary>
        public string Describe(Reading previous)
            => Positions.Length == 0
                ? "has not reached a write lane, or is stuck behind it"
                : string.Join("; ", Positions.Select(now => now.Running
                    ? $"running in write lane '{now.Entry.Lane.Name}'"
                    : MovedInQueue(now, previous)
                        ? $"queued in write lane '{now.Entry.Lane.Name}', which is moving"
                        : $"queued in write lane '{now.Entry.Lane.Name}', which is stuck"));

        private static bool MovedInQueue(Position now, Reading previous)
            => !now.Running
               && previous.Positions.Any(was => ReferenceEquals(was.Entry, now.Entry) && was.Mark != now.Mark);
    }
}

/// <summary>
/// Where one store write spent its time (MeshWeaver#9572): a slow save names the wait it sat in, so a
/// store that is slow, a queue in front of it and work done on its answer are not mistaken for each other.
/// </summary>
/// <param name="Lane">Behind other writes of the same subtree, in its <see cref="SerialWriteLane"/>.</param>
/// <param name="Slot">At its turn, waiting for a slot of the process-wide write budget.</param>
/// <param name="Store">With its slot, in the store: whatever the backend's write does, telling the
/// in-process change subscribers included.</param>
/// <param name="After">After the store answered: the caller's own work on that answer, which runs while the
/// write still holds its lane.</param>
public readonly record struct StoreWriteWaits(TimeSpan Lane, TimeSpan Slot, TimeSpan Store, TimeSpan After)
{
    /// <summary>All the time accounted for.</summary>
    public TimeSpan Total => Lane + Slot + Store + After;

    /// <summary>Adds the time of two stays.</summary>
    /// <param name="a">One stay.</param>
    /// <param name="b">The other.</param>
    /// <returns>The sum per place.</returns>
    public static StoreWriteWaits operator +(StoreWriteWaits a, StoreWriteWaits b)
        => new(a.Lane + b.Lane, a.Slot + b.Slot, a.Store + b.Store, a.After + b.After);
}
