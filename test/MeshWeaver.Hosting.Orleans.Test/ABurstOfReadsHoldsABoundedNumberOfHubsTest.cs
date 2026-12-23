using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.AI;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Reading many distinct nodes once must not hold all of their hubs for the length of the idle window.
///
/// <para>A one-shot read (an agent's or an MCP client's <c>get</c>) opens a mirror in the process's
/// mesh-node cache, and the mirror keeps the node's activation alive. The cache released a mirror only
/// after ten unwatched minutes, and nothing limited how many there were: 200 reads take a few seconds
/// and hold 200 node hubs with about a thousand stream hubs, so a few thousand reads inside the window
/// fill a replica.</para>
///
/// <para>The idle window is the production one here, so every hub that ends during this test ends
/// because of the bound.</para>
/// </summary>
public class ABurstOfReadsHoldsABoundedNumberOfHubsTest(ITestOutputHelper output) : OrleansMeshTestBase(output)
{
    private const int Bound = 10;
    private const int Burst = 40;

    /// <inheritdoc />
    protected override Type SiloConfiguratorType => typeof(SmallReadBoundSiloConfigurator);

    private IMessageHub SiloMesh =>
        ((InProcessSiloHandle)Cluster.Silos[0]).SiloHost.Services.GetRequiredService<IMessageHub>();

    /// <summary>The burst's hubs fall to the bound; the watched node and the latest reads keep theirs.</summary>
    [Fact(Timeout = 180_000)]
    public async Task TheLeastRecentlyRead_AreReleased_TheWatchedAndTheLatestStay()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = await CreateNodes();
        var access = SiloMesh.ServiceProvider.GetRequiredService<AccessService>();
        access.SetContext(new AccessContext { ObjectId = "TestUser", Name = "TestUser" });
        var operations = new MeshOperations(SiloMesh);

        // Watched, and the OLDEST use of all: by age alone it would be the first to go.
        var watched = paths[0];
        using var watch = access.RunAsSystem(() => SiloMesh.GetWorkspace().GetMeshNodeStream(watched)).Subscribe(_ => { }, _ => { });

        foreach (var path in paths.Skip(1))
            (await operations.Get("@" + path).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct))
                .Should().Contain(path, "the read answers with the node");

        var unwatched = paths.Skip(1).ToImmutableList();
        await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .Select(_ => unwatched.Count(IsLive))
            .Where(live => live <= Bound)
            .Should().Within(TestTimeouts.Convergence).Emit(
                $"{Burst - 1} one-shot reads may keep at most {Bound} node hubs for reuse; the others end "
                + "without waiting for the ten-minute idle window", ct);

        IsLive(watched).Should().BeTrue("a node somebody watches is never released, however old its last use");
        unwatched.TakeLast(Bound / 2).Should().AllSatisfy(p => IsLive(p).Should().BeTrue(
            "the most recently read nodes are the ones kept for reuse"));

        // Released is not gone: the next read opens the node again.
        (await operations.Get("@" + unwatched[0]).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct))
            .Should().Contain(unwatched[0], "a released node is read again like any other");
    }

    private bool IsLive(string path) => SiloMesh.GetHostedHub(new Address(path), HostedHubCreation.Never) is not null;

    private async Task<ImmutableList<string>> CreateNodes()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = GetClient("read-burst", "TestUser");
        var prefix = $"burst-{Guid.NewGuid():N}";
        var paths = ImmutableList<string>.Empty;
        for (var i = 0; i < Burst; i++)
        {
            var created = await client.Observe(
                    new CreateNodeRequest(new MeshNode($"{prefix}-{i}", "TestUser") { Name = $"Read {i}", NodeType = "Markdown" }),
                    o => o.WithTarget(new Address("TestUser")))
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
            created.Message.Success.Should().BeTrue(created.Message.Error ?? "");
            paths = paths.Add(created.Message.Node!.Path!);
        }

        // Creating may itself have activated the nodes; end those so the reads are what activates them.
        foreach (var path in paths)
            Fixture.CleanupSiloHubsWithPrefix(path);
        await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => paths.Count(IsLive))
            .Where(live => live == 0)
            .Should().Within(TestTimeouts.Convergence).Emit("precondition: cold addresses", ct);
        return paths;
    }
}

/// <summary>The stock silo with a small bound that is checked often; the idle window is untouched.</summary>
public class SmallReadBoundSiloConfigurator : SharedSiloConfigurator
{
    /// <inheritdoc />
    protected override MeshBuilder ConfigureAdditional(MeshBuilder builder) =>
        builder.ConfigureServices(services => services.AddSingleton(new MeshNodeStreamCacheOptions
        {
            MaxUnwatchedReadStreams = 10,
            ReadStreamTrimInterval = TimeSpan.FromMilliseconds(250),
        }));
}
