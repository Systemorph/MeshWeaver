using System;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// The Absent outcome of <c>GetMeshNodeOutcome</c> must reach its subscriber under the identity the
/// READ was issued with (#8757: the never-null guard's
/// <c>hub=arodriguez/TtTrialCompany, message=CreateNodeRequest, target=portal/nodeops-…</c> refusal).
///
/// <para><b>The defect.</b> A routing NotFound answers the read with a <see cref="DeliveryFailure"/>,
/// which <c>HandleCallbacks</c> hands to the read's <c>OnError</c>. <c>hub.Observe</c> restores the
/// captured identity on <c>OnNext</c> only, so that callback runs under whatever the NACK delivery
/// carries, and the Orleans router's NACK carries none. <c>GetMeshNodeOutcome</c> emitted
/// <see cref="NodeReadOutcome.Absent"/> from that callback with no identity scope, so the caller's
/// continuation (its documented use is "create on absent") ran with no identity:
/// <c>MeshService.CreateNode</c> captured <c>Context ?? CircuitContext</c> = null and the never-null
/// guard failed the create closed (memex, 2026-12-03 08:04:21.607Z NotFound, .609Z refusal).</para>
///
/// <para><b>The shape reproduced here</b>: an issuing hub with the default
/// <see cref="PostingIdentity.User"/> and no standing identity; a caller whose identity is ambient
/// only for the call; an owner that answers nothing itself; and a NotFound NACK carrying no
/// AccessContext, posted only once the read is subscribed, so it is dispatched on the issuing hub's
/// own turn and never replayed synchronously inside the caller's Subscribe, where the caller is still
/// ambient and the defect hides.</para>
/// </summary>
public class GetMeshNodeOutcomeAbsentRunsContinuationUnderCallerIdentityTest : HubTestBase
{
    private static readonly AccessContext Reader = new() { ObjectId = "reader-8757", Name = "Reader 8757" };

    public GetMeshNodeOutcomeAbsentRunsContinuationUnderCallerIdentityTest(ITestOutputHelper output) : base(output)
    {
    }

    [HubFact]
    public async Task AbsentAfterNotFoundNack_ReachesTheSubscriberUnderTheCallersIdentity()
    {
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var requests = new ReplaySubject<IMessageDelivery<GetDataRequest>>();

        // The OWNER: takes the probe and answers nothing itself; the NotFound is posted below.
        var owner = Mesh.GetHostedHub(
            CreateClientAddress(),
            c => c
                .WithHandler<GetDataRequest>((_, d) =>
                {
                    requests.OnNext(d);
                    return d.Processed();
                })
                .WithPostingIdentity(PostingIdentity.System));
        owner.Should().NotBeNull();
        await owner!.Started.WaitAsync(TestTimeouts.Convergence, TestContext.Current.CancellationToken);

        // The ISSUING hub: default PostingIdentity.User and no standing identity.
        var issuing = Mesh.GetHostedHub(CreateClientAddress(), c => c);
        issuing.Should().NotBeNull();
        await issuing!.Started.WaitAsync(TestTimeouts.Convergence, TestContext.Current.CancellationToken);

        // What the subscriber sees: the outcome, and the identity a post made in its callback would
        // carry (MeshService.CreateNode captures exactly Context ?? CircuitContext).
        var seen = new ReplaySubject<(NodeReadStatus Status, string Identity)>();
        using (access.SwitchAccessContext(Reader))
            issuing.GetMeshNodeOutcome(owner.Address.ToString(), TestTimeouts.Convergence)
                .Subscribe(
                    outcome => seen.OnNext((outcome.Status,
                        (access.Context ?? access.CircuitContext)?.ObjectId ?? "(null)")),
                    seen.OnError);

        var request = await requests.Should().Within(TestTimeouts.Convergence).Emit(
            "PRECONDITION: the read's probe must reach the owner");
        (request.AccessContext?.ObjectId ?? "(null)").Should().Be(Reader.ObjectId,
            "PRECONDITION: the probe is posted on the subscribing thread, where the caller is ambient");

        // Posted the way routing answers a path that is not there: correlated by request id and
        // carrying NO AccessContext, as the Orleans router's NACK does.
        using (access.SwitchAccessContext(null))
            owner.Post(
                new DeliveryFailure(request)
                {
                    ErrorType = ErrorType.NotFound,
                    Message = $"No node found at '{owner.Address}'",
                },
                o => o.WithTarget(request.Sender).WithRequestIdFrom(request));

        var observed = await seen.Should().Within(TestTimeouts.Convergence).Emit(
            "the read must settle once the NotFound arrives");
        Output.WriteLine($"[TEST] outcome={observed.Status}; subscriber identity={observed.Identity}");

        observed.Status.Should().Be(NodeReadStatus.Absent,
            "PRECONDITION: a routing NotFound is the documented evidence of absence");
        observed.Identity.Should().Be(Reader.ObjectId,
            "the Absent outcome answers the caller's read, and its documented use is a create on "
            + "absence, so it must reach the subscriber under the identity the read was issued with. "
            + "None here is the production symptom: the create made on it was failed closed by the "
            + "never-null guard (#8757)");
    }
}
