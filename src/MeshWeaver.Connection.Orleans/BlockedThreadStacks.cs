using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using MeshWeaver.Hosting;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Runtime;

namespace MeshWeaver.Connection.Orleans;

/// <summary>
/// 🚨 Reads the managed stacks of named threads of THIS process — once, from one dump — so a pooled
/// leaf that outlived the silo join names the frame it is stuck in (#7277).
///
/// <para><b>Why a dump.</b> .NET has no in-process API that walks ANOTHER thread's stack. The one the
/// platform already relies on is the runtime's own dump writer (<c>createdump</c>, the facility behind
/// <c>DOTNET_DbgEnableMiniDump</c> and the <c>AnalyzeDump</c> action — Doc/Architecture/DebuggingNativeCrashes):
/// <see cref="DiagnosticsClient.WriteDump(DumpType, string, bool)"/> asks the runtime over its diagnostic
/// port to write a <see cref="DumpType.Normal"/> minidump (thread stacks and module data, no heap), and
/// ClrMD reads the named threads back out of it. The dump is written to the temp directory and deleted
/// once read: the stacks are the product, never the file.</para>
///
/// <para><b>Bounded and cheap.</b> It runs only on the expiry path of the silo join — after the silo has
/// already decided to release over live work — at most once per stop, and the caller bounds it by its
/// own budget. Measured on a developer machine: a 26 MB minidump in ~0.8 s (the process is suspended
/// for that long, as for any dump) and the stacks read in ~0.6 s.</para>
///
/// <para>🚨 <b>The DAC stays mapped for the life of the process.</b> Reading a dump loads the runtime's
/// Data Access Component in-process, and the DAC's PAL registers a process-global pthread-key destructor
/// that points into its own code. When ClrMD disposes its target it unloads the DAC, and any thread
/// that ran DAC code then crashes when it exits (SIGSEGV — measured in MeshWeaver.Plugins'
/// <c>ClrMdDacUnloadCrashTest</c>). One extra <see cref="NativeLibrary.Load(string)"/> taken BEFORE ClrMD
/// loads it keeps the mapping for the life of the process, so ClrMD's unload only drops the count to
/// ours. The handle is instance state held by this mesh-scoped singleton and deliberately never freed.</para>
///
/// <para>🚨 <b>A thread that exits during the dump voids that dump, never the capture.</b> On Linux the
/// runtime's dump writer (<c>createdump</c>) lists <c>/proc/&lt;pid&gt;/task</c>, attaches to each thread,
/// and then reads each listed thread's <c>/proc/&lt;tid&gt;/status</c> and registers. It tolerates a thread
/// gone before the attach (<c>ptrace(ATTACH) … No such process</c>), but a thread that was already EXITING
/// when it attached disappears before those reads, and createdump then fails the WHOLE dump
/// (<c>GetStatus fopen(/proc/&lt;tid&gt;/status) FAILED No such file or directory</c>) — losing the parked
/// thread's stack for an unrelated thread's exit (#7802, measured on a CI shard while the silo's threads
/// were stopping). The dump writer is outside this process and cannot be told to skip a thread, so a dump
/// that failed for exactly that reason — a thread other than this process vanished mid-dump — is taken
/// again: the next enumeration no longer lists the thread that exited. Any other failure is reported as
/// before, and when every attempt fails the error names each attempt's reason.</para>
///
/// <para>🚨 <b>The fatal line can be CUT OFF the error, so its absence is not another cause.</b> The runtime hands
/// back at most 1023 characters of createdump's error text (measured on a CI shard, core #8409's run: the
/// <see cref="ServerErrorException"/> message was exactly 1023 characters after its type prefix and ended
/// mid-line, <c>ptrace(ATTACH, 2</c>). createdump writes one tolerated
/// <c>Problem suspending thread: ptrace(ATTACH, &lt;tid&gt;) FAILED No such process (3)</c> line for each thread
/// already gone before its attach, and it writes them BEFORE the line that fails the dump — so when a silo's
/// threads are stopping, a dozen of those lines push the fatal one past the cut, and the error the capture
/// sees names nothing but threads that exited. That text is evidence of the same race, never of a different
/// failure: a message made up ONLY of such lines for threads other than the process (its last line possibly
/// cut) is classified as a vanished thread and the dump is taken again. A message carrying any other line is
/// classified by that line alone, as before.</para>
///
/// <para>🚨 <b>"Written" is read off the FILE, never off the call.</b> The runtime reports a dump writer that
/// died on a SIGNAL as a success: on Unix it waits for <c>createdump</c> and answers
/// <c>!WIFEXITED(status) || WEXITSTATUS(status) == 0</c> (<c>PROCCreateCrashDump</c>, coreclr's
/// <c>pal/src/thread/process.cpp</c>), so a <c>createdump</c> killed mid-dump makes
/// <see cref="DiagnosticsClient.WriteDump(DumpType, string, bool)"/> return normally over no file, or over a
/// file it stopped writing part-way. Measured on a CI shard (core #8355): <c>createdump</c> printed
/// <c>Gathering state for process …</c> and nothing after it — not even the <c>Target process is alive</c>
/// line every one of its own exits prints — the call returned, and ClrMD then threw
/// <c>FileNotFoundException</c> for the dump that was never written. So after every write the file is
/// checked against its OWN headers (<see cref="EnsureWritten"/>): a missing or truncated dump is a named
/// failure of the capture, and nothing is ever read from it.</para>
///
/// <para><b>Naming how the writer died.</b> The runtime discards the signal that killed its dump writer, so a
/// reader built with <c>logDumpGeneration: true</c> asks the runtime to run <c>createdump --diag</c>: its
/// diagnostic lines go to the process's stdout and are flushed line by line, so they survive the writer's
/// death and the last step it reached is in the log beside the named failure. Off by default — a production capture stays quiet; the
/// real-dump tests turn it on, since that is where a dead writer has been seen (core #8355, #8358).</para>
/// </summary>
/// <param name="dacPath">The DAC to pin; by default the one beside this process's runtime.</param>
/// <param name="writeDump">Writes the dump to the given path; by default the runtime's own dump writer.</param>
/// <param name="logDumpGeneration">Whether the runtime's dump writer logs each step it takes (<c>createdump --diag</c>).</param>
internal sealed class BlockedThreadStacks(string? dacPath = null, Action<string>? writeDump = null, bool logDumpGeneration = false)
{
    /// <summary>
    /// How many dumps one capture may take when each earlier one failed because a thread exited during
    /// it. Each attempt costs one dump (about a second); the thread that voided a dump is gone from the next.
    /// </summary>
    internal const int MaxDumpAttempts = 3;

    /// <summary>
    /// The createdump failures that mean "a listed thread exited during the dump": its status file is
    /// gone (ENOENT, 2), or reading its registers finds no such thread (ESRCH, 3). Group <c>tid</c> is
    /// the thread — the process itself vanishing is a different failure and is never retried.
    /// </summary>
    private static readonly Regex VanishedThread = new(
        @"GetStatus fopen\(/proc/(?<tid>\d+)/status\) FAILED [^\r\n]*\(2\)"
        + @"|ptrace\(PTRACE_GETREGSET, (?<tid>\d+), NT_\w+\) FAILED [^\r\n]*\(3\)",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// createdump's tolerated line for a thread already gone before its attach (ESRCH, 3). Group <c>tid</c>
    /// is the thread.
    /// </summary>
    private static readonly Regex GoneBeforeAttach = new(
        @"^\[createdump\] Problem suspending thread: ptrace\(ATTACH, (?<tid>\d+)\) FAILED No such process \(3\)$",
        RegexOptions.CultureInvariant);

    /// <summary>The start every attach-failure line shares — what a line cut by the runtime's error buffer still shows.</summary>
    private const string AttachFailurePrefix = "[createdump] Problem suspending thread: ptrace(ATTACH, ";

    /// <summary>
    /// A COMPLETE attach-failure line, whatever its errno — never a cut one, so it is classified by what it
    /// says. Group <c>tid</c> is the thread.
    /// </summary>
    private static readonly Regex CompleteAttachFailure = new(
        @"^\[createdump\] Problem suspending thread: ptrace\(ATTACH, (?<tid>\d+)\) FAILED [^\r\n]*\(\d+\)$",
        RegexOptions.CultureInvariant);

    /// <summary>The thread id a cut attach-failure line still shows in full (its closing parenthesis survived the cut).</summary>
    private static readonly Regex VisibleAttachTid = new(
        @"^\[createdump\] Problem suspending thread: ptrace\(ATTACH, (?<tid>\d+)\)",
        RegexOptions.CultureInvariant);

    private readonly Action<string> dumpWriter = writeDump ?? (path => WriteDumpOfThisProcess(path, logDumpGeneration));

    /// <summary>Asks the runtime, over its diagnostic port, to write a Normal minidump of this process.</summary>
    /// <param name="path">Where the dump is written.</param>
    /// <param name="logDumpGeneration">Whether the dump writer logs each step it takes (<c>createdump --diag</c>).</param>
    internal static void WriteDumpOfThisProcess(string path, bool logDumpGeneration = false) =>
        new DiagnosticsClient(Environment.ProcessId).WriteDump(DumpType.Normal, path, logDumpGeneration);

    /// <summary>
    /// Whether <paramref name="failure"/> is the dump writer reporting that a thread OTHER than this
    /// process's main one exited while the dump was being taken — the one failure a fresh dump cures.
    /// </summary>
    /// <param name="failure">What writing the dump threw.</param>
    internal static bool IsVanishedThread(Exception failure) =>
        VanishedThread.Matches(failure.Message).Any(
            m => int.TryParse(m.Groups["tid"].Value, out var tid) && tid != Environment.ProcessId)
        || NamesOnlyThreadsGoneBeforeAttach(failure.Message);

    /// <summary>
    /// Whether <paramref name="message"/> consists ONLY of createdump's attach failures for threads other
    /// than this process that were already gone (see the class remarks: the line that failed the dump was cut
    /// off the error) — every complete line is one, and the last line is one or the CUT start of one. A last
    /// line that is a complete attach failure is never "cut": it is held to the full form like every other
    /// line, so another errno or the process's own id is not retried; nor is a cut line still showing the
    /// process's own id.
    /// </summary>
    /// <param name="message">The dump writer's error text.</param>
    private static bool NamesOnlyThreadsGoneBeforeAttach(string message)
    {
        var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        if (lines.Length == 0)
            return false;
        bool IsGoneThread(string line) =>
            GoneBeforeAttach.Match(line) is { Success: true } m
            && int.TryParse(m.Groups["tid"].Value, out var tid) && tid != Environment.ProcessId;
        bool IsCutAttachLine(string line) =>
            (line.StartsWith(AttachFailurePrefix, StringComparison.Ordinal)
                || AttachFailurePrefix.StartsWith(line, StringComparison.Ordinal))
            && !CompleteAttachFailure.IsMatch(line)
            && !(VisibleAttachTid.Match(line) is { Success: true } m
                && int.TryParse(m.Groups["tid"].Value, out var tid) && tid == Environment.ProcessId);
        var complete = lines[..^1];
        var last = lines[^1];
        return complete.Length > 0
            && complete.All(IsGoneThread)
            && (IsGoneThread(last) || IsCutAttachLine(last));
    }

    /// <summary>How many frames of a thread's stack are reported — the blocking frame is at the top.</summary>
    internal const int MaxFrames = 40;

    /// <summary>The DAC this process's runtime ships beside itself — the ONE DAC a capture may use.</summary>
    private readonly string dac = dacPath ?? Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(),
        OperatingSystem.IsWindows() ? "mscordaccore.dll"
        : OperatingSystem.IsMacOS() ? "libmscordaccore.dylib"
        : "libmscordaccore.so");

    private nint pinnedDac;

    /// <summary>
    /// The stacks of <paramref name="managedThreadIds"/>, keyed by managed thread id, read from ONE
    /// dump of this process. A thread no longer in the process (its leaf returned after all) is
    /// reported as such. Throws when the dump cannot be written or read — the caller reports why.
    /// Blocking: run it off any scheduler that matters.
    /// </summary>
    /// <param name="managedThreadIds">The managed thread ids whose stacks are wanted.</param>
    public IReadOnlyDictionary<int, string> Capture(IReadOnlyCollection<int> managedThreadIds)
        => Read((runtime, live) => (IReadOnlyDictionary<int, string>)managedThreadIds.Distinct().ToDictionary(
            id => id,
            id => runtime.Threads.FirstOrDefault(t => t.ManagedThreadId == id) is { } thread
                ? Format(thread, live)
                : "(no such thread in the dump — the leaf returned, or its thread ended, after the join expired)"));

    /// <summary>
    /// The stacks of every ThreadPool WORKER thread of this process, read from ONE dump — what a
    /// stalled pool's workers are standing in (MeshWeaver#5388, the <c>[POOLSTALL]</c> line). A worker
    /// is a thread the runtime marks <see cref="ClrThreadState.TS_TPWorkerThread"/>, or one whose
    /// outermost frames are the portable pool's worker loop — the second test covers a runtime that
    /// does not set the flag on its managed workers. Throws when the dump cannot be written or read.
    /// Blocking: run it off any scheduler that matters.
    /// </summary>
    /// <returns>One entry per worker: its frames, innermost first, one per line — at most <see cref="MaxFrames"/>, as before #5388's outer-frame change.</returns>
    public IReadOnlyList<string> CaptureThreadPoolWorkers() => CaptureThreadPool(MaxFrames).Workers;

    /// <summary>
    /// Every live managed thread's stack from ONE dump, split into the ThreadPool workers (as
    /// <see cref="CaptureThreadPoolWorkers"/>) and every other thread — the other threads are where a
    /// monitor the workers wait on may be held. Each stack is rendered to <paramref name="maxFrames"/>
    /// frames — by default <see cref="MaxStallFrames"/>, so the OUTER caller that led a worker into its
    /// blocking frame is in the reading (the 2026-11-07 capture, cut at 12 frames, named the gate but
    /// not its caller). The capture thread itself is left out. Throws when the dump cannot be written
    /// or read. Blocking: run it off any scheduler that matters.
    /// </summary>
    /// <param name="maxFrames">How many frames of each stack are rendered; never more than <see cref="MaxStallFrames"/>.</param>
    /// <returns>The workers' and the other threads' stacks, frames innermost first, one per line.</returns>
    public ThreadPoolStacks CaptureThreadPool(int maxFrames = MaxStallFrames)
    {
        var self = Environment.CurrentManagedThreadId;
        var shown = Math.Clamp(maxFrames, 1, MaxStallFrames);
        return Read((runtime, live) =>
        {
            // The WALK is bounded here, not only the rendering: Frames stops the stack enumeration
            // after MaxStallFrames, so a corrupt, looping walk ends.
            var threads = runtime.Threads
                .Where(thread => thread.IsAlive && thread.ManagedThreadId != self)
                .Select(thread => (thread, stack: Walk(thread, MaxStallFrames, live)))
                .Select(t => (t.thread, frames: t.stack.Frames, t.stack.Note))
                .Where(t => t.frames.Count > 0)
                .ToArray();
            bool IsWorker((ClrThread thread, IReadOnlyList<string> frames, string? note) t) =>
                t.thread.State.HasFlag(ClrThreadState.TS_TPWorkerThread)
                || t.frames.Any(frame => frame.Contains(PoolWorkerLoop, StringComparison.Ordinal));
            string Render((ClrThread thread, IReadOnlyList<string> frames, string? note) t) =>
                string.Join(Environment.NewLine, t.frames.Take(shown).Select(frame => "at " + frame)
                    .Concat(t.note is null ? [] : [t.note]));
            return new ThreadPoolStacks(
                threads.Where(IsWorker).Select(Render).ToArray(),
                threads.Where(t => !IsWorker(t)).Select(Render).ToArray());
        });
    }

    /// <summary>
    /// The most frames of any one thread a <c>[POOLSTALL]</c> capture walks and keeps: enough for a whole
    /// Rx chain down to the pool's worker loop. It bounds the stack WALK itself (a corrupt stack can loop),
    /// not the line's size — the line bounds that on its own (<c>ThreadPoolStall.MaxLineChars</c>).
    /// </summary>
    internal const int MaxStallFrames = 512;

    /// <summary>The portable ThreadPool's worker loop — on the outermost frames of every worker it runs.</summary>
    internal const string PoolWorkerLoop = "PortableThreadPool+WorkerThread";

    /// <summary>
    /// One dump of this process, read through the pinned DAC, and deleted once read. Internal so a test can
    /// read the raw ClrMD frames of the same dump the capture renders (<c>InternalsVisibleTo</c>).
    /// </summary>
    /// <typeparam name="T">What the read produces.</typeparam>
    /// <param name="read">Reads the dump's runtime; it must not keep the runtime past its return.</param>
    /// <returns>What <paramref name="read"/> produced.</returns>
    internal T Read<T>(Func<ClrRuntime, T> read) => Read((runtime, _) => read(runtime));

    /// <summary>As <see cref="Read{T}(Func{ClrRuntime, T})"/>, with the names the dump itself may lack.</summary>
    private T Read<T>(Func<ClrRuntime, LiveMethodNames, T> read)
    {
        // Pinned FIRST, and nothing is dumped without it: see PinDac.
        PinDac();
        var path = Path.Combine(Path.GetTempPath(), $"mw-stacks-{Environment.ProcessId}-{Guid.NewGuid():N}.dmp");
        try
        {
            WriteDump(path);
            EnsureWritten(path);
            using var target = DataTarget.LoadDump(path, OwnDumpOptions());
            if (target.ClrVersions.Length == 0)
                throw new InvalidOperationException($"the dump of process {Environment.ProcessId} carries no CLR runtime");
            // The PINNED DAC, by path — never ClrMD's own resolution, which may find another copy
            // (a symbol server, a file locator) that the pin does not hold and its unload would then
            // pull out from under every thread that ran it.
            using var runtime = CreateRuntime(target.ClrVersions[0]);
            using var live = new LiveMethodNames(target.DataReader, CreateRuntime);
            return read(runtime, live);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    /// <summary>
    /// The most entries of any one kind this reader accepts from a dump of its OWN process — far above
    /// anything a live process maps, so it is never the reason a capture fails.
    /// </summary>
    internal const int OwnDumpTableLimit = 4_000_000;

    /// <summary>
    /// 🚨 ClrMD's <see cref="DataTargetLimits"/> defaults are guards for UNTRUSTED dumps, and one of
    /// them is smaller than a busy portal. A Linux core carries one ELF program header per memory
    /// mapping, and ClrMD refuses more than 10,000: on memex-cloud 2026-12-10 18:29:59Z a 5 GiB
    /// replica's dump (540 MB, 14,392 program headers) was written — suspending the process for
    /// 6.7 s — and then refused unread (<c>InvalidDataException: … reports 14392 program headers, which
    /// exceeds the maximum of 10000</c>), so the <c>[POOLSTALL]</c> line paid the whole cost of the
    /// capture and could not name a single frame (#8827). This reader only ever opens the dump it has
    /// just written of this very process, so the count-of-entries guards are raised to a bound no live
    /// process reaches; the guards against a corrupt stack (<see cref="MaxStallFrames"/>) stay.
    /// </summary>
    /// <returns>The options this reader loads its own dumps with.</returns>
    internal static DataTargetOptions OwnDumpOptions() => new()
    {
        Limits = new DataTargetLimits
        {
            MaxElfProgramHeaders = OwnDumpTableLimit,
            MaxElfFileTableEntries = OwnDumpTableLimit,
            MaxMinidumpStreams = OwnDumpTableLimit,
            MaxThreads = OwnDumpTableLimit,
            MaxModules = OwnDumpTableLimit,
        },
    };

    /// <summary>
    /// Writes the dump, taking it again when a thread exited during it (see the class remarks). Each
    /// failed attempt's reason is kept, so a capture that still fails says why every dump failed.
    /// </summary>
    private void WriteDump(string path)
    {
        var failures = ImmutableList<Exception>.Empty;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                dumpWriter(path);
                // The runtime reports a createdump that aborted (a thread it meant to attach to had
                // exited — ptrace ATTACH "No such process") as a SUCCESS, with no file written and
                // no exception. That is the same race the catch below cures, so a fresh dump is
                // taken; a file that is there is returned and EnsureWritten still checks it whole.
                if (File.Exists(path))
                    return;
                failures = failures.Add(new InvalidOperationException(
                    $"the dump writer reported success but wrote no file at '{path}' (attempt {attempt})"));
                if (attempt >= MaxDumpAttempts)
                    throw new InvalidOperationException(
                        $"every one of {MaxDumpAttempts} dumps of process {Environment.ProcessId} ended without a file: "
                        + string.Join(" | ", failures.Select((f, i) => $"attempt {i + 1}: {f.Message.Trim()}")),
                        new AggregateException(failures));
            }
            catch (Exception ex) when (IsVanishedThread(ex))
            {
                failures = failures.Add(ex);
                if (File.Exists(path))
                    File.Delete(path);
                if (attempt >= MaxDumpAttempts)
                    throw new InvalidOperationException(
                        $"every one of {MaxDumpAttempts} dumps of process {Environment.ProcessId} failed because a thread "
                        + "exited while it was being taken: "
                        + string.Join(" | ", failures.Select((f, i) => $"attempt {i + 1}: {f.Message.Trim()}")),
                        new AggregateException(failures));
            }
        }
    }

    /// <summary>
    /// Throws, naming what is wrong, unless <paramref name="path"/> holds a WHOLE dump: the file exists and is
    /// at least as long as its own headers say it is (see the class remarks — the runtime reports a dump writer
    /// that died on a signal as a success). A format this check does not parse is held to existing.
    /// </summary>
    /// <param name="path">Where the dump was written.</param>
    internal static void EnsureWritten(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new InvalidOperationException(
                $"the runtime reported the dump of process {Environment.ProcessId} as written, but there is no file at "
                + $"'{path}': its dump writer (createdump) ended before writing it — a writer killed by a signal is reported "
                + "as a success by the runtime — so no stacks were read");
        long? described;
        try
        {
            described = DescribedLength(path);
        }
        catch (EndOfStreamException)
        {
            throw new InvalidOperationException(
                $"the dump at '{path}' is {file.Length} bytes and ends inside its own headers: its dump writer (createdump) "
                + "stopped writing it part-way — a writer killed by a signal is reported as a success by the runtime — so "
                + "no stacks were read");
        }
        if (described is { } length && file.Length < length)
            throw new InvalidOperationException(
                $"the dump at '{path}' is {file.Length} bytes but its own headers describe {length}: its dump writer "
                + "(createdump) stopped writing it part-way — a writer killed by a signal is reported as a success by the "
                + "runtime — so no stacks were read");
    }

    /// <summary>
    /// How long the dump at <paramref name="path"/> says it is: the furthest byte its headers place data at.
    /// Read for the two formats the runtime's dump writer produces on Unix — a 64-bit little-endian ELF core
    /// (Linux) and a 64-bit Mach-O core (macOS); <c>null</c> for any other format.
    /// </summary>
    /// <param name="path">The dump.</param>
    /// <returns>The length the headers describe, or <c>null</c> when the format is not one read here.</returns>
    /// <exception cref="EndOfStreamException">The file ends inside its own headers.</exception>
    internal static long? DescribedLength(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        using var reader = new BinaryReader(stream);
        Seek(stream, 0, 4);
        var magic = reader.ReadUInt32();
        return magic switch
        {
            ElfMagic => ElfLength(stream, reader),
            MachO64Magic => MachOLength(stream, reader),
            _ => null,
        };
    }

    /// <summary><c>\x7FELF</c>, read little-endian.</summary>
    private const uint ElfMagic = 0x464C457F;

    /// <summary><c>MH_MAGIC_64</c> of a little-endian 64-bit Mach-O file.</summary>
    private const uint MachO64Magic = 0xFEEDFACF;

    private static long? ElfLength(FileStream stream, BinaryReader reader)
    {
        // e_ident[EI_CLASS] = ELFCLASS64, e_ident[EI_DATA] = ELFDATA2LSB: the only shape read here.
        Seek(stream, 4, 2);
        if (reader.ReadByte() != 2 || reader.ReadByte() != 1)
            return null;
        Seek(stream, 0x20, 16);
        var phoff = reader.ReadInt64();
        var shoff = reader.ReadInt64();
        Seek(stream, 0x36, 8);
        var phentsize = reader.ReadUInt16();
        long phnum = reader.ReadUInt16();
        var shentsize = reader.ReadUInt16();
        long shnum = reader.ReadUInt16();
        var end = phoff + phnum * phentsize;
        if (shoff != 0)
        {
            // Both counts have an extended form that lives in section 0: e_shnum == 0 means the real
            // section count is its sh_size, e_phnum == PN_XNUM means the real program-header count is its
            // sh_info. (createdump writes exactly one section header, and only in the PN_XNUM case.)
            if (shnum == 0)
            {
                Seek(stream, shoff + 0x20, 8);
                shnum = reader.ReadInt64();
            }
            end = Math.Max(end, shoff + Math.Max(shnum, 1) * shentsize);
            if (phnum == 0xFFFF)
            {
                Seek(stream, shoff + 0x2C, 4);
                phnum = reader.ReadUInt32();
                end = Math.Max(end, phoff + phnum * phentsize);
            }
        }
        for (long i = 0; i < phnum; i++)
        {
            Seek(stream, phoff + i * phentsize + 0x08, 8);
            var offset = reader.ReadInt64();
            Seek(stream, phoff + i * phentsize + 0x20, 8);
            var fileSize = reader.ReadInt64();
            end = Math.Max(end, offset + fileSize);
        }
        return end;
    }

    private static long? MachOLength(FileStream stream, BinaryReader reader)
    {
        const uint segment64 = 0x19, note = 0x31;
        Seek(stream, 16, 8);
        var commands = reader.ReadUInt32();
        var commandBytes = reader.ReadUInt32();
        long end = 32 + commandBytes;
        long at = 32;
        for (var i = 0; i < commands; i++)
        {
            Seek(stream, at, 8);
            var command = reader.ReadUInt32();
            var size = reader.ReadUInt32();
            if (size < 8)
                return end;
            if (command == segment64)
            {
                Seek(stream, at + 40, 16);
                end = Math.Max(end, reader.ReadInt64() + reader.ReadInt64());
            }
            else if (command == note)
            {
                Seek(stream, at + 24, 16);
                end = Math.Max(end, reader.ReadInt64() + reader.ReadInt64());
            }
            at += size;
        }
        return end;
    }

    /// <summary>
    /// Positions the stream at <paramref name="offset"/> for a read of <paramref name="length"/> bytes, or
    /// reports the file as ending inside its headers — every header read goes through here, so a read past
    /// the end takes the one named path.
    /// </summary>
    private static void Seek(FileStream stream, long offset, int length)
    {
        if (offset < 0 || offset > stream.Length - length)
            throw new EndOfStreamException();
        stream.Position = offset;
    }

    /// <summary>
    /// The frames of one thread, innermost first, and — when they are not the runtime's own walk — what a
    /// reader has to know about them.
    ///
    /// <para>🚨 <b>A RUNNING thread can have no walkable stack.</b> The runtime's walk leaves native code
    /// through the transition frame a P/Invoke records. Some native leaves record none: a runtime helper
    /// (<c>Thread.SpinWait</c>), or a call marked <c>SuppressGCTransition</c> (a clock read). A thread caught
    /// inside one is read as its base <c>DebuggerU2MCatchHandlerFrame</c> alone, and the capture named no
    /// method at all. Measured: 24 of 24 captures of threads in those two states on Linux, and the CI shard
    /// that caught a <c>SpinWait.SpinUntil</c> there once. The registers and the stack memory are in the same
    /// dump, so where the walk names no managed method the frames are read from the frame pointers.</para>
    /// </summary>
    /// <param name="thread">The thread.</param>
    /// <param name="max">How many frames are read at most.</param>
    /// <param name="live">Names the methods the dump has no record of.</param>
    private static (IReadOnlyList<string> Frames, string? Note) Walk(ClrThread thread, int max, LiveMethodNames live)
    {
        var walked = thread.EnumerateStackTrace().Take(max).ToArray();
        // No frame at all is a thread that is not in managed code; a method is a walk that worked.
        if (walked.Length == 0 || walked.Any(frame => frame.Kind == ClrStackFrameKind.ManagedMethod))
            return (walked.Select(RenderFrame).ToArray(), null);
        var recovered = FramesFromFramePointers(thread, max, live);
        var lookup = live.Failure is { } failure
            ? $"{Environment.NewLine}   (the running process could not be asked for the names the dump lacks: {failure})"
            : "";
        return recovered is { Count: > 0 }
            ? (recovered, RecoveredNote + lookup)
            : (walked.Select(RenderFrame).ToArray(), NoMethodNote(registersRead: recovered is not null) + lookup);
    }

    /// <summary>Printed under frames read from the frame pointers.</summary>
    internal const string RecoveredNote =
        "(read from the thread's frame pointers: it was running native code the runtime's walk cannot leave; "
        + "native frames are left out, and the innermost managed caller can be missing)";

    /// <summary>Printed when neither the walk nor the frame pointers named a managed method.</summary>
    internal const string UnwalkableNote =
        "(no managed method could be read: the thread is in native code the runtime's walk cannot leave, "
        + "and its frame pointers lead to none)";

    /// <summary>
    /// Printed when the walk named no managed method and the registers could not be read, so no frame pointer
    /// was followed. It is not <see cref="UnwalkableNote"/>: that one sends the reader after a broken chain.
    /// </summary>
    internal const string UnreadRegistersNote =
        "(no managed method could be read: the thread is in native code the runtime's walk cannot leave, "
        + "and its registers could not be read (they are not in the dump, or this architecture is not covered), "
        + "so its frame pointers were not followed)";

    /// <summary>
    /// The managed frames <paramref name="thread"/>'s registers and stack memory lead to, or <c>null</c> when
    /// the registers could not be read and nothing was followed.
    /// </summary>
    private static IReadOnlyList<string>? FramesFromFramePointers(ClrThread thread, int max, LiveMethodNames live)
    {
        var runtime = thread.Runtime;
        var reader = runtime.DataTarget.DataReader;
        if (ReadRegisters(reader.Architecture, (flags, context) => reader.GetThreadContext(thread.OSThreadId, flags, context))
            is not { } registers)
            return null;
        return FramesFromFramePointers(
            registers.StackPointer,
            registers.FramePointer,
            registers.Link,
            address => reader.ReadPointer(address, out var value) ? value : null,
            // A return address is the instruction AFTER the call, which can be past the method's end.
            returnAddress => returnAddress == 0
                ? null
                : runtime.GetMethodByInstructionPointer(returnAddress - 1)?.Signature ?? live.At(returnAddress - 1),
            max);
    }

    /// <summary>
    /// The registers a thread's frames start from, or <c>null</c> when the dump does not give them: an
    /// architecture whose context layout is not known here, or a thread whose context the dump lacks.
    /// </summary>
    /// <param name="architecture">The architecture of the dump.</param>
    /// <param name="readContext">Fills the buffer with the thread's context for these flags, or answers <c>false</c>.</param>
    internal static (ulong StackPointer, ulong FramePointer, ulong Link)? ReadRegisters(
        Architecture architecture, Func<uint, byte[], bool> readContext)
    {
        // Where the thread context keeps the registers, and the CONTEXT_FULL flags that ask for them
        // (winnt.h's CONTEXT, which the runtime uses on every OS).
        var layout = architecture switch
        {
            Architecture.X64 => (Size: 1232, Flags: 0x10000Bu, StackPointer: 0x98, FramePointer: 0xA0, Link: -1),
            Architecture.Arm64 => (Size: 912, Flags: 0x400007u, StackPointer: 0x100, FramePointer: 0xF0, Link: 0xF8),
            _ => default,
        };
        if (layout.Size == 0)
            return null;
        var context = new byte[layout.Size];
        if (!readContext(layout.Flags, context))
            return null;
        ulong Register(int offset) => BitConverter.ToUInt64(context, offset);
        return (Register(layout.StackPointer), Register(layout.FramePointer), layout.Link < 0 ? 0 : Register(layout.Link));
    }

    /// <summary>What is printed under a thread whose walk named no managed method and whose recovery found none.</summary>
    /// <param name="registersRead">Whether the thread's registers were read, so its frame pointers were followed.</param>
    internal static string NoMethodNote(bool registersRead) => registersRead ? UnwalkableNote : UnreadRegistersNote;

    /// <summary>How many words above the stack pointer are searched for a frame record when the chain is broken.</summary>
    internal const int MaxScannedWords = 8192;

    /// <summary>
    /// The managed methods a chain of frame records leads to, innermost first. A record is the caller's
    /// frame pointer followed by the return address, the shape managed code and the runtime both keep on x64
    /// and arm64. A native leaf may use the frame-pointer register for something else; the chain then breaks
    /// at once, and the first record above the stack pointer whose return address is managed starts it
    /// instead. A chain that ENDS (a zero frame pointer) is whole, and nothing is searched: a leftover record
    /// in a native frame must not be reported as a stack.
    /// </summary>
    /// <param name="stackPointer">The thread's stack pointer.</param>
    /// <param name="framePointer">The thread's frame-pointer register.</param>
    /// <param name="link">The return address held in a register (arm64), or 0.</param>
    /// <param name="read">The word at an address, or <c>null</c> when the dump does not hold it.</param>
    /// <param name="method">The managed method a return address is in, or <c>null</c>.</param>
    /// <param name="max">How many frames are read at most, native ones included.</param>
    internal static IReadOnlyList<string> FramesFromFramePointers(
        ulong stackPointer, ulong framePointer, ulong link,
        Func<ulong, ulong?> read, Func<ulong, string?> method, int max)
    {
        const ulong word = 8;
        // The return address of the record the frames start from.
        var firstReturn = 0UL;
        (ImmutableList<string> Frames, bool Whole) Follow(ulong record)
        {
            firstReturn = read(record + word) ?? 0;
            var frames = ImmutableList<string>.Empty;
            for (var i = 0; i < max; i++)
            {
                if (record == 0)
                    return (frames, true);
                if (record < stackPointer || record % word != 0
                    || read(record) is not { } next || read(record + word) is not { } returnAddress)
                    return (frames, false);
                if (method(returnAddress) is { } name)
                    frames = frames.Add(name);
                // The caller's record is always further up the stack; anything else is a corrupt chain.
                if (next != 0 && next <= record)
                    return (frames, false);
                record = next;
            }
            return (frames, true);
        }

        var (found, whole) = Follow(framePointer);
        for (var i = 0; found.IsEmpty && !whole && i < MaxScannedWords; i++)
        {
            var candidate = stackPointer + (ulong)i * word;
            if (read(candidate) is not { } next)
                break;
            if (next > candidate && read(candidate + word) is { } returnAddress && method(returnAddress) is not null)
                found = Follow(candidate).Frames;
        }

        // The register still names the innermost caller when the leaf made no call of its own. When the
        // leaf saved it, the first record holds the same address, and it is not a second frame.
        return link != 0 && method(link) is { } caller && firstReturn != link
            ? found.Insert(0, caller).Take(max).ToArray()
            : found;
    }

    /// <summary>
    /// One frame as the capture prints it: a managed method by its signature, a RUNTIME frame (a
    /// transition into native code — <c>InlinedCallFrame</c>, a helper frame) by its frame name alone.
    ///
    /// <para>🚨 <b>Why a runtime frame never prints the method ClrMD attaches to it.</b> Whether ClrMD can
    /// name the P/Invoke behind an <c>InlinedCallFrame</c> depends on which CODE VERSION of the calling
    /// method the thread entered, not on what it waits for: ReadyToRun code leaves the frame without a
    /// method, and the same method re-jitted at tier 1 records one. Measured in one process with six
    /// threads looping <c>Thread.Sleep</c>: the first captures read every sleeper as
    /// <c>InlinedCallFrame</c>, every capture after <c>WaitSubsystem+ThreadWaitInfo.Wait</c> tiered up read
    /// <c>Interop+Sys.&lt;LowLevelMonitor_TimedWait&gt;g____PInvoke|70_0(IntPtr, Int32)</c> for the very same
    /// wait, and with <c>DOTNET_TieredCompilation=0</c> every capture read <c>InlinedCallFrame</c>. Printing
    /// the attached method therefore split workers standing in ONE wait into two <c>[POOLSTALL]</c> shapes
    /// whenever their calls straddled a tier-up (core #8324's CI run: ×3 and ×1 for four parked sleepers).
    /// The frame below it — the managed caller — names where the thread is either way.</para>
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <returns>How the capture prints it.</returns>
    internal static string RenderFrame(ClrStackFrame frame) =>
        frame.Kind == ClrStackFrameKind.Runtime
            ? frame.FrameName ?? frame.Kind.ToString()
            : frame.Method?.Signature ?? frame.FrameName ?? frame.Kind.ToString();

    /// <summary>
    /// The runtime of the dump, read through the pinned DAC. 🚨 On Linux a <see cref="DumpType.Normal"/>
    /// minidump does not carry the version resource of <c>libcoreclr.so</c> — ClrMD reads the dump's
    /// runtime version as <c>0.0</c> and its DAC check then refuses the matching DAC
    /// (<c>Mismatched dac. Dac version: 10.0.…, expected: 0.0.</c> — measured on the CI shard and in a
    /// <c>dotnet/sdk:10.0</c> container; macOS dumps carry the version). Where the version IS readable,
    /// ClrMD's own check stands. Where it is not, the identity is proven another way: the dump is of
    /// THIS process, so the runtime it names must be loaded from the very directory the pinned DAC
    /// sits in — the DAC that runtime ships with. Any other directory is refused, never guessed.
    /// </summary>
    private ClrRuntime CreateRuntime(ClrInfo clr)
    {
        if (clr.Version != default(Version) && clr.Version != new Version(0, 0))
            return clr.CreateRuntime(dac);
        var runtimeDirectory = Path.GetDirectoryName(clr.ModuleInfo.FileName);
        var dacDirectory = Path.GetDirectoryName(dac);
        if (string.IsNullOrEmpty(runtimeDirectory)
            || !string.Equals(Path.GetFullPath(runtimeDirectory), Path.GetFullPath(dacDirectory!),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"the dump does not carry its runtime's version, and its runtime '{clr.ModuleInfo.FileName}' is not "
                + $"loaded from the directory of the pinned DAC '{dac}' — the DAC cannot be proven to match, so the "
                + "stacks are not read");
        return clr.CreateRuntime(dac, ignoreMismatch: true);
    }

    private static string Format(ClrThread thread, LiveMethodNames live)
    {
        var (frames, note) = Walk(thread, MaxFrames + 1, live);
        if (frames.Count == 0)
            return "(no managed frame on the thread — it is in native code or between managed calls)";
        var shown = frames.Take(MaxFrames).Select(f => "   at " + f);
        return Environment.NewLine + string.Join(Environment.NewLine, shown)
               + (frames.Count > MaxFrames ? $"{Environment.NewLine}   … (deeper frames omitted)" : "")
               + (note is null ? "" : $"{Environment.NewLine}   {note}");
    }

    /// <summary>
    /// Takes the process-lifetime reference on the runtime's own DAC, or REFUSES the capture. A host
    /// without a local DAC (trimmed / self-contained) must not let ClrMD resolve one elsewhere: that
    /// copy would be loaded without the pin, and its unload would crash every thread that ran it on
    /// exit (review of #7584). The caller reports the refusal per leaf.
    /// </summary>
    private void PinDac()
    {
        if (pinnedDac != 0)
            return;
        if (!File.Exists(dac))
            throw new InvalidOperationException(
                $"no DAC at '{dac}' to pin — the stacks are not read, because a DAC ClrMD resolved elsewhere "
                + "would be unloaded under the threads that ran it");
        pinnedDac = NativeLibrary.Load(dac);
    }
}
