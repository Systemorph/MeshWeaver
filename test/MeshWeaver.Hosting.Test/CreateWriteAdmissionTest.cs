using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh.Threading;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The contract of <see cref="CreateWriteAdmission"/> (MeshWeaver#7464), on a virtual clock: a
/// partition admits at most its cap, in FIFO order; a write not admitted by its cutoff is refused and
/// never invoked; a subscriber that leaves while queued takes no slot; the slot is given back at the
/// write's first answer; and one partition's queue never holds back another's.
/// </summary>
public class CreateWriteAdmissionTest
{
    private readonly TestScheduler _clock = new();

    private DateTimeOffset At(int seconds) => new DateTimeOffset(_clock.Now.UtcDateTime, TimeSpan.Zero).AddSeconds(seconds);

    [Fact]
    public void APartition_AdmitsItsCap_InOrder_AndPassesASlotOnAtTheFirstAnswer()
    {
        var gate = new CreateWriteAdmission(2, _clock);
        var writes = new List<Subject<int>>();
        var started = new List<int>();
        var results = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            var id = i;
            var write = new Subject<int>();
            writes.Add(write);
            gate.Run("P", At(30), () =>
            {
                started.Add(id);
                return write;
            }).Subscribe(results.Add);
        }

        started.Should().Equal([0, 1], "only the cap starts");
        gate.Read("P").Should().Be((2, 2));

        // The first answer gives the slot back, even though the write has not completed.
        writes[0].OnNext(10);
        _clock.AdvanceBy(1);
        started.Should().Equal([0, 1, 2], "the next waiter, in order, takes the slot");
        results.Should().Equal([10]);

        writes[1].OnNext(11);
        writes[1].OnCompleted();
        _clock.AdvanceBy(1);
        started.Should().Equal([0, 1, 2, 3]);
        gate.Read("P").Should().Be((2, 0));
    }

    [Fact]
    public void AWriteNotAdmittedByItsCutoff_IsRefused_AndNeverInvoked()
    {
        var gate = new CreateWriteAdmission(1, _clock);
        var head = new Subject<int>();
        gate.Run("P", At(30), () => head).Subscribe(_ => { });

        var invoked = false;
        Exception? refusal = null;
        gate.Run("P", At(5), () =>
        {
            invoked = true;
            return Observable.Return(1);
        }).Subscribe(_ => { }, ex => refusal = ex);

        _clock.AdvanceTo(TimeSpan.FromSeconds(6).Ticks);
        refusal.Should().BeOfType<CreateWriteNotAdmittedException>();
        gate.Read("P").Should().Be((1, 0), "the refused write left the queue");

        head.OnNext(1);
        _clock.AdvanceBy(1);
        invoked.Should().BeFalse("a refused write never starts, so nothing of it was written");
        gate.Read("P").Should().Be((0, 0));
    }

    [Fact]
    public void ASubscriberThatLeavesWhileQueued_TakesNoSlot()
    {
        var gate = new CreateWriteAdmission(1, _clock);
        var head = new Subject<int>();
        gate.Run("P", At(30), () => head).Subscribe(_ => { });

        var invoked = false;
        var leaving = gate.Run("P", At(30), () =>
        {
            invoked = true;
            return Observable.Never<int>();
        }).Subscribe(_ => { });
        var thirdStarted = false;
        gate.Run("P", At(30), () =>
        {
            thirdStarted = true;
            return Observable.Return(3);
        }).Subscribe(_ => { });

        leaving.Dispose();
        head.OnCompleted();
        _clock.AdvanceBy(1);

        invoked.Should().BeFalse();
        thirdStarted.Should().BeTrue("the slot skips the write whose subscriber left");
        gate.Read("P").Should().Be((0, 0));
    }

    [Fact]
    public void OnePartitionsQueue_NeverHoldsBackAnother()
    {
        var gate = new CreateWriteAdmission(1, _clock);
        gate.Run("Hot", At(30), () => Observable.Never<int>()).Subscribe(_ => { });
        gate.Run("Hot", At(30), () => Observable.Never<int>()).Subscribe(_ => { });

        var otherStarted = false;
        gate.Run("Other", At(30), () =>
        {
            otherStarted = true;
            return Observable.Return(1);
        }).Subscribe(_ => { });

        otherStarted.Should().BeTrue();
    }

    [Fact]
    public void PartitionOf_IsTheFirstSegment()
    {
        CreateWriteAdmission.PartitionOf("Space/content/_Documents/a.zip/_DocumentPart/000001").Should().Be("Space");
        CreateWriteAdmission.PartitionOf("/Space/x").Should().Be("Space");
        CreateWriteAdmission.PartitionOf("Space").Should().Be("Space");
    }
}
