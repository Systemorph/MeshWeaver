using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Text.RegularExpressions;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9572: a save that takes long says WHERE the time went. The only line before was
/// <c>FLUSH_OUTLIVED_BOUND</c>, which reads the same for a slow store, for a queue in front of it and for
/// work done on its answer. Each case holds a save in exactly one of those places, on the real lane and the
/// real write budget, and reads the place back from the line.
///
/// <para>No case holds for a fixed time: a runner that stalls would use it up before the save is there. The
/// hold ends when the save's own clock says it has waited in that place for longer than the bound.</para>
/// </summary>
public class ASlowSaveSaysWhereItWaitedTest
{
    private static readonly TimeSpan Bound = TimeSpan.FromMilliseconds(200);
    private static readonly JsonSerializerOptions Options = new();

    private static MeshNode Node(string id) => new(id, "P/Docs") { Name = id, NodeType = "Markdown", Version = 1 };

    private static IIoPool Budget(IoPoolRegistry pools) => pools.Get(IoPoolNames.PostgresWriteBudgetPrefix + "Postgres");

    /// <summary>Saves while <paramref name="hold"/> keeps the save in one place, and reads that place from the line.</summary>
    /// <param name="pools">The process's pools.</param>
    /// <param name="hold">What keeps the save; it is released once the save has waited past the bound.</param>
    /// <param name="place">The place the line must name.</param>
    /// <param name="spentThere">The same place on the save's own clock.</param>
    /// <param name="inStore">The save's work in the store.</param>
    /// <param name="onAnswer">The caller's work on the answer; it gets the wait for the bound.</param>
    private static async Task SlowSave(
        IoPoolRegistry pools, Hold hold, string place, Func<StoreWriteWaits, TimeSpan> spentThere,
        Func<Task>? inStore = null, Action<Func<bool>>? onAnswer = null)
    {
        var log = new RecordingLogger();
        var registry = new RecentlyDeletedRegistry();
        using var guard = new SubtreeDeletionGuardStorageAdapter(
            new LaneStore(pools.GetSerialLane("pg:Postgres:p/docs", Budget(pools)), inStore ?? (() => Task.CompletedTask)),
            registry, log)
        {
            SlowSaveAfter = Bound,
        };

        TimeSpan Spent() => registry.ReadAdmittedWrites("P", rowOnly: false).Writes.Values
            .SelectMany(write => write.Place?.Positions ?? [])
            .Select(position => spentThere(position.Entry.Spent()))
            .DefaultIfEmpty().Max();

        var sinceBefore = Stopwatch.StartNew();
        var heldAtRelease = TimeSpan.Zero;
        bool PastTheBound() => (heldAtRelease = Spent()) >= Bound;

        using var save = guard.Write(Node("n"), Options).Subscribe(_ => onAnswer?.Invoke(PastTheBound));
        if (onAnswer is null)
            await Poll().Select(_ => PastTheBound()).Where(past => past)
                .Should().Within(TestTimeouts.Convergence).Emit($"the save waits in '{place}' for as long as it is held there");
        hold.Release();

        var line = await Poll().SelectMany(_ => log.Lines)
            .Where(l => l.StartsWith(SubtreeDeletionGuardStorageAdapter.SlowSavePrefix, StringComparison.Ordinal))
            .Should().Within(TestTimeouts.Convergence).Emit("a save slower than the bound says where it waited");
        var allElse = sinceBefore.Elapsed - heldAtRelease;

        line.Should().Contain("path=P/Docs/n");
        var waits = Regex.Matches(line, @"(\w+)=(\d+)ms").ToDictionary(m => m.Groups[1].Value, m => long.Parse(m.Groups[2].Value));
        waits[place].Should().BeGreaterThanOrEqualTo((long)heldAtRelease.TotalMilliseconds, "the save was held there");
        // Not "less than the held place": a stall of the runner is honestly charged to whatever ran then.
        foreach (var other in new[] { "lane", "slot", "store", "after", "elsewhere" }.Where(p => p != place))
            waits[other].Should().BeLessThanOrEqualTo((long)allElse.TotalMilliseconds,
                $"the time held in '{place}' is not charged to '{other}' as well");
    }

    private static IObservable<long> Poll() => Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L);

    [Fact]
    public async Task BehindAnotherWriteOfItsSubtree_ItSaysLane()
    {
        using var pools = new IoPoolRegistry();
        var hold = new Hold();
        using var ahead = pools.GetSerialLane("pg:Postgres:p/docs", Budget(pools)).Run(hold.Enter).Subscribe();
        await hold.Holds(1);
        await SlowSave(pools, hold, "lane", waits => waits.Lane);
    }

    [Fact]
    public async Task WithEveryWriteSlotTaken_ItSaysSlot()
    {
        using var pools = new IoPoolRegistry();
        var hold = new Hold();
        var slots = new IoPoolOptions().PostgresWrite;
        // Saves of OTHER partitions, one per slot: this save shares no lane with any of them.
        using var others = Enumerable.Range(0, slots)
            .Select(i => pools.GetSerialLane($"pg:Postgres:other{i}/docs", Budget(pools)).Run(hold.Enter))
            .Merge().Subscribe();
        await hold.Holds(slots);
        await SlowSave(pools, hold, "slot", waits => waits.Slot);
    }

    [Fact]
    public async Task InTheStore_ItSaysStore()
    {
        using var pools = new IoPoolRegistry();
        var hold = new Hold();
        await SlowSave(pools, hold, "store", waits => waits.Store, inStore: () => hold.Enter(CancellationToken.None));
    }

    [Fact]
    public async Task InItsCallersWorkOnTheAnswer_ItSaysAfter()
    {
        using var pools = new IoPoolRegistry();
        await SlowSave(pools, new Hold(), "after", waits => waits.After,
            onAnswer: pastTheBound => SpinWait.SpinUntil(pastTheBound, TestTimeouts.Convergence));
    }

    [Fact]
    public async Task ASaveInsideTheBound_SaysNothing()
    {
        using var pools = new IoPoolRegistry();
        var log = new RecordingLogger();
        using var guard = new SubtreeDeletionGuardStorageAdapter(
            new LaneStore(pools.GetSerialLane("pg:Postgres:p/docs", Budget(pools)), () => Task.CompletedTask),
            new RecentlyDeletedRegistry(), log);
        var terminated = new AsyncSubject<Unit>();
        using var save = guard.Write(Node("n"), Options).Select(_ => Unit.Default).Subscribe(terminated);
        await terminated.Should().Within(TestTimeouts.Convergence).Emit("the save completes");
        log.Lines.Should().BeEmpty();
    }

    /// <summary>Keeps every write that enters it in the store until it is released.</summary>
    private sealed class Hold
    {
        private readonly AsyncSubject<int> _released = new();
        private int _held;

        public Task<int> Enter(CancellationToken ct)
        {
            Interlocked.Increment(ref _held);
            return _released.Await(ct);
        }

        public void Release()
        {
            _released.OnNext(1);
            _released.OnCompleted();
        }

        /// <summary>Waits until that many writes are held, so none of them can come after the measured save.</summary>
        public async Task Holds(int writes)
            => await Poll().Where(_ => Volatile.Read(ref _held) == writes)
                .Should().Within(TestTimeouts.Convergence).Emit("the writes ahead are in the store");
    }

    /// <summary>A store that writes on a lane, as the database backend does.</summary>
    private sealed class LaneStore(SerialWriteLane lane, Func<Task> inStore) : IStorageAdapter
    {
        private readonly InMemoryStorageAdapter _rows = new();

        public IObservable<MeshNode?> Write(MeshNode node, JsonSerializerOptions options)
            => lane.Run<MeshNode?>(async _ =>
            {
                await inStore();
                using var stored = _rows.Write(node, options).Subscribe();
                return node;
            }, node.Path);

        public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options) => _rows.Read(path, options);
        public IObservable<string> Delete(string path) => _rows.Delete(path);
        public IObservable<bool> Exists(string path) => _rows.Exists(path);
        public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)> ListChildPaths(string? parentPath)
            => _rows.ListChildPaths(parentPath);
        public IObservable<object> GetPartitionObjects(string nodePath, string? subPath, JsonSerializerOptions options)
            => _rows.GetPartitionObjects(nodePath, subPath, options);
        public IObservable<Unit> SavePartitionObjects(
            string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options)
            => _rows.SavePartitionObjects(nodePath, subPath, objects, options);
        public IObservable<Unit> DeletePartitionObjects(string nodePath, string? subPath = null)
            => _rows.DeletePartitionObjects(nodePath, subPath);
        public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null)
            => _rows.GetPartitionMaxTimestamp(nodePath, subPath);
    }

    private sealed class RecordingLogger : ILogger<SubtreeDeletionGuardStorageAdapter>
    {
        private readonly ConcurrentQueue<string> _lines = new();
        public string[] Lines => [.. _lines];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _lines.Enqueue(formatter(state, exception));
    }
}
