using System;
using System.Collections.Generic;
using MeshWeaver.Mesh;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Removing a node stops the hub activated at its path. When that fails the removal stands, so the log
/// line is the only trace of a hub still answering for a node that is gone.
/// </summary>
public class AHubThatOutlivesItsRemovedNodeIsReportedTest
{
    private const string Path = "Space/removed";
    private readonly Lines log = new();

    [Fact]
    public void AFailedStop_IsAWarningNamingThePathAndTheReason()
    {
        log.StopHubOfRemovedNode(() => throw new InvalidOperationException("the stop was refused"),
            () => false, Path, "DeleteNode").Should().BeFalse();

        log.Written.Count.Should().Be(1);
        var (level, text) = log.Written[0];
        level.Should().Be(LogLevel.Warning);
        text.Contains(Path).Should().BeTrue();
        text.Contains("InvalidOperationException: the stop was refused").Should().BeTrue();
    }

    [Fact]
    public void WhileTheMeshIsStopping_AFailedStopIsNoWarning()
    {
        log.StopHubOfRemovedNode(() => throw new ObjectDisposedException("scope"), () => true, Path, "DeleteNode")
            .Should().BeFalse();

        log.Written.Count.Should().Be(1);
        log.Written[0].Level.Should().Be(LogLevel.Debug);
    }

    [Fact]
    public void WithNoHubAtThePath_NothingIsReported()
    {
        log.StopHubOfRemovedNode(() => null, () => false, Path, "DeleteNode").Should().BeFalse();

        log.Written.Count.Should().Be(0);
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
