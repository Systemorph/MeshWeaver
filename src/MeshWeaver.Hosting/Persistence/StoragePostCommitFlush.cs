using System;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting.Persistence;

/// <summary>
/// <see cref="IPostCommitFlush"/> for MeshNode per-node hubs: flushes the committed
/// MeshNode to the hub's <see cref="IStorageAdapter"/> so the patch handler's
/// <c>PatchDataResponse</c> ack guarantees durability (read-after-write). Mirrors the
/// commit → persist → respond shape the deleted <c>UpdateNodeRequest</c> handler used
/// (its <c>WriteAndPublishUpdated</c> chained the Ok response off the storage write).
/// Resolves <see cref="IStorageAdapter"/> lazily from the hub so partitioned routing
/// (<c>PersistenceService</c>) sends the write to the node's own partition.
/// No-ops for non-MeshNode entities (other data hubs reuse the generic patch path).
/// </summary>
internal sealed class StoragePostCommitFlush(IMessageHub hub) : IPostCommitFlush
{
    public IObservable<bool> Flush(object committed) => Guarded(committed, null);

    /// <inheritdoc />
    public IObservable<bool> FlushFor(object committed, IServiceProvider owner) => Guarded(committed, owner);

    private IObservable<bool> Guarded(object committed, IServiceProvider? owner)
    {
        if (committed is not MeshNode node)
            return Observable.Return(true);
        // 🚨 Three services are resolved on the ACK path, which can run while this hub's lifetime
        // scope is closing; a closed scope throws ObjectDisposedException, and thrown synchronously
        // out of the ack watcher's onNext that was a verdict never produced (MeshWeaver#2543 — CD
        // 7937's bake host: 13 trails ending at PATCH_ECHO_SEEN; #3196's shape). Surface it as the
        // observable's fault, which the watcher NACKs and names.
        try
        {
            // A caller, or a hook wrapped around this one, that names no owner must not cost the owner its
            // knowledge of the stored row: the hub would take its own row for another hub's (#9133). One hub
            // of this process holds the node, under the node's path. Where none does, nobody knows the row.
            return Build(node, owner ?? hub.GetHostedHub(new Address(node.Path), HostedHubCreation.Never)?.ServiceProvider);
        }
        catch (ObjectDisposedException ex)
        {
            return Observable.Throw<bool>(ex);
        }
    }

    private IObservable<bool> Build(MeshNode node, IServiceProvider? owner)
    {
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (storage is null)
            return Observable.Return(true);

        // Persist AND publish a MeshChangeKind.Updated event to IMeshChangeFeed —
        // exactly what the deleted handler's WriteAndPublishUpdated did. The publish
        // drives the Workspace's _remoteStreamCache eviction (so a fresh GetRemoteStream
        // after the update sees the new snapshot, not a cached pre-update one) and
        // refreshes synced-query providers.
        var changeFeed = hub.ServiceProvider.GetService<IMeshChangeFeed>();
        // 🚨 THIS is the ONE durable write for a patch-driven own-node change (#1249). Record the
        // version it made durable so the per-node persistence sampler — which sees the very same
        // commit and would otherwise post a SECOND, unordered write of it — drops the duplicate in
        // MeshDataSource's SaveMeshNodeRequest handler. Recorded only on the write's EMISSION, so a
        // flush that failed leaves the sampler as the writer of record; recorded at the version the
        // store reports durable, which is HIGHER than ours when the backend's version-conditional
        // upsert kept a newer row. See PostCommitFlushRegistry for the whole mechanism.
        // 🚨 A null emission is the try-then-claim sentinel — "this adapter does not own this path",
        // NOT a successful write (the same reason WriteAndPublishUpdated skips its feed publish on
        // null). Recording it would suppress the sampler's write for a row nobody persisted, which
        // would turn a duplicate-write bug into a lost-write one.
        var flushed = hub.ServiceProvider.GetService<PostCommitFlushRegistry>();

        // 🚨 CLAIM BEFORE THE WRITE, confirm after (#1557). Recording only on the emission left the
        // suppression TIMED rather than ordered: the sampler's queued SaveMeshNodeRequest can reach
        // its handler while this round-trip is still in flight, read a mark that has not been raised
        // yet, and write — landing as a version regression whose base-less merge keeps the string
        // SUPERSET and re-adds deleted text. Measured at ~4% on the 2-vCPU runner, and each
        // occurrence is a real resurrection, not just a red test.
        //
        // The claim is provisional and is RELEASED on every path that does not persist, so a route
        // that does not write can never suppress the one that would.
        flushed?.Claim(node.Path, node.Version);
        var resolved = false;

        // 🚨 "DELETE WINS" — the same tombstone the persistence sampler's save handler and the
        // dispose-flush already honour, on the ONE write route that skipped it. This flush is always
        // an UPDATE of a node the owner holds in memory (a patch on an absent node never stamps, so it
        // never reaches here), yet the storage write beneath it is an upsert. A patch that commits at
        // the owner AFTER a delete removed the row — the owner still holds the pre-delete node until
        // its DisposeRequest lands, and UpdateRemote's optimistic emit has already told the writer
        // "accepted" — therefore RE-CREATED the row the delete had just reported removed. Measured:
        // GetMeshNodeStream(p).Update racing DeleteNode(p) left `p` in storage in 7 of 40 rounds after
        // the delete answered `removed=true` (InstallRecordUpdateRacingDeleteTest; deterministic half:
        // UpdateNeverResurrectsADeletedNodeTest), and the
        // boot repair pass's install-record migration racing a partition delete is what kept
        // `Plugins/{id}` alive behind InstallRecordFollowsItsPartitionTest and PackageUninstallTest.
        //
        // Checked INSIDE the deferred write — when the write is issued, not when the flush is built —
        // because the delete marks its tombstones BEFORE it removes a row (RunDeletePass), so a write
        // issued after the removal always sees the mark. A FAULT, not an empty success: the commit is
        // NACKed as NotFound (NodeDeletedUpdateRefusedException) and the writer hears that its update
        // did not land; the claim is
        // released by the Finally below, and the sampler that then becomes the writer of record drops
        // the same write against the same tombstone. A genuine re-create supersedes the tombstone
        // (SubtreeDeletionGuardStorageAdapter → RecentlyDeletedRegistry.Supersede), so updates of a
        // node created again after its delete flush normally.
        // 🚨 The OWNER's knowledge of the stored row, never this hook's hub: the hook is one per mesh, and
        // on the mesh hub nothing is known about the node, which would make the write unconditional (#9133).
        var writer = owner?.GetRequiredService<IMessageHub>() ?? hub;
        var storeState = owner?.GetService<OwnNodeStoreState>();
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger<StoragePostCommitFlush>();
        var tombstones = hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();

        return Observable.Defer(() => tombstones?.IsRecentlyDeleted(node.Path) == true
                ? Observable.Throw<OwnNodeSave.Saved?>(new NodeDeletedUpdateRefusedException(node.Path))
                : storage.SaveOwnNode(writer, storeState, node, writer.JsonSerializerOptions, logger))
            .Do(saved =>
            {
                if (saved is not null)
                    changeFeed?.Publish(MeshChangeEvent.Updated(saved.Row));
            })
            .Do(
                saved =>
                {
                    if (saved is { Merged: true })
                    {
                        // The row holds this state AND another hub's change, at a higher version. Only this
                        // state's version is marked: this hub's next own change may carry the row's version
                        // and still has to be saved (#9133).
                        resolved = true;
                        flushed?.Record(node.Path, node.Version);
                    }
                    else if (saved is not null)
                    {
                        // Persisted — Record confirms the claim and raises the mark to whatever the
                        // store reports durable (higher than ours when its version-conditional
                        // upsert kept a newer row).
                        resolved = true;
                        flushed?.Record(node.Path, Math.Max(node.Version, saved.Row.Version));
                    }
                    else
                    {
                        // The null try-then-claim sentinel — "this adapter does not own this path".
                        // NOT a successful write, so the sampler must stay the writer of record.
                        resolved = true;
                        flushed?.Release(node.Path, node.Version);
                    }
                },
                // The store has this write's answer: no. The owner's memory stays ahead of it, so the
                // next writer that finds nothing to change must not be told "saved" (#10282). A deleted
                // node is the exception: its memory is going away, and the note would outlive it.
                ex =>
                {
                    if (ex is not NodeDeletedUpdateRefusedException)
                        flushed?.NoteRefused(node.Path, node.Version);
                })
            // 🚨 THE CLAIM MUST ALWAYS BE ANSWERED. Finally runs on completion, on error AND on
            // UNSUBSCRIPTION — the last of which is the one an OnError/OnCompleted pair misses: if
            // the patch pipeline's subscription is torn down mid-write (hub teardown, a cancelled
            // round), no terminal notification ever fires, the claim is never resolved, and the
            // sampler that deferred against it waits forever on a signal nobody will send. A
            // deferred write must never outlive the thing it is deferring to.
            //
            // Releasing an unresolved claim is the FAIL-SAFE direction: the sampler goes ahead and
            // writes. The other direction would drop a write nobody else is making.
            .Finally(() =>
            {
                if (resolved) return;
                resolved = true;
                flushed?.Release(node.Path, node.Version);
            })
            .Select(_ => true)
            .DefaultIfEmpty(true);
    }

    /// <inheritdoc />
    public bool WasRefused(object live)
        => live is MeshNode node
           && hub.ServiceProvider.GetService<PostCommitFlushRegistry>()?.WasRefused(node.Path) == true;

    /// <inheritdoc />
    public IObservable<bool>? PendingFlush(object live)
        => live is MeshNode node
            ? hub.ServiceProvider.GetService<PostCommitFlushRegistry>()?.PendingClaim(node.Path)
            : null;

    // Feed-only publish for a write path that persists by SOME OTHER route and so must not call
    // Flush (that would double-write) while still needing the Updated event that evicts the
    // Workspace's _remoteStreamCache — without it a fresh subscriber after a cross-hub MeshNode
    // update reads a stale cached snapshot (WorkspaceCacheEviction.NewSubscriber_AfterUpdate).
    // A plain Subject.OnNext — no IO, no re-entrancy — so it never reintroduces the prod wedge.
    // 🚨 No callers today: the cross-hub atomic apply chains Flush and acks off the durable write.
    // See IPostCommitFlush.PublishUpdated for why that must stay the arrangement (#1249).
    public void PublishUpdated(object committed)
    {
        if (committed is not MeshNode node)
            return;
        hub.ServiceProvider.GetService<IMeshChangeFeed>()?.Publish(MeshChangeEvent.Updated(node));
    }
}
