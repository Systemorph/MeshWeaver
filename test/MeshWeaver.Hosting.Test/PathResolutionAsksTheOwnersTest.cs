using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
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
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A path resolution on a cache miss waits only for providers that can change its answer
/// (MeshWeaver#10279). A provider whose own rule excludes every prefix of the path is not asked, and a
/// row at the full path ends the wait, because nothing can be deeper. Everything else still waits: an
/// ancestor alone is no answer while a provider that may hold the path has not spoken.
/// </summary>
public class PathResolutionAsksTheOwnersTest(ITestOutputHelper output) : HubTestBase(output)
{
    private sealed class Provider(
        string name,
        Func<IReadOnlyList<string>, bool> matches,
        IObservable<QueryResultChange<MeshNode>> answer) : IMeshQueryProvider
    {
        private int asked;
        public int Asked => Volatile.Read(ref asked);
        public string Name => name;
        public bool Matches(IReadOnlyList<string> queryNamespaces) => matches(queryNamespaces);

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
            => Observable.Defer(() =>
            {
                Interlocked.Increment(ref asked);
                return (IObservable<QueryResultChange<T>>)answer;
            });

        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
            string basePath, string prefix, JsonSerializerOptions options,
            AutocompleteMode mode = AutocompleteMode.RelevanceFirst, int limit = 10,
            string? contextPath = null, string? context = null)
            => Observable.Return((IReadOnlyCollection<QueryResult>)[]);

        public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options)
            => Observable.Return<T?>(default);
    }

    private static readonly Func<IReadOnlyList<string>, bool> Everything = _ => true;
    private static readonly Func<IReadOnlyList<string>, bool> Elsewhere = names => names.Contains("globex");

    private static IObservable<QueryResultChange<MeshNode>> Rows(params string[] paths) =>
        Observable.Return(MeshQueryMergeContractTest.Initial(paths.Select(MeshQueryMergeContractTest.Node).ToArray()))
            .Concat(Observable.Never<QueryResultChange<MeshNode>>());

    private PathResolutionService Service(params IMeshQueryProvider[] providers) =>
        new(Mesh, new MeshQuery(providers, hub: null!), []);

    private static Task<AddressResolution?> Resolve(PathResolutionService service, string path) =>
        service.ResolvePath(path).Take(1).Timeout(TestTimeouts.Quick).Await(TestContext.Current.CancellationToken);

    /// <summary>The measurement: how long one slow provider of another partition holds the lookup.</summary>
    [Fact]
    public async Task ASlowProviderOfAnotherPartition_DoesNotDelayTheLookup()
    {
        var delay = TimeSpan.FromSeconds(2);
        var foreign = new Provider("foreign", Elsewhere, Rows().DelaySubscription(delay));
        var service = Service(new Provider("owner", Everything, Rows("acme")), foreign);

        var clock = Stopwatch.StartNew();
        var resolved = await Resolve(service, "acme/Settings");
        clock.Stop();
        Output.WriteLine($"resolved in {clock.ElapsedMilliseconds} ms; the other provider needs {delay.TotalMilliseconds} ms");

        Assert.Equal("acme", resolved?.Prefix);
        Assert.Equal("Settings", resolved?.Remainder);
        Assert.Equal(0, foreign.Asked);
    }

    /// <summary>Nothing is deeper than the full path, so a row there needs no second opinion.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowAtTheFullPath_EndsTheWait(bool ownerFirst)
    {
        var owner = new Provider("owner", Everything, Rows("acme", "acme/Report"));
        var slow = new Provider("slow", Everything, Observable.Never<QueryResultChange<MeshNode>>());

        var resolved = await Resolve(ownerFirst ? Service(owner, slow) : Service(slow, owner), "acme/Report");

        Assert.Equal("acme/Report", resolved?.Prefix);
        Assert.Null(resolved?.Remainder);
    }

    /// <summary>Fail closed: an ancestor is not an answer while a provider that may hold the path is silent.</summary>
    [Fact]
    public async Task AnAncestorAlone_WaitsForEveryProviderThatMayHoldThePath()
    {
        using var late = new ReplaySubject<QueryResultChange<MeshNode>>(1);
        using var answered = new ReplaySubject<AddressResolution?>(1);
        var second = new Provider("second", Everything, late);
        var service = Service(new Provider("first", Everything, Rows("acme")), second);

        using var subscription = service.ResolvePath("acme/Report").Take(1).Subscribe(answered);
        await Observable.Interval(TimeSpan.FromMilliseconds(10)).Where(_ => second.Asked == 1).Take(1)
            .Timeout(TestTimeouts.Quick).Await(TestContext.Current.CancellationToken);
        AddressResolution? early = null;
        using (answered.Subscribe(value => early = value))
            Assert.Null(early);

        late.OnNext(MeshQueryMergeContractTest.Initial(MeshQueryMergeContractTest.Node("acme/Report")));
        var resolved = await answered.Take(1).Timeout(TestTimeouts.Quick).Await(TestContext.Current.CancellationToken);
        Assert.Equal("acme/Report", resolved?.Prefix);
    }

    /// <summary>Fail closed: when no provider claims the path, its partition is unknown and all are asked.</summary>
    [Fact]
    public async Task AnUnclaimedPath_AsksEveryProvider()
    {
        var first = new Provider("first", Elsewhere, Rows());
        var second = new Provider("second", Elsewhere, Rows("acme/Report"));

        var resolved = await Resolve(Service(first, second), "acme/Report/Details");

        Assert.Equal("acme/Report", resolved?.Prefix);
        Assert.Equal((1, 1), (first.Asked, second.Asked));
    }

    /// <summary>Fail closed: storage rules exclude a static partition by name, but may hold its root.</summary>
    [Fact]
    public async Task ABarePartitionName_AsksEveryProvider()
    {
        var storage = new Provider("storage", Elsewhere, Rows("acme"));

        var resolved = await Resolve(Service(new Provider("static", Everything, Rows()), storage), "acme");

        Assert.Equal("acme", resolved?.Prefix);
        Assert.Equal(1, storage.Asked);
    }

    /// <summary>Fail closed: a rule that throws rules nothing out.</summary>
    [Fact]
    public async Task ARuleThatThrows_DoesNotExcludeItsProvider()
    {
        var broken = new Provider("broken", _ => throw new InvalidOperationException("no rule"), Rows("acme/Report"));

        var resolved = await Resolve(Service(new Provider("owner", Everything, Rows("acme")), broken), "acme/Report");

        Assert.Equal("acme/Report", resolved?.Prefix);
    }

    /// <summary>A provider may own a FOLDER of a partition, so its rule sees every prefix of the path.</summary>
    [Fact]
    public async Task TheRuleSeesEveryPrefixOfThePath()
    {
        var seen = ImmutableList<string>.Empty;
        var folder = new Provider("folder", names =>
        {
            seen = names.ToImmutableList();
            return names.Contains("acme/_Mailbox/sample");
        }, Rows("acme/_Mailbox/sample/1"));

        var resolved = await Resolve(
            Service(new Provider("owner", Everything, Rows("acme")), folder), "acme/_Mailbox/sample/1/View");

        Assert.Equal("acme/_Mailbox/sample/1", resolved?.Prefix);
        Assert.Equal(
            ["acme", "acme/_Mailbox", "acme/_Mailbox/sample", "acme/_Mailbox/sample/1", "acme/_Mailbox/sample/1/View"],
            seen.Order(StringComparer.Ordinal));
    }

    /// <summary>Any other query still asks every provider: the choice belongs to path resolution alone.</summary>
    [Fact]
    public async Task AnOrdinaryPathQuery_AsksEveryProvider()
    {
        var foreign = new Provider("foreign", Elsewhere, Rows());
        IMeshQueryCore query = new MeshQuery([new Provider("owner", Everything, Rows("acme")), foreign], hub: null!);

        await query.Query<MeshNode>(MeshQueryRequest.FromQuery("path:acme"), new JsonSerializerOptions())
            .Take(1).Timeout(TestTimeouts.Quick).Await(TestContext.Current.CancellationToken);

        Assert.Equal(1, foreign.Asked);
    }

    private sealed class SwappableNodes : IStaticNodeProvider
    {
        public string Partition { get; set; } = "acme";
        public IEnumerable<MeshNode> GetStaticNodes() => [new MeshNode("Guide", Partition) { NodeType = "Markdown" }];
    }

    /// <summary>The static provider's rule follows a live module swap, as its rows do.</summary>
    [Fact]
    public void TheStaticProvidersRule_FollowsAModuleSwap()
    {
        using var registry = new ModuleContexts();
        var nodes = new SwappableNodes();
        using var provider = new StaticNodeQueryProvider(
            [nodes], StaticNodeQueryProvider.BuildDefaultMatches([nodes], null), null, null, registry, null, null);
        Assert.True(provider.Matches(["acme"]));
        Assert.False(provider.Matches(["globex"]));

        nodes.Partition = "globex";
        registry.CommitAll(new ModuleSwapStage());

        Assert.True(provider.Matches(["globex"]));
    }
}
