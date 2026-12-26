using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// #10195: every <see cref="IMeshService"/> write is cold, so a call nobody subscribes does NOTHING —
/// and must say so on <c>MeshWeaver.Mesh.RequireSubscribe</c>, as <c>MeshNodeStreamHandle.Update</c>
/// always did. Before, a forgotten create left no warning, no log line and no node: exactly what a node
/// nobody asked for looks like.
/// </summary>
public class AnUnsubscribedNodeWriteSaysSoTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly GuardLines guard = new();

    /// <summary>Captures the guard's channel from every logger the mesh creates.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder)
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(guard));

    private IMeshService Service => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    /// <summary>The verbs, each called and dropped. The name is what the warning must carry.</summary>
    public static TheoryData<string> Verbs =>
    [
        nameof(IMeshService.CreateNode),
        nameof(IMeshService.CreateNodes),
        nameof(IMeshService.UpdateNode),
        nameof(IMeshService.CreateOrUpdateNode),
        nameof(IMeshService.DeleteNode),
        nameof(IMeshService.CopyNode),
    ];

    [Theory]
    [MemberData(nameof(Verbs))]
    public void AVerbThatIsNeverSubscribed_IsNamedOnTheGuardsChannel(string verb)
    {
        CallAndDrop(Service, verb);
        Collect();

        guard.Lines.Should().ContainSingle(line => line.Contains($"{nameof(IMeshService)}.{verb}("),
            "a dropped {0} did nothing, and nothing else in the platform can say so", verb);
    }

    /// <summary>
    /// Negative control: a create that IS subscribed lands and reports nothing. Without it a guard that
    /// warned about every write would pass the cases above.
    /// </summary>
    [Fact]
    public async Task ASubscribedCreate_LandsAndReportsNothing()
    {
        var node = await CreateSubscribed(Service).Should().Within(TestTimeouts.Convergence)
            .Emit(cancellationToken: TestContext.Current.CancellationToken);
        node.Path.Should().Be($"{TestPartition}/subscribed");
        Collect();

        guard.Lines.Should().NotContain(line => line.Contains($"{nameof(IMeshService)}.{nameof(IMeshService.CreateNode)}("));
    }

    private static MeshNode Node(string id) => new(id, TestPartition) { Name = id, NodeType = "Markdown" };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IObservable<MeshNode> CreateSubscribed(IMeshService service) =>
        service.CreateNode(Node("subscribed")).Take(1);

    // Its own frame, never inlined: the returned observable must be unreachable when Collect runs.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CallAndDrop(IMeshService service, string verb)
    {
        object dropped = verb switch
        {
            nameof(IMeshService.CreateNode) => service.CreateNode(Node("dropped")),
            nameof(IMeshService.CreateNodes) => service.CreateNodes([Node("dropped")]),
            nameof(IMeshService.UpdateNode) => service.UpdateNode(Node("dropped")),
            nameof(IMeshService.CreateOrUpdateNode) => service.CreateOrUpdateNode(Node("dropped")),
            nameof(IMeshService.DeleteNode) => service.DeleteNode($"{TestPartition}/dropped"),
            nameof(IMeshService.CopyNode) => service.CopyNode($"{TestPartition}/dropped", $"{TestPartition}/copy"),
            _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, "not a write verb"),
        };
        GC.KeepAlive(dropped);
    }

    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private sealed class GuardLines : ILoggerProvider
    {
        private const string Channel = "MeshWeaver.Mesh.RequireSubscribe";
        private readonly ConcurrentQueue<string> lines = new();

        internal string[] Lines => lines.ToArray();

        public ILogger CreateLogger(string categoryName) => new Capturing(categoryName == Channel ? lines : null);

        public void Dispose() { }

        private sealed class Capturing(ConcurrentQueue<string>? sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => sink is not null && logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                    sink?.Enqueue(formatter(state, exception));
            }
        }
    }
}
