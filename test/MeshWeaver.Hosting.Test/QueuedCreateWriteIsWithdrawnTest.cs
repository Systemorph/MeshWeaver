using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A store that writes each partition through ONE <see cref="SerialWriteLane"/> — or, with
/// <c>lanePerSubtree</c>, each top-level subtree of a partition through one, the partitioned Postgres
/// backend's shape since MeshWeaver.Plugins#6607 — and lets a test (a) occupy a partition's lane with a HOT-ROW write of
/// a chosen duration, as a large singleton row whose statement runs into the command timeout does in
/// production, and (b) make the insert of chosen paths itself slow. Every other member forwards to a
/// real <see cref="InMemoryStorageAdapter"/>.
/// </summary>
internal sealed class HotRowLaneStorageAdapter(InMemoryStorageAdapter inner, bool lanePerSubtree = false) : IStorageAdapter, IDisposable
{
    private readonly IoPool _budget = new(16);
    private readonly ConcurrentDictionary<string, SerialWriteLane> _lanes = new(StringComparer.OrdinalIgnoreCase);
    private ImmutableDictionary<string, TimeSpan> _slowInserts = ImmutableDictionary<string, TimeSpan>.Empty;
    private ImmutableDictionary<string, IObservable<Unit>> _heldInserts = ImmutableDictionary<string, IObservable<Unit>>.Empty;
    private int _leavesRun;

    /// <summary>How many insert leaves the lanes actually invoked.</summary>
    public int LeavesRun => Volatile.Read(ref _leavesRun);

    /// <summary>Makes the insert of <paramref name="path"/> itself take <paramref name="cost"/> once it runs.</summary>
    public void SlowInsert(string path, TimeSpan cost)
        => ImmutableInterlocked.Update(ref _slowInserts, d => d.SetItem(path, cost));

    /// <summary>Makes the insert of <paramref name="path"/>, once it runs, end when <paramref name="until"/> emits.</summary>
    public void HoldInsert(string path, IObservable<Unit> until)
        => ImmutableInterlocked.Update(ref _heldInserts, d => d.SetItem(path, until));

    private SerialWriteLane LaneOf(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var key = lanePerSubtree && segments.Length >= 2 ? $"{segments[0]}/{segments[1]}" : segments[0];
        return _lanes.GetOrAdd(key, k => new SerialWriteLane($"test:{k}", _budget));
    }

    /// <summary>
    /// Runs a hot-row write on <paramref name="partition"/>'s lane that holds it for
    /// <paramref name="duration"/>. Hot: queued on the call. Emits once the write finished.
    /// </summary>
    public IObservable<Unit> HoldLane(string partition, TimeSpan duration)
    {
        var done = LaneOf(partition + "/hot-row")
            .Run(ct => Observable.Timer(duration).Select(_ => Unit.Default).Await(ct))
            .Replay(1);
        done.Connect();
        return done;
    }

    /// <inheritdoc />
    public IObservable<bool?> WriteIfVersion(MeshNode node, long expectedVersion, JsonSerializerOptions options)
        => Observable.Defer(() => LaneOf(node.Path).Run(ct =>
        {
            Interlocked.Increment(ref _leavesRun);
            var cost = _slowInserts.GetValueOrDefault(node.Path, TimeSpan.Zero);
            var held = _heldInserts.GetValueOrDefault(node.Path) ?? Observable.Timer(cost).Select(_ => Unit.Default);
            return held.Take(1)
                .SelectMany(_ => inner.WriteIfVersion(node, expectedVersion, options).Take(1))
                .Await(ct);
        }));

    /// <inheritdoc />
    public IObservable<MeshNode?> Write(MeshNode node, JsonSerializerOptions options) => inner.Write(node, options);

    /// <inheritdoc />
    public IObservable<string> Delete(string path) => inner.Delete(path);

    /// <inheritdoc />
    public IObservable<bool> DeleteIfExists(string path) => inner.DeleteIfExists(path);

    /// <inheritdoc />
    public IObservable<IReadOnlyList<string>> DeleteMany(IReadOnlyCollection<string> paths)
        => ((IStorageAdapter)inner).DeleteMany(paths);

    /// <inheritdoc />
    public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options) => inner.Read(path, options);

    /// <inheritdoc />
    public IObservable<bool> Exists(string path) => inner.Exists(path);

    /// <inheritdoc />
    public IObservable<bool> ExistsInWritableStorage(string path)
        => ((IStorageAdapter)inner).ExistsInWritableStorage(path);

    /// <inheritdoc />
    public IObservable<(MeshNode? Node, int MatchedSegments)> FindBestPrefixMatch(
        string fullPath, JsonSerializerOptions options)
        => inner.FindBestPrefixMatch(fullPath, options);

    /// <inheritdoc />
    public IObservable<(MeshNode? Node, int MatchedSegments)> ResolvePath(
        string fullPath, JsonSerializerOptions options)
        => inner.ResolvePath(fullPath, options);

    /// <inheritdoc />
    public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)>
        ListChildPaths(string? parentPath)
        => inner.ListChildPaths(parentPath);

    /// <inheritdoc />
    public IObservable<IReadOnlyCollection<string>> ListDescendantPaths(string rootPath)
        => inner.ListDescendantPaths(rootPath);

    /// <inheritdoc />
    public IObservable<IEnumerable<string>> ListPartitionSubPaths(string nodePath)
        => ((IStorageAdapter)inner).ListPartitionSubPaths(nodePath);

    /// <inheritdoc />
    public IObservable<object> GetPartitionObjects(string nodePath, string? subPath, JsonSerializerOptions options)
        => inner.GetPartitionObjects(nodePath, subPath, options);

    /// <inheritdoc />
    public IObservable<Unit> SavePartitionObjects(
        string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options)
        => inner.SavePartitionObjects(nodePath, subPath, objects, options);

    /// <inheritdoc />
    public IObservable<Unit> DeletePartitionObjects(string nodePath, string? subPath = null)
        => inner.DeletePartitionObjects(nodePath, subPath);

    /// <inheritdoc />
    public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null)
        => inner.GetPartitionMaxTimestamp(nodePath, subPath);

    /// <inheritdoc />
    public IObservable<DataChangeNotification> Changes => inner.Changes;

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var lane in _lanes.Values)
            lane.Dispose();
        _budget.Dispose();
    }
}

/// <summary>
/// 🚨 MeshWeaver#7464, the residual single-create shape: ONE create whose write waits in its
/// partition's store write lane behind a hot row's slow write must get a KNOWN outcome — refused,
/// "nothing was written", and genuinely not written — never "reached no verdict … stalled at stage
/// 'write' … read the target before retrying".
///
/// <para><b>The defect.</b> After the flood fix (#8822) the creates that still stalled at stage
/// <c>write</c> were single ones — a webhook inbox create on the control instance, a feedback event on
/// a portal — queued in the store's serial lane behind a large hot row whose statement ran into the
/// 30 s command timeout, or waiting for a write-budget slot. The deadline disposed the chain and the
/// lane withdrew the write before it ran (on 12-08 the row never landed), but the handler could not
/// tell a queued write from a running one and answered every such create "outcome unknown".</para>
///
/// <para><b>What must hold.</b> (1) A create still QUEUED in the lane at its deadline is answered
/// <see cref="NodeCreationRejectionReason.Unavailable"/>, saying nothing was written; (2) that is true:
/// once the hot write finishes the lane never runs the withdrawn insert and the path stays absent;
/// (3) the positive control — a create whose own insert is RUNNING at the deadline — is still
/// answered "reached no verdict" (its outcome IS unknown) and its row does land.</para>
/// </summary>
[ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled,
    "the create's verdict deadline is the behaviour under test: it fires while the write waits in, or runs on, the store lane")]
public class QueuedCreateWriteIsWithdrawnTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>The create budget (rung 1) for this mesh.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    /// <summary>How long the hot row (or the slow insert) holds the lane — well past the budget.</summary>
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(6);

    private readonly HotRowLaneStorageAdapter _store = new(new InMemoryStorageAdapter());

    private readonly ErrorCapture _errors = new();

    /// <summary>Records every Error-or-above message the mesh logs — one per test instance.</summary>
    private sealed class ErrorCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Errors { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Capture(Errors);
        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                    sink.Enqueue(formatter(state, exception));
            }
        }
    }

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
            {
                // Registered BEFORE the bootstrap's TryAddSingleton, so this IS the store of record.
                services.AddSingleton<IStorageAdapter>(_store);
                services.AddSingleton<ILoggerProvider>(_errors);
                return services.AddSingleton(new MeshOperationOptions { Timeout = Budget });
            }));

    private IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();

    [Fact(Timeout = 120000)]
    public async Task ACreateQueuedBehindAHotRow_IsRefusedAsNotWritten_AndIsNeverWritten()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestPartition}/inbox-{Guid.NewGuid():N}";
        // The partition is bootstrapped (its root grants written) before the hot row takes the lane,
        // as a production partition long has been — so the create reaches its write stage.
        (await Create($"{TestPartition}/warm-{Guid.NewGuid():N}").Should().Within(TestTimeouts.Convergence)
            .Emit("a first create bootstraps the partition", cancellationToken: ct)).Success.Should().BeTrue();

        var hot = _store.HoldLane(TestPartition, Hold);
        var started = DateTimeOffset.UtcNow;
        var answer = await Create(path).Should().Within(Budget + TimeSpan.FromSeconds(15))
            .Emit("the create queued behind the hot row is answered", cancellationToken: ct);
        Output.WriteLine($"answered after {(DateTimeOffset.UtcNow - started).TotalSeconds:0.0}s: {answer.RejectionReason}: {answer.Error}");

        answer.Success.Should().BeFalse("the create could not be written inside its budget");
        answer.RejectionReason.Should().Be(NodeCreationRejectionReason.Unavailable,
            "a write that never started was not evaluated — a retry is meaningful");
        (answer.Error ?? "").Should().Contain("nothing was written",
            "the write still waited in the lane: the outcome is KNOWN, not 'read the target before retrying'");
        (answer.Error ?? "").Should().NotContain("reached no verdict");
        _errors.Errors.Should().NotContain(e => e.Contains(path),
            "a withdrawn write is a known refusal (Warning), never an Error 'reached no verdict' line");

        // The answer is the truth: once the hot row released the lane, the withdrawn insert never ran.
        await hot.Should().Within(TestTimeouts.Convergence).Emit("the hot-row write finishes", cancellationToken: ct);
        var leavesAfterHot = _store.LeavesRun;
        var stored = await Storage.Read(path, Mesh.JsonSerializerOptions).DefaultIfEmpty(null).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the path is read back", cancellationToken: ct);
        stored.Should().BeNull("a create answered 'nothing was written' must not be written later");

        // And the lane is not wedged by the withdrawal: the retry the answer invites succeeds.
        var retry = await Create(path).Should().Within(Budget + TimeSpan.FromSeconds(15))
            .Emit("the retry is answered", cancellationToken: ct);
        retry.Success.Should().BeTrue(retry.Error ?? "the retry the refusal invited must commit");
        _store.LeavesRun.Should().Be(leavesAfterHot + 1, "only the retry's insert ran — never the withdrawn one");
    }

    [Fact(Timeout = 120000)]
    public async Task ACreateWhoseInsertIsRunningAtTheDeadline_StaysOutcomeUnknown_AndLands()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestPartition}/slow-{Guid.NewGuid():N}";
        _store.SlowInsert(path, Hold);

        var answer = await Create(path).Should().Within(Budget + TimeSpan.FromSeconds(15))
            .Emit("the create whose insert runs past the deadline is answered", cancellationToken: ct);
        Output.WriteLine($"{answer.RejectionReason}: {answer.Error}");

        answer.Success.Should().BeFalse();
        (answer.Error ?? "").Should().Contain("reached no verdict",
            "a write the store had STARTED may commit — claiming 'nothing was written' would be false");
        (answer.Error ?? "").Should().Contain("stage 'write'");

        // 🚨 The Error line says WHERE the store write was (2026-12-14: a single inbox create stalled
        // at stage write on a fixed build, and only the request trail — not in the log store — could
        // tell "the lane had started the insert" from "the write never reached a lane").
        _errors.Errors.Where(e => e.Contains(path) && e.Contains("reached no verdict"))
            .Should().ContainSingle("the stalled create is logged once at Error")
            .Which.Should().Contain("store write: Started",
                "the operator must read from the log line that the store had started this insert");

        // The insert was running: it is not withdrawn, and it lands.
        var landed = await Observable.Interval(TimeSpan.FromMilliseconds(200))
            .SelectMany(_ => Storage.Read(path, Mesh.JsonSerializerOptions).DefaultIfEmpty(null).Take(1))
            .Where(n => n is not null)
            .Take(1)
            .Should().Within(Hold + TimeSpan.FromSeconds(15))
            .Emit("the started insert commits after the deadline", cancellationToken: ct);
        landed.Should().NotBeNull();
    }

    private IObservable<CreateNodeResponse> Create(string path) =>
        ObserveNodeOperation(new CreateNodeRequest(MeshNode.FromPath(path) with
            {
                Name = path.Split('/')[^1],
                NodeType = "Markdown",
                State = MeshNodeState.Active,
            }))
            .Select(d => d.Message)
            .Take(1);

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _store.Dispose();
    }
}
