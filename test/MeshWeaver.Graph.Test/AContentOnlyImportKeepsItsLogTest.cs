using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text;
using System.Threading.Tasks;
using MeshWeaver.ContentCollections;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// An import that changed nothing but a content file did change something, so its attempt is kept; a
/// push that ships the same files again leaves no attempt (MeshWeaver#9588). The mirror writes every
/// file on every run, so the number written cannot tell the two apart; the recorded fingerprint does.
/// </summary>
public class AContentOnlyImportKeepsItsLogTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string FilesNodeType = "ContentOnlyProbe";

    private readonly string contentRoot = Path.Combine(
        AppContext.BaseDirectory, "Files", "ContentOnly", Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        Directory.CreateDirectory(contentRoot);
        return base.ConfigureMesh(builder).AddMeshNodes(new MeshNode(FilesNodeType)
        {
            Name = "Content only probe",
            HubConfiguration = config => config.AddFileSystemContentCollection(
                ContentCollectionsExtensions.DefaultCollectionName, _ => contentRoot)
        });
    }

    private sealed class RepoSource(string partition, string text) : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;
        public MeshNode PartitionRoot { get; } =
            new(partition) { Name = partition, NodeType = "Space", State = MeshNodeState.Active };
        public IReadOnlyList<MeshNode> EnumerateSourceNodes() =>
            [new("Files", partition) { Name = "Files", NodeType = FilesNodeType, State = MeshNodeState.Active }];
        public IReadOnlyList<StaticContentSync> EnumerateInlineContentSyncs() =>
            [new($"{partition}/Files", [new InlineContentFile("a.txt", Encoding.UTF8.GetBytes(text))])];
    }

    /// <summary>One push whose diff names no node: the shape a content-only commit has.</summary>
    private async Task<StaticRepoImportResult> Push(string partition, string text)
    {
        var result = await StaticRepoImporter
            .ImportSource(Mesh, new RepoSource(partition, text), null, null, new HashSet<string>())
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        result.Outcome.Should().Be("Imported");
        result.WriteRequests.Should().Be(0, "no node changed in this push");
        return result;
    }

    /// <summary>The attempts in the store itself, so an index that trails cannot hide one.</summary>
    private async Task<int> Attempts(string partition)
    {
        var (paths, _) = await Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>()
            .ListChildPaths($"{partition}/_Activity").FirstAsync()
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return paths.Count(p => p[(p.LastIndexOf('/') + 1)..] is var id
                                && id.StartsWith("import-", StringComparison.Ordinal) && id.Count(c => c == '-') >= 3);
    }

    [Fact(Timeout = 300_000)]
    public async Task APushThatChangedOnlyAFile_KeepsItsAttempt_AndTheSamePushAgainDoesNot()
    {
        var partition = $"Co{Guid.NewGuid().ToString("N")[..8]}";
        await StaticRepoImporter.ImportSource(Mesh, new RepoSource(partition, "one"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        var baseline = await Attempts(partition);
        baseline.Should().Be(1, "the first import wrote the nodes");

        (await Push(partition, "two")).ContentFilesChanged.Should().BeTrue();
        (await File.ReadAllTextAsync(Path.Combine(contentRoot, "a.txt"), TestContext.Current.CancellationToken))
            .Should().Be("two");
        (await Attempts(partition)).Should().Be(baseline + 1, "the push replaced a file, so its log is kept");

        for (var i = 0; i < 2; i++)
            (await Push(partition, "two")).ContentFilesChanged.Should().BeFalse("the source ships the same bytes");
        (await Attempts(partition)).Should().Be(baseline + 1, "two pushes that changed nothing leave no attempt");
    }
}
