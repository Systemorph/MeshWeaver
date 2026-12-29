using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Systemorph/MeshWeaver.Plugins#9070: an import that orders replicas first READS the record of what
/// each one declares. While that record's owner is recycling, every probe is refused
/// <see cref="ErrorType.ShuttingDown"/> and the read ends in <see cref="AddressRecyclingException"/>.
/// The replica yields, as it must, but a recycling address is a state that passes, not a failure of the
/// record: it is a Warning. A record that is really broken stays an Error.
/// </summary>
public class ARecyclingDeclarationRecordTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>The budget of one read of the record.</summary>
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(10);

    /// <summary>The mesh's read budgets run on this clock, so the test ends them instead of waiting 30 s.</summary>
    private readonly ManualTimeProvider clock = new();

    /// <summary>How many reads of the record its recycling owner has refused.</summary>
    private readonly BehaviorSubject<int> probes = new(0);
    private readonly Lifetime lifetime = new();

    protected override bool ShareMeshAcrossTests => false;

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).ConfigureServices(services => services
            .AddSingleton(new ReadBudgetClock(clock))
            .AddSingleton<IHostApplicationLifetime>(lifetime));

    private sealed class Lifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
    }

    private sealed class Catalogue(string partition) : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;
        public bool DeclaredByReplica => true;
        public IReadOnlyList<MeshNode> EnumerateSourceNodes() => [];
    }

    private sealed class Cluster(params string[] alive) : IClusterMembership
    {
        public string LocalIdentity => "me";
        public ClusterMemberState StateOf(string identity) =>
            alive.Contains(identity) ? ClusterMemberState.Alive : ClusterMemberState.Gone;
        public IReadOnlyCollection<string>? AliveMembers => alive;
    }

    private sealed class LineLog : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Text, Exception? Fault)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue((logLevel, formatter(state, exception), exception));
    }

    private Task<string?> Declare(string partition, LineLog log, Func<MeshNode, IObservable<int>> write, CancellationToken ct, params string[] alive) =>
        Mesh.DeclareImport(new Catalogue(partition), "F",
                new ImportingReplica(new Cluster(alive), DateTimeOffset.UnixEpoch), write, log)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    /// <summary>The record's owner while it recycles: it refuses every read.</summary>
    private void TheRecordsOwnerRecycles(string partition) =>
        Mesh.GetHostedHub(new Address($"{partition}/_Activity/{ImportDeclarations.NodeId}"), c => c
            .WithHandler<GetDataRequest>((hub, request) =>
            {
                probes.OnNext(probes.Value + 1);
                hub.Post(new DeliveryFailure(request)
                {
                    ErrorType = ErrorType.ShuttingDown,
                    Message = $"Hub {hub.Address} is shutting down",
                }, o => o.ResponseFor(request));
                return request.Processed();
            }));

    /// <summary>Ends the read budget of each of the <paramref name="reads"/> attempts as it is armed.</summary>
    private async Task SpendTheReadBudgets(int reads, CancellationToken ct)
    {
        var refused = 0;
        for (var i = 0; i < reads; i++)
        {
            await clock.WhenArmed(ReadBudget).Timeout(TestTimeouts.Convergence).FirstAsync()
                .Await(ct);
            // The re-probe proves the reader has received the refusal of the first one.
            await probes.Where(n => n >= refused + 2).Timeout(TestTimeouts.Convergence).FirstAsync()
                .Await(ct);
            clock.Advance(ReadBudget);
            refused = probes.Value;
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecordWhoseOwnerIsRecycling_MakesTheReplicaYield_WithAWarning(bool thisProcessIsLeaving)
    {
        var ct = TestContext.Current.CancellationToken;
        var p = NewPartition();
        TheRecordsOwnerRecycles(p);
        if (thisProcessIsLeaving)
            lifetime.StopApplication();
        var log = new LineLog();
        var writes = 0;

        // A leaving process must not import either, not even as the last member.
        var outcome = Declare(p, log, _ =>
        {
            writes++;
            return Observable.Return(1);
        }, ct, thisProcessIsLeaving ? ["me"] : ["me", "other"]);
        await SpendTheReadBudgets(3, ct);

        (await outcome).Should().Be(StaticRepoImportResult.OrderUnknownOutcome);
        writes.Should().Be(0, "a record that could not be read is not overwritten");
        foreach (var line in log.Lines)
            Output.WriteLine($"{line.Level}: {line.Text} [{line.Fault?.GetType().Name}]");
        var said = log.Lines.Should().ContainSingle().Which;
        said.Fault.Should().BeOfType<AddressRecyclingException>("PRECONDITION: the reported exception");
        said.Level.Should().Be(LogLevel.Warning);
    }

    /// <summary>The write half: the owner refused the upsert because its address is recycling.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AWriteRefusedByARecyclingOwner_IsAWarningToo()
    {
        var log = new LineLog();
        var outcome = await Declare(NewPartition(), log, _ => Observable.Throw<int>(
            new StaticRepoImporter.UpsertRefusedException("refused", NodeUpsertRejectionReason.AddressRecycling)),
            TestContext.Current.CancellationToken, "me", "other");

        outcome.Should().Be(StaticRepoImportResult.OrderUnknownOutcome);
        log.Lines.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    /// <summary>Control: any other refusal is a defect and stays an Error.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AWriteRefusedForAnotherReason_StaysAnError()
    {
        var log = new LineLog();
        var outcome = await Declare(NewPartition(), log, _ => Observable.Throw<int>(
            new StaticRepoImporter.UpsertRefusedException("refused", NodeUpsertRejectionReason.ValidationFailed)),
            TestContext.Current.CancellationToken, "me", "other");

        outcome.Should().Be(StaticRepoImportResult.OrderUnknownOutcome);
        log.Lines.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Error);
    }

    private static string NewPartition() => "Rc" + Guid.NewGuid().ToString("N")[..8];
}
