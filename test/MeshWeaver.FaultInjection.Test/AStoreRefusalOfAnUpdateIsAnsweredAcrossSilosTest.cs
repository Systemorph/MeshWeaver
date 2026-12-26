using System;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Orleans.Test;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Hosting;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// #10282 — the store refuses an update for good, and the writer sits on ANOTHER process than the node's
/// owner. Two silos write the same node at the same moment, pass after pass, while the store refuses every
/// write of it: the owner's memory runs ahead of the store and each writer's base is older than the
/// owner's, which is the write conflict the report shows. Every writer must hear the refusal promptly.
/// <para>Without the fix a writer was sometimes told SUCCESS here: the owner merged the other writer's
/// refused text, found this writer's change already in its memory and had nothing left to do. That took
/// between a dozen and some thousand passes, so this test covers the race only by chance; the certain
/// cases are in <c>AStoreRefusalOfAnUpdateIsAnsweredTest</c>.</para>
/// <para>The conflict is a race between the two writers, so the passes go on until one was seen; a run
/// without a single conflict fails its control instead of passing for a shape it never had.</para>
/// </summary>
public class AStoreRefusalOfAnUpdateIsAnsweredAcrossSilosTest(
    AStoreRefusalOfAnUpdateIsAnsweredAcrossSilosTest.Cluster mesh, ITestOutputHelper output)
    : IClassFixture<AStoreRefusalOfAnUpdateIsAnsweredAcrossSilosTest.Cluster>
{
    /// <summary>Its own two silos.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(ConflictCountingSilo);

        /// <summary>How often an owner answered a writer of either silo with a write conflict.</summary>
        public int Conflicts => Enumerable.Range(0, SiloCount)
            .Sum(i => Silo(i).GetRequiredService<ConflictCounter>().Count);
    }

    /// <summary>A silo that counts the conflicts its writers are answered with.</summary>
    public class ConflictCountingSilo : FaultInjectionSiloConfigurator
    {
        /// <inheritdoc />
        public override void Configure(ISiloBuilder siloBuilder)
        {
            base.Configure(siloBuilder);
            siloBuilder.ConfigureServices(services =>
            {
                services.AddSingleton<ConflictCounter>();
                services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<ConflictCounter>());
            });
        }
    }

    /// <summary>Counts the writer's own report of a conflict (<c>OWNER_NACK_REENQUEUE … code=Conflict</c>):
    /// the re-attempt is internal to the writer, so its log line is the only place it shows.</summary>
    public sealed class ConflictCounter : ILoggerProvider, ILogger
    {
        private int _count;

        /// <summary>The conflicts seen so far.</summary>
        public int Count => Volatile.Read(ref _count);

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
            if (!IsEnabled(logLevel))
                return;
            var text = formatter(state, exception);
            if (text.Contains("OWNER_NACK_REENQUEUE", StringComparison.Ordinal)
                && text.Contains("code=Conflict", StringComparison.Ordinal))
                Interlocked.Increment(ref _count);
        }

        /// <inheritdoc />
        public void Dispose() { }
    }

    /// <summary>Well inside the 30 s the reported writer waited.</summary>
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(15);

    private static MeshNode Page(string path, string text) => MeshNode.FromPath(path) with
    {
        Name = text,
        Description = text,
        NodeType = "Markdown",
        State = MeshNodeState.Active,
        Content = new MarkdownContent { Content = text },
    };

    private Task<Notification<MeshNode>> Upsert(int silo, MeshNode node, CancellationToken ct) =>
        mesh.Silo(silo).GetRequiredService<AccessService>()
            .RunAsSystem(() => mesh.Silo(silo).GetRequiredService<IMeshService>().CreateOrUpdateNode(node))
            .Take(1).Materialize().Take(1)
            .Should().Within(Prompt).Emit($"the writer on silo {silo} is answered", ct);

    [Fact(Timeout = 240_000)]
    public async Task WritersOnBothSilos_HearTheRefusal()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"refused{Guid.NewGuid().ToString("N")[..8]}";
        var first = await Upsert(0, Page(path, "v1"), ct);
        first.Kind.Should().Be(NotificationKind.OnNext, "CONTROL: the store takes the first write: " + first.Exception);
        (await Upsert(1, Page(path, "v2"), ct)).Kind.Should().Be(NotificationKind.OnNext, "CONTROL: and one from the other silo");

        var conflictsBefore = mesh.Conflicts;
        using (var refused0 = mesh.Storage(0).RefuseWritesAsJudged(path))
        using (var refused1 = mesh.Storage(1).RefuseWritesAsJudged(path))
        {
            for (var pass = 1; pass <= 500 || (pass <= 1000 && mesh.Conflicts == conflictsBefore); pass++)
            {
                var clock = Stopwatch.StartNew();
                var answers = await Task.WhenAll(
                    Upsert(0, Page(path, $"a{pass}"), ct), Upsert(1, Page(path, $"b{pass}"), ct));
                output.WriteLine($"pass {pass}, conflicts {mesh.Conflicts}: {clock.ElapsedMilliseconds} ms; " + string.Join(" | ",
                    answers.Select(a => $"{a.Kind} {a.Exception?.GetType().Name}: {a.Exception?.Message}")));
                foreach (var answer in answers)
                {
                    answer.Kind.Should().Be(NotificationKind.OnError, $"pass {pass}: the store holds nothing of this write");
                    answer.Exception!.Message.Should().Contain("the store refused the write", $"pass {pass}: the cause reaches the writer");
                }
            }
            (refused0.ArrivalCount + refused1.ArrivalCount).Should().BeGreaterThan(0, "CONTROL: the store refused writes");
            (mesh.Conflicts - conflictsBefore).Should().BeGreaterThan(0, "CONTROL: a writer met the owner's conflict on its way to the refusal");
            mesh.Stored(path)!.Name.Should().Be("v2", "CONTROL: nothing of the refused writes was stored");
        }
        (await Upsert(1, Page(path, "good"), ct)).Kind.Should().Be(NotificationKind.OnNext, "a content the store takes is written again");
        mesh.Stored(path)!.Name.Should().Be("good");
    }
}
