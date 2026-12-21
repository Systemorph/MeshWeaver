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
    public async Task A_read_posted_outside_two_renders_of_one_area_does_not_stop_the_skip()
    {
        // Guard for the read-between rule (#9501): a read queued BEFORE the first render or AFTER the second is
        // not sandwiched by two renders of the area, so the older render is still skipped - the flood
        // protection of #5532 is not given up for readers elsewhere in the queue.
        var host = await RenderProbeAreaAsync();
        var renders = 0;

        await PostInOneTurn(host, () =>
        {
            host.Update(LayoutAreaReference.Data, coll => coll);
            host.UpdateArea(new RenderingContext(Flooded), CountedView("first", () => Interlocked.Increment(ref renders)));
            host.UpdateArea(new RenderingContext(Flooded), CountedView("second", () => Interlocked.Increment(ref renders)));
            host.Update(LayoutAreaReference.Data, coll => coll);
        });

        await areaStream!.GetControlStream($"{Flooded}/Child")
            .Should().Within(10.Seconds()).Match(c => c is HtmlControl { Data: "second" },
                cancellationToken: TestContext.Current.CancellationToken);
        Volatile.Read(ref renders).Should().Be(1, "no read was queued between the two renders, so the first is superseded");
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

    // A view whose render THROWS on the stream's turn: its nested generator is invoked synchronously
    // while the area renders, and throws before returning an observable.
    private static UiControl ThrowingView()
        => Controls.Stack.WithView(
            (ViewStream<UiControl>)((_, _, _) => throw new InvalidOperationException("render fails")),
            "Child");

    [HubFact]
    public async Task A_refused_newest_render_does_not_suppress_the_admitted_ones()
    {
        // #8774 follow-up: the newest render was counted as superseding at POST time, so when the
        // hub REFUSED its post (here the per-hub storm breaker, which drops one stream's writes above
        // 2,000/s — exactly the flood #5532 is about) every admitted older render skipped itself in
        // favour of a write that never ran, and the area stayed empty. Only an admitted write may
        // supersede: the newest ADMITTED view lands, and it is the only one rendered.
        // Plain views, no nested child: once the breaker trips it drops EVERY write of this stream
        // for its cooldown, a nested child's own render included, so only the area itself can be read.
        var host = await RenderProbeAreaAsync();
        const int posted = 6000;

        await PostInOneTurn(host, () =>
        {
            for (var i = 0; i < posted; i++)
                host.UpdateArea(new RenderingContext(Flooded), Controls.Html($"v{i}"));
        });

        var shown = await areaStream!.GetControlStream(Flooded)
            .Should().Within(10.Seconds()).Match(c => c is HtmlControl,
                cancellationToken: TestContext.Current.CancellationToken);
        var index = int.Parse(((HtmlControl)shown!).Data!.ToString()![1..]);
        index.Should().BeLessThan(posted - 1,
            "the storm breaker must have refused the newest posts, or this test exercised nothing");
        index.Should().BeGreaterThan(0, "the newest ADMITTED view lands, not the first one");
    }

    [HubFact]
    public async Task A_read_queued_between_two_renders_of_one_area_sees_a_rendered_view()
    {
        // #9501: render #1 is skipped because render #2 was admitted behind it, and a read queued
        // BETWEEN the two ran on a stream where the area had no view at all (the Store coupon live
        // test: "The live coupon field did not expose its rendered binding"). Before #8774 that read
        // saw view #1. All three posts are made inside ONE turn, so the queue order is deterministic:
        // render #1, the read, render #2.
        var host = await RenderProbeAreaAsync();
        var read = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await PostInOneTurn(host, () =>
        {
            host.UpdateArea(new RenderingContext(Flooded), Controls.Html("first"));
            host.Update(LayoutAreaReference.Data, data =>
            {
                read.TrySetResult(host.GetControl(Flooded));
                return data;
            });
            host.UpdateArea(new RenderingContext(Flooded), Controls.Html("second"));
        });

        var seen = await read.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        seen.Should().NotBeNull(
            "a read queued between two renders of one area must see a rendered view of the area, "
            + "not an area with no view at all (#9501)");

        // The newest view still lands, at its own position after the read (#5532 / #8774).
        await areaStream!.GetControlStream(Flooded)
            .Should().Within(10.Seconds()).Match(c => c is HtmlControl { Data: "second" },
                cancellationToken: TestContext.Current.CancellationToken);
    }

    [HubFact]
    public async Task A_render_posted_by_a_second_producer_while_a_read_is_posted_is_seen_by_the_read()
    {
        // #9501 review: two producers. While producer B is inside host.Update (its read begun, not yet posted),
        // producer A posts the area's FIRST render; B's read is queued behind it, then A's newer render behind the
        // read. Queue order [first render, read, newer render] - the read must see a view. The seam runs A's post
        // on B's thread at exactly that point; the host orders nothing by thread, so this is the interleaving a
        // second thread produces.
        var host = await RenderProbeAreaAsync();
        var read = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await PostInOneTurn(host, () =>
        {
            host.BeforeReadPostedForTest = () =>
                host.UpdateArea(new RenderingContext(Flooded), Controls.Html("first"));
            try
            {
                host.Update(LayoutAreaReference.Data, data =>
                {
                    read.TrySetResult(host.GetControl(Flooded));
                    return data;
                });
            }
            finally
            {
                host.BeforeReadPostedForTest = null;
            }
            host.UpdateArea(new RenderingContext(Flooded), Controls.Html("second"));
        });

        var seen = await read.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        seen.Should().NotBeNull(
            "a render queued ahead of the read by a second producer must not be skipped for one queued behind it (#9501)");
        await areaStream!.GetControlStream(Flooded)
            .Should().Within(10.Seconds()).Match(c => c is HtmlControl { Data: "second" },
                cancellationToken: TestContext.Current.CancellationToken);
    }

    [HubFact]
    public async Task A_newest_render_that_throws_after_a_read_queued_between_keeps_the_older_view()
    {
        // #9501: with a read queued between two renders the older render RUNS (it is not skipped), so nothing is held
        // as a fallback. When the newest render then throws, the view the read saw must stay on the area - the same
        // outcome as a view that rendered earlier (A_newest_render_that_throws_never_regresses_below_a_view_already_rendered).
        var host = await RenderProbeAreaAsync();
        var read = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await PostInOneTurn(host, () =>
        {
            host.UpdateArea(new RenderingContext(Flooded), Controls.Html("older"));
            host.Update(LayoutAreaReference.Data, data =>
            {
                read.TrySetResult(host.GetControl(Flooded));
                return data;
            });
            host.UpdateArea(new RenderingContext(Flooded), ThrowingView());
        });

        var seen = await read.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        seen.Should().NotBeNull("the read queued between the two renders sees the older view (#9501)");
        // A marker write queued behind the throwing render: once it lands, the render has run.
        await PostInOneTurn(host, () => host.UpdateData("after", "done"));
        await host.GetDataStream<string>("after")
            .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);

        var shown = await areaStream!.GetControlStream(Flooded)
            .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        shown.Should().BeOfType<HtmlControl>().Which.Data.Should().Be("older");
    }

    [HubFact]
    public async Task A_newest_render_that_throws_falls_back_to_the_view_it_superseded()
    {
        // Before #8774 the older render ran and stayed on screen when the newer one threw. With the
        // supersede skip the older render is skipped, so the throwing render falls back to it.
        var host = await RenderProbeAreaAsync();
        var renders = 0;

        await PostInOneTurn(host, () =>
        {
            host.UpdateArea(new RenderingContext(Flooded), CountedView("older", () => Interlocked.Increment(ref renders)));
            host.UpdateArea(new RenderingContext(Flooded), ThrowingView());
        });

        await areaStream!.GetControlStream($"{Flooded}/Child")
            .Should().Within(10.Seconds()).Match(c => c is HtmlControl { Data: "older" },
                cancellationToken: TestContext.Current.CancellationToken);
        Volatile.Read(ref renders).Should().Be(1, "the superseded view is rendered once, as the fallback");
    }

    [HubFact]
    public async Task A_newest_render_that_throws_never_regresses_below_a_view_already_rendered()
    {
        // A view that already rendered stays when a later render throws and nothing newer was skipped
        // — no fallback to an older view, the store simply keeps what it had (the pre-#8774 outcome).
        var host = await RenderProbeAreaAsync();
        var renders = 0;

        await PostInOneTurn(host, () =>
            host.UpdateArea(new RenderingContext(Flooded), CountedView("rendered", () => Interlocked.Increment(ref renders))));
        await areaStream!.GetControlStream($"{Flooded}/Child")
            .Should().Within(10.Seconds()).Match(c => c is HtmlControl { Data: "rendered" },
                cancellationToken: TestContext.Current.CancellationToken);

        await PostInOneTurn(host, () => host.UpdateArea(new RenderingContext(Flooded), ThrowingView()));
        // A marker write queued behind the throwing render: once it lands, the render has run.
        await PostInOneTurn(host, () => host.UpdateData("after", "done"));
        await host.GetDataStream<string>("after")
            .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);

        var child = await areaStream!.GetControlStream($"{Flooded}/Child")
            .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        child.Should().BeOfType<HtmlControl>().Which.Data.Should().Be("rendered");
        Volatile.Read(ref renders).Should().Be(1);
    }
}
