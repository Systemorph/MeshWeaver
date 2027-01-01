using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Layout.Composition;

/// <summary>
/// Hosts a single layout area for a subscriber. Owns the
/// <see cref="ISynchronizationStream{EntityStore}"/> that carries the area's rendered controls and
/// data to the client, manages per-area variable state, and serialises render/data writes through
/// the stream's single-threaded action block. Created by the framework when a LayoutAreaReference
/// is subscribed; callers interact via the public Update*, RegisterForDisposal, and InvokeAsync
/// surfaces.
/// </summary>
public record LayoutAreaHost : IDisposable, IReportsRunningDisposal
{
    private readonly IUiControlService uiControlService;
    /// <summary>The layout-area reference (area name + optional id) this host renders.</summary>
    public LayoutAreaReference Reference { get; }
    /// <summary>The synchronisation stream that carries rendered controls and data to the subscriber.</summary>
    public ISynchronizationStream<EntityStore> Stream { get; }
    /// <summary>The message hub that owns this layout area.</summary>
    public IMessageHub Hub => Workspace.Hub;
    /// <summary>The workspace whose data sources back this layout area's renderers.</summary>
    public IWorkspace Workspace { get; }
    private readonly Dictionary<object, object?> variables = new();

    /// <summary>Returns the value stored under <paramref name="key"/>, or <c>default</c> if absent.</summary>
    /// <typeparam name="T">The expected type of the variable.</typeparam>
    /// <param name="key">The variable key.</param>
    public T? GetVariable<T>(object key) => variables.TryGetValue(key, out var value) ? (T?)value : default;
    /// <summary>Returns <c>true</c> if a variable with <paramref name="key"/> has been stored.</summary>
    /// <param name="key">The variable key to check.</param>
    public bool ContainsVariable(object key) => variables.ContainsKey(key);
    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/> and returns it.</summary>
    /// <param name="key">The variable key.</param>
    /// <param name="value">The value to store; may be null.</param>
    public object? SetVariable(object key, object? value) => variables[key] = value;
    /// <summary>
    /// Returns the value stored under <paramref name="key"/>, creating and storing it via
    /// <paramref name="factory"/> if not yet present.
    /// </summary>
    /// <typeparam name="T">The type of the variable.</typeparam>
    /// <param name="key">The variable key.</param>
    /// <param name="factory">Factory invoked once to produce the initial value.</param>
    public T GetOrAddVariable<T>(object key, Func<T> factory)
    {
        if (!ContainsVariable(key))
        {
            SetVariable(key, factory.Invoke());
        }

        return GetVariable<T>(key) ?? factory();
    }

    /// <summary>The layout definition that contains the renderers wired to this host.</summary>
    public LayoutDefinition LayoutDefinition { get; }
    private readonly ILogger<LayoutAreaHost> logger;

    /// <summary>
    /// The mesh's <see cref="AccessService"/>, captured while this host is being constructed — the
    /// ONE instance every localisation on this host reads the viewer's language from
    /// (<see cref="LayoutAreaLocalizationExtensions"/>).
    ///
    /// <para>🚨 Captured, never re-resolved. <c>AccessService</c> is registered on the mesh ROOT and
    /// inherited by every hosted hub, so its lifetime is the mesh's, not this hub's: the captured
    /// instance is exactly the object a late <c>Hub.ServiceProvider.GetService&lt;AccessService&gt;()</c>
    /// would return — except that the late resolve THROWS once another thread has disposed this hub's
    /// scope. The render error arm (<see cref="FailRendering(Exception, string?, bool)"/>) runs off the hub
    /// and localises its placeholder, so a resolve there raced the scope's disposal, lost, and threw
    /// out of an Rx error arm onto a pool thread: exit 134 in MeshWeaver.AI.Test (Plugins run
    /// 36267738287). The probe in front of it cannot close that window — it is a check-then-act on a
    /// scope someone else disposes. See DisposedScopeAndDyingHubs → R3.</para>
    /// </summary>
    internal AccessService? ViewerAccess { get; }

    /// <summary>
    /// The viewer this host renders for: the delivery-scoped <see cref="AccessContext"/> of the
    /// subscription that opened it, captured when the host was constructed (the same value the
    /// render initialization restores). <c>null</c> when the subscription carried none.
    ///
    /// <para>🚨 For a read a view issues LATER — in a view that renders on a live emission (a
    /// permission fold enriching, a query answering), which on a distributed mesh runs off the
    /// viewer's delivery with no ambient identity. A read that resolves its viewer from the ambient
    /// context there runs as nobody: the anonymous view, which on an instance closed to logged-out
    /// callers (<c>Access:DenyAnonymous</c>) is nothing at all, and renders as "there is none".
    /// Stamp such a read with this viewer explicitly (<c>MeshQueryRequest.ForViewer</c>).</para>
    /// </summary>
    public AccessContext? ViewerContext { get; }

    /// <summary>
    /// The area this host actually renders: <see cref="LayoutAreaReference.Area"/> when the
    /// reference names one, otherwise the DEFAULT area the ctor resolved. Kept so failure
    /// paths always report a real area name — <c>Reference.Area</c> is <c>null</c> for every
    /// default-area URL, which made render failures log "area (null)" (issue #1182).
    /// </summary>
    private readonly string resolvedArea;

    /// <summary>The first-full-frame clock of this open — one latch, three timestamps (see <see cref="FirstFrameTiming"/>).</summary>
    private readonly FirstFrameTiming firstFrame = new();

    /// <summary>Above this, the first-full-frame line is <c>Information</c>; otherwise <c>Debug</c>.</summary>
    private readonly TimeSpan slowFirstFrameThreshold;

    /// <summary>
    /// Id of the EntityStore "data"-collection item carrying the phase-aware
    /// loading progress (<c>{ message, progress }</c>). Seeded by
    /// <see cref="BuildInitialization"/> ("Building layout…"), advanced by the
    /// framework milestones and <see cref="UpdateProgress(string, double?)"/>,
    /// cleared by <see cref="PushRenderResult"/> once content lands. The Blazor
    /// client (<c>LayoutAreaView</c>) binds this item to keep the loading label
    /// phase-aware instead of a static "Subscribing…".
    /// </summary>
    public const string ProgressDataId = "progress";

    /// <summary>
    /// Initialises a new layout-area host, wires the rendering pipeline, and triggers initialization
    /// of the synchronisation stream.
    /// </summary>
    /// <param name="workspace">The workspace whose data sources back this area's renderers.</param>
    /// <param name="reference">The layout-area reference (area name + optional id) to render.</param>
    /// <param name="uiControlService">Service used to resolve and convert UI controls.</param>
    /// <param name="configuration">Optional stream-configuration transform applied before deferred initialization.</param>
    public LayoutAreaHost(IWorkspace workspace,
        LayoutAreaReference reference,
        IUiControlService uiControlService,
        Func<StreamConfiguration<EntityStore>, StreamConfiguration<EntityStore>>? configuration)
    {

        this.uiControlService = uiControlService;
        Workspace = workspace;
        LayoutDefinition = uiControlService.LayoutDefinition;

        // When Area is null/empty, resolve to the default area
        var isDefaultArea = string.IsNullOrEmpty(reference.Area);
        var resolvedArea = isDefaultArea ? ResolveDefaultArea() : reference.Area!;
        this.resolvedArea = resolvedArea;
        slowFirstFrameThreshold = FirstFrameTiming.ThresholdFrom(
            workspace.Hub.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>());
        var context = new RenderingContext(resolvedArea) { Layout = reference.Layout };

        // Capture the delivery-scoped AccessContext (AsyncLocal only) at construction time.
        // Context returns only the per-request AsyncLocal — it does NOT fall back to
        // circuitContext, which would leak one user's identity to other users when
        // the LayoutAreaHost is cached and reused across requests (e.g., in Orleans grains).
        var accessService = workspace.Hub.ServiceProvider.GetService<AccessService>();
        ViewerAccess = accessService;
        reopenOptions = workspace.Hub.ServiceProvider.GetService<AreaReadReopenOptions>()
                        ?? AreaReadReopenOptions.Default;
        // Mesh-lifetime too (registered by AddIoPools on the root) — captured here for the same reason
        // as ViewerAccess: ScheduleRenderSubscribe runs on late render paths, which must never ask a
        // scope that may already be disposed.
        renderSubscribeScheduler = workspace.Hub.ServiceProvider.GetService<IPooledSubscribeScheduler>();
        var capturedAccessContext = accessService?.Context;
        ViewerContext = capturedAccessContext;
        var ctorLogger = workspace.Hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Layout.LayoutAreaHost");
        // 🚨 TimeZoneId and Locale are logged BECAUSE they are the fields that differ between a
        // context resolved from the mesh User profile and one left as the claims SEED — ObjectId,
        // Email and IsVirtual are identical on both, so a line without them shows a healthy
        // identity while every timestamp on the page renders UTC and every string English. That is
        // exactly what made #1936 undiagnosable from logs: the capture "looked correct" for days.
        ctorLogger?.LogDebug(
            "[LayoutAreaHost.ctor] hub={Hub} area={Area} captured AccessContext: ObjectId={ObjectId} Email={Email} IsVirtual={IsVirtual} TimeZoneId={TimeZoneId} Locale={Locale} (Context={HasContext}, CircuitContext={HasCircuit})",
            workspace.Hub.Address,
            reference.Area ?? "(default)",
            capturedAccessContext?.ObjectId ?? "(null)",
            capturedAccessContext?.Email ?? "(null)",
            capturedAccessContext?.IsVirtual ?? false,
            capturedAccessContext?.TimeZoneId ?? "(null)",
            capturedAccessContext?.Locale ?? "(null)",
            accessService?.Context != null,
            accessService?.CircuitContext != null);

        configuration ??= c => c;
        // Create stream with deferred initialization to avoid circular dependency
        // where initialization lambda uses 'this' before Stream property is assigned
        Stream = new SynchronizationStream<EntityStore>(
            new(workspace.Hub.Address, reference),
            workspace.Hub,
            reference,
            workspace.ReduceManager.ReduceTo<EntityStore>(),
            c => configuration.Invoke(c.WithDeferredInitialization())
                .WithInitialization(_ => BuildInitialization(
                    context, isDefaultArea, resolvedArea, accessService, capturedAccessContext, ctorLogger))
                .WithExceptionCallback(FailRendering)
                // A layout area is rendered once per subscriber, for that subscriber. A click, a
                // blur, a dialog dismissal or an edited value on it is therefore accepted only from
                // the identity it was rendered for — the subscribe delivery's, or (a stream opened
                // without a subscribe) the viewer captured above. Anything else is refused by the
                // stream before OnClick / OnBlur / OnCloseDialog or the data update can run.
                .WithInputFromSubscriberOnly(capturedAccessContext));
        Reference = reference;

        // 🚨 THIS IS THE LINE THAT NRE'd IN PRODUCTION (Systemorph/MeshWeaver#3321) — the whole
        // reason `TryGetHub()` exists. `Stream.Hub` is declared non-nullable, so `Stream.Hub
        // .ServiceProvider…` read as safe; on the overlay self-heal recycle window it was not, and
        // the NullReferenceException escaped this constructor as a TERMINAL DeliveryFailure. A page
        // that subscribed mid-recycle was told "this failed forever" instead of "ask again".
        //
        // The stream's own constructor already refuses (HubDisposingException) when it cannot host
        // its sub-hub, so a LIVE workspace reaches the next line exactly as before — nothing here
        // changes for a healthy stream. What this closes is the window BETWEEN that refusal check
        // and these reads: the host hub can begin winding down in between, and a stream whose
        // reduce chain is already dead answers `Hub` with a corpse.
        //
        // Answering with the SAME HubDisposingException the stream constructor throws is what makes
        // the difference: it is an ObjectDisposedException, so the Blazor circuit's existing
        // catch around BindStream() keeps working, and escaping a handler it classifies as
        // ErrorType.ShuttingDown — the transient "the address may reactivate, retry" answer.
        if (Stream.TryGetHub() is not { } streamHub)
            throw new HubDisposingException(workspace.Hub.Address, reference);

        logger = streamHub.ServiceProvider.GetRequiredService<ILogger<LayoutAreaHost>>();

        // Manually trigger initialization now that Stream property is assigned
        // This resolves the circular dependency where initialization lambda uses 'this'
        streamHub.Post(new InitializeHubRequest());
        Stream.RegisterForDisposal(this);
        Stream.RegisterForDisposal(
            streamHub.Register<ClickedEvent>(
                OnClick,
                delivery => Stream.ClientId.Equals(delivery.Message.StreamId)
            )
        );
        Stream.RegisterForDisposal(
            streamHub.Register<CloseDialogEvent>(
                OnCloseDialog,
                delivery => Stream.ClientId.Equals(delivery.Message.StreamId)
            )
        );
        Stream.RegisterForDisposal(
            streamHub.Register<BlurEvent>(
                OnBlur,
                delivery => Stream.ClientId.Equals(delivery.Message.StreamId)
            )
        );
    }

    /// <summary>
    /// The observable layout-area initialization, fed to the stream's observable
    /// <c>WithInitialization</c>. It emits exactly one value — the base store (an empty
    /// Areas/Data shell plus the "Building layout…" progress marker) — which the init
    /// subscription sets as the stream's Current (a Full). That base frame establishes
    /// Current and opens the init gate; it is the ONLY init <c>SetCurrent</c>, so it can
    /// never overwrite content the renderers deliver afterwards (the old async
    /// <c>RenderAsync</c> issued a SECOND, final SetCurrent that clobbered any control a
    /// generator had already pushed during the init turn — the LinkedIn "area never
    /// renders" bug the <c>InvokeAsync</c> patch worked around).
    /// <para>
    /// On the same subscribe it wires <see cref="LayoutDefinition.Render"/> to deliver
    /// each accumulated render via <see cref="Stream"/>'s update queue (same serialized
    /// action block as <see cref="UpdateData"/> and the live-area <see cref="UpdateArea"/>
    /// path). Routing content through that single queue — rather than a synchronous
    /// SetCurrent — is what preserves <b>data-before-control</b> ordering: a generator
    /// that seeds its DataContext via <c>host.UpdateData(...)</c> (a queued update)
    /// before returning its control has that data update land first, then the control,
    /// so a client <c>UpdatePointer</c> that follows finds its data path reachable.
    /// </para>
    /// <para>The restored <see cref="AccessContext"/> is cleared on teardown.</para>
    /// </summary>
    private IObservable<EntityStore> BuildInitialization(
        RenderingContext context,
        bool isDefaultArea,
        string resolvedArea,
        AccessService? accessService,
        AccessContext? capturedAccessContext,
        ILogger? ctorLogger)
        => Observable.Create<EntityStore>(observer =>
        {
            ctorLogger?.LogDebug(
                "[LayoutAreaHost.WithInitialization] hub={Hub} area={Area} restoring AccessContext: {ObjectId} (was-captured={HadCapture})",
                Hub.Address, context.Area,
                capturedAccessContext?.ObjectId ?? "(null)",
                capturedAccessContext != null);

            // Restore captured AccessContext for the rendering scope.
            if (capturedAccessContext != null)
                accessService?.SetContext(capturedAccessContext);

            // Base store — empty Areas/Data shell plus the "Building layout…" progress
            // marker. Emitted as the single init SetCurrent (a Full) to establish
            // Current and open the gate.
            var baseStore = new EntityStore()
                .Update(LayoutAreaReference.Areas, x => x)
                .Update(LayoutAreaReference.Data, x => x)
                .Update(LayoutAreaReference.Data,
                    coll => coll.SetItem(ProgressDataId, new { message = "Building layout...", progress = 0 }));

            // When the requested area was null/empty, the default-area indirection
            // (a NamedAreaControl at "" pointing to the resolved area) is a STATIC
            // resolution known at construction — not rendered content — so put it in the
            // base frame. This means the client's very first frame already carries the
            // resolved default area (consumers that read only the first emission, e.g.
            // the Markdown "default area is content not catalog" assertion, depend on it),
            // and it is rendered before any slow area content arrives.
            if (isDefaultArea && !string.IsNullOrEmpty(resolvedArea))
                baseStore = baseStore.Update(LayoutAreaReference.Areas,
                    coll => coll.SetItem(string.Empty, new NamedAreaControl(resolvedArea)));

            observer.OnNext(baseStore);
            firstFrame.MarkBase();

            // Framework milestones — phase-aware progress written through the
            // same "data/progress" item the base frame seeded. Pure display:
            // each milestone is one queued Stream.Update on the SAME serialized
            // queue the renders use, so a render's progress-clear always lands
            // after (and therefore wins over) any milestone queued before it.
            // No watchdog, no timer, nothing resubscribes on this channel.
            var milestoneSubscription = WriteFrameworkMilestones(resolvedArea);

            // Wire the renderers to deliver content through the stream's serialized
            // update queue (Stream.Update), AFTER the base Full above. Each emission
            // merges its area content + clears progress; the queue ordering keeps any
            // generator-side UpdateData write (also a Stream.Update) ahead of its
            // control. A late/observable generator re-emitting keeps flowing through
            // the same path for the area's whole lifetime.
            // When the hub configured a RenderingGate, the pipeline is STATUS-GATED:
            // renderers (the typed-content readers) run only on a SUCCESS status;
            // error/cancelled status and missing configuration short-circuit to a
            // visible emergency frame (see BuildRenderObservable).
            //
            // 🚨 SUBSCRIBE OFF THE OWNING HUB'S ACTION BLOCK. This init pipeline runs
            // on the hub that owns this layout area's stream. For a node hosted as an
            // Orleans grain that hub IS the ROOT GRAIN HUB — its action block runs on
            // the GRAIN SCHEDULER (a single-threaded, grain-affined TaskScheduler; see
            // Doc/Architecture/OrleansTaskScheduler). Subscribing the render pipeline on
            // that thread means the view generator body — and every observable it
            // returns — is SUBSCRIBED on the grain turn. A generator that does
            // `IMeshService.Query(...)` (or any hub round-trip: `hub.Observe`,
            // `GetRemoteStream`, a workspace query) then opens that subscription while
            // the grain turn is held; the query must route through Orleans and come back
            // to THIS grain, but the turn can't advance to process the response → the hub
            // DEADLOCKS. On startup prerender many such grains block at once → thread-pool
            // starvation → the silo wedges (took down multiple production meshes; the
            // confirmed offenders — Doc/DataMesh/SocialMedia/Post List,
            // Doc/DataMesh/PythonPandasNode/PandasExplorer — all query in-render).
            //
            // ScheduleRenderSubscribe hops the SUBSCRIBE onto a thread-pool thread, so the
            // generator runs and its query subscribes OFF the grain turn, which is immediately
            // free to route + return the query. This is the SAME designated reactive move the
            // framework already makes at MeshQuery.Query and IMeshNodeStreamCache.GetQuery
            // (OrleansTaskScheduler → "SubscribeOn inside a grain-hosted service") — a pure Rx
            // scheduler hop, no async/await/Task — and, like MeshQuery, it runs that subscribe as a
            // TRACKED leaf on the mesh's DRAINABLE Layout pool so teardown can join it.
            //
            // Ordering is preserved: the render output (PushRenderResult) never touches
            // the hub directly — it calls Stream.Update, which posts an UpdateStreamRequest
            // to the hub's ACTION BLOCK (hub.Post is the actor inbox, safe from any thread
            // and re-serialised in order). So emissions arriving on a pool thread are
            // re-marshalled onto the owning hub's single-threaded turn exactly as before —
            // the offload moves only the SUBSCRIBE-time work off the grain, never the state
            // writes. This makes EVERY layout area query-in-render-safe at one seam, with
            // no change to (and no recompile of) any deployed node's source.
            // ScheduleRenderSubscribe hops the subscribe onto the mesh's DRAINABLE Layout pool (was a
            // bare .SubscribeOn(TaskPoolScheduler.Default)): teardown's DrainAll() cancel+joins this
            // synchronous render (menu renderers resolve services + touch collectible NodeType ALC
            // types) BEFORE the service scope disposes / the ALC unloads — killing the endemic
            // teardown ObjectDisposedException-then-SIGSEGV straggler. See ScheduleRenderSubscribe.
            //
            // 🚨 Observable.Defer is LOAD-BEARING: LayoutDefinition.Render is EAGER — for a single
            // applicable renderer it invokes the view generator (and thus GetService / collectible-ALC
            // type access) the moment BuildRenderObservable is *evaluated*. Without Defer that eager
            // render would run on the init-observer thread as the argument is built, OUTSIDE the pool
            // leaf — untracked, exactly the straggler. Defer moves the whole BuildRenderObservable
            // construction to SUBSCRIBE time, so it runs inside the gated, drain-joined pool leaf.
            // 🚨 DIAGNOSTIC ONLY — count the render results this area actually delivered.
            //
            // A generator that neither emits NOR faults leaves the area on the
            // "Rendering {area}... awaiting first data" placeholder that
            // WriteFrameworkMilestones just wrote, forever: nothing here is bounded (deliberately —
            // a legitimately slow area must never be cut short), FailRendering never runs (no
            // fault), and PushRenderResult never runs (no emission), so the page shows a spinner
            // and the SERVER SAYS NOTHING. That silence is what made issue #1081 undiagnosable
            // across four sessions: the client's store carried the placeholder and the menu areas
            // while `Overview` was simply absent from `areas`, and every log was mute.
            //
            // These two counters do NOT bound, cancel, retry or convert anything — the render
            // still lands whenever it lands. They only make the "delivered nothing" state
            // ATTRIBUTABLE, and they fire on real lifecycle events (terminal notification /
            // disposal), never on a timer — a watchdog here would be the forbidden band-aid.
            var rendered = 0;
            var renderSubscription = ScheduleRenderSubscribe(
                    Observable.Defer(() => BuildRenderObservable(context, baseStore)))
                .Subscribe(
                    result =>
                    {
                        Interlocked.Increment(ref rendered);
                        PushRenderResult(result);
                    },
                    FailRendering,
                    () =>
                    {
                        if (Volatile.Read(ref rendered) != 0)
                            return;
                        // The pipeline reached a TERMINAL state having produced no content and no
                        // error. Nothing further is coming on this subscription, so the area is
                        // provably stuck on its placeholder — a wedges-to-zero violation, and the
                        // one shape that is knowable without any clock.
                        logger.LogError(
                            "Layout area '{Area}' on {Hub} COMPLETED WITHOUT RENDERING: its view "
                            + "generator neither emitted a control nor faulted, so the area stays on "
                            + "its \"awaiting first data\" placeholder with nothing to time it out. "
                            + "The subscriber sees a spinner forever. Look at the renderer registered "
                            + "for this area on this hub's LayoutDefinition.",
                            context.Area, Hub.Address);
                    });

            // Tear down: dispose the render + milestone subscriptions and clear the
            // restored context so it never leaks into unrelated work on this thread.
            return System.Reactive.Disposables.Disposable.Create(() =>
            {
                // Same diagnostic at the OTHER real lifecycle event: the host went away having
                // never delivered a frame. Warning, not Error — a client that navigates away
                // before the first render is legitimate and must not page anyone — but it names
                // the area, which is exactly what the 45 s timeouts in the Orleans suite could
                // not.
                //
                // 🚨 EXCEPT when the HUB ITSELF is going down, which is not a client navigating
                // away. Then every area this host serves is torn down, and each one that had not
                // yet rendered reports here — so a single disposal emits this once PER
                // un-rendered area, at a level that ships to the log pipeline and pages.
                //
                // That is the identical argument #2679 already won for the sibling path a few
                // hundred lines below: "a hub disposal race is routine lifecycle, not a render
                // fault, so it must not land on an error dashboard (#2255)". A render that faults
                // on its own disposing host is Debug; a render that never started on that same
                // host is the same event seen a moment earlier, and was still Warning.
                if (Volatile.Read(ref rendered) == 0)
                {
                    if (Hub.IsDisposing)
                        logger.LogDebug(
                            "Layout area '{Area}' on {Hub} was torn down having never rendered "
                            + "because the hub is disposing — routine lifecycle, the address "
                            + "reactivates.",
                            context.Area, Hub.Address);
                    else
                        logger.LogWarning(
                            "Layout area '{Area}' on {Hub} was torn down having never rendered — the "
                            + "subscriber only ever saw the \"awaiting first data\" placeholder.",
                            context.Area, Hub.Address);
                }
                renderSubscription.Dispose();
                milestoneSubscription.Dispose();
                if (capturedAccessContext != null)
                    accessService?.SetContext(null);
            });
        });

    /// <summary>
    /// The top-level render pipeline for this host, STATUS-GATED when the hub configured a
    /// <see cref="Composition.RenderingGate"/> (see <see cref="LayoutDefinition.WithRenderingGate"/>):
    /// <list type="bullet">
    ///   <item>No gate → render unconditionally (<see cref="SafeRender"/>), exactly as before.</item>
    ///   <item>SUCCESS status → invoke the renderers — the ONLY branch that reads the real typed
    ///         content (<c>ContentAs&lt;T&gt;</c> / <c>Content is X</c> inside the view generators).</item>
    ///   <item>ERROR/CANCELLED status or missing configuration → EMERGENCY MODE: the requested
    ///         area renders a visible error frame (<see cref="RenderEmergency"/>) and the typed
    ///         readers are NEVER invoked. Typing a failed node's content yields null → the area
    ///         renders empty or a reactive wait times out (the "renders empty /
    ///         secretly-errors-as-timeout" wedge class this gate closes) — the error must BE the
    ///         rendered output instead.</item>
    ///   <item>Still-Running status → nothing renders yet; the progress channel stays up and the
    ///         guaranteed terminal transition re-fires the gate into one of the branches above.</item>
    /// </list>
    /// A faulted gate observable itself surfaces as a visible error frame via the trailing Catch —
    /// never a silent hang (wedges-to-zero).
    /// </summary>
    private IObservable<EntityStoreAndUpdates> BuildRenderObservable(
        RenderingContext context, EntityStore baseStore)
    {
        if (LayoutDefinition.RenderingGate is not { } gate)
            return SafeRender(context, baseStore);

        return Observable.Defer(() => gate.Invoke(this))
            .DistinctUntilChanged()
            .Select(state =>
                state.Status.IsSuccess()
                    ? SafeRender(context, baseStore)
                    : state.Status.IsError()
                        ? Observable.Return(RenderEmergency(context, baseStore, state))
                        : Observable.Empty<EntityStoreAndUpdates>())
            .Switch()
            .Catch<EntityStoreAndUpdates, Exception>(ex =>
                Observable.Return(RenderRenderingError(
                    context, new EntityStoreAndUpdates(baseStore, [], Stream.StreamId), ex)));
    }

    /// <summary>
    /// Invokes <see cref="LayoutDefinition.Render"/>, converting a SYNCHRONOUS throw from a view
    /// generator — before it returns its observable, e.g. a compiled NodeType view whose Invoke
    /// faults on a cold agent — into a visible error frame. Without this the throw would propagate
    /// out of the init subscribe, error the init observable, and FAULT the stream; after that no
    /// error frame can be pushed and the client spins on an indefinite null (the
    /// LinkedInTelemetryImport 45 s render timeout, with the real cause buried in a log line).
    /// The stream stays healthy — the base frame was already emitted — exactly as
    /// <see cref="RenderObservable"/>'s Catch does for a generator whose OBSERVABLE (rather than
    /// its function body) errors.
    /// </summary>
    private IObservable<EntityStoreAndUpdates> SafeRender(RenderingContext context, EntityStore baseStore)
    {
        try
        {
            return LayoutDefinition.Render(this, context, baseStore);
        }
        catch (Exception renderEx)
        {
            return Observable.Return(RenderRenderingError(
                context, new EntityStoreAndUpdates(baseStore, [], Stream.StreamId), renderEx));
        }
    }

    /// <summary>
    /// EMERGENCY MODE render: the terminal, VISIBLE outcome of a status gate reporting an
    /// error/cancelled status or missing configuration. Renders the error as a markdown error
    /// control into the requested area — the same shape <see cref="RenderRenderingError"/> and
    /// <see cref="LayoutDefinition"/>'s NotFound placeholder use — so the failure is the RENDERED
    /// OUTPUT: never a hang, never an empty render, and the typed-content readers are never
    /// invoked on un-typeable content. Flows through <see cref="PushRenderResult"/> like any
    /// render, which also clears the progress spinner.
    /// </summary>
    private EntityStoreAndUpdates RenderEmergency(
        RenderingContext context, EntityStore store, RenderingGateState state)
    {
        logger.LogWarning(
            "Emergency-mode render for area {Area} on {Hub}: status {Status} (configMissing={ConfigMissing}) — {Error}",
            context.Area, Hub.Address, state.Status, state.IsConfigMissing, state.ErrorMessage ?? "(no detail)");

        var headline = state.IsConfigMissing
            ? "This area cannot be rendered — no configuration is available."
            : state.Status == ActivityStatus.Cancelled
                ? "This area cannot be rendered — the operation was cancelled."
                : "This area cannot be rendered — the content is in an error state.";
        var detail = string.IsNullOrEmpty(state.ErrorMessage)
            ? string.Empty
            : $"\n\n```\n{state.ErrorMessage}\n```";
        var errorControl = new MarkdownControl($"⚠️ **{headline}**{detail}");

        // Tear down any live generator subscriptions from a previous (successful) render of this
        // area before replacing it with the emergency frame, mirroring RenderObservable's
        // DisposeExistingAreas discipline.
        var cleared = DisposeExistingAreas(store, context);
        var rendered = RenderArea(context, errorControl, cleared.Store);
        return new EntityStoreAndUpdates(
            rendered.Store, cleared.Updates.Concat(rendered.Updates), Stream.StreamId);
    }

    /// <summary>
    /// Applies one <see cref="LayoutDefinition.Render"/> emission to the stream through
    /// its serialized update queue, emitting the merged result as a <c>Full</c>.
    /// <para>
    /// Running on the stream's single action block — the SAME queue the generators' own
    /// <c>host.UpdateData(...)</c> writes and a container's nested-sub-area renders use —
    /// is what preserves <b>data-before-control</b> ordering: a write issued earlier in
    /// the generator body is queued (and therefore applied) before this render result.
    /// We MERGE onto the live store (never clobber) so those concurrent writes — the
    /// seeded DataContext and any sub-area controls a container delivered via its own
    /// subscriptions — survive. Emitting a <c>Full</c> (rather than a Patch) means the
    /// client's per-area control streams re-evaluate the complete snapshot, which is how
    /// a freshly-built container's nested sub-areas (keys containing '/') reach their
    /// streams regardless of subscription timing (see <c>LayoutExtensions.GetStream</c>).
    /// </para>
    /// </summary>
    private void PushRenderResult(EntityStoreAndUpdates result)
    {
        // Materialise once: Updates is a lazily-composed Concat chain (DisposeChildAreas
        // removals ++ render additions) and is read twice below.
        var updates = result.Updates as IReadOnlyCollection<EntityUpdate> ?? result.Updates.ToArray();
        if (CarriesRequestedArea(result.Store))
            firstFrame.MarkComposed();
        Stream.Update(current =>
        {
            var store = current ?? new EntityStore();

            // Merge the render onto the live store (union — preserves concurrent
            // UpdateData writes, the default-area NamedAreaControl seeded in the base
            // frame, and any sub-area controls delivered separately).
            var resultStore = store.Merge(result.Store);

            // 🚨 A merge is a UNION (InstanceCollection.Merge == Instances.SetItems) — it can
            // add and replace, but it can NEVER express a REMOVAL. A re-render whose child set
            // shrank or changed reports its deletions ONLY in result.Updates (Value == null,
            // produced by DisposeChildAreas → RemoveViews); dropping them left the previous
            // emission's child areas in the published store FOREVER. That is #732: replacing a
            // named child ("Prose") with a different sibling set ("Step"/"Rail"/"Stage") kept
            // "Prose" alive in /areas, so a client view still bound to it kept rendering the old
            // content while the rest of the page moved on. Apply the deletions explicitly.
            resultStore = ApplyRemovals(resultStore, updates);

            // Clear progress now content has been rendered.
            resultStore = resultStore.Update(LayoutAreaReference.Data,
                coll => coll.SetItem(ProgressDataId, new { message = "", progress = 100 }));

            // Emit as a Full: a complete snapshot the client's control streams
            // re-evaluate wholesale, delivering nested sub-areas reliably.
            // 🚨 #3321 step 3: the hub is resolved ONCE, through the PRESENCE accessor, because
            // this transform runs on the sync hub's turn — which a Dispose() on another thread can
            // overtake — and a released stream has no Version to stamp. `null` is Update's own
            // documented no-op. HubIfHeld, not TryGetHub: this mirrors the `TryGetActiveHub` guard
            // Update already applied before posting the transform, so it refuses exactly when the
            // write would be refused and never tightens a render that would still have landed.
            if (Stream.HubIfHeld() is not { } renderHub)
                return null;
            return new ChangeItem<EntityStore>(resultStore, Stream.StreamId, renderHub.Version);
            // resolvedArea, not Reference.Area — the latter is null for a default-area
            // subscription, so this line said "(null)" for exactly the renders #1182 was
            // about. The render-FAILURE paths were fixed there; these two remaining
            // diagnostics still carried the same null.
        }, ex => logger.LogWarning(ex, "Cannot apply render for {Area}", resolvedArea), ReportFirstFullFrame);
    }

    /// <summary>Whether <paramref name="store"/> holds a control for the area this host renders.</summary>
    private bool CarriesRequestedArea(EntityStore? store) =>
        store?.GetCollection(LayoutAreaReference.Areas) is { } areas
        && areas.Instances.TryGetValue(resolvedArea, out var control)
        && control is not null;

    /// <summary>
    /// Writes the first-full-frame line (<see cref="FirstFrameTiming"/>) the first time the stream's
    /// COMMITTED store carries the requested area. Passed to <c>Stream.Update</c> as its applied
    /// callback, which runs in the same turn right after <c>SetCurrent</c> compared and published the
    /// change — so the delivery mark includes publication, and an update that failed (or was refused)
    /// never consumes the latch. One latch: every later update is a single volatile read.
    /// </summary>
    private void ReportFirstFullFrame()
    {
        if (firstFrame.Reported || !CarriesRequestedArea(Stream.Current?.Value))
            return;
        firstFrame.ReportDelivered(logger, slowFirstFrameThreshold, Hub.Address, resolvedArea);
    }

    /// <summary>
    /// Applies the DELETIONS carried by a render emission's <see cref="EntityStoreAndUpdates.Updates"/>
    /// to <paramref name="store"/>. Folded per (collection, id) and keyed on the LAST update for that
    /// entity, because a re-render legitimately emits <c>remove {area}</c> immediately followed by
    /// <c>add {area}</c> for the area it re-renders (and, when several renderers compose onto the same
    /// area, one renderer's clear precedes the next renderer's write). Only an entity whose final state
    /// in the batch is <c>null</c> is removed.
    /// </summary>
    private static EntityStore ApplyRemovals(EntityStore store, IReadOnlyCollection<EntityUpdate> updates)
    {
        foreach (var entity in updates
                     .Where(u => u.Id is not null)
                     .GroupBy(u => (u.Collection, u.Id))
                     .Where(g => g.Last().Value is null))
        {
            var collection = store.GetCollection(entity.Key.Collection);
            if (collection is null)
                continue;
            store = store.WithCollection(entity.Key.Collection, collection.Remove(entity.Key.Id!));
        }

        return store;
    }




    /// <summary>
    /// Runs the clicked control's action and answers the sender's receipt when the action is DONE —
    /// which is what a framework button's pending state waits for (see
    /// <c>Doc/GUI/ButtonPendingState</c>).
    /// <para><b>"Done" is defined by the action's own completion signal</b>, normalised by
    /// <see cref="UiControl.ClickAction"/> to an observable: the observable COMPLETING answers
    /// <see cref="UserActionAccepted"/>; it ERRORING — or the action throwing synchronously — answers a
    /// <see cref="DeliveryFailure"/> carrying the error's message, which reaches the sender's
    /// <c>onRefused</c> arm so the person sees why nothing happened. A <c>Task.CompletedTask</c> action
    /// (and a synchronous <c>Action</c>) completes on this turn, so its receipt is posted here exactly as
    /// before; a reactive action's receipt is posted from its completion, with no await, no bridge and
    /// nothing parked on this turn. The receipt is a response (<c>ResponseFor</c>), so it carries the
    /// request's AccessContext whichever thread completes the action.</para>
    /// </summary>
    private IMessageDelivery OnClick(IMessageDelivery<ClickedEvent> request)
    {
        var rendered = GetControl(request.Message.Area);

        // 🚨 A click on an area this host holds NO control for is REFUSED, never accepted. It used to
        // answer UserActionAccepted, so the sender's pending state cleared as if the action had run —
        // the click dropped while reporting success. Refused, not queued: this host's stream is the
        // source the client renders FROM, so a control the client could click is in Current before the
        // client ever sees it. A missing one is therefore not "still on its way" — it was re-rendered
        // away, or never existed — and nothing would ever arrive to release a queued click.
        // See Doc/Architecture/RefusingALostUserAction → "A click on an area with no control".
        if (rendered is null)
            return RefuseClickOnMissingControl(request);

        // A control that declares no click action has nothing to run: the click is accepted as the
        // no-op it is (a container or a label that forwards every click), exactly as before.
        if (rendered is not UiControl { ClickAction: not null } control)
            return AcceptUserAction(request);

        // 🚨 IDEMPOTENT: a click on a control whose previous click is still running JOINS that run —
        // the action is never invoked twice for one (area, row, payload) while the first is in flight,
        // whatever the client's own guard did (a second tab of the circuit, a retried delivery, a
        // client without a pending state). The joined receipt gets the first click's outcome.
        var key = ClickKey(request.Message);
        if (runningClicks.TryGetValue(key, out var running))
        {
            running.Join(request);
            return request.Processed();
        }

        // A DIFFERENT click (another row known only by its value, another payload) whose state would
        // land on the same progress area as one still running is refused, not run: running it would
        // overwrite the running click's busy state and let one Cancel reach the other.
        var progressArea = ClickProgressArea(request.Message);
        if (runningClicks.Values.FirstOrDefault(s => s.ProgressArea == progressArea) is not null)
        {
            logger.LogInformation(
                "Click on {Area} of {Hub} refused: another click on the same control is still running",
                request.Message.Area, Hub.Address);
            Hub.Post(new DeliveryFailure(request, this.Localize("click.busyElsewhere")), o => o.ResponseFor(request));
            return request.Processed();
        }

        var session = new ClickSession(this, key, progressArea, ++clickSequence, logger,
            settled =>
            {
                if (runningClicks.TryGetValue(settled.Key, out var current) && ReferenceEquals(current, settled))
                    runningClicks = runningClicks.Remove(settled.Key);
                pendingClickActions.Remove(settled);
            });
        runningClicks = runningClicks.SetItem(key, session);
        // 🚨 The session is OWNED BY THIS HOST, not by the clicked area. A click's own write
        // routinely re-renders the page and clears the area that held the button (an approval
        // removes the Approve section) — possibly before the write's confirmation arrives; an
        // area-owned subscription would be disposed right there and the receipt would never be
        // sent, stranding the button in its pending state. Host-owned, it is released when the
        // stream (and with it the page) goes away, and dropped from the set as soon as it settles.
        pendingClickActions.Add(session);
        session.Start(request);

        IObservable<System.Reactive.Unit> completion;
        try
        {
            // Row: the row a row-scoped control was clicked in, AS THE CLIENT RENDERED IT — never
            // re-resolved here by index, which a list changed since the render would answer with
            // another row (Doc/GUI/DataBinding → "Row-scoped actions").
            completion = control.ClickAction.Invoke(
                new(request.Message.Area, request.Message.Payload ?? new object(), Hub, this)
                {
                    Row = request.Message.Row,
                    Session = session,
                }
            ) ?? Observable.Return(System.Reactive.Unit.Default);
        }
        catch (Exception ex)
        {
            session.FailSynchronously(ex);
            return request.Processed();
        }

        // Exactly one answer per click: onError and onCompleted are mutually exclusive, and values
        // are ignored — only the terminal signal means anything (ClickSession.RunAction).
        session.RunAction(completion);
        return request.Processed();
    }

    /// <summary>
    /// The dedupe key of a click: its area, the row it was raised in, and its payload — two pins on
    /// one map (same area, different payload) or two rows of one template (same area, different row)
    /// are different clicks; the same button pressed twice is one.
    /// </summary>
    private string ClickKey(ClickedEvent click)
    {
        var row = click.Row is null ? "" : SerializeForKey(click.Row);
        var payload = click.Payload is null ? "" : SerializeForKey(click.Payload);
        return click.Area + "\u001f" + row + "\u001f" + payload;
    }

    private string SerializeForKey(object value)
    {
        try { return JsonSerializer.Serialize(value, Hub.JsonSerializerOptions); }
        catch (NotSupportedException) { return value.GetType().FullName ?? string.Empty; }
    }

    /// <summary>
    /// The area a click's <see cref="ClickProgress"/> is written for: the clicked area, qualified by the
    /// row for a row-scoped control that knows one (<see cref="ClickProgress.RowArea"/>), so one row's busy
    /// state never disables every row of the template.
    /// </summary>
    private static string ClickProgressArea(ClickedEvent click)
        => ClickProgress.RowArea(click.Area, click.Row);

    /// <summary>The clicks still running, by <see cref="ClickKey"/>. Mutated only on the stream hub's action block.</summary>
    private ImmutableDictionary<string, ClickSession> runningClicks = ImmutableDictionary<string, ClickSession>.Empty;
    private int clickSequence;

    /// <summary>
    /// The click sessions still running (see <see cref="OnClick"/>), disposed with this host. A
    /// settled one removes itself, so the set holds only what is actually pending.
    /// </summary>
    private readonly CompositeDisposable pendingClickActions = new();

    private IMessageDelivery OnCloseDialog(IMessageDelivery<CloseDialogEvent> request)
    {
        var area = request.Message.Area;
        var closed = GetControl(area) as DialogControl;
        if (closed is { CloseAction: not null } control)
        {
            InvokeAsync(() =>
            {
                control.CloseAction.Invoke(
                    new(area, request.Message.State,
                        request.Message.Payload ?? new object(), Hub, this));
                ClearClosedDialog(area, closed);
                AcceptUserAction(request);
            }, ex => FailRequest(ex, request));
            return request.Processed();
        }

        // 🚨 A closable dialog WITHOUT a CloseAction must still leave the store: nothing else removes
        // it, so the next dialog of the same shape was Equal to the stale entry, produced no change on
        // the client and showed nothing.
        ClearClosedDialog(area, closed);
        return AcceptUserAction(request);
    }

    /// <summary>
    /// Removes the closed dialog's entry from the store — whether or not it had a CloseAction. The
    /// removal is conditional, evaluated INSIDE the serialised update: when the CloseAction (or anything
    /// else) already replaced the area with a different control — an error dialog, the next step of a
    /// wizard — that replacement is left alone.
    /// </summary>
    private void ClearClosedDialog(string area, DialogControl? closed)
    {
        if (closed is null)
            return;
        Stream.Update(store =>
        {
            var current = store?.Collections.GetValueOrDefault(LayoutAreaReference.Areas)
                ?.Instances.GetValueOrDefault(area);
            // A replacement that is value-equal to the closed dialog is indistinguishable from it
            // here: the store keeps the existing instance when an Equal control is written over it
            // (that dedupe is the very reason a stale entry mattered), so only a DIFFERENT control
            // is left alone. Nothing to clear is a no-op, not an empty change.
            if (store is null || !ReferenceEquals(current, closed) && !closed.Equals(current))
                return null;
            var context = new RenderingContext(area);
            var changes = DisposeChildAreas(store, context);
            var removed = RemoveViews(changes.Store, area);
            return Stream.ApplyChanges(
                new(removed.Store, changes.Updates.Concat(removed.Updates), Stream.StreamId));
        }, ex => logger.LogWarning(ex, "Cannot clear closed dialog {Area}", area));
    }

    private IMessageDelivery OnBlur(IMessageDelivery<BlurEvent> request)
    {
        if (GetControl(request.Message.Area) is IFormControl { OnBlur: Func<UiActionContext, Task> blurAction })
            try
            {
                blurAction.Invoke(
                    new(request.Message.Area, request.Message.Payload ?? new object(), Hub, this)
                    {
                        Row = request.Message.Row
                    }
                );
            }
            catch (Exception ex)
            {
                FailRequest(ex, request);
                return request.Processed();
            }
        return AcceptUserAction(request);
    }

    /// <summary>
    /// Completes the sender-side receipt only after this stream-scoped handler has accepted the
    /// action. <c>Observe</c> registers that receipt before posting, so an immediate circuit dispose
    /// sees the callback as pending and the existing Quiescing phase drains it before releasing the
    /// synchronization stream. This is ordering, not retry: a genuinely gone stream is still
    /// refused by <c>DataExtensions.RefuseUserAction</c>.
    /// </summary>
    private IMessageDelivery AcceptUserAction<TAction>(IMessageDelivery<TAction> request)
        where TAction : IUserAction
    {
        Hub.Post(new UserActionAccepted(), options => options.ResponseFor(request));
        return request.Processed();
    }

    /// <summary>
    /// Refuses a click whose area holds no control on this host: one Warning naming the area, the
    /// stream and the sender, and a <see cref="DeliveryFailure"/> with <see cref="ErrorType.Rejected"/>
    /// and the clicking person's localized sentence, which reaches the sender's <c>onRefused</c> arm.
    /// The action did not run; nothing is retried or queued.
    /// </summary>
    private IMessageDelivery RefuseClickOnMissingControl(IMessageDelivery<ClickedEvent> request)
    {
        logger.LogWarning(
            "REFUSING click on area {Area} of stream {StreamId} on {Hub}: no control is rendered at that "
            + "area, so there is no action to run. The click did NOT run. Sender: {Sender}",
            request.Message.Area, request.Message.StreamId, Hub.Address, request.Sender);
        Hub.Post(
            new DeliveryFailure(request)
            {
                ErrorType = ErrorType.Rejected,
                Message = LocalizationCatalog.Get(
                    "click.noControl", request.AccessContext?.Locale, request.Message.Area)
            },
            o => o.ResponseFor(request));
        return request.Processed();
    }

    private Task FailRequest(Exception? exception, IMessageDelivery request)
    {
        logger.LogWarning(exception, "Request failed");
        Hub.Post(new DeliveryFailure(request, exception?.Message), o => o.ResponseFor(request));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns the control currently rendered at <paramref name="area"/>, or <c>null</c> if none.
    /// Reads directly from the stream's current snapshot — no network round-trip.
    /// </summary>
    /// <param name="area">The area key to look up in the current EntityStore.</param>
    public object? GetControl(string area) =>
        Stream
            .Current?.Value?.Collections.GetValueOrDefault(LayoutAreaReference.Areas)
            ?.Instances.GetValueOrDefault(area);





    private UiControl? ConvertToControl(object instance)
        => uiControlService.Convert(instance);


    /// <summary>
    /// Maximum layout-area nesting depth. A control tree that references itself
    /// (a container embedding itself, or a layout area whose content embeds its
    /// own area) recurses through <see cref="RenderArea(RenderingContext, object, EntityStore)"/>
    /// → <c>Render</c> → <c>RenderArea</c> synchronously until the stack
    /// overflows — which in .NET is a fatal, UNCATCHABLE fail-fast (exit
    /// 0xC0000409) that takes down the whole server. Real layouts nest a few
    /// dozen levels at most; 100 is far above any legitimate tree and far below
    /// the stack-overflow frame count, so it converts the crash into a visible
    /// error without ever tripping on a valid layout.
    /// </summary>
    internal const int MaxRenderDepth = 100;

    internal EntityStoreAndUpdates RenderArea(RenderingContext context, object? view, EntityStore store)
    {
        if (view == null)
            return new(store, [], Stream.StreamId);

        // 🚨 Recursion guard — bail BEFORE the stack overflows. One buggy /
        // self-referential layout (e.g. a dynamic NodeType whose Overview embeds
        // itself) must NEVER crash the whole server; surface it as a visible
        // error instead. This was the rbuergi/CatBond crash: opening it recursed
        // here until the process fail-fasted (0xC0000409).
        if (context.Depth > MaxRenderDepth)
        {
            logger?.LogError(
                "[LAH-RENDER] Render depth {Depth} exceeded limit {Max} at area={Area} on hub {Hub} — " +
                "aborting to avoid a stack-overflow crash. The layout is almost certainly recursive " +
                "(a control or area that embeds its own area).",
                // A diagnostic field only — a torn-down stream has no address left to name, and
                // saying so beats printing "(null)" next to a recursion report.
                context.Depth, MaxRenderDepth, context.Area,
                (object?)Stream.TryGetHub()?.Address ?? "(stream torn down)");
            var recursionError = new MarkdownControl(
                $"**Layout recursion detected**\n\nRendering of `{context.Area}` was stopped at depth " +
                $"{context.Depth} to protect the server from a stack-overflow crash. This layout appears " +
                $"to embed itself (a control or area that references its own area). Fix the layout so it " +
                $"no longer renders itself recursively.");
            return store.UpdateControl(context.Area, recursionError);
        }

        var control = ConvertToControl(view);
        if (control == null)
            return new(store, [], Stream.StreamId);

        var dataContext = control.DataContext ?? context.DataContext;

        control = control with { DataContext = dataContext, };


        var ret = ((IUiControl)control).Render(this, context, store);
        foreach (var (a, c) in ret.Updates
                     .Where(x => x.Collection == LayoutAreaReference.Areas)
                     .Select(x => (x.Id!.ToString()!, Control: x.Value as UiControl))
                     .Where(x => x.Control != null))
            RegisterForDisposal(a, c!);

        return ret;
    }
    /// <summary>
    /// Reactive render of a top-level area whose generator is produced asynchronously
    /// (<c>Func&lt;…, Task&lt;IObservable&lt;T?&gt;&gt;&gt;</c>). The Task is bridged at the
    /// boundary via <see cref="FromViewBuilder{T}"/> — <b>never</b>
    /// <c>Observable.FromAsync</c>, which is forbidden outside <c>IoPool</c> — and the
    /// resulting view stream is rendered through <see cref="RenderObservable"/>, so every
    /// emission flows through the layout-area init subscription's <c>SetCurrent</c> rather
    /// than a dropped-during-init <c>Stream.Update</c>.
    /// </summary>
    internal IObservable<EntityStoreAndUpdates> RenderArea<T>(
        RenderingContext context,
        Func<LayoutAreaHost, RenderingContext, CancellationToken, Task<IObservable<T?>>> asyncGenerator,
        EntityStore store)
        => RenderObservable(
            context,
            FromViewBuilder(ct => asyncGenerator.Invoke(this, context, ct))
                .SelectMany(observable => observable.Select(c => (object?)c)),
            store);

    /// <summary>
    /// Core reactive render for a TOP-LEVEL area generator (used by the renderers
    /// registered via <c>WithView</c>/<c>WithRenderer</c>). On each generator emission it
    /// re-renders the control tree onto the store and emits the accumulated
    /// <see cref="EntityStoreAndUpdates"/>; the init subscription sets each as Current
    /// (a Full) — never via <c>Stream.Update</c> on the init turn, so a synchronous
    /// <c>Observable.Return(control)</c> emission is not dropped. Child-area
    /// subscriptions are disposed and re-created on each emission, mirroring
    /// <see cref="UpdateArea"/>'s <c>DisposeChildAreas</c>.
    /// </summary>
    internal IObservable<EntityStoreAndUpdates> RenderObservable(
        RenderingContext context,
        IObservable<object?> generator,
        EntityStore store,
        Func<IObservable<object?>>? reopen = null)
    {
        var cleared = DisposeExistingAreas(store, context);
        var opened = Scheduler.Default.Now;
        return generator
            .DistinctUntilChanged()
            .Scan(cleared, (acc, view) =>
            {
                // Dispose child-area subscriptions from the previous emission before
                // re-rendering (the feeding subscription itself is owned by the init
                // pipeline, not by this area key, so it is left intact).
                var disposed = DisposeChildAreas(acc.Store, context);
                var rendered = RenderArea(context, view, disposed.Store);
                return new EntityStoreAndUpdates(
                    rendered.Store,
                    disposed.Updates.Concat(rendered.Updates),
                    Stream.StreamId);
            })
            .Catch<EntityStoreAndUpdates, Exception>(ex =>
                // 🚨 Surface render failures to the GUI instead of swallowing them to a
                // log line + Empty — the latter pushed NOTHING to the stream, so the
                // client spinner spun forever (the "no error message on the GUI" gap).
                // Render a visible error control into the area's slot; the full exception
                // still logs at Error. This COMPLETES the render with a visible error —
                // it does not hide the fault.
                Observable.Return(RenderRenderingError(context, cleared, ex, reopens: IsRefusedRead(ex)))
                    // …unless a read in it GAVE UP on an unreachable owner (#10488): then the frame
                    // stands only until the area is rendered again from a fresh read.
                    .Concat(IsRefusedRead(ex)
                        ? AfterReopenInterval(opened).SelectMany(_ =>
                            RenderObservable(context, OpenAsViewer(reopen ?? (() => generator)), store, reopen))
                        : Observable.Empty<EntityStoreAndUpdates>()));
    }

    /// <summary>
    /// 🚨 <b>A read that gave up is asked again (#10488).</b> A read inside an area ends with
    /// <see cref="MeshWeaver.Data.Serialization.SyncStreamOwnerRefusedException"/> after about 8 s
    /// without a way to the node's owner. That is a temporary condition, but nothing outside this
    /// host can act on it: the viewer's own area stream is healthy and only delivers the frame this
    /// host renders. An area that ended its render there kept that frame until the page was reloaded.
    ///
    /// <para>Bounded like the viewer-side re-open (<see cref="AreaStreamReopen"/>): only this fault,
    /// and at most one open per <see cref="AreaReadReopenOptions.MinInterval"/>, measured from the
    /// previous open, plus a random part so that the areas of one outage do not all read again in the
    /// same second. It ends with the area, because it is part of the area's own subscription.</para>
    /// </summary>
    private static bool IsRefusedRead(Exception ex)
        => ExceptionChain.Contains<MeshWeaver.Data.Serialization.SyncStreamOwnerRefusedException>(ex);

    // Read while the host is built: the fault path can run on a scope that is already disposed.
    private readonly AreaReadReopenOptions reopenOptions;

    private IObservable<long> AfterReopenInterval(DateTimeOffset opened)
    {
        var wait = opened + reopenOptions.NextInterval() - Scheduler.Default.Now;
        return Observable.Timer(wait < TimeSpan.Zero ? TimeSpan.Zero : wait);
    }

    /// <summary>
    /// Opens a read again as the VIEWER this host renders for. A re-open runs on a timer thread, whose
    /// ambient identity is that of whoever delivered the fault — possibly the system's.
    /// </summary>
    private IObservable<T> OpenAsViewer<T>(Func<IObservable<T>> open)
        => Observable.Create<T>(observer =>
        {
            using (ViewerAccess?.SwitchAccessContext(ViewerContext))
                return open().Subscribe(observer);
        });

    /// <summary>
    /// The NESTED-area half of <see cref="IsRefusedRead"/>: shows the reconnecting frame in
    /// <paramref name="area"/> and opens the read again. Every other fault passes through.
    /// </summary>
    /// <param name="first">The read as this render opened it.</param>
    /// <param name="reopen">Opens a new one; <c>null</c> subscribes <paramref name="first"/> again.</param>
    /// <param name="area">The area that shows the frame meanwhile.</param>
    private IObservable<T> ReopenRefusedReads<T>(IObservable<T> first, Func<IObservable<T>>? reopen, string area)
        => Observable.Defer(() =>
        {
            var opens = 0;
            return AreaStreamReopen.ReopenOnDeadlineMiss(
                () => opens++ == 0 ? first : OpenAsViewer(reopen ?? (() => first)),
                isDeadlineMiss: IsRefusedRead,
                minInterval: reopenOptions.NextInterval(),
                onReopen: (ex, _) => FailRendering(ex, area, reopens: true));
        });

    /// <summary>
    /// Terminal, VISIBLE outcome of a top-level area render that threw: renders an error
    /// placeholder (the exception message) into the failed area's slot so the user sees
    /// what went wrong instead of an indefinite spinner. The full exception is logged at
    /// Error. Never swallows — this is what the GUI shows when a view/cell faults.
    /// </summary>
    private EntityStoreAndUpdates RenderRenderingError(
        RenderingContext context, EntityStoreAndUpdates cleared, Exception ex, bool reopens = false)
    {
        // context.Area is ALWAYS the resolved area name — the ctor resolves a null/empty
        // Reference.Area (a default-area URL) to the default area before building the
        // RenderingContext. Logging Reference.Area here printed "Rendering failed for
        // area (null)" for exactly those renders, hiding WHICH area failed (issue #1182).
        var area = context.Area;
        // Probed ONCE per failure: is this host's own DI scope already gone? It gates two things —
        // the classification of a bare ObjectDisposedException below, and whether a placeholder can
        // be rendered at all (#2679). On a live scope it is one lookup of an already-materialised
        // singleton; render failures are rare, so the cost is nil.
        var ownScopeDisposed = Hub.IsServiceScopeDisposed();
        // 🚨 FIRST — a teardown race is not a render failure, and this is the only arm whose fault
        // arrives WRAPPED past every text-matching predicate below (the reflective
        // SynchronizationStream.Reduce hop mints a TargetInvocationException whose own message is
        // "Exception has been thrown by the target of an invocation"). See the Debug level below.
        // The probe-gated overload also recognises the DI-scope shape of the same race: the container's
        // own ObjectDisposedException from a service resolved on this host's disposed scope (the
        // permission fold's next emission, #2679) — the type-only test looked straight past it and
        // filed an incident for a routine teardown.
        if (AreaErrorClassifier.IsHubDisposalRace(ex, () => ownScopeDisposed))
            // A hub deactivating is normal grain lifecycle, and its own exception says the address
            // may reactivate. DEBUG, matching SynchronizationStream.OnError's classification of the
            // same exception as benign teardown: at Error this filed an incident for a routine
            // background event (#2255), and Warning would still page an error dashboard.
            logger.LogDebug(ex,
                "Area {Area} render raced a hub disposal — transient, the address reactivates and "
                + "the client's resubscribe renders the real content", area);
        else if (AreaErrorClassifier.IsAccessDenied(ex))
            // A denial is a user-action outcome (the viewer lacks the right on the node
            // being rendered), not an engineering fault — Warning, so error dashboards
            // don't page / auto-file an incident for "user opened a node they cannot read".
            logger.LogWarning(ex, "Rendering denied for area {Area}: {Message}", area, ex.Message);
        else if (AreaErrorClassifier.IsNodeGoneNotFound(ex))
            // The area rendered fine; the DATA it points at is absent — a deck manifest naming a
            // slide nobody created, an embed left behind by a delete, a copied page whose relative
            // reference does not resolve where it now lives (#1456). That is an authoring fault to
            // be fixed in content, not an engineering fault, so it logs at Warning for the same
            // reason a denial does: it must not page or auto-file an incident. It stays LOGGED —
            // the reference really is broken and somebody should fix it.
            logger.LogWarning(ex, "Area {Area} references a node that does not exist: {MissingPath}",
                area, AreaErrorClassifier.TryGetMissingNodePath(ex) ?? "(path not recoverable)");
        else if (AreaErrorClassifier.IsStorageUnavailable(ex))
            // The DATA STORE could not be reached (#2876) — not a fault in this area. Still ERROR,
            // deliberately: an availability failure is exactly what an operator must see (the same
            // argument #974 makes for IsAvailabilityFailure), and the query fan-in has ALREADY spent
            // its bounded transient-connect retry before the fault got here (TransientStorageFaults,
            // #2521), so this line means the database stayed unreachable across it. What changes is
            // the WORDING - "Rendering failed for area Catalog" sent every reader hunting for a bug
            // in the Catalog view - and, below, what the viewer is shown.
            logger.LogError(ex,
                "Area {Area} on {Hub} could not render: the data store was unreachable and the query "
                + "fan-in's bounded transient-connect retry did not recover it", area, Hub.Address);
        else if (AreaErrorClassifier.IsHubShutdownLifecycle(ex))
            // A host (or the route to the owner of a stream this area reads) SHUTTING DOWN is pod
            // lifecycle, not a render fault (#9276): measured on 2026-12-15..17, every
            // SyncStreamOwnerRefusedException "the ROUTE to it refused N re-subscribes as
            // ShuttingDown … Host is shutting down" reached this arm during a pod shutdown and was
            // logged at Error, i.e. filed as an incident for a routine roll. Warning keeps it visible
            // (a shutdown that never ends would still show) without paging an error dashboard.
            logger.LogWarning(ex,
                "Area {Area} on {Hub} could not render: a hub it reads from is shutting down "
                + "(pod lifecycle, not a render fault)",
                area, Hub.Address);
        else
            logger.LogError(ex, "Rendering failed for area {Area} on {Hub}", area, Hub.Address);

        // 🚨 No placeholder on a dead scope (#2679). CreateRenderErrorControl localises its copy
        // through this host's scope (LayoutAreaLocalizationExtensions.Localize → AccessService), so
        // on a disposed scope the placeholder itself faulted with a SECOND ObjectDisposedException
        // — one disposal produced two fail lines and the user got neither the area nor a message.
        // There is also nobody to render FOR: this host's hub is a tracked component of the very
        // scope that is gone, so its stream is being torn down with it, and what recovers the area
        // is the client's own subscription re-attaching to the fresh activation (NamedAreaView +
        // AreaStreamRetry) — never a frame pushed from a host that cannot outlive the condition it
        // is reporting. The fault above is already logged at its own level; emit the cleared store.
        if (ownScopeDisposed)
            return cleared;

        try
        {
            var rendered = RenderArea(context, CreateRenderErrorControl(ex, reopens), cleared.Store);
            return new EntityStoreAndUpdates(
                rendered.Store, cleared.Updates.Concat(rendered.Updates), Stream.StreamId);
        }
        catch (Exception renderEx)
        {
            // The error placeholder itself failed to render (extremely unlikely for a
            // Markdown control) — log and emit the cleared store rather than recursing
            // back into the Catch above.
            logger.LogError(renderEx, "Failed to render the error placeholder for area {Area}", area);
            return cleared;
        }
    }

    /// <summary>
    /// The visible control a faulted render surfaces (both the top-level Catch and the
    /// nested-area <see cref="FailRendering(Exception, string?, bool)"/> path). An access DENIAL
    /// renders the standard localized access-denied presentation — the same
    /// <c>error.accessDenied</c> copy the pages and layout areas use — instead of leaking
    /// the internal permission banner (issue #1182); every other fault keeps the generic
    /// error panel carrying the exception message so the cause stays visible.
    /// </summary>
    private UiControl CreateRenderErrorControl(Exception ex, bool reopens = false)
    {
        // 🚨 A hub that is DEACTIVATING is a transient, self-declared-recoverable condition — the
        // exception's own message is "The address may reactivate (recycle / restart); retry to get
        // the authoritative answer". Rendering the generic ⚠ error panel here presented a temporary
        // condition as a permanent one, and leaked the framework diagnostic (including its
        // double-quoted reference) to the end user (#2255).
        //
        // The frame is NAMED — AreaFrameClassifier.HubRecyclingId, part of IsTransientFrame — so a
        // consumer can tell "wait, this comes back" from the three states it already distinguishes.
        // 🚨 There is deliberately NO retry and NO wait HERE: the render is happening ON the hub
        // that is going away, so this host cannot outlive the condition it is reporting. What
        // recovers the area is the CLIENT's own subscription terminating and re-subscribing against
        // the fresh activation (NamedAreaView + AreaStreamRetry, whose recycle policy already keeps
        // probing until the hub answers) — an event, not a poll, and not a resubscribe storm.
        //
        // The same frame where the caller opens the read again (#10488, see IsRefusedRead): there this
        // host DOES bring the content back itself. Never without that: it would promise what nobody does.
        if (AreaErrorClassifier.IsHubDisposalRace(ex) || reopens)
            return new MarkdownControl(ReconnectingMarkdown())
            {
                Id = AreaFrameClassifier.HubRecyclingId
            };

        // NO VERDICT (#974, #7825): a permission check or read that did not answer says nothing
        // about this viewer's rights. Same localized copy NamedAreaView shows for it — never the
        // English diagnostic, never "Access denied". The cause stays in the render-failure log.
        if (AreaErrorClassifier.IsAvailabilityFailure(ex))
            return Controls.Markdown(
                $"**{this.Localize("error.checkUnavailable")}**\n\n{this.Localize("error.checkUnavailableHint")}");

        if (AreaErrorClassifier.IsAccessDenied(ex))
            return Controls.Markdown(
                $"**{this.Localize("error.accessDenied")}**\n\n{this.Localize("error.accessDeniedHint")}");

        // A reference to a node that does not exist is DATA, not a programming error. Render a
        // localized frame that names the broken path — never the routing diagnostic wrapped around
        // it ("Closest ancestor is … remainder=…"), which is framework-internal and must not reach
        // an end user. Stamped with the well-known id so a consumer can tell this THIRD state from
        // "the area does not exist" (area-not-found) and "the area is still compiling"
        // (compile-progress) — see AreaFrameClassifier (#1456, following #1420).
        if (AreaErrorClassifier.IsNodeGoneNotFound(ex))
        {
            var missing = AreaErrorClassifier.TryGetMissingNodePath(ex);
            var body = this.Localize("error.missingReferenceHint");
            if (!string.IsNullOrEmpty(missing))
                body = $"{body}\n\n`{missing}`";
            return new MarkdownControl($"**{this.Localize("error.missingReference")}**\n\n{body}")
            {
                Id = AreaFrameClassifier.MissingReferenceId
            };
        }

        // The store could not be reached (#2876). The generic panel below would carry the driver's
        // own text - "Npgsql.NpgsqlException (0x80004005): The operation has timed out" - to an end
        // user, and read as a defect in this view. It is neither: the area and its content are fine,
        // the database was not answering. Degrade HONESTLY instead: say what happened, say it is
        // temporary, and stamp the well-known frame id so a consumer can tell this FIFTH state from
        // the four AreaFrameClassifier already distinguishes.
        //
        // There is deliberately NO retry here. The query fan-in already ran a bounded one
        // (TransientStorageFaults, #2521) and it was spent before this render failed; composing a
        // second one on the render path would be an unbounded resubscribe against a database that is
        // down - the storm shape, aimed at the resource that is already the bottleneck.
        if (AreaErrorClassifier.IsStorageUnavailable(ex))
            return new MarkdownControl(
                $"**{this.Localize("error.storageUnavailable")}**\n\n{this.Localize("error.storageUnavailableHint")}")
            {
                Id = AreaFrameClassifier.StorageUnavailableId
            };

        // `error.areaFailed` already existed in both catalogs; this banner was hard-coded English.
        return Controls.Markdown(
            $"⚠️ **{this.Localize("error.areaFailed")}**\n\n```\n{ex.Message}\n```");
    }

    /// <summary>
    /// Reactive render of a top-level area whose generator is an observable of
    /// controls. Used by the layout renderers registered via <c>WithView</c>, so the
    /// synchronous first emission (the <c>Observable.Return(control)</c> common case)
    /// flows through the init subscription's <c>SetCurrent</c> instead of being dropped
    /// by the init window.
    /// </summary>
    internal IObservable<EntityStoreAndUpdates> RenderAreaObservable(
        RenderingContext context, IObservable<object?> generator, EntityStore store)
        => RenderObservable(context, generator, store);

    /// <summary>
    /// The same for a generator that can be OPENED AGAIN: after a read in it gave up, the area is
    /// rendered from a new call of <paramref name="open"/> (#10488). The first call is made here, so a
    /// generator that throws still throws to the caller.
    /// </summary>
    internal IObservable<EntityStoreAndUpdates> RenderReopenableArea(
        RenderingContext context, Func<IObservable<object?>> open, EntityStore store)
        => RenderObservable(context, open(), store, open);

    /// <summary>
    /// Reactive render of a top-level area whose generator is an observable of
    /// <see cref="ViewDefinition"/>s. Each ViewDefinition is invoked (bridged via
    /// <see cref="FromViewBuilder{T}"/>, never <c>Observable.FromAsync</c>) and the
    /// resulting control rendered through <see cref="RenderObservable"/>.
    /// </summary>
    internal IObservable<EntityStoreAndUpdates> RenderAreaObservable(
        RenderingContext context, IObservable<ViewDefinition> generator, EntityStore store)
        => RenderObservable(
            context,
            generator.Select(vd => FromViewBuilder(ct => vd.Invoke(this, context, ct)))
                .Switch()
                .Select(c => (object?)c),
            store);

    /// <summary>
    /// Reactive render of a top-level area that is a single <see cref="ViewDefinition"/>
    /// (a <c>Func&lt;…, Task&lt;UiControl?&gt;&gt;</c>).
    /// </summary>
    internal IObservable<EntityStoreAndUpdates> RenderAreaObservable(
        RenderingContext context, ViewDefinition generator, EntityStore store)
        => RenderObservable(
            context,
            FromViewBuilder(ct => generator.Invoke(this, context, ct)).Select(c => (object?)c),
            store);

    /// <summary>
    /// Reactive render of a top-level area that is a plain control (already known
    /// synchronously). Emits once.
    /// </summary>
    internal IObservable<EntityStoreAndUpdates> RenderAreaObservable(
        RenderingContext context, object? view, EntityStore store)
        => Observable.Return(RenderArea(context, view, store));


    /// <summary>
    /// Re-renders <paramref name="view"/> into the area identified by <paramref name="context"/>,
    /// disposing child-area subscriptions first and then pushing the updated store through the
    /// stream's serialised action block.
    /// </summary>
    /// <param name="context">The rendering context identifying the target area.</param>
    /// <param name="view">The view object to render; <c>null</c> clears the area.</param>
    public void UpdateArea(RenderingContext context, object? view)
    {
        var area = context.Area;
        // Allocated at POST time: the newest write for this area holds the highest generation. It
        // supersedes older writes only once the stream has ADMITTED it (see below).
        // The ticket of THIS write, registered BEFORE it is posted, together with the write registered just before
        // it (its predecessor). The ticket carries the number of caller reads whose post had COMPLETED by now: a read
        // queued behind this write cannot be among them (#9501, see AreaRenderTicket).
        AreaRenderTicket? predecessor = null;
        var ticket = lastPostedRenders.AddOrUpdate(area,
            _ =>
            {
                predecessor = null;
                return new AreaRenderTicket(1L, Interlocked.Read(ref readsPostCompleted));
            },
            (_, held) =>
            {
                predecessor = held;
                return new AreaRenderTicket(held.Generation + 1, Interlocked.Read(ref readsPostCompleted));
            });
        var generation = ticket.Generation;
        var admitted = Stream.TryUpdate(store =>
        {
            // 🚨 LATEST VIEW WINS (MeshWeaver#5532). A newer UpdateArea for this SAME area is already
            // queued behind this one, and it replaces everything this write would produce — it
            // removes the area and its descendants and renders its own view. Rendering this one
            // anyway costs a full render on the stream's single turn (and subscribes nested
            // generators the newer write disposes again), so an area that emits faster than its
            // stream applies renders queued without bound: 112,392 and 277,474 writes on one
            // `sync/` hub on memex-cloud (2026-12-04/05), tripping the action-block breaker. The
            // skipped write is a no-op (`null`), so ordering is untouched: the newest view still
            // lands at its OWN position in the queue, after every write posted before it.
            //
            // 🚨 Only an ADMITTED newer write counts (the follow-up to #8774). A post the hub refuses
            // — the storm breaker dropping a stream's writes, a delivery failed for want of an
            // identity — never runs, so skipping in its favour left the area on a stale view (or
            // empty) with nothing queued to repair it. The marker is raised only after TryUpdate
            // says the newer write is in the queue; a refused one leaves this write to render.
            // 🚨 A write is skipped only while NO caller read can sit between it and the newer write (#9501). A read
            // posted through Update after this write and before the newer one runs BETWEEN the two renders; skipping
            // this one left the area with no view, so the read saw neither (Store/Plugin Coupon (live): the Redeem
            // click found no rendered binding). The SUCCESSOR decides it once the stream admitted it, from counters
            // ordered by the queue itself (AreaRenderTicket), so a read posted by another thread is covered as well
            // as the caller's own. Data writes (UpdateData, the data feeds) cannot read the area and are not
            // counted, so a flood with only data writes between is still reduced to its newest view.
            // A write older than a view already rendered is never rendered over it (a successor queued AHEAD of it).
            if (ticket.SupersededWithoutReadBetween || generation < areaRenderedGenerations.GetValueOrDefault(area))
            {
                ReportSupersededAreaWrite(area);
                // Kept as the fallback the newer write renders if its OWN render throws — the view
                // that would have shown had this write not been skipped.
                // Never one older than a view already rendered: falling back to it would regress.
                if (generation > areaRenderedGenerations.GetValueOrDefault(area))
                    supersededAreaViews.AddOrUpdate(area, (generation, context, view),
                        (_, held) => held.Generation > generation ? held : (generation, context, view));
                return null;
            }
            var changes = DisposeChildAreas(store ?? new EntityStore(), context);
            var updates = RenderNewestOrFallback(area, generation, context, view, changes.Store);
            // This path composes INSIDE the update: compose is marked here, delivery once it committed.
            if (CarriesRequestedArea(updates.Store))
                firstFrame.MarkComposed();
            return Stream.ApplyChanges(
                new(
                    updates.Store,
                changes.Updates.Concat(updates.Updates),
                Stream.StreamId
                    )
            );
        }, ex => logger.LogWarning(ex, "Cannot update {Area}", context.Area), ReportFirstFullFrame);
        // Decide the predecessor only once THIS write is in the queue (only an admitted newer write may supersede).
        // Every read queued between the two has STARTED by now and had not COMPLETED its post when the predecessor
        // registered, so readsPostStarted exceeds the predecessor's count exactly when one may sit between them.
        if (admitted)
            predecessor?.Decide(readMayBeBetween: Interlocked.Read(ref readsPostStarted) > predecessor.ReadsPostCompletedAtRegistration);
    }

    /// <summary>
    /// Renders <paramref name="view"/>; if that render THROWS and an older write of the same area was
    /// skipped in its favour, renders that older view instead — the one that would have shown before
    /// the supersede skip existed (#8774 follow-up). With no skipped view held, the exception
    /// propagates exactly as before (the write's exception callback logs it and the store is kept).
    /// Runs on the stream's turn, like every write of the area.
    /// </summary>
    private EntityStoreAndUpdates RenderNewestOrFallback(
        string area, long generation, RenderingContext context, object? view, EntityStore store)
    {
        try
        {
            var rendered = RenderArea(context, view, store);
            areaRenderedGenerations.AddOrUpdate(area, generation, (_, current) => Math.Max(current, generation));
            DropFallbackUpTo(area, generation);
            return rendered;
        }
        catch (Exception ex) when (supersededAreaViews.TryGetValue(area, out var fallback)
                                   && fallback.Generation < generation
                                   && fallback.Generation > areaRenderedGenerations.GetValueOrDefault(area))
        {
            DropFallbackUpTo(area, generation);
            logger.LogWarning(ex,
                "[LAYOUT] Rendering the newest view of area '{Area}' on {Hub} threw; rendering the "
                + "previous view (superseded and skipped while the newer one was queued) instead.",
                area, Hub.Address);
            var rendered = RenderArea(fallback.Context, fallback.View, store);
            areaRenderedGenerations.AddOrUpdate(area, fallback.Generation, (_, current) => Math.Max(current, fallback.Generation));
            return rendered;
        }
    }

    private void DropFallbackUpTo(string area, long generation)
    {
        if (supersededAreaViews.TryGetValue(area, out var held) && held.Generation < generation)
            supersededAreaViews.TryRemove(new KeyValuePair<string, (long, RenderingContext, object?)>(area, held));
    }

    // The generation of the newest view actually rendered per area (written on the stream's turn).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> areaRenderedGenerations = new();
    // Per area: the newest view skipped in favour of a newer write, until a newer render succeeds —
    // the fallback when that newer render throws (see RenderNewestOrFallback).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Generation, RenderingContext Context, object? View)> supersededAreaViews = new();
    // Per area: the ticket of the newest UpdateArea posted; its Generation is the area's write counter (MeshWeaver#5532).
    // Entries are never removed: bounded by the host's areas, like the dictionaries above.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AreaRenderTicket> lastPostedRenders = new();
    // Caller reads (Update): how many began posting, and how many finished posting (#9501). Started >= completed.
    private long readsPostStarted;
    private long readsPostCompleted;

    /// <summary>
    /// One UpdateArea write (#9501). The write registered right after it decides, once the stream admitted that
    /// successor, whether this one may be skipped. Why the two counters are exact for "a read sits between": a read
    /// queued behind this write finished its post after this write was registered, so it is not counted in
    /// <see cref="ReadsPostCompletedAtRegistration"/>; queued ahead of the successor, it started its post before the
    /// successor's post returned, so it is counted in the started total read then. Every read counted at registration
    /// is counted in that total too, so the total exceeds the registration count exactly when such a read may exist.
    /// A read in flight at either moment counts as "may be between": the write is rendered, never wrongly skipped.
    /// An undecided write (its successor refused by the hub, or not yet admitted) is rendered.
    /// </summary>
    private sealed class AreaRenderTicket(long generation, long readsPostCompletedAtRegistration)
    {
        private volatile bool supersededWithoutReadBetween;
        public long Generation { get; } = generation;
        public long ReadsPostCompletedAtRegistration { get; } = readsPostCompletedAtRegistration;
        public bool SupersededWithoutReadBetween => supersededWithoutReadBetween;
        public void Decide(bool readMayBeBetween) => supersededWithoutReadBetween = !readMayBeBetween;
    }

    // Per area: renders skipped because a newer view was queued, and the last count reported.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Skipped, long Reported)> supersededAreaWrites = new();

    /// <summary>The first count of superseded renders on one area that is reported; then each tenfold.</summary>
    internal const long SupersededAreaWriteReportFloor = 1000;

    /// <summary>
    /// Counts one superseded render and, at <see cref="SupersededAreaWriteReportFloor"/> and each
    /// tenfold of it, logs ONE Warning naming the AREA. The stream's own backlog warning can only name
    /// <c>LayoutAreaHost.UpdateArea</c> — every area writes through it — so this is the line that says
    /// WHICH view keeps re-emitting. Runs on the stream's turn (serial), so no CAS is needed.
    /// </summary>
    private void ReportSupersededAreaWrite(string area)
    {
        var (skipped, reported) = supersededAreaWrites.GetValueOrDefault(area);
        skipped++;
        var threshold = SupersededAreaWriteReportFloor;
        while (threshold * 10 <= skipped)
            threshold *= 10;
        var report = skipped >= SupersededAreaWriteReportFloor && threshold > reported;
        supersededAreaWrites[area] = (skipped, report ? threshold : reported);
        if (report)
            logger.LogWarning(
                "[LAYOUT] Area '{Area}' on {Hub} (rendering '{RequestedArea}') re-emitted its view faster "
                + "than its stream applies renders: {Skipped} renders were superseded by a newer view "
                + "already queued and skipped (reporting depth {Threshold}). Only the newest view is "
                + "rendered, so the page is correct — but a view that emits this often is a loop or a "
                + "flood in that area's observable.",
                area, Hub.Address, resolvedArea, skipped, threshold);
    }

    /// <summary>
    /// Clears all views under the given area immediately,
    /// pushing the removal to the client so stale content disappears
    /// before the new content is ready.
    /// </summary>
    public void ClearArea(RenderingContext context)
    {
        Stream.Update(store =>
        {
            var s = store ?? new EntityStore();
            var changes = RemoveViews(s, context.Area);
            return Stream.ApplyChanges(changes);
        }, ex => logger.LogWarning(ex, "Cannot clear {Area}", context.Area));
    }

    /// <summary>
    /// Subscribes to <paramref name="stream"/> and writes each emission into the Data collection
    /// under <paramref name="id"/>, keeping the data alive for the lifetime of this host.
    /// </summary>
    /// <typeparam name="T">The type of data items emitted by the stream.</typeparam>
    /// <param name="id">The key in the Data collection where each emission is stored.</param>
    /// <param name="stream">The observable source to subscribe to.</param>
    /// <remarks>
    /// A fault of <paramref name="stream"/> is SURFACED on this host's area (see
    /// <see cref="FeedData{T}"/>) — it is never left to Rx's default <c>OnError</c>, which rethrows
    /// on the producer's thread and, off a pool thread, takes the process down (#5650's shape).
    /// </remarks>
    public void SubscribeToDataStream<T>(string id, IObservable<T> stream)
        => RegisterForDisposal(id,
            FeedData(resolvedArea, id, stream, x => PostCollectionUpdate(LayoutAreaReference.Data, coll => coll.SetItem(id, x!))));

    /// <summary>
    /// 🚨 The ONE way the layout machinery subscribes a DATA FEED — a stream whose values are
    /// written into <c>/data/{dataId}</c> for a bound control to read. It exists because every such
    /// subscription used to be <c>feed.Subscribe(onNext)</c> with NO error arm: a feed that faulted
    /// (a query stall, a projection throwing on an empty cube, a denied read) reached Rx's default
    /// <c>OnError</c>, which RETHROWS on whatever thread delivered the fault — off the thread pool
    /// that is an unhandled exception, and it took memex-cloud replicas down in #5650.
    ///
    /// <para>A fault now ends in exactly one of two VISIBLE outcomes, never a swallow:</para>
    /// <list type="bullet">
    ///   <item>DURING Subscribe (a cold feed that throws at once): it is RETHROWN to the caller,
    ///   which is a view builder or a control's buildup — so the existing area-error path renders
    ///   it, exactly as if the view had thrown itself.</item>
    ///   <item>AFTER Subscribe returned (the production shape — the fault arrives later, on another
    ///   thread): it is logged with the area and the data id, classified like a render fault, and
    ///   the area's control is replaced by the standard localized error frame
    ///   (<see cref="CreateRenderErrorControl"/>).</item>
    /// </list>
    /// <para>A faulted Rx subscription is terminal; the area RECOVERS by being rendered again (a
    /// parent re-emission or the client's resubscribe), which re-runs the feed. There is deliberately
    /// no retry here — re-subscribing a feed that just stalled is the storm shape. The one exception is
    /// a read that gave up on an unreachable owner: <see cref="SubscribeFeed{T}"/> opens it again,
    /// paced (#10504).</para>
    /// </summary>
    /// <typeparam name="T">The feed's value type.</typeparam>
    /// <param name="area">The area whose control reads this feed's data — where a fault is shown.
    /// <c>null</c> only where the caller cannot name its area (a read-only label built off the host's
    /// own data stream): a later fault is then logged, at its classified level, and not drawn.</param>
    /// <param name="dataId">The <c>/data</c> key the feed writes; named in the fault report.</param>
    /// <param name="feed">The data feed.</param>
    /// <param name="onNext">What to do with each value; defaults to <see cref="UpdateData"/>.</param>
    /// <returns>The feed subscription; the caller registers it for disposal.</returns>
    internal IDisposable FeedData<T>(string? area, string dataId, IObservable<T> feed, Action<T>? onNext = null)
    {
        var subscription = SubscribeFeed(feed, area, dataId, onNext ?? (x => UpdateData(dataId, x)),
            out var synchronousFault);
        if (synchronousFault is null)
            return subscription;
        subscription.Dispose();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(synchronousFault).Throw();
        return subscription; // unreachable — Throw() never returns
    }

    /// <summary>
    /// Subscribes <paramref name="feed"/> with an error arm. A fault delivered AFTER Subscribe
    /// returned goes to <see cref="FailFeed"/>; one delivered DURING Subscribe is handed back in
    /// <paramref name="synchronousFault"/> so the caller can render it into the store it is building
    /// (a <c>Stream.Update</c> issued mid-render would be overwritten by the render's own result).
    ///
    /// <para>🚨 <b>A feed whose read gave up is subscribed again (#10504)</b>, by the rules of
    /// <see cref="IsRefusedRead"/>: only that fault, at most one open per interval, as the viewer, and
    /// ended with the area. That includes one handed back in <paramref name="synchronousFault"/>: the
    /// returned subscription is then still live. Data the page already shows stays; see
    /// <see cref="AwaitFeed"/>.</para>
    ///
    /// <para>A feed over a stream OBJECT that has ended replays the same refusal to every subscriber and
    /// can never recover. After <see cref="MaxReplaysOfOneRefusal"/> replays it fails like any other
    /// feed, so the page does not promise to reconnect for ever.</para>
    /// </summary>
    internal IDisposable SubscribeFeed<T>(
        IObservable<T> feed, string? area, string dataId, Action<T> onNext, out Exception? synchronousFault)
    {
        var latch = new FeedFaultLatch();
        var subscription = OwnFeed(ReopenFeed(feed, null, (ex, wait) =>
                {
                    if (!latch.TryClaimForSubscriber(ex))
                        AwaitFeed(ex, area, dataId, wait);
                })
            .Subscribe(value =>
            {
                onNext(value);
                FeedDelivered(area);
            }, ex =>
            {
                if (!latch.TryClaimForSubscriber(ex))
                    FailFeed(ex, area, dataId);
            }));
        synchronousFault = latch.CloseSubscribePhase();
        return subscription;
    }

    /// <summary>The one re-open of a feed: the rules of <see cref="IsRefusedRead"/> and the replay bound.</summary>
    private IObservable<T> ReopenFeed<T>(
        IObservable<T> first, Func<IObservable<T>>? reopen, Action<Exception, TimeSpan> onReopen)
        => Observable.Defer(() =>
        {
            var opens = 0;
            Exception? lastRefusal = null;
            var replays = 0;
            return AreaStreamReopen.ReopenOnDeadlineMiss(
                () => opens++ == 0 ? first : OpenAsViewer(reopen ?? (() => first)),
                isDeadlineMiss: ex =>
                {
                    replays = ReferenceEquals(ex, lastRefusal) ? replays + 1 : 0;
                    lastRefusal = ex;
                    return IsRefusedRead(ex) && replays < MaxReplaysOfOneRefusal;
                },
                minInterval: reopenOptions.NextInterval(),
                onReopen: onReopen);
        });

    /// <summary>
    /// The re-open for a feed that shows its own texts in its data slot (<c>BindMarkdown</c>,
    /// <c>BindGrid</c>, <c>$Data</c>): it needs no frame over the control. Put the loading value AFTER
    /// this call, so that a new open does not write it over data that is shown.
    /// </summary>
    /// <param name="feed">The feed as it was opened first.</param>
    /// <param name="area">The area that shows it, for the log.</param>
    /// <param name="dataId">The data slot, for the log.</param>
    /// <param name="showReconnecting">Writes the reconnecting text; called only while the feed has
    /// delivered nothing, so data that is shown stays.</param>
    /// <param name="reopen">Opens the feed anew; <c>null</c> subscribes <paramref name="feed"/> again.</param>
    internal IObservable<T> ReopenFeed<T>(IObservable<T> feed, string area, string dataId,
        Action showReconnecting, Func<IObservable<T>>? reopen = null)
        => Observable.Defer(() =>
        {
            var delivered = false;
            return ReopenFeed(feed, reopen, (ex, wait) =>
                {
                    LogFeedReopen(ex, area, dataId, wait);
                    if (!delivered && !Hub.IsServiceScopeDisposed())
                        showReconnecting();
                })
                .Do(_ => delivered = true);
        });

    /// <summary>The reconnecting text as Markdown.</summary>
    internal string ReconnectingMarkdown()
        => $"**{this.Localize("error.areaReconnecting")}**\n\n{this.Localize("error.areaReconnectingHint")}";

    /// <summary>
    /// How often one and the same refusal may be replayed before the feed counts as ended. The node
    /// stream cache also replays a fault, for up to 60 s, and then reads again; three intervals of at
    /// least 30 s outlast that.
    /// </summary>
    private const int MaxReplaysOfOneRefusal = 3;

    // Areas that a feed has given data, and areas that show the reconnecting frame because none has:
    // the frame, and the control it stands in for.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> fedAreas = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (UiControl Frame, object? Control)> awaitingAreas = new();

    private static bool IsAtOrBelow(string candidate, string area)
        => candidate == area || candidate.StartsWith(area + "/", StringComparison.Ordinal);

    /// <summary>
    /// A feed's read gave up and is opened again after <paramref name="wait"/>. An area that a feed has
    /// already given data keeps showing it. Only an area with none shows the reconnecting frame, until
    /// the first value arrives (<see cref="FeedDelivered"/>).
    /// </summary>
    private void AwaitFeed(Exception ex, string? area, string dataId, TimeSpan wait)
    {
        LogFeedReopen(ex, area, dataId, wait);
        ShowFeedFault(ex, area, dataId, Hub.IsServiceScopeDisposed(), reopens: true);
    }

    private void LogFeedReopen(Exception ex, string? area, string dataId, TimeSpan wait)
        => logger.LogWarning(ex,
            "Data feed {DataId} of area {Area} on {Hub} gave up on its owner — it is opened again in {Wait} or slightly later",
            dataId, area ?? "(default)", Hub.Address, wait);

    /// <summary>
    /// Runs on the stream's turn. Registers the frame BEFORE it looks for delivered data, while
    /// <see cref="FeedDelivered"/> does the reverse, so a value that arrives meanwhile is seen by one of
    /// the two and the frame cannot stay.
    /// </summary>
    private bool TryAwait(string area, UiControl frame, object? current)
    {
        if (!awaitingAreas.TryAdd(area, (frame, current)))
        {
            // A second feed of the same area, or a frame a new render has replaced since.
            if (awaitingAreas.TryGetValue(area, out var held) && ReferenceEquals(current, held.Frame))
                return false;
            awaitingAreas[area] = (frame, current);
        }
        if (!fedAreas.Keys.Any(fed => IsAtOrBelow(fed, area)))
            return true;
        awaitingAreas.TryRemove(area, out _);
        return false;
    }

    /// <summary>A feed wrote a value: an area that showed the reconnecting frame gets its control back.</summary>
    private void FeedDelivered(string? area)
    {
        if (string.IsNullOrEmpty(area))
            return;
        fedAreas.TryAdd(area, true);
        if (awaitingAreas.IsEmpty)
            return;
        Stream.Update(current =>
        {
            var store = current ?? new EntityStore();
            var restored = store;
            foreach (var awaiting in awaitingAreas.Keys.Where(a => IsAtOrBelow(area, a)))
                // A control that replaced the frame meanwhile stays.
                if (awaitingAreas.TryRemove(awaiting, out var held)
                    && held.Control is { } control
                    && ReferenceEquals(ControlAt(restored, awaiting), held.Frame))
                    restored = restored.Update(LayoutAreaReference.Areas, coll => coll.SetItem(awaiting, control));
            return ReferenceEquals(restored, store) || Stream.HubIfHeld() is not { } hub
                ? null
                : new ChangeItem<EntityStore>(restored, Stream.StreamId, hub.Version);
        }, ex => logger.LogWarning(ex, "Cannot show area {Area} again after its feed came back", area));
    }

    private static object? ControlAt(EntityStore store, string area)
        => store.Collections.GetValueOrDefault(LayoutAreaReference.Areas)?.Instances.GetValueOrDefault(area);

    /// <summary>
    /// 🚨 Owns a data feed until the pool drain, like the render legs (<see cref="ScheduleRenderSubscribe{T}"/>).
    /// A feed is subscribed beside the render, not under it, so releasing the render does not release it. The
    /// host disposes it with its area, but on a silo every hub outlives the cancel of the pools, so each open
    /// area with bound data left its query attached at every stop (#8430). Every feed the layout machinery
    /// subscribes goes through here; the caller still registers the returned handle for disposal.
    /// </summary>
    /// <param name="subscription">The live feed subscription.</param>
    /// <returns>The handle to register in its place.</returns>
    internal IDisposable OwnFeed(IDisposable subscription) =>
        renderSubscribeScheduler?.OwnUntilDrain(subscription, nameof(LayoutAreaHost)) ?? subscription;

    /// <summary>
    /// Renders a feed fault that arrived while a control's buildup was still subscribing: the
    /// control the buildup just wrote at <paramref name="context"/>'s area (and its child views)
    /// is replaced by the error frame, in the store being built, so the render's own result
    /// carries it.
    /// </summary>
    internal EntityStoreAndUpdates RenderFeedFault(
        Exception ex, RenderingContext context, EntityStore store, string dataId)
    {
        var ownScopeDisposed = Hub.IsServiceScopeDisposed();
        // The subscription is live and opens the read again (#10504); the control comes back with the data.
        if (IsRefusedRead(ex) && !ownScopeDisposed)
        {
            LogFeedReopen(ex, context.Area, dataId, reopenOptions.MinInterval);
            var frame = CreateRenderErrorControl(ex, reopens: true);
            if (!TryAwait(context.Area, frame, ControlAt(store, context.Area)))
                return new(store, [], Stream.StreamId);
            var awaiting = store.UpdateControl(context.Area, frame);
            return new(awaiting.Store, awaiting.Updates, Stream.StreamId);
        }
        LogFeedFault(ex, context.Area, dataId, ownScopeDisposed);
        if (ownScopeDisposed)
            return new(store, [], Stream.StreamId);
        var removed = RemoveViews(store, context.Area);
        var rendered = removed.Store.UpdateControl(context.Area, CreateRenderErrorControl(ex));
        return new(rendered.Store, removed.Updates.Concat(rendered.Updates), Stream.StreamId);
    }

    /// <summary>A feed fault that arrived after its subscription was live: report it, show it.</summary>
    private void FailFeed(Exception ex, string? area, string dataId)
    {
        var ownScopeDisposed = Hub.IsServiceScopeDisposed();
        LogFeedFault(ex, area, dataId, ownScopeDisposed);
        ShowFeedFault(ex, area, dataId, ownScopeDisposed, reopens: false);
    }

    private void ShowFeedFault(Exception ex, string? area, string dataId, bool ownScopeDisposed, bool reopens)
    {
        // 🚨 This runs INSIDE the feed's OnError, on the producer's thread: anything thrown while
        // building or posting the error frame (a teardown racing past the scope probe, the frame's
        // localisation faulting) would rethrow at the producer — the very crash this arm removes.
        // The fault itself is already reported above; a failure to DRAW it is reported here, at
        // Error, the same way RenderRenderingError guards its placeholder.
        try
        {
            SurfaceRenderError(ex, area, ownScopeDisposed, reopens, reopens ? TryAwait : null);
        }
        catch (Exception surfaceEx)
        {
            logger.LogError(surfaceEx,
                "Could not surface the fault of data feed {DataId} on area {Area} on {Hub}",
                dataId, area ?? "(default)", (object?)Stream.TryGetHub()?.Address ?? "(stream torn down)");
        }
    }

    private void LogFeedFault(Exception ex, string? area, string dataId, bool ownScopeDisposed)
    {
        var areaName = area ?? "(default)";
        if (AreaErrorClassifier.IsHubDisposalRace(ex, () => ownScopeDisposed))
            // Routine lifecycle, not a fault (#2255) — same classification as a render.
            logger.LogDebug(ex,
                "Data feed {DataId} of area {Area} on {Hub} raced a hub disposal — transient",
                dataId, areaName, Hub.Address);
        else if (AreaErrorClassifier.IsAccessDenied(ex) || AreaErrorClassifier.IsNodeGoneNotFound(ex))
            // A user-action / content outcome, not an engineering fault — must not file an incident.
            logger.LogWarning(ex,
                "Data feed {DataId} of area {Area} on {Hub} was refused: {Message}",
                dataId, areaName, Hub.Address, ex.Message);
        else
            logger.LogError(ex,
                "Data feed {DataId} of area {Area} on {Hub} faulted — the area shows the error and "
                + "re-binds when it is rendered again",
                dataId, areaName, Hub.Address);
    }

    /// <summary>
    /// Phase latch for <see cref="SubscribeFeed{T}"/>: tells a fault raised INSIDE Subscribe (handed
    /// back to the subscriber) from one raised after it (surfaced through the stream). A flag, not a
    /// gate — nothing ever waits on it.
    /// </summary>
    private sealed class FeedFaultLatch
    {
        private const int Subscribing = 0;
        private const int Live = 1;
        private const int FaultedWhileSubscribing = 2;
        private int phase;
        private Exception? fault;

        /// <summary>True when the fault arrived during Subscribe and the subscriber now owns it.</summary>
        internal bool TryClaimForSubscriber(Exception ex)
        {
            fault = ex;
            return Interlocked.CompareExchange(ref phase, FaultedWhileSubscribing, Subscribing) == Subscribing;
        }

        /// <summary>Ends the Subscribe phase; returns the fault raised during it, if any.</summary>
        internal Exception? CloseSubscribePhase()
            => Interlocked.CompareExchange(ref phase, Live, Subscribing) == Subscribing ? null : fault;
    }

    /// <summary>
    /// Applies <paramref name="update"/> to the specified <paramref name="collection"/> in the
    /// stream's EntityStore via the serialised action block.
    /// </summary>
    /// <param name="collection">The collection key to update (e.g. LayoutAreaReference.Data).</param>
    /// <param name="update">Transform applied to the current InstanceCollection.</param>
    /// <remarks>
    /// <paramref name="update"/> is the CALLER's function and runs on the stream's turn, so it may read any area of
    /// the store: every area's newest posted render is rendered, not skipped, while it is queued behind (#9501). A
    /// write that cannot read an area belongs on <see cref="UpdateData"/>, which keeps the newest-view-only rendering.
    /// </remarks>
    public void Update(string collection, Func<InstanceCollection, InstanceCollection> update)
    {
        // The function is the CALLER's and runs on the stream's turn: it may read any area of the store (the
        // stream's Current). A render queued ahead of it must therefore not be skipped on the strength of a newer
        // render queued behind it (#9501): the post is counted from before it starts until after it returned.
        Interlocked.Increment(ref readsPostStarted);
        try
        {
            BeforeReadPostedForTest?.Invoke();
            PostCollectionUpdate(collection, update);
        }
        finally
        {
            Interlocked.Increment(ref readsPostCompleted);
        }
    }

    /// <summary>Test seam (#9501): runs in <see cref="Update"/> after the read began and before it is posted, so a
    /// test can post a second producer's render exactly there. Null outside tests.</summary>
    internal Action? BeforeReadPostedForTest { get; set; }

    // The post itself, for writes whose function is the framework's own and cannot read an area:
    // UpdateData and the data feeds. They do not mark, so they never stop an older render being skipped.
    private void PostCollectionUpdate(string collection, Func<InstanceCollection, InstanceCollection> update)
    {
        Stream.Update(ws =>
            Stream.ApplyChanges((ws ?? new EntityStore()).MergeWithUpdates((ws ?? new EntityStore()).Update(collection, update), Stream.StreamId)),
            ex => logger.LogWarning(ex, "Cannot update {Collection}", collection));
    }

    /// <summary>
    /// Writes <paramref name="data"/> into the Data collection under <paramref name="id"/>.
    /// No-op when <paramref name="data"/> is <c>null</c>.
    /// </summary>
    /// <param name="id">The key in the Data collection.</param>
    /// <param name="data">The value to store; null is ignored.</param>
    public void UpdateData(string id, object? data)
    {
        if (data != null)
            PostCollectionUpdate(LayoutAreaReference.Data, store => store.SetItem(id, data));
    }

    // Per-session "already seeded" set for toggleable edit-state ids (EditorExtensions.
    // MapToToggleableControl). Instance field — NOT a static set — so it dies with this
    // layout-area host and never bleeds across sessions/tests. See NoStaticState.md.
    private readonly HashSet<string> initializedEditStates = new();

    /// <summary>
    /// Marks <paramref name="editStateId"/> as initialized for this layout-area session.
    /// Returns <c>true</c> the first time (caller should seed the initial value), <c>false</c>
    /// on every subsequent render (so a re-render doesn't reset the edit/read toggle).
    /// </summary>
    public bool TryMarkEditStateInitialized(string editStateId)
    {
        lock (initializedEditStates)
            return initializedEditStates.Add(editStateId);
    }


    /// <summary>
    /// The area-keyed disposal registry, held as ONE immutable value swapped atomically (#6975).
    /// <para>🚨 It is written from more than one thread BY DESIGN, so it must never be a shared mutable
    /// list. A top-level re-render runs <see cref="RenderObservable"/>'s <c>Scan</c> on the generator's
    /// emission thread — off the hub, on the Layout I/O pool (<see cref="ScheduleRenderSubscribe{T}"/>) —
    /// while a nested area's emission re-renders through <see cref="UpdateArea"/> on the stream's action
    /// block, and view code registers from inside its own (pool-thread) subscriptions. The old shape,
    /// <c>ConcurrentDictionary&lt;string, List&lt;IDisposable&gt;&gt;</c>, made the DICTIONARY safe and
    /// left every <c>List</c> shared: a <c>RegisterForDisposal</c> that had resolved an area's list via
    /// <c>GetOrAdd</c> just before a teardown pass <c>TryRemove</c>d it then <c>Add</c>ed into the
    /// detached list — during the pass's <c>ForEach</c> (the "Collection was modified" render failure of
    /// #6975) or after it (a subscription that is never disposed). Host <see cref="Dispose"/> enumerated
    /// the LIVE lists, so a disposable whose teardown registered another one failed the same way on the
    /// same thread.</para>
    /// <para><b>Semantics.</b> A teardown pass TAKES its entries in one atomic swap and disposes them
    /// outside it; a registration is atomic against that swap, so it lands either before (taken and
    /// disposed by this pass) or after (held for the next pass or the host's disposal) — never in
    /// between, never lost. <c>null</c> means the host is disposed: a registration arriving then is
    /// disposed immediately, because nothing would ever reap it.</para>
    /// </summary>
    private ImmutableDictionary<string, ImmutableList<IDisposable>>? disposablesByArea =
        ImmutableDictionary<string, ImmutableList<IDisposable>>.Empty;

    /// <summary>
    /// Adds <paramref name="disposable"/> under <paramref name="area"/> in one atomic swap; when
    /// <paramref name="replace"/> is set the key's previous entries are taken out in the same swap and
    /// returned for the caller to dispose. Returns <c>false</c> when the host is already disposed (the
    /// caller then disposes <paramref name="disposable"/> itself).
    /// </summary>
    private bool TryRegister(string area, IDisposable disposable, bool replace, out ImmutableList<IDisposable> replaced)
    {
        while (true)
        {
            var current = Volatile.Read(ref disposablesByArea);
            if (current is null)
            {
                replaced = ImmutableList<IDisposable>.Empty;
                return false;
            }

            var existing = current.GetValueOrDefault(area) ?? ImmutableList<IDisposable>.Empty;
            var next = current.SetItem(area,
                replace ? ImmutableList.Create(disposable) : existing.Add(disposable));
            if (ReferenceEquals(Interlocked.CompareExchange(ref disposablesByArea, next, current), current))
            {
                replaced = replace ? existing : ImmutableList<IDisposable>.Empty;
                return true;
            }
        }
    }

    /// <summary>
    /// Takes every entry whose area key satisfies <paramref name="owned"/> out of the registry in ONE
    /// atomic swap and returns them. The caller disposes them outside the swap, so a disposal callback
    /// that registers (or tears down) re-enters a registry that no longer holds what is being disposed.
    /// </summary>
    private ImmutableList<IDisposable> TakeDisposables(Func<string, bool> owned)
    {
        while (true)
        {
            var current = Volatile.Read(ref disposablesByArea);
            if (current is null)
                return ImmutableList<IDisposable>.Empty;

            var keys = current.Keys.Where(owned).ToArray();
            if (keys.Length == 0)
                return ImmutableList<IDisposable>.Empty;

            var next = current.RemoveRange(keys);
            if (ReferenceEquals(Interlocked.CompareExchange(ref disposablesByArea, next, current), current))
                return keys.Aggregate(ImmutableList<IDisposable>.Empty, (acc, key) => acc.AddRange(current[key]));
        }
    }

    // Captured in the constructor: the drainable-subscribe scheduler that runs render subscribes as TRACKED leaves
    // on the mesh's teardown-drainable Layout I/O pool. Null on hubs without I/O pools registered
    // (bare messaging-only hubs / HubTestBase) — those compile no collectible ALCs, so the historical
    // bare SubscribeOn(TaskPoolScheduler.Default) fallback has nothing for the drain to join.
    private readonly IPooledSubscribeScheduler? renderSubscribeScheduler;

    /// <summary>
    /// Hops a render pipeline's SUBSCRIBE off the owning hub's action block (so a view generator that
    /// queries in-render never wedges the hub turn — see the render-subscribe sites below) AND makes
    /// that subscribe a TRACKED, cancellable leaf on the mesh's drainable <c>Layout</c> I/O pool.
    ///
    /// <para>🚨 This is the fix for the endemic teardown SIGSEGV (FutuRe.Test exit=139). A bare
    /// <c>SubscribeOn(TaskPoolScheduler.Default)</c> hop is invisible to mesh teardown: during
    /// disposal the render subscribe keeps executing on a ThreadPool thread AFTER the hub's DI container
    /// <c>LifetimeScope</c> is disposed (→ <c>ObjectDisposedException</c> from a menu renderer's
    /// <c>GetService</c>) and, for a node whose render touches types compiled into a collectible
    /// <c>AssemblyLoadContext</c>, AFTER that ALC is unloaded (→ native use-after-unload crash).
    /// Routing through the pool makes <c>IoPoolRegistry.DrainAll()</c> cancel+join the in-flight
    /// subscribe BEFORE the scope disposes / the ALC unloads — the same contract MeshQuery already
    /// relies on. Emissions flow through unchanged and re-marshal onto the hub via
    /// <c>Stream.Update → hub.Post</c>, so ordering is preserved exactly as before.</para>
    /// </summary>
    private IObservable<T> ScheduleRenderSubscribe<T>(IObservable<T> source)
    {
        // 🚨 OWNED UNTIL THE POOL DRAIN (#7992). This host disposes every render subscription — but the
        // host lives as long as its hub, and on a silo every hub outlives IoPoolSiloTeardown's cancel of
        // the pools. So each live area's render legs (and the queries its generator opened under them)
        // were still attached at every silo stop and reported as unowned leaks. The registry now releases
        // them before it cancels the pool; disposing them here first (an area cleared, the host disposed)
        // forgets them, exactly as before.
        return renderSubscribeScheduler is { } scheduler
            ? scheduler.SubscribeThroughPool(source, nameof(LayoutAreaHost))
            : source.SubscribeOn(TaskPoolScheduler.Default);
    }


    /// <summary>
    /// Registers <paramref name="disposable"/> to be disposed when the area identified by
    /// <paramref name="area"/> is cleared or this host is disposed.
    /// </summary>
    /// <param name="area">The area key that owns the disposable.</param>
    /// <param name="disposable">The subscription or resource to dispose on teardown.</param>
    /// <remarks>
    /// Safe from any thread, and from inside another disposable's teardown. Registered after the host
    /// was disposed, <paramref name="disposable"/> is disposed at once — nothing would ever reap it.
    /// </remarks>
    public void RegisterForDisposal(string area, IDisposable disposable)
    {
        if (!TryRegister(area, disposable, replace: false, out _))
            disposable.Dispose();
    }

    /// <summary>
    /// Registers a disposable for the given key, disposing any previously registered disposable with the same key.
    /// Use this when re-creating subscriptions to prevent duplicate/endless emissions.
    /// </summary>
    public void ReplaceDisposable(string key, IDisposable disposable)
    {
        // The swap that installs the new disposable is the one that takes the old ones out, so a
        // concurrent registration under the same key can never slip between them and be dropped.
        if (!TryRegister(key, disposable, replace: true, out var existing))
        {
            disposable.Dispose();
            return;
        }
        foreach (var d in existing)
        {
            try { d.Dispose(); }
            catch { /* ignore disposal errors */ }
        }
    }

    /// <summary>
    /// Registers <paramref name="disposable"/> at the host level, disposed when this host is disposed.
    /// </summary>
    /// <param name="disposable">The subscription or resource to dispose on host teardown.</param>
    public void RegisterForDisposal(IDisposable disposable)
        => RegisterForDisposal(string.Empty, disposable);

    /// <summary>
    /// Returns an observable that emits the current and future values of the Data item with key
    /// <paramref name="id"/>, deserialized as <typeparamref name="T"/>. Skips nulls; applies
    /// DistinctUntilChanged.
    /// </summary>
    /// <remarks>
    /// 🚨 An id that was <b>never written</b> emits <b>nothing at all</b> — not <c>null</c>, not a
    /// default — and never completes. So <c>GetDataStream&lt;T&gt;(id).Take(1)</c> is NOT a once-guard:
    /// on an unset id it does not prevent a duplicate run, it prevents the <b>first</b> one, silently.
    /// Need a value for an id that may not be set? <c>.StartWith(default)</c>, or seed it with
    /// <see cref="UpdateData"/> first. The semantics are pinned by <c>GetDataStreamUnsetIdTest</c>
    /// (test/MeshWeaver.Layout.Test) — change them there, not by reading this comment.
    /// </remarks>
    /// <typeparam name="T">The expected type of the data item (must be a reference type).</typeparam>
    /// <param name="id">The key in the Data collection to observe.</param>
    public IObservable<T?> GetDataStream<T>(string id)
        where T : class
        => GetStream<T>(new EntityReference(LayoutAreaReference.Data, id));


    private IObservable<T?> GetStream<T>(EntityReference reference) where T : class
    {
        return Stream
            .Reduce(reference)!
            .Select(Convert<T>)
            .Where(x => x is not null)
            .DistinctUntilChanged();
    }

    private T? Convert<T>(ChangeItem<object> ci) where T : class
    {
        var result = ci.Value;
        if (result is null)
            return null;

        if (result is JsonElement je)
            return je.Deserialize<T?>(Hub.JsonSerializerOptions);
        if (result is JsonNode jn)
            return jn.Deserialize<T?>(Hub.JsonSerializerOptions);

        if (result is T t)
            return t;
        // Check if T is an array
        if (typeof(T).IsArray)
        {
            var elementType = typeof(T).GetElementType()!;
            if (result is Array array)
            {
                var ret = Array.CreateInstance(elementType, array.Length);
                for (var i = 0; i < ret.Length; i++)
                    ret.SetValue(array.GetValue(i), i);
                return (T)(object)ret;
            }
        }
        // Handle other IEnumerable<T> types
        else
        {
            var elementType = typeof(T).GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                ?.GetGenericArguments().First();

            if (elementType != null)
            {
                if (result is IEnumerable enumerable)
                {
                    var genericListType = typeof(List<>).MakeGenericType(elementType);
                    var list = (IList)Activator.CreateInstance(genericListType)!;

                    foreach (var item in enumerable)
                        list.Add(item);
                    return (T)list;
                }
            }
        }

        throw new NotSupportedException(
            $"Cannot convert instance of type {result.GetType().Name} to Type {typeof(T).FullName}");
    }

    /// <summary>
    /// Disposes all registered subscriptions and resources for every area owned by this host.
    /// </summary>
    public void Dispose()
    {
        // Swap the registry to its disposed state FIRST, then dispose what it held: a teardown that
        // registers another disposable now meets a disposed host (and disposes it at once) instead of
        // mutating a list this loop is enumerating (#6975).
        var held = Interlocked.Exchange(ref disposablesByArea, null);
        // pendingClickActions is held apart from disposablesByArea on purpose: no area re-render may
        // release a pending click action — only the host's own teardown (see OnClick). It joins the
        // SAME drain, so a throwing area entry can never skip it.
        var entries = (held ?? ImmutableDictionary<string, ImmutableList<IDisposable>>.Empty)
            .SelectMany(byArea => byArea.Value.Select(item => (Area: byArea.Key, Item: item)))
            .Append((Area: PendingClickActionsLabel, Item: (IDisposable)pendingClickActions))
            .ToImmutableList();
        try
        {
            DrainDisposables(entries.Select((entry, i) => (IDisposable)Disposable.Create(() =>
            {
                runningDisposal = new RunningAreaEntry(entry.Area, i + 1, entries.Count,
                    TrackedCompositeDisposable.Describe(entry.Item), entry.Item, Stopwatch.GetTimestamp());
                entry.Item.Dispose();
            })));
        }
        finally
        {
            runningDisposal = null;
        }
    }

    // The label the running-entry report gives the pending click sessions, which belong to no area.
    private const string PendingClickActionsLabel = "(pending click actions)";

    /// <summary>The registered entry the host's own <see cref="Dispose"/> is disposing right now, captured
    /// before it ran: its area key, its position in the drain, its description and when it started.</summary>
    private sealed record RunningAreaEntry(string Area, int Index, int Count, string Name, IDisposable Item, long StartedAt);

    private volatile RunningAreaEntry? runningDisposal;

    /// <summary>
    /// Names the entry this host's <see cref="Dispose"/> is disposing at this instant — its AREA, its
    /// position and the delegate it holds — or <c>null</c> outside the host's teardown.
    /// <para>🚨 <b>Why (#9554).</b> A synchronization stream registers its <see cref="LayoutAreaHost"/>
    /// on its <c>sync/{id}</c> hub, and the 7313/7314 verdict of 2026-12-16 (memex and memex-cloud,
    /// ~38,000 lines in a day) stopped at <c>entry 2/11: MeshWeaver.Layout.Composition.LayoutAreaHost,
    /// 119987ms</c>: the host's Dispose blocked for minutes, and nothing said which of its areas'
    /// registrations was waiting. The verdict recurses into this report, so the next stall names the
    /// area and the cleanup delegate a reader can open.</para>
    /// </summary>
    /// <returns>A one-line description, or <c>null</c>.</returns>
    public string? DescribeRunningEntry()
    {
        var entry = runningDisposal;
        if (entry is null)
            return null;
        var line = $"area '{entry.Area}' entry {entry.Index}/{entry.Count}: {entry.Name}, "
                   + $"{(long)Stopwatch.GetElapsedTime(entry.StartedAt).TotalMilliseconds}ms";
        return entry.Item is IReportsRunningDisposal nested && nested.DescribeRunningEntry() is { } inner
            ? $"{line} → {inner}"
            : line;
    }

    /// <summary>
    /// Disposes EVERY entry of <paramref name="detached"/> — entries already taken out of the registry,
    /// so whatever this loop skipped would be orphaned for good — even when some of them throw. The
    /// failures are collected and reported only after the drain: one is rethrown as itself with its
    /// original stack, several as an <see cref="AggregateException"/>. Never swallowed: the caller's own
    /// error path (a render's "Cannot update" log, a render failure, the host's disposer) still sees the
    /// fault. The one drain all three teardown paths use (#6975).
    /// </summary>
    private static void DrainDisposables(IEnumerable<IDisposable> detached)
    {
        var failures = ImmutableList<Exception>.Empty;
        foreach (var disposable in detached)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                failures = failures.Add(ex);
            }
        }

        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1)
            throw new AggregateException(
                "Several registered disposables failed while a layout area was torn down.", failures);
    }

    /// <summary>
    /// Schedules <paramref name="action"/> on the hub's async context; <paramref name="exceptionCallback"/>
    /// is called if <paramref name="action"/> throws.
    /// </summary>
    /// <param name="action">The async work to run; receives a cancellation token.</param>
    /// <param name="exceptionCallback">Called with any exception thrown by <paramref name="action"/>.</param>
    public void InvokeAsync(Func<CancellationToken, Task> action, Func<Exception, Task> exceptionCallback)
    {
        // A torn-down stream has no action block left to schedule on. Say so — the work is
        // DROPPED and the log names it. Deliberately NOT routed to exceptionCallback: that
        // callback is `Func<Exception, Task>`, and invoking it here would leave a fire-and-forget
        // Task on a Blazor-reachable path, which is the very shape AsynchronousCalls.md forbids.
        // Its contract is also narrower than this case — it reports what `action` threw, and
        // `action` never ran.
        if (Stream.TryGetHub() is not { } hub)
        {
            logger.LogWarning(
                "Dropping scheduled work for area {Area}: stream {StreamId} is torn down, so its "
                + "hub has no action block left to run it on.",
                resolvedArea, Stream.StreamId);
            return;
        }

        hub.InvokeAsync(action, exceptionCallback);
    }

    /// <summary>
    /// Schedules synchronous <paramref name="action"/> on the hub's async context; <paramref name="exceptionCallback"/>
    /// is called if it throws.
    /// </summary>
    /// <param name="action">The synchronous action to run.</param>
    /// <param name="exceptionCallback">Called with any exception thrown by <paramref name="action"/>.</param>
    public void InvokeAsync(Action action, Func<Exception, Task> exceptionCallback) =>
        InvokeAsync(_ =>
        {
            action();
            return Task.CompletedTask;
        }, exceptionCallback);

    /// <summary>
    /// True when <paramref name="areaKey"/> IS <paramref name="contextArea"/> or is a DESCENDANT of it.
    /// 🚨 Segment-aware on purpose: a bare <c>StartsWith</c> also matches a SIBLING whose name merely
    /// shares the prefix ("Overview" would match "OverviewDetails", "Step/1" would match "Step/10"), so
    /// re-rendering one area would dispose and delete an unrelated one. That mis-scoping used to be
    /// invisible because the deletions were dropped before publication (see <see cref="PushRenderResult"/>);
    /// now that they are applied, the scope has to be exactly "this area and its children".
    /// An empty context area keeps its established meaning of "the whole area tree".
    /// </summary>
    private static bool IsAreaOrDescendant(string areaKey, string contextArea)
        => string.IsNullOrEmpty(contextArea)
           || areaKey.Equals(contextArea, StringComparison.Ordinal)
           || areaKey.StartsWith(contextArea + "/", StringComparison.Ordinal);

    private EntityStoreAndUpdates DisposeExistingAreas(EntityStore store, RenderingContext context)
    {
        var contextArea = context.Area;
        DrainDisposables(TakeDisposables(key => IsAreaOrDescendant(key, contextArea)));

        return RemoveViews(store, contextArea);
    }

    /// <summary>
    /// Disposes subscriptions for child areas only (not the area itself),
    /// then removes all views under the area from the store.
    /// Used by UpdateArea to avoid disposing the feeding observable subscription.
    /// </summary>
    private EntityStoreAndUpdates DisposeChildAreas(EntityStore store, RenderingContext context)
    {
        var contextArea = context.Area;
        DrainDisposables(TakeDisposables(key => IsAreaOrDescendant(key, contextArea) && key != contextArea));

        return RemoveViews(store, contextArea);
    }

    private EntityStoreAndUpdates RemoveViews(EntityStore store, string contextArea)
    {
        var existing =
            store.Collections
                .GetValueOrDefault(LayoutAreaReference.Areas)
                ?.Instances
                .Where(x => IsAreaOrDescendant((string)x.Key, contextArea))
                .ToArray();

        if (existing == null)
            return new(store, [], Stream.StreamId);

        return new(store.Update(LayoutAreaReference.Areas,
            i => i with { Instances = i.Instances.RemoveRange(existing.Select(x => x.Key)) }), existing.Select(i =>
            new EntityUpdate(LayoutAreaReference.Areas, i.Key, null) { OldValue = i.Value }), Stream.StreamId);
    }


    internal EntityStoreAndUpdates RenderArea<T>(RenderingContext context, ViewStream<T> generator, EntityStore store) where T : UiControl?
    {
        // 🚨 Important: do NOT collapse the first emission into ret here.
        // ViewStream<T> bodies typically call `host.UpdateData(...)` to seed
        // the editor's DataContext BEFORE returning the control observable.
        // Both UpdateData and the control-emission go through Stream.Update —
        // which queues them. If we inline the control into ret, the client
        // receives Full(control) BEFORE the queued data Patch lands, and any
        // test/UI code that reads the control's DataContext and immediately
        // posts a JsonPatch (`UpdatePointer`) hits "target path not reachable"
        // because the data hasn't arrived yet. Symptom: EditorTest.TestEditorWithDelayed
        // hangs forever with Json.Patch InvalidOperationException retry-loops.
        //
        // Keep the original "Full(empty) → Patch(data) → Patch(control)" order:
        // returning ret without the view, then UpdateArea fires later when the
        // observable emits, lets the data Patch land before the control Patch.
        var ret = DisposeExistingAreas(store, context);
        RegisterForDisposal(context.Parent?.Area ?? context.Area,
            ScheduleRenderSubscribe(ReopenRefusedReads(
                    generator.Invoke(this, context, ret.Store), () => generator.Invoke(this, context, ret.Store), context.Area))
                // 🚨 NEVER ON THE MAIN HUB. This nested-area subscribe is reached both from the
                // (already off-hub) top-level render AND from UpdateArea, which runs on the owning
                // hub's ACTION BLOCK (Stream.Update → UpdateStreamRequest). Subscribing the nested
                // generator there would run its body — and any IMeshService.Query / hub round-trip it
                // does in-render — on the hub turn → the same query-in-render deadlock as the
                // top-level path. ScheduleRenderSubscribe hops the subscribe onto the mesh's drainable
                // Layout pool (see BuildInitialization + Doc/Architecture/OrleansTaskScheduler) so it
                // is joined at teardown. The UpdateArea callback re-enters via Stream.Update → hub.Post
                // (the actor inbox, safe from any thread, re-serialised in order), so ordering holds.
                .Subscribe(c => UpdateArea(context, c), ex => FailRendering(ex, context.Area))
        );
        return ret;
    }
    internal EntityStoreAndUpdates RenderArea<T>(RenderingContext context, AsyncViewStream<T> asyncGenerator, EntityStore store) where T : UiControl?
    {
        var ret = DisposeExistingAreas(store, context);

        // Reactive: bridge the Task-producing generator at the boundary via
        // FromViewBuilder (no await in hub-reachable code, and never
        // Observable.FromAsync), flatten to the inner control stream, and feed
        // UpdateArea on each emission.
        RegisterForDisposal(context.Parent?.Area ?? context.Area,
            ScheduleRenderSubscribe(ReopenRefusedReads(
                    FromViewBuilder(ct => asyncGenerator.Invoke(this, context, store, ct))
                        .Switch(), null, context.Area))
                // 🚨 NEVER ON THE MAIN HUB — see the ViewStream<T> overload above. Subscribe the
                // nested generator off the owning hub's action block so its in-render mesh work never
                // wedges the hub turn (UpdateArea re-marshals emissions back via hub.Post), on the
                // drainable Layout pool so teardown joins it.
                .Subscribe(c => UpdateArea(context, c), ex => FailRendering(ex, context.Area)));
        return ret;
    }

    // Top-level render failures (the init observable's WithExceptionCallback and the
    // main render subscription) surface on the area this host renders. Use the RESOLVED
    // area, not Reference.Area — the latter is null for default-area URLs, which both
    // logged "area (null)" AND made the null-area guard below drop the visible error
    // control entirely (issue #1182).
    private void FailRendering(Exception ex) => FailRendering(ex, resolvedArea);

    /// <summary>
    /// 🚨 A render fault is SURFACED, never swallowed. The previous body only
    /// <c>LogWarning</c>'d and dropped the exception, so a view generator that threw left
    /// the area with nothing but its empty "Building layout…" base frame — a subscriber
    /// (the GUI, and the LinkedInTelemetryImport compile-guard test) then spun on an
    /// indefinite <c>null</c> until its 45 s timeout, with the real cause buried in a log
    /// line nobody reads. Instead we render a visible error control INTO the failed area
    /// and clear the progress spinner, mirroring <see cref="LayoutDefinition.NotFound"/>'s
    /// placeholder. The client gets a control carrying the exception type + message, so the
    /// failure shows up on the GUI (and the test fails fast with the actual cause).
    /// </summary>
    private void FailRendering(Exception ex, string? area, bool reopens = false)
    {
        // Same classification as the top-level arm: a hub disposal race is routine lifecycle, not a
        // render fault, so it must not land on an error dashboard (#2255) — including the DI-scope
        // shape, a bare ObjectDisposedException off this host's own disposed scope (#2679). The
        // visible frame is still surfaced below — CreateRenderErrorControl serves the named
        // transient one — EXCEPT on a dead scope, where the frame cannot be localised and there is
        // no live stream to push it into (see RenderRenderingError).
        var ownScopeDisposed = Hub.IsServiceScopeDisposed();
        if (AreaErrorClassifier.IsHubDisposalRace(ex, () => ownScopeDisposed))
            logger.LogDebug(ex,
                "Area {Area} on {Hub} raced a hub disposal — transient, the address reactivates",
                area ?? "(default)", Hub.Address);
        else
            logger.LogWarning(ex, "Rendering failed for area {Area} on {Hub}", area ?? "(default)", Hub.Address);
        SurfaceRenderError(ex, area, ownScopeDisposed, reopens);
    }

    /// <summary>
    /// Replaces the control at <paramref name="area"/> with the localized error frame for
    /// <paramref name="ex"/> and stops the progress spinner. The visible half of
    /// <see cref="FailRendering(Exception, string?, bool)"/> and of a faulted data feed; the caller has
    /// already logged. Nothing to do on a dead scope (see <see cref="RenderRenderingError"/>).
    /// </summary>
    /// <param name="ex">The fault.</param>
    /// <param name="area">The area that shows the frame.</param>
    /// <param name="ownScopeDisposed">Whether this host's own scope is gone.</param>
    /// <param name="reopens">Whether this host opens the read again itself.</param>
    /// <param name="mayShow">Asked on the stream's turn with the area, the frame and the control it would
    /// replace; <c>false</c> leaves the area as it is. <c>null</c> always shows the frame.</param>
    private void SurfaceRenderError(Exception ex, string? area, bool ownScopeDisposed, bool reopens = false,
        Func<string, UiControl, object?, bool>? mayShow = null)
    {
        if (string.IsNullOrEmpty(area) || ownScopeDisposed)
            return;

        var errorControl = CreateRenderErrorControl(ex, reopens);
        // The error frame IS the area's first visible control when it lands before any content, so
        // it is timed like one: composed now, delivered once the update has committed.
        if (string.Equals(area, resolvedArea, StringComparison.Ordinal))
            firstFrame.MarkComposed();

        Stream.Update(current =>
        {
            if (mayShow?.Invoke(area, errorControl, ControlAt(current ?? new EntityStore(), area)) == false)
                return null;
            var store = (current ?? new EntityStore())
                .Update(LayoutAreaReference.Areas, coll => coll.SetItem(area, errorControl))
                // Stop the "Building layout…" spinner now the area has resolved (to an error).
                .Update(LayoutAreaReference.Data,
                    coll => coll.SetItem(ProgressDataId, new { message = "", progress = 100 }));
            // Hub resolved through the presence accessor — see PushRenderResult (#3321 step 3).
            if (Stream.HubIfHeld() is not { } errorHub)
                return null;
            return new ChangeItem<EntityStore>(store, Stream.StreamId, errorHub.Version);
        }, updateEx => logger.LogWarning(updateEx, "Cannot surface render error for {Area}", area), ReportFirstFullFrame);
    }

    /// <summary>
    /// Reactive bridge for a Task-returning view-builder (orchestration, NOT an I/O leaf) —
    /// the replacement for <c>Observable.FromAsync</c> here. View generators must NOT run on an
    /// <c>IIoPool</c>: area renders nest (a parent render
    /// subscribes child-area renders), so a shared pool would self-deadlock on a nested slot
    /// acquire. This composes reactively instead — cold (the builder starts on Subscribe), with a
    /// cancellation token that trips when the subscription is disposed (RegisterForDisposal).
    /// </summary>
    internal static IObservable<T> FromViewBuilder<T>(Func<CancellationToken, Task<T>> builder) =>
        Observable.Create<T>(observer =>
        {
            var cts = new CancellationTokenSource();
            var inner = builder(cts.Token).ToObservable().Subscribe(observer);
            return new CompositeDisposable(inner, Disposable.Create(() =>
            {
                try { cts.Cancel(); } finally { cts.Dispose(); }
            }));
        });

    /// <summary>
    /// Pushes a progress control into the Areas collection at <paramref name="area"/>,
    /// replacing any prior progress indicator there.
    /// </summary>
    /// <param name="area">The area key where the progress control is rendered.</param>
    /// <param name="progress">The progress control to display.</param>
    public void UpdateProgress(string area, ProgressControl progress)
        => Stream.Update(state => Stream.ApplyChanges(
            new(state ?? new EntityStore(), [new(LayoutAreaReference.Areas, area, progress)], Stream.StreamId)),
            ex => logger.LogWarning(ex, "Cannot update progress for {Area}", area));

    /// <summary>
    /// Phase-aware loading progress for this layout area. Writes the EntityStore
    /// "data" collection's <see cref="ProgressDataId"/> item
    /// (<c>{ message, progress }</c>) — the same channel
    /// <see cref="BuildInitialization"/> seeds with "Building layout…" and
    /// <see cref="PushRenderResult"/> clears once content lands. Views push
    /// their own phase while assembling slow content:
    /// <c>host.UpdateProgress("Loading 2024 figures…", 40)</c>. Pure UI feedback —
    /// display only, never a watchdog; nothing reacts to it except the client's
    /// loading label.
    /// </summary>
    /// <param name="message">The phase label shown next to the spinner.</param>
    /// <param name="percent">Optional 0–100 completion hint.</param>
    public void UpdateProgress(string message, double? percent = null)
        => Stream.Update(current =>
            // Hub resolved through the presence accessor — see PushRenderResult (#3321 step 3).
            Stream.HubIfHeld() is not { } progressHub
                ? null
                : new ChangeItem<EntityStore>(
                    (current ?? new EntityStore()).Update(LayoutAreaReference.Data,
                        coll => coll.SetItem(ProgressDataId, new { message, progress = percent ?? 0 })),
                    Stream.StreamId,
                    progressHub.Version),
            // resolvedArea — see "Cannot apply render for" above.
            ex => logger.LogWarning(ex, "Cannot update loading progress for {Area}", resolvedArea));

    /// <summary>
    /// Writes the framework's own loading milestones through the
    /// <see cref="ProgressDataId"/> channel at the seams knowable from the
    /// layout host: the owning hub's data sources still running their initial
    /// load (virtual data sources / persistence hydration — the common "area
    /// stuck before its first render" cause on a freshly activated hub), then
    /// renderers wired and awaiting their first emission. Earlier phases (hub
    /// activation, NodeType assembly compile) happen before this stream exists
    /// and are surfaced client-side by <c>CompileProgressIndicator</c> and the
    /// navigation "Subscribing…" seed. Display only — the returned subscription
    /// merely stops the milestone writes on teardown; it never retries or
    /// resubscribes anything.
    /// </summary>
    private IDisposable WriteFrameworkMilestones(string areaLabel)
    {
        var dataContext = Workspace.DataContext;
        if (dataContext is { IsInitializing: true })
        {
            UpdateProgress($"Initializing data sources on {Hub.Address}...");
            // DataContext.Initialization is a display-grade completion signal
            // (emits once when every source's initial load settled, success or
            // faulted — failures surface through the data streams, not here).
            return dataContext.Initialization
                .Subscribe(_ => UpdateProgress($"Rendering {areaLabel}... awaiting first data"));
        }

        UpdateProgress($"Rendering {areaLabel}... awaiting first data");
        return System.Reactive.Disposables.Disposable.Empty;
    }

    internal EntityStoreAndUpdates RenderArea(RenderingContext context, ViewDefinition generator, EntityStore store)
    {
        var ret = DisposeExistingAreas(store, context);
        // Reactive: bridge the Task-producing ViewDefinition via FromViewBuilder
        // (no await in hub-reachable code, never Observable.FromAsync) and feed
        // UpdateArea once it resolves.
        RegisterForDisposal(context.Parent?.Area ?? context.Area,
            ScheduleRenderSubscribe(ReopenRefusedReads(
                    FromViewBuilder(ct => generator.Invoke(this, context, ct)), null, context.Area))
                // 🚨 NEVER ON THE MAIN HUB — subscribe off the owning hub's action block (this path is
                // reachable via UpdateArea on the hub turn), on the drainable Layout pool so teardown
                // joins it. See the ViewStream<T> overload above.
                .Subscribe(view => UpdateArea(context, view!), ex => FailRendering(ex, context.Area)));
        return ret;
    }
    internal EntityStoreAndUpdates RenderArea(
        RenderingContext context,
        IObservable<ViewDefinition> generator,
        EntityStore store)
    {
        // Reactive: for each emitted ViewDefinition, bridge its Task via
        // FromViewBuilder (no await in hub-reachable code, never Observable.FromAsync)
        // and feed UpdateArea. Switch() keeps only the latest definition's resolution
        // in flight.
        RegisterForDisposal(context.Area,
            ScheduleRenderSubscribe(ReopenRefusedReads(
                    generator
                        .Select(vd => FromViewBuilder(ct => vd.Invoke(this, context, ct)))
                        .Switch(), null, context.Area))
                // 🚨 NEVER ON THE MAIN HUB — subscribe off the owning hub's action block, on the
                // drainable Layout pool so teardown joins it. See above.
                .Subscribe(view => UpdateArea(context, view!), ex => FailRendering(ex, context.Area)));

        return DisposeExistingAreas(store, context);
    }


    /// <summary>
    /// Nested-area render of an observable control generator (container/dialog
    /// sub-areas). The synchronous part — clearing the area — is returned to the
    /// caller's <c>Render</c>; the live emissions feed <see cref="UpdateArea"/> on a
    /// subscription tied to the area's lifecycle. This path runs POST-init (the
    /// container control itself reached the client through the init subscription), so
    /// subscribing inline is safe — there is no init window to drop into. The TOP-LEVEL
    /// render path uses
    /// <see cref="RenderAreaObservable(RenderingContext, IObservable{object}, EntityStore)"/>
    /// instead, which routes emissions through the init subscription's SetCurrent.
    /// </summary>
    internal EntityStoreAndUpdates RenderArea(RenderingContext context, IObservable<object?> generator, EntityStore store)
    {
        // 🚨 Important: do NOT collapse the first emission into ret here — see
        // notes on the ViewStream<T> overload above. View functions seed
        // DataContext via `host.UpdateData(...)` which is queued through
        // Stream.Update; inlining the control into ret would let the client
        // see the control before the data Patch arrives, breaking any
        // UpdatePointer call that follows. The original queued-Patch flow
        // preserves data-before-control ordering.
        var ret = DisposeExistingAreas(store, context);
        RegisterForDisposal(
            context.Area,
            ScheduleRenderSubscribe(ReopenRefusedReads(generator.DistinctUntilChanged(), null, context.Area))
                // 🚨 NEVER ON THE MAIN HUB — subscribe off the owning hub's action block, on the
                // drainable Layout pool so teardown joins it. This container/dialog sub-area path is
                // reached from UpdateArea on the hub turn, so a nested generator that queries in-render
                // would otherwise wedge it. See the ViewStream<T> overload above and
                // Doc/Architecture/OrleansTaskScheduler.
                .Subscribe(
                    view => UpdateArea(context, view),
                    ex => FailRendering(ex, context.Area))
        );
        return ret;
    }

    internal ISynchronizationStream<EntityStore> GetStream()
    {
        return Stream;
    }

    /// <summary>
    /// Navigates to the specified URI by posting a NavigationRequest to the subscriber (portal).
    /// Safe to call from LayoutAreaHost context (click handlers, etc.)
    /// </summary>
    /// <param name="uri">The URI to navigate to.</param>
    /// <param name="forceLoad">Whether to force a full page reload.</param>
    /// <param name="replace">Whether to replace the current history entry instead of adding a new one.</param>
    public void NavigateTo(string uri, bool forceLoad = false, bool replace = false)
        => PostNavigation(new NavigationRequest(uri) { ForceLoad = forceLoad, Replace = replace });

    /// <summary>
    /// Opens the specified URI in the portal's side panel — the page the viewer is on stays where
    /// it is. This is the missing first link of a chain the framework already carries end to end:
    /// <see cref="NavigationRequest.Target"/> → the portal's handler → the navigation service's
    /// side-panel event → the layout opens the chat panel on the path. Use it wherever a click
    /// creates or references a thread the viewer should see BESIDE their work — an embedded
    /// exercise composer navigating the whole page to the thread it just opened loses the very
    /// page the exercise told the viewer to come back to.
    ///
    /// <para>A NEW method rather than an optional parameter on <see cref="NavigateTo"/>: adding a
    /// parameter replaces that method's signature, and module DLLs compiled against
    /// <c>NavigateTo(string, bool, bool)</c> would throw <c>MissingMethodException</c> at runtime
    /// — the image/module atomicity hazard.</para>
    /// </summary>
    /// <param name="uri">The URI to open in the side panel.</param>
    public void NavigateToSidePanel(string uri)
        => PostNavigation(new NavigationRequest(uri) { Target = "SidePanel" });

    /// <summary>
    /// <b>The viewer this render is FOR</b> — the area subscription's subscriber, normalized to its
    /// hosting address. For a browser tab that is the portal hub, <c>portal/{circuitId}</c>:
    /// <see cref="MeshWeaver.Messaging.AddressExtensions.CreatePortalAddress"/> is keyed on the
    /// circuit id, so there is exactly ONE of these per tab. Null when the area renders with no
    /// subscriber.
    ///
    /// <para>🚨 <b>This is the addressee for anything that means "this viewer, right now, in this
    /// window".</b> Everything above a mesh node is already per-tab — circuit, portal hub, and this
    /// subscription, which is keyed <c>(Subscriber, StreamId)</c> — and then a value is written into
    /// a node, where the isolation ends: a node is shared by every reader, including the same
    /// person's other tab. State whose honest answer to "what would this mean to my other tab?" is
    /// "not that" must therefore carry an addressee, and a consumer must act only on a signal
    /// addressed to IT. See <c>Doc/Architecture/PerTabSessionState</c>.</para>
    ///
    /// <para>Prefer <see cref="NavigateTo"/> / <see cref="NavigateToSidePanel"/> where a COMMAND is
    /// what you need: those already post to this address, so the addressing is the transport's and
    /// there is no shared field to clear or race. This property is for the cases that genuinely
    /// have to persist per-viewer state somewhere shared.</para>
    /// </summary>
    public Address? Viewer
    {
        get
        {
            var subscriber = Stream.Get<Address>(nameof(SubscribeRequest.Subscriber));
            return subscriber is null ? null : subscriber.Host ?? subscriber;
        }
    }

    private void PostNavigation(NavigationRequest request)
    {
        var subscriber = Viewer;
        if (subscriber == null)
        {
            logger.LogWarning("Cannot navigate: no subscriber address found for stream {StreamId}", Stream.StreamId);
            return;
        }

        // Same "no" as the branch above, for the other way this can fail: the stream that would
        // carry the navigation is gone. Naming it separately matters — "no subscriber" and "the
        // stream died" look identical from the page (nothing happens) and have opposite causes.
        if (Stream.TryGetHub() is not { } hub)
        {
            logger.LogWarning(
                "Cannot navigate to {Request}: stream {StreamId} is torn down.",
                request, Stream.StreamId);
            return;
        }

        hub.Post(request, o => o.WithTarget(subscriber));
    }

    /// <summary>The area a node falls back to when nothing declares a default. See <see cref="ResolveDefaultArea"/>.</summary>
    public const string ConventionalDefaultArea = "Overview";

    /// <summary>
    /// Resolves the default area name from <c>LayoutDefinition.DefaultArea</c>, else the
    /// conventional <see cref="ConventionalDefaultArea"/>, else the first visible area definition.
    ///
    /// <para>🚨 <b>The middle step exists because the last one is decided by HASH ORDER, and that
    /// is not a decision anybody makes.</b> <c>AreaDefinitions</c> is an
    /// <c>ImmutableDictionary</c>, whose <c>.Values</c> enumerate in hash-trie order, and
    /// <c>Order</c> is null on almost every area definition — so <c>OrderBy(l =&gt; l.Order ?? 0)</c>
    /// ties on 0 for all of them and the survivor is whichever KEY happened to hash first. That
    /// makes the default a property of the whole area-name SET: installing a plugin that adds one
    /// more area re-rolls it, on every node type, with nothing logged. Every layout in the tree
    /// that states a default states
    /// <c>Overview</c> (<c>MeshNodeLayoutAreas</c>, <c>MarkdownLayoutAreas</c>,
    /// <c>CodeLayoutAreas</c>, <c>NodeTypeLayoutAreas</c>, <c>ActivityLayoutAreas</c>,
    /// <c>CommentLayoutAreas</c>, …), so when a hub's composed definition carries no default the
    /// intended answer is Overview — and picking it explicitly is what stops a newly-installed
    /// plugin from silently becoming the landing page of every node on the mesh.</para>
    ///
    /// <para>Measured on memex 2026-09-08: <c>/Globex/</c> (a <c>Space</c>) resolved its default
    /// to <c>Workspace</c> — an area no layout on that hub registers — and rendered
    /// "Area not found", while <c>/Globex/Overview</c> rendered the full page. Nothing anywhere
    /// calls <c>WithDefaultArea("Workspace")</c>; the composed definition simply had no default and
    /// the order fallback picked a foreign area. A node whose own Overview renders perfectly must
    /// not land on another type's area because of registration order.</para>
    ///
    /// <para>The order fallback is KEPT as the last resort: a layout that genuinely registers no
    /// Overview (a single-area app view) still resolves to its only area rather than to nothing.</para>
    /// </summary>
    private string ResolveDefaultArea()
    {
        // Try to use the configured default area
        if (!string.IsNullOrEmpty(LayoutDefinition.DefaultArea))
            return LayoutDefinition.DefaultArea;

        var visible = LayoutDefinition.AreaDefinitions.Values
            .Where(l => l.IsVisible())
            .ToArray();

        // The convention, before order gets a vote.
        var conventional = visible.FirstOrDefault(
            l => string.Equals(l.Area, ConventionalDefaultArea, StringComparison.Ordinal));
        if (conventional is not null)
            return conventional.Area;

        // Last resort: the first visible area definition.
        var firstArea = visible
            .OrderBy(l => l.Order ?? 0)
            .FirstOrDefault();

        return firstArea?.Area ?? string.Empty;
    }
}
