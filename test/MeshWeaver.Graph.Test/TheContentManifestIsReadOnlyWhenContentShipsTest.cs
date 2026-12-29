using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.ContentCollections;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The importer reads a partition's content manifest only for a source that ships content files
/// (issue #10279). The manifest is written only by such a source, so for every other one the read
/// asked for a node that does not exist, on every import, and the router logged the refusal.
///
/// <para>The manifest names the files the source owned at the last import, which is what the content
/// mirror may prune. The second test pins that skipping the read loses none of that.</para>
/// </summary>
public class TheContentManifestIsReadOnlyWhenContentShipsTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string FilesNodeType = "ContentManifestProbe";

    private readonly string contentRoot = Path.Combine(
        AppContext.BaseDirectory, "Files", "ContentManifest", Guid.NewGuid().ToString("N"));

    private readonly WarningRecorder warnings = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        Directory.CreateDirectory(contentRoot);
        return base.ConfigureMesh(builder)
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(warnings))
            .AddMeshNodes(new MeshNode(FilesNodeType)
            {
                Name = "Content manifest probe",
                HubConfiguration = config => config.AddFileSystemContentCollection(
                    ContentCollectionsExtensions.DefaultCollectionName, _ => contentRoot)
            });
    }

    private sealed class RepoSource(string partition, string title, params InlineContentFile[] files)
        : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;

        public MeshNode PartitionRoot { get; } =
            new(partition) { Name = partition, NodeType = "Space", State = MeshNodeState.Active };

        // The title differs per import, so no import matches the previous one's fingerprint.
        public IReadOnlyList<MeshNode> EnumerateSourceNodes() =>
            [new("Files", partition) { Name = title, NodeType = FilesNodeType, State = MeshNodeState.Active }];

        public IReadOnlyList<StaticContentSync> EnumerateInlineContentSyncs() =>
            files.Length == 0 ? [] : [new StaticContentSync($"{partition}/Files", files)];
    }

    private static InlineContentFile FileNamed(string name) => new(name, "bytes"u8.ToArray());

    private static string ManifestPath(string partition) => $"{partition}/_Activity/content-manifest";

    private async Task Import(IStaticRepoSource source)
    {
        var result = await StaticRepoImporter.ImportSource(Mesh, source)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        result.Outcome.Should().Be("Imported");
    }

    private string[] StoredFiles() =>
        [.. Directory.GetFiles(contentRoot).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private IEnumerable<string> RefusedReadsOf(string path) =>
        warnings.Messages.Where(m => m.Contains($"No node found at '{path}'", StringComparison.Ordinal));

    /// <summary>
    /// A source that never shipped files: its manifest is not asked for. The control is a source that
    /// ships its first file: its manifest does not exist yet either, it IS asked for, and the
    /// recorder sees the refusal.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task ASourceThatNeverShippedFiles_IsNotAskedForItsManifest()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (without, with) = ($"Cm{suffix}", $"Cn{suffix}");

        await Import(new RepoSource(without, "first"));
        await Import(new RepoSource(without, "second"));
        await Import(new RepoSource(with, "first", FileNamed("a.txt")));

        RefusedReadsOf(ManifestPath(with)).Should().NotBeEmpty(
            "the control: a read of an absent manifest must be visible to this test");
        RefusedReadsOf(ManifestPath(without)).Should().BeEmpty(
            "nothing ever wrote this manifest and nothing would use it");
    }

    /// <summary>
    /// A source that shipped files and now ships none keeps its files (the mirror does not run for an
    /// empty set) AND its manifest. When it ships files again, the manifest still names the ones it no
    /// longer carries: those are pruned, and a file a user uploaded stays.
    /// </summary>
    [Fact(Timeout = 300_000)]
    public async Task ASourceThatHadFilesAndNowHasNone_StillPrunesThemWhenItShipsFilesAgain()
    {
        var partition = $"Cm{Guid.NewGuid().ToString("N")[..8]}";

        await Import(new RepoSource(partition, "first", FileNamed("kept.txt"), FileNamed("retired.txt")));
        await File.WriteAllTextAsync(
            Path.Combine(contentRoot, "upload.txt"), "user", TestContext.Current.CancellationToken);

        await Import(new RepoSource(partition, "second"));

        StoredFiles().Should().Equal("kept.txt", "retired.txt", "upload.txt");
        var manifest = await Mesh.GetMeshNode(ManifestPath(partition), TestTimeouts.Convergence)
            .FirstAsync().Await(TestContext.Current.CancellationToken);
        manifest.Should().NotBeNull("the record of what the source owned must outlive an import without files");

        await Import(new RepoSource(partition, "third", FileNamed("kept.txt")));

        StoredFiles().Should().Equal(["kept.txt", "upload.txt"],
            "the retired file was the source's own; the upload never was");
    }

    /// <summary>Records warning texts, per test instance.</summary>
    private sealed class WarningRecorder : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> messages = new();

        public IReadOnlyList<string> Messages => [.. messages];

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose() { }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => Disposable.Empty;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                messages.Enqueue(formatter(state, exception));
        }
    }
}
