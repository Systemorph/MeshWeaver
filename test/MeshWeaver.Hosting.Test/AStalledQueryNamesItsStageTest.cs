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
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver.Plugins#8335: a query whose rows' access check never answered was reported only as "the
/// provider did not answer". The check has a bound and a warning of its own, but the fan-in's bound is
/// inside it and always elapses first, so that warning never appeared for a first answer. The stall
/// terminal now reports the inner state itself: the log names the node type, the validator and the kinds
/// of permission input still missing, and the exception, which reaches the caller, names only a stage
/// that is the same whether or not a row they may not read exists.
/// </summary>
public class AStalledQueryNamesItsStageTest : MonolithMeshTestBase
{
    private const string Declared = "the stall terminal's own report is what this test reads";

    /// <summary>Stands for a person's home: nothing below may print it from a row.</summary>
    private const string Home = "homeofaperson";
    private const string Row = "privatething";

    private readonly StallLines stalls = new();
    private readonly SilentFor silentForever = new(NeverAnswered);

    public AStalledQueryNamesItsStageTest(ITestOutputHelper output) : base(output) { }

    /// <summary>The base mesh plus a provider that never answers the policy read of one partition.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => ConfigureMeshBase(builder)
        .ConfigureServices(services => services
            .AddSingleton<ILoggerProvider>(stalls)
            .AddSingleton<IMeshQueryProvider>(new SilentFor($"path:{Home} scope:descendants id:_Policy"))
            .AddSingleton<IMeshQueryProvider>(silentForever));

    /// <summary>The stall rung is an eighth of this; the bound is the subject.</summary>
    private static MeshOperationOptions ShortLadder => new() { Timeout = TimeSpan.FromSeconds(4) };

    [Fact(Timeout = 240_000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.QueryInitial, Declared)]
    public async Task ACheckThatNeverAnswers_IsNamedInTheLog_AndNotToTheCaller()
    {
        var ct = TestContext.Current.CancellationToken;

        var (fault, line) = await Stall(new SilentCheck(), ct);

        line.Should().Contain("checking access to rows; 1 of 1 check(s) have not answered")
            .And.Contain("1 of node type '…/Diary' in " + nameof(SilentCheck));
        var stage = line[line.IndexOf("Stage reached:", StringComparison.Ordinal)..];
        stage.Should().NotContain(Home, "neither the row's path nor its NodeType's partition is printed")
            .And.NotContain(Row);

        fault.Stage.Should().Be($"{typeof(StorageAdapterMeshQueryProvider).FullName} was {SecuredRead}");
        fault.Message.Should().Contain(SecuredRead)
            .And.NotContain("Diary").And.NotContain(nameof(SilentCheck)).And.NotContain("checking access");
    }

    /// <summary>
    /// The missing permission input is named by KIND, and only when it is one this row is decided from.
    /// </summary>
    [Fact(Timeout = 240_000)]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.QueryInitial, Declared)]
    public async Task TheMissingPermissionInput_IsNamedByKind()
    {
        var ct = TestContext.Current.CancellationToken;
        var cache = (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        using var asked = cache.GetQuery(SecurityQueries.PartitionPoliciesQueryId(Home), Mesh.JsonSerializerOptions,
                SecurityQueries.PartitionPolicies(Home))
            .Subscribe(_ => { }, _ => { });

        cache.UnansweredFoldInputs(In(Home)).Should().Contain("access policies");
        cache.UnansweredFoldInputs(In("another")).Should().NotContain("access policies",
            "that partition's rows are not decided from this one's policies");

        var (fault, line) = await Stall(new SilentCheck(), ct);

        line.Should().Contain("Permission inputs still without an answer:").And.Contain("access policies");
        fault.Message.Should().NotContain("access policies", "the caller is not told what the check was waiting for");
    }

    /// <summary>
    /// The caller's stage is one sentence for "a row was read and is being checked" and "nothing was read":
    /// a different one would tell them that a row they may not read is there. The log keeps them apart.
    /// </summary>
    [Fact]
    public void TheCallersStage_IsTheSame_WithAndWithoutARow()
    {
        var progress = new InitialProgress(secured: true, _ => []);
        progress.ReadStarts();
        var withoutARow = (Caller: progress.StageForCaller, Log: progress.DescribeForLog());

        var check = progress.CheckStarts(new MeshNode(Row, Home) { NodeType = "Markdown" });
        progress.StageForCaller.Should().Be(withoutARow.Caller).And.Be(SecuredRead);
        progress.DescribeForLog().Should().NotBe(withoutARow.Log);

        check.Done();
        progress.DescribeForLog().Should().Contain("all 1 access check(s) started so far have answered");
    }

    /// <summary>Every permission-fold id has a kind of its own, and no kind repeats what the id carries.</summary>
    [Fact]
    public void EveryPermissionInput_HasAKind_ThatNamesNoPartition()
    {
        string[] ids =
        [
            .. SecurityQueries.PartitionAnchoredQueryIds(Home), AccountLocks.QueryId, SecurityQueries.RolesQueryId,
            SecurityQueries.MembershipsQueryId, SecurityQueries.GrantRulesQueryId, SecurityQueries.AllAssignmentsQueryId,
            SecurityQueries.GatedNodesQueryIdPrefix + Home + "/Thing",
        ];
        foreach (var id in ids)
            SecurityQueries.InputKind(id).Should().NotBe(SecurityQueries.InputKind("unknown"), id).And.NotContain(Home);
    }

    private static IReadOnlySet<string> In(params string[] partitions)
        => partitions.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// "None is waiting" is said only when it is so (MeshWeaver#9975): rows of more partitions than the line
    /// names node types are all asked about, and a lookup that could not be made is not an empty one.
    /// </summary>
    [Fact]
    public void NoInputIsWaiting_IsSaidOnlyWhenEveryPartitionWasAsked()
    {
        string Line(Func<IReadOnlySet<string>, IReadOnlyCollection<string>?> unanswered)
        {
            var progress = new InitialProgress(secured: true, unanswered);
            progress.ReadStarts();
            for (var i = 0; i < 12; i++)
                progress.CheckStarts(new MeshNode(Row, $"{Home}{i}") { NodeType = "Markdown" });
            return progress.DescribeForLog();
        }

        for (var i = 0; i < 12; i++)
        {
            var waiting = $"{Home}{i}";
            Line(partitions => partitions.Contains(waiting) ? ["access policies"] : [])
                .Should().EndWith("Permission inputs still without an answer: access policies", waiting)
                .And.NotContain(Home);
        }
        Line(_ => []).Should().Contain("No permission input shared by the whole mesh");
        Line(_ => null).Should().Contain("could not be looked up").And.NotContain("No permission input");
    }

    /// <summary>
    /// The Admin partition's inputs decide whether the reader administers the platform, so a row anywhere may
    /// wait for them: they are not "another partition's" (MeshWeaver#9975).
    /// </summary>
    [Fact]
    public async Task AnUnansweredAdminInput_IsNamedForARowAnywhere()
    {
        var ct = TestContext.Current.CancellationToken;
        var cache = (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        cache.UnansweredFoldInputs(In("another")).Should().NotContain("repository sync configuration");
        using var asked = cache.GetQuery(SecurityQueries.PartitionSyncConfigQueryId("Admin"), Mesh.JsonSerializerOptions, NeverAnswered)
            .Subscribe(_ => { }, _ => { });

        // The input counts as awaited from the subscribe on. What has to be waited for is that the provider
        // which never answers is the one being asked: without it the query completes, empty, within
        // milliseconds, and the assertion held only while it was faster than that (MeshWeaver#10000).
        await silentForever.Asked.Should().Within(TestTimeouts.Convergence)
            .Emit("the provider that never answers is asked", ct);
        cache.UnansweredFoldInputs(In("another")).Should().Contain("repository sync configuration");
    }

    private const string NeverAnswered = "path:nobodyanswersthis scope:exact";

    private const string SecuredRead = "reading rows and deciding which of them may be shown";

    /// <summary>Queries one existing row whose check is <paramref name="check"/>, until the stall terminal.</summary>
    private async Task<(QueryProviderStalledException Fault, string Line)> Stall(INodeValidator check, CancellationToken ct)
    {
        var options = new JsonSerializerOptions();
        var store = new InMemoryStorageAdapter();
        await store.Write(new MeshNode(Row, Home) { Name = Row, NodeType = $"{Home}/Diary" }, options)
            .Should().Within(TestTimeouts.Convergence).Emit("write the row", cancellationToken: ct);
        var provider = new StorageAdapterMeshQueryProvider(
            persistence: store,
            nodeValidators: [new Lazy<INodeValidator>(() => check)],
            services: Mesh.ServiceProvider);
        var query = new MeshQuery([provider], hub: Mesh, ShortLadder);

        var terminal = await query
            .Query<MeshNode>(new MeshQueryRequest { Query = $"path:{Home}/{Row}", UserId = "reader" })
            .Materialize()
            .Where(n => n.Kind == NotificationKind.OnError)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("a check that never answers must reach the stall terminal", ct);
        var fault = terminal.Exception.Should().BeOfType<QueryProviderStalledException>().Which;
        return (fault, stalls.Lines.Where(l => l.Contains($"path:{Home}/{Row}", StringComparison.Ordinal))
            .Should().ContainSingle("the warning is written once, before the fault").Which);
    }

    /// <summary>A Read check that is asked and never answers.</summary>
    private sealed class SilentCheck : INodeValidator
    {
        public IReadOnlyCollection<NodeOperation> SupportedOperations { get; } = [NodeOperation.Read];

        public IObservable<NodeValidationResult> Validate(NodeValidationContext context)
            => Observable.Never<NodeValidationResult>();
    }

    /// <summary>Never answers one query and owns nothing of any other.</summary>
    private sealed class SilentFor(string queryPart) : IMeshQueryProvider
    {
        private readonly System.Reactive.Subjects.AsyncSubject<Unit> asked = new();

        /// <summary>One name per query: the fan-in keeps ONE provider of a name and drops the others.</summary>
        public string Name => $"{nameof(SilentFor)} {queryPart}";

        /// <summary>Emits once this provider has been asked the query it never answers.</summary>
        public IObservable<Unit> Asked => asked;

        public bool Matches(IReadOnlyList<string> queryNamespaces) => true;

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        {
            if (!request.EffectiveQueries.Any(q => q.Contains(queryPart, StringComparison.OrdinalIgnoreCase)))
                return Observable.Return(new QueryResultChange<T>
                {
                    ChangeType = QueryChangeType.Initial,
                    Items = Array.Empty<T>(),
                    Timestamp = DateTimeOffset.UtcNow,
                });
            asked.OnNext(Unit.Default);
            asked.OnCompleted();
            return Observable.Never<QueryResultChange<T>>();
        }

        public IObservable<IReadOnlyCollection<QueryResult>> Query(MeshQueryRequest request, JsonSerializerOptions options)
            => Observable.Return((IReadOnlyCollection<QueryResult>)Array.Empty<QueryResult>());

        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
            string basePath, string prefix, JsonSerializerOptions options,
            AutocompleteMode mode = AutocompleteMode.RelevanceFirst, int limit = 10,
            string? contextPath = null, string? context = null)
            => Observable.Return((IReadOnlyCollection<QueryResult>)Array.Empty<QueryResult>());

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
