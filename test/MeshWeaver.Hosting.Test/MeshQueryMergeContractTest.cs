using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Xunit;
using MeshWeaver.Fixture;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Pins the <c>MergeProviderObservables</c> contract enforcement: the merged query's Initial
/// gates on EVERY provider emitting one, so a provider whose observable COMPLETES without an
/// Initial (an <c>Observable.Empty</c>-shaped branch, a swallowed fault, an early-disposed inner
/// chain) used to starve the gate FOREVER — the consumer's <c>Take(1)</c>/<c>FirstAsync</c> never
/// fired. Prod repro (2026-07-03): every real-user unpinned structured search hung the full
/// 300s MCP window with PostgreSQL idle and no error logged anywhere.
///
/// <para>The merge now counts a silent completion as an EMPTY Initial (loud warning naming the
/// provider) so the healthy providers' results flow. These tests drive the merge through the
/// public <see cref="MeshQuery"/> surface with fake providers.</para>
/// </summary>
public class MeshQueryMergeContractTest
{
    private static readonly JsonSerializerOptions Options = new();

    /// <summary>Fake provider returning a canned observable for every query.</summary>
    internal sealed class FakeProvider(string name, Func<IObservable<QueryResultChange<MeshNode>>> factory)
        : IMeshQueryProvider
    {
        public string Name => name;

        public bool Matches(IReadOnlyList<string> queryNamespaces) => true;

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
            => (IObservable<QueryResultChange<T>>)factory();

        public IObservable<IReadOnlyCollection<QueryResult>> Query(MeshQueryRequest request, JsonSerializerOptions options)
            => Observable.Return((IReadOnlyCollection<QueryResult>)Array.Empty<QueryResult>());

        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
            string basePath, string prefix, JsonSerializerOptions options,
            AutocompleteMode mode = AutocompleteMode.RelevanceFirst, int limit = 10,
            string? contextPath = null, string? context = null)
            => Observable.Return((IReadOnlyCollection<QueryResult>)Array.Empty<QueryResult>());

        public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options)
            => Observable.Return<T?>(default);
    }

    internal static QueryResultChange<MeshNode> Initial(params MeshNode[] nodes) => new()
    {
        ChangeType = QueryChangeType.Initial,
        Items = nodes,
        Timestamp = DateTimeOffset.UtcNow,
    };

    internal static MeshNode Node(string path) => new(path.Split('/').Last(),
        path.Contains('/') ? path[..path.LastIndexOf('/')] : null)
    {
        Name = path,
        NodeType = "Markdown",
        State = MeshNodeState.Active,
    };

    [Fact(Timeout = 30_000)]
    public async Task ProviderCompletingWithoutInitial_DoesNotStarveTheMerge()
    {
        var healthy = new FakeProvider("healthy",
            () => Observable.Return(Initial(Node("a/one"), Node("b/two"))));
        // The defect shape: completes WITHOUT emitting an Initial.
        var silent = new FakeProvider("silent", Observable.Empty<QueryResultChange<MeshNode>>);

        var query = new MeshQuery([healthy, silent], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);

        change.ChangeType.Should().Be(QueryChangeType.Initial);
        var paths = change.Items.Select(n => n.Path).ToList();
        paths.Should().HaveCount(2);
        paths.Should().Contain("a/one");
        paths.Should().Contain("b/two");
    }

    [Fact(Timeout = 30_000)]
    public async Task AllProvidersSilent_EmitsEmptyInitial()
    {
        var silentA = new FakeProvider("silentA", Observable.Empty<QueryResultChange<MeshNode>>);
        var silentB = new FakeProvider("silentB", Observable.Empty<QueryResultChange<MeshNode>>);

        var query = new MeshQuery([silentA, silentB], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);

        change.ChangeType.Should().Be(QueryChangeType.Initial);
        change.Items.Should().BeEmpty();
        // 🚨 …and the frame SAYS SO. An empty nobody answered is not the same fact as an empty
        // every provider agreed on, and a consumer that CACHES the answer needs the difference:
        // MeshNodeStreamCache replays a first frame for the life of the process, so a fabricated
        // empty became a node reading absent forever (MeshWeaver#4557, #1246).
        change.SilentProviders.Should().NotBeNull()
            .And.Contain("silentA").And.Contain("silentB");
    }

    /// <summary>
    /// The counterpart, and the one that keeps the flag meaningful: when every provider ANSWERED,
    /// nothing is named — an empty result from providers that all spoke is a real answer, cacheable
    /// like any other.
    /// </summary>
    // 240_000, not the file's older 30_000: an attribute argument must be a constant, and the
    // outer bound has to DOMINATE the inner TestTimeouts.Convergence wait (216 s at the CI
    // factor) or the xunit kill pre-empts it and the failure cannot say what it waited for.
    [Fact(Timeout = 240_000)]
    public async Task EveryProviderAnswered_NamesNoSilentProvider()
    {
        var emptyButAnswering = new FakeProvider("answers-empty", () => Observable.Return(Initial()));
        var answering = new FakeProvider("answers", () => Observable.Return(Initial(Node("a/one"))));

        var query = new MeshQuery([emptyButAnswering, answering], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.SilentProviders.Should().BeNull(
            "every provider emitted its Initial, so this snapshot is an answer");
    }

    /// <summary>
    /// A LONE provider that completes without an Initial used to leave the merged stream completing
    /// with NO frame at all — and a consumer that caches the first frame caches "completed,
    /// nothing" just as durably as a fabricated empty. The single-provider path now honours the
    /// same contract as the merge: deliver an empty Initial that NAMES the provider.
    /// </summary>
    // 240_000, not the file's older 30_000: an attribute argument must be a constant, and the
    // outer bound has to DOMINATE the inner TestTimeouts.Convergence wait (216 s at the CI
    // factor) or the xunit kill pre-empts it and the failure cannot say what it waited for.
    [Fact(Timeout = 240_000)]
    public async Task ASingleSilentProvider_AnswersAnEmptyInitialThatNamesIt()
    {
        var silent = new FakeProvider("lonely-silent", Observable.Empty<QueryResultChange<MeshNode>>);

        var query = new MeshQuery([silent], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.ChangeType.Should().Be(QueryChangeType.Initial);
        change.Items.Should().BeEmpty();
        change.SilentProviders.Should().NotBeNull().And.ContainSingle()
            .Which.Should().Be("lonely-silent");
    }

    /// <summary>
    /// The denominator rides the merge (MeshWeaver #4274): the partitions each provider says it
    /// READ FROM are unioned onto the merged Initial, in first-seen order, deduplicated. A merge
    /// where one provider reports and one does not carries the reporting one's set — a partial
    /// denominator a caller can still read a zero against.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ReportedPartitions_AreUnionedOntoTheMergedInitial()
    {
        var reporting = new FakeProvider("reporting",
            () => Observable.Return(Initial(Node("acme/one")) with { Partitions = ["acme", "shared"] }));
        var alsoReporting = new FakeProvider("alsoReporting",
            () => Observable.Return(Initial(Node("shared/two")) with { Partitions = ["shared", "docs"] }));
        var silent = new FakeProvider("silent", () => Observable.Return(Initial()));

        var query = new MeshQuery([reporting, alsoReporting, silent], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown partitions:all", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.Partitions.Should().Equal(new[] { "acme", "shared", "docs" },
            "the union of what the reporting providers read, deduplicated, and a silent provider adds nothing");
    }

    /// <summary>
    /// The negative control that keeps the union honest: when NO provider reports, the merged
    /// Initial's <see cref="QueryResultChange{T}.Partitions"/> is null — unknown — never an empty
    /// list that would read as "read from no partition" or be mistaken for a complete denominator.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task NoProviderReporting_LeavesPartitionsNull()
    {
        var a = new FakeProvider("a", () => Observable.Return(Initial(Node("p/one"))));
        var b = new FakeProvider("b", () => Observable.Return(Initial(Node("q/two"))));

        var query = new MeshQuery([a, b], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown partitions:all", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.Partitions.Should().BeNull("an unreported denominator is unknown, not empty");
        change.PartiallyReadPartitions.Should().BeNull("an unassessed partial-read verdict is unknown, not 'none partial'");
    }

    /// <summary>
    /// #6564: a partition the caller reads only IN PART (its grants do not cover the partition
    /// root, so the row filter hid a subtree) must reach the merged Initial, unioned across the
    /// providers that assessed it. A partition one provider read in part is not made whole by
    /// another, and a provider that did not assess adds nothing. Dropping it here is exactly how a
    /// pre-deploy sweep read a clean zero over a broken NodeType it could not see.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task PartiallyReadPartitions_AreUnionedOntoTheMergedInitial()
    {
        var a = new FakeProvider("a", () => Observable.Return(Initial(Node("acme/one")) with
        {
            Partitions = ["acme", "meshweaver"],
            PartiallyReadPartitions = ["meshweaver"],
        }));
        var b = new FakeProvider("b", () => Observable.Return(Initial() with
        {
            Partitions = ["meshweaver", "docs"],
            PartiallyReadPartitions = ["docs", "meshweaver"],
        }));
        var unassessed = new FakeProvider("unassessed", () => Observable.Return(Initial()));

        var query = new MeshQuery([a, b, unassessed], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:NodeType partitions:all", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.PartiallyReadPartitions.Should().Equal(new[] { "meshweaver", "docs" },
            "the union of what the assessing providers read only in part, deduplicated");
    }

    /// <summary>
    /// A provider that answered every row but by a weaker method (a free-text search answered
    /// lexically because the query embedding was late — MeshWeaver.Plugins#5383) says so in
    /// <see cref="QueryResultChange{T}.Degradations"/>, and the merged Initial carries the union: a
    /// degraded slice is never hidden by a healthy provider beside it. Not a floor: rows are all there.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task Degradations_AreUnionedOntoTheMergedInitial_AndAreNotAFloor()
    {
        const string late = "semantic ranking unavailable: the query embedding did not arrive within 3 s";
        var degraded = new FakeProvider("degraded", () => Observable.Return(Initial(Node("acme/one")) with
        {
            Degradations = [late],
        }));
        var alsoDegraded = new FakeProvider("alsoDegraded", () => Observable.Return(Initial(Node("docs/two")) with
        {
            Degradations = [late, "  "],
        }));
        var healthy = new FakeProvider("healthy", () => Observable.Return(Initial(Node("q/three"))));

        var query = new MeshQuery([degraded, alsoDegraded, healthy], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "alpha partitions:all", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.Degradations.Should().Equal(new[] { late }, "deduplicated, blanks dropped");
        change.Items.Should().HaveCount(3, "a degradation drops no row");
        change.SilentProviders.Should().BeNull("a degraded answer is an answer, not a floor");
    }

    /// <summary>The negative control: nothing degraded leaves the field null.</summary>
    [Fact(Timeout = 60_000)]
    public async Task NoDegradation_LeavesDegradationsNull()
    {
        var a = new FakeProvider("a", () => Observable.Return(Initial(Node("p/one"))));

        var query = new MeshQuery([a], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "alpha partitions:all", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.Degradations.Should().BeNull();
    }

    /// <summary>
    /// The negative control for <see cref="PartiallyReadPartitions_AreUnionedOntoTheMergedInitial"/>:
    /// a provider that assessed and found every partition covered reports an EMPTY list, and the
    /// merged Initial keeps it empty ("assessed, none partial"). It must not collapse to null
    /// ("unknown"), which would make a fully covered sweep unable to pass.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AssessedAndFullyCovered_StaysEmptyNotNull()
    {
        var covered = new FakeProvider("covered", () => Observable.Return(Initial(Node("acme/one")) with
        {
            Partitions = ["acme"],
            PartiallyReadPartitions = [],
        }));

        var query = new MeshQuery([covered], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:NodeType partitions:all", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.PartiallyReadPartitions.Should().NotBeNull().And.BeEmpty();
    }

    /// <summary>
    /// The false pass the plain union would produce: one provider read <c>legacy</c> and did NOT
    /// assess it (null verdict), another assessed its own partition and found it covered (empty
    /// list). Unioning only the verdicts gives <c>[]</c>, "every partition read is fully covered",
    /// over a partition nobody assessed. The merge must stay null ("not assessed") instead.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AProviderThatReadPartitionsWithoutAssessing_KeepsTheMergedVerdictUnknown()
    {
        var legacy = new FakeProvider("legacy", () => Observable.Return(Initial(Node("legacy/one")) with
        {
            Partitions = ["legacy"],
        }));
        var covered = new FakeProvider("covered", () => Observable.Return(Initial(Node("acme/one")) with
        {
            Partitions = ["acme"],
            PartiallyReadPartitions = [],
        }));

        var query = new MeshQuery([legacy, covered], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:NodeType partitions:all", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.Partitions.Should().Equal(new[] { "legacy", "acme" });
        change.PartiallyReadPartitions.Should().BeNull(
            "'legacy' was read and never assessed, so 'none partial' would be a claim nobody measured");
    }

    /// <summary>
    /// The single-provider fast path clips through <c>ClipMergedInitial</c> with a <c>with</c>
    /// expression, so the provider's report must survive it unchanged.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task SingleProvider_ReportedPartitionsSurviveTheClip()
    {
        var a = new FakeProvider("a",
            () => Observable.Return(Initial(Node("p/one"), Node("p/two")) with { Partitions = ["p"] }));

        var query = new MeshQuery([a], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "namespace:p", Limit = 1 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.Items.Should().HaveCount(1, "the Limit clip applied");
        change.Partitions.Should().Equal("p");
    }

    [Fact(Timeout = 30_000)]
    public async Task HealthyProviders_MergeUnchanged()
    {
        var a = new FakeProvider("a", () => Observable.Return(Initial(Node("p/one"))));
        var b = new FakeProvider("b", () => Observable.Return(Initial(Node("q/two"))));

        var query = new MeshQuery([a, b], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);

        var paths = change.Items.Select(n => n.Path).ToList();
        paths.Should().HaveCount(2);
        paths.Should().Contain("p/one");
        paths.Should().Contain("q/two");
    }

    /// <summary>
    /// The single-provider fast path is wrapped by the Initial stall probe (a diagnostic timer
    /// that names a provider which never delivers its Initial). The wrapper must be TRANSPARENT:
    /// the Limit clip still applies and the emission flows unchanged.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task SingleProvider_ClipStillApplies_ThroughStallProbeWrapper()
    {
        var a = new FakeProvider("a",
            () => Observable.Return(Initial(Node("p/one"), Node("p/two"), Node("p/three"))));

        var query = new MeshQuery([a], hub: null!);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 2 }, Options)
            .FirstAsync()
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);

        change.ChangeType.Should().Be(QueryChangeType.Initial);
        change.Items.Should().HaveCount(2, "the Limit clip must still apply through the probe wrapper");
    }

    /// <summary>
    /// A single provider's error must surface on the consumer's OnError unchanged — the stall
    /// probe wrapper may only observe, never swallow.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task SingleProvider_ErrorPropagates_ThroughStallProbeWrapper()
    {
        var boom = new FakeProvider("boom",
            () => Observable.Throw<QueryResultChange<MeshNode>>(
                new InvalidOperationException("backing store down")));

        var query = new MeshQuery([boom], hub: null!);

        var act = () => ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 10 }, Options)
            .FirstAsync()
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>
    /// Near matches (Plugins#7187) answer only a query nothing matches: alone they arrive marked, and beside a row
    /// of another provider that does match they are left out, whichever provider answers first.
    /// </summary>
    [Theory(Timeout = TestTimeouts.TestMilliseconds)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NearMatches_AreMarked_AndNeverMixedWithAMatch(bool anotherMatches, bool matchFirst)
    {
        var near = new FakeProvider("near", () => Observable.Return(Initial(Node("a/near")) with { Approximate = true }));
        var other = new FakeProvider("other",
            () => Observable.Return(anotherMatches ? Initial(Node("b/match")) : Initial()));

        var change = await ((IMeshQueryCore)new MeshQuery(matchFirst ? [other, near] : [near, other], hub: null!))
            .Query<MeshNode>(new MeshQueryRequest { Query = "recycel partitions:all", TolerateTypos = true }, Options)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        change.Items.Select(n => n.Path).Should().Equal(anotherMatches ? "b/match" : "a/near");
        change.Approximate.Should().Be(!anotherMatches);
    }
}
