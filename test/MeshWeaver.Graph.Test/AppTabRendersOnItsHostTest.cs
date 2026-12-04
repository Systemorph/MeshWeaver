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
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The <see cref="UiContribution.AppTabContext"/> lane end to end: a catalog app rendered through
/// <see cref="CatalogApp.Render"/> on a real node hub asks the graph's <see cref="ICatalogAppContributions"/>,
/// whose live wiring (<c>CatalogAppContributions.TabsFor</c>) evaluates the shape gates against the HOST node's
/// own stream, the viewer's permissions on the host, and <see cref="UiContributionGates.RequireAddressAccess"/>
/// on the embedded address for that viewer. Read on the RENDERED layout, through the layout client.
/// </summary>
public class AppTabRendersOnItsHostTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Host = "AtHost";
    private const string Other = "AtOther";
    private const string AppPartition = "AtApp";
    private const string Workspace = AppPartition + "/Workspace";
    private const string AppArea = "AtCatalog";
    private const string OwnCategory = "atown";
    private const string HostType = "Markdown";

    private static MeshNode Tab(string id, string host, UiContributionGates? gates, string? address = null) =>
        new(id, AppPartition + "/AppTabs")
        {
            Name = id,
            NodeType = UiContributionNodeType.NodeType,
            State = MeshNodeState.Active,
            Content = new UiContribution
            {
                Context = UiContribution.AppTabContext,
                Host = host,
                Address = address,
                Area = "Overview",
                Label = id,
                LabelKey = "test." + id,
                Gates = gates,
            },
        };

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            // Every node hub can render a catalog app with ONE own category, so a contributed tab is
            // judged against a menu that demonstrably rendered.
            .ConfigureDefaultNodeHub(config => config.AddLayout(layout => layout.WithView(AppArea,
                (LayoutAreaHost host, RenderingContext _) => new CatalogApp("At")
                    .WithCategory(OwnCategory, OwnCategory, CatalogSearch.Of($"namespace:{Host}"))
                    .WithoutQueryBar()
                    .Render(host))))
            .AddMeshNodes(
                new MeshNode(Host) { Name = "Host app", NodeType = HostType },
                new MeshNode(Other) { Name = "Other node", NodeType = HostType },
                new MeshNode(AppPartition) { Name = "App partition" },
                new MeshNode("Workspace", AppPartition) { Name = "App workspace" },
                // Shown: gated on the HOST node's type (so the host node really streams) and on the viewer's
                // Read of the embedded address (asked for this viewer).
                Tab("AtShownTab", Host, new UiContributionGates { NodeTypes = [HostType], RequireAddressAccess = true }, Workspace),
                // Gated away: a node type the host is not.
                Tab("AtWrongTypeTab", Host, new UiContributionGates { NodeTypes = ["Nope/Type"] }),
                // Another host's tab never shows here.
                Tab("AtElsewhereTab", Other, null));

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    [HubFact]
    public async Task TheHostsApp_GetsTheContributedTab_AndNotTheOnesGatedAway()
    {
        await Mesh.ServiceProvider.GetRequiredService<UiContributionCatalog>().Contributions
            .Where(set => set.Count(c => c.Content.Context == UiContribution.AppTabContext) >= 3)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence).Await();

        var rendered = await GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(new Address(Host), new LayoutAreaReference(AppArea))
            .Select(change => change.Value.GetRawText())
            .Where(json => json.Contains(OwnCategory, StringComparison.Ordinal)
                           && json.Contains("AtShownTab", StringComparison.Ordinal))
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence).Await();

        Assert.Contains(Workspace, rendered);
        Assert.DoesNotContain("AtWrongTypeTab", rendered);
        Assert.DoesNotContain("AtElsewhereTab", rendered);
    }
}
