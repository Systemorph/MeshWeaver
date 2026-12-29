using System;
using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Systemorph/MeshWeaver#9212 — what an operator can read when a prebuilt-bundle retention pass ends
/// without a result. The three ends that are the pass's own (the take used half the hold, the deadline, a
/// lost lease) are recorded on the pass status and logged at Warning; a host that is stopping stays at
/// Information and records nothing.
///
/// <para>The defect: all of them were a plain cancellation, reported as the pool's teardown at Information,
/// which does not ship. A sweep that never completed looked like one that was not due.</para>
///
/// <para>That the lease really ends a pass with these is pinned beside it: <c>Fenced</c> here and in
/// <see cref="PrebuiltBundleRetentionLeaseTerminalTest"/>, <c>RunLeased</c> on two silos in
/// <c>PrebuiltBundleRetentionLeaseAcrossSilosTest</c>.</para>
/// </summary>
public class PrebuiltBundleRetentionPassEndTest
{
    private const string Root = "/store";

    private sealed class RecordingLogger : ILogger
    {
        public ImmutableList<(LogLevel Level, string Message, Exception? Exception)> Entries { get; private set; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries = Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class Reported
    {
        public PrebuiltBundleRetentionStatus Status { get; } = new();
        public RecordingLogger Log { get; } = new();
        public int Ticks { get; private set; }
        public bool Completed { get; private set; }

        public Reported Run(IObservable<PrebuiltBundleSweepResult> pass, CancellationToken stopping = default)
        {
            PrebuiltBundleRetentionHostedService.ReportedPass(pass, Status, Log, Root, stopping)
                .Subscribe(_ => Ticks++, () => Completed = true);
            return this;
        }
    }

    private static IObservable<PrebuiltBundleSweepResult> Ending(Exception end)
        => Observable.Throw<PrebuiltBundleSweepResult>(end);

    private static PrebuiltBundleSweepResult Result()
        => new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), null, false, 0, 0, 0, 0, null);

    [Theory]
    [InlineData(PrebuiltBundleRetentionPassStoppedException.AcquisitionOutlastedHold)]
    [InlineData(PrebuiltBundleRetentionPassStoppedException.DeadlineReached)]
    [InlineData(PrebuiltBundleRetentionPassStoppedException.LeaseLost)]
    public void APassTheLeaseEnded_IsOnTheStatus_AndLoggedAtWarning(string end)
    {
        var stop = new PrebuiltBundleRetentionPassStoppedException(end, "what happened");

        var reported = new Reported().Run(Ending(stop));

        reported.Status.LastStop.Should().Be($"{end}: what happened");
        reported.Status.LastFault.Should().BeNull("the pass was stopped, it did not fault");
        var line = reported.Log.Entries.Should().ContainSingle("one pass end, one line").Which;
        line.Level.Should().Be(LogLevel.Warning, "Information does not ship");
        line.Exception.Should().BeSameAs(stop);
        line.Message.Should().StartWith($"PrebuiltBundleRetention: pass STOPPED — {end}: ")
            .And.Contain(Root).And.Contain("what happened")
            .And.NotContain("pass outcome", "a sweep that had started writes its own outcome line, and one pass has one outcome");
        reported.Ticks.Should().Be(1, "the schedule goes on to its next tick");
        reported.Completed.Should().BeTrue();
    }

    /// <summary>The lost lease as the lease's own composition ends it, all the way to the status.</summary>
    [Fact]
    public void ALeaseLostWhileThePassRuns_IsReported()
    {
        const long generation = 7;
        var claim = PrebuiltBundleRetentionLease.ClaimFor(new DateTimeOffset(2508, 1, 1, 0, 0, 0, TimeSpan.Zero), 5)
                    | PrebuiltBundleRetentionLease.StampedFlag;
        var live = new Subject<PrebuiltBundleRetentionLeaseState?>();
        var reported = new Reported().Run(PrebuiltBundleRetentionLease.Fenced(
            live, claim, generation, Observable.Never<PrebuiltBundleSweepResult>()));

        live.OnNext(new PrebuiltBundleRetentionLeaseState(claim) { Generation = generation });
        reported.Log.Entries.Should().BeEmpty("PRECONDITION: the pass holds its lease and runs");
        live.OnNext(PrebuiltBundleRetentionLeaseState.Lapsed with { Generation = generation + 1 });

        reported.Status.LastStop.Should().StartWith(PrebuiltBundleRetentionPassStoppedException.LeaseLost);
        reported.Log.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    /// <summary>
    /// The real shutdown: the host's stopping token is cancelled first, then its teardown ends the lease
    /// stream the pass follows, which the fence can only read as a lost lease. Nobody has to act on it.
    /// </summary>
    [Fact]
    public void AHostThatIsStopping_StaysQuiet_EvenWhenItsTeardownEndsTheLeaseStream()
    {
        using var host = new CancellationTokenSource();
        var live = new Subject<PrebuiltBundleRetentionLeaseState?>();
        var reported = new Reported().Run(
            PrebuiltBundleRetentionLease.Fenced(live, 1L << 40, 1, Observable.Never<PrebuiltBundleSweepResult>()),
            host.Token);

        host.Cancel();
        live.OnCompleted();

        reported.Completed.Should().BeTrue("PRECONDITION: the pass ended");
        reported.Status.LastStop.Should().BeNull();
        reported.Status.LastFault.Should().BeNull();
        reported.Log.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Information);
    }

    /// <summary>The pool's own cancel (its drain at teardown) carries no end of the lease's, and stays quiet.</summary>
    [Fact]
    public void APassThePoolCancelled_StaysQuiet()
    {
        var reported = new Reported().Run(Ending(new OperationCanceledException("drained")));

        reported.Status.LastStop.Should().BeNull();
        reported.Status.LastFault.Should().BeNull();
        reported.Log.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Information);
    }

    /// <summary>The status names the LAST pass's end: whatever ends the next pass replaces the stop.</summary>
    [Fact]
    public void TheNextPassesEnd_ReplacesTheStop()
    {
        var stop = new PrebuiltBundleRetentionPassStoppedException(PrebuiltBundleRetentionPassStoppedException.LeaseLost, "gone");

        var reported = new Reported().Run(Ending(stop)).Run(Ending(new InvalidOperationException("unreadable")));
        reported.Status.LastStop.Should().BeNull();
        reported.Status.LastFault.Should().Contain("unreadable");

        reported.Run(Ending(stop));
        reported.Status.LastFault.Should().BeNull();
        reported.Status.LastStop.Should().Contain("gone");

        var result = Result();
        reported.Run(Observable.Return(result));
        reported.Status.LastStop.Should().BeNull();
        reported.Status.Last.Should().BeSameAs(result);
    }
}
