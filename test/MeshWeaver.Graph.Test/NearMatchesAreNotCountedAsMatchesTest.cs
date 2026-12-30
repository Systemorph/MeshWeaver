using System;
using System.Collections.Generic;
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
/// The search tool reports near matches (<see cref="QueryResultChange{T}.Approximate"/>, MeshWeaver.Plugins#7187)
/// apart from matches: an assistant or a script reads <c>count: 0</c> as "there is none" and creates on it, and
/// reads a row in <c>results</c> as "contains these words". A caller that did not ask gets no near match at all.
/// </summary>
public class NearMatchesAreNotCountedAsMatchesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Mistyped = "recycel";
    private const string Folder = "NearMatchProbe";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .ConfigureServices(services => services.AddSingleton<IMeshQueryProvider>(new TypoTolerantStore()));

    [Fact(Timeout = TestTimeouts.TestMilliseconds)]
    public async Task TheSearchTool_CountsNone_AndListsTheNearMatchesApart()
    {
        var answer = await new MeshOperations(Mesh).Search($"{Mistyped} namespace:{Folder} scope:descendants")
            .Should().Within(TestTimeouts.Convergence).Emit("the operation must answer", TestContext.Current.CancellationToken);
        Output.WriteLine(answer);
        var envelope = JsonDocument.Parse(answer).RootElement;

        envelope.GetProperty("count").GetInt32().Should().Be(0);
        envelope.GetProperty("results").GetArrayLength().Should().Be(0);
        envelope.GetProperty("truncated").GetBoolean().Should().BeFalse();
        envelope.GetProperty("approximate")[0].GetProperty("path").GetString().Should().Be($"{Folder}/Recycle");
        envelope.GetProperty("approximateHint").GetString().Should().Contain("never as proof");
        envelope.TryGetProperty("degradedHint", out _).Should().BeFalse("that hint says every row matches and asks for a retry");
    }

    /// <summary>The shape of every existence check in the platform: a plain request, whose empty answer means "create it".</summary>
    [Fact(Timeout = TestTimeouts.TestMilliseconds)]
    public async Task AnExistenceCheck_ThatDidNotAskForNearMatches_StaysEmpty()
    {
        var service = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var change = await service.Query<MeshNode>(MeshQueryRequest.FromQuery($"{Mistyped} namespace:{Folder} scope:descendants"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        change.Items.Should().BeEmpty();
        change.Approximate.Should().BeFalse();
    }

    /// <summary>A store that honours <see cref="MeshQueryRequest.TolerateTypos"/> for the mistyped word.</summary>
    private sealed class TypoTolerantStore : IMeshQueryProvider
    {
        public string Name => nameof(TypoTolerantStore);

        public bool Matches(IReadOnlyList<string> queryNamespaces) => true;

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        {
            var near = request.TolerateTypos && request.Query.Contains(Mistyped, StringComparison.Ordinal);
            var row = new MeshNode("Recycle", Folder) { Name = "Recycle", NodeType = "Markdown", State = MeshNodeState.Active };
            return Observable.Return(new QueryResultChange<T>
            {
                ChangeType = QueryChangeType.Initial,
                Items = near && row is T typed ? [typed] : [],
                Approximate = near,
                Query = new QueryParser().Parse(request.Query),
                Timestamp = DateTimeOffset.UtcNow,
            });
        }

        public IObservable<IReadOnlyCollection<QueryResult>> Query(MeshQueryRequest request, JsonSerializerOptions options)
            => Observable.Return<IReadOnlyCollection<QueryResult>>([]);

        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
            string basePath, string prefix, JsonSerializerOptions options,
            AutocompleteMode mode = AutocompleteMode.RelevanceFirst, int limit = 10,
            string? contextPath = null, string? context = null)
            => Observable.Return<IReadOnlyCollection<QueryResult>>([]);

        public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options)
            => Observable.Return<T?>(default);
    }
}
