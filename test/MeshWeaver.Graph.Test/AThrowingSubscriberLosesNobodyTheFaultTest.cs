using System;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// All readers of a hub's own node share one stream. A subscriber without an error handler throws when that
/// stream faults; the subscribers after it must still be told, or a watcher that reopens on a fault stays
/// silent for the life of its hub (issue 8528 of the plugins repository).
/// </summary>
public class AThrowingSubscriberLosesNobodyTheFaultTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>
    /// A live node's stream faults with a handlerless subscriber in front. The subscriber behind it hears the
    /// fault, and a watcher that reopens sees the next write.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TheSubscribersBehindAThrowingOne_HearTheFault_AndAWatcherReopens()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestPartition}/watched-{Guid.NewGuid():N}";
        await NodeFactory.CreateNode(MeshNode.FromPath(path) with { Name = "before", NodeType = "Markdown" })
            .Should().Within(20.Seconds()).Emit(cancellationToken: ct);
        await Mesh.GetMeshNodeStream(path).Should().Within(20.Seconds()).Emit(because: "reading the node starts its hub", cancellationToken: ct);
        var hub = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)
            ?? throw new InvalidOperationException("the node's hub is running");
        var workspace = hub.GetWorkspace();

        // No error handler, as the framework's own persistence sampler has none.
        using var throwing = workspace.GetMeshNodeStream().Subscribe(_ => { });
        var fault = new ReplaySubject<Exception>(1);
        using var behind = workspace.GetMeshNodeStream().Subscribe(_ => { }, fault.OnNext);
        var names = new ReplaySubject<string?>();
        using var watcher = ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub, () => workspace.GetMeshNodeStream(), node => names.OnNext(node.Name), null, "test watcher");
        await names.Where(name => name == "before").Should().Within(10.Seconds()).Emit(cancellationToken: ct);

        (workspace.GetStream(new MeshNodeReference()) ?? throw new InvalidOperationException("the hub has its own stream"))
            .OnError(new InvalidOperationException("a fault of the node's stream"));

        var heard = await fault.Should().Within(10.Seconds()).Emit(because: "a subscriber that throws is not in charge of the others", cancellationToken: ct);
        heard.Message.Should().Be("a fault of the node's stream");
        await Mesh.GetMeshNodeStream(path).Update(node => node with { Name = "after" })
            .Take(1).Should().Within(20.Seconds()).Emit(cancellationToken: ct);
        await names.Where(name => name == "after").Should().Within(20.Seconds())
            .Emit(because: "the watcher reopened its source and sees the next write", cancellationToken: ct);
    }

    /// <summary>
    /// The fault a caller meets while it is still subscribing stays the caller's: without an error handler it
    /// throws there, as before.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AFaultDuringTheSubscribe_StillThrowsAtTheCaller()
    {
        var ct = TestContext.Current.CancellationToken;
        var bare = Mesh.GetHostedHub(new Address("bare/1"), config => config.AddData())
            ?? throw new InvalidOperationException("a hub without a node");
        await bare.Started.WaitAsync(ct);

        Exception? told = null;
        using var handling = bare.GetWorkspace().GetMeshNodeStream().Subscribe(_ => { }, error => told = error);
        Assert.NotNull(told);

        var thrown = Assert.ThrowsAny<Exception>(() => bare.GetWorkspace().GetMeshNodeStream().Subscribe(_ => { }));
        Assert.Equal((told.GetType(), told.Message), (thrown.GetType(), thrown.Message));
    }
}
