using System.Text.Json;
using MeshWeaver.Graph;
using MeshWeaver.Layout;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Unit tests for the configurable owner home — ONE editable markdown page (the user node's
/// <see cref="User.Body"/>, 1:1 with <c>Space.Body</c>): by default it serves the welcome template
/// (which embeds the home regions with <c>@@</c>), and when <c>Body</c> is set the page respects that
/// override verbatim. Also pins the unified, grouped "everything" catalog shape.
/// </summary>
public class UserActivityHomeOverrideTest
{
    private const string NodePath = "rbuergi";
    private static readonly JsonSerializerOptions Options = new();

    private static MeshNode UserNode(User content) =>
        MeshNode.FromPath(NodePath) with { Name = "Roland", NodeType = "User", Content = content };

    private static string Markdown(UiControl control) =>
        ((MarkdownControl)control).Markdown?.ToString() ?? "";

    [Fact]
    public void OwnerHome_WithoutBody_ServesTheWelcomeTemplate()
    {
        var home = UserActivityLayoutAreas.BuildOwnerHome(NodePath, "Jane Roe", UserNode(new User()), Options);

        home.Should().BeOfType<MarkdownControl>();
        Markdown(home).Should().Be(UserActivityLayoutAreas.UserWelcomeMarkdown("Jane Roe"));
        // NodePath must be set so the welcome's relative @@("area/…") embeds resolve to this user hub.
        ((MarkdownControl)home).NodePath.Should().Be(NodePath);
    }

    [Fact]
    public void OwnerHome_CarriesTheHomeClass_WithAndWithoutAnAuthoredBody()
    {
        // The GUI centres the home by this class (Doc/Architecture/AppsHome, "Layout"); an authored
        // Body is still the home and must keep it.
        var template = UserActivityLayoutAreas.BuildOwnerHome(NodePath, "Jane Roe", UserNode(new User()), Options);
        var authored = UserActivityLayoutAreas.BuildOwnerHome(NodePath, "Jane Roe", UserNode(new User { Body = "# Mine" }), Options);

        template.Class.Should().Be(UserActivityLayoutAreas.HomeClass);
        authored.Class.Should().Be(UserActivityLayoutAreas.HomeClass);
        UserActivityLayoutAreas.HomeClass.Should().Be("mw-home", "the GUI stylesheets select on this literal");
    }

    [Fact]
    public void OwnerHome_WelcomeTemplate_IsTheMessageBoxThenTheGuideThenTheLauncher_AndNothingElse()
    {
        // Policy home-is-apps-and-chat: a welcome heading, the message box, the apps — nothing else;
        // policy home-getting-started-guide: the getting-started guide between the message box and the apps.
        // The Catalog region is the Apps grid alone (BuildHome); the template
        // carries only the heading, the composer and that region — no cards, no footer note.
        var md = UserActivityLayoutAreas.UserWelcomeMarkdown("Jane Roe");

        var blocks = md.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        blocks.Should().Equal("# Welcome back, Jane", "@@(\"area/Composer\")", "@@(\"area/HomeGettingStarted\")", "@@(\"area/Catalog\")");
    }

    [Fact]
    public void OwnerHome_Greeting_IsLocalized()
    {
        UserActivityLayoutAreas.UserWelcomeMarkdown("Jane Roe", "de").Should().StartWith("# Willkommen zurück, Jane");
        UserActivityLayoutAreas.UserWelcomeMarkdown("Jane Roe", "en").Should().StartWith("# Welcome back, Jane");
    }

    [Theory]
    [InlineData("[Jane](https://example.com) Roe", @"\[Jane\]\(https\:\/\/example\.com\)")]
    [InlineData("*Jane* Roe", @"\*Jane\*")]
    [InlineData("<b>Jane</b>", @"\<b\>Jane\<\/b\>")]
    [InlineData("@@(area/X)", @"\@\@\(area\/X\)")]
    public void OwnerHome_Greeting_ShowsTheNameLiterally(string name, string escaped)
    {
        var heading = UserActivityLayoutAreas.UserWelcomeMarkdown(name, "en").Split('\n')[0];
        heading.Should().Be("# Welcome back, " + escaped,
            "a display name is plain text: it must never become a link, emphasis, HTML or an embed");
    }

    [Fact]
    public void OwnerHome_WithBody_RespectsTheOverrideVerbatim()
    {
        const string custom = "# My page\n\nJust my own words.\n\n@@(\"area/Search\")";
        var home = UserActivityLayoutAreas.BuildOwnerHome(NodePath, "Jane Roe", UserNode(new User { Body = custom }), Options);

        home.Should().BeOfType<MarkdownControl>();
        Markdown(home).Should().Be(custom);
        Markdown(home).Should().NotContain("Welcome back");
        ((MarkdownControl)home).NodePath.Should().Be(NodePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t ")]
    public void OwnerHome_WithBlankBody_FallsBackToTheDefault(string blank)
    {
        var home = UserActivityLayoutAreas.BuildOwnerHome(NodePath, "Jane Roe", UserNode(new User { Body = blank }), Options);

        Markdown(home).Should().Be(UserActivityLayoutAreas.UserWelcomeMarkdown("Jane Roe"),
            "blank/whitespace is not an override — the default template must show");
    }

    [Fact]
    public void OwnerHome_NullContent_StillRendersTheDefault()
    {
        var node = MeshNode.FromPath(NodePath) with { Name = "Roland", NodeType = "User" };
        var home = UserActivityLayoutAreas.BuildOwnerHome(NodePath, "Jane Roe", node, Options);

        Markdown(home).Should().Be(UserActivityLayoutAreas.UserWelcomeMarkdown("Jane Roe"));
    }

    [Fact]
    public void Pinned_IsNull_WhenNothingPinned()
    {
        UserActivityLayoutAreas.BuildPinnedItems(null).Should().BeNull();
        UserActivityLayoutAreas.BuildPinnedItems(new User()).Should().BeNull();
        UserActivityLayoutAreas.BuildPinnedItems(new User { PinnedPaths = [] }).Should().BeNull();
    }

    [Fact]
    public void Pinned_RendersASearchBand_WhenItemsArePinned()
    {
        var pinned = UserActivityLayoutAreas.BuildPinnedItems(new User { PinnedPaths = ["acme/a", "acme/b"] });

        pinned.Should().BeOfType<MeshSearchControl>();
    }

    [Fact]
    public void Catalog_IsATablessFlatFirstLevelList()
    {
        var catalog = UserActivityLayoutAreas.BuildCatalog(NodePath);

        // ONE tab-less, FLAT, FIRST-LEVEL list — no tab row, no grouping, defaults to location order.
        var search = catalog.Should().BeOfType<MeshSearchControl>().Subject;
        catalog.Should().NotBeOfType<TabsControl>();
        search.HiddenQuery!.ToString().Should().Contain("sort:path-asc");
        search.HiddenQuery!.ToString().Should().NotContain("scope:subtree");
        search.RenderMode.Should().Be(MeshSearchRenderMode.Flat);
    }
}
