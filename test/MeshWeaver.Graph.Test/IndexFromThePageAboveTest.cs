using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A page whose own type supplies no index takes the one of the nearest page above that has one
/// (MeshWeaver.Plugins#6800). A course's handbook page was a plain Markdown page: opening it swapped
/// the course index for the default one — entries in another order, everything under "Modules" and
/// "Documents" headings.
/// </summary>
public class IndexFromThePageAboveTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string LessonType = "CourseKit/Lesson";
    private const string Course = "Primer";
    private const string Lesson = "Primer/Lesson1";
    private const string UnderALesson = "Primer/Lesson1/Notes";
    private const string Handbook = "Primer/Handbook";
    private const string HandbookPage = "Primer/Handbook/Company";
    private const string Other = "Elsewhere";
    private const string OtherPage = "Elsewhere/Notes";

    /// <summary>The course index: fixed entries for every page of the course, and nothing elsewhere.</summary>
    private sealed class CourseIndex : INodeNavigationProvider
    {
        public IObservable<NodeNavigation?>? GetNavigation(LayoutAreaHost host)
            => GetNavigation(host, host.Hub.Address.ToString());

        public IObservable<NodeNavigation?>? GetNavigation(LayoutAreaHost host, string pagePath)
            => pagePath.StartsWith(Course + "/", StringComparison.Ordinal)
                ? Observable.Return<NodeNavigation?>(new NodeNavigation("The course",
                    [
                        new NodeNavigationEntry("First lesson", Lesson, pagePath == Lesson),
                        new NodeNavigationEntry("The handbook", Handbook, pagePath == Handbook)
                        {
                            Children = [new NodeNavigationEntry("The company", HandbookPage, pagePath == HandbookPage)],
                        },
                    ]) { TitlePath = Course })
                : null;
    }

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddMeshNodes(
            new MeshNode("Lesson", "CourseKit")
            {
                Name = "Lesson",
                NodeType = MeshNode.NodeTypePath,
                Content = new NodeTypeDefinition { SuppliesIndex = true },
                HubConfiguration = config => config
                    .AddMeshDataSource(s => s.WithContentType<MarkdownContent>())
                    .WithServices(s => s.AddSingleton<INodeNavigationProvider, CourseIndex>()),
            },
            new MeshNode(Course) { NodeType = "Space", Name = "Primer" },
            Page(Lesson, LessonType, 1), Page(UnderALesson), Page(Handbook), Page(HandbookPage),
            // A Space that holds one lesson but is not a course: its supplier declines the page.
            new MeshNode(Other) { NodeType = "Space", Name = "Elsewhere" },
            Page("Elsewhere/Loose", LessonType, 1), Page(OtherPage));

    private static MeshNode Page(string path, string type = "Markdown", int? order = null) => MeshNode.FromPath(path) with
    {
        Name = path.Split('/')[^1],
        NodeType = type,
        Order = order,
        Content = new MarkdownContent { Content = $"# {path}" },
    };

    /// <summary>The rail beside <paramref name="page"/>, read the way a portal draws it: the pane's
    /// control, then the area it embeds.</summary>
    private async Task<IReadOnlyList<UiControl>> Rail(string page, Func<IReadOnlyList<UiControl>, bool> until)
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = GetClient().GetWorkspace();
        var stream = workspace.GetRemoteStream<JsonElement, LayoutAreaReference>(
            new Address(page), new LayoutAreaReference(MeshNodeLayoutAreas.OverviewArea));
        var splitter = (SplitterControl)(await stream.GetControlStream(MeshNodeLayoutAreas.OverviewArea)
            .Should().Within(TestTimeouts.Convergence)
            .Match(c => c is SplitterControl { Areas.Count: 2 }, cancellationToken: ct))!;
        var pane = (LayoutAreaControl)(await stream.GetControlStream(splitter.Areas[0].Area!.ToString()!)
            .Should().Within(TestTimeouts.Convergence)
            .Match(c => c is LayoutAreaControl, "the index comes from another page", cancellationToken: ct))!;
        var supplied = workspace.GetRemoteStream<JsonElement, LayoutAreaReference>(
            new Address(pane.Address!.ToString()!), pane.Reference);
        return (await supplied.TreeSnapshots(pane.Reference.Area!)
            .Should().Within(TestTimeouts.Convergence)
            .Match(t => until(t!.ToList()), cancellationToken: ct))!.ToList();
    }

    [Theory]
    [InlineData(UnderALesson)]
    [InlineData(Handbook)]
    [InlineData(HandbookPage)]
    public async Task EveryPageOfTheCourse_ShowsTheCourseIndex(string page)
    {
        var rail = await Rail(page, t => t.OfType<NavGroupControl>().Any());

        Assert.Equal(["The course", "First lesson"],
            rail.OfType<NavLinkControl>().Select(l => l.Title?.ToString()).Where(t => t != "The company"));
        // One group, the handbook: no "Documents" or "Modules" heading, and open only when the reader is in it.
        var group = Assert.Single(rail.OfType<NavGroupControl>());
        var skin = group.Skins.OfType<NavGroupSkin>().Single();
        Assert.Equal("The handbook", skin.Title?.ToString());
        Assert.Equal(page.StartsWith(Handbook, StringComparison.Ordinal), Is(skin.Expanded));
        Assert.Equal(page == Handbook, Is(skin.IsActive));
    }

    private static bool Is(object? value) => value is true || value is JsonElement { ValueKind: JsonValueKind.True };

    [Fact]
    public async Task WhenTheSupplierDeclines_ThePageKeepsTheDefaultIndex()
    {
        var rail = await Rail(OtherPage,
            t => new[] { "/" + OtherPage, "/Elsewhere/Loose" }.All(url =>
                t.OfType<NavLinkControl>().Any(l => l.Url?.ToString() == url)));

        Assert.True(Is(rail.OfType<NavLinkControl>().Single(l => l.Url?.ToString() == "/" + OtherPage).IsActive),
            "the position marker is the page being read, not the supplier");
    }

    // ── which page supplies it, pure ──────────────────────────────────────────────────────────────

    private static readonly IReadOnlyDictionary<string, bool> Declared = new Dictionary<string, bool>
    {
        [LessonType] = true, ["Markdown"] = false, ["Space"] = false,
    };

    private static MeshNode[] Rows =>
    [
        new MeshNode(Course) { NodeType = "Space" },
        Page("Primer/Lesson2", LessonType, 2), Page(Lesson, LessonType, 1), Page(Handbook), Page(UnderALesson),
        Page(HandbookPage),
    ];

    [Theory]
    [InlineData("Primer/Lesson2/Notes", "Primer/Lesson2")]
    [InlineData(HandbookPage, Lesson)]
    [InlineData(Course, null)]
    public void TheNearestPageAboveSuppliesIt(string page, string? supplier)
        => Assert.Equal((true, supplier), InheritedNodeNavigation.Resolve(page, Rows, Declared));

    [Fact]
    public void ATypeNotLookedUpYet_LeavesItOpen()
        => Assert.Equal((false, null), InheritedNodeNavigation.Resolve(HandbookPage, Rows,
            new Dictionary<string, bool> { ["Markdown"] = false }));

    [Fact]
    public void TheReferenceCarriesThePageAndItsSort()
    {
        var reference = MarkdownOverviewLayoutArea.IndexReference("A/B & C",
            new LayoutAreaReference("Overview") { Id = "?sort=A%3Aname&other=1" });

        Assert.Equal("A/B & C", reference.GetParameterValue(MarkdownOverviewLayoutArea.PageParameter));
        Assert.Equal("A:name", reference.GetParameterValue(DefaultNodeNavigation.SortParameter));
        Assert.False(reference.HasParameter("other"));
    }
}
