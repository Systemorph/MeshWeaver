using System;
using System.Data.Common;
using System.Net.Sockets;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The re-run primitive behind MeshWeaver#7066, in isolation: a finite job that faulted on a
/// TRANSIENT store fault runs again on the store's recovery signal (or a bounded timer racing it),
/// and anything else surfaces unchanged. The end-to-end reproduction through the real hosted service
/// and the real mesh is <c>AWarmUpSweepRerunsWhenTheStoreRecoversTest</c> (MeshWeaver.FaultInjection.Test).
/// </summary>
public class StoreRecoveryRerunTest
{
    private sealed class RefusedException(string message, Exception inner) : DbException(message, inner)
    {
        public override bool IsTransient => true;
    }

    private static Exception Refused() =>
        new RefusedException("Failed to connect to 10.0.0.1:5432", new SocketException(111));

    /// <summary>StoreReachability's evidence sources: the change feed reconnected, or the store announced a commit.</summary>
    private const bool Reconnect = true;
    private const bool Commit = false;

    private static readonly StoreRecoveryRerunPolicy NoTimer = new() { MaxTimedReruns = 0 };

    [HubFact]
    public async Task ATransientFault_IsReRun_OnTheStoresRecoverySignal()
    {
        var ct = TestContext.Current.CancellationToken;
        var gaps = new Subject<bool>();
        var scheduled = new ReplaySubject<StoreRecoveryRerunScheduled>();
        var attempts = 0;
        var result = new AsyncSubject<string>();

        using var run = StoreRecoveryRerun.RerunOnStoreRecovery(
                attempt =>
                {
                    Interlocked.Increment(ref attempts);
                    return attempt == 0
                        ? Observable.Throw<string>(Refused())
                        : Observable.Return($"attempt {attempt}");
                },
                gaps, NoTimer, System.Reactive.Concurrency.Scheduler.Immediate, scheduled.OnNext)
            .Subscribe(result);

        var pending = await scheduled.Take(1)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the re-run must be ANNOUNCED before it waits, so the gap is never silent", ct);
        pending.Rerun.Should().Be(1);
        pending.Backoff.Should().BeNull("no timed re-run is allowed — only the store's signal");
        pending.Fault.Should().BeOfType<RefusedException>();
        Volatile.Read(ref attempts).Should().Be(1, "nothing re-runs before the store has recovered");

        gaps.OnNext(Reconnect);

        var value = await result
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the store's recovery signal re-runs the job, and the re-run completes it", ct);
        value.Should().Be("attempt 1");
        Volatile.Read(ref attempts).Should().Be(2);
    }

    [HubFact]
    public async Task ARecoveryDeclaredWhileTheFaultIsBeingRecorded_IsNotLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var gaps = new Subject<bool>();
        var result = new AsyncSubject<string>();

        // The signal arrives INSIDE the caller's recording of the fault — the earliest instant it can.
        using var run = StoreRecoveryRerun.RerunOnStoreRecovery(
                attempt => attempt == 0
                    ? Observable.Throw<string>(Refused())
                    : Observable.Return("re-ran"),
                gaps, NoTimer, System.Reactive.Concurrency.Scheduler.Immediate, _ => gaps.OnNext(Reconnect))
            .Subscribe(result);

        (await result.Should().Within(TestTimeouts.Convergence)
                .Emit("a recovery declared while the fault is recorded must still re-run the job", ct))
            .Should().Be("re-ran");
    }

    [HubFact]
    public void TheTimer_RacesTheSignal_ForTheTimedReRunsOnly_ThenOnlyTheSignalCanReRun()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var scheduler = new TestScheduler();
        var gaps = new Subject<bool>();
        var announced = System.Collections.Immutable.ImmutableList<StoreRecoveryRerunScheduled>.Empty;
        var attempts = 0;
        var policy = new StoreRecoveryRerunPolicy { MaxTimedReruns = 2, Backoff = n => TimeSpan.FromSeconds(n) };

        using var run = StoreRecoveryRerun.RerunOnStoreRecovery(
                _ =>
                {
                    Interlocked.Increment(ref attempts);
                    return Observable.Throw<Unit>(Refused());
                },
                gaps, policy, scheduler, a => announced = announced.Add(a))
            .Subscribe(_ => { }, _ => { });

        attempts.Should().Be(1);
        scheduler.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        attempts.Should().Be(2, "timed re-run 1 fires after its 1 s backoff");
        scheduler.AdvanceBy(TimeSpan.FromSeconds(2).Ticks);
        attempts.Should().Be(3, "timed re-run 2 fires after its 2 s backoff");
        scheduler.AdvanceBy(TimeSpan.FromHours(1).Ticks);
        attempts.Should().Be(3, "the timed re-runs are spent: no clock re-runs the job again");
        announced[^1].Backoff.Should().BeNull();
        announced[^1].Trigger.Should().Contain("no clock");

        gaps.OnNext(Reconnect);
        attempts.Should().Be(4, "the store's recovery signal still re-runs it — the fault is never final");
    }

    [HubFact]
    public async Task ANonTransientFault_SurfacesUnchanged_AndIsNeverReRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var gaps = new Subject<bool>();
        var announced = 0;
        var attempts = 0;
        var terminal = new AsyncSubject<Exception>();

        using var run = StoreRecoveryRerun.RerunOnStoreRecovery(
                _ =>
                {
                    Interlocked.Increment(ref attempts);
                    return Observable.Throw<Unit>(new InvalidOperationException("CS0103: a real defect"));
                },
                gaps, StoreRecoveryRerunPolicy.Default, System.Reactive.Concurrency.Scheduler.Immediate,
                _ => Interlocked.Increment(ref announced))
            .Subscribe(_ => { }, ex => { terminal.OnNext(ex); terminal.OnCompleted(); });

        (await terminal.Should().Within(TestTimeouts.Convergence)
                .Emit("a defect ends the job on its first occurrence", ct))
            .Should().BeOfType<InvalidOperationException>();
        gaps.OnNext(Reconnect);
        Volatile.Read(ref attempts).Should().Be(1, "re-running a defect only repeats it");
        Volatile.Read(ref announced).Should().Be(0);
    }

    /// <summary>
    /// A reconnect that lands while the attempt is still IN FLIGHT — the feed never replays it — is
    /// retained, and the re-run starts the moment that attempt faults (StoreReachability's rule).
    /// </summary>
    [HubFact]
    public async Task EvidenceThatArrivesDuringTheFaultedAttempt_StartsTheReRunAtOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var evidence = new Subject<bool>();
        var announced = new ReplaySubject<StoreRecoveryRerunScheduled>();
        var result = new AsyncSubject<string>();

        using var run = StoreRecoveryRerun.RerunOnStoreRecovery(
                attempt => attempt == 0
                    ? Observable.Defer(() =>
                    {
                        evidence.OnNext(Reconnect); // the store came back while this attempt was failing
                        return Observable.Throw<string>(Refused());
                    })
                    : Observable.Return("re-ran"),
                evidence, NoTimer, System.Reactive.Concurrency.Scheduler.Immediate, announced.OnNext)
            .Subscribe(result);

        (await result.Should().Within(TestTimeouts.Convergence)
                .Emit("a reconnect retained from the faulted attempt must re-run it with no further evidence", ct))
            .Should().Be("re-ran");
        var scheduled = await announced.Take(1).Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);
        scheduled.EvidenceAlreadyIn.Should().BeTrue();
        scheduled.Trigger.Should().StartWith("now");
    }

    /// <summary>
    /// A re-run STARTED BY A COMMIT that meets the same fault shows a commit is not evidence for this
    /// job, so later commits start nothing — only a reconnect does. A busy mesh cannot become a loop.
    /// </summary>
    [HubFact]
    public void ACommitStartedReRunThatFailsAgain_DisprovesCommits_ButAReconnectStillCounts()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var evidence = new Subject<bool>();
        var announced = System.Collections.Immutable.ImmutableList<StoreRecoveryRerunScheduled>.Empty;
        var attempts = 0;

        using var run = StoreRecoveryRerun.RerunOnStoreRecovery(
                _ =>
                {
                    Interlocked.Increment(ref attempts);
                    return Observable.Throw<Unit>(Refused());
                },
                evidence, NoTimer, System.Reactive.Concurrency.Scheduler.Immediate, a => announced = announced.Add(a))
            .Subscribe(_ => { }, _ => { });

        attempts.Should().Be(1);
        evidence.OnNext(Commit);
        attempts.Should().Be(2, "a commit the store announced is evidence it answers again");
        announced[^1].CommitsCount.Should().BeFalse("that commit-started re-run met the same fault");
        evidence.OnNext(Commit);
        evidence.OnNext(Commit);
        attempts.Should().Be(2, "commits are disproved for this job: they must not drive a re-run loop");
        evidence.OnNext(Reconnect);
        attempts.Should().Be(3, "a reconnect is still evidence");
    }

    /// <summary>
    /// A recovery watch is de-duplicated only while it is LIVE (review on #7088): once it ended — it
    /// saw its recovery, or it faulted — a later regression of the same type gets a fresh watch.
    /// </summary>
    [Fact]
    public void ARecoveryWatch_IsReplaced_AfterItCompletes_AndAfterItFaults()
    {
        using var watches = new RecoveryWatchSet();
        var started = 0;
        var ends = System.Collections.Immutable.ImmutableList<Action>.Empty;
        IDisposable Start(Action ended)
        {
            started++;
            ends = ends.Add(ended);
            return System.Reactive.Disposables.Disposable.Empty;
        }

        watches.Watch("Crm/Contact", Start).Should().BeTrue();
        watches.Watch("Crm/Contact", Start).Should().BeFalse("a live watch is not duplicated by a re-run");
        started.Should().Be(1);

        ends[0](); // it saw its recovery (Take(1) completed)
        watches.IsWatching("Crm/Contact").Should().BeFalse();
        watches.Watch("Crm/Contact", Start).Should().BeTrue("the type regressed again: it needs a fresh watch");

        ends[1](); // the watch faulted during the outage
        watches.Watch("Crm/Contact", Start).Should().BeTrue("a faulted watch must not suppress its replacement");
        started.Should().Be(3);

        ends[0](); // a LATE end of an old watch must not remove the live one
        watches.IsWatching("Crm/Contact").Should().BeTrue();
    }

    /// <summary>
    /// The real watch tells its owner when it ends on a fault — the path that used to leave the type
    /// marked as watched for good (review on #7088).
    /// </summary>
    [Fact]
    public void TheRealWatch_ReportsItsEnd_SoTheSetFreesTheType()
    {
        using var watches = new RecoveryWatchSet();
        var faulting = Observable.Throw<string>(new InvalidOperationException("read fault"));
        watches.Watch("Crm/Contact", ended => faulting.Finally(ended).Subscribe(_ => { }, _ => { }))
            .Should().BeTrue();
        watches.IsWatching("Crm/Contact").Should().BeFalse("the watch ended on its fault and left the set");
    }

    /// <summary>
    /// A re-run RE-SEEDS before it sweeps (review on #7088): the fault that refused the pod discarded
    /// the first seeding's held adoption stamps, so they are offered again before the sweep relies on
    /// this process's retained adoptions. The first run sweeps alone — boot seeding preceded it.
    /// </summary>
    [Fact]
    public void AReRun_MarksItself_ThenReSeeds_ThenSweeps()
    {
        var order = System.Collections.Immutable.ImmutableList<string>.Empty;
        IObservable<int> Reseed() => Observable.Defer(() => { order = order.Add("seed"); return Observable.Return(3); });
        IObservable<string> Sweep() => Observable.Defer(() => { order = order.Add("sweep"); return Observable.Return("ok"); });

        DynamicTypePreWarmerHostedService.SweepAttempt(0, n => order = order.Add($"begin {n}"), Reseed, Sweep)
            .Subscribe(_ => { }, _ => { });
        order.Should().Equal("sweep");

        order = order.Clear();
        DynamicTypePreWarmerHostedService.SweepAttempt(2, n => order = order.Add($"begin {n}"), Reseed, Sweep)
            .Subscribe(_ => { }, _ => { });
        order.Should().Equal("begin 2", "seed", "sweep");
    }

    /// <summary>
    /// A regression recorded by the faulted attempt, whose recovery watch then died in the outage, is
    /// RETRACTED when the re-run measures that same type usable on this image (review on #7088).
    /// Without that, a successful re-run left the pod Regressed for good.
    /// </summary>
    [Fact]
    public void ASuccessfulReRunOutcome_RetractsTheRegressionTheFaultedAttemptRecorded()
    {
        var gate = new NodeTypeBakeGateState { GatesReadiness = true };
        gate.MarkRunning("enumerating dynamic NodeTypes");
        gate.MarkOutcome(new PreWarmOutcome("Crm/Contact", PreWarmStatus.CompileError, "CS0103 against a half-read source set"));
        gate.Phase.Should().Be(BakePhase.Regressed);
        gate.MarkFaulted("transient store fault — re-runs when the store answers again");
        // …its recovery watch faulted during the outage: nothing else will ever retract it.
        gate.MarkRerunning("re-running the NodeType sweep (re-run 1)");

        gate.MarkOutcome(new PreWarmOutcome("Crm/Contact", PreWarmStatus.Compiled));
        gate.MarkComplete("baked");

        gate.Regressions.Should().BeEmpty("the re-run measured the type usable on this image");
        gate.Retracted.Keys.Should().Contain("Crm/Contact");
        gate.Phase.Should().Be(BakePhase.Complete);
        gate.ReadinessGranted.Should().BeTrue();
    }

    /// <summary>
    /// The health detail names each type by its LATEST measurement on this pod. The lists that hold no
    /// readiness were only ever added to, so a type the faulted attempt filed there stayed named after
    /// the re-run had built it, and stood in two lists after the re-run had judged it differently.
    /// </summary>
    /// <param name="first">What the faulted attempt said about the type.</param>
    /// <param name="hadABuild">Whether the type had a working build to regress from.</param>
    [Theory]
    [InlineData(PreWarmStatus.CompileError, true)]
    [InlineData(PreWarmStatus.CompileError, false)]
    [InlineData(PreWarmStatus.TimedOut, true)]
    [InlineData(PreWarmStatus.NoSources, true)]
    [InlineData(PreWarmStatus.Retired, true)]
    public void AReRunsOutcome_ReplacesWhatTheFaultedAttemptSaidOfTheSameType(PreWarmStatus first, bool hadABuild)
    {
        var gate = new NodeTypeBakeGateState { GatesReadiness = true, PackageFailuresRefuseReadiness = false };
        gate.MarkRunning("enumerating dynamic NodeTypes");
        foreach (var type in new[] { "Crm/Rebuilt", "Crm/StillBroken" })
            gate.MarkOutcome(new PreWarmOutcome(type, first, "the first attempt") { HasRegressionBaseline = hadABuild });
        gate.MarkFaulted("transient store fault — re-runs when the store answers again");
        gate.Detail.Should().Contain("Crm/Rebuilt", "precondition — the faulted attempt named it");
        gate.MarkRerunning("re-running the NodeType sweep (re-run 1)");

        gate.MarkOutcome(new PreWarmOutcome("Crm/Rebuilt", PreWarmStatus.Compiled));
        gate.MarkOutcome(new PreWarmOutcome("Crm/StillBroken", PreWarmStatus.CompileError, "the re-run"));
        gate.MarkComplete("baked");

        gate.Detail.Should().NotContain("Crm/Rebuilt", "the re-run built it on this pod");
        gate.Detail.Split("Crm/StillBroken").Length.Should().Be(2,
            $"the re-run's verdict stands alone, once, and is not dropped: {gate.Detail}");
        gate.Errored["Crm/StillBroken"].Should().Contain("the re-run");
        gate.ErrorTypes.Keys.Should().Equal("Crm/StillBroken");
        gate.ReadinessGranted.Should().BeTrue();
    }

    /// <summary>A Watch arriving after Dispose starts nothing that could outlive the service.</summary>
    [Fact]
    public void AWatchAfterDispose_StartsNothing()
    {
        var watches = new RecoveryWatchSet();
        watches.Dispose();
        var started = 0;
        watches.Watch("Crm/Contact", _ => { started++; return System.Reactive.Disposables.Disposable.Empty; })
            .Should().BeFalse();
        started.Should().Be(0);
    }

    /// <summary>
    /// If the evidence itself faults, nothing can say the store answers again: a re-run waiting on
    /// it must surface that fault, never wait on a dead signal in silence.
    /// </summary>
    [HubFact]
    public async Task AFaultedEvidenceFeed_SurfacesInsteadOfWaitingForEver()
    {
        var ct = TestContext.Current.CancellationToken;
        var evidence = new Subject<bool>();
        var terminal = new AsyncSubject<Exception>();

        using var run = StoreRecoveryRerun.RerunOnStoreRecovery(
                _ => Observable.Throw<Unit>(Refused()),
                evidence, NoTimer, System.Reactive.Concurrency.Scheduler.Immediate, _ => { })
            .Subscribe(_ => { }, ex => { terminal.OnNext(ex); terminal.OnCompleted(); });

        evidence.OnError(new ObjectDisposedException("the invalidation feed"));

        (await terminal.Should().Within(TestTimeouts.Convergence)
                .Emit("a re-run waiting on evidence that can no longer arrive must say so", ct))
            .Should().BeOfType<ObjectDisposedException>();
    }

    /// <summary>
    /// 🚨 The incident's EXACT fault: the owner met the refusal, so the caller holds only the wire
    /// record — <c>MeshNode Unknown at 'Admin/Build': NpgsqlException: Failed to connect</c> with no
    /// inner exception. It is transient because the OWNER said so on the record, never because of
    /// its message text.
    /// </summary>
    [Fact]
    public void AnOwnersTransientStoreFault_CrossesTheWire_AsTransient_AndOnlyThen()
    {
        var transient = new MeshNodeStreamException(new MeshNodeError(
            MeshNodeErrorCode.Unknown, "Admin/Build", "NpgsqlException: Failed to connect to 10.0.0.1:5432")
        { Transient = true });
        var sameTextUnclassified = new MeshNodeStreamException(new MeshNodeError(
            MeshNodeErrorCode.Unknown, "Admin/Build", "NpgsqlException: Failed to connect to 10.0.0.1:5432"));

        StandingWatchRecovery.IsTransient(transient).Should().BeTrue();
        StandingWatchRecovery.IsTransient(sameTextUnclassified).Should().BeFalse(
            "the message text is not a contract — only the owner's classification counts");
        StandingWatchRecovery.IsTransient(new AggregateException(transient, new InvalidOperationException("defect")))
            .Should().BeFalse("a transient branch must not launder a defect in another branch");
    }

    /// <summary>The gate's half: a re-run puts a strict pod back to measuring, and a completed
    /// re-run supersedes the fault — while a pod its fault already let serve is never taken out.</summary>
    [Fact]
    public void TheGate_ReRunsOutOfAFault_WithoutTakingAServingPodOut()
    {
        var strict = new NodeTypeBakeGateState { GatesReadiness = true };
        strict.MarkRunning("enumerating dynamic NodeTypes");
        strict.MarkFaulted("transient store fault — re-runs when the store is back");
        strict.ReadinessGranted.Should().BeFalse();
        strict.MarkRerunning("re-running the NodeType sweep (re-run 1)");
        strict.Phase.Should().Be(BakePhase.Running, "a re-running strict pod is measuring again");
        strict.Admission.Should().Be(MeshAdmission.Provisional, "measuring means provisional, not refused");
        strict.MarkComplete("baked");
        strict.Phase.Should().Be(BakePhase.Complete);
        strict.ReadinessGranted.Should().BeTrue("the re-run measured what the faulted attempt could not");

        var served = new NodeTypeBakeGateState { GatesReadiness = true };
        served.MarkServedBefore();
        served.MarkRunning("enumerating dynamic NodeTypes");
        served.MarkFaulted("transient store fault — re-runs when the store is back");
        served.ReadinessGranted.Should().BeTrue("an image that has served here is relaxed by a fault (#5544)");
        served.MarkRerunning("re-running the NodeType sweep (re-run 1)");
        served.ReadinessGranted.Should().BeTrue("a re-run must never take a pod out that its fault left in");
        served.Detail.Should().Contain("re-running");
    }
}
