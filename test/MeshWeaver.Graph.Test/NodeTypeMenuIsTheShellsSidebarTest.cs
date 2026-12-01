using System;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The NodeType page's side menu (Overview · Configuration · Data model · Sources · Tests) is a left
/// sidebar like a document's index, so its pane carries the same marker,
/// <see cref="MarkdownOverviewLayoutArea.NavigationPaneClass"/>.
///
/// <para><b>What it was.</b> The menu pane carried no marker, so the portal shell left its collapse
/// to the splitter bar's own chevron — a thin arrow in the middle of the divider that readers could
/// hardly hit. Marked as the rail, the shell puts a collapse button in the menu's header row at the
/// top, and the top bar's button brings the collapsed menu back (Doc/Architecture/SuppliedNavigationRail,
/// "The rail's chrome").</para>
///
/// <para>Negative control, run before this file was committed: against the shell without the
/// marker, the menu pane's class is null and the assertion fails.</para>
/// </summary>
public class NodeTypeMenuIsTheShellsSidebarTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    [Fact]
    public async Task TheMenuPane_CarriesTheRailMarker_AndThePagePaneDoesNot()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "rail-type-" + Guid.NewGuid().ToString("N")[..8];
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition)
        {
            Name = id,
            NodeType = MeshNode.NodeTypePath,
            State = MeshNodeState.Active,
            Content = new NodeTypeDefinition { Configuration = "config => config" },
        }).Should().Within(TestTimeouts.Convergence).Emit();

        var stream = GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            new Address($"{TestPartition}/{id}"), new LayoutAreaReference(NodeTypeLayoutAreas.OverviewArea));

        var root = await stream.GetControlStream(NodeTypeLayoutAreas.OverviewArea)
            .Should().Within(TestTimeouts.Convergence)
            .Match(c => c is SplitterControl { Areas.Count: 2 }, "the NodeType page is the menu beside the content",
                cancellationToken: ct);

        var splitter = root.Should().BeOfType<SplitterControl>().Which;
        splitter.Areas[0].Class.Should().Be(MarkdownOverviewLayoutArea.NavigationPaneClass,
            "the menu pane is the shell's left sidebar: collapse at its top, the way back in the top bar");
        splitter.Areas[1].Class.Should().BeNull("the content pane is not a sidebar");
    }
}
