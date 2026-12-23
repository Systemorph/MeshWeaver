using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver.Plugins#8031 — a registry shelved a published module by holding its whole decompressed
/// closure in memory. Pinned here: the bundle path places the SAME generation as the byte path, holds no
/// more than a copy buffer and the entry assembly while it does, refuses every defect the byte readers
/// refuse before anything is written, and leaves nothing behind when the archive goes away under it.
/// </summary>
public class AModuleBundleIsShelvedOneEntryAtATimeTest : IDisposable
{
    private const string Module = "Acme.Large";
    private const string Asset = "wwwroot/site.css";
    private const string Native = "runtimes/linux-x64/native/libengine.so";
    private const string FrameworkMvid = "33f2efb8aaaabbbbccccddddeeeeffff";

    private readonly string root = Path.Combine(Path.GetTempPath(), "mw-shelve-bundle-" + Guid.NewGuid().ToString("N"));

    public AModuleBundleIsShelvedOneEntryAtATimeTest() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* a temp directory that outlives the test is harmless */ }
        catch (UnauthorizedAccessException) { /* likewise */ }
        GC.SuppressFinalize(this);
    }

    private static byte[] EntryAssembly => File.ReadAllBytes(typeof(BundleReader).Assembly.Location);

    private static byte[] Random(int seed, int length)
    {
        // Incompressible, so the archive's size tracks the entry's and Deflate hides nothing.
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Bundle(
        IReadOnlyList<(string Path, byte[] Bytes)> assemblies,
        string? asset = null, string? native = null, Action<ZipArchive>? change = null, int payload = 64)
    {
        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, byte[] bytes)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(bytes);
            }
            Add(NuGetPackageWriter.ManifestEntry, JsonSerializer.SerializeToUtf8Bytes(new
            {
                plugin = "Large",
                version = "1.0.0",
                frameworkMvid = FrameworkMvid,
                module = new
                {
                    assemblyName = Module,
                    assemblies = assemblies.Select(a => a.Path).ToArray(),
                    staticAssets = asset is null ? null : new[] { asset },
                    nativeAssets = native is null ? null : new[] { native },
                },
            }));
            foreach (var (path, bytes) in assemblies)
                Add(NuGetPackageWriter.ModuleEntryPathFor(path), bytes);
            if (asset is not null)
                Add(NuGetPackageWriter.ModuleAssetEntryPathFor(asset), Random(1, payload));
            if (native is not null)
                Add(NuGetPackageWriter.ModuleNativeEntryPathFor(native), Random(2, payload));
        }
        if (change is not null)
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
                change(zip);
        return buffer.ToArray();
    }

    private static IReadOnlyDictionary<string, string> Shelf(string directory)
    {
        var modules = Path.Combine(directory, "modules");
        return !Directory.Exists(modules)
            ? new Dictionary<string, string>()
            : Directory.EnumerateFiles(modules, "*", SearchOption.AllDirectories)
                .Select(f => (Path: Path.GetRelativePath(modules, f).Replace('\\', '/'), File: f))
                .Where(f => f.Path.StartsWith(Module + "@", StringComparison.Ordinal))
                .ToDictionary(f => f.Path, f => Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f.File))));
    }

    [Fact]
    public async Task TheSameBundle_IsShelvedAsTheSameGeneration_AsItsBytesAre()
    {
        var bytes = Bundle([(Module + ".dll", EntryAssembly), ("Other.dll", Random(3, 100_000))], Asset, Native);
        var ct = TestContext.Current.CancellationToken;
        var (inMemory, streamed) = (Path.Combine(root, "bytes"), Path.Combine(root, "bundle"));

        using (var landing = new ModuleLandingService(baseDirectory: inMemory))
            await landing.ShelveModule(Module,
                    [.. BundleReader.ReadModule(bytes).Files.Select(f => (f.FileName, f.Bytes))], version: "1.0.0",
                    staticAssets: [.. BundleReader.ReadModuleAssets(bytes).Select(a => (a.RelativePath, a.Bytes))],
                    nativeAssets: [.. BundleReader.ReadModuleNativeAssets(bytes).Select(a => (a.RelativePath, a.Bytes))])
                .Timeout(TestTimeouts.Convergence).Await(ct);
        using (var landing = new ModuleLandingService(baseDirectory: streamed))
        using (var bundle = ModuleBundle.Open(new MemoryStream(bytes, writable: false), ct))
            await landing.ShelveBundle(Module, bundle, version: "1.0.0")
                .Timeout(TestTimeouts.Convergence).Await(ct);

        var expected = Shelf(inMemory);
        Assert.Contains(expected.Keys, k => k.EndsWith("/" + Asset, StringComparison.Ordinal));
        Assert.Contains(expected.Keys, k => k.EndsWith("/" + Native, StringComparison.Ordinal));
        Assert.Equal(expected.OrderBy(f => f.Key), Shelf(streamed).OrderBy(f => f.Key));
    }

    /// <summary>The archive's stream is read on the landing's own thread, so that thread's allocation
    /// counter, sampled at each read, measures exactly what the landing allocates while it copies. The
    /// link probe allocates whatever the payloads weigh, so the same landing with tiny ones is the
    /// baseline.</summary>
    [Fact]
    public async Task ShelvingALargeBundle_AllocatesNoWholeEntry()
    {
        const int size = 16 * 1024 * 1024;
        var ct = TestContext.Current.CancellationToken;

        async Task<(long Opening, long Shelving, long Read)> Measure(string directory, int payload)
        {
            var stream = new MeteredStream(Bundle(
                [(Module + ".dll", EntryAssembly), ("Large.dll", Random(4, payload))], Asset, Native, payload: payload));
            var before = GC.GetAllocatedBytesForCurrentThread();
            using var bundle = ModuleBundle.Open(stream, ct);
            var opening = GC.GetAllocatedBytesForCurrentThread() - before;
            stream.Reset();
            using var landing = new ModuleLandingService(baseDirectory: Path.Combine(root, directory));
            await landing.ShelveBundle(Module, bundle, version: "1.0.0").Timeout(TestTimeouts.Convergence).Await(ct);
            return (opening, stream.Allocated, stream.BytesRead);
        }

        await Measure("warm-up", 64); // JIT and statics are one-time costs, not what this measures
        var small = await Measure("small", 64);
        var large = await Measure("large", size);

        Assert.True(large.Read > 2L * 3 * size, $"the landing read only {large.Read:N0} bytes");
        Assert.True(large.Opening - small.Opening < size / 4,
            $"opening allocated {large.Opening:N0} bytes, against {small.Opening:N0} for tiny payloads");
        Assert.True(large.Shelving - small.Shelving < size / 2,
            $"shelving three entries of {size:N0} bytes allocated {large.Shelving:N0} bytes on the landing's "
            + $"thread, against {small.Shelving:N0} for tiny payloads");
    }

    public static TheoryData<string> Defects =>
        ["archive", "truncated entry", "checksum", "unsafe native", "native layout"];

    [Theory]
    [MemberData(nameof(Defects))]
    public void ABundleTheReadersRefuse_IsRefusedTheSameWay_WhenItIsOpened(string defect)
    {
        var bytes = defect switch
        {
            "archive" => Encoding.UTF8.GetBytes("not an archive"),
            "unsafe native" => Bundle([(Module + ".dll", [1])], native: "../escape.so"),
            "native layout" => Bundle([(Module + ".dll", [1])], native: "runtimes/linux-x64/native/sub/nested.so"),
            _ => Bundle([(Module + ".dll", Random(5, 4096))], Asset),
        };
        // Both on the LAST entry read, so an open that verified only the assemblies would pass it.
        if (defect is "checksum")
            PatchEntry(bytes, NuGetPackageWriter.ModuleAssetEntryPathFor(Asset), crcXor: 0xFF, lengthDelta: 0);
        if (defect is "truncated entry")
            PatchEntry(bytes, NuGetPackageWriter.ModuleAssetEntryPathFor(Asset), crcXor: 0, lengthDelta: 7);

        var old = Record.Exception(() =>
        {
            BundleReader.ReadModule(bytes);
            BundleReader.ReadModuleAssets(bytes);
            BundleReader.ReadModuleNativeAssets(bytes);
        });
        var opened = Record.Exception(() => ModuleBundle.Open(new MemoryStream(bytes, writable: false), CancellationToken.None));

        Assert.NotNull(old);
        Assert.IsType(old.GetType(), opened);
        Assert.Equal(old.Message, opened!.Message);
    }

    [Fact]
    public void ADeclaredFileTheArchiveLacks_EmptiesItsWholeList()
    {
        using var bundle = ModuleBundle.Open(new MemoryStream(Bundle(
            [(Module + ".dll", [1]), ("Gone.dll", [2])], Asset, Native,
            zip => zip.GetEntry(NuGetPackageWriter.ModuleEntryPathFor("Gone.dll"))!.Delete()), writable: false),
            CancellationToken.None);

        Assert.Empty(bundle.Files);
        Assert.Equal(Asset, Assert.Single(bundle.StaticAssets).Path);
        Assert.Equal(Native, Assert.Single(bundle.NativeAssets).Path);
    }

    [Fact]
    public async Task AnArchiveThatGoesAwayDuringTheLanding_LeavesNothingOnTheShelf()
    {
        var ct = TestContext.Current.CancellationToken;
        var stream = new MeteredStream(Bundle(
            [(Module + ".dll", EntryAssembly), ("Large.dll", Random(6, 4 * 1024 * 1024))]));
        using var bundle = ModuleBundle.Open(stream, ct);
        // Past the identity pass, in the middle of the copy.
        stream.Reset();
        stream.FailAfter = 6 * 1024 * 1024;
        using var landing = new ModuleLandingService(baseDirectory: root);

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            landing.ShelveBundle(Module, bundle, version: "1.0.0").Timeout(TestTimeouts.Convergence).Await(ct));

        Assert.Empty(Shelf(root));
        Assert.DoesNotContain(Directory.EnumerateDirectories(Path.Combine(root, "modules")),
            d => Path.GetFileName(d).StartsWith(".staging-", StringComparison.Ordinal));
        Assert.Empty((await landing.GetActivation().Timeout(TestTimeouts.Convergence).Await(ct)).Entries);
    }

    [Fact]
    public void ABundleIsJudgedByTheSameRulesAsItsBytes()
    {
        var ct = CancellationToken.None;
        using var good = ModuleBundle.Open(new MemoryStream(Bundle([(Module + ".dll", [1])], Asset, Native)), ct);
        using var noEntry = ModuleBundle.Open(new MemoryStream(Bundle([("Other.dll", [1])])), ct);

        var (accepted, declined) = ModulePublish.ValidateBundle("Large", good, "1.0.0", "Plugins/Large");
        Assert.Null(declined);
        Assert.Equal((Module, "1.0.0", FrameworkMvid, "Plugins/Large"),
            (accepted!.Module, accepted.Version, accepted.FrameworkMvid, accepted.PackagePath));
        Assert.Contains("no entry assembly", ModulePublish.ValidateBundle("Large", noEntry).DeclineReason);
        Assert.Contains("declares package", ModulePublish.ValidateBundle("Small", good).DeclineReason);
        Assert.Contains("(?version=)", ModulePublish.ValidateBundle("Large", good, "2.0.0").DeclineReason);
    }

    /// <summary>Changes one entry's checksum and declared length, in both of its records.</summary>
    private static void PatchEntry(byte[] zip, string entryName, byte crcXor, int lengthDelta)
    {
        var name = Encoding.UTF8.GetBytes(entryName);
        for (var i = 0; i + 46 <= zip.Length; i++)
        {
            if (BitConverter.ToUInt32(zip, i) != 0x02014b50
                || BitConverter.ToUInt16(zip, i + 28) != name.Length
                || !zip.AsSpan(i + 46, name.Length).SequenceEqual(name))
                continue;
            zip[i + 16] ^= crcXor;
            BitConverter.GetBytes(BitConverter.ToInt32(zip, i + 24) + lengthDelta).CopyTo(zip, i + 24);
            return;
        }
        throw new InvalidOperationException($"no central-directory record for '{entryName}'");
    }

    private sealed class MeteredStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        private long first = -1;

        public long BytesRead { get; private set; }
        public long Allocated { get; private set; }
        public long FailAfter { get; set; } = long.MaxValue;

        public void Reset() => (first, BytesRead, Allocated) = (-1, 0, 0);

        // A derived MemoryStream routes its span reads through this overload.
        public override int Read(byte[] buffer, int offset, int count) => Metered(base.Read(buffer, offset, count));

        private int Metered(int read)
        {
            ObjectDisposedException.ThrowIf(BytesRead > FailAfter, this);
            var now = GC.GetAllocatedBytesForCurrentThread();
            if (first < 0)
                first = now;
            Allocated = Math.Max(Allocated, now - first);
            BytesRead += read;
            return read;
        }
    }
}
