using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// #9684: at a silo's stop two saves of a node and its child may pass each other, and only when both nodes
/// exist already. The lane half and the write guard that tells it which writes those are.
/// </summary>
public class StoredRowSaveTest
{
    private static readonly TimeSpan Bound = TestTimeouts.Convergence;
    private static readonly JsonSerializerOptions Json = new();

    /// <summary>What a write behind the slow one may do, by what the two writes are.</summary>
    [Theory]
    [InlineData("a/p", true, "a/p/child", true, true)] // both exist
    [InlineData("a/p/child", true, "a/p", true, true)] // the same, the child's first
    [InlineData("a/p", false, "a/p/child", true, false)] // the parent is not stored yet
    [InlineData("a/p", true, "a/p/child", false, false)] // the child is being created
    [InlineData("a/p", true, "a/P", true, false)] // one path keeps its order
    public async Task AtAStop_OnlySavesOfExistingNodesPassARelatedOne(
        string slow, bool slowExists, string behind, bool behindExists, bool passes)
    {
        using var registry = new IoPoolRegistry();
        var lane = Lane(registry, "pair");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new ReplaySubject<string>();
        Save(lane, slow, slowExists, _ => release.Task.ContinueWith(_ => "slow", TaskScheduler.Default)).Subscribe(ran.OnNext);
        Save(lane, behind, behindExists, _ => Task.FromResult("behind")).Subscribe(ran.OnNext);
        // Unrelated and last in the queue: once it ran, the lane has decided about the one before it.
        Save(lane, "a/other", false, _ => Task.FromResult("other")).Subscribe(ran.OnNext);

        lane.AllowOvertaking();
        try
        {
            var past = await ran.TakeUntil(name => name == "other").ToList().Should().Within(Bound).Emit("the unrelated write passes");
            if (passes)
                await ran.Take(2).ToList().Should().Within(Bound).Emit("the related save passes too");
            else
            {
                past.Should().Equal("other");
                // The unrelated write reports its result before the lane lets go of its path, so wait until it has.
                var held = new[] { slow, behind }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                await Observable.Interval(TimeSpan.FromMilliseconds(10)).StartWith(0).Select(_ => lane.HeldPaths())
                    .Should().Within(Bound).Match(paths => paths.SequenceEqual(held), "only the two related saves stay held");
            }
        }
        finally
        {
            release.TrySetResult();
        }
        (await ran.Take(3).ToList().Should().Within(Bound).Emit("everything runs")).Last()
            .Should().Be(passes ? "slow" : "behind");
    }

    /// <summary>The parent is being deleted: its child's save keeps its place behind the delete.</summary>
    [Fact]
    public async Task AtAStop_AChildsSaveDoesNotPassTheDeleteOfItsParent()
    {
        using var registry = new IoPoolRegistry();
        var lane = Lane(registry, "delete");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new ReplaySubject<string>();
        Save(lane, "a/p", true, _ => release.Task.ContinueWith(_ => "slow", TaskScheduler.Default)).Subscribe(ran.OnNext);
        lane.Run(_ => Task.FromResult("delete"), "a/p", isDelete: true).Subscribe(ran.OnNext);
        Save(lane, "a/p/child", true, _ => Task.FromResult("child")).Subscribe(ran.OnNext);

        // AllowOvertaking hands every write that may pass to the pool before it returns, and it hands over none.
        lane.AllowOvertaking();
        lane.Read().Waiting.Should().Be(2, "the delete and the save behind it keep their place");
        release.TrySetResult();
        (await ran.Take(3).ToList().Should().Within(Bound).Emit("everything runs in order"))
            .Should().Equal("slow", "delete", "child");
    }

    /// <summary>The context outlives the save (a continuation captured it); the claim does not.</summary>
    [Fact]
    public async Task TheClaimEndsWithItsWrite()
    {
        ExecutionContext? captured = null;
        await StoredRowSave.Of(Observable.Defer(() =>
        {
            captured = ExecutionContext.Capture();
            StoredRowSave.Covers("A/x").Should().BeTrue();
            StoredRowSave.Covers("a/x/child").Should().BeFalse("it holds for its own path only");
            return Observable.Return(1);
        }), "/a/x/").Should().Emit();

        StoredRowSave.Covers("a/x").Should().BeFalse("the ambient value was restored");
        Assert.NotNull(captured);
        ExecutionContext.Run(captured, _ => StoredRowSave.Covers("a/x").Should().BeFalse("the save is over"), null);
    }

    /// <summary>The guard vouches for a node the store has answered with, never for one being created.</summary>
    [Fact]
    public async Task TheGuardVouchesForAWrite_OnlyWhenTheNodeWasSeenStored()
    {
        var leaf = new RecordingStore();
        IStorageAdapter guard = new MonotonicWriteGuardStorageAdapter(leaf);

        await guard.Write(Node("fresh", 1), Json).Should().Emit();
        await guard.Write(Node("fresh", 2), Json).Should().Emit();
        leaf.Writes.Should().Equal(("a/fresh", false), ("a/fresh", true));

        // Stored before this process looked, and seen by a read, or by the resolution of a path below it.
        leaf.Rows["a/read"] = Node("read", 1);
        leaf.Rows["a/resolved"] = Node("resolved", 1);
        leaf.Rows["a/unseen"] = Node("unseen", 1);
        await guard.Read("a/read", Json).Should().Emit();
        await guard.ResolvePath("a/resolved", Json).Should().Emit();
        leaf.Writes.Clear();
        foreach (var id in new[] { "read", "resolved", "unseen" })
            await guard.Write(Node(id, 2), Json).Should().Emit();
        leaf.Writes.Should().Equal(("a/read", true), ("a/resolved", true), ("a/unseen", false));

        // A node that is gone is created again.
        await guard.Delete("a/read").Should().Emit();
        leaf.Writes.Clear();
        await guard.Write(Node("read", 1), Json).Should().Emit();
        leaf.Writes.Should().Equal(("a/read", false));
    }

    /// <summary>Two writes of a node the first of which still creates it: neither is a save yet.</summary>
    [Fact]
    public async Task TheGuardDoesNotVouch_WhileTheCreateIsUnanswered()
    {
        var leaf = new RecordingStore { Answer = new Subject<Unit>() };
        IStorageAdapter guard = new MonotonicWriteGuardStorageAdapter(leaf);
        using var create = guard.Write(Node("n", 1), Json).Subscribe();
        using var save = guard.Write(Node("n", 2), Json).Subscribe();
        leaf.Writes.Should().Equal(("a/n", false), ("a/n", false));
        leaf.Answer.OnNext(Unit.Default);
        leaf.Answer = null;
        await guard.Write(Node("n", 3), Json).Should().Emit();
        leaf.Writes.Last().Should().Be(("a/n", true));
    }

    /// <summary>A read that answers after the node was deleted carries a row that is gone.</summary>
    [Fact]
    public async Task AReadOvertakenByADelete_IsNoProof()
    {
        var leaf = new RecordingStore();
        IStorageAdapter guard = new MonotonicWriteGuardStorageAdapter(leaf);
        leaf.Rows["a/n"] = Node("n", 1);
        leaf.Answer = new Subject<Unit>();
        using var read = guard.Read("a/n", Json).Subscribe();
        var answer = leaf.Answer;
        leaf.Answer = null;
        await guard.Delete("a/n").Should().Emit();
        answer.OnNext(Unit.Default);

        await guard.Write(Node("n", 2), Json).Should().Emit();
        leaf.Writes.Should().Equal(("a/n", false));
    }

    /// <summary>
    /// A node hub saves on the condition that the row is still the one it knows (#9133). Such a write names a stored
    /// version, so it can never create the row and must not wait behind another row's save. One that expects no row may.
    /// </summary>
    [Fact]
    public async Task TheGuardVouchesForAConditionalWrite_ThatNamesAStoredVersion()
    {
        var leaf = new RecordingStore();
        IStorageAdapter guard = new MonotonicWriteGuardStorageAdapter(leaf);

        await guard.WriteIfVersion(Node("n", 1), 0, Json).Should().Emit();
        await guard.WriteIfVersion(Node("n", 2), 1, Json).Should().Emit();
        leaf.Writes.Should().Equal(("a/n", false), ("a/n", true));
    }

    private static SerialWriteLane Lane(IoPoolRegistry registry, string name)
        => registry.GetSerialLane($"pg:Postgres:{name}", registry.Get(IoPoolNames.PostgresWriteBudgetPrefix + "Postgres"));

    private static IObservable<string> Save(
        SerialWriteLane lane, string path, bool exists, Func<CancellationToken, Task<string>> io)
        => exists ? StoredRowSave.Of(lane.Run(io, path), path) : lane.Run(io, path);

    private static MeshNode Node(string id, long version)
        => new(id, "a") { Name = id, NodeType = "Markdown", State = MeshNodeState.Active, Version = version };

    /// <summary>A store that notes, per write, whether it came as the save of an existing node.</summary>
    private sealed class RecordingStore : IStorageAdapter
    {
        public ConcurrentDictionary<string, MeshNode> Rows { get; } = new();
        public List<(string Path, bool SavesStoredRow)> Writes { get; } = [];

        /// <summary>Answers wait for it, carrying what the store held when they were asked.</summary>
        public Subject<Unit>? Answer { get; set; }

        private IObservable<T> Answered<T>(T value)
            => Answer is { } answer ? answer.Take(1).Select(_ => value) : Observable.Return(value);

        public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options)
            => Observable.Defer(() => Answered(Rows.GetValueOrDefault(path)));

        public IObservable<MeshNode?> Write(MeshNode node, JsonSerializerOptions options)
            => Observable.Defer(() =>
            {
                Writes.Add((node.Path, StoredRowSave.Covers(node.Path)));
                Rows[node.Path] = node;
                return Answered<MeshNode?>(node);
            });

        public IObservable<bool?> WriteIfVersion(MeshNode node, long expectedVersion, JsonSerializerOptions options)
            => Observable.Defer(() =>
            {
                Writes.Add((node.Path, StoredRowSave.Covers(node.Path)));
                var applies = (Rows.GetValueOrDefault(node.Path)?.Version ?? 0) == expectedVersion;
                if (applies)
                    Rows[node.Path] = node;
                return Answered<bool?>(applies);
            });

        public IObservable<string> Delete(string path)
            => Observable.Defer(() =>
            {
                Rows.TryRemove(path, out _);
                return Answered(path);
            });

        public IObservable<(MeshNode? Node, int MatchedSegments)> ResolvePath(string fullPath, JsonSerializerOptions options)
            => Observable.Defer(() => Answered((Rows.GetValueOrDefault(fullPath), fullPath.Split('/').Length)));

        public IObservable<bool> Exists(string path) => Answered(Rows.ContainsKey(path));

        public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)> ListChildPaths(string? parentPath)
            => throw new NotSupportedException();

        public IObservable<object> GetPartitionObjects(string nodePath, string? subPath, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public IObservable<Unit> SavePartitionObjects(
            string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public IObservable<Unit> DeletePartitionObjects(string nodePath, string? subPath = null)
            => throw new NotSupportedException();

        public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null)
            => throw new NotSupportedException();
    }
}
