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
using Orleans;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// MeshWeaver#9543, diagnostics only: when a silo stop gives up on accepted writes, its report says what
/// held them — a write executing on the store, a write whose turn it is but which finds no free pool slot,
/// or hubs that wait while no lane holds anything.
/// </summary>
[Collection(nameof(ProcessDumping))]
public class DisposalWaitExpiryReportsLanesTest
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CapturingLogger : ILogger<IoPoolSiloTeardown>
    {
        private readonly List<string> errors = [];

        public string Errors
        {
            get { lock (errors) return string.Join("\n", errors); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                lock (errors) errors.Add(formatter(state, exception));
        }
    }

    /// <summary>A leaf that ends only when it is cancelled: a store write stuck on the database.</summary>
    private static Task<Unit> UntilCancelled(CancellationToken ct) =>
        Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => Unit.Default, TaskScheduler.Default);

    /// <summary>Stops a silo whose registry was brought into the given state, and returns its errors.</summary>
    private static async Task<string> ErrorsOfAStop(Action<IoPoolRegistry> arrange)
    {
        // The join budget also caps the wait for a write that executes and never answers.
        var registry = new IoPoolRegistry(new IoPoolOptions { SiloJoinBudget = TimeSpan.FromSeconds(4) });
        await using var provider = new ServiceCollection().AddSingleton(registry).BuildServiceProvider();
        var logger = new CapturingLogger();
        var observer = (ILifecycleObserver)new IoPoolSiloTeardown(provider, logger)
        {
            DisposalBudget = TimeSpan.FromMilliseconds(300),
        };
        await observer.OnStart(Ct);
        arrange(registry);
        await observer.OnStop(Ct).WaitAsync(TestTimeouts.Convergence, Ct);
        return logger.Errors;
    }

    /// <summary>The head write executes and does not end; a hub's flush waits behind it.</summary>
    [Fact]
    public async Task AWriteThatExecutes_IsReportedAsExecuting()
    {
        var errors = await ErrorsOfAStop(registry =>
        {
            var lane = registry.GetSerialLane("pg:test:queues", registry.Get(IoPoolNames.FileSystem));
            lane.Run(UntilCancelled).Subscribe(_ => { }, _ => { });
            lane.Run(_ => Task.FromResult(Unit.Default)).Subscribe(_ => { }, _ => { });
            registry.TrackDisposalBeforeRelease(new Subject<Unit>(), "test/behind-the-head");
        });

        errors.Should().Contain("test/behind-the-head. Lanes holding writes: 1.");
        errors.Should().Contain("pg:test:queues (1 executing, 0 waiting for a pool slot, 1 queued)");
    }

    /// <summary>A delete that holds the lane is named as one (#10034); a delete that only waits is not.</summary>
    [Fact]
    public async Task ADeleteThatExecutes_IsNamedAsADelete()
    {
        var errors = await ErrorsOfAStop(registry =>
        {
            var pool = registry.Get(IoPoolNames.FileSystem);
            var deleting = registry.GetSerialLane("pg:test:deleting", pool);
            deleting.Run(UntilCancelled, isDelete: true).Subscribe(_ => { }, _ => { });
            deleting.Run(_ => Task.FromResult(Unit.Default)).Subscribe(_ => { }, _ => { });
            var writing = registry.GetSerialLane("pg:test:writing", pool);
            writing.Run(UntilCancelled).Subscribe(_ => { }, _ => { });
            writing.Run(_ => Task.FromResult(Unit.Default), isDelete: true).Subscribe(_ => { }, _ => { });
        });

        errors.Should().Contain("pg:test:deleting (1 executing (a delete), 0 waiting for a pool slot, 1 queued)");
        errors.Should().Contain("pg:test:writing (1 executing, 0 waiting for a pool slot, 1 queued)");
    }

    /// <summary>The lane's write has its turn, and every slot of the pool it needs is taken.</summary>
    [Fact]
    public async Task AWriteWithoutAPoolSlot_IsReportedAsWaiting_WithTheFullPool()
    {
        var errors = await ErrorsOfAStop(registry =>
        {
            var pool = registry.Get(IoPoolNames.FileSystem);
            for (var i = 0; i < registry.Snapshot().Single(p => p.Name == IoPoolNames.FileSystem).MaxConcurrency; i++)
                pool.Invoke(UntilCancelled).Subscribe(_ => { }, _ => { });
            var full = SpinWait.SpinUntil(
                () => registry.Snapshot().Single(p => p.Name == IoPoolNames.FileSystem) is var p && p.InFlight == p.MaxConcurrency,
                TestTimeouts.Convergence);
            full.Should().BeTrue("the pool must be full before the lane asks for a slot");
            registry.GetSerialLane("pg:test:triage", pool).Run(_ => Task.FromResult(Unit.Default)).Subscribe(_ => { }, _ => { });
        });

        errors.Should().Contain("pg:test:triage (0 executing, 1 waiting for a pool slot, 0 queued)");
        errors.Should().MatchRegex($@"{IoPoolNames.FileSystem} \((\d+) of \1 in use, 1 waiting\)");
    }

    /// <summary>A hub that never finishes while no lane holds a write: it waits for something else.</summary>
    [Fact]
    public async Task AHubThatWaitsWhileTheLanesAreIdle_IsReportedAsSuch()
    {
        var errors = await ErrorsOfAStop(registry =>
        {
            registry.GetSerialLane("pg:test:idle", registry.Get(IoPoolNames.FileSystem));
            registry.TrackDisposalBeforeRelease(new Subject<Unit>(), "test/waits-elsewhere");
        });

        errors.Should().Contain("test/waits-elsewhere. Lanes holding writes: 0. Pools: all idle");
    }

    /// <summary>Control: a stop with nothing left reports nothing.</summary>
    [Fact]
    public async Task AnOrderlyStop_ReportsNothing()
    {
        var errors = await ErrorsOfAStop(registry =>
        {
            registry.GetSerialLane("pg:test:queues", registry.Get(IoPoolNames.FileSystem));
        });

        errors.Should().BeEmpty();
    }
}
