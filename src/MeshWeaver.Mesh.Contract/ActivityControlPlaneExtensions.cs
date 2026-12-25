using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using MeshWeaver.Data;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

[assembly: InternalsVisibleTo("MeshWeaver.Hosting.Test")]

namespace MeshWeaver.Mesh;

/// <summary>
/// Helpers for the Activity Control Plane — the canonical pattern where the
/// owning hub watches its OWN <see cref="MeshNodeReference"/> stream for
/// <see cref="ActivityLog.RequestedStatus"/> patches and translates them into
/// internal state-machine transitions (cancel, restart, etc.). See
/// <c>Doc/Architecture/ActivityControlPlane.md</c>.
///
/// <para>
/// The Status / RequestedStatus pair decouples request from current state:
/// <c>Status</c> is "what's actually happening", <c>RequestedStatus</c> is
/// "what the user wants to happen". A consumer (UI button, automated control,
/// orchestrating script) patches <c>RequestedStatus</c> via
/// <see cref="MeshNodeStreamExtensions.UpdateMeshNode"/>; the hub picks up
/// the patch and reacts.
/// </para>
/// </summary>
public static class ActivityControlPlaneExtensions
{
    /// <summary>
    /// Subscribe to <paramref name="hub"/>'s own MeshNode stream, project
    /// <see cref="ActivityLog.RequestedStatus"/>, and invoke
    /// <paramref name="onRequestedStatus"/> whenever it changes (including the
    /// initial emission when the hub first observes its own activity content).
    ///
    /// <para>
    /// Returns an <see cref="IDisposable"/> the caller is expected to register
    /// with the hub's lifetime (typically via
    /// <c>hub.RegisterForDisposal(...)</c> from a
    /// <c>WithInitialization</c> callback). When the hub is disposed the
    /// subscription tears down with it.
    /// </para>
    ///
    /// <para>
    /// The handler runs on whatever scheduler the upstream stream emits on —
    /// usually the hub's own action block. Treat it as hub-reachable code:
    /// no <c>await</c>, compose via <c>IObservable</c> chains for follow-up
    /// work. See <c>Doc/Architecture/AsynchronousCalls.md</c>.
    /// </para>
    /// </summary>
    /// <param name="hub">The owning hub — typically an Activity hub or a
    /// NodeType hub that runs operations on its own content.</param>
    /// <param name="onRequestedStatus">Callback invoked with the latest
    /// <see cref="ActivityStatus"/> request. <c>null</c> means there's no
    /// pending request (the activity content has no <c>RequestedStatus</c>
    /// or the field has been cleared after a transition).</param>
    /// <param name="logger">Optional logger; the subscription's <c>OnError</c>
    /// is forwarded here so a faulted control-plane subscription doesn't
    /// silently disappear.</param>
    public static IDisposable WatchControlPlane(
        this IMessageHub hub,
        Action<ActivityStatus?> onRequestedStatus,
        ILogger? logger = null)
    {
        if (hub is null) throw new ArgumentNullException(nameof(hub));
        if (onRequestedStatus is null) throw new ArgumentNullException(nameof(onRequestedStatus));

        logger ??= hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.ActivityControlPlane");

        if (SkipOnTransientProbe(hub, logger, "ActivityControlPlane subscription") is { } inert)
            return inert;

        var workspace = hub.GetWorkspace();

        // Self-healing: a faulted control-plane subscription must NOT leave the
        // activity unobserved (the same "observer dies before terminal" hole that
        // stranded mid-stream threads). On fault, re-establish after a short delay
        // — never a one-shot that silently dies. Mirrors
        // ThreadExecution.InitializeThreadLifecycle. A disposed guard + SerialDisposable
        // make the re-establish stop cleanly when the hub tears down. See
        // Doc/Architecture/ActivityControlPlane.md → "Recovery on activation".
        return SubscribeHubWatcher(
            hub,
            () => workspace.GetMeshNodeStream()
                .Select(node => node.ContentAs<ActivityLog>(hub.JsonSerializerOptions)?.RequestedStatus)
                .DistinctUntilChanged(),
            onRequestedStatus,
            logger,
            "ActivityControlPlane subscription");
    }

    /// <summary>
    /// Sibling of <see cref="WatchControlPlane"/> for job-orchestration cases where the
    /// trigger isn't a single status field but a more general "this state needs work
    /// done now" condition (e.g., thread has unprocessed user messages and isn't already
    /// executing). Pure reactive composition — no flags, no Throttle, no scheduler hops:
    ///
    /// <list type="number">
    ///   <item><description>Source: hub's own MeshNode stream.</description></item>
    ///   <item><description><c>DistinctUntilChanged</c> on a caller-supplied
    ///     fingerprint so the same actionable state isn't dispatched twice.</description></item>
    ///   <item><description><c>Where</c> on a caller-supplied predicate to filter to
    ///     states that warrant dispatch.</description></item>
    ///   <item><description><c>SelectMany</c> on a caller-supplied dispatch function
    ///     returning <c>IObservable&lt;Unit&gt;</c> — chained writes, posts, and acks
    ///     all compose as one observable per round.</description></item>
    /// </list>
    ///
    /// <para>
    /// The returned <see cref="IDisposable"/> tears the subscription down. Caller is
    /// expected to register it with the hub's lifetime — typically via
    /// <c>hub.RegisterForDisposal(...)</c> from a <c>WithInitialization</c> callback.
    /// </para>
    /// </summary>
    /// <typeparam name="TFingerprint">Fingerprint type — usually a value tuple of the
    /// dispatch-relevant fields. Equality semantics drive
    /// <see cref="System.Reactive.Linq.Observable.DistinctUntilChanged{TSource,TKey}(IObservable{TSource},Func{TSource,TKey})"/>.</typeparam>
    /// <param name="hub">The owning hub.</param>
    /// <param name="fingerprint">Project a MeshNode to a value that compares equal when
    /// the dispatchable state hasn't changed.</param>
    /// <param name="needsDispatch">Returns <c>true</c> when this MeshNode state warrants
    /// a dispatch round.</param>
    /// <param name="dispatch">Returns an <c>IObservable&lt;Unit&gt;</c> that emits when
    /// the round is fully committed. Errors propagate to the subscription's OnError;
    /// the subscription stays alive (next state change will re-dispatch).</param>
    /// <param name="logger">Optional logger; subscription faults are forwarded here.</param>
    public static IDisposable WatchSubmission<TFingerprint>(
        this IMessageHub hub,
        Func<MeshNode, TFingerprint> fingerprint,
        Func<MeshNode, bool> needsDispatch,
        Func<MeshNode, IObservable<System.Reactive.Unit>> dispatch,
        ILogger? logger = null)
    {
        if (hub is null) throw new ArgumentNullException(nameof(hub));
        if (fingerprint is null) throw new ArgumentNullException(nameof(fingerprint));
        if (needsDispatch is null) throw new ArgumentNullException(nameof(needsDispatch));
        if (dispatch is null) throw new ArgumentNullException(nameof(dispatch));

        logger ??= hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.JobOrchestration");

        if (SkipOnTransientProbe(hub, logger, "Submission watcher") is { } inert)
            return inert;

        // Atomic single-flight guard. The upstream `GetMeshNodeStream` can emit
        // multiple distinct fingerprints before any single dispatch's async
        // commit (CreateNodeRequest + workspace.Update) has landed; without
        // the guard each fires its own DispatchRound with a fresh response id.
        // Concat doesn't help because the inner dispatch completes synchronously
        // (DispatchRound is fire-and-forget). The flag is per-watcher (one per
        // hub), set on entry, cleared on dispatch completion — the next state
        // change re-evaluates `needsDispatch` against current state and either
        // dispatches a fresh round (legitimate next round) or drops (in-flight
        // round set IsExecuting=true).
        var dispatching = 0;

        // Self-healing: a faulted submission watcher must NOT die silently — if it
        // does, the hub stops draining pending input / dispatching the next round
        // and every observer waiting on the result parks forever (the live-path
        // sibling of the init-recovery deadlock). On fault we reset the single-flight
        // guard and re-establish after a short delay. Mirrors WatchControlPlane and
        // ThreadExecution.InitializeThreadLifecycle.
        return SubscribeHubWatcher<System.Reactive.Unit>(
            hub,
            () => hub.GetWorkspace().GetMeshNodeStream()
                .DistinctUntilChanged(fingerprint)
                .Where(needsDispatch)
                .Where(_ => System.Threading.Interlocked.CompareExchange(ref dispatching, 1, 0) == 0)
                .SelectMany(node => dispatch(node)
                    .Catch<System.Reactive.Unit, Exception>(ex =>
                    {
                        logger?.LogWarning(ex,
                            "Submission dispatch failed on {Address}; next state change will retry",
                            hub.Address);
                        return System.Reactive.Linq.Observable.Empty<System.Reactive.Unit>();
                    })
                    .Finally(() => System.Threading.Interlocked.Exchange(ref dispatching, 0))),
            _ => { },
            logger,
            "Submission watcher",
            // Release the single-flight guard a faulted in-flight dispatch may have
            // left set, so the re-established watcher can dispatch.
            onTransientFault: () => System.Threading.Interlocked.Exchange(ref dispatching, 0));
    }

    /// <summary>
    /// 🚨 <b>A TRANSIENT NODE PROBE HAS NO MESH NODE, so it must not run the node control
    /// plane.</b> Returns an inert disposable when <paramref name="hub"/> is such a probe, and
    /// <c>null</c> — meaning "carry on and install the watcher" — for every real hub.
    ///
    /// <para>A probe hub (<c>content-type-registration/{guid}</c>, <c>$model-probe/{guid}</c>,
    /// <c>$schema-probe/{guid}</c>, …) exists so a NodeType's HubConfiguration can be BUILT —
    /// registering its content type / snapshotting its type registry is the build's side effect —
    /// and is disposed in the same breath. <c>AsTransientNodeProbe</c> states the contract
    /// outright, and <c>MeshDataSource.SubscribeToOwnDeletionInit</c> already honours it for the
    /// per-node watchers it installs. The Activity Control Plane is the one watcher that did not:
    /// it is installed by the ADOPTER (<c>KernelContainer</c> and every Activity-shaped NodeType)
    /// from its own <c>WithInitialization</c>, so a guard placed per-adopter is a guard the next
    /// adopter will not have. It belongs here, at the seam they all go through.</para>
    ///
    /// <para><b>What it cost.</b> Every mesh start wrote one ERROR-level line per swept
    /// Activity-shaped NodeType — <c>ActivityControlPlane subscription faulted on
    /// content-type-registration/… — re-establishing</c>, carrying a bare
    /// <c>InvalidOperationException("Failed to create stream")</c> — because the probe's own-node
    /// reduce has no started data source to reduce from. <c>Information</c> and above ships to
    /// Loki and <c>Error</c> is what operators alert on, so this was a per-boot false alarm about
    /// a non-event. The classifier below could not save it: the three terminal branches test for
    /// <c>HubDisposingException</c>, a deserialization <c>MeshNodeStreamException</c> and a
    /// routing <c>NotFound</c>, and a causeless <c>InvalidOperationException</c> matches none, so
    /// it fell through to "genuinely transient" — <c>LogError</c> plus a 1 s re-establish timer
    /// armed against a hub that is already being disposed (the #991 TimerQueue-root shape, whose
    /// only current safety is the ordering accident that <c>RegisterForDisposal</c> disposes a late
    /// registrant immediately). A NodeType that also declares a content type got one step further
    /// and opened a <c>sync/</c> sub-hub into the probe's own disposal instead — the
    /// <c>ProbeHubCostTest</c> warning <c>startDataSources: false</c> exists to remove. One root,
    /// two faces. Systemorph/MeshWeaver#2990.</para>
    ///
    /// <para>🚨 <b>Not a classification change.</b> "Transient" keeps meaning exactly what it
    /// meant — <i>the node is alive and will come back</i>. The cure is that the watcher is never
    /// installed on a hub for which that can never be true, not that its fault is reported more
    /// quietly.</para>
    /// </summary>
    /// <param name="hub">The hub a watcher is about to be installed on.</param>
    /// <param name="logger">Optional logger; the skip is recorded at Debug.</param>
    /// <param name="context">Short name of the watcher, for the Debug line.</param>
    /// <returns>An inert <see cref="IDisposable"/> to hand back to the caller when the hub is a
    /// transient probe; <c>null</c> when the watcher must be installed normally.</returns>
    private static IDisposable? SkipOnTransientProbe(IMessageHub hub, ILogger? logger, string context)
    {
        if (hub.Configuration.Get<TransientNodeProbe>() is null)
            return null;

        logger?.LogDebug(
            "{Context} not installed on {Address}: a transient node probe has no mesh node, so a "
            + "watcher of its own node has nothing to observe and nothing to re-establish (#2990)",
            context, hub.Address);
        return System.Reactive.Disposables.Disposable.Empty;
    }

    /// <summary>
    /// Subscribes to <paramref name="source"/> and keeps a control-plane / submission
    /// watcher alive across <b>transient</b> faults by re-establishing after a short
    /// delay — but treats a <b>terminal</b> fault as terminal. This is THE subscription
    /// primitive for any watcher whose death would leave a hub half-alive (its process
    /// keeps running while its control plane is dead — the #891 wedges-to-zero violation);
    /// never subscribe such a watcher with a bare log-and-die <c>OnError</c> handler.
    ///
    /// <para>Four fault classes, in classification order:</para>
    /// <list type="number">
    ///   <item><description><b>Own hub tearing down</b> — a
    ///     <see cref="HubDisposingException"/> naming THIS watcher's own
    ///     <paramref name="address"/>: the hub the watcher belongs to has begun disposing, so
    ///     the mesh-node stream can no longer create its <c>sync/</c> sub-hub and every
    ///     subscribe throws. TERMINAL and NOT a fault — the watcher is meant to die with its
    ///     hub (a fresh activation installs fresh watchers). Re-establishing here logged an
    ///     ERROR for routine teardown and armed a 1 s <see cref="Observable.Timer(TimeSpan)"/>
    ///     rooted at the hub that is being collected — the #991 leak shape, on the exact code
    ///     path #991 identified as "teardown is when the fault happens". Logged at Debug and
    ///     stopped.</description></item>
    ///   <item><description><b>Poisoned own content</b> — a
    ///     <see cref="MeshNodeStreamException"/> with
    ///     <see cref="MeshNodeErrorCode.Deserialization"/>: the watched node's own content
    ///     cannot be materialized. TERMINAL for re-establish purposes: the faulted stream
    ///     replays the same emission, so re-establishing is a 1 Hz poison loop, not a
    ///     recovery. Logged CRITICAL and surfaced through
    ///     <paramref name="onPoisonedContent"/> so the failure lands in a visible sink
    ///     (e.g. the compile park registry) instead of a single log line.</description></item>
    ///   <item><description><b>Own node gone</b> — a routing
    ///     <see cref="ErrorType.NotFound"/> <see cref="DeliveryFailureException"/>: the node
    ///     this watcher exists to observe is gone / unroutable. Re-establishing then just
    ///     re-issues a doomed cross-hub <c>SubscribeRequest</c> every second forever — the
    ///     prod compile-activity storm of 2026-06-10 (4999 NotFound round-trips through the
    ///     single RoutingGrain in 14 min, starving unrelated subscriptions). That is the
    ///     exact "resubscribe to recover from a state that shouldn't happen" pattern the
    ///     deleted 2026-06-08 watchdog was. STOP; the orphaned hub idle-disposes.</description></item>
    ///   <item><description><b>Own hub failed to initialize</b> — the fault IS the failure this
    ///     watcher's own hub recorded (<see cref="IsOwnHubFailed"/>, hub-owned watchers only). The hub
    ///     stays FAILED for this activation and its streams replay the failure, so a re-open can only
    ///     meet it again: once a minute, or once a second where the stream still replays a value
    ///     before it. STOP, at Warning; the hub has said why at Error
    ///     (MeshWeaver#10118).</description></item>
    ///   <item><description><b>Everything else</b> — a genuinely transient fault (hub
    ///     hiccup, cross-hub delivery blip, a stalled query provider) where the source must not
    ///     be left unobserved: re-establish with a fresh subscription on a PACED cadence
    ///     (<see cref="ReEstablishBackoff"/>: 1 s, 2 s, 5 s, 15 s, 30 s, then every 60 s),
    ///     counted over consecutive faults with no emission in between — an emission proves the
    ///     source is reading again and restarts the cadence at 1 s. Each re-open is a WARNING
    ///     naming the watcher; a run that reaches the 60 s cap is reported ONCE at ERROR as a
    ///     sustained outage (and its recovery once at Information), never once per re-open — so
    ///     a real outage neither floods the Error channel (which files incidents) nor hammers the
    ///     failing dependency once a second. The watcher never gives up: one that stopped would
    ///     leave its hub half-alive (#891).</description></item>
    /// </list>
    /// </summary>
    /// <typeparam name="T">Element type produced by the observed source.</typeparam>
    /// <param name="source">Factory that (re-)creates the observable to watch; called once per
    /// establish attempt so each re-establish gets a fresh subscription.</param>
    /// <param name="onNext">Invoked for every element the source emits.</param>
    /// <param name="address">The hub/node address this watcher belongs to (used for log context and
    /// own-node-gone detection).</param>
    /// <param name="logger">Optional logger for transient-fault and terminal-stop diagnostics.</param>
    /// <param name="faultLogContext">Short human-readable name of the watcher, included in fault logs.</param>
    /// <param name="onTransientFault">Optional callback run before a transient re-establish, e.g. to
    /// release a single-flight guard a faulted in-flight dispatch may have left set.</param>
    /// <param name="scheduleReEstablish">Test seam for how a transient re-establish is
    /// scheduled. Production default is an <see cref="Observable.Timer(TimeSpan)"/> of
    /// <see cref="ReEstablishBackoff"/> off the action block; a seam given here replaces the
    /// timer (and therefore the delay) wholesale. Returns the <see cref="IDisposable"/> that CANCELS the pending
    /// schedule — the returned watcher disposes it, so tearing the watcher down also drops
    /// the timer off the process-wide <c>TimerQueue</c> (#991).</param>
    /// <param name="onPoisonedContent">Optional visible sink invoked (once, with the fault) when
    /// the watcher stops on poisoned own content — route it somewhere a user/operator can see
    /// (park registry, health surface), not just a log.</param>
    /// <remarks>
    /// 🚨 For a watcher that a HUB owns — one whose <see cref="IDisposable"/> goes to
    /// <c>hub.RegisterForDisposal</c> — use <see cref="SubscribeHubWatcher{T}"/> instead: this
    /// shape knows only the hub's ADDRESS and therefore nothing of its teardown, so the watcher
    /// keeps running through the hub's whole disposal window until the ShutDown phase finally
    /// disposes it (Systemorph/MeshWeaver#3026). This address-only form remains for watchers
    /// with no owning hub.
    /// </remarks>
    public static IDisposable SubscribeWithReEstablish<T>(
        Func<IObservable<T>> source,
        Action<T> onNext,
        Address address,
        ILogger? logger,
        string faultLogContext,
        Action? onTransientFault = null,
        Func<Action, IDisposable>? scheduleReEstablish = null,
        Action<Exception>? onPoisonedContent = null)
        => SubscribeWithReEstablishCore(
            source, onNext, address, logger, faultLogContext,
            onTransientFault, Delayless(scheduleReEstablish), onPoisonedContent, hub: null, scheduler: null);

    /// <summary>
    /// The delay before re-establish number <paramref name="consecutive"/> (1-based) of a run of
    /// transient faults with no emission in between: 1 s, 2 s, 5 s, 15 s, 30 s, then 60 s. The
    /// first re-open is as quick as it always was (one hiccup costs one second); a fault that
    /// persists backs off to once a minute instead of once a second.
    /// </summary>
    /// <param name="consecutive">How many re-establishes have been attempted in a row, including this one.</param>
    internal static TimeSpan ReEstablishBackoff(int consecutive) => consecutive switch
    {
        <= 1 => TimeSpan.FromSeconds(1),
        2 => TimeSpan.FromSeconds(2),
        3 => TimeSpan.FromSeconds(5),
        4 => TimeSpan.FromSeconds(15),
        5 => TimeSpan.FromSeconds(30),
        _ => ReEstablishBackoffCap,
    };

    /// <summary>The cadence a persisting fault settles at.</summary>
    internal static readonly TimeSpan ReEstablishBackoffCap = TimeSpan.FromSeconds(60);

    /// <summary>The re-establish number at which a run of faults reaches
    /// <see cref="ReEstablishBackoffCap"/> and is reported once, at Error, as a sustained outage.</summary>
    internal const int SustainedOutageReEstablish = 6;

    /// <summary>
    /// Test seam: <see cref="SubscribeWithReEstablish{T}"/> with the production paced cadence driven
    /// by <paramref name="scheduler"/> instead of the default scheduler, so a test can step virtual
    /// time through a run of faults.
    /// </summary>
    internal static IDisposable SubscribeWithReEstablishOn<T>(
        Func<IObservable<T>> source,
        Action<T> onNext,
        Address address,
        ILogger? logger,
        string faultLogContext,
        System.Reactive.Concurrency.IScheduler scheduler)
        => SubscribeWithReEstablishCore(
            source, onNext, address, logger, faultLogContext,
            onTransientFault: null, schedule: null, onPoisonedContent: null, hub: null, scheduler);

    private static Func<TimeSpan, Action, IDisposable>? Delayless(Func<Action, IDisposable>? scheduleReEstablish) =>
        scheduleReEstablish is null ? null : (_, reEstablish) => scheduleReEstablish(reEstablish);

    /// <summary>
    /// <see cref="SubscribeWithReEstablish{T}"/> for a watcher OWNED BY <paramref name="hub"/> —
    /// the shape every hub-installed watcher must use, because it ties the watcher's lifetime to
    /// the hub's TEARDOWN STATE rather than to the hub's last disposal phase
    /// (Systemorph/MeshWeaver#3026). A distinct name rather than an overload, deliberately: a
    /// <c>cref</c> to the generic method without a parameter list — which other repositories carry
    /// — would become ambiguous the moment a second overload existed, and every satellite builds
    /// with warnings as errors.
    ///
    /// <para><b>The defect this closes.</b> A watcher's <see cref="IDisposable"/> is handed to
    /// <c>hub.RegisterForDisposal</c>, which disposes it in the hub's ShutDown phase — the LAST
    /// phase, after Quiescing has waited up to its whole budget for pending callbacks and after
    /// the hosted subtree has been joined. And <see cref="IMessageHub.IsShuttingDown"/> flips even
    /// earlier than the hub's own <c>Dispose()</c>: an ANCESTOR's disposal freezes the subtree
    /// first and reaches this hub only in its DisposeHostedHubs phase. Through that whole window
    /// the watcher kept working: every emission still ran its callback, still issued cross-hub
    /// requests — which are exactly the callbacks Quiescing then waited 2 s for and errored with
    /// <c>ObjectDisposedException</c> (the 22 <c>SourceIncludeUnavailableException</c> faults per
    /// FutuRe.Test shard) — and still ran on whatever scheduler thread delivered the emission,
    /// against a hub whose lifetime scope may already be gone. One such callback escaping on a
    /// raw thread is the exit-139 host kill.</para>
    ///
    /// <para><b>What this does differently.</b> (1) It subscribes
    /// <see cref="IMessageHub.ShuttingDown"/> and tears the watcher down — live subscription AND any
    /// pending re-establish — at the FIRST instant of teardown, own or ancestral. Because that
    /// disposal propagates into the watched pipeline, an in-flight cross-hub read is unsubscribed
    /// (its pending callback is removed from the hub's response registry) rather than waited on,
    /// so Quiescing drains at once. (2) Every delivery is GATED on
    /// <see cref="IMessageHub.IsShuttingDown"/>, so an emission already dispatched when the signal
    /// fires is dropped instead of running the callback against a disposing hub. (3) Installing on
    /// a hub that is already shutting down is inert. The fault classification is unchanged.</para>
    /// </summary>
    /// <typeparam name="T">Element type produced by the observed source.</typeparam>
    /// <param name="hub">The hub that OWNS this watcher — whose teardown ends it.</param>
    /// <param name="source">Factory that (re-)creates the observable to watch.</param>
    /// <param name="onNext">Invoked for every element the source emits while the hub is live.</param>
    /// <param name="logger">Optional logger for transient-fault and terminal-stop diagnostics.</param>
    /// <param name="faultLogContext">Short human-readable name of the watcher, for fault logs.</param>
    /// <param name="onTransientFault">Optional callback run before a transient re-establish.</param>
    /// <param name="scheduleReEstablish">Test seam for how a transient re-establish is scheduled.</param>
    /// <param name="onPoisonedContent">Optional visible sink for a poisoned-own-content stop.</param>
    public static IDisposable SubscribeHubWatcher<T>(
        IMessageHub hub,
        Func<IObservable<T>> source,
        Action<T> onNext,
        ILogger? logger,
        string faultLogContext,
        Action? onTransientFault = null,
        Func<Action, IDisposable>? scheduleReEstablish = null,
        Action<Exception>? onPoisonedContent = null)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return SubscribeWithReEstablishCore(
            source, onNext, hub.Address, logger, faultLogContext,
            onTransientFault, Delayless(scheduleReEstablish), onPoisonedContent, hub, scheduler: null);
    }

    /// <summary>
    /// <paramref name="source"/> as a stream that outlives its faults: <see cref="SubscribeHubWatcher{T}"/>
    /// for a pipeline that keeps STATE behind the source. A fault re-opens only the source, on the same
    /// cadence and with the same terminal cases; the operators behind it never see the fault. So a
    /// <c>Take(1)</c> stays spent, a <c>DistinctUntilChanged</c> still knows the state a re-open replays,
    /// and a pending sample window or retry survives (MeshWeaver#10146). After a terminal case it stays silent.
    /// </summary>
    /// <typeparam name="T">Element type produced by the source.</typeparam>
    /// <param name="hub">The hub that owns the subscription.</param>
    /// <param name="source">Factory that (re-)opens the source.</param>
    /// <param name="logger">Optional logger for the fault lines.</param>
    /// <param name="faultLogContext">Short human-readable name of the subscriber, for fault logs.</param>
    /// <param name="throughShutdown">True keeps delivering while the hub shuts down, until the subscription
    /// is disposed. For a subscriber that must see the writes a quiescing hub still accepts.</param>
    internal static IObservable<T> ReopenAfterFault<T>(
        IMessageHub hub, Func<IObservable<T>> source, ILogger? logger, string faultLogContext,
        bool throughShutdown = false)
        => System.Reactive.Linq.Observable.Create<T>(observer => SubscribeWithReEstablishCore(
            source, observer.OnNext, hub.Address, logger, faultLogContext,
            onTransientFault: null, schedule: null, onPoisonedContent: null, hub, scheduler: null, throughShutdown));

    private static IDisposable SubscribeWithReEstablishCore<T>(
        Func<IObservable<T>> source,
        Action<T> onNext,
        Address address,
        ILogger? logger,
        string faultLogContext,
        Action? onTransientFault,
        Func<TimeSpan, Action, IDisposable>? schedule,
        Action<Exception>? onPoisonedContent,
        IMessageHub? hub,
        System.Reactive.Concurrency.IScheduler? scheduler,
        bool throughShutdown = false)
    {
        // The re-open stands behind the log line that reports the fault.
        logger = logger.NeverThrowing();
        var serial = new System.Reactive.Disposables.SerialDisposable();
        // 🚨 #991 — the PENDING re-establish must be cancellable, and cancelled by teardown.
        // `Observable.Timer` parks its entry on the process-wide `TimerQueue`, which is a
        // strong GC root: for as long as the timer is pending it holds the tick closure →
        // the `Establish` delegate → THIS method's closure → `source` → whatever the caller's
        // factory captured (in prod the per-NodeType hub, via NodeTypeCompilationHelpers).
        // The old code DISCARDED the timer's IDisposable, so disposing the watcher only set
        // `disposed` and killed `serial` — a hub whose stream faulted within the last second
        // of its life stayed rooted past Mesh.Dispose() (the ClrMD chain on #991:
        // TimerQueue → …ObservableImpl.Timer+Single+_ → Action<Int64> → DisplayClass2_1 →
        // Action → DisplayClass2_0 → Func<IObservable<MeshNode>> → MessageHub[AccessAssignment]).
        // Teardown at mesh disposal is exactly when that fault happens, which is why the leak
        // sampled as an intermittent MeshHubDisposalLeakTest failure. Holding the schedule in a
        // SerialDisposable also makes the dispose race safe: a schedule handed over after
        // disposal is disposed on assignment.
        var pendingReEstablish = new System.Reactive.Disposables.SerialDisposable();
        var disposed = false;
        // 🚨 A RE-establish re-opens the source under the identity the watcher was INSTALLED with,
        // never under the flow of whatever thread delivered the fault — and its timer is created
        // flow-free, so it carries nothing of that thread either. The watcher lives as long as its
        // hub (Doc/Architecture/AccessContextPropagation → "A long-lived timer inherits nothing").
        var access = hub?.ServiceProvider.GetService<AccessService>();
        // The installer as a reader would resolve it (request identity, else a person's circuit).
        var installedAs = access?.Context ?? AccessService.ReaderOf(access?.CircuitContext);
        var timerScheduler = scheduler ?? FlowFree.Default;
        var scheduleAfter = schedule
            ?? ((delay, reEstablish) => Observable.Timer(delay, timerScheduler).Subscribe(_ => reEstablish()));
        // 🚨 The PACING state of the re-establish loop. `consecutive` counts re-establishes since the
        // last emission; an emission resets it (the source is reading again), so one hiccup costs one
        // second and a persisting fault settles at once a minute. `escalated` makes the sustained-
        // outage ERROR fire once per outage, not once per re-open: the old shape logged EVERY re-open
        // at Error and re-opened every second forever — during a real outage that flooded the Error
        // channel (which the incident bot files issues from) and hammered the failing dependency.
        // Only the subscription's own callbacks touch these, and Rx serialises those per opening.
        var consecutive = 0;
        var escalated = false;

        // 🚨 #3026 — the callback is GATED on the hub's teardown state. `Stop()` below disposes the
        // subscription at the first instant of teardown, but an emission that was already
        // dispatched on another thread can still arrive; a hub that is shutting down must not run
        // watcher work (a cross-hub read, an own-node write) for it. Dropping it is correct: the
        // fresh activation installs a fresh watcher and observes the current state anew.
        Action<T> deliver = hub is null || throughShutdown
            ? onNext
            : x =>
            {
                if (hub.IsShuttingDown)
                {
                    logger?.LogDebug(
                        "{Context}: dropping an emission on {Address} — the hub is shutting down",
                        faultLogContext, address);
                    return;
                }
                onNext(x);
            };

        void Stop()
        {
            disposed = true;
            // Drop the pending re-establish FIRST — that is the TimerQueue entry rooting
            // this whole closure graph (#991); `serial` only holds the live subscription.
            pendingReEstablish.Dispose();
            serial.Dispose();
        }

        void Establish()
        {
            if (disposed) return;
            // 🚨 Observable.Defer, never a bare `source()`. A factory that throws SYNCHRONOUSLY —
            // `GetMeshNodeStream()` on a hub whose scope is gone, evaluated inside the factory —
            // would otherwise throw out of Establish(): on the first call that is the installer's
            // problem, but on a RE-establish the caller is the paced Observable.Timer tick, i.e. a
            // raw scheduler thread with nothing above it, and an unhandled throw there kills the
            // host (#2468's shape, #3026's crash). Defer forwards a factory throw to OnError, where
            // the classifier below owns it like any other fault.
            using var asInstalled = access?.SwitchAccessContext(installedAs);
            // 🚨 The slot is handed over BEFORE the subscribe. A source that faults inside its subscribe
            // schedules the re-open from there, and the re-open can run before that Subscribe returns
            // (a thread held up for longer than the delay). Assigned afterwards, the finished opening
            // replaced the live one and disposed it: the watcher was gone with nothing logged.
            var opening = new System.Reactive.Disposables.SingleAssignmentDisposable();
            serial.Disposable = opening;
            opening.Disposable = Observable.Defer(source).Subscribe(
                x =>
                {
                    if (consecutive > 0)
                    {
                        if (escalated)
                            logger?.LogInformation(
                                "{Context} on {Address} recovered after {Count} re-establishes",
                                faultLogContext, address, consecutive);
                        consecutive = 0;
                        escalated = false;
                    }
                    deliver(x);
                },
                ex =>
                {
                    if (IsOwnHubDisposing(ex, address))
                    {
                        // Terminal, and NOT an error: our own hub is tearing down. From the first
                        // instant of Dispose the hub refuses hosted-hub creation, so the own
                        // MeshNode stream cannot build its `sync/` sub-hub and every subscribe
                        // throws HubDisposingException for THIS address. The watcher exists to
                        // observe that hub; when the hub goes, so does the watcher (the next
                        // activation installs a fresh one). Re-establishing was doubly wrong: it
                        // reported routine teardown as a prod ERROR (the memex-cloud drip: three
                        // `… faulted on <path> — re-establishing` lines per per-NodeType hub
                        // teardown, plus one per short-lived schema-probe hub), and it armed a
                        // 1 s TimerQueue entry holding `Establish` → `source` → the hub that is
                        // being collected — the #991 root shape.
                        logger?.LogDebug(ex,
                            "{Context}: own hub {Address} is disposing — the watcher stops with the hub "
                            + "(a fresh activation installs a new one), no re-establish",
                            faultLogContext, address);
                        return;
                    }
                    if (IsPoisonedContent(ex))
                    {
                        // Terminal: the watched node's own content cannot be deserialized, and
                        // the stream replays it — a re-establish is a 1 Hz poison loop, not a
                        // recovery. Stop, scream, and surface through the visible sink; the
                        // cure is repairing the content (then recycling the hub re-activates
                        // fresh watchers).
                        logger?.LogCritical(ex,
                            "{Context} on {Address} STOPPED: own-node content cannot be deserialized — " +
                            "re-establishing would replay the same poisoned emission. The watcher stays " +
                            "down until the content is repaired and the hub re-activates (#891).",
                            faultLogContext, address);
                        onPoisonedContent?.Invoke(ex);
                        return;
                    }
                    if (IsOwnNodeGone(ex))
                    {
                        // Terminal: the node this watcher observes is gone/unroutable.
                        // Stopping (not re-establishing) is what prevents the storm.
                        logger?.LogWarning(ex,
                            "{Context}: own node {Address} is gone (NotFound) — watch stops, no re-establish",
                            faultLogContext, address);
                        return;
                    }
                    if (IsOwnHubFailed(ex, hub))
                    {
                        // Terminal: our own hub's data context failed to initialize and stays FAILED
                        // for this activation (Doc/Architecture/HubInitializationFailure). Its streams
                        // replay that failure to every new subscriber, so a re-open can only meet it
                        // again. The hub has reported the failure at Error, with its cause.
                        logger?.LogWarning(
                            "{Context}: own hub {Address} FAILED to initialize — the watch stops with it, no "
                            + "re-establish. The next activation installs a fresh watcher; recycle the node "
                            + "once the cause the hub reported is fixed.",
                            faultLogContext, address);
                        return;
                    }
                    consecutive++;
                    var delay = ReEstablishBackoff(consecutive);
                    if (consecutive >= SustainedOutageReEstablish && !escalated)
                    {
                        escalated = true;
                        logger?.LogError(ex,
                            "{Context} on {Address} has faulted {Count} times in a row with no emission — "
                            + "a sustained outage of its source. Re-establishing every {Delay}; this is "
                            + "reported once per outage, each further re-open at Warning.",
                            faultLogContext, address, consecutive, delay);
                    }
                    else
                    {
                        logger?.LogWarning(ex,
                            "{Context} faulted on {Address} — re-establish {Count} in {Delay}",
                            faultLogContext, address, consecutive, delay);
                    }
                    onTransientFault?.Invoke();
                    if (!disposed)
                    {
                        // Handed over first for the same reason: the tick can run, fault and schedule
                        // the next re-open before this call returns, and must not lose it.
                        var pending = new System.Reactive.Disposables.SingleAssignmentDisposable();
                        pendingReEstablish.Disposable = pending;
                        pending.Disposable = scheduleAfter(delay, Establish);
                    }
                });
        }

        // 🚨 #3026 — the watcher's lifetime is the hub's TEARDOWN STATE, not its ShutDown phase.
        // ShuttingDown replays, so a hub that is already shutting down stops the watcher right
        // here, before Establish() ever subscribes: installing on a disposing hub is inert.
        var teardown = hub is null || throughShutdown
            ? System.Reactive.Disposables.Disposable.Empty
            : hub.ShuttingDown.Take(1).Subscribe(
                _ =>
                {
                    if (disposed) return;
                    logger?.LogDebug(
                        "{Context}: hub {Address} is shutting down — the watcher stops with it "
                        + "(a fresh activation installs a new one)",
                        faultLogContext, address);
                    Stop();
                },
                ex => logger?.LogDebug(ex,
                    "{Context}: the ShuttingDown signal of {Address} faulted", faultLogContext, address));

        Establish();
        return System.Reactive.Disposables.Disposable.Create(() =>
        {
            teardown.Dispose();
            Stop();
        });
    }

    /// <summary>
    /// True when <paramref name="ex"/> (or an inner exception, at any depth) is a
    /// <see cref="HubDisposingException"/> raised for <paramref name="address"/> itself —
    /// i.e. the watcher's OWN hub has begun disposing.
    ///
    /// <para>A <see cref="HubDisposingException"/> is transient for a consumer watching
    /// SOMEONE ELSE's hub (that address may reactivate, so retrying is the honest answer —
    /// see the type's own remarks). For a watcher observing its own hub it is TERMINAL: the
    /// hub is gone, its watchers are registered for its disposal, and the fresh activation
    /// installs new ones. That asymmetry is why this predicate is address-scoped rather than
    /// a bare <see cref="HubDisposingException.IsHubDisposal"/> — a source node owned by
    /// another hub going down must still re-establish.</para>
    ///
    /// <para>Matching is on <see cref="Address.Path"/>: a hosted address renders with its hosting
    /// chain (<c>host~path</c>), and "the hub at this node path is disposing" is the
    /// question being asked — the hosting chain does not change the answer.</para>
    /// </summary>
    /// <param name="ex">The fault to classify.</param>
    /// <param name="address">The watcher's own hub/node address.</param>
    public static bool IsOwnHubDisposing(Exception? ex, Address address) =>
        FaultClassifier.IsHubDisposalOf(ex, address);

    /// <summary>
    /// True when <paramref name="ex"/> IS (or wraps) the failure <paramref name="hub"/>'s own data
    /// context recorded when its initialization failed (<c>DataContext.InitializationError</c>).
    ///
    /// <para>By INSTANCE, never by type or text: a failed hub hands that one exception to every stream
    /// it holds, so any other fault, including another hub's initialization failure, is some other
    /// source's and may recover. A hub that retires instead of latching (a transient fault, a timed-out
    /// start of an on-demand hub) records nothing and is recognised by its disposal.</para>
    /// </summary>
    /// <param name="ex">The fault to classify.</param>
    /// <param name="hub">The hub that owns the watcher, or null for a watcher without one.</param>
    internal static bool IsOwnHubFailed(Exception ex, IMessageHub? hub)
        => hub?.ServiceProvider.GetService<IWorkspace>()?.DataContext.InitializationError is { } failure
           && ExceptionChain.Contains(ex, e => ReferenceEquals(e, failure));

    /// <summary>
    /// True when <paramref name="ex"/> (or an inner exception) is a
    /// <see cref="MeshNodeStreamException"/> with
    /// <see cref="MeshNodeErrorCode.Deserialization"/> — the per-emission typing fault
    /// <c>MeshNodeStreamHandle</c>'s content-typing boundary raises when a node's persisted
    /// content cannot be materialized. Re-subscribing replays the same emission, so for a
    /// watcher this is terminal-with-visibility, never re-establish.
    /// </summary>
    internal static bool IsPoisonedContent(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is MeshNodeStreamException { Error.Code: MeshNodeErrorCode.Deserialization })
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="ex"/> (or an inner exception) is a routing
    /// <see cref="ErrorType.NotFound"/> — the node a watcher subscribes to does not
    /// resolve. On a hub's OWN node this is terminal (the node is gone), so the watcher
    /// must not resubscribe. Prefers the typed <see cref="DeliveryFailure.ErrorType"/>;
    /// falls back to the canonical router message because the cross-hub failure is
    /// sometimes re-wrapped as a plain <see cref="DeliveryFailureException"/>(string)
    /// that drops the typed <see cref="DeliveryFailureException.Failure"/>.
    /// </summary>
    internal static bool IsOwnNodeGone(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is DeliveryFailureException { Failure.ErrorType: ErrorType.NotFound })
                return true;
        }
        return ex.Message.Contains("No node found", StringComparison.Ordinal);
    }
}
