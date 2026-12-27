using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#10332: during a roll that changes only settings, an old and a new replica declare
/// different content for one partition. They pruned each other's nodes in a loop. The replica that
/// started last wins; an older one writes and prunes nothing while the newer one is running.
/// </summary>
public class AnOlderReplicaYieldsToANewerDeclarationTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Catalogue(string partition, bool declaredByReplica, params string[] ids) : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;
        public bool DeclaredByReplica => declaredByReplica;
        public PartitionSyncMode SyncMode => PartitionSyncMode.Additive;
        public MeshNode? PartitionRoot =>
            new(partition) { Name = partition, NodeType = "Space", State = MeshNodeState.Active };
        public IReadOnlyList<MeshNode> EnumerateSourceNodes() => ids.Select(id => new MeshNode(id, partition)
        {
            Name = id,
            NodeType = "Markdown",
            State = MeshNodeState.Active,
            Content = new MarkdownContent { Content = $"# {id}" },
        }).ToList();
    }

    /// <summary>The cluster as one replica sees it; every replica shares the set of departed ones.</summary>
    private sealed class Cluster(string me, HashSet<string> gone) : IClusterMembership
    {
        public string LocalIdentity => me;
        public ClusterMemberState StateOf(string identity) =>
            gone.Contains(identity) ? ClusterMemberState.Gone : ClusterMemberState.Alive;
    }

    private readonly HashSet<string> gone = [];

    private ImportingReplica Replica(string id, string host, int startedAtMinute) =>
        new(new Cluster(id, gone), host, T0.AddMinutes(startedAtMinute));

    private Task<StaticRepoImportResult> Import(ImportingReplica replica, IStaticRepoSource source) =>
        StaticRepoImporter.ImportAs(replica, Mesh, source,
                // The mode the catalogue's watcher uses when a declared node is missing.
                policy: new ImportConflictPolicy(PreserveServerNewer: false, Since: null) { Reconcile = true })
            .FirstAsync().Timeout(TimeSpan.FromSeconds(120)).Await(TestContext.Current.CancellationToken);

    private async Task Holds(string partition, params string[] ids)
    {
        var meshService = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var held = await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .SelectMany(_ => meshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery($"namespace:{partition} scope:children nodeType:Markdown"))
                .Take(1))
            .Select(c => c.Items.Select(n => n.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray())
            .Where(found => found.SequenceEqual(ids.OrderBy(x => x, StringComparer.Ordinal)))
            .FirstAsync().Timeout(TimeSpan.FromSeconds(30)).Await(TestContext.Current.CancellationToken);
        held.Should().HaveCount(ids.Length);
    }

    private static string NewPartition() => "Dr" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// The incident: the old replica's watcher re-imports after the new replica imported. It must
    /// neither prune the new model nor bring the retired one back; the new one's own removal stands.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task TheOlderReplica_NeitherPrunesNorRestores_WhileTheNewerRuns()
    {
        var p = NewPartition();
        var old = Replica("old", "host-1", 0);
        var @new = Replica("new", "host-2", 10);

        (await Import(old, new Catalogue(p, true, "shared", "retired"))).Outcome.Should().Be("Imported");
        var newer = await Import(@new, new Catalogue(p, true, "shared", "added"));
        newer.PrunedPaths.Should().BeEquivalentTo([$"{p}/retired"],
            "a removal by the newest declaration is a real removal");

        var again = await Import(old, new Catalogue(p, true, "shared", "retired"));
        again.Outcome.Should().Be(StaticRepoImportResult.SupersededOutcome);
        again.PrunedPaths.Should().BeEmpty();
        again.WrittenPaths.Should().BeEmpty();
        await Holds(p, "shared", "added");
    }

    /// <summary>Negative control: a source every replica reads alike has no such order.</summary>
    [Fact(Timeout = 300_000)]
    public async Task ASourceThatIsNotDeclaredByTheReplica_IsNotOrdered()
    {
        var p = NewPartition();
        await Import(Replica("old", "host-1", 0), new Catalogue(p, false, "shared", "retired"));
        await Import(Replica("new", "host-2", 10), new Catalogue(p, false, "shared", "added"));

        var again = await Import(Replica("old", "host-1", 0), new Catalogue(p, false, "shared", "retired"));
        again.PrunedPaths.Should().BeEquivalentTo([$"{p}/added"], "this is the loop the order ends");
    }

    /// <summary>A failed roll: the new replica is gone, so the one still serving declares again.</summary>
    [Fact(Timeout = 300_000)]
    public async Task WhenTheNewerReplicaIsGone_TheRemainingOneTakesOverAgain()
    {
        var p = NewPartition();
        var old = Replica("old", "host-1", 0);
        await Import(old, new Catalogue(p, true, "shared", "retired"));
        await Import(Replica("new", "host-2", 10), new Catalogue(p, true, "shared", "added"));

        gone.Add("new");
        (await Import(old, new Catalogue(p, true, "shared", "retired"))).PrunedPaths
            .Should().BeEquivalentTo([$"{p}/added"]);
        await Holds(p, "shared", "retired");
    }

    /// <summary>A rollback starts replicas last, so the old content wins; no build number is asked.</summary>
    [Fact]
    public void ARollback_WinsBecauseItStartedLast()
    {
        var state = ImmutableDictionary<string, ReplicaDeclaration>.Empty;
        state = ImportDeclarationOrder.Record(state, Replica("a1", "host-1", 0), "A");
        state = ImportDeclarationOrder.Record(state, Replica("b1", "host-2", 10), "B");
        var rolledBack = Replica("a2", "host-3", 20);
        state = ImportDeclarationOrder.Record(state, rolledBack, "A");

        ImportDeclarationOrder.Newer(state, rolledBack).Should().BeNull();
        ImportDeclarationOrder.Newer(state, Replica("b1", "host-2", 10))!.Fingerprint.Should().Be("A");
    }

    /// <summary>An old replica that restarts on its host during the roll does not become the newest.</summary>
    [Fact]
    public void ARestartOnTheSameHost_KeepsItsPlace_UnlessItDeclaresSomethingElse()
    {
        var state = ImmutableDictionary<string, ReplicaDeclaration>.Empty;
        state = ImportDeclarationOrder.Record(state, Replica("a1", "host-1", 0), "A");
        state = ImportDeclarationOrder.Record(state, Replica("b1", "host-2", 10), "B");
        gone.Add("a1");
        var restarted = Replica("a2", "host-1", 20);

        ImportDeclarationOrder.Newer(ImportDeclarationOrder.Record(state, restarted, "A"), restarted)!
            .Fingerprint.Should().Be("B");
        ImportDeclarationOrder.Newer(ImportDeclarationOrder.Record(state, restarted, "C"), restarted)
            .Should().BeNull("the same host with new settings is a new declaration");
    }

    /// <summary>Same content is no conflict, and two that start together are ordered one way only.</summary>
    [Fact]
    public void EqualContentNeverYields_AndATieHasExactlyOneLoser()
    {
        var (x, y) = (Replica("x", "host-1", 5), Replica("y", "host-2", 5));
        var empty = ImmutableDictionary<string, ReplicaDeclaration>.Empty;
        var same = ImportDeclarationOrder.Record(ImportDeclarationOrder.Record(empty, x, "A"), y, "A");
        ImportDeclarationOrder.Newer(same, x).Should().BeNull();
        ImportDeclarationOrder.Newer(same, y).Should().BeNull();

        var tie = ImportDeclarationOrder.Record(ImportDeclarationOrder.Record(empty, x, "A"), y, "B");
        new[] { ImportDeclarationOrder.Newer(tie, x), ImportDeclarationOrder.Newer(tie, y) }
            .Count(d => d is not null).Should().Be(1);
    }

    /// <summary>Departed replicas are bounded; a live one is never forgotten.</summary>
    [Fact]
    public void DepartedReplicasAreForgotten_LiveOnesAreKept()
    {
        var state = ImportDeclarationOrder.Record(
            ImmutableDictionary<string, ReplicaDeclaration>.Empty, Replica("live", "host-live", 0), "A");
        for (var i = 1; i <= ImportDeclarationOrder.MaxDeparted + 5; i++)
        {
            state = ImportDeclarationOrder.Record(state, Replica($"r{i}", $"host-{i}", i), "A");
            gone.Add($"r{i}");
        }
        state = ImportDeclarationOrder.Record(state, Replica("last", "host-last", 100), "A");
        state.Should().ContainKey("live").And.ContainKey("last");
        state.Should().HaveCount(ImportDeclarationOrder.MaxDeparted + 2);
    }
}
