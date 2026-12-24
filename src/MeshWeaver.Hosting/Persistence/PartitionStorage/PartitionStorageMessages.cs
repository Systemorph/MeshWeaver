using System.Collections.Immutable;
using System.Text.Json;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;

namespace MeshWeaver.Hosting.Persistence.PartitionStorage;

/// <summary>
/// Write a batch of <see cref="MeshNode"/>s to the partition. The handler
/// validates, opens a transaction, writes every node, commits, then emits an
/// activity entry. Single message in / single response out — batching at the
/// caller level avoids one-message-per-row overhead.
/// </summary>
[InfrastructureOnly]
public record WriteBatchRequest(
    ImmutableList<MeshNode> Nodes,
    JsonSerializerOptions Options) : IRequest<WriteBatchResponse>;

/// <summary>Result of a <see cref="WriteBatchRequest"/>.</summary>
public record WriteBatchResponse(
    ImmutableList<MeshNode> WrittenNodes,
    string? Error = null);

/// <summary>
/// Delete a batch of nodes by path. The handler opens a transaction, deletes
/// every path, commits, then emits an activity entry.
/// </summary>
[InfrastructureOnly]
public record DeleteBatchRequest(
    ImmutableList<string> Paths) : IRequest<DeleteBatchResponse>;

/// <summary>Result of a <see cref="DeleteBatchRequest"/>. With an <c>Error</c>, <c>DeletedPaths</c>
/// names the rows the batch removed before it failed (#7396), empty when it confirmed none.</summary>
public record DeleteBatchResponse(
    ImmutableList<string> DeletedPaths,
    string? Error = null);

/// <summary>Read a single node from the partition.</summary>
[InfrastructureOnly]
public record ReadNodeRequest(
    string Path,
    JsonSerializerOptions Options) : IRequest<ReadNodeResponse>;

/// <summary>Result of a <see cref="ReadNodeRequest"/>.</summary>
public record ReadNodeResponse(MeshNode? Node);

/// <summary>Existence check for a single node path.</summary>
[InfrastructureOnly]
public record ExistsRequest(string Path) : IRequest<ExistsResponse>;

/// <summary>Result of an <see cref="ExistsRequest"/>.</summary>
public record ExistsResponse(bool Exists);

/// <summary>
/// Lists child paths under a parent path inside this partition.
/// Returns node paths (records present at that level) and directory paths
/// (intermediate folders).
/// </summary>
[InfrastructureOnly]
public record ListChildPathsRequest(string? ParentPath)
    : IRequest<ListChildPathsResponse>;

/// <summary>Result of a <see cref="ListChildPathsRequest"/>.</summary>
public record ListChildPathsResponse(
    ImmutableList<string> NodePaths,
    ImmutableList<string> DirectoryPaths)
{
    /// <summary>
    /// Why the parent could not be listed, or <c>null</c> when the lists are the answer. A property, not a
    /// constructor parameter: that would replace the constructor published modules bind.
    /// </summary>
    public string? Error { get; init; }
}

/// <summary>
/// Enumerates every strict descendant node path under a root inside this
/// partition — the routed twin of <see cref="Mesh.Services.IStorageAdapter.ListDescendantPaths"/>,
/// so the partition hub answers with its adapter's NATIVE prefix enumeration
/// (Postgres: one UNION across primary + satellite tables) instead of the
/// caller degrading to a level-by-level <see cref="ListChildPathsRequest"/> walk.
/// </summary>
[InfrastructureOnly]
public record ListDescendantPathsRequest(string RootPath)
    : IRequest<ListDescendantPathsResponse>;

/// <summary>Result of a <see cref="ListDescendantPathsRequest"/>.</summary>
public record ListDescendantPathsResponse(
    ImmutableList<string> Paths,
    string? Error = null);
