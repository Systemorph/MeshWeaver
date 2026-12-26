using System.Diagnostics;
using System.Reactive.Linq;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Mesh;

/// <summary>
/// Asks a per-node hub to recycle itself IF it serves an older build than the one its NodeType now
/// publishes. The hub decides from its own stale-build offer (<c>StaleBuildBanner</c>,
/// MeshWeaver.Graph), which is the one place that knows: the bound build is instance state,
/// invisible to any caller.
/// </summary>
/// <param name="Reason">Carried on the hub's own <see cref="DisposeRequest"/> (#3510).</param>
public record UpdateToNewestBuildRequest(string Reason) : IRequest<UpdateToNewestBuildResponse>;

/// <summary>Response to <see cref="UpdateToNewestBuildRequest"/>.</summary>
/// <param name="Recycling">True when the hub was stale and is now recycling itself; false when it
/// was already current (or a served-build mismatch, #2471, where a recycle re-binds the same copy),
/// in which case nothing was torn down.</param>
public record UpdateToNewestBuildResponse(bool Recycling);

/// <summary>
/// The portal's one-click <b>Update</b> (maintainer, 2026-11-22): recycle a page's hub ONLY while a
/// newer build is available, decided by the hub itself at the moment of the press.
///
/// <para>🚨 <b>Why the hub decides, and recycles itself.</b> The Update button is offered to every
/// viewer of a page, not only to holders of <c>Update</c>, because in the stale state the recycle
/// writes no data and binds a build the type already published. That argument holds only while the
/// hub IS stale, and only for ONE recycle. Two review findings on MeshWeaver#8458 shaped this:</para>
/// <list type="number">
///   <item>A button rendered from a menu snapshot can outlive the stale state (another viewer's
///     press, the automatic recycle), so the decision cannot be the rendered menu.</item>
///   <item>A "check, then the caller posts the dispose" is not atomic: two overlapping presses both
///     read "stale", and the second dispose lands on the fresh, current activation.</item>
/// </list>
/// <para>So the hub handles the request on its own action block, which is single-threaded: it
/// CLAIMS its offer (sets it to null, which also clears the button and the banner), answers, and
/// posts its own <see cref="DisposeRequest"/>. A second press finds no offer and is answered
/// <c>false</c> without any teardown. The answer is posted BEFORE the dispose, and the caller's
/// follow-up read can only arrive after both, so it queues behind the dispose and is answered by the
/// fresh activation (the read itself re-probes a <c>ShuttingDown</c> NACK, #1726).</para>
///
/// <para><b>A press that meets a hub ALREADY going down</b> (another viewer's press, the automatic
/// recycle) is refused <see cref="ErrorType.ShuttingDown"/> before any handler sees it. That is a
/// promise that the address comes back, not a verdict, so the press waits for the fresh activation
/// through the framework's own recycling-aware read and asks THAT hub, within the caller's budget
/// (<c>Doc/Architecture/RidingOutAShuttingDownAddress</c>). Without it the person read an error for an
/// update that was in fact running. Asking again cannot recycle twice: the refused request never ran,
/// and a hub on the newest build answers <c>false</c>.</para>
///
/// <para>What this does NOT close: a <see cref="DisposeRequest"/> is not permission-checked at its
/// target, so a client that skips this method can still post one. That is a property of the
/// platform's recycle surface, not of this button; see <c>Doc/Architecture/StaleStateUntilRecycle</c>
/// → <i>The Update button</i>.</para>
/// </summary>
public static class UpdateToNewestBuildExtensions
{
    /// <summary>
    /// Asks the hub at <paramref name="path"/> to recycle itself if a newer build is available, and
    /// emits <c>true</c> once the fresh activation answered a read; emits <c>false</c> when the hub
    /// was current, and nothing was torn down. Cold: the request is posted on Subscribe.
    /// </summary>
    /// <param name="hub">The caller's hub, which must outlive the target (see <see cref="HubRecycleExtensions"/>).</param>
    /// <param name="path">The page's node path.</param>
    /// <param name="reason">Carried on the target's <see cref="DisposeRequest"/> (#3510).</param>
    /// <param name="budget">How long to wait for the recycled address to answer again;
    /// <see cref="HubRecycleExtensions.DefaultRecycleBudget"/> when omitted.</param>
    public static IObservable<bool> UpdateToNewestBuild(
        this IMessageHub hub, string path, string reason, TimeSpan? budget = null)
        => Observable.Defer(() =>
        {
            var access = hub.ServiceProvider.GetService<AccessService>();
            return Ask(hub, path, reason, budget ?? HubRecycleExtensions.DefaultRecycleBudget,
                Stopwatch.StartNew(), access, access?.Context ?? access?.CircuitContext);
        });

    private static IObservable<bool> Ask(
        IMessageHub hub, string path, string reason, TimeSpan budget, Stopwatch elapsed,
        AccessService? access, AccessContext? caller)
        => Observable.Defer(() => hub.Observe(
                    new UpdateToNewestBuildRequest(reason),
                    o => o.WithTarget(new Address(path))))
            .Take(1)
            .Select(answer => answer.Message.Recycling)
            .Catch((Exception refusal) =>
            {
                var left = budget - elapsed.Elapsed;
                if (!MeshNodeStreamHandle.IsShuttingDownRefusal(refusal) || left <= TimeSpan.Zero)
                    return Observable.Throw<bool>(refusal);
                // The read is the JOIN: it answers only from an activation that serves again, so the
                // next ask never goes back to the hub that refused this one.
                var askAgain = hub.GetMeshNode(path, left).Take(1)
                    .SelectMany(_ => Ask(hub, path, reason, budget, elapsed, access, caller));
                // The refusal arrives under whatever identity its delivery carries. The read takes the
                // identity ambient when it is SUBSCRIBED and hands it on to the next ask, so the
                // presser's own is restored around exactly that subscribe.
                return Observable.Create<bool>(observer =>
                {
                    using (caller is null ? null : access?.SwitchAccessContext(caller))
                        return askAgain.Subscribe(observer);
                });
            })
            .SelectMany(recycling => recycling
                ? hub.GetMeshNode(path, budget).Take(1).Select(_ => true)
                : Observable.Return(false));
}
