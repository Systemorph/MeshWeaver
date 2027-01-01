using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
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
/// <b>#10504: a data feed whose read gave up on an unreachable owner comes back by itself.</b> The feed
/// was subscribed once, so the area it fills kept the error frame until the page was reloaded.
/// </summary>
public class AFeedThatGaveUpIsOpenedAgainTest : HubTestBase
{
    private const string NothingYet = nameof(NothingYet);
    private const string HasData = nameof(HasData);
    private const string TwoFeeds = nameof(TwoFeeds);
    private const string Bound = nameof(Bound);
    private const string BoundAtOnce = nameof(BoundAtOnce);
    private const string Ended = nameof(Ended);
    private const string Broken = nameof(Broken);
    private const string Inner = nameof(Inner);
    private const string Content = "content";

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    /// <summary>A record bound by property.</summary>
    public record Row(string Name);

    // Never the area's own name: a host feed is owned under its data id, and a render of the area named
    // like that disposes it.
    private static string DataOf(string feed) => feed + "Data";

    /// <summary>Which feed was opened, as whom, and when, in order.</summary>
    private readonly ConcurrentQueue<(string Feed, string? Viewer, DateTimeOffset At)> opens = new();

    /// <summary>The value a feed delivers once its owner answers again; the test decides when.</summary>
    private readonly ReplaySubject<Row> answer = new(1);

    public AFeedThatGaveUpIsOpenedAgainTest(ITestOutputHelper output) : base(output)
        => Services.AddSingleton(new AreaReadReopenOptions(Interval) { Random = () => 0 });

    private static Exception GaveUp() => new SyncStreamOwnerRefusedException("stream-1", "owner/path",
        "Stream stream-1: giving up on owner owner/path — the ROUTE to it refused 17 re-subscribes");

    /// <summary>A read that delivers <paramref name="first"/>, then gives up; every later open waits for the answer.</summary>
    private IObservable<Row> Read(LayoutAreaHost host, string feed, IObservable<Row> first, Func<Exception> fault)
        => Observable.Defer(() =>
        {
            opens.Enqueue((feed, host.Hub.ServiceProvider.GetRequiredService<AccessService>().Context?.ObjectId,
                DateTimeOffset.UtcNow));
            return opens.Count(o => o.Feed == feed) == 1
                ? first.Concat(Observable.Throw<Row>(fault()))
                : answer;
        });

    private static IObservable<Row> Later(params Row[] rows)
        => Observable.Timer(TimeSpan.FromMilliseconds(200)).SelectMany(_ => rows.ToObservable());

    private static UiControl Page() => new MarkdownControl(Content);

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .WithRoutes(r => r.RouteAddress(ClientType, (_, d) => d.Package()))
            .AddLayout(layout => layout
                .WithView(NothingYet, (LayoutAreaHost host, RenderingContext _) =>
                {
                    host.SubscribeToDataStream(DataOf(NothingYet), Read(host, NothingYet, Later(), GaveUp));
                    return Observable.Return<UiControl?>(Page());
                })
                .WithView(HasData, (LayoutAreaHost host, RenderingContext _) =>
                {
                    host.SubscribeToDataStream(DataOf(HasData), Read(host, HasData, Later(new Row("old")), GaveUp));
                    return Observable.Return<UiControl?>(Page());
                })
                .WithView(TwoFeeds, (LayoutAreaHost host, RenderingContext _) =>
                {
                    // One outage ends both. The second must not take the first one's frame for the control.
                    host.SubscribeToDataStream("one", Read(host, "one", Later(), GaveUp));
                    host.SubscribeToDataStream("two", Read(host, "two", Later(), GaveUp));
                    return Observable.Return<UiControl?>(Page());
                })
                .WithView(Bound, (LayoutAreaHost host, RenderingContext _) => Observable.Return<UiControl?>(
                    Controls.Stack.WithView(
                        Read(host, Bound, Later(), GaveUp).Bind(r => Controls.Text(r.Name), DataOf(Bound)), Inner)))
                .WithView(BoundAtOnce, (LayoutAreaHost host, RenderingContext _) => Observable.Return<UiControl?>(
                    Controls.Stack.WithView(
                        Read(host, BoundAtOnce, Observable.Empty<Row>(), GaveUp)
                            .Bind(r => Controls.Text(r.Name), DataOf(BoundAtOnce)), Inner)))
                .WithView(Ended, (LayoutAreaHost host, RenderingContext _) =>
                {
                    // A stream object that has ended: every subscriber gets the same refusal.
                    var refusal = GaveUp();
                    host.SubscribeToDataStream(DataOf(Ended), Observable.Defer(() =>
                    {
                        opens.Enqueue((Ended, null, DateTimeOffset.UtcNow));
                        return Later().Concat(Observable.Throw<Row>(refusal));
                    }));
                    return Observable.Return<UiControl?>(Page());
                })
                .WithView(Broken, (LayoutAreaHost host, RenderingContext _) =>
                {
                    host.SubscribeToDataStream(DataOf(Broken), Read(host, Broken, Later(),
                        () => new InvalidOperationException("an ordinary defect")));
                    return Observable.Return<UiControl?>(Page());
                }));

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient(d => d);

    private ISynchronizationStream<JsonElement> Open(string area)
        => GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(area));

    private static bool IsPage(object? control)
        => control is MarkdownControl markdown && markdown.Markdown?.ToString() == Content;

    private static bool IsReconnecting(object? control) => AreaFrameClassifier.IsTransientFrame(control as UiControl);

    private static bool IsError(object? control)
        => control is MarkdownControl && !IsPage(control) && !IsReconnecting(control);

    private static async Task DataArrives(ISynchronizationStream<JsonElement> stream, string id, string name)
        => await stream.GetDataStream<JsonElement>(new JsonPointerReference(LayoutAreaReference.GetDataPointer(id)))
            .Should().Within(10.Seconds()).Match(r => r.ValueKind == JsonValueKind.Object
                && r.TryGetProperty("name", out var shown) && shown.GetString() == name);

    private void AssertPacedAndAsTheViewer(string feed)
    {
        var mine = opens.Where(o => o.Feed == feed).ToArray();
        mine.Should().HaveCount(2, "the feed is opened once more, and that open answers");
        mine[1].Viewer.Should().Be(mine[0].Viewer, "a feed that is opened again runs as the same viewer");
        (mine[1].At - mine[0].At).Should().BeGreaterThan(Interval * 0.9, "at most one open per interval");
    }

    [HubFact]
    public async Task WithNothingToShow_ThePageSaysReconnecting_AndComesBackWithTheData()
    {
        var stream = Open(NothingYet);
        var controls = stream.GetControlStream(NothingYet).Replay();
        using var connection = controls.Connect();

        await controls.Should().Within(10.Seconds()).Match(IsReconnecting);
        answer.OnNext(new Row("new"));

        await DataArrives(stream, DataOf(NothingYet), "new");
        await controls.SkipWhile(c => !IsReconnecting(c)).Should().Within(10.Seconds())
            .Match(IsPage, "the frame gives way to the page without a reload");
        AssertPacedAndAsTheViewer(NothingYet);
    }

    [HubFact]
    public async Task DataThatIsShown_Stays_UntilTheNewDataArrives()
    {
        var stream = Open(HasData);
        var frames = new ConcurrentQueue<object?>();
        using var watch = stream.GetControlStream(HasData).Subscribe(frames.Enqueue);

        await DataArrives(stream, DataOf(HasData), "old");
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).Select(_ => opens.Count(o => o.Feed == HasData))
            .Should().Within(10.Seconds()).Match(n => n == 2, "the feed is opened again");
        answer.OnNext(new Row("new"));
        await DataArrives(stream, DataOf(HasData), "new");

        frames.Where(f => f is not null).Should().NotBeEmpty().And.OnlyContain(f => IsPage(f),
            "a page that has data keeps showing it");
        AssertPacedAndAsTheViewer(HasData);
    }

    [HubFact]
    public async Task TwoFeedsOfOneArea_BringThePageBackOnce()
    {
        var stream = Open(TwoFeeds);
        var controls = stream.GetControlStream(TwoFeeds).Replay();
        using var connection = controls.Connect();

        await controls.Should().Within(10.Seconds()).Match(IsReconnecting);
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).Select(_ => opens.Count)
            .Should().Within(10.Seconds()).Match(n => n == 4);
        answer.OnNext(new Row("new"));

        await DataArrives(stream, "one", "new");
        await DataArrives(stream, "two", "new");
        await controls.SkipWhile(c => !IsReconnecting(c)).Should().Within(10.Seconds()).Match(IsPage);
    }

    [HubFact]
    public Task ABoundControl_ComesBackWithTheData() => TheBoundControlComesBack(Bound);

    [HubFact]
    public Task ABoundControlWhoseFeedFaultsDuringTheRender_ComesBackWithTheData() => TheBoundControlComesBack(BoundAtOnce);

    private async Task TheBoundControlComesBack(string area)
    {
        var stream = Open(area);
        var controls = stream.GetControlStream($"{area}/{Inner}").Replay();
        using var connection = controls.Connect();

        await controls.Should().Within(10.Seconds()).Match(IsReconnecting);
        answer.OnNext(new Row("new"));

        await DataArrives(stream, DataOf(area), "new");
        await controls.SkipWhile(c => !IsReconnecting(c)).Should().Within(10.Seconds())
            .Match(c => c is not null and not MarkdownControl, "the bound control replaces the frame");
        AssertPacedAndAsTheViewer(area);
    }

    /// <summary>A stream that has ended can't recover, so the page must not promise it for ever.</summary>
    [HubFact]
    public async Task AFeedOverAnEndedStream_ShowsTheErrorInTheEnd()
    {
        await Open(Ended).GetControlStream(Ended).Should().Within(20.Seconds()).Match(IsError);
        var asked = opens.Count(o => o.Feed == Ended);
        asked.Should().Be(4, "the first open and three replays of the same refusal");
        await Task.Delay(Interval * 3, TestContext.Current.CancellationToken);
        opens.Count(o => o.Feed == Ended).Should().Be(asked, "then nothing asks again");
    }

    [HubFact]
    public async Task AnOrdinaryFault_IsNotOpenedAgain()
    {
        await Open(Broken).GetControlStream(Broken).Should().Within(10.Seconds()).Match(IsError);
        await Task.Delay(Interval * 4, TestContext.Current.CancellationToken);
        opens.Count(o => o.Feed == Broken).Should().Be(1, "only a read that gave up on its owner is opened again");
    }
}
