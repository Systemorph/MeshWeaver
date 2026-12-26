using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.ContentCollections.Test;

/// <summary>
/// MeshWeaver#10064: the folder listing of an embedded collection cut each resource path at its first DOT, so every file
/// showed up as a folder of the same name (<c>icon</c> beside <c>icon.svg</c>) that answered "not found", and a folder two levels
/// down was never listed. Folders and files must follow ONE path rule: what <c>GetFolders</c> names, <c>GetFiles</c> or a
/// further <c>GetFolders</c> finds something in.
/// </summary>
public class EmbeddedResourceFolderListingTest
{
    private const string Base = "Probe.Content";

    /// <summary>An assembly that holds exactly the named embedded resources.</summary>
    private sealed class ResourceAssembly(params string[] names) : Assembly
    {
        public override string[] GetManifestResourceNames() => names;
        public override Stream? GetManifestResourceStream(string name) => names.Contains(name) ? new MemoryStream([1]) : null;
    }

    private static EmbeddedResourceStreamProvider Provider(params string[] files) =>
        new(new ResourceAssembly([.. files.Select(f => $"{Base}.{f}"), "Probe.Other.Elsewhere.icon.svg"]), Base);

    private static async Task<string[]> Folders(EmbeddedResourceStreamProvider provider, string path) =>
        (await provider.GetFolders(path, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken))
        .Select(f => f.Name).Order(StringComparer.Ordinal).ToArray();

    private static async Task<string[]> Files(EmbeddedResourceStreamProvider provider, string path) =>
        (await provider.GetFiles(path, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken))
        .Select(f => f.Name).Order(StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    public async Task AFile_IsNotListedAsAFolder(string root)
    {
        var provider = Provider("icon.svg", "platform-overview.svg", "UserInterface.icon.svg");
        (await Folders(provider, root)).Should().Equal("UserInterface");
        (await Files(provider, root)).Should().Equal("icon.svg", "platform-overview.svg");
    }

    [Fact]
    public async Task ARealFolder_BesideAFileOfTheSameName_IsListedOnce()
    {
        var provider = Provider("icon.svg", "icon.large.svg", "icon.small.svg");
        (await Folders(provider, "")).Should().Equal("icon");
        (await Files(provider, "")).Should().Equal("icon.svg");
        (await Files(provider, "icon")).Should().Equal("large.svg", "small.svg");
        (await Folders(provider, "icon")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Guide")]
    [InlineData("/Guide")]
    [InlineData("Guide/")]
    public async Task ANestedFolder_ListsOnlyItsDirectSubFolders(string path)
    {
        var provider = Provider("Guide.intro.md", "Guide.Deep.logo.svg", "Guide.Deep.Deeper.logo.svg", "Guidelines.Other.logo.svg");
        (await Folders(provider, "")).Should().Equal("Guide", "Guidelines");
        (await Folders(provider, path)).Should().Equal("Deep");
        (await Folders(provider, "Guide/Deep")).Should().Equal("Deeper");
        (await Folders(provider, "Guide/Deep/Deeper")).Should().BeEmpty();
    }

    /// <summary>
    /// A dot inside a file name cannot be told from a folder separator: the build writes both as a dot in the resource name. Files and
    /// folders must then at least agree — the same reading in both, and every listed folder, followed by its own path, opens.
    /// </summary>
    [Fact]
    public async Task ANameWithDots_IsReadTheSameWayByFoldersAndFiles_AndEveryListedFolderOpens()
    {
        var provider = Provider("release.v2.notes.md", "icon.svg", "Guide.Deep.logo.svg");
        (await Folders(provider, "")).Should().Equal("Guide", "release");
        (await Files(provider, "release/v2")).Should().Equal("notes.md");

        var open = new[] { "" }.ToList();
        for (var i = 0; i < open.Count; i++)
        {
            var folders = await provider.GetFolders(open[i], TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
            var files = await Files(provider, open[i]);
            (folders.Count + files.Length).Should().BeGreaterThan(0, $"the listed folder '{open[i]}' must hold something");
            open.AddRange(folders.Select(f => f.Path));
        }
        open.Count.Should().Be(5, "the root, Guide, Guide/Deep, release and release/v2");
    }
}
