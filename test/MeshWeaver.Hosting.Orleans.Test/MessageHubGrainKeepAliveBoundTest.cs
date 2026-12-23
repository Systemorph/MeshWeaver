using System;
using MeshWeaver.Hosting.Orleans;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// #9566 (review on #9241): the keep-alive timer must stop extending a run at the bound the run DECLARED, not at
/// the 30-minute default. A hold's declared bound is stored by <c>HoldActivation</c> through
/// <see cref="MessageHubGrain.RunBoundAfterJoin"/>; the timer hands that field, raw, to
/// <see cref="MessageHubGrain.KeepAliveCapExceeded"/>, the decision these tests drive. That decision used to be an
/// inline expression inside the grain-timer lambda, so the existing tests pinned the two pure rules in isolation
/// and a call site that passed the 30-minute constant again would have left the whole suite green.
/// </summary>
public class MessageHubGrainKeepAliveBoundTest
{
    private static readonly long DefaultCap = TimeSpan.FromMinutes(30).Ticks;
    private static readonly long Ceiling = MessageHubGrain.MaxDeclaredOperationBound.Ticks;
    private const long Started = 1000;

    // What a hold that declared <declared> leaves in the grain's run bound when it starts a fresh run.
    private static long RunBoundOfAFreshRunDeclaring(TimeSpan declared)
        => MessageHubGrain.RunBoundAfterJoin(0, 0, declared.Ticks, DefaultCap, Ceiling);

    // The keep-alive tick over a run that began at Started and is <runAge> old: true = the timer stops extending
    // the grain and requests deactivation.
    private static bool TimerTearsDown(long runBoundTicks, TimeSpan runAge)
        => MessageHubGrain.KeepAliveCapExceeded(Started, Started + runAge.Ticks, runBoundTicks);

    [Fact]
    public void ADeclaredThreeHourHold_IsNotTornDownByTheKeepAliveAtThirtyOneMinutes()
    {
        // The #9159 symptom: an Ops/Actions grain whose post-run verify waits up to three hours was torn down
        // every ~31 minutes because the timer capped the run at the 30-minute constant.
        var bound = RunBoundOfAFreshRunDeclaring(TimeSpan.FromHours(3));
        Assert.False(TimerTearsDown(bound, TimeSpan.FromMinutes(31)));
        Assert.False(TimerTearsDown(bound, TimeSpan.FromMinutes(179)));
        // ...and a run that outlives the bound it declared is still torn down (#147 holds).
        Assert.True(TimerTearsDown(bound, TimeSpan.FromMinutes(181)));
    }

    [Fact]
    public void ARunWithNoRecordedBound_FallsBackToTheThirtyMinuteCap()
    {
        // 0 = no hold declared a bound; the timer must then apply the default cap, not never expire.
        Assert.False(TimerTearsDown(0, TimeSpan.FromMinutes(29)));
        Assert.True(TimerTearsDown(0, TimeSpan.FromMinutes(31)));
    }

    [Fact]
    public void AnUndeclaredHold_LeavesTheRunBoundAtTheDefault_SoTheCapIsUnchanged()
    {
        var bound = RunBoundOfAFreshRunDeclaring(TimeSpan.Zero);
        Assert.Equal(DefaultCap, bound);
        Assert.False(TimerTearsDown(bound, TimeSpan.FromMinutes(29)));
        Assert.True(TimerTearsDown(bound, TimeSpan.FromMinutes(31)));
    }

    [Fact]
    public void ABoundedHold_JoiningARunInFlight_IsNotTornDownBeforeItsWholeBudget()
    {
        // The review of #9241: a hold that joins a run 25 minutes old gets its whole three hours, counted from
        // when it joined, not three hours minus the run's age.
        var joinedAt = TimeSpan.FromMinutes(25);
        var budget = TimeSpan.FromHours(3);
        var bound = MessageHubGrain.RunBoundAfterJoin(DefaultCap, joinedAt.Ticks, budget.Ticks, DefaultCap, Ceiling);
        Assert.False(TimerTearsDown(bound, joinedAt + budget - TimeSpan.FromMinutes(1)));
        Assert.True(TimerTearsDown(bound, joinedAt + budget + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void ADeclaredBound_BeyondTheCeiling_IsClampedByTheKeepAliveToo()
    {
        var bound = RunBoundOfAFreshRunDeclaring(TimeSpan.FromDays(30));
        Assert.False(TimerTearsDown(bound, MessageHubGrain.MaxDeclaredOperationBound - TimeSpan.FromMinutes(1)));
        Assert.True(TimerTearsDown(bound, MessageHubGrain.MaxDeclaredOperationBound + TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void NoActiveRun_IsNeverTornDown_WhateverTheBound()
    {
        Assert.False(MessageHubGrain.KeepAliveCapExceeded(0, TimeSpan.FromHours(10).Ticks, 0));
        Assert.False(MessageHubGrain.KeepAliveCapExceeded(0, TimeSpan.FromHours(10).Ticks, DefaultCap));
    }
}
