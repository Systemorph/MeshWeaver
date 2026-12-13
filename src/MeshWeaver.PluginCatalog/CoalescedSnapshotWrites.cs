using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// A write channel for a node that is written as a FULL SNAPSHOT of in-memory state: at most one
/// write in flight, and at most ONE more owed behind it, however many changes arrive meanwhile
/// (MeshWeaver#7464).
///
/// <para><b>Why.</b> The registry reconcile ledger was written once per state change through a
/// <c>Concat</c>. Each write projects the state as it stands when the write STARTS, so every write
/// queued behind a running one wrote the same snapshot again. A publish wave delivers one
/// module-published wake-up per module (about 45), and each drained delivery marks the ledger, so a
/// wave queued about 45 identical writes of one node into the install-records partition's write
/// lane, beside the inbox creates of the same wave. On 2026-12-12 at 22:12Z on the public
/// instance an inbox create in that lane reached no verdict within 30 s and the next one was
/// withdrawn unwritten.</para>
///
/// <para><b>The rule.</b> <see cref="Signal"/> counts the change; only the change that finds the
/// channel idle starts a write. A write reads the count BEFORE it reads the state, and on finishing
/// subtracts what it read: anything left arrived after that read, and is owed exactly one more
/// write. A change made before the count was read is in the snapshot, because a caller mutates its
/// state before it signals. Nothing is dropped, and the number of writes is bounded by the number
/// of times the state changed while no write was running, plus one.</para>
///
/// <para>A failed write is reported to the failure callback and never stops the channel: the next
/// change writes again. What a write carries is the caller's: the registry reconcile ledger queues
/// MARKS and re-applies them to the live node, keeping them across a failed write (#7464 — several
/// replicas write that one node, so a projection of one replica's state is never written).</para>
/// </summary>
internal sealed class CoalescedSnapshotWrites : IDisposable
{
    private readonly Func<IObservable<Unit>> write;
    private readonly Action<Exception> onWriteFailed;
    private readonly ISubject<Unit> kick = Subject.Synchronize(new Subject<Unit>());
    private readonly IDisposable subscription;
    private int owed;
    private int disposed;

    /// <summary>Creates the channel; it is live from construction.</summary>
    /// <param name="write">Projects the current state and writes it. Cold: it reads the state when
    /// subscribed.</param>
    /// <param name="onWriteFailed">Receives a failed write; the channel keeps running.</param>
    /// <param name="onChannelFaulted">Receives a fault of the channel itself.</param>
    public CoalescedSnapshotWrites(
        Func<IObservable<Unit>> write,
        Action<Exception> onWriteFailed,
        Action<Exception> onChannelFaulted)
    {
        this.write = write;
        this.onWriteFailed = onWriteFailed;
        subscription = kick
            .Select(_ => Observable.Defer(WriteOnce))
            .Concat()
            .Subscribe(_ => { }, onChannelFaulted);
    }

    /// <summary>How many changes are counted and not yet covered by a finished write. Diagnostic
    /// and test reading only.</summary>
    internal int Owed => Volatile.Read(ref owed);

    /// <summary>Records that the state changed. Call AFTER mutating the state.</summary>
    public void Signal()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;
        if (Interlocked.Increment(ref owed) == 1)
            kick.OnNext(Unit.Default);
    }

    private IObservable<Unit> WriteOnce()
    {
        // Read the count BEFORE the write projects the state (see the type remarks).
        var covered = Volatile.Read(ref owed);
        // Deferred so a write factory that throws synchronously is an ordinary write failure caught
        // below, never a fault of the channel.
        return Observable.Defer(write)
            .LastOrDefaultAsync()
            .Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                onWriteFailed(ex);
                return Observable.Return(Unit.Default);
            })
            .Do(_ =>
            {
                if (Interlocked.Add(ref owed, -covered) > 0 && Volatile.Read(ref disposed) == 0)
                    kick.OnNext(Unit.Default);
            });
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
            subscription.Dispose();
    }
}
