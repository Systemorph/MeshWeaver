using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Domain;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#10063: on a node's Edit page, "+ Add" and "x" of a <see cref="MeshNodeCollectionAttribute"/>
/// list write the NODE. They used to write the page's one-way <c>/data</c> mirror of it: the chips changed,
/// the node kept its list, and the next change of the node brought the old list back.
/// Every assertion here reads the node, never the page.
/// </summary>
public class CollectionEditWritesTheNodeTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string CrewType = "CrewType";
    private const string Space = "CrewSpace";
    private const string CrewPath = "CrewSpace/Crew";

    /// <summary>The platform's Edit page, under a name that also hands the test the owner's side of it.</summary>
    private const string EditPage = "CrewEdit";
    private readonly ReplaySubject<LayoutAreaHost> opened = new(1);

    /// <summary>One entry of the list.</summary>
    public record CrewEntry
    {
        /// <summary>The group.</summary>
        public string Group { get; init; } = "";
    }

    /// <summary>The node's content.</summary>
    public record CrewContent
    {
        /// <summary>A second field, which a collection edit must leave alone.</summary>
        public string? Colour { get; init; }

        /// <summary>The list under test.</summary>
        [MeshNodeCollection("nodeType:Group")]
        public IReadOnlyList<CrewEntry> Groups { get; init; } = [];
    }

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .AddMeshNodes(
            new MeshNode(CrewType)
            {
                Name = "Crew",
                HubConfiguration = config => config.AddMeshDataSource(s => s.WithContentType<CrewContent>())
                    .AddLayout(layout => layout.WithView(EditPage, (host, ctx) =>
                    {
                        opened.OnNext(host);
                        return MeshNodeLayoutAreas.EditNode(host, ctx);
                    })),
            },
            new MeshNode(Space) { NodeType = "Space", Name = Space },
            new MeshNode("Crew", Space)
            {
                Name = "Crew",
                NodeType = CrewType,
                Content = new CrewContent
                {
                    Colour = "TEAL",
                    Groups = [new CrewEntry { Group = "G/one" }, new CrewEntry { Group = "G/two" }],
                },
            });

    /// <summary>The x of the first chip removes that entry from the node, and only that entry.</summary>
    [Fact]
    public async Task Remove_TakesTheItemOutOfTheNode()
    {
        var stream = Open();
        await Click(stream, await AreaOf(stream, EditPage, c => c is ButtonControl { Data: "×" }));
        await NodeHas("TEAL", "G/two");

        // The second entry moved into the first one's place: its x removes IT, not what stood there before.
        await Click(stream, await AreaOf(stream, EditPage, c => c is ButtonControl { Data: "×", Label: "Remove: G/two" }));
        await NodeHas("TEAL");
    }

    /// <summary>
    /// The x changes the list the node holds at that moment: an entry somebody else added while the page
    /// was open stays.
    /// </summary>
    [Fact]
    public async Task Remove_KeepsWhatSomebodyElseAdded()
    {
        var stream = Open();
        var remove = await AreaOf(stream, EditPage, c => c is ButtonControl { Data: "×", Label: "Remove: G/two" });
        await Mesh.GetMeshNodeStream(CrewPath).Update(node => node with
        {
            Content = node.ContentAs<CrewContent>(Mesh.JsonSerializerOptions)! with
            {
                Groups = [new CrewEntry { Group = "G/one" }, new CrewEntry { Group = "G/two" }, new CrewEntry { Group = "G/new" }],
            },
        }).Should().Within(TestTimeouts.Convergence).Emit();
        await Click(stream, remove);
        await NodeHas("TEAL", "G/one", "G/new");
    }

    /// <summary>"+ Add" writes the picked entry into the node, behind the ones it has.</summary>
    [Fact]
    public async Task Add_PutsThePickedItemIntoTheNode()
    {
        var stream = Open();
        await Click(stream, await AreaOf(stream, EditPage, c => c is ButtonControl { Data: "+ Add" }));
        var pickerArea = await AreaOf(stream, DialogControl.DialogArea, c => c is MeshNodePickerControl);
        var picker = (MeshNodePickerControl)(await stream.GetControlStream(pickerArea)
            .Should().Within(TestTimeouts.Convergence).Match(c => c is MeshNodePickerControl))!;
        var add = await AreaOf(stream, DialogControl.DialogArea, c => c is ButtonControl { Data: "Add" });
        stream.UpdatePointer("G/three", picker.DataContext!, (JsonPointerReference)picker.Data!);
        // The pick travels to the owner as its own message; the click below reads it there.
        var owner = await opened.Should().Within(TestTimeouts.Convergence).Emit("the owner rendered the page");
        var formId = JsonSerializer.Deserialize<string>(picker.DataContext![LayoutAreaReference.GetDataPointer("").IndexOf('"')..])!;
        await owner.Stream.GetDataStream<JsonElement>(formId).Should().Within(TestTimeouts.Convergence)
            .Match(form => form.GetProperty("selectedItem").GetString() == "G/three", "the pick reached the owner");
        await Click(stream, add);
        await NodeHas("TEAL", "G/one", "G/two", "G/three");
    }

    private ISynchronizationStream<JsonElement> Open()
        => GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            new Address(CrewPath), new LayoutAreaReference(EditPage));

    private async Task NodeHas(string colour, params string[] groups)
        => await Mesh.GetMeshNodeStream(CrewPath)
            .Select(node => node.ContentAs<CrewContent>(Mesh.JsonSerializerOptions))
            .Should().Within(TestTimeouts.Convergence)
            .Match(c => c is not null && c.Colour == colour && c.Groups.Select(g => g.Group).SequenceEqual(groups),
                $"the node itself holds {string.Join(", ", groups)}");

    private static async Task Click(ISynchronizationStream<JsonElement> stream, string area)
    {
        var refusal = await Observable.Create<string?>(observer => stream.SubmitUserAction(
                new ClickedEvent(area, stream.StreamId), null,
                onRefused: sentence => { observer.OnNext(sentence); observer.OnCompleted(); },
                onAccepted: () => { observer.OnNext(null); observer.OnCompleted(); }))
            .Should().Within(TestTimeouts.Convergence).Emit("the click is answered");
        refusal.Should().BeNull("the click is accepted");
    }

    /// <summary>The first area below <paramref name="root"/> whose control matches.</summary>
    private static async Task<string> AreaOf(
        ISynchronizationStream<JsonElement> stream, string root, Func<UiControl, bool> match)
        => await stream.Select(change => change.Value.TryGetProperty(LayoutAreaReference.Areas, out var areas)
                ? areas.EnumerateObject().Select(a => JsonSerializer.Deserialize<string>(a.Name)!)
                    .Where(a => a.StartsWith(root + "/", StringComparison.Ordinal))
                    .OrderBy(a => a, StringComparer.Ordinal).ToArray()
                : [])
            .SelectMany(names => names.ToObservable().Select(name =>
                stream.GetControlStream(name).Take(1).Where(c => c is not null && match(c)).Select(_ => name)).Concat())
            .Should().Within(TestTimeouts.Convergence).Emit($"a matching control is rendered under {root}");
}
