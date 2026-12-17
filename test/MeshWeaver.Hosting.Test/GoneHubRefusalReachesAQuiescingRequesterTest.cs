using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Security;
using MeshWeaver.Messaging;
using MeshWeaver.ServiceProvider;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Systemorph/MeshWeaver#8958 — the access gate's "this hub is GONE" refusal must reach a requester
/// that is <see cref="MessageHubRunLevel.Quiescing"/> during a WHOLE-TREE teardown.
///
/// <para><b>The defect.</b> <see cref="AccessControlPipeline"/> answers a delivery whose gate could
/// not run because the hub is gone with the recycling refusal (<see cref="ErrorType.ShuttingDown"/>).
/// It posted that answer through the PARENT, and only while the parent was below
/// <see cref="MessageHubRunLevel.DisposeHostedHubs"/>; otherwise it posted nothing and returned
/// <c>Forwarded</c> — "nobody is waiting anyway". During a whole-tree teardown a sibling IS waiting:
/// it is Quiescing on that callback, and without the answer it sits out its whole quiesce budget
/// (the shape of the Plugins CI teardown check that failed a passing test, #8955). The fix posts
/// through the hub's own <c>Post</c>, whose teardown seam carries a correlated NACK through a live
/// parent, else in-process to the Quiescing requester (#4072).</para>
///
/// <para><b>The stage below</b> is the gate's detached verdict reduced to its mechanism: the turn
/// returns <c>Forwarded</c> at once, and when the test releases it the gate's real gone-hub branch
/// (<see cref="AccessControlPipeline.AnswerGoneHub"/>) runs with the disposed-scope exception the
/// gate throws on a closed lifetime scope.</para>
/// </summary>
public class GoneHubRefusalReachesAQuiescingRequesterTest(ITestOutputHelper output) : HubTestBase(output)
{
    private record GatedRequest : IRequest<GatedResponse>;

    private record GatedResponse;

    private record ParkTurn;

    private static readonly Address ParentAddress = new("gone-hub-parent", "1");
    private static readonly Address VictimAddress = new("gone-hub-victim", "1");
    private static readonly Address ChildAddress = new("gone-hub-child", "1");
    private static readonly Address RequesterAddress = new("gone-hub-requester", "1");

    private static ObjectDisposedException DisposedScope() =>
        new(MeshServiceProvider.DisposedObjectName, MeshServiceProvider.DisposedMessage);

    /// <summary>A hub whose gate verdict is detached from its turn and, when released, finds the hub
    /// gone — the production gone-hub branch answers.</summary>
    private static MessageHubConfiguration Victim(
        MessageHubConfiguration c, AsyncSubject<Unit> release, AsyncSubject<Unit> captured)
        => c
            .WithPostingIdentity(PostingIdentity.System)
            .WithTypes(typeof(GatedRequest), typeof(GatedResponse), typeof(ParkTurn))
            .AddDeliveryPipeline(p => p.AddPipeline((delivery, ct, next) =>
            {
                if (delivery.Message is not GatedRequest)
                    return next.Invoke(delivery, ct);
                release
                    .Subscribe(_ => AccessControlPipeline.AnswerGoneHub(p.Hub, delivery, DisposedScope(), null), _ => { });
                captured.OnNext(Unit.Default);
                captured.OnCompleted();
                return Observable.Return(delivery.Forwarded());
            }))
            .WithHandler<GatedRequest>((_, d) => d.Processed());

    /// <summary>A child that parks its own action block, pinning its owner AT DisposeHostedHubs.</summary>
    private static MessageHubConfiguration ParkedChild(
        MessageHubConfiguration c, AsyncSubject<Unit> parked, Func<bool> released)
        => c
            .WithPostingIdentity(PostingIdentity.System)
            .WithTypes(typeof(ParkTurn))
            .WithHandler<ParkTurn>((_, d) =>
            {
                parked.OnNext(Unit.Default);
                parked.OnCompleted();
                SpinWait.SpinUntil(released, TimeSpan.FromSeconds(60));
                return d.Processed();
            });

    /// <summary>
    /// Parent, victim and requester are torn down together: the parent is past
    /// <c>DisposeHostedHubs</c> when the victim's gate finds itself gone, and the requester is
    /// Quiescing on this very callback. It must hear the <see cref="ErrorType.ShuttingDown"/>
    /// refusal — not its own quiesce cut-off (<see cref="HubDisposedBeforeResponseException"/>),
    /// which with a five-minute budget would not arrive within the test's bound at all.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheGoneHubRefusal_UnderAWholeTreeTeardown_ReachesTheQuiescingRequester()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new AsyncSubject<Unit>();
        var captured = new AsyncSubject<Unit>();
        var parked = new AsyncSubject<Unit>();
        var releaseChild = 0;

        var parent = Mesh.GetHostedHub(ParentAddress, c => c.WithPostingIdentity(PostingIdentity.System), HostedHubCreation.Always)!;
        var requester = parent.GetHostedHub(RequesterAddress, c => c
            .WithPostingIdentity(PostingIdentity.System)
            .WithTypes(typeof(GatedRequest), typeof(GatedResponse))
            .WithQuiesceTimeout(TimeSpan.FromMinutes(5)), HostedHubCreation.Always)!;
        var victim = parent.GetHostedHub(VictimAddress, c => Victim(c, release, captured), HostedHubCreation.Always)!;
        victim.GetHostedHub(ChildAddress,
                c => ParkedChild(c, parked, () => Volatile.Read(ref releaseChild) == 1), HostedHubCreation.Always)
            .Should().NotBeNull();

        try
        {
            var requestId = Guid.NewGuid().ToString("N");
            var response = requester
                .Observe((object)new GatedRequest(), o => o.WithTarget(VictimAddress), requestId)!
                .FirstAsync()
                .Await(ct);
            await captured.Should().Within(TestTimeouts.Convergence).Emit(
                "the victim's gate must have taken the request and detached its verdict");

            victim.Post(new ParkTurn(), o => o.WithTarget(ChildAddress));
            await parked.Should().Within(TestTimeouts.Convergence).Emit("the child's block must be parked");

            parent.Dispose();
            // The precondition of the former skip: the parent past DisposeHostedHubs (the old
            // guard declined), the victim at DisposeHostedHubs, the requester Quiescing on the answer.
            await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
                .Where(_ => parent.RunLevel >= MessageHubRunLevel.DisposeHostedHubs
                            && victim.RunLevel == MessageHubRunLevel.DisposeHostedHubs
                            && requester.RunLevel == MessageHubRunLevel.Quiescing)
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
            Output.WriteLine(
                $"[fence] parent={parent.RunLevel} victim={victim.RunLevel} requester={requester.RunLevel} — the gate answers NOW");

            release.OnNext(Unit.Default);
            release.OnCompleted();

            var failure = await Assert.ThrowsAsync<DeliveryFailureException>(
                () => response.WaitAsync(TestTimeouts.Convergence, ct));
            Output.WriteLine($"NACK: errorType={failure.Failure!.ErrorType} message={failure.Failure.Message}");
            var trail = Mesh.DescribeRequestFate(requestId);
            Output.WriteLine($"trail: {trail}");

            failure.Failure.ErrorType.Should().Be(ErrorType.ShuttingDown,
                "a gone hub answers in the recycling vocabulary, so the caller re-probes");
            MeshNodeStreamCache.IsTransientOwnerFailure(new InvalidOperationException(failure.Failure.Message))
                .Should().BeTrue("the refusal keeps the wording every transient classifier matches");
            trail.Should().Contain("NACK_DELIVERED_IN_PROCESS",
                "with the parent past DisposeHostedHubs the post seam hands the NACK to the requester in-process");

            await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
                .Where(_ => requester.RunLevel > MessageHubRunLevel.Quiescing)
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
            Output.WriteLine($"[requester] {requester.RunLevel} — its quiesce ended on the answer, not on its budget");
        }
        finally
        {
            Volatile.Write(ref releaseChild, 1);
            release.OnNext(Unit.Default);
            release.OnCompleted();
        }
    }

    /// <summary>
    /// The targeted teardown (a recycle): the parent stays live, and the refusal still reaches the
    /// requester — through the parent, as before the fix.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheGoneHubRefusal_UnderATargetedTeardown_ReachesTheRequesterThroughTheLiveParent()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new AsyncSubject<Unit>();
        var captured = new AsyncSubject<Unit>();
        var parked = new AsyncSubject<Unit>();
        var releaseChild = 0;

        var requester = Mesh.GetHostedHub(RequesterAddress, c => c
            .WithPostingIdentity(PostingIdentity.System)
            .WithTypes(typeof(GatedRequest), typeof(GatedResponse)), HostedHubCreation.Always)!;
        var victim = Mesh.GetHostedHub(VictimAddress, c => Victim(c, release, captured), HostedHubCreation.Always)!;
        victim.GetHostedHub(ChildAddress,
                c => ParkedChild(c, parked, () => Volatile.Read(ref releaseChild) == 1), HostedHubCreation.Always)
            .Should().NotBeNull();

        try
        {
            var requestId = Guid.NewGuid().ToString("N");
            var response = requester
                .Observe((object)new GatedRequest(), o => o.WithTarget(VictimAddress), requestId)!
                .FirstAsync()
                .Await(ct);
            await captured.Should().Within(TestTimeouts.Convergence).Emit(
                "the victim's gate must have taken the request and detached its verdict");

            victim.Post(new ParkTurn(), o => o.WithTarget(ChildAddress));
            await parked.Should().Within(TestTimeouts.Convergence).Emit("the child's block must be parked");

            victim.Dispose();
            await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
                .Where(_ => victim.RunLevel == MessageHubRunLevel.DisposeHostedHubs)
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
            Mesh.RunLevel.Should().Be(MessageHubRunLevel.Started, "this is a TARGETED teardown — the parent is live");

            release.OnNext(Unit.Default);
            release.OnCompleted();

            var failure = await Assert.ThrowsAsync<DeliveryFailureException>(
                () => response.WaitAsync(TestTimeouts.Convergence, ct));
            Output.WriteLine($"NACK: errorType={failure.Failure!.ErrorType} message={failure.Failure.Message}");
            var trail = Mesh.DescribeRequestFate(requestId);
            Output.WriteLine($"trail: {trail}");

            failure.Failure.ErrorType.Should().Be(ErrorType.ShuttingDown);
            trail.Should().Contain("REPLY_FORWARDED_THROUGH_PARENT",
                "the post seam carries the refusal through the live parent");
        }
        finally
        {
            Volatile.Write(ref releaseChild, 1);
            release.OnNext(Unit.Default);
            release.OnCompleted();
        }
    }
}
