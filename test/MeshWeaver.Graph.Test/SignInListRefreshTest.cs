using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Logon;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The sign-in refresh of the home page's lists is the search across all partitions that a burst of sign-ins
/// repeats (Plugins#7326): a real sign-in through <see cref="LogonActionRunner"/> with the platform's own actions,
/// and a query provider that only records what was asked.
/// </summary>
public class SignInListRefreshTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly RecordingProvider _asked = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).ConfigureServices(services => services.AddSingleton<IMeshQueryProvider>(_asked));

    /// <summary>
    /// The refused search has the type of an access assignment, no scope of its own and runs for a caller. A sign-in
    /// asks exactly one such question, and it is the refresh's: CONTROL, every other sign-in action asks none.
    /// </summary>
    [Fact]
    public async Task ASignInAsksForGrantsAcrossAllPartitionsOnce_AndOnlyTheRefreshDoes()
    {
        var ct = TestContext.Current.CancellationToken;
        const string user = "signinone";
        await CreateUserAsync(user, ct);
        var runner = Mesh.ServiceProvider.GetRequiredService<LogonActionRunner>();
        var actions = Mesh.ServiceProvider.GetServices<ILogonAction>().ToArray();
        var refresh = actions.OfType<RefreshSpacePathsLogonAction>().Single();

        await Run(runner.RunFor(IdentityFor(user), actions.Where(a => a != refresh).ToArray()), ct);
        _asked.AcrossAllPartitions(user).Should().BeEmpty("no other sign-in action searches every partition for the user");

        await Run(runner.RunFor(IdentityFor(user)), ct);
        await _asked.WaitFor(user, RefreshSpacePathsLogonAction.SharedGrantsQuery(user), ct);

        _asked.AcrossAllPartitions(user).Should().Equal(
            [RefreshSpacePathsLogonAction.SpaceRootsQuery, RefreshSpacePathsLogonAction.SharedGrantsQuery(user)],
            "a sign-in asks these two questions, one after the other");
        var grants = new QueryParser().Parse(RefreshSpacePathsLogonAction.SharedGrantsQuery(user));
        grants.Scope.Should().Be(QueryScope.Exact);
        grants.CrossPartition.Should().BeTrue();
        grants.ExtractNodeType().Should().Be("AccessAssignment");
    }

    /// <summary>
    /// A burst of sign-ins: every sign-in ends while the first refresh still reads, only one refresh reads at a time,
    /// and each person gets their lists.
    /// </summary>
    [Fact]
    public async Task ABurstOfSignIns_RefreshesOneAtATime_AndNoSignInWaitsForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        string[] users = ["burstone", "bursttwo", "burstthree", "burstfour"];
        foreach (var user in users)
            await CreateUserAsync(user, ct);
        var runner = Mesh.ServiceProvider.GetRequiredService<LogonActionRunner>();
        var refresh = Mesh.ServiceProvider.GetServices<ILogonAction>().OfType<RefreshSpacePathsLogonAction>().ToArray();

        _asked.Hold();
        foreach (var user in users)
            await Run(runner.RunFor(IdentityFor(user), refresh), ct);
        await _asked.WaitFor(users[0], RefreshSpacePathsLogonAction.SpaceRootsQuery, ct);
        users.Skip(1).SelectMany(_asked.AcrossAllPartitions).Should().BeEmpty("the others wait for their turn");

        _asked.Release();
        foreach (var user in users)
            (await ProfileAsync(user, u => u.SharedPaths is { Count: > 0 }, ct)).SharedPaths.Should().Equal("Acme");
        _asked.MostAtOnce.Should().Be(1);
    }

    /// <summary>
    /// A refused read is asked again. While it stays refused, nothing is written: the previous lists stay, both of
    /// them, although the first of the two reads had answered.
    /// </summary>
    [Fact]
    public async Task ARefusedReadIsAskedAgain_AndNoListChangesUntilBothAreComplete()
    {
        var ct = TestContext.Current.CancellationToken;
        const string user = "refusedone";
        await CreateUserAsync(user, ct, new User { SpacePaths = ["Before"], SharedPaths = ["Earlier"] });
        var runner = Mesh.ServiceProvider.GetRequiredService<LogonActionRunner>();
        var refresh = new RefreshSpacePathsLogonAction { RetryDelays = [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20)] };
        var grants = RefreshSpacePathsLogonAction.SharedGrantsQuery(user);

        _asked.Refuse(grants, times: 3);
        await Run(runner.RunFor(IdentityFor(user), [refresh]), ct);
        await _asked.WaitFor(user, grants, ct, times: 3);
        // The next person's refresh gets its turn only after this one gave up.
        const string next = "refusednext";
        await CreateUserAsync(next, ct);
        await Run(runner.RunFor(IdentityFor(next), [refresh]), ct);
        await ProfileAsync(next, u => u.SharedPaths is { Count: > 0 }, ct);
        var kept = await ProfileAsync(user, _ => true, ct);
        kept.SpacePaths.Should().Equal("Before");
        kept.SharedPaths.Should().Equal("Earlier");

        _asked.Refuse(grants, times: 2);
        await Run(runner.RunFor(IdentityFor(user), [refresh]), ct);
        (await ProfileAsync(user, u => !u.SharedPaths.SequenceEqual(["Earlier"]), ct)).SharedPaths.Should().Equal("Acme");
    }

    /// <summary>A refusal is asked again; a fault that asking again cannot change is not, so the line moves on.</summary>
    [Fact]
    public async Task AFaultThatCannotChange_IsNotAskedAgain()
    {
        async Task<int> Asked(Exception fault)
        {
            var asked = 0;
            await RefreshSpacePathsLogonAction.Complete(() => { asked++; return Observable.Throw<Unit>(fault); }, [TimeSpan.Zero, TimeSpan.Zero])
                .Materialize().LastAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
            return asked;
        }

        (await Asked(new InvalidOperationException("no slot"))).Should().Be(3);
        (await Asked(new UnauthorizedAccessException())).Should().Be(1);
        (await Asked(new ArgumentException("a malformed query"))).Should().Be(1);
    }

    /// <summary>The turns themselves, on a virtual clock.</summary>
    [Fact]
    public void ARefreshThatGetsNoTurn_IsAWarning_AndTheOthersGoOn()
    {
        var clock = new TestScheduler();
        var log = new Lines();
        using var queue = new SignInRefreshQueue(log, clock, TimeSpan.FromMinutes(2));
        var ran = new List<string>();
        var first = new Subject<Unit>();
        queue.Enqueue("a", () => { ran.Add("a"); return first; });
        clock.AdvanceBy(1);
        queue.Enqueue("b", () => { ran.Add("b"); return Observable.Return(Unit.Default); });
        clock.AdvanceBy(TimeSpan.FromMinutes(1).Ticks);
        queue.Enqueue("B", () => { ran.Add("B again"); return Observable.Return(Unit.Default); });
        queue.Enqueue("c", () => { ran.Add("c"); return Observable.Throw<Unit>(new InvalidOperationException("a query text")); });
        queue.Enqueue("d", () => { ran.Add("d"); return Observable.Return(Unit.Default); });
        clock.AdvanceBy(TimeSpan.FromSeconds(90).Ticks);

        ran.Should().Equal("a");
        log.Warnings.Should().ContainSingle(line => line.Contains("lists of b were not refreshed") && line.Contains("no turn within 2 min"));

        first.OnCompleted();
        clock.AdvanceBy(10);
        ran.Should().Equal(["a", "c", "d"], "the one that gave up is gone, a person waits once, and a failure ends only its own turn");
        log.Warnings.Should().HaveCount(2);
        log.Warnings[1].Should().Contain("lists of c were not refreshed (InvalidOperationException)").And.NotContain("a query text");
    }

    /// <summary>A refresh that never ends gives its turn up, and a stopping process says what it left undone.</summary>
    [Fact]
    public void ATurnIsBounded_AndAStoppingProcessSaysWhatWaited()
    {
        var clock = new TestScheduler();
        var log = new Lines();
        var queue = new SignInRefreshQueue(log, clock, TimeSpan.FromHours(1));
        queue.Enqueue("a", Observable.Never<Unit>);
        queue.Enqueue("b", Observable.Never<Unit>);
        queue.Enqueue("c", Observable.Never<Unit>);
        clock.AdvanceBy(SignInRefreshQueue.MaxTurn.Ticks + 10);
        log.Warnings.Should().ContainSingle(line => line.Contains("lists of a were not refreshed (TimeoutException)"));

        queue.Dispose();
        log.Warnings[^1].Should().Contain("1 refresh(es) waiting and 1 running");

        var idle = new Lines();
        new SignInRefreshQueue(idle, clock, TimeSpan.FromHours(1)).Dispose();
        idle.Warnings.Should().BeEmpty("CONTROL: a process that stops with nothing waiting says nothing");
    }

    private static Task Run(IObservable<Unit> run, CancellationToken ct) =>
        run.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private static AccessContext IdentityFor(string user) =>
        new() { ObjectId = user, Name = user, Email = $"{user}@example.com" };

    private async Task CreateUserAsync(string path, CancellationToken ct, User? content = null)
    {
        var mesh = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        await Mesh.ServiceProvider.GetService<AccessService>().RunAsSystem(() => mesh.CreateNode(MeshNode.FromPath(path) with
        {
            NodeType = "User", Name = path, State = MeshNodeState.Active, Content = content ?? new User { FullName = path },
        })).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private async Task<User> ProfileAsync(string path, Func<User, bool> until, CancellationToken ct)
    {
        var node = await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n?.ContentAs<User>(Mesh.JsonSerializerOptions) is { } u && until(u))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        return node!.ContentAs<User>(Mesh.JsonSerializerOptions)!;
    }

    private sealed class Lines : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>
    /// Remembers every query with the caller it was asked for. A search for grants answers with one grant on Acme,
    /// everything else with nothing. It can hold its answers back, and refuse a query a number of times.
    /// </summary>
    private sealed class RecordingProvider : IMeshQueryProvider
    {
        private readonly ConcurrentQueue<(string User, string Query)> _all = new();
        private readonly Subject<Unit> _asked = new();
        private readonly BehaviorSubject<bool> _open = new(true);
        private readonly ConcurrentDictionary<string, int> _refusals = new();
        private readonly object _lock = new();
        private int _now;

        public int MostAtOnce { get; private set; }

        public void Hold() => _open.OnNext(false);

        public void Release() => _open.OnNext(true);

        public void Refuse(string query, int times) => _refusals[query] = times;

        public bool Matches(IReadOnlyList<string> queryNamespaces) => false;

        public IReadOnlyList<string> AcrossAllPartitions(string user) =>
            _all.Where(q => q.User == user && IsAcross(q.Query)).Select(q => q.Query).ToList();

        public Task WaitFor(string user, string query, CancellationToken ct, int times = 1) =>
            Observable.Defer(() => _asked.StartWith(Unit.Default))
                .Where(_ => AcrossAllPartitions(user).Count(q => q == query) >= times).FirstAsync()
                .Timeout(TestTimeouts.Convergence).Await(ct);

        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options) =>
            Observable.Defer(() =>
            {
                foreach (var query in request.EffectiveQueries)
                    _all.Enqueue((request.UserId ?? "", query));
                var text = request.EffectiveQueries.First();
                if (!IsAcross(text))
                {
                    _asked.OnNext(Unit.Default);
                    return Initial<T>([]);
                }
                lock (_lock)
                    MostAtOnce = Math.Max(MostAtOnce, ++_now);
                _asked.OnNext(Unit.Default);
                return _open.Where(open => open).Take(1).SelectMany(_ =>
                {
                    lock (_lock)
                        _now--;
                    if (_refusals.TryGetValue(text, out var left) && left > 0)
                    {
                        _refusals[text] = left - 1;
                        return Observable.Throw<QueryResultChange<T>>(new InvalidOperationException("no slot"));
                    }
                    return Initial<T>(text.Contains("nodeType:AccessAssignment", StringComparison.Ordinal)
                        ? [new MeshNode("grant", "Acme/_Access") { MainNode = "Acme", NodeType = "AccessAssignment" }]
                        : []);
                });
            });

        private static bool IsAcross(string query) => query.Contains(ParsedQuery.CrossPartitionQualifier, StringComparison.Ordinal);

        private static IObservable<QueryResultChange<T>> Initial<T>(MeshNode[] nodes) =>
            Observable.Return(new QueryResultChange<T> { ChangeType = QueryChangeType.Initial, Items = nodes.OfType<T>().ToArray() })
                .Concat(Observable.Never<QueryResultChange<T>>());

        public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(string basePath, string prefix, JsonSerializerOptions options,
            AutocompleteMode mode = AutocompleteMode.RelevanceFirst, int limit = 10, string? contextPath = null, string? context = null) =>
            Observable.Return<IReadOnlyCollection<QueryResult>>([]);

        public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options) => Observable.Return(default(T));
    }
}
