using System;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Fixture;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataGrid;
using MeshWeaver.Layout.Views;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// <b>#10504 for the feeds that show their own texts</b>: <c>BindMarkdown</c>, <c>BindGrid</c> and the
/// <c>$Data</c> area. After the read gave up on an unreachable owner they kept their failure text until
/// the page was reloaded.
/// </summary>
public class ABoundTextOrGridThatGaveUpIsOpenedAgainTest : HubTestBase
{
    private const string Text = nameof(Text);
    private const string Grid = nameof(Grid);
    private const string TextData = nameof(TextData);
    private const string GridData = nameof(GridData);
    private const string SelfData = "dataView_self";
    private const string Failed = "it failed";
    private const string Reconnecting = "reconnecting";

    /// <summary>A grid row.</summary>
    public record Row(string Name);

    private int opens;

    /// <summary>What the first open delivers before it gives up; none by default.</summary>
    private string[] shownFirst = [];

    /// <summary>What the first open fails with.</summary>
    private Exception fault = new SyncStreamOwnerRefusedException("stream-1", "owner/path",
        "Stream stream-1: giving up on owner owner/path — the ROUTE to it refused 17 re-subscribes");

    /// <summary>What every later open delivers; the test decides when.</summary>
    private readonly ReplaySubject<string> answer = new(1);

    public ABoundTextOrGridThatGaveUpIsOpenedAgainTest(ITestOutputHelper output) : base(output)
        => Services.AddSingleton(new AreaReadReopenOptions(TimeSpan.FromMilliseconds(500)) { Random = () => 0 });

    private IObservable<string> Read() => Observable.Defer(() => Interlocked.Increment(ref opens) == 1
        ? Observable.Timer(TimeSpan.FromMilliseconds(200)).SelectMany(_ => shownFirst)
            .Concat(Observable.Throw<string>(fault))
        : answer);

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .WithRoutes(r => r.RouteAddress(ClientType, (_, d) => d.Package()))
            .AddData(data => data.WithDefaultDataReference(_ => Read().Select(object? (name) => new Row(name))))
            .AddLayout(layout => layout
                .WithView(Text, (LayoutAreaHost _, RenderingContext _) => Observable.Return<UiControl?>(
                    Read().BindMarkdown(TextData, "loading", _ => Failed)))
                .WithView(Grid, (LayoutAreaHost _, RenderingContext _) => Observable.Return<UiControl?>(
                    Read().Select(name => new[] { new Row(name) }.AsEnumerable())
                        .BindGrid(GridData, "no rows", _ => Failed))));

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient(d => d);

    /// <summary>The raw text of each slot, from the first value on.</summary>
    private Func<string, IObservable<string>> Open(string area)
    {
        var stream = GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            CreateHostAddress(), new LayoutAreaReference(area));
        return id =>
        {
            var texts = stream
                .GetDataStream<JsonElement>(new JsonPointerReference(LayoutAreaReference.GetDataPointer(id)))
                .Where(value => value.ValueKind != JsonValueKind.Undefined)
                .Select(value => value.GetRawText())
                .Replay();
            texts.Connect();
            return texts;
        };
    }

    /// <summary>The slot that shows the content, and the slot that shows a text in its place.</summary>
    public static TheoryData<string, string, string> Areas => new()
    {
        { Text, TextData, TextData },
        { Grid, GridData, DataGridBinding.EmptyId(GridData) },
        { DataPathViews.DataAreaName, SelfData, SelfData }
    };

    [Theory]
    [MemberData(nameof(Areas))]
    public async Task WithNothingToShow_ItSaysReconnecting_AndTheContentFollows(string area, string content, string notice)
    {
        var slots = Open(area);
        var contents = slots(content);

        await slots(notice).Should().Within(10.Seconds()).Match(t => t.Contains(Reconnecting));
        answer.OnNext("fresh");

        await contents.Should().Within(10.Seconds()).Match(t => t.Contains("fresh"));
        Volatile.Read(ref opens).Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(Areas))]
    public async Task ContentThatIsShown_Stays_UntilTheNewContentArrives(string area, string content, string notice)
    {
        shownFirst = ["earlier"];
        var slots = Open(area);
        var contents = slots(content);
        var notices = slots(notice);

        await contents.Should().Within(10.Seconds()).Match(t => t.Contains("earlier"));
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).Select(_ => Volatile.Read(ref opens))
            .Should().Within(10.Seconds()).Match(n => n == 2);
        answer.OnNext("fresh");
        await contents.Should().Within(10.Seconds()).Match(t => t.Contains("fresh"));

        var between = await contents.SkipWhile(t => !t.Contains("earlier")).TakeUntil(t => t.Contains("fresh")).ToList()
            .Await(TestContext.Current.CancellationToken);
        between.Should().OnlyContain(t => t.Contains("earlier") || t.Contains("fresh"),
            "what is shown stays, and the loading text is not written over it");
        var said = await notices.TakeUntil(Observable.Timer(TimeSpan.FromMilliseconds(200))).ToList()
            .Await(TestContext.Current.CancellationToken);
        said.Should().NotContain(t => t.Contains(Reconnecting) || t.Contains(Failed));
    }

    [Theory]
    [MemberData(nameof(Areas))]
    public async Task AnOrdinaryFault_ShowsTheFailure_AndIsNotOpenedAgain(string area, string content, string notice)
    {
        fault = new InvalidOperationException(Failed);
        await Open(area)(notice).Should().Within(10.Seconds()).Match(t => t.Contains(Failed), $"{content} cannot be read");
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Volatile.Read(ref opens).Should().Be(1);
    }
}
