using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// A partition torn down on one replica is gone on the other, without a restart (MeshWeaver#9954).
///
/// <para>The store is dropped as a whole, as <c>DROP SCHEMA … CASCADE</c> does it in production: its rows go
/// and NO change event names them. The replica that did not run the teardown held the root's live hub, its
/// cached route and its own "this partition exists" memo, and kept answering readers with the deleted
/// content — a public page included — while the teardown reported success.</para>
/// </summary>
public class ARemovedPartitionIsGoneOnEveryReplicaTest(ARemovedPartitionIsGoneOnEveryReplicaTest.Fixture fixture)
    : IClassFixture<ARemovedPartitionIsGoneOnEveryReplicaTest.Fixture>
{
    private IServiceProvider Silo(int index) =>
        ((InProcessSiloHandle)fixture.Cluster.Silos[index]).SiloHost.Services;

    private IMessageHub Mesh(int index) => Silo(index).GetRequiredService<IMessageHub>();

    private IReadOnlyList<string> LiveUnder(int silo, string partition) =>
        Mesh(silo).ServiceProvider.GetRequiredService<HostedHubsCollection>().Hubs
            .Where(h => h.RunLevel != MessageHubRunLevel.Dead)
            .Select(ActivationRecycle.PathOf)
            .Where(p => p == partition || p.StartsWith(partition + "/", StringComparison.Ordinal))
            .ToList();

    private IObservable<T> AsSystem<T>(int silo, Func<IObservable<T>> read) =>
        Silo(silo).GetRequiredService<AccessService>().RunAsSystem(read);

    /// <summary>
    /// How long a read of a REMOVED page may take. The expected answer is "nothing", which a read may also
    /// give by not answering, so each such read can cost the whole budget. Shorter than the convergence
    /// budget on purpose.
    /// </summary>
    private static readonly TimeSpan AbsentReadBudget = TimeSpan.FromSeconds(10);

    [Theory(Timeout = 240_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATeardownOnOneReplica_LeavesNothingToReadOnEither(bool callerServesTheRoot)
    {
        var ct = TestContext.Current.CancellationToken;
        var partition = "gone" + Guid.NewGuid().ToString("N")[..8];
        var child = $"{partition}/Guide";
        foreach (var node in new[]
                 {
                     new MeshNode(partition) { Name = "Deleted content", NodeType = "Markdown", State = MeshNodeState.Active },
                     MeshNode.FromPath(child) with { Name = "Deleted guide", NodeType = "Markdown", State = MeshNodeState.Active },
                 })
            await AsSystem(0, () => Silo(0).GetRequiredService<IStorageAdapter>().Write(node, Mesh(0).JsonSerializerOptions))
                .Should().Within(TestTimeouts.Convergence).Emit("the partition is stored", ct);
        foreach (var silo in new[] { 0, 1 })
            Fixture.Store(Silo(silo)).Remember(partition);

        // Both replicas read both pages, so both cache their routes; one of them hosts the root's live hub.
        foreach (var silo in new[] { 0, 1 })
            foreach (var path in new[] { partition, child })
            {
                (await AsSystem(silo, () => Mesh(silo).GetMeshNode(path, TestTimeouts.Convergence)).FirstAsync().Await(ct))
                    .Should().NotBeNull($"{path} is readable before the teardown");
                (await Resolve(silo, path, ct))?.Prefix.Should().Be(path);
            }
        // A hub saves its node once, shortly after it opened. In production a save that lands after the drop is
        // refused, because the schema is gone; this in-memory store would take it and bring the row back. So
        // both saves are awaited, and what the assertion below measures is the CLOSING hub alone.
        foreach (var path in new[] { partition, child })
            await Observable.Interval(TimeSpan.FromMilliseconds(50))
                .Select(_ => Silo(0).GetRequiredService<OrleansTestBackingStore>().TryGetNode(path, out var stored) ? stored?.Version : null)
                .Should().Within(TestTimeouts.Convergence).Match(version => version > 0, $"{path} was saved by its hub", ct);
        var owner = LiveUnder(0, partition).Contains(partition) ? 0 : 1;
        LiveUnder(owner, partition).Should().Contain(partition,
            "the precondition: the root has a live hub, or there is nothing left to serve");
        // The teardown runs on the other replica or on the one that serves the root, and never from the mesh
        // hub: the uninstall runs on its request node's own hub.
        var caller = callerServesTheRoot ? owner : 1 - owner;
        var request = await HubOfAStoredNodeOn(caller, ct);

        var outcome = await AsSystem(caller, () => request.TearDownPartition(partition, "test: the package is uninstalled"))
            .FirstAsync().Timeout(TestTimeouts.CrossSilo).Await(ct);

        // Asserted at the moment the teardown says it is done — no wait, no retry.
        outcome.Eviction.Should().NotBeNull();
        outcome.Eviction!.Unconfirmed.Should().BeEmpty("both replicas answered");
        outcome.Eviction.Confirmed.Should().HaveCount(2, "each replica confirms for itself");
        foreach (var path in new[] { partition, child })
            Silo(0).GetRequiredService<OrleansTestBackingStore>().TryGetNode(path, out _).Should().BeFalse($"no closing hub wrote {path} back");
        foreach (var silo in new[] { 0, 1 })
        {
            LiveUnder(silo, partition).Should().BeEmpty($"no hub of the partition lives on silo {silo}");
            foreach (var path in new[] { partition, child })
                (await Resolve(silo, path, ct)).Should().BeNull($"silo {silo} finds no page at {path}");
            (await AsSystem(silo, () => Mesh(silo).GetMeshNode(partition, AbsentReadBudget))
                    .Catch((Exception _) => Observable.Return<MeshNode?>(null)).FirstOrDefaultAsync().Await(ct))
                .Should().BeNull($"silo {silo} no longer serves the deleted root");
        }
    }

    /// <summary>
    /// A reader who asks the other replica for a removed page opens no hub there, so nothing WRITES into the
    /// removed partition (MeshWeaver#8722). A package root seeds its access nodes a few seconds after its hub
    /// opens. On a replica that still had the route cached, one visit opened the hub again, and that seeding
    /// ran against the dropped store.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task AVisitAfterTheTeardown_WritesNothingIntoTheRemovedPartition()
    {
        var ct = TestContext.Current.CancellationToken;
        var partition = "seed" + Guid.NewGuid().ToString("N")[..8];
        await AsSystem(0, () => Silo(0).GetRequiredService<IStorageAdapter>().Write(
                new MeshNode(partition) { Name = "Deleted package", NodeType = SeedingType, State = MeshNodeState.Active },
                Mesh(0).JsonSerializerOptions))
            .Should().Within(TestTimeouts.Convergence).Emit("the partition is stored", ct);
        foreach (var silo in new[] { 0, 1 })
        {
            Fixture.Store(Silo(silo)).Remember(partition);
            (await AsSystem(silo, () => Mesh(silo).GetMeshNode(partition, TestTimeouts.Convergence)).FirstAsync().Await(ct))
                .Should().NotBeNull("the root is readable before the teardown");
            (await Resolve(silo, partition, ct))?.Prefix.Should().Be(partition);
        }
        await Seedings(partition).Should().Within(TestTimeouts.Convergence)
            .Match(count => count > 0, "the precondition: opening the root seeds it", ct);

        // The root's hub closes, as an idle one does. What stays is the cached route: the state in which a
        // visit opens the hub AGAIN, and the opening is what seeds.
        var owner = LiveUnder(0, partition).Contains(partition) ? 0 : 1;
        LiveUnder(owner, partition).Should().Contain(partition, "the precondition: the root has a live hub to close");
        var root = Mesh(owner).ServiceProvider.GetRequiredService<HostedHubsCollection>().Hubs
            .Single(h => ActivationRecycle.PathOf(h) == partition && h.RunLevel != MessageHubRunLevel.Dead);
        using (Silo(owner).GetRequiredService<AccessService>().ImpersonateAsSystem())
            root.Post(new DisposeRequest { Reason = "test: the idle root closes" }, o => o.WithTarget(root.Address));
        await root.DisposalCompleted.Take(1).DefaultIfEmpty().Timeout(TestTimeouts.CrossSilo).Await(ct);

        var caller = 1 - owner;
        await AsSystem(caller, () => Mesh(caller).TearDownPartition(partition, "test: the package is uninstalled"))
            .FirstAsync().Timeout(TestTimeouts.CrossSilo).Await(ct);
        var before = Seeded.GetValueOrDefault(partition);
        foreach (var silo in new[] { owner, caller })
            await AsSystem(silo, () => Mesh(silo).GetMeshNode(partition, AbsentReadBudget))
                .Catch((Exception _) => Observable.Return<MeshNode?>(null)).FirstOrDefaultAsync().Await(ct);
        await Observable.Timer(SeedingDelay * 3).Await(ct);

        Seeded.GetValueOrDefault(partition).Should().Be(before, "no visit opened the removed root again, so nothing seeded it");
    }

    /// <summary>
    /// A hub whose opening was already under way when the partition was evicted appears after the replica has
    /// confirmed. It is closed, not left to serve the deleted page. Once the node is stored again it stays.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task AHubThatOpensAfterTheEviction_IsClosed_UnlessTheNodeIsStoredAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var partition = "late" + Guid.NewGuid().ToString("N")[..8];
        var outcome = await AsSystem(0, () => Mesh(0).TearDownPartition(partition, "test: the package is uninstalled"))
            .FirstAsync().Timeout(TestTimeouts.CrossSilo).Await(ct);
        Assert.NotNull(outcome.Eviction);
        outcome.Eviction.Unconfirmed.Should().BeEmpty();

        foreach (var silo in new[] { 0, 1 })
        {
            var late = Mesh(silo).GetHostedHub(new Address(partition), c => c);
            Assert.NotNull(late);
            await late.DisposalCompleted.Take(1).DefaultIfEmpty().Timeout(TestTimeouts.CrossSilo).Await(ct);
            LiveUnder(silo, partition).Should().BeEmpty($"the late hub on silo {silo} was closed");
        }

        await AsSystem(0, () => Silo(0).GetRequiredService<IStorageAdapter>().Write(
                new MeshNode(partition) { Name = "Created again", NodeType = "Markdown", State = MeshNodeState.Active },
                Mesh(0).JsonSerializerOptions))
            .Should().Within(TestTimeouts.Convergence).Emit("the partition is stored again", ct);
        var again = Mesh(1).GetHostedHub(new Address(partition), c => c);
        Assert.NotNull(again);
        // Not a wait for the row (both silos read one store): time for the watcher to close the hub wrongly.
        await Observable.Timer(TimeSpan.FromSeconds(1)).Await(ct);
        again.RunLevel.Should().Be(MessageHubRunLevel.Started, "a partition created again opens its hubs normally");
    }

    private const string SeedingType = "SeedingPackage";
    private static readonly TimeSpan SeedingDelay = TimeSpan.FromSeconds(1);

    /// <summary>How often a root's hub seeded its partition, over both silos. Keyed by a per-test partition.</summary>
    private static readonly ConcurrentDictionary<string, int> Seeded = new(StringComparer.Ordinal);

    private static IObservable<int> Seedings(string partition) =>
        Observable.Interval(TimeSpan.FromMilliseconds(100)).Select(_ => Seeded.GetValueOrDefault(partition));

    /// <summary>The package root's shape: a while after its hub opened, it creates an access node in its partition.</summary>
    private static MessageHubConfiguration SeedOnOpen(MessageHubConfiguration config) =>
        config.AddMeshDataSource().WithResidentInitialization(hub => hub.RegisterForDisposal(
            Observable.Timer(SeedingDelay)
                .Do(_ => Seeded.AddOrUpdate(ActivationRecycle.PathOf(hub), 1, (_, count) => count + 1))
                .SelectMany(_ => hub.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
                    hub.ServiceProvider.GetRequiredService<IMeshService>().CreateNode(
                        new MeshNode("_Policy", ActivationRecycle.PathOf(hub)) { Name = "Policy", NodeType = "Markdown" })))
                .Subscribe(_ => { }, _ => { })));

    /// <summary>A running replica that never answers is NAMED, instead of the teardown reading as complete.</summary>
    [Fact]
    public void AnOutcomeNamesTheReplicaThatDidNotConfirm()
    {
        var outcome = new PartitionEvictionOutcome("Gone", 2, ["replica-a"], ["replica-b (no answer)"]);

        outcome.Describe().Should().Be("closed 2 hub(s) under 'Gone' on 2 process(es); NOT confirmed by replica-b (no answer)");
    }

    /// <summary>The live hub of some stored node that sits on <paramref name="silo"/>, as an uninstall request's hub does.</summary>
    private async Task<IMessageHub> HubOfAStoredNodeOn(int silo, CancellationToken ct)
    {
        // The cluster chooses the silo of each hub, so nodes are added until one lands where it is wanted.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var path = "request" + Guid.NewGuid().ToString("N")[..8];
            await AsSystem(silo, () => Silo(silo).GetRequiredService<IStorageAdapter>().Write(
                    new MeshNode(path) { Name = "Request", NodeType = "Markdown", State = MeshNodeState.Active },
                    Mesh(silo).JsonSerializerOptions))
                .Should().Within(TestTimeouts.Convergence).Emit("the request is stored", ct);
            await AsSystem(silo, () => Mesh(silo).GetMeshNode(path, TestTimeouts.Convergence)).FirstAsync().Await(ct);
            if (Mesh(silo).ServiceProvider.GetRequiredService<HostedHubsCollection>().Hubs
                    .FirstOrDefault(h => ActivationRecycle.PathOf(h) == path) is { } hub)
                return hub;
        }
        throw new InvalidOperationException($"no stored node's hub was placed on silo {silo}");
    }

    private async Task<AddressResolution?> Resolve(int silo, string path, CancellationToken ct) =>
        await AsSystem(silo, () => Silo(silo).GetRequiredService<IPathResolver>().ResolvePath(path))
            .FirstOrDefaultAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>Two silos over one store that hear each other's row commits, as PostgreSQL makes them heard.</summary>
    public class Fixture : TwoSiloCacheUpdateFixture
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(DroppableStoreConfigurator);

        /// <inheritdoc />
        protected override bool ShareStorageChanges => true;

        internal static DroppableStore Store(IServiceProvider silo) =>
            silo.GetServices<IPartitionStorageProvider>().OfType<DroppableStore>().Single();
    }

    /// <summary>Adds the droppable store to both silos.</summary>
    public class DroppableStoreConfigurator : TwoSiloConfigurator
    {
        /// <inheritdoc />
        protected override MeshBuilder ConfigureAdditional(MeshBuilder builder) =>
            builder.AddMeshNodes(new MeshNode(SeedingType)
            {
                Name = "Seeding package",
                NodeType = "NodeType",
                Content = new NodeTypeDefinition { Description = "A root that writes into its partition after it opens (test)." },
                HubConfiguration = SeedOnOpen,
            }).ConfigureServices(services => services.AddSingleton<IPartitionStorageProvider>(sp =>
                new DroppableStore(sp.GetRequiredService<OrleansTestBackingStore>(), sp.GetRequiredService<InMemoryStorageAdapter>())));
    }

    /// <summary>
    /// The PostgreSQL provider's shape: a per-process memo of the partitions it knows, which only the process
    /// that drops the store clears by itself, and a drop that removes every row WITHOUT announcing one.
    /// </summary>
    internal sealed class DroppableStore(OrleansTestBackingStore rows, IStorageAdapter adapter) : IPartitionStorageProvider
    {
        private readonly ConcurrentDictionary<string, byte> known = new(StringComparer.OrdinalIgnoreCase);

        public string Name => "test-droppable-store";
        public bool IsReadOnly => false;
        public int Priority => -1;
        public IStorageAdapter Adapter => adapter;

        public void Remember(string partition) => known[partition] = 1;

        public void ForgetPartition(string partition) => known.TryRemove(partition, out _);

        public IObservable<bool?> PartitionExists(string partition) =>
            Observable.Defer(() => Observable.Return<bool?>(known.ContainsKey(partition)));

        public IObservable<Unit> DeletePartition(string partition) => Observable.Defer(() =>
        {
            rows.DropPartitionSilently(partition);
            known.TryRemove(partition, out _);
            return Observable.Return(Unit.Default);
        });
    }
}
