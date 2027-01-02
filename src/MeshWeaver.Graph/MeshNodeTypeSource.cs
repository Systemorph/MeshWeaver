using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Domain;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph;

/// <summary>
/// TypeSource for MeshNode that bridges a routing-supplied own-node observable
/// into the workspace and dispatches workspace writes:
/// <list type="bullet">
///   <item><b>Adds (create) and Deletes</b> go straight to <see cref="IStorageAdapter"/>
///   — insta write, no queue. These are infrequent and ordering matters
///   (descendants must see parent state immediately).</item>
///   <item><b>Updates</b> are dispatched through the per-node hub's actor inbox
///   as <see cref="SaveMeshNodeRequest"/> messages — the handler in
///   <see cref="MeshDataSourceExtensions"/> calls <c>SaveNode</c>. Updates from
///   editing surfaces can fire in rapid succession; the inbox serialises them
///   per node without blocking the workspace pipeline.</item>
/// </list>
///
/// <para>🚨 <b>#2087 — a genuine CREATE announces on <see cref="IMeshChangeFeed"/>.</b>
/// An "add" here is add-relative-to-THIS-source-instance, not necessarily globally new (see the
/// comment on the add-classification below): a reactivated hub can re-classify its own
/// already-durable node as an "add" too. Only the genuinely-new case (the incoming node's
/// <see cref="MeshNode.Version"/> is 0 — never minted before) publishes
/// <see cref="MeshChangeEvent.Created"/> via <see cref="StorageAdapterChangeFeedExtensions.WriteAndPublishCreated"/>;
/// a re-add of already-durable content stays a bare write, exactly as before — the row was
/// already reachable, and announcing it again would double-fire every subscriber that treats
/// Created as "this happened right now" (e.g. <c>AccessGrantNotifier</c>, the invite
/// <c>EventSubscription</c>s) on every idle-recycle. Without this, a genuinely new node whose
/// FIRST durable write lands here (its own per-node hub's create-flush racing
/// <see cref="Initialize"/>'s durable-seed read — see <c>ApplyUpdateViaStream</c> in
/// <c>MeshExtensions.cs</c>, "how imported nodes land when the create race is lost") is invisible
/// to the mesh that wrote it: <c>PathResolutionService</c>'s cache never learns the path exists,
/// and routing answers <c>No node found at '…'</c> for the life of the process — the #817/#824
/// announce-loss class. Deletes have no such ambiguity (a path leaving the collection is always a
/// genuine delete) and always announce via <see cref="StorageAdapterChangeFeedExtensions.DeleteAndPublish"/>.</para>
/// </summary>
public record MeshNodeTypeSource : TypeSourceWithType<MeshNode, MeshNodeTypeSource>, IReportsInitialLoadProgress
{
    // Which half of Initialize's Concat is outstanding — read only by the DataContext init
    // time-box's diagnostic (IReportsInitialLoadProgress). A reference, so the record's `with`
    // copies share it, exactly as the data source's initialization ledger is shared.
    private readonly InitialLoadProgress _initialLoad = new();
    private readonly IStorageAdapter? _persistenceCore;
    private readonly string _hubPath;  // e.g., "graph/org1"
    private readonly IWorkspace _workspace;
    private readonly ILogger? _logger;
    private readonly IObservable<MeshNode?>? _ownNodeStream;
    private readonly MeshDataSourceExtensions.OwnNodeCache? _ownNodeCache;
    private readonly OwnNodeStoreState? _storeState;
    private InstanceCollection _lastSaved = new();
    private bool _gateOpenAnnounced;

    // Highest own-node Version this hub has adopted — from the activation seed, from a routing
    // emission, AND from a local write committed through UpdateImpl. Own-node emissions below it
    // are stale snapshots and are dropped (see AcceptOwnNodeEmission).
    //
    // 🚨 UpdateImpl MUST feed this too, not just the Initialize chain. The durable activation
    // seed is an async read on a real backend: it can land AFTER the routing stream seeded and
    // after a local write already advanced the in-RAM node. A floor that only tracked the
    // Initialize chain would then accept that older durable emission and BuildInstanceCollection
    // would reset _lastSaved onto it — clobbering the newer in-RAM commit. Raising the floor on
    // every committed change makes the gate "never move this hub's own node backward", whatever
    // the source.
    private long _ownNodeVersionFloor;

    // 0 until this hub holds own-node state at all — set by RaiseOwnVersionFloor, so it covers
    // BOTH the Initialize chain and a UpdateImpl commit that raced ahead of it. Gates only the
    // "durable seed replaces on strictly-newer" rule in AcceptOwnNodeEmission; a plain int is
    // enough because it is one-way (0 → 1) and never read for mutual exclusion.
    private int _ownNodeAdopted;

    // Pending create / delete buffer. UpdateImpl enqueues here; a debounce
    // timer drains via FlushPendingWrites every DebounceInterval. The dict
    // collapses rapid retargets of the same path into the latest version,
    // so we don't write the same row twice when the workspace pipeline
    // fires UpdateImpl multiple times in quick succession.
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(200);
    // Value carries whether the queued node was GENUINELY new (Version 0 before stamping) at
    // enqueue time — see the #2087 doc note on the class. Preserved through to the flush so the
    // announce decision doesn't have to re-derive it from the (already re-stamped) node.
    private readonly ConcurrentDictionary<string, (MeshNode Node, bool IsInsert)> _pendingSaves = new();
    private readonly ConcurrentBag<string> _pendingDeletes = new();
    private Timer? _debounceTimer;
    private readonly object _timerLock = new();
    // Set true by FlushOnDispose (under _timerLock). Once the hub is tearing down,
    // ResetDebounceTimer must NOT schedule a new Timer: a fresh one-shot Timer is
    // rooted by the process-wide TimerQueue and its callback captures `this` →
    // Workspace → MessageHub, pinning the whole disposed hub graph (confirmed via
    // ClrMD GC-root analysis). A data change racing the async final flush would
    // otherwise re-arm the timer right after FlushOnDispose disposed it.
    private bool _disposed;
    private readonly CompositeDisposable _pendingFlushSubscriptions = new();

    /// <summary>
    /// Severable indirection between the debounce <see cref="Timer"/>'s callback and this source.
    /// The callback captures the CELL, never <c>this</c>; teardown nulls <see cref="Target"/>, so a
    /// timer the TimerQueue is still holding after <c>Dispose</c> can no longer reach the hub graph.
    /// See the note in <c>ResetDebounceTimer</c>.
    /// </summary>
    private sealed class FlushCell
    {
        public MeshNodeTypeSource? Target;
    }

    private readonly FlushCell _flushCell = new();

    // Paths just deleted via IDataChangeNotifier — short-window block list so a
    // workspace UpdateImpl that fires AFTER storage.Delete (per-node hub starting
    // up to handle a recursive delete sees the node in its initial instances
    // snapshot) doesn't resurrect the row. Kept as a plain set: the
    // RecentlyDeletedTtl window is short, the volume is bounded by deletes in
    // flight, and a stale entry only blocks one save that would otherwise be a
    // no-op anyway.
    private static readonly TimeSpan RecentlyDeletedTtl = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _recentlyDeleted = new();

    // Mesh-scoped "delete wins" tombstone (shared across hub instances). The per-hub
    // _recentlyDeleted above only guards a delete-then-add WITHIN this hub instance; this
    // registry carries a delete recorded by the owning hub across to a DIFFERENT hub instance
    // that activates afterward (with a stale Replay(1) own-node snapshot) and would otherwise
    // resurrect the row via the activation-save below. See RecentlyDeletedRegistry.
    private readonly RecentlyDeletedRegistry? _recentlyDeletedRegistry;

    // Latest node the ROUTING-supplied own-node stream has delivered — captured by a
    // ctor-time subscription so the durable-first activation seed can GRAFT the routing
    // node's NON-PERSISTABLE enrichment (the in-process HubConfiguration delegate) onto
    // the raw durable row. The routing node is ENRICHED by ResolveHubConfiguration; the
    // durable row can never carry the delegate (it does not serialize). Without the graft,
    // every HubConfiguration-reading consumer of the workspace's own node — the compile
    // watcher's truly-static exclusion, the first-build kickoff, NodeTypeDataModelAreas —
    // sees null on a durable-first seed and misclassifies a static NodeType as "needs a
    // first build" (the spurious activation compile that rewrote ContentNarrowing's
    // persisted bytes). See GraftRoutingEnrichment.
    private MeshNode? _latestRoutingNode;

    // Mesh-wide $type → CLR-Type map (see IMeshContentTypeRegistry). The per-hub
    // ITypeRegistry consulted first in ResolveJsonElementContent only knows what THIS hub's
    // HubConfiguration registered at construction — and for a dynamic NodeType that is a
    // side effect of MeshDataSource.WithContentType, which never runs when enrichment bound
    // the instance to a fallback config. This registry is the options-independent, process-
    // wide answer the other three degrade seams (ObjectPolymorphicConverter.ReadObject,
    // MeshNodeStreamCache, MeshNodeStreamHandle.EnsureTypedContent) already consult; the
    // OWNING hub's own load was the one seam still missing from that list.
    private readonly Mesh.Services.IMeshContentTypeRegistry? _contentTypeRegistry;

    // Resolved once at construction — see StorageAdapterChangeFeedExtensions.WriteAndPublishCreated
    // / DeleteAndPublish, used by FlushPendingWrites to announce genuine creates/deletes (#2087).
    // May be null (a fixture that never registered a feed); the extension helpers treat that as a
    // no-op publish, so the storage write still runs and emits as usual.
    private readonly IMeshChangeFeed? _changeFeed;

    internal MeshNodeTypeSource(
        IWorkspace workspace,
        object dataSource,
        IStorageAdapter? persistenceCore,
        string hubPath,
        IObservable<MeshNode?>? ownNodeStream = null)
        : base(workspace, dataSource)
    {
        _workspace = workspace;
        _persistenceCore = persistenceCore;
        _hubPath = hubPath;
        // DistinctUntilChanged drops a re-emission that already matches the local state
        // (same Version + content). Replay(1).RefCount() so late subscribers (OwnNodeCache,
        // future consumers) see the routing layer's snapshot. 🚨 The stream is ONE-SHOT on both
        // hosts (OwnNodeStreamHolder): this subscription is held for the hub's life, and when
        // Orleans handed the hub the live cache view of its own path here, that lifetime hold
        // pinned the cache entry — and through its heartbeat the grain — forever (#3432).
        _ownNodeStream = ownNodeStream?
            .DistinctUntilChanged()
            .Replay(1).RefCount();
        // Capture the latest routing emission for the enrichment graft (see
        // _latestRoutingNode). Subscribed at construction so the snapshot is in hand
        // BEFORE Initialize's durable-first seed emits: on Monolith the routing leg is
        // Observable.Return(enriched) (synchronous), on Orleans it replays the node the
        // grain activation already resolved. Subscribing this stream touches no hub or
        // workspace construction — it is the routing layer's already-materialized value.
        if (_ownNodeStream is not null)
        {
            var enrichmentCaptureSub = _ownNodeStream.Subscribe(
                n => Volatile.Write(ref _latestRoutingNode, n),
                _ => { });
            workspace.Hub.RegisterForDisposal(enrichmentCaptureSub);
        }
        _logger = workspace.Hub.ServiceProvider.GetService<ILogger<MeshNodeTypeSource>>();
        _storeState = workspace.Hub.ServiceProvider.GetService<OwnNodeStoreState>();
        _ownNodeCache = workspace.Hub.ServiceProvider
            .GetService<MeshDataSourceExtensions.OwnNodeCache>();
        _recentlyDeletedRegistry = workspace.Hub.ServiceProvider
            .GetService<RecentlyDeletedRegistry>();
        _contentTypeRegistry = workspace.Hub.ServiceProvider
            .GetService<Mesh.Services.IMeshContentTypeRegistry>();
        _changeFeed = workspace.Hub.ServiceProvider.GetService<IMeshChangeFeed>();
        _logger?.LogDebug("MeshNodeTypeSource: Created for hubPath={HubPath} (routingSuppliedStream={Supplied})",
            hubPath, ownNodeStream != null);

        // No WithKeyFunction here: MeshNode's key is its [Key] Id, which the key-function conventions
        // already give the mesh's definition. Re-stating it as an explicit key made an override of
        // MeshNode on every node hub — the one entry a node hub's registry held after the registry
        // became a parent-chained overlay (Doc/Architecture/TypeRegistryLayers).

        // Race guard: when a node is deleted via HandleDeleteNodeRequest's
        // direct storage.Delete (recursive subtree fan-out, not via the
        // workspace), MeshNodeTypeSource's debounce-driven save would
        // otherwise resurrect it. The own-node hub's workspace initialises
        // from storage when the per-node hub starts up to handle the
        // delete — UpdateImpl sees the node as an "add" and queues a save
        // that fires ~200 ms later, AFTER storage.Delete has already
        // succeeded. The DeleteNode handler fires
        // `IDataChangeNotifier.NotifyChange(Deleted)` per path; subscribing
        // and dropping the pending save reconciles the two writers.
        // Storage-level change events were removed. Delete reconciliation
        // for this debounce buffer used to subscribe to a storage Changes
        // feed; that feed is gone. The per-node hub's HandleDeleteNodeRequest
        // is now the only path that mutates the per-node hub's cache.IsDeleted
        // — the debounce sampler's IsDeleted gate above is sufficient to
        // prevent the resurrect-after-delete write race on the OWNING hub.

        // 🚨 SYNC teardown FIRST: stop + dispose the debounce timer and block any
        // re-arm. This runs in the hub's synchronous dispose phase, before the
        // async FlushOnDispose and before the workspace can fire another UpdateImpl,
        // so the TimerQueue-rooted one-shot timer never outlives disposal. Without
        // it the timer's callback captures `this` → Workspace → MessageHub and pins
        // the whole disposed hub graph in the process-wide TimerQueue (ClrMD-confirmed
        // GC-root: TimerQueue → TimerQueueTimer → TimerCallback → MeshNodeTypeSource
        // → Workspace → MessageHub). The async FlushOnDispose re-arm guard alone was
        // too late — UpdateImpl re-armed the timer before the async phase ran.
        _flushCell.Target = this;

        workspace.Hub.RegisterForDisposal(_ =>
        {
            lock (_timerLock)
            {
                _disposed = true;
                _debounceTimer?.Dispose();
                _debounceTimer = null;
                // Sever the cell too: Timer.Dispose does not evict a one-shot timer from the
                // TimerQueue before its due time, so the queue can still hold the callback's
                // state for up to DebounceInterval. Nulling the target makes that residue
                // unable to reach this source (and through it the whole hub graph).
                _flushCell.Target = null;
            }
        });

        // Hub-teardown hook — the final flush of any pending writes so a per-node hub
        // disposing mid-write doesn't lose data. Registered as a REACTIVE dispose action:
        // it RETURNS the flush IObservable (it does not bury a Subscribe inside a void
        // Action), so the hub composes it with the other dispose actions and subscribes
        // the chain on teardown. The flush composes IStorageAdapter.Write/Delete — the
        // storage adapter is mesh-scoped (outlives this per-node hub) and runs its
        // genuinely-async I/O on the mesh IO pool — so the writes land on the pool, not
        // on the hub. The hub never awaits; nothing here is a Task.
        workspace.Hub.RegisterForDisposal(_ =>
        {
            lock (_timerLock)
            {
                _disposed = true; // block any further ResetDebounceTimer re-arm
                _debounceTimer?.Dispose();
                _debounceTimer = null;
                _flushCell.Target = null; // see the sync hook above
            }
            return FlushPendingWrites()
                .Timeout(TimeSpan.FromSeconds(10))
                .DefaultIfEmpty(System.Reactive.Unit.Default)
                .Catch<System.Reactive.Unit, Exception>(ex =>
                {
                    _logger?.LogWarning(ex,
                        "MeshNodeTypeSource: final flush failed for {HubPath}", _hubPath);
                    return Observable.Return(System.Reactive.Unit.Default);
                })
                .Finally(() => _pendingFlushSubscriptions.Dispose());
        });
    }

    /// <summary>
    /// Diffs the incoming instance collection against the last-saved snapshot and
    /// dispatches the resulting persistence work: creates and deletes are queued onto
    /// the debounce flush, updates are version-stamped into the snapshot the diff
    /// bookkeeping keeps (the workspace's own-node persistence sampler saves them).
    /// Also opens the MeshNode init gate when the own node becomes Active/Transient.
    /// </summary>
    /// <param name="instances">The instance collection to persist/update.</param>
    protected override void UpdateImpl(InstanceCollection instances)
    {
        instances = MergePartialUpdates(instances);

        // Race guard: an empty change can race the async Initialize emission
        // (the framework's stream Subscribe loop may invoke Update with an empty
        // InstanceCollection between stream creation and Initialize completion;
        // see Doc/Architecture/InitializationGates.md). When that happens with
        // _lastSaved already populated, the previous behaviour overwrote
        // _lastSaved = empty and every subsequent ReduceToMeshNode returned null
        // — the OrleansHostedHubRoutingTest workspace-propagation symptom.
        if (instances.Instances.Count == 0 && _lastSaved.Instances.Count > 0)
        {
            _logger?.LogDebug("MeshNodeTypeSource.UpdateImpl: no-op empty change for {HubPath} (preserving {Count} loaded entries)",
                _hubPath, _lastSaved.Instances.Count);
            return;
        }

        // Open MeshNode init gate when node becomes Active or Transient
        {
            var ownNode = instances.Instances.Values.OfType<MeshNode>()
                .FirstOrDefault(n => n.Path == _hubPath);
            if (ownNode is { State: MeshNodeState.Active or MeshNodeState.Transient })
            {
                // OpenGate is idempotent and called on EVERY update — the announcement is not:
                // the same "Opening gate" line repeated per heartbeat was pure console flood
                // ("lots of this stuff", maintainer, 2026-09-01). Say it on the transition, once.
                if (!_gateOpenAnnounced)
                {
                    _gateOpenAnnounced = true;
                    _logger?.LogDebug("MeshNodeTypeSource: Opening gate for {HubPath} — node {State} via update", _hubPath, ownNode.State);
                }
                _workspace.Hub.OpenGate(MeshNodeExtensions.MeshNodeInitGateName);
            }
        }

        var adds = instances.Instances
            .Where(x => !_lastSaved.Instances.ContainsKey(x.Key))
            .Select(x => (MeshNode)x.Value)
            .ToArray();

        // Compare content IGNORING Version — a version-only difference is not a real
        // content change. The owner re-stamps Version on every update (below), so without
        // this guard each re-fire of the workspace pipeline would look like a fresh change
        // (a new version per dispatch) and spin an infinite re-stamp loop.
        // 🚨 The comparison here stays REFLECTION-FREE — record Equals only, never
        // MeshNode.SerializedEquals. This runs on the owning hub's data-source pipeline,
        // including while hubs are tearing down, and a NodeType node's Content is an instance
        // of a DYNAMICALLY COMPILED type in a collectible ALC: serializing it forces
        // System.Text.Json to build a JsonTypeInfo by reflecting over a type whose ALC may be
        // unloading — the documented FutuRe SIGSEGV ("post-dispose hub construction walks
        // TypeRegistry over unloading collectible-ALC types", CI run 30660214122, exit=139).
        // The no-op gates that matter run on the WRITE paths (UpdateOwn / UpdateRemote / the
        // owner's patch apply) and refuse a no-op long before it reaches this pipeline, so the
        // serialized comparison buys nothing here and costs a crash.
        // Pair each updated node with the version it PREVIOUSLY carried (_lastSaved) so the
        // re-stamp below can advance from the node's own version (#325) — the per-activation
        // Hub.Version regresses it after a recycle.
        var updates = instances.Instances
            .Where(x => _lastSaved.Instances.TryGetValue(x.Key, out var existing)
                        && existing is MeshNode ex && x.Value is MeshNode nv
                        && !ex.Equals(nv with { Version = ex.Version }))
            .Select(x => (Node: (MeshNode)x.Value,
                          PreviousVersion: ((MeshNode)_lastSaved.Instances[x.Key]).Version))
            .ToArray();

        var deletes = _lastSaved.Instances
            .Where(x => !instances.Instances.ContainsKey(x.Key))
            .Select(x => (MeshNode)x.Value)
            .ToArray();

        // Per-beat counts are TRACE-grade narration (version re-stamps make updates=1 on nearly
        // every emission); Debug speaks only when the SHAPE of the set changed.
        if (adds.Length > 0 || deletes.Length > 0)
            _logger?.LogDebug("MeshNodeTypeSource.UpdateImpl: adds={Adds}, updates={Updates}, deletes={Deletes}",
                adds.Length, updates.Length, deletes.Length);
        else
            _logger?.LogTrace("MeshNodeTypeSource.UpdateImpl: adds=0, updates={Updates}, deletes=0",
                updates.Length);

        // Creates: enqueue for the debounce flush. Dict semantics collapse a
        // burst of UpdateImpl emissions for the same path into a single
        // SaveNode call — important when the workspace pipeline re-fires on
        // each MeshNodeReference reducer notification.
        //
        // Recently-deleted guard: a per-node hub starting up to handle a
        // recursive DeleteNodeRequest sees its own node in the workspace's
        // initial instances snapshot. UpdateImpl then sees an "add" and would
        // resurrect the row 200 ms later. The IDataChangeNotifier delete
        // arrives BEFORE that UpdateImpl, so the path is already on the
        // recently-deleted list — drop the add.
        var nowUtc = DateTimeOffset.UtcNow;
        PruneRecentlyDeleted(nowUtc);
        bool IsTombstoned(MeshNode node)
        {
            var perHubRecentlyDeleted = !string.IsNullOrEmpty(node.Path)
                && _recentlyDeleted.TryGetValue(node.Path, out var deletedAt)
                && nowUtc - deletedAt < RecentlyDeletedTtl;
            // Also honour the MESH-scoped tombstone: this per-node hub may have activated
            // AFTER the delete (fresh instance, empty per-hub set) and be about to resurrect
            // the row from a stale Replay(1) own-node snapshot. The owning hub recorded the
            // delete in the shared registry, so drop the add here. See RecentlyDeletedRegistry.
            if (!perHubRecentlyDeleted
                && !(_recentlyDeletedRegistry?.IsRecentlyDeleted(node.Path) ?? false))
                return false;
            _logger?.LogDebug(
                "MeshNodeTypeSource[{HubPath}]: skip save for recently-deleted {Path}",
                _hubPath, node.Path);
            return true;
        }

        var stampedAdds = adds.Where(node => !IsTombstoned(node)).Select(node =>
        {
            // 🚨 An "add" is add-relative-to-THIS-source-instance, NOT globally new: after an
            // idle-recycle the reactivated hub's _lastSaved starts empty, so its own
            // already-durable node is classified here as a create. Re-persisting that node is
            // NOT a change, so it must NOT get a new version — only a node that has never been
            // versioned (Version 0) is genuinely new and starts at 1 (also the serialization
            // requirement: DefaultIgnoreCondition=WhenWritingDefault OMITS Version 0 from the
            // persisted JSON). Re-stamping a durable node here bumped its version on every
            // reactivation, and off the per-activation hub clock it stamped a REGRESSED value
            // that the debounce flush then wrote over the durable row — the write-rollback of
            // #325 through the create path.
            //
            // 🚨 #2087: the SAME "Version 0 ⇒ genuinely new" test decides whether the flush
            // announces this write on IMeshChangeFeed (see FlushPendingWrites) — captured here,
            // BEFORE the node is re-stamped below, since the stamped copy always carries a
            // non-zero version and would erase the distinction.
            var isInsert = node.Version == 0;
            // For the OWN node, lift to _ownNodeVersionFloor: the highest own-node version this
            // hub has adopted (activation seed, durable-truth rebase). A cache-seeded re-add can
            // carry a version BELOW the floor; saving that carried version is the backward write
            // the MonotonicWriteGuard refuses. Writing AT the floor is accepted (the guard only
            // refuses a strictly-lower version).
            var addFloor = string.Equals(node.Path, _hubPath, StringComparison.OrdinalIgnoreCase)
                ? Math.Max(node.Version, Volatile.Read(ref _ownNodeVersionFloor))
                : node.Version;
            var stamped = node with { Version = addFloor > 0 ? addFloor : MeshNode.NextVersion(0) };
            return (Node: stamped, IsInsert: isInsert);
        }).ToArray();

        foreach (var entry in stampedAdds)
            _pendingSaves[entry.Node.Path] = entry;

        // 🚨 The stamped version goes into the SNAPSHOT this diff bookkeeping keeps
        // (_lastSaved, below), not just the save queue. Otherwise the snapshot and the durable
        // row disagree: a created node persists at Version 1 while the snapshot keeps the
        // incoming 0, and the next diff — which compares against the snapshot — mints 1 again,
        // landing a second, different payload on the version-history row {Id}_1 and silently
        // overwriting the create snapshot (VersionHistoryTest). Same for a re-added durable node
        // lifted to _ownNodeVersionFloor: the snapshot must carry the version the store is about
        // to hold.
        if (stampedAdds.Length > 0)
            instances = instances with
            {
                Instances = instances.Instances.SetItems(
                    stampedAdds.Select(n => new KeyValuePair<object, object>(n.Node.Id, n.Node)))
            };

        // 🚨 Advance the version of an UPDATED node whose incoming version did NOT already
        // advance. The write paths (UpdateOwn, the owner's cross-hub patch apply) bump the
        // version themselves before they commit, so those nodes arrive already carrying their
        // new revision and MUST be left alone — re-stamping them here would bump a single edit
        // TWICE. A node that arrives at its old version came in through a path that did not
        // mint (a sync-stream value update, a client-carried base version): its frame would
        // then look like a duplicate to the change feed and every subscriber's monotonicity
        // guard, and the reconciled update would never reach their mirrors — the
        // read-your-writes-after-update bug. Re-emit those with the next version so
        // propagation advances; the persistence subscriber then saves it.
        if (updates.Length > 0)
        {
            // 🚨 The counter is the node's OWN (previous + 1), never the per-activation hub
            // clock: that clock resets to 0 on reactivation, so a `Version = hubVersion`
            // re-stamp regressed the node's version after a recycle and the authoritative
            // `get`/read then returned a version BELOW the writes it just confirmed (the
            // write-rollback / "v113 read back as v3" of #325).
            // 🚨 Take the max of BOTH the node's previously-saved version AND the version the
            // incoming node carries — plus, for the own node, _ownNodeVersionFloor. _lastSaved
            // is reset wholesale by BuildInstanceCollection from the merge of the durable seed
            // and the CACHE-BACKED routing stream, so PreviousVersion alone can REGRESS after a
            // reactivation whose durable seed lost to a stale replay (the "incoming Version=834
            // is BELOW the stored Version=2423" refusals of 2026-07-30): deriving the stamp
            // from it manufactured a descending mint that MonotonicWriteGuard refused forever.
            var stampedUpdates = updates
                .Select(u => AdvanceVersion(u.Node, u.PreviousVersion))
                .ToArray();
            instances = instances with
            {
                Instances = instances.Instances.SetItems(
                    stampedUpdates.Select(n => new KeyValuePair<object, object>(n.Id, n)))
            };
        }

        // Updates do NOT dispatch saves here — the persistence subscriber on
        // the workspace's MeshNode stream (registered by SubscribeToOwnDeletion
        // in MeshDataSource) handles updates with Sample(200ms) debouncing.
        // The diff bookkeeping above keeps _lastSaved current so create/delete
        // detection on subsequent calls is accurate.

        // Deletes: same debounce queue. Path identity matches the saves dict,
        // so a same-tick add-then-delete cancels the save (paths can't be in
        // both buckets and survive).
        foreach (var node in deletes)
        {
            if (string.IsNullOrEmpty(node.Path)) continue;
            _pendingDeletes.Add(node.Path);
        }

        ResetDebounceTimer();

        // Own-node monotonicity: a committed change is the newest state this hub holds, so it
        // raises the floor that AcceptOwnNodeEmission gates the (possibly late, possibly stale)
        // activation-seed / routing emissions against.
        foreach (var value in instances.Instances.Values)
            if (value is MeshNode n && string.Equals(n.Path, _hubPath, StringComparison.OrdinalIgnoreCase))
            {
                RaiseOwnVersionFloor(n.Version);
                break;
            }

        _lastSaved = instances;
    }

    /// <summary>
    /// The version a CHANGED node commits at: its own when the write path that produced it already
    /// advanced past <paramref name="previousVersion"/> (and, for the own node, reached
    /// <see cref="_ownNodeVersionFloor"/>), otherwise <see cref="MeshNode.NextVersion"/> of the
    /// highest version known for it. Derived from the node, never the per-activation hub clock (#325).
    /// </summary>
    private MeshNode AdvanceVersion(MeshNode node, long previousVersion)
    {
        var isOwn = string.Equals(node.Path, _hubPath, StringComparison.OrdinalIgnoreCase);
        var ownFloor = Volatile.Read(ref _ownNodeVersionFloor);
        var floor = Math.Max(previousVersion, node.Version);
        if (isOwn)
            floor = Math.Max(floor, ownFloor);
        // Already advanced by the write path that produced this change ⇒ that IS the new
        // revision. Only a node still sitting at (or below) its previous version needs the bump.
        var alreadyAdvanced = node.Version > previousVersion && (!isOwn || node.Version >= ownFloor);
        return alreadyAdvanced ? node : node with { Version = MeshNode.NextVersion(floor) };
    }

    /// <summary>
    /// 🚨 <b>A DATA CHANGE THAT CHANGES A NODE COMMITS AT THE NODE'S NEXT VERSION.</b>
    ///
    /// <para>A <see cref="DataChangeRequest"/> carrying a node at the version it replaces — read the
    /// node, change it, send it back: a synced subscriber's write-back, an undo, a script — used to
    /// commit at that OLD version. <see cref="UpdateImpl"/> minted the next version, but only into
    /// its own diff bookkeeping (<see cref="ITypeSource.Update"/> cannot transform the store), so the
    /// store, every mirror and the persistence sampler all held the change at the old version. The
    /// sampler's save then read as "already persisted" against the durable high-water the create
    /// had left (<see cref="PostCommitFlushRegistry"/> — sound only because two distinct own-node
    /// states never share a version), the dispose flush skipped it on the same predicate, and a
    /// recycle reloaded the older row: an acknowledged change, silently gone.</para>
    ///
    /// <para>Minting here, inside the apply turn and before the merge, makes the committed state
    /// carry its own version, so every downstream gate sees a new revision. The rule is exactly the
    /// one <see cref="UpdateImpl"/> applies (<see cref="AdvanceVersion"/>), so a write path that
    /// already advanced the version is not bumped twice, and UpdateImpl then finds nothing left to
    /// mint. A node equal to the stored one but for its version is not a change; when it carries an
    /// OLDER version the stored node commits in its place, so a stale echo never rewinds the version;
    /// a node the store does not hold yet is a create and keeps the create path's stamping.</para>
    /// </summary>
    /// <param name="current">The MeshNode collection as the store holds it now.</param>
    /// <param name="incoming">The nodes the data change carries.</param>
    /// <returns>The nodes to commit, each changed one at its next version.</returns>
    public override InstanceCollection PrepareCommit(InstanceCollection? current, InstanceCollection incoming)
    {
        if (current is null || current.Instances.Count == 0 || incoming.Instances.Count == 0)
            return incoming;
        var prepared = incoming.Instances
            .Select(x => current.Instances.TryGetValue(x.Key, out var existing)
                         && existing is MeshNode ex && x.Value is MeshNode nv
                ? Prepare(x.Key, ex, nv)
                : (KeyValuePair<object, object>?)null)
            .OfType<KeyValuePair<object, object>>()
            .ToArray();
        return prepared.Length == 0
            ? incoming
            : incoming with { Instances = incoming.Instances.SetItems(prepared) };

        KeyValuePair<object, object>? Prepare(object key, MeshNode existing, MeshNode node)
        {
            // Same reflection-free comparison as UpdateImpl's update detection.
            if (!existing.Equals(node with { Version = existing.Version }))
                return new(key, AdvanceVersion(node, existing.Version));
            // Equal but for an OLDER version: not a change, and it must not commit as one — the
            // incoming copy would REWIND the stored version (a stale echo of a state already
            // superseded), and the next mint would then re-use a version already made durable.
            // The stored node stands.
            return node.Version < existing.Version ? new(key, existing) : null;
        }
    }

    /// <summary>Records that this hub now holds own-node state at <paramref name="version"/>:
    /// monotonically (max) raises <see cref="_ownNodeVersionFloor"/> and marks the node adopted.
    /// Lock-free — the workspace pipeline and the Initialize chain both call it, from different
    /// threads.</summary>
    private void RaiseOwnVersionFloor(long version)
    {
        _ownNodeAdopted = 1;
        var current = Volatile.Read(ref _ownNodeVersionFloor);
        while (version > current)
        {
            var prior = Interlocked.CompareExchange(ref _ownNodeVersionFloor, version, current);
            if (prior == current)
                return;
            current = prior;
        }
    }

    private void PruneRecentlyDeleted(DateTimeOffset nowUtc)
    {
        foreach (var kv in _recentlyDeleted)
        {
            if (nowUtc - kv.Value > RecentlyDeletedTtl)
                _recentlyDeleted.TryRemove(kv.Key, out _);
        }
    }

    /// <summary>
    /// The debounce timer's actual work, reached only through <see cref="FlushCell"/>. Subscribe
    /// drives the flush — the observable returns Unit when all ops have settled; the disposable is
    /// retained so FlushOnDispose can wait on in-flight subscriptions during hub teardown. A
    /// faulted flush is unpersisted data — never silent.
    /// </summary>
    private void RunDebouncedFlush()
    {
        var sub = FlushPendingWrites().Subscribe(
            _ => { },
            ex => _logger?.LogWarning(ex,
                "Debounced flush of pending writes failed for {HubPath}", _hubPath));
        _pendingFlushSubscriptions.Add(sub);
    }

    private void ResetDebounceTimer()
    {
        if (_persistenceCore is null) return;
        lock (_timerLock)
        {
            if (_disposed) return; // hub tearing down — don't re-arm a TimerQueue-rooted timer
            // Hub past Started ⇒ shutting down. A flush-echo UpdateImpl during Quiescing
            // was re-arming the debounce timer AFTER the dispose hooks ran, leaving a
            // one-shot TimerQueueTimer whose callback pins MeshNodeTypeSource → Workspace
            // → MessageHub for the whole disposed hub graph (ClrMD-confirmed). Gating on
            // the live RunLevel stops the re-arm at the source, independent of dispose-
            // action ordering.
            if (_workspace.Hub.RunLevel > MessageHubRunLevel.Started) return;
            _debounceTimer?.Dispose();
            // 🚨 The callback reaches this source through a SEVERABLE CELL, never by capturing
            // `this`. Disposing a one-shot Timer does NOT immediately remove it from the
            // process-wide TimerQueue — the queue can keep the TimerQueueTimer (and therefore
            // its TimerCallback's captured state) until the due time passes. With `this`
            // captured, that residue is a live non-stack GC root
            // `TimerQueue → TimerQueueTimer → TimerCallback → MeshNodeTypeSource → Workspace
            // → MessageHub` for up to DebounceInterval after teardown — which is exactly what
            // MeshHubDisposalLeakTest samples, and it cannot tell a self-clearing TimerQueue
            // residue from a permanent static root. Measured: with `this` captured the ClrMD
            // probe finds 9 disposed-but-pinned hubs immediately after teardown and 0 once the
            // debounce interval has elapsed; through the cell it finds 0 immediately.
            // Same severable-indirection idiom as the console-capture fix pinned by
            // ConsoleCaptureExecutionContextLeakTest.
            var cell = _flushCell;
            // 🚨 Created FLOW-FREE: the flush writes and announces EVERY caller's queued saves, so it
            // must not run under the flow of whichever caller re-armed the debounce last
            // (Doc/Architecture/AccessContextPropagation → "A long-lived timer inherits nothing").
            _debounceTimer = FlowFree.Create(() => new Timer(static state =>
            {
                // Null once the source is torn down (FlushOnDispose severs the cell), so a
                // queued-but-disposed timer that still fires is a no-op instead of a resurrection.
                if (state is FlushCell { Target: { } src }) src.RunDebouncedFlush();
            }, cell, DebounceInterval, Timeout.InfiniteTimeSpan));
        }
    }

    /// <summary>
    /// Resolves the freshest known state for a queued save: the entry from <see cref="_lastSaved"/>
    /// (this source's authoritative post-diff collection) when it is still present and carries a
    /// Version at-or-above the queued snapshot, else the queued snapshot itself. Never lets a stale
    /// queued node overwrite newer state — see <see cref="FlushPendingWrites"/>.
    /// </summary>
    private MeshNode CurrentStateFor(MeshNode queued)
    {
        if (_lastSaved.Instances.TryGetValue(queued.Id, out var live)
            && live is MeshNode current
            && current.Version >= queued.Version
            && string.Equals(current.Path, queued.Path, StringComparison.OrdinalIgnoreCase))
            return current;
        return queued;
    }

    /// <summary>
    /// Drains <see cref="_pendingSaves"/> and <see cref="_pendingDeletes"/> into
    /// a composed IObservable&lt;Unit&gt; — each save/delete becomes one step
    /// in a Concat chain that completes only after every op has acked. The
    /// debounce timer subscribes for fire-and-forget; the reactive dispose action
    /// registered in the ctor awaits the same observable on hub teardown so no
    /// in-flight write is lost.
    /// </summary>
    private IObservable<System.Reactive.Unit> FlushPendingWrites()
    {
        if (_persistenceCore is null)
            return Observable.Return(System.Reactive.Unit.Default);

        // 🚨 Flush the node's CURRENT state, never the enqueue-time snapshot. _pendingSaves is
        // populated by the ADD branch of UpdateImpl only; later UPDATES to the same node
        // deliberately bypass this queue (the own-node persistence sampler saves those), so a
        // queued entry is NEVER refreshed. ResetDebounceTimer re-arms the one-shot 200 ms timer on
        // EVERY UpdateImpl, so under sustained churn a create-time entry can sit here across many
        // subsequent acked writes and then be drained by FlushOnDispose at hub teardown — writing
        // the CREATE-time node over a durable row that has since advanced. That is a durable
        // rollback of acked writes (observed: a node at Version 12 / ApiKey "sk-v6" rolled back to
        // Version 2 / ApiKey "sk-v0" by an idle-recycle) and IStorageAdapter.Write has no
        // monotonic guard to catch it. _lastSaved is this source's authoritative post-diff
        // collection, so re-resolving the path against it makes the flush write what the node
        // actually IS at flush time; the queued snapshot is only the fallback for a node that has
        // since left the collection.
        var saves = new List<(MeshNode Node, bool IsInsert)>();
        foreach (var key in _pendingSaves.Keys.ToArray())
            if (_pendingSaves.TryRemove(key, out var entry))
                saves.Add((CurrentStateFor(entry.Node), entry.IsInsert));

        var deletes = new List<string>();
        while (_pendingDeletes.TryTake(out var path))
            deletes.Add(path);

        if (saves.Count == 0 && deletes.Count == 0)
            return Observable.Return(System.Reactive.Unit.Default);

        _logger?.LogDebug("MeshNodeTypeSource: Flushing {Saves} saves, {Deletes} deletes for {HubPath}",
            saves.Count, deletes.Count, _hubPath);

        var options = _workspace.Hub.JsonSerializerOptions;
        // 🚨 #2087: only a GENUINE create (IsInsert — see the comment on stampedAdds in
        // UpdateImpl) announces on IMeshChangeFeed. A re-add of already-durable content (the
        // idle-recycle reclassification) stays a bare write — the row was already reachable, so
        // announcing it again would double-fire every Created subscriber (AccessGrantNotifier,
        // the invite EventSubscriptions) on every reactivation.
        var saveOps = saves.Select(entry =>
        {
            var node = entry.Node;
            var writeObs = entry.IsInsert
                ? _persistenceCore.WriteAndPublishCreated(node, options, _changeFeed)
                : string.Equals(node.Path, _hubPath, StringComparison.OrdinalIgnoreCase)
                    ? _persistenceCore.SaveOwnNode(_workspace.Hub, _storeState, node, options, _logger)
                        // A merged row is taken over by the save itself; the rebase below is for a refusal.
                        .Select(saved => saved is { Merged: true } ? node : saved?.Row)
                    : _persistenceCore.Write(node, options);
            return writeObs
                .Select(saved =>
                {
                    // MonotonicWriteGuard refusal: the stored row is AHEAD of what this hub
                    // just tried to write (forked lineage — see AdoptDurableTruth's doc in
                    // MeshDataSource). Rebase the own node so subsequent writes land. Live
                    // hubs only: a dispose-time flush of a stale snapshot is exactly what
                    // the guard exists to drop, and the refusal is the correct final word.
                    if (saved is not null && saved.Version > node.Version
                        && string.Equals(saved.Path, _hubPath, StringComparison.OrdinalIgnoreCase)
                        && _workspace.Hub.RunLevel <= MessageHubRunLevel.Started)
                    {
                        _logger?.LogWarning(
                            "MeshNodeTypeSource: create-flush at Version={RefusedVersion} for {Path} was refused — "
                            + "durable row is at Version={StoredVersion}. Rebasing onto the durable truth.",
                            node.Version, saved.Path, saved.Version);
                        var accessService = _workspace.Hub.ServiceProvider.GetService<AccessService>();
                        using (accessService?.ImpersonateAsSystem())
                        {
                            _workspace.GetMeshNodeStream(saved.Path)
                                .Update(current => saved.Version > current.Version ? saved : current)
                                .Subscribe(
                                    _ => { },
                                    ex => _logger?.LogWarning(ex,
                                        "MeshNodeTypeSource: durable-truth rebase failed for {Path}", saved.Path));
                        }
                        return System.Reactive.Unit.Default;
                    }
                    if (entry.IsInsert && saved is { Version: > 0 }
                        && string.Equals(saved.Path, _hubPath, StringComparison.OrdinalIgnoreCase))
                        _storeState?.Stored(saved, saved.Version, diverged: false);
                    _logger?.LogDebug("MeshNodeTypeSource: Saved {Path} (version={Version})",
                        saved?.Path, saved?.Version);
                    return System.Reactive.Unit.Default;
                })
                .Catch<System.Reactive.Unit, Exception>(ex =>
                {
                    _logger?.LogError(ex, "MeshNodeTypeSource: SAVE FAILED for {Path} (version={Version})",
                        node.Path, node.Version);
                    return Observable.Return(System.Reactive.Unit.Default);
                });
        });

        // Deletes have no add/re-add ambiguity — a path leaving the collection is always a
        // genuine delete — so always announce (#2087).
        var deleteOps = deletes.Select(path =>
            _persistenceCore.DeleteAndPublish(path, _changeFeed)
                .Select(deleted =>
                {
                    _logger?.LogDebug("MeshNodeTypeSource: Deleted {Path}", deleted);
                    return System.Reactive.Unit.Default;
                })
                .Catch<System.Reactive.Unit, Exception>(ex =>
                {
                    _logger?.LogError(ex, "MeshNodeTypeSource: DELETE FAILED for {Path}", path);
                    return Observable.Return(System.Reactive.Unit.Default);
                }));

        return saveOps.Concat(deleteOps).Concat()
            .DefaultIfEmpty(System.Reactive.Unit.Default)
            .LastAsync();
    }

    /// <summary>
    /// Hub-teardown adapter that runs <see cref="FlushPendingWrites"/> one last
    /// time and waits for completion. Without this, a per-node hub disposing
    /// mid-write loses the in-flight save — the next test reads the file
    /// before it landed on disk and reports "node not found".
    /// </summary>
    private InstanceCollection MergePartialUpdates(InstanceCollection instances)
    {
        var mergedInstances = new Dictionary<object, object>(instances.Instances);
        var anyMerged = false;

        foreach (var kvp in instances.Instances)
        {
            if (kvp.Value is not MeshNode incomingNode)
                continue;

            if (!_lastSaved.Instances.TryGetValue(kvp.Key, out var existingObj) ||
                existingObj is not MeshNode existingNode)
                continue;

            var isPartialUpdate = incomingNode.Content != null &&
                                  string.IsNullOrEmpty(incomingNode.Name) &&
                                  string.IsNullOrEmpty(incomingNode.Category) &&
                                  string.IsNullOrEmpty(incomingNode.Icon);

            if (!isPartialUpdate)
                continue;

            var mergedNode = existingNode with
            {
                NodeType = incomingNode.NodeType ?? existingNode.NodeType,
                Content = incomingNode.Content ?? existingNode.Content
            };

            mergedInstances[kvp.Key] = mergedNode;
            anyMerged = true;

            _logger?.LogDebug("MeshNodeTypeSource: Merged partial update for {Path}", mergedNode.Path);
        }

        return anyMerged
            ? new InstanceCollection(mergedInstances.Values, TypeDefinition.GetKey)
            : instances;
    }

    /// <summary>
    /// Seeds the workspace with the own MeshNode — from DURABLE STORAGE — then the
    /// routing-supplied node.
    /// <para>
    /// The routing layer (Orleans <c>MessageHubGrain</c>, Monolith
    /// <c>MonolithRoutingService</c>) attaches an own-node observable via
    /// <see cref="OwnNodeStreamExtensions.WithOwnNodeStream"/> at hub instantiation. That
    /// stream is ONE-SHOT on both hosts (see <see cref="OwnNodeStreamHolder"/>) and carries, on
    /// Orleans, the enriched node whose non-serialisable <c>HubConfiguration</c> delegate storage
    /// cannot hold — but it is NOT durable state:
    /// both of its legs are caches. <c>PathResolutionService</c> memoizes the resolved
    /// <c>AddressResolution</c> (including its MeshNode snapshot), invalidated only by the
    /// per-silo change feed; <c>MeshNodeStreamCache</c> replays its last seen value. A
    /// reactivation that adopted such a snapshot as its live own-node state loaded an
    /// arbitrarily old node — which the persistence sampler then wrote back OVER newer durable
    /// data. Observed in production shape as <c>Version=12 / ApiKey=sk-v6</c> →
    /// <c>Version=2 / ApiKey=sk-v0</c>: six acknowledged writes destroyed.
    /// </para>
    /// <para>
    /// So the seed is the durable row (<c>Doc/Architecture/MeshNodeVersioning.md</c>: "the node
    /// loads its persisted Version verbatim on activation"), and the routing stream FOLLOWS it,
    /// with every emission passing <see cref="AcceptOwnNodeEmission"/>, which drops any node
    /// whose <see cref="MeshNode.Version"/> regresses below the highest already held.
    /// </para>
    /// <para>
    /// 🚨 <b>Concat (durable settles FIRST), not Merge — the #648/#590/#667 activation family.</b>
    /// The previous <c>Observable.Merge</c> raced the two legs and the framework's initial-store
    /// build (<c>GetInitialValueAsync</c>) takes the FIRST accepted emission and then DISPOSES
    /// the subscription — so on any asynchronous backend (Postgres, blob) the synchronously-
    /// replaying routing cache reliably beat the durable read, the hub seeded an arbitrarily
    /// stale snapshot as live state, and the late durable emission was never even observed.
    /// Every write then minted below the durable row, the MonotonicWriteGuard refused it, and
    /// the <c>AdoptDurableTruth</c> rebase clobbered the acked write in RAM (the #590 "updates
    /// stop persisting" / #648 acked-write-loss shape). Concat subscribes the routing leg only
    /// after the durable read has SETTLED (emitted its row-or-null and completed, or degraded to
    /// Empty on a fault), so when a durable row exists it is by construction the activation
    /// seed. Activation therefore HOLDS for the duration of one storage read — #667's "wait,
    /// don't Not-found": messages queue against the initializing stream instead of being
    /// answered from absent/stale state. A FAULTED read still falls back to the routing leg
    /// (see <see cref="DurableSeed"/>), with the storage-level MonotonicWriteGuard as the
    /// backstop against a rollback from that degraded seed.
    /// </para>
    /// <para>
    /// When no stream is supplied (fixtures that bypass routing), falls back
    /// to a one-shot persistence read so tests that construct a per-node hub
    /// directly continue to work.
    /// </para>
    /// </summary>
    protected override IObservable<InstanceCollection> Initialize(
        WorkspaceReference<InstanceCollection> reference,
        CancellationToken cancellationToken)
    {
        if (_ownNodeStream is not null)
            // Tag the source and filter DOWNSTREAM of the concatenation: Concat subscribes the
            // legs strictly one after the other, so the version bookkeeping and
            // BuildInstanceCollection stay single-threaded — a Where placed on each leg
            // instead would run on that leg's own thread, outside the sequential chain.
            //
            // 🚨 Concat, NOT Merge: the durable read must SETTLE before the cache-backed
            // routing leg may seed — see the contract in this method's doc. The framework's
            // initial-store build takes the FIRST accepted emission and disposes the
            // subscription, so under Merge a stale routing replay that won the race became
            // the activation seed and the late durable row was discarded unobserved.
            //
            // The durable row is grafted with the routing node's non-persistable enrichment
            // (GraftRoutingEnrichment) so a durable-first seed never strips the in-process
            // HubConfiguration delegate that the compile watcher / first-build kickoff /
            // data-model areas read off the workspace's own node.
            return DurableSeed().Select(n => (Node: GraftRoutingEnrichment(n), Durable: true))
                .Concat(_initialLoad.TrackRouting(_ownNodeStream)
                    .Select(n => (Node: n, Durable: false)))
                .Where(e => AcceptOwnNodeEmission(e.Node, e.Durable))
                .Select(e => BuildInstanceCollection(e.Node));

        if (_persistenceCore is not null)
        {
            return _persistenceCore.Read(_hubPath, _workspace.Hub.JsonSerializerOptions)
                .Select(rawNode => BuildInstanceCollection(rawNode));
        }

        // No stream and no persistence — emit empty and open the gate so
        // queued CreateNodeRequest / GetDataResponse traffic isn't held forever.
        _workspace.Hub.OpenGate(MeshNodeExtensions.MeshNodeInitGateName);
        return Observable.Return(_lastSaved);
    }

    /// <summary>
    /// Grafts the ROUTING node's non-persistable enrichment onto the durable activation
    /// seed: the in-process <see cref="MeshNode.HubConfiguration"/> delegate that
    /// <c>ResolveHubConfiguration</c> computed cannot survive a round-trip through storage,
    /// so a durable row read straight from the store never carries it. The durable row stays
    /// authoritative for VERSION and CONTENT (the write-loss family's invariant); only the
    /// delegate rides over — and only when the routing snapshot describes the SAME path.
    /// Consumers of the workspace's own node that key on the delegate (the compile watcher's
    /// truly-static exclusion, the first-build kickoff, <c>NodeTypeDataModelAreas</c>) then
    /// behave identically whether the seed came from the durable read or the routing replay.
    /// Fail-open: no routing snapshot (or no delegate on it) leaves the row untouched.
    /// </summary>
    private MeshNode? GraftRoutingEnrichment(MeshNode? durableRow)
    {
        if (durableRow is null || durableRow.HubConfiguration is not null)
            return durableRow;
        var routing = Volatile.Read(ref _latestRoutingNode);
        if (routing?.HubConfiguration is null
            || !string.Equals(routing.Path, durableRow.Path, StringComparison.OrdinalIgnoreCase))
            return durableRow;
        return durableRow with { HubConfiguration = routing.HubConfiguration };
    }

    /// <summary>
    /// One-shot read of this node's DURABLE row — the authoritative activation seed.
    ///
    /// <para><b>It is an OBSERVATION, never an edit.</b> The version it reads is recorded on
    /// <see cref="PostCommitFlushRegistry"/> so the per-node persistence sampler and the
    /// dispose-time flush cannot write it back — see the comment at the record site for why the
    /// sampler's reference-identity echo gate cannot cover this emission, and what the write-back
    /// costs when a rival replica writes in the same window (#2008/#1432).</para>
    ///
    /// <para><b>This is a raw <see cref="IStorageAdapter.Read"/>, NOT
    /// <c>MeshNodeStreamExtensions.GetMeshNode</c>.</b> It reads the row directly out of the
    /// store; there is no owner round-trip, no routing, and therefore no
    /// <c>ReadTimeoutBehavior</c> in play. The distinction matters because the two APIs sit on
    /// opposite sides of the very hub this seed is bringing up: a mesh read of our OWN path
    /// during our own activation would be circular.</para>
    ///
    /// <para><b>It degrades; it never throws — deliberately.</b> This runs on the activation
    /// path of EVERY per-node hub. An OnError here propagates into the routing layer's
    /// activation subscription (<c>MessageHubGrain.OnActivateAsync</c> →
    /// <c>_hubReadyRaw.OnError</c> + <c>DeactivateOnIdle</c>), so a storage hiccup would stop
    /// being a read error and start being a PARKED node type — the outage class the new strict
    /// <c>GetMeshNode</c> timeout deliberately kept the compile path away from via
    /// <c>ReadTimeoutBehavior.EmitNull</c>. Same reasoning, same choice: an absent row (a
    /// brand-new node whose <c>CreateNodeRequest</c> is still in flight behind the init gate, a
    /// transient node, a read-only partition) emits <c>null</c> and is dropped, and a FAULT is
    /// logged at Warning with the exception and then dropped. Either way the routing stream
    /// still seeds and the hub comes up exactly as it did before this change.</para>
    ///
    /// <para><b>No wall-clock bound, on purpose.</b> <c>Initialize</c> concatenates this read
    /// AHEAD of the routing leg, so a slow read now HOLDS activation for its duration — that is
    /// the design (#667's "wait, don't Not-found"): a cold-partition read under a boot storm
    /// legitimately takes tens of seconds, and answering messages from absent/stale state in
    /// that window is precisely the write-loss family this seed exists to kill. A
    /// <c>Timeout</c> here would re-open that hole on exactly the slow activations that need
    /// the durable seed most — the read either settles truthfully (row, null, or a FAULT that
    /// degrades to the routing leg via the Catch below) or the storage adapter is defective,
    /// and a defective adapter must surface as held callers' bounded errors, not as a silent
    /// stale seed. <c>MonotonicWriteGuardStorageAdapter</c> stays the independent backstop —
    /// a hub whose seed degraded to the cache-backed routing leg still cannot roll the store
    /// back.</para>
    /// </summary>
    private IObservable<MeshNode?> DurableSeed()
    {
        if (_persistenceCore is null)
            return Observable.Empty<MeshNode?>();

        return _initialLoad.TrackSeed(_persistenceCore.Read(_hubPath, _workspace.Hub.JsonSerializerOptions))
            .Do(seed =>
            {
                _logger?.LogDebug(
                    "MeshNodeTypeSource[{HubPath}]: durable activation seed {Outcome} (version={Version})",
                    _hubPath, seed is null ? "found no row" : "read", seed?.Version);
                // 🚨 The seed IS the durable row, so record its version on the per-path high-water
                // that HandleSaveMeshNode / FlushPendingOwnSave consult — the same thing
                // MeshNodeStreamHandle.AdoptPersisted does for the OTHER durable-observation path
                // (a storage change notification), and sound for the same #1249 reason: two
                // DISTINCT own-node states can never share a version, because UpdateImpl re-stamps
                // any own update arriving at or below its previous version with NextVersion. A
                // later LOCAL edit therefore always carries a strictly higher version and still
                // writes; only the observation itself is suppressed. RecordObservedDurable, not
                // Record: a read must never resolve an in-flight flush CLAIM (see its doc).
                //
                // Without this, activation re-persisted the row it had just READ. The
                // reference-identity echo gate in the persistence sampler
                // (MeshDataSourceExtensions.SubscribeToOwnDeletion: !ReferenceEquals(n,
                // OwnNodeCache.PersistedSnapshot)) cannot cover it: PersistedSnapshot is ONE slot,
                // and Initialize builds TWO collections back-to-back (this seed, then the
                // routing-supplied leg) before the workspace delivers either to the sampler — so
                // the slot holds the routing instance and the SEED emission fails the reference
                // test and is dispatched as if it were a local edit. Measured directly: a mirror
                // process activating over a shared store wrote its own seed back on every
                // activation. Harmless while the row has not moved (an equal-version rewrite), but
                // when a rival replica's real write lands first the seed write is a strict
                // REGRESSION: MonotonicWriteGuard refuses it and AdoptDurableTruth then rebases
                // this hub at durable + 1 — a revision the store never held (#1432), reached by a
                // hub that never edited anything. That is the intermittent #2008 failure, and this
                // is its root: an observation must never enter the write path.
                if (seed is not null)
                    _workspace.Hub.ServiceProvider.GetService<PostCommitFlushRegistry>()
                        ?.RecordObservedDurable(seed.Path, seed.Version);
            })
            .Catch<MeshNode?, Exception>(ex =>
            {
                _logger?.LogWarning(ex,
                    "MeshNodeTypeSource[{HubPath}]: durable activation seed read FAILED — this hub falls back to "
                    + "the routing-supplied own-node stream alone, which is cache-backed and may be stale. The "
                    + "storage-level monotonic write guard remains the backstop against a rollback.",
                    _hubPath);
                return Observable.Empty<MeshNode?>();
            });
    }

    /// <summary>
    /// Own-node monotonicity gate: accepts an emission only when its
    /// <see cref="MeshNode.Version"/> is at or above the highest this hub has already
    /// adopted. Nulls (no node at this path yet) are dropped.
    ///
    /// <para><b>Strict regressions only.</b> An EQUAL version passes — a never-mutated node
    /// sits at its seed version forever, and content can legitimately change without a
    /// version-minting write path having run. Only a strictly-lower version is a stale
    /// snapshot, because every mint goes through <see cref="MeshNode.NextVersion"/>, which
    /// floors at <c>current.Version + 1</c>.</para>
    ///
    /// <para><b>Named escape hatch: delete-then-recreate.</b> A same-path recreate legitimately
    /// restarts at <c>Version = 1</c>. The mesh-scoped tombstone (<see cref="RecentlyDeletedRegistry"/>)
    /// is the framework's existing record of exactly that, so a tombstoned path resets the floor
    /// instead of dropping the emission — and so does a path whose tombstone the recreate has already
    /// SUPERSEDED at or below this emission's version (<see cref="RecentlyDeletedRegistry.IsRecreatedAt"/>):
    /// the write seam supersedes synchronously at the commit (#3008), typically before the
    /// routing-supplied own-node stream delivers the recreate here. This mirrors the forward-only own-node refresh the
    /// change-notification handler in <c>MeshDataSourceExtensions.SubscribeToOwnDeletion</c>
    /// already applies ("a persisted snapshot may only REPLACE the in-RAM commit when it is
    /// STRICTLY NEWER").</para>
    ///
    /// <para><b>The durable seed replaces only when STRICTLY newer.</b> The routing-supplied node
    /// is ENRICHED — on Orleans it carries the <c>HubConfiguration</c> delegate and whatever else
    /// <c>ResolveHubConfiguration</c> computed, none of which survives a round-trip through
    /// storage. The durable read is asynchronous on a real backend, so it can land AFTER the
    /// routing stream already seeded at the SAME version; adopting it then would silently swap the
    /// enriched node for the raw row for no gain. So a durable emission is taken when nothing has
    /// been adopted yet, or when it genuinely carries a higher version — the same "strictly newer"
    /// rule the persisted-change refresh in <c>SubscribeToOwnDeletion</c> uses.</para>
    /// </summary>
    /// <param name="node">The emitted own-node candidate.</param>
    /// <param name="isDurableSeed">True for the activation read straight from storage.</param>
    private bool AcceptOwnNodeEmission(MeshNode? node, bool isDurableSeed)
    {
        if (node is null)
            return false;

        var floor = Volatile.Read(ref _ownNodeVersionFloor);

        if (isDurableSeed && _ownNodeAdopted != 0 && node.Version <= floor)
            return false;
        if (node.Version < floor)
        {
            if (_recentlyDeletedRegistry is { } tombstones
                && (tombstones.IsRecentlyDeleted(node.Path)
                    || tombstones.IsRecreatedAt(node.Path, node.Version)))
            {
                _logger?.LogDebug(
                    "MeshNodeTypeSource[{HubPath}]: own-node emission version {Version} is below the floor "
                    + "{Floor}, but the path carries a delete tombstone (live or superseded by a recreate at "
                    + "or below this version) — treating it as a recreate and resetting the floor.",
                    _hubPath, node.Version, floor);
                _ownNodeAdopted = 1;
                Interlocked.Exchange(ref _ownNodeVersionFloor, node.Version);
                return true;
            }

            _logger?.LogWarning(
                "MeshNodeTypeSource[{HubPath}]: DROPPED a stale own-node emission (Version={Version}) below the "
                + "version this hub already holds (Version={Floor}). The routing-supplied own-node stream is "
                + "cache-backed (path-resolution memo / mesh-node stream replay) and can replay a snapshot from "
                + "before a recycle; adopting it would let the persistence sampler write it back over newer "
                + "durable data.",
                _hubPath, node.Version, floor);
            return false;
        }

        // A newer stored row must not replace a change of this hub that no row contains yet (#9133): the
        // save of that change merges the two, and the hub takes the merged row over.
        if (!isDurableSeed && _storeState?.Defers(node, floor) == true)
            return false;

        RaiseOwnVersionFloor(node.Version);
        return true;
    }

    private InstanceCollection BuildInstanceCollection(MeshNode? rawNode)
    {
        var ownNode = rawNode != null ? ResolveJsonElementContent(rawNode) : null;

        // 🚨 Stamp this instance as ALREADY PERSISTED before it enters the workspace:
        // every state flowing through here arrived from persistence (the fallback
        // one-shot read) or from the routing-supplied own-node stream (fed by the
        // storage/catalog change feed) — both durable by construction. The persistence
        // sampler (MeshDataSourceExtensions.SubscribeToOwnDeletion) skips emissions
        // reference-identical to this snapshot so a pure load never writes storage
        // back (the initial-load echo that rewrote every FS file on activation and
        // persisted content-narrowing losses). Set BEFORE the collection is returned
        // so the stamp is in place when the workspace emits it to the sampler.
        _ownNodeCache?.PersistedSnapshot = ownNode;
        // The same fact for the saves: they are conditional on this row (OwnNodeSave, #9133).
        _storeState?.TookOver(ownNode);

        // 🚨 LEAVE BOTH CLOCKS ALONE on load — never touch Hub.Version, never re-stamp the node.
        // Hub.Version is already strictly monotonic on its own (++ per message in
        // MessageHub.HandleMessageAsync) and is the SHARED clock for this hub: it also stamps the
        // hub's LAYOUT-AREA stream Fulls (Host.Version), which advance per render independently of
        // node writes. BuildInstanceCollection runs on EVERY ownNode emission (not just first load),
        // so the old SetInitialVersion(node.Version) re-stamped the clock BACKWARD to a low static/doc
        // node version on every catalog push, dropping the live layout Fulls under the stale-Full
        // monotonicity guard → "cannot find pinned doc" wedge (prod 2026-06-18). Removing that reset
        // IS the wedge fix. Do NOT bump the loaded node's own version either: a load is a READ, and a
        // read that inflates Version breaks read-your-version semantics (MeshNodeVersionSyncTest) and
        // would re-emit on every catalog push. Recovery/reload re-application is driven by the WRITE
        // path stamping a higher Hub.Version on the node when it actually changes — not by load.

        _workspace.Hub.OpenGate(MeshNodeExtensions.MeshNodeInitGateName);

        var allNodes = new List<MeshNode>();
        if (ownNode != null && !string.IsNullOrEmpty(ownNode.Path))
            allNodes.Add(ownNode);

        _lastSaved = new InstanceCollection(allNodes, node => ((MeshNode)node).Id);
        return _lastSaved;
    }

    private MeshNode ResolveJsonElementContent(MeshNode node)
    {
        if (node.Content is not JsonElement je || je.ValueKind != JsonValueKind.Object)
            return node;

        if (!je.TryGetProperty("$type", out var typeProp))
            return node;

        var typeName = typeProp.GetString();
        if (string.IsNullOrEmpty(typeName))
            return node;

        var registry = _workspace.Hub.TypeRegistry;

        if (!registry.TryGetType(typeName, out var typeDef) || typeDef?.Type == null)
        {
            var shortName = typeName.Contains('.') ? typeName.Split('.').Last() : null;
            if (shortName is null
                || !registry.TryGetType(shortName, out typeDef) || typeDef?.Type == null)
            {
                // 🚨 Before degrading, ask the MESH-WIDE map. This hub's ITypeRegistry only
                // knows what its own HubConfiguration registered at construction, and for a
                // dynamically compiled NodeType that registration (MeshDataSource
                // .WithContentType) is a SIDE EFFECT of enrichment having resolved the real
                // config. When enrichment degraded — an unanswered registration probe during
                // a post-roll recompile storm, a fallback overlay, a re-import into a running
                // process — the side effect never happened here, yet another hub in this
                // process (or a later activation) may already have registered the very same
                // CLR type. IMeshContentTypeRegistry is exactly that options-independent
                // answer, and the other three degrade seams already consult it; the owning
                // hub's own load was the last one that did not, so its workspace copy stayed
                // untyped even after the type was known process-wide. Deserialises to the
                // CONCRETE type explicitly, so nothing is adopted into this hub's frozen
                // options (no collectible-ALC identity becomes a long-lived answer).
                var recovered = _contentTypeRegistry?.TryRecoverForNodeType(node.NodeType, je, _workspace.Hub.JsonSerializerOptions);
                if (recovered is not null)
                {
                    _logger?.LogDebug(
                        "MeshNodeTypeSource[{HubPath}]: content discriminator '$type': '{TypeName}' is not on "
                        + "this hub's registry, but the mesh-wide content-type registry resolved it to {Type} "
                        + "for {Path} — content typed from the mesh map.",
                        _hubPath, typeName, recovered.GetType().Name, node.Path);
                    return node with { Content = recovered };
                }

                // 🚨 Bad-data tolerance contract: degrade to JsonElement but LOUDLY.
                // This is the OWNING hub failing to type its OWN node's content — the
                // discriminator is unresolvable on the one registry that is canonical
                // for this node (mesh root chain + this NodeType's content types), so
                // the node will render empty and refuse content edits everywhere.
                // Silent degradation here is exactly how the prod 2026-06-12
                // '$type: MarkdownConfiguration' rows went undiagnosed.
                //
                // 🚨 The message must NOT assert corruption. For an in-mesh NodeType the
                // very same line is printed while the type's Roslyn compile is still in
                // flight — a state that ENDS — and reading it as "this row is broken"
                // sent the #2952 investigation after the data for weeks. The two cases
                // are indistinguishable from HERE (a compile that has not registered yet
                // and one that never will look identical to a registry lookup), so the
                // line names both and says which observation separates them.
                _logger?.LogWarning(
                    "MeshNodeTypeSource[{HubPath}]: content discriminator '$type': '{TypeName}' " +
                    "is not a registered type on the owning hub — content stays an untyped " +
                    "JsonElement for now (renders empty, not editable). Two causes look identical " +
                    "here: (a) the NodeType's runtime compile has not registered '{TypeName}' YET, " +
                    "which is TRANSIENT — the read boundary re-types every live reader as soon as " +
                    "the registration lands (IMeshContentTypeRegistry.Registrations); or (b) no " +
                    "declaration will ever claim this discriminator, in which case the row needs " +
                    "repair: rewrite the content with the NodeType's declared content type. If the " +
                    "NodeType reaches CompilationStatus.Ok and this content is still untyped, it is (b).",
                    _hubPath, typeName, typeName);
                return node;
            }
        }

        try
        {
            var raw = je.GetRawText();
            var deserialized = JsonSerializer.Deserialize(raw, typeDef.Type, _workspace.Hub.JsonSerializerOptions);
            if (deserialized != null)
            {
                _logger?.LogDebug("MeshNodeTypeSource: Resolved JsonElement content to {Type} for {Path}",
                    typeDef.Type.Name, node.Path);
                return node with { Content = deserialized };
            }
            // Deserialize returned null (no exception) — content stays an untyped JsonElement.
            _logger?.LogWarning(
                "MeshNodeTypeSource: deserialized {Type} content to NULL for {Path} — content stays "
                + "an untyped JsonElement (every 'Content is {TypeName}' consumer will fail).",
                typeDef.Type.Name, node.Path, typeDef.Type.Name);
        }
        catch (Exception ex)
        {
            // 🚨 Surfaced at Warning (NOT Debug): a content-deserialization FAILURE leaves the node
            // as an untyped JsonElement, so every downstream `Content is {Type}` check fails — the
            // node "renders empty" and a reactive wait for the typed shape "times out" with no
            // visible cause (the secretly-errors-as-a-timeout class). The cause is real (a stale or
            // wrong assembly under type/version collision, or a schema mismatch), so it must be
            // visible in production logs, not hidden at Debug. Permanent on purpose.
            _logger?.LogWarning(ex,
                "MeshNodeTypeSource: FAILED to deserialize JsonElement content to {Type} for {Path} — "
                + "content stays an untyped JsonElement; downstream 'Content is {TypeName}' will fail.",
                typeDef.Type.Name, node.Path, typeDef.Type.Name);
        }

        return node;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Separates the two waits <see cref="Initialize"/> concatenates, which a pending
    /// <c>…/MeshNode</c> leg alone cannot: the unbounded durable storage read of this hub's own row,
    /// and — only once that settled — the routing-supplied own-node stream. "The read has been
    /// outstanding for 115 s" points at storage (the <c>pg-read</c> gate, a wedged adapter); "the read
    /// settled after 0.1 s and the routing stream has not emitted" points at the routing and
    /// stream-cache side. Those are opposite investigations, and before this the timeout could not say
    /// which one to start (Systemorph/MeshWeaver#1122).
    /// </remarks>
    public string? DescribeInitialLoadProgress() =>
        _initialLoad.Describe(_hubPath, _ownNodeStream is not null);

    /// <summary>
    /// Presence-only record of how far <see cref="Initialize"/>'s initial load got. Written from the
    /// load's own callbacks and read only by <see cref="DescribeInitialLoadProgress"/>; nothing waits
    /// on it and nothing branches on it.
    /// </summary>
    internal sealed class InitialLoadProgress
    {
        /// <summary>One immutable reading of the durable seed. Published by a single reference
        /// swap, so a concurrent <see cref="Describe"/> sees either the whole settlement or none of
        /// it — never a settle time without its outcome.</summary>
        private sealed record SeedState(long StartedTicks, long SettledTicks, string? Outcome);

        private SeedState? seed;
        private int routingEmissions;

        /// <summary>
        /// Wraps the durable read so its subscription and settlement are recorded — the one place
        /// <see cref="Initialize"/>'s seed wiring lives, so a test can drive it with a controllable
        /// read. The FIRST settle wins: <c>Take(1)</c> completes right after its value, and that
        /// completion must not overwrite "read version N".
        /// </summary>
        /// <param name="read">The durable read of this hub's own row.</param>
        /// <returns>The read, taking at most one value, with its progress recorded.</returns>
        public IObservable<MeshNode?> TrackSeed(IObservable<MeshNode?> read) =>
            Observable.Defer(() =>
                {
                    SeedReadStarted();
                    return read;
                })
                .Take(1)
                .Do(
                    node => SeedSettled(node is null ? "found no row" : "read version " + node.Version),
                    ex => SeedSettled("FAULTED (" + ex.GetType().Name + ")"),
                    () => SeedSettled("completed with no row"));

        /// <summary>Wraps the routing-supplied own-node stream so each emission is counted.</summary>
        /// <typeparam name="T">The routing stream's element type.</typeparam>
        /// <param name="routing">The routing-supplied own-node stream.</param>
        /// <returns>The same stream, counted.</returns>
        public IObservable<T> TrackRouting<T>(IObservable<T> routing) =>
            routing.Do(_ => RoutingEmitted());

        /// <summary>The durable read was subscribed.</summary>
        public void SeedReadStarted() =>
            Volatile.Write(ref seed, new SeedState(DateTimeOffset.UtcNow.UtcTicks, 0, null));

        /// <summary>The durable read settled; only the first settle after a start is kept.</summary>
        /// <param name="outcome">How it settled.</param>
        public void SeedSettled(string outcome)
        {
            var current = Volatile.Read(ref seed);
            if (current is null || current.SettledTicks != 0)
                return;
            Interlocked.CompareExchange(
                ref seed, current with { SettledTicks = DateTimeOffset.UtcNow.UtcTicks, Outcome = outcome }, current);
        }

        /// <summary>The routing-supplied own-node stream produced a value (accepted or not).</summary>
        public void RoutingEmitted() => Interlocked.Increment(ref routingEmissions);

        /// <summary>Renders the progress, or <c>null</c> when the load never reached either wait.</summary>
        /// <param name="hubPath">This hub's path.</param>
        /// <param name="concatenatesRoutingStream">Whether the load has a routing leg at all.</param>
        /// <returns>The description.</returns>
        public string? Describe(string hubPath, bool concatenatesRoutingStream)
        {
            var emissions = Volatile.Read(ref routingEmissions);
            var routing = emissions == 0
                ? "the routing-supplied own-node stream has not emitted"
                : $"the routing-supplied own-node stream emitted {emissions} time(s) and none was accepted";

            var state = Volatile.Read(ref seed);
            if (state is null)
                return concatenatesRoutingStream ? $"no durable seed read; {routing}" : null;

            var started = state.StartedTicks;
            var settled = state.SettledTicks;
            if (settled == 0)
            {
                var outstanding = TimeSpan.FromTicks(DateTimeOffset.UtcNow.UtcTicks - started);
                return FormattableString.Invariant(
                        $"durable seed read of '{hubPath}' outstanding for {outstanding.TotalSeconds:0.0}s ")
                    + "— a storage read that has not come back";
            }

            var readFor = TimeSpan.FromTicks(settled - started);
            var head = FormattableString.Invariant(
                $"durable seed read of '{hubPath}' {state.Outcome} after {readFor.TotalSeconds:0.0}s");
            return concatenatesRoutingStream ? $"{head}; {routing}" : head;
        }
    }
}
