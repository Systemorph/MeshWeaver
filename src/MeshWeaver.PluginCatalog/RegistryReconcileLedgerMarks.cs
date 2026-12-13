using System.Collections.Immutable;

namespace MeshWeaver.PluginCatalog;

/// <summary>One change to a registry's ledger entry, queued by <see cref="RegistryUpdateReconciler"/>
/// until it is written. <paramref name="Url"/> is the entry's key (already normalised);
/// <paramref name="Name"/> and <paramref name="Ref"/> seed the entry when the ledger has none yet.</summary>
internal sealed record LedgerMark(
    string Url,
    string Name,
    string Ref,
    Func<RegistryReconcileEntry, RegistryReconcileEntry> Mutate);

/// <summary>
/// How queued marks are applied to the registry reconcile ledger as it stands (MeshWeaver#7464).
///
/// <para><b>Why a mark and not a snapshot.</b> Every replica of a portal runs one
/// <see cref="RegistryUpdateReconciler"/>, and all of them record onto the ONE ledger node. A write
/// that projects a replica's own in-memory state replaces what the other replicas recorded; a write
/// that re-applies the replica's marks to the LIVE entry keeps it. The marks set fields, so applying
/// one again — on a conflict retry, or after a write whose verdict was lost — gives the same entry.</para>
///
/// <para><b>One entry per registry.</b> The ledger keeps its entries in a list, and a cross-hub
/// write of a list merges by element: two replicas changing the same entry from a stale base can
/// leave the old and the new element side by side until the refused <c>updatedAt</c> makes the
/// writer re-apply. The framework's array merge (<c>MeshNodePatchMerge.MergeArray</c>) keeps the
/// owner's live elements first and appends the writer's additions after them, so re-applying
/// collapses entries with the same key into the FIRST one — the owner's — then applies the marks.</para>
/// </summary>
internal static class RegistryReconcileLedgerMarks
{
    /// <summary>
    /// The ledger with <paramref name="marks"/> applied in order to <paramref name="live"/>, or
    /// <c>null</c> when that changes nothing — the caller then writes nothing. Pure.
    /// </summary>
    /// <param name="live">The ledger as it stands; <c>null</c> when there is none.</param>
    /// <param name="marks">The marks to apply, oldest first.</param>
    /// <param name="now">The <see cref="RegistryReconcileLedger.UpdatedAt"/> of a changed ledger.</param>
    public static RegistryReconcileLedger? Apply(
        RegistryReconcileLedger? live, IReadOnlyList<LedgerMark> marks, DateTimeOffset now)
        => Fold(live, marks, now, out var changed) is var next && changed ? next : null;

    /// <summary>A new ledger holding <paramref name="marks"/> applied to no entries — the content of
    /// the first write on an installation that has none. Pure.</summary>
    public static RegistryReconcileLedger Seed(IReadOnlyList<LedgerMark> marks, DateTimeOffset now)
        => Fold(null, marks, now, out _);

    private static RegistryReconcileLedger Fold(
        RegistryReconcileLedger? live, IReadOnlyList<LedgerMark> marks, DateTimeOffset now, out bool changed)
    {
        var before = live?.Registries ?? ImmutableList<RegistryReconcileEntry>.Empty;
        var entries = new List<RegistryReconcileEntry>(before.Count);
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in before)
        {
            var key = RegistryUpdateReconciler.Key(entry.Url);
            if (index.ContainsKey(key))
                continue;
            index[key] = entries.Count;
            entries.Add(entry);
        }

        foreach (var mark in marks)
        {
            if (index.TryGetValue(mark.Url, out var at))
            {
                entries[at] = mark.Mutate(entries[at]);
                continue;
            }
            index[mark.Url] = entries.Count;
            entries.Add(mark.Mutate(new RegistryReconcileEntry
            {
                Url = mark.Url,
                Name = mark.Name,
                Ref = mark.Ref,
            }));
        }

        if (live is not null && entries.SequenceEqual(before))
        {
            changed = false;
            return live;
        }
        changed = true;
        return (live ?? new RegistryReconcileLedger()) with
        {
            Registries = entries
                .OrderBy(e => e.Url, StringComparer.OrdinalIgnoreCase)
                .ToImmutableList(),
            UpdatedAt = now,
        };
    }
}
