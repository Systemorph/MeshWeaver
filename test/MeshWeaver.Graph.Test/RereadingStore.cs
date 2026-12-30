using System;
using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;

namespace MeshWeaver.Graph.Test;

/// <summary>A store whose every read hands out a freshly deserialized row, as a database does.</summary>
internal sealed class RereadingStore : IStorageAdapter
{
    private readonly InMemoryStorageAdapter inner = new();
    private readonly Subject<DataChangeNotification> announced = new();
    private readonly ISubject<DataChangeNotification> gate;
    private long reads;
    private long listings;
    /// <summary>Every row handed out.</summary>
    public long Reads => Interlocked.Read(ref reads);
    /// <summary>How often the children of the first partition were walked: once per run of a listing over it.</summary>
    public long Walks => Interlocked.Read(ref listings);

    public RereadingStore(int partitions, int grants, int nodes, string viewer)
    {
        gate = Subject.Synchronize(announced);
        for (var p = 0; p < partitions; p++)
        {
            Put(new MeshNode($"p{p}") { NodeType = "Markdown", Name = $"p{p}" });
            Put(new MeshNode("_Policy", $"p{p}") { NodeType = "PartitionAccessPolicy", Content = Json("""{"$type":"PartitionAccessPolicy","publicRead":false}""") });
            for (var g = 0; g < grants; g++)
                Put(new MeshNode($"g{g}", $"p{p}/_Access")
                {
                    NodeType = "AccessAssignment", MainNode = $"p{p}",
                    Content = Json($$"""{"$type":"AccessAssignment","accessObject":"{{(g == 0 ? viewer : $"user{g}")}}","roles":[{"role":"Viewer"},{"role":"Commenter"}]}"""),
                });
            for (var n = 0; n < nodes; n++)
                Put(new MeshNode($"n{n}", $"p{p}") { NodeType = "Markdown", Name = $"p{p} n{n}" });
        }
    }

    public static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
    private void Put(MeshNode node) => inner.Write(node with { Version = 1, LastModified = DateTimeOffset.UnixEpoch, State = MeshNodeState.Active }, new JsonSerializerOptions()).Subscribe();
    public void Announce(string path, string? type) => gate.OnNext(new DataChangeNotification(path, DataChangeKind.Updated, null, DateTimeOffset.UtcNow)
        { NodeType = type, PriorStateKnown = type is not null, PreviousNodeType = type });

    private long version = 1;
    public void Change(MeshNode node)
    {
        inner.Write(node with { Version = Interlocked.Increment(ref version), LastModified = DateTimeOffset.UtcNow, State = MeshNodeState.Active }, new JsonSerializerOptions()).Subscribe();
        gate.OnNext(DataChangeNotification.Updated(node.Path, null));
    }
    public void Remove(string path) => inner.Delete(path).Subscribe();

    private MeshNode Fresh(MeshNode node, JsonSerializerOptions options)
    {
        Interlocked.Increment(ref reads);
        return node.Content is null ? node with { } : node with
        {
            Content = JsonSerializer.Deserialize<object>(JsonSerializer.Serialize(node.Content, options), options),
        };
    }

    public IObservable<DataChangeNotification> Changes => inner.Changes.Merge(gate);
    public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options)
        => inner.Read(path, options).Select(n => n is null ? null : Fresh(n, options));
    public IObservable<MeshNode?> Write(MeshNode node, JsonSerializerOptions options) => inner.Write(node, options);
    public IObservable<string> Delete(string path) => inner.Delete(path);
    public IObservable<bool> Exists(string path) => inner.Exists(path);
    public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)> ListChildPaths(string? parentPath)
    {
        if (parentPath == "p0") Interlocked.Increment(ref listings);
        return inner.ListChildPaths(parentPath);
    }
    public IObservable<(MeshNode? Node, int MatchedSegments)> FindBestPrefixMatch(string fullPath, JsonSerializerOptions options) => inner.FindBestPrefixMatch(fullPath, options);
    public IObservable<object> GetPartitionObjects(string nodePath, string? subPath, JsonSerializerOptions options) => inner.GetPartitionObjects(nodePath, subPath, options);
    public IObservable<Unit> SavePartitionObjects(string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options) => inner.SavePartitionObjects(nodePath, subPath, objects, options);
    public IObservable<Unit> DeletePartitionObjects(string nodePath, string? subPath = null) => inner.DeletePartitionObjects(nodePath, subPath);
    public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null) => inner.GetPartitionMaxTimestamp(nodePath, subPath);
}
