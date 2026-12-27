using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#9333 — "+ New" without its Create entry for a person who holds Editor on the space, and a
/// top-level Space refused to a signed-in user. Rendered as those people, never as an admin.
/// </summary>
public class AnEditorIsOfferedCreateTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Editor = "new-editor";
    private const string Reader = "new-reader";
    private const string Space = "NewMenuSpace";
    private const string Page = Space + "/Page";

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder).AddMeshNodes(
            Person(Editor), AssignmentNodeFactory.UserRole(Editor, "Admin", Editor),
            Person(Reader), AssignmentNodeFactory.UserRole(Reader, "Admin", Reader),
            new MeshNode(Space) { Name = "New Menu Space", NodeType = "Space" },
            new MeshNode("Page", Space) { Name = "A Page", NodeType = "Markdown" },
            AssignmentNodeFactory.UserRole(Editor, "Editor", Space),
            AssignmentNodeFactory.UserRole(Reader, "Viewer", Space));

    private static MeshNode Person(string id) => new(id)
    {
        NodeType = UserNodeType.NodeType,
        Name = id,
        State = MeshNodeState.Active,
        Content = new User { FullName = id, Email = $"{id}@meshweaver.io" },
    };

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration)
            .AddLayoutClient()
            .WithTypes(typeof(MenuControl), typeof(NodeMenuItemDefinition));

    private void SignIn(string viewer) => TestUsers.DevLogin(Mesh, new AccessContext
    {
        ObjectId = viewer, Name = viewer, Email = $"{viewer}@meshweaver.io",
    });

    /// <summary>One of the two menus of the page at <paramref name="address"/>, live.</summary>
    private IObservable<IReadOnlyList<string>> Menu(string viewer, string address, string context)
    {
        SignIn(viewer);
        return GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(
                new Address(address), new LayoutAreaReference(MeshNodeLayoutAreas.OverviewArea))
            .GetControlStream(MenuControl.GetMenuArea(context))
            .OfType<MenuControl>()
            .Select(x => (IReadOnlyList<string>)x.Items.Select(i => i.Area).ToList());
    }

    /// <summary>An Editor of a space is offered Create on the space and on a page inside it.</summary>
    [Theory]
    [InlineData(Space)]
    [InlineData(Page)]
    public async Task AnEditor_IsOfferedCreate(string address)
        => await Menu(Editor, address, NodeMenuItemsExtensions.MeshMenuContext)
            .Where(areas => areas.Contains(MeshNodeLayoutAreas.CreateNodeArea))
            .Should().Within(TestTimeouts.Convergence).Emit("Editor includes Create");

    /// <summary>
    /// The entry follows the permission while the page stays open: a reader is not offered Create, and
    /// gets it on the same open page once the Editor grant lands. A menu that closed on an early, lower
    /// answer therefore does not stay closed.
    /// </summary>
    [Fact]
    public async Task AReader_GetsCreateOnTheOpenPage_WhenTheEditorGrantLands()
    {
        var menu = Menu(Reader, Page, NodeMenuItemsExtensions.MeshMenuContext).Replay();
        using var open = menu.Connect();
        (await menu.Should().Within(TestTimeouts.Convergence).Emit("the reader's menu renders"))
            .Should().NotContain(MeshNodeLayoutAreas.CreateNodeArea, "CONTROL: Viewer does not include Create");

        var grant = AssignmentNodeFactory.UserRole(Reader, "Editor", Space);
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        await access.RunAsSystem(() => NodeFactory.CreateOrUpdateNode(grant))
            .Should().Within(TestTimeouts.Convergence).Emit("the grant is stored");

        await menu.Where(areas => areas.Contains(MeshNodeLayoutAreas.CreateNodeArea))
            .Should().Within(TestTimeouts.Convergence).Emit("the open page offers Create after the grant");
    }

    /// <summary>A signed-in user with no grant that allows creating outside their own home (only Viewer, on
    /// another Space) creates a top-level Space.</summary>
    [Fact]
    public async Task ASignedInUser_CreatesATopLevelSpace()
    {
        SignIn(Reader);
        var id = $"TripReports{Guid.NewGuid():N}"[..20];

        var created = await NodeFactory.CreateNode(new MeshNode(id) { Name = "Trip reports", NodeType = "Space" })
            .Should().Within(TestTimeouts.Convergence).Emit("a signed-in user may create a Space");

        created.Path.Should().Be(id);
    }
}
