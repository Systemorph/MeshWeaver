using System;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MeshWeaver.AI;   // MeshOperations — its namespace is a frozen binary contract (#2370)
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b><c>edit_content</c> edits a Markdown page whose content is stored UNTYPED</b>
/// (Systemorph/MeshWeaver#9331).
///
/// <para>Measured: Markdown pages written without <c>$type</c>, their text under <c>body</c>, are
/// stored as an untyped <see cref="JsonElement"/> — <see cref="MarkdownContent"/> refuses to bind a
/// payload whose text sits under an undeclared key (#4600), so the node never types. EditContent then
/// answered "its content is JsonElement, not editable text", and only a whole-text patch could change
/// the page. Create now refuses that shape (#9406), but pages written before it stay in the store.
/// EditContent reads the text in whatever shape it arrives and writes the page back TYPED, its text
/// under the declared <c>content</c> member.</para>
/// </summary>
public class UntypedMarkdownEditContentTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private static string NewId() => "md" + Guid.NewGuid().ToString("N")[..8];

    private static Task<string> Run(IObservable<string> op, System.Threading.CancellationToken ct)
        => op.FirstAsync().Timeout(Budget).Await(ct);

    private async Task<string> SeedUntyped(string nodeType, string contentJson)
    {
        var id = NewId();
        var content = JsonDocument.Parse(contentJson).RootElement.Clone();
        var seeded = await SeedTopLevel(new MeshNode(id, TestPartition)
        {
            Name = "Page",
            NodeType = nodeType,
            Content = content,
        });
        seeded.Content.Should().BeOfType<JsonElement>("the fixture is a page stored without a $type");
        return seeded.Path;
    }

    private async Task<MeshNode> Read(string path)
    {
        var node = await ReadNode(path).Timeout(Budget).Await(TestContext.Current.CancellationToken);
        node.Should().NotBeNull($"the page at {path} was seeded");
        return node ?? throw new InvalidOperationException($"no node at {path}");
    }

    [Fact(Timeout = 180_000)]
    public async Task APageWithItsTextUnderBody_IsEdited_AndWrittenBackTyped()
    {
        var path = await SeedUntyped(MarkdownNodeType.NodeType,
            """{"body":"# Guide\n\nalpha and more","tags":["kept"],"abstract":"kept too"}""");

        var answer = await Run(new MeshOperations(Mesh).EditContent(path, "alpha", "beta"), TestContext.Current.CancellationToken);

        Output.WriteLine($"edit answered: {answer}");
        answer.Should().StartWith("Edited:", "the page's text is right there under 'body'");
        var after = await Read(path);
        var md = after.Content.Should().BeOfType<MarkdownContent>(
            "the edit writes the page back typed, so the portal can display it again").Subject;
        md.Content.Should().Be("# Guide\n\nbeta and more");
        md.Tags.Should().Equal(["kept"], "declared members the payload carried survive the repair");
        md.Abstract.Should().Be("kept too");
        JsonSerializer.SerializeToNode(after.Content, Mesh.JsonSerializerOptions).Should().BeOfType<JsonObject>()
            .Which.ContainsKey("body").Should().BeFalse("the text moved to the declared member, not copied beside it");
    }

    [Fact(Timeout = 180_000)]
    public async Task APageStoredUntypedWithTheDeclaredMember_IsEdited()
    {
        var path = await SeedUntyped(MarkdownNodeType.NodeType, """{"content":"alpha"}""");

        var answer = await Run(new MeshOperations(Mesh).EditContent(path, "alpha", "beta"), TestContext.Current.CancellationToken);

        Output.WriteLine($"edit answered: {answer}");
        answer.Should().StartWith("Edited:");
        (await Read(path)).Content.Should().BeOfType<MarkdownContent>().Which.Content.Should().Be("beta");
    }

    [Fact(Timeout = 180_000)]
    public async Task TwoCandidateBodies_AreNotGuessed_AndNothingIsWritten()
    {
        var path = await SeedUntyped(MarkdownNodeType.NodeType, """{"body":"alpha","text":"alpha too"}""");
        var before = await Read(path);

        var answer = await Run(new MeshOperations(Mesh).EditContent(path, "alpha", "beta"), TestContext.Current.CancellationToken);

        Output.WriteLine($"edit answered: {answer}");
        answer.Should().StartWith("Error: cannot edit", "which key is the body would be a guess");
        (await Read(path)).Version.Should().Be(before.Version);
    }

    [Fact(Timeout = 180_000)]
    public async Task Create_WithTheBodyUnderBodyAndNoType_IsRefused()
    {
        var id = NewId();
        var json = $$$"""{"id":"{{{id}}}","namespace":"{{{TestPartition}}}","name":"Page","nodeType":"{{{MarkdownNodeType.NodeType}}}","content":{"body":"# x"}}""";

        var answer = await Run(new MeshOperations(Mesh).Create(json), TestContext.Current.CancellationToken);

        Output.WriteLine($"create answered: {answer}");
        answer.Should().StartWith("Error: refused create", "new pages must not be stored in the shape that broke editing")
            .And.Contain("'body'");
    }

    [Fact]
    public void UntypedMarkdownSource_ReadsOnlyMarkdownPagesWithOneTextMember()
    {
        static MeshNode Node(string nodeType, string json)
            => new("p", "ns") { NodeType = nodeType, Content = JsonDocument.Parse(json).RootElement.Clone() };

        MeshOperations.UntypedMarkdownSource(Node(MarkdownNodeType.NodeType, """{"body":"x"}"""))?.Key.Should().Be("body");
        MeshOperations.UntypedMarkdownSource(Node(MarkdownNodeType.NodeType, """{"content":"x","body":"y"}"""))?.Text
            .Should().Be("x", "the declared member wins");
        MeshOperations.UntypedMarkdownSource(Node(MarkdownNodeType.NodeType, """{"body":"x","markdown":"y"}""")).Should().BeNull();
        MeshOperations.UntypedMarkdownSource(Node(MarkdownNodeType.NodeType, """{"body":3}""")).Should().BeNull();
        MeshOperations.UntypedMarkdownSource(Node(MarkdownNodeType.NodeType, "\"x\"")).Should().BeNull();
        MeshOperations.UntypedMarkdownSource(Node("Group", """{"body":"x"}""")).Should().BeNull(
            "only a Markdown page's body is known to be its text; structured content goes through Patch");
        MeshOperations.UntypedMarkdownSource(
                new MeshNode("p", "ns") { NodeType = MarkdownNodeType.NodeType, Content = JsonNode.Parse("""{"text":"x"}""") })
            ?.Key.Should().Be("text", "a JsonObject is read as well as a JsonElement");
        MeshOperations.UntypedMarkdownSource(Node(MarkdownNodeType.NodeType, """{"Body":"x"}""")).Should().NotBeNull(
            "member names are read case-insensitively, as the write-back binds them");
    }
}
