using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// The first create below a partition repairs a root row that has neither a type nor content. The repair and an
/// edit made at the same moment both save the next version, and the store took the later one (#9133). Each case
/// holds the repair's write at the store, changes the row underneath, and then lets the write go on.
/// </summary>
public class ARootRepairKeepsAnEditMadeAtTheSameMomentTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const long EmptyVersion = 7;

    private readonly string partition = "root" + Guid.NewGuid().ToString("N")[..8];

    private FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private MeshNode EmptyRoot => new(partition) { Version = EmptyVersion };

    /// <summary>The injector goes in BEFORE the base adds in-memory persistence.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage());

    /// <summary>An edit that gives the root a type leaves nothing to repair: the row stays as edited.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnEditThatCompletesTheRoot_StaysAsItIs()
    {
        var edited = EmptyRoot with
        {
            Name = "Edited", NodeType = "Space", State = MeshNodeState.Active, Description = "typed by a person", Version = EmptyVersion + 1,
        };
        var created = await CreateBelowTheEmptyRoot(TestContext.Current.CancellationToken, () => Storage.Inner
            .WriteIfVersion(edited, EmptyVersion, Mesh.JsonSerializerOptions).Should().Emit("the edit is stored", TestContext.Current.CancellationToken));

        created.Kind.Should().Be(NotificationKind.OnNext, $"the child is created: {created.Exception}");
        var root = await Root();
        root.Should().NotBeNull();
        (root!.Name, root.Description, root.Version).Should().Be(("Edited", "typed by a person", EmptyVersion + 1));
    }

    /// <summary>An edit that leaves the root without a type and content is kept, and the repair goes on top of it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnEditOfAnotherField_IsKeptByTheRepair()
    {
        var created = await CreateBelowTheEmptyRoot(TestContext.Current.CancellationToken, () => Storage.Inner
            .WriteIfVersion(EmptyRoot with { Name = "Edited", Version = EmptyVersion + 1 }, EmptyVersion, Mesh.JsonSerializerOptions)
            .Should().Emit("the edit is stored", TestContext.Current.CancellationToken));

        created.Kind.Should().Be(NotificationKind.OnNext, $"the child is created: {created.Exception}");
        var root = await Root();
        root.Should().NotBeNull();
        (root!.Name, root.NodeType, root.Version).Should().Be(("Edited", "Space", EmptyVersion + 2));
    }

    /// <summary>A root that was removed meanwhile is not brought back, and the create says so.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARootRemovedMeanwhile_IsNotBroughtBack()
    {
        var created = await CreateBelowTheEmptyRoot(TestContext.Current.CancellationToken, () => Storage.Inner.Delete(partition).Should().Emit("the root is removed", TestContext.Current.CancellationToken));

        created.Kind.Should().Be(NotificationKind.OnError, "a child cannot be created below a root that is gone");
        (await Root()).Should().BeNull("the repair must not write the removed root again");
    }

    /// <summary>Creates a child, and runs <paramref name="meanwhile"/> while the repair's write waits at the store.</summary>
    private async Task<Notification<MeshNode>> CreateBelowTheEmptyRoot(CancellationToken ct, Func<Task> meanwhile)
    {
        await Storage.Inner.Write(EmptyRoot, Mesh.JsonSerializerOptions).Should().Emit("the empty root is stored", ct);
        using var hold = Storage.HoldWrites(partition);
        var answer = new ReplaySubject<Notification<MeshNode>>();
        using var create = Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => Mesh.ServiceProvider.GetRequiredService<IMeshService>().CreateNode(
                new MeshNode("page", partition) { Name = "page", NodeType = "Markdown", State = MeshNodeState.Active }))
            .Take(1).Materialize().Subscribe(answer);
        var repair = await Storage.HeldWrites(partition).Should().Within(TestTimeouts.Convergence).Emit("the repair reached the store", ct);
        repair.Version.Should().Be(EmptyVersion + 1, "it carries the version the edit takes too");

        await meanwhile();
        hold.Release();
        return await answer.Should().Within(TestTimeouts.Convergence).Emit("the create is answered", ct);
    }

    private Task<MeshNode?> Root()
        => Storage.Inner.Read(partition, Mesh.JsonSerializerOptions).Should().Emit("the store answers", TestContext.Current.CancellationToken);
}
