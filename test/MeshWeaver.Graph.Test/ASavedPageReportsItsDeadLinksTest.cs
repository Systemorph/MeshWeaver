using System;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.AI;
using MeshWeaver.ContentCollections;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// A Markdown page saved with a link that leads nowhere is saved, and the answer names the link
/// (Systemorph/MeshWeaver.Plugins#7134: an agent wrote three document links composed from a convention plus a
/// node id; every save answered plainly, and the reader found out by clicking).
/// </summary>
public class ASavedPageReportsItsDeadLinksTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string ProbeType = "LinkCheckProbe";
    private const string Target = "LinkCheckTarget";
    private const string Report = "nowhere you can open";

    private readonly string _contentRoot = Path.Combine(
        AppContext.BaseDirectory, "Files", "LinkCheck", Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        Directory.CreateDirectory(Path.Combine(_contentRoot, "papers", "1.0"));
        File.WriteAllText(Path.Combine(_contentRoot, "papers", "Contract 1.pdf"), "stand-in bytes");
        return base.ConfigureMesh(builder)
            .AddMeshNodes(
                new MeshNode(ProbeType)
                {
                    Name = "Link Check Probe",
                    HubConfiguration = config => config
                        .AddDefaultLayoutAreas()
                        .AddContentCollection(_ => new ContentCollectionConfig
                        {
                            Name = ContentCollectionsExtensions.DefaultCollectionName,
                            SourceType = "FileSystem",
                            BasePath = _contentRoot,
                            IsEditable = true,
                        }),
                },
                new MeshNode(Target) { Name = "Link Check Target", NodeType = ProbeType });
    }

    private static Task<string> Run(IObservable<string> verb, CancellationToken ct)
        => verb.FirstAsync().Timeout(TimeSpan.FromSeconds(60)).Await(ct);

    private static string Page(string id, string markdown) => JsonSerializer.Serialize(new
    {
        id,
        @namespace = TestPartition,
        name = "Page",
        nodeType = MarkdownNodeType.NodeType,
        content = new { content = markdown },
    });

    private static string NewId() => "page" + Guid.NewGuid().ToString("N")[..8];

    [Fact(Timeout = 180_000)]
    public async Task Create_NamesEveryLinkThatLeadsNowhere_AndNoOther()
    {
        var ct = TestContext.Current.CancellationToken;
        var answer = await Run(new MeshOperations(Mesh).Create(Page(NewId(), $"""
            # Sources
            - [composed](@/{Target}/content/_Documents/papers-Contract.pdf)
            - [no such node](@/NoSuchSpace/Page)
            - [no such area](/{Target}/NoSuchThing)
            - [the file](@/{Target}/content/papers/Contract%201.pdf)
            - [its folder](/{Target}/content/papers)
            - [a folder with a dot](/{Target}/content/papers/1.0)
            - [the node](/{Target})
            - [an area](/{Target}/Settings)
            - [a portal page](/login)
            - [outside](https://example.com/content/x.pdf), [mail](mailto:a@example.com), [below](#sources)
            - `[code](@/NoSuchSpace/InCode)`
            """)), ct);

        Output.WriteLine(answer);
        answer.Should().StartWith("Created: ", "the page is saved; the links are reported, not refused");
        answer.Should().Contain($"3 links on this page lead {Report}");
        answer.Should().Contain($"/{Target}/content/_Documents/papers-Contract.pdf");
        answer.Should().Contain("/NoSuchSpace/Page");
        answer.Should().Contain($"/{Target}/NoSuchThing");
    }

    [Fact(Timeout = 180_000)]
    public async Task APageWhoseLinksAllLeadSomewhere_AnswersAsBefore()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = NewId();

        var answer = await Run(new MeshOperations(Mesh).Create(Page(id, $"[the node](@/{Target})")), ct);

        answer.Should().Be($"Created: {TestPartition}/{id}");
    }

    [Fact(Timeout = 180_000)]
    public async Task EditAndPatch_ReportOnlyTheLinksTheyAdd()
    {
        var ct = TestContext.Current.CancellationToken;
        var operations = new MeshOperations(Mesh);
        var id = NewId();
        var path = $"{TestPartition}/{id}";
        (await Run(operations.Create(Page(id, "alpha [old](@/NoSuchSpace/Old)")), ct)).Should().Contain(Report);

        var untouched = await Run(operations.EditContent(path, "alpha", "beta"), ct);
        untouched.Should().StartWith("Edited: ").And.NotContain(Report, "the edit added no link");

        var added = await Run(operations.EditContent(path, "beta", "beta [new](@/NoSuchSpace/New)"), ct);
        Output.WriteLine(added);
        added.Should().StartWith("Edited: ").And.Contain("/NoSuchSpace/New").And.NotContain("/NoSuchSpace/Old");

        var patched = await Run(operations.Patch(path, """{"content":{"content":"[third](@/NoSuchSpace/Third)"}}"""), ct);
        Output.WriteLine(patched);
        patched.Should().StartWith("Patched: ").And.Contain("/NoSuchSpace/Third");
    }

    [Theory]
    [InlineData("[a](../Sibling)", "Space/Sibling")]
    [InlineData("[a](Child#part)", "Space/Page/Child")]
    [InlineData("[a](@Space/Page/Child?x=1)", "Space/Page/Child")]
    [InlineData("[a][ref]\n\n[ref]: /Other/My%20File", "Other/My File")]
    [InlineData("![a](picture.png)", null)]
    [InlineData("[a](//host/x)", null)]
    [InlineData("[a](tel:123)", null)]
    [InlineData("```\n[a](/InFence)\n```", null)]
    public void LinksAreResolvedAsThePageRendersThem(string markdown, string? expected)
        => MeshOperations.MeshLinksOf(markdown, "Space/Page").Select(link => link.Target)
            .Should().Equal(expected is null ? [] : new[] { expected });
}

/// <summary>
/// The report never tells a writer that a node they may not read exists: a link to it reads exactly like a link
/// to nothing, in both spellings.
/// </summary>
public class ADeadLinkReportHidesUnreadableNodesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Space = "LinkSpace";
    private const string Closed = "LinkClosed";
    private const string Writer = "link-writer";
    private const string SpaceType = "LinkSpaceType";

    private readonly string _contentRoot = Path.Combine(
        AppContext.BaseDirectory, "Files", "LinkCheckHidden", Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        Directory.CreateDirectory(Path.Combine(_contentRoot, "Secret"));
        Directory.CreateDirectory(Path.Combine(_contentRoot, "Open"));
        return ConfigureMeshBase(builder)
            .AddMeshNodes(
                new MeshNode(SpaceType)
                {
                    Name = "Link Space",
                    HubConfiguration = config => config.AddContentCollection(_ => new ContentCollectionConfig
                    {
                        Name = ContentCollectionsExtensions.DefaultCollectionName,
                        SourceType = "FileSystem",
                        BasePath = _contentRoot,
                    }),
                },
                new MeshNode(Space) { Name = Space, NodeType = SpaceType },
                new MeshNode("Open", Space) { Name = "Open", NodeType = MarkdownNodeType.NodeType },
                new MeshNode("Secret", Space) { Name = "Secret", NodeType = MarkdownNodeType.NodeType },
                new MeshNode(Closed) { Name = Closed, NodeType = MarkdownNodeType.NodeType },
                AssignmentNodeFactory.Policy($"{Space}/Secret", new PartitionAccessPolicy { BreaksInheritance = true }),
                AssignmentNodeFactory.UserRole(Writer, Role.Editor.Id, Space));
    }

    [Theory(Timeout = 180_000)]
    [InlineData($"@/{Space}/Secret", $"@/{Space}/Missing", true)]
    [InlineData($"/{Space}/Secret", $"/{Space}/Missing", true)]
    [InlineData($"/{Space}/content/Secret", $"/{Space}/content/Missing", true)]
    [InlineData($"@/{Closed}", "@/LinkMissing", true)]
    [InlineData($"/{Closed}", "/LinkMissing", false)]
    public async Task AHiddenNode_ReadsLikeNoNode(string hidden, string missing, bool reported)
    {
        var ct = TestContext.Current.CancellationToken;
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var page = JsonSerializer.Serialize(new
        {
            id = "page" + Guid.NewGuid().ToString("N")[..8],
            @namespace = Space,
            name = "Page",
            nodeType = MarkdownNodeType.NodeType,
            content = new { content = $"[one]({hidden}) [two]({missing}) [ok](/{Space}) [folder](/{Space}/content/Open)" },
        });

        string answer;
        using (access.SwitchAccessContext(new AccessContext { ObjectId = Writer, Name = Writer }))
            answer = await new MeshOperations(Mesh).Create(page).FirstAsync().Timeout(TimeSpan.FromSeconds(60)).Await(ct);

        Output.WriteLine(answer);
        answer.Should().StartWith("Created: ");
        answer.Should().NotContain("content/Open", "a folder the writer may read leads somewhere");
        answer.Contains($"- {hidden} ", StringComparison.Ordinal).Should().Be(reported);
        answer.Contains($"- {missing} ", StringComparison.Ordinal).Should().Be(reported);
    }
}
