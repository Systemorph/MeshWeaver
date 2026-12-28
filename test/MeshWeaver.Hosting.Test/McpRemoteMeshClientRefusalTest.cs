using System;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MeshWeaver.Hosting.Persistence.Http;
using MeshWeaver.Mesh;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The remote <c>get</c> answers a refusal as TEXT in a successful result, and the client parsed it as JSON
/// (MeshWeaver.Plugins#6902). A page that does not exist yet below a <c>content/</c> segment is answered
/// "Error: File '…' not found in collection 'content'", so its push failed with "'E' is an invalid start of
/// a value" on every pass and the page never reached the remote.
/// </summary>
public class McpRemoteMeshClientRefusalTest
{
    private const string Path = "Space/content/Deck-2026.pdf";

    [Theory]
    [InlineData("Not found: Space/content/Deck-2026.pdf")]
    [InlineData("Error: File 'Deck-2026.pdf' not found in collection 'content'")]
    [InlineData("Error: File 'It's a \"deck\".pdf' not found in collection 'content'")]
    [InlineData("Error: Content collection '_Documents' not found")]
    [InlineData("")]
    public async Task Get_AnAbsentPage_IsNull(string answer)
    {
        await using var remote = await FakeRemote.Start(answer);

        (await remote.Client.Get(Path).Should().Emit()).Should().BeNull();
    }

    /// <summary>The control: whatever does not state absence faults, so a caller never takes it for absent.</summary>
    [Theory]
    [InlineData("Error: Timeout resolving 'content/Deck-2026.pdf' at Space")]
    [InlineData("Error: Access denied: no Read permission on 'Space'")]
    [InlineData("Error: Error accessing file 'a' from collection 'content': File 'b' not found in collection 'content'")]
    [InlineData("Unavailable: Space/content/Deck-2026.pdf could not be read")]
    [InlineData("The text of a file that lies at the same path.")]
    public async Task Get_AnyOtherAnswer_Faults_NamingTheCallAndTheAnswer(string answer)
    {
        await using var remote = await FakeRemote.Start(answer);

        var fault = await Fault(remote.Client.Get(Path));

        fault.Should().BeOfType<InvalidOperationException>();
        fault?.Message.Should().Contain($"get({Path})").And.Contain(answer);
    }

    [Fact]
    public async Task Get_APage_IsThePage()
    {
        var json = JsonSerializer.Serialize(new MeshNode("Deck-2026.pdf", "Space/content") { Name = "Deck" });
        await using var remote = await FakeRemote.Start(json);

        var node = await remote.Client.Get(Path).Should().Emit();

        node?.Name.Should().Be("Deck");
    }

    [Theory]
    [InlineData("create", "Created: Space/content/Deck-2026.pdf", false)]
    [InlineData("create", "Created: Space/content/Deck-2026.pdf\nWarning: 1 dead link", false)]
    [InlineData("create", "Error: creating node: Node already exists", true)]
    [InlineData("create", "Invalid JSON: unexpected token", true)]
    [InlineData("create", "", true)]
    [InlineData("update", "Updated: Space/content/Deck-2026.pdf", false)]
    [InlineData("update", "Error: updating Space/content/Deck-2026.pdf: Access denied", true)]
    [InlineData("update", "No nodes provided.", true)]
    public async Task AWrite_IsDeliveredOnlyWhenTheRemoteSaysSo(string tool, string answer, bool refused)
    {
        await using var remote = await FakeRemote.Start(answer);
        var node = new MeshNode("Deck-2026.pdf", "Space/content") { Name = "Deck" };

        var fault = await Fault(tool == "create" ? remote.Client.Create(node) : remote.Client.Update(node));

        remote.CalledTool.Should().Be(tool);
        (fault is not null).Should().Be(refused);
        if (refused)
            fault?.Message.Should().Contain($"{tool}({Path})").And.Contain(answer.Length == 0 ? "(empty answer)" : answer);
    }

    private static async Task<Exception?> Fault<T>(IObservable<T> call) =>
        await call.Select(_ => (Exception?)null)
            .Catch((Exception ex) => Observable.Return<Exception?>(ex))
            .Should().Emit();

    /// <summary>A server that answers every tool call with one text, as the remote tools do.</summary>
    private sealed class FakeRemote(WebApplication server, string answer) : IAsyncDisposable
    {
        private McpRemoteMeshClient? client;

        public string? CalledTool { get; private set; }

        public McpRemoteMeshClient Client =>
            client ??= new McpRemoteMeshClient(server.Urls.Single(), "token", new JsonSerializerOptions());

        public static async Task<FakeRemote> Start(string answer)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            var server = builder.Build();
            server.Urls.Add("http://127.0.0.1:0");
            var remote = new FakeRemote(server, answer);
            server.MapPost("/mcp", (Delegate)remote.Handle);
            await server.StartAsync(TestContext.Current.CancellationToken);
            return remote;
        }

        private async Task<IResult> Handle(HttpContext http)
        {
            var request = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            var method = (string?)request?["method"];
            // A notification has no id and gets no answer.
            if (request?["id"] is not { } id) return Results.StatusCode(StatusCodes.Status202Accepted);
            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
            switch (method)
            {
                case "initialize":
                    reply["result"] = new JsonObject
                    {
                        ["protocolVersion"] = request["params"]?["protocolVersion"]?.DeepClone(),
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" },
                    };
                    break;
                case "tools/call":
                    CalledTool = (string?)request["params"]?["name"];
                    reply["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = answer }),
                    };
                    break;
                default:
                    // The client asks for a newer handshake first and falls back when the method is unknown.
                    reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
                    break;
            }
            return Results.Text(reply.ToJsonString(), "application/json");
        }

        public async ValueTask DisposeAsync()
        {
            if (client is not null) await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }
}
