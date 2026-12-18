using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using MeshWeaver.Messaging;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// This silo's view of which OTHER silos have begun to drain (#6865) — the cluster-wide drain signal
/// that Orleans membership cannot give, because a pod in its preStop drain stays <c>Active</c> there.
///
/// <para>Filled by <see cref="SiloDrainNoticeGrain"/> on this silo, which a draining silo calls through
/// <c>ClusterDrainAnnouncer</c>; read SYNCHRONOUSLY by <c>MessageHubGrain</c> when it picks the silo to
/// hand an instance singleton to, so a draining silo is never chosen. A mesh-owned silo singleton
/// (never <c>static</c>): it dies with the silo.</para>
///
/// <para>Entries are silo addresses, which carry the silo's generation, so an address is never
/// reused by a later process; <see cref="Retain"/> drops the ones membership no longer lists or
/// reports dead, so the set stays as small as the silos currently draining.</para>
/// </summary>
/// <param name="logger">Logger for the drain notices this silo records.</param>
internal sealed class ClusterDrainRoster(ILogger<ClusterDrainRoster> logger) : IDisposable
{
    private ImmutableHashSet<SiloAddress> draining = ImmutableHashSet<SiloAddress>.Empty;
    private readonly ISubject<Unit> changed = Subject.Synchronize(new Subject<Unit>());

    /// <summary>The silos currently known to be draining.</summary>
    public ImmutableHashSet<SiloAddress> Current => Volatile.Read(ref draining);

    /// <summary>True when <paramref name="silo"/> has announced that it is draining.</summary>
    /// <param name="silo">The silo to ask about.</param>
    public bool IsDraining(SiloAddress silo) => Current.Contains(silo);

    /// <summary>
    /// The roster now and on every change. The change subscription is made FIRST and the initial
    /// trigger merged in after it, so no change between the two is missed; both pass one per-subscriber
    /// gate before <see cref="Current"/> is read, so an observer is never called concurrently and never
    /// receives an older snapshot after a newer one (#6875 review).
    /// </summary>
    public IObservable<ImmutableHashSet<SiloAddress>> Changes =>
        Observable.Defer(() => changed
            .MergeInline(Observable.Return(Unit.Default))
            .Synchronize()
            .Select(_ => Current));

    /// <summary>Records that <paramref name="silo"/> has begun to drain.</summary>
    /// <param name="silo">The draining silo.</param>
    /// <returns><c>true</c> when this is news to this silo.</returns>
    public bool MarkDraining(SiloAddress silo)
    {
        if (!ImmutableInterlocked.Update(ref draining, set => set.Add(silo)))
            return false;
        logger.LogInformation(
            "[DRAIN] silo {Silo} has begun to drain — no instance singleton will be handed off to it",
            silo);
        changed.OnNext(Unit.Default);
        return true;
    }

    /// <summary>Drops every entry <paramref name="stillListed"/> rejects — a silo that has left.</summary>
    /// <param name="stillListed">True for a silo membership still lists as not dead.</param>
    public void Retain(Func<SiloAddress, bool> stillListed)
    {
        if (ImmutableInterlocked.Update(ref draining, set => set.Where(stillListed).ToImmutableHashSet()))
            changed.OnNext(Unit.Default);
    }

    /// <inheritdoc />
    public void Dispose() => changed.OnCompleted();
}

/// <summary>
/// The hand-off target of a draining instance singleton (#6865): RENDEZVOUS hashing over the grain key
/// and each candidate silo's identity, with a FIXED hash.
///
/// <para>🚨 <b>Fixed, never <c>string.GetHashCode</c>.</b> .NET randomises string hashing per PROCESS,
/// so the previous spread (<c>StringComparer.Ordinal.GetHashCode(key) % candidates</c>) gave every pod
/// its own answer for the same address. Two pods draining at once could therefore keep choosing EACH
/// OTHER. Here every process ranks the candidates for one address identically, so independent
/// draining pods agree on where it goes, and removing one candidate moves only the addresses that
/// had ranked it first.</para>
/// </summary>
internal static class DrainHandOffTarget
{
    /// <summary>
    /// The candidate with the highest <see cref="Score"/> for <paramref name="key"/>, or <c>null</c>
    /// when there is none. Ties (practically impossible) break by ordinal identity, so the answer never
    /// depends on the candidates' order.
    /// </summary>
    /// <param name="key">The grain key being handed off.</param>
    /// <param name="candidates">The silos it may go to.</param>
    /// <returns>The target silo, or <c>null</c>.</returns>
    public static SiloAddress? Choose(string key, IEnumerable<SiloAddress> candidates) =>
        Rank(key, candidates);

    /// <summary>
    /// The hand-off target among the REPLACEMENT COHORT of <paramref name="candidates"/>: the silos that
    /// run the same platform build as the most recently started candidate (MeshWeaver#8765).
    ///
    /// <para>🚨 <b>Why the cohort.</b> During a rolling update the candidates are a MIX of the generation
    /// being replaced and the one replacing it, and membership tells them apart by nothing. A singleton
    /// handed to a silo of the outgoing build moves again when that silo drains — and when the incoming
    /// build raised a package's platform floor, the outgoing silo cannot even LOAD the singleton's
    /// NodeType ("NOT RUN on this replica — package requires platform ≥ …"), so the address sits on a
    /// replica that serves nothing until that replica drains too. Measured on the control instance
    /// 2026-12-04: the fleet-watch sweeper's pod drained at 17:24:31Z, the address was handed to an
    /// outgoing-build pod, the sweep's next pass opened only at about 17:37Z and every replica filed the
    /// sweep OVERDUE at 17:28:44Z, although two replacement pods had been Active since 17:14Z and
    /// 17:20Z.</para>
    ///
    /// <para><b>The rule.</b> The candidate that STARTED last (<see cref="SiloAddress.Generation"/> is
    /// the silo's start instant) is a replacement pod in a roll forward and in a roll back alike, so its
    /// build names the cohort; the rendezvous pick then runs over that cohort only. A cluster of one build
    /// is one cohort and the pick is exactly <see cref="Choose(string, IEnumerable{SiloAddress})"/>. The
    /// cohort is named by the newest candidate whose build is KNOWN, and a candidate whose build is not
    /// known (an older build that publishes none, or a silo whose manifest has not arrived yet) is left
    /// out whenever any build is known — so the first roll onto this rule already avoids the outgoing
    /// pods, which publish nothing. With no build known at all, every candidate is eligible, exactly as
    /// before.</para>
    /// </summary>
    /// <param name="key">The grain key being handed off.</param>
    /// <param name="candidates">The silos it may go to.</param>
    /// <param name="buildOf">The platform build a silo runs, or <c>null</c> when it publishes none.</param>
    /// <returns>The target silo, or <c>null</c>.</returns>
    public static SiloAddress? Choose(
        string key, IEnumerable<SiloAddress> candidates, Func<SiloAddress, string?> buildOf)
    {
        var all = candidates.Select(silo => (Silo: silo, Build: buildOf(silo))).ToArray();
        var known = all.Where(c => c.Build is not null).ToArray();
        if (known.Length == 0)
            return Rank(key, all.Select(c => c.Silo));
        var cohort = known
            .OrderByDescending(c => c.Silo.Generation)
            .ThenBy(c => c.Silo.ToParsableString(), StringComparer.Ordinal)
            .First().Build;
        return Rank(key, known.Where(c => string.Equals(c.Build, cohort, StringComparison.Ordinal)).Select(c => c.Silo));
    }

    /// <summary>
    /// The hand-off target for an activation whose NodeType THIS process cannot load because it is below
    /// the type's package floor (MeshWeaver#8765): the <see cref="Choose(string, IEnumerable{SiloAddress}, Func{SiloAddress, string?})"/>
    /// pick, but only when that silo's build is KNOWN and differs from <paramref name="localBuild"/>.
    /// Otherwise <c>null</c> — the address stays: a silo of the same build is below the same floor, and a
    /// silo of an unknown build may be too, so moving there would only repeat the stall somewhere else.
    ///
    /// <para>Measured on the public instance 2026-12-08: a module generation raising the Hosting package's
    /// floor went live while the fleet-watch sweeper's address lived on an outgoing-build pod. It could not
    /// load its type there, every self-heal recycle re-placed it on that same pod, and the sweep stood still
    /// from 06:32Z to 06:44Z — until that pod drained — while two replacement pods were Active.</para>
    /// </summary>
    /// <param name="key">The grain key being handed off.</param>
    /// <param name="candidates">The silos it may go to (Active, not draining, not this one).</param>
    /// <param name="buildOf">The platform build a silo runs, or <c>null</c> when it publishes none.</param>
    /// <param name="localBuild">The build this process runs.</param>
    /// <returns>The target silo, or <c>null</c>.</returns>
    public static SiloAddress? ChooseAnotherBuild(
        string key, IEnumerable<SiloAddress> candidates, Func<SiloAddress, string?> buildOf, string localBuild)
    {
        // A process that cannot name its own build cannot tell "newer" from "the same": stay.
        if (string.IsNullOrWhiteSpace(localBuild))
            return null;
        var target = Choose(key, candidates, buildOf);
        return target is not null
               && buildOf(target) is { } build
               && !string.Equals(build, localBuild, StringComparison.Ordinal)
            ? target
            : null;
    }

    private static SiloAddress? Rank(string key, IEnumerable<SiloAddress> candidates) =>
        candidates
            .Select(silo => (Silo: silo, Identity: silo.ToParsableString()))
            .OrderByDescending(c => Score(key, c.Identity))
            .ThenBy(c => c.Identity, StringComparer.Ordinal)
            .Select(c => c.Silo)
            .FirstOrDefault();

    /// <summary>
    /// FNV-1a (64-bit) over the key's and the silo identity's UTF-16 code units, separated by a NUL,
    /// finished with the MurmurHash3 64-bit mixer so that identities differing only in their last
    /// characters (consecutive ports, generations) still spread. Identical in every process.
    /// </summary>
    /// <param name="key">The grain key.</param>
    /// <param name="siloIdentity">The candidate silo's parsable address.</param>
    /// <returns>The candidate's rank for this key — higher wins.</returns>
    internal static ulong Score(string key, string siloIdentity)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        foreach (var c in key)
            hash = (hash ^ c) * prime;
        hash = (hash ^ 0) * prime;
        foreach (var c in siloIdentity)
            hash = (hash ^ c) * prime;
        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        hash *= 0xc4ceb9fe1a85ec53UL;
        hash ^= hash >> 33;
        return hash;
    }
}
