using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A single-property projection (<c>IMeshService.Select</c>) answers only what its caller may READ.
/// The projection fans out to every query provider and takes the first non-null answer, so ONE
/// provider that projects from storage without the row filter answers for all of them — the
/// pedestrian provider is registered on every mesh, including the ones that defer their listings to
/// a native SQL provider.
///
/// <para>Both directions: <see cref="AnUnsharedNodeProjectsNothing"/> is the claim,
/// <see cref="ASharedNodeStillProjects"/> is the control that the projection is not simply empty for
/// everybody (an instrument that always answered null would pass the claim having measured nothing),
/// and <see cref="SystemStillProjects"/> pins that the infrastructure identity is not narrowed.</para>
/// </summary>
public class SelectHonoursReadAccessTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Folder = $"{TestPartition}/Private";
    private const string SharedPath = $"{Folder}/Shared";
    private const string UnsharedPath = $"{Folder}/Unshared";
    private const string DeclaredPath = $"{Folder}/Declared";

    /// <summary>A signed-in user holding ONE grant: Viewer on the shared node.</summary>
    private static readonly AccessContext Recipient = new()
    {
        ObjectId = "recipient",
        Name = "Recipient",
        Email = "recipient@example.com",
        Roles = [],
    };

    // ConfigureMeshBase, not base.ConfigureMesh: the latter grants Public Admin everywhere, which
    // would make every node readable and this suite vacuous.
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder)
            .AddMeshNodes(AssignmentNodeFactory.UserRole(
                Recipient.ObjectId, roleId: "Viewer", scope: SharedPath))
            // A DECLARED content node (served by the static provider, not storage): declaring it is
            // not publishing it.
            .AddMeshNodes(new MeshNode("Declared", Folder) { Name = "Declared name", NodeType = "Markdown" });

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private async Task Seed()
    {
        await Create(new MeshNode("Private", TestPartition) { Name = "Private", NodeType = "Markdown" });
        await Create(new MeshNode("Shared", Folder) { Name = "Shared name", NodeType = "Markdown" });
        await Create(new MeshNode("Unshared", Folder) { Name = "Unshared name", NodeType = "Markdown" });
    }

    private Task<MeshNode> Create(MeshNode node) =>
        MeshService.CreateNode(node)
            .Should().Within(TestTimeouts.Convergence).Emit("the admin owns this partition",
                cancellationToken: TestContext.Current.CancellationToken);

    private void ActAs(AccessContext context)
    {
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        access.SetContext(context);
        access.SetHostIdentity(context);
    }

    private Task<string?> SelectName(string path) =>
        MeshService.Select<string>(path, nameof(MeshNode.Name))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnUnsharedNodeProjectsNothing()
    {
        await Seed();
        (await Mesh.CheckPermission(UnsharedPath, Recipient.ObjectId, Permission.Read)
                .Should().Within(TestTimeouts.Convergence).Emit("the permission fold answers"))
            .Should().BeFalse("the premise: the node was never shared with the recipient");

        ActAs(Recipient);

        (await SelectName(UnsharedPath)).Should().BeNull(
            "a property of a node the caller may not read is never projected for them");
    }

    [Fact]
    public async Task AnUnsharedDeclaredNodeProjectsNothing()
    {
        await Seed();
        ActAs(Recipient);

        (await SelectName(DeclaredPath)).Should().BeNull(
            "a declared node that is not vocabulary projects only for a viewer who may read it");
    }

    [Fact]
    public async Task ASharedNodeStillProjects()
    {
        await Seed();
        ActAs(Recipient);

        (await SelectName(SharedPath)).Should().Be("Shared name",
            "the control: a node the caller may read still projects");
    }

    [Fact]
    public async Task SystemStillProjects()
    {
        await Seed();
        ActAs(new AccessContext { ObjectId = WellKnownUsers.System });

        (await SelectName(UnsharedPath)).Should().Be("Unshared name",
            "the infrastructure identity is not narrowed");
        (await SelectName(DeclaredPath)).Should().Be("Declared name",
            "the infrastructure identity is not narrowed on a declared node either");
    }
}
