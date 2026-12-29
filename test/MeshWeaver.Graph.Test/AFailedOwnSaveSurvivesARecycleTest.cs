using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A FAILED STORE WRITE OF A NODE'S OWN SAVE IS NEVER DROPPED.</b>
///
/// <para>The per-node hub persists its own node through a sampler: each sampled state is posted as a
/// <c>SaveMeshNodeRequest</c>, marked "requested" the moment the hub accepts it, and written by
/// <c>MeshDataSource.WriteSampledNode</c>. A write that FAILED in the store only logged a warning — and
/// because the state was already marked requested, the dispose-time flush (which persists only
/// UNSAVED states) skipped it too. The committed change then lived only in RAM: a recycle tore the hub
/// down, the next activation loaded the OLDER row, and the change was silently gone.</para>
///
/// <para>The fault is injected at the storage adapter — the outermost layer of the production chain —
/// and fires exactly ONCE, for the one path under test (a <c>FailOperations(path, Write, times: 1)</c>
/// of the shared <see cref="FaultInjectingStorageAdapter"/>). The negative control runs the identical
/// sequence with no fault armed, so a pass there proves the recycle path itself is sound and the
/// difference is the failed write.</para>
/// </summary>
public class AFailedOwnSaveSurvivesARecycleTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    // ——— fault injection —————————————————————————————————————————————————————————————————

    /// <inheritdoc />
    /// <remarks>The injector wraps the OUTERMOST storage registration (the whole production chain),
    /// so the per-node hub's own save is the call that faults.</remarks>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder).AddFaultInjectingStorageOverTheChain()
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(closingLines)
                .AddLogging(logging => logging.AddFilter("MeshWeaver.Graph.SaveMeshNodeHandler", LogLevel.Debug)));

    private readonly ClosingLines closingLines = new();

    private FaultInjectingStorageAdapter Injector => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    // ——— helpers —————————————————————————————————————————————————————————————————————————

    private static string NewId() => "fos" + Guid.NewGuid().ToString("N")[..8];

    private string? TextOf(MeshNode? node) => node?.ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)?.Content;

    private IStorageAdapter Store => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();

    /// <summary>Re-reads the DURABLE row until it carries <paramref name="text"/> — what a recycle reloads.</summary>
    private Task<MeshNode?> DurableRowCarries(string path, string text, string because)
        => Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .SelectMany(_ => Store.Read(path, Mesh.JsonSerializerOptions).Take(1))
            .Where(n => TextOf(n) == text)
            .Should().Within(60.Seconds()).Emit(because, cancellationToken: TestContext.Current.CancellationToken);

    /// <summary>Creates a page, waits until its row is durable, and returns it with its live hub.</summary>
    private async Task<(string Path, IMessageHub Hub)> LivePage(CancellationToken ct)
    {
        var id = NewId();
        var path = $"{TestPartition}/{id}";
        var meshService = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        await meshService.CreateNode(new MeshNode(id, TestPartition)
            {
                Name = id,
                NodeType = "Markdown",
                State = MeshNodeState.Active,
                Content = new MarkdownContent { Content = "v1" },
            })
            .Take(1).Should().Within(60.Seconds()).Emit("the page must exist first", cancellationToken: ct);
        await DurableRowCarries(path, "v1", "the created row is durable");

        await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null && TextOf(n) == "v1")
            .Should().Within(60.Seconds()).Emit("the node's hub serves the created state", cancellationToken: ct);
        var before = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never);
        before.Should().NotBeNull("the node's hub is activated before the change");
        return (path, before!);
    }

    /// <summary>
    /// Creates a page, waits until its row is durable and its hub is live, then changes it through the
    /// OWNER's own data change (the sampler route, not a patch's post-commit flush), optionally with
    /// the store armed to fail that save once, and recycles the hub.
    /// </summary>
    private async Task<string> ChangeThenRecycle(bool failTheSave, int failures = 1)
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, before) = await LivePage(ct);

        // ONE write of the path fails, then the switch releases itself: every later write — the
        // re-attempt — goes through. The reservation is atomic, so two racing writes cannot both fail.
        var fault = failTheSave
            ? Injector.FailOperations(path, StorageLegs.Write,
                p => new InvalidOperationException($"injected store failure for {p} (AFailedOwnSaveSurvivesARecycleTest)"),
                times: failures)
            : null;

        // The change is the OWNER's own write — the route the persistence sampler persists (a
        // client's patch is written by the post-commit flush instead, which answers its caller).
        await before.GetWorkspace().GetMeshNodeStream()
            .Update(n => n with { Content = new MarkdownContent { Content = "v2" } })
            .Take(1).Should().Within(60.Seconds()).Emit("the owner commits its own change", cancellationToken: ct);
        await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null && TextOf(n) == "v2")
            .Should().Within(60.Seconds()).Emit("the change is live", cancellationToken: ct);

        if (fault is not null)
        {
            await fault.Arrivals.Should().Within(60.Seconds())
                .Emit("the sampled save reached the store and was failed once", cancellationToken: ct);
            if (failures == 1)
                fault.IsClosed.Should().BeFalse("a one-shot fault releases itself with its one application");
        }
        else
        {
            await DurableRowCarries(path, "v2", "with a healthy store the sampled save lands");
        }

        await RequestHub
            .RecycleNode(path, reason: "AFailedOwnSaveSurvivesARecycleTest: re-activate the node from its durable row")
            .Take(1)
            .Should().Within(90.Seconds()).Emit("the recycled address answers again", cancellationToken: ct);
        Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)
            .Should().NotBeSameAs(before, "the recycle replaced the activation, so what it serves was RE-READ");
        return path;
    }

    // ——— the guards ——————————————————————————————————————————————————————————————————————

    /// <summary>
    /// 🚨 THE GUARD. The store refuses the own save once; the hub is recycled. The change must be in
    /// the durable row and served by the fresh activation — never the older row.
    /// </summary>
    [Fact(Timeout = 240000)]
    public async Task AFailedOwnSave_IsReattempted_SoARecycleServesTheChange()
    {
        var path = await ChangeThenRecycle(failTheSave: true);

        await DurableRowCarries(path, "v2",
            "a save the store failed is re-attempted (at the latest by the dispose flush) — never dropped");
        await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null && TextOf(n) == "v2")
            .Should().Within(60.Seconds()).Emit("the re-activated hub serves the change, not the older row",
                cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// 🚨 #9034: the store fails the save again WHILE the hub is closing. The hub holds the only copy and
    /// nothing follows its last flush, so one attempt there is not enough: on control, 2026-12-27, a save
    /// failed during a replica stop and the next activation continued from the older row.
    /// </summary>
    [Fact(Timeout = 240000)]
    public async Task AStoreThatFailsTheClosingHubToo_IsAskedAgain_SoTheChangeIsKept()
    {
        var path = await ChangeThenRecycle(failTheSave: true, failures: 5);

        await DurableRowCarries(path, "v2", "a closing hub attempts its last state until the store takes it");
        await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null && TextOf(n) == "v2")
            .Should().Within(60.Seconds()).Emit("the re-activated hub serves the change",
                cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The sampled write is cut off without an answer, and every write after it meets a closed lane. The
    /// closing hub must not call the state lost: the first write may have been stored. Through a real hub,
    /// because this holds only while the saved instance IS the tracked one (#10393).
    /// </summary>
    [Fact(Timeout = 240000)]
    public async Task ASampledWriteCutOffBeforeTheHubCloses_IsReportedAsNotConfirmed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, hub) = await LivePage(ct);
        var writes = 0;
        using var fault = Injector.FailOperations(path, StorageLegs.Write,
            _ => Interlocked.Increment(ref writes) == 1
                ? new OperationCanceledException()
                : new ObjectDisposedException("write lane"));

        await hub.GetWorkspace().GetMeshNodeStream()
            .Update(n => n with { Content = new MarkdownContent { Content = "v2" } })
            .Take(1).Should().Within(60.Seconds()).Emit("the owner commits its own change", cancellationToken: ct);
        await fault.Arrivals.Should().Within(60.Seconds())
            .Emit("the sampled save reached the store and was cut off", cancellationToken: ct);
        hub.Dispose();

        await closingLines.Of(path).Should().Within(60.Seconds()).Match(
            line => line.Contains("NOT CONFIRMED"), "the write cut off first may have been stored", ct);
        writes.Should().BeGreaterThan(1, "the closing hub's own attempt met the closed lane");
    }

    /// <summary>
    /// 🚨 #9684, control 2026-12-28 12:42Z: a remote update is stored by its own write, so the hub's second save
    /// of the same state is dropped. Minutes later the replica stops, the lanes are closed, and the closing hub
    /// wrote that state again and reported it as NOT SAVED although the store had held it all along.
    /// </summary>
    [Fact(Timeout = 240000)]
    public async Task AStateTheStoreTookLongBeforeTheStop_IsNeitherWrittenAgainNorCalledALoss()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, hub) = await LivePage(ct);

        await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Update(n => n with { Content = new MarkdownContent { Content = "v2" } })
            .Take(1).Should().Within(60.Seconds()).Emit("a remote update, answered once it is stored", cancellationToken: ct);
        await DurableRowCarries(path, "v2", "the update's own write stored it");
        await closingLines.Skipped(path).Should().Within(60.Seconds())
            .Match(_ => true, "the hub's second save of the stored state is dropped", ct);

        // Time passes: the registry forgets a stored version after 30 s.
        Mesh.ServiceProvider.GetRequiredService<PostCommitFlushRegistry>().Forget(path);
        var refused = 0;
        using var closedLane = Injector.FailOperations(path, StorageLegs.Write, _ =>
        {
            Interlocked.Increment(ref refused);
            return new ObjectDisposedException("write lane");
        });
        hub.Dispose();
        await ((MessageHub)hub).DisposeActionsSettled.Should().Within(60.Seconds())
            .Emit("the closing hub's last flush has ended", cancellationToken: ct);

        refused.Should().Be(0, "the store already holds this state, so there is nothing left to write");
        closingLines.Seen(path).Should().BeEmpty("nothing was lost");
    }

    /// <summary>The counterpart: a state the store never took is still written, and still named when it is lost.</summary>
    [Fact(Timeout = 240000)]
    public async Task AStateNewerThanTheStoredOne_IsStillCalledALossWhenTheLaneIsClosed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, hub) = await LivePage(ct);
        await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Update(n => n with { Content = new MarkdownContent { Content = "v2" } })
            .Take(1).Should().Within(60.Seconds()).Emit("a remote update, answered once it is stored", cancellationToken: ct);
        await closingLines.Skipped(path).Should().Within(60.Seconds())
            .Match(_ => true, "the hub's second save of the stored state is dropped", ct);

        using var closedLane = Injector.FailOperations(path, StorageLegs.Write,
            _ => new ObjectDisposedException("write lane"));
        await hub.GetWorkspace().GetMeshNodeStream()
            .Update(n => n with { Content = new MarkdownContent { Content = "v3" } })
            .Take(1).Should().Within(60.Seconds()).Emit("the owner commits a newer state", cancellationToken: ct);
        hub.Dispose();

        await closingLines.Of(path).Should().Within(60.Seconds()).Match(
            line => line.Contains("NOT SAVED"), "the store never took v3", ct);
    }

    /// <summary>
    /// 🚨 #9684: a hub can stay open longer than a stopping replica waits, because a hosted hub holds it, while
    /// no write is running or queued. A state that commits in that time must not wait for the last flush, which
    /// then meets a closed write lane: it is stored at once, while the hub is still held open.
    /// </summary>
    [Fact(Timeout = 240000)]
    public async Task AStateCommittedWhileAHostedHubHoldsTheCloseOpen_IsStoredBeforeTheHubHasClosed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, hub) = await LivePage(ct);
        var workspace = hub.GetWorkspace();
        var store = workspace.DataContext.GetDataSourceForType(typeof(MeshNode))!.GetStreamForPartition(null)!;
        var ownNode = workspace.GetStream(new MeshNodeReference())!;
        // The handlers spin on a flag with a budget, so an assertion that throws first cannot strand their threads.
        int releaseStore = 0, releaseHosted = 0, held = 0;
        try
        {
            var hosted = hub.GetHostedHub(new Address("held", "1"), c => c.WithHandler<Hold>((_, request) =>
            {
                Interlocked.Increment(ref held);
                SpinWait.SpinUntil(() => Volatile.Read(ref releaseHosted) == 1, HeldAtMost);
                return request.Processed();
            }))!;
            hosted.Post(new Hold(), o => o.WithTarget(hosted.Address));
            Func<EntityStore?, ChangeItem<EntityStore>?> busy = _ =>
            {
                Interlocked.Increment(ref held);
                SpinWait.SpinUntil(() => Volatile.Read(ref releaseStore) == 1, HeldAtMost);
                return null;
            };
            store.Update(busy, _ => { });
            await Observable.Interval(TimeSpan.FromMilliseconds(20)).Where(_ => Volatile.Read(ref held) == 2)
                .Should().Within(60.Seconds()).Emit("both hubs are busy", cancellationToken: ct);

            // Queued behind the running write, so it commits only once that one is released.
            using var update = workspace.GetMeshNodeStream()
                .Update(n => n with { Content = new MarkdownContent { Content = "v2" } })
                .Subscribe(_ => { }, _ => { });
            hub.Dispose();
            await ownNode.Hub.DisposalCompleted.Should().Within(60.Seconds())
                .Emit("the own-node stream is gone", cancellationToken: ct);
            Volatile.Write(ref releaseStore, 1);

            await DurableRowCarries(path, "v2", "the state is stored while the hub is still closing");
            hub.RunLevel.Should().Be(MessageHubRunLevel.DisposeHostedHubs, "the hosted hub still holds the close open");
        }
        finally
        {
            Volatile.Write(ref releaseStore, 1);
            Volatile.Write(ref releaseHosted, 1);
        }
    }

    private static readonly TimeSpan HeldAtMost = TimeSpan.FromMinutes(3);

    private sealed record Hold;

    private sealed class ClosingLines : ILoggerProvider, ILogger
    {
        private readonly ReplaySubject<string> lines = new();
        private System.Collections.Immutable.ImmutableList<string> seen = [];
        public IObservable<string> Of(string path) => lines.Where(l => l.Contains($"the closing hub of {path} "));
        public IObservable<string> Skipped(string path) => lines.Where(l => l.Contains($"[SaveMeshNode] skip {path} "));
        public IEnumerable<string> Seen(string path) => seen.Where(l => l.Contains($"the closing hub of {path} "));
        public ILogger CreateLogger(string categoryName)
            => categoryName == "MeshWeaver.Graph.SaveMeshNodeHandler" ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (line.Contains("the closing hub of ") || line.Contains("[SaveMeshNode] skip "))
                lock (lines)
                {
                    seen = seen.Add(line);
                    lines.OnNext(line);
                }
        }
        public void Dispose() { }
    }

    /// <summary>
    /// 🚨 THE QUIET NODE (#9040). The store fails the own save once and then NOTHING else happens: no
    /// further change, no recycle. The state must still reach the durable row. Before the fix only "the
    /// next save or the dispose flush" re-attempted it, so a node that had just reached its LAST state — a
    /// finished queue job on control, 2026-12-24 — stayed behind in the store, and every query kept
    /// answering the older state.
    /// </summary>
    [Fact(Timeout = 240000)]
    public async Task AFailedOwnSave_OfANodeThatNeverChangesAgain_StillReachesTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, hub) = await LivePage(ct);
        var fault = Injector.FailOperations(path, StorageLegs.Write,
            p => new InvalidOperationException($"injected store failure for {p} (quiet node)"), times: 1);

        await hub.GetWorkspace().GetMeshNodeStream()
            .Update(n => n with { Content = new MarkdownContent { Content = "v2" } })
            .Take(1).Should().Within(60.Seconds()).Emit("the owner commits its last change", cancellationToken: ct);
        await fault.Arrivals.Should().Within(60.Seconds())
            .Emit("the sampled save reached the store and was failed once", cancellationToken: ct);

        await DurableRowCarries(path, "v2",
            "a failed save is retried on its own — nothing else will ever save a node that no longer changes");
        Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)
            .Should().BeSameAs(hub, "the same activation persisted it, so no dispose flush did");
    }

    /// <summary>
    /// Negative control: the identical sequence with no fault armed. It must pass, so the guard above
    /// fails only because of the failed write.
    /// </summary>
    [Fact(Timeout = 240000)]
    public async Task WithAHealthyStore_TheChangeSurvivesTheRecycle()
    {
        var path = await ChangeThenRecycle(failTheSave: false);

        await DurableRowCarries(path, "v2", "the durable row carries the change");
        await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null && TextOf(n) == "v2")
            .Should().Within(60.Seconds()).Emit("the re-activated hub serves the change",
                cancellationToken: TestContext.Current.CancellationToken);
    }
}

/// <summary>
/// 🚨 <b>A NODE'S OWN WRITES REACH THE STORE ONE AT A TIME, IN ORDER.</b> The failed-save re-attempt
/// above makes a newer write (or the dispose flush) follow a failed one quickly; if the OLDER write is
/// still in flight on a store whose pool runs writes concurrently and that has no conditional write,
/// it could land after the newer write or the flush and roll the row back. Every own write and the
/// flush are therefore queued on <c>PendingOwnSave.Enqueue</c>: a write starts only once the previous
/// one has terminated, either way. The writes here are hand-driven subjects, so the order is
/// observed exactly — no store, no timing.
/// </summary>
public class OwnWritesAreSerializedTest
{
    [Fact]
    public void AWriteStillInFlight_HoldsBackEveryLaterWriteAndTheFlush()
    {
        var pending = new MeshDataSourceExtensions.PendingOwnSave();
        var v2 = new Subject<Unit>();
        var v3 = new Subject<Unit>();
        var flush = new Subject<Unit>();
        var started = System.Collections.Immutable.ImmutableList<string>.Empty;
        Exception? flushFault = null;

        pending.Enqueue(() => { started = started.Add("v2"); return v2; });
        pending.Enqueue(() => { started = started.Add("v3"); return v3; });
        pending.Enqueue(() => { started = started.Add("flush"); return flush; })
            .Subscribe(_ => { }, ex => flushFault = ex);

        started.Should().Equal(["v2"], "v3 and the flush wait while the older v2 write is still in flight");

        v2.OnError(new InvalidOperationException("v2 failed in the store"));
        started.Should().Equal(["v2", "v3"], "a FAILED write settles its slot too, so the next write runs");

        v3.OnNext(Unit.Default);
        started.Should().Equal(["v2", "v3"], "a write's value is not its termination");
        v3.OnCompleted();
        started.Should().Equal(["v2", "v3", "flush"], "the flush runs only after every earlier write terminated");

        flush.OnError(new InvalidOperationException("flush failed"));
        flushFault.Should().BeOfType<InvalidOperationException>(
            "the queued write's own outcome is replayed to its caller — a failed flush surfaces as a dispose fault");
    }
}

/// <summary>
/// 🚨 <b>A QUEUED SAMPLED WRITE THAT A NEWER QUEUED STATE SUPERSEDES IS SKIPPED</b> (MeshWeaver#9034).
/// While the store's serial lane is slower than the node changes, the sampler queues one whole-row
/// write per sample; on control, thread nodes reached queue depths in the hundreds, every one of them
/// ran, and each pod shutdown failed the whole backlog one Error line at a time. A sampled write now
/// runs only if no later write of a state at least as new is queued behind it. The flush is never
/// skipped, and an OLDER later write never supersedes a newer one.
/// </summary>
public class SupersededOwnWritesAreSkippedTest
{
    private sealed class Probe
    {
        public System.Collections.Immutable.ImmutableList<string> Started = System.Collections.Immutable.ImmutableList<string>.Empty;
        public Func<IObservable<Unit>> Write(string name, IObservable<Unit> outcome)
            => () => { Started = Started.Add(name); return outcome; };
    }

    [Fact]
    public void ABacklogOfSampledWrites_RunsOnlyTheNewest_ThenTheFlush()
    {
        var pending = new MeshDataSourceExtensions.PendingOwnSave();
        var probe = new Probe();
        var inFlight = new Subject<Unit>();
        var completedSkips = 0;

        pending.Enqueue(probe.Write("v1", inFlight), supersedableAtVersion: 1);
        for (var v = 2; v <= 5; v++)
            pending.Enqueue(probe.Write($"v{v}", Observable.Return(Unit.Default)), supersedableAtVersion: v)
                .Subscribe(_ => { }, _ => { }, () => completedSkips++);
        pending.Enqueue(probe.Write("flush", Observable.Return(Unit.Default)));

        probe.Started.Should().Equal(["v1"], "v1 was already running when the backlog queued up behind it");
        inFlight.OnCompleted();

        probe.Started.Should().Equal(["v1", "v5", "flush"],
            "v2..v4 are whole snapshots that v5 replaces; the flush always runs");
        completedSkips.Should().Be(4, "every queued write completes, a skipped one included, so nothing waiting on it hangs");
        pending.SkippedWrites.Should().Be(3);
    }

    [Fact]
    public void ALaterOlderState_NeverSupersedesANewerOne()
    {
        var pending = new MeshDataSourceExtensions.PendingOwnSave();
        var probe = new Probe();
        var inFlight = new Subject<Unit>();

        pending.Enqueue(probe.Write("hold", inFlight), supersedableAtVersion: 1);
        pending.Enqueue(probe.Write("v10", Observable.Return(Unit.Default)), supersedableAtVersion: 10);
        pending.Enqueue(probe.Write("v9-repost", Observable.Return(Unit.Default)), supersedableAtVersion: 9);
        inFlight.OnCompleted();

        probe.Started.Should().Equal(["hold", "v10", "v9-repost"],
            "only a later write of a state at least as new supersedes; an older re-post skips nothing");
        pending.SkippedWrites.Should().Be(0);
    }

    [Fact]
    public void AWriteWithoutAVersion_IsNeverSkipped()
    {
        var pending = new MeshDataSourceExtensions.PendingOwnSave();
        var probe = new Probe();
        var inFlight = new Subject<Unit>();

        pending.Enqueue(probe.Write("hold", inFlight), supersedableAtVersion: 1);
        pending.Enqueue(probe.Write("flush", Observable.Return(Unit.Default)));
        pending.Enqueue(probe.Write("v7", Observable.Return(Unit.Default)), supersedableAtVersion: 7);
        inFlight.OnCompleted();

        probe.Started.Should().Equal(["hold", "flush", "v7"], "the flush is never supersedable");
    }
}

/// <summary>
/// #9684: only the store's own answer proves that a state is stored. The high-water mark is raised by a claim
/// before its write has landed, so it must never be what declares a state saved.
/// </summary>
public class OnlyTheStoresAnswerProvesAStateStoredTest
{
    private readonly PostCommitFlushRegistry registry = new();

    [Fact]
    public void AClaim_RaisesTheMark_AndProvesNothing()
    {
        registry.Claim("a/b", 7);

        registry.HighWater("a/b").Should().Be(7);
        registry.IsStored("a/b", 7).Should().BeFalse("its write is still running");

        registry.Release("a/b", 7);
        registry.IsStored("a/b", 7).Should().BeFalse("its write stored nothing");
    }

    [Fact]
    public void AnOlderWriteThatLandsUnderANewerClaim_ProvesOnlyItself()
    {
        registry.Record("a/b", 5);
        registry.Claim("a/b", 7);
        registry.IsStored("a/b", 5).Should().BeTrue("a claim does not take back what was stored");

        registry.Record("a/b", 6);

        registry.HighWater("a/b").Should().Be(7);
        registry.IsStored("a/b", 6).Should().BeTrue();
        registry.IsStored("a/b", 7).Should().BeFalse("the write of version 7 has not been answered");
    }

    [Fact]
    public void AReadOfTheStore_IsProof_UntilTheNodeIsDeleted()
    {
        registry.RecordObservedDurable("a/b", 3);
        registry.IsStored("A/B", 3).Should().BeTrue();

        registry.Forget("a/b");
        registry.IsStored("a/b", 3).Should().BeFalse();
    }
}
