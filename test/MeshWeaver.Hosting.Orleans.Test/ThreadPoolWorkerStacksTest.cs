using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using MeshWeaver.Connection.Orleans;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 The <c>[POOLSTALL]</c> capture (MeshWeaver#5388) must NAME the frame the ThreadPool's workers are
/// held in. The reproduction parks real pool workers inside one known method — the shape of a stalled
/// pool: workers that do not return — and the capture, read from a real dump of this process, has to
/// return exactly those workers standing in that method, rendered as one group naming it. The negative control takes the same capture with
/// nothing parked and must not find the method at all, so the positive reading cannot be an artefact of
/// the reader.
/// </summary>
[Collection(nameof(ProcessDumping))]
public class ThreadPoolWorkerStacksTest
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    /// <summary>How many pool workers the reproduction holds.</summary>
    private const int Held = 4;

    private int parked;
    private int left;
    private int release;
    private readonly Thread?[] parkedThreads = new Thread?[Held];

    // Per parked slot: who may still interrupt it. The test interrupts ONLY a slot it claimed while the
    // worker was asleep, and a worker that finds its slot claimed takes that interrupt before it leaves —
    // so no interrupt is ever left armed on a pooled thread (a later test's blocking call would throw it).
    private const int SlotEmpty = 0, SlotAsleep = 1, SlotClaimed = 2, SlotLeaving = 3;
    private readonly int[] slotState = new int[Held];

    [Fact]
    public void AStalledPool_TheCaptureNamesTheFrameItsWorkersAreHeldIn()
    {
        try
        {
            for (var i = 0; i < Held; i++)
                ThreadPool.UnsafeQueueUserWorkItem(_ => HeldInTheParkedLeaf(), null);
            // Parked means SLEEPING in the leaf, not merely arrived: a worker counted but not yet in
            // Thread.Sleep would be captured in another frame and split the group (core #8272 run).
            SpinWait.SpinUntil(() => Volatile.Read(ref parked) == Held && AllParkedThreadsAsleep(), Budget)
                .Should().BeTrue("the reproduction needs {0} pool workers asleep in the leaf before it captures", Held);

            // 🚨 WaitSleepJoin is NOT "in the wait": on Unix the managed wait subsystem sets it
            // (ThreadWaitInfo.Wait → SetWaitSleepJoinState) BEFORE it acquires the thread's wait monitor and
            // calls into the OS, so a worker can read WaitSleepJoin while still executing managed code. The
            // exact signal is the capture itself: a worker whose innermost captured frame is a runtime
            // transition frame has left managed code for its native wait. A capture that catches one still
            // on its way is not the subject — the next one is read instead.
            var reader = LoggingReader();
            var held = Array.Empty<string>();
            SpinWait.SpinUntil(() =>
                {
                    held = reader.CaptureWorkerStacks()
                        .Where(stack => stack.Contains(nameof(HeldInTheParkedLeaf), StringComparison.Ordinal))
                        .ToArray();
                    return held.Length == Held && held.All(InItsNativeWait);
                }, Budget)
                .Should().BeTrue("a capture must find {0} parked workers each inside its native wait; the last one read:{1}{2}",
                    Held, Environment.NewLine, string.Join(Environment.NewLine + "--" + Environment.NewLine, held));
            held.Should().HaveCount(Held, "every parked worker is a ThreadPool worker standing in the parked leaf");

            // Only the captured parked-worker subset is rendered: the rest of this test process's pool
            // (idle workers, other tests' work) is not under the test's control, so group ORDER over the
            // whole capture is pinned with controlled inputs in ThreadPoolStallTest instead.
            var reading = ProcessLiveness.Read(
                new ProcessLivenessSample(1, TimeSpan.FromSeconds(10), 0, 0, 0, TimeSpan.Zero, 0, true, Held, 0, 1_000),
                new ProcessLivenessSample(2, TimeSpan.FromSeconds(20), 0, 0, 0, TimeSpan.Zero, 0, true, Held, 20_335, 1_000),
                TimeSpan.FromSeconds(10));
            var line = ThreadPoolStall.Describe(reading, held, null);
            var group = line.Split("  ×", StringSplitOptions.None)[1];
            // 🚨 The split this guards against has been seen twice ("3:" in #9213, "2:" in #9575) and both
            // reports carried only the largest group, so which frame differed between the parked workers was
            // never read. A failure prints the whole line AND every captured stack, so the next one names it.
            group.Should().StartWith($"{Held}:",
                "the parked workers share one stack shape; the line was:{0}{1}{0}and the {2} captured stacks were:{0}{3}",
                Environment.NewLine, line, Held, string.Join(Environment.NewLine + "--" + Environment.NewLine, held));
            group.Should().Contain(nameof(HeldInTheParkedLeaf), "the group names the frame that held the workers");
        }
        finally
        {
            // Released, and every parked worker seen to LEAVE the leaf, so the negative control
            // (or any later capture) can never find one of these still standing in it.
            for (var i = 0; i < parkedThreads.Length; i++)
                if (Interlocked.CompareExchange(ref slotState[i], SlotClaimed, SlotAsleep) == SlotAsleep)
                    Volatile.Read(ref parkedThreads[i])?.Interrupt();
            SpinWait.SpinUntil(() => Volatile.Read(ref left) == Volatile.Read(ref parked), Budget);
        }
    }

    /// <summary>How far below the outer caller the contended lock sits — deeper than the 12 frames a group is keyed by.</summary>
    private const int Depth = 20;

    /// <summary>The outer caller's frame as ClrMD renders it — precise, so no other frame can match it.</summary>
    private const string OuterFrame = nameof(ThreadPoolWorkerStacksTest) + "." + nameof(OuterCaller) + "(";

    private readonly object gate = new();
    private int holding;
    private int waiting;
    private int waitersDone;

    /// <summary>
    /// 🚨 The 2026-11-07 capture (MeshWeaver#5388) named the Rx gate ≥13 workers waited on and cut every
    /// stack at 12 frames, so neither the OUTER caller that led them there nor the thread holding the
    /// gate was in the line. This reproduces that shape in a real dump: pool workers enter
    /// <see cref="OuterCaller"/>, recurse <see cref="Depth"/> frames, and wait on a monitor that a
    /// dedicated NON-pool thread holds inside the same lock-site method. The line must name the outer
    /// caller (more than <see cref="ThreadPoolStall.FramesPerGroup"/> frames below the blocking frame, so
    /// a 12-frame line cannot contain it — asserted in the test, the structural negative control) and
    /// the holder thread standing in <see cref="HolderLeaf"/>, which is not a pool worker at all.
    /// </summary>
    [Fact]
    public void WorkersWaitingOnAMonitor_TheLineNamesTheirOuterCallerAndTheCandidateHolder()
    {
        var holder = new Thread(() => EnterTheGate(hold: true)) { IsBackground = true, Name = "p5388-holder" };
        try
        {
            holder.Start();
            SpinWait.SpinUntil(() => Volatile.Read(ref holding) == 1, Budget)
                .Should().BeTrue("the holder must own the gate before the workers queue");
            var contentionBefore = Monitor.LockContentionCount;
            for (var i = 0; i < Held; i++)
                ThreadPool.UnsafeQueueUserWorkItem(_ => OuterCaller(Depth), null);
            // Positive signal that each worker is IN the monitor wait, not just on its way to it: the
            // runtime counts a contended Enter. Process-wide, so ≥ — another contention only makes it earlier
            // than `waiting`, and `waiting` is required too.
            SpinWait.SpinUntil(() => Volatile.Read(ref waiting) == Held
                                     && Monitor.LockContentionCount - contentionBefore >= Held, Budget)
                .Should().BeTrue("the reproduction needs {0} pool workers contending for the gate", Held);

            var stacks = LoggingReader().CaptureStacks();

            var waiters = stacks.Workers
                .Where(stack => stack.Contains(OuterFrame, StringComparison.Ordinal))
                .ToArray();
            waiters.Should().HaveCount(Held, "every queued worker is parked under the outer caller");
            var frames = waiters[0].Split(Environment.NewLine);
            Array.FindIndex(frames, frame => frame.Contains(OuterFrame, StringComparison.Ordinal))
                .Should().BeGreaterThan(ThreadPoolStall.FramesPerGroup,
                    "the outer caller must sit below the innermost {0} frames, or this test could pass on a 12-frame line",
                    ThreadPoolStall.FramesPerGroup);
            stacks.OtherThreads.Should().NotBeNull("this reader reads every managed thread");
            (stacks.OtherThreads ?? []).Should().Contain(stack => stack.Contains(nameof(HolderLeaf), StringComparison.Ordinal),
                "the holder is a dedicated thread, so only the non-worker half of the capture can show it");

            // The workers-only path keeps its old per-stack cap: the outer-frame change widens only the stall capture.
            LoggingReader().CaptureWorkerStacks()
                .Should().OnlyContain(stack => stack.Split(Environment.NewLine).Length <= BlockedThreadStacks.MaxFrames,
                    "CaptureThreadPoolWorkers still renders at most {0} frames per stack", BlockedThreadStacks.MaxFrames);

            var reading = ProcessLiveness.Read(
                new ProcessLivenessSample(1, TimeSpan.FromSeconds(10), 0, 0, 0, TimeSpan.Zero, 0, true, Held, 0, 1_000),
                new ProcessLivenessSample(2, TimeSpan.FromSeconds(20), 0, 0, 0, TimeSpan.Zero, 0, true, Held, 20_335, 1_000),
                TimeSpan.FromSeconds(10));
            var line = ThreadPoolStall.Describe(reading, waiters, null, stacks.OtherThreads);

            // Every waiter is IN the gate: in a Monitor enter frame under the lock site. Per stack, so a
            // failure names the stack that is not.
            foreach (var waiter in waiters)
                (waiter.Contains("System.Threading.Monitor.Enter", StringComparison.Ordinal)
                 && waiter.Contains(nameof(EnterTheGate), StringComparison.Ordinal))
                    .Should().BeTrue("every parked worker waits on the gate inside {0}, but one stood in:{1}{2}",
                        nameof(EnterTheGate), Environment.NewLine, waiter);
            // 🚨 NOT "one ×4 group": workers in the SAME wait can differ in their innermost runtime-transition
            // frames (measured on Linux CI, #8025: ×3 under InlinedCallFrame, ×1 still in the
            // Enter_Slowpath(ObjectHandleOnStack) call into the runtime), which splits them into two shapes.
            // What the line owes is that every waiter is in a group it recognises as waiting on the monitor.
            WorkersInMonitorGroups(line).Should().Be(Held,
                "every waiting worker is in a group the line recognises as waiting on the gate; the line was:{0}{1}",
                Environment.NewLine, line);
            line.Should().Contain(OuterFrame, "the line names the caller that led the workers to the gate");
            line.Should().Contain("LOCK waiting to enter a monitor at", "the group is recognised as waiting on a monitor");
            line.Should().Contain(nameof(EnterTheGate), "the lock site is the method that takes the gate");
            line.Should().Contain("candidate holder:", "a thread inside the lock site without waiting is named");
            line.Should().Contain(nameof(HolderLeaf), "the candidate holder's stack is printed in full");
        }
        finally
        {
            Volatile.Write(ref release, 1);
            SpinWait.SpinUntil(() => Volatile.Read(ref waitersDone) == Volatile.Read(ref waiting), Budget);
            holder.Join(Budget);
        }
    }

    /// <summary>
    /// How many workers the line puts in groups it recognises as waiting to enter a monitor: the sum of
    /// the <c>×N</c> counts of every group that carries a <c>LOCK waiting to enter a monitor</c> section.
    /// </summary>
    private static int WorkersInMonitorGroups(string line) =>
        line.Split(Environment.NewLine + "  ×", StringSplitOptions.None)
            .Skip(1)
            .Where(group => group.Contains("LOCK waiting to enter a monitor at", StringComparison.Ordinal))
            .Sum(group => int.Parse(group[..group.IndexOf(':', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// The exact two shapes of the Linux CI failure (#8025's fresh-merge run): four workers in ONE monitor
    /// wait, split by their innermost runtime-transition frames. The assertion the real-dump test now makes
    /// holds for them (all four are in monitor-waiting groups); the one it used to make — a single ×4
    /// group — does not, which is the negative control showing the old assertion was what failed.
    /// </summary>
    [Fact]
    public void WaitersSplitByTheirRuntimeTransitionFrames_AreAllCountedAsWaitingOnTheGate()
    {
        string[] Inner(params string[] transition) =>
        [
            .. transition,
            "System.Threading.Monitor.Enter_Slowpath(System.Object)",
            "System.Threading.Monitor.Enter(System.Object, Boolean ByRef)",
            "MeshWeaver.Hosting.Orleans.Test.ThreadPoolWorkerStacksTest.EnterTheGate(Boolean)",
            .. Enumerable.Repeat("MeshWeaver.Hosting.Orleans.Test.ThreadPoolWorkerStacksTest.DescendTowardsTheGate(Int32)", 21),
            "MeshWeaver.Hosting.Orleans.Test.ThreadPoolWorkerStacksTest.OuterCaller(Int32)",
            "System.Threading.ThreadPoolWorkQueue.Dispatch()",
            "System.Threading.PortableThreadPool+WorkerThread.WorkerThreadStart()",
        ];
        string Stack(string[] frames) => string.Join(Environment.NewLine, frames.Select(frame => "at " + frame));
        var blocked = Stack(Inner("InlinedCallFrame", "InlinedCallFrame"));
        var entering = Stack(Inner(
            "System.Threading.Monitor.Enter_Slowpath(System.Runtime.CompilerServices.ObjectHandleOnStack)",
            "System.Threading.Monitor.Enter_Slowpath(System.Runtime.CompilerServices.ObjectHandleOnStack)"));
        var reading = ProcessLiveness.Read(
            new ProcessLivenessSample(1, TimeSpan.FromSeconds(10), 0, 0, 0, TimeSpan.Zero, 0, true, Held, 0, 1_000),
            new ProcessLivenessSample(2, TimeSpan.FromSeconds(20), 0, 0, 0, TimeSpan.Zero, 0, true, Held, 20_335, 1_000),
            TimeSpan.FromSeconds(10));

        var line = ThreadPoolStall.Describe(reading, [blocked, blocked, blocked, entering], null, []);

        line.Should().Contain("4 worker stack(s) in 2 distinct shape(s)", "this is the CI line's split");
        line.Should().NotContain("×4:", "negative control: the old one-group assertion fails on this input");
        WorkersInMonitorGroups(line).Should().Be(4, "both shapes are recognised as waiting on the gate");
    }

    /// <summary>The outermost frame of the waiters' own code — it appears ONCE, <see cref="Depth"/> frames below the gate.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OuterCaller(int depth) => DescendTowardsTheGate(depth);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DescendTowardsTheGate(int depth)
    {
        if (depth > 0)
        {
            DescendTowardsTheGate(depth - 1);
            return;
        }
        Interlocked.Increment(ref waiting);
        try
        {
            EnterTheGate(hold: false);
        }
        finally
        {
            Interlocked.Increment(ref waitersDone);
        }
    }

    /// <summary>The lock site: every thread takes the gate here; the holder then stays in <see cref="HolderLeaf"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnterTheGate(bool hold)
    {
        lock (gate)
        {
            if (hold)
                HolderLeaf();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HolderLeaf()
    {
        Volatile.Write(ref holding, 1);
        SpinWait.SpinUntil(() => Volatile.Read(ref release) == 1, Budget);
    }

    /// <summary>
    /// 🚨 Root cause of core #8324's ×3/×1 split of four parked sleepers: ClrMD attaches the P/Invoke's
    /// method to an <c>InlinedCallFrame</c> only when the calling code was JIT-compiled (ReadyToRun code
    /// leaves it without one), so the same native wait printed as <c>InlinedCallFrame</c> or as the
    /// P/Invoke's signature depending on the code version the thread had entered — and a tier-up
    /// between the parked workers' calls put them in two shapes. This parks a dedicated thread in a native
    /// <c>read(2)</c> called from JIT-compiled code, the variant ClrMD names. Negative control, from the
    /// SAME dump: ClrMD's raw frame DOES carry the method, so the old rendering
    /// (<c>Method?.Signature ?? FrameName</c>) would have printed it; the capture prints the frame kind.
    /// </summary>
    [Fact]
    public void ANativeCallFromJittedCode_IsPrintedAsItsRuntimeFrame_NotAsTheMethodClrMdAttaches()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the reproduction blocks in the C library's read(2) on a pipe");
        var fds = new int[2];
        Libc.pipe(fds).Should().Be(0, "the reproduction needs a pipe to block on");
        var buffer = Marshal.AllocHGlobal(1);
        var reader = new Thread(() => BlockedInANativeRead(fds[0], buffer)) { IsBackground = true, Name = "p8324-native-read" };
        try
        {
            reader.Start();
            var stacks = new BlockedThreadStacks();
            var raw = "";
            var rendered = "";
            // Ready means IN the native call: the dump's innermost frame for the thread is a runtime frame.
            SpinWait.SpinUntil(() => stacks.Read(runtime =>
                {
                    if (runtime.Threads.FirstOrDefault(t => t.ManagedThreadId == reader.ManagedThreadId)?.EnumerateStackTrace()
                            .FirstOrDefault() is not { Kind: Microsoft.Diagnostics.Runtime.ClrStackFrameKind.Runtime } frame)
                        return false;
                    raw = frame.Method?.Signature ?? frame.FrameName ?? "";
                    rendered = BlockedThreadStacks.RenderFrame(frame);
                    return true;
                }), Budget)
                .Should().BeTrue("the reader thread must be captured inside its native read");

            raw.Should().Contain(nameof(Libc.read) + "(",
                "negative control: ClrMD attaches the P/Invoke to this frame, so the old rendering printed the method");
            rendered.Should().Be("InlinedCallFrame",
                "the capture prints a runtime frame by its kind, whichever code version the thread entered");
            ThreadPoolStall.IsRuntimeFrame(rendered).Should().BeTrue("the line recognises it as a runtime frame");
            ThreadPoolStall.IsRuntimeFrame(raw).Should().BeFalse(
                "negative control: the method ClrMD attaches reads as a managed frame, which is what split the group");
        }
        finally
        {
            // One byte releases the read; the thread is joined before the pipe and the buffer go.
            Marshal.WriteByte(buffer, 1);
            Libc.write(fds[1], buffer, 1);
            reader.Join(Budget);
            Libc.close(fds[0]);
            Libc.close(fds[1]);
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>JIT-compiled (never ReadyToRun): the caller whose inlined P/Invoke ClrMD names.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BlockedInANativeRead(int fd, nint buffer) => Libc.read(fd, buffer, 1);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006:Naming Styles",
        Justification = "The C library's own names.")]
    private static class Libc
    {
        // Blittable signatures with no SetLastError, so the call is inlined into its caller with an
        // InlinedCallFrame — the shape a framework wait (LowLevelMonitor_TimedWait) has.
        [DllImport("libc")]
        public static extern int pipe(int[] fds);

        [DllImport("libc")]
        public static extern nint read(int fd, nint buffer, nint count);

        [DllImport("libc")]
        public static extern nint write(int fd, nint buffer, nint count);

        [DllImport("libc")]
        public static extern int close(int fd);
    }

    /// <summary>Negative control: with nothing parked, the same capture does not find the parked leaf.</summary>
    [Fact]
    public void AnUnheldPool_TheCaptureDoesNotFindTheParkedLeaf()
    {
        var stacks = LoggingReader().CaptureWorkerStacks();

        stacks.Should().NotContain(stack => stack.Contains(nameof(HeldInTheParkedLeaf), StringComparison.Ordinal));
    }

    /// <summary>A capture that cannot pin the DAC fails, and the heartbeat line says the stacks could not be read.</summary>
    [Fact]
    public void ACaptureWithoutTheLocalDac_FailsAndTheLineSaysWhy()
    {
        var missing = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"no-dac-{Guid.NewGuid():N}", "libmscordaccore.so");
        var reader = new ThreadPoolWorkerStacks { Stacks = new BlockedThreadStacks(missing) };

        var failure = Record.Exception(() => reader.CaptureWorkerStacks());

        failure.Should().BeOfType<InvalidOperationException>();
        failure!.Message.Should().Contain(missing);
    }

    /// <summary>
    /// Holds a pool worker in ONE frame until the test interrupts it: a single bounded
    /// <see cref="Thread.Sleep(TimeSpan)"/>. A polling wait (SpinUntil, a sleep loop) moves the worker between
    /// Yield, Sleep and the predicate, so a snapshot caught the parked workers in different frames and
    /// split them into two groups ("2:" / "3:" instead of "4:").
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HeldInTheParkedLeaf()
    {
        var slot = Interlocked.Increment(ref parked) - 1;
        Volatile.Write(ref parkedThreads[slot], Thread.CurrentThread);
        Volatile.Write(ref slotState[slot], SlotAsleep);
        var interrupted = false;
        try
        {
            Thread.Sleep(Budget);
        }
        catch (ThreadInterruptedException)
        {
            // The release: the test interrupts each parked worker it claimed once it has captured.
            interrupted = true;
        }
        finally
        {
            // Budget expired before the release, but the test claimed this slot: its interrupt has been or
            // is about to be delivered — take it here rather than return the thread to the pool armed.
            if (Interlocked.CompareExchange(ref slotState[slot], SlotLeaving, SlotAsleep) == SlotClaimed && !interrupted)
            {
                try { Thread.Sleep(Budget); }
                catch (ThreadInterruptedException) { }
            }
            Interlocked.Increment(ref left);
        }
    }

    /// <summary>
    /// The production reader with the dump writer's step log on (<c>createdump --diag</c>): a capture in
    /// this test host has seen its writer die silently on CI (core #8355, #8358), and the log names the last
    /// step it reached. Production readers keep it off.
    /// </summary>
    private static ThreadPoolWorkerStacks LoggingReader() =>
        new() { Stacks = new BlockedThreadStacks(logDumpGeneration: true) };

    /// <summary>Whether a captured stack's innermost frame is a runtime transition frame — the thread is in native code.</summary>
    private static bool InItsNativeWait(string stack) =>
        stack.Split(Environment.NewLine) is [var innermost, ..] && ThreadPoolStall.IsRuntimeFrame(innermost);

    private bool AllParkedThreadsAsleep()
    {
        for (var i = 0; i < parkedThreads.Length; i++)
        {
            var thread = Volatile.Read(ref parkedThreads[i]);
            if (thread is null || (thread.ThreadState & ThreadState.WaitSleepJoin) == 0)
                return false;
        }
        return true;
    }
}
