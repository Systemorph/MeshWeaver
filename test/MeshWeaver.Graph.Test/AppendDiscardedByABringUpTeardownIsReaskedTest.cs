using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Systemorph/MeshWeaver#10312 — an <see cref="AppendDocumentTextRequest"/> parked behind the
/// initialization gates of a document hub that is torn down before its bring-up finishes (an Orleans
/// deactivation during a roll). The hub answers it with the transient
/// <see cref="ErrorType.ShuttingDown"/>, "ask the next activation", and
/// <see cref="DocumentLogExtensions.AppendToDocument(IMessageHub, string, string, long?)"/> passed
/// that answer to its caller as a failure. An agent round's transcript stops on the first failed
/// append, so one teardown cost the rest of the document.
///
/// <para>An append that carries its offset is idempotent, so it is asked again. One without an offset
/// is not: it still fails, and its discard still reports at Error.</para>
/// </summary>
public class AppendDiscardedByABringUpTeardownIsReaskedTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string ProbeNodeType = "AppendBringUpTeardownProbe";
    private const string NodeId = "append-bringup-document";
    private const string NodePath = $"{TestPartition}/{NodeId}";
    private const string TeardownBy = "Orleans deactivating grain " + NodePath;
    private const string HoldGate = "test-holds-appends";
    private const string Text = "the round's next words";

    private readonly DiscardLog log = new();
    private readonly ConcurrentQueue<AppendDocumentTextRequest> handled = new();

    /// <summary>The appends a gate has held; the value turns false once its activation was torn down.</summary>
    private readonly ConcurrentDictionary<string, bool> held = new();

    /// <summary>How many of the next activations hold appends; each takes one.</summary>
    private int activationsToHold;

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddMeshNodes(new MeshNode(ProbeNodeType)
            {
                Name = "Append bring-up teardown probe",
                HubConfiguration = ConfigureProbe,
            })
            .ConfigureServices(services => services
                .AddSingleton<ILoggerProvider>(log)
                // Event 7301 is asserted at both levels, so its Debug form must reach the capture.
                .Configure<LoggerFilterOptions>(o => o.Rules.Add(new LoggerFilterRule(
                    providerName: null,
                    categoryName: "MeshWeaver.Messaging.MessageService",
                    logLevel: LogLevel.Debug,
                    filter: null))));

    private MessageHubConfiguration ConfigureProbe(MessageHubConfiguration config)
    {
        config = config.WithHandler<AppendDocumentTextRequest>((hub, request) =>
        {
            handled.Enqueue(request.Message);
            hub.Post(
                new AppendDocumentTextResponse
                {
                    DocumentPath = NodePath,
                    Length = (request.Message.Offset ?? 0) + request.Message.Text.Length,
                },
                o => o.ResponseFor(request));
            return request.Processed();
        });
        return string.Equals(config.Address.ToString(), NodePath, StringComparison.Ordinal)
               && Interlocked.Decrement(ref activationsToHold) >= 0
            ? config.WithInitializationGate(HoldGate, d =>
            {
                if (d.Message is not AppendDocumentTextRequest)
                    return true;
                held[d.Id] = true;
                return false;
            })
            : config;
    }

    [Fact(Timeout = 600_000)]
    public async Task AnAppendWithAnOffset_LandsOnTheNextActivation_AndItsDiscardIsTeardownNormal()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateTheDocumentAndEndItsFirstActivation(holds: 1, ct);

        var outcome = Append(offset: 10);
        await TearDownTheActivationHoldingTheAppend(ct);

        var settled = await outcome.Timeout(TestTimeouts.WriteConvergence).FirstAsync().Await(ct);
        settled.Exception.Should().BeNull("the append carries its offset, so it is asked again");
        settled.Value!.Length.Should().Be(10 + Text.Length);
        handled.Should().ContainSingle("the discarded append never ran, and the re-ask ran once");

        var discards = Discards();
        discards.Should().Contain(l => l.Level == LogLevel.Debug, "the discard is still reported");
        discards.Should().NotContain(l => l.Level >= LogLevel.Error, "nothing was lost");
    }

    [Fact(Timeout = 600_000)]
    public async Task AnAppendWithoutAnOffset_IsNotAskedAgain_AndItsDiscardStaysAnError()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateTheDocumentAndEndItsFirstActivation(holds: 1, ct);

        var outcome = Append(offset: null);
        await TearDownTheActivationHoldingTheAppend(ct);

        var settled = await outcome.Timeout(TestTimeouts.WriteConvergence).FirstAsync().Await(ct);
        settled.Exception.Should().BeOfType<DeliveryFailureException>()
            .Which.Failure!.ErrorType.Should().Be(ErrorType.ShuttingDown);
        handled.Should().BeEmpty("a second copy of this append could duplicate its text");
        Discards().Should().Contain(l => l.Level == LogLevel.Error, "this text really is lost");
    }

    [Fact(Timeout = 600_000)]
    public async Task AnAppendWhoseReasksAreSpent_Fails_AndItsLastDiscardIsAnError()
    {
        var ct = TestContext.Current.CancellationToken;
        const int attempts = DocumentLogExtensions.MaxShutdownReasks + 1;
        await CreateTheDocumentAndEndItsFirstActivation(holds: attempts, ct);

        var outcome = Append(offset: 10);
        for (var attempt = 0; attempt < attempts; attempt++)
            await TearDownTheActivationHoldingTheAppend(ct);

        var settled = await outcome.Timeout(TestTimeouts.WriteConvergence).FirstAsync().Await(ct);
        settled.Exception.Should().BeOfType<DeliveryFailureException>()
            .Which.Failure!.ErrorType.Should().Be(ErrorType.ShuttingDown);
        handled.Should().BeEmpty();
        Discards().Count(l => l.Level == LogLevel.Error).Should().Be(1,
            "only the attempt nobody follows up is reported as lost");
    }

    /// <summary>Starts the append at once; the result replays its one outcome.</summary>
    private IObservable<System.Reactive.Notification<AppendDocumentTextResponse>> Append(long? offset)
    {
        var outcome = Mesh.AppendToDocument(NodePath, Text, offset).Materialize().Replay(1);
        outcome.Connect();
        return outcome;
    }

    private async Task CreateTheDocumentAndEndItsFirstActivation(int holds, CancellationToken ct)
    {
        await NodeFactory.CreateNode(
                new MeshNode(NodeId, TestPartition) { Name = "document", NodeType = ProbeNodeType })
            .Should().Emit();
        await Mesh.GetWorkspace().GetMeshNodeStream(NodePath).Where(n => n is not null)
            .Should().Within(TestTimeouts.Convergence).Emit("the node is readable");

        var first = Mesh.GetHostedHub(new Address(NodePath), HostedHubCreation.Never);
        first.Should().NotBeNull();
        Volatile.Write(ref activationsToHold, holds);
        first!.Dispose();
        await first.DisposalCompleted.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
    }

    /// <summary>
    /// Waits until a live activation holds the append behind its gate (read off the request-fate
    /// trail, so an append still in transit is not mistaken for a parked one), then disposes it the
    /// way <c>MessageHubGrain</c> does when Orleans deactivates the grain.
    /// </summary>
    private async Task TearDownTheActivationHoldingTheAppend(CancellationToken ct)
    {
        var parked = await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .SelectMany(_ => held.Where(h => h.Value).Select(h => h.Key))
            .Where(id =>
            {
                var trail = Mesh.DescribeRequestFate(id);
                return trail.Contains("DEFERRED gates=[", StringComparison.Ordinal)
                       && trail.Contains(HoldGate, StringComparison.Ordinal);
            })
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        held[parked] = false;
        var young = Mesh.GetHostedHub(new Address(NodePath), HostedHubCreation.Never);
        young.Should().NotBeNull();
        ((MessageHub)young!).NoteDirectDisposalBy(TeardownBy,
            "DirectoryFailure — the silo holding this activation's directory registration is shutting down");
        young!.Dispose();
        await young.DisposalCompleted.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private (LogLevel Level, string Message)[] Discards()
        => log.Lines
            .Where(l => l.Message.Contains(nameof(AppendDocumentTextRequest), StringComparison.Ordinal)
                        && l.Message.Contains(TeardownBy, StringComparison.Ordinal))
            .ToArray();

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
