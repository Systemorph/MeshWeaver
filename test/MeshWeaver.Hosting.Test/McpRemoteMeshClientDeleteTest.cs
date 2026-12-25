using System;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MeshWeaver.Hosting.Persistence.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The remote <c>delete</c> tool takes <c>paths</c> (a JSON array as a string). The client sent
/// <c>path</c>, so every synced deletion was refused with "unknown argument", stayed pending, and the
/// next pull brought the deleted pages back. The tool also reports a refused path as text in a
/// successful result, which must not count as deleted.
/// </summary>
public class McpRemoteMeshClientDeleteTest
{
    [Fact]
    public void Delete_SendsThePathsArgument_AsAJsonArrayString()
    {
        var arguments = McpRemoteMeshClient.DeleteArguments("Space/It's \"quoted\"");

        arguments.Keys.Should().ContainSingle().Which.Should().Be("paths");
        JsonSerializer.Deserialize<string[]>(arguments["paths"] as string ?? "[]")
            .Should().ContainSingle().Which.Should().Be("@Space/It's \"quoted\"");
    }

    [Theory]
    [InlineData("Deleted: Space/Page")]
    [InlineData("Nothing to delete at Space/Page: it was already absent.")]
    public void AnAnswerThatThePathIsGone_IsASuccess(string answer) =>
        McpRemoteMeshClient.DeleteFailure(answer).Should().BeNull();

    [Theory]
    [InlineData("Error: deleting 'Space/Page': access denied")]
    [InlineData("Invalid JSON: unexpected token")]
    [InlineData("No paths provided.")]
    [InlineData("")]
    public void AnyOtherAnswer_IsAFailure(string answer) =>
        McpRemoteMeshClient.DeleteFailure(answer).Should().NotBeNull();

    /// <summary>The real call, over HTTP, against a server that answers like the remote tool does.</summary>
    [Theory]
    [InlineData("Deleted: Space/Page", null)]
    [InlineData("Error: deleting 'Space/Page': access denied", "access denied")]
    public async Task Delete_OverTheWire_SendsPaths_AndFailsOnARefusal(string answer, string? expectedFault)
    {
        JsonNode? sent = null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var server = builder.Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapPost("/mcp", async (HttpContext http) =>
        {
            var request = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            var method = (string?)request?["method"];
            // A notification has no id and gets no answer.
            if (request?["id"] is not { } id) return Results.StatusCode(StatusCodes.Status202Accepted);
            // The client asks for a newer handshake first and falls back when the method is unknown.
            if (method is not ("initialize" or "tools/call"))
                return Results.Text(new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" },
                }.ToJsonString(), "application/json");
            if (method == "tools/call") sent = request["params"]?.DeepClone();
            JsonNode result = method == "initialize"
                ? new JsonObject
                {
                    ["protocolVersion"] = request["params"]?["protocolVersion"]?.DeepClone(),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" },
                }
                : new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = answer }),
                };
            return Results.Text(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result,
            }.ToJsonString(), "application/json");
        });
        await server.StartAsync(TestContext.Current.CancellationToken);
        await using var client = new McpRemoteMeshClient(server.Urls.Single(), "token", new JsonSerializerOptions());

        var fault = await client.Delete("Space/Page")
            .Select(_ => (Exception?)null)
            .Catch((Exception ex) => Observable.Return<Exception?>(ex))
            .Should().Emit();

        ((string?)sent?["name"]).Should().Be("delete");
        sent?["arguments"]?.ToJsonString().Should().Be(DeleteWireArguments);
        if (expectedFault is null)
            fault.Should().BeNull();
        else
            fault?.Message.Should().Contain(expectedFault);
        (fault is null).Should().Be(expectedFault is null);
    }

    private static readonly string DeleteWireArguments =
        new JsonObject { ["paths"] = "[\"@Space/Page\"]" }.ToJsonString();
}
