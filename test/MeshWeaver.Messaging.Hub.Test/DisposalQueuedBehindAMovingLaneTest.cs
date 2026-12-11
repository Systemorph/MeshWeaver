using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// A hub QUEUED behind a mass teardown on the disposal lane is waiting, not deadlocked (#8709).
///
/// <para><b>Measured.</b> memex-cloud, 2026-12-01 00:00–00:06Z: a wave of grain deactivations tore
/// down thousands of <c>sync/*</c> hubs at once, the 64-thread lane was full and its queue ran to
/// 2,517 drains, and 436 Error records (433 of them this pump verdict) logged <c>DISPOSAL DEADLOCK DETECTED … drainsAwaitingScheduler=1
/// on disposal-lane</c> at Error (event 7316) — one red-log incident. Within three seconds of each
/// wave the queue had fallen to ~100 and the lane's own report (a Warning only once a holder is old)
/// never fired: every hub was waiting its FIFO turn on a lane that never stopped finishing drains.</para>
///
/// <para><b>What this builds.</b> A fake lane whose scheduler HOLDS the victim's drain (so the hub
/// reads <c>drainsAwaitingScheduler=1, drainsInFlight=0</c> for a whole stall budget, exactly the
/// production shape) while its finished-drain counter keeps rising — other hubs' teardowns completing
/// ahead of it. The verdict must be the Information <c>[DISPOSE-QUEUED]</c> line, not the Error.
/// <b>Negative control:</b> the same lane with a counter that does not move is a stalled lane, and
/// the Error 7316 pump verdict must still fire.</para>
/// </summary>
public class DisposalQueuedBehindAMovingLaneTest : HubTestBase
{
    private readonly Capture capture = new();
    private readonly FakeLane lane = new();

    public DisposalQueuedBehindAMovingLaneTest(ITestOutputHelper output) : base(output)
    {
        Services.AddSingleton<IDisposalDrainScheduler>(lane);
        // A provider-specific rule: the shared appsettings' "MeshWeaver": "Warning" would otherwise
        // cut the Information verdict off before this provider sees it.
        Services.AddLogging(l =>
        {
            l.Services.AddSingleton<ILoggerProvider>(capture);
            l.AddFilter<Capture>(null, LogLevel.Information);
        });
    }

    private record Ping : IRequest<Pong>;

    private record Pong;

    [Fact(Timeout = 120_000)]
    public async Task AHubQueuedBehindALaneThatKeepsFinishingDrains_IsReportedAsQueued_NotAsADeadlock()
    {
        lane.Moving = true;
        var verdict = await DisposeWithTheLaneHolding("queued-behind-burst", TestContext.Current.CancellationToken,
            e => e.Message.Contains("[DISPOSE-QUEUED]", StringComparison.Ordinal));

        verdict.Level.Should().Be(LogLevel.Information,
            "a hub waiting its FIFO turn on a lane that is finishing other drains is a wait — an Error "
            + "per hub filed 436 of them as one deadlock incident (#8709)");
        capture.Entries.Where(e => e.Level >= LogLevel.Error && e.Message.Contains("DISPOSAL DEADLOCK DETECTED"))
            .Should().BeEmpty("the lane moved in the budget, so the pump verdict has nothing to report");
    }

    /// <summary>
    /// The queue wait is BOUNDED: a drain a moving lane never reaches (lost, or starved by an unfair
    /// scheduler) is an Error again after <see cref="DisposalStallRules.MaxQueuedBudgets"/> budgets —
    /// it must not stay at Information forever.
    /// </summary>
    [Fact(Timeout = 150_000)]
    public async Task AHubQueuedPastTheBound_IsAnErrorAgain()
    {
        lane.Moving = true;
        var verdict = await DisposeWithTheLaneHolding("queued-past-the-bound", TestContext.Current.CancellationToken,
            e => e.Level >= LogLevel.Error && e.Message.Contains("DISPOSAL DEADLOCK DETECTED"),
            within: TimeSpan.FromSeconds(120));

        verdict.EventId.Should().Be(7316);
        capture.Entries.Count(e => e.Message.Contains("[DISPOSE-QUEUED]"))
            .Should().Be(DisposalStallRules.MaxQueuedBudgets,
                "every budget up to the bound is a queue wait; the one after it is the pump verdict");
    }

    [Fact(Timeout = 120_000)]
    public async Task AHubQueuedOnALaneThatFinishesNothing_StillGetsThePumpVerdict()
    {
        lane.Moving = false;
        var verdict = await DisposeWithTheLaneHolding("queued-on-stalled-lane", TestContext.Current.CancellationToken,
            e => e.Level >= LogLevel.Error && e.Message.Contains("DISPOSAL DEADLOCK DETECTED"));

        verdict.EventId.Should().Be(7316, "negative control: a lane that finished no drain in the "
            + "whole budget is a stalled scheduler, and the pump verdict must still name it");
        verdict.Message.Should().Contain("drainsAwaitingScheduler=1");
        // The pump verdict is the Error that files as the incident (#8828), so it carries who asked for the
        // teardown and how the process pool stood: [QUIESCE-START] holds the first, at Information only.
        verdict.Message.Should().Contain("TEARDOWN: requested by ",
            "the Error names who asked for the teardown, and the Information line that carries it is not filed");
        verdict.Message.Should().Contain("PROCESS POOL: threads=",
            "the Error measures the process pool instead of asserting a starved one");
        verdict.Message.Should().Contain("pendingWork=",
            "the queued-work count is what tells a starved pool from a wedged activation, so the Error carries it");
        verdict.Message.Should().Contain("completed=",
            "the completed-work count shows whether the pool is still turning, beside the queued work");
        capture.Entries.Should().NotContain(e => e.Message.Contains("[DISPOSE-QUEUED]"),
            "nothing finished on the lane, so 'queued behind other teardowns' would be a guess");
    }

    private async Task<Entry> DisposeWithTheLaneHolding(string id, CancellationToken ct, Func<Entry, bool> match,
        TimeSpan? within = null)
    {
        var victim = (MessageHub)Mesh.GetHostedHub(new Address("sync", id), c => c
            .WithPostingIdentity(PostingIdentity.System)
            .WithHandler<Ping>((h, d) =>
            {
                h.Post(new Pong(), o => o.ResponseFor(d));
                return d.Processed();
            }), HostedHubCreation.Always)!;
        try
        {
            await victim.Observe(new Ping(), o => o.WithTarget(victim.Address))
                .Should().Within(TestTimeouts.Quick)
                .Emit("the hub must be Started before its teardown is put on the lane", cancellationToken: ct);

            // 🚨 The Pong reaches the caller BEFORE the drain that sent it has left its loop. A
            // ShutdownRequest posted while that drain still runs is dequeued by it, on the hub's
            // ordinary scheduler, and never reaches the lane: the teardown then runs to the end
            // without a stall, no verdict is ever written, and the wait below times out (measured
            // under load: [QUIESCE-START] 6 ms after the test began, no verdict in 30 s). So the
            // pump must be IDLE — nothing queued, no drain running — before the lane takes over.
            await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L)
                .Select(_ => victim.GetDisposalDiagnostics())
                .Should().Within(TestTimeouts.Quick)
                .Match(d => d.Contains("Queue(buffer=0,", StringComparison.Ordinal)
                            && d.Contains(",drainsInFlight=0,", StringComparison.Ordinal)
                            && d.Contains(",draining=False,", StringComparison.Ordinal)
                            && !d.Contains(" Executing(", StringComparison.Ordinal),
                    "precondition: the drain that answered the Ping has finished, so the teardown's "
                    + "first drain is the lane's to hold", ct);

            // From Dispose() on, the hub's drains go to the lane — which holds them.
            lane.Hold();
            victim.Dispose();
            victim.RunLevel.Should().Be(MessageHubRunLevel.Started,
                "precondition: the lane holds the ShutdownRequest's drain, so no phase has run yet");

            var verdict = await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
                .Select(_ => capture.Entries.FirstOrDefault(e => e.Message.Contains(victim.Address.ToString()) && match(e)))
                .Where(e => e is not null)
                .Select(e => e!)
                .FirstAsync()
                .Timeout(within ?? TimeSpan.FromSeconds(30))
                .Await(ct);
            Output.WriteLine($"{verdict.Level} {verdict.EventId}: {verdict.Message}");
            return verdict;
        }
        finally
        {
            lane.Release();
            await victim.DisposalCompleted.FirstOrDefaultAsync().Await(ct)
                .WaitAsync(TestTimeouts.Convergence, ct);
        }
    }

    internal sealed record Entry(LogLevel Level, int EventId, string Message);

    /// <summary>
    /// A disposal lane the test steers: its scheduler holds every drain while <see cref="Hold"/> is in
    /// force, and <see cref="DrainsCompleted"/> rises on every read while <see cref="Moving"/> — other
    /// hubs' drains finishing ahead of the held one.
    /// </summary>
    private sealed class FakeLane : IDisposalDrainScheduler
    {
        private readonly HoldingScheduler scheduler = new();
        private long completed;

        public volatile bool Moving;

        public TaskScheduler Scheduler => scheduler;

        public long DrainsCompleted => Moving ? Interlocked.Increment(ref completed) : Interlocked.Read(ref completed);

        public string DescribeState() => $"fake lane: drainsCompleted={Interlocked.Read(ref completed)}";

        public void Hold() => scheduler.Hold();

        public void Release() => scheduler.Release();
    }

    private sealed class HoldingScheduler : TaskScheduler
    {
        private readonly Lock gate = new();
        private readonly Queue<Task> held = new();
        private bool holding;

        public void Hold()
        {
            lock (gate)
                holding = true;
        }

        public void Release()
        {
            Task[] flush;
            lock (gate)
            {
                holding = false;
                flush = held.ToArray();
                held.Clear();
            }
            foreach (var task in flush)
                Dispatch(task);
        }

        protected override void QueueTask(Task task)
        {
            lock (gate)
            {
                if (holding)
                {
                    held.Enqueue(task);
                    return;
                }
            }
            Dispatch(task);
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks()
        {
            lock (gate)
                return held.ToArray();
        }

        private void Dispatch(Task task) =>
            ThreadPool.UnsafeQueueUserWorkItem(_ => TryExecuteTask(task), null);
    }

    internal sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<Entry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capturing(Entries);

        public void Dispose() { }

        private sealed class Capturing(ConcurrentQueue<Entry> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Information)
                    return;
                var message = formatter(state, exception);
                if (message.Contains("DISPOSAL DEADLOCK DETECTED", StringComparison.Ordinal)
                    || message.Contains("[DISPOSE-", StringComparison.Ordinal))
                    sink.Enqueue(new Entry(logLevel, eventId.Id, message));
            }
        }
    }
}
