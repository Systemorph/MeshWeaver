using System.Runtime.CompilerServices;
using MeshWeaver.Mesh.Security;

namespace MeshWeaver.Mesh.Services;

/// <summary>
/// Query service for searching MeshNodes and partition objects.
/// Separated from IMeshStorage to allow swappable implementations
/// (InMemory, ElasticSearch, Cosmos with vector search, etc.)
/// This is the scoped wrapper that automatically injects JsonSerializerOptions from IMessageHub.
/// </summary>
public interface IMeshQuery
{
    /// <summary>
    /// Creates an observable query that monitors data sources for changes and emits updates.
    /// The first emission contains the full initial result set (ChangeType = Initial).
    /// Subsequent emissions contain incremental changes (Added, Updated, Removed).
    /// </summary>
    /// <typeparam name="T">The type of objects to query (typically MeshNode).</typeparam>
    /// <param name="request">Query request with filters, path, scope, and options.</param>
    /// <returns>An observable that emits query result changes.</returns>
    /// <example>
    /// <code>
    /// var subscription = meshQuery
    ///     .Query&lt;MeshNode&gt;(MeshQueryRequest.FromQuery("path:ACME nodeType:Story scope:descendants"))
    ///     .Subscribe(change =&gt;
    ///     {
    ///         Console.WriteLine($"Change: {change.ChangeType}, Items: {change.Items.Count}");
    ///     });
    /// // Later: dispose to stop watching
    /// subscription.Dispose();
    /// </code>
    /// </example>
    IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request);

    /// <summary>
    /// Selects a single property value from a node at the given path (single-emission
    /// observable). Efficient way to get one property without loading the full Content blob.
    /// </summary>
    /// <typeparam name="T">The expected property type.</typeparam>
    /// <param name="path">The node path.</param>
    /// <param name="property">The property name on MeshNode.</param>
    /// <returns>The property value, or default if node not found or property is null.</returns>
    IObservable<T?> Select<T>(string path, string property);
}

/// <summary>
/// Request parameters for mesh queries.
/// Most query parameters are expressed in the query string itself.
/// </summary>
public record MeshQueryRequest
{
    /// <summary>
    /// GitHub-style query string with all parameters.
    /// Examples:
    /// - "nodeType:Story" - filter by property
    /// - "path:Org/Project nodeType:Story scope:descendants" - scoped search
    /// - "status:Open laptop" - filter + text search
    /// - "sort:lastAccessedAt-desc limit:20" - with ordering and limit
    /// - "source:activity" - query activity records
    ///
    /// <para>Single-query convenience. When <see cref="Queries"/> is also set,
    /// it takes precedence and this property is ignored.</para>
    /// </summary>
    public string Query { get; init; } = "";

    /// <summary>
    /// Multi-query union: when set, the mesh query engine runs every query in
    /// this list and yields the path-keyed union of their result sets as a
    /// single combined snapshot (the same de-dup the per-result <c>Items</c>
    /// list applies to a single query). Set this when you want a single live
    /// snapshot whose membership is "matches query A OR matches query B OR ..."
    /// without managing N parallel subscriptions in user code.
    ///
    /// <para>Sort/limit/skip are applied to the unioned result set using the
    /// first query's parameters (the others contribute membership only).</para>
    /// </summary>
    public IReadOnlyList<string>? Queries { get; init; }

    /// <summary>
    /// All effective query strings — <see cref="Queries"/> when set, otherwise
    /// a one-element view over <see cref="Query"/>. Engines that union over
    /// multiple queries iterate this; single-query engines call <c>.First()</c>.
    /// </summary>
    public IReadOnlyList<string> EffectiveQueries =>
        Queries is { Count: > 0 } qs ? qs : new[] { Query };

    /// <summary>
    /// The viewer this read runs behind — results are filtered to the nodes that user can access.
    ///
    /// <para>🚨 <b>Leaving this null does NOT mean "unfiltered".</b> It means "work out who is
    /// asking", and when nothing can be worked out the read is evaluated as
    /// <see cref="Security.WellKnownUsers.Anonymous"/> — the narrowest viewer there is. For a read
    /// scoped to somebody's own space that returns NOTHING, and an empty result set is
    /// indistinguishable from "the record does not exist". That confusion is the single most
    /// repeated defect on this surface; the doc comment here used to claim the opposite, which is
    /// how it kept spreading.</para>
    ///
    /// <list type="bullet">
    ///   <item>a real user id → that viewer;</item>
    ///   <item><see cref="Security.WellKnownUsers.System"/> → infrastructure read, row-level
    ///     security bypassed;</item>
    ///   <item><c>""</c> (empty, not null) → explicitly the anonymous visitor;</item>
    ///   <item><c>null</c> → resolve from the caller's ambient access context, then fall back per
    ///     <see cref="IdentityFallback"/>.</item>
    /// </list>
    ///
    /// <para>Prefer the named helpers — <see cref="ForViewer"/>, <see cref="AsPublicListing"/>,
    /// <see cref="RequireViewer"/>, <see cref="AsSystem"/> — over setting this by hand.</para>
    /// </summary>
    public string? UserId { get; init; }

    /// <summary>
    /// What this read means when <see cref="UserId"/> is unset and no ambient identity can be
    /// recovered. Defaults to <see cref="QueryIdentityFallback.Anonymous"/>, which preserves the
    /// historical behaviour but no longer does it silently.
    ///
    /// <para>Say <see cref="QueryIdentityFallback.PublicListing"/> for a genuine mesh-wide public
    /// catalog and <see cref="QueryIdentityFallback.Fail"/> for a read whose empty result would be
    /// reported to a human as absence.</para>
    /// </summary>
    public QueryIdentityFallback IdentityFallback { get; init; } = QueryIdentityFallback.Anonymous;

    /// <summary>
    /// Runs this read as <paramref name="userId"/>. The explicit, always-correct form: it does not
    /// depend on the caller's ambient context surviving whatever scheduler, pool or change-feed hop
    /// lies between the call and the storage provider.
    /// </summary>
    /// <param name="userId">The viewer to evaluate access for.</param>
    /// <returns>A copy of this request stamped with that viewer.</returns>
    public MeshQueryRequest ForViewer(string userId) => this with { UserId = userId };

    /// <summary>
    /// Declares this read a mesh-wide PUBLIC listing: <see cref="Security.WellKnownUsers.Anonymous"/>
    /// is the intended viewer, not a fallback. Silences the unresolved-viewer diagnostic because
    /// there is nothing to diagnose.
    ///
    /// <para>🚨 Correct for a catalog of published content, where stamping the visitor would fold
    /// their own private copies in as duplicates. Wrong — and the diagnostic exists to catch
    /// exactly this — for anything that is supposed to show the caller THEIR content.</para>
    /// </summary>
    /// <returns>A copy of this request marked as a public listing.</returns>
    public MeshQueryRequest AsPublicListing()
        => this with { IdentityFallback = QueryIdentityFallback.PublicListing };

    /// <summary>
    /// Declares that this read is meaningless without a real viewer: if none can be resolved it
    /// throws <see cref="QueryIdentityUnresolvedException"/> instead of quietly answering with the
    /// Anonymous view.
    ///
    /// <para>Use it wherever an empty result would be shown to a human as "you have nothing here" —
    /// a user's own copies, drafts, history, installed items. A thrown exception is diagnosable;
    /// an empty list is not.</para>
    /// </summary>
    /// <returns>A copy of this request that fails closed on an unresolved viewer.</returns>
    public MeshQueryRequest RequireViewer()
        => this with { IdentityFallback = QueryIdentityFallback.Fail };

    /// <summary>
    /// Runs this read as the infrastructure identity, bypassing row-level security. For framework
    /// plumbing that must not be filtered (security-element loads, seeds, compile activities) —
    /// never for application code serving a user.
    /// </summary>
    /// <returns>A copy of this request stamped with the System identity.</returns>
    public MeshQueryRequest AsSystem() => this with { UserId = WellKnownUsers.System };

    /// <summary>
    /// Default path to use when no path is specified in the query.
    /// Set this from the current navigation context (e.g., INavigationService.CurrentNamespace)
    /// before calling query methods.
    /// </summary>
    public string? DefaultPath { get; init; }

    /// <summary>
    /// Context path for proximity-based scoring.
    /// When set, results closer to this path in the graph hierarchy receive a score boost.
    /// Typically set to the user's current namespace (e.g., "Systemorph/Marketing").
    /// </summary>
    public string? ContextPath { get; init; }

    /// <summary>
    /// Number of results to skip (for paging).
    /// </summary>
    public int? Skip { get; init; }

    /// <summary>
    /// Maximum number of results to return (takes precedence over limit in query string).
    ///
    /// <para>Unset means "whatever the QUERY STRING says" — a <c>limit:N</c> token in
    /// <see cref="Query"/> is honoured when this is null, and overridden when it is not. Say
    /// <see cref="Complete"/> when the read is an ENUMERATION rather than a search, so the answer
    /// cannot be a page whatever the string carries.</para>
    /// </summary>
    public int? Limit { get; init; }

    /// <summary>
    /// The <see cref="Limit"/> value that means "no clip — return every match". Non-positive, which
    /// is what the merge layer has always treated as unbounded; the storage providers translate it
    /// to an unbounded SQL fetch rather than a literal <c>LIMIT -1</c>.
    /// </summary>
    public const int NoLimit = -1;

    /// <summary>
    /// Declares this read an ENUMERATION, not a page: every match must come back, because the
    /// caller iterates the result as the complete set.
    ///
    /// <para>🚨 Use it wherever a MISSING row silently changes behaviour rather than merely
    /// shortening a list — a fan-out over every configured sync source, a bake over every NodeType,
    /// a reconciliation. Both production incidents in this family had the same shape: the query
    /// stated no limit, the cross-schema fan-out substituted a default and ordered by
    /// <c>last_modified DESC</c>, and the rows that fell off the end were exactly the ones that had
    /// gone longest without being processed — so the omission was self-reinforcing and invisible.
    /// #1216 baked 237 NodeTypes against 50 Code nodes; #1326 left 9 of 43 Spaces permanently stale
    /// while the webhook reported success.</para>
    ///
    /// <para>🚨 <b>What it does TODAY, stated exactly, because an unfalsifiable call is worse than
    /// no call.</b> The fan-out shape that substituted that default is deleted (#2048) — no runtime
    /// caller could reach it — so an unpinned query stating no limit now returns every match on its
    /// own. What <c>Complete()</c> still decides is the case where a limit arrives ANYWAY: a
    /// <c>limit:N</c> in the query string, which <see cref="Limit"/> being null would honour and
    /// <see cref="NoLimit"/> overrides. So it is a DECLARATION first — this read is an enumeration,
    /// and no future bound may page it — and an override second. Keep saying it on enumerations;
    /// what it must not be is a talisman credited with a truncation the runtime no longer
    /// performs.</para>
    /// </summary>
    /// <returns>A copy of this request that must not be truncated.</returns>
    public MeshQueryRequest Complete() => this with { Limit = NoLimit };

    /// <summary>
    /// The QUERY-STRING form of <see cref="Complete"/> — <c>limit:all</c>, which the parser maps to
    /// <see cref="NoLimit"/>.
    ///
    /// <para>🚨 Needed because not every read can reach a <see cref="MeshQueryRequest"/>. The
    /// process-wide synced-query surface (<c>IMeshNodeStreamCache.GetQuery</c> →
    /// <c>SyncedQueryMeshNodes</c>) takes query STRINGS and builds the request itself, so a caller
    /// there has no <c>Complete()</c> to call — and a string assembled from parts is exactly where
    /// a stray <c>limit:N</c> ends up being inherited by a read that meant to enumerate. Spelling
    /// it <c>all</c> rather than <c>-1</c> is deliberate: a bare negative number in a query string
    /// reads as a typo and invites a tidy-up that reintroduces the truncation, which is exactly the
    /// class of defect this guards.</para>
    /// </summary>
    public const string CompleteQualifier = "limit:all";

    /// <summary>
    /// Context for visibility filtering. When set, nodes with this context
    /// in their ExcludeFromContext are excluded from results.
    /// Parsed context: qualifier in query string is used as fallback.
    /// </summary>
    public string? Context { get; init; }

    /// <summary>
    /// Partition hint resolved by query routing rules.
    /// When set, query is routed to this specific partition only (no fan-out).
    /// </summary>
    public string? PartitionHint { get; init; }

    /// <summary>
    /// Table hint resolved by query routing rules.
    /// When set, overrides the default table resolution in the storage adapter.
    /// </summary>
    public string? TableHint { get; init; }

    /// <summary>
    /// Who asked, in the caller's own words (a class, a pass, a component) — for the log only. Several
    /// callers ask the same query text, so when one of these reads is terminated because a provider did
    /// not answer, the text alone does not say whose it was. It changes nothing about the answer.
    /// 🚨 A constant name, never a user, a path or anything read from data: it is logged as written.
    /// </summary>
    public string? Caller { get; init; }

    /// <summary>This request, naming who asks (<see cref="Caller"/>).</summary>
    /// <param name="caller">A constant name for the caller.</param>
    /// <returns>A copy of this request that carries the name.</returns>
    public MeshQueryRequest AskedBy(string caller) => this with { Caller = caller };

    /// <summary>
    /// Asks the providers to assess which of the partitions they read the caller can read only
    /// IN PART, and to report them on
    /// <see cref="QueryResultChange{T}.PartiallyReadPartitions"/> (#6564).
    ///
    /// <para>Opt-in because it costs a read of the caller's grant rows per partition. The
    /// operator- and agent-facing <c>search</c> sets it, because its envelope is read as a
    /// denominator (the pre-deploy NodeType sweep). Interactive listings do not need it. A
    /// provider that does not honour it leaves the field <see langword="null"/>, which means
    /// "not assessed".</para>
    /// </summary>
    public bool ReportPartialReads { get; init; }

    /// <summary>
    /// Declares that the caller accepts a PROGRESSIVE answer: a provider that reads several
    /// partitions MAY emit its <see cref="QueryChangeType.Initial"/> before it has read all of them,
    /// and then deliver the rows of the remaining partitions as <see cref="QueryChangeType.Added"/>
    /// changes as each partition answers (Doc/Architecture/ProgressiveQueries).
    ///
    /// <para>🚨 Opt-in because many callers take the first <see cref="QueryChangeType.Initial"/> as
    /// the complete answer (<c>.Where(c =&gt; c.ChangeType == Initial).Take(1)</c>). Under a
    /// progressive answer that Initial is a SUBSET, so only a caller that keeps consuming the stream
    /// and treats every frame as "the answer so far" may set it — the search bar's suggestions, a
    /// live listing. A provider that does not honour it answers exactly as without it.</para>
    ///
    /// <para>What stays the same under it: the same partitions are read, under the same access
    /// rules, and once every partition has answered the result is the answer the request gets
    /// without the flag. Under a limit an early row may be withdrawn on the way there — a
    /// <see cref="QueryChangeType.Removed"/> when a better-ranked row from a later partition
    /// displaces it. An early frame is never EMPTY: a provider emits a progressive Initial only
    /// once it has a row, or once every partition has answered, so an empty frame still means "the
    /// answer is empty", never "not yet" (MeshWeaver#6827).</para>
    /// </summary>
    public bool Progressive { get; init; }

    /// <summary>
    /// Accepts near matches when NO row holds the words of a free-text query as typed: a provider may then
    /// answer with rows that hold them with a typing mistake, and marks that answer
    /// <see cref="QueryResultChange{T}.Approximate"/> (MeshWeaver.Plugins#7187).
    ///
    /// <para>🚨 Opt-in because many callers read an empty answer as "there is none" and act on it: create if
    /// missing, a duplicate check, a link resolution. Only a caller that shows the rows to a person, or reports
    /// them as near matches, may set it. A provider that does not honour it answers exactly as without it.</para>
    /// </summary>
    public bool TolerateTypos { get; init; }

    /// <summary>
    /// Serve this read from the PLATFORM's providers only — never from a module's
    /// <see cref="IMeshQueryProvider"/>. For a platform read that must hold for the process's lifetime
    /// over platform-owned data, such as the account-lock register (<c>AccountLockCatalog</c>).
    ///
    /// <para>Every module provider of a fan-out is LEASED for the life of the subscription, and its
    /// lease keeps the module's generation loaded. A standing platform read that fanned out to the
    /// modules would therefore pin every module generation for as long as the process runs, which no
    /// update could then retire. It would also let module code contribute or withhold platform security
    /// data. A read setting this leases no module provider at all.</para>
    /// </summary>
    public bool PlatformProvidersOnly { get; init; }

    /// <summary>
    /// The full path a path resolution asks about: its query names every prefix of this path and wants
    /// the DEEPEST node among them (MeshWeaver#10279). The fan-out then waits only for providers that can
    /// change that answer. A provider whose <see cref="IMeshQueryProvider.Matches"/> excludes every prefix
    /// is not asked, and a row at this very path ends the read, because nothing can be deeper. When no
    /// provider claims the path, or it is a bare partition name, all are asked. One frame is delivered, then the read completes.
    /// </summary>
    internal string? ResolvesPath { get; init; }

    /// <summary>
    /// Creates a new request with the specified query string.
    /// </summary>
    public static MeshQueryRequest FromQuery(string query) => new() { Query = query };

    /// <summary>
    /// Creates a new request with query and user ID.
    /// </summary>
    public static MeshQueryRequest FromQuery(string query, string? userId)
        => new() { Query = query, UserId = userId };

    /// <summary>
    /// Creates a new request with query and default path.
    /// </summary>
    public static MeshQueryRequest FromQuery(string query, string? userId, string? defaultPath)
        => new() { Query = query, UserId = userId, DefaultPath = defaultPath };

    /// <summary>
    /// Creates a multi-query union request. The engine runs every query and
    /// returns the path-keyed union of matched nodes as a single snapshot.
    /// Sort/limit/skip are taken from the first query.
    /// </summary>
    public static MeshQueryRequest FromQueries(IEnumerable<string> queries, string? userId = null)
    {
        var list = (queries ?? throw new ArgumentNullException(nameof(queries))).ToList();
        if (list.Count == 0) throw new ArgumentException("At least one query required", nameof(queries));
        return new MeshQueryRequest { Queries = list, Query = list[0], UserId = userId };
    }
}

/// <summary>
/// Autocomplete suggestion result.
/// </summary>
/// <param name="Path">Full path to the node</param>
/// <param name="Name">Display name of the node</param>
/// <param name="NodeType">Type of the node (may be null)</param>
/// <param name="Score">Relevance score (higher is better match)</param>
/// <param name="Icon">Icon URL or identifier for display in UI (may be null)</param>
public record QuerySuggestion(string Path, string Name, string? NodeType, double Score, string? Icon = null);

/// <summary>
/// Autocomplete ordering mode.
/// </summary>
public enum AutocompleteMode
{
    /// <summary>
    /// Order by path length first, then score, then name.
    /// Best for path-based autocomplete (e.g., typing a path reference).
    /// </summary>
    PathFirst,

    /// <summary>
    /// Order by score first (name match > path match > other), then path length, then name.
    /// Best for node search/selection (e.g., context selector).
    /// </summary>
    RelevanceFirst
}
