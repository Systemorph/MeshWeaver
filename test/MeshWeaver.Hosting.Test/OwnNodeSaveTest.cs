using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// #9133: a node hub's save against the store, one hub played by one <see cref="OwnNodeStoreState"/>. Pins
/// what each case costs and what is in the row afterwards. The two real hubs are in
/// <c>WritesFromBothSidesOfADirectoryLeaveTests</c>.
/// </summary>
public class OwnNodeSaveTest
{
    private const string Path = "space/Doc";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Created = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;
    private readonly IStorageAdapter store;
    private readonly RecordingStore calls;
    private int clock;

    /// <summary>The production decorators over the in-memory store, with every call on them recorded.</summary>
    public OwnNodeSaveTest()
    {
        var services = new ServiceCollection();
        services.AddInMemoryPersistence(new InMemoryStorageAdapter());
        store = DispatchProxy.Create<IStorageAdapter, RecordingStore>();
        calls = (RecordingStore)(object)store;
        calls.Inner = services.BuildServiceProvider().GetRequiredService<IStorageAdapter>();
    }

    private MeshNode Node(long version, string name = "base", string? category = null, int createdSecond = 0) =>
        new("Doc", "space")
        {
            Name = name, Category = category, NodeType = "Markdown", Version = version,
            CreatedDate = Created.AddSeconds(createdSecond), LastModified = Created.AddMinutes(++clock),
        };

    private async Task<(OwnNodeStoreState Old, OwnNodeStoreState New)> TwoHubsOf(MeshNode node)
    {
        await calls.Inner.Write(node, Options).FirstAsync().Await(ct);
        var (a, b) = (new OwnNodeStoreState(), new OwnNodeStoreState());
        a.TookOver(node);
        b.TookOver(node);
        return (a, b);
    }

    private Task<OwnNodeSave.Saved?> Save(OwnNodeStoreState hub, MeshNode node, Action<MeshNode>? takeOver = null)
        => store.SaveOwnNode(hub, node, Options, null, takeOver ?? (_ => { })).FirstAsync().Await(ct);

    private Task<MeshNode?> Row() => calls.Inner.Read(Path, Options).FirstAsync().Await(ct);

    /// <summary>A normal save is one statement, however many follow each other.</summary>
    [Fact]
    public async Task ANormalSave_IsOneStatement()
    {
        var (hub, _) = await TwoHubsOf(Node(1));

        await Save(hub, Node(2, "a"));
        await Save(hub, Node(3, "b"));

        calls.Made.Should().Equal("WriteIfVersion", "WriteIfVersion");
        (await Row())!.Name.Should().Be("b");
    }

    /// <summary>Both hubs give their change version 2. The later save keeps both, in either order.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoHubsAtTheSameVersion_BothChangesAreStored(bool oldFirst)
    {
        var (old, @new) = await TwoHubsOf(Node(1));
        var saves = new[] { (Hub: old, Node: Node(2, name: "old")), (Hub: @new, Node: Node(2, category: "new")) };
        MeshNode? takenOver = null;

        foreach (var (hub, node) in oldFirst ? saves : saves.Reverse())
            await Save(hub, node, row => takenOver = row);

        var row = await Row();
        row!.Name.Should().Be("old");
        row.Category.Should().Be("new");
        row.Version.Should().Be(3);
        takenOver!.Version.Should().Be(3, "the later hub takes the merged row over");
    }

    /// <summary>A change sent as data keeps the time and author of the state it was made on. Two hubs then give
    /// different changes the same version AND the same stamp: the other hub's row is not this hub's own.</summary>
    [Fact]
    public async Task ChangesThatKeepTheStampOfTheirBase_AreToldApartByContent()
    {
        var stored = Node(1);
        var (old, @new) = await TwoHubsOf(stored);
        await Save(@new, stored with { Version = 2, Category = "new" });

        await Save(old, stored with { Version = 2, Name = "old" });

        var row = await Row();
        row!.Name.Should().Be("old");
        row.Category.Should().Be("new");
    }

    /// <summary>The shared stamp comes from a save of this hub that was stored but never answered: another hub
    /// loaded that row and made a change on it, as this hub did. The row is still not this hub's own.</summary>
    [Fact]
    public async Task ChangesThatKeepTheStampOfAnUnansweredSave_AreToldApartByContent()
    {
        var (hub, _) = await TwoHubsOf(Node(1));
        var unanswered = Node(2, name: "first");
        calls.LoseAnswerOf = 1;
        await Assert.ThrowsAsync<TimeoutException>(() => Save(hub, unanswered));
        var other = new OwnNodeStoreState();
        other.TookOver(unanswered);
        await Save(other, unanswered with { Version = 3, Category = "other" });

        await Save(hub, unanswered with { Version = 3, Description = "mine" });

        var row = await Row();
        row!.Name.Should().Be("first");
        row.Category.Should().Be("other");
        row.Description.Should().Be("mine");
    }

    /// <summary>A node stored at version 0 is saved as version 1, and its first change is version 1 too: one hub
    /// with two states at one version. The change is stored as it is, without a merge or a new version.</summary>
    /// <param name="keepsTheStamp">The change was sent as data and keeps the time and author.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondStateOfThisHubAtOneVersion_ReplacesTheFirst(bool keepsTheStamp)
    {
        var hub = new OwnNodeStoreState();
        var installed = Node(1, name: "as installed");
        await Save(hub, installed);
        MeshNode? takenOver = null;

        await Save(hub, keepsTheStamp ? installed with { Name = "changed" } : Node(1, name: "changed"), row => takenOver = row);

        var row = await Row();
        row!.Name.Should().Be("changed");
        row.Version.Should().Be(1);
        takenOver.Should().BeNull("no other hub wrote");
        hub.For(Path)!.Reference.Name.Should().Be("changed", "the next merge starts from what is stored");
    }

    /// <summary>Another hub's row is reported while this hub's save is being answered, and waits for it. If the
    /// store holds that row, the hub takes it over. If the store does not hold it (it was announced by another
    /// provider, or the store was set back), the hub keeps the change just stored.</summary>
    /// <param name="stored">The store holds the reported row.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitingRow_IsTakenOverAsTheStoreHoldsIt(bool stored)
    {
        var (hub, _) = await TwoHubsOf(Node(1));
        var other = Node(20, name: stored ? "mine" : "base", category: "other");
        calls.After = _ =>
        {
            hub.Defers(other, heldVersion: 2).Should().BeTrue("version 2 is not confirmed yet");
            return stored ? calls.Inner.Write(other, Options) : Observable.Return<MeshNode?>(null);
        };
        MeshNode? takenOver = null;

        await Save(hub, Node(2, name: "mine"), row => takenOver = row);

        (await Row())!.Name.Should().Be("mine");
        if (stored)
            takenOver!.Category.Should().Be("other");
        else
            takenOver.Should().BeNull("no stored row is newer than the change just stored");
    }

    /// <summary>A waiting row is read again, and the answer comes only after the hub's next save was merged and
    /// stored (#10530). The late row is newer than the first save's row and older than the merged one: the hub
    /// refuses it, whether or not it has taken the merged row over by then.</summary>
    /// <param name="mergedRowTakenOver">The hub's memory holds the merged row already.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateAnswerOfTheRepeatedRead_IsRefused(bool mergedRowTakenOver)
    {
        var (hub, late, merged) = await ALateAnswerAfterAMergedSave(mergedRowTakenOver);

        late.Version.Should().BeInRange(3, merged.Version - 1);
        hub.Defers(late, heldVersion: mergedRowTakenOver ? merged.Version : 6).Should().BeTrue();
        hub.For(Path)!.RowVersion.Should().Be(merged.Version, "what is known to be stored does not move back");
    }

    /// <summary>The merged save is confirmed exactly between the check of an older row and its take-over, so the
    /// hub goes on from the older row. Its next save meets the newer one and keeps everything in it.</summary>
    [Fact]
    public async Task AnOlderRowTakenOverAfterItsCheck_LosesNothing()
    {
        var (hub, late, merged) = await ALateAnswerAfterAMergedSave(mergedRowTakenOver: false);
        hub.TookOver(late);

        await Save(hub, late with { Version = merged.Version, Description = "next", LastModified = Created.AddHours(2) });

        var row = await Row();
        row!.Name.Should().Be("second", "the merged save stored it");
        row.Category.Should().Be("other");
        row.Description.Should().Be("next");
    }

    private async Task<(OwnNodeStoreState Hub, MeshNode Late, MeshNode Merged)> ALateAnswerAfterAMergedSave(
        bool mergedRowTakenOver)
    {
        var (hub, _) = await TwoHubsOf(Node(1));
        var other = Node(5, name: "first", category: "other");
        calls.After = _ =>
        {
            calls.After = null;
            hub.Defers(other, heldVersion: 2).Should().BeTrue("version 2 is not confirmed yet");
            return calls.Inner.Write(other, Options);
        };
        using var answer = new Subject<Unit>();
        calls.HoldNextReadUntil = answer;
        MeshNode? late = null, merged = null;
        await Save(hub, Node(2, name: "first"), row => late = row);
        (calls.HoldNextReadUntil is null).Should().BeTrue("the repeated read was asked");
        late.Should().BeNull("its answer is still out");

        await Save(hub, Node(6, name: "second"), row => merged = row);
        merged!.Category.Should().Be("other");
        if (mergedRowTakenOver)
            hub.TookOver(merged);
        answer.OnNext(Unit.Default);

        late.Should().NotBeNull("the answer has come");
        return (hub, late!, merged);
    }

    /// <summary>The same member: the stored value stays, and the record names the member.</summary>
    [Fact]
    public async Task TheSameMember_LeavesAConflictRecord()
    {
        var (old, @new) = await TwoHubsOf(Node(1));
        await Save(@new, Node(2, name: "new"));

        await Save(old, Node(2, name: "old"));

        (await Row())!.Name.Should().Be("new");
        var record = await calls.Inner.Read($"{Path}/_Activity/write-conflict-2", Options).FirstAsync().Await(ct);
        record!.ContentAs<ActivityLog>(Options)!.Messages.Should().Contain(m => m.Message.Contains("'name'"));
    }

    /// <summary>The row was deleted before the save arrives: refused, and the page stays deleted.</summary>
    [Fact]
    public async Task ADeletedRow_IsNotBroughtBack()
    {
        var (old, _) = await TwoHubsOf(Node(1));
        await calls.Inner.Delete(Path).FirstAsync().Await(ct);

        var save = () => Save(old, Node(2, name: "old"));

        await Assert.ThrowsAsync<NodeDeletedUpdateRefusedException>(save);
        (await Row()).Should().BeNull();
    }

    /// <summary>The node was deleted and created again: the late save leaves the new node alone.</summary>
    [Fact]
    public async Task ARecreatedNode_IsLeftAlone()
    {
        var (old, _) = await TwoHubsOf(Node(4));
        await calls.Inner.Delete(Path).FirstAsync().Await(ct);
        await calls.Inner.Write(Node(1, name: "created again", createdSecond: 9), Options).FirstAsync().Await(ct);

        var save = () => Save(old, Node(5, name: "old"));

        await Assert.ThrowsAsync<NodeDeletedUpdateRefusedException>(save);
        (await Row())!.Name.Should().Be("created again");
    }

    /// <summary>A row that moves during every try ends in an error that says so.</summary>
    [Fact]
    public async Task ARowThatKeepsMoving_EndsInAClearError()
    {
        var (old, _) = await TwoHubsOf(Node(1));
        var foreign = 1;
        calls.Before = call => call != "WriteIfVersion"
            ? Observable.Return<MeshNode?>(null)
            : calls.Inner.Write(Node(100 + ++foreign, category: $"foreign {foreign}"), Options);

        var save = () => Save(old, Node(2, name: "old"));

        var error = await Assert.ThrowsAsync<OwnNodeSaveContendedException>(save);
        error.Message.Should().Contain("NOT saved");
        calls.Made.Count(c => c == "WriteIfVersion").Should().Be(OwnNodeSave.MaxTries + 1);
    }

    /// <summary>Two quick changes of ONE hub to one member: the later one wins, without a conflict.</summary>
    [Fact]
    public async Task TwoOverlappingSavesOfOneHub_AreNoConflict()
    {
        var (hub, _) = await TwoHubsOf(Node(1));
        var first = Node(2, name: "first");
        hub.Attempting(first, first);
        await calls.Inner.WriteIfVersion(first, 1, Options).FirstAsync().Await(ct); // stored, not answered yet

        await Save(hub, Node(3, name: "second"));

        var row = await Row();
        row!.Name.Should().Be("second");
        row.Version.Should().Be(3);
        (await calls.Inner.Exists($"{Path}/_Activity/write-conflict-2").FirstAsync().Await(ct)).Should().BeFalse();
    }

    /// <summary>After a merge that is not taken over yet, the next own change still keeps the other's.</summary>
    [Fact]
    public async Task ASaveBeforeTheMergedRowIsTakenOver_KeepsTheOthersChange()
    {
        var (old, @new) = await TwoHubsOf(Node(1));
        await Save(@new, Node(2, category: "new"));
        await Save(old, Node(2, name: "old"));

        await Save(old, Node(3, name: "old again"));

        var row = await Row();
        row!.Name.Should().Be("old again");
        row.Category.Should().Be("new");
    }

    /// <summary>The row is served by a read-only provider, and another hub stores the node's first own row at
    /// the same moment: both changes are kept.</summary>
    [Fact]
    public async Task TheFirstSaveOverAReadOnlyRow_KeepsARowStoredMeanwhile()
    {
        var shipped = Node(5);
        calls.Shipped = shipped;
        var hub = new OwnNodeStoreState();
        hub.TookOver(shipped);
        var writes = 0;
        calls.Before = _ => ++writes == 2
            ? calls.Inner.Write(shipped with { Category = "other", Version = 6, LastModified = Created.AddHours(1) }, Options)
            : Observable.Return<MeshNode?>(null);

        await Save(hub, Node(6, name: "mine"));

        var row = await Row();
        row!.Name.Should().Be("mine");
        row.Category.Should().Be("other");
    }

    /// <summary>The first save over a read-only row, with nobody else writing, is stored.</summary>
    [Fact]
    public async Task TheFirstSaveOverAReadOnlyRow_IsStored()
    {
        calls.Shipped = Node(5);
        var hub = new OwnNodeStoreState();
        hub.TookOver(calls.Shipped);

        await Save(hub, Node(6, name: "mine"));

        var row = await Row();
        row!.Name.Should().Be("mine");
        row.Version.Should().Be(6);
    }

    /// <summary>A state at the version already stored, but with other content, does not replace the row another
    /// hub stored at that version.</summary>
    [Fact]
    public async Task OtherContentAtTheStoredVersion_KeepsTheOthersRow()
    {
        var (hub, _) = await TwoHubsOf(Node(1));
        await Save(hub, Node(2, name: "first"));
        // The store lost that row to another hub's at the same version.
        await calls.Inner.Write(Node(2, name: "first", category: "other"), Options).FirstAsync().Await(ct);

        await Save(hub, Node(2, name: "second"));

        var row = await Row();
        row!.Name.Should().Be("second");
        row.Category.Should().Be("other");
    }

    /// <summary>The store took a merged row but its answer was lost. The retry recognises the row, and the
    /// hub's memory takes it over.</summary>
    [Fact]
    public async Task AMergedRowWhoseAnswerWasLost_IsTakenOver()
    {
        var (old, @new) = await TwoHubsOf(Node(1));
        await Save(@new, Node(2, category: "new"));
        var mine = Node(2, name: "old");
        calls.LoseAnswerOf = 3;
        await Assert.ThrowsAsync<TimeoutException>(() => Save(old, mine));
        MeshNode? takenOver = null;

        await Save(old, mine, row => takenOver = row);

        takenOver.Should().NotBeNull("the row holds another hub's change");
        takenOver!.Category.Should().Be("new");
        takenOver.Name.Should().Be("old");
    }

    /// <summary>An older save of the hub that is answered late does not undo the newer one: a field the newer
    /// state set back stays as the newer state has it.</summary>
    [Fact]
    public async Task AnOlderSaveThatComesLast_DoesNotUndoTheNewerOne()
    {
        var (hub, _) = await TwoHubsOf(Node(1));
        var overtaken = false;
        calls.Before = _ =>
        {
            if (overtaken)
                return Observable.Return<MeshNode?>(null);
            overtaken = true;
            return store.SaveOwnNode(hub, Node(3, name: "newer"), Options, null, _ => { }).Select(s => s?.Row);
        };

        await Save(hub, Node(2, name: "older", category: "set back later"));

        var row = await Row();
        row!.Name.Should().Be("newer");
        row.Category.Should().BeNull();
    }

    /// <summary>Forwards every call and records the reads and writes.</summary>
    public class RecordingStore : DispatchProxy
    {
        internal IStorageAdapter Inner { get; set; } = null!;
        internal ImmutableList<string> Made { get; private set; } = [];
        /// <summary>Runs before a write reaches the store.</summary>
        internal Func<string, IObservable<MeshNode?>>? Before { get; set; }
        /// <summary>Runs when a write is stored and not answered yet.</summary>
        internal Func<string, IObservable<MeshNode?>>? After { get; set; }
        /// <summary>The next read takes its row at once and answers when this emits.</summary>
        internal IObservable<Unit>? HoldNextReadUntil { get; set; }
        /// <summary>A row a read-only provider serves while the store has none.</summary>
        internal MeshNode? Shipped { get; set; }
        /// <summary>The conditional write, counted from 1, that is stored but never answered.</summary>
        internal int LoseAnswerOf { get; set; }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IStorageAdapter.WriteIfVersion) => Written<bool?>(method, args),
            nameof(IStorageAdapter.Write) => Written<MeshNode?>(method, args),
            nameof(IStorageAdapter.Read) when HoldNextReadUntil is not null => HeldRead(method, args),
            nameof(IStorageAdapter.Read) when Shipped is { } shipped =>
                ((IObservable<MeshNode?>)Forward(method, args)!).Select(row => row ?? shipped),
            _ => Forward(method, args),
        };

        private IObservable<MeshNode?> HeldRead(MethodInfo method, object?[]? args)
        {
            var until = HoldNextReadUntil!;
            HoldNextReadUntil = null;
            return ((IObservable<MeshNode?>)Forward(method, args)!).SelectMany(row => until.Take(1).Select(_ => row));
        }

        private object? Forward(MethodInfo method, object?[]? args)
        {
            Made = Made.Add(method.Name);
            return method.Invoke(Inner, args);
        }

        private IObservable<T> Written<T>(MethodInfo method, object?[]? args) => Observable.Defer(() =>
        {
            Made = Made.Add(method.Name);
            var lost = method.Name == nameof(IStorageAdapter.WriteIfVersion)
                && Made.Count(c => c == method.Name) == LoseAnswerOf;
            return (Before?.Invoke(method.Name) ?? Observable.Return<MeshNode?>(null))
                .Take(1)
                .SelectMany(_ => (IObservable<T>)method.Invoke(Inner, args)!)
                .SelectMany(answer => (After?.Invoke(method.Name) ?? Observable.Return<MeshNode?>(null)).Take(1).Select(_ => answer))
                .SelectMany(answer => lost ? Observable.Throw<T>(new TimeoutException("the answer was lost")) : Observable.Return(answer));
        });
    }
}
