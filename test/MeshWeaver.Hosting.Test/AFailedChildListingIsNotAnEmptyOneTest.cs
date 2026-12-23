using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Reactive.Assertions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// A provider that cannot list a parent is not a provider that holds nothing there (MeshWeaver#9995).
/// The production composite turned every listing fault into an empty listing, so the callers that decide
/// on the absence of children ("this partition is gone", "nobody holds a grant here") decided on a
/// storage fault, and the query walk reported a complete answer over rows it never read.
/// </summary>
public class AFailedChildListingIsNotAnEmptyOneTest
{
    private static async Task<InMemoryStorageAdapter> Seeded(params string[] paths)
    {
        var store = new InMemoryStorageAdapter();
        foreach (var path in paths)
            await store.Write(MeshNode.FromPath(path) with { Name = path, NodeType = "Markdown" }, new JsonSerializerOptions())
                .FirstAsync().Await(TestContext.Current.CancellationToken);
        return store;
    }

    private static Task<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)> List(
        IStorageAdapter store, string? parent)
        => store.ListChildPaths(parent).FirstAsync().Await(TestContext.Current.CancellationToken);

    /// <summary>The fault reaches the caller, names the provider, and carries what the other provider returned.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProviderThatFaults_FaultsTheListing_AndKeepsTheOthersRows(bool throwsWhenCalled)
    {
        var composite = new PersistenceService(
        [
            new Provider("healthy", await Seeded("S/A")),
            new Provider("broken", new ListingAdapter(await Seeded("S/B"),
                () => throwsWhenCalled ? throw new TimeoutException("backend down") : Fault(new TimeoutException("backend down")))),
        ]);

        var error = await Assert.ThrowsAsync<ChildListingIncompleteException>(() => List(composite, "S"));

        Assert.Equal("broken", error.Provider);
        Assert.Equal("S", error.ParentPath);
        Assert.Equal(["S/A"], error.NodePaths);
        Assert.IsType<TimeoutException>(error.InnerException);
    }

    /// <summary>A provider that completes without emitting gave no answer either.</summary>
    [Fact]
    public async Task AProviderThatCompletesEmpty_FaultsTheListing()
    {
        var composite = new PersistenceService(
        [
            new Provider("healthy", await Seeded("S/A")),
            new Provider("silent", new ListingAdapter(await Seeded(),
                Observable.Empty<(IEnumerable<string>, IEnumerable<string>)>)),
        ]);

        var error = await Assert.ThrowsAsync<ChildListingIncompleteException>(() => List(composite, "S"));

        Assert.Equal("silent", error.Provider);
        Assert.IsType<SubtreeEnumerationUnansweredException>(error.InnerException);
    }

    /// <summary>Control: every provider answers, one of them with nothing.</summary>
    [Fact]
    public async Task EveryProviderAnswers_IsTheUnion()
    {
        var composite = new PersistenceService(
            [new Provider("one", await Seeded("S/A")), new Provider("two", await Seeded("Other/X"))]);

        Assert.Equal(["S/A"], (await List(composite, "S")).NodePaths);
        Assert.Empty((await List(composite, "Nowhere")).NodePaths);
    }

    /// <summary>
    /// Control: the relational adapters do not list the root level (they say so with
    /// <see cref="NotSupportedException"/>). That is their contract, not a fault, at the root level only.
    /// </summary>
    [Fact]
    public async Task ARootLevelListingAProviderDoesNotSupport_IsNotAFault()
    {
        var composite = new PersistenceService(
        [
            new Provider("healthy", await Seeded("S")),
            new Provider("relational", new ListingAdapter(await Seeded(), () => Fault(new NotSupportedException()))),
        ]);

        Assert.Equal(["S"], (await List(composite, null)).NodePaths);
        await Assert.ThrowsAsync<ChildListingIncompleteException>(() => List(composite, "S"));
    }

    /// <summary>Control: a mount that is down does not fail the listing of a path outside its own partition.</summary>
    [Fact]
    public async Task AFaultOfAProviderThatCannotHoldTheParent_IsNotAFault()
    {
        var composite = new PersistenceService(
        [
            new Provider("healthy", await Seeded("S/A")),
            new Provider("mount", new ListingAdapter(await Seeded(), () => Fault(new TimeoutException())), "Remote"),
        ]);

        Assert.Equal(["S/A"], (await List(composite, "S")).NodePaths);
        await Assert.ThrowsAsync<ChildListingIncompleteException>(() => List(composite, "Remote"));
        await Assert.ThrowsAsync<ChildListingIncompleteException>(() => List(composite, "Remote/Deep"));
        await Assert.ThrowsAsync<ChildListingIncompleteException>(() => List(composite, null));
    }

    /// <summary>A teardown cancellation keeps its identity, so a walk over a draining pool stops.</summary>
    [Fact]
    public async Task ATeardownCancellation_PropagatesUnchanged()
    {
        var composite = new PersistenceService(
            [new Provider("draining", new ListingAdapter(await Seeded(), () => Fault(new OperationCanceledException())))]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => List(composite, "S"));
    }

    /// <summary>
    /// The query over the composite: the rows that could be read are returned, and the frame says that
    /// it is incomplete. Before the fix the same frame claimed to be complete.
    /// </summary>
    [Fact]
    public async Task AQueryOverAFailedListing_KeepsTheReadableRows_AndSaysItIsIncomplete()
    {
        var composite = new PersistenceService(
        [
            new Provider("healthy", await Seeded("S/A")),
            new Provider("broken", new ListingAdapter(await Seeded("S/B"), () => Fault(new TimeoutException("backend down")))),
        ]);

        var initial = await new StorageAdapterMeshQueryProvider(composite)
            .Query<MeshNode>(MeshQueryRequest.FromQuery("namespace:S"), new JsonSerializerOptions())
            .FirstAsync().Await(TestContext.Current.CancellationToken);

        Assert.Equal(["S/A"], initial.Items.Select(n => n.Path));
        Assert.True(initial.SnapshotIncomplete);
    }

    private static IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)> Fault(Exception ex)
        => Observable.Throw<(IEnumerable<string>, IEnumerable<string>)>(ex);

    private sealed class Provider(string name, IStorageAdapter adapter, string? partition = null) : IPartitionStorageProvider
    {
        public string Name => name;
        public bool IsReadOnly => false;
        public IStorageAdapter Adapter => adapter;
        public PartitionDefinition? PartitionDefinition
            => partition is null ? null : new PartitionDefinition { Namespace = partition };
    }

    /// <summary>A real store whose child listing is the given one.</summary>
    private sealed class ListingAdapter(
        IStorageAdapter inner,
        Func<IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)>> listing) : IStorageAdapter
    {
        public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)> ListChildPaths(string? parentPath)
            => listing();

        public IObservable<string> Delete(string path) => inner.Delete(path);
        public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options) => inner.Read(path, options);
        public IObservable<MeshNode?> Write(MeshNode node, JsonSerializerOptions options) => inner.Write(node, options);
        public IObservable<DataChangeNotification> Changes => inner.Changes;
        public IObservable<bool> Exists(string path) => inner.Exists(path);

        public IObservable<object> GetPartitionObjects(string nodePath, string? subPath, JsonSerializerOptions options)
            => inner.GetPartitionObjects(nodePath, subPath, options);

        public IObservable<System.Reactive.Unit> SavePartitionObjects(
            string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options)
            => inner.SavePartitionObjects(nodePath, subPath, objects, options);

        public IObservable<System.Reactive.Unit> DeletePartitionObjects(string nodePath, string? subPath = null)
            => inner.DeletePartitionObjects(nodePath, subPath);

        public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null)
            => inner.GetPartitionMaxTimestamp(nodePath, subPath);
    }
}
