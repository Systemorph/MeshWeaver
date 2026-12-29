using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph;

/// <summary>
/// The instances a NodeType deletion would STRAND, named — and, since 2026-09-08, the reason the
/// deletion is REFUSED while any exist.
///
/// <para><b>Why this refuses rather than reports.</b> It used to report only: pruning a retired
/// NodeType was intended behaviour (<c>WhatsNew/2026-08-28-retired-node-prune</c>), so the probe
/// raised a ⚠ naming the instances and let the delete proceed. Measured on
/// <c>memex.systemorph.com</c> 2026-09-08 20:29Z, that is exactly the sequence that took a client's
/// record dark: the Crm repository had retired <c>Crm/Mail</c> on 09-06 (its commit message says
/// the one live record is retyped on the portal before the deploy); memex's Crm sync had been
/// <c>Skipped</c> since 08-30, so the retirement reached it two days later, with the instance not
/// yet retyped; the import KNEW the type had an instance, logged the warning, and pruned anyway —
/// <c>Globex/Team/DueDiligenceMail</c> then had no per-node hub, and the bake gate refused every
/// rollout on the "regression". A warning nobody could act on in time is not a safeguard.</para>
///
/// <para><b>The rule now:</b> a repository-driven prune never deletes a NodeType definition that
/// still has instances. The type is HELD — kept, stamped
/// <see cref="NodeTypeDefinition.PendingRetirement"/>, and reported as drift on the sync activity —
/// until the instances are retyped or deleted, at which point the next sync completes the
/// retirement by itself. A deliberate retirement therefore still lands; a stale sync can no
/// longer strand a record. This is the automated form of step 1 of
/// <c>Doc/Architecture/RetiringANodeType</c> ("establish the instance count is zero"), asked by
/// the machine instead of by hand.</para>
///
/// <para><b>What a stranded instance costs</b>, and why the old warning was not enough: an
/// instance whose type resolves to nothing has no per-node hub. It does not fail — it reads as
/// <c>Unavailable</c> on a timeout, renders empty, and never reaches a verdict. Nothing in the
/// resulting picture names the type that went away.</para>
/// </summary>
public static class NodeTypeInstanceProbe
{
    /// <summary>How many instance paths a report names before it summarises the rest.</summary>
    public const int NamedInstanceLimit = 10;

    /// <summary>
    /// The per-type probe's row cap. The report only needs to establish "not zero" and name enough
    /// paths to act on — it is not an inventory, and a retirement that strands hundreds of nodes is
    /// answered the same way as one that strands twelve.
    /// </summary>
    public const int ProbeLimit = 200;

    /// <summary>
    /// The instances one NodeType path still has at the moment it is about to be deleted.
    /// </summary>
    /// <param name="NodeTypePath">The NodeType definition node the source no longer carries.</param>
    /// <param name="InstancePaths">Up to <see cref="NamedInstanceLimit"/> instance paths, named.</param>
    /// <param name="Count">How many instances the probe saw (capped at <see cref="ProbeLimit"/>).</param>
    /// <param name="Truncated">True when the probe hit <see cref="ProbeLimit"/> or an answer had a gap, so
    /// <paramref name="Count"/> is a floor rather than a total. With a count of 0: nobody knows.</param>
    public sealed record StrandedInstances(
        string NodeTypePath,
        ImmutableList<string> InstancePaths,
        int Count,
        bool Truncated);

    /// <summary>
    /// The NodeType definition paths among <paramref name="nodes"/>. Pure, so the selection is
    /// testable without a mesh.
    ///
    /// <para>Recognition delegates to <see cref="ImportWriteOrder.IsNodeTypeDefinition"/> — the
    /// framework's own answer, deliberately not a second copy of it. Its two-armed test is the
    /// load-bearing part: a definition read back from storage on a hub whose TypeRegistry lacks
    /// <c>NodeTypeDefinition</c> degrades to an untyped <c>JsonElement</c>, so a content pattern
    /// match ALONE silently answers "not a type" for exactly the retired types this is about.</para>
    /// </summary>
    public static IReadOnlyList<string> NodeTypePathsAmong(IEnumerable<MeshNode> nodes) =>
        nodes
            .Where(n => !string.IsNullOrEmpty(n.Path) && ImportWriteOrder.IsNodeTypeDefinition(n))
            .Select(n => n.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// The prune candidates that survive a hold: everything AT or UNDER a held NodeType's path is
    /// kept — the definition, and its own <c>Source/</c> and <c>Test/</c> subtrees, which are the
    /// type's default sources and would leave it with nothing to compile against if they went
    /// while the definition stayed. Pure — the filter is unit-testable without a mesh.
    ///
    /// <para>Deliberately NOT extended to sources the type draws from elsewhere (a
    /// <c>shared=@Other/Source</c> query): those belong to the partition's other types, the
    /// repository is authoritative for them, and keeping them would compile the retired code into
    /// every consumer for as long as one instance existed — the state #3727 just removed.</para>
    /// </summary>
    /// <param name="candidates">The prune candidates.</param>
    /// <param name="heldNodeTypePaths">The NodeType paths the prune is refusing.</param>
    public static IReadOnlyList<MeshNode> WithoutHeld(
        IEnumerable<MeshNode> candidates, IReadOnlyCollection<string> heldNodeTypePaths)
    {
        if (heldNodeTypePaths.Count == 0)
            return candidates.ToArray();
        return candidates
            .Where(n => !heldNodeTypePaths.Any(held =>
                string.Equals(n.Path, held, StringComparison.OrdinalIgnoreCase)
                || n.Path.StartsWith(held + "/", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    /// <summary>
    /// The operator-facing line, or <c>null</c> when nothing is held. Pure — the wording is pinned
    /// by test, because a report nobody can act on is the same defect as no report.
    /// </summary>
    public static string? Describe(IReadOnlyCollection<StrandedInstances> held)
    {
        if (held.Count == 0)
            return null;
        return $"⏸ Held {held.Count} NodeType(s) the source no longer carries, because the mesh "
               + "still has instances of them — NOT pruned (deleting the type would leave those "
               + "instances with no per-node hub, reading as Unavailable and rendering empty). "
               + "Retype or delete the instances and the next sync completes the retirement: "
               + DetailOf(held)
               + ".";
    }

    /// <summary>
    /// The text stamped onto a held definition's <see cref="NodeTypeDefinition.PendingRetirement"/>
    /// — who retired it and what keeps it alive. Pure.
    /// </summary>
    /// <param name="held">The probe's answer for this type.</param>
    /// <param name="retiredBy">The source that no longer carries the type (a partition and its
    /// content fingerprint, a package id at a ref).</param>
    /// <param name="at">When the hold was recorded.</param>
    public static string PendingRetirementOf(StrandedInstances held, string retiredBy, DateTimeOffset at)
        => $"Retired by {retiredBy} at {at:O}; held for {InstancesOf(held)}. "
           + "Retype or delete them and the next sync removes the type.";

    /// <summary>
    /// The paths among <paramref name="held"/> whose definition already carries the mark of an earlier
    /// hold by the same source, whatever content that source had then. Pure.
    /// </summary>
    /// <param name="nodes">The nodes as they were read before this import stamps them.</param>
    /// <param name="held">The NodeType paths this import holds.</param>
    /// <param name="source">What <see cref="PendingRetirementOf"/> names first, without its content fingerprint.</param>
    /// <param name="options">The options the definitions are read with.</param>
    /// <param name="logger">Optional logger.</param>
    internal static ImmutableList<string> AlreadyHeldBy(
        IEnumerable<MeshNode> nodes, IReadOnlyCollection<string> held, string source,
        JsonSerializerOptions options, ILogger? logger)
        => held.Count == 0
            ? []
            : [.. nodes
                .Where(n => held.Contains(n.Path)
                            && n.ContentAs<NodeTypeDefinition>(options, logger)?.PendingRetirement is { } mark
                            && mark.StartsWith($"Retired by {source} ", StringComparison.Ordinal))
                .Select(n => n.Path)];

    /// <summary>
    /// "<c>N instance(s): a, b, … (+k more)</c>", or — for a probe that reached no verdict and was
    /// answered as held (see <see cref="Probe"/>) — a sentence that says so, never "0 instance(s)".
    /// </summary>
    private static string InstancesOf(StrandedInstances held)
    {
        if (held.Count == 0 && held.InstancePaths.Count == 0)
            return "an unknown number of instances (the instance probe could not answer; it is asked again on the next sync)";
        var named = string.Join(", ", held.InstancePaths);
        var rest = held.Count - held.InstancePaths.Count;
        var overflow = rest > 0 ? $", … (+{rest}{(held.Truncated ? " or more" : "")} more)" : "";
        return $"{held.Count}{(held.Truncated ? "+" : "")} instance(s): {named}{overflow}";
    }

    /// <summary>
    /// The per-NodeType enumeration that goes after the colon in <see cref="Describe"/> — paths and
    /// counts, no prose. Split out so the localizable activity line can bind it as ONE argument
    /// (<c>{detail}</c>) while the sentence around it comes from the catalog (#3236).
    /// </summary>
    public static string DetailOf(IReadOnlyCollection<StrandedInstances> held) =>
        string.Join("; ", held.Select(s => $"'{s.NodeTypePath}' — {InstancesOf(s)}"));

    /// <summary>
    /// Probes, for every NodeType definition among <paramref name="pruning"/>, whether the mesh
    /// still holds instances of it.
    ///
    /// <para>Reads as System and mesh-wide on purpose: instances of a package's type live in USER
    /// partitions the importer's own viewer cannot see, and a report that missed them would be
    /// worse than none — it would read as a clean bill of health. Costs one query per NodeType
    /// actually being deleted, which for the overwhelming majority of imports is zero.</para>
    ///
    /// <para>🚨 A probe that FAULTS, or whose answer has a gap (a provider that did not answer, a read that
    /// was cut short, no answer at all), is answered as "held", never as "no instances" (the direction
    /// changed on 2026-09-08 together with the refusal): the deletion this decides is irreversible
    /// and the instances it would strand are a client's data, so a read that reached no verdict
    /// must fail towards keeping the type. The next sync asks again.</para>
    /// </summary>
    /// <param name="hub">The hub whose <see cref="IMeshService"/> answers the query.</param>
    /// <param name="pruning">The nodes about to be deleted.</param>
    /// <param name="logger">Optional logger for probe failures.</param>
    /// <returns>One entry per NodeType among the candidates that still has instances (or whose
    /// probe could not answer); empty when none do.</returns>
    public static IObservable<ImmutableList<StrandedInstances>> Probe(
        IMessageHub hub, IEnumerable<MeshNode> pruning, ILogger? logger)
    {
        var types = NodeTypePathsAmong(pruning);
        if (types.Count == 0)
            return Observable.Return(ImmutableList<StrandedInstances>.Empty);
        if (hub.ServiceProvider.GetService<IMeshService>() is not { } meshService)
            return Observable.Return(types.Select(type => Unknown(type, "there is no query service", null, logger)).ToImmutableList());

        return types
            .Select(type => !InstanceReads(type).All(read => AsksAbout(read, type))
                ? Observable.Return<StrandedInstances?>(
                    Unknown(type, "the query grammar reads its path as something else", null, logger))
                : InstanceReads(type)
                .Select(read => meshService
                    .Query<MeshNode>(MeshQueryRequest.FromQuery(read).AsSystem() with { Limit = ProbeLimit })
                    .Take(1)
                    // A query that ends without a word is no "none" either.
                    .Select(change => (QueryResultChange<MeshNode>?)change)
                    .DefaultIfEmpty(null))
                .ToObservable()
                .Concat()
                .ToList()
                .Select(answers => Judge(type, answers, logger))
                .Catch<StrandedInstances?, Exception>(ex =>
                    Observable.Return<StrandedInstances?>(Unknown(type, "a read failed", ex, logger))))
            .ToObservable()
            .Concat()
            .ToList()
            .Select(results => results.OfType<StrandedInstances>().ToImmutableList());
    }

    /// <summary>
    /// The reads that together cover the instances of a type. An instance may sit in any partition, so the
    /// first is mesh-wide and says so (#3202 — fan-out is opt-in). The partitioned store leaves its system
    /// partitions out of such a read, and Admin holds instances of package types (coupons, for one), so
    /// Admin is asked on its own, as <see cref="SecurityQueries.MembershipReads"/> does.
    /// </summary>
    internal static IReadOnlyList<string> InstanceReads(string nodeType) =>
    [
        MeshWideQuery.OfType(nodeType),
        $"namespace:{SecurityQueries.AdminPartition} scope:descendants nodeType:{nodeType}",
    ];

    /// <summary>
    /// Whether the parser reads <paramref name="read"/> as "nodeType is exactly this path" and nothing more.
    /// The path is a package's own text: one with a space, a <c>|</c> or a <c>*</c> asks about another type,
    /// and "none" of that one is no answer about this one.
    /// </summary>
    private static bool AsksAbout(string read, string nodeType) =>
        new QueryParser().Parse(read) is
        {
            TextSearch: null,
            Filter: QueryComparison { Condition: { Operator: QueryOperator.Equal, Values: [var value] } condition },
        }
        && condition.Selector.Equals("nodeType", StringComparison.OrdinalIgnoreCase)
        && value.Equals(nodeType, StringComparison.Ordinal);

    /// <summary>
    /// What the reads establish: null for "no instances", which takes a whole answer to every one of them.
    /// Instances found by a read with gaps are a floor, so the result says <see cref="StrandedInstances.Truncated"/>.
    /// </summary>
    internal static StrandedInstances? Judge(
        string type, IList<QueryResultChange<MeshNode>?> answers, ILogger? logger)
    {
        var paths = ImmutableSortedSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        string? gap = null;
        var atLimit = false;
        foreach (var answer in answers)
        {
            gap ??= GapIn(answer);
            if (answer is null)
                continue;
            paths = paths.Union(answer.Items.Select(n => n.Path));
            atLimit |= answer.Items.Count + answer.OmittedRows >= ProbeLimit;
        }

        // One read on no partition is no gap: a type may declare that its instances live in Admin alone, and
        // the mesh-wide read then has none to run on. When every read had none, nothing was asked.
        if (gap is null && answers.All(RanOnNoPartition))
            gap = NoPartitionRead;

        if (paths.IsEmpty)
            return gap is null ? null : Unknown(type, gap, null, logger);
        return new StrandedInstances(
            type, paths.Take(NamedInstanceLimit).ToImmutableList(), paths.Count, atLimit || gap is not null);
    }

    private const string NoPartitionRead = "no partition was read";

    private static bool RanOnNoPartition(QueryResultChange<MeshNode>? answer) => answer is { Partitions.Count: 0 };

    /// <summary>Why the one answer to a question may leave rows out, or null when it is whole.</summary>
    internal static string? GapOf(QueryResultChange<MeshNode>? answer) =>
        GapIn(answer) ?? (RanOnNoPartition(answer) ? NoPartitionRead : null);

    private static string? GapIn(QueryResultChange<MeshNode>? answer) => answer switch
    {
        null => "a read ended without an answer",
        { SilentProviders: { Count: > 0 } silent } => $"no answer from {string.Join(", ", silent)}",
        { SnapshotIncomplete: true } => "a provider could not complete its read",
        { PartiallyReadPartitions: { Count: > 0 } partial } => $"read only in part: {string.Join(", ", partial)}",
        { OmittedRows: > 0 and var omitted } =>
            $"{omitted} row(s) left out, because another row has the same path in other letter case or the row was just removed",
        _ => null,
    };

    /// <summary>The answer "nobody knows": no count, no paths, and marked as not the whole picture.</summary>
    private static StrandedInstances Unknown(string type, string why, Exception? ex, ILogger? logger)
    {
        logger?.LogWarning(ex,
            "[NodeTypeInstanceProbe] could not check whether NodeType '{NodeType}' still has instances ({Why}). "
            + "The type is kept until a probe answers: a deletion must not proceed on a read that reached no verdict.",
            type, why);
        return new StrandedInstances(type, ImmutableList<string>.Empty, 0, Truncated: true);
    }

    /// <summary>
    /// Stamps each held definition with <see cref="NodeTypeDefinition.PendingRetirement"/> — the
    /// durable trace of the hold, read by the bake gate (a compile failure on a stamped type is
    /// <c>Retired</c>, not a regression) and by anyone opening the node. Written as System like
    /// every other importer bookkeeping write; best-effort, since the hold itself is the decision
    /// NOT to delete and needs no write to take effect. A definition already carrying an equal
    /// stamp is left alone, so a sync that repeats every build does not rewrite the node each time.
    /// </summary>
    /// <param name="hub">The hub performing the import.</param>
    /// <param name="held">The probe's answer.</param>
    /// <param name="retiredBy">Who retired the type — for the stamp's text.</param>
    /// <param name="logger">Optional logger.</param>
    /// <returns>The number of definitions stamped.</returns>
    public static IObservable<int> Hold(
        IMessageHub hub, IReadOnlyCollection<StrandedInstances> held, string retiredBy, ILogger? logger)
    {
        if (held.Count == 0)
            return Observable.Return(0);
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var workspace = hub.GetWorkspace();
        var now = DateTimeOffset.UtcNow;
        return held
            .Select(h => accessService
                .RunAsSystem(() => workspace.GetMeshNodeStream(h.NodeTypePath)
                    .Update(current =>
                    {
                        var def = current.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions, logger);
                        if (def is null)
                            return current;
                        var stamp = PendingRetirementOf(h, retiredBy, now);
                        // The instance list and the clock move on every sync; only the FACT of the
                        // hold is worth a write. Same type + same holder ⇒ leave the node alone.
                        if (def.PendingRetirement is { } existing
                            && existing.StartsWith($"Retired by {retiredBy} ", StringComparison.Ordinal))
                            return current;
                        return current with { Content = def with { PendingRetirement = stamp } };
                    }))
                .Take(1)
                .Select(_ => 1)
                .Catch<int, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "[NodeTypeInstanceProbe] could not stamp PendingRetirement on held NodeType "
                        + "'{NodeType}' — it is still held (not pruned); only the trace is missing.",
                        h.NodeTypePath);
                    return Observable.Return(0);
                }))
            .ToObservable()
            .Concat()
            .Sum();
    }

    /// <summary>
    /// Takes the <see cref="NodeTypeDefinition.PendingRetirement"/> mark off the types among
    /// <paramref name="paths"/>: their source ships them again (MeshWeaver#10356), or a user claimed them
    /// (MeshWeaver#10363). Best-effort like <see cref="Hold"/>, and a node that carries no mark is not
    /// written; the answer says which paths carry none any more, so a caller can ask again for the others.
    /// </summary>
    /// <param name="hub">The hub performing the import.</param>
    /// <param name="paths">Paths that are not pending retirement any more; those that are no NodeType are left alone.</param>
    /// <param name="logger">Optional logger.</param>
    /// <returns>One value when every path was asked: the paths that carry no mark now.</returns>
    public static IObservable<IReadOnlyCollection<string>> Release(IMessageHub hub, IReadOnlyCollection<string> paths, ILogger? logger)
    {
        if (paths.Count == 0)
            return Observable.Return<IReadOnlyCollection<string>>([]);
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var workspace = hub.GetWorkspace();
        return paths
            .Select(path => accessService
                .RunAsSystem(() => workspace.GetMeshNodeStream(path)
                    .Update(current => ImportWriteOrder.IsNodeTypeDefinition(current)
                                       && current.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions, logger)
                                           is { PendingRetirement.Length: > 0 } def
                        ? current with { Content = def with { PendingRetirement = null } }
                        : current))
                .Take(1)
                .Select(_ => path)
                .Catch<string, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "[NodeTypeInstanceProbe] could not take the retirement mark off '{NodeType}', which is "
                        + "not pending retirement any more. The next update asks again.", path);
                    return Observable.Empty<string>();
                }))
            .ToObservable()
            .Concat()
            .ToList()
            .Select(released => (IReadOnlyCollection<string>)released.ToImmutableList());
    }

    /// <summary>
    /// The Warning <see cref="LogMessage"/> a caller folds into whatever activity it is already
    /// writing, plus the same text on the process logger (so it is greppable outside the mesh).
    /// <c>null</c> when nothing is held.
    /// </summary>
    /// <param name="held">The probe's answer.</param>
    /// <param name="logger">Optional logger — receives the same text at Warning.</param>
    public static LogMessage? Report(IReadOnlyCollection<StrandedInstances> held, ILogger? logger)
    {
        var text = Describe(held);
        if (text is null)
            return null;
        logger?.LogWarning("[NodeTypeInstanceProbe] {Report}", text);
        return new LogMessage(text, LogLevel.Warning)
            .WithKey("activity.prune.heldNodeTypes",
                ("count", held.Count), ("detail", DetailOf(held)));
    }
}
