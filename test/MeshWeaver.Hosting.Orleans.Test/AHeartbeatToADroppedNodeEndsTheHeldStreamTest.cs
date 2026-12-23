using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Hosting;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// A stream held on one silo ends when its node is gone, even when no change event ever says so.
///
/// <para>A partition teardown drops the store (<c>DROP SCHEMA</c>), which announces no row. A stream another
/// replica held on one of those rows kept its last value, and its keep-alive posted to the missing address every
/// 34-45 s; each beat was refused by the router with a <c>[ROUTE] NotFound</c> line and the holder was never told.
/// The router now answers a heartbeat that names a stream with that stream's end, so the holder re-asks once, hears
/// the authoritative "no node found", and stops.</para>
///
/// <para>The two silos here share one store and NOT their change feeds, so the delete on silo B is exactly the
/// unannounced removal silo A saw.</para>
/// </summary>
public class AHeartbeatToADroppedNodeEndsTheHeldStreamTest(AHeartbeatToADroppedNodeEndsTheHeldStreamTest.Fixture fixture)
    : IClassFixture<AHeartbeatToADroppedNodeEndsTheHeldStreamTest.Fixture>
{
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(1);

    private static IServiceProvider SiloServices(TestCluster cluster, int index)
        => ((InProcessSiloHandle)cluster.Silos[index]).SiloHost.Services;

    [Fact(Timeout = 120_000)]
    public async Task AStreamHeldOnAnotherSilo_EndsWhenItsNodeIsDroppedWithoutAnEvent()
    {
        var ct = TestContext.Current.CancellationToken;
        var siloA = SiloServices(fixture.Cluster, 0);
        var siloB = SiloServices(fixture.Cluster, 1);
        var hubA = siloA.GetRequiredService<IMessageHub>();

        var path = $"drop-{Guid.NewGuid():N}/Grant";
        var accessB = siloB.GetRequiredService<AccessService>();
        var meshB = siloB.GetRequiredService<IMeshService>();
        await accessB.RunAsSystem(() => meshB.CreateNode(MeshNode.FromPath(path) with
            {
                Name = "Dropped with its partition", NodeType = "Markdown", State = MeshNodeState.Active,
            }))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is created on silo B", ct);

        // Silo A holds the node's stream through the process-wide cache and does nothing else.
        var accessA = siloA.GetRequiredService<AccessService>();
        var cache = siloA.GetRequiredService<IMeshNodeStreamCache>();
        var held = accessA.RunAsSystem(() => cache.GetStream(path, hubA.JsonSerializerOptions)).Materialize().Replay();
        using var holding = held.Connect();
        await held.Should().Within(TestTimeouts.Convergence)
            .Match(n => n.Kind == NotificationKind.OnNext, "silo A's stream receives the node", ct);

        await accessB.RunAsSystem(() => meshB.DeleteNode(path))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is deleted on silo B", ct);

        // Silo A hears no event for the node. Its router learns by itself: it re-asks the store after a declared
        // hole in the change feed, which leaves a healthy held stream alone.
        siloA.GetRequiredService<IPathResolver>().Should().BeOfType<PathResolutionService>().Subject
            .OnChangeFeedGap(new ChangeFeedGap("test", DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow, "injected"));

        // From here only the stream's own heartbeat can find out.
        await held.Should().Within(TestTimeouts.Convergence)
            .Match(n => n.Kind == NotificationKind.OnError,
                "a heartbeat the router refuses because the node is gone must end the stream that sent it; "
                + "otherwise the holder keeps its last value and beats on the missing address for as long as it is held", ct);
    }

    /// <summary>Only a heartbeat that names a stream is answered, whether or not its payload is packaged.</summary>
    [Fact]
    public void OnlyAHeartbeatThatNamesAStream_IsAnswered()
    {
        var options = SiloServices(fixture.Cluster, 0).GetRequiredService<IMessageHub>().JsonSerializerOptions;
        RawJson Packaged(object message) => new(System.Text.Json.JsonSerializer.Serialize(message, options));

        GoneOwnerHeartbeat.StreamIdOf(new HeartBeatEvent { StreamId = "s1" }).Should().Be("s1");
        GoneOwnerHeartbeat.StreamIdOf(Packaged(new HeartBeatEvent { StreamId = "s1" })).Should().Be("s1");
        GoneOwnerHeartbeat.StreamIdOf(new HeartBeatEvent()).Should().BeNull("a keep-alive with no stream has nothing to end");
        GoneOwnerHeartbeat.StreamIdOf(Packaged(new HeartBeatEvent())).Should().BeNull();
        GoneOwnerHeartbeat.StreamIdOf(Packaged(new StreamEndedEvent("HeartBeatEvent"))).Should().BeNull(
            "answering an end with an end would loop");
        GoneOwnerHeartbeat.StreamIdOf(new RawJson("HeartBeatEvent {")).Should().BeNull("an unreadable payload names nothing");
        GoneOwnerHeartbeat.StreamIdOf(null).Should().BeNull();
    }

    /// <summary>Two silos over one store, each with its own change feed.</summary>
    public class Fixture : TwoSiloCacheUpdateFixture
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(ShortHeartbeatConfigurator);
    }

    /// <summary>A heartbeat short enough to observe inside a test budget.</summary>
    public class ShortHeartbeatConfigurator : TwoSiloConfigurator
    {
        /// <inheritdoc />
        protected override MeshBuilder ConfigureAdditional(MeshBuilder builder) =>
            builder.ConfigureServices(services => services.Configure<SyncStreamOptions>(o =>
            {
                o.HeartbeatInterval = Heartbeat;
                o.FirstHeartbeat = Heartbeat;
            }));
    }
}
