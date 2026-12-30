using System.Collections.Immutable;
using System.Reactive.Disposables;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting.Persistence.Query;

/// <summary>
/// Pedestrian, per-adapter implementation of <see cref="IMeshQueryProvider"/> +
/// <see cref="IMeshQueryCore"/>. One instance per <see cref="IStorageAdapter"/>;
/// constructed by <c>RoutingPersistenceServiceCore</c> per partition.
/// <para>
/// Scope walks (<c>Children / Descendants / Subtree / Hierarchy / AncestorsAndSelf</c>)
/// compose against <see cref="IStorageAdapter.ListChildPaths"/> in IObservable form —
/// the right shape for in-memory, file-system, and embedded-resource adapters where
/// no native pushdown exists. SQL-backed backends register their own
/// <see cref="IMeshQueryProvider"/> (e.g. <c>PostgreSqlMeshQuery</c>,
/// <c>CosmosMeshQuery</c>) that pushes the scope clause to the database.
/// </para>
/// <para>
/// Strictly per-adapter: never walks partition keys, never holds a static-node
/// catalog, never coordinates across providers. Those concerns belong to
/// <c>RoutingMeshQueryProvider</c>, <c>StaticNodeQueryProvider</c>, and
/// <c>MeshQuery</c> respectively.
/// </para>
/// </summary>
internal class StorageAdapterMeshQueryProvider : IMeshQueryProvider, IMeshQueryCore
{
    private readonly IStorageAdapter persistence;
    private readonly AccessService? accessService;
    private readonly MeshConfiguration? meshConfiguration;
    // 🚨 Lazy<INodeValidator> — NOT bare INodeValidator. RlsNodeValidator
    // (the only non-test impl) takes SecurityService at construction time.
    // SecurityService warms up by subscribing to a synced query during its
    // own ctor → reaches StorageAdapterMeshQueryProvider → resolving
    // INodeValidators eagerly would re-enter SecurityService and cycle.
    // Lazy<T> defers each validator's construction to first ValidateReadAsync
    // access; by then SecurityService is fully built.
    private readonly IEnumerable<Lazy<INodeValidator>>? nodeValidators;
    private readonly ILogger<StorageAdapterMeshQueryProvider>? logger;
    private readonly QueryParser _parser = new();
    private readonly QueryEvaluator _evaluator = new();
    // #20: when set (partitioned Postgres), defer UNSCOPED queries to the native
    // fan-out provider (PostgreSqlPartitionedMeshQuery), removing the pedestrian's
    // slow cross-partition walk from those merges. See StorageAdapterQueryProviderOptions.
    private readonly bool _deferToNative;
    // The query scope-walk leaf (ListChildPaths / Read over the storage adapter)
    // is bridged to IObservable through this pool — never via a bare
    // Observable.FromAsync, which deadlocks under a blocking subscriber. See
    // IoPoolExtensions and Doc/Architecture/AsynchronousCalls.md.
    private readonly IIoPool _ioPool;
    // The mesh's services, read at subscribe time only: what an open secured query follows grants on
    // (SecuredQueryAccessFollow) and the budget its per-row Read check is bounded by. Null for a
    // provider built without a mesh (tests, tooling), which then follows nothing.
    private readonly IServiceProvider? services;
    private long _version;

    /// <summary>
    /// First-segment namespaces owned by static partitions (Agent, Model, …).
    /// This provider excludes them from its <see cref="Matches"/> predicate so the
    /// aggregator routes those queries to <see cref="StaticNodeQueryProvider"/>
    /// only — Postgres / in-memory persistence never round-trips for built-in
    /// content.
    /// </summary>
    private readonly HashSet<string> _excludedNamespaces;

    public StorageAdapterMeshQueryProvider(
        IStorageAdapter persistence,
        // 🚨 NO SecurityService here — that parameter created the DI container
        // cycle SecurityService → SyncedQueryMeshNodes → IMeshQueryCore →
        // StorageAdapterMeshQueryProvider → SecurityService. Per-node read
        // filtering on the secured IMeshQueryProvider surface goes through
        // INodeValidator instead, which has no back-reference into the
        // synced-query path. GetEffectivePermissions-style filtering for
        // non-MeshNode results is intentionally dropped — IMeshService.Query
        // results are MeshNodes today, and any future non-MeshNode projection
        // should declare an INodeValidator if it needs gating.
        AccessService? accessService = null,
        MeshConfiguration? meshConfiguration = null,
        IEnumerable<Lazy<INodeValidator>>? nodeValidators = null,
        IEnumerable<IPartitionStorageProvider>? partitionProviders = null,
        ILogger<StorageAdapterMeshQueryProvider>? logger = null,
        IoPoolRegistry? ioPoolRegistry = null,
        StorageAdapterQueryProviderOptions? options = null,
        IServiceProvider? services = null)
    {
        this.persistence = persistence;
        this.services = services;
        this.accessService = accessService;
        this.meshConfiguration = meshConfiguration;
        this.nodeValidators = nodeValidators;
        this.logger = logger;
        _deferToNative = options?.DeferToNativeProvider ?? false;
        // FileSystem pool cap governs the scope-walk concurrency; Unbounded is the
        // DI-less fallback (still offloads to the ThreadPool with ConfigureAwait).
        _ioPool = ioPoolRegistry?.Get(IoPoolNames.FileSystem) ?? IoPool.Unbounded;
        // Exclusion derived from IPartitionStorageProvider — the partition
        // registry. Only static-source partitions (DataSource="static") count
        // as "owned by someone else" for the Matches predicate. AddMeshNodes
        // seeds (writable runtime namespaces surfaced via
        // MeshConfigurationStaticNodeProvider) are NOT in this list — they
        // remain queryable through this provider.
        _excludedNamespaces = (partitionProviders ?? Enumerable.Empty<IPartitionStorageProvider>())
            .Where(p => string.Equals(p.PartitionDefinition?.DataSource, "static", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public bool Matches(IReadOnlyList<string> queryNamespaces)
    {
        // Engage when at least one of the query's namespaces is NOT static-owned —
        // i.e., we have writable persistence rows to contribute for it.
        for (var i = 0; i < queryNamespaces.Count; i++)
            if (!_excludedNamespaces.Contains(queryNamespaces[i]))
                return true;
        return false;
    }

    /// <summary>
    /// #20: in <see cref="StorageAdapterQueryProviderOptions.DeferToNativeProvider"/> mode,
    /// true when the native partitioned provider (<c>PostgreSqlPartitionedMeshQuery</c> /
    /// <c>SnowflakePartitionedMeshQuery</c>) owns this query and the pedestrian should contribute
    /// nothing — removing its <c>ListChildPaths</c> scope-walk for those shapes:
    /// <b>unscoped / wildcard-first-segment</b> (native cross-schema fan-out), <b>scoped primary
    /// (<c>mesh_nodes</c>)</b> reads and <b>scoped SATELLITE</b> reads (a <c>_</c>-prefixed path
    /// segment or a satellite nodeType) — the last two both served live by the native provider's
    /// per-schema delegate.
    /// <para>Returns <see langword="false"/> ONLY for <c>source:activity</c> / <c>source:accessed</c>:
    /// the native provider answers those from its cross-schema fan-out, and on Snowflake that
    /// fan-out is one-shot — so the pedestrian keeps serving them rather than risk a live query
    /// losing its re-query trigger.</para>
    /// <para>🚨 Why scoped satellites defer (Doc/Architecture/QueryFanInStallTerminal → "Head-of-line
    /// starvation of pg-read"): on the partitioned backends the pedestrian's persistence is the
    /// path-routing adapter, which is NOT an <see cref="IScopedQueryStorageAdapter"/>, so the walk
    /// short-circuit never fired and <c>namespace:Admin scope:descendants nodeType:Thread</c> ran a
    /// full <c>ListChildPaths</c> + <c>Read</c> walk of the partition — two <c>pg-read:</c> admissions
    /// per node, queued ahead of every other read in the process — and found NOTHING: threads live
    /// in the <c>threads</c> satellite table under node-less <c>_Thread</c> segments, which a
    /// <c>mesh_nodes</c> child listing never returns. The delegate already serves those rows
    /// (Plugins <c>SatelliteSyncedInitialTests</c>), so the walk was pure cost.</para>
    /// </summary>
    private bool DefersToNativeProvider(MeshQueryRequest request)
    {
        var parsed = _parser.Parse(request.EffectiveQueries.FirstOrDefault());
        var path = parsed.Path;
        // Unscoped / wildcard-first-segment → the native provider fans out across partitions;
        // defer (whatever the source — unchanged from before scoped satellites deferred too).
        if (string.IsNullOrEmpty(path)) return true;
        var slash = path.IndexOf('/');
        var first = slash < 0 ? path : path[..slash];
        if (first.Length == 0 || first == "*") return true;
        // Scoped source:activity / source:accessed — the only shapes the pedestrian keeps (see summary).
        if (parsed.Source is QuerySource.Activity or QuerySource.Accessed) return false;
        // Scoped primary (mesh_nodes) AND scoped satellite reads → the per-schema delegate serves
        // both live; defer so the pedestrian's ListChildPaths scope-walk never runs for them.
        return true;
    }

    /// <summary>
    /// Default debounce interval for batching rapid changes.
    /// </summary>
    public static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The viewer this read runs behind. Delegates to <see cref="QueryIdentityResolver"/> — the ONE
    /// definition of the rule, shared with every native provider. This method used to hold its own
    /// copy, and the copies had drifted: an explicit <c>UserId = ""</c> meant "the anonymous
    /// visitor" here and "go look at the ambient context" in the Postgres and Snowflake twins.
    ///
    /// <para>By the time a request reaches this provider through <c>IMeshService</c> the viewer is
    /// already stamped, so the ambient lookup below is defence in depth for a caller that
    /// constructed a provider directly (tests, tooling) — never the primary mechanism.</para>
    /// </summary>
    private string GetEffectiveUserId(MeshQueryRequest request)
        => QueryIdentityResolver.ResolveAndReport(
            request,
            AmbientViewer(),
            logger).UserId;

    /// <summary>
    /// The same viewer <see cref="GetEffectiveUserId"/> decides, WITHOUT the unresolved-viewer
    /// diagnostic. For a consumer that rides along a read rather than being one — the access follow
    /// of an open secured query. The read itself reports (and fails closed on
    /// <c>RequireViewer()</c>), so a second report here logged every unresolved read TWICE
    /// (MeshWeaver.Plugins QueryIdentityTest, after #7565 added the follow): the diagnostic fires once
    /// per read, at the point the read decides its viewer.
    /// </summary>
    private string ViewerOf(MeshQueryRequest request)
        => QueryIdentityResolver.Resolve(request, AmbientViewer()).UserId;

    private string? AmbientViewer()
        => accessService?.Context?.ObjectId ?? accessService?.CircuitContext?.ObjectId;

    /// <summary>
    /// Pure-IObservable query: composes <see cref="FindMatchingNodes"/> across every
    /// effective query, unions hits by path, sorts, projects, and caps — emitting the
    /// full matched set as a single <see cref="IReadOnlyList{T}"/>. No <c>async</c>, no
    /// <c>IAsyncEnumerable</c>, no <c>await foreach</c>: the I/O leaves
    /// (<see cref="IStorageAdapter.ListChildPaths"/> / <c>Read</c>) are already pooled
    /// IObservables at their own boundary; this layer only composes them. Replaces the
    /// former <c>QueryAsync</c>/<c>QueryCoreAsync</c> async-enumerable pair —
    /// <paramref name="useSecurityFilter"/> selects RLS-filtered (IMeshQueryProvider)
    /// vs raw (IMeshQueryCore) reads.
    /// <para>
    /// The <c>#20</c> defer-to-native gate lives in the public callers
    /// (<see cref="ObserveQueryInternal{T}"/>); <see cref="Autocomplete"/> intentionally
    /// never deferred (a scoped storage adapter short-circuits the walk itself), so this
    /// layer applies no defer of its own — behaviour identical to the old pair.
    /// </para>
    /// </summary>
    private IObservable<IReadOnlyList<object>> RunQueryNodes(
        MeshQueryRequest request,
        JsonSerializerOptions options,
        bool useSecurityFilter,
        bool projectSelect = false,
        ReadCompleteness? completeness = null)
        => RunRankedQueryNodes(request, options, useSecurityFilter, projectSelect, completeness)
            .Select(ranked => ranked.Rows);

    /// <summary>
    /// <see cref="RunQueryNodes"/> plus the relevance it ranked by: <c>Scores</c> is one fuzzy
    /// score per row, in row order, when a free-text term (and no <c>sort:</c>) made relevance the
    /// ordering, and <see langword="null"/> otherwise. The score is taken from the node as it was
    /// MATCHED — before a projection or the content drop could change what the scorer reads — so
    /// the merge re-sorts by exactly the key this provider clipped by (#6830 review).
    /// </summary>
    private IObservable<(IReadOnlyList<object> Rows, IReadOnlyList<double>? Scores)> RunRankedQueryNodes(
        MeshQueryRequest request,
        JsonSerializerOptions options,
        bool useSecurityFilter,
        bool projectSelect,
        ReadCompleteness? completeness,
        InitialProgress? progress = null)
        => CollectMatched(request, options, useSecurityFilter, completeness, progress)
            .Select(collected =>
            {
                var (matched, parsedQuery, _) = collected;

                // Satellite paths and partition roots are not content-query results. The rules live
                // in IsExcludedFromResults and are applied PER QUERY inside CollectMatched — see the
                // note there for why they cannot be applied here against the first query alone.
                IEnumerable<object> matchedNodes = matched;

                // 🚨 EVERY branch below ends in PathTiebreak, and the `else` exists at all for
                // that reason: the sequence this produces is CLIPPED a few lines down
                // (`projected.Take(loadCap)`, loadCap = Skip + Limit) and then SKIPPED in
                // MeshQuery.ClipMergedInitial, and a Skip/Take over a sequence with no defined
                // order is not paging — it is three independent samples of an arbitrary order.
                //
                // The arbitrary order was real and it was NOT the store's: the scope walk reads
                // its paths with a MERGE (unbounded then; bounded chunks of WalkConcurrency now), so
                // the emission order is the order the pooled reads COMPLETE. Idle, that is the
                // walk order and three successive page queries agree; under load the reads
                // interleave differently each time and the pages re-serve one row while dropping
                // another. Measured 2026-09-02 on MeshWeaver.Plugins#1135: the
                // "Skip and Limit paginate without overlap" case fails 11/120 with 36 CPU
                // burners and 0/120 idle, with every page COUNT correct (3+3+1=7) and one path
                // duplicated — the signature of a re-ordering, not of a growing set.
                //
                // 🚨 EffectiveOrderBy, never OrderBy: a filter-only query (no sort:, no free text)
                // resolves to newest-first ON THE CONTRACT (ParsedQuery.DefaultFilterOrdering), and
                // it has to be applied HERE, before the load cap — a merge-layer sort over rows this
                // provider already clipped in path order would order the wrong subset (#4950).
                IEnumerable<object> sorted;
                // Set only on the relevance branch: the score each row was ranked by, keyed by the
                // matched node (reference identity), so it is read BEFORE projection.
                Dictionary<object, double>? relevance = null;
                var effectiveOrderBy = parsedQuery.EffectiveOrderBy;
                if (effectiveOrderBy != null)
                {
                    // The SAME key and comparer as the merge layer (QuerySortKey): typed, nulls
                    // last, any selector — a content field included. This used to be a fixed map of
                    // node fields with `_ => node.Name`, so `sort:content.x` clipped the load cap by
                    // NAME and the merge could only re-order the wrong subset.
                    sorted = matchedNodes
                        .OrderBy(n => _evaluator.GetSortKey(n, effectiveOrderBy.Property),
                            QuerySortKey.Comparer(effectiveOrderBy.Descending))
                        .ThenBy(PathTiebreak, StringComparer.Ordinal);
                }
                else if (!string.IsNullOrEmpty(parsedQuery.TextSearch))
                {
                    // 🚨 Free-text results are RANKED BY RELEVANCE before the Limit clip.
                    // The evaluator's Matches() already computes a fuzzy score per node but
                    // discarded it, leaving matches in STORE-ENUMERATION order — a broad
                    // substring term ("alice" matching dozens of content bodies) then filled
                    // the Take(limit) window with whatever the storage walk yielded first,
                    // and whether a NAME-matching node survived the clip depended on
                    // file-system directory enumeration order. That is the CI-only
                    // SearchQueryTests.TextSearch_CaseInsensitive flake (10 content matches
                    // returned, the Alice-named nodes clipped away on ext4 ordering).
                    // OrderByDescending is stable — but "keeps the walk order" is exactly the
                    // non-order above, so equal-score ties now break on path instead.
                    // An explicit sort: (OrderBy above) still wins over relevance.
                    // The score is ALSO handed on (#6830 review): MeshQuery.ClipMergedInitial
                    // re-sorts every Initial by its Scores and then path, so ranking here without
                    // reporting the rank made every row 0 there and the merge answered PATH order.
                    // The leading key is SearchRanking's tier (#7381): an exact name match and a
                    // Space rank first, the fuzzy score orders within a tier — the same rule the
                    // Postgres generator applies, so both executors clip the same rows.
                    var text = parsedQuery.TextSearch;
                    relevance = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
                    foreach (var n in matchedNodes)
                        relevance[n] = SearchRanking.Boost(n as MeshNode, text) + _evaluator.GetFuzzyScore(n, text);
                    // The tier is ALSO the explicit leading sort key, not only folded into the
                    // score: the fuzzy score has no lower bound (it subtracts a share of the
                    // searchable text's length and every gap), so a row with very large content can
                    // score below a lower tier's row even with the boost added, and a limit clip here
                    // would drop it before the merge could restore tier-first order.
                    var scoreOf = relevance;
                    sorted = matchedNodes
                        .OrderByDescending(n => SearchRanking.Tier(n, text))
                        .ThenByDescending(n => scoreOf[n])
                        .ThenBy(PathTiebreak, StringComparer.Ordinal);
                }
                else
                {
                    // Reached only for a non-default source: with no sort: and no text term,
                    // EffectiveOrderBy is null solely when the query is a change feed
                    // (source:activity / source:accessed), whose ranking is the joined satellite's
                    // and is not this provider's to decide. Path keeps the clip a partition.
                    sorted = matchedNodes.OrderBy(PathTiebreak, StringComparer.Ordinal);
                }

                // 🚨 NEVER hand a projection to a caller typed on MeshNode. ProjectToSelect returns a
                // Dictionary<string, object> — the UNTYPED surface's contract — and the generic consumer
                // below filters with `item is T`, so with T = MeshNode every projected row is silently
                // DROPPED: a query that matches returns the EMPTY set, forever, with no error and no log
                // line. The synced query then caches that empty snapshot in its Replay(1) and every
                // consumer of the id sees "no results" for data that is present.
                //
                // This is the in-memory twin of the Postgres wedge fixed on 2026-08-05
                // (PostgreSqlMeshQuery.CollectQueryResultsAsync / MeshQuery.ProjectSelect carry the same
                // guard and the same comment). That fix never reached this provider, so every
                // `select:`-carrying workspace.GetQuery / hub.GetQuery — which is Query<MeshNode> — came
                // back empty on the in-memory adapter while working fine on PG.
                //
                // The row-level SELECT still narrows what the adapter loads, so a projected read costs
                // only what it asked for; the node simply stays a node for the caller that asked for nodes.
                // Load cap = (Skip ?? 0) + Limit. request.Skip itself is applied
                // POST-MERGE in ClipMergedInitial (applying it here too would
                // double-skip); we only bound the load so a deep walk over a
                // 10 000-row subtree doesn't materialise everything for a 3-item page.
                var loadCap = LoadCap(request, parsedQuery);
                if (loadCap is int cap && cap > 0)
                    sorted = sorted.Take(cap);
                var kept = sorted.ToList();

                IReadOnlyList<object> rows = kept
                    .Select(node => projectSelect && parsedQuery.Select != null
                        ? ParsedQuery.ProjectToSelect(node, parsedQuery.Select)
                        : DropUnprojectedContent(node, parsedQuery))
                    .ToList();
                IReadOnlyList<double>? scores = relevance is null
                    ? null
                    : kept.Select(node => relevance[node]).ToList();
                return (rows, scores);
            });


    /// <summary>
    /// Mirrors the SQL adapters' content projection for the in-memory store: when a
    /// <c>select:</c> is present but does NOT name <c>content</c>, blank
    /// <see cref="MeshNode.Content"/> — the same shape Postgres produces with
    /// <c>NULL::jsonb AS content</c> (<c>PostgreSqlSqlGenerator.GenerateSelectQuery</c>), Cosmos
    /// with its explicit field list, and Snowflake with <c>NULL::variant</c>.
    ///
    /// <para>🚨 This exists for PARITY, and the parity matters more than the (nonexistent)
    /// in-memory saving. Without it the in-memory adapter is the ONLY provider that keeps content
    /// on an unprojected read, so the single nastiest projection defect — a content-reading
    /// consumer whose <c>select:</c> forgot <c>content</c>, which silently yields
    /// <c>Content == null</c> and renders empty — is GREEN in every test and only reproduces on a
    /// real mesh. A test store that cannot express the production failure mode is how that class
    /// of bug ships. See <c>SyncedQueryProjectionContractTest</c> and
    /// Doc/Architecture/CqrsAndContentAccess.</para>
    ///
    /// <para>Only <c>content</c> is conditional: every other MeshNode field is returned regardless
    /// of the select list, exactly as the SQL generators project every other column
    /// unconditionally.</para>
    /// </summary>
    private static object DropUnprojectedContent(object node, ParsedQuery parsedQuery)
    {
        if (parsedQuery.Select is not { Count: > 0 } select)
            return node;
        if (node is not MeshNode meshNode || meshNode.Content is null)
            return node;
        foreach (var field in select)
            if (field.Equals("content", StringComparison.OrdinalIgnoreCase))
                return node;
        // A content sort keeps the content: MeshQuery.ClipMergedInitial re-sorts on it after this
        // provider returns, and with Content blanked every key ties and path order replaces the
        // requested one. Postgres keeps it in the projection for the same reason.
        if (QueryEvaluator.SortReadsContent(parsedQuery.EffectiveOrderBy?.Property))
            return node;
        return meshNode with { Content = null };
    }

    /// <summary>
    /// True when the query explicitly TARGETS satellite nodes — a <c>_</c>-prefixed path segment,
    /// a satellite nodeType, or <c>source:activity</c>/<c>accessed</c>. Such queries keep their
    /// satellites; every other (content) query has satellite-path rows filtered out so the
    /// in-memory adapter matches PG's separate-table behaviour.
    /// </summary>
    /// <summary>
    /// True when the query explicitly asks for satellites, so the satellite exclusion is skipped.
    /// All three signals are CONFIGURATION-driven (never the raw '_' character):
    /// <list type="bullet">
    /// <item><c>source:activity</c> / <c>source:accessed</c> — satellite-backed sources;</item>
    /// <item>a path under a CONFIGURED satellite segment (<see cref="SatelliteTableMapping.IsSatellitePath"/>
    /// matches only the configured <c>_Access</c>/<c>_Thread</c>/… segments — a <c>_Policy</c> path does NOT);</item>
    /// <item>a satellite <c>nodeType</c> filter (<see cref="PartitionDefinition.IsSatelliteNodeType"/>).</item>
    /// </list>
    /// </summary>
    private static bool IsSatelliteTargetedQuery(ParsedQuery parsed)
    {
        if (parsed.Source is QuerySource.Activity or QuerySource.Accessed) return true;
        if (SatelliteTableMapping.IsSatellitePath(parsed.Path)) return true;
        if (parsed.Paths is { Count: > 1 } alternatives && alternatives.Any(p => SatelliteTableMapping.IsSatellitePath(p))) return true;
        var nodeType = parsed.ExtractNodeType();
        return !string.IsNullOrEmpty(nodeType) && PartitionDefinition.IsSatelliteNodeType(nodeType);
    }

    /// <summary>
    /// The result-set exclusions this provider applies to EVERY emission. They are applied in
    /// <see cref="CollectMatched"/>, per query, inside the single read behind the Initial snapshot
    /// AND every live delta (<see cref="ProcessBatch{T}"/> only diffs that read's output) — each
    /// node judged against the query that found it (MeshWeaver#5315).
    ///
    /// <para>🚨 <b>One predicate, one path (#1193, #1250).</b> The snapshot used to own these rules
    /// inline while the live path ran a parallel admission of raw change-notification entities on
    /// <c>_evaluator.Matches</c> alone — and <c>Matches</c> is <c>true</c> for EVERY node when the
    /// query carries no filter and no free-text term (a bare <c>path:X scope:descendants</c>
    /// catalog listing is exactly that shape). So a write to a node the snapshot deliberately
    /// excludes was injected into the live result set as a structural <c>Added</c>, and the very
    /// next re-query — which DOES apply the exclusions — emitted it straight back out as
    /// <c>Removed</c>. A phantom row that flashes into a live search grid and vanishes, plus two
    /// spurious re-renders of the whole result list. Reproduced by the
    /// <c>{path}/_Activity/write-conflict-{n}</c> satellite a MonotonicWriteGuard resolution
    /// writes: it landed inside a <c>path:{root} scope:descendants</c> subscription and turned
    /// <c>SearchResultStormTest</c>'s exact re-render count into a coin flip. The add-then-remove
    /// of an unchanged node is self-evidently wrong — nothing about it changed between the two
    /// frames; only which code path judged it did. #1193 made that admission apply these
    /// exclusions; #1250 deleted the admission outright, because the SAME shape also bypassed
    /// row-level security (<c>Matches</c> performs no permission check) and covered no real
    /// write lag.</para>
    ///
    /// <para><b>1. Satellite paths.</b> Match PG's table separation: a NON-satellite content query
    /// must not return satellite nodes. On PG these live in separate per-prefix tables (the
    /// partition's configured satellite SEGMENTS: <c>_Access</c>→access, <c>_Thread</c>→threads,
    /// <c>_Activity</c>→activities, …), so a mesh_nodes content query never sees them. The
    /// in-memory adapter keeps everything in one store, so we mirror PG's routing here (e.g. an
    /// auto-created AccessAssignment grant otherwise leaked into <c>scope:descendants</c>).</para>
    ///
    /// <para>🚨 Satellite-ness = the node's STORAGE TABLE, which is CONFIGURATION (the configured
    /// satellite segments), NOT the raw '_' character and NOT the nodeType alone:
    /// <list type="bullet">
    /// <item>'_'-but-content: <c>{ns}/_Policy</c> (PartitionAccessPolicy), <c>{ns}/_Provider</c> are
    /// NOT configured segments → they live in mesh_nodes → regular content. The old "any /_Upper"
    /// heuristic hid them (EffectivePermissionTest's PublicRead _Policy lookup vanished).</item>
    /// <item>satellite-nodeType-but-content-PATH: a Notification at <c>{ns}/acme/project/task</c>
    /// (no _Notification segment) is routed BY PATH to mesh_nodes, so it IS content — classifying
    /// by nodeType wrongly hid it (QueryAsync_NamespaceWithDescendants).</item>
    /// </list>
    /// Storage follows the configured path segment, so the exclusion does too.
    /// <see cref="SatelliteTableMapping.IsSatellitePath"/> matches ONLY configured satellite
    /// segments.</para>
    ///
    /// <para><b>2. Partition roots.</b> The auto-provisioned Space node at <c>namespace=""</c> is a
    /// STRUCTURAL container, not content. abac5dec2 stamps them with a current LastModified, so a
    /// deep recursive content LISTING (scope:descendants, no search term) would surface them as
    /// recency/result noise — e.g. <c>is:main scope:descendants sort:LastModified-desc</c> ranking
    /// the just-provisioned namespace roots above real items (FanOut_SortByLastModified), or a
    /// <c>namespace:X scope:descendants</c> listing counting the X root itself
    /// (QueryAsync_NamespaceWithDescendants).</para>
    ///
    /// <para>🚨 Roots are excluded ONLY for the listing shape: scope:descendants with NO free-text
    /// term. A root is KEPT whenever the caller actually wants it:
    /// <list type="bullet">
    /// <item><c>scope:subtree</c> — "the subtree rooted HERE" explicitly includes the root
    /// (autocomplete walks subtree; AcmeSearchTest.SubtreeSearch_FindsOrganizationRootNode);</item>
    /// <item>a free-text term — the root's name/path matched the search, so it IS a result
    /// (<c>*ACME* scope:descendants</c> → AcmeSearchTest.DescendantsSearch_FindsOrganizationRootNode);</item>
    /// <item><c>scope:children</c> (e.g. "list the spaces" surfaces the roots themselves), exact
    /// reads, and explicit <c>nodeType:Space</c>.</item>
    /// </list></para>
    /// </summary>
    private static bool IsExcludedFromResults(object item, ParsedQuery parsedQuery)
    {
        if (item is not MeshNode node)
            return false;
        if (!IsSatelliteTargetedQuery(parsedQuery) && SatelliteTableMapping.IsSatellitePath(node.Path))
            return true;
        return parsedQuery.Scope == QueryScope.Descendants
            && string.IsNullOrEmpty(parsedQuery.TextSearch)
            && !QueryTargetsPartitionRoot(parsedQuery)
            && IsPartitionRoot(node);
    }

    /// <summary>The partition-root (Space) NodeType — matches <c>MeshExtensions.PartitionRootNodeTypeName</c>.</summary>
    private const string PartitionRootNodeType = "Space";

    /// <summary>
    /// True when <paramref name="node"/> is a partition root: a <see cref="PartitionRootNodeType"/>
    /// node at the partition path itself (empty <see cref="MeshNode.Namespace"/>).
    /// </summary>
    private static bool IsPartitionRoot(MeshNode node)
        => string.IsNullOrEmpty(node.Namespace)
            && string.Equals(node.NodeType, PartitionRootNodeType, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the query explicitly targets the partition-root type (<c>nodeType:Space</c>).</summary>
    private static bool QueryTargetsPartitionRoot(ParsedQuery parsed)
        => string.Equals(parsed.ExtractNodeType(), PartitionRootNodeType, StringComparison.OrdinalIgnoreCase);

    private static int? LoadCap(MeshQueryRequest request, ParsedQuery parsedQuery)
    {
        // Engine load cap = (Skip ?? 0) + (request.Limit ?? parsedQuery.Limit).
        // parsedQuery.Limit is the per-query limit:N hint and is still honoured
        // separately if no request-level limit was set.
        var skip = request.Skip ?? 0;
        // Non-positive is "no clip" (MeshQueryRequest.NoLimit), i.e. no load cap either — never a
        // cap of `skip - 1`, which downstream would read as "load almost nothing".
        int? limit = request.Limit is > 0 ? request.Limit
            : request.Limit is null && parsedQuery.Limit is > 0 ? parsedQuery.Limit
            : null;
        return limit is int l ? skip + l : null;
    }

    private static int? MinLimit(int? a, int? b) =>
        (a, b) switch
        {
            (null, null) => null,
            (null, var v) => v,
            (var v, null) => v,
            ({ } x, { } y) => Math.Min(x, y)
        };

    /// <summary>
    /// Shared collector: iterates <see cref="MeshQueryRequest.EffectiveQueries"/>,
    /// runs <see cref="FindMatchingNodes"/> per query (already <see cref="IObservable{T}"/>),
    /// and unions hits by <see cref="MeshNode.Path"/>. Emits — as a single reactive value —
    /// the matched nodes plus the FIRST query's parsed form and every query's base path.
    /// Pure-IObservable: no <c>async</c>, no <c>await</c>, no <c>IAsyncEnumerable</c>.
    /// Replaces the old <c>CollectMatchedAsync</c> whose per-query <c>ForEachAsync</c>
    /// Task-bridge re-entered the single-threaded hub pump under bulk load (the
    /// autocomplete-fan-out deadlock).
    /// <para>
    /// <see cref="MeshQueryRequest.Limit"/> is intentionally NOT pushed into any
    /// per-query parse: doing so on query #0 only made the union iteration-order
    /// dependent. The Limit is enforced post-union in <see cref="RunQueryNodes"/>.
    /// </para>
    /// </summary>
    private IObservable<(IReadOnlyList<object> Matched, ParsedQuery FirstParsed, IReadOnlyList<string> BasePaths)>
        CollectMatched(
            MeshQueryRequest request,
            JsonSerializerOptions options,
            bool useSecurityFilter,
            ReadCompleteness? completeness = null,
            InitialProgress? progress = null)
    {
        var effectiveQueries = request.EffectiveQueries;
        var userId = GetEffectiveUserId(request);

        ParsedQuery? firstParsed = null;
        var basePaths = new List<string>(effectiveQueries.Count);
        var resolved = new List<(ParsedQuery Parsed, QueryScope Scope, string BasePath, string? Context)>(
            effectiveQueries.Count);

        for (var qi = 0; qi < effectiveQueries.Count; qi++)
        {
            var parsedQuery = _parser.Parse(effectiveQueries[qi]);
            if (parsedQuery.Source is QuerySource.Activity or QuerySource.Accessed)
                parsedQuery = parsedQuery with { IsMain = true };

            var (basePath, effectiveScope) = ResolvePathAndScope(parsedQuery, request);
            basePaths.Add(basePath);
            if (qi == 0)
                firstParsed = parsedQuery;
            resolved.Add((parsedQuery, effectiveScope, basePath, request.Context ?? parsedQuery.Context));
        }

        // 🚨 ONE batched read for EVERY exact-path probe of EVERY query in the request
        // (MeshWeaver#5315 / #1186). Each query used to issue its own ReadMany, and the queries run
        // one after the other (the Concat below), so a request of N exact-path queries cost N
        // SEQUENTIAL storage round-trips — each of which, on Postgres, first waits its turn on the
        // process-wide `pg-read:` pool. The Store's standard-pack reconcile asks ONE request for a
        // viewer's entitlement records over every free pack (two `path:` queries per pack, ~30 on
        // memex-cloud), and those 30 serial round-trips are what ran past the query fan-in's 15 s
        // Initial budget (`path:AppleMaps/_Entitlements/{user} select:path`, the first query of that
        // request, 12 times on 2026-09-24). Reading the union once turns N round-trips into one
        // ReadMany; a backend with a batched override answers it in one statement per table.
        var probePaths = resolved
            .SelectMany(q => ProbePaths(q.Parsed, q.BasePath, q.Scope))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return ReadProbes(probePaths, request, options, completeness)
            .SelectMany(probed => resolved
                .Select(q =>
                    // FindMatchingNodes emits objects reactively; apply the RLS validator
                    // (when useSecurityFilter) inline. Dedup runs once on the materialised
                    // set below — cheaper to express, identical union result.
                    FindMatchingNodes(q.Parsed, q.Scope, q.BasePath, userId, q.Context, request, options,
                            completeness, probed)
                        // Satellite paths and partition roots are not content-query results — one
                        // predicate, IsExcludedFromResults, documented there. This read is the SOLE
                        // source of rows for the Initial and every live delta (#1250), so applying it
                        // here applies it everywhere.
                        //
                        // 🚨 Judged against the query that FOUND the node, never the request's first
                        // query. It used to run once over the union against the first query's parse,
                        // so a request pairing `path:{plugin}/_Entitlements/{viewer}` with
                        // `path:{plugin}/_Access/{viewer}_Access` dropped every `_Access` row: the
                        // first query does not target a configured satellite segment, so the second
                        // query's own satellite rows were excluded as if nobody had asked for them.
                        // The Store's entitlement prefetch is exactly that request, and it read every
                        // viewer's grants as absent.
                        .Where(node => !IsExcludedFromResults(node, q.Parsed))
                        .SelectMany(node =>
                        {
                            if (node is MeshNode meshNode)
                            {
                                if (!useSecurityFilter)
                                    return Observable.Return<object>(meshNode);
                                // 🚨 MeshWeaver#7365: the run records what the check DECIDED, apart from
                                // what it could not read, so an incomplete live run still removes a
                                // held row it read and refused.
                                var check = progress?.CheckStarts(meshNode);
                                return ValidateRead(meshNode, userId, check)
                                    .Do(valid =>
                                    {
                                        check?.Done();
                                        if (!valid && !string.IsNullOrEmpty(meshNode.Path))
                                            completeness?.RecordRefusedRead(meshNode.Path);
                                    })
                                    .Where(valid => valid)
                                    .Select(_ => (object)meshNode);
                            }
                            return Observable.Return(node);
                        }))
                // Concat preserves query order (query #0's hits before #1's) — same ordering
                // as the old sequential per-query ForEachAsync fold. ToList materialises the
                // union once; the dedup fold below is in-memory, off the I/O path.
                .Concat())
            .ToList()
            .Select(all =>
            {
                var matchedByPath = new Dictionary<string, MeshNode>(StringComparer.OrdinalIgnoreCase);
                var nonNodeMatched = new List<object>();
                var seenRefs = new HashSet<object>(ReferenceEqualityComparer.Instance);

                foreach (var n in all)
                {
                    if (n is MeshNode mn)
                    {
                        if (!string.IsNullOrEmpty(mn.Path))
                            matchedByPath[mn.Path] = mn;
                        else if (seenRefs.Add(mn))
                            nonNodeMatched.Add(mn);
                    }
                    else if (seenRefs.Add(n))
                    {
                        nonNodeMatched.Add(n);
                    }
                }

                var matched = matchedByPath.Values.Cast<object>().Concat(nonNodeMatched).ToList();
                return ((IReadOnlyList<object>)matched, firstParsed ?? _parser.Parse(""), (IReadOnlyList<string>)basePaths);
            });
    }

    /// <summary>
    /// The exact paths ONE query probes with a point read: the full IN list of a multi-value
    /// <c>path:a|b|c</c>, otherwise the self/ancestor paths its scope includes
    /// (<see cref="GetPathsForScope"/>). <c>source:activity</c> and <c>scope:nextlevel</c> probe
    /// nothing — both are answered by a walk alone. Blank paths are dropped. Pure.
    /// </summary>
    private static IReadOnlyList<string> ProbePaths(ParsedQuery parsedQuery, string basePath, QueryScope effectiveScope)
    {
        if (parsedQuery.Source == QuerySource.Activity || effectiveScope == QueryScope.NextLevel)
            return [];
        var paths = parsedQuery.Paths is { Count: > 1 } multi
            ? multi.ToList()
            : GetPathsForScope(basePath, effectiveScope);
        return paths.Select(NormalizePath).Where(p => !string.IsNullOrEmpty(p)).ToList();
    }

    /// <summary>
    /// The request's ONE batched read of every probed path (see <see cref="CollectMatched"/>),
    /// indexed by path so each query picks out the paths IT asked for. Emits exactly once — an
    /// empty index when nothing is probed, without touching the store.
    ///
    /// <para>🚨 <b>A fault must not cost the healthy paths their rows.</b> One batched read is one
    /// terminal: when any path's read faults (the default <c>ReadMany</c> is a MERGE of point reads,
    /// so one faulting read cancels the others in flight), the batch ends with only what had arrived
    /// by then. Before the reads were batched each query had its own probe and its own catch, so a
    /// fault on one query's path never touched another query's rows. That isolation is kept by
    /// re-reading a faulted batch PATH BY PATH, each with its own catch: the paths that read cleanly
    /// are served, and only a path whose own read faults is dropped and recorded on
    /// <paramref name="completeness"/>, so the Initial says it is short
    /// (<see cref="QueryResultChange{T}.SnapshotIncomplete"/>, MeshWeaver#1186). The healthy path costs
    /// one read; only a faulted batch pays the per-path price the unbatched provider always paid. A
    /// teardown cancellation is not a fault: it stops the read and is not recorded
    /// (see <see cref="PipelineFaultOrStopped{T}"/>).</para>
    /// </summary>
    private IObservable<IReadOnlyDictionary<string, MeshNode>> ReadProbes(
        IReadOnlyList<string> paths, MeshQueryRequest request, JsonSerializerOptions options,
        ReadCompleteness? completeness)
    {
        if (paths.Count == 0)
            return Observable.Return(Index([]));
        return ReadManyDeferred(paths, options)
            .ToList()
            .Select(nodes => Index(nodes))
            .Catch<IReadOnlyDictionary<string, MeshNode>, Exception>(ex =>
            {
                if (IsTeardownCancellation(ex))
                    return PipelineFaultOrStopped<MeshNode>(ex, "ExactScope", request, string.Join(",", paths), completeness)
                        .ToList()
                        .Select(nodes => Index(nodes));
                logger?.LogWarning(ex,
                    "[StorageAdapterMeshQueryProvider.ExactRead] batched read of {Count} path(s) faulted; "
                    + "re-reading them one by one so the paths that read cleanly keep their rows. paths=[{Paths}]",
                    paths.Count, string.Join(",", paths));
                return paths
                    .Select(path => ReadManyDeferred([path], options)
                        .Catch<MeshNode, Exception>(pathFault =>
                            PipelineFaultOrStopped<MeshNode>(pathFault, "ExactScope", request, path, completeness)))
                    .Concat()
                    .ToList()
                    .Select(nodes => Index(nodes));
            });
    }

    /// <summary>
    /// <see cref="IStorageAdapter.ReadMany"/>, with a SYNCHRONOUS throw from the adapter turned into
    /// an <c>OnError</c> so the caller's catch sees it like any other read fault.
    /// </summary>
    private IObservable<MeshNode> ReadManyDeferred(IReadOnlyList<string> paths, JsonSerializerOptions options)
        => Observable.Defer(() =>
        {
            try { return persistence.ReadMany(paths, options); }
            catch (Exception ex) { return Observable.Throw<MeshNode>(ex); }
        });

    /// <summary>The probed nodes by normalized path (ordinal-ignore-case, as the probes match). Pure.</summary>
    private static IReadOnlyDictionary<string, MeshNode> Index(IEnumerable<MeshNode> nodes)
    {
        var byPath = new Dictionary<string, MeshNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
            if (!string.IsNullOrEmpty(node.Path))
                byPath[NormalizePath(node.Path)] = node;
        return byPath;
    }

    /// <summary>
    /// Resolves effective base path (request.DefaultPath fallback) and scope
    /// (Children/Subtree fallback when query has no path + Exact scope) — same
    /// rules previously inlined at the top of the former <c>QueryAsync</c>.
    /// </summary>
    private (string BasePath, QueryScope Scope) ResolvePathAndScope(
        ParsedQuery parsedQuery, MeshQueryRequest request)
    {
        var effectivePath = parsedQuery.Path;
        var effectiveScope = parsedQuery.Scope;
        if (string.IsNullOrEmpty(effectivePath))
        {
            if (!string.IsNullOrEmpty(request.DefaultPath))
                effectivePath = request.DefaultPath;
            if (parsedQuery.Scope == QueryScope.Exact)
                effectiveScope = parsedQuery.HasConditions ? QueryScope.Subtree : QueryScope.Children;
        }
        return (NormalizePath(effectivePath), effectiveScope);
    }

    /// <summary>
    /// Yields matching nodes as they are discovered across all applicable scopes.
    /// No buffering or sorting — results stream immediately.
    /// </summary>
    /// <summary>
    /// Pure-IObservable per-query node finder — no <c>async</c>, no <c>await</c>,
    /// no <c>IAsyncEnumerable</c> bridge inside. The three sub-pipelines
    /// (activity-source / exact-path probes / scope-walk) compose into a single
    /// observable; the caller (<see cref="CollectMatched"/>) consumes
    /// reactively via <c>SelectMany</c>.
    /// </summary>
    private IObservable<object> FindMatchingNodes(
        ParsedQuery parsedQuery,
        QueryScope effectiveScope,
        string basePath,
        string userId,
        string? context,
        MeshQueryRequest request,
        JsonSerializerOptions options,
        ReadCompleteness? completeness,
        IReadOnlyDictionary<string, MeshNode> probed)
    {
        // source:activity is a join with the `_activity` satellites — pushed
        // down to SQL by PostgreSqlSqlGenerator (INNER JOIN activities ON
        // act.main_node = n.path). For pedestrian adapters the equivalent
        // "join" is in the path itself: any activity satellite lives at
        // `{mainPath}/_activity/{actId}`, so we derive the MainNode by string
        // trim and skip the satellite read entirely. 1 walk + 1 read per
        // distinct main — same cost shape as Postgres' JOIN.
        //
        // source:activity is exclusive — bypass the normal walk/exact-probe.
        if (parsedQuery.Source == QuerySource.Activity)
        {
            // Skip the walk-derive-MainNode-then-Read pattern when the adapter's
            // own provider already handles source:activity via a satellite JOIN
            // (PostgreSqlMeshQuery does this in one round-trip). Otherwise the
            // pedestrian walk is N+1 duplicate work running in parallel.
            if (persistence is IScopedQueryStorageAdapter)
                return Observable.Empty<object>();

            const string activitySegment = "/_activity/";
            var seenMains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return WalkAdapter(basePath, QueryScope.Subtree, completeness)
                .Select(path =>
                {
                    if (string.IsNullOrEmpty(path)) return null;
                    var idx = path.IndexOf(activitySegment, StringComparison.OrdinalIgnoreCase);
                    return idx > 0 ? path.Substring(0, idx) : null;
                })
                .Where(mainPath => mainPath != null && seenMains.Add(mainPath))
                // The walk is always Subtree (satellites live BELOW the base), but the DERIVED main
                // node must still satisfy the query's own path scope. Without this, the base node's
                // OWN activity satellites ({base}/_activity/…) surface the base node itself even for
                // a Descendants-scoped query — `source:activity namespace:{user}` showed the user
                // node in its own activity feed (a namespace: query can never match the base node,
                // whose namespace is its parent path).
                .Where(mainPath => string.IsNullOrEmpty(basePath)
                    || PathMatcher.ShouldNotify(mainPath!, basePath, effectiveScope))
                .ToList()
                // Bounded — see WalkConcurrency.
                .SelectMany(mainPaths => Bounded(mainPaths, mainPath => persistence.Read(mainPath!, options)
                    .Take(1)
                    // Surface as warning so silent swallow-and-return-null doesn't make
                    // TimeoutException disappear into "node dropped by Where(!= null)" — visible
                    // cause when a query mysteriously returns fewer rows than expected. Teardown
                    // cancellation is NOT swallowed: it terminates the walk (see SwallowedReadOrStop).
                    .Catch<MeshNode?, Exception>(ex => SwallowedReadOrStop(ex, "SourceActivity.ReadMain", mainPath!, completeness))))
                .Where(node => node != null)
                .Select(node => node!)
                .Where(node => _evaluator.Matches(node, parsedQuery)
                    && !IsExcludedByContext(node, context)
                    && !IsExcludedByIsMain(node, parsedQuery))
                .Catch<MeshNode, Exception>(ex => PipelineFaultOrStopped<MeshNode>(ex, "SourceActivity", request, basePath, completeness))
                .Cast<object>();
        }

        // NextLevel = the populated frontier (the in-memory mirror of the Postgres anti-join).
        // Gather ALL descendant paths first — the suppressor universe. Empty namespace segments
        // have no node, so they never suppress; a real node DOES, which is what skips the empties
        // (e.g. a/b/node surfaces at the root). Then read + filter only the frontier nodes.
        // Scoped adapters (PostgreSqlMeshQuery / Cosmos) compute the frontier in one query — the
        // pedestrian walk would be duplicate work, so skip it.
        if (effectiveScope == QueryScope.NextLevel)
        {
            if (persistence is IScopedQueryStorageAdapter)
                return Observable.Empty<object>();

            var emittedFrontier = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return WalkAdapter(basePath, QueryScope.Descendants, completeness)
                .Where(path => !string.IsNullOrEmpty(path))
                .ToList()
                // Bounded — see WalkConcurrency.
                .SelectMany(allPaths => Bounded(
                    NamespaceFrontier.Frontier(basePath, allPaths).Where(path => emittedFrontier.Add(path)).ToList(),
                    path => persistence.Read(path, options)
                        .Take(1)
                        .Catch<MeshNode?, Exception>(ex => SwallowedReadOrStop(ex, "NextLevel.Read", path, completeness))))
                .Where(node => node != null)
                .Select(node => node!)
                .Where(node => _evaluator.Matches(node, parsedQuery)
                    && !IsExcludedByContext(node, context)
                    && !IsExcludedByIsMain(node, parsedQuery))
                .Catch<MeshNode, Exception>(ex => PipelineFaultOrStopped<MeshNode>(ex, "NextLevel", request, basePath, completeness))
                .Cast<object>();
        }

        // Multi-value `path:a|b|c` — parsedQuery.Paths carries the full IN list.
        // For the path-resolution idiom (`path:a|b|c sort:length(path)-desc limit:1`)
        // this is "probe every candidate ancestor and take the deepest hit", so
        // exact probes across the whole list are exactly what we want — no scope
        // walk on top.
        var emittedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Exact-path probes — answered from the request's ONE batched read (see CollectMatched and
        // ReadProbes): the multi-value `path:a|b|c` URL-resolver query, and every exact `path:`
        // query of a multi-query request, cost one ReadMany between them instead of one each.
        var exactPathNodes = ProbePaths(parsedQuery, basePath, effectiveScope)
            .Select(path => probed.TryGetValue(path, out var hit) ? hit : null)
            .Where(node => node is not null)
            .Select(node => node!)
            .ToList()
            .ToInlineObservable()
            .Where(node => _evaluator.Matches(node, parsedQuery)
                && !IsExcludedByContext(node, context)
                && !IsExcludedByIsMain(node, parsedQuery))
            .Do(node => { if (!string.IsNullOrEmpty(node.Path)) emittedPaths.Add(node.Path); })
            .Catch<MeshNode, Exception>(ex => PipelineFaultOrStopped<MeshNode>(ex, "ExactScope", request, basePath, completeness));

        // Children / Descendants / Hierarchy / Subtree / AncestorsAndSelf scopes —
        // walk via the adapter. Each scope expands to a list of (root, scope)
        // pairs the walker iterates over.
        //  AncestorsAndSelf → Children of each ancestor (one level each).
        //  Hierarchy       → Subtree from self + Children of each ancestor
        //                    (siblings of self and uncles, but not entire
        //                    sibling subtrees — that's the "hierarchy" semantic).
        //  Children / Descendants / Subtree → just basePath, with the scope as-is.
        if (effectiveScope is not (QueryScope.Children
            or QueryScope.Descendants
            or QueryScope.Hierarchy
            or QueryScope.Subtree
            or QueryScope.AncestorsAndSelf))
        {
            return exactPathNodes.Cast<object>();
        }

        // 🚨 When the adapter answers scoped queries with one round-trip
        // (PostgreSqlMeshQuery / CosmosMeshQuery), our ListChildPaths-walk +
        // per-path Read is pure N+1 duplicate work running in parallel with the
        // optimized provider. Skip the walk entirely — the dedicated
        // IMeshQueryProvider for that backend already contributes the rows.
        // The exact-path probes (above) still run for Ancestors/AncestorsAndSelf/
        // multi-path cases that GetPathsForScope populated.
        if (persistence is IScopedQueryStorageAdapter)
        {
            return exactPathNodes.Cast<object>();
        }

        var walkPairs = new List<(string Root, QueryScope Scope)>();
        if (effectiveScope == QueryScope.AncestorsAndSelf)
        {
            foreach (var ancestor in GetPathsForScope(basePath, QueryScope.AncestorsAndSelf))
                walkPairs.Add((ancestor, QueryScope.Children));
        }
        else if (effectiveScope == QueryScope.Hierarchy)
        {
            // descendants of self
            walkPairs.Add((basePath, QueryScope.Subtree));
            // children of each strict ancestor (skip self — already covered)
            foreach (var ancestor in GetPathsForScope(basePath, QueryScope.Ancestors))
                walkPairs.Add((ancestor, QueryScope.Children));
        }
        else
        {
            walkPairs.Add((basePath, effectiveScope));
        }

        // 🚨 Bounded, both halves — see WalkConcurrency. The walks of a multi-pair scope
        // (Hierarchy / AncestorsAndSelf) run one after the other (an ENUMERABLE Concat), and the
        // per-path reads run at most WalkConcurrency at a time over the walked set.
        var matchedScopeNodes = walkPairs
            .Select(pair => WalkAdapter(pair.Root, pair.Scope, completeness))
            .Concat()
            .Where(path => !string.IsNullOrEmpty(path))
            .Where(path => emittedPaths.Add(path))
            .ToList()
            .SelectMany(paths => Bounded(paths, path =>
                persistence.Read(path, options)
                    .Take(1)
                    // Surface swallowed read errors at warning level so a timeout / RLS-deny /
                    // corrupt-row doesn't silently drop the node out of the result set. Teardown
                    // cancellation is NOT swallowed: it terminates the walk (see SwallowedReadOrStop).
                    .Catch<MeshNode?, Exception>(ex => SwallowedReadOrStop(ex, "MatchScope.Read", path, completeness))))
            .Where(node => node != null)
            .Select(node => node!)
            .Where(node => _evaluator.Matches(node, parsedQuery)
                && !IsExcludedByContext(node, context)
                && !IsExcludedByIsMain(node, parsedQuery))
            .Catch<MeshNode, Exception>(ex => PipelineFaultOrStopped<MeshNode>(ex, "MatchScope", request, basePath, completeness));

        // Sequential composition: exact-path probes complete first (populating
        // emittedPaths), then scope-walk filters via the shared HashSet. The
        // Concat operator guarantees the second observable doesn't subscribe
        // until the first completes — same ordering as the original two
        // sequential await-foreach loops.
        return Observable.Concat(exactPathNodes, matchedScopeNodes).Cast<object>();
    }

    /// <summary>
    /// Pure-IObservable breadth-first walk through <see cref="IStorageAdapter.ListChildPaths"/>.
    /// Children scope = one level; Descendants/Subtree/Hierarchy = recursive, one level at a time,
    /// at most <see cref="WalkConcurrency"/> listings in flight. No <c>await</c>, no
    /// <c>.ToTask()</c> — runs end-to-end reactively (per AsynchronousCalls.md).
    /// </summary>
    private IObservable<string> WalkAdapter(string basePath, QueryScope scope, ReadCompleteness? completeness)
    {
        var recursive = scope != QueryScope.Children;
        return WalkLevel(string.IsNullOrEmpty(basePath) ? null : basePath, recursive, completeness);
    }

    /// <summary>
    /// 🚨 Cancellation is NOT a swallowed read error, and must never be handled as one path's miss.
    /// It arrives when the adapter's I/O pool has been drained at mesh teardown — from then on every
    /// pooled <c>Read</c> is refused with an <see cref="OperationCanceledException"/> — and the only
    /// correct response is to STOP the walk. The per-path swallow used to catch it, log a
    /// Warning-with-exception, return <c>null</c> and move on to the next path: a synchronous storm of
    /// one fault record per remaining path (2,342 in ONE CI teardown of a samples-graph walk), which
    /// exhausted the fault-record budget (100 per 10 s) and suppressed every genuine fault logged in
    /// the following ten seconds. Before the FileSystem pool became drainable those same stragglers
    /// ran unsupervised on the unbounded pool instead — the issue #613 teardown-crash shape — so this
    /// is the same defect seen from the other side, and terminating the walk is what closes it.
    ///
    /// <para>🚨 A cancellation raised to express a TIMEOUT is not teardown: it is a read that did not
    /// answer in time — a genuine per-path read fault, dropped and recorded like any other. Treating
    /// it as teardown ended the whole walk on one slow read. The verdict is
    /// <see cref="FaultClassifier"/>'s <see cref="FaultClassification.IsCancellation"/>.</para>
    /// </summary>
    internal static bool IsTeardownCancellation(Exception ex) => FaultClassifier.Classify(ex).IsCancellation;

    /// <summary>
    /// Records, for ONE query run, that this provider answered over reads it could not complete —
    /// so the frame it emits can say so (<see cref="QueryResultChange{T}.SnapshotIncomplete"/>).
    ///
    /// <para>🚨 <b>Why a sink and not a field.</b> A field on the provider would be process-wide
    /// mutable state shared by every concurrent query on this adapter: one partition's timeout would
    /// mark every other caller's snapshot incomplete, and nothing would ever clear it. The sink is
    /// created per subscription by the method that emits the Initial and threaded down to the catches
    /// — one instance per run, collected with the run, visible to nobody else.</para>
    ///
    /// <para>Monotone on purpose: it only ever goes from complete to incomplete. A run whose FIRST
    /// read faulted and whose second succeeded still produced a short snapshot.</para>
    /// </summary>
    private sealed class ReadCompleteness
    {
        private volatile bool dropped;

        /// <summary>True once any read behind this run was caught and its rows dropped.</summary>
        public bool AnyReadDropped => dropped;

        /// <summary>Marks this run's snapshot as short of what the query asked for.</summary>
        public void RecordDroppedRead() => dropped = true;

        private ImmutableHashSet<string> refused = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The paths this run READ and the read check REFUSED (MeshWeaver#7365). Distinct from a dropped
        /// read: a refused row was seen and decided, so even an INCOMPLETE run removes it from the rows
        /// a reader holds — a revoked reader must never keep a row because some OTHER read failed.
        /// </summary>
        public ImmutableHashSet<string> RefusedPaths => Volatile.Read(ref refused);

        /// <summary>Records a row this run read and refused for the reader.</summary>
        public void RecordRefusedRead(string path) => ImmutableInterlocked.Update(ref refused, set => set.Add(path));
    }

    /// <summary>
    /// The per-path read catch: a genuine read fault (timeout / RLS-deny / corrupt row) is surfaced
    /// at Warning and the node dropped (<c>null</c>) so the rest of the result set survives; a
    /// teardown cancellation propagates so the walk terminates — see <see cref="IsTeardownCancellation"/>.
    ///
    /// <para>🚨 The drop is RECORDED on <paramref name="completeness"/>. Keeping the surviving rows is
    /// deliberate and stays; what was wrong was serving them as a COMPLETE answer, which is how a
    /// store fault reached <c>MessageHubGrain</c> as "the node does not exist" (MeshWeaver#1186).</para>
    /// </summary>
    private IObservable<MeshNode?> SwallowedReadOrStop(
        Exception ex, string site, string path, ReadCompleteness? completeness)
    {
        if (IsTeardownCancellation(ex))
            return Observable.Throw<MeshNode?>(ex);
        completeness?.RecordDroppedRead();
        logger?.LogWarning(ex, "[{Site}] swallowed for path={Path}; returning null", site, path);
        return Observable.Return<MeshNode?>(null);
    }

    /// <summary>
    /// The pipeline-level catch: a fault is surfaced at Warning; a teardown cancellation is the
    /// expected end of a walk whose pool has been drained — recorded at Debug (it is not a fault, and
    /// a Warning-with-exception here would still feed the fault sink once per in-flight query at every
    /// teardown) — and either way the query answers empty. See <see cref="IsTeardownCancellation"/>.
    ///
    /// <para>🚨 A fault — never a teardown cancellation — is recorded on
    /// <paramref name="completeness"/> so the emitted Initial carries
    /// <see cref="QueryResultChange{T}.SnapshotIncomplete"/>. A cancellation is NOT recorded: the
    /// query is not answering at all, it is stopping, and marking that incomplete would label every
    /// in-flight snapshot at every mesh teardown.</para>
    /// </summary>
    private IObservable<T> PipelineFaultOrStopped<T>(
        Exception ex, string site, MeshQueryRequest request, string basePath, ReadCompleteness? completeness)
    {
        if (IsTeardownCancellation(ex))
            logger?.LogDebug(
                "[StorageAdapterMeshQueryProvider.{Site}] stopped — the adapter's I/O pool was drained (mesh teardown) query=[{Query}] basePath={BasePath}",
                site, QueryTextRedaction.Redact(string.Join(" | ", request.EffectiveQueries)), basePath);
        else
        {
            completeness?.RecordDroppedRead();
            logger?.LogWarning(ex,
                "[StorageAdapterMeshQueryProvider.{Site}] pipeline threw query=[{Query}] basePath={BasePath}",
                site, QueryTextRedaction.Redact(string.Join(" | ", request.EffectiveQueries)), basePath);
        }
        return Observable.Empty<T>();
    }

    /// <summary>
    /// 🚨 The most storage operations ONE query's pedestrian walk keeps outstanding at a time — per
    /// stage: at most this many <see cref="IStorageAdapter.ListChildPaths"/> calls, and at most this
    /// many per-path <see cref="IStorageAdapter.Read"/> calls.
    ///
    /// <para><b>Why a bound at all.</b> The leaves run through a process-wide FIFO I/O pool (on
    /// Postgres the shared <c>pg-read:</c> pool), and a walk used to expand with unbounded
    /// <c>SelectMany</c>s: every child listing and every read of a level was SUBSCRIBED at once, so one
    /// query over a partition of N nodes enqueued ~2×N admissions ahead of every other read in the
    /// process — head-of-line starvation. A one-row <c>path:</c> probe issued behind it waited for the
    /// whole walk and missed the query fan-in's Initial budget (production: <c>QueryProviderStalledException</c>
    /// on <c>path:Hosting/PlatformBuilds</c>, Doc/Architecture/QueryFanInStallTerminal). With the bound
    /// a walk holds at most a handful of queue positions, and another query's read waits behind those,
    /// never behind the walk's whole remainder. The total work is unchanged — this is fairness, not
    /// headroom; it is NOT a pool cap and raising it is not a fix for anything.</para>
    /// </summary>
    private const int WalkConcurrency = 4;

    /// <summary>
    /// Runs <paramref name="leaf"/> over <paramref name="items"/> with at most
    /// <see cref="WalkConcurrency"/> leaves subscribed at a time — a chunk at a time, the chunks
    /// joined by an ENUMERABLE <c>Concat</c>.
    ///
    /// <para>🚨 Deliberately NOT <c>Select(leaf).Merge(maxConcurrent)</c>: Rx's bounded Merge
    /// subscribes the next queued inner from inside the previous inner's <c>OnCompleted</c>, so a run of
    /// SYNCHRONOUSLY completing leaves queued behind asynchronous ones recurses once per leaf and
    /// overflows the stack (measured: Rx 7, 4 delayed + 200,000 synchronous inners → "Stack overflow").
    /// A cached or in-memory adapter answers synchronously, so that shape is real. The enumerable
    /// <c>Concat</c> is tail-recursive (trampolined), and each chunk's <c>Merge</c> is over at most
    /// <see cref="WalkConcurrency"/> leaves.</para>
    /// </summary>
    private static IObservable<TResult> Bounded<TSource, TResult>(
        IEnumerable<TSource> items, Func<TSource, IObservable<TResult>> leaf)
        => items
            .Chunk(WalkConcurrency)
            .Select(chunk => chunk.Select(item => Observable.Defer(() => leaf(item))).MergeInline())
            .Concat();

    private IObservable<string> WalkLevel(string? parent, bool recursive, ReadCompleteness? completeness)
        => WalkFrontier([parent], recursive, completeness);

    /// <summary>
    /// One breadth-first level: lists every parent of <paramref name="frontier"/> (bounded — see
    /// <see cref="WalkConcurrency"/>), emits the node paths found, and — when
    /// <paramref name="recursive"/> — walks the next level (those nodes plus the node-less
    /// directories). The emission order is level order; every consumer either materialises the walk
    /// or orders its result afterwards (see <see cref="RunQueryNodes"/>'s <c>PathTiebreak</c>).
    /// </summary>
    private IObservable<string> WalkFrontier(
        IReadOnlyList<string?> frontier, bool recursive, ReadCompleteness? completeness)
        => Bounded(frontier, parent => ListLevel(parent, recursive, completeness))
            .ToList()
            .SelectMany(levels =>
            {
                var nodePaths = levels.SelectMany(l => l.NodePaths).ToList();
                var emitted = nodePaths.ToInlineObservable();
                if (!recursive)
                    return emitted;
                var next = nodePaths
                    .Concat(levels.SelectMany(l => l.DirectoryPaths))
                    .Select(p => (string?)p)
                    .ToList();
                return next.Count == 0
                    ? emitted
                    : emitted.Concat(WalkFrontier(next, recursive: true, completeness));
            });

    /// <summary>
    /// One <see cref="IStorageAdapter.ListChildPaths"/> call of the walk, with its own catch: a
    /// failed listing drops that parent's subtree, or only the failing provider's share of it
    /// (<see cref="ChildListingIncompleteException"/>; both recorded on <paramref name="completeness"/>), a
    /// teardown cancellation propagates so the walk stops (see <see cref="IsTeardownCancellation"/>).
    /// </summary>
    private IObservable<(IReadOnlyList<string> NodePaths, IReadOnlyList<string> DirectoryPaths)> ListLevel(
        string? parent, bool recursive, ReadCompleteness? completeness)
        => Observable.Defer(() =>
            {
                try
                {
                    return persistence.ListChildPaths(parent);
                }
                catch (Exception ex)
                {
                    completeness?.RecordDroppedRead();
                    logger?.LogWarning(ex,
                        "[StorageAdapterMeshQueryProvider.WalkLevel] ListChildPaths threw parent={Parent}", parent);
                    return Observable.Empty<(IEnumerable<string>, IEnumerable<string>)>();
                }
            })
            .Take(1)
            .Do(level => logger?.LogDebug(
                "[StorageAdapterMeshQueryProvider.WalkLevel] parent={Parent} recursive={Recursive} nodes=[{Nodes}] dirs=[{Dirs}]",
                parent ?? "(null)", recursive,
                string.Join(",", level.Item1 ?? Enumerable.Empty<string>()),
                string.Join(",", level.Item2 ?? Enumerable.Empty<string>())))
            .Select(level => (
                NodePaths: (IReadOnlyList<string>)(level.Item1 ?? Enumerable.Empty<string>()).ToList(),
                DirectoryPaths: (IReadOnlyList<string>)(level.Item2 ?? Enumerable.Empty<string>()).ToList()))
            .Catch<(IReadOnlyList<string> NodePaths, IReadOnlyList<string> DirectoryPaths), Exception>(ex =>
            {
                // A drained pool cancels the listing exactly like a read — propagate so the walk
                // stops at this level instead of continuing over dead siblings (see IsTeardownCancellation).
                if (IsTeardownCancellation(ex))
                    return Observable.Throw<(IReadOnlyList<string>, IReadOnlyList<string>)>(ex);
                completeness?.RecordDroppedRead();
                logger?.LogWarning(ex, "[StorageAdapterMeshQueryProvider.WalkLevel] parent={Parent} failed", parent);
                // One provider of several could not answer: keep what the others returned. The run is
                // recorded as incomplete above, so nothing reads the missing rows as removed.
                return ex is ChildListingIncompleteException partial
                    ? Observable.Return((
                        (IReadOnlyList<string>)partial.NodePaths.ToList(),
                        (IReadOnlyList<string>)partial.DirectoryPaths.ToList()))
                    : Observable.Empty<(IReadOnlyList<string>, IReadOnlyList<string>)>();
            });

    /// <summary>
    /// Gets the path for an item (MeshNode or object with Path property).
    /// </summary>
    private static string? GetItemPath(object item)
    {
        if (item is MeshNode node)
            return node.Path;

        // Try to get Path property via reflection for partition objects
        var pathProp = item.GetType().GetProperty("Path");
        if (pathProp != null)
            return pathProp.GetValue(item) as string;

        return null;
    }

    /// <summary>
    /// The FINAL sort dimension of every result set this provider emits — the one that turns an
    /// ordering into a TOTAL order, so that <c>Skip</c>/<c>Limit</c> over it is paging rather than
    /// sampling. <see cref="MeshNode.Path"/> is the only field guaranteed present, unique and
    /// stable across the three independent queries a caller issues for three pages.
    ///
    /// <para>A non-<see cref="MeshNode"/> row (a <c>select:</c> projection reaching here, a
    /// partition object) sorts under the empty key: LINQ's sorts are stable, so those rows keep
    /// their relative arrival order rather than being shuffled among themselves. Paging over a
    /// result set made only of those is still undefined — no field of theirs can define it — and
    /// that is a smaller surface than the one this closes, not a claim that it is safe.</para>
    /// </summary>
    private static string PathTiebreak(object item)
        => item is MeshNode node ? node.Path ?? "" : "";

    /// <summary>
    /// Validates a node read operation using INodeValidator instances from DI.
    /// Pure-reactive — no await, no FirstAsync().ToTask() bridge. Each validator's
    /// <see cref="INodeValidator.Validate"/> returns IObservable&lt;NodeValidationResult&gt;
    /// already; we sequence them via Concat and short-circuit via .All, which
    /// disposes the upstream subscription on the first false (so subsequent
    /// validators in the Concat queue never subscribe — same semantics as the
    /// old loop's early <c>return false</c>).
    /// </summary>
    /// <summary>
    /// Whether the SECURED read of <paramref name="request"/> returns exactly what the raw read
    /// returns, on every run of it: the request is stamped as <see cref="WellKnownUsers.System"/>
    /// (so every re-run resolves the same viewer — <see cref="QueryIdentityResolver"/> honours an
    /// explicit request identity before any ambient one), and every validator that judges a Read
    /// declares that it admits System unconditionally (<see cref="ISystemReadTransparentNodeValidator"/>).
    /// A Read validator without that declaration answers false, which keeps today's re-read.
    /// </summary>
    private bool SecuredReadIsTheRawRead(MeshQueryRequest request)
    {
        if (!string.Equals(request.UserId, WellKnownUsers.System, StringComparison.Ordinal))
            return false;
        if (nodeValidators == null)
            return true;
        // Resolved here, at subscribe time, for the same reason ValidateRead resolves per row: a
        // constructor-time resolution would re-enter SecurityService (see the field's comment).
        return nodeValidators
            .Select(lv => lv.Value)
            .Where(v => v.SupportedOperations.Count == 0
                     || v.SupportedOperations.Contains(NodeOperation.Read))
            .All(v => v is ISystemReadTransparentNodeValidator);
    }

    /// <summary>The kinds of permission input that readers of rows in <paramref name="partitions"/> wait
    /// for and that have not answered yet, for the stall terminal's log line. <c>null</c> without the mesh's
    /// stream cache: nothing was looked at, which is not the same as nothing waiting.</summary>
    private IReadOnlyCollection<string>? UnansweredPermissionInputs(IReadOnlySet<string> partitions)
        => (services?.GetService(typeof(IMeshNodeStreamCache)) as MeshNodeStreamCache)
            ?.UnansweredFoldInputs(partitions);

    private IObservable<bool> ValidateRead(
        MeshNode node, string userId, InitialProgress.RowCheck? check = null)
    {
        if (nodeValidators == null)
            return Observable.Return(true);

        // Always use the resolved userId as the validation context. The
        // upstream GetEffectiveUserId has already produced the right value
        // (request.UserId if explicit — including "" → Anonymous —, otherwise
        // ambient AccessContext, defaulting to Anonymous). Building the
        // AccessContext from userId means an explicit anonymous probe
        // (request.UserId = "") gets validated as Anonymous, NOT silently
        // upgraded to the test/circuit's admin context.
        //
        // BUG fixed 2026-05-22: the previous branch fell back to the
        // ambient AccessService.Context when userId == Anonymous, which
        // caused MeshQuery_AnonymousUser_FiltersRestrictedNodes to validate
        // against MMuster (the test's DevLogin admin) and see Private nodes
        // an actual anonymous caller could not.
        var accessContext = new AccessContext { ObjectId = userId };

        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Read,
            Node = node,
            AccessContext = accessContext
        };

        // Resolve lazily — see ctor comment on `nodeValidators` for the
        // SecurityService cycle this defers. Materialise the relevant set
        // synchronously (cheap — typically 0–3 validators per partition);
        // each .Validate(...) call stays observable.
        var relevant = nodeValidators
            .Select(lv => lv.Value)
            .Where(v => v.SupportedOperations.Count == 0
                     || v.SupportedOperations.Contains(NodeOperation.Read))
            .ToList();

        if (relevant.Count == 0)
            return Observable.Return(true);
        check?.Runs(relevant);

        // 🚨 Bounded and FAIL-CLOSED (MeshWeaver#7365). Since an open query re-runs this check on every
        // grant change, a row is shown only on an ESTABLISHED grant, and a verdict that cannot be
        // established withholds it:
        //  • a validator that completes WITHOUT a verdict refuses the row (DefaultIfEmpty(false)).
        //    `.All` over an empty answer was true, so silence admitted the row on the other
        //    validators' say. This is the same rule SyncedQueryDataSourceExtensions.CanRead and the
        //    creation-validator runner hold (#2742);
        //  • a validator that faults refuses the row. It used to fault the whole run, which ended
        //    the query;
        //  • the whole check is bounded by the permission-establishment budget, and past it the row
        //    is refused.
        // A refused row is simply not in this run's result, so an open query that held it removes it.
        //
        // The warning below is reached by a live RE-run, not by a first answer: that one is bounded by the
        // fan-in's QueryInitialBudget, which nests INSIDE this budget and so always elapses first; there
        // the fan-in's stall terminal reports what `check` records (InitialProgress).
        var budget = (services?.GetService(typeof(MeshOperationOptions)) as MeshOperationOptions ?? new MeshOperationOptions())
            .PermissionEstablishmentBudget;
        return relevant
            .Select(v => v.Validate(context).Take(1).Select(r =>
            {
                check?.VerdictGiven();
                if (!r.IsValid)
                    logger?.LogDebug("Validator {Validator} rejected read on node {Path}: {Error}",
                        v.GetType().Name, node.Path, r.ErrorMessage);
                return r.IsValid;
            }).DefaultIfEmpty(false))
            .ToInlineObservable()
            .Concat()
            .All(valid => valid)
            .Timeout(budget)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "Read check on {Path} for {User} reached no verdict within {Budget} — the row is withheld",
                    node.Path, userId, budget);
                return Observable.Return(false);
            });
    }

    /// <summary>
    /// Native reactive autocomplete. A thin scoring layer over <see cref="RunQueryNodes"/>: the
    /// per-query scope walk (over <see cref="IStorageAdapter.ListChildPaths"/> / <c>Read</c>, all
    /// already <see cref="IObservable{T}"/>) is the I/O leaf, pooled inside the adapter. The query
    /// itself stays pure-IObservable here — no async-enumerable, no <c>_ioPool.Run</c>/await-foreach
    /// bridge — so the calling hub's action
    /// block is never blocked. No <c>Task.Run</c> bridge (that was the deadlock), no async-enumerable
    /// on the public surface. Emits a single snapshot then completes.
    /// </summary>
    public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
        string basePath,
        string prefix,
        JsonSerializerOptions options,
        AutocompleteMode mode = AutocompleteMode.RelevanceFirst,
        int limit = 10,
        string? contextPath = null,
        string? context = null)
    {
        var providerName = ((IMeshQueryProvider)this).Name;
        var normalizedPath = NormalizePath(basePath);
        var normalizedPrefix = prefix ?? "";

        // Per-adapter autocomplete is a thin scoring layer over the QUERY
        // stream — autocomplete never reads nodes by path itself, never
        // re-walks the adapter. The query path (QueryCoreAsync) handles the
        // scope walk inside this adapter and returns fully-populated MeshNodes;
        // here we just score them against the prefix.
        //
        // Empty basePath: walk this adapter's full subtree from the root —
        // the per-adapter is its own boss for "find anything matching prefix"
        // inside its data. In routed setups, RoutingMeshQueryProvider has
        // already narrowed basePath to a partition key before calling here,
        // so the per-adapter never sees a truly empty basePath in routed mode.
        var queryString = string.IsNullOrEmpty(normalizedPath)
            ? "scope:subtree"
            : $"path:{normalizedPath} scope:subtree";

        var queryRequest = new MeshQueryRequest
        {
            Query = queryString,
            Context = context,
            ContextPath = contextPath,
            // Over-fetch so the scorer can pick the best matches; the request
            // limit is enforced post-scoring below. Empty basePath means "match
            // anywhere across this adapter" — contains/substring search needs the
            // FULL subtree because the matcher can't push the prefix into the scan.
            Limit = string.IsNullOrEmpty(normalizedPath)
                ? Math.Max(limit * 50, 1000)
                : Math.Max(limit * 5, 100),
        };

        // 🚨 THE VIEWER, resolved HERE — issue #3890. This request used to carry a
        // hard-coded `UserId = null` into a `useSecurityFilter: false` read, so the
        // @-reference drill-down enumerated names, paths and node types out of partitions
        // the caller cannot `get`. It is the SAME storage and the SAME query shape as the
        // secured read; only these two inputs differed, which is what made autocomplete a
        // witness to other people's content (measured on memex 2026-09-10: `@/Initech/`
        // named five nodes for an identity whose `get` and `search` on the very same paths
        // answered nothing).
        //
        // Two halves, and both are needed:
        //
        //  1. Resolve the viewer NOW, on the caller's thread. MeshQuery.Autocomplete composes
        //     eagerly, so this line runs at the same instant — and off the same AccessService —
        //     as MeshService.StampViewer would. Doing it at call time rather than leaving it to
        //     GetEffectiveUserId at subscribe time keeps the answer correct if this path ever
        //     grows a Defer or a pool hop, as the Query surface already has.
        //  2. Stamp ONLY what was actually resolved — the same rule MeshService.StampViewer
        //     documents. Pinning the Anonymous FALLBACK here would make this line the LAST word on
        //     the viewer, and this line is not entitled to be that: GetEffectiveUserId, inside
        //     CollectMatched, is. Leaving UserId null when nothing resolved therefore preserves
        //     that resolution byte-for-byte — today it reaches the same answer at the same
        //     instant (CollectMatched runs eagerly, on this thread), and it is the ONE place that
        //     would still be correct if this path ever grew a Defer or a pool hop.
        var viewer = QueryIdentityResolver.Resolve(
            queryRequest,
            accessService?.Context?.ObjectId ?? accessService?.CircuitContext?.ObjectId);
        if (!viewer.IsUnresolved)
            queryRequest = queryRequest with { UserId = viewer.UserId };

        // Pure-IObservable scoring layer over the query stream — no _ioPool.Run /
        // await foreach bridge (the bulk-fan-out deadlock). RunQueryNodes already
        // composes the (pooled) adapter reads reactively; we just score the snapshot.
        //
        // 🚨 useSecurityFilter: TRUE — the same per-row ValidateRead the secured
        // IMeshQueryProvider.Query<T> applies, so a suggestion and a `get` of the same path
        // agree BY CONSTRUCTION rather than by coincidence. The
        // over-fetch above is filtered, not narrowed: there is no "partitions this user may
        // read" oracle to narrow with (the native SQL providers express it as an inline
        // predicate, never as a list), and a partition-level narrowing would be wrong anyway
        // — grants exist BELOW a partition root, so a caller denied `Initech` may still hold
        // Read on one node inside it. RlsNodeValidator short-circuits synchronously for the
        // caller's own partition, which is the common drill-down.
        return RunQueryNodes(queryRequest, options, useSecurityFilter: true)
            .Select(nodes =>
            {
                var suggestions = new List<QuerySuggestion>();
                foreach (var obj in nodes)
                {
                    if (obj is not MeshNode node) continue;
                    // Skip node types excluded from autocomplete (AddAutocompleteExcludedTypes)
                    if (meshConfiguration?.AutocompleteExcludedNodeTypes.Contains(node.NodeType ?? "") == true)
                        continue;
                    if (context != null && IsExcludedByContext(node, context))
                        continue;

                    var name = node.Name ?? node.Id ?? node.Path ?? "";
                    var path = node.Path ?? "";

                    // Match score: every comparison flows through OrdinalIgnoreCase —
                    // no lowercased copies.
                    double score = 0;

                    if (string.IsNullOrEmpty(normalizedPrefix))
                    {
                        // Empty prefix = list-all-children at basePath. Rank purely by
                        // depth so parents are always visited before descendants (repro:
                        // AutocompleteMultiSourceTest.ShorterPathsWin_ParentBeforeGrandchild).
                        score = 100 - (path.Count(c => c == '/') * 10);
                    }
                    else if (name.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 100 - (name.Length - normalizedPrefix.Length); // shorter prefix match wins
                    }
                    else if (name.Contains(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 50 - (name.IndexOf(normalizedPrefix, StringComparison.OrdinalIgnoreCase));
                    }
                    else if (path.Contains(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 30 - (path.IndexOf(normalizedPrefix, StringComparison.OrdinalIgnoreCase) * 0.1);
                    }
                    else if (FuzzyMatch(name, normalizedPrefix))
                    {
                        score = 25;
                    }

                    // Path-depth penalty for non-empty prefixes too: a parent's name
                    // match beats a deeper descendant's name match of equal strength.
                    if (!string.IsNullOrEmpty(normalizedPrefix))
                        score -= path.Count(c => c == '/');

                    score += PathProximity.ComputeBoost(contextPath, node.Path);

                    if (score > 0)
                        suggestions.Add(new QuerySuggestion(node.Path ?? "", name, node.NodeType, score, node.Icon));
                }

                IEnumerable<QuerySuggestion> ordered = mode switch
                {
                    // PathFirst: path length first, then score, then name (path-based @refs)
                    AutocompleteMode.PathFirst => suggestions
                        .OrderBy(s => s.Path.Length)
                        .ThenByDescending(s => s.Score)
                        .ThenBy(s => s.Name),
                    // RelevanceFirst: score first, then path length, then name (node selection)
                    AutocompleteMode.RelevanceFirst => suggestions
                        .OrderByDescending(s => s.Score)
                        .ThenBy(s => s.Path.Length)
                        .ThenBy(s => s.Name),
                    _ => suggestions
                        .OrderBy(s => s.Path.Length)
                        .ThenByDescending(s => s.Score)
                        .ThenBy(s => s.Name)
                };

                return (IReadOnlyCollection<QueryResult>)ordered
                    .Take(limit)
                    .Select(s => new QueryResult
                    {
                        Path = s.Path,
                        Name = s.Name,
                        NodeType = s.NodeType,
                        Icon = s.Icon,
                        Score = s.Score,
                        ProviderName = providerName,
                    })
                    .ToList();
            });
    }

    /// <summary>
    /// Loose-but-bounded fuzzy match: every character of <paramref name="prefix"/>
    /// must appear in <paramref name="text"/> in order AND within a window of
    /// <c>max(prefix.Length + 2, prefix.Length * 2)</c> characters of the first
    /// matched position. Bounding the window prevents "Sys" from matching
    /// "AsiaRe Profitability Analysis" (which legitimately contains s-y-s in
    /// order across 30 characters spanning unrelated words — caller's filter
    /// then can't reject it, repro:
    /// <c>UnifiedReferenceAutocompleteProviderTest.Provider_AtPartialPrefix_OnlyReturnsMatchingNodes</c>).
    /// The window keeps deliberate intra-word typo-tolerance ("Systmorph" → "Systemorph",
    /// "AmricansIns" → "AmericasIns") while rejecting scattered-letter coincidences.
    /// </summary>
    private static bool FuzzyMatch(string text, string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
            return true;

        // Minimum 3-char prefix to enable fuzzy — single-char "fuzzy" matches
        // anything and is just noise.
        if (prefix.Length < 3)
            return false;

        var window = Math.Max(prefix.Length + 2, prefix.Length * 2);
        int prefixIndex = 0;
        int firstMatchIndex = -1;
        for (int i = 0; i < text.Length; i++)
        {
            // Substring compare with explicit OrdinalIgnoreCase instead of
            // lowercasing both sides — canonical case-insensitive comparison
            // on 1-char windows, no string allocations.
            if (string.Compare(text, i, prefix, prefixIndex, 1,
                    StringComparison.OrdinalIgnoreCase) != 0)
                continue;
            if (firstMatchIndex < 0)
                firstMatchIndex = i;
            else if (i - firstMatchIndex >= window)
                return false; // window blown — not a real match
            prefixIndex++;
            if (prefixIndex >= prefix.Length)
                return true;
        }
        return false;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return "";

        // Remove leading/trailing slashes and normalize
        return path.Trim('/').Replace('\\', '/');
    }

    private static List<string> GetPathsForScope(string basePath, QueryScope scope)
    {
        var paths = new List<string>();

        // Children and Descendants scopes do NOT include self
        // Children are fetched separately by GetChildrenAsync
        // Descendants are fetched separately by GetDescendantsAsync
        // NextLevel is discovered via a frontier walk (no exact-path probes).
        if (scope == QueryScope.Children || scope == QueryScope.Descendants || scope == QueryScope.NextLevel)
        {
            return paths;
        }

        // Include self for: Exact, Hierarchy, Subtree, AncestorsAndSelf
        // Ancestors does NOT include self
        if (scope != QueryScope.Ancestors)
        {
            paths.Add(basePath);
        }

        // Add ancestor paths for: Ancestors, AncestorsAndSelf, Hierarchy
        if (scope == QueryScope.Ancestors || scope == QueryScope.AncestorsAndSelf || scope == QueryScope.Hierarchy)
        {
            var segments = basePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = segments.Length - 1; i >= 0; i--)
            {
                var ancestorPath = string.Join("/", segments.Take(i));
                if (!paths.Contains(ancestorPath, StringComparer.OrdinalIgnoreCase))
                    paths.Add(ancestorPath);
            }
        }

        return paths;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 🚨 The projection passes the SAME per-row <see cref="ValidateRead"/> a secured query applies.
    /// <c>MeshQuery.Select</c> fans out to every provider and takes the first non-null answer, and this
    /// provider is registered on every mesh (also where listings defer to a native SQL provider), so a
    /// projection read straight from storage here answered a property of any node for any caller,
    /// whatever the native provider withheld. The viewer is resolved NOW, on the caller's thread — the
    /// same instant <c>MeshService</c> resolves it — because the read below may complete on another.
    /// System (the infrastructure identity) is not narrowed.
    /// </remarks>
    public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options)
    {
        var viewer = QueryIdentityResolver.Resolve(MeshQueryRequest.FromQuery($"path:{path}"), AmbientViewer());
        // persistence.Read is already IObservable — stay reactive end-to-end, no ToTask.
        return persistence.Read(path, options)
            .Take(1)
            .SelectMany(node => node is null
                ? Observable.Return<MeshNode?>(null)
                : viewer.IsSystem
                    ? Observable.Return<MeshNode?>(node)
                    : ValidateRead(node, viewer.UserId).Select(readable => readable ? node : null))
            .Select(node =>
            {
                if (node != null && typeof(MeshNode).GetProperty(property)?.GetValue(node) is T typedValue)
                    return typedValue;
                return default;
            });
    }

    /// <inheritdoc cref="IMeshQueryCore.Query{T}"/>
    IObservable<QueryResultChange<T>> IMeshQueryCore.Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        => ObserveQueryInternal<T>(request, options, useSecurityFilter: false);

    /// <inheritdoc />
    public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
        => ObserveQueryInternal<T>(request, options, useSecurityFilter: true);

    /// <summary>
    /// Shared Query body. <paramref name="useSecurityFilter"/> selects between the
    /// security-filtered (IMeshQueryProvider surface) and the raw (IMeshQueryCore
    /// surface) <see cref="RunQueryNodes"/> read. The latter is what
    /// SecurityService consumes via SyncedQueryMeshNodes — it must NOT re-enter
    /// SecurityService for filtering, otherwise the DI container detects a cycle.
    /// </summary>
    private IObservable<QueryResultChange<T>> ObserveQueryInternal<T>(
        MeshQueryRequest request,
        JsonSerializerOptions options,
        bool useSecurityFilter)
    {
        // #20: defer to the native fan-out provider for unscoped + satellite queries
        // (still emit an empty Initial so MeshQuery's merge counter advances — an
        // Observable.Empty here would never increment our slot and hang the merge).
        if (_deferToNative && DefersToNativeProvider(request))
            return Observable.Return(new QueryResultChange<T>
            {
                ChangeType = QueryChangeType.Initial,
                Version = Interlocked.Increment(ref _version),
                Query = _parser.Parse(request.EffectiveQueries.FirstOrDefault()),
                Items = Array.Empty<T>(),
                Timestamp = DateTimeOffset.UtcNow,
            });

        // Use the synchronous Observable.Create overload so no TaskScheduler is
        // captured at subscribe-time. Observable.Create(async ...) captures the
        // caller's scheduler; when that caller is an Orleans grain handler the
        // continuation deadlocks against the grain's single-threaded scheduler.
        // Staged, so the fan-in's stall terminal can say how far the first answer got (InitialProgress).
        return new StagedQuery<QueryResultChange<T>>(
            () => new InitialProgress(useSecurityFilter, UnansweredPermissionInputs),
            (observer, progress) =>
        {
            // For change-feed scoping, accept a notification if it matches ANY
            // of the request's queries' resolved (basePath, scope) pairs. The
            // first query supplies the parsedQuery emitted on QueryResultChange
            // for back-compat with single-query consumers.
            var effectiveQueries = request.EffectiveQueries;
            var scopeFilters = effectiveQueries
                .Select(q =>
                {
                    var parsed = _parser.Parse(q);
                    var (bp, sc) = ResolvePathAndScope(parsed, request);
                    return (BasePath: bp, Scope: sc);
                })
                .ToList();
            var parsedQuery = _parser.Parse(effectiveQueries[0]);
            // 🚨 The TYPE half of the relevance test (Doc/Architecture/LiveQueryRequeryCost). The
            // scope test below looks at the path alone, and every trigger costs a FULL re-read —
            // for the security fold's permanent queries (every partition's AccessAssignment and
            // _Policy index, the mesh-wide GroupMembership index) that is a walk of the partition
            // or of the whole mesh on EVERY write beneath it, whatever was written. That made the
            // cost of one write grow with the size of the mesh. A change whose old and new node
            // types both lie outside a query's required types cannot move its result, so it does
            // not trigger one. RAW surface only: a secured result also moves with grants, and a
            // grant is exactly a node of another type (see NodeTypeChangeRelevance).
            //
            // 🚨 …UNLESS the secured read is the raw read. One that runs as SYSTEM, in a mesh whose
            // every Read validator admits System unconditionally, is filtered by nothing: no grant
            // can move its result, so the type test is exact for it too. That is the shape of every
            // mesh-wide catalog the platform keeps open for the life of the mesh — the UiContribution
            // menu catalog, the NodeType catalogs, the package index, all read as System — and with
            // three of them re-walking the WHOLE mesh on every write, one write cost ~1 s at the end
            // of a node-repo gate's install and the gate ran past its 45-minute cap
            // (Doc/Architecture/LiveQueryRequeryCost, "The secured surface").
            var relevantNodeTypes = (useSecurityFilter && !SecuredReadIsTheRawRead(request))
                || scopeFilters.Any(sf => sf.Scope == QueryScope.NextLevel)
                    ? null
                    : NodeTypeChangeRelevance.RequiredNodeTypes(effectiveQueries.Select(q => _parser.Parse(q)));
            var (firstBasePath, firstScope) = scopeFilters[0];
            var effectivePath = firstBasePath;
            var effectiveScope = firstScope;
            var normalizedBasePath = effectivePath;
            var currentItems = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
            var disposables = new CompositeDisposable();
            var cts = new CancellationTokenSource();
            disposables.Add(cts);

            // Pure-IObservable query: RunQueryNodes composes the (pooled) adapter
            // reads reactively and emits the full snapshot once — no IAsyncEnumerable,
            // no _ioPool.Run / await-foreach bridge that re-entered the single-threaded
            // hub pump and deadlocked under bulk fan-out. useSecurityFilter selects the
            // RLS-filtered (IMeshQueryProvider) vs raw (IMeshQueryCore) read.
            // 🚨 ONE sink per RUN, never a field (MeshWeaver#1186, #7399): every read behind a run
            // records a dropped read on that run's sink, and the run's frame carries the verdict —
            // the Initial as SnapshotIncomplete, a live re-query as the `Complete` ProcessBatch must
            // see before it may assert a removal. A sink shared across runs is monotone and could not
            // say WHICH live run was short; a field would mark every other concurrent caller's
            // snapshot incomplete and never clear (see ReadCompleteness).
            var completeness = new ReadCompleteness();
            IObservable<(List<(string? Path, T Item)> Rows, List<double>? Scores, bool Complete,
                ImmutableHashSet<string> Refused)> RunQuery(
                ReadCompleteness runCompleteness, InitialProgress? runProgress = null) =>
                RunRankedQueryNodes(request, options, useSecurityFilter,
                        projectSelect: typeof(T) != typeof(MeshNode),
                        completeness: runCompleteness,
                        progress: runProgress)
                    .Select(ranked =>
                    {
                        var results = new List<(string?, T)>();
                        // Kept parallel to the rows that survive the type filter.
                        var scores = ranked.Scores is null ? null : new List<double>();
                        for (var i = 0; i < ranked.Rows.Count; i++)
                        {
                            if (ranked.Rows[i] is not T typed)
                                continue;
                            results.Add((GetItemPath(typed), typed));
                            scores?.Add(ranked.Scores![i]);
                        }
                        // Read AFTER the run's reads have all answered — RunRankedQueryNodes emits
                        // once, over the collected walk — so the verdict is final for this run.
                        return (results, scores, !runCompleteness.AnyReadDropped,
                            runCompleteness.RefusedPaths);
                    });

            // Subscribe to persistence.Changes BEFORE running the initial query so
            // notifications during the I/O window are captured. After Initial, the SAME
            // subscription routes straight into the live re-query pipeline.
            // persistence.Changes is the adapter-level Subject (in-process);
            // cross-process change visibility relies on the backend's own change
            // feed (PG LISTEN/NOTIFY, Cosmos change feed) feeding per-process
            // Subjects — same shape as prod.
            //
            // 🚨 ONE subscription for this query's whole lifetime — never a second one attached
            // at Initial. This used to be two: an "early" one that buffered into earlyBacklog
            // while `!initialDone`, and a "live" one attached inside the initialResults callback,
            // after which the early one was disposed. That handoff DROPPED a notification, and it
            // dropped it PERMANENTLY:
            //
            //   IsolatedChangeFeed.OnNext snapshots its observer list BEFORE delivering (it must —
            //   a subscriber may attach or detach mid-publish). A write published just before the
            //   live subscription was attached is therefore delivered against a snapshot that
            //   contains ONLY the early observer — and by the time that delivery ran, the callback
            //   had already set initialDone = true and drained the (empty) backlog. The early
            //   handler's `if (!initialDone)` then threw the notification away, the live observer
            //   never saw it because it was not in the snapshot, and nothing re-triggers the
            //   re-query. The node stayed invisible to that subscription for its whole life, while
            //   a point read and any FRESH subscription returned it immediately.
            //
            //   Measured, not theorised: instrumenting both observers reproduced it in
            //   MeshWeaver.AI.Test (4-wide, DOTNET_PROCESSOR_COUNT=4) — the notification arrives
            //   with match=True on the early observer AFTER `Initial items=0 backlog=0`, and no
            //   live delivery and no re-query for that base path ever follow. That is the
            //   long-running ThreadTokenUsageTest/ModelSubstitutionTest `WaitForUsage` red
            //   (#1040, #1812, #2001), and in the portal the same shape makes any live children
            //   listing — the chat token chip, a notification bell, a folder view — miss a node
            //   created in that window until something else changes under the same base path.
            //
            // With a single subscription the window cannot exist: the routing decision is made
            // inside the same lock that publishes the buffer, so every notification lands either
            // in the backlog or in the live buffer, and never between them.
            var earlyBacklog = new List<DataChangeNotification>();
            var earlyLock = new object();
            var initialDone = false;
            // The MainNodes the held rows' Read is decided through (a satellite reads through its
            // MainNode, possibly in another partition). The access follow reads it at each signal;
            // it is replaced after every run, on the run's own serialized thread.
            var heldMainNodes = ImmutableHashSet<string>.Empty;
            void HoldMainNodes()
                => Volatile.Write(ref heldMainNodes, currentItems.Values
                    .OfType<MeshNode>()
                    .Select(n => n.MainNode)
                    .Where(m => !string.IsNullOrEmpty(m))
                    .Select(m => m!)
                    .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase));
            // Published under `earlyLock` in the same critical section that sets initialDone.
            Subject<DataChangeNotification>? liveBuffer = null;
            void Route(DataChangeNotification n)
            {
                Subject<DataChangeNotification>? live;
                lock (earlyLock)
                {
                    if (!initialDone)
                    {
                        earlyBacklog.Add(n);
                        return;
                    }
                    live = liveBuffer;
                }
                if (live is null)
                    return;
                // Torn down between the read and the push — teardown disposes this
                // subscription BEFORE the buffer (insertion order, see below), so this is
                // narrow, and swallowing it here keeps a disposal race from reaching the
                // adapter's fan-out.
                try { live.OnNext(n); }
                catch (ObjectDisposedException) { }
            }
            disposables.Add(persistence.Changes
                .Where(n => NodeTypeChangeRelevance.CanAffect(n, relevantNodeTypes)
                    && scopeFilters.Any(sf => PathMatcher.ShouldNotify(n.Path, sf.BasePath, sf.Scope)))
                .Subscribe(Route));
            // 🚨 A declared hole in the feed is a trigger for EVERY live query, past every
            // relevance filter: a commit made by another process while the cross-process channel
            // was down may have entered or left this result set, and no notification will ever
            // say so (Plugins#3000). The trigger is only a trigger — the re-query is the sole
            // source of rows (#1250) and ProcessBatch diffs it against currentItems, so a gap
            // that changed nothing here emits nothing.
            //
            // A SEPARATE subscription into the same Route, never `.Merge` into the one above:
            // Merge serialises its sources behind one gate, so a notification whose re-query runs
            // inline on the delivering thread would hold that gate and park every concurrent
            // delivery behind it (LiveRequeryCoalescingTest measures exactly that park). Same
            // backlog-or-live routing either way; registered AFTER the feed subscription and
            // BEFORE the buffer, so teardown order is unchanged.
            disposables.Add(persistence.ChangeFeedGaps
                .Subscribe(gap => Route(gap.ToRequeryTrigger())));
            // 🚨 MeshWeaver#7365: a SECURED query also re-runs when a grant or a revocation lands that
            // can move one of its rows, whether or not that write lies under the query's scope (an
            // ancestor's _Access, a group membership, a role). The re-query re-decides every row through
            // ValidateRead, so a revoked row leaves as Removed and a newly readable one arrives as Added.
            // A separate subscription into the same Route, for the reason the gap subscription gives.
            // The follow is the query's own: a fault in it ends the query, because a listing that can no
            // longer follow access must not go on serving rows.
            if (useSecurityFilter && !SecuredReadIsTheRawRead(request))
                disposables.Add(SecuredQueryAccessFollow
                    .RecheckTriggers(services, ViewerOf(request),
                        scopeFilters.Select(sf => sf.BasePath).ToArray(),
                        () => Volatile.Read(ref heldMainNodes))
                    .Subscribe(Route, ex =>
                    {
                        logger?.LogWarning(ex,
                            "[StorageAdapterMeshQueryProvider] the access follow of an open secured query faulted — ending the query");
                        observer.OnError(ex);
                    }));

            progress.ReadStarts();
            disposables.Add(
                RunQuery(completeness, progress).Subscribe(
                    initial =>
                    {
                        progress.InitialReached();
                        var initialItems = new List<T>();
                        foreach (var (path, item) in initial.Rows)
                        {
                            initialItems.Add(item);
                            if (!string.IsNullOrEmpty(path))
                                currentItems[path] = item;
                        }
                        HoldMainNodes();

                        DataChangeNotification[] backlog;
                        var changeBuffer = new Subject<DataChangeNotification>();
                        // 🚨 ORDER MATTERS (mirror of PostgreSqlMeshQuery's live pipeline).
                        // CompositeDisposable disposes in INSERTION order, and the ONE feeding
                        // subscription was registered above, BEFORE this buffer. The other way
                        // round, teardown disposes changeBuffer first while the subscription is
                        // still live, and a write landing in that window calls OnNext on a
                        // disposed Subject → ObjectDisposedException thrown back into the
                        // adapter's change-feed fan-out — where a plain-Subject merge aborts
                        // delivery to every later subscriber, and IsolatedChangeFeed's
                        // disposed-observer branch can misattribute the throw (issue #889).
                        disposables.Add(changeBuffer);
                        // 🚨 Zero debounce, ONE re-query at a time, and COALESCED —
                        // never a queue of one full read per notification
                        // (MeshWeaver#5344 / #5315 / #1186).
                        //
                        // No debounce: Buffer(DefaultDebounceInterval) was a 100 ms
                        // window, and that window was the race behind
                        // order-dependent permission-check flakes — subscribers
                        // attaching during the gap saw the pre-write Replay(1)
                        // snapshot. An idle query here still re-runs at once.
                        //
                        // One at a time, because ProcessBatch diffs against the
                        // shared currentItems.
                        //
                        // Coalesced, because the shape this replaced —
                        // changeBuffer.Select(_ => RunQuery()).Concat() — queued
                        // one full read per notification, unboundedly. A burst of
                        // N writes under this query's scope cost N back-to-back
                        // walks, and the queue grows fastest exactly when reads
                        // are slowest. On partitioned Postgres this provider
                        // serves every path with a `_` segment (_Access,
                        // _Activity, _Install, …), so that backlog sat on the
                        // same read pools an activation's path resolution waits
                        // on — the Initial the fan-in's stall terminal then fires
                        // on. Triggers arriving while a re-query is in flight fold
                        // into ONE follow-up that starts after the last of them
                        // arrived, so it reads every write they announced: the
                        // queue's last answer, without the reads in between.
                        //
                        // 🚨🚨 THE NOTIFICATION IS A TRIGGER, NEVER A RESULT ROW (#1250).
                        // The notification's raw `Entity` is deliberately discarded: RunQuery is
                        // the ONLY source of rows, so every emission — Initial and every live
                        // delta alike — carries exactly what the (RLS-filtered, when this is the
                        // secured IMeshQueryProvider surface) read returned.
                        //
                        // This used to "supplement" the re-query with `change.Entity` whenever
                        // `_evaluator.Matches` accepted it, to cover a supposed write lag. It
                        // could never do that, and it was a row-level-security BYPASS:
                        //  • Matches() consults ONLY the query's filter and free-text term
                        //    (QueryEvaluator.Matches) — no permission check of any kind. A write
                        //    under the subscription's base path to a node the subscriber cannot
                        //    read was injected into their result set as an `Added` carrying the
                        //    node AND its Content, and nothing downstream re-filtered it
                        //    (MeshQuery.TryFilterDuplicateLiveChange forwards duplicate Addeds by
                        //    design). The next re-query took it back out as `Removed` — a flicker
                        //    of data the caller was never entitled to.
                        //  • There was no write lag to cover. EVERY adapter that populates
                        //    `Entity` commits to the store BEFORE publishing
                        //    (InMemoryStorageAdapter.Write, SqliteStorageAdapter.Write,
                        //    PostgreSqlStorageAdapter.Write/PublishChanges,
                        //    SnowflakeStorageAdapter.Write; FileSystemChangeWatcher notifies with
                        //    the node it just READ back). Conversely every source whose
                        //    notification can outrun row visibility — PG's LISTEN/NOTIFY
                        //    (PostgreSqlChangeListener), the Cosmos change feed, the Snowflake
                        //    poller — passes `Entity = null`, so the supplement could not fire
                        //    for them even in principle.
                        //  • Whenever the supplement DID change the outcome, the re-query was the
                        //    one that was right: the row it re-added was one the read had
                        //    excluded by RLS, by satellite-table routing (#1193), by a path
                        //    filter, or past the load cap. It also raced the per-schema PG
                        //    delegate over the same write, which is the provider race #889
                        //    documents in MeshQuery.TryFilterDuplicateLiveChange.
                        disposables.Add(
                            changeBuffer
                                .CoalesceWhileRunning(() => RunQuery(new ReadCompleteness()))
                                .Subscribe(
                                    newResults =>
                                    {
                                        ProcessBatch(
                                            newResults.Rows, newResults.Complete, newResults.Refused,
                                            currentItems, parsedQuery, observer);
                                        HoldMainNodes();
                                    },
                                    ex => observer.OnError(ex)));

                        // 🚨 The Initial goes out BEFORE the live buffer is published, so it is delivered
                        // ALONE. A re-query runs on another thread and emits from ProcessBatch: with the
                        // live route already open, its Added could start while this thread was still
                        // inside OnNext(Initial), and the merge above (MeshQuery: RetryTransientConnect,
                        // Rx's RetryWhen) DISCARDS an OnNext that arrives while another is in progress.
                        // The row was then in currentItems, so no later re-query announced it: a node
                        // created in that window stayed missing from the live list. Until the lock below
                        // a notification waits in the backlog, which is drained right after it.
                        observer.OnNext(new QueryResultChange<T>
                        {
                            ChangeType = QueryChangeType.Initial,
                            Items = initialItems,
                            // 🚨 The relevance this provider RANKED by travels with the rows
                            // (#6830 review). RunQueryNodes orders a free-text read by fuzzy score
                            // before its load cap, but the merge (MeshQuery.ClipMergedInitial)
                            // re-sorts by Scores and then path — so a frame without them made every
                            // row score 0 and handed back PATH order, weaker matches first and Skip
                            // paging the wrong window.
                            Scores = initial.Scores,
                            Query = parsedQuery,
                            Version = Interlocked.Increment(ref _version),
                            Timestamp = DateTimeOffset.UtcNow,
                            // 🚨 The snapshot says whether it is COMPLETE (MeshWeaver#1186). A store
                            // fault caught in the walk or the exact-path probe drops rows and still
                            // arrives here; without this the frame claimed a full answer, the merge
                            // recorded no silent provider, and PathResolutionService's floor refusal
                            // could not fire — so a failed read reached MessageHubGrain as "the node
                            // does not exist" and a per-node hub was refused over a working node.
                            SnapshotIncomplete = completeness.AnyReadDropped,
                        });

                        // Publish the live buffer and flip the gate in ONE critical section, so
                        // the feeding subscription's next notification routes to exactly one of
                        // the two and can never fall between them.
                        lock (earlyLock)
                        {
                            backlog = earlyBacklog.ToArray();
                            earlyBacklog.Clear();
                            liveBuffer = changeBuffer;
                            initialDone = true;
                        }

                        // The backlog goes through the same serialised pipeline, never a parallel
                        // RunQuery that would race the first live batch — and as ONE trigger. All of
                        // it arrived before this run starts, so one run reads everything it announced.
                        // 🚨 One entry at a time did NOT fold (MeshWeaver#10462): over a store that
                        // answers inline each run is finished before the next entry is pushed, so a
                        // backlog of N cost N full reads.
                        // It still re-runs once: the first read may have missed what arrived meanwhile.
                        if (backlog.Length > 0)
                        {
                            Scheduler.Default.Schedule(() =>
                            {
                                if (disposables.IsDisposed) return;
                                // The values are never read, only that there is one (#1250).
                                try { changeBuffer.OnNext(backlog[^1]); }
                                catch (ObjectDisposedException) { }
                            });
                        }
                    },
                    ex => observer.OnError(ex)));

            return disposables;
        });
    }

    /// <summary>
    /// Diffs one re-query snapshot against the live result set and emits the Added / Updated /
    /// Removed deltas. <b>The re-query is the ONLY source of result rows</b> — see the note on the
    /// live pipeline in <see cref="ObserveQueryInternal{T}"/> for why the change notification's raw
    /// entity is deliberately not admitted here (#1250).
    ///
    /// <para>🚨 <b>An INCOMPLETE run removes nothing</b> (MeshWeaver#7399). When
    /// <paramref name="complete"/> is false a read behind this run was caught and its rows dropped,
    /// so a row missing from <paramref name="newResults"/> may be a row the run could not READ — not
    /// one that is gone. Diffing it as complete emitted <c>Removed</c> for every such row, and with no
    /// write left to re-trigger the query the live result stayed wrong (measured: a listing of 174
    /// rows went to 0 and stayed there). Such a run asserts only what it read — additions and updates
    /// — and keeps every held row it did not see; the next COMPLETE run, on the next trigger under the
    /// scope, settles the removals. Deliberately no retry here: a persistent fault would turn every
    /// trigger into a storm of re-reads (Doc/Architecture/LiveQueryRequeryCost).</para>
    /// </summary>
    private void ProcessBatch<T>(
        List<(string? Path, T Item)> newResults,
        bool complete,
        IReadOnlySet<string> refused,
        Dictionary<string, T> currentItems,
        ParsedQuery parsedQuery,
        IObserver<QueryResultChange<T>> observer)
    {
        var newItems = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, item) in newResults)
            if (!string.IsNullOrEmpty(path))
                newItems[path] = item;

        var addedItems = new List<T>();
        var updatedItems = new List<T>();
        var removedItems = new List<T>();

        foreach (var (path, item) in newItems)
        {
            if (currentItems.TryGetValue(path, out var existing))
            {
                if (!ItemEquals(existing, item))
                    updatedItems.Add(item);
            }
            else
            {
                addedItems.Add(item);
            }
        }
        if (complete)
        {
            foreach (var (path, item) in currentItems)
            {
                if (!newItems.ContainsKey(path))
                    removedItems.Add(item);
            }
            currentItems.Clear();
        }
        else
        {
            // 🚨 MeshWeaver#7365: an incomplete run keeps what it could not READ, never what it read
            // and REFUSED. A revoked reader must not keep a row because some other read failed.
            var refusedHeld = currentItems
                .Where(held => !newItems.ContainsKey(held.Key) && refused.Contains(held.Key))
                .ToList();
            foreach (var (path, item) in refusedHeld)
            {
                removedItems.Add(item);
                currentItems.Remove(path);
            }
        }
        if (!complete && currentItems.Keys.Any(path => !newItems.ContainsKey(path)))
        {
            logger?.LogWarning(
                "[StorageAdapterMeshQueryProvider.ProcessBatch] live re-query was INCOMPLETE (a read was dropped) — "
                + "kept {Kept} held row(s) it did not read instead of removing them; the next complete run settles removals",
                currentItems.Keys.Count(path => !newItems.ContainsKey(path)));
        }

        // An incomplete run overlays what it READ onto the rows already held; a complete one replaces them.
        foreach (var (p, v) in newItems) currentItems[p] = v;

        void Emit(QueryChangeType type, IReadOnlyList<T> items)
        {
            if (items.Count == 0) return;
            observer.OnNext(new QueryResultChange<T>
            {
                ChangeType = type,
                Items = items,
                Query = parsedQuery,
                Version = Interlocked.Increment(ref _version),
                Timestamp = DateTimeOffset.UtcNow,
            });
        }
        Emit(QueryChangeType.Added, addedItems);
        Emit(QueryChangeType.Updated, updatedItems);
        Emit(QueryChangeType.Removed, removedItems);
    }

    /// <summary>
    /// Compares two items for equality in the context of DistinctUntilChanged.
    /// For MeshNode, strips non-serializable fields (HubConfiguration, GlobalServiceConfigurations)
    /// before comparison to avoid false negatives from Func&lt;&gt; reference inequality.
    /// </summary>
    private static bool ItemEquals<T>(T a, T b)
    {
        if (a is MeshNode nodeA && b is MeshNode nodeB)
        {
            // Compare content-relevant fields only, stripping volatile/non-serializable fields
            return nodeA with { HubConfiguration = null, GlobalServiceConfigurations = [], LastModified = default, Version = 0 }
                == nodeB with { HubConfiguration = null, GlobalServiceConfigurations = [], LastModified = default, Version = 0 };
        }
        return Equals(a, b);
    }

    /// <summary>
    /// Checks whether a node should be excluded based on context.
    /// Checks both type-level exclusion (from MeshConfiguration) and node-level exclusion.
    /// </summary>
    private bool IsExcludedByContext(MeshNode node, string? context)
    {
        if (context == null) return false;
        if (meshConfiguration?.IsExcludedFromContext(node.NodeType, context) == true)
            return true;
        if (node.IsExcludedFromContext(context))
            return true;
        return false;
    }

    /// <summary>
    /// Checks whether a node should be excluded by the is:main filter.
    /// Excludes satellite nodes (MainNode != null and MainNode != Path).
    /// </summary>
    private static bool IsExcludedByIsMain(MeshNode node, ParsedQuery query)
    {
        if (query.IsMain != true) return false;
        return node.MainNode != node.Path;
    }

}
