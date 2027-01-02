using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.AI;   // MeshOperations — its namespace is a frozen binary contract (#2370)
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Kernel;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A write that changes a page's text never leaves the rendering of the old text behind</b>
/// (Systemorph/MeshWeaver#10529).
///
/// <para>A Markdown node stores its text and, beside it, a rendering of it — in the content and mirrored on the
/// node. Only <c>edit_content</c> renewed the rendering. Every other way to write the text kept the old one, so the
/// node carried the former text to whoever reads the whole node: an agent's <c>get</c>, the search index.</para>
///
/// <para>Each case writes the text by one route and names nothing else. <b>SHOULD-FAIL-IF</b> that route commits
/// without <see cref="MarkdownBody.WithoutOutdatedRendering"/>.</para>
/// </summary>
public class TheStoredRenderingFollowsTheTextTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string OldText = "The former words";
    private const string NewText = "The current words";
    private const string OldHtml = "<p>The former words</p>";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly CommitShapes shapes = new();

    private MeshOperations Ops => new(Mesh);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder)
        .ConfigureServices(services => services.AddSingleton<IEntityCommitCompletion>(shapes));

    /// <summary>Records in which shapes a page whose text changes reaches a commit.</summary>
    private sealed class CommitShapes : IEntityCommitCompletion
    {
        public ConcurrentQueue<(string Path, Type? Before, Type? After)> Seen { get; } = new();

        public object Complete(string collection, object before, object after)
        {
            if (before is MeshNode previous && after is MeshNode next)
                Seen.Enqueue((next.Path, previous.Content?.GetType(), next.Content?.GetType()));
            return after;
        }
    }

    /// <summary>The ways a text reaches a node that exists, each writing the text and nothing else.</summary>
    public enum Route
    {
        /// <summary>The <c>patch</c> tool.</summary>
        PatchTool,
        /// <summary>The <c>update</c> tool, sending back the node as read with other text.</summary>
        UpdateTool,
        /// <summary><c>GetMeshNodeStream(path).Update</c>.</summary>
        StreamUpdate,
        /// <summary>An upsert that carries only the text: an import, a copy over an existing node.</summary>
        Upsert,
        /// <summary>A merge patch sent by a client that is not .NET.</summary>
        ClientPatch,
        /// <summary>A data change: an undo, a synced subscriber's write-back.</summary>
        DataChange,
    }

    private async Task<string> CreatePage(bool typed, CancellationToken ct)
    {
        var id = "page" + Guid.NewGuid().ToString("N")[..8];
        object content = typed
            ? new MarkdownContent { Content = OldText, PrerenderedHtml = OldHtml, Abstract = "kept" }
            : JsonSerializer.SerializeToElement(
                new { content = OldText, prerenderedHtml = OldHtml, @abstract = "kept" });
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition)
            {
                Name = "Page", NodeType = "Markdown", State = MeshNodeState.Active,
                Content = content, PreRenderedHtml = OldHtml,
            })
            .Take(1).Should().Within(Budget).Emit("the page must exist first", cancellationToken: ct);
        var path = $"{TestPartition}/{id}";
        (await Read(path, OldText, ct)).Html.Should().Be(OldHtml, "the control: the page starts with a stored rendering");
        return path;
    }

    private async Task<(MeshNode Node, string? Html)> Read(string path, string text, CancellationToken ct)
    {
        var node = await Mesh.GetMeshNodeStream(path)
            .Where(n => MarkdownBody.Of(n, Mesh.JsonSerializerOptions) == text)
            .FirstAsync().Timeout(Budget).Await(ct);
        return (node, node.ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)?.PrerenderedHtml);
    }

    private async Task Write(Route route, string path, string text, CancellationToken ct)
    {
        var patch = JsonSerializer.Serialize(new { content = new { content = text } });
        switch (route)
        {
            case Route.PatchTool:
                (await Ops.Patch(path, patch).FirstAsync().Timeout(Budget).Await(ct)).Should().StartWith("Patched:");
                break;
            case Route.UpdateTool:
                var read = (await ReadNode(path).Timeout(Budget).Await(ct))!;
                var sent = read with { Content = read.ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)! with { Content = text } };
                (await Ops.Update(JsonSerializer.Serialize(new[] { sent }, Mesh.JsonSerializerOptions))
                    .FirstAsync().Timeout(Budget).Await(ct)).Should().StartWith("Updated:");
                break;
            case Route.StreamUpdate:
                await Mesh.GetMeshNodeStream(path).Update<MarkdownContent>(c => c with { Content = text })
                    .FirstAsync().Timeout(Budget).Await(ct);
                break;
            case Route.Upsert:
                (await RequestHub.Observe<CreateOrUpdateNodeResponse>(
                        new CreateOrUpdateNodeRequest(MeshNode.FromPath(path) with
                        {
                            Name = "Page", NodeType = "Markdown", Content = new MarkdownContent { Content = text },
                        }), o => o.WithTarget(Mesh.Address))
                    .FirstAsync().Timeout(Budget).Await(ct)).Message.Success.Should().BeTrue();
                break;
            case Route.ClientPatch:
                (await RequestHub.Observe<PatchDataResponse>(
                        new PatchDataRequest(new MeshNodeReference(), new RawJson(patch)),
                        o => o.WithTarget(new Address(path)))
                    .FirstAsync().Timeout(Budget).Await(ct)).Message.Success.Should().BeTrue();
                break;
            case Route.DataChange:
                var current = (await ReadNode(path).Timeout(Budget).Await(ct))!;
                (await RequestHub.Observe<DataChangeResponse>(
                        DataChangeRequest.Update([current with
                        {
                            Content = current.ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)! with { Content = text },
                        }]), o => o.WithTarget(new Address(path)))
                    .FirstAsync().Timeout(Budget).Await(ct)).Message.Status.Should().Be(DataChangeStatus.Committed);
                break;
        }
    }

    [Theory(Timeout = 180_000)]
    [InlineData(Route.PatchTool, true)]
    [InlineData(Route.PatchTool, false)]
    [InlineData(Route.UpdateTool, true)]
    [InlineData(Route.StreamUpdate, true)]
    [InlineData(Route.Upsert, true)]
    [InlineData(Route.ClientPatch, true)]
    [InlineData(Route.ClientPatch, false)]
    [InlineData(Route.DataChange, true)]
    public async Task ANewText_LeavesNoRenderingOfTheOldOne(Route route, bool typed)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await CreatePage(typed, ct);

        await Write(route, path, NewText, ct);

        var (node, html) = await Read(path, NewText, ct);
        html.Should().BeNull("the rendering belonged to the former text");
        node.PreRenderedHtml.Should().BeNull("the node's mirror of it belonged to the former text too");
        JsonSerializer.Serialize(node, Mesh.JsonSerializerOptions).Should().NotContain("former");
        if (route != Route.Upsert) // an upsert replaces the content whole
            node.ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)!.Abstract.Should().Be("kept",
                "only the rendering is derived from the text");
        MarkdownBody.Render(node).Should().Contain(NewText, "a page is rendered from its text");
    }

    /// <summary>A page may store its code list without a rendering; the list of the former text goes with that text,
    /// and stays when another member is written.</summary>
    [Theory(Timeout = 180_000)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AStoredCodeList_GoesWithItsText(bool typed, bool writerClearsTheRendering)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "cells" + Guid.NewGuid().ToString("N")[..8];
        var path = $"{TestPartition}/{id}";
        const string cells = "```csharp --render area\nvar former = 1;\n```";
        var code = new SubmitCodeRequest("var former = 1;") { Id = "area" };
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition)
            {
                Name = "Page", NodeType = "Markdown", State = MeshNodeState.Active,
                Content = typed
                    ? new MarkdownContent
                    {
                        Content = cells, CodeSubmissions = [code],
                        PrerenderedHtml = writerClearsTheRendering ? "<p>former</p>" : null,
                    }
                    : JsonSerializer.SerializeToElement(new
                    {
                        content = cells, codeSubmissions = new[] { new { code = code.Code, id = code.Id } },
                    }),
            })
            .Take(1).Should().Within(Budget).Emit("the page must exist first", cancellationToken: ct);

        (await Ops.Patch(path, """{"content":{"abstract":"kept"}}""").FirstAsync().Timeout(Budget).Await(ct))
            .Should().StartWith("Patched:");
        JsonSerializer.Serialize((await Read(path, cells, ct)).Node, Mesh.JsonSerializerOptions)
            .Should().Contain("codeSubmissions", "the text is the same");

        var current = cells.Replace("former", "current");
        if (writerClearsTheRendering)
            await Mesh.GetMeshNodeStream(path)
                .Update<MarkdownContent>(c => c with { Content = current, PrerenderedHtml = null })
                .FirstAsync().Timeout(Budget).Await(ct);
        else
            await Write(Route.PatchTool, path, current, ct);

        var (node, _) = await Read(path, current, ct);
        JsonSerializer.Serialize(node, Mesh.JsonSerializerOptions).Should().NotContain("former");
        MarkdownViewLogic.Render(MarkdownBody.Of(node, Mesh.JsonSerializerOptions) ?? "", null, null).CodeSubmissions
            .Should().ContainSingle(c => c.Code.Contains("current"), "the cells are taken from the text");
    }

    /// <summary>A write that holds the page in another shape than its owner does, as it meets the owner.</summary>
    public enum ShapeChange
    {
        /// <summary>A typed update of a page held as JSON, sent to the owner as a patch.</summary>
        JsonToTypedByPatch,
        /// <summary>The same update on the owner itself.</summary>
        JsonToTypedByOwner,
        /// <summary>A data change that carries the typed page.</summary>
        JsonToTypedByDataChange,
        /// <summary>A write on the owner that edits the page as a JSON object.</summary>
        TypedToJsonObjectByOwner,
        /// <summary>A write on the owner that carries the page as parsed JSON.</summary>
        TypedToJsonElementByOwner,
    }

    /// <summary>The page's shape may change with the write, and the code list of the former text goes all the same
    /// (Systemorph/MeshWeaver#10533). The shapes are asserted, so a case cannot quietly stop covering its pair.</summary>
    [Theory(Timeout = 180_000)]
    [InlineData(ShapeChange.JsonToTypedByPatch, typeof(JsonElement), typeof(MarkdownContent))]
    [InlineData(ShapeChange.JsonToTypedByOwner, typeof(JsonElement), typeof(MarkdownContent))]
    [InlineData(ShapeChange.JsonToTypedByDataChange, typeof(JsonElement), typeof(MarkdownContent))]
    [InlineData(ShapeChange.TypedToJsonObjectByOwner, typeof(MarkdownContent), typeof(JsonObject))]
    [InlineData(ShapeChange.TypedToJsonElementByOwner, typeof(MarkdownContent), typeof(JsonElement))]
    public async Task AStoredCodeList_GoesWithItsText_WhenTheShapeChanges(ShapeChange change, Type before, Type after)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "shape" + Guid.NewGuid().ToString("N")[..8];
        var path = $"{TestPartition}/{id}";
        var json = JsonSerializer.SerializeToElement(new
        {
            content = OldText, codeSubmissions = new[] { new { code = "var former = 1;" } },
        });
        await NodeFactory.CreateNode(new MeshNode(id, TestPartition)
            {
                Name = "Page", NodeType = "Markdown", State = MeshNodeState.Active,
                Content = before == typeof(MarkdownContent) ? json.Deserialize<MarkdownContent>(Mesh.JsonSerializerOptions) : json,
            })
            .Take(1).Should().Within(Budget).Emit("the page must exist first", cancellationToken: ct);
        await Read(path, OldText, ct);
        var hub = Mesh.GetHostedHub(new Address(path), HostedHubCreation.Never);
        hub.Should().NotBeNull("the read above activated the owner");
        var owner = hub!.GetWorkspace().GetMeshNodeStream();

        JsonObject Edited(MeshNode node)
        {
            var page = JsonSerializer.SerializeToNode(node.Content, Mesh.JsonSerializerOptions)!.AsObject();
            page["content"] = NewText;
            return page;
        }
        switch (change)
        {
            case ShapeChange.JsonToTypedByPatch:
                await Write(Route.StreamUpdate, path, NewText, ct);
                break;
            case ShapeChange.JsonToTypedByDataChange:
                await Write(Route.DataChange, path, NewText, ct);
                break;
            case ShapeChange.JsonToTypedByOwner:
                await owner.Update<MarkdownContent>(c => c with { Content = NewText }).FirstAsync().Timeout(Budget).Await(ct);
                break;
            case ShapeChange.TypedToJsonObjectByOwner:
                await owner.Update(n => n with { Content = Edited(n) }).FirstAsync().Timeout(Budget).Await(ct);
                break;
            case ShapeChange.TypedToJsonElementByOwner:
                await owner.Update(n => n with { Content = JsonSerializer.SerializeToElement(Edited(n)) })
                    .FirstAsync().Timeout(Budget).Await(ct);
                break;
        }

        var node = await owner.Where(n => MarkdownBody.Of(n, Mesh.JsonSerializerOptions) == NewText)
            .FirstAsync().Timeout(Budget).Await(ct);
        // Recorded at the commit: a stream hands the page out typed, whatever shape is stored.
        shapes.Seen.Should().Contain((path, before, after));
        JsonSerializer.Serialize(node, Mesh.JsonSerializerOptions).Should().NotContain("former");
    }

    [Fact(Timeout = 180_000)]
    public async Task AWriteThatLeavesTheTextAlone_KeepsTheRendering()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await CreatePage(typed: true, ct);

        (await Ops.Patch(path, """{"name":"Renamed","content":{"abstract":"other"}}""")
            .FirstAsync().Timeout(Budget).Await(ct)).Should().StartWith("Patched:");

        var node = await Mesh.GetMeshNodeStream(path).Where(n => n.Name == "Renamed")
            .FirstAsync().Timeout(Budget).Await(ct);
        node.ContentAs<MarkdownContent>(Mesh.JsonSerializerOptions)!.PrerenderedHtml.Should().Be(OldHtml);
        node.PreRenderedHtml.Should().Be(OldHtml);
    }

    /// <summary>The write after the one that dropped the rendering starts from the owner's state, not from a copy
    /// that still holds it — and an edit that brings its own rendering keeps it.</summary>
    [Fact(Timeout = 180_000)]
    public async Task AnEditRightAfterAPatch_Lands_WithItsOwnRendering()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = await CreatePage(typed: true, ct);

        await Write(Route.PatchTool, path, NewText, ct);
        (await Ops.EditContent(path, "current", "latest").FirstAsync().Timeout(Budget).Await(ct))
            .Should().StartWith("Edited:");

        var (node, html) = await Read(path, "The latest words", ct);
        html.Should().Contain("The latest words");
        node.PreRenderedHtml.Should().Be(html);
    }
}
