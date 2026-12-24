using System;
using System.Collections.Generic;
using System.Threading;
using MeshWeaver.Messaging;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// #8827 / #8828: every disposing hub used to arm its own <c>Observable.Timer(8 s, 8 s)</c>. A wave of grain
/// deactivations arms thousands of them in one second, so eight seconds later thousands of timer callbacks
/// enter the ThreadPool queue at once — measured on memex-cloud 2026-12-10 18:29:45Z: 3,793 of 5,499 queued
/// items, after which every query fan-in on the replica missed its 15 s bound. The registry replaces them
/// with ONE timer that walks the armed watches on one work item per tick, and keeps the detector's
/// semantics: a verdict after a whole budget without progress, again every budget, never after disposal.
/// </summary>
public class DisposalWatchdogRegistryTest
{
    private static readonly TimeSpan Resolution = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The clock is virtual, so the pause time has to be given too. By default the registry reads the REAL
    /// pause time of this process: a collection of 1 ms between arming and the tick then moves the deadline
    /// 1 ms past that tick, and the verdict comes one tick later than the test says.
    /// Pauses have their own test: <see cref="TimeInWhichTheProcessWasPausedDoesNotCount_AndARealStallIsStillJudged"/>.
    /// </summary>
    private static DisposalWatchdogRegistry RegistryInAProcessThatIsNeverPaused(TestScheduler clock) =>
        new(Resolution, Budget, clock, () => TimeSpan.Zero);

    [Fact]
    public void AWaveOfTeardownsSharesOneTimer_AndItsVerdictsRunOnOneTick()
    {
        var clock = new TestScheduler();
        var registry = RegistryInAProcessThatIsNeverPaused(clock);
        var verdicts = new int[4000];
        var threads = new HashSet<int>();
        for (var i = 0; i < verdicts.Length; i++)
        {
            var slot = i;
            registry.Arm(_ => { verdicts[slot]++; threads.Add(Environment.CurrentManagedThreadId); }, $"hub {slot} Dispose() called");
        }

        registry.TimersStarted.Should().Be(1, "4,000 teardowns armed in one instant must start ONE timer, not 4,000");
        registry.Count.Should().Be(4000);

        clock.AdvanceBy(Budget.Ticks - Resolution.Ticks);
        verdicts.Should().OnlyContain(v => v == 0, "no verdict before a whole budget without progress");

        clock.AdvanceBy(Resolution.Ticks);
        verdicts.Should().OnlyContain(v => v == 1, "every stalled watch is judged once the budget has passed");
        threads.Should().HaveCount(1, "the verdicts run serially on the shared tick, not as one work item each");
    }

    [Fact]
    public void ProgressDefersTheVerdict_AndAPersistingStallIsJudgedEveryBudget()
    {
        var clock = new TestScheduler();
        var registry = RegistryInAProcessThatIsNeverPaused(clock);
        var seen = new List<string>();
        var watch = registry.Arm(seen.Add, "hub Dispose() called");

        clock.AdvanceBy(TimeSpan.FromSeconds(6).Ticks);
        watch.Progress("hub → DisposeHostedHubs");
        clock.AdvanceBy(TimeSpan.FromSeconds(6).Ticks);
        seen.Should().BeEmpty("progress six seconds in restarts the budget");

        clock.AdvanceBy(TimeSpan.FromSeconds(2).Ticks);
        seen.Should().Equal(new[] { "hub → DisposeHostedHubs" }, "the verdict names the last progress it saw");

        clock.AdvanceBy(Budget.Ticks);
        seen.Should().HaveCount(2, "a stall that persists is looked at again every budget");
    }

    /// <summary>
    /// #9996: a process that spends 83 % of its time paused for garbage collection has little time to turn any pump.
    /// The budget counts running time, so the pause alone is never a deadlock, and a real stall is still judged.
    /// </summary>
    [Fact]
    public void TimeInWhichTheProcessWasPausedDoesNotCount_AndARealStallIsStillJudged()
    {
        var clock = new TestScheduler();
        var start = clock.Now;
        var paused = true;
        var pausedFor = TimeSpan.Zero;
        var registry = new DisposalWatchdogRegistry(Resolution, Budget, clock,
            () => pausedFor + (paused ? (clock.Now - start) * 0.83 : TimeSpan.Zero));
        var judged = 0;
        registry.Arm(_ => judged++, "hub Dispose() called");

        clock.AdvanceBy(TimeSpan.FromSeconds(40).Ticks);
        judged.Should().Be(0, "in 40 s at 83 % pause the process ran for less than 7 s");

        clock.AdvanceBy(TimeSpan.FromSeconds(10).Ticks);
        judged.Should().Be(1, "after 8 s of running time without progress it is a stall");

        pausedFor = (clock.Now - start) * 0.83;
        paused = false;
        clock.AdvanceBy(Budget.Ticks + Resolution.Ticks);
        judged.Should().Be(2, "without pauses the budget is wall-clock time, as before");
    }

    [Fact]
    public void ADisposedWatchIsNeverJudged()
    {
        var clock = new TestScheduler();
        var registry = RegistryInAProcessThatIsNeverPaused(clock);
        var kept = 0;
        var dropped = 0;
        registry.Arm(_ => kept++, "kept");
        var watch = registry.Arm(_ => dropped++, "dropped");

        clock.AdvanceBy(TimeSpan.FromSeconds(3).Ticks);
        watch.Dispose();
        watch.Dispose();
        clock.AdvanceBy(Budget.Ticks * 2);

        dropped.Should().Be(0, "a teardown that completed is not judged");
        kept.Should().BeGreaterThan(0);
        registry.Count.Should().Be(1);
    }

    [Fact]
    public void AnIdleRegistryStopsTicking_AndTheNextArmStartsItAgain()
    {
        var clock = new TestScheduler();
        var registry = RegistryInAProcessThatIsNeverPaused(clock);
        var first = registry.Arm(_ => { }, "first");
        registry.TimerRunning.Should().BeTrue();

        first.Dispose();
        clock.AdvanceBy(Resolution.Ticks);
        registry.TimerRunning.Should().BeFalse("an idle process pays no tick once the last watch is gone");

        var judged = 0;
        registry.Arm(_ => judged++, "second");
        registry.TimerRunning.Should().BeTrue("arming again starts the ticker again");
        clock.AdvanceBy(Budget.Ticks);
        judged.Should().Be(1, "a watch armed after an idle stop is still judged");
        registry.TimersStarted.Should().Be(2);
    }

    [Fact]
    public void AFailingVerdictDoesNotStopTheOthers()
    {
        var clock = new TestScheduler();
        var registry = RegistryInAProcessThatIsNeverPaused(clock);
        var judged = 0;
        registry.Arm(_ => throw new InvalidOperationException("boom"), "throws");
        registry.Arm(_ => Interlocked.Increment(ref judged), "fine");

        clock.AdvanceBy(Budget.Ticks);

        judged.Should().Be(1);
    }
}
