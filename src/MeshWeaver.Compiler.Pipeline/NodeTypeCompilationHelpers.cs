using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MeshWeaver.Compiler;
namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Internal fire-and-forget message posted by <see cref="NodeTypeCompilationHelpers.InstallCompileWatcher"/>
/// when it observes a Pending → Compiling transition request on the NodeType's
/// own MeshNode. The handler (<see cref="NodeTypeCompilationHelpers.HandleDispatchCompile"/>)
/// runs on the per-NodeType hub's ActionBlock — that is the single-threaded
/// dispatcher that owns "drive a compile for this NodeType." Routing the
/// dispatch through a message instead of executing in the watcher's Subscribe
/// callback eliminates the cross-scheduler deadlock where the callback fired on
/// the workspace emission thread and synchronously waited on a GetQuery
/// cold-cache (Acme layout-area-render hang, 2026-05-24).
/// </summary>
/// <param name="PendingNode">Snapshot of the NodeType MeshNode at the moment
/// CompilationStatus = Pending was observed. <see cref="NodeTypeCompilationHelpers.RunCompile"/>
/// compiles from this snapshot so it reads the trigger-time state (ReleaseNotes
/// etc.) without re-fetching through the mesh-hub-cached remote stream.</param>
[InfrastructureOnly]
public record DispatchCompileTrigger(MeshNode PendingNode);

/// <summary>
/// Re-establish backoff for a watcher whose query provider stalled (#5344). After a
/// <c>QueryProviderStalledException</c> the watcher is re-subscribed with a bounded, growing delay
/// plus jitter instead of straight away, so a stalled watcher does not go back into the same
/// saturated pg-read queue every 16 s. Only an UNBROKEN run of stalls adds delay: the count resets on
/// any other outcome of an attempt — the first element it delivers, a fault that is not a stall, or a
/// completion — so a non-stall fault never pays an earlier stall's delay (the re-establish primitive
/// keeps its own schedule). One instance per watcher install.
/// </summary>
public sealed class SourcesWatcherStallBackoff
{
    /// <summary>First extra delay after a stall, before jitter.</summary>
    public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound of the extra delay, before jitter.</summary>
    public static readonly TimeSpan DefaultCap = TimeSpan.FromSeconds(120);

    private readonly TimeSpan baseDelay;
    private readonly TimeSpan cap;
    private readonly Func<double> nextRandom;
    private readonly Func<Exception, bool> isStall;
    private readonly System.Reactive.Concurrency.IScheduler scheduler;
    private int consecutiveStalls;

    /// <summary>Creates the backoff. Every argument has a production default; they exist so a test can pin them.</summary>
    public SourcesWatcherStallBackoff(
        TimeSpan? baseDelay = null,
        TimeSpan? cap = null,
        Func<double>? nextRandom = null,
        Func<Exception, bool>? isStall = null,
        System.Reactive.Concurrency.IScheduler? scheduler = null)
    {
        this.baseDelay = baseDelay ?? DefaultBaseDelay;
        this.cap = cap ?? DefaultCap;
        this.nextRandom = nextRandom ?? (() => Random.Shared.NextDouble());
        this.isStall = isStall ?? (e => IsQueryStall(e));
        this.scheduler = scheduler ?? System.Reactive.Concurrency.DefaultScheduler.Instance;
    }

    /// <summary>Stalls seen since the last element was delivered.</summary>
    public int ConsecutiveStalls => Volatile.Read(ref consecutiveStalls);

    /// <summary>
    /// True when the exception, or any exception it wraps, is a query-provider stall. Walks the
    /// <see cref="Exception.InnerException"/> chain AND every member of an
    /// <see cref="AggregateException"/> — whose <see cref="Exception.InnerException"/> is only its
    /// first member — so a stall surfacing beside other faults is still recognised.
    /// </summary>
    public static bool IsQueryStall(Exception ex) => ex switch
    {
        QueryProviderStalledException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsQueryStall),
        { InnerException: { } inner } => IsQueryStall(inner),
        _ => false,
    };

    /// <summary>The extra delay before the next attempt: zero while no stall is outstanding.</summary>
    public TimeSpan NextDelay()
    {
        var stalls = ConsecutiveStalls;
        if (stalls <= 0)
            return TimeSpan.Zero;
        var ceilingTicks = Math.Min(cap.Ticks, (long)(baseDelay.Ticks * Math.Pow(2, Math.Min(stalls - 1, 20))));
        var jitter = Math.Clamp(nextRandom(), 0d, 1d);
        // Equal jitter: between half the ceiling and the ceiling.
        return TimeSpan.FromTicks((long)(ceilingTicks * (0.5 + 0.5 * jitter)));
    }

    /// <summary>Records one more stall.</summary>
    public void OnStall() => Interlocked.Increment(ref consecutiveStalls);

    /// <summary>Records a delivered element: the watcher is healthy again.</summary>
    public void OnDelivered() => Interlocked.Exchange(ref consecutiveStalls, 0);

    /// <summary>Records an attempt that ended without a stall (another fault, or a completion): the
    /// run of stalls is broken, so the next attempt pays no stall delay.</summary>
    public void OnNotStalled() => Interlocked.Exchange(ref consecutiveStalls, 0);

    /// <summary>
    /// Wraps ONE subscription attempt of the watcher's stream: waits <see cref="NextDelay"/> first,
    /// then subscribes; counts a stall fault and resets on a delivered element, a non-stall fault or a
    /// completion.
    /// </summary>
    public IObservable<T> Apply<T>(IObservable<T> source)
        => Observable.Defer(() =>
        {
            var delay = NextDelay();
            var attempt = delay > TimeSpan.Zero
                ? Observable.Timer(delay, scheduler).SelectMany(_ => source)
                : source;
            return attempt.Do(
                _ => OnDelivered(),
                ex =>
                {
                    if (isStall(ex))
                        OnStall();
                    else
                        OnNotStalled();
                },
                OnNotStalled);
        });
}

/// <summary>Operator form of <see cref="SourcesWatcherStallBackoff.Apply{T}"/>.</summary>
public static class SourcesWatcherStallBackoffExtensions
{
    /// <summary>Applies the stall backoff to one subscription attempt of a watcher stream.</summary>
    public static IObservable<T> WithStallBackoff<T>(this IObservable<T> source, SourcesWatcherStallBackoff backoff)
        => backoff.Apply(source);
}

/// <summary>
/// Static helpers for NodeType compilation, owned by the per-NodeType hub
/// (the actor that "is" the NodeType). The hub is at <c>Address(nodeTypePath)</c>;
/// its own <see cref="MeshNode"/> carries every property the compile needs
/// (<c>NodeTypeDefinition.CompilationStatus</c>, <c>CompilationError</c>,
/// <c>AssemblyLocation</c>, …) and the result of every compile is written
/// back to that same MeshNode. The NodeType is its own boss
/// (see <c>Doc/Architecture/SyncedMeshNodeQueries.md</c> +
/// <c>feedback_dirty_flag_on_owner</c>).
///
/// <para>This file exists so the auto-watcher and the on-demand
/// <c>CreateReleaseRequest</c> handler share one body (<see cref="RunCompile"/>)
/// and so the soon-to-be-deleted <c>NodeTypeService</c> stops being the home
/// of compilation logic.</para>
///
/// <para>Reactive end-to-end — no <c>await</c>, no <c>.ToTask()</c> at this
/// layer; the only Task is buried inside
/// <see cref="IMeshNodeCompilationService.CompileAndGetConfigurations"/>, which
/// offloads the Roslyn invocation to the ThreadPool under a wall-clock bound
/// (<c>BoundLeg(ct =&gt; OnThreadPool(...))</c>). <b>Not</b> <c>Observable.FromAsync</c>,
/// which is forbidden outside <c>IoPool</c> — it would run the whole synchronous
/// Roslyn Emit on the subscribing hub's action block.</para>
/// </summary>
internal static class NodeTypeCompilationHelpers
{
    /// <summary>
    /// Subscribes to the per-NodeType hub's own MeshNode stream and auto-fires
    /// <see cref="RunCompile"/> whenever <see cref="NodeTypeDefinition.CompilationStatus"/>
    /// flips to <see cref="CompilationStatus.Pending"/>. Wired from the per-NodeType
    /// hub's <c>WithInitialization</c> hook (<c>SubscribeToOwnDeletion</c>) so the
    /// watcher's lifetime matches the hub's.
    ///
    /// <para>Trigger model: callers that previously called
    /// <c>NodeTypeService.InvalidateCache(path)</c> or <c>GetAssemblyPath(path)</c>
    /// (which lazily compiled) now write <c>CompilationStatus = Pending</c> to the
    /// NodeType MeshNode via <c>workspace.GetMeshNodeStream(path).Update(...)</c>.
    /// The watcher sees the flip and runs the compile; the result lands on the
    /// MeshNode and every subscriber sees it through synced-query fan-out.</para>
    /// </summary>
    private static int _watcherInstallCount;

    /// <summary>
    /// How long the on-demand adoption attempt (#1782 gap 4) may take before the compile
    /// proceeds anyway. Matches the git-sync push path's budget: the sources it reads are the
    /// same image directory and CI-published root, so the cost profile is the same.
    /// </summary>
    internal static readonly TimeSpan OnDemandAdoptionBudget = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long to wait for an adoption's write-back to actually land on the node before
    /// treating the reported adoption as not having happened. Short on purpose: this is a
    /// confirmation of a write that has already been made, not a wait for work.
    /// </summary>
    private static readonly TimeSpan AdoptionStampBudget = TimeSpan.FromSeconds(5);

    public static IDisposable InstallCompileWatcher(
        IMessageHub hub,
        IWorkspace workspace,
        IMeshNodeCompilationService compilationService)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.CompileWatcher");
        var accessService = hub.ServiceProvider.GetService<MeshWeaver.Messaging.AccessService>();
        // 🅿️ Park registry — the parked short-circuit below refuses to dispatch Roslyn for a
        // NodeType whose compile already terminally failed, so a broken type can never drive
        // the recompile storm that saturates this hub's single-threaded action block.
        var parkRegistry = hub.ServiceProvider.GetService<NodeTypeCompileParkRegistry>();
        // The adoption interlock (#1763) — absent on a host that never composed AddGraph's
        // registry, in which case the kickoff behaves exactly as it did before.
        var adoptionRegistry = hub.ServiceProvider.GetService<NodeTypeAdoptionRegistry>();
        // On-demand adoption attempts (#1782 gap 4) are started from INSIDE the watcher's
        // callback, so they are not part of any pipeline the returned disposable already covers.
        // Each is bounded and self-completing, but an untracked subscription still roots the hub
        // for the length of its timeout after disposal — so they are tracked here and removed on
        // completion, which keeps the composite from growing one entry per compile miss.
        var onDemandAdoptionSubs = new CompositeDisposable();
        // The live build guards (#1664 step 11, #1707 slice 2) — the per-type dependency-record
        // resolver plus the legacy installed-module fingerprint — join HasUsableBuild /
        // HasStaleFrameworkBuild below so a module-only update re-drives the compile the same
        // way a framework redeploy does, scoped to actual dependents once a record is stamped.
        var guards = GuardsOf(hub);

        var installSeq = System.Threading.Interlocked.Increment(ref _watcherInstallCount);
        logger?.LogDebug(
            "Compile watcher: install#{Seq} on {HubPath}",
            installSeq, hub.Address.Path);

        // No in-memory single-flight flag. CompilationStatus on the
        // NodeTypeDefinition IS the lock: the watcher atomically transitions
        // Pending → Compiling inside the Update lambda and dispatches the
        // activity only when WE were the one that made the transition. Every
        // Pending-flipper (the kickoff below, the CreateReleaseRequest handler
        // in MeshDataSource.DispatchPendingFlip) is status-guarded so two
        // independent requests can't both result in Pending while a compile is
        // already requested or running.

        // Eager kickoff on hub activation: when the per-NodeType hub starts and
        // its own NodeTypeDefinition is NOT backed by a usable compiled
        // assembly, flip CompilationStatus = Pending on its OWN stream so the
        // watcher below fires Roslyn immediately. This is a LOCAL UpdateOwn —
        // it lands on the hub's own MeshNode, which the watcher (same hub)
        // observes.
        //
        // 🚨 Verify-before-skip — the kickoff must NOT trust a bare
        // CompilationStatus == Ok. CompilationStatus + AssemblyLocation are
        // runtime state, but they are persisted into the NodeType's own
        // MeshNode JSON. A stale Ok therefore survives across process
        // boundaries: it can be baked into seed/sample data by a previous run
        // (the test-seed-pollution class of bug), or it can point at a temp /
        // .mesh-cache assembly that has since been cleaned up. Trusting it
        // strands the NodeType — the kickoff skips, no recompile runs, and
        // every instance hub falls back to the default config (no
        // MeshNodeReference reducer, so every subscribe is refused with "has no
        // reducer from MeshNodeReference to MeshNode"). The ONLY safe skip condition
        // is "Ok AND the compiled assembly still exists on disk"
        // (<see cref="HasUsableBuild"/>); everything else — null / Unknown /
        // Compiling (interrupted) / Error / Ok-but-assembly-gone — recompiles.
        //
        // 🚨 Kickoff deleted 2026-05-21. Previously this block subscribed to the
        // NodeType's own MeshNode stream and, on its FIRST emission, flipped
        // CompilationStatus = Pending whenever HasUsableBuild was false — i.e.
        // every grain activation against a never-compiled / freshly-deployed
        // dynamic NodeType auto-triggered a recompile. Prod 2026-05-21 trace:
        //   "AccessControlPipeline: Access denied: user 'sync/...' lacks
        //    Create permission on 'Systemorph/EventCalendar'"
        //   "Compile watcher: activity start emitted EMPTY for
        //    Systemorph/EventCalendar — running compile inline (deadlock-
        //    fallback)"
        // The activation fan-out (synced queries, NodeType enrichment,
        // background grain hydration) carried whichever AccessContext happened
        // to be on the inbound delivery — typically NOT a user with Create on
        // the partition. The kickoff therefore drove an endless "try to create
        // activity → denied → inline fallback → next activation reruns" loop
        // visible in Loki as a steady stream of "lacks Create" denials.
        //
        // Compile is now an EXPLICITLY user-triggered operation:
        //   - User clicks the Compile button in NodeType's Overview panel
        //     (NodeTypeLayoutAreas.BuildCompileStatusPanel) → the click flips
        //     RequestedReleaseAt on the NodeType's own stream.
        //   - InstallReleaseRequestWatcher observes the flip → promotes it to
        //     CompilationStatus = Pending under the USER's AccessContext.
        //   - The watcher block below picks up Pending and dispatches the
        //     activity through NodeTypeCompilationActivity.Start — the
        //     activity CreateNode runs with the user's identity, so
        //     AccessControl rejects without Edit (intended) or accepts and
        //     produces a Release attributed to the user.
        // The IsDirty computed property on NodeTypeDefinition stays as
        // informational state — UI uses it to enable the Compile button, and a
        // healthy (never-parked) type does NOT auto-fire a recompile on a source
        // edit. The one exception: a PARKED (terminally-failed) type whose source
        // then changes IS auto-retried — InstallSourcesWatcher un-parks and flips
        // Pending so a redeploy/edit that fixes the break heals without a manual
        // Compile ("retry only if the sources changed"). Doc: AccessContextPropagation.md.
        var ownStream = workspace.GetMeshNodeStream();

        var hubPath = hub.Address.Path;
        // Single-flight is STATUS-BASED, not an in-memory flag. The watcher posts a
        // DispatchCompileTrigger on every transition INTO Pending; HandleDispatchCompile
        // then atomically transitions Pending → Compiling inside the per-NodeType hub's
        // serialized ActionBlock Update (`if Status != Pending return curr`), so only the
        // FIRST trigger of a burst starts an activity — every later one no-ops.
        //
        // `DistinctUntilChanged(status)` coalesces duplicate Pending emissions at the
        // Subscribe layer so we don't flood the inbox; it fires once per Pending
        // transition. The previous in-memory `dispatchInFlight` flag + a `resetSub` that
        // cleared it on a settled emission was FRAGILE: when a terminal state (Error/Ok)
        // was written cross-hub by the activity handler and didn't re-emit on this OWN
        // stream as a status the reset filter recognised, the flag stuck at 1 and the
        // NEXT Pending was coalesced away → the NodeType wedged at Compiling on the
        // SECOND compile (CodeEditRecompileTest.FailedCompile / recompile). Status-based
        // single-flight has no such latch.
        //
        // 🚨 The watcher does NOTHING but post to the OWN hub — no Update / activity
        // start / GetQuery wait inside the Subscribe callback (those can deadlock when
        // the callback fires on the workspace emission thread that coincides with the
        // ActionBlock). HandleDispatchCompile owns all the work on the hub's ActionBlock.
        // #891: subscribed through SubscribeWithReEstablish — the old bare log-and-die OnError
        // left the compile control plane permanently dead (no Pending flip ever dispatched
        // again) while the hub kept running. Transient stream faults re-establish; poisoned
        // own content (undeserializable NodeTypeDefinition) parks the type — the visible,
        // bounded sink — and stops instead of looping on the replayed emission.

        // 🚨 #10356 — A BUILD THAT ARRIVED ENDS THE PARK. An adoption writes the record Ok, but the park
        // is this process's memory: left behind, the short-circuit below answers the type's next Pending
        // with the old refusal and turns a served type back into an error page. Read on the owner, where
        // the park was made, so an adoption another replica ran lifts it here too, and inside the
        // watcher's own stream, so it is done before any later Pending is judged.
        void LiftParkOfAServedType(MeshNode? node)
        {
            if (parkRegistry?.IsParked(hubPath) != true
                || node?.Content is not NodeTypeDefinition { CompilationStatus: CompilationStatus.Ok } served
                || !HasUsableBuild(node, served, guards))
                return;
            parkRegistry.Unpark(hubPath);
            logger?.LogInformation(
                "Compile watcher: {HubPath} has a usable build again — its park is lifted (#10356).", hubPath);
        }

        var watcherSub = ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub,
            () => ownStream
            .Where(node => node?.Content is NodeTypeDefinition)
            .Do(LiftParkOfAServedType)
            .DistinctUntilChanged(node => ((NodeTypeDefinition)node!.Content!).CompilationStatus)
            .Where(node =>
            {
                var def = (NodeTypeDefinition)node!.Content!;
                // Truly-static NodeTypes (HubConfiguration delegate set AND no source
                // code) ship their assembly with the framework — nothing to compile even
                // if something flips them Pending. A dynamic NodeType whose source string
                // compiled into a delegate still needs a real assembly emit, so allow
                // Pending through when source exists.
                return def.CompilationStatus == CompilationStatus.Pending
                    && !(node.HubConfiguration is not null
                        && string.IsNullOrWhiteSpace(def.Configuration)
                        && string.IsNullOrWhiteSpace(def.HubConfiguration)
                        && (def.Sources is null || def.Sources.Count == 0));
            }),
                pendingNode =>
                {
                    // Set by the on-demand adoption pass below when a bundle entry for THIS type
                    // was found on this mesh's framework identity — adopted or not. Read once, in
                    // DispatchOrPark, to tell "the bake is here and was refused" from "the bake has
                    // not landed" (MeshWeaver#3583). Written from the seeder's pool threads.
                    var offered = 0;
                    // MeshWeaver#9793: how often this Pending went back through the gate after a covered
                    // settle found the type NOT covered (bounded, see NextStepAfterCoveredSettle).
                    var coveredRejudges = 0;
                    void OnOffered(string path)
                    {
                        if (string.Equals(path, hubPath, StringComparison.OrdinalIgnoreCase))
                            Interlocked.Exchange(ref offered, 1);
                    }
                    // #6930 / #7015 — set when the adoption pass did NOT ask every bundle (an unreadable
                    // bundle or source, a timeout, a fault): "no offer witnessed" then means UNKNOWN
                    // membership, never "authored". Read once, in DispatchOrPark.
                    // The cause goes to instance telemetry, the reason only to the log and the page (#9037).
                    IncompleteDiscovery? incompleteDiscovery = null;
                    void OnIncomplete(string reason) => DiscoveryIncomplete(CompileRefusalReport.BundlesNotAllRead, reason);
                    void DiscoveryIncomplete(string cause, string reason) =>
                        Interlocked.CompareExchange(ref incompleteDiscovery, new(cause, reason), null);

                    // 🅿️ PARKED short-circuit. A prior compile of this NodeType reached a
                    // terminal failed state, so we do NOT re-run Roslyn — that is the
                    // containment that turns a broken type from a portal-wide recompile storm
                    // (every Pending flip = a fresh Roslyn pass on the action block) into a
                    // single, bounded, visible failure. Every DELIBERATE retry (a release
                    // request — the UI Compile button, the MCP compile/recycle tools) goes
                    // through InstallReleaseRequestWatcher, which un-parks BEFORE promoting to
                    // Pending — so this guard never blocks a legitimate retry, only a stray
                    // re-trigger (a persisted-Compiling recovery kickoff, a legacy direct flip).
                    // 🅿️ Wedge-close: a Pending flip we refuse to dispatch was already WRITTEN to
                    // the node. Without a settle write-back the type would sit at Pending forever —
                    // every settle-waiter (get_diagnostics' / the compile tool's Where(Ok|Error),
                    // WaitForLatestRelease) hangs to its timeout and the stray trigger never
                    // reaches a sink. Re-settle Pending → Error with the given reason so the
                    // trigger is answered (bounded, no Roslyn). Same fire-and-forget UpdateOwn
                    // shape as the kickoffs below; System scope because re-settling framework
                    // state is infrastructure, not a user write.
                    // 🚨 #2264: the TWO call sites of this local function need DIFFERENT
                    // FailedBuildInputs treatment, so `formedUnderLiveInputs` is not decoration —
                    // see ApplyGateSettle's doc for why.
                    // #7355 — `reasonText` is the reason's keyed form; it is stamped beside the English
                    // (BuildDeliveryHold.StampErrorText) so the page renders it in the viewer's language.
                    void SettleAsError(string? reason, bool formedUnderLiveInputs,
                        System.Collections.Immutable.ImmutableList<KeyedText>? reasonText = null,
                        bool awaitsBundle = false)
                        => SettlePending(parkedDef => BuildDeliveryHold.StampErrorText(ApplyGateSettle(
                            parkedDef, reason, formedUnderLiveInputs, guards.ModulesHash, awaitsBundle), reason, reasonText));

                    // 🚨 #3583 — A DELIVERY gate (no bundle for this identity, or a declined one)
                    // on a type that still names a usable build does NOT park it as an Error: the
                    // last build keeps serving, marked StaleAdopted, and a person is told once. A
                    // refused (MAJOR-bump) build settles Unavailable with the incompatible notice.
                    // Only a type with NOTHING to serve takes the Error park below — that one is
                    // honest. The registry is not parked for a hold: no Roslyn ran, there is no
                    // storm to contain, and the next Pending flip is exactly the re-check that
                    // lifts the hold once a bundle lands.
                    bool SettleAsHold(NodeTypeDefinition pendingDefinition, string reason,
                        System.Collections.Immutable.ImmutableList<KeyedText>? reasonText)
                    {
                        var usable = HasUsableBuild(pendingNode!, pendingDefinition, guards);
                        // Memex#668 — the mesh's stale-adoption bound decides whether the last
                        // build may keep serving at all.
                        var staleBound = StaleAdoptionBound.MaxMinorVersionsBehind(
                            hub.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>());
                        if (BuildDeliveryHold.Settle(pendingDefinition, usable, reason, staleBound) is not { } settled)
                            return false;
                        if (settled.BuildProvenance is BuildProvenance.AdoptionRefused
                            && StaleAdoptionBound.Exceeds(
                                settled.AdoptedModuleVersion, settled.CurrentModuleVersion, staleBound))
                            // Memex#668 — a refusal ON THE BOUND is said at Error at every
                            // enforcement site (this gate, the adoption stamp, the seeder), with
                            // both versions, the distance and the configured bound — ONCE per
                            // hold: a record that already carries this very refusal is re-said at
                            // Information (BuildDeliveryHold.IsUnchangedHold).
                            logger?.Log(
                                BuildDeliveryHold.IsUnchangedHold(pendingDefinition, settled)
                                    ? LogLevel.Information
                                    : LogLevel.Error,
                                "Compile watcher: {HubPath} is held by delivery (#3583) — its adopted build is "
                                + "TOO FAR BEHIND its source ({AdoptedVersion} over {CurrentVersion}: {Distance}, "
                                + "past the stale-adoption {Bound}) and is not run (Memex#668); awaiting a build "
                                + "of the current source. {Reason}",
                                hubPath,
                                ModuleVersionCompatibility.Display(settled.AdoptedModuleVersion),
                                ModuleVersionCompatibility.Display(settled.CurrentModuleVersion),
                                StaleAdoptionBound.DescribeDistance(settled.AdoptedModuleVersion, settled.CurrentModuleVersion),
                                StaleAdoptionBound.DescribeBound(staleBound),
                                reason);
                        else
                            logger?.LogWarning(
                                "Compile watcher: {HubPath} is held by delivery (#3583) — {Outcome}. {Reason}",
                                hubPath,
                                settled.BuildProvenance is BuildProvenance.AdoptionRefused
                                    ? "its adopted build is INCOMPATIBLE (module MAJOR moved) and is not run; awaiting a bundle"
                                    : $"its last build keeps serving over source that moved ahead ({ModuleVersionCompatibility.Display(settled.AdoptedModuleVersion)} over {ModuleVersionCompatibility.Display(settled.CurrentModuleVersion)}: {StaleAdoptionBound.DescribeDistance(settled.AdoptedModuleVersion, settled.CurrentModuleVersion)}, {StaleAdoptionBound.DescribeBound(staleBound)}); awaiting a bundle",
                                reason);
                        SettlePending(parkedDef =>
                        {
                            var held = BuildDeliveryHold.Settle(
                                parkedDef, HasUsableBuild(pendingNode!, parkedDef, guards), reason, staleBound);
                            if (held is null)
                                return BuildDeliveryHold.StampErrorText(
                                    ApplyGateSettle(parkedDef, reason, true, guards.ModulesHash, awaitsBundle: true), reason, reasonText, staleBound);
                            if (BuildDeliveryHold.EventOf(parkedDef, held, staleBound) is { } evt)
                                BuildDeliveryHold.Notify(hub, hubPath, held, evt, logger, staleBound);
                            return BuildDeliveryHold.StampErrorText(held, reason, reasonText, staleBound);
                        });
                        return true;
                    }

                    // 🚨 #6930 / #7015 review — the UNKNOWN-membership hold keeps the record's own
                    // provenance (BuildDeliveryHold.SettleUnknownMembership): a delivery provenance
                    // would itself read as "module content" to IsModuleContent and outlive the
                    // incomplete discovery that caused the hold, so the authored source would never
                    // compile again. Nothing to serve → false, and the caller parks named.
                    bool SettleAsUnknownMembershipHold(NodeTypeDefinition pendingDefinition, string reason,
                        System.Collections.Immutable.ImmutableList<KeyedText>? reasonText)
                    {
                        if (BuildDeliveryHold.SettleUnknownMembership(
                                pendingDefinition, HasUsableBuild(pendingNode!, pendingDefinition, guards), reason)
                            is null)
                            return false;
                        logger?.LogWarning(
                            "Compile watcher: {HubPath} is of unknown module membership (or declares a module "
                            + "version with no install record, #7336) — its last build keeps serving and its "
                            + "provenance is kept, so the next release decides afresh. {Reason}",
                            hubPath, reason);
                        SettlePending(parkedDef => BuildDeliveryHold.StampErrorText(
                            BuildDeliveryHold.SettleUnknownMembership(
                                parkedDef, HasUsableBuild(pendingNode!, parkedDef, guards), reason)
                            ?? ApplyGateSettle(parkedDef, reason, true, guards.ModulesHash, awaitsBundle: true), reason, reasonText));
                        return true;
                    }

                    void SettlePending(Func<NodeTypeDefinition, NodeTypeDefinition> settle)
                    {
                        using (accessService?.ImpersonateAsSystem())
                            workspace.GetMeshNodeStream().Update(curr =>
                            {
                                var parkedDef = curr.ContentAs<NodeTypeDefinition>(
                                    hub.JsonSerializerOptions, logger);
                                if (parkedDef is null) return curr;
                                // Only re-settle the stray Pending — never clobber a state a
                                // genuine (un-parked) compile has already moved past it.
                                if (parkedDef.CompilationStatus != CompilationStatus.Pending)
                                    return curr;
                                return curr with { Content = settle(parkedDef) };
                            }).Subscribe(
                                _ => { },
                                ex => logger?.LogWarning(ex,
                                    "Compile watcher: failed to re-settle parked {HubPath} from Pending",
                                    hubPath));
                    }

                    if (parkRegistry?.IsParked(hubPath) == true)
                    {
                        // 🅿️ …unless THIS Pending flip is the one sanctioned automatic retry
                        // (#2260). The failed-verdict re-drive used to un-park so its flip would
                        // not be swallowed here — which left the type un-parked for the whole
                        // round-trip until a second failure re-parked it, and un-parked FOREVER
                        // whenever the re-drive's own re-check then declined to flip. It now asks
                        // for a one-shot ADMISSION instead, so the park never moves and the
                        // containment guarantee ("parked ⇒ no later trigger can storm") holds at
                        // every instant. Consuming the admission is what lets this single flip
                        // through; every other trigger still takes the short-circuit below.
                        if (parkRegistry.TryConsumeRetryAdmission(hubPath))
                        {
                            logger?.LogDebug(
                                "Compile watcher: {HubPath} is PARKED but this Pending flip carries the "
                                + "sanctioned one-shot retry admission — letting it through WITHOUT "
                                + "un-parking (the park holds for every other trigger).", hubPath);
                        }
                        else
                        {
                            logger?.LogDebug(
                                "Compile watcher: {HubPath} is PARKED (terminal compile failure) — " +
                                "skipping recompile, serving cached error", hubPath);
                            // The verdict being RE-SERVED is the ORIGINAL failure's, formed under
                            // ITS inputs — stamping the live ones here would mask a genuine input
                            // change since that failure and defeat #1793's whole recovery path.
                            SettleAsError(parkRegistry.GetParkedError(hubPath), formedUnderLiveInputs: false);
                            return;
                        }
                    }

                    // 🚨 #1782 gap 4 — ADOPTION MUST BE REACHABLE AT ANY TIME.
                    //
                    // Until now a prebuilt assembly could only arrive at two moments: boot
                    // default-install, and an install / git-sync push. EVERY other route into a
                    // compile — a first access, a release request, a self-heal kick, a
                    // framework-stale rebuild — went straight to Roslyn (or, under
                    // RequirePrebuilt, straight to a park) without ever asking the deployment's
                    // bundle sources whether the assembly already existed. That was survivable
                    // while every instance pre-baked at boot; with instance-level pre-bake gone
                    // in favour of lazy compile-on-access (#1746) it made the fetch path
                    // unreachable at exactly the moment it became the PRIMARY way assemblies
                    // arrive.
                    //
                    // Every route into a compile converges on this handler, so this is the one
                    // place that makes adoption universal rather than adding a fourth special
                    // case: give the bundle sources one bounded chance HERE, before the
                    // adopt-only gate turns a miss into a park and before any Roslyn pass.
                    //
                    // Bounded and never fatal, exactly like the install and push paths: a host
                    // with no consumer registered, a source that times out, and a source that
                    // faults all fall through to the behaviour that existed before — "the
                    // release pipeline compiles, as it would have anyway".
                    var prebuiltConsumer = hub.ServiceProvider.GetService<IPrebuiltAssemblyConsumer>();
                    // A CLOSED type set adopts no database NodeType either — not only "compiles
                    // none": straight to the park below, before any bundle is asked.
                    if (prebuiltConsumer is null || hub.ServiceProvider.IsClosedTypeSet())
                    {
                        DispatchOrPark();
                        return;
                    }

                    // 🚨 #2818 — A FORCE MEANS "BUILD THE LIVE SOURCE", NOT "SERVE ME WHATEVER A
                    // BUNDLE STILL RESOLVES". InstallReleaseRequestWatcher honours
                    // RequestedReleaseForce (it bypasses its "already satisfied" short-circuit) and
                    // flips the type Pending — but the flip lands HERE, and until now this branch
                    // asked the bundle sources again regardless. On any mesh whose bundle still
                    // resolved, a force therefore re-adopted the very bytes the operator was trying
                    // to replace and settled "without a Roslyn pass"; it worked only where
                    // SeedForTypes MISSED, i.e. exactly where nobody needed it. That is how the
                    // stale prebuilt in #2813 could not be forced off a node whose live source was
                    // already fixed. The flag survives the Pending flip (the dispatch commit keeps
                    // it) and is consumed by the terminal stamp of the compile it dispatches —
                    // ApplyCompileSuccess / ApplyCompileFailure / ApplyGateSettle — so a stale force
                    // can never suppress adoption for a later, unforced trigger.
                    //
                    // 🚨 #6930 / #7015 review — …but ONLY where a live-source build is legal. On a
                    // partition that tracks no source the untracked-module gate refuses exactly that
                    // build, force or not, and the adoption pass is the gate's ONLY source of the
                    // bundle-offer witness: skipping it read a type a bundle NAMES (declined, never
                    // adopted, no provenance on the record) as authored content and compiled it.
                    // So a force skips adoption only on a TRACKED partition; on an untracked one it
                    // runs the same pass an unforced flip runs, and the gate decides. The question is
                    // read the gate's way: an unreadable answer reads TRACKED (the force is honoured).
                    if (pendingNode!.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions, logger)
                        is { RequestedReleaseForce: true })
                    {
                        var forced = new SingleAssignmentDisposable();
                        onDemandAdoptionSubs.Add(forced);
                        forced.Disposable = PartitionTracksSources(hub, hubPath)
                            .Timeout(OnDemandAdoptionBudget)
                            .Catch<bool, Exception>(_ => Observable.Return(true))
                            .DefaultIfEmpty(true)
                            .Finally(() => onDemandAdoptionSubs.Remove(forced))
                            .Subscribe(tracked =>
                            {
                                if (!tracked)
                                {
                                    logger?.LogInformation(
                                        "Compile watcher: {HubPath} was flipped Pending by a FORCED release, "
                                        + "but its partition tracks no source, so a live-source build is "
                                        + "refused here anyway — running the on-demand adoption pass for the "
                                        + "untracked-module gate's offer witness (MeshWeaver#6930).",
                                        hubPath);
                                    AdoptThenDispatch();
                                    return;
                                }
                                logger?.LogInformation(
                                    "Compile watcher: {HubPath} was flipped Pending by a FORCED release — "
                                    + "skipping on-demand prebuilt adoption and compiling the live source.",
                                    hubPath);
                                DispatchOrPark();
                            },
                            ex =>
                            {
                                // One-shot. The chain above already folds a fault or a timeout of
                                // the tracking question into TRACKED; this arm catches anything that
                                // still escapes, and reads it the same way — the force is honoured.
                                logger?.LogWarning(ex,
                                    "Compile watcher: whether {HubPath}'s partition tracks a source could "
                                    + "not be read for a FORCED release — honouring the force.", hubPath);
                                DispatchOrPark();
                            });
                        return;
                    }

                    AdoptThenDispatch();
                    return;

                    void AdoptThenDispatch()
                    {
                        var attempt = new SingleAssignmentDisposable();
                        onDemandAdoptionSubs.Add(attempt);
                        attempt.Disposable = prebuiltConsumer.SeedForTypes([hubPath], OnOffered, OnIncomplete)
                            .Take(1)
                            .Timeout(OnDemandAdoptionBudget)
                            .Catch<int, Exception>(ex =>
                            {
                                // The PASS did not complete — its offer witness is partial (#7015).
                                DiscoveryIncomplete(ex is TimeoutException
                                    ? CompileRefusalReport.BundleSearchTimedOut
                                    : CompileRefusalReport.BundleSearchFaulted, ex is TimeoutException
                                    ? $"the adoption pass did not complete within {OnDemandAdoptionBudget.TotalSeconds}s"
                                    : $"the adoption pass faulted: {ex.Message}");
                                logger?.LogWarning(ex,
                                    "Compile watcher: on-demand prebuilt adoption for {HubPath} failed — "
                                    + "deciding without it.", hubPath);
                                return Observable.Return(0);
                            })
                            .SelectMany(AdoptionLanded)
                            .Catch<bool, Exception>(ex =>
                            {
                                logger?.LogWarning(ex,
                                    "Compile watcher: on-demand prebuilt adoption for {HubPath} failed — "
                                    + "compiling instead.", hubPath);
                                return Observable.Return(false);
                            })
                            .Finally(() => onDemandAdoptionSubs.Remove(attempt))
                            .Subscribe(
                                landed =>
                                {
                                    if (!landed)
                                    {
                                        DispatchOrPark();
                                        return;
                                    }
                                    logger?.LogInformation(
                                        "Compile watcher: {HubPath} adopted a prebuilt assembly on demand — "
                                        + "settling without a Roslyn pass.", hubPath);
                                },
                                ex =>
                                {
                                    logger?.LogWarning(ex,
                                        "Compile watcher: on-demand prebuilt adoption for {HubPath} faulted — "
                                        + "compiling instead.", hubPath);
                                    DispatchOrPark();
                                });
                    }

                    // 🚨 Trust the STAMP, never the reported count. A consumer that reports an
                    // adoption it never wrote back would leave this type at Pending for ever, and
                    // a STRANDED type is the one outcome worse than a redundant compile: every
                    // settle-waiter (get_diagnostics, the compile tool, WaitForLatestRelease)
                    // hangs to its timeout, and the instance pages hang with them. So an adoption
                    // counts only when the node ITSELF then satisfies HasUsableBuild — the same
                    // predicate the compile decision uses. Anything else compiles.
                    IObservable<bool> AdoptionLanded(int adopted)
                    {
                        if (adopted <= 0)
                        {
                            logger?.LogDebug(
                                "Compile watcher: no prebuilt assembly available for {HubPath} on "
                                + "demand — compiling.", hubPath);
                            return Observable.Return(false);
                        }

                        // 🚨 The watcher's OWN `guards`, never a fresh GuardsOf(hub). BuildGuards
                        // exists so "which live environment" can never fork between the checks in
                        // one handler, and it is resolved once per watcher install for exactly
                        // that reason. Re-resolving here would judge the adopted build against a
                        // snapshot the kickoff that flipped this type to Pending never saw — a
                        // decision taken against one observed state while the effect commits
                        // against another. It also rebuilds the dependency-id resolver and the
                        // module MVID map on every attempt, for nothing: adoption stamps assembly
                        // coordinates on the NODE, and changes no part of the environment these
                        // guards describe.
                        // 🚨 …and the node must have LEFT Pending. A real adoption stamps
                        // CompilationStatus=Ok together with the coordinates
                        // (PrebuiltAssemblySeeder.Seed), so an Ok node with a usable build is
                        // what "landed" looks like. HasUsableBuild alone is not enough on a type
                        // that already HAD a build: its old coordinates satisfy the predicate on
                        // the very Pending node this watcher is trying to settle, so a consumer
                        // that reported an adoption it never wrote back was believed — and the
                        // type sat at Pending for ever (#2818's regression, third phase: a dirty
                        // type with the previous build's coordinates, re-triggered unforced).
                        // MeshWeaver#4413 — WHAT the node looked like when the confirmation gave up,
                        // so the warning separates "the stamp never landed" (status Ok never seen,
                        // no coordinates) from "nothing was written over a node that already names
                        // a build" (status Pending, coordinates present, usable) — the two causes of
                        // the redundant compiles measured on every memex-sized combo slot.
                        // Each emission is parsed ONCE; the state string is what the warning prints.
                        // Written on the stream's thread, read on the Timeout's timer thread — hence
                        // the Volatile pair, so the warning never reports a state older than the last.
                        var lastSeen = "no emission";
                        MeshNode? lastNode = null;
                        return ownStream
                            .Select(n => (Node: n, Def: n?.ContentAs<NodeTypeDefinition>(
                                hub.JsonSerializerOptions, logger)))
                            .Select(e =>
                            {
                                var usable = e.Def is not null && HasUsableBuild(e.Node!, e.Def, guards);
                                Volatile.Write(ref lastNode, e.Node);
                                if (e.Def is { } seen)
                                    Volatile.Write(ref lastSeen,
                                        $"status={seen.CompilationStatus?.ToString() ?? "null"} "
                                        + $"coordinates={!string.IsNullOrEmpty(seen.LatestAssemblyPath)} "
                                        + $"usable={usable} dirty={seen.IsDirty}");
                                return e.Def?.CompilationStatus == CompilationStatus.Ok && usable;
                            })
                            .Where(landed => landed)
                            .Take(1)
                            .Timeout(AdoptionStampBudget)
                            .Catch<bool, Exception>(_ =>
                            {
                                // #4413 — the adoption was real but its stamp never moved the node off
                                // Pending: the seeder judged a snapshot that predated the Pending
                                // flip, found the bytes already served and wrote nothing. A node that
                                // names a usable, clean build and is not forced is exactly what the
                                // release watcher calls "satisfied by the existing current build" —
                                // only its status is behind. Settle it; compile only when it is not.
                                if (Volatile.Read(ref lastNode) is { } seenNode
                                    && seenNode.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions, logger)
                                        is { } seenDef
                                    && IsSettleableAdoptedPending(seenNode, seenDef, guards))
                                {
                                    return SettleAdoptedPending(hubPath)
                                        .SelectMany(settled =>
                                        {
                                            if (settled)
                                            {
                                                logger?.LogInformation(
                                                    "Compile watcher: {HubPath} names a usable, clean build but sat at "
                                                    + "Pending after the adoption reported {Adopted} - settled Ok "
                                                    + "without a Roslyn pass (#4413).", hubPath, adopted);
                                                return Observable.Return(true);
                                            }
                                            WarnGaveUp();
                                            return Observable.Return(false);
                                        });
                                }
                                WarnGaveUp();
                                return Observable.Return(false);

                                void WarnGaveUp() => logger?.LogWarning(
                                    "Compile watcher: {HubPath} reported {Adopted} adopted "
                                    + "assembly(ies) but the node still has no usable build "
                                    + "{Budget}s later — compiling instead, because a stranded type "
                                    + "is worse than a redundant compile. Last state seen: {LastSeen}.",
                                    hubPath, adopted, AdoptionStampBudget.TotalSeconds,
                                    Volatile.Read(ref lastSeen));
                            });
                    }

                    // The one definition of "settleable", shared by the decision and the write's own
                    // re-check so a node that moved on in between is never overwritten.
                    static bool IsSettleableAdoptedPending(MeshNode node, NodeTypeDefinition def, BuildGuards? g)
                        => def is { CompilationStatus: CompilationStatus.Pending, IsDirty: false, RequestedReleaseForce: false }
                           && HasUsableBuild(node, def, g);

                    IObservable<bool> SettleAdoptedPending(string path)
                    {
                        var wrote = 0;
                        var result = new AsyncSubject<bool>();
                        // Subscribed INSIDE the impersonation: the chain is cold, so a write that ran
                        // at the caller's later subscription would run without the system identity.
                        using (accessService?.ImpersonateAsSystem())
                            workspace.GetMeshNodeStream().Update(curr =>
                                {
                                    var d = curr.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions, logger);
                                    if (d is null || !IsSettleableAdoptedPending(curr, d, guards))
                                        return curr;
                                    Volatile.Write(ref wrote, 1);
                                    return curr with
                                    {
                                        Content = d with
                                        {
                                            CompilationStatus = CompilationStatus.Ok,
                                            DispatchedBuildInputs = null,
                                            CompilationError = null,
                                            CompilationDiagnostics = null,
                                        }
                                    };
                                })
                                .LastOrDefaultAsync()
                                .Select(_ => Volatile.Read(ref wrote) == 1)
                                .Catch<bool, Exception>(ex =>
                                {
                                    logger?.LogWarning(ex,
                                        "Compile watcher: settling {HubPath} from Pending failed - compiling instead.", path);
                                    return Observable.Return(false);
                                })
                                .Subscribe(result);
                        return result;
                    }

                    void DispatchOrPark()
                    {
                        // 🚨 #8619 — FIRST, before any gate that parks: a package the REGISTRY proved retired is
                        // not compiled, adopted or parked (the adopt-only and closed-set refusals below log an Error
                        // and write the park registry). Its types settle quietly, one Information per partition per boot.
                        if (SkipRetired())
                            return;
                        // 🚨 THE ADOPT-ONLY GATE (Modules:RequirePrebuilt, MeshWeaver#2193 §A). On a
                        // mesh that requires prebuilt assemblies, a Pending flip on a type WITHOUT a
                        // usable build — first access, a release request, a self-heal kick, a
                        // framework-stale rebuild — must never reach Roslyn. Every route into a compile
                        // passes through this handler (a deliberate retry un-parks and then lands
                        // HERE), so this is the one place that turns "compile on a miss" into a
                        // PARKED, named refusal: the type settles at Error with a message that says
                        // what is missing (the assembly for this identity/architecture), what
                        // publishes it (the package's bundle for this lane) and how to retry — and
                        // every instance page renders that reason through the compilation-error
                        // overlay instead of hanging on a compile that would not have been allowed.
                        // Parking (deterministic — the same miss reproduces until a bundle lands)
                        // keeps the refusal bounded and visible, exactly like a terminal source error;
                        // the park registry's attempt counter stays at ZERO, the observable proof no
                        // Roslyn pass ever started.
                        // A CLOSED type set (ClosedTypeSet) refuses the same way, for a stronger
                        // reason: not "only prebuilt assemblies may run here" but "no database
                        // NodeType is a type here at all". Instances never reach this (enrichment
                        // refuses them first); this is the belt-and-braces for a compile asked of
                        // the ROW itself — its Compile button, a release request, a self-heal kick
                        // — so Roslyn never runs on database source in a closed process.
                        var closedTypeSet = hub.ServiceProvider.IsClosedTypeSet();
                        if (closedTypeSet || PrebuiltAssemblySeeder.RequirePrebuilt(hub.ServiceProvider))
                        {
                            if (!closedTypeSet && SettlePendingRetirement())
                                return;
                            var reason = closedTypeSet
                                ? ClosedTypeSet.RefusalFor(hubPath)
                                : PrebuiltAssemblySeeder.RequiredParkReason(hubPath);
                            var reasonText = closedTypeSet
                                ? ClosedTypeSet.RefusalText(hubPath)
                                : PrebuiltAssemblySeeder.RequiredParkText(hubPath);
                            logger?.LogError(
                                new EventId(0, CompileRefusalReport.EventNameOf(
                                    closedTypeSet ? CompileRefusalReport.ClosedTypeSet : CompileRefusalReport.PrebuiltRequired,
                                    PartitionOf(hubPath))),
                                "Compile watcher: {HubPath} is refused by {Key} — " +
                                "PARKING with a named refusal instead of compiling. {Reason}",
                                hubPath,
                                closedTypeSet ? ClosedTypeSet.ConfigKey : PrebuiltAssemblySeeder.RequirePrebuiltConfigKey,
                                reason);
                            // The registry is resolved from the hub's services HERE, exactly as the
                            // real dispatch does — the watcher's own handle is only ever probed
                            // null-safely and must not be the thing the park depends on. The park
                            // carries the type's CURRENT source snapshot so the sources watcher does
                            // not read "sources changed since the park" against a null baseline and
                            // un-park into a park/un-park ping-pong; a genuine later source edit
                            // still re-drives (and is refused again, named, by this gate).
                            var registry = hub.ServiceProvider.GetService<NodeTypeCompileParkRegistry>()
                                ?? parkRegistry;
                            var pendingDef = pendingNode!.ContentAs<NodeTypeDefinition>(
                                hub.JsonSerializerOptions, logger);
                            // #3583 — a type that still holds a build is HELD, not parked dead.
                            // Never on a closed set: there a held build is exactly what must not
                            // keep serving, so the refusal always settles the type at Error.
                            if (!closedTypeSet && pendingDef is not null && SettleAsHold(pendingDef, reason, reasonText))
                                return;
                            registry?.OnCompileFailed(
                                hub, hubPath, reason, deterministic: true,
                                recipientUserId: null, sources: pendingDef?.CurrentSourceVersions, logger);
                            // The refusal genuinely IS formed under the live compile inputs — stamp
                            // them so the failed-verdict re-drive (#1793) doesn't treat this as
                            // "never attempted" and burn a needless automatic re-drive (#2264).
                            // A closed type set adopts nothing, so there is no bundle to wait for.
                            SettleAsError(reason, formedUnderLiveInputs: true, reasonText,
                                awaitsBundle: !closedTypeSet);
                            return;
                        }

                        // 🚨 THE UNTRACKED-MODULE GATE (MeshWeaver#3583). A module is delivered as a
                        // prebuilt bundle; "compile the live source instead" — the fallback every
                        // route above ends in — is honest only on a mesh whose copy of that source
                        // TRACKS the module's repository. On a partition nothing syncs, the "live
                        // source" is whatever an install left behind: memex's Feedback partition held
                        // four of the bundle's five files and no _GitSync, every Feedback bundle was
                        // refused on fingerprint, and the portal compiled the leftover copy on every
                        // roll — old code, reading as current, with no line anywhere saying so. The
                        // maintainer's rule (2026-09-07): a module whose sources this mesh does not
                        // sync is never self-baked here — it ERRORS, named.
                        //
                        // Two facts decide it, both cheap and both already in hand:
                        //   • is this a MODULE's content? A bundle entry on this identity named the
                        //     type (the witness above — adopted, current or DECLINED), or the record
                        //     carries adoption provenance from an earlier identity (the bake for
                        //     this one has not landed yet). Authored content — never adopted, never
                        //     offered — is not a module's and compiles exactly as before.
                        //   • does the partition TRACK a source? IPartitionSourceTracking, the one-bit
                        //     seam the sync layer implements; a mesh with no implementation has no
                        //     notion of tracking (local, CI, the bake host) and compiles as before.
                        // The park mirrors the RequirePrebuilt one above — deterministic, named, the
                        // attempt counter at zero — and lifts through the same doors: a source change
                        // (the sync that was missing) or a release request after the rebake.
                        // Whether the answer could be read is NOT a verdict: a fault or a timeout
                        // compiles, as this mesh did before the gate existed.
                        var pendingDefinition = pendingNode!.ContentAs<NodeTypeDefinition>(
                            hub.JsonSerializerOptions, logger);
                        var offeredByBundle = Volatile.Read(ref offered) == 1;
                        // 🚨 #6930 / #7015 — owner decision: when the offer discovery was INCOMPLETE, a
                        // type with NO adoption history in a partition with NO sync source is parked —
                        // its membership is unknown and a module's content must not reach Roslyn as
                        // authored. Every other type keeps its verdict: module content goes to the gate
                        // below exactly as before, and a tracked partition compiles.
                        var moduleContent = pendingDefinition is not null
                            && IsModuleContent(pendingDefinition, offeredByBundle);
                        var unknownMembership = pendingDefinition is not null && !moduleContent
                            ? Volatile.Read(ref incompleteDiscovery)
                            : null;
                        // 🚨 #7336 — owner decision: "park only if there is no install record". A
                        // partition root that DECLARES a module version (CurrentModuleVersion) marks
                        // the type as a module's content even when no bundle offered it and it never
                        // adopted one. In an untracked partition such a type compiles locally only
                        // when an install record names the partition (a registry install, dev builds
                        // included); with no record it is a module's leftover copy and parks, named.
                        var declaredModuleVersion = pendingDefinition is null
                            ? null
                            : DeclaredModuleVersionOnly(pendingDefinition, moduleContent);
                        if (pendingDefinition is null
                            || (!moduleContent && unknownMembership is null && declaredModuleVersion is null))
                        {
                            Dispatch();
                            return;
                        }

                        var tracking = new SingleAssignmentDisposable();
                        onDemandAdoptionSubs.Add(tracking);
                        // 🚨 #8440 — the gate judges only AFTER every adoption this process has in
                        // flight for the type, and the boot bundle seeding pass, have finished. A
                        // park written while a bundle that names the type is still being adopted
                        // is an Error the adoption cannot undo (its stamp is held until readiness,
                        // and readiness reads the park).
                        // 🚨 MeshWeaver#9425/#9725 — the chain below can COMPLETE without an answer:
                        // AfterInFlightAdoptions completes EMPTY when this process's own adoption covers
                        // the type, and that was the end of the Pending this watcher was called for. No
                        // compile, no hold, no Ok: the single-flight lock stayed Pending with nobody
                        // owning it, every later request was filtered out behind it, and the abandoned-
                        // in-flight watchdog's re-dispatch walked into the same empty completion each
                        // time until it gave up. "Covered" means the adoption IS the build — so the
                        // Pending is settled as that build (the #4413 settle), never left standing.
                        var gateReached = false;
                        var decided = false;
                        tracking.Disposable = AfterInFlightAdoptions(
                                hub, adoptionRegistry, hubPath, ownStream, guards, logger)
                            .Do(_ => Volatile.Write(ref gateReached, true))
                            .SelectMany(_ => PartitionTracksSources(hub, hubPath)
                                .Timeout(OnDemandAdoptionBudget))
                            // The install-record read is asked only where it can change the verdict:
                            // an untracked partition, a type that is module content by its declared
                            // version alone. Unreadable reads null, and null compiles (below).
                            .SelectMany(tracked => tracked || declaredModuleVersion is null
                                ? Observable.Return((Tracked: tracked, Installed: (bool?)null))
                                : InstalledPartitions(hub, logger)
                                    .Select(installed => (Tracked: tracked,
                                        Installed: installed is null
                                            ? (bool?)null
                                            : installed.Contains(PartitionOf(hubPath)))))
                            // 🚨 #8619 boot race: a type about to be judged UNTRACKED waits (bounded) for the
                            // registry listing this boot announced, so its retired declaration is in the
                            // ledger before the gate decides to park. No listing expected => no wait.
                            .SelectMany(answer => !answer.Tracked
                                    && hub.ServiceProvider.GetService<MeshWeaver.Graph.IRetiredPackages>() is { AwaitingListing: true } awaited
                                ? awaited.WhenListed.Timeout(RetiredListingWait)
                                    .Catch((TimeoutException _) => Observable.Return(Unit.Default))
                                    .Take(1).Select(_ => answer)
                                : Observable.Return(answer))
                            .Finally(() => onDemandAdoptionSubs.Remove(tracking))
                            .Subscribe(
                                answer =>
                                {
                                    Volatile.Write(ref decided, true);
                                    // Re-asked here: the registry's listing may have been read while
                                    // the adoption wait above ran (#8619).
                                    if (SkipRetired())
                                        return;
                                    if (answer.Tracked)
                                    {
                                        Dispatch();
                                        return;
                                    }
                                    if (SettlePendingRetirement())
                                        return;
                                    var declaredWithoutRecord = declaredModuleVersion is not null
                                                                && answer.Installed == false;
                                    if (!moduleContent && !declaredWithoutRecord && unknownMembership is null)
                                    {
                                        // An install record names the partition (or the records
                                        // could not be read — not a verdict, as everywhere in
                                        // this gate): a registry-installed package compiles here.
                                        logger?.LogInformation(
                                            "Compile watcher: {HubPath} declares module version {Version} in an "
                                            + "untracked partition, and an install record names it (record read: "
                                            + "{Readable}) — compiling locally (MeshWeaver#7336).",
                                            hubPath, declaredModuleVersion, answer.Installed is not null);
                                        Dispatch();
                                        return;
                                    }
                                    var reason = moduleContent
                                        ? PrebuiltAssemblySeeder.UntrackedPartitionParkReason(hubPath, offeredByBundle)
                                        : declaredWithoutRecord
                                            ? PrebuiltAssemblySeeder.DeclaredModuleWithoutInstallRecordParkReason(
                                                hubPath, declaredModuleVersion!)
                                            : PrebuiltAssemblySeeder.UnknownModuleMembershipParkReason(
                                                hubPath, unknownMembership!.Reason);
                                    var reasonText = moduleContent
                                        ? PrebuiltAssemblySeeder.UntrackedPartitionParkText(hubPath, offeredByBundle)
                                        : declaredWithoutRecord
                                            ? PrebuiltAssemblySeeder.DeclaredModuleWithoutInstallRecordParkText(
                                                hubPath, declaredModuleVersion!)
                                            : PrebuiltAssemblySeeder.UnknownModuleMembershipParkText(
                                                hubPath, unknownMembership!.Reason);
                                    // #3583 — a type that still holds a build is HELD, not parked
                                    // dead: the last build keeps serving (same module MAJOR) or is
                                    // refused-but-not-errored (a MAJOR bump), and a person is told.
                                    // #7336 — the declared-without-record hold keeps the record's own
                                    // provenance, exactly as the unknown-membership hold does: a
                                    // delivery provenance would read as module content for ever and
                                    // outlive the install record that is supposed to lift it.
                                    if (moduleContent
                                            ? SettleAsHold(pendingDefinition, reason, reasonText)
                                            : SettleAsUnknownMembershipHold(pendingDefinition, reason, reasonText))
                                        return;
                                    // A bundle for THIS identity names the type and was DECLINED by a designed rule
                                    // (a platform floor above the running build, a source fingerprint): the old
                                    // platform keeping the old build is the intended outcome of a mixed-version
                                    // rollout, so it is a Warning that states the reason. No bundle at all is the
                                    // gap nobody has filled — that stays an Error.
                                    logger?.Log(
                                        offeredByBundle ? LogLevel.Warning : LogLevel.Error,
                                        new EventId(0, CompileRefusalReport.EventNameOf(
                                            moduleContent
                                                ? offeredByBundle
                                                    ? CompileRefusalReport.BundleDeclined
                                                    : CompileRefusalReport.NoBundleForThisBuild
                                                : declaredWithoutRecord
                                                    ? CompileRefusalReport.NoInstallRecord
                                                    : unknownMembership!.Cause,
                                            PartitionOf(hubPath))),
                                        "Compile watcher: {HubPath} is a module's content (or of unknown "
                                        + "membership: {Unknown}; declared module version without an install "
                                        + "record: {Declared}) in a partition this mesh does not track, and "
                                        + "no prebuilt build for it landed — PARKING with a named refusal "
                                        + "instead of compiling (offered by a bundle: {Offered}). {Reason}",
                                        hubPath, unknownMembership is not null, declaredWithoutRecord,
                                        offeredByBundle, reason);
                                    var registry = hub.ServiceProvider.GetService<NodeTypeCompileParkRegistry>()
                                        ?? parkRegistry;
                                    registry?.OnCompileFailed(
                                        hub, hubPath, reason, deterministic: true,
                                        recipientUserId: null, sources: pendingDefinition.CurrentSourceVersions,
                                        logger);
                                    SettleAsError(reason, formedUnderLiveInputs: true, reasonText,
                                        awaitsBundle: true);
                                },
                                ex =>
                                {
                                    logger?.LogWarning(ex,
                                        "Compile watcher: whether {HubPath}'s partition tracks a source could "
                                        + "not be read within {Budget}s — compiling, as this mesh did before "
                                        + "the gate existed (a stranded type is worse than a redundant compile).",
                                        hubPath, OnDemandAdoptionBudget.TotalSeconds);
                                    Volatile.Write(ref decided, true);
                                    Dispatch();
                                },
                                () =>
                                {
                                    if (Volatile.Read(ref decided) || hub.IsShuttingDown)
                                        return;
                                    if (Volatile.Read(ref gateReached))
                                    {
                                        // The gate was reached but a read under it answered nothing
                                        // (an empty tracking or install-record read): the same rule as
                                        // the unreadable read above — compile.
                                        logger?.LogWarning(
                                            "Compile watcher: whether {HubPath}'s partition tracks a source "
                                            + "completed without an answer — compiling (a stranded type is "
                                            + "worse than a redundant compile, MeshWeaver#9425).", hubPath);
                                        Dispatch();
                                        return;
                                    }
                                    SettleCoveredPending();
                                });
                        return;

                        // The adoption covers the type, so it is not parked — and its Pending is settled
                        // as the adopted build rather than left for nobody (MeshWeaver#9425/#9725). A record
                        // that does not itself name a usable, clean build (a provisional pod whose shared
                        // stamp is held, a clobbered record) is not settled Ok on the ledger's word: that
                        // one is said, and the held stamp's release or the watchdog's next raise decides.
                        void SettleCoveredPending()
                        {
                            var settle = new SingleAssignmentDisposable();
                            onDemandAdoptionSubs.Add(settle);
                            // The wait's emptiness is not taken as the covering decision: it also completes
                            // empty for a hub going down. The registry's own verdict on the CURRENT record
                            // is asked again, and only a covered record is settled.
                            var answered = false;
                            settle.Disposable = ownStream.OfType<MeshNode>().Take(1)
                                .Select(current => adoptionRegistry is not null
                                    && (adoptionRegistry.StampSuperseding(hubPath, current.Version) is not null
                                        || adoptionRegistry.StampNaming(hubPath,
                                            current.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions, logger),
                                            FrameworkVersion) is not null))
                                .SelectMany(covered => covered
                                    ? SettleAdoptedPending(hubPath).Select(settled => (Covered: true, Settled: settled))
                                    : Observable.Return((Covered: false, Settled: false)))
                                .Timeout(OnDemandAdoptionBudget)
                                .Finally(() => onDemandAdoptionSubs.Remove(settle))
                                .Subscribe(
                                    outcome =>
                                    {
                                        Volatile.Write(ref answered, true);
                                        Next(outcome.Covered, outcome.Settled);
                                    },
                                    ex => logger?.LogWarning(ex,
                                        "Compile watcher: settling {HubPath}'s covered Pending failed or did not "
                                        + "answer within {Budget}s - it stays Pending for the abandoned-in-flight "
                                        + "watchdog (MeshWeaver#9425).", hubPath, OnDemandAdoptionBudget.TotalSeconds),
                                    // MeshWeaver#9793: the own stream completed without a record — no outcome,
                                    // no error. Judged like a not-covered answer, never left silent.
                                    () =>
                                    {
                                        if (!Volatile.Read(ref answered))
                                            Next(covered: null, settled: false);
                                    });

                            void Next(bool? covered, bool settled)
                            {
                                var step = NextStepAfterCoveredSettle(
                                    covered, settled, hub.IsShuttingDown, alreadyRejudged: false);
                                // Claimed atomically: of two settles racing for the one rejudge this Pending
                                // allows, exactly one takes the gate again; the other stands.
                                if (step == CoveredSettleStep.Rejudge
                                    && Interlocked.CompareExchange(ref coveredRejudges, 1, 0) != 0)
                                    step = NextStepAfterCoveredSettle(
                                        covered, settled, hub.IsShuttingDown, alreadyRejudged: true);
                                switch (step)
                                {
                                    case CoveredSettleStep.Settled:
                                        logger?.LogInformation(
                                            "Compile watcher: {HubPath} is covered by this process's prebuilt "
                                            + "adoption and names that build - its Pending is settled Ok without "
                                            + "a Roslyn pass (MeshWeaver#9425).", hubPath);
                                        return;
                                    case CoveredSettleStep.Rejudge:
                                        // Not covered after all (a write landed between the wait and the
                                        // re-ask, or the record could not be read): the gate decides again —
                                        // compile, hold or park — rather than leave the Pending standing.
                                        logger?.LogWarning(
                                            "Compile watcher: {HubPath}'s adoption gate completed without an answer, "
                                            + "but the record is {State} — judging it at the gate again "
                                            + "(MeshWeaver#9793).",
                                            hubPath, covered is null ? "unreadable" : "not covered by this process's adoption");
                                        DispatchOrPark();
                                        return;
                                    case CoveredSettleStep.Stand when hub.IsShuttingDown:
                                        logger?.LogInformation(
                                            "Compile watcher: {HubPath} is going down while its covered Pending was "
                                            + "being settled - the next activation judges the persisted Pending "
                                            + "(MeshWeaver#9793).", hubPath);
                                        return;
                                    case CoveredSettleStep.Stand:
                                        logger?.LogWarning(
                                            "Compile watcher: {HubPath}'s Pending stands for the abandoned-in-flight "
                                            + "watchdog: {Why} (MeshWeaver#9425, #9793).",
                                            hubPath,
                                            covered == true
                                                ? "it is covered by this process's adoption, but its record does not name "
                                                  + "a usable, clean build, so it is not settled Ok on the ledger's word"
                                                : "the gate was already taken again once for this Pending and the type is "
                                                  + "still not covered");
                                        return;
                                }
                            }
                        }

                        // #8619 — true when the registry's retired declaration covers this type's partition:
                        // the type is settled WITHOUT Roslyn, a park or an Error log. The reason names the
                        // retirement; the ONE Information per partition per boot says so.
                        bool SkipRetired()
                        {
                            var ledger = hub.ServiceProvider.GetService<MeshWeaver.Graph.IRetiredPackages>();
                            var partition = PartitionOf(hubPath);
                            if (ledger?.For(partition) is not { } retired)
                                return false;
                            if (ledger.FirstSighting(partition))
                                logger?.LogInformation(
                                    "Compile watcher: package {Package} of source {Source} is RETIRED by the registry "
                                    + "({Reason}) — its types (first seen: {HubPath}) are neither compiled nor adopted "
                                    + "and are not parked with an Error. Its install record is removed by the boot "
                                    + "retirement pass; the partition's data stays (MeshWeaver#8619).",
                                    retired.PackageId, retired.Source,
                                    string.IsNullOrWhiteSpace(retired.Reason) ? "no reason stated" : retired.Reason, hubPath);
                            SettleAsError(
                                $"The package '{retired.PackageId}' is retired by the registry; this type is not compiled.",
                                formedUnderLiveInputs: true);
                            return true;
                        }

                        // #10356 — true when the type's own package dropped it and it is kept only for its
                        // remaining instances. No bundle will name it again, so a gate that refuses to
                        // compile here has no delivery to wait for and no failure to report: a build it
                        // still has keeps serving, and without one the record says it is retired.
                        bool SettlePendingRetirement()
                        {
                            if (pendingNode is not { } retiring
                                || retiring.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions, logger)
                                    is not { PendingRetirement: { Length: > 0 } stamp })
                                return false;
                            var reason =
                                $"The package no longer ships NodeType '{hubPath}'. It is kept only for its remaining "
                                + "instances and no build of it will be delivered. Give those instances another type "
                                + $"or delete them, and the package's next update removes it. {stamp}";
                            logger?.LogInformation(
                                "Compile watcher: {HubPath} is pending retirement — neither compiled nor parked. {Reason}",
                                hubPath, reason);
                            SettlePending(parkedDef => BuildDeliveryHold.SettleUnknownMembership(
                                    parkedDef, HasUsableBuild(retiring, parkedDef, guards), reason)
                                ?? ApplyGateSettle(parkedDef, reason, true, guards.ModulesHash));
                            return true;
                        }

                        void Dispatch()
                        {
                            logger?.LogDebug(
                                "Compile watcher: saw Pending for {HubPath} — posting DispatchCompileTrigger to OWN hub (system identity)",
                                hubPath);
                            // 🚨 Compilation runs under SYSTEM identity — circumventing
                            // RLS by design. The access check that gates compilation is
                            // upstream: the user has to be permitted to flip
                            // RequestedReleaseAt on the NodeType's MeshNode (checked by
                            // the owning hub's AccessControl pipeline at submit time).
                            // Once requested, the compile activity runs as
                            // system-security so it can read every source file across
                            // the mesh, write the activity log without per-flag RLS
                            // probing, and emit the compiled assembly. NOT FromNode —
                            // compile-as-the-last-editor-of-the-NodeType would deny
                            // access to source files owned by other users.
                            using (MeshWeaver.Mesh.Security.AccessContextScope.AsSystem(accessService))
                            {
                                // Fire-and-forget. ActionBlock picks it up and runs
                                // HandleDispatchCompile on the hub's thread; the
                                // delivery.AccessContext is stamped with system identity
                                // so every downstream write inside the activity bypasses
                                // RLS.
                                hub.Post(new DispatchCompileTrigger(pendingNode!),
                                    o => o.WithTarget(hub.Address));
                            }
                        }
                    }
                },
            logger,
            "Compile watcher",
            onPoisonedContent: ex => parkRegistry?.OnCompileFailed(
                hub, hubPath,
                "The NodeType's own node content could not be deserialized — the compile control "
                + "plane is parked until the content is repaired: " + ex.Message,
                deterministic: true, recipientUserId: null, sources: null, logger));

        // 🚨 2026-05-21 (PM) — First-build-only kickoff (safer variant).
        //
        // The original kickoff was deleted because it fired on every grain
        // activation when HasUsableBuild=false (prod EventCalendar loop). This
        // variant is GUARDED:
        //   1. CompilationStatus is null → truly never-compiled (any prior
        //      compile attempt — success or failure — sets a non-null status).
        //      After the kickoff transitions status to Pending → Compiling →
        //      Ok/Error, subsequent grain activations don't re-fire. No loop.
        //   2. Take(1) — explicit one-shot at the Rx layer in addition to the
        //      status guard. Belt-and-suspenders against any churn that briefly
        //      flips status back to null.
        //   3. ImpersonateAsSystem — the kickoff is framework-internal first-
        //      build, not a user action. Avoids the per-user "lacks Create"
        //      denials that drove the prod loop (background grain activations
        //      carried whatever AccessContext was on the inbound delivery —
        //      typically NOT a user with Create on the partition).
        //
        // This restores the test-time behaviour where samples (FutuRe,
        // Cornerstone, graph/type, …) auto-compile on first activation so
        // ~22 dynamic-NodeType-dependent tests don't need to inline an
        // explicit RequestedReleaseAt + wait sequence in every fixture.
        // Per-user recompile (Compile button, dirty re-build) stays explicit
        // via InstallReleaseRequestWatcher — that's the "compile is user-
        // triggered" directive that the prod fix established.
        // 🚨 The kickoffs read the own node through a stream that re-opens after a fault (#10146). Only the
        // source re-opens: a one-shot that has run stays spent, so the replayed state starts no second
        // build, and one that is still armed stays armed.
        var kickoffStream = ActivityControlPlaneExtensions.ReopenAfterFault<MeshNode>(
            hub, () => ownStream, logger, "Compile kickoffs");
        var firstBuildKickoffSub = kickoffStream
            .Where(node => node?.Content is NodeTypeDefinition def
                && def.CompilationStatus is null
                && !HasUsableBuild(node, def, guards)
                // Same truly-static exclusion as the watcher above: the
                // HubConfiguration delegate IS the configuration; nothing to
                // Roslyn-compile.
                && !(node.HubConfiguration is not null
                    && string.IsNullOrWhiteSpace(def.Configuration)
                    && string.IsNullOrWhiteSpace(def.HubConfiguration)
                    && (def.Sources is null || def.Sources.Count == 0)))
            .Take(1)
            // 🚨 AN IN-FLIGHT ADOPTION WINS (#1763). Adopting a prebuilt assembly writes the
            // NodeType's node, so PrebuiltAssemblySeeder.Seed ACTIVATES the very hub it is about to
            // stamp — and this kickoff is armed by that activation. The seeder therefore started
            // the Roslyn compile the adoption exists to avoid, and the compile re-stamped the type
            // over the adopted build milliseconds later: install-time consumption saved nothing,
            // and a gate consuming a bake ended up judging its own bytes instead of the ones that
            // ship. Every log line said the adoption had worked, because it had.
            //
            // The kickoff DELAYS, it does not cancel: it waits for the reservation to clear and
            // then re-evaluates (the Update below still refuses to move a non-null status), so a
            // DECLINED adoption compiles exactly as before. The wait is bounded — a leaked
            // reservation must cost a delay, never an unbuilt type.
            // The same interlock now guards every automatic kickoff — see AfterThisProcessAdoption,
            // which also skips a type this process adopted PROVISIONALLY (stamp held, record unmoved).
            .SelectMany(_ => AfterThisProcessAdoption(
                hub, adoptionRegistry, hubPath, kickoffStream, "First-build kickoff", logger))
            .Subscribe(node =>
            {
                // 🚨 GATED ON TEARDOWN, and it is not defensive padding.
                //
                // This emission can arrive on a TIMER thread — the adoption wait above is
                // `.Timeout(ReservationWaitBudget)`, so a slow or leaked reservation delivers here
                // seconds later, by which time the hub may be tearing down. `GetService` then
                // throws ObjectDisposedException out of a closed service scope, on a NON-TEST
                // thread, inside a single-argument Subscribe — which Rx RETHROWS rather than
                // routing to onError. It reaches AppDomain.UnhandledException and takes the
                // process down: xUnit v3 reports an anonymous "Catastrophic failure … exit code
                // 139" carrying no stack (Plugins#1279, MeshWeaver.FutuRe.Test).
                //
                // The second, quieter cost is the one that was reported first: when this callback
                // dies, CompilationStatus is never flipped to Pending, so the watcher below never
                // dispatches — the NodeType compiles FOREVER behind the in-progress overlay with
                // no status transition and no compile error to find. That is exactly the observed
                // trace: 48 s of "Slow-path typeStream emission for FutuRe/LocalAnalysis" with
                // Status stuck and nothing logged.
                //
                // Gating, not catching, per the shape the CI gate itself prescribes: a hub that is
                // going away has nothing to kick off, so there is no work being skipped here.
                if (hub.IsShuttingDown)
                {
                    logger?.LogDebug(
                        "First-build kickoff: {HubPath} is shutting down — skipping", hubPath);
                    return;
                }

                // Flip CompilationStatus directly to Pending. The watcher (above)
                // observes the Pending transition and drives the actual compile.
                // Crucially: do NOT touch RequestedReleaseAt. RequestedReleaseAt
                // is the USER-DRIVEN release trigger (Compile button); a kickoff
                // setting it would (1) misattribute the build to "user action"
                // in audit logs, and (2) trip tests that assert
                // `RequestedReleaseAt is null` after first-build (see
                // CodeEditRecompileTest.PressingCompileButton_…). Kickoff is
                // infrastructure — bypass the release trigger entirely.
                logger?.LogDebug(
                    "First-build kickoff: NodeType {HubPath} has CompilationStatus=null and no usable build — flipping CompilationStatus=Pending",
                    hubPath);
                var accessService = hub.ServiceProvider.GetService<AccessService>();
                using var systemScope = accessService?.ImpersonateAsSystem();
                workspace.GetMeshNodeStream().Update(curr =>
                {
                    if (curr?.Content is not NodeTypeDefinition def) return curr!;
                    // Race guard: only fire if status is still null. If another
                    // path (explicit user button, second kickoff for a Take(1)
                    // ordering race) already set status, leave as-is.
                    if (def.CompilationStatus is not null) return curr;
                    // 🚨 STAMPED, not unstamped (#3390). This flip used to write an explicit null
                    // — honest about recording nothing, but it meant every release request
                    // arriving during a first build PARKED and re-fired on the compile's own
                    // terminal write-back, the very "one logical event → N sequential compiles"
                    // shape #2544 removed for the release door only. The inputs ARE known here:
                    // the watcher's own `guards` and the definition being committed.
                    return curr with { Content = DispatchPending(def, guards.ModulesHash) };
                }).Subscribe(_ => { },
                    ex => logger?.LogWarning(ex,
                        "First-build kickoff: Update failed for {HubPath}", hubPath));
            },
                ex => logger?.LogWarning(ex, "First-build kickoff: stopped on a fault for {HubPath}", hubPath));

        // 🚨 Recovery kickoff — un-strand a NodeType that comes up persisted as
        // CompilationStatus = Compiling. This is the activity-side wake-up state
        // machine: a freshly-activated NodeType hub has NO in-process compile (the
        // compile runs on a separate Activity hub and is not a resumable job), so
        // Compiling on the FIRST init emission ALWAYS means the previous compile
        // was interrupted before its terminal Ok/Error write-back.
        //
        // When the process dies (or the per-NodeType grain deactivates) AFTER the
        // Pending→Compiling flip but BEFORE the write-back, the on-disk JSON
        // freezes at Compiling. On the next activation NOTHING re-drives the
        // compile (firstBuildKickoffSub needs null, watcherSub needs Pending,
        // InstallReleaseRequestWatcher needs a SETTLED status). So the NodeType
        // sits in Compiling forever, every instance hub falls back to the default
        // config (no MeshNodeReference reducer), and the instance page renders
        // nothing — the rbuergi/CatBond/AtlanticBond "I get nothing" symptom.
        //
        // Fix: re-request a fresh compile from the OWNER's OWN state — flip
        // Compiling→Pending so watcherSub dispatches. We deliberately do NOT probe
        // the Activity hub cross-hub: that read lags the owner's writes, and a
        // false "still running" leaves the NodeType stranded (the very bug). A
        // rare duplicate compile is harmless — it settles to the same Ok release.
        // Take(1) BEFORE the Where so a normal in-flight compile that legitimately
        // flips Compiling LATER never trips this; the idempotent re-check inside
        // the Update lambda drops the write if the genuine compile settled first.
        var recoveryKickoffSub = kickoffStream
            .Take(1)
            .Where(node => node?.Content is NodeTypeDefinition def
                && def.CompilationStatus == CompilationStatus.Compiling
                && !IsStaticOnlyNodeType(node, def))
            // An adoption this process has in flight or recorded wins here too (AfterThisProcessAdoption).
            .SelectMany(_ => AfterThisProcessAdoption(
                hub, adoptionRegistry, hubPath, kickoffStream, "Compile recovery", logger))
            .Subscribe(node =>
            {
                // Same gate, same reason as the first-build kickoff above: a DI resolve inside a
                // single-argument Subscribe is rethrown by Rx and kills the process if the scope
                // has closed under it. A hub that is shutting down has no compile to recover.
                if (hub.IsShuttingDown)
                {
                    logger?.LogDebug(
                        "Compile recovery: {HubPath} is shutting down — skipping", hubPath);
                    return;
                }
                logger?.LogWarning(
                    "Compile recovery: {HubPath} came up persisted as Compiling — re-triggering compile (flip Compiling→Pending)",
                    hubPath);
                var recoveryAccess = hub.ServiceProvider.GetService<AccessService>();
                using var systemScope = recoveryAccess?.ImpersonateAsSystem();
                workspace.GetMeshNodeStream().Update(curr =>
                {
                    if (curr?.Content is not NodeTypeDefinition def) return curr!;
                    // Only recover if STILL Compiling — the genuine compile may
                    // have settled between the init emission and this lambda.
                    if (def.CompilationStatus != CompilationStatus.Compiling) return curr;
                    // Stamped for the same reason as the first-build kickoff above (#3390) — the
                    // recovery re-drive is dispatched against the live inputs, so say so.
                    return curr with { Content = DispatchPending(def, guards.ModulesHash) };
                }).Subscribe(_ => { },
                    ex => logger?.LogWarning(ex,
                        "Compile recovery: re-trigger Update failed for {HubPath}", hubPath));
            },
                ex => logger?.LogWarning(ex, "Compile recovery: stopped on a fault for {HubPath}", hubPath));

        // 🚨 Framework-stale kickoff (issue #464, Defect 1) — PROACTIVE, level-triggered.
        //
        // The platform self-update case: a MeshWeaver redeploy changes FrameworkVersion (the
        // Graph MVID), so every NodeType whose cached assembly was built against the PREVIOUS
        // build is now ABI-stale — its bytes reference framework members that may have changed
        // signature, and will throw MissingMethodException the moment they run on the new
        // binaries. Such a type is still persisted as CompilationStatus=Ok with the OLD
        // CompiledFrameworkVersion, so NOTHING re-drives it: firstBuildKickoff needs null,
        // recoveryKickoff needs Compiling, InstallReleaseRequestWatcher needs a fresh
        // RequestedReleaseAt. The framework-stale self-heal in NodeTypeEnrichmentHelpers only
        // fires when an INSTANCE of the type is activated — a NodeType with no live instances
        // stays stale (and `compile`/CreateRelease up-to-date checks could report it clean)
        // until an operator manually rebuilds it.
        //
        // This subscription is the OWNER-side, proactive analogue: when the NodeType's own
        // hub observes a SETTLED (Ok/Error) state whose cached assembly is framework-stale, it
        // flips CompilationStatus=Pending so the compile watcher rebuilds it against the current
        // framework — no instance activation, no user click, no MissingMethodException timebomb.
        //
        // Bounded & storm-safe, mirroring firstBuildKickoff/recoveryKickoff:
        //   • Take(1) — one-shot per hub lifetime; a successful rebuild stamps the CURRENT
        //     FrameworkVersion so the type is no longer stale and never re-matches.
        //   • Skips PARKED types — a broken type that terminally failed stays parked (serving
        //     its cached error); only a deliberate retry (Compile/Recycle/UI button, which
        //     un-parks) rebuilds it. So a framework-stale type whose sources ALSO don't compile
        //     against the new framework parks after one attempt instead of storming.
        //   • Skips static-only types (nothing to Roslyn-compile).
        //   • ImpersonateAsSystem — a framework-internal self-heal, exactly like the other
        //     kickoffs (no inbound AccessContext → no "lacks Create" loop).
        //   • 🚨 Eligibility-aware (#6195) — a process below the dependency floor of the type's
        //     package skips it: its compile would be refused before Roslyn, so the flip would only
        //     move the shared record through Pending for nothing. The kickoff of an owner that
        //     MEETS the floor is what rebuilds a type a below-floor replica left Unavailable.
        // 🚨 #6195 review — set once the one-shot kickoff below has ACTED (rebuild committed, skipped,
        // or restamped). From then on it will never look at this type again in this hub, so an
        // Unavailable settle on a stale build passes to the failed-verdict re-drive instead of being
        // left to an owner that has unsubscribed.
        var staleBuildKickoffSpent = 0;
        var frameworkStaleKickoffSub = kickoffStream
            .Where(node => node?.Content is NodeTypeDefinition def
                && IsSettledOnAStaleBuild(def, guards)
                && !IsStaticOnlyNodeType(node, def)
                && parkRegistry?.IsParked(hubPath) != true)
            // 🚨 THE PLATFORM-ROLL RACE (see AfterThisProcessAdoption). On a roll every record is
            // framework-stale, and a boot adoption's own activation arms THIS kickoff: without the
            // interlock it probed the store before the seeder uploaded, flipped Pending, and the
            // untracked-module gate parked the type the adoption was about to cover. Waiting for the
            // reservation puts the store probe below AFTER the upload. The one-shot (Take(1)) is
            // taken only AFTER the interlock, on the CURRENT record: a covered or no-longer-stale
            // arming consumes nothing, so the kickoff stays armed for the record's next change — a
            // record that later moves past the adoption is still rebuilt, and the spent flag (#6195)
            // is written only by a kickoff that actually acted.
            .Select(_ => AfterThisProcessAdoption(
                    hub, adoptionRegistry, hubPath, kickoffStream, "Framework-stale kickoff", logger)
                .Where(node => DefinitionOf(hub, node) is { } current
                               && IsSettledOnAStaleBuild(current, guards)
                               && parkRegistry?.IsParked(hubPath) != true))
            .Concat()
            .Take(1)
            .SelectMany(node => MeetsDependencyFloorHere(hub, hubPath, "framework-stale kickoff", logger)
                .Where(eligible => eligible)
                .Select(_ => node))
            // 🚨 ASK THE STORE BEFORE REBUILDING. The record's CompiledFrameworkVersion says which
            // framework the LAST WRITE-BACK came from; it does not say whether bytes for OUR
            // framework exist. Those are different questions, and the assembly store answers the one
            // that matters — its key carries the live framework tag, so a hit IS a usable build.
            //
            // They diverge whenever something else compiled for this framework without this hub
            // seeing the write-back: another replica, or a dedicated bake service that pre-fills the
            // share ahead of a rollout. Flipping to Pending on the version mismatch alone then
            // recompiles what is already on the volume — and, while two images are live at once,
            // does it on BOTH sides: each pod rebuilds to stamp its own version, the other sees the
            // stamp and rebuilds back. A pre-bake would not merely be wasted, it would storm the pods
            // currently serving production.
            //
            // So: mismatch is the CHEAP pre-filter (a pure record read on every emission, unchanged),
            // and the store probe runs at most once per hub lifetime, here, after Take(1).
            //
            // 🚨 The probe answers the FRAMEWORK-mismatch case only. The store key carries the
            // framework tag, not the modules hash — so when the staleness is a MODULES-hash
            // mismatch on a framework-matching build (#1664 step 11), a bytes-hit for the live
            // framework IS the very stale build we are trying to replace, and skipping on it
            // would wedge the type forever. For that case, skip the probe and rebuild.
            // 🚨 THE RE-EVALUATION LANE (#1976) — see ResolveStaleBuildAction for which branch may
            // act on the comparison and, crucially, which one may not.
            .SelectMany(node => ResolveStaleBuildAction(
                hub, hubPath, node, guards, compilationService, logger))
            .Subscribe(outcome =>
            {
                if (outcome.Action is StaleBuildAction.RestampDependencyRecord)
                {
                    Volatile.Write(ref staleBuildKickoffSpent, 1);
                    RestampCarriedForwardBuild(hub, workspace, hubPath, guards, outcome.Detail, logger);
                    return;
                }
                if (outcome.Action is StaleBuildAction.Skip)
                {
                    Volatile.Write(ref staleBuildKickoffSpent, 1);
                    // The pre-lane behaviour, preserved exactly: the store holds bytes for the
                    // live framework, so nothing is rebuilt — and nothing is restamped either.
                    logger?.LogInformation(
                        "Framework-stale kickoff SKIPPED for {HubPath}: its record names framework "
                        + "{Compiled} but the assembly store already holds a build for the live "
                        + "framework {Live} — nothing to rebuild ({Detail})",
                        hubPath, DefinitionOf(hub, outcome.Node)?.CompiledFrameworkVersion ?? "(null)",
                        FrameworkVersion, outcome.Detail ?? "no re-evaluation was possible");
                    return;
                }
                var node = outcome.Node;
                // Name the ACTUAL staleness cause: on a modules-only update the stamped and live
                // framework are EQUAL, and a framework-shaped message would read as a no-op.
                var staleDef = node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
                if (string.Equals(staleDef?.CompiledFrameworkVersion, FrameworkVersion, StringComparison.Ordinal))
                {
                    // Record-stamped builds name the exact drifted dependency; legacy stamps
                    // fall back to the whole-set fingerprint comparison.
                    var mismatch = staleDef?.CompiledDependencies is { } rec && guards.DependencyIdOf is not null
                        ? Compiler.CompiledDependencies.FindMismatch(rec, guards.DependencyIdOf, guards.ToolchainId)
                        : $"installed-module set {staleDef?.CompiledModulesHash ?? "(null)"} vs live {guards.ModulesHash}";
                    logger?.LogInformation(
                        "Stale-build kickoff: NodeType {HubPath} assembly's dependency set drifted ({Mismatch}; framework unchanged) — flipping CompilationStatus=Pending to rebuild",
                        hubPath, mismatch);
                }
                else
                    logger?.LogInformation(
                        "Framework-stale kickoff: NodeType {HubPath} assembly was compiled against framework {Compiled} but the live framework is {Live} — flipping CompilationStatus=Pending to rebuild",
                        hubPath, staleDef?.CompiledFrameworkVersion ?? "(null)", FrameworkVersion);
                var staleAccess = hub.ServiceProvider.GetService<AccessService>();
                using var systemScope = staleAccess?.ImpersonateAsSystem();
                workspace.GetMeshNodeStream().Update(curr =>
                {
                    if (curr?.Content is not NodeTypeDefinition def) return curr!;
                    // Don't clobber an in-flight compile (a concurrent enrichment self-heal or
                    // release request may already have flipped Pending/Compiling).
                    if (def.CompilationStatus is CompilationStatus.Pending
                                              or CompilationStatus.Compiling)
                        return curr;
                    // Re-check staleness inside the lambda — a genuine rebuild may have refreshed
                    // CompiledFrameworkVersion between the outer Where and this write.
                    if (!HasStaleFrameworkBuild(def, guards)) return curr;
                    // Stamped (#3390): the stale-framework re-drive dispatches against the LIVE
                    // framework and module set — which is precisely what makes it different from
                    // the build it is replacing, so the token is the honest record of it.
                    return curr with { Content = DispatchPending(def, guards.ModulesHash) };
                }).Subscribe(_ => Volatile.Write(ref staleBuildKickoffSpent, 1),
                    ex =>
                    {
                        Volatile.Write(ref staleBuildKickoffSpent, 1);
                        logger?.LogWarning(ex,
                            "Framework-stale kickoff: Update failed for {HubPath}", hubPath);
                    });
            },
                ex => logger?.LogWarning(ex, "Framework-stale kickoff: stopped on a fault for {HubPath}", hubPath));


        // 🚨 Failed-verdict re-drive kickoff (issue #1793) — the missing COMPLEMENT of the
        // framework-stale kickoff above, and the reason a fix could never reach the nodes it was
        // written for.
        //
        // A compile that FAILS writes no assembly coordinates at all: ApplyCompileFailure stamps
        // neither LatestAssembly{Collection,Path} nor CompiledFrameworkVersion. For a NodeType that
        // never compiled successfully on this deployment those are null FOREVER — and every
        // automatic path keys off something that only exists after a first success:
        //
        //   firstBuildKickoff              needs CompilationStatus is null   → it is Error
        //   recoveryKickoff                needs Compiling                   → it is Error
        //   frameworkStaleKickoff          needs the assembly coordinates    → never written
        //     (its own filter reads `Ok or Error`, so it INTENDS to cover this — it cannot,
        //      because HasStaleFrameworkBuild delegates to fields a failure does not stamp)
        //   InstallReleaseRequestWatcher   needs RequestedReleaseAt > LastReleaseRequestHandledAt
        //                                                                    → only a human moves it
        //   the sources watcher's parked auto-retry needs the IN-MEMORY park registry to hold this
        //     path — a failure that predates this PROCESS is not in it, so a source fix after a
        //     restart re-drives nothing either
        //
        // So only a human pressing Compile (or a Recycle) got such a node out; a redeploy, a
        // framework bump, a module update and a fix to the failing code all reached none of them.
        // Measured cost: NodeCompileShaping.AnchorIncludePath was written for 15 types parked on
        // memex-cloud 2026-08-12 and, five days later, #1786 found near enough the same list still
        // parked — the fix shipped and could not reach them.
        //
        // The trigger is the only thing a failure CAN honestly record: the INPUTS the verdict was
        // formed from (framework identity + installed modules + source snapshot), stamped as
        // NodeTypeDefinition.FailedBuildInputs. Live inputs differ from the stamp ⇒ this framework,
        // these modules or these sources have never had their attempt ⇒ take exactly one.
        //
        // 🚨 Bounded three ways, because an unbounded re-drive on a genuinely broken type is a
        // recompile storm on this hub's single-threaded action block:
        //   1. STRUCTURAL, and the one that actually does the work — the flip to Pending stamps the
        //      live token in the SAME Update, so the trigger this kickoff fires on is false the
        //      instant it fires. A reconcile that feeds its own trigger is the #223 write-storm
        //      shape; the stamp is what forecloses it.
        //   2. LOUD — the process-wide ledger (NodeTypeCompileParkRegistry.RecordFailureRedrive)
        //      logs an ERROR naming the path the moment it is re-driven twice for the SAME inputs,
        //      i.e. the moment (1) provably did not hold. Non-convergence must never be quiet.
        //   3. TERMINAL — past MaxAutomaticFailureRedrives the kickoff gives up for this hub's
        //      lifetime and says so, naming the type and the remedy. An explicit Compile refunds it.
        //
        // Level-triggered, NOT Take(1): CurrentSourceVersions is written by the sources watcher
        // AFTER activation, so the source half of the token is not final on the first emission — a
        // one-shot would sample the pre-seed state and miss every source fix. Convergence comes
        // from (1), not from the Rx operator.
        //
        // 🚨 SECOND TRIGGER — a failure formed on an OLDER PLATFORM BUILD (HasFailureFromOlderPlatform).
        // The fw= half of the token is the platform COMPATIBILITY KEY, stable across every build of
        // one major and epoch, so an additive platform change (a new framework type the failing
        // source already uses) moves NOTHING in the token: measured on the control instance
        // 2026-10-09, Hosting/ApprovalInbox failed with CS0246 ClickProgress on 3.0.0-ci.10300 and
        // was never retried by the replica running the build that ships ClickProgress. That trigger
        // covers a type WITH a last good build too (it keeps serving that build until the retry
        // succeeds), and it is bounded the same way: the flip stamps FailedPlatformVersion with the
        // live build, and an older replica never retries a newer build's verdict.
        var livePlatformVersion = LivePlatformVersion;
        // 🚨 A closed type set's refusal is not a build verdict — the older-platform trigger skips
        // it (#6627); see HasFailureFromOlderPlatform.
        var redriveClosedTypeSet = hub.ServiceProvider.IsClosedTypeSet();
        var redriveGivenUp = false;
        bool FailedVerdictWantsRedrive(MeshNode? node) => node?.Content is NodeTypeDefinition def
            && (HasStaleFailureVerdict(def, guards.ModulesHash, hubPath, guards,
                    Volatile.Read(ref staleBuildKickoffSpent) == 1)
                || HasFailureFromOlderPlatform(def, livePlatformVersion, hubPath, redriveClosedTypeSet))
            && !IsStaticOnlyNodeType(node, def);
        var failedVerdictKickoffSub = kickoffStream
            .Where(FailedVerdictWantsRedrive)
            // 🚨 A replica BELOW the package's dependency floor forms no verdict (#6195), so a re-drive
            // it flips would only end at Unavailable ("compile NOT ATTEMPTED") — and each such flip
            // spent one of the automatic attempts, so a mixed-version rollout burned the whole budget
            // and left the type to a human with the Compile button (measured: attempts 8-9 of 8 on a
            // replica one patch below the floor). It waits instead, spending nothing — and the gate sits BEFORE the dedupe, so a trigger it swallowed is not remembered as seen: a replica that
            // meets the floor re-drives the type, and this one does so once its own platform arrives.
            .SelectMany(node => MeetsDependencyFloorHere(hub, hubPath, "failed-verdict re-drive", logger)
                .Where(eligible => eligible)
                .Select(_ => node))
            // Cheap dedupe so an unrelated field edit does not re-enter the body while the flip is
            // still in flight; correctness is the re-check inside the Update lambda, not this.
            //
            // 🚨 #6195 review — the key carries the ATTEMPT, not only the state: see RedriveDedupeKey.
            .DistinctUntilChanged(node => RedriveDedupeKey((NodeTypeDefinition)node!.Content!, guards.ModulesHash))
            // An adoption this process has in flight or recorded wins (AfterThisProcessAdoption): on
            // a platform roll a failure from the previous image is an older-platform trigger, and a
            // flip here while the boot adoption is stamping the type parks it in an untracked
            // partition exactly as the framework-stale kickoff did. In order (Concat), re-judged on
            // the current record, so the body never logs a flip the record no longer asks for.
            .Select(_ => AfterThisProcessAdoption(
                    hub, adoptionRegistry, hubPath, kickoffStream, "Failed-verdict re-drive", logger)
                .Where(FailedVerdictWantsRedrive))
            .Concat()
            .Subscribe(
                node =>
                {
                    if (redriveGivenUp)
                        return;
                    var def = (NodeTypeDefinition)node!.Content!;
                    // The ledger key carries the live BUILD as well as the token: the token alone
                    // is identical across two builds of one compatibility key, so without it the
                    // second build's legitimate attempt would be logged as a non-converging repeat.
                    var liveInputs = BuildInputsToken(guards.ModulesHash, def.CurrentSourceVersions)
                        + $";plat={livePlatformVersion ?? "(unknown)"}";
                    var (forTheseInputs, total) =
                        parkRegistry?.RecordFailureRedrive(hubPath, liveInputs) ?? (1, 1);

                    if (IsNonConvergingRedrive(def, forTheseInputs))
                        logger?.LogError(
                            "Failed-verdict re-drive DID NOT CONVERGE for NodeType {HubPath}: this process has "
                            + "already re-driven it for EXACTLY these compile inputs ({Inputs}) — attempt "
                            + "{Attempt}. The flip to Pending stamps those inputs in the same write, so the "
                            + "trigger cannot legitimately still be true; something is rewriting or dropping "
                            + "FailedBuildInputs. Treat this as a write cycle, not as a slow compile.",
                            hubPath, liveInputs, forTheseInputs);

                    if (total > NodeTypeCompileParkRegistry.MaxAutomaticFailureRedrives)
                    {
                        redriveGivenUp = true;
                        logger?.LogError(
                            "Failed-verdict re-drive GIVING UP on NodeType {HubPath} after {Total} automatic "
                            + "attempt(s) in this process (limit {Limit}). The type stays at "
                            + "{Status} serving its recorded error and NOTHING will retry it automatically "
                            + "until someone requests a build (the Compile button / a fresh release request), "
                            + "which also refunds this budget. Last error: {Error}",
                            hubPath, total, NodeTypeCompileParkRegistry.MaxAutomaticFailureRedrives,
                            def.CompilationStatus, def.CompilationError ?? "(none recorded)");
                        return;
                    }

                    logger?.LogInformation(
                        "Failed-verdict re-drive: NodeType {HubPath} is settled at {Status} (a last good "
                        + "build, if it has one, keeps serving), and its verdict was formed under different "
                        + "compile inputs or an older platform build than the live ones (stamped '{Stamped}', "
                        + "live '{Live}') — flipping CompilationStatus=Pending for "
                        + "ONE fresh attempt ({Attempt} of {Limit} in this process). Recorded error: {Error}",
                        hubPath, def.CompilationStatus,
                        $"{def.FailedBuildInputs ?? "(never stamped)"};plat={def.FailedPlatformVersion ?? "(never stamped)"}",
                        liveInputs, total, NodeTypeCompileParkRegistry.MaxAutomaticFailureRedrives,
                        def.CompilationError ?? "(none recorded)");

                    var redriveAccess = hub.ServiceProvider.GetService<AccessService>();
                    using var systemScope = redriveAccess?.ImpersonateAsSystem();
                    // 🅿️ The park is NOT lifted here (#2260). Admission and flip are one decision
                    // and they commit together, inside the lambda — see ApplyFailedVerdictRedrive.
                    workspace.GetMeshNodeStream()
                        .Update(curr => ApplyFailedVerdictRedrive(
                            curr, hubPath, guards.ModulesHash, parkRegistry, livePlatformVersion,
                            redriveClosedTypeSet, guards, Volatile.Read(ref staleBuildKickoffSpent) == 1))
                        .Subscribe(_ => { },
                            ex => logger?.LogWarning(ex,
                                "Failed-verdict re-drive: Update failed for {HubPath}", hubPath));
                },
                ex => logger?.LogWarning(ex,
                    "Failed-verdict re-drive: stopped on a fault for {HubPath} — a "
                    + "never-compiled failure on this type will not be re-driven until the hub recycles",
                    hubPath));

        // 🚨 …and when the re-drive is deliberately DECLINED, say so ONCE. A type settled at a
        // failure whose verdict was formed under exactly the live inputs is the give-up state of
        // the mechanism above: correct, bounded — and, before this line, completely silent. Nothing
        // anywhere named a NodeType that is broken and will not be retried, which is how thirteen
        // parked types on memex-cloud went unnoticed between the fix that was written for them and
        // the issue that rediscovered them. One line per hub lifetime, naming the type, the error
        // and the remedy.
        var stuckDiagnosticSub = kickoffStream
            .Where(node => node?.Content is NodeTypeDefinition def
                && def.CompilationStatus is CompilationStatus.Error or CompilationStatus.Unavailable
                && string.IsNullOrEmpty(def.LatestAssemblyPath)
                && !IsStaticOnlyNodeType(node, def)
                // Same establishment gate as the re-drive: before the sources watcher has seeded a
                // snapshot the re-drive is merely WAITING, not declining, and reporting that as
                // "stuck" would cry wolf on every cold activation of a broken type.
                && def.CurrentSourceVersions is not null
                && !HasStaleFailureVerdict(def, guards.ModulesHash, hubPath, guards,
                    Volatile.Read(ref staleBuildKickoffSpent) == 1)
                && !HasFailureFromOlderPlatform(def, livePlatformVersion, hubPath, redriveClosedTypeSet))
            .Take(1)
            .Subscribe(
                node =>
                {
                    var def = (NodeTypeDefinition)node!.Content!;
                    // 🚨 SAY WHICH KIND OF STUCK (#3903). "the framework, the installed modules or
                    // its sources" is the right remedy list for a type whose code does not compile;
                    // it is actively misleading for one whose own source nodes are ABSENT, because
                    // two of the three can never help and the reader spends the investigation on
                    // module surfaces. When the coverage says a declared query matched nothing, the
                    // line names the query and narrows the remedy to the one thing that works.
                    if (IsUnconvergableSourceFailure(def, hubPath))
                        logger?.LogWarning(
                            "NodeType {HubPath} is STUCK at {Status} with no compiled assembly, and it "
                            + "CANNOT CONVERGE: {Missing} Nothing will retry it until those source nodes "
                            + "exist (which re-drives it automatically) or someone requests a build — a "
                            + "redeploy or a module update will not, because neither can supply a symbol "
                            + "that lives in a node this mesh does not hold. Error: {Error}",
                            hubPath, def.CompilationStatus,
                            SourceCoverage.Describe(
                                hubPath, def.FailedSourceQueries,
                                def.Sources is { Count: > 0 }
                                    ? def.Sources.Count
                                    : CodeQueryResolver.DefaultSources.Count)
                            ?? "(a declared source query matched no nodes)",
                            def.CompilationError ?? "(none recorded)");
                    else
                        logger?.LogWarning(
                            "NodeType {HubPath} is STUCK at {Status} with no compiled assembly: its verdict was "
                            + "formed under the compile inputs that are live now ({Inputs}), so the automatic "
                            + "re-drive correctly declines and nothing will retry it until the framework, the "
                            + "installed modules or its sources change — or someone requests a build. Error: {Error}",
                            hubPath, def.CompilationStatus,
                            def.FailedBuildInputs ?? "(never stamped)",
                            def.CompilationError ?? "(none recorded)");
                },
                ex => logger?.LogDebug(ex,
                    "Stuck-type diagnostic: own-stream subscription faulted for {HubPath}", hubPath));

        return new CompositeDisposable(
            watcherSub, firstBuildKickoffSub, recoveryKickoffSub, frameworkStaleKickoffSub,
            failedVerdictKickoffSub, stuckDiagnosticSub, onDemandAdoptionSubs);
    }

    /// <summary>
    /// 🚨 <b>Can the adoption three-way be ANSWERED from this record right now?</b> (#2813 for the
    /// absent live fingerprint, #4208 for the source set that has not landed.) ONE definition,
    /// used by the pure judgement itself, by both watchers that decide whether to hand it the
    /// one-shot stamp request, and by the seeder's pre-write decline — so no two of them can
    /// disagree about when the question is answerable, which is the same reason
    /// <see cref="ApplyAdoptedSourceStamp"/> is shared by all three writers.
    ///
    /// <para>Three ways it is answerable, and nothing else is:</para>
    /// <list type="bullet">
    ///   <item><b>No adopted fingerprint</b> — a legacy bundle. The verdict is
    ///     <see cref="BuildProvenance.AdoptedUnverified"/> and it needs no live counterpart.</item>
    ///   <item><b>The two fingerprints are EQUAL</b> — a match is a match, including the honest
    ///     empty==empty of a type that genuinely compiles from no sources at all.</item>
    ///   <item><b>A declared source query MATCHED something</b> — <paramref name="liveSources"/>
    ///     is non-empty, so a disagreement is a measurement of the sources this mesh holds rather
    ///     than the absence of one.</item>
    /// </list>
    ///
    /// <para>🚨 <b>The witness is the SNAPSHOT, not the fingerprint</b>, and that distinction is
    /// load-bearing. The empty fold is not a reliable proxy for "no source matched": the tick
    /// snapshot counts every matched node, while the fingerprint is folded over
    /// <c>NodeCompileShaping.CollectCompileSources</c>, which deliberately DROPS executable cells
    /// and blank files. A type whose only matched node is one of those has an established source
    /// set and an empty-fold fingerprint — reading the hash as the witness would defer its
    /// adoption indefinitely, trading #4208's park for a permanent hold. "Did any declared query
    /// match a node?" is the question #4208 is actually about ("MISSING SOURCES: 3 of 3 declared
    /// source queries matched NO nodes on this mesh"), and the snapshot is the thing that answers
    /// it.</para>
    ///
    /// <para>🚨 <b>False means DEFER, never refuse.</b> The stamp request is one-shot: answering
    /// it from a source set nobody established spends the only chance to refuse and records a
    /// verdict nobody measured. The two unanswerable states — the fingerprint not published yet
    /// (#2813) and the sources not imported yet (#4208) — are both expected to end in the same
    /// event, the sources watcher's next publication, which fulfils the standing request in the
    /// same write it establishes the value from.</para>
    ///
    /// <para><b>Residue, named rather than assumed.</b> A source set that is empty because it was
    /// DELETED (rather than not yet imported) is indistinguishable from here — no witness anybody
    /// holds separates them — so its stamp request stays standing indefinitely. That is bounded
    /// and benign: the adopted build keeps serving, <c>CompiledSources</c> and
    /// <c>CurrentSourceVersions</c> are both empty so <c>IsDirty</c> is false, nothing recompiles
    /// and nothing parks, and <see cref="ApplyAdoptedSourceStampAndReport"/> logs a Warning naming
    /// the type on every judgement attempt. The alternative — refusing on an absence — is what
    /// #4208 measured: a compile against nothing, CS0246s about correct code, and a parked type.
    /// </para>
    ///
    /// <para>🚨 <b>#4280 — the same deferral one step further: a PARTIAL live set.</b> The empty
    /// witness above covers a type activated before ANY of its sources landed; the Reinsurance
    /// gate (run 34804118498) measured the type activated 1.7 s into a 6.7 s install, with 8 of
    /// the 14 files its bundle names on the mesh. Every declared query had matched something, so
    /// the snapshot witness said "judgeable", the fingerprints disagreed (of course — six files
    /// short), the build went StaleAdopted and a compile of the 8-file set was dispatched, failed
    /// CS0246 on names declared in the six still landing, and parked. The affected set was a
    /// different one on every run, and included types the repo does not own: an install-order
    /// race, not a property of any type. So the bundle now carries the PATHS it was built from
    /// (<see cref="NodeTypeDefinition.AdoptedSourcePaths"/>), and while any of them is absent
    /// from the live snapshot the judgement is deferred exactly as the empty case is: the request
    /// stays standing, the next publication — the one carrying the last arrival — judges it, and
    /// nothing is dispatched off a set still being written.</para>
    ///
    /// <para><b>Its residue, also named.</b> A path DELETED upstream after the bundle was baked is
    /// absent from the live set forever. Across a module-version move that is now judged rather
    /// than deferred (see the overload taking the module versions — the 2026-11-28
    /// <c>Crm/Counterparty</c> measurement showed the bound below does NOT hold, because the
    /// release's non-forced compile re-adopts the same bundle). Within one release the judgement
    /// still defers for as long as that bundle stands. It is bounded by the install's own release request: that fold re-judges
    /// after the install completes and, on a mesh that compiles module content, an
    /// <c>IsDirty</c> record compiles the live (complete) set and replaces the adopted build; on
    /// a mesh that does not, the adopted build keeps serving as it would have as StaleAdopted —
    /// the same bytes, minus the notification — until the bundle for the commit that deleted the
    /// file arrives, which names a set the live one covers.</para>
    /// </summary>
    /// <param name="def">The owner's own definition.</param>
    /// <param name="liveSources">The live source snapshot to judge against — the value
    /// <see cref="ApplyAdoptedSourceStamp"/> is about to write, or
    /// <see cref="NodeTypeDefinition.CurrentSourceVersions"/> for a caller that only observes.</param>
    internal static bool CanJudgeAdoption(
        NodeTypeDefinition def, IReadOnlyDictionary<string, long>? liveSources)
        => CanJudgeAdoption(
            def.AdoptedSourceFingerprint, def.CurrentSourceFingerprint, liveSources,
            def.AdoptedSourcePaths, def.AdoptedSourceIncludes, def.CurrentSourceIncludes,
            def.AdoptedModuleVersion, def.CurrentModuleVersion);

    /// <summary>
    /// 🚨 #4280 (second finding on #4293) — the <c>@@</c>-include paths the adopted bytes were
    /// compiled with that the owner has NOT resolved as present yet. The include half of
    /// <see cref="SourcePathsNotYetLive"/>: an include is matched by no source query, lands as
    /// its own node, and until it does the include reader answers ABSENT — an answer that
    /// shortens the live fold, so the fingerprints differ for an arrival, not a move. Empty when
    /// the bundle recorded no includes; ALL of them when the owner has not published
    /// <see cref="NodeTypeDefinition.CurrentSourceIncludes"/> yet (the fingerprint and the list
    /// are written together, so "not published" is "not computed", never "none present").
    /// </summary>
    internal static IReadOnlyList<string> SourceIncludesNotYetLive(
        IReadOnlyCollection<string>? adoptedSourceIncludes,
        IReadOnlyCollection<string>? currentSourceIncludes)
    {
        if (adoptedSourceIncludes is not { Count: > 0 })
            return [];
        if (currentSourceIncludes is null)
            return adoptedSourceIncludes.ToList();
        var present = new HashSet<string>(currentSourceIncludes, StringComparer.OrdinalIgnoreCase);
        return adoptedSourceIncludes.Where(p => !present.Contains(p)).ToList();
    }

    /// <summary>
    /// 🚨 #4280 — the source paths the adopted bytes were built from that the live snapshot does
    /// NOT hold yet: the set that makes a differing fingerprint an install in flight rather than a
    /// measurement. Empty when the bundle recorded no paths (a legacy producer — nothing to wait
    /// for) or when every path is present. Ordinal-ignore-case on the path, the same equivalence
    /// <c>NodeCompileShaping.CollectCompileSources</c> deduplicates on, so a producer and a
    /// consumer that spell a path differently cannot hold each other hostage.
    /// </summary>
    internal static IReadOnlyList<string> SourcePathsNotYetLive(
        IReadOnlyCollection<string>? adoptedSourcePaths,
        IReadOnlyDictionary<string, long>? liveSources)
    {
        if (adoptedSourcePaths is not { Count: > 0 })
            return [];
        if (liveSources is not { Count: > 0 })
            return adoptedSourcePaths.ToList();
        var live = new HashSet<string>(liveSources.Keys, StringComparer.OrdinalIgnoreCase);
        return adoptedSourcePaths.Where(p => !live.Contains(p)).ToList();
    }

    /// <summary>
    /// 🚨 #4280 — fires once for each adopted <c>@@</c>-include the owner has NOT resolved as
    /// present, when that include LANDS. Read off the hub's own record
    /// (<see cref="NodeTypeDefinition.AdoptedSourceIncludes"/> minus
    /// <see cref="NodeTypeDefinition.CurrentSourceIncludes"/>), re-derived whenever the record
    /// changes, and watched through a synced <c>path:</c> query per include — empty while the node
    /// is absent, the node when it lands — never a point read on an absent path (the storm shape
    /// <c>MeshNodeStreamCache</c>'s breaker exists for). Nothing missing ⇒ nothing subscribed. The
    /// sources watcher merges these arrivals into its own trigger so the fingerprint stage re-runs
    /// over the current source set; see the call site for why the source queries cannot see them.
    /// </summary>
    internal static IObservable<Unit> AdoptedIncludeArrivals(
        IWorkspace workspace,
        IObservable<MeshNode?> ownStream,
        AccessService? accessService,
        string hubPath)
        => ownStream
            .Select(node => node?.Content as NodeTypeDefinition)
            .Select(d => d is null
                ? (IReadOnlyList<string>)[]
                : SourceIncludesNotYetLive(d.AdoptedSourceIncludes, d.CurrentSourceIncludes))
            .DistinctUntilChanged(missing => string.Join("\n", missing))
            .Select(missing => missing.Count == 0
                ? Observable.Never<Unit>()
                // Read as System for the same reason the source-set read is: a per-user read of a
                // node UNDER this NodeType routes a permission check back into this activation.
                // RunAsSystem, never Observable.Using(ImpersonateAsSystem, …) — that shape opens the
                // AsyncLocal scope on the subscribing thread and disposes it wherever the work
                // terminates, leaving the subscriber impersonated (#1790; the ratchet guard
                // refuses a new site of it).
                : accessService.RunAsSystem(() => missing
                    .Select(path => workspace
                        .GetQuery($"nodetype-include-arrival:{hubPath}:{path}", $"path:{path}")
                        .Where(items => items.Any())
                        .Take(1)
                        .Select(_ => Unit.Default))
                    .MergeInline()))
            .Switch();

    /// <summary>
    /// <see cref="CanJudgeAdoption(NodeTypeDefinition, IReadOnlyDictionary{string, long})"/> for a
    /// caller whose producer fingerprint is NOT on the record yet.
    ///
    /// <para>🚨 The seeder's pre-write decline is exactly that caller, and reading
    /// <c>AdoptedSourceFingerprint</c> off the observed node there is a silent no-op: at pre-write
    /// time the adoption has not happened, so that field is null, the legacy-bundle row answers
    /// "judgeable", and the decline fires on the very absence it was meant to defer on. The
    /// producer's value is the BUNDLE's, and it arrives as an argument.</para>
    /// </summary>
    /// <param name="adoptedFingerprint">What the producer says these bytes were built from.</param>
    /// <param name="liveFingerprint">The owner's published
    /// <see cref="NodeTypeDefinition.CurrentSourceFingerprint"/>.</param>
    /// <param name="liveSources">The live source snapshot — the witness.</param>
    internal static bool CanJudgeAdoption(
        string? adoptedFingerprint,
        string? liveFingerprint,
        IReadOnlyDictionary<string, long>? liveSources)
        => CanJudgeAdoption(adoptedFingerprint, liveFingerprint, liveSources, adoptedSourcePaths: null);

    /// <summary>
    /// <see cref="CanJudgeAdoption(string, string, IReadOnlyDictionary{string, long})"/> with the
    /// producer's source PATHS as the third witness (#4280): a live set that is short of a path
    /// the bundle was built from is still ARRIVING, and the judgement waits for it. Null paths —
    /// a legacy producer — fall back to the two-witness rule unchanged.
    /// </summary>
    internal static bool CanJudgeAdoption(
        string? adoptedFingerprint,
        string? liveFingerprint,
        IReadOnlyDictionary<string, long>? liveSources,
        IReadOnlyCollection<string>? adoptedSourcePaths)
        => CanJudgeAdoption(adoptedFingerprint, liveFingerprint, liveSources, adoptedSourcePaths,
            adoptedSourceIncludes: null, currentSourceIncludes: null);

    /// <summary>
    /// <see cref="CanJudgeAdoption(string, string, IReadOnlyDictionary{string, long}, IReadOnlyCollection{string})"/>
    /// with the <c>@@</c>-include halves as well (#4280): the includes the bundle was compiled
    /// with must all be among the includes the owner resolved as present, or the live fold is
    /// short of an arrival and the judgement waits. Null adopted includes — a legacy producer —
    /// skip the include witness.
    /// </summary>
    internal static bool CanJudgeAdoption(
        string? adoptedFingerprint,
        string? liveFingerprint,
        IReadOnlyDictionary<string, long>? liveSources,
        IReadOnlyCollection<string>? adoptedSourcePaths,
        IReadOnlyCollection<string>? adoptedSourceIncludes,
        IReadOnlyCollection<string>? currentSourceIncludes)
        => CanJudgeAdoption(adoptedFingerprint, liveFingerprint, liveSources, adoptedSourcePaths,
            adoptedSourceIncludes, currentSourceIncludes,
            adoptedModuleVersion: null, currentModuleVersion: null);

    /// <summary>
    /// <see cref="CanJudgeAdoption(string, string, IReadOnlyDictionary{string, long}, IReadOnlyCollection{string}, IReadOnlyCollection{string}, IReadOnlyCollection{string})"/>
    /// with the two MODULE VERSIONS as the witness that tells an ARRIVAL from a DELETION.
    ///
    /// <para>🚨 The #4280 path witness reads a bundle path that is absent from the live set as "the
    /// install is still writing it". That holds only while the bundle and the live source are the
    /// SAME release. When the live source is a strictly NEWER module release than the bundle, a
    /// path the bundle names and the live set lacks was deleted or renamed by that newer release:
    /// it will never land, so waiting for it deferred the judgement for as long as that bundle
    /// stood — every release request re-adopted the old bytes as <c>AdoptedVerified</c>, nothing
    /// compiled the live source, and a recycle re-bound the same build. Measured on the company
    /// instance, 2026-11-28: <c>Crm/Counterparty</c> served the 4.0.10 bundle over 4.2 source
    /// through two provisions, because 4.2 renamed two shared sources the 4.0.10 bundle names.
    /// So across a version move the path witness and the include-presence witness are skipped and
    /// the fingerprints are judged (an include closure the owner has not computed yet still
    /// defers — that is "unknown", not "absent"); a same-release race (#4280's measurement) still
    /// defers exactly as before.</para>
    /// </summary>
    /// <param name="adoptedFingerprint">What the producer says these bytes were built from.</param>
    /// <param name="liveFingerprint">The owner's published live fingerprint.</param>
    /// <param name="liveSources">The live source snapshot — the witness.</param>
    /// <param name="adoptedSourcePaths">The paths the bundle was built from, or null (legacy).</param>
    /// <param name="adoptedSourceIncludes">The includes the bundle was compiled with, or null.</param>
    /// <param name="currentSourceIncludes">The includes the owner resolved as present, or null.</param>
    /// <param name="adoptedModuleVersion">The bundle's module version, or null when unknown.</param>
    /// <param name="currentModuleVersion">The live source's module version, or null when unknown.</param>
    internal static bool CanJudgeAdoption(
        string? adoptedFingerprint,
        string? liveFingerprint,
        IReadOnlyDictionary<string, long>? liveSources,
        IReadOnlyCollection<string>? adoptedSourcePaths,
        IReadOnlyCollection<string>? adoptedSourceIncludes,
        IReadOnlyCollection<string>? currentSourceIncludes,
        string? adoptedModuleVersion,
        string? currentModuleVersion)
    {
        if (adoptedFingerprint is not { Length: > 0 } adopted)
            return true;
        if (liveFingerprint is not { Length: > 0 } live)
            return false;
        if (string.Equals(adopted, live, StringComparison.Ordinal))
            return true;
        if (liveSources is not { Count: > 0 })
            return false;
        // #4280 — the fingerprints differ and something matched: was the live set COMPLETE when
        // it was measured? Both halves — the query-resolved paths and the include closure —
        // ordered after the equality check for the same reason the empty witness is: an honest
        // match is an honest match whatever the lists say.
        // Across a version move an absent path or include is a DELETION by the newer release, so
        // neither witness waits for it — except an include closure the owner has not computed yet
        // (null), which says nothing about presence and still defers.
        if (BundleIsAnOlderRelease(adoptedModuleVersion, currentModuleVersion))
            return adoptedSourceIncludes is not { Count: > 0 } || currentSourceIncludes is not null;
        return SourcePathsNotYetLive(adoptedSourcePaths, liveSources).Count == 0
               && SourceIncludesNotYetLive(adoptedSourceIncludes, currentSourceIncludes).Count == 0;
    }

    /// <summary>
    /// Whether the live source is a strictly newer module release than the bundle — the one case in
    /// which a bundle path absent from the live set is a DELETION by that release rather than an
    /// arrival still in flight. Unknown on either side is not newer, so the #4280 deferral stands.
    /// </summary>
    internal static bool BundleIsAnOlderRelease(string? adoptedModuleVersion, string? currentModuleVersion)
        => ReleaseCoreOf(currentModuleVersion) is { } current
           && ReleaseCoreOf(adoptedModuleVersion) is { } adopted
           && current.CompareTo(adopted) > 0;

    /// <summary>MAJOR.MINOR.PATCH of a module version with absent components read as 0 — a source
    /// root declares the series (<c>4.2</c>) while a bundle carries the release (<c>4.2.0</c>), and
    /// <see cref="Version"/> alone orders <c>4.2</c> below <c>4.2.0</c>. Prerelease and build
    /// metadata are ignored; an unparsable value is unknown (null).</summary>
    private static (int Major, int Minor, int Patch)? ReleaseCoreOf(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;
        var parts = version.Split('-', '+')[0].Split('.');
        if (parts.Length is < 1 or > 3)
            return null;
        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
                return null;
        return (numbers[0], numbers[1], numbers[2]);
    }

    /// <summary>
    /// THE adopted-build source stamp (#1834), as a PURE function — and, since #2813, the place
    /// the adoption is CHECKED rather than merely asserted.
    ///
    /// <para>The stamp sets <see cref="NodeTypeDefinition.CompiledSources"/> to the owner's live
    /// <paramref name="snapshot"/> and consumes the request that asked for it, so the two
    /// dictionaries are the SAME content and <see cref="NodeTypeDefinition.IsDirty"/> is false by
    /// construction — which is what <c>InstallReleaseRequestWatcher</c>'s "satisfied by the
    /// existing current build" branch requires, and what makes an adoption stick.</para>
    ///
    /// <para>🚨 <b>That post-condition is also how an adopted build lied.</b> It makes the
    /// staleness detector read clean whether or not the bytes have anything to do with the live
    /// source — the detector is not broken, it is answering a question this write already answered
    /// for it. A GitSync <c>update</c> adopted a prebuilt built from older source than the commit
    /// it had just pulled, reported <c>Succeeded</c>, and the stale code destroyed four client
    /// documents' bodies, one unrecoverable (#2813). So the stamp is now conditional on the
    /// producer's recorded source fingerprint:</para>
    ///
    /// <list type="table">
    ///   <item><term>fingerprint present, MATCHES the live one</term><description>stamp;
    ///     <see cref="BuildProvenance.AdoptedVerified"/></description></item>
    ///   <item><term>fingerprint present, DISAGREES</term><description>🚨 refuse — no stamp, flip
    ///     <see cref="CompilationStatus.Pending"/> to compile the live source;
    ///     <see cref="BuildProvenance.AdoptionRefused"/></description></item>
    ///   <item><term>absent (a legacy bundle, or the owner's own not computed yet)</term>
    ///     <description>stamp — provenance is UNKNOWN, not proven stale;
    ///     <see cref="BuildProvenance.AdoptedUnverified"/>. 🚨 Except a legacy bundle whose module
    ///     version is OLDER than the live source's: that is proven behind, and takes the version
    ///     rule below (<see cref="BuildProvenance.StaleAdopted"/> within the stale-adoption bound,
    ///     refused past it)</description></item>
    ///   <item><term>🚨 present and DISAGREEING, but NOT ONE declared source query has matched a
    ///     node on this mesh (#4208)</term><description>DEFER — the record is returned untouched,
    ///     so the one-shot stamp request is left STANDING and the sources watcher's next
    ///     publication judges it. See
    ///     <see cref="CanJudgeAdoption(NodeTypeDefinition, IReadOnlyDictionary{string, long})"/>
    ///     </description></item>
    /// </list>
    ///
    /// <para>Pure so all three rows are unit-testable with no hub, no mesh and no timing, and
    /// shared by all three writers that may fulfil the request (the sources watcher's publication,
    /// the release-request dispatch, and the standalone
    /// <see cref="InstallAdoptedSourceStampWatcher"/>) — one stamp shape, so two of them can never
    /// disagree about what "adopted and current" means, and turning assert into check here fixes
    /// all three at once.</para>
    /// </summary>
    /// <param name="def">The owner's own definition.</param>
    /// <param name="snapshot">The owner's live source snapshot
    /// (<see cref="NodeTypeDefinition.CurrentSourceVersions"/>, or the value about to be written
    /// into it in this same update).</param>
    /// <param name="modulesHash">The installed-module fingerprint the REFUSAL branch's Pending
    /// dispatch is stamped with (#3390). Defaulted because the two verifying branches never
    /// dispatch anything, and because omitting it degrades in the SAFE direction: the token then
    /// reads <c>mod=(none)</c>, which cannot match a request's token built from a real hash, so the
    /// request PARKS exactly as an unstamped flip made it park.</param>
    /// <param name="maxMinorVersionsBehind">The stale-adoption bound (Systemorph/Memex#668,
    /// <see cref="StaleAdoptionBound"/>): a version-compatible build more than this many MINOR
    /// versions behind the current source is REFUSED rather than kept serving. Negative disables
    /// the bound. Defaulted to the platform default so a pure caller (a test) gets the production
    /// rule; the reporting wrapper passes the mesh's configured value.</param>
    internal static NodeTypeDefinition ApplyAdoptedSourceStamp(
        NodeTypeDefinition def,
        IReadOnlyDictionary<string, long> snapshot,
        bool canCompileLocally,
        string? modulesHash = null,
        int maxMinorVersionsBehind = StaleAdoptionBound.DefaultMaxMinorVersionsBehind)
    {
        var stamped = def with
        {
            CompiledSources = snapshot as System.Collections.Immutable.ImmutableDictionary<string, long>
                              ?? System.Collections.Immutable.ImmutableDictionary
                                  .CreateRange(snapshot),
            RequestedSourceStampAt = null,
            // #6832 — every verdict below either lifts a hold (adopted, verified or not), dispatches
            // a compile, or re-states the hold with its own reason.
            DeliveryHoldReason = null,
        };

        // ── #2813 — the three-way. ─────────────────────────────────────────────────────────────
        // The producer's fingerprint is a CONTENT hash of the sources the bytes were built from;
        // CurrentSourceFingerprint is the same shape over the live set. Both are on the node, so
        // this stays pure.
        // 🚨 A LEGACY bundle of a module release OLDER than the live source is not "provenance
        // unknown": its own version says the source moved past it. Measured on a client test
        // instance (2026-11-29): a fingerprint-less 4.3.0 bundle replaced a held 4.4.0 build and
        // this branch stamped it AdoptedUnverified, no stale-adoption bound, no hold, while the
        // record's current module version read 4.4.0. Such a bundle takes the #3583 version rule
        // below exactly as a fingerprint mismatch does: StaleAdopted within the bound (honest,
        // held, a compile dispatched where one may run), refused past it or across a MAJOR.
        var legacyBehindTheSource = def.AdoptedSourceFingerprint is not { Length: > 0 }
            && BundleIsAnOlderRelease(def.AdoptedModuleVersion, def.CurrentModuleVersion);
        if (!legacyBehindTheSource)
        {
            if (def.AdoptedSourceFingerprint is not { Length: > 0 } adopted)
                // LEGACY bundle — no fingerprint, so provenance is UNKNOWN, not proven stale.
                //
                // 🚨 It KEEPS the stamp, deliberately. Withholding it would make every legacy-bundle
                // type IsDirty on arrival, which stops InstallReleaseRequestWatcher's "satisfied by the
                // existing current build" branch (it requires !IsDirty) from ever absorbing — so every
                // install would recompile everything, the 43 activations / 13.5 s of boot the prebuilt
                // lane exists to remove. On a Modules:RequirePrebuilt mesh it is worse than slow: a
                // local compile is refused by design, so not stamping would PARK every legacy-bundle
                // type. That is the outage refusing unproven bundles was rejected to avoid, arriving
                // through a different door. The requirement here is VISIBILITY, not refusal: the stamp
                // stays and the provenance says it was never earned.
                return stamped with { BuildProvenance = BuildProvenance.AdoptedUnverified };

            if (def.CurrentSourceFingerprint is not { Length: > 0 } live)
                // The owner has an adopted fingerprint but has not computed its own yet (the sources
                // watcher publishes both in one write, so this is the pre-publication window). Not a
                // mismatch — nothing has been compared. Treat exactly as unknown rather than refusing
                // on an absence, which is the INCONCLUSIVE lesson from the emit canary (#890): a probe
                // must not answer its scariest branch on its own inability to run.
                return stamped with { BuildProvenance = BuildProvenance.AdoptedUnverified };

            if (string.Equals(adopted, live, StringComparison.Ordinal))
                return stamped with { BuildProvenance = BuildProvenance.AdoptedVerified };

            // ── #4208 — THE FINGERPRINTS DIFFER, BUT THE LIVE ONE ESTABLISHES NOTHING. ─────────────
            // An EMPTY compile input folds to a perfectly well-formed 16-character value, so the
            // absence guard above — `is not { Length: > 0 }` — accepts it, and every branch below then
            // reads "not one of this NodeType's sources is on this mesh" as "the source MOVED past
            // these bytes". Those are different sentences: the second is a measurement, the first is
            // the absence of one. Measured on MeshWeaver.Reinsurance#204 (2026-09-13): the bake's
            // assembly for Reinsurance/AggregateSection was adopted and judged 2 ms later against
            // e3b0c44298fc1c14 — the empty fold — because the type sorts ahead of the
            // Reinsurance/Source/* nodes its shared=@… queries read and they had not been written yet.
            // The refusal dispatched a compile; that compile ran with 3 of 3 declared queries matching
            // NO nodes and parked the type on CS0246s about code nothing is wrong with.
            //
            // 🚨 It returns `def` — NOT `stamped` — so RequestedSourceStampAt is LEFT STANDING. That is
            // the whole fix, and it is the same shape as the #3129 leaving-owner decline: the judgement
            // is DEFERRED, not spent. The request is one-shot, so consuming it here would record a
            // verdict from an empty set and close the question for good. Leaving it standing makes the
            // wait REACTIVE with nothing added: the sources watcher re-publishes the full set on every
            // source arrival (a live synced query, no timer and no poll), and that publication fulfils
            // the standing request in the same write — at which point the fingerprints agree and the
            // adoption verifies, exactly as it does for every sibling that activates after its sources.
            //
            // Nothing is stranded meanwhile: CompiledSources and CurrentSourceVersions are both empty,
            // so IsDirty is false and the install's release request is satisfied by the adopted build
            // instead of compiling it.
            //
            // Ordered AFTER the equality check on purpose — a type that genuinely compiles from no
            // sources carries the empty fold on BOTH sides, and that is an honest match, which is
            // exactly what CanJudgeAdoption's middle clause says.
            if (!CanJudgeAdoption(def, snapshot))
                return def;
        }

        // ── #3583 — the fingerprints DIFFER: the source MOVED past these bytes. Whether the bytes
        // may keep serving is NOT the fingerprint's call any more; it is MODULE VERSION
        // COMPATIBILITY's (the portal owner's rule, 2026-09-09). Same MAJOR — or versions nobody
        // recorded — keeps the build serving as StaleAdopted: honest (CompiledSources cleared, so
        // IsDirty reads true; the page names both versions and says a bundle is awaited), never
        // dead. On a mesh that compiles module content the live source is still compiled (Pending
        // through the one door) — the build serves meanwhile; on one that does not, the record
        // settles Ok right here. Only a MAJOR bump reaches the refusal below.
        //
        // Why: on 2026-09-09 a one-line CSS change to Essentials/Email, synced 35 minutes after
        // merging while the only bundle for the portal's identity predated it, took the refusal
        // branch and left every page of the type dead for the afternoon. The refusal was right
        // about the bytes and wrong about the consequence.
        //
        // 🚨 Systemorph/Memex#668 — …and only WITHIN THE STALE-ADOPTION BOUND. Same MAJOR said
        // nothing about how far: a Hosting/InstanceAction build at 1.29.7 served over source at
        // 1.56, twenty-seven minors and a signing-key change behind, with no alarm. Past the bound
        // the build takes the refusal below exactly as a MAJOR bump does, with its own notice.
        var tooFarBehind = StaleAdoptionBound.Exceeds(
            def.AdoptedModuleVersion, def.CurrentModuleVersion, maxMinorVersionsBehind);
        if (!tooFarBehind
            && !ModuleVersionCompatibility.Refuses(def.AdoptedModuleVersion, def.CurrentModuleVersion))
        {
            var serving = def with
            {
                RequestedSourceStampAt = null,
                BuildProvenance = BuildProvenance.StaleAdopted,
                CompiledSources = null,
                DeliveryHoldReason = null,
            };
            if (canCompileLocally)
                return DispatchPending(serving, modulesHash, snapshot);
            // A compile claim already standing on the record (a stray Pending the park will
            // answer, or a Compiling from before the flag was set) is not clobbered — this row
            // only settles a record that is not in flight.
            return serving.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling
                ? serving
                : serving with
                {
                    DispatchedBuildInputs = null,
                    CompilationStatus = CompilationStatus.Ok,
                    CompilationError = null,
                    // #4469 — cleared wherever the error text is (Copilot review).
                    CompilationImportRefusals = null,
                    // #6832 — the hold says why on the record, since an Ok record carries no error.
                    DeliveryHoldReason = BuildDeliveryHold.ServingNotice(serving, RequirePrebuiltGateReason),
                };
        }

        // 🚨 REFUSED — the only hard fail, and the one this whole mechanism exists for. The bundle
        // states which sources it was built from and they are NOT the ones this mesh holds, AND
        // the module MAJOR differs — a declared incompatibility — so the bytes are last week's
        // code over today's data (#2813: four client documents' bodies lost, one unrecoverable).
        // Do NOT stamp CompiledSources — that write is what makes IsDirty false by construction
        // and is precisely the lie — and drive a real local compile of the live source by flipping
        // Pending. The request is still consumed so it cannot re-fire.
        //
        // The refusal is recorded on the node rather than only logged: a reader must be able to see
        // that the assembly currently serving was rejected, not merely that a compile is pending.
        // 🚨 The Pending flip goes through the ONE door (#3390) so the dispatch records what it is
        // for. The source half is `snapshot` — the LIVE set this refusal is driving a compile of —
        // never def.CurrentSourceVersions, which on the sources-watcher path is still the value
        // this same write is replacing.
        var refused = DispatchPending(def, modulesHash, snapshot) with
        {
            RequestedSourceStampAt = null,
            BuildProvenance = BuildProvenance.AdoptionRefused,
            DeliveryHoldReason = null,
            // 🚨 CLEARED, not merely "not stamped". Seed does NOT clear CompiledSources, so a type
            // that had previously COMPILED here carries a snapshot matching CurrentSourceVersions
            // straight into the refusal — and IsDirty would read FALSE while BuildProvenance reads
            // AdoptionRefused. That contradictory record is the same unearned claim this function
            // exists to remove, one step along: "my compiled sources are current" about bytes that
            // were explicitly rejected. It matters most exactly where it is least visible — if the
            // compile dispatched below never completes (the process dies, or RequirePrebuilt parks
            // it), that false !IsDirty is the state the node is LEFT in. ApplyCompileFailure sets
            // the same field to null for the same reason.
            CompiledSources = null,
        };

        // 🚨 …AND WHETHER THE REJECTED BYTES KEEP SERVING IS CONDITIONAL ON THIS MESH BEING ABLE TO
        // REPLACE THEM. Seed has already stamped the adopted build's assembly coordinates, so doing
        // nothing here leaves proven-stale code executing. The two answers are wrong in opposite
        // directions, and the fork is decidable right here rather than by assuming how a flag is set
        // on some mesh we cannot see:
        //
        //   canCompileLocally  -> CLEAR the coordinates. #2813 is a data-loss issue and stale bytes
        //     EXECUTING is what destroyed the documents; the Pending flip above has already
        //     dispatched a fresh compile, so the type is unserviceable for seconds. "Marked and
        //     still serving" is exactly the state that let an armed control-plane node fire pre-fix
        //     code unattended.
        //
        //   !canCompileLocally -> KEEP them (Modules:RequirePrebuilt refuses a local compile by
        //     design, so clearing would leave the type with NO assembly at all, INDEFINITELY - an
        //     outage with no recovery path, self-inflicted by a guard). The execute-time gate
        //     (#2820) is what stops them RUNNING. The caller logs Critical naming the node, because
        //     on such a mesh nothing this process can do will fix it and a human has to rebake.
        //     🚨 #3583 — and the record settles UNAVAILABLE with the "incompatible, awaiting
        //     bundle" notice, NOT Pending: a Pending on such a mesh only parks, and a park used to
        //     mean Error — a Roslyn verdict on code nothing is wrong with, which the readiness gate
        //     read as a regression. Nothing is known to be wrong with the source; a bundle is
        //     awaited.
        //
        // 🚨 Do NOT collapse this to "RequirePrebuilt is unset everywhere". It is measured absent on
        // memex and memex-cloud, and #2194 item 3 records the same - that is TWO instances, and says
        // nothing about fabrikam, initech, local installs, or any external instance the registry serves.
        // Configuration lives on AKS in places this repo has never heard of (Memex#148).
        //
        // 🚨 Memex#668 — a refusal ON THE BOUND names itself on the node in both branches: the
        // record says WHICH rule refused the bytes and by how much, so a reader of the type does not
        // have to infer it from two version fields. (A MAJOR-bump refusal on a compiling mesh keeps
        // its pre-#668 shape: the dispatched compile's own verdict is the next thing it reads.)
        // 🚨 #8936 — the refusal sentence is written HERE, outside the Pending-only gate settle that
        // stamps the keyed form, and on a mesh that cannot compile the record settles straight to
        // Unavailable and never passes that settle. So the keyed text is stamped on this write too,
        // against the same bound, or a German viewer reads the whole notice in English.
        return BuildDeliveryHold.StampErrorText(canCompileLocally
            ? refused with
            {
                // The exact pair HasUsableBuild reads, plus the served-build identity - leaving the
                // MVID would name bytes nothing serves.
                LatestAssemblyCollection = null,
                LatestAssemblyPath = null,
                LatestAssemblyMvid = null,
                CompilationError = tooFarBehind
                    ? BuildDeliveryHold.TooFarBehindNotice(refused, maxMinorVersionsBehind)
                    : refused.CompilationError,
            }
            : refused with
            {
                // Same in-flight guard as the StaleAdopted row: a standing compile claim is
                // left for its own driver to settle.
                DispatchedBuildInputs = def.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling
                    ? def.DispatchedBuildInputs
                    : null,
                CompilationStatus = def.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling
                    ? def.CompilationStatus
                    : CompilationStatus.Unavailable,
                CompilationError = tooFarBehind
                    ? BuildDeliveryHold.TooFarBehindNotice(refused, maxMinorVersionsBehind)
                    : BuildDeliveryHold.IncompatibleNotice(refused),
                // #6832 — the same sentence, in the one field a held record is read for, plus
                // the gate that stops a replacement compile on this mesh (as the stale-but-serving
                // branch names it): without it the reason says why the old build cannot run but
                // not why no new one is built.
                DeliveryHoldReason = tooFarBehind
                    ? BuildDeliveryHold.TooFarBehindNotice(refused, maxMinorVersionsBehind, RequirePrebuiltGateReason)
                    : BuildDeliveryHold.IncompatibleNotice(refused, RequirePrebuiltGateReason),
            }, gateReason: null, gateText: null, maxMinorVersionsBehind);
    }

    /// <summary>The gate a <c>Modules:RequirePrebuilt</c> hold names in its
    /// <see cref="NodeTypeDefinition.DeliveryHoldReason"/> (#6832): why no replacement compile runs.</summary>
    private static readonly string RequirePrebuiltGateReason =
        PrebuiltAssemblySeeder.RequirePrebuiltConfigKey + "=true: this mesh does not compile module content";

    /// <summary>
    /// <see cref="ApplyAdoptedSourceStamp"/> plus the two things a pure function cannot do: resolve
    /// whether THIS mesh may compile locally, and say so when an adoption is refused on a mesh that
    /// cannot replace the rejected bytes.
    ///
    /// <para>🚨 The <c>Critical</c> level on the <c>RequirePrebuilt</c> branch is not severity
    /// inflation. On such a mesh a refused adoption is terminal by construction — the local compile
    /// that would replace the bytes is refused by design — so the type keeps serving code this
    /// process has PROVEN is not built from the live source, and no amount of waiting or retrying
    /// changes that. Only a human rebaking the package does. That is the same class of statement
    /// <c>DbVersionGate</c> makes when a portal is ahead of its schema.</para>
    /// </summary>
    internal static NodeTypeDefinition ApplyAdoptedSourceStampAndReport(
        NodeTypeDefinition def,
        IReadOnlyDictionary<string, long> snapshot,
        IMessageHub hub,
        string hubPath,
        ILogger? logger)
    {
        // 🚨 #3129 — A LEAVING OWNER JUDGES NOTHING. Every branch below either stamps the record
        // or, on a refusal, CLEARS the assembly coordinates and flips Pending — a Roslyn compile
        // dispatched on THIS hub. On a pod under SIGTERM (a 30-minute grace period, circuits still
        // held) that compile's result write is the one its own flush bound NACKs, so the type is
        // left with no coordinates on a node every other generation shares: the healthy pods'
        // instances sit on the fallback card until the 120 s self-heal fires. The request is left
        // STANDING, untouched, for the owner activation on a pod that will live to compile —
        // exactly the shape #3109 gave BuildupActions and SubscribeHubWatcher gives emissions.
        // Reached from all three call sites (the stamp watcher, the sources watcher's fold and the
        // release watcher's fold), which is why the guard is here and not in any one of them.
        if (hub.IsLeaving())
        {
            logger?.LogInformation(
                "[AdoptedSourceStamp] {HubPath}: this hub is leaving (#3129) — the adoption is not "
                + "judged here; its stamp request stays standing for the next owner activation, and "
                + "nothing on this shared NodeType record is stamped, cleared or dispatched",
                hubPath);
            return def;
        }

        // 🚨 #4208 — DEFER, and say so. Checked before the call rather than inferred from its
        // result, because "the judgement was deferred" and "the judgement ran and changed nothing"
        // are different facts and a reader of this log must not have to tell them apart from a
        // record. The pure function declines the same question identically; this branch exists so
        // the decline is AUDIBLE — on the gate mesh, which runs at Warning, it is the one line that
        // says a NodeType was activated ahead of the sources it declares.
        if (!CanJudgeAdoption(def, snapshot))
        {
            var notYetLive = SourcePathsNotYetLive(def.AdoptedSourcePaths, snapshot);
            var includesNotYetLive = SourceIncludesNotYetLive(def.AdoptedSourceIncludes, def.CurrentSourceIncludes);
            logger?.LogWarning(
                "[AdoptedSourceStamp] {HubPath}: the adoption is NOT judged yet ({Issue}) — the "
                + "bundle records source fingerprint {Adopted}, and there is NOTHING established to "
                + "compare it against: {Reason} (live fingerprint {Live}). The stamp request is left "
                + "STANDING and the adopted build keeps serving; the sources watcher's next "
                + "publication judges it. Nothing is wrong with this type — it was activated ahead "
                + "of the sources it declares.",
                hubPath,
                (notYetLive.Count > 0 || includesNotYetLive.Count > 0) && snapshot is { Count: > 0 } ? "#4280" : "#4208",
                def.AdoptedSourceFingerprint,
                def.CurrentSourceFingerprint is not { Length: > 0 }
                    ? "the owner has not published a live fingerprint yet"
                    : snapshot is { Count: > 0 } && notYetLive.Count > 0
                        ? $"the live set holds {snapshot.Count} source(s) but {notYetLive.Count} of "
                          + $"the {def.AdoptedSourcePaths!.Count} the bundle was built from have not "
                          + $"landed on this mesh yet — the install is still writing them: "
                          + string.Join(", ", notYetLive.Take(6))
                          + (notYetLive.Count > 6 ? ", …" : "")
                    : snapshot is { Count: > 0 } && includesNotYetLive.Count > 0
                        ? $"{includesNotYetLive.Count} of the {def.AdoptedSourceIncludes!.Count} @@-include(s) "
                          + "the bundle was compiled with "
                          + (def.CurrentSourceIncludes is null
                              ? "have not been resolved here yet (no include closure published)"
                              : "are not present on this mesh yet — an absent include is an "
                                + "arrival, not a move")
                          + ": " + string.Join(", ", includesNotYetLive.Take(6))
                          + (includesNotYetLive.Count > 6 ? ", …" : "")
                        : "not one of its declared source queries has matched a node on this mesh"
                          + (NodeTypeSourceFingerprint.EmptySourceSet.Equals(
                                 def.CurrentSourceFingerprint, StringComparison.Ordinal)
                              ? ", and the live fingerprint is the EMPTY fold"
                              : ""),
                def.CurrentSourceFingerprint ?? "(not computed)");
            return def;
        }

        var canCompileLocally = !PrebuiltAssemblySeeder.RequirePrebuilt(hub.ServiceProvider);
        // The hub is in hand here, so the refusal branch's Pending dispatch is stamped with the
        // REAL module fingerprint rather than the safe-but-blind default (#3390).
        // Memex#668 — the stale-adoption bound is the MESH's configuration, read here where the hub
        // is in hand; the pure judgement takes it as a value.
        var bound = StaleAdoptionBound.MaxMinorVersionsBehind(
            hub.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>());
        var result = ApplyAdoptedSourceStamp(
            def, snapshot, canCompileLocally, ModulesHashOf(hub), bound);

        // #3583 requirement 3 — a person hears about a hold, and about the adoption that lifts
        // it ("Essentials 1.2.3 adopted for this identity"), on the TRANSITION, never on every
        // stamp: the pure EventOf is what decides, so the three writers that can fulfil a stamp
        // request cannot disagree about when to speak.
        if (BuildDeliveryHold.EventOf(def, result, bound) is { } evt)
            BuildDeliveryHold.Notify(hub, hubPath, result, evt, logger, bound);

        if (result.BuildProvenance is BuildProvenance.StaleAdopted)
        {
            // Memex#668 — the distance and the bound are IN the line, every time: "keeps serving"
            // without "how far behind" is the silence that let 1.29.7 serve over 1.56.
            logger?.LogWarning(
                "[AdoptedSourceStamp] {HubPath}: the source moved past the adopted build (bundle "
                + "fingerprint {Adopted}, live {Live}) and the two are COMPATIBLE by module version "
                + "({AdoptedVersion} over {CurrentVersion}: {Distance}, {Bound}) — the build keeps "
                + "serving as StaleAdopted (#3583, Memex#668); {Next}",
                hubPath, def.AdoptedSourceFingerprint, def.CurrentSourceFingerprint,
                ModuleVersionCompatibility.Display(def.AdoptedModuleVersion),
                ModuleVersionCompatibility.Display(def.CurrentModuleVersion),
                StaleAdoptionBound.DescribeDistance(def.AdoptedModuleVersion, def.CurrentModuleVersion),
                StaleAdoptionBound.DescribeBound(bound),
                canCompileLocally
                    ? "a compile of the live source is dispatched"
                    : "a bundle for this identity is awaited");
            return result;
        }

        if (result.BuildProvenance is not BuildProvenance.AdoptionRefused)
            return result;

        if (StaleAdoptionBound.Exceeds(def.AdoptedModuleVersion, def.CurrentModuleVersion, bound))
        {
            // Memex#668 — refused on the BOUND, not on a MAJOR bump: said as such, at Error, with
            // both versions, the distance and the configured bound. ONCE per hold, as at the compile
            // watcher's gate: a record that already carries this very refusal is re-said at
            // Information (BuildDeliveryHold.IsUnchangedHold), and so is a re-run of this fold on a
            // contended write, which judges the same record a second time (the ledger).
            var newRefusal = !BuildDeliveryHold.IsUnchangedHold(def, result)
                && (hub.ServiceProvider.GetService<NodeTypeAdoptionRefusalLog>()
                    ?.FirstRefusedBuild("AdoptedSourceStamp", hubPath, result) ?? true);
            logger?.Log(
                newRefusal ? LogLevel.Error : LogLevel.Information,
                "ADOPTION REFUSED for {HubPath} (Memex#668): the adopted build is module version "
                + "{AdoptedVersion} and the current source is {CurrentVersion} — {Distance}, past the "
                + "stale-adoption {Bound}. The build is not run: {Next}",
                hubPath,
                ModuleVersionCompatibility.Display(def.AdoptedModuleVersion),
                ModuleVersionCompatibility.Display(def.CurrentModuleVersion),
                StaleAdoptionBound.DescribeDistance(def.AdoptedModuleVersion, def.CurrentModuleVersion),
                StaleAdoptionBound.DescribeBound(bound),
                canCompileLocally
                    ? "its coordinates are cleared and a compile of the live source is dispatched; "
                      + "if that compile fails the type has NO build, by design"
                    : "this mesh cannot compile, so the type is Unavailable until a bundle for the "
                      + "current source is published");
            return result;
        }

        if (canCompileLocally)
            logger?.LogError(
                "ADOPTION REFUSED for {HubPath} (#2813): the prebuilt bundle records source "
                + "fingerprint {Adopted} but this mesh's live sources are {Live}. The bytes were "
                + "NOT accepted — assembly coordinates cleared so the rejected build stops serving "
                + "— and a fresh compile of the live source has been dispatched.",
                hubPath, def.AdoptedSourceFingerprint, def.CurrentSourceFingerprint);
        else
            logger?.LogCritical(
                "ADOPTION REFUSED for {HubPath} (#2813) AND THIS MESH CANNOT COMPILE ({Key}=true). "
                + "The bundle records source fingerprint {Adopted} but the live sources are {Live}, "
                + "so the assembly currently serving is NOT built from the source this mesh holds. "
                + "Its coordinates are deliberately LEFT IN PLACE — clearing them would leave the "
                + "type with no assembly at all, indefinitely, which is worse than marked-stale when "
                + "there is no path to a fresh build. 🚨 NOTHING THIS PROCESS CAN DO WILL FIX IT: "
                + "rebake and republish this package, then request a release.",
                hubPath, PrebuiltAssemblySeeder.RequirePrebuiltConfigKey,
                def.AdoptedSourceFingerprint, def.CurrentSourceFingerprint);

        return result;
    }

    /// <summary>
    /// Fulfils an adoption's <see cref="NodeTypeDefinition.RequestedSourceStampAt"/> on the OWNER —
    /// the standalone half of the #1834 fix, for the orderings the two folded call sites cannot
    /// reach.
    ///
    /// <para><b>Why a request at all.</b> <c>PrebuiltAssemblySeeder.Seed</c> writes CROSS-HUB, so
    /// its lambda diffs against the MIRROR's snapshot of this node — which predates the
    /// first-activation <c>CurrentSourceVersions</c> write that the seeder's own subscribe
    /// triggers. Stamping <c>CompiledSources</c> from a field the owner has not published yet
    /// stamped <c>null</c> under a non-empty snapshot, i.e. <see cref="NodeTypeDefinition.IsDirty"/>
    /// — and the release request an install issues one step later then recompiled the type that had
    /// just been adopted. The adopter therefore ASKS; the owner, whose copy of both fields is
    /// authoritative, ANSWERS.</para>
    ///
    /// <para><b>Ordering, exhaustively.</b> Writing the request and publishing the snapshot are
    /// concurrent by construction, so both orders must converge:
    /// <list type="bullet">
    ///   <item>request first — the sources watcher's publication fulfils it in the SAME write
    ///     (see <see cref="InstallSourcesWatcher"/>), so there is no window at all;</item>
    ///   <item>publication first — nothing re-emits the sources query, so THIS watcher fires on the
    ///     adoption's own emission and stamps;</item>
    ///   <item>a release request racing the second case — the release watcher fulfils the request
    ///     itself before reading <c>IsDirty</c>.</item>
    /// </list>
    /// </para>
    ///
    /// <para>🚨 <b>It writes the node it watches, so the trigger cannot re-arm.</b> The request is
    /// ONE-SHOT: every fulfilment clears it in the same write, and the <c>Where</c> requires it to
    /// be present — so a pass can never schedule another pass (the write-storm shape of #223). The
    /// commit advances a process-local high-water mark; an emission still carrying a trigger this
    /// hub has already committed a stamp for is NON-CONVERGENCE, and is logged as an ERROR naming
    /// the type rather than retried silently.</para>
    /// </summary>
    public static IDisposable InstallAdoptedSourceStampWatcher(
        IMessageHub hub,
        IWorkspace workspace)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.CompileWatcher");
        var hubPath = hub.Address.Path;
        var ownStream = workspace.GetMeshNodeStream();
        // Advanced ONLY when a write is CONFIRMED to have consumed the request (#1105) — see
        // AdoptedSourceStampLedger. A duplicate emission arriving before that confirmation
        // re-enqueues an idempotent update instead of being mistaken for non-convergence.
        var stampLedger = new AdoptedSourceStampLedger();

        return ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub,
            () => ownStream
                .Where(node => node?.Content is NodeTypeDefinition def
                    && def.RequestedSourceStampAt is not null
                    // The owner has not published its snapshot yet — nothing authoritative to
                    // stamp FROM. The publication itself carries the stamp (InstallSourcesWatcher),
                    // so waiting here costs nothing and guessing here would cost correctness.
                    && def.CurrentSourceVersions is not null
                    // 🚨 #2813 — the SAME rule applied to the fingerprint. The stamp request is
                    // ONE-SHOT, so consuming it while the three-way is unanswerable spends the only
                    // chance to refuse: the judgement records AdoptedUnverified and nothing ever
                    // re-opens the question. An adopted fingerprint with no live counterpart yet is
                    // precisely that state, and it is transient — only the sources watcher holds
                    // the live source nodes, and its publication both computes the fingerprint and
                    // carries the stamp. So wait for it here, exactly as we wait for the snapshot.
                    //
                    // 🚨 #4208 — …and an EMPTY fold is the same state wearing a well-formed value,
                    // so the question is asked through CanJudgeAdoption rather than as
                    // `is { Length: > 0 }`. Not advancing the high-water mark for a request this
                    // pass will not answer is the point: the mark advances only on the commit path,
                    // and a deferred judgement commits nothing.
                    && CanJudgeAdoption(def, def.CurrentSourceVersions)),
            node =>
            {
                var observed = (NodeTypeDefinition)node!.Content!;
                var requestedAt = observed.RequestedSourceStampAt!.Value;
                // 🚨 #3129 — checked BEFORE the high-water mark moves. SubscribeHubWatcher already
                // drops emissions once IsShuttingDown, but a pod under SIGTERM reads that false for
                // its whole grace period (the mesh disposes at the END of host shutdown); the host
                // lifetime is the signal that is live. Advancing the mark and then declining in the
                // lambda would log the next emission as non-convergence — so decline here, leaving
                // the request standing for the owner activation on a pod that stays.
                if (hub.IsLeaving())
                {
                    logger?.LogInformation(
                        "[AdoptedSourceStamp] {HubPath}: this hub is leaving (#3129) — request "
                        + "{RequestedAt} is left standing for the next owner activation",
                        hubPath, requestedAt);
                    return;
                }
                if (stampLedger.IsCommitted(requestedAt))
                {
                    // We already committed a stamp for this very trigger and it is STILL standing.
                    // Loud, and deliberately not retried: a reconcile that cannot converge must
                    // name itself once, not spin (#223).
                    if (observed.IsDirty)
                        logger?.LogError(
                            "[AdoptedSourceStamp] {HubPath}: the adopted build's source stamp was "
                            + "committed for request {RequestedAt} and the request is still standing "
                            + "with IsDirty=true — the write did not converge; the next release "
                            + "request will recompile this type",
                            hubPath, requestedAt);
                    else
                        logger?.LogDebug(
                            "[AdoptedSourceStamp] {HubPath}: replayed emission for an already-"
                            + "committed request {RequestedAt} — nothing to do",
                            hubPath, requestedAt);
                    return;
                }

                workspace.GetMeshNodeStream().Update(curr => StampOnce(
                        curr,
                        (def, liveSources) => ApplyAdoptedSourceStampAndReport(
                            def, liveSources, hub, hubPath, logger),
                        hub.IsLeaving))
                    .Subscribe(
                        committed =>
                        {
                            // 🚨 #1105 — the mark moves HERE, on the write's own confirmation, and only
                            // when the committed node no longer carries this request. It used to move
                            // inside the lambda, BEFORE the stamp was applied: a write that then
                            // faulted, or a judgement the stamp deferred (ApplyAdoptedSourceStamp
                            // returns the definition untouched while the adoption cannot be judged),
                            // left the request standing behind a mark that claimed a commit — and the
                            // next emission of that same request was logged at Error as a write that
                            // "did not converge", while the request was in fact still open.
                            var consumed = stampLedger.RecordCommit(
                                committed?.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions),
                                requestedAt);
                            if (consumed)
                                logger?.LogInformation(
                                    "[AdoptedSourceStamp] {HubPath}: adopted build stamped with the owner's live "
                                    + "source snapshot ({Count} source(s)) — the next release request is "
                                    + "satisfied by it instead of recompiling",
                                    hubPath, observed.CurrentSourceVersions!.Count);
                            else
                                logger?.LogDebug(
                                    "[AdoptedSourceStamp] {HubPath}: request {RequestedAt} is still standing "
                                    + "after this pass (the judgement was deferred, or the write was a no-op) "
                                    + "— the next emission judges it again",
                                    hubPath, requestedAt);
                        },
                        ex => logger?.LogWarning(ex,
                            "[AdoptedSourceStamp] {HubPath}: failed to stamp the adopted build's source "
                            + "snapshot — request {RequestedAt} stays standing and the next emission "
                            + "judges it again", hubPath, requestedAt));
            },
            logger,
            "Adopted source-stamp watcher");
    }

    /// <summary>
    /// Subscribes (no <c>Take(1)</c>) to the shared <see cref="NodeSources.GetSources"/>
    /// synced query for this NodeType. Every emission recomputes
    /// <c>{path → MeshNode.LastModified.UtcTicks}</c> from the live source set
    /// and writes <see cref="NodeTypeDefinition.CurrentSourceVersions"/> +
    /// <see cref="NodeTypeDefinition.IsDirty"/> on the own MeshNode.
    ///
    /// <para><b>Source of truth</b>: the synced query is cached per NodeType
    /// path inside the workspace, so the watcher, the compile pipeline, and
    /// any layout-area that lists sources all observe the SAME upstream
    /// subscription with the SAME content. No duplicate <c>SubscribeRequest</c>s,
    /// no risk of a watcher-side view diverging from a compile-side view.</para>
    ///
    /// <para><b>IsDirty contract</b>: dirty iff
    /// <see cref="NodeTypeDefinition.CurrentSourceVersions"/> differs from
    /// <see cref="NodeTypeDefinition.CompiledSources"/>. The first synced-query
    /// emission at hub initialization seeds <c>CurrentSourceVersions</c> —
    /// restart-safe: a NodeType that boots up with a stale persisted
    /// <c>CompiledSources</c> snapshot immediately flips <c>IsDirty=true</c>
    /// on the first emission, the compile watcher's kickoff (or the user's
    /// "Compile" button) takes it from there.</para>
    ///
    /// <para><b>Update lambda is idempotent</b>: when the recomputed dictionary
    /// matches the persisted one, the lambda returns <c>curr</c> unchanged —
    /// no Version bump, no echo, no infinite re-emission loop (the watcher
    /// itself observes the synced query, not its own write-back; the
    /// idempotent return is belt-and-braces).</para>
    /// </summary>
    public static IDisposable InstallSourcesWatcher(
        IMessageHub hub,
        IWorkspace workspace)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.CompileWatcher");
        var hubPath = hub.Address.Path;
        var ownStream = workspace.GetMeshNodeStream();
        // Source-set discovery is read as System (see the GetSources call in the
        // Select below — break-the-cycle fix for the activation self-deadlock).
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        // 🅿️ Park registry — when a source change lands on a PARKED (terminally-failed) type,
        // this watcher un-parks and re-drives the compile (the "retry only if the sources
        // changed" path). Same mesh-scoped singleton the compile watcher's parked short-circuit
        // uses; null in the rare host that does not register it (no auto-retry, unchanged before).
        var parkRegistry = hub.ServiceProvider.GetService<NodeTypeCompileParkRegistry>();
        // #2948 — the mesh read the source fingerprint's `@@`-include walk needs. Built once per
        // watcher; it issues nothing at all for a source set with no `@@` in it.
        var includeReader = SourceFingerprintIncludeReader.For(hub, logger);

        // #5344 - after a QueryProviderStalledException this watcher re-establishes with a bounded,
        // jittered, growing delay instead of straight into the saturated pg-read queue. One
        // instance per install, so the failure count survives the primitive's re-subscriptions.
        var stallBackoff = new SourcesWatcherStallBackoff();

        // Outer subscription: discover the source path set via the shared
        // synced query (NodeSources.GetSources). When the path set changes
        // (sources added / removed), we re-subscribe to per-path streams.
        // Each per-path stream emits on EVERY update to that source MeshNode
        // — propagated by the synchronization protocol from the owning hub's
        // OWN stream — so the watcher sees stream.Update writes without
        // needing the IDataChangeNotifier round-trip the synced-query
        // change-detection layer relies on. This is the "bind by path" shape
        // the thread-streaming view uses.
        //
        // Switch() disposes the previous combined per-path subscription set
        // when the source path list changes; final outer dispose tears down
        // everything (the returned IDisposable is registered for hub
        // disposal in MeshDataSource).
        //
        // 🚨 Static-only NodeTypes (HubConfiguration delegate set in-process
        // AND no source code on the definition) ship their assembly with the
        // framework — there is no source set to watch and nothing to
        // recompile. Without this gate every per-node hub activation
        // (including non-NodeType nodes like Threads / Code / Markdown that
        // get filtered by the Where below) opens an upstream subscription
        // that walks every partition's query provider; the network of
        // SubscribeRequests that DefaultSources expands into
        // (`nodeType:Code namespace:{hubPath}/Source scope:subtree`) was
        // the dominant background traffic in prod (2026-05-21). Mirrors the
        // skip branch in InstallCompileWatcher's kickoff at line ~122.
        // #891: SubscribeWithReEstablish, not a bare log-and-die Subscribe — a fault in the
        // per-path source streams (a cross-hub delivery blip riding through Switch) used to
        // kill source tracking permanently: IsDirty froze and the parked-type auto-retry
        // never fired again. Transient faults re-establish (the DistinctUntilChanged resets
        // and the current source set re-resolves — idempotent); poisoned own content stops
        // loudly (the compile watcher's park is the visible sink for the same emission).
        return ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub,
            () => ownStream
            .Where(node => node?.Content is NodeTypeDefinition def
                && !IsStaticOnlyNodeType(node, def))
            .DistinctUntilChanged(node =>
            {
                var d = (NodeTypeDefinition)node!.Content!;
                // Re-resolve only when the source-query inputs themselves
                // change. Any other field edit (CompilationStatus,
                // LatestReleasePath, RequestedReleaseAt, …) keeps the same
                // path set, so don't churn the per-path subscriptions.
                return (
                    Sources: d.Sources is null ? "" : string.Join("|", d.Sources),
                    Tests: d.Tests is null ? "" : string.Join("|", d.Tests));
            })
            .Select(node =>
            {
                var def = (NodeTypeDefinition)node!.Content!;
                // Live source set via the SHARED synced query
                // (NodeSources.GetSources → workspace.GetQuery). It RECEIVES
                // source changes and re-emits the FULL current set on every
                // edit / add / remove — so CurrentSourceVersions (and therefore
                // IsDirty) gets dirty on its own simply by observing the query.
                // NO .Take(1) (which freezes on the Replay(1) cached snapshot and
                // misses the edit) and no ad-hoc per-path stream plumbing.
                //
                // 🚨 Read the source set as System. Source-set discovery is
                // framework infrastructure, NOT a user-scoped read. Without this
                // scope, workspace.GetQuery routes through WrapWithPerUserRls,
                // which — under a user-triggered activation — issues a
                // CheckPermission round-trip per source node. For a source path
                // UNDER this NodeType, resolving the ancestor's Read routes a
                // GetPermissionRequest BACK to this very grain, forming a
                // call-chain cycle that deadlocks the single-threaded,
                // non-reentrant activation. Reading as System makes
                // WrapWithPerUserRls short-circuit — no CheckPermission, no
                // self-call, no cycle. Observable.Using keeps the System scope
                // alive for the LIVE subscription, not just the GetSources build
                // call.
                return Observable.Using(
                    () => accessService?.ImpersonateAsSystem()
                          ?? System.Reactive.Disposables.Disposable.Empty,
                    _ => NodeSources.GetSources(workspace, def, hubPath));
            })
            .Switch()
            // The generation the type has ALREADY published, read live: a source whose code is
            // unchanged keeps that generation's version (SourceVersionCarry), so a write that
            // does not touch the code - an AI description round, an icon, a rename - moves no
            // snapshot and recompiles nothing. WithLatestFrom, never CombineLatest: the own node
            // changes on every compile-state write, and each such change must not re-fold.
            .WithLatestFrom(
                ownStream.Select(n => n?.Content as NodeTypeDefinition),
                (sources, latest) =>
            {
                // Fold the full current set -> path -> NodeTypeDefinition.SourceVersionOf, with
                // the carry above. Same rule CompiledSources is keyed on, so IsDirty compares
                // like-for-like (empty set -> empty snapshot -> IsDirty=false when CompiledSources
                // is also empty). Keying on the raw timestamp is what let an un-timestamped source
                // record 1601 on both sides and never read as changed (#1836).
                var (snap, digests) = SourceVersionCarry.Fold(
                    sources, latest?.CurrentSourceVersions, latest?.CurrentSourceDigests);
                // #2813 - carry the live source NODES alongside the tick snapshot so the
                // publication below can fingerprint their CONTENT when (and only when) there is an
                // adopted fingerprint to compare it against. The nodes are already materialised
                // here; the hash is what costs, and it is paid only where it is used.
                return (Snapshot: (IReadOnlyDictionary<string, long>)snap,
                    Digests: (IReadOnlyDictionary<string, string>)digests, Nodes: sources);
            })
            // 🚨 #4280 — an `@@`-include ARRIVAL re-runs the fingerprint stage over the SAME source
            // set. The stages above fire on the type's source QUERIES, and an include is matched by
            // none of them: it lands as its own node, so its arrival would otherwise change nothing
            // this watcher observes, and an adoption deferred on it (CanJudgeAdoption's include
            // witness) would wait for an unrelated edit or a restart — the residue
            // NodeTypeSourceFingerprint names. So while the record names adopted includes the
            // owner has not resolved as present, each of them is watched through a synced
            // `path:` query (empty while absent, the node when it lands — never a point read on
            // an absent path, which is the storm shape), and its first landing re-emits the
            // current set into the stage below. Nothing to watch ⇒ nothing subscribed.
            .Select(published => AdoptedIncludeArrivals(workspace, ownStream, accessService, hubPath)
                .Select(_ => published)
                .StartWithInline(published))
            .Switch()
            // 🚨 #2948 — the CONTENT fingerprint now covers the `@@`-include closure, and resolving
            // that needs mesh READS, so it happens HERE (an observable step) rather than inside the
            // pure Update lambda below. Cost: `CollectIncludeClosure` scans each source's text for
            // "@@" and issues NOTHING when there is none — which is nearly every type — so the
            // reads are paid only by the types that actually have includes.
            //
            // 🚨 Switch(), not SelectMany: a newer source set must SUPERSEDE an in-flight include
            // resolution, or a slow read could publish a fingerprint for a set that is already gone.
            //
            // 🚨 An include the mesh could not READ (a stall, an unavailable owner) is INCONCLUSIVE,
            // never "absent". Degrading it to absence shortens the hashed set, which is
            // indistinguishable from a stale bundle and refuses a perfectly good adoption — on a
            // Modules:RequirePrebuilt mesh that is terminal. So the fingerprint is dropped for this
            // emission (null) and the previously published value stands; the judgement then takes
            // ApplyAdoptedSourceStamp's "nothing has been compared" branch (AdoptedUnverified),
            // which is the honest answer and the same #890 rule the emit canary follows.
            // #4280 — and the include PATHS the closure resolved as present ride beside the
            // fingerprint, published in the same write as CurrentSourceIncludes: the hash cannot
            // say which includes it covered, and the owner's completeness witness needs to know.
            .Select(published => NodeTypeSourceFingerprint
                .ComputeWithIncludes(published.Nodes, hubPath, includeReader, logger)
                .Select(computed => (published.Snapshot, published.Digests, Fingerprint: (string?)computed.Fingerprint,
                    Includes: (System.Collections.Immutable.ImmutableList<string>?)computed.Includes))
                .Catch((SourceIncludeUnavailableException ex) =>
                {
                    logger?.LogWarning(ex,
                        "SourcesWatcher: the @@-include closure for {HubPath} could not be "
                        + "established, so CurrentSourceFingerprint is left at its previous value "
                        + "for this emission — an unreadable include must never read as an absent "
                        + "one", hubPath);
                    return Observable.Return((published.Snapshot, published.Digests, Fingerprint: (string?)null,
                        Includes: (System.Collections.Immutable.ImmutableList<string>?)null));
                })
                // #3583 — the partition root's module version, read beside the fingerprint so the
                // compatibility rule always has the CURRENT side when the fingerprint says the
                // source moved. One safe read (Present / Absent / Unavailable); an unreadable
                // root keeps the previous value, exactly as an unreadable include does.
                .SelectMany(p => ReadModuleVersion(hub, accessService, hubPath, logger)
                    .Select(mv => (p.Snapshot, p.Digests, p.Fingerprint, p.Includes, ModuleVersion: mv))))
            .Switch()
            // #5344 — the backoff wraps the WHOLE factory above, not only the per-path tail: the
            // path-set discovery (NodeSources.GetSources, the read the #5344 stall faults) and the
            // include-arrival watch both sit upstream of the Switch()es and pass their errors here.
            // The include reader and the module-version read never fault the stream (EmitNull
            // timeouts; SourceIncludeUnavailableException is caught), so there is nothing else to
            // classify — every QueryProviderStalledException this watcher can raise lands here.
            .WithStallBackoff(stallBackoff),
                published =>
                {
                    var snapshot = published.Snapshot;
                    // 🅿️ Auto-retry a PARKED (terminally-failed) type when its SOURCE snapshot has
                    // CHANGED since the failure — the "retry only if the sources changed" path. The
                    // compile watcher's parked short-circuit swallows a bare Pending flip, so we
                    // Unpark FIRST (in-memory + synchronous → happens-before the Pending emission the
                    // watcher observes), then flip Pending under System (re-driving framework compile
                    // state is infrastructure, not a user write — same shape as the parked
                    // re-settle in InstallCompileWatcher) so a fresh compile runs against the fixed
                    // sources. An UNCHANGED broken type never reaches here (ShouldRetryForSourceChange
                    // is false), so the failure stays contained — no recompile storm.
                    if (parkRegistry?.ShouldRetryForSourceChange(hubPath, snapshot) == true)
                    {
                        parkRegistry.Unpark(hubPath);
                        using (accessService?.ImpersonateAsSystem())
                            workspace.GetMeshNodeStream().Update(curr =>
                            {
                                if (curr.Content is not NodeTypeDefinition def) return curr;
                                // Never clobber an in-flight compile (Pending/Compiling) — only
                                // refresh the snapshot; a settled state re-drives to Pending.
                                //
                                // 🚨 …and the in-flight branch also leaves DispatchedBuildInputs
                                // ALONE, which is the whole point of the stamp (#3390): that
                                // compile was dispatched for the OLD source set, so a request
                                // arriving now — whose token is built from this NEW snapshot —
                                // must still PARK. Re-stamping here would claim the running
                                // compile produces the new sources, which it will not.
                                // 🚨 The retry write publishes the SAME generation the ordinary
                                // write below would — fingerprint, include list and module version
                                // beside the snapshot (#4280). Refreshing the snapshot alone left
                                // the three companions from the PREVIOUS source generation on the
                                // record, so a later adoption judgement read a mixed snapshot: a
                                // current CurrentSourceVersions against a stale
                                // CurrentSourceIncludes. Inconclusive values (null) keep the
                                // previous ones, exactly as below.
                                var refreshed = def with
                                {
                                    CurrentSourceVersions = snapshot,
                                    CurrentSourceDigests = published.Digests,
                                    CurrentSourceFingerprint = published.Fingerprint ?? def.CurrentSourceFingerprint,
                                    CurrentSourceIncludes = published.Includes ?? def.CurrentSourceIncludes,
                                    CurrentModuleVersion = published.ModuleVersion.Established
                                        ? published.ModuleVersion.Version
                                        : def.CurrentModuleVersion,
                                };
                                return curr with
                                {
                                    Content =
                                        def.CompilationStatus is CompilationStatus.Pending
                                            or CompilationStatus.Compiling
                                            ? refreshed
                                            // The snapshot is applied FIRST so the dispatch is
                                            // stamped for the sources it is actually re-driving.
                                            : DispatchPending(
                                                refreshed, ModulesHashOf(hub), snapshot)
                                };
                            }).Subscribe(
                                _ => { },
                                ex => logger?.LogWarning(ex,
                                    "SourcesWatcher: failed to auto-retry parked {HubPath} after source change",
                                    hubPath));
                        return;
                    }

                    workspace.GetMeshNodeStream().Update(curr =>
                    {
                        if (curr.Content is not NodeTypeDefinition def) return curr;

                        // 🚨 #1834 — an adoption that could not know this snapshot asked the OWNER
                        // to stamp it (NodeTypeDefinition.RequestedSourceStampAt). Fulfil it in the
                        // SAME write that publishes the snapshot: one write instead of two on the
                        // boot path, and — decisively — NO window in which the node carries a
                        // published CurrentSourceVersions against an unstamped adopted build, which
                        // is the state a release request reads as dirty and recompiles.
                        //
                        // 🚨 #2813 — the live CONTENT fingerprint, computed HERE because this is
                        // the one place that already holds the live source nodes, and written in
                        // the SAME update as the tick snapshot so a reader can never see one
                        // without the other.
                        //
                        // 🚨 UNCONDITIONALLY, and that is the fix (#2813 second half). It used to
                        // be computed only when there was already something to compare it against
                        // ("a pending stamp, or an adopted fingerprint on the node"), and that
                        // condition is unsatisfiable in the ordering the incident actually took:
                        // the owner publishes its snapshot FIRST, then the adoption's patch lands
                        // carrying both the adopted fingerprint and the stamp request — and this
                        // watcher does NOT re-run, because its DistinctUntilChanged keys on the
                        // source QUERIES, which did not change. The judgement then read an absent
                        // live value, took the "inconclusive" branch and degraded to
                        // AdoptedUnverified. Every stale-adoption refusal was therefore reachable
                        // only in the other ordering.
                        //
                        // The cost that condition was protecting against is gone with the shape:
                        // NodeTypeSourceFingerprint hashes the compile INPUT (each source node's
                        // code text), not every node's Content serialised through the hub's
                        // polymorphic options. It is a SHA-256 over text this branch already holds
                        // in memory, on a path that runs at hub activation and per source edit —
                        // i.e. exactly where a Roslyn compile is about to cost four orders of
                        // magnitude more.
                        //
                        // 🚨 #2948 — it is now resolved UPSTREAM (the include closure needs mesh
                        // reads, which cannot happen inside this pure lambda), and it can be NULL:
                        // null means the closure could not be established, NOT that there is
                        // nothing to hash. Inventing one from a short closure is a false refusal;
                        // keeping the previous one beside a MOVED snapshot is the opposite lie
                        // (#8413) — see PublishSourceSnapshot.
                        var fingerprint = published.Fingerprint;

                        // The equality, the generation rule and the stamp: PublishSourceSnapshot.
                        var updated = PublishSourceSnapshot(
                            def, snapshot, fingerprint, published.Includes, published.ModuleVersion,
                            (d, live) => ApplyAdoptedSourceStampAndReport(d, live, hub, hubPath, logger),
                            published.Digests);
                        if (updated is null)
                            return curr;

                        return curr with { Content = updated };
                    }).Subscribe(
                        _ => { },
                        ex => logger?.LogWarning(ex,
                            "SourcesWatcher: failed to write CurrentSourceVersions for {HubPath}",
                            hubPath));
                },
            logger,
            "Sources watcher");
    }

    /// <summary>
    /// One publication of the sources watcher, as a PURE function: the record the watcher writes
    /// for a freshly discovered source <paramref name="snapshot"/>, or <c>null</c> when nothing
    /// changed (a no-op write). A pending adopted-build stamp is fulfilled through
    /// <paramref name="applyStamp"/> in the same write (#1834).
    ///
    /// <para>🚨 <b>One source generation per record</b> (#8413). The fingerprint can be
    /// INCONCLUSIVE for an emission (<paramref name="fingerprint"/> null: the <c>@@</c>-include
    /// closure could not be read, #2948). The previous value used to stand beside the NEW
    /// snapshot, so the record paired today's <see cref="NodeTypeDefinition.CurrentSourceVersions"/>
    /// with yesterday's <see cref="NodeTypeDefinition.CurrentSourceFingerprint"/>. Every adoption
    /// judge reads that pair: a bundle baked from the PREVIOUS sources matched the stale
    /// fingerprint, was stamped <see cref="BuildProvenance.AdoptedVerified"/>, and
    /// <c>CompiledSources</c> became the new snapshot. The record then read "Up to date" over bytes
    /// built from the previous source. Now a moved snapshot with an inconclusive fingerprint CLEARS
    /// the fingerprint (nothing was measured for this generation), and a pending stamp is LEFT
    /// STANDING. Every judge treats an absent live fingerprint as "cannot judge yet"
    /// (<see cref="CanJudgeAdoption(NodeTypeDefinition, IReadOnlyDictionary{string, long})"/>), so
    /// the next conclusive publication decides it. An unchanged snapshot keeps its fingerprint, as
    /// before, because that value still describes it.</para>
    /// </summary>
    /// <param name="def">The owner's current definition.</param>
    /// <param name="snapshot">The source snapshot just discovered.</param>
    /// <param name="fingerprint">Its content fingerprint, or null when inconclusive.</param>
    /// <param name="includes">The resolved include paths, or null when inconclusive.</param>
    /// <param name="moduleVersion">The partition root's module version reading.</param>
    /// <param name="applyStamp">The adopted-build stamp judgement.</param>
    /// <returns>The definition to write, or null for a no-op.</returns>
    internal static NodeTypeDefinition? PublishSourceSnapshot(
        NodeTypeDefinition def,
        IReadOnlyDictionary<string, long> snapshot,
        string? fingerprint,
        System.Collections.Immutable.ImmutableList<string>? includes,
        (string? Version, bool Established) moduleVersion,
        Func<NodeTypeDefinition, IReadOnlyDictionary<string, long>, NodeTypeDefinition> applyStamp,
        IReadOnlyDictionary<string, string>? digests = null)
    {
        var pendingStamp = def.RequestedSourceStampAt is not null;
        var snapshotMoved = def.CurrentSourceVersions is null
                            || !DictEquals(def.CurrentSourceVersions, snapshot);

        // Idempotent: no-op when CurrentSourceVersions already matches the just-computed snapshot.
        // IsDirty is a computed property, so no separate flag to write. (A pending stamp still has
        // to be consumed, so it never no-ops.)
        //
        // The fingerprint is part of the equality: a node persisted before the field existed —
        // snapshot current, fingerprint null — must acquire one on its first activation. An
        // INCONCLUSIVE emission (fingerprint null) drops out of the comparison: it has nothing to
        // say about the field. #4280 — the include list, likewise.
        if (!pendingStamp
            && !snapshotMoved
            && !ContradictsLiveSource(def, fingerprint)
            && (fingerprint is null
                || string.Equals(def.CurrentSourceFingerprint, fingerprint, StringComparison.Ordinal))
            && (includes is null
                || (def.CurrentSourceIncludes is not null
                    && def.CurrentSourceIncludes.SequenceEqual(includes, StringComparer.Ordinal)))
            && (!moduleVersion.Established
                || string.Equals(def.CurrentModuleVersion, moduleVersion.Version, StringComparison.Ordinal))
            && DigestsEqual(def.CurrentSourceDigests, digests))
            return null;

        // 🚨 #8413 — a fingerprint is kept only for the snapshot it was measured over.
        var inconclusiveMove = fingerprint is null && snapshotMoved;
        var updated = def with
        {
            CurrentSourceVersions = snapshot,
            CurrentSourceDigests = digests,
            CurrentSourceFingerprint = fingerprint
                ?? (inconclusiveMove ? null : def.CurrentSourceFingerprint),
            CurrentSourceIncludes = includes
                ?? (inconclusiveMove ? null : def.CurrentSourceIncludes),
            CurrentModuleVersion = moduleVersion.Established
                ? moduleVersion.Version
                : def.CurrentModuleVersion,
        };

        // 🚨 #8413 — and a stamp is never judged against a generation nobody measured: it stays
        // standing for the next conclusive publication (the #4208 deferral, one cause further).
        if (pendingStamp && !(inconclusiveMove && def.AdoptedSourceFingerprint is { Length: > 0 }))
            updated = applyStamp(updated, snapshot);
        else if (!pendingStamp && ContradictsLiveSource(def, fingerprint))
        {
            // 🚨 An adoption that was VERIFIED against an earlier live fingerprint, and whose live
            // fingerprint has now moved (a conclusive publication over the SAME snapshot, or a
            // verdict that was reached against a stale pairing) reads AdoptedVerified over bytes
            // the producer built from other sources, IsDirty=false, and every release request is
            // "satisfied by the existing current build" — the type serves old code forever and a
            // recycle re-binds the same record. Re-judge it through the one three-way: the
            // mismatch becomes StaleAdopted / AdoptionRefused and the live source is compiled.
            updated = applyStamp(updated, snapshot);
        }

        return updated;
    }

    /// <summary>
    /// Whether <paramref name="def"/> claims <see cref="BuildProvenance.AdoptedVerified"/> while the
    /// producer's fingerprint differs from the CONCLUSIVE live <paramref name="liveFingerprint"/>
    /// (falling back to the record's own) — a verification the live source no longer supports.
    /// </summary>
    internal static bool ContradictsLiveSource(NodeTypeDefinition def, string? liveFingerprint = null)
        => def.BuildProvenance is BuildProvenance.AdoptedVerified
           && def.AdoptedSourceFingerprint is { Length: > 0 } adopted
           && (liveFingerprint ?? def.CurrentSourceFingerprint) is { Length: > 0 } live
           && !string.Equals(adopted, live, StringComparison.Ordinal);

    /// <summary>
    /// The module version of the source this mesh holds for <paramref name="nodeTypePath"/>'s
    /// partition — the partition root's <c>content.version</c> (MeshWeaver#3583). ONE emission of
    /// <c>(Version, Established)</c>: a root that is PRESENT establishes its version (null when it
    /// carries none), an ABSENT root establishes null (a mesh-authored type in a partition that is
    /// no module), and an UNREADABLE root establishes nothing — the caller keeps its previous
    /// value, exactly as it does for an unreadable include. A top-level type (no partition above
    /// it) establishes null without a read. As System: source-set discovery is framework
    /// infrastructure, and a per-user read of the root would route a permission check back into
    /// the reading grain (#1253).
    /// </summary>
    internal static IObservable<(string? Version, bool Established)> ReadModuleVersion(
        IMessageHub hub, AccessService? accessService, string nodeTypePath, ILogger? logger)
    {
        var partition = PartitionOf(nodeTypePath);
        if (string.Equals(partition, nodeTypePath, StringComparison.Ordinal))
            return Observable.Return(((string?)null, true));
        return accessService
            .RunAsSystem(() => hub.GetMeshNodeOutcome(
                partition, SourceFingerprintIncludeReader.ReadBudget, ReadTimeoutBehavior.EmitNull))
            .Take(1)
            .Select(outcome => outcome.Status switch
            {
                NodeReadStatus.Present => (ModuleVersionOf(outcome.Node, hub.JsonSerializerOptions), true),
                NodeReadStatus.Absent => ((string?)null, true),
                _ => ((string?)null, false),
            })
            .Catch<(string? Version, bool Established), Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "SourcesWatcher: the partition root '{Partition}' could not be read for its module "
                    + "version — CurrentModuleVersion is left at its previous value for {HubPath}",
                    partition, nodeTypePath);
                return Observable.Return(((string?)null, false));
            });
    }

    /// <summary>The <c>version</c> member of a partition root's content, whatever shape the content
    /// arrived in (a typed record from a module that registered the type, a raw element, an
    /// as-written object) — read through JSON so the compiler layer needs no reference to the
    /// Store's <c>PluginContent</c>. Null when the content carries none.</summary>
    internal static string? ModuleVersionOf(MeshNode? root, System.Text.Json.JsonSerializerOptions options)
    {
        if (root?.Content is null)
            return null;
        try
        {
            var element = root.Content switch
            {
                System.Text.Json.JsonElement e => e,
                System.Text.Json.Nodes.JsonNode n => System.Text.Json.JsonSerializer.SerializeToElement(n, options),
                var o => System.Text.Json.JsonSerializer.SerializeToElement(o, o.GetType(), options),
            };
            if (element.ValueKind != System.Text.Json.JsonValueKind.Object)
                return null;
            foreach (var member in element.EnumerateObject())
                if (string.Equals(member.Name, "version", StringComparison.OrdinalIgnoreCase)
                    && member.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    return member.Value.GetString() is { Length: > 0 } v ? v : null;
            return null;
        }
        catch (Exception)
        {
            // An unserialisable root is a root with no readable version — UNKNOWN, which the
            // compatibility rule never refuses on.
            return null;
        }
    }

    /// <summary>
    /// True when a NodeType definition is "static-only" — the in-process
    /// <see cref="MeshNode.HubConfiguration"/> delegate is set AND the
    /// persisted definition carries no source code at all
    /// (<see cref="NodeTypeDefinition.Configuration"/>,
    /// <see cref="NodeTypeDefinition.HubConfiguration"/>,
    /// <see cref="NodeTypeDefinition.Sources"/> all empty). Such NodeTypes
    /// ship their assembly with the framework and have nothing to compile or
    /// watch.
    ///
    /// <para>Lifted from the kickoff branch in <see cref="InstallCompileWatcher"/>
    /// so <see cref="InstallSourcesWatcher"/> can share the same condition —
    /// keeps the "what counts as static?" question in one place.</para>
    /// </summary>
    internal static bool IsStaticOnlyNodeType(MeshNode node, NodeTypeDefinition def) =>
        node.HubConfiguration is not null
        && string.IsNullOrWhiteSpace(def.Configuration)
        && string.IsNullOrWhiteSpace(def.HubConfiguration)
        && (def.Sources is null || def.Sources.Count == 0);

    /// <summary>
    /// Order-insensitive equality for two source-version dictionaries.
    /// <see cref="System.Collections.Immutable.ImmutableDictionary{TKey,TValue}"/>
    /// doesn't override <c>Equals</c>; two dictionaries with identical
    /// (path, ticks) pairs return false for value-equality. We need a
    /// content-equal check so the watcher's no-op short-circuit fires.
    /// </summary>
    private static bool DigestsEqual(
        IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Count != b.Count) return false;
        foreach (var kvp in a)
            if (!b.TryGetValue(kvp.Key, out var v) || !string.Equals(v, kvp.Value, StringComparison.Ordinal))
                return false;
        return true;
    }

    private static bool DictEquals(
        IReadOnlyDictionary<string, long> a,
        IReadOnlyDictionary<string, long> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kvp in a)
        {
            if (!b.TryGetValue(kvp.Key, out var v) || v != kvp.Value)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Stream-update release watcher: clients flip
    /// <see cref="NodeTypeDefinition.RequestedReleaseAt"/> (optionally with
    /// <see cref="NodeTypeDefinition.RequestedReleaseForce"/>) on the NodeType's
    /// own MeshNode via <c>workspace.GetMeshNodeStream(nodeTypePath).Update(...)</c>.
    /// This watcher observes the OWN node, treats every transition where
    /// <c>RequestedReleaseAt &gt; LastReleaseRequestHandledAt</c> as a release
    /// trigger, and flips <see cref="NodeTypeDefinition.CompilationStatus"/>
    /// to <see cref="CompilationStatus.Pending"/> — the existing
    /// <see cref="InstallCompileWatcher"/> takes it from there. No bespoke
    /// <c>CreateReleaseRequest</c> needed for new code; see
    /// <c>RequestViaStreamUpdate.md</c>.
    ///
    /// <para>The lambda also stamps <c>LastReleaseRequestHandledAt</c> in the
    /// same Update so the trigger isn't re-fired on every subsequent emission.
    /// The Status guard inside the Update keeps a re-fire during an in-flight
    /// Compiling/Pending window from racing the active activity.</para>
    /// </summary>
    public static IDisposable InstallReleaseRequestWatcher(
        IMessageHub hub,
        IWorkspace workspace)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.CompileWatcher");
        var hubPath = hub.Address.Path;
        var ownStream = workspace.GetMeshNodeStream();
        // 🅿️ A fresh release request is the DELIBERATE retry that un-parks a previously
        // parked (broken) type — the single un-park trigger, analogous to the old
        // InvalidateCache. We un-park before promoting the request to Pending so the
        // compile watcher's parked short-circuit doesn't refuse the user's explicit rebuild.
        var parkRegistry = hub.ServiceProvider.GetService<NodeTypeCompileParkRegistry>();

        // 🚨 MONOTONIC high-water mark of the highest RequestedReleaseAt this
        // process has COMMITTED — advanced ONLY where LastReleaseRequestHandledAt
        // is actually stamped (the on-node stamp is the cross-silo / restart
        // equivalent). It is the FLAP-BACK guard.
        //
        // Under load, two concurrent cross-hub RequestedReleaseAt patches can
        // apply OUT OF ORDER at the owner, so this OWN stream can momentarily
        // re-emit a node whose RequestedReleaseAt has FLAPPED BACK to an OLDER
        // value AFTER we already saw the newer one (captured trace:
        // RRW-FIRED req=665 → the node re-emits reqAt=399). If the Update lambda
        // RE-READ def.RequestedReleaseAt it would see 399, stamp
        // LastReleaseRequestHandledAt = 399 and SKIP the Pending flip
        // (399 <= handled) → the genuine recompile NEVER runs. Fix: the action
        // CARRIES the value the Where OBSERVED into the Update — never a live
        // re-read — and the on-node stamp is written monotonically.
        //
        // 🚨 COMMIT-time advance, NEVER dispatch-time (issue #185). The Update
        // below has bail paths (trigger already handled; status flipped to
        // Pending/Compiling by an earlier trigger's commit or a concurrent
        // kickoff) that return `curr` WITHOUT stamping LastReleaseRequestHandledAt.
        // The old code advanced the high-water EAGERLY in the Subscribe callback,
        // so a trigger whose Update bailed was left with high-water >= trigger
        // while the on-node stamp stayed below it — the post-settle re-emission
        // then failed `req > high-water` and the trigger was LOST for the life of
        // the process (deterministic repro: ReleaseRequestWatcherHighWaterTest).
        // Advancing only on the commit path keeps the in-memory mark exactly in
        // step with the on-node stamp, so a bailed trigger stays live and
        // re-fires on the next settled emission — the recovery the settled-gate
        // comment below promises. Cost: between dispatch and commit, a duplicate
        // emission is turned away by ReleaseDecisionsInFlight, and a flapped-back
        // one can queue a redundant Update — which then bails on the `triggerAt <= handled` /
        // status guards (no double compile, no stale stamp: the carried-trigger
        // + monotonic-stamp write is what handles flap-back correctness; the
        // data-layer guard DataExtensions.DropStaleMonotonicTriggers additionally
        // stops flap-back at its source).
        //
        // Tear-free by construction: the mark is advanced inside the Update
        // lambda (the owner's serialized write path) while the Where reads it on
        // the reduced-stream emission path — two different serialized contexts,
        // so the mark uses Interlocked over UTC ticks instead of a bare
        // Nullable<DateTimeOffset> local.
        var dispatchHighWater = new MonotonicHighWaterMark();

        // 🚨 A DECLINED request is not a handled one (BuildDeliveryHold / DeclinedReleaseLedger): a
        // held type is judged again when the inputs its decline was formed under moved, once per
        // distinct input set, and never otherwise.
        var declines = new DeclinedReleaseLedger();

        // 🚨 Gate on Status being SETTLED (Ok / Error / null) — never fire
        // while a compile is in-flight (Pending or Compiling). If we fired
        // mid-flight and just kept Status at Compiling (the old behaviour),
        // we'd stamp `LastReleaseRequestHandledAt` and effectively absorb
        // the trigger — the user's intent ("compile now, with my latest
        // edits") gets folded into a compile that may have started before
        // those edits even landed. By gating on settled here, the trigger
        // sits unprocessed until the in-flight compile transitions out,
        // and the NEXT emission (with `Status = Ok` / `Error`) drives a
        // fresh Pending flip → fresh compile. No spin loop: this
        // post-settle emission stamps `LastReleaseRequestHandledAt`, so
        // subsequent emissions with the same trigger fail the `req > handled`
        // gate.
        // #891: SubscribeWithReEstablish, not a bare log-and-die Subscribe — a dead release
        // watcher means the user's Compile button silently does nothing forever. On a transient
        // re-establish the high-water marks live OUTSIDE the factory, so an already-committed
        // trigger replayed by the fresh subscription fails the IsPast gate — no double compile.
        // Poisoned own content stops loudly (the compile watcher parks the type on the same
        // emission — the visible sink).
        // One decision per request at a time (#10132). Each one reads every source from its owner, and
        // the callback runs for every emission of the own node while the request stands.
        var deciding = new ReleaseDecisionsInFlight();

        return ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub, () => ownStream.Where(Stands), Decide, logger, "ReleaseRequestWatcher");

        // ContentAs, never a type test: a definition that arrives as a JsonObject/JsonElement reads
        // as ABSENT to `is NodeTypeDefinition`, and a watcher that never matches never says so.
        bool Stands(MeshNode? node) => (node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions) is { } heldDef
                && declines.IsDue(heldDef, BuildInputsToken(ModulesHashOf(hub), heldDef.CurrentSourceVersions)))
            || (node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions) is { } def
            && def.RequestedReleaseAt is { } req
            // Strictly past our process-local COMMIT high-water — a flapped-back
            // older value (or a duplicate emission of an already-committed
            // trigger) never matches.
            && dispatchHighWater.IsPast(req)
            // …and strictly past the on-node last-handled stamp (cross-silo /
            // restart consistency; owner-written via UpdateOwn, so it never flaps).
            && (def.LastReleaseRequestHandledAt is null
                || req > def.LastReleaseRequestHandledAt.Value)
            // Settled, OR in flight for longer than any real compile (InFlightCompileIsStale):
            // a request must never be filtered out for good by a status that will not settle.
            // Whether the stale status is really abandoned is decided in the callback, from the
            // compile's own activity — age is only the floor.
            && (def.CompilationStatus is not CompilationStatus.Pending
                                      and not CompilationStatus.Compiling
                || InFlightCompileIsStale(def, req) is not null));

        void Decide(MeshNode? node)
        {
            // 🚨 The trigger value OBSERVED by the Where for THIS emission.
            // Everything below uses this CAPTURED value — never a fresh
            // def.RequestedReleaseAt re-read, which can have flapped back to
            // an older value by the time the Update lambda runs on the
            // action block (see the high-water comment above).
            var observed = node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
            var liveInputs = BuildInputsToken(ModulesHashOf(hub), observed?.CurrentSourceVersions);
            // The re-judgement of a held type whose decline inputs moved. A genuine request
            // (past both gates) is always an ordinary request; only a held record with no
            // request standing, or one already handled, is a re-judgement.
            var askedAt = observed?.RequestedReleaseAt;
            var kind = declines.Classify(
                observed, liveInputs, askedAt is { } at && dispatchHighWater.IsPast(at));
            if (kind == ReleaseTrigger.None) return;
            var rejudge = kind == ReleaseTrigger.Rejudge;
            var triggerAt = rejudge ? DateTimeOffset.UtcNow : askedAt ?? DateTimeOffset.UtcNow;
            void AdvanceHighWater()
            {
                // A re-judgement carries no request: advancing the mark to "now" would drop
                // a genuine request stamped a moment earlier but delivered later.
                if (!rejudge) dispatchHighWater.Advance(triggerAt);
            }
            // 🚨 NO high-water advance here. The mark advances ONLY on the
            // Update's COMMIT path below — where LastReleaseRequestHandledAt
            // is actually stamped. Advancing eagerly at dispatch time lost
            // any trigger whose Update bailed (issue #185; see the
            // high-water comment above).
            // 🅿️ Deliberate retry → un-park so the explicit rebuild is allowed through
            // the compile watcher's parked short-circuit (and the attempt budget resets).
            parkRegistry?.Unpark(hubPath);
            // …and refund the AUTOMATIC re-drive budget (#1793): a human asking for a build
            // is the strongest signal that a give-up should be reconsidered, so a type that
            // exhausted its automatic attempts is eligible again after an explicit Compile.
            parkRegistry?.ResetFailureRedrives(hubPath);
            logger?.LogInformation(
                "[ReleaseRequestWatcher] {HubPath}: handling RequestedReleaseAt={Req} (force={Force}, lastHandled={Handled})",
                hubPath, triggerAt,
                node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions)?.RequestedReleaseForce,
                node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions)?.LastReleaseRequestHandledAt);
            // 🚨 Decide only against a source snapshot at least as new as THIS REQUEST.
            // CurrentSourceVersions is published from a synced query that trails a source
            // write, so "edit, then Compile" could be judged "satisfied" against the
            // pre-edit snapshot and stamped handled with nothing dispatched — the edit was
            // then never built (PlatformCompatibilityLadderTest rung 4). The versions the
            // request is made against are read from each source's OWNER, and the decision
            // below waits until the published snapshot shows them. See
            // AwaitSourceSnapshotCurrent.
            var requestedAgainst = node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions)!;
            if (requestedAgainst.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling)
            {
                // Only reachable past the age floor (the Where above). Never silent, and never
                // a clobber of a compile that is genuinely running.
                SettleAbandonedInFlight(hub, workspace, requestedAgainst, triggerAt, hubPath, logger);
                return;
            }
            // The decision under way for this request sees every later state of the node itself: it
            // waits on the own stream and decides on the current node. So this emission only asks for
            // one more look once that decision has ended, in case it ended without a commit.
            if (!rejudge && !deciding.TryBegin(triggerAt)) return;
            AwaitSourceSnapshotCurrent(hub, ownStream, requestedAgainst, hubPath, logger)
            .SelectMany(snapshot => workspace.GetMeshNodeStream().Update(curr =>
            {
                if (curr.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions) is not { } def) return curr;
                // 🚨 #1834 — fulfil a pending adoption stamp BEFORE the satisfied-branch
                // reads IsDirty, in the same write. This is the last ordering in which the
                // adoption could still be thrown away: the sources watcher has published
                // CurrentSourceVersions, the standalone stamp watcher's write has not
                // committed yet, and the release request arrives in between — the node then
                // reads dirty and recompiles the build that was just adopted. Reading the
                // owner's own pair here is authoritative, so nothing is widened: the branch
                // still requires a genuinely non-dirty definition.
                //
                // 🚨 #2813 — …but ONLY when the three-way can actually be answered. An
                // adopted fingerprint whose live counterpart the owner has not published
                // yet is inconclusive, and the request is one-shot: fulfilling it here
                // would spend the refusal on an absence and record AdoptedUnverified
                // permanently. Leaving it standing costs a recompile of a type that may
                // have been adoptable — the safe direction, and the one #1834 was
                // optimising away, not the one it was preventing.
                //
                // 🚨 #4208 — and the same rule for a live fingerprint computed over an
                // EMPTY source set, which is a well-formed value that establishes nothing.
                // CanJudgeAdoption is the one place both absences are named.
                if (def.RequestedSourceStampAt is not null
                    && def.CurrentSourceVersions is { } liveSources
                    && CanJudgeAdoption(def, liveSources))
                    def = ApplyAdoptedSourceStampAndReport(def, liveSources, hub, hubPath, logger);
                // 🚨 Gate on the CARRIED triggerAt, NOT def.RequestedReleaseAt
                // (which may have flapped back to an older value). Already
                // handled at or beyond this trigger? bail.
                if (def.LastReleaseRequestHandledAt is { } handled
                    && triggerAt <= handled)
                    return curr;
                // Double-check status inside the lambda — OWN's state may have
                // transitioned to Pending/Compiling between the outer Where
                // matching and this lambda running (an earlier trigger's commit
                // in the same burst, or a concurrent kickoff). Returning `curr`
                // unchanged is safe BECAUSE the high-water was not advanced for
                // this trigger: it stays strictly above both gates, so the next
                // settled emission (Status = Ok / Error after the in-flight
                // compile) re-fires it and drives a fresh Pending flip → fresh
                // compile with the user's latest edits.
                if (def.CompilationStatus is CompilationStatus.Pending
                                          or CompilationStatus.Compiling)
                {
                    // 🚨 CONSUME a trigger the in-flight compile already satisfies (#2544).
                    // Parking every such trigger is what turned one logical event into N
                    // sequential compiles: the high-water is deliberately not advanced, so
                    // the trigger re-fires on the FIRST COMPILE'S OWN terminal write-back —
                    // the compile does not re-trigger itself, it is the clock that releases
                    // the next queued one. Measured in production as pairs 65 ms apart and
                    // seven compiles for one merge.
                    //
                    // When the in-flight compile was dispatched for exactly these inputs it
                    // will produce byte-for-byte what this request asks for, so re-running
                    // it buys nothing and costs an instance-hub invalidation plus a
                    // "newer build available" adornment. Force still always compiles, and
                    // an UNSTAMPED in-flight compile (a direct Pending flip from one of the
                    // kickoff paths, which never sets the token) parks exactly as before —
                    // absorbing against an unknown input set would be a guess.
                    var requestedToken = BuildInputsToken(
                        GuardsOf(hub).ModulesHash, def.CurrentSourceVersions);
                    if (snapshot.Established && IsSatisfiedByInFlightCompile(def, requestedToken))
                    {
                        logger?.LogInformation(
                            "[ReleaseRequestWatcher] {HubPath}: release request absorbed — a "
                            + "compile is already in flight for these exact inputs, so it "
                            + "produces what this request asks for", hubPath);
                        AdvanceHighWater();
                        return curr with
                        {
                            Content = def with
                            {
                                LastReleaseRequestHandledAt =
                                    def.LastReleaseRequestHandledAt is { } a && a > triggerAt
                                        ? def.LastReleaseRequestHandledAt
                                        : triggerAt,
                                RequestedReleaseBy = null,
                            }
                        };
                    }
                    return curr;
                }
                // #1707 slice 3 — "if yes, we take it; if no, we generate": a release
                // request arriving while the CURRENT state already holds a VALID build of
                // the CURRENT sources (typically just ADOPTED from a prebuilt bundle by
                // the install/push consumption, or compiled by another replica) is
                // SATISFIED, not recompiled — the trigger is consumed on the same commit
                // path a compile dispatch would use, so it can never re-fire, and the
                // request's outcome is byte-for-byte what a recompile would have produced.
                // RequestedReleaseForce stays the user's escape hatch: an explicit force
                // always compiles.
                if (!def.RequestedReleaseForce
                    // A snapshot whose currency could not be established never satisfies
                    // a request — compiling is the safe direction (AwaitSourceSnapshotCurrent).
                    && snapshot.Established
                    && def.CompilationStatus is CompilationStatus.Ok
                    && !def.IsDirty
                    && !ContradictsLiveSource(def)
                    && HasUsableBuild(curr, def, GuardsOf(hub)))
                {
                    logger?.LogInformation(
                        "[ReleaseRequestWatcher] {HubPath}: release request satisfied by the "
                        + "existing current build (adopted or already compiled) — no compile "
                        + "dispatched", hubPath);
                    AdvanceHighWater();
                    return curr with
                    {
                        Content = def with
                        {
                            LastReleaseRequestHandledAt =
                                def.LastReleaseRequestHandledAt is { } sat && sat > triggerAt
                                    ? sat
                                    : triggerAt,
                            RequestedReleaseBy = null,
                        }
                    };
                }
                // COMMIT: this is the one path that stamps
                // LastReleaseRequestHandledAt — advance the in-memory
                // high-water in the same breath so the two marks never diverge.
                AdvanceHighWater();
                // Stamp WHAT this dispatch is for, on the same commit that flips to
                // Pending, so a later trigger for the same inputs can be recognised as
                // already satisfied instead of queued behind it. Since #3390 that is the
                // ONE Pending door every flipper goes through, not a courtesy this one
                // site pays.
                return curr with
                {
                    Content = DispatchPending(def, GuardsOf(hub).ModulesHash) with
                    {
                        // Stamp the CARRIED trigger value, never the
                        // (possibly flapped-back) live value, and never
                        // below the existing stamp — the on-node stamp is
                        // monotonic too.
                        LastReleaseRequestHandledAt =
                            def.LastReleaseRequestHandledAt is { } h && h > triggerAt
                                ? def.LastReleaseRequestHandledAt
                                : triggerAt
                    }
                };
            }))
            .Finally(() =>
            {
                if (rejudge || !deciding.End(triggerAt)) return;
                ownStream.Take(1).Where(Stands).TakeUntil(hub.ShuttingDown).Subscribe(
                    Decide,
                    ex => logger?.LogWarning(ex,
                        "[ReleaseRequestWatcher] {HubPath}: the own node could not be read again after a decision",
                        hubPath));
            })
            .Subscribe(
                _ => { },
                ex => logger?.LogWarning(ex,
                    "[ReleaseRequestWatcher] {HubPath}: failed to dispatch release", hubPath));
        }
    }

    /// <summary>
    /// The outcome of <see cref="AwaitSourceSnapshotCurrent"/>: the NodeType's own node once its
    /// published source snapshot is at least as new as the versions the sources' owners hold, and
    /// whether that could be ESTABLISHED at all.
    /// </summary>
    /// <param name="Node">The own node to decide against.</param>
    /// <param name="Established">False when a source's owner could not be read: the snapshot's
    /// currency is then unknown, and no "already satisfied" / "already up to date" verdict may be
    /// drawn from it — the caller compiles instead.</param>
    public sealed record SourceSnapshotCurrency(MeshNode Node, bool Established);

    /// <summary>
    /// 🚨 <b>A release decision is never drawn from a source snapshot older than the request.</b>
    ///
    /// <para><see cref="NodeTypeDefinition.CurrentSourceVersions"/> is published by
    /// <see cref="InstallSourcesWatcher"/> from the type's SYNCED source query, which trails a
    /// source write: the edit commits on the source node's own hub and reaches the query through the
    /// change feed a moment later. A release request written inside that window ("edit, then
    /// Compile") read <c>IsDirty == false</c>, was stamped handled as "satisfied by the existing
    /// current build", and dispatched nothing — the edit was never built.</para>
    ///
    /// <para>This reads the LIVE version of every source the record names from that source's OWNER
    /// (one authoritative point read each, as System — the same identity the source-set read uses,
    /// for the same self-call reason), i.e. the versions the request was made against, and emits the
    /// own node the first time its published snapshot shows all of them (a path the owner no longer
    /// holds must be gone from it too). Reactive: the own stream IS the wait, no timer. A source
    /// whose owner cannot be read makes the result <see cref="SourceSnapshotCurrency.Established"/>
    /// = false, emitted at once.</para>
    ///
    /// <para>Paths are taken from <see cref="NodeTypeDefinition.CurrentSourceVersions"/> only — a
    /// path the mesh has published, never a guess (a point read of an absent path is the storm
    /// shape). A source ADDED in the window is therefore not covered here; its discovery is the
    /// source query's job.</para>
    /// </summary>
    /// <param name="hub">The NodeType's own hub.</param>
    /// <param name="ownStream">The own node stream.</param>
    /// <param name="requestedAgainst">The definition as the request was observed.</param>
    /// <param name="hubPath">The NodeType path, for logs.</param>
    /// <param name="logger">Logger.</param>
    /// <returns>One emission — the own node to decide against — or none when the hub shuts down first.</returns>
    public static IObservable<SourceSnapshotCurrency> AwaitSourceSnapshotCurrent(
        IMessageHub hub, IObservable<MeshNode?> ownStream, NodeTypeDefinition requestedAgainst,
        string hubPath, ILogger? logger)
        => AwaitSourceSnapshotCurrentWithin(hub, ownStream, requestedAgainst, hubPath, logger, SourceSnapshotWaitBudget);

    /// <summary>The same wait with its budget named - the tests' seam; production uses
    /// <see cref="SourceSnapshotWaitBudget"/>.</summary>
    internal static IObservable<SourceSnapshotCurrency> AwaitSourceSnapshotCurrentWithin(
        IMessageHub hub, IObservable<MeshNode?> ownStream, NodeTypeDefinition requestedAgainst,
        string hubPath, ILogger? logger, TimeSpan budget)
        // Teardown ends the read and the wait at its first instant, so neither caller's decision
        // can reach a dying hub nor keep a cross-hub read pending through Quiescing.
        => AwaitSourceSnapshotCurrentCore(hub, ownStream, requestedAgainst, hubPath, logger, budget)
            .TakeUntil(hub.ShuttingDown);

    private static IObservable<SourceSnapshotCurrency> AwaitSourceSnapshotCurrentCore(
        IMessageHub hub, IObservable<MeshNode?> ownStream, NodeTypeDefinition requestedAgainst,
        string hubPath, ILogger? logger, TimeSpan budget)
    {
        var paths = requestedAgainst.CurrentSourceVersions?.Keys
            .OrderBy(p => p, StringComparer.Ordinal).ToArray() ?? [];
        // ContentAs, never a type test on Content: the definition can arrive as a JsonObject /
        // JsonElement, which a type test reads as absent (ObjectAsExtensions).
        NodeTypeDefinition? DefinitionOf(MeshNode? n) => n.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
        var current = ownStream.Where(n => DefinitionOf(n) is not null).Take(1)
            .Select(n => new SourceSnapshotCurrency(n!, true));
        if (paths.Length == 0)
            return current;
        var access = hub.ServiceProvider.GetService<AccessService>();
        return access.RunAsSystem(() => paths
                .Select(path => hub.GetMeshNodeOutcome(path, onTimeout: ReadTimeoutBehavior.EmitNull)
                    .Take(1)
                    .Select(outcome => (Path: path, Outcome: outcome)))
                .MergeInline()
                .ToList())
            .SelectMany(reads =>
            {
                var unreadable = reads.FirstOrDefault(r => r.Outcome.Status == NodeReadStatus.Unavailable);
                if (unreadable.Path is not null)
                {
                    logger?.LogWarning(
                        "[ReleaseRequestWatcher] {HubPath}: the owner of source {Source} could not be read, so "
                        + "whether the source snapshot is current is unknown — deciding as NOT up to date",
                        hubPath, unreadable.Path);
                    return current.Select(c => c with { Established = false });
                }
                // A source whose CODE the snapshot's digest still shows is not behind, whatever
                // timestamp its owner now holds: the write that moved it touched metadata only
                // (SourceVersionCarry), and the snapshot deliberately keeps the older version.
                var live = System.Collections.Immutable.ImmutableDictionary.ToImmutableDictionary(
                    reads,
                    r => r.Path,
                    r => r.Outcome.Node is { } n
                        ? (SourceVersionCarry.ShowsSameCode(requestedAgainst.CurrentSourceDigests, r.Path, n)
                            ? Math.Min(OwnerVersionAsStored(n),
                                requestedAgainst.CurrentSourceVersions is { } cv && cv.TryGetValue(r.Path, out var held)
                                    ? held : OwnerVersionAsStored(n))
                            : OwnerVersionAsStored(n))
                        : (long?)null);
                if (!SnapshotShows(requestedAgainst.CurrentSourceVersions, live))
                    logger?.LogInformation(
                        "[ReleaseRequestWatcher] {HubPath}: the source snapshot is behind the request ({Source}) "
                        + "— deciding once it shows the versions the sources' owners hold",
                        hubPath, FirstBehind(requestedAgainst.CurrentSourceVersions, live));
                // 🚨 #8413 — the wait is BOUNDED. An unbounded wait is a request that is neither handled
                // nor refused: when the published snapshot never reaches the owners' versions (a source
                // whose owner reads a version the snapshot's query never shows, a binding that went
                // quiet), RequestedReleaseAt stayed past LastReleaseRequestHandledAt for good — across
                // a restart too, because the same disagreement is rebuilt from the same rows — and the
                // installed update never became effective while the page read "needs a compile".
                // Past the budget the snapshot's currency is UNKNOWN, which is what Established=false
                // says: the caller then compiles (never "satisfied"), the safe direction.
                return WithinSnapshotBudget(
                    ownStream
                        .Where(n => DefinitionOf(n) is { } d && SnapshotShows(d.CurrentSourceVersions, live))
                        .Take(1)
                        .Select(n => new SourceSnapshotCurrency(n!, true)),
                    Observable.Defer(() =>
                    {
                        logger?.LogWarning(
                            "[ReleaseRequestWatcher] {HubPath}: the source snapshot did not reach the versions the "
                            + "sources' owners hold within {Budget} (first behind: {Source}) — its currency is "
                            + "unknown, so the request is decided as NOT up to date and compiles (#8413)",
                            hubPath, budget, FirstBehind(requestedAgainst.CurrentSourceVersions, live));
                        return current.Select(c => c with { Established = false });
                    }),
                    budget);
            });
    }

    /// <summary>
    /// 🚨 #8413 — the owner's version of a source AS THE DURABLE SNAPSHOT CAN SHOW IT.
    ///
    /// <para>The owner's hub holds the node it stamped: <c>NodeUpdatePipeline</c> mints
    /// <see cref="MeshNode.LastModified"/> from a raw <c>UtcNow</c> (100 ns ticks), while the store
    /// the source query reads back keeps whole MICROSECONDS (<see cref="MeshNode.StorageStable"/>).
    /// Compared tick for tick, a source whose hot owner holds <c>…3715</c> against a snapshot built
    /// from the stored <c>…371</c> is "behind" for as long as that hub lives (nine writes in ten),
    /// so the wait ran its whole budget and the request compiled as "currency unknown" - measured
    /// 2026-11-26: 29 / 60 / 194 warnings in 7 days on memex / memex-cloud / build, bursting while a
    /// person edits and presses Compile, and confirmed against the live nodes (the hub answers
    /// <c>20:27:30.6323715</c>, the store <c>20:27:30.632371</c>). Both readings are the SAME write;
    /// this puts the owner's side on the store's grid. A snapshot carrying the full tick (a change
    /// feed value) is never below its own floor, so it is still accepted.</para>
    ///
    /// <para>Only a real timestamp is floored; the <see cref="MeshNode.Version"/> fallback is a
    /// counter and is returned as is (flooring it would turn 11 into 10).</para>
    /// </summary>
    /// <param name="node">The owner's current source node.</param>
    internal static long OwnerVersionAsStored(MeshNode node) =>
        node.LastModified.UtcTicks > NodeTypeDefinition.UnknownSourceVersionTicks
            ? MeshNode.StorageStable(node.LastModified).UtcTicks
            : node.Version;

    /// <summary>The bound itself: the wait for a current snapshot, or — once <paramref name="budget"/>
    /// has passed without one — the fallback that decides against an UNESTABLISHED snapshot.</summary>
    internal static IObservable<SourceSnapshotCurrency> WithinSnapshotBudget(
        IObservable<SourceSnapshotCurrency> wait, IObservable<SourceSnapshotCurrency> fallback, TimeSpan budget)
        => wait.Timeout(budget, fallback);

    /// <summary>How long <see cref="AwaitSourceSnapshotCurrent"/> waits for the published source
    /// snapshot to show the versions the sources' owners hold. Normal lag is a change-feed hop; this
    /// is the bound past which the wait is a defect, not a race (#8413).</summary>
    internal static readonly TimeSpan SourceSnapshotWaitBudget = TimeSpan.FromSeconds(30);

    /// <summary>Whether <paramref name="snapshot"/> is at least as new as the owners' live versions:
    /// every path it still lists shows the owner's version or newer (an owner-deleted path must be
    /// gone), and a path it no longer lists has left the source set — newer, never staler.</summary>
    internal static bool SnapshotShows(
        IReadOnlyDictionary<string, long>? snapshot, IReadOnlyDictionary<string, long?> live)
        => FirstBehind(snapshot, live) is null;

    private static string? FirstBehind(
        IReadOnlyDictionary<string, long>? snapshot, IReadOnlyDictionary<string, long?> live)
    {
        foreach (var (path, version) in live.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            long published = 0;
            var has = snapshot is not null && snapshot.TryGetValue(path, out published);
            // A path the snapshot no longer lists has LEFT the source set, and that is newer than
            // the request, never staler: every path read here was listed by the snapshot the request
            // was observed with. The source query owns MEMBERSHIP — a source retyped away from Code,
            // excluded by an edited Sources/Tests query or deleted leaves it while its owner may
            // still hold a newer node — so an absent path is the converged answer, and waiting for
            // it to reappear at the owner's version would wait forever.
            if (!has)
                continue;
            // Still listed: it must show at least the owner's version, and an owner-deleted source
            // must leave the snapshot first.
            if (version is null || published < version.Value)
                return path;
        }
        return null;
    }

    /// <summary>
    /// One pass of <see cref="InstallAdoptedSourceStampWatcher"/>'s write, as a pure function of the
    /// node it is handed: the stamp is applied through <paramref name="apply"/> when a request is
    /// standing, the owner's snapshot is published and the hub is not leaving; otherwise the node is
    /// returned unchanged (a no-op write). It deliberately touches no commit mark — whether the
    /// request was consumed is decided from the node the write COMMITTED
    /// (<see cref="AdoptedSourceStampLedger.RecordCommit"/>), never from the lambda having run (#1105).
    /// </summary>
    /// <param name="curr">The owner's current node, as the write sees it.</param>
    /// <param name="apply">The stamp judgement — <see cref="ApplyAdoptedSourceStampAndReport"/> in production.</param>
    /// <param name="isLeaving">Whether the hub is shutting down (#3129).</param>
    /// <returns>The node to write.</returns>
    internal static MeshNode StampOnce(
        MeshNode curr,
        Func<NodeTypeDefinition, IReadOnlyDictionary<string, long>, NodeTypeDefinition> apply,
        Func<bool> isLeaving)
    {
        if (curr.Content is not NodeTypeDefinition def) return curr;
        // Consumed between the emission and this lambda (the sources watcher's publication or a
        // release dispatch got there first) — a legitimate no-op.
        if (def.RequestedSourceStampAt is null) return curr;
        if (def.CurrentSourceVersions is not { } liveSources) return curr;
        // #3129 — shutdown may have begun between the emission and this lambda; an unchanged node
        // is a NO-OP write.
        if (isLeaving()) return curr;
        return curr with { Content = apply(def, liveSources) };
    }

    /// <summary>
    /// The adopted source-stamp watcher's record of which stamp requests a CONFIRMED write consumed
    /// (#1105). One instance per watcher install, captured in its closure — never static.
    ///
    /// <para>🚨 <b>Why "committed" means confirmed, not attempted.</b> The watcher reads an emission
    /// that still carries a request it has already committed as NON-CONVERGENCE and logs it at
    /// Error. That reading is only true if "committed" means the write landed AND consumed the
    /// request. Advancing the mark inside the write's lambda — as the watcher used to — made it mean
    /// "a pass was attempted", and two ordinary outcomes then produced the Error with nothing wrong:
    /// a write that faulted after its lambda ran, and a judgement the stamp itself deferred
    /// (<see cref="ApplyAdoptedSourceStamp"/> returns the definition untouched, request standing,
    /// while the adoption cannot be judged). Both leave the request open for the next emission,
    /// which is exactly what must happen — and which the stale mark reported as a failure.</para>
    /// </summary>
    internal sealed class AdoptedSourceStampLedger
    {
        private readonly MonotonicHighWaterMark mark = new();

        /// <summary>Whether a confirmed write has already consumed the request stamped at <paramref name="requestedAt"/>.</summary>
        /// <param name="requestedAt">The request's <see cref="NodeTypeDefinition.RequestedSourceStampAt"/>.</param>
        /// <returns>True when a confirmed write consumed that request.</returns>
        public bool IsCommitted(DateTimeOffset requestedAt) => !mark.IsPast(requestedAt);

        /// <summary>
        /// Records the outcome of a confirmed write for the request stamped at
        /// <paramref name="requestedAt"/>: the request counts as consumed only when the committed
        /// definition no longer carries it.
        /// </summary>
        /// <param name="committed">The definition the write committed, or null when unreadable.</param>
        /// <param name="requestedAt">The request the pass was run for.</param>
        /// <returns>True when the request was consumed and the mark advanced.</returns>
        public bool RecordCommit(NodeTypeDefinition? committed, DateTimeOffset requestedAt)
        {
            if (committed is null || committed.RequestedSourceStampAt == requestedAt)
                return false;
            mark.Advance(requestedAt);
            return true;
        }
    }

    /// <summary>
    /// Process-local monotonic high-water mark over <see cref="DateTimeOffset"/>
    /// instants for <see cref="InstallReleaseRequestWatcher"/>. Stored as UTC ticks
    /// behind <see cref="System.Threading.Interlocked"/> because the mark is
    /// advanced on the owner's serialized write path (inside the Update lambda's
    /// commit branch) while the watcher's Where reads it on the reduced-stream
    /// emission path — two different serialized contexts, and a bare
    /// <c>Nullable&lt;DateTimeOffset&gt;</c> (16 bytes) is not tear-free across
    /// them. Instance per watcher install (captured in the subscription closure);
    /// never static (NoStaticState.md).
    /// </summary>
    private sealed class MonotonicHighWaterMark
    {
        // long.MinValue = "nothing committed yet": every real trigger is past it.
        private long utcTicks = long.MinValue;

        /// <summary>True when <paramref name="candidate"/> is STRICTLY past the mark.</summary>
        public bool IsPast(DateTimeOffset candidate) =>
            candidate.UtcTicks > System.Threading.Interlocked.Read(ref utcTicks);

        /// <summary>Advances the mark to <paramref name="candidate"/> if (and only if)
        /// it moves forward — monotonic under concurrent advancers.</summary>
        public void Advance(DateTimeOffset candidate)
        {
            var c = candidate.UtcTicks;
            long seen;
            while (c > (seen = System.Threading.Interlocked.Read(ref utcTicks))
                   && System.Threading.Interlocked.CompareExchange(ref utcTicks, c, seen) != seen)
            {
            }
        }
    }

    /// <summary>
    /// The release requests <see cref="InstallReleaseRequestWatcher"/> is deciding right now, by the
    /// request's timestamp. A repeat of one under way starts nothing; it is only noted, so the watcher
    /// looks at the current node once more when that decision ends. Instance per watcher install.
    /// </summary>
    private sealed class ReleaseDecisionsInFlight
    {
        // Request -> whether it was seen again while under way. The note and the removal must exclude
        // each other, or a repeat that arrives as the decision ends would be lost.
        private readonly Dictionary<DateTimeOffset, bool> seenAgain = [];

        /// <summary>True when no decision for <paramref name="request"/> is under way; it is now.</summary>
        public bool TryBegin(DateTimeOffset request)
        {
            lock (seenAgain)
            {
                if (seenAgain.TryAdd(request, false)) return true;
                seenAgain[request] = true;
                return false;
            }
        }

        /// <summary>Ends the decision; true when the request was seen again meanwhile.</summary>
        public bool End(DateTimeOffset request)
        {
            lock (seenAgain)
                return seenAgain.Remove(request, out var again) && again;
        }
    }

    /// <summary>
    /// The live MeshWeaver framework identity a compiled NodeType release is pinned to —
    /// delegates to <see cref="FrameworkBuildIdentity.FrameworkVersion"/> (MeshWeaver.Compiler,
    /// the toolchain assembly the identity is anchored on since #1707). A mismatch against a
    /// NodeType's <c>CompiledFrameworkVersion</c> means "recompile". Kept as a delegating shim so
    /// the many Graph-internal consumers (and the IVT'd bake pipeline) need no re-pointing.
    /// </summary>
    internal static string FrameworkVersion => FrameworkBuildIdentity.FrameworkVersion;

    /// <summary>
    /// This process's platform build (<see cref="Mesh.PlatformBuildInfo.PlatformVersion"/>, the
    /// <c>+sha</c> build metadata stripped), or null when it is not known — the FLOOR every compile
    /// and adoption stamps as <see cref="NodeTypeDefinition.CompiledPlatformVersion"/>, and the
    /// running side of the floor/ceiling comparison (policy platform-backwards-compatibility).
    /// </summary>
    internal static string? LivePlatformVersion
    {
        get
        {
            var version = Mesh.PlatformBuildInfo.PlatformVersion;
            if (string.IsNullOrWhiteSpace(version) || version == "unknown")
                return null;
            var plus = version.IndexOf('+');
            return plus < 0 ? version : version[..plus];
        }
    }

    /// <summary>Degradation warning from the identity resolution (a torn/unusable surface
    /// manifest fell back to the stamp/MVID layer), or null on the happy path — see
    /// <see cref="FrameworkBuildIdentity.FrameworkVersionWarning"/>.</summary>
    internal static string? FrameworkVersionWarning => FrameworkBuildIdentity.FrameworkVersionWarning;

    /// <summary>
    /// True when a NodeType's persisted compile state is backed by a compiled
    /// assembly that was compiled against the CURRENT MeshWeaver framework
    /// version — the condition under which the compile kickoff may safely skip
    /// a (re)compile. Self-healing across <c>Status=Error</c>:
    /// <c>LatestAssembly{Collection,Path}</c> and <c>CompiledFrameworkVersion</c>
    /// are only ever populated by a <i>successful</i> compile write-back, so
    /// if all three match the current framework, a prior compile produced a
    /// usable assembly even if a subsequent compile failed (e.g. ALC file lock
    /// during cross-test re-write) and left <c>Status=Error</c> behind in the
    /// persisted JSON. Activation re-uses the existing assembly via
    /// <see cref="IAssemblyStore.TryGetAssemblyPath"/>; if the store has lost
    /// the bytes, activation's <c>TriggerRecompileAndRetry</c> kicks a fresh
    /// compile. Trusting the assembly fields here gates the kickoff against
    /// pointless recompiles that pollute <c>Status</c> further on failure.
    ///
    /// <para><b>Framework match is the freshness check.</b> A MeshWeaver
    /// redeploy changes <see cref="FrameworkVersion"/> (semver or, in dev
    /// builds, Graph.dll's last-write time), invalidating every cached compile.
    /// Mismatch forces a recompile (which mints a new release and leaves the
    /// old one as history for instances still loaded on it).</para>
    ///
    /// <para>This is a metadata-only check — no <see cref="IAssemblyStore"/>
    /// probe, no <c>File.Exists</c>. The kickoff path prefers a redundant
    /// compile over a blocking store round-trip on every stream emission;
    /// the runtime miss is caught later when activation tries to hydrate the
    /// assembly and the store reports a miss.</para>
    ///
    /// <para><b>The modules fingerprint is DECISIVE (#1664 step 11).</b> When the caller passes
    /// the mesh's live <see cref="InstalledModulesFingerprint.Hash"/> as
    /// <paramref name="modulesHash"/>, a build stamped with a DIFFERENT non-null
    /// <see cref="NodeTypeDefinition.CompiledModulesHash"/> is not usable — a module-only update
    /// (framework MVID unchanged, module MVIDs changed) must invalidate baked builds that could
    /// reference the replaced module, which the framework rule cannot see once modules ship
    /// separately from the image. Two deliberate MATCH cases: a <c>null</c> STAMP is grandfathered
    /// (compiled before modules joined the compile surface — the framework rule alone governs it,
    /// per the contract on <see cref="NodeTypeDefinition.CompiledModulesHash"/>), and a
    /// <c>null</c> CALLER (no mesh in scope to resolve the fingerprint from) keeps the legacy
    /// framework-only behavior. The empty string is NOT null — it is the real stamped hash of a
    /// zero-module mesh and compares like any other value.</para>
    /// </summary>
    internal static bool HasUsableBuild(MeshNode node, NodeTypeDefinition def, string? modulesHash = null) =>
        HasUsableBuild(node, def, modulesHash is null ? null : new BuildGuards(modulesHash, null, ""));

    /// <summary>
    /// <see cref="HasUsableBuild(MeshNode, NodeTypeDefinition, string?)"/> with the full build
    /// guards (#1707 slice 2): when the definition carries a per-type
    /// <see cref="NodeTypeDefinition.CompiledDependencies"/> record AND the guards carry a
    /// resolver, the RECORD decides — every stamped (name → surface-id) pair must still resolve
    /// identically in this environment, so a module update invalidates only its dependents and
    /// the instance-wide fingerprint stops keying anything. Null record or null resolver falls
    /// back to the legacy whole-set modules-hash rule.
    /// </summary>
    internal static bool HasUsableBuild(MeshNode node, NodeTypeDefinition def, BuildGuards? guards) =>
        !string.IsNullOrEmpty(def.LatestAssemblyCollection)
        && !string.IsNullOrEmpty(def.LatestAssemblyPath)
        && string.Equals(def.CompiledFrameworkVersion, FrameworkVersion, StringComparison.Ordinal)
        && DependenciesValid(def, guards);

    /// <summary>
    /// The dependency clause shared by <see cref="HasUsableBuild(MeshNode, NodeTypeDefinition, BuildGuards?)"/>
    /// and <see cref="HasStaleFrameworkBuild(NodeTypeDefinition, BuildGuards?)"/>: record-based
    /// when a record and a resolver are both present, legacy modules-hash otherwise (null stamp
    /// or null live hash = MATCH, exactly the pre-#1707 grandfathering).
    /// </summary>
    private static bool DependenciesValid(NodeTypeDefinition def, BuildGuards? guards)
    {
        if (guards is null)
            return true;
        if (def.CompiledDependencies is { } record && guards.DependencyIdOf is not null)
            // 🚨 The RE-EVALUATION LANE's read half (#1976). With no live digest on the guards
            // this is byte-for-byte the metadata-only rule it replaced: LiveContentKeyOf returns
            // null, FindMismatchAfterReevaluation demotes nothing, and the toolchain entry decides
            // exactly as before. With one, the content key answers directly — and it is decisive
            // in BOTH directions (a moved generated input invalidates a record whose metadata
            // entries all still match, which no other check in the framework can see).
            return Compiler.CompiledDependencies.FindMismatchAfterReevaluation(
                record, guards.DependencyIdOf, guards.ToolchainId,
                Compiler.CompiledDependencies.LiveContentKeyOf(
                    record, guards.DependencyIdOf, guards.LiveGeneratedInputDigest)) is null;
        return guards.ModulesHash is null
            || def.CompiledModulesHash is null
            || string.Equals(def.CompiledModulesHash, guards.ModulesHash, StringComparison.Ordinal);
    }

    /// <summary>
    /// The live environment a build's validity is judged against: the per-type dependency-record
    /// resolver + toolchain id (#1707 slice 2) and the legacy installed-module fingerprint.
    /// Resolve once per watcher install via <see cref="GuardsOf"/>.
    /// </summary>
    /// <summary>What the re-evaluation lane decided to do with a build the cheap, metadata-only
    /// predicates have already called stale — see <see cref="DecideStaleBuildAction"/>.</summary>
    internal enum StaleBuildAction
    {
        /// <summary>Compile. The pre-lane default, and every inconclusive case that is not
        /// covered by <see cref="Skip"/>.</summary>
        Rebuild,

        /// <summary>The dependency record's reserved <c>!toolchain</c> entry is restamped and no
        /// compile is dispatched — the demotion, made durable.</summary>
        RestampDependencyRecord,

        /// <summary>Neither: the store already holds bytes for the live framework, so nothing is
        /// rebuilt — and nothing is restamped either.</summary>
        Skip,
    }

    private sealed record StaleBuildOutcome(
        MeshNode Node, StaleBuildAction Action, string? Detail);

    /// <summary>
    /// 🚨 THE BRANCH RULE, pure — the safety property of the whole lane as a checkable table
    /// rather than a shape you have to read the pipeline to see. Same split, and the same reason,
    /// as <see cref="NodeTypeBakeStatus.Classify"/>: <see cref="ResolveStaleBuildAction"/> gathers
    /// the four facts (one node read, one store probe, one regeneration) and this decides.
    ///
    /// <para>🚨 <b>The invariant: a restamp is licensed ONLY when the framework held still.</b>
    /// There, the build the record describes is addressed under THIS tag, so the record and the
    /// bytes are the same thing and the content key's verdict is about exactly them. When the
    /// framework moved, a store hit resolves a DIFFERENT file — the record names a build under the
    /// previous tag, and nothing here has hashed what the live tag returned. Restamping on that
    /// would assert validity for bytes the lane never examined and would suppress the
    /// instance-activation self-heal that corrects the case today
    /// (<c>FrameworkStaleAssembly_SelfHealsOnInstanceActivation</c> went red the one time this
    /// rule was relaxed). Binding a record to bytes it does not name needs the store sidecar
    /// (#1707 residual 1).</para>
    /// </summary>
    /// <param name="frameworkHeldStill">The stamped <c>CompiledFrameworkVersion</c> equals the
    /// live one, so the staleness is a DEPENDENCY drift rather than a roll.</param>
    /// <param name="storeHasLiveFrameworkBytes">The assembly store resolved bytes for this type
    /// under the LIVE framework tag. Only consulted when the framework moved (with it held still
    /// the record's own build is the addressable one).</param>
    /// <param name="verdict">What <see cref="ContentKeyReevaluation.Reevaluate"/> concluded.</param>
    /// <param name="usableAfterReevaluation">
    /// <see cref="HasUsableBuild(MeshNode, NodeTypeDefinition, BuildGuards?)"/> re-asked with the
    /// regenerated digest on the guards — the production predicate itself, so the lane and the
    /// predicate can never disagree about what it just proved.</param>
    /// <param name="recordUnavailable">The record is <see cref="CompilationStatus.Unavailable"/> — a
    /// replica below its package's dependency floor stamped it over the last good build (#6195).
    /// 🚨 On a framework roll with a store HIT such a record is REBUILT, never skipped (review of
    /// #7506): the skip leaves the correction to the instance-activation self-heal, and that heal
    /// deliberately excludes <c>Unavailable</c>, so a skip stranded the type on the overlay on every
    /// replica. The rebuild is bounded like every kickoff — once per hub lifetime, on a replica that
    /// meets the floor — and publishes coordinates for the live framework.</param>
    internal static StaleBuildAction DecideStaleBuildAction(
        bool frameworkHeldStill,
        bool storeHasLiveFrameworkBytes,
        ReevaluationVerdict verdict,
        bool usableAfterReevaluation,
        bool recordUnavailable = false)
    {
        if (frameworkHeldStill)
            return verdict is ReevaluationVerdict.CarryForward && usableAfterReevaluation
                ? StaleBuildAction.RestampDependencyRecord
                : StaleBuildAction.Rebuild;

        // 🚨 The framework moved: NO path here returns RestampDependencyRecord.
        if (!storeHasLiveFrameworkBytes)
            return StaleBuildAction.Rebuild;
        return verdict is ReevaluationVerdict.Rebuild || recordUnavailable
            ? StaleBuildAction.Rebuild
            : StaleBuildAction.Skip;
    }

    /// <summary>
    /// 🚨 THE RE-EVALUATION LANE (#1976) — decide what to do with a NodeType the cheap predicates
    /// have already called stale. It is a SECOND predicate behind a decision that had already been
    /// taken, after <c>Take(1)</c>, so it runs at most once per hub lifetime and only for a type
    /// the framework was already about to act on.
    ///
    /// <para>🚨 <b>The two branches carry DIFFERENT evidence, and only one of them licenses a
    /// restamp.</b> This distinction is the whole safety argument, and getting it wrong is how a
    /// re-evaluation turns into a stale serve.</para>
    ///
    /// <list type="number">
    ///   <item><b>The framework HELD STILL</b> (the staleness is a dependency drift). The build the
    ///   record describes is addressed under THIS tag, so the record and the bytes are the same
    ///   thing, and the content key's verdict is about exactly them. A <c>CarryForward</c> here is
    ///   confirmed against the production predicate itself —
    ///   <see cref="HasUsableBuild(MeshNode, NodeTypeDefinition, BuildGuards?)"/> re-asked with the
    ///   regenerated digest on the guards — and then the record is restamped. Anything else
    ///   compiles, exactly as before.</item>
    ///
    ///   <item><b>The framework MOVED.</b> The store is probed under the LIVE tag, as before. A
    ///   MISS compiles. A HIT used to skip unconditionally; it now re-evaluates, and a
    ///   <c>Rebuild</c> verdict COMPILES — a genuinely new invalidation, because the kickoff is
    ///   <c>Take(1)</c>, so a type whose generated input had moved kept serving the old bytes
    ///   forever. 🚨 But a <c>CarryForward</c> here must NOT restamp. The evidence is about the
    ///   build the RECORD names, which lives under the PREVIOUS tag; the bytes the store just
    ///   resolved are a different file, produced by whoever compiled under the live framework, and
    ///   nothing here has hashed them. Restamping <c>CompiledFrameworkVersion</c> on that would
    ///   assert validity for bytes the lane never examined AND suppress the instance-activation
    ///   self-heal that corrects exactly this case today. Binding the two needs the store sidecar
    ///   (#1707 residual 1) or a cross-generation read — both deliberately out of scope. So the
    ///   branch keeps its pre-lane behaviour: skip, and change nothing.</item>
    /// </list>
    /// </summary>
    private static IObservable<StaleBuildOutcome> ResolveStaleBuildAction(
        IMessageHub hub,
        string hubPath,
        MeshNode node,
        BuildGuards guards,
        IMeshNodeCompilationService compilationService,
        ILogger? logger)
    {
        var def = DefinitionOf(hub, node);
        if (string.Equals(def?.CompiledFrameworkVersion, FrameworkVersion, StringComparison.Ordinal))
            return Reevaluate(hub, hubPath, node, def!, guards, compilationService, logger)
                .Select(r => new StaleBuildOutcome(
                    node,
                    DecideStaleBuildAction(
                        frameworkHeldStill: true,
                        storeHasLiveFrameworkBytes: false,
                        r.Result.Verdict,
                        HasUsableBuild(
                            node, def!, guards with { LiveGeneratedInputDigest = r.Digest })),
                    r.Result.Detail));

        return ResolveAssemblyStore(hub)
            .TryGetAssemblyPath(hubPath, def?.LastCompiledVersion ?? node.Version)
            .Take(1)
            .Catch<string?, Exception>(_ => Observable.Return<string?>(null))
            .SelectMany(path => string.IsNullOrEmpty(path)
                ? Observable.Return(new StaleBuildOutcome(
                    node,
                    DecideStaleBuildAction(false, false, ReevaluationVerdict.Inconclusive, false),
                    null))
                : Reevaluate(hub, hubPath, node, def, guards, compilationService, logger)
                    .Select(r => new StaleBuildOutcome(
                        node,
                        DecideStaleBuildAction(
                            frameworkHeldStill: false,
                            storeHasLiveFrameworkBytes: true,
                            r.Result.Verdict,
                            usableAfterReevaluation: false,
                            recordUnavailable: def?.CompilationStatus is CompilationStatus.Unavailable),
                        r.Result.Detail)));
    }

    /// <summary>
    /// Regenerate this NodeType's compile input and ask <see cref="ContentKeyReevaluation"/> what
    /// it means. Never throws and never blocks: a fault, an unestablished source set or a host
    /// with no regenerating compilation service all yield <see cref="ReevaluationVerdict.Inconclusive"/>,
    /// which restamps nothing.
    /// </summary>
    private static IObservable<(Reevaluation Result, string? Digest)> Reevaluate(
        IMessageHub hub,
        string hubPath,
        MeshNode node,
        NodeTypeDefinition? def,
        BuildGuards guards,
        IMeshNodeCompilationService compilationService,
        ILogger? logger)
    {
        if (def?.CompiledDependencies is not { } record)
            return Observable.Return((new Reevaluation(
                ReevaluationVerdict.Inconclusive,
                "no dependency record is stamped on this build"), (string?)null));

        // The concrete service, not IMeshNodeCompilationService: regeneration is a Graph-internal
        // capability of the compile path, and putting it on the contract interface would make
        // every implementer owe an entry point that only this lane consumes. A host running a
        // different implementation gets INCONCLUSIVE — never a carry-forward.
        if (compilationService is not MeshNodeCompilationService compiler)
            return Observable.Return((new Reevaluation(
                ReevaluationVerdict.Inconclusive,
                "this host's compilation service cannot regenerate a compile input"),
                (string?)null));

        return compiler.RegenerateGeneratedInputDigest(node)
            .Select(digest => (
                Result: ContentKeyReevaluation.Reevaluate(
                    record, guards.DependencyIdOf, guards.ToolchainId, digest),
                Digest: digest))
            .Catch<(Reevaluation Result, string? Digest), Exception>(ex =>
            {
                logger?.LogInformation(ex,
                    "Re-evaluation for {HubPath} could not complete — the build keeps the "
                    + "metadata-only verdict", hubPath);
                return Observable.Return((
                    new Reevaluation(
                        ReevaluationVerdict.Inconclusive, "the re-evaluation faulted"),
                    (string?)null));
            });
    }

    /// <summary>
    /// 🚨 THE RESTAMP (#1976): the dependency record's reserved <c>!toolchain</c> entry is moved to
    /// the live value, because the regenerated compile input proved the proxy it stands for has not
    /// moved. Reached ONLY from the framework-held-still branch of
    /// <see cref="ResolveStaleBuildAction"/>.
    ///
    /// <para><b>What is asserted, and what is not.</b> The claim is exactly "the toolchain's MVID
    /// moved but this build's generated input did not, and every assembly it binds still resolves
    /// identically" — which is what the content-key comparison measured, about the build this
    /// record names, under the tag it is addressed by. Nothing else moves:
    /// <c>CompiledFrameworkVersion</c>, the assembly coordinates, the source snapshot and the
    /// compile status are untouched, and the <c>!input</c> entry and the assembly entries — the
    /// evidence — are carried through verbatim. This is not a compile and it does not pretend to
    /// be one.</para>
    ///
    /// <para><b>Why it is worth writing at all.</b> Without it the lane would have to regenerate
    /// on every activation to reach the same verdict; with it, every metadata-only reader
    /// (<c>HasUsableBuild</c>, the bake probe, the prebuilt seeder) answers correctly on its own.
    /// The trigger re-arms by itself: the next toolchain move mismatches the restamped entry
    /// again.</para>
    /// </summary>
    private static void RestampCarriedForwardBuild(
        IMessageHub hub,
        IWorkspace workspace,
        string hubPath,
        BuildGuards guards,
        string? detail,
        ILogger? logger)
    {
        logger?.LogInformation(
            "Re-evaluation CARRIED FORWARD the build for {HubPath}: the toolchain moved but the "
            + "regenerated compile input did not ({Detail}) — restamping '{Key}' instead of "
            + "recompiling",
            hubPath, detail ?? "content key unchanged", Compiler.CompiledDependencies.ToolchainKey);

        var access = hub.ServiceProvider.GetService<AccessService>();
        using var systemScope = access?.ImpersonateAsSystem();
        workspace.GetMeshNodeStream().Update(curr =>
        {
            if (curr?.Content is not NodeTypeDefinition def) return curr!;
            // Don't clobber an in-flight compile — a concurrent release request or enrichment
            // self-heal may have flipped Pending/Compiling since the verdict was formed, and its
            // write-back is authoritative over this one.
            if (def.CompilationStatus is CompilationStatus.Pending or CompilationStatus.Compiling)
                return curr;
            if (def.CompiledDependencies is not { } record) return curr;
            // 🚨 Re-check the exact state the verdict was formed on, with NO reliance on the
            // demoted rule: the framework must still be the live one (a roll between the verdict
            // and this write would put us on the other branch, where a restamp is not licensed),
            // and the entry must still be the stale one (a genuine rebuild may have landed first).
            if (!string.Equals(def.CompiledFrameworkVersion, FrameworkVersion, StringComparison.Ordinal))
                return curr;
            if (!record.TryGetValue(Compiler.CompiledDependencies.ToolchainKey, out var stamped)
                || string.Equals(stamped, guards.ToolchainId, StringComparison.Ordinal))
                return curr;
            return curr with
            {
                Content = def with
                {
                    CompiledDependencies = Compiler.CompiledDependencies.RestampToolchain(
                        record, guards.ToolchainId),
                },
            };
        }).Subscribe(_ => { },
            ex => logger?.LogWarning(ex,
                "Re-evaluation: restamp Update failed for {HubPath}", hubPath));
    }

    /// <param name="ModulesHash">The legacy instance-wide installed-module fingerprint.</param>
    /// <param name="DependencyIdOf">The live surface-id resolver for the per-type record.</param>
    /// <param name="ToolchainId">The live toolchain id for the record's reserved entry.</param>
    /// <param name="LiveGeneratedInputDigest">🚨 The stage-1 digest of THIS NodeType's compile
    /// input as REGENERATED now (#1976), or null — the overwhelmingly common case — when the
    /// caller did not regenerate. Null means the metadata-only rule applies unchanged; it never
    /// means "unchanged". Only the re-evaluation lane
    /// (<see cref="ResolveStaleBuildAction"/>) supplies it, and only for the ONE type its guards
    /// describe, which is why this rides on the per-hub guards rather than being a resolver.</param>
    internal sealed record BuildGuards(
        string? ModulesHash,
        Func<string, string?>? DependencyIdOf,
        string ToolchainId,
        string? LiveGeneratedInputDigest = null);

    /// <summary>The ONE resolver every call site goes through, so "which live environment" can
    /// never fork between the usable check and the stale check.</summary>
    internal static BuildGuards GuardsOf(IMessageHub hub) =>
        new(ModulesHashOf(hub), DependencyIdResolverOf(hub), ProcessToolchainId);

    /// <summary>
    /// The mesh's live installed-module fingerprint, resolved from the hub's service tree
    /// (<see cref="InstalledModulesFingerprint"/> is a mesh-scoped singleton registered by
    /// <c>AddGraph</c>), or null when the mesh does not register one. Legacy rule input — the
    /// per-type record supersedes it wherever a record is stamped.
    /// </summary>
    internal static string? ModulesHashOf(IMessageHub hub) =>
        hub.ServiceProvider.GetService<InstalledModulesFingerprint>()?.Hash;

    /// <summary>
    /// Whether a NodeType is a MODULE's content — delivered as a prebuilt bundle rather than
    /// authored on this mesh (MeshWeaver#3583). True when a bundle entry on this identity named it
    /// in the pass that just ran (<paramref name="offeredByBundle"/>: adopted, current or declined),
    /// or when the record carries adoption provenance from an earlier identity
    /// (<see cref="NodeTypeDefinition.AdoptedSourceFingerprint"/> survives a local compile;
    /// <see cref="NodeTypeDefinition.BuildProvenance"/> is reset by one, so it only ever ADDS).
    /// Authored content — never offered, never adopted — is not a module's. Pure.
    /// </summary>
    internal static bool IsModuleContent(NodeTypeDefinition def, bool offeredByBundle) =>
        offeredByBundle
        || def.AdoptedSourceFingerprint is { Length: > 0 }
        || def.BuildProvenance is not BuildProvenance.Compiled;

    /// <summary>Why a bundle discovery did not complete: the <paramref name="Cause"/> instance telemetry may
    /// carry (<see cref="CompileRefusalReport"/>) and the full <paramref name="Reason"/> for the log and the page.</summary>
    private sealed record IncompleteDiscovery(string Cause, string Reason);

    /// <summary>The partition a NodeType path belongs to — its top-level segment.</summary>
    internal static string PartitionOf(string nodeTypePath)
    {
        var slash = nodeTypePath.IndexOf('/');
        return slash > 0 ? nodeTypePath[..slash] : nodeTypePath;
    }

    /// <summary>
    /// Whether the partition of <paramref name="nodeTypePath"/> tracks a source on this mesh —
    /// any registered <see cref="IPartitionSourceTracking"/> answering true. ONE emission. A mesh
    /// with no implementation registered has no notion of tracking (a local mesh, CI's disposable
    /// meshes, the bake host) and answers true: compiling stays legal there, exactly as it was.
    ///
    /// <para>🚨 <b>A partition a registered <see cref="IStaticRepoSource"/> materializes is TRACKED</b>
    /// (MeshWeaver#6930, 2026-11-20). The static-repo import rewrites such a partition from the
    /// RUNNING image on every boot (<c>Doc</c> above all), so its live source is not an install's
    /// leftover copy — it is exactly the source the running image ships, which is the one case the
    /// gate's "a local build would serve old code as if it were current" does not describe. Before
    /// this, the image's own documentation NodeTypes read "partition 'Doc' tracks no source", and on
    /// a pod whose shelf held only a bundle from a NEWER platform build (declined on its platform
    /// range) four of them parked at Error with nothing to serve, measured on the company instance
    /// right after its roll to platform 4.</para>
    /// </summary>
    internal static IObservable<bool> PartitionTracksSources(IMessageHub hub, string nodeTypePath)
    {
        var providers = hub.ServiceProvider.GetServices<IPartitionSourceTracking>().ToArray();
        if (providers.Length == 0)
            return Observable.Return(true);
        var partition = PartitionOf(nodeTypePath);
        if (IsMaterializedFromTheImage(hub, partition))
            return Observable.Return(true);
        return providers
            .Select(p => p.IsTracked(partition).Take(1))
            .CombineLatest()
            .Select(answers => answers.Any(tracked => tracked))
            .Take(1);
    }

    /// <summary>How long the untracked-module gate waits for the boot bundle seeding pass before it
    /// judges a type anyway (#8440). Generous: a roll pod is not ready while the pass runs, and a
    /// type left Pending a little longer costs nothing, while a park written before the pass
    /// adopted the type costs the whole roll. A pass that never releases costs this delay once.</summary>
    /// <summary>How long the untracked-module gate waits for the boot's registry listing before it judges
    /// anyway (#8619). A listing that never answers costs a type that would park one delay, once.</summary>
    internal static readonly TimeSpan RetiredListingWait = TimeSpan.FromSeconds(90);

    internal static readonly TimeSpan BootSeedingWaitBudget = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 🚨 THE ORDERING the untracked-module gate needs (MeshWeaver#8440): emits ONCE when the gate
    /// may judge <paramref name="hubPath"/> — no boot bundle seeding pass is in flight, no adoption
    /// of this path is in flight, and the type's CURRENT record is not covered by an adoption — and
    /// completes EMPTY when an adoption covered it, so nothing is parked over a build that landed.
    ///
    /// <para>Measured on the build instance's platform-4 roll pod, 2026-11-20 14:06:44.508: the
    /// watcher parked <c>Essentials/ActionLink</c> ("no prebuilt build for it landed"), and at .586
    /// the registry pass ADOPTED it. The park wrote Error; the adoption's stamp was held until
    /// readiness; readiness read the bake; the bake read the park; every pod of the roll replayed it.
    /// Waiting here makes that order impossible inside one process: the park decision is taken after
    /// the pass, against the record (and this process's adoption ledger) as the pass left them.</para>
    ///
    /// <para>"Covered" is read the way the first-build kickoff reads it
    /// (<see cref="AfterThisProcessAdoption"/>): this process's own stamp supersedes the snapshot
    /// (a provisional pod, whose shared stamp is held), or the record itself is <c>Ok</c> with a
    /// usable build (an admitted one). Both waits are bounded; a wait that times out judges as
    /// before, named in the log.</para>
    /// </summary>
    internal static IObservable<Unit> AfterInFlightAdoptions(
        IMessageHub hub,
        NodeTypeAdoptionRegistry? registry,
        string hubPath,
        IObservable<MeshNode?> ownStream,
        BuildGuards guards,
        ILogger? logger)
    {
        if (registry is null)
            return Observable.Return(Unit.Default);
        var seedingClear = registry.WhenBootSeedingClear()
            .Timeout(BootSeedingWaitBudget)
            .Catch((TimeoutException _) =>
            {
                logger?.LogWarning(
                    "Compile watcher: {HubPath} waited {Budget} min for the boot bundle seeding pass, which "
                    + "never finished — judging it at the untracked-module gate anyway (MeshWeaver#8440)",
                    hubPath, BootSeedingWaitBudget.TotalMinutes);
                return Observable.Return(Unit.Default);
            });
        var pathClear = registry.WhenClear(hubPath)
            .Timeout(NodeTypeAdoptionRegistry.ReservationWaitBudget)
            .Catch((TimeoutException _) => Observable.Return(Unit.Default));
        return seedingClear
            .SelectMany(_ => pathClear)
            .Where(_ => !hub.IsShuttingDown)
            .SelectMany(_ => ownStream.OfType<MeshNode>().Take(1))
            .Where(current =>
            {
                var definition = current.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions, logger);
                var covered = registry.StampSuperseding(hubPath, current.Version) is not null
                              // By IDENTITY too: the adoption's own write and any bookkeeping after it
                              // move the node past the version the adoption observed, and a write
                              // composed from a pre-adoption read can put the old coordinates back —
                              // none of which un-adopts the build this process installed.
                              || registry.StampNaming(hubPath, definition, FrameworkVersion) is not null
                              || (definition is { CompilationStatus: CompilationStatus.Ok }
                                  && HasUsableBuild(current, definition, guards));
                if (covered)
                    logger?.LogInformation(
                        "Compile watcher: {HubPath} was adopted from a prebuilt bundle while it waited for the "
                        + "untracked-module gate — NOT parking it: the adoption is the build (MeshWeaver#8440)",
                        hubPath);
                return !covered;
            })
            .Select(_ => Unit.Default)
            .Take(1);
    }

    /// <summary>
    /// Whether a registered <see cref="IStaticRepoSource"/> MIRRORS <paramref name="partition"/>
    /// from the running image (case-insensitive, as partitions are). Reads only each source's
    /// <see cref="IStaticRepoSource.Partition"/> and <see cref="IStaticRepoSource.SyncMode"/>; never
    /// enumerates nodes.
    ///
    /// <para>🚨 Only a <see cref="PartitionSyncMode.FullReplace"/> source counts. Its import prunes
    /// every node the image does not ship, so nothing left behind by an install survives a boot.
    /// An <see cref="PartitionSyncMode.Additive"/> source (the AI catalogs) keeps nodes it did not
    /// write, so a leftover module type in such a partition is exactly what the gate exists for, and
    /// it stays gated.</para>
    /// </summary>
    internal static bool IsMaterializedFromTheImage(IMessageHub hub, string partition) =>
        hub.ServiceProvider.GetServices<IStaticRepoSource>()
            .Any(source => source.SyncMode == PartitionSyncMode.FullReplace
                           && string.Equals(source.Partition, partition, StringComparison.OrdinalIgnoreCase));

    /// <summary>The partition that holds the install records — one <c>Package</c> node per installed
    /// package at <c>Plugins/{id}</c>, written by the platform installer after the content lands and
    /// removed by an uninstall's phase 1 (<c>PackageInstaller.InstalledPartition</c>).</summary>
    internal const string InstallRecordsPartition = "Plugins";

    /// <summary>The NodeType of an install record (<c>PackageInstaller.PackageNodeType</c>).</summary>
    internal const string InstallRecordNodeType = "Package";

    /// <summary>The children listing of the install records — the EXISTENCE half of the read
    /// (<see cref="InstalledPartitions"/>).</summary>
    internal static readonly string InstallRecordsQuery =
        $"path:{InstallRecordsPartition} scope:children nodeType:{InstallRecordNodeType}";

    /// <summary>How long each half of <see cref="InstalledPartitions"/> may take. A bound on a
    /// BROKEN read, not a slow one: hitting it yields "unknown", never a default answer.</summary>
    internal static readonly TimeSpan InstallRecordReadBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 🚨 MeshWeaver#7336 — the partitions an install record names on this mesh, or
    /// <see langword="null"/> when that could not be read. ONE emission; never faults.
    ///
    /// <para>The CQRS split for a set of records that may or may not exist: a fresh children listing
    /// of <see cref="InstallRecordsPartition"/> says WHICH records exist, and each listed record's
    /// content is then read from its own node (as System) for the partition it targets —
    /// <c>targetPartition</c> when it declares one, else its id, which is the partition by default
    /// (<c>PackageInstaller.TargetPartitionOf</c>). The content is read through JSON, in whatever
    /// shape it arrives, so the compiler layer needs no reference to the catalog's
    /// <c>PackageManifest</c>. A listed record that has gone by the time it is read is not
    /// installed; a listed record that cannot be read, or a listing that is incomplete (silent providers,
    /// <c>SnapshotIncomplete</c>), makes the whole answer unknown (null) — never a guessed target.</para>
    ///
    /// <para>The listing is a fresh query, never the shared synced cache: a replayed snapshot taken
    /// before the installer wrote its record would read "no record" for a package whose release
    /// request (issued right after the record write) is the very thing being decided.</para>
    /// </summary>
    internal static IObservable<ImmutableHashSet<string>?> InstalledPartitions(IMessageHub hub, ILogger? logger)
    {
        var mesh = hub.ServiceProvider.GetService<IMeshService>();
        if (mesh is null)
            return Observable.Return<ImmutableHashSet<string>?>(null);
        var access = hub.ServiceProvider.GetService<AccessService>();
        var options = hub.JsonSerializerOptions;
        return access
            .RunAsSystem(() => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(InstallRecordsQuery)).Take(1))
            .Timeout(InstallRecordReadBudget)
            .SelectMany(change =>
            {
                var listed = CompleteInstallRecordListing(change)
                    .Where(n => !string.IsNullOrWhiteSpace(n.Path) && !string.IsNullOrWhiteSpace(n.Id))
                    .GroupBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(g => (Path: g.Key, Id: g.First().Id))
                    .ToArray();
                if (listed.Length == 0)
                    return Observable.Return(ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase));
                return listed
                    .Select(record => access
                        .RunAsSystem(() => hub.GetMeshNodeOutcome(
                            record.Path, InstallRecordReadBudget, ReadTimeoutBehavior.EmitNull))
                        .Take(1)
                        .ToList()
                        // An empty read is no answer: unknown, never the record's id.
                        .Select(read => read.Count == 0
                            ? throw new InvalidOperationException(
                                $"the install record '{record.Path}' answered no read, so the partition it targets is unknown")
                            : InstalledTargetOf(read[0], record.Path, record.Id, options)))
                    .MergeInline()
                    .ToList()
                    .Select(targets => targets
                        .OfType<string>()
                        .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase));
            })
            .Take(1)
            .Select(set => (ImmutableHashSet<string>?)set)
            .DefaultIfEmpty(null)
            .Catch<ImmutableHashSet<string>?, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "Install records under '{Partition}' could not be read within {Budget}s — whether a "
                    + "package is installed is UNKNOWN (MeshWeaver#7336).",
                    InstallRecordsPartition, InstallRecordReadBudget.TotalSeconds);
                return Observable.Return<ImmutableHashSet<string>?>(null);
            });
    }

    /// <summary>
    /// The install-record listing's items, when the listing was read COMPLETELY. A frame naming
    /// silent providers, or marked <see cref="QueryResultChange{T}.SnapshotIncomplete"/>, is a FLOOR
    /// that may be missing a record, and read as the installed set it would park or hold an installed
    /// package during a provider failure. So it throws, which <see cref="InstalledPartitions"/> turns
    /// into "unknown" (null) — and unknown compiles. Pure.
    /// </summary>
    /// <param name="change">The listing's first frame.</param>
    /// <returns>The listed records.</returns>
    /// <exception cref="InvalidOperationException">The listing is incomplete.</exception>
    internal static IReadOnlyList<MeshNode> CompleteInstallRecordListing(QueryResultChange<MeshNode> change)
    {
        if (change.SilentProviders is { Count: > 0 } silent)
            throw new InvalidOperationException(
                $"the install-record listing under '{InstallRecordsPartition}' is INCOMPLETE: query provider(s) "
                + $"[{string.Join(", ", silent)}] did not answer, so which packages are installed is unknown");
        if (change.SnapshotIncomplete)
            throw new InvalidOperationException(
                $"the install-record listing under '{InstallRecordsPartition}' is INCOMPLETE: a provider dropped "
                + "part of its read, so which packages are installed is unknown");
        return change.Items;
    }

    /// <summary>
    /// The partition one listed install record names, from its point read: its
    /// <c>targetPartition</c>, else its id (the installer's default) — but only when the record was
    /// READ. <see langword="null"/> when the record is genuinely gone (not installed). Any other
    /// outcome — unavailable, a delete in flight, content that could not be read — is UNKNOWN and
    /// throws: substituting the id would invent a target partition (a record <c>Store</c> that
    /// targets <c>Shop</c> would then park <c>Shop</c>). Pure.
    /// </summary>
    /// <param name="outcome">The point read of the record.</param>
    /// <param name="path">The record's path, for the refusal.</param>
    /// <param name="id">The record's id — its target when its readable content declares none.</param>
    /// <param name="options">Serializer options for the content.</param>
    /// <returns>The target partition, or null when the record is absent.</returns>
    /// <exception cref="InvalidOperationException">The record's target could not be determined.</exception>
    internal static string? InstalledTargetOf(
        NodeReadOutcome outcome, string path, string id, System.Text.Json.JsonSerializerOptions options)
        => outcome.Status switch
        {
            NodeReadStatus.Absent => null,
            NodeReadStatus.Present when ReadsAsObject(outcome.Node, options) =>
                TargetPartitionOf(outcome.Node, options) ?? id,
            NodeReadStatus.Present => throw new InvalidOperationException(
                $"the install record '{path}' was read but its content could not be, so the partition it targets is unknown"),
            _ => throw new InvalidOperationException(
                $"the install record '{path}' could not be read ({outcome.Status}), so the partition it targets is unknown",
                outcome.Failure),
        };

    /// <summary>Whether a record's content reads as a JSON object — the shape a <c>targetPartition</c>
    /// member is read from. Pure.</summary>
    private static bool ReadsAsObject(MeshNode? record, System.Text.Json.JsonSerializerOptions options)
    {
        if (record?.Content is null)
            return false;
        try
        {
            var element = record.Content switch
            {
                System.Text.Json.JsonElement e => e,
                System.Text.Json.Nodes.JsonNode n => System.Text.Json.JsonSerializer.SerializeToElement(n, options),
                var o => System.Text.Json.JsonSerializer.SerializeToElement(o, o.GetType(), options),
            };
            return element.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The <c>targetPartition</c> member of an install record's content, whatever shape the
    /// content arrived in; null when it carries none. Pure.</summary>
    internal static string? TargetPartitionOf(MeshNode? record, System.Text.Json.JsonSerializerOptions options)
    {
        if (record?.Content is null)
            return null;
        try
        {
            var element = record.Content switch
            {
                System.Text.Json.JsonElement e => e,
                System.Text.Json.Nodes.JsonNode n => System.Text.Json.JsonSerializer.SerializeToElement(n, options),
                var o => System.Text.Json.JsonSerializer.SerializeToElement(o, o.GetType(), options),
            };
            if (element.ValueKind != System.Text.Json.JsonValueKind.Object)
                return null;
            foreach (var member in element.EnumerateObject())
                if (string.Equals(member.Name, "targetPartition", StringComparison.OrdinalIgnoreCase)
                    && member.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    && member.Value.GetString()?.Trim().Trim('/') is { Length: > 0 } target)
                    return target;
            return null;
        }
        catch (Exception)
        {
            // An unserialisable record keeps its id as its target — the installer's default.
            return null;
        }
    }

    /// <summary>
    /// 🚨 MeshWeaver#7336 — the module version a NodeType's partition root DECLARES, when that alone
    /// marks the type as a module's content: not already module content by
    /// <see cref="IsModuleContent"/>, and <see cref="NodeTypeDefinition.CurrentModuleVersion"/> set.
    /// Such a type compiles locally only where an install record names its partition. Pure.
    /// </summary>
    internal static string? DeclaredModuleVersionOnly(NodeTypeDefinition def, bool moduleContent) =>
        !moduleContent && def.CurrentModuleVersion is { Length: > 0 } version && !string.IsNullOrWhiteSpace(version)
            ? version
            : null;

    /// <summary>
    /// 🚨 MeshWeaver#6930 — the types among <paramref name="candidates"/> that the untracked-module
    /// gate of the compile watcher REFUSES a local compile: a module's content (<see cref="IsModuleContent"/>)
    /// in a partition that tracks no source (<see cref="PartitionTracksSources"/>). Emits ONE set and
    /// completes; never faults.
    ///
    /// <para>The boot sweep's batch compile drives Roslyn DIRECTLY — no activation, no compile watcher —
    /// so it never reached the gate in <c>DispatchOrPark</c>. One leftover type on memex.systemorph.com
    /// was therefore compiled (and failed) by the batch on every pod boot, and PARKED by the gate only
    /// on the two occasions a later Pending flip reached the watcher on the SAME pod with the SAME
    /// bundle in place: the verdict depended on which route reached the type first, never on what the
    /// type is. The batch asks this question before it compiles and hands every type it names to the
    /// watcher, so the gate is the only thing that ever answers it.</para>
    ///
    /// <para>Every witness is the watcher's own, read the watcher's way: the partition-tracking vote
    /// (one per partition, with the gate's budget, and an unreadable answer reads TRACKED — the
    /// gate's "whether the answer could be read is not a verdict: compile" rule), the record's
    /// adoption provenance, and the bundle offer from the SAME on-demand pass the watcher runs
    /// (<see cref="IPrebuiltAssemblyConsumer.SeedForTypes(IReadOnlyCollection{string}, Action{string})"/>),
    /// asked only for types in an untracked partition. A host with no tracking seam (local, CI, the
    /// bake host) names nothing, exactly as the gate never fires there.</para>
    /// </summary>
    /// <param name="hub">The mesh hub whose services hold the tracking seam and the bundle consumer.</param>
    /// <param name="candidates">The NodeType paths about to be compiled, with their definitions.</param>
    /// <param name="logger">Optional.</param>
    internal static IObservable<ImmutableHashSet<string>> RefusedByUntrackedModuleGate(
        IMessageHub hub,
        IReadOnlyDictionary<string, NodeTypeDefinition?> candidates,
        ILogger? logger)
        => RefusedByUntrackedModuleGate(hub, candidates, logger, OnDemandAdoptionBudget);

    /// <summary>
    /// <see cref="RefusedByUntrackedModuleGate(IMessageHub, IReadOnlyDictionary{string, NodeTypeDefinition}, ILogger)"/>
    /// with the offer pass's budget explicit (the test seam for an exhausted budget).
    ///
    /// <para>🚨 <b>An incomplete offer pass FAILS CLOSED</b> (#7015 review). The pass walks bundles
    /// sequentially and witnesses an offer only when it REACHES the bundle that names a type, so a
    /// pass cut short by its budget — or faulted — has not asked about the types behind the cut:
    /// "not witnessed" there means "unknown", never "authored". Then every candidate in an untracked
    /// partition goes to the compile watcher, whose own per-type pass answers the membership
    /// question before its gate decides. A candidate that is in fact authored content costs an
    /// activation instead of a batch compile; a module's content can never reach Roslyn by being
    /// late in the walk.</para>
    /// </summary>
    internal static IObservable<ImmutableHashSet<string>> RefusedByUntrackedModuleGate(
        IMessageHub hub,
        IReadOnlyDictionary<string, NodeTypeDefinition?> candidates,
        ILogger? logger,
        TimeSpan offerBudget)
    {
        var none = ImmutableHashSet<string>.Empty
            .WithComparer(StringComparer.OrdinalIgnoreCase);
        if (candidates.Count == 0
            || !hub.ServiceProvider.GetServices<IPartitionSourceTracking>().Any())
            return Observable.Return(none);

        var partitions = candidates.Keys
            .Select(PartitionOf)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var untrackedPartitions = partitions
            .Select(partition => PartitionTracksSources(hub, partition)
                .Timeout(OnDemandAdoptionBudget)
                .Catch<bool, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "Untracked-module gate: whether partition '{Partition}' tracks a source could not be "
                        + "read within {Budget}s — its types compile, as the gate itself decides on an "
                        + "unreadable answer (MeshWeaver#3583).",
                        partition, OnDemandAdoptionBudget.TotalSeconds);
                    return Observable.Return(true);
                })
                .DefaultIfEmpty(true)
                .Select(tracked => (Partition: partition, Tracked: tracked)))
            .MergeInline()
            .Where(answer => !answer.Tracked)
            .Select(answer => answer.Partition)
            .ToList()
            .Select(list => list.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase));

        return untrackedPartitions
            .SelectMany(untracked =>
            {
                var inUntracked = candidates
                    .Where(c => c.Value is not null && untracked.Contains(PartitionOf(c.Key)))
                    .ToArray();
                if (inUntracked.Length == 0)
                    return Observable.Return(none);

                // The watcher's own offer witness: written from the consumer's pool threads, so a
                // concurrent set, local to this one pass.
                var offered = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(
                    StringComparer.OrdinalIgnoreCase);
                var consumer = hub.ServiceProvider.GetService<IPrebuiltAssemblyConsumer>();
                // Emits whether the pass COMPLETED — the only condition under which "no offer
                // witnessed" may be read as "no bundle names this type". A pass that returns
                // normally can still have asked only SOME bundles: the bundle walk folds an
                // unreadable bundle or source into its tally and carries on (#7015 review), so its
                // own completeness witness decides, not the fact that it returned.
                var incomplete = 0;
                var completed = consumer is null
                    ? Observable.Return(true)
                    : consumer.SeedForTypes(
                            inUntracked.Select(c => c.Key).ToArray(),
                            path => offered.TryAdd(path, 0),
                            reason =>
                            {
                                Interlocked.Exchange(ref incomplete, 1);
                                logger?.LogWarning(
                                    "Untracked-module gate: the bundle-offer pass for {Count} type(s) in "
                                    + "untracked partitions did not ask every bundle ({Reason}) — membership "
                                    + "is UNKNOWN, so all of them go through the compile watcher (fail closed, "
                                    + "#7015).", inUntracked.Length, reason);
                            })
                        .Take(1)
                        .Select(_ => true)
                        .DefaultIfEmpty(true)
                        .Select(_ => Volatile.Read(ref incomplete) == 0)
                        .Timeout(offerBudget)
                        .Catch<bool, Exception>(ex =>
                        {
                            logger?.LogWarning(ex,
                                "Untracked-module gate: the bundle-offer pass for {Count} type(s) in untracked "
                                + "partitions did not complete — membership is UNKNOWN for every type it did not "
                                + "reach, so all of them go through the compile watcher (fail closed, #7015).",
                                inUntracked.Length);
                            return Observable.Return(false);
                        });

                // #7336 — a type that is module content by its DECLARED version alone compiles in
                // the batch only where an install record names its partition; the records are
                // read once per pass, and only when such a type is among the candidates. An
                // unreadable read (null) refuses nothing, as the watcher's gate compiles on it.
                var anyDeclaredOnly = inUntracked.Any(c => c.Value!.CurrentModuleVersion is { Length: > 0 });
                var installed = anyDeclaredOnly
                    ? InstalledPartitions(hub, logger)
                    : Observable.Return<ImmutableHashSet<string>?>(null);

                return completed.Zip(installed, (complete, records) => inUntracked
                    .Where(c =>
                    {
                        if (!complete)
                            return true;
                        var moduleContent = IsModuleContent(c.Value!, offered.ContainsKey(c.Key));
                        return moduleContent
                               || (DeclaredModuleVersionOnly(c.Value!, moduleContent) is not null
                                   && records is not null
                                   && !records.Contains(PartitionOf(c.Key)));
                    })
                    .Select(c => c.Key)
                    .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase));
            })
            .DefaultIfEmpty(none);
    }

    /// <summary>
    /// The surface-id resolver over THIS mesh's environment (process surface manifest + the
    /// mesh's installed modules) — see <c>CompiledDependencies.CreateIdResolver</c>.
    /// </summary>
    internal static Func<string, string?> DependencyIdResolverOf(IMessageHub hub)
    {
        var versions = ModuleVersionsOf(hub);
        var packageVersions = ModulePackageVersionsOf(hub);
        // 🚨 Platform entries are keyed on the COMPATIBILITY KEY (policy
        // platform-backwards-compatibility), never on per-build ref-asm hashes: a platform roll
        // within one epoch must not move a single type's record. Module entries prefer the
        // module's PACKAGE version (pkg:), the one module id that moves between module builds.
        return Compiler.CompiledDependencies.CreateCompatibilityIdResolver(
            FrameworkVersion,
            ModuleMvidsOf(hub),
            name => versions.TryGetValue(name, out var version) ? version : null,
            name => packageVersions.TryGetValue(name, out var version) ? version : null);
    }

    /// <summary>Installed module simple name → implementation MVID ("N"), the resolver's fallback
    /// module id for a module that states no version (#3934).</summary>
    internal static IReadOnlyDictionary<string, string> ModuleMvidsOf(IMessageHub hub)
    {
        var modules = hub.ServiceProvider.GetServices<InstalledModuleAssembly>();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            var name = module.Assembly.GetName().Name;
            if (!string.IsNullOrEmpty(name))
                map[name] = module.Assembly.ManifestModule.ModuleVersionId.ToString("N");
        }
        return map;
    }

    /// <summary>
    /// Installed module simple name → its ORDERED build version (#3934), for the resolver's
    /// <c>min:</c> floor ids. Modules carrying no version stamp are simply absent from the map and
    /// resolve their MVID instead — an environment that cannot state a version has no floor to
    /// offer, and inconclusive stays on the rebuild side.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ModuleVersionsOf(IMessageHub hub)
    {
        var modules = hub.ServiceProvider.GetServices<InstalledModuleAssembly>();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        // Held per assembly by the mesh's registry: a direct module.Version read opens the file
        // every time, and this runs per activation and per content write (MeshWeaver#5799).
        // Resolved only once there IS a module to stamp: a hub built without a mesh (MeshBuilder
        // registers the registry) carries no installed module, so it has nothing to read either.
        InstalledModules? stamps = null;
        foreach (var module in modules)
        {
            var name = module.Assembly.GetName().Name;
            if (string.IsNullOrEmpty(name))
                continue;
            stamps ??= hub.ServiceProvider.GetRequiredService<InstalledModules>();
            if (stamps.StampsOf(module.Assembly).Version is { Length: > 0 } version)
                map[name] = version;
        }
        return map;
    }

    /// <summary>
    /// Installed module simple name → the PACKAGE version stamped into it
    /// (<see cref="InstalledModuleAssembly.PackageVersion"/>), for the resolver's <c>pkg:</c>
    /// floor ids. A module carrying no stamp is absent and resolves as before.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ModulePackageVersionsOf(IMessageHub hub)
    {
        var modules = hub.ServiceProvider.GetServices<InstalledModuleAssembly>();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        // Resolved only once there is a module to stamp — see ModuleVersionsOf.
        InstalledModules? stamps = null;
        foreach (var module in modules)
        {
            var name = module.Assembly.GetName().Name;
            if (string.IsNullOrEmpty(name))
                continue;
            stamps ??= hub.ServiceProvider.GetRequiredService<InstalledModules>();
            if (stamps.StampsOf(module.Assembly).PackageVersion is { Length: > 0 } version)
                map[name] = version;
        }
        return map;
    }

    /// <summary>The process's toolchain id for the record's reserved entry — constant per
    /// process (a Lazy of an immutable string, not runtime-mutable state).</summary>
    internal static string ProcessToolchainId => _toolchainId.Value;

    private static readonly Lazy<string> _toolchainId = new(() =>
        Compiler.CompiledDependencies.ToolchainIdOf(FrameworkVersion));

    /// <summary>
    /// True when this NodeType has a cached compiled assembly (the durable
    /// <see cref="NodeTypeDefinition.LatestAssemblyCollection"/> /
    /// <see cref="NodeTypeDefinition.LatestAssemblyPath"/> pair is populated) that was built
    /// against a DIFFERENT MeshWeaver framework than the live one — i.e. the ONLY reason
    /// <see cref="HasUsableBuild(MeshNode, NodeTypeDefinition, BuildGuards?)"/> is false is the framework-version mismatch, not a missing
    /// assembly. This is the "platform self-update left a stale assembly behind" shape
    /// (issue #464, Defect 1): the bytes exist but are ABI-incompatible with the current
    /// process, so they must be rebuilt — a source-clean, never-touched NodeType included.
    ///
    /// <para>Distinct from <see cref="HasUsableBuild(MeshNode, NodeTypeDefinition, BuildGuards?)"/>: a NodeType that was never compiled
    /// (no assembly fields) is NOT "stale" — it is handled by the first-build kickoff.</para>
    /// </summary>
    /// <summary>
    /// The shared assembly store, or <see cref="NullAssemblyStore"/> when the host registered none.
    /// A null store reports every lookup as a miss, so callers fall back to their pre-store behaviour
    /// (rebuild) rather than wrongly concluding a build exists.
    /// </summary>
    private static IAssemblyStore ResolveAssemblyStore(IMessageHub hub) =>
        hub.ServiceProvider.GetService<IAssemblyStore>() ?? NullAssemblyStore.Instance;

    /// <summary>The node's content as a <see cref="NodeTypeDefinition"/>, or null.</summary>
    private static NodeTypeDefinition? DefinitionOf(IMessageHub hub, MeshNode? node) =>
        node?.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);

    /// <summary>
    /// 🚨 <b>THIS PROCESS'S OWN ADOPTION WINS OVER EVERY AUTOMATIC KICKOFF</b> — the interlock that
    /// #1763 gave the first-build kickoff alone, for every kickoff that flips a type to
    /// <see cref="CompilationStatus.Pending"/> without a person asking (first-build, recovery,
    /// framework-stale, failed-verdict re-drive).
    ///
    /// <para><b>The deadlock it ends</b> (the dev instance's platform-4 pod, 2026-11-20). A boot
    /// bundle source adopts a package's prebuilt NodeTypes BEFORE the sweep judges them, and the
    /// seeder ACTIVATES each type's hub to stamp it. On a platform roll every record names the
    /// previous framework, so the activation armed the FRAMEWORK-STALE kickoff, which — unlike the
    /// first-build one — never looked at the reservation: it probed the store before the seeder had
    /// uploaded, flipped Pending, and the compile watcher's untracked-module gate (#3583) parked the
    /// type "no prebuilt build for it landed" 78 ms before the adoption it was racing logged
    /// ADOPTED. The park's write moved the record past the version the adoption had read, so the
    /// sweep's overlay (<see cref="NodeTypeAdoptionRegistry.StampSuperseding"/>) rightly preferred
    /// the newer record — the park — and judged the type a CompileError; a type sharing its sources
    /// that had a working build on the previous image read as a REGRESSION, readiness was refused,
    /// and the publication gate then discarded the very adoption stamps that would have healed it.
    /// The pod could never become Ready.</para>
    ///
    /// <para><b>Two facts, both this process's own, both already recorded.</b> (1) An adoption IN
    /// FLIGHT (<see cref="NodeTypeAdoptionRegistry.IsReserved"/>): the kickoff waits for it to clear,
    /// bounded by <see cref="NodeTypeAdoptionRegistry.ReservationWaitBudget"/> — it DELAYS, it never
    /// cancels, so a declined adoption still builds. (2) An adoption RECORDED over the record as it
    /// stands now (<see cref="NodeTypeAdoptionRegistry.StampSuperseding"/> on the CURRENT version):
    /// on a provisional process the stamp is HELD by the publication gate, so the shared record still
    /// names the old build, and a kickoff reading it would rebuild — or, in an untracked partition,
    /// park — a type this process has already adopted. That kickoff is skipped; the sweep counts the
    /// adoption from the same ledger, and admission releases the stamp. The ordering rule is the
    /// ledger's, unchanged: a record that moved PAST the adoption (an owner refusal, a source change)
    /// is newer evidence and the kickoff runs on it.</para>
    ///
    /// <para>Emits the CURRENT node once the type is free to be kicked, or completes empty when this
    /// process's adoption covers it or the hub is going away. A covered skip consumes nothing: a
    /// one-shot kickoff stays armed for the record's next change, so a record that later moves past
    /// the adoption (an owner refusal) is still kicked.
    /// With no registry (a host that never composed <c>AddGraph</c>) it emits the current node at
    /// once — the behaviour before the interlock existed.</para>
    /// </summary>
    /// <param name="hub">The NodeType's own hub.</param>
    /// <param name="registry">The process's adoption registry, or null.</param>
    /// <param name="hubPath">The NodeType's path.</param>
    /// <param name="ownStream">The hub's own node stream.</param>
    /// <param name="kickoff">What the log line calls the kickoff.</param>
    /// <param name="logger">Diagnostics.</param>
    internal static IObservable<MeshNode> AfterThisProcessAdoption(
        IMessageHub hub,
        NodeTypeAdoptionRegistry? registry,
        string hubPath,
        IObservable<MeshNode?> ownStream,
        string kickoff,
        ILogger? logger)
    {
        var cleared = registry is null
            ? Observable.Return(Unit.Default)
            : registry.WhenClear(hubPath)
                .Timeout(NodeTypeAdoptionRegistry.ReservationWaitBudget)
                .Catch((TimeoutException _) =>
                {
                    logger?.LogWarning(
                        "{Kickoff}: {HubPath} waited {Budget}s for an in-flight prebuilt adoption that "
                        + "never released its reservation — proceeding anyway (a stranded type is worse "
                        + "than a redundant compile)",
                        kickoff, hubPath, NodeTypeAdoptionRegistry.ReservationWaitBudget.TotalSeconds);
                    return Observable.Return(Unit.Default);
                });
        return cleared
            // 🚨 Gated on teardown, as the first-build kickoff's body is: the wait above can deliver
            // on a timer thread seconds later, and every kickoff body resolves from the hub's
            // services inside a single-argument Subscribe.
            .Where(_ => !hub.IsShuttingDown)
            // The CURRENT record, not the emission that armed the kickoff: the adoption may have
            // landed (admitted) or been recorded (provisional) while the kickoff waited.
            .SelectMany(_ => ownStream.OfType<MeshNode>().Take(1))
            .Where(current =>
            {
                if (registry?.StampSuperseding(hubPath, current.Version) is not { } stamp)
                    return true;
                logger?.LogInformation(
                    "{Kickoff}: {HubPath} is covered by this process's own prebuilt adoption (stamped over "
                    + "version {Observed}, the record is at {Version}) — NOT flipping it to Pending: the "
                    + "shared stamp is held until this process passes its readiness validation, and the "
                    + "sweep counts the adoption from the same ledger",
                    kickoff, hubPath, stamp.ObservedVersion, current.Version);
                return false;
            });
    }

    /// <summary>
    /// 🚨 The framework-stale kickoff's state predicate: a SETTLED record whose recorded build is
    /// stale here (<see cref="HasStaleFrameworkBuild(NodeTypeDefinition, BuildGuards?)"/>).
    ///
    /// <para><see cref="CompilationStatus.Unavailable"/> counts as settled (#6195). A replica below
    /// its package's dependency floor stamps it over a type's last good build and keeps that
    /// build's coordinates — and with those coordinates present, the failed-verdict re-drive
    /// (<see cref="HasStaleFailureVerdict"/>, which owns only the no-build case) and the
    /// older-platform trigger (<see cref="HasFailureFromOlderPlatform"/>, <c>Error</c> only) both
    /// decline it. Accepting only <c>Ok</c>/<c>Error</c> here left such a type on the Unavailable
    /// overlay on every replica whose live build differs from the retained one, until a batch bake
    /// or a person intervened. The same reasoning that admits <c>Error</c> admits it: the assembly
    /// coordinates are written only by a SUCCESSFUL compile, so a failure carrying them is layered
    /// on a good build.</para>
    /// </summary>
    /// <param name="def">The definition to judge.</param>
    /// <param name="guards">The live build guards.</param>
    internal static bool IsSettledOnAStaleBuild(NodeTypeDefinition def, BuildGuards? guards) =>
        def.CompilationStatus is CompilationStatus.Ok or CompilationStatus.Error or CompilationStatus.Unavailable
        && HasStaleFrameworkBuild(def, guards);

    /// <summary>
    /// Whether THIS process meets the declared dependency floor of the package that owns
    /// <paramref name="nodeTypePath"/> (<see cref="INodeTypeDependencyFloor"/>, #6195) — true when
    /// no floor is registered or nothing could be judged. Cold; emits exactly once. A false answer
    /// is logged once, naming <paramref name="what"/> was skipped.
    /// </summary>
    /// <param name="hub">The hub whose services carry the floor.</param>
    /// <param name="nodeTypePath">The NodeType's path.</param>
    /// <param name="what">What is skipped on an unmet floor, for the log line.</param>
    /// <param name="logger">Diagnostics.</param>
    internal static IObservable<bool> MeetsDependencyFloorHere(
        IMessageHub hub, string nodeTypePath, string what, ILogger? logger)
    {
        if (hub.ServiceProvider.GetService<INodeTypeDependencyFloor>() is not { } floor)
            return Observable.Return(true);
        return floor.Unmet(nodeTypePath)
            .Take(1)
            .DefaultIfEmpty(null)
            .Select(unmet =>
            {
                if (unmet is null)
                    return true;
                logger?.LogInformation(
                    "{What} of {NodeTypePath} SKIPPED on this replica — {Unmet}. A replica that meets the "
                    + "floor rebuilds it (#6195).",
                    what, nodeTypePath, unmet);
                return false;
            });
    }

    // The twin of HasUsableBuild's modules-hash join (#1664 step 11): a build whose stamped
    // CompiledModulesHash differs from the live set is STALE the same way a framework mismatch
    // is — the bytes exist but may bind a replaced module's old ABI. Without this twin the flip
    // in HasUsableBuild would WEDGE every such type after a module-only update: HasUsableBuild
    // says "not usable" so instances fall back to the default config, but nothing would re-drive
    // the compile (first-build kickoff needs Status=null, recovery needs Compiling). Null stamp /
    // null caller keep legacy behavior, exactly as in HasUsableBuild.
    internal static bool HasStaleFrameworkBuild(NodeTypeDefinition def, string? modulesHash = null) =>
        HasStaleFrameworkBuild(def, modulesHash is null ? null : new BuildGuards(modulesHash, null, ""));

    /// <summary>The twin with full build guards — see
    /// <see cref="HasUsableBuild(MeshNode, NodeTypeDefinition, BuildGuards?)"/>: a build whose
    /// stamped dependency record no longer validates is STALE the same way a framework mismatch
    /// is, and this twin is what re-drives the compile for it.</summary>
    internal static bool HasStaleFrameworkBuild(NodeTypeDefinition def, BuildGuards? guards) =>
        !string.IsNullOrEmpty(def.LatestAssemblyCollection)
        && !string.IsNullOrEmpty(def.LatestAssemblyPath)
        && !string.IsNullOrEmpty(def.CompiledFrameworkVersion)
        && (!string.Equals(def.CompiledFrameworkVersion, FrameworkVersion, StringComparison.Ordinal)
            || (guards is not null && !DependenciesValid(def, guards)));

    /// <summary>
    /// The COMPILE INPUTS a verdict is formed from, as one comparable token — the framework
    /// identity, the installed-module fingerprint, and the source snapshot
    /// (see <see cref="NodeTypeDefinition.FailedBuildInputs"/>).
    ///
    /// <para>Pure and hub-free so the failure stamp
    /// (<see cref="ApplyCompileFailure"/>) and the re-drive kickoff compute it the SAME way —
    /// a token that two call sites derived differently would either never converge (a permanent
    /// re-drive) or never fire (the hole this closes), and both failures are silent.</para>
    ///
    /// <para>Readable rather than a bare hash: an operator reading a stuck node's record can see
    /// WHICH input the standing verdict was formed under. The source set is folded to
    /// <c>count:sha256[0..16]</c> so the token stays a line rather than a kilobyte of paths.</para>
    /// </summary>
    /// <summary>
    /// Whether a release request is already satisfied by the compile currently in flight (#2544).
    ///
    /// <para>Three ways this is deliberately FALSE, each for its own reason:</para>
    /// <list type="bullet">
    ///   <item><c>RequestedReleaseForce</c> — the user's explicit escape hatch always compiles.</item>
    ///   <item>A DIFFERENT token — the sources, framework or modules moved after the in-flight
    ///   compile was dispatched, so it will NOT produce what this request asks for. Absorbing here
    ///   would silently drop the user's latest edits.</item>
    ///   <item>An UNSTAMPED in-flight compile (<c>DispatchedBuildInputs is null</c>) — several
    ///   kickoff paths flip straight to Pending without going through the release watcher, so
    ///   nothing recorded what they were built for. Absorbing against an unknown input set is a
    ///   guess; park instead, exactly as before.</item>
    /// </list>
    /// </summary>
    /// <summary>How long a type may sit at <c>Pending</c>/<c>Compiling</c> before a newer release
    /// request treats it as wedged. A Roslyn pass of a large tree is minutes at the outside.</summary>
    internal static readonly TimeSpan InFlightStaleAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// When the in-flight status (<c>Pending</c>/<c>Compiling</c>) of <paramref name="def"/> began, if
    /// it is older than <see cref="InFlightStaleAfter"/> at the time of the request
    /// <paramref name="requestAt"/>; otherwise <c>null</c> (not stale, or no start can be known).
    /// Compiling began at <c>LastCompileStartedAt</c>; a Pending began at
    /// <c>LastCompileDispatchedAt</c>, which the one Pending door stamps with the flip.
    ///
    /// <para>🚨 Never at the last handled request (MeshWeaver#9425): only the release watcher moves that
    /// mark when it dispatches. The adoption stamp, the sources watcher and the kickoffs do not, so a
    /// Pending they dispatched seconds ago read as old as the type's previous release, and the next
    /// request settled a live dispatch as abandoned "since" weeks ago. The older marks are read only for
    /// a Pending written before the dispatch time was recorded.</para>
    /// </summary>
    internal static DateTimeOffset? InFlightCompileIsStale(NodeTypeDefinition def, DateTimeOffset requestAt)
    {
        DateTimeOffset? since = def.CompilationStatus switch
        {
            CompilationStatus.Compiling => def.LastCompileStartedAt,
            CompilationStatus.Pending when def.LastCompileDispatchedAt is { } dispatchedAt => dispatchedAt,
            CompilationStatus.Pending => def.LastCompileStartedAt is { } c
                ? (def.LastReleaseRequestHandledAt is { } h && h > c ? h : c)
                : def.LastReleaseRequestHandledAt,
            _ => null,
        };
        return since is { } s && requestAt - s >= InFlightStaleAfter ? s : null;
    }

    /// <summary>
    /// A request found the type in flight past <see cref="InFlightStaleAfter"/>. Age is only the floor:
    /// the status is settled <c>Unavailable</c> (with its reason, and a Warning) ONLY when no live compile
    /// owns it — see <see cref="CompileOwnerIsLive"/>. A live owner is left alone, with a Warning that
    /// says the request is waiting for it. The settle re-emits the own node at a settled status, so the
    /// release watcher then dispatches the request through its normal path.
    /// </summary>
    private static void SettleAbandonedInFlight(
        IMessageHub hub, IWorkspace workspace, NodeTypeDefinition observed, DateTimeOffset triggerAt,
        string hubPath, ILogger? logger)
        // Deferred, so a throw while composing the liveness read (a missing AccessService, a faulted
        // hub) reaches the OnError below instead of escaping into the watcher's emission callback.
        => Observable.Defer(() => CompileOwnerIsLive(hub, observed, triggerAt))
            .SelectMany(live =>
            {
                if (live)
                {
                    logger?.LogWarning(
                        "[ReleaseRequestWatcher] {HubPath}: release request {Req} is waiting for a compile "
                        + "that has been {Status} for over {Floor} but is still alive (activity {Activity}) "
                        + "— not interfering", hubPath, triggerAt, observed.CompilationStatus,
                        InFlightStaleAfter, observed.LastCompilationActivityPath);
                    return Observable.Empty<MeshNode>();
                }
                // The lambda may be re-run by the write path (#9725), so it only records what its LAST run
                // did; the Warning is written once, for the write that landed.
                string? settledBecause = null;
                return workspace.GetMeshNodeStream().Update(curr =>
                {
                    Volatile.Write(ref settledBecause, null);
                    // Re-verify inside the owner's write: only the very status observed, still in flight.
                    if (curr.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions) is not { } def
                        || def.CompilationStatus != observed.CompilationStatus
                        || InFlightCompileIsStale(def, triggerAt) is not { } since)
                        return curr;
                    var reason = $"A compile left this type {def.CompilationStatus} since {since:u} and no "
                        + $"live compile owns it (activity {def.LastCompilationActivityPath ?? "none"}); the "
                        + $"release request of {triggerAt:u} cleared that abandoned state and re-dispatches.";
                    Volatile.Write(ref settledBecause, reason);
                    return curr with
                    {
                        Content = def with
                        {
                            CompilationStatus = CompilationStatus.Unavailable,
                            CompilationError = reason,
                            CompilationErrorText = null,
                            // A terminal status leaves nothing in flight (#3390).
                            DispatchedBuildInputs = null,
                        }
                    };
                })
                .Take(1)
                .Do(_ =>
                {
                    if (Volatile.Read(ref settledBecause) is { } reason)
                        logger?.LogWarning("[ReleaseRequestWatcher] {HubPath}: {Reason}", hubPath, reason);
                });
            })
            .Subscribe(
                _ => { },
                ex => logger?.LogWarning(ex,
                    "[ReleaseRequestWatcher] {HubPath}: could not settle an abandoned in-flight status", hubPath));

    /// <summary>
    /// Whether a live compile owns the in-flight status: its compile activity exists, is still
    /// <c>Running</c>, and was written to within <see cref="InFlightStaleAfter"/> of the request (a running
    /// compile logs its phases, so its node moves). An absent / finished / faulted / silent activity — or
    /// none recorded, as for a Pending nobody dispatched — means nobody owns it. An activity that cannot
    /// be READ is unknown and reads as live: never clobber on a guess.
    /// </summary>
    internal static IObservable<bool> CompileOwnerIsLive(
        IMessageHub hub, NodeTypeDefinition observed, DateTimeOffset requestAt)
    {
        if (string.IsNullOrEmpty(observed.LastCompilationActivityPath)
            || observed.CompilationStatus != CompilationStatus.Compiling)
            return Observable.Return(false);
        var access = hub.ServiceProvider.GetService<AccessService>();
        return access.RunAsSystem(() => hub
                .GetMeshNodeOutcome(observed.LastCompilationActivityPath, onTimeout: ReadTimeoutBehavior.EmitNull)
                .Take(1))
            .Select(outcome => outcome.Status switch
            {
                NodeReadStatus.Unavailable => true,
                NodeReadStatus.Present when outcome.Node is { } n =>
                    n.ContentAs<MeshWeaver.Data.ActivityLog>(hub.JsonSerializerOptions)
                        is { Status: MeshWeaver.Data.ActivityStatus.Running }
                    && requestAt - n.LastModified < InFlightStaleAfter,
                _ => false,
            });
    }

    /// <summary>What happens to a Pending after the adoption gate completed with no answer and the
    /// covered settle asked the registry again (MeshWeaver#9425, #9793).</summary>
    internal enum CoveredSettleStep
    {
        /// <summary>Covered and settled Ok as the adopted build.</summary>
        Settled,
        /// <summary>Not covered, or unreadable, on a live hub: the gate judges the type again.</summary>
        Rejudge,
        /// <summary>Left Pending for the abandoned-in-flight watchdog: a hub going down, a covered record
        /// that names no usable build, or a second not-covered answer for the same Pending.</summary>
        Stand,
    }

    /// <summary>
    /// The decision after a covered settle (MeshWeaver#9793). A not-covered or unreadable answer on a live
    /// hub never leaves the Pending standing on its first occurrence: the gate is taken again, which ends
    /// in a compile, a hold or a park. Taken again at most once per Pending, so two contradicting reads
    /// cannot loop. Pure.
    /// </summary>
    /// <param name="covered">The registry's verdict on the current record; <c>null</c> when no record was read.</param>
    /// <param name="settled">Whether the covered settle wrote Ok.</param>
    /// <param name="shuttingDown">Whether the hub is going down.</param>
    /// <param name="alreadyRejudged">Whether this Pending already went back through the gate once.</param>
    internal static CoveredSettleStep NextStepAfterCoveredSettle(
        bool? covered, bool settled, bool shuttingDown, bool alreadyRejudged)
        => shuttingDown ? CoveredSettleStep.Stand
            : covered == true ? (settled ? CoveredSettleStep.Settled : CoveredSettleStep.Stand)
            : alreadyRejudged ? CoveredSettleStep.Stand
            : CoveredSettleStep.Rejudge;

    internal static bool IsSatisfiedByInFlightCompile(NodeTypeDefinition def, string requestedToken)
        => !def.RequestedReleaseForce
           && def.DispatchedBuildInputs is { } dispatched
           && string.Equals(dispatched, requestedToken, StringComparison.Ordinal);

    internal static string BuildInputsToken(
        string? modulesHash, IReadOnlyDictionary<string, long>? sources) =>
        $"fw={FrameworkVersion};mod={modulesHash ?? "(none)"}{SourceTokenPart}{SourceToken(sources)}";

    // The source half of the token is its last part; SourcesMovedPastFailure compares only that.
    private const string SourceTokenPart = ";src=";

    /// <summary>
    /// 🚨 <b>THE Pending door (#3390)</b> — the ONE place a <see cref="NodeTypeDefinition"/> may be
    /// flipped to <see cref="CompilationStatus.Pending"/>, so a dispatch can never happen without
    /// recording WHAT it dispatched for.
    ///
    /// <para><b>Why one door and not a rule to remember.</b> Twelve production sites flip to
    /// Pending; before this, exactly ONE stamped
    /// <see cref="NodeTypeDefinition.DispatchedBuildInputs"/>. The other eleven either wrote an
    /// explicit <c>null</c> (four) or did not mention the field at all (seven) — and a write site
    /// that simply does not mention a field is invisible on review, which is how the hole got
    /// there. A stamp added at eleven call sites is a rule the twelfth must remember; routing
    /// every flip through this function makes forgetting a compile error's worth of visible
    /// instead: <c>DispatchedBuildInputsInvariantGuard</c> asserts that the initializer below is
    /// the only <c>CompilationStatus = …Pending</c> write in <c>src/</c>.</para>
    ///
    /// <para><b>Why stamping is safe where absorbing eagerly would not be.</b> The token is a
    /// statement about the INPUTS THIS DISPATCH WAS MADE AGAINST, computed from the very
    /// definition being committed — the identical derivation the release watcher has used since
    /// #2544. It is not a promise about the future: if the sources, framework or module set move
    /// after the dispatch, a later request's token differs and
    /// <see cref="IsSatisfiedByInFlightCompile"/> PARKS it, which is the safe failure and stays
    /// the behaviour. That is also the answer to a module set that can legitimately differ between
    /// two compiles seconds apart (#3395): an accurate <c>mod=</c> at dispatch makes the mismatch
    /// visible to the absorb read, where an absent stamp merely hides it behind a park.</para>
    ///
    /// <para>Every terminal write clears the stamp again, so non-null means <i>in flight</i> and
    /// nothing else — see <see cref="ApplyCompileSuccess"/>, <see cref="ApplyCompileFailure"/> and
    /// <see cref="ApplyGateSettle"/>.</para>
    /// </summary>
    /// <param name="def">The definition being committed — its
    /// <see cref="NodeTypeDefinition.CurrentSourceVersions"/> is the source half of the token, so a
    /// caller that also refreshes the snapshot must apply that FIRST (or use the overload that
    /// takes the snapshot explicitly).</param>
    /// <param name="modulesHash">The installed-module fingerprint half of the compile inputs
    /// (<see cref="ModulesHashOf"/> / <see cref="BuildGuards.ModulesHash"/>).</param>
    internal static NodeTypeDefinition DispatchPending(
        NodeTypeDefinition def, string? modulesHash)
        => DispatchPending(def, modulesHash, def.CurrentSourceVersions);

    /// <summary>The Pending door for a caller that publishes a NEWER source snapshot in the SAME
    /// write — the sources watcher's parked auto-retry does exactly that. Stamping
    /// <c>def.CurrentSourceVersions</c> there would record the set the dispatch is REPLACING.</summary>
    internal static NodeTypeDefinition DispatchPending(
        NodeTypeDefinition def, string? modulesHash,
        IReadOnlyDictionary<string, long>? sources)
        => def with
        {
            CompilationStatus = CompilationStatus.Pending,
            DispatchedBuildInputs = BuildInputsToken(modulesHash, sources),
            // #9425 — the age of THIS Pending. One that already stands keeps its own (absent on a record
            // older than the member): asking again takes up nothing, so it must not look younger.
            LastCompileDispatchedAt = def.CompilationStatus is CompilationStatus.Pending
                ? def.LastCompileDispatchedAt
                : DateTimeOffset.UtcNow,
        };

    /// <summary>The Pending door for a caller that holds a hub rather than a resolved
    /// <see cref="BuildGuards"/> — the module fingerprint is a mesh-scoped singleton, so the
    /// per-NodeType hub and the mesh hub answer the same value.</summary>
    internal static NodeTypeDefinition DispatchPending(
        NodeTypeDefinition def, IMessageHub hub)
        => DispatchPending(def, ModulesHashOf(hub));

    /// <summary>The source snapshot folded to a short, order-insensitive token. A <c>null</c>
    /// snapshot (the sources watcher has not seeded yet) is deliberately DISTINCT from an empty
    /// one (the mesh answered "this type has no sources"): those are different facts, and
    /// collapsing them would let an unseeded node read as a source-less one.</summary>
    private static string SourceToken(IReadOnlyDictionary<string, long>? sources)
    {
        if (sources is null)
            return "(unseeded)";
        if (sources.Count == 0)
            return "0";
        var joined = string.Join(
            "\n",
            sources.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}@{kv.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
        var digest = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(joined));
        return $"{sources.Count}:{Convert.ToHexString(digest)[..16].ToLowerInvariant()}";
    }

    /// <summary>
    /// 🚨 True when a NodeType is sitting on a FAILURE VERDICT that the LIVE compile inputs have
    /// moved past — the predicate the failed-verdict re-drive kickoff fires on (issue #1793).
    ///
    /// <para><b>Why it cannot be <see cref="HasStaleFrameworkBuild(NodeTypeDefinition, BuildGuards?)"/>.</b>
    /// That twin needs <see cref="NodeTypeDefinition.LatestAssemblyCollection"/>,
    /// <see cref="NodeTypeDefinition.LatestAssemblyPath"/> and
    /// <see cref="NodeTypeDefinition.CompiledFrameworkVersion"/> — all three written ONLY by a
    /// successful compile. Its own filter already reads
    /// <c>CompilationStatus is Ok or Error</c>, so it INTENDS to cover a failed type; it cannot,
    /// because a type that never compiled successfully here has none of the coordinates it
    /// delegates to. The harder case got the weaker treatment: a type that succeeded once and went
    /// stale rebuilds automatically, a type that failed the first time never did.</para>
    ///
    /// <para>So this predicate is deliberately the COMPLEMENT: it applies exactly where the
    /// framework-stale twin cannot — a settled failure with NO recorded assembly, or one over a build that
    /// is not stale and whose verdict no longer covers the live sources (#9126) — and compares the
    /// stamped verdict inputs against the live ones instead of comparing assembly coordinates.</para>
    ///
    /// <para><b>Bounded by construction.</b> The kickoff writes the live token into
    /// <see cref="NodeTypeDefinition.FailedBuildInputs"/> in the same update that flips to
    /// <see cref="CompilationStatus.Pending"/>, so this returns false immediately afterwards:
    /// exactly one automatic attempt per distinct (framework, modules, sources) triple. A
    /// <c>null</c> stamp — every node that failed before this field existed, and every node whose
    /// Error was baked into a committed file — differs from any live token, which is precisely the
    /// one-off recovery those nodes need.</para>
    ///
    /// <para><see cref="CompilationStatus.Unavailable"/> is included, and — unlike an Error — it
    /// does NOT have to wait for the compile inputs to change. It records that a compile never
    /// reached a verdict at all, so it is even less of a reason to stop trying than an Error, and
    /// the input token cannot express the thing that actually changed (a recycling address came
    /// back). Requiring a token change made this branch unreachable for the #1701 shape: a
    /// package-root recycle moves no framework, no module and no source.
    /// (<c>NodeTypeContractHandler.EnsureCompileDispatched</c> already re-drives it on the next
    /// REQUEST; this adds the activation-time path, under the same <b>count</b> bound.)</para>
    ///
    /// <para>🚨 <b>Never re-drive from an UNESTABLISHED source set.</b> On a cold activation the
    /// sources watcher has not written <see cref="NodeTypeDefinition.CurrentSourceVersions"/> yet,
    /// so the source half of the live token is not "no sources" — it is "not known yet". Firing
    /// there would (a) drive a compile from a set nobody established, which is the #1216 lesson
    /// ("a compile driven from a set you did not establish produces verdicts about code from
    /// evidence you do not have"), and (b) burn a second attempt for free, because the watcher's
    /// first write changes the token and the type would be re-driven AGAIN one emission later. The
    /// sources watcher always writes a snapshot for every type this predicate applies to — the
    /// empty map when the queries match nothing — so this ORDERS the mechanism rather than
    /// disabling it, and a mesh that cannot answer the source query degrades to no re-drive rather
    /// than to a wrong verdict.</para>
    /// </summary>
    /// <param name="def">The definition to judge.</param>
    /// <param name="modulesHash">The installed-module fingerprint half of the live compile inputs.</param>
    /// <param name="nodeTypePath">
    /// 🚨 The NodeType's own path, so <see cref="IsUnconvergableSourceFailure"/> can be asked
    /// (#3903). Passing <c>null</c> makes that question unanswerable, and an unanswerable question
    /// is answered NO — the re-drive then behaves exactly as it did before, which is the safe
    /// direction: an extra attempt costs one compile, a wrongly-declined one strands a type.
    /// </param>
    /// <param name="guards">
    /// The FULL build guards the framework-stale kickoff judges with (modules hash, dependency ids,
    /// toolchain), so the two kickoffs decide ownership of one state with the same question (#6195
    /// review). <c>null</c> falls back to the modules hash alone — a caller with no guards.
    /// </param>
    /// <param name="staleBuildKickoffSpent">
    /// Whether this hub's one-shot framework-stale kickoff has already ACTED. Until it has, an
    /// <c>Unavailable</c> settle on a stale build is that kickoff's to rebuild (it runs the
    /// dependency-floor and content-key checks first); once it has, nothing else would ever retry it,
    /// so this re-drive takes it over (#6195 review).
    /// </param>
    internal static bool HasStaleFailureVerdict(
        NodeTypeDefinition def, string? modulesHash, string? nodeTypePath = null,
        BuildGuards? guards = null, bool staleBuildKickoffSpent = false) =>
        def.CompilationStatus is CompilationStatus.Error or CompilationStatus.Unavailable
        // NO usable build was ever recorded — the complement of HasStaleFrameworkBuild, which
        // owns every case where coordinates DO exist and the build is stale. 🚨 #6195: an
        // UNAVAILABLE settle on a type that HAS a build is nobody else's case when the build is not
        // stale — so before this it was retried by nothing: three Hosting types whose compile ran
        // out of its CPU-lane bound kept their last good build and sat red for about 7 h. A STALE
        // build stays the twin's until its one-shot kickoff has acted (it consumed its Take(1));
        // after that this re-drive is the only thing left that can retry it.
        //
        // 🚨 #9126: the same holds for an ERROR on a type that HAS a build once its SOURCES moved past
        // the failure. The park that retries it on a source change is in memory, so after a restart or
        // on another replica nothing retried a type whose missing shared source arrived later. Only
        // the source half counts: a framework or module move over a recorded build is the stale
        // kickoff's question, and one attempt per source set follows from the stamp in the flip.
        && (NoRecordedBuild(def)
            || ((def.CompilationStatus is CompilationStatus.Unavailable || SourcesMovedPastFailure(def))
                && (staleBuildKickoffSpent || !HasStaleFrameworkBuild(def, GuardsOrHash(guards, modulesHash)))))
        // The source set must be ESTABLISHED before it can be compared — see above.
        && def.CurrentSourceVersions is not null
        // 🚨 …and the failure must be one a fresh attempt could possibly answer differently
        // (#3903). See IsUnconvergableSourceFailure: a compile whose missing symbols live in
        // source nodes that are not on this mesh fails identically on every framework and every
        // module set, so re-driving it on one of those is not a retry, it is a repetition.
        && !IsUnconvergableSourceFailure(def, nodeTypePath)
        && (
            // 🚨 An UNAVAILABLE verdict is stale ON ITS OWN — the inputs are irrelevant, because the
            // inputs were never the reason (#1701). Unavailable records "we never found out": the
            // compile did not run, or it read an address that was recycling. Re-asking is the ONLY
            // way to find out, and the input token cannot express "the mesh has settled down" — a
            // package-root recycle changes no framework, no module and no source, so gating the
            // re-drive on the token made "Retry the read" advice that nothing could follow, exactly
            // as #1701 reports. The three existing bounds still apply and are what keeps this from
            // becoming a poll: the flip to Pending stamps the live token in the same write, the
            // DistinctUntilChanged upstream collapses repeats, and MaxAutomaticFailureRedrives caps
            // the process at five attempts before giving up LOUDLY. An address that never comes back
            // therefore costs five compiles and one error line, not a loop.
            def.CompilationStatus is CompilationStatus.Unavailable
            || !string.Equals(
                def.FailedBuildInputs,
                BuildInputsToken(modulesHash, def.CurrentSourceVersions),
                StringComparison.Ordinal));

    /// <summary>
    /// The failed-verdict re-drive's de-duplication key: the settled STATE plus the ATTEMPT that
    /// produced it (#6195 review). The re-drive's filter drops the Pending/Compiling emissions between
    /// two settles, so a retry that settles <c>Unavailable</c> again under unchanged inputs arrives
    /// with the same (status, inputs, platform) — keyed on the state alone it was swallowed, and the
    /// type stayed Unavailable without reaching the retry cap or its give-up line. Two stamps tell the
    /// attempts apart: <see cref="NodeTypeDefinition.LastCompileStartedAt"/>, which the Pending →
    /// Compiling claim stamps for EVERY attempt, and the activity path, which is null when the
    /// activity could not be created. An unrelated edit of a settled record changes neither, so it is
    /// still de-duplicated. Pure.
    /// </summary>
    /// <param name="d">The settled definition.</param>
    /// <param name="modulesHash">The installed-module fingerprint half of the live inputs.</param>
    /// <returns>The key.</returns>
    internal static (CompilationStatus?, string, string?, string?, DateTimeOffset?) RedriveDedupeKey(
        NodeTypeDefinition d, string? modulesHash) =>
        (d.CompilationStatus, BuildInputsToken(modulesHash, d.CurrentSourceVersions),
            d.FailedPlatformVersion, d.LastCompilationActivityPath, d.LastCompileStartedAt);

    /// <summary>
    /// Whether a second re-drive for the very same inputs means the re-drive is feeding itself — the
    /// write-cycle diagnosis. True only for an <c>Error</c>: its flip stamps the live inputs, so the
    /// trigger cannot legitimately fire twice for them. An <c>Unavailable</c> verdict is re-asked
    /// under unchanged inputs BY DESIGN (it formed no verdict — a recycling read, a CPU-lane expiry),
    /// so repeated retries of it are the recovery working, bounded by the retry cap, and are never
    /// reported as a write cycle (#6195 review). Pure.
    /// </summary>
    /// <param name="def">The definition being re-driven.</param>
    /// <param name="forTheseInputs">How often this process has re-driven it for these inputs.</param>
    /// <returns>True when the diagnosis applies.</returns>
    internal static bool IsNonConvergingRedrive(NodeTypeDefinition def, int forTheseInputs) =>
        forTheseInputs > 1 && def.CompilationStatus is not CompilationStatus.Unavailable;

    // The guards ownership is judged with: the caller's full set, else the modules hash alone.
    private static BuildGuards? GuardsOrHash(BuildGuards? guards, string? modulesHash) =>
        guards ?? (modulesHash is null ? null : new BuildGuards(modulesHash, null, ""));

    /// <summary>
    /// Whether the live source set differs from the one the standing failure was formed under — the
    /// source half of <see cref="NodeTypeDefinition.FailedBuildInputs"/> alone (#9126). An absent
    /// stamp or an unseeded live set answers NO: neither says the sources moved. Pure.
    /// </summary>
    /// <param name="def">The settled definition.</param>
    /// <returns>True when the sources are known to have moved past the failure.</returns>
    internal static bool SourcesMovedPastFailure(NodeTypeDefinition def) =>
        def.CurrentSourceVersions is { } live
        && !string.IsNullOrEmpty(def.FailedBuildInputs)
        && !def.FailedBuildInputs.EndsWith($"{SourceTokenPart}{SourceToken(live)}", StringComparison.Ordinal);

    // No assembly coordinates were ever recorded — what only a successful compile writes.
    private static bool NoRecordedBuild(NodeTypeDefinition def) =>
        string.IsNullOrEmpty(def.LatestAssemblyCollection) && string.IsNullOrEmpty(def.LatestAssemblyPath);

    /// <summary>
    /// 🚨 True when a NodeType is sitting on a COMPILE FAILURE formed on an OLDER platform build than
    /// the one this process runs — the second trigger of the failed-verdict re-drive.
    ///
    /// <para><b>The hole it closes.</b> <see cref="HasStaleFailureVerdict"/> compares the stamped
    /// <see cref="NodeTypeDefinition.FailedBuildInputs"/> against the live token, whose framework half
    /// is the platform COMPATIBILITY KEY — stable across every build of one major and epoch. An
    /// additive platform change therefore moves nothing in the token, and a type whose source
    /// already used the new API (<c>CS0246</c>/<c>CS1061</c> on the build before it) was never
    /// retried on the build that ships it. That predicate also deliberately excludes every type with
    /// a last good build, which <see cref="HasStaleFrameworkBuild(NodeTypeDefinition, BuildGuards?)"/>
    /// does not reach either while the compatibility key is unchanged — so a type that failed AFTER
    /// a success kept serving its last good build until a person pressed Compile.</para>
    ///
    /// <para><b>The rule.</b> One attempt per newer build: <c>Error</c>, an established source set,
    /// not a failure no build can answer (<see cref="IsUnconvergableSourceFailure"/>), a known live
    /// build, and the recorded <see cref="NodeTypeDefinition.FailedPlatformVersion"/> either absent
    /// (stamped before the field existed) or strictly OLDER than the live build
    /// (<see cref="PlatformCompatibility.ProducerIsNewer"/>, so an unordered pair — a local
    /// <c>-dev</c> source build, an unparseable version — answers NO). A failure formed on THIS build is
    /// settled; one formed on a NEWER build (an older replica during a roll) is never retried by the
    /// older replica, so two images cannot ping-pong a type. The re-drive stamps the live build in
    /// the same write that flips to Pending, which makes this false the instant it fires.</para>
    ///
    /// <para><c>Unavailable</c> is not covered here: <see cref="HasStaleFailureVerdict"/> already
    /// re-drives it on its own.</para>
    /// </summary>
    /// <param name="def">The definition to judge.</param>
    /// <param name="livePlatformVersion">This process's platform build, or <c>null</c> when unknown
    /// (then the answer is NO — an unknown build cannot claim to be newer).</param>
    /// <param name="nodeTypePath">The type's path, for <see cref="IsUnconvergableSourceFailure"/>.</param>
    /// <param name="closedTypeSet">Whether THIS process serves a closed type set
    /// (<see cref="ClosedTypeSetExtensions.IsClosedTypeSet"/>). There, a failure that IS the
    /// closed-set refusal (<see cref="ClosedTypeSet.IsRefusal"/>) is never retried: it records this
    /// process's switch, not the type's source, so a newer platform build cannot answer it
    /// differently — the retry would only flip the row to Pending to be refused again, once per
    /// build, on every such row (#6627).</param>
    internal static bool HasFailureFromOlderPlatform(
        NodeTypeDefinition def, string? livePlatformVersion, string? nodeTypePath = null,
        bool closedTypeSet = false) =>
        def.CompilationStatus is CompilationStatus.Error
        && !(closedTypeSet && ClosedTypeSet.IsRefusal(def.CompilationError))
        // The live build must be ORDERED (a CI run number) before it can claim to be newer than
        // anything — including an absent stamp, which would otherwise bypass the ordering.
        && IsOrderedPlatformBuild(livePlatformVersion)
        && def.CurrentSourceVersions is not null
        && !IsUnconvergableSourceFailure(def, nodeTypePath)
        && (string.IsNullOrWhiteSpace(def.FailedPlatformVersion)
            || PlatformCompatibility.ProducerIsNewer(livePlatformVersion, def.FailedPlatformVersion));

    /// <summary>
    /// 🚨 <b>Is the type's STANDING compile failure still the right answer for the inputs live now?</b>
    /// The bake-side twin of <see cref="HasStaleFailureVerdict"/> and
    /// <see cref="HasFailureFromOlderPlatform"/> — true exactly when NEITHER would re-drive it, so the
    /// batch bake must not compile it again.
    ///
    /// <para><b>The storm it ends (MeshWeaver#8529, 328 occurrences on memex-cloud).</b> The batch
    /// bake classifies every type from the STORE, and <c>CompilationStatus.Error</c> maps to
    /// <see cref="BakeState.PreviouslyBroken"/> ⇒ needs a bake — on EVERY boot of EVERY pod. Six
    /// broken user types were therefore re-compiled by every one of the ~58 pods a two-day window of
    /// rolls started, ~4 minutes and ~2.9 GB of working set per pod, each time producing the identical
    /// <c>CS0246</c>. The activation path never did this: it stamps what a verdict was formed from
    /// (<see cref="NodeTypeDefinition.FailedBuildInputs"/>, <see cref="NodeTypeDefinition.FailedPlatformVersion"/>)
    /// and re-drives ONCE per distinct input set. The bake simply never read the stamp.</para>
    ///
    /// <para><b>The rule — memoisation of a deterministic function, not a retry cap.</b> A type that
    /// failed under EXACTLY these inputs (framework key, installed modules, the source set the compile
    /// consumed) on this platform build or a newer one fails identically now; compiling again can only
    /// repeat the measurement. Any of the three moving — a source edit, a module update, a newer
    /// platform build that may now carry a symbol the source already uses — earns exactly one fresh
    /// attempt, which re-stamps and so closes the door again.</para>
    ///
    /// <para>🚨 <b>Fails open</b>, with ONE deliberate exception. Every uncertainty about the
    /// VERDICT answers NO (compile): an absent stamp (a failure that predates the field, or one
    /// baked into a committed file), an <c>Unavailable</c> settle (it formed no verdict), a different
    /// token, a failure formed on an OLDER ordered platform build. A needless compile costs a
    /// compile; a latched skip strands a type. The exception is an UNORDERED live build (a local
    /// <c>-dev</c> source build, an unparseable version): it cannot claim to be newer than anything,
    /// so the platform half answers "not older" and the type is declined for identical inputs —
    /// exactly as <see cref="HasFailureFromOlderPlatform"/> already behaves at activation. Source and
    /// module changes still earn their attempt on such a build; only the "newer build" trigger is
    /// unavailable to it.</para>
    /// </summary>
    /// <param name="def">The type's persisted definition.</param>
    /// <param name="modulesHash">The installed-module fingerprint half of the live inputs.</param>
    /// <param name="liveSources">The source set this pass resolved FRESH (path → version) — the live
    /// witness, not the record's own snapshot, which a bake-only pod's sources watcher may not have
    /// refreshed.</param>
    /// <param name="livePlatformVersion">This process's platform build, or null when unknown.</param>
    /// <returns>True when the standing verdict stands and a compile would repeat it.</returns>
    internal static bool IsStandingFailureCurrent(
        NodeTypeDefinition def,
        string? modulesHash,
        IReadOnlyDictionary<string, long> liveSources,
        string? livePlatformVersion)
    {
        if (def.CompilationStatus is not CompilationStatus.Error
            || string.IsNullOrEmpty(def.FailedBuildInputs))
            return false;
        if (!string.Equals(
                def.FailedBuildInputs, BuildInputsToken(modulesHash, liveSources), StringComparison.Ordinal))
            return false;
        // A failure formed on an older ORDERED build gets its one attempt on the newer one — the
        // same second trigger the activation re-drive has (an additive platform change moves nothing
        // in the token). An unordered live build (a local -dev source build) cannot claim to be newer.
        var formedOnOlderPlatform = IsOrderedPlatformBuild(livePlatformVersion)
            && (string.IsNullOrWhiteSpace(def.FailedPlatformVersion)
                || PlatformCompatibility.ProducerIsNewer(livePlatformVersion, def.FailedPlatformVersion));
        return !formedOnOlderPlatform;
    }

    /// <summary>
    /// The value a FAILURE stamps as <see cref="NodeTypeDefinition.FailedPlatformVersion"/>: the live
    /// build, or <see cref="UnknownPlatformBuild"/> when this process does not know its build. Never
    /// the previous failure's build — a new verdict formed on an unknown build recorded as if it were
    /// formed on an old known one could be ordered and retried by a later replica. The marker is
    /// non-null (so it is not the legacy "unstamped" case) and unordered (so nothing retries it).
    /// </summary>
    internal static string FailureStamp(string? livePlatformVersion) =>
        string.IsNullOrWhiteSpace(livePlatformVersion) ? UnknownPlatformBuild : livePlatformVersion;

    /// <summary>The <see cref="NodeTypeDefinition.FailedPlatformVersion"/> of a verdict formed by a
    /// process that did not know its own platform build. Unordered by construction.</summary>
    internal const string UnknownPlatformBuild = "(unknown)";

    /// <summary>Whether <paramref name="platformVersion"/> carries a CI run number the release order
    /// can compare — not blank, parseable, and not a source build (<c>-dev</c>, or the retired <c>-ci.0</c>).</summary>
    internal static bool IsOrderedPlatformBuild(string? platformVersion) =>
        !string.IsNullOrWhiteSpace(platformVersion)
        && MeshWeaver.Plugin.Packaging.PlatformReleaseOrder.BuildOrdinal(platformVersion) is { } ordinal
        && ordinal != 0;

    /// <summary>
    /// 🚨 <b>THE compile that cannot converge</b> (issue #3903) — a standing <c>Error</c> on a type
    /// whose own declared source queries still match NOTHING on this mesh, measured against the
    /// LIVE source snapshot rather than against the stamp that recorded it.
    ///
    /// <para><b>Why this is a classification and not a retry cap.</b> The re-drive's whole premise
    /// is that a verdict is worth re-forming when the INPUTS it was formed from have moved
    /// (<see cref="NodeTypeDefinition.FailedBuildInputs"/>: framework, modules, sources). That
    /// premise fails for exactly one shape: when the symbols Roslyn could not resolve are the ones
    /// the type's own <c>Source/*</c> nodes define, and those nodes are not on this mesh, then no
    /// framework identity and no module set can supply them — the ONLY input that can change the
    /// answer is the source set. Re-driving on the other two is not a retry, it is the same
    /// measurement taken again, and on memex.meshweaver.cloud it was taken on every pod boot for
    /// four days while nothing named the cause.</para>
    ///
    /// <para><b>It converges by construction, and it cannot latch.</b> The question is re-asked
    /// from <see cref="NodeTypeDefinition.CurrentSourceVersions"/> on every emission, so the
    /// instant the missing nodes land the coverage is empty, this is false, the token comparison
    /// takes over and the type is re-driven — sooner than before, because it no longer has to wait
    /// for a framework change to be noticed. An explicit Compile / release request never consults
    /// this at all.</para>
    ///
    /// <para>🚨 <b>Three conditions, each load-bearing:</b></para>
    /// <list type="bullet">
    ///   <item><c>Error</c>, never <see cref="CompilationStatus.Unavailable"/>. Unavailable means
    ///     the compile reached NO verdict, so nothing was measured and there is nothing to decline
    ///     repeating (#1701 — that branch is deliberately input-independent).</item>
    ///   <item>A DECLARED source query matched nothing (<see cref="SourceCoverage"/>). Not "the
    ///     snapshot is empty", which is <c>PreWarmStatus.NoSources</c>' condition and unreachable
    ///     for any type that also draws on a shared library.</item>
    ///   <item><see cref="NodeTypeDefinition.LastCompileSucceededAt"/> is set — the second witness
    ///     that the sources were LOST rather than never present. A type that has never built cannot
    ///     have lost anything: its failure may well be its own <c>Configuration</c>, and that one
    ///     must keep earning its attempt on a new framework. Same discriminator, for the same
    ///     reason, as <c>DynamicTypePreWarmer.ClassifyCompileFailure</c>.</item>
    /// </list>
    /// </summary>
    /// <param name="def">The definition to judge.</param>
    /// <param name="nodeTypePath">The type's path; <c>null</c> makes the question unanswerable and
    /// the answer is then NO — never a silent yes.</param>
    internal static bool IsUnconvergableSourceFailure(
        NodeTypeDefinition def, string? nodeTypePath) =>
        def.CompilationStatus is CompilationStatus.Error
        && def.LastCompileSucceededAt is not null
        && SourceCoverage.UnmatchedSourceQueries(
            def.Sources, nodeTypePath, def.CurrentSourceVersions?.Keys.ToList())
            is { Count: > 0 };

    /// <summary>
    /// 🅿️ THE failed-verdict re-drive's COMMIT step (#2260) — the whole decision, including the
    /// retry ADMISSION, as one function of the node state it commits against. Passed as the
    /// <c>Update</c> lambda so it runs on the data source's action block, exactly once, immediately
    /// before the write it produces.
    ///
    /// <para><b>Two defects this shape closes, both in the old
    /// <c>parkRegistry.Unpark(hubPath); …Update(…)</c> pair.</b></para>
    ///
    /// <para>(1) <b>An un-park decided from a SNAPSHOT.</b> The subscriber's emission is a snapshot;
    /// by the time the body ran, a terminal failure could have parked the type again
    /// (<c>NodeTypeCompileParkRegistry.ParkAndNotify</c> is the only writer of that entry). The
    /// un-park removed a park the decision never observed — and, when the lambda's own re-checks
    /// then declined to flip, NOTHING re-parked afterwards. The type ended up neither parked nor
    /// re-driven: exactly the state the park exists to make impossible. Here every early return
    /// leaves the registry untouched, so the registry is only ever touched by a re-drive that is,
    /// in the same committed state, genuinely flipping the type back to Pending.</para>
    ///
    /// <para>(2) <b>Un-parking at all.</b> Even a perfectly-validated un-park leaves the type
    /// un-parked for the whole Pending → refusal → re-park round-trip, and any trigger arriving in
    /// that window is admitted. Under <c>Modules:RequirePrebuilt</c> that window opened on EVERY
    /// refusal. The re-drive never needed the failure cleared — only its one flip let through — so
    /// it asks for a one-shot <c>AdmitOneRetry</c> and <see cref="NodeTypeCompileParkRegistry.IsParked"/>
    /// stays true at every instant. The admission still happens-before the Pending emission the
    /// compile watcher observes (this lambda runs ahead of the commit), which is what the old
    /// hoisted-out un-park was buying.</para>
    /// </summary>
    /// <param name="curr">The node state this write is committing against (authoritative).</param>
    /// <param name="hubPath">The NodeType's path.</param>
    /// <param name="modulesHash">The installed-module fingerprint half of the compile inputs.</param>
    /// <param name="parkRegistry">The park registry, or <c>null</c> on a host that has none.</param>
    /// <returns><paramref name="curr"/> unchanged when the re-drive declines; otherwise the node
    /// flipped to <see cref="CompilationStatus.Pending"/> with the live inputs stamped.</returns>
    /// <param name="livePlatformVersion">This process's platform build
    /// (<see cref="LivePlatformVersion"/>), or <c>null</c> when it is not known — then only the
    /// input-token trigger (<see cref="HasStaleFailureVerdict"/>) is consulted and the
    /// older-platform one (<see cref="HasFailureFromOlderPlatform"/>) never fires.</param>
    /// <param name="closedTypeSet">Whether this process serves a closed type set — handed to
    /// <see cref="HasFailureFromOlderPlatform"/>, which then never retries a closed-set refusal (#6627).</param>
    /// <param name="guards">The full build guards, handed to <see cref="HasStaleFailureVerdict"/> so
    /// this commit-time re-check decides ownership exactly as the trigger did.</param>
    /// <param name="staleBuildKickoffSpent">Whether the hub's one-shot framework-stale kickoff has
    /// already acted — see <see cref="HasStaleFailureVerdict"/>.</param>
    internal static MeshNode ApplyFailedVerdictRedrive(
        MeshNode curr, string hubPath, string? modulesHash,
        NodeTypeCompileParkRegistry? parkRegistry, string? livePlatformVersion = null,
        bool closedTypeSet = false, BuildGuards? guards = null, bool staleBuildKickoffSpent = false)
    {
        if (curr?.Content is not NodeTypeDefinition d) return curr!;
        // Never clobber an in-flight compile (a concurrent release request or
        // enrichment self-heal may already have flipped Pending/Compiling).
        if (d.CompilationStatus is CompilationStatus.Pending
                                or CompilationStatus.Compiling)
            return curr;
        // Re-check against the state being committed — a genuine compile may have settled, or a
        // fresh terminal failure may have re-parked, between the outer Where and this write.
        if (!HasStaleFailureVerdict(d, modulesHash, hubPath, guards, staleBuildKickoffSpent)
            && !HasFailureFromOlderPlatform(d, livePlatformVersion, hubPath, closedTypeSet))
            return curr;
        // 🅿️ Committing the flip — and ONLY now — claim the one-shot admission, so the compile
        // watcher's parked short-circuit lets this Pending emission through. The park itself is
        // never touched.
        //
        // 🚨 …and ONLY while the type is actually PARKED. An admission for an un-parked type is
        // never consumed — the short-circuit it exists to pass is not taken — so it would sit in
        // the registry until some LATER park, where a stray Pending flip could spend it and get
        // through the very containment this restores. That case is the common one, not a corner:
        // a failure that predates this PROCESS is not in the (in-memory) registry at all. Gating
        // here makes the leak impossible rather than merely unlikely, because it establishes
        // "an admission implies a standing park" — and every path that REMOVES a park (Unpark,
        // OnCompileSucceeded) clears admissions with it, so no admission can outlive the park it
        // was granted against.
        if (parkRegistry?.IsParked(hubPath) == true)
            parkRegistry.AdmitOneRetry(hubPath);
        return curr with
        {
            // 🚨 The bookkeeping and the flip land TOGETHER. Stamping the live
            // inputs here — not only in ApplyCompileFailure — is what makes the
            // re-drive unable to schedule another pass even if the compile
            // never writes back at all (process death mid-compile, the parked
            // re-settle, a poisoned content read).
            //
            // The two stamps are DIFFERENT facts over the same token: FailedBuildInputs is what
            // the standing FAILURE was formed under, DispatchedBuildInputs is what THIS dispatch
            // is for (#3390). They coincide here — the re-drive fires precisely because the live
            // inputs moved past the failure — and diverge again the moment either side moves.
            Content = DispatchPending(d, modulesHash) with
            {
                FailedBuildInputs = BuildInputsToken(modulesHash, d.CurrentSourceVersions),
                // …and the BUILD this attempt is made on, in the same write, so the older-platform
                // trigger is false the instant it fires (one attempt per build, never a loop).
                FailedPlatformVersion = FailureStamp(livePlatformVersion),
            }
        };
    }

    /// <summary>
    /// 🚨 THE terminal stamp of a Pending flip the compile watcher refuses to dispatch WITHOUT
    /// running Roslyn (issue #2264) — the shared body of <c>InstallCompileWatcher</c>'s
    /// <c>SettleAsError</c> local function, extracted so the per-call-site
    /// <see cref="NodeTypeDefinition.FailedBuildInputs"/> decision is unit-testable without a hub.
    ///
    /// <para><c>SettleAsError</c> is the ONLY way a NodeType reaches <see cref="CompilationStatus.Error"/>
    /// under the adopt-only gate (<c>Modules:RequirePrebuilt</c>, #2193 §A), which never runs a
    /// compile — so it is the only writer of <see cref="NodeTypeDefinition.FailedBuildInputs"/> for
    /// such a type, and the two call sites need OPPOSITE answers:</para>
    ///
    /// <list type="bullet">
    ///   <item>the <b>adopt-only gate's refusal</b> (<paramref name="formedUnderLiveInputs"/> =
    ///     <c>true</c>) is formed under the LIVE compile inputs RIGHT NOW, so stamping them is
    ///     honest — and is what stops <see cref="HasStaleFailureVerdict"/> from reading an
    ///     unstamped verdict as "never attempted" and driving one needless automatic re-drive
    ///     (#1793) per refused type.</item>
    ///   <item>the <b>parked short-circuit's re-settle</b> (<paramref name="formedUnderLiveInputs"/>
    ///     = <c>false</c>) re-serves an ALREADY-SETTLED failure's verdict — stamping the CURRENT
    ///     live inputs there would overwrite (or fabricate, for a type parked before this fix)
    ///     the record of what THAT original failure was formed under, silently masking a genuine
    ///     input change since that failure and defeating #1793's whole recovery path. So it leaves
    ///     whatever <see cref="NodeTypeDefinition.FailedBuildInputs"/> the node already carries
    ///     untouched — which is exactly what OMITTING the field from the <c>with</c> would do too;
    ///     spelled out here so the two branches are visibly symmetric instead of one being a
    ///     silent no-op.</item>
    /// </list>
    /// </summary>
    /// <param name="parkedDef">The NodeType definition as currently persisted (authoritative — read
    /// inside the <c>Update</c> lambda, never a captured snapshot).</param>
    /// <param name="reason">The refusal/parked-error message, or <c>null</c> to keep whatever
    /// <see cref="NodeTypeDefinition.CompilationError"/> is already recorded.</param>
    /// <param name="formedUnderLiveInputs">Whether THIS settle is itself a decision formed under
    /// the live compile inputs (see above).</param>
    /// <param name="modulesHash">The installed-module fingerprint half of the compile inputs.</param>
    /// <param name="awaitsBundle">Whether a prebuilt bundle would end this park (MeshWeaver#10356):
    /// the reason is then kept in <see cref="NodeTypeDefinition.DeliveryHoldReason"/> too, which is
    /// what puts the type in the set the registry reconcile asks a bundle for on every pass.</param>
    internal static NodeTypeDefinition ApplyGateSettle(
        NodeTypeDefinition parkedDef, string? reason, bool formedUnderLiveInputs, string? modulesHash,
        bool awaitsBundle = false) =>
        parkedDef with
        {
            // 🚨 The stamp describes a compile IN FLIGHT (#3390). A terminal status means there is
            // no longer one, so leaving the token set makes a non-null value mean "in flight OR
            // finished some time ago" — and IsSatisfiedByInFlightCompile absorbs a release request
            // against it. Today the Pending/Compiling gate ahead of that read hides the lie; the
            // invariant is `non-null ⇔ Pending/Compiling`, and it is cheaper to keep than to rely on
            // a caller checking status first forever.
            DispatchedBuildInputs = null,
            CompilationStatus = CompilationStatus.Error,
            // 🚨 #4469 — A PARK MUST NOT ERASE THE DIAGNOSIS. This is the state an operator
            // actually finds the system in: the compile that formed the verdict ran once, minutes
            // or hours ago, and every later access is short-circuited through here with the park
            // registry's remembered error — which is the bare Roslyn text. Replacing the recorded
            // CompilationError with it would drop the one sentence that says the unresolved names
            // are missing FILES, precisely when the reader arrives. The finding itself survives on
            // CompilationImportRefusals (this is a `with` over the persisted definition), so it is
            // re-composed rather than remembered as prose. The null branch keeps the recorded
            // string, which already leads with it.
            //
            // 🚨 …but ONLY FOR THE VERDICT THAT EARNED IT (Copilot review). `formedUnderLiveInputs`
            // already separates the two call sites exactly: FALSE is the parked short-circuit
            // RE-SERVING the remembered compile failure — the same verdict the finding belongs to —
            // while TRUE is a NEW gate verdict formed here and now (a delivery hold, an
            // incompatible adopted build), which the finding says nothing about. A source change
            // un-parks a type WITHOUT clearing the field, so prepending it to a later bundle or
            // availability reason would attach an import diagnosis to a failure that has nothing to
            // do with an import — the unfounded accusation this whole change set refuses to make.
            CompilationError = reason is null
                ? parkedDef.CompilationError
                    ?? "Compilation is parked after a terminal failure; request a release (Compile) to retry."
                : !formedUnderLiveInputs
                    && ImportRefusalDiagnosis.Describe(parkedDef.CompilationImportRefusals) is { } lead
                        ? $"{lead}\n{reason}"
                        : reason,
            // A NEW verdict formed here owns the record: a finding about the PREVIOUS one must not
            // be left standing behind it, where a later settle could pick it up again.
            CompilationImportRefusals = formedUnderLiveInputs
                ? null
                : parkedDef.CompilationImportRefusals,
            FailedBuildInputs = formedUnderLiveInputs
                ? BuildInputsToken(modulesHash, parkedDef.CurrentSourceVersions)
                : parkedDef.FailedBuildInputs,
            FailedPlatformVersion = formedUnderLiveInputs
                ? FailureStamp(LivePlatformVersion)
                : parkedDef.FailedPlatformVersion,
            // 🚨 #10356 — a park for a missing bundle WAITS for one, exactly as a held type does. Without
            // the reason here the reconcile's held-type lane never asked the registry for it, and the
            // error page outlived the bundle's arrival. A new verdict that no bundle can end clears it;
            // re-serving the remembered one leaves it alone.
            DeliveryHoldReason = !formedUnderLiveInputs ? parkedDef.DeliveryHoldReason
                : awaitsBundle ? reason
                : null,
            // A forced release that ends in a park is spent too (#2818): under RequirePrebuilt the
            // compile it asked for is refused by design and the park names that; a bundle that
            // arrives later must be adoptable again, not refused by the stale force.
            RequestedReleaseForce = false,
        };

    /// <summary>
    /// 🚨 The start timestamp of the compile claim ALREADY STANDING on
    /// <paramref name="def"/> — the pure rule behind <see cref="RunCompile"/>'s Compiling flip
    /// (#2895), so "which run does this stamp describe" is a checkable function rather than a
    /// shape you have to read the pipeline to see.
    ///
    /// <para><see cref="NodeTypeDefinition.LastCompileStartedAt"/> means "when the Pending →
    /// Compiling transition happened" — that is the contract
    /// <c>DynamicTypePreWarmer.SourcesMovedDuringCompile</c> compares source ticks against, and the
    /// one <c>IsLiveCompileClaim</c> ages a stranded claim by. <c>HandleDispatchCompile</c>'s
    /// compare-and-swap is where that transition occurs and where the stamp is minted, so a node
    /// already reading <see cref="CompilationStatus.Compiling"/> with a start time is carrying THIS
    /// run's own value and it is returned unchanged. Only a caller that reached the flip without
    /// that transition (there is none today — <see cref="RunCompile"/> has one caller — but the
    /// method is public) mints a fresh one, so a Compiling status can never be left without the
    /// timestamp its liveness is judged by.</para>
    /// </summary>
    internal static DateTimeOffset StartOfThisCompileClaim(NodeTypeDefinition def) =>
        def is { CompilationStatus: CompilationStatus.Compiling, LastCompileStartedAt: { } started }
            ? started
            : DateTimeOffset.UtcNow;

    /// <summary>
    /// MeshWeaver#6831 — the module version a successful compile's bytes were built at, as
    /// <see cref="NodeTypeDefinition.BuiltModuleVersion"/> records it. It is the
    /// <see cref="NodeTypeDefinition.CurrentModuleVersion"/> of <paramref name="compiledInput"/> —
    /// the record the compile was HANDED (its configuration is what Roslyn compiled) — and only
    /// when that version provably belongs to these bytes:
    /// <list type="bullet">
    ///   <item>the source files the compile read are exactly the ones the input described
    ///   (<paramref name="compiledSources"/> equals its <c>CurrentSourceVersions</c>), and</item>
    ///   <item>no compile input moved while it ran: the record the stamp settles onto
    ///   (<paramref name="def"/>) still carries the input's <c>Configuration</c>,
    ///   <c>CurrentModuleVersion</c>, <c>CurrentSourceVersions</c>,
    ///   <c>CurrentSourceFingerprint</c> and <c>CurrentSourceIncludes</c>. The source-version
    ///   dictionaries exclude <c>@@</c>-includes and the configuration, so a configuration- or
    ///   include-only update landing mid-compile is visible ONLY here; the compile read one side
    ///   of it or the other and nothing records which, so the version is unknown.</item>
    /// </list>
    /// Otherwise — including when the caller cannot name its input — null (unknown), never the
    /// live record's version, which may already be the NEXT one. Bytes whose MVID the record already
    /// carries a version for keep it (a disk-cache reload of the same build), and an unreadable MVID
    /// keeps the standing pair, whose MVID then still names the old bytes.
    /// </summary>
    /// <param name="def">The record the compile is settling onto (live at the stamp).</param>
    /// <param name="compiledInput">The record the compile was handed, or null when unknown.</param>
    /// <param name="compiledSources">The source snapshot the compile recorded.</param>
    /// <param name="assemblyMvid">The MVID of the bytes the compile produced, or null if unreadable.</param>
    internal static string? BuiltModuleVersionOfCompile(
        NodeTypeDefinition def, NodeTypeDefinition? compiledInput,
        IReadOnlyDictionary<string, long>? compiledSources, string? assemblyMvid)
    {
        if (assemblyMvid is null)
            return def.BuiltModuleVersion;
        if (def.BuiltModuleVersion is not null
            && string.Equals(assemblyMvid, def.BuiltModuleVersionMvid, StringComparison.Ordinal))
            return def.BuiltModuleVersion;
        if (compiledInput is null)
            return null;
        var readWhatTheInputDescribed = !(compiledInput with
        {
            CompiledSources = compiledSources ?? System.Collections.Immutable.ImmutableDictionary<string, long>.Empty,
        }).IsDirty;
        return readWhatTheInputDescribed && NoCompileInputMoved(compiledInput, def)
            ? compiledInput.CurrentModuleVersion
            : null;
    }

    /// <summary>Whether every compile input that the source-version dictionaries do NOT cover is
    /// the same on <paramref name="input"/> and <paramref name="live"/> (#6831).</summary>
    private static bool NoCompileInputMoved(NodeTypeDefinition input, NodeTypeDefinition live)
        => string.Equals(input.Configuration, live.Configuration, StringComparison.Ordinal)
           && string.Equals(input.CurrentModuleVersion, live.CurrentModuleVersion, StringComparison.Ordinal)
           && string.Equals(input.CurrentSourceFingerprint, live.CurrentSourceFingerprint, StringComparison.Ordinal)
           && SameSequence(input.CurrentSourceIncludes, live.CurrentSourceIncludes)
           && SameVersions(input.CurrentSourceVersions, live.CurrentSourceVersions);

    private static bool SameSequence(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
        => a is null || b is null ? a is null && b is null : a.SequenceEqual(b, StringComparer.Ordinal);

    private static bool SameVersions(IReadOnlyDictionary<string, long>? a, IReadOnlyDictionary<string, long>? b)
        => (a is null || a.Count == 0) && (b is null || b.Count == 0)
           || a is not null && b is not null && a.Count == b.Count
              && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>
    /// THE terminal stamp of a SUCCESSFUL compile — the exact field set
    /// <see cref="RunCompile"/>'s write-back has always applied, extracted as a pure function so
    /// the initial-bake batch driver (issue #1207, <c>NodeTypeBatchBake</c> in
    /// <c>MeshWeaver.Hosting</c>) stamps IDENTICAL state without duplicating the compiler's
    /// write-back logic. One compiler, one stamp shape — a field added here reaches both the
    /// activation-driven and the batch-driven path by construction.
    /// </summary>
    /// <param name="def">The NodeType definition as currently persisted.</param>
    /// <param name="result">The successful compile's result (assembly + store coordinates).</param>
    /// <param name="currentNodeVersion">
    /// The version of the node this stamp lands on.
    ///
    /// <para>🚨 #3333 — it is deliberately NOT the fallback for
    /// <see cref="NodeTypeDefinition.LastCompiledVersion"/> any more, and wiring it back is the
    /// defect. A null <c>result.Version</c> does not mean "the version is missing", it means the
    /// <c>IAssemblyStore</c> upload did not happen — so there is no store key to name, and naming
    /// this one claims bytes that were never written. The fallback is
    /// <c>def.LastCompiledVersion</c>, which keeps the (collection, path, version) triple moving
    /// together. See the inline note at the stamp.</para>
    /// </param>
    /// <param name="activityPath">The CONFIRMED compile-activity path, or null when none was created.</param>
    /// <param name="releasePath">The CONFIRMED release-node path, or null when the create didn't land.</param>
    /// <param name="modulesHash">The installed-module fingerprint, when the caller can resolve one.</param>
    /// <param name="unreleasedBuildPath">
    /// 🚨 When <paramref name="releasePath"/> is null: the release path the failed attempt was
    /// minting, stamped as <see cref="NodeTypeDefinition.UnreleasedBuildPath"/> so "this build has
    /// no release" is READABLE on the node (#5057). Ignored — and the standing stamp CLEARED — when
    /// a release landed. Null when this settle has nothing to say, which also clears a standing
    /// stamp: the stamp describes THIS build, never an earlier one.
    /// </param>
    /// <param name="unreleasedBuildReason">Why, in the attempt's own words; travels with the path.</param>
    /// <param name="compiledInput">
    /// 🚨 #6831 — the definition the compile was HANDED (the pending node it compiled). The module
    /// version stamped on the bytes is THIS record's, never <paramref name="def"/>'s: a
    /// configuration- or include-only update landing during the compile moves the live version
    /// without making the type dirty. Null = unknown, and the bytes' version is then unknown too.
    /// </param>
    internal static NodeTypeDefinition ApplyCompileSuccess(
        NodeTypeDefinition def,
        NodeCompilationResult result,
        long currentNodeVersion,
        string? activityPath,
        string? releasePath,
        string? modulesHash = null,
        string? unreleasedBuildPath = null,
        string? unreleasedBuildReason = null,
        NodeTypeDefinition? compiledInput = null,
        string? unreleasedBuildFailureClass = null)
    {
        var assemblyMvid = ServedBuildIdentity.OfFile(result.AssemblyLocation);
        var dependencies = result.CompiledDependencies;
        // A disk-cache load did not regenerate source, so its record has no !input. It must
        // not erase evidence from the original emit of these SAME bytes. Require both the
        // assembly identity and every other dependency entry to agree; carrying the key to
        // different bytes or a changed dependency resolution would make an unproved claim.
        if (dependencies is not null
            && !dependencies.ContainsKey(CompiledDependencies.ContentKey)
            && assemblyMvid is not null
            && string.Equals(assemblyMvid, def.LatestAssemblyMvid, StringComparison.Ordinal)
            && def.CompiledDependencies is { } previous
            && previous.TryGetValue(CompiledDependencies.ContentKey, out var input)
            && !string.IsNullOrEmpty(input)
            && previous.Count == dependencies.Count + 1
            && dependencies.All(kv => previous.TryGetValue(kv.Key, out var value)
                && string.Equals(kv.Value, value, StringComparison.Ordinal)))
            dependencies = dependencies.Add(CompiledDependencies.ContentKey, input);

        return def with
        {
            DispatchedBuildInputs = null,   // terminal ⇒ no compile in flight (#3390)
            CompilationStatus = CompilationStatus.Ok,
            CompilationError = null,
            CompilationDiagnostics = null,
            // #4469 — the import verdict belongs to the FAILURE it explained. A type that now
            // compiles has no unresolved names for a refusal to be the reason for, so leaving the
            // finding standing would be an accusation about a state that no longer exists; and
            // null is the honest value, because "this compile established that no import lost
            // anything" is not something a SUCCESS measured.
            CompilationImportRefusals = null,
            // 🚨 #2813 — Roslyn built these bytes HERE, from the source this mesh holds, so the
            // provenance is Compiled and nothing about an earlier adoption survives. Without this
            // the field was write-once-per-adoption: a type refused as stale and then successfully
            // recompiled kept reading AdoptionRefused forever, and one refused adoption in a node's
            // history would mark it permanently. That turns the operator signal the incident asked
            // for into noise people learn to ignore, and it would make #2820's execute-time
            // interlock refuse to run a type whose live source it had just compiled itself.
            // ApplyCompileFailure deliberately does NOT do this: after a failed compile the bytes
            // in place are still whatever the refusal left, so the refusal is still the true story.
            BuildProvenance = Mesh.Services.BuildProvenance.Compiled,
            // #6832 — a build of the live source lifts any delivery hold, so its reason goes too.
            DeliveryHoldReason = null,
            LastCompileSucceededAt = DateTimeOffset.UtcNow,
            // Stamp LastCompiledVersion to MATCH the version the IAssemblyStore upload used
            // (set by UploadToStoreIfNeeded — the captured node Version at compile kickoff).
            // A different version here would point activation at a store key that has no
            // bytes — TryGetAssemblyPath miss, activation falls back to the default config.
            //
            // 🚨 #3333 — THE FALLBACK IS `def.`, NOT `currentNodeVersion`, and the difference is
            // the whole defect. `result.Version` is set in exactly ONE place: the projection over
            // a SUCCESSFUL `PutWithLocation`. Every other path out of UploadToStoreIfNeeded returns
            // the result WITHOUT it — no assembly location, no NodeType configurations, a
            // NullAssemblyStore, unreadable bytes, or an upload that faulted or timed out (which is
            // deliberately non-terminal: an upload failure has never failed a compile). So a null
            // here does not mean "we forgot the version", it means NOTHING WAS STORED.
            //
            // Falling back to `currentNodeVersion` then stamped the node's version AT STAMP TIME as
            // if it were a store key, while the sibling fields beside it kept the PREVIOUS upload's
            // address (`result.Collection ?? def.LatestAssemblyCollection`, and the same for the
            // path and the MVID). That splits the triple that addresses one blob: old collection,
            // old path, new version — a key the store never held. NodeTypeBatchBake states the
            // invariant this broke in as many words: "LastCompiledVersion always names a store key
            // that has bytes", justified by "it uploaded the node it was handed" — true only when
            // an upload actually happened.
            //
            // Keeping the previous value keeps the triple COHERENT: no upload, no change to any of
            // the three. And null stays honest — every reader already applies its own
            // `?? node.Version` (MeshOperations, MeshDataSource, NodeTypeDataModelAreas,
            // NodeTypeEnrichmentHelpers), so the guess lives at the read, where it is a heuristic,
            // instead of being frozen into the node as a claim.
            LastCompiledVersion = result.Version ?? def.LastCompiledVersion,
            LastCompilationActivityPath = activityPath,
            LatestReleasePath = releasePath ?? def.LatestReleasePath,
            // 🚨 #5057 — THE STAMPED FORM OF "THIS BUILD HAS NO RELEASE". When no release landed
            // for these bytes, the path the attempt was minting and the reason it did not land are
            // written on the node, so the state is readable (get @Type, the bake census, the UI)
            // rather than existing only as an Error line at the moment of the settle — which is
            // how the incident's node "read healthy from every field" while every instance kept
            // binding a release cut for an earlier build. A landed release clears both; so does a
            // settle that has nothing to say, because the stamp describes THIS build.
            UnreleasedBuildPath = releasePath is not null ? null : unreleasedBuildPath,
            UnreleasedBuildReason = releasePath is not null || unreleasedBuildPath is null
                ? null
                : unreleasedBuildReason,
            // #7072 — the CLASS travels with the reason, so the activation holding the stamp can
            // tell a create the store never saw (re-issued when it answers again) from a verdict.
            UnreleasedBuildFailureClass = releasePath is not null || unreleasedBuildPath is null
                ? null
                : unreleasedBuildFailureClass,
            ReleaseNotes = releasePath is not null ? null : def.ReleaseNotes,
            CompiledSources = result.CompiledSources
                ?? System.Collections.Immutable.ImmutableDictionary<string, long>.Empty,
            // Cross-silo durable assembly reference, from the IAssemblyStore upload
            // (UploadToStoreIfNeeded). Falls back to the previous values on a producer
            // without a store so legacy consumers keep the AssemblyLocation path.
            LatestAssemblyCollection = result.Collection ?? def.LatestAssemblyCollection,
            LatestAssemblyPath = result.ContentPath ?? def.LatestAssemblyPath,
            // 🚨 The IDENTITY of the bytes, beside their ADDRESS (#2471). The path is a store key
            // whose contents a pod resolves through its own local cache, so a path comparison
            // cannot tell "this instance is on the published build" from "this instance is on a
            // stale local copy at the same key" — which is why every recycle was inert while a
            // portal served old code under a green Ok. Read from the emitted assembly (metadata
            // only, nothing loaded); a producer with no readable file leaves the previous stamp
            // alone rather than erasing it, exactly as the other assembly fields do.
            LatestAssemblyMvid =
                assemblyMvid ?? def.LatestAssemblyMvid,
            // 🚨 #6831 — the module version THESE bytes were built at, keyed to their MVID, so a
            // later delivery hold (which relabels the provenance, not the bytes) or a later
            // include-only edit (which moves CurrentModuleVersion without making the type dirty)
            // cannot relabel them. The version is the compiled INPUT's, and only while no input
            // moved during the compile; otherwise the bytes' version is unknown.
            BuiltModuleVersion = BuiltModuleVersionOfCompile(def, compiledInput, result.CompiledSources, assemblyMvid),
            BuiltModuleVersionMvid = assemblyMvid ?? def.BuiltModuleVersionMvid,
            // 🚨 #9409 — and the fingerprint of the source they were built from, measured by the
            // compile over its own input. A result that states none keeps the standing pair, whose
            // MVID still decides: new bytes make it read as unknown, the same bytes keep it true.
            BuiltSourceFingerprint = assemblyMvid is null || result.SourceFingerprint is null
                ? def.BuiltSourceFingerprint
                : result.SourceFingerprint,
            BuiltSourceFingerprintMvid = assemblyMvid is null || result.SourceFingerprint is null
                ? def.BuiltSourceFingerprintMvid
                : assemblyMvid,
            // The framework the assembly bound against — HasUsableBuild compares this to the
            // live FrameworkVersion so a MeshWeaver redeploy forces a recompile instead of
            // loading an ABI-stale DLL.
            CompiledFrameworkVersion = FrameworkVersion,
            // The producing platform build — the bytes' FLOOR (policy
            // platform-backwards-compatibility): an OLDER replica refuses and yields, never re-keys.
            CompiledPlatformVersion = LivePlatformVersion,
            PlatformCeiling = null,
            // The installed-module fingerprint (#1644 step 1 — recorded, not yet decisive; the
            // property doc on NodeTypeDefinition carries the full story). Preserved when the
            // caller cannot resolve a fingerprint, so a stamped hash is never erased.
            CompiledModulesHash = modulesHash ?? def.CompiledModulesHash,
            // The per-type dependency record (#1707 slice 2) — read off the emitted assembly by
            // CompileResultFromAssembly and DECISIVE over the fingerprint above wherever present.
            // Preserved when the result carries none (e.g. a legacy producer), never erased.
            CompiledDependencies = dependencies ?? def.CompiledDependencies,
            // Clear the consumed release-requester so a later System-only recompile doesn't
            // mis-attribute its release to a stale prior user.
            RequestedReleaseBy = null,
            // The force that dispatched this compile (if any) is spent: the compile watcher read
            // it to skip on-demand adoption (#2818), and leaving it set would make the NEXT,
            // unforced trigger skip adoption too.
            RequestedReleaseForce = false,
            // 🚨 The standing FAILURE verdict is gone, so the inputs it was formed from must go
            // with it (#1793). Leaving the token behind would make a LATER failure look like it
            // had already had its automatic attempt under these inputs, and the type would sit
            // broken with nothing due to retry it.
            FailedBuildInputs = null,
            FailedPlatformVersion = null,
            // 🚨 …and so must the finding that explained it (#3903). A standing "these declared
            // source queries matched nothing" describes a failure that no longer exists; left
            // behind it would tell the next reader that a green type is missing its sources, and
            // would let the re-drive decline for a type that is not even failing.
            FailedSourceQueries = null,
            // 🚨 This compile just answered the question an adoption's stamp request was asking
            // (#1834), and answered it from the set it actually consumed. A request left standing
            // would let a later CurrentSourceVersions publication re-stamp CompiledSources over
            // THIS snapshot — which is how a needed rebuild gets suppressed. Consume it.
            RequestedSourceStampAt = null
        };
    }

    /// <summary>
    /// The one-line summary of a FAILED compile for the node's
    /// <see cref="NodeTypeDefinition.CompilationError"/> — names the exception TYPE for a
    /// non-Roslyn abort (a bare "Object reference not set…" told CI triage nothing — #612).
    /// Extracted with <see cref="ApplyCompileFailure"/> so both write-back paths summarize
    /// identically.
    /// </summary>
    internal static string SummarizeCompileError(NodeCompilationResult? result, Exception? error)
        => error switch
        {
            null => result?.Log?.Errors() is { Count: > 0 } errs
                ? string.Join("; ", errs.Select(m => m.Message))
                : "Compilation produced no assembly",
            CompilationException ce => ce.Message,
            // A non-Roslyn abort out of Emit carries the canary verdict
            // (EmitPipeline.ProbeSharedEmitState) — appended HERE, in the one
            // funnel, so the answer to "is this compilation's inputs or the whole process?"
            // rides the record triage already reads, without a second log line.
            { } other => $"{other.GetType().Name}: {other.Message}"
                + (other.Data[EmitPipeline.EmitCanaryDataKey] is string canary
                    ? $" [{canary}]"
                    : string.Empty)
                + (other.Data[EmitPipeline.EmitReferenceCaptureDataKey] is string capture
                    ? $" [emit-reference-capture: {capture}]"
                    : string.Empty),
        };

    /// <summary>
    /// <c>true</c> when <paramref name="error"/> says the compile never reached a VERDICT — the
    /// source set could not be established (<see cref="SourceDiscoveryUnavailableException"/>) or a
    /// mesh address the compile had to read was RECYCLING for the reader's whole budget
    /// (<see cref="AddressRecyclingException"/>). Both are availability facts about the mesh, never
    /// statements about the code. So is a compile THIS replica declined to run because it does not
    /// meet the declared dependency floor of the type's package
    /// (<see cref="DependencyFloorUnmetException"/>, #6195 — see <see cref="INodeTypeDependencyFloor"/>):
    /// a replica that runs a satisfying dependency answers it differently.
    ///
    /// <para>🚨 One predicate, two consumers, and they MUST agree (#1701).
    /// <see cref="ApplyCompileFailure"/> uses it to stamp <see cref="CompilationStatus.Unavailable"/>
    /// instead of <see cref="CompilationStatus.Error"/>; the terminal outcome handler in
    /// <see cref="RunCompile"/> uses it to skip <c>NodeTypeCompileParkRegistry.OnCompileFailed</c>
    /// entirely. When only the first honoured the distinction, three recycling reads parked the
    /// type, the compile watcher's parked short-circuit re-settled it as <c>Error</c>, and — since
    /// the only automatic un-park is a SOURCE change, which a recycle never produces — it stayed
    /// there until a human pressed Compile. Duplicating the type test at both sites is how they
    /// drifted apart in the first place, so there is deliberately exactly one.</para>
    ///
    /// <para>🚨 <b>The third member is an emit the CANARY proved the PROCESS could not do
    /// (#890).</b> When Roslyn's <c>Emit</c> THROWS, <see cref="EmitPipeline"/> immediately
    /// re-emits a trivial, freshly parsed, known-good control compilation — first against the same
    /// references, then against an image-backed CoreLib that shares nothing. A
    /// <c>REFERENCES</c> or <c>BELOW-ROSLYN</c> verdict means <b>that control also failed</b>: the
    /// process can no longer emit ANY assembly, so this compile learned nothing whatsoever about
    /// the code it was handed. Recording it as <see cref="CompilationStatus.Error"/> states a
    /// verdict that was never formed — and it is durable state: <see cref="ApplyCompileFailure"/>
    /// also stamps <see cref="NodeTypeDefinition.FailedBuildInputs"/>, so
    /// <see cref="HasStaleFailureVerdict"/> then reads "this failure was formed under exactly the
    /// live inputs" and the automatic re-drive correctly declines — for a fault the inputs had
    /// nothing to do with, and which a fresh process would not reproduce. Measured on run
    /// 33322993649 shard 1: after the first such throw, <b>7 of 7</b> later compiles that reached
    /// Roslyn's metadata writer failed identically over 6 m 15 s and none succeeded, while every
    /// compile that needed only DIAGNOSTICS still returned correct <c>CS####</c> codes — the
    /// process was emit-dead and five tests reported it under five unrelated names.</para>
    ///
    /// <para>🚨 It is keyed on the verdict being READ, never on a canary being PRESENT — every
    /// emit-phase throw carries one, and <c>OK</c> / <c>INCONCLUSIVE</c> / <c>DIVERGENT</c> all
    /// mean the process was NOT shown to be at fault. Widening this to "any infrastructure fault"
    /// is the blind spot <c>SourceSnapshotEstablishmentTest.EveryOtherCompileFailure_StillStampsError</c>
    /// exists to refuse, and it stays refused: see <see cref="EmitPipeline.IsProcessEmitFailure"/>.
    /// The bake gate filing THIS case as unevaluated rather than as a code regression is the
    /// correct reading, not a hole — a bake whose process cannot emit has evaluated nothing.</para>
    /// </summary>
    internal static bool IsAvailabilityNonVerdict(Exception? error) =>
        // 🚨 DependencyFloorUnmetException (#6195): THIS replica does not run what the package
        // declares it needs, so the compile was never run — a fact about the replica, which a
        // replica that meets the floor answers differently. Stamping it Error put one replica's
        // module generation onto the record every replica reads.
        // 🚨 CpuLaneExpiredException (#6195): the compile leg ran out of its CPU-lane bound and was
        // cancelled, so Roslyn formed no verdict. Stamping it Error said "this code does not
        // compile" for a type that compiles in about 240 s on a healthy replica, and an Error under
        // the live inputs is never retried: three Hosting types stayed red for about 7 h until a roll.
        error is SourceDiscoveryUnavailableException or AddressRecyclingException or DependencyFloorUnmetException
            or CpuLaneExpiredException
        || (error is not null
            && EmitPipeline.IsProcessEmitFailure(error.Data[EmitPipeline.EmitCanaryDataKey]));

    /// <summary>
    /// The LEAD of a failed compile's activity-log line, and its catalog key: which failure this
    /// was, said before the detail. "Roslyn failed" in front of a failure Roslyn never saw is the
    /// log-line version of the #1218 bug — so each cause that is NOT a Roslyn verdict names itself.
    /// Pure; the detail after the colon rides as the key's <c>{detail}</c> argument (#3236).
    /// </summary>
    /// <param name="error">The attempt's fault, or null when the compile produced no assembly.</param>
    internal static (string Lead, string Key) CompileFailureLead(Exception? error) => error switch
    {
        SourceDiscoveryUnavailableException =>
            ("Compile NOT ATTEMPTED — source set could not be established",
                "activity.compile.notAttempted"),
        AddressRecyclingException =>
            ("Compile NOT SETTLED — a mesh address it reads was recycling "
             + "for the reader's whole budget",
                "activity.compile.notSettled"),
        // #6195: THIS replica does not run what the type's package requires, so Roslyn never ran.
        DependencyFloorUnmetException =>
            ("Compile NOT ATTEMPTED — this replica does not meet the dependency floor of the "
             + "type's package",
                "activity.compile.notAttemptedBelowFloor"),
        // Roslyn SUCCEEDED here; the assembly store did not keep the bytes
        // (a full volume, memex 2026-09-08). Saying "Roslyn failed" would send
        // the reader to the source when the cause is the disk.
        AssemblyPublicationException =>
            ("Assembly NOT PUBLISHED — Roslyn produced it, but the assembly "
             + "store did not keep the bytes, so no Release was minted",
                "activity.compile.notPublished"),
        _ => ("Roslyn failed", "activity.compile.roslynFailed"),
    };

    /// <summary>
    /// Reports a terminal compile outcome that reached NO VERDICT — the two shapes
    /// <see cref="IsAvailabilityNonVerdict"/> admits, told apart because only one of them is a
    /// statement about the whole PROCESS.
    ///
    /// <para>Extracted from <see cref="RunCompile"/>'s terminal handler so the record this writes
    /// is assertable. The thing worth asserting is not the wording: it is that the #890 line
    /// carries the EXCEPTION OBJECT, because that is what decides which CI sink can ever see
    /// it.</para>
    ///
    /// <para>🚨 <b>An attribution line that reaches no durable sink is not attribution.</b> A CI
    /// shard has two sinks and they are not equivalent. The job log is written post-hoc and
    /// carries only the output of tests that FAILED — and #890's first canary record is routinely
    /// printed under a test that PASSED (measured: <c>CreateLayoutAreaIntegrationTest…</c> in the
    /// calibrated core occurrence, which was not one of that shard's five failures). The complete
    /// sink is the phase trace <c>_meshweaver-test-trace.log</c>, and it takes a record if and only if
    /// <c>exception is not null &amp;&amp; logLevel &gt;= Warning</c>
    /// (<c>XUnitFileLogger.Log</c> → <c>TestTraceLog.AppendFault</c>). This line was logged with
    /// no exception, so it could not reach the trace <b>by construction</b> — while its quieter
    /// sibling, <c>"Compile failure for {HubPath}"</c>, passes <c>outcome.Error</c> and always
    /// does. The loudest statement this defect produces was the least durable one, and the
    /// documented detector pattern <c>PROCESS CANNOT EMIT</c> was a guaranteed zero on the sink
    /// the triage docs call authoritative. Passing the exception is the whole fix, and it is the
    /// same one #612 already applied to the sibling call three lines away.</para>
    ///
    /// <para>The <see cref="LogLevel.Information"/> branch is deliberately left as it is: an
    /// availability fact about one node is not an error, its level is a production cost contract,
    /// and it is not a statement about the process that anyone needs to find later.</para>
    /// </summary>
    /// <param name="logger">The pipeline's logger; <c>null</c> in the unit-test shape.</param>
    /// <param name="hubPath">The node whose compile aborted.</param>
    /// <param name="error">The terminal exception — never <c>null</c> on this path.</param>
    internal static void LogTerminalNonVerdict(ILogger? logger, string hubPath, Exception error)
    {
        // 🚨 ATTRIBUTION for the emit-dead case (#890). One poisoned process reports as up to ten
        // unrelated test names — 23 % of all distinct failing test names in the 08-22→08-29 sweep —
        // and each occurrence has cost a fresh, always-identical misdiagnosis. The canary already
        // KNOWS the process is the broken thing at the first throw; nothing said so in a form the
        // next reader could act on. This line is that statement, and it is deliberately louder than
        // its sibling: an Information line about one node does not describe a process that can no
        // longer compile anything, and every compile after it in this process will fail the same
        // way for the same reason.
        if (EmitPipeline.IsProcessEmitFailure(error.Data[EmitPipeline.EmitCanaryDataKey]))
            logger?.LogError(
                // The exception OBJECT, not just its message: it is the sole reason this record
                // reaches `_meshweaver-test-trace.log`, the one sink that does not depend on
                // whichever test happened to be running having FAILED. See the class remark above.
                error,
                "PROCESS CANNOT EMIT (#890) — the compile of {HubPath} aborted inside "
                + "Roslyn's emit, and the canary's control compilation (trivial, freshly "
                + "parsed, known-good) could not emit either. This says NOTHING about that "
                + "type's code: it is left at Unavailable, no verdict is recorded and the "
                + "park budget is untouched. 🚨 EVERY LATER COMPILE IN THIS PROCESS WILL "
                + "FAIL THE SAME WAY — attribute the failures that follow to this line, not "
                + "to the change under test, and do not re-diagnose them one by one. "
                + "Verdict: {Verdict}",
                hubPath, error.Data[EmitPipeline.EmitCanaryDataKey]);
        else
            logger?.LogInformation(
                "Compile for {HubPath} reached NO VERDICT ({Type}) — an availability fact, "
                + "not a compile failure: it does not count towards the park budget and the "
                + "type is left at Unavailable for the automatic re-drive to retry. {Error}",
                hubPath, error.GetType().Name, error.Message);
    }

    /// <summary>
    /// THE terminal stamp of a FAILED compile — the exact field set <see cref="RunCompile"/>'s
    /// write-back has always applied on failure, extracted for the same one-stamp-shape reason
    /// as <see cref="ApplyCompileSuccess"/>.
    ///
    /// <para>🚨 The status is <see cref="CompilationStatus.Error"/> — Roslyn's verdict — EXCEPT
    /// when the compile never ran because its SOURCE SET could not be established
    /// (<see cref="SourceDiscoveryUnavailableException"/>) or because a mesh address it had to
    /// read was RECYCLING for the reader's whole budget
    /// (<see cref="AddressRecyclingException"/> — a package-root hub's install-recycle wedging
    /// dispose is MeshWeaver#1701's trigger). Those are availability failures, so they stamp
    /// <see cref="CompilationStatus.Unavailable"/>: "the compile state could not be
    /// determined; nothing is known to be wrong with the source". Everything downstream already
    /// reads the two apart — the instance overlay drops "please correct the code",
    /// <c>EnsureCompileDispatched</c> re-dispatches on the next request, and the bake gate files it
    /// as unevaluated rather than as an image regression (issue #1218).</para>
    /// </summary>
    /// <param name="def">The definition being stamped.</param>
    /// <param name="result">The compile result, when one was produced.</param>
    /// <param name="error">The terminal exception, when the compile threw.</param>
    /// <param name="activityPath">The compile activity, when one was created.</param>
    /// <param name="modulesHash">The installed-module fingerprint half of the compile inputs.</param>
    /// <param name="nodeTypePath">
    /// 🚨 The NodeType's own path — the <c>$self</c> expansion root, and therefore what makes
    /// <see cref="NodeTypeDefinition.FailedSourceQueries"/> computable (#3903). A <c>null</c> here
    /// leaves that field NOT DETERMINED rather than empty: a stamp that could not measure the
    /// coverage must never look like one that measured it and found nothing wrong.
    /// </param>
    /// <param name="importRefusals">
    /// 🚨 #4469 — the source nodes the partition's IMPORT recorded as refused that explain this
    /// failure's unresolved names (<see cref="ImportRefusalDiagnosis.Explaining"/>), or
    /// <c>null</c> when the question was not asked / could not be answered. Same three-shape rule as
    /// <paramref name="nodeTypePath"/>'s coverage: null is NOT DETERMINED, never "none".
    /// </param>
    internal static NodeTypeDefinition ApplyCompileFailure(
        NodeTypeDefinition def,
        NodeCompilationResult? result,
        Exception? error,
        string? activityPath,
        string? modulesHash = null,
        string? nodeTypePath = null,
        System.Collections.Immutable.ImmutableList<ImportRefusal>? importRefusals = null,
        IReadOnlyDictionary<string, long>? consumedSources = null)
    {
        // 🚨 Measured against the set the compile CONSUMED — the result's own snapshot when it
        // resolved one, else the set the CALLER handed the compiler (a batch bake resolves its
        // sources fresh and a failing compile returns no result), else the node's recorded one —
        // the same evidence FailedBuildInputs uses, so the two halves of the record describe the
        // same compile.
        var consumed = result?.CompiledSources ?? consumedSources ?? def.CurrentSourceVersions;
        var unmatched = SourceCoverage.UnmatchedSourceQueries(
            def.Sources, nodeTypePath, consumed?.Keys.ToList());
        var declaredCount = def.Sources is { Count: > 0 }
            ? def.Sources.Count
            : CodeQueryResolver.DefaultSources.Count;
        var missingSources = SourceCoverage.Describe(
            nodeTypePath ?? "(unknown)", unmatched, declaredCount);

        // 🚨 #4469 — the MORE SPECIFIC of the two "your source set is short" findings, so it leads
        // when both fire: SourceCoverage says a declared query matched nothing; this names the exact
        // file, the import that could not write it, and the write path's own reason.
        var importRefused = ImportRefusalDiagnosis.Describe(importRefusals);
        var lead = importRefused is null
            ? missingSources
            : missingSources is null
                ? importRefused
                : $"{importRefused}\n{missingSources}";

        return def with
        {
            // 🚨 Terminal ⇒ no compile in flight (#3390). Missed by the first half of #3390
            // because the status here is a TERNARY, not the literal the guard matched on — the
            // guard now classifies the assigned expression instead of the spelling.
            DispatchedBuildInputs = null,
            CompilationStatus = IsAvailabilityNonVerdict(error)
                ? CompilationStatus.Unavailable
                : CompilationStatus.Error,
            // 🚨 The DIAGNOSIS LEADS (#3903). When a declared source query matched nothing, the
            // Roslyn diagnostics below it are about a source set SHORT of what the type declares —
            // and a reader who is not told that spends the investigation hunting the named symbols
            // through module surfaces that never carried them (measured: rbuergi/OperationRequest,
            // four days). Prefixed rather than replacing: the diagnostics are still the evidence.
            CompilationError = lead is null
                ? (error is CpuLaneExpiredException expiredSummary
                    ? expiredSummary.EnglishSummary
                    : SummarizeCompileError(result, error))
                : $"{lead}\n{SummarizeCompileError(result, error)}",
            // 🚨 #6195 review — a CPU-lane expiry is a platform sentence, so its keyed form rides
            // beside the English text and every status page renders it in the VIEWER's language
            // (KeyedTexts.Localize). Only when it is the whole error: a source-coverage lead in front
            // is not keyed, and then the English text renders verbatim, as for any unkeyed error.
            CompilationErrorText = lead is null && error is CpuLaneExpiredException expiredText
                ? System.Collections.Immutable.ImmutableList.Create(expiredText.ToKeyedText())
                : null,
            CompilationDiagnostics = result?.Diagnostics is { Count: > 0 } ds
                ? System.Collections.Immutable.ImmutableList.CreateRange(ds)
                : null,
            // 🚨 THE STRUCTURED HALF (#4469), under the same three-shape rule as
            // FailedSourceQueries: null when the question was not asked or could not be answered,
            // EMPTY when the import bookkeeping answered and explains nothing, non-empty when it
            // does. "I could not look" must never render as "an import lost nothing".
            CompilationImportRefusals = importRefusals,
            // #10356 — a compile ran, so the failure is the code's: a reason kept while the type
            // waited for a bundle is no longer why it does not serve.
            DeliveryHoldReason = null,
            LastCompilationActivityPath = activityPath,
            CompiledSources = null,
            // 🚨 THE STRUCTURED HALF of the same finding — null when it could not be determined,
            // EMPTY when every declared source query matched. See the property doc: those two must
            // never collapse into each other.
            FailedSourceQueries = unmatched,
            // 🚨 RECORD WHAT THE VERDICT WAS FORMED FROM (#1793). This is the one durable fact a
            // failure can leave behind — it writes no assembly coordinates and no framework stamp,
            // which is exactly why every automatic re-drive used to skip a never-compiled failure
            // forever. The source half is the snapshot the compile CONSUMED (the result's own set
            // when it resolved one, else the node's live snapshot), so an edit that lands while a
            // doomed compile is running still earns its own attempt.
            //
            // 🚨 #8529 — the set the compile CONSUMED, never the record's snapshot when the caller
            // knows better. CurrentSourceVersions is kept only by the type's OWN hub watcher; on a
            // pod whose bake is the only thing that ever touched the type it can lag the live source
            // set, and a token stamped from the lagging snapshot never equals the token the NEXT
            // pod's bake computes from its fresh discovery — so the standing-failure skip (see
            // IsStandingFailureCurrent) could never match and every pod re-compiled.
            FailedBuildInputs = BuildInputsToken(modulesHash, consumed),
            // The BUILD the verdict was formed on — the token's fw= is the stable compatibility
            // key and cannot tell two builds apart (see HasFailureFromOlderPlatform).
            FailedPlatformVersion = FailureStamp(LivePlatformVersion),
            // Clear the consumed release-requester on failure too — the failed request is
            // done; a fresh request must re-stamp it.
            RequestedReleaseBy = null,
            // Spent, like the requester — see ApplyCompileSuccess (#2818).
            RequestedReleaseForce = false,
            // The adopted build this request belonged to is gone (CompiledSources is cleared
            // above), so the request goes with it — see ApplyCompileSuccess (#1834).
            RequestedSourceStampAt = null
        };
    }

    /// <summary>
    /// Compile-and-write-back loop for one NodeType. Runs Roslyn via
    /// <see cref="IMeshNodeCompilationService.CompileAndGetConfigurations"/>,
    /// writes the outcome back to the NodeType's own MeshNode
    /// (<see cref="NodeTypeDefinition.CompilationStatus"/>,
    /// <see cref="NodeTypeDefinition.CompilationError"/>,
    /// <c>AssemblyLocation</c>,
    /// <see cref="NodeTypeDefinition.LastCompileSucceededAt"/>,
    /// <see cref="NodeTypeDefinition.LatestReleasePath"/>,
    /// <see cref="NodeTypeDefinition.CompiledSources"/>), and (best-effort)
    /// publishes the post-compile MeshNode onto the mesh change feed so other
    /// silos invalidate their caches.
    ///
    /// <para>Shared by two callers:
    /// <list type="number">
    ///   <item><see cref="InstallCompileWatcher"/> auto-triggers on
    ///     <see cref="CompilationStatus.Pending"/> — passes <paramref name="request"/> = null.</item>
    ///   <item>The <c>CreateReleaseRequest</c> handler in <c>MeshDataSource</c>
    ///     responds to a UI "Create Release" click — passes the delivery so
    ///     <c>CreateReleaseResponse</c> can be returned to the requester.</item>
    /// </list></para>
    /// </summary>

    /// <summary>
    /// Per-NodeType-hub handler for <see cref="DispatchCompileTrigger"/>. Runs on
    /// the hub's ActionBlock — the single-threaded actor for "this NodeType."
    /// Owns the Pending → Compiling transition + activity dispatch (or inline
    /// fallback). Status-based single-flight: if the OWN MeshNode already shows
    /// Compiling (a sibling trigger raced ahead), the handler no-ops.
    /// </summary>
    public static IMessageDelivery HandleDispatchCompile(
        IMessageHub hub, IMessageDelivery<DispatchCompileTrigger> request)
    {
        var hubPath = hub.Address.Path;
        var logger = hub.ServiceProvider.GetRequiredService<ILoggerFactory>()
            .CreateLogger("MeshWeaver.Graph.CompileWatcher");
        var workspace = hub.GetWorkspace();
        var compilationService = hub.ServiceProvider.GetRequiredService<IMeshNodeCompilationService>();
        var pendingNode = request.Message.PendingNode;

        logger.LogInformation(
            "[COMPILE-TRACE] HandleDispatchCompile: ENTERED on {HubPath}",
            hubPath);

        // Atomic Pending → Compiling transition. ActionBlock serialises
        // messages so two DispatchCompileTriggers cannot run in parallel —
        // the second sees Status=Compiling and the Update lambda short-circuits.
        var weTransitioned = false;
        workspace.GetMeshNodeStream().Update(curr =>
            {
                if (curr.Content is not NodeTypeDefinition def) return curr;
                if (def.CompilationStatus != CompilationStatus.Pending) return curr;
                weTransitioned = true;
                return curr with
                {
                    Content = def with
                    {
                        CompilationStatus = CompilationStatus.Compiling,
                        LastCompileStartedAt = DateTimeOffset.UtcNow
                    }
                };
            })
            .Take(1)
            .Subscribe(
                compilingSnapshot =>
                {
                    if (!weTransitioned)
                    {
                        logger.LogInformation(
                            "[COMPILE-TRACE] HandleDispatchCompile: status already past Pending on {HubPath} — skipping dispatch",
                            hubPath);
                        return;
                    }

                    var snapshot = compilingSnapshot ?? pendingNode;
                    logger.LogInformation(
                        "[COMPILE-TRACE] HandleDispatchCompile: running compile INLINE (reactive) for {HubPath}",
                        hubPath);
                    // Run the compile INLINE on this NodeType hub — fully reactive, no
                    // waiting. The previous shape created an _Activity node and posted
                    // a cross-hub RunCompileRequest to its address; RouteMessage resolves
                    // a path ONCE with no retry/fallback, so a just-created _Activity hub
                    // is not yet routable → the request is dropped → the compile never
                    // runs → status stuck Compiling → HandleCreateRelease's
                    // AwaitCompilationSettled never settles → CreateReleaseRequest hangs.
                    // RunCompile writes the terminal parent status on OWN (no routing)
                    // and creates the activity MeshNode complete in one shot (no patch
                    // to a not-yet-routable node), so there is no cross-hub dispatch to
                    // race. Roslyn itself runs on the Compile IoPool inside
                    // CompileAndGetConfigurations, so the hub action block stays
                    // responsive.
                    RunCompile(workspace, hub, compilationService, snapshot, request: null);
                },
                ex => logger.LogWarning(ex,
                    "[COMPILE-TRACE] HandleDispatchCompile: Pending→Compiling Update faulted for {HubPath}",
                    hubPath));

        return request.Processed();
    }

    public static void RunCompile(
        IWorkspace workspace,
        IMessageHub hub,
        IMeshNodeCompilationService compilationService,
        MeshNode pendingNode,
        IMessageDelivery<CreateReleaseRequest>? request,
        IReadOnlyList<MeshNode>? sourcesOverride = null)
    {
        var hubPath = hub.Address.Path;
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.CompileWatcher");
        var meshService = hub.ServiceProvider.GetService<IMeshService>();
        // 🚨 Compile ALWAYS runs under System. It reads source files across the mesh
        // and writes the _Activity progress node + the NodeType's own status. The
        // deferred pipelines below SUBSCRIBE after HandleDispatchCompile's delivery
        // scope has cleared (the flip-Compiling Update callback fires post-Finally),
        // so the ambient AccessContext is already gone — capturing it would carry
        // null and the activity writes would be RLS-denied (the activity never lands →
        // progress readers NotFound-storm). Each deferred pipeline RE-ESTABLISHES
        // System at its own subscribe via Observable.Using(ImpersonateAsSystem):
        // ImpersonateAsSystem sets System UNCONDITIONALLY (it doesn't read the ambient),
        // so it survives the cleared scope, and System (Permission.All) can never be
        // denied. This is the StaticRepoImporter pattern. See AccessContextPropagation.md.
        var accessService = hub.ServiceProvider.GetService<AccessService>();

        // 🚨 THE SETTLE'S SURVIVOR (#5358). Everything that happens after a SUCCESSFUL compile —
        // the release create, the post-condition's re-cut, the activity's terminal write, the
        // compile-state stamp — outlives the NodeType hub it was started on: the settle is a
        // detached subscription, and a compile's success is exactly what gets a NodeType hub
        // recycled. So nothing in it is resolved out of `hub`'s scope (closed once that hub has
        // finished disposing) and no reply it waits for is addressed to `hub` (cancelled with
        // HubDisposedBeforeResponseException at that hub's Quiescing cut-off, although the create
        // lands). The mesh's node-operation hub is hosted by the mesh hub and outlives every
        // per-node hub; see NodeTypeBuildState.ReleaseIssuingHub and
        // Doc/Architecture/DisposedScopeAndDyingHubs.
        //
        // 🚨 RESOLVED PER USE, never held (review on #5459). The node-operation hub is itself
        // retire-and-replaceable (#5136): a recycle or wedge can take THIS instance down and the
        // next lookup mints a successor, which a reference captured at compile start would never
        // see — the settle can run seconds later, and holding the instance would recreate the very
        // dead-scope failure this moves away from. ReleaseIssuingHub is a registry lookup, so each
        // leg below asks it again at the moment it runs, exactly as MeshService revalidates its
        // cached issuing hub (UsableIssuingHub).
        IMessageHub SettleHub() => NodeTypeBuildState.ReleaseIssuingHub(hub);

        // 🅿️ Record this real Roslyn kick-off in the park registry. A parked (broken) type
        // holds at its small attempt count instead of climbing on every access — the
        // observable proof the failure is bounded. The terminal write-back below parks the
        // type (and notifies) on failure, or clears the park on success.
        var parkRegistry = hub.ServiceProvider.GetService<NodeTypeCompileParkRegistry>();
        parkRegistry?.RecordAttempt(hubPath);

        // Activity Control Plane — THE official progress mechanism. Create the
        // compile activity UP FRONT (canonical uppercase _Activity, satellite
        // routing + Releases query) so compile progress is observable via the
        // activity node's stream (workspace.GetMeshNodeStream(activityPath)) — the
        // GUI Releases pane and any diagnosis read it there, NOT logs.
        //
        // 🚨 ROOT-CAUSE GUARD (the `_Activity/compile-*` resubscribe storm). The
        // activity create is PROVISION-ORDERED and OBSERVED, and we stamp
        // LastCompilationActivityPath on the NodeType ONLY when the create actually
        // landed — never a phantom path. The old code created the activity
        // fire-and-forget (swallowing the failure at Debug) with no
        // EnsurePartitionProvisioned ordering, then stamped LastCompilationActivityPath
        // UNCONDITIONALLY. On a not-yet-provisioned partition schema the create faulted
        // (42P01) and was swallowed, yet the NodeType still advertised the never-created
        // `compile-<ts>` path. Every reader of that NodeType — the per-NodeType hub's own
        // activity-control-plane read (streamCache.GetStream IsOwn → routes a
        // SubscribeRequest, BYPASSING the MeshNodeStreamCache negative-cache breaker), the
        // GUI CompileProgressIndicator's in-flight SubscribeToActivity, the
        // NodeTypeLayoutAreas.Progress embed — then subscribed to that phantom path, each
        // routing a SubscribeRequest → RoutingGrain → endless `[ROUTE] NotFound` for a FEW
        // specific compile-<ts> paths (the prod storm). Reading/subscribing a node that
        // does not exist is the defect — so we only ever advertise a path we created.
        // Provision is reactive + pooled + promise-cached (no-op when already provisioned —
        // EnsurePartitionProvisioned, the sanctioned pattern StaticRepoImporter uses); the
        // create is bounded so a hung owner can never block the compile (we fall back to a
        // null path — the compile still runs, just without an activity surface).
        var activityId = $"compile-{DateTime.UtcNow:yyyyMMddHHmmssfff}{Guid.NewGuid():N}";
        var activityNamespace = $"{hubPath}/_Activity";
        var activityPath = $"{activityNamespace}/{activityId}";
        var partition = hubPath.Split('/', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } segs
            ? segs[0]
            : hubPath;
        var partitionProviders = hub.ServiceProvider.GetServices<IPartitionStorageProvider>().ToArray();
        var provisioned = partitionProviders.Length == 0 || string.IsNullOrEmpty(partition)
            ? Observable.Return(System.Reactive.Unit.Default)
            : InlineRxOperators.MergeInline(partitionProviders.Select(p => p.EnsurePartitionProvisioned(partition)))
                .ToList().Select(_ => System.Reactive.Unit.Default);

        // Cold, SHARED observable resolving to the activity path on a confirmed create,
        // or null when no IMeshService is present / the create fails / it doesn't land
        // within the bound. Replay(1).AutoConnect(1): the create's side effect runs ONCE
        // on the first subscribe and its result is buffered, so BOTH the Compiling-flip
        // and the compile pipeline (which subscribes on the pool via SubscribeOn, possibly
        // after the flip's Take(1) already completed) observe the SAME resolved value
        // without re-running the create and without depending on an exact subscriber count.
        var activityPathObservable = (meshService is null
            ? Observable.Return<string?>(null)
            : provisioned
                .SelectMany(_ => meshService.CreateNode(new MeshNode(activityId, activityNamespace)
                {
                    Name = $"Compile {hubPath}",
                    NodeType = GraphNodeTypeNames.Activity,
                    MainNode = hubPath,
                    State = MeshNodeState.Active,
                    Content = new ActivityLog(ActivityCategory.Compilation)
                    {
                        Id = activityId,
                        HubPath = hubPath,
                        Status = ActivityStatus.Running,
                        Messages = System.Collections.Immutable.ImmutableList.Create(
                            new LogMessage($"Compile started for {hubPath}", LogLevel.Information)
                                .WithKey("activity.compile.started", ("path", hubPath)),
                            new LogMessage("Invoking compiler…", LogLevel.Information)
                                .WithKey("activity.compile.invoking"))
                    }
                }))
                .Take(1)
                .Select(_ => (string?)activityPath)
                // Bound: a hung owner must NEVER block the compile. On timeout/fault emit
                // null — the compile proceeds with no activity surface (best-effort
                // observability), and crucially the NodeType never advertises an
                // un-created path that would storm the router.
                .Timeout(TimeSpan.FromSeconds(10), Observable.Return<string?>(null))
                .Catch<string?, Exception>(ex =>
                {
                    logger?.LogDebug(ex,
                        "Compile: activity create failed for {HubPath} (best-effort) — " +
                        "LastCompilationActivityPath stays null so no reader subscribes to a phantom node",
                        hubPath);
                    return Observable.Return<string?>(null);
                }))
            .Replay(1)
            // 🚨 OWNED by the NodeType hub, not a bare AutoConnect(1). The compile pipeline below
            // subscribes on the pool (SubscribeOn), so the FIRST subscriber — the one whose
            // Connect() runs this create against hub.ServiceProvider — can land after the hub has
            // torn down; a bare connect would then resolve the mesh service from a closed scope,
            // swallow the ObjectDisposedException in the Catch above and run Roslyn for a hub that
            // no longer exists. The hub's ShutDown releases the connection instead, and a
            // subscriber arriving after that terminates — the compile subscription's error arm
            // logs it as the faulted compile it is.
            .AutoConnectOwnedBy(hub, $"{nameof(RunCompile)}({hubPath})");

        // Flip the parent NodeType to Compiling, stamping the ACTUAL activity path (or
        // null when the create didn't land). The stamp follows the create — it is never
        // a path that does not exist.
        //
        // 🚨 It does NOT re-mint LastCompileStartedAt (#2895). HandleDispatchCompile's
        // Pending → Compiling compare-and-swap — the ONLY caller of RunCompile, and the
        // transition this field's contract names ("stamped on the Pending → Compiling
        // transition", DynamicTypePreWarmer.SourcesMovedDuringCompile) — stamped it moments
        // ago. Re-stamping here moved the recorded start forward past the activity-node
        // create, a step bounded at TEN SECONDS below: every source written inside that
        // window then read as older than the compile, which is exactly the torn-snapshot
        // evidence SourcesMovedDuringCompile exists to surface, silently discarded. And
        // because a fresh timestamp can never equal the persisted one, it also denied this
        // write UpdateOwn's no-op gate on the runs where the activity path did not change,
        // minting a node version — and a fan-out to every reader — for no observable fact.
        // A caller that reaches RunCompile without that CAS (none today; the method is
        // public) still gets a start stamp: the fallback below mints one whenever the node
        // is not already carrying a Compiling claim's own.
        Observable.Using(
                () => accessService?.ImpersonateAsSystem() ?? (IDisposable)System.Reactive.Disposables.Disposable.Empty,
                _ => activityPathObservable
                    .Take(1)
                    .SelectMany(resolvedActivityPath => workspace.GetMeshNodeStream().Update(curr =>
                        curr.Content is NodeTypeDefinition def
                            ? curr with
                            {
                                Content = def with
                                {
                                    CompilationStatus = CompilationStatus.Compiling,
                                    LastCompileStartedAt = StartOfThisCompileClaim(def),
                                    LastCompilationActivityPath = resolvedActivityPath
                                }
                            }
                            : curr)))
            .Subscribe(
                _ => { },
                ex => logger?.LogWarning(ex,
                    "Compile: failed to flip status to Compiling for {HubPath}", hubPath));

        if (request is not null)
            hub.Post(new CreateReleaseResponse(true), o => o.ResponseFor(request));

        // 🚨 Subscribe the compile OFF the NodeType hub's action block. RunCompile is
        // invoked inline (HandleDispatchCompile → flip-Compiling Update → Subscribe), so
        // without this the compile pipeline's source GetSources / GetMeshNodeStream
        // SYNCED subscriptions open on the action-block thread that is mid-handler — the
        // subscribe-on-the-blocked-hub race (see synced-query-thread-hub note). The
        // compile leaf is provably sound when subscribed off-hub (CompileLeafStabilityTest:
        // 8/8 emit); the kickoff stall ("Invoking compiler", no outcome) only appears on
        // the inline path. SubscribeOn moves the whole subscribe to the pool so the action
        // block stays free to service those synced handshakes. Order isn't a concern here
        // — this is a single self-contained compile, not cross-message FIFO.
        //
        // 🚨 Resolve the activity path BEFORE Roslyn (SelectMany off the bounded
        // activityPathObservable) so the terminal write stamps the SAME confirmed path
        // (or null) the Compiling-flip used — never an un-created path.
        var sub = Observable.Using(
                () => accessService?.ImpersonateAsSystem() ?? (IDisposable)System.Reactive.Disposables.Disposable.Empty,
                _ => activityPathObservable.Take(1)
                    .SelectMany(resolvedActivityPath => compilationService
                        .CompileAndGetConfigurations(pendingNode, sourcesOverride)
                        .Take(1)
                        .Select(result => new CompileOutcome(result, null, pendingNode, resolvedActivityPath))
                        .Catch<CompileOutcome, Exception>(ex =>
                            Observable.Return(new CompileOutcome(null, ex, pendingNode, resolvedActivityPath)))
                        // 🚨 TOTALITY guard — this subscription is the ONLY component that can
                        // settle the Compiling status it just flipped, so its termination MUST
                        // produce exactly one outcome. An EMPTY completion (an upstream stage
                        // completed without emitting — the silent twin of the hung-snapshot
                        // wedge) previously fell through Subscribe(onNext, onError) with NO
                        // terminal write: the NodeType stayed Compiling forever and every later
                        // trigger no-oped (memex-cloud 2026-07-20, Store/Plugin). Synthesize a
                        // terminal error outcome so the state machine ALWAYS settles — the same
                        // completion-guard contract MeshQuery.MergeProviderObservables enforces
                        // for provider Initials ("every Query observable must emit exactly one
                        // Initial" ⇒ "every dispatched compile reaches exactly one terminal
                        // status").
                        .DefaultIfEmpty(new CompileOutcome(null, new InvalidOperationException(
                            $"Compile pipeline for '{hubPath}' completed without producing an outcome — "
                            + "an upstream stage (source snapshot / include resolution / Roslyn bridge) "
                            + "terminated empty. This is a framework defect surfaced as a terminal "
                            + "compile failure so the NodeType cannot wedge at Compiling; retry via the "
                            + "Compile button / a fresh RequestedReleaseAt."), pendingNode, resolvedActivityPath)))
                    .SubscribeOn(System.Reactive.Concurrency.TaskPoolScheduler.Default))
            .Subscribe(
                outcome =>
                {
                    var ok = outcome.Error is null
                        && !string.IsNullOrEmpty(outcome.Result?.AssemblyLocation);

                    // 🅿️ Park / un-park on the terminal compile outcome. On success, clear any
                    // parked failure so a fixed type recompiles cleanly. On failure, park the
                    // type (bounded + terminal) and emit one user notification — so the broken
                    // type serves its cached error WITHOUT re-running Roslyn on every later
                    // access (the recompile-storm wedge). A deterministic source error (Roslyn
                    // diagnostics / CompilationException, or a clean "no assembly" outcome with
                    // no infra exception) parks immediately; a non-deterministic infra fault is
                    // retried up to the registry's bound, then parked. The release requester
                    // (RequestedReleaseBy, set by the Compile-gated Create Release action) is the
                    // bell to notify; a System first-build / seed compile has none → the
                    // notification becomes a satellite of the failing type instead.
                    //
                    // 🚨 …EXCEPT an AVAILABILITY non-verdict, which is not a compile failure at all
                    // and must never consume the park budget (#1701). `SourceDiscoveryUnavailable`
                    // and `AddressRecycling` both mean the compile never REACHED a verdict — the
                    // source set could not be established, or a mesh address the compile reads was
                    // recycling for the reader's whole budget. `ApplyCompileFailure` already stamps
                    // those as `CompilationStatus.Unavailable` rather than `Error`, precisely
                    // because they say nothing about the code. Feeding them to `OnCompileFailed`
                    // threw that distinction away one layer down: the registry only receives a
                    // string plus `deterministic:false`, so three recycling reads in a row parked
                    // the type — and a parked type is then re-settled by the watcher's park
                    // short-circuit as `CompilationStatus.Error`, the "compile=FAILED(Error)"
                    // verdict #1701 reports for all 33 types of a package whose ROOT was merely
                    // recycling. Worse, the only automatic un-park is "the SOURCES changed", and a
                    // recycle changes no source — so the park was permanent until someone pressed
                    // Compile. Not counting it is the fix: the type stays `Unavailable`, which the
                    // failed-verdict re-drive treats as stale and retries under its own bounds.
                    if (parkRegistry is not null)
                    {
                        if (ok)
                            parkRegistry.OnCompileSucceeded(hubPath);
                        else if (IsAvailabilityNonVerdict(outcome.Error))
                        {
                            // Both no-verdict shapes report through ONE extracted, assertable
                            // funnel — the #890 attribution line has to carry the exception object
                            // or it reaches no durable CI sink at all. See LogTerminalNonVerdict.
                            LogTerminalNonVerdict(logger, hubPath, outcome.Error!);
                        }
                        else
                        {
                            var hasRoslynErrors =
                                (outcome.Result?.Log?.Errors() is { Count: > 0 })
                                || (outcome.Result?.Diagnostics is { Count: > 0 });
                            var deterministic = outcome.Error is null
                                || outcome.Error is CompilationException
                                || hasRoslynErrors;
                            var parkError = outcome.Error?.Message
                                ?? (outcome.Result?.Log?.Errors() is { Count: > 0 } perr
                                    ? string.Join("; ", perr.Select(m => m.Message))
                                    : "Compilation produced no assembly");
                            var pendingDef = outcome.PendingNode.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
                            var requestedBy = pendingDef?.RequestedReleaseBy;
                            // 🅿️ Capture the exact source snapshot this compile consumed (from the
                            // failed result; fall back to the node's live CurrentSourceVersions) and
                            // park it WITH the failure. A later edit that changes the snapshot then
                            // auto-un-parks + recompiles (ShouldRetryForSourceChange in the sources
                            // watcher) — "retry only if the sources changed".
                            var failedSources = outcome.Result?.CompiledSources ?? pendingDef?.CurrentSourceVersions;
                            parkRegistry.OnCompileFailed(
                                hub, hubPath, parkError, deterministic, requestedBy, failedSources, logger);
                        }
                    }

                    // The CONFIRMED activity path (or null when the create didn't land).
                    // Everything below stamps / writes against this — never an un-created
                    // node, so no reader can subscribe to a phantom `compile-*` path.
                    var resolvedActivityPath = outcome.ActivityPath;

                    // 🚨 Release create is OBSERVED + BOUNDED (same guard as the activity
                    // create): TryCreateReleaseNode emits the path only after the create
                    // LANDED, or null on timeout/fault. The terminal write below runs in
                    // its OnNext, so LatestReleasePath is never stamped with a path that
                    // does not exist yet — a reader following the field right after the
                    // Ok write used to hit a hard path-resolution NotFound (the
                    // NodeTypeReleaseGateTest 2-core flake).
                    var releasePathObservable = ok
                        ? NodeTypeBuildState.TryCreateReleaseNode(
                            hub, hubPath, outcome.Result!, outcome.PendingNode, resolvedActivityPath, logger)
                        // 🚨 NOT-ATTEMPTED, not failed (#5057). A compile that produced no assembly
                        // was never asked to release anything, and the post-condition below must not
                        // be told a create failed when none was made.
                        : Observable.Return(NodeTypeBuildState.ReleaseCreateOutcome.NotAttempted);

                    releasePathObservable
                        .Take(1)
                        // 🚨 Same totality guard as the compile pipeline above: the terminal
                        // Status write below runs in THIS OnNext — a release-create observable
                        // that completed empty would silently skip it and wedge the NodeType at
                        // Compiling. TryCreateReleaseNode is bounded (a reasoned failure on
                        // timeout/fault) by contract; DefaultIfEmpty makes the write unconditional
                        // even if that contract is ever violated — and says so rather than producing
                        // a null indistinguishable from a refusal (#5057).
                        .DefaultIfEmpty(NodeTypeBuildState.ReleaseCreateOutcome.Failed(
                            "the release create completed without emitting — the pipeline's "
                            + "exactly-once contract was violated"))
                        // 🚨 THE POST-CONDITION (#781), checked where the compile SETTLES — the one
                        // moment at which "does a release name the build this node is about to
                        // advertise?" is answerable from facts all in hand. A consumed request whose
                        // release did not land leaves LatestReleasePath on the PREVIOUS build and
                        // nothing ever revisits it: status Ok, sources current, an assembly built, a
                        // release path present — and every instance binding yesterday's bytes. The
                        // remedy re-cuts from the bytes this compile just produced (no recompile,
                        // under System) and is loud either way. Also totality-safe: exactly one
                        // emission, never a fault.
                        .SelectMany(firstAttempt => ok
                            ? ReleasePostCondition.Restore(
                                hub, hubPath, outcome.Result!, outcome.PendingNode,
                                resolvedActivityPath, firstAttempt, logger)
                            : Observable.Return(
                                new ReleasePostCondition.Settle(firstAttempt.ReleasePath, null)))
                        // 🚨 #4469 — THE JOIN POINT. A failure on an unresolved NAME asks the
                        // partition's import bookkeeping whether it lost the file that would have
                        // defined it, so the operator who lands on the compile error is told about
                        // the import instead of hunting a symbol that is plainly in git. Bounded,
                        // total and never faulting by contract, and it costs no read at all unless
                        // the failure is of that one shape — so the terminal status write below
                        // cannot be delayed or lost by asking. A success asks nothing: there are no
                        // unresolved names for a refusal to be the reason for.
                        .SelectMany(settle => ok
                            ? Observable.Return<System.Collections.Immutable.ImmutableList<ImportRefusal>?>(null)
                                .Select(refusals => (Settle: settle, Refusals: refusals))
                            : ImportRefusalDiagnosis.ForFailedCompile(
                                    hub, hubPath, outcome.Result?.Diagnostics,
                                    SummarizeCompileError(outcome.Result, outcome.Error), logger)
                                .Select(refusals => (Settle: settle, Refusals: refusals)))
                        .Subscribe(joined =>
                    {
                    var settle = joined.Settle;
                    // null ⇒ NOT DETERMINED (not asked, no bookkeeping, or the read did not come
                    // back); EMPTY ⇒ asked and nothing explains these names. Never collapsed.
                    var importRefusals = joined.Refusals;
                    var newReleasePath = settle.ReleasePath;
                    // Terminal writes run under System — same rule as every other
                    // deferred pipeline in RunCompile (the ambient scope from the
                    // compile subscription does not flow into this create-response
                    // callback thread).
                    using var terminalScope = accessService?.ImpersonateAsSystem();

                    // Write the FULL compile log + terminal status to the activity
                    // node (the official progress surface) in ONE atomic update:
                    // CompileCore's diagnostics, the Roslyn produced/failed line, and
                    // the release outcome. Cross-hub, best-effort from this hub — the
                    // GUI Releases pane / diagnosis read it via the activity stream.
                    var activityMessages =
                        System.Collections.Immutable.ImmutableList.CreateBuilder<LogMessage>();
                    // A refused publication carries the compile's transcript on the exception —
                    // Roslyn DID run, and its warnings belong on the activity beside the refusal.
                    var transcript = outcome.Result?.Log
                        ?? (outcome.Error as AssemblyPublicationException)?.Log;
                    if (transcript is { } compileLog && compileLog.Messages.Count > 0)
                        activityMessages.AddRange(compileLog.Messages);
                    if (ok)
                        activityMessages.Add(new LogMessage(
                            $"Roslyn produced assembly at: {outcome.Result!.AssemblyLocation}",
                            LogLevel.Information)
                            .WithKey("activity.compile.assemblyProduced",
                                ("location", outcome.Result!.AssemblyLocation)));
                    else
                    {
                        // 🚨 #4469 — THE LINE AN OPERATOR READS, IN THEIR OWN LANGUAGE, and it goes
                        // FIRST: the diagnostics below it are about a file the mesh does not hold,
                        // and a reader told that afterwards has already started debugging the wrong
                        // thing. It is emitted only where a refusal is RECORDED for a source node
                        // whose identifier this failure could not resolve — never on "the read did
                        // not answer", which is exactly the difference between naming a cause and
                        // inventing one. The catalog key carries the fact; the path and the reason
                        // ride as ARGUMENTS, because neither is translatable (#3236).
                        if (importRefusals is { Count: > 0 } explained)
                        {
                            var refusedPaths = string.Join("; ", explained
                                .Select(r => r.Reason is { Length: > 0 } reason
                                    ? $"{r.NodePath} ({reason})"
                                    : r.NodePath));
                            activityMessages.Add(new LogMessage(
                                $"⚠ {explained.Count} source node(s) this compile needs were REFUSED "
                                + "by an import of this partition, so the mesh does NOT hold them — "
                                + "the unresolved name(s) below are missing FILES, not missing "
                                + $"modules: {refusedPaths}. Fix the source file in the repository "
                                + "and re-import.",
                                LogLevel.Error)
                                .WithKey("activity.compile.importRefusedSources",
                                    ("count", explained.Count), ("paths", refusedPaths)));
                        }
                        // 🚨 Say WHICH failure this is. "Roslyn failed" in front of a source
                        // snapshot that never answered is the log-line version of the #1218 bug:
                        // Roslyn was never invoked, so a reader (or an operator reading a stalled
                        // rollout's activity log) must not be told it rejected anything.
                        // The LEAD is the sentence this code owns, so it carries the catalog key;
                        // the detail after the colon is Roslyn's own text, which no catalog can hold
                        // and which therefore rides as an ARGUMENT (#3236).
                        // 🚨 #6195 review — a CPU-lane expiry is platform prose end to end (no Roslyn
                        // text in it), so it is one keyed sentence per phase with every reading as a
                        // named argument; splicing its English Message into {detail} handed a German
                        // viewer a German lead and an English explanation.
                        if (outcome.Error is CpuLaneExpiredException laneExpired)
                            activityMessages.Add(laneExpired.ToActivityMessage());
                        else
                        {
                            var (failureLead, failureLeadKey) = CompileFailureLead(outcome.Error);
                            var failureDetail = outcome.Error?.Message
                                ?? (outcome.Result?.Log?.Errors() is { Count: > 0 } errs
                                    ? string.Join("; ", errs.Select(m => m.Message))
                                    : "Compilation produced no assembly");
                            activityMessages.Add(new LogMessage(
                                $"{failureLead}: {failureDetail}",
                                LogLevel.Error)
                                .WithKey(failureLeadKey, ("detail", failureDetail)));
                        }
                        // 🚨 Non-Roslyn abort (an infrastructure exception escaping the compile
                        // pipeline — NOT a CompilationException, whose message already carries the
                        // full diagnostics): record the exception TYPE + STACK on the activity log.
                        // Reducing the fault to `.Message` everywhere made the recurring CI
                        // first-compile "Object reference not set to an instance of an object"
                        // (#612, PR-884 run 31153582625) UNDIAGNOSABLE — no sink anywhere carried
                        // the throw site. The activity log is THE official diagnosis surface;
                        // faults must reach it whole (wedges-to-zero).
                        // A lane expiry is a timer, not a throw site: its stack says nothing, and its
                        // readings are already on the keyed line above.
                        if (outcome.Error is not null and not CompilationException and not CpuLaneExpiredException)
                            activityMessages.Add(new LogMessage(
                                $"Compile aborted by {outcome.Error.GetType().FullName}:\n{outcome.Error}",
                                LogLevel.Error)
                                .WithKey("activity.compile.aborted",
                                    ("exceptionType", outcome.Error.GetType().FullName),
                                    ("detail", outcome.Error.ToString())));
                    }
                    if (newReleasePath is not null)
                        activityMessages.Add(new LogMessage(
                            $"Release created: {newReleasePath}", LogLevel.Information)
                            .WithKey("activity.compile.releaseCreated", ("path", newReleasePath)));
                    // The post-condition's verdict belongs on the OFFICIAL diagnosis surface, not
                    // only in a log sink — a stale release is invisible everywhere else (#781).
                    // 🚨 KEYED, so a German viewer reads it in German (#3236 / review on #5057). The
                    // entry arrives carrying its own catalog key, args and level — it used to be
                    // wrapped in a bare `new LogMessage(string, …)` here, which renders its English
                    // interpolation to every viewer forever.
                    if (settle.Diagnosis is { } diagnosis)
                        activityMessages.Add(diagnosis);
                    NodeTypeCompilationActivity.Complete(SettleHub(), resolvedActivityPath,
                        ok ? ActivityStatus.Succeeded : ActivityStatus.Failed,
                        activityMessages.ToImmutable(), logger!);

                    // The owner prunes its own compile history as it writes the newest record:
                    // keep the newest N plus the last failure (CompileActivityRetention). Without
                    // this every compile left one more `_Activity/compile-*` node forever, and a
                    // recursive delete of the type paid a leaf round-trip for each of them.
                    // Issued off SettleHub() for the same reason as the write above: the NodeType
                    // hub may be recycled by this very compile's release.
                    if (resolvedActivityPath is not null)
                        CompileActivityRetention.Prune(SettleHub(), hubPath, resolvedActivityPath, logger)
                            .Subscribe(
                                _ => { },
                                ex => logger?.LogWarning(ex,
                                    "Compile-activity retention for {HubPath} faulted; its activities "
                                    + "stay until the next compile prunes them", hubPath));

                    // 🚨 #3478 — THE ACTIVATION PATH'S HALF OF THE JOIN POINT. This is the same
                    // compile-state stamp the batch bake writes (the field-sets are literally
                    // shared — ApplyCompileSuccess / ApplyCompileFailure), so it carries the same
                    // identity into the same shared record and is gated the same way: a process
                    // that failed its own validation must not put CompiledFrameworkVersion /
                    // CompiledModulesHash / assembly coordinates into a node the other replicas
                    // follow. Held while the verdict is still forming, released when it passes,
                    // never written when it does not — and a straight pass-through on every host
                    // that has not armed the bake readiness gate.
                    //
                    // Built inside a FACTORY so a refused stamp never even mints the
                    // RequireSubscribeObservable: constructing one and dropping it would log a
                    // never-subscribed warning about a write we deliberately did not make.
                    var admission = SettleHub().ServiceProvider.GetService<MeshPublicationGate>();
                    // 🚨 …and the PROCESS-LOCAL half, published BEFORE the (possibly withheld)
                    // stamp. The bake gate's regression retraction (#1214) asks "has this
                    // condemned type since built on THIS image?" and used to read the shared
                    // record as a proxy for that local fact. On a refused pod the record can no
                    // longer move, so without this signal a regression formed against a
                    // half-applied content update would hold the rollout until a human noticed —
                    // trading one outage class for another. Recorded whether or not the stamp is
                    // published, because the compile is what it attests to.
                    if (ok)
                        SettleHub().ServiceProvider.GetService<LocalNodeTypeBuilds>()
                            ?.RecordUsableBuild(hubPath);
                    // #3583 requirement 3 — set inside the stamp lambda when a delivery hold is
                    // lifted by THIS compile, emitted after the write lands.
                    BuildDeliveryHold.DeliveryEvent? lifted = null;
                    NodeTypeDefinition? liftedDef = null;
                    // Whether the stamp lambda actually wrote THIS build's success stamp — false for
                    // the guarded no-op (the content stopped being a NodeTypeDefinition), whose saved
                    // node is an unrelated version the edges must not be published under.
                    var successStamped = false;
                    // 🚨 THE STAMP IS ADDRESSED TO THE NODE, NOT TO AN ACTIVATION (#5358). While
                    // the hub the compile settled on still serves, the stamp is its own-node write,
                    // exactly as before — the lambda runs against the owner's live state, which the
                    // #4280 moved-sources check below depends on. Once that hub is winding down —
                    // the case this settle now survives, because its release create is issued from
                    // the mesh's node-operation hub and no longer dies with it — its workspace can
                    // commit nothing, and a write into it is lost without a word. Then the stamp
                    // goes to the NODE by path from the survivor, and routing delivers it to the
                    // owner's next activation: the build this compile produced, and the release it
                    // cut, reach the record instead of evaporating with the hub.
                    MeshNodeStreamHandle StampTarget() =>
                        hub is { IsDisposing: false, RunLevel: <= MessageHubRunLevel.Started }
                            ? workspace.GetMeshNodeStream()
                            : SettleHub().GetMeshNodeStream(hubPath);
                    // The failure stamp over a given definition, and whether it is FINAL: one formed
                    // under a source set the live one has moved past is re-driven (#4280, below).
                    NodeTypeDefinition Failed(NodeTypeDefinition def, string? modulesHash) =>
                        ApplyCompileFailure(def, outcome.Result, outcome.Error, resolvedActivityPath,
                            modulesHash, hubPath, importRefusals);
                    bool FailureIsSuperseded(NodeTypeDefinition def) =>
                        !IsAvailabilityNonVerdict(outcome.Error)
                        && NodeTypeCompileParkRegistry.SourcesMovedSince(
                            outcome.Result?.CompiledSources, def.CurrentSourceVersions);
                    // 🚨 #10268 — the process-local half for a FAILURE, for the reason given at
                    // RecordUsableBuild above: the stamp below may be held until the bake passes, and
                    // the bake is waiting for this very answer. So it cannot come out of the stamp's
                    // own update: it is classified over the live record as it stands NOW. Sources that
                    // move after this are the ordinary "changed after the verdict", exactly as they
                    // are after a written Error; the held stamp re-reads them when it is released.
                    if (!ok && SettleHub().ServiceProvider.GetService<LocalNodeTypeBuilds>() is { } localBuilds)
                        StampTarget().Take(1).Subscribe(
                            live =>
                            {
                                if (live?.ContentAs<NodeTypeDefinition>(SettleHub().JsonSerializerOptions, logger) is { } def
                                    && !FailureIsSuperseded(def))
                                    localBuilds.RecordFailedBuild(live with
                                    {
                                        Content = Failed(def,
                                            SettleHub().ServiceProvider.GetService<InstalledModulesFingerprint>()?.Hash),
                                    });
                            },
                            ex => logger?.LogWarning(ex,
                                "Compile: could not announce the failure of {HubPath} on this process; a bake "
                                + "waiting for it hears it from the record, or times out", hubPath));
                    IObservable<MeshNode> StampCompileState() =>
                    StampTarget().Update(curr =>
                    {
                        // 🚨 Tolerant read — NOT a bare `curr.Content is not NodeTypeDefinition`.
                        // Under load a concurrent cross-hub patch can leave this node's Content as
                        // an untyped JsonElement (the TypeRegistry-miss degrade path). The bare
                        // type test would then return `curr` unchanged and the TERMINAL
                        // Status=Ok/Error write would SILENTLY NEVER LAND — the NodeType wedges at
                        // Compiling, WaitForLatestRelease / Status==Ok times out, and every
                        // instance hub falls back to the default config. ContentAs recovers the
                        // JsonElement into NodeTypeDefinition (logging loud on a genuine degrade)
                        // so the terminal status — and the typed write-back below — always lands.
                        // Re-derived on every run of the lambda (a version conflict re-runs it).
                        successStamped = false;
                        var def = curr.ContentAs<NodeTypeDefinition>(SettleHub().JsonSerializerOptions, logger);
                        if (def is null)
                            return curr;

                        // The stamp field-sets live in ApplyCompileSuccess / ApplyCompileFailure —
                        // pure, shared with the initial-bake batch driver (issue #1207) so both
                        // write-back paths stamp IDENTICAL state.
                        if (outcome.Error is null && !string.IsNullOrEmpty(outcome.Result?.AssemblyLocation))
                        {
                            logger?.LogInformation("Compile success for {HubPath} → {Assembly}",
                                hubPath, outcome.Result!.AssemblyLocation);
                            var succeeded = ApplyCompileSuccess(
                                def, outcome.Result, curr.Version, resolvedActivityPath, newReleasePath,
                                SettleHub().ServiceProvider.GetService<InstalledModulesFingerprint>()?.Hash,
                                // #5057 — a build that ends with no release is STAMPED as such,
                                // not only logged at the moment of the settle.
                                settle.UnreleasedBuildPath, settle.UnreleasedBuildReason,
                                // #6831 — the record the compile READ, so the bytes carry its
                                // module version and not one that landed while it ran.
                                compiledInput: outcome.PendingNode.ContentAs<NodeTypeDefinition>(
                                    SettleHub().JsonSerializerOptions, logger),
                                // #7072 — whether the stamp is one the store never saw.
                                unreleasedBuildFailureClass: settle.UnreleasedBuildFailureClass);
                            lifted = BuildDeliveryHold.EventOf(def, succeeded);
                            liftedDef = succeeded;
                            successStamped = true;
                            return curr with { Content = succeeded };
                        }

                        // Pass the exception OBJECT so the stack reaches the log sink — message-only
                        // logging is what left the recurring CI compile-NRE undiagnosable.
                        logger?.LogWarning(outcome.Error,
                            "Compile failure for {HubPath}: {Error}", hubPath,
                            SummarizeCompileError(outcome.Result, outcome.Error));
                        var modulesHashNow = SettleHub().ServiceProvider.GetService<InstalledModulesFingerprint>()?.Hash;
                        var failed = Failed(def, modulesHashNow);

                        // 🚨 #4280 — A VERDICT ABOUT A SOURCE SET THAT NO LONGER EXISTS IS NOT A
                        // VERDICT. `def` here is the node as it is being committed against, so
                        // CurrentSourceVersions is the LIVE set at the instant of this write; the
                        // result's CompiledSources is the set Roslyn was handed. When the two differ
                        // the sources moved DURING the compile — a package install still writing
                        // its Source/ siblings (measured: a compile dispatched 1.7 s into a 6.7 s
                        // install, 8 of 14 files, CS0246 on names declared in the other six) — and
                        // the diagnostics describe code nothing is wrong with. The sources
                        // watcher's parked auto-retry covers this ONLY when a further arrival lands
                        // after this write; when the last one landed between the compile's snapshot
                        // and this stamp, nothing re-drives, the type rests at Error, and a gate
                        // that takes the first terminal status reads a red that the same process
                        // would have cleared. So the retry the watcher would have made is made
                        // HERE, in the same write: un-park first (in-memory, happens-before the
                        // Pending emission the compile watcher observes — the watcher's own order),
                        // then Pending through the one door with the live set stamped. The failure
                        // is still recorded in full (diagnostics, FailedBuildInputs over the
                        // consumed set) — it is not hidden, it is not final. An availability
                        // non-verdict is excluded: it never parks and has its own re-drive.
                        // Bounded by construction: every re-drive needs a live set that differs
                        // from the one just consumed, so a type whose sources have stopped moving
                        // parks on its next failure exactly as before.
                        if (FailureIsSuperseded(def))
                        {
                            var consumedCount = outcome.Result!.CompiledSources!.Count;
                            var liveCount = def.CurrentSourceVersions!.Count;
                            logger?.LogWarning(
                                "Compile failure for {HubPath} was formed under a source set the live one "
                                + "has MOVED PAST (#4280): Roslyn was handed {Consumed} source(s), the mesh "
                                + "now holds {Live} — the sources were still landing while it compiled. "
                                + "The failure is recorded and NOT left standing: the type is re-driven "
                                + "against the live set in this same write, as the sources watcher would "
                                + "have done had one more source arrived after the verdict.",
                                hubPath, consumedCount, liveCount);
                            // Idempotent, so a re-run of this lambda on a version conflict is safe
                            // (the retried lambda re-derives the same decision from the same facts).
                            parkRegistry?.Unpark(hubPath);
                            return curr with
                            {
                                Content = DispatchPending(failed, modulesHashNow, def.CurrentSourceVersions),
                            };
                        }

                        return curr with { Content = failed };
                    })
                    .Do(saved =>
                    {
                        if (lifted is { } evt && liftedDef is { } after)
                            BuildDeliveryHold.Notify(SettleHub(), hubPath, after, evt, logger);
                        // Publish the post-compile MeshNode update onto the
                        // mesh change feed for cross-silo cache invalidation.
                        try
                        {
                            SettleHub().ServiceProvider.GetService<IMeshChangeFeed>()
                                ?.Publish(MeshChangeEvent.Updated(saved));
                        }
                        catch (Exception publishEx)
                        {
                            logger?.LogWarning(publishEx,
                                "Compile: failed to publish post-compile change-feed event for {HubPath}",
                                hubPath);
                        }
                    });

                    // The forward dependency edges this compile read (Doc/Architecture/DependencyGraph)
                    // are written AFTER the stamp lands, from the settle hub — only for a build that
                    // succeeded and actually ran Roslyn here (a cache hit carries none and leaves the
                    // stored set, which names its own build, untouched).
                    // Inside the same publication gate as the stamp: a process whose validation is
                    // still forming, or failed, writes neither.
                    // The set carries the record version the stamp landed at as its GENERATION, so
                    // an older compile's edge write arriving late never replaces a newer build's
                    // (DependencyEdgeSetWriter.Write).
                    var dependencyEdges = ok ? outcome.Result?.DependencyEdges : null;
                    IObservable<Unit> StampThenEdges() =>
                        StampCompileState().SelectMany(saved =>
                            DependencyEdgeSetWriter.ToPublish(dependencyEdges, successStamped, saved) is not { } published
                                ? Observable.Return(Unit.Default)
                                : DependencyEdgeSetWriter.Write(SettleHub(), published, logger)
                                    .IgnoreElements()
                                    .Concat(Observable.Return(Unit.Default)));
                    (admission is null
                            ? Observable.Defer(StampThenEdges)
                            : admission.Publish($"NodeType compile stamp for {hubPath}", StampThenEdges))
                        .Subscribe(
                            _ => { },
                            ex => logger?.LogWarning(ex,
                                "Compile: failed to write post-compile status for {HubPath}", hubPath));
                    },
                    ex => logger?.LogWarning(ex,
                        "Compile: release-create observation faulted for {HubPath}", hubPath));
                },
                ex => logger?.LogWarning(ex, "Compile faulted for {HubPath}", hubPath));

        hub.RegisterForDisposal(sub);
    }

    /// <summary>Per-NodeType compile outcome — either the compiler's result or the exception that aborted it.
    /// <paramref name="ActivityPath"/> is the CONFIRMED compile-activity node path (the create landed) or
    /// <c>null</c> when no activity node was created — the terminal write stamps this so the NodeType never
    /// advertises a never-created <c>_Activity/compile-*</c> path that readers would storm the router on.</summary>
    private record CompileOutcome(NodeCompilationResult? Result, Exception? Error, MeshNode PendingNode, string? ActivityPath);
}
