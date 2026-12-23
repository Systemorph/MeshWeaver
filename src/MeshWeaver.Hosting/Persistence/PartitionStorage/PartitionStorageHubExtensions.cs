using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Hosting.Persistence.PartitionStorage;

/// <summary>
/// Standard configuration for a partition-storage hub — same shape for every
/// backend (Postgres, Embedded, FileSystem, …). The router spawns one of these
/// hubs per <c>(schema, table)</c> with a pre-built <see cref="IStorageAdapter"/>
/// bound to that table; the hub's actor scheduler serialises every message,
/// which lets the adapter hold one bounded connection (e.g.
/// <c>NpgsqlDataSource(MaxPoolSize=1)</c>).
///
/// <para>See <c>Doc/Architecture/PartitionStorageHubs.md</c> for the full
/// design.</para>
///
/// <para>Handlers follow the "no async in hub handlers" rule — work is
/// composed as <see cref="IObservable{T}"/> and a single <c>.Subscribe(...)</c>
/// at the end posts the response via <c>hub.Post(...)</c>. No <c>await</c>,
/// no <c>.ToTask()</c>.</para>
/// </summary>
public static class PartitionStorageHubExtensions
{
    /// <summary>
    /// Registers the standard partition-storage handlers and stores the
    /// table-bound <paramref name="adapter"/> on the hub's service container
    /// so handlers can resolve it.
    /// </summary>
    public static MessageHubConfiguration AddPartitionStorageHandlers(
        this MessageHubConfiguration config,
        IStorageAdapter adapter)
    {
        return config
            .WithServices(s => s.AddSingleton(adapter))
            .WithHandler<WriteBatchRequest>(HandleWriteBatch)
            .WithHandler<DeleteBatchRequest>(HandleDeleteBatch)
            .WithHandler<ReadNodeRequest>(HandleReadNode)
            .WithHandler<ExistsRequest>(HandleExists)
            .WithHandler<ListChildPathsRequest>(HandleListChildPaths)
            .WithHandler<ListDescendantPathsRequest>(HandleListDescendantPaths);
    }

    // ── Handlers ─────────────────────────────────────────────────────────

    private static IMessageDelivery HandleWriteBatch(
        IMessageHub hub, IMessageDelivery<WriteBatchRequest> request)
    {
        var adapter = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();

        // One call, and the adapter decides how few round-trips that is: Postgres windows by
        // target table and sends an NpgsqlBatch per window (N upserts, one round-trip, one
        // transaction); everything else falls back to the interface default, which writes in
        // sequence. Replaces the per-node loop this handler used to run — the TODO it carried.
        //
        // 🚨 Sequence is preserved either way. Callers order parents before children (the
        // installer's CopyOrder) so a child's per-node hub never activates while its parent's is
        // still cold; WriteMany's contract pins that ordering onto the Changes feed.
        adapter.WriteMany(request.Message.Nodes, request.Message.Options)
            .Subscribe(
                written => hub.Post(
                    new WriteBatchResponse(written.ToImmutableList()),
                    o => o.ResponseFor(request)),
                ex => hub.Post(
                    new WriteBatchResponse(ImmutableList<MeshNode>.Empty, Error: ex.Message),
                    o => o.ResponseFor(request)));

        return request.Processed();
    }

    private static IMessageDelivery HandleDeleteBatch(
        IMessageHub hub, IMessageDelivery<DeleteBatchRequest> request)
    {
        var adapter = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();

        // The request has always carried a LIST; it just used to be spent one Delete at a time.
        adapter.DeleteMany(request.Message.Paths)
            .Take(1)
            .Subscribe(
                deleted => hub.Post(
                    new DeleteBatchResponse(deleted.ToImmutableList()),
                    o => o.ResponseFor(request)),
                // A batch that failed part-way still names the rows it removed (#7396).
                ex => hub.Post(
                    new DeleteBatchResponse(
                        BatchDeletePartiallyAppliedException.RemovedBy(ex).ToImmutableList(), Error: ex.Message),
                    o => o.ResponseFor(request)));

        return request.Processed();
    }

    private static IMessageDelivery HandleReadNode(
        IMessageHub hub, IMessageDelivery<ReadNodeRequest> request)
    {
        var adapter = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();

        adapter.Read(request.Message.Path, request.Message.Options)
            .Subscribe(
                node => hub.Post(new ReadNodeResponse(node), o => o.ResponseFor(request)),
                _ => hub.Post(new ReadNodeResponse(null), o => o.ResponseFor(request)));

        return request.Processed();
    }

    private static IMessageDelivery HandleExists(
        IMessageHub hub, IMessageDelivery<ExistsRequest> request)
    {
        var adapter = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();

        adapter.Exists(request.Message.Path)
            .Subscribe(
                exists => hub.Post(new ExistsResponse(exists), o => o.ResponseFor(request)),
                _ => hub.Post(new ExistsResponse(false), o => o.ResponseFor(request)));

        return request.Processed();
    }

    private static IMessageDelivery HandleListDescendantPaths(
        IMessageHub hub, IMessageDelivery<ListDescendantPathsRequest> request)
    {
        var adapter = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();

        // Errors are FORWARDED: the caller is
        // the recursive-delete verifier, and an enumeration that failed must fail the
        // delete loudly — an empty answer here would falsely verify a drained subtree.
        // An empty completion is an error too (MeshWeaver#7461): without it no response is ever
        // posted, and the caller waits out its budget for an answer that was never coming.
        adapter.ListDescendantPaths(request.Message.RootPath)
            .Take(1)
            .RequireAnswer(adapter.GetType().Name, request.Message.RootPath)
            .Subscribe(
                paths => hub.Post(
                    new ListDescendantPathsResponse(paths.ToImmutableList()),
                    o => o.ResponseFor(request)),
                ex => hub.Post(
                    new ListDescendantPathsResponse(ImmutableList<string>.Empty, Error: ex.Message),
                    o => o.ResponseFor(request)));

        return request.Processed();
    }

    private static IMessageDelivery HandleListChildPaths(
        IMessageHub hub, IMessageDelivery<ListChildPathsRequest> request)
    {
        var adapter = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();

        // Errors are FORWARDED: a parent that could not be listed is unknown, not empty (MeshWeaver#9995).
        adapter.ListChildPaths(request.Message.ParentPath)
            .Take(1)
            .RequireAnswer(adapter.GetType().Name, request.Message.ParentPath)
            .Subscribe(
                result => hub.Post(
                    new ListChildPathsResponse(
                        result.NodePaths.ToImmutableList(),
                        result.DirectoryPaths.ToImmutableList()),
                    o => o.ResponseFor(request)),
                ex => hub.Post(
                    new ListChildPathsResponse(ImmutableList<string>.Empty, ImmutableList<string>.Empty) { Error = ex.Message },
                    o => o.ResponseFor(request)));

        return request.Processed();
    }
}
