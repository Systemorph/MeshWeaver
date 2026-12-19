using System;
using System.IO;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.AI;
using MeshWeaver.ContentCollections;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>Delete on a content FILE deletes the file.</b> <see cref="MeshOperations.Delete"/> deleted
/// only NODES, and a file of a node's content collection (<c>{node}/{collection}/{file}</c>) is not
/// one — so it answered <i>"Nothing to delete … it was already absent"</i> while the file stayed.
/// An agent cleaning up duplicate files believed it had removed them and left them all behind
/// (MeshWeaver#9394). <see cref="DeleteContentRequest"/> existed but had no handler.
///
/// <para>The control is a path where there is nothing — it must still read "already absent", so the
/// fallback cannot turn a mistyped path into a claimed deletion.</para>
/// </summary>
public class DeletingAContentFileDeletesItTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string NodeType = "ContentDeleteProbe";
    private const string Target = "ContentDeleteTarget";

    private readonly string _contentRoot = Path.Combine(
        AppContext.BaseDirectory, "Files", "ContentDelete", Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        Directory.CreateDirectory(_contentRoot);
        return base.ConfigureMesh(builder)
            .AddMeshNodes(
                new MeshNode(NodeType)
                {
                    Name = "Content Delete Probe",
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
                new MeshNode(Target) { Name = "Content Delete Target", NodeType = NodeType });
    }

    private Task<string> Delete(string path, CancellationToken cancellationToken)
        => new MeshOperations(GetClient()).Delete($"[\"{path}\"]")
            .Catch<string, Exception>(ex => Observable.Return($"FAULT {ex.GetType().Name}: {ex.Message}"))
            .Take(1)
            .Await(cancellationToken);

    [Fact(Timeout = 120_000)]
    public async Task DeletingAnExistingContentFile_RemovesIt_AndSaysSo()
    {
        var folder = Path.Combine(_contentRoot, "screens", "copy");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "shot.md");
        await File.WriteAllTextAsync(file, "duplicate", TestContext.Current.CancellationToken);

        var answer = await Delete($"{Target}/content/screens/copy/shot.md", TestContext.Current.CancellationToken);
        Output.WriteLine(answer);

        answer.Should().Contain("Deleted content: ",
            "the path names a file that is there; 'already absent' is the defect under test");
        File.Exists(file).Should().BeFalse("the delete has to remove the file, not only answer");
    }

    [Fact(Timeout = 120_000)]
    public async Task DeletingAContentFolder_RemovesItAndEverythingUnderIt()
    {
        var folder = Path.Combine(_contentRoot, "screens", "copy_2");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "a.md"), "a", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder, "b.md"), "b", TestContext.Current.CancellationToken);

        var answer = await Delete($"{Target}/content/screens/copy_2", TestContext.Current.CancellationToken);
        Output.WriteLine(answer);

        answer.Should().Contain("Deleted content: ");
        Directory.Exists(folder).Should().BeFalse();
    }

    [Fact(Timeout = 120_000)]
    public async Task TheControl_APathWithNothingThere_IsStillReportedAbsent()
    {
        var answer = await Delete($"{Target}/content/screens/never-there.md", TestContext.Current.CancellationToken);
        Output.WriteLine(answer);

        answer.Should().Contain("already absent",
            "the fallback must not turn a path with nothing behind it into a claimed deletion");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("content", false)]
    [InlineData("content/", false)]
    [InlineData("content/a.png", true)]
    [InlineData("content/dir/a.png", true)]
    public void ContentDeleteTarget_NeedsACollectionAndAPath(string? remainder, bool expected)
        => (MeshOperations.ContentDeleteTarget(remainder) is not null).Should().Be(expected);
}
