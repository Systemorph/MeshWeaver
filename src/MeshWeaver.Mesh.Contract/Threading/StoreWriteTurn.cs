using System.Reactive.Linq;

namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// Whether ONE operation's store write has STARTED — the fact a create's verdict deadline needs to
/// tell "nothing was written" from "the outcome is unknown" (MeshWeaver#7464).
///
/// <para><b>Why it exists.</b> A store writes through <see cref="SerialWriteLane"/>s: one write at a
/// time per lane, each on a slot of a bounded budget. A create whose write is QUEUED in a lane —
/// behind a hot row's slow write, or waiting for a budget slot — has not touched the store, and when
/// its deadline disposes the chain the lane withdraws it: the delegate is never invoked. The create
/// handler could not see that. It answered every write-stage stall "reached no verdict … outcome
/// unknown, read the target before retrying", although for a queued write the outcome was known:
/// nothing was written (the 2026-12-08 stall: the row never landed). Only a write the lane had
/// already STARTED is genuinely unknown.</para>
///
/// <para><b>How it is carried.</b> The operation subscribes its write inside
/// <see cref="StoreWriteTurnExtensions.TrackStoreWriteTurn{T}"/>, which makes this turn the AMBIENT one
/// for the duration of that subscribe. The ambient value lives in an <see cref="AsyncLocal{T}"/>,
/// which the <see cref="ExecutionContext"/> carries across the storage chain's pool hops — the same
/// carriage the lane already relies on for the caller's identity (<see cref="SerialWriteLane.Run{T}"/>
/// captures it). A lane entered under it reports QUEUED, then STARTED when its leaf is invoked. Where
/// the context does not reach (a write routed to another hub, a store with no lane) the turn simply
/// stays <see cref="StoreWriteTurnState.NotQueued"/> and the deadline keeps answering "unknown" —
/// the degradation is to today's answer, never to a false "nothing was written".</para>
///
/// <para><b>The race it closes.</b> Reading "queued" and then disposing is not enough: the lane could
/// start the write between the two. <see cref="TryWithdraw"/> and the lane's start check are decided
/// under one lock, so exactly one wins: either the write had started (withdraw refuses; the outcome is
/// unknown) or it is withdrawn and every lane entry made under this turn refuses to start from then on
/// (the write never runs; "nothing was written" is TRUE).</para>
/// </summary>
public sealed class StoreWriteTurn
{
    private static readonly AsyncLocal<StoreWriteTurn?> Ambient = new();

    private readonly object _gate = new();
    private int _queued;
    private int _started;
    // Entries whose leaf has handed its outcome back to the lane (returned or faulted): a diagnostic
    // count beside _started, read only to say where a stalled write stood.
    private int _returned;
    private bool _withdrawn;
    private bool _closed;

    /// <summary>The turn the current execution context writes under, or <c>null</c>.</summary>
    public static StoreWriteTurn? Current => Ambient.Value;

    /// <summary>
    /// The lane's leaf for one entry of this turn has handed its outcome back (it returned a value or
    /// faulted). Called BEFORE the lane delivers that outcome to the caller, so from here until the
    /// lane's turn ends <see cref="State"/> reads <see cref="StoreWriteTurnState.LeafReturned"/> instead
    /// of <see cref="StoreWriteTurnState.Started"/>. Diagnostics only: neither <see cref="TryWithdraw"/>
    /// nor the lane reads it.
    /// </summary>
    internal void NoteLeafReturned()
    {
        lock (_gate)
            _returned++;
    }

    /// <summary>Where this operation's store write is, right now.</summary>
    public StoreWriteTurnState State
    {
        get
        {
            lock (_gate)
            {
                if (_withdrawn)
                    return StoreWriteTurnState.Withdrawn;
                if (_started > 0)
                    return _returned >= _started
                        ? StoreWriteTurnState.LeafReturned
                        : StoreWriteTurnState.Started;
                return _queued > 0 ? StoreWriteTurnState.Queued : StoreWriteTurnState.NotQueued;
            }
        }
    }

    /// <summary>
    /// A lane entry made under this turn: counted, unless the turn is closed (the operation has its
    /// verdict, so a stray subscription that captured the context later is not this operation's write).
    /// </summary>
    /// <returns><c>true</c> when the entry belongs to this turn and must ask <see cref="TryStart"/>.</returns>
    internal bool TryEnterQueue()
    {
        lock (_gate)
        {
            // 🚨 A WITHDRAWN turn still COUNTS a new entry, deliberately: only a counted entry asks
            // TryStart, which refuses it. Refusing the entry here would let it run UNTRACKED — a write
            // of an operation that already answered "nothing was written". Only CLOSE stops counting, for
            // an operation that was NOT withdrawn (it has its verdict, so a stray subscription that
            // captured the context later is not its write).
            if (_closed && !_withdrawn)
                return false;
            _queued++;
            return true;
        }
    }

    /// <summary>
    /// The lane is about to invoke an entry's leaf. Refused once the turn is withdrawn — the write
    /// must then never run.
    /// </summary>
    /// <returns><c>true</c> when the leaf may run.</returns>
    internal bool TryStart()
    {
        lock (_gate)
        {
            if (_withdrawn)
                return false;
            _started++;
            return true;
        }
    }

    /// <summary>
    /// Withdraws a write that reached a lane and has not started: from here on no lane entry of this
    /// turn runs. Refused when nothing reached a lane (where the write is, is unknown) or when an
    /// entry has already started (it may have committed).
    /// </summary>
    /// <returns><c>true</c> when nothing of this operation was or will be written by a lane.</returns>
    public bool TryWithdraw()
    {
        lock (_gate)
        {
            if (_withdrawn)
                return true;
            if (_queued == 0 || _started > 0)
                return false;
            _withdrawn = true;
            return true;
        }
    }

    /// <summary>
    /// Ends the tracking: the operation has its verdict, so later lane entries that captured this
    /// context are not counted. A withdrawn turn stays withdrawn for the entries it already counted.
    /// </summary>
    public void Close()
    {
        lock (_gate)
            _closed = true;
    }

    /// <summary>
    /// Runs <paramref name="subscribe"/> with this turn as the ambient one, restoring the previous
    /// ambient value afterwards.
    /// </summary>
    /// <param name="subscribe">The subscription to make under this turn.</param>
    /// <returns>What <paramref name="subscribe"/> returned.</returns>
    internal IDisposable Within(Func<IDisposable> subscribe)
    {
        var previous = Ambient.Value;
        Ambient.Value = this;
        try
        {
            return subscribe();
        }
        finally
        {
            Ambient.Value = previous;
        }
    }
}

/// <summary>Where an operation's store write is (<see cref="StoreWriteTurn"/>).</summary>
public enum StoreWriteTurnState
{
    /// <summary>No lane has seen the write — it has not reached the store, or the store has no lane.</summary>
    NotQueued,

    /// <summary>The write waits in a lane (behind other writes, or for a budget slot); it has not started.</summary>
    Queued,

    /// <summary>The lane invoked the write's leaf; it may have committed.</summary>
    Started,

    /// <summary>The write was withdrawn before it started; it will never run.</summary>
    Withdrawn,

    /// <summary>
    /// The lane's leaf has handed its outcome back (the store's insert returned), but the operation is
    /// not finished: the caller's synchronous continuation of that outcome - for a create, the
    /// change-feed publish and the rest of its chain - is still running inside the lane's turn. The
    /// write may be committed; it cannot be withdrawn.
    /// </summary>
    LeafReturned,
}

/// <summary>Subscribing a store write under a <see cref="StoreWriteTurn"/>.</summary>
public static class StoreWriteTurnExtensions
{
    /// <summary>
    /// Subscribes <paramref name="write"/> with <paramref name="turn"/> as the ambient store-write
    /// turn, so every <see cref="SerialWriteLane"/> it enters reports to that turn. Cold.
    /// </summary>
    /// <typeparam name="T">The write's result.</typeparam>
    /// <param name="write">The cold store write.</param>
    /// <param name="turn">The operation's turn.</param>
    /// <returns>The same write, tracked.</returns>
    public static IObservable<T> TrackStoreWriteTurn<T>(this IObservable<T> write, StoreWriteTurn turn)
        => Observable.Create<T>(observer => turn.Within(() => write.Subscribe(observer)));
}
