using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The storage adapter provider's "pipeline threw" WARNING echoes the query it was serving, like the
/// fan-in's stall warning does, and it is shipped to the log store at the same level. It must echo the
/// query's SHAPE through <see cref="QueryTextRedaction"/>, never the value of a personal predicate:
/// a directory lookup shaped <c>nodeType:User … content.email:…</c> otherwise writes a person's
/// e-mail address into the log (MeshWeaver.Plugins#6931, the family's remaining raw site after the
/// fan-in's sites were redacted).
///
/// <para>Deterministic: the in-memory store answers synchronously, the probe-read fault is injected by
/// path exactly twice, and the test resumes on the fault's own arrival and on the Initial, never on a
/// clock. The control case keeps a query with no personal data verbatim, so a redaction that scrubbed
/// the whole query would fail it.</para>
/// </summary>
public class StorageAdapterFaultLogRedactsQueryTest
{
    private static readonly JsonSerializerOptions Options = new();
    private const string Base = "acme";
    private const string Address = "someone@example.com";
    private const string Target = Base + "/x1";

    /// <summary>Records every formatted Warning+ message the provider logs.</summary>
    private sealed class RecordingLogger : ILogger<StorageAdapterMeshQueryProvider>
    {
        private ImmutableList<string> _messages = ImmutableList<string>.Empty;
        public ImmutableList<string> Messages => _messages;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                ImmutableInterlocked.Update(ref _messages, l => l.Add(formatter(state, exception)));
        }
    }

    private static async Task<string> FaultedWarningFor(string query, System.Threading.CancellationToken ct)
    {
        var adapter = new FaultInjectingStorageAdapter(new InMemoryStorageAdapter());
        await adapter.Write(new MeshNode("x1", Base) { Name = "x1", NodeType = "User" }, Options)
            .Should().Within(TestTimeouts.Convergence).Emit("write x1", cancellationToken: ct);

        var logger = new RecordingLogger();
        var provider = new StorageAdapterMeshQueryProvider(persistence: adapter, logger: logger);
        // The batched probe read faults, then its one-by-one re-read of the same path faults too —
        // that second fault is the one the provider reports as "pipeline threw" with the query.
        using var fault = adapter.FailOperations(Target, StorageLegs.Read, times: 2);

        var changes = ((IMeshQueryCore)provider)
            .Query<MeshNode>(MeshQueryRequest.FromQueries([query], "system-security"), Options)
            .Replay();
        using var connection = changes.Connect();
        await changes.Where(c => c.ChangeType == QueryChangeType.Initial)
            .Should().Within(TestTimeouts.Convergence).Emit("Initial", cancellationToken: ct);
        fault.ArrivalCount.Should().Be(2, "both read faults must actually have been injected");

        var warning = logger.Messages.FirstOrDefault(m => m.Contains("pipeline threw", StringComparison.Ordinal));
        warning.Should().NotBeNull("the injected read fault must reach the provider's 'pipeline threw' warning");
        return warning!;
    }

    /// <summary>🚨 The #6931 repro: the warning keeps the lookup's shape and loses the address.</summary>
    [Fact(Timeout = 60_000)]
    public async Task PipelineThrewWarning_RedactsTheEmailValue()
    {
        var warning = await FaultedWarningFor(
            $"path:{Target} nodeType:User content.email:{Address}", TestContext.Current.CancellationToken);

        warning.Should().NotContain(Address, "a person's e-mail address must never be written to the log");
        warning.Should().Contain("content.email:" + QueryTextRedaction.Placeholder,
            "the query's shape (the field that was matched) is what an operator needs, and it is kept");
        warning.Should().Contain("nodeType:User", "the rest of the query stays verbatim");
    }

    /// <summary>Records every formatted message (Debug included) of every logger it creates.</summary>
    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        private ImmutableList<string> _messages = ImmutableList<string>.Empty;
        public ImmutableList<string> Messages => _messages;

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => ImmutableInterlocked.Update(ref _messages, l => l.Add(formatter(state, exception)));
    }

    private sealed class NoStaticNodes : IStaticNodeProvider
    {
        public System.Collections.Generic.IEnumerable<MeshNode> GetStaticNodes() => [];
    }

    /// <summary>
    /// The static provider's per-query debug line echoes the query text AND the parsed single
    /// condition's values. For a contact-field lookup those values ARE the address, so neither may
    /// reach the log; a nodeType condition's values (the shape) are still echoed.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task StaticProviderDebugLine_EchoesNeitherTheAddressNorItsParsedValue()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new RecordingLoggerFactory();
        using var provider = new StaticNodeQueryProvider([new NoStaticNodes()], _ => true,
            new MeshConfiguration([]), factory);

        await provider.Query<MeshNode>(
                new MeshQueryRequest { Query = $"path:{Base} content.email:{Address}" }, Options)
            .Should().Within(TestTimeouts.Convergence).Emit("the lookup's Initial", cancellationToken: ct);
        await provider.Query<MeshNode>(new MeshQueryRequest { Query = $"path:{Base} nodeType:User" }, Options)
            .Should().Within(TestTimeouts.Convergence).Emit("the nodeType query's Initial", cancellationToken: ct);

        var lines = factory.Messages.Where(m => m.Contains("[StaticNodeQueryProvider] Query", StringComparison.Ordinal))
            .ToImmutableList();
        lines.Should().HaveCount(2, "each query writes its debug line, or nothing below was exercised");
        string.Join("\n", lines).Should().NotContain(Address,
            "neither the echoed query nor the echoed parsed value may carry a person's address");
        lines[1].Should().Contain("parsedCondition='User'", "a nodeType condition's value is shape, and is kept");
    }

    /// <summary>Control: a query without personal data is echoed unchanged.</summary>
    [Fact(Timeout = 60_000)]
    public async Task PipelineThrewWarning_KeepsAQueryWithoutPersonalDataVerbatim()
    {
        const string query = "path:" + Target + " nodeType:User";
        var warning = await FaultedWarningFor(query, TestContext.Current.CancellationToken);

        warning.Should().Contain(query);
        warning.Should().NotContain(QueryTextRedaction.Placeholder);
    }
}
