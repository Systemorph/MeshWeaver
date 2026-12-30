using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// The heartbeat prints the read re-check totals (MeshWeaver#5388) that the node cache counts. The two get
/// their counter separately: the heartbeat from the host, the cache from the mesh hub, which falls back to
/// a counter of its own when it finds none. With two counters the line would silently lose its totals.
/// The same holds for the table of hub work.
///
/// <para>The heartbeat is registered as a portal registers it, but its thread is off. While it runs it opens a
/// new window of the hub work every quarter of a second, and <see cref="HubWorkTimes.Read"/> answers for the
/// current window only. The hubs are idle once the read is answered, so a check a moment later met an empty
/// window (MeshWeaver#10457). With the thread off the one window holds everything since the silo started.</para>
/// </summary>
public class TheHeartbeatPrintsTheCachesReadRechecksTest(ITestOutputHelper output) : OrleansMeshTestBase(output)
{
    /// <inheritdoc />
    protected override Type SiloConfiguratorType => typeof(HeartbeatSiloConfigurator);

    /// <summary>A user's read on a silo that arms the heartbeat as a portal does is in the heartbeat's totals.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AUsersRead_IsInTheHeartbeatsTotals()
    {
        var ct = TestContext.Current.CancellationToken;
        var silo = SiloServices();
        Assert.Contains(silo.GetServices<IHostedService>(), service => service is ProcessLivenessHeartbeatService);
        Assert.Equal(TimeSpan.Zero, ProcessLiveness.PeriodOf(
            silo.GetRequiredService<IConfiguration>()[ProcessLiveness.PeriodSecondsConfigKey]));
        var printed = silo.GetRequiredService<ReadRecheckCounters>();
        var mesh = silo.GetRequiredService<IMessageHub>();
        var user = new AccessContext { ObjectId = "TestUser", Name = "TestUser" };

        await mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAs(user, () => mesh.GetMeshNodeStream("TestUser"))
            .Should().Within(TestTimeouts.Convergence).Match(node => node.Path == "TestUser", cancellationToken: ct);

        await Observable.Interval(TimeSpan.FromMilliseconds(20)).Select(_ => printed.Render())
            .Should().Within(TestTimeouts.Convergence).Match(
                line => line.Contains("[READRECHECK] since start:", StringComparison.Ordinal) && printed.Ran > 0,
                "the cache counts on the counter the heartbeat prints", cancellationToken: ct);
        Assert.True(silo.GetRequiredService<HubWorkTimes>().Read().Held > TimeSpan.Zero,
            "the hubs that answered the read are timed on the table the heartbeat prints");
    }

    /// <summary>The shared silo, with the heartbeat registered on its host as a portal does it, and its thread off.</summary>
    public class HeartbeatSiloConfigurator : SharedSiloConfigurator, IHostConfigurator
    {
        void IHostConfigurator.Configure(IHostBuilder hostBuilder)
        {
            hostBuilder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { [ProcessLiveness.PeriodSecondsConfigKey] = "0" }));
            hostBuilder.ConfigureServices(services => services.AddProcessLivenessHeartbeat());
            Configure(hostBuilder);
        }
    }
}
