using System;
using System.IO;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Whoever reports a fault often still owes something afterwards: the next subscriber, a re-open, an answer.
/// A log that fails must not take that away (MeshWeaver#10149).
/// </summary>
public class AFailingLogLosesNoFaultTest
{
    private readonly FailingLog log = new();

    [Fact]
    public void TheWatcherReopens()
    {
        var opened = 0;
        Action? reopen = null;
        using var watcher = ActivityControlPlaneExtensions.SubscribeWithReEstablish(
            () => { opened++; return opened == 1 ? Observable.Throw<int>(new IOException("the source")) : Observable.Never<int>(); },
            _ => { }, new Address("watched"), log, "test watcher",
            scheduleReEstablish: again => { reopen = again; return Disposable.Empty; });

        log.Writes.Should().BeGreaterThan(0);
        (reopen ?? throw new InvalidOperationException("no re-open was scheduled"))();
        opened.Should().Be(2);
    }

    [Fact]
    public void TheNextObserverOfAStoresChangesIsTold()
    {
        using var feed = new IsolatedChangeFeed(log, "test");
        var told = 0;
        using var throwing = feed.Subscribe(_ => throw new IOException("the observer in front"));
        using var behind = feed.Subscribe(_ => told++);

        feed.OnNext(DataChangeNotification.Created("a/b", null));

        told.Should().Be(1);
        log.Writes.Should().Be(1);
    }

    [Fact]
    public void TheNextCacheIsInvalidated()
    {
        using var feed = new InProcessMeshChangeFeed(new InMemoryStorageAdapter(), new LoggerOf<InProcessMeshChangeFeed>(log));
        IMeshInvalidationFeed invalidations = feed;
        var told = 0;
        using var throwing = invalidations.Subscribe(_ => throw new IOException("the cache in front"));
        using var behind = invalidations.Subscribe(_ => told++);

        feed.PublishLocal(new MeshChangeEvent("a", "b", "a/b", MeshChangeKind.Updated, null, 1, DateTimeOffset.UnixEpoch));

        told.Should().Be(1);
        log.Writes.Should().Be(1);
    }

    [Fact]
    public void AMissingLoggerStaysMissing_AndAGuardedOneIsNotGuardedTwice()
    {
        ((ILogger?)null).NeverThrowing().Should().BeNull();
        var guarded = log.NeverThrowing();
        guarded.NeverThrowing().Should().BeSameAs(guarded);
        guarded.IsEnabled(LogLevel.Error).Should().BeFalse("asking a failing log is no fault either");
        guarded.BeginScope("scope").Should().BeNull();
    }

    private class FailingLog : ILogger
    {
        public int Writes { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => throw new IOException("the log");
        public bool IsEnabled(LogLevel logLevel) => throw new IOException("the log");
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Writes++;
            throw new IOException("the log cannot be written");
        }
    }

    private sealed class LoggerOf<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
