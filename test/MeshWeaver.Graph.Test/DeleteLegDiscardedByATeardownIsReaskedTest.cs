using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Systemorph/MeshWeaver#10432: a recursive delete sends each descendant a <see cref="DeleteNodeRequest"/>.
/// When the descendant's hub is torn down while that request is still parked behind its initialization
/// gates, the delete must ask the next activation and complete. It did not: the commit marks every path as
/// deleted before it sends the requests, so the dying hub answered "the node was deleted" for a node still
/// in the store, and the whole delete was refused with "Node not found". The discard is asserted at Debug,
/// so "no Error" cannot mean "no longer reported".
/// </summary>
public class DeleteLegDiscardedByATeardownIsReaskedTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string ProbeNodeType = "DeleteLegTeardownProbe";
    private const string ParentPath = $"{TestPartition}/delete-leg-parent";
    private const string ChildPath = $"{ParentPath}/child";
    private const string HoldGate = "test-holds-deletes";

    private readonly DiscardLog log = new();

    /// <summary>1 while the next activation of the child is to hold deletes; consumed by it.</summary>
    private int holdNextActivation;

    /// <summary>The id of the delete request the held activation was asked to let through.</summary>
    private string? heldDeleteId;

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddMeshNodes(new MeshNode(ProbeNodeType)
            {
                Name = "Delete leg teardown probe",
                HubConfiguration = HoldDeletesOnTheArmedActivation,
            })
            .ConfigureServices(services => services
                .AddSingleton<ILoggerProvider>(log)
                .Configure<LoggerFilterOptions>(o => o.Rules.Add(new LoggerFilterRule(
                    providerName: null,
                    categoryName: "MeshWeaver.Messaging.MessageService",
                    logLevel: LogLevel.Debug,
                    filter: null))));

    /// <summary>
    /// The armed activation gets a gate that never opens and holds only a <see cref="DeleteNodeRequest"/>,
    /// so the delete's pre-flight is answered and its commit leg is parked.
    /// </summary>
    private MessageHubConfiguration HoldDeletesOnTheArmedActivation(MessageHubConfiguration config)
        => string.Equals(config.Address.ToString(), ChildPath, StringComparison.Ordinal)
           && Interlocked.Exchange(ref holdNextActivation, 0) == 1
            ? config.WithInitializationGate(HoldGate, d =>
            {
                if (d.Message is not DeleteNodeRequest)
                    return true;
                Volatile.Write(ref heldDeleteId, d.Id);
                return false;
            })
            : config;

    [Fact(Timeout = 600_000)]
    public async Task ADeleteLegDiscardedByATeardown_IsAskedAgain_AndIsTeardownNormal()
    {
        var ct = TestContext.Current.CancellationToken;
        await NodeFactory.CreateNode(MeshNode.FromPath(ParentPath) with { Name = "parent", NodeType = ProbeNodeType })
            .Should().Emit();
        await NodeFactory.CreateNode(MeshNode.FromPath(ChildPath) with { Name = "child", NodeType = ProbeNodeType })
            .Should().Emit();

        // End the child's current activation, if it has one, and arm the hold for the next.
        if (Mesh.GetHostedHub(new Address(ChildPath), HostedHubCreation.Never) is { } first)
        {
            first.Dispose();
            await first.DisposalCompleted.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        }
        Volatile.Write(ref holdNextActivation, 1);

        var deleted = NodeFactory.DeleteNode(ParentPath).Take(1).Replay();
        using var running = deleted.Connect();

        // Fence: the commit leg is parked behind the child's gate, read from the request's own trail.
        var requestId = await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => Volatile.Read(ref heldDeleteId))
            .OfType<string>()
            .Where(id => Mesh.DescribeRequestFate(id).Contains("DEFERRED gates=[", StringComparison.Ordinal))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        Output.WriteLine($"[fence] delete leg {requestId} is deferred: {Mesh.DescribeRequestFate(requestId)}");

        var held = Mesh.GetHostedHub(new Address(ChildPath), HostedHubCreation.Never);
        held.Should().NotBeNull();
        held?.Dispose();

        var removed = await deleted.FirstAsync().Timeout(TestTimeouts.WriteConvergence).Await(ct);
        removed.Should().BeTrue("the next activation is asked again, so the delete completes");

        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        foreach (var path in new[] { ParentPath, ChildPath })
            (await storage.Read(path, Mesh.JsonSerializerOptions).FirstAsync().Timeout(TestTimeouts.Quick).Await(ct))
                .Should().BeNull($"{path} was deleted, not lost with the discarded request");

        var discards = log.Lines
            .Where(l => l.Message.Contains(nameof(DeleteNodeRequest), StringComparison.Ordinal)
                        && l.Message.Contains(HoldGate, StringComparison.Ordinal))
            .ToArray();
        discards.Should().Contain(l => l.Level == LogLevel.Debug, "the discard is still reported, with the gate that held it");
        discards.Should().NotContain(l => l.Level >= LogLevel.Error,
            "the delete asked again and completed, so nobody was left without an answer");
    }

    private sealed class DiscardLog : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capture(Lines);
        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<(LogLevel, string)> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => level >= LogLevel.Debug;
            public void Log<TState>(LogLevel level, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (eventId.Id == 7301)
                    lines.Enqueue((level, formatter(state, exception)));
            }
        }
    }
}
