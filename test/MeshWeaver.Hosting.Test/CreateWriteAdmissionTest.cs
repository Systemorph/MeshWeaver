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

    /// <summary>
    /// 🚨 MeshWeaver#9339: one hot subtree of a partition — writes queued one behind the other in its
    /// serial store lane — must not take every slot of the partition. Before the subtree cap all eight
    /// went to the hot subtree and a create into a quiet subtree waited behind them until refused.
    /// </summary>
    [Fact]
    public void AHotSubtree_TakesOnlyItsShare_AndAQuietSubtreeIsAdmittedAtOnce()
    {
        var gate = new CreateWriteAdmission(8, 2, _clock);
        var hotStarted = 0;
        for (var i = 0; i < 10; i++)
            gate.Run("Hosting", "Triage", At(25), () =>
            {
                hotStarted++;
                return Observable.Never<int>();
            }).Subscribe(_ => { }, ex => ex.Should().BeOfType<CreateWriteNotAdmittedException>());

        hotStarted.Should().Be(2, "a subtree holds at most its share of the partition's slots");
        gate.ReadLane("Hosting", "Triage").Should().Be(2);
        gate.Read("Hosting").Should().Be((2, 8));

        var inboxStarted = false;
        Exception? refusal = null;
        gate.Run("Hosting", "PlatformBuilds", At(25), () =>
        {
            inboxStarted = true;
            return Observable.Return(1);
        }).Subscribe(_ => { }, ex => refusal = ex);

        inboxStarted.Should().BeTrue("a quiet subtree is not queued behind a hot one");
        refusal.Should().BeNull();

        // The hot subtree's waiters are still refused at their cutoff — with a definite answer that
        // names the subtree and the cap that bound it.
        var refusals = new List<Exception>();
        gate.Run("Hosting", "Triage", At(25), () => Observable.Never<int>()).Subscribe(_ => { }, refusals.Add);
        _clock.AdvanceTo(TimeSpan.FromSeconds(26).Ticks);
        gate.Read("Hosting").Should().Be((2, 0));
        refusals.Should().ContainSingle().Which.Message.Should()
            .Contain("subtree 'Triage'").And.Contain("2 per subtree").And.Contain("stayed saturated");
    }

    [Fact]
    public void AFreedSlot_GoesToTheFirstWaiterWhoseSubtreeHasRoom_InOrderWithinASubtree()
    {
        var gate = new CreateWriteAdmission(2, 1, _clock);
        var started = new List<string>();
        var writes = new Dictionary<string, Subject<int>>();
        void Enqueue(string lane, string id)
        {
            var write = new Subject<int>();
            writes[id] = write;
            gate.Run("P", lane, At(30), () =>
            {
                started.Add(id);
                return write;
            }).Subscribe(_ => { });
        }

        Enqueue("A", "a1");
        Enqueue("A", "a2");
        Enqueue("A", "a3");
        Enqueue("B", "b1");
        Enqueue("C", "c1");
        started.Should().Equal(["a1", "b1"], "A holds its one slot; B takes the partition's second");
        gate.Read("P").Should().Be((2, 3));

        // B frees a slot: a2 and a3 wait for A, so C — behind them in the queue — takes it.
        writes["b1"].OnNext(1);
        _clock.AdvanceBy(1);
        started.Should().Equal(["a1", "b1", "c1"]);

        // A frees its slot: a2, the first of A's waiters, takes it — never a3 before it.
        writes["a1"].OnNext(1);
        _clock.AdvanceBy(1);
        started.Should().Equal(["a1", "b1", "c1", "a2"]);
        gate.Read("P").Should().Be((2, 1));
    }

    [Fact]
    public void WithoutASubtree_OnlyThePartitionCapApplies()
    {
        var gate = new CreateWriteAdmission(3, 1, _clock);
        var started = 0;
        for (var i = 0; i < 4; i++)
            gate.Run("P", At(30), () =>
            {
                started++;
                return Observable.Never<int>();
            }).Subscribe(_ => { });

        started.Should().Be(3, "a write that names no subtree counts against the partition cap alone");
    }

    [Fact]
    public void LaneOf_IsTheSecondSegment()
    {
        CreateWriteAdmission.LaneOf("Hosting/Triage/_Thread/x/y").Should().Be("Triage");
        CreateWriteAdmission.LaneOf("/Hosting/PlatformBuilds/_Inbox/1/").Should().Be("PlatformBuilds");
        CreateWriteAdmission.LaneOf("Hosting/Babysitter").Should().Be("Babysitter");
        CreateWriteAdmission.LaneOf("Hosting").Should().Be("");
    }

    [Fact]
    public void PartitionOf_IsTheFirstSegment()
    {
        CreateWriteAdmission.PartitionOf("Space/content/_Documents/a.zip/_DocumentPart/000001").Should().Be("Space");
        CreateWriteAdmission.PartitionOf("/Space/x").Should().Be("Space");
        CreateWriteAdmission.PartitionOf("Space").Should().Be("Space");
    }
}
