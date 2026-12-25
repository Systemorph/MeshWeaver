using System;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A fault of a running node's stream must not end what the hub does with its own node (MeshWeaver#10146):
/// saving it, and starting its builds. The writes here are the hub's OWN writes. A patch from outside is
/// flushed on commit and reaches the store even without the sampler, so it would prove nothing.
/// </summary>
public class OwnNodeSubscriptionsReopenAfterAFaultTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder).AddFaultInjectingStorageOverTheChain();

    private FaultInjectingStorageAdapter Store => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private string? TextOf(MeshNode? node) => node?.ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)?.Content;

    /// <summary>A write made after the fault reaches the store while the hub is still running.</summary>
    [Fact(Timeout = TestTimeouts.TestMilliseconds)]
    public async Task AnOwnWriteAfterTheFault_ReachesTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, hub) = await LivePage(ct);
        await Write(hub, "v2", ct);
        await DurableRowCarries(path, "v2", "the premise: before the fault an own write is saved", ct);

        Fault(hub);
        await Write(hub, "v3", ct);

        await DurableRowCarries(path, "v3", "the hub still saves its own node after a fault", ct);
        hub.RunLevel.Should().Be(MessageHubRunLevel.Started, "the save is the sampler's, not the dispose flush's");
    }

    /// <summary>The state a re-open replays is already saved, so the re-open itself writes nothing.</summary>
    [Fact(Timeout = TestTimeouts.TestMilliseconds)]
    public async Task TheReopenItself_WritesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, hub) = await LivePage(ct);
        await Write(hub, "v2", ct);
        await DurableRowCarries(path, "v2", "the state before the fault is saved", ct);
        var saved = new ReplaySubject<string?>();
        using var commits = Store.LocalCommits
            .Where(change => string.Equals(change.Path, path, StringComparison.OrdinalIgnoreCase))
            .Subscribe(change => saved.OnNext(TextOf(change.Entity as MeshNode)));

        await FaultAndWaitForTheReopen(hub, ct);
        await Write(hub, "v3", ct);

        (await saved.Should().Within(TestTimeouts.Convergence).Emit("the write after the re-open is saved", cancellationToken: ct))
            .Should().Be("v3", "nothing was written for the replayed state");
    }

    /// <summary>
    /// The first-build kickoff is still armed after the fault: a node that becomes a buildable type then is built.
    /// </summary>
    [Fact(Timeout = TestTimeouts.TestMilliseconds)]
    public async Task TheFirstBuildKickoff_StaysArmed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, hub) = await LivePage(ct);
        Fault(hub);

        await BecomeType(hub, status: null, ct);

        await hub.GetWorkspace().GetMeshNodeStream()
            .Where(node => node.Content is NodeTypeDefinition { CompilationStatus: not null })
            .Should().Within(TestTimeouts.Convergence).Emit("the kickoff asks for the first build", cancellationToken: ct);
    }

    /// <summary>
    /// The recovery kickoff judges only the state the hub STARTED with. After a re-open it must not take a
    /// build that is running for one that a dead process left behind.
    /// </summary>
    [Fact(Timeout = TestTimeouts.TestMilliseconds)]
    public async Task ARunningBuild_IsNotRestartedByTheReopen()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, hub) = await LivePage(ct);
        await BecomeType(hub, CompilationStatus.Compiling, ct);
        var restarted = new ReplaySubject<CompilationStatus?>();
        using var watch = ActivityControlPlaneExtensions.ReopenAfterFault<MeshNode>(
                hub, () => hub.GetWorkspace().GetMeshNodeStream(), null, "test")
            .Subscribe(node =>
            {
                if (node.Content is NodeTypeDefinition { CompilationStatus: not CompilationStatus.Compiling } type)
                    restarted.OnNext(type.CompilationStatus);
            });

        await FaultAndWaitForTheReopen(hub, ct);

        await restarted.Should().NotEmit(3.Seconds(), "a build in flight is left alone", ct);
    }

    private static Task Write(IMessageHub hub, string text, CancellationToken ct)
        => hub.GetWorkspace().GetMeshNodeStream()
            .Update(node => node with { Content = new MarkdownContent { Content = text } })
            .Take(1).Should().Within(TestTimeouts.Convergence).Emit($"the hub commits {text}", cancellationToken: ct);

    private static Task BecomeType(IMessageHub hub, CompilationStatus? status, CancellationToken ct)
        => hub.GetWorkspace().GetMeshNodeStream()
            .Update(node => node with
            {
                Content = new NodeTypeDefinition { Configuration = "config => config", CompilationStatus = status },
            })
            .Take(1).Should().Within(TestTimeouts.Convergence).Emit("the node becomes a type", cancellationToken: ct);

    private static void Fault(IMessageHub hub)
        => (hub.GetWorkspace().GetStream(new MeshNodeReference())
            ?? throw new InvalidOperationException("the hub has its own stream"))
            .OnError(new InvalidOperationException("a fault of the node's stream"));

    /// <summary>The first re-open comes one second after the fault; a second watcher of the same kind marks it.</summary>
    private static async Task FaultAndWaitForTheReopen(IMessageHub hub, CancellationToken ct)
    {
        var opened = new ReplaySubject<int>();
        var openings = 0;
        using var watcher = ActivityControlPlaneExtensions.ReopenAfterFault(
                hub,
                () =>
                {
                    var opening = Interlocked.Increment(ref openings);
                    return hub.GetWorkspace().GetMeshNodeStream().Do(_ => opened.OnNext(opening));
                },
                null, "test re-open mark")
            .Subscribe();
        await opened.Should().Within(TestTimeouts.Convergence).Emit("the mark reads the node", cancellationToken: ct);
        Fault(hub);
        await opened.Where(opening => opening == 2)
            .Delay(TimeSpan.FromSeconds(1), TaskPoolScheduler.Default)
            .Should().Within(TestTimeouts.Convergence).Emit("the stream is open again", cancellationToken: ct);
    }

    private Task DurableRowCarries(string path, string text, string because, CancellationToken ct)
        => Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .SelectMany(_ => Store.Read(path, Mesh.JsonSerializerOptions).Take(1))
            .Where(node => TextOf(node) == text)
            .Should().Within(TestTimeouts.Convergence).Emit(because, cancellationToken: ct);

    private async Task<(string Path, IMessageHub Hub)> LivePage(CancellationToken ct)
    {
        var path = $"{TestPartition}/reopen-{Guid.NewGuid():N}";
        await NodeFactory.CreateNode(MeshNode.FromPath(path) with
            {
                Name = "page", NodeType = "Markdown", Content = new MarkdownContent { Content = "v1" },
            })
            .Should().Within(TestTimeouts.Convergence).Emit("the page is created", cancellationToken: ct);
        await DurableRowCarries(path, "v1", "the created row is durable", ct);
        await Mesh.GetMeshNodeStream(path).Should().Within(TestTimeouts.Convergence).Emit("reading the page starts its hub", cancellationToken: ct);
        var hub = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)
            ?? throw new InvalidOperationException("the page's hub is running");
        return (path, hub);
    }
}
