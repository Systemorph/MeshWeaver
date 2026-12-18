using System.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver.Plugins#7328 — a markdown page's left index and the page scroll independently, on
/// every page that has an index (the course shell did it first, MeshWeaver.Plugins#4730).
///
/// <para><b>What it was.</b> <see cref="MarkdownOverviewLayoutArea"/> built its index splitter at
/// CONTENT height (<c>height: auto; flex: 1 0 auto</c>). The splitter grew to the page's full
/// length, nothing inside it could scroll, and the portal's body scrolled the whole splitter — so
/// the index left the screen as soon as the reader scrolled the text.</para>
///
/// <para><b>What it is.</b> The splitter fills its container and carries the shell's
/// <c>shell-splitter</c> class, which gives each pane a definite height and its own scroller
/// (standard-page-layout.css) — the same idiom as the NodeType shell. Pinned here as rendered:
/// through the layout stream, the way the client receives it.</para>
///
/// <para>Negative control, run before this file was committed: against the content-height splitter
/// the class is null and the skin carries no height, and both assertions fail.</para>
/// </summary>
public class MarkdownIndexScrollsOnItsOwnTest(ITestOutputHelper output) : HubTestBase(output)
{
    private const string PageWithIndex = nameof(PageWithIndex);

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .WithRoutes(r => r.RouteAddress(ClientType, (_, d) => d.Package()))
            .AddLayout(layout => layout.WithView(PageWithIndex, (host, _) =>
                MarkdownOverviewLayoutArea.BuildWithSubNodeNav(host,
                    Controls.Markdown("# A long page"),
                    new NodeNavigation("Docs",
                    [
                        new NodeNavigationEntry("A", "Docs/A", IsCurrent: true),
                        new NodeNavigationEntry("B", "Docs/B"),
                    ]))));

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient(d => d);

    [HubFact]
    public async Task TheIndexSplitter_FillsItsContainer_SoEachPaneScrollsOnItsOwn()
    {
        var reference = new LayoutAreaReference(PageWithIndex);
        var stream = GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(CreateHostAddress(), reference);
        var control = await stream.GetControlStream(PageWithIndex)
            .Should().Within(10.Seconds()).Match(x => x is SplitterControl { Areas.Count: 2 },
                "the page is the index beside the content",
                cancellationToken: TestContext.Current.CancellationToken);

        var splitter = control.Should().BeOfType<SplitterControl>().Subject;
        Output.WriteLine($"class={splitter.Class} style={splitter.Style}");
        splitter.Class.Should().Be("shell-splitter",
            "the shell's rule gives each pane a definite height and its own scroller (#7328)");
        var skin = (splitter.Skins ?? []).OfType<SplitterSkin>().Should()
            .ContainSingle("a splitter carries its orientation skin").Subject;
        skin.Height?.ToString().Should().Be("100%",
            "the splitter fills its container; at content height the whole page scrolled with the index");
        splitter.Areas[0].Class.Should().Be(MarkdownOverviewLayoutArea.NavigationPaneClass,
            "the index pane keeps the rail marker the shell's collapse button reads");
    }
}
