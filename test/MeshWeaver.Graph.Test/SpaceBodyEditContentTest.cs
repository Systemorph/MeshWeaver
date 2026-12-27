using System;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.AI;   // MeshOperations — its namespace is a frozen binary contract (#2370)
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// <c>edit_content</c> edits the page of a Space, its <see cref="Space.Body"/> (Systemorph/MeshWeaver#9331).
///
/// <para>A Space's page is a long Markdown text, but EditContent knew only Markdown and Code nodes. It answered
/// "its content is Space, not editable text", and one changed sentence took a patch of the whole text.</para>
/// </summary>
public class SpaceBodyEditContentTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private async Task<string> SeedSpace(object content)
    {
        var id = "space" + Guid.NewGuid().ToString("N")[..8];
        return (await SeedTopLevel(new MeshNode(id) { Name = "Acme", NodeType = SpaceNodeType.NodeType, Content = content })).Path;
    }

    private async Task<string> Edit(string path, string oldText, string newText, CancellationToken ct)
    {
        var answer = await new MeshOperations(Mesh).EditContent(path, oldText, newText)
            .FirstAsync().Timeout(Budget).Await(ct);
        Output.WriteLine($"edit answered: {answer}");
        return answer;
    }

    private async Task<MeshNode> Read(string path, CancellationToken ct)
        => await ReadNode(path).Timeout(Budget).Await(ct)
           ?? throw new InvalidOperationException($"no node at {path}");

    /// <summary>One sentence of the body changes; the rest of the Space stays.</summary>
    [Fact(Timeout = 180_000)]
    public async Task TheBodyOfASpace_IsEdited_AndItsOtherFieldsStay()
    {
        var path = await SeedSpace(new Space { Body = "# Welcome\n\nalpha and more", Description = "kept", Website = "https://example.com" });

        (await Edit(path, "alpha", "beta", TestContext.Current.CancellationToken)).Should().StartWith("Edited:");

        var space = (await Read(path, TestContext.Current.CancellationToken)).ContentAs<Space>(Mesh.JsonSerializerOptions);
        space?.Body.Should().Be("# Welcome\n\nbeta and more");
        space?.Description.Should().Be("kept");
        space?.Website.Should().Be("https://example.com");
    }

    /// <summary>A text the body does not contain is refused and nothing is written.</summary>
    [Fact(Timeout = 180_000)]
    public async Task ATextTheBodyDoesNotContain_IsRefused_AndNothingIsWritten()
    {
        var path = await SeedSpace(new Space { Body = "alpha", Description = "gamma" });
        var before = await Read(path, TestContext.Current.CancellationToken);

        (await Edit(path, "gamma", "beta", TestContext.Current.CancellationToken)).Should().StartWith("Error:", "only the body is the page's text, not the description");

        (await Read(path, TestContext.Current.CancellationToken)).Version.Should().Be(before.Version);
    }

    /// <summary>A Space without a body of its own has no text to edit; the welcome text it shows is not stored.</summary>
    [Fact(Timeout = 180_000)]
    public async Task ASpaceWithoutABody_IsRefused()
        => (await Edit(await SeedSpace(new Space { Description = "alpha" }), "alpha", "beta", TestContext.Current.CancellationToken)).Should().StartWith("Error: cannot edit");

    /// <summary>Untyped content is read by its shape too, and every other member survives the edit.</summary>
    [Fact]
    public void AnUntypedSpace_IsEditedInPlace()
    {
        var live = new MeshNode("acme")
        {
            NodeType = SpaceNodeType.NodeType,
            Content = JsonDocument.Parse("""{"$type":"Space","body":"alpha","later":"kept"}""").RootElement.Clone(),
        };

        var edited = MeshOperations.ApplyAnchoredEdit(live, "alpha", "beta", replaceAll: false);

        MeshOperations.ExtractEditableText(edited).Should().Be("beta");
        JsonNode.Parse(JsonSerializer.Serialize(edited.Content))?["later"]?.GetValue<string>().Should().Be("kept");
        MeshOperations.ExtractEditableText(live with { NodeType = "Group" }).Should().BeNull("only a Space's body is known to be its page");
    }
}
