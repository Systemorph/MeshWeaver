using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Retention;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The retention sweep visits every partition the STORE knows, not only the ones with an
/// <c>Admin/Partition</c> record (Systemorph/MeshWeaver.Plugins#7704: on the control instance the
/// <c>Hosting</c> partition, 584 GB of version history, had no record and was never swept).
/// </summary>
public class DataRetentionPartitionRootsTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static TimeSpan Bound => TestTimeouts.Convergence;

    /// <summary>A partition root the store knows and no <c>Admin/Partition</c> record names.</summary>
    private const string RecordlessRoot = "RecordlessHosting";

    private readonly RootsOnly store = new([RecordlessRoot]);

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder)
            .ConfigureServices(services => services.AddSingleton<ICrossSchemaQueryProvider>(store));

    [Fact(Timeout = 180000)]
    public async Task A_partition_the_store_knows_without_a_record_is_swept()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = Mesh.NodeOperationIssuingHub();

        var records = await DataRetentionSweep.ListPartitionRecords(hub).FirstAsync().Timeout(Bound).Await(ct);
        records.Should().NotContain(p => p.Name == RecordlessRoot, "the premise: no record names this partition");

        var partitions = await DataRetentionSweep.ListPartitions(hub).FirstAsync().Timeout(Bound).Await(ct);
        partitions.Should().ContainSingle(p => p.Name == RecordlessRoot)
            .Which.Versioned.Should().BeTrue("a root with no record records history like any provisioned partition");
        partitions.Select(p => p.Name).Should().Contain(records.Select(p => p.Name).Where(n => n.Length > 0),
            "every record is still swept");
        store.Calls.Should().BeGreaterThan(0, "the roots came from the store's one-row-per-partition index");
    }

    [Fact(Timeout = 180000)]
    public async Task A_root_listing_that_fails_leaves_the_records_and_never_aborts_the_pass()
    {
        var ct = TestContext.Current.CancellationToken;
        var hub = Mesh.NodeOperationIssuingHub();
        var records = await DataRetentionSweep.ListPartitionRecords(hub).FirstAsync().Timeout(Bound).Await(ct);

        store.Fail = true;
        var partitions = await DataRetentionSweep.ListPartitions(hub).FirstAsync().Timeout(Bound).Await(ct);

        partitions.Select(p => p.Name).Should().NotContain(RecordlessRoot);
        partitions.Should().HaveCount(DataRetentionSweep.MergePartitions(records, []).Count,
            "a failed root read falls back to the records alone");
    }

    [Fact]
    public void The_record_wins_over_a_root_of_the_same_partition_and_names_compare_ignoring_case()
    {
        var merged = DataRetentionSweep.MergePartitions(
            [new RetentionPartition("Ops", Versioned: false), new RetentionPartition("", true)],
            [new RetentionPartition("ops", true), new RetentionPartition("Hosting", true), new RetentionPartition("Admin", true)]);

        merged.Select(p => p.Name).Should().Equal("Admin", "Hosting", "Ops");
        merged.Single(p => p.Name == "Ops").Versioned.Should().BeFalse(
            "the record's declaration (spelling and Versioned) wins over the store's root");
    }

    /// <summary>A cross-schema provider that only lists partition roots.</summary>
    private sealed class RootsOnly(IReadOnlyList<string> roots) : ICrossSchemaQueryProvider
    {
        public volatile bool Fail;
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public Task<IReadOnlyCollection<QueryResult>> AutocompleteTopLevelAsync(
            string prefix, string? userId, int limit, CancellationToken ct = default)
        {
            Interlocked.Increment(ref calls);
            if (Fail)
                return Task.FromException<IReadOnlyCollection<QueryResult>>(new InvalidOperationException("store down"));
            return Task.FromResult<IReadOnlyCollection<QueryResult>>(
                roots.Select(r => new QueryResult { Path = r, Id = r, NodeType = "Space" }).ToList());
        }

        public Task<IReadOnlyList<string>> GetSearchableSchemasAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(roots.Select(r => r.ToLowerInvariant()).ToList());

        public Task SyncSearchableSchemasAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SyncSearchableSchemasAsync(bool force, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> GetSchemasWithTableAsync(string tableName, CancellationToken ct = default)
            => GetSearchableSchemasAsync(ct);

        public IAsyncEnumerable<MeshNode> QueryAcrossSchemasAsync(ParsedQuery query, JsonSerializerOptions options,
            IReadOnlyList<string> schemas, string tableName, string? userId = null, CancellationToken ct = default)
            => throw new NotSupportedException("roots only");

        public IAsyncEnumerable<MeshNode> QueryAcrossSchemasAsync(ParsedQuery query, JsonSerializerOptions options,
            IReadOnlyList<string> schemas, string tableName, string? userId, string? activityUserId,
            IReadOnlyCollection<string>? excludedNodeTypes, CancellationToken ct = default)
            => throw new NotSupportedException("roots only");
    }
}
