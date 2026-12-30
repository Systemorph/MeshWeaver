using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// 🚨 <b>Attaching to or detaching from a widely shared subject must not cost O(observers).</b>
/// <see cref="LatestValueSubject{T}"/> and <see cref="OneShotSignal"/> replace Rx's <c>ReplaySubject(1)</c>,
/// <c>AsyncSubject</c> and <c>Subject</c> on the query-cache chains, whose copy-on-write observer arrays made
/// every subscribe and dispose allocate an array the size of all the other readers (MeshWeaver#8869,
/// MeshWeaver#8867): on 2026-12-15 those three array types were 64–88 % of the sampled allocation on both
/// production portals and drove the replicas into a GC storm.
///
/// <para><b>How it is pinned.</b> The allocation of one subscribe+dispose is measured with
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/> while 100 and while 20,000 other observers are attached:
/// the cost must not grow with the crowd. The NEGATIVE CONTROL measures Rx's <c>ReplaySubject</c> the same way
/// and must show the growth, so a green run cannot come from a measurement that measured nothing. The
/// semantics arms pin what the query cache relies on: the latest value is replayed, order per observer is
/// kept under reentrancy and under concurrent subscribe/emit, a terminal is replayed to late subscribers, and
/// a disposed observer hears nothing more.</para>
/// </summary>
public class ScalableSubjectsTest(ITestOutputHelper output)
{
    private const int Cycles = 200;

    private static long BytesPerCycle(Func<IObserver<int>, IDisposable> subscribe)
    {
        var observer = Observer.Create<int>(_ => { });
        // Warm up: first-call JIT and lazily allocated internals are not the subject.
        for (var i = 0; i < 20; i++)
            subscribe(observer).Dispose();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Cycles; i++)
            subscribe(observer).Dispose();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / Cycles;
    }

    private static List<IDisposable> Crowd(Func<IObserver<int>, IDisposable> subscribe, int count)
        => Enumerable.Range(0, count).Select(_ => subscribe(Observer.Create<int>(_ => { }))).ToList();

    [Fact]
    public void LatestValueSubject_SubscribeAndDispose_DoNotGrowWithTheNumberOfObservers()
    {
        var small = new LatestValueSubject<int>();
        small.OnNext(1);
        var smallCrowd = Crowd(small.Subscribe, 100);
        var large = new LatestValueSubject<int>();
        large.OnNext(1);
        var largeCrowd = Crowd(large.Subscribe, 20_000);

        var atSmall = BytesPerCycle(small.Subscribe);
        var atLarge = BytesPerCycle(large.Subscribe);
        output.WriteLine($"LatestValueSubject: {atSmall} B/cycle at 100 observers, {atLarge} B/cycle at 20,000");

        atLarge.Should().BeLessThan(2_048,
            $"one subscribe+dispose with 20,000 other observers attached allocated {atLarge} bytes; it must not "
            + "copy the other observers");
        atLarge.Should().BeLessThan(Math.Max(atSmall, 256) * 3,
            $"the cost must not grow with the crowd: {atSmall} bytes at 100 observers, {atLarge} at 20,000");
        large.ObserverCount.Should().Be(20_000, "the measured cycles detach what they attach");

        smallCrowd.ForEach(d => d.Dispose());
        largeCrowd.ForEach(d => d.Dispose());
        large.ObserverCount.Should().Be(0);
    }

    [Fact]
    public void NegativeControl_RxReplaySubject_SubscribeAndDispose_GrowWithTheNumberOfObservers()
    {
        var large = new ReplaySubject<int>(1);
        large.OnNext(1);
        var crowd = Crowd(large.Subscribe, 20_000);

        var atLarge = BytesPerCycle(large.Subscribe);
        output.WriteLine($"Rx ReplaySubject: {atLarge} B/cycle at 20,000 observers");

        atLarge.Should().BeGreaterThan(100_000,
            $"CONTROL: Rx's ReplaySubject copies its observer array on subscribe and on dispose, so with 20,000 "
            + $"observers one cycle allocates well over 100 KB (measured {atLarge}); a smaller number means the "
            + "measurement above measures nothing");
        crowd.ForEach(d => d.Dispose());
    }

    [Fact]
    public void OneShotSignal_SubscribeAndDispose_DoNotGrowWithTheNumberOfObservers()
    {
        var small = new OneShotSignal();
        var smallCrowd = Enumerable.Range(0, 100).Select(_ => small.Subscribe(Observer.Create<Unit>(_ => { }))).ToList();
        var large = new OneShotSignal();
        var largeCrowd = Enumerable.Range(0, 20_000).Select(_ => large.Subscribe(Observer.Create<Unit>(_ => { }))).ToList();
        var unit = Observer.Create<Unit>(_ => { });

        long Measure(OneShotSignal signal)
        {
            for (var i = 0; i < 20; i++)
                signal.Subscribe(unit).Dispose();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Cycles; i++)
                signal.Subscribe(unit).Dispose();
            return (GC.GetAllocatedBytesForCurrentThread() - before) / Cycles;
        }

        var atSmall = Measure(small);
        var atLarge = Measure(large);
        output.WriteLine($"OneShotSignal: {atSmall} B/cycle at 100 observers, {atLarge} B/cycle at 20,000");

        atLarge.Should().BeLessThan(1_024, $"one cycle allocated {atLarge} bytes with 20,000 observers attached");
        atLarge.Should().BeLessThan(Math.Max(atSmall, 128) * 3,
            $"the cost must not grow with the crowd: {atSmall} bytes at 100 observers, {atLarge} at 20,000");
        smallCrowd.ForEach(d => d.Dispose());
        largeCrowd.ForEach(d => d.Dispose());
    }

    [Fact]
    public void LatestValueSubject_ReplaysTheLatestValue_ThenLiveValues_ThenTheTerminal()
    {
        var subject = new LatestValueSubject<int>();
        var early = new List<Notification<int>>();
        subject.Materialize().Subscribe(early.Add);
        subject.OnNext(1);
        subject.OnNext(2);

        var late = new List<Notification<int>>();
        subject.Materialize().Subscribe(late.Add);
        subject.OnNext(3);
        subject.OnCompleted();
        subject.OnNext(4); // after the terminal: ignored

        early.Should().Equal(
            Notification.CreateOnNext(1), Notification.CreateOnNext(2), Notification.CreateOnNext(3),
            Notification.CreateOnCompleted<int>());
        late.Should().Equal(
            Notification.CreateOnNext(2), Notification.CreateOnNext(3), Notification.CreateOnCompleted<int>());

        var afterTerminal = new List<Notification<int>>();
        subject.Materialize().Subscribe(afterTerminal.Add);
        afterTerminal.Should().Equal(Notification.CreateOnNext(3), Notification.CreateOnCompleted<int>());
        subject.ObserverCount.Should().Be(0, "a terminated subject holds no observers");
    }

    [Fact]
    public void LatestValueSubject_ReplaysAnError_ToLateSubscribers()
    {
        var subject = new LatestValueSubject<int>();
        var boom = new InvalidOperationException("boom");
        subject.OnNext(7);
        subject.OnError(boom);

        var late = new List<Notification<int>>();
        subject.Materialize().Subscribe(late.Add);

        late.Should().Equal(Notification.CreateOnNext(7), Notification.CreateOnError<int>(boom));
    }

    [Fact]
    public void LatestValueSubject_ADisposedObserver_HearsNothingMore()
    {
        var subject = new LatestValueSubject<int>();
        var seen = new List<int>();
        var subscription = subject.Subscribe(seen.Add);
        subject.OnNext(1);
        subscription.Dispose();
        subject.OnNext(2);

        seen.Should().Equal(1);
        subject.ObserverCount.Should().Be(0);
    }

    [Fact]
    public void LatestValueSubject_AReentrantEmission_IsQueuedNotNested()
    {
        var subject = new LatestValueSubject<int>();
        var seen = new List<string>();
        subject.Subscribe(v =>
        {
            seen.Add($"begin {v}");
            if (v == 1)
                subject.OnNext(2);
            seen.Add($"end {v}");
        });

        subject.OnNext(1);

        seen.Should().Equal("begin 1", "end 1", "begin 2", "end 2");
    }

    [Fact]
    public async Task LatestValueSubject_UnderConcurrentSubscribeAndEmit_EveryObserverSeesAnOrderedSuffix()
    {
        const int last = 2_000;
        var subject = new LatestValueSubject<int>();
        var sequences = new List<List<int>>();
        var emitter = Task.Run(() =>
        {
            for (var i = 0; i <= last; i++)
                subject.OnNext(i);
        }, TestContext.Current.CancellationToken);
        var subscribers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var k = 0; k < 50; k++)
            {
                var seen = new List<int>();
                lock (sequences)
                    sequences.Add(seen);
                subject.Subscribe(v =>
                {
                    lock (seen)
                        seen.Add(v);
                });
                Thread.Yield();
            }
        }, TestContext.Current.CancellationToken)).ToArray();
        await Task.WhenAll([emitter, .. subscribers]);

        sequences.Should().HaveCount(400);
        foreach (var seen in sequences)
        {
            List<int> copy;
            lock (seen)
                copy = [.. seen];
            copy.Should().NotBeEmpty("every subscriber receives at least the latest value");
            copy.Should().BeInAscendingOrder("values reach each observer in emission order, the replay first");
            copy.Distinct().Should().HaveCount(copy.Count, "no value is delivered twice");
            copy[^1].Should().Be(last, "every observer ends on the last value");
        }
    }

    [Fact]
    public void OneShotSignal_Complete_TellsAttachedAndLateObservers_Once()
    {
        var signal = new OneShotSignal();
        var early = new List<Notification<Unit>>();
        signal.Materialize().Subscribe(early.Add);
        var dropped = new List<Notification<Unit>>();
        signal.Materialize().Subscribe(dropped.Add).Dispose();

        signal.Complete().Should().BeTrue();
        signal.Complete().Should().BeFalse("a one-shot signal fires once");
        var late = new List<Notification<Unit>>();
        signal.Materialize().Subscribe(late.Add);

        var fired = new[] { Notification.CreateOnNext(Unit.Default), Notification.CreateOnCompleted<Unit>() };
        early.Should().Equal(fired);
        late.Should().Equal(fired);
        dropped.Should().BeEmpty("a disposed observer is not told");
        signal.ObserverCount.Should().Be(0);
    }

    [Fact]
    public void OneShotSignal_Fail_DeliversTheError_AndEndsATakeUntil()
    {
        var signal = new OneShotSignal();
        var source = new Subject<int>();
        var seen = new List<Notification<int>>();
        source.TakeUntil(signal).Materialize().Subscribe(seen.Add);
        var boom = new ObjectDisposedException("owner");

        source.OnNext(1);
        signal.Fail(boom).Should().BeTrue();
        source.OnNext(2);

        seen.Should().Equal(Notification.CreateOnNext(1), Notification.CreateOnError<int>(boom));
        var late = new List<Notification<Unit>>();
        signal.Materialize().Subscribe(late.Add);
        late.Should().Equal(Notification.CreateOnError<Unit>(boom));
    }

    [Fact]
    public void LatestValueSubject_AnObserverThatThrows_DoesNotKeepTheTerminalFromTheOthers()
    {
        var subject = new LatestValueSubject<int>();
        var boom = new InvalidOperationException("observer fault");
        subject.Subscribe(_ => { }, _ => { }, () => throw boom);
        var completed = 0;
        subject.Subscribe(_ => { }, () => completed++);

        var thrown = Record.Exception(subject.OnCompleted);

        thrown.Should().BeSameAs(boom, "the first observer fault reaches the emitter, as in Rx");
        completed.Should().Be(1, "the observer after the faulting one still receives the terminal");
    }

    [Fact]
    public void OneShotSignal_AnObserverThatThrows_DoesNotKeepTheSignalFromTheOthers()
    {
        var signal = new OneShotSignal();
        var boom = new InvalidOperationException("observer fault");
        signal.Subscribe(_ => { }, _ => throw boom);
        var released = 0;
        signal.Subscribe(_ => { }, _ => released++);

        var thrown = Record.Exception(() => signal.Fail(new ObjectDisposedException("owner")));

        thrown.Should().BeSameAs(boom);
        released.Should().Be(1, "every observer is told, so every TakeUntil tears down");
    }

    [Fact]
    public void LatestValueSubject_AnEmissionAfterChurn_CopiesTheObserversAtMostOnce()
    {
        const int crowdSize = 20_000;
        var subject = new LatestValueSubject<int>();
        var crowd = Crowd(subject.Subscribe, crowdSize);
        subject.OnNext(0); // every slot's queue has grown once; steady state from here
        var observer = Observer.Create<int>(_ => { });

        long ChurnThenEmit(int reads, int value)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < reads; i++)
                subject.Subscribe(observer).Dispose();
            subject.OnNext(value);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        ChurnThenEmit(10, 1); // warm-up
        // The lowest of several runs (WritingTests, "An allocation budget is read as the lowest of several
        // runs"): while other threads allocate, one reading can be up to 8 KB too high. A quiet emission is 24 B
        // and read 8,200 B in CI (#10486). Every run repeats the whole sequence, so an emission that copies
        // the observers does so in each of them.
        long oneRead = long.MaxValue, manyReads = long.MaxValue, quiet = long.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            oneRead = Math.Min(oneRead, ChurnThenEmit(1, 2));
            manyReads = Math.Min(manyReads, ChurnThenEmit(1_000, 3));
            quiet = Math.Min(quiet, ChurnThenEmit(0, 4));
        }

        output.WriteLine($"emission at {crowdSize} observers: {quiet} B quiet, {oneRead} B after 1 read, {manyReads} B after 1,000 reads");

        var oneSnapshot = crowdSize * IntPtr.Size;
        oneRead.Should().BeLessThan(oneSnapshot * 2,
            "an emission after churn rebuilds the observer snapshot once — Rx's ReplaySubject copied the list "
            + "twice for EVERY read instead");
        manyReads.Should().BeLessThan(oneSnapshot * 2 + 1_000 * 512,
            "1,000 reads before an emission still cost one snapshot, not one per read");
        quiet.Should().BeLessThan(4_096, "a quiet chain emits without copying its observers");
        crowd.ForEach(d => d.Dispose());
    }
}
