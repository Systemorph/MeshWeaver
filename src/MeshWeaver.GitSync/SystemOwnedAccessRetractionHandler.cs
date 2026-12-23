using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.GitSync;

/// <summary>
/// 🚨 THE MOMENT A PARTITION GAINS A <b>ONE-WAY</b> <c>_GitSync</c> IT BECOMES SYSTEM-OWNED — so
/// every privileged account grant on it is retracted, right there.
///
/// <para><b>A bijective sync is exempt</b>, and that is not a loophole: with <c>twoWay: true</c> a
/// node edited on the server is preserved and committed back, so the mesh copy is the working copy
/// and the people editing it must be able to write. Retracting there would leave a space that
/// advertises two-way editing which only the importer may perform. One definition governs both
/// this sweep and the write boundary: <c>AccessAssignmentGuard.IsSystemOwned</c>.</para>
///
/// <para><b>The window this closes.</b> <c>AccessAssignmentGuard.IsForbiddenOnSystemOwned</c> makes
/// it impossible to WRITE such a grant onto a space that is already system-owned, and
/// <c>EnsurePartitionBootstrap</c> stopped re-minting one on every deploy. Neither helps when the
/// order is reversed: a Space hand-created by a person is an ORDINARY space for as long as it takes
/// to wire the sync, its creator gets Admin the ordinary way, and that grant then sits on a space
/// the repo owns — legal when written, wrong one second later.</para>
///
/// <para>Measured on memex 2026-08-04: <c>SST/_Access/rbuergi_Access</c> (Admin) at 14:48:07,
/// <c>SST/_GitSync</c> at 14:48:14. Seven seconds. Seventeen Admin grants across three meshes
/// entered through that window, and nothing anywhere reported them — the space looked correct,
/// the content synced, the pages rendered.</para>
///
/// <para><b>Why retract rather than refuse the sync.</b> Refusing to wire <c>_GitSync</c> while a
/// grant exists turns a deploy into a permissions error at the worst moment and teaches people to
/// hand-clean access lists. Retracting states the invariant instead: the repo owns this space now,
/// so nobody else does. It is also SELF-HEALING — a mesh that already drifted converges the next
/// time its sync is (re)wired.</para>
///
/// <para><b>What survives, deliberately:</b> <c>Viewer</c>/<c>Commenter</c> entitlements (a
/// purchase, a redeemed coupon, an admin-issued grant — the only door into a gated plugin), every
/// <c>Denied</c> assignment (that IS the gating), and <c>system-security</c> itself (the identity
/// the importer writes under — retracting it would make the space unwritable by anything).</para>
///
/// <para>🚨 <b>The space's last administrator does NOT survive, and the pre-spare that used to hold
/// one back is gone</b> (#5140). It existed because the last-admin invariant
/// (<c>SpaceAdminInvariantValidator</c> — "a space must always have at least one admin") refused
/// exactly that delete (#1120), which made issuing it a guaranteed rejection; the invariant now
/// exempts a system-owned partition, because its administrator is the System identity, which holds
/// <c>Permission.All</c> WITHOUT an assignment node. Keeping the pre-spare alongside that exemption
/// would have been worse than either alone: the sweep would still never issue the delete, so the
/// grant survived with nothing reporting it, and the stated escape — "retracted the next time the
/// sync is wired once another admin exists" — could never occur, because the write boundary refuses
/// that second Admin. That circularity is what made the documented end state unreachable.</para>
///
/// <para>Best-effort by design (<c>FailsCreateOnError</c> stays false): a partition that cannot be
/// swept must not block its own sync from being configured. Every retraction is logged at Warning
/// naming the subject and the space, because access silently disappearing is its own bug class.</para>
/// </summary>
public sealed class SystemOwnedAccessRetractionHandler(
    IMessageHub hub,
    IMeshService meshService,
    IStorageAdapter persistence,
    AccessService? accessService,
    ILogger<SystemOwnedAccessRetractionHandler>? logger) : INodePostCreationHandler
{
    /// <summary>Fires for the sync-config node — the thing whose existence MAKES a space system-owned.</summary>
    public string NodeType => GitHubSyncService.ConfigNodeType;

    public IObservable<Unit> Handle(MeshNode createdNode, string? createdBy)
    {
        // The config lives at {partition}/_GitSync, so the owning partition is its namespace's
        // first segment. A root-level config owns nothing and is not this handler's business.
        var partition = AccessAssignmentGuard.PartitionOf(createdNode.Namespace ?? "");
        if (string.IsNullOrEmpty(partition))
            return Observable.Return(Unit.Default);

        // 🚨 A BIJECTIVE sync does not make the space system-owned — there the mesh nodes ARE the
        // working copy, server-side edits are preserved and committed back, and the people making
        // them need write access. Sweeping their grants away the moment the sync is wired would
        // make two-way editing unusable by everyone except the importer, which is the opposite of
        // what wiring it asked for. Read the direction off the node whose creation triggered this,
        // so the decision costs no extra probe and cannot disagree with the write boundary.
        if (AccessAssignmentGuard.IsTwoWay(createdNode, hub.JsonSerializerOptions))
        {
            logger?.LogInformation(
                "[SystemOwned] '{Partition}' syncs BIJECTIVELY — its mesh nodes are the working "
                + "copy, so write grants stand and nothing is retracted.", partition);
            return Observable.Return(Unit.Default);
        }

        // 🚨 A config that names no repository is not a sync (#5140) — the settings tab mints an
        // empty one just by being opened. Retracting there would strip an ordinary Space of its
        // administrators because someone LOOKED at its sync settings. Same predicate as the write
        // boundary and the permission fold (AccessAssignmentGuard.IsSystemOwned).
        if (!AccessAssignmentGuard.IsSystemOwned(createdNode, hub.JsonSerializerOptions))
        {
            logger?.LogInformation(
                "[SystemOwned] '{Partition}/_GitSync' names no repository yet — nothing is synced, so "
                + "nothing is retracted.", partition);
            return Observable.Return(Unit.Default);
        }

        var accessFolder = $"{partition}/_Access";

        return persistence.ListChildPaths(accessFolder)
            .Take(1)
            .Catch<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths), Exception>(ex =>
            {
                // Retract what could be read; say that the rest was not looked at.
                logger?.LogWarning(ex,
                    "[SystemOwned] could not list '{Folder}' completely; a grant that was not listed is not retracted",
                    accessFolder);
                return Observable.Return<(IEnumerable<string>, IEnumerable<string>)>(
                    ex is ChildListingIncompleteException partial
                        ? (partial.NodePaths, partial.DirectoryPaths)
                        : ([], []));
            })
            .SelectMany(children =>
            {
                var paths = children.NodePaths?.ToArray() ?? [];
                return paths.Length == 0
                    ? Observable.Return<IList<MeshNode>>([])
                    : persistence.ReadMany(paths, hub.JsonSerializerOptions).ToList();
            })
            .SelectMany(grants => RetractAll(partition, grants));
    }

    private IObservable<Unit> RetractAll(string partition, IList<MeshNode> grants)
    {
        // The SAME predicate the write boundary uses — one rule, two enforcement points, so a
        // grant that could not be created here can never survive here either.
        var candidates = grants
            .Select(n => (Node: n, Assignment: n.ContentAs<AccessAssignment>(hub.JsonSerializerOptions)))
            .ToArray();

        var doomed = candidates
            .Where(c => AccessAssignmentGuard.IsForbiddenOnSystemOwned(
                c.Node, c.Assignment, systemOwned: true, out _))
            .ToArray();

        if (doomed.Length == 0)
            return Observable.Return(Unit.Default);

        // 🚨 EVERY doomed grant goes, the partition's last administrator included — and the
        // pre-spare that used to hold one back is GONE (#5140).
        //
        // It was there because the last-admin invariant refused exactly that delete
        // (SpaceAdminInvariantValidator, #1120), so issuing it was a guaranteed rejection and
        // detecting it up front turned a fail-level "FAILED to retract" into a stated outcome.
        // That reasoning was sound while the refusal stood. It no longer does: the invariant now
        // exempts a system-owned partition, whose administrator is the System identity — which
        // holds Permission.All WITHOUT an assignment node, which is why no grant has to survive
        // to keep the partition manageable.
        //
        // Leaving the pre-spare in place would have made the exemption INERT, and in the worst way:
        // the sweep would still never issue the delete, so the grant would survive with nothing
        // reporting it, and each pass would spare it again. "Self-heals the next time the sync is
        // wired once another admin exists" could never happen either, because the write boundary
        // refuses that second Admin. That circularity is what made the documented end state
        // unreachable, and removing this is the half that actually opens it.
        var doomedList = doomed
            .Select(c => c.Node.Path)
            .ToArray();

        logger?.LogWarning(
            "[SystemOwned] retracting {Count} privileged grant(s) — the partition is now system-owned "
            + "and only {System} may write it: {Paths}",
            doomedList.Length, WellKnownUsers.System, string.Join(", ", doomedList));

        // Sequential (Concat, never Merge): these are node deletes into a partition that may have
        // been created seconds ago, and a fan-out of cold per-node hub activations is what crashes
        // writes into a fresh partition. Under System — the retraction is the platform's decision,
        // not the caller's, and the caller may hold no rights on the space at all.
        return AsSystem(() => doomedList
            .Select(path => meshService.DeleteNode(path)
                .Take(1)
                .Select(_ => Unit.Default)
                .Catch<Unit, Exception>(ex =>
                {
                    logger?.LogError(ex,
                        "[SystemOwned] FAILED to retract '{Path}' — it still grants write access to a "
                        + "system-owned space", path);
                    return Observable.Return(Unit.Default);
                }))
            .Concat()
            .DefaultIfEmpty(Unit.Default)
            .TakeLast(1));
    }

    /// <summary>Establishes the System identity on the write's own subscribe thread — mirrors
    /// <c>MeshExtensions.AsSystem</c>, so the deletes are attributed to the platform.</summary>
    private IObservable<T> AsSystem<T>(Func<IObservable<T>> write)
        => accessService.RunAsSystem(write);
}
