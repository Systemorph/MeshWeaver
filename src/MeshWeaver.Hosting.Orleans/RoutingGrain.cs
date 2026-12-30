using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Messaging.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Concurrency;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Streams;
using Orleans.Streams.Core;
using Orleans.Streams.PubSub;

namespace MeshWeaver.Hosting.Orleans;

internal static class RoutingGrainTrace
{
    private static readonly bool Enabled =
        Environment.GetEnvironmentVariable("MESHWEAVER_MSG_TRACE") is "1" or "true" or "True";
    private static readonly string Path =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "meshweaver-msg-trace.log");
    private static readonly object Lock = new();

    public static void Write(string line)
    {
        if (!Enabled) return;
        try
        {
            lock (Lock)
                System.IO.File.AppendAllText(Path,
                    $"{DateTime.UtcNow:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch { /* tracing must never throw */ }
    }
}

[StatelessWorker(1)]
internal class RoutingGrain(
    IPathResolver pathResolver,
    MeshConfiguration meshConfig,
    IMessageHub meshHub,
    ILogger<RoutingGrain> logger) : Grain, IRoutingGrain
{
    // Mesh-scoped registry (issue #464, Defect 3). Resolved via meshHub.ServiceProvider so this
    // reads the SAME instance MessageHubGrain writes to. When a persistent activation-fault loop
    // exhausts DeliverToGrainWithRetry's transient retries, we surface the recorded activation
    // error (e.g. the compilation failure) instead of the raw Orleans "Rejecting now" text.
    private readonly GrainActivationFailureRegistry? activationFailures =
        meshHub.ServiceProvider.GetService<GrainActivationFailureRegistry>();

    // 🚨 Issue #1028. The mesh-scoped pool every route runs on — NEVER the activation thread.
    // See IoPoolNames.Routing for the prod evidence. Instance field: its lifetime is the mesh's.
    private readonly IIoPool routingPool =
        meshHub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Routing)
        ?? IoPool.Unbounded;

    // The silo's LOCAL route table — the same one the forward leg short-circuits on. PostFailure
    // consults it so a NACK to a co-hosted sender takes the route the forward message took, instead
    // of the Orleans stream that was this leg's only path (#1486). Resolved from the mesh hub's
    // provider, which is where the routing service singleton lives; null on a host that registered a
    // different IRoutingService, in which case the stream remains the only option — same as before.
    private readonly OrleansRoutingService? localRoutes =
        meshHub.ServiceProvider.GetService<IRoutingService>() as OrleansRoutingService;

    // 🚨 Issue #2638. The mesh-scoped gauge the SILO STOP holds on: every leg this grain dispatches
    // and every NACK it carries is tracked from dispatch to termination, and
    // RoutingQuiescenceSiloParticipant will not let the silo deactivate a grain until the count is
    // zero. Resolved from the mesh hub's provider like the failure registry, so grain and participant
    // read the SAME instance across this grain's own activations (a StatelessWorker is recycled; its
    // legs are not). Null on a host that did not register it — then nothing is held, as before.
    private readonly RoutingQuiescence? quiescence =
        meshHub.ServiceProvider.GetService<RoutingQuiescence>();

    // #7842: the member silos a refused reply's asker may live on — see ReportRefusedReplyToAsker.
    // Silo-only; null in a container without Orleans membership, where the asker is left untold.
    private readonly IClusterMembershipService? membership =
        meshHub.ServiceProvider.GetService<IClusterMembershipService>();

    // #7842: the per-silo carrier that reaches the asker by its silo (ISiloLocalDeliveryService).
    // Registered by ConfigureMeshWeaverServer; null elsewhere, where the asker is left untold.
    private readonly SiloLocalDeliveryClient? localDelivery =
        meshHub.ServiceProvider.GetService<SiloLocalDeliveryClient>();

    // 🚨 Issue #2897. The bound BOTH forward grain legs measure a delivery against before handing it
    // to Orleans. Read the LIVE option rather than a compiled-in constant: this is the number the
    // transport actually enforces, so a deployment that tuned MaxMessageBodySize is measured against
    // its own limit and never gets a false refusal. The constant is only the fallback for a host that
    // registered no messaging options at all, and it IS Orleans' default — the exact value the
    // incident reported. Instance field: its lifetime is this activation's.
    private readonly int grainBodyLimitBytes =
        meshHub.ServiceProvider.GetService<IOptions<SiloMessagingOptions>>()?.Value.MaxMessageBodySize
        ?? MessageSizeGuard.DefaultGrainTransportBodyBytes;

    /// <summary>
    /// Per-CHANNEL FIFO for the stream-routed branch, a channel being (destination, payload
    /// identity). Instance field — its lifetime is this activation's, and it holds an entry only
    /// while a channel has work in flight.
    /// See <see cref="OrderedRouteDispatcher"/> for why the order is a correctness requirement, and
    /// why the channel is not the destination alone (issue #5009).
    /// </summary>
    private readonly OrderedRouteDispatcher orderedDispatcher = new(
        meshHub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Routing)
        ?? IoPool.Unbounded,
        logger,
        // #7968: the ordered legs are owned by the silo's routing gauge like every other leg.
        meshHub.ServiceProvider.GetService<RoutingQuiescence>());

    /// <summary>
    /// Windows the KNOWN-dead-target refusal logging (issues #2426/#2546): the first refusal of an
    /// address earns the full Error line, repeats inside <see cref="DeadTargetRefusalLog.DefaultWindow"/>
    /// log at Debug and are counted into the next full line. Refusals, traces and NACKs are NOT
    /// windowed — see <see cref="DeadTargetRefusalLog"/> for the full argument (including why this
    /// is deliberately not a fast-refuse negative cache on the delivery path).
    /// </summary>
    private readonly DeadTargetRefusalLog refusalLog = new(DeadTargetRefusalLog.DefaultWindow);

    /// <summary>
    /// The same window for the two "the NACK itself is undeliverable" Error lines in
    /// <see cref="PostFailure"/>, keyed by the unreachable SENDER — the #2426 shadow population
    /// ("a NACK has no NACK of its own", 7,128 identical lines in 13 minutes per dead circuit).
    /// </summary>
    private readonly DeadTargetRefusalLog nackLog = new(DeadTargetRefusalLog.DefaultWindow);

    /// <summary>
    /// The same window again for <see cref="AnswerPodHubNotHere"/>'s refusal, keyed by the
    /// unreachable ADDRESS. Deliberately its OWN instance rather than a share of
    /// <see cref="refusalLog"/>: that one is cleared the moment a live stream subscriber is found,
    /// and a pod-hub refusal has nothing to do with stream subscribers.
    /// </summary>
    private readonly DeadTargetRefusalLog podHubRefusalLog = new(DeadTargetRefusalLog.DefaultWindow);

    /// <summary>
    /// Asks the member processes about an address that stays refused, so that the subscriptions of a
    /// stopped process end (#10443). Built on first use; null where there is no membership to ask.
    /// </summary>
    private UnservedAddressAudit? unservedAudit;

    /// <summary>
    /// Probes whether this process's DI container still resolves — the positive half of
    /// <see cref="IsScopeTeardown"/> (issue #2638). On a live container this is a cheap lookup of an
    /// already-materialised singleton with no side effects; once the host has disposed its root
    /// <c>LifetimeScope</c> it throws, which is the signal.
    ///
    /// <para>The probe IS <see cref="ScopeTeardown.IsServiceScopeDisposed"/> — one shape, one
    /// meaning, so a routing turn, a hub init, a permission fold and a layout error path all
    /// classify the same teardown the same way.</para>
    /// </summary>
    private bool IsServiceScopeDisposed() => meshHub.IsServiceScopeDisposed();

    /// <summary>
    /// Routes dispatched but not yet terminated — the back-pressure gauge (#1028). The slot is claimed
    /// at DISPATCH (for the stream branch, at ENQUEUE), so this mixes executing legs, legs queued
    /// behind another leg and legs waiting for a ThreadPool thread. It is a gauge; it is NOT evidence
    /// that any leg is stuck. <see cref="RoutingSaturationReport"/> reports it and carries the reasoning.
    /// </summary>
    private int inFlightRoutes;

    /// <summary>
    /// The back-pressure report for THIS activation — crossing, drain, and the one Critical a leg past
    /// its own bounds earns. Instance field: its latch and episode counter are this activation's
    /// (issue #1789 — a different activation id on a line means the grain was recycled).
    /// </summary>
    private RoutingSaturationReport SaturationReport
    {
        get
        {
            // Built on first use because it reads other instance fields (a field initializer cannot).
            // Published with a CAS, never a plain ??=: terminations run on pool threads, and two
            // instances would split the latch — a crossing on one and its drain on the other.
            var existing = Volatile.Read(ref saturationReport);
            if (existing is not null) return existing;
            Interlocked.CompareExchange(ref saturationReport, new RoutingSaturationReport(
                Guid.NewGuid().ToString("N")[..8],
                logger,
                orderedDispatcher.QueueSnapshot,
                quiescence is null ? null : quiescence.OldestInFlight,
                () => (routingPool.CurrentInFlight, routingPool.CurrentlyWaiting),
                oldestQueued: quiescence is null ? null : quiescence.OldestQueued), null);
            return saturationReport!;
        }
    }
    private RoutingSaturationReport? saturationReport;

    /// <summary>
    /// Terminal bound on ONE memory-stream post. The post's only await is a single Orleans grain
    /// call (<c>IMemoryStreamQueueGrain.Enqueue</c>) which Orleans already bounds at its 30 s
    /// <c>ResponseTimeout</c> — so this can only ever fire when the transport's own bound has
    /// ALREADY been exceeded, i.e. when the post is never going to complete. It exists so that
    /// case becomes a loud, NACK'd failure instead of a silent never-completing leg (the standing
    /// "an error must reach a graceful sink, never a silent hang" invariant); it is NOT a retry and
    /// NOT a queue bound.
    /// </summary>
    internal static readonly TimeSpan StreamPostTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Bound on path resolution, so a provider that never emits cannot park the delivery in
    /// silence — the timeout surfaces through the fault branch, which NACKs the sender.
    /// </summary>
    internal static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Bound on the "is anyone subscribed to this stream?" lookup (issue #1742). The lookup is one
    /// grain call to the stream's <c>PubSubRendezvousGrain</c>, which Orleans already bounds at its
    /// 30 s <c>ResponseTimeout</c>; this exists so a registry that never answers degrades to
    /// PUBLISHING ANYWAY rather than parking the delivery — see <see cref="HasLiveSubscriber"/>,
    /// which fails OPEN by construction.
    /// </summary>
    internal static readonly TimeSpan SubscriberProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 🚨 THE TURN DOES O(1) WORK AND RETURNS — issue #1028.
    ///
    /// <para><c>RoutingGrain</c> is <c>[StatelessWorker(1)]</c> and NON-reentrant: this silo has
    /// exactly ONE routing turn, and Orleans' request timeout does not apply INSIDE a turn. So any
    /// work performed here is work that every other message the silo needs to route waits on, with
    /// no bound of any kind. Prod (2026-08-07) had one <c>RouteMessage</c> turn executing
    /// for <c>06:00:22</c> behind <c>NonReentrancyQueueSize=541</c>; Orleans' diagnostics showed
    /// the work item itself still <c>Running</c> (<c>Total processed</c> frozen), i.e.
    /// <c>RouteMessage</c> had never even RETURNED — it was blocked in its own synchronous body,
    /// which is why nothing timed it out.</para>
    ///
    /// <para>The cure is structural, not a timeout on the turn (you cannot abandon a synchronously
    /// blocked thread): this method only captures the activation-bound handles it needs and hands
    /// the delivery to <see cref="routingPool"/>. Path resolution, the memory-stream post, the
    /// per-node grain hand-off and the DeliveryFailure NACK all run OFF the turn, so a delivery
    /// leg that never terminates costs one pool slot and cannot stop the silo's routing.</para>
    ///
    /// <para>The returned value is unchanged: <c>Forwarded</c> immediately. It always was — even
    /// the old stream branch returned <c>Forwarded</c> whether the post succeeded or faulted — so
    /// no caller-visible contract moves. A delivery's real success/failure is surfaced through the
    /// standard response / <see cref="DeliveryFailure"/> path on the sender's hub.</para>
    /// </summary>
    public Task<IMessageDelivery> RouteMessage(IMessageDelivery delivery)
    {
        var address = GetHostAddress(delivery.Target!);
        var addressPath = address.ToString();

        logger.LogDebug("[ROUTE] RouteMessage: {MessageType} → {Address}",
            delivery.Message.GetType().Name, addressPath);
        RoutingGrainTrace.Write($"RoutingGrain.RouteMessage ENTER target={delivery.Target} hostAddr={address} type={address.Type} msg={delivery.Message?.GetType().Name} id={delivery.Id}");

        // 🚨 Pre-capture grain services on the activation thread. `ServiceProvider` /
        // `this.GrainFactory` are activation-bound accessors and throw "Activation access
        // violation" off the turn; the IStreamProvider and IGrainFactory references they return
        // are themselves thread-safe. Both are pure lookups — O(1), no I/O, no foreign code.
        //
        // 🚨 The memory stream is OPTIONAL (#4802): a multi-silo host registers none, because a
        // RAM-resident queue grain is a carrier that dies with whichever silo hosts it. Only a
        // single-process host (the Monolith, the in-process test clusters) still registers it, and
        // only a hub DECLARED client-hosted still needs it. Null here means "this host has no
        // stream", and every leg below answers that without touching one.
        var streamProvider = ServiceProvider.GetKeyedService<IStreamProvider>(StreamProviders.Memory);
        var grainFactory = GrainFactory;

        // 🚨 THE TURN'S WORK ENDS HERE. The Build*Route helpers only COMPOSE a cold observable;
        // every side effect runs when the routing pool subscribes it, on a ThreadPool thread.
        //
        // 🚨 …but for a STREAM-ROUTED destination the order in which those legs are subscribed
        // is part of the contract, so that branch is drained through a per-destination FIFO
        // (see OrderedRouteDispatcher for why a delta protocol cannot tolerate reordering).
        // The branch decision is a pure set lookup — O(1), safe on the turn — and is made HERE
        // precisely because the turn is the last point at which the send order is authoritative.
        if (meshConfig.StreamRoutedAddressTypes.Contains(address.Type))
        {
            // 🚨 The slot is claimed HERE but the crossing is REPORTED AFTER the enqueue below —
            // see the report call at the end of this branch for why the order is load-bearing.
            var inFlight = Interlocked.Increment(ref inFlightRoutes);
            // 🚨 THE ORDERED CHANNEL IS (destination, payload identity) — issue #5009. A
            // stream-routed address is a MULTIPLEXER: the node-stream cache hub fronts one
            // sync/{streamId} sub-hub per observed node, so keying the FIFO on the address alone
            // serialised a whole process's data-sync traffic into ONE lane with ONE in-flight grain
            // call, and 62 of 64 in-flight legs stacked behind one cache/… address in prod. The
            // ordering invariant the FIFO protects is per MIRROR, i.e. per stream, and
            // DeliveryIdentity reads exactly that off the ENVELOPE — one dictionary lookup of a
            // string that MessageDelivery.Package already stamped, no payload cast, nothing parsed.
            // Null (no identity) keeps the destination-wide channel, i.e. today's behaviour.
            var orderingKey = DeliveryIdentity.Read(delivery);
            // Claimed at ENQUEUE like the in-flight slot — a leg queued behind another leg is work
            // this silo has accepted and must let land before it stops (#2638). Labelled so the
            // shutdown residual can NAME it if it never lands (#2833).
            //
            // 🚨 QUEUED, not dispatched (#5703): the leg may wait behind every earlier leg of its channel,
            // so its dispatch is stamped when the drain hands it to the pool — a queue wait must never
            // read as a leaked slot.
            var slot = quiescence?.TrackQueued($"stream-routed → {addressPath} (delivery {delivery.Id})");
            orderedDispatcher.Enqueue(
                addressPath,
                orderingKey,
                BuildPodHubRoute(delivery, address, addressPath, streamProvider, grainFactory),
                () => slot?.MarkDispatched(),
                () =>
                {
                    SaturationReport.OnTerminated(Interlocked.Decrement(ref inFlightRoutes));
                    slot?.Dispose();
                });
            // 🚨 REPORTED AFTER THE ENQUEUE. The report prints the crossing's shape from
            // orderedDispatcher.QueueSnapshot(), and the snapshot can only see legs that are ALREADY
            // queued: reporting before the Enqueue above would sample a depth (and a deepest
            // channel) that excludes the very leg that is crossing.
            SaturationReport.OnDispatched(inFlight, addressPath);
        }
        else
            Dispatch(BuildGrainRoute(delivery, address, addressPath, streamProvider, grainFactory),
                addressPath, delivery.Id);

        // 🚨 THE ACKNOWLEDGEMENT CARRIES THE VERDICT, NOT THE BODY — issue #3045.
        //
        // Orleans copies a grain call's RESULT with the same JsonCodec it copies the arguments with,
        // so echoing the delivery back made an n-byte payload cost n bytes outbound AND n bytes
        // inbound on every hop, to deliver a state word. The one caller,
        // OrleansRoutingService.DispatchObservable, reads State, SenderWasNacked and
        // GetFailureMessage() — never Message. On 2026-09-02 the return half is the half that failed
        // (PooledResponseCopier → JsonCodec.DeepCopy → OutOfMemoryException inside
        // InsideRuntimeClient.SafeSendResponse): the callee could not send its own answer. See
        // DeliveryPayloadBounds.WithoutEchoedPayload for why this is unconditional.
        return Task.FromResult(
            DeliveryPayloadBounds.WithoutEchoedPayload(delivery).Forwarded(address));
    }

    /// <summary>
    /// Hands one composed route to the routing pool and returns. <see cref="IIoPool.SubscribeThroughPool{T}"/>
    /// runs the SUBSCRIBE — the synchronous prologue that wedged prod — on a ThreadPool thread,
    /// gated and drainable, so it is tracked at teardown and can never execute on the turn.
    /// </summary>
    private void Dispatch(IObservable<Unit> route, string addressPath, string deliveryId)
    {
        SaturationReport.OnDispatched(Interlocked.Increment(ref inFlightRoutes), addressPath);
        var slot = quiescence?.Track($"dispatch → {addressPath} (delivery {deliveryId})");
        // #7968: OWNED by the silo's routing gauge, so the `.Finally` below runs when the leg lands OR
        // when its owner disposes it before the pool drains — never because the pool's cancel
        // completed it on the pool's own thread (which it no longer does).
        // An owner already releasing refuses the leg: no routing work starts, and Observable.Empty
        // runs the bookkeeping below at once.
        var leg = new SingleAssignmentDisposable();
        var owned = quiescence?.Own(leg);
        var refused = quiescence is not null && owned is null;
        leg.Disposable = (refused ? Observable.Empty<Unit>() : routingPool.SubscribeThroughPool(route))
            .Finally(() =>
            {
                SaturationReport.OnTerminated(Interlocked.Decrement(ref inFlightRoutes));
                slot?.Dispose();
                owned?.Dispose();
            })
            .Subscribe(
                _ => { },
                ex => logger.LogError(ex,
                    "[ROUTE] Route dispatch faulted for {Address} ({DeliveryId})", addressPath, deliveryId));
    }

    /// <summary>
    /// Composes (does NOT run) the route to a POD-PROCESS hub: a directed grain call to the silo
    /// that owns the address, falling back to the memory-stream publish when no silo claims it.
    ///
    /// <para>🚨 <b>This is the transport swap of issue #1742.</b> Every other cross-process leg in
    /// the mesh is a grain call — retried, NACK'd, and heard about when it fails. This one was a
    /// stream publish, and <b>a stream publish to nobody SUCCEEDS</b>: the reply is discarded, the
    /// requester spends its full budget on silence, and nothing anywhere logs a thing. A directed
    /// call has an OUTCOME, which is the entire point.</para>
    ///
    /// <para>🚨 <b>The stream fallback is taken by DECLARATION, never because the grain answered
    /// "not here"</b> — <c>Doc/Architecture/DurableStreamsViaMeshNodes</c>, release N+2 of the roll
    /// plan. <see cref="PodHubNotHereException"/> means "no silo serves this address through the
    /// grain transport", and that has two very different causes which the exception cannot tell
    /// apart:</para>
    /// <list type="bullet">
    ///   <item>the owner is an Orleans CLIENT process, which cannot host a grain at all. For those
    ///     hubs the stream is not a legacy path, it is the only path — and that is now
    ///     <see cref="MeshConfiguration.ClientHostedAddressTypes">declared</see> by the host that
    ///     knows it (the Orleans test rig declares the built-in stream-routed types; production
    ///     declares nothing);</item>
    ///   <item>the owner is a SILO whose claim has not landed yet — the overlap window of a rolling
    ///     deploy, and the window in which not having a fallback stranded 39 addresses (#1770).</item>
    /// </list>
    /// <para>Publishing on the second reading is what kept #2320 / #2322 / #2406 reachable: a
    /// publish into a stream with no live subscriber SUCCEEDS and discards (the subscriber probe
    /// narrows this but fails open by design), and a publish into a stream whose queue grain is
    /// wedged or whose producer never registered stalls for 30–60 s. So that reading now gets a
    /// fast TRANSIENT NACK instead — see <see cref="AnswerPodHubNotHere"/> — and the overlap window
    /// is covered by the sender's own recovery plus the owner's now-indefinite claim
    /// (<c>OrleansRoutingService.AttachPodHub</c>), not by a publish that succeeds and discards.</para>
    ///
    /// <para>🚨 <b>Issue #2299: a TRANSIENT rejection used to be treated exactly like a terminal
    /// one.</b> Prod evidence names two distinct transports-level rejections for the same underlying
    /// condition — "the pod hub you were routed to did not answer" — that Orleans itself marks
    /// retryable: a <c>ConnectionFailedException</c> wrapped in <c>OrleansMessageRejectionException</c>
    /// ("…will retry after Nms", i.e. Orleans' own transport considered it transient), and a
    /// <c>Forwarding failed: … "DeactivateOnIdle was called." … Rejecting now</c> — the SAME shape
    /// <see cref="BuildGrainRoute"/> already retries via <see cref="DeliverToGrainWithRetry"/> for a
    /// per-node hub. This leg had no analogous retry at all: the FIRST attempt's failure — unless it
    /// was specifically <see cref="PodHubNotHereException"/> — went straight to
    /// <c>TerminalCallFailure</c>. Now the delivery call itself goes through
    /// <see cref="DeliverToGrainObservable"/>, the SAME transient-retry-with-fresh-resolve primitive
    /// <see cref="BuildGrainRoute"/> uses: each retry re-invokes <c>GetGrain&lt;IPodHubGrain&gt;</c>,
    /// so a blip that heals (the connection reconnects, or the mid-<c>DeactivateOnIdle</c> activation
    /// finishes tearing down) is served on a later attempt instead of dead-ending the message.</para>
    ///
    /// <para><b>Retrying here does not fight the "no deactivating silo activates a grain" invariant
    /// (PR #2270) — it relies on it.</b> <see cref="RoutingGrain"/>'s grain calls are deliberately
    /// left UNGATED because they are the DRAIN: a message already accepted for routing must still
    /// land, and it is Orleans' OWN placement — <c>Catalog.GetOrCreateActivation</c>,
    /// <c>PlacementService.GetCompatibleSilos</c> — that refuses to place a NEW activation on a silo
    /// that has left the ACTIVE set, retry or no retry. So a retry here can only ever land a fresh
    /// activation on a silo Orleans itself still considers healthy; it never coerces one onto a silo
    /// that is stopping.</para>
    ///
    /// <para><b><see cref="PodHubNotHereException"/> is still never retried at this layer</b> — it is
    /// not in <see cref="IsTransientFailure"/>'s classification, so
    /// <see cref="DeliverToGrainObservable"/>'s <c>RetryWhen</c> rethrows it on the FIRST attempt,
    /// exactly as before. Retrying it here would fight <see cref="IPodHubGrain.Deliver"/>'s own
    /// documented contract: with <c>[PreferLocalPlacement]</c> a retry would just place the next
    /// attempt on the CALLER again, and the loop would never converge — that bounded bounce-and-give-up
    /// already lives in <c>OrleansRoutingService.AttachPodHub</c>'s claim retry, one layer up.</para>
    /// </summary>
    private IObservable<Unit> BuildPodHubRoute(
        IMessageDelivery delivery,
        Address address,
        string addressPath,
        IStreamProvider? streamProvider,
        IGrainFactory grainFactory)
    {
        void PostFailureToSender(string failureMessage, ErrorType errorType) =>
            PostFailure(delivery, address, streamProvider, grainFactory, failureMessage, errorType);

        // The three-argument form, so the ROUTER's authoritative "no silo serves this hub" stamp
        // travels with the verdict — see AnswerPodHubNotHere.
        void PostVerdictToSender(string failureMessage, ErrorType errorType, bool targetUnserved) =>
            PostFailure(delivery, address, streamProvider, grainFactory, failureMessage, errorType,
                targetUnserved: targetUnserved);

        // 🚨 Issue #2897 — the pod-hub leg is a grain call too, and carries the SAME delivery, so it
        // meets the same frame bound. Guarding only the IMessageHubGrain leg would leave the
        // stream-routed half of the forward traffic on the unguarded path.
        var oversized = RefuseOversizedGrainDispatch(
            delivery, addressPath, addressPath, PostFailureToSender, logger, grainBodyLimitBytes);
        if (oversized is not null)
            return oversized;

        return DeliverToGrainObservable(
                () => grainFactory.GetGrain<IPodHubGrain>(addressPath).Deliver(delivery),
                addressPath, delivery.Id, logger)
            .Select(_ =>
            {
                RoutingGrainTrace.Write($"RoutingGrain.RouteMessage POD_HUB_OK addr={addressPath} id={delivery.Id}");
                Volatile.Read(ref unservedAudit)?.Served(addressPath);
                return Unit.Default;
            })
            .Do(_ => { }, ex =>
            {
                if (IsPodHubNotHere(ex) && !WasReleased(ex)
                                        && !meshConfig.ClientHostedAddressTypes.Contains(address.Type))
                    AuditUnservedAddress(delivery, address, addressPath, streamProvider, grainFactory);
            })
            .Catch<Unit, Exception>(ex => IsPodHubNotHere(ex)
                ? AnswerPodHubNotHere(
                    delivery, addressPath, address.Type, meshConfig,
                    FallBackToStream, PostVerdictToSender, logger, podHubRefusalLog,
                    RespondingSilo(ex), WasReleased(ex), RespondingPod(ex),
                    refusal => ReportRefusedReplyToAsker(delivery, refusal))
                // A REAL failure of the call, transient retries exhausted (or a non-transient
                // fault) — the owning silo threw, went away mid-call, or the placement could not
                // be made. This is the whole gain over a publish: it is OBSERVABLE, so it becomes
                // a terminal answer for the sender instead of silence.
                : TerminalCallFailure(ex))
            // Composition-time faults must ALSO reach the sender — see BuildGrainRoute's trailing
            // Catch for the full rationale (the classic one: GetStream NRE'ing out of
            // PersistentStreamProvider.IsRewindable while the stream provider is still starting).
            .Catch<Unit, Exception>(ex =>
            {
                RoutingGrainTrace.Write($"RoutingGrain.RouteMessage ROUTE_FAULT id={delivery.Id} addr={addressPath} ex={ex.Message}");
                logger.LogError(ex, "[ROUTE] Routing {Address} failed before the delivery could be attempted", addressPath);
                PostFailureToSender($"Routing to '{addressPath}' failed: {ex.Message}", ErrorType.Failed);
                return Observable.Return(Unit.Default);
            });

        IObservable<Unit> FallBackToStream()
        {
            RoutingGrainTrace.Write($"RoutingGrain.RouteMessage POD_HUB_NOT_HERE addr={addressPath} id={delivery.Id}");
            // 🚨 Reached ONLY for an address type DECLARED client-hosted. Kept at Information at
            // its original level and cost: production declares no such type, so in the fleet this
            // line cannot be emitted at all — and if one is ever declared, this is the line that
            // says a stream publish (which succeeds and discards when nobody is subscribed) is
            // still carrying traffic. It no longer measures a roll window; that job moved to the
            // owner-side "Pod-hub claim … did not land" Warning.
            logger.LogInformation(
                "[ROUTE] Pod-hub grain for {Address} is not attached — falling back to the stream publish, "
                + "because this address type is DECLARED client-hosted and an Orleans client cannot host "
                + "a grain. No other condition reaches this line.",
                addressPath);
            if (streamProvider is null)
                return RefuseClientHostedWithoutStream(delivery, addressPath, PostFailureToSender, logger);
            return BuildStreamRoute(delivery, address, addressPath, streamProvider, grainFactory);
        }

        // A one-line delegation ON PURPOSE — the whole decision lives in the tested function, so
        // the classifier this leg uses and the level it logs at cannot be changed without a fact
        // going red. See AnswerPodHubCallFailure.
        IObservable<Unit> TerminalCallFailure(Exception ex) =>
            AnswerPodHubCallFailure(
                ex, addressPath, delivery, PostFailureToSender, IsServiceScopeDisposed, logger);
    }

    /// <summary>
    /// What a <see cref="PodHubNotHereException"/> means for THIS address type — the whole of
    /// release N+2 in <c>Doc/Architecture/DurableStreamsViaMeshNodes</c>, in one decision.
    ///
    /// <list type="number">
    ///   <item><b>Declared client-hosted</b> (<see cref="MeshConfiguration.ClientHostedAddressTypes"/>)
    ///     → <paramref name="fallBackToStream"/>. The owner is a process that cannot host a grain,
    ///     so the stream is not a fallback, it is the only transport there is. Nothing in production
    ///     declares one; the Orleans test rig declares the built-in stream-routed types, because it
    ///     hosts a hub of each on its cluster client.</item>
    ///   <item><b>Anything else</b> → a TRANSIENT NACK, right here, in one hop. No silo currently
    ///     serves that hub; the sender is told so inside the directed call's own budget instead of
    ///     the stream's, and its own recovery runs.</item>
    /// </list>
    ///
    /// <para>🚨 <b><see cref="ErrorType.ShuttingDown"/>, never the terminal
    /// <see cref="ErrorType.Failed"/> and never <see cref="ErrorType.NotFound"/>.</b> The consumers
    /// with recovery machinery of their own — <c>SynchronizationStream</c>'s resubscribe latch,
    /// <c>MeshNodeStreamCache.IsTransientOwnerFailure</c> — RIDE OUT <c>ShuttingDown</c> and TEAR
    /// DOWN on a terminal verdict, and "no silo serves this hub right now" is a lifecycle
    /// transition by construction: it is the rolling deploy's overlap window, and the owner's claim
    /// (<c>OrleansRoutingService.AttachPodHub</c>) keeps retrying until it lands. That pairing is
    /// what makes this safe WITHOUT the stream publish: the answer is a NACK the caller retries,
    /// not a publish that succeeds and discards.</para>
    ///
    /// <para>🚨 <b>Stamped <see cref="DeliveryFailure.TargetUnserved"/> — the same authoritative
    /// shape <see cref="RefuseNoSubscriber"/> produces</b>, because it is the same statement made by
    /// the same authority: the ROUTER asked the cluster (here Orleans' grain directory, there the
    /// stream subscription registry) and was told nobody serves that address. 🚨 That stamp is the
    /// OWNER-side eviction gate (<c>DataExtensions.HandleTargetUnservedFailure</c>, #2426/#2546),
    /// which is why it had to be re-gated on the stamp ALONE in the same change: it used to also
    /// require <see cref="ErrorType.NotFound"/>, so leaving that in place would have made this
    /// verdict inert and re-opened the fan-out-to-a-corpse leak for every dead circuit. The two
    /// halves are complementary: the SUBSCRIBER rides the transient verdict out and re-asks, while
    /// the OWNER drops the server-side stream it can no longer push to.</para>
    ///
    /// <para>Windowed like <see cref="RefuseNoSubscriber"/>: the first refusal of an address in the
    /// window earns the full <c>Warning</c> line, repeats log at <c>Debug</c> and are counted into
    /// the next full one. Warning rather than Error because the verdict is transient by
    /// construction; every delivery is still refused and still NACKed, window or no window.</para>
    /// </summary>
    /// <param name="delivery">The delivery the pod-hub grain refused.</param>
    /// <param name="addressPath">The destination address, as a path.</param>
    /// <param name="addressType">The destination's address TYPE — the key the declaration is on.</param>
    /// <param name="meshConfig">The mesh configuration carrying the declarations.</param>
    /// <param name="fallBackToStream">The stream leg, invoked ONLY for a declared client-hosted type.</param>
    /// <param name="postFailureToSender">Message, error type, and the <c>TargetUnserved</c> stamp.</param>
    /// <param name="logger">Logger for the refusal line.</param>
    /// <param name="refusalLog">Window for the full line; null logs every refusal in full.</param>
    /// <param name="respondingSilo">
    /// The silo whose activation answered — see <see cref="RespondingSilo"/> for why this is on the
    /// line at all. Null on a peer that predates the field.
    /// </param>
    /// <param name="released">
    /// True when the activation that answered is the owner's RELEASE tombstone
    /// (<see cref="PodHubNotHereException.Released"/>): the registration that claimed the address
    /// was disposed. That is the one case where "nobody serves this hub" is not a lifecycle
    /// transition but a fact, and the verdict is TERMINAL — <see cref="ErrorType.NotFound"/> beside
    /// the stamp, the shape <c>DataExtensions.HandleTargetUnservedFailure</c> evicts on. The transient
    /// shape is unchanged for every other refusal, so the #2756 ride-out is untouched.
    /// </param>
    /// <param name="respondingPod">
    /// The POD the answering activation is on (<see cref="RespondingPod"/>), named on the line beside
    /// <paramref name="respondingSilo"/> so a reader can tell the owner's own pod from another (#7842).
    /// Null on a peer that predates the field.
    /// </param>
    /// <param name="reportRefusedReplyToAsker">
    /// Tells the hub that is WAITING for a refused reply — the reply's target, which asked the
    /// original request — that its answer is lost, with the refusal as the reason (#7842). Invoked
    /// ONLY for the transient refusal of a correlated reply (<see cref="IsAwaitedReply"/>): the
    /// <paramref name="postFailureToSender"/> NACK reaches the REPLIER, which has nothing to retry,
    /// and without this the asker waited out its whole request budget in silence. Never for a
    /// released address — its owner said goodbye, so nobody is waiting. Null leaves the asker
    /// untold, the shape before #7842.
    /// </param>
    internal static IObservable<Unit> AnswerPodHubNotHere(
        IMessageDelivery delivery,
        string addressPath,
        string addressType,
        MeshConfiguration meshConfig,
        Func<IObservable<Unit>> fallBackToStream,
        Action<string, ErrorType, bool> postFailureToSender,
        ILogger logger,
        DeadTargetRefusalLog? refusalLog = null,
        string? respondingSilo = null,
        bool released = false,
        string? respondingPod = null,
        Action<string>? reportRefusedReplyToAsker = null)
    {
        var answeredBy = DescribeResponder(respondingSilo, respondingPod);
        if (meshConfig.ClientHostedAddressTypes.Contains(addressType))
            return fallBackToStream();

        if (released)
        {
            // 🚨 THE TERMINAL VERDICT. The owner released this address — Detach ran because the
            // registration was disposed (a closed Blazor circuit, a torn-down hosted hub) — and the
            // tombstone it left behind is what answered. Nothing will re-claim it: a closed circuit
            // id is never reused, and a hub that comes back claims afresh through Attach. So this is
            // NOT "come back and re-ask": it is NotFound + TargetUnserved, the exact shape the
            // owner-side client-subscription eviction (#2426/#2546) acts on — and the shape the
            // transient refusal below can never be, because #2756 guards eviction against
            // ShuttingDown. Before this branch existed every dead circuit was answered below, the
            // eviction never fired, and the owner fanned out to the corpse until the stream's idle
            // release (memex 2026-09-03: 46 minutes, 300–1,169 refusals/min, zero evictions).
            var releasedReason =
                $"Directed delivery to pod hub '{addressPath}' was refused: its OWNER RELEASED the "
                + "address (the registration that claimed it was disposed — a closed circuit, a "
                + "torn-down hub). Nobody will claim it again, so this is a TERMINAL verdict: the "
                + "sender's owner-side client-subscription eviction drops the server-side stream it "
                + "was still fanning out to, instead of pushing to the corpse until idle release. The "
                + $"tombstone that answered is on {answeredBy}.";
            var suppressed = 0;
            if (refusalLog is null || refusalLog.ShouldReport(addressPath, out suppressed))
                logger.LogWarning(
                    "[ROUTE] {Reason} Message {MessageType} ({DeliveryId}) from {Sender} was NOT posted; "
                    + "surfacing a TERMINAL DeliveryFailure (NotFound, TargetUnserved) to the sender. "
                    + "{Suppressed} earlier refusal(s) of this address since the last such line were "
                    + "logged at Debug.",
                    releasedReason, DescribeType(delivery), delivery.Id,
                    delivery.Sender, suppressed);
            else
                logger.LogDebug(
                    "[ROUTE] {Reason} Message {MessageType} ({DeliveryId}) from {Sender} was NOT posted; "
                    + "refusal windowed (see the Warning line for this address). Surfacing a TERMINAL "
                    + "DeliveryFailure to the sender.",
                    releasedReason, DescribeType(delivery), delivery.Id,
                    delivery.Sender);
            RoutingGrainTrace.Write(
                $"RoutingGrain.RouteMessage POD_HUB_RELEASED_REFUSED addr={addressPath} id={delivery.Id} sender={delivery.Sender}");
            postFailureToSender(releasedReason, ErrorType.NotFound, true);
            return Observable.Return(Unit.Default);
        }

        var reason =
            $"Directed delivery to pod hub '{addressPath}' was refused: no silo in this cluster is "
            + "currently serving that hub. Transient — the owner claims its address for as long as it "
            + "is registered, and re-asserts that claim on every cluster membership change, so a retry "
            + $"is the correct response. The activation that answered is on {answeredBy}; when that "
            + "is THIS router's own silo, the grain directory holds no entry for the address at all and "
            + "prefer-local placed a throw-away activation here (#2938).";
        var suppressedSincePriorReport = 0;
        if (refusalLog is null || refusalLog.ShouldReport(addressPath, out suppressedSincePriorReport))
            logger.LogWarning(
                "[ROUTE] {Reason} Message {MessageType} ({DeliveryId}) from {Sender} was NOT posted to the "
                + "Orleans stream — a publish to a subscriber-less stream succeeds and discards, and a "
                + "publish into a wedged queue grain stalls for the sender's whole budget (#2320/#2322/"
                + "#2406). Surfacing a transient DeliveryFailure to the sender instead. {Suppressed} "
                + "earlier refusal(s) of this address since the last such line were logged at Debug.",
                reason, DescribeType(delivery), delivery.Id, delivery.Sender,
                suppressedSincePriorReport);
        else
            logger.LogDebug(
                "[ROUTE] {Reason} Message {MessageType} ({DeliveryId}) from {Sender} was NOT posted; "
                + "refusal windowed (see the Warning line for this address). Surfacing a transient "
                + "DeliveryFailure to the sender.",
                reason, DescribeType(delivery), delivery.Id, delivery.Sender);
        RoutingGrainTrace.Write(
            $"RoutingGrain.RouteMessage POD_HUB_NOT_HERE_REFUSED addr={addressPath} id={delivery.Id} sender={delivery.Sender}");
        postFailureToSender(reason, ErrorType.ShuttingDown, true);
        // 🚨 #7842: the NACK above reaches the REPLIER. When the refused delivery is a REPLY, the hub
        // that is waiting for it is its TARGET — the address this router just failed to reach — and
        // it is told here, over a carrier that does not depend on that address's directory entry.
        if (reportRefusedReplyToAsker is not null && IsAwaitedReply(delivery))
            reportRefusedReplyToAsker(reason);
        return Observable.Return(Unit.Default);
    }

    /// <summary>
    /// Is <paramref name="delivery"/> a REPLY someone may be waiting for — correlated to a request
    /// by <see cref="PostOptions.RequestId"/> — and one the routing layer may answer at all
    /// (<see cref="AnswerPolicy.MayAnswer"/>: never a <see cref="DeliveryFailure"/>, never
    /// <c>[CanBeIgnored]</c> traffic, so a refused NACK never mints a NACK about a NACK)?
    /// </summary>
    /// <param name="delivery">The refused delivery.</param>
    /// <returns>Whether its target should be told that its answer is lost.</returns>
    internal static bool IsAwaitedReply(IMessageDelivery delivery) =>
        delivery.MayAnswer()
        && delivery.Target is not null
        && delivery.Properties.TryGetValue(PostOptions.RequestId, out var requestId)
        && requestId?.ToString() is { Length: > 0 };

    /// <summary>
    /// The <see cref="DeliveryFailure"/> the ASKER of a refused reply receives (#7842): addressed to
    /// the reply's target, correlated by the ORIGINAL request's id (the reply's
    /// <see cref="PostOptions.RequestId"/>), so the asker's <c>hub.Observe(...)</c> callback errors at
    /// once, naming why, instead of timing out.
    ///
    /// <para>🚨 <see cref="ErrorType.ShuttingDown"/>, never <see cref="ErrorType.Failed"/>: the work
    /// the lost reply reported may well have happened, so the outcome is UNCONFIRMED, not failed —
    /// the same verdict <c>MessageService</c> gives a reply a disposing hub could not send. It is also
    /// the verdict the consumers with recovery machinery of their own ride out and re-ask on.</para>
    ///
    /// <para>Not stamped <see cref="DeliveryFailure.TargetUnserved"/>: that stamp is the OWNER-side
    /// eviction gate for the replier, and the asker is not an owner of anything here.</para>
    ///
    /// <para>🚨 <b>The failure's <see cref="DeliveryFailure.Message"/> is a sentence a PERSON may read</b>
    /// (<c>PortalErrorReporting.Describe</c> shows it verbatim, and awaited callers propagate it), so
    /// it is the catalog key <see cref="RefusedReplyMessageKey"/> resolved in the ASKER's language —
    /// read off the reply's <see cref="IMessageDelivery"/> access context, which <c>ResponseFor</c>
    /// copied from the asker's own request. That is the pattern core's other user-facing refusals use
    /// (<c>SynchronizationStream.AcceptInputFromSubscriberOnly</c>: <c>LocalizationCatalog.Get(key,
    /// delivery.AccessContext?.Locale)</c> on the failure, details in the log). The router's detailed
    /// refusal is diagnostics and goes to the log (<see cref="DescribeRefusedReply"/>), never to the
    /// viewer.</para>
    /// </summary>
    /// <param name="reply">The refused reply.</param>
    /// <returns>The failure delivery, or null when <paramref name="reply"/> is not an awaited reply.</returns>
    internal static IMessageDelivery? RefusedReplyFailure(IMessageDelivery reply)
    {
        if (!IsAwaitedReply(reply))
            return null;
        var requestId = reply.Properties[PostOptions.RequestId].ToString()!;
        var message = LocalizationCatalog.Get(RefusedReplyMessageKey, reply.AccessContext?.Locale);
        return new MessageDelivery<DeliveryFailure>(
            new DeliveryFailure(MessageSizeGuard.WithoutOversizedPayload(reply), message)
            {
                ErrorType = ErrorType.ShuttingDown,
            },
            new PostOptions(reply.Sender)
                .WithTarget(reply.Target!)
                .WithProperty(PostOptions.RequestId, requestId),
            System.Text.Json.JsonSerializerOptions.Default);
    }

    /// <summary>The catalog key of the sentence a refused reply's asker receives (#7842).</summary>
    internal const string RefusedReplyMessageKey = "error.replyRefusedOnTheWay";

    /// <summary>
    /// The DIAGNOSTIC description of a refused reply, for the router's log lines (#7842): the reply's
    /// payload identified by <see cref="DeliveryPayloadBounds.Preview"/> — a packaged reply is
    /// <see cref="RawJson"/>, whose CLR type names the wrapper, never the reply — JSON-quoted as that
    /// reader's contract requires, plus the replier, the asker, the request and the router's refusal.
    /// </summary>
    /// <param name="reply">The refused reply.</param>
    /// <param name="refusal">The router's refusal, naming the address and the silo that answered.</param>
    /// <returns>One log-safe line.</returns>
    internal static string DescribeRefusedReply(IMessageDelivery reply, string refusal) =>
        $"reply {DeliveryPayloadBounds.Quote(DeliveryPayloadBounds.Preview(reply))} ({reply.Id}) from '{reply.Sender}' "
        + $"to request {(reply.Properties.TryGetValue(PostOptions.RequestId, out var id) ? id : "(none)")} of "
        + $"'{reply.Target}'. Router's refusal: {refusal}";

    /// <summary>
    /// The message's own type, quoted for a log line. A routed payload is always packaged, so its CLR
    /// type is <see cref="RawJson"/> on every line and names nothing (#10332).
    /// </summary>
    /// <param name="delivery">The delivery.</param>
    /// <returns>The payload's <c>$type</c>, as a JSON string literal.</returns>
    internal static string DescribeType(IMessageDelivery delivery) =>
        DeliveryPayloadBounds.Quote(DeliveryPayloadBounds.Preview(delivery));

    /// <summary>
    /// What was refused when its sender could not be told either (#10332): the message by type, read
    /// from the envelope because a routed payload is always packaged, and what the lost refusal costs.
    /// The envelope does not say whether the sender awaits an answer, so the sentence names both cases
    /// instead of claiming that every such sender waits.
    /// </summary>
    /// <param name="delivery">The refused delivery whose refusal is undeliverable too.</param>
    /// <returns>One log-safe sentence, without its full stop.</returns>
    internal static string DescribeUndeliveredOriginal(IMessageDelivery delivery) =>
        $"The refused message was {DescribeType(delivery)} to "
        + $"'{delivery.Target}': if its sender awaits an answer, it now waits out its own request budget; "
        + "a message sent without awaiting one leaves nobody waiting";

    /// <summary>
    /// Tells the ASKER of a refused reply that its answer is lost (#7842) — see
    /// <see cref="RefusedReplyFailure"/> for what it receives and
    /// <see cref="ISiloLocalDeliveryService"/> for the carrier.
    ///
    /// <para><b>Why every member silo.</b> The reply was refused because the grain directory did not
    /// lead to the asker's process, so this router does not know where the asker lives, and the
    /// envelope does not say. Each member silo — Active, or ShuttingDown and still serving its hubs —
    /// is asked once; exactly the one whose local route table holds the asker's host hands the
    /// failure over, and every other answers <c>false</c>. A cluster is a handful of silos and this
    /// runs only on a refused correlated reply, so the fan-out is a few grain calls per lost reply,
    /// never per message.</para>
    ///
    /// <para><b>Never silent.</b> When no silo could take it — the asker's process is gone, or it runs
    /// a build without the carrier (a mixed roll) — that is ONE Warning naming the request and the
    /// asker, which will then wait out its own budget. Routing work like every NACK: run on the
    /// routing pool and tracked by the silo-stop quiescence gauge.</para>
    ///
    /// <para><b>A draining asker is reachable.</b> The carrier is a grain SERVICE — a per-silo system
    /// target addressed by the silo, alive until the silo's message centre stops — so it needs no
    /// placement, which Orleans refuses on a <c>ShuttingDown</c> silo.</para>
    /// </summary>
    /// <param name="reply">The refused reply.</param>
    /// <param name="refusal">The router's refusal, naming the address and the silo that answered.</param>
    private void ReportRefusedReplyToAsker(IMessageDelivery reply, string refusal)
    {
        if (RefusedReplyFailure(reply) is not { } failure)
            return;
        var requestId = failure.Properties[PostOptions.RequestId].ToString();
        var asker = reply.Target;
        var described = DescribeRefusedReply(reply, refusal);
        var silos = membership?.CurrentSnapshot.Members.Values
                        .Where(m => m.Status is SiloStatus.Active or SiloStatus.ShuttingDown)
                        .Select(m => m.SiloAddress)
                        .ToArray()
                    ?? [];

        var slot = quiescence?.Track($"refused-reply report → {asker} (request {requestId})");
        // #7968: owned by the routing gauge like every leg — see Dispatch.
        var leg = new SingleAssignmentDisposable();
        var owned = quiescence?.Own(leg);
        var refused = quiescence is not null && owned is null;
        leg.Disposable = (refused
                ? Observable.Empty<SiloAddress?>()
                : routingPool.SubscribeThroughPool(
                    silos.ToObservable()
                        .SelectMany(silo => DeliverToSilo(silo).Select(told => (Silo: silo, Told: told)))
                        .Where(r => r.Told)
                        .Select(r => (SiloAddress?)r.Silo)
                        .Take(1)
                        .DefaultIfEmpty()))
            .Finally(() =>
            {
                slot?.Dispose();
                owned?.Dispose();
            })
            .Subscribe(
                hostedOn =>
                {
                    if (hostedOn is not null)
                    {
                        RoutingGrainTrace.Write(
                            $"RoutingGrain.RouteMessage REFUSED_REPLY_ASKER_TOLD id={reply.Id} request={requestId} asker={asker} silo={hostedOn}");
                        logger.LogDebug(
                            "[ROUTE] Told {Asker} (on silo {Silo}) that its answer was refused on the way — its wait "
                            + "errors now instead of timing out. Refused: {Refused}",
                            asker, hostedOn, described);
                        return;
                    }
                    logger.LogWarning(
                        "[ROUTE] NO member silo ({SiloCount} asked) hosts {Asker} locally to be told that its answer was "
                        + "refused — the asker's process is gone, or it runs a build without the local-delivery "
                        + "carrier. It will wait out its own request budget. Refused: {Refused}",
                        silos.Length, asker, described);
                },
                ex => logger.LogWarning(ex,
                    "[ROUTE] Could not tell {Asker} that the reply to its request {RequestId} was refused",
                    asker, requestId));

        IObservable<bool> DeliverToSilo(SiloAddress silo) =>
            Observable.Defer(() => localDelivery is null
                    ? Observable.Return(false)
                    // Addressed to the silo itself — a system target, no directory, no placement.
                    : localDelivery.On(silo).DeliverToLocalRoute(failure).ToObservable())
            .Catch<bool, Exception>(ex =>
            {
                // One silo that cannot be asked (gone, unreachable, an older generation without the
                // carrier) is not the verdict; whether ANY silo took it is. Named at Debug here,
                // and the verdict line above is a Warning when nobody took it.
                logger.LogDebug(ex,
                    "[ROUTE] Silo {Silo} could not be asked to hand the refused-reply failure for request {RequestId} to {Asker}",
                    silo, requestId, asker);
                return Observable.Return(false);
            });
    }

    /// <summary>
    /// Reports one transient refusal of a pod-hub address to <see cref="UnservedAddressAudit"/>, and runs
    /// the question round it makes due (#10443). The refusal itself is answered at once, transiently, as
    /// always; the terminal verdict follows only when every member process says it does not host the
    /// address, and then has the shape a release has (<see cref="ErrorType.NotFound"/> and
    /// <see cref="DeliveryFailure.TargetUnserved"/>), which the owner-side eviction acts on.
    /// </summary>
    /// <param name="delivery">The refused delivery.</param>
    /// <param name="address">Its host address.</param>
    /// <param name="addressPath">That address, as a path.</param>
    /// <param name="streamProvider">The provider the failure is posted with.</param>
    /// <param name="grainFactory">The factory the failure is posted with.</param>
    private void AuditUnservedAddress(
        IMessageDelivery delivery, Address address, string addressPath,
        IStreamProvider? streamProvider, IGrainFactory grainFactory)
    {
        if (UnservedAudit is not { } audit)
            return;
        var round = audit.Refused(
            addressPath,
            delivery.Sender is { } sender && delivery.MayAnswer() ? sender.ToString() : null,
            () =>
            {
                // Held until the round concludes, so it holds the envelope only: the sender needs the
                // target and the request id, never its own payload back.
                var refused = DeliveryPayloadBounds.WithoutEchoedPayload(delivery);
                return () => PostFailure(refused, address, streamProvider, grainFactory,
                    $"Directed delivery to pod hub '{addressPath}' was refused, and every member process of the "
                    + "cluster answered that it does not host that hub: its process is gone. This is a TERMINAL "
                    + "verdict, so the sender ends the subscription it was still serving (#10443).",
                    ErrorType.NotFound, targetUnserved: true);
            });
        if (round is null)
            return;
        // Owned by the silo's routing gauge, so that a stop ends a waiting round. NOT tracked: a stop must
        // never wait for a question whose answer only matters to a process that goes on.
        var leg = new SingleAssignmentDisposable();
        var owned = quiescence?.Own(leg);
        if (quiescence is not null && owned is null)
        {
            audit.RoundAbandoned();
            return;
        }
        leg.Disposable = round
            .Finally(() => owned?.Dispose())
            .Subscribe(
                _ => { },
                ex => logger.LogWarning(ex, "[ROUTE] The question round about refused address {Address} failed", address));
    }

    private UnservedAddressAudit? UnservedAudit
    {
        get
        {
            var existing = Volatile.Read(ref unservedAudit);
            if (existing is not null || membership is null || localDelivery is null)
                return existing;
            Interlocked.CompareExchange(ref unservedAudit, new UnservedAddressAudit(
                // A FORCED read of the membership table: the local view may not know a process that has
                // just joined, and that process may host the address.
                () => routingPool.Invoke(ct => membership.Refresh(default, ct).AsTask())
                    .Select(_ => ViewOf(membership.CurrentSnapshot)),
                // During a rolling update a member may run a build without these methods. It cannot decode
                // the call, so it is not sent (#10454).
                (silo, addresses) => localDelivery.OnIfItHas(silo, nameof(ISiloLocalDeliveryService.HostedAmong)) is { } asked
                    ? routingPool.Invoke(ct => asked.HostedAmong(addresses).WaitAsync(ct))
                    : Observable.Throw<string[]>(new QuestionNotKnownException(silo)),
                (silo, addresses) => localDelivery.OnIfItHas(silo, nameof(ISiloLocalDeliveryService.ReassertClaims)) is { } host
                    ? routingPool.Invoke(ct => host.ReassertClaims(addresses).WaitAsync(ct))
                    : Observable.Throw<Unit>(new QuestionNotKnownException(silo)),
                meshHub.ServiceProvider.GetService<UnservedAddressAuditOptions>() ?? new UnservedAddressAuditOptions(),
                logger), null);
            return Volatile.Read(ref unservedAudit);
        }
    }

    private static MembershipView ViewOf(ClusterMembershipSnapshot snapshot) => new(
        snapshot.Version.Value,
        // A stopping member still serves its hubs, so it is asked as well.
        snapshot.Members.Values
            .Where(m => m.Status is not (SiloStatus.Dead or SiloStatus.None))
            .Select(m => m.SiloAddress)
            .ToArray(),
        snapshot.Members.Values.Any(m => m.Status is SiloStatus.Created or SiloStatus.Joining));

    /// <summary>
    /// What a refused NACK means when its sender is a POD-PROCESS hub — issue #7001.
    ///
    /// <para><b>A <see cref="PodHubNotHereException.Released"/> refusal means the sender is gone, so
    /// the NACK is dropped and recorded once at Debug.</b> The release tombstone is stamped only when
    /// the registration that claimed the address was disposed with no live route left on the owning
    /// silo (#5136): a closed Blazor circuit, a torn-down hosted hub. A closed circuit id is never
    /// reused, and a hub that comes back claims afresh through <c>Attach</c>, which supersedes the
    /// tombstone. So nobody is left to tell, nobody is waiting out a request budget, and an Error line
    /// ("the sender will wait out its own request budget") would be false. Every closed tab with a
    /// read in flight produced one.</para>
    ///
    /// <para><b>Every other refusal stays LOUD.</b> An UNRELEASED refusal is the stranded-claim shape
    /// (#2938): a sender that may well be alive, whose claim lost its directory entry, and which then
    /// really does burn its budget. That one, and every non-pod-hub fault, still goes to
    /// <paramref name="logUndeliverable"/>, the windowed Error line. Nothing is retried on either
    /// branch: a NACK has no NACK of its own, and <see cref="DeliverToGrainObservable"/> never
    /// retries a <see cref="PodHubNotHereException"/>, so a dead sender costs one directed call and
    /// one Debug line per NACK, and no loop.</para>
    /// </summary>
    /// <param name="ex">What the directed pod-hub call failed with.</param>
    /// <param name="delivery">The original delivery whose failure was being reported.</param>
    /// <param name="errorType">The verdict the NACK carried.</param>
    /// <param name="failureMessage">The original failure, which nobody will now hear about.</param>
    /// <param name="logUndeliverable">The loud, windowed report, for every refusal that is not a release.</param>
    /// <param name="logger">Logger for the Debug record of a dropped NACK.</param>
    /// <returns>One <see cref="Unit"/>, then completion, on both branches.</returns>
    internal static IObservable<Unit> AnswerNackToPodHubSenderRefused(
        Exception ex,
        IMessageDelivery delivery,
        ErrorType errorType,
        string failureMessage,
        Func<Exception, IObservable<Unit>> logUndeliverable,
        ILogger logger)
    {
        if (!IsPodHubNotHere(ex) || !WasReleased(ex))
            return logUndeliverable(ex);

        RoutingGrainTrace.Write(
            $"RoutingGrain.RouteMessage FAILURE_SENDER_RELEASED_DROPPED id={delivery.Id} sender={delivery.Sender} errorType={errorType}");
        logger.LogDebug(
            "[ROUTE] Dropped the {ErrorType} DeliveryFailure for {DeliveryId}: its sender {Sender} was RELEASED "
            + "by its owner (the registration that claimed it was disposed; the tombstone on {Responder} "
            + "answered), so there is nobody left to tell. Original failure: {FailureMessage}",
            errorType, delivery.Id, delivery.Sender, DescribeResponder(RespondingSilo(ex), RespondingPod(ex)),
            failureMessage);
        return Observable.Return(Unit.Default);
    }

    /// <summary>
    /// What to do with a NACK whose sender's path names no node, so no grain can carry it (#10332).
    ///
    /// <para><b>A stream's closing error between two ends that are both gone is recorded at Debug.</b>
    /// When a node is removed, its hub ends each open stream with a <see cref="StreamErrorEvent"/>. If the
    /// viewer has closed the page, its address is RELEASED and refuses that message for good; and the
    /// sender's node is the one just removed. The refusal would tell the sender to stop pushing on a
    /// stream it has already ended, and nobody awaits a <see cref="StreamErrorEvent"/>.</para>
    ///
    /// <para><b>Everything else stays LOUD:</b> any other message (a request leaves its sender waiting, and
    /// a data change means a hub that outlived its node is still pushing, MeshWeaver.Plugins#8928); a
    /// refusal that is not terminal; and a sender whose path could not be resolved, which says nothing
    /// about its node.</para>
    /// </summary>
    /// <param name="noNode">Why the sender cannot be reached.</param>
    /// <param name="senderResolved">False when the sender's path resolution gave no answer.</param>
    /// <param name="delivery">The original delivery whose failure was being reported.</param>
    /// <param name="errorType">The verdict the NACK carried.</param>
    /// <param name="targetUnserved">Whether the router itself found that nobody serves the target.</param>
    /// <param name="failureMessage">The original failure, which nobody will now hear about.</param>
    /// <param name="logUndeliverable">The loud, windowed report.</param>
    /// <param name="logger">Logger for the Debug record.</param>
    /// <returns>One <see cref="Unit"/>, then completion, on both branches.</returns>
    internal static IObservable<Unit> AnswerNackToSenderWithoutNode(
        Exception noNode,
        bool senderResolved,
        IMessageDelivery delivery,
        ErrorType errorType,
        bool targetUnserved,
        string failureMessage,
        Func<Exception, IObservable<Unit>> logUndeliverable,
        ILogger logger)
    {
        // The released verdict is the pair: nobody serves the target, and it will not come back.
        if (!senderResolved || !targetUnserved || errorType != ErrorType.NotFound || !EndsAStreamWithAnError(delivery))
            return logUndeliverable(noNode);

        RoutingGrainTrace.Write(
            $"RoutingGrain.RouteMessage FAILURE_STREAM_ENDS_GONE_DROPPED id={delivery.Id} sender={delivery.Sender}");
        logger.LogDebug(
            "[ROUTE] Dropped the {ErrorType} DeliveryFailure for {DeliveryId}: the refused message ended a stream, "
            + "its subscriber {Target} was released, and its sender {Sender} has no node any more, so there is "
            + "nobody left to tell. Original failure: {FailureMessage}",
            errorType, delivery.Id, delivery.Target, delivery.Sender, failureMessage);
        return Observable.Return(Unit.Default);
    }

    // A routed payload is always packaged, so its type is read from the JSON's own discriminator.
    private static bool EndsAStreamWithAnError(IMessageDelivery delivery) => delivery.Message switch
    {
        StreamErrorEvent => true,
        RawJson { Content: { } content } =>
            DeliveryPayloadBounds.Discriminator(content) == nameof(StreamErrorEvent),
        _ => false,
    };

    /// <summary>
    /// Is this the grain saying "not through this transport, not here"? Orleans wraps a thrown grain
    /// exception on its way back to the caller, so the test walks the inner chain — matching by type
    /// only, never by message text.
    /// </summary>
    internal static bool IsPodHubNotHere(Exception ex) =>
        ex is PodHubNotHereException
        || (ex.InnerException is not null && IsPodHubNotHere(ex.InnerException));

    /// <summary>
    /// The silo whose activation answered the refusal, dug out of the same wrapped chain
    /// <see cref="IsPodHubNotHere"/> walks — or null on a peer that predates the field.
    ///
    /// <para>🚨 This is the fact that makes a refusal DIAGNOSABLE rather than merely reported. The
    /// warning below says "no silo in this cluster is currently serving that hub", and for twelve
    /// hours of memex-cloud that sentence covered two different faults with different fixes
    /// (#2938): the owner's claim genuinely not being held, and <c>[PreferLocalPlacement]</c>
    /// putting a throw-away activation on the ROUTER's own silo because the grain directory has no
    /// entry at all. When the responding silo is the one printing the line, it is the second.</para>
    /// </summary>
    /// <param name="ex">The exception the pod-hub call failed with.</param>
    /// <returns>The responding silo's identity, or null.</returns>
    internal static string? RespondingSilo(Exception? ex) => ex switch
    {
        null => null,
        PodHubNotHereException notHere => notHere.RespondingSilo,
        _ => RespondingSilo(ex.InnerException),
    };

    /// <summary>
    /// The POD whose activation answered (<see cref="PodHubNotHereException.RespondingPod"/>), dug out
    /// of the same wrapped chain as <see cref="RespondingSilo"/> — or null on a peer that predates the
    /// field.
    ///
    /// <para>🚨 Why the pod and not only the silo (#7842): on a roll of memex three routers on three
    /// pods refused the same live cache hub and named silo <c>10.244.6.213</c>. Whether that silo was
    /// the hub's OWN pod (its claim no longer finds its local route) or another (the directory entry
    /// points away from the owner) are different faults, and an IP cannot be matched against the pod
    /// names every other log line carries.</para>
    /// </summary>
    /// <param name="ex">The exception the pod-hub call failed with.</param>
    /// <returns>The responding pod's name, or null.</returns>
    internal static string? RespondingPod(Exception? ex) => ex switch
    {
        null => null,
        PodHubNotHereException notHere => notHere.RespondingPod,
        _ => RespondingPod(ex.InnerException),
    };

    /// <summary>
    /// How a refusal line names the activation that answered: <c>silo '…' (pod '…')</c>, with each
    /// half saying so when a peer predating the field did not report it.
    /// </summary>
    /// <param name="silo">The responding silo, or null.</param>
    /// <param name="pod">The responding pod, or null.</param>
    /// <returns>The phrase for the refusal line.</returns>
    internal static string DescribeResponder(string? silo, string? pod) =>
        $"silo '{silo ?? "(not reported — a peer predating the field)"}' "
        + $"(pod '{pod ?? "(not reported — a peer predating the field)"}')";

    /// <summary>
    /// Whether the refusal came from the owner's RELEASE tombstone
    /// (<see cref="PodHubNotHereException.Released"/>), dug out of the same wrapped chain
    /// <see cref="IsPodHubNotHere"/> walks. False on a peer that predates the field — which
    /// degrades to the transient verdict, never to a wrong eviction.
    /// </summary>
    /// <param name="ex">The exception the pod-hub call failed with.</param>
    /// <returns>True when the owner released the address.</returns>
    internal static bool WasReleased(Exception? ex) => ex switch
    {
        null => false,
        PodHubNotHereException notHere => notHere.Released,
        _ => WasReleased(ex.InnerException),
    };

    /// <summary>
    /// Composes (does NOT run) the MEMORY-STREAM leg of a route: the "I'm a registered hosted hub,
    /// find me via my RegisterStream subscription" path — portal hubs (<c>portal/{userId}</c>),
    /// test client hubs (<c>client/{id}</c>), the cache hub (<c>cache/mesh-node-cache</c>), the
    /// root mesh hub. The set is populated by each module via
    /// <c>IMeshBuilder.AddStreamRoutedAddressType("…")</c>.
    ///
    /// <para>This is the channel every data-sync frame travels on, so its legs are drained through
    /// <see cref="OrderedRouteDispatcher"/> — one at a time per destination, in arrival order.</para>
    /// </summary>
    private IObservable<Unit> BuildStreamRoute(
        IMessageDelivery delivery,
        Address address,
        string addressPath,
        IStreamProvider streamProvider,
        IGrainFactory grainFactory)
    {
        void PostFailureToSender(string failureMessage, ErrorType errorType) =>
            PostFailure(delivery, address, streamProvider, grainFactory, failureMessage, errorType);

        // The refusal's NACK carries the AUTHORITATIVE stamp: the cluster-wide subscription
        // registry answered "nobody serves that address", which is the one verdict the owner-side
        // client-subscription eviction may act on (DeliveryFailure.TargetUnserved). Only this
        // site stamps it — an application-level NotFound from a LIVE hub must never evict.
        void PostRefusalToSender(string failureMessage, ErrorType errorType) =>
            PostFailure(delivery, address, streamProvider, grainFactory, failureMessage, errorType,
                targetUnserved: true);

        return Observable.Defer(() =>
        {
            logger.LogDebug("[ROUTE] {Address} type={Type} declared stream-routed → memory stream", addressPath, address.Type);
            RoutingGrainTrace.Write($"RoutingGrain.RouteMessage MEMORY_STREAM addr={addressPath} id={delivery.Id} streamName={addressPath}");
            var s = streamProvider.GetStream<IMessageDelivery>(addressPath);
            // 🚨 ASK WHETHER ANYONE IS LISTENING — issue #1742. A publish to a stream with NO live
            // subscriber SUCCEEDS: nothing faults, the trace says MEMORY_STREAM_OK, and the message
            // is discarded. That is the ONE non-delivery in the system with no failure signal of any
            // kind, and it is what the sender experiences as a full 60 s reply budget spent on
            // silence. See RefuseNoSubscriber for what the check does and does not buy.
            return HasLiveSubscriber(
                    TryGetSubscriptionManager(streamProvider), s.StreamId, addressPath, logger, SubscriberProbeTimeout)
                .SelectMany(alive =>
                {
                    if (alive)
                    {
                        // A live answer closes the address's refusal window, so a LATER death
                        // earns a fresh full Error line immediately instead of a Debug repeat.
                        refusalLog.Clear(addressPath);
                        return PostToStream(delivery, () => s.OnNextAsync(delivery), addressPath,
                            delivery.Sender, PostFailureToSender, logger, StreamPostTimeout);
                    }
                    return RefuseNoSubscriber(delivery, addressPath, PostRefusalToSender, logger, refusalLog);
                });
        })
            // Composition-time faults must ALSO reach the sender — see BuildGrainRoute's trailing
            // Catch for the full rationale (the classic one: GetStream NRE'ing out of
            // PersistentStreamProvider.IsRewindable while the stream provider is still starting).
            .Catch<Unit, Exception>(ex =>
            {
                RoutingGrainTrace.Write($"RoutingGrain.RouteMessage ROUTE_FAULT id={delivery.Id} addr={addressPath} ex={ex.Message}");
                logger.LogError(ex, "[ROUTE] Routing {Address} failed before the delivery could be attempted", addressPath);
                PostFailureToSender($"Routing to '{addressPath}' failed: {ex.Message}", ErrorType.Failed);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>
    /// The stream's subscription registry, derived from the stream PROVIDER we already hold — no DI
    /// lookup, no silo container, no new constructor dependency. Orleans' <c>PersistentStreamProvider</c>
    /// (which every <c>AddMemoryStreams</c> provider is) implements <c>IStreamSubscriptionManagerRetriever</c>,
    /// so this is a cast and a property read. Null on a provider that does not expose one, which
    /// <see cref="HasLiveSubscriber"/> treats as "cannot tell" — i.e. today's behaviour, unchanged.
    /// </summary>
    private static IStreamSubscriptionManager? TryGetSubscriptionManager(IStreamProvider streamProvider) =>
        streamProvider.TryGetStreamSubscriptionManager(out var manager) ? manager : null;

    /// <summary>
    /// Answers "does this stream have a live subscriber?" — the question a memory-stream publish
    /// never asks and whose absence is the whole of issue #1742.
    ///
    /// <para>🚨 <b>FAILS OPEN, always.</b> A probe that cannot run must never become a blocker: if
    /// the registry is unavailable, faults, or does not answer inside
    /// <see cref="SubscriberProbeTimeout"/>, this returns <c>true</c> and the delivery is published
    /// exactly as it is today. The check is a DETECTOR, and turning a detector outage into a
    /// mesh-wide refusal would be strictly worse than the silence it is there to remove.</para>
    ///
    /// <para><b>What it is measured to see</b> (in-process cluster, 2026-08-21): a hub registered
    /// through <c>OrleansRoutingService.RegisterStream</c> on a SILO (1 subscription), the same on a
    /// CLIENT process (2), the root <c>mesh/{id}</c> hub (1), zero for an address never registered,
    /// and back to zero within ~250 ms of a registration being disposed. Cost is 0.010 ms warm
    /// against 0.053 ms for the publish it guards — roughly a fifth of the leg it protects, which is
    /// why it is applied to EVERY stream-routed delivery rather than confined to replies.</para>
    ///
    /// <para><b>What it does NOT buy.</b> It is a check-then-act: a subscriber can vanish between
    /// the answer and the publish, and a <c>MemoryStreamQueueGrain</c> that dies with its silo drops
    /// a message this probe said was deliverable. Those residuals are closed only by taking replies
    /// off streams entirely — see <c>Doc/Architecture/OrleansStreamPubSubDurability</c>.</para>
    /// </summary>
    internal static IObservable<bool> HasLiveSubscriber(
        IStreamSubscriptionManager? subscriptions,
        StreamId streamId,
        string addressPath,
        ILogger logger,
        TimeSpan timeout,
        IScheduler? scheduler = null)
        => subscriptions is null
            ? Observable.Return(true)
            : Observable.Defer(() =>
                    subscriptions.GetSubscriptions(StreamProviders.Memory, streamId).ToObservable())
                .Select(subs => subs.Any())
                .Timeout(timeout, scheduler ?? Scheduler.Default)
                .Catch<bool, Exception>(ex =>
                {
                    logger.LogWarning(ex,
                        "[ROUTE] Subscriber lookup for {Address} did not answer within {Timeout} — publishing anyway. "
                        + "The check fails OPEN on purpose: an unavailable registry must not become a refusal.",
                        addressPath, timeout);
                    return Observable.Return(true);
                });

    /// <summary>
    /// The terminal answer for a delivery to a hub DECLARED client-hosted on a host that registers no
    /// memory stream (#4802). An Orleans client cannot host a grain, so the stream is that hub's only
    /// transport — and a multi-silo host deliberately registers none, because a RAM-resident queue
    /// grain dies with whichever silo hosts it. The two declarations contradict each other; the
    /// delivery cannot be carried, so say so at Error (windowing would hide a configuration fault)
    /// and NACK the sender as <see cref="ErrorType.Failed"/> — retrying cannot fix a configuration.
    /// </summary>
    /// <param name="delivery">The delivery that cannot be carried.</param>
    /// <param name="addressPath">The client-hosted destination.</param>
    /// <param name="postFailureToSender">NACKs the sender.</param>
    /// <param name="logger">Logger for the refusal line.</param>
    /// <returns>One <see cref="Unit"/>, then completion.</returns>
    internal static IObservable<Unit> RefuseClientHostedWithoutStream(
        IMessageDelivery delivery,
        string addressPath,
        Action<string, ErrorType> postFailureToSender,
        ILogger logger)
    {
        var reason =
            $"Delivery to '{addressPath}' cannot be carried: its address type is DECLARED client-hosted "
            + "(an Orleans client process, reachable only over the memory stream), but this host registers "
            + "no memory stream — a multi-silo host never does (#4802). A multi-silo deployment must declare "
            + "no client-hosted address types.";
        logger.LogError(
            "[ROUTE] {Reason} Message {MessageType} ({DeliveryId}) from {Sender} was NOT posted; surfacing "
            + "DeliveryFailure to the sender.",
            reason, DescribeType(delivery), delivery.Id, delivery.Sender);
        RoutingGrainTrace.Write(
            $"RoutingGrain.RouteMessage CLIENT_HOSTED_NO_STREAM addr={addressPath} id={delivery.Id} sender={delivery.Sender}");
        postFailureToSender(reason, ErrorType.Failed);
        return Observable.Return(Unit.Default);
    }

    /// <summary>
    /// The terminal answer for a stream-routed delivery whose destination has no subscriber: say
    /// exactly what could not be delivered, and NACK the sender so its <c>Observe(...)</c> fires
    /// <c>OnError</c> now instead of waiting out its own budget.
    ///
    /// <para><see cref="ErrorType.NotFound"/>, not <see cref="ErrorType.Failed"/>: nothing failed —
    /// the address simply names no hub that any silo in this cluster is currently serving. That is
    /// the same classification an unresolvable node path gets from
    /// <see cref="BuildGrainRoute"/>, and it is what lets a caller distinguish "gone" from "broke".</para>
    ///
    /// <para>🚨 <b>Every delivery is still refused, traced and NACKed — only the Error LINE is
    /// windowed</b> (issues #2426/#2546: 20,718 error lines in 3 h / ~36 per second for the same
    /// three dead addresses). The first refusal of an address logs the full line at Error; repeats
    /// inside the window log at Debug and are counted into the next full line, so the storm's
    /// volume stays on the record while Loki stops paying per delivery. The NACK is deliberately
    /// NOT suppressed: it is each sender's terminal answer AND the eviction signal the owner acts
    /// on (<see cref="DeliveryFailure.TargetUnserved"/>) — suppressing it would re-open the very
    /// leak that produced the volume.</para>
    /// </summary>
    internal static IObservable<Unit> RefuseNoSubscriber(
        IMessageDelivery delivery,
        string addressPath,
        Action<string, ErrorType> postFailureToSender,
        ILogger logger,
        DeadTargetRefusalLog? refusalLog = null)
    {
        var reason =
            $"Stream-routed delivery to '{addressPath}' has no live subscriber: no silo in this cluster "
            + "is currently serving that hub, so the message could not be delivered.";
        var suppressedSincePriorReport = 0;
        if (refusalLog is null || refusalLog.ShouldReport(addressPath, out suppressedSincePriorReport))
            logger.LogError(
                "[ROUTE] {Reason} Message {MessageType} ({DeliveryId}) from {Sender} was NOT posted — a publish "
                + "to a subscriber-less stream succeeds and discards, which is why this had to be checked "
                + "rather than observed. Surfacing DeliveryFailure to the sender. {Suppressed} earlier "
                + "refusal(s) of this address since the last such line were logged at Debug; further ones "
                + "inside the window will be too, while every one is still refused and NACKed.",
                reason, DescribeType(delivery), delivery.Id, delivery.Sender,
                suppressedSincePriorReport);
        else
            logger.LogDebug(
                "[ROUTE] {Reason} Message {MessageType} ({DeliveryId}) from {Sender} was NOT posted; "
                + "refusal windowed (see the Error line for this address). Surfacing DeliveryFailure to the sender.",
                reason, DescribeType(delivery), delivery.Id, delivery.Sender);
        RoutingGrainTrace.Write(
            $"RoutingGrain.RouteMessage MEMORY_STREAM_NO_SUBSCRIBER addr={addressPath} id={delivery.Id} sender={delivery.Sender}");
        postFailureToSender(reason, ErrorType.NotFound);
        return Observable.Return(Unit.Default);
    }

    /// <summary>
    /// Composes (does NOT run) the PER-NODE-GRAIN route for one delivery: path resolution, then the
    /// grain hand-off. Everything below executes on the routing pool, never on the grain turn —
    /// see <see cref="RouteMessage"/>.
    /// </summary>
    private IObservable<Unit> BuildGrainRoute(
        IMessageDelivery delivery,
        Address address,
        string addressPath,
        IStreamProvider? streamProvider,
        IGrainFactory grainFactory)
    {
        void PostFailureToSender(string failureMessage, ErrorType errorType) =>
            PostFailure(delivery, address, streamProvider, grainFactory, failureMessage, errorType);

        return Observable.Defer(() =>
        {
            RoutingGrainTrace.Write($"RoutingGrain.RouteMessage RESOLVE_BEGIN id={delivery.Id} addr={addressPath}");
            // 🚨 ResolveRoute, not ResolvePath: this branch reads ONLY Prefix/Remainder, so it
            // may be served a cached entry whose NODE snapshot is stale. That is what keeps the
            // per-message lookup a dictionary hit for hot-WRITTEN paths — with ResolvePath,
            // every activity-log write invalidated the entry the NEXT routed message to that
            // activity needed, each route then held an in-flight slot for a full storage query,
            // and during the boot NodeType bake the window saturated at 64 while the bake's own
            // stream waits timed out behind it (issue #1172's routing/compile feedback loop).
            return pathResolver.ResolveRoute(addressPath)
                .Take(1)
                .Timeout(ResolveTimeout)
                // 🚨 SelectMany, not Select — the delivery is PART OF THE LEG (issue #2638). It used
                // to be subscribed inside a Select with its subscription discarded, so the leg
                // "terminated" the instant path resolution emitted while the grain call, its ≤6
                // retry timers and its NACK ran on detached, untracked, undrainable continuations —
                // the tail that executed after the host had disposed its container in prod. Now the
                // leg terminates when the delivery has LANDED or been NACK'd: the in-flight slot,
                // the RoutingQuiescence gauge the silo stop holds on, and the pool drain all see the
                // whole thing.
                .SelectMany(resolution =>
                {
                    var grainKey = resolution?.Prefix ?? addressPath;
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage RESOLVE_EMIT id={delivery.Id} addr={addressPath} grainKey={grainKey} prefix={resolution?.Prefix ?? "(null)"} remainder={resolution?.Remainder ?? "(null)"}");

                    logger.LogDebug("[ROUTE] {MessageType} → resolved={Prefix} remainder={Remainder} grainKey={GrainKey}",
                        delivery.Message?.GetType().Name ?? "(null)", resolution?.Prefix ?? "(null)",
                        resolution?.Remainder ?? "(null)", grainKey);

                    if (resolution == null || !string.IsNullOrEmpty(resolution.Remainder))
                    {
                        var failureMessage = resolution == null
                            ? $"No node found at '{addressPath}'."
                            : $"No node found at '{addressPath}'. Closest ancestor is '{resolution.Prefix}' (remainder='{resolution.Remainder}').";
                        logger.LogWarning("[ROUTE] NotFound: {FailureMessage}", failureMessage);
                        RoutingGrainTrace.Write($"RoutingGrain.RouteMessage NOT_FOUND id={delivery.Id} addr={addressPath} sender={delivery.Sender}");
                        // NodeAbsent: the resolver found no node at the exact path — the typed
                        // fact a writer maps to MeshNodeErrorCode.NotFound (#6626).
                        PostFailure(delivery, address, streamProvider, grainFactory, failureMessage,
                            ErrorType.NotFound, nodeAbsent: true);
                        return Observable.Return(Unit.Default);
                    }

                    // 🚨 Issue #2897 — do not hand Orleans a body it cannot frame. A refusal here
                    // is a TERMINAL answer for this delivery (the sender is NACK'd inside), so the
                    // leg completes without ever reaching the grain call.
                    var oversized = RefuseOversizedGrainDispatch(
                        delivery, addressPath, grainKey, PostFailureToSender, logger, grainBodyLimitBytes);
                    if (oversized is not null)
                        return oversized;

                    logger.LogDebug("[ROUTE] Delivering {MessageType} to grain {GrainKey}", delivery.Message?.GetType().Name ?? "(null)", grainKey);
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage GRAIN_CALL id={delivery.Id} grainKey={grainKey}");
                    // 🚨 Deliver with a TRANSIENT-rejection retry. A node grain that is mid-DeactivateOnIdle
                    // rejects the call with OrleansMessageRejectionException ("invalid activation"); each retry
                    // re-resolves the grain so Orleans activates a FRESH instance and the message lands on the
                    // reactivated hub. Previously this single call dead-ended on a transient fault: the fault
                    // branch pushed the delivery onto a memory stream that has NO subscriber (per-node grain
                    // hubs aren't stream-registered — those return at the StreamRoutedAddressTypes check above),
                    // so the SubscribeRequest never got a response, the cache hub timed out after 60 s, and the
                    // node wedged on "Subscribing to {path}…" until a portal restart (prod 2026-06-24).
                    return DeliverToGrainRoute(
                        () => grainFactory.GetGrain<IMessageHubGrain>(grainKey).DeliverMessage(delivery),
                        grainKey, addressPath, delivery.Id, PostFailureToSender, logger,
                        resolveActivationError: activationFailures is null
                            ? null
                            : activationFailures.TryGet,
                        // Issue #2638: a grain call whose PROXY could not be built because this
                        // process's container is already disposed is a lifecycle transition, not a
                        // terminal defect. Without the probe it NACK'd the sender as permanently
                        // Failed and tore down its recovery machinery.
                        scopeDisposed: IsServiceScopeDisposed);
                })
                .Catch<Unit, Exception>(ex =>
                {
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage RESOLVE_FAULT id={delivery.Id} addr={addressPath} ex={ex.Message}");
                    logger.LogWarning(ex, "[ROUTE] Path resolution failed for {Address}", addressPath);
                    // Never park the caller in silence: a faulted/timed-out resolution
                    // is a terminal answer for THIS delivery — NACK the sender so its
                    // Observe callback fires OnError instead of waiting forever.
                    PostFailureToSender($"Path resolution for '{addressPath}' failed: {ex.Message}", ErrorType.Failed);
                    return Observable.Return(Unit.Default);
                });
        })
        // 🚨 Composition-time faults must ALSO reach the sender. Everything above now runs OFF the
        // turn, so a synchronous throw here (the classic one: `GetStream` NRE'ing out of
        // PersistentStreamProvider.IsRewindable while the stream provider is still starting) no
        // longer propagates out of RouteMessage to the caller's own error path — without this it
        // would be logged and the sender would park forever. Terminal answer, always.
        .Catch<Unit, Exception>(ex =>
        {
            RoutingGrainTrace.Write($"RoutingGrain.RouteMessage ROUTE_FAULT id={delivery.Id} addr={addressPath} ex={ex.Message}");
            logger.LogError(ex, "[ROUTE] Routing {Address} failed before the delivery could be attempted", addressPath);
            PostFailureToSender($"Routing to '{addressPath}' failed: {ex.Message}", ErrorType.Failed);
            return Observable.Return(Unit.Default);
        });
    }

    /// <summary>
    /// Surfaces a failure back to the original sender as a <see cref="DeliveryFailure"/> MESSAGE so
    /// its <c>hub.Observe(...)</c> callback fires OnError instead of parking forever. Used for BOTH
    /// unresolvable paths (NotFound) AND a node that resolves but whose owning grain cannot service
    /// the delivery (Failed — an unmaterializable / unregistered node type, or an access/activation
    /// failure). The sender's hub matches the DeliveryFailure to its <c>Observe(...)</c> subject by
    /// RequestId and fires OnError. Without this the caller's callback parks until its client-side
    /// timeout and the GUI re-issues the request → the routing NotFound/Failed STORM (the
    /// 2026-06-08 prod event storm).
    /// </summary>
    private void PostFailure(
        IMessageDelivery delivery,
        Address address,
        IStreamProvider? streamProvider,
        IGrainFactory grainFactory,
        string failureMessage,
        ErrorType errorType,
        bool targetUnserved = false,
        bool nodeAbsent = false)
    {
        if (delivery.Sender == null) return;
        // The answer-once contract — see AnswerPolicy for what it forbids and why. 🚨 Read the
        // ENVELOPE, never delivery.Message's CLR type: MeshBuilder hands the router
        // delivery.Package(...), so by the time a route fails the payload is ALWAYS RawJson and the
        // CLR-type test this guard used to make could not match on any routed delivery (#1485).
        if (!delivery.MayAnswer())
        {
            // A heartbeat is never NACKed, but the stream it names has no owner any more: say so, or its
            // holder beats on the missing address for as long as it holds the stream.
            if (nodeAbsent)
                GoneOwnerHeartbeat.AnnounceEnd(meshHub, delivery);
            return;
        }
        // 🚨 The NACK must not BE the thing it is reporting. DeliveryFailure embeds the ORIGINAL
        // delivery — payload included — and this NACK travels the SAME memory stream, so a failure
        // report about an oversized message is itself an oversized message and dies at exactly the
        // wall it is describing, silently (#1890). Strip an undeliverable payload down to a
        // description of itself; the sender matches a DeliveryFailure on RequestId, never on the
        // echoed payload. A payload that fits is echoed unchanged.
        var echoedDelivery = MessageSizeGuard.WithoutOversizedPayload(delivery);
        var failureDelivery = new MessageDelivery<DeliveryFailure>(
            new DeliveryFailure(echoedDelivery, failureMessage)
            {
                ErrorType = errorType,
                // Stamped ONLY by the router's two AUTHORITATIVE "nobody serves that address"
                // verdicts — the no-live-subscriber refusal (RefuseNoSubscriber, via
                // PostRefusalToSender) and the pod-hub refusal (AnswerPodHubNotHere) — which is
                // what lets the owner-side client-subscription eviction distinguish "that
                // subscriber's process is gone" from an application-level NotFound a live hub
                // answered. The stamp is the eviction gate; the ErrorType beside it says whether
                // the SENDER should keep its own recovery armed, and the two are independent.
                TargetUnserved = targetUnserved,
                // Stamped ONLY where path resolution found no node at the exact target path.
                NodeAbsent = nodeAbsent,
            },
            new PostOptions(address)
                .WithTarget(delivery.Sender)
                .WithProperty(PostOptions.RequestId, delivery.Id),
            System.Text.Json.JsonSerializerOptions.Default);
        // 🚨 THE LOCAL ROUTE FIRST — the same short-circuit the FORWARD leg takes (#1486).
        //
        // Every other same-process delivery to a co-hosted hub resolves on the local route table and
        // never touches a stream. This leg did not: it published to the sender's Orleans stream
        // unconditionally, which made it the weakest inbound path in the system. A hub whose stream
        // subscription was never attached — or was attached and then lost, which
        // SubscribeWhenStreamingReadyAsync can do while the local route stays live — is reachable
        // for forward traffic and UNREACHABLE for NACKs.
        //
        // And the failure is silent by construction: a publish to a stream with no live subscriber
        // SUCCEEDS. Nothing faults, the continuation below never sees IsFaulted, and the NACK is
        // simply gone — so the requester waits forever for an answer the router believes it sent.
        // That is the [STALE-CALLBACK] shape.
        //
        // Answering through the local route removes the stream dependency for the co-hosted case,
        // which is the majority. A sender on ANOTHER silo is reached below over the directed grain
        // transport, never the stream (#4802).
        var localRoute = localRoutes?.TryGetLocalRoute(delivery.Sender);
        if (localRoute is not null)
        {
            RoutingGrainTrace.Write($"RoutingGrain.RouteMessage FAILURE_LOCAL_ROUTE id={delivery.Id} sender={delivery.Sender} errorType={errorType}");
            SubscribeNack(
                localRoute.Invoke(failureDelivery, CancellationToken.None).Select(_ => Unit.Default),
                "over its local route");
            return;
        }

        // 🚨 THE NACK IS ROUTED LIKE ANY OTHER MESSAGE TO ITS SENDER — #1742 residual C, and #4802.
        //
        // For a sender this silo does not host, the NACK takes the SAME directed grain transport a
        // forward delivery to that sender would take: the sender's HOST address (GetHostAddress, the
        // normalisation RouteMessage applies to every target) is either a POD-PROCESS hub — a
        // stream-routed type, reached through its IPodHubGrain claim — or a per-node hub, reached
        // through IMessageHubGrain. A hosted sender (a sync/ sub-hub of the cache, say) is reached
        // through its host, which routes the NACK inward exactly as it routes forward traffic.
        //
        // 🚨 The Orleans memory stream is NOT a fallback here any more. It used to be — on ANY fault of
        // the directed call, and for every sender that did not resolve to a node — and it was the
        // weakest carrier in the system: a publish to a stream with no subscriber SUCCEEDS and
        // discards, and a published NACK sits in a MemoryStreamQueueGrain held in the RAM of ONE
        // arbitrary silo, lost with no error when that silo leaves. A multi-silo host no longer
        // registers the stream at all (#4802). What replaced the fallback is the forward leg's own
        // bounded TRANSIENT retry with a fresh grain resolve (DeliverToGrainObservable), so a
        // directory mid-handoff or a connection blip is ridden out on the carrier that can confirm
        // delivery. A NACK that still cannot be carried is reported at Error, naming the original
        // failure the sender will never hear about — loud, never silent.
        //
        // The ONE remaining stream use is a host type DECLARED client-hosted (an Orleans CLIENT
        // process cannot host a grain, so its hubs have no claim to call), and only where this host
        // registers the stream: the in-process test rig. Production declares no such type.
        var senderHost = GetHostAddress(delivery.Sender);
        var senderPath = senderHost.ToString();

        SubscribeNack(meshConfig.StreamRoutedAddressTypes.Contains(senderHost.Type)
            ? DeliverNackOverPodHub()
            : DeliverNackOverGrainTransport());
        return;

        // The NACK is fire-and-forget by nature — there is no NACK for a NACK — so the one thing a
        // subscriber owes is that a fault reaching here is never swallowed.
        //
        // 🚨 …and it is ROUTING WORK, tracked like a leg (issue #2638). A NACK used to be a bare
        // detached Subscribe: nothing counted it, nothing drained it, and the prod incident IS a
        // NACK executing after the host had disposed its container. Through the routing pool it is
        // terminated by IoPoolSiloTeardown's drain like every leg, and through the RoutingQuiescence
        // gauge the silo stop holds until it has been carried — over a transport that still exists.
        void SubscribeNack(IObservable<Unit> nack, string transport = "")
        {
            var slot = quiescence?.Track(
                $"NACK{(string.IsNullOrEmpty(transport) ? string.Empty : $" over {transport}")}");
            // #7968: owned by the routing gauge like every leg — see Dispatch.
            var leg = new SingleAssignmentDisposable();
            var owned = quiescence?.Own(leg);
            var refused = quiescence is not null && owned is null;
            leg.Disposable = (refused ? Observable.Empty<Unit>() : routingPool.SubscribeThroughPool(nack))
                .Finally(() =>
                {
                    slot?.Dispose();
                    owned?.Dispose();
                })
                .Subscribe(
                    _ => { },
                    ex =>
                    {
                        // The pool has been drained: this process is past the point where anything
                        // can carry a NACK, and the drain says so by refusing the subscribe. Expected
                        // teardown, not a fault — the hold ran out or the stop was non-graceful, and
                        // RoutingQuiescence already reported the residual at Error.
                        if (ex is OperationCanceledException)
                            logger.LogDebug(
                                "[ROUTE] {ErrorType} failure to sender {Sender} not carried {Transport}: the routing pool is drained (silo stopping)",
                                errorType, delivery.Sender, transport);
                        else
                            logger.LogWarning(ex,
                                "[ROUTE] Failed to deliver {ErrorType} failure to sender {Sender} {Transport}",
                                errorType, delivery.Sender, transport);
                    });
        }

        // The NACK leg for a POD-PROCESS sender: the directed IPodHubGrain call to the silo that claims
        // the sender's host address — the same call BuildPodHubRoute makes for a forward delivery, with
        // the same bounded transient retry. PodHubNotHere is never retried (the claim is the owner's
        // to re-assert, not ours), and for a declared client-hosted type it is the one case the stream
        // still carries.
        IObservable<Unit> DeliverNackOverPodHub() =>
            DeliverNackToGrainObservable(
                    () => grainFactory.GetGrain<IPodHubGrain>(senderPath).Deliver(failureDelivery),
                    senderPath, delivery.Id, logger)
                .Select(_ =>
                {
                    // CONFIRMED, not "OK": the grain reached the sender's local route table.
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage FAILURE_DELIVER_POD_HUB_OK id={delivery.Id} sender={delivery.Sender} errorType={errorType}");
                    return Unit.Default;
                })
                .Catch<Unit, Exception>(ex => Observable.Defer(() =>
                {
                    RoutingGrainTrace.Write(IsPodHubNotHere(ex)
                        ? $"RoutingGrain.RouteMessage FAILURE_POD_HUB_NOT_HERE id={delivery.Id} sender={delivery.Sender}"
                        : $"RoutingGrain.RouteMessage FAILURE_POD_HUB_FAULT id={delivery.Id} sender={delivery.Sender} ex={ex.Message}");
                    // 🚨 ONE DEAD CONTAINER (issue #2638): nothing in a disposed process can carry
                    // anything, so say that once, at Information, and stop.
                    if (IsScopeTeardown(ex, IsServiceScopeDisposed))
                        return LogUndeliverableNackAfterTeardown(ex);
                    if (IsPodHubNotHere(ex)
                        && meshConfig.ClientHostedAddressTypes.Contains(senderHost.Type)
                        && streamProvider is not null)
                        return PublishFailureOverStream(streamProvider)
                            .Catch<Unit, Exception>(streamEx => LogUndeliverableNack(
                                new AggregateException(
                                    "Neither the directed pod-hub call nor the client-hosted stream publish could carry the NACK.",
                                    ex, streamEx),
                                "the directed pod-hub call, then the client-hosted stream publish"));
                    return AnswerNackToPodHubSenderRefused(
                        ex, delivery, errorType, failureMessage,
                        nackFault => LogUndeliverableNack(nackFault, "the directed pod-hub call (IPodHubGrain.Deliver)"), logger);
                }));

        // The NACK leg for a GRAIN-hosted sender (a per-node hub): resolve the sender's host path the
        // same way the forward leg would, and when it names a real node, deliver the NACK as the
        // directed IMessageHubGrain call every forward message to that hub already takes — with
        // DeliverToGrainObservable's bounded transient retry. A host that does NOT resolve exactly to
        // a node is unreachable for FORWARD traffic too (BuildGrainRoute answers it NotFound), so the
        // NACK is reported undeliverable rather than minting a broken activation per NACK — churn on
        // exactly the path a NotFound storm hammers.
        IObservable<Unit> DeliverNackOverGrainTransport() =>
            pathResolver.ResolveRoute(senderPath)
                .Take(1)
                .Timeout(ResolveTimeout)
                .Catch<AddressResolution?, Exception>(ex =>
                {
                    RoutingGrainTrace.Write(
                        $"RoutingGrain.RouteMessage FAILURE_SENDER_RESOLVE_FAULT id={delivery.Id} sender={delivery.Sender} ex={ex.Message}");
                    return Observable.Return<AddressResolution?>(null);
                })
                .SelectMany(resolution =>
                {
                    if (resolution is null || !string.IsNullOrEmpty(resolution.Remainder))
                        return AnswerNackToSenderWithoutNode(
                            new InvalidOperationException(
                                $"The sender's host address '{senderPath}' is neither a pod-process hub nor a node "
                                + (resolution is null
                                    ? "(it resolves to nothing)"
                                    : $"(closest node '{resolution.Prefix}', remainder '{resolution.Remainder}')")
                                + ", so no directed transport reaches it — forward traffic to it is answered NotFound too."),
                            senderResolved: resolution is not null,
                            delivery, errorType, targetUnserved, failureMessage,
                            noNode => LogUndeliverableNack(
                                noNode, "the sender's path resolution (no node, so no grain call was made)"),
                            logger);
                    return DeliverNackToGrainObservable(
                            () => grainFactory.GetGrain<IMessageHubGrain>(resolution.Prefix)
                                .DeliverMessage(failureDelivery),
                            resolution.Prefix, delivery.Id, logger)
                        .Select(_ =>
                        {
                            // CONFIRMED: the grain call landed on the sender's own hub — the
                            // owner heard its NACK (and, for a TargetUnserved verdict, can now
                            // evict the dead subscriber's server-side stream).
                            RoutingGrainTrace.Write(
                                $"RoutingGrain.RouteMessage FAILURE_DELIVER_GRAIN_OK id={delivery.Id} sender={delivery.Sender} errorType={errorType}");
                            return Unit.Default;
                        })
                        .Catch<Unit, Exception>(grainEx => Observable.Defer(() =>
                        {
                            RoutingGrainTrace.Write(
                                $"RoutingGrain.RouteMessage FAILURE_DELIVER_GRAIN_FAULT id={delivery.Id} sender={delivery.Sender} ex={grainEx.Message}");
                            if (IsScopeTeardown(grainEx, IsServiceScopeDisposed))
                                return LogUndeliverableNackAfterTeardown(grainEx);
                            return LogUndeliverableNack(grainEx, "the node grain call (IMessageHubGrain.DeliverMessage)");
                        }));
                });

        // The client-hosted leg ONLY (see above): probe first so an undeliverable NACK is LOUD, then
        // publish anyway (the probe is check-then-act, and a subscriber that attaches in the gap
        // would otherwise lose an answer we could deliver).
        IObservable<Unit> PublishFailureOverStream(IStreamProvider streams)
        {
            var senderStream = streams.GetStream<IMessageDelivery>(senderPath);
            return HasLiveSubscriber(
                    TryGetSubscriptionManager(streams), senderStream.StreamId, senderPath, logger, SubscriberProbeTimeout)
                .Do(alive =>
                {
                    if (alive)
                    {
                        nackLog.Clear(senderPath);
                        return;
                    }
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage FAILURE_DELIVER_NO_SUBSCRIBER id={delivery.Id} sender={delivery.Sender} errorType={errorType}");
                    if (nackLog.ShouldReport(senderPath, out var suppressedNacks))
                        logger.LogError(
                            "[ROUTE] Cannot deliver the {ErrorType} DeliveryFailure for {DeliveryId} to client-hosted sender {Sender}: "
                            + "no pod-hub activation claims that address AND its stream has no live subscriber, and a "
                            + "NACK has no NACK of its own. {Original}. The "
                            + "original failure was: {FailureMessage}. {Suppressed} earlier undeliverable NACK(s) to "
                            + "this sender since the last such line were logged at Debug.",
                            errorType, delivery.Id, delivery.Sender, DescribeUndeliveredOriginal(delivery), failureMessage, suppressedNacks);
                    else
                        logger.LogDebug(
                            "[ROUTE] Cannot deliver the {ErrorType} DeliveryFailure for {DeliveryId} to client-hosted sender {Sender} "
                            + "(no pod-hub activation, no stream subscriber); windowed — see the Error line for this "
                            + "sender. Original failure: {FailureMessage}",
                            errorType, delivery.Id, delivery.Sender, failureMessage);
                })
                .SelectMany(_ => senderStream.OnNextAsync(failureDelivery).ToObservable())
                .Select(_ =>
                {
                    // 🚨 "Unconfirmed" on purpose: a memory-stream publish with no subscriber succeeds,
                    // so this line cannot tell delivered from discarded. The probe above is what does.
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage FAILURE_DELIVER_OK_UNCONFIRMED id={delivery.Id} sender={delivery.Sender} errorType={errorType}");
                    return Unit.Default;
                });
        }

        // This process's DI container is already disposed (issue #2638), so NO transport in it can
        // carry anything — the second one would fail identically and the AggregateException would
        // name one cause twice. Say it once, name the cause, and stop: Information, because a
        // process finishing its shutdown is not a defect, and the windowing is shared with the two
        // Error shapes below so one dead sender still earns one line per window across all three.
        IObservable<Unit> LogUndeliverableNackAfterTeardown(Exception ex)
        {
            RoutingGrainTrace.Write($"RoutingGrain.RouteMessage FAILURE_DELIVER_AFTER_TEARDOWN id={delivery.Id} ex={ex.Message}");
            if (nackLog.ShouldReport(senderPath, out var suppressedNacks))
                logger.LogInformation(ex,
                    "[ROUTE] Cannot deliver the {ErrorType} DeliveryFailure for {DeliveryId} to sender {Sender}: "
                    + "this process's service container is already disposed, so no transport can be "
                    + "constructed. {Original}. The original "
                    + "failure was: {FailureMessage}. {Suppressed} earlier undeliverable NACK(s) to this "
                    + "sender since the last such line were logged at Debug.",
                    errorType, delivery.Id, delivery.Sender, DescribeUndeliveredOriginal(delivery), failureMessage, suppressedNacks);
            else
                logger.LogDebug(ex,
                    "[ROUTE] Cannot deliver the {ErrorType} DeliveryFailure for {DeliveryId} to sender {Sender} "
                    + "(container disposed); windowed — see the Information line for this sender. "
                    + "Original failure: {FailureMessage}",
                    errorType, delivery.Id, delivery.Sender, failureMessage);
            return Observable.Return(Unit.Default);
        }

        // The owning silo threw, went away mid-call, or the placement could not be made. There is
        // nothing further to try — you cannot NACK a NACK — so the only correct action is to say so
        // at a level that reaches production logs, naming the original failure the sender will now
        // never hear about.
        IObservable<Unit> LogUndeliverableNack(Exception ex, string leg)
        {
            RoutingGrainTrace.Write($"RoutingGrain.RouteMessage FAILURE_DELIVER_FAIL id={delivery.Id} ex={ex.Message}");
            // Same window, same key as the no-subscriber line above: one dead sender earns one
            // full Error line per window across BOTH undeliverable-NACK shapes, with repeats
            // counted rather than shipped.
            if (nackLog.ShouldReport(senderPath, out var suppressedNacks))
                logger.LogError(ex,
                    "[ROUTE] Cannot deliver the {ErrorType} DeliveryFailure for {DeliveryId} to sender {Sender}: "
                    + "no available transport carried it (see the exception for which leg failed). "
                    + "{Original}. The original failure was: "
                    + "{FailureMessage}. {Suppressed} earlier undeliverable NACK(s) to this sender since the "
                    + "last such line were logged at Debug. The carrier leg that failed: {Leg}.",
                    errorType, delivery.Id, delivery.Sender, DescribeUndeliveredOriginal(delivery), failureMessage, suppressedNacks, leg);
            else
                logger.LogDebug(ex,
                    "[ROUTE] Cannot deliver the {ErrorType} DeliveryFailure for {DeliveryId} to sender {Sender} "
                    + "(no available transport carried it); windowed — see the Error line for this sender. "
                    + "Original failure: {FailureMessage}",
                    errorType, delivery.Id, delivery.Sender, failureMessage);
            return Observable.Return(Unit.Default);
        }
    }

    /// <summary>
    /// The memory-stream leg of a route: post the delivery, and make ANY non-delivery — a fault OR
    /// a post that simply never completes — a loud, NACK'd terminal answer for the sender.
    ///
    /// <para>🚨 A dropped stream post has NO downstream response / <see cref="DeliveryFailure"/>
    /// path of its own: the stream-routed hub (<c>messagehub/{partition}</c>, <c>portal/{user}</c>,
    /// <c>cache/…</c>) simply never sees the message. Without surfacing it here the sender's
    /// <c>Observe</c> parks FOREVER → its hub action block hangs → <c>/healthz</c> stops responding
    /// → liveness SIGKILLs the pod (the prod wedge: "Failed to forward message →
    /// messagehub/{partition}" then a silent ~10-min hang). NACK the sender so it fails fast.</para>
    ///
    /// <para>Emits exactly one <see cref="Unit"/> and completes in every case — success, fault, or
    /// timeout — so the caller's pool slot and in-flight count are always released. Static with a
    /// <paramref name="post"/> / <paramref name="scheduler"/> seam so the never-completing case is
    /// deterministically testable without a cluster.</para>
    /// </summary>
    internal static IObservable<Unit> PostToStream(
        IMessageDelivery delivery,
        Func<Task> post,
        string addressPath,
        Address? sender,
        Action<string, ErrorType> postFailureToSender,
        ILogger logger,
        TimeSpan timeout,
        IScheduler? scheduler = null,
        int sizeLimitBytes = MessageSizeGuard.MemoryStreamBlockBytes)
        => Observable.Defer(() =>
        {
            var deliveryId = delivery.Id;

            // 🚨 REFUSE, LOUDLY, WHAT PROVABLY CANNOT COME OFF THIS QUEUE — issue #1890.
            //
            // Orleans caches memory-stream messages in fixed 1 MiB blocks and a message must fit
            // one whole block, so a bigger payload is undeliverable by construction. Posting it
            // anyway SUCCEEDS right here and fails on the CONSUMING side, inside
            // PersistentStreamPullingAgent's retry loop, as an ArgumentOutOfRangeException naming
            // a queue id and nothing else — no target, no message type, no delivery id, no sender.
            // That retry cannot converge (the size is a property of the message, not of the
            // attempt), so the message is lost and the caller waits out its own timeout with
            // nothing logged that could find the producer. This is the same class of non-delivery
            // the bound below exists for, and it gets the same answer: terminate, say exactly what
            // was dropped and how big it was, and NACK the sender.
            //
            // Refusing cannot break anything that works: the bound IS Orleans' own, so everything
            // it rejects was already being dropped. It is deliberately not an exact admission test
            // — see MessageSizeGuard.
            if (MessageSizeGuard.IsOversized(delivery, sizeLimitBytes, out var payloadBytes))
            {
                var refusal = MessageSizeGuard.Describe(
                    delivery, addressPath, payloadBytes, sizeLimitBytes);
                logger.LogError(
                    "[ROUTE] REFUSED oversized stream-routed delivery to {Address}: {Bytes} bytes "
                    + "against the {Limit}-byte Orleans memory-stream limit ({DeliveryId}, sender "
                    + "{Sender}) — NOT posted, because the stream's pulling agent would reject and "
                    + "retry it forever while it was never delivered. {Refusal}",
                    addressPath, payloadBytes, sizeLimitBytes, deliveryId, sender, refusal);
                RoutingGrainTrace.Write(
                    $"RoutingGrain.RouteMessage MEMORY_STREAM_REFUSED_OVERSIZED addr={addressPath} id={deliveryId} bytes={payloadBytes}");
                postFailureToSender(refusal, ErrorType.Rejected);
                return Observable.Return(Unit.Default);
            }

            return PostToStreamCore(
                post, addressPath, deliveryId, sender, postFailureToSender, logger, timeout, scheduler);
        });

    /// <summary>
    /// The post itself, once <see cref="PostToStream"/> has established the delivery CAN be
    /// carried: issue it, bound it, and turn a fault or a non-completion into a NACK'd terminal.
    /// </summary>
    private static IObservable<Unit> PostToStreamCore(
        Func<Task> post,
        string addressPath,
        string deliveryId,
        Address? sender,
        Action<string, ErrorType> postFailureToSender,
        ILogger logger,
        TimeSpan timeout,
        IScheduler? scheduler)
        => Observable.Defer(() => post().ToObservable())
            // 🚨 THE GUARD MUST BE DISTINGUISHABLE FROM WHAT IT GUARDS — issue #2322.
            //
            // The bare `.Timeout(timeout, scheduler)` overload raises a plain TimeoutException, and
            // so does the thing it is bounding: the post's only await is a grain call to
            // IMemoryStreamQueueGrain.Enqueue, which Orleans bounds at its own 30 s ResponseTimeout.
            // Two different facts, one type — so the Catch below could not tell them apart and
            // printed the GUARD's value for both. Prod therefore said "did not complete within
            // 00:01:00" about a leg that had died, and reported promptly, at ~30 s, naming the
            // wedged queue-grain activation. That wrong number sent a triage looking for a double
            // publish and 30 s of avoidable latency; there is neither.
            //
            // The `other` overload lets the guard raise its OWN exception, so the two are
            // distinguishable by type instead of by hope. It still derives from TimeoutException, so
            // every classifier above this line (IsTransientFailure, ClassifyDeliveryException) reads
            // it exactly as before.
            .Timeout(timeout,
                Observable.Throw<Unit>(new StreamPostGuardTimeoutException(addressPath, timeout)),
                scheduler ?? Scheduler.Default)
            .Do(_ => RoutingGrainTrace.Write($"RoutingGrain.RouteMessage MEMORY_STREAM_OK id={deliveryId}"))
            .Catch<Unit, Exception>(ex =>
            {
                RoutingGrainTrace.Write($"RoutingGrain.RouteMessage MEMORY_STREAM_FAULT id={deliveryId} ex={ex.Message}");
                string reason;
                if (ex is StreamPostGuardTimeoutException)
                {
                    // OUR bound fired: the post never completed AND never faulted. Its only await is
                    // a grain call Orleans already bounds at 30 s, so reaching this is not slowness —
                    // the leg is dead somewhere the transport's own bound cannot see. Loud, because a
                    // delivery that neither lands nor reports is exactly the silent hang #1028 was
                    // made of.
                    logger.LogError(ex,
                        "[ROUTE] Stream-routed forward to {Address} did not complete within {Timeout} and never "
                        + "faulted — the post is not going to land; surfacing DeliveryFailure to sender {Sender}",
                        addressPath, timeout, sender);
                    reason = $"the post did not complete within {timeout}";
                }
                else if (ex is TimeoutException)
                {
                    // The TRANSPORT's own bound fired, INSIDE our guard — Orleans' 30 s response
                    // timeout on IMemoryStreamQueueGrain.Enqueue. Its message names the real budget,
                    // the queue-grain activation and the correlation id, which is the whole
                    // diagnostic; the guard's value would say nothing true about it. Error, not
                    // Warning: an unresponsive queue grain is not self-limiting (#2322).
                    logger.LogError(ex,
                        "[ROUTE] Stream-routed forward to {Address} faulted on the transport's OWN timeout, "
                        + "inside this router's {Timeout} guard — surfacing DeliveryFailure to sender {Sender}: {Detail}",
                        addressPath, timeout, sender, ex.Message);
                    reason = ex.Message;
                }
                else
                {
                    logger.LogWarning(ex,
                        "[ROUTE] Stream-routed forward to {Address} faulted — surfacing DeliveryFailure to sender {Sender}",
                        addressPath, sender);
                    reason = ex.Message;
                }
                postFailureToSender($"Stream-routed delivery to '{addressPath}' failed: {reason}", ErrorType.Failed);
                return Observable.Return(Unit.Default);
            });

    internal static Address GetHostAddress(Address address)
    {
        if (address.Host != null)
        {
            var host = GetHostAddress(address.Host);
            if (host.Type == AddressExtensions.MeshType)
                return address with { Host = null };
            return host;
        }
        return address;
    }

    /// <summary>
    /// Delivers to the resolved node-hub grain, RETRYING on a TRANSIENT Orleans rejection so a grain
    /// that is mid-<c>DeactivateOnIdle</c> (which answers <see cref="global::Orleans.Runtime.OrleansMessageRejectionException"/>
    /// "invalid activation") gets re-delivered to a FRESH activation rather than dead-ending. Each retry
    /// re-subscribes the cold <paramref name="grainCall"/>, which re-resolves the grain → Orleans creates a
    /// new instance once the prior one finished its bounded (≤5 s) deactivation. The default retry window
    /// (~10 s) outlasts that deactivation yet finishes well inside the caller's 60 s SubscribeRequest
    /// timeout, so the request succeeds and the <c>MeshNodeStreamCache</c> never caches a faulted entry —
    /// the prod "Subscribing to {path}…" wedge.
    ///
    /// <para>On a NON-transient grain fault, or once transient retries are exhausted, NACKs the sender via
    /// <paramref name="postFailureToSender"/> so its <c>Observe(...)</c> fires a fast, deterministic
    /// <c>OnError</c> — never a silent drop the caller waits 60 s on. Fire-and-forget (the chain self-completes
    /// within the bounded window); <paramref name="backoff"/> / <paramref name="scheduler"/> are seams for
    /// deterministic tests.</para>
    /// </summary>
    internal static IDisposable DeliverToGrainWithRetry(
        Func<Task<IMessageDelivery>> grainCall,
        string grainKey,
        string addressPath,
        string deliveryId,
        Action<string, ErrorType> postFailureToSender,
        ILogger logger,
        int maxRetries = 6,
        Func<int, TimeSpan>? backoff = null,
        IScheduler? scheduler = null,
        Func<string, string?>? resolveActivationError = null,
        Func<bool>? scopeDisposed = null)
        => DeliverToGrainRoute(
                grainCall, grainKey, addressPath, deliveryId, postFailureToSender, logger,
                maxRetries, backoff, scheduler, resolveActivationError, scopeDisposed)
            .Subscribe(
                _ => { },
                ex => logger.LogError(ex,
                    "[ROUTE] Grain {GrainKey} delivery leg faulted past its own NACK arm ({DeliveryId})",
                    grainKey, deliveryId));

    /// <summary>
    /// The delivery as ONE COLD LEG — the grain call with its transient retry, the result arm
    /// (a <c>Failed</c> result NACKs the sender with the verdict the owning hub recorded) and the
    /// fault arm (classified, then NACK'd) — emitting exactly one <see cref="Unit"/> and completing
    /// once the delivery has LANDED or been NACK'd. Never faults past its NACK arm by design; the
    /// subscriber's error arm exists so that a NACK that itself throws is still reported.
    ///
    /// <para>🚨 <b>Issue #2638 — a leg, not a detached side effect.</b> <see cref="BuildGrainRoute"/>
    /// composes this INTO the route observable, so the route's in-flight slot, the
    /// <see cref="RoutingQuiescence"/> gauge the silo stop holds on, and the routing pool's drain
    /// all cover the delivery, its ≤6 retry timers and its NACK. <see cref="DeliverToGrainWithRetry"/>
    /// is the fire-and-forget subscription of the same leg, kept for the pure tests that drive it.</para>
    /// </summary>
    /// <summary>
    /// 🚨 REFUSE, LOUDLY, WHAT PROVABLY CANNOT BE WRITTEN TO AN ORLEANS FRAME — issue #2897.
    ///
    /// <para>The producer-side twin of the memory-stream refusal in <see cref="PostToStream"/>, for
    /// the two FORWARD grain legs (<see cref="BuildGrainRoute"/>'s <c>IMessageHubGrain</c> call and
    /// <see cref="BuildPodHubRoute"/>'s <c>IPodHubGrain</c> call). Dispatching a body over
    /// <c>MaxMessageBodySize</c> does not fail this delivery politely: Orleans throws
    /// <c>InvalidMessageFrameException</c> out of <c>Connection.ProcessOutgoing</c>, the
    /// silo-to-silo connection is torn down, every unrelated message queued on it is collateral,
    /// and the reconnect re-sends the same undeliverable body — a loop that cannot converge,
    /// because the size is a property of the message and not of the attempt.</para>
    ///
    /// <para>Refusing cannot break anything that works: the bound is the transport's own, so
    /// everything it rejects was already being dropped — only silently, and while taking a shared
    /// connection down with it. NACKs the sender terminally (<see cref="ErrorType.Rejected"/>) so
    /// its <c>Observe(...)</c> fires <c>OnError</c> instead of waiting out its budget on a message
    /// that will never land.</para>
    ///
    /// <para>Returns a completed leg when the delivery is refused, and <c>null</c> when it fits and
    /// the caller should dispatch — pure and static, so both the decision and its wording are
    /// asserted without a cluster.</para>
    /// </summary>
    internal static IObservable<Unit>? RefuseOversizedGrainDispatch(
        IMessageDelivery delivery,
        string addressPath,
        string grainKey,
        Action<string, ErrorType> postFailureToSender,
        ILogger logger,
        int limitBytes)
    {
        if (!MessageSizeGuard.IsOversized(delivery, limitBytes, out var payloadBytes))
            return null;

        var refusal = MessageSizeGuard.DescribeGrainDispatch(
            delivery, addressPath, payloadBytes, limitBytes);
        logger.LogError(
            "[ROUTE] REFUSED oversized grain-routed delivery to {Address}: {Bytes} bytes against "
            + "the {Limit}-byte Orleans MaxMessageBodySize ({DeliveryId}, grainKey {GrainKey}, "
            + "sender {Sender}) — NOT dispatched, because Orleans would refuse the frame and tear "
            + "down the silo-to-silo connection, losing every unrelated message queued on it and "
            + "then retrying the same undeliverable body. {Refusal}",
            addressPath, payloadBytes, limitBytes, delivery.Id, grainKey, delivery.Sender, refusal);
        RoutingGrainTrace.Write(
            $"RoutingGrain.RouteMessage GRAIN_REFUSED_OVERSIZED addr={addressPath} id={delivery.Id} bytes={payloadBytes}");
        postFailureToSender(refusal, ErrorType.Rejected);
        return Observable.Return(Unit.Default);
    }

    internal static IObservable<Unit> DeliverToGrainRoute(
        Func<Task<IMessageDelivery>> grainCall,
        string grainKey,
        string addressPath,
        string deliveryId,
        Action<string, ErrorType> postFailureToSender,
        ILogger logger,
        int maxRetries = 6,
        Func<int, TimeSpan>? backoff = null,
        IScheduler? scheduler = null,
        Func<string, string?>? resolveActivationError = null,
        Func<bool>? scopeDisposed = null)
    {
        return DeliverToGrainObservable(grainCall, grainKey, deliveryId, logger, maxRetries, backoff, scheduler)
            .Do(
                result =>
                {
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage GRAIN_CALL_OK id={deliveryId} grainKey={grainKey} state={result.State}");
                    if (result.State == MessageDeliveryState.Failed)
                    {
                        // 🚨 ANSWER ONCE. FailedAndNacked DECLARES that the failing site already posted
                        // its own DeliveryFailure — which MessageService.NackThroughParent does on every
                        // targeted hub disposal (recycle, node delete). A second NACK from here gives ONE
                        // request TWO answers, and Observe resolves on whichever lands first, so the
                        // caller's verdict becomes a coin toss even once both sites classify correctly.
                        // Same rule, same signal, as MessageService.ReportRoutingFailure.
                        if (result.SenderWasNacked)
                        {
                            RoutingGrainTrace.Write($"RoutingGrain.RouteMessage GRAIN_CALL_FAILED_ALREADY_NACKED id={deliveryId} grainKey={grainKey}");
                            logger.LogDebug(
                                "[ROUTE] Grain {GrainKey} returned Failed and had ALREADY answered the sender — not NACKing twice",
                                grainKey);
                            return;
                        }

                        // The owning grain resolved but could NOT service the delivery (unmaterializable /
                        // unregistered node type, failed activation, access denial). Surface as a
                        // DeliveryFailure so the caller gets a fast, deterministic OnError instead of parking.
                        // GetFailureMessage, not a raw `is string` test: Properties values come back
                        // re-materialised from JSON, so the text can arrive as an untyped JsonElement.
                        // Losing it here costs twice — the sender loses its diagnostic AND the
                        // classification below loses the phrase its fallback rule matches on.
                        var failMsg = result.GetFailureMessage()
                            ?? $"Delivery to '{addressPath}' failed at its owning hub.";

                        // 🚨 CARRY the verdict the owning hub recorded; NEVER re-decide it here. This line
                        // read `ErrorType.Failed` — terminal, unconditionally — and that is issue #2346.
                        //
                        // Three layers below this one classify carefully and every one of those verdicts
                        // died here: MessageService's intake gate answers a disposal race with
                        // ShuttingDown (#2350), and MessageHubGrain.DeliverMessage classifies its own two
                        // arms (Unavailable for an activation fault #1693, ShuttingDown for "hub disposed
                        // before delivery"). This is the ONLY site that reports them, because
                        // RouteMessage returns Forwarded unconditionally and delivers on a background
                        // route — so the client-side classifier in OrleansRoutingService.DispatchObservable
                        // never sees a Failed result for a grain-routed address and could not run.
                        //
                        // That is why OrleansMeshTests.HubWorksAfterDisposal kept failing in ~2.4 s with
                        // the exact text "Hub is shutting down" raised INSIDE the retry that matches
                        // ShuttingDown — on branches carrying both earlier fixes.
                        //
                        // The FALLBACK is the shared text rule, not the terminal default: a delivery that
                        // crossed a hub boundary arrives with Properties values re-materialised from JSON,
                        // so a recorded verdict can legitimately be unreadable here. ClassifyRoutedFailure
                        // is the same rule AreaErrorClassifier.IsTransientHubFailure and
                        // MeshNodeStreamCache.IsTransientOwnerFailure already apply, so all four layers
                        // agree; everything it does not recognise stays terminal, which keeps "No node
                        // found" authoritative.
                        var failureErrorType = result.GetFailureErrorType(
                            OrleansRoutingService.ClassifyRoutedFailure(failMsg));
                        logger.LogWarning("[ROUTE] Grain {GrainKey} returned Failed: {Error} (as {ErrorType})",
                            grainKey, failMsg, failureErrorType);
                        postFailureToSender(failMsg, failureErrorType);
                    }
                })
            .Select(_ => Unit.Default)
            .Catch<Unit, Exception>(
                ex =>
                {
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage GRAIN_CALL_FAULT id={deliveryId} grainKey={grainKey} ex={ex.Message}");
                    // 🚨 Defect 3 (issue #464): exhausted transient retries against a grain stuck in a
                    // persistent activation-fault loop throw the RAW Orleans rejection
                    // ("DeactivateOnIdle was called … Rejecting now") — Orleans internals that HIDE the
                    // real cause. The grain recorded the true activation error (a compilation failure,
                    // a missing config) into the failure registry on each faulted activation; prefer
                    // THAT so the sender's Observe fires OnError with an actionable, deterministic
                    // message and the GUI resubscribe loop stops spinning on Orleans noise.
                    var activationError = resolveActivationError?.Invoke(grainKey);
                    var detail = string.IsNullOrEmpty(activationError) ? ex.Message : activationError;
                    // 🚨 CLASSIFY — this line read ErrorType.Failed unconditionally, which is the same
                    // defect #2346/#2451 removed from the result arm above and left standing here.
                    // 🚨 `activationError` IS the discriminator this classifier needs (review on
                    // #4914): non-empty means the registry holds a real activation error for this
                    // grain, i.e. the persistent fault loop above — which emits the SAME Orleans
                    // rejection text as an ordinary idle deactivation and must stay terminal.
                    var errorType = ClassifyDeliveryException(
                        ex, scopeDisposed, activationErrorRecorded: !string.IsNullOrEmpty(activationError));
                    logger.LogWarning(ex,
                        "[ROUTE] Grain {GrainKey} delivery failed after transient retries (or a non-transient fault) → NACK sender as {ErrorType}: {Detail}",
                        grainKey, errorType, detail);
                    postFailureToSender($"Delivery to '{addressPath}' failed: {detail}", errorType);
                    return Observable.Return(Unit.Default);
                });
    }

    /// <summary>
    /// The cold, awaitable retry observable underlying <see cref="DeliverToGrainWithRetry"/> — a single
    /// grain delivery that re-invokes <paramref name="grainCall"/> on each TRANSIENT rejection (so Orleans
    /// re-resolves placement, activating a fresh instance where one is needed), throws the last exception
    /// once retries are exhausted / on a non-transient fault, and otherwise emits the grain's result. Split
    /// out so tests can drive it deterministically through the one sanctioned bridge, <c>.Await(ct)</c>
    /// (never <c>.ToTask()</c>, which is banned in <c>src/</c> and <c>test/</c> alike).
    ///
    /// <para>Grain-type agnostic by construction (<paramref name="grainCall"/> is a bare
    /// <c>Func&lt;Task&lt;IMessageDelivery&gt;&gt;</c>), so <see cref="BuildGrainRoute"/> uses it for
    /// <c>IMessageHubGrain.DeliverMessage</c> and <see cref="BuildPodHubRoute"/> uses it for
    /// <c>IPodHubGrain.Deliver</c> (issue #2299) — one retry-with-fresh-resolve primitive for both
    /// forward legs, so a transient rejection is handled identically regardless of which transport the
    /// destination hub happens to use.</para>
    /// </summary>
    internal static IObservable<IMessageDelivery> DeliverToGrainObservable(
        Func<Task<IMessageDelivery>> grainCall,
        string grainKey,
        string deliveryId,
        ILogger logger,
        int maxRetries = 6,
        Func<int, TimeSpan>? backoff = null,
        IScheduler? scheduler = null,
        int placementTimeoutResends = 0)
    {
        var sch = scheduler ?? Scheduler.Default;
        var delay = backoff ?? (attempt => TimeSpan.FromMilliseconds(Math.Min(250 * Math.Pow(2, attempt), 3_000)));

        // Defer keeps grainCall COLD so every RetryWhen re-subscribe re-invokes it (fresh grain
        // reference → fresh activation). Never Observable.FromAsync — see AsynchronousCalls.md.
        return Observable.Defer(() => grainCall().ToObservable())
            .RetryWhen(errors => errors
                .Select((ex, i) => (Exception: ex, Attempt: i,
                    PlacementTimeouts: OrleansRoutingService.IsPlacementTimeout(ex, grainKey) ? 1 : 0))
                .Scan((previous, next) => next with
                {
                    PlacementTimeouts = previous.PlacementTimeouts + next.PlacementTimeouts
                })
                .SelectMany(t =>
                {
                    // 🚨 IsResendableDeliveryFailure, NOT IsTransientFailure — issue #1172. The
                    // predicate that decides whether to SEND THE DELIVERY AGAIN is narrower than the
                    // one that decides whether the fault is transient, by exactly the response-timeout
                    // class, because neither grain call below carries an idempotency key. See
                    // OrleansRoutingService.IsResendableDeliveryFailure for the whole argument.
                    // The one timeout that IS safe to send again is a PLACEMENT timeout: the call never
                    // left this silo (#9473). It costs 30 s per attempt, so it has its own small
                    // budget, and that is zero unless the caller asked for one.
                    var mayResend = OrleansRoutingService.IsPlacementTimeout(t.Exception, grainKey)
                        ? t.PlacementTimeouts <= placementTimeoutResends
                        : IsResendableDeliveryFailure(t.Exception);
                    if (t.Attempt >= maxRetries || !mayResend)
                        return Observable.Throw<long>(t.Exception);
                    var d = delay(t.Attempt);
                    RoutingGrainTrace.Write($"RoutingGrain.RouteMessage GRAIN_CALL_RETRY id={deliveryId} grainKey={grainKey} attempt={t.Attempt + 1} delayMs={d.TotalMilliseconds}");
                    logger.LogDebug(t.Exception,
                        "[ROUTE] Transient grain rejection delivering to {GrainKey} (likely mid-deactivation), attempt {Attempt}/{Max}, retrying in {Delay}ms",
                        grainKey, t.Attempt + 1, maxRetries, d.TotalMilliseconds);
                    return Observable.Timer(d, sch);
                }));
    }

    /// <summary>
    /// <see cref="DeliverToGrainObservable"/> for a NACK: it is also sent once more after a PLACEMENT
    /// timeout (issue #9473).
    ///
    /// <para>There is no NACK for a NACK. When one is dropped, the sender hears nothing and waits out
    /// its whole request budget. A placement timeout happens before the message is addressed to any silo
    /// (<see cref="OrleansRoutingService.IsPlacementTimeout"/>), typically because the directory lookup
    /// hung on a silo that was leaving, so a second attempt cannot duplicate anything and usually finds
    /// the membership settled. ONE, because each attempt can take the full 30 s placement budget; a
    /// second placement timeout is reported at Error like any other undeliverable NACK.</para>
    ///
    /// <para>Forward deliveries keep a budget of zero: their sender gets a verdict either way.</para>
    /// </summary>
    internal static IObservable<IMessageDelivery> DeliverNackToGrainObservable(
        Func<Task<IMessageDelivery>> grainCall,
        string grainKey,
        string deliveryId,
        ILogger logger,
        Func<int, TimeSpan>? backoff = null,
        IScheduler? scheduler = null) =>
        DeliverToGrainObservable(
            grainCall, grainKey, deliveryId, logger, backoff: backoff, scheduler: scheduler,
            placementTimeoutResends: 1);

    /// <summary>
    /// 🚨 <b>May this DELIVERY be sent again? — issue #1172.</b> The gate on
    /// <see cref="DeliverToGrainObservable"/>'s <c>RetryWhen</c>, and the only predicate any
    /// re-send of <c>IMessageHubGrain.DeliverMessage</c> / <c>IPodHubGrain.Deliver</c> may consult.
    ///
    /// <para>Narrower than <see cref="IsTransientFailure"/> by exactly the response-timeout class:
    /// a REJECTION means the callee refused and holds nothing, so re-invoking the call re-resolves
    /// placement and the message lands on a fresh activation (#2314, the case this retry exists for);
    /// a TIMEOUT means the callee accepted the request and has not answered yet, so re-sending
    /// DUPLICATES a delivery nothing on the receive path can recognise as a repeat. The full
    /// argument, the amplification it produced under CPU starvation, and why declining to re-send
    /// suppresses nothing, are on
    /// <see cref="OrleansRoutingService.IsResendableDeliveryFailure"/>.</para>
    ///
    /// <para>🚨 <b>Do NOT collapse this back into <see cref="IsTransientFailure"/>.</b> That one is
    /// still the right answer to "is this fault transient" and is pinned as such by
    /// <c>OrleansDirectoryInstabilityClassificationTest</c> and
    /// <c>StreamPostTimeoutAttributionTest</c>; the three predicates here form a deliberate ladder —
    /// <see cref="IsTransientFailure"/> (is another attempt conceivable) ⊇ this one (may we send the
    /// same delivery again) ⊇ <see cref="ClassifyDeliveryException"/>'s transient set (should the
    /// SENDER keep its unbounded recovery armed).</para>
    /// </summary>
    /// <param name="ex">The exception the delivery attempt faulted with.</param>
    /// <returns><c>true</c> when the delivery may be sent again.</returns>
    internal static bool IsResendableDeliveryFailure(Exception ex) =>
        !OrleansRoutingService.IsResponseTimeout(ex) && IsTransientFailure(ex);

    /// <summary>
    /// A failure that should be RETRIED because a later attempt is likely to succeed — chiefly an Orleans
    /// rejection from a grain that is mid-<c>DeactivateOnIdle</c> ("invalid activation. Rejecting now"),
    /// plus the usual transport-level timeouts. Mirrors <c>OrleansRoutingService.IsTransientFailure</c>.
    ///
    /// <para>🚨 <b>This is NOT the gate on the delivery retry any more — issue #1172.</b> It answers
    /// "is this fault transient", which is a weaker question than "may this request be sent again":
    /// a timed-out request is still sitting in the callee's queue. The retry gates on
    /// <see cref="IsResendableDeliveryFailure"/>; this predicate is kept because the classification
    /// itself is correct and is pinned by tests that read it as a statement about the FAULT.</para>
    /// </summary>
    internal static bool IsTransientFailure(Exception ex) =>
        // 🚨 The SAME predicate as OrleansRoutingService.IsTransientFailure, not a near-copy of it.
        // The two used to differ by exactly SocketException/HttpRequestException — this copy lacked
        // them, so a grain call that failed at the socket was a TERMINAL DeliveryFailure here and a
        // retried one there — and this one walked only InnerException, missing a rejection at any
        // aggregate index but 0. The bare-OrleansException-from-the-directory case (#1742 / #2357)
        // is IsDirectoryUnstable's, inside the forwarded predicate.
        OrleansRoutingService.IsTransientFailure(ex);

    /// <summary>
    /// How a routing failure that arrived as an EXCEPTION should be classified for the sender.
    ///
    /// <para>🚨 Both exception arms in this file used to hard-code <see cref="ErrorType.Failed"/> —
    /// TERMINAL, unconditionally — which is the same defect #2346/#2451 removed from the neighbouring
    /// <c>result.State == Failed</c> arm and left standing here. It matters for exactly the reason
    /// that fix records: the consumers with their own recovery machinery
    /// (<c>SynchronizationStream</c>'s resubscribe latch, <c>MeshNodeStreamCache</c>'s transient-owner
    /// rule) RIDE OUT <see cref="ErrorType.ShuttingDown"/> and TEAR DOWN on
    /// <see cref="ErrorType.Failed"/>. So a rolling deploy — a silo leaving, the grain directory
    /// mid-handoff, the connection to a departing pod dropping — permanently tore down live mirrors
    /// that would have resumed seconds later, and the user-visible shape of that is a reply that
    /// never arrives.</para>
    ///
    /// <para>🚨 <b>Deliberately NARROWER than <see cref="IsTransientFailure"/>, and the difference
    /// is load-bearing.</b> That predicate answers "is another attempt worth making <i>right
    /// now</i>", which is safe to say generously — it is bounded by a retry budget. This one answers
    /// "should the SENDER keep its recovery machinery armed", which is unbounded on the other side:
    /// a consumer told <see cref="ErrorType.ShuttingDown"/> resubscribes. So a bare
    /// <see cref="TimeoutException"/> — a target that did not answer across the WHOLE retry budget,
    /// i.e. plausibly wedged rather than restarting — must stay terminal, or the answer becomes a
    /// resubscribe storm against a hub that never comes back (the 2026-06-08 production shape).
    /// Only the two conditions that ARE a lifecycle transition by construction qualify: the grain
    /// directory mid-handoff, and the host going away.</para>
    ///
    /// <para>🚨 <b>One path is exempt from "timeouts are terminal": a layout-area VIEW</b> (policy
    /// <c>area-view-reopens-on-deadline-miss</c>, issues #5599 and #5714). This verdict is unchanged
    /// and still <see cref="ErrorType.Failed"/>, so every consumer with UNBOUNDED recovery still
    /// tears down. The view instead opens a FRESH area stream after a deadline miss, at most once per
    /// 30 s per open view (<c>MeshWeaver.Layout.AreaStreamReopen</c>), so it renders the owner's
    /// next frame rather than staying on "Area unavailable" until a reload. That pacing is what
    /// keeps the resubscribe storm described above out of reach: a hung owner costs one
    /// <c>SubscribeRequest</c> per 30 s per open view, never a loop.</para>
    ///
    /// <para>Anything this does not recognise stays terminal, so a genuine defect is still reported
    /// as one.</para>
    /// </summary>
    /// <param name="ex">The exception the delivery attempt faulted with.</param>
    /// <returns>The <see cref="ErrorType"/> the sender's NACK should carry.</returns>
    /// <param name="scopeDisposed">Probe for "this process's DI container is gone" — see
    /// <see cref="IsScopeTeardown"/>. Null (the default) keeps the pre-#2638 answer for callers that
    /// have no container to probe, such as a pure classification test.</param>
    internal static ErrorType ClassifyDeliveryException(
        Exception ex, Func<bool>? scopeDisposed = null, bool activationErrorRecorded = true) =>
        OrleansRoutingService.IsDirectoryUnstable(ex)
        || IsShutdownShaped(ex)
        || IsDeactivatedActivation(ex, activationErrorRecorded)
        || IsScopeTeardown(ex, scopeDisposed)
            ? ErrorType.ShuttingDown
            : ErrorType.Failed;

    /// <summary>
    /// The same classification for the POD-HUB leg, where the one ambiguity
    /// <see cref="IsDeactivatedActivation"/> guards against <b>cannot arise</b> — issue #2299.
    ///
    /// <para><b>The defect this closes.</b> <see cref="ClassifyDeliveryException"/> defaults
    /// <c>activationErrorRecorded</c> to <c>true</c> — "assume the worse case" — so a caller that
    /// cannot consult <see cref="GrainActivationFailureRegistry"/> leaves the verdict TERMINAL.
    /// <see cref="BuildPodHubRoute"/> is such a caller, and it passed the default: the
    /// deactivated-activation arm was therefore unreachable on this leg, and the very shape it was
    /// written for — Orleans' <c>… after "DeactivateOnIdle was called." to invalid activation.
    /// Rejecting now.</c> — kept being reported as <see cref="ErrorType.Failed"/>. That is the
    /// verdict production printed verbatim on this leg, and #2299's own evidence is almost entirely
    /// this shape (947 occurrences, all of the newest samples). So the predicate existed, was
    /// correct, and was inert exactly where the fault lives.</para>
    ///
    /// <para><b>Why <c>false</c> is a FACT here, not an assumption.</b> The registry is documented
    /// as holding the last activation failure "for each per-node-hub grain" and is written only by
    /// <c>MessageHubGrain</c>. The ambiguity it resolves is a per-node hub in a PERSISTENT
    /// activation-fault loop — a NodeType whose compile cannot materialise a hub configuration, so
    /// the activation faults instantly and every delivery lands in a deactivation window. A
    /// <see cref="PodHubGrain"/> has no NodeType, no configuration to materialise and no such loop:
    /// its <c>OnActivateAsync</c> deliberately never throws (the refusal is the CALL's answer,
    /// <see cref="PodHubNotHereException"/>), so it never records an activation error and never
    /// could. An "invalid activation" rejection from this grain is therefore always the idle
    /// deactivation it requested of itself, which is a lifecycle transition by construction — the
    /// bar <see cref="ClassifyDeliveryException"/> sets.</para>
    ///
    /// <para><b>What the corrected verdict buys.</b> The consumers that carry their own recovery
    /// machinery (<c>SynchronizationStream</c>'s resubscribe latch, <c>MeshNodeStreamCache</c>'s
    /// transient-owner rule) RIDE OUT <see cref="ErrorType.ShuttingDown"/> and TEAR DOWN on
    /// <see cref="ErrorType.Failed"/>. The newest #2299 sample's sender is an agent thread, so the
    /// terminal verdict ended one agent round that the address's next claim would have served.</para>
    ///
    /// <para>🚨 <b>Nothing else is widened.</b> Every other arm is evaluated unchanged, and a
    /// rejection that is not one of the recognised shapes stays terminal — so a genuine defect on
    /// this leg is still reported as one. The delivery-driven re-activation bounce recorded on
    /// #2299 is prevented at its source in <see cref="PodHubGrain.Deliver"/>; this classifier still
    /// covers a real owner handoff or a silo departure while a delivery is in flight.</para>
    /// </summary>
    /// <param name="ex">The exception the pod-hub delivery attempt faulted with.</param>
    /// <param name="scopeDisposed">Probe for "this process's DI container is gone" — see
    /// <see cref="IsScopeTeardown"/>.</param>
    /// <returns>The <see cref="ErrorType"/> the sender's NACK should carry.</returns>
    internal static ErrorType ClassifyPodHubDeliveryException(
        Exception ex, Func<bool>? scopeDisposed = null) =>
        ClassifyDeliveryException(ex, scopeDisposed, activationErrorRecorded: false);

    /// <summary>
    /// <see cref="BuildPodHubRoute"/>'s terminal arm, as ONE tested function: the delivery call
    /// failed for real (transient retries exhausted, or a non-transient fault), so classify it,
    /// log it at the level the verdict deserves, and NACK the sender.
    ///
    /// <para>🚨 <b>Why it is a function rather than three lines at the call site.</b> The defect
    /// this arm was fixed for — see <see cref="ClassifyPodHubDeliveryException"/> — was an ARGUMENT
    /// THAT WAS NOT WRITTEN at a call site, and a fix pinned only by facts about the classifiers
    /// would have reproduced the same shape one level out: reverting the one line that chooses the
    /// classifier would have left every fact green (review on #5174). Both decisions now live here,
    /// where a test drives the same code production does — capturing the
    /// <paramref name="postFailureToSender"/> verdict and the level handed to
    /// <paramref name="logger"/> — so neither can be changed back silently.</para>
    ///
    /// <para>The two decisions, and what each is for:</para>
    /// <list type="number">
    ///   <item><b>The POD-HUB classifier, not the general one.</b> The general one's
    ///     deactivated-activation arm defaults to the terminal answer for a caller that cannot
    ///     consult the activation-failure registry, which made it inert on this leg — the leg the
    ///     rejection names and where the evidence lives. A silo leaving mid-roll and a directory
    ///     mid-handoff are TRANSIENT, and telling the sender otherwise tears down mirrors that
    ///     would have resumed.</item>
    ///   <item><b>The level follows the verdict.</b> A container that is already gone is not an
    ///     incident to page on — it is this process exiting, and the delivery it could not carry is
    ///     being retried against a live pod by a sender that now correctly reads
    ///     <see cref="ErrorType.ShuttingDown"/>. <c>Error</c> there filed #2638 for a pod that was
    ///     merely finishing. The failure is still reported, at the level it deserves.</item>
    /// </list>
    ///
    /// <para>Returns a completed leg, so the route observable finishes having answered the sender —
    /// it never faults past its own NACK.</para>
    /// </summary>
    /// <param name="ex">The exception the delivery attempt faulted with.</param>
    /// <param name="addressPath">The pod-hub address the delivery was directed to.</param>
    /// <param name="delivery">The delivery being answered — read for its id and its sender.</param>
    /// <param name="postFailureToSender">Posts the NACK: the message and the classified verdict.</param>
    /// <param name="scopeDisposed">Probe for "this process's DI container is gone" — see
    /// <see cref="IsScopeTeardown"/>.</param>
    /// <param name="logger">Logger for the one report this arm makes.</param>
    /// <returns>A completed leg emitting a single <see cref="Unit"/>.</returns>
    internal static IObservable<Unit> AnswerPodHubCallFailure(
        Exception ex,
        string addressPath,
        IMessageDelivery delivery,
        Action<string, ErrorType> postFailureToSender,
        Func<bool>? scopeDisposed,
        ILogger logger)
    {
        RoutingGrainTrace.Write($"RoutingGrain.RouteMessage POD_HUB_FAULT addr={addressPath} id={delivery.Id} ex={ex.Message}");
        var errorType = ClassifyPodHubDeliveryException(ex, scopeDisposed);
        var level = errorType == ErrorType.ShuttingDown ? LogLevel.Information : LogLevel.Error;
        logger.Log(level, ex,
            "[ROUTE] Directed delivery to pod hub {Address} failed — surfacing {ErrorType} DeliveryFailure to sender {Sender}",
            addressPath, errorType, delivery.Sender);
        postFailureToSender($"Delivery to '{addressPath}' failed: {ex.Message}", errorType);
        return Observable.Return(Unit.Default);
    }

    /// <summary>
    /// 🚨 <b>The TARGET GRAIN deactivated while the message was in flight — issue #2299.</b> Orleans
    /// forwards a message whose activation has gone away, and when the forwards are exhausted it
    /// rejects with <c>… after "DeactivateOnIdle was called." to invalid activation. Rejecting
    /// now.</c>
    ///
    /// <para><b>Why it belongs here.</b> The rule this classifier states is that only conditions
    /// that are <i>a lifecycle transition by construction</i> qualify. A grain deactivating on idle
    /// is exactly that — the grain-level analogue of the host going away, which
    /// <see cref="IsShutdownShaped"/> already accepts — and the target re-activates on the next
    /// call. Reported as <see cref="ErrorType.Failed"/> it tore down consumers that carry their own
    /// recovery machinery, which is the damage #2346/#2357 removed for the silo-level shapes and
    /// left standing for this one. Measured on memex 2026-09-17, 191 occurrences against a single
    /// address.</para>
    ///
    /// <para>🚨 <b>This matches Orleans' own message text, which is a weaker signal than a type and
    /// is known to be fragile</b> — the same shape <see cref="OrleansRoutingService.IsDirectoryUnstable"/>
    /// already uses beside it. There is no typed rejection reason to read:
    /// <c>OrleansMessageRejectionException</c> (a subclass of the <c>OrleansException</c> tested
    /// here) carries every rejection kind, and accepting the type alone would classify genuine
    /// refusals as transient — the one direction this file says must
    /// not happen (<i>"Anything this does not recognise stays terminal, so a genuine defect is still
    /// reported as one"</i>). So the test is the narrowest phrase that means "the activation is
    /// gone", and if Orleans re-words it this silently returns to the pre-#2299 answer rather than
    /// misclassifying anything — the safe direction to fail in, and the reason the test beside this
    /// pins the PRODUCTION string verbatim rather than a paraphrase.</para>
    ///
    /// <para>🚨 <b>AND THE TEXT ALONE IS AMBIGUOUS — the SAME rejection means two opposite
    /// things</b> (review on #4914). <see cref="GrainActivationFailureRegistry"/> documents the
    /// other one: a per-node hub in a PERSISTENT activation-fault loop — a broken NodeType compile
    /// that cannot materialise a hub configuration — has an alive window of about zero, so every
    /// delivery lands in a deactivation window and Orleans answers with this exact sentence. That
    /// grain never recovers, and reporting it as a lifecycle transition would hide a real defect
    /// behind a transient NACK.
    ///
    /// <para>So the text is a NECESSARY condition and the registry is the discriminator: the grain
    /// recorded its true activation error on every faulted activation, so
    /// <paramref name="activationErrorRecorded"/> being FALSE is what separates "deactivated on
    /// idle, will be back" from "cannot activate at all". The default is <c>true</c> — assume the
    /// worse case — so a caller that cannot consult the registry leaves the verdict terminal,
    /// exactly as before this predicate existed.</para></para>
    ///
    /// <para>The walk is <see cref="ExceptionChain"/>'s, for the same reason
    /// <see cref="IsScopeTeardown"/> uses it: this arrives through Rx <c>Catch</c> arms and
    /// <c>PostFailure</c>'s two-transport <see cref="AggregateException"/>.</para>
    /// </summary>
    /// <param name="ex">The exception the delivery attempt faulted with.</param>
    /// <param name="activationErrorRecorded">Whether the failure registry holds a real activation
    /// error for this grain — i.e. it is the persistent loop, not an idle deactivation. Defaults to
    /// <c>true</c> at every caller that cannot answer, which keeps the verdict terminal.</param>
    /// <returns><c>true</c> when the target activation was deactivated, not broken.</returns>
    internal static bool IsDeactivatedActivation(Exception ex, bool activationErrorRecorded) =>
        !activationErrorRecorded
        && ExceptionChain.Contains(ex, e =>
            e is global::Orleans.Runtime.OrleansException
            && e.Message.Contains("to invalid activation", StringComparison.Ordinal));

    /// <summary>
    /// 🚨 <b>The routing turn is executing after the process's DI container was disposed — issue
    /// #2638.</b> Orleans builds a grain proxy by resolving its codec provider from the container
    /// (<c>OrleansGeneratedCodeHelper.GetService</c> → <c>the hub's service provider's GetService</c>), so
    /// once the silo host has disposed its root <c>LifetimeScope</c> every remaining delivery — and
    /// every NACK about one — faults with the container's <c>ObjectDisposedException</c> before it reaches
    /// a transport at all.
    ///
    /// <para><b>Why this must not stay terminal.</b> It is a lifecycle transition by construction —
    /// the container is disposed exactly once, at the end of host shutdown, and the target hub comes
    /// back on the surviving pod seconds later. Reported as <see cref="ErrorType.Failed"/> it tears
    /// down every consumer with recovery machinery of its own (<c>SynchronizationStream</c>'s
    /// resubscribe latch, <c>MeshNodeStreamCache</c>'s transient-owner rule), which is exactly the
    /// damage #2346/#2357 removed for the directory-unstable and silo-departing shapes and left
    /// standing for this one. Prod (memex, 2026-08-29) NACK'd a live <c>Planning</c> delivery as
    /// terminal for it.</para>
    ///
    /// <para>🚨 <b>The type test alone is NOT the signal, and that is deliberate</b> — the same
    /// argument <c>MessageHub.IsTerminatedByScopeTeardown</c> makes for #2444. An unrelated disposed
    /// dependency also throws <see cref="ObjectDisposedException"/> and IS a genuine defect; only a
    /// probe that finds the CONTAINER itself no longer resolving turns the type test into a positive
    /// statement about teardown. Without a probe this answers <c>false</c> and nothing changes.</para>
    ///
    /// <para>The walk is <see cref="ExceptionChain"/>'s — the exception GRAPH, not the
    /// <c>InnerException</c> line — because this arrives through Rx <c>Catch</c> arms and
    /// <c>PostFailure</c>'s two-transport <see cref="AggregateException"/>, where which fault sits at
    /// index 0 is a race.</para>
    /// </summary>
    /// <param name="ex">The exception the delivery (or its NACK) faulted with.</param>
    /// <param name="scopeDisposed">Probe: does this process's DI container still resolve?</param>
    /// <returns><c>true</c> when the fault is the process's container going away.</returns>
    internal static bool IsScopeTeardown(Exception ex, Func<bool>? scopeDisposed) =>
        ScopeTeardown.IsScopeTeardown(ex, scopeDisposed);

    /// <summary>
    /// The silo hosting the target is going away — an expected lifecycle event during every roll,
    /// never a defect. Kept beside <see cref="IsTransientFailure"/> because the two answer different
    /// questions: that one decides whether to try AGAIN, this one decides what to TELL the sender
    /// once trying again has run out.
    ///
    /// <para>🚨 <b>The two TYPE tests were the whole rule, and prod's departed-silo rejections carry
    /// neither of them — issue #2299 / #2307.</b> See <see cref="IsDepartedSiloRejection"/> for the
    /// two shapes and why they belong here rather than in a wider predicate.</para>
    ///
    /// <para>The walk is <see cref="ExceptionChain"/>'s, not <c>InnerException</c>'s, for the reason
    /// <see cref="IsScopeTeardown"/> already gives: this arrives through Rx <c>Catch</c> arms and
    /// <c>PostFailure</c>'s two-transport <see cref="AggregateException"/>, where
    /// <c>AggregateException.InnerException</c> yields index 0 ONLY — so a fault carrying the
    /// rejection at any other index was invisible to the old line-walk. That narrowness applied to
    /// the two type tests below as well; widening the walk fixes both at once.</para>
    /// </summary>
    /// <param name="ex">The exception the delivery attempt faulted with.</param>
    /// <returns><c>true</c> when the failure is a silo/host shutdown.</returns>
    internal static bool IsShutdownShaped(Exception ex) =>
        ExceptionChain.Contains(ex, static e =>
            e is global::Orleans.Runtime.SiloUnavailableException
                or global::Orleans.Runtime.OrleansLifecycleCanceledException
            || IsDepartedSiloRejection(e));

    /// <summary>
    /// 🚨 <b>The silo this message was addressed to is GONE — issues #2299 and #2307, which are one
    /// root seen from two logs.</b> A SINGLE-node test (<see cref="IsShutdownShaped"/> owns the
    /// walk).
    ///
    /// <para><b>The two production shapes.</b> Both arrive as
    /// <c>OrleansMessageRejectionException</c>, and neither is a
    /// <see cref="global::Orleans.Runtime.SiloUnavailableException"/>, so the rule this predicate
    /// joins matched neither and the sender was told <see cref="ErrorType.Failed"/>, terminally:</para>
    /// <list type="number">
    ///   <item><b>The endpoint is not listening.</b> <c>Exception while sending message:
    ///     …ConnectionFailedException: Unable to connect to S10.244.4.87:11111:146498551, will retry
    ///     after 585.8766ms</c>, and the socket-level form <c>Unable to connect to endpoint
    ///     S10.244.3.122:11111:147265510. See InnerException ---> SocketConnectionException: …
    ///     Error: HostUnreachable</c> (equally <c>ConnectionRefused</c>). Four of the ten samples
    ///     carried by <c>Admin/_LogIncident/e849e4a7795e0c92</c> (#2299, 191 occurrences) and all
    ///     three newest samples of <c>f367c5512327cc57</c> (#2307, 3959 occurrences, last
    ///     2026-09-19 09:03:41Z).</item>
    ///   <item><b>The generation was superseded.</b> <c>The target silo is no longer active: target
    ///     was S10.244.4.183:11111:146524552, but this silo is S10.244.4.183:11111:146534005</c> —
    ///     the SAME pod address with a NEW generation, named verbatim in #2307's body.</item>
    /// </list>
    ///
    /// <para><b>Why these are a lifecycle transition BY CONSTRUCTION</b> — the bar this classifier
    /// sets, and the reason a bare <see cref="TimeoutException"/> deliberately fails it. A
    /// <c>SiloAddress</c> is GENERATION-STAMPED (<c>S&lt;ip&gt;:&lt;port&gt;:&lt;generation&gt;</c>),
    /// so both shapes are statements about one specific silo INCARNATION, and an incarnation that
    /// refuses connections or has been superseded never answers at that address again. A timeout is
    /// the opposite statement: the silo ACCEPTED the connection and did not answer, i.e. plausibly
    /// wedged, and demoting that would arm a resubscribe against a hub that never comes back.</para>
    ///
    /// <para><b>And the sender's recovery is BOUNDED, which is what makes
    /// <see cref="ErrorType.ShuttingDown"/> safe to say here.</b> The objection this file raises
    /// against a generous rule is that the verdict arms something unbounded on the other side. It
    /// does not: <c>MeshNodeStreamCache</c>'s transient-fault breaker gives a transient claim three
    /// grace failures and then backs re-probes off exponentially (1 s → 60 s cap) precisely because
    /// a STREAK is empirical proof the transient claim was false. So a persistent departed-silo
    /// condition costs a bounded, backing-off retry — against the old answer's cost, which was every
    /// live mirror on that path torn down permanently for a roll.</para>
    ///
    /// <para>🚨 <b>TWO ARMS, and neither of them is the <c>OrleansException</c> BASE.</b> An earlier
    /// revision guarded both phrases on that base, mirroring
    /// <see cref="OrleansRoutingService.IsDirectoryUnstable"/>, and review on #4923 was right that it
    /// is broader than the signal: an application-level <c>OrleansException</c> quoting the same
    /// words — a clustering provider that cannot reach its table, say — is a genuine defect, and
    /// demoting it is the one direction this file says must not happen.</para>
    /// <list type="bullet">
    ///   <item><b>Arm 1 — a TYPE, with no prose at all.</b>
    ///     <c>Orleans.Runtime.Messaging.ConnectionFailedException</c> is thrown only by
    ///     <c>ConnectionManager.GetConnectionAsync(SiloAddress)</c>, so it is only ever about a
    ///     CLUSTER endpoint. That makes the type strictly stronger than the phrase and immune to an
    ///     Orleans re-wording. It is also what covers the mechanism
    ///     <see cref="OrleansRoutingService.IsDirectoryUnstable"/> exists for: Orleans resolves a
    ///     rejection as <c>rejection?.Exception ?? new OrleansMessageRejectionException(…)</c> —
    ///     <b>the CARRIED exception WINS</b> — so the caller can receive this bare, with no rejection
    ///     wrapper anywhere in the graph. Narrowing to the rejection type and stopping there would
    ///     have re-opened #1742/#2357 for this shape.</item>
    ///   <item><b>Arm 2 — the phrase, guarded by the CONCRETE rejection.</b> The
    ///     superseded-generation shape needs it: Orleans rejects that one with NO carried exception,
    ///     so the caller does get <c>OrleansMessageRejectionException</c> and its detail exists only
    ///     as text. The connect shape is covered twice over, because production's wrapper embeds the
    ///     inner's text.</item>
    /// </list>
    ///
    /// <para>🚨 <b>Arm 2 is prose, which is weaker than a type and known to be</b> — the same shape
    /// <see cref="OrleansRoutingService.IsDirectoryUnstable"/> already carries. There is no typed
    /// rejection reason to read, and <c>OrleansMessageRejectionException</c> carries EVERY refusal
    /// kind, so accepting even that type alone would classify genuine refusals as transient. The
    /// phrases are therefore the narrowest ones that mean "that silo incarnation is gone", and they
    /// are pinned against the shipped Orleans build by <c>DepartedSiloClassificationTest</c>: <b>if
    /// that test fails after an Orleans upgrade this arm has gone INERT — repair the phrase, never
    /// delete the test.</b> If Orleans re-words them this quietly returns to the pre-fix answer
    /// rather than misclassifying anything, which is the safe direction to fail in.</para>
    ///
    /// <para><b>The RETRY half needs nothing here</b> — <see cref="IsTransientFailure"/>'s
    /// <c>OrleansMessageRejectionException</c> type test already matches both shapes, so
    /// <see cref="DeliverToGrainObservable"/> has been re-resolving them six times since #2314. This
    /// is only about what the sender is told once that budget is spent.</para>
    /// </summary>
    /// <param name="e">One exception from the graph.</param>
    /// <returns><c>true</c> when Orleans refused the send because the target silo incarnation is gone.</returns>
    internal static bool IsDepartedSiloRejection(Exception e) =>
        e is global::Orleans.Runtime.Messaging.ConnectionFailedException
        || (e is global::Orleans.Runtime.OrleansMessageRejectionException
            && (e.Message.Contains(SiloEndpointUnreachableMarker, StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains(SupersededSiloGenerationMarker, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Orleans' own wording from <c>ConnectionManager</c>: <c>"Unable to connect to {endpoint}, will
    /// retry after {delay}"</c> and <c>"Unable to connect to endpoint {endpoint}. See
    /// InnerException"</c>. The endpoint is always a <c>SiloAddress</c> — <c>ConnectionManager</c>
    /// addresses cluster members and gateways, nothing else — so a
    /// <c>OrleansMessageRejectionException</c> carrying this phrase is always a host that could not be
    /// reached. Read ONLY off that concrete rejection type: on a bare
    /// <see cref="global::Orleans.Runtime.OrleansException"/> these same words can be an
    /// application-level connect failure, which is a genuine defect.
    ///
    /// <para>A literal of <b>Orleans.Core</b>, where <c>ConnectionManager</c> lives — not of
    /// Orleans.Runtime, which is where the other markers in this codebase come from.</para>
    /// </summary>
    internal const string SiloEndpointUnreachableMarker = "Unable to connect to";

    /// <summary>
    /// Orleans' own wording when a silo has restarted and reclaimed its address: <c>"The target silo
    /// is no longer active: target was {0}, but this silo is {1}"</c>. Kept in its verbatim, longest
    /// form deliberately — the bare <c>"is no longer active"</c> would also match prose about other
    /// subjects.
    ///
    /// <para>A literal of <b>Orleans.Runtime</b>.</para>
    /// </summary>
    internal const string SupersededSiloGenerationMarker = "The target silo is no longer active";
}
