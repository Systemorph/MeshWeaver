using System;
using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A gated read whose permission check has PASSED is answered even when its hub finishes disposing
/// before the next pipeline step runs.
///
/// <para><b>The defect.</b> The access gate acts on a verdict off the turn. Acting on it first claims
/// the delivery, which withdraws the answer the hub's teardown would have given
/// (<see cref="GatedDeliveryReleasedAtTeardownTest"/> covers a verdict still in flight). If the hub's
/// service scope closed right after that claim, the next step threw an
/// <see cref="ObjectDisposedException"/>, the gate only logged it, and the sender waited out its whole
/// request budget.</para>
///
/// <para><b>The levers.</b> The verdict is held until the turn that admitted the read is over; a verdict
/// that is already there is acted on inside that turn, and the hub cannot finish disposing then. A
/// pipeline step behind the gate then parks the read until the hub's own scope really is closed. The order
/// "granted, then scope closed, then resolve" is therefore the state of the test, not a race. Every step
/// behind the gate that resolves a service is in this position.</para>
/// </summary>
public class GrantedReadOnAGoneHubTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>What the armed step does once it runs; null lets every delivery pass untouched.</summary>
    private Func<IMessageHub, string>? onGranted;

    /// <summary>Completed when the armed read has passed the gate and is parked behind it.</summary>
    private readonly AsyncSubject<Unit> granted = new();

    /// <summary>What the read validator does once it runs; null grants at once.</summary>
    private Func<IMessageHub, string>? onValidating;

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        // Steps run in the reverse of the order they are added. Ahead of the base configuration, these two
        // sit behind the access gate: gate, then read validators, then this test's step.
        => base.ConfigureMesh(builder.ConfigureDefaultNodeHub(c => c
                .AddDeliveryPipeline(BehindTheGate)
                .AddMeshDataSource()))
            .ConfigureDefaultNodeHub(c => c
                .WithServices(services => services.AddScoped<INodeValidator>(
                    sp => new OffTheTurnReadValidator(this, sp.GetRequiredService<IMessageHub>())))
                // After the base configuration, so the node hubs carry this evaluator.
                .WithPermissionEvaluator(Evaluate));

    private AsyncPipelineConfig BehindTheGate(AsyncPipelineConfig pipeline)
        => pipeline.AddPipeline((delivery, ct, next) =>
        {
            if (Equals(delivery.Properties.GetValueOrDefault(Marker), "1"))
                Run(ref onGranted, pipeline.Hub);
            return next.Invoke(delivery, ct);
        });

    /// <summary>Runs <paramref name="act"/> once, after signalling that the read got this far.</summary>
    private void Run(ref Func<IMessageHub, string>? act, IMessageHub hub)
    {
        if (Interlocked.Exchange(ref act, null) is not { } armed)
            return;
        granted.OnNext(Unit.Default);
        granted.OnCompleted();
        Output.WriteLine($"[behind the gate] {armed(hub)}");
    }

    /// <summary>
    /// Grants the armed reader from a pool thread. The step behind the read validators then runs on that
    /// thread, where the access gate's own frame can no longer see it fault.
    /// </summary>
    private sealed class OffTheTurnReadValidator(GrantedReadOnAGoneHubTest test, IMessageHub hub) : INodeValidator
    {
        public IReadOnlyCollection<NodeOperation> SupportedOperations => [NodeOperation.Read];

        public IObservable<NodeValidationResult> Validate(NodeValidationContext context)
            => context.AccessContext?.ObjectId != Reader
                ? Observable.Return(NodeValidationResult.Valid())
                : Observable.Start(() =>
                {
                    test.Run(ref test.onValidating, hub);
                    return NodeValidationResult.Valid();
                }, TaskPoolScheduler.Default);
    }

    private const string Marker = nameof(GrantedReadOnAGoneHubTest);
    private const string Reader = "granted-read-reader";

    /// <summary>1 ⇒ the next permission check for <see cref="Reader"/> is answered by <see cref="verdict"/>.</summary>
    private int holdVerdict;
    private readonly AsyncSubject<Permission> verdict = new();
    private readonly AsyncSubject<Unit> verdictAsked = new();

    private IObservable<Permission> Evaluate(IMessageHub hub, string nodePath, string userId)
    {
        if (userId != Reader)
            return PermissionEvaluator.GetEffectivePermissions(hub, nodePath, userId);
        if (Interlocked.Exchange(ref holdVerdict, 0) == 0)
            return Observable.Return(Permission.All);
        verdictAsked.OnNext(Unit.Default);
        verdictAsked.OnCompleted();
        return verdict;
    }

    /// <summary>Waits until the hub's own scope is closed, then resolves from it, as a real step would.</summary>
    private static string ResolveOnceTheScopeIsClosed(IMessageHub hub)
    {
        if (!SpinWait.SpinUntil(hub.IsServiceScopeDisposed, TestTimeouts.Convergence))
            return $"PRECONDITION MISSED: the scope of {hub.Address} never closed (RunLevel={hub.RunLevel}, "
                + $"shuttingDown={hub.IsShuttingDown}, {ShutdownNack.FormatActivationTag(hub)})";
        return hub.ServiceProvider.GetRequiredService<AccessService>().ToString() ?? "resolved";
    }

    private async Task<string> CreateActiveNode(string id)
    {
        var path = $"{TestPartition}/{id}";
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition) { Name = "probe", NodeType = "Markdown" })
            .Should().Emit();
        await RequestHub.GetMeshNode(path).Where(n => n is not null)
            .Should().Within(TestTimeouts.Convergence).Emit("the node hub is active");
        return path;
    }

    private async Task<(string Answer, DeliveryFailure? Failure)> ReadAcross(
        string path, WorkspaceReference reference, Func<IMessageHub, string> act, Func<Task>? teardown,
        bool inTheValidator = false)
    {
        if (inTheValidator)
            Volatile.Write(ref onValidating, act);
        else
            Volatile.Write(ref onGranted, act);
        Volatile.Write(ref holdVerdict, 1);
        var answer = GetClient()
            .Observe<GetDataResponse>(new GetDataRequest(reference),
                o => o.WithTarget(new Address(path)).WithProperty(Marker, "1")
                    .WithAccessContext(new AccessContext { ObjectId = Reader, Name = Reader }))
            .Take(1)
            .Select(r => ($"answered (error: {r.Message.Error ?? "none"})", (DeliveryFailure?)null))
            .Catch((Exception ex) => Observable.Return(ex is DeliveryFailureException failure
                ? ($"nack:{failure.Failure.ErrorType}", (DeliveryFailure?)failure.Failure)
                : ($"error:{ex.GetType().Name}: {ex.Message}", (DeliveryFailure?)null)))
            .Replay(1);
        using var connection = answer.Connect();

        await verdictAsked.Should().Within(TestTimeouts.Convergence).Emit("the read reached the access gate");
        // Another sender's read is answered in a later turn, so the turn that admitted ours is over.
        await RequestHub.GetMeshNode(path).Where(n => n is not null)
            .Should().Within(TestTimeouts.Convergence).Emit("the hub has moved on to a later turn");
        verdict.OnNext(Permission.All);
        verdict.OnCompleted();

        await granted.Should().Within(TestTimeouts.Convergence).Emit("the read passed the access gate");
        if (teardown is not null)
            await teardown();

        var result = await answer.Should().Within(TestTimeouts.Convergence)
            .Emit("a granted read is owed an answer whatever happens to its hub");
        Output.WriteLine($"[answer] {result.Item1} message={result.Item2?.Message}");
        return result;
    }

    /// <summary>The two ways a read leaves the gate: straight to the handler, or through the read validators.</summary>
    public static TheoryData<bool> ThroughTheReadValidators => [false, true];

    private static WorkspaceReference Reference(bool throughTheReadValidators)
        => throughTheReadValidators ? new MeshNodeReference() : new CollectionReference(nameof(MeshNode));

    [Theory]
    [MemberData(nameof(ThroughTheReadValidators))]
    public async Task WhenTheHubIsRecycled_TheReadIsAnsweredShuttingDown(bool throughTheReadValidators)
    {
        var path = await CreateActiveNode($"granted-then-recycled-{throughTheReadValidators}");

        var (answer, failure) = await ReadAcross(path, Reference(throughTheReadValidators), ResolveOnceTheScopeIsClosed,
            async () => await RequestHub.RecycleNode(path, reason: "dispose the hub behind a granted read")
                .Should().Within(TestTimeouts.Convergence).Emit("the address answers from a fresh activation"));

        answer.Should().Be($"nack:{ErrorType.ShuttingDown}", "the address is coming back, so the caller must ask again");
        failure.Should().NotBeNull();
        ShutdownNack.IsAnsweredByOwner(failure?.Message, path).Should().BeTrue("the owner refused, not the routing");
    }

    /// <summary>A read validator that faults because the hub is gone reached no verdict: ask again.</summary>
    [Fact]
    public async Task WhenAReadValidatorFaultsOnTheRecycledHub_TheReadIsAnsweredShuttingDown()
    {
        var path = await CreateActiveNode("validator-on-a-gone-hub");

        var (answer, _) = await ReadAcross(path, new MeshNodeReference(), ResolveOnceTheScopeIsClosed,
            async () => await RequestHub.RecycleNode(path, reason: "dispose the hub under a read validator")
                .Should().Within(TestTimeouts.Convergence).Emit("the address answers from a fresh activation"),
            inTheValidator: true);

        answer.Should().Be($"nack:{ErrorType.ShuttingDown}", "no verdict was reached, and the address is coming back");
    }

    [Fact]
    public async Task WhenTheNodeIsDeleted_TheReadIsAnsweredNotFound()
    {
        var path = await CreateActiveNode("granted-then-deleted");

        var (answer, failure) = await ReadAcross(path, Reference(false), ResolveOnceTheScopeIsClosed,
            async () =>
            {
                await NodeFactory.DeleteNode(path)
                    .Should().Within(TestTimeouts.Convergence).Emit("the node is deleted");
                // The delete retires the hub as a best effort. This test is about the answer once the hub
                // IS gone, so it makes sure of that; disposing it a second time does nothing.
                Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never)?.Dispose();
            });

        answer.Should().Be($"nack:{ErrorType.NotFound}", "a deleted address does not come back");
        failure?.NodeAbsent.Should().BeTrue();
    }

    /// <summary>The control: the same fault on a LIVE hub is a defect, so it is not reported as retryable.</summary>
    [Theory]
    [MemberData(nameof(ThroughTheReadValidators))]
    public async Task WhenAStepFaultsOnALiveHub_TheReadIsRefusedAsAFault(bool throughTheReadValidators)
    {
        var path = await CreateActiveNode($"granted-then-faulted-{throughTheReadValidators}");

        var (answer, failure) = await ReadAcross(path, Reference(throughTheReadValidators),
            _ => throw new ObjectDisposedException("something-else"), teardown: null);

        answer.Should().Be($"nack:{ErrorType.Unknown}", "asking again would turn a defect into a retry loop");
        failure?.Message.Should().NotContain("shutting down");
    }
}
