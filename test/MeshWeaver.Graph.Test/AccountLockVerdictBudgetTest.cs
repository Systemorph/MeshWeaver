using System;
using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Graph.Security;
using MeshWeaver.Mesh.Services;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🔒 The row-level validator's account-lock leg has the same three terminals as its permission chain
/// (<see cref="RlsNodeValidator.GateOnLock"/>): a lock register that never answers is refused as
/// UNAVAILABLE at the establishment budget, one that completes without a verdict is refused the same
/// way, a fault is refused — and only an explicit "not locked" reaches the rest of the validation.
///
/// <para><b>Negative control,</b> run before committing: with the <c>Timeout</c> removed from
/// <c>GateOnLock</c>, <see cref="ARegisterThatNeverAnswers_IsRefusedAsUnavailableAtTheBudget"/> emits
/// nothing at all (the validation waits forever); with the <c>DefaultIfEmpty</c> removed,
/// <see cref="ARegisterThatCompletesWithoutAVerdict_IsRefused_NeverAdmitted"/> emits nothing — which the
/// creation chain's <c>Concat</c> reads as "nothing objected".</para>
/// </summary>
public class AccountLockVerdictBudgetTest
{
    // A virtual-time budget (TestScheduler), not a wait: any value works, it only has to be named.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private static readonly NodeValidationResult Locked = NodeValidationResult.Unauthorized("locked");
    private static readonly NodeValidationResult Unlocked = NodeValidationResult.Valid();

    private sealed class Probe
    {
        public ImmutableList<NodeValidationResult> Seen { get; set; } = ImmutableList<NodeValidationResult>.Empty;
        public ImmutableList<Exception?> Causes { get; set; } = ImmutableList<Exception?>.Empty;
        public int UnlockedCalls { get; set; }
    }

    private static (Probe Probe, IDisposable Subscription) Run(IObservable<bool> verdict, TestScheduler scheduler)
    {
        var probe = new Probe();
        var subscription = RlsNodeValidator.GateOnLock(
                verdict, Budget, scheduler,
                () => Locked,
                () =>
                {
                    probe.UnlockedCalls++;
                    return Observable.Return(Unlocked);
                },
                cause =>
                {
                    probe.Causes = probe.Causes.Add(cause);
                    return Observable.Return(NodeValidationResult.Unavailable("no verdict"));
                })
            .Subscribe(r => probe.Seen = probe.Seen.Add(r));
        return (probe, subscription);
    }

    /// <summary>Silence until the budget is refused as unavailable, exactly at the budget.</summary>
    [Fact]
    public void ARegisterThatNeverAnswers_IsRefusedAsUnavailableAtTheBudget()
    {
        var scheduler = new TestScheduler();
        var (probe, subscription) = Run(Observable.Never<bool>(), scheduler);
        using var _ = subscription;

        scheduler.AdvanceBy(Budget.Ticks - 1);
        Assert.Empty(probe.Seen);

        scheduler.AdvanceBy(2);
        var result = Assert.Single(probe.Seen);
        Assert.False(result.IsValid);
        Assert.Equal(NodeRejectionReason.Unavailable, result.Reason);
        Assert.IsType<TimeoutException>(Assert.Single(probe.Causes));
        Assert.Equal(0, probe.UnlockedCalls);
    }

    /// <summary>An empty completion is "no verdict": refused, never admitted.</summary>
    [Fact]
    public void ARegisterThatCompletesWithoutAVerdict_IsRefused_NeverAdmitted()
    {
        var scheduler = new TestScheduler();
        var (probe, subscription) = Run(Observable.Empty<bool>(), scheduler);
        using var _ = subscription;

        var result = Assert.Single(probe.Seen);
        Assert.Equal(NodeRejectionReason.Unavailable, result.Reason);
        Assert.Null(Assert.Single(probe.Causes));
        Assert.Equal(0, probe.UnlockedCalls);
    }

    /// <summary>A faulted register read is refused, naming the fault.</summary>
    [Fact]
    public void AFaultedRegister_IsRefused()
    {
        var scheduler = new TestScheduler();
        var fault = new InvalidOperationException("register faulted");
        var (probe, subscription) = Run(Observable.Throw<bool>(fault), scheduler);
        using var _ = subscription;

        Assert.Equal(NodeRejectionReason.Unavailable, Assert.Single(probe.Seen).Reason);
        Assert.Same(fault, Assert.Single(probe.Causes));
        Assert.Equal(0, probe.UnlockedCalls);
    }

    /// <summary>A locked subject is refused as locked, without running the rest of the validation.</summary>
    [Fact]
    public void ALockedSubject_IsRefusedAsLocked()
    {
        var scheduler = new TestScheduler();
        var (probe, subscription) = Run(Observable.Return(true), scheduler);
        using var _ = subscription;

        Assert.Same(Locked, Assert.Single(probe.Seen));
        Assert.Equal(0, probe.UnlockedCalls);
    }

    /// <summary>The control: "not locked" inside the budget goes on to the rest of the validation, and
    /// the budget firing later changes nothing.</summary>
    [Fact]
    public void AnUnlockedSubject_ReachesTheRestOfTheValidation_AndNoDeadlineFiresAfterIt()
    {
        var scheduler = new TestScheduler();
        var verdict = Observable.Return(false).Delay(TimeSpan.FromSeconds(5), scheduler)
            .Concat(Observable.Never<bool>());
        var (probe, subscription) = Run(verdict, scheduler);
        using var _ = subscription;

        scheduler.AdvanceBy(TimeSpan.FromSeconds(5).Ticks);
        Assert.Same(Unlocked, Assert.Single(probe.Seen));
        scheduler.AdvanceBy(Budget.Ticks * 2);
        Assert.Single(probe.Seen);
        Assert.Empty(probe.Causes);
        Assert.Equal(1, probe.UnlockedCalls);
    }
}
