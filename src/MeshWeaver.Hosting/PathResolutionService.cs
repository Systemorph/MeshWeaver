using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting;

/// <summary>
/// Resolves URL paths to hub addresses by delegating to
/// <see cref="IMeshQueryCore.Query{T}"/>. The query expresses
/// <i>"every path that is a prefix of the requested path"</i> via the
/// canonical idiom (see <c>Doc/DataMesh/QuerySyntax.md</c> → "Path
/// Resolution"):
///
/// <code>path:{a|b|c} sort:length(path)-desc limit:1</code>
///
/// where <c>a|b|c</c> is the requested path plus each ancestor. The
/// multi-value <c>path:</c> parses to <c>WHERE path IN (...)</c> on backends
/// that push it down; <see cref="Observable.Scan{TSource, TAccumulate}(IObservable{TSource}, TAccumulate, Func{TAccumulate, TSource, TAccumulate})"/> over the change stream
/// maintains a path-keyed set so deletions of the current top fall back to
/// the next-deepest ancestor without re-querying.
///
/// <para><b>Backend behaviour</b>:
/// <list type="bullet">
///   <item><b>Postgres</b> — one indexed lookup per partition, server-side
///     sort + limit.</item>
///   <item><b>InMemory / FileSystem</b> — exact-path probes via
///     <c>StorageAdapterMeshQueryProvider</c>. FileSystem reads honour the
///     directory + <c>index.md</c> convention.</item>
///   <item><b>Static providers</b> (built-in roles, agents,
///     <c>AddMeshNodes</c> seed) — in-memory <c>StartsWith</c> filter.</item>
/// </list></para>
///
/// <para><b>Positive-only value cache per path.</b> Resolution runs per routed
/// message (<c>RoutingServiceBase.RouteMessage</c>) and per Blazor navigation, so
/// re-querying on every call was the dominant slide-switch latency.
/// <see cref="ResolveSegments"/> memoizes each SUCCESSFUL resolution — the
/// resolved <see cref="AddressResolution"/> VALUE, keyed by the joined segment
/// path — in a <see cref="ConcurrentDictionary{TKey,TValue}"/>. A warm entry is
/// returned as <c>Observable.Return(value)</c>, which emits SYNCHRONOUSLY on
/// Subscribe (the contract the Blazor layer relies on to skip progress UI).</para>
///
/// <para><b>Cache the RESULT, not the in-flight query.</b> An earlier design cached
/// the <c>Replay(1).AutoConnect(0)</c> observable itself and self-evicted only on
/// <c>onNext(null)</c> / <c>onError</c>. That amplified a transient into a permanent
/// hang: if the in-flight resolution query never emitted its Initial snapshot (the
/// known subscribe-handshake "dropped Full" race, worse under bulk load), the cached
/// observable NEVER emitted, errored, or completed — so the self-eviction never fired
/// and every later resolution of that path replayed the same dead observable forever.
/// A one-call, self-healing race became a permanent per-path stall (repro:
/// <c>PathResolutionCacheTest.HungFirstQuery_DoesNotPoisonCache</c> — a downstream
/// <c>mesh.Query(...).Take(1)</c> with no timeout, e.g. AI Export's subtree snapshot,
/// then hangs its whole operation). Caching only the resolved VALUE fixes this at the
/// root: a hung / errored / null resolution stores NOTHING, so it can never be served
/// from cache — it can only ever stall its own caller, which recovers via that
/// caller's existing timeout/retry exactly as before the cache existed. Concurrent
/// first-callers for one path each run their own query (no in-flight sharing); that
/// is a negligible cost — misses for the same path are rare — bought back by never
/// being able to pin a non-terminating query.</para>
///
/// <para><b>Why positive-only</b>: a NULL resolution is NEVER stored. The previous
/// <c>Replay(1).RefCount()</c> cache here was removed because caching a null (the
/// query snapshot racing change-feed propagation right after CreateNode) pinned a
/// permanent 404 (repro: <c>PathResolutionCacheTest.NullResolution_IsNotCached</c>).
/// Only a non-null resolution is added to the map, so negatives are never served.</para>
///
/// <para>🚨 <b>Positive-only is not enough on its own</b> — two ways a non-null answer is
/// still a negative in disguise, both of which pinned a path PERMANENTLY:
/// <list type="bullet">
///   <item><b>A fill that lands after its own invalidation.</b> The query is a live
///     round-trip; a write during it invalidates a cache entry that does not exist yet, so
///     the sweep finds nothing and the pre-write answer is stored afterwards — and no later
///     event removes it. A resolution therefore CLAIMS its key before querying
///     (<see cref="_pendingFills"/>) and commits only if the claim survived.</item>
///   <item><b>A fabricated bare-partition-root placeholder.</b>
///     <see cref="SynthesizePartitionRoot"/> invents a NodeType-less node so a bare
///     partition path can still answer Ping. It is applied OUTSIDE the cache and never
///     stored; caching it silently binds the partition root's hub to the mesh default
///     configuration for the life of the process.</item>
/// </list>
/// Repros: <c>PathResolutionCachePoisonTest</c>.</para>
///
/// <para><b>Invalidation</b>: the constructor subscribes the optional
/// <see cref="IMeshInvalidationFeed"/> (the same post-commit invalidation
/// <c>MeshNodeStreamCache</c> uses). A <see cref="MeshChangeEvent"/> with path
/// <c>P</c> sweeps every entry whose key equals <c>P</c> or starts with
/// <c>P + "/"</c> — but what the sweep DOES depends on the kind, because the cache
/// serves two freshness contracts (see <see cref="CachedResolution"/>):
/// <list type="bullet">
///   <item><b>Created/Deleted</b> REMOVE matching entries and drop matching in-flight
///     fill claims — these are the only events that can change a path's resolution
///     SHAPE (Created(P) can deepen resolutions of P and its descendants; Deleted(P)
///     invalidates anything resolving to or under P).</item>
///   <item><b>Updated</b> only STALE-MARKS matching entries (and in-flight claims):
///     an in-place write cannot move a node, so the route shape stays valid and
///     <see cref="ResolveRoute"/> keeps serving from cache, while the cached NODE
///     snapshot is dropped and node-reading callers (<see cref="ResolvePath"/>)
///     re-query. Removing on Updated was the issue #1172 routing/compile feedback
///     loop: every activity-log write invalidated the entry the next routed message
///     to that activity needed, so the silo router paid a storage query per message
///     during the boot NodeType bake and saturated its in-flight window.</item>
/// </list>
/// Iterating the whole dictionary per event is fine — events are rare
/// relative to resolutions. When no <see cref="IMeshInvalidationFeed"/> is registered
/// (minimal test fixtures) the service does not cache at all and behaves exactly
/// like the uncached implementation.</para>
/// </summary>
internal class PathResolutionService : IPathResolver, IDisposable
{
    private readonly IMessageHub _hub;
    private readonly IMeshQueryCore _queryCore;
    private readonly AccessService? _accessService;
    private readonly ILogger<PathResolutionService>? _logger;
    private readonly IReadOnlyList<IPartitionStorageProvider> _writablePartitionProviders;
    private readonly bool _hasWritablePartitionProvider;

    /// <summary>
    /// One cached resolution. <see cref="NodeStale"/> tracks the TWO freshness contracts the
    /// cache serves: the route SHAPE (<see cref="AddressResolution.Prefix"/>/<c>Remainder</c>)
    /// is invariant under in-place <c>Updated</c> writes, so a stale-marked entry still answers
    /// <see cref="ResolveRoute"/>; the NODE snapshot is not, so <see cref="ResolvePath"/>
    /// treats the same entry as a miss and re-queries. A stale entry carries
    /// <c>Resolution.Node == null</c> — keeping the superseded node (with its whole Content)
    /// pinned for a route-only answer would grow process memory with every hot-written path.
    /// </summary>
    private sealed record CachedResolution(AddressResolution Resolution, bool NodeStale);

    /// <summary>
    /// Positive-only value cache: joined segment path → the resolved
    /// <see cref="CachedResolution"/> (never null). Non-null ONLY when an
    /// <see cref="IMeshInvalidationFeed"/> is registered — without the invalidation
    /// signal, caching would serve stale routes forever, so the service then
    /// resolves uncached (exactly the pre-cache behaviour). Storing the VALUE (not
    /// the in-flight observable) means a hung / errored / null resolution caches
    /// nothing and so can never poison the path — see the class doc.
    /// </summary>
    private readonly ConcurrentDictionary<string, CachedResolution>? _resolutionCache;

    /// <summary>
    /// One in-flight fill claim. Reference identity IS the claim (see
    /// <see cref="ClaimStillHeld"/>); <see cref="NodeStale"/> is flipped by an <c>Updated</c>
    /// event landing while the fill's query is open — the fill still commits (its route SHAPE
    /// is valid), but marked stale so node-reading callers re-query. Without the flag,
    /// dropping the claim on every Updated meant a hot-WRITTEN path could NEVER commit a
    /// cache entry at all: writes interleaved every fill, and every routed message paid a
    /// fresh storage query — the issue #1172 routing/compile feedback loop.
    /// </summary>
    private sealed class PendingFill
    {
        /// <summary>Set by <see cref="OnMeshChange"/> when an Updated event affects this fill's key mid-query.</summary>
        public volatile bool NodeStale;
    }

    /// <summary>
    /// In-flight fill claims: joined segment path → the claim stamped when its
    /// resolution query started. <see cref="OnMeshChange"/> drops matching claims on
    /// <c>Created</c>/<c>Deleted</c> (an answer computed from a PRE-change snapshot can no
    /// longer be committed after the invalidation swept an entry that did not exist yet) and
    /// stale-marks them on <c>Updated</c>. Bounded by the number of CONCURRENT resolutions
    /// (entries are removed in the resolution's <c>Finally</c>), never by the number of
    /// paths. Non-null exactly when <see cref="_resolutionCache"/> is.
    /// </summary>
    private readonly ConcurrentDictionary<string, PendingFill>? _pendingFills;

    /// <summary>Change-feed invalidation subscription; disposed with the singleton.</summary>
    private readonly IDisposable? _changeFeedSubscription;

    /// <summary>Change-feed GAP subscription (Plugins#3000); disposed with the singleton.</summary>
    private readonly IDisposable? _changeFeedGapSubscription;

    public PathResolutionService(
        IMessageHub hub,
        IMeshQueryCore queryCore,
        IEnumerable<IPartitionStorageProvider> partitionProviders,
        ILogger<PathResolutionService>? logger = null)
    {
        _hub = hub;
        _queryCore = queryCore;
        _accessService = hub.ServiceProvider.GetService<AccessService>();
        _logger = logger;
        // Optional service (same pattern as MeshNodeStreamCache): minimal test
        // fixtures without the feed registration get NO cache — never a cache
        // without its invalidation signal.
        var invalidationFeed = hub.ServiceProvider.GetService<IMeshInvalidationFeed>();
        var legacyFeed = invalidationFeed is null
            ? hub.ServiceProvider.GetService<IMeshChangeFeed>()
            : null;
        if (invalidationFeed is not null || legacyFeed is not null)
        {
            _resolutionCache = new ConcurrentDictionary<string, CachedResolution>(StringComparer.Ordinal);
            _pendingFills = new ConcurrentDictionary<string, PendingFill>(StringComparer.Ordinal);
            _changeFeedSubscription = invalidationFeed is not null
                ? invalidationFeed.Subscribe(OnMeshChange)
                : legacyFeed!.Subscribe(OnMeshChange);
            // 🚨 The cache is retracted ONLY by the feed, so a hole in the feed is a hole in the
            // retraction: a Deleted/Created committed by another process while this replica's
            // cross-process channel was down would otherwise keep routing to a node that is gone
            // (or keep the stale shape of a moved one) for the life of the process. A gap names
            // no path, so every entry is suspect — drop them all and let the next resolution
            // re-ask the store (Plugins#3000).
            _changeFeedGapSubscription = invalidationFeed?.Gaps.Subscribe(OnChangeFeedGap);
        }
        // Gates the partition-root MeshNode synthesis below — we only fall back
        // to a placeholder when at least one writable provider could plausibly
        // own the partition (otherwise we'd activate grains for genuinely
        // bogus paths). In tests + monolith this is typically the wildcard
        // InMemoryPartitionStorageProvider; in prod it's the Postgres per-user
        // schema provider. Read-only seed providers (EmbeddedResource,
        // StaticNode) don't count — they can't accept new partitions, and they
        // answer PartitionExists with the indeterminate default (null), which
        // would dilute the confirmed-absent vote below. Keep only the writable
        // set so the existence probe reflects the providers that could own it.
        _writablePartitionProviders = partitionProviders.Where(p => !p.IsReadOnly).ToList();
        _hasWritablePartitionProvider = _writablePartitionProviders.Count > 0;
    }

    public IObservable<AddressResolution?> ResolvePath(string path)
        => Resolve(path, forNavigation: false, routeShapeOnly: false);

    /// <summary>
    /// Route-shape resolution (see <see cref="IPathResolver.ResolveRoute"/>): serves cached
    /// entries even when their NODE snapshot is stale, because an in-place Updated write
    /// cannot change any path's Prefix/Remainder. This is the silo router's per-message
    /// lookup — it must stay a dictionary hit for hot-written paths (issue #1172).
    /// </summary>
    public IObservable<AddressResolution?> ResolveRoute(string path)
        => Resolve(path, forNavigation: false, routeShapeOnly: true);

    public IObservable<AddressResolution?> ResolveNavigationPath(string path)
        => Resolve(path, forNavigation: true, routeShapeOnly: false);

    /// <summary>
    /// Shared resolution core. <paramref name="forNavigation"/> gates the legacy
    /// <c>/User/{id}</c> home rewrite: it fires ONLY for GUI navigation
    /// (<see cref="ResolveNavigationPath"/>), never for the shared
    /// <see cref="ResolvePath"/> that message routing (<c>RoutingServiceBase.RouteMessage</c>)
    /// and node reads (<c>GetMeshNodeStream</c>) go through. A genuine read/route of
    /// <c>User/{id}</c> must stay UNMODIFIED — it resolves to the bare <c>User</c> catalog
    /// node with a non-empty remainder (→ NotFound), which is what preserves the
    /// "no legacy User mirror" onboarding invariant
    /// (<c>UserOnboardingServiceTests.CreateUser_WritesPartitionRootOnly_NoUserMirror</c>).
    /// </summary>
    private IObservable<AddressResolution?> Resolve(string path, bool forNavigation, bool routeShapeOnly)
    {
        if (string.IsNullOrEmpty(path))
            return Observable.Return<AddressResolution?>(null);

        var normalized = path.TrimStart('/');
        if (string.IsNullOrEmpty(normalized))
            return Observable.Return<AddressResolution?>(null);

        var resolved = ResolveSegments(normalized.Split('/'), routeShapeOnly);
        if (forNavigation)
            resolved = resolved
                .SelectMany(RewriteLegacyUserHome)
                .SelectMany(r => RewriteTypeNodeShadow(r, routeShapeOnly))
                // Moved-node redirects are NAVIGATION-ONLY, for the same reason the legacy-home
                // rewrite above is: a route or a read that silently answers with a DIFFERENT node
                // than the caller named corrupts callers downstream (the "NO FALLBACK" banner in
                // RoutingServiceBase.RouteMessage). Browsing is the one surface where landing on
                // the new location is what the user meant.
                .SelectMany(r => FollowRedirects(r, normalized));
        return resolved.DistinctUntilChanged(AddressResolutionEquality.Instance);
    }

    /// <summary>
    /// Follows a <c>Redirect</c> declaration (<see cref="NodeRedirect"/>) left behind at a retired
    /// path, and keeps following while the new location is itself a redirect. Subtree-applying: the
    /// unmatched <see cref="AddressResolution.Remainder"/> rides along, so one declaration at
    /// <c>Old</c> moves <c>Old/A/B</c> to <c>New/A/B</c>.
    ///
    /// <para><b>Termination is proven two ways, not one.</b> A visited-set catches every cycle
    /// (A → B → A, the A → A self-redirect, and the A → A/child descent that would otherwise
    /// re-enter the same declaration forever); <see cref="NodeRedirectRules.MaxHops"/> bounds the
    /// acyclic-but-long chain, which the visited-set alone would happily walk. Both are needed —
    /// each is the other's backstop, and each hop costs a live resolution query, so an unbounded
    /// walk on a hub-reachable path is exactly the shape that wedges a hub.</para>
    ///
    /// <para><b>A stopped chain is loud, not silent.</b> A loop / cap overrun / missing target logs
    /// at Error (naming the full chain) AND returns the redirect node's own resolution tagged with
    /// <see cref="AddressResolution.RedirectDiagnostic"/> — so the viewer lands on a page that names
    /// the intended destination, and both the GUI and the tests can read the reason as a value.</para>
    ///
    /// <para>🚨 <b>Not an access-control surface.</b> This rewrites a PATH and nothing else. The
    /// caller then resolves, gates and reads the target exactly as if the viewer had typed the target
    /// URL — the anonymous gate in <c>NavigationService.ProcessResolvedPath</c> and the content
    /// stream's RLS both run on the FINAL path, for the CALLING user. A redirect therefore cannot
    /// widen what anyone can see; it can only change which path they are denied on.</para>
    ///
    /// <para>100% reactive: recursion is <c>Observable.Defer</c> + <c>SelectMany</c>, never a loop
    /// with an await (see <c>Doc/Architecture/AsynchronousCalls.md</c>).</para>
    /// </summary>
    private IObservable<AddressResolution?> FollowRedirects(
        AddressResolution? resolution,
        string requestedPath,
        ImmutableHashSet<string>? visited = null,
        int hop = 0)
    {
        // Nothing resolved, or what resolved is not a redirect declaration → literal answer.
        if (resolution?.Node is null
            || !string.Equals(resolution.Node.NodeType, NodeRedirectRules.NodeTypeName, StringComparison.Ordinal))
            return Observable.Return(resolution);

        // 🚨 ContentAs, never `is NodeRedirect`: the node crosses a hub boundary to get here, so an
        // unresolved $type degrades it to a raw JsonElement and a soft-cast would silently read the
        // declaration as absent — the redirect would just stop working, with nothing to grep.
        var redirect = resolution.Node.ContentAs<NodeRedirect>(_hub.JsonSerializerOptions, _logger);
        var next = NodeRedirectRules.Rewrite(redirect, resolution.Remainder);
        if (next is null)
        {
            // The declaration does not apply here (no target, or an Exact declaration reached by a
            // deep link). Not an error: the caller keeps the literal resolution and the redirect
            // node's own view names the destination.
            if (redirect is not null && NodeRedirectRules.Normalize(redirect.TargetPath).Length == 0)
                return Observable.Return<AddressResolution?>(
                    resolution with { RedirectDiagnostic = RedirectDiagnostic.TargetMissing });
            return Observable.Return(resolution);
        }

        var seen = (visited ?? ImmutableHashSet<string>.Empty)
            .Add(NodeRedirectRules.Normalize(requestedPath))
            .Add(NodeRedirectRules.Normalize(resolution.Prefix));

        if (NodeRedirectRules.IsCycle(seen, next))
        {
            _logger?.LogError(
                "Redirect cycle at '{Redirect}': following it would re-enter '{Next}', already visited on this chain [{Chain}]. "
                + "Serving the redirect node itself. Fix the declaration — a Redirect node must not point back into its own chain.",
                resolution.Prefix, next, string.Join(" → ", seen));
            return Observable.Return<AddressResolution?>(
                resolution with { RedirectDiagnostic = RedirectDiagnostic.Loop });
        }

        if (hop + 1 >= NodeRedirectRules.MaxHops)
        {
            _logger?.LogError(
                "Redirect chain from '{Requested}' exceeded the {MaxHops}-hop cap at '{Redirect}' → '{Next}' [{Chain}]. "
                + "Serving the redirect node itself. Collapse the chain — point the first declaration at the final target.",
                requestedPath, NodeRedirectRules.MaxHops, resolution.Prefix, next, string.Join(" → ", seen));
            return Observable.Return<AddressResolution?>(
                resolution with { RedirectDiagnostic = RedirectDiagnostic.DepthExceeded });
        }

        return Observable.Defer(() => ResolveSegments(next.Split('/'), routeShapeOnly: false))
            .SelectMany(target =>
            {
                if (target is null)
                {
                    _logger?.LogError(
                        "Redirect at '{Redirect}' points at '{Next}', which does not resolve to any node. "
                        + "Serving the redirect node itself so the viewer at least sees where it was meant to go.",
                        resolution.Prefix, next);
                    return Observable.Return<AddressResolution?>(
                        resolution with { RedirectDiagnostic = RedirectDiagnostic.TargetMissing });
                }

                return FollowRedirects(target, next, seen, hop + 1)
                    .Select(final => final is null
                        ? null
                        // Keep the ORIGINAL requested path across every hop: the GUI needs
                        // "you asked for X" to rewrite the URL and tell the viewer, and an
                        // intermediate hop is an implementation detail nobody typed.
                        : final.RedirectDiagnostic is not null
                            ? final
                            : final with { RedirectedFrom = requestedPath });
            });
    }

    /// <summary>
    /// Rewrites the LEGACY <c>/User/{id}[/area]</c> URL shape onto the user's own
    /// ROOT partition. Pre-v10 user content lived under a shared <c>User/</c>
    /// namespace; post-v10 every user OWNS a root partition at <c>{id}</c> (see
    /// <see cref="UserNodeType.CreateMeshNode"/> — <c>RestrictedToNamespaces=[""]</c>,
    /// <c>OwnsPartition</c>). The built-in <c>User</c> NodeType node still exists at
    /// path <c>"User"</c>, so a legacy <c>/User/{id}</c> URL prefix-matches THAT catalog
    /// node (Prefix="User", Remainder="{id}[/area]") — nothing deeper under <c>User/</c>
    /// exists. Consumed as-is that yields hub=<c>User</c>, area=<c>{id}</c> ("No renderer
    /// is registered for area '{id}' on hub 'User'"). Strip the <c>User/</c> prefix and
    /// re-resolve against the user's own partition so the home area renders on the right
    /// hub. Bare <c>{id}</c> is the canonical form and already resolves — this makes the
    /// legacy prefixed URL (still emitted by the portal) and any stale bookmark match it.
    /// <para><b>NAVIGATION ONLY.</b> Called exclusively from <see cref="ResolveNavigationPath"/>
    /// (the GUI URL→area path), never from the shared <see cref="ResolvePath"/> that
    /// message routing + node reads use — so a read/route of <c>User/{id}</c> sees the
    /// UNMODIFIED resolution. The re-resolution below runs through the raw
    /// <see cref="ResolveSegments"/> (NOT <see cref="ResolveNavigationPath"/>), so the
    /// rewrite is applied at most once and cannot loop.</para>
    /// <para>Only fires when the SOLE match is the bare <c>User</c> catalog node: a real
    /// node under <c>User/</c> (transitional data, or a NodeType child) matches deeper,
    /// so Prefix != "User" and this is a no-op — that data still resolves by its own path.</para>
    /// </summary>
    /// <summary>
    /// Un-shadows an AREA URL that a same-named <b>NodeType definition node</b> swallowed. A module's
    /// type node may legitimately live at <c>{parent}/{Name}</c> while the PARENT node renders an
    /// area of the same name at <c>/{parent}/{Name}[/…]</c> — the Store's catalog type node sits at
    /// <c>Store/Catalog</c>, the Store node's <c>Catalog</c> area at <c>/Store/Catalog/…</c>. The
    /// longer prefix match won, so <c>/Store/Catalog/Catalog?category=…</c> resolved onto the TYPE
    /// node's hub with remainder <c>Catalog?…</c>, where the framework's type-catalog area answered
    /// "Collection ?category=… is not mapped" — on Blazor and every remote shell alike (they share
    /// this resolver). When navigation lands on a type-definition node WITH a remainder, re-resolve
    /// the parent and give it the full remainder back, so the area renders on the node that owns it.
    /// <para><b>NAVIGATION ONLY</b> (same rule as <see cref="RewriteLegacyUserHome"/>): routing and
    /// reads of <c>{parent}/{Name}</c> stay literal. Navigating exactly TO the definition node
    /// (empty remainder) is untouched, so the type node's own pages keep working. If the parent does
    /// not resolve, the original resolution stands — never a null where something matched.</para>
    /// <para>The predicate is deliberately the narrow definition-node marker
    /// (<c>NodeType == "NodeType"</c>): dynamic type definitions all carry it, including the live
    /// Store case. Once the content-visibility classification lands (#2137 —
    /// <c>MeshNode.ExcludeFromContext</c> / <c>MeshContexts.Content</c> + the config-node
    /// registration set), widen to "registration OR declared non-content", minding its per-TYPE
    /// semantics (marking a definition classifies its instances too).</para>
    /// </summary>
    private IObservable<AddressResolution?> RewriteTypeNodeShadow(
        AddressResolution? resolution, bool routeShapeOnly)
    {
        if (resolution is null
            || string.IsNullOrEmpty(resolution.Remainder)
            || !string.Equals(resolution.Node?.NodeType, "NodeType", StringComparison.Ordinal)
            || !resolution.Prefix.Contains('/')
            || NamesTypeNodeOwnArea(resolution.Remainder))
            return Observable.Return(resolution);
        var lastSlash = resolution.Prefix.LastIndexOf('/');
        var parent = resolution.Prefix[..lastSlash];
        var shadowed = resolution.Prefix[(lastSlash + 1)..];
        return ResolveSegments(parent.Split('/'), routeShapeOnly)
            .Select(parentResolution => parentResolution is null || !string.IsNullOrEmpty(parentResolution.Remainder)
                ? resolution
                : parentResolution with { Remainder = $"{shadowed}/{resolution.Remainder}" });
    }

    /// <summary>
    /// True when <paramref name="remainder"/> addresses one of the type node's OWN areas
    /// (<see cref="MeshWeaver.Graph.NodeTypeLayoutAreas.OwnAreas"/>), in any URL form the area parser reads
    /// (<c>$Model</c>, <c>model/…</c>, <c>area/Configuration</c>, a trailing query). Such a URL is a
    /// visit to the type's page, never a shadowed parent area — re-parenting it made the NodeType
    /// side menu's links 404 (MeshWeaver#9415). Pure.
    /// </summary>
    internal static bool NamesTypeNodeOwnArea(string? remainder)
    {
        var (area, _) = MeshWeaver.Markdown.LayoutAreaMarkdownParser.ParseAreaAndId(remainder);
        return area is not null && MeshWeaver.Graph.NodeTypeLayoutAreas.OwnAreas.Contains(area);
    }

    private IObservable<AddressResolution?> RewriteLegacyUserHome(AddressResolution? resolution)
        => resolution is not null
            && string.Equals(resolution.Prefix, UserNodeType.NodeType, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(resolution.Remainder)
            ? ResolveSegments(resolution.Remainder.Split('/'), routeShapeOnly: false)
            : Observable.Return(resolution);

    /// <summary>
    /// Cache-fronted resolution. A warm entry returns the cached
    /// <see cref="AddressResolution"/> VALUE via <c>Observable.Return</c> (emits
    /// synchronously on Subscribe — the Blazor skip-progress contract). A miss runs
    /// <see cref="ResolveSegmentsCore"/> and stores ONLY a non-null result, so a
    /// null / errored / never-emitting query caches nothing and can never poison the
    /// path (see the class doc). Without a registered <see cref="IMeshInvalidationFeed"/>
    /// there is no cache and every call queries.
    ///
    /// <para>🚨 The <see cref="SynthesizePartitionRoot"/> fallback is appended HERE, past
    /// the cache write, so a fabricated bare-partition-root placeholder is never stored —
    /// see that method for why pinning it is a permanent, silent mis-binding of the
    /// partition root's hub.</para>
    /// </summary>
    private IObservable<AddressResolution?> ResolveSegments(string[] segments, bool routeShapeOnly)
    {
        if (_resolutionCache is null || _pendingFills is null)
            return ResolveSegmentsCore(segments)
                .SelectMany(resolution => resolution is not null
                    ? Observable.Return<AddressResolution?>(resolution)
                    : SynthesizePartitionRoot(segments));

        var key = string.Join("/", segments);
        // A stale-marked entry still has a VALID route shape (Updated cannot move a node),
        // so a route-shape caller is served from cache — this is what keeps the silo router
        // off the storage backend for hot-written paths (issue #1172). A node-reading caller
        // treats the same entry as a miss and re-queries below; its fresh commit replaces
        // the stale entry for everyone.
        //
        // 🚨 …EXCEPT an entry with a REMAINDER, for a route-shape caller (#6045). The router
        // answers any remainder with a terminal NotFound ("Closest ancestor is …"), so for it an
        // ancestor-plus-remainder entry IS a cached negative — exactly what "positive-only"
        // exists to forbid. Only the Created event retracts it, and on another replica that
        // event arrives only when the cross-process relay (PostgreSQL LISTEN) delivers it: a
        // route resolved there BEFORE a create (a pre-create probe, a heartbeat, any message)
        // kept answering NotFound for a node whose create had been acknowledged. So the router
        // re-asks the store for such a path, and the fresh answer replaces the entry. Cost: one
        // query per route that is about to be refused — the uncached behaviour, and only on the
        // NotFound path; a node that exists is still a dictionary hit. Node-reading callers keep
        // the entry: for them a remainder is a legitimate shape (a layout-area path).
        if (_resolutionCache.TryGetValue(key, out var cached)
            && (routeShapeOnly || !cached.NodeStale)
            && !(routeShapeOnly && !string.IsNullOrEmpty(cached.Resolution.Remainder)))
            return Observable.Return<AddressResolution?>(cached.Resolution);

        // 🚨 CLAIM the fill BEFORE the query runs. The query is a live round-trip that
        // can take milliseconds-to-seconds under load; a write landing WHILE it is in
        // flight invalidates an entry that does not exist yet, so the sweep in
        // OnMeshChange finds nothing and the answer computed from the PRE-write snapshot
        // is added AFTERWARDS — and nothing ever removes it again, because the write
        // that would have invalidated it has already happened. That fill-after-invalidate
        // race is how a freshly-created node answers "No node found" (or resolves to its
        // ancestor with a remainder) for the rest of the process.
        // Repro: PathResolutionCachePoisonTest.InvalidationDuringInFlightQuery_DoesNotPinThePreChangeAnswer.
        var claim = new PendingFill();
        _pendingFills[key] = claim;
        return ResolveSegmentsCore(segments)
            .Do(resolution =>
            {
                // Positive-only, value-cache: store ONLY a resolved result. A null
                // (absent path) is never cached — a concurrent CreateNode may still
                // be propagating — and a query that never emits or errors stores
                // nothing at all, so it can only stall its own caller, never the
                // whole path. The change feed invalidates positive entries on
                // Created/Deleted and stale-marks them on Updated.
                // 🚨 A FLOOR snapshot cannot reach here either: ResolveSegmentsCore
                // ERRORS on a frame naming SilentProviders unless the full requested
                // path already matched, and an error runs no Do. That is what keeps a
                // shallower prefix hit — computed while a provider was silent — from
                // being pinned as this path's resolution for the life of the process.
                if (resolution is null)
                    return;
                if (!ClaimStillHeld(key, claim))
                    return;
                // An Updated that landed mid-query makes the NODE snapshot stale but not
                // the route shape — commit stale-marked (Node dropped: a route-only answer
                // must not pin the superseded node's Content in memory).
                var stale = claim.NodeStale;
                var entry = new CachedResolution(
                    stale ? resolution with { Node = null } : resolution, stale);
                // Indexer, not TryAdd: a node-reading caller refreshing a stale-marked
                // entry must REPLACE it.
                _resolutionCache[key] = entry;
                // Re-check AFTER the add: an invalidation that ran between the check
                // above and the add would have swept an empty slot. Undoing here makes
                // the pair safe in BOTH interleavings — worst case the entry is dropped
                // twice and the next resolution re-queries.
                if (!ClaimStillHeld(key, claim))
                    _resolutionCache.TryRemove(key, out _);
                else if (!stale && claim.NodeStale)
                    // An Updated raced the commit itself: downgrade the just-written
                    // fresh entry so node-reading callers re-query.
                    _resolutionCache.TryUpdate(key,
                        new CachedResolution(resolution with { Node = null }, true), entry);
            })
            .Finally(() => _pendingFills.TryRemove(new KeyValuePair<string, PendingFill>(key, claim)))
            .SelectMany(resolution => resolution is not null
                ? Observable.Return<AddressResolution?>(resolution)
                : SynthesizePartitionRoot(segments));
    }

    /// <summary>
    /// True while this resolution's fill claim is still the live one for <paramref name="key"/>:
    /// no Created/Deleted invalidation for that key has run since the query started
    /// (<see cref="OnMeshChange"/> drops matching claims; Updated only stale-marks them).
    /// </summary>
    private bool ClaimStillHeld(string key, PendingFill claim) =>
        _pendingFills is not null
        && _pendingFills.TryGetValue(key, out var current)
        && ReferenceEquals(current, claim);

    /// <summary>
    /// Change-feed invalidation: any Created/Updated/Deleted event with path
    /// <c>P</c> removes every cached entry resolving to or under <c>P</c>
    /// (<c>key == P</c> or <c>key.StartsWith(P + "/")</c>). Created(P) can DEEPEN
    /// the resolution of P and of every descendant path (they previously resolved
    /// to a shallower ancestor); Deleted/Updated(P) staleness anything that
    /// resolved to or through P. Runs synchronously on the publisher's thread —
    /// pure dictionary ops, no I/O, no hub post. Full-dictionary iteration is
    /// deliberate: change events are rare relative to resolutions.
    ///
    /// <para>The SAME sweep is applied to the IN-FLIGHT fill claims: a resolution whose
    /// query started before this event computed its answer from a pre-change snapshot,
    /// so dropping its claim is what stops that answer from being cached once it lands.
    /// The pending map is bounded by the number of concurrent resolutions, not by the
    /// number of paths.</para>
    /// </summary>
    private void OnMeshChange(MeshChangeEvent change)
    {
        if (_resolutionCache is null || string.IsNullOrEmpty(change.Path))
            return;
        var path = change.Path;
        var childPrefix = path + "/";

        if (change.Kind == MeshChangeKind.Updated)
        {
            // 🚨 An in-place update cannot change ANY path's resolution SHAPE — the node
            // existed at that path before the write and still does (moves publish
            // Deleted(old)+Created(new), deletes publish Deleted). Only the cached NODE
            // snapshot goes stale. Stale-MARK instead of remove, claims first so a fill
            // committing between the two sweeps cannot land a fresh entry the entry-sweep
            // already passed: route-shape callers (the silo router's per-message lookup)
            // keep their warm entry, node-reading callers re-query. Removing here was the
            // issue #1172 amplifier: every activity-log write invalidated the very entry
            // the NEXT routed message to that activity needed, so during the boot NodeType
            // bake every route to a compile activity paid a fresh storage query while
            // holding a RoutingGrain in-flight slot — 64+ filled, the bake's own stream
            // waits timed out behind the saturated router, and the bake inflated ~10×.
            if (_pendingFills is not null)
                foreach (var (key, fill) in _pendingFills)
                    if (Affected(key))
                        fill.NodeStale = true;
            foreach (var (key, cached) in _resolutionCache)
                if (!cached.NodeStale && Affected(key))
                    _resolutionCache.TryUpdate(key,
                        new CachedResolution(cached.Resolution with { Node = null }, true), cached);
            return;
        }

        foreach (var key in _resolutionCache.Keys)
        {
            if (Affected(key))
                _resolutionCache.TryRemove(key, out _);
        }
        if (_pendingFills is null)
            return;
        foreach (var key in _pendingFills.Keys)
        {
            if (Affected(key))
                _pendingFills.TryRemove(key, out _);
        }

        bool Affected(string key) =>
            string.Equals(key, path, StringComparison.Ordinal)
            || key.StartsWith(childPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// A declared hole in the change feed (see <see cref="ChangeFeedGap"/>): every cached
    /// resolution and every in-flight fill claim may now describe a store that has moved on, and
    /// nothing will ever say which. Clears both — claims first, for the same reason
    /// <see cref="OnMeshChange"/> sweeps claims first: a fill committing between the two sweeps
    /// must not land an answer computed before the gap. Pure dictionary work on the publisher's
    /// thread; never throws back into the feed.
    /// </summary>
    internal void OnChangeFeedGap(ChangeFeedGap gap)
    {
        if (_resolutionCache is null)
            return;
        try
        {
            _pendingFills?.Clear();
            var dropped = _resolutionCache.Count;
            _resolutionCache.Clear();
            _logger?.LogInformation(
                "Path resolution: dropped {Count} cached resolutions after change-feed gap on '{Source}' "
                + "({LostAt:O} → {ResumedAt:O}); the next resolution of each path re-reads the store",
                dropped, gap.Source, gap.LostAt, gap.ResumedAt);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex,
                "Path resolution: clearing the cache after a change-feed gap on '{Source}' faulted",
                gap.Source);
        }
    }

    /// <summary>
    /// Disposes the change-feed subscriptions. The service is a mesh singleton
    /// (see <c>PersistenceExtensions.AddMeshCatalog</c>), so the DI container
    /// disposes it with the mesh.
    /// </summary>
    public void Dispose()
    {
        _changeFeedSubscription?.Dispose();
        _changeFeedGapSubscription?.Dispose();
    }

    /// <summary>
    /// The uncached resolution query (the body <see cref="ResolveSegments"/>
    /// memoizes). One live prefix query, first emission only — see the inline
    /// notes below.
    /// </summary>
    /// <summary>
    /// The prefix-set query a resolution issues — <c>path:("a/b/c" OR "a/b" OR "a")</c>, deepest
    /// first — or <c>null</c> when no prefix can be written as a query value.
    ///
    /// <para>Each prefix is QUOTED so segments containing SPACES survive the query parser: an
    /// unquoted value ends at the first whitespace (the parser's "space = AND" rule), which once
    /// truncated <c>AgenticPension/Data Analytics/…</c> to <c>AgenticPension/Data</c>. Quoting plus
    /// the parser's <c>(… OR …)</c> list keeps every prefix whole. The list, not <c>|</c>-alternation:
    /// a prefix with BOTH quote characters is written bare, and a bare value would swallow a following
    /// <c>|"next"</c>, while list values end at whitespace.</para>
    ///
    /// <para>🚨 <b>The quoting goes through <see cref="QueryParser.TryPathLiteral"/>, never a bare
    /// <c>"\"" + prefix + "\""</c></b> (#7754). A path is whatever a URL carried, and a URL can carry
    /// a double quote: a request for <c>/"_content/…/PortalLayoutBase.razor.js"</c> (a string literal
    /// lifted out of page source, quotes and all) reached the catch-all page and was wrapped into
    /// <c>path:""_content/…""|…|""_content"</c>. That text parses to NO path and no anchor, so the
    /// Postgres planner could not pin it and served it as a <c>UNION ALL</c> over every partition
    /// schema — one anonymous request, the whole-database lock shape. The literal switches to
    /// single quotes for a prefix that holds a double quote, so the query stays the anchored
    /// prefix set it was meant to be. A prefix holding BOTH quote characters has no quoted literal;
    /// it is written bare (<c>acme/a"b/c'd</c> — a bare value reads a quote inside it as data), so a
    /// node at that path still resolves to itself. Only a prefix NO value can hold (both quotes plus
    /// whitespace, query syntax, a leading quote, or an <c>OR</c> head) is left out — no query can name
    /// that node either — and when that leaves nothing the caller resolves to nothing without
    /// querying.</para>
    /// </summary>
    /// <param name="segments">The path's segments.</param>
    /// <returns>The query text, or <c>null</c> when no prefix is writable.</returns>
    internal static string? PrefixQuery(string[] segments)
    {
        var literals = Enumerable.Range(1, segments.Length)
            .Select(depth => string.Join("/", segments.Take(depth)))
            .Select(PrefixListLiteral)
            .OfType<string>()
            .Reverse()
            .ToList();
        return literals.Count == 0 ? null : $"path:({string.Join(" OR ", literals)})";
    }

    /// <summary>
    /// <paramref name="prefix"/> as one value of the prefix LIST, or <c>null</c> when no value can
    /// hold it. <see cref="QueryParser.TryPathLiteral"/> writes it (quoted, or bare when it carries
    /// both quote characters), and the value is kept only when it reads back as exactly the prefix
    /// INSIDE a list — a bare value whose head is the separator <c>OR</c> (<c>OR'x"y</c>) reads as
    /// the keyword plus a different, quoted value there.
    /// </summary>
    private static string? PrefixListLiteral(string prefix)
    {
        if (!QueryParser.TryPathLiteral(prefix, out var literal))
            return null;
        var parsed = new QueryParser().Parse($"path:({literal})");
        return parsed.Path == prefix && parsed.Paths is null && parsed.Filter is null
               && string.IsNullOrEmpty(parsed.TextSearch)
            ? literal
            : null;
    }

    private IObservable<AddressResolution?> ResolveSegmentsCore(string[] segments)
    {
        var prefixQuery = PrefixQuery(segments);
        if (prefixQuery is null)
        {
            _logger?.LogInformation(
                "PathResolution: no prefix of '{Path}' can be written as a query value (each carries "
                + "both quote characters plus whitespace, query syntax or a leading quote) — resolving it to nothing instead of issuing a query",
                string.Join("/", segments));
            return Observable.Return<AddressResolution?>(null);
        }
        // 🚨 Path resolution MUST bypass access control. Mapping a URL path to
        // an address is ROUTING, not data access. If the user lacks Read on the
        // target, they should see "Access denied" at content-load time (the
        // owning hub's RLS handles that), NOT "Page not found" (which suggests
        // the URL is wrong). Prod symptom 2026-05-21:
        //   /Systemorph/_Thread/add-a-user-as-admin-to-systemorp-c578
        // returns NotFound because the PG cross-schema query applies
        // BuildPerSchemaAccessClause; the user's portal hub posts the inbound
        // request with accessContext=(null) (Blazor → Orleans flow loses
        // identity); the access clause falls through to "user IN ('Anonymous',
        // 'Public') AND partition='systemorph'" — no row, query returns empty,
        // resolver emits NotFound.
        //
        // Bypass requires BOTH: UserId=System on the request AND an active
        // ImpersonateAsSystem() scope on the AsyncLocal Context. The PG
        // provider's GetEffectiveUserId checks both (defense-in-depth) —
        // setting UserId alone wouldn't be enough to bypass, so a malicious
        // caller can't construct a "system" query without also having
        // AccessService access. PathResolutionService is framework-internal,
        // so the trust boundary holds.
        var request = MeshQueryRequest.FromQuery(prefixQuery) with
        {
            UserId = WellKnownUsers.System,
            // Only a provider that may hold one of these prefixes can change the answer.
            ResolvesPath = string.Join("/", segments),
        };

        // RunAsSystem opens the ImpersonateAsSystem scope on Subscribe — so the query is ISSUED
        // as system-security, and any ExecutionContext the provider captures while subscribing
        // (an IIoPool hop, a scheduled continuation) carries that identity forward as an
        // immutable snapshot — and closes it again on the way out of that same Subscribe.
        //
        // 🚨 Never Observable.Using here (#1790). This is the hot path of EVERY page load, called
        // from the caller's own thread; Observable.Using would leave `system-security` latched on
        // it (the query terminates on a storage/pool thread, which is where it would dispose) and
        // hand that thread the caller's "previous" identity. A resolver on the render path must
        // hand back the thread exactly as it found it.
        //
        // Routing is a SIMPLE PATH LOOKUP — never a synced subscription.
        // We take only the FIRST emission (the Initial snapshot of which path
        // prefixes exist) and dispose. No fan-out, no ongoing watching, no
        // change deltas. If the resolver later needs to track new nodes, the
        // caller re-asks; the cache that wraps this method invalidates on
        // CreateNode/DeleteNode events.
        return _accessService.RunAsSystem(
            () => _queryCore.Query<MeshNode>(request, _hub.JsonSerializerOptions))
            .Where(change => change.ChangeType is QueryChangeType.Initial or QueryChangeType.Reset)
            .Take(1)
            .Select<QueryResultChange<MeshNode>, AddressResolution?>(change =>
            {
                var best = change.Items.OrderByDescending(n => n.Path.Length).FirstOrDefault();
                // 🚨 A frame naming SilentProviders is a FLOOR, not an answer — read that field
                // BEFORE deciding anything, because every verdict below is a statement about
                // which node is DEEPEST at this path, and a provider that did not answer cannot
                // be assumed to have had nothing deeper. See QueryResultChange.SilentProviders:
                // the fan-in counts a silent completion as an empty Initial *by contract* (the
                // alternative starved its all-providers gate and hung every consumer), so the
                // frame it hands us says "nothing matched" with nothing behind it. Taken as an
                // answer that becomes, in order: a null here → the bare-partition-root synthesis
                // or a resolution of `null` → MessageHubGrain's "Either the node does not exist
                // or no query provider claims its partition" — the second clause manufactured out
                // of a frame whose whole content is "nobody said". Or worse, a SHALLOWER prefix
                // hit gets cached (ResolveSegments caches positive results) and the path answers
                // with its ancestor plus a remainder for the life of the process, which is the
                // #4557 durable-negative shape with a wrong route instead of a missing node.
                // Refuse instead: the read is INDETERMINATE and the caller is told by whom.
                // Repro: PathResolutionFloorIsNotAnAnswerTest.
                if (change.SilentProviders is { Count: > 0 } silent
                    && !PathsEqual(best?.Path, string.Join("/", segments)))
                    throw new InvalidOperationException(
                        $"Resolution of '{string.Join("/", segments)}' is INDETERMINATE: query "
                        + $"provider(s) [{string.Join(", ", silent)}] did not answer, so the "
                        + "snapshot is a FLOOR and a node deeper than "
                        + $"'{best?.Path ?? "(nothing)"}' may exist in what they hold. Refusing to "
                        + "answer from it — a resolution is a statement about which node is "
                        + "DEEPEST at this path, and this frame cannot support one. Fix the "
                        + "provider that went silent; its own contract is exactly one Initial per "
                        + "query.");
                if (best is null) return null;
                var matchedSegments = best.Path.Split('/').Length;
                return BuildResolution(best.Path, segments, matchedSegments, matchedNode: best);
            })
            // Query returns Observable.Empty when no provider matches.
            // Without DefaultIfEmpty the chain dies silently on completion and
            // RoutingServiceBase's .Take(1) waits forever. The null it emits is what
            // ResolveSegments turns into the bare-partition-root synthesis — which
            // runs AFTER this (and OUTSIDE the cache; see SynthesizePartitionRoot),
            // because when Query emits nothing the Select above never runs at all and
            // the only emission is this default.
            .DefaultIfEmpty();
    }

    /// <summary>
    /// The bare-partition-root fallback: when a SINGLE-segment path matches no node but
    /// there is at least one writable partition provider that could own it, fabricate a
    /// placeholder <see cref="MeshNode"/> so <c>MessageHubGrain.OnActivateAsync</c> has
    /// something to bind to. The grain then activates against
    /// <c>DefaultNodeHubConfiguration</c>; <c>PingRequest</c> and other default-hub
    /// operations route normally. Without it the routing grain emits NotFound and the
    /// user's home page hangs the full Orleans response budget — prod symptom: /rbuergi
    /// start screen blank, 30s "Response did not arrive on time".
    /// Repro: <c>PartitionRootActivationTest.BarePartitionPath_NoMeshNode_RespondsToPing</c>.
    ///
    /// <para>🚨 Synthesize a placeholder root ONLY for a partition that actually exists.
    /// A single-segment path that matches no node AND no provisioned partition — a
    /// mistyped/garbage URL like <c>markdown</c>, <c>code</c>, <c>search?q=…</c>,
    /// <c>login?returnurl=…</c> — must resolve to NotFound (a clean 404), NOT a synthetic
    /// root. The synthetic activated a grain that queried the never-provisioned
    /// <c>&lt;segment&gt;.mesh_nodes</c> schema → Npgsql 42P01, and the bogus segment
    /// leaked into a junk partition schema (prod log storm). Existence is a global OR
    /// across the WRITABLE providers: synthesize unless a provider that could own it
    /// definitively says it is absent (some <c>false</c>, none <c>true</c>).
    /// <c>true</c>/<c>null</c> (indeterminate, InMemory test, probe hiccup) still
    /// synthesize, so the real-partition home-page fast path (<c>/rbuergi</c>) is never
    /// regressed.</para>
    ///
    /// <para>🚨 <b>Never cached.</b> This is a FABRICATION, not an observed fact — the
    /// node carries no NodeType and no Content. Pinning it in the resolution cache is the
    /// same defect as pinning a <c>null</c> (a permanent 404), only harder to see: every
    /// later activation of that partition root then routes on a NodeType-less node, so
    /// <c>NodeTypeEnrichmentHelpers.EnrichWithNodeType</c> takes its silent
    /// <c>string.IsNullOrEmpty(nodeType)</c> branch and binds the mesh
    /// <c>DefaultNodeHubConfiguration</c> — the root serves ONLY the framework's default
    /// layout areas and none of its real NodeType's, with no log line and no self-heal,
    /// for the life of the process. That was the plugin gate's <c>Store/Catalog</c> RED
    /// ("No renderer is registered for area <c>Tests</c> on hub <c>Store</c>", listing
    /// exactly the framework defaults): the install provisions the <c>Store</c> partition
    /// BEFORE writing its root, so any routed touch inside that window fabricated the
    /// placeholder, and the fabrication outlived every later write.
    /// Repro: <c>PathResolutionCachePoisonTest.SynthesizedPartitionRoot_IsNotCached</c>.</para>
    ///
    /// <para>🚨 <b>Not caching it is necessary, not sufficient — and that is now covered.</b> The
    /// same symptom recurred on a build that already carried the no-cache fix (#1104) — plugin-gate
    /// run 31361446933, again listing EXACTLY this default set and not one area of the node's real
    /// type, which is the fingerprint to recognise it by — because a hub the fabrication had
    /// ALREADY activated stays pinned: <c>Mesh.GetHostedHub</c> is keyed by address, routing
    /// short-circuits on it for a hosted address, and the hub never re-reads its NodeType.
    /// <i>Not cached is not not-pinned.</i> Repairing resolution can only help the NEXT activation.
    /// The un-pin is the framework's job and lives in <c>NodeTypeRebindWatcher</c>: every
    /// activation watches the mesh change feed for its own path and recycles the hub the first time
    /// the node reports a different NodeType. So the two halves are: this method must not PIN a
    /// fabrication (here), and a hub bound to one must be able to LET GO of it (there).
    /// Issue #1077 carries the gate-side analysis that isolated the second half.</para>
    /// </summary>
    private IObservable<AddressResolution?> SynthesizePartitionRoot(string[] segments)
    {
        if (segments.Length != 1
            || string.IsNullOrEmpty(segments[0])
            || !_hasWritablePartitionProvider)
            return Observable.Return<AddressResolution?>(null);
        var partitionPath = segments[0];
        return PartitionConfirmedAbsent(partitionPath)
            .Select<bool, AddressResolution?>(confirmedAbsent =>
            {
                if (confirmedAbsent)
                    return null;
                // Greppable, because the consequence is invisible otherwise: whoever
                // routes on this resolution activates the partition root against the
                // mesh DEFAULT hub configuration (the node has no NodeType to bind).
                _logger?.LogDebug(
                    "PathResolution: no node at bare partition path '{Partition}' — synthesizing a "
                    + "placeholder root; its hub activates on the default configuration until the "
                    + "real root node is visible",
                    partitionPath);
                return BuildResolution(partitionPath, segments, matchedSegments: 1,
                    matchedNode: new MeshNode(partitionPath)
                    {
                        Name = partitionPath,
                        State = MeshNodeState.Active
                    });
            });
    }

    /// <summary>
    /// Reactive existence vote over the WRITABLE partition providers (the same set
    /// that gates synthesis). Mirrors <c>PartitionWriteGuardValidator</c>'s
    /// global-OR semantics but answers the synthesis question: a partition is
    /// CONFIRMED ABSENT only when at least one writable provider says <c>false</c>
    /// (it knows its store and the partition is not there) AND none says
    /// <c>true</c>. Indeterminate probes (<c>null</c>: a provider that can't answer,
    /// a 5s timeout, or an errored probe) never confirm absence — they fail OPEN to
    /// synthesis, so a probe hiccup can never turn a real partition's root into a 404.
    ///
    /// <para>The MEASUREMENT now lives in <see cref="PartitionExistenceProbe.Probe"/> — shared with
    /// the bake sweep, which asks the same providers for a different reason (#5073) — while the FOLD
    /// stays here, because it is deliberately NOT
    /// <see cref="PartitionExistenceProbe.ConfirmedAbsent"/>'s.</para>
    ///
    /// <para>🚨 <b>The difference is intentional and must not be "tidied up".</b> This fold accepts
    /// one <c>false</c> with no contradicting <c>true</c>; the strict fold requires EVERY provider to
    /// say <c>false</c>. The safe direction is opposite in the two cases: here a wrong "absent"
    /// merely SYNTHESIZES a placeholder root (harmless, and the alternative is a 404 on a real
    /// partition), whereas for a caller that will skip or refuse work a wrong "absent" means real
    /// data goes untouched. New callers want the strict one.</para>
    /// </summary>
    /// <param name="partition">The bare partition name being asked about.</param>
    private IObservable<bool> PartitionConfirmedAbsent(string partition) =>
        PartitionExistenceProbe.Probe(_writablePartitionProviders, partition, _logger)
            .Select(results => results.Any(r => r == false) && !results.Any(r => r == true));

    /// <summary>
    /// Whether a hit's path IS the path that was asked for — the one case in which a FLOOR
    /// snapshot still supports a resolution, because nothing a silent provider holds can be
    /// deeper than the full requested path. Case-insensitive, matching the fan-in's own path
    /// dedup (<c>MeshQuery.MergeProviderObservables</c> keys on
    /// <see cref="StringComparer.OrdinalIgnoreCase"/>).
    /// </summary>
    private static bool PathsEqual(string? candidate, string requested) =>
        !string.IsNullOrEmpty(candidate)
        && string.Equals(candidate, requested, StringComparison.OrdinalIgnoreCase);

    private static AddressResolution BuildResolution(
        string matchedPath, string[] requestedSegments, int matchedSegments, MeshNode? matchedNode)
    {
        var remainder = matchedSegments < requestedSegments.Length
            ? string.Join("/", requestedSegments.Skip(matchedSegments))
            : null;
        return new AddressResolution(matchedPath, remainder, matchedNode);
    }

    /// <summary>
    /// Resolution-equality for <see cref="Observable.DistinctUntilChanged{TSource, TKey}(IObservable{TSource}, Func{TSource, TKey}, IEqualityComparer{TKey})"/>.
    /// Path-shape (Prefix + Remainder) is the cache key; the Node is metadata
    /// that can change without altering the route.
    /// </summary>
    private sealed class AddressResolutionEquality : IEqualityComparer<AddressResolution?>
    {
        public static readonly AddressResolutionEquality Instance = new();
        public bool Equals(AddressResolution? x, AddressResolution? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            return string.Equals(x.Prefix, y.Prefix, StringComparison.Ordinal)
                && string.Equals(x.Remainder ?? "", y.Remainder ?? "", StringComparison.Ordinal);
        }
        public int GetHashCode(AddressResolution? obj) =>
            obj is null ? 0 : HashCode.Combine(obj.Prefix, obj.Remainder ?? "");
    }
}
