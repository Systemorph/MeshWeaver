using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A store whose inserts run on ONE serial write lane PER PARTITION with a fixed cost each — the
/// shape of the partitioned Postgres backend's per-schema <see cref="SerialWriteLane"/>s, so a flood
/// of creates into one partition queues exactly as it did in production (MeshWeaver#7464). Every
/// other member forwards to a real <see cref="InMemoryStorageAdapter"/>. It counts the inserts the
/// lane is running or holding at once per partition, which is how a test reads what reached it.
/// </summary>
internal sealed class SerialLatencyStorageAdapter(InMemoryStorageAdapter inner, TimeSpan perWrite) : IStorageAdapter, IDisposable
{
    private readonly IoPool _budget = new(16);
    private readonly ConcurrentDictionary<string, SerialWriteLane> _lanes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _atStore = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _peakAtStore = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The most inserts of <paramref name="partition"/> the store held at once (queued in its lane or running).</summary>
    public int PeakAtStore(string partition) => _peakAtStore.GetValueOrDefault(partition);

    private static string PartitionOf(string path)
    {
        var slash = path.IndexOf('/');
        return slash < 0 ? path : path[..slash];
    }

    /// <inheritdoc />
    public IObservable<bool?> WriteIfVersion(MeshNode node, long expectedVersion, JsonSerializerOptions options)
        => Observable.Defer(() =>
        {
            var partition = PartitionOf(node.Path);
            var now = _atStore.AddOrUpdate(partition, 1, (_, n) => n + 1);
            _peakAtStore.AddOrUpdate(partition, now, (_, peak) => Math.Max(peak, now));
            var lane = _lanes.GetOrAdd(partition, p => new SerialWriteLane($"test:{p}", _budget));
            // Leaves the count at its FIRST notification — the moment the insert answered, which is
            // also when its caller may start the next one — and never twice.
            var left = 0;
            void Leave()
            {
                if (Interlocked.Exchange(ref left, 1) == 0)
                    _atStore.AddOrUpdate(partition, 0, (_, n) => n - 1);
            }
            // The leaf runs on a slot of the budget pool: the insert's cost, then the insert itself,
            // bridged to the lane's Task-shaped leaf through the sanctioned ObservableAwait.
            return lane.Run(ct => Observable.Timer(perWrite)
                    .SelectMany(_ => inner.WriteIfVersion(node, expectedVersion, options).Take(1))
                    .Await(ct))
                .Do(_ => Leave(), _ => Leave(), Leave)
                .Finally(Leave);
        });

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
/// 🚨 MeshWeaver#7464 at scale: a FLOOD of creates into ONE partition — more than its write lane can
/// commit inside the create budget — must give every create a KNOWN outcome, promptly, and must
/// never answer "reached no verdict — stalled at stage 'write'".
///
/// <para><b>The defect.</b> The incident was 9,400 part-creates posted at once into one partition;
/// 7,875 of them (84 %) were answered only by the create's own 30 s deadline, at stage
/// <c>write</c>, with the outcome UNKNOWN ("read the target before retrying"). The callers that
/// issued that flood are bounded now (Plugins #4566, core #7568), but the node-operations hub itself
/// admitted every create's write at once: each one joined the partition's serial store lane, the
/// lane commits one write at a time, and every create behind the first <c>budget / per-write</c>
/// spent its whole budget in that queue. Any caller that floods — an API client, an MCP script, a
/// plugin with a hot <c>Observe</c> — reproduces it.</para>
///
/// <para><b>The shape, scaled.</b> <see cref="Floods"/> creates posted at once into one partition,
/// whose store lane commits one insert every <see cref="PerWrite"/>: the lane needs
/// <c>Floods × PerWrite</c> = 10 s against a <see cref="Budget"/> of 3 s, so about 70 % of the flood
/// cannot commit in time — the incident's proportion.</para>
///
/// <para><b>What must hold.</b> (1) every create is answered inside the budget plus one hop;
/// (2) no answer is a stall — a create either committed, or was refused BEFORE its write started,
/// as <see cref="NodeCreationRejectionReason.Unavailable"/>, saying nothing was written;
/// (3) that answer is TRUE: every success is stored, no refusal is; (4) the write stage is
/// bounded — the store never holds more of the partition's inserts than the admission allows;
/// (5) the partition still commits steadily under the flood (a positive control: a gate that
/// refused everything would satisfy 1–4); (6) a create into ANOTHER partition during the flood
/// commits — one partition's flood never starves another's writes.</para>
/// </summary>
public class BulkCreateFloodGetsAKnownOutcomeTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>The create budget (rung 1) for this mesh.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    /// <summary>What one insert costs in the partition's serial lane.</summary>
    private static readonly TimeSpan PerWrite = TimeSpan.FromMilliseconds(10);

    /// <summary>How many creates the flood posts at once.</summary>
    private const int Floods = 1000;

    /// <summary>The second partition, whose create runs during the flood.</summary>
    private const string OtherPartition = "OtherData";

    private readonly SerialLatencyStorageAdapter _store = new(new InMemoryStorageAdapter(), PerWrite);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
            {
                // Registered BEFORE the bootstrap's TryAddSingleton, so this IS the store of record.
                services.AddSingleton<IStorageAdapter>(_store);
                return services.AddSingleton(new MeshOperationOptions { Timeout = Budget });
            }))
            .AddMeshNodes(new MeshNode(OtherPartition) { Name = "Other Data", NodeType = "Markdown" });

    private IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();

    [Fact(Timeout = 180000)]
    public async Task AFloodIntoOnePartition_GetsAKnownOutcomeForEveryCreate_AndNeverStallsAtWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid().ToString("N")[..8];
        var paths = Enumerable.Range(0, Floods)
            .Select(i => $"{TestPartition}/flood-{run}/{i:D6}")
            .ToArray();
        // The parent every part sits under, as a document's parts sit under its _DocumentPart folder.
        await Create($"{TestPartition}/flood-{run}").Should().Within(TestTimeouts.Convergence)
            .Emit("the parent folder is created before the flood", cancellationToken: ct);

        var started = DateTimeOffset.UtcNow;
        // HOT, like the defect: ObserveNodeOperation POSTS at the call, so every create is on the
        // node-operations hub before the first one is answered.
        var floods = paths.Select(path => Create(path).Select(r => (path, r))).ToArray();
        var other = Create($"{OtherPartition}/during-flood-{run}");

        var answers = await floods.Merge().ToList()
            .Should().Within(Budget + TimeSpan.FromSeconds(20))
            .Emit("every create of the flood is answered", cancellationToken: ct);
        var elapsed = DateTimeOffset.UtcNow - started;
        var otherAnswer = await other.Should().Within(Budget + TimeSpan.FromSeconds(20))
            .Emit("the other partition's create is answered", cancellationToken: ct);

        var ok = answers.Where(a => a.r.Success).Select(a => a.path).ToArray();
        var refused = answers.Where(a => !a.r.Success).ToArray();
        var stalls = refused.Where(a => (a.r.Error ?? "").Contains("reached no verdict", StringComparison.Ordinal)).ToArray();
        Output.WriteLine($"flood: {answers.Count} answered in {elapsed.TotalSeconds:0.0}s — ok={ok.Length} refused={refused.Length} stalled={stalls.Length} peakAtStore={_store.PeakAtStore(TestPartition)}");
        foreach (var sample in refused.Take(3))
            Output.WriteLine($"  {sample.r.RejectionReason}: {Head(sample.r.Error)}");

        answers.Should().HaveCount(Floods);
        stalls.Should().BeEmpty(
            "a create the write stage cannot take in time must be refused BEFORE its write starts, with a "
            + "known outcome — never left to the deadline at stage 'write' (7,875 of 9,400 in the incident)");
        refused.Should().OnlyContain(a => a.r.RejectionReason == NodeCreationRejectionReason.Unavailable,
            "a create the store had no room for was not evaluated — a retry is meaningful");
        refused.Should().OnlyContain(a => (a.r.Error ?? "").Contains("nothing was written", StringComparison.Ordinal),
            "the refusal says the outcome: nothing was written");
        _store.PeakAtStore(TestPartition).Should().BeLessThanOrEqualTo(new MeshOperationOptions().CreateWritesInFlightPerPartition,
            "the write stage admits a bounded number of one partition's writes, not the whole flood");
        ok.Length.Should().BeGreaterThanOrEqualTo(50,
            "the partition keeps committing under the flood — a gate that refuses everything is not backpressure");
        otherAnswer.Success.Should().BeTrue(otherAnswer.Error ?? "one partition's flood must not starve another's writes");

        // The answer is the truth: every success is stored, no refusal is.
        var stored = await paths.Select(p => Storage.Read(p, Mesh.JsonSerializerOptions)
                .DefaultIfEmpty(null).Take(1).Select(n => (p, present: n is not null)))
            .Merge(32).ToList()
            .Should().Within(TestTimeouts.Convergence).Emit("every path is read back", cancellationToken: ct);
        var present = stored.Where(s => s.present).Select(s => s.p).ToHashSet(StringComparer.Ordinal);
        var okButAbsent = ok.Where(p => !present.Contains(p)).ToArray();
        var refusedButPresent = present.Where(p => !ok.Contains(p)).ToArray();
        okButAbsent.Should().BeEmpty("every create answered Ok was written");
        refusedButPresent.Should().BeEmpty("no create that was refused was written");
    }

    private static string Head(string? error) => error is null ? "" : error.Length <= 140 ? error : error[..140];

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
