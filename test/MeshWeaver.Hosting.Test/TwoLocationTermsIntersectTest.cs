using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>Two location terms in one query are BOTH constraints</b> — the rows each names, intersected.
///
/// <para>Reported 2026-11-30 on the "Mesh search catalog" doc page: the control's hidden query is
/// <c>namespace:Doc/GUI nodeType:Markdown</c>, the viewer typed (or picked a suggestion that wrote)
/// <c>path:Doc/GUI/LayoutGrid</c>, and the composed <c>namespace:Doc/GUI nodeType:Markdown
/// path:Doc/GUI/LayoutGrid</c> answered "No items found" for a page that is right there. Both terms
/// wrote the parser's ONE path slot: the last one won, and the namespace term's default scope
/// (children) was applied to it — the query walked the children of the PAGE. The same slot let a
/// typed <c>namespace:Elsewhere</c> silently REPLACE a control's hidden scope.</para>
///
/// <para>Asserted twice: on <see cref="ParsedQuery"/>, which every executor consumes (the in-memory
/// walk, Postgres, Cosmos), and end to end through the real in-memory provider.</para>
/// </summary>
public class TwoLocationTermsIntersectTest
{
    private static readonly JsonSerializerOptions Options = new();

    private static ParsedQuery Parse(string query) => new QueryParser().Parse(query);

    /// <summary>The exact query the MeshSearch control composed for the report.</summary>
    private const string Reported = "namespace:Doc/GUI nodeType:Markdown path:Doc/GUI/LayoutGrid";

    [Fact]
    public void APathInsideTheHiddenNamespaceIsThatNode()
    {
        var parsed = Parse(Reported);

        parsed.Path.Should().Be("Doc/GUI/LayoutGrid");
        parsed.Scope.Should().Be(QueryScope.Exact, "path: names the node itself — never the children of the page");
        Conditions(parsed.Filter).Should().Contain(c => c.Selector == "namespace" && c.Value == "Doc/GUI",
            "the hidden namespace still constrains the row: the node must sit directly in Doc/GUI");
    }

    [Theory]
    [InlineData("path:Doc/GUI/LayoutGrid namespace:Doc/GUI nodeType:Markdown")]
    [InlineData("namespace:Doc/GUI nodeType:Markdown path:Doc/GUI/LayoutGrid")]
    [InlineData("namespace:Doc scope:descendants nodeType:Markdown path:Doc/GUI/LayoutGrid")]
    [InlineData("basePath:Doc nodeType:Markdown path:@Doc/GUI/LayoutGrid")]
    // A WILDCARD basePath is a filter with its own subtree scope — it never hands "descendants" to the path.
    [InlineData("basePath:Doc/* nodeType:Markdown path:Doc/GUI/LayoutGrid")]
    public void TheOrderOfTheTermsDoesNotDecideTheAnchor(string query)
    {
        var parsed = Parse(query);

        parsed.Path.Should().Be("Doc/GUI/LayoutGrid", $"'{query}': the exact node is the narrowest walk");
        parsed.Scope.Should().Be(QueryScope.Exact);
    }

    /// <summary>
    /// MeshWeaver#8699: the viewer had typed <c>path:</c> and not yet its value. The empty exact node
    /// was the narrowest term, became the anchor, and the query named no partition — Postgres fanned
    /// it out over every schema and logged <c>UnanchoredQueryException</c>. The concrete term walks;
    /// the empty one stays a filter, so the answer is the honest (empty) intersection.
    /// </summary>
    [Theory]
    [InlineData("namespace:Doc/GUI nodeType:Markdown path:", "Doc/GUI", QueryScope.Children)]
    [InlineData("path: namespace:Doc/GUI nodeType:Markdown", "Doc/GUI", QueryScope.Children)]
    [InlineData("namespace:Doc/GUI scope:descendants nodeType:Markdown path:", "Doc/GUI", QueryScope.Descendants)]
    [InlineData("path:Doc/GUI/LayoutGrid namespace:", "Doc/GUI/LayoutGrid", QueryScope.Exact)]
    public void AHalfTypedLocationNeverBecomesTheAnchor(string query, string path, QueryScope scope)
    {
        var parsed = Parse(query);

        parsed.Path.Should().Be(path, $"'{query}': the concrete location is the walk");
        parsed.Scope.Should().Be(scope);
        parsed.IsSufficientlySpecified().Should().BeTrue("a query with a concrete location is anchored — never a fan-out");
    }

    [Fact]
    public void AnEmptyLocationAloneStaysUnanchored()
    {
        Parse("nodeType:Markdown path:").IsSufficientlySpecified().Should().BeFalse(
            "nothing names a partition, and the fan-out guard must still see that");
    }

    [Fact]
    public void ATypedNamespaceNarrowsTheHiddenOne_NeverReplacesIt()
    {
        var parsed = Parse("namespace:Doc scope:descendants namespace:Doc/GUI");

        parsed.Path.Should().Be("Doc/GUI", "the level is the narrower walk");
        parsed.Scope.Should().Be(QueryScope.Children, "the scope written after Doc belongs to Doc, not to Doc/GUI");
        Conditions(parsed.Filter).Should().Contain(c => c.Selector == "namespace" && c.Operator == QueryOperator.Like
            && c.Value == "Doc/*", "Doc's subtree is still a constraint");
    }

    [Theory]
    [InlineData("namespace:Doc/GUI nodeType:Markdown", "Doc/GUI", QueryScope.Children)]
    [InlineData("scope:descendants namespace:Doc", "Doc", QueryScope.Descendants)]
    [InlineData("path:Doc scope:subtree", "Doc", QueryScope.Subtree)]
    [InlineData("namespace:Doc scope:subtree", "Doc", QueryScope.Descendants)]
    [InlineData("basePath:Doc", "Doc", QueryScope.Descendants)]
    public void ASingleLocationParsesExactlyAsBefore(string query, string path, QueryScope scope)
    {
        var parsed = Parse(query);

        parsed.Path.Should().Be(path);
        parsed.Scope.Should().Be(scope);
    }

    [Fact]
    public void AnOrInTheTextCannotEscapeTheOtherLocation()
    {
        var parsed = Parse("namespace:Doc/GUI path:Doc/GUI/LayoutGrid name:A OR name:B");

        parsed.Filter.Should().BeOfType<QueryAnd>("the location filter is AND-ed over the WHOLE expression")
            .Which.Children.Should().ContainSingle(c => c is QueryOr);
    }

    // ── End to end through the in-memory provider ─────────────────────────────────────────────

    [Theory(Timeout = 60_000)]
    [InlineData(Reported, new[] { "LayoutGrid" })]
    [InlineData("path:Doc/GUI/LayoutGrid namespace:Doc/GUI nodeType:Markdown", new[] { "LayoutGrid" })]
    [InlineData("namespace:Doc scope:descendants path:Doc/GUI/LayoutGrid", new[] { "LayoutGrid" })]
    [InlineData("namespace:Doc scope:descendants namespace:Doc/GUI nodeType:Markdown", new[] { "LayoutGrid", "MeshSearch" })]
    [InlineData("namespace:Doc/GUI nodeType:Markdown", new[] { "LayoutGrid", "MeshSearch" })]
    // The intersection is honest both ways: a path OUTSIDE the hidden namespace is not let in…
    [InlineData("namespace:Doc/GUI path:Doc/Architecture/Overview", new string[0])]
    // …a namespace that does not contain the other is no wider than either…
    [InlineData("namespace:Doc/GUI namespace:Doc/Architecture", new string[0])]
    // …and the hidden nodeType still filters the picked node.
    [InlineData("namespace:Doc/GUI nodeType:Agent path:Doc/GUI/LayoutGrid", new string[0])]
    [InlineData("basePath:Doc/* path:Doc/GUI/LayoutGrid", new[] { "LayoutGrid" })]
    [InlineData("basePath:Elsewhere/* path:Doc/GUI/LayoutGrid", new string[0])]
    // A half-typed `path:` (#8699) is anchored by the hidden namespace and still constrains: nothing.
    [InlineData("namespace:Doc/GUI nodeType:Markdown path:", new string[0])]
    public async Task TheProviderAnswersTheIntersection(string query, string[] expected)
    {
        var provider = await Provider(TestContext.Current.CancellationToken);

        var change = await provider.Query<MeshNode>(new MeshQueryRequest { Query = query, Limit = 50 }, Options)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.Items.Select(n => n.Id).OrderBy(id => id).Should().Equal(expected);
    }

    private static async Task<IMeshQueryCore> Provider(CancellationToken cancellationToken)
    {
        var store = new InMemoryStorageAdapter();
        MeshNode[] nodes =
        [
            new("Doc") { Name = "Doc", NodeType = "Markdown", State = MeshNodeState.Active },
            new("GUI", "Doc") { Name = "GUI", NodeType = "Markdown", State = MeshNodeState.Active },
            new("LayoutGrid", "Doc/GUI") { Name = "Layout Grid", NodeType = "Markdown", State = MeshNodeState.Active },
            new("MeshSearch", "Doc/GUI") { Name = "Mesh Search", NodeType = "Markdown", State = MeshNodeState.Active },
            new("Architecture", "Doc") { Name = "Architecture", NodeType = "Markdown", State = MeshNodeState.Active },
            new("Overview", "Doc/Architecture") { Name = "Overview", NodeType = "Markdown", State = MeshNodeState.Active },
        ];
        foreach (var node in nodes)
            await store.Write(node, Options).Await(cancellationToken);
        return new StorageAdapterMeshQueryProvider(persistence: store);
    }

    private static IEnumerable<QueryCondition> Conditions(QueryNode? node) => node switch
    {
        QueryComparison comparison => [comparison.Condition],
        QueryAnd and => and.Children.SelectMany(Conditions),
        QueryOr or => or.Children.SelectMany(Conditions),
        _ => [],
    };
}
