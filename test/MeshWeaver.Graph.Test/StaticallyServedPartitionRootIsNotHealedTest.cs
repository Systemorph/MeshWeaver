using System.Collections.Concurrent;
using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A child create into a partition whose ROOT is served by a static node provider must not try to
/// heal that root (#9626). <c>ApiToken</c> is the case of record: its root is the static NodeType
/// node, which carries neither a NodeType nor Content, so the bootstrap called it unusable and
/// created a <c>Space</c> root there. The create path then refused that heal as a static/durable
/// claim collision ("[CreateNode] REFUSED ApiToken: … SERVED BY A STATIC NODE PROVIDER …"), a
/// Warning that named the wrong path and the wrong cure, on every token mint. A heal can never write
/// where configuration claims the path, so a served static root counts as present.
/// </summary>
public class StaticallyServedPartitionRootIsNotHealedTest : MonolithMeshTestBase
{
    private readonly CollisionCapture _capture = new();

    public StaticallyServedPartitionRootIsNotHealedTest(ITestOutputHelper output) : base(output)
    {
        Services.AddLogging(l => l.Services.AddSingleton<ILoggerProvider>(_capture));
    }

    private static TimeSpan Budget => TestTimeouts.Convergence;

    [Fact(Timeout = 120_000)]
    public async Task AnIndexWriteIntoTheApiTokenPartition_DoesNotHealItsStaticRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        const string hash = "9626aaaabbbbccccdddd";

        var created = await access.RunAsSystem(() => NodeFactory.CreateNode(
                new MeshNode(hash[..12], ApiTokenVerdict.IndexNamespace)
                {
                    Name = "API Token: static root",
                    NodeType = ApiTokenNodeType.NodeType,
                    Content = new ApiTokenIndex { TokenHash = hash, TokenPath = "someone/ApiToken/x" },
                }))
            .Should().Within(Budget).Emit("the index write itself must land", ct);
        created.Path.Should().Be($"{ApiTokenVerdict.IndexNamespace}/{hash[..12]}");

        _capture.Collisions.Should().BeEmpty(
            "a partition root served by a static provider is configuration; the bootstrap must not "
            + "attempt a Space root there, so the create path never has a collision to refuse");
    }

    private sealed class CollisionCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Collisions { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Sink(this);

        public void Dispose() { }

        private sealed class Sink(CollisionCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Warning)
                    return;
                var text = formatter(state, exception);
                if (text.Contains("static/durable claim collision", StringComparison.Ordinal))
                    owner.Collisions.Enqueue(text);
            }
        }
    }
}
