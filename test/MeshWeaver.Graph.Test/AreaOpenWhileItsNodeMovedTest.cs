using System;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A view that is open while its node moves never navigates, so nothing follows the redirect for it:
/// it stays bound to the old address, where the <c>Redirect</c> tombstone now answers. The tombstone
/// serves only its own page, so the open view read "This section could not be displayed" for a move
/// that had succeeded. It hands such an area to its target instead (<see cref="RedirectNodeType"/>).
/// </summary>
public class AreaOpenWhileItsNodeMovedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string FormType = "Form";
    private const string FormArea = "Compose";
    private const string FormText = "own content of the form";

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).AddMeshNodes(new MeshNode(FormType)
        {
            Name = FormType,
            NodeType = MeshNode.NodeTypePath,
            Content = new NodeTypeDefinition(),
            HubConfiguration = config => config.AddLayout(layout => layout
                .WithView(FormArea, (_, _) => Observable.Return<UiControl?>(Controls.Markdown(FormText)))),
        });

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration) =>
        base.ConfigureClient(configuration).AddLayoutClient();

    private static string NewId(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private static MeshNode Form(string id) =>
        new(id, TestPartition) { Name = id, NodeType = FormType, State = MeshNodeState.Active };

    private static MeshNode Tombstone(string id, string target) => new(id, TestPartition)
    {
        Name = id,
        NodeType = RedirectNodeType.NodeType,
        State = MeshNodeState.Active,
        Content = new NodeRedirect { TargetPath = target },
    };

    private Task<MeshNode> Create(MeshNode node) =>
        NodeFactory.CreateNode(node).Should().Within(TestTimeouts.WriteConvergence)
            .Emit(cancellationToken: TestContext.Current.CancellationToken);

    /// <summary>
    /// The control a client bound to <paramref name="path"/>'s area is given, with the frame it came in. A
    /// view that asks while the address is empty (after the move, before the tombstone), or while the hub
    /// there restarts, asks again: the errors are the ones the portal's view recovers from.
    /// </summary>
    private IObservable<(UiControl Control, string Frame)> Open(string path, string area = FormArea) => Observable.Defer(() =>
        {
            var client = GetClient();
            return client.GetWorkspace()
                .GetRemoteStream<JsonElement, LayoutAreaReference>(new Address(path), new LayoutAreaReference(area))
                // Both halves come from ONE frame, so the text always belongs to the control beside it.
                .SelectMany(change => ControlIn(change.Value, area, client.JsonSerializerOptions) is { } control
                    ? Observable.Return((Control: control, Frame: change.Value.GetRawText()))
                    : Observable.Empty<(UiControl Control, string Frame)>());
        })
        .RetryWhen(errors => errors.SelectMany(error =>
            AreaErrorClassifier.IsNodeGoneNotFound(error) || AreaErrorClassifier.ShouldRetryArea(error)
                ? Observable.Timer(TimeSpan.FromMilliseconds(200))
                : Observable.Throw<long>(error)));

    /// <summary>The control a frame holds for <paramref name="area"/>, or null while it holds none.</summary>
    private static UiControl? ControlIn(JsonElement frame, string area, JsonSerializerOptions options) =>
        frame.TryGetProperty(LayoutAreaReference.Areas, out var areas)
        && areas.TryGetProperty(JsonSerializer.Serialize(area), out var control)
            ? control.Deserialize<UiControl>(options)
            : null;

    /// <summary>The control is <paramref name="target"/>'s form area.</summary>
    private static bool Mounts(UiControl control, string target) =>
        control is LayoutAreaControl { Reference.Area: FormArea } mounted && mounted.Address.ToString() == target;

    /// <summary>The report itself: the area is open, its node moves, and the viewer gets the target's area.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnOpenArea_FollowsItsNodeToTheNewAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        var (from, to) = (NewId("from"), NewId("to"));
        await Create(Form(from));
        var shown = Open($"{TestPartition}/{from}").Replay();
        using var open = shown.Connect();
        await shown.Where(s => s.Control is MarkdownControl { Markdown: FormText })
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

        await Create(Form(to));
        await NodeFactory.DeleteNode($"{TestPartition}/{from}").Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: ct);
        await Create(Tombstone(from, $"{TestPartition}/{to}"));

        var settled = await shown.Where(s => s.Control is LayoutAreaControl || AreaFrameClassifier.IsAreaNotFound(s.Control))
            .Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: ct);
        Mounts(settled.Control, $"{TestPartition}/{to}").Should()
            .BeTrue("the target's SAME area is mounted, not its landing page and not the not-found frame");
    }

    /// <summary>A target that is written after the tombstone is mounted at its OWN address, never at the
    /// ancestor the resolver falls back to, so the view opens it once it is there.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ATargetThatIsNotThereYet_IsMountedAtItsOwnAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        var (from, to) = (NewId("from"), NewId("late"));
        await Create(Tombstone(from, $"{TestPartition}/{to}"));
        var first = await First($"{TestPartition}/{from}", ct);
        Mounts(first.Control, $"{TestPartition}/{to}").Should().BeTrue();
    }

    /// <summary>A chain is mounted at its END: no tombstone mounts another one.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AChainOfTombstones_IsMountedAtItsEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, b, end) = (NewId("a"), NewId("b"), NewId("end"));
        await Create(Form(end));
        await Create(Tombstone(b, $"{TestPartition}/{end}"));
        await Create(Tombstone(a, $"{TestPartition}/{b}"));
        var first = await First($"{TestPartition}/{a}", ct);
        Mounts(first.Control, $"{TestPartition}/{end}").Should().BeTrue();
    }

    /// <summary>Two tombstones naming each other must not mount each other without end.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TombstonesNamingEachOther_ShowTheMovedPage()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, b) = (NewId("a"), NewId("b"));
        await Create(Tombstone(a, $"{TestPartition}/{b}"));
        await Create(Tombstone(b, $"{TestPartition}/{a}"));
        await ShowsTheMovedPage(Open($"{TestPartition}/{a}"), $"{TestPartition}/{b}", ct);
    }

    /// <summary>A SETTLED answer: a mount, the tombstone's own page, or the not-found frame. Anything else
    /// (a progress control) is still on its way to one of them, so every wait below passes it over.</summary>
    private static bool IsSettled(UiControl control) =>
        control is LayoutAreaControl or StackControl || AreaFrameClassifier.IsAreaNotFound(control);

    /// <summary>The first settled answer of the area.</summary>
    private Task<(UiControl Control, string Frame)> First(string path, System.Threading.CancellationToken ct) =>
        Open(path).Where(s => IsSettled(s.Control))
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

    /// <summary>The tombstone's own page: a container naming where the content went. The page fills in steps,
    /// so this waits for the name; a mount or the not-found frame fails at once.</summary>
    private static async Task ShowsTheMovedPage(
        IObservable<(UiControl Control, string Frame)> area, string target, System.Threading.CancellationToken ct)
    {
        var shown = await area
            .Where(s => IsSettled(s.Control)
                        && (s.Control is not StackControl || s.Frame.Contains(target, StringComparison.Ordinal)))
            .Should().Within(TestTimeouts.Convergence).Emit(because: "the page names where the content went", cancellationToken: ct);
        shown.Control.Should().BeOfType<StackControl>();
    }

    /// <summary>The tombstone's own page stays its own, also when the target could serve it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheTombstonesOwnPage_IsNotHandedOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (from, to) = (NewId("from"), NewId("to"));
        await Create(Form(to));
        await Create(Tombstone(from, $"{TestPartition}/{to}"));
        await ShowsTheMovedPage(
            Open($"{TestPartition}/{from}", MeshNodeLayoutAreas.OverviewArea), $"{TestPartition}/{to}", ct);
    }
}
