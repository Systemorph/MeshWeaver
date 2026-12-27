using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#10332: during a roll that changes only settings, an old and a new replica declare
/// different content for one partition. They pruned each other's nodes in a loop. One of the
/// running declarations wins: the more complete one, then the one first made later. The others write
/// and prune nothing.
/// </summary>
public class AnOlderReplicaYieldsToANewerDeclarationTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Catalogue(string partition, bool declaredByReplica, params string[] ids) : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;
        public bool DeclaredByReplica => declaredByReplica;
        public IReadOnlyCollection<string> Contributors { get; init; } = [];
        /// <summary>A node only a contributor speaks for: <c>{contributor}-…</c>, as the model catalogue does.</summary>
        public bool IsExcludedFromMirror(string path) =>
            path.Split('/')[^1].Split('-') is [var contributor, _] && !Contributors.Contains(contributor);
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
        public IReadOnlyCollection<string>? AliveMembers { get; init; }
    }

    private readonly HashSet<string> gone = [];

    private ImportingReplica Replica(string id, int startedAtMinute) =>
        new(new Cluster(id, gone), T0.AddMinutes(startedAtMinute));

    private Task<StaticRepoImportResult> Import(ImportingReplica replica, IStaticRepoSource source, CancellationToken ct) =>
        StaticRepoImporter.ImportAs(replica, Mesh, source,
                // The mode the catalogue's watcher uses when a declared node is missing.
                policy: new ImportConflictPolicy(PreserveServerNewer: false, Since: null) { Reconcile = true })
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private async Task Holds(string partition, params string[] ids)
    {
        var meshService = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var held = await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .SelectMany(_ => meshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery($"namespace:{partition} scope:children nodeType:Markdown"))
                .Take(1))
            .Select(c => c.Items.Select(n => n.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray())
            .Where(found => found.SequenceEqual(ids.OrderBy(x => x, StringComparer.Ordinal)))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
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
        var ct = TestContext.Current.CancellationToken;
        var p = NewPartition();
        var old = Replica("old", 0);
        var @new = Replica("new", 10);

        (await Import(old, new Catalogue(p, true, "shared", "retired"), ct)).Outcome.Should().Be("Imported");
        var newer = await Import(@new, new Catalogue(p, true, "shared", "added"), ct);
        newer.PrunedPaths.Should().Equal(new[] { $"{p}/retired" },
            "a removal by the newest declaration is a real removal");

        var again = await Import(old, new Catalogue(p, true, "shared", "retired"), ct);
        again.Outcome.Should().Be(StaticRepoImportResult.SupersededOutcome);
        again.PrunedPaths.Should().BeEmpty();
        again.WrittenPaths.Should().BeEmpty();
        await Holds(p, "shared", "added");
    }

    /// <summary>Negative control: a source every replica reads alike has no such order.</summary>
    [Fact(Timeout = 300_000)]
    public async Task ASourceThatIsNotDeclaredByTheReplica_IsNotOrdered()
    {
        var ct = TestContext.Current.CancellationToken;
        var p = NewPartition();
        await Import(Replica("old", 0), new Catalogue(p, false, "shared", "retired"), ct);
        await Import(Replica("new", 10), new Catalogue(p, false, "shared", "added"), ct);

        var again = await Import(Replica("old", 0), new Catalogue(p, false, "shared", "retired"), ct);
        again.PrunedPaths.Should().Equal(new[] { $"{p}/added" }, "this is the loop the order ends");
    }

    /// <summary>A failed roll: the new replica is gone, so the one still serving declares again.</summary>
    [Fact(Timeout = 300_000)]
    public async Task WhenTheNewerReplicaIsGone_TheRemainingOneTakesOverAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var p = NewPartition();
        var old = Replica("old", 0);
        await Import(old, new Catalogue(p, true, "shared", "retired"), ct);
        await Import(Replica("new", 10), new Catalogue(p, true, "shared", "added"), ct);

        gone.Add("new");
        (await Import(old, new Catalogue(p, true, "shared", "retired"), ct)).PrunedPaths.Should().Equal(new[] { $"{p}/added" });
        await Holds(p, "shared", "retired");
    }

    /// <summary>
    /// 🚨 An old-generation replica that is restarted, moved or added in the middle of a roll starts
    /// AFTER the new ones and must still not win: the moment belongs to the declaration.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task AnOldGenerationReplicaStartedAfterTheNewOnes_DoesNotWin()
    {
        var ct = TestContext.Current.CancellationToken;
        var p = NewPartition();
        await Import(Replica("old", 0), new Catalogue(p, true, "shared", "retired"), ct);
        await Import(Replica("new", 10), new Catalogue(p, true, "shared", "added"), ct);

        gone.Add("old");
        var rescheduled = await Import(Replica("old-again", 20), new Catalogue(p, true, "shared", "retired"), ct);
        rescheduled.Outcome.Should().Be(StaticRepoImportResult.SupersededOutcome);
        await Holds(p, "shared", "added");
    }

    /// <summary>
    /// 🚨 Policy declared-not-derived: a replica whose contributor has not registered neither overrules
    /// the complete one while that runs nor, once alone, prunes what the absent contributor put there.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task AnIncompleteDeclaration_NeverRemovesWhatAnAbsentContributorDeclared()
    {
        var ct = TestContext.Current.CancellationToken;
        var p = NewPartition();
        var complete = new Catalogue(p, true, "shared", "module-model") { Contributors = ["core", "module"] };
        var incomplete = new Catalogue(p, true, "shared", "added") { Contributors = ["core"] };

        await Import(Replica("complete", 0), complete, ct);
        (await Import(Replica("incomplete", 10), incomplete, ct)).Outcome
            .Should().Be(StaticRepoImportResult.SupersededOutcome);

        gone.Add("complete");
        (await Import(Replica("incomplete", 10), incomplete, ct)).PrunedPaths.Should().BeEmpty();
        await Holds(p, "shared", "added", "module-model");
    }

    /// <summary>
    /// A rollback looks like a restarted old replica while the replicas it replaces still run, so it
    /// yields, and wins as soon as the last of them is gone.
    /// </summary>
    [Fact]
    public void ARollback_TakesOver_WhenTheReplicasItReplacesAreGone()
    {
        var rolledBack = Replica("a2", 20);
        var declarations = ImportDeclarations.None
            .WithDeclaration(Replica("a1", 0), "A", [])
            .WithDeclaration(Replica("b1", 10), "B", [])
            .WithDeclaration(rolledBack, "A", []);

        gone.Add("a1");
        (declarations.Overruling(rolledBack)?.Fingerprint).Should().Be("B");
        gone.Add("b1");
        declarations.Overruling(rolledBack).Should().BeNull();
    }

    /// <summary>
    /// 🚨 A record that cannot be written must not bring the unordered import back: with other replicas
    /// running, or an unknown roster, this one yields. The sole member imports, since nobody disagrees.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("me,other", StaticRepoImportResult.OrderUnknownOutcome)]
    [InlineData(null, StaticRepoImportResult.OrderUnknownOutcome)]
    [InlineData("me", null)]
    public async Task ARecordThatCannotBeWritten_MakesAReplicaYield_UnlessItIsAlone(string? alive, string? expected)
    {
        var replica = new ImportingReplica(new Cluster("me", gone) { AliveMembers = alive?.Split(',') }, T0);
        var attempts = 0;

        var outcome = await Mesh.DeclareImport(new Catalogue(NewPartition(), true, "a"), "F", replica,
                _ => Observable.Defer(() =>
                {
                    attempts++;
                    return Observable.Throw<int>(new InvalidOperationException("the store refused"));
                }), logger: null)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        outcome.Should().Be(expected);
        attempts.Should().Be(3);
    }

    /// <summary>Same content is no conflict, and two made at the same instant have exactly one winner.</summary>
    [Fact]
    public void EqualContentNeverYields_AndATieHasExactlyOneWinner()
    {
        var (x, y) = (Replica("x", 5), Replica("y", 5));
        var same = ImportDeclarations.None.WithDeclaration(x, "A", []).WithDeclaration(y, "A", []);
        same.Overruling(x).Should().BeNull();
        same.Overruling(y).Should().BeNull();

        var tie = ImportDeclarations.None.WithDeclaration(x, "A", []).WithDeclaration(y, "B", []);
        new[] { tie.Overruling(x), tie.Overruling(y) }.Count(d => d is null).Should().Be(1);
    }

    /// <summary>What an incomplete replica lacks is named, which is what the Warning prints.</summary>
    [Fact]
    public void AnAbsentContributor_IsNamed()
    {
        var (full, partial) = (Replica("full", 0), Replica("partial", 10));
        var declarations = ImportDeclarations.None
            .WithDeclaration(full, "A", ["core", "module"])
            .WithDeclaration(partial, "B", ["core"]);

        declarations.AbsentFrom(partial).Should().Equal("module");
        declarations.AbsentFrom(full).Should().BeEmpty();
    }

    /// <summary>
    /// MeshWeaver#10344: every process start is a new identity, so a new generation that keeps
    /// restarting must not push the older generation's moment out of the record. The old replica that
    /// comes back would then count as the newest.
    /// </summary>
    [Fact]
    public void RestartsOfOneGeneration_DoNotForgetTheOlderOne()
    {
        var declarations = ImportDeclarations.None
            .WithDeclaration(Replica("a1", 0), "A", [])
            .WithDeclaration(Replica("b", 10), "B", []);
        gone.Add("a1");
        for (var i = 1; i <= ImportDeclarations.MaxDeparted + 5; i++)
        {
            declarations = declarations.WithDeclaration(Replica($"b{i}", 10 + i), "B", []);
            gone.Add($"b{i}");
        }

        var returned = Replica("a2", 100);
        (declarations.WithDeclaration(returned, "A", []).Overruling(returned)?.Fingerprint).Should().Be("B");
    }

    /// <summary>
    /// The replicas of one generation may record in another order than they started. What is kept of
    /// them once they are gone is the generation's earliest moment.
    /// </summary>
    [Fact]
    public void OfADepartedGeneration_TheEarliestMomentIsKept()
    {
        var declarations = ImportDeclarations.None
            .WithDeclaration(Replica("a-late", 50), "A", [])
            .WithDeclaration(Replica("a-early", 0), "A", [])
            .WithDeclaration(Replica("b", 10), "B", []);
        gone.Add("a-late");
        gone.Add("a-early");
        declarations = declarations.WithDeclaration(Replica("b", 10), "B", []);

        var returned = Replica("a-again", 100);
        (declarations.WithDeclaration(returned, "A", []).Overruling(returned)?.Fingerprint).Should().Be("B");
    }

    /// <summary>Departed replicas are bounded; a running one is never forgotten.</summary>
    [Fact]
    public void DepartedReplicasAreForgotten_RunningOnesAreKept()
    {
        var declarations = ImportDeclarations.None.WithDeclaration(Replica("live", 0), "live", []);
        for (var i = 1; i <= ImportDeclarations.MaxDeparted + 5; i++)
        {
            declarations = declarations.WithDeclaration(Replica($"r{i}", i), $"F{i}", []);
            gone.Add($"r{i}");
        }
        declarations = declarations.WithDeclaration(Replica("last", 100), "last", []);
        declarations.Replicas.Keys.Should().Contain("live").And.Contain("last");
        declarations.Replicas.Count.Should().Be(ImportDeclarations.MaxDeparted + 2);
    }
}
