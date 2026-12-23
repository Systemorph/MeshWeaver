using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The edit form of a node renders a list of records as rows of fields bound to the node's own array
/// (MeshWeaver#9585). Before, it showed the array as read-only JSON text, so such a list could only be
/// changed by an agent or through the API.
///
/// <para>A client addresses a row by its position. The tests therefore act as the client does — they
/// take the row as rendered, let another writer change the list, and then write — and assert which
/// PERSON'S entry changed, not which position.</para>
/// </summary>
public class NodeBoundRecordListTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string PostType = "ListPost";
    private const string Space = "ListSpace";

    /// <summary>One element of the edited list.</summary>
    public record Mention
    {
        /// <summary>The person's name.</summary>
        public required string Name { get; init; }

        /// <summary>The person's handle.</summary>
        public string? Handle { get; init; }
    }

    /// <summary>An element with a member no single field can hold.</summary>
    public record Attachment
    {
        /// <summary>The file name.</summary>
        public string? File { get; init; }

        /// <summary>A nested list.</summary>
        public ImmutableList<string>? Tags { get; init; }
    }

    /// <summary>The content of the node under test.</summary>
    public record Post
    {
        /// <summary>The text.</summary>
        public string? Text { get; init; }

        /// <summary>The list the form edits.</summary>
        public ImmutableList<Mention>? Mentions { get; init; }

        /// <summary>A list the form cannot edit in rows.</summary>
        public ImmutableList<Attachment>? Attachments { get; init; }
    }

    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddMeshNodes(
            new MeshNode(PostType)
            {
                Name = "Post",
                HubConfiguration = config => config.AddMeshDataSource(s => s.WithContentType<Post>()),
            },
            new MeshNode(Space) { NodeType = "Space", Name = Space },
            Seed("Three", Ann, Ben, Cas),
            Seed("Empty"),
            new MeshNode("Unset", Space) { Name = "Unset", NodeType = PostType, Content = new Post { Text = "t" } });

    private static readonly Mention Ann = new() { Name = "Ann", Handle = "@ann" };
    private static readonly Mention Ben = new() { Name = "Ben", Handle = "@ben" };
    private static readonly Mention Cas = new() { Name = "Cas", Handle = "@cas" };
    private static readonly Mention Dee = new() { Name = "Dee", Handle = "@dee" };

    private static MeshNode Seed(string id, params Mention[] mentions) => new(id, Space)
    {
        Name = id,
        NodeType = PostType,
        Content = new Post { Text = "t", Mentions = [.. mentions] },
    };

    private ISynchronizationStream<JsonElement> OpenForm(string path)
        => GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            new Address(path), new LayoutAreaReference(MeshNodeLayoutAreas.OverviewArea));

    /// <summary>The list of the form and the area it is rendered at.</summary>
    private async Task<(ISynchronizationStream<JsonElement> Stream, ItemTemplateControl List)> OpenList(string path)
    {
        var stream = OpenForm(path);
        var list = await stream.WalkTree(MeshNodeLayoutAreas.OverviewArea).OfType<ItemTemplateControl>()
            .Should().Within(TestTimeouts.Convergence)
            .Match(l => LayoutAreaReference.TryParseMeshNodeDataContext(l.DataContext) is { SubPath: "mentions" },
                "the form shows the list as rows bound to the node's own array");
        return (stream, list ?? throw new InvalidOperationException("no list"));
    }

    /// <summary>The rows as a client renders them: resolved off the node through the list's own binding.</summary>
    private async Task<RowContext[]> Rows(ItemTemplateControl list, int count)
    {
        var context = Parse(list.DataContext);
        var pointer = list.Data.Should().BeOfType<JsonPointerReference>().Subject;
        var array = (JsonElement?)await MeshNodeBindingExtensions
            .Bind(Mesh, context.NodePath, context.BindContent, context.SubPath, pointer)
            .Should().Within(TestTimeouts.Convergence)
            .Match(v => v is JsonElement { ValueKind: JsonValueKind.Array } a && a.GetArrayLength() == count,
                $"the list shows {count} rows");
        return array.GetValueOrDefault().EnumerateArray().Select((value, i) => new RowContext
        {
            Pointer = $"{list.DataContext}/{i}", Index = i, Count = count, Value = value.Clone(),
        }).ToArray();
    }

    private static (string NodePath, bool BindContent, string? SubPath) Parse(string? dataContext)
        => LayoutAreaReference.TryParseMeshNodeDataContext(dataContext)
           ?? throw new InvalidOperationException($"'{dataContext}' is not bound to a node");

    /// <summary>What a renderer does when the person types into a field of a row.</summary>
    private IObservable<Exception> Type(RowContext row, string field, string value)
    {
        var errors = new ReplaySubject<Exception>();
        var context = Parse(row.Pointer);
        MeshNodeBindingExtensions.WriteInRow(Mesh, NullLogger.Instance, context.NodePath, context.BindContent,
            context.SubPath, new JsonPointerReference(field), value, row, errors.OnNext);
        return errors;
    }

    private Task Change(string path, Func<ImmutableList<Mention>, ImmutableList<Mention>> change)
        => Mesh.GetMeshNodeStream(path).Update(node => node with { Content = Content(node) with { Mentions = change(Mentions(node)) } })
            .Should().Within(TestTimeouts.Convergence).Emit();

    private Post Content(MeshNode node)
        => node.ContentAs<Post>(Mesh.JsonSerializerOptions) ?? throw new InvalidOperationException("the node lost its content");

    private ImmutableList<Mention> Mentions(MeshNode node) => Content(node).Mentions ?? [];

    private Task Settles(string path, params Mention[] expected)
        => Mesh.GetMeshNodeStream(path).Should().Within(TestTimeouts.Convergence).Match(
            node => Mentions(node).SequenceEqual(expected),
            $"the node holds {string.Join(", ", expected.Select(m => m.ToString()))}");

    /// <summary>The area of the button with this text, found by walking the control areas.</summary>
    private static async Task<string> ButtonArea(ISynchronizationStream<JsonElement> stream, string text)
    {
        var areas = await stream.Select(change => ButtonAreas(change.Value, text).ToArray())
            .Should().Within(TestTimeouts.Convergence).Match(found => found.Length == 1, $"one '{text}' button is rendered");
        return areas![0];
    }

    /// <summary>A rendered text field bound to <paramref name="field"/> that declares no context of its own.</summary>
    private static bool HasRowField(JsonElement store, string field)
        => store.ValueKind == JsonValueKind.Object && store.TryGetProperty(LayoutAreaReference.Areas, out var areas)
           && areas.EnumerateObject().Any(area => area.Value.ValueKind == JsonValueKind.Object
               && area.Value.TryGetProperty("$type", out var type) && type.GetString()?.EndsWith(nameof(TextFieldControl)) == true
               && !area.Value.TryGetProperty("dataContext", out _)
               && area.Value.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
               && data.TryGetProperty("pointer", out var pointer) && pointer.GetString() == field);

    private static IEnumerable<string> ButtonAreas(JsonElement store, string text)
    {
        if (store.ValueKind != JsonValueKind.Object || !store.TryGetProperty(LayoutAreaReference.Areas, out var areas))
            yield break;
        foreach (var area in areas.EnumerateObject())
            if (area.Value.ValueKind == JsonValueKind.Object
                && area.Value.TryGetProperty("$type", out var type) && type.GetString()?.EndsWith(nameof(ButtonControl)) == true
                && area.Value.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                && data.GetString() == text)
                yield return JsonSerializer.Deserialize<string>(area.Name) ?? area.Name;
    }

    /// <summary>
    /// Clicks the button with this text. The form renders again once the viewer's rights are known, and
    /// the owner refuses a click on an area that render replaced ("not on the page"); the click is then
    /// made again on the button that is there now, as a person would.
    /// </summary>
    private static async Task Click(ISynchronizationStream<JsonElement> stream, string text, RowContext? row = null)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var area = await ButtonArea(stream, text);
            var verdict = new ReplaySubject<bool>(1);
            using var submission = stream.SubmitUserAction(new ClickedEvent(area, stream.StreamId) { Row = row },
                actingUser: null, onRefused: _ => verdict.OnNext(false), onAccepted: () => verdict.OnNext(true));
            if (await verdict.Should().Within(TestTimeouts.Convergence).Emit("the owner answers the click"))
                return;
            await stream.Select(change => ButtonAreas(change.Value, text).ToArray())
                .Should().Within(TestTimeouts.Convergence).Match(found => found.Length == 1 && found[0] != area,
                    "the refused button was replaced by the next render");
        }

        throw new InvalidOperationException($"the '{text}' button never took a click");
    }

    [Fact]
    public async Task ARowsFields_ReadAndWriteTheNodesOwnArray()
    {
        const string path = $"{Space}/Three";
        var (stream, list) = await OpenList(path);
        // The row template is rendered once, below the list's own area, which the tree walk stops at.
        await stream.Select(change => HasRowField(change.Value, "handle"))
            .Should().Within(TestTimeouts.Convergence).Match(found => found,
                "a field of the row takes its context from the row it is rendered in");

        var rows = await Rows(list, 3);
        _ = Type(rows[1], "handle", "@benjamin");

        await Settles(path, Ann, Ben with { Handle = "@benjamin" }, Cas);
    }

    [Fact]
    public async Task AnEditWhileAnotherWriterAddsARow_KeepsBoth()
    {
        const string path = $"{Space}/Three";
        var (_, list) = await OpenList(path);
        var rows = await Rows(list, 3);

        await Change(path, l => l.Add(Dee));
        _ = Type(rows[0], "handle", "@anna");

        await Settles(path, Ann with { Handle = "@anna" }, Ben, Cas, Dee);
    }

    /// <summary>
    /// The defect a position alone would cause: Ann is removed after the form was rendered, so Cas now
    /// stands where Ben stood.
    /// </summary>
    [Fact]
    public async Task AnEditAfterAnEarlierRowWasRemoved_LandsOnTheRowThatWasRendered()
    {
        const string path = $"{Space}/Three";
        var (_, list) = await OpenList(path);
        var rows = await Rows(list, 3);

        await Change(path, l => l.RemoveAt(0));
        _ = Type(rows[1], "handle", "@benjamin");

        await Settles(path, Ben with { Handle = "@benjamin" }, Cas);
    }

    [Fact]
    public async Task AnEditOfARowThatIsGone_IsRefused_AndChangesNothing()
    {
        const string path = $"{Space}/Three";
        var (_, list) = await OpenList(path);
        var rows = await Rows(list, 3);

        await Change(path, l => l.RemoveAt(1));
        var errors = Type(rows[1], "handle", "@benjamin");

        await errors.Should().Within(TestTimeouts.Convergence).Match(
            e => e.ToString().Contains("not in it any more"), "the person is told that the row is gone");
        await Settles(path, Ann, Cas);
    }

    /// <summary>
    /// A person types a name and tabs on before the first write is rendered back. The second write still
    /// carries the old row, and must not be taken for an edit of a row that is gone.
    /// </summary>
    [Fact]
    public async Task ASecondFieldTypedBeforeTheFirstIsRendered_IsKept()
    {
        const string path = $"{Space}/Three";
        var (_, list) = await OpenList(path);
        var rows = await Rows(list, 3);

        _ = Type(rows[2], "name", "Caspar");
        _ = Type(rows[2], "handle", "@caspar");

        await Settles(path, Ann, Ben, new Mention { Name = "Caspar", Handle = "@caspar" });
    }

    [Fact]
    public async Task Remove_TakesTheRowThatWasClicked_AlsoWhenItMoved()
    {
        const string path = $"{Space}/Three";
        var (stream, list) = await OpenList(path);
        var rows = await Rows(list, 3);

        await Change(path, l => l.Insert(0, Dee));
        await Click(stream, "Remove", rows[1]);

        await Settles(path, Dee, Ann, Cas);
    }

    [Theory]
    [InlineData("Empty")]
    [InlineData("Unset")]
    public async Task Add_AppendsAnEmptyRow_ThatCanBeFilledIn(string id)
    {
        var path = $"{Space}/{id}";
        var (stream, list) = await OpenList(path);

        await Click(stream, "+ Add");

        var rows = await Rows(list, 1);
        _ = Type(rows[0], "name", "Ann");
        _ = Type(rows[0], "handle", "@ann");
        await Settles(path, Ann);
    }

    /// <summary>A renderer that only knows the position (one older than the row check) writes nothing.</summary>
    [Fact]
    public async Task AWriteThatNamesOnlyAPosition_IsRefused()
    {
        const string path = $"{Space}/Three";
        var (_, list) = await OpenList(path);
        var context = Parse((await Rows(list, 3))[1].Pointer);
        var errors = new ReplaySubject<Exception>();

        MeshNodeBindingExtensions.Write(Mesh, NullLogger.Instance, context.NodePath, context.BindContent,
            context.SubPath, new JsonPointerReference("handle"), "@benjamin", errors.OnNext);

        await errors.Should().Within(TestTimeouts.Convergence).Match(
            e => e.ToString().Contains("not the row that was shown there"), "a position alone does not name a row");
        await Settles(path, Ann, Ben, Cas);
    }

    /// <summary>A list whose records hold a nested list keeps the read-only text.</summary>
    [Fact]
    public async Task OnlyTheListOfSimpleRecords_IsShownAsRows()
    {
        var (stream, _) = await OpenList($"{Space}/Three");
        await stream.WalkTree(MeshNodeLayoutAreas.OverviewArea).OfType<LabelControl>()
            .Should().Within(TestTimeouts.Convergence).Match(
                l => l.Data is JsonPointerReference { Pointer: "attachments" }, "the other list stays read-only text");
    }
}
