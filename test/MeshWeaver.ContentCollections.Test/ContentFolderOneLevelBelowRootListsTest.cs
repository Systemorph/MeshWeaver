using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.ContentCollections.Test;

/// <summary>
/// #9535: a read of <c>content/{folder}</c> — a folder ONE level below the default collection's root —
/// answered <c>File '{folder}' not found in collection 'content'</c>, while <c>content/{folder}/{sub}</c>
/// listed normally. The single-segment branch of <c>HandleContentPath</c> tried a file, then a NAMED
/// collection of that name, and never a folder of the default collection; agents concluded an existing
/// folder was absent. The wire under test is the one MCP <c>get @{node}/content/{folder}</c> uses:
/// <see cref="GetDataRequest"/> with a <see cref="UnifiedReference"/>.
/// </summary>
public class ContentFolderOneLevelBelowRootListsTest : HubTestBase
{
    private readonly string _contentBasePath = Path.Combine(
        AppContext.BaseDirectory, "Files", "ContentFolderOneLevel", Guid.NewGuid().ToString("N"));

    public ContentFolderOneLevelBelowRootListsTest(ITestOutputHelper output) : base(output)
    {
        Directory.CreateDirectory(Path.Combine(_contentBasePath, "reports", "2024"));
        File.WriteAllText(Path.Combine(_contentBasePath, "reports", "overview.md"), "# Overview");
        File.WriteAllText(Path.Combine(_contentBasePath, "reports", "2024", "summary.md"), "# Summary");
        File.WriteAllText(Path.Combine(_contentBasePath, "readme.md"), "# Readme");
    }

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .AddContentCollection(_ => new ContentCollectionConfig
            {
                Name = "content",
                SourceType = "FileSystem",
                BasePath = _contentBasePath,
                Settings = new Dictionary<string, string> { ["BasePath"] = _contentBasePath }
            });

    private Task<GetDataResponse> Read(string unifiedPath, System.Threading.CancellationToken ct)
        => GetClient()
            .Observe(new GetDataRequest(new UnifiedReference(unifiedPath)), o => o.WithTarget(CreateHostAddress()))
            .Select(d => (GetDataResponse)d.Message)
            .Take(1)
            .Timeout(TestTimeouts.Convergence)
            .FirstAsync()
            .Await(ct);

    private static string[] Names(GetDataResponse response)
        => (response.Data as IEnumerable<CollectionItemInfo>)?.Select(i => i.Name).ToArray() ?? [];

    [Theory(Timeout = 60_000)]
    [InlineData("content/reports")]
    [InlineData("content/reports/")]
    [InlineData("content:reports")]
    public async Task AFolderOneLevelBelowTheRoot_IsListed(string path)
    {
        var response = await Read(path, TestContext.Current.CancellationToken);
        Output.WriteLine($"{path}: error={response.Error} items={string.Join(", ", Names(response))}");

        response.Error.Should().BeNull("an existing folder one level below the root must list, not answer 'not found'");
        string.Join(",", Names(response).Order()).Should().Be("2024,overview.md");
    }

    /// <summary>
    /// 🛡️ Review of #9645: a "." or ".." segment never reaches the store. On a FileSystem source the
    /// folder arm would otherwise list the PARENT of the content root for <c>content/..</c>.
    /// </summary>
    [Theory(Timeout = 60_000)]
    [InlineData("content/..")]
    [InlineData("content/.")]
    [InlineData("content/reports/..")]
    [InlineData("content/reports/../..")]
    [InlineData("content/../readme.md")]
    [InlineData("content/reports\\..\\..")]
    [InlineData("content/%2e%2e")]
    [InlineData("content/reports/%2E%2E/%2e%2e")]
    public async Task ADotSegment_AnswersNotFound_NeverListsOutsideTheRoot(string path)
    {
        var response = await Read(path, TestContext.Current.CancellationToken);
        Output.WriteLine($"{path}: error={response.Error} items={string.Join(", ", Names(response))}");
        response.Error.Should().Contain("not found in collection 'content'");
        Names(response).Should().BeEmpty("nothing outside (or beside) the content root is listed");
    }

    [Fact(Timeout = 60_000)]
    public async Task TheNeighbours_StillResolveAsBefore()
    {
        var ct = TestContext.Current.CancellationToken;
        // Positive controls: a root file still reads as a file, a nested folder still lists.
        var file = await Read("content/readme.md", ct);
        file.Error.Should().BeNull();
        file.Data!.ToString().Should().Contain("# Readme");

        var nested = await Read("content/reports/2024", ct);
        nested.Error.Should().BeNull();
        string.Join(",", Names(nested)).Should().Be("summary.md");

        // Negative control: a name that is neither a file, a collection nor a folder still answers
        // "not found" — the new folder arm never turns an absence into an empty listing.
        var absent = await Read("content/nosuchfolder", ct);
        absent.Error.Should().Contain("not found in collection 'content'");
    }
}
