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
/// <para><b>Shape.</b> Cold and reactive: <see cref="Run{T}(string, string, DateTimeOffset, Func{IObservable{T}})"/> queues on Subscribe, starts the write
/// when a slot is granted, and releases the slot when the write terminates or its subscriber leaves.
/// A grant that follows a release is scheduled on the task pool, never run inline on the releasing
/// write's thread: a store that answers synchronously would otherwise start the next write inside the
/// previous one's completion, and a flood would nest one stack frame per write. The caller's
/// <see cref="ExecutionContext"/> (its <c>AccessContext</c>) is carried to the write, as
/// <see cref="SerialWriteLane"/> does. Mesh-scoped (registered by <c>AddIoPools</c>), never static.</para>
///
/// <para>🚨 <b>A cap per SUBTREE as well as per partition</b> (MeshWeaver#9339, #9337, #9572,
/// MeshWeaver.Plugins#7879). The Postgres backend writes one SERIAL lane per top-level subtree of a
/// partition (<c>Hosting/Triage</c>, <c>Hosting/PlatformBuilds</c>, …; MeshWeaver.Plugins#6607), so
/// a write admitted here can still wait in its subtree's lane behind the writes ahead of it — and it
/// holds its partition slot all that time. With a partition cap alone, one hot subtree filled every
/// slot of the partition with writes queued one behind the other in a single lane, and every create
/// into a QUIET subtree of that partition waited here behind them until its cutoff refused it: the
/// partition-wide head-of-line block the per-subtree lane had removed, rebuilt one layer up (control,
/// 12-18: "8 writing, 162 waiting", 7,513 creates in 24 h withdrawn while queued in a lane, webhook
/// inbox creates refused while the triage threads' subtree was hot). A write therefore also needs a
/// slot of its SUBTREE (<see cref="LaneOf"/>, at most <see cref="InFlightPerSubtree"/>), and a slot
/// that frees goes to the FIRST waiter whose subtree has room — FIFO within a subtree, never a block
/// across subtrees. Admitting more than a couple of writes into one serial lane adds no throughput;
/// it only parks slots.</para>
/// </summary>
public sealed class CreateWriteAdmission
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Partition> _partitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly IScheduler _scheduler;

    /// <param name="inFlightPerPartition">How many writes of one partition may run at once; at least 1.</param>
    /// <param name="scheduler">Where grants after a release and the admission cutoffs run; the task pool by default.</param>
    public CreateWriteAdmission(int inFlightPerPartition, IScheduler? scheduler = null)
        : this(inFlightPerPartition, inFlightPerPartition, scheduler)
    {
    }

    /// <param name="inFlightPerPartition">How many writes of one partition may run at once; at least 1.</param>
    /// <param name="inFlightPerSubtree">
    /// How many writes of one subtree of a partition (<see cref="LaneOf"/>) may run at once; at least 1.
    /// A value at or above <paramref name="inFlightPerPartition"/> leaves only the partition cap.
    /// </param>
    /// <param name="scheduler">Where grants after a release and the admission cutoffs run; the task pool by default.</param>
    public CreateWriteAdmission(int inFlightPerPartition, int inFlightPerSubtree, IScheduler? scheduler = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inFlightPerPartition, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(inFlightPerSubtree, 1);
        InFlightPerPartition = inFlightPerPartition;
        InFlightPerSubtree = Math.Min(inFlightPerSubtree, inFlightPerPartition);
        _scheduler = scheduler ?? TaskPoolScheduler.Default;
    }

    /// <summary>How many writes of one partition may run at once.</summary>
    public int InFlightPerPartition { get; }

    /// <summary>How many writes of one subtree of a partition (<see cref="LaneOf"/>) may run at once.</summary>
    public int InFlightPerSubtree { get; }

    /// <summary>The partition a node path writes to: its first segment.</summary>
    /// <param name="path">The node path.</param>
    public static string PartitionOf(string path)
    {
        var trimmed = path.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        return slash < 0 ? trimmed : trimmed[..slash];
    }

    /// <summary>
    /// The subtree a node path writes to within its partition: its second segment (<c>Triage</c> for
    /// <c>Hosting/Triage/_Thread/x</c>), or the empty string for the partition root — the unit the
    /// Postgres backend gives a serial write lane of its own (MeshWeaver.Plugins#6607).
    /// </summary>
    /// <param name="path">The node path.</param>
    public static string LaneOf(string path)
    {
        var trimmed = path.Trim('/');
        var first = trimmed.IndexOf('/');
        if (first < 0)
            return "";
        var rest = trimmed[(first + 1)..];
        var second = rest.IndexOf('/');
        return second < 0 ? rest : rest[..second];
    }

    /// <summary>A point-in-time reading of one subtree of a partition: its writes running.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="lane">The subtree (<see cref="LaneOf"/>).</param>
    public int ReadLane(string partition, string lane)
    {
        lock (_sync)
            return _partitions.TryGetValue(partition, out var p) ? p.InFlightOf(lane) : 0;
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
        => Run(partition, null, admitBy, write);

    /// <summary>
    /// Runs <paramref name="write"/> once a slot of <paramref name="partition"/> AND of its subtree
    /// <paramref name="lane"/> is granted, and holds both until the write first answers, terminates, or
    /// the subscription is disposed. Cold.
    /// </summary>
    /// <typeparam name="T">The write's result.</typeparam>
    /// <param name="partition">The partition the write goes to (<see cref="PartitionOf"/>).</param>
    /// <param name="lane">
    /// The subtree of the partition the write goes to (<see cref="LaneOf"/>); <c>null</c> counts the
    /// write against the partition cap only.
    /// </param>
    /// <param name="admitBy">
    /// The last moment the write may START. Not admitted by then, it never starts: the result faults
    /// with <see cref="CreateWriteNotAdmittedException"/>, and nothing of it has reached the store.
    /// </param>
    /// <param name="write">The cold write; invoked once, when the slot is granted.</param>
    /// <returns>The write's own notifications, or the admission refusal.</returns>
    public IObservable<T> Run<T>(string partition, string? lane, DateTimeOffset admitBy, Func<IObservable<T>> write)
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
                    ReleaseSlot(partition, lane);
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

            var waiter = new Waiter(Start, lane);
            bool admitted;
            lock (_sync)
            {
                var p = PartitionFor(partition);
                // Invariant: no waiter is ever left in the queue while both its partition and its
                // subtree have room (ReleaseSlot grants the first such one under this lock), so a
                // write that finds room in both may start without overtaking anyone it could follow.
                admitted = HasRoom(p, lane);
                if (admitted)
                    p.Take(lane);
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
                        RunIn(context, () => observer.OnError(new CreateWriteNotAdmittedException(partition, InFlightPerPartition, lane ?? "", lane is null ? 0 : InFlightPerSubtree)));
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

    private bool HasRoom(Partition p, string? lane)
        => p.InFlight < InFlightPerPartition && (lane is null || p.InFlightOf(lane) < InFlightPerSubtree);

    private void ReleaseSlot(string partition, string? lane)
    {
        Waiter? next = null;
        lock (_sync)
        {
            if (!_partitions.TryGetValue(partition, out var p))
                return;
            p.Give(lane);
            // The freed slot goes to the FIRST waiter whose subtree has room — in order within a
            // subtree, and a waiter whose subtree is full never blocks one behind it in another.
            for (var node = p.Waiting.First; node is not null; node = node.Next)
            {
                if (!HasRoom(p, node.Value.Lane))
                    continue;
                p.Waiting.Remove(node);
                p.Take(node.Value.Lane);
                next = node.Value;
                break;
            }
            RemoveIfIdle(partition, p);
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
        private readonly Dictionary<string, int> _lanes = new(StringComparer.OrdinalIgnoreCase);

        public int InFlightOf(string lane) => _lanes.GetValueOrDefault(lane);

        public void Take(string? lane)
        {
            InFlight++;
            if (lane is not null)
                _lanes[lane] = InFlightOf(lane) + 1;
        }

        public void Give(string? lane)
        {
            InFlight--;
            if (lane is null)
                return;
            var left = InFlightOf(lane) - 1;
            if (left > 0)
                _lanes[lane] = left;
            else
                _lanes.Remove(lane);
        }
    }

    private sealed class Waiter(Action grant, string? lane)
    {
        public Action Grant { get; } = grant;
        public string? Lane { get; } = lane;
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
/// <param name="lane">The subtree the write went to (<see cref="CreateWriteAdmission.LaneOf"/>); empty for the partition root.</param>
/// <param name="inFlightPerSubtree">How many writes one subtree admits at once; 0 when the write named no subtree.</param>
public sealed class CreateWriteNotAdmittedException(string partition, int inFlight, string lane = "", int inFlightPerSubtree = 0)
    : Exception($"The write stage of partition '{partition}'"
        + (string.IsNullOrEmpty(lane) ? "" : $" (subtree '{lane}')")
        + $" stayed saturated ({inFlight} writes in flight per partition"
        + (inFlightPerSubtree > 0 ? $", {inFlightPerSubtree} per subtree" : "")
        + ", and more waiting ahead of this one), so this write never started")
{
    /// <summary>The partition whose write slots were taken.</summary>
    public string Partition { get; } = partition;

    /// <summary>The subtree of the partition the write went to; empty for the partition root.</summary>
    public string Lane { get; } = lane;
}
