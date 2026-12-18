using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// How often a per-NodeType hub re-checks an in-flight compile status (<c>Pending</c>/<c>Compiling</c>)
/// for abandonment. Registered in DI only to shorten the check in a test; production uses the default.
/// </summary>
/// <param name="Interval">The re-check period while the type is in flight.</param>
public sealed record AbandonedInFlightWatchdogOptions(TimeSpan Interval)
{
    /// <summary>The production period: the floor itself, so a wedge is noticed within two floors.</summary>
    public static AbandonedInFlightWatchdogOptions Default { get; } = new(NodeTypeCompilationHelpers.InFlightStaleAfter);
}

/// <summary>
/// 🚨 <b>An abandoned in-flight compile status is settled and re-dispatched without waiting for a release
/// request</b> (MeshWeaver#9425).
///
/// <para><c>Pending</c>/<c>Compiling</c> is the single-flight lock. The release-request watcher settles a
/// status that has outlived <see cref="NodeTypeCompilationHelpers.InFlightStaleAfter"/> and that no live
/// compile owns (#8568) — but only when a release request ARRIVES. With none arriving the lock held for
/// days: measured on two instances over 72 h, 96 such settles, median age 70 h, the oldest 30 days, each
/// one cleared only because an unrelated merge happened to raise a request. Meanwhile the type served its
/// previous build and a source fix could not reach it.</para>
///
/// <para>This watchdog is the missing clock. While the own record is in flight it re-checks every
/// <see cref="AbandonedInFlightWatchdogOptions.Interval"/>; when the status is past the floor
/// (<see cref="NodeTypeCompilationHelpers.InFlightCompileIsStale"/>) and no live compile owns it
/// (<see cref="NodeTypeCompilationHelpers.CompileOwnerIsLive"/> — a Running, recently written activity
/// owns it however long it runs), it raises ONE release request on the own record. Everything after that is
/// the proven #8568 path: the release watcher settles the abandoned status <c>Unavailable</c> with its
/// reason and dispatches the request through the one <c>Pending</c> door. Nothing here writes a status.</para>
///
/// <para>Bounded: at most <see cref="MaxRaisesPerActivation"/> raises per hub activation without the
/// type reaching <c>Ok</c> in between. The <c>Unavailable</c> settle a raise itself causes does NOT reset
/// the count — that is the watchdog's own effect, not a compile that finished — so a compile that dies
/// every time is retried a few times and then said at Error, never re-run every floor forever.</para>
/// </summary>
public static class AbandonedInFlightWatchdog
{
    /// <summary>Raises per activation without the type reaching <c>Ok</c> in between before the watchdog stops.</summary>
    public const int MaxRaisesPerActivation = 3;

    /// <summary>
    /// When the in-flight status of <paramref name="def"/> began, if it is in flight and past the floor at
    /// <paramref name="now"/>; otherwise <c>null</c>. Ownership is a separate, read question
    /// (<see cref="NodeTypeCompilationHelpers.CompileOwnerIsLive"/>). A request that is already standing
    /// does not exempt the record: it was filtered out while the status was young and is re-read only on
    /// the next emission, which the raise below produces. Pure.
    /// </summary>
    public static DateTimeOffset? StaleSince(NodeTypeDefinition def, DateTimeOffset now)
        => def.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling
            ? NodeTypeCompilationHelpers.InFlightCompileIsStale(def, now)
            : null;

    /// <summary>Installs the watchdog on a per-NodeType hub's own record. Disposed with the hub.</summary>
    public static IDisposable Install(IMessageHub hub, IWorkspace workspace)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.CompileWatcher");
        var access = hub.ServiceProvider.GetService<AccessService>();
        var interval = (hub.ServiceProvider.GetService<AbandonedInFlightWatchdogOptions>()
            ?? AbandonedInFlightWatchdogOptions.Default).Interval;
        var hubPath = hub.Address.Path;
        var ownStream = workspace.GetMeshNodeStream();
        // Written from the stream's emission and from the owner's write lambda: Interlocked, never a bare int.
        var raises = 0;

        return ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub,
            () => ownStream
                .Select(node => node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions))
                .OfType<NodeTypeDefinition>()
                // A new in-flight episode (or its end) restarts the clock; unrelated writes to the record
                // (source versions, adoption stamps) do not.
                .DistinctUntilChanged(def => (def.CompilationStatus, def.LastCompileStartedAt, def.LastReleaseRequestHandledAt))
                .Select(def =>
                {
                    if (def.CompilationStatus is not (CompilationStatus.Pending or CompilationStatus.Compiling))
                    {
                        if (def.CompilationStatus is CompilationStatus.Ok)
                            Interlocked.Exchange(ref raises, 0);
                        return Observable.Empty<long>();
                    }
                    return Observable.Interval(interval);
                })
                .Switch(),
            _ => Check(),
            logger,
            "AbandonedInFlightWatchdog");

        void Check()
        {
            if (Volatile.Read(ref raises) >= MaxRaisesPerActivation)
                return;
            ownStream.Take(1)
                .Select(node => node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions))
                .SelectMany(def =>
                {
                    var now = DateTimeOffset.UtcNow;
                    if (def is null || StaleSince(def, now) is not { } since)
                        return Observable.Empty<MeshNode>();
                    return NodeTypeCompilationHelpers.CompileOwnerIsLive(hub, def, now)
                        .SelectMany(live => live
                            ? Observable.Empty<MeshNode>()
                            : access.RunAsSystem(() => workspace.GetMeshNodeStream().Update(curr =>
                            {
                                // Re-verify inside the owner's write: the very episode observed (the same key the
                                // clock is restarted on), still abandoned.
                                if (curr.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions) is not { } cur
                                    || cur.CompilationStatus != def.CompilationStatus
                                    || cur.LastCompileStartedAt != def.LastCompileStartedAt
                                    || cur.LastReleaseRequestHandledAt != def.LastReleaseRequestHandledAt
                                    || StaleSince(cur, now) is null)
                                    return curr;
                                if (Interlocked.Increment(ref raises) >= MaxRaisesPerActivation)
                                    logger?.LogError(
                                        "[AbandonedInFlightWatchdog] {HubPath}: raised the {Max}th release request for an "
                                        + "abandoned {Status} status without the type reaching Ok in between — the watchdog "
                                        + "stops for this activation; a Compile or a recycle retries (MeshWeaver#9425)",
                                        hubPath, MaxRaisesPerActivation, cur.CompilationStatus);
                                logger?.LogWarning(
                                    "[AbandonedInFlightWatchdog] {HubPath}: {Status} since {Since:u} and no live compile owns "
                                    + "it (activity {Activity}); raising a release request so the abandoned state is settled "
                                    + "and re-dispatched (MeshWeaver#9425)",
                                    hubPath, cur.CompilationStatus, since, cur.LastCompilationActivityPath ?? "none");
                                // Monotonic, like every writer of the trigger: never move a newer request backwards.
                                return curr with
                                {
                                    Content = cur with
                                    {
                                        RequestedReleaseAt = cur.RequestedReleaseAt is { } r && r > now ? r : now,
                                    }
                                };
                            })));
                })
                .Subscribe(
                    _ => { },
                    ex => logger?.LogWarning(ex,
                        "[AbandonedInFlightWatchdog] {HubPath}: could not check or raise for an in-flight status", hubPath));
        }
    }
}
