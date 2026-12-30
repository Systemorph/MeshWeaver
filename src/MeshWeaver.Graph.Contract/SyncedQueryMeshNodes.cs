using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph;

/// <summary>
/// <see cref="VirtualTypeSource{T}"/> specialised for "live mesh-query mirror
/// of <see cref="MeshNode"/>s". Accepts <em>one or more</em> mesh-query
/// strings and exposes the <strong>union</strong> of their result sets as a
/// single live <see cref="MeshNode"/> collection.
///
/// <para>The read pipeline (single subscription, shared by every consumer):</para>
/// <list type="number">
///   <item>For each query in <see cref="Queries"/>: subscribe to
///     <see cref="IMeshQueryCore.Query{MeshNode}"/> with
///     <see cref="WellKnownUsers.System"/> identity (so the security pipeline
///     short-circuits and there's no recursion back through SecurityService).</item>
///   <item>A single <c>Scan</c> folds every query's
///     <c>Initial</c>/<c>Reset</c>/<c>Added</c>/<c>Updated</c>/<c>Removed</c>
///     deltas into an <see cref="ImmutableDictionary{TKey,TValue}"/> keyed by
///     <see cref="MeshNode.Path"/> — the dictionary IS the live collection.
///     A side <see cref="BehaviorSubject{T}"/> keeps the live path set in
///     parallel for synchronous <see cref="Owns"/> checks by the write reducer.</item>
///   <item>Per-query Initial gating: the downstream <c>Where(...)</c>
///     suppresses emissions until every query has produced its first
///     <c>Initial</c>/<c>Reset</c>, so the first <c>.Take(1)</c> consumer
///     sees a complete snapshot rather than a partial one. After the gate
///     opens, each change re-emits the full <c>dict.Values</c>.</item>
/// </list>
///
/// <para>Reads come from the MeshNode payloads carried by the query events;
/// the upstream <see cref="IMeshQueryCore.Query"/> pipeline already
/// mirrors per-hub change notifications into <c>Updated</c>/<c>Removed</c>
/// events, so the snapshot stays current without per-node read subscriptions.
/// Static-node providers (built-in agents, language models, embedded markdown)
/// fan into the same <c>IMeshQueryCore</c>, so the synced collection sees
/// them too.</para>
///
/// <para>Writes — via the reducer registered in
/// <see cref="SyncedQueryDataSourceExtensions.AddSyncedQuery"/>:
/// <c>workspace.GetStream(new MeshNodeReference(path))</c> resolves to the
/// workspace's cached per-(addr, ref) remote stream — opening a write-side
/// subscription on demand if no other caller has already cached one.
/// <c>.Update(...)</c> on that stream propagates through the synchronization
/// protocol to the owning per-node hub for persistence.</para>
///
/// <para>Discriminator (multiple synced sources on the same hub): each
/// source's write reducer first checks <see cref="Owns"/> against its live
/// path set; the first reducer that returns non-null wins.</para>
/// </summary>
public sealed record SyncedQueryMeshNodes : VirtualTypeSource<MeshNode>
{
    /// <summary>
    /// Public constructor for a single-query synced collection — defers to
    /// the multi-query constructor with a one-element array.
    /// </summary>
    public SyncedQueryMeshNodes(
        IWorkspace workspace,
        object dataSourceId,
        string query,
        string? collectionName = null
    ) : this(workspace, dataSourceId, new[] { query }, collectionName)
    {
    }

    /// <summary>
    /// Public constructor for a multi-query synced collection. The result
    /// is the <em>union</em> of every <paramref name="queries"/> entry's
    /// matched paths. Each query opens an independent
    /// <see cref="IMeshQueryProvider.Query"/> subscription; per-path
    /// remote streams are de-duplicated by path before
    /// <c>CombineLatest</c>.
    /// </summary>
    public SyncedQueryMeshNodes(
        IWorkspace workspace,
        object dataSourceId,
        IReadOnlyList<string> queries,
        string? collectionName = null
    ) : this(workspace, dataSourceId, queries, WellKnownUsers.System, collectionName)
    {
    }

    /// <summary>
    /// Per-user constructor: opens the upstream <see cref="IMeshQueryCore"/>
    /// subscription under <paramref name="userIdentity"/> so the secured
    /// surface applies that user's RLS to the cached snapshot. Two users
    /// reading the same logical query through <c>workspace.GetQuery</c>
    /// get TWO independent instances (one per user). Pass
    /// <see cref="WellKnownUsers.System"/> for infrastructure callers
    /// (SecurityService's <c>_Access</c> walks, NodeType compile activities,
    /// post-deploy seeds) that intentionally need the validator-bypassing
    /// surface — never use it from a user-facing read seam.
    /// </summary>
    public SyncedQueryMeshNodes(
        IWorkspace workspace,
        object dataSourceId,
        IReadOnlyList<string> queries,
        string userIdentity,
        string? collectionName = null
    ) : this(workspace, dataSourceId, queries, userIdentity, platformProvidersOnly: false, collectionName)
    {
    }

    /// <summary>
    /// Per-user constructor that can leave every module query provider out of the upstream fan-out
    /// (<see cref="MeshQueryRequest.PlatformProvidersOnly"/>): no module provider is leased while the
    /// collection is subscribed, and no module code can contribute to or withhold from what it reads.
    /// For platform registers whose answer must come from the platform's own stores only — the
    /// account-lock register read through the node-stream cache.
    /// </summary>
    public SyncedQueryMeshNodes(
        IWorkspace workspace,
        object dataSourceId,
        IReadOnlyList<string> queries,
        string userIdentity,
        bool platformProvidersOnly,
        string? collectionName = null
    ) : this(workspace, dataSourceId, queries, userIdentity, platformProvidersOnly,
        new BehaviorSubject<ImmutableHashSet<string>>(ImmutableHashSet<string>.Empty),
        new Subject<QueryResultChange<MeshNode>>(),
        collectionName)
    {
    }

    private SyncedQueryMeshNodes(
        IWorkspace workspace,
        object dataSourceId,
        IReadOnlyList<string> queries,
        string userIdentity,
        bool platformProvidersOnly,
        BehaviorSubject<ImmutableHashSet<string>> pathSet,
        Subject<QueryResultChange<MeshNode>> externalChanges,
        string? collectionName
    ) : this(workspace, dataSourceId, queries, userIdentity, platformProvidersOnly, pathSet, externalChanges,
        new Subject<IReadOnlyList<string>>(), new SnapshotRepeat(SecurityQueries.IsFoldInput(dataSourceId)), collectionName)
    {
    }

    private SyncedQueryMeshNodes(
        IWorkspace workspace,
        object dataSourceId,
        IReadOnlyList<string> queries,
        string userIdentity,
        bool platformProvidersOnly,
        BehaviorSubject<ImmutableHashSet<string>> pathSet,
        Subject<QueryResultChange<MeshNode>> externalChanges,
        Subject<IReadOnlyList<string>> unanswered,
        SnapshotRepeat repeat,
        string? collectionName
    ) : base(workspace, dataSourceId,
            ws => BuildReadStream(ws, queries, userIdentity, platformProvidersOnly, pathSet, externalChanges, unanswered, repeat),
            collectionName)
    {
        Queries = queries;
        UserIdentity = userIdentity;
        PlatformProvidersOnly = platformProvidersOnly;
        _pathSet = pathSet;
        _externalChanges = externalChanges;
        _unanswered = unanswered;
        _repeat = repeat;
    }

    /// <summary>User identity used to open the upstream query. Cache key
    /// component — synced queries cache per (id, userIdentity).</summary>
    public string UserIdentity { get; }

    /// <summary>Whether the upstream fan-out leaves every module query provider out
    /// (<see cref="MeshQueryRequest.PlatformProvidersOnly"/>).</summary>
    public bool PlatformProvidersOnly { get; }

    private readonly BehaviorSubject<ImmutableHashSet<string>> _pathSet;

    // The providers named on a snapshot frame that nobody answered — see Unanswered.
    private readonly Subject<IReadOnlyList<string>> _unanswered;

    /// <summary>
    /// Emits the providers NAMED on a complete-snapshot frame this collection just folded —
    /// <see cref="QueryResultChange{T}.SilentProviders"/>, the ones that completed without an
    /// Initial and were counted as empty.
    ///
    /// <para>🚨 It exists because the SNAPSHOT this collection emits cannot carry the fact: its
    /// element type is a node collection, and "the set is empty" and "nobody said what the set is"
    /// are the same value there. A consumer that CACHES the snapshot needs the difference —
    /// <c>MeshNodeStreamCache</c> replays the first frame for the life of the process, so caching a
    /// frame nobody answered makes a durably present node read absent forever (MeshWeaver#4557).
    /// The snapshot is still emitted: delivering it is what keeps a silent provider from hanging
    /// every consumer, which is the outage the counted-as-empty rule was introduced for.</para>
    /// </summary>
    public IObservable<IReadOnlyList<string>> Unanswered => _unanswered;

    /// <summary>
    /// Whether the snapshot being emitted right now holds the same data as the one before, only written
    /// again. Read it inside the emission. Known for permission inputs only
    /// (<see cref="SecurityQueries.IsFoldInput"/>), and false for every other collection. For counting
    /// (MeshWeaver#5388); the snapshot is emitted either way.
    /// </summary>
    public bool RepeatedLastSnapshot => _repeat.Last;

    private readonly SnapshotRepeat _repeat;

    /// <summary>The reading behind <see cref="RepeatedLastSnapshot"/>, written just before each emission.</summary>
    private sealed class SnapshotRepeat(bool measured)
    {
        public bool Measured => measured;
        public bool Last { get; set; }
        public Action Dropped { get; set; } = () => { };
    }

    /// <summary>Called for each frame dropped because it wrote again what this permission input already
    /// held (<see cref="SyncedQueryFold.WritesNothingNew"/>). Set before <c>StreamUpdates</c>; counting only.</summary>
    public Action OnRepeatDropped { set => _repeat.Dropped = value; }

    // Synchronous side-channel for synthetic Removed events pushed by the
    // delete handler (see <see cref="NotifyDeleted"/>). Merged into the per-query
    // upstream stream in <see cref="BuildReadStream"/> so the downstream Scan +
    // _pathSet update treats them identically to upstream-driven Removed events.
    private readonly Subject<QueryResultChange<MeshNode>> _externalChanges;

    /// <summary>The one-or-more mesh-query strings whose results union into this collection.</summary>
    public IReadOnlyList<string> Queries { get; }

    /// <summary>
    /// Live snapshot of the unioned set of paths currently matched by
    /// <see cref="Queries"/>. Updated as the upstream mesh-query streams
    /// emit Initial / Added / Removed deltas. Read synchronously by the
    /// reducer to decide whether this source owns a given path.
    /// </summary>
    public ImmutableHashSet<string> CurrentPaths => _pathSet.Value;

    /// <summary>True when <paramref name="path"/> is in this source's live unioned result set.</summary>
    public bool Owns(string path) => _pathSet.Value.Contains(path);

    /// <summary>
    /// Pushes a synthetic <see cref="QueryChangeType.Removed"/> event into this
    /// source's pipeline. Callers should typically gate this on
    /// <see cref="Owns"/> first to avoid emitting spurious removals for paths
    /// that were never in the result set.
    ///
    /// <para>Used by the framework's delete handler as a synchronous reliability
    /// path on top of the upstream change-notifier-driven Removed event:
    /// the upstream path can be debounced, security-filtered, or stalled by
    /// per-hub locks, which causes flaky in-memory delete propagation. A direct
    /// notify here removes the path from the dictionary immediately, the
    /// downstream <c>DistinctUntilChanged</c> de-duplicates if the upstream
    /// later emits the same Removed event.</para>
    /// </summary>
    public void NotifyDeleted(string path, MeshNode? node = null)
    {
        if (string.IsNullOrEmpty(path))
            return;
        var item = node ?? new MeshNode(path);
        _externalChanges.OnNext(new QueryResultChange<MeshNode>
        {
            ChangeType = QueryChangeType.Removed,
            Items = new[] { item },
            Timestamp = DateTimeOffset.UtcNow,
        });
    }

    /// <summary>
    /// Builds the live snapshot pipeline:
    ///
    /// <list type="number">
    ///   <item>For each query, subscribe to
    ///         <see cref="IMeshQueryCore.Query"/>; merge every
    ///         per-query stream plus the
    ///         <see cref="_externalChanges"/> side-channel (synthetic
    ///         <see cref="NotifyDeleted"/> events) and
    ///         <see cref="IMeshInvalidationFeed"/> deletion fast-path into a
    ///         single tagged stream of
    ///         <see cref="QueryResultChange{MeshNode}"/>.</item>
    ///   <item>A single <c>Scan</c> folds the deltas into
    ///         <see cref="ImmutableDictionary{TKey,TValue}"/> keyed by
    ///         <see cref="MeshNode.Path"/> plus a <c>SeenInitial</c> flag.
    ///         <c>Initial</c>/<c>Reset</c>/<c>Added</c>/<c>Updated</c>
    ///         set/replace the dict entry; <c>Removed</c> drops it.</item>
    ///   <item>🚨 INVARIANT (restored after regression a777a87bd): suppress
    ///         ALL downstream emissions until the upstream query has produced
    ///         its first provider <c>Initial</c>/<c>Reset</c>. The
    ///         <see cref="_externalChanges"/> side-channel and the
    ///         <see cref="IMeshInvalidationFeed"/> deletion fast-path are NOT
    ///         filtered by the query — if either fires in the
    ///         subscribe→Initial window, an un-gated Scan emits an EMPTY
    ///         dictionary as its FIRST emission, which <c>Replay(1)</c>
    ///         consumers cache and replay (issue #201: chat's agent list
    ///         resolved to <c>[]</c>). Pre-Initial changes still fold into
    ///         the dictionary; they are only not emitted early. Once the gate
    ///         opens, push the live path set into <see cref="_pathSet"/> for
    ///         synchronous <see cref="Owns"/> checks by the write reducer,
    ///         then emit <c>dict.Values</c>.</item>
    /// </list>
    ///
    /// <para>For single-node content reads on a known path use
    /// <see cref="MeshWeaver.Mesh.MeshNodeStreamExtensions.GetMeshNodeStream(MeshWeaver.Data.IWorkspace,string)"/>
    /// instead — the synced collection is for live <em>collections</em>
    /// (chat dropdowns, AccessAssignment scope-walks, NodeType source/test
    /// listings), not for fetching one node by path. See
    /// <see href="../Doc/Architecture/CqrsAndContentAccess.md">CQRS</see>.</para>
    /// </summary>
    private static IObservable<IEnumerable<MeshNode>> BuildReadStream(
        IWorkspace workspace,
        IReadOnlyList<string> queries,
        string userIdentity,
        bool platformProvidersOnly,
        BehaviorSubject<ImmutableHashSet<string>> pathSet,
        Subject<QueryResultChange<MeshNode>> externalChanges,
        Subject<IReadOnlyList<string>> unanswered,
        SnapshotRepeat repeat)
    {
        // Defer everything to subscribe-time: any DI resolution failure
        // (missing IMeshQueryCore registration on this hub, etc.) becomes an
        // OnError on the returned observable instead of a synchronous throw
        // out of StreamProvider — the caller's subscription error handler
        // (e.g. AccessControlPipeline's permission-check try/catch) sees it,
        // never the StreamUpdates() / GetQuery() call site that triggered
        // the build.
        return Observable.Defer(() => BuildReadStreamCore(
            workspace, queries, userIdentity, platformProvidersOnly, pathSet, externalChanges, unanswered, repeat));
    }

    private static IObservable<IEnumerable<MeshNode>> BuildReadStreamCore(
        IWorkspace workspace,
        IReadOnlyList<string> queries,
        string userIdentity,
        bool platformProvidersOnly,
        BehaviorSubject<ImmutableHashSet<string>> pathSet,
        Subject<QueryResultChange<MeshNode>> externalChanges,
        Subject<IReadOnlyList<string>> unanswered,
        SnapshotRepeat repeat)
    {
        // Single IMeshQueryCore — the unsecured query surface. Has no
        // SecurityService dependency, so SecurityService can consume a
        // synced query (`nodeType:AccessAssignment`) without a DI container
        // cycle. Static-node providers are surfaced as a sibling
        // IMeshQueryProvider (StaticNodeQueryProvider) and merged at the
        // top-level MeshQuery, so a single Query returns persistence
        // + static union — no DI-marker fan-out, no per-provider gating.
        var queryCore = workspace.Hub.ServiceProvider.GetService<IMeshQueryCore>();
        var options = workspace.Hub.JsonSerializerOptions;
        // #19 grain warming: warm the per-node grains of newly-returned results (see the
        // warm .Do below). Reuses the shared IMeshNodeStreamCache — no new message type.
        var warmCache = workspace.Hub.ServiceProvider.GetService<IMeshNodeStreamCache>();
        var warmed = new HashSet<string>();
        var diagLogger = workspace.Hub.ServiceProvider
            .GetService<Microsoft.Extensions.Logging.ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.SyncedQuery");

        diagLogger?.LogDebug(
            "[SyncedQuery] BuildReadStreamCore hub={HubAddress} queries=[{Queries}] core={CoreType}",
            workspace.Hub.Address,
            string.Join(" | ", queries),
            queryCore?.GetType().Name ?? "(null)");

        // 🚨 ONE call into the query layer — providers union every query's
        // hits by Path (see StorageAdapterMeshQueryProvider.CollectMatchedAsync;
        // PostgreSQL pushes UNION down to SQL via PostgreSqlMeshQuery.QueryAsync).
        // No per-query merge / per-query Initial gating in user code.
        IObservable<QueryResultChange<MeshNode>> upstream;
        if (queryCore == null)
        {
            diagLogger?.LogWarning(
                "[SyncedQuery] No IMeshQueryCore registered on hub={HubAddress} — queries=[{Queries}] returns Empty",
                workspace.Hub.Address, string.Join(" | ", queries));
            upstream = Observable.Empty<QueryResultChange<MeshNode>>();
        }
        else
        {
            // Per-user RLS: stamp the SyncedQuery's caller identity on the
            // MeshQueryRequest. The query providers' secured surface uses
            // this UserId to filter per-result via validators. System-loaded
            // synced queries (SecurityService's _Access walks, NodeType
            // compile activities, framework seeds) still pass System here
            // — the unsecured surface short-circuits the validator chain so
            // we don't recurse SecurityService → AccessAssignment query →
            // SecurityService.
            var request = MeshQueryRequest.FromQueries(queries, userIdentity) with
            {
                PlatformProvidersOnly = platformProvidersOnly,
            };
            diagLogger?.LogDebug(
                "[SyncedQuery] Opening upstream queries=[{Queries}] under userIdentity={UserIdentity}",
                string.Join(" | ", queries), userIdentity);
            // Dispatch lives in MeshQuery's IMeshQueryCore.Query
            // (Hosting layer — see git history on MeshQuery.cs): when
            // request.UserId is System, it routes to the provider's
            // unsecured IMeshQueryCore surface (validator-bypass for the
            // SecurityService → AccessAssignment recursion); when it's a
            // real user, it routes to the provider's secured surface so
            // StorageAdapterMeshQueryProvider applies the per-result
            // validator chain for that user. Graph stays decoupled from
            // Hosting — we just pass userIdentity through and let the
            // dispatch happen at the consumer.
            upstream = queryCore.Query<MeshNode>(request, options).Do(change =>
                diagLogger?.LogDebug(
                    "[SyncedQuery] queries=[{Queries}] change={Type} count={Count}",
                    string.Join(" | ", queries), change.ChangeType, change.Items?.Count ?? 0));
        }

        // Hub-level change-feed deletion fast-path: when ANY hub publishes a
        // delete via IMeshInvalidationFeed (the canonical post-delete dispatch in
        // <c>HandleDeleteNodeRequest</c>), translate it into a synthetic
        // Removed event for the path-set Scan. Synchronous reliability path
        // on top of the upstream IMeshQueryProvider.Query's Removed
        // event, which can be debounced/stalled by the persistence layer's
        // change-notifier and security-filter chain.
        var invalidationFeed = workspace.Hub.ServiceProvider.GetService<IMeshInvalidationFeed>();
        var legacyFeed = invalidationFeed is null
            ? workspace.Hub.ServiceProvider.GetService<IMeshChangeFeed>()
            : null;
        var feedRemovals = invalidationFeed is null && legacyFeed is null
            ? Observable.Empty<QueryResultChange<MeshNode>>()
            : Observable.Create<QueryResultChange<MeshNode>>(observer =>
            {
                void Removed(MeshChangeEvent e) => observer.OnNext(new QueryResultChange<MeshNode>
                {
                    ChangeType = QueryChangeType.Removed,
                    // A partition root goes only with everything under it, and a store dropped as a whole
                    // announces none of those rows (MeshWeaver#9954). Only a segment that names a partition:
                    // any other top-level node owns no store that goes with it.
                    Items = string.IsNullOrEmpty(e.Namespace) && PartitionDefinition.IsValidPartitionSegment(e.Path)
                        ? [new MeshNode(e.Path), .. pathSet.Value
                            .Where(p => p.StartsWith(e.Path + "/", StringComparison.OrdinalIgnoreCase))
                            .Select(p => new MeshNode(p))]
                        : new[] { new MeshNode(e.Path) },
                    Timestamp = e.Timestamp,
                });
                return invalidationFeed is not null
                    ? invalidationFeed.Subscribe(Removed, MeshChangeKind.Deleted)
                    : legacyFeed!.Subscribe(Removed, MeshChangeKind.Deleted);
            });

        // 🚨 The snapshot frames' own verdict on themselves, forwarded BEFORE the fold sees them:
        // a frame naming providers that never answered is a floor, not an answer, and the consumer
        // that caches what this collection emits has to be told (see Unanswered). Empty/absent is
        // the normal case and says "every provider answered".
        var allChanges = upstream
            .Do(change =>
            {
                if (change.ChangeType is QueryChangeType.Initial or QueryChangeType.Reset)
                    unanswered.OnNext(change.SilentProviders ?? Array.Empty<string>());
            })
            .MergeInline(externalChanges)
            .MergeInline(feedRemovals);

        // Fold change deltas into a path → MeshNode dictionary. The engine
        // already unions across all queries, so a single Initial seeds the
        // complete snapshot; subsequent Added/Updated/Removed events apply
        // verbatim.
        //
        // 🚨 Initial gate — do NOT remove (regression: commit a777a87bd,
        // 2026-05-09, deleted the per-query gate and left the side-channels
        // un-gated). The class contract (see the type doc, "Initial gating")
        // promises NO downstream emission until the upstream query has
        // produced its first Initial/Reset. `externalChanges` (the
        // NotifyDeleted side-channel) and `feedRemovals` (the process-wide
        // IMeshInvalidationFeed deletions, UNFILTERED by this query) can fire in
        // the subscribe→Initial window; without the gate the Scan's FIRST
        // emission is an EMPTY dictionary, which Replay(1) consumers
        // (MeshNodeStreamCache.GetQueryRaw) cache and replay — downstream
        // symptom: "Selected agent 'X' was not found among the available
        // agents ([])" (issue #201). Pre-Initial changes still FOLD into the
        // dictionary — they are only not EMITTED early. SeenInitial is seeded
        // true when there is no query core: that branch's upstream is
        // Observable.Empty and would never emit Initial, so the side-channels
        // must stay observable (as before) instead of wedging forever.
        return allChanges
            .Scan(SyncedQueryFold.Seed(seenInitial: queryCore == null), (state, change) =>
            {
                if (repeat.Measured)
                {
                    // A permission input written again with the data it already had is no change: it is
                    // dropped here, where the store's re-read arrives, so no reader re-decides on it
                    // (MeshWeaver#10462). What may be dropped is stated on WritesNothingNew.
                    if (SyncedQueryFold.WritesNothingNew(state, change))
                    {
                        repeat.Dropped();
                        return state;
                    }
                    repeat.Last = SyncedQueryFold.Repeats(state, change);
                }
                return SyncedQueryFold.Apply(state, change);
            })
            .Where(state => state.SeenInitial)
            // The path set is folded ALONGSIDE the dictionary (SyncedQueryFold), never re-derived
            // from it: dict.Keys.ToImmutableHashSet() on every frame cost O(N log N) tree nodes per
            // change on an N-result query (MeshWeaver#5799).
            .Do(state => pathSet.OnNext(state.Paths))
            .Select(state => state.Dict)
            .Do(dict => diagLogger?.LogDebug(
                "[SyncedQuery] snapshot hub={HubAddress} count={Count} keys=[{Keys}]",
                workspace.Hub.Address, dict.Count,
                string.Join(", ", dict.Keys.Take(10))))
            // #19 Grain warming. For a USER-facing query (a real userIdentity — NOT the System
            // framework walks: SecurityService _Access, NodeType compiles, seeds; NOT anonymous
            // guests), warm the per-node grain of each NEWLY-added result through the shared
            // IMeshNodeStreamCache, so the GUI's subsequent databinding (it subscribes to each
            // result's GetMeshNodeStream anyway) hits a warm cache instead of a cold DB read.
            // Gated to new paths (a quiescing live query never re-warms) and scoped to real
            // users (so internal framework queries aren't broadly warmed → no load amplification).
            .Do(dict =>
            {
                if (warmCache is null
                    || string.IsNullOrEmpty(userIdentity)
                    || userIdentity == WellKnownUsers.System
                    || userIdentity == WellKnownUsers.Anonymous)
                    return;
                foreach (var path in dict.Keys)
                    if (warmed.Add(path))
                        // Warming is best-effort (an RLS denial here is normal noise),
                        // but a failure must not be invisible — Debug keeps it greppable.
                        warmCache.GetStream(path, options).Take(1).Subscribe(
                            _ => { },
                            ex => diagLogger?.LogDebug(ex,
                                "[SyncedQuery] grain warm failed for {Path}", path));
            })
            .DistinctUntilChanged()
            .Select(dict => (IEnumerable<MeshNode>)dict.Values);
    }
}

/// <summary>
/// The fold behind <see cref="SyncedQueryMeshNodes"/>: one query-change frame applied to the
/// path-keyed snapshot AND to the snapshot's path set, in the same step.
///
/// <para>🚨 <b>Why the path set is folded, never derived.</b> It used to be re-derived from the
/// snapshot on every frame (<c>dict.Keys.ToImmutableHashSet()</c>). The process-wide query cache
/// (<c>MeshNodeStreamCache</c>) backs GUI queries with these collections, so an <c>Updated</c> frame
/// for ONE node rebuilt the whole N-entry set — on the order of N·log N hash-bucket tree nodes per
/// change — which is the type that led a multi-GiB heap step on a production portal
/// (<c>SortedInt32KeyNode&lt;ImmutableHashSet&lt;string&gt;.HashBucket&gt;</c>, MeshWeaver#5799).
/// Folded, an upsert of a path already present costs the set nothing
/// (<see cref="ImmutableHashSet{T}.Add"/> returns the same instance), and a genuine add or remove
/// costs one O(log N) path.</para>
/// </summary>
internal static class SyncedQueryFold
{
    /// <summary>One step of the fold.</summary>
    /// <param name="Dict">The live snapshot, keyed by <see cref="MeshNode.Path"/>.</param>
    /// <param name="Paths">Exactly the keys of <paramref name="Dict"/>, maintained incrementally.</param>
    /// <param name="SeenInitial">Whether the upstream query has produced its first Initial/Reset —
    /// the gate that keeps a pre-Initial (empty) snapshot from being emitted.</param>
    internal readonly record struct State(
        ImmutableDictionary<string, MeshNode> Dict,
        ImmutableHashSet<string> Paths,
        bool SeenInitial);

    /// <summary>The empty state the fold starts from.</summary>
    /// <param name="seenInitial">True when there is no query core, so nothing will ever emit Initial.</param>
    /// <returns>The seed.</returns>
    internal static State Seed(bool seenInitial) =>
        new(ImmutableDictionary<string, MeshNode>.Empty, ImmutableHashSet<string>.Empty, seenInitial);

    /// <summary>
    /// Applies one change frame, with the semantics the inline fold always had: Initial/Reset and
    /// Added/Updated upsert (Initial/Reset also open the gate), Removed deletes, an item without a
    /// path is ignored, and any other change type leaves the state as it is.
    /// </summary>
    /// <param name="state">The current state.</param>
    /// <param name="change">The frame.</param>
    /// <returns>The next state.</returns>
    internal static State Apply(State state, QueryResultChange<MeshNode> change) =>
        change.ChangeType switch
        {
            // Only the upstream query emits Initial/Reset — this is what flips the gate open.
            QueryChangeType.Initial or QueryChangeType.Reset =>
                Upsert(state, change.Items) with { SeenInitial = true },
            QueryChangeType.Added or QueryChangeType.Updated => Upsert(state, change.Items),
            QueryChangeType.Removed => Remove(state, change.Items),
            _ => state,
        };

    /// <summary>
    /// Whether <paramref name="change"/> only writes again what <paramref name="state"/> already holds:
    /// every item is there with the same content, type, main node and state, whatever its version and
    /// timestamps say. Compares the frame's items, never the snapshot, and allocates nothing.
    /// </summary>
    /// <param name="state">The state before the frame.</param>
    /// <param name="change">The frame.</param>
    /// <returns>True for a repeat; false for the first snapshot and whenever a comparison is not possible.</returns>
    internal static bool Repeats(State state, QueryResultChange<MeshNode> change)
    {
        if (!state.SeenInitial || change.ChangeType is not
                (QueryChangeType.Initial or QueryChangeType.Reset or QueryChangeType.Added or QueryChangeType.Updated))
            return false;
        for (var i = 0; i < change.Items.Count; i++)
        {
            var node = change.Items[i];
            var path = node.Path;
            if (string.IsNullOrEmpty(path))
                continue;
            if (!state.Dict.TryGetValue(path, out var held)
                || held.State != node.State
                || held.NodeType != node.NodeType
                || held.MainNode != node.MainNode
                || !SameContent(held.Content, node.Content))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="change"/> may be dropped from a permission input because it changes nothing a
    /// reader of the input could see (MeshWeaver#10462).
    ///
    /// <para>The permission decision (<c>PermissionEvaluator</c>, <c>RoleResolution</c>,
    /// <c>AccessAssignmentGuard</c>, <c>AccountLocks</c>, <c>GrantRule</c>) reads a node's address, type and
    /// content. This compares more than that: EVERY value of the node except <c>Version</c>,
    /// <c>LastModified</c> and <c>LastModifiedBy</c>, which every write moves, so a value the decision starts
    /// to read is covered without a change here. <c>PermissionRepeatTest</c> fails if the decision
    /// starts to read one of those three or the runtime-only wiring.</para>
    ///
    /// <para>🔒 Never dropped: an Initial or Reset (it is an ANSWER, even an identical or empty one), a
    /// Removed, any frame before the first answer, and a frame that cannot be compared. Errors do not pass
    /// through this fold at all.</para>
    /// </summary>
    /// <param name="state">The state before the frame.</param>
    /// <param name="change">The frame.</param>
    /// <returns>True only when every row of an Added or Updated frame is held already, unchanged.</returns>
    internal static bool WritesNothingNew(State state, QueryResultChange<MeshNode> change)
    {
        if (!state.SeenInitial || change.ChangeType is not (QueryChangeType.Added or QueryChangeType.Updated))
            return false;
        for (var i = 0; i < change.Items.Count; i++)
        {
            var node = change.Items[i];
            var path = node.Path;
            // A row without an address cannot be compared, so the frame passes.
            if (string.IsNullOrEmpty(path))
                return false;
            if (!state.Dict.TryGetValue(path, out var held)
                || held.IsDefinitionOnly != node.IsDefinitionOnly
                || held with { Content = null } != node with
                {
                    Content = null,
                    Version = held.Version,
                    LastModified = held.LastModified,
                    LastModifiedBy = held.LastModifiedBy,
                }
                || !SameContent(held.Content, node.Content))
                return false;
        }
        return true;
    }

    private static bool SameContent(object? held, object? next)
    {
        try
        {
            return held is JsonElement heldJson && next is JsonElement nextJson
                ? JsonElement.DeepEquals(heldJson, nextJson)
                : held.HasSameDataAs(next);
        }
        catch (Exception)
        {
            // A content that cannot be compared (its JSON document was disposed, its own equality threw)
            // is a change: it is passed on and counted as one. Thrown from here it would end the query.
            return false;
        }
    }

    private static State Upsert(State state, IReadOnlyList<MeshNode> items)
    {
        var dict = state.Dict;
        var paths = state.Paths;
        foreach (var node in items)
        {
            // MeshNode.Path is computed on every read; read it once.
            var path = node.Path;
            if (string.IsNullOrEmpty(path))
                continue;
            dict = dict.SetItem(path, node);
            paths = paths.Add(path);
        }
        return state with { Dict = dict, Paths = paths };
    }

    private static State Remove(State state, IReadOnlyList<MeshNode> items)
    {
        var dict = state.Dict;
        var paths = state.Paths;
        foreach (var node in items)
        {
            var path = node.Path;
            if (string.IsNullOrEmpty(path))
                continue;
            dict = dict.Remove(path);
            paths = paths.Remove(path);
        }
        return state with { Dict = dict, Paths = paths };
    }
}
