using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Issue #10475 — a compile settle waits for the COMMIT of its release, not for the create's reply.
///
/// <para>The reply is posted only after every post-creation step has finished. The settle used to
/// wait for it, so a release that was in the store at once was reported after ten seconds as one
/// that "did not land"; the re-cut then found it at the same id within milliseconds.</para>
///
/// <para>A post-creation handler for Release nodes holds the reply until the test lets it go. That
/// is the reported state: row written, answer outstanding.</para>
/// </summary>
public class AReleaseCreateIsAnsweredByItsCommitTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string HeldMarker = "ReleaseReplyHeld";

    /// <summary>Holds the reply of every Release create under <see cref="HeldMarker"/>.</summary>
    private sealed class HoldingReleaseHandler : INodePostCreationHandler
    {
        private readonly ReplaySubject<string> entered = new(1);
        private readonly AsyncSubject<Unit> letGo = new();

        public IObservable<string> Entered => entered;

        public bool Finished { get; private set; }

        public void LetGo()
        {
            letGo.OnNext(Unit.Default);
            letGo.OnCompleted();
        }

        public string NodeType => GraphNodeTypeNames.Release;

        public bool Matches(MeshNode createdNode) =>
            string.Equals(createdNode.NodeType, GraphNodeTypeNames.Release, StringComparison.Ordinal)
            && createdNode.Path.Contains(HeldMarker, StringComparison.Ordinal);

        public IObservable<Unit> Handle(MeshNode createdNode, string? createdBy) => Observable.Defer(() =>
        {
            entered.OnNext(createdNode.Path);
            return letGo.Do(_ => Finished = true);
        });
    }

    // Field initializers run before the base constructor calls ConfigureMesh.
    private readonly HoldingReleaseHandler holding = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(services => services.AddSingleton<INodePostCreationHandler>(holding));

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private static ImmutableDictionary<string, long> Sources(string typePath, long version) =>
        ImmutableDictionary<string, long>.Empty.Add($"{typePath}/Source/Page", version);

    private static NodeCompilationResult Built(string typePath) => new(
        AssemblyLocation: $"/cache/{typePath.Replace('/', '_')}/Page.dll",
        NodeTypeConfigurations: [],
        CompiledSources: Sources(typePath, 20),
        Collection: "local",
        ContentPath: $"{typePath.Replace('/', '_')}/v20-c004e001-a5631ace11c6.dll",
        Version: 20);

    /// <summary>A consumed release request and a release cut for the previous build.</summary>
    private static NodeTypeDefinition Consumed(string typePath) => new()
    {
        Configuration = "config => config",
        CompilationStatus = CompilationStatus.Compiling,
        RequestedReleaseAt = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
        LastReleaseRequestHandledAt = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
        LastCompiledVersion = 15,
        LatestAssemblyCollection = "local",
        LatestAssemblyPath = $"{typePath.Replace('/', '_')}/v15-c004e001-838a58440794.dll",
        LatestReleasePath = $"{typePath}/Release/20261201075900-g0RDQ68Z",
        CompiledSources = Sources(typePath, 15),
    };

    private async Task<MeshNode> SeedTypeAsync(string typePath)
    {
        var typeNode = MeshNode.FromPath(typePath) with
        {
            Name = typePath,
            NodeType = MeshNode.NodeTypePath,
            State = MeshNodeState.Active,
            Content = Consumed(typePath),
        };
        await MeshService.CreateNode(typeNode)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the NodeType whose release is cut must exist",
                cancellationToken: TestContext.Current.CancellationToken);
        return typeNode;
    }

    /// <summary>
    /// The reported case. The release is committed and its reply is held: the outcome must be
    /// "landed" while the handler is still holding.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ACommittedRelease_WhoseReplyIsHeld_IsReportedLanded()
    {
        var typePath = $"{TestPartition}/{HeldMarker}{Guid.NewGuid().ToString("N")[..8]}";
        var typeNode = await SeedTypeAsync(typePath);
        var result = Built(typePath);
        try
        {
            var outcome = await NodeTypeBuildState
                .TryCreateReleaseNode(Mesh, typePath, result, typeNode, activityPath: null, logger: null)
                .Should().Within(TestTimeouts.Convergence)
                .Emit("the create always answers", cancellationToken: TestContext.Current.CancellationToken);

            outcome.Failure.Should().BeNull("the row is in the store, so the release landed");
            outcome.ReleasePath.Should().EndWith("-" + NodeTypeBuildState.ContentHashOf(result));

            // The control: the reply really was held. Without it the case would prove nothing.
            var heldAt = await holding.Entered
                .Should().Within(TestTimeouts.Convergence)
                .Emit("the post-creation step must have run",
                    cancellationToken: TestContext.Current.CancellationToken);
            heldAt.Should().Be(outcome.ReleasePath);
            holding.Finished.Should().BeFalse("the outcome must not have waited for the post-creation step");
        }
        finally
        {
            holding.LetGo();
        }
    }

    /// <summary>
    /// An expired wait that the re-cut repairs is no fault: a Warning that says what happens next,
    /// and no Error. The type names the new release when the settle ends.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AnExpiredWait_ThatTheRecutRepairs_WritesNoError()
    {
        var (settle, log) = await RestoreAfterAsync(
            ReleaseFailureClass.Expired, TestContext.Current.CancellationToken);

        settle.ReleasePath.Should().NotBeNull();
        log.Should().NotContain(l => l.Level >= LogLevel.Error,
            "nothing is broken: the release exists and the type will name it");
        log.Should().Contain(l => l.Level == LogLevel.Warning
            && l.Message.Contains("[ReleasePostCondition]", StringComparison.Ordinal)
            && l.Message.Contains("an Error line follows only if", StringComparison.Ordinal));
    }

    /// <summary>
    /// The negative control: a REFUSED create stays an Error, also when the re-cut as System
    /// repairs the release. The refusal itself is what somebody has to look at.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ARefusedCreate_StaysAnError_EvenWhenTheRecutRepairsIt()
    {
        var (settle, log) = await RestoreAfterAsync(
            ReleaseFailureClass.Refused, TestContext.Current.CancellationToken);

        settle.ReleasePath.Should().NotBeNull();
        log.Should().Contain(l => l.Level == LogLevel.Error
            && l.Message.Contains("[ReleasePostCondition]", StringComparison.Ordinal));
    }

    private async Task<(ReleasePostCondition.Settle Settle, ImmutableArray<(LogLevel Level, string Message)> Log)>
        RestoreAfterAsync(string failureClass, System.Threading.CancellationToken cancellationToken)
    {
        var typePath = $"{TestPartition}/ReleaseRecut{failureClass}{Guid.NewGuid().ToString("N")[..8]}";
        var typeNode = await SeedTypeAsync(typePath);
        var result = Built(typePath);
        var attempted = $"{typePath}/{GraphNodeTypeNames.ReleaseSegment}/{DateTime.UtcNow:yyyyMMddHHmmss}-"
                        + NodeTypeBuildState.ContentHashOf(result);
        var log = new RecordingLogger();
        var settle = await ReleasePostCondition
            .Restore(Mesh, typePath, result, typeNode, activityPath: null,
                NodeTypeBuildState.ReleaseCreateOutcome.Failed("the first attempt's reason", attempted, failureClass),
                log)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("Restore always answers exactly once", cancellationToken: cancellationToken);
        settle.ReleasePath.Should().Be(attempted, "the re-cut reuses the first attempt's id");
        return (settle, [.. log.Lines]);
    }

    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
