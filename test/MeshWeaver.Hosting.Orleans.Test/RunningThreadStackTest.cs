using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using MeshWeaver.Connection.Orleans;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 A thread that is RUNNING, not waiting, keeps its stack in the capture. Some native leaves record no
/// transition frame (a runtime helper such as <c>Thread.SpinWait</c>, a <c>SuppressGCTransition</c> call
/// such as a clock read). The runtime's walk cannot leave them, and the capture printed
/// <c>DebuggerU2MCatchHandlerFrame</c> and no method. On a CI shard a spinning leaf was caught there once
/// and <c>IoPoolSiloTeardownTest</c> went red; these threads are there practically all the time.
/// </summary>
[Collection(nameof(ProcessDumping))]
public class RunningThreadStackTest
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private int running;
    private int release;
    private long clock;

    /// <summary>Spinning in the runtime's own helper, and reading the clock: the two kinds of leaf, one real dump.</summary>
    [Fact]
    public void AThreadRunningInANativeLeafWithNoTransitionFrame_IsReportedWithItsManagedCaller()
    {
        var spinning = new Thread(SpinningInTheRuntimeHelper) { IsBackground = true, Name = "spinning" };
        var reading = new Thread(ReadingTheClock) { IsBackground = true, Name = "reading the clock" };
        try
        {
            spinning.Start();
            reading.Start();
            SpinWait.SpinUntil(() => Volatile.Read(ref running) == 2, Budget)
                .Should().BeTrue("precondition: both threads run in their leaf before the capture");

            var captured = new BlockedThreadStacks(logDumpGeneration: true)
                .Capture([spinning.ManagedThreadId, reading.ManagedThreadId]);

            captured[spinning.ManagedThreadId].Should().Contain(nameof(SpinningInTheRuntimeHelper),
                "a thread inside a runtime helper still has the caller the report is for");
            captured[reading.ManagedThreadId].Should().Contain(nameof(ReadingTheClock),
                "a thread inside a clock read still has the caller the report is for")
                .And.NotContain("could not be asked", "the lookup in the running process works on this system");
        }
        finally
        {
            Volatile.Write(ref release, 1);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SpinningInTheRuntimeHelper()
    {
        Interlocked.Increment(ref running);
        while (Volatile.Read(ref release) == 0)
            Thread.SpinWait(10_000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReadingTheClock()
    {
        Interlocked.Increment(ref running);
        while (Volatile.Read(ref release) == 0)
            clock += DateTime.UtcNow.Ticks;
    }

    // A stack drawn as memory: addresses are 8 apart, a return address of 100 + n is in managed method "Mn".
    private static string? Method(ulong returnAddress) => returnAddress is > 100 and < 200 ? $"M{returnAddress - 100}" : null;

    private static string Recover(
        Dictionary<ulong, ulong> memory, ulong framePointer, ulong link = 0, int max = 40) =>
        string.Join(" < ", BlockedThreadStacks.FramesFromFramePointers(0x1000, framePointer, link,
            address => memory.TryGetValue(address, out var value) ? value : null, Method, max));

    [Fact]
    public void TheChain_IsReadInnermostFirst_AndNativeFramesAreLeftOut()
    {
        var memory = new Dictionary<ulong, ulong>
        {
            [0x1010] = 0x1040, [0x1018] = 101,
            [0x1040] = 0x1080, [0x1048] = 900,
            [0x1080] = 0, [0x1088] = 102,
        };
        Recover(memory, 0x1010).Should().Be("M1 < M2");
        Recover(memory, 0x1010, link: 107).Should().Be("M7 < M1 < M2",
            "a leaf that made no call keeps its caller in the link register only");
        Recover(memory, 0x1010, link: 101).Should().Be("M1 < M2",
            "a caller the leaf saved in its record is one frame, not two");
        Recover(memory, 0x1010, max: 1).Should().Be("M1");
    }

    [Fact]
    public void AFramePointerUsedForSomethingElse_IsReplacedByTheFirstManagedRecordAboveTheStackPointer()
    {
        var memory = Enumerable.Range(0, 16).ToDictionary(i => 0x1000 + (ulong)i * 8, _ => 7UL);
        memory[0x1030] = 0x1060;
        memory[0x1038] = 103;
        memory[0x1060] = 0;
        memory[0x1068] = 104;
        Recover(memory, 0xDEAD).Should().Be("M3 < M4");
        Recover(memory, 0xDEAD, link: 103).Should().Be("M3 < M4", "the record the search found holds the link register's caller");
        Recover(memory, 0xDEAD, link: 107).Should().Be("M7 < M3 < M4");
    }

    [Fact]
    public void AWholeChainWithNoManagedFrame_IsNotReplacedByALeftoverRecord()
    {
        var memory = new Dictionary<ulong, ulong>
        {
            [0x1000] = 0x1020, [0x1008] = 105, // left over from an earlier call, inside a native frame
            [0x1010] = 0x1020, [0x1018] = 900,
            [0x1020] = 0, [0x1028] = 901,
        };
        Recover(memory, 0x1010).Should().BeEmpty();
    }

    [Fact]
    public void ACorruptChain_Ends()
    {
        var memory = new Dictionary<ulong, ulong> { [0x1010] = 0x1010, [0x1018] = 106 };
        Recover(memory, 0x1010).Should().Be("M6", "a record that points to itself is followed once");
    }

    [Fact]
    public void RegistersTheDumpDoesNotGive_AreNotReportedAsABrokenChain()
    {
        BlockedThreadStacks.ReadRegisters(Architecture.X86, (_, _) => true)
            .Should().BeNull("the context layout of this architecture is not known");
        BlockedThreadStacks.ReadRegisters(Architecture.X64, (_, _) => false)
            .Should().BeNull("the dump lacks the thread's context");
        BlockedThreadStacks.ReadRegisters(Architecture.Arm64, (_, _) => true)
            .Should().NotBeNull("the context was read");

        BlockedThreadStacks.NoMethodNote(registersRead: false)
            .Should().Contain("registers could not be read").And.NotContain("lead to none");
        BlockedThreadStacks.NoMethodNote(registersRead: true).Should().Contain("lead to none");
    }
}
