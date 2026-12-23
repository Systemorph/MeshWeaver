using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Reflection;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Hosting.Persistence.Query;
using System.Reactive.Disposables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Streams;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// Orleans grain that hosts a per-node MeshWeaver message hub. Activation resolves the
/// node's <c>HubConfiguration</c> reactively and builds the hub; incoming deliveries park
/// on a ready-signal until the hub is available and are then dispatched to it. The grain is
/// reentrant so deliveries can be queued while activation is still in flight.
///
/// <para><b>Why <c>[PreferLocalPlacement]</c> and not the default Random.</b> A new activation
/// should live on the silo whose traffic caused it. Random placement sprays activations across
/// every compatible silo — including one that is mid-rollout: a pod whose NodeType bake gate is
/// refusing readiness is OUT of the k8s Service (no HTTP reaches it) yet fully IN the Orleans
/// cluster, so with Random up to half of the serving pod's new hub activations landed on the
/// not-ready silo. On 2026-08-10/11 (memex-cloud) that silo's routing had additionally wedged,
/// so every activation placed there died on the 60s SubscribeRequest timeout — the whole store
/// crawled for a day while the gate (correctly, per its own rules at the time) held the rollout.
/// Prefer-local keeps the two worlds apart with no coordination: the serving silo's user traffic
/// activates hubs ON the serving silo, and the baking silo's warm sweep activates the type hubs
/// it is compiling ON ITSELF — which the bake REQUIRES, because the assemblies must be built
/// against the NEW image's framework version. (Single-activation semantics are untouched: this
/// only biases where a NOT-yet-activated grain comes to life; an existing activation anywhere
/// still wins.)</para>
/// </summary>
/// <param name="logger">Logger for activation, deactivation and delivery diagnostics.</param>
/// <param name="meshHub">The mesh hub used to resolve services, addresses and node streams.</param>
[global::Orleans.Concurrency.Reentrant]
[global::Orleans.Placement.PreferLocalPlacement]
[PlatformBuildGrainProperty]
public class MessageHubGrain(ILogger<MessageHubGrain> logger, IMessageHub meshHub)
    : Grain, IMessageHubGrain
{

    private ModulesAssemblyLoadContext? loadContext;

    // The mesh's pool registry, captured at construction while the container is provably alive:
    // OnDeactivateAsync hands it this hub's disposal so the silo's stop lets the dispose flush finish
    // before it disposes the write lanes (MeshWeaver#9543). Never resolved at deactivation — on an
    // aborted startup the container may already be gone by then (#1898).
    //
    // 🚨 REQUIRED, never optional (MeshWeaver#9684). Every mesh container registers it (MeshBuilder →
    // AddIoPools), and an optional capture meant a missing registry SILENTLY skipped the tracking below:
    // no entry, nothing for the silo stop to wait for or name, and the dispose flush met a disposed lane
    // exactly as before #9543. A grain on a container without it now fails its activation, loudly. It is
    // the FIRST resolve, so that failure names this registry and nothing else.
    private readonly MeshWeaver.Mesh.Threading.IoPoolRegistry ioPools =
        meshHub.ServiceProvider.GetRequiredService<MeshWeaver.Mesh.Threading.IoPoolRegistry>();
    private readonly IMeshNodeStreamCache streamCache =
        meshHub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();

    // Mesh-scoped registry (issue #464, Defect 3): records the REAL activation error for this
    // grain key so RoutingGrain can surface it instead of the raw Orleans rejection when the
    // grain is stuck in a persistent activation-fault loop. Resolved via meshHub.ServiceProvider
    // (same container as streamCache) so RoutingGrain reads the SAME instance. GetService (not
    // GetRequiredService) so a mesh that skips AddOrleansMeshServices degrades to today's
    // behaviour (raw rejection) rather than failing activation.
    private readonly GrainActivationFailureRegistry? activationFailures =
        meshHub.ServiceProvider.GetService<GrainActivationFailureRegistry>();

    // The fault-injection harness's hold on the hub build (#7470). Never registered in production,
    // where it is null and the build runs exactly as it always did — see IHubBuildSeam.
    private readonly IHubBuildSeam? buildSeam = meshHub.ServiceProvider.GetService<IHubBuildSeam>();

    /// <summary>
    /// Hub-ready signal — a <see cref="ReplaySubject{T}"/>(buffer=1) wrapped in
    /// <see cref="Observable.Synchronize{TSource}(IObservable{TSource})"/> so observer
    /// notifications run under a single gate. The grain is <c>[Reentrant]</c>, so
    /// multiple <see cref="DeliverMessage"/> calls can subscribe concurrently before
    /// activation completes — Synchronize ensures emissions to those subscribers are
    /// serialized rather than racing.
    ///
    /// <para>OnActivateAsync starts a non-blocking subscription to the activation
    /// source. When the source emits a MeshNode with HubConfiguration, the hub is
    /// built and <see cref="_hubReadyRaw"/>.OnNext(hub) fires. Subsequent
    /// DeliverMessage calls subscribe to <see cref="HubReady"/>, get the cached hub
    /// synchronously off the Replay buffer, and post immediately. Activation faults
    /// surface as OnError; deactivation completes the subject.</para>
    /// </summary>
    private readonly ReplaySubject<IMessageHub> _hubReadyRaw = new(bufferSize: 1);

    /// <summary>
    /// Budget for the FIRST MeshNode emission from the activation source (path
    /// resolver merged with the mesh-node stream cache). Bounds only node
    /// RESOLUTION — once the source emits, the Amb in OnActivateAsync commits to
    /// it and this timer is unsubscribed, so slow-but-bounded enrichment (cold
    /// compile slow path) is never cut short.
    ///
    /// <para>🚨 <b>What expiry MEANS changed under this class's feet, and the message did not
    /// follow it (issue #1186).</b> This window used to be the only terminal for BOTH "the node is
    /// not there" and "the read did not answer", so its exception named both possibilities — "the
    /// node does not exist or no query provider claims its partition". #4371 gave the first case
    /// its own, prompt terminal: the authoritative branch alone decides when the source is done, so
    /// an absent node completes it in MILLISECONDS and faults through the "no usable node" handler
    /// in <see cref="OnActivateAsync"/> instead. From that commit on, the ONLY thing that can still
    /// reach this timer is a source that neither emitted nor terminated — a stalled READ — and the
    /// sentence it threw was then false in every case it could fire. Measured on memex
    /// 2026-09-21: 95 of these faults in 400 minutes, against a running instance whose
    /// path-resolution query fan-in was logging <c>"Query provider(s)
    /// [StorageAdapterMeshQueryProvider] have not emitted an Initial after 20s … the query is
    /// silently stalled on its all-providers Initial gate and its consumer hangs with no error"</c>
    /// seconds earlier — the real cause, in the same log, never joined to the ticket because the
    /// incident fingerprint is built from THIS exception's message
    /// (see <see cref="ActivationFaultReason"/>). So the message attributes the READ and points at
    /// that warning; it no longer guesses about the node.</para>
    /// </summary>
    private static readonly TimeSpan FirstNodeResolutionTimeout = TimeSpan.FromSeconds(30);

    private IObservable<IMessageHub> HubReady => _hubReadyRaw.Synchronize();

    /// <summary>Set to the built hub once activation succeeds; used by OnDeactivateAsync for disposal.</summary>
    private IMessageHub? _hub;

    private IDisposable? _activationSubscription;

    /// <summary>
    /// The deferred hub build: composed by <see cref="OnActivateAsync"/>, RUN by the first delivery
    /// that needs a hub (<see cref="EnsureActivationStarted"/>). A <see cref="DisposeRequest"/> is
    /// not one — see <see cref="DeliverMessage"/>.
    /// </summary>
    private Action? _startActivation;

    /// <summary>Whether <see cref="_startActivation"/> has run — i.e. whether this activation ever began building its hub.</summary>
    private bool _activationStarted;

    /// <summary>
    /// The activation's own "I am completely gone" signal, handed to hub code as
    /// <see cref="GrainDeactivationCompleted"/> so anything that has to wait for THIS activation to
    /// die can <c>Subscribe</c> to it instead of sampling the silo catalog on an interval.
    /// <see cref="AsyncSubject{T}"/> is the exact shape wanted: it fires once, at the end, and
    /// replays that terminal to every later subscriber — a waiter that attaches after the
    /// deactivation already finished is answered immediately rather than parking forever.
    /// </summary>
    private readonly AsyncSubject<Unit> _deactivationCompleted = new();

    /// <summary>
    /// Set at the START of <see cref="OnDeactivateAsync"/>. Grain-lifetime calls arriving
    /// after this point (see <see cref="TryDeactivateOnIdle"/> / <see cref="TryDelayDeactivation"/>)
    /// are graceful no-ops: reactive continuations — an activation-source emission racing
    /// deactivation, a heartbeat, a round start, a hub disposal action — can legally fire
    /// after the activation completed deactivation, and must never turn into a throw against
    /// a dead activation.
    /// </summary>
    private volatile bool _deactivated;

    /// <summary>
    /// <see cref="Grain.DelayDeactivation"/> guarded for the mesh↔Orleans lifetime boundary.
    /// Stragglers (sync-stream heartbeats via <c>GrainKeepAliveCallback</c>, round starts via
    /// <c>GrainLongRunningOperationCallback</c>) run on hub/pool threads and can fire after the
    /// activation completed deactivation; Orleans' <c>GrainRuntime.CheckRuntimeContext</c> then
    /// THROWS <c>InvalidOperationException("Attempt to access an invalid activation…")</c>
    /// instead of no-opping. That throw escapes RAW into whatever Rx chain / pooled task the
    /// straggler rode (proven: the activation-source MeshQuery emission on a
    /// <c>TaskPoolScheduler</c> work item), faults a Task nobody observes, and xUnit v3
    /// escalates the <c>UnobservedTaskException</c> to a Catastrophic failure that poisons the
    /// NEXT test class (CI run 28646145008 shard 2, 2026-07-03). A dead activation is a
    /// graceful terminal here: "keep alive" is moot once the grain is gone — log the signal,
    /// never throw. Repro: <c>OrleansGrainTeardownStragglerTest</c>.
    /// </summary>
    private void TryDelayDeactivation(TimeSpan delay)
    {
        if (_deactivated)
            return;
        try
        {
            DelayDeactivation(delay);
        }
        catch (InvalidOperationException ex)
        {
            // The only InvalidOperationException DelayDeactivation raises is Orleans'
            // CheckRuntimeContext invalid-activation guard — the TOCTOU window where the
            // activation went Invalid between the _deactivated check and the call.
            logger.LogDebug(ex,
                "Grain {GrainId}: DelayDeactivation after the activation died — keep-alive is moot, treating as no-op",
                this.GetPrimaryKeyString());
        }
    }

    /// <summary>
    /// Orleans' deactivation reason as ONE clause for the hub's teardown attribution — the code
    /// always, plus the description when there is one.
    /// </summary>
    /// <remarks>
    /// 🚨 Named and pure so the string handed to <see cref="MessageHub.NoteDirectDisposalBy"/> is
    /// pinned by a test. Raised in review on #4960: the attribution tests exercise the HUB's side,
    /// and the handoff — this formatting and the call itself — could regress with every one of
    /// them green. This closes the formatting half; the call site is named as still uncovered
    /// rather than papered over.
    ///
    /// <para>A blank description must not leave a trailing separator: a human reading a
    /// <c>[DISPOSE-DISCARD]</c> sees "ActivationIdle — " as a TRUNCATED sentence rather than an
    /// absent one — the same "renders as nothing, reads as something missing" failure the
    /// blank-reason normalisation on the hub side exists to prevent. Orleans supplies no
    /// description for several reason codes, so this is the ordinary case, not an edge one.</para>
    /// </remarks>
    internal static string FormatDeactivationReason(string reasonCode, string? description) =>
        string.IsNullOrWhiteSpace(description) ? reasonCode : $"{reasonCode} — {description}";

    /// <summary>
    /// <see cref="Grain.DeactivateOnIdle"/> guarded for the mesh↔Orleans lifetime boundary —
    /// same rationale as <see cref="TryDelayDeactivation"/>. Callers request deactivation from
    /// reactive continuations (activation-source terminal handlers, the NACK-fallback branch,
    /// hub disposal via <c>RegisterForDisposal</c>, the stuck-round watchdog via
    /// <c>GrainDeactivateCallback</c>); when the activation is already dead the requested
    /// outcome has ALREADY happened, so the correct semantics are log-and-no-op — never a
    /// throw that escapes into an unobserved task (the 2026-07-03 teardown-race fatal:
    /// <c>CompleteActivation</c>'s catch block called <c>DeactivateOnIdle()</c> on an Invalid
    /// activation and the second throw escaped the catch into the path-resolver emission).
    /// </summary>
    private void TryDeactivateOnIdle()
    {
        if (_deactivated)
            return;
        try
        {
            DeactivateOnIdle();
        }
        catch (InvalidOperationException ex)
        {
            logger.LogDebug(ex,
                "Grain {GrainId}: DeactivateOnIdle after the activation died — deactivation already achieved, treating as no-op",
                this.GetPrimaryKeyString());
        }
    }

    /// <summary>
    /// Non-blocking activation: resolve the MeshNode (from the mesh-node cache or
    /// static providers), let <see cref="IMeshNodeHubFactory"/> hydrate the assembly
    /// bytes via <see cref="IAssemblyStore"/> and produce the HubConfiguration
    /// delegate, then build the hub and resolve <see cref="_hubReadyRaw"/>.
    /// <see cref="DeliverMessage"/> callers park on that ReplaySubject until a
    /// terminal outcome lands.
    ///
    /// <para>Node resolution has TWO terminals and they say different things. A source
    /// that COMPLETES with no node is the determinate answer — the node is not there, or
    /// no query provider claims its partition — and it arrives as fast as storage answers.
    /// A source that goes SILENT is bounded by <see cref="FirstNodeResolutionTimeout"/>
    /// and is a stalled READ, never a statement about the node (see that field). Both end
    /// in an activation fault → deterministic NACK + DeactivateOnIdle; only the second is
    /// somebody else's bug. Enrichment is bounded internally by the slow-path
    /// budgets in <c>NodeTypeEnrichmentHelpers</c>. An enrichment that settles
    /// WITHOUT a usable configuration activates a NACK fallback hub (see
    /// <see cref="CompleteActivation"/>) — never a silent park.</para>
    /// </summary>
    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        // 🚨 A DRAINING SILO BRINGS UP NO NEW HUB, HOWEVER THE MESSAGE GOT HERE (#9479). Placement is asked
        // only for a message that carries no silo. One ADDRESSED to this silo — from a directory entry that
        // was right when it was read, before the previous activation ended — skips the placement director:
        // Orleans creates the missing activation right here. So the rule of
        // DrainAwarePreferLocalPlacementDirector is applied a second time, by the activation itself. Moving
        // from inside OnActivateAsync means no delivery is served first: Orleans forwards every queued
        // message to the target. With no silo to go to, HandOffTheAddress does nothing and the hub is built
        // here as before. An activation that was up when the drain began never runs this again.
        if (ServiceProvider.GetService<HostDrainSignal>() is { Begun: true } && HandOffTheAddress())
            return Task.CompletedTask;

        var streamId = this.GetPrimaryKeyString();
        var address = meshHub.GetAddress(streamId);
        var addressPath = address.ToString();
        var grainScheduler = TaskScheduler.Current;

        // Arm the deactivation-completed signal FIRST, before anything can request deactivation.
        // GrainContext.Deactivated is Orleans' own completion source for this activation: in
        // 10.2.2 ActivationData.FinishDeactivating sets it on its LAST line — after
        // OnDeactivateAsync, after the lifecycle OnStop, after GrainLocator.Unregister, after
        // UnregisterMessageTarget() has removed the activation from the silo catalog and after
        // DisposeAsync() has put it in State=Invalid. So "this signal fired" means exactly
        // "the activation is gone", which is what the catalog poll in OrleansGrainTeardownStragglerTest
        // was approximating on a 100 ms interval against a 30 s Timeout (#2301).
        //
        // The error arm is not decoration: that completion source is only ever
        // TrySetResult today, but a bridge whose fault has nowhere to go is the defect this whole
        // change removes, so it gets one on principle and the subject carries the fault to
        // whoever is waiting.
        // 🚨 The subscription is deliberately NOT stored and NOT disposed. It must outlive
        // OnDeactivateAsync — the signal it carries fires strictly AFTER that callback returns —
        // so a field to dispose would only be an invitation to kill the signal on the way out.
        // Nothing leaks: Orleans' completion source roots the continuation and dies with the
        // activation, and the subscription releases itself on that terminal.
        //
        // This is the ONE bridge between Orleans' Task-shaped runtime signal and the mesh's
        // reactive world, and it runs in the sanctioned DIRECTION: a Task SOURCE becomes an
        // observable once, with an error arm, so every mesh-side waiter can Subscribe. (The
        // forbidden direction is the other one — an observable bridged to a Task with .ToTask(),
        // which settles once and can no longer observe anything; issue #2301.)
        _ = GrainContext.Deactivated.ToObservable().Subscribe(
            _ =>
            {
                _deactivationCompleted.OnNext(Unit.Default);
                _deactivationCompleted.OnCompleted();
            },
            ex => _deactivationCompleted.OnError(ex));

        // Keep-alive timer — independent of node resolution, no-op until the hub
        // starts processing long-running work.
        // An IDLE singleton must leave a draining pod too — not only when the next delivery arrives.
        // Polled on the grain's own scheduler (a grain may only migrate itself from its own context);
        // the check is two reads, so a short period costs nothing.
        _drainWatchTimer = this.RegisterGrainTimer(
            _ =>
            {
                // HandOffTheAddress is latched once a target is asked for and a cheap no-op without one,
                // so this tick re-asks only while no survivor is Active (a single-pod instance, or one
                // still joining) — never a repeated migration.
                if (MustLeaveOnDrain())
                {
                    if (Interlocked.Exchange(ref _drainReported, 1) == 0)
                        logger.LogWarning(
                            "Grain {GrainId}: this pod has begun to DRAIN and this hub is an instance singleton "
                            + "(RelocateOnDrain) — handing it off to a live silo now, not at SIGTERM",
                            this.GetPrimaryKeyString());
                    HandOffTheAddress();
                }
                // MeshWeaver#8765: this replica runs a platform BELOW the floor of the hub's NodeType package,
                // so the activation can only serve the below-floor card. Hand it to a silo of a newer build
                // as soon as one is Active — not when this pod drains. Re-checked every tick while no such
                // silo is Active; latched once a target is asked for, like the drain hand-off.
                else if (MustLeaveBelowFloor())
                {
                    // The Warning names the target only once the hand-off was actually COMMITTED: a
                    // HandOffTheAddress that no-ops (already deactivated, a hand-off already under way)
                    // reports nothing and consumes no latch.
                    if (AnotherActiveSilo(otherBuildOnly: true) is { } target
                        && HandOffTheAddress(target)
                        && Interlocked.Exchange(ref _belowFloorReported, 1) == 0)
                        logger.LogWarning(
                            "Grain {GrainId}: this replica (build {Build}) is below the platform floor of the hub's "
                            + "NodeType package and serves only the below-floor diagnosis — handed it to silo "
                            + "{Target} of a newer build, not waiting for this pod to drain (MeshWeaver#8765)",
                            this.GetPrimaryKeyString(), PlatformBuildInfo.PlatformVersion, target);
                }
                return Task.CompletedTask;
            },
            new GrainTimerCreationOptions
            {
                DueTime = DrainWatchPeriod,
                Period = DrainWatchPeriod,
                Interleave = true
            });

        _keepAliveTimer = this.RegisterGrainTimer(
            _ =>
            {
                if (Volatile.Read(ref _activeOperations) > 0)
                {
                    var runBoundTicks = Volatile.Read(ref _runBoundTicks);
                    if (KeepAliveCapExceeded(
                            Volatile.Read(ref _longRunningStartedTicks),
                            DateTime.UtcNow.Ticks,
                            runBoundTicks))
                    {
                        // #147: a long-running operation (typically a hung AI stream with no timeout) has
                        // been active past the cap. STOP re-arming DelayDeactivation — let Orleans
                        // idle-collect the grain so deactivation fires executionCts.Cancel()
                        // (RegisterForDisposal) and cancels the stuck call, instead of pinning the grain
                        // in memory forever (1376-message backlog, recovery only via pod restart).
                        logger.LogWarning(
                            "Grain {GrainId}: a long-running operation has been active for over {Max} " +
                            "(active={Count}) — no longer extending grain lifetime and requesting " +
                            "deactivation so executionCts.Cancel() can cancel the stuck operation (#147).",
                            this.GetPrimaryKeyString(),
                            runBoundTicks == 0 ? MaxLongRunningOperationDuration : TimeSpan.FromTicks(runBoundTicks),
                            Volatile.Read(ref _activeOperations));
                        // Request deactivation NOW rather than waiting out the last DelayDeactivation
                        // window + CollectionAgeLimit. On deactivation OnDeactivateAsync disposes the hub,
                        // RegisterForDisposal fires executionCts.Cancel(), and the hung AI call is torn down.
                        TryDeactivateOnIdle();
                    }
                    else
                        TryDelayDeactivation(TimeSpan.FromMinutes(10));
                }
                return Task.CompletedTask;
            },
            new GrainTimerCreationOptions
            {
                DueTime = TimeSpan.FromMinutes(1),
                Period = TimeSpan.FromMinutes(1),
                Interleave = true
            });

        logger.LogDebug("[ACTIVATE] Grain {StreamId} activating", streamId);

        var staticNode = TryResolveStaticNode(addressPath);
        IObservable<MeshNode> sourceStream;
        if (staticNode is { HubConfiguration: not null })
        {
            logger.LogDebug("[ACTIVATE] Grain {StreamId}: static node found", streamId);
            sourceStream = Observable.Return(staticNode);
        }
        else
        {
            logger.LogDebug("[ACTIVATE] Grain {StreamId}: no static node with HubConfig, merging path resolver + mesh-node cache", streamId);
            // Path resolver gives the AUTHORITATIVE in-process answer (no SubscribeRequest
            // round-trip) for routable paths; the mesh-node cache is an ACCELERATOR that
            // replays an already-hydrated entry (a reader kept this path warm across an idle
            // collection) so a reactivation can skip the storage read. It can only ever
            // contribute a VALUE — see ComposeActivationSource for why its terminal is
            // meaningless by construction and must neither fault NOR complete this activation.
            var pathResolver = meshHub.ServiceProvider.GetRequiredService<IPathResolver>();
            var accessService = meshHub.ServiceProvider.GetService<AccessService>();
            // 🚨 Grain activation is INFRASTRUCTURE — reading the node to learn its
            // HubConfiguration is NOT user-attributable; whichever user's message
            // happened to trigger activation is irrelevant. Read under System so the
            // mesh-node cache's per-subscriber RLS gate cannot deny a CROSS-USER node
            // and fault the activation. Without this, with two users active a grain
            // triggered by user A activating user B's node fails closed
            // ("User 'A' lacks Read permission on 'B/…'") → the grain FAILS → the node
            // wedges for its legitimate owner (the 2026-06-23 prod cross-user "boom":
            // sglauser's submit faulted activation of rbuergi/_Thread/…). The activated
            // hub still enforces per-request RLS on the data it serves — ONLY the
            // activation read is System. Defer so System is live at SUBSCRIBE time, when
            // GetStream captures the ambient context eagerly (MeshNodeStreamCache.GetStreamRaw).
            var cacheStream = Observable.Defer(() =>
            {
                using (accessService?.ImpersonateAsSystem())
                    return streamCache.GetStream(addressPath, meshHub.JsonSerializerOptions);
            });
            sourceStream = ComposeActivationSource(
                pathResolver.ResolvePath(addressPath)
                    .Where(r => r is { Node: not null })
                    .Select(r => r!.Node!),
                cacheStream,
                ex => logger.LogWarning(ex,
                    "[ACTIVATE] Grain {StreamId}: the mesh-node-cache read of this grain's OWN address " +
                    "('{Path}') terminated with an error. That read is a SubscribeRequest routed back to " +
                    "THIS grain, so it cannot be answered until this activation completes — its terminal " +
                    "says nothing about the node and must not fault the activation. Node resolution " +
                    "continues on the path resolver.",
                    streamId, addressPath));
        }

        // Non-blocking activation: subscribe to the source stream; when it emits a
        // MeshNode, enrich it and build the hub — feeding it onto _hubReadyRaw.
        // DeliverMessage callers subscribe to HubReady (Synchronized ReplaySubject)
        // and post the moment the hub is available. Returning Task.CompletedTask
        // here means Orleans hands us messages before activation finishes; the
        // ReplaySubject queues those subscribers and emits to them in serialized
        // order under the Synchronize gate (the grain is [Reentrant], so concurrent
        // Subscribe calls would otherwise race).
        //
        // 🚨 Every terminal outcome MUST resolve _hubReadyRaw — there is no path
        // that leaves it pending forever:
        //  - enriched node (config or not) → CompleteActivation (null config builds
        //    a NACK fallback hub; never silently filtered — the old
        //    `.Where(HubConfiguration is not null)` swallowed null-config terminal
        //    answers and parked every DeliverMessage forever: the prod wedge).
        //  - enrichment fault / no first emission within FirstNodeResolutionTimeout
        //    → OnError (DeliverMessage answers Failed; RoutingGrain NACKs the
        //    sender) + DeactivateOnIdle so the next access retries fresh.
        //  - source completes empty → OnError + DeactivateOnIdle (below).
        // The Amb timer bounds ONLY the wait for the FIRST source emission — once
        // the source emits, Amb commits to it and the timer is unsubscribed, so a
        // legitimately slow enrichment (cold compile, bounded internally by the
        // slow-path budgets) is never cut short.
        // 🚨 COMPOSED here, RUN by the first delivery that needs a hub (EnsureActivationStarted).
        // Orleans activates a grain for ANY call, and until now that call also built the hub —
        // node resolution, NodeType binding, assembly load — whatever the message was. For a
        // DisposeRequest that is exactly backwards: a recycle exists to make an existing activation
        // re-read its node, and an address with no hub is already in the state a recycle produces.
        // So the hub is instantiated by the first message that is NOT a dispose; a dispose arriving
        // first is answered without building anything (DeliverMessage). A NodeType's recycle
        // cascade (RecycleCascade) fans out to every instance of the type and relies on this: only
        // the sub-bits that were instantiated are recycled. The Monolith host answers the same
        // question in its router (MonolithRoutingService.RouteImpl); here it must be the grain,
        // because a silo's local route table is not the cluster's.
        // 🚨 PIN THE ACTIVATION WHILE THE HUB IS BUILT (#5286). Deliveries arriving during the build
        // are ANSWERED on acceptance (DeliverMessage), so no grain call remains in flight to keep an
        // otherwise idle activation from being collected mid-build — and a collection completes
        // HubReady, NACKing every accepted delivery as ShuttingDown. Using takes the hold when the
        // chain is subscribed and releases it on every terminal (hub built, fault, empty source)
        // and when OnDeactivateAsync disposes the chain.
        _startActivation = () =>
            _activationSubscription = Observable.Using(
                    () => HoldActivation("hub build", LogLevel.Debug),
                    _ =>
                    {
                        var build = BuildActivationChain(
                            sourceStream,
                            addressPath,
                            FirstNodeResolutionTimeout,
                            node =>
                            {
                                logger.LogDebug("[ACTIVATE] Grain {StreamId}: source emitted node={Path} NodeType={NodeType} hasHubConfig={HasConfig}",
                                    streamId, node.Path, node.NodeType ?? "(null)", node.HubConfiguration != null);
                                return ResolveHubConfigurationObservable(node);
                            });
                        return buildSeam is null ? build : buildSeam.Build(streamId, build);
                    })
                .Subscribe(
                    node => CompleteActivation(streamId, address, grainScheduler, node),
                    ex =>
                    {
                        // 🚨 The SIBLING reporter of the same fault (#3243, second half). The
                        // missing-hub line below classifies HostShuttingDown down to Debug; this arm
                        // did not, and reported EVERY activation fault at fail level — including the
                        // teardown race that line exists to excuse. Because the incident fingerprint
                        // identifies the fault and NOT the reporter (Doc/Architecture/LogWatchTriage:
                        // the category is not in the identity when a frame is present, and the
                        // discriminating text is the EXCEPTION's message, never the reporter's prose),
                        // a teardown-race ObjectDisposedException logged here lands on the very
                        // incident the first half was closing — so the ticket kept reopening through
                        // the unclassified sibling. Classifying the level is what stops that; the
                        // wording is for the human and cannot split anything.
                        logger.Log(ActivationFaultLevel(ex), ex,
                            "[ACTIVATE] Grain {StreamId}: {Reason}", streamId,
                            ActivationFaultReason(addressPath, ex));
                        // Defect 3: stash the REAL cause so a caller whose delivery only ever sees the
                        // raw Orleans rejection (grain mid-deactivation) still gets the actionable error.
                        activationFailures?.Record(streamId, ex.Message);
                        _hubReadyRaw.OnError(ex);
                        // Retry-on-next-access: without this the grain stays a parked
                        // corpse answering Failed until idle collection; deactivating
                        // lets the next caller re-run resolution from scratch.
                        TryDeactivateOnIdle();
                    },
                    () =>
                    {
                        if (_hub is not null) return;
                        logger.LogWarning("[ACTIVATE] Grain {StreamId}: source completed with no usable node for {Path}",
                            streamId, addressPath);
                        // 🚨 ONE cause, not a union (MeshWeaver#1186). The sentence used to offer
                        // "either the node does not exist or no query provider claims its partition",
                        // and BOTH halves were measured false in the cases that actually fire: three
                        // of three failing paths were read back present on the live mesh, and the
                        // provider that produced the gap had claimed the partition and answered.
                        // A resolution that reaches here has COMPLETED with nothing, and a completed
                        // resolution whose snapshot was short now refuses instead
                        // (PathResolutionService's floor refusal, armed by
                        // QueryResultChange.SnapshotIncomplete) — so this arm is the determinate case
                        // and may say so without hedging. A reader sent to "does this node exist?"
                        // when the answer was "the store timed out" pays for the union twice.
                        var noNodeError =
                            $"No MeshNode resolvable for address '{addressPath}'. Resolution COMPLETED and "
                            + "matched nothing — every provider answered, and none of them holds this path. "
                            + "This is a determinate absence, not a silent read: a read that did not complete "
                            + "faults with \"neither answered nor terminated\", and one that completed over "
                            + "reads it could not finish is refused as a FLOOR before it reaches here.";
                        activationFailures?.Record(streamId, noNodeError);
                        _hubReadyRaw.OnError(new InvalidOperationException(noNodeError));
                        TryDeactivateOnIdle();
                    });

        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs the deferred hub build composed by <see cref="OnActivateAsync"/> — once. Every delivery
    /// except a <see cref="DisposeRequest"/> to a hub that was never built goes through here, so the
    /// self-routed own-address read the build issues (see <see cref="ComposeActivationSource"/>)
    /// finds the build already started and parks on <see cref="HubReady"/> exactly as before.
    /// </summary>
    private void EnsureActivationStarted()
    {
        if (_activationStarted || _deactivated)
            return;
        _activationStarted = true;
        _startActivation?.Invoke();
    }

    /// <summary>
    /// Composes the activation SOURCE from its two branches, and neutralises the one branch
    /// whose terminal is meaningless by construction.
    ///
    /// <para><b>The branches.</b> <paramref name="pathResolverStream"/> is authoritative: it reads
    /// the node straight out of storage, in-process, with no hub round-trip.
    /// <paramref name="ownAddressCacheStream"/> is an ACCELERATOR: when the process-wide
    /// <c>IMeshNodeStreamCache</c> already holds a hydrated entry for this path (a reader kept it
    /// warm across an idle-collection), it replays the node instantly and activation skips the
    /// storage read.</para>
    ///
    /// <para>🚨 <b>Why the cache branch may supply a VALUE but never a TERMINAL.</b> The cache
    /// opens its upstream with <c>GetMeshNodeStreamBypassCache(path)</c> — a
    /// <c>SubscribeRequest</c> addressed at <c>path</c>. For the grain's OWN address that request
    /// is routed straight back to THIS grain, where <see cref="DeliverMessage"/> parks it on
    /// <see cref="_hubReadyRaw"/> until <see cref="CompleteActivation"/> runs. So on a COLD entry
    /// the branch is a strict self-loop: it cannot answer until the very activation it feeds has
    /// finished. Its only possible terminal is "the grain did not answer itself", which carries no
    /// information about the node — and letting <c>Observable.Merge</c> forward it made that
    /// terminal the ACTIVATION's terminal.
    ///
    /// <para>Measured consequence (memex.systemorph.com, 2026-08-09/10 — ~36 activation faults an
    /// hour, every one of them a <c>nodeType:Store/Plugin</c> node): the cache hub's request budget
    /// (<c>MessageHubConfiguration.RequestTimeout</c>, 60 s) became a hard 60 s ceiling on TOTAL
    /// activation, and it fired as <c>"No response received in hub cache/… for request
    /// SubscribeRequest → target Edu"</c> — an error naming the activating grain as an unreachable
    /// target. That ceiling pre-empted BOTH of the deliberate slow-path designs downstream:
    /// <c>NodeTypeEnrichmentHelpers.WaitForCompileSettled</c> DISARMS its wall clock while a
    /// compile is in flight (a cold pod compiling many dynamic types legitimately runs past the
    /// budget), and <c>BuildEnrichmentChain</c> catches a stuck type into a visible
    /// compilation-error OVERLAY so the hub activates anyway. Neither could ever be reached: the
    /// self-loop faulted the activation first, 100% of the time. Orleans then retried, the cache's
    /// transient-streak breaker replayed the cached timeout into each fresh activation, and the
    /// retries faulted in milliseconds — the node stayed unreadable to users and to MCP.</para></para>
    ///
    /// <para><b>This is not a swallowed fault.</b> The exception is logged in full via
    /// <paramref name="onOwnAddressCacheFault"/> whenever it lands while the authoritative branch
    /// is still live, and activation keeps a COMPLETE set of terminal outcomes without it: a node
    /// from the path resolver drives enrichment; nothing from either branch within
    /// <see cref="FirstNodeResolutionTimeout"/> throws the precise "no MeshNode emitted / no query
    /// provider claims its partition" TimeoutException; the path resolver finishing with no node
    /// completes the source (the "no usable node" handler in <see cref="OnActivateAsync"/>); and an
    /// enrichment fault surfaces as the overlay.</para>
    ///
    /// <para>🚨 <b>Neutralising the ERROR terminal is only half of it — the branch must not decide
    /// COMPLETION either (issue #1186, signature 2).</b> <c>Catch</c> converts a terminal; it
    /// cannot conjure one where there is none, and <c>Observable.Merge</c> completes only when
    /// BOTH branches have terminated. On a COLD entry the self-loop's only possible terminal is
    /// the budget of the request it is parked on
    /// (<c>MessageHubConfiguration.DefaultRequestTimeout</c>, 60 s) — TWICE
    /// <see cref="FirstNodeResolutionTimeout"/>. So while completion depended on both branches, a
    /// genuinely ABSENT node could never reach the prompt "no usable node" answer: the path
    /// resolver completed empty in milliseconds, the merge could not complete for another ~60 s,
    /// and the 30 s <c>Amb</c> timer in <see cref="BuildActivationChain"/> always won first with
    /// <c>"No MeshNode emitted for '…' within 30s. Either the node does not exist or no query
    /// provider claims its partition."</c> — an indeterminacy diagnostic standing in for a
    /// determinate answer, 30 s late. That is #1186's second fingerprint, and it is what EVERY
    /// sample on that issue shows (2026-08-10 → 2026-09-14, 629 occurrences across four pods); the
    /// Warning path never appears in one of them.</para>
    ///
    /// <para>🚨 The quoted sentence is HISTORY — do not grep for it. Once this fix made the absent
    /// case prompt, that timer could only ever fire on a SILENT source, and a sentence about the
    /// node was then false in every case it could reach; <see cref="FirstNodeResolutionTimeout"/>
    /// now carries a message that attributes the READ instead. The determinate wording moved to
    /// where it is true: the "no usable node" handler in <see cref="OnActivateAsync"/>.</para>
    ///
    /// <para><c>TakeUntil</c> ends the source on the AUTHORITATIVE branch's own terminal, which is
    /// what the rest of this comment already assumed: the accelerator contributes a VALUE and can
    /// never gate the outcome, in either direction. It also RELEASES the self-referential
    /// subscription the moment the node is known, rather than holding a request this grain cannot
    /// answer for the remainder of its 60 s budget.</para>
    /// </summary>
    internal static IObservable<MeshNode> ComposeActivationSource(
        IObservable<MeshNode> pathResolverStream,
        IObservable<MeshNode> ownAddressCacheStream,
        Action<Exception> onOwnAddressCacheFault)
        // Publish: the authoritative branch is subscribed ONCE and consumed TWICE — as a source of
        // VALUES and as the source's TERMINAL. Subscribing it twice would re-run the storage query,
        // and (for a resolution served synchronously from PathResolutionService's value cache)
        // would race that emission past the merge.
        => pathResolverStream.Publish(authoritative =>
            InlineRxOperators.MergeInline(
                    authoritative,
                    ownAddressCacheStream.Catch<MeshNode, Exception>(ex =>
                    {
                        onOwnAddressCacheFault(ex);
                        // The branch stops contributing — exactly as if it had never had anything
                        // to say, which is the truth for a request routed back at the activating
                        // grain.
                        return Observable.Empty<MeshNode>();
                    }))
                // 🚨 The authoritative branch — and only it — decides when the source is DONE.
                .TakeUntil(TerminalOf(authoritative)));

    /// <summary>
    /// The moment <paramref name="source"/> TERMINATES, as a signal <c>TakeUntil</c> can act on:
    /// one <c>OnNext</c> when it completes, and its exception when it errors (so a storage failure
    /// on the authoritative branch still faults the activation).
    ///
    /// <para><c>IgnoreElements()</c> on its own would not do it: <c>TakeUntil</c> acts on the other
    /// sequence's <c>OnNext</c> and <c>OnError</c> and deliberately IGNORES its <c>OnCompleted</c>,
    /// so the completion has to be turned into a value.</para>
    /// </summary>
    private static IObservable<Unit> TerminalOf(IObservable<MeshNode> source)
        => source.IgnoreElements()
            .Select(_ => Unit.Default)
            .Concat(Observable.Return(Unit.Default));

    /// <summary>
    /// The activation chain: bound the wait for the FIRST node, enrich it with a
    /// HubConfiguration, and take the first enriched result.
    ///
    /// <para>The <c>Amb</c> timer bounds ONLY the wait for the first source emission — once the
    /// source emits, Amb commits to it and the timer is unsubscribed, so a legitimately slow
    /// enrichment (a cold compile, bounded internally by the slow-path budgets) is never cut
    /// short. That "never cut short" property is only real because
    /// <see cref="ComposeActivationSource"/> has already stopped the self-referential cache branch
    /// from injecting its own deadline into the same chain.</para>
    ///
    /// <para><paramref name="scheduler"/> exists so the budget can be driven in virtual time by
    /// <c>MessageHubGrainActivationSourceTest</c> (same seam as
    /// <c>NodeTypeEnrichmentHelpers.WaitForCompileSettled</c>); production passes null and uses
    /// the default scheduler.</para>
    /// </summary>
    internal static IObservable<MeshNode> BuildActivationChain(
        IObservable<MeshNode> sourceStream,
        string addressPath,
        TimeSpan firstNodeResolutionTimeout,
        Func<MeshNode, IObservable<MeshNode>> enrich,
        IScheduler? scheduler = null)
        => Observable.Amb(
                sourceStream,
                Observable.Timer(firstNodeResolutionTimeout, scheduler ?? Scheduler.Default)
                    .SelectMany(_ => Observable.Throw<MeshNode>(new TimeoutException(
                        $"Node resolution for '{addressPath}' neither answered nor terminated within "
                        + $"{firstNodeResolutionTimeout.TotalSeconds:0}s. The activation source is SILENT — "
                        + "that is a stalled READ, and it says nothing about the node. An absent node does "
                        + "NOT reach here: it completes the source at once and faults with \"No MeshNode "
                        + "resolvable for address …\" instead. Look for the query fan-in's Initial-gate "
                        + "warning that lands BEFORE this line — it names the provider that did not deliver "
                        + "an Initial, which is the fault to fix."))))
            .SelectMany(enrich)
            .Take(1);

    /// <summary>
    /// Builds the hosted hub and feeds it onto <see cref="_hubReadyRaw"/>. Called from
    /// the activation subscription's onNext. Idempotent — re-entry while <see cref="_hub"/>
    /// is already set is a no-op.
    /// </summary>
    private void CompleteActivation(
        string streamId, Address address, TaskScheduler grainScheduler, MeshNode node)
    {
        if (_hub is not null) return;
        // Teardown race: the activation source (path resolver / mesh-node cache) can emit
        // AFTER deactivation began — Rx dispose of _activationSubscription cannot stop an
        // in-flight OnNext (the 2026-07-03 CI fatal, run 28646145008 shard 2). Building a
        // hosted hub now would leak it on a dead grain (OnDeactivateAsync already ran its
        // hub disposal), and every grain-lifetime call below would throw against the
        // Invalid activation. Drop the emission: DeliverMessage parkers were already
        // failed via the ready-signal's OnCompleted, and the next access re-activates fresh.
        if (_deactivated)
        {
            logger.LogDebug(
                "[ACTIVATE] Grain {StreamId}: activation source emitted after deactivation — dropping (next access re-activates fresh)",
                streamId);
            return;
        }
        try
        {
            if (node.HubConfiguration is null)
            {
                // Fallback error hub — the enrichment settled WITHOUT a usable
                // configuration (broken/unregistered NodeType and no default node
                // hub config). Activate a hub whose UnhandledMessageNack policy
                // answers every message with a typed DeliveryFailure naming the
                // node type, so callers fail fast instead of burning Orleans call
                // timeouts against a hub that never comes. DeactivateOnIdle gives
                // retry-on-next-access semantics once traffic drains: a later
                // caller re-runs resolution and picks up a fixed NodeType.
                var reason =
                    $"No hub configuration resolved for {node.Path} (NodeType: {node.NodeType ?? "(null)"}). " +
                    "The node type could not produce a hub configuration; check its registration and compilation state.";
                logger.LogWarning("[ACTIVATE] Grain {StreamId}: {Reason} — activating NACK fallback hub", streamId, reason);
                // Defect 3: a NACK-fallback hub means activation could not produce a usable config
                // (the broken-NodeType case). Record the reason so a delivery that only sees the raw
                // Orleans rejection (this hub DeactivateOnIdle's below) still gets the real cause.
                activationFailures?.Record(streamId, reason);
                node = node with
                {
                    HubConfiguration = c => c.Set(
                        new UnhandledMessageNack(reason, ErrorType.NotFound, node.NodeType))
                };
                TryDeactivateOnIdle();
            }
            else
            {
                // Genuine, usable configuration resolved — this grain can serve. Clear any stale
                // activation error so a later transient rejection doesn't surface an outdated cause.
                activationFailures?.Clear(streamId);
            }
            // 🚨 NULLABLE, and the `!` that used to sit on this call was a lie that cost a
            // production diagnosis (issue #1693). GetHostedHub → HostedHubsCollection.CreateHub
            // returns NULL on three real paths, every one of them reachable here:
            //   • the hub CONFIGURATION threw — and Build runs every SyncBuildupAction inline, so
            //     that covers a compiled NodeType's own configuration lambda, AddData's workspace
            //     construction, and every ConfigureDefaultNodeHub overlay. CreateHub catches it,
            //     logs "Failed to create hosted hub for address {Address}" WITH the real stack, and
            //     returns null;
            //   • the collection is disposing ("Preventing hub creation for address …");
            //   • an ancestor froze creation ("Rejecting hosted hub creation for address …").
            // Dereferencing that null threw a NullReferenceException, which the catch below then
            // reported as the activation's cause — so the caller got
            // "Hub activation failed for AdvancedBusinessRules: Object reference not set to an
            // instance of an object.", a message that names nothing and points at no line, while
            // the ACTUAL exception sat in a separate log entry milliseconds earlier. The Monolith
            // twin has always been null-safe here (MonolithRoutingService: `createdHub?.Register…`);
            // this is the same treatment plus a message that says which of the three it was.
            //
            // 🚨 And the three are ASKED FOR, not guessed at (#3243). TryGetHostedHub carries the
            // condition out of HostedHubsCollection, where it is known, so the two that matter can
            // be reported honestly: a host going down is a teardown race at Debug, a configuration
            // that threw stays at fail level with its exception. The previous single fail-level
            // line named both possibilities and committed to neither, so every pod rollout
            // fingerprinted and ticketed an expected shutdown.
            var creation = meshHub.TryGetHostedHub(address, config =>
            {
                // 🚨 The hub's own-node source is the RESOLVED node, one-shot — the Monolith's shape
                // (MonolithRoutingService: `Observable.Return(enriched)`), NOT the activation source.
                // The activation source's cache leg is the process-wide mesh-node cache's SharedView
                // of THIS grain's own path, and the hub's MeshNodeTypeSource keeps a
                // Replay(1).RefCount() subscription on whatever it is handed for the hub's whole life.
                // Handing it the cache view therefore pinned the entry at one subscriber forever: the
                // idle sweep and the terminal ReleaseIfUnwatched could never release it, its hydration
                // sync stream kept posting HeartBeatEvent to this hub every 45 s, HandleHeartBeat kept
                // re-arming DelayDeactivation, and the grain could never go idle — a loop with nothing
                // outside it, so every node ever activated on a replica stayed resident with its cache
                // entry and the sync/ hubs on both sides (#3432, measured: ≈25 sync/ hubs per minute,
                // never retiring). Nothing was lost by the loop either: the cache leg is hydrated by a
                // SubscribeRequest to THIS hub, so every emission it could deliver after activation
                // was an echo of this hub's own state; cross-hub updates reach the owner as the writes
                // themselves, and cross-process changes through IMeshChangeFeed, exactly as on the
                // Monolith. The cache leg stays where it belongs — in the activation chain, which
                // takes one node and unsubscribes.
                config = config.WithOwnNodeStream(Observable.Return(node));
                return node.HubConfiguration!(config)
                    .WithTaskScheduler(grainScheduler)
                    .Set(new GrainKeepAliveCallback(() => TryDelayDeactivation(TimeSpan.FromMinutes(10))))
                    .Set(new GrainLongRunningOperationCallback(BeginLongRunningOperation))
                    // #9159: an operation bounded by design declares its own bound instead of the cap.
                    .Set(new GrainBoundedOperationCallback(BeginBoundedLongRunningOperation))
                    // #6623: one lease per server-side stream this activation serves, so it can end
                    // with its LAST subscriber when it has served nobody but the platform — see
                    // AcquireSubscriberLease.
                    .Set(new GrainSubscriberLeases(AcquireSubscriberLease))
                    // …and the SAME person check on the hub's own delivery seam: a same-silo
                    // delivery reaches this hub directly through the mesh hub's hosted-hub routing
                    // and never passes DeliverMessage below.
                    .AddDeliveryPipeline(pipeline => pipeline.AddPipeline((d, ct, next) =>
                    {
                        NotePerson(d.AccessContext);
                        return next.Invoke(d, ct);
                    }))
                    // The completion counterpart to the three callbacks around it: they are what a
                    // straggler DOES to this activation, this is what the activation TELLS anyone
                    // waiting for it to be gone. Subscribing to it is the alternative to polling
                    // the silo catalog — see GrainDeactivationCompleted and #2301/#2488.
                    .Set(new GrainDeactivationCompleted(_deactivationCompleted.AsObservable()))
                    // #147 escape hatch: the hub's action block runs on THIS grain's
                    // ActivationTaskScheduler (WithTaskScheduler above), so when a stuck round
                    // wedges that scheduler, any rescue that is itself a hub message can never be
                    // processed. This callback lets the stuck-round watchdog (which fires on a
                    // ThreadPool timer, OFF the blocked scheduler) deactivate the grain directly:
                    // deactivation disposes the hub → RegisterForDisposal fires
                    // executionCts.Cancel() → the hung AI call is torn down, and the queued
                    // deliveries are NACKed instead of piling up forever.
                    .Set(new GrainDeactivateCallback(() =>
                    {
                        logger.LogWarning(
                            "Grain {GrainId}: out-of-band deactivation requested via " +
                            "GrainDeactivateCallback — a stuck round could not be rescued through " +
                            "the hub's message queue (#147). Deactivating so hub disposal cancels " +
                            "the in-flight operation.",
                            this.GetPrimaryKeyString());
                        TryDeactivateOnIdle();
                    }));
            }, HostedHubCreation.Always);

            var hub = creation.Hub;
            if (hub is null)
            {
                // Not a defect in THIS method — the cause is already logged with its stack by
                // HostedHubsCollection. Report the fact in terms a caller can act on, and keep the
                // retry-on-next-access semantics the rest of this method has: the next delivery
                // re-runs resolution and hub construction from scratch.
                //
                // 🚨 The LEVEL is a ticketing decision, not a verbosity knob (#3243, and the same
                // rule CancellationClassifier follows for #2152/#2182). A host going down is an
                // expected teardown race — nothing failed, nothing was written — so it goes to
                // Debug WITH the evidence; anything else stays at fail level WITH the exception.
                // Downgrading the level is not licence to swallow the outcome: both branches still
                // record the cause, still fail parked deliveries, and still deactivate for retry.
                var reason = HubConstructionFailureReason(node, creation.Outcome);
                logger.Log(
                    HubConstructionFailureLevel(creation.Outcome),
                    creation.Error,
                    "[ACTIVATE] Grain {StreamId}: {Reason}", streamId, reason);
                activationFailures?.Record(streamId, reason);
                _hubReadyRaw.OnError(new InvalidOperationException(reason));
                TryDeactivateOnIdle();
                return;
            }

            hub.RegisterForDisposal(_ => TryDeactivateOnIdle());
            _hub = hub;
            logger.LogDebug("[ACTIVATE] Grain {StreamId} ready", streamId);
            _hubReadyRaw.OnNext(hub);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Grain {StreamId}: CompleteActivation failed", streamId);
            activationFailures?.Record(streamId, ex.Message);
            _hubReadyRaw.OnError(ex);
            // Same retry-on-next-access semantics as the activation-fault path:
            // a grain whose hub construction threw must not linger as a corpse.
            // 🚨 MUST be the guarded variant: this catch runs inside the activation
            // source's Rx chain (a TaskPool work item). The 2026-07-03 CI fatal was the
            // raw DeactivateOnIdle() here throwing invalid-activation as the SECOND
            // exception, escaping this catch into the chain, and surfacing as an
            // unobserved-task Catastrophic failure that poisoned the next test class.
            TryDeactivateOnIdle();
        }
    }

    /// <summary>
    /// What a caller is told when hub CONSTRUCTION produced no hub —
    /// <c>HostedHubsCollection.CreateHub</c> returned null (issue #1693).
    ///
    /// <para>Pure and <c>internal static</c> so the message contract is unit-testable without a
    /// cluster, like <see cref="LongRunningOperationCapExceeded"/> and
    /// <see cref="ComposeActivationSource"/>. That matters because the message IS the fix: the
    /// previous code dereferenced the null and reported the resulting
    /// <see cref="NullReferenceException"/> as the activation's cause, so the caller received
    /// <c>"Hub activation failed for AdvancedBusinessRules: Object reference not set to an instance
    /// of an object."</c> — a sentence that names nothing, points at no line, and hides the fact
    /// that the REAL exception had already been logged with its stack a moment earlier. Naming the
    /// node, its type, and where the real cause is written is the whole difference between an
    /// unactionable alert and a diagnosis.</para>
    ///
    /// <para>🚨 <b>And it now says WHICH condition it was</b> (#3243). The single sentence below
    /// used to list both possibilities and commit to neither, because the grain genuinely could not
    /// tell them apart — <c>GetHostedHub</c> answered null for both. It reported both at fail
    /// level, so every pod rollout fingerprinted and ticketed a teardown race the message itself
    /// anticipated (incident e2028eb86d6a85a6 and its sibling 8bd7c9c44c12e40b, recurring across
    /// four deployments since mid-August). <see cref="HostedHubOutcome"/> carries the condition out
    /// of <c>HostedHubsCollection</c>, where it is known, so each one is now reported as what it
    /// is.</para>
    /// </summary>
    /// <param name="node">The node whose hub could not be constructed.</param>
    /// <param name="outcome">Which condition produced the missing hub.</param>
    /// <returns>The failure reason.</returns>
    internal static string HubConstructionFailureReason(MeshNode node, HostedHubOutcome outcome) =>
        outcome switch
        {
            HostedHubOutcome.HostShuttingDown =>
                $"Hub construction for {node.Path} (NodeType: {node.NodeType ?? "(null)"}) was refused "
                + "because this host (or an ancestor) is shutting down — an expected teardown race, "
                + "not a fault. Nothing failed and nothing was written; the next access re-activates "
                + "this node on a live host.",
            HostedHubOutcome.ConstructionFaulted =>
                $"Hub construction FAILED for {node.Path} (NodeType: {node.NodeType ?? "(null)"}): the "
                + "hub configuration threw. See the 'Failed to create hosted hub' entry logged "
                + "immediately before this one, which carries the real exception and its stack.",
            _ =>
                $"Hub construction returned no hub for {node.Path} (NodeType: {node.NodeType ?? "(null)"}). "
                + "Either the hub configuration threw — see the 'Failed to create hosted hub' entry logged "
                + "immediately before this one, which carries the real exception — or hosted-hub creation is "
                + "frozen because this host (or an ancestor) is disposing.",
        };

    /// <summary>
    /// The level the missing-hub line is logged at — a TICKETING decision, not a verbosity knob
    /// (#3243). Everything a portal reports as red becomes an incident and a GitHub issue
    /// (<c>Doc/Architecture/LogWatchTriage</c>), so a shutdown race logged at <c>fail:</c> is
    /// indistinguishable from a hub whose configuration is broken. Only
    /// <see cref="HostedHubOutcome.HostShuttingDown"/> is benign; everything else — including
    /// <see cref="HostedHubOutcome.Unclassified"/>, which is an unknown and not a shutdown — stays
    /// at <see cref="LogLevel.Error"/>.
    ///
    /// <para>Pure and <c>internal static</c> for the same reason as
    /// <see cref="HubConstructionFailureReason"/>: the classification IS the fix, so it is pinned
    /// by a test rather than by reading the call site.</para>
    /// </summary>
    /// <param name="outcome">Which condition produced the missing hub.</param>
    /// <returns>The log level to report it at.</returns>
    internal static LogLevel HubConstructionFailureLevel(HostedHubOutcome outcome) =>
        outcome == HostedHubOutcome.HostShuttingDown ? LogLevel.Debug : LogLevel.Error;

    /// <summary>
    /// True when an activation fault is the host/scope teardown race rather than a defect —
    /// the ACTIVATION-chain counterpart of <see cref="HubConstructionFailureLevel"/> (#3243).
    ///
    /// <para>Both classifiers already exist and are deliberately shared rather than re-derived
    /// here: <see cref="HubDisposingException.IsHubDisposal"/> covers the case where the hub
    /// announced its own disposal, and <see cref="HubDisposingException.IsDisposedContainer"/>
    /// the case a scope was closed underneath live work — an
    /// <see cref="ObjectDisposedException"/> naming a disposed service scope, which
    /// is exactly the signature #3243 was filed on. Both walk the exception CHAIN, because the
    /// fault reaches this arm wrapped.</para>
    /// </summary>
    /// <param name="ex">The activation fault; may be null.</param>
    /// <returns><c>true</c> when the fault is a teardown race.</returns>
    internal static bool IsActivationTeardownRace(Exception? ex) =>
        FaultClassifier.Classify(ex).IsTeardown;

    /// <summary>
    /// The level the activation-fault line is logged at — a TICKETING decision, not a verbosity
    /// knob, for the same reason <see cref="HubConstructionFailureLevel"/> is one (#3243).
    /// Everything a portal reports as red becomes an incident and a GitHub issue
    /// (<c>Doc/Architecture/LogWatchTriage</c>), so an expected teardown race logged at
    /// <c>fail:</c> is indistinguishable from an activation that genuinely cannot resolve.
    ///
    /// <para>🚨 Only the teardown race is benign. Anything else — a node that never resolved, a
    /// configuration that threw, an unknown — stays at <see cref="LogLevel.Error"/>, and nothing
    /// about the arm's BEHAVIOUR changes either way: the fault is still recorded on
    /// <c>activationFailures</c>, still pushed to <c>_hubReadyRaw.OnError</c>, and the grain still
    /// deactivates so the next access re-runs resolution.</para>
    /// </summary>
    /// <param name="ex">The activation fault; may be null.</param>
    /// <returns>The log level to report it at.</returns>
    internal static LogLevel ActivationFaultLevel(Exception? ex) =>
        IsActivationTeardownRace(ex) ? LogLevel.Debug : LogLevel.Error;

    /// <summary>
    /// What the activation-fault line says. Two sentences rather than one union, so a reader is
    /// told WHICH condition fired instead of being handed both and left to guess — the same
    /// correction <see cref="HubConstructionFailureReason"/> made for the sibling line.
    ///
    /// <para>🚨 This wording splits no incident and is not trying to: when a burst carries an
    /// exception, the fingerprint's discriminating text is the EXCEPTION's message and the
    /// reporter's prose is excluded by design, so that two catch sites printing one fault stay one
    /// ticket. The level above is what changes whether this is ticketed at all.</para>
    /// </summary>
    /// <param name="path">The address being activated.</param>
    /// <param name="ex">The activation fault; may be null.</param>
    /// <returns>The sentence to log.</returns>
    internal static string ActivationFaultReason(string path, Exception? ex) =>
        IsActivationTeardownRace(ex)
            ? $"activation of {path} was abandoned because the host (or its DI scope) is tearing "
              + "down — an expected teardown race, not a fault. Nothing was written; the next "
              + "access re-activates this node on a live host."
            : $"activation faulted for {path}";


    /// <summary>
    /// Composes the per-emission "enrich with HubConfiguration" step as an
    /// observable so the activation chain stays purely reactive.
    /// <para>
    /// 🚨 ALWAYS delegates to <see cref="IMeshNodeHubFactory.ResolveHubConfiguration"/>
    /// — even for static nodes that already carry HubConfiguration. The factory
    /// composes the node's own config WITH <c>DefaultNodeHubConfiguration</c>
    /// so cross-cutting concerns registered via
    /// <see cref="MeshBuilder.ConfigureDefaultNodeHub"/> (AI types, default
    /// layout areas, threads layout, API tokens settings tab, heartbeat,
    /// content collections, …) reach EVERY per-node hub.
    /// </para>
    /// <para>
    /// Previously this method short-circuited when <c>node.HubConfiguration is
    /// not null</c>, which meant every static node with an inline
    /// HubConfiguration (UserNodeType, CodeNodeType, ReleaseNodeType, …)
    /// silently bypassed the central <c>ConfigureDefaultNodeHub</c> overlay.
    /// Symptom: chat-from-user-page hung forever because
    /// <c>AppendUserMessageResponse</c> arrived at the user hub as RawJson —
    /// the AI types from <c>AddAI()</c>'s <c>ConfigureDefaultNodeHub</c> never
    /// reached the user hub's TypeRegistry. Same root cause for any other
    /// "default-node-hub" cross-cutting concern that "doesn't seem to apply"
    /// to a built-in NodeType.
    /// </para>
    /// </summary>
    private IObservable<MeshNode> ResolveHubConfigurationObservable(MeshNode node)
    {
        var hubFactory = meshHub.ServiceProvider.GetService<IMeshNodeHubFactory>();
        return hubFactory is null
            ? Observable.Return(node)
            : hubFactory.ResolveHubConfiguration(node);
    }

    private IGrainTimer? _keepAliveTimer;

    /// <summary>How often an activation checks whether it is a singleton on a draining pod.</summary>
    internal static readonly TimeSpan DrainWatchPeriod = TimeSpan.FromSeconds(2);

    private IGrainTimer? _drainWatchTimer;
    private int _activeOperations;
    // Wall-clock ticks when the CURRENT run of long-running operations began (0 = none active). Bounds
    // how long the keep-alive may extend: a hung AI stream (no timeout — #147) would otherwise hold
    // _activeOperations > 0 and re-arm DelayDeactivation every minute FOREVER, pinning the grain in memory
    // with no recovery short of a pod restart. Set on the 0→1 transition, cleared on →0.
    private long _longRunningStartedTicks;
    // Generous upper bound on a single run of long-running operations. Legit rounds — including nested
    // delegation trees where a parent holds its slot while a sub-thread works — complete well within this;
    // only a genuinely-hung endpoint exceeds it. Past this the keep-alive STOPS extending, Orleans
    // idle-collects the grain, and executionCts.Cancel() (RegisterForDisposal) cancels the stuck AI call.
    private static readonly TimeSpan MaxLongRunningOperationDuration = TimeSpan.FromMinutes(30);
    // #9159: the bound the CURRENT run of operations may last — the longest of the default cap and every
    // bound a hold in the run declared (BeginBoundedAsyncOperation). 0 = no run, the default applies.
    // Written under _lifetimeGate with the count it belongs to; cleared with the run clock on →0.
    private long _runBoundTicks;
    // #9159: the most a hold may DECLARE. A declared bound is the caller's word that its wait ends; this
    // ceiling keeps a wrong word from pinning an activation for days — #147's guarantee, widened, not lost.
    internal static readonly TimeSpan MaxDeclaredOperationBound = TimeSpan.FromHours(24);

    /// <summary>
    /// Pure: the bound of a run, measured from the RUN's start, after a hold joins it (#9159) — the
    /// longest of the run's current bound (<paramref name="currentRunBoundTicks"/>; 0 = the run starts
    /// now), the default cap, and the joining hold's OWN deadline: the time the run had already lasted
    /// when it joined (<paramref name="elapsedInRunTicks"/>) plus its declared bound clamped to
    /// <paramref name="ceilingTicks"/>. Counting the elapsed time is what gives a hold that joins a run
    /// already in flight its whole budget, rather than the budget minus the run's age. A hold that
    /// declares nothing (<paramref name="declaredTicks"/> 0) leaves the run's bound as it was, so the
    /// #147 cap for an undeclared operation is unchanged.
    /// </summary>
    internal static long RunBoundAfterJoin(
        long currentRunBoundTicks, long elapsedInRunTicks, long declaredTicks, long defaultTicks, long ceilingTicks)
    {
        var bound = Math.Max(currentRunBoundTicks, defaultTicks);
        return declaredTicks <= 0
            ? bound
            : Math.Max(bound, Math.Max(elapsedInRunTicks, 0) + Math.Min(declaredTicks, ceilingTicks));
    }

    /// <summary>
    /// Pure decision for the keep-alive timer (unit-testable without an Orleans cluster/clock): a
    /// long-running-operation RUN whose start is known has exceeded the cap. <paramref name="startedTicks"/>
    /// == 0 means no run is active (or the clock was cleared) — never expired. See #147.
    /// </summary>
    internal static bool LongRunningOperationCapExceeded(long startedTicks, long nowTicks, long maxDurationTicks)
        => startedTicks != 0 && nowTicks - startedTicks > maxDurationTicks;

    /// <summary>
    /// Pure decision of ONE keep-alive tick (#9566): the run has outlived the bound it DECLARED -
    /// <paramref name="runBoundTicks"/>, the field <see cref="HoldActivation"/> writes under the lifetime gate
    /// through <see cref="RunBoundAfterJoin"/> - or the default cap when none was recorded (0: no run, or no hold
    /// declared one). The timer hands over the RAW field, so the fall-back to the default lives here, in one place
    /// a test drives, instead of in an inline expression inside a grain-timer lambda that no test could reach.
    /// The behaviour is the expression the timer carried before; only its home changed.
    /// </summary>
    internal static bool KeepAliveCapExceeded(long startedTicks, long nowTicks, long runBoundTicks)
        => LongRunningOperationCapExceeded(
            startedTicks, nowTicks,
            runBoundTicks == 0 ? MaxLongRunningOperationDuration.Ticks : runBoundTicks);

    /// <summary>
    /// Starts a long-running operation scope.
    /// Increments the active operation counter and calls DelayDeactivation immediately.
    /// The grain timer periodically renews while counter > 0.
    /// Thread-safe: can be called from any thread (streaming loop, thread pool).
    /// </summary>
    private IDisposable BeginLongRunningOperation() =>
        HoldActivation("long-running operation", LogLevel.Information);

    /// <summary>
    /// <see cref="BeginLongRunningOperation"/> for an operation bounded by design (#9159): the run it
    /// joins may last up to <paramref name="maxDuration"/> (clamped to
    /// <see cref="MaxDeclaredOperationBound"/>) before the keep-alive stops extending the grain.
    /// </summary>
    private IDisposable BeginBoundedLongRunningOperation(TimeSpan maxDuration) =>
        HoldActivation("long-running operation", LogLevel.Information, maxDuration);

    /// <summary>
    /// Pins this activation against idle collection until the returned scope is disposed: it counts
    /// into <see cref="_activeOperations"/>, for which the keep-alive timer renews
    /// <c>DelayDeactivation</c> every minute, bounded by <see cref="MaxLongRunningOperationDuration"/>
    /// (#147). Shared by the hub's long-running operations and the hub BUILD (see
    /// <see cref="OnActivateAsync"/>): the build used to be pinned implicitly by the grain calls
    /// parked on it, and since those are answered on acceptance (#5286) nothing else keeps an
    /// otherwise idle activation alive while it builds.
    /// </summary>
    /// <param name="purpose">What holds the activation, for the log line.</param>
    /// <param name="level">Level of the start/end lines — one hold per activation build is not an
    /// Information-level event; a long-running hub operation is.</param>
    /// <param name="declaredBound">The longest this hold can legitimately run (#9159); <c>default</c>
    /// declares nothing and leaves the run at the default cap.</param>
    /// <returns>The hold; disposing it more than once releases it once.</returns>
    private IDisposable HoldActivation(string purpose, LogLevel level, TimeSpan declaredBound = default)
    {
        // Stamp the start of the active-operation RUN on the 0→1 transition so the keep-alive timer can
        // bound it (see MaxLongRunningOperationDuration / #147).
        // Counted under the lifetime gate so the #6623 retirement decision can never read a count
        // this hold has already raised (see TryRetire).
        lock (_lifetimeGate)
        {
            if (++_activeOperations == 1)
            {
                Volatile.Write(ref _longRunningStartedTicks, DateTime.UtcNow.Ticks);
                Volatile.Write(ref _runBoundTicks, 0);
            }
            Volatile.Write(ref _runBoundTicks, RunBoundAfterJoin(
                Volatile.Read(ref _runBoundTicks),
                DateTime.UtcNow.Ticks - Volatile.Read(ref _longRunningStartedTicks),
                declaredBound.Ticks,
                MaxLongRunningOperationDuration.Ticks, MaxDeclaredOperationBound.Ticks));
        }
        // DelayDeactivation is thread-safe in Orleans; guarded because a round can start
        // on a pool thread after the activation already died (teardown race).
        TryDelayDeactivation(TimeSpan.FromMinutes(10));
        logger.Log(level, "Grain {GrainId}: {Purpose} started (active={Count})",
            this.GetPrimaryKeyString(), purpose, Volatile.Read(ref _activeOperations));

        var released = 0;
        return new LongRunningOperationScope(() =>
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            int remaining;
            var retire = false;
            lock (_lifetimeGate)
            {
                remaining = --_activeOperations;
                if (remaining == 0)
                {
                    Volatile.Write(ref _longRunningStartedTicks, 0);   // run ended — clear the bound clock
                    Volatile.Write(ref _runBoundTicks, 0);             // …and the bound it ran under (#9159)
                    // The last subscriber may have gone WHILE this hold was up; that release could
                    // not retire the activation then, so it left the decision pending (#6623).
                    retire = _retirementPending && TryRetire();
                }
            }
            logger.Log(level, "Grain {GrainId}: {Purpose} completed (active={Count})",
                this.GetPrimaryKeyString(), purpose, remaining);
            if (retire)
                Retire();
        });
    }

    private sealed class LongRunningOperationScope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    // #6623 — the lifetime counts behind the retirement decision, all moved under _lifetimeGate:
    // how many server-side streams the hubs of this activation serve (one lease each, see
    // GrainSubscriberLeases), whether a PERSON ever reached it (sticky), and whether a retirement
    // was due while a hold was up. The gate is a short SYNCHRONOUS critical section over plain
    // counters — nothing inside it waits or posts — so a hold or a lease is counted either before
    // the decision (and blocks it) or after it, never in between.
    private readonly object _lifetimeGate = new();
    private int _subscriberLeases;
    private bool _servedAPerson;
    private bool _retirementPending;
    private bool _retiring;

    /// <summary>
    /// Takes one subscriber lease (<see cref="GrainSubscriberLeases"/>). The workspace takes it
    /// when it registers a server-side stream and releases it when that stream is disposed.
    /// </summary>
    /// <param name="byPerson">Whether the subscribe carried a person's identity.</param>
    /// <returns>The lease; disposing it more than once releases it once.</returns>
    private IDisposable AcquireSubscriberLease(bool byPerson)
    {
        lock (_lifetimeGate)
        {
            _subscriberLeases++;
            _servedAPerson |= byPerson;
        }
        var released = 0;
        return new LongRunningOperationScope(() =>
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            bool retire;
            lock (_lifetimeGate)
                retire = --_subscriberLeases == 0 && TryRetire();
            if (retire)
                Retire();
        });
    }

    /// <summary>
    /// Records that a delivery to this activation carried a person's identity
    /// (<see cref="AccessService.ReaderOf"/>). Called from the grain's own delivery seam AND from
    /// the hub's delivery pipeline, because a same-silo delivery reaches the hosted hub directly
    /// and never passes the grain.
    /// </summary>
    /// <param name="context">The delivery's identity.</param>
    private void NotePerson(AccessContext? context)
    {
        if (Volatile.Read(ref _servedAPerson) || AccessService.ReaderOf(context) is null)
            return;
        lock (_lifetimeGate)
        {
            _servedAPerson = true;
            _retirementPending = false;
        }
    }

    /// <summary>
    /// 🚨 The end of an activation that only the PLATFORM ever used (#6623). Call under
    /// <see cref="_lifetimeGate"/> when the last subscriber has gone or the last hold has ended;
    /// true means "retire now" and the caller runs <see cref="Retire"/> outside the gate.
    ///
    /// <para><b>Why.</b> A boot step reads many nodes as System through the process's mesh-node
    /// cache — <c>GetMeshNodeStream(path).Take(1)</c> — and each read builds the node's hub. The read
    /// leaves a cache mirror subscribed to it, which the cache's idle sweep releases after ten
    /// subscriber-free minutes; after that nothing ended the activation but Orleans' own idle
    /// collection, fifteen minutes later. So every node a boot pass touched stayed resident for about
    /// 25 minutes, all of them at once on the first replica of a generation — about 1,000 node hubs at
    /// about 5 MB each on the public instance. Nothing was pinned forever; the activations simply had
    /// no owner of their lifetime once their reader had gone.</para>
    ///
    /// <para><b>The rule.</b> When the LAST server-side stream of an activation ends, and no delivery
    /// to it ever carried a person's identity, it has nothing left to do: ask Orleans to deactivate it
    /// now. The next access builds it again, as after any idle collection. Not to an instance
    /// singleton (<c>RelocateOnDrain</c>), which lives for its own work rather than for subscribers,
    /// and not to a hub already tearing down. While a hold is up (the build, a long-running
    /// operation — <see cref="HoldActivation"/>) the decision is kept PENDING and taken again when
    /// the last hold ends, so a subscriber leaving mid-build does not lose it.</para>
    ///
    /// <para><b>Why "never a person".</b> A reader who navigates away and back closes and reopens its
    /// streams; retiring the hub between the two would rebuild it on every navigation. Such an
    /// activation keeps Orleans' idle collection, exactly as before. The flag is sticky for the
    /// activation's life because one person is enough to make that the right trade.</para>
    ///
    /// <para>Event-driven: it runs on the release that brings a count to zero. No timer, no sweep. A
    /// lease or hold taken AFTER the decision meets an activation that is deactivating — the case
    /// every Orleans idle collection already presents, which a subscriber rides out through its
    /// re-ask and a hold through the disposal it registered.</para>
    /// </summary>
    /// <returns>True when the caller must retire the activation.</returns>
    private bool TryRetire()
    {
        _retirementPending = false;
        if (_retiring || _servedAPerson || _subscriberLeases != 0)
            return false;
        if (_hub is not { RunLevel: MessageHubRunLevel.Started } hub || hub is MessageHub { IsDisposing: true })
            return false;
        if (hub.ServiceProvider.GetService(typeof(HostDrainSignal)) is HostDrainSignal signal
            && signal.Relocates(hub.Address))
            return false;
        if (_activeOperations != 0)
        {
            _retirementPending = true;
            return false;
        }
        _retiring = true;
        return true;
    }

    /// <summary>Asks Orleans to deactivate an activation <see cref="TryRetire"/> released.</summary>
    private void Retire()
    {
        logger.LogDebug(
            "Grain {GrainId}: its last subscriber has gone and only the platform ever used this activation "
            + "— deactivating instead of waiting for idle collection (#6623)",
            this.GetPrimaryKeyString());
        TryDeactivateOnIdle();
    }


    /// <summary>
    /// Subscribes to <see cref="HubReady"/> (Synchronized ReplaySubject(1)) and posts
    /// the delivery when the hub emits. Post-activation, the ReplaySubject cache fires
    /// the OnNext synchronously off the cached hub and the hub's verdict is returned;
    /// pre-activation, the subscription queues and fires when OnNext lands, and the call
    /// is answered at once as ACCEPTED (<see cref="MessageDeliveryState.Submitted"/>) —
    /// a failure reached later is NACKed to the sender by <see cref="NackParkedDelivery"/>,
    /// never held in the Orleans call past its ResponseTimeout (#5286 / #5417).
    /// Synchronize() serializes the OnNext notifications across reentrant subscribers so
    /// the order is well-defined.
    /// </summary>
    public Task<IMessageDelivery> DeliverMessage(IMessageDelivery delivery)
    {
        // 🚨 A DisposeRequest to an activation that never built its hub instantiates nothing: it is
        // answered Ignored and the activation is released. Building the hub only to tear it down
        // would cost a full activation for no change — and a NodeType's recycle cascade fans out
        // to every instance of the type on the strength of this (see OnActivateAsync).
        if (!_activationStarted && DisposeRequestEnvelope.TryRead(delivery, out var dispose))
        {
            logger.LogInformation(
                "Grain {GrainId}: DisposeRequest arrived before this activation built its hub — nothing "
                + "to dispose, and the hub is deliberately NOT built to be torn down "
                + "(cascadedFrom={CascadedFrom}; reason: {Reason})",
                this.GetPrimaryKeyString(), dispose!.CascadedFrom ?? "(direct)",
                dispose.Reason ?? DisposeRequest.ReasonNotStated);
            TryDeactivateOnIdle();
            return Task.FromResult(Acknowledge(delivery).Ignored());
        }

        // 🚨 A GRAIN ON A LEAVING HOST MUST NOT ACCEPT WORK IT CANNOT ANSWER (#5256).
        //
        // From ApplicationStopping on, OrleansRoutingService refuses EVERY outbound delivery from
        // this process ("Host is shutting down, cannot route to …") — so a hub here can still
        // RECEIVE, but nothing it says reaches a hub on another silo: not a SubscribeAck, not the
        // first Full, not a response, not the RecycleAnnouncement's StreamEndedEvent. The grain
        // used to go on accepting deliveries for that whole window (the silo is still Active in
        // membership, so the directory keeps routing to it; on a pod that window is the length of
        // the termination grace period). Every subscriber that reached an owner here during a roll
        // was answered into the void and waited out its own budget — the "no initial state arrived
        // within 30s" of #5256 / #1114, the 60 s request timeouts of #5230 / #2254.
        // Measured in ADrainingSiloDoesNotSilenceItsSubscribersTest: the owner answered the
        // subscribe with an Ack and a Full within 1 ms, and both were refused at the router.
        //
        // The one leg that still works from a leaving host is the RESULT of this very grain call —
        // it travels back to the calling silo's RoutingGrain, which NACKs the sender from a
        // healthy process. So refuse HERE, with the transient ShuttingDown verdict and this
        // activation's tag: the sender rides it out through its existing recycle re-arm, exactly
        // as it rides out any other recycle. And hand the address off: a MIGRATION to another active
        // silo (HandOffTheAddress — not a plain deactivation, which this still-Active silo would
        // re-place locally), so the ride-out ends on a live owner instead of on this one again.
        // No timer, no retry here.
        //
        // Unconditional — including while a hub build or a long-running operation holds this
        // activation. Whatever such an activation would do with the delivery, its answer takes the
        // same refused router, so accepting it is the silent wait this gate exists to remove; the
        // refusal at least tells the sender. (The migration itself waits for the activation to go
        // idle, so the held work is not cut short by the hand-off.)
        // 🚨 …and an always-on SINGLETON leaves a pod the moment it begins to DRAIN (HostDrainSignal, the
        // first /drain probe) — not 30 minutes later at SIGTERM: the same refusal and hand-off, opted in
        // per hub (RelocateOnDrain), so the sessions that hold the pod open are not disturbed.
        if (meshHub.IsLeaving() || MustRefuseOnDrain())
            return Task.FromResult(RefuseBecauseTheHostIsLeaving(delivery));

        EnsureActivationStarted();

        // 🚨 THE DELIVERY'S OWN IDENTITY IS THE ONLY ONE. Its AccessContext crossed the silo boundary
        // inside the envelope; nothing ambient on the call (an Orleans RequestContext value) is a
        // statement about THIS delivery. Such a value belongs to the calling FLOW, and a flow is
        // reused — a hub drain routes many turns on one flow, a shared emission runs many callers'
        // continuations on one thread — so it can name whoever that flow carried before. This used to
        // REPLACE the envelope's identity with RequestContext "UserId" whenever the two differed.
        // Pinned by ARemoteGrainCallCarriesOnlyItsOwnIdentityTest;
        // Doc/Architecture/AccessContextPropagation → "A turn inherits nothing".

        // #6623: remember, for the life of this activation, that a PERSON reached it. Sticky by
        // design — see TryRetire for the one decision it feeds.
        NotePerson(delivery.AccessContext);

        // 🚨 THE GRAIN CALL IS ANSWERED NOW, NEVER WHEN THE HUB IS BUILT — issues #5286 / #5417.
        //
        // This used to return a TaskCompletionSource completed from the HubReady arms below, which
        // made the Orleans call's ACKNOWLEDGEMENT wait on the whole hub ACTIVATION: node resolution,
        // NodeType binding, assembly load, a cold compile. Activation is deliberately allowed to run
        // past 30 s (FirstNodeResolutionTimeout bounds only the first emission; enrichment is
        // slow-but-bounded, and WaitForCompileSettled disarms its own clock while a compile is in
        // flight) — and Orleans' ResponseTimeout is a 30 s caller-side give-up timer. So every
        // delivery to a hub that took longer than that to build came back to RoutingGrain as a
        // TimeoutException, which it (correctly, per ATimedOutDeliveryIsStillHeldByTheCallee)
        // reports to the sender as the TERMINAL "Delivery to 'Store' failed: Response did not
        // arrive on time in 00:00:30" — while the delivery itself was still parked here and was
        // posted to the hub moments later. Production printed the shape exactly: a young
        // activation (Total Enqueued=5), NumRunning=5, QueuedWorkItems=0, IdlenessTimeSpan=0 —
        // five reentrant DeliverMessage calls, every one of them waiting on HubReady.
        //
        // The two outcomes are now split by WHEN the verdict exists:
        //  - the hub is already built (the steady state, and any delivery that finds the Replay
        //    buffer filled): the arms below run synchronously INSIDE the Subscribe, and the verdict
        //    is returned in the acknowledgement exactly as before (#3045 — RoutingGrain reads
        //    State / SenderWasNacked / GetFailureMessage off it);
        //  - the hub is still being built: the delivery is ACCEPTED (Submitted) and parked in the
        //    same ordered HubReady subscription it always was. If the build later fails, or the
        //    hub refuses the delivery, the sender is NACKed from HERE, through the mesh — the same
        //    shape the Monolith router already uses for an activation fault
        //    (RoutingServiceBase: Mesh.Post(new DeliveryFailure(delivery){ ErrorType =
        //    Unavailable }, o => o.ResponseFor(delivery))). Answer-once holds: the ack carries no
        //    Failed state, so RoutingGrain never NACKs a second time.
        //
        // 🚨 …AND A PARKED DELIVERY IS ANSWERED THE MOMENT ITS HOST BEGINS TO LEAVE (#7470). The
        // intake gate above refuses what arrives AFTER ApplicationStopping; a delivery accepted just
        // BEFORE it was parked on the build and, when the build finished, posted to a hub whose every
        // answer the leaving router then refused. Its sender waited out its whole budget — 330
        // SubscribeRequests from one cache hub at once on the roll measured on #7470. So the park
        // races the host's stop (HubReadyUnlessTheHostLeaves): whichever comes first decides, and a
        // stop that comes first settles the delivery as the transient ShuttingDown refusal the intake
        // gate would have given it. NackParkedDelivery stamps that refusal so the leaving router lets
        // it out (OrleansRoutingService.LeavingHostRefusalProperty) — the one answer that must still
        // leave a stopping host, because it is what sends the sender to the next activation.
        var settlement = new DeliverySettlement();
        HubReadyUnlessTheHostLeaves().Subscribe(
            hub =>
            {
                if (hub is null)
                {
                    Settle(LeavingHostRefusal(delivery));
                    return;
                }
                // 🚨 THE ACKNOWLEDGEMENT CARRIES THE VERDICT, NOT THE BODY — issue #3045. Orleans
                // deep-copies a grain call's RESULT with the same JsonCodec as its arguments, so
                // returning the delivery made every payload cross the boundary TWICE. The caller
                // (RoutingGrain.DeliverToGrainRoute) reads State, SenderWasNacked and
                // GetFailureMessage() — all of which survive — and never Message. The failure arms
                // below strip for the same reason: a NACK's own transport must not be the thing it
                // is reporting on.
                IMessageDelivery verdict;
                try { verdict = Acknowledge(hub.DeliverMessage(delivery)); }
                catch (Exception ex)
                {
                    // Classified by the SAME rule RoutingGrain applied when this throw used to fault
                    // the grain call (a disposal race is ShuttingDown, anything else terminal), so
                    // the sender's verdict does not depend on whether the hub was built in time.
                    verdict = Acknowledge(delivery).Failed(
                        $"Delivery to {this.GetPrimaryKeyString()} threw while posting to its hub: {ex.Message}",
                        RoutingGrain.ClassifyDeliveryException(ex));
                }
                Settle(verdict);
            },
            // 🚨 CLASSIFY, at the one place that knows. Both arms used to take the UNCLASSIFIED
            // Failed(string) overload, so the DeliveryFailure that reached the caller carried
            // ErrorType.Unknown — indistinguishable from a handler blowing up, from a bad request,
            // from anything. Callers therefore could not tell "the target could not START" (an
            // availability fact, retryable — Orleans deactivates and the next access re-runs
            // resolution from scratch) apart from a genuine defect, and mapped it to a 500 with a
            // fail:-level log. That is issue #1693: one NullReferenceException inside
            // AdvancedBusinessRules' activation was reported to the content route as an unclassified
            // failure and alerted as if the ROUTE were broken.
            //
            // Unavailable is the member whose whole contract is "NO VERDICT WAS REACHED … retryable
            // by construction", which is exactly what an activation fault is. ShuttingDown is the
            // matching transient for the disposal race — the same classification
            // MonolithRoutingService already mints for it, so the two hosting models agree, and the
            // consumers with their own recovery machinery (SynchronizationStream's resubscribe
            // latch) ride it out instead of tearing down.
            ex => Settle(Acknowledge(delivery).Failed(
                $"Hub activation failed for {this.GetPrimaryKeyString()}: {ex.Message}",
                ErrorType.Unavailable)),
            () => Settle(Acknowledge(delivery).Failed(
                $"Hub disposed before delivery for {this.GetPrimaryKeyString()}.",
                ErrorType.ShuttingDown)));

        if (!settlement.TryParkWithoutVerdict(out var synchronousVerdict))
            return Task.FromResult(synchronousVerdict);
        buildSeam?.Parked(this.GetPrimaryKeyString(), delivery);
        return Task.FromResult(Acknowledge(delivery).Submitted());

        // Runs once, on whichever thread HubReady answers on: inside the Subscribe above (the hub is
        // built — the verdict rides the acknowledgement) or later, off the activation chain (the
        // acknowledgement has already gone out, so a failure must reach the sender some other way).
        void Settle(IMessageDelivery verdict)
        {
            // FIRST ARM WINS. Take(1) follows the OnNext it forwards with an OnCompleted, and that
            // completion is not "the hub was disposed" — it is the end of a subscription that has
            // already delivered. (The TaskCompletionSource this replaced absorbed it by construction:
            // a second TrySetResult is a no-op.)
            if (!settlement.TryClaim())
                return;
            if (settlement.TrySettleSynchronously(verdict))
                return;
            NackParkedDelivery(delivery, verdict);
        }
    }

    /// <summary>
    /// Decides — race-free — whether a delivery's verdict was reached while
    /// <see cref="DeliverMessage"/> was still on the stack (so it can ride the acknowledgement) or
    /// only after the acknowledgement went out (so the sender must be told separately).
    /// <see cref="HubReady"/> answers from the activation chain's thread, not the grain turn, so the
    /// two can interleave; one compare-and-swap on a three-state word decides which side won.
    /// </summary>
    private sealed class DeliverySettlement
    {
        private const int Open = 0, ParkedWithoutVerdict = 1, SettledSynchronously = 2;
        private int state = Open;
        private int claimed;
        private IMessageDelivery? verdict;

        /// <summary>
        /// Claims the right to settle. Exactly one of the <see cref="HubReady"/> arms may settle a
        /// delivery; every later arm (Take(1)'s trailing OnCompleted) is ignored.
        /// </summary>
        /// <returns><c>true</c> for the first caller only.</returns>
        public bool TryClaim() => Interlocked.Exchange(ref claimed, 1) == 0;

        /// <summary>
        /// Records <paramref name="settled"/> as the acknowledgement's verdict, if the
        /// acknowledgement has not gone out yet.
        /// </summary>
        /// <param name="settled">The verdict the hub (or the activation) reached.</param>
        /// <returns><c>true</c> when the verdict will ride the acknowledgement; <c>false</c> when the
        /// acknowledgement already went out as "accepted".</returns>
        public bool TrySettleSynchronously(IMessageDelivery settled)
        {
            // Written BEFORE the swap: Interlocked is a full fence, so a caller that observes
            // SettledSynchronously also observes the verdict.
            verdict = settled;
            return Interlocked.CompareExchange(ref state, SettledSynchronously, Open) == Open;
        }

        /// <summary>
        /// Called once, after the <see cref="HubReady"/> subscription is made: parks the delivery
        /// when no verdict has been reached, otherwise hands back the verdict that was.
        /// </summary>
        /// <param name="settled">The synchronous verdict, when this returns <c>false</c>.</param>
        /// <returns><c>true</c> when the delivery is parked and its acknowledgement is "accepted".</returns>
        public bool TryParkWithoutVerdict(out IMessageDelivery settled)
        {
            if (Interlocked.CompareExchange(ref state, ParkedWithoutVerdict, Open) == Open)
            {
                settled = null!;
                return true;
            }
            settled = verdict!;
            return false;
        }
    }

    /// <summary>
    /// The sender of a PARKED delivery — one whose acknowledgement already went out as "accepted" —
    /// learns a failure here, because nothing downstream of the acknowledgement can tell it any
    /// more. Posted through the mesh hub exactly as the Monolith router answers the same fault
    /// (<c>RoutingServiceBase</c>), so the NACK takes the ordinary route back to the sender and
    /// matches its <c>Observe(...)</c> on RequestId. Carries the classification this grain reached
    /// (<see cref="ErrorType.Unavailable"/> for an activation fault, <see cref="ErrorType.ShuttingDown"/>
    /// for a disposal) — and for a hub-side refusal, the verdict the hub RECORDED with the same
    /// text-rule fallback RoutingGrain applies, so the sender reads the same answer whichever path
    /// delivered it.
    /// </summary>
    /// <param name="delivery">The parked delivery, as the sender sent it.</param>
    /// <param name="verdict">The verdict reached after the acknowledgement went out.</param>
    private void NackParkedDelivery(IMessageDelivery delivery, IMessageDelivery verdict)
    {
        // Failed only — the SAME rule RoutingGrain.DeliverToGrainRoute applies to the synchronous
        // verdict, so the sender's answer does not depend on whether the hub was built in time.
        // Ignored (the storm breaker / aggregate shedder refusing intake) deliberately mints no
        // DeliveryFailure on either path: answering it feeds the loop it breaks (see
        // IMessageDelivery.WasAcceptedForDelivery, #1174). SenderWasNacked: the failing site
        // already answered (answer once).
        if (verdict.State != MessageDeliveryState.Failed || verdict.SenderWasNacked)
            return;
        var failureMessage = verdict.GetFailureMessage()
                             ?? $"Delivery to '{this.GetPrimaryKeyString()}' failed at its owning hub.";
        var errorType = verdict.GetFailureErrorType(OrleansRoutingService.ClassifyRoutedFailure(failureMessage));
        logger.LogWarning(
            "Grain {GrainId}: a delivery accepted while the hub was still being built could not be served — "
            + "NACKing sender {Sender} as {ErrorType}: {Failure} ({MessageType}, {DeliveryId})",
            this.GetPrimaryKeyString(), delivery.Sender, errorType, failureMessage,
            delivery.Message?.GetType().Name ?? "(null)", delivery.Id);
        // The answer-once contract (AnswerPolicy): no NACK for a NACK, none for a message nobody
        // waits on — and none once the mesh is tearing down, when the recipients are gone.
        if (delivery.Sender is null || !delivery.MayAnswer()
            || meshHub.RunLevel >= MessageHubRunLevel.DisposeHostedHubs)
            return;
        if (buildSeam is null)
            Post();
        else
            buildSeam.BeforeParkedNack(this.GetPrimaryKeyString()).Take(1).Subscribe(_ => Post());

        void Post()
        {
            // Routing infrastructure's OWN post: carry the requester's identity when it had one, run
            // under System when it did not — never a null principal (AccessContextPropagation).
            var access = meshHub.ServiceProvider.GetService<AccessService>();
            using (delivery.AccessContext is null ? access?.ImpersonateAsSystem() : null)
                meshHub.Post(
                    new DeliveryFailure(delivery) { ErrorType = errorType, Message = failureMessage },
                    // 🚨 EVERY parked-delivery failure notice is stamped (#7470, #9009). The stamp is the
                    // one thing a leaving host's router still lets out, and it is inert while the host
                    // runs. It used to be added only to a ShuttingDown notice posted after the host had
                    // begun to leave. A hub-build FAULT settled just before the stop posted an UNSTAMPED
                    // notice, and a stop landing in the hop between this post and the router's stop
                    // check dropped it, so the requester waited out its whole budget. A notice is never
                    // itself answered or re-converted, so stamping all of them cannot feed a loop. See
                    // LeavingHostRefusalProperty.
                    o => o.ResponseFor(delivery).WithProperty(OrleansRoutingService.LeavingHostRefusalProperty, true));
        }
    }

    /// <summary>
    /// <see cref="HubReady"/>'s first notification — or <c>null</c> when this activation's host begins
    /// to leave first (#7470). A built hub replays synchronously and so always wins when it exists;
    /// an unbuilt one loses to the stop, and the parked delivery is refused instead of being handed
    /// to a hub whose answers can no longer leave the process.
    /// </summary>
    private IObservable<IMessageHub?> HubReadyUnlessTheHostLeaves()
    {
        var ready = HubReady.Take(1).Select(hub => (IMessageHub?)hub);
        // The steady state — the hub is built — needs no race: the replay answers synchronously, so
        // the hot path takes no stop registration per delivery.
        return _hub is not null
            ? ready
            : ready.Amb(HostLeaving().Select(_ => (IMessageHub?)null));
    }

    /// <summary>
    /// One notification when the hosting process begins to stop (<see cref="IHostApplicationLifetime.ApplicationStopping"/>,
    /// the signal <see cref="HubLeavingExtensions.IsLeaving"/> and the router's stop gate read), at
    /// once when it already has; never on a host with no application lifetime.
    /// </summary>
    private IObservable<Unit> HostLeaving()
        => Observable.Defer(() => WhenStopping(
            meshHub.ServiceProvider.GetService<IHostApplicationLifetime>()?.ApplicationStopping
            ?? CancellationToken.None));

    /// <summary>
    /// One notification when <paramref name="stopping"/> is cancelled (at once when it already is);
    /// never for a token that cannot be cancelled.
    ///
    /// <para>🚨 <b>Unsubscribing UNREGISTERS, never disposes, the registration</b> (review of #7734).
    /// <c>CancellationTokenRegistration.Dispose()</c> blocks until a callback running on another
    /// thread has finished. In <see cref="HubReadyUnlessTheHostLeaves"/> this sits under <c>Amb</c>:
    /// when the readiness arm wins, Rx disposes this arm while holding Amb's gate, and if the stop's
    /// callback is at that moment waiting for the same gate, both threads wait on each other, and
    /// <c>ApplicationStopping</c> never returns. <c>Unregister()</c> never waits; a callback already
    /// running finishes on its own. The same inversion and the same cure as <c>IoPool</c>'s drain
    /// registration. Pinned by <c>HostStopSignalTest</c>.</para>
    /// </summary>
    /// <param name="stopping">The host's stopping token.</param>
    internal static IObservable<Unit> WhenStopping(CancellationToken stopping)
        => Observable.Create<Unit>(observer =>
        {
            if (!stopping.CanBeCanceled)
                return Disposable.Empty;
            var registration = stopping.Register(() =>
            {
                observer.OnNext(Unit.Default);
                observer.OnCompleted();
            });
            return Disposable.Create(() => registration.Unregister());
        });

    /// <summary>
    /// The delivery as an ACKNOWLEDGEMENT — state, id, sender, target, access context and every
    /// property intact, body replaced by a marker. See
    /// <see cref="DeliveryPayloadBounds.WithoutEchoedPayload"/> (issue #3045) for why the body's
    /// return trip is pure cost.
    /// </summary>
    /// <param name="delivery">The delivery this grain is about to answer with.</param>
    /// <returns>The same verdict, without the body.</returns>
    private static IMessageDelivery Acknowledge(IMessageDelivery delivery) =>
        DeliveryPayloadBounds.WithoutEchoedPayload(delivery);

    /// <summary>
    /// True when this activation's hub is an instance SINGLETON (<see cref="HostDrainExtensions.RelocateOnDrain"/>)
    /// and its pod has begun to drain (<see cref="HostDrainSignal"/>): it must not stay here.
    /// </summary>
    private bool MustLeaveOnDrain() =>
        _hub is { } built
        && built.ServiceProvider.GetService(typeof(HostDrainSignal)) is HostDrainSignal signal
        && signal.MustLeave(built.Address);

    /// <summary>
    /// True when this activation's hub is bound to a NodeType THIS process is below the package floor of
    /// (<see cref="HostDrainExtensions.LeaveWhenBelowFloor"/>, MeshWeaver#8765): it serves only the
    /// diagnosis card here, and a silo of a newer build would serve the type.
    /// </summary>
    private bool MustLeaveBelowFloor() =>
        _hub is { } built
        && built.ServiceProvider.GetService(typeof(HostDrainSignal)) is HostDrainSignal signal
        && signal.IsBelowFloor(built.Address);

    /// <summary>0 until this activation has reported its below-floor hand-off — once per activation.</summary>
    private int _belowFloorReported;

    /// <summary>
    /// True when a delivery to this drain-bound singleton must be REFUSED rather than served: drain has
    /// begun AND the activation can actually leave — a hand-off is already under way, or another silo is
    /// Active and not draining to take it (#6092 review, #6865). With nowhere to go (a single-pod
    /// instance, every peer draining too, or every survivor still joining) it keeps serving exactly as before drain existed, until SIGTERM's
    /// <c>IsLeaving()</c> takes over — a refusal there would only bounce the work for the whole grace
    /// period with no relocation to show for it.
    /// </summary>
    private bool MustRefuseOnDrain() =>
        MustLeaveOnDrain()
        && (Volatile.Read(ref _handOffRequested) != 0 || AnotherActiveSilo() is not null);

    /// <summary>0 until this activation has reported that its host is leaving — the report is once per activation.</summary>
    private int _leavingReported;

    /// <summary>
    /// 0 until this activation has reported that its pod began to DRAIN. Kept apart from
    /// <see cref="_leavingReported"/> so the drain report never swallows the later SIGTERM report.
    /// </summary>
    private int _drainReported;

    /// <summary>0 until this activation has asked Orleans to move it off its leaving host.</summary>
    private int _handOffRequested;

    /// <summary>
    /// Moves this activation to another ACTIVE silo — once, and only from a leaving host (#5256).
    ///
    /// <para>🚨 <b>A migration with an explicit target, never <c>DeactivateOnIdle</c>.</b> A leaving
    /// silo is still <c>Active</c> in membership for as long as it lingers, and a plain deactivation
    /// frees the address while other silos' directory caches still point here: the next delivery is
    /// forwarded back to this silo, which re-places it LOCALLY ([PreferLocalPlacement], and this silo
    /// is compatible) — a fresh activation on the leaving host, which refuses again, and so on. Measured
    /// in the bulk run of <c>ADrainingSiloDoesNotSilenceItsSubscribersTest</c>: five activations of one
    /// address on the leaving silo inside five seconds, and the subscriber's distinct-activation budget
    /// spent on them. <c>MigrateOnIdle</c> hands the placement director a hint naming another silo, and
    /// the directory is re-pointed as part of the move, so forwarded deliveries follow it.</para>
    ///
    /// <para>No other active, non-draining silo (the last one leaving, every peer draining too, or a
    /// survivor still joining): nothing is moved and nothing is latched, so a later refusal asks again
    /// once a survivor is Active.</para>
    ///
    /// <para>🚨 <b>Never to another DRAINING silo (#6865).</b> Membership cannot tell a draining peer
    /// from a healthy one — a pod in its preStop drain stays <c>Active</c> — so when two pods drained
    /// at once a singleton was handed back and forth between them every drain-watch tick for the whole
    /// drain, each copy torn down before its first write landed. <see cref="AnotherActiveSilo"/> now
    /// excludes every silo that has announced its drain (<see cref="ClusterDrainRoster"/>), and ranks
    /// the rest with a fixed hash so independent pods agree. Still a limit: two silos that SIGTERM at
    /// once without a preStop drain announce nothing, and there the hop is bounded and loud as
    /// before.</para>
    /// </summary>
    /// <param name="chosen">A target already chosen by the caller (the below-floor hand-off), or null to choose one.</param>
    /// <returns>True only when THIS call committed a migration request.</returns>
    private bool HandOffTheAddress(SiloAddress? chosen = null)
    {
        if (_deactivated || Volatile.Read(ref _handOffRequested) != 0)
            return false;
        var target = chosen ?? AnotherActiveSilo();
        if (target is null)
        {
            // Not latched: a survivor may still be joining, and the next refusal asks again.
            logger.LogDebug(
                "Grain {GrainId}: its host is stopping and no other silo is active yet — keeping this "
                + "activation until one is",
                this.GetPrimaryKeyString());
            return false;
        }
        if (Interlocked.Exchange(ref _handOffRequested, 1) != 0)
            return false;
        // Save and restore the ambient hint rather than removing it: a caller in this execution flow
        // may have set one of its own (OrleansRoutingService does the same around Attach).
        var hintKey = global::Orleans.Runtime.Placement.IPlacementDirector.PlacementHintKey;
        var previous = RequestContext.Get(hintKey);
        RequestContext.Set(hintKey, target);
        try
        {
            MigrateOnIdle();
            logger.LogInformation(
                "Grain {GrainId}: handing the address off to silo {Target} — its host is stopping",
                this.GetPrimaryKeyString(), target);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            // Same TOCTOU as TryDeactivateOnIdle: the activation died between the check and the call,
            // so the hand-off has already happened by other means.
            logger.LogDebug(ex,
                "Grain {GrainId}: MigrateOnIdle after the activation died — treating as no-op",
                this.GetPrimaryKeyString());
            return false;
        }
        finally
        {
            if (previous is null)
                RequestContext.Remove(hintKey);
            else
                RequestContext.Set(hintKey, previous);
        }
    }

    /// <summary>
    /// An ACTIVE, NOT DRAINING silo other than this one, or <c>null</c> when there is none (#6865).
    ///
    /// <para>Draining is this silo's <see cref="ClusterDrainRoster"/> — the peers that announced their
    /// drain — because Orleans membership still reports a draining pod <c>Active</c>. With every other
    /// silo draining (or none Active) the answer is <c>null</c>: the address STAYS where it is and keeps
    /// serving, exactly the documented no-survivor behaviour, instead of moving onto a pod that is
    /// leaving too and being handed straight back.</para>
    ///
    /// <para>The pick is <see cref="DrainHandOffTarget"/> — rendezvous hashing with a FIXED hash over the
    /// key and each candidate's identity, so every process ranks the candidates for one address the same
    /// way. The previous spread used <c>string.GetHashCode</c>, which .NET randomises per process, so two
    /// draining pods had no reason to agree.</para>
    /// </summary>
    /// <returns>The target silo, or <c>null</c>.</returns>
    /// <param name="otherBuildOnly">
    /// True for a below-floor hand-off (MeshWeaver#8765): the target must be of the replacement cohort AND
    /// of a build other than this process's own — moving to a silo of the same build cannot meet the floor.
    /// </param>
    private SiloAddress? AnotherActiveSilo(bool otherBuildOnly = false)
    {
        var membership = ServiceProvider.GetService<IClusterMembershipService>();
        var local = ServiceProvider.GetService<ILocalSiloDetails>()?.SiloAddress;
        if (membership is null || local is null)
            return null;
        var draining = ServiceProvider.GetService<ClusterDrainRoster>()?.Current;
        // The replacement cohort (MeshWeaver#8765): during a roll, hand off to a silo of the build that is
        // taking over, never to one of the build that is leaving — see DrainHandOffTarget.Choose.
        var manifest = ServiceProvider.GetService<IClusterManifestProvider>()?.Current;
        var grainType = this.GetGrainId().Type;
        var candidates = membership.CurrentSnapshot.Members.Values
            .Where(m => m.Status == SiloStatus.Active
                        && !m.SiloAddress.Equals(local)
                        && draining?.Contains(m.SiloAddress) != true)
            .Select(m => m.SiloAddress);
        string? BuildOf(SiloAddress silo) => PlatformBuildGrainPropertyAttribute.BuildOf(manifest, silo, grainType);
        return otherBuildOnly
            ? DrainHandOffTarget.ChooseAnotherBuild(
                this.GetPrimaryKeyString(), candidates, BuildOf, PlatformBuildInfo.PlatformVersion)
            : DrainHandOffTarget.Choose(this.GetPrimaryKeyString(), candidates, BuildOf);
    }

    /// <summary>
    /// The verdict for a delivery that reaches this grain after its host began stopping — see the
    /// note in <see cref="DeliverMessage"/> (#5256). Returned as the grain call's RESULT, because
    /// that is the one path from a leaving host that still reaches the sender: the calling silo's
    /// <c>RoutingGrain</c> NACKs it. Transient (<see cref="ErrorType.ShuttingDown"/>), worded
    /// through <see cref="ShutdownNack.RejectingNow"/> so every classifier reads it as "re-ask",
    /// and tagged with this activation so a rider's budget counts one leaving owner as ONE
    /// teardown rather than a recycle loop. Also hands the address off.
    /// </summary>
    /// <param name="delivery">The delivery being refused.</param>
    /// <returns>The failed acknowledgement.</returns>
    private IMessageDelivery RefuseBecauseTheHostIsLeaving(IMessageDelivery delivery)
    {
        var refusal = LeavingHostRefusal(delivery);
        HandOffTheAddress();
        return refusal;
    }

    /// <summary>
    /// The <see cref="ErrorType.ShuttingDown"/> verdict for a delivery this activation cannot answer
    /// because its host is leaving — the refusal itself, without the hand-off, so it can be reached
    /// from off the grain turn (a parked delivery settled by the host's stop, #7470). The hand-off
    /// follows from the sender's re-ask, which reaches the intake gate on a grain turn.
    /// </summary>
    /// <param name="delivery">The delivery being refused.</param>
    /// <returns>The failed acknowledgement.</returns>
    private IMessageDelivery LeavingHostRefusal(IMessageDelivery delivery)
    {
        var grainId = this.GetPrimaryKeyString();
        if (Interlocked.Exchange(ref _leavingReported, 1) == 0)
            logger.LogInformation(
                "Grain {GrainId}: its host is stopping, so nothing this activation says can leave the "
                + "process — refusing new deliveries as ShuttingDown and handing the address off "
                + "(first refused: delivery {DeliveryId} from {Sender})",
                grainId, delivery.Id, delivery.Sender);
        return Acknowledge(delivery).Failed(
            ShutdownNack.RejectingNow(
                grainId,
                // The HUB's identity when there is one (#6602): the hub's own NACKs (MessageService,
                // MessageHub) tag the hub instance, so tagging the grain here made ONE leaving
                // activation read as two distinct ones to every subscriber's re-arm budget.
                $"{ShutdownNack.FormatActivationTag((object?)_hub ?? this)}, its host is stopping",
                $"cannot answer delivery {delivery.Id}"),
            ErrorType.ShuttingDown);
    }


    /// <inheritdoc />
    // No `async` — see the DisposalCompleted subscription below. The turn returns immediately and
    // the work that used to be awaited hangs off the signal instead.
    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        var grainId = this.GetPrimaryKeyString();
        logger.LogInformation("Grain {GrainId} deactivating: reason={Reason}", grainId, reason.ReasonCode);

        // FIRST: flip the lifetime flag so every straggler (activation-source emission,
        // heartbeat KeepAlive, round BeginOperation, disposal action) that fires from here
        // on takes the graceful no-op path in TryDeactivateOnIdle / TryDelayDeactivation
        // instead of throwing against a soon-to-be-Invalid activation.
        _deactivated = true;

        // Tear down activation subscription so any in-flight emission can't try to
        // instantiate the hub after deactivation began. (Rx dispose cannot stop an
        // ALREADY-in-flight OnNext — CompleteActivation's _deactivated guard covers that.)
        _activationSubscription?.Dispose();
        _activationSubscription = null;

        // Complete the ready-signal so any pending DeliverMessage subscribers wake up
        // with OnCompleted and fail-fast with DeliveryFailure.
        //
        // 🚨 Deliberately NOT disposed. An in-flight activation emission racing this
        // deactivation may still call OnNext/OnError on the subject; after OnCompleted
        // those are safe no-ops by the Rx subject contract, but after Dispose they throw
        // ObjectDisposedException — straight into the activation source's TaskPool work
        // item, i.e. the same unobserved-fatal channel as the invalid-activation throw
        // (2026-07-03 teardown race). The subject holds one buffered hub reference at
        // most and dies with the grain — GC covers it.
        try { _hubReadyRaw.OnCompleted(); } catch { /* already terminated */ }

        var hub = _hub;
        if (hub != null)
        {
            try
            {
                // 🚨 SAY WHO AND WHY BEFORE DISPOSING (#4888). Orleans deactivation is the
                // largest single source of direct Dispose() in the mesh, and until this the hub
                // could only report itself as "a direct Dispose() (no routed DisposeRequest)" —
                // honest, and useless to the reader of a [DISPOSE-DISCARD], which is the Error
                // that becomes an ISSUE. That report names the discarded message, its sender and
                // the gates it was parked behind, and then could not say which teardown threw it
                // away; the answer was one line above, in the deactivation log, and went nowhere.
                //
                // FIRST CAUSE WINS inside the claim: a hub already asked to recycle by name keeps
                // that attribution, so this never overwrites a routed DisposeRequest that started
                // the teardown before Orleans caught up.
                (hub as MessageHub)?.NoteDirectDisposalBy(
                    $"Orleans deactivating grain {grainId}",
                    FormatDeactivationReason(reason.ReasonCode.ToString(), reason.Description));
                // Dispose FIRST, then abort the current turn — never the other way round (#6648):
                // a cancel that lands while IsShuttingDown is still false reaches a mid-init hub's
                // HandleInitialize as an unexplained cancellation and latches it FAILED at Error.
                hub.DisposeAbortingCurrentTurn();

                // 🚨 The dispose FLUSH runs on the mesh's serial write lanes AFTER this returns. On a
                // silo stop, IoPoolSiloTeardown disposes those lanes once the catalog reports every
                // grain deactivated — which it does the moment this method returns — so without
                // this the flush was refused and the hub's pending state lost (MeshWeaver#9543).
                // Registering only records the signal; nothing here waits.
                // The owner is the HUB ADDRESS (what the stop's Error line names), not the grain key.
                // 🚨 AND its reactive dispose actions (MeshWeaver#9684): those ARE the flush, they are fire-and-forget,
                // and DisposalCompleted fires without them — so waiting on it alone let the stop dispose the lanes
                // under every queued flush (the same burst of refusals, on a build that already carried #9543).
                ioPools.TrackDisposalBeforeRelease(MessageHubGrainDisposal.UntilFlushed(hub), hub.Address.ToString());

                // 🚨 SUBSCRIBE — do not await. A grain turn is a single-threaded scheduler, so
                // awaiting here parks it, and the disposal we are waiting for may itself need a
                // turn to complete. The unload is not something this turn has to witness: it is
                // work that belongs to the DisposalCompleted signal, so it goes in the callback
                // and the turn returns immediately.
                //
                // This also gets the gate right for free, which the previous shape did not. There
                // is no timer to race and therefore no "the wait expired, unload anyway" branch:
                // the callback runs when the hub REPORTS it drained, or it never runs at all. If
                // disposal never completes, the context is simply retained until the process exits
                // — a memory cost, chosen over an unload with a live user, which costs the process
                // (CI 32713409169: a dedicated thread faulted on its first managed call, JITting a
                // dynamic method whose allocator was gone — see AlcLeaseRegistry for the dump).
                //
                // Take(1) unsubscribes on the first emission, so the subscription cannot outlive
                // the signal and root this grain's context (cf. the discarded-timer-roots-the-hub
                // defect). A disposal FAULT goes to the error arm and unloads nothing: we did not
                // observe the hub finish, so we have not earned it.
                // 🚨 The fault handling is FLUENT (.Catch), not a try/catch around the Subscribe.
                // A try/catch here can only see a throw from the synchronous subscribe call — a
                // fault travelling through the stream arrives later, on another thread, and sails
                // straight past it. Catch turns that fault into an EMPTY sequence, so OnNext never
                // runs and the context is kept: a hub that faulted is a hub we never saw finish.
                hub.DisposalCompleted
                    .Take(1)
                    .Catch<Unit, Exception>(ex =>
                    {
                        logger.LogError(
                            ex, "Grain {GrainId}: hub disposal faulted — KEEPING its load context", grainId);
                        return Observable.Empty<Unit>();
                    })
                    .Subscribe(_ => UnloadContextIfSafe(reason, grainId));
            }
            catch (Exception ex)
            {
                // Only the SYNCHRONOUS half — CancelCurrentExecution/Dispose throwing on this
                // turn. Everything the stream reports is handled fluently above.
                logger.LogError(ex, "Grain {GrainId}: hub disposal failed — KEEPING its load context", grainId);
            }
        }
        else
        {
            // No hub was ever built, so nothing ever ran out of this context.
            UnloadContextIfSafe(reason, grainId);
        }
        // 🚨 The unload is gated on a POSITIVE drain report and never on a timer. It used to run
        // unconditionally: wait up to 5 s for DisposalCompleted, log "moving on", unload anyway —
        // i.e. the one case where we KNEW a user was still live was also a case where we unloaded.
        // A retained context costs memory until process exit; an unload with a live user costs the
        // process (CI 32713409169: a dedicated thread faulted on its first managed call, JITting a
        // dynamic method whose allocator was gone — see AlcLeaseRegistry for the dump analysis).
        //
        // 🚨 STILL A NARROWER GAP (per-ALC accounting): DisposalCompleted covers the hub's action
        // blocks and message round-trips, not mesh-shared pooled I/O leaves (DrainAll here would
        // cancel every OTHER grain's work). A leaf started by this grain's hub that still
        // references this ALC is not counted. AlcLeaseRegistry is the mechanism for closing that —
        // it is applied to the script-compilation contexts, which are retired far more often than
        // grain contexts; wiring the pool's leaves to it needs per-leaf ownership the pool does
        // not carry yet.
        //
        // 🚨 SILO SHUTDOWN IS NOT SAFE, and this comment used to claim it was — on the grounds
        // that "MeshTeardownHostedService drains the whole mesh before the scope dies". It does,
        // but it runs in StoppedAsync, i.e. AFTER every hosted service's StopAsync — and the silo
        // IS a hosted service. So on shutdown the order is: silo stops → every grain deactivates
        // → every one of these Unload() calls runs → only THEN does the mesh drain. Every pooled
        // leaf still executing this ALC's compiled types was live across that unload. That is the
        // native use-after-unload SIGSEGV at/near process exit, after every test has passed (#613).
        //
        // On shutdown the unload also buys NOTHING: the process is terminating, so the OS reclaims
        // the mapping regardless. Unloading is only worth doing on a LIVE silo, where reclaiming a
        // superseded ALC actually returns memory. So skip it here and let the process exit — and
        // for the live-silo case IoPoolSiloTeardown now cancels + joins the pools before the silo
        // releases, which is what makes any remaining unload safe.
        return base.OnDeactivateAsync(reason, cancellationToken);
    }

    /// <summary>
    /// Unloads this grain's collectible context, if unloading it is safe and worth doing. Called
    /// ONLY from the <c>DisposalCompleted</c> subscription (or directly when no hub was ever
    /// built) — never on a timer, so an unload always follows a positive drain report.
    /// </summary>
    private void UnloadContextIfSafe(DeactivationReason reason, string grainId)
    {
        var context = loadContext;
        loadContext = null;
        if (context == null || IsSiloShuttingDown(reason))
            return;
        try
        {
            context.Unload();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Grain {GrainId}: unloading the load context failed", grainId);
        }
    }

    /// <summary>
    /// Is this deactivation the silo going away (as opposed to idle collection, a recycle, or an
    /// application request)? Only then is skipping the ALC unload correct: the process is exiting,
    /// so the unload reclaims nothing and is purely the use-after-unload window.
    /// </summary>
    /// <remarks>
    /// <see cref="DeactivationReasonCode.ShuttingDown"/> ONLY. Every other reason — idle
    /// collection, <see cref="DeactivationReasonCode.Migrating"/>, an application request, a
    /// recycle — happens on a LIVE silo, where unloading the superseded context genuinely returns
    /// memory and must keep happening.
    /// </remarks>
    private static bool IsSiloShuttingDown(DeactivationReason reason)
        => reason.ReasonCode is DeactivationReasonCode.ShuttingDown;

    /// <summary>
    /// Synchronous lookup for built-in MeshNodes via IStaticNodeProvider. For
    /// instance nodes that have no HubConfiguration of their own, resolves the
    /// NodeType's HubConfiguration from the same static registry — this avoids
    /// the stream-cache path which would route a SubscribeRequest back through
    /// this same grain and deadlock on _hubReady. Returns null if nothing is
    /// found.
    /// </summary>
    private MeshNode? TryResolveStaticNode(string addressPath)
    {
        var staticNode = meshHub.ServiceProvider.FindStaticNode(addressPath);
        if (staticNode is null) return null;
        // Definition-only catalog type-def: it supplies HubConfiguration BY NAME (role B — resolved
        // in EnrichWithNodeType for the catalog's instances) but is NOT the runtime node at this
        // path. Fall through to the path resolver / stream cache so Postgres' nodeType:NodeType
        // partition root is served as @<Type>. See Doc/Architecture/NodeTypeCatalogs.md.
        if (staticNode.IsDefinitionOnly) return null;
        if (staticNode.HubConfiguration is not null) return staticNode;

        // Instance node (NodeType = "User", "Markdown", etc.) with no
        // HubConfiguration. Look up the NodeType's HubConfiguration from the
        // static registry so we can skip the stream-cache path entirely.
        if (!string.IsNullOrEmpty(staticNode.NodeType))
        {
            var nodeTypeNode = meshHub.ServiceProvider.FindStaticNode(staticNode.NodeType);
            if (nodeTypeNode?.HubConfiguration is not null)
                return staticNode with { HubConfiguration = nodeTypeNode.HubConfiguration };
        }
        return staticNode;
    }
}



/// <summary>
/// Tracks the state of a grain's Orleans stream subscription: how many events of each kind
/// have been seen, how many errors occurred, the latest stream position, and whether the
/// owning grain has been deactivated.
/// </summary>
public record StreamActivity
{
    /// <summary>Count of received events keyed by event kind / stream namespace.</summary>
    public ImmutableDictionary<string, int> EventCounter { get; init; } = ImmutableDictionary<string, int>.Empty;
    /// <summary>Number of stream errors observed.</summary>
    public int ErrorCounter { get; init; }
    /// <summary>The latest stream sequence token (stream position) seen, if any.</summary>
    public StreamSequenceToken? Token { get; init; }
    /// <summary>Whether the grain owning this stream activity has been deactivated.</summary>
    public bool IsDeactivated { get; init; }
}



