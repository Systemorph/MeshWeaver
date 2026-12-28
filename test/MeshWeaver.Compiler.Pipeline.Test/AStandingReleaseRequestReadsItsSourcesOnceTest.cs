using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// MeshWeaver#10132: a release request that is still being decided reads each source of its type ONCE.
///
/// <para>The decision waits for the live version of every source, read from the source's own hub.
/// The release watcher runs for every emission of the type's own node while the request stands, and
/// each run read all sources again. A type with 283 sources sent 283 more requests for every change
/// of its node, and dropped them all when it was recycled; the answers then reached the next, still
/// starting activation.</para>
/// </summary>
public class AStandingReleaseRequestReadsItsSourcesOnceTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Hold = "test-holds-source-reads";
    private const int Sources = 4;
    private const int Changes = 5;

    private readonly string typePath = "type/ReadsOnce" + Guid.NewGuid().ToString("N")[..8];
    private readonly ConcurrentDictionary<string, string> reads = new();
    private int armed;

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private string SourcePath(int i) => $"{typePath}/Source/part{i}";

    /// <summary>The hub of every source lets all messages through but the type hub's reads, once armed.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureDefaultNodeHub(config => config.Address.ToString().StartsWith($"{typePath}/Source/", StringComparison.Ordinal)
                ? config.WithInitializationGate(Hold, delivery => !IsHeldRead(config.Address, delivery))
                : config);

    private bool IsHeldRead(Address source, IMessageDelivery delivery)
    {
        if (Volatile.Read(ref armed) == 0 || delivery.Message is not GetDataRequest
            || delivery.Sender?.ToString().StartsWith(typePath, StringComparison.Ordinal) != true)
            return false;
        reads.TryAdd(delivery.Id, source.ToString());
        return true;
    }

    private IObservable<int> ReadCount => Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L).Select(_ => reads.Count);

    /// <summary>
    /// The request stands while the sources' owners have not answered. The type's node changes five
    /// times meanwhile. <b>Fail-without:</b> every change reads all sources again.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ChangesOfTheTypeWhileARequestStands_ReadNoSourceAgain_AndTheRequestIsStillDecided()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateType();
        await Settled(d => d.LatestAssemblyPath is not null && !d.IsDirty && d.CurrentSourceVersions?.Count == Sources,
            "the type is built from all its sources");

        Volatile.Write(ref armed, 1);
        await Request();
        await ReadCount.Should().Within(TestTimeouts.Convergence).Match(count => count >= Sources, "the request asks every source's owner", ct);

        for (var i = 1; i <= Changes; i++)
            await Mesh.GetMeshNodeStream(typePath)
                .Update(node => node with { Description = $"change {i}" })
                .Should().Within(TestTimeouts.Convergence).Emit("the type's node changes", ct);
        // The window in which a change that reads again would show it.
        await Observable.Timer(TimeSpan.FromSeconds(3)).Should().Within(TestTimeouts.Convergence).Emit("the window is over", ct);
        Output.WriteLine($"reads: {string.Join(", ", reads.Values.GroupBy(p => p).Select(g => $"{g.Count()}x {g.Key}"))}");
        reads.Count.Should().Be(Sources, "a change of the type's node is no reason to read the sources again");

        AnswerTheReads();
        await Settled(d => d.LastReleaseRequestHandledAt >= d.RequestedReleaseAt, "the request is decided once the owners answer");
    }

    /// <summary>
    /// The other side: a decision that ends without a commit gives the request back. Here a compile
    /// starts while the request is being decided, so the decision finds the type in flight. The
    /// request must be decided after all, once that compile has settled.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task ARequestOvertakenByACompile_IsDecidedOnceTheCompileHasSettled()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateType();
        await Settled(d => d.LatestAssemblyPath is not null && !d.IsDirty && d.CurrentSourceVersions?.Count == Sources,
            "the type is built from all its sources");

        Volatile.Write(ref armed, 1);
        await Request();
        await ReadCount.Should().Within(TestTimeouts.Convergence).Match(count => count >= Sources, "the request asks every source's owner", ct);
        await Mesh.GetMeshNodeStream(typePath)
            .Update<NodeTypeDefinition>(d => d with { CompilationStatus = CompilationStatus.Pending })
            .Should().Within(TestTimeouts.Convergence).Emit("a compile starts meanwhile", ct);

        AnswerTheReads();
        await Settled(d => d.LastReleaseRequestHandledAt >= d.RequestedReleaseAt, "the request is not lost");
    }

    private void AnswerTheReads()
    {
        Volatile.Write(ref armed, 0);
        for (var i = 0; i < Sources; i++)
            Mesh.GetHostedHub(new Address(SourcePath(i)), HostedHubCreation.Never)!.OpenGate(Hold);
    }

    private Task Request() => Mesh.GetMeshNodeStream(typePath)
        .Update<NodeTypeDefinition>(d => d with { RequestedReleaseAt = DateTimeOffset.UtcNow, RequestedReleaseBy = "test" })
        .Should().Within(TestTimeouts.Convergence).Emit("the release is requested", TestContext.Current.CancellationToken);

    private async Task CreateType()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < Sources; i++)
            await MeshService.CreateNode(new MeshNode($"part{i}", $"{typePath}/Source")
                {
                    NodeType = "Code",
                    State = MeshNodeState.Active,
                    Content = new CodeConfiguration
                    {
                        Language = "csharp",
                        Code = i == 0 ? "public record ReadsOnceContent { public string? Title { get; init; } }" : $"public static class ReadsOncePart{i} {{ }}",
                    },
                })
                .Should().Within(TestTimeouts.Convergence).Emit("the source exists", ct);
        await MeshService.CreateNode(MeshNode.FromPath(typePath) with
            {
                NodeType = MeshNode.NodeTypePath,
                State = MeshNodeState.Active,
                Content = new NodeTypeDefinition { Configuration = "config => config.WithContentType<ReadsOnceContent>()" },
            })
            .Should().Within(TestTimeouts.Convergence).Emit("the type exists", ct);
    }

    private async Task<NodeTypeDefinition> Settled(Func<NodeTypeDefinition, bool> predicate, string because)
    {
        var node = await Mesh.GetMeshNodeStream(typePath)
            .Should().Within(TestTimeouts.Convergence)
            .Match(n => n.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)
                    is { CompilationStatus: CompilationStatus.Ok } d && predicate(d),
                because, TestContext.Current.CancellationToken);
        return node.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)!;
    }
}
