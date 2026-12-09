using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Orleans.Test;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// <b>#8797 / #8811: a live owner's pod-hub claim must displace a REGISTERED activation of its
/// <c>IPodHubGrain</c> on a silo that does not serve the hub.</b>
///
/// <para><b>What production measured</b> (memex-cloud, 2026-12-08). Twice, an activation on a silo without
/// the hub's local route (a "squatter") was the registered one for the address while the owner was alive.
/// For 30+ minutes every delivery was refused <c>PodHubNotHere</c>. #8811 measured 202 owner Attaches
/// stepping aside on the squatter's silo over about 6.5 minutes, with no delivery reaching it, and the
/// squatter stayed. <c>PodHubGrain.TryRelocateOnIdle</c> assumes that <c>MigrateOnIdle()</c> with the
/// owner's placement hint relocates the activation. Its only regression
/// (<c>PodHubUnclaimedDeliveryTest</c>) runs on two silos and the test-default directory.</para>
///
/// <para><b>This is a READING, not a fix.</b> <see cref="PodHubCallLedger"/> records every call an
/// <c>IPodHubGrain</c> activation answered on each silo: the silo, the activation id, the placement hint
/// the call carried, and the answer. The ledger is written to the test output on every run, red or green,
/// and each pattern names a mechanism:</para>
/// <list type="bullet">
///   <item>One activation id answers every Attach on the squatter's silo: the migration did not happen.</item>
///   <item>A new id appears on the same silo: the activation moved and was re-created there.</item>
///   <item>Attaches arrive without the owner's hint: the hint did not reach the squatter.</item>
/// </list>
///
/// <para><b>Roles.</b></para>
/// <list type="bullet">
///   <item>Owner A, silo 0: holds the local route. <see cref="ClaimHold"/> holds its claim until the
///     squatter exists.</item>
///   <item>Squatter B, silo 1: a directed delivery from it creates and registers its prefer-local
///     activation.</item>
///   <item>Caller C, silo 2: asks once, after the owner's claim has had its chance.</item>
/// </list>
/// <para>No delivery reaches the squatter while the owner claims. This is #8811's idle shape.</para>
/// </summary>
public abstract class AnOwnersClaimOverARegisteredNonOwnerActivation(FaultInjectionCluster mesh)
{
    private const int Owner = 0;
    private const int Squatter = 1;
    private const int Caller = 2;
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);

    /// <summary>Whether the cluster runs <c>DistributedGrainDirectory</c> (true) or production's <c>LocalGrainDirectory</c>.</summary>
    protected abstract bool DistributedDirectory { get; }

    [Fact(Timeout = 240_000)]
    public async Task TheOwnersClaim_DisplacesAnIdleRegisteredNonOwnerActivation()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 3; i++)
            mesh.DefaultDirectoryIsDistributed(i).Should().Be(DistributedDirectory,
                $"silo {i} must run the directory this case claims to measure");
        var routing = (OrleansRoutingService)mesh.Hub(Owner).ServiceProvider.GetRequiredService<IRoutingService>();
        routing.HasMemoryStream.Should().BeFalse(
            "with a memory stream a refused pod-hub delivery falls back to the stream and this case would prove nothing");

        var hub = new Address("cache", $"squat-{Guid.NewGuid():N}");
        var grain = mesh.Silo(Owner).GetRequiredService<IGrainFactory>()
            .GetGrain<IPodHubGrain>(hub.ToString()).GetGrainId();
        var received = new ReplaySubject<IMessageDelivery>();
        using var claim = mesh.Silo(Owner).GetRequiredService<ClaimHold>().Hold(hub.ToString());
        using var registration = routing.RegisterStream(hub, (d, _) =>
        {
            received.OnNext(d);
            return Observable.Return(d.Processed());
        });
        try
        {
            await claim.Arrivals.Should().Within(TestTimeouts.Convergence)
                .Emit("the owner's claim must be in flight and held, so no activation exists yet", ct);

            var squat = await PodHubCallLedger.DeliverFrom(mesh, Squatter, hub, ct);
            squat.Should().NotBe(PodHubCallLedger.Forwarded, "the squatter's silo has no local route for the hub");
            PodHubCallLedger.Of(mesh, Squatter, grain).Any(c => c.Method == nameof(IPodHubGrain.Deliver))
                .Should().BeTrue("precondition: the delivery from silo 1 was answered by an activation ON silo 1, the squatter");

            claim.Release();
            var settled = await (routing.PodHubClaimSettled(hub) ?? Observable.Return(Unit.Default)).Take(1)
                .Select(_ => true).Timeout(TestTimeouts.Convergence, Observable.Return(false)).ToTask(ct);

            var answer = await PodHubCallLedger.DeliverFrom(mesh, Caller, hub, ct);
            var ledger = PodHubCallLedger.Describe(mesh, grain);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"directory distributed: {DistributedDirectory}; claim settled: {settled}; caller's delivery: {answer}\n{ledger}");

            answer.Should().Be(PodHubCallLedger.Forwarded,
                $"once the live owner on silo {Owner} has claimed '{hub}', a delivery from silo {Caller} must reach its hub "
                + $"and not the non-owner activation on silo {Squatter} (#8797, #8811). Claim settled: {settled}. Ledger:\n{ledger}");
            await received.Take(1).Should().Within(Prompt)
                .Emit("the forwarded delivery reaches the owner's local route", ct);
        }
        finally
        {
            claim.Release();
        }
    }
}

/// <summary>The idle squatter on PRODUCTION's directory (<c>LocalGrainDirectory</c>), three silos.</summary>
public class AnOwnersClaimDisplacesARegisteredNonOwnerActivationTest(
    AnOwnersClaimDisplacesARegisteredNonOwnerActivationTest.Cluster mesh)
    : AnOwnersClaimOverARegisteredNonOwnerActivation(mesh),
        IClassFixture<AnOwnersClaimDisplacesARegisteredNonOwnerActivationTest.Cluster>
{
    /// <inheritdoc />
    protected override bool DistributedDirectory => false;

    /// <summary>Three silos on production's directory, with the claim hold and the call ledger.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => 3;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(PodHubCallLedgerConfigurator);

        /// <inheritdoc />
        protected override bool UsesDistributedGrainDirectory => false;
    }
}

/// <summary>
/// Control: the same idle squatter on the test-default <c>DistributedGrainDirectory</c>. If the Local case
/// is red and this one is green, the directory is the variable.
/// </summary>
public class AnOwnersClaimDisplacesARegisteredNonOwnerActivationOnTheDistributedDirectoryTest(
    AnOwnersClaimDisplacesARegisteredNonOwnerActivationOnTheDistributedDirectoryTest.Cluster mesh)
    : AnOwnersClaimOverARegisteredNonOwnerActivation(mesh),
        IClassFixture<AnOwnersClaimDisplacesARegisteredNonOwnerActivationOnTheDistributedDirectoryTest.Cluster>
{
    /// <inheritdoc />
    protected override bool DistributedDirectory => true;

    /// <summary>Three silos on the test-default directory, with the claim hold and the call ledger.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => 3;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(PodHubCallLedgerConfigurator);
    }
}

/// <summary>
/// <b>#8811's trigger (H8/H8a): the silo holding a pinned pod hub's directory partition leaves gracefully,
/// and the owner's re-assertion is NOT held.</b> On <c>LocalGrainDirectory</c> every silo deactivates the
/// activations whose partition was on the leaving silo, including the owner's pinned one. The owner
/// re-asserts on the membership change. Here they run in their natural order, and the replier keeps
/// posting, as a reply leg does. This case is an observation: the ledger records whether the owner's
/// Attach landed before or after its activation was replaced (a new activation id on silo 0), and whether
/// the replier's posts created an activation of their own.
/// </summary>
public class APinnedPodHubIsReachedAfterItsDirectoryPartitionLeavesTest(
    APinnedPodHubIsReachedAfterItsDirectoryPartitionLeavesTest.Cluster mesh)
    : IClassFixture<APinnedPodHubIsReachedAfterItsDirectoryPartitionLeavesTest.Cluster>
{
    [Fact(Timeout = 240_000)]
    public async Task AfterThePartitionOwnerLeaves_WithTheReassertionNotHeld_TheHubIsReachedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 3; i++)
            mesh.DefaultDirectoryIsDistributed(i).Should().BeFalse(
                $"silo {i} must run production's LocalGrainDirectory");
        using var roles = await PodHubRoles.Claim(mesh, ct);
        using var held = mesh.Silo(roles.Leaving).GetRequiredService<ShutdownHold>().Arm();
        var stopping = mesh.Drain(roles.Leaving);
        try
        {
            await held.Arrivals.Should().Within(TestTimeouts.CrossSilo).Emit(
                $"silo {roles.Leaving} has written ShuttingDown and is held there", ct);
            foreach (var silo in new[] { roles.Owner, roles.Replier })
                await PodHubRoles.PartitionMovedOff(mesh, silo, roles.Grain, roles.LeavingAddress)
                    .Should().Within(TestTimeouts.CrossSilo).Emit(
                        $"silo {silo}'s directory no longer places '{roles.Hub}' on the leaving silo", ct);

            using var reposting = Observable.Interval(TimeSpan.FromMilliseconds(250)).StartWith(0L)
                .Subscribe(_ => roles.Post(mesh));
            var reached = await roles.Received.Select(_ => true)
                .Timeout(TestTimeouts.CrossSilo, Observable.Return(false)).ToTask(ct);
            var ledger = PodHubCallLedger.Describe(mesh, roles.Grain);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"owner silo {roles.Owner}, leaving silo {roles.Leaving}, replier silo {roles.Replier}; reached: {reached}\n{ledger}");

            reached.Should().BeTrue(
                $"after silo {roles.Leaving} (the directory partition of '{roles.Hub}') left, the live owner on silo "
                + $"{roles.Owner} must be reachable again from silo {roles.Replier} (#8811). Ledger:\n{ledger}");
        }
        finally
        {
            held.Release();
            await stopping.WaitAsync(TestTimeouts.CrossSilo, ct);
        }
    }

    /// <summary>Three silos on production's directory, with the shutdown hold and the call ledger.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => 3;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(PodHubCallLedgerConfigurator);

        /// <inheritdoc />
        protected override bool UsesDistributedGrainDirectory => false;
    }
}

/// <summary>One call an <c>IPodHubGrain</c> activation answered, as its silo's incoming filter saw it.</summary>
/// <param name="At">When the answer was given.</param>
/// <param name="Silo">The silo the answering activation lives on.</param>
/// <param name="Grain">The pod-hub grain's id.</param>
/// <param name="Method">The grain method.</param>
/// <param name="Activation">The answering activation's id.</param>
/// <param name="Hint">The placement hint the call carried, if any.</param>
/// <param name="Outcome">The answer: an Attach's bool, <see cref="PodHubCallLedger.Forwarded"/>, or the exception's type.</param>
public sealed record PodHubCall(
    DateTimeOffset At, SiloAddress Silo, GrainId Grain, string Method, ActivationId Activation, SiloAddress? Hint, string Outcome);

/// <summary>
/// A per-silo incoming grain-call filter that records every call an <c>IPodHubGrain</c> activation on
/// this silo answered. It observes and records only. Every call runs exactly as without it.
/// </summary>
/// <param name="local">This silo's identity.</param>
public sealed class PodHubCallLedger(ILocalSiloDetails local) : IIncomingGrainCallFilter
{
    /// <summary>The outcome of a delivery the activation handed to its local route.</summary>
    internal const string Forwarded = "forwarded";

    private readonly ConcurrentQueue<PodHubCall> calls = new();

    /// <summary>The calls recorded so far, in arrival order.</summary>
    public IReadOnlyList<PodHubCall> Calls => calls.ToArray();

    /// <inheritdoc />
    public async Task Invoke(IIncomingGrainCallContext context)
    {
        if (context.Grain is not IPodHubGrain)
        {
            await context.Invoke();
            return;
        }

        var hint = RequestContext.Get(IPlacementDirector.PlacementHintKey) as SiloAddress;
        var activation = context.TargetContext.ActivationId;
        try
        {
            await context.Invoke();
            Record(context, activation, hint, context.Result is bool attached ? attached.ToString() : Forwarded);
        }
        catch (Exception ex)
        {
            Record(context, activation, hint, ex.GetType().Name);
            throw;
        }
    }

    private void Record(IIncomingGrainCallContext context, ActivationId activation, SiloAddress? hint, string outcome) =>
        calls.Enqueue(new PodHubCall(
            DateTimeOffset.UtcNow, local.SiloAddress, context.TargetId, context.MethodName, activation, hint, outcome));

    /// <summary>The calls silo <paramref name="silo"/> recorded for <paramref name="grain"/>.</summary>
    internal static IReadOnlyList<PodHubCall> Of(FaultInjectionCluster mesh, int silo, GrainId grain) =>
        mesh.Silo(silo).GetRequiredService<PodHubCallLedger>().Calls.Where(c => c.Grain.Equals(grain)).ToArray();

    /// <summary>Every silo's calls for <paramref name="grain"/>, in time order, one line each, silos named by index.</summary>
    internal static string Describe(FaultInjectionCluster mesh, GrainId grain, int silos = 3)
    {
        var index = Enumerable.Range(0, silos)
            .ToDictionary(i => mesh.Silo(i).GetRequiredService<ILocalSiloDetails>().SiloAddress, i => i);
        string Name(SiloAddress? s) => s is null ? "none" : index.TryGetValue(s, out var i) ? $"silo {i}" : s.ToString();
        return string.Join("\n", Enumerable.Range(0, silos)
            .SelectMany(i => Of(mesh, i, grain))
            .OrderBy(c => c.At)
            .Select(c => $"{c.At:HH:mm:ss.fff} {c.Method} on {Name(c.Silo)} activation {c.Activation} "
                         + $"hint {Name(c.Hint)} -> {c.Outcome}"));
    }

    /// <summary>
    /// A directed delivery to <paramref name="hub"/>'s pod-hub grain from silo <paramref name="silo"/>, the
    /// call a router on that silo makes. Answers <see cref="Forwarded"/>, or the refusal's type and message.
    /// </summary>
    internal static async Task<string> DeliverFrom(FaultInjectionCluster mesh, int silo, Address hub, CancellationToken ct)
    {
        var delivery = new MessageDelivery<PingRequest>(new PingRequest(),
            new PostOptions(new Address("probe", $"silo-{silo}")).WithTarget(hub),
            System.Text.Json.JsonSerializerOptions.Default).Package();
        try
        {
            await mesh.Silo(silo).GetRequiredService<IGrainFactory>().GetGrain<IPodHubGrain>(hub.ToString())
                .Deliver(delivery).WaitAsync(TestTimeouts.Convergence, ct);
            return Forwarded;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }
}

/// <summary>
/// The multi-silo claim-hold and shutdown-hold silos (<see cref="MultiSiloShutdownHoldConfigurator"/>),
/// plus the <see cref="PodHubCallLedger"/> on every silo.
/// </summary>
public class PodHubCallLedgerConfigurator : MultiSiloShutdownHoldConfigurator
{
    /// <inheritdoc />
    public override void Configure(ISiloBuilder siloBuilder)
    {
        base.Configure(siloBuilder);
        siloBuilder.Services.AddSingleton<PodHubCallLedger>();
        siloBuilder.Services.AddSingleton<IIncomingGrainCallFilter>(sp => sp.GetRequiredService<PodHubCallLedger>());
    }
}
