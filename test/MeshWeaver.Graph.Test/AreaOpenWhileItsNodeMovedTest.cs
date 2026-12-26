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
    private static readonly string NotFound = AreaFrameClassifier.AreaNotFoundId;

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
    /// The frames a client bound to <paramref name="path"/>'s form area receives. A view that asks while the
    /// address is empty (after the move, before the tombstone) asks again, as a view does.
    /// </summary>
    private IObservable<string> Open(string path, string area = FormArea) => Observable.Defer(() =>
        GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(new Address(path), new LayoutAreaReference(area))
            .Select(change => change.Value.GetRawText()))
        .RetryWhen(errors => errors.SelectMany(error => AreaErrorClassifier.IsNodeGoneNotFound(error)
            ? Observable.Timer(TimeSpan.FromMilliseconds(200))
            : Observable.Throw<long>(error)));

    private static bool Mounts(string frame, string target) =>
        frame.Contains(nameof(LayoutAreaControl), StringComparison.Ordinal)
        && frame.Contains(target, StringComparison.Ordinal);

    /// <summary>The report itself: the area is open, its node moves, and the viewer gets the target's area.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnOpenArea_FollowsItsNodeToTheNewAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        var (from, to) = (NewId("from"), NewId("to"));
        await Create(Form(from));
        var frames = Open($"{TestPartition}/{from}").Replay();
        using var open = frames.Connect();
        await frames.Where(f => f.Contains(FormText, StringComparison.Ordinal))
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

        await Create(Form(to));
        await NodeFactory.DeleteNode($"{TestPartition}/{from}").Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: ct);
        await Create(Tombstone(from, $"{TestPartition}/{to}"));

        var settled = await frames.Where(f => Mounts(f, $"{TestPartition}/{to}") || f.Contains(NotFound, StringComparison.Ordinal))
            .Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: ct);
        settled.Should().NotContain(NotFound);
        settled.Should().Contain(FormArea, "the target's SAME area is mounted, not its landing page");
    }

    /// <summary>A target that is written after the tombstone is mounted at its OWN address, never at the
    /// ancestor the resolver falls back to, so the view opens it once it is there.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ATargetThatIsNotThereYet_IsMountedAtItsOwnAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        var (from, to) = (NewId("from"), NewId("late"));
        await Create(Tombstone(from, $"{TestPartition}/{to}"));
        var frame = await Settled($"{TestPartition}/{from}", ct);
        Mounts(frame, $"{TestPartition}/{to}").Should().BeTrue();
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
        var frame = await Settled($"{TestPartition}/{a}", ct);
        Mounts(frame, $"{TestPartition}/{end}").Should().BeTrue();
        frame.Should().NotContain($"{TestPartition}/{b}");
    }

    /// <summary>Two tombstones naming each other must not mount each other without end.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TombstonesNamingEachOther_ShowTheMovedPage()
    {
        var ct = TestContext.Current.CancellationToken;
        var (a, b) = (NewId("a"), NewId("b"));
        await Create(Tombstone(a, $"{TestPartition}/{b}"));
        await Create(Tombstone(b, $"{TestPartition}/{a}"));
        var frame = await Settled($"{TestPartition}/{a}", ct);
        frame.Should().NotContain(nameof(LayoutAreaControl));
        frame.Should().Contain($"{TestPartition}/{b}", "the page names where the content went");
    }

    /// <summary>The first frame that answers the form area: a mount, the moved page, or the not-found frame,
    /// which fails the test.</summary>
    private async Task<string> Settled(string path, System.Threading.CancellationToken ct)
    {
        var frame = await Open(path)
            .Where(f => f.Contains(nameof(LayoutAreaControl), StringComparison.Ordinal)
                        || f.Contains("has moved", StringComparison.Ordinal)
                        || f.Contains(NotFound, StringComparison.Ordinal))
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);
        frame.Should().NotContain(NotFound);
        return frame;
    }

    /// <summary>The tombstone's own page stays its own, also when the target could serve it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheTombstonesOwnPage_IsNotHandedOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (from, to) = (NewId("from"), NewId("to"));
        await Create(Form(to));
        await Create(Tombstone(from, $"{TestPartition}/{to}"));
        var frame = await Open($"{TestPartition}/{from}", MeshNodeLayoutAreas.OverviewArea)
            .Where(f => f.Contains($"{TestPartition}/{to}", StringComparison.Ordinal))
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);
        frame.Should().NotContain(nameof(LayoutAreaControl));
    }
}
