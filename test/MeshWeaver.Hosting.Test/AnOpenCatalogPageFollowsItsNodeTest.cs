using System;
using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#10216: a catalog page that is already open follows its node. When somebody points the
/// node at another git ref or another repository, the page shows that source's packages, and the
/// source it showed before no longer writes into it.
///
/// <para>The page is the real <c>PluginCatalog</c> node's, over real git repositories in a temporary
/// folder. Every other catalog test hands the page a fixture source and never edits the node.</para>
/// </summary>
public class AnOpenCatalogPageFollowsItsNodeTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Category = "Fixtures";
    private const string PackageId = "Shelved";
    private const string CatalogPath = $"{TestPartition}/ShelfCatalog";

    private readonly string root = Path.Combine(Path.GetTempPath(), "mw-10216-" + Guid.NewGuid().ToString("N")[..8]);

    private string First => Path.Combine(root, "first");
    private string Second => Path.Combine(root, "second");

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services
                .AddSingleton(new PluginCatalogOptions { InstallPreInstalledPackages = false }));

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (!Directory.Exists(root))
            return;
        // git marks its object files read-only.
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }

    /// <summary>The ref changes, then the repository; the open page shows each in turn. A package
    /// installed afterwards makes every live listing join again: only the current source answers.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheOpenPageShowsTheSourceTheNodeNowNames()
    {
        await Git(First, "init", "-q", "-b", "main");
        await Commit(First, "First, old", "1.0.0");
        await Git(First, "tag", "old");
        await Commit(First, "First, new", "2.0.0");
        await Git(Second, "init", "-q", "-b", "main");
        await Commit(Second, "Second", "3.0.0");

        await NodeFactory.CreateNode(MeshNode.FromPath(CatalogPath) with
        {
            Name = "Shelf",
            NodeType = PluginCatalogConfigurationExtensions.CatalogNodeType,
            State = MeshNodeState.Active,
            Content = new PluginCatalogContent { SourceRepoPath = First, SourceRef = "old", Format = "package-json" },
        }).Should().Within(TestTimeouts.Convergence).Emit("the catalog node is created",
            cancellationToken: TestContext.Current.CancellationToken);

        var page = GetClient().GetWorkspace().GetRemoteStream<JsonElement, LayoutAreaReference>(
            new Address(CatalogPath),
            new LayoutAreaReference(CatalogLayoutAreas.CatalogArea)
            {
                Id = $"{CatalogLayoutAreas.CatalogArea}?{CatalogLayoutAreas.CategoryParam}={Category}",
            });
        // What the open page shows, with every name it has shown so far, oldest first.
        var shown = page.GetDataStream<JsonElement>(
                new JsonPointerReference(LayoutAreaReference.GetDataPointer(CatalogLayoutAreas.CardsDataId)))
            .Where(cards => cards.ValueKind == JsonValueKind.Array && cards.GetArrayLength() > 0)
            .Scan(new Shown([], null), (before, cards) => new Shown(
                before.Names.Count > 0 && before.Names[^1] == Text(cards[0], "name")
                    ? before.Names : before.Names.Add(Text(cards[0], "name")),
                Text(cards[0], "status")))
            .Replay(1);
        using var open = shown.Connect();

        await Shows(shown, "First, old");
        await Repoint(content => content with { SourceRef = "main" });
        await Shows(shown, "First, new");
        await Repoint(content => content with { SourceRepoPath = Second });
        await Shows(shown, "Second");

        await PackageInstaller.Install(Mesh, new PackageManifest
        {
            Id = PackageId, Name = "Installed", Version = "3.0.0", Category = Category,
            Kind = PackageKind.Content, TargetPartition = PackageId, SourceFolder = PackageId,
        }, [new PackageFile($"{PackageId}/Doc.md", "# Shelved")], "main").Should().Within(TestTimeouts.Convergence)
            .Emit("the package is installed", cancellationToken: TestContext.Current.CancellationToken);
        var last = await shown.Should().Within(TestTimeouts.Convergence).Match(
            page => page.Status is { Length: > 0 }, "the open page joins the install record",
            TestContext.Current.CancellationToken);

        last.Names.Should().Equal(["First, old", "First, new", "Second"],
            "a source the node no longer names writes nothing into the page");
    }

    private sealed record Shown(ImmutableList<string?> Names, string? Status);

    private static async Task Shows(IObservable<Shown> shown, string name)
        => await shown.Should().Within(TestTimeouts.Convergence).Match(
            page => page.Names[^1] == name, $"the open page shows '{name}'", TestContext.Current.CancellationToken);

    private async Task Repoint(Func<PluginCatalogContent, PluginCatalogContent> change)
        => await Mesh.GetMeshNodeStream(CatalogPath).Update(node => node with
        {
            Content = change(node.ContentAs<PluginCatalogContent>(Mesh.JsonSerializerOptions)
                ?? throw new InvalidOperationException($"{CatalogPath} holds no catalog content")),
        }).Should().Within(TestTimeouts.Convergence).Emit("the node is pointed elsewhere",
            cancellationToken: TestContext.Current.CancellationToken);

    private async Task Commit(string repo, string name, string version)
    {
        var folder = Directory.CreateDirectory(Path.Combine(repo, PackageId)).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "package.json"),
            JsonSerializer.Serialize(new { id = PackageId, name, version, category = Category, targetPartition = PackageId }),
            TestContext.Current.CancellationToken);
        await Git(repo, "add", "-A");
        await Git(repo, "-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", name);
    }

    private async Task Git(string repo, params string[] args)
    {
        Directory.CreateDirectory(repo);
        var result = await new GitCli(Mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>()).Run(repo, args)
            .Should().Within(TestTimeouts.Convergence).Emit($"git {string.Join(' ', args)}",
                cancellationToken: TestContext.Current.CancellationToken);
        result.ExitCode.Should().Be(0, result.StdErr);
    }

    private static string? Text(JsonElement e, string property)
        => e.TryGetProperty(property, out var v) ? v.GetString() : null;
}
