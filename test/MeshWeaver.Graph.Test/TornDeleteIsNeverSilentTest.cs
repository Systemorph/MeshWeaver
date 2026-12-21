using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Issue #8993 - a recursive delete that fails with a REFUSAL (not a timeout) after it removed nodes has
/// left a torn subtree, and that must never be silent: the caller is told the subtree is partially deleted,
/// that a retry removes the rest, and how many nodes were removed - and a retry does.
///
/// <para>Production shape: <c>[DeleteNode] {Kind} path={Path} partial-deleted={Partial}</c> with an
/// <see cref="System.InvalidOperationException"/>. #6351 made the timeout arm and a leaf that answered
/// <c>Unavailable</c> say "partially deleted"; every other torn failure (a leaf's own refusal, a drain that never
/// emptied, a mid-cascade not-found) still answered with the last fault alone, and an
/// <see cref="System.InvalidOperationException"/> answered <c>ValidationFailed</c>, which
/// <c>IMeshService.DeleteNode</c> surfaces as an access-denied exception. Here the store refuses every delete
/// after 40 of 160, the way a backend that answers with a fault would.</para>
/// </summary>
public class TornDeleteIsNeverSilentTest(ITestOutputHelper output)
    : WideDeleteOnASerialisedWriteLaneTestBase(output)
{
    /// <inheritdoc />
    protected override int FanOutConcurrency => 8;

    private async Task<DeleteNodeResponse> Delete(DeleteNodeRequest request, CancellationToken ct) =>
        (await ObserveNodeOperation(request).Should().Within(90.Seconds()).Emit(
            "a delete always answers", ct)).Message;

    [Fact(Timeout = 120000)]
    public async Task ARefusalAfterRemovingNodes_AnswersATornSubtree_WithItsResumableState()
    {
        var rootPath = await SeedWideTree("torn-refused");
        Storage.RefuseAfterDeletes = 40;

        var response = await Delete(
            new DeleteNodeRequest(rootPath) { Recursive = true }, TestContext.Current.CancellationToken);
        Output.WriteLine(
            $"[delete] success={response.Success} reason={response.RejectionReason} "
            + $"removed={response.RemovedBeforeFailure} error={response.Error}");

        response.Success.Should().BeFalse("the store refused part of the subtree");
        response.RemovedBeforeFailure.Should().BeGreaterThan(0,
            "nodes were removed before the refusal, and the response must carry that count");
        response.RejectionReason.Should().Be(NodeDeletionRejectionReason.ChildDeletionFailed,
            "a torn subtree is not a validation verdict (which IMeshService.DeleteNode reports as access denied)");
        response.Error.Should().Contain("partially deleted",
            "nodes were removed before the failure, so the caller has to be told the subtree is torn");
        response.Error.Should().Contain("retrying",
            "the delete is idempotent, so the caller is told that asking again is meaningful");
        Assert.NotNull(response.Log);
        response.Log.Messages.Should().Contain(m => m.MessageKey == "activity.delete.partialRetriable",
            "the activity must record the torn state, not only the last fault");

        var left = await Storage.Inner.ListDescendantPaths(rootPath).Should().Within(10.Seconds()).Emit();
        left.Should().NotBeEmpty("the statement is only true if something really is left");
        left.Count.Should().BeLessThan(Leaves, "the statement is only true if something really was removed");
        // Against the store of record, not against the response's own bookkeeping: every path the
        // activity names as removed is really gone.
        response.Log.AffectedPaths.Should().NotBeEmpty("the activity names what left storage");
        response.Log.AffectedPaths.Should().NotContain(left,
            "a path the activity reports as removed must be absent from the store");
        (await Storage.Inner.Exists(rootPath).Should().Within(10.Seconds()).Emit())
            .Should().BeTrue("a bottom-up delete keeps the root until last, which is what makes the state resumable");
    }

    [Fact(Timeout = 120000)]
    public async Task ATornRefusal_ReachesTheMeshServiceCaller_AsTorn_NotAsAccessDenied_AndARetryFinishesIt()
    {
        var rootPath = await SeedWideTree("torn-refused-retried");
        Storage.RefuseAfterDeletes = 40;

        var failure = new AsyncSubject<Exception>();
        using var deleting = NodeFactory.DeleteNode(rootPath).Subscribe(
            _ => { },
            ex =>
            {
                failure.OnNext(ex);
                failure.OnCompleted();
            });
        var reported = await failure.Should().Within(90.Seconds()).Emit(
            "a store that refuses deletes must end the delete with a named failure",
            cancellationToken: TestContext.Current.CancellationToken);

        (reported is UnauthorizedAccessException).Should().BeFalse(
            $"a refused store is not a permission denial, got {reported.GetType().Name}: {reported.Message}");
        reported.Message.Should().Contain("partially deleted");
        reported.Message.Should().Contain("retrying");

        // The store serves again.
        Storage.RefuseAfterDeletes = null;

        var deleted = await NodeFactory.DeleteNode(rootPath).Should().Within(90.Seconds()).Emit(
            "a retry must remove what the failed delete left behind");
        deleted.Should().BeTrue();
        (await Storage.Inner.ListDescendantPaths(rootPath).Should().Within(10.Seconds()).Emit())
            .Should().BeEmpty("every leaf must be gone after the retry");
        (await Storage.Inner.Exists(rootPath).Should().Within(10.Seconds()).Emit())
            .Should().BeFalse("the root must be gone after the retry");
    }

    [Theory]
    [InlineData(NodeDeletionRejectionReason.ValidationFailed, 3, NodeDeletionRejectionReason.ChildDeletionFailed)]
    [InlineData(NodeDeletionRejectionReason.Unknown, 1, NodeDeletionRejectionReason.ChildDeletionFailed)]
    [InlineData(NodeDeletionRejectionReason.ValidationFailed, 0, NodeDeletionRejectionReason.ValidationFailed)]
    [InlineData(NodeDeletionRejectionReason.Unknown, 0, NodeDeletionRejectionReason.Unknown)]
    [InlineData(NodeDeletionRejectionReason.Unauthorized, 5, NodeDeletionRejectionReason.Unauthorized)]
    [InlineData(NodeDeletionRejectionReason.Unavailable, 5, NodeDeletionRejectionReason.Unavailable)]
    [InlineData(NodeDeletionRejectionReason.NodeNotFound, 5, NodeDeletionRejectionReason.NodeNotFound)]
    [InlineData(NodeDeletionRejectionReason.Conflict, 5, NodeDeletionRejectionReason.Conflict)]
    public void TheTornReason_ReplacesOnlyAnUnclassifiedOrValidationVerdict(
        NodeDeletionRejectionReason classified, int removed, NodeDeletionRejectionReason expected)
        => MeshExtensions.TornDeleteRejectionReason(classified, removed).Should().Be(expected);
}

/// <summary>
/// The other side of #8993: a descendant whose validator refuses its delete. That refusal is a
/// decision, and it is taken by the subtree-wide PRE-VALIDATION before anything is removed - so it
/// never tears the subtree, never reaches the torn reclassification, keeps its ValidationFailed and
/// carries no retry advice. (A leaf that answers ValidationFailed DURING the commit is the leaf's own
/// exception-type fallback for a store that refused the delete - the torn case the test above pins.)
/// </summary>
public class TornDeleteByALeafsOwnRefusalTest(ITestOutputHelper output)
    : WideDeleteOnASerialisedWriteLaneTestBase(output)
{
    /// <inheritdoc />
    protected override int FanOutConcurrency => 8;

    private const string RefusalReason = "this leaf is spoken for";
    private const string RootId = "torn-by-validator";

    private readonly RefuseOneDeletionValidator refusing =
        new($"{TestPartition}/{RootId}/leaf120", RefusalReason);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder).ConfigureServices(services => services
            .AddSingleton<INodeValidator>(refusing));

    [Fact(Timeout = 120000)]
    public async Task ADescendantsValidatorRefusal_RemovesNothing_KeepsItsReason_AndCarriesNoRetryAdvice()
    {
        var rootPath = await SeedWideTree(RootId);
        refusing.Armed = true;

        var response = (await ObserveNodeOperation(new DeleteNodeRequest(rootPath) { Recursive = true })
            .Should().Within(90.Seconds()).Emit("a delete always answers", TestContext.Current.CancellationToken)).Message;
        Output.WriteLine(
            $"[delete] success={response.Success} reason={response.RejectionReason} "
            + $"removed={response.RemovedBeforeFailure} error={response.Error}");

        response.Success.Should().BeFalse("one leaf's validator refused its delete");
        response.RemovedBeforeFailure.Should().Be(0,
            "the refusal is decided by the pre-validation, before the commit removes anything");
        response.RejectionReason.Should().Be(NodeDeletionRejectionReason.ValidationFailed,
            "a leaf's own refusal is a decision about the node, not a child that could not be deleted for now");
        response.Error.Should().Contain(RefusalReason, "the refusing validator's own sentence reaches the caller");
        response.Error.Should().NotContain("retrying",
            "a retry meets the same validator and removes nothing more, so it must not be advised");
        (await Storage.Inner.ListDescendantPaths(rootPath).Should().Within(10.Seconds()).Emit())
            .Count.Should().Be(Leaves, "nothing under the root left the store of record");
    }
}
