using System.Collections.Concurrent;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Text.RegularExpressions;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9572: a save that takes long says WHERE the time went. The only line before was
/// <c>FLUSH_OUTLIVED_BOUND</c>, which reads the same for a slow store, for a queue in front of it and for
/// work done on its answer. Each case holds a save in exactly one of those places, on the real lane and the
/// real write budget, and reads the place back from the line.
/// </summary>
public class ASlowSaveSaysWhereItWaitedTest
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Held = TimeSpan.FromMilliseconds(400);
    private static readonly JsonSerializerOptions Options = new();

    private static MeshNode Node(string id) => new(id, "P/Docs") { Name = id, NodeType = "Markdown", Version = 1 };

    private static IIoPool Budget(IoPoolRegistry pools) => pools.Get(IoPoolNames.PostgresWriteBudgetPrefix + "Postgres");

    private static async Task<IReadOnlyDictionary<string, long>> SlowSave(
        IoPoolRegistry pools, Func<Task>? inStore = null, Action? onAnswer = null)
    {
        var log = new RecordingLogger();
        var lane = pools.GetSerialLane("pg:Postgres:p/docs", Budget(pools));
        using var guard = new SubtreeDeletionGuardStorageAdapter(
            new LaneStore(lane, inStore ?? (() => Task.CompletedTask)), new RecentlyDeletedRegistry(), log)
        {
            SlowSaveAfter = Held / 2,
        };
        using var save = guard.Write(Node("n"), Options).Subscribe(_ => onAnswer?.Invoke());
        var line = await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L)
            .SelectMany(_ => log.Lines)
            .Where(l => l.StartsWith(SubtreeDeletionGuardStorageAdapter.SlowSavePrefix, StringComparison.Ordinal))
            .Should().Within(Bound).Emit("a save slower than the bound says where it waited");
        line.Should().Contain("path=P/Docs/n");
        return Regex.Matches(line, @"(\w+)=(\d+)ms").ToDictionary(m => m.Groups[1].Value, m => long.Parse(m.Groups[2].Value));
    }

    private static void OnlyIn(string place, IReadOnlyDictionary<string, long> waits)
    {
        waits[place].Should().BeGreaterThanOrEqualTo((long)Held.TotalMilliseconds / 2, "the save was held there");
        foreach (var other in new[] { "lane", "slot", "store", "after", "elsewhere" }.Where(p => p != place))
            waits[other].Should().BeLessThan(waits[place], $"the save was held in '{place}', not in '{other}'");
    }

    [Fact]
    public async Task BehindAnotherWriteOfItsSubtree_ItSaysLane()
    {
        using var pools = new IoPoolRegistry();
        using var ahead = pools.GetSerialLane("pg:Postgres:p/docs", Budget(pools)).Run(Hold).Subscribe();
        OnlyIn("lane", await SlowSave(pools));
    }

    [Fact]
    public async Task WithEveryWriteSlotTaken_ItSaysSlot()
    {
        using var pools = new IoPoolRegistry();
        // Saves of OTHER partitions, one per slot: this save shares no lane with any of them.
        using var others = Enumerable.Range(0, new IoPoolOptions().PostgresWrite)
            .Select(i => pools.GetSerialLane($"pg:Postgres:other{i}/docs", Budget(pools)).Run(Hold))
            .Merge().Subscribe();
        OnlyIn("slot", await SlowSave(pools));
    }

    [Fact]
    public async Task InTheStore_ItSaysStore()
    {
        using var pools = new IoPoolRegistry();
        OnlyIn("store", await SlowSave(pools, inStore: () => Hold(CancellationToken.None)));
    }

    [Fact]
    public async Task InItsCallersWorkOnTheAnswer_ItSaysAfter()
    {
        using var pools = new IoPoolRegistry();
        OnlyIn("after", await SlowSave(pools, onAnswer: () => SpinWait.SpinUntil(() => false, Held)));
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
        await terminated.Should().Within(Bound).Emit("the save completes");
        log.Lines.Should().BeEmpty();
    }

    /// <summary>A write that stays in the store for <see cref="Held"/>.</summary>
    private static Task<int> Hold(CancellationToken ct) =>
        Observable.Timer(Held).Select(_ => 1).ToTask(ct);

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
