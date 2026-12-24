using System;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.AI;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A <c>limit:N</c> in the query text and the <c>limit</c> parameter of
/// <see cref="MeshOperations.Search"/> both bound the answer: the smaller one applies, and
/// <c>limit</c>, <c>count</c> and <c>truncated</c> are measured against it (MeshWeaver.Plugins#8497).
/// Every surface that searches goes through this method. The REST <c>/search</c> endpoints pass no
/// parameter at all, so for them the text is the only place a caller can state a limit.
/// </summary>
public class SearchAppliesTheSmallerLimitTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const int Matches = 5;
    private const string Folder = TestPartition + "/SearchLimitProbe";

    private async Task<JsonElement> Search(string queryLimit, int? parameter, string? basePath, CancellationToken ct)
    {
        await Seed(ct);
        var location = basePath is null ? $"namespace:{Folder} " : "";
        var query = $"{location}nodeType:Markdown {queryLimit}".Trim();
        var operations = new MeshOperations(Mesh);
        return await Answer(parameter is { } limit
            ? operations.Search(query, basePath, limit)
            : operations.Search(query, basePath), ct);
    }

    private async Task<JsonElement> Answer(IObservable<string> operation, CancellationToken ct)
    {
        var answer = await operation.Should().Within(TestTimeouts.Convergence).Emit("the operation must answer", ct);
        Output.WriteLine(answer);
        return JsonDocument.Parse(answer).RootElement;
    }

    private async Task Seed(CancellationToken ct)
    {
        var service = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        await service.CreateNode(new MeshNode("SearchLimitProbe", TestPartition) { Name = "Probe", NodeType = "Markdown" })
            .FirstAsync().Await(ct);
        for (var i = 1; i <= Matches; i++)
            await service.CreateNode(new MeshNode($"Doc{i}", Folder) { Name = $"Doc {i}", NodeType = "Markdown" })
                .FirstAsync().Await(ct);
    }

    /// <summary>The smaller limit cuts the answer; a text limit that is no positive number bounds nothing.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData("limit:2", null, null, 2)]
    [InlineData("limit:2", null, "@" + Folder, 2)]
    [InlineData("", 3, null, 3)]
    [InlineData("limit:2", 4, null, 2)]
    [InlineData("limit:4", 2, null, 2)]
    [InlineData("limit:2", 2, null, 2)]
    [InlineData("limit:abc", 3, null, 3)]
    [InlineData("limit:0", 3, null, 3)]
    [InlineData("limit:-3", 3, null, 3)]
    [InlineData("limit:all", 3, null, 3)]
    public async Task TheSmallerLimitApplies_AndTheAnswerSaysItWasCut(
        string queryLimit, int? parameter, string? basePath, int applied)
    {
        var envelope = await Search(queryLimit, parameter, basePath, TestContext.Current.CancellationToken);

        envelope.GetProperty("results").GetArrayLength().Should().Be(applied);
        envelope.GetProperty("count").GetInt32().Should().Be(applied);
        envelope.GetProperty("limit").GetInt32().Should().Be(applied, "the answer names the limit that was applied");
        envelope.GetProperty("truncated").GetBoolean().Should().BeTrue("more nodes match than were returned");
        envelope.GetProperty("hint").GetString().Should().Contain("limit:N",
            "raising only one of the two limits does not help when the other is the smaller");
    }

    /// <summary>A limit the matches do not exceed cuts nothing, and the answer says so.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ALimitTheMatchesDoNotExceed_IsNotTruncated()
    {
        var envelope = await Search($"limit:{Matches}", null, null, TestContext.Current.CancellationToken);

        envelope.GetProperty("count").GetInt32().Should().Be(Matches);
        envelope.GetProperty("limit").GetInt32().Should().Be(Matches);
        envelope.GetProperty("truncated").GetBoolean().Should().BeFalse();
        envelope.TryGetProperty("hint", out _).Should().BeFalse();
    }

    /// <summary><see cref="MeshOperations.QueryNodes"/> (REST <c>/query</c>) follows the same rule.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData("limit:2", null, 2)]
    [InlineData("", 3, 3)]
    [InlineData("limit:2", 4, 2)]
    [InlineData("limit:4", 2, 2)]
    [InlineData("limit:abc", 3, 3)]
    [InlineData("limit:0", 3, 3)]
    [InlineData("limit:-3", 3, 3)]
    [InlineData("limit:all", 3, 3)]
    [InlineData("limit:200", null, Matches)]
    public async Task QueryNodes_AppliesTheSmallerLimit(string queryLimit, int? parameter, int applied)
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        var query = $"namespace:{Folder} nodeType:Markdown {queryLimit}".Trim();
        var operations = new MeshOperations(Mesh);

        var envelope = await Answer(parameter is { } limit
            ? operations.QueryNodes(query, limit)
            : operations.QueryNodes(query), ct);

        envelope.GetProperty("results").GetArrayLength().Should().Be(applied);
        envelope.GetProperty("count").GetInt32().Should().Be(applied);
    }
}
