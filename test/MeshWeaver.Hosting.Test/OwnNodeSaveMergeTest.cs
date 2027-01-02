using System.Reactive.Linq;
using System.Reflection;
using System.Text.Json;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Messaging.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>#9133: the merge of two hubs' changes against their common base, and the hub's knowledge of the
/// stored row. The save itself is covered by <c>WritesFromBothSidesOfADirectoryLeaveTests</c>.</summary>
public class OwnNodeSaveMergeTest
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    private static readonly DateTimeOffset Then = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static MeshNode Node(long version, string? name = "base", string? category = null, int second = 0) =>
        new("Doc", "space")
        {
            Name = name, Category = category, NodeType = "Markdown", Version = version,
            LastModified = Then.AddSeconds(second),
        };

    /// <summary>Changes to different members both survive, above both versions.</summary>
    [Fact]
    public void DifferentMembers_BothSurvive()
    {
        var (node, conflicts) = OwnNodeSave.Merge(
            Node(1), Node(2, name: "theirs"), Node(2, category: "mine"), Options);

        conflicts.Should().BeEmpty();
        node!.Name.Should().Be("theirs");
        node.Category.Should().Be("mine");
        node.Version.Should().Be(3);
    }

    /// <summary>The same member changed on both sides: the stored value stays and the member is reported.</summary>
    [Fact]
    public void TheSameMember_KeepsTheStoredValue_AndIsReported()
    {
        var (node, conflicts) = OwnNodeSave.Merge(
            Node(1, category: "a"), Node(2, category: "b"), Node(2, category: "c"), Options);

        node.Should().BeNull("nothing of this side can be added to the row");
        conflicts.Should().ContainSingle();
    }

    /// <summary>A member this hub cleared stays cleared: the merge knows the base.</summary>
    [Fact]
    public void AClearedMember_StaysCleared()
    {
        var (node, conflicts) = OwnNodeSave.Merge(
            Node(1, category: "old"), Node(2, name: "theirs", category: "old"), Node(2, category: null), Options);

        conflicts.Should().BeEmpty();
        node!.Category.Should().BeNull();
        node.Name.Should().Be("theirs");
    }

    /// <summary>The hub still runs an older build of the content type: a field only the newer build knows is
    /// kept, because the merged state is what gets stored.</summary>
    [Fact]
    public void AFieldTheHubsBuildDoesNotKnow_IsKept()
    {
        var options = OfAnOlderBuild();
        MeshNode With(MeshNode node, string content) =>
            node with { Content = JsonSerializer.Deserialize<JsonElement>(content) };
        const string before = """{"$type":"OlderBuild","source":"v1"}""";

        var (node, _) = OwnNodeSave.Merge(
            With(Node(1), before), With(Node(2, name: "theirs"), before),
            With(Node(2), """{"$type":"OlderBuild","source":"v2","added":[1,2,3]}"""), options);

        var stored = JsonSerializer.SerializeToElement(node!.Content, options);
        stored.GetProperty("source").GetString().Should().Be("v2");
        stored.TryGetProperty("added", out _).Should().BeTrue($"the change carried it: {stored}");
    }

    /// <summary>The other hub runs the newer build and stored a field this hub's build does not know. This hub
    /// saves a change of its own over that row: the field is still in the file afterwards. The store types what
    /// it reads, on a thread of its own, so the read itself has to keep the field.</summary>
    /// <param name="caching">The store that serves files from a snapshot, or the plain one.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFieldOnlyTheStoredRowHas_IsKept(bool caching)
    {
        var ct = TestContext.Current.CancellationToken;
        var options = OfAnOlderBuild();
        var directory = Directory.CreateTempSubdirectory("mw-own-node-save-").FullName;
        using var pools = new IoPoolRegistry();
        try
        {
            IStorageAdapter store = caching
                ? new CachingStorageAdapter(directory, pools)
                : new FileSystemStorageAdapter(directory, pools);
            MeshNode With(MeshNode node, string content) =>
                node with { NodeType = "Story", Content = JsonSerializer.Deserialize<JsonElement>(content) };
            var loaded = Node(1) with { NodeType = "Story", Content = new OlderBuild { Source = "v1" } };
            var hub = new OwnNodeStoreState();
            hub.TookOver(loaded);
            await store.Write(
                With(Node(2), """{"$type":"OlderBuild","source":"v1","added":[1,2,3]}"""), Options).FirstAsync().Await(ct);

            await store.SaveOwnNode(hub, loaded with { Version = 2, Name = "mine" }, options, null, _ => { })
                .FirstAsync().Await(ct);

            var row = await store.Read("space/Doc", Options).FirstAsync().Await(ct);
            row!.Name.Should().Be("mine");
            var content = JsonSerializer.SerializeToElement(row.Content, Options);
            content.TryGetProperty("added", out var added).Should().BeTrue($"the row had it: {content}");
            added.GetArrayLength().Should().Be(3);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The other hub's row with such a field is reported while this hub's save is being answered, and is
    /// read again afterwards. The hub takes the field over, and its next ordinary save still writes it.</summary>
    [Fact]
    public async Task AFieldOnlyAWaitingRowHas_IsKeptByTheNextSave()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = OfAnOlderBuild();
        var directory = Directory.CreateTempSubdirectory("mw-own-node-save-").FullName;
        using var pools = new IoPoolRegistry();
        try
        {
            var store = DispatchProxy.Create<IStorageAdapter, OwnNodeSaveTest.RecordingStore>();
            var calls = (OwnNodeSaveTest.RecordingStore)(object)store;
            calls.Inner = new FileSystemStorageAdapter(directory, pools);
            var loaded = Node(1) with { NodeType = "Story", Content = new OlderBuild { Source = "v1" } };
            await calls.Inner.Write(loaded, options).FirstAsync().Await(ct);
            var hub = new OwnNodeStoreState();
            hub.TookOver(loaded);
            var mine = loaded with { Version = 2, Name = "mine" };
            var other = mine with
            {
                Version = 3,
                Content = JsonSerializer.Deserialize<JsonElement>("""{"$type":"OlderBuild","source":"v1","added":[1,2,3]}"""),
            };
            calls.After = _ =>
            {
                calls.After = null;
                hub.Defers(other, heldVersion: 2).Should().BeTrue("version 2 is not confirmed yet");
                return calls.Inner.Write(other, Options);
            };
            var takenOver = new TaskCompletionSource<MeshNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            await store.SaveOwnNode(hub, mine, options, null, row => takenOver.TrySetResult(row)).FirstAsync().Await(ct);
            var held = await takenOver.Task.WaitAsync(ct);
            hub.TookOver(held);

            await store.SaveOwnNode(hub, held with { Version = 4, Name = "mine again" }, options, null, _ => { })
                .FirstAsync().Await(ct);

            var row = await calls.Inner.Read("space/Doc", Options).FirstAsync().Await(ct);
            row!.Name.Should().Be("mine again");
            var content = JsonSerializer.SerializeToElement(row.Content, Options);
            content.TryGetProperty("added", out _).Should().BeTrue($"the other hub stored it: {content}");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The options of a hub that still runs the older build of <see cref="OlderBuild"/>.</summary>
    private static JsonSerializerOptions OfAnOlderBuild()
    {
        var types = MessageHubExtensions.CreateTypeRegistry();
        types.WithType(typeof(OlderBuild), nameof(OlderBuild));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new ObjectPolymorphicConverter(
            types, NullLogger<ObjectPolymorphicConverter>.Instance,
            contentTypeRegistry: DispatchProxy.Create<IMeshContentTypeRegistry, ANewerBuildIsDue>()));
        return options;
    }

    /// <summary>The content type as the hub's build declares it.</summary>
    public record OlderBuild
    {
        /// <summary>The only field this build knows.</summary>
        public string? Source { get; init; }
    }

    /// <summary>Says of every type that a newer build of it is known.</summary>
    public class ANewerBuildIsDue : DispatchProxy
    {
        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.ReturnType == typeof(bool) ? method.Name == nameof(IMeshContentTypeRegistry.IsSuperseded) : null;
    }

    /// <summary>A newer row waits while a change is unsaved, and is handed out once that change is stored.</summary>
    [Fact]
    public void ANewerRow_WaitsForTheUnsavedChange()
    {
        var state = new OwnNodeStoreState();
        state.TookOver(Node(1));

        state.Defers(Node(3, name: "theirs"), heldVersion: 1).Should().BeFalse("everything held is stored");
        state.Defers(Node(3, name: "theirs"), heldVersion: 2).Should().BeTrue("version 2 is in no row yet");
        state.Stored(Node(2), 2, diverged: false)!.Name.Should().Be("theirs");
        state.Stored(Node(2), 2, diverged: false).Should().BeNull("it is handed out once");
    }

    /// <summary>The hub's own merged row waits too: it has a higher version than the change made meanwhile, and
    /// does not contain it. A change that added nothing ends the wait.</summary>
    [Fact]
    public void AMergedRow_WaitsForAChangeItDoesNotContain()
    {
        var state = new OwnNodeStoreState();
        state.TookOver(Node(10));
        state.Stored(Node(11), 21, diverged: true);

        state.Defers(Node(21), heldVersion: 12).Should().BeTrue("the row contains version 11, not 12");
        state.Defers(Node(20), heldVersion: 12).Should().BeTrue("an echo of the row before it does not either");
        state.Stored(Node(12), 21, diverged: true);
        state.For("space/Doc")!.Reference.Version.Should().Be(12, "the same row, and version 12 adds nothing to it");
        state.Defers(Node(21), heldVersion: 12).Should().BeFalse("nothing held is missing in the row");
    }

    /// <summary>An echo of an older row never replaces the newer row the hub knows, a recreated node does.</summary>
    [Fact]
    public void AnOlderRow_IsNotTakenOver_ARecreatedNodeIs()
    {
        var state = new OwnNodeStoreState();
        state.TookOver(Node(10) with { CreatedDate = Then });
        state.Stored(Node(11) with { CreatedDate = Then }, 21, diverged: true);

        state.Defers(Node(20) with { CreatedDate = Then }, heldVersion: 11).Should().BeTrue();
        state.Defers(Node(1) with { CreatedDate = Then.AddDays(1) }, heldVersion: 12).Should().BeFalse();
    }

    /// <summary>Two answers in the wrong order never move the known row back.</summary>
    [Fact]
    public void AnOlderAnswer_DoesNotMoveTheKnownRowBack()
    {
        var state = new OwnNodeStoreState();
        state.TookOver(Node(1));
        state.Stored(Node(3), 3, diverged: false);
        state.Stored(Node(2), 2, diverged: false);

        state.For("space/Doc")!.RowVersion.Should().Be(3);
        state.For("space/Other").Should().BeNull("another path's row is unknown");
    }

    /// <summary>The row of an own write whose answer was lost is recognised; an equal version by another
    /// writer is not.</summary>
    [Fact]
    public void AnOwnRowIsRecognised_AnEqualVersionOfAnotherWriterIsNot()
    {
        var state = new OwnNodeStoreState();
        state.TookOver(Node(1));
        var mine = Node(2, name: "mine", second: 5);
        state.Attempting(mine, mine);

        state.OwnStateIn(Node(2, name: "mine", second: 5), Options, out var diverged).Should().BeSameAs(mine);
        diverged.Should().BeFalse();
        state.OwnStateIn(Node(2, name: "theirs", second: 6), Options, out _).Should().BeNull();
    }
}
