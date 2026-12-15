using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// 🚨 <b>A reader joining or leaving a shared chain costs O(1), however many readers stand on it</b>
/// (MeshWeaver#8874, MeshWeaver#8875).
///
/// <para><b>The live defect.</b> Every reader of a <c>MeshNodeStreamCache</c> query chain subscribes to three
/// Rx subjects — the chain's replay buffer, its supersede signal and its owned-connection release signal — and
/// Rx copies a subject's observer array on every subscribe and every dispose. With thousands of standing
/// readers, the short-lived ones (one-shot permission checks) allocated two arrays of N references per
/// subject each. Measured on a company-instance portal pod 2026-12-15: 14–21 GiB per 10 s in exactly those
/// three array types, ~1 s of GC pause per 10 s, a 4,209-item pool queue, and every permission check on the
/// pod undecided past its 20 s budget — the <c>DeliveryFailureException</c> the chat composer and the virtual
/// data sources logged.</para>
///
/// <para>Each test pins one arm of <see cref="ReplayOneSubject{T}"/>'s contract against
/// <c>ReplaySubject&lt;T&gt;(1)</c>, and the allocation test carries its own CONTROL ARM: the same churn
/// against Rx's <c>ReplaySubject</c> must read as quadratic, or the measurement is not measuring anything.</para>
/// </summary>
public class ReplayOneSubjectTest
{
    [Fact]
    public void ALateSubscriber_GetsTheLatestValue_ThenLaterOnes()
    {
        var subject = new ReplayOneSubject<int>();
        subject.OnNext(1);
        subject.OnNext(2);

        var seen = new List<int>();
        using var subscription = subject.Subscribe(seen.Add);
        subject.OnNext(3);

        seen.Should().Equal(2, 3);
    }

    [Fact]
    public void ASubscriberBeforeAnyValue_GetsNothingUntilTheFirst()
    {
        var subject = new ReplayOneSubject<int>();
        var seen = new List<int>();
        using var subscription = subject.Subscribe(seen.Add);

        seen.Should().BeEmpty();
        subject.OnNext(7);
        seen.Should().Equal(7);
    }

    [Fact]
    public void AfterCompletion_ANewSubscriber_GetsTheLatestThenTheCompletion()
    {
        var subject = new ReplayOneSubject<Unit>();
        subject.OnNext(Unit.Default);
        subject.OnCompleted();

        var seen = Collect(subject);

        seen.Select(n => n.Kind).Should().Equal(NotificationKind.OnNext, NotificationKind.OnCompleted);
    }

    [Fact]
    public void AfterAnError_ANewSubscriber_GetsTheLatestThenTheError()
    {
        var subject = new ReplayOneSubject<int>();
        var boom = new InvalidOperationException("boom");
        subject.OnNext(4);
        subject.OnError(boom);

        var seen = Collect(subject);

        seen.Select(n => n.Kind).Should().Equal(NotificationKind.OnNext, NotificationKind.OnError);
        seen[0].Value.Should().Be(4);
        seen[1].Exception.Should().BeSameAs(boom);
    }

    [Fact]
    public void ADisposedSubscription_ReceivesNothingMore_AndLeavesTheSubject()
    {
        var subject = new ReplayOneSubject<int>();
        var seen = new List<int>();
        var subscription = subject.Subscribe(seen.Add);
        using var other = subject.Subscribe(_ => { });
        subject.ObserverCount.Should().Be(2, "CONTROL ARM: both subscriptions are attached");

        subscription.Dispose();
        subject.OnNext(1);

        seen.Should().BeEmpty();
        subject.ObserverCount.Should().Be(1);
    }

    [Fact]
    public void TerminalsDetachEveryObserver_AndLaterNotificationsAreIgnored()
    {
        var subject = new ReplayOneSubject<int>();
        var completions = 0;
        using var a = subject.Subscribe(_ => { }, () => completions++);
        using var b = subject.Subscribe(_ => { }, () => completions++);

        subject.OnCompleted();
        subject.OnNext(1);
        subject.OnCompleted();

        completions.Should().Be(2);
        subject.ObserverCount.Should().Be(0);
    }

    [Fact]
    public void AReentrantNotification_IsDeliveredAfterTheCurrentOne_InOrder()
    {
        var subject = new ReplayOneSubject<int>();
        var seen = new List<int>();
        using var subscription = subject.Subscribe(v =>
        {
            seen.Add(v);
            if (v == 1)
                subject.OnNext(2); // re-entering from inside the observer must not overtake or deadlock
        });

        subject.OnNext(1);

        seen.Should().Equal(1, 2);
    }

    [Fact]
    public void AThrowingObserver_DoesNotStopLaterDelivery()
    {
        var subject = new ReplayOneSubject<int>();
        var seen = new List<int>();
        using var subscription = subject.Subscribe(v =>
        {
            seen.Add(v);
            if (v == 1)
                throw new InvalidOperationException("observer fault");
        });

        var act = () => subject.OnNext(1);
        act.Should().Throw<InvalidOperationException>();
        subject.OnNext(2);

        seen.Should().Equal(1, 2);
    }

    [Fact]
    public void AThrowingObserver_DoesNotHoldTheEmissionBackFromTheOthers()
    {
        var subject = new ReplayOneSubject<int>();
        using var thrower = subject.Subscribe(_ => throw new InvalidOperationException("observer fault"));
        var seen = new List<int>();
        using var bystander = subject.Subscribe(seen.Add);

        var act = () => subject.OnNext(1);
        act.Should().Throw<InvalidOperationException>("the caller still sees the observer's fault");

        seen.Should().Equal([1], "an observer attached after the throwing one must receive the SAME emission, "
            + "not wait for the next one");
    }

    /// <summary>
    /// The defect itself: subscribe-and-dispose churn next to many standing observers. With Rx's
    /// <c>ReplaySubject</c> each cycle copies the observer array twice (16 bytes per standing observer on a
    /// 64-bit process); with <see cref="ReplayOneSubject{T}"/> a cycle allocates a constant amount.
    /// </summary>
    [Fact]
    public void ChurnBesideManyStandingObservers_AllocatesIndependentlyOfTheirCount()
    {
        const int standing = 5_000;
        const int cycles = 2_000;

        var ours = MeasureChurn(new ReplayOneSubject<int>(), standing, cycles);
        var rx = MeasureChurn(new ReplaySubject<int>(1), standing, cycles);

        rx.Should().BeGreaterThan(standing * 8L,
            "CONTROL ARM: Rx's ReplaySubject must read as copying its observer array per cycle — "
            + "otherwise this measurement cannot see the defect");
        ours.Should().BeLessThan(1_024,
            "a subscribe/dispose cycle must not copy the standing observers; it allocates the subscription, "
            + "its list node and its replay queue only");
    }

    // The subject delivers synchronously on Subscribe, so collecting needs no wait at all.
    private static List<Notification<T>> Collect<T>(IObservable<T> source)
    {
        var seen = new List<Notification<T>>();
        using var subscription = source.Materialize().Subscribe(seen.Add);
        return seen;
    }

    private static double MeasureChurn(ISubject<int> subject, int standing, int cycles)
    {
        var holders = Enumerable.Range(0, standing).Select(_ => subject.Subscribe(_ => { })).ToList();
        subject.OnNext(1);
        // Warm-up, so one-time allocations do not count.
        subject.Subscribe(_ => { }).Dispose();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < cycles; i++)
            subject.Subscribe(_ => { }).Dispose();
        var perCycle = (double)(GC.GetAllocatedBytesForCurrentThread() - before) / cycles;

        foreach (var holder in holders)
            holder.Dispose();
        return perCycle;
    }
}
