using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// <see cref="StoreWriteTurn"/> on a real <see cref="SerialWriteLane"/> (MeshWeaver#7464): a write
/// subscribed under a turn reports QUEUED while it waits and STARTED once its leaf runs; a queued
/// write can be WITHDRAWN, after which the lane never invokes it; a started write can never be
/// withdrawn; and a write that never reached a lane cannot be either — so "nothing was written" is
/// only ever claimed when it is true.
///
/// <para>The parked head is a real leaf on the real budget pool, released through a volatile flag
/// polled under a bounded <see cref="SpinWait.SpinUntil(Func{bool}, TimeSpan)"/> and written in a
/// <c>finally</c>.</para>
/// </summary>
public class StoreWriteTurnTest
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private int _release;
    private int _inDelivery;
    private int _releaseDelivery;

    private Task<int> ParkedLeaf(CancellationToken ct) => Task.Run(() =>
    {
        SpinWait.SpinUntil(() => Volatile.Read(ref _release) == 1 || ct.IsCancellationRequested, Bound);
        ct.ThrowIfCancellationRequested();
        return 1;
    }, CancellationToken.None);

    private static IObservable<SerialWriteLaneReading> LaneReading(SerialWriteLane lane, Func<SerialWriteLaneReading, bool> state) =>
        Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L)
            .Select(_ => lane.Read())
            .Where(state);

    private static IObservable<StoreWriteTurnState> TurnState(StoreWriteTurn turn, StoreWriteTurnState state) =>
        Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L)
            .Select(_ => turn.State)
            .Where(s => s == state);

    [Fact]
    public async Task AQueuedWrite_IsWithdrawn_AndItsLeafNeverRuns()
    {
        using var registry = new IoPoolRegistry();
        var lane = registry.GetSerialLane("pg:Postgres:withdraw", registry.Get(IoPoolNames.PostgresWriteBudgetPrefix + "Postgres"));
        var turn = new StoreWriteTurn();
        var invoked = 0;
        var head = new ReplaySubject<int>();
        var queued = new ReplaySubject<int>();
        var after = new ReplaySubject<int>();
        IDisposable? headWrite = null, queuedWrite = null;
        try
        {
            headWrite = lane.Run(ParkedLeaf).Subscribe(head);
            queuedWrite = lane.Run(_ =>
                {
                    Interlocked.Increment(ref invoked);
                    return Task.FromResult(2);
                })
                .TrackStoreWriteTurn(turn)
                .Subscribe(queued);
            await LaneReading(lane, r => r.InFlight == 1 && r.Waiting == 1)
                .Should().Within(Bound).Emit("the hot write runs and the tracked write waits behind it");
            turn.State.Should().Be(StoreWriteTurnState.Queued);

            turn.TryWithdraw().Should().BeTrue("a write still waiting in the lane has not touched the store");
            turn.State.Should().Be(StoreWriteTurnState.Withdrawn);
        }
        finally
        {
            Volatile.Write(ref _release, 1);
        }

        (await head.Should().Within(Bound).Emit("the hot write finishes")).Should().Be(1);
        // The lane reaches the withdrawn write's turn and moves on WITHOUT running it.
        using var afterWrite = lane.Run(_ => Task.FromResult(3)).Subscribe(after);
        (await after.Should().Within(Bound).Emit("the lane is not wedged by the withdrawal")).Should().Be(3);
        Volatile.Read(ref invoked).Should().Be(0, "🚨 a withdrawn write must never run — its caller was told nothing was written");
        queuedWrite?.Dispose();
        headWrite?.Dispose();
    }

    [Fact]
    public async Task AStartedWrite_CannotBeWithdrawn()
    {
        using var registry = new IoPoolRegistry();
        var lane = registry.GetSerialLane("pg:Postgres:started", registry.Get(IoPoolNames.PostgresWriteBudgetPrefix + "Postgres"));
        var turn = new StoreWriteTurn();
        var outcome = new ReplaySubject<int>();
        try
        {
            using var write = lane.Run(ParkedLeaf).TrackStoreWriteTurn(turn).Subscribe(outcome);
            await TurnState(turn, StoreWriteTurnState.Started)
                .Should().Within(Bound).Emit("the tracked write's leaf is running");

            turn.TryWithdraw().Should().BeFalse("a write the store has started may commit — its outcome is unknown");
            turn.State.Should().Be(StoreWriteTurnState.Started);
            Volatile.Write(ref _release, 1);
            (await outcome.Should().Within(Bound).Emit("the started write completes")).Should().Be(1);
        }
        finally
        {
            Volatile.Write(ref _release, 1);
        }
    }

    [Fact]
    public void AWriteThatNeverReachedALane_CannotBeWithdrawn()
    {
        var turn = new StoreWriteTurn();
        using var write = Observable.Never<int>().TrackStoreWriteTurn(turn).Subscribe(_ => { });

        turn.State.Should().Be(StoreWriteTurnState.NotQueued);
        turn.TryWithdraw().Should().BeFalse(
            "where a write that never reached a lane is, is unknown — 'nothing was written' cannot be claimed");
    }

    [Fact]
    public async Task AWriteWhoseLeafReturned_ButWhoseOutcomeIsStillBeingReceived_ReadsLeafReturned_WhileTheLaneIsHeld()
    {
        using var registry = new IoPoolRegistry();
        var lane = registry.GetSerialLane("pg:Postgres:leafReturned", registry.Get(IoPoolNames.PostgresWriteBudgetPrefix + "Postgres"));
        var turn = new StoreWriteTurn();
        IDisposable? write = null;
        try
        {
            // The leaf returns at once; the caller's continuation of its outcome parks - which is where a
            // create's change-feed publish runs, inside the lane's held turn.
            write = lane.Run(_ => Task.FromResult(5))
                .TrackStoreWriteTurn(turn)
                .Do(_ =>
                {
                    Volatile.Write(ref _inDelivery, 1);
                    SpinWait.SpinUntil(() => Volatile.Read(ref _releaseDelivery) == 1, Bound);
                })
                .Subscribe(_ => { });

            await TurnState(turn, StoreWriteTurnState.LeafReturned)
                .Should().Within(Bound).Emit("the leaf has returned while the caller's continuation of its outcome is still running");

            SpinWait.SpinUntil(() => Volatile.Read(ref _inDelivery) == 1, Bound).Should().BeTrue(
                "the continuation of the leaf's outcome is what is running");
            lane.Read().InFlight.Should().Be(1, "the lane is still held until that continuation returns");
            turn.TryWithdraw().Should().BeFalse("a write whose leaf returned may be committed - it cannot be withdrawn");
        }
        finally
        {
            Volatile.Write(ref _releaseDelivery, 1);
            write?.Dispose();
        }
    }

    [Fact]
    public async Task ALeafThatReturnsOnlyBecauseItsCallerGaveUp_StillReadsStarted()
    {
        using var registry = new IoPoolRegistry();
        var lane = registry.GetSerialLane("pg:Postgres:givenUp", registry.Get(IoPoolNames.PostgresWriteBudgetPrefix + "Postgres"));
        var turn = new StoreWriteTurn();
        var outcome = new ReplaySubject<int>();
        IDisposable? write = null;
        try
        {
            write = lane.Run(ParkedLeaf).TrackStoreWriteTurn(turn).Subscribe(outcome);
            await LaneReading(lane, r => r.InFlight == 1)
                .Should().Within(Bound).Emit("the tracked write's leaf is running");
            turn.State.Should().Be(StoreWriteTurnState.Started);

            // The deadline disposes the create's chain; the lane then CANCELS the still-running leaf, which
            // unwinds on its own and releases the lane. That return is the cancel taking effect, not the
            // insert finishing - the turn must keep reading Started, or a stalled insert would be reported
            // as one that had returned.
            write.Dispose();
            await LaneReading(lane, r => r.InFlight == 0)
                .Should().Within(Bound).Emit("the cancelled leaf has unwound and the lane is released");

            turn.State.Should().Be(StoreWriteTurnState.Started,
                "a leaf that returned only because its caller cancelled it is not an insert that returned");
        }
        finally
        {
            Volatile.Write(ref _release, 1);
            write?.Dispose();
        }
    }

    /// <summary>
    /// A budget whose grant of the tracked write races the caller's dispose: when the lane asks it for
    /// the write's slot, it first disposes the caller's subscription (the write is abandoned while it
    /// waits for the slot) and then runs the grant at once and delivers its outcome synchronously -
    /// before the lane's scheduled cancel can have run. Every other call goes to an unbounded pool.
    /// </summary>
    private sealed class RacingGrantBudget : IIoPool
    {
        public Func<IDisposable?>? DisposeCallerOnNextGrant;
        public int CurrentInFlight => 0;

        public IObservable<T> Invoke<T>(Func<CancellationToken, Task<T>> io)
        {
            var dispose = Interlocked.Exchange(ref DisposeCallerOnNextGrant, null);
            if (dispose is null)
                return IoPool.Unbounded.Invoke(io);
            return Observable.Create<T>(observer =>
            {
                // Hold every other pool worker until the outcome is delivered, so the cancel the dispose
                // schedules on the task pool cannot run first: the delivery below is exactly the window in
                // which a grant that lost the race reaches the lane before the caller's cancel does.
                var delivered = 0;
                var holding = 0;
                var holders = Math.Max(1, Environment.ProcessorCount);
                for (var i = 0; i < holders; i++)
                    ThreadPool.UnsafeQueueUserWorkItem(_ =>
                    {
                        Interlocked.Increment(ref holding);
                        SpinWait.SpinUntil(() => Volatile.Read(ref delivered) == 1, TimeSpan.FromSeconds(5));
                    }, null);
                SpinWait.SpinUntil(() => Volatile.Read(ref holding) >= holders - 1, TimeSpan.FromSeconds(5));
                try
                {
                    Deliver(observer, dispose, io);
                }
                finally
                {
                    Volatile.Write(ref delivered, 1);
                }
                return System.Reactive.Disposables.Disposable.Empty;
            });
        }

        private static void Deliver<T>(IObserver<T> observer, Func<IDisposable?> dispose, Func<CancellationToken, Task<T>> io)
        {
            dispose()?.Dispose();
            var outcome = io(CancellationToken.None);
            if (outcome.IsCanceled)
                observer.OnError(new OperationCanceledException());
            else if (outcome.Exception is { } fault)
                observer.OnError(fault.GetBaseException());
            else
            {
                observer.OnNext(outcome.Result);
                observer.OnCompleted();
            }
        }

        public IObservable<T> InvokeBlocking<T>(Func<CancellationToken, T> work) => IoPool.Unbounded.InvokeBlocking(work);
        public IObservable<T> InvokeStream<T>(Func<CancellationToken, IAsyncEnumerable<T>> source) => IoPool.Unbounded.InvokeStream(source);
        public IObservable<T> SubscribeThroughPool<T>(IObservable<T> source) => IoPool.Unbounded.SubscribeThroughPool(source);
    }

    [Fact]
    public async Task AGrantThatRacesTheCallersDispose_NeverReadsLeafReturned()
    {
        using var registry = new IoPoolRegistry();
        var budget = new RacingGrantBudget();
        var lane = registry.GetSerialLane("pg:Postgres:racingGrant", budget);
        var turn = new StoreWriteTurn();
        var invoked = 0;
        var head = new ReplaySubject<int>();
        IDisposable? headWrite = null, write = null;
        try
        {
            headWrite = lane.Run(ParkedLeaf).Subscribe(head);
            write = lane.Run(_ =>
                {
                    Interlocked.Increment(ref invoked);
                    return Task.FromResult(2);
                })
                .TrackStoreWriteTurn(turn)
                .Subscribe(_ => { }, _ => { });
            await LaneReading(lane, r => r.InFlight == 1 && r.Waiting == 1)
                .Should().Within(Bound).Emit("the head runs and the tracked write waits behind it");
            budget.DisposeCallerOnNextGrant = () => write;
            Volatile.Write(ref _release, 1);

            (await head.Should().Within(Bound).Emit("the head finishes")).Should().Be(1);
            await LaneReading(lane, r => r.InFlight == 0 && r.Waiting == 0)
                .Should().Within(Bound).Emit("the abandoned write's turn ended");

            Volatile.Read(ref invoked).Should().Be(0, "an abandoned write's leaf is never invoked");
            turn.State.Should().NotBe(StoreWriteTurnState.LeafReturned,
                "🚨 an insert that was never invoked must not read as one that returned");
        }
        finally
        {
            Volatile.Write(ref _release, 1);
            write?.Dispose();
            headWrite?.Dispose();
        }
    }

    [Fact]
    public void TheStallLine_SaysWhichSideHeldTheWrite()
    {
        global::MeshWeaver.Mesh.MeshExtensions.DescribeStoreWrite("write", StoreWriteTurnState.Started)
            .Should().Contain("started the insert");

        var returned = global::MeshWeaver.Mesh.MeshExtensions.DescribeStoreWrite("write", StoreWriteTurnState.LeafReturned);
        returned.Should().Contain("RETURNED").And.Contain("change-feed publish");
        returned.Should().NotContain("did not finish in time", "a returned insert is not an insert that did not finish");
    }

    [Fact]
    public async Task AClosedTurn_DoesNotTrackLaterLaneEntries()
    {
        using var registry = new IoPoolRegistry();
        var lane = registry.GetSerialLane("pg:Postgres:closed", registry.Get(IoPoolNames.PostgresWriteBudgetPrefix + "Postgres"));
        var turn = new StoreWriteTurn();
        turn.Close();
        var outcome = new ReplaySubject<int>();

        using var write = lane.Run(_ => Task.FromResult(7)).TrackStoreWriteTurn(turn).Subscribe(outcome);

        (await outcome.Should().Within(Bound).Emit("an untracked write runs normally")).Should().Be(7);
        turn.State.Should().Be(StoreWriteTurnState.NotQueued,
            "once the operation has its verdict, a write that captured its context later is not its write");
    }
}
