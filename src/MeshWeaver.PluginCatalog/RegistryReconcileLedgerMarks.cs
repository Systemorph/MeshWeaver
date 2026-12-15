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
///
/// <para><b>A heartbeat is not a change.</b> Every replica's safety-net pass ends with a mark that
/// sets <see cref="RegistryReconcileEntry.LastReconciledAt"/> to its own clock and re-states what the
/// registry serves — which, between publications, is exactly what the ledger already says. Applied
/// literally, every pass of every replica moved that one timestamp, so the ledger was rewritten
/// <c>replicas × passes</c> times an hour, and any two of those writes that met inside the owner's
/// acknowledgement window refused each other's <see cref="RegistryReconcileLedger.UpdatedAt"/>
/// (<c>[MergeGuard] … 'updatedAt'</c> + <c>OWNER_NACK_REENQUEUE … Conflict</c>) — measured on a
/// seven-replica portal as 44 lines a day after the coalescing and mark fixes. A mark whose ONLY
/// effect is to advance <c>LastReconciledAt</c> by less than the liveness granularity now keeps the
/// live entry, so it writes nothing: an installation records "reconciled recently" about once per
/// granularity, whichever replica gets there first, and a write is left only for a real change
/// (what is served, what is undelivered, a fault, a pending flag, the route a pass came by).</para>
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
    /// <param name="liveness">How far a mark that changes nothing but
    /// <see cref="RegistryReconcileEntry.LastReconciledAt"/> must move it before it counts as a change
    /// (see the type's remarks). <see cref="TimeSpan.Zero"/> records every move.</param>
    public static RegistryReconcileLedger? Apply(
        RegistryReconcileLedger? live, IReadOnlyList<LedgerMark> marks, DateTimeOffset now,
        TimeSpan liveness = default)
        => Fold(live, marks, now, liveness, out var changed) is var next && changed ? next : null;

    /// <summary>A new ledger holding <paramref name="marks"/> applied to no entries — the content of
    /// the first write on an installation that has none. Pure.</summary>
    public static RegistryReconcileLedger Seed(IReadOnlyList<LedgerMark> marks, DateTimeOffset now)
        => Fold(null, marks, now, TimeSpan.Zero, out _);

    private static RegistryReconcileLedger Fold(
        RegistryReconcileLedger? live, IReadOnlyList<LedgerMark> marks, DateTimeOffset now, TimeSpan liveness,
        out bool changed)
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
                entries[at] = KeepIfHeartbeat(entries[at], mark.Mutate(entries[at]), liveness);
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

    /// <summary>
    /// <paramref name="current"/> when <paramref name="next"/> differs from it only by a
    /// <see cref="RegistryReconcileEntry.LastReconciledAt"/> less than <paramref name="liveness"/>
    /// later (or earlier — an older clock never moves the ledger back); otherwise
    /// <paramref name="next"/>. Lists are compared element by element: a pass re-states
    /// <see cref="RegistryReconcileEntry.Served"/> as a NEW list, and the record's own equality would
    /// call two lists with the same rows different. Pure.
    /// </summary>
    internal static RegistryReconcileEntry KeepIfHeartbeat(
        RegistryReconcileEntry current, RegistryReconcileEntry next, TimeSpan liveness)
    {
        if (ReferenceEquals(current, next) || liveness <= TimeSpan.Zero)
            return next;
        if (current.LastReconciledAt is not { } was || next.LastReconciledAt is not { } now)
            return next;
        if (now - was >= liveness)
            return next;
        if (!SameRows(current.Served, next.Served) || !SameRows(current.UndeliveredModules, next.UndeliveredModules))
            return next;
        var a = current with { LastReconciledAt = null, Served = null, UndeliveredModules = null };
        var b = next with { LastReconciledAt = null, Served = null, UndeliveredModules = null };
        return a == b ? current : next;
    }

    private static bool SameRows<T>(ImmutableList<T>? a, ImmutableList<T>? b) =>
        a is null ? b is null : b is not null && a.SequenceEqual(b);
}
