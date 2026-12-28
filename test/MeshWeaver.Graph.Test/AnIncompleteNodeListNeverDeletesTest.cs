using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive;
using MeshWeaver.Fixture;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A source sync and a source retirement list the partition's nodes before they delete, and a delete takes
/// everything below a node with it. A list with gaps does not show what that would be, so the pass deletes
/// nothing, says so, and the next pass with a whole list does the rest (MeshWeaver#10356).
/// </summary>
public class AnIncompleteNodeListNeverDeletesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly string partition = "List" + Guid.NewGuid().ToString("N")[..8];
    private readonly ListsInPart list = new();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder)
            .ConfigureServices(services => services.AddSingleton<IMeshQueryProvider>(list));

    [Theory]
    [InlineData(Gap.Incomplete)]
    [InlineData(Gap.NoAnswer)]
    public async Task ASync_KeepsWhatTheSourceDropped_UntilTheListIsWhole(Gap gap)
    {
        await Import(Page("Stays", "old"), Page("Dropped", "old"));

        list.Of = (partition, gap);
        var inPart = await Import(Page("Stays", "new"), Page("Added", "new"));
        (await Text("Dropped")).Should().Be("old", "nobody knows what lies below it");
        (await Text("Stays")).Should().Be("new", "updates go on");
        (await Text("Added")).Should().Be("new", "creates go on");
        inPart.PrunedPaths.Should().BeEmpty();
        inPart.PruneRefused.Should().BeTrue("the pass says that it deleted nothing");

        list.Of = null;
        var whole = await Import(Page("Stays", "new"), Page("Added", "new"));
        whole.PrunedPaths.Should().Equal($"{partition}/Dropped");
        whole.PruneRefused.Should().BeFalse();
        (await Text("Dropped")).Should().BeNull("the same source with a whole list deletes it");
    }

    [Theory]
    [InlineData(Gap.Incomplete)]
    [InlineData(Gap.NoAnswer)]
    public async Task ARetirement_KeepsEverything_UntilTheListIsWhole(Gap gap)
    {
        await Import(Page("One", "old"));

        list.Of = (partition, gap);
        var inPart = await Retire();
        (await Text("One")).Should().Be("old");
        inPart.PrunedPaths.Should().BeEmpty();
        inPart.PruneRefused.Should().BeTrue();

        list.Of = null;
        var whole = await Retire();
        whole.PrunedPaths.Should().Equal($"{partition}/One");
        whole.PruneRefused.Should().BeFalse();
        (await Text("One")).Should().BeNull();
    }

    private Task<StaticRepoImportResult> Import(params MeshNode[] nodes) =>
        StaticRepoImporter.ImportSource(Mesh, new Source(partition, nodes))
            .FirstAsync().Timeout(TestTimeouts.CrossSilo).Await(TestContext.Current.CancellationToken);

    private Task<StaticRepoImportResult> Retire() =>
        StaticRepoImporter.RetireSource(Mesh, partition, "the test")
            .FirstAsync().Timeout(TestTimeouts.CrossSilo).Await(TestContext.Current.CancellationToken);

    private async Task<string?> Text(string id)
    {
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var node = await storage.Read($"{partition}/{id}", Mesh.JsonSerializerOptions)
            .DefaultIfEmpty().FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return node?.ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)?.Content;
    }

    private MeshNode Page(string id, string text) => new(id, partition)
    {
        NodeType = "Markdown", Name = id, State = MeshNodeState.Active,
        Content = new MarkdownContent { Content = text },
    };

    private sealed class Source(string partition, IReadOnlyList<MeshNode> nodes) : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;
        public IReadOnlyList<MeshNode> EnumerateSourceNodes() => nodes;
        public MeshNode? PartitionRoot => new(partition)
        {
            Name = partition, NodeType = "Space", State = MeshNodeState.Active,
            Content = new MarkdownContent { Content = "# root" },
        };
    }

    public enum Gap { Incomplete, NoAnswer }

    /// <summary>One more query provider. For the list of one partition's nodes it does not give a whole answer.</summary>
    private sealed class ListsInPart : IMeshQueryProvider
    {
        public (string Partition, Gap Gap)? Of { get; set; }

        public string Name => nameof(ListsInPart);

        public bool Matches(IReadOnlyList<string> queryNamespaces) => true;

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        {
            var whole = new QueryResultChange<T> { ChangeType = QueryChangeType.Initial, Items = [], Timestamp = DateTimeOffset.UtcNow };
            if (Of is not { } of || !request.EffectiveQueries.Any(q => q.StartsWith($"path:{of.Partition} scope:descendants", StringComparison.Ordinal)))
                return Observable.Return(whole);
            return of.Gap == Gap.Incomplete
                ? Observable.Return(whole with { SnapshotIncomplete = true })
                : Observable.Empty<QueryResultChange<T>>();
        }

        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
            string basePath, string prefix, JsonSerializerOptions options, AutocompleteMode mode = AutocompleteMode.RelevanceFirst,
            int limit = 10, string? contextPath = null, string? context = null) =>
            Observable.Return<IReadOnlyCollection<QueryResult>>([]);

        public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options) => Observable.Return<T?>(default);
    }
}
