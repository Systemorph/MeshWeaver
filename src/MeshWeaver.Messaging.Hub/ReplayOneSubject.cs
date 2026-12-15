using System.Reactive.Subjects;

namespace MeshWeaver.Messaging;

/// <summary>
/// A <c>ReplaySubject&lt;T&gt;(1)</c> whose subscribe and unsubscribe cost O(1) no matter how many observers
/// are attached (MeshWeaver#8874, MeshWeaver#8875).
///
/// <para>🚨 <b>Why Rx's subjects are not used on a shared, hot chain.</b> <c>Subject&lt;T&gt;</c>,
/// <c>AsyncSubject&lt;T&gt;</c> and <c>ReplaySubject&lt;T&gt;</c> keep their observers in an immutable array
/// and COPY it on every subscribe and every dispose. On a chain with N standing readers, each short-lived
/// reader that comes and goes therefore allocates two arrays of N references. Measured on the company
/// instance 2026-12-15 (<c>[HEAPSTEP]</c>, one portal pod, 12:45Z–13:16Z): 14–21 GiB allocated per 10 s,
/// ~95 % of it exactly <c>AsyncSubjectDisposable&lt;Unit&gt;[]</c>, <c>SubjectDisposable&lt;Unit&gt;[]</c> and
/// <c>IScheduledObserver&lt;IEnumerable&lt;MeshNode&gt;&gt;[]</c> — the three subjects every reader of a
/// <c>MeshNodeStreamCache</c> query chain subscribes to (the chain's supersede signal, its owned-connection
/// release signal and its replay buffer). The GC ran ~1 s of pause per 10 s, the pool queue reached 4,209
/// items, and every permission check on the pod stayed undecided past its 20 s budget — which is what the
/// chat composer and the virtual data sources logged as <c>DeliveryFailureException</c>.</para>
///
/// <para><b>Same semantics as <c>ReplaySubject&lt;T&gt;(1)</c>.</b> A subscriber is handed the latest value
/// (if any) and then every later notification, in order, with no gap and no duplicate: the replay and every
/// later notification are enqueued under one lock, and each observer drains its own queue outside it, so
/// no observer callback ever runs under the subject's lock. After a terminal, a new subscriber receives the
/// latest value and then the terminal. Disposing a subscription drops whatever is still queued for it.
/// Notifications must be serialized by the caller, as the Rx observer contract requires.</para>
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
public sealed class ReplayOneSubject<T> : ISubject<T>
{
    private readonly object gate = new();
    private readonly LinkedList<Subscription> subscriptions = new();

    // Rebuilt only after membership changed, so a burst of subscribe/dispose between two emissions costs
    // one O(N) copy at the next emission instead of one per subscribe and one per dispose.
    private Subscription[]? snapshot;
    private T latest = default!;
    private bool hasLatest;
    private Exception? error;
    private bool stopped;

    /// <summary>The number of observers currently attached. A diagnostic and test probe.</summary>
    public int ObserverCount
    {
        get
        {
            lock (gate)
                return subscriptions.Count;
        }
    }

    /// <inheritdoc />
    public void OnNext(T value)
    {
        Subscription[] targets;
        lock (gate)
        {
            if (stopped)
                return;
            latest = value;
            hasLatest = true;
            targets = Snapshot();
            foreach (var subscription in targets)
                subscription.Enqueue(Item.Next(value));
        }

        foreach (var subscription in targets)
            subscription.Drain();
    }

    /// <inheritdoc />
    public void OnError(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        Stop(Item.Failed(error), error);
    }

    /// <inheritdoc />
    public void OnCompleted() => Stop(Item.Completed, null);

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<T> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var subscription = new Subscription(this, observer);
        lock (gate)
        {
            if (hasLatest)
                subscription.Enqueue(Item.Next(latest));
            if (stopped)
                subscription.Enqueue(error is null ? Item.Completed : Item.Failed(error));
            else
            {
                subscription.Node = subscriptions.AddLast(subscription);
                snapshot = null;
            }
        }

        subscription.Drain();
        return subscription;
    }

    private void Stop(Item terminal, Exception? reason)
    {
        Subscription[] targets;
        lock (gate)
        {
            if (stopped)
                return;
            stopped = true;
            error = reason;
            targets = Snapshot();
            foreach (var subscription in targets)
            {
                subscription.Enqueue(terminal);
                subscription.Node = null;
            }

            subscriptions.Clear();
            snapshot = null;
        }

        foreach (var subscription in targets)
            subscription.Drain();
    }

    private Subscription[] Snapshot()
    {
        if (snapshot is not null)
            return snapshot;
        var copy = new Subscription[subscriptions.Count];
        subscriptions.CopyTo(copy, 0);
        return snapshot = copy;
    }

    private void Remove(Subscription subscription)
    {
        lock (gate)
        {
            if (subscription.Node is null)
                return;
            subscriptions.Remove(subscription.Node);
            subscription.Node = null;
            snapshot = null;
        }
    }

    private readonly record struct Item(int Kind, T Value, Exception? Fault)
    {
        public static Item Next(T value) => new(0, value, null);

        public static Item Failed(Exception error) => new(1, default!, error);

        public static readonly Item Completed = new(2, default!, null);
    }

    private sealed class Subscription(ReplayOneSubject<T> owner, IObserver<T> observer) : IDisposable
    {
        private readonly object queueGate = new();
        private Queue<Item>? queue;
        private bool draining;
        private int disposed;

        // Guarded by the owner's gate.
        public LinkedListNode<Subscription>? Node { get; set; }

        public void Enqueue(Item item)
        {
            lock (queueGate)
                (queue ??= new Queue<Item>(2)).Enqueue(item);
        }

        public void Drain()
        {
            lock (queueGate)
            {
                if (draining)
                    return; // the thread already draining this observer will reach the new item
                draining = true;
            }

            while (true)
            {
                Item item;
                lock (queueGate)
                {
                    if (queue is null || queue.Count == 0 || Volatile.Read(ref disposed) != 0)
                    {
                        queue?.Clear();
                        draining = false;
                        return;
                    }

                    item = queue.Dequeue();
                }

                try
                {
                    switch (item.Kind)
                    {
                        case 0:
                            observer.OnNext(item.Value);
                            break;
                        case 1:
                            observer.OnError(item.Fault!);
                            break;
                        default:
                            observer.OnCompleted();
                            break;
                    }
                }
                catch
                {
                    // An observer that throws must not leave this queue marked as draining forever: every
                    // later notification would then be enqueued and never delivered, in silence.
                    lock (queueGate)
                        draining = false;
                    throw;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            owner.Remove(this);
        }
    }
}
