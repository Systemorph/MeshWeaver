using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#8868 through the REAL cascade: a NodeType is recycled while the store refuses the write of the recycle
/// request as unavailable ("nothing was written, retrying is safe"). The cascade used to log "the recycle faulted" and
/// every live activation kept its old build. It asks again, and the live activation is recycled.
///
/// <para><see cref="ActivationRecycleWriteRetryTest"/> pins the pace and the bound of the retry on a virtual clock,
/// without a cascade. This test pins that the cascade USES that retry, with the attempts meant for a cascade.</para>
///
/// <para><b>SHOULD-FAIL-IF</b> the cascade writes its request once (it faults and T1 is never disposed), or asks only as
/// often as a caller that waits for the answer (the Warning then counts to <see cref="ActivationRecycle.WriteAttempts"/>).</para>
/// </summary>
public class ACascadeAsksAgainWhenTheStoreIsBusyTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string TypeT = "CascadeOnABusyStoreT";
    private const string T1 = $"{TestPartition}/CascadeOnABusyStoreT1";

    private readonly RecycleLog log = new();
    private readonly BusyStore store = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(services => services
                .AddSingleton<ILoggerProvider>(log)
                .AddSingleton<INodeValidator>(store))
            .AddMeshNodes(
                // A real NodeType declaration: its own hub is a definition hub that carries the real cascade seam.
                new MeshNode(TypeT) { Name = "Cascade T", NodeType = MeshNode.NodeTypePath, Content = new NodeTypeDefinition() },
                new MeshNode("CascadeOnABusyStoreT1", TestPartition) { Name = "T one", NodeType = TypeT });

    private async Task<IMessageHub> Activate(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        (await ReadNode(path).FirstAsync().Await(ct)).Should().NotBeNull($"{path} is seeded");
        var hosted = Mesh.ServiceProvider.GetRequiredService<HostedHubsCollection>();
        return await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => hosted.Hubs.FirstOrDefault(h =>
                ActivationRecycle.PathOf(h) == path && h.RunLevel == MessageHubRunLevel.Started))
            .Where(h => h is not null)
            .Select(h => h!)
            .Should().Within(TestTimeouts.Convergence)
            .Emit($"{path} must appear among the mesh hub's hosted hubs as Started", ct);
    }

    [Fact(Timeout = 180_000)]
    public async Task ARequestTheStoreCouldNotTake_IsWrittenAgain_AndTheLiveActivationIsRecycled()
    {
        var ct = TestContext.Current.CancellationToken;
        var t1 = await Activate(T1);
        var definition = await Activate(TypeT);
        definition.Get<RecycleCascade>().Should().NotBeNull(
            "the precondition: the recycled type's own hub carries the real cascade seam");

        Mesh.NodeOperationIssuingHub().Post(new DisposeRequest { Reason = "test: T published a new build" },
            o => o.WithTarget(new Address(TypeT)));

        // Whichever comes first: the recycle, or the verdict that nothing was recycled.
        var outcome = await t1.DisposalCompleted.Take(1).Select(_ => "recycled")
            .Merge(Observable.Interval(TimeSpan.FromMilliseconds(50))
                .Where(_ => log.Lines.Any(l => l.Contains("the recycle faulted", StringComparison.Ordinal)))
                .Select(_ => "faulted"))
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the cascade ends one way or the other", ct);

        outcome.Should().Be("recycled", "the store said that nothing was written and that asking again is safe");
        store.Refusals.Should().Be(1, "the precondition: the first write of the request was refused");
        log.Lines.Where(l => l.Contains("asking again", StringComparison.Ordinal)).Should().ContainSingle()
            .Which.Should().Contain($"attempt 1 of {ActivationRecycle.CascadeWriteAttempts}",
                "nobody waits for a cascade, so it asks more often than a caller that does");
    }

    /// <summary>Answers the FIRST create of a recycle request the way a store does that could not take the write.</summary>
    private sealed class BusyStore : INodeValidator
    {
        private int refusals;

        public int Refusals => Volatile.Read(ref refusals);

        public IReadOnlyCollection<NodeOperation> SupportedOperations => [NodeOperation.Create];

        public IObservable<NodeValidationResult> Validate(NodeValidationContext context) =>
            Observable.Return(
                context.Node.NodeType == ActivationRecycleRequest.NodeType
                && Interlocked.CompareExchange(ref refusals, 1, 0) == 0
                    ? NodeValidationResult.Invalid("the store is busy; nothing was written", NodeRejectionReason.Unavailable)
                    : NodeValidationResult.Valid());
    }

    /// <summary>The lines the recycle and its cascade write at Warning or above.</summary>
    private sealed class RecycleLog : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> lines = new();

        public IReadOnlyCollection<string> Lines => lines;

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            var line = formatter(state, exception);
            if (line.Contains("[ActivationRecycle]", StringComparison.Ordinal) || line.Contains("[RecycleCascade]", StringComparison.Ordinal))
                lines.Enqueue(line);
        }
    }
}
