using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>A readiness-gated sweep must hear its OWN compile — Systemorph/MeshWeaver#5544.</b>
///
/// <para><b>What was measured.</b> memex's 9260 pod, 2026-09-24 03:55Z onwards: its batched source
/// discovery failed, the sweep fell back to the activation path for 107 pending NodeTypes, and the
/// pod's log then read <c>DynamicTypePreWarmer: … → TimedOut — 300.0 s</c> for EVERY type, one
/// after another. 107 × 5 minutes is longer than the startup probe's three hours, so the pod was
/// killed and restarted into the same sweep five times; its readiness message said "enumerating
/// dynamic NodeTypes" throughout.</para>
///
/// <para><b>Why every type timed out.</b> The activation path's per-type wait (<c>WarmOne</c>) read
/// ONLY the shared record. On a pod whose bake gates readiness, the compile's stamp on that record
/// is HELD by <see cref="MeshPublicationGate"/> until the bake passes (#3478) — and the bake cannot
/// pass until this wait answers. A deadlock by construction, which #3478 already fixed for the
/// recovery watch (<see cref="LocalNodeTypeBuilds"/>) and left in place here.</para>
///
/// <para>The two arms differ only in whether the gate is armed. Unarmed, the stamp is written and
/// the record answers — the control that proves the fixture really compiles. Armed and provisional,
/// the record CANNOT answer (asserted), so a Compiled outcome can only have come from the local
/// witness.</para>
/// </summary>
public class AGatedSweepHearsItsOwnCompileTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly string suffix = Guid.NewGuid().ToString("N")[..8];

    private NodeTypeBakeGateState bake = new() { GatesReadiness = true };

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .ConfigureServices(services =>
                services.AddSingleton<IMeshAdmissionAuthority>(new LiveBakeGate(() => bake)))
            .ConfigureHub(config => config.WithServices(services =>
            {
                var compiler = services.Last(d => d.ServiceType == typeof(IMeshNodeCompilationService))
                    .ImplementationFactory
                    ?? throw new InvalidOperationException("the compiler is expected to be registered by a factory");
                return services.AddSingleton<IMeshNodeCompilationService>(sp => new HeldResultCompiler(
                    (IMeshNodeCompilationService)compiler(sp), path => beforeResult(path)));
            }));

    /// <summary>What happens between a compile having its result and handing it over: by default, nothing.</summary>
    private Func<string, IObservable<System.Reactive.Unit>> beforeResult =
        _ => Observable.Return(System.Reactive.Unit.Default);

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private async Task<string> CreateNeverBuiltType(string? code = null)
    {
        var id = $"Warm{suffix}";
        var typePath = $"{TestPartition}/{id}";
        foreach (var node in new[]
                 {
                     new MeshNode(id, TestPartition)
                     {
                         NodeType = MeshNode.NodeTypePath,
                         Name = id,
                         State = MeshNodeState.Active,
                         Content = new NodeTypeDefinition { Configuration = "config => config" },
                     },
                     new MeshNode("Main", $"{typePath}/Source")
                     {
                         NodeType = "Code",
                         State = MeshNodeState.Active,
                         Content = new CodeConfiguration
                         {
                             Language = "csharp",
                             Code = code
                                 ?? $"public static class Warm{suffix}Api {{ public static int Answer() => 1; }}",
                         },
                     },
                 })
            await MeshService.CreateNode(node).Take(1)
                .Should().Within(TestTimeouts.Convergence)
                .Emit($"{node.Path} must exist before the sweep warms it", TestContext.Current.CancellationToken);
        return typePath;
    }

    private IObservable<PreWarmOutcome> Warm(string typePath, TimeSpan? budget = null) =>
        DynamicTypePreWarmer.WarmOne(
            Mesh.GetWorkspace(),
            Mesh.ServiceProvider.GetRequiredService<AccessService>(),
            typePath, budget ?? Budget,
            Mesh.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("warm"));

    /// <summary>
    /// 🚨 THE FIX. Provisional: the stamp is held, the record cannot answer, and the warm still
    /// reports Compiled well inside its budget — from the process-local witness.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task AProvisionalSweep_ReportsCompiled_ThoughItsStampIsHeld()
    {
        var typePath = await CreateNeverBuiltType();
        bake.MarkRunning("enumerating dynamic NodeTypes");
        bake.Admission.Should().Be(MeshAdmission.Provisional, "precondition — the bake gates and is measuring");

        // 🚨 Core #6050 — PIN the ordering the hold-wait below exists for, deterministically. The
        // witness (LocalNodeTypeBuilds.Built) is a synchronous Subject, so a read made INSIDE its
        // OnNext runs on the compile thread at the exact instant the warm learns "Compiled" — and
        // at that instant the stamp has not been offered to the gate yet
        // (NodeTypeCompilationHelpers: RecordUsableBuild precedes admission.Publish). That gap is
        // why a single HeldCount sample taken after the warm answered could read 0. Replay(1) is
        // connected before the warm so the reading cannot be missed.
        var gate = Mesh.ServiceProvider.GetRequiredService<MeshPublicationGate>();
        var heldBefore = gate.HeldCount;
        var heldWhenWitnessed = Mesh.ServiceProvider.GetRequiredService<LocalNodeTypeBuilds>().Built
            .Where(p => p == typePath)
            .Select(_ => gate.HeldCount)
            .Take(1)
            .Replay(1);
        using var witnessed = heldWhenWitnessed.Connect();

        var outcome = await Warm(typePath).Should().Within(Budget + TestTimeouts.Convergence)
            .Emit("WarmOne always reaches exactly one outcome", TestContext.Current.CancellationToken);
        Output.WriteLine("outcome: {0} — {1} — {2}", outcome.Status, outcome.Detail ?? "(no detail)", outcome.Duration);

        outcome.Status.Should().Be(PreWarmStatus.Compiled,
            "the compile settled on THIS process; waiting for a stamp this process's own admission "
            + "holds is the deadlock that timed out all 107 types on memex's 9260 pod");
        outcome.Duration.Should().BeLessThan(Budget,
            "a Compiled that arrives only at the deadline would be the timeout wearing another label");

        // 🚨 WAIT for the hold, never sample it. The local witness answers Compiled as soon as the
        // compile settles, but the stamp is OFFERED to the gate only after the release-create
        // observation completes (NodeTypeCompilationHelpers: `admission.Publish("NodeType compile
        // stamp …")` runs in that subscription) — so an instantaneous HeldCount read could land in
        // between and see 0 (core #6132, shard 5: "Expected 0 to be greater than 0"). The hold is
        // read first, so the record check below is made once the stamp is known to be held.
        var atWitness = await heldWhenWitnessed.Should().Within(TestTimeouts.Convergence)
            .Emit("the compile is witnessed on this process", TestContext.Current.CancellationToken);
        atWitness.Should().Be(heldBefore,
            "the local witness fires BEFORE the compile stamp is offered to the gate — the product's "
            + "ordering, so the warm's Compiled can precede the hold and the hold must be WAITED for");

        await Observable.Interval(100.Milliseconds()).StartWith(0L)
            .Select(_ => gate.HeldCount)
            .Where(held => held > heldBefore)
            .FirstAsync()
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the compile stamp waits for the bake's verdict", TestContext.Current.CancellationToken);

        var record = await Mesh.GetMeshNodeStream(typePath).Take(1)
            .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        var def = record?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions);
        CarriesThisProcessBuild(def).Should().BeFalse(
                "the shared record must NOT show the build — its stamp is held — or this case would "
                + "not prove the answer came from the local witness");
    }

    /// <summary>🚨 CONTROL — unarmed: the stamp is written and the record answers, as it always did.</summary>
    [Fact(Timeout = 180_000)]
    public async Task AnUnarmedSweep_ReportsCompiled_FromTheRecord()
    {
        bake = new NodeTypeBakeGateState { GatesReadiness = false };
        var typePath = await CreateNeverBuiltType();
        bake.MarkRunning("enumerating dynamic NodeTypes");

        var outcome = await Warm(typePath).Should().Within(Budget + TestTimeouts.Convergence)
            .Emit("WarmOne always reaches exactly one outcome", TestContext.Current.CancellationToken);
        Output.WriteLine("outcome: {0} — {1} — {2}", outcome.Status, outcome.Detail ?? "(no detail)", outcome.Duration);

        outcome.Status.Should().Be(PreWarmStatus.Compiled, "the fixture type compiles");
        await Mesh.GetMeshNodeStream(typePath).Should().Within(20.Seconds())
            .Match(n => CarriesThisProcessBuild(n?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)),
                "unarmed, nothing is held: the record carries the build",
                TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// 🚨 #10268 — a FAILED compile is an answer too. Its <c>Error</c> stamp is held exactly like a
    /// success's, so a sweep that heard only successes waited out the whole per-type budget on a
    /// type whose compile had already finished, on every roll and every restart.
    /// </summary>
    /// <param name="storeMiss">Whether the type goes through the store-miss rebuild instead of the warm.</param>
    [Theory(Timeout = 240_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProvisionalSweep_ReportsTheCompileError_ThoughItsStampIsHeld(bool storeMiss)
    {
        var typePath = await CreateNeverBuiltType(BrokenCode);
        bake = new NodeTypeBakeGateState { GatesReadiness = true, PackageFailuresRefuseReadiness = false };
        bake.MarkRunning("enumerating dynamic NodeTypes");
        bake.Admission.Should().Be(MeshAdmission.Provisional, "precondition — the bake gates and is measuring");

        var outcome = await (storeMiss ? Rebuild(typePath) : Warm(typePath))
            .Should().Within(Budget * 2 + TestTimeouts.Convergence)
            .Emit("the sweep always reaches exactly one outcome", TestContext.Current.CancellationToken);
        Output.WriteLine("outcome: {0} — {1} — {2}", outcome.Status, outcome.Detail ?? "(no detail)", outcome.Duration);
        // On this line a never-built type sent to the store-miss rebuild is compiled by BOTH the
        // first-build kickoff and the rebuild, side by side, so the count at the answer is 1 or 2.
        // What must not happen is another attempt AFTER it.
        var parks = Mesh.ServiceProvider.GetRequiredService<NodeTypeCompileParkRegistry>();
        var attemptsAtTheAnswer = parks.GetCompileAttemptCount(typePath);

        outcome.Status.Should().Be(PreWarmStatus.CompileError,
            "the compile finished with an error on THIS process; waiting for a stamp this process's own "
            + "admission holds costs the whole budget and then reports 'no answer'");
        outcome.Detail.Should().Contain("CS0246", "the sweep names what the compiler said");

        var record = await Mesh.GetMeshNodeStream(typePath).Take(1)
            .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        (record?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)?.CompilationStatus)
            .Should().NotBe(CompilationStatus.Error,
                "the shared record must NOT show the failure — its stamp is held — or this case would "
                + "not prove the answer came from the local witness");

        // The gate settles: ready, with the type named as failed and never as built.
        bake.MarkOutcome(outcome);
        bake.MarkComplete("done");
        bake.Admission.Should().Be(MeshAdmission.Admitted, "a package's own failure does not refuse the roll");
        bake.ErrorTypes.Keys.Should().Contain(typePath, "and it is reported as an error");

        // Final, not a pause between attempts: nothing compiles it again, and the held stamp says Error.
        Mesh.ServiceProvider.GetRequiredService<MeshPublicationGate>().Reconsider();
        await Mesh.GetMeshNodeStream(typePath).Should().Within(TestTimeouts.Convergence)
            .Match(n => n?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)
                    is { CompilationStatus: CompilationStatus.Error },
                "admission releases the held stamp, and it says Error", TestContext.Current.CancellationToken);
        attemptsAtTheAnswer.Should().BeInRange(1, storeMiss ? 2 : 1, "the type really was compiled here");
        parks.GetCompileAttemptCount(typePath).Should().Be(attemptsAtTheAnswer,
            "nothing retried the failed compile after the answer");
    }

    /// <summary>🚨 #10268 — the store-miss rebuild waits on the same held stamp for a SUCCESS.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AProvisionalStoreMissRebuild_ReportsCompiled_ThoughItsStampIsHeld()
    {
        var typePath = await CreateNeverBuiltType();
        bake.MarkRunning("enumerating dynamic NodeTypes");

        var outcome = await Rebuild(typePath).Should().Within(Budget * 2 + TestTimeouts.Convergence)
            .Emit("the rebuild always reaches exactly one outcome", TestContext.Current.CancellationToken);

        outcome.Status.Should().Be(PreWarmStatus.Compiled, outcome.Detail ?? "(no detail)");
    }

    /// <summary>🚨 CONTROL — unarmed: the record carries the failure and answers, as it always did.</summary>
    [Fact(Timeout = 180_000)]
    public async Task AnUnarmedSweep_ReportsTheCompileError()
    {
        bake = new NodeTypeBakeGateState { GatesReadiness = false };
        var typePath = await CreateNeverBuiltType(BrokenCode);

        var outcome = await Warm(typePath).Should().Within(Budget + TestTimeouts.Convergence)
            .Emit("WarmOne always reaches exactly one outcome", TestContext.Current.CancellationToken);

        outcome.Status.Should().Be(PreWarmStatus.CompileError, outcome.Detail ?? "(no detail)");
    }

    /// <summary>
    /// 🚨 #10268 / #4280 — a failure over a source set the live one has MOVED PAST is re-driven, so it
    /// is not an answer: the sweep must not take it for one.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task AFailureWhoseSourcesMovedMeanwhile_IsNotTakenAsTheAnswer()
    {
        var typePath = await CreateNeverBuiltType(BrokenCode);
        bake.MarkRunning("enumerating dynamic NodeTypes");
        var parks = Mesh.ServiceProvider.GetRequiredService<NodeTypeCompileParkRegistry>();
        var moved = $"{typePath}/Source/StillLanding";

        // The compile has its result and has not settled yet: exactly here the live set gains a file.
        beforeResult = path => path != typePath
            ? Observable.Return(System.Reactive.Unit.Default)
            : Mesh.GetMeshNodeStream(typePath).Update(n =>
            {
                if (n.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions) is not { } def)
                    throw new InvalidOperationException("the fixture's type has a definition");
                return n with
                {
                    Content = def with
                    {
                        CurrentSourceVersions = (def.CurrentSourceVersions
                                ?? System.Collections.Immutable.ImmutableDictionary<string, long>.Empty)
                            .Where(kv => kv.Key != moved)
                            .Append(new(moved, 1L))
                            .ToDictionary(kv => kv.Key, kv => kv.Value),
                    },
                };
            }).Take(1).Select(_ => System.Reactive.Unit.Default);

        var outcome = await Warm(typePath, 20.Seconds()).Should().Within(TestTimeouts.Convergence + 20.Seconds())
            .Emit("WarmOne always reaches exactly one outcome", TestContext.Current.CancellationToken);

        // Both preconditions, or the timeout below would prove nothing.
        parks.IsParked(typePath).Should().BeTrue("the compile did finish, with an error, inside the wait");
        var record = await Mesh.GetMeshNodeStream(typePath).Take(1)
            .Should().Within(10.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        (record?.ContentAs<NodeTypeDefinition>(Mesh.JsonSerializerOptions)?.CurrentSourceVersions?.Keys ?? [])
            .Should().Contain(moved, "the live set moved past the one the compile was given");

        outcome.Status.Should().Be(PreWarmStatus.TimedOut,
            "a verdict about a source set that no longer exists is no verdict");
    }

    private string BrokenCode =>
        $"public static class Warm{suffix}Api {{ public static NoSuchType{suffix} Answer() => default!; }}";

    private IObservable<PreWarmOutcome> Rebuild(string typePath) =>
        DynamicTypePreWarmer.RebuildMissingBytes(
            Mesh.GetWorkspace(),
            Mesh.ServiceProvider.GetRequiredService<AccessService>(),
            typePath, Budget,
            Mesh.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("rebuild"));

    /// <summary>The record names a successful build for THIS process's framework — what a written
    /// compile stamp leaves, and what a held one cannot.</summary>
    private static bool CarriesThisProcessBuild(NodeTypeDefinition? d)
        => d is { CompilationStatus: CompilationStatus.Ok }
           && !string.IsNullOrEmpty(d.LatestAssemblyPath)
           && string.Equals(d.CompiledFrameworkVersion, PrebuiltAssemblySeeder.LiveFrameworkMvid, StringComparison.Ordinal);

    /// <summary>The real compiler; only the moment its result is delivered is the test's.</summary>
    private sealed class HeldResultCompiler(
        IMeshNodeCompilationService inner, Func<string, IObservable<System.Reactive.Unit>> beforeResult)
        : IMeshNodeCompilationService
    {
        public IObservable<string?> GetAssemblyLocation(MeshNode node) => inner.GetAssemblyLocation(node);

        public IObservable<NodeCompilationResult?> CompileAndGetConfigurations(
            MeshNode node, IReadOnlyList<MeshNode>? sourcesOverride = null)
            => inner.CompileAndGetConfigurations(node, sourcesOverride)
                .SelectMany(result => beforeResult(node.Path).Take(1).Select(_ => result));

        public IObservable<NodeCompilationResult?> GetConfigurationsFromExistingAssembly(
            string localPath, string nodeTypePath)
            => inner.GetConfigurationsFromExistingAssembly(localPath, nodeTypePath);
    }

    private sealed class LiveBakeGate(Func<NodeTypeBakeGateState> current) : IMeshAdmissionAuthority
    {
        public MeshAdmission Admission => current().Admission;

        public string AdmissionReason => current().AdmissionReason;
    }
}
