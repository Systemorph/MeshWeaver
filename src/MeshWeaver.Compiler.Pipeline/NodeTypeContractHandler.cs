using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Per-NodeType-hub handler for <see cref="GetCompilationPathRequest"/>.
/// Reads the hub's own <see cref="MeshNode"/>, delegates to
/// <see cref="IMeshNodeCompilationService.CompileAndGetConfigurations"/>, and
/// posts the resulting assembly path / hub-config delegate / activity log
/// back to the requester.
/// <para>
/// No per-version response cache, no historical-version branch, no
/// static-provider short-circuit. The underlying disk-level cache in
/// <see cref="ICompilationCacheService"/> is the only cache layer — it's
/// source-aware (re-compiles when any Source/Test Code node's LastModified
/// exceeds the cached DLL's mtime), so a stable response without
/// cross-request caching is the intended behaviour.
/// </para>
/// </summary>
internal static class NodeTypeContractHandler
{
    public static IMessageDelivery Handle(
        IMessageHub hub,
        IMessageDelivery<GetCompilationPathRequest> request)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.NodeTypeContractHandler");
        var hubPath = hub.Address.ToString();

        var compilationService = hub.ServiceProvider.GetService<IMeshNodeCompilationService>();
        if (compilationService == null)
        {
            logger?.LogWarning("No IMeshNodeCompilationService registered — cannot compile {HubPath}.", hubPath);
            hub.Post(Fail(null, $"No IMeshNodeCompilationService registered — cannot compile '{hubPath}'."),
                o => o.ResponseFor(request));
            return request.Processed();
        }

        // Reactive chain: ensure a compile is DISPATCHED (never run inline) → wait
        // for it to settle → hydrate → post response.
        // No await, no Task in the hub flow (Doc/Architecture/AsynchronousCalls.md).
        //
        // 🚨 SINGLE COMPILE DRIVER. This handler must NEVER run Roslyn concurrently
        // with the watcher-dispatched activity compile (InstallCompileWatcher →
        // HandleDispatchCompile → RunCompile). On a FRESH NodeType (CompilationStatus
        // still null) the old chain treated `null` as settled, raced past
        // AwaitCompilationSettled, and ran CompileAndGetConfigurations INLINE while
        // the first-build kickoff flipped Pending and dispatched the SAME compile
        // through the watcher — two concurrent compiles on one NodeType. The loser
        // then read the winner's DLL mid-emit ("Failed to load assembly … the build
        // is not usable"), deleted it, and wrote a terminal state the other write-back
        // half-overwrote — the compile-heavy 2-core CI flake
        // (MeshNodeCompilationIntegrationTest / OrleansDynamicCompilationTest /
        // FrameworkStaleInstanceRenderTest settling at Ok+assembly but
        // CompiledFrameworkVersion empty ⇒ HasUsableBuild=false ⇒ wedge). Exactly the
        // race HandleCreateRelease already fixed by delegating to the watcher
        // (DispatchPendingFlip); this applies the same rule here: the STATUS FIELD is
        // the single-flight lock, the watcher is the only Roslyn driver for a
        // triggered compile.
        //
        // SettledAtOrAfter then holds the read until the dispatched compile
        // finishes: a naive Take(1) would hand the requester the previous
        // release's AssemblyLocation while V2 is mid-compile, and every fresh
        // instance hub activated in that gap would render the stale layout.
        //
        // 🚨 …and it is ORDERED AGAINST THE DISPATCH (#3265). Waiting on a freshly
        // subscribed stream let the settle question be answered by the PRE-dispatch
        // snapshot — status still null, which IsCompilationSettled accepts — so the
        // gate above was decorative and the inline compile ran anyway. See
        // SettledAtOrAfter for the measurement and why the predicate is not the bug.
        var workspace = hub.GetWorkspace();
        EnsureCompileDispatched(hub, workspace)
            .SelectMany(dispatched => SettledAtOrAfter(
                workspace.GetMeshNodeStream(), dispatched, hub.JsonSerializerOptions))
            .Timeout(SettleBudget)
            .SelectMany(node =>
            {
                if (node.Content is not NodeTypeDefinition def)
                {
                    logger?.LogDebug(
                        "GetCompilationPathRequest at {HubPath}: MeshNode has no NodeTypeDefinition (Content={ContentType}).",
                        hubPath, node.Content?.GetType().Name ?? "null");
                    return Observable.Return(new ResolvedResponse(Fail(
                        null,
                        $"Node at '{hubPath}' is not a valid NodeType definition "
                        + $"(Content type: {node.Content?.GetType().Name ?? "null"})."), false,
                        Unavailable: true));
                }

                // Pinned release: resolve the explicitly requested Release MeshNode
                // and load configs from its assembly bytes instead of the latest.
                // Read the Release node via workspace.GetMeshNodeStream(releasePath)
                // — auto-dispatches own/local/remote — then hydrate the assembly
                // through IAssemblyStore.TryGetAssemblyPath. Symmetric with
                // NodeTypeEnrichmentHelpers' pinned-release branch.
                if (!string.IsNullOrEmpty(def.RequestedReleasePath))
                {
                    var requestedReleasePath = def.RequestedReleasePath!;
                    logger?.LogDebug(
                        "GetCompilationPathRequest at {HubPath}: resolving pinned release {ReleasePath}.",
                        hubPath, requestedReleasePath);
                    return hub.GetWorkspace().GetMeshNodeStream(requestedReleasePath)
                        .Take(1)
                        .SelectMany(releaseNode =>
                        {
                            if (releaseNode?.Content is not NodeTypeRelease release)
                            {
                                logger?.LogWarning(
                                    "GetCompilationPathRequest at {HubPath}: pinned release {ReleasePath} could not be resolved (releaseNode={ReleaseNode}).",
                                    hubPath, requestedReleasePath,
                                    releaseNode == null ? "null" : releaseNode.Content?.GetType().Name ?? "no-content");
                                // A release that does not RESOLVE is a lookup miss, not a
                                // compile failure — flagged Unavailable so the write-back
                                // below never brands the source broken.
                                return Observable.Return(new ResolvedResponse(Fail(
                                    null,
                                    $"Pinned release '{requestedReleasePath}' for '{hubPath}' could not be resolved."), false,
                                    Unavailable: true));
                            }
                            // 🚨 ADOPT-TIME IDENTITY GATE (#3472), pinned-release arm. A release
                            // records the framework it was built for (NodeTypeRelease.
                            // FrameworkVersion) and nothing read it: this branch resolved by
                            // AssemblyStoreVersion and loaded whatever came back, ahead of the
                            // HasUsableBuild gate that guards the non-pinned sibling. A pin to a
                            // release from another framework generation is not honourable here —
                            // it answers exactly as an unresolvable pin does (Unavailable: the
                            // bytes for THIS framework are not available), so the recorded state
                            // is never branded a source error and the operator gets both
                            // identities in one line.
                            // 🚨 The identity lives on the release's ARTIFACT links, never on
                            // NodeTypeRelease.FrameworkVersion — that is the assembly VERSION string
                            // ("3.0.0.0", documented as never gating adoption), and comparing it to the
                            // identity hash refused EVERY pin from 3.0.0-ci.7939 on (#1696's producer/
                            // gate disagreement, one door over). A release predating artifact links is
                            // admitted UNVERIFIED, like a legacy bundle — an absence is not a verdict.
                            if (NodeTypeBuildIdentity.PinnedReleaseRefusal(
                                    release, NodeTypeCompilationHelpers.FrameworkVersion,
                                    ReleaseArchitecture.Live) is { } pinnedRefusal)
                            {
                                logger?.LogError(
                                    "GetCompilationPathRequest at {HubPath}: {Refusal}", hubPath, pinnedRefusal);
                                return Observable.Return(new ResolvedResponse(Fail(
                                    null,
                                    $"Pinned release '{requestedReleasePath}' for '{hubPath}': {pinnedRefusal}"),
                                    false, Unavailable: true));
                            }
                            if (NodeTypeBuildIdentity.IsPinnedReleaseUnverified(release))
                                logger?.LogWarning(
                                    "GetCompilationPathRequest at {HubPath}: pinned release {ReleasePath} predates "
                                    + "artifact links and states no framework identity — adopting it UNVERIFIED "
                                    + "(this process is {LiveFramework}). Re-release to record the identity.",
                                    hubPath, requestedReleasePath, NodeTypeCompilationHelpers.FrameworkVersion);
                            // Use the persisted integer version the IAssemblyStore.Put
                            // used, not a parse of the display Version string.
                            var releaseVersion = release.AssemblyStoreVersion ?? 0;
                            return ResolveAssembly(hub, release.AssemblyCollection, release.NodeTypePath, releaseVersion,
                                    release.AssemblyContentPath)
                                .SelectMany(localPath =>
                                {
                                    if (string.IsNullOrEmpty(localPath))
                                    {
                                        logger?.LogWarning(
                                            "GetCompilationPathRequest at {HubPath}: pinned release {ReleasePath} bytes not found in store (collection={Coll}, version={Version}).",
                                            hubPath, requestedReleasePath, release.AssemblyCollection, releaseVersion);
                                        return Observable.Return(new ResolvedResponse(Fail(
                                            null,
                                            $"Pinned release '{requestedReleasePath}' assembly not found in store."), false,
                                            Unavailable: true));
                                    }
                                    logger?.LogDebug(
                                        "GetCompilationPathRequest at {HubPath}: pinned release {ReleasePath} → {LocalPath}.",
                                        hubPath, requestedReleasePath, localPath);
                                    return compilationService.GetConfigurationsFromExistingAssembly(localPath!, hubPath)
                                        .Select(result => new ResolvedResponse(BuildResponseFromLocal(
                                            hubPath, releaseVersion, localPath!, release.AssemblyCollection,
                                            release.AssemblyContentPath, result), false));
                                });
                        });
                }

                // Short-circuit: if a settled compile is published (status=Ok +
                // LatestAssembly{Collection,Path} set), hydrate via IAssemblyStore.
                // Gating on LatestReleasePath OR the cross-silo durable assembly
                // fields ensures we don't load the framework DLL by mistake (the
                // pre-Stage-0 failure mode behind CompileFailsWhenSourceCodeIsInvalid).
                var hasPublishedRelease = !string.IsNullOrEmpty(def.LatestReleasePath);
                if (hasPublishedRelease
                    && !string.IsNullOrEmpty(def.LatestAssemblyCollection)
                    && !string.IsNullOrEmpty(def.LatestAssemblyPath))
                {
                    // 🚨 ADOPT-TIME IDENTITY GATE (#3472). A record naming an assembly built for a
                    // framework identity that is not this process's must never be hydrated: those
                    // bytes would fail as a TypeLoadException inside a collectible ALC at
                    // activation — no compile error, no overlay, nothing to grep — and the write-
                    // back would restamp Ok over the foreign identity, which is the record shape
                    // two CRM types wore through a two-and-a-half-hour client-facing outage.
                    // Refusing is NOT "the type is dead": it takes the SAME branch a store miss
                    // takes, which compiles the live source here and stamps this process's own
                    // identity. On a store whose key carries the framework tag the miss already
                    // happens; this makes the guarantee explicit rather than resting on an
                    // eight-character substring inside one store implementation's glob.
                    if (NodeTypeBuildIdentity.Refuses(def))
                    {
                        // Level by healability, once per (type, record identity) — #5066. This
                        // site IS the heal where a local compile is possible.
                        hub.ServiceProvider.GetRequiredService<NodeTypeAdoptionRefusalLog>().Report(
                            logger, "ContractHandler", node.Path, def,
                            "Compiling it here instead.");
                        return compilationService.CompileAndGetConfigurations(node)
                            .Select(result => new ResolvedResponse(
                                BuildResponse(hubPath, node, result), true));
                    }
                    var compileVersion = def.LastCompiledVersion ?? node.Version;
                    return ResolveAssembly(hub, def.LatestAssemblyCollection, node.Path, compileVersion,
                            def.LatestAssemblyPath, def.LatestAssemblyMvid)
                        .SelectMany(localPath =>
                        {
                            if (string.IsNullOrEmpty(localPath))
                            {
                                logger?.LogDebug(
                                    "GetCompilationPathRequest at {HubPath}: latest assembly not in store (collection={Coll}, version={Version}) — falling back to fresh compile.",
                                    hubPath, def.LatestAssemblyCollection, compileVersion);
                                return compilationService.CompileAndGetConfigurations(node)
                                    .Select(result => new ResolvedResponse(
                                        BuildResponse(hubPath, node, result), true));
                            }
                            logger?.LogDebug(
                                "GetCompilationPathRequest at {HubPath}: using existing assembly at {LocalPath}.",
                                hubPath, localPath);
                            return compilationService.GetConfigurationsFromExistingAssembly(localPath!, hubPath)
                                .SelectMany(result => SurfaceActivityLog(
                                    hub, def.LastCompilationActivityPath, result,
                                    res => BuildResponseFromLocal(
                                        hubPath, compileVersion, localPath!, def.LatestAssemblyCollection,
                                        def.LatestAssemblyPath, res)))
                                .Select(response => new ResolvedResponse(response, false));
                        });
                }

                // Terminal state without a published release + durable assembly refs:
                // either the dispatched compile FAILED (settled Error — CompileAnd…
                // below re-derives the diagnostics for the response; the watcher's
                // park registry keeps this bounded), or this NodeType has nothing the
                // watcher compiles (static-only) / the compile predates the durable
                // store fields. The dispatched compile has SETTLED by here, so this
                // call cannot overlap the activity's Roslyn run — a fresh success is
                // a cache-hit load of the just-produced DLL, not a second emit.
                return compilationService.CompileAndGetConfigurations(node)
                    .Select(result => new ResolvedResponse(
                        BuildResponse(hubPath, node, result), true));
            })
            // 🚨 A settle TIMEOUT (or any resolution abort) is NOT a compile failure.
            // It used to fall straight to the Subscribe error sink as
            // Fail("The operation has timed out.") — a message that names nothing and,
            // once persisted, made every instance page of the type say "There was a
            // compilation error… Please correct the code" for source that was never
            // even read (#641). Fold it into the SAME write-back as every other
            // outcome, flagged Unavailable, with a message that names the type, the
            // budget, and (for a non-timeout abort) the exception TYPE — the
            // "{TypeName}: {Message}" treatment RunCompile gives a non-Roslyn abort.
            .Catch<ResolvedResponse, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "GetCompilationPathRequest at {HubPath}: compile state could not be determined ({ExceptionType}).",
                    hubPath, ex.GetType().Name);
                return Observable.Return(new ResolvedResponse(
                    Fail(null, DescribeResolutionFailure(hubPath, ex)), false, Unavailable: true));
            })
            .SelectMany(resolved =>
            {
                var response = resolved.Response;
                var freshCompile = resolved.FreshCompile;
                // Write compile state back to the MeshNode FIRST, then post the
                // response. Sequencing matters: callers that bridge
                // GetCompilationPathRequest → Get the MeshNode immediately must
                // see the post-compile state. Previously this was fire-and-forget
                // — the response was posted before the .Update landed, leaving
                // a race window where the MeshNode still showed Pending/null.
                IObservable<GetCompilationPathResponse> writeBack;
                try
                {
                    writeBack = workspace.GetMeshNodeStream().Update(curr =>
                    {
                        if (curr.Content is not NodeTypeDefinition def)
                            return curr;
                        if (response!.Success && !string.IsNullOrEmpty(response.AssemblyLocation))
                            return curr with
                            {
                                Content = ApplyResolvedSuccess(def, response, freshCompile, curr)
                            };
                        // 🚨 "Could not determine" is not "failed". Unavailable is a
                        // MARKER, so it may never overwrite a state another driver owns
                        // (Pending / Compiling — a compile is in flight and writes its own
                        // terminal state; clobbering it would strand the dispatch), a
                        // strictly better one (Ok — a usable build), or a never-compiled
                        // null (which the first-build kickoff gates on).
                        if (resolved.Unavailable)
                            return def.CompilationStatus is null
                                    or CompilationStatus.Pending
                                    or CompilationStatus.Compiling
                                    or CompilationStatus.Ok
                                ? curr
                                : curr with
                                {
                                    Content = def with
                                    {
                                        // Terminal ⇒ no compile in flight (#3390). Unavailable is
                                        // as settled as Error here: EnsureCompileDispatched treats
                                        // it as "never determined" and dispatches a FRESH compile,
                                        // so the stamp of the one that gave up must not survive.
                                        DispatchedBuildInputs = null,
                                        CompilationStatus = CompilationStatus.Unavailable,
                                        CompilationError = response.Error
                                    }
                                };
                        return curr with
                        {
                            Content = def with
                            {
                                DispatchedBuildInputs = null,   // terminal ⇒ no compile in flight (#3390)
                                CompilationStatus = CompilationStatus.Error,
                                CompilationError = response.Error ?? "Compilation failed",
                                // A fresh failure verdict, formed on THIS build — stamped like
                                // ApplyCompileFailure, so it is never read as a legacy unstamped
                                // one and retried at once.
                                FailedPlatformVersion = NodeTypeCompilationHelpers.FailureStamp(
                                    NodeTypeCompilationHelpers.LivePlatformVersion),
                            }
                        };
                    })
                    .Take(1)
                    .Select(_ => response!)
                    .Catch<GetCompilationPathResponse, Exception>(updEx =>
                    {
                        logger?.LogDebug(updEx,
                            "GetCompilationPathRequest at {HubPath}: failed to write-back compile state",
                            hubPath);
                        return Observable.Return(response!);
                    });
                }
                catch (Exception writeEx)
                {
                    logger?.LogDebug(writeEx,
                        "GetCompilationPathRequest at {HubPath}: write-back faulted",
                        hubPath);
                    writeBack = Observable.Return(response!);
                }
                return writeBack;
            })
            .Subscribe(
                response => hub.Post(response, o => o.ResponseFor(request)),
                ex =>
                {
                    logger?.LogWarning(ex,
                        "GetCompilationPathRequest at {HubPath}: resolution faulted.", hubPath);
                    hub.Post(Fail(null, ex.Message), o => o.ResponseFor(request));
                });

        return request.Processed();
    }

    /// <summary>
    /// Wall-clock budget for the dispatched compile to settle. Elapsing means the
    /// state is UNDETERMINED — never that the source is broken (see
    /// <see cref="DescribeResolutionFailure"/>).
    /// </summary>
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Branch result: the response to post, whether it came from a FRESH
    /// <see cref="IMeshNodeCompilationService.CompileAndGetConfigurations"/> run
    /// (drives the <see cref="NodeTypeDefinition.CompiledFrameworkVersion"/> stamp
    /// in the write-back) as opposed to a hydrate of an existing assembly (which
    /// must never re-stamp — that would erase an ABI-staleness marker), and whether
    /// a failure was an AVAILABILITY failure rather than a compile failure.
    /// </summary>
    /// <param name="Unavailable">
    /// True when the branch could not DETERMINE the compile state — a settle
    /// timeout, an unresolvable pinned release, assembly bytes the store does not
    /// hold. Persisted as <see cref="CompilationStatus.Unavailable"/>, never
    /// <see cref="CompilationStatus.Error"/>, so readers show "retry / wait" instead
    /// of telling the author to correct code that was never in question.
    /// </param>
    private sealed record ResolvedResponse(
        GetCompilationPathResponse? Response, bool FreshCompile, bool Unavailable = false);

    /// <summary>
    /// Human-readable cause for a resolution that never produced an answer. A bare
    /// <see cref="TimeoutException"/> message ("The operation has timed out.") tells
    /// the reader neither WHAT timed out nor that it was a timeout at all once it is
    /// persisted onto the node — which is exactly how a 60 s settle wait ended up
    /// rendered as a compile error (#641).
    /// </summary>
    private static string DescribeResolutionFailure(string hubPath, Exception ex)
        => ex is TimeoutException
            ? $"The compile state of '{hubPath}' could not be determined: it did not settle within "
              + $"{SettleBudget.TotalSeconds:0}s. This is a TIMEOUT, not a compilation error — "
              + "no code change is implied."
            : $"The compile state of '{hubPath}' could not be determined — "
              + $"{ex.GetType().Name}: {ex.Message}";

    /// <summary>
    /// 🚨 The single-compile-driver gate. Ensures a NEVER-COMPILED dynamic NodeType
    /// (CompilationStatus == null, no usable build, not static-only) has a compile
    /// DISPATCHED through the status control plane — one status-guarded flip to
    /// <see cref="CompilationStatus.Pending"/> that <c>InstallCompileWatcher</c> turns
    /// into the one activity compile — before the caller waits on
    /// <c>AwaitCompilationSettled</c>. Idempotent with the first-build kickoff
    /// (<c>InstallCompileWatcher</c>'s <c>firstBuildKickoffSub</c>): both guard on
    /// <c>CompilationStatus is null</c>, and the per-NodeType hub's serialized action
    /// block makes exactly ONE of them transition the status, so exactly one compile
    /// runs. Any other non-null status returns unchanged — the status machine already
    /// owns the compile lifecycle (Pending/Compiling hold the settled-wait; Ok/Error
    /// are terminal and handled by the response branches). The one exception is
    /// <see cref="CompilationStatus.Unavailable"/>: it records that a previous attempt
    /// gave up WITHOUT an answer, so it is treated like "never determined".
    /// <para>Runs as System — dispatching a first build is infrastructure, same as the
    /// kickoff; the requester (often an instance activation) only needs READ rights and
    /// must not be denied for lacking Edit on the NodeType node.</para>
    /// <para>A no-op flip still emits the current node (the handle's no-op completion
    /// contract), so the chain never hangs here.</para>
    /// </summary>
    private static IObservable<MeshNode> EnsureCompileDispatched(
        IMessageHub hub, IWorkspace workspace)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        return Observable.Using(
                () => (IDisposable?)accessService?.ImpersonateAsSystem()
                      ?? System.Reactive.Disposables.Disposable.Empty,
                _ => workspace.GetMeshNodeStream().Update(curr =>
                {
                    if (curr.Content is not NodeTypeDefinition def) return curr;
                    // Unavailable counts as "no compile has determined anything" — a
                    // previous attempt gave up without an answer, so the next REQUEST
                    // (never a timer) dispatches a fresh one instead of leaving the type
                    // stuck on an undetermined state forever.
                    if (def.CompilationStatus is not null and not CompilationStatus.Unavailable)
                        return curr;
                    if (NodeTypeCompilationHelpers.HasUsableBuild(
                            curr, def, NodeTypeCompilationHelpers.GuardsOf(hub))) return curr;
                    if (NodeTypeCompilationHelpers.IsStaticOnlyNodeType(curr, def)) return curr;
                    // THE Pending door (#3390) — stamped with the inputs this dispatch is for,
                    // so a release request arriving while this first build is in flight can be
                    // absorbed instead of parked and re-fired on its terminal write-back.
                    return curr with
                    {
                        Content = NodeTypeCompilationHelpers.DispatchPending(def, hub)
                    };
                }))
            .Take(1);
    }

    /// <summary>
    /// 🚨 The settle wait, ORDERED AGAINST THE DISPATCH — the second half of the
    /// single-compile-driver gate, and the half whose absence made the first half
    /// decorative.
    ///
    /// <para><b>The defect (#3265).</b> <see cref="EnsureCompileDispatched"/> commits the
    /// <see cref="CompilationStatus.Pending"/> flip and emits the COMMITTED node, and the caller
    /// then subscribed a FRESH <c>GetMeshNodeStream()</c> to wait for that compile to settle. A
    /// new subscriber's initial replay is not guaranteed to carry the owner's latest commit — the
    /// reduced own-node pipeline seeds it from a source that can lag a write the same hub has
    /// already applied (the same lag <c>UpdateOwn</c>'s echo detection documents: "the
    /// subscription's initial replay could be delivered AFTER the write applied"). So the wait
    /// could be handed the PRE-DISPATCH snapshot, whose <c>CompilationStatus</c> is still
    /// <c>null</c> — and <see cref="NodeTypeBuildState.IsCompilationSettled"/> answers TRUE for
    /// null, because for a static-only type or one with a usable build "never compiled" is a
    /// settled answer. <c>Take(1)</c> took it, the handler fell through to
    /// <see cref="IMeshNodeCompilationService.CompileAndGetConfigurations"/>, and a SECOND Roslyn
    /// run went off beside the watcher's — precisely what the header comment of
    /// <see cref="Handle"/> says must never happen.
    ///
    /// Measured on 2026-09-04 (monolith, <c>DOTNET_PROCESSOR_COUNT=2</c>, 8/8 runs): dispatch
    /// committed v3=Pending, the settle wait was handed v1 with a null status, both compiles ran,
    /// and TWO terminal success writes landed 16 ms apart — this handler's (store key v1, no
    /// release) publishing <c>Status=Ok</c> first, then <c>RunCompile</c>'s (store key v4, with the
    /// release). Two DLLs under two store keys for one type, whichever write-back lands last
    /// deciding which the record names (#1368's family), and a ~16 ms window in which
    /// <c>Status=Ok</c> is published but the pipeline has not written its last word — so a
    /// concurrent writer to the node loses its field to the tail (the reported symptom).</para>
    ///
    /// <para><b>The rule.</b> A state OLDER than the dispatch cannot answer a question about the
    /// dispatch. Gate on the version <see cref="EnsureCompileDispatched"/> reached — strictly the
    /// same discipline as <c>UpdateOwn</c>'s echo detection, which is "WRITE-IDENTITY-based, never
    /// emission-count-based": accept only a state of the node at-or-past the stamp this caller
    /// established. A no-op dispatch (already Pending/Compiling/Ok/Error, a usable build, a
    /// static-only type) emits the authoritative current node from inside the action block, so the
    /// gate is satisfied by that same version and the wait answers immediately, as before.</para>
    ///
    /// <para>🚨 NOT fixed by making <see cref="NodeTypeBuildState.IsCompilationSettled"/> refuse a
    /// null status: null is a legitimate settled answer for the two kinds of type
    /// <see cref="EnsureCompileDispatched"/> deliberately leaves alone, and refusing it would hang
    /// their resolve for the whole <see cref="SettleBudget"/>. The predicate was never wrong — it
    /// was asked about a state the dispatch had already superseded.</para>
    /// </summary>
    /// <param name="ownStream">The per-NodeType hub's own MeshNode stream.</param>
    /// <param name="dispatched">What <see cref="EnsureCompileDispatched"/> committed (or, on a
    /// no-op, the authoritative unchanged node) — its <see cref="MeshNode.Version"/> is the floor.</param>
    /// <param name="options">The hub's serializer options, for the tolerant content read.</param>
    internal static IObservable<MeshNode> SettledAtOrAfter(
        IObservable<MeshNode> ownStream, MeshNode dispatched, JsonSerializerOptions options)
        => ownStream
            .Where(node => node is not null && node.Version >= dispatched.Version)
            .AwaitCompilationSettled(options)
            .Take(1);

    /// <summary>
    /// Reads the persisted compile activity (when available) and overlays its
    /// log messages onto <paramref name="result"/>'s `Log` BEFORE handing
    /// the result to <paramref name="build"/>. The hydration shortcut
    /// (<see cref="IMeshNodeCompilationService.GetConfigurationsFromExistingAssembly"/>)
    /// hands back a fresh empty log because no Roslyn ran — so the response
    /// would otherwise carry no Source-query / matched-Code / compile-result
    /// lines. <c>NodeTypeCompileActivityHandler</c> already appends those
    /// onto the activity MeshNode's <see cref="ActivityLog.Messages"/>; this
    /// helper reads them back and uses the activity log as the response log.
    /// Falls through to <paramref name="build"/>(result) when the activity
    /// path is empty or the read fails.
    /// </summary>
    private static IObservable<GetCompilationPathResponse?> SurfaceActivityLog(
        IMessageHub hub,
        string? activityPath,
        NodeCompilationResult? result,
        Func<NodeCompilationResult?, GetCompilationPathResponse?> build)
    {
        if (string.IsNullOrEmpty(activityPath) || result is null)
            return Observable.Return(build(result));

        // 🚨 Wait for the activity to reach a TERMINAL status, not its first
        // emission. The compile activity is created Running and only later
        // flipped to Succeeded/Failed by NodeTypeCompilationActivity.Complete —
        // a CROSS-HUB write from the NodeType hub to the activity's own per-node
        // hub. The parent's CompilationStatus = Ok (which AwaitCompilationSettled
        // gated on above) is a fast OWN write that lands FIRST, so the activity
        // can still be Running when we get here. Grabbing the first ActivityLog
        // emission therefore surfaced a Running log into the response (the
        // "activity left Running" symptom CompileFinishAndDisposeTest pins).
        // Filter on terminal status so the surfaced log reflects the finished
        // compile; the Catch below still falls back to result's own log if the
        // activity never settles within the window.
        return hub.GetWorkspace().GetMeshNodeStream(activityPath)
            .Where(n => n?.Content is ActivityLog log && log.Status != ActivityStatus.Running)
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(15))
            .Select(activityNode =>
            {
                var activityLog = activityNode.ContentAs<ActivityLog>(hub.JsonSerializerOptions);
                var enriched = activityLog is null
                    ? result
                    : result with { Log = activityLog };
                return build(enriched);
            })
            .Catch<GetCompilationPathResponse?, Exception>(_ =>
                Observable.Return(build(result)));
    }

    private static GetCompilationPathResponse BuildResponse(
        string hubPath, MeshNode node, NodeCompilationResult? result)
    {
        if (result == null)
            return Fail(null, $"Compilation pipeline returned no result for '{hubPath}'.");

        var status = result.Log?.Status ?? ActivityStatus.Succeeded;
        var faulted = status == ActivityStatus.Failed;

        if (faulted || string.IsNullOrEmpty(result.AssemblyLocation))
        {
            var errors = result.Log?.Errors() ?? [];
            var warnings = result.Log?.Warnings() ?? [];
            var summary = errors.Count > 0
                ? string.Join("; ", errors.Select(m => m.Message))
                : warnings.Count > 0
                    ? string.Join("; ", warnings.Select(m => m.Message))
                    : $"Compilation faulted for '{hubPath}'.";
            return Fail(null, summary, result.Log);
        }

        var matchingConfig = result.NodeTypeConfigurations
            .FirstOrDefault(c => string.Equals(c.NodeType, hubPath, StringComparison.OrdinalIgnoreCase))
            ?? result.NodeTypeConfigurations.FirstOrDefault();

        return new GetCompilationPathResponse(
            Success: true,
            AssemblyLocation: result.AssemblyLocation,
            Collection: result.Collection,
            Version: (result.Version ?? node.Version).ToString(),
            Error: null,
            HubConfiguration: matchingConfig?.HubConfiguration,
            Log: result.Log)
        {
            ContentPath = result.ContentPath
        };
    }

    /// <summary>
    /// Variant of <see cref="BuildResponse"/> for the pinned-release /
    /// latest-compile short-circuit paths: the caller already resolved the
    /// local DLL path via <see cref="IAssemblyStore"/>, so we don't have a
    /// fresh <see cref="NodeCompilationResult"/> shape with Collection/ContentPath
    /// — those come from the persisted reference fields on the Release /
    /// NodeTypeDefinition. The local path is what <c>MessageHubGrain</c> still
    /// needs to <c>Assembly.LoadFrom</c> during Stage 1.
    /// </summary>
    /// <param name="storeVersion">
    /// 🚨 The version the bytes were RESOLVED under — the second half of the
    /// <c>(nodeTypePath, version)</c> store key that <see cref="ResolveAssembly"/> just hit.
    /// It is emphatically NOT <c>node.Version</c>: a hydrate serves an assembly uploaded at some
    /// EARLIER node version, and the node has advanced since (every compile-status write bumps
    /// it). Echoing the live node version made the caller's write-back re-point
    /// <see cref="NodeTypeDefinition.LastCompiledVersion"/> at a store key with no bytes — see
    /// the write-back note in <see cref="Handle"/> for what that costs.
    /// </param>
    private static GetCompilationPathResponse BuildResponseFromLocal(
        string hubPath,
        long storeVersion,
        string localPath,
        string? collection,
        string? contentPath,
        NodeCompilationResult? result)
    {
        if (result == null)
            return Fail(null, $"Compilation pipeline returned no result for '{hubPath}'.");

        var status = result.Log?.Status ?? ActivityStatus.Succeeded;
        if (status == ActivityStatus.Failed)
        {
            var errors = result.Log?.Errors() ?? [];
            var summary = errors.Count > 0
                ? string.Join("; ", errors.Select(m => m.Message))
                : $"Compilation faulted for '{hubPath}'.";
            return Fail(null, summary, result.Log);
        }

        var matchingConfig = result.NodeTypeConfigurations
            .FirstOrDefault(c => string.Equals(c.NodeType, hubPath, StringComparison.OrdinalIgnoreCase))
            ?? result.NodeTypeConfigurations.FirstOrDefault();

        return new GetCompilationPathResponse(
            Success: true,
            AssemblyLocation: localPath,
            Collection: collection,
            Version: storeVersion.ToString(),
            Error: null,
            HubConfiguration: matchingConfig?.HubConfiguration,
            Log: result.Log)
        {
            ContentPath = contentPath
        };
    }

    /// <summary>
    /// THE success stamp of a RESOLVED compilation path — the field set this handler writes back
    /// when <see cref="GetCompilationPathRequest"/> ends with a usable assembly, extracted as a
    /// pure function (like <c>NodeTypeCompilationHelpers.ApplyCompileSuccess</c>, which it races)
    /// so the one property that matters can be asserted without a mesh: on the HYDRATE path it
    /// must return a definition EQUAL to the one it was given.
    ///
    /// <para>🚨 That equality is load-bearing (#2895). A hydrate resolves the bytes the record
    /// already names, so every field below resolves to what is already persisted and
    /// <c>MeshNodeStreamExtensions.UpdateOwn</c>'s no-op gate (<c>MeshNode.SerializedEquals</c>)
    /// absorbs the write: no version, no change-feed fan-out, no Postgres row. A single field
    /// re-stamped with <c>UtcNow</c> defeats that gate for the whole write — which is what
    /// <c>LastCompileSucceededAt</c> did, on a path that had compiled nothing.
    /// <c>ResolvedSuccessIsANoOpOnHydrate</c> pins it.</para>
    /// </summary>
    /// <param name="def">The NodeType definition as currently persisted.</param>
    /// <param name="response">The resolved response carrying the assembly coordinates.</param>
    /// <param name="freshCompile">Whether a real Roslyn run produced this answer, as opposed to a
    /// hydrate of bytes that already existed. Only a fresh compile may stamp what a compile
    /// means.</param>
    /// <param name="curr">The node the stamp lands on — the store-version fallback reads it.</param>
    internal static NodeTypeDefinition ApplyResolvedSuccess(
        NodeTypeDefinition def,
        GetCompilationPathResponse response,
        bool freshCompile,
        MeshNode curr)
        => ApplyResolvedSuccess(
            def, response, freshCompile, curr,
            ServedBuildIdentity.OfFile(response.AssemblyLocation) ?? def.LatestAssemblyMvid);

    private static NodeTypeDefinition ApplyResolvedSuccess(
        NodeTypeDefinition def,
        GetCompilationPathResponse response,
        bool freshCompile,
        MeshNode curr,
        string? resolvedMvid)
        => def with
        {
            // 🚨 #6831 — the module version travels with the bytes it describes. This writer can
            // name NEW bytes: the store-miss and foreign-identity branches of Handle compile here
            // directly. It cannot establish what version those bytes were built at, so it records
            // UNKNOWN keyed to them — never leaving a standing pair (or, on a record written before
            // the pair existed, an adoption's AdoptedModuleVersion, which survives this write with
            // the adopted BuildProvenance) to be read as these bytes' version. Same bytes — a
            // hydrate of what the record already names — keep the pair, so the hydrate stays the
            // no-op #2895 requires.
            BuiltModuleVersion = SameBytes(resolvedMvid, def.LatestAssemblyMvid)
                ? def.BuiltModuleVersion
                : null,
            BuiltModuleVersionMvid = SameBytes(resolvedMvid, def.LatestAssemblyMvid)
                ? def.BuiltModuleVersionMvid
                : resolvedMvid,
            DispatchedBuildInputs = null,   // terminal ⇒ no compile in flight (#3390)
            CompilationStatus = CompilationStatus.Ok,
            CompilationError = null,
            // #4469 — the import finding belongs to the FAILURE it explained, and this record has
            // settled Ok. Cleared wherever the error text is (Copilot review).
            CompilationImportRefusals = null,
            // 🚨 A HYDRATE IS NOT A COMPILE (#2895). Handle's published-release
            // short-circuit resolves bytes the record ALREADY names, out of the
            // assembly store, under the key it already carries — nothing is built.
            // Stamping UtcNow there recorded a compile that never happened.
            //
            // 🚨 And it was a FALSE PASS in two bake gates, which is the sharper
            // reason. DynamicTypePreWarmer.RebuildMissingBytes and WatchForRecovery
            // both prove "a compile is demonstrably FRESH" with
            // IsFreshSuccess(LastCompileSucceededAt, baseline) — precisely so a
            // replayed pre-existing Ok cannot green-light a share that never got its
            // bytes back. A hydrate satisfied that proof having compiled nothing.
            //
            // Every other field on this branch already resolves to what is persisted,
            // so with the timestamp gated the whole write reproduces the stored
            // definition and UpdateOwn's no-op gate (MeshNode.SerializedEquals)
            // absorbs it — no version, no change-feed fan-out, no Postgres row. That
            // matters wherever this contract is still driven: it is the per-NodeType
            // hub's FALLBACK resolve (see its registration in MeshDataSource — the
            // common activation path is NodeTypeService.ResolveViaStream), reached by
            // cross-process / participating-client probes.
            //
            // Gated on `freshCompile`, the same predicate — and for the same reason —
            // that already gates CompiledFrameworkVersion at the bottom of this
            // initializer: only a real Roslyn run may stamp what a real Roslyn run
            // means.
            LastCompileSucceededAt = freshCompile
                ? DateTimeOffset.UtcNow
                : def.LastCompileSucceededAt,
            // Cross-silo durable assembly reference from the
            // response (set by CompileAndGetConfigurations'
            // IAssemblyStore upload, or by the
            // BuildResponseFromLocal short-circuit). Falls back
            // to the previous values when the producer did not
            // populate them (Null store).
            LatestAssemblyCollection = response.Collection ?? def.LatestAssemblyCollection,
            LatestAssemblyPath = response.ContentPath ?? def.LatestAssemblyPath,
            // The bytes' identity beside their address (#2471). This
            // handler RACES ApplyCompileSuccess (see the LastCompiledVersion
            // note below), so it has to stamp the same shape — a success
            // write that omitted the MVID would leave whichever writer won
            // deciding whether the served build is checkable at all.
            LatestAssemblyMvid = resolvedMvid,
            // 🚨 The version the BYTES are stored under — never curr.Version.
            // LastCompiledVersion is one half of the IAssemblyStore key
            // (nodeTypePath, version); the response echoes that key's version
            // precisely "so the consumer's cache key matches what was actually
            // compiled". curr.Version is the node's version at WRITE-BACK time,
            // which has advanced past the upload (every compile-status write
            // bumps it) and, on a hydrate, was never the upload version at all.
            //
            // Stamping it re-pointed the record at a store key holding no bytes,
            // and this handler races the activity write-back (ApplyCompileSuccess,
            // which stamps correctly) — so whether the record ended up valid was
            // decided by scheduling. Whoever lost, the readers all use this field
            // as the store key: activation (MeshDataSource / EnrichWithNodeType)
            // then misses and falls back to the DEFAULT config — no
            // MeshNodeReference reducer, the instance page renders nothing — and
            // NodeTypeBakeStatus reports a baked type as having no bytes.
            // Issue #1368.
            LastCompiledVersion = ResolvedStoreVersion(response, def, curr),
            // 🚨 A FRESH compile's success write must be COMPLETE —
            // stamp the framework version the build ran against,
            // exactly like the activity write-back (RunCompile).
            // Leaving it unstamped produced the wedge state
            // Ok + assembly-set + CompiledFrameworkVersion='' ⇒
            // HasUsableBuild=false forever (nothing re-triggers:
            // kickoff needs status null) — the 2-core CI flake's
            // terminal signature. Safe: a fresh success is either a
            // real Roslyn run against the live framework or a
            // cache-hit DLL the loader already verified is NEWER
            // than the framework build (LoadNodeAssembly deletes
            // older-than-framework DLLs). Hydrate paths
            // (freshCompile=false) keep the persisted value — they
            // must never erase an ABI-staleness marker.
            //
            // 🚨 AND THE IDENTITY TRAVELS WITH THE COORDINATES (#3472). ResolvedStoreVersion
            // argues, three fields up, that "the path and the version are ONE reference, so they
            // must come from ONE source" — pairing retained bytes with a key that was never
            // theirs is the #1368 defect. The framework identity is the FOURTH member of that
            // reference and it was left out of the rule: a hydrate that RESOLVED bytes carried a
            // foreign stamp forward over them, producing a record that says Ok, names bytes the
            // store just handed us, and declares those bytes unloadable. HasUsableBuild is then
            // false forever, every per-instance activation takes the ABI-stale recompile path,
            // and after MaxRecompileAttempts the instance binds the fallback configuration for
            // the grain's whole life — "Area not found", under a green compilationStatus. That is
            // the exact shape two CRM types wore on a client portal for two and a half hours on
            // 2026-09-06.
            //
            // So the identity is decided by the SAME predicate the coordinates are: a reference
            // that came from the response names bytes THIS process resolved, and this process
            // resolved them under its own framework identity — the assembly store's key carries
            // the framework tag, and NodeTypeBuildIdentity refuses the resolve outright when the
            // record's identity is not ours. A reference that was RETAINED (the producer uploaded
            // nothing: memory:// compile, Null store, unreadable bytes) keeps the persisted
            // identity, because retained coordinates and a live identity would be the same
            // record-names-something-that-is-not-there defect reached the other way round — and
            // it is the only case where an ABI-staleness marker is real and must not be erased.
            CompiledFrameworkVersion = freshCompile || ReferenceCameFromResponse(response)
                ? NodeTypeCompilationHelpers.FrameworkVersion
                : def.CompiledFrameworkVersion,
            // The FLOOR travels with the key, by the same predicate: a fresh compile is THIS
            // build's; a hydrate of a record's bytes keeps the record's producer.
            CompiledPlatformVersion = freshCompile
                ? NodeTypeCompilationHelpers.LivePlatformVersion
                : def.CompiledPlatformVersion,
            // Settled Ok: the failure verdict, and the build it was formed on, are gone.
            FailedPlatformVersion = null,
            // …and so is the source-coverage finding that explained it (#3903): a standing
            // "these declared queries matched nothing" under an Ok record describes a failure the
            // record no longer holds (Systemorph/MeshWeaver.Plugins#7548).
            FailedSourceQueries = null,
        };

    /// <summary>Whether <paramref name="resolved"/> names the bytes the record already names
    /// (#6831). An absent record MVID with a readable resolved one is NEW bytes as far as the record
    /// can tell, so its version is unknown.</summary>
    private static bool SameBytes(string? resolved, string? recorded)
        => string.Equals(resolved, recorded, StringComparison.OrdinalIgnoreCase);


    /// <summary>
    /// The <see cref="IAssemblyStore"/> key version that <see cref="NodeTypeDefinition.LastCompiledVersion"/>
    /// must name after a successful resolve: the one the response echoes
    /// (<see cref="GetCompilationPathResponse.Version"/> — set by the upload on a fresh compile, by
    /// the resolved store key on a hydrate). Falls back to the value already persisted (still a
    /// valid key — the bytes it names are exactly what we just served) and only then to the node's
    /// own version, which is the last-resort guess used when nothing produced a store reference.
    ///
    /// <para>🚨 Never stamp the live node version directly. It is the one value guaranteed to be
    /// WRONG whenever the node advanced after the upload, and it silently converts a healthy
    /// record into one whose store key holds no bytes (issue #1368).</para>
    /// </summary>
    private static long ResolvedStoreVersion(
        GetCompilationPathResponse response, NodeTypeDefinition def, MeshNode curr)
        // The path and the version are ONE reference, so they must come from ONE source.
        // LatestAssemblyPath above takes response.ContentPath and falls back to the persisted
        // value when the producer uploaded nothing (memory:// compile, no configurations, Null
        // store, unreadable bytes). Taking the version from the response while the PATH fell
        // back to def would pair the retained bytes with a key that was never theirs — the same
        // record-names-an-empty-shelf defect, just reached the other way round.
        => StoreVersionFromResponse(response)          // path came from the response: take its key
           ?? def.LastCompiledVersion ?? curr.Version; // path retained: retain its key

    /// <summary>
    /// The store key the response CARRIES, or null when the producer supplied no reference at all.
    /// Extracted so <see cref="ResolvedStoreVersion"/> and the
    /// <see cref="NodeTypeDefinition.CompiledFrameworkVersion"/> stamp read the LITERAL same
    /// predicate: the coordinates, the store key and the framework identity are one reference, and
    /// two of them deciding "came from the response" differently is how a record starts describing
    /// a build that is not the one being served (#1368, #3472).
    /// </summary>
    private static long? StoreVersionFromResponse(GetCompilationPathResponse response)
        => !string.IsNullOrEmpty(response.ContentPath)
           && long.TryParse(response.Version, out var v) && v > 0
            ? v
            : null;

    /// <summary>Whether this response carried a store reference of its own — see
    /// <see cref="StoreVersionFromResponse"/>.</summary>
    private static bool ReferenceCameFromResponse(GetCompilationPathResponse response)
        => StoreVersionFromResponse(response) is not null;

    private static GetCompilationPathResponse Fail(string? version, string error, ActivityLog? log = null) =>
        new(Success: false,
            AssemblyLocation: null,
            Collection: null,
            Version: version,
            Error: error,
            HubConfiguration: null,
            Log: log);

    /// <summary>
    /// Dispatches an <see cref="IAssemblyStore"/> lookup. Sentinel collection
    /// <c>"framework"</c> routes to <see cref="FrameworkAssemblyStore"/>; any
    /// other value routes to the registered <see cref="IAssemblyStore"/>.
    /// </summary>
    private static IObservable<string?> ResolveAssembly(
        IMessageHub hub, string? collection, string nodeTypePath, long version,
        string? contentPath = null, string? assemblyMvid = null)
    {
        if (string.IsNullOrEmpty(collection)) return Observable.Return<string?>(null);
        var store = string.Equals(collection, FrameworkAssemblyStore.CollectionName, StringComparison.Ordinal)
            ? (IAssemblyStore)FrameworkAssemblyStore.Instance
            : hub.ServiceProvider.GetService<IAssemblyStore>() ?? NullAssemblyStore.Instance;
        // 🚨 By IDENTITY, not by key: the record names the content path and MVID it published,
        // and several builds can share one version key (see IAssemblyStore.TryGetBuildPath).
        return store.TryGetBuildPath(nodeTypePath, version, contentPath, assemblyMvid);
    }

    /// <summary>
    /// Parses the leading <c>yyyyMMddHHmmss</c> timestamp from a Release version
    /// (<c>{yyyyMMddHHmmss}-{8hash}</c>) into a long usable as the store version
    /// key. Returns 0 when the version string does not match — store miss
    /// falls through to the fail path.
    /// </summary>
    private static long TryParseReleaseVersion(string? version)
    {
        if (string.IsNullOrEmpty(version)) return 0;
        var dash = version.IndexOf('-');
        var head = dash > 0 ? version[..dash] : version;
        return long.TryParse(head, out var v) ? v : 0;
    }
}
