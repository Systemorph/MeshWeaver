using System.IO.Compression;
using System.Security.Cryptography;

namespace MeshWeaver.Plugin.Packaging;

/// <summary>
/// One file of a module's closure, opened on demand instead of held as a <c>byte[]</c>. Its
/// <see cref="Length"/> is known without reading it, and <see cref="Open"/> may be called repeatedly.
/// </summary>
public sealed class ModuleBundleEntry
{
    private readonly Func<Stream> open;

    internal ModuleBundleEntry(string path, long length, Func<Stream> open)
    {
        Path = path;
        Length = length;
        this.open = open;
    }

    /// <summary>File name of an assembly, or the module-relative path of an asset or native payload.</summary>
    public string Path { get; }

    /// <summary>The file's uncompressed length in bytes.</summary>
    public long Length { get; }

    /// <summary>A fresh stream over the file's bytes. Entries of one bundle share its archive, so they
    /// are read one after the other, never concurrently.</summary>
    /// <returns>A readable stream the caller disposes.</returns>
    public Stream Open() => open();

    /// <summary>The whole file in one array — for the ONE entry a caller has to hold (the entry assembly
    /// a link check reads).</summary>
    /// <returns>The file's bytes.</returns>
    public byte[] ReadAllBytes()
    {
        using var source = Open();
        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)Length));
        source.ReadExactly(bytes);
        // Reading past the last byte is what makes a checked stream give its verdict.
        if (source.ReadByte() >= 0)
            throw new InvalidDataException($"'{Path}' is longer than the {Length} byte(s) it declares");
        return bytes;
    }

    /// <summary>This entry, refusing bytes that are not the ones <paramref name="sha256"/> names: whoever
    /// reads it to the end gets <see cref="InvalidDataException"/> when the source answers differently from
    /// the time the digest was taken. What is hashed first and copied later is then provably one content.</summary>
    /// <param name="sha256">The SHA-256 of the entry's bytes.</param>
    /// <returns>The checked entry.</returns>
    public ModuleBundleEntry ExpectingDigest(byte[] sha256)
        => new(Path, Length, () => new DigestCheckedStream(open(), sha256, Path));

    /// <summary>An entry whose bytes are opened on demand from wherever <paramref name="open"/> finds them.</summary>
    /// <param name="path">The file's name or module-relative path.</param>
    /// <param name="length">Its length in bytes.</param>
    /// <param name="open">Opens a fresh stream over the bytes; called once per read.</param>
    /// <returns>The entry.</returns>
    public static ModuleBundleEntry From(string path, long length, Func<Stream> open) => new(path, length, open);

    /// <summary>An entry over bytes already in memory.</summary>
    /// <param name="path">The file's name or module-relative path.</param>
    /// <param name="bytes">Its bytes; null reads as empty.</param>
    /// <returns>The entry.</returns>
    public static ModuleBundleEntry Of(string path, byte[]? bytes)
        => new(path, bytes?.Length ?? 0, () => new MemoryStream(bytes ?? [], writable: false));
}

/// <summary>Hashes what is read through it and refuses, at the end, content that is not the expected one.</summary>
internal sealed class DigestCheckedStream(Stream source, byte[] sha256, string path) : Stream
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool ended;

    public override int Read(Span<byte> buffer)
    {
        var read = source.Read(buffer);
        if (read > 0)
            hash.AppendData(buffer[..read]);
        else if (buffer.Length > 0 && !ended)
        {
            ended = true;
            if (!hash.GetHashAndReset().AsSpan().SequenceEqual(sha256))
                throw new InvalidDataException(
                    $"'{path}' changed while it was being read: its bytes are not the ones measured before");
        }
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            source.Dispose();
            hash.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// A module bundle read ONE ENTRY AT A TIME (MeshWeaver.Plugins#8031): the manifest and the declared
/// files by name and length, their bytes left in the archive until somebody opens one. The
/// <c>BundleReader.Read…From</c> readers return the whole decompressed closure at once, which a
/// registry publishing a large module pays in managed memory.
///
/// <para>🚨 <see cref="Open"/> decompresses every declared entry once and discards the bytes, so a bundle
/// that opens is readable to its last byte: whoever writes it to disk afterwards never discovers a
/// truncated entry half way through, and a caller can classify every bad upload at this one call.</para>
///
/// <para>The archive stream is NOT owned: it must stay open, and untouched by anyone else, until the
/// last entry has been read.</para>
/// </summary>
public sealed class ModuleBundle : IDisposable
{
    private readonly ZipArchive archive;

    private ModuleBundle(
        ZipArchive archive,
        BundleReader.Manifest? manifest,
        IReadOnlyList<ModuleBundleEntry> files,
        IReadOnlyList<ModuleBundleEntry> staticAssets,
        IReadOnlyList<ModuleBundleEntry> nativeAssets)
    {
        this.archive = archive;
        Manifest = manifest;
        Files = files;
        StaticAssets = staticAssets;
        NativeAssets = nativeAssets;
    }

    /// <summary>The bundle's manifest, or null when the archive carries none.</summary>
    public BundleReader.Manifest? Manifest { get; }

    /// <summary>The module's assemblies; empty when the bundle declares no module or lacks a declared one.</summary>
    public IReadOnlyList<ModuleBundleEntry> Files { get; }

    /// <summary>The static web assets; empty when none are declared or a declared one is missing.</summary>
    public IReadOnlyList<ModuleBundleEntry> StaticAssets { get; }

    /// <summary>The RID-specific native payloads; empty when none are declared or a declared one is missing.</summary>
    public IReadOnlyList<ModuleBundleEntry> NativeAssets { get; }

    /// <summary>
    /// Opens and verifies the bundle. Throws exactly what the <c>BundleReader.Read…From</c> readers throw
    /// for the same defect: <see cref="InvalidDataException"/> for a broken archive or an entry whose
    /// bytes are not the length it declares, <see cref="EndOfStreamException"/> for a truncated one,
    /// <see cref="InvalidOperationException"/> for a native path outside the probed layout.
    /// </summary>
    /// <param name="bundle">The archive, seekable and positioned at its start. Left open.</param>
    /// <param name="cancellationToken">Checked before each entry is verified.</param>
    /// <returns>The bundle; dispose it once its entries have been read.</returns>
    public static ModuleBundle Open(Stream bundle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var archive = new ZipArchive(bundle, ZipArchiveMode.Read, leaveOpen: true);
        try
        {
            var manifest = BundleReader.ManifestOf(archive);
            IReadOnlyList<ModuleBundleEntry> Entries(IReadOnlyList<(string Path, ZipArchiveEntry Entry)> declared)
            {
                foreach (var (_, entry) in declared)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    BundleReader.Verify(entry);
                }
                return declared
                    .Select(d => new ModuleBundleEntry(d.Path, d.Entry.Length, d.Entry.Open))
                    .ToArray();
            }
            return new ModuleBundle(
                archive,
                manifest,
                Entries(BundleReader.DeclaredAssemblies(archive, manifest)),
                Entries(BundleReader.DeclaredStaticAssets(archive, manifest)),
                Entries(BundleReader.DeclaredNativeAssets(archive, manifest)));
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    /// <summary>Releases the archive; the stream it was opened over stays open.</summary>
    public void Dispose() => archive.Dispose();
}
