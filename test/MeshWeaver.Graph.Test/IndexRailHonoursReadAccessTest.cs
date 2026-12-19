using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The side index lists only what its READER may read: a node shared on its own does not bring
/// its siblings into the reader's index. The index reads each level through the unified mesh
/// service stamped with the reader (<c>DefaultNodeNavigation.ObserveFolder</c>),
/// so the row filter of the query is the whole guarantee — this suite pins it against a real mesh
/// with access enforced (<see cref="MonolithMeshTestBase.ConfigureMeshBase"/>, never the
/// Public-admin default).
///
/// <para>Both directions: <see cref="ASharedChildDoesNotRevealItsSiblings"/> is the claim, and
/// <see cref="TheOwnerStillSeesEverySibling"/> is the control that the index is not simply empty
/// for everybody — an instrument that always answered nothing would pass the first test having
/// measured nothing.</para>
/// </summary>
public class IndexRailHonoursReadAccessTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Folder = $"{TestPartition}/Onboarding";
    private const string SharedId = "CallNotes";
    private const string SharedPath = $"{Folder}/{SharedId}";
    private static readonly string[] PrivateIds = ["Contract", "Salary"];

    /// <summary>A signed-in user holding ONE grant: Viewer on the shared child.</summary>
    private static readonly AccessContext Recipient = new()
    {
        ObjectId = "recipient",
        Name = "Recipient",
        Email = "recipient@example.com",
        Roles = [],
    };

    // ConfigureMeshBase, not base.ConfigureMesh: the latter grants Public Admin everywhere, which
    // would make every sibling readable and this suite vacuous.
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder)
            .AddMeshNodes(AssignmentNodeFactory.UserRole(
                Recipient.ObjectId, roleId: "Viewer", scope: SharedPath));

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private async Task SeedFolder()
    {
        await Create(new MeshNode("Onboarding", TestPartition) { Name = "Onboarding", NodeType = "Markdown" });
        await Create(new MeshNode(SharedId, Folder) { Name = "Call notes", NodeType = "Markdown", Order = 1 });
        var order = 2;
        foreach (var id in PrivateIds)
            await Create(new MeshNode(id, Folder) { Name = id, NodeType = "Markdown", Order = order++ });
    }

    private Task<MeshNode> Create(MeshNode node) =>
        MeshService.CreateNode(node)
            .Should().Within(TestTimeouts.Convergence).Emit("the admin owns this partition",
                cancellationToken: TestContext.Current.CancellationToken);

    private static Task<IReadOnlyList<NodeNavigationEntry>> Level(
        IObservable<IReadOnlyList<NodeNavigationEntry>> folder, Func<IReadOnlyList<NodeNavigationEntry>, bool> until) =>
        folder.Where(until).FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    [Fact]
    public async Task ASharedChildDoesNotRevealItsSiblings()
    {
        await SeedFolder();

        (await Mesh.CheckPermission(SharedPath, Recipient.ObjectId, Permission.Read)
                .Should().Within(TestTimeouts.Convergence).Emit("the permission fold answers"))
            .Should().BeTrue("the premise: the recipient was granted the shared child");
        foreach (var id in PrivateIds)
            (await Mesh.CheckPermission($"{Folder}/{id}", Recipient.ObjectId, Permission.Read)
                    .Should().Within(TestTimeouts.Convergence).Emit("the permission fold answers"))
                .Should().BeFalse($"the premise: {id} was never shared");

        var entries = await Level(
            DefaultNodeNavigation.ObserveFolder(MeshService, Folder, SharedPath, "Show all", Recipient),
            e => e.Any(x => x.Path == SharedPath));

        entries.Select(e => e.Path).Should().Equal([SharedPath],
            "the index lists what its reader may read — the shared child, never its siblings");
    }

    [Fact]
    public async Task TheOwnerStillSeesEverySibling()
    {
        await SeedFolder();
        var owner = new AccessContext { ObjectId = WellKnownUsers.System };

        var entries = await Level(
            DefaultNodeNavigation.ObserveFolder(MeshService, Folder, SharedPath, "Show all", owner),
            e => e.Count == 1 + PrivateIds.Length);

        entries.Select(e => e.Path).Should().Equal(
            [SharedPath, .. PrivateIds.Select(id => $"{Folder}/{id}")],
            "the control: a reader who may read the folder sees every child");
    }
}
