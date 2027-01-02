using System;
using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph;

/// <summary>
/// The client surface of the build protocol (<c>Doc/Architecture/BuildCoordination</c>).
/// Everything is durable node state on Build nodes (<see cref="BuildNodeType.RootPath"/> and its
/// chunk children), written through <c>GetMeshNodeStream(path).Update(...)</c> and observed
/// through the same stream — no lease files, no request/response types, no in-memory gates.
///
/// <para>Claims: a candidate REGISTERS (<see cref="RequestBuildClaim"/>, a merge-safe
/// per-candidate map entry) and the node's own hub GRANTS (the arbiter installed by
/// <see cref="BuildNodeType"/>); the candidate then observes the grant on the stream
/// (<see cref="ObserveBuildClaim"/>). Holder-side writes go through
/// <see cref="UpdateBuildAsHolder"/>, which no-ops unless the caller still holds the claim —
/// a builder that lost its claim to staleness cannot corrupt its successor's state.</para>
///
/// <para>🚨 <b>Who holds the build is decided on the claim LOCK</b>
/// (<see cref="BuildNodeType.ClaimPath"/>), not on the Build node — a mirror is per-cluster and is
/// flushed wholesale, so a field on it cannot be exclusive across clusters (#1424). The lock is
/// touched by exactly three operations, all conditional: the arbiter's compare-and-set grant,
/// <see cref="BeatBuildClaim"/>'s stamp refresh, and <see cref="ReleaseBuildClaim"/>. Everything
/// else on this surface is ordinary node state.</para>
/// </summary>
public static class BuildCoordinationExtensions
{
    /// <summary>
    /// Ensures a Build node exists at <paramref name="path"/> — the "materialize once" step.
    /// Idempotent under concurrency: a lost create race resolves by re-reading the node the
    /// winner created; any other create fault propagates.
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="path">Node path; defaults to the build root.</param>
    /// <param name="initial">Initial content when this call creates the node.</param>
    /// <returns>Cold observable emitting the existing or newly created node.</returns>
    public static IObservable<MeshNode> EnsureBuildNode(
        this IMessageHub hub, string path = BuildNodeType.RootPath, BuildState? initial = null)
    {
        // Create-first, no existence pre-read: a stream subscribe on a MISSING node surfaces a
        // routing NotFound error (MeshNodeStreamCache.IsMissingNodeFailure), so probing before
        // creating is exactly backwards. "Already exists" — whether from an earlier boot or a
        // concurrent Ensure losing the race — IS the success case: the node this call must
        // guarantee is there. Any other create fault propagates.
        var workspace = hub.GetWorkspace();
        return hub.ServiceProvider.GetRequiredService<IMeshService>()
            .CreateNode(NewBuildNode(path, initial))
            .Catch((Exception ex) =>
                ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase)
                    ? workspace.GetMeshNodeStream(path).Where(n => n is not null).Take(1)
                    : Observable.Throw<MeshNode>(ex));
    }

    /// <summary>
    /// Registers <paramref name="holder"/> as a claim candidate on the Build node. The entry is
    /// keyed by holder id (merge-safe across concurrent candidates); an existing registration
    /// keeps its original <see cref="BuildClaimRequest.RequestedAt"/> so re-requests cannot jump
    /// the queue. The grant arrives on the stream — observe it with <see cref="ObserveBuildClaim"/>.
    ///
    /// <para>The registration also carries this candidate's cluster-membership identity, taken from
    /// the calling hub's <see cref="IClusterMembership"/> when there is one. That is what lets the
    /// arbiter later ask the cluster whether this holder is still running, instead of aging a
    /// heartbeat — see <c>BuildNodeType.Arbitrate</c>. No cluster (monolith, test, dev) simply
    /// stamps nothing and keeps the clock.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">This candidate's unique id (e.g. pod name + process guid).</param>
    /// <param name="frameworkVersion">The framework fingerprint the candidate would build for.</param>
    /// <param name="path">Node path; defaults to the build root.</param>
    /// <returns>Cold observable emitting the node after the registration write.</returns>
    public static IObservable<MeshNode> RequestBuildClaim(
        this IMessageHub hub, string holder, string frameworkVersion,
        string path = BuildNodeType.RootPath, int priority = 0)
    {
        var identity = hub.ServiceProvider.GetService<IClusterMembership>()?.LocalIdentity;
        return hub.EnsureBuildNode(path)
            // 🚨 The TYPED overload (#3623). `ContentAs<BuildState>(…) ?? new BuildState()` gave the
            // same empty state for "the node has no content yet" and for "the content is present
            // and this build cannot read it" — and a registration written on the second reading
            // publishes that empty state, dropping every OTHER candidate's registration, the live
            // ClaimedBy/Status and every StoodDown mark. The build is then locked to a holder the
            // record no longer names, which HolderStillHoldsIt defends by design (#1355). Here
            // `null` means ABSENT and only absent; unreadable content faults the observable and the
            // registration is refused rather than published over the real one.
            //
            // The former `if (curr is null) return curr!;` guard is gone because it was already
            // dead: MeshNodeStreamExtensions.UpdateQueued runs EnsureTypedContent(node, …) — which
            // dereferences node.Content — before it invokes any update lambda, so a null node
            // cannot reach here through either the own or the cached write path.
            // Registered once per holder, so it may be decided again on newer state (#9206).
            .SelectMany(_ => hub.GetWorkspace().GetMeshNodeStream(path).UpdateAtomic<BuildState>((curr, content) =>
            {
                var state = content ?? new BuildState();
                if (state.ClaimedBy == holder) return curr;
                if (state.RequestedClaims?.ContainsKey(holder) == true) return curr;
                return curr with
                {
                    Content = state with
                    {
                        RequestedClaims = (state.RequestedClaims
                            ?? ImmutableDictionary<string, BuildClaimRequest>.Empty)
                            .SetItem(holder, new BuildClaimRequest(
                                frameworkVersion, DateTime.UtcNow, identity, priority)),
                        // Registering again is the opposite of standing down, and clearing our OWN
                        // key here is what keeps BuildState.StoodDown from outliving its purpose:
                        // a holder id that is a candidate again must never be refused a grant by a
                        // mark left from a previous build.
                        StoodDown = state.StoodDown?.Remove(holder),
                    }
                };
            }));
    }

    /// <summary>
    /// Emits the node's <see cref="BuildState"/> each time <paramref name="holder"/> holds the
    /// claim — the first emission is the grant. Callers bound the wait with <c>.Timeout(...)</c>.
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">The candidate id passed to <see cref="RequestBuildClaim"/>.</param>
    /// <param name="path">Node path; defaults to the build root.</param>
    /// <returns>Hot observable of granted states.</returns>
    public static IObservable<BuildState> ObserveBuildClaim(
        this IMessageHub hub, string holder, string path = BuildNodeType.RootPath)
        => hub.GetWorkspace().GetMeshNodeStream(path)
            .Select(node => node?.ContentAs<BuildState>(hub.JsonSerializerOptions))
            .Where(state => state?.ClaimedBy == holder)
            .Select(state => state!);

    /// <summary>
    /// Applies <paramref name="change"/> to the node's state ONLY while <paramref name="holder"/>
    /// still holds the claim, as THIS hub's copy of the node reports it; otherwise the write is a
    /// no-op. The intent is that a superseded builder's late writes land on nothing.
    ///
    /// <para>🚨 <b>The guard is evaluated on a copy this hub does not own, so it can refuse a write
    /// the owner would have accepted — silently (#4708).</b> A candidate does not own the Build
    /// node: the lambda runs against this hub's mirror, or against the locally computed state its
    /// own predecessor on the stream cache's per-path queue handed forward, and when that copy
    /// disagrees the lambda returns the node UNCHANGED. The write path then posts nothing and
    /// completes the caller as a SUCCESS (<c>IsRecordNoOp</c>; everything it logs is at
    /// <c>Debug</c>). That is the general failure of
    /// <c>Doc/Architecture/ConditionalWritesAcrossHubs</c> in its strongest form — not one member
    /// absent from the patch, but no patch at all.</para>
    ///
    /// <para>So this is NOT the surface for a transition whose loss matters. The TERMINAL
    /// transitions — a build completing or failing, on the root or on a chunk — go through
    /// <see cref="ReportBuildOutcome"/>, which states a fact under the holder's own key and lets
    /// the node's OWN hub decide whether the reporter still holds the claim
    /// (<see cref="BuildNodeType.FoldReportedOutcomes"/>, serialised against fresh state). What
    /// remains here is the PROGRESS surface — the heartbeat's visible stamp and the chunk plan —
    /// where a refused write costs a stale projection that the next write or the next pass
    /// restates, never a build that ends on nothing.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">The claim holder performing the write.</param>
    /// <param name="change">State transition to apply.</param>
    /// <param name="path">Node path; defaults to the build root.</param>
    /// <returns>Cold observable emitting the node after the write.</returns>
    public static IObservable<MeshNode> UpdateBuildAsHolder(
        this IMessageHub hub, string holder, Func<BuildState, BuildState> change,
        string path = BuildNodeType.RootPath)
        => hub.GetWorkspace().GetMeshNodeStream(path).Update(curr =>
        {
            var state = curr?.ContentAs<BuildState>(hub.JsonSerializerOptions);
            if (curr is null || state?.ClaimedBy != holder) return curr!;
            return curr with { Content = change(state) };
        });

    /// <summary>
    /// Refreshes the holder's liveness stamp. Call on <see cref="BuildNodeType.HeartbeatInterval"/>.
    ///
    /// <para>Two writes, one meaning: the visible stamp on the Build node, and — the load-bearing
    /// one — the stamp on the claim LOCK, which is what every cluster's arbiter ages when membership
    /// has no opinion about the holder (across clusters it never has). The lock write is a
    /// compare-and-set that no-ops unless this holder still owns the lock, so a superseded builder's
    /// heartbeat cannot keep a claim it no longer has alive.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">The claim holder.</param>
    /// <param name="path">Node path; defaults to the build root.</param>
    /// <returns>Cold observable emitting the node after the write.</returns>
    public static IObservable<MeshNode> BeatBuildClaim(
        this IMessageHub hub, string holder, string path = BuildNodeType.RootPath)
        => hub.UpdateBuildAsHolder(holder, s => s with { HeartbeatAt = DateTime.UtcNow }, path)
            .SelectMany(node => OnOwnLock(
                    hub, holder, path,
                    (storage, held, state, options) => storage.WriteIfVersion(
                        held with
                        {
                            Content = state with { HeartbeatAt = DateTime.UtcNow },
                            Version = MeshNode.NextVersion(held.Version),
                        },
                        held.Version,
                        options))
                .Select(_ => node));

    /// <summary>
    /// Releases the claim LOCK — the step that lets any cluster's arbiter grant the next candidate.
    /// A no-op unless <paramref name="holder"/> still owns the lock, so a superseded builder's
    /// completion cannot release its successor's claim.
    ///
    /// <para><see cref="CompleteBuild"/> and <see cref="FailBuild"/> chain this automatically;
    /// call it directly only where a claim is released WITHOUT going through them — the chunk
    /// close-out in <c>BuildProtocolDriver</c>, which clears the claim fields itself.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">The claim holder releasing the build.</param>
    /// <param name="path">The Build node (root or chunk) whose claim is released.</param>
    /// <returns>Cold observable completing when the lock is gone (or was never ours).</returns>
    public static IObservable<System.Reactive.Unit> ReleaseBuildClaim(
        this IMessageHub hub, string holder, string path)
        => OnOwnLock(
            hub, holder, path,
            (storage, held, _, _) => storage.DeleteIfExists(held.Path).Select(_ => (bool?)true));

    /// <summary>
    /// Reads the claim lock for <paramref name="path"/> and runs <paramref name="act"/> only while
    /// <paramref name="holder"/> still owns it. The read-then-act window is safe because every
    /// action is itself conditional (a compare-and-set on the version read, or a rowcount-gated
    /// delete) — the lock's whole point is that no write to it is unconditional.
    /// </summary>
    private static IObservable<System.Reactive.Unit> OnOwnLock(
        IMessageHub hub,
        string holder,
        string path,
        Func<IStorageAdapter, MeshNode, BuildState, JsonSerializerOptions, IObservable<bool?>> act)
    {
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (storage is null)
            return Observable.Return(System.Reactive.Unit.Default);
        var options = hub.JsonSerializerOptions;
        return storage.Read(BuildNodeType.ClaimPath(path), options)
            .Take(1)
            .SelectMany(held =>
            {
                var state = held?.ContentAs<BuildState>(options);
                return held is null || state?.ClaimedBy != holder
                    ? Observable.Return(System.Reactive.Unit.Default)
                    : act(storage, held, state, options).Select(_ => System.Reactive.Unit.Default);
            });
    }

    /// <summary>
    /// 🚨 THE terminal holder-side write: <paramref name="holder"/> STATES how its build ended,
    /// under its own key in <see cref="BuildState.ReportedOutcomes"/>, and the node's OWN hub draws
    /// the conclusion (<see cref="BuildNodeType.FoldReportedOutcomes"/>). The claim LOCK is then
    /// dropped, which is what actually frees the build for the next candidate in ANY cluster —
    /// clearing the node's projection alone would only free it here.
    ///
    /// <para><b>Why this is not <see cref="UpdateBuildAsHolder"/> (#4708).</b> That primitive asks
    /// "am I still the holder?" on a copy this hub does not own, and answers a stale copy by
    /// returning the node UNCHANGED — which posts nothing and reports SUCCESS. For a terminal
    /// transition that is a build ending on nothing: no GO for the fingerprint,
    /// <see cref="ObserveBuildGo"/> never emitting, and every silo's readiness probe held down,
    /// with nothing logged above <c>Debug</c>. The fact written here is UNCONDITIONAL, so it is
    /// present in the patch whatever this hub's copy showed; it is keyed by the reporter, so it is
    /// merge-safe against every other holder; and the owner CONSUMES it, so nothing accumulates.
    /// The superseded-builder property is not dropped but MOVED: the fold refuses a report from a
    /// holder the owner's own state no longer names, which is the only place that distinction can
    /// be drawn. See <see cref="BuildOutcome"/> and
    /// <c>Doc/Architecture/ConditionalWritesAcrossHubs</c>.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">The claim holder reporting the outcome.</param>
    /// <param name="outcome">How the build ended — see <see cref="BuildOutcome.Completed"/> /
    /// <see cref="BuildOutcome.Failed"/>.</param>
    /// <param name="path">The Build node (root or chunk) whose build ended.</param>
    /// <returns>Cold observable emitting the node after the write.</returns>
    public static IObservable<MeshNode> ReportBuildOutcome(
        this IMessageHub hub, string holder, BuildOutcome outcome,
        string path = BuildNodeType.RootPath)
        // 🚨 The TYPED overload, for the same reason RequestBuildClaim uses it (#3623): a
        // `?? new BuildState()` fallback would publish an empty state over the live claim,
        // every other candidate's registration and every stand-down mark whenever the content
        // is present but unreadable. Here `null` means ABSENT and only absent.
        => hub.GetWorkspace().GetMeshNodeStream(path)
            // Under the holder's own key, so it may be added again on newer state (#9206).
            .UpdateAtomic<BuildState>((curr, content) =>
                BuildNodeType.RecordOutcome(curr, content, holder, outcome))
            // …then drop the LOCK. It is conditional on still owning it, so a superseded builder's
            // report cannot release its successor's claim, and it is what actually frees the build
            // for the next candidate in ANY cluster.
            .SelectMany(node => hub.ReleaseBuildClaim(holder, path).Select(_ => node));

    /// <summary>
    /// Completes the build: reports a GO for <paramref name="go"/>'s fingerprint, which the owner
    /// folds onto the per-fingerprint history (never removing an older GO) before releasing the
    /// claim so the arbiter can grant the next pending candidate.
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">The claim holder completing the build.</param>
    /// <param name="go">The GO record for the fingerprint that was built.</param>
    /// <param name="path">Node path; defaults to the build root.</param>
    /// <returns>Cold observable emitting the node after the write.</returns>
    public static IObservable<MeshNode> CompleteBuild(
        this IMessageHub hub, string holder, BuildGo go, string path = BuildNodeType.RootPath)
        => hub.ReportBuildOutcome(holder, BuildOutcome.Completed(DateTime.UtcNow, go), path);

    /// <summary>
    /// Fails the build: reports the error and releases the claim. The fingerprint gets NO GO —
    /// readiness for that image stays refused, which is the fail-closed behaviour the probe
    /// contract requires.
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">The claim holder failing the build.</param>
    /// <param name="error">What failed — lands on <see cref="BuildState.Error"/>.</param>
    /// <param name="path">Node path; defaults to the build root.</param>
    /// <returns>Cold observable emitting the node after the write.</returns>
    public static IObservable<MeshNode> FailBuild(
        this IMessageHub hub, string holder, string error, string path = BuildNodeType.RootPath)
        => hub.ReportBuildOutcome(holder, BuildOutcome.Failed(DateTime.UtcNow, error), path);

    /// <summary>
    /// THE readiness primitive: emits the GO record once the build root's history covers
    /// <paramref name="frameworkVersion"/>. A silo computes its own fingerprint locally (its Graph
    /// assembly MVID), subscribes here, and holds its health probe not-ready until the emission.
    /// Old-image silos observe their own fingerprint's earlier GO and stay ready throughout a
    /// rollout.
    ///
    /// <para>🚨 This is a subscription to THIS cluster's MIRROR of the build root, so it only ever
    /// emits for a GO this cluster has been told about. A builder in another process publishes to
    /// the same durable row, and the PG <c>LISTEN/NOTIFY</c> feed does cross the process boundary
    /// (since #1816 the partitioned wiring starts the session; <c>ChangeListenerWiringTests</c>
    /// pins it) — but a <c>NOTIFY</c> is delivered only to a LIVE session and is never replayed,
    /// so a mirror activated AFTER that write is still never told. Anything that must not hang on
    /// the answer reads <see cref="ReadBuildGo"/> — the durable witness — rather than waiting to
    /// be told (#1440; the design is Doc/Architecture/DurableStreamsViaMeshNodes).</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="frameworkVersion">The fingerprint to wait for.</param>
    /// <returns>Hot observable emitting the GO record (first emission = go).</returns>
    public static IObservable<BuildGo> ObserveBuildGo(this IMessageHub hub, string frameworkVersion)
        => hub.GetWorkspace().GetMeshNodeStream(BuildNodeType.RootPath)
            .Select(node => node?.ContentAs<BuildState>(hub.JsonSerializerOptions))
            .Select(state => state?.Ready is { } ready
                && ready.TryGetValue(frameworkVersion, out var go) ? go : null)
            .Where(go => go is not null)
            .Select(go => go!)
            .DistinctUntilChanged();

    /// <summary>
    /// READS the GO for <paramref name="frameworkVersion"/> off the DURABLE build root — the same
    /// witness the claim arbiter decides on (<c>BuildNodeType.ArbitrateDurably</c>), and for the
    /// same reason: it is the ONE record a process in another cluster shares with the builder, so
    /// it answers where <see cref="ObserveBuildGo"/> can only wait (#1440).
    ///
    /// <para>Emits the GO record, or <c>null</c>. 🚨 <c>null</c> is deliberately NOT a claim that
    /// there is no GO — it is "this call has no GO to give you", which covers three cases this
    /// overload's callers treat identically: the row carries no GO for that fingerprint; there is
    /// no durable store at all (the mirror IS the whole world there, and <see cref="ObserveBuildGo"/>
    /// is complete on its own); or the read FAILED, which is logged loudly. Collapsing them is safe
    /// only because THIS overload's <c>null</c> branch is the conservative one — it bakes, into
    /// content-addressed stores, which costs at worst one redundant build and can never corrupt.
    /// Fail OPEN, the same asymmetry <c>BuildNodeType.ArbitrateDurably</c> applies, and the reason
    /// no caller may read <c>null</c> as evidence that a build has not happened. Emits exactly once
    /// and completes.</para>
    ///
    /// <para>🚨 <b>A caller whose <c>null</c> branch is NOT "bake" must use
    /// <see cref="ReadBuildGoReading"/> instead</b> (#3404). The collapse above is licensed by what
    /// the caller DOES with it; a caller that refuses readiness on <c>null</c> would be turning a
    /// read it never completed into a definitive negative, which is the one reading this method's
    /// contract forbids.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="frameworkVersion">The fingerprint whose GO is wanted.</param>
    /// <param name="logger">Diagnostics — a failed witness read is reported here.</param>
    /// <returns>Cold observable emitting the GO record or <c>null</c>, then completing.</returns>
    public static IObservable<BuildGo?> ReadBuildGo(
        this IMessageHub hub, string frameworkVersion, ILogger? logger = null)
        => hub.ReadBuildGoReading(frameworkVersion, logger).Select(reading => reading.Go);

    /// <summary>
    /// <see cref="ReadBuildGo"/>, with the THIRD STATE kept (#3404): whether the durable witness
    /// ANSWERED "no GO for this fingerprint" or could not be read at all.
    ///
    /// <para><b>Why the distinction is load-bearing.</b> "The witness says there is no GO" and "the
    /// witness could not be asked" are different facts about the world, and <see cref="ReadBuildGo"/>
    /// renders both as <c>null</c>. That is sound for a caller whose <c>null</c> branch is to BAKE —
    /// a redundant build into a content-addressed store costs one compile and can never corrupt. It
    /// is unsound for a caller whose <c>null</c> branch REFUSES: refusing on
    /// <see cref="BuildGoWitness.Undetermined"/> is refusing on a read that never happened, and
    /// SAYING it refused because there is no GO is a claim the process is not entitled to make.</para>
    ///
    /// <para>🚨 <b>Whether the witness is in a different failure domain from the subscription is
    /// OPEN, and the wiring this used to assert is measurably absent.</b> It said that in the
    /// fleet's portal wiring <see cref="IStorageAdapter"/> IS <c>RoutingProxyAdapter</c>, so this
    /// read would travel the same hub transport a <c>SubscribeRequest</c> does and arrive as the
    /// same <see cref="TimeoutException"/>. Measured 2026-09-19: <c>AddPartitionStorageHubs</c>,
    /// the only thing that installs that proxy, has no caller anywhere — not in this repository's
    /// <c>src/</c> or <c>test/</c>, not in any <c>.cs</c> source of <c>MeshWeaver.Plugins</c> — and
    /// <c>PartitionStorageRouter</c> says so about itself ("Stage 1 stub … currently dead code on
    /// the main message path"). So this read is <c>PersistenceService</c> over its backend, a store
    /// round-trip, and the shared-domain claim needs re-measuring against THAT path before it is
    /// relied on (<c>Doc/Architecture/UndeterminedIsNotNo</c>). What does NOT depend on the answer,
    /// and is this method's whole reason to exist: a read that never happened must not be laundered
    /// into "no GO recorded", whichever transport it used.</para>
    ///
    /// <para>Emits exactly once and completes. Never throws: a failed read becomes
    /// <see cref="BuildGoWitness.Undetermined"/> carrying its exception, and is still logged here at
    /// Warning because this is the only place the storage fault is seen.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="frameworkVersion">The fingerprint whose GO is wanted.</param>
    /// <param name="logger">Diagnostics — a failed witness read is reported here.</param>
    /// <returns>Cold observable emitting the reading, then completing.</returns>
    public static IObservable<BuildGoReading> ReadBuildGoReading(
        this IMessageHub hub, string frameworkVersion, ILogger? logger = null)
    {
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (storage is null)
            return Observable.Return(BuildGoReading.Undetermined(
                $"no {nameof(IStorageAdapter)} is registered in this process, so there is no "
                + "durable witness to ask — this cluster's mirror is the whole world here"));

        var options = hub.JsonSerializerOptions;
        return storage.Read(BuildNodeType.RootPath, options)
            .Take(1)
            .Select(node =>
            {
                if (node is null)
                    return BuildGoReading.NotRecorded(
                        $"the durable row at '{BuildNodeType.RootPath}' does not exist — no build "
                        + "has ever been recorded on this store");

                // 🚨 .ContentAs, never a cast — and a content that does NOT materialize is a read
                // that did not answer, not a row that says "no". An untyped JsonElement here would
                // otherwise read exactly like an empty Ready map.
                var state = node.ContentAs<BuildState>(options);
                if (state is null)
                    return BuildGoReading.Undetermined(
                        $"the durable row at '{BuildNodeType.RootPath}' exists but its content did "
                        + $"not materialize as {nameof(BuildState)} — the witness was read, but it "
                        + "did not answer");

                return state.Ready is { } ready && ready.TryGetValue(frameworkVersion, out var go)
                    ? BuildGoReading.Found(go)
                    : BuildGoReading.NotRecorded(
                        $"the durable row carries no GO for framework {frameworkVersion} "
                        + $"({state.Ready?.Count ?? 0} other fingerprint(s) recorded)");
            })
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "Build GO: could not read the durable witness at {Path} for {Fingerprint} — "
                    + "the reading is UNDETERMINED, which is NOT evidence that the build has not "
                    + "happened. A caller that bakes on this is conservative; a caller that "
                    + "refuses readiness on it must say the witness was unreadable, never that "
                    + "there is no GO",
                    BuildNodeType.RootPath, frameworkVersion);
                return Observable.Return(BuildGoReading.Undetermined(
                    $"the durable witness at '{BuildNodeType.RootPath}' could not be read: "
                    + ex.Message,
                    ex));
            });
    }

    /// <summary>
    /// STANDS DOWN as a claim candidate: removes <paramref name="holder"/>'s pending registration
    /// and, if the arbiter granted it in the meantime, gives the claim straight back.
    ///
    /// <para>🚨 Registering is not free to abandon. <see cref="RequestBuildClaim"/>'s entry survives
    /// until a grant consumes it, and the arbiter grants to whoever is queued the moment the build
    /// falls free — so a candidate that stopped listening is handed a build nobody will ever run.
    /// It then holds a claim with <see cref="BuildStatus.Planning"/>, never heartbeats, and — because
    /// its process is alive and the cluster says so — is NEVER taken over
    /// (<c>HolderStillHoldsIt</c> defends a live holder by design). The next image's fingerprint can
    /// then never be claimed and never gets a GO, which holds every silo's readiness down. A
    /// candidate that reaches its answer some other way must therefore say so here (#1440).</para>
    ///
    /// <para>Both halves are conditional and merge-safe: the registration is removed only if it is
    /// still ours (its own key — RFC 7396 safe against concurrent candidates), the projection is
    /// cleared only while we are the named holder and the build has not started, and
    /// <see cref="ReleaseBuildClaim"/> drops the durable lock only if we own it.</para>
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="holder">The candidate standing down.</param>
    /// <param name="path">Node path; defaults to the build root.</param>
    /// <returns>Cold observable emitting the node after the write.</returns>
    public static IObservable<MeshNode> WithdrawBuildClaim(
        this IMessageHub hub, string holder, string path = BuildNodeType.RootPath)
        // 🚨 The DECISION lives in BuildNodeType.StandDown, next to ApplyGrant and Arbitrate, so
        // the three writers of a claim are one readable set — and so a test can drive the REAL
        // merge patch this ships (ComputeMergePatchDiff) rather than a hand-rolled stand-in. The
        // patch is why the record half exists: see StandDown and ReleaseStoodDownClaim (#1193).
        => hub.GetWorkspace().GetMeshNodeStream(path).Update(curr =>
                BuildNodeType.StandDown(curr!, holder, hub.JsonSerializerOptions, DateTime.UtcNow))
            .SelectMany(node => hub.ReleaseBuildClaim(holder, path).Select(_ => node));

    private static MeshNode NewBuildNode(string path, BuildState? initial)
    {
        var split = path.LastIndexOf('/');
        if (split <= 0 || split == path.Length - 1)
            throw new ArgumentException(
                $"Build node path '{path}' must contain a namespace and an id.", nameof(path));
        return new MeshNode(path[(split + 1)..], path[..split])
        {
            NodeType = BuildNodeType.NodeType,
            Content = initial ?? new BuildState(),
        };
    }
}
