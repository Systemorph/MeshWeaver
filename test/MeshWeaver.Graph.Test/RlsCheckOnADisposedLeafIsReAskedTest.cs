using System;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Security;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Issue #9863: the retry of a torn recursive delete was refused with
/// <c>Cannot delete '…/leaf060': The Delete permission check … could not be established: the
/// effective-permission read … failed (ObjectDisposedException … 'MeshWeaver.ServiceScope')</c>.
///
/// <para>The leaf's activation was disposed while it answered the pre-flight. The per-hub
/// <see cref="RlsNodeValidator"/> then read the permission fold from the dead scope
/// (<c>PermissionEvaluator.GetEffectivePermissions</c> resolving from the hub's provider) and
/// FOLDED the container's fault into an <c>Unavailable</c> verdict. Because it was a verdict and not
/// a fault, the pre-flight's teardown arm never saw it, never answered <c>ShuttingDown</c>, and
/// <c>RideOutRecyclingLeaf</c> never re-asked the fresh activation, so a dying activation decided
/// the delete. <see cref="RecursiveDeleteSurvivesARecycledLeafTest"/> pins that a fault which
/// REACHES the runner is re-asked. This test pins that RLS lets its own hub's teardown reach the
/// runner on a delete, instead of reporting it as an unestablished check.</para>
///
/// <para><b>Deterministic.</b> The race in CI was a disposal landing between the start of the RLS
/// chain and its fold read. Here the node's real activation is started (a ping to its address),
/// the RLS instance it serves is taken while it is alive, the hub is disposed and its disposal
/// awaited, and the instance is then asked. That is the state its fold read met in CI.</para>
/// </summary>
public class RlsCheckOnADisposedLeafIsReAskedTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    /// <summary>
    /// A caller whose check goes straight to the permission fold. An id with an '@' is not lockable
    /// (<c>AccountLocks.IsLockable</c>), so the account-lock gate, which reads the dead scope
    /// synchronously and so already throws out of <c>Validate</c>, is not on the way. That leaves
    /// the fold read inside the chain, where CI met the dead scope.
    /// </summary>
    private static readonly AccessContext FoldReader = new() { ObjectId = "mmuster@example.com", Name = "Max Muster" };

    [Fact(Timeout = 60000)]
    public async Task ADeleteCheckOnADisposedHub_RaisesTheTeardown_NotAnUnavailableVerdict()
    {
        var ct = TestContext.Current.CancellationToken;
        var (rls, hub, node) = await RlsOfADisposedLeaf("rls-dead-delete", ct);

        var outcome = await Outcome(rls.Validate(new NodeValidationContext
        {
            Operation = NodeOperation.Delete,
            Node = node,
            AccessContext = FoldReader,
        }), ct);

        outcome.Result.Should().BeNull(
            "a check that ran on a disposed activation decided nothing, and answering it as "
            + "'could not be established' is what refused the retry of the torn delete "
            + $"(got {outcome.Result?.Reason}: {outcome.Result?.ErrorMessage})");
        Assert.NotNull(outcome.Error);
        Output.WriteLine("raised: " + outcome.Error.GetType().Name + ": " + outcome.Error.Message);
        FaultClassifier.Classify(outcome.Error, new TeardownContext(hub.IsServiceScopeDisposed, hub.Address))
            .IsTeardown.Should().BeTrue(
                "the delete runners re-ask the fresh activation only on a fault they classify as this hub's teardown");
    }

    /// <summary>
    /// Every operation other than a delete keeps the fail-closed Unavailable answer: only the delete
    /// runners are known to classify a teardown fault.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task AnUpdateCheckOnADisposedHub_StaysAFailClosedUnavailableVerdict()
    {
        var ct = TestContext.Current.CancellationToken;
        var (rls, _, node) = await RlsOfADisposedLeaf("rls-dead-update", ct);

        var outcome = await Outcome(rls.Validate(new NodeValidationContext
        {
            Operation = NodeOperation.Update,
            Node = node,
            ExistingNode = node,
            AccessContext = FoldReader,
        }), ct);

        outcome.Error.Should().BeNull("only the delete runners are known to classify a teardown fault");
        Assert.NotNull(outcome.Result);
        outcome.Result.IsValid.Should().BeFalse("a check that could not be established never allows");
        outcome.Result.Reason.Should().Be(NodeRejectionReason.Unavailable);
    }

    /// <summary>
    /// Creates a node, starts its real per-node activation, takes the <see cref="RlsNodeValidator"/>
    /// that activation serves, then disposes the activation and waits for the disposal to complete.
    /// </summary>
    private async Task<(RlsNodeValidator Rls, IMessageHub Hub, MeshNode Node)> RlsOfADisposedLeaf(
        string id, CancellationToken ct)
    {
        var node = await NodeFactory.CreateNode(
                new MeshNode(id, TestPartition) { Name = id, NodeType = "Markdown" })
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

        var address = new Address(node.Path);
        await RequestHub.Observe(new PingRequest(), o => o.WithTarget(address))
            .Should().Within(TestTimeouts.Convergence).Emit("the ping starts the node's activation", ct);
        var hub = Mesh.GetHostedHub(address, HostedHubCreation.Never)
                  ?? throw new InvalidOperationException($"'{node.Path}' has no live activation after a ping");
        // POSITIVE CONTROL: a real node activation, the one that reads the permission fold.
        hub.Configuration.Get<EffectivePermissionsDelegate>().Should().NotBeNull(
            "the activation must carry the permission evaluator, otherwise this test measures a bare hub");
        var rls = hub.ServiceProvider.GetServices<INodeValidator>().OfType<RlsNodeValidator>().Single();

        hub.Dispose();
        await hub.DisposalCompleted.Take(1).DefaultIfEmpty()
            .Should().Within(TestTimeouts.Convergence).Emit("the leaf's hub must finish disposing", ct);
        // POSITIVE CONTROL: the scope the validator resolves from is gone.
        hub.IsServiceScopeDisposed().Should().BeTrue("otherwise this test measures a live hub");
        return (rls, hub, node);
    }

    private static async Task<(NodeValidationResult? Result, Exception? Error)> Outcome(
        IObservable<NodeValidationResult> validation, CancellationToken ct)
    {
        var outcome = new AsyncSubject<(NodeValidationResult? Result, Exception? Error)>();
        using var subscription = validation.Take(1).Subscribe(
            r => { outcome.OnNext((r, null)); outcome.OnCompleted(); },
            ex => { outcome.OnNext((null, ex)); outcome.OnCompleted(); },
            () => { outcome.OnNext((null, null)); outcome.OnCompleted(); });
        return await outcome.Should().Within(TestTimeouts.Convergence).Emit("the check must reach a terminal", ct);
    }
}
