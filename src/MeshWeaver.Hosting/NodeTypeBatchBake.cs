using System.Collections.Immutable;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Diagnostics;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MeshWeaver.Compiler;
namespace MeshWeaver.Hosting;

/// <summary>
/// The INITIAL-BAKE batch driver (issue #1207): drives every pending dynamic NodeType's compile
/// DIRECTLY through the ONE compiler (<see cref="IMeshNodeCompilationService.CompileAndGetConfigurations"/>
/// with pre-resolved sources) instead of activating each type's own hub and waiting for its
/// compile watcher to settle.
///
/// <para><b>Why.</b> Measured on memex-cloud 2026-08-11: a healthy sweep compiled 162 types with
/// the Roslyn work summing to 51 SECONDS inside a 7-minute wall clock — and on 2026-08-10/11 the
/// same sweep took 20 minutes to 5 HOURS because every per-type activation round-trip could land
/// on a wedged peer silo and eat a 5-minute timeout. The cost was never compilation; it was the
/// 237 grain activations + stream settles that existed only to trigger compiles. This driver
/// removes them: source discovery is ONE batched pass, Roslyn runs in-process on the Compile
/// pool, the artifacts (per-type DLLs, assembly-store upload, release records, compile-state
/// stamps) are identical to the activation path's — the stamp field-set is literally shared
/// (<see cref="NodeTypeCompilationHelpers.ApplyCompileSuccess"/> /
/// <see cref="NodeTypeCompilationHelpers.ApplyCompileFailure"/>).</para>
///
/// <para><b>Initial-bake ONLY.</b> The lazy per-type path ("usual compile" — activation →
/// compile watcher → <c>RunCompile</c>) is untouched; <see cref="DynamicTypePreWarmer"/> takes
/// this path only when the pod's bake GATES readiness (the pod serves nobody while it bakes —
/// the same discriminator that removes the between-types pacing), with a config escape hatch.</para>
///
/// <para><b>State writes are storage-level, by design.</b> The compile stamps land through
/// <see cref="IStorageAdapter"/> + <see cref="IMeshChangeFeed"/>
/// (<see cref="StorageAdapterChangeFeedExtensions.WriteAndPublishUpdated"/>) — the same layer the
/// mesh hub's node-lifecycle handlers write through — NOT through
/// <c>GetMeshNodeStream(path).Update</c>, because a cross-hub stream write to a foreign node
/// ROUTES TO AND ACTIVATES the owning per-type hub: exactly the round-trip (and wedged-peer
/// 5-minute timeout) this driver exists to remove, and the activation's own first-build /
/// framework-stale kickoffs would race the stamp with a duplicate compile.
/// <see cref="IStorageAdapter.Changes"/> documents this write shape as the sanctioned
/// infrastructure bypass: any live per-node hub reconciles from the adapter's change feed
/// (forward-only, version-gated — see <c>MeshDataSource</c>'s reconcile bridge), and the
/// <see cref="IMeshChangeFeed"/> publish invalidates the cross-silo caches the same way
/// <c>RunCompile</c>'s post-compile publish does.</para>
/// </summary>
internal static class NodeTypeBatchBake
{
    /// <summary>How long a quiet gap in a chunked query result marks the accumulated set as
    /// complete — same contract as the compiler's direct source probe (a query's Initial arrives
    /// in chunks; a partial source set compiles WRONG, which is worse than slow).</summary>
    private static readonly TimeSpan QueryQuietWindow = TimeSpan.FromSeconds(1);

    /// <summary>Wall clock for the whole batched discovery pass. On elapse the caller falls back
    /// to the activation-driven sweep — discovery must never wedge the bake.</summary>
    private static readonly TimeSpan DiscoveryBudget = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The EXPLICIT ceiling every discovery query carries — and the reason issue #1216 can never
    /// recur silently.
    ///
    /// <para><b>What went wrong.</b> Discovery used to issue a bare
    /// <c>MeshQueryRequest.FromQuery("nodeType:Code")</c>, which leaves both
    /// <see cref="MeshQueryRequest.Limit"/> and <see cref="ParsedQuery.Limit"/> null. "No limit"
    /// is NOT read the same way by every backend: the in-memory
    /// <c>StorageAdapterMeshQueryProvider</c> (<c>LoadCap</c>) and the per-schema
    /// <c>PostgreSqlMeshQuery</c> treat it as UNBOUNDED, but the cross-schema fan-out that served
    /// an UNPINNED query on Postgres substituted a hard default of 50. <c>nodeType:Code</c>
    /// carries no <c>namespace:</c>/<c>path:</c>, so it is exactly that unpinned shape — and on
    /// memex-cloud 2026-08-11 the batch resolved 50 Code nodes out of thousands and compiled 169
    /// of 237 types against NOTHING. A test mesh has fewer than 50 Code nodes, so the cap never
    /// bound and every test stayed green.</para>
    ///
    /// <para>🚨 That substitution is gone — it lived on a paging fan-out shape no runtime caller
    /// could reach, deleted in #2048 — so an unpinned query stating no limit is unbounded on
    /// Postgres too now. The explicit ceiling below stays anyway, for the reason in the next
    /// paragraph, which never depended on it.</para>
    ///
    /// <para><b>Why a number and not "unbounded".</b> Unbounded is not honoured uniformly (above),
    /// and it cannot be recovered by paging either: the cross-schema fan-out's
    /// <c>ORDER BY n.last_modified DESC</c> is not a total order, so a Skip/Limit loop over it
    /// would silently drop and duplicate rows across pages — worse than one big page. So discovery
    /// states its ceiling EXPLICITLY (every backend honours an explicit <c>limit:</c>) and then
    /// ASSERTS it was not reached. A mesh that genuinely exceeds this many Code nodes gets a loud
    /// discovery failure and the activation-driven sweep — slower, correct, and impossible to
    /// mistake for a content verdict.</para>
    /// </summary>
    internal const int SourceDiscoveryLimit = 25_000;

    /// <summary>
    /// The global fetches whose UNION is every Code node on the mesh. Three queries, not one —
    /// and the reason is the second half of issue #1216, invisible until this ran against a real
    /// partitioned Postgres mesh.
    ///
    /// <para>🚨 <c>nodeType:Code</c> ALONE CANNOT SEE MOST CODE NODES. On the partitioned backend a
    /// node's table is chosen by PATH SEGMENT: anything under a <c>Source/</c> or <c>Test/</c>
    /// segment is written to the per-schema <c>code</c> satellite table, and everything else to
    /// <c>mesh_nodes</c>. Resolving a table from a <c>nodeType:</c> filter is a DIFFERENT map, and
    /// <c>Code</c> is deliberately absent from it — <see cref="SatelliteTableMapping.Defaults"/>
    /// states it outright: "<c>Source</c>/<c>Test</c> are primary code content sharing the
    /// <c>code</c> table (no leading underscore — matched as a path segment, and not
    /// nodeType-resolvable)". So an unpinned <c>nodeType:Code</c> query fans out over every
    /// schema's <c>mesh_nodes</c> and returns ZERO of the Code nodes that live where Code nodes
    /// actually live. Measured on a two-partition PG mesh holding 60 Code nodes: <c>nodeType:Code</c>
    /// returned 2 (both from the static catalog, none from Postgres), while
    /// <c>namespace:*/Source scope:subtree nodeType:Code</c> returned all 60.</para>
    ///
    /// <para>That is what turned "the limit truncated the set" into "169 of 237 types resolved
    /// NOTHING" in production: the cap explains a PARTIAL set, never an empty one. The wildcard
    /// namespace shapes route through <c>PostgreSqlPartitionedMeshQuery.ResolveTable</c>'s
    /// wildcard-namespace branch, which reads the satellite segment out of the <c>namespace LIKE</c>
    /// value and lands on <c>code</c>. The union stays O(1) in the number of pending types — three
    /// queries regardless of whether the mesh has 3 types or 300 — which is the whole point of the
    /// batched pass, and each one is bounded and truncation-checked by <see cref="RunQuery"/>.</para>
    ///
    /// <para>Overlap is free: the results fold into one path-keyed map, and the in-memory matcher
    /// then selects each type's set from it exactly as before.</para>
    ///
    /// <para>🚨 <b>The union's COMPLETENESS is what makes the in-memory match sound</b>, and it rests
    /// on <c>scope:subtree</c> meaning the same thing for a WILDCARD namespace as for a concrete
    /// one. It did not, and that was the residual half of #1216: the wildcard form cannot become a
    /// <c>ParsedQuery.Path</c>, so it is emitted as a <c>namespace LIKE '%/Source'</c> filter and the
    /// scope — which only ever drove a PATH walk — was silently dropped. The fetch then reached only
    /// the Code nodes sitting DIRECTLY in a <c>…/Source</c> folder, and a type whose sources include
    /// a cross-partition <c>shared=@Other/SampleData/Source/Fixtures</c> resolved a PARTIAL set: its
    /// own sources present, that one absent, a convincing <c>CS0103</c> out of Roslyn, and the bake
    /// gate refusing readiness on healthy content. A partial set is strictly worse than an empty
    /// one — the emptiness invariant below cannot see it. <c>QueryParser</c> now widens the wildcard
    /// namespace to self-or-below (<c>WidenWildcardNamespacesToSubtree</c>), which is what lets the
    /// matcher keep serving these queries from the global map instead of re-running them.</para>
    /// </summary>
    private static IReadOnlyList<string> GlobalCodeQueries =>
    [
        // mesh_nodes across every schema, plus every non-Postgres provider (the static catalog).
        // 🚨 `partitions:all` — this fetch IS mesh-wide by design (it collects every Code node the
        // batch may need, for types in any partition) and it must SAY so. Fan-out is opt-in: a
        // storage provider refuses a query that names no partition and did not ask to span them,
        // because a silent cross-schema UNION locks every relation it touches and stalls unrelated
        // pinned reads. The two sibling queries below carry a wildcard `namespace:`, which is the
        // other way of asking; this one has no anchor at all, so it declares the flag.
        $"nodeType:{CodeNodeType.NodeType} {ParsedQuery.CrossPartitionQualifier}",
        // The `code` satellite table across every schema — where a Source/ or Test/ segment puts a
        // Code node, and therefore where nearly all of them are. These match on NAMESPACE, so they
        // cover every Code node BELOW such a folder but not one whose own last segment IS the word
        // (namespace `X/Y` for `X/Y/Source`); `CodeNodeSegmentNameValidator` forbids that name, which
        // is what makes "the union is every Code node" true by construction rather than by luck
        // (issue #1235, part 2).
        $"namespace:*/{CodeNodeType.SourceSubNamespace} scope:subtree nodeType:{CodeNodeType.NodeType}",
        $"namespace:*/{CodeNodeType.TestSubNamespace} scope:subtree nodeType:{CodeNodeType.NodeType}",
    ];

    /// <summary>
    /// ONE batched source-discovery pass for every pending type: instead of each compile issuing
    /// its own source queries (2 × N queries, each against a per-type synced-query cache that can
    /// stall for a 45s heartbeat), a fixed set of global fetches (<see cref="GlobalCodeQueries"/> —
    /// three, independent of the number of types) pulls every Code node once
    /// and each type's source set is selected in memory with the framework's own query matcher
    /// (<see cref="CodeQueryResolver.Matches"/> — the same heuristic release records use to
    /// classify compiled sources). A query the matcher cannot evaluate (free text / exotic
    /// tokens) is run individually against <see cref="IMeshService"/> so semantics never silently
    /// change — the in-memory match handles only the shapes it provably mirrors
    /// (<c>path:</c>/<c>namespace:</c>/<c>scope:</c>/<c>nodeType:Code</c>).
    /// </summary>
    /// <returns>Per-type source lists keyed by type path. A pending type ABSENT from the map had no source set this pass could establish, and must be warmed by activation — never compiled against nothing.</returns>
    public static IObservable<ImmutableDictionary<string, IReadOnlyList<MeshNode>>> ResolveSources(
        IMeshService meshService,
        AccessService? accessService,
        IReadOnlyDictionary<string, NodeTypeDefinition?> definitions,
        IReadOnlyCollection<string> pendingTypePaths,
        ILogger? logger)
        => ResolveSources(
            meshService, accessService, definitions, pendingTypePaths, logger, discovery: null);

    /// <summary>
    /// As <see cref="ResolveSources(IMeshService, AccessService, IReadOnlyDictionary{string, NodeTypeDefinition}, IReadOnlyCollection{string}, ILogger)"/>,
    /// additionally PUBLISHING each pass's chunk timing into <paramref name="discovery"/> so
    /// <c>/health</c> can carry #3704's discriminator instead of leaving it in a log line nobody is
    /// authorised to read.
    ///
    /// <para>🚨 A separate OVERLOAD, deliberately not an extra (even optional) parameter on the
    /// existing one: adding a parameter REPLACES a method's signature, so every assembly already
    /// compiled against the 5-argument form calls a method this build no longer has. That is a
    /// binary break for module bundles built on a previous platform, and the repo's
    /// <c>Public surface (binary compatibility)</c> gate refuses it — the same trap
    /// <c>ContentDegradation</c>'s <c>Discriminator</c> property documents.</para>
    /// </summary>
    /// <param name="meshService">The mesh service the discovery queries run against.</param>
    /// <param name="accessService">Access service, for the system-scoped impersonation.</param>
    /// <param name="definitions">Every type's definition, keyed by type path.</param>
    /// <param name="pendingTypePaths">The types this batch is discovering sources for.</param>
    /// <param name="logger">Logger, or <c>null</c>.</param>
    /// <param name="discovery">Where each pass's timing is published, or <c>null</c> to publish none.</param>
    /// <returns>Per-type source lists keyed by type path. A pending type ABSENT from the map had no source set this pass could establish, and must be warmed by activation — never compiled against nothing.</returns>
    public static IObservable<ImmutableDictionary<string, IReadOnlyList<MeshNode>>> ResolveSources(
        IMeshService meshService,
        AccessService? accessService,
        IReadOnlyDictionary<string, NodeTypeDefinition?> definitions,
        IReadOnlyCollection<string> pendingTypePaths,
        ILogger? logger,
        SourceDiscoveryRegistry? discovery)
    {
        // Expand every pending type's Source + Test queries — the SAME union the compiler's own
        // snapshot consumes (NodeSources / SnapshotSources), so the batch compiles the same set.
        var perType = new List<PendingType>();
        foreach (var typePath in pendingTypePaths)
        {
            definitions.TryGetValue(typePath, out var def);
            var expanded = CodeQueryResolver
                .ExpandAll(def?.Sources, CodeQueryResolver.DefaultSources, typePath)
                .Concat(CodeQueryResolver.ExpandAll(def?.Tests, CodeQueryResolver.DefaultTests, typePath))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var matchable = expanded.Where(IsInMemoryMatchable).ToList();
            var exotic = expanded.Where(q => !IsInMemoryMatchable(q)).ToList();
            perType.Add(new PendingType(
                typePath, matchable, exotic,
                // One half of the invariant's subject: a type that DECLARES source queries is
                // required to resolve a non-empty set. A type that relies on the DEFAULT queries
                // may legitimately own no Code at all (a Configuration-only type is still
                // compilable) — which is why this alone is NOT the subject; see KnownSourceCount.
                DeclaresSources: def?.Sources is { Count: > 0 },
                // The one independent witness for what "zero matches" means: the type's OWN live
                // sources snapshot, maintained by its per-NodeType sources watcher and persisted on
                // the record. Three shapes, all load-bearing and all distinguished here (the same
                // three DynamicTypePreWarmer.ClassifyCompileFailure discriminates):
                //   • EXPLICITLY empty (0)  — corroborates "the sources were deleted" (#1204).
                //   • POPULATED   (n > 0)   — the mesh says this type HAS n source files, so a pass
                //                             that matched none did not establish anything.
                //   • ABSENT      (null)    — no witness either way; behaviour unchanged.
                KnownSourceCount: def?.CurrentSourceVersions?.Count));
        }

        var needsGlobalFetch = perType.Any(t => t.Matchable.Count > 0);
        var exoticQueries = perType
            .SelectMany(t => t.Exotic)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (exoticQueries.Count > 0)
            logger?.LogInformation(
                "BatchBake: {Count} source quer(ies) cannot be matched in memory and run "
                + "individually: {Queries}",
                exoticQueries.Count, string.Join(" | ", exoticQueries));

        // 🚨 System-scoped: source discovery across every partition is framework infrastructure,
        // not a user-attributable read — the same rule as the compiler's own GetSourceCollection.
        //
        // 🚨 RunAsSystem, never `Observable.Using(AccessContextScope.AsSystem, …)` (#1444/#1790):
        // `AsSystem` IS `ImpersonateAsSystem`, and `Using` splits that AsyncLocal store/restore
        // pair across two threads — opened on the subscriber, disposed on whichever IO/response
        // thread the fetch terminates on — so the subscriber stays latched as System. The queries
        // still run impersonated: they are composed and subscribed INSIDE the work factory, which
        // RunAsSystem enters before subscribing and leaves on the way out of that same Subscribe.
        return accessService.RunAsSystem(
                () =>
                {
                    var globalFetch = needsGlobalFetch
                        ? GlobalCodeQueries
                            .Select(q => RunQuery(meshService, q, logger, discovery))
                            .Concat()
                            .Aggregate(
                                ImmutableDictionary<string, MeshNode>.Empty
                                    .WithComparers(StringComparer.OrdinalIgnoreCase),
                                (all, page) => all.SetItems(page))
                        : Observable.Return(ImmutableDictionary<string, MeshNode>.Empty
                            .WithComparers(StringComparer.OrdinalIgnoreCase));

                    // Exotic queries run AFTER the global fetch, one at a time (Concat) — the
                    // rare escape hatch must not fan out against a cold mesh.
                    var exoticFetch = exoticQueries.Count == 0
                        ? Observable.Return(ImmutableDictionary<string, ImmutableDictionary<string, MeshNode>>.Empty)
                        : exoticQueries
                            .Select(q => RunQuery(meshService, q, logger, discovery)
                                .Select(nodes => (Query: q, Nodes: nodes)))
                            .Concat()
                            .ToList()
                            .Select(results => results.ToImmutableDictionary(
                                r => r.Query, r => r.Nodes, StringComparer.Ordinal));

                    // 🚨 THE GLOBAL PASS IS AN OPTIMISATION, NEVER A PRECONDITION. Its three fetches
                    // are mesh-wide by construction — on a partitioned Postgres mesh each one is ONE
                    // UNION ALL over every partition schema — so ONE partition that cannot answer
                    // fails ALL of them, and with them every pending type, including every type whose
                    // sources live in partitions that answer perfectly well. Measured on memex-cloud
                    // (core bf5ac85526, 2026-09-24): on every one of eight boots between 07:12Z and
                    // 08:06Z `nodeType:Code partitions:all` settled at 1586 nodes and the pass was
                    // abandoned ~25 ms later, before the `namespace:*/Source` fetch settled — and
                    // each abandonment cost the boot the activation-driven sweep for ALL of its 38–80
                    // pending types (5–14 minutes per boot; on memex, with #5643's wait deadlock,
                    // hours).
                    //
                    // So a global pass that cannot be TRUSTED — it faulted, it timed out, it hit its
                    // ceiling, or one type's record contradicts it (#3663: then the read is short for
                    // reasons nobody can see, and a PARTIAL set elsewhere is undetectable) — is not
                    // the end of the batch. Every pending type is re-resolved from its OWN anchored
                    // queries (ResolvePerQuery): the queries the compiler runs for it, each pinned to
                    // the partition it names, so a partition that cannot answer takes down exactly
                    // the types that read from it. Those — and only those — leave the batch for the
                    // activation-driven sweep; the rest are still baked directly.
                    return globalFetch
                        .SelectMany(allCode => exoticFetch.Select(exotic => Assemble(perType, allCode, exotic, logger)))
                        .Timeout(DiscoveryBudget)
                        .Catch<ImmutableDictionary<string, IReadOnlyList<MeshNode>>, Exception>(ex =>
                        {
                            logger?.LogWarning(ex,
                                "BatchBake: the GLOBAL source-discovery pass did not establish the "
                                + "source sets ({Reason}) — re-resolving each of the {Count} pending "
                                + "type(s) from its OWN anchored source queries, so only the types "
                                + "whose own queries cannot be answered leave the batch",
                                ex.GetType().Name, perType.Count);
                            return ResolvePerQuery(meshService, perType, logger, discovery);
                        });
                });
    }

    /// <summary>How many of the per-type anchored discovery queries run at once. Each one is pinned
    /// to ONE partition and spends most of its life in <see cref="QueryQuietWindow"/>, so running
    /// them strictly one after another would cost about one second per query for nothing.</summary>
    private const int PerQueryConcurrency = 4;

    /// <summary>
    /// The per-type discovery pass — what the batch does when the global pass cannot be trusted.
    /// Runs every DISTINCT source query the pending types expand to, each against the mesh on its
    /// own (anchored, so pinned to the partition it names), and hands each type the union of ITS
    /// queries' answers. A query that faults, times out or hits its ceiling is recorded as a
    /// failure of THAT query; <see cref="AssemblePerQuery"/> then withholds exactly the types that
    /// depend on it.
    /// </summary>
    private static IObservable<ImmutableDictionary<string, IReadOnlyList<MeshNode>>> ResolvePerQuery(
        IMeshService meshService,
        IReadOnlyList<PendingType> perType,
        ILogger? logger,
        SourceDiscoveryRegistry? discovery)
    {
        var queries = perType
            .SelectMany(t => t.Matchable.Concat(t.Exotic))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (queries.Count == 0)
            return Observable.Return(AssemblePerQuery(
                perType, ImmutableDictionary<string, QueryAnswer>.Empty, logger));

        // ONE deadline for the whole per-type pass, shared by every query — the same budget the
        // global pass has, never one per query: a set of stalled queries must not add up to
        // ceil(queries / concurrency) budgets before the sweep starts. A query still unanswered at
        // the deadline (running or not yet started) fails as ITSELF, so its types alone are withheld.
        return Observable.Defer(() =>
        {
            var deadline = DateTimeOffset.UtcNow + DiscoveryBudget;
            return PerQueryAnswers(meshService, queries, deadline, logger, discovery);
        })
            .Select(answers => AssemblePerQuery(perType, answers, logger));
    }

    private static IObservable<ImmutableDictionary<string, QueryAnswer>> PerQueryAnswers(
        IMeshService meshService,
        IReadOnlyList<string> queries,
        DateTimeOffset deadline,
        ILogger? logger,
        SourceDiscoveryRegistry? discovery)
        => queries
            .Select(q => RunQuery(meshService, q, logger, discovery)
                .Timeout(deadline)
                .Select(nodes => new QueryAnswer(nodes, null))
                // Not a swallow: the fault becomes THIS query's recorded answer, and every type that
                // reads from it is withheld from the batch and named, with this fault, below.
                .Catch<QueryAnswer, Exception>(ex => Observable.Return(new QueryAnswer(null, ex)))
                .Select(answer => (Query: q, Answer: answer)))
            .MergeBounded(PerQueryConcurrency)
            .ToList()
            .Select(answers => answers.ToImmutableDictionary(
                a => a.Query, a => a.Answer, StringComparer.Ordinal));

    /// <summary>One discovery query's outcome: its settled node map, or the fault that stopped it.</summary>
    /// <param name="Nodes">The settled path→node map, or <c>null</c> when the query failed.</param>
    /// <param name="Fault">Why the query produced no map, or <c>null</c> when it settled.</param>
    internal sealed record QueryAnswer(ImmutableDictionary<string, MeshNode>? Nodes, Exception? Fault);

    /// <summary>
    /// 🚨 <b>Per-type assembly: a type joins the batch only when EVERY one of its own queries
    /// answered and the answer is established</b> (<see cref="DiscoveryUnestablished"/>). A type left
    /// out is NOT a verdict — the sweep warms it by activation, exactly as the whole batch used to be
    /// warmed when one partition failed. Pure, so the degradation rule is pinned without a mesh.
    /// </summary>
    /// <param name="perType">The pending types and their expanded queries.</param>
    /// <param name="answers">Each distinct query's outcome, keyed by the query text.</param>
    /// <param name="logger">Logger, or <c>null</c>.</param>
    /// <returns>The established source sets; a pending type ABSENT from the map was not established.</returns>
    internal static ImmutableDictionary<string, IReadOnlyList<MeshNode>> AssemblePerQuery(
        IReadOnlyList<PendingType> perType,
        IReadOnlyDictionary<string, QueryAnswer> answers,
        ILogger? logger)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, IReadOnlyList<MeshNode>>(
            StringComparer.OrdinalIgnoreCase);
        var withheld = ImmutableList<string>.Empty;
        foreach (var pending in perType)
        {
            var matched = ImmutableDictionary<string, MeshNode>.Empty
                .WithComparers(StringComparer.OrdinalIgnoreCase);
            string? failure = null;
            foreach (var q in pending.Matchable.Concat(pending.Exotic))
            {
                if (!answers.TryGetValue(q, out var answer) || answer.Nodes is null)
                {
                    failure = $"its source query '{q}' could not be answered"
                              + (answer?.Fault is { } fault ? $" ({fault.GetType().Name}: {fault.Message})" : "");
                    break;
                }
                matched = matched.SetItems(answer.Nodes);
            }

            if (failure is null
                && DiscoveryUnestablished(matched.Count, pending.DeclaresSources, pending.KnownSourceCount))
                failure = "its own queries resolved an EMPTY set that its record contradicts";

            if (failure is not null)
            {
                withheld = withheld.Add($"{pending.TypePath} — {failure}");
                continue;
            }

            builder[pending.TypePath] = matched.Values
                .OrderBy(n => n.Path, StringComparer.Ordinal)
                .ToImmutableList();
        }

        logger?.LogInformation(
            "BatchBake: per-type source discovery established {Resolved} of {Total} pending type(s) "
            + "from {Queries} anchored queries",
            builder.Count, perType.Count, answers.Count);
        if (!withheld.IsEmpty)
            logger?.LogWarning(
                "BatchBake: {Count} pending type(s) are warmed by ACTIVATION instead of the batch, "
                + "because their source set could not be established — not a content or compile "
                + "verdict: {Types}",
                withheld.Count, string.Join("; ", withheld));
        return builder.ToImmutable();
    }

    /// <summary>
    /// A query the in-memory matcher provably mirrors: every token is <c>path:</c>,
    /// <c>namespace:</c>, <c>scope:</c> or <c>nodeType:Code</c>. Anything else (free text, other
    /// filters) goes to the mesh backend individually — never silently approximated.
    /// </summary>
    internal static bool IsInMemoryMatchable(string expandedQuery)
    {
        var hasLocation = false;
        foreach (var token in expandedQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = token.IndexOf(':');
            if (colon <= 0 || colon == token.Length - 1)
                return false;
            var key = token[..colon];
            var value = token[(colon + 1)..];
            if (key.Equals("path", StringComparison.OrdinalIgnoreCase)
                || key.Equals("namespace", StringComparison.OrdinalIgnoreCase))
            {
                // 🚨 A WILDCARD location is not mirrorable (issue #1235). The matcher is
                // CodeQueryResolver.Matches, which compares locations with a literal
                // path.StartsWith(ns + "/") — it has no glob at all, so `namespace:*/Source`
                // would match NOTHING and the type would resolve a silently partial source
                // set. That is the #1216 failure shape, and the shape this gate exists to
                // prevent: run it against the mesh instead, where the wildcard is understood.
                if (QueryWildcard.ContainsWildcard(value))
                    return false;
                hasLocation = true;
            }
            else if (key.Equals("scope", StringComparison.OrdinalIgnoreCase))
            {
                // The matcher understands children (default) and subtree/descendants only.
                if (!value.Equals("subtree", StringComparison.OrdinalIgnoreCase)
                    && !value.Equals("descendants", StringComparison.OrdinalIgnoreCase)
                    && !value.Equals("children", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else if (key.Equals("nodeType", StringComparison.OrdinalIgnoreCase))
            {
                // The global fetch is nodeType:Code — any other type filter must run for real.
                if (!value.Equals(CodeNodeType.NodeType, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else
                return false;
        }
        // Without a location token the query would match everything under the matcher while the
        // backend applies its own semantics — run it for real.
        return hasLocation;
    }

    /// <summary>
    /// One pending type's discovery inputs, plus the two facts the source-set invariant needs.
    /// </summary>
    /// <param name="TypePath">The NodeType's mesh path.</param>
    /// <param name="Matchable">Expanded queries the in-memory matcher provably mirrors.</param>
    /// <param name="Exotic">Expanded queries that must run against the mesh individually.</param>
    /// <param name="DeclaresSources">The type declares its OWN source queries (not the defaults).</param>
    /// <param name="KnownSourceCount">
    /// How many source files the type's OWN persisted snapshot
    /// (<see cref="NodeTypeDefinition.CurrentSourceVersions"/>) records — <c>0</c> is independent
    /// corroboration that "no matches" is the mesh's real answer, a positive value is independent
    /// evidence that it is NOT, and <c>null</c> (absent snapshot) is no evidence either way.
    /// </param>
    internal sealed record PendingType(
        string TypePath,
        IReadOnlyList<string> Matchable,
        IReadOnlyList<string> Exotic,
        bool DeclaresSources,
        int? KnownSourceCount);

    /// <summary>
    /// Raised when the batched discovery pass cannot be TRUSTED to have established the source
    /// sets. It fails the WHOLE batch on purpose: <see cref="DynamicTypePreWarmer"/> catches it and
    /// falls back to the activation-driven sweep for the entire run.
    ///
    /// <para>🚨 The alternative — letting a starved pass produce per-type verdicts — is issue #1216.
    /// An empty source set classifies as <see cref="PreWarmStatus.NoSources"/>, which is
    /// DELIBERATELY non-gating (it means "the content was deleted", #1204), so a discovery bug wore
    /// the costume of content breakage: 169 of 237 types "content-broken", nothing refusing
    /// readiness, and on an ungated pod a fleet of empty assemblies would have been baked and
    /// stamped as good. A verdict about code requires a source set you actually established;
    /// anything less is "I don't know", and "I don't know" must never look like an answer.</para>
    /// </summary>
    internal sealed class SourceDiscoveryFailedException(string message) : Exception(message);

    /// <summary>
    /// One mesh query, chunk-accumulated to a settled path→node map: fold every
    /// <see cref="QueryResultChange{T}"/> (the compiler's own pure fold,
    /// <see cref="NodeCompileShaping.ApplyQueryChange"/>) and treat a
    /// <see cref="QueryQuietWindow"/> of silence as completion — a bare <c>Take(1)</c> on a
    /// chunked Initial would hand the compiler a PARTIAL source set, which compiles wrong.
    ///
    /// <para>🚨 The query carries an EXPLICIT <see cref="SourceDiscoveryLimit"/> — stated in the
    /// query TEXT as well as on the request, because the Postgres cross-schema fan-out reads only
    /// <see cref="ParsedQuery.Limit"/> and never <see cref="MeshQueryRequest.Limit"/> — and the
    /// result is then CHECKED against it. Reaching the ceiling means the set may be truncated, and
    /// a truncated source set compiles wrong in the most convincing possible way (see #1218: a
    /// starved source set produces a genuine-looking CS0246 that the bake gate reads as an image
    /// regression). So a full page is a discovery FAILURE, never a result.</para>
    /// </summary>
    private static IObservable<ImmutableDictionary<string, MeshNode>> RunQuery(
        IMeshService meshService, string query, ILogger? logger,
        SourceDiscoveryRegistry? discovery)
    {
        // Last `limit:` wins in QueryParser, so appending overrides an author-supplied one. That is
        // intended: a `limit:` inside a NodeType's source query truncates the set the compiler is
        // handed, which is never what the author meant, and the ceiling below is far larger anyway.
        if (query.Contains("limit:", StringComparison.OrdinalIgnoreCase))
            logger?.LogWarning(
                "BatchBake: source query '{Query}' carries its own limit: — discovery overrides it "
                + "with {Limit}, because a truncated source set compiles WRONG", query, SourceDiscoveryLimit);
        var bounded = $"{query} limit:{SourceDiscoveryLimit}";
        return Observable.Defer(() =>
        {
            // Per-SUBSCRIPTION state, created here rather than captured from outside: two
            // concurrent discoveries of the same query text must not fold their chunk timings
            // together, and nothing here is static (#3704).
            var chunks = new ChunkTiming();
            var silent = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);
            // Rows the merge left out of the frame; they count against the ceiling below.
            var omitted = 0;
            return Observable
                // 🚨 .AsSystem() — batch-bake source discovery is framework infrastructure, not a
                // user-scoped read, and this Defer's subscription does not carry the caller's ambient
                // identity. Unstamped it would resolve as Anonymous and hand the compiler a silently
                // TRUNCATED source set, which "compiles WRONG" exactly as the limit: note above warns.
                // Declared on the request so no scheduler hop can lose it. See
                // Doc/Architecture/QueryIdentity.
                .Defer(() => meshService.Query<MeshNode>(new MeshQueryRequest
                {
                    Query = bounded,
                    Limit = SourceDiscoveryLimit,
                }.AsSystem()))
                .Do(chunks.Observe)
                // 🚨 A FLOOR IS NOT A SOURCE SET. A frame naming SilentProviders was answered over
                // reads that did not complete — a provider that never answered, or one that caught a
                // partition's read fault, dropped those rows and emitted what survived
                // (SnapshotIncomplete, folded into SilentProviders by the fan-in). Folded as an
                // answer it hands the compiler a PARTIAL set, which compiles wrong in the most
                // convincing way (#1218). Recorded per subscription, then refused below.
                .Do(change =>
                {
                    if (change.SilentProviders is { Count: > 0 } s)
                        silent = silent.Union(s);
                    omitted += change.OmittedRows;
                })
                .Scan(
                    ImmutableDictionary<string, MeshNode>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase),
                    NodeCompileShaping.ApplyQueryChange)
                .Throttle(QueryQuietWindow)
                .Take(1)
                .Do(nodes => chunks.Report(logger, bounded, nodes.Count, QueryQuietWindow, discovery))
                .SelectMany(nodes => !silent.IsEmpty
                    ? Observable.Throw<ImmutableDictionary<string, MeshNode>>(
                        new SourceDiscoveryFailedException(
                            $"source discovery query '{bounded}' settled at {nodes.Count} node(s) over a "
                            + $"snapshot provider(s) [{string.Join(", ", silent.Order(StringComparer.Ordinal))}] "
                            + "did not complete, so it is a FLOOR, not a source set"))
                    : nodes.Count + omitted < SourceDiscoveryLimit
                    ? Observable.Return(nodes)
                    : Observable.Throw<ImmutableDictionary<string, MeshNode>>(
                        new SourceDiscoveryFailedException(
                            $"source discovery query '{bounded}' returned {nodes.Count} node(s) — its own "
                            + $"ceiling of {SourceDiscoveryLimit}, so the source set may be TRUNCATED and "
                            + "no compile driven from it would be a verdict about the code")));
        });
    }

    /// <summary>
    /// 🚨 <b>The discriminating measurement #3704 asks for, taken where the fold happens.</b>
    ///
    /// <para>On 2026-09-08 00:31:22Z one boot of memex resolved a source-discovery set <b>91 Code
    /// nodes short</b> (1145 against 1236/1237/1241 on the same portal, three of them on the same
    /// image), and content grows monotonically across that window — so it was a truncation, not a
    /// smaller mesh. Two mechanisms could produce it and nothing recorded enough to tell them
    /// apart:</para>
    ///
    /// <list type="number">
    /// <item><b>The completion rule.</b> <see cref="RunQuery"/> decides a chunked query has
    /// finished answering from <see cref="QueryQuietWindow"/> of silence, because
    /// <c>QueryResultChange&lt;T&gt;</c> carries no terminal marker — there is no
    /// "the initial set is complete" for any reader of that protocol. A chunk gap wider than the
    /// window silently ends the fold and hands the compiler a short map.</item>
    /// <item><b>An upstream shortfall</b> — the providers simply returned less, in which case the
    /// window is innocent and the search moves to what answered.</item>
    /// </list>
    ///
    /// <para><b>What this records, per query and per subscription:</b> how many
    /// <c>QueryResultChange</c> events were folded, what each contributed, and the LARGEST
    /// inter-chunk gap. That is the whole discriminator: a largest gap approaching the window
    /// indicts the completion rule; all-small gaps exonerate it and point upstream. Both readings
    /// are printed on every pass, so the next short read explains itself instead of being compared
    /// against neighbouring boots by hand.</para>
    ///
    /// <para>🚨 It deliberately does NOT widen the window, add a retry, or change what a short pass
    /// concludes. #3698 already made a short pass cost the batch rather than a rollout; widening a
    /// bound to make a symptom rarer while the mechanism is unmeasured is the band-aid this
    /// repository refuses. The fix waits on this number.</para>
    ///
    /// <para>Instance state, created per subscription inside the <c>Defer</c> — never static, and
    /// the per-chunk counts are an <see cref="System.Collections.Immutable.ImmutableList{T}"/>
    /// (fully qualified: <c>System.Reactive</c> ships one of the same name, and a bare cref is a
    /// <c>CS0419</c> under -warnaserror). Timing is
    /// <see cref="Stopwatch"/> ticks, not <c>DateTime</c>: the quantity is an interval.</para>
    /// </summary>
    internal sealed class ChunkTiming
    {
        /// <summary>Enough per-chunk counts to see the shape without turning a log line into a
        /// page. A pass that exceeds it says so and keeps the count and the largest gap, which are
        /// the two figures the verdict actually rests on.</summary>
        private const int MaxRecordedCounts = 48;

        private readonly Func<long> clock;
        private readonly long startedTicks;
        private long lastTicks;
        private long largestGapTicks;
        private int chunks;
        private int items;
        private ImmutableList<int> counts = ImmutableList<int>.Empty;

        /// <summary>
        /// <paramref name="clock"/> is <see cref="Stopwatch.GetTimestamp"/> in production and a
        /// supplied tick source in a test — the same seam <c>RestartDeferredBy</c> uses for the
        /// roll floor. It exists so the rule below can be pinned as a TRUTH TABLE rather than by
        /// sleeping through a real inter-chunk gap: a test that waits out half a second to observe
        /// a timing verdict measures the runner as much as the rule.
        /// </summary>
        /// <param name="clock">Monotonic tick source; defaults to <see cref="Stopwatch"/>.</param>
        internal ChunkTiming(Func<long>? clock = null)
        {
            this.clock = clock ?? Stopwatch.GetTimestamp;
            startedTicks = this.clock();
            lastTicks = startedTicks;
        }

        /// <summary>Folds one change's timing and size. Called from the query's own emission
        /// sequence, which is serial, so no gate is needed or wanted.</summary>
        internal void Observe(QueryResultChange<MeshNode> change)
        {
            var now = clock();
            var gap = now - lastTicks;
            if (chunks > 0 && gap > largestGapTicks)
                largestGapTicks = gap;
            lastTicks = now;
            chunks++;
            var count = change.Items?.Count ?? 0;
            items += count;
            if (counts.Count < MaxRecordedCounts)
                counts = counts.Add(count);
        }

        /// <summary>Prints the measurement, and says which way it points.</summary>
        internal void Report(
            ILogger? logger, string query, int settled, TimeSpan window,
            SourceDiscoveryRegistry? discovery = null)
        {
            var largestGapMs = Ms(largestGapTicks);
            var elapsedMs = Ms(clock() - startedTicks);
            var windowMs = window.TotalMilliseconds;
            var share = windowMs > 0 ? largestGapMs / windowMs * 100 : 0;

            // 🚨 PUBLISHED BEFORE the logger short-circuit, and deliberately not behind it (#3704).
            // The measurement's whole problem was that it existed only in a log, on a fleet where
            // log access is break-glass; making the publication depend on a logger being present
            // would rebuild that dependency one layer down.
            discovery?.Record(new SourceDiscoveryPass(
                query, settled, chunks, items, elapsedMs, largestGapMs, windowMs,
                DateTimeOffset.UtcNow));

            if (logger is null)
                return;
            var shape = counts.Count < chunks
                ? string.Join(",", counts) + $",… ({chunks - counts.Count} more)"
                : string.Join(",", counts);

            logger.LogInformation(
                "BatchBake: source discovery query '{Query}' settled at {Settled} node(s) from "
                + "{Chunks} change(s) ({Items} item(s) delivered) in {ElapsedMs}ms. Largest "
                + "inter-chunk gap {GapMs}ms = {Share}% of the {WindowMs}ms completion window. "
                + "Per-chunk: [{Shape}].",
                query, settled, chunks, items, elapsedMs,
                largestGapMs.ToString("F0"), share.ToString("F0"), windowMs.ToString("F0"), shape);

            // 🚨 The line that makes the next short read self-explaining. The threshold picks the
            // LEVEL only — every number above is printed unconditionally, so a reader never depends
            // on where it sits. It lives on SourceDiscoveryRegistry so the LOG line and the /health
            // verdict can never drift apart and disagree about the same pass.
            if (share >= SourceDiscoveryRegistry.GapShareWarnPercent)
                logger.LogWarning(
                    "BatchBake: source discovery query '{Query}' had an inter-chunk gap of {GapMs}ms "
                    + "against a {WindowMs}ms completion window ({Share}%). A gap WIDER than that "
                    + "window ends the fold early and hands the compiler a short source map — the "
                    + "mechanism named in #3704, where one boot resolved 91 Code nodes short. This "
                    + "pass settled at {Settled} node(s); compare it with the neighbouring boots on "
                    + "THIS portal before concluding.",
                    query, largestGapMs.ToString("F0"), windowMs.ToString("F0"),
                    share.ToString("F0"), settled);
        }

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>
    /// Select each type's source set from the batched fetches, then ASSERT the pass actually
    /// established them (see <see cref="SourceDiscoveryFailedException"/>).
    /// </summary>
    private static ImmutableDictionary<string, IReadOnlyList<MeshNode>> Assemble(
        IReadOnlyList<PendingType> perType,
        ImmutableDictionary<string, MeshNode> allCode,
        ImmutableDictionary<string, ImmutableDictionary<string, MeshNode>> exoticResults,
        ILogger? logger)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, IReadOnlyList<MeshNode>>(
            StringComparer.OrdinalIgnoreCase);
        // Types whose source queries resolved to NOTHING while the mesh's own record says they have
        // sources. Discovery cannot tell such a type apart from a broken pass, so it refuses to
        // answer for the whole batch rather than guess per type. See DiscoveryUnestablished.
        var unestablished = new List<string>();
        foreach (var pending in perType)
        {
            var matched = new Dictionary<string, MeshNode>(StringComparer.OrdinalIgnoreCase);
            if (pending.Matchable.Count > 0)
                foreach (var (path, node) in allCode)
                    if (CodeQueryResolver.Matches(path, pending.Matchable))
                        matched[path] = node;
            foreach (var q in pending.Exotic)
                if (exoticResults.TryGetValue(q, out var nodes))
                    foreach (var (path, node) in nodes)
                        matched[path] = node;

            if (DiscoveryUnestablished(matched.Count, pending.DeclaresSources, pending.KnownSourceCount))
                unestablished.Add(pending.TypePath);

            // Deterministic order: the compiler concatenates the files into one syntax tree, so
            // any order compiles identically — but a stable order keeps artifacts reproducible.
            builder[pending.TypePath] = matched.Values
                .OrderBy(n => n.Path, StringComparer.Ordinal)
                .ToList();
        }

        logger?.LogInformation(
            "BatchBake: source discovery resolved {CodeNodes} Code node(s) into source sets for "
            + "{Types} pending type(s) in one pass",
            allCode.Count, builder.Count);

        if (unestablished.Count > 0)
        {
            // 🚨 LOUD, and naming every type — this is the line that would have made #1216 obvious
            // on the first production run instead of reading as "169 types are content-broken".
            logger?.LogWarning(
                "BatchBake: source discovery resolved an EMPTY source set for {Count} type(s) whose "
                + "own record says they HAVE sources (or that declare source queries), with no "
                + "explicitly-empty source snapshot to corroborate the emptiness: {Types}. That is a "
                + "DISCOVERY failure, not a content verdict — abandoning the batch for the "
                + "activation-driven sweep rather than compiling anything against nothing.",
                unestablished.Count, string.Join(", ", unestablished));
            throw new SourceDiscoveryFailedException(
                $"{unestablished.Count} pending type(s) resolved an EMPTY source set with no "
                + $"corroborating empty snapshot: {string.Join(", ", unestablished)}");
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// 🚨 <b>THE source-set invariant: did this pass ESTABLISH the type's source set, or merely
    /// fail to find it?</b> True when the answer is "I don't know" and the batch must be abandoned
    /// for the activation-driven sweep.
    ///
    /// <para>The discriminator is a POSITIVE witness, never the absence of one. A resolved set of
    /// zero is ambiguous by itself — it is the same reading for "this type owns no Code" and for
    /// "the discovery pass came back short" — so the type's own persisted snapshot
    /// (<see cref="NodeTypeDefinition.CurrentSourceVersions"/>, written by its per-NodeType sources
    /// watcher) is asked what the mesh believes:</para>
    /// <list type="bullet">
    ///   <item><paramref name="knownSourceCount"/> <c>== 0</c> — the mesh agrees there are none.
    ///     Established, and deliberately so: this is the #1204 deleted-content shape, which must
    ///     classify as <see cref="PreWarmStatus.NoSources"/> and must NOT gate a rollout.</item>
    ///   <item><paramref name="knownSourceCount"/> <c>&gt; 0</c> — the mesh says this type HAS that
    ///     many source files. A pass that matched none of them contradicts the record, and a
    ///     contradiction is not a verdict about the code.</item>
    ///   <item><c>null</c> — no snapshot at all (a type that has never been watched). No witness
    ///     either way, so only <paramref name="declaresSources"/> can speak.</item>
    /// </list>
    ///
    /// <para>🚨 <b><paramref name="declaresSources"/> ALONE was the hole, and it is issue #3663.</b>
    /// The invariant used to read <c>matched == 0 &amp;&amp; declaresSources &amp;&amp; !knownDeleted</c>,
    /// which switched the whole check OFF for every type that uses the DEFAULT source queries
    /// (<c>namespace:{path}/Source scope:subtree nodeType:Code</c>) — i.e. for very nearly the entire
    /// population of a real mesh, exactly as
    /// <see cref="DynamicTypePreWarmer.ClassifyCompileFailure"/> already had to be corrected to say
    /// (#1391: "an empty <c>Sources</c> does not mean configuration-only — it means uses the DEFAULT
    /// queries"). The same mistake sat here, in the opposite direction, and it turned a short
    /// discovery read into a production readiness stall.</para>
    ///
    /// <para><b>Measured, 2026-09-08 00:31:22Z, memex.systemorph.com.</b> One boot's batched pass
    /// resolved <b>1145</b> Code nodes where the six neighbouring boots on the same portal — three
    /// of them on the SAME image — resolved 1236, 1236, 1237, 1237, 1241, 1241. The four NodeTypes
    /// of the <c>Doc</c> partition (<c>…/BusinessRules/Cession</c>,
    /// <c>…/PythonPandasNode/PandasExplorer</c>, <c>…/SocialMedia/Post</c>, <c>…/SocialMedia/Profile</c>)
    /// matched ZERO sources, all four use the default queries, and all four carry a populated
    /// <c>CurrentSourceVersions</c>. Roslyn was handed the generated provider file alone and emitted
    /// a completely genuine-looking <c>CS0246 'CessionData' could not be found</c> about each type's
    /// OWN declared types; the bake gate read four regressions and refused readiness for the
    /// startup probe's full 3-hour budget (1080 × 10 s) until the kubelet restarted the container
    /// and the next pass came back complete. With this witness consulted, that pass answers "I don't
    /// know" and the sweep re-resolves per type instead of condemning the image.</para>
    ///
    /// <para>🚨 It cannot launder a real regression. A type whose sources are present resolves them,
    /// so <paramref name="matchedCount"/> is non-zero and this returns false — the compile runs and
    /// a genuine failure gates exactly as before.</para>
    /// </summary>
    /// <param name="matchedCount">How many Code nodes this pass selected for the type.</param>
    /// <param name="declaresSources">The type declares its OWN source queries.</param>
    /// <param name="knownSourceCount">
    /// <see cref="NodeTypeDefinition.CurrentSourceVersions"/><c>?.Count</c> — see above.
    /// </param>
    internal static bool DiscoveryUnestablished(
        int matchedCount, bool declaresSources, int? knownSourceCount)
        => matchedCount == 0
           && knownSourceCount != 0
           && (declaresSources || knownSourceCount > 0);

    /// <summary>
    /// Compile ONE pending type directly — no hub activation, no compile-watcher settle — then
    /// write the same artifacts the activation path writes: the release record
    /// (<see cref="NodeTypeBuildState.TryCreateReleaseNode"/> — bounded, best-effort, same
    /// helper) and the compile-state stamps
    /// (<see cref="NodeTypeCompilationHelpers.ApplyCompileSuccess"/> /
    /// <see cref="NodeTypeCompilationHelpers.ApplyCompileFailure"/> — the shared field-set),
    /// storage-level under System identity. Emits exactly one <see cref="PreWarmOutcome"/> with
    /// the activation path's status vocabulary; never throws.
    ///
    /// <para>🚨 <b>It compiles the definition the mesh holds WHEN IT COMPILES</b>, not the one the
    /// sweep enumerated (see <see cref="CurrentCompileInput"/>). The two differ whenever a module
    /// update lands during the sweep, and compiling the enumerated one against a source set resolved
    /// later hands Roslyn a tear of two contents — measured on memex.systemorph.com 2026-09-11, where
    /// the Hosting 1.15 definition of <c>Hosting/Issue</c> (no <c>shared=</c> entry) was compiled
    /// over its 1.16 source files and <c>CS0103 'ObservationQueries'</c> held a rollout for ~30
    /// minutes.</para>
    /// </summary>
    public static IObservable<PreWarmOutcome> BakeOne(
        IMessageHub mesh,
        MeshNode typeNode,
        IReadOnlyList<MeshNode> sources,
        TimeSpan budget,
        ILogger? logger)
        => Observable.Defer(() =>
        {
            // 🚨 ONE deadline for the whole type — the re-read, any re-resolution, the compile and
            // the stamp together. The sweep calls this sequentially with no outer bound, so giving
            // the compile a second full budget after the re-read would let one slow read double
            // the documented per-type budget across the whole rollout (#4051 review). Only the time
            // that is LEFT reaches the compile.
            var deadline = DateTimeOffset.UtcNow + budget;
            return CurrentCompileInput(mesh, typeNode, sources, deadline, logger)
                .SelectMany(input =>
                {
                    if (input.Settled is { } settled)
                        return Observable.Return(settled);
                    var remaining = deadline - DateTimeOffset.UtcNow;
                    return remaining > TimeSpan.Zero
                        ? BakeResolved(mesh, input.Node, input.Sources, remaining, logger)
                        : Observable.Return(new PreWarmOutcome(typeNode.Path, PreWarmStatus.TimedOut,
                            "the per-type budget was spent establishing the compile input — not evaluated"));
                });
        });

    /// <summary>
    /// What <see cref="BakeOne"/> compiles: ONE definition and the source set ITS OWN queries select —
    /// or, in <paramref name="Settled"/>, the outcome that stands INSTEAD of a compile, because the
    /// type is gone or no input could be vouched for.
    /// </summary>
    internal sealed record CompileInput(
        MeshNode Node, IReadOnlyList<MeshNode> Sources, PreWarmOutcome? Settled = null);

    /// <summary>
    /// 🚨 <b>The compile input, re-established at the moment of the compile.</b>
    ///
    /// <para>The sweep enumerates every definition ONCE, at its start, and the batched discovery
    /// pass resolves source sets from those enumerated definitions some time later; a sequential
    /// bake of ~200 types then reaches each type minutes after that. A module update landing inside
    /// that window moves the definition AND its files, and pairing the enumerated definition with
    /// the later files is neither the old content nor the new one. On memex.systemorph.com
    /// (2026-09-11, a pod started 18:50Z) Hosting 1.16 landed between 18:53:04Z and 18:53:55Z: the
    /// sweep had enumerated <c>Hosting/Issue</c> at v458 — no declared sources — and compiled it
    /// ~18:55Z over a set that already held the 1.16 <c>FleetWatch</c>, which calls the
    /// <c>ObservationQueries</c> file the 1.16 definition pulls in through <c>shared=</c>.</para>
    ///
    /// <para>So the type's row is read again — through the same storage read the compile stamp uses
    /// (<see cref="BuildStamp"/>), never a point read through the routing, which on a type a sync
    /// has just pruned would open the storm-breaker — and the CURRENT row is compiled. The batch's
    /// pre-resolved set is reused only when BOTH witnesses say it is still the set: the row declares
    /// the very queries the batch resolved it with, and the row's own source-version record
    /// (<see cref="NodeTypeDefinition.CurrentSourceVersions"/>, kept by the per-NodeType sources
    /// watcher) either is absent or names exactly the versions the batch holds. Otherwise the sources
    /// are resolved again from the current queries (<see cref="ResolveDeclared"/>), and the row is
    /// read once more afterwards: a definition that moved AGAIN while its sources were being
    /// resolved is not compiled.</para>
    ///
    /// <para>🚨 <b>What this does NOT establish</b>: an atomic snapshot. Neither a row read nor a
    /// query is a transaction, and the version record lags the files by the watcher's own latency,
    /// so a source edited in the last instant before the compile can still be compiled at its earlier
    /// version. That residue is self-healing — <see cref="NodeTypeDefinition.CompiledSources"/>
    /// records what was compiled, the watcher's newer record then reads dirty, and the type rebuilds
    /// — and a verdict it produces is the one #1214's recovery watch already exists for.</para>
    ///
    /// <para>Every "I don't know" is a NON-verdict, never a compile of a pair nobody can vouch for:
    /// a re-read that faults or runs out of budget, a row that no longer reads as a
    /// <see cref="NodeTypeDefinition"/>, a current source set that cannot be established, and a
    /// definition that moved again are all <see cref="PreWarmStatus.TimedOut"/> ("not evaluated").
    /// A row absent from storage is confirmed by a LISTING
    /// (<see cref="DynamicTypePreWarmer.TypeNodeExists"/>) and then reported
    /// <see cref="PreWarmStatus.Removed"/> WITHOUT a compile or a stamp — the stamp's
    /// insert-if-absent would otherwise re-create the type its repository just pruned. A listing that
    /// still names the type (a definition this storage does not hold) compiles the enumerated input,
    /// exactly as before this re-read existed.</para>
    /// </summary>
    internal static IObservable<CompileInput> CurrentCompileInput(
        IMessageHub mesh,
        MeshNode enumerated,
        IReadOnlyList<MeshNode> resolved,
        DateTimeOffset deadline,
        ILogger? logger)
    {
        var storage = mesh.ServiceProvider.GetService<IStorageAdapter>();
        var meshService = mesh.ServiceProvider.GetService<IMeshService>();
        // A host with nothing to re-read from: the input is the enumerated one, exactly as before.
        if (storage is null || meshService is null)
            return Observable.Return(new CompileInput(enumerated, resolved));

        var options = mesh.JsonSerializerOptions;
        var typePath = enumerated.Path;
        var enumeratedQueries = DeclaredQueries(
            enumerated.ContentAs<NodeTypeDefinition>(options, logger), typePath);

        CompileInput NotEvaluated(string why) => new(enumerated, [],
            new PreWarmOutcome(typePath, PreWarmStatus.TimedOut, why + " — not evaluated"));

        return ReadRow(storage, typePath, options, deadline, logger)
            .SelectMany(row =>
            {
                if (row.Fault is { } fault)
                    return Observable.Return(NotEvaluated(
                        $"'{typePath}' could not be re-read before its compile "
                        + $"({fault.GetType().Name}: {fault.Message})"));

                if (row.Stored is null)
                    return DynamicTypePreWarmer.TypeNodeExists(mesh, typePath, logger)
                        .Timeout(deadline)
                        // A listing that cannot answer keeps the type PRESENT — the direction that
                        // never launders a real verdict (TypeNodeExists' own rule).
                        .Catch<bool, Exception>(_ => Observable.Return(true))
                        .Select(exists => exists
                            ? new CompileInput(enumerated, resolved)
                            : new CompileInput(enumerated, [], new PreWarmOutcome(
                                typePath, PreWarmStatus.Removed,
                                "the NodeType definition no longer exists — pruned during the sweep, so it "
                                + "was neither compiled nor stamped (a stamp would have re-created it)")));

                if (row.Definition is null)
                    return Observable.Return(NotEvaluated(
                        $"'{typePath}' no longer reads as a NodeTypeDefinition"));

                // Typed content, always: the compiler takes the self-definition branch only for a
                // NodeTypeDefinition, and a row served as raw JSON would otherwise be compiled as an
                // instance of the meta-type.
                var current = row.Stored with { Content = row.Definition };
                var queriesMoved = !DeclaredQueries(row.Definition, typePath).SetEquals(enumeratedQueries);
                if (!queriesMoved && VersionRecordAgrees(row.Definition, resolved))
                    return Observable.Return(new CompileInput(current, resolved));

                logger?.LogInformation(
                    "BatchBake: re-resolving the sources of {TypePath} before its compile — {Why} "
                    + "(enumerated v{Enumerated}, current v{Current})",
                    typePath,
                    queriesMoved
                        ? "its declared source queries moved since the sweep enumerated it"
                        : "its own source-version record disagrees with the batch's set",
                    enumerated.Version, row.Stored.Version);

                return ResolveDeclared(
                        meshService, mesh.ServiceProvider.GetService<AccessService>(),
                        row.Definition, typePath, deadline, logger)
                    .SelectMany(set => ReadRow(storage, typePath, options, deadline, logger)
                        .Select(again => again is { Stored: { } stored, Definition: { } latest }
                                         && SameCompileDefinition(latest, row.Definition, typePath, options)
                            ? new CompileInput(stored with { Content = latest }, set)
                            : NotEvaluated(
                                $"'{typePath}' could not be confirmed unchanged after its sources were "
                                + "resolved (it moved again, or its re-read failed)")))
                    .Catch<CompileInput, Exception>(ex => Observable.Return(NotEvaluated(
                        $"the definition of '{typePath}' moved during the bake and the source set its "
                        + $"current queries select could not be established ({ex.GetType().Name}: {ex.Message})")));
            });
    }

    /// <summary>One storage read of a type row: the row, its definition, or why neither is known.</summary>
    private sealed record Row(MeshNode? Stored, NodeTypeDefinition? Definition, Exception? Fault);

    private static IObservable<Row> ReadRow(
        IStorageAdapter storage, string typePath, JsonSerializerOptions options,
        DateTimeOffset deadline, ILogger? logger)
        => Observable.Defer(() => storage.Read(typePath, options))
            .Take(1)
            .Timeout(deadline)
            .Select(stored => new Row(stored, stored?.ContentAs<NodeTypeDefinition>(options, logger), null))
            .DefaultIfEmpty(new Row(null, null, null))
            .Catch<Row, Exception>(ex => Observable.Return(new Row(null, null, ex)));

    /// <summary>
    /// The expanded Source + Test queries a definition declares — the SAME expansion
    /// <see cref="ResolveSources(IMeshService, AccessService, IReadOnlyDictionary{string, NodeTypeDefinition}, IReadOnlyCollection{string}, ILogger)"/>
    /// and the compiler apply, so "the queries moved" means exactly "a different set would be selected".
    /// </summary>
    private static ImmutableHashSet<string> DeclaredQueries(NodeTypeDefinition? def, string typePath) =>
        CodeQueryResolver
            .ExpandAll(def?.Sources, CodeQueryResolver.DefaultSources, typePath)
            .Concat(CodeQueryResolver.ExpandAll(def?.Tests, CodeQueryResolver.DefaultTests, typePath))
            .ToImmutableHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether the row's own source-version record allows the batch's set to stand: absent (no
    /// witness — nothing contradicts the set, as before), or naming exactly the paths and versions
    /// the set holds (<see cref="NodeTypeDefinition.SourceVersionOf"/>, the rule both snapshots use).
    /// </summary>
    private static bool VersionRecordAgrees(NodeTypeDefinition current, IReadOnlyList<MeshNode> set)
    {
        if (current.CurrentSourceVersions is not { } record)
            return true;
        var nodes = set.Where(n => !string.IsNullOrEmpty(n.Path)).ToList();
        return record.Count == nodes.Count
            && nodes.All(n => record.TryGetValue(n.Path!, out var version)
                              && version == NodeTypeDefinition.SourceVersionOf(n));
    }

    /// <summary>
    /// Whether two definitions hand the compiler the same input: the same source queries, the same
    /// <see cref="NodeTypeDefinition.Configuration"/> and the same content collections. Stamp fields
    /// (status, versions, coordinates) move constantly and are deliberately not compared.
    /// </summary>
    private static bool SameCompileDefinition(
        NodeTypeDefinition a, NodeTypeDefinition b, string typePath, JsonSerializerOptions options) =>
        DeclaredQueries(a, typePath).SetEquals(DeclaredQueries(b, typePath))
        && string.Equals(a.Configuration, b.Configuration, StringComparison.Ordinal)
        && string.Equals(
            JsonSerializer.Serialize(a.ContentCollections, options),
            JsonSerializer.Serialize(b.ContentCollections, options),
            StringComparison.Ordinal);

    /// <summary>
    /// One type's source set from its OWN declared queries, each run through <see cref="RunQuery"/>
    /// (bounded, truncation-checked, System-scoped) — the per-type counterpart of the batch pass,
    /// held to the same <see cref="DiscoveryUnestablished"/> invariant and to the type's deadline.
    /// </summary>
    private static IObservable<IReadOnlyList<MeshNode>> ResolveDeclared(
        IMeshService meshService,
        AccessService? accessService,
        NodeTypeDefinition def,
        string typePath,
        DateTimeOffset deadline,
        ILogger? logger)
    {
        var queries = DeclaredQueries(def, typePath).Order(StringComparer.Ordinal).ToList();
        return accessService.RunAsSystem(
                () => queries
                    .Select(q => RunQuery(meshService, q, logger, discovery: null))
                    .Concat()
                    .Aggregate(
                        ImmutableDictionary<string, MeshNode>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase),
                        (all, page) => all.SetItems(page)))
            .Timeout(deadline)
            .SelectMany(all => DiscoveryUnestablished(
                    all.Count, def.Sources is { Count: > 0 }, def.CurrentSourceVersions?.Count)
                ? Observable.Throw<IReadOnlyList<MeshNode>>(new SourceDiscoveryFailedException(
                    $"the source queries of '{typePath}' resolved an EMPTY set with no corroborating "
                    + "empty snapshot"))
                : Observable.Return<IReadOnlyList<MeshNode>>(all.Values
                    .OrderBy(n => n.Path, StringComparer.Ordinal)
                    .ToList()));
    }

    /// <summary>
    /// <see cref="BakeOne"/> once its input is settled: the compile, the stamp and the outcome.
    /// </summary>
    private static IObservable<PreWarmOutcome> BakeResolved(
        IMessageHub mesh,
        MeshNode typeNode,
        IReadOnlyList<MeshNode> sources,
        TimeSpan budget,
        ILogger? logger)
    {
        var typePath = typeNode.Path;

        // 🚨 A COMPILE THAT CANNOT CONVERGE IS NOT ATTEMPTED AGAIN (issue #3903).
        //
        // This driver decides what to build from a STORE PROBE, not from the record
        // (NodeTypeBakeStatus.ClassifyDetailed), and its first branch maps CompilationStatus.Error
        // to BakeState.PreviouslyBroken ⇒ NeedsBake. That is right for a type broken by an image:
        // a new image is exactly the input that could fix it, so it earns a fresh attempt on every
        // boot. It is wrong for the one shape where no image can be the answer — a type whose own
        // declared source query matches NOTHING on this mesh, so the symbols Roslyn cannot resolve
        // live in nodes that are not here. Measured on memex.meshweaver.cloud: rbuergi/OperationRequest
        // burned a full Roslyn compile on every pod boot from 2026-09-06, produced the identical
        // CS0246/CS1061 every time, and nothing anywhere named the empty query.
        //
        // 🚨 THE FIRST ATTEMPT ALWAYS RUNS. The condition requires a STANDING Error — a verdict this
        // deployment has already measured — so the coverage is never used to assert a failure
        // nobody observed. A type reaching this state for the first time compiles, fails honestly,
        // records the diagnosis (NodeTypeDefinition.FailedSourceQueries), and only THEN stops
        // repeating a measurement whose inputs cannot have moved. That is memoisation of a
        // deterministic function, not a retry cap: the coverage is recomputed from the LIVE source
        // set on every boot, so restoring the nodes resumes normal baking with nothing to reset.
        //
        // 🚨 TWO INDEPENDENT WITNESSES, and the second is what stops the skip LATCHING (#1216's
        // rule, applied in the direction that matters here). `IsUnconvergableSourceFailure` reads
        // the record's CurrentSourceVersions, which the per-NodeType sources watcher maintains —
        // and on a batch-baking pod that watcher may never have run, so the record alone could keep
        // saying "missing" long after the nodes came back. THIS bake's own freshly-resolved set is
        // the live witness. Both must agree before a compile is declined; either one saying the
        // sources are there compiles, which is the safe direction (a needless compile costs a
        // compile, a latched skip strands a type).
        //
        // Nothing is stamped here on purpose. The record already says Error with the same error and
        // the same finding; re-writing it would move LastCompileStartedAt and make a compile that
        // never ran look like one that did.
        var standing = typeNode.ContentAs<NodeTypeDefinition>(mesh.JsonSerializerOptions, logger);
        var standingUnmatched = standing is null
            ? null
            : SourceCoverage.UnmatchedSourceQueries(
                standing.Sources, typePath, sources.Select(s => s.Path).ToList());
        if (standing is not null
            && standingUnmatched is { Count: > 0 }
            && NodeTypeCompilationHelpers.IsUnconvergableSourceFailure(standing, typePath))
        {
            // Reported from THIS pass's finding, not from the stamp: a failure recorded before
            // #3903 carries no stamp at all, and the live answer is the one that is true now.
            var detail = SourceCoverage.Describe(
                typePath, standingUnmatched,
                standing.Sources is { Count: > 0 }
                    ? standing.Sources.Count
                    : CodeQueryResolver.DefaultSources.Count);
            logger?.LogWarning(
                "BatchBake: {TypePath} NOT ATTEMPTED — its standing compile failure cannot converge. "
                + "{Detail} No image can change that, so this bake does not repeat it; restoring the "
                + "source nodes re-drives the compile automatically.",
                typePath, detail ?? "(a declared source query matched no nodes)");
            return Observable.Return(new PreWarmOutcome(
                typePath, PreWarmStatus.DeclaredSourcesMissing, detail));
        }

        // 🚨 A STANDING FAILURE THAT HAS ALREADY BEEN MEASURED UNDER THESE INPUTS IS NOT COMPILED
        // AGAIN (MeshWeaver#8529). The classifier above sends every CompilationStatus.Error to a
        // bake on every boot — right for the first attempt after a new image, wrong for the fifty-
        // eighth pod of a roll window recompiling the same six user types for ~4 minutes each. The
        // failure stamp records what the verdict was formed from; if the live inputs (framework key,
        // installed modules, THIS pass's freshly resolved sources) equal it and the platform build is
        // not newer, the compile is a repetition. Nothing is written: the record already says it.
        if (standing is not null
            && NodeTypeCompilationHelpers.IsStandingFailureCurrent(
                standing,
                mesh.ServiceProvider.GetService<InstalledModulesFingerprint>()?.Hash,
                LiveSourceVersions(sources),
                NodeTypeCompilationHelpers.LivePlatformVersion))
        {
            logger?.LogInformation(
                "BatchBake: {TypePath} NOT RE-COMPILED — its standing compile failure was formed under "
                + "exactly the inputs live now ({Inputs}) on this platform build or a newer one, so a "
                + "compile would only repeat it. A source edit, a module update or a newer platform "
                + "build earns a fresh attempt; so does the Compile button.",
                typePath, standing.FailedBuildInputs);
            return Observable.Return(new PreWarmOutcome(
                typePath, PreWarmStatus.CompileError,
                "standing compile failure for the live inputs — not re-attempted: "
                // The recorded diagnostics in full: the gate's verdict must still NAME the genuine
                // defect, exactly as a fresh compile's would.
                + (standing.CompilationError is { Length: > 0 } e ? e : "(no error recorded)")));
        }

        // PER-COMPILE cost, appended to the per-type line that already exists — no new log volume.
        // This is the measurement that answers "is compilation what eats the memory?" directly rather
        // than by elimination: one linked bake of 279 types left the pod at 2.5 GB, so the fleet is
        // cheap in aggregate, but nothing reported what an INDIVIDUAL compile cost or whether it was
        // returned. A type that repeatedly costs tens of MB and never gives them back is visible here
        // and nowhere else. See MemoryDelta.
        var compileMemory = MemoryDelta.Start();
        // 🚨 …and what it COST IN TIME, on the same line, for the same reason (issue #1439).
        // `Store/Plugin` reached ~1.4 MB of C# in one compile unit and started brushing the
        // bootstrap's 300 s NodeType-liveness deadline — and the ONLY signal any of that produced
        // was that deadline going red. Nothing recorded what an individual compile cost, so "which
        // types are expensive", "is it Roslyn or discovery", and "did splitting that unit help"
        // were all unanswerable, and the only available response to a budget being brushed was to
        // widen it. The two ⏱ phase lines the compiler already computes are written to the compile
        // ACTIVITY LOG, which this path deliberately does not create — so on the batch path, which
        // is exactly the cold-bootstrap path, they were computed and discarded.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // …and the DURABLE half of the same measurement. `LastCompileStartedAt` is written only by
        // the activation path's Pending→Compiling flip, and the shared stamp field-set never touches
        // it — so on the batch path, which is the cold-bootstrap path, `LastCompileSucceededAt` sat
        // next to a stale-or-null start and the per-type duration was not derivable from the mesh at
        // all, only from a log line that may have rotated. Stamping it here makes
        // `LastCompileSucceededAt − LastCompileStartedAt` mean the same thing on both drivers.
        var startedAt = DateTimeOffset.UtcNow;
        var sourceBytes = SourceBytesOf(mesh, sources);
        var compiler = mesh.ServiceProvider.GetService<IMeshNodeCompilationService>();
        if (compiler is null)
            return Observable.Return(new PreWarmOutcome(
                typePath, PreWarmStatus.Faulted, "no IMeshNodeCompilationService registered"));
        var accessService = mesh.ServiceProvider.GetService<AccessService>();

        // 🚨 System-scoped end-to-end: the compile reads sources across the mesh and the stamp
        // writes framework state — infrastructure, exactly like RunCompile's deferred pipelines.
        // RunAsSystem, never `Observable.Using(AccessContextScope.AsSystem, …)` (#1444/#1790) — see
        // the source-discovery pipeline above.
        return accessService.RunAsSystem(
                () => compiler
                    .CompileAndGetConfigurations(typeNode, sources)
                    .Take(1)
                    .Select(result => (Result: result, Error: (Exception?)null))
                    .Catch<(NodeCompilationResult? Result, Exception? Error), Exception>(ex =>
                        Observable.Return(((NodeCompilationResult?)null, (Exception?)ex)))
                    // Totality guard — same contract as RunCompile: every driven compile reaches
                    // exactly one terminal outcome; an empty completion must not be silent.
                    .DefaultIfEmpty((null, new InvalidOperationException(
                        $"Batch compile pipeline for '{typePath}' completed without producing an outcome — "
                        + "an upstream stage (include resolution / Roslyn bridge) terminated empty.")))
                    .SelectMany(o => StampAndReport(
                        mesh, typeNode, sources, o.Result, o.Error, startedAt, logger)))
            // The per-type budget bounds compile + stamp together. A timeout is NOT a verdict —
            // it reports TimedOut, which the gate files under "not evaluated", never a regression.
            .Timeout(budget)
            .Catch<PreWarmOutcome, Exception>(ex => Observable.Return(
                ex is TimeoutException
                    ? new PreWarmOutcome(typePath, PreWarmStatus.TimedOut,
                        "batch compile did not settle within the per-type budget")
                    : new PreWarmOutcome(typePath, PreWarmStatus.Faulted, ex.Message)))
            .Select(o => o with
            {
                Duration = clock.Elapsed,
                SourceCount = sources.Count,
                SourceBytes = sourceBytes,
            })
            .Do(o => logger?.LogInformation(
                "BatchBake: {TypePath} → {Status}{Detail} — {Cost} — {Memory}",
                o.TypePath, o.Status,
                string.IsNullOrEmpty(o.Detail) ? "" : $" ({LogDetailOf(o)})",
                o.DescribeCost(),
                compileMemory));
    }

    /// <summary>
    /// The size of a compile unit, in bytes of C# — the correlate a per-type duration is only
    /// interesting next to (issue #1439). Reads each source node's <see cref="CodeConfiguration.Code"/>
    /// through <c>ContentAs</c>, so a node whose content arrived as untyped JSON still counts;
    /// anything that does not read back as code contributes nothing rather than throwing, because a
    /// diagnostic must never be able to fail the operation it is describing.
    ///
    /// <para>Counted as UTF-8 bytes, not <c>string.Length</c>. A .NET string measures UTF-16 code
    /// units, so a `Length` sum reported as "KB" would disagree with the size of the same source on
    /// disk, in the repo, and in every other byte figure this line sits next to — and would drift by
    /// a different amount per type depending on how much non-ASCII each one carries (this codebase's
    /// sources are full of — and 🚨 in comments). A correlate that is only accidentally right for
    /// pure-ASCII input is not a measurement.</para>
    /// </summary>
    private static long SourceBytesOf(IMessageHub mesh, IReadOnlyList<MeshNode> sources)
    {
        var options = mesh.JsonSerializerOptions;
        var total = 0L;
        foreach (var node in sources)
        {
            var code = node.ContentAs<CodeConfiguration>(options)?.Code;
            if (!string.IsNullOrEmpty(code))
                total += Encoding.UTF8.GetByteCount(code);
        }
        return total;
    }

    /// <summary>
    /// What the per-type outcome line says about a failure. 🚨 One attempt, ONE rendering of the
    /// diagnostics (MeshWeaver#8529): the compile pipeline's single reporting funnel already logged the
    /// complete Roslyn verdict, and the node's <c>CompilationDiagnostics</c> keep it — so this line,
    /// which used to repeat the whole multi-line verdict a third time (with every CS1701 warning in
    /// it), carries only the verdict's SHAPE: each distinct error id and how often it fired. Every
    /// other status keeps its detail verbatim.
    /// </summary>
    internal static string LogDetailOf(PreWarmOutcome outcome)
    {
        var detail = outcome.Detail ?? string.Empty;
        if (outcome.Status is not PreWarmStatus.CompileError
            || !detail.Contains("Compilation failed", StringComparison.Ordinal))
            return detail;
        var ids = System.Text.RegularExpressions.Regex
            .Matches(detail, @"\b(CS\d{4}) Error\b")
            .Select(m => m.Groups[1].Value)
            .GroupBy(id => id, StringComparer.Ordinal)
            .Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key)
            .ToList();
        const string Where = "the complete diagnostics are in the preceding failure record and on the node";
        return ids.Count == 0
            ? $"compile failed - {Where}"
            : $"compile failed: {string.Join(", ", ids)} - {Where}";
    }

    /// <summary>The source set a bake pass resolved, as the path → version map the build-input token
    /// folds — the ONE derivation both the standing-failure skip and the failure stamp read, so the
    /// two can never disagree about what "the live sources" are.</summary>
    internal static System.Collections.Immutable.ImmutableDictionary<string, long> LiveSourceVersions(
        IEnumerable<MeshNode> sources) =>
        sources
            .Where(n => !string.IsNullOrEmpty(n.Path))
            .Aggregate(
                System.Collections.Immutable.ImmutableDictionary<string, long>.Empty,
                (acc, n) => acc.SetItem(n.Path, NodeTypeDefinition.SourceVersionOf(n)));

    private static IObservable<PreWarmOutcome> StampAndReport(
        IMessageHub mesh,
        MeshNode typeNode,
        IReadOnlyList<MeshNode> sources,
        NodeCompilationResult? result,
        Exception? error,
        DateTimeOffset startedAt,
        ILogger? logger)
    {
        var typePath = typeNode.Path;
        var ok = error is null && !string.IsNullOrEmpty(result?.AssemblyLocation);

        // Release record exactly as the activation path writes it — the SAME bounded, observed,
        // best-effort helper (a failed create yields null and the stamp keeps the previous
        // release path; compile correctness never depends on it). No compile activity node is
        // created on the batch path: the per-type activity bookkeeping was pure overhead on a
        // gated pod nobody is watching, and a null activity path is exactly what the shared stamp
        // writes when the activation path's activity create doesn't land.
        var releaseObservable = ok
            ? NodeTypeBuildState.TryCreateReleaseNode(
                mesh, typePath, result!, typeNode, activityPath: null, logger)
            : Observable.Return(NodeTypeBuildState.ReleaseCreateOutcome.NotAttempted);

        return releaseObservable
            .Take(1)
            .DefaultIfEmpty(NodeTypeBuildState.ReleaseCreateOutcome.Failed(
                "the release create completed without emitting"))
            .Do(outcome =>
            {
                // 🚨 This path runs NO post-condition check (#5057), so the stamp below silently
                // keeps the PREVIOUS release path and nothing else ever mentions it. The bake is
                // unwatched by design — which is exactly why the reason has to be in its log rather
                // than inferred from a release that did not appear.
                if (outcome is { Attempted: true, Succeeded: false })
                    logger?.LogWarning(
                        "[BatchBake] {NodeTypePath}: no release was cut for this build{Because}. The "
                        + "stamp below keeps the previous release path, so the type will advertise a "
                        + "build no release names — stamped on the node as "
                        + "unreleasedBuildPath={Unreleased} so the state is readable, not only logged.",
                        typePath, outcome.Because, outcome.AttemptedPath ?? "(no id was minted)");
            })
            // #5057 — the same stamped state the settle path writes: a build with no release says
            // so ON THE NODE. The bake is unwatched by design, which is exactly why its log line
            // alone was never enough.
            .SelectMany(outcome => WriteStamp(
                mesh, typeNode, ok, result, error, outcome.ReleasePath, startedAt, logger,
                unreleasedBuildPath: outcome is { Attempted: true, Succeeded: false }
                    ? outcome.AttemptedPath
                    : null,
                unreleasedBuildReason: outcome is { Attempted: true, Succeeded: false }
                    ? outcome.Failure
                    : null,
                // #7072 — the class, so the activation that holds this stamp can tell a create the
                // store never saw from a verdict.
                unreleasedBuildFailureClass: outcome is { Attempted: true, Succeeded: false }
                    ? outcome.FailureClass
                    : null,
                // #8529 — what the compile consumed, so a failure's stamp is comparable with the
                // token the next bake derives from ITS fresh discovery (see ApplyCompileFailure).
                consumedSources: LiveSourceVersions(sources)))
            .Select(_ =>
            {
                if (ok)
                    return new PreWarmOutcome(typePath, PreWarmStatus.Compiled);

                // 🚨 The compile never RAN because its source set could not be established — an
                // availability failure, not a verdict about the code (issue #1218). It reports
                // TimedOut, which the gate files under "not evaluated"; the stamp above already
                // recorded CompilationStatus.Unavailable for the same reason. The batch driver
                // hands the compiler a pre-resolved snapshot, so this normally cannot arise here
                // — but the status vocabulary must not depend on WHICH driver ran the compile.
                // 🚨 So it reads the ONE predicate the stamp above read (#1701, #6195): a compile
                // this replica declined below its package's dependency floor, or a read that met a
                // recycling address, is stamped Unavailable — and reporting it CompileError here
                // would cascade UpstreamFailed to its dependents and refuse readiness over a verdict
                // nobody formed.
                if (NodeTypeCompilationHelpers.IsAvailabilityNonVerdict(error))
                    return new PreWarmOutcome(typePath, PreWarmStatus.TimedOut, error!.Message);

                // Same classification the activation path applies
                // (DynamicTypePreWarmer.ClassifyCompileFailure): a compile whose source set
                // resolved EMPTY is broken by CONTENT (its sources were deleted from the mesh) —
                // NoSources, which must never gate a rollout.
                //
                // 🚨 BOTH witnesses are required (#1216). The batch's own resolved snapshot alone is
                // NOT sufficient authority: when discovery is starved or truncated it also reports
                // "no sources", and NoSources does not gate — so a discovery bug would quietly
                // reclassify itself as deleted content on an ungated pod and bake empty assemblies.
                // The type's persisted CurrentSourceVersions is the independent corroboration, and
                // ResolveSources already refuses to produce a set at all when it is missing; this
                // check keeps the classification honest even if a future caller bypasses that.
                //
                // 🚨 What is NOT required — and its removal is the fix for #1391 — is that the type
                // DECLARE its source queries. An empty NodeTypeDefinition.Sources means "uses the
                // DEFAULT {path}/Source query", which is how nearly every NodeType is authored, so
                // demanding declared queries made NoSources unreachable for almost the whole
                // population and turned every deleted-source type into a gating image verdict.
                //
                // 🚨 What REPLACES it is LastCompileSucceededAt: the sources must have been LOST,
                // not merely absent. A type that never built cannot have lost anything — its empty
                // snapshot is its normal state and a failure is a defect in its own Configuration,
                // which must keep gating (and must keep cascading UpstreamFailed to its dependents).
                // See ClassifyCompileFailure for the full reasoning; the two paths must agree,
                // because the status vocabulary may not depend on WHICH driver ran the compile.
                // …and a type its REPOSITORY HAS RETIRED (held only for its remaining instances,
                // NodeTypeDefinition.PendingRetirement) is a content verdict before any of that:
                // its sources were withdrawn on purpose. Same first branch as ClassifyCompileFailure.
                // …and #3903's sibling of NoSources, one granularity finer: the snapshot is NOT
                // empty, but a DECLARED source query in it matched nothing — the shape a type that
                // also draws on a shared library presents when its OWN Source subtree is gone, and
                // the shape NoSources can never see because it measures the union. Same content-vs-
                // image reasoning, same second witness (LastCompileSucceededAt: the sources were
                // LOST, not never present), and measured against the set THIS bake resolved rather
                // than against a stamp. Ordered after NoSources because a wholly empty set is the
                // more specific statement.
                var def = typeNode.ContentAs<NodeTypeDefinition>(mesh.JsonSerializerOptions);
                // Both witnesses, exactly as the NoSources branch below takes them: this bake's own
                // resolved set AND the type's persisted snapshot. A starved or truncated discovery
                // pass also reports "matched nothing", and this classification does not gate — so a
                // discovery bug that could reach it alone would quietly file itself as content
                // drift. An absent persisted snapshot answers neither way and keeps the gating
                // verdict.
                var unmatched = def is null
                    ? null
                    : SourceCoverage.UnmatchedSourceQueries(
                        def.Sources, typePath, sources.Select(s => s.Path).ToList());
                var unmatchedOnRecord = def is null
                    ? null
                    : SourceCoverage.UnmatchedSourceQueries(
                        def.Sources, typePath, def.CurrentSourceVersions?.Keys.ToList());
                var status = def?.PendingRetirement is { Length: > 0 }
                    ? PreWarmStatus.Retired
                    : def is not null
                        && sources.Count == 0
                        && def.CurrentSourceVersions is { Count: 0 }
                        && def.LastCompileSucceededAt is not null
                    ? PreWarmStatus.NoSources
                    : def is not null
                        && unmatched is { Count: > 0 }
                        && unmatchedOnRecord is { Count: > 0 }
                        && def.LastCompileSucceededAt is not null
                    ? PreWarmStatus.DeclaredSourcesMissing
                    : PreWarmStatus.CompileError;
                return new PreWarmOutcome(
                    typePath, status, NodeTypeCompilationHelpers.SummarizeCompileError(result, error))
                {
                    // Same torn-snapshot evidence the activation path carries (#1214): whether the
                    // type's sources moved while this compile ran. Read off the type record, which
                    // holds both the compile-start stamp and the live source snapshot.
                    SourcesMovedDuringCompile =
                        def is not null && DynamicTypePreWarmer.SourcesMovedDuringCompile(def)
                };
            });
    }

    /// <summary>
    /// The bulk state write: read the freshest persisted node, apply the SHARED stamp field-set,
    /// mint the next version, and commit through the storage adapter with the post-commit
    /// change-feed publish (<see cref="StorageAdapterChangeFeedExtensions.WriteAndPublishUpdated"/>).
    /// Best-effort by design: a failed stamp is logged loudly but never fails the bake — the
    /// bytes are already on the share, and the level-triggered probe / lazy kickoffs self-heal
    /// the record on the next pass (the same restartability rule as an interrupted bake).
    ///
    /// <para>🚨 <b>#3478 — THIS IS THE WRITE THAT JOINED A REFUSED PROCESS TO THE MESH.</b> The
    /// stamp carries this process's <c>CompiledFrameworkVersion</c>, <c>CompiledModulesHash</c>,
    /// <c>CompiledDependencies</c> and assembly coordinates onto a node every other replica reads,
    /// and the bake that produces it runs BEFORE the bake's own verdict exists — so on
    /// <c>memex.systemorph.com</c> a pod whose readiness the bake gate then correctly refused had
    /// already stamped <c>Crm/Offer</c> and <c>Crm/Opportunity</c> for an identity the serving
    /// replicas could not load (#3472). It now goes through
    /// <see cref="MeshPublicationGate"/>: HELD while the sweep is still measuring, RELEASED when
    /// the sweep passes, and DISCARDED — never written — when it does not. The gate is Unarmed on
    /// every host that has not armed the bake readiness gate, where this is a straight
    /// pass-through.</para>
    ///
    /// <para>The whole read-modify-write is inside the deferred factory on purpose: a held stamp is
    /// CONSTRUCTED at release time, so its compare-and-set reads the row it is about to race rather
    /// than replaying a version it read before the verdict existed.</para>
    /// </summary>
    internal static IObservable<Unit> WriteStamp(
        IMessageHub mesh,
        MeshNode typeNode,
        bool ok,
        NodeCompilationResult? result,
        Exception? error,
        string? releasePath,
        DateTimeOffset startedAt,
        ILogger? logger,
        string? unreleasedBuildPath = null,
        string? unreleasedBuildReason = null,
        string? unreleasedBuildFailureClass = null,
        IReadOnlyDictionary<string, long>? consumedSources = null)
    {
        var gate = mesh.ServiceProvider.GetService<MeshPublicationGate>();
        // The forward dependency edges this compile read (Doc/Architecture/DependencyGraph) ride
        // the SAME gated publication as the stamp, as on the activation path: a cold-start batch
        // compile is still a compile that ran Roslyn here, and its edges must not be the only ones
        // missing. A held stamp holds them too; a discarded one writes neither.
        //
        // Only when THIS stamp LANDED: a refused compare-and-set (a live owner published a newer
        // build meanwhile), a skipped stamp or a storage failure writes no edges, or they would
        // overwrite the newer build's set with this one's. And ONE emission at the end, after the
        // edge write, so the caller reports one outcome and nothing unsubscribes mid-write.
        var dependencyEdges = ok ? result?.DependencyEdges : null;
        IObservable<Unit> Stamp() =>
            BuildStamp(mesh, typeNode, ok, result, error, releasePath, startedAt, logger,
                    unreleasedBuildPath, unreleasedBuildReason, unreleasedBuildFailureClass,
                    consumedSources)
                .Take(1)
                // The landed record version is the set's GENERATION: an older compile's edges that
                // arrive after a newer build's never replace them (DependencyEdgeSetWriter.Write).
                .SelectMany(landedAt => landedAt is { } generation && dependencyEdges is not null
                    ? MeshWeaver.Graph.Configuration.DependencyEdgeSetWriter.Write(
                            mesh, dependencyEdges with { StampVersion = generation }, logger)
                        .IgnoreElements()
                        .Concat(Observable.Return(Unit.Default))
                    : Observable.Return(Unit.Default));
        return gate is null
            ? Observable.Defer(Stamp)
            : gate.Publish($"NodeType compile stamp for {typeNode.Path}", Stamp);
    }

    /// <summary>
    /// The stamp itself, as a COLD observable — built by <see cref="WriteStamp"/> only when this
    /// process is admitted to the mesh (or held for release when it becomes so).
    /// </summary>
    private static IObservable<long?> BuildStamp(
        IMessageHub mesh,
        MeshNode typeNode,
        bool ok,
        NodeCompilationResult? result,
        Exception? error,
        string? releasePath,
        DateTimeOffset startedAt,
        ILogger? logger,
        string? unreleasedBuildPath,
        string? unreleasedBuildReason,
        string? unreleasedBuildFailureClass,
        IReadOnlyDictionary<string, long>? consumedSources = null)
    {
        var storage = mesh.ServiceProvider.GetService<IStorageAdapter>();
        if (storage is null)
        {
            logger?.LogWarning(
                "BatchBake: no IStorageAdapter on the mesh hub — compile-state stamps for "
                + "{TypePath} were NOT written (lazy activation will recompile)", typeNode.Path);
            return Observable.Return<long?>(null);
        }
        var changeFeed = mesh.ServiceProvider.GetService<IMeshChangeFeed>();
        var options = mesh.JsonSerializerOptions;

        // 🚨 #4469 — THE BAKE ASKS THE SAME QUESTION THE ACTIVATION PATH DOES, and it has to.
        // `CompilationStatus` and `CompilationError` are ONE shared record with two writers, so a
        // bake that stamped an undiagnosed failure over a diagnosed one would ERASE the sentence
        // naming the import — and the boot-time bake is precisely the writer that runs after a
        // roll, which is the moment the five parked Hosting types were discovered. Null when the
        // compile succeeded or the question could not be answered; it costs no mesh read at all
        // unless the failure is an unresolved NAME.
        var importRefusals = ok
            ? Observable.Return<ImmutableList<ImportRefusal>?>(null)
            : ImportRefusalDiagnosis.ForFailedCompile(
                mesh, typeNode.Path, result?.Diagnostics,
                NodeTypeCompilationHelpers.SummarizeCompileError(result, error), logger);

        return importRefusals
            .Take(1)
            .SelectMany(refusals => BuildStampAt(refusals));

        IObservable<long?> BuildStampAt(ImmutableList<ImportRefusal>? refusals) => storage
            .Read(typeNode.Path, options)
            .Take(1)
            // The durable version the stamp is computed FROM — 0 when there is no row at all, which
            // the compare-and-set below reads as "insert only if absent". Carried explicitly rather
            // than derived from stampedNode.Version - 1, which would silently rot if the mint
            // changed.
            // 🚨 `IsInsert` is carried from `stored is null`, NOT inferred from `Expected == 0`
            // (#2087). The two coincide today only because versions start at 1; deriving the
            // announcement KIND from a version number is exactly the kind of silent rot the
            // Expected note below warns about, and getting it wrong strands a path permanently.
            .Select(stored => (Expected: stored?.Version ?? 0, IsInsert: stored is null, Fresh: stored ?? typeNode))
            .Select(read =>
            {
                var fresh = read.Fresh;
                var def = fresh.ContentAs<NodeTypeDefinition>(options, logger);
                if (def is null)
                {
                    logger?.LogWarning(
                        "BatchBake: {TypePath} content could not be read as NodeTypeDefinition — "
                        + "stamp skipped", typeNode.Path);
                    return (Expected: read.Expected, read.IsInsert, Stamped: (MeshNode?)null);
                }
                var stamped = (ok
                        // currentNodeVersion = typeNode.Version — the version the compiler's
                        // IAssemblyStore upload used (it uploaded the node it was handed), so
                        // LastCompiledVersion always names a store key that has bytes.
                        ? NodeTypeCompilationHelpers.ApplyCompileSuccess(
                            def, result!, typeNode.Version, activityPath: null, releasePath,
                            mesh.ServiceProvider.GetService<InstalledModulesFingerprint>()?.Hash,
                            unreleasedBuildPath, unreleasedBuildReason,
                            // #6831 — the node the compiler was handed, whose module version
                            // the bytes carry.
                            compiledInput: typeNode.ContentAs<NodeTypeDefinition>(options, logger),
                            unreleasedBuildFailureClass: unreleasedBuildFailureClass)
                        : NodeTypeCompilationHelpers.ApplyCompileFailure(
                            def, result, error, activityPath: null,
                            mesh.ServiceProvider.GetService<InstalledModulesFingerprint>()?.Hash,
                            typeNode.Path, refusals, consumedSources))
                    // The batch driver has no Pending→Compiling flip to stamp this at, and the
                    // shared field-set deliberately does not touch it (the activation path owns it
                    // there). Written here so a per-type duration is derivable FROM THE MESH on both
                    // drivers, not just from a log line — issue #1439.
                    with { LastCompileStartedAt = startedAt };
                return (Expected: read.Expected, read.IsInsert, Stamped: (MeshNode?)(fresh with
                {
                    Content = stamped,
                    Version = MeshNode.NextVersion(fresh.Version)
                }));
            })
            .SelectMany(stamp => stamp.Stamped is not { } stampedNode
                ? Observable.Return<long?>(null)
                : storage
                    // 🚨 COMPARE-AND-SET, not a plain write (#1424). The other writer here is the
                    // type's OWN per-node hub — not a baker at all: it stamps compile state from the
                    // activation-driven path, the sources watcher and the release watcher, and it is
                    // legitimately live while a batch bake runs. So the read-modify-write above stays
                    // racy by construction, and the single-baker claim does NOT close it (the claim
                    // excludes second bakers; this writer is not one).
                    //
                    // What the plain write got WRONG is what happened when it lost. Both writers read
                    // the row at v and both mint v+1, and the store's monotonic condition applies at
                    // EQUAL versions — re-persisting an unchanged node is a legitimate shape — so both
                    // writes landed, last-write-wins, and the refusal branch below could never fire
                    // (saved.Version was equal, never strictly greater). One stamp was silently
                    // destroyed and the log that was supposed to say so stayed quiet. Conditioning on
                    // the version we READ makes the loser deterministic and LOUD.
                    //
                    // The loser's outcome is unchanged and still correct: the bytes are durable and
                    // content-addressed, the record is left pending, and the level-triggered probe
                    // re-bakes the type on the next pass (NodeTypeBakeStatus.Probe asks the STORE, not
                    // the record). Deliberately NO compare-and-re-apply loop: that would be a second
                    // write path into a record this driver does not own, which is the shape that
                    // produced the racing writers in the first place.
                    .WriteIfVersion(stampedNode, stamp.Expected, options)
                    .Do(applied =>
                    {
                        if (applied is false)
                        {
                            logger?.LogWarning(
                                "BatchBake: compile-state stamp for {TypePath} at Version={Written} "
                                + "was REFUSED — the durable row moved past Version={Expected} while "
                                + "the compile ran (a live owner hub is writing this record). The "
                                + "assembly is on the share; the next probe re-bakes and re-stamps it.",
                                typeNode.Path, stampedNode.Version, stamp.Expected);
                            return;
                        }
                        // Post-commit announce — the mesh-change feed is what invalidates the
                        // resolution / stream caches.
                        //
                        // 🚨 Created vs Updated is NOT cosmetic here (#2087). `WriteIfVersion` with
                        // an expected version of 0 is an INSERT — "write only if absent" — so on a
                        // fresh or freshly-imported partition this line lands the NodeType's very
                        // first durable row, and it announced that CREATE as an UPDATE.
                        // `PathResolutionService` only STALE-MARKS on Updated and keeps serving the
                        // cached route shape (deliberately — removing on Updated was the #1172
                        // routing/compile feedback loop); only Created/Deleted REMOVE the entry. So
                        // a path probed while the type was still absent — which is precisely what
                        // an installer's overlay watchers do — kept its cached miss for the life of
                        // the process: the row is in Postgres, no hub is ever woken, the type never
                        // comes live, and every instance typed on it wears the missing-type overlay.
                        // That is the #817/#824 announce-loss shape reaching the mesh through a
                        // primitive (#1424's compare-and-set) that was added without an announcement
                        // partner.
                        if (applied is true)
                            changeFeed?.Publish(stamp.IsInsert
                                ? MeshChangeEvent.Created(stampedNode)
                                : MeshChangeEvent.Updated(stampedNode));
                    })
                    // The record version THIS stamp landed at (null when it did not land) — what the
                    // edge write after it is conditioned on, and the generation it carries.
                    .Select(applied => applied is true ? stampedNode.Version : (long?)null))
            .Catch<long?, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "BatchBake: failed to write compile-state stamps for {TypePath} — the "
                    + "assembly is on the share; the next probe or lazy activation self-heals "
                    + "the record", typeNode.Path);
                return Observable.Return<long?>(null);
            });
    }
}
