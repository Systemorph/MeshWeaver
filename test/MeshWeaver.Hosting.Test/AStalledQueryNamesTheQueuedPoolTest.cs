using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver.Plugins#8116: the stall terminal's warning named the provider and the ThreadPool, but
/// not whether an I/O pool had work queued, so a provider waiting for a slot read exactly like one
/// waiting on its database. The warning now carries the pool reading, taken when the terminal runs.
/// </summary>
public class AStalledQueryNamesTheQueuedPoolTest : HubTestBase
{
    private const string PoolName = "pg:stall-reading";
    private const string Declared = "the stall terminal's own warning is what this test reads";

    private readonly StallLines stalls = new();

    /// <summary>Registers the pools the reading enumerates and the sink the warning is read from.</summary>
    public AStalledQueryNamesTheQueuedPoolTest(ITestOutputHelper output) : base(output)
    {
        Services.AddSingleton(_ => new IoPoolRegistry());
        Services.AddLogging(l => l.Services.AddSingleton<ILoggerProvider>(stalls));
    }

    /// <summary>The configured ladder; the stall rung is an eighth of it. The bound is the subject.</summary>
    private static MeshOperationOptions ShortLadder => new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>
    /// The queued pool is named, with its cap, on both terminals that arm the probe differently: the
    /// lone-provider branch and the merge.
    /// </summary>
    [Theory(Timeout = 240_000)]
    [InlineData(1)]
    [InlineData(2)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.QueryInitial, Declared)]
    public async Task TheWarning_NamesAPoolThatHadWorkQueued(int providers)
    {
        var pool = Mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>().Get(PoolName);
        var release = 0;
        IObservable<int> Park() => pool.InvokeBlocking(ct =>
        {
            SpinWait.SpinUntil(
                () => Volatile.Read(ref release) != 0 || ct.IsCancellationRequested, TestTimeouts.Convergence);
            return 0;
        });

        using var holding = Park().Subscribe(_ => { }, _ => { });
        using var queued = Park().Subscribe(_ => { }, _ => { });
        try
        {
            SpinWait.SpinUntil(() => pool.CurrentlyWaiting > 0, TestTimeouts.Convergence);
            pool.CurrentlyWaiting.Should().BeGreaterThan(0, "the second leaf must queue behind the cap of one");

            var line = await StallLine(providers, TestContext.Current.CancellationToken);

            line.Should().Contain(IoPoolQueueReport.QueuedPrefix);
            line.Should().Contain($"{PoolName}(cap 1)", "a queue is only readable beside its pool and cap");
        }
        finally
        {
            Volatile.Write(ref release, 1);
        }
    }

    /// <summary>
    /// 🚨 THE CONTROL. The same stall with the pool present and idle: the warning says nothing was
    /// queued at that instant and names no pool. Without it, a line that always named a pool would pass.
    /// </summary>
    [Fact(Timeout = 240_000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.QueryInitial, Declared)]
    public async Task AnIdlePool_IsNotNamed()
    {
        Mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>().Get(PoolName);

        var line = await StallLine(providers: 2, TestContext.Current.CancellationToken);

        line.Should().NotContain(PoolName);
        line.Should().Contain(IoPoolQueueReport.NothingQueuedNow,
            "an instant with no baseline must not claim to cover the whole window");
    }

    /// <summary>
    /// The warning says who asked, on both terminals that arm the probe differently, so a reading can tell two
    /// callers of the same query text apart. A caller that gave no name is said to be unnamed.
    /// </summary>
    [Theory(Timeout = 240_000)]
    [InlineData(1, "NightlySweep", "asked by NightlySweep")]
    [InlineData(2, "NightlySweep", "asked by NightlySweep")]
    [InlineData(1, null, "asked by an unnamed caller")]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.QueryInitial, Declared)]
    public async Task TheWarning_NamesWhoAsked(int providers, string? caller, string expected)
        => (await StallLine(providers, TestContext.Current.CancellationToken, caller))
            .Should().Contain($"for query 'nodeType:Markdown' (user 'reader') {expected}");

    /// <summary>The snapshot fan-out behind <c>Query(request)</c> arms its own probe, and names who asked too.</summary>
    [Fact(Timeout = 240_000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.QueryInitial, Declared)]
    public async Task TheSnapshotFanOut_NamesWhoAsked()
    {
        var query = new MeshQuery([new SilentProvider("silent-0"), new SilentProvider("silent-1")], hub: Mesh, ShortLadder);

        var terminal = await query
            .Query(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 10, UserId = "reader" }.AskedBy("NightlySweep"))
            .Materialize()
            .Where(n => n.Kind == NotificationKind.OnError)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("a provider that never answers must reach the stall terminal", TestContext.Current.CancellationToken);

        terminal.Exception.Should().BeOfType<QueryProviderStalledException>();
        stalls.Lines.Should().ContainSingle().Which.Should().Contain("asked by NightlySweep");
    }

    /// <summary>Runs a query whose providers never answer and returns the warning it terminated with.</summary>
    private async Task<string> StallLine(int providers, CancellationToken cancellationToken, string? caller = null)
    {
        var query = new MeshQuery(
            Enumerable.Range(0, providers).Select(i => new SilentProvider($"silent-{i}")).ToArray(),
            hub: Mesh, ShortLadder);

        var terminal = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 10, UserId = "reader", Caller = caller },
                new JsonSerializerOptions())
            .Materialize()
            .Where(n => n.Kind == NotificationKind.OnError)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("a provider that never answers must reach the stall terminal", cancellationToken);
        terminal.Exception.Should().BeOfType<QueryProviderStalledException>();

        return stalls.Lines.Should().ContainSingle("the warning is written once, before the fault").Which;
    }

    /// <summary>A provider that is subscribed and never heard from again.</summary>
    private sealed class SilentProvider(string name) : IMeshQueryProvider
    {
        public string Name => name;

        public bool Matches(IReadOnlyList<string> queryNamespaces) => true;

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
            => Observable.Never<QueryResultChange<T>>();

        public IObservable<IReadOnlyCollection<QueryResult>> Query(MeshQueryRequest request, JsonSerializerOptions options)
            => Observable.Never<IReadOnlyCollection<QueryResult>>();

        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
            string basePath, string prefix, JsonSerializerOptions options,
            AutocompleteMode mode = AutocompleteMode.RelevanceFirst, int limit = 10,
            string? contextPath = null, string? context = null)
            => Observable.Never<IReadOnlyCollection<QueryResult>>();

        public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options)
            => Observable.Return<T?>(default);
    }

    /// <summary>Records the stall warnings, from whichever logger writes them.</summary>
    private sealed class StallLines : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> lines = new();

        public string[] Lines => lines.ToArray();

        public ILogger CreateLogger(string categoryName) => new Capturing(lines);

        public void Dispose() { }

        private sealed class Capturing(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var line = formatter(state, exception);
                if (line.Contains("did not emit an Initial", StringComparison.Ordinal))
                    lines.Enqueue(line);
            }
        }
    }
}
