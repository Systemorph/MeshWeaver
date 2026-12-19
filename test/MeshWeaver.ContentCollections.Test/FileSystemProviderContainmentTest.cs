using System.Text;
using Xunit;

namespace MeshWeaver.ContentCollections.Test;

/// <summary>
/// Pins that <see cref="FileSystemStreamProvider"/> contains every path it is handed inside its
/// content root — the guard is the provider's own, so no caller (read or write) depends on an
/// entry point having refused dot segments first. Each test plants a file or folder in the
/// root's PARENT (a sibling of the collection) and proves the provider neither reaches nor
/// writes it, while ordinary in-root paths (including dot segments that stay inside) still work.
/// </summary>
public class FileSystemProviderContainmentTest : IDisposable
{
    private readonly string parent;
    private readonly string root;
    private readonly FileSystemStreamProvider provider;

    public FileSystemProviderContainmentTest()
    {
        parent = Path.Combine(AppContext.BaseDirectory, "Files", "Containment", Guid.NewGuid().ToString("N"));
        root = Path.Combine(parent, "collection");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "sub", "inside.md"), "inside");
        Directory.CreateDirectory(Path.Combine(parent, "outside-dir"));
        File.WriteAllText(Path.Combine(parent, "outside.md"), "outside");
        provider = new FileSystemStreamProvider(root);
    }

    public void Dispose()
    {
        try { Directory.Delete(parent, recursive: true); } catch (IOException) { }
    }

    private static async Task Refused(Func<Task> act, string because = "")
        => await act.Should().ThrowAsync<UnauthorizedAccessException>(because);

    private static readonly string[] Escapes = ["..", "/..", "../", "sub/../..", "/sub/../../"];

    [Fact]
    public async Task GetFolders_RefusesAPathAboveTheRoot()
    {
        foreach (var escape in Escapes)
        {
            await Refused(async () => await provider.GetFolders(escape).ToListAsync(), $"'{escape}' leaves the root");
        }
    }

    [Fact]
    public async Task GetFiles_RefusesAPathAboveTheRoot()
    {
        foreach (var escape in Escapes)
        {
            await Refused(async () => await provider.GetFiles(escape).ToListAsync(), $"'{escape}' leaves the root");
        }
    }

    [Fact]
    public async Task Reads_RefuseAFileAboveTheRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        await Refused(() => provider.GetStreamAsync("../outside.md", ct));
        await Refused(() => provider.GetStreamWithMetadataAsync("/sub/../../outside.md", ct));
    }

    [Fact]
    public async Task Writes_NeverLandAboveTheRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        await Refused(() => provider.SaveFileAsync("/..", "planted.md", new MemoryStream("x"u8.ToArray()), ct));
        await Refused(() => provider.SaveFileAsync("/sub", "../../planted2.md", new MemoryStream("x"u8.ToArray()), ct));
        await Refused(() => provider.WriteStreamAsync("../planted3.md", new MemoryStream("x"u8.ToArray()), ct));
        await Refused(() => provider.WriteStreamAsync(Path.Combine(parent, "planted4.md"), new MemoryStream("x"u8.ToArray()), ct), "a rooted reference outside the root is refused");
        await Refused(() => provider.CreateFolderAsync("../planted-dir"));

        Directory.GetFileSystemEntries(parent).Select(e => Path.GetFileName(e)).Order(StringComparer.Ordinal)
            .Should().Equal(["collection", "outside-dir", "outside.md"], "nothing was written beside the collection");
    }

    [Fact]
    public async Task Deletes_NeverReachAboveTheRoot()
    {
        await Refused(() => provider.DeleteFileAsync("../outside.md"));
        await Refused(() => provider.DeleteFolderAsync("../outside-dir"));
        File.Exists(Path.Combine(parent, "outside.md")).Should().BeTrue();
        Directory.Exists(Path.Combine(parent, "outside-dir")).Should().BeTrue();
    }

    [Fact]
    public async Task InRootPaths_StillWork_IncludingDotSegmentsThatStayInside()
    {
        var ct = TestContext.Current.CancellationToken;
        (await provider.GetFolders("/").ToListAsync(ct)).Select(f => f.Name).Should().Equal("sub");
        (await provider.GetFiles("sub/../sub").ToListAsync(ct)).Select(f => f.Name).Should().Equal("inside.md");

        using (var s = await provider.GetStreamAsync("/sub/./inside.md", ct))
        {
            s.Should().NotBeNull();
            using var reader = new StreamReader(s!, Encoding.UTF8);
            (await reader.ReadToEndAsync(ct)).Should().Be("inside");
        }

        await provider.SaveFileAsync("/sub", "new.md", new MemoryStream("new"u8.ToArray()), ct);
        File.Exists(Path.Combine(root, "sub", "new.md")).Should().BeTrue();

        await provider.WriteStreamAsync(Path.Combine(root, "sub", "rooted.md"), new MemoryStream("r"u8.ToArray()), ct);
        File.Exists(Path.Combine(root, "sub", "rooted.md")).Should().BeTrue("a rooted reference INSIDE the root is still honoured");
    }
}
