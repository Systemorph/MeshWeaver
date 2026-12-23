using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// MeshWeaver#9543, diagnostics only: when the silo stop's wait for the tracked hub disposals ends with
/// some still running, the registry says what its write lanes and pools were doing at that moment, so the
/// next stop can tell a lane head executing on the database from a head waiting for a budget slot from an
/// idle lane. No behaviour is asserted other than the report.
/// </summary>
public class DisposalWaitExpiryReportsLanesTest
{
    private static TimeSpan Budget => TestTimeouts.Convergence;

    private sealed class CapturingLogger : ILogger<IoPoolRegistry>
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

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
            lock (entries) entries.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>
    /// A lane whose head write does not end, with one flush queued behind it, and a tracked disposal that
    /// never settles: when the wait ends the registry names the lane, its executing head and its queue.
    /// </summary>
    [Fact]
    public async Task WhenTrackedDisposalsSettled_AtExpiry_NamesTheLaneItsHeadAndItsQueue()
    {
        var logger = new CapturingLogger();
        using var registry = new IoPoolRegistry(logger: logger);
        var lane = registry.GetSerialLane("pg:test:hosting/queues", registry.Get(IoPoolNames.FileSystem));
        var release = new TaskCompletionSource<Unit>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The head write: it does not end on its own - the shape of a store write stuck on the database.
        using var head = lane.Run(_ => release.Task).Subscribe(_ => { }, _ => { });
        // A dispose flush queued behind it.
        using var flush = lane.Run(_ => Task.FromResult(Unit.Default)).Subscribe(_ => { }, _ => { });
        SpinWait.SpinUntil(
                () => lane.Read() is { InFlight: 1, Waiting: 1 },
                Budget)
            .Should().BeTrue("the head must be executing with the flush waiting behind it before the wait starts");

        registry.TrackDisposalBeforeRelease(new Subject<Unit>(), "Ops/Issue/behind-the-head");

        var stillRunning = await registry.WhenTrackedDisposalsSettled(TimeSpan.FromMilliseconds(300))
            .Timeout(Budget)
            .RunAsync(TestContext.Current.CancellationToken);

        stillRunning.Should().ContainSingle().Which.Should().Be("Ops/Issue/behind-the-head");
        logger.Entries.Should().Contain(
            e => e.Level == LogLevel.Warning
                 && e.Message.Contains("pg:test:hosting/queues[", StringComparison.Ordinal)
                 && e.Message.Contains("inFlight=1", StringComparison.Ordinal)
                 && e.Message.Contains("waiting=1", StringComparison.Ordinal)
                 && e.Message.Contains("awaitingBudget=False", StringComparison.Ordinal),
            "the report must name the lane, its executing head and the flush queued behind it");

        release.SetResult(Unit.Default);
    }

    /// <summary>Control: when every tracked disposal settled there is nothing to report.</summary>
    [Fact]
    public async Task WhenTrackedDisposalsSettled_WithNothingTracked_LogsNoLaneReport()
    {
        var logger = new CapturingLogger();
        using var registry = new IoPoolRegistry(logger: logger);
        registry.GetSerialLane("pg:test:hosting/queues", registry.Get(IoPoolNames.FileSystem));

        var stillRunning = await registry.WhenTrackedDisposalsSettled(TimeSpan.FromMilliseconds(300))
            .Timeout(Budget)
            .RunAsync(TestContext.Current.CancellationToken);

        stillRunning.Should().BeEmpty();
        logger.Entries.Should().NotContain(
            e => e.Message.Contains("tracked hub disposal(s) still running", StringComparison.Ordinal));
    }
}
