using System.Collections.Generic;
using System.Linq;
using MeshWeaver.Graph;
using MeshWeaver.Layout;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The left-hand rail a module supplies through <see cref="INodeNavigationProvider"/> — what it
/// CONTAINS and in what ORDER, asserted on the plan rather than on a control tree whose children
/// are protected.
///
/// <para>Three defects were reported together on a live course (2026-08-19) and every one of them
/// was invisible to a control-level test: the entry the reader stood on dropped out of the tree,
/// clicking the index title collapsed the whole index, and a long index rendered as an
/// undifferentiated wall of links with no visible expanders. A fourth followed on 2026-09-06
/// (#3406): the rail sorted by file kind before course order, so an entry with children could never
/// precede one without. Each has a case here.</para>
/// </summary>
public class SuppliedNavigationRailTest
{
    private const string Course = "Course";

    private static NodeNavigation Supplied(string? titlePath = Course) =>
        new("The Course",
        [
            new NodeNavigationEntry("Lesson 1", "Course/L1", Icon: "📘")
            {
                Children =
                [
                    new NodeNavigationEntry("Lesson 1 Quiz", "Course/L1/Quiz", Icon: "❓"),
                    new NodeNavigationEntry("Lesson 1 Solutions", "Course/L1/Solution"),
                ],
            },
            new NodeNavigationEntry("Lesson 2", "Course/L2")
            {
                Children = [new NodeNavigationEntry("Lesson 2 Quiz", "Course/L2/Quiz")],
            },
            new NodeNavigationEntry("All exercises", "Course/Exercises"),
        ])
        { TitlePath = titlePath };

    /// <summary>The rail's collapsible entries, in rail order.</summary>
    private static List<SuppliedNavigationRail.RailGroup> Groups(SuppliedNavigationRail.Rail rail)
        => rail.Items.OfType<SuppliedNavigationRail.RailGroup>().ToList();

    /// <summary>The rail's flat entries, in rail order.</summary>
    private static List<SuppliedNavigationRail.RailLink> Pages(SuppliedNavigationRail.Rail rail)
        => rail.Items.OfType<SuppliedNavigationRail.RailLink>().ToList();

    /// <summary>The path of every top-level entry, in the order the rail will render them.</summary>
    private static List<string> ItemPaths(SuppliedNavigationRail.Rail rail)
        => rail.Items.Select(Path).ToList();

    private static string Path(SuppliedNavigationRail.RailItem item) => item switch
    {
        SuppliedNavigationRail.RailGroup group => group.Path,
        SuppliedNavigationRail.RailLink link => link.Path,
        _ => throw new System.NotSupportedException(item.GetType().Name),
    };

    /// <summary>Every link of an item, depth first — a nested group's links included.</summary>
    private static IEnumerable<SuppliedNavigationRail.RailLink> Links(SuppliedNavigationRail.RailItem item)
        => item is SuppliedNavigationRail.RailGroup group
            ? group.Items.SelectMany(Links)
            : [(SuppliedNavigationRail.RailLink)item];

    private static IEnumerable<SuppliedNavigationRail.RailLink> AllLinks(SuppliedNavigationRail.Rail rail)
        => new[] { rail.Home }.Concat(rail.Items.SelectMany(Links));

    /// <summary>One line of the rendered tree: a link, or a group heading.</summary>
    private sealed record Line(string Label, string Path, string? Href, bool IsCurrent);

    /// <summary>Every line the reader sees, depth first — the heading link, each group HEADING (the
    /// group's one line since 2026-12-17) and each link.</summary>
    private static IEnumerable<Line> Lines(SuppliedNavigationRail.Rail rail)
        => new[] { ToLine(rail.Home) }.Concat(rail.Items.SelectMany(LinesOf));

    private static IEnumerable<Line> LinesOf(SuppliedNavigationRail.RailItem item)
        => item is SuppliedNavigationRail.RailGroup group
            ? new[] { new Line(group.Label, group.Path, group.Href, group.IsCurrent) }.Concat(group.Items.SelectMany(LinesOf))
            : [ToLine((SuppliedNavigationRail.RailLink)item)];

    private static Line ToLine(SuppliedNavigationRail.RailLink link) => new(link.Label, link.Path, link.Href, link.IsCurrent);

    [Fact]
    public void TheIndexIsTheSameWhereverTheReaderStands()
    {
        var seen = new[] { Course, "Course/L1", "Course/L1/Quiz", "Course/L2", "Course/Exercises" }
            .Select(p => Lines(SuppliedNavigationRail.Plan(Supplied(), p))
                .Select(l => $"{l.Label}→{l.Path}")
                .ToList())
            .ToList();

        seen.Should().OnlyContain(links => links.SequenceEqual(seen[0]),
            "standing somewhere else moves the marker and opens a different group — it never "
            + "re-scopes or shrinks the index");
    }

    [Fact]
    public void TheTitleIsALinkNotTheCollapsibleRoot()
    {
        var rail = SuppliedNavigationRail.Plan(Supplied(), "Course/L1");

        rail.Home.Href.Should().Be("/Course");
        Groups(rail).Should().HaveCount(2, "the entries are TOP-LEVEL groups, siblings of the title");
        Groups(rail).Should().NotContain(g => g.Label == rail.Home.Label,
            "nothing nests the index under its own heading — that is what made clicking the title "
            + "collapse everything");
    }

    [Fact]
    public void TheCurrentEntryStaysInTheTreeAsAnActiveLink()
    {
        var rail = SuppliedNavigationRail.Plan(
            Supplied() with
            {
                Entries =
                [
                    new NodeNavigationEntry("Lesson 1", "Course/L1", Icon: "📘")
                    {
                        Children =
                        [
                            new NodeNavigationEntry("Lesson 1 Quiz", "Course/L1/Quiz", IsCurrent: true, Icon: "❓"),
                        ],
                    },
                ],
            },
            "Course/L1/Quiz");

        var current = AllLinks(rail).Should().ContainSingle(l => l.IsCurrent).Subject;
        current.Path.Should().Be("Course/L1/Quiz");
        current.Href.Should().Be("/Course/L1/Quiz", "it is still a link, not inert text");
        current.Icon.Should().Be("❓", "it keeps its icon");
        Groups(rail).Single().Links.Should().Contain(l => l.IsCurrent,
            "and it sits inside its own group, in the same slot as when it was not current");
    }

    /// <summary>
    /// Owner, 2026-12-17: "when clicking on an item in the tree with children, it just expands the
    /// side menu and navigation does not change. the item repeats in the tree" — and "menu item
    /// should not duplicate". A parent is ONE line: its heading links its page.
    /// </summary>
    [Fact]
    public void AnEntryWithChildrenIsOneLineWhoseHeadingLinksItsPage()
    {
        var rail = SuppliedNavigationRail.Plan(Supplied(), "Course/L1");
        var lesson = Groups(rail).Single(g => g.Path == "Course/L1");

        lesson.Href.Should().Be("/Course/L1", "clicking the heading opens the lesson's page");
        lesson.Items.Select(Path).Should().Equal(
            new[] { "Course/L1/Quiz", "Course/L1/Solution" },
            "the group holds its children only — never a copy of itself");
        lesson.Expanded.Should().BeTrue("the reader stands on it, so its children show");
    }

    [Fact]
    public void NoLineRepeatsAnywhereInTheTree()
    {
        foreach (var standing in new[] { Course, "Course/L1", "Course/L1/Quiz", "Course/L2" })
            Lines(SuppliedNavigationRail.Plan(Supplied(), standing)).Select(l => l.Path)
                .Should().OnlyHaveUniqueItems("every node is one line, wherever the reader stands ({0})", standing);
        Lines(SuppliedNavigationRail.Plan(ThreeLevels(), "Docs/Chapter/Section/Detail")).Select(l => l.Path)
            .Should().OnlyHaveUniqueItems("a nested group is not repeated either");
    }

    /// <summary>Navigating to a parent opens it: a group is open exactly when the reader stands at
    /// or below it, so the page the heading linked renders with the group expanded.</summary>
    [Fact]
    public void ArrivingOnAParentExpandsIt()
    {
        var current = Supplied() with
        {
            Entries = [.. Supplied().Entries.Select(e => e.Path == "Course/L2" ? e with { IsCurrent = true } : e)],
        };
        var rail = SuppliedNavigationRail.Plan(current, "Course/L2");
        var lesson = Groups(rail).Single(g => g.Path == "Course/L2");

        lesson.Expanded.Should().BeTrue();
        lesson.IsCurrent.Should().BeTrue();
        Lines(rail).Should().ContainSingle(l => l.IsCurrent).Which.Path.Should().Be("Course/L2");
    }

    [Fact]
    public void AGroupHeadingRendersAsALinkWithItsActiveState()
    {
        var current = Supplied() with
        {
            Entries = [.. Supplied().Entries.Select(e => e.Path == "Course/L1" ? e with { IsCurrent = true } : e)],
        };
        var rail = SuppliedNavigationRail.Plan(current, "Course/L1");

        var l1 = SuppliedNavigationRail.RenderGroup(Groups(rail).Single(g => g.Path == "Course/L1"));
        l1.Skin.Url.Should().Be("/Course/L1", "the heading navigates");
        l1.Skin.IsActive.Should().Be(true, "and marks where the reader stands");
        l1.Areas.Should().HaveCount(2, "the two children — no self-link");

        var l2 = SuppliedNavigationRail.RenderGroup(Groups(rail).Single(g => g.Path == "Course/L2"));
        l2.Skin.IsActive.Should().Be(false);
    }

    /// <summary>A section heading has no page behind it: it stays a pure toggle, holding only its
    /// children.</summary>
    [Fact]
    public void ASectionHeadingOnlyToggles()
    {
        var supplied = new NodeNavigation("Client",
        [
            new NodeNavigationEntry("Contacts", "Client/#Contacts")
            {
                IsSection = true,
                Children = [new NodeNavigationEntry("Max Muster", "Client/MaxMuster")],
            },
        ]) { TitlePath = "Client" };

        var section = Groups(SuppliedNavigationRail.Plan(supplied, "Client")).Single();
        section.Href.Should().BeNull("there is no page to open");
        section.Items.Select(Path).Should().Equal("Client/MaxMuster");
        SuppliedNavigationRail.RenderGroup(section).Skin.Url.Should().BeNull("a heading without a page only expands");
    }

    [Fact]
    public void OnlyTheGroupTheReaderIsInsideIsExpanded()
    {
        foreach (var inside in new[] { "Course/L1", "Course/L1/Quiz", "Course/L1/Solution/Deep" })
            Groups(SuppliedNavigationRail.Plan(Supplied(), inside))
                .Where(g => g.Expanded).Select(g => g.Path)
                .Should().Equal(["Course/L1"], "from {0}", inside);

        Groups(SuppliedNavigationRail.Plan(Supplied(), Course))
            .Should().OnlyContain(g => !g.Expanded,
                "on the index root every group is collapsed — which is what makes its expander visible");
    }

    [Fact]
    public void AChildlessEntryIsAFlatLink()
    {
        var rail = SuppliedNavigationRail.Plan(Supplied(), Course);

        Pages(rail).Select(p => p.Path).Should().Equal("Course/Exercises");
        rail.Home.IsCurrent.Should().BeTrue("the reader is standing on the index root");
        Lines(rail).Count(l => l.IsCurrent).Should().Be(1, "exactly one line is ever current");
    }

    [Fact]
    public void AMissingRootNodeLeavesTheHeadingUnlinked()
    {
        var rail = SuppliedNavigationRail.Plan(Supplied(titlePath: null), "Course/L1");

        rail.Home.Href.Should().BeNull(
            "linking a root node that is not there renders 'no renderer is registered for area {Root}'");
        rail.Home.Label.Should().Be("The Course", "the heading still names what is indexed");
        Groups(rail).Should().HaveCount(2, "the index itself is unaffected — only the dead link is withheld");
    }

    [Fact]
    public void TheHeadingAndTheGroupsKeepTheirIcons()
    {
        var rail = SuppliedNavigationRail.Plan(Supplied() with { Icon = "🎓" }, "Course/L1");

        rail.Home.Icon.Should().Be("🎓", "the heading shows the indexed root's own icon");
        Groups(rail).Single(g => g.Path == "Course/L1").Icon.Should().Be("📘",
            "an entry that becomes a group keeps its icon on the heading instead of losing it "
            + "for having children");
        Groups(rail).Single(g => g.Path == "Course/L2").Icon.Should().BeNull(
            "no icon supplied renders a plain heading");
    }

    [Fact]
    public void ItRendersAsOneCollapsibleNavMenu()
    {
        var menu = SuppliedNavigationRail.Render(SuppliedNavigationRail.Plan(Supplied(), "Course/L1"));

        menu.Skin.Width.Should().Be(240);
        menu.Skin.Collapsible.Should().Be(true);
        // home link + the childless entry + one area per group
        menu.Areas.Should().HaveCount(4);
        menu.Skin.FirstEntryIsTitle.Should().BeTrue(
            "the heading link is the menu's title — a renderer shows it in the header row, beside the collapse control");
    }

    [Fact]
    public void APlainNavMenuKeepsItsFirstEntryInTheList()
        => Controls.NavMenu.WithNavLink("Home", "/").Skin.FirstEntryIsTitle.Should().BeFalse(
            "only a menu that declares its title gets one — a hand-built menu's first line stays a line");

    // ── #3406: the supplier's order is the rail's order ───────────────────────────────────────────

    /// <summary>
    /// A course whose reading order INTERLEAVES leaf pages and lesson folders — which is every real
    /// course. The lessons carry children (exercise, solution, quiz); the other three do not.
    /// </summary>
    private static NodeNavigation Interleaved() =>
        new("The Course",
        [
            new NodeNavigationEntry("Read me first", "Course/Readme"),
            new NodeNavigationEntry("Lesson 1", "Course/L1")
            {
                Children = [new NodeNavigationEntry("Lesson 1 Quiz", "Course/L1/Quiz")],
            },
            new NodeNavigationEntry("Interlude", "Course/Interlude"),
            new NodeNavigationEntry("Lesson 2", "Course/L2")
            {
                Children = [new NodeNavigationEntry("Lesson 2 Quiz", "Course/L2/Quiz")],
            },
            new NodeNavigationEntry("Wrap up", "Course/Wrap"),
        ])
        { TitlePath = Course };

    /// <summary>
    /// #3406. The plan used to hold two buckets — entries without children, then entries with —
    /// and render every one of the first before any of the second. The supplied order survived
    /// INSIDE each bucket and was lost between them, so a lesson folder could never precede a leaf
    /// page however it was numbered: AgenticOffice's four lessons, ordered 1–4, rendered tenth to
    /// thirteenth. Having children decides WHAT an entry becomes, never WHERE it goes.
    /// </summary>
    [Fact]
    public void TheSuppliedOrderSurvivesLeavesAndFoldersInterleaving()
    {
        var rail = SuppliedNavigationRail.Plan(Interleaved(), Course);

        ItemPaths(rail).Should().Equal(
            "Course/Readme", "Course/L1", "Course/Interlude", "Course/L2", "Course/Wrap");
    }

    /// <summary>
    /// The order does not depend on where the reader stands — expanding a group must not reorder
    /// the rail underneath them.
    /// </summary>
    [Fact]
    public void TheSuppliedOrderIsTheSameWhereverTheReaderStands()
    {
        var expected = new[]
        {
            "Course/Readme", "Course/L1", "Course/Interlude", "Course/L2", "Course/Wrap",
        };

        foreach (var standing in new[] { Course, "Course/Readme", "Course/L1", "Course/L1/Quiz", "Course/Wrap" })
            ItemPaths(SuppliedNavigationRail.Plan(Interleaved(), standing))
                .Should().Equal(expected, "from {0}", standing);
    }

    /// <summary>
    /// A leaf stays a link and a folder stays a collapsible group — the fix reorders the rail, it
    /// does not flatten it. Losing the groups would cost the collapsible lessons, which is exactly
    /// the satellite-side workaround #3406 rejected.
    /// </summary>
    [Fact]
    public void InterleavingKeepsEachEntryItsOwnKind()
    {
        var rail = SuppliedNavigationRail.Plan(Interleaved(), Course);

        Pages(rail).Select(p => p.Path).Should().Equal(
            "Course/Readme", "Course/Interlude", "Course/Wrap");
        Groups(rail).Select(g => g.Path).Should().Equal("Course/L1", "Course/L2");
        Groups(rail).Should().OnlyContain(g => g.Links.Count == 1 && g.Href != null,
            "a folder is its heading link plus its children — never its own first child");
    }

    // ── 2026-09-14: a group nests ────────────────────────────────────────────────────────────────

    /// <summary>
    /// A documentation tree three levels deep: the module's page, a chapter under it, a section
    /// under that. The section is a child of a child — which the flat group used to render as a
    /// LINK (its own children dropped), so the page it stood for had no line to be current on.
    /// </summary>
    private static NodeNavigation ThreeLevels() =>
        new("Docs",
        [
            new NodeNavigationEntry("Chapter", "Docs/Chapter")
            {
                Children =
                [
                    new NodeNavigationEntry("Section", "Docs/Chapter/Section")
                    {
                        Children = [new NodeNavigationEntry("Detail", "Docs/Chapter/Section/Detail", IsCurrent: true)],
                    },
                    new NodeNavigationEntry("Chapter page", "Docs/Chapter/Page"),
                ],
            },
        ])
        { TitlePath = "Docs" };

    [Fact]
    public void AChildWithChildrenIsAGroupInsideItsGroup()
    {
        var rail = SuppliedNavigationRail.Plan(ThreeLevels(), "Docs/Chapter/Section/Detail");
        var chapter = Groups(rail).Single();

        chapter.Items.Select(Path).Should().Equal(
            new[] { "Docs/Chapter/Section", "Docs/Chapter/Page" },
            "the children in the supplied order — the folder is not moved, the chapter not repeated");
        var section = chapter.Items.OfType<SuppliedNavigationRail.RailGroup>().Single();
        section.Items.Select(Path).Should().Equal("Docs/Chapter/Section/Detail");
        section.Expanded.Should().BeTrue("the reader is inside it");
        chapter.Expanded.Should().BeTrue("…and inside its parent");
        AllLinks(rail).Single(l => l.IsCurrent).Path.Should().Be("Docs/Chapter/Section/Detail",
            "the page three levels down keeps its line in the tree");
    }

    [Fact]
    public void ANestedGroupIsOpenOnlyOnTheReadersPath()
    {
        var rail = SuppliedNavigationRail.Plan(ThreeLevels(), "Docs/Chapter/Page");
        var chapter = Groups(rail).Single();

        chapter.Expanded.Should().BeTrue();
        chapter.Items.OfType<SuppliedNavigationRail.RailGroup>().Single().Expanded.Should().BeFalse(
            "the sibling section stays a closed chevron");
        chapter.Links.Select(l => l.Path).Should().Equal(
            new[] { "Docs/Chapter/Page" },
            "Links is the group's DIRECT links — the nested group's are not in it");
    }

    [Fact]
    public void ANestedGroupRendersAsAGroupInsideTheGroup()
    {
        var menu = SuppliedNavigationRail.Render(SuppliedNavigationRail.Plan(ThreeLevels(), "Docs"));

        // home link + the chapter group
        menu.Areas.Should().HaveCount(2);
    }

    /// <summary>
    /// And the menu gets one area per entry, in that same single pass — <c>Render</c> walks the one
    /// ordered sequence, so there is no second loop to append the groups behind the links.
    /// </summary>
    [Fact]
    public void TheRenderedMenuHasOneAreaPerEntryInPlanOrder()
    {
        var rail = SuppliedNavigationRail.Plan(Interleaved(), Course);
        var menu = SuppliedNavigationRail.Render(rail);

        menu.Areas.Should().HaveCount(rail.Items.Count + 1,
            "the heading link plus one area per supplied entry — nothing dropped, nothing doubled");
    }

    [Fact]
    public void AnEntryWithUnloadedChildrenRendersAsAGroupThatLoadsThemOnDemand()
    {
        var supplied = new NodeNavigation("Docs",
        [
            new NodeNavigationEntry("Chapter", "Docs/Chapter") { HasUnloadedChildren = true },
            new NodeNavigationEntry("Page", "Docs/Page"),
        ]) { TitlePath = "Docs" };

        var rail = SuppliedNavigationRail.Plan(supplied, "Docs/Page");

        rail.Items[0].Should().BeOfType<SuppliedNavigationRail.RailGroup>("a folder offers its expander even unloaded");
        rail.Items[1].Should().BeOfType<SuppliedNavigationRail.RailLink>();
        var group = (SuppliedNavigationRail.RailGroup)rail.Items[0];
        group.Folder.Should().NotBeNull();
        group.Href.Should().Be("/Docs/Chapter", "the folder's heading still opens its page");
        group.Items.Should().BeEmpty("its children load on demand — and it is never its own child");

        var rendered = SuppliedNavigationRail.Render(rail);
        rendered.Areas.Should().HaveCount(3, "the heading link plus one area per entry");
        var items = SuppliedNavigationRail.RenderItems(rail.Items);
        items.Areas.Should().HaveCount(2, "a folder opened on demand draws each of its lines once");
    }
}
