using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>An owner's write that fails is retried a bounded number of times, then says why on the node</b>
/// (<c>BoundedOwnerWrite</c>): the install record folding the facts stated on it
/// (<see cref="InstallRecordGate"/>), and the restart coordinator folding its facts and recording the
/// restart lane's answer (<see cref="PackageRestartCoordinator"/>). The facts do not change when the
/// write fails, so nothing else wakes the owner. The failure is real: a commit guard
/// (<see cref="IEntityCommitGuard"/>) refuses the owner's own commit. Negative control (measured): with
/// the failure only logged, every test here that fails a commit goes red.
/// </summary>
public class AFailedOwnerWriteIsRetriedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly FailingCommits commits = new();
    private int restarts;

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddPluginCatalog()
        .AddFaultInjectingStorageOverTheChain()
        .ConfigureServices(services => services
            .AddSingleton<IEntityCommitGuard>(commits)
            .AddSingleton(new OwnerWriteBackoff([TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40)]))
            .AddSingleton<IModuleActivationRestart>(_ => new CountingRestart(this)));

    private const int Attempts = 3;

    private sealed class CountingRestart(AFailedOwnerWriteIsRetriedTest test) : IModuleActivationRestart
    {
        public IObservable<ModuleRestartOutcome> RequestRestart(string reason) => Observable.Defer(() =>
        {
            Interlocked.Increment(ref test.restarts);
            return Observable.Return(new ModuleRestartOutcome(ModuleRestartKinds.Restarted, "rolled (test)"));
        });
    }

    /// <summary>Refuses the owner's fold, or its recording of a restart's outcome, a set number of times.</summary>
    private sealed class FailingCommits : IEntityCommitGuard
    {
        public const string Reason = "this commit fails (test fault)";
        public int FailFolds;
        public int FailRecordings;
        public int Failed;
        public volatile bool FailEvenTheReason;

        public string? Refusal(string collection, object? before, object after, string ownerPath, AccessContext? writer, JsonSerializerOptions options)
        {
            if (before is not MeshNode was || after is not MeshNode now)
                return null;
            if (string.Equals(now.NodeType, PackageInstaller.PackageNodeType, StringComparison.Ordinal))
                return was.ContentAs<PackageManifest>(options)?.RecordFacts is { Count: > 0 }
                       && now.ContentAs<PackageManifest>(options) is { RecordFacts: null, OwnerFault: null }
                    ? Fail(ref FailFolds)
                    : null;
            if (!string.Equals(now.NodeType, PackageRestartCoordinator.NodeType, StringComparison.Ordinal)
                || was.ContentAs<PackageRestartCoordinatorState>(options) is not { } old
                || now.ContentAs<PackageRestartCoordinatorState>(options) is not { } next)
                return null;
            if (old.Facts is { Count: > 0 } && next.Facts is null)
                return Fail(ref FailFolds);
            return InFlight(old) && !InFlight(next)
                   && (FailEvenTheReason || !next.Log.Any(l => l.Contains("was not decided", StringComparison.Ordinal)))
                ? Fail(ref FailRecordings)
                : null;
        }

        private static bool InFlight(PackageRestartCoordinatorState state) =>
            state.Dispatches?.Values.Any(d => d.State == PackageRestartDispatchState.Dispatching) == true;

        private string? Fail(ref int budget)
        {
            if (Volatile.Read(ref budget) <= 0)
                return null;
            Interlocked.Decrement(ref budget);
            Interlocked.Increment(ref Failed);
            return Reason;
        }
    }

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private static string RecordPath(string id) => $"{PackageInstaller.InstalledPartition}/{id}";

    private Task<MeshNode> Write(string id, string version, string intent, CancellationToken ct) =>
        InstallRecordGate.Write(Mesh, MeshNode.FromPath(RecordPath(id)) with
            {
                NodeType = PackageInstaller.PackageNodeType,
                Name = id,
                State = MeshNodeState.Active,
                Content = new PackageManifest { Id = id, Name = id, Source = "Plugins", Version = version, TargetPartition = id },
            }, intent, NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private Task<T> Live<T>(string path, Func<T, bool> until, CancellationToken ct) where T : class =>
        Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path))
            .Select(n => n.ContentAs<T>(Mesh.JsonSerializerOptions))
            .OfType<T>().Where(until)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private Task<PackageRestartCoordinatorState> Coordinator(Func<PackageRestartCoordinatorState, bool> until, CancellationToken ct) =>
        Live(PackageRestartCoordinator.Path, until, ct);

    private Task<PackageRestartDispatch?> Ready(string request, CancellationToken ct) =>
        PackageRestartCoordinator.Ready(Mesh, request, "Acme.Retired.Module", "test", NullLogger.Instance, TestTimeouts.Convergence)
            .Await(ct);

    /// <summary>An install whose fold fails once is applied; its writer never sees the failure.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnInstallWhoseFoldFailsOnce_IsApplied()
    {
        var ct = TestContext.Current.CancellationToken;
        await Write("FoldOnce", "1.0.0", PackageRecordWriteIntent.CreateAllowed, ct);
        Volatile.Write(ref commits.FailFolds, 1);

        var written = await Write("FoldOnce", "1.1.0", PackageRecordWriteIntent.Restamp, ct);

        Assert.Equal("1.1.0", written.ContentAs<PackageManifest>(Mesh.JsonSerializerOptions)!.Version);
        Assert.Equal(1, Volatile.Read(ref commits.Failed));
    }

    /// <summary>A fold that keeps failing ends after its last attempt: the writer hears the reason, the
    /// record shows it, nothing it was told failed is applied later, and the next good fold clears it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnInstallWhoseFoldKeepsFailing_EndsWithTheReasonOnTheRecord()
    {
        var ct = TestContext.Current.CancellationToken;
        await Write("FoldNever", "1.0.0", PackageRecordWriteIntent.CreateAllowed, ct);
        Volatile.Write(ref commits.FailFolds, int.MaxValue);

        var refused = await Assert.ThrowsAsync<PackageRecordWriteRefusedException>(
            () => Write("FoldNever", "1.1.0", PackageRecordWriteIntent.Restamp, ct));
        Assert.Contains(FailingCommits.Reason, refused.Reason);
        var record = await Live<PackageManifest>(RecordPath("FoldNever"), r => r.OwnerFault is not null, ct);
        Assert.Contains(FailingCommits.Reason, record.OwnerFault!.Detail);
        Assert.Null(record.RecordFacts);
        Assert.Equal(Attempts, Volatile.Read(ref commits.Failed));

        Volatile.Write(ref commits.FailFolds, 0);
        Assert.Null(await InstallRecordGate.BeginRetirement(Mesh, "FoldNever", "Admin/_PackageUninstall/req", "test", NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct));
        var healed = await Live<PackageManifest>(RecordPath("FoldNever"), r => r.RetiringBy is not null, ct);
        Assert.Equal("1.0.0", healed.Version);
        Assert.Null(healed.OwnerFault);
    }

    /// <summary>A release of a retirement is never lost with the facts the owner gave up on.</summary>
    [Fact]
    public void GivingUp_KeepsARelease()
    {
        var options = new JsonSerializerOptions();
        var node = MeshNode.FromPath(RecordPath("Kept")) with
        {
            Content = new PackageManifest
            {
                RetiringBy = new PackageRetirement("r", null, DateTimeOffset.UtcNow),
                RecordFacts = ImmutableDictionary<string, PackageRecordFact>.Empty
                    .Add("end", new PackageRecordFact { Kind = PackageRecordFactKind.End, Request = "r" })
                    .Add("stamp", new PackageRecordFact { Kind = PackageRecordFactKind.Stamp }),
            },
        };
        var given = (PackageManifest)InstallRecordGate.GiveUp(node, new InvalidOperationException("why"), options, DateTimeOffset.UtcNow).Content!;
        Assert.Equal(["end"], given.RecordFacts!.Keys);
        Assert.True(given.FactOutcomes!["stamp"].Transient);
        Assert.False(given.FactOutcomes["end"].Applied);

        // The answer it was given does not stop the next fold: the release is applied and answered so.
        var folded = (PackageManifest)InstallRecordGate.Fold(node with { Content = given }, options, DateTimeOffset.UtcNow).Content!;
        Assert.Null(folded.RetiringBy);
        Assert.Null(folded.RecordFacts);
        Assert.True(folded.FactOutcomes!["end"].Applied);
    }

    /// <summary>A release that could not be applied faults, so an uninstall never says "released" of a
    /// package that is not; the next fold on the record releases it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AReleaseThatCannotBeApplied_IsNotReportedAsReleased_AndIsAppliedLater()
    {
        var ct = TestContext.Current.CancellationToken;
        const string request = "Admin/_PackageUninstall/req-release";
        await Write("Release", "1.0.0", PackageRecordWriteIntent.CreateAllowed, ct);
        Assert.Null(await InstallRecordGate.BeginRetirement(Mesh, "Release", request, "test", NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct));
        Volatile.Write(ref commits.FailFolds, int.MaxValue);

        await Assert.ThrowsAsync<PackageRecordWriteRefusedException>(
            () => InstallRecordGate.EndRetirement(Mesh, "Release", request, NullLogger.Instance).Timeout(TestTimeouts.Convergence).Await(ct));

        Volatile.Write(ref commits.FailFolds, 0);
        await Write("Release", "1.1.0", PackageRecordWriteIntent.Restamp, ct);
        Assert.Null((await Live<PackageManifest>(RecordPath("Release"), r => r.Version == "1.1.0", ct)).RetiringBy);
    }

    /// <summary>A restart whose facts fail to fold once is still asked for, once.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARestartWhoseFoldFailsOnce_IsAskedForOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        Volatile.Write(ref commits.FailFolds, 1);

        var dispatch = await Ready("Admin/_PackageUninstall/req-once", ct);

        Assert.Equal(PackageRestartDispatchState.Accepted, dispatch?.State);
        Assert.Equal(1, Volatile.Read(ref commits.Failed));
        Assert.Equal(1, Volatile.Read(ref restarts));
    }

    /// <summary>Facts that keep failing to fold end with the reason in the coordinator's log, and stay:
    /// the reconcile pass, past the pending budget, gets the restart asked for.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARestartWhoseFoldKeepsFailing_SaysWhy_AndTheReconcilePassAsksForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        Volatile.Write(ref commits.FailFolds, int.MaxValue);
        await PackageRestartCoordinator.StateReady(Mesh, "Admin/_PackageUninstall/req-never", "Acme.Retired.Module", "test", NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var stuck = await Coordinator(s => s.Log.Any(l => l.Contains(FailingCommits.Reason, StringComparison.Ordinal)), ct);
        Assert.Single(stuck.Facts!);
        Assert.Equal(Attempts, Volatile.Read(ref commits.Failed));
        Assert.Equal(0, Volatile.Read(ref restarts));

        Volatile.Write(ref commits.FailFolds, 0);
        await PackageRestartCoordinator.RetryFaulted(Mesh, TimeSpan.FromMinutes(30), DateTimeOffset.UtcNow + PackageRestartCoordinator.PendingBudget)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        await Coordinator(s => PackageRestartCoordinator.DispatchFor(s, "Admin/_PackageUninstall/req-never")?.State
                               == PackageRestartDispatchState.Accepted, ct);
        Assert.Equal(1, Volatile.Read(ref restarts));
    }

    /// <summary>The restart lane's answer that cannot be recorded is recorded on a later attempt, or, after
    /// the last one, without the next decision — never by asking the lane again, and never leaving the
    /// dispatch in flight, which would hold back every later restart.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(1)]
    [InlineData(Attempts)]
    public async Task ARestartAnswerThatFailsToBeRecorded_HoldsBackNoLaterRestart(int failures)
    {
        var ct = TestContext.Current.CancellationToken;
        Volatile.Write(ref commits.FailRecordings, failures);

        var first = await Ready("Admin/_PackageUninstall/req-answer", ct);
        Assert.Equal(PackageRestartDispatchState.Accepted, first?.State);
        Assert.Equal(failures, Volatile.Read(ref commits.Failed));
        Assert.Equal(1, Volatile.Read(ref restarts));
        var state = await Coordinator(_ => true, ct);
        Assert.Equal(failures == Attempts, state.Log.Any(l => l.Contains("was not decided", StringComparison.Ordinal)));

        Assert.Equal(PackageRestartDispatchState.Accepted, (await Ready("Admin/_PackageUninstall/req-later", ct))?.State);
        Assert.Equal(2, Volatile.Read(ref restarts));
    }

    /// <summary>When not even the reason can be written the dispatch stays in flight; the reconcile pass
    /// ends it past the budget, and the request that waited behind it gets its restart.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ARestartAnswerNeverRecorded_IsEndedByTheReconcilePass()
    {
        var ct = TestContext.Current.CancellationToken;
        commits.FailEvenTheReason = true;
        Volatile.Write(ref commits.FailRecordings, Attempts + 1);
        await PackageRestartCoordinator.StateReady(Mesh, "Admin/_PackageUninstall/req-lost", "Acme.Retired.Module", "test", NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        SpinWait.SpinUntil(() => Volatile.Read(ref commits.Failed) == Attempts + 1, TestTimeouts.Convergence)
            .Should().BeTrue("the recording and its reason all failed");
        await PackageRestartCoordinator.StateReady(Mesh, "Admin/_PackageUninstall/req-behind", "Acme.Other.Module", "test", NullLogger.Instance)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        await Coordinator(s => s.Facts is null && s.Members?.GetValueOrDefault("Admin/_PackageUninstall/req-behind")?.State
                               == PackageRestartMemberState.Ready, ct);
        Assert.Equal(1, Volatile.Read(ref restarts));

        await PackageRestartCoordinator.RetryFaulted(Mesh, TimeSpan.FromMinutes(30), DateTimeOffset.UtcNow + PackageRestartCoordinator.PendingBudget)
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var state = await Coordinator(s => PackageRestartCoordinator.DispatchFor(s, "Admin/_PackageUninstall/req-behind")?.State
                                           == PackageRestartDispatchState.Accepted, ct);
        Assert.Equal(PackageRestartDispatchState.Interrupted,
            PackageRestartCoordinator.DispatchFor(state, "Admin/_PackageUninstall/req-lost")?.State);
        Assert.Equal(2, Volatile.Read(ref restarts));
    }

    /// <summary>
    /// What a failed STORE write does, measured: it is not this failure. The owner's own commit is in
    /// memory and does not wait for the store, so the fold runs; the writer, whose statement is
    /// acknowledged from the store, is told at once and nothing hangs.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AFailedStoreWrite_IsToldToTheWriter_AndDoesNotStopTheFold()
    {
        var ct = TestContext.Current.CancellationToken;
        await Write("StoreOnce", "1.0.0", PackageRecordWriteIntent.CreateAllowed, ct);
        var injector = Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();
        // Down for every write of the record, never for one: a background service writes this record too
        // (the auto-update policy), and a one-shot fault can be spent on it.
        using var down = injector.FailOperations(RecordPath("StoreOnce"), StorageLegs.Write,
            _ => new InvalidOperationException("the store is down (test fault)"));

        var told = await InstallRecordGate.Write(Mesh, (await Access.RunAsSystem(() => Mesh.GetMeshNodeStream(RecordPath("StoreOnce")))
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct)) with
            {
                Content = new PackageManifest { Id = "StoreOnce", Name = "StoreOnce", Source = "Plugins", Version = "1.1.0", TargetPartition = "StoreOnce" },
            }, PackageRecordWriteIntent.Restamp, NullLogger.Instance)
            .Select(_ => (Exception?)null).Catch((Exception ex) => Observable.Return<Exception?>(ex))
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var record = await Live<PackageManifest>(RecordPath("StoreOnce"), r => r.Version == "1.1.0" && r.RecordFacts is null, ct);
        Assert.Null(record.OwnerFault);
        Assert.NotNull(told);
        Assert.Contains("the store is down", told.ToString());
    }
}
