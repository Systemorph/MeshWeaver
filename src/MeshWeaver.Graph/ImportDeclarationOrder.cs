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

/// <summary>
/// Who is importing: this process as the cluster knows it, the host it runs on, and when it started.
/// </summary>
/// <param name="Membership">The cluster's membership — who else is running.</param>
/// <param name="Host">The host name, which survives a restart of the process inside the same pod.</param>
/// <param name="StartedAt">When this process started.</param>
internal sealed record ImportingReplica(IClusterMembership Membership, string Host, DateTimeOffset StartedAt)
{
    /// <summary>This process, or null where there is no cluster and so no second replica.</summary>
    internal static ImportingReplica? Of(IMessageHub hub) =>
        hub.ServiceProvider.GetService<IClusterMembership>() is { LocalIdentity.Length: > 0 } membership
            ? new ImportingReplica(membership, Environment.MachineName, BootProgress.CurrentProcessStart())
            : null;
}

/// <summary>What one replica declares for a partition.</summary>
/// <param name="Host">The host the replica runs on.</param>
/// <param name="Fingerprint">The fingerprint of the content it declares.</param>
/// <param name="Since">Since when that host has declared this content.</param>
internal sealed record ReplicaDeclaration(string Host, string Fingerprint, DateTimeOffset Since);

/// <summary>
/// 🚨 <b>The order between two replicas that declare DIFFERENT content for one partition</b>
/// (MeshWeaver#10332, policy <c>declared-not-derived</c>).
///
/// <para><b>The defect.</b> A roll that changes only settings runs old and new replicas side by side,
/// and each one's catalogue source declares its own content. Each import pruned what the other had
/// just written, because a path missing from ITS source and present in the import manifest reads as
/// "the source dropped it". A watcher that restores missing nodes then made it a loop for as long as
/// the two ran together, and every delete tore down a hub that still had messages in flight.</para>
///
/// <para><b>The order.</b> Each replica records what it declares in
/// <c>{Partition}/_Activity/import-declarations</c>. A replica yields — it writes and prunes
/// nothing — when another LIVE replica declares different content and has done so since a later
/// moment. That moment is the process start, not a build number, so a deliberate rollback wins: its
/// replicas are the ones started last. Two details keep it honest:</para>
/// <list type="bullet">
///   <item>a process restarted on the same host with the same content keeps its earlier moment, so an
///     old replica that crashes during a roll does not become the newest;</item>
///   <item>only a replica the cluster positively knows to be running counts, so a failed roll whose
///     new replicas are gone hands the partition back to the ones still serving.</item>
/// </list>
/// </summary>
internal static class ImportDeclarationOrder
{
    private const string DeclarationsId = "import-declarations";

    /// <summary>How many departed replicas are remembered. Every live one is always kept.</summary>
    internal const int MaxDeparted = 20;

    /// <summary>Path of the partition's record of who declares what.</summary>
    internal static string DeclarationsPath(string partition) => $"{partition}/_Activity/{DeclarationsId}";

    /// <summary>
    /// <paramref name="current"/> with this replica's own declaration recorded, and departed replicas
    /// beyond <see cref="MaxDeparted"/> forgotten. Pure.
    /// </summary>
    internal static ImmutableDictionary<string, ReplicaDeclaration> Record(
        ImmutableDictionary<string, ReplicaDeclaration> current, ImportingReplica replica, string fingerprint)
    {
        var me = replica.Membership.LocalIdentity;
        var since = current.Values
            .Where(d => string.Equals(d.Host, replica.Host, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.Since)
            .FirstOrDefault() is { } last && last.Fingerprint == fingerprint && last.Since < replica.StartedAt
                ? last.Since
                : replica.StartedAt;
        var forgotten = current
            .Where(e => e.Key != me && replica.Membership.StateOf(e.Key) != ClusterMemberState.Alive)
            .OrderByDescending(e => e.Value.Since)
            .Skip(MaxDeparted)
            .Select(e => e.Key);
        return current.RemoveRange(forgotten)
            .SetItem(me, new ReplicaDeclaration(replica.Host, fingerprint, since));
    }

    /// <summary>
    /// The live replica whose different declaration came later than this one's, or null when this
    /// replica may import. Two that start at the same instant are ordered by fingerprint, so exactly
    /// one of them yields. Pure.
    /// </summary>
    internal static ReplicaDeclaration? Newer(
        ImmutableDictionary<string, ReplicaDeclaration> declarations, ImportingReplica replica)
    {
        var me = replica.Membership.LocalIdentity;
        if (!declarations.TryGetValue(me, out var mine))
            return null;
        return declarations
            .Where(e => e.Key != me
                        && e.Value.Fingerprint != mine.Fingerprint
                        && (e.Value.Since > mine.Since
                            || e.Value.Since == mine.Since
                            && string.CompareOrdinal(e.Value.Fingerprint, mine.Fingerprint) > 0)
                        && replica.Membership.StateOf(e.Key) == ClusterMemberState.Alive)
            .Select(e => e.Value)
            .OrderByDescending(d => d.Since)
            .FirstOrDefault();
    }

    /// <summary>
    /// Records what this replica declares and emits the newer declaration it must yield to, or null.
    /// A record that cannot be read or written never stops an import: it warns and emits null.
    /// </summary>
    /// <param name="hub">The import hub.</param>
    /// <param name="partition">The partition being imported.</param>
    /// <param name="fingerprint">The fingerprint of what this replica declares.</param>
    /// <param name="replica">This replica.</param>
    /// <param name="write">The importer's own upsert, which writes bookkeeping as System.</param>
    /// <param name="logger">Optional logger.</param>
    internal static IObservable<ReplicaDeclaration?> NewerThanThisReplica(
        IMessageHub hub, string partition, string fingerprint, ImportingReplica replica,
        Func<MeshNode, IObservable<int>> write, ILogger? logger) =>
        hub.GetMeshNode(DeclarationsPath(partition), TimeSpan.FromSeconds(10))
            .Take(1)
            .Select(node => Parse(node, hub.JsonSerializerOptions))
            .SelectMany(current =>
            {
                var recorded = Record(current, replica, fingerprint);
                var newer = Newer(recorded, replica);
                // Written only when something changed: a replica re-checking the same declaration
                // must not add a write per import.
                return current.TryGetValue(replica.Membership.LocalIdentity, out var before)
                       && before == recorded[replica.Membership.LocalIdentity]
                    ? Observable.Return(newer)
                    : write(Node(partition, recorded, hub.JsonSerializerOptions)).Select(_ => newer);
            })
            .Catch<ReplicaDeclaration?, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "[StaticRepoImport] {Partition}: the record of what each replica declares could not be "
                    + "read or written — importing without an order between replicas.", partition);
                return Observable.Return<ReplicaDeclaration?>(null);
            });

    private static ImmutableDictionary<string, ReplicaDeclaration> Parse(MeshNode? node, JsonSerializerOptions options) =>
        node?.ContentAs<ActivityLog>(options)?.ReturnValue is { } value
            ? value.Deserialize<ImmutableDictionary<string, ReplicaDeclaration>>(options)
              ?? ImmutableDictionary<string, ReplicaDeclaration>.Empty
            : ImmutableDictionary<string, ReplicaDeclaration>.Empty;

    private static MeshNode Node(
        string partition, ImmutableDictionary<string, ReplicaDeclaration> declarations, JsonSerializerOptions options) =>
        new(DeclarationsId, $"{partition}/_Activity")
        {
            Name = $"Import declarations ({partition})",
            NodeType = ActivityNodeType.NodeType,
            MainNode = partition,
            State = MeshNodeState.Active,
            Content = new ActivityLog(ActivityCategory.Import)
            {
                Id = DeclarationsId,
                HubPath = partition,
                Status = ActivityStatus.Succeeded,
                ReturnValue = JsonSerializer.SerializeToElement(declarations, options),
            },
        };
}
