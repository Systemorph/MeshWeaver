using System.Reactive;
using System.Reactive.Disposables;

namespace MeshWeaver.Messaging;

/// <summary>
/// 🚨 <b>Rx's subjects copy their whole observer list on EVERY subscribe and EVERY dispose.</b>
/// <c>Subject&lt;T&gt;</c>, <c>AsyncSubject&lt;T&gt;</c> and <c>ReplaySubject&lt;T&gt;</c> keep their observers in
/// a copy-on-write array, so attaching or detaching one observer allocates an array the size of all the
/// others. On a subject that thousands of readers share, a burst of short-lived subscriptions is
/// QUADRATIC in allocation — and the readers of the process-wide query cache are exactly that.
///
/// <para><b>Measured</b> (MeshWeaver#8869, MeshWeaver#8867, MeshWeaver#7464). From platform 4.0.15608 on,
/// both production portals logged <c>[HEAPSTEP]</c> windows of 4–25 GiB sampled allocation per 10 s, 64–88 %
/// of it three array types: <c>AsyncSubjectDisposable&lt;Unit&gt;[]</c>, <c>SubjectDisposable&lt;Unit&gt;[]</c>
/// and <c>IScheduledObserver&lt;IEnumerable&lt;MeshNode&gt;&gt;[]</c>, in near-equal shares. Those are the three
/// lists every reader of a query-cache chain joins: the chain's <c>Replay(1)</c>, the release signal
/// <c>AutoConnectOwnedBy</c> takes each subscriber <c>TakeUntil</c>, and the chain's supersede signal. On
/// memex on 2026-12-15 that drove Gen2 collections to about one a second and the ThreadPool queue into the
/// thousands; the query fan-in then stalled (<c>QueryProviderStalledException</c>: 259 lines on the worst replica,
/// with a median of 3,831 queued work items when the terminal ran) and owners' writes timed out under editors.</para>
///
/// <para><b>What replaces them.</b> This type and <see cref="OneShotSignal"/> keep their observers in a keyed dictionary under one
/// lock, so attaching and detaching is O(1). Emission reads an array snapshot that is rebuilt only when the
/// membership changed since the previous emission, so a quiet chain emits without allocating per observer.
/// Delivery semantics follow Rx's: values are queued under the lock and drained per observer outside it, so
/// each observer sees its values in order, a reentrant emission is queued rather than nested, and no
/// observer callback runs while the lock is held.</para>
///
/// <para><b>This type</b> is a <c>ReplaySubject&lt;T&gt;(1)</c> with those costs: a subscriber receives the latest
/// value (if any), then every later value, then the terminal; a subscriber arriving after the terminal receives
/// the latest value and the terminal.</para>
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public sealed class LatestValueSubject<T> : System.Reactive.Subjects.ISubject<T>
{
    private readonly object gate = new();
    private readonly Dictionary<long, Slot> slots = new();
    private Slot[]? snapshot;
    private long nextId;
    private Notification<T>? latest;
    private Notification<T>? terminal;

    /// <summary>The number of observers currently attached (for tests and diagnostics).</summary>
    public int ObserverCount
    {
        get
        {
            lock (gate)
                return slots.Count;
        }
    }

    /// <inheritdoc />
    public void OnNext(T value) => Publish(Notification.CreateOnNext(value));

    /// <inheritdoc />
    public void OnError(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        Publish(Notification.CreateOnError<T>(error));
    }

    /// <inheritdoc />
    public void OnCompleted() => Publish(Notification.CreateOnCompleted<T>());

    private void Publish(Notification<T> notification)
    {
        var isValue = notification.Kind == NotificationKind.OnNext;
        Slot[] targets;
        lock (gate)
        {
            if (terminal is not null)
                return;
            if (isValue)
            {
                latest = notification;
            }
            else
            {
                terminal = notification;
            }

            targets = snapshot ??= [.. slots.Values];
            foreach (var slot in targets)
                slot.Enqueue(notification);
            if (!isValue)
            {
                // A terminated subject keeps no observers: what it owes a late subscriber is replayed from
                // `latest` and `terminal`, never from a list that would otherwise grow for ever.
                slots.Clear();
                snapshot = null;
            }
        }

        // Every slot is drained even when one observer throws: a terminal left queued in a slot the subject
        // has already let go of would never be delivered, and its subscriber's teardown would never run. The
        // first fault is rethrown to the emitter afterwards, as Rx does.
        Exception? fault = null;
        foreach (var slot in targets)
        {
            try
            {
                slot.Drain();
            }
            catch (Exception ex)
            {
                fault ??= ex;
            }
        }

        if (fault is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fault);
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<T> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var slot = new Slot(observer);
        long id;
        bool attached;
        lock (gate)
        {
            id = nextId++;
            attached = terminal is null;
            if (attached)
            {
                slots.Add(id, slot);
                snapshot = null;
            }

            if (latest is not null)
                slot.Enqueue(latest);
            if (terminal is not null)
                slot.Enqueue(terminal);
        }

        slot.Drain();
        if (!attached)
            return Disposable.Empty;
        return Disposable.Create(() =>
        {
            slot.Stop();
            lock (gate)
            {
                if (slots.Remove(id))
                    snapshot = null;
            }
        });
    }

    /// <summary>
    /// One observer's delivery queue: values are enqueued under the subject's lock and drained here, outside
    /// it, by whichever thread finds the queue idle — the shape of Rx's own <c>FastImmediateObserver</c>.
    /// </summary>
    private sealed class Slot(IObserver<T> observer)
    {
        private readonly Queue<Notification<T>> queue = new();
        private bool draining;
        private bool stopped;

        public void Enqueue(Notification<T> notification)
        {
            lock (queue)
            {
                if (!stopped)
                    queue.Enqueue(notification);
            }
        }

        public void Stop()
        {
            lock (queue)
            {
                stopped = true;
                queue.Clear();
            }
        }

        public void Drain()
        {
            lock (queue)
            {
                if (draining || stopped || queue.Count == 0)
                    return;
                draining = true;
            }

            while (true)
            {
                Notification<T> next;
                lock (queue)
                {
                    if (stopped || queue.Count == 0)
                    {
                        draining = false;
                        return;
                    }

                    next = queue.Dequeue();
                    if (next.Kind != NotificationKind.OnNext)
                        stopped = true; // a terminal is the last thing this observer receives
                }

                try
                {
                    next.Accept(observer);
                }
                catch
                {
                    // An observer that throws receives nothing more, and the fault propagates to the emitter —
                    // what Rx's FastImmediateObserver does.
                    lock (queue)
                    {
                        stopped = true;
                        draining = false;
                        queue.Clear();
                    }

                    throw;
                }
            }
        }
    }
}

/// <summary>
/// A one-shot signal: fires ONCE, with a value-and-completion (<see cref="Complete"/>, the
/// <c>AsyncSubject&lt;Unit&gt;</c> shape) or an error (<see cref="Fail"/>, the shape of a <c>Subject&lt;Unit&gt;</c>
/// that errors), to every observer attached at that moment; an observer attaching later is told at once.
/// Attaching and detaching cost O(1), not O(observers) — see <see cref="LatestValueSubject{T}"/>. Meant as the
/// <c>other</c> of a per-subscriber <c>TakeUntil</c> on a widely shared chain.
/// </summary>
public sealed class OneShotSignal : IObservable<Unit>
{
    private readonly object gate = new();
    private readonly Dictionary<long, IObserver<Unit>> observers = new();
    private long nextId;
    private Exception? error;
    private bool fired;

    /// <summary>Whether the signal has fired.</summary>
    public bool HasFired
    {
        get
        {
            lock (gate)
                return fired;
        }
    }

    /// <summary>The number of observers currently attached (for tests and diagnostics).</summary>
    public int ObserverCount
    {
        get
        {
            lock (gate)
                return observers.Count;
        }
    }

    /// <summary>Fires the signal: every attached observer receives <c>OnNext(Unit)</c> and <c>OnCompleted</c>.</summary>
    /// <returns><c>true</c> when this call fired it, <c>false</c> when it had already fired.</returns>
    public bool Complete() => Fire(null);

    /// <summary>Fires the signal as an error: every attached observer receives <c>OnError(<paramref name="exception"/>)</c>.</summary>
    /// <param name="exception">The error to deliver.</param>
    /// <returns><c>true</c> when this call fired it, <c>false</c> when it had already fired.</returns>
    public bool Fail(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return Fire(exception);
    }

    private bool Fire(Exception? exception)
    {
        IObserver<Unit>[] targets;
        lock (gate)
        {
            if (fired)
                return false;
            fired = true;
            error = exception;
            targets = [.. observers.Values];
            observers.Clear();
        }

        // Outside the lock: the continuations run the subscribers' teardown. Every observer is told even when
        // one throws — this signal's whole job is teardown, and an observer skipped here would keep its
        // subscription for the life of the process. The first fault is rethrown afterwards.
        Exception? fault = null;
        foreach (var observer in targets)
        {
            try
            {
                Deliver(observer, exception);
            }
            catch (Exception ex)
            {
                fault ??= ex;
            }
        }

        if (fault is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fault);
        return true;
    }

    private static void Deliver(IObserver<Unit> observer, Exception? exception)
    {
        if (exception is not null)
        {
            observer.OnError(exception);
            return;
        }

        observer.OnNext(Unit.Default);
        observer.OnCompleted();
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<Unit> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        long id;
        Exception? firedWith;
        lock (gate)
        {
            if (!fired)
            {
                id = nextId++;
                observers.Add(id, observer);
                return Disposable.Create(() =>
                {
                    lock (gate)
                        observers.Remove(id);
                });
            }

            firedWith = error;
        }

        Deliver(observer, firedWith);
        return Disposable.Empty;
    }
}
