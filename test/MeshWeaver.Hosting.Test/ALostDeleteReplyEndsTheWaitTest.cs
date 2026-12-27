using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9279 — a delete whose reply is lost on the way back. The node is gone, the caller never
/// hears it. <see cref="IMeshService.DeleteNode"/> must end the wait by itself, after the issuing hub's
/// request timeout of silence, and the unattended GitSync attempt that asked for the removal of its own
/// empty activity must still conclude. The bound runs on the caller's virtual timeout clock.
/// </summary>
public class ALostDeleteReplyEndsTheWaitTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(60);

    private readonly ManualTimeProvider clock = new();
    private readonly WarningCapture warnings = new();
    private readonly ReplaySubject<string> dropped = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder).ConfigureServices(services =>
            services.AddSingleton<ILoggerProvider>(warnings));

    /// <summary>A caller that never receives the reply of a delete when <paramref name="losesTheReply"/>.</summary>
    private IMessageHub Caller(bool losesTheReply) => GetClient(c =>
    {
        c = ConfigureClient(c).WithRequestTimeout(Silence).WithTimeoutClock(clock);
        return losesTheReply
            ? c.AddDeliveryPipeline(p => p.AddPipeline((delivery, ct, next) =>
            {
                if (delivery.Message is not DeleteNodeResponse)
                    return next.Invoke(delivery, ct);
                dropped.OnNext(delivery.Message.ToString() ?? "");
                return Observable.Return(delivery.Processed());
            }))
            : c;
    });

    private async Task<string> SeededNode(string id)
    {
        var node = new MeshNode($"{id}{Guid.NewGuid():N}", TestPartition) { Name = id, NodeType = "Markdown" };
        await NodeFactory.CreateNode(node).Should().Within(TestTimeouts.Convergence).Emit();
        return node.Path;
    }

    /// <summary>Lets the reply get lost, then lets the caller's silence bound pass.</summary>
    private async Task LoseTheReplyAndWaitOutTheSilence()
    {
        await dropped.Should().Within(TestTimeouts.Convergence)
            .Emit("CONTROL: the delete ran and its reply really was dropped on the way to the caller");
        await clock.WhenArmed(Silence).Should().Within(TestTimeouts.Convergence)
            .Emit("the wait for the reply is bounded");
        clock.Advance(Silence);
    }

    /// <summary>The primitive: a lost reply is a named timeout, never an open wait.</summary>
    [Fact]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.RequestTimeout, "the caller's own bound ending a wait for a lost reply is the subject")]
    public async Task ADeleteWhoseReplyIsLost_EndsWithANamedTimeout()
    {
        var path = await SeededNode("lost");
        var service = Caller(losesTheReply: true).ServiceProvider.GetRequiredService<IMeshService>();

        var outcome = service.DeleteNode(path).Materialize().Take(1).Replay(1);
        using var deleting = outcome.Connect();
        await LoseTheReplyAndWaitOutTheSilence();

        var ended = await outcome.Should().Within(TestTimeouts.Convergence).Emit("the lost reply ends the wait");
        ended.Exception.Should().BeOfType<TimeoutException>();
        ended.Exception!.Message.Should().Contain("No response received").And.Contain(nameof(DeleteNodeRequest));
    }

    /// <summary>The caller the issue is about: the attempt concludes and says what it left behind.</summary>
    [Fact]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.RequestTimeout, "the caller's own bound ending a wait for a lost reply is the subject")]
    public async Task AnUnattendedAttempt_ConcludesWhenTheReplyToItsRemovalIsLost()
    {
        var activity = await SeededNode("activity");

        var outcome = Attempt(Caller(losesTheReply: true), activity).Replay(1);
        using var attempt = outcome.Connect();
        await LoseTheReplyAndWaitOutTheSilence();

        (await outcome.Should().Within(TestTimeouts.Convergence).Emit("the attempt concludes without the reply"))
            .Should().Be(activity);
        warnings.Lines.Should().ContainSingle(l => l.Contains(activity) && l.Contains("could not be removed"));
    }

    /// <summary>Negative control: a reply that arrives concludes the attempt with no clock moved and no warning.</summary>
    [Fact]
    public async Task AnUnattendedAttempt_WhoseReplyArrives_RemovesItsActivitySilently()
    {
        var activity = await SeededNode("activity");

        (await Attempt(Caller(losesTheReply: false), activity)
                .Should().Within(TestTimeouts.Convergence).Emit("the reply arrives"))
            .Should().Be(activity);
        warnings.Lines.Should().NotContain(l => l.Contains(activity));
    }

    /// <summary>An unattended attempt that found nothing to change and finished with <paramref name="activity"/>.</summary>
    private static IObservable<string> Attempt(IMessageHub hub, string activity)
        => GitHubActivityExtensions.ForgetANoOpAttempt(hub, TestPartition, concluded =>
        {
            concluded(new StaticRepoImportResult(TestPartition, "unchanged", "Skipped"));
            return Observable.Return(activity);
        });

    /// <summary>Keeps the warnings of the unattended import.</summary>
    private sealed class WarningCapture : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> lines = new();

        public IReadOnlyCollection<string> Lines => lines;

        public ILogger CreateLogger(string categoryName) =>
            categoryName == "MeshWeaver.GitSync.UnattendedImport" ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                lines.Enqueue(formatter(state, exception));
        }

        public void Dispose() { }
    }
}
