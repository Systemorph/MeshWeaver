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
/// <para>🚨 What the directory is WORTH — whether a complete read has been applied, whether the read
/// has failed — is part of the same snapshot, never a field beside it. A miss only means "no such
/// user" together with "and the directory is complete", so a caller has to take both from ONE read.
/// They used to be separate: a lookup that found the index still empty and then read the hydrated
/// flag after the first snapshot had landed in between answered a definitive "no such user" about a
/// person the directory held (MeshWeaver.Plugins#8305).</para>
///
/// <para>Pure and dependency-free, so every transition is unit-testable without a mesh. Writes are
/// serialised by a lock and publish a new snapshot; reads take the current snapshot without locking.</para>
/// </summary>
internal sealed class UserEmailIndex
{
    /// <summary>One immutable state of the directory. Take it ONCE per question
    /// (<see cref="Current"/>) and answer the whole question from it.</summary>
    internal sealed record Snapshot(
        ImmutableDictionary<string, (MeshNode Node, string Email)> ByKey,
        ImmutableDictionary<string, ImmutableDictionary<string, MeshNode>> ByEmail)
    {
        /// <summary>No entries, and not authoritative: nothing has been read yet.</summary>
        public static Snapshot Empty { get; } = new(
            ImmutableDictionary.Create<string, (MeshNode, string)>(StringComparer.OrdinalIgnoreCase),
            ImmutableDictionary.Create<string, ImmutableDictionary<string, MeshNode>>(StringComparer.OrdinalIgnoreCase));

        /// <summary>True once a complete read is applied: only then is a miss an answer.</summary>
        public bool Hydrated { get; init; }

        /// <summary>True once ANY complete read was applied; a re-open does not lower it.</summary>
        public bool EverHydrated { get; init; }

        /// <summary>Why the read behind the directory ended, or <c>null</c> while it is live.</summary>
        public string? Failure { get; init; }

        /// <summary>
        /// Every account that carries <paramref name="email"/> (case-insensitive): empty when none, one
        /// node when the address names exactly one account, and more than one when it is shared — which
        /// the caller must treat as "resolves to nobody", never as a pick.
        /// </summary>
        public ImmutableArray<MeshNode> Resolve(string email)
            => !string.IsNullOrEmpty(email) && ByEmail.TryGetValue(email, out var holders)
                ? [.. holders.Values]
                : [];

        /// <summary>The address the account with id <paramref name="id"/> carries, or <c>null</c>.</summary>
        public string? EmailOf(string id) => ByKey.TryGetValue(id, out var entry) ? entry.Email : null;

        /// <summary>This state with <paramref name="node"/>'s address set to <paramref name="email"/>
        /// (none when null/empty), replacing whatever the account carried.</summary>
        public Snapshot With(MeshNode node, string? email)
        {
            var key = KeyOf(node);
            if (string.IsNullOrEmpty(key))
                return this;
            var s = Without(key);
            if (string.IsNullOrEmpty(email))
                return s;
            var holders = s.ByEmail.TryGetValue(email, out var existing)
                ? existing
                : ImmutableDictionary.Create<string, MeshNode>(StringComparer.OrdinalIgnoreCase);
            return s with
            {
                ByKey = s.ByKey.SetItem(key, (node, email)),
                ByEmail = s.ByEmail.SetItem(email, holders.SetItem(key, node)),
            };
        }

        /// <summary>This state without the account <paramref name="key"/>; other holders of its address stay.</summary>
        public Snapshot Without(string key)
        {
            if (!ByKey.TryGetValue(key, out var prior))
                return this;
            var byEmail = ByEmail;
            if (byEmail.TryGetValue(prior.Email, out var holders))
            {
                var remaining = holders.Remove(key);
                byEmail = remaining.IsEmpty ? byEmail.Remove(prior.Email) : byEmail.SetItem(prior.Email, remaining);
            }
            return this with { ByKey = ByKey.Remove(key), ByEmail = byEmail };
        }
    }

    private readonly Lock _gate = new();
    private Snapshot _current = Snapshot.Empty;

    /// <summary>The directory as it is now. One read, one consistent state.</summary>
    public Snapshot Current => Volatile.Read(ref _current);

    /// <summary>The account key: the node's <c>Id</c> (the username), or its path when it has none.</summary>
    public static string KeyOf(MeshNode node) => string.IsNullOrEmpty(node.Id) ? node.Path : node.Id;

    /// <summary>
    /// A new read is being opened: drops every entry, the failure and the authority in ONE step, so no
    /// reader sees a dead read's rows, nor an empty directory that claims to be complete.
    /// </summary>
    public void Reopen() => Update(s => Snapshot.Empty with { EverHydrated = s.EverHydrated });

    /// <summary>The read behind the directory ended: a miss is no longer evidence of anything.</summary>
    public void Fail(string reason) => Update(s => s with { Failure = reason });

    /// <summary>
    /// Applies a complete read. It is built aside and published in one step, together with the
    /// authority it carries: until then a reader keeps getting the state before it.
    /// </summary>
    public void Replace(IEnumerable<(MeshNode Node, string? Email)> accounts)
    {
        var next = Snapshot.Empty with { Hydrated = true, EverHydrated = true };
        foreach (var (node, email) in accounts)
            next = next.With(node, email);
        Update(_ => next);
    }

    private void Update(Func<Snapshot, Snapshot> change)
    {
        lock (_gate)
            Volatile.Write(ref _current, change(_current));
    }

    /// <summary>
    /// Records <paramref name="node"/>'s current address, replacing whatever address the same account
    /// carried before. A <c>null</c>/empty <paramref name="email"/> means the account carries no address
    /// any more: its previous address stops resolving to it.
    /// </summary>
    public void Upsert(MeshNode node, string? email) => Update(s => s.With(node, email));

    /// <summary>Removes the account <paramref name="node"/> names; any other holder of its address stays.</summary>
    public void Remove(MeshNode node) => Update(s => s.Without(KeyOf(node) ?? ""));

    /// <inheritdoc cref="Snapshot.Resolve"/>
    public ImmutableArray<MeshNode> Resolve(string email) => Current.Resolve(email);

    /// <inheritdoc cref="Snapshot.EmailOf"/>
    public string? EmailOf(string id) => Current.EmailOf(id);
}
