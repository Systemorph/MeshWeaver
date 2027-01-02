using System.Text.Json;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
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
