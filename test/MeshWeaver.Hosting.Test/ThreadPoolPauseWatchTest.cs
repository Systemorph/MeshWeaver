using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The <c>[POOLPAUSE]</c> line (MeshWeaver#5388): Orleans reports a late ThreadPool start of one second
/// or more without saying why. Each cause has its own numbers, and the line must name the right one.
/// </summary>
public class ThreadPoolPauseWatchTest
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(250);

    private static ProcessLivenessSample At(double seconds, double gcPause = 0, long completed = 0, long pending = 0) =>
        new(1, TimeSpan.FromSeconds(seconds), 0, 0, gcPause > 0 ? 1 : 0, TimeSpan.FromSeconds(gcPause),
            1L << 30, true, 16, pending, completed);

    private static ThreadPoolPauseWatch Watch(Func<ThreadPoolQueueCensus>? census = null, Func<string>? holders = null) =>
        new(Slice, census ?? (() => throw new InvalidOperationException("no census expected")),
            readHolders: holders ?? (() => throw new InvalidOperationException("nothing is read while all is well")));

    [Fact]
    public void AGarbageCollection_IsNamed_WhenItCoversThePause()
    {
        var watch = Watch();
        watch.Observe(At(10), TimeSpan.Zero, null).Should().BeNull();

        var line = watch.Observe(At(14.25, gcPause: 3.9), TimeSpan.Zero, TimeSpan.FromSeconds(4));

        line.Should().StartWith("[POOLPAUSE] 4.00s: garbage collection stopped the process.");
        line.Should().Contain("gcPause=+3.90s").And.Contain("gen2=+1");
    }

    [Fact]
    public void AStoppedProcess_WithoutGarbageCollection_IsNotBlamedOnThePool()
    {
        var watch = Watch();
        watch.Observe(At(10), TimeSpan.Zero, null);

        watch.Observe(At(13.25, gcPause: 0.05), TimeSpan.Zero, TimeSpan.FromSeconds(3))
            .Should().StartWith("[POOLPAUSE] 3.00s: the whole process was stopped, and garbage collection does not account for it");
    }

    /// <summary>The heartbeat thread keeps its cadence, so the process ran; only the pool was late.</summary>
    [Theory]
    [InlineData(15, "its threads were blocked or in long work")]
    [InlineData(900, "its queue was longer than it could start in time")]
    public void ALatePoolInARunningProcess_SaysWhetherItFinishedWork_AndWhatWasQueued(long completed, string cause)
    {
        var censuses = 0;
        var readings = 0;
        var census = ThreadPoolQueueCensus.Of(new List<object> { new Action(() => { }) }, 10);
        var watch = Watch(() =>
        {
            censuses++;
            return census;
        }, () => " heldBy=" + ++readings);
        watch.Observe(At(10), TimeSpan.Zero, null);
        for (var waited = 0.25; waited < 2; waited += 0.25)
            watch.Observe(At(10 + waited, completed: completed, pending: 50), TimeSpan.FromSeconds(waited), null).Should().BeNull();

        var line = watch.Observe(At(12, completed: completed + 5000), TimeSpan.Zero, TimeSpan.FromSeconds(1.9));

        line.Should().Contain(cause);
        line.Should().Contain($"poolCompleted=+{completed} ", "what finishes once the block has ended is not progress during it");
        line.Should().EndWith(" heldBy=1" + census.Render(), "what holds the threads is read with the census, once");
        censuses.Should().Be(1, "the queue is read once per pause, while it is still backed up");
    }

    /// <summary>The probe had already started when the process stopped, so its own wait shows nothing.</summary>
    [Fact]
    public void AStopThatFallsBetweenTwoProbes_IsStillReported()
    {
        var watch = Watch();
        watch.Observe(At(10), TimeSpan.Zero, null);

        watch.Observe(At(12.75, gcPause: 2.4), TimeSpan.Zero, TimeSpan.FromMilliseconds(1))
            .Should().StartWith("[POOLPAUSE] 2.50s: garbage collection stopped the process.");
    }

    [Fact]
    public void APauseUnderASecond_IsNotReported_AndDoesNotLeakIntoTheNextOne()
    {
        var watch = Watch();
        watch.Observe(At(10), TimeSpan.Zero, null);
        watch.Observe(At(11.1, gcPause: 0.8), TimeSpan.Zero, TimeSpan.FromSeconds(0.8)).Should().BeNull();

        watch.Observe(At(13.35, gcPause: 0.8), TimeSpan.Zero, TimeSpan.FromSeconds(2))
            .Should().Contain("the whole process was stopped").And.Contain("gcPause=+0.00s");
    }

    [Fact]
    public void TheProbe_MeasuresItsWaitToTheMomentItStarted_NotToThePollThatNoticed()
    {
        var now = TimeSpan.FromSeconds(100);
        var queued = new List<Action>();
        var probe = new ThreadPoolQueueProbe(callback => { queued.Add(callback); return true; }, () => now);
        probe.Poll(now);
        probe.FinishedWait.Should().BeNull();

        now = TimeSpan.FromSeconds(101.5);
        queued[0]();
        probe.Poll(TimeSpan.FromSeconds(104));

        probe.FinishedWait.Should().Be(TimeSpan.FromSeconds(1.5));
        probe.Poll(TimeSpan.FromSeconds(105));
        probe.FinishedWait.Should().BeNull("the next probe is still waiting");
    }

    /// <summary>
    /// The heartbeat a portal runs, on the real ThreadPool with every worker parked for two seconds: the
    /// line must be written, and must say the threads were held.
    /// </summary>
    [Fact]
    public async Task TheHeartbeat_ReportsARealPauseOfTheRealPool()
    {
        var ct = TestContext.Current.CancellationToken;
        using var lines = new ReplaySubject<string>();
        await using var host = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddLogging(logging => logging.AddProvider(new LinesProvider(lines)))
            .AddSingleton(new IoPoolRegistry())
            .AddProcessLivenessHeartbeat()
            .BuildServiceProvider();
        var heartbeat = host.GetServices<IHostedService>().Single();
        host.GetRequiredService<ReadRecheckCounters>().QueuedOnOpen();
        var released = 0;
        await heartbeat.StartAsync(ct);
        using var subscribed = host.GetRequiredService<IoPoolRegistry>().Get(IoPoolNames.Query)
            .SubscribeThroughPool(Observable.Create<int>(_ =>
            {
                SpinWait.SpinUntil(() => Volatile.Read(ref released) == 1, TestTimeouts.Convergence);
                return Disposable.Empty;
            })).Subscribe();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => host.GetRequiredService<IoPoolRegistry>().TotalInFlight == 1, TestTimeouts.Convergence),
                "the subscribe holds its thread before the others are parked");
            // More parked items than threads the pool can add in the time, so the probe stays behind them.
            var parkers = ThreadPool.ThreadCount + 64;
            for (var i = 0; i < parkers; i++)
                ThreadPool.UnsafeQueueUserWorkItem(
                    _ => SpinWait.SpinUntil(() => Volatile.Read(ref released) == 1, TestTimeouts.Convergence), null);
            Thread.Sleep(TimeSpan.FromSeconds(2.5));
            Volatile.Write(ref released, 1);

            await lines.Where(line => line.StartsWith("[POOLPAUSE]", StringComparison.Ordinal))
                .Take(1)
                .Should().Within(TestTimeouts.Convergence).Match(
                    line => line.Contains("its threads were blocked or in long work", StringComparison.Ordinal)
                        && line.Contains(" cpu=", StringComparison.Ordinal) && line.Contains(" hubWork=0.00s", StringComparison.Ordinal)
                        && line.Contains(" ioPools=Query running=1 waiting=0 onPoolThreads=1 longest="
                            + $"{nameof(ThreadPoolPauseWatchTest)}.{nameof(TheHeartbeat_ReportsARealPauseOfTheRealPool)}/poolThread ", StringComparison.Ordinal)
                        && line.Contains("[READRECHECK] since start:", StringComparison.Ordinal),
                    "every worker was parked while the heartbeat thread ran on time; processor time, hub work, what held the threads and the read re-checks are printed", ct);
        }
        finally
        {
            Volatile.Write(ref released, 1);
            await heartbeat.StopAsync(ct);
        }
    }

    private sealed class LinesProvider(IObserver<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.OnNext(formatter(state, exception));
        public void Dispose() { }
    }
}
