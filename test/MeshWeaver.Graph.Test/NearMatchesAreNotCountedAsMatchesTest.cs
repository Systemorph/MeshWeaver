using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.AI;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence.Query;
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

    [Fact(Timeout = 120_000)]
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
    [Fact(Timeout = 120_000)]
    public async Task AnExistenceCheck_ThatDidNotAskForNearMatches_StaysEmpty()
    {
        var service = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var change = await service.Query<MeshNode>(MeshQueryRequest.FromQuery($"{Mistyped} namespace:{Folder} scope:descendants"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        change.Items.Should().BeEmpty();
        change.Approximate.Should().BeFalse();
    }

    /// <summary>
    /// Near matches answer only a query nothing matches: alone they arrive marked. Beside a row of another provider
    /// that does match they are left out, whichever provider answers first; what the near provider left out of its own
    /// answer is not counted then, and a row both name is kept as the match it is.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NearMatches_AreMarked_AndNeverMixedWithAMatch(bool anotherMatches, bool matchFirst)
    {
        var near = new FixedAnswer("near", true, "a/both", "a/near", "a/near");
        var other = anotherMatches ? new FixedAnswer("other", false, "b/match", "a/both") : new FixedAnswer("other", false);

        var change = await ((IMeshQueryCore)new MeshQuery(matchFirst ? [other, near] : [near, other], Mesh))
            .Query<MeshNode>(new MeshQueryRequest { Query = $"{Mistyped} partitions:all", TolerateTypos = true }, Mesh.JsonSerializerOptions)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        change.Items.Select(n => n.Path).Order(StringComparer.Ordinal).Should().Equal("a/both", anotherMatches ? "b/match" : "a/near");
        change.Approximate.Should().Be(!anotherMatches);
        change.OmittedRows.Should().Be(anotherMatches ? 0 : 1);
    }

    /// <summary>
    /// A row that changes while another provider still reads belongs to the first answer (#10503). When a matching
    /// provider announces a row the near provider already named, the row is a match and is kept as one. When the near
    /// provider announces a change of a row a matching provider holds, the row stays a match.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARowThatChangesBeforeTheFirstAnswer_StaysAMatch(bool nearProviderAnnounces)
    {
        using var near = new Subject<QueryResultChange<MeshNode>>();
        using var match = new Subject<QueryResultChange<MeshNode>>();
        using var slow = new Subject<QueryResultChange<MeshNode>>();
        var answer = ((IMeshQueryCore)new MeshQuery(
                [new StreamedAnswer("near", near), new StreamedAnswer("match", match), new StreamedAnswer("slow", slow)], Mesh))
            .Query<MeshNode>(new MeshQueryRequest { Query = $"{Mistyped} partitions:all", TolerateTypos = true }, Mesh.JsonSerializerOptions)
            .Replay();
        using var open = answer.Connect();

        // Sent only once all three are read: a replay to a later reader would lose the order between providers.
        await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L)
            .FirstAsync(_ => near.HasObservers && match.HasObservers && slow.HasObservers)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        near.OnNext(Change(QueryChangeType.Initial, true, "a/both", "a/near"));
        match.OnNext(nearProviderAnnounces ? Change(QueryChangeType.Initial, false, "a/both") : Change(QueryChangeType.Initial, false));
        (nearProviderAnnounces ? near : match).OnNext(Change(
            nearProviderAnnounces ? QueryChangeType.Updated : QueryChangeType.Added, false, "a/both"));
        slow.OnNext(Change(QueryChangeType.Initial, false));

        var first = await answer.FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        first.Items.Select(n => n.Path).Should().Equal("a/both");
        first.Approximate.Should().BeFalse();
    }

    private static QueryResultChange<MeshNode> Change(QueryChangeType type, bool approximate, params string[] paths) => new()
    {
        ChangeType = type,
        Items = paths.Select(MeshNode.FromPath).Select(node => node with { Name = node.Id, NodeType = "Markdown" }).ToList(),
        Approximate = approximate,
        Query = new QueryParser().Parse(Mistyped),
        Timestamp = DateTimeOffset.UtcNow,
    };

    /// <summary>A provider that answers what the test sends, when it sends it.</summary>
    private sealed class StreamedAnswer(string name, IObservable<QueryResultChange<MeshNode>> answers) : AnsweringProvider
    {
        public override string Name => name;

        public override IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
            => answers.OfType<QueryResultChange<T>>();
    }

    /// <summary>A store that honours <see cref="MeshQueryRequest.TolerateTypos"/> for the mistyped word.</summary>
    private sealed class TypoTolerantStore : AnsweringProvider
    {
        public override string Name => nameof(TypoTolerantStore);

        public override IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        {
            var near = request.TolerateTypos && request.Query.Contains(Mistyped, StringComparison.Ordinal);
            return Answer<T>(request, near, near ? [$"{Folder}/Recycle"] : []);
        }
    }

    private sealed class FixedAnswer(string name, bool approximate, params string[] paths) : AnsweringProvider
    {
        public override string Name => name;

        public override IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
            => Answer<T>(request, approximate, paths);
    }

    private abstract class AnsweringProvider : IMeshQueryProvider
    {
        public abstract string Name { get; }

        public bool Matches(IReadOnlyList<string> queryNamespaces) => true;

        public abstract IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options);

        protected static IObservable<QueryResultChange<T>> Answer<T>(MeshQueryRequest request, bool approximate, string[] paths)
            => Observable.Return(new QueryResultChange<T>
            {
                ChangeType = QueryChangeType.Initial,
                Items = paths.Select(MeshNode.FromPath)
                    .Select(node => node with { Name = node.Id, NodeType = "Markdown", State = MeshNodeState.Active })
                    .OfType<T>().ToList(),
                Approximate = approximate,
                Query = new QueryParser().Parse(request.Query),
                Timestamp = DateTimeOffset.UtcNow,
            });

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
