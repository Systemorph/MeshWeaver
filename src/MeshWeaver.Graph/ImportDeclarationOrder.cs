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

/// <summary>Who is importing: this process as the cluster knows it, and when it started.</summary>
/// <param name="Membership">The cluster's membership — who else is running.</param>
/// <param name="StartedAt">When this process started.</param>
internal sealed record ImportingReplica(IClusterMembership Membership, DateTimeOffset StartedAt)
{
    /// <summary>This process's identity in the cluster.</summary>
    internal string Id => Membership.LocalIdentity;

    /// <summary>Whether the cluster positively knows this process to be its only member.</summary>
    internal bool IsAlone => Membership.AliveMembers is { } members && members.All(m => m == Id);

    /// <summary>Whether the cluster positively knows <paramref name="replica"/> to be running.</summary>
    internal bool IsRunning(string replica) => Membership.StateOf(replica) == ClusterMemberState.Alive;
}

/// <summary>What one replica declares for a partition.</summary>
/// <param name="Fingerprint">The fingerprint of the content it declares.</param>
/// <param name="Since">When a replica first declared this content.</param>
/// <param name="Contributors">What contributed to it (<see cref="IStaticRepoSource.Contributors"/>), sorted.</param>
internal sealed record ReplicaDeclaration(string Fingerprint, DateTimeOffset Since, ImmutableArray<string> Contributors)
{
    internal bool SameAs(ReplicaDeclaration other) =>
        Fingerprint == other.Fingerprint && Since == other.Since
        && Contributors.SequenceEqual(other.Contributors, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 🚨 <b>The order between replicas that declare DIFFERENT content for one partition</b>
/// (MeshWeaver#10332, policy <c>declared-not-derived</c>), kept in
/// <c>{Partition}/_Activity/import-declarations</c>.
///
/// <para><b>The defect.</b> A roll that changes only settings runs old and new replicas side by side,
/// and each one's catalogue source declares its own content. Each import pruned what the other had
/// just written, because a path missing from ITS source and present in the import manifest reads as
/// "the source dropped it". A watcher that restores missing nodes then made it a loop for as long as
/// the two ran together.</para>
///
/// <para><b>The order, one winner among the replicas that are running:</b></para>
/// <list type="number">
///   <item><b>The more complete declaration.</b> A replica whose module has not registered declares
///     less without having dropped anything, so it never overrules one that has the contributor.</item>
///   <item><b>The declaration made first LATER.</b> The moment belongs to the CONTENT, not to the
///     process: every replica that declares the same content shares it. So an old-generation replica
///     that is restarted, moved to another node or added in the middle of a roll is still the older
///     one, whenever it started.</item>
///   <item>The fingerprint, so that two declarations made at the same instant have one winner.</item>
/// </list>
///
/// <para>Only a replica the cluster positively knows to be running counts. A rollback therefore
/// yields while the replicas it replaces still run, exactly like a restarted old replica — nothing a
/// replica can know tells the two apart — and takes over when the last of them is gone. A failed roll
/// gives the partition back the same way. The source's owner imports again when the cluster's
/// membership changes.</para>
/// </summary>
/// <param name="Replicas">What each replica declares, by its identity in the cluster.</param>
internal sealed record ImportDeclarations(ImmutableDictionary<string, ReplicaDeclaration> Replicas)
{
    /// <summary>Nobody has declared anything.</summary>
    internal static readonly ImportDeclarations None = new(ImmutableDictionary<string, ReplicaDeclaration>.Empty);

    internal const string NodeId = "import-declarations";

    /// <summary>
    /// How many different contents of departed replicas are remembered, one replica each. Counting
    /// replicas would let one generation that keeps restarting push out the moment of an older one
    /// (MeshWeaver#10344). Every running replica is always kept.
    /// </summary>
    internal const int MaxDeparted = 20;

    /// <summary>These declarations with <paramref name="replica"/>'s own, and without the oldest departed ones.</summary>
    internal ImportDeclarations WithDeclaration(
        ImportingReplica replica, string fingerprint, IEnumerable<string> contributors) =>
        new(Replicas
            .RemoveRange(Replicas
                .Where(e => e.Key != replica.Id && !replica.IsRunning(e.Key))
                .GroupBy(e => e.Value.Fingerprint, e => (e.Key, e.Value.Since))
                // The earliest moment of a content is the one a returning replica must find.
                .Select(content => content.OrderBy(e => e.Since).ToArray())
                .OrderByDescending(content => content[0].Since)
                .SelectMany((content, rank) => content.Skip(rank < MaxDeparted ? 1 : 0))
                .Select(e => e.Key))
            .SetItem(replica.Id, new ReplicaDeclaration(
                fingerprint,
                Replicas.Values
                    .Where(d => d.Fingerprint == fingerprint)
                    .Select(d => d.Since)
                    .Append(replica.StartedAt)
                    .Min(),
                [.. contributors.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)])));

    /// <summary>The running replica's declaration that <paramref name="replica"/> must yield to, or null.</summary>
    /// <remarks>Null as well for a replica that has declared nothing here.</remarks>
    internal ReplicaDeclaration? Overruling(ImportingReplica replica)
    {
        if (!Replicas.TryGetValue(replica.Id, out var mine))
            return null;
        var winner = Replicas
            .Where(e => e.Key == replica.Id || replica.IsRunning(e.Key))
            .Select(e => e.Value)
            .OrderByDescending(d => d.Contributors.Length)
            .ThenByDescending(d => d.Since)
            .ThenByDescending(d => d.Fingerprint, StringComparer.Ordinal)
            .First();
        return winner.Fingerprint == mine.Fingerprint ? null : winner;
    }

    /// <summary>
    /// The contributors <paramref name="replica"/> lacks and another one has: a running replica, or the
    /// departed one whose content was first declared most recently, so that a replica left alone with
    /// an incomplete declaration still says so.
    /// </summary>
    internal ImmutableArray<string> AbsentFrom(ImportingReplica replica)
    {
        var others = Replicas.Where(e => e.Key != replica.Id).ToArray();
        return
        [
            .. others.Where(e => replica.IsRunning(e.Key))
                .Concat(others.OrderByDescending(e => e.Value.Since).Take(1))
                .SelectMany(e => e.Value.Contributors)
                .Except(Replicas.TryGetValue(replica.Id, out var mine) ? mine.Contributors : [], StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
        ];
    }

    /// <summary>Whether <paramref name="replica"/>'s declaration is the same here as in <paramref name="other"/>.</summary>
    internal bool AgreesOn(ImportingReplica replica, ImportDeclarations other) =>
        Replicas.TryGetValue(replica.Id, out var mine)
        && other.Replicas.TryGetValue(replica.Id, out var theirs)
        && mine.SameAs(theirs);

    /// <summary>The node that keeps these declarations.</summary>
    internal MeshNode ToNode(string partition, JsonSerializerOptions options) =>
        new(NodeId, $"{partition}/_Activity")
        {
            Name = $"Import declarations ({partition})",
            NodeType = ActivityNodeType.NodeType,
            MainNode = partition,
            State = MeshNodeState.Active,
            Content = new ActivityLog(ActivityCategory.Import)
            {
                Id = NodeId,
                HubPath = partition,
                Status = ActivityStatus.Succeeded,
                ReturnValue = JsonSerializer.SerializeToElement(Replicas, options),
            },
        };
}

/// <summary>The import's reads and writes of <see cref="ImportDeclarations"/>.</summary>
internal static class ImportDeclarationExtensions
{
    /// <summary>This process as an importing replica, or null where there is no cluster and so no second one.</summary>
    internal static ImportingReplica? GetImportingReplica(this IMessageHub hub) =>
        hub.ServiceProvider.GetService<IClusterMembership>() is { LocalIdentity.Length: > 0 } membership
            ? new ImportingReplica(membership, BootProgress.CurrentProcessStart())
            : null;

    /// <summary>The declarations this node keeps.</summary>
    internal static ImportDeclarations ToImportDeclarations(this MeshNode? node, JsonSerializerOptions options) =>
        node?.ContentAs<ActivityLog>(options)?.ReturnValue is { } value
        && value.Deserialize<ImmutableDictionary<string, ReplicaDeclaration>>(options) is { } replicas
            ? new ImportDeclarations(replicas)
            : ImportDeclarations.None;

    /// <summary>
    /// Records what <paramref name="replica"/> declares and emits null when it may import, or the
    /// outcome with which it yields (<see cref="StaticRepoImportResult.Yielded"/>). A contributor
    /// another replica has and this one lacks is a Warning. A record that stays unreadable or
    /// unwritable after <see cref="Waits"/> makes the replica yield, unless the cluster knows it to be
    /// the only member: then nobody can disagree with it.
    ///
    /// <para>A record whose owner is RECYCLING is a state that passes, and a roll can cause it: a Warning,
    /// and whoever owns the source asks again (Systemorph/MeshWeaver.Plugins#9070). Any other fault of
    /// the record is an Error.</para>
    /// </summary>
    /// <param name="hub">The import hub.</param>
    /// <param name="source">The source being imported.</param>
    /// <param name="fingerprint">The fingerprint of what this replica declares.</param>
    /// <param name="replica">This replica.</param>
    /// <param name="write">The importer's own upsert, which writes bookkeeping as System.</param>
    /// <param name="logger">Optional logger.</param>
    internal static IObservable<string?> DeclareImport(
        this IMessageHub hub, IStaticRepoSource source, string fingerprint, ImportingReplica replica,
        Func<MeshNode, IObservable<int>> write, ILogger? logger) =>
        Observable.Defer(() =>
                hub.GetMeshNode($"{source.Partition}/_Activity/{ImportDeclarations.NodeId}", TimeSpan.FromSeconds(10)))
            .Take(1)
            .Select(node => node.ToImportDeclarations(hub.JsonSerializerOptions))
            .SelectMany(before =>
            {
                var now = before.WithDeclaration(replica, fingerprint, source.Contributors);
                // A replica re-checking the same declaration must not add a write per import.
                return (now.AgreesOn(replica, before)
                        ? Observable.Return(0)
                        : write(now.ToNode(source.Partition, hub.JsonSerializerOptions)))
                    .Select(_ => now);
            })
            .RetryWhen(faults => faults
                .Select((fault, attempt) => attempt < Waits.Length
                    ? Observable.Timer(Waits[attempt])
                    : Observable.Throw<long>(fault))
                .Concat())
            .Select(now =>
            {
                if (now.AbsentFrom(replica) is { IsEmpty: false } absent)
                    logger?.LogWarning(
                        "[StaticRepoImport] {Partition}: this replica's declaration is INCOMPLETE — it lacks "
                        + "{Absent}, which another replica declared. An absent contributor is not a removal: "
                        + "nothing of theirs is pruned. If their module was meant to load here, it did not.",
                        source.Partition, string.Join(", ", absent));
                if (now.Overruling(replica) is not { } overruling)
                    return null;
                logger?.LogInformation(
                    "[StaticRepoImport] {Partition}: a running replica declares newer or more complete "
                    + "content ({Overruling}, first declared {Since:u}); this replica's {Fingerprint} was "
                    + "not imported: nothing written, nothing pruned.",
                    source.Partition, overruling.Fingerprint, overruling.Since, fingerprint);
                return StaticRepoImportResult.SupersededOutcome;
            })
            .Catch<string?, Exception>(ex =>
            {
                // A leaving process is refused every read and write until it is gone, so it imports
                // nothing, not even as the last member. Its successor does.
                var leaving = hub.IsLeaving();
                var yields = leaving || !replica.IsAlone;
                logger?.Log(leaving || ex.IsRecyclingRecord() ? LogLevel.Warning : LogLevel.Error, ex,
                    "[StaticRepoImport] {Partition}: the record of what each replica declares could not be "
                    + "read or written. {Consequence}", source.Partition,
                    leaving
                        ? "This process is stopping, so it imports nothing and prunes nothing."
                        : yields
                            ? "Other replicas may be running, so this one imports nothing and prunes nothing "
                              + "until its source's owner asks again."
                            : "This is the only replica, so it imports.");
                return Observable.Return(yields ? StaticRepoImportResult.OrderUnknownOutcome : null);
            });

    /// <summary>Whether the record's owner refused because its address is recycling, on the read or on the write.</summary>
    private static bool IsRecyclingRecord(this Exception fault) =>
        fault is AddressRecyclingException
            or StaticRepoImporter.UpsertRefusedException { Reason: NodeUpsertRejectionReason.AddressRecycling };

    /// <summary>The waits between attempts at a record that cannot be read or written.</summary>
    private static readonly ImmutableArray<TimeSpan> Waits = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];
}
