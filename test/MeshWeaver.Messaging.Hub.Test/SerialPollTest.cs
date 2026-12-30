using System;
using System.Collections.Generic;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using MeshWeaver.Fixture;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// <see cref="SerialPoll"/> never has two reads in flight (MeshWeaver.Plugins#7119). The control runs the
/// shape it replaces over the same slow read and does overlap, so the bound below is a reading.
/// </summary>
public class SerialPollTest
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    /// <summary>A read that outlasts the pause: what a loaded runner makes of a fast one.</summary>
    private sealed class SlowSource(IScheduler scheduler)
    {
        private int reads;
        private int active;

        public int Peak { get; private set; }

        public IObservable<int> Read() => Observable.Defer(() =>
        {
            var number = ++reads;
            Peak = Math.Max(Peak, ++active);
            return Observable.Timer(TimeSpan.FromMilliseconds(250), scheduler)
                .Select(_ => number)
                .Finally(() => active--);
        });
    }

    [Fact]
    public void AReadThatOutlastsThePause_IsNeverOverlapped()
    {
        var scheduler = new TestScheduler();
        var source = new SlowSource(scheduler);
        var seen = new List<int>();

        using (SerialPoll.Every(Pause, source.Read, scheduler).Subscribe(seen.Add))
            scheduler.AdvanceBy(TimeSpan.FromMilliseconds(1900).Ticks);

        string.Join(",", seen).Should().Be("1,2,3,4,5", "the first read ends at 250 ms and each later one 350 ms on: the pause and 250 ms of reading");
        source.Peak.Should().Be(1, "a read starts only after the one before it completed");
    }

    [Fact]
    public void Control_TheReplacedShape_OverlapsTheSameRead()
    {
        var scheduler = new TestScheduler();
        var source = new SlowSource(scheduler);

        using (Observable.Interval(Pause, scheduler).StartWith(0L).SelectMany(_ => source.Read()).Subscribe())
            scheduler.AdvanceBy(TimeSpan.FromSeconds(2).Ticks);

        source.Peak.Should().BeGreaterThan(1, "an interval starts a read on every tick");
    }

    [Fact]
    public void AfterTheSubscriptionEnds_NothingIsReadAgain()
    {
        var scheduler = new TestScheduler();
        var reads = 0;
        int? matched = null;

        using (SerialPoll.Every(Pause, () => Observable.Return(++reads), scheduler)
                   .Where(n => n == 3).Take(1).Subscribe(n => matched = n))
            scheduler.AdvanceBy(TimeSpan.FromSeconds(2).Ticks);

        matched.Should().Be(3);
        reads.Should().Be(3, "the poll stops with the match");
    }

    [Fact]
    public void AReadThatFails_EndsThePollWithItsError()
    {
        var scheduler = new TestScheduler();
        Exception? error = null;

        using (SerialPoll.Every(Pause, () => Observable.Throw<int>(new InvalidOperationException("refused")), scheduler)
                   .Subscribe(_ => { }, e => error = e))
            scheduler.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        error.Should().BeOfType<InvalidOperationException>("a failed read is reported, not retried in silence");
    }
}
