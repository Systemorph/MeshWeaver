using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Fixture;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// <b>#10488: an area whose read gave up on an unreachable owner comes back by itself.</b> The read
/// ends after about 8 s without a route to the owner
/// (<see cref="SyncStreamOwnerRefusedException"/>). The condition passes, but the area had ended its
/// render with an error frame, and the viewer's own area stream was healthy, so nothing asked again:
/// the page kept the error until it was reloaded.
/// </summary>
public class AReadThatGaveUpIsOpenedAgainTest : HubTestBase
{
    private const string TopLevel = nameof(TopLevel);
    private const string Nested = nameof(Nested);
    private const string NestedStream = nameof(NestedStream);
    private const string Feed = nameof(Feed);
    private const string Broken = nameof(Broken);
    private const string Inner = nameof(Inner);

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    private static readonly IObservable<UiControl?> Content =
        Observable.Return<UiControl?>(new MarkdownControl("content"));

    /// <summary>Who each open of an area's read ran as, in order.</summary>
    private readonly ConcurrentQueue<(string Area, string? Viewer)> opens = new();

    public AReadThatGaveUpIsOpenedAgainTest(ITestOutputHelper output) : base(output)
        => Services.AddSingleton(new AreaReadReopenOptions(Interval)
        {
            Random = () =>
            {
                System.Threading.Interlocked.Increment(ref randomParts);
                return 0.5;
            }
        });

    /// <summary>How many waits asked for a random part.</summary>
    private int randomParts;

    /// <summary>The refusal of a healthy reader whose answers do not arrive; its text names no shutdown.</summary>
    private static Exception GaveUp() => new SyncStreamOwnerRefusedException("stream-1", "owner/path",
        "Stream stream-1: giving up on owner owner/path — the ROUTE to it refused 17 re-subscribes");

    /// <summary>
    /// Delivers the content on every open; the first open then gives up. The node did NOT change in
    /// between, so the content that comes back equals the last one shown.
    /// </summary>
    private IObservable<UiControl?> Read(LayoutAreaHost host, string area, Func<Exception> fault)
    {
        opens.Enqueue((area, host.Hub.ServiceProvider.GetRequiredService<AccessService>().Context?.ObjectId));
        return opens.Count(o => o.Area == area) == 1
            ? Content.Concat(Observable.Throw<UiControl?>(fault()))
            : Content;
    }

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .WithRoutes(r => r.RouteAddress(ClientType, (_, d) => d.Package()))
            .AddLayout(layout => layout
                .WithView(TopLevel, (LayoutAreaHost host, RenderingContext _) => Read(host, TopLevel, GaveUp))
                .WithView(Nested, (LayoutAreaHost _, RenderingContext _) => Observable.Return<UiControl?>(
                    Controls.Stack.WithView((host, _) => Read(host, Nested, GaveUp), Inner)))
                .WithView(NestedStream, (LayoutAreaHost host, RenderingContext _) => Observable.Return<UiControl?>(
                    Controls.Stack.WithView(Observable.Defer(() => Read(host, NestedStream, GaveUp)), Inner)))
                .WithView(Feed, (LayoutAreaHost host, RenderingContext _) =>
                {
                    host.SubscribeToDataStream("feed", Observable.Timer(TimeSpan.FromMilliseconds(300))
                        .SelectMany(_ => Observable.Throw<string>(GaveUp())));
                    return Content;
                })
                .WithView(Broken, (LayoutAreaHost host, RenderingContext _)
                    => Read(host, Broken, () => new InvalidOperationException("an ordinary defect"))));

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient(d => d);

    private ISynchronizationStream<JsonElement> Open(string area)
        => GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(area));

    private static bool Shows(object? control, string text) =>
        control is MarkdownControl markdown && markdown.Markdown?.ToString() == text;

    [Theory(Timeout = 60_000)]
    [InlineData(TopLevel, TopLevel)]
    [InlineData(Nested, Nested + "/" + Inner)]
    [InlineData(NestedStream, NestedStream + "/" + Inner)]
    public async Task TheAreaIsRenderedAgain_FromAFreshRead(string area, string slot)
    {
        var ct = TestContext.Current.CancellationToken;
        var controls = Open(area).GetControlStream(slot).Replay();
        using var connection = controls.Connect();

        // The frame between the two is any other Markdown: what counts is that the content follows it.
        await controls.SkipWhile(c => c is not MarkdownControl || Shows(c, "content"))
            .Should().Within(10.Seconds()).Match(c => Shows(c, "content"),
                "the read gave up on a temporary condition, so the area must open it again without a reload", ct);
        await controls.Should().Within(10.Seconds()).Match(c => AreaFrameClassifier.IsTransientFrame(c as UiControl),
            "until the read was open again the area said that it was reconnecting", ct);

        var viewers = opens.Where(o => o.Area == area).Select(o => o.Viewer).ToArray();
        Output.WriteLine($"opened as: {string.Join(", ", viewers.Select(v => v ?? "(none)"))}");
        viewers.Should().HaveCount(2);
        viewers[1].Should().Be(viewers[0], "a read that is opened again runs as the same viewer");
        System.Threading.Volatile.Read(ref randomParts).Should().BeGreaterThan(0, "the wait was spread");
    }

    [Theory]
    [InlineData(0.0, 30)]
    [InlineData(0.5, 33)]
    [InlineData(1.0, 36)]
    public void TheWaitIsSpread_AndNeverShorterThanTheMinimum(double random, int seconds)
        => (AreaReadReopenOptions.Default with { Random = () => random }).NextInterval()
            .Should().Be(TimeSpan.FromSeconds(seconds));

    /// <summary>A data feed is not opened again, so its area must not say that it is reconnecting.</summary>
    [HubFact]
    public async Task AFeedThatGaveUp_DoesNotPromiseToReconnect()
    {
        var frame = await Open(Feed).GetControlStream(Feed).Should().Within(10.Seconds())
            .Match(c => c is MarkdownControl && !Shows(c, "content"));
        AreaFrameClassifier.IsTransientFrame(frame as UiControl).Should().BeFalse(
            "nothing opens the feed again, so the reader must see the error");
    }

    [HubFact]
    public async Task AnOrdinaryFault_IsNotOpenedAgain()
    {
        await Open(Broken).GetControlStream(Broken).Should().Within(10.Seconds())
            .Match(c => c is MarkdownControl m && m.Markdown?.ToString()?.Contains("an ordinary defect") == true);
        await Task.Delay(Interval * 4, TestContext.Current.CancellationToken);
        opens.Count(o => o.Area == Broken).Should().Be(1, "only a read that gave up on its owner is opened again");
    }
}
