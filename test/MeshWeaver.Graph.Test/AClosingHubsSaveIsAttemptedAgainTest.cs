using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Net.Sockets;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// #9034: a closing hub attempts its last state again when the store fails it, for a bounded time, and
/// names the state when it is lost. Driven on a virtual clock.
/// </summary>
public class AClosingHubsSaveIsAttemptedAgainTest
{
    private readonly TestScheduler clock = new();
    private int attempts;
    private Exception? failure;
    private bool saved;

    private void Close(Func<int, IObservable<Unit>> store)
    {
        Observable.Defer(() => store(++attempts)).RetryWhileClosing(clock)
            .Subscribe(_ => saved = true, ex => failure = ex);
        clock.AdvanceBy(TimeSpan.FromMinutes(10).Ticks);
    }

    private static IObservable<Unit> Fails(Exception? ex = null)
        => Observable.Throw<Unit>(ex ?? new TimeoutException("the store did not answer"));

    [Fact]
    public void TheStoreRecovers_TheStateIsSaved()
    {
        Close(attempt => attempt < 4 ? Fails() : Observable.Return(Unit.Default));

        saved.Should().BeTrue();
        attempts.Should().Be(4);
    }

    [Fact]
    public void TheStoreStaysDown_ItGivesUpWithTheStoresFailure()
    {
        Close(_ => Fails());

        attempts.Should().Be(1 + MeshDataSourceExtensions.ClosingSavePauses.Length);
        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public void SlowFailures_StartNoAttemptAfterTheWindow()
    {
        Close(_ => Observable.Timer(TimeSpan.FromSeconds(10), clock).SelectMany(_ => Fails()));

        // The first failure at 10 s opens the window, the second is inside it, the third is past it.
        attempts.Should().Be(3);
        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public void AClosedLane_IsNotAskedAgain()
    {
        Close(_ => Fails(new ObjectDisposedException("lane")));

        attempts.Should().Be(1);
        failure.Should().BeOfType<ObjectDisposedException>();
    }

    [Theory]
    [InlineData(true, "refused", LogLevel.Error, "NOT SAVED")]
    [InlineData(false, "refused", LogLevel.Warning, "attempts it once more")]
    [InlineData(false, "lane closed", LogLevel.Error, "NOT SAVED")]
    // The store may have committed before the answer was cut off: seen live, reported as lost and stored.
    [InlineData(true, "cancelled", LogLevel.Error, "NOT CONFIRMED")]
    [InlineData(false, "cancelled", LogLevel.Error, "NOT CONFIRMED")]
    [InlineData(true, "timed out", LogLevel.Error, "NOT CONFIRMED")]
    [InlineData(true, "database timeout", LogLevel.Error, "NOT CONFIRMED")]
    [InlineData(true, "connection lost while waiting", LogLevel.Error, "NOT CONFIRMED")]
    // The outcome is known: nothing was written.
    [InlineData(true, "connection refused", LogLevel.Error, "NOT SAVED")]
    [InlineData(true, "the server answered with an error", LogLevel.Error, "NOT SAVED")]
    [InlineData(true, "a full disk", LogLevel.Error, "NOT SAVED")]
    [InlineData(true, "never started", LogLevel.Error, "NOT SAVED")]
    public void WhatCouldNotBeSaved_IsNamedWithItsVersion(
        bool isLastFlush, string cause, LogLevel level, string disposition)
    {
        var pending = new MeshDataSourceExtensions.PendingOwnSave();
        pending.Track(new MeshNode("Doc", "Lost") { Name = "v7", NodeType = "Markdown", Version = 7 });
        var log = new Lines();

        MeshDataSourceExtensions.ReportUnsaved(pending, "Lost/Doc", isLastFlush,
            cause switch
            {
                "lane closed" => new ObjectDisposedException("lane"),
                "cancelled" => new OperationCanceledException(),
                "timed out" => new TimeoutException("store"),
                "database timeout" => new DriverException(null, new TimeoutException("reading from the stream")),
                "connection lost while waiting" => new DriverException(null, new EndOfStreamException()),
                "connection refused" => new DriverException(null, new SocketException()),
                "the server answered with an error" => new DriverException("57014", new TimeoutException()),
                "a full disk" => new IOException("no space left"),
                "never started" => new WriteNotStartedException("lane"),
                _ => new InvalidOperationException("store"),
            }, log);

        log.Written.Count.Should().Be(1);
        log.Written[0].Level.Should().Be(level);
        log.Written[0].Text.Should().Contain("Lost/Doc").And.Contain("version=7").And.Contain(disposition);
    }

    /// <summary>
    /// The stop cancels the write and closes the lane; the last flush then meets the closed lane. That
    /// refusal does not prove that the write before it was not stored.
    /// </summary>
    [Fact]
    public void AClosedLaneAfterACancelledWrite_IsNotCalledALoss_UnlessTheStateIsNewer()
    {
        var pending = new MeshDataSourceExtensions.PendingOwnSave();
        var cutOff = new MeshNode("Doc", "Lost") { Name = "v7", NodeType = "Markdown", Version = 7 };
        var log = new Lines();
        var closed = new ObjectDisposedException("lane");

        pending.Track(cutOff);
        pending.NoteFailure(cutOff, new OperationCanceledException());
        pending.NoteFailure(cutOff, closed);
        MeshDataSourceExtensions.ReportUnsaved(pending, "Lost/Doc", true, closed, log);

        pending.Track(cutOff with { Version = 8 });
        MeshDataSourceExtensions.ReportUnsaved(pending, "Lost/Doc", true, closed, log);

        log.Written.Count.Should().Be(2);
        log.Written[0].Text.Should().Contain("version=7").And.Contain("NOT CONFIRMED");
        log.Written[1].Text.Should().Contain("version=8").And.Contain("NOT SAVED");
    }

    /// <summary>The shape a database driver reports: its own exception around the cause.</summary>
    private sealed class DriverException(string? sqlState, Exception cause) : DbException("driver", cause)
    {
        public override string? SqlState => sqlState;
    }

    private sealed class Lines : ILogger
    {
        public List<(LogLevel Level, string Text)> Written { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Written.Add((logLevel, formatter(state, exception)));
    }
}
