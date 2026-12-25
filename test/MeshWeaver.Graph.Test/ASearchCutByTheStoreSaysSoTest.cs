using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.AI;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// <c>search</c> says <c>truncated</c> when the store cut the answer, also when the merge folded two paths
/// that differ only in case and the frame therefore holds no more rows than the limit. Instance sync walks a
/// remote space namespace by namespace only when it reads <c>truncated: true</c>, and removes local nodes
/// that a complete listing does not name.
/// </summary>
public class ASearchCutByTheStoreSaysSoTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Partition = "CaseTwinProbe";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .ConfigureServices(services => services.AddSingleton<IMeshQueryProvider>(new TwinStore()));

    [Theory(Timeout = 120_000)]
    [InlineData(3, true)]    // the store holds 5 rows and is asked for 4
    [InlineData(4, true)]    // asked for 5, it returns all 5; the caller still sees 4 of 5 matches
    [InlineData(5, false)]   // asked for 6, it returns 5: nothing was cut
    public async Task TruncatedIsMeasuredOnWhatTheStoreReturned(int limit, bool truncated)
    {
        var answer = await new MeshOperations(Mesh)
            .Search($"namespace:{Partition} nodeType:Markdown sort:path", null, limit)
            .Should().Within(TestTimeouts.Convergence).Emit("the search must answer", TestContext.Current.CancellationToken);
        Output.WriteLine(answer);
        var envelope = JsonDocument.Parse(answer).RootElement;

        envelope.GetProperty("truncated").GetBoolean().Should().Be(truncated);
    }

    /// <summary>A store with five rows, two of whose paths differ only in case, that applies the limit itself.</summary>
    private sealed class TwinStore : IMeshQueryProvider
    {
        private static readonly MeshNode[] Rows =
            [.. new[] { "Doc", "doc", "e", "f", "g" }.Select(id => new MeshNode(id, Partition)
            {
                Name = id, NodeType = "Markdown", State = MeshNodeState.Active,
            })];

        public string Name => nameof(TwinStore);

        public bool Matches(IReadOnlyList<string> queryNamespaces) =>
            queryNamespaces.Any(ns => ns.StartsWith(Partition, StringComparison.Ordinal));

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options) =>
            Observable.Return(new QueryResultChange<T>
            {
                ChangeType = QueryChangeType.Initial,
                Items = request.EffectiveQueries.Any(q => q.Contains(Partition, StringComparison.Ordinal))
                    ? Rows.Take(request.Limit ?? int.MaxValue).OfType<T>().ToArray()
                    : [],
                Timestamp = DateTimeOffset.UtcNow,
            });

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
}
