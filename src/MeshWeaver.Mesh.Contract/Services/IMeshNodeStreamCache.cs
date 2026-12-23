using System.Runtime.CompilerServices;
using System.Text.Json;

// The cache's GetQuery surface is internal — the public surface is hub/workspace.GetQuery, which
// inject the caller hub's JsonSerializerOptions. Tests that exercise the cache contract directly
// (or fake the interface) need to see these internal members.
[assembly: InternalsVisibleTo("MeshWeaver.Graph.Test")]
[assembly: InternalsVisibleTo("MeshWeaver.Graph")]
[assembly: InternalsVisibleTo("MeshWeaver.Graph.Contract")]
[assembly: InternalsVisibleTo("MeshWeaver.Compiler")]
[assembly: InternalsVisibleTo("MeshWeaver.Compiler.Pipeline")]
[assembly: InternalsVisibleTo("MeshWeaver.Compiler.Test")]
[assembly: InternalsVisibleTo("MeshWeaver.Query.Test")]
[assembly: InternalsVisibleTo("MeshWeaver.Hosting.Monolith.Test")]

namespace MeshWeaver.Mesh.Services;

/// <summary>
/// Hot, per-path observable cache for <see cref="MeshNode"/>s. Owns ONE
/// <c>Replay(1).AutoConnect(1)</c> observable per path, subscribed to
/// <c>workspace.GetMeshNodeStream(path)</c> on the mesh hub. Every consumer —
/// the routing layer, every per-instance hub that depends on a NodeType
/// definition, <c>NodeTypeEnrichmentHelpers</c>, compile-activity hubs
/// writing terminal state, path-resolution lookups — goes through the SAME
/// handle. Reads (<see cref="GetStream(string, JsonSerializerOptions)"/>) and
/// writes (<see cref="Update(string, Func{MeshNode, MeshNode}, JsonSerializerOptions)"/>)
/// share the underlying stream, so an update becomes visible to every reader once the
/// owner's echo of it arrives — NOT already when the <c>Update</c> observable emits. A read
/// that follows your own write is early until that echo lands: read it back by waiting for
/// the state you wrote (<c>GetStream(path).Where(n =&gt; …your write…)</c>), never by taking
/// the first emission (#9338; <c>Doc/Architecture/CqrsAndContentAccess</c> → "No lag" holds
/// for a reader, NOT for a read that follows YOUR OWN write).
/// (See the <c>GetStream</c> / <c>Update</c> overloads below.)
///
/// <para><b>Not NodeType-specific.</b> The cache is path-keyed and works for
/// any MeshNode: NodeType definitions, user partitions, activity nodes,
/// release nodes. The original name (<c>INodeTypeStreamCache</c>) reflected
/// the first consumer; the API was always generic.</para>
///
/// <para><b>Pattern</b>: per-path <c>Replay(1).AutoConnect(1)</c> opens the
/// upstream subscription on the first reader and stays live for the process
/// lifetime — no RefCount tear-down on transient <c>.Take(1)</c> drops, no
/// re-subscribe storms when a per-instance hub joins. Mirrors
/// <c>PartitionRegistry</c> in <c>src/MeshWeaver.Graph/Configuration/</c>.</para>
///
/// <para><b>Activation-blocker fix</b>: routing calls this from
/// <c>RouteMessage</c> to await NodeType readiness before forwarding; the
/// per-instance <c>MessageHubGrain.OnActivateAsync</c> consumes the
/// already-warm cache via <c>Take(1)</c>; the path-resolution layer can also
/// observe the same stream for live "node at path P" lookups without
/// issuing fresh storage-adapter queries.</para>
/// </summary>
public interface IMeshNodeStreamCache
{
    /// <summary>
    /// 🚨 Reads always go through the TYPED overload
    /// <see cref="GetStream(string, JsonSerializerOptions)"/> — the bare
    /// untyped overload was DELETED. The cache hub is domain-type-agnostic and
    /// stores Content as a raw <see cref="System.Text.Json.JsonElement"/>; a bare
    /// read fed <c>node.Content as MyType</c> returns <c>null</c> and the consumer
    /// silently no-ops (the wedged-thread / never-dispatching-watcher bug class).
    /// Callers MUST pass their hub's <c>JsonSerializerOptions</c> so Content is
    /// deserialized to its registered domain type.
    /// </summary>
    /// <remarks>
    /// Every emitted MeshNode's <c>Content</c> is round-tripped through
    /// <paramref name="options"/> so the caller sees a typed domain instance
    /// (e.g. <c>ModelProviderConfiguration</c>, <c>MeshThread</c>) rather than the
    /// raw <c>JsonElement</c> the cache hub stores. Conversion uses the caller's
    /// <see cref="JsonSerializerOptions"/>, whose <c>$type</c> polymorphic resolver
    /// was built from the caller hub's <c>TypeRegistry</c> — decoupling the
    /// process-singleton cache from every domain type a tenant registers.
    /// </remarks>
    IObservable<MeshNode> GetStream(string path, JsonSerializerOptions options);

    /// <summary>
    /// Caller-typed write (the ONLY write overload): the
    /// <paramref name="update"/> lambda receives a MeshNode whose <c>Content</c>
    /// has been deserialised via <paramref name="options"/>, and the returned
    /// updated MeshNode's <c>Content</c> is serialised back using the same
    /// options when computing the JSON-merge patch posted to the owning hub.
    /// 🚨 The untyped <c>Update(path, fn)</c> overload was DELETED — without
    /// deserialization an <c>update</c> reading <c>curr.Content as MyType</c> sees
    /// null and returns the node unchanged (the write silently no-ops).
    /// </summary>
    IObservable<MeshNode> Update(
        string path,
        System.Func<MeshNode, MeshNode> update,
        JsonSerializerOptions options);

    /// <summary>
    /// <see cref="Update(string, Func{MeshNode, MeshNode}, JsonSerializerOptions)"/> as one decision:
    /// when the owner refuses one field it commits none, and <paramref name="update"/> runs again on
    /// the fresh node (<c>MeshNodeStreamHandle.UpdateAtomic</c>). An implementation that cannot carry
    /// the condition faults rather than writing without it.
    /// </summary>
    IObservable<MeshNode> UpdateAtomic(
        string path,
        System.Func<MeshNode, MeshNode> update,
        JsonSerializerOptions options)
        => System.Reactive.Linq.Observable.Throw<MeshNode>(new NotSupportedException(
            $"{GetType().Name} does not carry an all-or-nothing update"));

    /// <summary>
    /// 🚨 OVERWRITE — assert the full authoritative state of the node at
    /// <paramref name="path"/>, DECOUPLED from the merge-sync protocol: the complete
    /// <paramref name="node"/> lands on the owning hub as a <see cref="MeshWeaver.Data.ChangeType.Full"/>
    /// (wholesale replace), not a field-level JSON-merge patch like
    /// <see cref="Update(string, Func{MeshNode, MeshNode}, JsonSerializerOptions)"/>. Routed through
    /// the same per-path serial queue so it serialises against concurrent writes on the path.
    /// <paramref name="node"/>'s <c>Content</c> is serialised via <paramref name="options"/>
    /// (carrying the <c>$type</c> discriminator) before it reaches the domain-agnostic cache hub.
    /// Used by the static-repo import to materialize source nodes.
    /// </summary>
    IObservable<MeshNode> Overwrite(
        string path,
        MeshNode node,
        JsonSerializerOptions options);

    /// <summary>
    /// Removes the cached <c>Replay(1)</c> entry for <paramref name="path"/>.
    /// The per-path stream is rebuilt on the next
    /// <see cref="GetStream(string, JsonSerializerOptions)"/> call.
    /// Called by <c>HandleDeleteNodeRequest</c> after the owning hub's persistence
    /// layer confirms the delete, so subsequent reads no longer see the stale
    /// pre-delete value. Idempotent — calling for an unknown path is a no-op.
    /// </summary>
    void Invalidate(string path);

    /// <summary>
    /// Releases the warm entry for <paramref name="path"/> NOW — but ONLY when nothing is reading
    /// it. Same protocol and same guard as the idle sweep
    /// (<c>MeshNodeStreamCacheOptions.ReadStreamIdleExpiration</c>); the only difference is that the
    /// caller supplies an EVENT proving the node is final instead of waiting out the ten-minute
    /// heuristic. Returns true when this call claimed the entry and tore it down.
    ///
    /// <para><b>Why this exists.</b> The cache keeps a hydrated mirror per path because a path that
    /// was just touched is usually about to be touched again — and that mirror posts a
    /// <c>HeartBeatEvent</c> to the owner every 45 s expressly to keep its hub/grain alive. For a
    /// node with a TERMINAL lifecycle the assumption is provably false: once an
    /// <c>ActivityLog</c> reaches a status where <c>IsTerminal()</c> holds, no further write can
    /// occur. Leaving the mirror up does not merely postpone reclamation — it actively PREVENTS it,
    /// because the heartbeat resets every idle clock the platform has. A finished import or compile
    /// therefore pins its own node hub (plus the sync sub-hubs on both sides) for as long as the
    /// mirror lives. That is issue #1324's residual.</para>
    ///
    /// <para><b>Not a shorter timer.</b> Nothing about the idle heuristic changes; this adds the
    /// missing EVENT. A live reader — a user watching the finished activity — still wins: the
    /// zero-subscriber check is the same atomic one the sweep makes, so the entry survives and the
    /// caller is told <c>false</c>. Idempotent, and a no-op for an unknown path or a path whose node
    /// the caller owns (an own-node write never opens a cache entry).</para>
    /// </summary>
    bool ReleaseIfUnwatched(string path);

    /// <summary>
    /// Process-wide synced-query cache: returns the cached
    /// <c>IObservable&lt;IEnumerable&lt;MeshNode&gt;&gt;</c> for the named query,
    /// creating it on first call. Replaces the legacy per-workspace registry
    /// (<c>ConditionalWeakTable&lt;IWorkspace, SyncedQueryRegistry&gt;</c>) so
    /// every consumer sees one shared subscription regardless of which hub
    /// they originate from.
    ///
    /// <para>The upstream synced query subscribes via the cache hub's
    /// workspace (under <c>MeshNodeCacheIdentity</c>), so the subscription
    /// runs under a system-flagged identity and no per-hub AsyncLocal
    /// AccessContext can leak into the query layer. Per-user RLS filtering
    /// happens at <em>subscribe</em> time on the caller side — the wrap
    /// captures the subscriber's <c>AccessService.Context</c> and applies
    /// <c>HasPermission</c> per emission.</para>
    ///
    /// <para><b>Internal by design.</b> Application code MUST go through
    /// <c>hub.GetQuery(id, queries)</c> / <c>workspace.GetQuery(id, queries)</c>
    /// — those wrap this and inject the CALLER hub's
    /// <see cref="JsonSerializerOptions"/> so each node's <c>Content</c> is typed
    /// at the cache boundary. The process-wide cache hub knows only framework
    /// types; building a synced query WITHOUT the caller's options silently hands
    /// back <see cref="System.Text.Json.JsonElement"/> and drops the typed shape
    /// (the "empty typed catalog" / "serialization error" bug class). That's why
    /// there is no options-less build overload — options are mandatory.</para>
    ///
    /// <para>🚨 <b>The cache is keyed on the id AND the query set</b> (issue #1311). Calling with
    /// the same <paramref name="id"/> but a DIFFERENT <paramref name="queries"/> set returns a
    /// stream answering the set you asked for — it does not hand back the previously registered
    /// one. It used to, which meant an id that did not fully determine its queries silently froze
    /// on whichever set materialised first: a NodeType that gained a
    /// <c>shared=@Other/Type/Source</c> on a running portal kept compiling against its own
    /// sources only, and the <c>CS0103</c> Roslyn then emitted read as a verdict on the author's
    /// code. Each distinct set keeps its own shared subscription and superseded sets stay
    /// resident for the process's life, so ids are still expected to be stable rather than
    /// composed per call.</para>
    /// </summary>
    internal IObservable<IEnumerable<MeshNode>> GetQuery(object id, JsonSerializerOptions options, params string[] queries);

    /// <summary>
    /// <see cref="GetQuery(object, JsonSerializerOptions, string[])"/> WITHOUT the person-reader
    /// view: the shared entry itself, whoever is ambient. For the platform's own folds that serve an
    /// EXPLICIT subject — the permission fold and the account-lock register, which are handed the
    /// user id they decide for and never act as the ambient reader.
    ///
    /// <para>🚨 Why they must not take the reader view. The permission fold runs inside platform
    /// turns — the inbound message gate, a node validator — whose ambient <c>Context</c> can be
    /// empty while <c>CircuitContext</c> names a person (a host identity, a circuit flow). The
    /// reader view then restores THAT person around every emission, and the gate's continuation —
    /// which forwards the very delivery it just authorised — runs as them: a portal hub's
    /// <c>CreateNodeRequest</c> reached its owner stamped as the circuit user and was refused by the
    /// VUser rule (Plugins main, 2026-12-02, after core #8748). The fold's verdict depends only on
    /// the subject it is given, so there is no reader to restore.</para>
    /// </summary>
    internal IObservable<IEnumerable<MeshNode>> GetSharedQuery(object id, JsonSerializerOptions options, params string[] queries)
        => GetQuery(id, options, queries);

    /// <summary>
    /// Lookup-only overload: returns the cached observable for
    /// <paramref name="id"/>, or <c>null</c> if no synced query has been
    /// registered with that id (no get-or-create, so no options needed).
    /// When several query sets have been registered under one id, this answers with the most
    /// recently registered. Internal — reached via <c>workspace.GetQuery(id)</c>.
    /// </summary>
    internal IObservable<IEnumerable<MeshNode>>? GetQuery(object id);

    /// <summary>
    /// Drops every process-wide synced query this cache holds that is ANCHORED to
    /// <paramref name="partition"/>, releasing each one's upstream connection. Called by the
    /// partition teardown (<c>PartitionDropPostDeletionHandler</c>) once the partition's backing
    /// store is gone. The partition's node streams end with it, as <see cref="Invalidate"/> ends one: a
    /// dropped store deletes nothing node by node, so no per-path invalidation ever comes, and the replay
    /// would go on answering with the deleted node (Systemorph/MeshWeaver#9954).
    ///
    /// <para>🚨 <b>Why a teardown must reach in here</b> (issue Systemorph/MeshWeaver.Plugins#1870).
    /// An anchored query is a <em>fold</em>: it seeds from ONE store listing taken when the chain
    /// was built and is kept current by change events thereafter — and <c>AutoConnect(1)</c> means
    /// it stays connected for the life of the process. Dropping a partition destroys the store the
    /// fold mirrors, but nothing dropped the fold, so the SAME chain went on serving a partition
    /// recreated later under the same id. The decisive one is
    /// <c>$security-access:{partition}</c>, which every permission check on that partition reads:
    /// on a first-ever create it is minted AFTER the creator's <c>{id}/_Access</c> grant and its
    /// seeding listing therefore contains it by construction, while on a recreate the pre-existing
    /// fold could only learn the new grant from a change event that RACES the rest of the create —
    /// so the create returned "you own this Space" and the creator's very next write was refused
    /// with <c>Access denied: Create permission required</c>. Evicting here restores the
    /// first-create property: the next decision on that partition is minted from the store it
    /// actually has.</para>
    ///
    /// <para>Idempotent, and a no-op for a partition that holds no cached query, for the empty
    /// partition (the root scope belongs to none), and for an implementation that holds no
    /// partition-anchored cache — which is why the default body does nothing.</para>
    ///
    /// <para>🚨 <b>Anchored is ENUMERATED, never inferred from the id's shape</b>
    /// (<see cref="MeshWeaver.Mesh.Security.SecurityQueries.PartitionAnchoredQueryIds"/>). A name
    /// test such as "the id ends in <c>:{partition}</c>" is not a statement about anchoring: the
    /// GLOBAL gated-node folds are spelled <c>$security-gated:{nodeType}</c>, and a NodeType name
    /// and a partition name are drawn from the same alphabet — so a Space called <c>Course</c>
    /// would drop the mesh-wide gate fold for a NodeType called <c>Course</c>, by coincidence of
    /// naming. The root-scope twins and every global fold belong to no partition and are never in
    /// the set.</para>
    /// </summary>
    /// <param name="partition">The partition (a first path segment) whose store was torn down.</param>
    internal void InvalidatePartition(string partition) { }
}
