using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;

namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// The node-operations hub's ADMISSION to the create write stage: at most
/// <see cref="Services.MeshOperationOptions.CreateWritesInFlightPerPartition"/> creates of one
/// partition write at once, the rest wait in FIFO order, and a create that is not admitted by its
/// cutoff is told so — <see cref="CreateWriteNotAdmittedException"/> — before anything of it reached
/// the store (MeshWeaver#7464).
///
/// <para><b>Why the queue belongs here and not in the store.</b> A store writes a partition through a
/// serial lane, and a write queued in that lane looks exactly like a write that is running: when the
/// create's deadline passed, the only honest answer was "outcome unknown — read the target before
/// retrying". 7,875 of the 9,400 part-creates of one bulk import were answered that way. Queued
/// HERE, a create that never got its turn provably wrote nothing, so the answer is definite and a
/// caller can simply retry; the store's lane only ever holds the few writes that were admitted.</para>
///
/// <para><b>Shape.</b> Cold and reactive: <see cref="Run{T}"/> queues on Subscribe, starts the write
/// when a slot is granted, and releases the slot when the write terminates or its subscriber leaves.
/// A grant that follows a release is scheduled on the task pool, never run inline on the releasing
/// write's thread: a store that answers synchronously would otherwise start the next write inside the
/// previous one's completion, and a flood would nest one stack frame per write. The caller's
/// <see cref="ExecutionContext"/> (its <c>AccessContext</c>) is carried to the write, as
/// <see cref="SerialWriteLane"/> does. Mesh-scoped (registered by <c>AddIoPools</c>), never static.</para>
/// </summary>
public sealed class CreateWriteAdmission
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Partition> _partitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly IScheduler _scheduler;

    /// <param name="inFlightPerPartition">How many writes of one partition may run at once; at least 1.</param>
    /// <param name="scheduler">Where grants after a release and the admission cutoffs run; the task pool by default.</param>
    public CreateWriteAdmission(int inFlightPerPartition, IScheduler? scheduler = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inFlightPerPartition, 1);
        InFlightPerPartition = inFlightPerPartition;
        _scheduler = scheduler ?? TaskPoolScheduler.Default;
    }

    /// <summary>How many writes of one partition may run at once.</summary>
    public int InFlightPerPartition { get; }

    /// <summary>The partition a node path writes to: its first segment.</summary>
    /// <param name="path">The node path.</param>
    public static string PartitionOf(string path)
    {
        var trimmed = path.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        return slash < 0 ? trimmed : trimmed[..slash];
    }

    /// <summary>A point-in-time reading of one partition: writes running and creates waiting.</summary>
    /// <param name="partition">The partition.</param>
    public (int InFlight, int Waiting) Read(string partition)
    {
        lock (_sync)
            return _partitions.TryGetValue(partition, out var p) ? (p.InFlight, p.Waiting.Count) : (0, 0);
    }

    /// <summary>
    /// Runs <paramref name="write"/> once one of <paramref name="partition"/>'s slots is granted, and
    /// holds the slot until the write first answers, terminates, or the subscription is disposed. Cold.
    /// </summary>
    /// <typeparam name="T">The write's result.</typeparam>
    /// <param name="partition">The partition the write goes to (<see cref="PartitionOf"/>).</param>
    /// <param name="admitBy">
    /// The last moment the write may START. Not admitted by then, it never starts: the result faults
    /// with <see cref="CreateWriteNotAdmittedException"/>, and nothing of it has reached the store.
    /// </param>
    /// <param name="write">The cold write; invoked once, when the slot is granted.</param>
    /// <returns>The write's own notifications, or the admission refusal.</returns>
    public IObservable<T> Run<T>(string partition, DateTimeOffset admitBy, Func<IObservable<T>> write)
        => Observable.Create<T>(observer =>
        {
            var context = ExecutionContext.Capture();
            // 0 = waiting, 1 = started, 2 = over (refused or disposed before it started).
            var state = 0;
            var released = 0;
            var work = new SingleAssignmentDisposable();
            var cutoff = new SingleAssignmentDisposable();

            void Release()
            {
                if (Interlocked.Exchange(ref released, 1) == 0)
                    ReleaseSlot(partition);
            }

            // Called with a slot already taken on this write's behalf.
            void Start()
            {
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
                {
                    // Refused or abandoned in the moment the grant was on its way: give the slot back.
                    Release();
                    return;
                }
                cutoff.Dispose();
                RunIn(context, () =>
                {
                    IObservable<T> source;
                    try
                    {
                        source = write();
                    }
                    catch (Exception ex)
                    {
                        Release();
                        observer.OnError(ex);
                        return;
                    }
                    // The slot is given back at the write's FIRST notification — a create's write
                    // emits once, when it committed — so whatever the subscriber runs inside that
                    // emission (the create's post-creation leg) never holds a write slot. Finally
                    // covers a subscriber that leaves before the write answered.
                    work.Disposable = source
                        .Do(_ => Release(), _ => Release(), Release)
                        .Finally(Release)
                        .Subscribe(observer);
                });
            }

            var waiter = new Waiter(Start);
            bool admitted;
            lock (_sync)
            {
                var p = PartitionFor(partition);
                admitted = p.InFlight < InFlightPerPartition && p.Waiting.Count == 0;
                if (admitted)
                    p.InFlight++;
                else
                    waiter.Node = p.Waiting.AddLast(waiter);
            }

            if (admitted)
                Start();
            else
                cutoff.Disposable = _scheduler.Schedule(admitBy, () =>
                {
                    // Only a write still in the queue is refused; one whose grant already left the
                    // queue is starting and keeps its turn.
                    if (!Withdraw(partition, waiter))
                        return;
                    if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                        RunIn(context, () => observer.OnError(new CreateWriteNotAdmittedException(partition, InFlightPerPartition)));
                });

            return Disposable.Create(() =>
            {
                if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
                    Withdraw(partition, waiter);
                cutoff.Dispose();
                // A started write: disposing it runs Finally, which releases the slot.
                work.Dispose();
            });
        });

    private Partition PartitionFor(string partition)
    {
        if (!_partitions.TryGetValue(partition, out var p))
            _partitions[partition] = p = new Partition();
        return p;
    }

    /// <summary>Removes a waiter that is still queued; <c>false</c> when its grant already dequeued it.</summary>
    private bool Withdraw(string partition, Waiter waiter)
    {
        lock (_sync)
        {
            if (waiter.Node is not { List: not null } node || !_partitions.TryGetValue(partition, out var p))
                return false;
            p.Waiting.Remove(node);
            RemoveIfIdle(partition, p);
            return true;
        }
    }

    private void ReleaseSlot(string partition)
    {
        Waiter? next = null;
        lock (_sync)
        {
            if (!_partitions.TryGetValue(partition, out var p))
                return;
            if (p.Waiting.First is { } first)
            {
                // The slot passes straight to the next waiter: InFlight is unchanged.
                p.Waiting.RemoveFirst();
                next = first.Value;
            }
            else
            {
                p.InFlight--;
                RemoveIfIdle(partition, p);
            }
        }

        if (next is not null)
            _scheduler.Schedule(next.Grant);
    }

    private void RemoveIfIdle(string partition, Partition p)
    {
        if (p.InFlight == 0 && p.Waiting.Count == 0)
            _partitions.Remove(partition);
    }

    private static void RunIn(ExecutionContext? context, Action action)
    {
        if (context is null)
            action();
        else
            ExecutionContext.Run(context, static s => ((Action)s!)(), action);
    }

    private sealed class Partition
    {
        public int InFlight;
        public readonly LinkedList<Waiter> Waiting = new();
    }

    private sealed class Waiter(Action grant)
    {
        public Action Grant { get; } = grant;
        public LinkedListNode<Waiter>? Node { get; set; }
    }
}

/// <summary>
/// A create's write was not admitted to the write stage before its cutoff: the partition's write
/// slots stayed taken by earlier creates. The write never started, so NOTHING was written — a retry
/// is meaningful (MeshWeaver#7464).
/// </summary>
/// <param name="partition">The partition whose write slots were taken.</param>
/// <param name="inFlight">How many writes the partition admits at once.</param>
public sealed class CreateWriteNotAdmittedException(string partition, int inFlight)
    : Exception($"The write stage of partition '{partition}' stayed saturated ({inFlight} writes in flight and "
        + "more waiting ahead of this one), so this write never started")
{
    /// <summary>The partition whose write slots were taken.</summary>
    public string Partition { get; } = partition;
}
