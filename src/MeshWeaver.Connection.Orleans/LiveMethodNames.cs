using System.Runtime.InteropServices;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Runtime;
using Microsoft.Win32.SafeHandles;

namespace MeshWeaver.Connection.Orleans;

/// <summary>
/// Names a method by a code address in THIS process, for the frames whose method a dump of this process
/// cannot name (<see cref="BlockedThreadStacks"/>).
///
/// <para>🚨 <b>Why the dump is not enough.</b> A <see cref="DumpType.Normal"/> minidump carries the runtime's
/// records of the methods the dump writer met on its own walk of each stack. For a thread inside a native
/// leaf with no transition frame that walk stops where ClrMD's does, so the JIT-compiled caller of the leaf —
/// the frame the report is for — is in the stack memory as an address while its method record is missing,
/// unless some other thread stood in it. Measured: 33 of 37 captures of one such thread could not name it.</para>
///
/// <para>Compiled code stays where it is, so the running runtime still has the record. It is read through the
/// same pinned DAC over this process's own memory, by calls that fail on an unmapped address instead of
/// faulting. Nothing is suspended, and only code addresses are looked up, never a stack. An address that
/// cannot be named stays unnamed. Opened on the first question, so a capture the dump answers alone costs
/// nothing.</para>
/// </summary>
/// <param name="dump">The dump's reader: the module list and the platform are taken from it.</param>
/// <param name="createRuntime">Opens a runtime through the pinned DAC.</param>
internal sealed class LiveMethodNames(IDataReader dump, Func<ClrInfo, ClrRuntime> createRuntime) : IDisposable
{
    private OwnMemoryReader? memory;
    private DataTarget? target;
    private ClrRuntime? runtime;
    private bool opened;

    /// <summary>Why the first lookup that failed did, or <c>null</c>; an address that is no method's is not a failure.</summary>
    public string? Failure { get; private set; }

    /// <summary>The method compiled at <paramref name="address"/>, or <c>null</c> when it cannot be named.</summary>
    /// <param name="address">An address inside the method's code.</param>
    public string? At(ulong address)
    {
        try
        {
            return Open()?.GetMethodByInstructionPointer(address)?.Signature;
        }
        // The name is an addition to a stack that is already read: whatever keeps this process's memory
        // from being read, the capture keeps what the dump gave, and prints why under the stack.
        catch (Exception ex)
        {
            Failure ??= $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    private ClrRuntime? Open()
    {
        if (opened)
            return runtime;
        opened = true;
        if (!OwnMemoryReader.IsSupported)
            throw new PlatformNotSupportedException("reading this process's own memory is implemented for Linux and macOS");
        memory = new OwnMemoryReader(dump);
        target = new DataTarget(memory, BlockedThreadStacks.OwnDumpOptions());
        return runtime = target.ClrVersions.Length == 0
            ? throw new InvalidOperationException("no runtime was found in this process's modules")
            : createRuntime(target.ClrVersions[0]);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        runtime?.Dispose();
        target?.Dispose();
        memory?.Dispose();
    }

    /// <summary>The dump's reader with every memory read answered from this process instead.</summary>
    private sealed class OwnMemoryReader(IDataReader dump) : IDataReader, IDisposable
    {
        /// <summary>The systems the portal and its tests capture on with no unwinder of their own for native code.</summary>
        public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

        private readonly SafeFileHandle? file =
            OperatingSystem.IsLinux() ? File.OpenHandle("/proc/self/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;

        public string DisplayName => $"process {Environment.ProcessId}";
        public bool IsThreadSafe => true;
        public OSPlatform TargetPlatform => dump.TargetPlatform;
        public Architecture Architecture => dump.Architecture;
        public int ProcessId => dump.ProcessId;
        public int PointerSize => dump.PointerSize;
        public IEnumerable<ModuleInfo> EnumerateModules() => dump.EnumerateModules();

        /// <summary>No thread is read here: a running thread's registers mean nothing once they are read.</summary>
        public bool GetThreadContext(uint threadID, uint contextFlags, Span<byte> context) => false;

        public void FlushCachedData()
        {
        }

        public int Read(ulong address, Span<byte> buffer)
        {
            if (buffer.IsEmpty || address == 0 || address > long.MaxValue - (ulong)buffer.Length)
                return 0;
            if (file is null)
                return mach_vm_read_overwrite(task_self_trap(), address, (ulong)buffer.Length,
                    ref MemoryMarshal.GetReference(buffer), out var read) == 0
                    ? (int)read
                    : 0;
            try
            {
                return RandomAccess.Read(file, buffer, (long)address);
            }
            catch (IOException)
            {
                return 0; // not mapped
            }
        }

        public bool Read<T>(ulong address, out T value) where T : unmanaged
        {
            value = default;
            return Read(address, MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1))) == Marshal.SizeOf<T>();
        }

        public T Read<T>(ulong address) where T : unmanaged => Read<T>(address, out var value) ? value : default;

        public bool ReadPointer(ulong address, out ulong value) => Read(address, out value);

        public ulong ReadPointer(ulong address) => Read<ulong>(address);

        public void Dispose() => file?.Dispose();

        [DllImport("libSystem.dylib")]
        private static extern uint task_self_trap();

        [DllImport("libSystem.dylib")]
        private static extern int mach_vm_read_overwrite(uint task, ulong address, ulong size, ref byte data, out ulong read);
    }
}
