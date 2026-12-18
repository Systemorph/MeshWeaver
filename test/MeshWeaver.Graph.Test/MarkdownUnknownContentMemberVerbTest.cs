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
/// 🚨 <b>A content member the caller names and <see cref="MarkdownContent"/> does not declare is
/// refused by the <c>create</c> and <c>patch</c> verbs — even though the record keeps a round-trip
/// buffer</b> (Systemorph/MeshWeaver#9406).
///
/// <para>Measured: an agent created Markdown pages with <c>{"$type":"MarkdownContent","body":"…"}</c>
/// and patched one with <c>{"content":{"body":"…"}}</c>. Both verbs answered success. The created
/// pages could not be displayed ("it holds: body"), and the patched page kept showing its old text
/// with the new text stored beside it, never shown. The verbs' unknown-member rule exempted every
/// type with a <c>[JsonExtensionData]</c> member, and <see cref="MarkdownContent"/> has one: a
/// buffer that keeps members a NEWER build wrote, which nothing reads. A key the caller typed is not
/// such a member, so the buffer must not exempt it. <c>update</c> keeps the exemption, because it
/// round-trips a whole record that may carry buffered members it did not author.</para>
/// </summary>
public class MarkdownUnknownContentMemberVerbTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private static string NewId() => "md" + Guid.NewGuid().ToString("N")[..8];

    private static string NodeJson(string id, string contentJson)
        => $$"""{"id":"{{id}}","namespace":"{{TestPartition}}","name":"Page","nodeType":"{{MarkdownNodeType.NodeType}}","content":{{contentJson}}}""";

    private static Task<string> Run(IObservable<string> op, System.Threading.CancellationToken ct)
        => op.FirstAsync().Timeout(Budget).Await(ct);

    [Fact(Timeout = 180_000)]
    public async Task Create_WithTheBodyUnderBody_IsRefusedNamingIt_AndWritesNothing()
    {
        var id = NewId();

        var answer = await Run(new MeshOperations(Mesh)
            .Create(NodeJson(id, """{"$type":"MarkdownContent","body":"# Guide\n\ntext"}""")), TestContext.Current.CancellationToken);

        Output.WriteLine($"create answered: {answer}");
        answer.Should().StartWith("Error: refused create",
            "a page whose body sits under an undeclared key cannot be displayed; storing it is the defect");
        answer.Should().Contain("'body'").And.Contain(nameof(MarkdownContent)).And.Contain("Nothing was written");

        var stored = await ReadNode($"{TestPartition}/{id}").Timeout(Budget).Await(TestContext.Current.CancellationToken);
        stored.Should().BeNull("a refused create leaves no node behind");
    }

    [Fact(Timeout = 180_000)]
    public async Task Create_WithAnUndeclaredMemberBesideContent_IsRefusedNamingOnlyIt()
    {
        var answer = await Run(new MeshOperations(Mesh)
            .Create(NodeJson(NewId(), """{"$type":"MarkdownContent","content":"# Guide","body":"other text"}""")), TestContext.Current.CancellationToken);

        Output.WriteLine($"create answered: {answer}");
        answer.Should().StartWith("Error: refused create");
        answer.Should().Contain("'body'").And.NotContain("'content'", "content IS declared");
    }

    [Fact(Timeout = 180_000)]
    public async Task Patch_WithTheNewTextUnderBody_IsRefused_AndTheStoredTextStays()
    {
        var id = NewId();
        var path = $"{TestPartition}/{id}";
        var ops = new MeshOperations(Mesh);
        (await Run(ops.Create(NodeJson(id, """{"$type":"MarkdownContent","content":"old text"}""")), TestContext.Current.CancellationToken))
            .Should().StartWith("Created:", "the control: the declared shape is created");
        var before = await ReadNode(path).Timeout(Budget).Await(TestContext.Current.CancellationToken);

        var answer = await Run(ops.Patch(path, """{"content":{"body":"new text"}}"""), TestContext.Current.CancellationToken);

        Output.WriteLine($"patch answered: {answer}");
        answer.Should().StartWith("Error: refused patch",
            "the new text would be stored beside the body and never shown");
        answer.Should().Contain("'body'").And.Contain(nameof(MarkdownContent));

        var after = await ReadNode(path).Timeout(Budget).Await(TestContext.Current.CancellationToken);
        after!.Version.Should().Be(before!.Version, "a refused patch writes nothing");
        JsonSerializer.SerializeToNode(after.Content, Mesh.JsonSerializerOptions)!.AsObject()
            .ContainsKey("body").Should().BeFalse("no stray key may reach the store");
    }

    [Fact(Timeout = 180_000)]
    public async Task Patch_OfTheDeclaredContentMember_StillLands()
    {
        var id = NewId();
        var path = $"{TestPartition}/{id}";
        var ops = new MeshOperations(Mesh);
        (await Run(ops.Create(NodeJson(id, """{"$type":"MarkdownContent","content":"old text"}""")), TestContext.Current.CancellationToken))
            .Should().StartWith("Created:");

        var answer = await Run(ops.Patch(path, """{"content":{"content":"new text"}}"""), TestContext.Current.CancellationToken);

        Output.WriteLine($"patch answered: {answer}");
        answer.Should().StartWith("Patched:", "the declared member is the control: the refusal is about the stray key only");
    }

    [Fact]
    public void TheRoundTripBuffer_ExemptsOnlyWhenAskedTo()
    {
        var delta = JsonNode.Parse("""{"$type":"MarkdownContent","content":"x","body":"y"}""")!.AsObject();
        var options = Mesh.JsonSerializerOptions;

        MeshOperations.UnknownContentMembersOfType(delta, typeof(MarkdownContent), options, honourRoundTripBuffer: false)
            .Should().Equal(["body"], "create and patch judge the keys the caller typed");
        MeshOperations.UnknownContentMembersOfType(delta, typeof(MarkdownContent), options, honourRoundTripBuffer: true)
            .Should().BeEmpty("update round-trips a whole record whose buffer may hold a newer build's members");
        MeshOperations.UnknownContentMembersOfType(
                JsonNode.Parse("""{"unknownMembers":{}}""")!.AsObject(), typeof(MarkdownContent), options,
                honourRoundTripBuffer: false)
            .Should().Equal(["unknownMembers"], "the buffer property itself is not a content member on the wire");
    }
}
