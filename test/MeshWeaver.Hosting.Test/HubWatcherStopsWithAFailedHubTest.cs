using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#10118 — a hub whose data context failed to initialize for a reason of its own stays
/// FAILED for the life of that activation, and its own streams all carry that failure. A watcher on
/// such a stream has nothing to wait for: every re-open met the same failure again, once a minute, and
/// the sixth in a row was reported at Error as "a sustained outage of its source". Where the stream
/// still held a value it replayed that first, which reset the pacing: the watcher then ran its work on
/// the stale value once a second.
/// </summary>
public class HubWatcherStopsWithAFailedHubTest(ITestOutputHelper output) : HubTestBase(output)
{
    private record Own(string Id);

    private record Broken(string Id);

    private int loads;

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => configuration.WithPostingIdentity(PostingIdentity.System)
            .AddData(data => data
                .AddSource(source => source.WithType<Own>(t => t
                    .WithKey(i => i.Id)
                    .WithInitialData(() => Observable.Return<IEnumerable<Own>>([new Own("one")]))))
                // Refused once, at the start. Any later load would succeed.
                .AddSource(source => source.WithType<Broken>(t => t
                    .WithKey(i => i.Id)
                    .WithInitialData(() => Interlocked.Increment(ref loads) == 1
                        ? Observable.Throw<IEnumerable<Broken>>(new UnauthorizedAccessException("refused"))
                        : Observable.Return<IEnumerable<Broken>>([new Broken("one")])))));

    private async Task<IMessageHub> FailedHost(CancellationToken cancellationToken)
    {
        var hub = GetHost();
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Select(_ => hub.GetWorkspace().DataContext.InitializationError)
            .Should().Within(TestTimeouts.Convergence).Match(e => e is not null,
                "the refused load leaves the hub FAILED", cancellationToken);
        return hub;
    }

    /// <summary>Holds each scheduled re-open so the test runs it; nothing waits on a clock.</summary>
    private sealed class Reopens
    {
        public ConcurrentQueue<Action> Pending { get; } = new();

        public IDisposable Schedule(Action reopen)
        {
            Pending.Enqueue(reopen);
            return Disposable.Empty;
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AWatcherOnItsOwnFailedHub_Stops_AndSaysTheHubFailed()
    {
        var hub = await FailedHost(TestContext.Current.CancellationToken);
        var log = new RecordingLogger();
        var reopens = new Reopens();
        var delivered = 0;
        using var watcher = ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub, () => hub.GetWorkspace().GetStream(typeof(Own)), _ => Interlocked.Increment(ref delivered),
            log, "test watcher", scheduleReEstablish: reopens.Schedule);

        var ct = TestContext.Current.CancellationToken;
        await log.Said(ct, l => l.Text.Contains("test watcher", StringComparison.Ordinal));
        for (var i = 0; i < 8 && reopens.Pending.TryDequeue(out var reopen); i++)
            reopen();

        foreach (var line in log.Lines)
            Output.WriteLine($"{line.Level}: {line.Text}");
        delivered.Should().BeLessThanOrEqualTo(1, "the value from before the failure is not worked on again and again");
        loads.Should().Be(1, "the premise: a failed hub never loads again, so a re-open has nothing new to read");
        log.Lines.Should().NotContain(l => l.Level >= LogLevel.Error, "the hub's failure is already reported by the hub");
        log.Lines.Count(l => l.Text.Contains("test watcher", StringComparison.Ordinal))
            .Should().Be(1, "one stop, not one line per re-open");
        reopens.Pending.Should().BeEmpty("nothing is scheduled for a hub that stays failed");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnyOtherFault_OnTheSameFailedHub_IsStillRetried()
    {
        var hub = await FailedHost(TestContext.Current.CancellationToken);
        var openings = 0;
        var delivered = 0;
        using var watcher = ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub,
            () => Interlocked.Increment(ref openings) == 1
                ? Observable.Throw<int>(new InvalidOperationException("another hub's hiccup"))
                : Observable.Return(1),
            _ => Interlocked.Increment(ref delivered), logger: null, "test watcher",
            scheduleReEstablish: reopen =>
            {
                reopen();
                return Disposable.Empty;
            });

        openings.Should().Be(2, "a source that is not this hub's own failure may recover");
        delivered.Should().Be(1);
    }

    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Lines { get; } = new();

        public Task Said(CancellationToken cancellationToken, Func<(LogLevel Level, string Text), bool> line)
            => Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
                .Select(_ => Lines.Any(line))
                .Should().Within(TestTimeouts.Convergence)
                .Match(said => said, "the watcher reports the fault", cancellationToken);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
