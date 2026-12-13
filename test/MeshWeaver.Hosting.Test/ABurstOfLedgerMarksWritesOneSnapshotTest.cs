using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Systemorph/MeshWeaver#7464. The registry reconcile ledger is written as a full snapshot, and it
/// used to be written once PER mark through a <c>Concat</c>. A publish wave marks it once per
/// drained module-published delivery (about 45 per wave), so one wave queued about 45 identical
/// writes of one node into the install-records partition's write lane — the lane in which an inbox
/// create of the same wave reached no verdict within 30 s on the public instance.
///
/// <para>Asserted: while one write is held in flight, any number of marks owe exactly ONE more
/// write; that write sees the state of the last mark; a failed write does not stop the channel;
/// and no mark is lost when it races the end of a write. Negative control: with the pre-fix
/// per-signal <c>Concat</c> (one write queued per mark), the first case fails: a third write starts.</para>
/// </summary>
public class ABurstOfLedgerMarksWritesOneSnapshotTest
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    [Fact(Timeout = 30_000)]
    public async Task MarksDuringAWriteOweExactlyOneMoreWrite()
    {
        var state = 0;
        var seen = new List<int>();
        var held = new List<Subject<Unit>>();
        var gate = new object();
        using var channel = new CoalescedSnapshotWrites(
            () => Observable.Defer(() =>
            {
                var release = new Subject<Unit>();
                lock (gate)
                {
                    seen.Add(Volatile.Read(ref state));
                    held.Add(release);
                }
                return release.Take(1);
            }),
            ex => throw new Xunit.Sdk.XunitException("unexpected write failure: " + ex.Message),
            ex => throw new Xunit.Sdk.XunitException("channel faulted: " + ex.Message));

        Interlocked.Increment(ref state);
        channel.Signal();
        await WaitFor(() => Count(held, gate) == 1);
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        // The burst: 50 marks while the first write is still in flight.
        for (var i = 0; i < 50; i++)
        {
            Interlocked.Increment(ref state);
            channel.Signal();
        }
        Assert.Equal(1, Count(held, gate));

        Release(held, gate, 0);
        await WaitFor(() => Count(held, gate) == 2);
        Release(held, gate, 1);
        await WaitFor(() => channel.Owed == 0);

        lock (gate)
        {
            Assert.Equal(2, seen.Count);
            Assert.Equal(1, seen[0]);
            Assert.Equal(51, seen[1]);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task AFailedWriteDoesNotStopTheChannel()
    {
        var ct = TestContext.Current.CancellationToken;
        ct.ThrowIfCancellationRequested();
        var writes = 0;
        var failures = 0;
        using var channel = new CoalescedSnapshotWrites(
            () => Observable.Defer(() => Interlocked.Increment(ref writes) == 1
                ? Observable.Throw<Unit>(new InvalidOperationException("store refused"))
                : Observable.Return(Unit.Default)),
            _ => Interlocked.Increment(ref failures),
            ex => throw new Xunit.Sdk.XunitException("channel faulted: " + ex.Message));

        channel.Signal();
        await WaitFor(() => Volatile.Read(ref failures) == 1 && channel.Owed == 0);
        channel.Signal();
        await WaitFor(() => Volatile.Read(ref writes) == 2 && channel.Owed == 0);
        Assert.Equal(1, Volatile.Read(ref failures));
    }

    [Fact(Timeout = 30_000)]
    public async Task AWriteThatThrowsSynchronouslyDoesNotStopTheChannel()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writes = 0;
        var failures = 0;
        var faults = 0;
        using var channel = new CoalescedSnapshotWrites(
            () => Interlocked.Increment(ref writes) == 1
                ? throw new InvalidOperationException("projection threw")
                : Observable.Return(Unit.Default),
            _ => Interlocked.Increment(ref failures),
            _ => Interlocked.Increment(ref faults));

        channel.Signal();
        await WaitFor(() => Volatile.Read(ref failures) == 1 && channel.Owed == 0);
        channel.Signal();
        await WaitFor(() => Volatile.Read(ref writes) == 2 && channel.Owed == 0);
        Assert.Equal(0, Volatile.Read(ref faults));
    }

    [Fact(Timeout = 60_000)]
    public async Task NoMarkIsLostWhenItRacesTheEndOfAWrite()
    {
        var state = 0;
        var lastWritten = -1;
        using var channel = new CoalescedSnapshotWrites(
            () => Observable.Defer(() =>
            {
                var snapshot = Volatile.Read(ref state);
                return Observable.Start(() => Volatile.Write(ref lastWritten, snapshot));
            }),
            ex => throw new Xunit.Sdk.XunitException("unexpected write failure: " + ex.Message),
            ex => throw new Xunit.Sdk.XunitException("channel faulted: " + ex.Message));

        var marks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
            {
                Interlocked.Increment(ref state);
                channel.Signal();
            }
        })).ToArray();
        await Task.WhenAll(marks).WaitAsync(TestContext.Current.CancellationToken);

        await WaitFor(() => channel.Owed == 0);
        Assert.Equal(2000, Volatile.Read(ref lastWritten));
    }

    private static int Count(List<Subject<Unit>> held, object gate)
    {
        lock (gate)
            return held.Count;
    }

    private static void Release(List<Subject<Unit>> held, object gate, int index)
    {
        Subject<Unit> release;
        lock (gate)
            release = held[index];
        release.OnNext(Unit.Default);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Budget;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("condition not reached within " + Budget);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
