using System;
using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The change feed's echo of a hub's OWN write costs no storage read (#9672).
///
/// <para>PostgreSQL's LISTEN session receives the NOTIFY its own process fired, and that notification
/// never carries the row — only its path, type and version. The per-node hub used to answer every
/// such echo with a one-row read and then discard the row as the state it already held, so each write
/// to a live node cost one extra read on the store's one-row lane. The version hint already says it is
/// an echo; everything the hint cannot prove still re-reads.</para>
/// </summary>
public class AnOwnWriteEchoCostsNoReadTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const int Notifications = 8;

    /// <summary>A real in-memory store that counts one-row reads per path and lets the test speak as the
    /// backend's cross-process feed.</summary>
    private sealed class FeedAdapter(InMemoryStorageAdapter inner) : IStorageAdapter
    {
        private readonly Subject<DataChangeNotification> external = new();
        private int ownReads;

        public string? CountedPath { get; set; }
        public int OwnReads => Volatile.Read(ref ownReads);
        public void PublishExternal(DataChangeNotification notification) => external.OnNext(notification);

        public IObservable<DataChangeNotification> Changes => inner.Changes.Merge(external);

        public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options) => Observable.Defer(() =>
        {
            if (string.Equals(path, CountedPath, StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref ownReads);
            return inner.Read(path, options);
        });

        public IObservable<MeshNode> ReadMany(IReadOnlyCollection<string> paths, JsonSerializerOptions options)
            => ((IStorageAdapter)inner).ReadMany(paths, options);
        public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)>
            ListChildPaths(string? parentPath) => inner.ListChildPaths(parentPath);
        public IObservable<MeshNode?> Write(MeshNode node, JsonSerializerOptions options) => inner.Write(node, options);
        public IObservable<string> Delete(string path) => inner.Delete(path);
        public IObservable<bool> Exists(string path) => inner.Exists(path);
        public IObservable<object> GetPartitionObjects(string nodePath, string? subPath, JsonSerializerOptions options)
            => inner.GetPartitionObjects(nodePath, subPath, options);
        public IObservable<Unit> SavePartitionObjects(
            string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options)
            => inner.SavePartitionObjects(nodePath, subPath, objects, options);
        public IObservable<Unit> DeletePartitionObjects(string nodePath, string? subPath = null)
            => inner.DeletePartitionObjects(nodePath, subPath);
        public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null)
            => inner.GetPartitionMaxTimestamp(nodePath, subPath);
    }

    private FeedAdapter Store => Mesh.ServiceProvider.GetRequiredService<FeedAdapter>();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
        {
            services.AddSingleton(_ => new FeedAdapter(new InMemoryStorageAdapter()));
            services.AddSingleton<IStorageAdapter>(sp => sp.GetRequiredService<FeedAdapter>());
            return services;
        }));

    [Fact(Timeout = 90_000)]
    public async Task EchoesOfTheHeldVersion_CostNoRead_AndAnotherVersionStillReReads()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = $"echo-{Guid.NewGuid():N}";
        var path = $"{TestPartition}/{id}";
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition)
            { Name = "v1", NodeType = "Markdown", State = MeshNodeState.Active })
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

        var own = Mesh.GetWorkspace().GetMeshNodeStream(path).Where(n => n is not null).Replay(1).RefCount();
        using var keepAlive = own.Subscribe();
        var held = await own.Should().Within(TestTimeouts.Convergence).Match(n => n.Name == "v1", cancellationToken: ct);
        Store.CountedPath = path;

        // Live queries re-read on any relevant notification, whoever owns the path. The same
        // notifications for a path no hub owns measure that share, so what is left is the hub's own.
        var queries = await ReadsCausedBy(() => Hinted($"{TestPartition}/sibling", held.Version), ct);
        var echoes = await ReadsCausedBy(() => Hinted(path, held.Version), ct);
        var moved = await ReadsCausedBy(() => Hinted(path, held.Version + 1), ct);
        var unhinted = await ReadsCausedBy(() => DataChangeNotification.Updated(path, null), ct);
        Output.WriteLine($"reads: unowned path {queries}, echo {echoes}, other version {moved}, no hint {unhinted}");

        echoes.Should().Be(queries,
            "the notification names the version this hub already holds, so its re-read could only be discarded");
        moved.Should().BeGreaterThan(queries, "another version says the row moved: only a read can tell what it holds");
        unhinted.Should().BeGreaterThan(queries, "without a version nothing proves an echo, so the hub must read");
    }

    /// <summary>Everything the version hint cannot prove still re-reads.</summary>
    [Theory]
    [InlineData(DataChangeKind.Updated, 5L, false, false, true)]
    [InlineData(DataChangeKind.Updated, 4L, false, false, false)] // the mirror moved on; the row may be another incarnation
    [InlineData(DataChangeKind.Updated, 6L, false, false, false)] // the row moved
    [InlineData(DataChangeKind.Updated, null, false, false, false)] // no hint
    [InlineData(DataChangeKind.Created, 5L, false, false, false)] // a re-create may restart at the held version (#9092)
    [InlineData(DataChangeKind.Updated, 5L, true, false, false)] // the own node is marked deleted
    [InlineData(DataChangeKind.Updated, 5L, false, true, false)] // an earlier re-read is unanswered: this is its retry
    public void OnlyAnUpdateToTheHeldVersion_IsAnEcho(
        DataChangeKind kind, long? version, bool deleted, bool owed, bool echo)
    {
        var held = new MeshNode("n", "acme") { Version = 5 };
        var notification = new DataChangeNotification("acme/n", kind, null, DateTimeOffset.UnixEpoch) { Version = version };

        MeshDataSourceExtensions.IsNotifiedSelfWriteEcho(notification, held, deleted, owed).Should().Be(echo);
        MeshDataSourceExtensions.IsNotifiedSelfWriteEcho(notification, null, deleted, owed).Should()
            .BeFalse("a hub that holds nothing yet cannot recognise an echo");
    }

    private static DataChangeNotification Hinted(string path, long version)
        => DataChangeNotification.Updated(path, null) with { NodeType = "Markdown", Version = version };

    /// <summary>Publishes the notifications one coalescing window apart, so each could cost its own read,
    /// and returns the reads they caused once the counter has stopped moving.</summary>
    private async Task<int> ReadsCausedBy(Func<DataChangeNotification> notification, CancellationToken ct)
    {
        var before = await Settled(ct);
        for (var i = 0; i < Notifications; i++)
        {
            Store.PublishExternal(notification());
            await Task.Delay(ReReadCoalescing.Window * 3, ct);
        }
        return await Settled(ct) - before;
    }

    private async Task<int> Settled(CancellationToken ct)
    {
        var last = Store.OwnReads;
        for (int i = 0, stable = 0; i < 60 && stable < 5; i++)
        {
            await Task.Delay(ReReadCoalescing.Window, ct);
            var now = Store.OwnReads;
            stable = now == last ? stable + 1 : 0;
            last = now;
        }
        return last;
    }
}
