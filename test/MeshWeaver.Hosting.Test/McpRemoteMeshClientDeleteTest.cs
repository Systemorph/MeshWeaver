using System.Text.Json;
using MeshWeaver.Hosting.Persistence.Http;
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
        JsonSerializer.Deserialize<string[]>((string)arguments["paths"]!)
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
}
