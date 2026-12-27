using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Deleting a node somebody has read sends nothing to the deleted address (found while reading the logs for MeshWeaver#10279).
///
/// <para>The shared stream cache drops its stream when it hears of the delete, and the stream's release
/// posted an <see cref="UnsubscribeRequest"/> to the owner. The owner was gone, so the router searched the
/// store and logged <c>[ROUTE] NotFound</c> once per deleted node. Imports that change nothing remove
/// their activity, so a portal logged dozens of such lines per sync.</para>
/// </summary>
public class ADeletedNodeIsNotSentAnUnsubscribeTest(ADeletedNodeIsNotSentAnUnsubscribeTest.Fixture fixture)
    : IClassFixture<ADeletedNodeIsNotSentAnUnsubscribeTest.Fixture>
{
    /// <summary>The delete is silent, and a message to a node that never existed is still reported.</summary>
    [Fact]
    public async Task DeletingANodeThatWasRead_SendsNothingToItsAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        var silo = ((InProcessSiloHandle)fixture.Cluster.Silos[0]).SiloHost.Services;
        var hub = silo.GetRequiredService<IMessageHub>();
        var access = silo.GetRequiredService<AccessService>();
        var mesh = silo.GetRequiredService<IMeshService>();
        var refusals = silo.GetRequiredService<Refusals>();
        var space = $"gone-{Guid.NewGuid():N}";
        var path = $"{space}/Read";
        var neverThere = $"{space}/NeverThere";

        await access.RunAsSystem(() => mesh.CreateNode(MeshNode.FromPath(path) with
            {
                Name = "Read, then deleted", NodeType = "Markdown", State = MeshNodeState.Active,
            }))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is created", ct);
        await access.RunAsSystem(() => silo.GetRequiredService<IMeshNodeStreamCache>().GetStream(path, hub.JsonSerializerOptions))
            .Should().Within(TestTimeouts.Convergence).Match(node => node is not null, "the shared cache holds the node's stream", ct);

        await access.RunAsSystem(() => mesh.DeleteNode(path))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is deleted", ct);

        // CONTROL, and the barrier: sent after the delete answered, it is refused and logged like the release was.
        hub.StreamSubscribingHub().Post(new UnsubscribeRequest("none"), o => o.WithTarget(new Address(neverThere)));
        await refusals.Lines.Should().Within(TestTimeouts.Convergence)
            .Match(line => line.Contains($"'{neverThere}'", StringComparison.Ordinal), "a message to a missing node is reported", ct);

        refusals.Seen.Should().NotContain(line => line.Contains($"'{path}'", StringComparison.Ordinal),
            "the owner and its subscriptions went with the node, so there is nobody to unsubscribe from");
    }

    /// <summary>Two silos over one store that keep the router's refusals.</summary>
    public class Fixture : TwoSiloCacheUpdateFixture
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(Configurator);
    }

    /// <summary>Registers the capture.</summary>
    public class Configurator : TwoSiloConfigurator
    {
        /// <inheritdoc />
        protected override MeshBuilder ConfigureAdditional(MeshBuilder builder) =>
            builder.ConfigureServices(services => services
                .AddSingleton<Refusals>()
                .AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<Refusals>()));
    }

    /// <summary>The <c>[ROUTE] NotFound</c> lines of one silo.</summary>
    public sealed class Refusals : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> seen = new();
        private readonly ReplaySubject<string> lines = new();

        /// <summary>Every refusal, replayed.</summary>
        public IObservable<string> Lines => lines.AsObservable();

        /// <summary>The refusals logged so far.</summary>
        public string[] Seen => seen.ToArray();

        /// <inheritdoc />
        public ILogger CreateLogger(string categoryName) => this;

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (!line.StartsWith("[ROUTE] NotFound", StringComparison.Ordinal))
                return;
            seen.Enqueue(line);
            lock (lines)
                lines.OnNext(line);
        }

        /// <inheritdoc />
        public void Dispose() { }
    }
}
