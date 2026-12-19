using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Reactive.Assertions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The query text the fan-in echoes for attribution carries the query's SHAPE, never the values
/// of personal predicates. The stall terminal hands that text to the
/// <see cref="QueryProviderStalledException"/> (its <c>Message</c> and <c>Query</c>), to the
/// timeout terminal it reports and to the warning it logs; for a user lookup shaped
/// <c>nodeType:User partitions:all content.email:…</c> the raw text would put a person's e-mail
/// address into logs and error telemetry.
///
/// <para>Each case drives the merge through the public <see cref="MeshQuery"/> surface with a
/// provider that never answers — the shape of <see cref="QueryFanInStallIsTerminalTest"/> — and
/// reads the fault the consumer sees. Both branches of the merge are covered (a lone provider and
/// a provider beside a healthy one), because each hands the query text to the stall probe on its
/// own. The control is a query with no personal data: its text stays verbatim, so a redaction
/// that scrubbed the whole query would fail it.</para>
/// </summary>
public class QueryTextRedactionTest
{
    private const string Address = "someone@example.com";
    private const string Shape = "nodeType:User partitions:all content.email:";
    private const string UserLookup = Shape + Address;

    private static readonly JsonSerializerOptions Options = new();

    /// <summary>Four seconds contracts to a half-second fan-in rung, so the stall terminal fires
    /// quickly — the ladder <see cref="QueryFanInStallIsTerminalTest"/> uses.</summary>
    private static MeshOperationOptions ShortLadder => new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>Fake provider returning a canned observable for every query.</summary>
    private sealed class FakeProvider(string name, Func<IObservable<QueryResultChange<MeshNode>>> factory)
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

    private static FakeProvider Stalled(string name) =>
        new(name, Observable.Never<QueryResultChange<MeshNode>>);

    private static FakeProvider Healthy(string name) =>
        new(name, () => Observable.Return(Initial(Node("a/one"))).Concat(Observable.Never<QueryResultChange<MeshNode>>()));

    private static QueryResultChange<MeshNode> Initial(params MeshNode[] nodes) => new()
    {
        ChangeType = QueryChangeType.Initial,
        Items = nodes,
        Timestamp = DateTimeOffset.UtcNow,
    };

    private static MeshNode Node(string path) => new(path.Split('/').Last(),
        path.Contains('/') ? path[..path.LastIndexOf('/')] : null)
    {
        Name = path,
        NodeType = "Markdown",
        State = MeshNodeState.Active,
    };

    /// <summary>The single-provider branch of the merge: its stall fault keeps the query's shape
    /// and drops the address.</summary>
    [Fact(Timeout = 240_000)]
    public async Task ALoneStalledProvider_FaultCarriesTheShape_NotTheAddress()
    {
        var query = new MeshQuery([Stalled("lonely")], hub: null!, ShortLadder);

        var stall = await StallOf(query, UserLookup, TestContext.Current.CancellationToken);

        AssertShapeWithoutAddress(stall);
    }

    /// <summary>The multi-provider branch of the merge hands the query text to the stall probe
    /// separately, so it is held to the same rule.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AStalledProviderBesideAHealthyOne_FaultCarriesTheShape_NotTheAddress()
    {
        var query = new MeshQuery([Healthy("healthy"), Stalled("stalled")], hub: null!, ShortLadder);

        var stall = await StallOf(query, UserLookup, TestContext.Current.CancellationToken);

        stall.Providers.Should().Contain("stalled");
        AssertShapeWithoutAddress(stall);
    }

    /// <summary>THE CONTROL: a query without personal data is attributed verbatim, so only the
    /// values of personal predicates are ever replaced.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AQueryWithoutPersonalData_IsAttributedVerbatim()
    {
        const string plain = "nodeType:Markdown namespace:Doc";
        var query = new MeshQuery([Stalled("lonely")], hub: null!, ShortLadder);

        var stall = await StallOf(query, plain, TestContext.Current.CancellationToken);

        stall.Query.Should().Be(plain,
            "only the values of personal predicates are replaced — the rest of the query is the "
            + "attribution a reader needs to find the failing query");
        stall.Message.Should().Contain("for query '" + plain + "'");
    }

    private static void AssertShapeWithoutAddress(QueryProviderStalledException stall)
    {
        stall.Message.Should().NotContain(Address,
                "the fault's message flows into logs, error telemetry and filed issues, so it must "
                + "not carry a person's e-mail address")
            .And.NotContain("@example.com")
            .And.Contain(Shape, "the query's shape is kept, so the stalled query can still be identified");
        stall.Query.Should().NotContain(Address,
                "the attributed query text is the text the warning logs and the timeout terminal reports")
            .And.NotContain("@example.com")
            .And.Contain(Shape);
    }

    private static async Task<QueryProviderStalledException> StallOf(
        MeshQuery query, string text, CancellationToken cancellationToken)
    {
        var fault = await Observed(
            ((IMeshQueryCore)query).Query<MeshNode>(
                new MeshQueryRequest { Query = text, Limit = 10, UserId = "reader" }, Options),
            cancellationToken);
        fault.Should().BeOfType<QueryProviderStalledException>(
            "a provider that never answers terminates the query, and the attribution under test "
            + "rides on that fault");
        return (QueryProviderStalledException)fault!;
    }

    /// <summary>
    /// Observes a query's TERMINAL rather than its emissions, through the sanctioned bridge.
    /// Returns the fault, or null when the sequence completed without one.
    /// </summary>
    private static async Task<Exception?> Observed(
        IObservable<QueryResultChange<MeshNode>> source, CancellationToken cancellationToken)
    {
        Exception? fault = null;
        var settled = new AsyncSubject<System.Reactive.Unit>();
        using var sub = source.Subscribe(
            _ => { },
            ex =>
            {
                fault = ex;
                settled.OnNext(System.Reactive.Unit.Default);
                settled.OnCompleted();
            },
            () =>
            {
                settled.OnNext(System.Reactive.Unit.Default);
                settled.OnCompleted();
            });
        await settled.Should().Within(TestTimeouts.Convergence)
            .Emit("the merged query has to reach a terminal at all", cancellationToken);
        return fault;
    }
}
