using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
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

    [Fact(Timeout = 240_000)]
    public async Task ATeardownOnOneReplica_LeavesNothingToReadOnTheOther()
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
        var owner = LiveUnder(0, partition).Contains(partition) ? 0 : 1;
        LiveUnder(owner, partition).Should().Contain(partition,
            "the precondition: the root has a live hub, or there is nothing left to serve");
        // The teardown runs on the OTHER replica — the shape that kept serving.
        var caller = 1 - owner;

        var outcome = await AsSystem(caller, () => Mesh(caller).TearDownPartition(partition, "test: the package is uninstalled"))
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
            (await AsSystem(silo, () => Mesh(silo).GetMeshNode(partition, TimeSpan.FromSeconds(10)))
                    .Catch((Exception _) => Observable.Return<MeshNode?>(null)).FirstOrDefaultAsync().Await(ct))
                .Should().BeNull($"silo {silo} no longer serves the deleted root");
        }
    }

    /// <summary>A running replica that never answers is NAMED, instead of the teardown reading as complete.</summary>
    [Fact]
    public void AnOutcomeNamesTheReplicaThatDidNotConfirm()
    {
        var outcome = new PartitionEvictionOutcome("Gone", 2, ["replica-a"], ["replica-b (no answer)"]);

        outcome.Describe().Should().Be("closed 2 hub(s) under 'Gone' on 2 process(es); NOT confirmed by replica-b (no answer)");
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
            builder.ConfigureServices(services => services.AddSingleton<IPartitionStorageProvider>(sp =>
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
