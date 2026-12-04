using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Layout;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The APP-TAB contribution lane (<see cref="UiContribution.AppTabContext"/>): a package adds a TAB to ANOTHER
/// package's catalog app — an underwriting desk's Submissions inside the Client Portfolio — through data. Only on its Host,
/// only embedding its own partition, in order, gated on the host node, never less than Read, and held back until the
/// viewer can read the embedded address when the entry asks for that.
/// </summary>
public class AppTabContributionTest
{
    private const string Host = "Crm/Portfolio";

    private static (MeshNode, UiContribution) C(string path, UiContribution content) => (MeshNode.FromPath(path), content);

    private static readonly MeshNode Board = MeshNode.FromPath(Host) with { NodeType = "Crm/Board" };

    private static UiContribution Tab(string area, int order = 100, string? address = null, string host = Host,
        UiContributionGates? gates = null, Permission required = Permission.Read) => new()
    {
        Context = UiContribution.AppTabContext,
        Host = host,
        Area = area,
        Label = area,
        LabelKey = "apptab." + area.ToLowerInvariant(),
        Address = address,
        Order = order,
        Gates = gates,
        RequiredPermission = required,
    };

    [Fact]
    public void AnAppTab_ShowsOnlyOnItsHost_InOrder_EmbeddingItsOwnPartition()
    {
        var contributions = new[]
        {
            C("Desk/AppTabs/Book", Tab("Book", order: 30, address: "Desk/Underwriting/Submissions/Book")),
            C("Desk/AppTabs/Submissions", Tab("Search", order: 10, address: "Desk/Underwriting/Submissions")),
            C("Desk/AppTabs/Guide", Tab("Overview", order: 40)),
            C("Desk/AppTabs/Foreign", Tab("X", address: "Crm/Secrets")),
            C("Desk/AppTabs/Elsewhere", Tab("Y", host: "Process/Books")),
            C("Desk/AppTabs/AdminOnly", Tab("Z", gates: new UiContributionGates { AdminOnly = true })),
            C("Desk/Settings/W", new UiContribution { Context = UiContribution.AppSettingsContext, Host = Host, Area = "W" }),
        };

        var tabs = UiContributionProjection.ProjectAppTabs(contributions, "/Crm/Portfolio/", Board, isAdmin: false, viewerId: "jroe");

        tabs.Select(t => (t.Id, t.Address, t.Area)).Should().Equal(
            [("Submissions", "Desk/Underwriting/Submissions", "Search"), ("Book", "Desk/Underwriting/Submissions/Book", "Book"),
             ("Guide", "Desk", "Overview")],
            "ordered; the tab id is the contribution's id; an unset address is the contribution's partition root (the Store lane's rule); a foreign "
            + "address, another host, an admin-only entry for a non-admin and another context are dropped");
        UiContributionProjection.ProjectAppTabs(contributions, Host, Board, isAdmin: true, viewerId: "jroe")
            .Select(t => t.Id).Should().Contain("AdminOnly", "the gate subtracts for non-admins only");
    }

    [Fact]
    public void AnAppTab_NeedsTheViewersLivePermissionOnTheHost_AndAShapeGateWaitsForTheNode()
    {
        var contributions = new[]
        {
            C("Desk/AppTabs/Read", Tab("R")),
            C("Desk/AppTabs/Update", Tab("U", required: Permission.Update)),
            C("Desk/AppTabs/Shape", Tab("S", gates: new UiContributionGates { NodeTypes = ["Crm/Board"] })),
        };
        var projected = UiContributionProjection.ProjectAppTabs(contributions, Host, Board, isAdmin: false, viewerId: "jroe");

        UiContributionProjection.FilterAppTabs(projected, Permission.Read).Select(t => t.Id).Should().Equal(["Read", "Shape"]);
        UiContributionProjection.FilterAppTabs(projected, Permission.Read | Permission.Update).Select(t => t.Id)
            .Should().Equal(["Read", "Shape", "Update"]);
        UiContributionProjection.FilterAppTabs(projected, Permission.Update).Should().BeEmpty("Read is the floor of every tab");
        UiContributionProjection.ProjectAppTabs(contributions, Host, hostNode: null, isAdmin: false, viewerId: "jroe")
            .Select(t => t.Id).Should().NotContain("Shape", "a gate that needs the host's shape narrows while the node is unknown");
    }

    [Fact]
    public void RequireAddressAccess_HidesTheTab_UntilReadOnTheAddressIsGranted()
    {
        var tabs = UiContributionProjection.ProjectAppTabs(
            [
                C("Desk/AppTabs/Open", Tab("O")),
                C("Desk/AppTabs/Gated", Tab("G", address: "Desk/Underwriting", gates: new UiContributionGates { RequireAddressAccess = true })),
            ], Host, Board, isAdmin: false, viewerId: "jroe");
        var verdict = new Subject<PermissionCheckOutcome>();
        var seen = new List<string[]>();

        CatalogAppContributions.ApplyAddressAccess(tabs, address =>
            {
                address.Should().Be("Desk/Underwriting");
                return verdict;
            })
            .Subscribe(ts => seen.Add([.. ts.Select(t => t.Id)]));
        verdict.OnNext(PermissionCheckOutcome.Granted);
        verdict.OnNext(PermissionCheckOutcome.Denied);

        seen.Select(ids => string.Join(",", ids)).Should().Equal(["Open", "Gated,Open", "Open"],
            "pending hides it, a grant shows it, a revocation hides it again — live");
    }

    [Fact]
    public void TheHostsApp_RendersOneContributedTab_AndNotTheOneGatedAway()
    {
        var tabs = UiContributionProjection.FilterAppTabs(UiContributionProjection.ProjectAppTabs(
            [
                C("Desk/AppTabs/Submissions", Tab("Search", address: "Desk/Underwriting/Submissions")),
                C("Desk/AppTabs/Admin", Tab("Admin", gates: new UiContributionGates { AdminOnly = true })),
            ], Host, Board, isAdmin: false, viewerId: "jroe"), Permission.Read);
        var app = new CatalogApp("Client Portfolio")
            .WithCategory("clients", "Clients", CatalogSearch.Of("nodeType:Crm/Counterparty partitions:all"))
            .WithoutQueryBar();

        var categories = CatalogApp.WithContributed(app.Categories, [.. tabs.Select(CatalogAppContributions.Category)]);
        var menu = CatalogApp.Menu(categories, Observable.Return(""), selected: "Submissions");

        menu.Areas.Select(a => a.Id?.ToString()).Should().Equal(["clients", "Submissions"]);
        menu.Skin.ActiveTabId.Should().Be("Submissions", "…/area/Board/Submissions deep-links the contributed tab");
        var embedded = categories[1].Body.Should().BeOfType<LayoutAreaControl>().Subject;
        embedded.Address.ToString().Should().Be("Desk/Underwriting/Submissions");
        embedded.Reference.Area.Should().Be("Search");
        CatalogApp.Body(categories[1], Observable.Return("")).Areas.Select(a => a.Id?.ToString()).Should().Equal(["Body"]);
    }

    [Fact]
    public void AsAMenu_AnAppTab_ShowsOnlyOnItsHost_AndOpensTheAreaItEmbeds()
    {
        (MeshNode, UiContribution)[] contributions = [C("Desk/AppTabs/Submissions", Tab("Search", address: "Desk/Underwriting/Submissions"))];

        UiContributionProjection.ProjectMenu(contributions, UiContribution.AppTabContext, "Process/Books", null, Permission.Read, isAdmin: false)
            .Should().BeEmpty("another node never lists another app's tabs");
        var entry = UiContributionProjection.ProjectMenu(contributions, UiContribution.AppTabContext, Host, Board, Permission.Read, isAdmin: false)
            .Should().ContainSingle().Subject;
        entry.Href.Should().Contain("Desk/Underwriting/Submissions").And.Contain("Search");
    }

    [Fact]
    public void TheSeedCheck_KnowsTheContext_AndRefusesATabWithoutAHost()
    {
        UiContributionSeedValidation.PlatformContexts.Should().Contain(UiContribution.AppTabContext);
        MeshNode Seed(string path, UiContribution content) =>
            MeshNode.FromPath(path) with { NodeType = UiContributionNodeType.NodeType, Content = content };

        var problems = UiContributionSeedValidation.Validate(
            [
                Seed("Desk/AppTabs/Ok", Tab("Search", address: "Desk/Underwriting/Submissions")),
                Seed("Desk/AppTabs/NoHost", Tab("Search") with { Host = null }),
                Seed("Desk/AppTabs/Foreign", Tab("Search", address: "Crm/Portfolio")),
            ]);

        problems.Should().HaveCount(2, string.Join(" | ", problems));
        problems.Should().Contain(p => p.StartsWith("Desk/AppTabs/NoHost:") && p.Contains("without a Host"));
        problems.Should().Contain(p => p.StartsWith("Desk/AppTabs/Foreign:") && p.Contains("outside the contribution's own partition"));
    }
}
