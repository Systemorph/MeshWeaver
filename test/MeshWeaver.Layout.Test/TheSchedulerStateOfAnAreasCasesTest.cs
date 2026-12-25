using System;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// The scheduler state the cases of a <c>Tests</c> area run in. Called while the area is built, or handed to a pool's
/// <c>Invoke</c> (a <c>MeshFact</c>), a case runs inside an active Rx current-thread trampoline: Rx opens one around
/// every subscription. There the parameterless <c>ToObservable()</c> only queues, so a case that reads its answer right
/// after <c>Subscribe</c> gets none. A pool's <c>InvokeBlocking</c> (<c>MeshTestCase.Of</c>) runs outside one.
/// <c>.github/scripts/run-node-tests.py</c> runs every case in the stricter state; this test pins that it is a real one.
/// </summary>
public class TheSchedulerStateOfAnAreasCasesTest(ITestOutputHelper output) : HubTestBase(output)
{
    private const string Inline = nameof(Inline);
    private const string Pooled = nameof(Pooled);
    private const string Bounded = nameof(Bounded);
    private const string Blocking = nameof(Blocking);

    private static string State()
    {
        var answers = 0;
        using (new[] { 1, 2 }.ToObservable().Subscribe(_ => answers++))
            return $"inside={!CurrentThreadScheduler.IsScheduleRequired} answers={answers}";
    }

    private static IObservable<UiControl?> InlineArea(LayoutAreaHost host, RenderingContext context)
    {
        var state = State();
        return Observable.Return<UiControl?>(Controls.Html(state));
    }

    private static IObservable<UiControl?> PooledArea(LayoutAreaHost host, RenderingContext context) =>
        IoPool.Unbounded.Invoke(_ => Task.FromResult(State())).Select(state => (UiControl?)Controls.Html(state));

    private static IObservable<UiControl?> BoundedArea(LayoutAreaHost host, RenderingContext context) =>
        new IoPool(4).Invoke(_ => Task.FromResult(State())).Select(state => (UiControl?)Controls.Html(state));

    private static IObservable<UiControl?> BlockingArea(LayoutAreaHost host, RenderingContext context) =>
        new IoPool(4).InvokeBlocking(_ => State()).Select(state => (UiControl?)Controls.Html(state));

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration) =>
        base.ConfigureHost(configuration).AddLayout(layout => layout.WithView(Inline, InlineArea).WithView(Pooled, PooledArea).WithView(Bounded, BoundedArea).WithView(Blocking, BlockingArea));

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration) =>
        base.ConfigureClient(configuration).AddLayoutClient();

    [Theory(Timeout = 60_000)]
    [InlineData(Inline, "inside=True answers=0")]
    [InlineData(Pooled, "inside=True answers=0")]
    [InlineData(Bounded, "inside=True answers=0")]
    [InlineData(Blocking, "inside=False answers=2")]
    public async Task TheStateACaseOfThisAreaRunsIn(string area, string expected)
    {
        var stream = GetClient().GetWorkspace().GetRemoteStream<System.Text.Json.JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(area));
        var control = await stream.GetControlStream(area).Should().Within(10.Seconds())
            .Match(c => c is HtmlControl, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(expected, Assert.IsType<HtmlControl>(control).Data);
    }
}
