using System;
using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Microsoft.Extensions.Logging;
using Microsoft.Reactive.Testing;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// #9040: a node's own save that the STORE failed is retried by the sampler itself — after pauses that
/// grow, a bounded number of times, and never beside a newer save. Driven on a virtual clock; the store
/// is the test, which fails or persists each posted state.
/// </summary>
public class AFailedOwnSaveIsRetriedPacedTest
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

    private sealed class Sampler : IDisposable
    {
        public readonly TestScheduler Clock = new();
        public readonly Subject<MeshNode> Own = new();
        public readonly MeshDataSourceExtensions.PendingOwnSave Pending = new();
        public readonly List<(TimeSpan At, long Version)> Posted = [];
        public Func<MeshNode, bool> StoreAccepts = _ => true;
        public bool GaveUp;
        private readonly IDisposable _subscription;

        public Sampler() => _subscription = MeshDataSourceExtensions
            .OwnSaveTicks(Own, Observable.Never<Unit>(), Pending, null, Interval, Clock)
            .Subscribe(node =>
            {
                Posted.Add((TimeSpan.FromTicks(Clock.Clock), node.Version));
                Pending.MarkRequested(node);
                if (StoreAccepts(node))
                    Pending.MarkPersisted(node);
                else if (Pending.MarkWriteFailed(node))
                    GaveUp = Pending.ScheduleFailedSaveRetry(node) is null;
            });

        public void Advance(TimeSpan by) => Clock.AdvanceBy(by.Ticks);
        public void Dispose() => _subscription.Dispose();
    }

    private static MeshNode Node(long version) =>
        new("Doc", "Retried") { Name = $"v{version}", NodeType = "Markdown", Version = version };

    [Fact]
    public void AQuietNode_IsPostedAgain_UntilTheStoreTakesIt_ThenNeverAgain()
    {
        using var sampler = new Sampler();
        var failures = 2;
        sampler.StoreAccepts = _ => failures-- <= 0;

        sampler.Own.OnNext(Node(5));
        sampler.Advance(TimeSpan.FromHours(3));

        Assert.Equal([5L, 5L, 5L], sampler.Posted.ConvertAll(p => p.Version));
        Assert.False(sampler.GaveUp);
        Assert.Null(sampler.Pending.TakeUnpersisted());
    }

    [Fact]
    public void AStoreThatNeverRecovers_IsAskedABoundedNumberOfTimes_WithGrowingPauses_AndSaysSo()
    {
        using var sampler = new Sampler { StoreAccepts = _ => false };
        var node = Node(5);

        sampler.Own.OnNext(node);
        sampler.Advance(TimeSpan.FromHours(3));

        Assert.Equal(1 + MeshDataSourceExtensions.PendingOwnSave.MaxFailedSaveRetries, sampler.Posted.Count);
        Assert.True(sampler.GaveUp);
        // still pending: the dispose flush (or the next save) has it — nothing is dropped
        Assert.Same(node, sampler.Pending.TakeUnpersisted());
        for (var i = 1; i < sampler.Posted.Count; i++)
            Assert.Equal(MeshDataSourceExtensions.PendingOwnSave.FailedSaveRetryPause(i) + Interval,
                sampler.Posted[i].At - sampler.Posted[i - 1].At);
        Assert.Equal(TimeSpan.FromSeconds(5), MeshDataSourceExtensions.PendingOwnSave.FailedSaveRetryPause(1));
        Assert.Equal(TimeSpan.FromSeconds(10), MeshDataSourceExtensions.PendingOwnSave.FailedSaveRetryPause(2));
        Assert.Equal(TimeSpan.FromMinutes(5), MeshDataSourceExtensions.PendingOwnSave.FailedSaveRetryPause(10));
    }

    [Fact]
    public void ANewerSaveThatLanded_LeavesTheRetryNothingToPost()
    {
        using var sampler = new Sampler();
        sampler.StoreAccepts = node => node.Version > 5;

        sampler.Own.OnNext(Node(5));
        sampler.Advance(TimeSpan.FromSeconds(1));
        sampler.Own.OnNext(Node(6));
        sampler.Advance(TimeSpan.FromHours(1));

        Assert.Equal([5L, 6L], sampler.Posted.ConvertAll(p => p.Version));
    }

    [Fact]
    public void ANewState_GetsItsOwnRetries()
    {
        using var sampler = new Sampler { StoreAccepts = _ => false };
        sampler.Own.OnNext(Node(5));
        sampler.Advance(TimeSpan.FromHours(3));
        Assert.True(sampler.GaveUp);

        sampler.Own.OnNext(Node(6));
        sampler.Advance(MeshDataSourceExtensions.PendingOwnSave.FailedSaveRetryPause(1) + Interval * 2);

        var posts = sampler.Posted.FindAll(p => p.Version == 6);
        Assert.Equal(2, posts.Count);
        Assert.Equal(MeshDataSourceExtensions.PendingOwnSave.FailedSaveRetryPause(1) + Interval, posts[1].At - posts[0].At);
        Assert.False(sampler.GaveUp);
    }

    [Fact]
    public void AShutdown_MakesAPendingRetryDueAtOnce_AndALaterFailureToo()
    {
        using var sampler = new Sampler { StoreAccepts = _ => false };
        sampler.Own.OnNext(Node(5));
        sampler.Advance(TimeSpan.FromSeconds(120));
        var before = sampler.Posted.Count;

        var failures = 1;
        sampler.StoreAccepts = _ => failures-- <= 0;
        sampler.Pending.RetryFailedSaveNow();
        // Two sample windows: the retry the shutdown asked for fails, and the next one lands.
        sampler.Advance(Interval * 2 + TimeSpan.FromMilliseconds(10));

        Assert.Equal(before + 2, sampler.Posted.Count);
        Assert.Null(sampler.Pending.TakeUnpersisted());
    }

    [Fact]
    public void AShutdown_OverAStoreThatStaysDown_IsStillBounded()
    {
        using var sampler = new Sampler { StoreAccepts = _ => false };
        sampler.Own.OnNext(Node(5));
        sampler.Advance(Interval);

        sampler.Pending.RetryFailedSaveNow();
        sampler.Advance(TimeSpan.FromHours(1));

        // the first save, the retry the shutdown asked for, and what is left of the state's budget
        Assert.InRange(sampler.Posted.Count, 2, 2 + MeshDataSourceExtensions.PendingOwnSave.MaxFailedSaveRetries);
        Assert.True(sampler.GaveUp);
        Assert.NotNull(sampler.Pending.TakeUnpersisted());
    }

    [Fact]
    public void AShutdown_WithNoFailedSave_PostsNothing()
    {
        using var sampler = new Sampler();
        sampler.Own.OnNext(Node(5));
        sampler.Advance(Interval);

        sampler.Pending.RetryFailedSaveNow();
        sampler.Advance(TimeSpan.FromHours(1));

        Assert.Single(sampler.Posted);
    }

    [Fact]
    public void ADisposedSampler_RetriesNothing()
    {
        var sampler = new Sampler { StoreAccepts = _ => false };
        sampler.Own.OnNext(Node(5));
        sampler.Advance(Interval);
        sampler.Dispose();
        sampler.Advance(TimeSpan.FromHours(1));

        Assert.Single(sampler.Posted);
    }

    [Fact]
    public void AShutdownSignalThatFaults_IsLogged()
    {
        var logger = new RecordingLogger();
        var fault = new InvalidOperationException("signal gone");

        using var subscription = MeshDataSourceExtensions.RetryFailedSaveOnShutdown(
            Observable.Throw<Unit>(fault), new MeshDataSourceExtensions.PendingOwnSave(), logger, "Doc/Retried");

        var (level, message, exception) = Assert.Single(logger.Lines);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("Doc/Retried", message);
        Assert.Same(fault, exception);
    }

    private sealed class RecordingLogger : ILogger
    {
        public readonly List<(LogLevel Level, string Message, Exception? Exception)> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception), exception));
    }
}
