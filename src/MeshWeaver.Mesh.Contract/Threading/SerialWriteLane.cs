using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// A SERIAL write lane: runs its writes one at a time, in the order they were subscribed, each on
/// a slot of a bounded budget <see cref="IIoPool"/>. Obtained from
/// <see cref="IoPoolRegistry.GetSerialLane"/>, which owns it for the life of the mesh, and
/// reported by <see cref="IoPoolRegistry.SerialLaneSnapshot"/> so a delete's no-progress watchdog
/// can tell a delete WAITING ITS TURN from one that is stuck (MeshWeaver#7464).
///
/// <para><b>Why not an <see cref="IIoPool"/> per lane.</b> Every <see cref="IoPool"/> parks a
/// canceller OS thread for its lifetime (#4448). A storage backend that keeps one lane per partition
/// schema has hundreds of lanes, so the lane is the hub's own serialization shape instead — a
/// synchronized subject drained with <c>Concat</c> — which costs no thread, while the bounded,
/// drainable I/O still runs on the registry-owned budget pool.</para>
///
/// <para>🚨 <b>A write keeps the lane until its I/O has unwound</b>, even when its caller gives up.
/// Disposing a subscription cancels the write's token, which is linked into the leaf (a statement
/// parked on a database lock is cancelled at the server), but the lane runs the next write only
/// after the budget leaf has terminated — otherwise the next write could overlap, or commit before,
/// a write that is still executing.</para>
///
/// <para>🚨 <b>At a silo's stop, writes of UNRELATED paths no longer wait for each other</b>
/// (<see cref="AllowOvertaking"/>, MeshWeaver#9684). The lane is serial so that one path's writes stay
/// in order; that several paths share it only bounds what one partition asks of the store. While the
/// process lives, waiting costs time. At its stop it costs the write: one statement the database took
/// 15 s to answer left nine other nodes' accepted states queued behind it, and they were lost. A write
/// says which path it is for (<see cref="Run{T}(Func{CancellationToken, Task{T}}, string, bool)"/>);
/// one that does not say, and a delete, keep their place and everything behind them keeps its own. A node
/// and its descendant are unrelated in this sense only when both exist already (<see cref="StoredRowSave"/>).</para>
/// </summary>
public sealed class SerialWriteLane : IDisposable
{
    private readonly Subject<IObservable<Unit>> _queue = new();
    // 🚨 Ticket assignment, publication into the queue and the drain cutoff happen under ONE lock,
    // so the queue's order IS ticket order: without it two subscribers could take tickets 1 and 2
    // and publish 2 first, and a drain closing at 2 would read "done" with 1 outstanding. Held only
    // for those few synchronous steps — never across a leaf or an await.
    private readonly object _publish = new();
    private readonly IIoPool _budget;
    private readonly ILogger? _logger;

    private int _disposed;
    // Every write's ticket, in subscribe order, and the last ticket a DRAIN still runs (see
    // CloseForDrain): a write subscribed after the drain began is refused at its turn.
    private long _enqueued;
    private long _closedAfter = long.MaxValue;
    // The ticket of the last write whose turn is OVER — run to completion, refused, or skipped.
    // Turns are taken strictly in ticket order (Concat), so this only grows, and "every write up to
    // ticket N is done" is exactly `_finished >= N` — continuously, with no window between one
    // write's dequeue and its admission (which the waiting/in-flight counters had).
    private long _finished;
    private long _admitted;
    private int _waiting;
    private int _waitingDeletes;
    // Writes executing on the store. At most one, except while overtaking (AllowOvertaking).
    private int _inFlight;
    // The write whose turn it is but which is still WAITING for a budget slot — not yet executing.
    // Kept apart from _inFlight so a saturated budget never makes a waiting delete read as an
    // executing delete that stood still (which denies the delete watchdog its queue credit).
    private int _awaitingBudget;
    private int _awaitingDelete;
    private int _executingDeletes;
    // Every write published and not yet over, in ticket order. Guarded by _publish. It is what a stop
    // chooses from, and what it names when it gives up.
    private readonly LinkedList<PendingWrite> _open = new();
    private bool _overtaking;
    // Writes that ran ahead of their turn and are over. _finished only moves in ticket order, so without
    // this a stop would read them as "nothing moves".
    private long _overtaken;

    /// <param name="name">The lane's name, as its readings report it.</param>
    /// <param name="budget">The bounded pool every write of this lane takes a slot of.</param>
    /// <param name="logger">Receives a fault of the drain itself, which no write can see.</param>
    public SerialWriteLane(string name, IIoPool budget, ILogger? logger = null)
    {
        Name = name;
        _budget = budget;
        _logger = logger;
        // Each queued item terminates normally whatever its write did (its outcome is delivered to
        // its own caller, see Run), so the drain never stops on one write's fault.
        // The drain lives as long as the lane: the subject holds it, and Dispose deliberately does not
        // end it (see Dispose).
        _queue.Concat().Subscribe(
            _ => { },
            ex => logger?.LogError(ex,
                "[SerialWriteLane] lane {Lane} faulted; later writes on it get no verdict", name));
    }

    /// <summary>The lane's name.</summary>
    public string Name { get; }

    /// <summary>
    /// Runs <paramref name="io"/> after every write queued on this lane before it, on a slot of the
    /// budget. Cold: the write is queued on subscribe. Disposing the subscription cancels the write
    /// (queued: skipped; running: its token is cancelled) without releasing the lane before the leaf
    /// has unwound.
    /// </summary>
    /// <typeparam name="T">The write's result.</typeparam>
    /// <param name="io">The round-trip.</param>
    /// <param name="isDelete">
    /// Whether this write is a DELETE. The lane reports how many deletes wait and whether the write
    /// in flight is one, so a delete queued behind another kind of write is credited for waiting its
    /// turn (see <see cref="SerialWriteLaneReading"/>).
    /// </param>
    /// <returns>The write's result, or its fault.</returns>
    public IObservable<T> Run<T>(Func<CancellationToken, Task<T>> io, bool isDelete = false)
        => RunCore(io, null, isDelete);

    /// <summary>
    /// As <see cref="Run{T}(Func{CancellationToken, Task{T}}, bool)"/>, for a write of ONE path. The order
    /// on the lane is the same; what the path adds is that a silo's stop can run this write although an
    /// unrelated one ahead of it is still executing (<see cref="AllowOvertaking"/>), and can name it when
    /// it could not be saved.
    /// </summary>
    /// <typeparam name="T">The write's result.</typeparam>
    /// <param name="io">The round-trip.</param>
    /// <param name="path">The one path the round-trip writes. A round-trip that writes several must not
    /// use this overload: its order against the others would be decided by the wrong path.</param>
    /// <param name="isDelete">Whether this write is a DELETE; a delete is never overtaken.</param>
    /// <returns>The write's result, or its fault.</returns>
    public IObservable<T> Run<T>(Func<CancellationToken, Task<T>> io, string path, bool isDelete = false)
    {
        // Trimmed first: "/" names no path, and as an empty one it would count as unrelated to its own subtree.
        var onePath = path?.Trim('/');
        ArgumentException.ThrowIfNullOrWhiteSpace(onePath, nameof(path));
        return RunCore(io, onePath, isDelete);
    }

    private IObservable<T> RunCore<T>(Func<CancellationToken, Task<T>> io, string? path, bool isDelete)
        => Observable.Create<T>(observer =>
        {
            // 🚨 THE CALLER'S IDENTITY, captured HERE. A queued write is started by Concat from the
            // PREVIOUS write's completion flow, so without this its leaf and its observer would run
            // under whichever AccessContext that flow carried (none, or another caller's). The
            // AccessContext lives in AsyncLocals, which the ExecutionContext carries.
            var context = ExecutionContext.Capture();
            // The operation this write belongs to, when it subscribed under one (StoreWriteTurn):
            // told when the write is queued and asked before its leaf runs, so a caller whose
            // deadline passed while the write still waited here can withdraw it with a TRUE
            // "nothing was written" (MeshWeaver#7464).
            var turn = StoreWriteTurn.Current is { } ambient && ambient.TryEnterQueue() ? ambient : null;
            var pending = new PendingWrite(isDelete, path, path is not null && StoredRowSave.Covers(path))
            {
                Place = StoreWritePlace.Enter(this),
            };
            var cancel = new CancellationTokenSource();
            Interlocked.Increment(ref _waiting);
            if (isDelete)
                Interlocked.Increment(ref _waitingDeletes);

            pending.Turn = Observable.Create<Unit>(laneObserver =>
            {
                IDisposable started = Disposable.Empty;
                RunIn(context, () => started = Start(io, observer, pending, cancel, context, turn).Subscribe(laneObserver));
                return started;
            });
            bool overtaking;
            lock (_publish)
            {
                pending.Ticket = Interlocked.Increment(ref _enqueued);
                _open.AddLast(pending);
                overtaking = _overtaking;
                _queue.OnNext(InTurn(pending));
            }
            if (overtaking)
                Overtake();

            return Disposable.Create(() =>
            {
                // Given up while QUEUED: leave the live counters now, exactly once, so a queue reading
                // never reports a write that will not run (the dequeue takes the same transition).
                if (pending.TryLeaveQueue())
                {
                    pending.MarkGivenUp();
                    LeaveQueue(isDelete);
                }
                // Given up while its turn WAITS FOR A BUDGET SLOT: abandoned at once — it leaves the
                // readings (no queue credit for a write nobody waits for), its budget wait is
                // withdrawn, its delegate is never invoked, and the lane moves on.
                else
                {
                    pending.MarkGivenUp();
                    pending.AbandonIfAwaiting();
                }
                // 🚨 The cancel is raised OFF the disposing thread: cancelling runs the leaf's
                // registered callbacks (a database cancel request) synchronously, and the thread giving
                // up may be a hub turn or a watchdog. The lane is still held until the leaf terminates.
                TaskPoolScheduler.Default.Schedule(() =>
                {
                    // Cancel() runs the leaf's registered callbacks and rethrows what they threw; on a
                    // scheduled action nobody observes, so it is reported here rather than lost.
                    try
                    {
                        cancel.Cancel();
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex,
                            "[SerialWriteLane] a cancellation callback of a write on lane {Lane} threw", Name);
                    }
                });
            });
        });

    /// <summary>
    /// The write as the drain sees it: run at its turn, or, when it ran ahead of it
    /// (<see cref="Overtake"/>), waited for. Either way the turn ends in ticket order, which is what
    /// <see cref="IsDrained"/> counts on.
    /// </summary>
    private IObservable<Unit> InTurn(PendingWrite pending)
        => Observable.Defer(() => pending.Claim() ? pending.Turn : pending.Over)
            .Do(_ => { }, () =>
            {
                // Before the completion is forwarded: Concat starts the next write from inside it.
                Leave(pending);
                Finish(pending.Ticket);
            });

    /// <summary>
    /// From now on a queued write runs as soon as nothing ahead of it is RELATED to it, instead of at its
    /// turn (MeshWeaver#9684). For a silo's stop: what is still queued when the stop ends is lost, so one
    /// slow statement must not decide over the other nodes that share its lane.
    ///
    /// <para><b>What keeps its order.</b> Writes of one path. Writes of a path and its ancestor or
    /// descendant, unless both save nodes that exist already (<see cref="StoredRowSave"/>): those are two
    /// rows, and neither save needs the other. A delete and a write that names no path are overtaken by
    /// nothing. Each write still takes a slot of the budget, so a stop asks no more of the store than the
    /// budget allows.</para>
    /// Idempotent.
    /// </summary>
    internal void AllowOvertaking()
    {
        lock (_publish)
            _overtaking = true;
        Overtake();
    }

    private void Overtake()
    {
        var ready = new List<PendingWrite>();
        lock (_publish)
        {
            var ahead = new List<(string Path, bool SavesStoredRow)>();
            foreach (var write in _open)
            {
                if (write.Path is not { } path || write.IsDelete)
                    break;
                var entry = (path, write.SavesStoredRow);
                if (!write.IsClaimed && !ahead.Exists(other => HoldsBack(other, entry)) && write.Claim())
                    ready.Add(write);
                ahead.Add(entry);
            }
        }
        // Outside the lock: a write that is refused or skipped ends inside its own subscribe.
        foreach (var write in ready)
            write.Turn.Subscribe(
                _ => { },
                ex =>
                {
                    _logger?.LogError(ex, "[SerialWriteLane] a write that ran ahead of its turn on lane {Lane} faulted the lane", Name);
                    // Over all the same: its turn waits for it, and with it everything behind.
                    Ended(write);
                },
                () => Ended(write));

        void Ended(PendingWrite write)
        {
            if (write.Ticket <= Interlocked.Read(ref _closedAfter))
                Interlocked.Increment(ref _overtaken);
            Leave(write);
            write.End();
        }
    }

    private static bool HoldsBack(
        (string Path, bool SavesStoredRow) ahead, (string Path, bool SavesStoredRow) write)
    {
        var (a, b) = (ahead.Path, write.Path);
        if (a.Length == b.Length)
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return !(ahead.SavesStoredRow && write.SavesStoredRow)
            && (a.Length < b.Length ? IsAncestor(a, b) : IsAncestor(b, a));
    }

    private static bool IsAncestor(string ancestor, string path)
        => path[ancestor.Length] == '/' && path.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase);

    // The write is over: what it held back may run now.
    private void Leave(PendingWrite pending)
    {
        bool overtaking;
        lock (_publish)
        {
            // Twice for a write that ran ahead of its turn: when it ended, and at the turn.
            if (!_open.Remove(pending))
                return;
            overtaking = _overtaking;
        }
        pending.Place?.Leave();
        if (overtaking)
            Overtake();
    }

    /// <summary>
    /// The paths of the writes that are not over yet, in ticket order; a write that names none is not
    /// listed. For the report of a stop that gives up on them.
    /// </summary>
    internal IReadOnlyList<string> HeldPaths()
    {
        lock (_publish)
            return _open.Where(write => write.Path is not null && !write.IsGivenUp)
                .Select(write => write.Path!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>How many writes ran ahead of their turn and are over. Progress a stop must see.</summary>
    internal long Overtaken => Interlocked.Read(ref _overtaken);

    /// <summary>
    /// The write at its turn: skipped when given up or when the lane is disposed (the caller is
    /// told), otherwise run on a slot of the budget with the caller's cancellation linked in, its
    /// outcome delivered to its caller, and the lane released only once the leaf has terminated.
    /// </summary>
    private IObservable<Unit> Start<T>(
        Func<CancellationToken, Task<T>> io, IObserver<T> observer, PendingWrite pending,
        CancellationTokenSource cancel, ExecutionContext? context, StoreWriteTurn? turn)
    {
        // Given up while queued: it already left the counters, nothing runs, the lane moves on.
        if (!pending.TryLeaveQueue())
            return Observable.Empty<Unit>();
        LeaveQueue(pending.IsDelete);

        // The lane was disposed (its mesh is tearing down) before this write's turn: the write never
        // runs, and its caller is TOLD so instead of waiting for a verdict nobody sends.
        if (Volatile.Read(ref _disposed) != 0)
            return Refuse(observer, context, new ObjectDisposedException(Name,
                $"Write lane '{Name}' was disposed before this write's turn; the write did not run."));
        // Subscribed after a drain began (mesh teardown): refused like any call a draining pool
        // will not admit; the writes queued BEFORE the drain still run (CloseForDrain).
        if (pending.Ticket > Interlocked.Read(ref _closedAfter))
            return Refuse(observer, context, new WriteNotStartedException(
                $"Write lane '{Name}' is draining; a write subscribed after the drain began does not run."));

        Interlocked.Increment(ref _admitted);
        return Observable.Create<Unit>(item =>
        {
            CancellationTokenSource? linked = null;
            var budgetWait = new SingleAssignmentDisposable();
            var ended = 0;
            // Whether this write counts as executing (it had its slot) or still as waiting for one. Several
            // writes can be under way while overtaking, so each gives back exactly what it took.
            var executing = false;
            // Diagnostics only (StoreWriteTurn): whether the turn started this entry's leaf, and
            // whether its return has been noted - each at most once.
            var leafStarted = 0;
            var leafNoted = 0;

            // Ends this write's turn exactly once — after its leaf terminated, or when it was abandoned
            // while still waiting for a slot. The state is cleared BEFORE the completion is forwarded:
            // Concat starts the next write from inside that completion.
            void EndTurn()
            {
                if (Interlocked.Exchange(ref ended, 1) != 0)
                    return;
                linked?.Dispose();
                if (Volatile.Read(ref executing))
                {
                    Interlocked.Decrement(ref _inFlight);
                    if (pending.IsDelete)
                        Interlocked.Decrement(ref _executingDeletes);
                }
                else
                    LeaveBudgetWait(pending.IsDelete);
                item.OnCompleted();
            }

            if (pending.IsDelete)
                Interlocked.Increment(ref _awaitingDelete);
            Interlocked.Increment(ref _awaitingBudget);
            pending.Place?.AwaitSlot();
            pending.Await(() =>
            {
                // Abandoned before a slot was granted: withdraw the budget wait (IoPool's acquisition
                // is cancellable by unsubscribing — no slot is taken or leaked) and end the turn.
                budgetWait.Dispose();
                EndTurn();
            });
            budgetWait.Disposable = _budget.Invoke(budgetCt =>
                {
                    // The slot is granted. Claim the turn for EXECUTION — or, when the caller already
                    // abandoned it, do not invoke the delegate at all.
                    // 🚨 Asked FIRST, under the turn's lock: an operation that withdrew this write
                    // (its deadline passed while it waited here) has already answered "nothing was
                    // written", so the leaf must not run — the caller is gone or going, and the
                    // canceled outcome only ends the turn.
                    if (turn is not null && !turn.TryStart())
                        return Task.FromCanceled<T>(new CancellationToken(canceled: true));
                    if (!pending.TryExecute())
                        return Task.FromCanceled<T>(new CancellationToken(canceled: true));
                    // Only a leaf that is actually about to be invoked counts as started for the
                    // LeafReturned diagnosis: a grant that raced the caller's dispose fails
                    // TryExecute above and its canceled outcome may arrive before the scheduled
                    // cancel has run, so marking it earlier would report an insert that never ran
                    // as one that returned.
                    if (turn is not null)
                        Volatile.Write(ref leafStarted, 1);
                    if (pending.IsDelete)
                        Interlocked.Increment(ref _executingDeletes);
                    Interlocked.Increment(ref _inFlight);
                    Volatile.Write(ref executing, true);
                    pending.Place?.Start();
                    LeaveBudgetWait(pending.IsDelete);
                    // The caller's cancellation linked into the leaf, disposed when the turn ends —
                    // no awaited helper outside the pool.
                    linked = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, budgetCt);
                    return io(linked.Token);
                })
                .Materialize()
                .Subscribe(notification =>
                {
                    // Diagnostics only: note that the leaf handed its outcome back BEFORE the caller's chain
                    // runs on it (the change-feed publish and the rest of the create run inside that
                    // delivery, while this lane is still held), so a stalled create can tell an insert
                    // still running from one that has returned (StoreWriteTurnState.LeafReturned).
                    // A return forced by the caller's own cancellation (its deadline disposed the write and the lane
                    // cancelled the leaf) is the CANCEL taking effect, not the insert finishing on its own - it must
                    // not turn a still-running insert into a returned one.
                    if (Volatile.Read(ref leafStarted) == 1 && !cancel.IsCancellationRequested
                        && Interlocked.Exchange(ref leafNoted, 1) == 0)
                        turn?.NoteLeafReturned();
                    pending.Place?.Returned();
                    // Deliver the outcome to THIS write's caller (an abandoned one has no caller left),
                    // and end the turn only once the leaf has terminated.
                    if (!pending.IsAbandoned)
                        Deliver(notification, observer, context);
                    if (notification.Kind != NotificationKind.OnNext)
                        EndTurn();
                });
            return budgetWait;
        });
    }

    /// <summary>
    /// Answers a write the lane will not run, OFF the subscribing thread: on an idle lane the turn
    /// comes inside the caller's own Subscribe, and delivering the fault there would run the caller's
    /// teardown on its hub turn — the boundary <c>IoPool</c> keeps for its own refusals. The item
    /// completes after the delivery, so the lane moves on normally.
    /// </summary>
    private IObservable<Unit> Refuse<T>(IObserver<T> observer, ExecutionContext? context, Exception refusal)
        => Observable.Start(
                () => Deliver(System.Reactive.Notification.CreateOnError<T>(refusal), observer, context),
                TaskPoolScheduler.Default);

    // Monotonic: turns end in ticket order, and this keeps the mark from ever moving backwards.
    private void Finish(long ticket)
    {
        var seen = Interlocked.Read(ref _finished);
        while (ticket > seen)
        {
            var raced = Interlocked.CompareExchange(ref _finished, ticket, seen);
            if (raced == seen)
                return;
            seen = raced;
        }
    }

    /// <summary>
    /// Closes the lane to writes subscribed from now on — the first half of the lane's part in a
    /// mesh DRAIN (<see cref="IoPoolRegistry.DrainAll()"/>). Writes already queued keep running in
    /// turn; later ones are refused at theirs. Idempotent.
    /// </summary>
    internal void CloseForDrain()
    {
        // Under the publication lock, so the cutoff is the ticket of the last write PUBLISHED.
        lock (_publish)
            Interlocked.CompareExchange(ref _closedAfter, Interlocked.Read(ref _enqueued), long.MaxValue);
    }

    /// <summary>Whether a drain has closed the lane to writes subscribed from now on.</summary>
    internal bool IsDraining => Interlocked.Read(ref _closedAfter) != long.MaxValue;

    /// <summary>
    /// Whether every write the lane accepted before the drain closed it has had its turn. Late
    /// arrivals do not count: they are refused, and they can neither keep a drain waiting nor make
    /// one look finished early.
    /// </summary>
    internal bool IsDrained => Interlocked.Read(ref _finished) >= Interlocked.Read(ref _closedAfter);

    /// <summary>
    /// The lane's progress mark for a drain: it changes exactly when a write's turn starts or ends —
    /// never because a late write arrived or was given up while queued behind a stuck head.
    /// </summary>
    internal (long Admitted, long Finished) DrainProgress
        => (Interlocked.Read(ref _admitted),
            Math.Min(Interlocked.Read(ref _finished), Interlocked.Read(ref _closedAfter)));

    /// <summary>
    /// Changes whenever a write queued here comes closer to its turn: a turn started or ended, or the write
    /// whose turn it is waits for a budget slot while the budget admits others.
    /// </summary>
    internal (long Admitted, long Finished, long BudgetAdmissions) QueueMark
        => (Interlocked.Read(ref _admitted),
            Interlocked.Read(ref _finished),
            Volatile.Read(ref _awaitingBudget) > 0 && _budget is IoPool pool ? pool.AdmissionsCompleted : 0);

    private void LeaveQueue(bool isDelete)
    {
        Interlocked.Decrement(ref _waiting);
        if (isDelete)
            Interlocked.Decrement(ref _waitingDeletes);
    }

    private void LeaveBudgetWait(bool isDelete)
    {
        Interlocked.Decrement(ref _awaitingBudget);
        if (isDelete)
            Interlocked.Decrement(ref _awaitingDelete);
    }

    private static void RunIn(ExecutionContext? context, Action action)
    {
        if (context is null)
            action();
        else
            ExecutionContext.Run(context, static state => ((Action)state!)(), action);
    }

    /// <summary>One write's single transition out of the queue — by its turn or by its caller giving up.</summary>
    private sealed class PendingWrite(bool isDelete, string? path, bool savesStoredRow)
    {
        private readonly AsyncSubject<Unit> _over = new();
        private int _claimed;

        /// <summary>The one path it writes, or null when its caller named none.</summary>
        public string? Path { get; } = path;

        /// <summary>Tells a delete that waits for this write where it stands; null when nobody tracks it.</summary>
        public StoreWritePlace.Entry? Place { get; init; }

        /// <summary>Whether it saves a node that exists already; <c>false</c> when nobody said so.</summary>
        public bool SavesStoredRow { get; } = savesStoredRow;

        /// <summary>Runs the write; cold, and subscribed only by whoever <see cref="Claim"/>ed it.</summary>
        public IObservable<Unit> Turn { get; set; } = Observable.Empty<Unit>();

        /// <summary><c>true</c> exactly once: the write is run by its turn or ahead of it, never by both.</summary>
        public bool Claim() => Interlocked.Exchange(ref _claimed, 1) == 0;

        /// <summary>Whether somebody runs the write already.</summary>
        public bool IsClaimed => Volatile.Read(ref _claimed) != 0;

        /// <summary>Completes when a write that ran ahead of its turn is over.</summary>
        public IObservable<Unit> Over => _over;

        /// <summary>A write that ran ahead of its turn is over.</summary>
        public void End() => _over.OnCompleted();

        private int _left;
        // 0 = not yet at its turn, 1 = waiting for a budget slot, 2 = executing, 3 = abandoned while
        // waiting. Execution and abandonment race for the same CAS out of 1, so exactly one wins.
        private int _phase;
        private Action? _abandon;

        /// <summary>Enters the budget wait, with what to do if the caller abandons it there.</summary>
        public void Await(Action abandon)
        {
            _abandon = abandon;
            Interlocked.Exchange(ref _phase, 1);
            // Given up in the moment between its dequeue and this wait: abandon it now.
            if (Volatile.Read(ref _givenUp) != 0)
                AbandonIfAwaiting();
        }

        private int _givenUp;

        /// <summary>Whether the caller gave the write up, queued or later.</summary>
        public bool IsGivenUp => Volatile.Read(ref _givenUp) != 0;

        /// <summary>Records that the caller gave the write up after its dequeue.</summary>
        public void MarkGivenUp() => Interlocked.Exchange(ref _givenUp, 1);

        /// <summary>Claims the turn for execution; <c>false</c> when the caller abandoned it first.</summary>
        public bool TryExecute() => Interlocked.CompareExchange(ref _phase, 2, 1) == 1;

        /// <summary>Abandons the turn if it is still waiting for a budget slot.</summary>
        public void AbandonIfAwaiting()
        {
            if (Interlocked.CompareExchange(ref _phase, 3, 1) == 1)
                _abandon?.Invoke();
        }

        /// <summary>Whether the caller abandoned the turn while it waited for a slot.</summary>
        public bool IsAbandoned => Volatile.Read(ref _phase) == 3;

        public bool IsDelete { get; } = isDelete;

        /// <summary>The write's position in queue order, assigned under the publication lock.</summary>
        public long Ticket { get; set; }

        /// <summary><c>true</c> exactly once: for whichever of dequeue and give-up comes first.</summary>
        public bool TryLeaveQueue() => Interlocked.Exchange(ref _left, 1) == 0;
    }

    /// <summary>
    /// Hands one write's outcome to its caller. 🚨 Isolated: a caller's observer that throws (a
    /// disposed result subject, a faulting continuation) must not become an error on the lane's
    /// drain — that would stop the drain for good while the registry keeps handing out this lane, and
    /// every later write to it would get no verdict. The throw is the caller's defect and is logged
    /// as such; the lane moves on.
    /// </summary>
    private void Deliver<T>(System.Reactive.Notification<T> notification, IObserver<T> observer, ExecutionContext? context)
    {
        try
        {
            // Under the caller's own identity — see Run.
            RunIn(context, () => notification.Accept(observer));
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex,
                "[SerialWriteLane] the caller of a write on lane {Lane} threw while receiving its {Kind}; "
                + "the lane continues with the next write", Name, notification.Kind);
        }
    }

    /// <summary>A point-in-time reading of this lane, from lock-free counters.</summary>
    public SerialWriteLaneReading Read() => new(
        Name,
        Interlocked.Read(ref _admitted),
        Volatile.Read(ref _inFlight),
        Math.Max(0, Volatile.Read(ref _waiting)),
        Math.Max(0, Volatile.Read(ref _waitingDeletes)),
        Volatile.Read(ref _executingDeletes) > 0,
        Volatile.Read(ref _awaitingBudget) > 0,
        Volatile.Read(ref _awaitingDelete) > 0)
    {
        WaitingForSlot = Math.Max(0, Volatile.Read(ref _awaitingBudget)),
    };

    /// <summary>
    /// Disposes the lane: every write that has not started yet — queued now or subscribed later —
    /// is answered with an <see cref="ObjectDisposedException"/> when its turn comes, instead of
    /// being dropped; a write already running is NOT cut off and still delivers its outcome (its I/O
    /// is a leaf of the budget pool, which the mesh drains and cancels on its own).
    ///
    /// <para>🚨 Deliberately neither completing the queue nor disposing the drain: completing it
    /// would silently ignore a write subscribed a moment later, and disposing the drain would
    /// unsubscribe the running write's delivery and every queued item — callers waiting for a
    /// verdict that no one sends. The flag is the whole admission decision, read by each write at
    /// its turn, so there is no window in which a write is accepted and never answered.</para>
    /// </summary>
    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
}

/// <summary>
/// One <see cref="SerialWriteLane"/> at a point in time.
/// </summary>
/// <param name="Name">The lane's name.</param>
/// <param name="Admitted">Writes the lane has started so far (monotonic).</param>
/// <param name="InFlight">Writes running: at most 1, except while a silo stops (<see cref="SerialWriteLane"/>).</param>
/// <param name="Waiting">Writes queued behind it.</param>
/// <param name="WaitingDeletes">How many of the queued writes are deletes.</param>
/// <param name="HeadIsDelete">Whether the write in flight (executing) is a delete.</param>
/// <param name="AwaitingBudget">Whether the write whose turn it is still waits for a budget slot.</param>
/// <param name="AwaitingDelete">Whether that write, waiting for a budget slot, is a delete.</param>
public readonly record struct SerialWriteLaneReading(
    string Name, long Admitted, int InFlight, int Waiting, int WaitingDeletes, bool HeadIsDelete,
    bool AwaitingBudget = false, bool AwaitingDelete = false)
{
    /// <summary>How many writes have been started and still wait for a budget slot.</summary>
    public int WaitingForSlot { get; init; }
}
