using System.Reactive.Linq;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// One downloaded bundle archive, held on DISK rather than as a <c>byte[]</c>. Archives of up to
/// 24 MB are fetched several at a time by an instance installing its modules, and each used to stay in
/// memory beside its decompressed closure until the module had landed.
///
/// <para>Owns its stream: whoever receives one disposes it, normally through <see cref="Reading{T}"/>.
/// A spool file is deleted when it is closed, by the finalizer too, so a transfer nobody waits for any
/// more leaves nothing behind.</para>
/// </summary>
internal sealed class SpooledBundle : IDisposable
{
    private readonly Stream stream;

    private SpooledBundle(Stream stream) => this.stream = stream;

    /// <summary>The archive's size in bytes.</summary>
    public long Length => stream.Length;

    /// <summary>
    /// An empty archive to download into: a delete-on-close file in <paramref name="directory"/>. A host
    /// that cannot create one (a read-only temp directory) holds the archive in memory instead, as every
    /// host did before; <paramref name="onMemory"/> is told why.
    /// </summary>
    /// <param name="directory">The directory the file is created in.</param>
    /// <param name="onMemory">Told the fault when no file could be created.</param>
    public static SpooledBundle Create(string directory, Action<Exception> onMemory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            return new SpooledBundle(new FileStream(
                Path.Combine(directory, $"mw-bundle-{Guid.NewGuid():N}.spool"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete,
                bufferSize: 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onMemory(ex);
            return InMemory();
        }
    }

    /// <summary>An empty archive held in memory: for a body known to be small.</summary>
    public static SpooledBundle InMemory() => new(new MemoryStream());

    /// <summary>An archive already in memory.</summary>
    /// <param name="bytes">The archive.</param>
    public static SpooledBundle Of(byte[] bytes) => new(new MemoryStream(bytes, writable: false));

    /// <summary>An archive this process already keeps on disk; closing it leaves the file.</summary>
    /// <param name="path">The kept file.</param>
    public static SpooledBundle OpenKept(string path) => new(new FileStream(
        path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
        bufferSize: 81920, FileOptions.Asynchronous));

    /// <summary>The archive from its first byte. One reader at a time: every caller shares one position,
    /// and none of them closes it.</summary>
    public Stream FromStart()
    {
        stream.Position = 0;
        return stream;
    }

    /// <summary>A destination that writes into this archive and may be disposed without closing it — for a
    /// transfer that closes what it wrote to.</summary>
    public Stream Destination() => new Unowned(stream);

    /// <summary>Runs <paramref name="read"/> over this archive and closes it when that ends, fails or is
    /// abandoned. Cold; subscribed once.
    /// <para>The archive is closed BEFORE the end or the error is passed on, so whoever sees the read end finds
    /// the spool file gone. <c>Using</c> alone closes it after passing them on; it stays for the abandoned read.</para></summary>
    /// <typeparam name="T">What the read emits.</typeparam>
    /// <param name="read">The work that reads the archive.</param>
    public IObservable<T> Reading<T>(Func<SpooledBundle, IObservable<T>> read) =>
        Observable.Using(() => this, archive => read(archive).Do(_ => { }, _ => Dispose(), Dispose));

    /// <inheritdoc />
    public void Dispose() => stream.Dispose();

    private sealed class Unowned(Stream target) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => target.Length;
        public override long Position { get => target.Position; set => throw new NotSupportedException(); }
        public override void Flush() => target.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => target.FlushAsync(cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => target.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => target.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => target.WriteAsync(buffer, offset, count, cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
