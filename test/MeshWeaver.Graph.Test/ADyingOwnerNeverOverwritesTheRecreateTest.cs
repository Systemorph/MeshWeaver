using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A DELETED OWNER'S DISPOSE FLUSH NEVER OVERWRITES THE NODE CREATED IN ITS PLACE.</b>
///
/// <para><b>The failure.</b> A node is deleted, and the delete tears its owner down. While that owner
/// is still tearing down, the same path is created again — the Feedback hand-over does exactly this:
/// it deletes a second copy and writes a redirect at the same address. The recreate's
/// <c>Created</c> notification reached the dying owner's own-node change handler, which reset its
/// "my node was deleted" flag and then tried to adopt the recreate — an adoption a tearing-down hub
/// refuses (<c>HubDisposingException … is shutting down</c>). The flag stayed reset over an in-RAM
/// node that was still the PRE-delete one, so the owner's dispose-time flush found an "unsaved" own
/// state, no delete flag, and a tombstone the recreate had superseded — and wrote the deleted node
/// back over the recreate. Measured on MeshWeaver.Plugins'
/// <c>FeedbackOccupiedInboxTest.ARevisionWrittenWhileTheSettleIsPending_IsNeverDeleted_ItIsFoldedIn</c>:
/// the redirect was created and logged, and the store then held the deleted submission again.</para>
///
/// <para><b>The deterministic shape.</b> The owner hosts one child whose Quiescing drain holds an
/// un-answered callback (the device of <see cref="AWriteDuringItsOwnersRecycleLandsTest"/>), so once
/// the delete disposes the owner it stays in teardown — refusing, but still subscribed to the store's
/// change notifications — for the child's whole quiesce budget. The recreate lands inside that window
/// by construction; the owner's dispose flush runs after it.</para>
/// </summary>
public class ADyingOwnerNeverOverwritesTheRecreateTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>Accepted and never answered — parks one pending response callback on its sender.</summary>
    private record HoldRequest : IRequest<HoldResponse>;

    private record HoldResponse;

    // Releases INTO the owner turn the test deliberately parks: a volatile int polled under a bounded
    // SpinWait.SpinUntil, never a gate primitive, and written in a finally so a failing assertion
    // cannot strand the owner.
    private int ownerParked;
    private int releaseOwner;

    [Fact(Timeout = 180_000)]
    public async Task ARecreateSeenWhileTheDeletedOwnerTearsDown_IsNotOverwrittenByItsDisposeFlush()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "dying-owner-" + Guid.NewGuid().ToString("N")[..8];
        var path = $"{TestPartition}/{id}";
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition) { Name = "original", NodeType = "Markdown" })
            .Should().Within(TestTimeouts.Convergence).Emit("the node exists first", cancellationToken: ct);

        // A revision from another hub: the owner holds it in RAM as its own, patch-driven state.
        var workspace = Mesh.GetWorkspace();
        await workspace.GetMeshNodeStream(path).Where(n => n is not null)
            .Should().Within(TestTimeouts.Convergence).Emit("the node is readable", cancellationToken: ct);
        await workspace.GetMeshNodeStream(path).Update(n => n with { Name = "revised" }).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the revision is committed by the owner", cancellationToken: ct);
        await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .SelectMany(_ => storage.Read(path, Mesh.JsonSerializerOptions).Take(1))
            .Where(n => n?.Name == "revised")
            .Should().Within(TestTimeouts.Convergence).Emit("the revision is durable", cancellationToken: ct);

        var owner = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never);
        owner.Should().NotBeNull("reading the node activated its owner");

        // Hold the owner in teardown: a child whose Quiescing drain owes a reply a healthy hub never sends.
        var holdEntered = new AsyncSubject<Unit>();
        var holder = Mesh.GetHostedHub(
            new Address("dying-owner-hold", Guid.NewGuid().ToString("N")[..8]),
            c => c.WithTypes(typeof(HoldRequest), typeof(HoldResponse))
                .WithHandler<HoldRequest>((_, d) =>
                {
                    holdEntered.OnNext(Unit.Default);
                    holdEntered.OnCompleted();
                    return d.Processed();
                }));
        var child = owner!.GetHostedHub(
            new Address($"{path}/_hold"),
            c => c.WithTypes(typeof(HoldRequest), typeof(HoldResponse)));
        using var held = child
            .Observe<HoldResponse>(new HoldRequest(), o => o.WithTarget(holder.Address))
            .Subscribe(
                d => Output.WriteLine($"hold answered unexpectedly: {d.Message}"),
                ex => Output.WriteLine($"hold released: {ex.GetType().Name}"));
        await holdEntered.Should().Within(TestTimeouts.Convergence).Emit(
            "the child holds an un-answered callback before the delete", cancellationToken: ct);

        // Every store write of the path from here on; the delete itself is not one.
        var writes = new ReplaySubject<MeshNode>();
        using var changes = storage.Changes
            .Where(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)
                        && c.Kind is DataChangeKind.Created or DataChangeKind.Updated)
            .Select(c => c.Entity.As<MeshNode>(Mesh.JsonSerializerOptions))
            .Where(n => n is not null)
            .Subscribe(n => writes.OnNext(n!));

        (await NodeFactory.DeleteNode(path).Should().Within(TestTimeouts.Convergence)
                .Emit("the delete answers", cancellationToken: ct))
            .Should().BeTrue("the delete removes the node and tears its owner down");
        (owner.RunLevel > MessageHubRunLevel.Started).Should().BeTrue("the premise: the delete is tearing the owner down");

        await NodeFactory.CreateNode(new MeshNode(id, TestPartition) { Name = "recreated", NodeType = "Markdown" })
            .Should().Within(TestTimeouts.Convergence).Emit("the path is created again", cancellationToken: ct);
        (owner.RunLevel < MessageHubRunLevel.Dead).Should().BeTrue(
            "the premise: the recreate landed while the deleted owner was still tearing down");

        await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Where(_ => owner.RunLevel == MessageHubRunLevel.Dead)
            .Should().Within(TestTimeouts.Convergence).Emit("the deleted owner finishes its teardown", cancellationToken: ct);

        await writes.Where(n => n.Name != "recreated")
            .Should().NotEmit(5.Seconds(),
                "the deleted owner's in-RAM node predates the delete; its dispose flush must never write it "
                + "back over the node created in its place");
        var stored = await storage.Read(path, Mesh.JsonSerializerOptions).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);
        stored.Should().NotBeNull();
        stored!.Name.Should().Be("recreated", "the store holds the recreate, not the resurrected original");
    }

    /// <summary>
    /// 🚨 <b>AN ADOPTION QUEUED BEFORE THE DELETE NEVER CLEARS THE DELETION.</b> The own-node change
    /// handler adopts a durable state on the owner's turn, i.e. LATER than the notification that asked
    /// for it, while a <c>Deleted</c> notification marks the node deleted at once, on the feed. An
    /// update notification whose adoption is still queued when the delete arrives must therefore not
    /// clear the mark when it finally lands: the node it adopts is the one that was deleted. Cleared,
    /// the owner reports its deleted node as live, and a recreate that supersedes the tombstone leaves
    /// the dispose flush nothing to stop it writing the deleted state back. Deterministic: the owner's
    /// turn is parked while the update and the delete are both published, so the adoption runs after
    /// the delete by construction.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task AnAdoptionQueuedBeforeTheDelete_NeverClearsTheDeletionMark()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "queued-adoption-" + Guid.NewGuid().ToString("N")[..8];
        var path = $"{TestPartition}/{id}";
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition) { Name = "original", NodeType = "Markdown" })
            .Should().Within(TestTimeouts.Convergence).Emit("the node exists first", cancellationToken: ct);
        await Mesh.GetWorkspace().GetMeshNodeStream(path).Where(n => n is not null)
            .Should().Within(TestTimeouts.Convergence).Emit("the node is readable", cancellationToken: ct);

        var owner = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never);
        owner.Should().NotBeNull("reading the node activated its owner");
        var cache = owner!.ServiceProvider.GetRequiredService<MeshDataSourceExtensions.OwnNodeCache>();
        var ownStream = owner.GetWorkspace().GetMeshNodeStream();
        var held = await ownStream.Where(n => n is not null)
            .Should().Within(TestTimeouts.Convergence).Emit("the owner holds its node", cancellationToken: ct);

        owner.InvokeAsync(() =>
        {
            Volatile.Write(ref ownerParked, 1);
            SpinWait.SpinUntil(() => Volatile.Read(ref releaseOwner) == 1, TestTimeouts.Convergence);
        });
        try
        {
            await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L)
                .Where(_ => Volatile.Read(ref ownerParked) == 1)
                .Should().Within(TestTimeouts.Convergence).Emit("the owner's turn is parked", cancellationToken: ct);

            // An out-of-band update, then the delete — both published while the owner cannot run a turn.
            await storage.Write(held! with { Name = "external", Version = held.Version + 1 }, Mesh.JsonSerializerOptions)
                .Should().Within(TestTimeouts.Convergence).Emit("the out-of-band update commits", cancellationToken: ct);
            await storage.Delete(path)
                .Should().Within(TestTimeouts.Convergence).Emit("the row is deleted", cancellationToken: ct);
            cache.IsDeleted.Should().BeTrue("the premise: the Deleted notification marked the node deleted");
        }
        finally
        {
            Volatile.Write(ref releaseOwner, 1);
        }

        await ownStream.Where(n => n?.Version == held.Version + 1)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the premise: the update's adoption lands AFTER the delete", cancellationToken: ct);
        cache.IsDeleted.Should().BeTrue(
            "the adoption was asked for before the delete; the node it adopted is the deleted one, so "
            + "landing it must never clear the deletion mark");
    }

    /// <summary>
    /// 🚨 <b>A save already in the owner's inbox when the node is deleted never lands on the recreate.</b>
    /// The persistence sampler posts the owner's state to the owner itself. When the delete and a recreate
    /// both commit before that post is handled, the delete has dropped the "already durable" mark and the
    /// recreate has superseded the tombstone, so neither stopped the save: it wrote the deleted node back,
    /// at its higher version. Seen as
    /// <c>ADownloadHeldAcrossUninstallAndReinstall_DoesNotLandOnTheNewInstall</c>: the re-installed record
    /// became the uninstalled one again, and a download planned against the old install landed on it.
    /// Deterministic: the owner's turn is parked while the save, the delete and the recreate are issued.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ASaveQueuedBeforeTheDelete_NeverOverwritesTheRecreate()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var (owner, held) = await OwnedNode("queued-save", ct);

        owner.InvokeAsync(() =>
        {
            Volatile.Write(ref ownerParked, 1);
            SpinWait.SpinUntil(() => Volatile.Read(ref releaseOwner) == 1, TestTimeouts.Convergence);
        });
        try
        {
            await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L)
                .Where(_ => Volatile.Read(ref ownerParked) == 1)
                .Should().Within(TestTimeouts.Convergence).Emit("the owner's turn is parked", cancellationToken: ct);
            owner.Post(new SaveMeshNodeRequest(held)).Should().NotBeNull("the sampler's own post, queued behind the parked turn");
            await Recreate(storage, held, ct);
        }
        finally
        {
            Volatile.Write(ref releaseOwner, 1);
        }

        await StaysRecreated(storage, owner, held, ct);
    }

    /// <summary>
    /// The same save handled only after the owner ADOPTED the recreate: the deletion flag is cleared by then,
    /// and the state is still the deleted node's. Control: the owner's own later change of the recreate is saved.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ASaveOfTheDeletedNode_HandledAfterTheRecreateIsAdopted_IsDropped()
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var (owner, held) = await OwnedNode("late-save", ct);
        await Recreate(storage, held, ct);
        await owner.GetWorkspace().GetMeshNodeStream().Where(n => n?.Name == "recreated")
            .Should().Within(TestTimeouts.Convergence).Emit("the owner adopts the recreate", cancellationToken: ct);
        var cache = owner.ServiceProvider.GetRequiredService<MeshDataSourceExtensions.OwnNodeCache>();
        await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L).Where(_ => !cache.IsDeleted)
            .Should().Within(TestTimeouts.Convergence).Emit("the premise: the deletion flag is cleared", cancellationToken: ct);

        owner.Post(new SaveMeshNodeRequest(held));
        await StaysRecreated(storage, owner, held, ct);

        await owner.GetWorkspace().GetMeshNodeStream().Update(n => n with { Name = "edited" }).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("the recreate is edited by its owner", cancellationToken: ct);
        await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .SelectMany(_ => storage.Read(held.Path, Mesh.JsonSerializerOptions).Take(1))
            .Where(n => n?.Name == "edited")
            .Should().Within(TestTimeouts.Convergence).Emit("control: a save of the live node still lands", cancellationToken: ct);
    }

    /// <summary>
    /// 🚨 A row written before stores kept a creation date has none, and never gets one. When such a node is
    /// deleted, the dated node created in its place is adopted, whatever its version: at the version the
    /// owner held it was skipped as the owner's own echo, and below it the adoption was refused while the
    /// deletion flag was cleared over the deleted node.
    /// </summary>
    [Theory(Timeout = 180_000)]
    [InlineData(1)]
    [InlineData(5)]
    public async Task ARecreateOfAnUndatedNode_IsAdopted_AndTheDeletedNodeStaysGone(long heldVersion)
    {
        var ct = TestContext.Current.CancellationToken;
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var id = $"undated-{Guid.NewGuid().ToString("N")[..8]}";
        await storage.Write(new MeshNode(id, TestPartition)
                { Name = "original", NodeType = "Markdown", Version = heldVersion, State = MeshNodeState.Active,
                    LastModified = MeshNode.StorageStableNow().AddMinutes(-1) },
                Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("an old row without a date", cancellationToken: ct);
        await Mesh.GetWorkspace().GetMeshNodeStream($"{TestPartition}/{id}").Where(n => n is not null)
            .Should().Within(TestTimeouts.Convergence).Emit("the node is readable", cancellationToken: ct);
        var owner = Mesh.GetHostedHub(new Address($"{TestPartition}/{id}"), HostedHubCreation.Never);
        Assert.NotNull(owner);
        var ownStream = owner.GetWorkspace().GetMeshNodeStream();
        var held = await ownStream.OfType<MeshNode>()
            .Should().Within(TestTimeouts.Convergence).Emit("the owner holds the node", cancellationToken: ct);
        held.CreatedDate.Should().Be(default(DateTimeOffset), "the premise: the node has no creation date");
        held.Version.Should().Be(heldVersion, "the premise: the owner holds the stored version");

        // Control: while the node is not deleted, a dated row at or below the held version is its own echo.
        var echo = held with { Name = "echo", CreatedDate = MeshNode.StorageStableNow() };
        MeshDataSourceExtensions.IsSelfWriteEcho(echo, held, heldNodeDeleted: false).Should().BeTrue();
        (await ownStream.AdoptPersisted(echo)
                .Should().Within(TestTimeouts.Convergence).Emit("the adoption answers", cancellationToken: ct))
            .Name.Should().Be("original", "a missing date alone does not make the held node another one");

        await storage.Delete(held.Path)
            .Should().Within(TestTimeouts.Convergence).Emit("the row is deleted", cancellationToken: ct);
        await storage.Write(held with { Name = "recreated", Version = 1, CreatedDate = MeshNode.StorageStableNow() },
                Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the path is created again", cancellationToken: ct);

        await ownStream.Where(n => n?.Name == "recreated")
            .Should().Within(TestTimeouts.Convergence).Emit("the owner adopts the recreate", cancellationToken: ct);
        var cache = owner.ServiceProvider.GetRequiredService<MeshDataSourceExtensions.OwnNodeCache>();
        await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0L).Where(_ => !cache.IsDeleted)
            .Should().Within(TestTimeouts.Convergence).Emit("the deletion flag is cleared", cancellationToken: ct);

        owner.Post(new SaveMeshNodeRequest(held with { Version = 5 }));
        await StaysRecreated(storage, owner, held, ct);

        // Control: only a state known to be older is dropped; one that carries neither date is unknown.
        cache.IsOfDeletedNode(held).Should().BeTrue();
        cache.IsOfDeletedNode(held with { LastModified = default }).Should().BeFalse();
        cache.IsOfDeletedNode(held with { LastModified = DateTimeOffset.UtcNow }).Should().BeFalse();
    }

    private async Task<(IMessageHub Owner, MeshNode Held)> OwnedNode(string prefix, CancellationToken ct)
    {
        var id = $"{prefix}-{Guid.NewGuid().ToString("N")[..8]}";
        var path = $"{TestPartition}/{id}";
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition) { Name = "original", NodeType = "Markdown" })
            .Should().Within(TestTimeouts.Convergence).Emit("the node exists first", cancellationToken: ct);
        await Mesh.GetWorkspace().GetMeshNodeStream(path).Update(n => n with { Name = "revised" }).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("a revision puts the node above version 1", cancellationToken: ct);
        var owner = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never);
        owner.Should().NotBeNull("writing the node activated its owner");
        var held = await owner!.GetWorkspace().GetMeshNodeStream().Where(n => n?.Name == "revised")
            .Should().Within(TestTimeouts.Convergence).Emit("the owner holds the revision", cancellationToken: ct);
        held.Version.Should().BeGreaterThan(1, "the premise: the version guard alone would let this save over a recreate");
        return (owner!, held);
    }

    private async Task Recreate(IStorageAdapter storage, MeshNode held, CancellationToken ct)
    {
        await storage.Delete(held.Path)
            .Should().Within(TestTimeouts.Convergence).Emit("the row is deleted", cancellationToken: ct);
        await storage.Write(held with { Name = "recreated", Version = 1, CreatedDate = held.CreatedDate.AddSeconds(1) },
                Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the path is created again", cancellationToken: ct);
    }

    private async Task StaysRecreated(IStorageAdapter storage, IMessageHub owner, MeshNode held, CancellationToken ct)
    {
        // A turn queued behind the save: once it ran, the save was handled; its write is then in the queue.
        var handled = new AsyncSubject<Unit>();
        owner.InvokeAsync(() =>
        {
            handled.OnNext(Unit.Default);
            handled.OnCompleted();
        });
        await handled.Should().Within(TestTimeouts.Convergence).Emit("the save was handled", cancellationToken: ct);
        await Observable.Interval(TimeSpan.FromMilliseconds(50))
            .SelectMany(_ => storage.Read(held.Path, Mesh.JsonSerializerOptions).Take(1))
            .Where(n => n?.Name != "recreated")
            .Should().NotEmit(3.Seconds(), "the deleted node must never be written back over the recreate");
    }
}
