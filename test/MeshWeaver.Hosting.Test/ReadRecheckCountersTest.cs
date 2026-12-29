using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using MeshWeaver.Hosting;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The counters beside the <c>[POOLPAUSE]</c> line (MeshWeaver#5388): they must attribute what they count
/// to its cause, and must not change the re-check they measure.
/// </summary>
public class ReadRecheckCountersTest
{
    [Fact]
    public void WhatARepeatQueues_IsCountedApart()
    {
        var counters = new ReadRecheckCounters();

        counters.Snapshot(repeated: false, counters.OnSnapshotSignal);
        counters.Snapshot(repeated: true, () =>
        {
            counters.OnSnapshotSignal();
            counters.OnSnapshotSignal();
        });
        counters.OnSnapshotSignal();

        counters.Snapshots.Should().Be(2);
        counters.RepeatedSnapshots.Should().Be(1);
        counters.QueuedBySnapshot.Should().Be(4);
        counters.QueuedByRepeat.Should().Be(2);
    }

    /// <summary>The time a reader takes over its answer is the reader's, not the check's.</summary>
    [Fact]
    public void TheClock_StopsAtTheAnswer()
    {
        var counters = new ReadRecheckCounters();
        var inReader = TimeSpan.FromMilliseconds(400);

        using var subscription = Observable.Return(1).MeasuredBy(counters).Subscribe(_ => Thread.Sleep(inReader));

        counters.Ran.Should().Be(1);
        counters.Busy.Should().BeLessThan(inReader);
    }

    /// <summary>A late answer holds no thread, so the wait for it is not counted, but the answer still arrives.</summary>
    [Fact]
    public void ALateAnswer_IsDelivered_AndItsWaitIsNotCounted()
    {
        var counters = new ReadRecheckCounters();
        counters.QueuedOnOpen();
        var answer = new Subject<int>();
        var received = new List<int>();
        var completed = false;

        using var subscription = answer.MeasuredBy(counters).Subscribe(received.Add, () => completed = true);
        var atSubscribe = counters.Busy;
        answer.OnNext(5);
        answer.OnCompleted();

        received.Should().Equal(5);
        completed.Should().BeTrue();
        counters.Busy.Should().Be(atSubscribe);
        counters.Render().Should().Contain("ran=1 answeredLater=1");
    }

    [Fact]
    public void AFault_AndADisposal_PassThrough()
    {
        var counters = new ReadRecheckCounters();
        Exception? fault = null;
        using var faulted = Observable.Throw<int>(new InvalidOperationException("check"))
            .MeasuredBy(counters).Subscribe(_ => { }, ex => fault = ex);
        fault.Should().BeOfType<InvalidOperationException>();

        var source = new Subject<int>();
        source.MeasuredBy(counters).Subscribe(_ => { }).Dispose();
        source.HasObservers.Should().BeFalse("ending the read must end its check");
    }

    /// <summary>Counting a signal runs on the thread that commits a permission change, so it must cost it nothing.</summary>
    [Fact]
    public void CountingASignal_AllocatesNothing()
    {
        var counters = new ReadRecheckCounters();
        Action announce = counters.OnSnapshotSignal;
        for (var i = 0; i < 1_000; i++)
            counters.Snapshot(repeated: true, announce);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            counters.Snapshot(repeated: true, announce);
            counters.OnCommitSignal();
        }

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().Be(0);
    }

    [Fact]
    public void NothingFollowed_PrintsNothing() => new ReadRecheckCounters().Render().Should().BeEmpty();
}
