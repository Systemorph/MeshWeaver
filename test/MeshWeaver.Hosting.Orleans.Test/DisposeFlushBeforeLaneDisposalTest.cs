using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 MeshWeaver#9543: a grain's <c>OnDeactivateAsync</c> starts its hub's dispose and returns at
/// once, so on a silo stop the hub's dispose FLUSH — the final save of pending state — is queued on a
/// serial write lane only AFTER the catalog has reported every grain deactivated.
/// <see cref="IoPoolSiloTeardown"/> then disposed the lanes under it, and every flush answered
/// "Write lane … was disposed before this write's turn; the write did not run" (about 33,000 a day on
/// the control instance). The stop now lets the disposals the grains registered settle first, bounded.
/// </summary>
[Collection(nameof(ProcessDumping))]
public class DisposeFlushBeforeLaneDisposalTest
{
    private static TimeSpan Budget => TestTimeouts.Convergence;

    private sealed class CapturingLogger : ILogger<IoPoolSiloTeardown>
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

        /// <summary>An entry containing this is written and then throws, as <c>ILogger</c> does when one
        /// of its providers failed.</summary>
        public string? FailsOn { get; init; }

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (entries) return entries.ToArray(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (entries) entries.Add((logLevel, message));
            if (FailsOn is { } marker && message.Contains(marker, StringComparison.Ordinal))
                throw new AggregateException("a log provider failed", new ObjectDisposedException("provider"));
        }
    }

    private static (IoPoolRegistry Registry, Microsoft.Extensions.DependencyInjection.ServiceProvider Provider) NewContainer()
    {
        // The join budget also caps the wait for a write that executes and never answers.
        var registry = new IoPoolRegistry(new IoPoolOptions { SiloJoinBudget = TimeSpan.FromSeconds(4) });
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        return (registry, services.BuildServiceProvider());
    }

    /// <summary>
    /// THE REGRESSION PIN. A hub disposal is registered (as the grain does) and its flush reaches the
    /// lane 300 ms AFTER the stop began — the shape of a deactivation that returned before its flush
    /// was queued. The flush must run; before the fix the stop disposed the lane at once and the flush
    /// was refused with <see cref="ObjectDisposedException"/>.
    /// </summary>
    [Fact]
    public async Task Stop_LetsATrackedDisposeFlushWriteBeforeTheLaneIsDisposed()
    {
        var (registry, provider) = NewContainer();
        await using var _provider = provider;
        var logger = new CapturingLogger();
        var observer = (ILifecycleObserver)new IoPoolSiloTeardown(provider, logger);
        await observer.OnStart(TestContext.Current.CancellationToken);

        var lane = registry.GetSerialLane("pg:test:ops", registry.Get(IoPoolNames.FileSystem));
        var wrote = 0;
        Exception? flushError = null;
        var disposal = new AsyncSubject<Unit>();
        void Settle()
        {
            disposal.OnNext(Unit.Default);
            disposal.OnCompleted();
        }

        using var flush = Observable.Timer(TimeSpan.FromMilliseconds(300))
            .SelectMany(_ => lane.Run(_ =>
            {
                Volatile.Write(ref wrote, 1);
                return Task.FromResult(Unit.Default);
            }))
            .Subscribe(_ => { }, ex => { flushError = ex; Settle(); }, Settle);
        registry.TrackDisposalBeforeRelease(disposal, "Ops/Issue/sample");
        registry.PendingDisposalCount.Should().Be(1);

        await observer.OnStop(TestContext.Current.CancellationToken).WaitAsync(Budget, TestContext.Current.CancellationToken);

        flushError.Should().BeNull(
            "the dispose flush was queued while the stop was running and must still have its turn — "
            + "a refusal here is the lost pending state of #9543");
        Volatile.Read(ref wrote).Should().Be(1, "the flush's write must actually have run");
        registry.PendingDisposalCount.Should().Be(0, "a settled disposal removes its own entry");
        logger.Entries.Should().Contain(e => e.Message.Contains("pooled I/O joined", StringComparison.Ordinal),
            "the pools are still cancelled and joined after the disposals settled");
    }

    /// <summary>
    /// A disposal that never settles must not hold the silo stop: past the budget the stop goes on,
    /// disposes the lanes and pools, and names the hub whose flush it could not wait for.
    /// </summary>
    [Fact]
    public async Task Stop_ABoundedWaitForAHungDisposal_NamesItAndStillDrains()
    {
        var (registry, provider) = NewContainer();
        await using var _provider = provider;
        var logger = new CapturingLogger();
        var observer = (ILifecycleObserver)new IoPoolSiloTeardown(provider, logger)
        {
            DisposalBudget = TimeSpan.FromMilliseconds(300),
        };
        await observer.OnStart(TestContext.Current.CancellationToken);

        registry.TrackDisposalBeforeRelease(new Subject<Unit>(), "Ops/Issue/hung");

        await observer.OnStop(TestContext.Current.CancellationToken).WaitAsync(Budget, TestContext.Current.CancellationToken);

        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Error
                 && e.Message.Contains("did not finish within", StringComparison.Ordinal)
                 && e.Message.Contains("Ops/Issue/hung", StringComparison.Ordinal),
            "a flush the stop gave up on is lost state and must be reported by name");
        logger.Entries.Should().Contain(e => e.Message.Contains("pooled I/O joined", StringComparison.Ordinal),
            "the drain still runs after the bounded wait");
    }

    /// <summary>
    /// A write that is stuck at its turn must not hold the stop either: after a standstill the stop goes
    /// on and names the lane and how many accepted writes it is about to refuse (#9684).
    /// </summary>
    [Fact]
    public async Task Stop_ALaneThatStandsStill_IsNamedAndNotWaitedForForever()
    {
        var (registry, provider) = NewContainer();
        await using var _provider = provider;
        var logger = new CapturingLogger();
        var observer = (ILifecycleObserver)new IoPoolSiloTeardown(provider, logger)
        {
            DisposalBudget = TimeSpan.FromMilliseconds(300),
        };
        await observer.OnStart(TestContext.Current.CancellationToken);

        var lane = registry.GetSerialLane("pg:test:stuck", registry.Get(IoPoolNames.FileSystem));
        using var stuck = lane.Run(ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => Unit.Default, TaskScheduler.Default))
            .Subscribe(_ => { }, _ => { });
        Exception? refused = null;
        using var behind = lane.Run(_ => Task.FromResult(Unit.Default)).Subscribe(_ => { }, ex => refused = ex);

        await observer.OnStop(TestContext.Current.CancellationToken).WaitAsync(Budget, TestContext.Current.CancellationToken);

        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Error
                 && e.Message.Contains("2 accepted write(s) had not run", StringComparison.Ordinal)
                 && e.Message.Contains("pg:test:stuck (1 executing, 0 waiting for a pool slot, 1 queued)", StringComparison.Ordinal),
            "writes the stop gives up on are lost state and must be reported");
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).Where(_ => refused is not null)
            .Should().Within(Budget).Emit("the queued write is answered, not dropped", TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// 🚨 #9684, the readings of 2026-12-24 and 25: ONE statement the database did not answer held the lane
    /// for the whole wait, and the accepted writes of nine other nodes behind it were refused. They have
    /// nothing to do with it and must reach the store; only the stuck one is given up, by its path.
    /// </summary>
    [Fact]
    public async Task Stop_OneWriteTheStoreDoesNotAnswer_DoesNotCostTheOthersOnItsLane()
    {
        var (registry, provider) = NewContainer();
        await using var _provider = provider;
        var logger = new CapturingLogger();
        var observer = (ILifecycleObserver)new IoPoolSiloTeardown(provider, logger)
        {
            DisposalBudget = TimeSpan.FromMilliseconds(300),
        };
        await observer.OnStart(TestContext.Current.CancellationToken);

        var lane = registry.GetSerialLane("pg:test:one-stuck", registry.Get(IoPoolNames.FileSystem));
        using var stuck = lane.Run(ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => Unit.Default, TaskScheduler.Default), "triage/issue/stuck")
            .Subscribe(_ => { }, _ => { });
        var saved = 0;
        for (var i = 0; i < 9; i++)
        {
            // As a hub's dispose flush: the stop waits for the disposal, which waits for the write.
            var flushed = new AsyncSubject<Unit>();
            registry.TrackDisposalBeforeRelease(flushed, $"triage/issue/{i}");
            lane.Run(_ =>
            {
                Interlocked.Increment(ref saved);
                return Task.FromResult(Unit.Default);
            }, $"triage/issue/{i}").Subscribe(_ => { }, flushed.OnError, flushed.OnCompleted);
        }

        await observer.OnStop(TestContext.Current.CancellationToken).WaitAsync(Budget, TestContext.Current.CancellationToken);

        Volatile.Read(ref saved).Should().Be(9, "the stuck write is one node's; the other nine were accepted too");
        logger.Entries.Where(e => e.Level == LogLevel.Error).Should().ContainSingle()
            .Which.Message.Should().Contain("1 accepted write(s) had not run").And.Contain("Paths: triage/issue/stuck.");
    }

    /// <summary>
    /// 🚨 #9684: a statement that takes the store longer than the standstill limit is still EXECUTING, not
    /// stuck. The stop used to cancel it at that limit, just before its answer; now it is given the time the
    /// stop has anyway, and the write queued behind it on the same path runs too.
    /// </summary>
    [Fact]
    public async Task Stop_AWriteThatExecutesLongerThanTheStandstillLimit_IsSaved()
    {
        var (registry, provider) = NewContainer();
        await using var _provider = provider;
        var logger = new CapturingLogger();
        var observer = (ILifecycleObserver)new IoPoolSiloTeardown(provider, logger)
        {
            DisposalBudget = TimeSpan.FromMilliseconds(200),
        };
        await observer.OnStart(TestContext.Current.CancellationToken);

        var lane = registry.GetSerialLane("pg:test:slow", registry.Get(IoPoolNames.FileSystem));
        var saved = 0;
        using var slow = lane.Run(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            return Interlocked.Increment(ref saved);
        }, "ops/modules/one").Subscribe(_ => { }, _ => { });
        using var next = lane.Run(_ => Task.FromResult(Interlocked.Increment(ref saved)), "ops/modules/one")
            .Subscribe(_ => { }, _ => { });

        await observer.OnStop(TestContext.Current.CancellationToken).WaitAsync(Budget, TestContext.Current.CancellationToken);

        Volatile.Read(ref saved).Should().Be(2);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error, "nothing was lost");
    }

    /// <summary>
    /// 🚨 A failure of the wait or of its report must not end the stop there (#10030): the lanes and pools
    /// are still disposed, the queued write is still answered, and the log says what failed. The failure
    /// that can really happen is the logger's: a provider that is already gone makes it throw.
    /// </summary>
    [Fact]
    public async Task Stop_WhenReportingWhatIsLeftFails_StillDisposesTheLanesAndSaysSo()
    {
        var (registry, provider) = NewContainer();
        await using var _provider = provider;
        var logger = new CapturingLogger { FailsOn = "accepted write(s) had not run" };
        var observer = (ILifecycleObserver)new IoPoolSiloTeardown(provider, logger)
        {
            DisposalBudget = TimeSpan.FromMilliseconds(300),
        };
        await observer.OnStart(TestContext.Current.CancellationToken);

        var lane = registry.GetSerialLane("pg:test:unreported", registry.Get(IoPoolNames.FileSystem));
        using var stuck = lane.Run(ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => Unit.Default, TaskScheduler.Default))
            .Subscribe(_ => { }, _ => { });
        Exception? refused = null;
        using var behind = lane.Run(_ => Task.FromResult(Unit.Default)).Subscribe(_ => { }, ex => refused = ex);

        await observer.OnStop(TestContext.Current.CancellationToken).WaitAsync(Budget, TestContext.Current.CancellationToken);

        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Error && e.Message.Contains("the stop goes on", StringComparison.Ordinal),
            "a stop that could not report what it gave up must say that");
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).Where(_ => refused is not null)
            .Should().Within(Budget).Emit("the lanes are disposed all the same", TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// 🚨 Progress extends the wait only up to the cap. A queue that would take 40 s at one write per
    /// 100 ms is cut off after the budget and half the join's, and what is left is named.
    /// </summary>
    [Fact]
    public async Task Stop_AQueueThatKeepsMoving_IsStillCutOffAtTheCap()
    {
        var registry = new IoPoolRegistry(new IoPoolOptions { SiloJoinBudget = TimeSpan.FromSeconds(1) });
        await using var provider = new ServiceCollection().AddSingleton(registry).BuildServiceProvider();
        var logger = new CapturingLogger();
        var observer = (ILifecycleObserver)new IoPoolSiloTeardown(provider, logger)
        {
            DisposalBudget = TimeSpan.FromMilliseconds(500),
        };
        await observer.OnStart(TestContext.Current.CancellationToken);

        var lane = registry.GetSerialLane("pg:test:long", registry.Get(IoPoolNames.FileSystem));
        var ran = 0;
        for (var i = 0; i < 400; i++)
            lane.Run(async ct =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
                Interlocked.Increment(ref ran);
                return Unit.Default;
            }).Subscribe(_ => { }, _ => { });

        await observer.OnStop(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Volatile.Read(ref ran).Should().BeInRange(1, 399, "the queue advanced and was cut off");
        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Error && e.Message.Contains("pg:test:long", StringComparison.Ordinal),
            "the cut-off is reported");
    }

    /// <summary>Control: with nothing tracked the stop does not wait at all.</summary>
    [Fact]
    public async Task WhenTrackedDisposalsSettled_WithNothingTracked_AnswersAtOnce()
    {
        using var registry = new IoPoolRegistry();
        var stillRunning = await registry.WhenTrackedDisposalsSettled(TimeSpan.FromMinutes(5)).Timeout(Budget).RunAsync(TestContext.Current.CancellationToken);
        stillRunning.Should().BeEmpty();
    }

    /// <summary>A FAULTED disposal is settled too: its entry is removed and nothing waits on it.</summary>
    [Fact]
    public async Task TrackDisposalBeforeRelease_AFaultedDisposalSettles()
    {
        using var registry = new IoPoolRegistry();
        var disposal = new Subject<Unit>();
        registry.TrackDisposalBeforeRelease(disposal, "Ops/Issue/faulted");
        registry.PendingDisposalCount.Should().Be(1);

        var settled = registry.WhenTrackedDisposalsSettled(TimeSpan.FromMinutes(5)).Timeout(Budget).Replay();
        using var connection = settled.Connect();
        disposal.OnError(new InvalidOperationException("disposal faulted"));

        (await settled.RunAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
        registry.PendingDisposalCount.Should().Be(0);
    }

    /// <summary>Registering after the registry is disposed records nothing: the lanes are already gone.</summary>
    [Fact]
    public void TrackDisposalBeforeRelease_AfterDispose_RecordsNothing()
    {
        var registry = new IoPoolRegistry();
        registry.Dispose();
        registry.TrackDisposalBeforeRelease(new Subject<Unit>(), "Ops/Issue/late");
        registry.PendingDisposalCount.Should().Be(0);
        registry.LateDisposalRegistrations.Should().Be(1);
    }

    /// <summary>
    /// 🚨 THE SNAPSHOT RACE (review of #9657). A disposal registered while the stop is already waiting
    /// on an earlier one must be waited for too: the wait used to snapshot the set ONCE, so a late
    /// entry escaped it and its flush met the disposed lane exactly as before the fix.
    /// </summary>
    [Fact]
    public async Task WhenTrackedDisposalsSettled_WaitsForADisposalRegisteredDuringTheWait()
    {
        using var registry = new IoPoolRegistry();
        var first = new Subject<Unit>();
        var second = new Subject<Unit>();
        registry.TrackDisposalBeforeRelease(first, "Ops/Issue/first");

        var settled = registry.WhenTrackedDisposalsSettled(Budget).Replay();
        using var connection = settled.Connect();
        var done = 0;
        using var watch = settled.Subscribe(_ => Volatile.Write(ref done, 1));

        // Registered AFTER the wait took its first look.
        registry.TrackDisposalBeforeRelease(second, "Ops/Issue/second");
        first.OnCompleted();
        Volatile.Read(ref done).Should().Be(0,
            "the second disposal is still running — the wait must not finish over its flush");

        second.OnCompleted();
        (await settled.RunAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
        registry.PendingDisposalCount.Should().Be(0);
        registry.LateDisposalRegistrations.Should().Be(0, "both were registered before the wait closed");
    }

    /// <summary>
    /// Once the wait has closed, a registration can no longer be waited for: it records nothing and
    /// is COUNTED, so the stop can name the flush nobody waited for instead of losing it silently.
    /// </summary>
    [Fact]
    public async Task TrackDisposalBeforeRelease_AfterTheWaitClosed_IsCountedAsLate()
    {
        using var registry = new IoPoolRegistry();
        (await registry.WhenTrackedDisposalsSettled(Budget).RunAsync(TestContext.Current.CancellationToken))
            .Should().BeEmpty();

        registry.TrackDisposalBeforeRelease(new Subject<Unit>(), "Ops/Issue/late");

        registry.PendingDisposalCount.Should().Be(0);
        registry.LateDisposalRegistrations.Should().Be(1);
    }
}
