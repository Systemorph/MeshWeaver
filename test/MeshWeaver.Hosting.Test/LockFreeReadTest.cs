using System;
using System.IO;
using MeshWeaver.Utils;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Pins the property every reader of an immutable publication on a shared volume rests on: <b>a
/// published file reads whole whatever else holds it</b> (MeshWeaver#7690, #7797).
///
/// <para><b>What was wrong.</b> On Unix every BCL open for reading also takes
/// <c>flock(LOCK_SH | LOCK_NB)</c>, and when that non-blocking lock answers <c>EWOULDBLOCK</c> the
/// open throws <i>"being used by another process"</i>. memex-cloud's module activation records
/// failed that way at OPEN with error 11, and each read dropped the whole module. The records are
/// published by a no-replace rename and never rewritten, so the lock protects nothing.</para>
///
/// <para><b>How the fault is made real.</b> Two handles on one file: the first holds it with
/// <see cref="FileShare.None"/> — on Unix an exclusive <c>flock</c>, which conflicts with any other
/// open file description, in this process or another — and the BCL open is measured to FAIL in the
/// same window (the negative control), so the lock-free read cannot pass on a lock that was never
/// held.</para>
/// </summary>
public class LockFreeReadTest : IDisposable
{
    private readonly string root =
        Path.Combine(Path.GetTempPath(), "mw-lockfree-read-" + Guid.NewGuid().ToString("N"));

    public LockFreeReadTest() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* temp cleanup is the OS's problem, never a test failure */ }
    }

    [Fact]
    public void AFileHeldUnderAnExclusiveLock_ReadsWhole_WhereTheBclOpenIsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "advisory flock semantics are Unix-only");
        var path = Path.Combine(root, "record.json");
        File.WriteAllText(path, "{\"name\":\"Acme.Widgets\"}");
        var writtenAt = File.GetLastWriteTimeUtc(path);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // The negative control: the BCL reader IS refused by the holder, exactly as in production.
            var refused = Assert.ThrowsAny<IOException>(() => File.ReadAllText(path));
            Assert.Contains("being used by another process", refused.Message);

            var read = LockFreeRead.ReadTextWithWriteTime(path);

            Assert.NotNull(read);
            Assert.Equal("{\"name\":\"Acme.Widgets\"}", read.Value.Text);
            Assert.Equal(writtenAt, read.Value.WrittenAtUtc);
        }
    }

    [Fact]
    public void ALockFreeRead_DoesNotItselfLock_SoAnExclusiveOpenAfterItSucceeds()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "advisory flock semantics are Unix-only");
        var path = Path.Combine(root, "record.json");
        File.WriteAllText(path, "x");

        using var handle = LockFreeRead.Open(path);
        // The negative control first: a BCL read handle DOES hold a shared lock that refuses this.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.ThrowsAny<IOException>(() =>
                new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());

        new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
    }

    /// <summary>
    /// MeshWeaver#10005: one open of an activation entry was refused with EAGAIN, a transport refusal that
    /// says nothing about the file, and the module was dropped from that read. The same read now succeeds.
    /// </summary>
    [Fact]
    public void ARefusalThatSaysTryAgain_IsTriedAgain_AndTheFileReadsWhole()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "EAGAIN is a Unix error");
        var path = Path.Combine(root, "record.json");
        File.WriteAllText(path, "{\"name\":\"Acme.Widgets\"}");
        var share = new RefusingShare(refusals: 1, TryAgain);

        var read = LockFreeRead.ReadTextWithWriteTime(path, share.Open, share.Pause);

        Assert.Equal("{\"name\":\"Acme.Widgets\"}", read?.Text);
        Assert.Equal(File.GetLastWriteTimeUtc(path), read?.WrittenAtUtc);
        Assert.Equal(2, share.Opens);
        Assert.Equal([LockFreeRead.RetryDelays[0]], share.Pauses);
    }

    /// <summary>The re-try is bounded: a share that keeps refusing is still reported, with the step and number.</summary>
    [Fact]
    public void ARefusalThatOutlastsTheRetries_IsStillThrown()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "EAGAIN is a Unix error");
        var share = new RefusingShare(refusals: int.MaxValue, TryAgain);

        var fault = Assert.Throws<LockFreeReadException>(() =>
            LockFreeRead.ReadTextWithWriteTime(Path.Combine(root, "record.json"), share.Open, share.Pause));

        Assert.Equal(LockFreeReadStep.Open, fault.Step);
        Assert.Equal(TryAgain, fault.ErrorNumber);
        Assert.Equal(LockFreeRead.RetryDelays.Length + 1, share.Opens);
        Assert.Equal(LockFreeRead.RetryDelays, share.Pauses);
    }

    /// <summary>Only "try again" is tried again: any other fault (here EIO) is answered at the first open.</summary>
    [Fact]
    public void AnotherFault_IsNotRetried()
    {
        const int inputOutputError = 5;
        var share = new RefusingShare(refusals: int.MaxValue, inputOutputError);

        Assert.Throws<LockFreeReadException>(() =>
            LockFreeRead.ReadTextWithWriteTime(Path.Combine(root, "record.json"), share.Open, share.Pause));

        Assert.Equal(1, share.Opens);
        Assert.Empty(share.Pauses);
    }

    /// <summary>EAGAIN on the platform this test runs on.</summary>
    private static int TryAgain => OperatingSystem.IsLinux() ? 11 : 35;

    /// <summary>A share that refuses the first opens with one error number, then opens for real.</summary>
    private sealed class RefusingShare(int refusals, int errorNumber)
    {
        public int Opens { get; private set; }
        public System.Collections.Generic.List<TimeSpan> Pauses { get; } = [];

        public Microsoft.Win32.SafeHandles.SafeFileHandle Open(string path) =>
            ++Opens <= refusals ? throw new IOException("refused by the share", errorNumber) : LockFreeRead.Open(path);

        public void Pause(TimeSpan delay) => Pauses.Add(delay);
    }

    [Fact]
    public void AnAbsentFile_IsAbsence_NeverAFault()
    {
        Assert.Null(LockFreeRead.ReadTextWithWriteTime(Path.Combine(root, "absent.json")));
        Assert.Null(LockFreeRead.ReadText(Path.Combine(root, "no-such-dir", "absent.json")));
        Assert.Throws<FileNotFoundException>(() => LockFreeRead.Open(Path.Combine(root, "absent.json")).Dispose());
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void AFileThatExistsButCannotBeOpened_FaultsAtOpen_NamingThePathAndTheErrorNumber()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix permissions");
        var path = Path.Combine(root, "record.json");
        File.WriteAllText(path, "x");
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            var fault = Assert.Throws<LockFreeReadException>(() => LockFreeRead.ReadText(path));
            Assert.Equal(LockFreeReadStep.Open, fault.Step);
            Assert.Equal(path, fault.Path);
            // The native errno survives the wrapper (Copilot's review of #7873): EACCES is 13 on
            // Linux and macOS alike, never the E_ACCESSDENIED HRESULT 0x80070005.
            Assert.IsAssignableFrom<UnauthorizedAccessException>(fault.InnerException);
            Assert.Equal(13, fault.ErrorNumber);
            Assert.Equal(13, fault.InnerException!.HResult);
            Assert.Contains("error number (HResult): 13 ", fault.Message);
            Assert.Contains("step: OPEN", fault.Message);
            Assert.Contains(path, fault.Message);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>An embedded NUL must be refused, never truncated (Copilot's review of #7873): the
    /// native open takes a zero-terminated string, so "record.json\0suffix" would otherwise read
    /// "record.json" — bytes from a path the caller did not name. The file at the truncated name
    /// EXISTS, so a pass cannot come from the shorter path being absent.</summary>
    [Fact]
    public void APathWithAnEmbeddedNul_IsRefused_NeverReadAsTheShorterPath()
    {
        var path = Path.Combine(root, "record.json");
        File.WriteAllText(path, "the wrong file");

        Assert.Throws<ArgumentException>(() => LockFreeRead.Open(path + "\0suffix").Dispose());
        Assert.Throws<ArgumentException>(() => LockFreeRead.ReadText(path + "\0suffix"));
    }

    [Fact]
    public void ADirectory_IsRefused_NotReadAsAFile()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "open(2) of a directory is a Unix shape");
        var directory = Path.Combine(root, "a-directory");
        Directory.CreateDirectory(directory);
        // open(2) of a directory with O_RDONLY succeeds; the read is what refuses (EISDIR).
        var fault = Assert.Throws<LockFreeReadException>(() => LockFreeRead.ReadText(directory));
        Assert.Equal(LockFreeReadStep.Read, fault.Step);
    }
}
