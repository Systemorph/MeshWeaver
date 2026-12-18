using System;
using MeshWeaver.Hosting.Orleans;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Pins the bounded grain keep-alive decision (issue #147). A hung long-running operation — an AI stream
/// with no timeout — must NOT extend the grain lifetime forever: doing so pinned the thread grain in
/// memory (1376-message backlog, 1h+ wedge, recovery only via pod restart) because the 1-minute keep-alive
/// timer re-armed <c>DelayDeactivation</c> indefinitely while <c>_activeOperations &gt; 0</c>.
/// <see cref="MessageHubGrain.LongRunningOperationCapExceeded"/> is the pure predicate the timer uses to
/// STOP re-arming (and request deactivation) once the active run exceeds the cap, so Orleans idle-collects
/// the grain and <c>executionCts.Cancel()</c> (RegisterForDisposal) tears down the stuck call.
/// </summary>
public class MessageHubGrainKeepAliveTest
{
    private static readonly long Max = TimeSpan.FromMinutes(30).Ticks;

    [Fact]
    public void NoActiveRun_NeverExpires()
        // startedTicks == 0 means no long-running run is active (or the clock was cleared on →0) — never
        // capped, even at an arbitrarily-far "now".
        => Assert.False(MessageHubGrain.LongRunningOperationCapExceeded(
            startedTicks: 0, nowTicks: TimeSpan.FromHours(10).Ticks, maxDurationTicks: Max));

    [Fact]
    public void FreshRun_NotExpired()
        => Assert.False(MessageHubGrain.LongRunningOperationCapExceeded(
            startedTicks: 1000, nowTicks: 1000 + TimeSpan.FromMinutes(29).Ticks, maxDurationTicks: Max));

    [Fact]
    public void ExactlyAtCap_NotYetExpired()
        // Strictly-greater-than boundary — exactly at the cap is not yet expired.
        => Assert.False(MessageHubGrain.LongRunningOperationCapExceeded(
            startedTicks: 1000, nowTicks: 1000 + Max, maxDurationTicks: Max));

    [Fact]
    public void RunPastCap_Expired()
        // The #147 hung stream: active past 30 min → capped → the timer stops extending and calls
        // DeactivateOnIdle so the grain can recover.
        => Assert.True(MessageHubGrain.LongRunningOperationCapExceeded(
            startedTicks: 1000, nowTicks: 1000 + TimeSpan.FromMinutes(31).Ticks, maxDurationTicks: Max));
}

/// <summary>
/// #9159: an operation bounded by design declares its own bound. Measured on the control instance:
/// 28 "#147" cap warnings in 72 h, every one on an <c>Ops/Actions/*</c> grain whose post-run verify
/// waits up to the deployment's rollout budget (three hours for one instance) — the 30-minute cap tore
/// the activation down every ~31 minutes and a replacement re-adopted the wait.
/// <see cref="MessageHubGrain.RunBoundAfterJoin"/> is the pure rule the keep-alive timer's bound comes
/// from: the longest of the run's bound, the default cap and the declared bound clamped to the
/// ceiling. Negative control: before the fix every run was capped at 30 minutes whatever was declared.
/// </summary>
public class MessageHubGrainDeclaredBoundTest
{
    private static readonly long Default = TimeSpan.FromMinutes(30).Ticks;
    private static readonly long Ceiling = MessageHubGrain.MaxDeclaredOperationBound.Ticks;

    [Fact]
    public void AnUndeclaredHold_KeepsTheDefaultCap()
        => Assert.Equal(Default, MessageHubGrain.RunBoundAfterJoin(0, 0, 0, Default, Ceiling));

    [Fact]
    public void ADeclaredBound_LongerThanTheCap_GovernsTheRun()
    {
        var rolloutBudget = TimeSpan.FromMinutes(181).Ticks;
        var bound = MessageHubGrain.RunBoundAfterJoin(0, 0, rolloutBudget, Default, Ceiling);
        Assert.Equal(rolloutBudget, bound);
        // The verify at 31 minutes — where the cap fired — is inside its own bound…
        Assert.False(MessageHubGrain.LongRunningOperationCapExceeded(1000, 1000 + TimeSpan.FromMinutes(31).Ticks, bound));
        // …and a run that outlives the bound it was given is still torn down (#147 holds).
        Assert.True(MessageHubGrain.LongRunningOperationCapExceeded(1000, 1000 + TimeSpan.FromMinutes(182).Ticks, bound));
    }

    /// <summary>
    /// A bounded hold that joins a run an undeclared hold started 25 minutes earlier gets its WHOLE
    /// budget, measured from when it joined — not its budget minus the run's age (review on #9241).
    /// </summary>
    [Fact]
    public void ABoundedHold_JoiningARunInFlight_GetsItsWholeBudget()
    {
        var joinedAt = TimeSpan.FromMinutes(25).Ticks;
        var budget = TimeSpan.FromHours(3).Ticks;
        var bound = MessageHubGrain.RunBoundAfterJoin(Default, joinedAt, budget, Default, Ceiling);
        Assert.Equal(joinedAt + budget, bound);
        Assert.False(MessageHubGrain.LongRunningOperationCapExceeded(1000, 1000 + joinedAt + budget - 1, bound));
        Assert.True(MessageHubGrain.LongRunningOperationCapExceeded(1000, 1000 + joinedAt + budget + 1, bound));
    }

    [Fact]
    public void ADeclaredBound_ShorterThanTheCap_NeverShortensIt()
        => Assert.Equal(Default, MessageHubGrain.RunBoundAfterJoin(0, 0, TimeSpan.FromMinutes(5).Ticks, Default, Ceiling));

    [Fact]
    public void ADeclaredBound_IsClampedToTheCeiling()
        => Assert.Equal(Ceiling, MessageHubGrain.RunBoundAfterJoin(0, 0, TimeSpan.FromDays(30).Ticks, Default, Ceiling));

    [Fact]
    public void AnUndeclaredHold_JoiningABoundedRun_DoesNotShortenIt()
    {
        var bounded = MessageHubGrain.RunBoundAfterJoin(0, 0, TimeSpan.FromHours(3).Ticks, Default, Ceiling);
        Assert.Equal(bounded, MessageHubGrain.RunBoundAfterJoin(bounded, TimeSpan.FromMinutes(40).Ticks, 0, Default, Ceiling));
    }
}
