using System.IO.Compression;
using System.Text;
using MeshWeaver.Compiler;
using MeshWeaver.Hosting;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 Serving a SEALED module bundle must not materialise the bundle (memex#1398).
///
/// <para><see cref="ServedModuleBytes.Resolve"/> substitutes the sealed build when the registry's
/// shelf is not the build the served assemblies record. It used to <c>File.ReadAllBytes</c> the
/// whole sealed bundle and inflate every entry into its own <c>byte[]</c> per request, so one
/// download held the bundle's compressed and uncompressed weight at once — the public instance's
/// portal pods grew to ~11.7 GB and stalled in gen-2 GC while consumers landed bundles. Nothing
/// errors when this regresses; only the heap grows, which is why it is pinned by ALLOCATION rather
/// than by behaviour.</para>
///
/// <para>The measure is <see cref="GC.GetAllocatedBytesForCurrentThread"/> across resolve + drain:
/// TOTAL bytes allocated, which bounds the PEAK from above. The bundle carries a large asset of
/// incompressible bytes, so a whole-buffer read cannot hide under compression. The negative control
/// runs the old shape (read the file whole, inflate each entry) through the same instrument and
/// must allocate at least the bundle's size — proving the instrument sees a whole-buffer read.</para>
/// </summary>
public class ServedModuleBytesStreamsTheSealedBundleTest : IDisposable
{
    private const string Module = "MeshWeaver.Widget";
    private const string Package = "Widget";
    private const string Identity = "s0123456789abcdef0123456789abcdef";
    private const string Source = "plugins";

    /// <summary>The incompressible payload that makes the bundle "large".</summary>
    private const int LargeAssetSize = 48 * 1024 * 1024;

    private readonly string root =
        Path.Combine(Path.GetTempPath(), "mw-served-stream-" + Guid.NewGuid().ToString("N"));

    private string PublishedRootPath => Path.Combine(root, "published");

    private string BundlePath => Path.Combine(
        PublishedRootPath, Identity, Source, PublishedBundleCatalogue.ModulesDirectoryName,
        ServedModuleBytes.BundleNameFor(Package));

    /// <summary>The build the SEAL carries (and the assemblies record).</summary>
    private static string SealedLocation => typeof(ReleaseAvailability).Assembly.Location;

    private static string SealedMvid => CompiledDependencies.MvidScheme
        + typeof(ReleaseAvailability).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    /// <summary>A DIFFERENT build — what the shelf holds, so the sealed one must be substituted.</summary>
    private static string ShelfLocation => typeof(BundleReader).Assembly.Location;

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* temp cleanup is the OS's problem, never a test failure */ }
        catch (UnauthorizedAccessException) { }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void ALargeSealedBundleIsServedWithAllocationWellUnderItsSize()
    {
        var largeAsset = Seal();
        var bundleSize = new FileInfo(BundlePath).Length;
        Assert.True(bundleSize >= LargeAssetSize, $"fixture bundle is only {bundleSize} bytes");

        // Warm once: JIT, zip/inflater statics and the PE reader are one-time costs, not per serve.
        Serve();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var (served, drained) = Serve();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // It IS the sealed build, byte-for-byte — streaming changed how, not what.
        Assert.Null(served.Divergence);
        Assert.Contains(Source, served.Provenance, StringComparison.Ordinal);
        Assert.Equal(Module + ".dll", served.Files[0].FileName);
        Assert.Equal(new FileInfo(SealedLocation).Length + largeAsset.Length, drained);
        Assert.True(largeAsset.AsSpan().SequenceEqual(
            ReadAll(served.Assets.Single(a => a.RelativePath == "wwwroot/big.bin").Open)));

        // Well under the bundle: what remains is the central directory, copy buffers, the inflater,
        // and the one entry-assembly inflate the MVID match needs (bounded by the DLL, not the bundle).
        Assert.True(allocated < bundleSize / 4,
            $"serving a {bundleSize:N0}-byte sealed bundle allocated {allocated:N0} bytes — "
            + "the bundle is being materialised again");
    }

    [Fact]
    public void ResolvingOpensNothingUntilAnEntryIsRead()
    {
        Seal();
        var served = Resolve();

        var stream = Assert.IsType<SealedBundleEntryStream>(served.Files[0].Open());
        using (stream)
        {
            Assert.False(stream.Opened);
            // Length is answered from the central directory, without inflating — what a consumer's
            // fingerprint asks before anything else.
            Assert.Equal(new FileInfo(SealedLocation).Length, stream.Length);
            Assert.False(stream.Opened);
            Assert.NotEqual(0, stream.ReadByte());
            Assert.True(stream.Opened);
        }
        Assert.False(stream.Opened);
    }

    [Fact]
    public void AReplacedBundleIsARetryableMissNotOtherBytes()
    {
        Seal();
        var served = Resolve();

        // The seal is replaced between resolve and serve (a republish): same name, other bytes.
        File.AppendAllText(BundlePath, " ");
        File.SetLastWriteTimeUtc(BundlePath, DateTime.UtcNow.AddMinutes(1));

        using var stream = served.Files[0].Open();
        Assert.Throws<FileNotFoundException>(() => stream.ReadByte());
    }

    [Fact]
    public void ASameLengthRepublishInsideOneMtimeTickIsStillAMiss()
    {
        Seal();
        var served = Resolve();
        var length = new FileInfo(BundlePath).Length;
        var stamp = File.GetLastWriteTimeUtc(BundlePath);

        // Other bytes, the same archive length and the same timestamp: only the entry's own CRC
        // can tell the two apart.
        Seal(seed: 2026);
        File.SetLastWriteTimeUtc(BundlePath, stamp);
        Assert.Equal(length, new FileInfo(BundlePath).Length);

        using var stream = served.Assets.Single(a => a.RelativePath == "wwwroot/big.bin").Open();
        Assert.Throws<FileNotFoundException>(() => stream.ReadByte());
    }

    /// <summary>
    /// 🚨 NEGATIVE CONTROL — the pre-fix shape (whole file, then each entry inflated into its own
    /// array) through the SAME instrument allocates at least the bundle's size. If this ever passes
    /// under the bound above, the instrument has gone blind and the positive test proves nothing.
    /// </summary>
    [Fact]
    public void NegativeControl_TheWholeBufferShapeAllocatesAtLeastTheBundle()
    {
        Seal();
        var bundleSize = new FileInfo(BundlePath).Length;
        WholeBufferServe();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var drained = WholeBufferServe();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(drained >= LargeAssetSize);
        Assert.True(allocated >= bundleSize,
            $"the whole-buffer shape allocated only {allocated:N0} bytes for a {bundleSize:N0}-byte bundle");
    }

    /// <summary>What <c>ServedModuleBytes.FromSealed</c> did before memex#1398, kept verbatim in shape.</summary>
    private long WholeBufferServe()
    {
        var bytes = File.ReadAllBytes(BundlePath);
        using var buffer = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        var inflated = archive.Entries
            .Where(e => e.FullName.StartsWith(NuGetPackageWriter.ModuleFolder + "/", StringComparison.Ordinal)
                        || e.FullName.StartsWith(NuGetPackageWriter.ModuleAssetFolder + "/", StringComparison.Ordinal))
            .Select(e =>
            {
                using var source = e.Open();
                using var target = new MemoryStream();
                source.CopyTo(target);
                return target.ToArray();
            })
            .ToArray();
        long total = 0;
        foreach (var content in inflated)
        {
            using var stream = new MemoryStream(content, writable: false);
            stream.CopyTo(Stream.Null);
            total += content.Length;
        }
        return total;
    }

    private ServedModule Resolve()
    {
        var shelfFolder = Path.Combine(root, "shelf", "modules", Module);
        Directory.CreateDirectory(shelfFolder);
        var shelfEntry = Path.Combine(shelfFolder, Module + ".dll");
        if (!File.Exists(shelfEntry))
            File.Copy(ShelfLocation, shelfEntry);
        return ServedModuleBytes.Resolve(
            Module, Package, [shelfEntry], [],
            new RecordedModuleId(SealedMvid, null),
            PublishedRootPath, Identity);
    }

    /// <summary>Resolve, then write every served stream to a sink — what the bundle route does.</summary>
    private (ServedModule Served, long Drained) Serve()
    {
        var served = Resolve();
        long drained = 0;
        foreach (var open in served.Files.Select(f => f.Open)
                     .Concat(served.Assets.Select(a => a.Open))
                     .Concat(served.Natives.Select(n => n.Open)))
        {
            using var stream = open();
            var counter = new CountingSink();
            stream.CopyTo(counter);
            drained += counter.Count;
        }
        return (served, drained);
    }

    /// <summary>Writes the sealed publication: one module bundle carrying the entry DLL and a large
    /// incompressible asset, its module index, and the seal's completion sentinel.</summary>
    private byte[] Seal(int seed = 1398)
    {
        var source = Path.Combine(PublishedRootPath, Identity, Source);
        var modules = Path.Combine(source, PublishedBundleCatalogue.ModulesDirectoryName);
        Directory.CreateDirectory(modules);

        var large = new byte[LargeAssetSize];
        new Random(seed).NextBytes(large);

        using (var file = File.Create(BundlePath))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            Write(zip, NuGetPackageWriter.ManifestEntry,
                Encoding.UTF8.GetBytes($$$"""{"plugin":"{{{Package}}}","module":{"assemblyName":"{{{Module}}}"}}"""));
            Write(zip, $"{NuGetPackageWriter.ModuleFolder}/{Module}.dll", File.ReadAllBytes(SealedLocation));
            Write(zip, NuGetPackageWriter.ModuleAssetEntryPathFor("wwwroot/big.bin"), large);
        }
        File.WriteAllLines(
            Path.Combine(modules, PublishedBundleCatalogue.ModulesIndexFileName),
            [ServedModuleBytes.BundleNameFor(Package)]);

        using (var file = File.Create(Path.Combine(source, Package + ".zip")))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            Write(zip, NuGetPackageWriter.ManifestEntry, Encoding.UTF8.GetBytes("{}"));
        File.WriteAllText(
            Path.Combine(source, ShippedPrebuiltBundles.CompletionSentinelFileName), Package + ".zip\n");
        return large;
    }

    private static void Write(ZipArchive zip, string entry, byte[] bytes)
    {
        using var stream = zip.CreateEntry(entry, CompressionLevel.NoCompression).Open();
        stream.Write(bytes);
    }

    private static byte[] ReadAll(Func<Stream> open)
    {
        using var stream = open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>A sink that counts and keeps nothing — the response body's stand-in.</summary>
    private sealed class CountingSink : Stream
    {
        public long Count { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Count;
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Count += count;
        public override void Write(ReadOnlySpan<byte> buffer) => Count += buffer.Length;
    }
}
