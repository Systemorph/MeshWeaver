using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;

[assembly: InternalsVisibleTo("MeshWeaver.Connection.Orleans")]
[assembly: InternalsVisibleTo("MeshWeaver.Hosting")]
[assembly: InternalsVisibleTo("MeshWeaver.Hosting.Monolith")]
[assembly: InternalsVisibleTo("MeshWeaver.Hosting.Orleans")]
// The fault-injection cluster has no Orleans client, so its #10443 cases remove the rig's client-hosted
// declarations and route like production, which declares none.
[assembly: InternalsVisibleTo("MeshWeaver.FaultInjection.Test")]

namespace MeshWeaver.Mesh;

/// <summary>
/// Configuration for the mesh including registered nodes.
/// Types are treated as mesh nodes with nodeType="NodeType".
/// </summary>
public class MeshConfiguration(
    IReadOnlyList<MeshNode> meshNodes,
    Func<MessageHubConfiguration, MessageHubConfiguration>? defaultNodeHubConfiguration = null,
    IReadOnlyList<string>? globalCreatableTypes = null,
    IReadOnlySet<string>? autocompleteExcludedNodeTypes = null,
    IReadOnlyList<QueryRoutingRule>? queryRoutingRules = null,
    IReadOnlySet<string>? streamRoutedAddressTypes = null,
    IReadOnlyList<NodeTypeGate>? nodeTypeGates = null)
{
    /// <summary>
    /// Address-type prefixes that route via the cluster-wide Orleans memory
    /// stream rather than grain activation. Populated by modules at startup
    /// via <c>MeshBuilderExtensions.AddStreamRoutedAddressType</c>.
    /// Defaults to <c>portal</c> + <c>client</c>; <c>MeshWeaver.Hosting</c>'s
    /// MeshNodeStreamCache adds <c>cache</c> when its hub is wired.
    ///
    /// <para>The silo's <c>RoutingGrain.RouteMessage</c> consults this set
    /// instead of hard-coding string literals — see
    /// <c>Doc/Architecture/OrleansTestRoutingPattern.md</c>. Hubs at these
    /// addresses must call <c>IRoutingService.RegisterStream(IMessageHub)</c>
    /// in their <c>WithInitialization</c> so the cluster-wide memory stream
    /// dispatch reaches them.</para>
    /// </summary>
    public IReadOnlySet<string> StreamRoutedAddressTypes { get; } =
        streamRoutedAddressTypes ?? DefaultStreamRoutedAddressTypes;

    /// <summary>
    /// Static initialisation-time defaults — declared here rather than via
    /// runtime <c>MeshBuilder.AddStreamRoutedAddressType</c> so initialisation
    /// order can never make a builtin host-hub type "go missing" (no flakes
    /// from a configurator running before the cache hub's module registers
    /// itself).
    /// <list type="bullet">
    ///   <item><c>portal</c> — Blazor user circuits (PortalApplication).</item>
    ///   <item><c>client</c> — test client hubs / SDK clients.</item>
    ///   <item><c>cache</c> — MeshNodeStreamCache's mesh-node-cache hub.</item>
    ///   <item><c>mesh</c> — each process's ROOT mesh hub (<c>mesh/{id}</c>). It is a
    ///   POD-PROCESS hub like the three above, and any surface that still posts requests
    ///   from it (the static-content endpoint, tooling) needs its REPLIES routed back.
    ///   Without this entry a cross-silo reply for <c>mesh/{id}</c> fell into the grain
    ///   path — a black hole, since no grain can reach a hub hosted in another pod's
    ///   process. Prod signature: at 2 replicas ~half of all /static requests hung
    ///   silently (core#694 layer 2, memex 2026-07-29, 35/60); the reader's own
    ///   diagnostic even names it: "owned by another silo, so no reply was ever going
    ///   to be produced". The root hub registers its reply stream in
    ///   <c>MeshBuilder.Register</c>.</item>
    /// </list>
    /// Module-owned host-hub types register themselves via
    /// <c>MeshBuilder.AddStreamRoutedAddressType</c> (e.g. Graph registers <c>import</c>
    /// for the static-repo import hub in <c>AddGraph</c>) — they are NOT hard-coded here,
    /// so this core list stays free of higher-layer knowledge.
    /// </summary>
    public static readonly IReadOnlySet<string> DefaultStreamRoutedAddressTypes =
        new HashSet<string>(StringComparer.Ordinal) { "portal", "client", "cache", "mesh" };

    /// <summary>
    /// True when <paramref name="path"/> names a POD-PROCESS hub — its first segment is one of
    /// <see cref="StreamRoutedAddressTypes"/> (<c>portal/{id}</c>, <c>cache/{meshId}</c>,
    /// <c>mesh/{id}</c>, <c>client/{id}</c>, and any module-declared type such as <c>import</c>) —
    /// rather than a mesh node path.
    ///
    /// <para>🚨 <b>No mesh node can ever exist at such a path, and the answer is the ROUTER's own
    /// rule, not a second one.</b> <c>RoutingGrain.RouteMessage</c> sends every address of these
    /// types to the pod that hosts the hub and never to a node grain, so a node read addressed to
    /// one reaches an infrastructure hub that owns no node: <c>portal/nodeops-{meshId}</c> and
    /// <c>cache/{meshId}</c> carry a workspace (<c>AddData()</c>) but no <c>MeshNodeReference</c>
    /// reducer, and refused the subscribe with a <c>DataSourceConfigurationException</c> logged at
    /// Error on the target pod. Measured on memex (Systemorph/MeshWeaver#5120): an MCP / API
    /// <c>get</c> of <c>cache/Hj7OStRhsEG9wL7lLfx7Cg</c> — another pod's cache address, copied out
    /// of a log line — went <c>MeshOperations.FetchNode</c> → <c>GetMeshNodeStream</c> →
    /// the cache's upstream <c>SubscribeRequest</c>, and was reported <c>UNAVAILABLE</c> ("the read
    /// reached no verdict") although the verdict was never in doubt.</para>
    ///
    /// <para>The stream seam every cross-hub node read goes through, <c>MeshNodeStreamCache.GetStreamRaw</c>,
    /// therefore answers such a path with an EMPTY stream without routing it — exactly as it already
    /// does for a transient probe's synthetic address (<c>TransientProbeAddresses</c>). The one-shot
    /// <c>GetMeshNodeOutcome</c> needs no guard: its <c>GetDataRequest</c> to such a hub is answered
    /// with no data, which that read already classifies as <c>Absent</c> (measured in
    /// <c>APodHubAddressIsNotANodePathTest</c>).</para>
    /// </summary>
    /// <param name="path">The mesh path a reader was handed.</param>
    /// <returns><c>true</c> for a pod-hub address, <c>false</c> for every node path.</returns>
    public bool IsPodHubAddress(string? path) => IsPodHubAddress(path, StreamRoutedAddressTypes);

    /// <summary>
    /// <see cref="IsPodHubAddress(string?)"/> against an explicit set of stream-routed address
    /// types — for a caller holding no <see cref="MeshConfiguration"/> (it then passes
    /// <see cref="DefaultStreamRoutedAddressTypes"/>).
    /// </summary>
    /// <param name="path">The mesh path a reader was handed.</param>
    /// <param name="streamRoutedAddressTypes">The address types that route to a pod-process hub.</param>
    /// <returns><c>true</c> when the path's first segment is one of those types (a bare type counts:
    /// the router classifies by <c>Address.Type</c> alone).</returns>
    public static bool IsPodHubAddress(string? path, IReadOnlySet<string> streamRoutedAddressTypes)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var trimmed = path.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        // The FIRST SEGMENT alone decides, exactly as RoutingGrain classifies a destination by
        // Address.Type alone — so a bare "portal" or "cache" (an Address with an empty Id) is
        // stream-routed there and must be recognised here too, or it would reach the same hub.
        var first = slash < 0 ? trimmed : trimmed[..slash];
        return first.Length > 0 && streamRoutedAddressTypes.Contains(first);
    }

    /// <summary>
    /// Address-type prefixes whose hubs are hosted in an Orleans CLIENT process — a process that
    /// cannot host a grain, so the cluster can never reach those hubs by a directed
    /// <c>IPodHubGrain.Deliver</c> call and the Orleans memory stream is not a fallback but the
    /// only transport there is. Declared via <c>MeshBuilder.AddClientHostedAddressType</c>.
    ///
    /// <para>🚨 <b>EMPTY by default, and empty in production.</b> No production process hosts mesh
    /// hubs as an Orleans client — <c>UseOrleansMeshClient</c> has only test-fixture callers, the
    /// distributed portal is a co-hosted silo, and the monolith / <c>LocalMesh</c> / bake host run
    /// no Orleans at all. The Orleans TEST rig does host hubs on a client — one of every built-in
    /// stream-routed type — and declares all of them here.</para>
    ///
    /// <para><b>Why a DECLARATION and not an inference.</b> <c>RoutingGrain.BuildPodHubRoute</c>
    /// used to take the stream fallback whenever the pod-hub grain answered
    /// <c>PodHubNotHereException</c> — a condition that means BOTH "the owner is an Orleans client"
    /// and "the owner is a silo whose claim has not landed yet". Publishing on the second reading
    /// is what kept #2320 / #2322 / #2406 reachable: a publish into a stream with no live
    /// subscriber SUCCEEDS and discards, and a publish into a wedged queue grain stalls for
    /// 30–60 s. Asking the DECLARATION instead separates the two: a client-hosted type keeps its
    /// only transport, and everything else gets a fast, transient NACK the sender rides out. See
    /// <c>Doc/Architecture/DurableStreamsViaMeshNodes</c>.</para>
    ///
    /// <para>An <c>init</c> property rather than a primary-constructor parameter, deliberately:
    /// adding a parameter — even a trailing optional one — changes the constructor's SIGNATURE, and
    /// an already-published module binds that signature in its IL. Additive here, breaking there.</para>
    ///
    /// <para>🚨 <b>SNAPSHOTTED into an immutable set on assignment</b>, not stored by reference.
    /// <c>MeshBuilder</c> hands over its own live <c>HashSet</c>, and an <c>IReadOnlySet</c> that is
    /// really a <c>HashSet</c> can be cast back and written to — either way a routing decision would
    /// depend on when it was asked. This set decides whether a delivery is carried or NACK'd, so it
    /// is fixed at construction and cannot move afterwards.</para>
    /// </summary>
    public IReadOnlySet<string> ClientHostedAddressTypes
    {
        get;
        init => field = value is null or { Count: 0 }
            ? EmptyAddressTypes
            : ImmutableHashSet.CreateRange(StringComparer.Ordinal, value);
    } = EmptyAddressTypes;

    /// <summary>Immutable, read-only, initialised once and never written — the sanctioned
    /// <c>static readonly</c> shape (see NoStaticState.md).</summary>
    private static readonly ImmutableHashSet<string> EmptyAddressTypes =
        ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    // No public Nodes / MeshNodes property. Static nodes registered via
    // MeshBuilder.AddMeshNodes(...) flow through StaticMeshNodeListProvider
    // (registered as an IStaticNodeProvider). Application code reads them via
    // serviceProvider.EnumerateStaticNodes() / FindStaticNode(path).
    //
    // The internal AddMeshNodesList is exposed only for framework-internal
    // consumers in MeshWeaver.Hosting that need to distinguish
    // AddMeshNodes-seed nodes from other IStaticNodeProvider implementations
    // (e.g., StaticNodeQueryProvider applies search-context exclusion to
    // these specifically). Application code MUST use IStaticNodeProvider.
    internal IReadOnlyList<MeshNode> AddMeshNodesList { get; } = meshNodes;

    /// <summary>
    /// Default configuration applied to all node hubs.
    /// Use this to set up content collections, views, or other configuration
    /// that should be available on every node hub.
    ///
    /// <para>🚨 <b>Exactly ONE component applies this: <c>MeshNodeHubFactory</c></b> (the single
    /// funnel both activation paths — Monolith routing and <c>MessageHubGrain</c> — go through).
    /// Never compose it into a node's own <c>HubConfiguration</c> as well: the chain would then run
    /// TWICE for that hub, doubling every <c>ConfigureDefaultNodeHub</c> lambda's contribution. A
    /// lambda that registers a type source then contributes two type sources for one collection
    /// name and <c>DataContext.Initialize</c> FAILS HUB CREATION — the node never comes up
    /// (Systemorph/MeshWeaver#1684).</para>
    /// </summary>
    public Func<MessageHubConfiguration, MessageHubConfiguration>? DefaultNodeHubConfiguration { get; } = defaultNodeHubConfiguration;

    /// <summary>
    /// Global types that are creatable everywhere by default.
    /// These include utility types like Markdown, Thread, and Agent.
    /// Can be overridden per-node using NodeTypeDefinition.ExcludeDefaults.
    /// </summary>
    public IReadOnlyList<string> GlobalCreatableTypes { get; } = globalCreatableTypes ?? DefaultGlobalCreatableTypes;

    /// <summary>
    /// Node types excluded from autocomplete/search results.
    /// Configured via MeshBuilder.AddAutocompleteExcludedTypes().
    /// Typically includes satellite types (Comment, Thread) and internal types (AccessAssignment, GroupMembership).
    /// </summary>
    public IReadOnlySet<string> AutocompleteExcludedNodeTypes { get; } = autocompleteExcludedNodeTypes ?? new HashSet<string>();

    /// <summary>
    /// Type-declared subtree gates configured via
    /// <c>ConfigureNodeTypeAccess(a => a.WithGate(...))</c> — see <see cref="NodeTypeGate"/>.
    /// Read by <c>PermissionEvaluator</c>; EMPTY on every mesh that declares none, which is the
    /// condition under which the evaluator skips the gate machinery entirely.
    /// </summary>
    public IReadOnlyList<NodeTypeGate> NodeTypeGates { get; } = nodeTypeGates ?? [];

    /// <summary>
    /// Query routing rules that resolve partition and table hints from ParsedQuery.
    /// Applied in order during query execution; first non-null Partition/Table wins.
    /// </summary>
    public IReadOnlyList<QueryRoutingRule> QueryRoutingRules { get; } = queryRoutingRules ?? [];

    /// <summary>
    /// Applies all routing rules to a parsed query and returns accumulated hints.
    /// First non-null Partition wins, first non-null Table wins.
    /// </summary>
    public QueryRoutingHints ResolveRoutingHints(ParsedQuery query)
    {
        string? partition = null;
        string? table = null;
        foreach (var rule in QueryRoutingRules)
        {
            var hint = rule(query);
            if (hint == null) continue;
            partition ??= hint.Partition;
            table ??= hint.Table;
            if (partition != null && table != null) break;
        }
        return new QueryRoutingHints { Partition = partition, Table = table };
    }

    /// <summary>
    /// Default global creatable types: Markdown, Thread, Agent, NodeType.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultGlobalCreatableTypes = ["Markdown", "Thread", "Agent", "NodeType"];

    /// <summary>
    /// Built from registered MeshNodes' ExcludeFromContext property.
    /// Key: context string (e.g., "search"), Value: set of node types excluded in that context.
    /// If a type definition node (e.g., path="Thread") has ExcludeFromContext={"search"},
    /// all instances with NodeType="Thread" are excluded when querying with context="search".
    /// </summary>
    private readonly Lazy<Dictionary<string, HashSet<string>>> _contextExcludedTypes = new(() =>
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in meshNodes)
        {
            if (node.ExcludeFromContext == null || node.ExcludeFromContext.Count == 0)
                continue;

            foreach (var ctx in node.ExcludeFromContext)
            {
                if (!map.TryGetValue(ctx, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    map[ctx] = set;
                }
                set.Add(node.Path);
            }
        }
        return map;
    });

    /// <summary>
    /// Checks whether a given node type is excluded from a context.
    /// </summary>
    public bool IsExcludedFromContext(string? nodeType, string context)
    {
        if (string.IsNullOrEmpty(nodeType)) return false;
        return _contextExcludedTypes.Value.TryGetValue(context, out var excluded)
               && excluded.Contains(nodeType);
    }

    /// <summary>
    /// Returns all node types excluded from the given context.
    /// Used by database query providers to push context filtering into SQL.
    /// </summary>
    public IReadOnlyCollection<string> GetExcludedNodeTypes(string context)
    {
        return _contextExcludedTypes.Value.TryGetValue(context, out var excluded)
            ? excluded
            : Array.Empty<string>();
    }

    /// <summary>
    /// Set of node types that are satellite types (IsSatelliteType = true on their type definition).
    /// Used to determine whether to set MainNode on new instances.
    /// </summary>
    private readonly Lazy<HashSet<string>> _satelliteNodeTypes = new(() =>
        meshNodes
            .Where(n => n.IsSatelliteType)
            .Select(n => n.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Checks whether a given node type is a satellite type.
    /// </summary>
    public bool IsSatelliteNodeType(string? nodeType) =>
        !string.IsNullOrEmpty(nodeType) && _satelliteNodeTypes.Value.Contains(nodeType);
}
