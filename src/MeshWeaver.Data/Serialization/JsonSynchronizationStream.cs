using System.Reactive;
using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Json;
using MeshWeaver.Domain;
using MeshWeaver.Messaging;
using MeshWeaver.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Data.Serialization;

/// <summary>
/// Thrown by <c>ApplyAdd</c>/<c>ApplyReplace</c>/<c>ApplyRemove</c> when a patch's array
/// index doesn't match the locally cached snapshot (drift between the owner's cached
/// JSON view and the authoritative entity store). The upstream <c>ToDataChanged</c>
/// catches this and falls back to emitting a <see cref="ChangeType.Full"/> snapshot
/// so subscribers can resync.
/// </summary>
public sealed class StaleStreamStateException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="StaleStreamStateException"/> class.
    /// </summary>
    /// <param name="message">A message describing the drift that was detected.</param>
    public StaleStreamStateException(string message) : base(message) { }
}

/// <summary>
/// The terminal a subscriber's sync stream ends with when it has stopped re-asking its owner:
/// the owner refused the stream more often than the recycle re-arm budget allows, or one dying
/// activation kept refusing it past the ride-out budget.
///
/// <para>🚨 Why the give-up is a TERMINAL and not a log line (#5011, #6602). The give-up used to
/// disarm the re-ask and leave the stream ALIVE on its last value. A reader then held a frozen
/// snapshot that rendered exactly like a live one — no error, no completion, nothing for its own
/// recovery to react to — which is how the fleet watch read <c>Ops/Status/*</c> as current while
/// nothing reached it any more. Ending the stream hands the decision to the reader, which owns the
/// signal for when to read again (the node's next write, a new listing frame); the cache evicts the
/// faulted entry so that next read opens a fresh subscription.</para>
/// </summary>
public sealed class SyncStreamOwnerRefusedException : InvalidOperationException, IClassifiedFault
{
    /// <summary>Every refusal counted was the owner's ShuttingDown verdict — "the address is coming
    /// back" — so for a reader this is a transient fault of the transport, never a defect.</summary>
    public string ClassifiedKind => FaultKind.Transient;

    /// <inheritdoc />
    public string? ClassifiedLayer => FaultLayer.Transport;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncStreamOwnerRefusedException"/> class.
    /// </summary>
    /// <param name="streamId">The subscriber-side stream id.</param>
    /// <param name="owner">The owner address that refused the stream.</param>
    /// <param name="message">What was observed: how many activations refused, and how often.</param>
    public SyncStreamOwnerRefusedException(string streamId, string owner, string message) : base(message)
    {
        StreamId = streamId;
        Owner = owner;
    }

    /// <summary>The subscriber-side stream id.</summary>
    public string StreamId { get; }

    /// <summary>The owner address that refused the stream.</summary>
    public string Owner { get; }
}

/// <summary>
/// JSON-patch helpers that translate between an entity store's JSON projection and typed
/// <see cref="ChangeItem{TStream}"/>/<see cref="EntityUpdate"/> changes, including RFC 6901 pointer
/// encoding/decoding used to address entities by collection and id.
/// </summary>
public static class JsonSynchronizationStream
{
    /// <summary>
    /// How many times one stream re-arms after the owner rejected its SubscribeRequest for being
    /// mid-recycle. A recycle answers within milliseconds and the re-ask activates the fresh hub,
    /// so the healthy case needs one; the bound exists purely so an owner stuck in a recycle LOOP
    /// degrades to the pre-existing orphaned-stream behaviour rather than becoming a resubscribe
    /// storm. It is not a budget to widen — if a stream needs more than this, the owner is
    /// recycling pathologically and THAT is the bug.
    ///
    /// <para>🚨 Counted per DISTINCT rejecting ACTIVATION since #2986, not per attempt. The
    /// sentence above says what this bound is for — "an owner stuck in a recycle LOOP" — and a
    /// loop is a succession of activations, each dying before it can answer. Three refusals from
    /// ONE activation is not that: it is one teardown the join failed to wait through, and
    /// charging it here spent the whole budget in 1 ms (CI 33523142249: activation
    /// <c>#017DA86C</c>, three times, RunLevel=Dead, inside one millisecond) and disarmed the
    /// latch for the life of the stream. The <c>ShuttingDown</c> NACK carries the activation
    /// identity for exactly this discrimination (#2025, <see cref="ShutdownNack"/>); riding out
    /// ONE dying activation is bounded separately by <see cref="MaxSameActivationReAsks"/>.</para>
    /// </summary>
    private const int MaxRecycleReArms = 3;

    /// <summary>
    /// How many consecutive re-asks one stream spends on the SAME dying activation before it stops
    /// riding that teardown out.
    ///
    /// <para>This is the TIME axis of the ride-out, and it is a different bound from
    /// <see cref="MaxRecycleReArms"/> (the ACTIVATION axis) — neither substitutes for the other.
    /// Paired with <c>SyncStreamOptions.RecycleReAskPace</c> (500 ms) it covers the 8 s
    /// <c>MessageHub.DisposalWatchdogTimeout</c>: past that window a wedged teardown is
    /// force-torn-down and the address is gone, so a re-ask that still meets the same activation
    /// after 8 s is meeting something no timer can rescue. At that point the latch says so
    /// (one Warning naming the activation and the NACK) instead of going silent, which is what
    /// made #2986 read as "slow" rather than "refused, N times, by a disposing hub".</para>
    /// </summary>
    private const int MaxSameActivationReAsks = 16;

    /// <summary>
    /// One "the owner told us it is going away" event on the recycle re-arm carrier: WHY (for the
    /// log line) and WHICH ACTIVATION said so (for the budget).
    ///
    /// <para><paramref name="Activation"/> is <c>null</c> when the event carries no activation
    /// identity — the owner's <c>StreamEndedEvent</c> announcement, or a NACK site that does not
    /// embed one yet. Null is never treated as "the same corpse": it charges the activation budget
    /// exactly as every rejection did before #2986, so a site that has not been taught to stamp an
    /// identity degrades to the old accounting rather than to an unbounded ride-out.</para>
    ///
    /// <para><paramref name="RouteRefusal"/> is set when NO owner activation refused at all: the
    /// <c>ShuttingDown</c> NACK carries no activation tag and no owner banner
    /// (<see cref="ShutdownNack.IsAnsweredByOwner"/>), i.e. the ROUTING LAYER answered — this host
    /// stopping (<c>"Host is shutting down, cannot route to …"</c>), a silo directory in flux during
    /// a roll, a pod hub not yet claimed. Such a refusal is not an owner activation and is never
    /// charged to the activation budget (#6729): see <c>RouteRefusalKey</c>.</para>
    /// </summary>
    /// <param name="Reason">Human-readable cause, logged with the re-ask.</param>
    /// <param name="Activation">The rejecting activation's stable tag, or null when unknown.</param>
    /// <param name="RouteRefusal">The routing layer's refusal text, or null when the owner answered.</param>
    private sealed record RecycleRejection(string Reason, string? Activation, string? RouteRefusal = null);

    /// <summary>
    /// Classifies a transient <c>ShuttingDown</c> NACK into the rejection the re-arm latch charges:
    /// the activation tag when the owner stamped one, and — when it did not AND the refusal does not
    /// carry the owner's banner — the routing layer's text, so the latch rides it out on the TIME
    /// axis instead of counting it as an owner activation (#6729).
    /// </summary>
    /// <param name="reason">Human-readable cause, logged with the re-ask.</param>
    /// <param name="message">The NACK text (<c>DeliveryFailureException.Message</c>).</param>
    /// <param name="owner">The owner the stream subscribed to.</param>
    private static RecycleRejection ClassifyShutdownNack(string reason, string? message, Address owner)
    {
        var tag = ShutdownNack.ExtractActivationTag(message);
        var fromRoute = tag is null && !ShutdownNack.IsAnsweredByOwner(message, owner);
        return new RecycleRejection(reason, tag, fromRoute ? message ?? string.Empty : null);
    }

    /// <summary>
    /// 🚨 The key a ROUTING-LAYER refusal is charged under in the ride-out ledger (#6729). It is not
    /// a hex activation token, so it can never collide with one.
    ///
    /// <para>Measured on memex-cloud 2026-10-13: pods <c>…-m2jn9</c> (19:52:18Z) and <c>…-54lxb</c>
    /// (20:01:57Z) each logged <c>"Application is shutting down..."</c> after their drain gave up
    /// with circuits still open, and in the SAME second every open circuit's sync streams — owners
    /// <c>rbuergi</c>, <c>Admin</c>, threads, payments, unrelated to one another — ended with
    /// <c>"4 DISTINCT owner activations have refused this stream"</c>. No owner had recycled: the
    /// subscriber's own router answered each re-ask <c>"Host is shutting down, cannot route to
    /// …"</c>, an untagged <c>ShuttingDown</c>. Untagged meant "a distinct activation", and with
    /// no local teardown to join the re-ask went out at once, so four router refusals inside a
    /// millisecond spent the activation budget and the give-up blamed an owner recycle loop that
    /// never happened — filed as some twenty incidents.</para>
    ///
    /// <para>A routing refusal is ONE condition — the route is unavailable — so it belongs on the
    /// TIME axis: paced by <c>RecycleReAskPace</c> and bounded by <see cref="MaxSameActivationReAsks"/>
    /// like a teardown being ridden out, and its give-up names the route, not the owner. A roll's
    /// directory flux settles inside that window; a stopping host disposes the stream with its hub
    /// before it runs out.</para>
    /// </summary>
    private const string RouteRefusalKey = "(route)";

    /// <summary>
    /// A rejection that has PAID for its re-ask, plus which of the two budgets paid — carried
    /// downstream rather than re-derived, because the counters keep moving while an attempt waits
    /// its turn in the re-arm <c>Concat</c>.
    /// </summary>
    /// <param name="Rejection">The rejection this attempt answers.</param>
    /// <param name="RidingOutSameActivation">
    /// True when the activation that refused us is the one that refused the PREVIOUS attempt — the
    /// same teardown, still draining, so this attempt rests before it re-asks instead of returning
    /// to the corpse microseconds later. Also true for every ROUTING-LAYER refusal (#6729): there is
    /// no teardown to join, so an un-paced re-ask would meet the same refusal at once.
    /// </param>
    private sealed record ReArmDecision(RecycleRejection Rejection, bool RidingOutSameActivation);

    /// <summary>
    /// 🚨 THE ONE PLACE a C# subscriber mints a <see cref="SubscribeRequest"/>. Every post — the
    /// INITIAL subscribe, the recycle / <c>StreamEndedEvent</c> re-subscribe, and the frame-loss
    /// resync in <c>SynchronizationStream.RequestFreshSnapshot</c> — goes through here.
    ///
    /// <para><b>Why a factory rather than three literals.</b> <see cref="SubscribeRequest"/> carries
    /// NEGOTIATED wire capabilities, and a capability is a property of the APPLIER this assembly
    /// ships — not of the moment one particular post is written. Declared at each call site, the
    /// initial subscribe said <c>AcceptsStringSplice = true</c> and the two RE-subscribes silently
    /// did not: the owner builds a fresh server-side stream for a re-subscribe it cannot match to a
    /// live one (the subscriber was evicted on a <c>TargetUnserved</c> verdict, the owner recycled,
    /// the sync hub was torn down), reads the capability off THAT request, and from then on fans out
    /// whole-string <c>replace</c> frames to a mirror that understands splices — reinstating the
    /// per-subscriber quadratic #1284/#1414 removed, permanently and silently, on exactly the paths
    /// that fire during a resync storm. Nothing fails; the bytes just go back up.</para>
    ///
    /// <para>Withdrawing a capability is invisible by construction — a <c>replace</c> is a shape every
    /// subscriber understands — so no test of the frames could ever notice. The fix is that there is
    /// no second place to forget: add a capability here and every subscribe declares it.</para>
    /// </summary>
    /// <param name="streamId">The subscriber-side stream id the owner keys its fan-out by.</param>
    /// <param name="reference">The workspace slice being subscribed to.</param>
    /// <param name="identity">Identity for the owner's access check, or <c>null</c> to leave unset.</param>
    internal static SubscribeRequest MintSubscribeRequest(
        string streamId, WorkspaceReference reference, string? identity) =>
        new(streamId, reference)
        {
            Identity = identity,
            // Declared by the assembly that also OWNS the applier (ApplyPatchWithCorrectUnescaping),
            // so the claim can never be wrong: whatever version of this code posts the subscribe is
            // the version that folds the frames.
            AcceptsStringSplice = true,
            // Same argument, same assembly: RouteStreamMessage (MeshWeaver.Data) is what splits a
            // coalesced recycle announcement back into one end per stream (#5532).
            AcceptsCoalescedStreamEnd = true,
        };

    /// <summary>
    /// Marks a <see cref="DeliveryFailure"/> that <see cref="RaiseVerdictOnStreamHub{TReduced}"/>
    /// relayed from the subscribing hub to the stream's own hub. The relay is protocol, not news:
    /// the sync hub's failure handler logs it at Debug, so an absent node read in a loop costs no
    /// more Warning lines than before the relay existed.
    /// </summary>
    internal const string SubscribeVerdictProperty = "SubscribeVerdict";

    /// <summary>
    /// 🚨 Raises the owner's subscribe VERDICT (NotFound, a refusal, a failed owner) on the
    /// stream's OWN <c>sync/{id}</c> hub — never on the turn of the hub that issued the
    /// <see cref="SubscribeRequest"/> (#7492, #7495, #7477).
    ///
    /// <para><b>Why.</b> The verdict is the answer to <c>hub.Observe(SubscribeRequest)</c>, so the
    /// SUBSCRIBING hub's <c>HandleCallbacks</c> delivers it, on that hub's action block. Calling
    /// <c>reduced.OnError</c> there ran every reader's error continuation inline on that block. For
    /// the node-stream cache the subscribing hub is <c>cache/{meshId}</c>, the ONE hub every node
    /// read of the process subscribes through — so a single reader that blocked in its error path
    /// held the whole process's reads behind it. Measured on memex-cloud: three cache hubs at
    /// <c>Executing(DeliveryFailure, …)</c> for 16 to 56 minutes with 6,000–9,000 deliveries
    /// queued, each wedge starting right after a <c>[ROUTE] NotFound</c> whose last logged line was
    /// <c>[SYNC_STREAM] OnError</c>, and every later read (a chat composer, a document view, a
    /// Space root) timing out with its trail at <c>QUEUED queue=main</c>.</para>
    ///
    /// <para>A stream's DATA never had this problem: <c>RouteStreamMessage</c> forwards each
    /// <c>DataChangedEvent</c> to the stream's own hub, so a reader stuck on a value holds up only
    /// its own stream. This makes the fault take the same road. The sync hub already handles an
    /// un-awaited <see cref="DeliveryFailure"/> by faulting its stream (its
    /// <c>WithStreamHandler&lt;DeliveryFailure&gt;</c>), and its initialization gate admits one, so
    /// re-posting the failure there is the existing protocol rather than a new message. The relayed
    /// delivery carries no <c>RequestId</c>, so no callback consumes it on the way in.</para>
    ///
    /// <para>Only a <see cref="DeliveryFailureException"/> is relayed: that is the shape the
    /// subscribing hub's turn delivers. Anything else (a stream with no hub left, a post the
    /// hub refuses) is raised inline exactly as before — the stream is never left without its
    /// terminal.</para>
    ///
    /// <para>🚨 <b>The hub's INTAKE VERDICT decides, never a run-level probe taken before the
    /// post.</b> The sync hub can cross into teardown between any check made here and the
    /// <c>Post</c>, and its teardown guard then hands back a <c>Failed</c> envelope having enqueued
    /// nothing. A non-null envelope is therefore not a relay: reading it as one returned without
    /// raising, and the stream lost its terminal for good. The decider is the one acceptance
    /// predicate, <see cref="IMessageDelivery.WasAcceptedForDelivery"/>, which every other carrier
    /// of a verdict reads (MeshWeaver#1174). With that deciding, a run-level probe adds nothing
    /// but the race, so there is none.</para>
    /// </summary>
    /// <typeparam name="TReduced">The stream's value type.</typeparam>
    /// <param name="reduced">The stream whose subscription the owner answered.</param>
    /// <param name="error">The verdict, as the <c>Observe</c> callback received it.</param>
    /// <param name="logger">Where a refused relay is reported before the inline fallback.</param>
    internal static void RaiseVerdictOnStreamHub<TReduced>(
        ISynchronizationStream<TReduced> reduced, Exception error, ILogger logger)
    {
        if (error is DeliveryFailureException { Failure: { } failure }
            && reduced.HubIfHeld() is { } streamHub)
        {
            try
            {
                if (streamHub.Post(failure, o => o
                        .WithTarget(streamHub.Address)
                        .WithProperty(SubscribeVerdictProperty, true)) is { WasAcceptedForDelivery: true })
                    return;
                logger.LogDebug(
                    "Stream {StreamId}: {Hub} refused the subscribe verdict (RunLevel={RunLevel}); raising it inline",
                    reduced.StreamId, streamHub.Address, streamHub.RunLevel);
            }
            catch (Exception relayFault)
            {
                logger.LogDebug(relayFault,
                    "Stream {StreamId}: could not relay the subscribe verdict to {Hub}; raising it inline",
                    reduced.StreamId, streamHub.Address);
            }
        }
        reduced.OnError(error);
    }

    // Mirror of MeshWeaver.Mesh.Security.WellKnownUsers.System — Data sits below
    // Mesh.Contract in the project graph and cannot reference it. Same literal
    // recognized by AccessService.ImpersonateAsSystem and PostgreSqlMeshQuery's
    // System-bypass short-circuit.
    private const string SystemUserId = "system-security";

    /// <summary>
    /// When the FIRST heartbeat fires on a fresh subscription. The rest keep the configured
    /// <see cref="SyncStreamOptions.HeartbeatInterval"/> cadence.
    ///
    /// <para>🚨 This number is the fix for the memex 2026-07-27 outage. A stream whose owner acked
    /// the subscribe and then went quiet delivered nothing until the first heartbeat poked it —
    /// 45.20s of every compile, measured, against 2.83s of Roslyn. Starting the heartbeat early
    /// turns that into a few seconds without inventing a new mechanism: it is the same
    /// fire-and-forget [SystemMessage] the stream already sends forever, just not withheld for a
    /// full interval first.</para>
    ///
    /// <para>Deliberately NOT a re-subscribe: each SubscribeRequest creates a
    /// <c>sync/{ClientId}</c> hub on the owner's single-threaded action block, so a re-subscribe
    /// probe becomes a storm under mass cold start (every deploy) — the failure
    /// <c>ChangeFeedResubscribeCoalesceTest</c> guards, and one an earlier version of this fix hit
    /// on CI. A heartbeat costs one message and creates nothing.</para>
    /// </summary>
    /// <summary>Fallback used only when no <see cref="SyncStreamOptions"/> is registered (bare
    /// Data-layer hosts). The configured <see cref="SyncStreamOptions.FirstHeartbeat"/> wins.</summary>
    internal static readonly TimeSpan FirstHeartbeat = TimeSpan.FromSeconds(5);

    // Hub-shaped principals leak from the workspace emission scheduler when an
    // upstream notification fires under a hub's own AsyncLocal (e.g. a `sync/{guid}`
    // inner sync hub stamped during its own initialization). Those addresses
    // have no AccessAssignment → owner RLS denies for them with
    // "user 'sync/…' lacks Read". When we detect one, we fall back to System
    // (real infrastructure context with whitelisted Permission.All) instead of
    // forwarding the hub-shape identity to the owner.
    //
    // ⚠️  Kept narrow on purpose: we MUST forward a real user identity through
    // (`rbuergi`, an Entra OID GUID, an email, etc.) so the owner's per-user
    // RLS gates correctly. This helper only neutralizes principals that are
    // clearly mesh-internal hub addresses.
    private static bool LooksLikeHubPrincipal(string objectId) =>
        objectId.StartsWith("sync/", StringComparison.OrdinalIgnoreCase)
        || objectId.StartsWith("mesh/", StringComparison.OrdinalIgnoreCase)
        || objectId.StartsWith("node/", StringComparison.OrdinalIgnoreCase)
        || objectId.StartsWith("activity/", StringComparison.OrdinalIgnoreCase)
        || objectId.StartsWith("portal/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The identity a remote subscribe runs under, resolved from the ambient
    /// <see cref="AccessService"/> context. <see cref="Id"/> is the value stamped on
    /// <c>SubscribeRequest.Identity</c>; <see cref="RealUser"/> is the captured context to
    /// re-apply around the post (null ⇒ the subscribe runs as System).
    /// </summary>
    internal readonly record struct RemoteSubscribeIdentity(string Id, AccessContext? RealUser)
    {
        /// <summary>True when a genuine end-user identity was resolved (not the System fallback).</summary>
        public bool IsRealUser => RealUser is not null;
    }

    /// <summary>
    /// Resolves the identity that <see cref="CreateExternalClient{TReduced,TReference}"/> will
    /// stamp on its <c>SubscribeRequest</c>.
    ///
    /// <para>🚨 This is ALSO the identity component of <c>Workspace._remoteStreamCache</c>'s key.
    /// The owner applies its RLS gate ONCE, at subscribe time, for exactly this identity — so the
    /// resulting stream carries that identity's permission view for its whole life. Cache key and
    /// subscribe identity must therefore be computed from the SAME function: if they ever drift,
    /// one identity's stream is served to another, which is a cross-user information disclosure
    /// (and, in the other ordering, a refused stream handed to a permitted reader whose view then
    /// renders empty). Both directions are pinned by
    /// <c>MeshWeaver.Security.Test/RemoteStreamCacheIdentityTest</c>.</para>
    ///
    /// <para>Prefer the REAL user when the ambient AccessContext identifies one (the typical
    /// Blazor-circuit / API-token path). Fall back to System ONLY when AsyncLocal carries no user
    /// — empty, or a hub-shaped principal (<c>sync/</c>, <c>mesh/</c>, <c>node/</c>, …) that leaked
    /// from a workspace emission scheduler.</para>
    /// </summary>
    internal static RemoteSubscribeIdentity ResolveSubscribeIdentity(AccessService? accessService)
    {
        var ambient = accessService?.Context ?? accessService?.CircuitContext;
        var isRealUser = ambient is not null
            && !string.IsNullOrEmpty(ambient.ObjectId)
            && !LooksLikeHubPrincipal(ambient.ObjectId);
        return isRealUser
            ? new RemoteSubscribeIdentity(ambient!.ObjectId!, ambient)
            : new RemoteSubscribeIdentity(SystemUserId, null);
    }

    private static ILogger GetLogger(IServiceProvider serviceProvider)
    {
        try
        {
            return serviceProvider.GetService<ILoggerFactory>()
                       ?.CreateLogger(typeof(JsonSynchronizationStream))
                   ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance.CreateLogger(typeof(JsonSynchronizationStream));
        }
        catch (ObjectDisposedException)
        {
            return Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance.CreateLogger(typeof(JsonSynchronizationStream));
        }
    }

    /// <summary>Lock-free monotonic max — keeps the highest observed version under concurrent writers.</summary>
    private static void InterlockedMax(ref long location, long value)
    {
        var current = System.Threading.Interlocked.Read(ref location);
        while (value > current)
        {
            var prior = System.Threading.Interlocked.CompareExchange(ref location, value, current);
            if (prior == current) return;
            current = prior;
        }
    }

    /// <summary>
    /// Subscribes to the mesh invalidation feed (resolved via reflection to avoid a
    /// Data → Mesh.Contract → Layout → Data project cycle) and invokes
    /// <paramref name="onOwnerChanged"/> with the announced node version when an event's Path
    /// equals the owner's bare path. Returns null if no change-feed service is registered.
    /// </summary>
    private static IDisposable? TrySubscribeOwnerPathChangeFeed(
        IServiceProvider serviceProvider, ILogger logger, string ownerPath, Action<long> onOwnerChanged)
    {
        try
        {
            var feedType = Type.GetType(
                "MeshWeaver.Mesh.Services.IMeshInvalidationFeed, MeshWeaver.Mesh.Contract",
                throwOnError: false);
            var feed = feedType is null ? null : serviceProvider.GetService(feedType);
            if (feed is null)
            {
                // Compatibility for minimal hosts that supply their own pre-split logical feed.
                feedType = Type.GetType(
                    "MeshWeaver.Mesh.Services.IMeshChangeFeed, MeshWeaver.Mesh.Contract",
                    throwOnError: false);
                feed = feedType is null ? null : serviceProvider.GetService(feedType);
            }
            if (feedType is null || feed is null) return null;

            var eventType = Type.GetType(
                "MeshWeaver.Mesh.Services.MeshChangeEvent, MeshWeaver.Mesh.Contract",
                throwOnError: false);
            if (eventType is null) return null;
            var pathProp = eventType.GetProperty("Path");
            if (pathProp is null) return null;
            var versionProp = eventType.GetProperty("Version");

            var helper = typeof(JsonSynchronizationStream).GetMethod(
                nameof(SubscribeOwnerPathChangeFeedHelper),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(eventType);
            return (IDisposable?)helper.Invoke(
                null, [feed, feedType, pathProp, versionProp, ownerPath, onOwnerChanged]);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex,
                "Stream subscriber could not attach MeshInvalidationFeed listener for {Owner} — falling back to heartbeat-only resubscribe.",
                ownerPath);
            return null;
        }
    }

    private static IDisposable? SubscribeOwnerPathChangeFeedHelper<TEvent>(
        object feed, Type feedType, System.Reflection.PropertyInfo pathProperty,
        System.Reflection.PropertyInfo? versionProperty, string ownerPath, Action<long> onOwnerChanged)
        where TEvent : class
    {
        Action<TEvent> handler = evt =>
        {
            try
            {
                if (pathProperty.GetValue(evt) is string p
                    && string.Equals(p, ownerPath, StringComparison.OrdinalIgnoreCase))
                    // Announce the node version the event carries (0 when unavailable) so the
                    // subscriber can decide whether it already RECEIVED that write through its
                    // own subscription — see the version-gated staleness check in
                    // CreateExternalClient.
                    onOwnerChanged(versionProperty?.GetValue(evt) is long v ? v : 0L);
            }
            catch { /* keep change-feed alive on handler faults */ }
        };
        var subscribe = feedType?.GetMethod("Subscribe");
        return (IDisposable?)subscribe!.Invoke(feed, [handler, null]);
    }

    internal static ISynchronizationStream CreateExternalClient<TReduced, TReference>(
        this IWorkspace workspace,
        Address owner,
        TReference reference,
        bool impersonateAsHub = false
    )
    where TReference : WorkspaceReference
    {
        var hub = workspace.Hub;
        // Typed since 2026-07-27: same condition, same ObjectDisposedException base (so the
        // Blazor circuit's `catch (ObjectDisposedException)` around BindStream still applies),
        // but now CLASSIFIABLE as the transient ErrorType.ShuttingDown when it escapes a
        // handler — the sibling refusal in SynchronizationStream's constructor throws the same
        // type, so "the host is going down, ask again" has ONE shape across stream creation.
        if (hub.RunLevel > MessageHubRunLevel.Started)
            throw new HubDisposingException(hub.Address, reference);

        var logger = GetLogger(hub.ServiceProvider);
        // link to deserialized world. Will also potentially link to workspace.
        var partition = reference is IPartitionedWorkspaceReference p ? p.Partition : null;

        // 🚨 ONE IDENTITY FOR THE WHOLE STREAM — the subscribe AND every input it sends.
        //
        // The owner of a layout area accepts its subscriber's input only from the identity the
        // area was subscribed for (StreamConfiguration.WithInputFromSubscriberOnly). The input this
        // stream sends — an edited value (PatchDataChangeRequest) or a data write
        // (DataChangeRequest) — must therefore leave under EXACTLY the identity its SubscribeRequest
        // left under. Both are posted the same way: inside the scope of the identity resolved here,
        // with no explicit AccessContext, so the posting hub's own pipeline stamps them both and
        // stamps them alike.
        //
        // This replaced a SECOND, separate capture: a snapshot of the ambient AccessService.Context
        // taken here and stamped EXPLICITLY on every input, while the subscribe was stamped by the
        // pipeline. The two disagree whenever the thread that opens the stream carries an ambient
        // identity the pipeline overrides — and a portal circuit does exactly that: Blazor runs a
        // render requested from an Rx callback on the CALLER's execution context, so an area opened
        // in a render triggered from a platform hub's turn sees `system-security` as ambient, while
        // the portal hub's post step stamps the circuit user on the subscribe. The owner recorded
        // the person as the subscriber and refused every edit as "opened under a different
        // sign-in" (Education journey run 39600717306: the Store paywall's coupon reached the owner
        // as nothing, and Redeem answered "Enter a coupon code."). Pinned by
        // MeshWeaver.Layout.Test/AnAreaOpenedOffActivityAcceptsItsSubscribersEditTest.
        //
        // The reason the snapshot existed still holds, and the scope covers it: the change
        // notifications below fire on the stream's own hub, whose AsyncLocal is whatever that turn
        // carried, so a post with nothing re-established would be attributed to that turn instead
        // of to this stream's subscriber.
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        // 🚨 Resolved through the SHARED helper so this identity is bit-for-bit the one
        // Workspace._remoteStreamCache keyed this stream under — see ResolveSubscribeIdentity.
        var subscribeIdentity = ResolveSubscribeIdentity(accessService);
        var ambient = subscribeIdentity.RealUser;
        var isRealUser = subscribeIdentity.IsRealUser;
        var identityForSubscribe = subscribeIdentity.Id;
        // The scope this stream's input is posted in. For a stream opened for a resolved identity it
        // is that identity — the one the subscribe is posted under (RunAs below) — and the post
        // carries no explicit AccessContext, so the pipeline stamps the input exactly as it stamped
        // the subscribe. Synchronous, around a synchronous Post: open while the post pipeline stamps
        // the delivery, closed before the turn moves on.
        IDisposable EnterSubscriberScope() =>
            isRealUser && accessService is not null
                ? accessService.SwitchAccessContext(ambient)
                : System.Reactive.Disposables.Disposable.Empty;
        // A stream opened with NO resolved identity (an infrastructure mirror — subscribed as System
        // below) keeps its established input attribution: whatever the request identity was when it
        // was opened, stamped explicitly, else the pipeline's own choice at post time. Such a stream
        // is not a person's view, and the owner does not hold its input to a subscriber.
        var infrastructureInputIdentity = isRealUser ? null : accessService?.Context;
        PostOptions WithInputIdentity(PostOptions options) =>
            infrastructureInputIdentity is null ? options : options.WithAccessContext(infrastructureInputIdentity);

        var reduced = new SynchronizationStream<TReduced>(
                new(owner, partition),
                hub,
                reference,
                workspace.ReduceManager.ReduceTo<TReduced>(),
                config => config
                    .WithClientId(config.Stream.StreamId)
            );
        // The identity every RE-subscribe of this mirror runs under — the one resolved above for the
        // initial subscribe, null for an infrastructure mirror (which re-subscribes as System, as it
        // subscribed). See SynchronizationStream.SubscriberContext.
        reduced.SubscriberContext = ambient;
        // …and a mirror opened AS ITS HUB keeps the hub's credential on every re-subscribe, exactly as
        // the initial subscribe and Resubscribe below apply it (review of #7016, thread 4340459051).
        reduced.SubscribeAsHub = impersonateAsHub ? hub.Address : null;


        if (typeof(TReduced) == typeof(JsonElement))
            reduced.RegisterForDisposal(
                reduced
                    .ToDataChanged<TReduced, PatchDataChangeRequest>(c => reduced.ClientId.Equals(c.ChangedBy))
                    .Synchronize()
                    .Where(x => x is not null)
                    .Subscribe(e =>
                    {
                        logger.LogDebug("Stream {streamId} sending change notification to owner {owner}",
                            reduced.StreamId, reduced.Owner);
                        using (EnterSubscriberScope())
                            hub.Post(e, o => WithInputIdentity(o.WithTarget(reduced.Owner)));
                    },
                    ex => logger.LogDebug(ex, "Stream {streamId} errored", reduced.StreamId))
            );

        else if (!owner.Equals(hub.Address))
            reduced.RegisterForDisposal(
                reduced
                    .ToDataChangeRequest(c => reduced.ClientId.Equals(c.StreamId))
                    .Synchronize()
                    .Where(x => x.Creations.Any() || x.Deletions.Any() || x.Updates.Any())
                    .Subscribe(e =>
                    {
                        logger.LogDebug("Stream {streamId} sending change notification to owner {owner}",
                            reduced.StreamId, reduced.Owner);
                        e = e with { ClientId = reduced.StreamId };
                        IMessageDelivery? delivery;
                        using (EnterSubscriberScope())
                            delivery = hub.Post(e, o => WithInputIdentity(o.WithTarget(reduced.Owner)));
                        if (delivery != null)
                        {
                            hub.Observe(delivery)
                                .Subscribe(
                                    response =>
                                    {
                                        if (response.Message is DataChangeResponse { Status: DataChangeStatus.Failed } failed)
                                        {
                                            var reason = DescribeFailure(failed.Log);
                                            logger.LogError("Stream {streamId} DataChangeRequest failed: {Error}",
                                                reduced.StreamId, reason);
                                            reduced.OnError(new InvalidOperationException(
                                                $"DataChangeRequest failed for stream {reduced.StreamId}: {reason}"));
                                        }
                                    },
                                    ex => reduced.OnError(ReportChangeRequestFault(logger, reduced.StreamId, ex)));
                        }
                    },
                    ex => logger.LogDebug(ex, "Stream {streamId} errored", reduced.StreamId))
            );


        // Post from `hub` (outer hub), NOT `reduced.Hub` (inner sync hub).
        // When the outer hub is the mesh hub, HierarchicalRouting skips sender-wrapping
        // (parentHub.Address.Type == MeshType check), so posting from the inner hub
        // would leave a bare `sync/{id}` subscriber. The owner hub then finds its OWN
        // local inner hub at that address and delivers DataChangedEvent locally instead of
        // routing it back. Posting from `hub` makes hub.Address the Subscriber, so
        // RouteStreamMessage on the outer hub correctly routes to the inner sync hub.
        //
        // Use hub.Observe(object, opts) — the register-before-post overload — to avoid
        // the race where the owner responds (first DataChangedEvent with ResponseFor) before
        // hub.Observe(delivery) registers the subject in responseSubjects. The owner side
        // sends the first DataChangedEvent as ResponseFor(subscribeDelivery), which causes
        // HandleCallbacks to fire and close the responseSubjects entry cleanly. Subsequent
        // DataChangedEvents flow through RouteStreamMessage as normal.
        //
        // 🚨 Identity selection: prefer the REAL user when the ambient AccessContext
        // identifies one (the typical Blazor-circuit / API-token path — middleware
        // set Context to the caller's identity before this Subscribe). Fall back to
        // System ONLY when AsyncLocal carries no user — empty, anonymous, or a
        // hub-shaped principal (`sync/`, `mesh/`, `node/`, `activity/`, …) that
        // leaked from a workspace emission scheduler. The earlier blanket
        // ImpersonateAsSystem here (88764f803) collapsed every Blazor LayoutArea
        // subscription onto System, so the User-node hub's Activity area saw
        // `system-security` instead of `rbuergi` and rendered the visitor profile
        // for the page owner. Per-user identity must flow into the SubscribeRequest
        // so the owner's RLS can enforce per-user reads; System fallback exists
        // only for the bare-infrastructure paths where no user identity exists.
        // The identity itself (subscribeIdentity / ambient / isRealUser) is resolved ONCE, at the
        // top of this method, because the input this stream sends is posted under the same one.

        // Keep-alive machinery (the 45s heartbeat + the change-feed resubscribe) for a
        // REMOTE owner is collected here so a TERMINAL failure of the initial
        // SubscribeRequest — the owner ADDRESS DOES NOT EXIST (DeliveryFailure / NotFound) —
        // can tear it ALL down. Without this, reduced.OnError only faults the SUBSCRIBERS;
        // the stream object lingers "errored but undisposed", and the heartbeat (registered
        // on the stream's DISPOSAL, not its error) keeps posting HeartBeatEvent to the
        // non-existent owner FOREVER → "[ROUTE] NotFound" every heartbeat interval, one
        // zombie subscription per open. Multiplied by Blazor re-render / per-cell fan-out
        // that re-opens absent paths, that ramps into the resubscribe storm that pins the
        // CPU. A terminal NotFound must STOP (the consumer re-asks if the node later appears,
        // ideally via an empty-on-absent query) — it must never auto-heartbeat/resubscribe.
        // CompositeDisposable is race-free: anything Add()ed after it is disposed is disposed
        // immediately, so the async onError tearing it down can't lose to the synchronous
        // heartbeat setup below (or vice-versa).
        // Tracked, so a stall in its teardown names the keep-alive entry (see TrackedCompositeDisposable).
        var keepAlive = new TrackedCompositeDisposable();
        reduced.RegisterForDisposal(keepAlive);
        // Initial SubscribeRequest — surface a terminal NotFound, nothing more.
        //   • NO retry/resubscribe loop — a watchdog that re-posts SubscribeRequest is the forbidden
        //     band-aid that stormed prod 2026-06-08.
        //   • NO aggressive per-attempt timeout — a 20ms cap faulted legitimate slow / cold-activating
        //     owners (a real per-node-hub subscribe needs SECONDS), which broke data sync across the
        //     whole portal (CI 7→61). We don't race the owner; it replies when it's ready.
        //   • NO caching of the not-found — a later real subscribe re-asks fresh.
        // The owner replies with the first DataChangedEvent (already forwarded to the inner sync hub
        // by RouteStreamMessage); a DeliveryFailure / NotFound — the owner ADDRESS DOES NOT EXIST —
        // surfaces as OnError, so we fault subscribers and dispose the keep-alive so nothing
        // heartbeats/resubscribes a non-existent owner. Reactive end-to-end: no await.
        //
        // 🚨 Carries the "the owner rejected us because it is recycling" signal from the subscribe
        // arm below to the re-arm wired further down (where Resubscribe is in scope).
        //
        // REPLAY, not a bare Subject. The rejection normally arrives long after both ends are
        // wired, but a same-process owner can NACK inside the subscribe call itself — before this
        // method reaches the re-arm — and a bare Subject drops an emission that has no subscriber
        // yet. That would resurrect the orphaned stream in exactly the fast local case this fix
        // exists for, and only sometimes: the classic invisible race.
        // Carries the rejecting ACTIVATION alongside the reason (#2986). Without it the latch
        // cannot tell "the same corpse refused me again — my join did not hold" from "a NEW
        // activation refused me — the address really is recycling in a loop", and those are the two
        // cases the budget below has to treat oppositely.
        var rejectedByRecycle = new System.Reactive.Subjects.ReplaySubject<RecycleRejection>(1);
        // Apply an explicit identity SCOPE for the post — do NOT rely on the ambient AsyncLocal
        // still being set. The scope is entered at SUBSCRIBE time, and a sync re-subscribe /
        // keep-alive / Blazor re-render fan-out fires on a background Rx scheduler where AsyncLocal
        // is WIPED. Previously a real user applied no scope and trusted AsyncLocal: when it was
        // wiped the SubscribeRequest delivery got a NULL AccessContext → PostPipeline fail-closed →
        // owner DENIES the subscribe → the consumer re-opens it → flood of denied SubscribeRequests
        // that wedged the Space hub (AgenticPension). Re-apply the CAPTURED user
        // (RunAs(ambient)) so the post carries the right identity regardless of thread;
        // non-user → RunAsSystem. Either way AccessContext is NEVER null, so the subscribe is
        // authorised (RLS still gates the user's actual Read) instead of fail-closed-denied.
        //
        // 🚨 RunAs/RunAsSystem, never `Observable.Using(() => access.SwitchAccessContext(…), …)`
        // (#1444/#1790). `Using` opens the AsyncLocal on the SUBSCRIBING thread and disposes it when
        // the inner observable TERMINATES — for this cross-hub request/response, the OWNER hub's
        // response thread — so the subscribing thread (a Blazor circuit, a hub turn, a re-render
        // fan-out) was left latched as the captured user or as `system-security`. RunAs owns both
        // ends inside one Subscribe, and keeps exactly the property the paragraph above needs: the
        // post below is still issued inside the scope.
        // 1 while the owner has ACKNOWLEDGED the subscription this stream holds (the initial
        // SubscribeRequest, or the latest re-subscribe), 0 before that and while a re-subscribe is
        // in flight. Only then does the heartbeat name the stream (#6047): the owner answers a named
        // heartbeat for a stream it does not serve with StreamEndedEvent, and a subscription still
        // on its way to a slow-initialising owner must never read as "unknown" — the heartbeat is
        // not deferred behind an owner's initialisation, a SubscribeRequest is.
        var acknowledged = 0;
        var postSubscribeRequest = () => hub.Observe(
                MintSubscribeRequest(reduced.StreamId, reference, identityForSubscribe),
                o => impersonateAsHub ? o.WithTarget(owner).ImpersonateAsHub(hub.Address) : o.WithTarget(owner))
            .Take(1);
        var observeSubscription = (isRealUser
                ? accessService.RunAs(ambient, postSubscribeRequest)
                : accessService.RunAsSystem(postSubscribeRequest))
            .Subscribe(
                _ =>
                {
                    // The owner sends the first DataChangedEvent as the response; it is already
                    // forwarded to the inner sync hub by RouteStreamMessage. Just acknowledge —
                    // and from now on the heartbeat may name this stream (see `acknowledged`).
                    Interlocked.Exchange(ref acknowledged, 1);
                    logger.LogDebug("SubscribeRequest for stream {StreamId} acknowledged by owner",
                        reduced.StreamId);
                },
                ex =>
                {
                    // 🚨 TRANSIENT shutdown reject (ErrorType.ShuttingDown): our SubscribeRequest
                    // raced the owner hub's DisposeRequest — a recycle / restart in flight, NOT a
                    // missing owner. The owner's fresh activation re-announces via the change feed
                    // and the resubscribe latch below re-sends the SubscribeRequest (~2s later in
                    // the recycle flow), so the ONLY correct reaction is to keep the stream and
                    // the keep-alive ALIVE and wait for that rehydration — exactly what happened
                    // under the pre-NACK silent drop. Faulting here killed the latch with the
                    // stream and wedged every reader of a mid-recycle NodeType to its timeout
                    // (CI 30003419841, NodeTypeCompileParkTest.RecycleRetry). This is not a
                    // retry/watchdog: nothing re-posts on a timer — recovery stays event-driven
                    // (change-feed announce → latch), the same protocol as an owner restart.
                    if (ex is DeliveryFailureException { Failure.ErrorType: ErrorType.ShuttingDown })
                    {
                        logger.LogDebug(
                            "SubscribeRequest for stream {StreamId} rejected — owner {Owner} is shutting down "
                            + "(recycle/restart in flight); keeping the stream alive and re-arming",
                            reduced.StreamId, owner);
                        // 🚨 …and RE-ARM, because the latch alone cannot recover this. The latch's
                        // only trigger is a mesh change-feed event on the owner's path, and a pure
                        // RECYCLE writes nothing — so a subscriber the recycle rejected waits for
                        // an announce that never comes. That hole was invisible while this
                        // rejection was silently swallowed (the sender just timed out and the
                        // consumer tore down); once the owner started answering honestly, the
                        // orphaned stream became the visible symptom — a freshly installed root
                        // whose area never renders (StaleStampRootBindingTest, 120 s with the
                        // client sitting idle after the NACK landed).
                        rejectedByRecycle.OnNext(ClassifyShutdownNack(
                            "rejected our SubscribeRequest while shutting down", ex.Message, owner));
                        return;
                    }

                    // DeliveryFailure / NotFound — the owner address does not exist. Terminal: fault
                    // subscribers + tear down the keep-alive so we NEVER heartbeat or resubscribe a
                    // non-existent owner (the storm that wedges the session).
                    // Debug, NOT Warning: this is the recoverable "subscribed to an absent path" case
                    // (the consumer re-asks if the node later appears), and it is exactly the path that
                    // can fire frequently under Blazor re-render fan-out — a Warning here ships to App
                    // Insights on every miss and bleeds ingest budget. The fault below already surfaces
                    // the error to the subscriber (the GUI renders it); this line is only diagnostics.
                    logger.LogDebug(
                        "SubscribeRequest for stream {StreamId} failed — owner {Owner} unreachable: {Message}",
                        reduced.StreamId, owner, ex.Message);
                    RaiseVerdictOnStreamHub(reduced, ex, logger);
                    keepAlive.Dispose();
                });
        // 🚨 Registered on the STREAM, and ONLY on the stream (#3432). The line that used to
        // follow this one — `hub.RegisterForDisposal(observeSubscription)`, "belt-and-suspenders:
        // dispose the subscription when the HUB tears down too (idempotent)" — bought nothing and
        // was a monotone retention root on the subscribing hub, which is the long-lived one:
        //
        //   • It bought nothing because the hub teardown ALREADY reaches this subscription, and
        //     strictly EARLIER — by TWO routes, which is measured rather than argued (see
        //     StreamRegistrantsLeaveTheSubscribingHubTest). First, `reduced.RegisterForDisposal`
        //     hooks the stream's own `streamDisposables` composite onto the stream's `sync/{id}`
        //     sub-hub (SynchronizationStream.RegisterForDisposal), and that sub-hub is a HOSTED hub
        //     of `hub` — so `hub.Dispose()` disposes it in the DisposeHostedHubs phase. Second,
        //     `Workspace.Dispose` disposes every cached remote stream, and says in its own comment
        //     that it exists to release exactly this SubscribeRequest callback. Both run BEFORE
        //     `hub` walks its own registrants in the ShutDown phase, so the second registration was
        //     the third route and the last to fire — it could only ever reach an already-disposed
        //     subscription.
        //   • It cost one permanent entry on `hub` per remote stream EVER opened. A hub's
        //     registrant composite is append-only — `CompositeDisposable.Add` never prunes and
        //     nothing removes an entry — so the subscription, and through its closure the whole
        //     `SynchronizationStream` (its `Store` and that store's last snapshot, its `Reference`,
        //     its captured AccessContext, and its `Hub` until #3321's release runs), stayed
        //     reachable from the subscribing hub for that hub's entire life, long after the stream
        //     itself was disposed. On a portal hub that opens a remote stream per rendered layout
        //     area and per node read, that is one retained stream graph per stream ever opened.
        //
        // The stream's own composite is the correct and sufficient owner: it is disposed
        // synchronously by `SynchronizationStream.Dispose()` (the stream-dispose route) and, on a
        // hub teardown, by both routes above — and it lets go when the stream does.
        reduced.RegisterForDisposal(observeSubscription);

        // 🚨 The stream's hub is resolved ONCE here and reused for both owner-protocol
        // registrations below (#3321 step 3). `reduced` was created a few lines up, but its host
        // can be torn down underneath this setup — and since step 3 a RELEASED stream answers
        // `Hub` with nothing, so `reduced.Hub.Register(…)` would NRE while EVALUATING the
        // argument, i.e. before RegisterForDisposal could apply its own already-dead guard. Not
        // registering is the honest "no": a handler on a hub that is gone can never fire, and
        // RegisterForDisposal would have disposed the registration on the spot anyway. Nothing
        // else in this method is skipped — the keep-alive and resubscribe arms below are
        // independently guarded and must still be wired for a stream that recovers.
        //
        // PRESENCE (HubIfHeld), not liveness (TryGetHub): RegisterForDisposal's own guard is
        // `isDisposed || Hub is null`, and this must match it — refusing to wire the owner
        // protocol on a stream that is merely winding down would drop the UnsubscribeRequest and
        // StreamEndedEvent handling for a stream that is still going to serve.
        var reducedHub = reduced.HubIfHeld();
        if (reducedHub is null)
            logger.LogDebug(
                "Stream {StreamId}: released its hub before the owner-protocol handlers could be "
                + "registered — nothing to wire (#3321)", reduced.StreamId);

        else
            reduced.RegisterForDisposal(
                reducedHub.Register<UnsubscribeRequest>(
                    delivery =>
                    {
                        reduced.DeliverMessage(delivery);
                        return delivery.Forwarded();
                    },
                    d => reduced.StreamId.Equals(d.Message.StreamId)
                )
            );

        // 🚨 THE OWNER ANNOUNCING THAT OUR SERVER-SIDE HALF HAS ENDED (#2191).
        //
        // Emitted by the owner's outbound forwarding subscription when its per-subscriber stream
        // completes — an idle release, an UnsubscribeRequest, the owning hub deactivating. Before
        // this existed the end was SILENT: this mirror kept replaying its last snapshot and every
        // later change to the node vanished at that seam, which is what froze an open live-bound
        // layout area on its pre-write content until a reload or a Recycle.
        //
        // It rides the SAME carrier as the ShuttingDown NACK, deliberately, so it inherits every
        // guard that path already earned: the re-ask is held until the owner's teardown has
        // actually COMPLETED (OwnerTeardownSettled — never racing the dying instance), it goes
        // through Resubscribe's in-flight guard, it arms ExpectResubscribeFull (the fresh snapshot
        // may carry a frame version below our cached one after the owner's clock reset), it runs
        // as the stream's own subscriber, and it is bounded. Semantically identical, too: the owner has told us in one
        // breath both that it is gone and that the address will reactivate.
        //
        // NOT a watchdog — no timer, no poll, no backoff. One re-ask per real end event, and a
        // re-ask can never CAUSE an end, so there is nothing here to amplify.
        if (reducedHub is not null)
            reduced.RegisterForDisposal(
                reducedHub.Register<StreamEndedEvent>(
                    delivery =>
                    {
                        // Debug, not Information: Resubscribe already logs the re-ask at
                        // Information WITH this reason string, so an Information line here would
                        // double the Loki volume of one event.
                        logger.LogDebug(
                            "Stream {StreamId}: owner {Owner} ended the server-side subscription — re-asking once its teardown settles.",
                            reduced.StreamId, owner);
                        // The announcing activation rides on the event (#6602). Before it did, an
                        // owner's ONE teardown was charged twice — once for its announcement (no
                        // identity, so "distinct"), once for the NACK of the re-ask it raced —
                        // and two settling recycles in a roll spent the whole budget. An owner on
                        // an older image still sends none: null is treated as "a distinct
                        // activation", i.e. exactly the pre-#2986 accounting, never guessed.
                        rejectedByRecycle.OnNext(new RecycleRejection(
                            "ended our server-side subscription",
                            string.IsNullOrEmpty(delivery.Message.Activation) ? null : delivery.Message.Activation));
                        return delivery.Processed();
                    },
                    d => reduced.StreamId.Equals(d.Message.StreamId)
                )
            );

        // 🚨 THE RELEASE IS REGISTERED ON THE STREAM'S HUB, NOT ON THE STREAM (#3986) — and the
        // difference is the whole ordering fix.
        //
        // This `UnsubscribeRequest` is what kills the owner-side `sync/{id}` sub-hub, which is the
        // ONLY place a `ClickedEvent` / `BlurEvent` / `CloseDialogEvent` is handled and the only
        // place the `ClickAction` closure lives. A user action still crossing to the owner when it
        // lands is refused: it did not run and never will (#3566 / #3986).
        //
        // Registered on the STREAM, it ran from `SynchronizationStream.Dispose()`, which disposes
        // `streamDisposables` SYNCHRONOUSLY and deliberately BEFORE `Hub.Dispose()` (#1613) — so
        // the release overtook every accepted-but-unacknowledged action with no phase in between
        // that could have waited. Registered on the HUB it runs from `DisposeImpl` in the ShutDown
        // phase, i.e. strictly AFTER **Quiescing**, whose entire job is draining this hub's pending
        // response callbacks. An action submitted through `stream.SubmitUserAction(...)` holds one
        // of those callbacks until the owner acknowledges it, so the release now ORDERS BEHIND the
        // action by construction — through the lifecycle the hub already has, with no timer, no
        // grace, no retry and no second disposal gate. (See `UserActionSubmission`.)
        //
        // The other teardown route — the per-circuit portal hub disposing its hosted `sync/{id}` —
        // already ran this from the hub's ShutDown phase, because `RegisterForDisposal` hooks
        // `streamDisposables` onto the hub. So both routes now release at the SAME point.
        //
        // 🚨 The fallback is not optional: a stream that has already released its hub (#3321
        // step 3) has no ShutDown phase left to run in, and an owner never told to unsubscribe
        // keeps a per-subscriber stream alive until its heartbeat lapses. Registering on the
        // stream there preserves exactly today's behaviour for that case.
        // Resolved now: the release can run while this hub's container is closing.
        var tombstones = hub.ServiceProvider.GetService<IAddressTombstones>();
        var release = new AnonymousDisposable(
            () =>
            {
                // A mirror ended by a terminal DeliveryFailure has no owner to tell, and posting
                // would re-activate the address that just failed. Nor has one whose owner was deleted:
                // the subscription went with the owner, and the router would only search the store for
                // the address and report it as not found, once per deleted node somebody had read.
                if (!reduced.OwnerFailed && tombstones?.IsDeleted(owner.Path) != true)
                    hub.Post(new UnsubscribeRequest(reduced.StreamId), o => o.WithTarget(owner));
            });
        if (reducedHub is not null)
            reducedHub.RegisterForDisposal(release);
        else
            reduced.RegisterForDisposal(release);


        // Keep the remote owner grain alive while this subscription exists.
        // HeartBeatEvent is fire-and-forget — HandleHeartBeat returns Processed() but
        // posts no response, so subscribing to a response would always time out and
        // mis-trigger Resubscribe. Recycle/recreate detection runs through the mesh
        // change feed below AND through the owner itself: a heartbeat naming a stream the
        // owner's activation does not serve is answered with StreamEndedEvent (#6047).
        if (!owner.Equals(hub.Address))
        {
            var resubscribing = 0;
            // Declared HERE rather than beside its own subscription below so Resubscribe can clear
            // it — see the reset in the success arm.
            var recycleReArms = 0;
            // The ride-out state for ONE dying activation (#2986): which activation last refused
            // us, and how many consecutive re-asks we have spent on it. Both are INSTANCE locals
            // captured by this stream's closures — never static, so they cannot bleed between
            // streams or tests. Reset by the success arm exactly like recycleReArms.
            string? lastRejectingActivation = null;
            // Every activation that has refused this stream since the owner last ANSWERED a re-ask
            // (#6602), with the re-asks spent riding THAT activation out. The activation budget
            // counts keys, not changes of "the previous one": a NACK and an announcement from one
            // teardown can arrive interleaved with another carrier's, and an A, B, A sequence is
            // still two activations, not three. The time budget is charged PER KEY, so an
            // A, B, A, B interleaving never pools two teardowns' re-asks onto whichever came last.
            var refusingActivations = ImmutableDictionary<string, int>.Empty;
            // One-shot: the give-up is announced once, not once per later rejection. The change-feed
            // latch can keep calling Resubscribe after the budgets are spent, and a Warning per
            // rejection would turn one diagnosis into log noise.
            var gaveUp = 0;
            var recycleReAskPace = hub.ServiceProvider
                .GetService<Microsoft.Extensions.Options.IOptions<SyncStreamOptions>>()
                ?.Value.RecycleReAskPace ?? TimeSpan.FromMilliseconds(500);

            void Resubscribe(string reason)
            {
                if (Interlocked.Exchange(ref resubscribing, 1) != 0) return;
                // Not acknowledged again until the owner answers this re-ask — see `acknowledged`.
                Interlocked.Exchange(ref acknowledged, 0);

                logger.LogInformation(
                    "Stream {StreamId}: owner {Owner} {Reason} — resubscribing for fresh snapshot.",
                    reduced.StreamId, owner, reason);

                // 🚨 #325 symptom-2: this resubscribe fired because the mirror is DEMONSTRABLY behind
                // (the version gate below only lets it through when receivedVersion < announcedVersion).
                // Arm the mirror to ACCEPT the owner's fresh re-snapshot even if the (idle-recycled)
                // owner's reset Hub.Version stamps it with a frame version BELOW what the mirror cached
                // — otherwise the monotonicity guard drops it and the mirror stays orphaned. Armed
                // BEFORE the SubscribeRequest so the response Full (which can arrive fast) finds it set.
                reduced.ExpectResubscribeFull();

                // 🚨 The re-subscribe runs under the SAME identity as the initial subscribe — the
                // subscriber captured when this stream was opened — never as System for a person's
                // stream. A re-subscribe is a FRESH admission on the owner and its gate admits
                // System: re-asking as System re-opened the stream for nobody in particular, so a
                // reader whose Read was revoked while the stream was open was served again on the
                // owner's next recycle or announced write (RecoveryResubscribesAsTheSubscriberTest).
                // Applied EXPLICITLY (RunAs), never read from the ambient context: the triggering
                // event lands on the workspace's emission scheduler, whose AsyncLocal is often a
                // `sync/<streamId>` hub address the owner would refuse ("user 'sync/…' lacks
                // Read") — the reason this used to fall back to System. An infrastructure mirror
                // (no resolved user) re-subscribes as System, exactly as it subscribed.
                IObservable<IMessageDelivery> ReAsk() =>
                    // Use register-before-post overload to avoid the race where the owner
                    // responds before the subject is registered in responseSubjects.
                    hub.Observe(
                        MintSubscribeRequest(reduced.StreamId, reference, identityForSubscribe),
                        o => impersonateAsHub
                            ? o.WithTarget(owner).ImpersonateAsHub(hub.Address)
                            : o.WithTarget(owner));
                {
                    (isRealUser ? accessService.RunAs(ambient, ReAsk) : accessService.RunAsSystem(ReAsk))
                        .Subscribe(
                            _ =>
                            {
                                // Owner's first DataChangedEvent is already routed to the
                                // inner hub by RouteStreamMessage; just clear the flag.
                                Interlocked.Exchange(ref acknowledged, 1);
                                Interlocked.Exchange(ref resubscribing, 0);
                                // 🚨 …and give the re-arm budget back. MaxRecycleReArms exists to
                                // stop a DEGENERATE loop — an owner stuck recycling, where each
                                // re-ask is answered by another rejection/end and nothing is ever
                                // established. A re-ask the owner ANSWERED is proof this is not
                                // that loop, so charging it against a once-per-process budget is
                                // wrong: without this reset a long-lived page that is legitimately
                                // orphaned a fourth time (four idle deactivations over a working
                                // day) would silently stop recovering and go stale for good — the
                                // very symptom of #2191, merely deferred. The budget still bites
                                // exactly where it should: consecutive unanswered attempts.
                                Interlocked.Exchange(ref recycleReArms, 0);
                                // …and the SAME reasoning for the ride-out counter: an answer ends
                                // the teardown we were riding out, so the next one starts fresh.
                                Volatile.Write(ref lastRejectingActivation, null);
                                Volatile.Write(ref refusingActivations,
                                    ImmutableDictionary<string, int>.Empty);
                                // …and re-arm the announcement with the latch. A stream that
                                // recovered and later gives up again has given up TWICE, and the
                                // second time is as much a diagnosis as the first.
                                Interlocked.Exchange(ref gaveUp, 0);
                            },
                            ex =>
                            {
                                var isTransient =
                                    ex is DeliveryFailureException { Failure.ErrorType: ErrorType.ShuttingDown };
                                var rejection = isTransient
                                    ? ClassifyShutdownNack(
                                        "re-ask was itself rejected while the owner was still shutting down",
                                        ex.Message, owner)
                                    : null;
                                var tag = rejection?.Activation;
                                // 🚨 Warning ONCE per activation, Debug for the paced repeats at the
                                // same corpse. The ride-out is bounded but can legitimately re-ask
                                // MaxSameActivationReAsks times while ONE teardown drains, and a
                                // Warning per attempt would ship 16 lines per stream to Loki for a
                                // condition the first line already reported. The give-up below is a
                                // Warning of its own, so nothing that ends badly ends quietly.
                                // The same holds for a ROUTE that keeps refusing (#6729): one
                                // Warning for the first routing-layer refusal, Debug for the paced
                                // repeats while the route stays unavailable.
                                var repeat = isTransient
                                             && (tag is not null
                                                 ? tag == Volatile.Read(ref lastRejectingActivation)
                                                 : rejection!.RouteRefusal is not null
                                                   && Volatile.Read(ref refusingActivations)
                                                       .ContainsKey(RouteRefusalKey));
                                if (repeat)
                                    logger.LogDebug(ex,
                                        "Stream {StreamId}: resubscribe failed again at the same owner "
                                        + "activation (#{Activation}) — still riding the teardown out.",
                                        reduced.StreamId, tag ?? RouteRefusalKey);
                                else
                                    logger.LogWarning(ex,
                                        "Stream {StreamId}: resubscribe failed.",
                                        reduced.StreamId);
                                Interlocked.Exchange(ref resubscribing, 0);
                                // A re-ask that itself raced the SAME recycle window gets the same
                                // transient ShuttingDown verdict — push it back through the re-arm
                                // carrier so the next bounded attempt fires (measured in
                                // StaleStampRootBindingTest, where the first re-ask can land while
                                // the teardown is still draining). The rejecting ACTIVATION rides
                                // along so the carrier below can tell a still-draining teardown
                                // from a fresh one.
                                if (isTransient)
                                {
                                    rejectedByRecycle.OnNext(rejection!);
                                    return;
                                }
                                // 🚨 Everything else is a VERDICT about the owner, exactly as it is on the
                                // initial SubscribeRequest above: NotFound says the address does not
                                // exist (the node was deleted — the delete's own change-feed event is
                                // what latched this re-ask), Failed says the owner broke. Until #3498
                                // this arm logged the verdict and dropped it: no OnError, no teardown,
                                // so the stream parked with no value and no error while its heartbeat
                                // kept posting to the deleted owner every interval, and a reader of the
                                // deleted node waited out its whole budget ("never reported the node gone
                                // within 20s" — CD 7946, MeshPluginTest.FullCrudWorkflow) although the
                                // authoritative NotFound had been in the log 0.1 s after the delete.
                                // Only ShuttingDown is a promise to ride out (RidingOutAShuttingDownAddress);
                                // a verdict faults the subscribers and stops the keep-alive, so the reader
                                // learns "gone" now and re-asks fresh if the node ever comes back.
                                // Raised on the stream's own hub, never on the subscribing hub's
                                // turn — see RaiseVerdictOnStreamHub (#7492).
                                RaiseVerdictOnStreamHub(reduced, ex, logger);
                                keepAlive.Dispose();
                            });
                }
            }

            // 🚨 THE UN-ANNOUNCED RECYCLE. The change-feed latch below is the recycled-owner
            // detector, but it can only fire on a mesh change event for the owner's path — and a
            // recycle IS NOT A WRITE. Recycle the owner while a SubscribeRequest is in flight and
            // that subscriber is orphaned until something unrelated happens to write the node:
            // no announce, no event, no recovery. The heartbeat cannot rescue it either — it is
            // fire-and-forget and deliberately does not resubscribe.
            //
            // So the rejection itself is the event. The owner told us, in the same breath, both
            // that it is going and that it is coming back ("the address may reactivate; retry to
            // get the authoritative answer").
            //
            // 🚨 …but NOT YET, and that "yet" is the whole of issue #1360. This re-ask used to
            // fire SYNCHRONOUSLY out of the NACK callback, justified by "by the time that verdict
            // is produced the hub is already at RunLevel Dead — so the re-ask lands on a FRESH
            // activation". It is not: MessageService NACKs from `RunLevel >= DisposeHostedHubs`,
            // a phase in which the dying hub is STILL registered in its parent's
            // HostedHubsCollection (it removes itself in the later ShutDown phase, from
            // DisposeImpl's `disposables`). So routing resolved every re-ask to the SAME dying
            // instance, which NACKed it identically and immediately: the whole bounded budget
            // burned inside one teardown window — measured at FOUR rejections in 11 ms on
            // MeshWeaver.Plugins run 31645120599 — and the stream was orphaned for good.
            //
            // A WARM handle hides that (its replayed snapshot satisfies readers, and the owner's
            // next write re-converges it through the change-feed latch, ~2.0 s). A COLD handle has
            // nothing to replay, so the orphaning is terminal: MeshNodeStreamHandle.UpdateRemote's
            // initial-state wait runs out its full 30 s and aborts with "no initial state arrived
            // for '…' within 30s" — the abort that failed #1360's install with 0 nodes written.
            // Pinned by ColdHandleRecycleStarvationTest.
            //
            // The cure is to spend each attempt on a state that can actually answer: gate it on
            // the rejecting instance's own DisposalCompleted. This is NOT a retry, a backoff or a
            // watchdog — nothing polls, no timer runs, no bound moved, and the budget is the same
            // MaxRecycleReArms. It is the same event-driven re-ask, fired once the event it was
            // always waiting for has actually happened. PackageInstaller.RootTeardownSettled
            // already holds itself to exactly this contract one layer up; the sync stream
            // underneath it did not.
            //
            // It reuses Resubscribe, so it inherits the in-flight guard, ExpectResubscribeFull
            // (the mirror must accept a re-snapshot stamped below its cached frame version) and
            // the subscriber's identity. The re-ask asks for the CURRENT snapshot — it never
            // re-asserts a cached frame, which is the #945 shape and the opposite of what this
            // does. Bounded so that an owner stuck in a recycle LOOP degrades to the pre-existing
            // "orphaned" behaviour instead of trading a stalled stream for a storm.
            // Concat, not SelectMany: attempt N+1's wait starts only after attempt N's has ended,
            // so two rejections arriving together can never sit on two teardowns at once and race
            // into Resubscribe's in-flight guard. One at a time, without a lock.
            //
            // 🚨 …AND THE JOIN CAN BE A NO-OP, WHICH IS #2986. DisposalCompleted is signalled AFTER
            // `RunLevel = Dead`, so an activation that has already reached Dead answers the join
            // instantly — and it can still be the instance routing resolves for the address. The
            // re-ask then lands right back on the corpse, which NACKs it identically, and the loop
            // runs at memory speed: CI run 33523142249 recorded three refusals from activation
            // #017DA86C, RunLevel=Dead, inside ONE millisecond, after which the budget was spent,
            // the latch was disarmed for the life of the stream, and the reader waited out its full
            // 60 s for a bare TimeoutException that named none of this. Three chances that all fall
            // inside one millisecond are one chance.
            //
            // So the accounting is split along the two axes the failure confused:
            //
            //   • ACTIVATION axis (MaxRecycleReArms, unchanged at 3) — a rejection from a NEW
            //     activation is a new recycle, and a succession of those is the degenerate loop
            //     this bound has always existed to stop.
            //   • TIME axis (MaxSameActivationReAsks, paced by RecycleReAskPace) — a rejection from
            //     the activation that ALREADY refused us is not a new recycle at all; it is the
            //     same teardown, still draining, which the join failed to wait through. Charging it
            //     against the activation budget is the bug. It is charged here instead, and the
            //     next attempt RESTS first, so each of the bounded chances is a genuinely separate
            //     opportunity rather than a microsecond-later retry at the same corpse.
            //
            // The pacing is not a watchdog and not a poll: no timer exists unless a real rejection
            // arrived, exactly one re-ask is ever outstanding (Resubscribe's in-flight guard plus
            // the Concat below), the whole ride-out is bounded, and it stops the instant the owner
            // answers or its activation changes. It is the same treatment
            // MeshNodeStreamExtensions.GetMeshNodeOutcome already gives a recycling address
            // (#1701) at the same 500 ms, so both riders on the ShuttingDown contract behave alike.
            var recycleReArm = rejectedByRecycle
                .Select(ChargeReArmBudget)
                .Where(decision => decision is not null)
                .Select(decision => OwnerReadyForReAsk(decision!).Select(_ => decision!.Rejection.Reason))
                .Concat()
                .Subscribe(
                    reason => Resubscribe(reason),
                    ex => logger.LogDebug(ex,
                        "Stream {StreamId}: recycle re-arm stream faulted", reduced.StreamId));
            reduced.RegisterForDisposal(recycleReArm);

            // Charges ONE of the two budgets and hands the decision downstream, or null when this
            // rejection no longer buys a re-ask. The verdict is CARRIED rather than re-derived
            // later: `refusingActivations` and `lastRejectingActivation` keep moving as further
            // rejections arrive, and an attempt waiting its turn in the Concat below must act on
            // the state that charged IT, not on whatever the newest rejection left behind.
            //
            // The give-up says so ONCE, loudly. Silence is half of why #2986 read as "slow" rather
            // than "refused": nothing in the failure said the read had been refused N times and
            // stopped trying, so the caller saw only 60 s of nothing.
            ReArmDecision? ChargeReArmBudget(RecycleRejection rejection)
            {
                // 🚨 A ROUTING-LAYER refusal is not an owner activation (#6729). Charged on the TIME
                // axis under its own key and paced like a teardown ride-out: the route is ONE
                // condition (this host stopping, a directory in flux), and counting each refusal as
                // a "distinct owner activation" spent the whole activation budget inside a
                // millisecond and blamed an owner recycle loop that never happened.
                if (rejection.RouteRefusal is { } routeRefusal)
                {
                    var routeRefusals = ImmutableInterlocked.AddOrUpdate(
                        ref refusingActivations, RouteRefusalKey, 1, (_, spent) => spent + 1);
                    if (routeRefusals <= MaxSameActivationReAsks)
                        return new ReArmDecision(rejection, RidingOutSameActivation: true);
                    GiveUp(
                        "Stream {0}: giving up on owner {1} — the ROUTE to it refused {2} re-subscribes as "
                        + "ShuttingDown (budget {3}) and NO owner activation answered: the refusal came from "
                        + "the routing layer, not the owner, so no owner recycle loop is implied. The stream "
                        + "now ENDS with this error so its readers can re-read. Last refusal: {4}",
                        routeRefusals, MaxSameActivationReAsks, routeRefusal);
                    return null;
                }

                var activation = rejection.Activation;
                // A rejection with NO activation identity (an owner on an older image, or a NACK
                // site that embeds none) is never assumed to be the same corpse: it charges the
                // activation budget, exactly as every rejection did before #2986. A tagged one is
                // the same corpse when THIS stream has already been refused by it since the last
                // answer (#6602) — not only when it was the immediately previous refuser, because
                // one teardown's NACK and its announcement can interleave with another carrier's.
                var sameActivation = activation is not null
                                     && Volatile.Read(ref refusingActivations).ContainsKey(activation);
                Volatile.Write(ref lastRejectingActivation, activation);

                // 🚨 The give-up lines report the OBSERVED counts, never the budget constants.
                // A triage line whose number is a compile-time constant tells the reader nothing
                // they could not have read in the source, and it goes silently wrong the moment
                // the counting changes: "gave up after 3" while 4 rejections were seen is the
                // shape that costs an hour. The budget is named too, as the CONTEXT for the
                // observation — both, and labelled.
                if (!sameActivation)
                {
                    if (activation is not null)
                        ImmutableInterlocked.TryAdd(ref refusingActivations, activation, 0);
                    var distinctActivations = Interlocked.Increment(ref recycleReArms);
                    if (distinctActivations <= MaxRecycleReArms)
                        return new ReArmDecision(rejection, RidingOutSameActivation: false);
                    GiveUp(
                        "Stream {0}: giving up on owner {1} — {2} DISTINCT owner activations have refused "
                        + "this stream (budget {3}). The address is recycling in a LOOP, not settling: each "
                        + "successor dies before it can answer. The stream now ENDS with this error so its "
                        + "readers can re-read; the fix is at whatever is requesting the recycles, not here.",
                        distinctActivations, MaxRecycleReArms, activation);
                    return null;
                }

                // Charged to THIS activation's own count (#6602 review): the line below names one
                // activation, so the number it reports must be that activation's alone.
                var attemptsAtThisActivation = ImmutableInterlocked.AddOrUpdate(
                    ref refusingActivations, activation!, 1, (_, spent) => spent + 1);
                if (attemptsAtThisActivation <= MaxSameActivationReAsks)
                    return new ReArmDecision(rejection, RidingOutSameActivation: true);
                GiveUp(
                    "Stream {0}: giving up on owner {1} — the SAME activation #{4} has refused {2} "
                    + "re-subscribes as ShuttingDown (budget {3}) without ever releasing the address. That "
                    + "is ONE WEDGED TEARDOWN at the owner, not a recycle loop and not a slow reader. The "
                    + "stream now ENDS with this error so its readers can re-read. Look at that hub's disposal.",
                    attemptsAtThisActivation, MaxSameActivationReAsks, activation);
                return null;
            }

            // 🚨 THE GIVE-UP IS A TERMINAL (#6602, #5011). It used to disarm the re-ask and leave the
            // stream alive on its last value — "the pre-existing orphaned-stream behaviour" — so a
            // reader held a frozen snapshot that rendered exactly like a live one and its own recovery
            // never ran: no error, no completion, nothing to react to. Measured on memex-cloud during
            // rolls, on Hosting/PlatformBuilds, Hosting/Modules and Ops/Status/*. Now it ends the
            // stream the same way an owner VERDICT does above (OnError + stop the keep-alive): the
            // reader decides when to read again, on its own signal, and the cache evicts the faulted
            // entry so that read opens a fresh subscription. Still not a retry here — the stream stops
            // asking; it just says so to the people holding it. Logged and raised ONCE.
            void GiveUp(string template, int observed, int budget, string? activation)
            {
                if (Interlocked.Exchange(ref gaveUp, 1) != 0)
                    return;
                var text = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    template, reduced.StreamId, owner, observed, budget, activation ?? "(unknown)");
                logger.LogWarning("{GiveUp}", text);
                reduced.OnError(new SyncStreamOwnerRefusedException(reduced.StreamId, owner.ToString(), text));
                keepAlive.Dispose();
            }

            // The wait a rejection buys. Deferred, so the probe is taken when this attempt is
            // actually about to run — NOT when the rejection arrived. Select projects EAGERLY and
            // Concat only defers SUBSCRIPTION, so without this Defer every rejection in a burst
            // snapshots the owner's state at arrival time and the Concat replays those stale
            // snapshots one by one.
            IObservable<Unit> OwnerReadyForReAsk(ReArmDecision decision) =>
                Observable.Defer(() => decision.RidingOutSameActivation
                    // Riding out the SAME teardown: rest first. OwnerTeardownSettled was already
                    // satisfied by this activation once (that is how we got here), so asking it
                    // again would answer immediately and we would be back at the corpse within
                    // microseconds — the #2986 burst.
                    ? Observable.Timer(recycleReAskPace).Select(_ => Unit.Default)
                    : OwnerTeardownSettled());

            // Completes once the teardown that just rejected us has finished, so the re-ask lands
            // on a fresh activation instead of racing the same dying instance. Event-driven: it
            // observes that hub instance's DisposalCompleted, a ReplaySubject(1), so a disposal
            // that finishes between the probe and the subscribe still answers immediately. When
            // there is nothing to wait for — no local instance (the owner lives on another silo,
            // or its teardown already completed and it left the collection), or one that is not
            // disposing — the re-ask proceeds at once, exactly as before.
            //
            // No .Timeout here, deliberately: this join must not out-run the answer it joins
            // (#1317). The owner signals DisposalCompleted as the last act of its teardown once
            // its accepted work has drained, so the leg answers from a terminal state; the
            // caller's own budget (UpdateRemote's initial-state wait) is the deadline that belongs
            // to the caller.
            IObservable<Unit> OwnerTeardownSettled()
            {
                var live = LocalInstanceOf(owner);
                if (live is null || !live.IsDisposing)
                    return Observable.Return(Unit.Default);
                logger.LogDebug(
                    "Stream {StreamId}: owner {Owner} is mid-teardown (RunLevel={RunLevel}) — "
                    + "holding the re-ask until its disposal completes",
                    reduced.StreamId, owner, live.RunLevel);
                return live.DisposalCompleted
                    .Take(1)
                    .Catch<Unit, Exception>(_ => Observable.Return(Unit.Default))
                    .DefaultIfEmpty(Unit.Default);
            }

            // The local hub instance serving `address`, or null when none does — the ONE lookup the
            // write rider uses too (LocalTeardownJoin, #7326). It walks UP from the subscriber,
            // because a per-node hub is hosted by the MESH hub while `hub` here is a sibling under
            // it, and a failed probe answers null ("re-ask now"), exactly as before this gate.
            IMessageHub? LocalInstanceOf(Address address)
                => LocalTeardownJoin.LocalInstanceOf(hub, address, logger);

            // 🚨 THE LOST INITIAL — and why the first heartbeat comes EARLY.
            //
            // Measured on memex 2026-07-27 from the compile activity log's microsecond timestamps:
            // source discovery took 45.20s on a healthy mesh and 90.19s (two misses) during the
            // outage, against 2.6s of actual Roslyn work. 45.20s is one HeartbeatInterval to within
            // 200ms. Types then crossed the 60s settle window and every plugin root served the
            // "did not settle" fallback; the same silence keeps an instance's NodeType stream from
            // ever seeing a fresh build, which is why the overlay self-heal had nothing to fire on
            // and only a process restart cleared it. One bug, three symptoms.
            //
            // The tell is WHERE the data finally arrives: exactly on a heartbeat. The owner is not
            // slow — it is holding the delivery until something pokes it, and the heartbeat is the
            // poke. Every other recovery path here is event-driven (change feed → latch), and a
            // stream whose owner ACKED the SubscribeRequest and then went quiet produces no event
            // at all, so nothing runs until the first HeartBeatEvent 45s later.
            //
            // So POKE SOONER. Not a re-subscribe — that creates a sync/{ClientId} hub on the
            // owner's single-threaded action block per attempt, which is the storm
            // ChangeFeedResubscribeCoalesceTest exists to prevent (and an earlier version of this
            // fix did exactly that, firing on healthy streams under CI load). Just start the
            // EXISTING heartbeat early: same fire-and-forget [SystemMessage] this stream already
            // sends every 45s forever, merely with its first tick at FirstHeartbeat instead of a
            // full interval. One extra cheap message per stream, no new subscription, no new
            // protocol, and it targets the mechanism that demonstrably delivers the data.
            var syncOptions = hub.ServiceProvider
                .GetService<Microsoft.Extensions.Options.IOptions<SyncStreamOptions>>()?.Value;
            var heartbeatInterval = syncOptions?.HeartbeatInterval ?? TimeSpan.FromSeconds(45);
            var firstHeartbeat = syncOptions?.FirstHeartbeat ?? FirstHeartbeat;
            // 🚨 The heartbeat must NOT strongly pin `hub`. Observable.Interval's timer lives
            // on the process-global Rx TimerQueue (a GC root); capturing `hub` in the tick
            // closure keeps an ABANDONED hub alive forever — e.g. a RunLevel=1 partial
            // activation that never reaches teardown, so `keepAlive` is never disposed. That is
            // the recurring MeshHub_IsCollected leak whose GC chain reads
            // ROOT→TimerQueue→ConcurrencyAbstractionLayerImpl+PeriodicTimer→hub. Hold the hub
            // WEAKLY (same pattern as MessageHub.InstallStaleCallbackScanner): a live, in-use
            // hub stays reachable via the mesh/cache so the heartbeat keeps firing normally;
            // once the hub is unreferenced the next tick self-disposes the timer and releases it.
            var weakHub = new WeakReference<IMessageHub>(hub);
            var sub = new System.Reactive.Disposables.SingleAssignmentDisposable();
            // NEVER later than the configured cadence: a caller that asks for a 200ms heartbeat
            // (HeartbeatFireAndForgetTest) must still get its first tick at 200ms. The early tick is
            // a floor-lowering for LONG intervals, not a delay imposed on short ones — taking the
            // sooner of the two keeps every existing cadence exactly as it was.
            // 🚨 SPREAD, never delay (#5532): a wave of mirrors opened in one second would otherwise
            // beat in lock-step forever, 2N messages (the beat and the owner's StreamEnded answer)
            // through the mesh hub's queue in one turn window. Each stream is pulled EARLIER by a
            // stable per-stream fraction, so the cadence is never longer than configured; the
            // floor-lowering above lives inside HeartbeatSchedule.For. Pinned end to end by
            // HeartbeatWaveSpreadTest.AMirrorBeatsOnItsOwnSpreadSchedule.
            var (firstTick, period) = HeartbeatSchedule.For(reduced.StreamId, heartbeatInterval, firstHeartbeat);
            sub.Disposable = Observable.Timer(firstTick, period)
                .Subscribe(_ =>
                {
                    if (!weakHub.TryGetTarget(out var h)
                        || h.RunLevel > MessageHubRunLevel.Started)
                    {
                        // Hub collected, or past Started (Quiescing/Disposed/abandoned) — stop
                        // ticking so the TimerQueue no longer roots anything through this closure.
                        sub.Dispose();
                        return;
                    }
                    // HeartBeatEvent is [SystemMessage] — PostPipeline accepts null AccessContext
                    // without warning. No identity stamp needed; receiver doesn't gate on principal.
                    //
                    // 🚨 FIRE-AND-FORGET — do NOT observe the delivery. A HEALTHY owner never acks a
                    // HeartBeatEvent, so OBSERVING it registered a hub callback that never resolved: the
                    // observe's Rx .Timeout completed the OBSERVABLE but left the underlying callback
                    // pending on THIS (cache) hub. Across many live sync streams those leaked
                    // HeartBeatEvent callbacks piled up (hundreds pending >30 s — the [STALE-CALLBACK]
                    // scan) until the hub's action block/liveness probe stalled: the doc-crawl / prod
                    // cache-hub wedge. The heartbeat has no ack to consume and needs none — its only job
                    // is to keep the owner grain alive, which the Post itself does. An undeliverable
                    // heartbeat is [CanBeIgnored], so routing DROPS it without a NACK (RoutingServiceBase
                    // AND RoutingGrain.PostFailureToSender both skip [CanBeIgnored]) — no NotFound storm,
                    // nothing to observe. A recycled/restarted owner is re-detected by the change-feed
                    // resubscribe below, and by the owner's own answer to a heartbeat naming a stream it
                    // does not serve (see the note after this one, #6047). A permanently-gone owner whose
                    // change feed fired no pulse (a one-shot import-activity lock, a dropped partition store)
                    // has nobody left to answer, so on Orleans the ROUTER answers the named heartbeat with
                    // StreamEndedEvent when it finds no node there (GoneOwnerHeartbeat, Plugins#7486): the
                    // re-ask is refused NotFound, and that verdict stops this timer.
                    //
                    // 🚨 …but the heartbeat is no longer only a keep-alive (#6047). While the owner
                    // has acknowledged this stream it NAMES it, and an owner activation that does not
                    // serve it (a hand-off or recycle whose goodbye never reached us) answers with
                    // StreamEndedEvent — the announced-end re-ask below. That makes the OWNER the
                    // detector of an orphaned subscription instead of this process's change feed,
                    // whose notification can be late or lost (a LISTEN connection that died). Still
                    // fire-and-forget: nothing here waits, and a healthy owner still answers nothing.
                    h.Post(
                        new HeartBeatEvent
                        {
                            StreamId = Volatile.Read(ref acknowledged) == 1 ? reduced.StreamId : null,
                        },
                        o => o.WithTarget(owner));
                });
            // On keepAlive (not directly on reduced): a terminal NotFound from the initial
            // SubscribeRequest disposes keepAlive → stops this heartbeat. Normal teardown
            // still reaches it because keepAlive is itself registered on reduced's disposal.
            keepAlive.Add(sub);

            // Resubscribe when the mesh change feed reports a Created/Deleted event
            // on the owner's path. This was the sole recycled-grain detector until the heartbeat
            // learned to name its stream (#6047); it remains the detector for a stream the owner has
            // not yet acknowledged and for a write's VERSION the mirror missed. Compare against Address.Path (segments
            // only) — ToString() carries the host chain ("host~path") for hosted addresses
            // which never matches MeshChangeEvent.Path (the bare node.Path).
            //
            // 🚨 COALESCE the change-feed-triggered resubscribe. The mesh change feed fires
            // one event per owner write; high-frequency owner writes (e.g. a per-HTTP-request
            // `_UserActivity` update) produce a BURST of events. A SINGLE resubscribe already
            // fetches the LATEST owner snapshot regardless of how many writes fired, so a
            // per-event resubscribe is redundant AND harmful: each resubscribe posts a fresh
            // SubscribeRequest whose handling on the owner SYNCHRONOUSLY creates a
            // `sync/{id}` hub on the owner's single-threaded action block (SynchronizationStream
            // ctor → Host.GetHostedHub). A burst of those serial creations starves the owner's
            // action block so it cannot ack OTHER subscribers' SubscribeRequests within the
            // callback timeout — the cache-hub wedge. The in-flight guard inside Resubscribe
            // only collapses events that arrive WHILE a resubscribe is mid-flight; the moment
            // the owner acks one, the guard clears and the next settled event fires another
            // resubscribe — so a stream of owner writes produces one resubscribe PER write.
            // Push each change-feed pulse through a Subject and Throttle it: a burst within the
            // window collapses to a SINGLE resubscribe (Throttle emits the last item only after
            // a quiet period). Recreate detection is preserved — a genuine owner restart still
            // triggers a resubscribe, just debounced by the window. Reactive only: no timer
            // watchdog, no async/await.
            var streamOptions = hub.ServiceProvider
                .GetService<Microsoft.Extensions.Options.IOptions<SyncStreamOptions>>()?.Value;
            var resubscribeWindow = streamOptions?.ChangeFeedResubscribeWindow ?? TimeSpan.FromSeconds(1);
            var stalenessGrace = streamOptions?.ChangeFeedStalenessGrace ?? TimeSpan.FromSeconds(1);
            var changeFeedPulses = new System.Reactive.Subjects.Subject<System.Reactive.Unit>();

            // 🚨 VERSION-GATED resubscribe for MeshNode streams. The change feed fires one event
            // per owner write; a HEALTHY subscriber receives that same write through its own
            // subscription, so resubscribing on it is pure churn — at scale it is the storm that
            // starved prod's hubs (one hot ApiToken node written per request reached version
            // 8939 in a day with 85 subscriber streams, each resubscribing on every write).
            // But the event is also the SOLE recycled-grain detector: a subscriber orphaned by a
            // disposed owner grain receives NOTHING, and the post-recycle write's feed event is
            // its only signal (pinned by ResubscribeOnOwnerDisposeTest — grain disposal emits no
            // node-lifecycle event, so an event-KIND filter breaks recovery).
            // The precise discriminator is the VERSION the event announces: track the highest
            // node version received through the stream; on the coalesced pulse wait a short
            // grace, then resubscribe ONLY when the stream is still BEHIND the announced version.
            // Healthy subscribers catch up through their own emissions and skip; orphaned ones
            // stay behind and refresh. Streams whose payload carries no version (non-MeshNode
            // reductions announce version 0) keep today's always-resubscribe behavior.
            var announcedVersion = 0L;
            var receivedVersion = 0L;
            // TReduced may carry a monotonic node Version (MeshNode does); resolved by NAME
            // because Data sits below Mesh.Contract in the project graph and cannot reference
            // MeshNode (same reason the change feed itself is reflection-resolved above).
            // Absent → receivedVersion stays 0 → the gate stays open → today's behavior.
            var reducedVersionProperty = typeof(TReduced).GetProperty("Version", typeof(long));
            keepAlive.Add(reduced.Subscribe(
                ci =>
                {
                    object? value = ci is null ? null : ci.Value;
                    if (value is not null && reducedVersionProperty?.GetValue(value) is long v)
                        InterlockedMax(ref receivedVersion, v);
                },
                // Passive tracker: the stream's fault (e.g. owner NotFound) is surfaced by the
                // stream's real subscribers; an observer without onError would RETHROW on the
                // emission thread and derail that propagation.
                _ => { }));

            keepAlive.Add(
                changeFeedPulses
                    // Throttle (debounce) collapses a burst to one trailing emission…
                    .Throttle(resubscribeWindow)
                    // …then give the stream's own emission the grace window to catch up…
                    .SelectMany(_ => Observable.Timer(stalenessGrace))
                    // …and only refresh when the stream is still behind what the feed announced.
                    .Where(_ => System.Threading.Interlocked.Read(ref receivedVersion)
                        < System.Threading.Interlocked.Read(ref announcedVersion))
                    .Subscribe(
                        _ => Resubscribe(
                            $"change feed announced v{Interlocked.Read(ref announcedVersion)} but stream is at v{Interlocked.Read(ref receivedVersion)} (stale/recycled owner)"),
                        ex => logger.LogWarning(ex,
                            "Stream {StreamId}: change-feed coalescing stream errored.",
                            reduced.StreamId)));
            keepAlive.Add(changeFeedPulses);

            var ownerPath = owner.Path;
            var changeFeedSub = TrySubscribeOwnerPathChangeFeed(
                hub.ServiceProvider, logger, ownerPath,
                version =>
                {
                    // A version-less event (0) must still trigger the resubscribe path for
                    // version-less streams: announce MAX(version, received+1) so the Where
                    // gate stays open unless the stream demonstrably caught up.
                    InterlockedMax(ref announcedVersion,
                        version > 0 ? version : Interlocked.Read(ref receivedVersion) + 1);
                    changeFeedPulses.OnNext(System.Reactive.Unit.Default);
                });
            if (changeFeedSub != null)
                keepAlive.Add(changeFeedSub); // torn down with the heartbeat on terminal NotFound
        }

        return reduced;
    }

    /// <summary>
    /// The frame a resubscribing subscriber is served: the stream's CURRENT state re-asserted as a
    /// <see cref="ChangeType.Full"/>, stamped with the version that state already carries.
    /// <para>🚨 MUST be invoked from INSIDE the stream's update turn (i.e. from the
    /// <c>Update</c> lambda) — that is what makes <c>stream.Current</c> the freshest committed
    /// state rather than a snapshot bound before the turn was scheduled. Re-asserting a
    /// pre-turn capture rolls the stream BACKWARD over frames that committed in between, and
    /// those entries are never re-sent (issue #945). And the version MUST come off the state
    /// itself — the owner's content clock — never <c>stream.Hub.Version</c>, which is this
    /// per-subscriber sync hub's unrelated message counter; mixing clocks on one stream either
    /// sneaks a stale Full past the receive-side monotonicity guard or freezes the mirror by
    /// making every later content patch look stale. Same rule as
    /// <c>StandardReducers.PatchJsonElement</c>.</para>
    /// <returns><c>null</c> when there is nothing to assert yet (the initial subscribe is still
    /// hydrating) — a no-op update.</returns>
    /// </summary>
    internal static ChangeItem<TReduced>? BuildReassertFrame<TReduced>(
        ISynchronizationStream<TReduced> stream)
        => stream.Current is { Value: not null } live
            ? new ChangeItem<TReduced>(live.Value, stream.StreamId, live.Version)
            : null;

    /// <summary>
    /// Whether <paramref name="error"/> is a stream/hub TEARDOWN rather than a genuine failure to
    /// produce a snapshot — the classification a refused re-subscribe carries (#3058).
    /// <para><c>SynchronizationStream.SignalDisposedToProducer</c> raises an
    /// <see cref="ObjectDisposedException"/> when the stream's hub is gone, and
    /// <c>HubDisposingException</c> derives from it, so one walk covers both. A teardown is
    /// TRANSIENT — the owner's server-side stream is going away, the mirror must be kept alive and
    /// re-ask on its next proven gap (the #2745 policy), never faulted and never counted toward the
    /// give-up. Everything else is terminal: this owner cannot answer, so the subscriber is better
    /// off failing and re-establishing than waiting.</para>
    /// </summary>
    /// <param name="error">The failure reported by the re-assert.</param>
    /// <returns><c>true</c> when the stream or its hub is tearing down.</returns>
    private static bool IsTearingDown(Exception? error)
    {
        for (var e = error; e is not null; e = e.InnerException)
            if (e is ObjectDisposedException)
                return true;
        return false;
    }

    internal static ISynchronizationStream CreateSynchronizationStream<TReduced, TReference>(
        this IWorkspace workspace,
        IMessageDelivery<SubscribeRequest> delivery
)
    where TReference : WorkspaceReference
    {
        var hub = workspace.Hub;
        var logger = GetLogger(hub.ServiceProvider);
        var request = delivery.Message with { Subscriber = delivery.Sender };

        // 🚨🚨 THE ACKNOWLEDGEMENT MUST NOT OVERTAKE THE ANSWER — Systemorph/MeshWeaver#3058.
        //
        // SubscribeAck closes the subscriber's hub.Observe(subscribeRequest) pending callback (a
        // DataChangedEvent cannot: RouteStreamMessage intercepts it before HandleCallbacks). It
        // used to be posted from HandleSubscribeRequest the instant SubscribeToClient returned —
        // i.e. BEFORE the snapshot answering this subscribe had been produced, because the
        // re-assert below only QUEUES an UpdateStreamRequest on the stream's own action block.
        //
        // For an initial subscribe that ordering costs nothing. For a RE-subscribe it inverts the
        // meaning of the word: SynchronizationStream.RequestFreshSnapshot reads an ack as "the
        // owner has processed my re-subscribe and done whatever it is going to do", counts the ask
        // as answered-or-not on that basis, and faults the mirror past MaxUnansweredResyncs
        // acknowledged-and-unanswered asks. When the ack precedes the answer, "acknowledged and
        // unanswered" is true of every ask the moment it is made, so the
        // count measures the owner's QUEUE DEPTH rather than non-convergence: during a bulk install
        // the re-assert waits behind the burst's own frames, every one of those frames re-proves
        // the mirror has no base, each re-ask is acked in ~1 ms, and three of them land inside 9 ms
        // — measured, run 33593426491 — while the first Full is still queued and perfectly healthy.
        // That faulted a mirror mid-install and reddened the samples content gate on roughly a
        // third of all runs, on unmodified main.
        //
        // So the ack now follows the frame it acknowledges: on the re-assert path it is posted from
        // the update turn's <c>applied</c> callback, which runs in the SAME turn immediately after
        // SetCurrent — by which point the outbound forwarding subscription has already handed the
        // Full to <c>hub.Post</c>, so the two arrive at the subscriber in that order. Nothing waits
        // and nothing polls: the ack rides the work it describes.
        //
        // 🚨 EVERY PATH ANSWERS EXACTLY ONCE, AND ONLY A PATH THAT SENT A SNAPSHOT MAY ACK.
        //
        // Two obligations, and they pull in opposite directions unless both are met by the same
        // one-shot:
        //
        //   • A path that answers NOTHING leaves the subscriber's pending callback open until the
        //     hub's RequestTimeout — with its resync gate shut for that whole window, which is the
        //     wedge the ack exists to prevent (#2654).
        //   • A path that ACKS without having sent a Full re-commits #3058 one branch over. If an
        //     ack means "your snapshot is on the wire", then acking a re-assert that could not be
        //     applied — the stream was disposed, the update turn threw — feeds an OWNER-side
        //     failure into the mirror's acknowledged-and-unanswered count, which is reserved for
        //     evidence that the LEG is eating snapshots. The give-up would then fire on a
        //     recycling owner instead of on a lossy leg: the same miscount, narrower door.
        //
        // So a failure arm REFUSES instead. `DeliveryFailure` is the verdict
        // SynchronizationStream.ResyncRefused already classifies, one policy per ErrorType, and it
        // is deliberately NOT counted toward the give-up:
        //
        //   • the stream or its hub is tearing down (ObjectDisposedException, from
        //     SynchronizationStream.SignalDisposedToProducer) ⇒ ShuttingDown, which is TRANSIENT:
        //     the mirror is kept alive, its gate re-opens, and the next proven gap re-asks — the
        //     #2745 rolling-deploy policy, and the right answer for an owner whose server-side
        //     stream is simply going away;
        //   • the re-assert genuinely threw ⇒ Exception, which ResyncRefused treats as TERMINAL:
        //     this owner cannot produce a snapshot for this stream, so waiting is pointless and the
        //     mirror faults, gets evicted by StreamLiveness.IsUsable, and the next natural caller
        //     opens a fresh one. Strictly more actionable than the silent ack this replaces.
        //
        // CreateExternalClient's own Resubscribe arm reads the same verdict the same way (transient
        // ⇒ push back through the recycle re-arm; otherwise Warning and clear the flag), so both
        // callers of the re-assert path are served by one classification.
        var answered = 0;
        bool ClaimTheAnswer() => Interlocked.Exchange(ref answered, 1) == 0;

        // The AccessContext comes off the SUBSCRIBE delivery, exactly as the outbound
        // DataChangedEvent's does below: the deferred arm runs on the STREAM's turn, where the
        // ambient identity is the stream's, not the subscriber's, and PostPipeline fails closed on
        // an absent one.
        PostOptions RespondTo(PostOptions o)
        {
            var opt = o.ResponseFor(delivery);
            return delivery.AccessContext is not null
                ? opt.WithAccessContext(delivery.AccessContext)
                : opt;
        }

        void Ack()
        {
            // Idempotent by construction: `applied` and the exception callback are both reachable
            // for one Update, and a second answer would land in a callback .Take(1) has closed.
            if (!ClaimTheAnswer())
                return;
            try
            {
                hub.Post(new SubscribeAck(), RespondTo);
            }
            catch (Exception ex)
            {
                // The owner can begin winding down between the decision and the post. Debug, not
                // swallowed silence: the subscriber's own request/response terminal fires and
                // ResyncRefused releases its gate — the recoverable verdict, not a latch.
                logger.LogDebug(ex,
                    "Owner {Owner} could not acknowledge the subscribe of stream {StreamId} for {Subscriber}",
                    hub.Address, request.StreamId, request.Subscriber);
            }
        }

        // The answer for a path that HAS a stream but nothing to put on the wire yet: hold the
        // answer until that stream first produces state, which is the moment a Full really does go
        // out. The forwarding subscription was registered when the stream was created — ahead of
        // this one — so by the time this runs it has already handed the frame to hub.Post, exactly
        // as `applied` does on the re-assert path.
        //
        // Not a poll and not a retry: one Rx one-shot on the very state the subscriber is waiting
        // for, disposed by Take(1) when it fires.
        //
        // 🚨 …AND ANSWERED WHEN THE STREAM ENDS WITHOUT EVER EMITTING (#6759). The hold used to be
        // registered on the stream's disposal and do nothing there, on the reading that "the
        // subscriber's own request/response terminal fires". That terminal is the REQUEST TIMEOUT
        // (60 s by default), and for a JsonSynchronizationStream re-ask it is far worse than slow:
        // the re-ask holds the subscriber's in-flight guard, so every later re-ask, the owner's own
        // end-of-stream announcement included, is swallowed for that whole window. An owner
        // recycled while it holds this answer (the overlay self-heal recycles a per-node hub the
        // moment its type compiles, which is exactly when a reader is most likely to have re-asked)
        // therefore left the read silent for the full request timeout. The stream ending is a
        // terminal of its own: the work this owner accepted can no longer be finished HERE, so it
        // is refused as a transient ShuttingDown, which the subscriber rides out to the next
        // activation. Exactly one answer still: Ack and RefuseAsTornDown share ClaimTheAnswer.
        void AnswerWhenTheStreamFirstEmits(ISynchronizationStream<TReduced> stream)
        {
            logger.LogDebug(
                "Owner {Owner} has nothing to re-assert on stream {StreamId} for {Subscriber} yet — "
                + "holding the acknowledgement until its first frame",
                hub.Address, request.StreamId, request.Subscriber);
            // Captured on the handler's turn, while the scope is provably alive: the disposal arm
            // below runs in the owner's teardown, where re-resolving ParentHub can throw.
            var parent = hub.Configuration.ParentHub;
            var pending = stream.Take(1).Subscribe(
                _ => Ack(),
                Refuse,
                () => RefuseAsTornDown(parent, "its stream completed before it had any state to re-assert"));
            stream.RegisterForDisposal(new AnonymousDisposable(() =>
            {
                pending.Dispose();
                RefuseAsTornDown(parent, "its stream was disposed before it had any state to re-assert");
            }));
        }

        // The refusal for a held re-assert whose stream ended without ever emitting (#6759).
        // Composed through ShutdownNack so the subscriber reads it as the OWNER's transient refusal
        // (banner + activation tag), never as a routing-layer one. Posted by the owner while it can
        // still post, else by the parent captured on the handler's turn — the owner's own Post is
        // gated closed from DisposeHostedHubs on, which is when its sync streams are disposed. Same
        // route as DataExtensions.NackSilentRead and the owner-side patch NACK.
        //
        // 🚨 With the parent past DisposeHostedHubs too — a whole-tree teardown — the answer is STILL
        // posted through the owner (#6805 review). The post seam then hands a correlated NACK to a
        // requester in this process directly (MessageHub.TryDeliverNackInProcess, #4072): a sibling
        // subscriber is Quiescing on exactly this callback, and dropping the answer here left it
        // waiting for its own quiesce budget.
        void RefuseAsTornDown(IMessageHub? parent, string why)
        {
            if (!ClaimTheAnswer())
                return;
            var failure = new DeliveryFailure(delivery)
            {
                ErrorType = ErrorType.ShuttingDown,
                Message = ShutdownNack.RetryForTheAuthoritativeAnswer(
                    hub.Address,
                    $"RunLevel={hub.RunLevel}, {ShutdownNack.FormatActivationTag(hub)}",
                    $"the re-subscribe of stream {request.StreamId} for {request.Subscriber} was "
                    + $"accepted but never answered: {why}"),
            };
            try
            {
                if (parent is not null
                    && hub.RunLevel >= MessageHubRunLevel.DisposeHostedHubs
                    && parent.RunLevel < MessageHubRunLevel.DisposeHostedHubs)
                    parent.Post(failure, RespondTo);
                else
                    hub.Post(failure, RespondTo);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex,
                    "Owner {Owner} could not refuse the held re-assert of stream {StreamId} for {Subscriber}",
                    hub.Address, request.StreamId, request.Subscriber);
            }
        }

        // The answer for a path that produced NO snapshot — never an ack. See the note above.
        void Refuse(Exception error)
        {
            if (!ClaimTheAnswer())
                return;
            var tearingDown = IsTearingDown(error);
            try
            {
                hub.Post(
                    new DeliveryFailure(delivery)
                    {
                        ErrorType = tearingDown ? ErrorType.ShuttingDown : ErrorType.Exception,
                        Message = $"Stream {request.StreamId} could not re-assert its snapshot for "
                                  + $"{request.Subscriber}: {error.Message}",
                    },
                    RespondTo);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex,
                    "Owner {Owner} could not refuse the subscribe of stream {StreamId} for {Subscriber}",
                    hub.Address, request.StreamId, request.Subscriber);
            }
        }

        // 🚨 RE-SUBSCRIBE IS A REFRESH, NOT A SECOND SUBSCRIPTION (issue #606).
        //
        // Resubscribe() re-posts a SubscribeRequest carrying the SAME StreamId — it means
        // "re-assert my stream", not "open another one". Building a second reduced stream here
        // left the FIRST one live and rendering forever (nothing but an UnsubscribeRequest ever
        // disposes a server-side stream, and a resubscribe never sends one). For a
        // LayoutAreaReference each of those is a whole LayoutAreaHost + render graph, so every
        // change-feed pulse on the owner path permanently added one more render pipeline —
        // the unbounded growth that killed the pod.
        //
        // Serve the refresh off the stream we ALREADY have: re-assert its current state as a
        // Full, which the outbound forwarding subscription below (registered when that stream
        // was created) delivers to the subscriber — exactly the "fresh snapshot" the caller
        // asked for, and exactly what its ExpectResubscribeFull latch is armed to accept.
        // A genuinely orphaned mirror (owner recycled ⇒ new workspace ⇒ empty registry) still
        // takes the full create path below.
        if (workspace is Workspace registry
            && registry.GetClientSubscription(request.Subscriber, request.StreamId, request.Reference)
                is ISynchronizationStream<TReduced> alreadyServing)
        {
            logger.LogDebug(
                "Owner {Owner} already serves stream {StreamId} for {Subscriber} — re-asserting the current snapshot instead of creating a second stream",
                hub.Address, request.StreamId, request.Subscriber);
            // 🚨 Read the snapshot IN-TURN and carry ITS version — never a value captured out
            // here, never this stream's own hub clock. Both were data loss (issue #945):
            //
            //   • STALE CAPTURE. `Update` posts an UpdateStreamRequest; the lambda runs LATER on
            //     the stream's action block. A snapshot bound out here and written back blindly
            //     (`_ => snapshot`) OVERWRITES every frame that committed in between — the stream
            //     moves BACKWARD, and because the owner-side outbound JSON cursor is re-based on
            //     that rolled-back state, the erased entries are never re-sent. Subsequent patches
            //     keep applying cleanly on top, so the mirror tracks the owner forever at a
            //     CONSTANT deficit with no error anywhere. Measured under a 288-write burst:
            //     mirror at 245 entries/v246 → 234 entries/v235, ending 11 entries short of the
            //     owner while every write acked success.
            //   • WRONG CLOCK. Content frames on this stream carry the OWNER's data-source clock
            //     (WorkspaceExtensions.ApplyChanges → primary stream Hub.Version, carried through
            //     the reduce as ChangeItem.Version). Stamping the per-subscriber SYNC hub's clock
            //     here mixes two unrelated counters on one stream — the same defect StandardReducers
            //     documents ("CARRY the base version … NEVER stream.Hub.Version"). It is what lets
            //     a stale Full slip past the receive-side monotonicity guard that exists to drop
            //     exactly that; when the sync clock instead runs AHEAD, every later content patch
            //     is dropped as "stale" and the mirror freezes.
            //
            // Re-asserting the CURRENT state at ITS OWN version is still a full authoritative
            // snapshot — the orphaned mirror re-converges (a Full always lands, and the mirror
            // that resubscribed is by definition not ahead) — but it can neither erase newer
            // state nor poison the mirror's version.
            // 🚨 THE DEFERRED ACK (#3058). `applied` runs in the update's OWN turn right after
            // SetCurrent — and SetCurrent drives the outbound forwarding subscription synchronously
            // (Store.OnNext → ToDataChanged → hub.Post), so the answering Full is already in the
            // owner's outbound queue when this runs. Acking there therefore means what the
            // subscriber's give-up reads it as: "your snapshot has been SENT".
            //
            // 🚨 …AND ONLY WHEN A FRAME WAS ACTUALLY BUILT. `BuildReassertFrame` returns null when
            // the stream has no state to assert — the ordinary condition for a server-side stream
            // whose reduce has not produced yet, which during an INSTALL is not a moment but a
            // PHASE: the owner is a NodeType hub that cannot emit until its source compiles, and it
            // sits Current-less for as long as that takes. Acking there was the same defect this
            // change exists to remove, one branch over, and worse because it REPEATS: every re-ask
            // for the whole compile window was answered "acknowledged" with nothing behind it, so
            // three of them tripped MaxUnansweredResyncs on a stream whose owner was merely busy.
            // (Measured: the fault survived the ordering fix and still named 'Course/Card', a
            // NodeType, in MeshWeaver.PluginTester.Test.)
            //
            // So a re-assert that produced no frame defers its answer to the stream's FIRST
            // emission, which is the moment a Full really does go out. Nothing polls and nothing
            // retries — it is one Rx one-shot on the state the subscriber is waiting for. If that
            // state never arrives, the subscriber's own request/response terminal fires and
            // ResyncRefused re-opens its gate WITHOUT counting the ask, which is the correct
            // reading: an owner with nothing to send has not failed to answer, it has nothing to
            // answer with.
            //
            // The failure arm REFUSES rather than acks, for the same reason: nothing was sent, so
            // an ack there would feed an OWNER-side failure into the mirror's
            // acknowledged-and-unanswered count. The subscriber still gets a verdict either way.
            // 🚨 A FOLLOWED subscription forwards a revision only once its read verdict admits it
            // (RevisionAdmission), so the re-assert Full may still be waiting for that verdict when
            // `applied` runs — or be refused. Its answer therefore rides the next Full actually
            // POSTED to the subscriber (review of #7016, thread 4336475680): an ack posted from
            // `applied` would overtake a snapshot not yet on the wire, the #3058 miscount again.
            // The stream ending first (a refused read disposes it) answers as torn down; the
            // subscriber's StreamErrorEvent carries the refusal itself.
            if (registry.GetClientSubscriptionFullsPosted(request.Subscriber, request.StreamId) is { } fullsPostedOnThis)
            {
                var parentHub = hub.Configuration.ParentHub;
                // No per-request disposal registration (review of #7016, thread 4336694741): the
                // signal completes with the stream, and its completion arm already refuses an answer
                // still pending — a registration here would be retained by a long-lived stream for
                // every re-subscribe it ever answered. A subject that has already completed answers a
                // late subscriber at once.
                var pendingAnswer = fullsPostedOnThis.Take(1).Subscribe(
                    _ => Ack(),
                    Refuse,
                    () => RefuseAsTornDown(parentHub, "its read ended, or its stream was disposed, before the answering snapshot was forwarded"));
                alreadyServing.Update(
                    _ => BuildReassertFrame(alreadyServing),
                    ex =>
                    {
                        logger.LogWarning(ex,
                            "Stream {StreamId}: could not re-assert snapshot for resubscribing subscriber {Subscriber}",
                            alreadyServing.StreamId, request.Subscriber);
                        pendingAnswer.Dispose();
                        Refuse(ex);
                    },
                    () => { });
                return alreadyServing;
            }

            var reasserted = 0;
            alreadyServing.Update(
                _ =>
                {
                    var frame = BuildReassertFrame(alreadyServing);
                    if (frame is not null)
                        Interlocked.Exchange(ref reasserted, 1);
                    return frame;
                },
                ex =>
                {
                    logger.LogWarning(ex,
                        "Stream {StreamId}: could not re-assert snapshot for resubscribing subscriber {Subscriber}",
                        alreadyServing.StreamId, request.Subscriber);
                    Refuse(ex);
                },
                () =>
                {
                    if (Volatile.Read(ref reasserted) == 1)
                        Ack();
                    else
                        AnswerWhenTheStreamFirstEmits(alreadyServing);
                });
            // Do NOT build a second stream — see the #606 note above.
            return alreadyServing;
        }

        var fromWorkspace = workspace
            .ReduceManager
            .ReduceStream<TReduced>(
                workspace,
                // The subscriber's identity comes off the SUBSCRIBE delivery — the one identity
                // the owner validated this subscription for. A stream that takes its subscriber's
                // input only (StreamConfiguration.WithInputFromSubscriberOnly) compares every such
                // input against it.
                request.Reference, config => config.WithClientId(request.StreamId)
                    .WithSubscriber(request.Subscriber)
                    .WithSubscriberIdentity(delivery.AccessContext)
            );

        // 🚨 A REFUSAL THAT NAMES NEITHER THE HUB NOR THE SUBSCRIBER IS NOT DIAGNOSABLE (#5120). This
        // read `"No reducer defined for {TReference} from  {TReference}"` — the SAME type parameter
        // twice (the "from" half was meant to be the REDUCED type, and the double space is the other
        // half of the same copy-paste), and neither the hub that refused nor the subscriber that
        // asked. Production carried one occurrence of it — a bare `MeshNodeReference` (no Path)
        // subscribed to `portal/nodeops-{meshId}` — and the line answered none of the three questions
        // a reader has: which hub, asked by whom, for what.
        //
        // The condition itself is a real and specific configuration fact: a hub that carries
        // `AddData()` has a workspace, so `Workspace.SubscribeToClient` runs and reaches here, but
        // only `AddMeshDataSource` registers the `MeshNodeReference` reducer — so the mesh's
        // infrastructure hubs (`portal/nodeops-{meshId}`, `portal/reads-{meshId}`), which have a
        // workspace and deliberately own NO mesh node of their own, accept the subscribe and then
        // have nothing to reduce it with. Naming the hub is what turns that from a mystery into one
        // lookup, and naming the subscriber is what identifies the caller that asked an address with
        // no node for its node — which is the half this refusal exists to make findable.
        var reduced =
            fromWorkspace as ISynchronizationStream<TReduced>
            ?? throw new DataSourceConfigurationException(
                $"Hub '{hub.Address}' has no reducer from {typeof(TReference).Name} to "
                + $"{typeof(TReduced).Name}, so it cannot serve stream {request.StreamId} for "
                + $"subscriber '{request.Subscriber}'. Either the reference is addressed at the wrong "
                + "hub, or this hub's configuration is missing the data source that registers that "
                + "reducer."
            );


        // 🚨 THE SUBSCRIPTION ENDS WITH THE READ (MeshWeaver#4306, follow-up 2). The delivery gate
        // decided this subscribe ONCE; everything below forwards every later revision for the
        // subscription's whole life. When the hub's access layer follows this subscription
        // (ClientSubscriptionReadAdmission — a declared point read, whose admission a revocation or
        // an expiry ends), each revision is forwarded only once ITS OWN verdict admits it, and the
        // first refused revision ends the subscription: a StreamErrorEvent carrying the refusal
        // (the error arm below), then the server-side stream is disposed. A revision that revokes
        // the read is therefore never sent. Not followed (null) ⇒ the stream's own items, as before.
        var followed = FollowReadAdmission(hub, delivery, reduced, logger);
        // Set once the subscriber's read is REFUSED, before the server-side stream is disposed: the
        // end of a refused read is never announced as a StreamEndedEvent, whose handler on the
        // subscriber re-subscribes (as System) — that would re-open, unfollowed, the very read the
        // refusal ended (review of #7016, thread 4340066051). The StreamErrorEvent is the answer.
        var refusedRead = 0;
        // A followed subscription can hold a Full behind its verdict, or refuse it — so the answer
        // to a re-assert on it rides the Full actually POSTED, never the frame merely being set
        // (review of #7016, thread 4336475680). Completed with the stream, which answers a re-ask
        // still waiting as torn down.
        var fullsPosted = followed is null ? null : new System.Reactive.Subjects.Subject<Unit>();
        if (fullsPosted is not null)
            reduced.RegisterForDisposal(new AnonymousDisposable(fullsPosted.OnCompleted));

        // Use single synchronized subscription for both initial data and ongoing changes.
        // SubscribeAck is sent by HandleSubscribeRequest to close the hub.Observe(subscribeRequest)
        // pending callback immediately — DataChangedEvents always use WithTarget so they
        // flow via RouteStreamMessage to the inner sync hub regardless of callback state.
        reduced.RegisterForDisposal(
            reduced
                // 🚨 ALWAYS forward a FULL to the subscriber — a Full is the owner's complete
                // authoritative snapshot (the initial subscribe state, or a re-assert/rollback),
                // NEVER the subscriber's own echo (subscribers only ever send Patches via
                // DataChangeRequest). The bare `!ClientId.Equals(ChangedBy)` echo-filter dropped
                // the INITIAL Full whenever ChangedBy and the subscriber's ClientId collided —
                // e.g. both empty (no StreamId on the SubscribeRequest) — leaving the subscriber
                // dark until the next 45s heartbeat re-emitted. Only PATCHES are echo-suppressed.
                // (The client side already applies Fulls unconditionally — UpdateStream's
                // monotonicity guard is PATCHES-ONLY; this mirrors that contract on the owner.)
                .ToDataChanged<TReduced, DataChangedEvent>(
                    c => c.ChangeType == ChangeType.Full || !reduced.ClientId.Equals(c.ChangedBy),
                    request.AcceptsStringSplice,
                    followed)
                .Synchronize()
                .Where(x => x is not null)
                .Select(x => x!)
                .Subscribe(e =>
                {
                    logger.LogDebug("Owner {owner} sending data to subscriber {subscriber}", reduced.Owner, request.Subscriber);
                    // Attribute the fan-out to the SUBSCRIBER's subscribe-time identity, carried on
                    // the SubscribeRequest delivery. The mesh-node cache hydrates every per-path
                    // stream under MeshNodeCacheIdentity (Read-only) — so the owner's outbound
                    // DataChangedEvent now carries that real principal instead of an empty
                    // AccessContext that the PostPipeline would fail closed on and warn about
                    // ("posted with no AccessContext"). A Blazor-client subscriber rides its own
                    // user context the same way. A genuinely context-less subscribe still posts
                    // unstamped and still warns — that correctly flags a missing identity rather
                    // than inventing one (the deleted 2026-05-21 "stamp hub-self" prod bug).
                    hub.Post(e, o =>
                    {
                        var opt = o.WithTarget(request.Subscriber);
                        return delivery.AccessContext is not null
                            ? opt.WithAccessContext(delivery.AccessContext)
                            : opt;
                    });
                    if (e.ChangeType == ChangeType.Full)
                        fullsPosted?.OnNext(Unit.Default);
                },
                ex =>
                {
                    logger.LogWarning(ex, "Workspace stream error for subscriber {Subscriber}, propagating StreamErrorEvent", request.Subscriber);
                    // StreamErrorEvent (a StreamMessage) is routed via the subscriber
                    // hub's RouteStreamMessage to the per-stream sub-hub, which
                    // OnErrors the local SynchronizationStream. A plain
                    // DeliveryFailure stops at the parent hub because it isn't a
                    // StreamMessage — the subscriber would stay live forever.
                    // 🚨 The KIND of end travels with it (MeshWeaver#7825): the exception type does
                    // not survive the wire, and without it the subscriber re-raised a refused read —
                    // and a read on which no verdict was reached alike — as a bare
                    // InvalidOperationException, which every view logged at Error and none could
                    // present as the denied or the "temporarily unavailable" state.
                    var kind = ex is UnauthorizedAccessException ? ErrorType.Forbidden
                        : ReadVerdict.IsNoVerdict(ex) ? ErrorType.Unavailable
                        : (ErrorType?)null;
                    hub.Post(new StreamErrorEvent(request.StreamId, ex.Message) { ErrorType = kind },
                        o => o.WithTarget(request.Subscriber));
                    // A refused read — or one whose verdict could not be reached — also ends the
                    // server-side stream: nothing may be forwarded on it again, and a resubscribe
                    // must pass the delivery gate afresh rather than be re-asserted onto this stream.
                    if (kind is not null)
                    {
                        Interlocked.Exchange(ref refusedRead, 1);
                        EndRefusedSubscription(workspace, request, reduced, logger);
                    }
                })
        );

        // 🚨🚨 THE ANNOUNCEMENT THAT DID NOT EXIST — Systemorph/MeshWeaver#2191.
        //
        // The owner had exactly two things to say to a subscriber: here is a change (above), and
        // here is an error (above). It had NOTHING to say about the case that actually happens most
        // — this subscription simply ENDING: an UnsubscribeRequest, an idle release, the owning
        // per-node hub deactivating, recycling or restarting.
        //
        // With nothing said, the subscriber was told NOTHING. Its own half stays flawless — hub
        // Started, stream undisposed, replay subject still handing out the last snapshot it ever
        // saw — so StreamLiveness.IsUsable says "usable", the workspace cache keeps serving it, and
        // every later change to the node is dropped at this seam with no error, no log, and nothing
        // for the mirror to observe. An open live-bound layout area froze on its pre-write snapshot
        // indefinitely; only a page reload or a Recycle brought it back, and users reasonably
        // concluded their edit had been lost and re-issued it.
        //
        // Recovery existed but was INCIDENTAL: the mirror's change-feed latch resubscribes when the
        // feed announces a version it has not received — which needs somebody to WRITE the owner's
        // node and that event to reach this subscriber. A subscription must not depend on an
        // unrelated future write to discover that it no longer exists. This is the same hole the
        // "UN-ANNOUNCED RECYCLE" note above describes for an IN-FLIGHT SubscribeRequest, one step
        // later in the lifecycle: there the NACK is the event, here the END is.
        //
        // 🚨 It hangs off RegisterForDisposal, NOT an onCompleted arm on the forwarding
        // subscription above, and that distinction is the whole fix. Store.OnCompleted() runs only
        // when SynchronizationStream.Dispose() is called — but the ordinary route is the sync HUB
        // being disposed directly (WithHandler<UnsubscribeRequest> does exactly `hub.Dispose()`),
        // which walks `streamDisposables` and NEVER completes the store. An onCompleted arm is
        // therefore silent on the common path — measured: the repro test still timed out with one
        // wired. RegisterForDisposal fires on both routes, and it is the exact mirror of how the
        // CLIENT already announces its own end (CreateExternalClient's UnsubscribeRequest
        // registration).
        //
        // 🚨🚨 SCOPE, AND IT IS LOAD-BEARING: this covers the end of a stream on a HEALTHY owner —
        // an UnsubscribeRequest, an idle release, an explicit stream disposal. It deliberately does
        // NOT fire while the OWNING hub is tearing down, and the guard below is not defensive
        // tidiness — it is the fix for a regression this announcement caused.
        //
        // The first version reached UP the hub tree for an ancestor that could still route, so the
        // announcement would escape even a dying owner. On Orleans that RESURRECTS the activation
        // it is trying to say goodbye for: routing a message to a deactivating grain re-activates
        // it. OrleansGrainTeardownStragglerTest deactivates a grain and waits for its activation to
        // leave the silo catalog; with the ancestor post it never left, and the test timed out at
        // its full 30 s. OrleansMeshTests.HubWorksAfterDisposal failed the same way — the address
        // stayed in shutdown past the probe budget. Three CI shards, run 32886635560, reproduced
        // locally.
        //
        // So a tearing-down owner stays SILENT, exactly as before this change. That subscriber is
        // not abandoned: an owner going away is precisely the case the recycle re-arm
        // (rejectedByRecycle → OwnerTeardownSettled → Resubscribe) and the change-feed latch
        // already handle. A hub must speak only for itself, and never while it is dying.
        //
        // Not a watchdog: nothing polls, nothing is on a timer, and this fires exactly once per
        // real end. StreamEndedEvent is [CanBeIgnored] precisely because one common case is the
        // subscriber's OWN teardown (it disposed, which is what sent us the UnsubscribeRequest) —
        // routing then drops the announcement silently instead of NACKing, so a normal navigation
        // costs nothing.
        reduced.RegisterForDisposal(new AnonymousDisposable(() =>
        {
            // 🚨🚨 ONLY the owner announces, and ONLY while the owner can still route. When the
            // OWNING hub is itself tearing down this is a deliberate NO-OP — see the note above.
            if (hub.RunLevel > MessageHubRunLevel.Started || hub is MessageHub { IsDisposing: true })
            {
                logger.LogDebug(
                    "Owner {Owner} is tearing down (RunLevel={RunLevel}); not announcing the end of "
                    + "stream {StreamId} to {Subscriber} — the subscriber recovers through the "
                    + "recycle re-arm / change-feed latch instead",
                    hub.Address, hub.RunLevel, request.StreamId, request.Subscriber);
                return;
            }
            // 🚨 AND ONLY FOR AN END THE SUBSCRIBER DID NOT ASK FOR (#5532). An end caused by the
            // subscriber's own UnsubscribeRequest has nobody to tell: its sync hub disposed itself
            // before the request left, so the announcement crossed the subscriber's mesh hub only
            // to be dropped there. One per release is invisible; a subscriber releasing thousands
            // of mirrors at once put thousands of them on ONE router turn loop inside a second
            // and tripped its aggregate watermark. And because a stream id is reused across a
            // re-subscribe, a late echo could land on the NEXT incarnation and read as an
            // owner-side end. The announcement stays for the ends it was built for: an idle
            // release or an explicit disposal on a healthy owner.
            // 🚨 …AND NEVER FOR A REFUSED READ (review of #7016, thread 4340066051). The subscriber
            // already has its answer (the StreamErrorEvent), and an end announcement is what its
            // recovery re-subscribes on — as System, which the read follow exempts and the gate
            // admits — re-opening, unfollowed, the read the refusal just ended.
            if (Volatile.Read(ref refusedRead) == 1)
            {
                logger.LogDebug(
                    "Stream {StreamId} on {Owner} ended because {Subscriber}'s read was refused; "
                    + "not announcing an end the subscriber would recover from", request.StreamId,
                    hub.Address, request.Subscriber);
                return;
            }
            if (reduced is SynchronizationStream<TReduced> { SubscriberEnded: true })
            {
                logger.LogTrace(
                    "Stream {StreamId} on {Owner} ended at the request of its subscriber "
                    + "{Subscriber}; nothing to announce", request.StreamId, hub.Address,
                    request.Subscriber);
                return;
            }
            try
            {
                hub.Post(new StreamEndedEvent(request.StreamId) { Activation = ShutdownNack.ActivationToken(hub) },
                    o => o.WithTarget(request.Subscriber));
            }
            catch (Exception ex)
            {
                // Best-effort: the owner can begin winding down between the probe above and the
                // post. Debug, not swallowed silence — the subscriber's fallback is the
                // pre-existing change-feed latch, exactly as before this announcement existed.
                logger.LogDebug(ex,
                    "Owner {Owner} could not announce the end of stream {StreamId} to {Subscriber}",
                    hub.Address, request.StreamId, request.Subscriber);
            }
        }));

        // NOTE: The following subscription was causing an infinite feedback loop.
        // When a client sends a DataChangeRequest, the workspace processes it and updates the stream.
        // The stream emits with ChangedBy = ClientId, matching the predicate below, which calls
        // RequestChange() again, creating an infinite loop.
        // All changes should flow through DataChangeRequest messages, not through stream subscriptions.
        // Removed to fix the feedback loop bug.

        // // outgoing data changed
        // reduced.RegisterForDisposal(
        //     reduced
        //         .ToDataChangeRequest(c => reduced.ClientId.Equals(c.ChangedBy))
        //         .Synchronize()
        //         .Subscribe(e =>
        //         {
        //             logger.LogDebug("Issuing change request from stream {subscriber} to owner {owner}", reduced.StreamId, reduced.Owner);
        //             reduced.Host.GetWorkspace().RequestChange(e);
        //         })
        // );

        // Record it as THE stream for this (subscriber, StreamId) so a later resubscribe
        // refreshes it instead of stacking another one (see the guard at the top). Registered
        // AFTER the outbound forwarding subscription exists, so a re-assert can never find a
        // stream that has no way to reach the subscriber. Unregisters itself on disposal.
        (workspace as Workspace)?.RegisterClientSubscription(
            request.Subscriber, request.StreamId, request.Reference, reduced,
            request.AcceptsCoalescedStreamEnd, fullsPosted,
            byPerson: AccessService.ReaderOf(delivery.AccessContext) is not null);

        // 🚨 A FRESH stream acks IMMEDIATELY, and the asymmetry with the re-assert path above is
        // deliberate (#3058). This subscribe has no answer to overtake — the stream was just built
        // and its first Full comes out of the reduce's own hydration, which is IO-bound and
        // unbounded (a cold data source, a per-node hub activating). Waiting for it before
        // acknowledging would hold the subscriber's pending callback open across that hydration and
        // risk the very RequestTimeout the ack exists to prevent, for a subscribe that cannot
        // produce the miscount: the mirror's give-up counts CONSECUTIVE unanswered re-asks, and a
        // re-ask reaches this path at most once per gap (the registration above makes the next one
        // a re-assert), so the hydrating Full always lands and resets the count.
        Ack();

        return reduced;
    }
    /// <summary>
    /// The stream's items gated per revision by the hub's <see cref="ClientSubscriptionReadAdmission"/>
    /// (MeshWeaver#4306, follow-up 2), or null when the hub registers none or does not follow this
    /// subscription. A FAULT while deciding whether to follow is a refusal: the subscription then ends
    /// on its first revision rather than being served unfollowed (fail closed).
    /// </summary>
    private static IObservable<ChangeItem<TReduced>>? FollowReadAdmission<TReduced>(
        IMessageHub hub, IMessageDelivery<SubscribeRequest> delivery, ISynchronizationStream<TReduced> reduced, ILogger logger)
    {
        if (hub.Configuration.Get<ClientSubscriptionReadAdmission>() is not { } admission)
            return null;
        // 🚨 The platform's access-denied BANNER, naming the node path (review of #7016, thread
        // 4336475725): the subscriber receives this as a StreamErrorEvent, whose exception TYPE does
        // not survive the wire, so the client recognises a denial — the localized presentation, the
        // denied-path redirect — only by "permission on '<path>'" (AreaErrorClassifier).
        var path = string.Join("/", hub.Address.Segments);
        var refusal = () => new UnauthorizedAccessException(
            $"Access denied: user '{delivery.AccessContext?.ObjectId ?? "(anonymous)"}' lacks Read permission on '{path}' "
            + $"— the read stream {delivery.Message.StreamId} served has ended (revoked, expired, or no longer admitted)");
        // 🚨 …and a read on which NO VERDICT was reached ends with the platform's "could not find out",
        // never with the banner above (MeshWeaver#7825): a stalled or faulted re-check says nothing
        // about this user's rights, and the banner names a permission it never decided about.
        Exception NoVerdict(Exception? cause) => ReadVerdict.NoVerdict(
            $"user '{delivery.AccessContext?.ObjectId ?? "(anonymous)"}' may keep reading '{path}' "
            + $"(read stream {delivery.Message.StreamId})", cause);
        ClientReadFollow? follow;
        try
        {
            follow = admission(hub, delivery);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Owner {Owner} could not decide whether to follow the read of stream {StreamId} for {Subscriber} — ending it, no verdict reached",
                hub.Address, delivery.Message.StreamId, delivery.Sender);
            follow = new ClientReadFollow(_ => Observable.Throw<bool>(ex), TimeSpan.Zero);
        }
        if (follow is null)
            return null;
        var followed = reduced.AdmitEachRevision(item => follow.VerdictOf(item.Value), follow.FirstVerdictBudget, refusal, NoVerdict);
        // What the follow holds for this subscription ends with it — on a refusal, on completion and
        // on unsubscribe alike (review of #7016, thread 4338167103).
        return follow.Lifetime is { } lifetime ? followed.Finally(lifetime.Dispose) : followed;
    }

    /// <summary>Ends a server-side stream whose subscriber's read was refused: unregistered first, then disposed through its own sync hub.</summary>
    private static void EndRefusedSubscription<TReduced>(
        IWorkspace workspace, SubscribeRequest request, ISynchronizationStream<TReduced> reduced, ILogger logger)
    {
        (workspace as Workspace)?.UnregisterClientSubscription(request.Subscriber, request.StreamId, reduced);
        try
        {
            reduced.Hub?.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not dispose the refused stream {StreamId} for {Subscriber}",
                request.StreamId, request.Subscriber);
        }
    }

    private static IObservable<TChange?> ToDataChanged<TReduced, TChange>(
        this ISynchronizationStream<TReduced> stream,
        Func<ChangeItem<TReduced>, bool> predicate,
        bool acceptsStringSplice = false,
        IObservable<ChangeItem<TReduced>>? source = null) where TChange : JsonChange
    {
        // Loss-detection chain (issue #1081): every emitted frame carries the Version of the frame
        // emitted immediately BEFORE it on this same forwarding subscription (-1 for the first).
        // The receive side (SynchronizationStream.UpdateStream) compares a Patch's BasedOnVersion
        // against the version it last applied: a mismatch proves a frame was lost in transport
        // (at-most-once memory streams) and triggers a fresh-snapshot resync instead of tracking
        // the owner forever at a silent deficit. Serial by construction — the Synchronize() below
        // makes Select single-threaded, so the closure variable needs no interlocking. Frames that
        // are SKIPPED here (value-equal, no updates) never enter the chain, so legitimate version
        // gaps from skipped frames do not false-trigger a resync.
        var lastSentVersion = -1L;
        // `source` is the stream's own items gated per revision (RevisionAdmission) for a followed
        // client subscription: the same items, in the same order, none dropped — so the JSON cursor
        // below stays in lockstep with what the subscriber holds.
        return (source ?? stream)
            .Synchronize()
            .Where(predicate)
            .Select(x =>
            {
                // `null` is this projection's declared "nothing to forward" (IObservable<TChange?>;
                // the value-equal skip below returns it too). A stream whose reduce chain is dead
                // has no container left to resolve a logger from and nothing legitimate to
                // announce, so it forwards nothing instead of dereferencing a corpse.
                if (stream.TryGetHub() is not { } streamHub)
                    return null;
                var logger = GetLogger(streamHub.ServiceProvider);
                logger.LogDebug("ToDataChanged processing change item: StreamId={StreamId}, ChangeType={ChangeType}, ChangedBy={ChangedBy}, UpdatesCount={UpdatesCount}",
                    stream.ClientId, x.ChangeType, x.ChangedBy, x.Updates.Count);

                var currentJson = stream.Get<JsonElement?>();
                if (currentJson is null || x.ChangeType == ChangeType.Full)
                {
                    logger.LogDebug("Processing full change for stream {StreamId}, currentJson is null: {IsNull}", stream.ClientId, currentJson is null);
                    var previousJson = currentJson;
                    currentJson = JsonSerializer.SerializeToElement(x.Value, x.Value?.GetType() ?? typeof(object), stream.Host.JsonSerializerOptions);
                    // 🚨 A FULL data push ALWAYS goes out — it re-asserts the owner's
                    // complete authoritative state (SetFull overwrite, rollback / resync)
                    // and a subscriber that diverged optimistically only re-converges if
                    // the Full reaches it. NEVER suppress a value-equal Full. (Re-entering
                    // this branch with a populated cache requires ChangeType.Full, so the
                    // equality short-circuit only ever fired for value-equal Fulls — this
                    // restores the documented "a Full lands unconditionally" contract.)
                    if (x.ChangeType != ChangeType.Full && Equals(previousJson, currentJson))
                    {
                        logger.LogDebug("Previous JSON equals current JSON for stream {StreamId}, returning null", stream.ClientId);
                        return null;
                    }
                    stream.Set(currentJson);
                    logger.LogDebug("Generated full DataChangedEvent for stream {StreamId}", stream.ClientId);
                    var fullEvent = (TChange?)Activator.CreateInstance(
                        typeof(TChange),
                        stream.ClientId,
                        x.Version,
                        new RawJson(currentJson.ToString() ?? string.Empty),
                        ChangeType.Full,
                        x.ChangedBy ?? string.Empty,
                        lastSentVersion);
                    lastSentVersion = x.Version;
                    return fullEvent;
                }
                else
                {
                    if (x.Updates.Count == 0)
                    {
                        logger.LogWarning("No updates in change item for stream {StreamId}, skipping DataChangedEvent generation. ChangeType: {ChangeType}, ChangedBy: {ChangedBy}",
                            stream.ClientId, x.ChangeType, x.ChangedBy);
                        return null;
                    }
                    var patch = x.Updates.ToJsonPatch(stream.Host.JsonSerializerOptions, stream.Reference as WorkspaceReference);
                    // 🚨 #1284, the fan-out half. A streaming cell rewrites its whole Text on every
                    // Sample(100 ms) tick, so a whole-value `replace` costs O(ticks x final length)
                    // PER SUBSCRIBER — the same quadratic the write path shed in #1414, once more for
                    // every viewer and every cross-silo mirror. Encoding the changed span against the
                    // text this subscription is KNOWN to hold (currentJson, the cache this method
                    // keeps in lockstep with the subscriber) makes it O(chunk).
                    //
                    // Only for a subscriber that asked (SubscribeRequest.AcceptsStringSplice). Every
                    // other one — every JS/Python client, every pod still on the previous image —
                    // gets exactly the bytes it gets today, because the alternative is a consumer
                    // that half-applies a frame in silence. See that property for the full argument.
                    if (acceptsStringSplice)
                        patch = PatchStringSplice.Compress(patch, currentJson.Value);
                    var patchJson = JsonSerializer.Serialize(patch, stream.Host.JsonSerializerOptions);
                    try
                    {
                        // Apply patch with correct RFC 6901 unescaping
                        // The json-everything library doesn't properly unescape ~1 -> / in property names
                        currentJson = ApplyPatchWithoutReturningPatch(
                            patchJson, currentJson.Value, stream.Host.JsonSerializerOptions);
                    }
                    catch (StaleStreamStateException stale)
                    {
                        // The cached JSON drifted from the authoritative entity store
                        // (concurrent updates whose Updates were computed against an older
                        // snapshot). Regenerate from the current value and emit a Full
                        // so every subscriber resyncs cleanly.
                        logger.LogWarning(stale,
                            "Stale JSON snapshot for stream {StreamId}; regenerating Full from current value.",
                            stream.ClientId);
                        currentJson = JsonSerializer.SerializeToElement(
                            x.Value, x.Value?.GetType() ?? typeof(object),
                            stream.Host.JsonSerializerOptions);
                        stream.Set(currentJson);
                        var resyncFull = (TChange?)Activator.CreateInstance(
                            typeof(TChange),
                            stream.ClientId,
                            x.Version,
                            new RawJson(currentJson.Value.ToString() ?? string.Empty),
                            ChangeType.Full,
                            x.ChangedBy ?? string.Empty,
                            lastSentVersion);
                        lastSentVersion = x.Version;
                        return resyncFull;
                    }
                    stream.Set(currentJson);
                    var patchEvent = (TChange?)Activator.CreateInstance
                    (
                        typeof(TChange),
                        stream.ClientId,
                        x.Version,
                        new RawJson(patchJson),
                        x.ChangeType,
                        x.ChangedBy ?? string.Empty,
                        lastSentVersion
                    );
                    lastSentVersion = x.Version;
                    return patchEvent;
                }


            });
    }





    /// <summary>
    /// Applies the stream's registered patch function to produce a typed change from a JSON patch.
    /// </summary>
    /// <typeparam name="TReduced">The reduced stream's state type.</typeparam>
    /// <param name="stream">The synchronization stream whose reduce manager supplies the patch function.</param>
    /// <param name="currentState">The current typed state of the stream.</param>
    /// <param name="currentJson">The current state serialized as JSON.</param>
    /// <param name="patch">The JSON patch to apply, or null for a full update.</param>
    /// <param name="changedBy">Identifier of the principal that made the change.</param>
    /// <returns>The resulting change item, or null when no patch function is registered — or when
    /// the stream has released its hub, which is the same "nothing to derive" answer.</returns>
    public static ChangeItem<TReduced>? ToChangeItem<TReduced>(
        this ISynchronizationStream<TReduced> stream,
        TReduced currentState,
        JsonElement currentJson,
        JsonPatch? patch,
        string changedBy)
    {
        try
        {
            return stream.ReduceManager.PatchFunction?.Invoke(stream, currentState, currentJson, patch, changedBy);
        }
        catch (HubDisposingException)
        {
            // 🚨 THE ONE GATEWAY into every patch reducer, so this is the one place that has to
            // translate their refusal (#3321 step 3). A reducer's signature is `… → ChangeItem<T>`:
            // it must return a change, so when the stream has RELEASED its hub — step 3 drops the
            // reference on disposal and on the hub's own death, which is what reclaims the leaked
            // `stream → dead hub → resolved state` graph — its only channel is
            // `RequireHub()`'s transient throw.
            //
            // This is NOT a swallow. `null` is this method's OWN modelled answer for "no change was
            // derived" (it is what a stream with no PatchFunction registered already returns), and
            // both callers handle it: SynchronizationStream.BuildChangeItem falls through to its
            // type-registry path, and UpdateStream falls back to deserializing the patched JSON
            // through Host.JsonSerializerOptions. Only THIS exception type is caught, by design —
            // anything else a reducer throws is a real fault and still propagates.
            //
            // Debug, not Warning: the window is a teardown race on a stream that is already gone,
            // it produces no user-visible effect (a dead stream's store is completed, so the change
            // had nowhere to land), and it can fan out across every reduced stream of one dying hub.
            LogPatchSkippedOnReleasedStream(stream);
            return null;
        }
    }

    /// <summary>
    /// Best-effort Debug line for the skip above.
    ///
    /// <para>🚨 Resolved through <see cref="GetLogger"/> rather than a bare
    /// <c>ServiceProvider.GetService&lt;ILoggerFactory&gt;()</c>, and that matters here more than
    /// anywhere else in this file: a stream whose hub was just released is very often one whose HOST
    /// is winding down too, and the DI container throws <c>ObjectDisposedException</c> from a closed scope. A
    /// raw resolution would turn a benign "no patch derived" into a fault raised BY THE DIAGNOSTIC,
    /// on the exact teardown path this code exists to make quiet. <c>GetLogger</c> already answers
    /// that with a <c>NullLogger</c> — losing the line is the correct price, and
    /// <c>SynchronizationStream.ResolveLogger</c> carries the same guard for the same reason.</para>
    /// </summary>
    private static void LogPatchSkippedOnReleasedStream(ISynchronizationStream stream)
        => GetLogger(stream.Host.ServiceProvider).LogDebug(
            "[SYNC_STREAM] Patch reduction skipped for {StreamId} ({Reference}) — the stream "
            + "released its hub before the reducer ran (#3321)", stream.StreamId, stream.Reference);


    /// <summary>
    /// Converts a JSON patch over a whole entity-store projection into per-entity
    /// <see cref="EntityUpdate"/>s, normalizing collection names through the optional type registry and
    /// capturing both the old and new value for each affected entity.
    /// </summary>
    /// <param name="current">The store projection before the patch (source of old values).</param>
    /// <param name="updated">The store projection after the patch (source of new values).</param>
    /// <param name="patch">The JSON patch describing the changes.</param>
    /// <param name="options">Serializer options used to decode pointer segments.</param>
    /// <param name="typeRegistry">Optional registry used to normalize raw collection names to their short form.</param>
    /// <returns>One distinct update per affected entity (deduplicated by id and collection).</returns>
    public static IReadOnlyCollection<EntityUpdate> ToEntityUpdates(
        this JsonElement current,
        JsonElement updated,
        JsonPatch patch,
        JsonSerializerOptions options,
        ITypeRegistry? typeRegistry = null)
        => patch.Operations.Select(p =>
            {
                // 🚨 DECODED segments (#6629): GetSegment is the RFC 6901-escaped text, and
                // JsonPointer.Create escapes again — an id containing '/' or '~' evaluated to
                // nothing and decoded to the wrong id.
                var id = p.Path.SegmentCount < 2 ? null : p.Path.GetSegment(1).Decode();
                var rawCollection = p.Path.GetSegment(0).Decode();

                // Normalize collection name using TypeRegistry to ensure consistency
                // This fixes the bug where JsonPatch paths contain full type names 
                // but CollectionsReference expects short names from TypeRegistry
                var collection = typeRegistry?.TryGetType(rawCollection, out var typeDefinition) == true
                    ? typeDefinition!.CollectionName
                    : rawCollection;

                var pointer = id == null ? JsonPointer.Create(collection) : JsonPointer.Create(collection, id);
                return new EntityUpdate(
                        collection,
                        id == null ? null! : JsonSerializer.Deserialize<object>(id, options)!,
                        pointer.Evaluate(updated)!
                    )
                { OldValue = pointer.Evaluate(current) };
            })
            .DistinctBy(x => new { Id = x.Id is JsonElement je ? je.GetRawText() : x.Id?.ToString(), x.Collection })
            .ToArray();

    internal static (JsonElement, JsonPatch) UpdateJsonElement<TChange>(this TChange request, JsonElement? currentJson, JsonSerializerOptions options) where TChange : JsonChange
    {
        if (request.ChangeType == ChangeType.Full)
        {
            return (JsonDocument.Parse(request.Change.Content).RootElement, null!);
        }

        if (currentJson is null)
            throw new InvalidOperationException("Current state is null, cannot patch.");

        // Apply patch operations manually with correct RFC 6901 unescaping
        // The json-everything library stores segments in escaped form and Apply uses
        // escaped property names, which is incorrect per RFC 6901
        return ApplyPatchWithCorrectUnescaping(request.Change.Content, currentJson.Value, options);
    }

    /// <summary>
    /// Applies the patch and hands back the parsed patch alongside the result, for the callers that
    /// forward it on.
    /// </summary>
    private static (JsonElement, JsonPatch) ApplyPatchWithCorrectUnescaping(
        string patchJson, JsonElement currentJson, JsonSerializerOptions options)
    {
        var (result, applied) = ApplyPatchCore(patchJson, currentJson, options, wantAppliedPatch: true);
        // Non-null by construction on this path — the core only returns null when the caller said it
        // does not want the patch, and the alternative to asserting that here is handing every caller
        // a nullable they would each have to reason about.
        return (result, applied!);
    }

    /// <summary>
    /// Applies the patch and returns ONLY the result — for the fan-out, which discards the patch.
    ///
    /// <para>🚨 A separate entry point rather than a flag returning <c>null!</c>: the parse is real,
    /// per-subscriber, per-frame work with no consumer on this path (issue #1284), but skipping it
    /// must not leave a null in a non-nullable tuple slot for the next caller to trip over. An empty
    /// <c>JsonPatch</c> would be worse than either — it reads as "a patch with no operations", so a
    /// future caller would get a silently wrong answer instead of a loud one.</para>
    /// </summary>
    private static JsonElement ApplyPatchWithoutReturningPatch(
        string patchJson, JsonElement currentJson, JsonSerializerOptions options)
        => ApplyPatchCore(patchJson, currentJson, options, wantAppliedPatch: false).Result;

    /// <param name="wantAppliedPatch">
    /// Whether the caller reads the patch. Re-parsing <paramref name="patchJson"/> for a caller that
    /// drops it is per-subscriber, per-frame work with no consumer — issue #1284. The already-built
    /// <c>fallbackPatch</c> branch below costs nothing either way and is returned regardless.
    /// </param>
    private static (JsonElement Result, JsonPatch? Applied) ApplyPatchCore(
        string patchJson, JsonElement currentJson, JsonSerializerOptions options,
        bool wantAppliedPatch)
    {
        using var doc = JsonDocument.Parse(patchJson);
        var currentNode = JsonSerializer.SerializeToNode(currentJson, options);
        var operations = new List<PatchOperation>();

        foreach (var opElement in doc.RootElement.EnumerateArray())
        {
            var op = opElement.GetProperty("op").GetString();
            var pathString = opElement.GetProperty("path").GetString()!;

            // Parse path segments with RFC 6901 unescaping
            var segments = ParsePathSegments(pathString);

            JsonNode? value = null;
            if (opElement.TryGetProperty("value", out var valueElement))
            {
                value = JsonSerializer.SerializeToNode(valueElement, options);
            }

            // Apply the operation manually with correct unescaping
            switch (op)
            {
                case "add":
                    ApplyAdd(currentNode!, segments, value);
                    break;
                case "replace":
                    ApplyReplace(currentNode!, segments, value);
                    break;
                case "remove":
                    ApplyRemove(currentNode!, segments);
                    break;
                case "splice":
                    ApplySplice(currentNode!, segments, value, pathString);
                    break;
                default:
                    // move/copy/test are never produced by ToJsonPatch, so this branch only ever
                    // sees a patch authored elsewhere. Defer them to MeshWeaver.Json's applier,
                    // which implements RFC 6902 (including correct ~0/~1 decoding) directly.
                    var parsedPath = JsonPointer.Parse(pathString);
                    var operation = op switch
                    {
                        // 🚨 Move/Copy take (FROM, PATH) — not (path, from).
                        "move" when opElement.TryGetProperty("from", out var fromEl) =>
                            PatchOperation.Move(JsonPointer.Parse(fromEl.GetString()!), parsedPath),
                        "copy" when opElement.TryGetProperty("from", out var fromEl) =>
                            PatchOperation.Copy(JsonPointer.Parse(fromEl.GetString()!), parsedPath),
                        "test" => PatchOperation.Test(parsedPath, value),
                        _ => throw new InvalidOperationException($"Unknown patch operation: {op}")
                    };
                    operations.Add(operation);
                    break;
            }
        }

        // If there were any fallback operations, apply them
        if (operations.Count > 0)
        {
            var fallbackPatch = new JsonPatch(operations);
            var result = fallbackPatch.Apply(currentNode);
            if (!result.IsSuccess)
                throw new InvalidOperationException(
                    $"Patch operation {result.Operation} failed: {result.Error}");
            // 🚨 result.Result — NOT `result`. Serializing the PatchResult itself would put
            // {"Result":…,"Error":…,"IsSuccess":…} into the stream's state.
            return (JsonSerializer.SerializeToElement(result.Result, options), fallbackPatch);
        }

        // Serialize back to JsonElement
        var resultElement = JsonSerializer.SerializeToElement(currentNode, options);
        // 🚨 Re-parsing patchJson into a JsonPatch is only worth doing for a caller that reads it —
        // issue #1284. This ran on the FAN-OUT path too, once per subscriber per frame, and the
        // comment beside it ("we don't use it on the receiving end") was describing the very caller
        // that discards it. For an un-negotiated subscriber the patch still carries whole values, so
        // the parse it threw away was O(document).
        return (resultElement, wantAppliedPatch
            ? JsonSerializer.Deserialize<JsonPatch>(patchJson, options)!
            : null);
    }

    private static string[] ParsePathSegments(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/")
            return Array.Empty<string>();

        // Split on / (first char is always /)
        var parts = path[1..].Split('/');
        var segments = new string[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            // RFC 6901 unescape: ~1 -> / and ~0 -> ~ (order matters)
            segments[i] = parts[i].Replace("~1", "/").Replace("~0", "~");
        }
        return segments;
    }

    private static void ApplyAdd(JsonNode root, string[] segments, JsonNode? value)
    {
        if (segments.Length == 0)
            throw new InvalidOperationException("Cannot add at root path");

        var parent = EnsureParentPath(root, segments);
        var key = segments[^1];

        if (parent is JsonObject obj)
            obj[key] = value;
        else if (parent is JsonArray arr)
        {
            if (key == "-") arr.Add(value);
            else if (int.TryParse(key, out var index))
            {
                if (index < 0 || index > arr.Count)
                    throw new StaleStreamStateException(
                        $"Stale patch: add at index {index} but array has {arr.Count} elements.");
                arr.Insert(index, value);
            }
        }
    }

    private static void ApplyReplace(JsonNode root, string[] segments, JsonNode? value)
    {
        if (segments.Length == 0)
            throw new InvalidOperationException("Cannot replace at root path");

        var parent = EnsureParentPath(root, segments);
        var key = segments[^1];

        if (parent is JsonObject obj)
            obj[key] = value;
        else if (parent is JsonArray arr && int.TryParse(key, out var index))
        {
            if (index < 0 || index >= arr.Count)
                throw new StaleStreamStateException(
                    $"Stale patch: replace at index {index} but array has {arr.Count} elements.");
            arr[index] = value;
        }
    }

    /// <summary>
    /// Folds a <c>splice</c> (see <see cref="OperationType.Splice"/>) onto a string leaf — but ONLY
    /// after the carried fingerprint proves the text already there is byte-identical to the text the
    /// producer diffed against. That is the identical rule the write path follows (#1414): a splice
    /// is never applied at an offset nothing vouched for, so the result is provably the same string
    /// a whole-value <c>replace</c> would have written.
    ///
    /// <para>On a mismatch the correct reaction is neither to splice blind nor to drop the frame,
    /// but to stop trusting the local snapshot: <see cref="StaleStreamStateException"/> is what
    /// <c>SynchronizationStream.UpdateStream</c> already answers with a fresh authoritative Full from
    /// the owner (storm-gated by <c>resyncInFlight</c> — one re-ask outstanding at a time, no timer, no
    /// retry loop). In normal operation it cannot fire: the frame chain resyncs on a LOST frame
    /// before any patch is applied, so producer and subscriber are in lockstep by construction. It
    /// exists so that when they are not, the divergence is repaired rather than written into the
    /// text.</para>
    /// </summary>
    private static void ApplySplice(JsonNode root, string[] segments, JsonNode? value, string pathString)
    {
        if (segments.Length == 0)
            throw new InvalidOperationException("Cannot splice at root path");
        if (!PatchStringSplice.TryDecodeOperation(value, out var delta, out var baseLength, out var fingerprint))
            throw new InvalidOperationException(
                $"Malformed splice operation at {pathString}: expected {{\"{PatchStringSplice.Marker}\":[start,removed,\"inserted\"],"
                + $"\"{PatchStringSplice.BaseMarker}\":[length,\"fingerprint\"]}}");

        var parent = EnsureParentPath(root, segments);
        var key = segments[^1];

        // Bounds are checked HERE, with the same StaleStreamStateException ApplyReplace/ApplyRemove
        // raise — not left to the indexer. A splice arrives off the wire, so an index past the end
        // is a stale-snapshot symptom like any other, and it has to reach the resync path rather
        // than escape as an ArgumentOutOfRangeException the caller does not catch.
        var index = -1;
        if (parent is JsonArray bounds)
        {
            if (!int.TryParse(key, out index) || index < 0 || index >= bounds.Count)
                throw new StaleStreamStateException(
                    $"Stale patch: splice at {pathString} addresses index {key} but the array has "
                    + $"{bounds.Count} elements.");
        }

        var live = parent switch
        {
            JsonObject obj => obj[key] as JsonValue,
            JsonArray arr => arr[index] as JsonValue,
            _ => null,
        };
        var current = live is not null && live.TryGetValue<string>(out var s) ? s : null;
        if (!PatchStringSplice.BaseMatches(current, baseLength, fingerprint))
            throw new StaleStreamStateException(
                $"Stale patch: splice at {pathString} was computed against a different base "
                + $"(expected length {baseLength}, local length {current?.Length ?? -1}).");

        var spliced = JsonValue.Create(delta.Apply(current));
        if (parent is JsonObject target)
            target[key] = spliced;
        else if (parent is JsonArray array)
            array[index] = spliced;
    }

    private static void ApplyRemove(JsonNode root, string[] segments)
    {
        if (segments.Length == 0)
            throw new InvalidOperationException("Cannot remove at root path");

        var parent = NavigateToParent(root, segments);
        if (parent is JsonObject obj)
            obj.Remove(segments[^1]);
        else if (parent is JsonArray arr && int.TryParse(segments[^1], out var index))
        {
            if (index < 0 || index >= arr.Count)
                throw new StaleStreamStateException(
                    $"Stale patch: remove at index {index} but array has {arr.Count} elements.");
            arr.RemoveAt(index);
        }
    }

    /// <summary>
    /// Navigates to the parent, creating intermediate JsonObject nodes if a primitive
    /// is encountered (e.g., replacing a string with an object tree).
    /// </summary>
    private static JsonNode? EnsureParentPath(JsonNode root, string[] segments)
    {
        JsonNode? current = root;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            var segment = segments[i];
            if (current is JsonObject obj)
            {
                var next = obj[segment];
                if (next is null or JsonValue)
                {
                    // Replace primitive/null with an empty object so we can navigate deeper
                    next = new JsonObject();
                    obj[segment] = next;
                }
                current = next;
            }
            else if (current is JsonArray arr && int.TryParse(segment, out var index))
            {
                // 🚨 Bounds belong HERE, not at the indexer. An INTERMEDIATE array segment that no
                // longer addresses an element (`/lines/7/text` against a two-element array) is a
                // stale-snapshot symptom exactly like a stale leaf index — but left to
                // JsonArray's indexer it escapes as ArgumentOutOfRangeException, which
                // SynchronizationStream.UpdateStream does NOT catch, so the divergence faults the
                // stream instead of taking the RequestFreshSnapshot route it is entitled to.
                // Shared by add / replace / splice, so all three recover the same way.
                if (index < 0 || index >= arr.Count)
                    throw new StaleStreamStateException(
                        $"Stale patch: segment '{segment}' addresses an element of a {arr.Count}-element array.");
                current = arr[index];
            }
            else
            {
                return null;
            }
        }
        return current;
    }

    private static JsonNode? NavigateToParent(JsonNode root, string[] segments)
    {
        JsonNode? current = root;
        // Navigate to parent (all segments except last)
        for (int i = 0; i < segments.Length - 1; i++)
        {
            var segment = segments[i];
            if (current is JsonObject obj)
            {
                current = obj[segment];
            }
            else if (current is JsonArray arr && int.TryParse(segment, out var index))
            {
                // Same rule as EnsureParentPath: a stale INTERMEDIATE index takes the resync
                // route, never an ArgumentOutOfRangeException the caller cannot recover from.
                if (index < 0 || index >= arr.Count)
                    throw new StaleStreamStateException(
                        $"Stale patch: segment '{segment}' addresses an element of a {arr.Count}-element array.");
                current = arr[index];
            }
            else
            {
                // Can't navigate through a primitive (string/number/null) —
                // the patch replaces a leaf with a deeper structure.
                // Return null so the caller can skip or handle gracefully.
                return null;
            }
        }
        return current;
    }
    /// <summary>
    /// Converts a JSON patch scoped to a single collection into per-entity <see cref="EntityUpdate"/>s,
    /// resolving each entity's old value from the supplied collection snapshot.
    /// </summary>
    /// <param name="current">The collection snapshot before the patch (source of old values).</param>
    /// <param name="reference">The reference identifying the collection being patched.</param>
    /// <param name="updated">The collection projection after the patch (source of new values).</param>
    /// <param name="patch">The JSON patch describing the changes.</param>
    /// <param name="options">Serializer options used to decode entity ids.</param>
    /// <returns>One distinct update per affected entity (deduplicated by id and collection).</returns>
    public static IReadOnlyCollection<EntityUpdate> ToEntityUpdates(
        this InstanceCollection current,
        CollectionReference reference,
        JsonElement updated,
        JsonPatch patch,
        JsonSerializerOptions options)
        => patch.Operations.Select(p =>
        {
            // DECODED (#6629): CreatePointerFromSegments escapes, so it must be handed the real id.
            var id = p.Path.SegmentCount == 0 ? string.Empty : p.Path.GetSegment(0).Decode();

            JsonPointer? pointer = id == string.Empty ? null : CreatePointerFromSegments(id);
            var idSegment = id == string.Empty ? null : JsonSerializer.Deserialize<object>(id, options)!;
            return new EntityUpdate(
                reference.Name,
                idSegment,
                pointer?.Evaluate(updated) ?? updated
            )
            { OldValue = idSegment == null ? current.Instances : current.Instances.GetValueOrDefault(idSegment) };
        })
        .DistinctBy(x => new { Id = x.Id is JsonElement je ? je.GetRawText() : x.Id?.ToString(), x.Collection })
        .ToArray();

    internal static (InstanceCollection, JsonPatch) UpdateJsonElement(this DataChangedEvent request, InstanceCollection current, JsonSerializerOptions options)
    {
        if (request.ChangeType == ChangeType.Full)
        {
            return (JsonDocument.Parse(request.Change.Content).RootElement.Deserialize<InstanceCollection>()!, null!);
        }

        if (current is null)
            throw new InvalidOperationException("Current state is null, cannot patch.");
        // Apply patch with correct RFC 6901 unescaping — the json-everything library's
        // Apply(JsonNode) doesn't properly unescape ~1 in property names
        var currentJson = JsonSerializer.SerializeToElement(current, typeof(InstanceCollection), options);
        var (updatedJson, patch) = ApplyPatchWithCorrectUnescaping(request.Change.Content, currentJson, options);
        var updated = updatedJson.Deserialize<InstanceCollection>(options);
        return (updated!, patch);
    }

    /// <summary>
    /// The fault a mirror raises when the owner did not apply its <see cref="DataChangeRequest"/>,
    /// logged at the level the cause deserves.
    ///
    /// <para>🚨 <b>A refusal the mesh decided is an answer, not a fault</b> (Doc/Architecture/DenialIsAnAnswer,
    /// MeshWeaver#9870). When the owner's access pipeline refuses the write it NACKs with
    /// <see cref="ErrorType.Unauthorized"/> / <see cref="ErrorType.Forbidden"/> and logs that refusal
    /// itself. Logging it again here as an Error with the stack trace turned one person editing a node
    /// they may only read into an instance-telemetry incident: 17 Error records in 4 ms on the public
    /// instance, one per queued change, all the same denial. The denial is logged as a Warning and raised
    /// as <see cref="UnauthorizedAccessException"/>, the kind views classify as a denial — the same mapping
    /// the stream's <c>StreamErrorEvent</c> handler applies to <see cref="ErrorType.Forbidden"/>. Every other
    /// fault keeps the Error and the wrapping it had.</para>
    /// </summary>
    internal static Exception ReportChangeRequestFault(ILogger logger, string streamId, Exception ex)
    {
        if (ex is DeliveryFailureException { Failure.ErrorType: ErrorType.Unauthorized or ErrorType.Forbidden } denied)
        {
            logger.LogWarning("Stream {streamId} DataChangeRequest refused by the owner: {Reason}",
                streamId, denied.Message);
            // The stack stays reachable for a debugging session without making the refusal an incident.
            logger.LogDebug(ex, "Stream {streamId} DataChangeRequest refusal detail", streamId);
            return new UnauthorizedAccessException(denied.Message, ex);
        }
        logger.LogError(ex, "Stream {streamId} DataChangeRequest failed", streamId);
        return new InvalidOperationException($"DataChangeRequest failed for stream {streamId}", ex);
    }

    /// <summary>
    /// Human-readable failure reason for a <see cref="DataChangeResponse"/> whose
    /// <see cref="ActivityLog.Status"/> is Failed. The change-application path logs the real
    /// error on a SUB-activity while the top-level status only rolls up — so this walks every
    /// (sub-)activity, joins their error messages AND appends each one's activity path
    /// (<c>{HubPath}/_activity/{Id}</c>) so the caller can open the persisted activity and
    /// inspect the full detail instead of seeing a bare "Unknown error".
    /// </summary>
    private static string DescribeFailure(ActivityLog? log)
    {
        if (log is null)
            return "Unknown error (no activity log)";
        var failures = log.SelfAndDescendants()
            .SelectMany(a => a.Messages
                .Where(m => m.LogLevel >= LogLevel.Error)
                .Select(m => string.IsNullOrEmpty(a.HubPath)
                    ? $"{m.Message} [activity {a.Id}]"
                    : $"{m.Message} [activity {a.HubPath}/_activity/{a.Id}]"))
            .ToList();
        return failures.Count > 0
            ? string.Join("; ", failures)
            : $"Failed with no error message (activity {log.Id}, status {log.Status})";
    }

    internal static IObservable<DataChangeRequest> ToDataChangeRequest<TStream>(
        this ISynchronizationStream<TStream> stream, Func<ChangeItem<TStream>, bool> predicate)
        => stream
            .Synchronize()
            .Where(predicate)
            .Select(x => x.Updates.ToDataChangeRequest(stream.ClientId, stream.Host));



    internal static DataChangeRequest ToDataChangeRequest(this IEnumerable<EntityUpdate> updates,
        string clientId, IMessageHub host)
    {
        var options = host.JsonSerializerOptions;
        var workspace = host.GetWorkspace();
        return updates
            .GroupBy(x => new { x.Collection, x.Id })
            .Aggregate(new DataChangeRequest() { ChangedBy = clientId }, (e, g) =>
            {
                var first = g.First().OldValue;
                var last = g.Last().Value;

                if (last == null && first == null)
                    return e;
                if (last == null)
                    return e.WithDeletions(first!);

                // 🚨 Minimal-bytes: when we have a base (OldValue), a string key, and a
                // matching type, ship a compact EntityDelta (the splice) instead of the
                // whole entity for big string-heavy content (markdown / html). Only take
                // the delta path when the PARTITION resolves the same way the owner will
                // (non-partitioned type, or a resolved partition) — otherwise the owner
                // would route the delta to the wrong stream and silently drop the update.
                // EntityDelta.TryCompute also gates on size + only when the delta is
                // smaller; any miss → fall through to the full whole-replace path.
                if (first is not null && g.Key.Id is string idStr && first.GetType() == last.GetType())
                {
                    var partitioned = workspace.DataContext.GetTypeSource(last.GetType()) as IPartitionedTypeSource;
                    var partition = partitioned?.GetPartition(last);
                    if ((partitioned is null || partition is not null)
                        && EntityDelta.TryCompute(g.Key.Collection, idStr, partition, first, last, options) is { } deltaUpdate)
                        return e.WithUpdates(deltaUpdate);
                }

                // Treat as update regardless of OldValue — OldValue may be null
                // when the change was deserialized from a remote stream (not serialized).
                return e.WithUpdates(last);
            });
    }

    internal static JsonPatch ToJsonPatch(this IEnumerable<EntityUpdate> updates,
        JsonSerializerOptions options,
        WorkspaceReference? streamReference)
    {
        return streamReference switch
        {
            CollectionReference collection => CreateCollectionPatch(collection, options, updates),
            WorkspaceReference<EntityStore> => CreateEntityStorePatch(options, updates),
            null => CreateEntityStorePatch(options, updates),
            // Single-object references (e.g. MeshNodeReference) — patch at root level
            _ => CreateSingleObjectPatch(options, updates)
        };
    }

    private static JsonPatch CreateCollectionPatch(
        CollectionReference collection,
        JsonSerializerOptions options,
        IEnumerable<EntityUpdate> updates)
    {
        var collectionName = collection.Name;
        return new JsonPatch(updates
            .Where(e => e.Collection == collectionName)
            .GroupBy(x => x.Id)
            .Aggregate(Enumerable.Empty<PatchOperation>(), (e, g) =>
            {
                var first = g.First().OldValue;
                var last = g.Last().Value;
                string[] pointerSegments = g.Key == null
                    ? []
                    :
                    [
                        JsonSerializer.Serialize(g.Key, options)
                    ];
                var parentPath = CreatePointerFromSegments(pointerSegments);
                if (last == null && first == null)
                    return e;
                if (first == null)
                    return e.Concat([PatchOperation.Add(parentPath, JsonSerializer.SerializeToNode(last, options))]);
                if (last == null)
                    return e.Concat([PatchOperation.Remove(parentPath)]);
                var patches = first.CreatePatch(last, options).Operations;
                patches = patches.Select(p =>
                {
                    var newPath = parentPath.Combine(p.Path);
                    return CreatePatchOperation(p, newPath);
                }).ToArray();
                return e.Concat(patches);
            }).ToArray());
    }

    private static JsonPatch CreateSingleObjectPatch(JsonSerializerOptions options, IEnumerable<EntityUpdate> updates)
    {
        // For single-object streams (e.g. MeshNodeReference), generate root-level patches
        // without collection/id path segments
        return new JsonPatch(updates
            .Aggregate(Enumerable.Empty<PatchOperation>(), (e, u) =>
            {
                var first = u.OldValue;
                var last = u.Value;
                if (last == null && first == null)
                    return e;
                if (first == null)
                    return e.Concat([PatchOperation.Add(JsonPointer.Empty, JsonSerializer.SerializeToNode(last, options))]);
                if (last == null)
                    return e.Concat([PatchOperation.Remove(JsonPointer.Empty)]);
                var patches = first.CreatePatch(last, options).Operations;
                return e.Concat(patches);
            }).ToArray());
    }

    private static JsonPointer CreatePointerFromSegments(params string[] pointerSegments)
    {
        // Manually build RFC 6901 pointer with proper escaping:
        // ~ → ~0, / → ~1 within each segment
        var escaped = string.Concat(pointerSegments.Select(s =>
            "/" + s.Replace("~", "~0").Replace("/", "~1")));
        return JsonPointer.Parse(escaped);
    }

    private static JsonPatch CreateEntityStorePatch(JsonSerializerOptions options, IEnumerable<EntityUpdate> updates)
    {
        return new JsonPatch(updates
            .GroupBy(x => new { x.Collection, x.Id })
            .Aggregate(Enumerable.Empty<PatchOperation>(), (e, g) =>
            {
                var first = g.First().OldValue;
                var last = g.Last().Value;

                string[] pointerSegments = g.Key.Id == null
                    ? [g.Key.Collection]
                    :
                    [
                        g.Key.Collection,
                        JsonSerializer.Serialize(g.Key.Id, options)
                    ];
                var parentPath = CreatePointerFromSegments(pointerSegments);
                if (last == null && first == null)
                    return e;
                if (first == null)
                    return e.Concat([PatchOperation.Add(parentPath, JsonSerializer.SerializeToNode(last, options))]);
                if (last == null)
                    return e.Concat([PatchOperation.Remove(parentPath)]);


                var patches = first.CreatePatch(last, options).Operations;

                patches = patches.Select(p =>
                {
                    var newPath = parentPath.Combine(p.Path);
                    return CreatePatchOperation(p, newPath);
                }).ToArray();

                return e.Concat(patches);
            }).ToArray());
    }


    private static PatchOperation CreatePatchOperation(PatchOperation original, JsonPointer newPath)
    {
        return original.Op switch
        {
            OperationType.Add => PatchOperation.Add(newPath, original.Value),
            OperationType.Remove => PatchOperation.Remove(newPath),
            OperationType.Replace => PatchOperation.Replace(newPath, original.Value),
            // 🚨 Move/Copy take (FROM, PATH). Only the TARGET is re-rooted under parentPath.
            OperationType.Move => PatchOperation.Move(original.From, newPath),
            OperationType.Copy => PatchOperation.Copy(original.From, newPath),
            OperationType.Test => PatchOperation.Test(newPath, original.Value),
            _ => throw new InvalidOperationException($"Unsupported operation: {original.Op}")
        };
    }
    /// <summary>
    /// Encodes a key into a JSON-pointer path segment by serializing it to its JSON representation.
    /// </summary>
    /// <param name="segment">The key to encode; a null key yields an empty segment.</param>
    /// <param name="options">Serializer options used to serialize the key.</param>
    /// <returns>The encoded pointer segment.</returns>
    public static string EncodePointerSegment(string? segment, JsonSerializerOptions options)
    {
        if (segment is null) return string.Empty;

        var ret = JsonSerializer.Serialize(segment, options);
        // RFC 6901: escape ~ as ~0 and / as ~1
        return ret;
    }
    /// <summary>
    /// Decodes a JSON-pointer path segment back into a key object, unescaping RFC 6901 sequences
    /// (<c>~0</c>, <c>~1</c>) and deserializing the JSON value.
    /// </summary>
    /// <param name="segment">The pointer segment to decode; a null segment yields null.</param>
    /// <param name="options">Serializer options used to deserialize the key.</param>
    /// <returns>The decoded key object, or null when the segment is null.</returns>
    public static object? DecodePointerSegment(string? segment, JsonSerializerOptions options)
    {
        if (segment is null) return null;
        // 🚨 RFC 6901 §4 unescaping is ~1→/ BEFORE ~0→~, and it must be a SINGLE pass: the
        // previous `Replace("~0","~").Replace("~1","/")` decoded "a~01b" (an id containing the
        // literal "~1") to "a/b" instead of "a~1b", because the first pass produced a "~1" the
        // second pass then consumed. JsonPointerSegment.Decode walks the string once.
        segment = JsonPointerSegment.Decode(segment);
        var ret = JsonSerializer.Deserialize<object>(segment, options);
        return ret;
    }

}
