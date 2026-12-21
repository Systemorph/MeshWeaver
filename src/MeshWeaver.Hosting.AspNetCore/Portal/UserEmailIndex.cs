using System.Collections.Immutable;
using MeshWeaver.Mesh;

namespace MeshWeaver.Hosting.AspNetCore.Portal;

/// <summary>
/// The two directions of the user directory — <c>email → accounts</c> and <c>id → (node, email)</c> —
/// held as ONE immutable snapshot, so the email direction is always DERIVED from the per-account
/// record and can never disagree with it.
///
/// <para>Why derived: the email direction used to be a separate last-write-wins map. An account whose
/// address changed kept its OLD address resolving to it until the next full reset, removing one of two
/// accounts that shared an address dropped the address for the other, and an address carried by two
/// accounts resolved to whichever node the index happened to read last. Each account now has exactly
/// one entry, its address set is recomputed from that entry on every change, and an address carried by
/// more than one account is reported as such (<see cref="Resolve"/>) instead of being decided by read
/// order.</para>
///
/// <para>Pure and dependency-free, so every transition is unit-testable without a mesh. Writes are
/// serialised by a lock and publish a new snapshot; reads take the current snapshot without locking.</para>
/// </summary>
internal sealed class UserEmailIndex
{
    private sealed record Snapshot(
        ImmutableDictionary<string, (MeshNode Node, string Email)> ByKey,
        ImmutableDictionary<string, ImmutableDictionary<string, MeshNode>> ByEmail)
    {
        public static Snapshot Empty { get; } = new(
            ImmutableDictionary.Create<string, (MeshNode, string)>(StringComparer.OrdinalIgnoreCase),
            ImmutableDictionary.Create<string, ImmutableDictionary<string, MeshNode>>(StringComparer.OrdinalIgnoreCase));
    }

    private readonly Lock _gate = new();
    private Snapshot _current = Snapshot.Empty;

    /// <summary>The number of distinct addresses currently indexed.</summary>
    public int AddressCount => Volatile.Read(ref _current).ByEmail.Count;

    /// <summary>The account key: the node's <c>Id</c> (the username), or its path when it has none.</summary>
    public static string KeyOf(MeshNode node) => string.IsNullOrEmpty(node.Id) ? node.Path : node.Id;

    /// <summary>Drops every entry.</summary>
    public void Clear()
    {
        lock (_gate)
            Volatile.Write(ref _current, Snapshot.Empty);
    }

    /// <summary>
    /// Records <paramref name="node"/>'s current address, replacing whatever address the same account
    /// carried before. A <c>null</c>/empty <paramref name="email"/> means the account carries no address
    /// any more: its previous address stops resolving to it.
    /// </summary>
    public void Upsert(MeshNode node, string? email)
    {
        var key = KeyOf(node);
        if (string.IsNullOrEmpty(key))
            return;
        lock (_gate)
        {
            var s = Without(Volatile.Read(ref _current), key);
            if (!string.IsNullOrEmpty(email))
            {
                var holders = s.ByEmail.TryGetValue(email, out var existing)
                    ? existing
                    : ImmutableDictionary.Create<string, MeshNode>(StringComparer.OrdinalIgnoreCase);
                s = new Snapshot(
                    s.ByKey.SetItem(key, (node, email)),
                    s.ByEmail.SetItem(email, holders.SetItem(key, node)));
            }
            Volatile.Write(ref _current, s);
        }
    }

    /// <summary>Removes the account <paramref name="node"/> names; any other holder of its address stays.</summary>
    public void Remove(MeshNode node)
    {
        var key = KeyOf(node);
        if (string.IsNullOrEmpty(key))
            return;
        lock (_gate)
            Volatile.Write(ref _current, Without(Volatile.Read(ref _current), key));
    }

    private static Snapshot Without(Snapshot s, string key)
    {
        if (!s.ByKey.TryGetValue(key, out var prior))
            return s;
        var byEmail = s.ByEmail;
        if (byEmail.TryGetValue(prior.Email, out var holders))
        {
            var remaining = holders.Remove(key);
            byEmail = remaining.IsEmpty ? byEmail.Remove(prior.Email) : byEmail.SetItem(prior.Email, remaining);
        }
        return new Snapshot(s.ByKey.Remove(key), byEmail);
    }

    /// <summary>
    /// Every account that carries <paramref name="email"/> (case-insensitive): empty when none, one node
    /// when the address names exactly one account, and more than one when it is shared — which the
    /// caller must treat as "resolves to nobody", never as a pick.
    /// </summary>
    public ImmutableArray<MeshNode> Resolve(string email)
        => !string.IsNullOrEmpty(email) && Volatile.Read(ref _current).ByEmail.TryGetValue(email, out var holders)
            ? [.. holders.Values]
            : [];

    /// <summary>The address the account with id <paramref name="id"/> carries, or <c>null</c>.</summary>
    public string? EmailOf(string id)
        => Volatile.Read(ref _current).ByKey.TryGetValue(id, out var entry) ? entry.Email : null;
}
