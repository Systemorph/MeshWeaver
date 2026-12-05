using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// MeshWeaver#5532 (2026-12-04/05 recurrence): one layout area re-emitted its view faster than its
/// stream applied renders, and every emission queued a FULL render through
/// <see cref="LayoutAreaHost.UpdateArea"/> — 112,392 and 277,474 writes on one <c>sync/</c> hub of
/// memex-cloud, which tripped the action-block breaker. A queued render of an area is replaced
/// wholesale by any newer render of the SAME area, so the stale ones are now skipped: only the newest
/// view is rendered, at its own position in the queue.
///
/// <para>The flood is reproduced deterministically the way the backlog test does it: a stream turn
/// that posts many writes, none of which can start until that turn ends. Each rendered view carries a
/// nested observable child, so a render is COUNTABLE — it subscribes that child once.</para>
/// </summary>
public class AreaRenderSupersedeTest(ITestOutputHelper output) : HubTestBase(output)
{
    private const string ProbeView = nameof(ProbeView);
    private const string Flooded = nameof(Flooded);

    // Instance, never static (NoStaticState.md): the REAL host of this test's render pass.
    private readonly ReplaySubject<LayoutAreaHost> renderedHost = new(1);

    // Held so the area stream (and with it the LayoutAreaHost) stays rooted for the test's duration.
    private ISynchronizationStream<EntityStore>? areaStream;

    private UiControl RenderProbe(LayoutAreaHost host, RenderingContext ctx)
    {
        renderedHost.OnNext(host);
        return Controls.Html("probe");
    }

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .AddLayout(layout => layout.WithView(ProbeView, RenderProbe));

    private async Task<LayoutAreaHost> RenderProbeAreaAsync()
    {
        areaStream = GetHost().GetWorkspace().GetStream(new LayoutAreaReference(ProbeView));
        await areaStream!.GetControlStream(ProbeView)
            .Should().Within(10.Seconds()).Match(c => c is not null,
                cancellationToken: TestContext.Current.CancellationToken);
        return await renderedHost.Should().Within(10.Seconds())
            .Emit(cancellationToken: TestContext.Current.CancellationToken);
    }

    // A view whose render is observable: rendering it subscribes its child exactly once.
    private static UiControl CountedView(string text, Action rendered)
        => Controls.Stack.WithView(
            Observable.Defer(() =>
            {
                rendered();
                return Observable.Return<UiControl>(Controls.Html(text));
            }),
            "Child");

    // Runs `post` inside ONE turn of the area's stream, so nothing it posts can start before it ends.
    private static async Task PostInOneTurn(LayoutAreaHost host, Action post)
    {
        var done = new AsyncSubject<Unit>();
        host.Stream.Update(
            _ =>
            {
                post();
                return null;
            },
            ex => done.OnError(ex),
            () => { done.OnNext(Unit.Default); done.OnCompleted(); });
        await done.Should().Within(10.Seconds())
            .Emit("the turn that posts the writes completes", TestContext.Current.CancellationToken);
    }

    [HubFact]
    public async Task A_flood_of_renders_of_one_area_renders_only_the_newest_view()
    {
        var host = await RenderProbeAreaAsync();
        const int posted = 500;
        var renders = 0;

        await PostInOneTurn(host, () =>
        {
            for (var i = 0; i < posted; i++)
                host.UpdateArea(new RenderingContext(Flooded), CountedView($"v{i}", () => Interlocked.Increment(ref renders)));
        });

        var child = await areaStream!.GetControlStream($"{Flooded}/Child")
            .Should().Within(10.Seconds()).Match(c => c is HtmlControl { Data: "v499" },
                cancellationToken: TestContext.Current.CancellationToken);
        child.Should().BeOfType<HtmlControl>().Which.Data.Should().Be("v499", "the newest view always lands");

        Volatile.Read(ref renders).Should().Be(1,
            "{0} renders of ONE area were queued behind one turn; each newer one replaces the older wholesale, "
            + "so only the newest may render (#5532: 277,474 queued renders on one sync hub)", posted);
    }

    [HubFact]
    public async Task Renders_of_different_areas_are_never_superseded_by_each_other()
    {
        // Negative control: the skip is keyed by AREA — ten areas written in one turn all render.
        var host = await RenderProbeAreaAsync();
        var renders = 0;

        await PostInOneTurn(host, () =>
        {
            for (var i = 0; i < 10; i++)
                host.UpdateArea(new RenderingContext($"{Flooded}{i}"), CountedView($"a{i}", () => Interlocked.Increment(ref renders)));
        });

        for (var i = 0; i < 10; i++)
        {
            var expected = $"a{i}";
            await areaStream!.GetControlStream($"{Flooded}{i}/Child")
                .Should().Within(10.Seconds()).Match(c => c is HtmlControl h && Equals(h.Data, expected),
                    cancellationToken: TestContext.Current.CancellationToken);
        }
        Volatile.Read(ref renders).Should().Be(10, "every area had exactly one render queued");
    }

    [HubFact]
    public async Task A_skipped_render_keeps_the_writes_queued_around_it_in_order()
    {
        // Data-before-control: a data write queued between two renders of one area still lands, and
        // the newest render lands AFTER it (it keeps its own queue position).
        var host = await RenderProbeAreaAsync();
        var renders = 0;

        await PostInOneTurn(host, () =>
        {
            host.UpdateArea(new RenderingContext(Flooded), CountedView("first", () => Interlocked.Increment(ref renders)));
            host.UpdateData("between", "seeded");
            host.UpdateArea(new RenderingContext(Flooded), CountedView("second", () => Interlocked.Increment(ref renders)));
        });

        await areaStream!.GetControlStream($"{Flooded}/Child")
            .Should().Within(10.Seconds()).Match(c => c is HtmlControl { Data: "second" },
                cancellationToken: TestContext.Current.CancellationToken);
        var data = await host.GetDataStream<string>("between")
            .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        data.Should().Be("seeded");
        Volatile.Read(ref renders).Should().Be(1, "the first render was superseded by the second");
    }
}
