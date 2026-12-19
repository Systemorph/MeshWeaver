using System.Globalization;
using System.IO;
using System.IO.Compression;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// One entry of a sealed bundle on disk, opened only when it is actually READ (memex#1398).
///
/// <para>🚨 <see cref="ServedModuleBytes"/> used to read a sealed module bundle whole and inflate
/// every entry into its own <c>byte[]</c> before the response was written, so each download that
/// substituted the sealed build held the bundle's compressed and uncompressed weight on the
/// large-object heap at once. This stream holds only the archive's path and the entry's name: the
/// file and the archive's central directory are opened on the first read, the entry is inflated
/// through a copy buffer, and everything is released on dispose.</para>
///
/// <para>A sealed archive only ever changes by REPLACEMENT, so its length and last-write time at
/// resolve time, plus the entry's name, length and CRC-32, identify the bytes exactly
/// (<see cref="ContentIdentity"/> — a consumer can key a cache on it without inflating anything).
/// When the file at open time is not the file the identity was taken from, the open throws
/// <see cref="FileNotFoundException"/>: a serve race the bundle route already answers with a
/// retryable 503, never bytes under a key that describes other bytes.</para>
/// </summary>
public sealed class SealedBundleEntryStream : Stream
{
    private readonly string archivePath;
    private readonly long archiveLength;
    private readonly long archiveTicks;
    private readonly string entryName;
    private readonly long length;
    private readonly uint crc32;
    private FileStream? file;
    private ZipArchive? archive;
    private Stream? inner;
    private long position;

    /// <summary>Creates a lazy reader of <paramref name="entryName"/> in the archive at
    /// <paramref name="archivePath"/>. Nothing is opened until the first read.</summary>
    /// <param name="archivePath">The sealed bundle on disk.</param>
    /// <param name="archiveLength">The archive's length when the entry was resolved.</param>
    /// <param name="archiveTicks">The archive's last-write time (UTC ticks) when the entry was resolved.</param>
    /// <param name="entryName">The entry's full name inside the archive.</param>
    /// <param name="length">The entry's uncompressed length.</param>
    /// <param name="crc32">The entry's CRC-32.</param>
    public SealedBundleEntryStream(
        string archivePath, long archiveLength, long archiveTicks, string entryName, long length, uint crc32)
    {
        this.archivePath = archivePath;
        this.archiveLength = archiveLength;
        this.archiveTicks = archiveTicks;
        this.entryName = entryName;
        this.length = length;
        this.crc32 = crc32;
        ContentIdentity = string.Join('|',
            "sealed", archivePath,
            archiveLength.ToString(CultureInfo.InvariantCulture),
            archiveTicks.ToString(CultureInfo.InvariantCulture),
            entryName,
            length.ToString(CultureInfo.InvariantCulture),
            crc32.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>A string that changes whenever the bytes this stream would yield change — readable
    /// without opening or inflating anything.</summary>
    public string ContentIdentity { get; }

    /// <summary>Whether the archive has been opened — false until the first read.</summary>
    public bool Opened => inner is not null;

    private Stream Inner()
    {
        if (inner is not null)
            return inner;
        ObjectDisposedException.ThrowIf(disposed, this);
        var opened = new FileStream(
            archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            if (opened.Length != archiveLength
                || File.GetLastWriteTimeUtc(archivePath).Ticks != archiveTicks)
                throw new FileNotFoundException(
                    $"the sealed bundle was replaced after it was resolved — '{entryName}' is not the "
                    + "entry this serve was planned on", archivePath);
            ZipArchive? zip = null;
            try
            {
                zip = new ZipArchive(opened, ZipArchiveMode.Read, leaveOpen: true);
                var entry = zip.GetEntry(entryName)
                            ?? throw new FileNotFoundException(
                                $"the sealed bundle no longer carries '{entryName}'", archivePath);
                // The entry's own length and CRC-32 must still be the ones the identity was taken
                // from: a same-length republish inside one mtime tick is caught here, and the
                // inflater's end-of-entry CRC check then holds the bytes to that same CRC.
                if (entry.Length != length || entry.Crc32 != crc32)
                    throw new FileNotFoundException(
                        $"the sealed bundle's '{entryName}' changed after it was resolved", archivePath);
                var stream = entry.Open();
                // Assigned only once everything opened, so a failed open leaves nothing half-held.
                file = opened;
                archive = zip;
                inner = stream;
                return stream;
            }
            catch
            {
                zip?.Dispose();
                throw;
            }
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    private bool disposed;

    /// <inheritdoc />
    public override bool CanRead => !disposed;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => length;

    /// <inheritdoc />
    public override long Position
    {
        get => position;
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = Inner().Read(buffer, offset, count);
        position += read;
        return read;
    }

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        var read = Inner().Read(buffer);
        position += read;
        return read;
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            inner?.Dispose();
            archive?.Dispose();
            file?.Dispose();
            inner = null;
            archive = null;
            file = null;
        }
        base.Dispose(disposing);
    }
}
