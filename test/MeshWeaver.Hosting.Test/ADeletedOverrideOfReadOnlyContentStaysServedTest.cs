using System;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A delete that removes only a writable OVERRIDE leaves no tombstone on a path a read-only
/// provider still serves</b> (#9095) — the delete's half of what #7930 fixed for the move's delete leg.
///
/// <para><c>PersistenceService.FindDeleteBlockingProvider</c> deliberately allows deleting a path that a
/// writable provider holds AND a read-only provider serves (a db-synced override of a shipped node): the
/// delete removes the override, and the shipped original goes on being served at the same path. The
/// delete pass tombstones every planned path BEFORE its fan-out, on purpose (an activation save would
/// otherwise resurrect the row), and nothing withdrew that mark — so for the tombstone's 30 s lifetime
/// the served original read as <c>DeleteInProgress</c> and saves to it were dropped.</para>
///
/// <para><b>Control:</b> a path only the writable store held is gone for good and keeps its tombstone.</para>
/// </summary>
public class ADeletedOverrideOfReadOnlyContentStaysServedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>Below the registry's 30 s tombstone lifetime, so a stale mark cannot expire into a pass.</summary>
    private static readonly TimeSpan ReadBound = TimeSpan.FromSeconds(10);

    private readonly InMemoryStorageAdapter shipped = new();

    private RecentlyDeletedRegistry Registry => Mesh.ServiceProvider.GetRequiredService<RecentlyDeletedRegistry>();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    /// <summary>The partition-routing store, so a read-only provider serves beside the writable one.</summary>
    private sealed class PartitionedBootstrap : IMeshBootstrap
    {
        public string Name => "monolith-partitioned";

        public MeshBuilder Bootstrap(MeshBuilder builder)
            => builder.UseMonolithMesh().AddPartitionedInMemoryPersistence();
    }

    /// <inheritdoc />
    protected override IMeshBootstrap Bootstrap => new PartitionedBootstrap();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(services => services.AddSingleton<IPartitionStorageProvider>(
                new ShippedProvider(shipped)));

    [Fact(Timeout = 60_000)]
    public async Task DeletingTheOverride_LeavesTheShippedOriginalServedAndUntombstoned()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestPartition}/shipped-{Guid.NewGuid():N}"[..40];
        await ((IStorageAdapter)shipped).Write(Node(path, "shipped"), Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the shipped original is seeded", ct);
        // The override lands in the writable store directly, as a db-synced copy of shipped content does;
        // a mesh create refuses it, since the path already exists (it is served).
        await ((IStorageAdapter)Mesh.ServiceProvider.GetRequiredService<InMemoryStorageAdapter>())
            .Write(Node(path, "override"), Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the writable override is stored", ct);

        var response = await Delete(path, ct);
        response.Success.Should().BeTrue(response.Error ?? "deleting a writable override is allowed");

        Registry.IsRecentlyDeleted(path).Should().BeFalse(
            "the shipped original is still served at the path, so no tombstone may hide it");
        Mesh.ServiceProvider.GetRequiredService<IAddressTombstones>().IsDeleted(path).Should().BeFalse(
            "the address is not gone for good, so routing must not answer NotFound for it");
        var read = await ReadUntilPresent(path, ct);
        read.Node!.Name.Should().Be("shipped", "the read-only original is what the path serves now");
    }

    /// <summary>The control: a path only the writable store held is gone, and keeps its tombstone.</summary>
    [Fact(Timeout = 60_000)]
    public async Task DeletingAWritableOnlyNode_KeepsItsTombstone()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestPartition}/plain-{Guid.NewGuid():N}"[..38];
        await Access.RunAsSystem(() => NodeFactory.CreateNode(Node(path, "plain")))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is created", ct);

        var response = await Delete(path, ct);
        response.Success.Should().BeTrue(response.Error ?? "the delete succeeds");
        Registry.IsRecentlyDeleted(path).Should().BeTrue("a removed node keeps its tombstone");
    }

    private static MeshNode Node(string path, string name)
        => MeshNode.FromPath(path) with { NodeType = "Markdown", Name = name, State = MeshNodeState.Active };

    private Task<DeleteNodeResponse> Delete(string path, CancellationToken ct)
        => ObserveNodeOperation(new DeleteNodeRequest(path))
            .Select(d => d.Message)
            .Do(r => Output.WriteLine($"DELETE {path}: success={r.Success} error={r.Error}"))
            .Should().Within(TestTimeouts.Convergence).Emit("the delete reaches a verdict", ct);

    private Task<NodeReadOutcome> ReadUntilPresent(string path, CancellationToken ct)
    {
        var reader = Mesh.GetHostedHub(new Address("override-reader", "shared"), c => c);
        return Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => Access.RunAsSystem(() =>
                reader.GetMeshNodeOutcome(path, TimeSpan.FromSeconds(5), ReadTimeoutBehavior.EmitNull)))
            .Concat()
            .Do(o => Output.WriteLine($"READ {path}: {o.Status} name={o.Node?.Name} marked={Registry.IsRecentlyDeleted(path)}"))
            .Where(o => o.Status == NodeReadStatus.Present)
            .FirstAsync()
            .Should().Within(ReadBound).Emit($"'{path}' reads present", ct);
    }

    private sealed class ShippedProvider(IStorageAdapter adapter) : IPartitionStorageProvider
    {
        public string Name => "shipped";
        public bool IsReadOnly => true;
        public IStorageAdapter Adapter => adapter;
    }
}
