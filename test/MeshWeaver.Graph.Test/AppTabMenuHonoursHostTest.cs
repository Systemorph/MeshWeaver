using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The rendered <c>$Menu:AppTab</c>, in the shape an instance showed: Store-lane tabs hosted on the Examples app
/// (<c>Developer/Home</c>) and a desk's tabs hosted on a board (<c>Crm/Portfolio</c>). On the board the menu must
/// list ONLY the board's own tabs, each linking to the area on its declared ADDRESS — never the Examples tabs, and
/// never an href rebased onto the board (<c>/Crm/Portfolio/Submissions</c>). Read through the layout client.
/// </summary>
public class AppTabMenuHonoursHostTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Board = "AtmBoard";
    private const string Examples = "AtmExamples";
    private const string Desk = "AtmDesk";
    private const string StorePack = "AtmPack";

    private static MeshNode Tab(string partition, string id, string host, string area, string? address) =>
        new(id, partition)
        {
            Name = id,
            NodeType = UiContributionNodeType.NodeType,
            State = MeshNodeState.Active,
            Content = new UiContribution
            {
                Context = UiContribution.AppTabContext,
                Host = host,
                Address = address,
                Area = area,
                Label = id,
            },
        };

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddMeshNodes(
                new MeshNode(Board) { Name = "Board" },
                new MeshNode(Examples) { Name = "Examples" },
                new MeshNode(Desk) { Name = "Desk" },
                new MeshNode("Submissions", Desk) { Name = "Desk submissions" },
                new MeshNode(StorePack) { Name = "Store pack" },
                new MeshNode("Examples", StorePack) { Name = "Pack examples" },
                // The Store lane's shape: hosted on the Examples app, embedding the pack's own examples.
                Tab(StorePack, "AppTab", Examples, "Gallery", StorePack + "/Examples"),
                // The desk's shape: hosted on the board, embedding the desk's own page.
                Tab(Desk, "DeskSubmissions", Board, "Submissions", Desk + "/Submissions"),
                // An address-less desk tab: the partition root.
                Tab(Desk, "DeskGuide", Board, "Overview", null));

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration)
            .AddLayoutClient()
            .WithTypes(typeof(MenuControl), typeof(NodeMenuItemDefinition));

    private async Task<IReadOnlyList<NodeMenuItemDefinition>> AppTabMenu(string node, string control)
    {
        await Mesh.ServiceProvider.GetRequiredService<UiContributionCatalog>().Contributions
            .Where(set => set.Count(c => c.Content.Context == UiContribution.AppTabContext) >= 3)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence).Await();

        return await GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(
                new Address(node), new LayoutAreaReference(MeshNodeLayoutAreas.OverviewArea))
            .GetControlStream(MenuControl.GetMenuArea(UiContribution.AppTabContext))
            .Where(x => x is MenuControl)
            .Select(x => (IReadOnlyList<NodeMenuItemDefinition>)((MenuControl)x!).Items)
            .Where(items => items.Any(i => i.Label == control))
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence).Await();
    }

    [HubFact]
    public async Task OnTheBoard_OnlyTheBoardsTabsShow_LinkedToTheirAddresses()
    {
        var items = await AppTabMenu(Board, "DeskSubmissions");
        Output.WriteLine("AtmBoard $Menu:AppTab: " + string.Join(", ", items.Select(i => $"{i.Label} → {i.Href}")));

        Assert.DoesNotContain(items, i => i.Label == "AppTab");
        Assert.Equal(MeshNodeLayoutAreas.BuildUrl(Desk + "/Submissions", "Submissions"),
            Assert.Single(items, i => i.Label == "DeskSubmissions").Href);
        Assert.Equal(MeshNodeLayoutAreas.BuildUrl(Desk, "Overview"),
            Assert.Single(items, i => i.Label == "DeskGuide").Href);
        Assert.DoesNotContain(items, i => i.Href?.StartsWith("/" + Board + "/", StringComparison.Ordinal) == true);
    }
}
