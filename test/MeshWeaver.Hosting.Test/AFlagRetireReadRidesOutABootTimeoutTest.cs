using System;
using System.Collections.Generic;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A timed-out install-record read is re-asked, not this boot's verdict</b> (#8747).
///
/// <para>On the public instance, 2026-12-02 09:36Z, a pod booting during a roll timed out its flag
/// retire's install-record read after the 30 s budget. The process was healthy, and 51 other reads on the
/// same pod timed out the same way while the owners activated. The pass logged
/// <c>[FlagRetire] … could not be retired this boot: The operation has timed out.</c> at Error and
/// left every flag-declared-off package installed until the next boot. The read now rides out
/// timeouts with backoff: a retried attempt is a Warning, and only an exhausted read fails, which the
/// caller reports at Error. Anything that is not a timeout fails at once.</para>
/// </summary>
public class AFlagRetireReadRidesOutABootTimeoutTest
{
    private static readonly Func<int, TimeSpan> NoPause = _ => TimeSpan.Zero;

    /// <summary>Records what was logged, by level.</summary>
    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>A read that times out <paramref name="timeouts"/> times, then answers <paramref name="answer"/>.</summary>
    private static (Func<IObservable<string>> Read, Func<int> Calls) FlakyRead(int timeouts, string answer)
    {
        var calls = 0;
        return (() => Observable.Defer(() => Interlocked.Increment(ref calls) <= timeouts
                ? Observable.Throw<string>(new TimeoutException("The operation has timed out."))
                : Observable.Return(answer)),
            () => Volatile.Read(ref calls));
    }

    /// <summary>The production shape: the first attempt times out, the second answers.</summary>
    [Fact]
    public async Task OneTimeout_IsRetried_AndTheAnswerArrives()
    {
        var logger = new RecordingLogger();
        var (read, calls) = FlakyRead(timeouts: 1, answer: "records");

        var result = await DeclaredDisabledRetirement
            .RetryTransientRead(read, logger, attempts: 3, NoPause, ImmediateScheduler.Instance)
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);

        result.Should().Be("records");
        calls().Should().Be(2, "one timed-out attempt, then the one that answered");
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("attempt 1/3"),
            "the retried timeout is said at Warning, naming the attempt");
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Error,
            "a read that answered on a later attempt is not an error");
    }

    /// <summary>Every attempt times out: the read fails after exactly the configured attempts.</summary>
    [Fact]
    public async Task EveryAttemptTimingOut_FailsAfterTheLastAttempt()
    {
        var logger = new RecordingLogger();
        var (read, calls) = FlakyRead(timeouts: int.MaxValue, answer: "never");

        var act = async () => await DeclaredDisabledRetirement
            .RetryTransientRead(read, logger, attempts: 3, NoPause, ImmediateScheduler.Instance)
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);

        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain("on any of 3 attempt(s)",
            "the Error the caller logs must say the read was retried, not just 'timed out'");
        calls().Should().Be(3);
        logger.Entries.FindAll(e => e.Level == LogLevel.Warning).Should().HaveCount(2,
            "attempts 1 and 2 are retried; the third is the caller's to report");
    }

    /// <summary>A fault that is not a timeout is not transient: no retry, no Warning.</summary>
    [Fact]
    public async Task ANonTimeoutFault_FailsAtOnce()
    {
        var logger = new RecordingLogger();
        var calls = 0;
        IObservable<string> Read() => Observable.Defer(() =>
        {
            Interlocked.Increment(ref calls);
            return Observable.Throw<string>(new InvalidOperationException("the install record X could not be read"));
        });

        var act = async () => await DeclaredDisabledRetirement
            .RetryTransientRead(Read, logger, attempts: 3, NoPause, ImmediateScheduler.Instance)
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
        Volatile.Read(ref calls).Should().Be(1, "an unreadable record is a real fault, decided over at once");
        logger.Entries.Should().BeEmpty();
    }

    /// <summary>The backoff grows: 5 s after the first timeout, 10 s after the second.</summary>
    [Fact]
    public void TheBackoffDoubles()
    {
        DeclaredDisabledRetirement.ReadBackoff(1).Should().Be(TimeSpan.FromSeconds(5));
        DeclaredDisabledRetirement.ReadBackoff(2).Should().Be(TimeSpan.FromSeconds(10));
        DeclaredDisabledRetirement.ReadAttempts.Should().Be(3);
    }
}
