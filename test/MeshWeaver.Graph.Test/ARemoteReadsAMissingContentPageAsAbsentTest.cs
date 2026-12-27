using System;
using System.IO;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.AI;
using MeshWeaver.ContentCollections;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence.Http;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The instance sync asks a remote with <c>get</c> whether a page exists. For a path below <c>content/</c>
/// the tool names the missing file instead of saying "Not found:", and <see cref="McpRemoteMeshClient"/>
/// has to recognise that wording (MeshWeaver.Plugins#6902). This reads the REAL answer, so a reworded
/// message fails here and not on a running sync.
/// </summary>
public class ARemoteReadsAMissingContentPageAsAbsentTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string NodeType = "ContentGetProbe";
    private const string Target = "ContentGetTarget";

    private readonly string _contentRoot = Path.Combine(
        AppContext.BaseDirectory, "Files", "ContentGet", Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        Directory.CreateDirectory(_contentRoot);
        return base.ConfigureMesh(builder)
            .AddMeshNodes(
                new MeshNode(NodeType)
                {
                    Name = "Content Get Probe",
                    HubConfiguration = config => config
                        .AddContentCollection(_ => new ContentCollectionConfig
                        {
                            Name = ContentCollectionsExtensions.DefaultCollectionName,
                            SourceType = "FileSystem",
                            BasePath = _contentRoot,
                            IsEditable = true,
                            ExposeInChildren = true,
                        }),
                },
                new MeshNode(Target) { Name = "Content Get Target", NodeType = NodeType });
    }

    private Task<string> Get(string path, CancellationToken ct) =>
        new MeshOperations(Mesh).Get(path).Take(1).Await(ct);

    [Theory(Timeout = 120_000)]
    [InlineData("content/Deck-2026.pdf")]
    [InlineData("content/Deck-2026.md")]
    [InlineData("content/Deck-2026")]
    [InlineData("content/Deck.png")]
    [InlineData("content/_Documents/deck-pdf")]
    [InlineData("content/folder/sub/Deck.pdf")]
    [InlineData("Page")]
    public async Task AMissingPage_IsReadAsAbsent(string path)
    {
        var answer = await Get($"{Target}/{path}", TestContext.Current.CancellationToken);
        Output.WriteLine(answer);

        McpRemoteMeshClient.StatesAbsence(answer).Should().BeTrue("the tool answered: " + answer);
    }

    [Fact(Timeout = 120_000)]
    public async Task TheControl_AFileThatIsThere_IsNotAbsent()
    {
        Directory.CreateDirectory(_contentRoot);
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "there.md"), "text", TestContext.Current.CancellationToken);

        McpRemoteMeshClient.StatesAbsence(await Get($"{Target}/content/there.md", TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact(Timeout = 120_000)]
    public async Task TheControl_AnExistingPage_IsNotAbsent() =>
        McpRemoteMeshClient.StatesAbsence(await Get(Target, TestContext.Current.CancellationToken)).Should().BeFalse();
}
