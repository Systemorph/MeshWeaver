using System;
using System.IO;
using MeshWeaver.Connection.Orleans;
using Microsoft.Diagnostics.Runtime;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 #8827: the <c>[POOLSTALL]</c> capture on memex-cloud 2026-12-10 18:29:59Z wrote a 540 MB dump of a
/// 5 GiB replica — suspending it for 6.7 s — and then could not read it: <c>InvalidDataException: ELF file
/// '…' reports 14392 program headers, which exceeds the maximum of 10000.</c> A Linux core carries one
/// program header per memory mapping, and ClrMD's default <see cref="DataTargetLimits"/> are guards for
/// UNTRUSTED dumps. The reader opens only the dump it has just written of its own process, so it loads it
/// with <see cref="BlockedThreadStacks.OwnDumpOptions"/>.
///
/// <para>The core here is synthetic and minimal — an ELF header and 14,392 empty (<c>PT_NULL</c>) program
/// headers, the count measured in production — so the test needs no 5 GiB process to reproduce the limit.
/// The negative control loads the same file with ClrMD's defaults and must hit the production error.</para>
/// </summary>
public class OwnDumpProgramHeaderLimitTest
{
    /// <summary>The program-header count of the dump that was refused in production.</summary>
    private const ushort MeasuredProgramHeaders = 14_392;

    [Fact]
    public void AnOwnDumpWithMoreMappingsThanClrMdsDefaultGuard_IsRead()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mw-elf-limit-{Guid.NewGuid():N}.core");
        try
        {
            WriteMinimalElfCore(path, MeasuredProgramHeaders);

            var withDefaults = Record.Exception(() => Load(path, options: null));
            withDefaults.Should().BeOfType<InvalidDataException>(
                "ClrMD's default guard refuses this many program headers — the production failure; it was: {0}",
                withDefaults?.ToString() ?? "no exception");
            withDefaults!.Message.Should().Contain("program headers");

            var withOwnOptions = Record.Exception(() => Load(path, BlockedThreadStacks.OwnDumpOptions()));
            (withOwnOptions is InvalidDataException { Message: var m } && m.Contains("program headers"))
                .Should().BeFalse("the reader's own-dump options must not refuse the measured mapping count; it threw: {0}",
                    withOwnOptions?.ToString() ?? "nothing");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheOwnDumpLimitsSitAboveTheMeasuredCount()
    {
        var limits = BlockedThreadStacks.OwnDumpOptions().Limits;
        limits.MaxElfProgramHeaders.Should().BeGreaterThan(MeasuredProgramHeaders * 100);
        limits.MaxElfFileTableEntries.Should().BeGreaterThan(MeasuredProgramHeaders * 100);
    }

    /// <summary>Opens the dump and touches what a capture touches first: the runtimes it carries.</summary>
    private static void Load(string path, DataTargetOptions? options)
    {
        using var target = DataTarget.LoadDump(path, options);
        _ = target.ClrVersions.Length;
        _ = target.DataReader.EnumerateModules();
    }

    /// <summary>A little-endian ELF64 core (x86-64) with <paramref name="count"/> PT_NULL program headers.</summary>
    private static void WriteMinimalElfCore(string path, ushort count)
    {
        const int ehsize = 64, phentsize = 56;
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var w = new BinaryWriter(stream);
        w.Write(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0 });
        w.Write(new byte[8]);           // e_ident padding
        w.Write((ushort)4);             // e_type = ET_CORE
        w.Write((ushort)62);            // e_machine = EM_X86_64
        w.Write(1u);                    // e_version
        w.Write(0UL);                   // e_entry
        w.Write((ulong)ehsize);         // e_phoff
        w.Write(0UL);                   // e_shoff
        w.Write(0u);                    // e_flags
        w.Write((ushort)ehsize);        // e_ehsize
        w.Write((ushort)phentsize);     // e_phentsize
        w.Write(count);                 // e_phnum
        w.Write((ushort)0);             // e_shentsize
        w.Write((ushort)0);             // e_shnum
        w.Write((ushort)0);             // e_shstrndx
        w.Write(new byte[phentsize * count]); // PT_NULL headers
    }
}
