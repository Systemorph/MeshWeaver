using System;
using System.Collections.Generic;
using MeshWeaver.Hosting;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Above <see cref="ThreadPoolStall.StackCaptureHeapLimitBytes"/> the <c>[POOLSTALL]</c> capture takes no
/// dump (MeshWeaver#9576): on memex-cloud a capture at a ~4.9 GiB heap suspended the runtime 6.7 s, and
/// one on 2026-12-18 7.6 s. The line is still written, saying why it carries no stacks.
/// </summary>
public class ThreadPoolStallHeapLimitTest
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(10);
    private const long GiB = 1024L * 1024 * 1024;

    private static ProcessLivenessSample Sample(long tick, double seconds, long heapBytes, long pending, long completed) =>
        new(tick, TimeSpan.FromSeconds(seconds), 937, 382, 129, TimeSpan.FromSeconds(34.87),
            heapBytes, true, 69, pending, completed);

    private static ProcessLivenessReading Stalled(long heapBytes) =>
        ProcessLiveness.Read(Sample(1, 10, heapBytes, 6_093, 100), Sample(2, 20, heapBytes, 7_923, 100), Period);

    /// <summary>A stack reader that counts how often the dump was asked for.</summary>
    private sealed class CountingStacks : IThreadPoolWorkerStacks
    {
        public int Calls;

        public IReadOnlyList<string> CaptureWorkerStacks()
        {
            Calls++;
            return ["   at System.Threading.Monitor.Enter(Object)\n   at Sample.Gate()"];
        }
    }

    [Fact]
    public void The_refusal_starts_just_above_the_limit_and_names_the_heap()
    {
        ThreadPoolStall.StackCaptureRefusal(0).Should().BeNull();
        ThreadPoolStall.StackCaptureRefusal(ThreadPoolStall.StackCaptureHeapLimitBytes)
            .Should().BeNull("the limit itself still captures");
        var refusal = ThreadPoolStall.StackCaptureRefusal((long)(4.9 * GiB));
        refusal.Should().NotBeNull();
        refusal!.Should().Contain("4.90 GiB").And.Contain("#9576");
    }

    [Fact]
    public void A_stall_on_a_large_heap_takes_no_dump_and_says_why()
    {
        var stacks = new CountingStacks();
        var line = ProcessLivenessHeartbeatService.DescribeStall(Stalled((long)(4.9 * GiB)), stacks);

        stacks.Calls.Should().Be(0, "a dump at this heap suspends the process for seconds");
        line.Should().StartWith("[POOLSTALL]").And.Contain("no stack dump was taken by policy (the managed heap is 4.90 GiB")
            .And.NotContain("could NOT be read", "a refusal is not a failed capture");
    }

    [Fact]
    public void A_queue_delay_on_a_large_heap_takes_no_dump_and_says_why()
    {
        var stacks = new CountingStacks();
        var line = ProcessLivenessHeartbeatService.DescribeQueueDelay(
            Sample(2, 20, 5 * GiB, 7_923, 100), TimeSpan.FromSeconds(5.1), stacks);

        stacks.Calls.Should().Be(0);
        line.Should().Contain("a probe work item queued").And.Contain("no stack dump was taken by policy (the managed heap is 5.00 GiB")
            .And.NotContain("could NOT be read");
    }

    [Fact]
    public void Negative_control_a_small_heap_still_captures_the_stacks()
    {
        var stacks = new CountingStacks();
        var line = ProcessLivenessHeartbeatService.DescribeStall(Stalled(GiB / 2), stacks);
        var delay = ProcessLivenessHeartbeatService.DescribeQueueDelay(
            Sample(2, 20, GiB / 2, 7_923, 100), TimeSpan.FromSeconds(5.1), stacks);

        stacks.Calls.Should().Be(2, "below the limit both triggers still read the workers' stacks");
        line.Should().Contain("worker stack(s)");
        delay.Should().Contain("worker stack(s)");
    }
}
