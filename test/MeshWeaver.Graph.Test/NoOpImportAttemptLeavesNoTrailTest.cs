using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 MeshWeaver#9588 — an import attempt that changed nothing leaves no node behind.
///
/// <para><c>StaticRepoImporter.Import</c> opens a FRESH attempt node
/// <c>{P}/_Activity/import-{fingerprint}-{ts}-{rand}</c> on every run that is not short-circuited
/// (#919). A diff-scoped run never reaches the fingerprint short-circuit (#1326), so every webhook
/// push that changed nothing in this partition used to add one more node to its <c>_Activity</c> —
/// the same unbounded growth MeshWeaver#8020 removed from GitSync's own Activity.</para>
///
/// <para>Negative control: without <c>ForgetNoOpAttempt</c> the first test goes red at the first no-op run, read from the store (each no-op
/// run leaves its attempt), while the second — an attempt that DID write — must keep its log
/// either way.</para>
/// </summary>
public class NoOpImportAttemptLeavesNoTrailTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    [Fact(Timeout = 240000)]
    public async Task ScopedNoOpImports_DoNotGrowTheActivityTrail()
    {
        var partition = "Np" + Guid.NewGuid().ToString("N")[..8];
        var source = new FakeRepoSource(partition)
        {
            Root = Space(partition),
            Nodes = [Page(partition, "A", "v1"), Page(partition, "B", "v1")],
        };

        (await StaticRepoImporter.ImportSource(Mesh, source)
                .FirstAsync().Timeout(120.Seconds()).Await(TestContext.Current.CancellationToken))
            .Outcome.Should().Be("Imported");
        // A webhook push changes A: the scoped run writes it, keeps its attempt — and, being scoped,
        // stamps no full-content marker for the new fingerprint (#1326). From here on every scoped
        // run over this content misses the short-circuit and opens an attempt.
        source.Nodes = [Page(partition, "A", "v2"), Page(partition, "B", "v1")];
        var changed = await StaticRepoImporter
            .ImportSource(Mesh, source, null, null, new HashSet<string> { $"{partition}/A" })
            .FirstAsync().Timeout(120.Seconds()).Await(TestContext.Current.CancellationToken);
        changed.WrittenPaths.Should().Contain($"{partition}/A");
        var baseline = await Attempts(partition);
        Output.WriteLine($"attempts after the two writing imports: {baseline.Count}");
        // Positive control for the read itself: the store shows the two attempts that wrote, so an
        // empty or lagging read cannot pass the absence checks below.
        baseline.Should().HaveCount(2, "both imports wrote content, so each attempt is a log a person reads");

        for (var i = 0; i < 3; i++)
        {
            var noOp = await StaticRepoImporter
                .ImportSource(Mesh, source, null, null, new HashSet<string>())
                .FirstAsync().Timeout(120.Seconds()).Await(TestContext.Current.CancellationToken);
            Output.WriteLine($"no-op run {i}: outcome={noOp.Outcome} count={noOp.Count} written={noOp.WrittenPaths.Count} requests={noOp.WriteRequests}");
            noOp.Outcome.Should().Be("Imported", "no marker exists for this fingerprint, so the run is not short-circuited");
            StaticRepoImporter.AttemptChangedNothing(noOp).Should().BeTrue(
                "a scoped run over unchanged content writes nothing — the shape this test is about");
            // The run's observable completes only after the attempt was removed, so the store is read
            // once, directly, with no polling: any attempt path not in the baseline is this run's trail.
            var left = (await Attempts(partition)).Except(baseline, StringComparer.Ordinal).ToArray();
            left.Should().BeEmpty(
                $"no-op run {i} changed nothing, so its attempt node must not be in the store (MeshWeaver#9588)");
        }

        string.Join(",", await Attempts(partition)).Should().Be(string.Join(",", baseline),
            "three runs that changed nothing must not leave three attempt nodes (MeshWeaver#9588)");
    }

    [Fact(Timeout = 240000)]
    public async Task AnAttemptThatWrote_KeepsItsLog()
    {
        var partition = "Nw" + Guid.NewGuid().ToString("N")[..8];
        var source = new FakeRepoSource(partition)
        {
            Root = Space(partition),
            Nodes = [Page(partition, "A", "v1")],
        };
        (await StaticRepoImporter.ImportSource(Mesh, source)
                .FirstAsync().Timeout(120.Seconds()).Await(TestContext.Current.CancellationToken))
            .Outcome.Should().Be("Imported");
        var baseline = await Attempts(partition);

        source.Nodes = [Page(partition, "A", "v2")];
        var wrote = await StaticRepoImporter
            .ImportSource(Mesh, source, null, null, new HashSet<string> { $"{partition}/A" })
            .FirstAsync().Timeout(120.Seconds()).Await(TestContext.Current.CancellationToken);
        wrote.WrittenPaths.Should().Contain($"{partition}/A");
        StaticRepoImporter.AttemptChangedNothing(wrote).Should().BeFalse();

        var after = await Attempts(partition);
        after.Except(baseline, StringComparer.Ordinal).Should().ContainSingle(
            "an attempt that changed something keeps its log");
    }

    [Fact]
    public void AttemptChangedNothing_IsFalseForEveryEffectOrFinding()
    {
        var clean = new StaticRepoImportResult("P", "f", "Imported");
        StaticRepoImporter.AttemptChangedNothing(clean).Should().BeTrue();
        StaticRepoImporter.AttemptChangedNothing(clean with { Outcome = "Failed" }).Should().BeFalse();
        StaticRepoImporter.AttemptChangedNothing(clean with { Outcome = StaticRepoImportResult.ContentErrorsOutcome }).Should().BeFalse();
        StaticRepoImporter.AttemptChangedNothing(clean with { Count = 1 }).Should().BeFalse();
        StaticRepoImporter.AttemptChangedNothing(clean with { WriteRequests = 1 }).Should().BeFalse();
        StaticRepoImporter.AttemptChangedNothing(clean with { Preserved = 1 }).Should().BeFalse();
        StaticRepoImporter.AttemptChangedNothing(clean with { PruneRefused = true }).Should().BeFalse();
        StaticRepoImporter.AttemptChangedNothing(clean with { PrunedPaths = ["P/x"] }).Should().BeFalse();
        StaticRepoImporter.AttemptChangedNothing(clean with { HeldNodeTypePaths = ["P/T"] }).Should().BeFalse();
        var held = clean with { HeldNodeTypePaths = ["P/T"], Preserved = 1 };
        StaticRepoImporter.AttemptChangedNothing(held).Should().BeFalse("the first hold is news");
        StaticRepoImporter.AttemptChangedNothing(held with { HeldAgainNodeTypePaths = ["P/T"] }).Should().BeTrue();
        StaticRepoImporter.AttemptChangedNothing(held with { HeldAgainNodeTypePaths = ["P/T"], Preserved = 2 })
            .Should().BeFalse("a kept local change beside the hold is a finding");
        StaticRepoImporter.AttemptChangedNothing(clean with { ContentFilesChanged = true }).Should().BeFalse();
        StaticRepoImporter.AttemptChangedNothing(clean with { BlockedCreatePaths = ["P/y"] }).Should().BeFalse();
    }

    /// <summary>The per-attempt node paths (<c>import-{fingerprint}-{ts}-{rand}</c>; the marker is
    /// <c>import-{fingerprint}</c>) under the partition's <c>_Activity</c>, read from the STORE itself
    /// (<see cref="IStorageAdapter.ListChildPaths"/>) — not through the query index, whose lag would
    /// let an absence check pass while the node still exists.</summary>
    private async Task<IReadOnlyList<string>> Attempts(string partition)
    {
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var (nodePaths, _) = await storage.ListChildPaths($"{partition}/_Activity").FirstAsync()
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return nodePaths
            .Where(path =>
            {
                var id = path[(path.LastIndexOf('/') + 1)..];
                return id.StartsWith("import-", StringComparison.Ordinal) && id.Count(c => c == '-') >= 3;
            })
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static MeshNode Space(string partition) => new(partition)
    {
        Name = "No-op Import", NodeType = "Space", State = MeshNodeState.Active,
        Content = new MarkdownContent { Content = "# No-op Import\n\nfixture." }
    };

    private static MeshNode Page(string partition, string id, string revision) =>
        new(id, partition)
        {
            NodeType = "Markdown", Name = $"Page {id}", State = MeshNodeState.Active,
            Content = new MarkdownContent { Content = $"# Page {id}\n\n{revision}" }
        };

    private sealed class FakeRepoSource(string partition) : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;
        public List<MeshNode> Nodes { get; set; } = [];
        public MeshNode? Root { get; set; }
        public IReadOnlyList<MeshNode> EnumerateSourceNodes() => Nodes;
        public MeshNode? PartitionRoot => Root;
    }
}
