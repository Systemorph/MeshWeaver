using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#10213: a writer replaces a whole list of rows, as raw JSON, twice. The node must hold the
/// rows of the second write and none of the first, and a stored 0 or false must stay one, whatever the
/// row's members are initialized to.
///
/// <para>The array merge finds a replaced row by comparing it with the writer's base, element by
/// element. When the writer's copy of a row and the owner's copy spell the same row differently, the
/// old row is not recognised as replaced and stays beside the new one. That happened while an explicit 0
/// was dropped on write and read back as the member's initializer.</para>
/// </summary>
public class AListWrittenTwiceHoldsNoDuplicateRowsTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string BoardType = "LessonBoardType";
    private const string Space = "LessonSpace";
    private const string BoardPath = "LessonSpace/Board";

    /// <summary>One row, with members whose initializer is not the CLR default and members without one.</summary>
    public record LessonRow
    {
        /// <summary>The row's key.</summary>
        public string Kind { get; init; } = "";
        /// <summary>A number initialized to something other than 0.</summary>
        public int Rung { get; init; } = -1;
        /// <summary>A switch initialized to true.</summary>
        public bool Active { get; init; } = true;
        /// <summary>A duration initialized to something other than zero.</summary>
        public TimeSpan Pause { get; init; } = TimeSpan.FromMinutes(5);
        /// <summary>A number without an initializer.</summary>
        public int Shift { get; init; }
        /// <summary>The value the second write changes.</summary>
        public int Samples { get; init; }
    }

    /// <summary>The node's content.</summary>
    public record LessonBoard
    {
        /// <summary>The list under test.</summary>
        public ImmutableList<LessonRow> Learning { get; init; } = [];
    }

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        // The writer knows the content type too, as a mesh with the package installed does.
        .ConfigureHub(hub => hub.WithTypes(typeof(LessonBoard), typeof(LessonRow)))
        .AddMeshNodes(
            new MeshNode(BoardType)
            {
                Name = "Lesson board",
                HubConfiguration = config => config.AddMeshDataSource(s => s.WithContentType<LessonBoard>()),
            },
            new MeshNode(Space) { NodeType = "Space", Name = Space },
            new MeshNode("Board", Space) { Name = "Board", NodeType = BoardType, Content = new LessonBoard() });

    /// <summary>Each write names every member explicitly, defaults included.</summary>
    /// <param name="pause">True: the second write starts once the first is visible to a reader of
    /// the node. False: the second write is issued as soon as the first is acknowledged.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSecondWriteReplacesTheRowsOfTheFirst(bool pause)
    {
        for (var samples = 1; samples <= 4; samples++)
        {
            await Write(samples);
            if (pause)
                await Holds(samples);
        }
        await Holds(4);
    }

    /// <summary>Four writes issued at once, none waiting for the one before it. Which of them lands last
    /// is not the claim; the write after them replaces whatever they left.</summary>
    [Fact]
    public async Task WritesIssuedTogetherLeaveOneRow()
    {
        await Task.WhenAll(Enumerable.Range(1, 4).Select(Write));
        await Write(5);
        await Holds(5);
    }

    private async Task Write(int samples)
        => await Mesh.GetMeshNodeStream(BoardPath).Update(node => node with
        {
            Content = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["$type"] = nameof(LessonBoard),
                ["learning"] = new[] { new { kind = "bug", rung = 0, active = false, pause = "00:00:00", shift = 0, samples } },
            }),
        }).Should().Within(TestTimeouts.Convergence).Emit($"write {samples} is acknowledged",
            cancellationToken: TestContext.Current.CancellationToken);

    private async Task Holds(int samples)
    {
        var board = await Mesh.GetMeshNodeStream(BoardPath)
            .Select(node => node.ContentAs<LessonBoard>(Mesh.JsonSerializerOptions))
            .Should().Within(TestTimeouts.Convergence)
            .Match(b => b is not null && b.Learning.Any(r => r.Samples == samples), $"write {samples} arrived",
                TestContext.Current.CancellationToken);
        Assert.NotNull(board);
        board.Learning.Should().Equal(
            new LessonRow
            {
                Kind = "bug", Rung = 0, Active = false, Pause = TimeSpan.Zero, Shift = 0, Samples = samples,
            });
    }
}
