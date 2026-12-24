using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// The heartbeat a portal runs, against a real silo: its line must carry the silo's live hubs and
/// Orleans' own activation count. Orleans' gauge is read by NAME, so a rename in an Orleans upgrade
/// would remove the field without any error; this is what notices.
/// </summary>
public class TheLivenessLineCountsHubsAndActivationsTest(ITestOutputHelper output) : OrleansMeshTestBase(output)
{
    /// <summary>A node somebody uses is counted as a node hub and as an activation.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheLine_CarriesBothCounts()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = GetClient("liveness-line", "TestUser");
        await client.Observe(new PingRequest(), o => o.WithTarget(new Address("TestUser")))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        using var lines = new ReplaySubject<string>();
        await using var host = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { [ProcessLiveness.PeriodSecondsConfigKey] = "1" }).Build())
            .AddSingleton(((InProcessSiloHandle)Cluster.Silos[0]).SiloHost.Services.GetRequiredService<IMessageHub>())
            .AddLogging(logging => logging.AddProvider(new LinesProvider(lines)))
            .AddProcessLivenessHeartbeat()
            .BuildServiceProvider();
        var heartbeat = host.GetServices<IHostedService>().Single();
        await heartbeat.StartAsync(ct);
        try
        {
            await lines
                .Select(line => Regex.Match(line, @"^\[LIVENESS\] tick=.* nodeHubs=(\d+) otherHubs=(\d+) activations=(\d+)"))
                .Where(m => m.Success && int.Parse(m.Groups[1].Value) > 0 && int.Parse(m.Groups[3].Value) > 0)
                .Take(1)
                .Should().Within(TestTimeouts.Convergence).Emit(
                    "the silo hosts at least the pinged node, so both counts are on the line and above zero", ct);
        }
        finally
        {
            await heartbeat.StopAsync(ct);
        }
    }

    private sealed class LinesProvider(IObserver<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.OnNext(formatter(state, exception));
        public void Dispose() { }
    }
}
