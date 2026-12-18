using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// "Share…" in the node menu opens the node's access control in one step (MeshWeaver#9342, point 2:
/// granting access was reachable only through Settings… → Access Control, and a person told the exact
/// click path still could not find it). Offered only to a viewer who may manage access —
/// <see cref="Permission.Delete"/>, the permission the AccessControl view itself checks — so it never
/// opens a page that refuses.
/// </summary>
public class ShareMenuItemTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Node = "ShareMenuNode";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder).AddMeshNodes(new MeshNode(Node) { Name = "Plain" });

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration)
            .AddLayoutClient()
            .WithTypes(typeof(MenuControl), typeof(NodeMenuItemDefinition));

    [Theory]
    [InlineData(Permission.Read)]
    [InlineData(Permission.Read | Permission.Update)]
    [InlineData(Permission.Read | Permission.Create | Permission.Update | Permission.Comment)]
    public void NotOffered_WithoutTheManageAccessPermission(Permission perms)
        => Assert.Null(MeshNodeLayoutAreas.GetShareMenuItem("acme/Docs", perms));

    [Fact]
    public void Offered_ToAManager_AndOpensTheAccessControlTab()
    {
        var item = MeshNodeLayoutAreas.GetShareMenuItem("acme/Docs", Permission.Read | Permission.Update | Permission.Delete);
        Assert.NotNull(item);
        Assert.Equal("/acme/Docs/Settings/AccessControl", item!.Href);
        Assert.Equal("menu.share", item.LabelKey);
        Assert.NotEqual(MeshNodeLayoutAreas.SettingsArea, item.Area); // never collides with Settings…
    }

    /// <summary>Against a real mesh: the admin's node menu carries Share… beside Settings….</summary>
    [Fact(Timeout = 60000)]
    public async Task TheNodeMenu_OffersShare_BesideSettings()
    {
        var items = await GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(
                new Address(Node), new LayoutAreaReference(MeshNodeLayoutAreas.OverviewArea))
            .GetControlStream(MenuControl.GetMenuArea(NodeMenuItemsExtensions.NodeMenuContext))
            .Where(x => x is MenuControl)
            .Select(x => (IReadOnlyList<NodeMenuItemDefinition>)((MenuControl)x!).Items)
            .Where(i => i.Any(m => m.Area == MeshNodeLayoutAreas.SettingsArea))
            .FirstAsync().Timeout(30.Seconds()).Await(TestContext.Current.CancellationToken);

        var share = Assert.Single(items, m => m.Area == MeshNodeLayoutAreas.ShareMenuArea);
        Assert.Equal($"/{Node}/Settings/AccessControl", share.Href);
        var settings = Assert.Single(items, m => m.Area == MeshNodeLayoutAreas.SettingsArea);
        Assert.True(share.Order < settings.Order, "Share… sits directly above Settings…");
    }
}
