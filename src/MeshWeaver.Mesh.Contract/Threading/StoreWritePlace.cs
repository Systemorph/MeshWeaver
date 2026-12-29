using System.Collections.Immutable;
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

    /// <summary>One stay of the write in one lane.</summary>
    internal sealed class Entry(StoreWritePlace place, SerialWriteLane lane)
    {
        private int _running;

        public SerialWriteLane Lane => lane;

        public bool IsRunning => Volatile.Read(ref _running) != 0;

        /// <summary>The write has its slot and runs on the store.</summary>
        public void Start()
        {
            Volatile.Write(ref _running, 1);
            Interlocked.Increment(ref place._transitions);
        }

        /// <summary>The write's turn is over.</summary>
        public void Leave()
        {
            ImmutableInterlocked.Update(ref place._entries, entries => entries.Remove(this));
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
