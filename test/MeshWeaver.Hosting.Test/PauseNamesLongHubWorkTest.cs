using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The end of a <c>[POOLPAUSE]</c> line (MeshWeaver#5388): whether the processors were busy while the pool
/// was late, and which hub messages held a thread for long.
/// </summary>
public class PauseNamesLongHubWorkTest
{
    private sealed class Clock : TimeProvider
    {
        private long now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => now;
        public void Pass(int milliseconds) => now += milliseconds;
    }

    private record Slow;
    private record Fast;

    private readonly Clock clock = new();
    private readonly HubWorkTimes work;

    public PauseNamesLongHubWorkTest() => work = new HubWorkTimes(clock);

    private HubWorkTimes.Drain Drain(bool onGrain = true) => work.Enter(onGrain) ?? throw new InvalidOperationException("no slot");

    private void Turn(HubWorkTimes.Drain drain, Type? message, int milliseconds)
    {
        drain.NextTurn(message);
        clock.Pass(milliseconds);
    }

    private static HubWorkEntry Entry(string message, bool onGrain, int count, int total, int longest) =>
        new(new(message, onGrain), count, TimeSpan.FromMilliseconds(total), TimeSpan.FromMilliseconds(longest));

    [Fact]
    public void ALongTurnIsNamed_AndAShortOneIsOnlyInTheTotal()
    {
        var drain = Drain();
        Turn(drain, typeof(Slow), 200);
        Turn(drain, typeof(Fast), 50);
        Turn(drain, typeof(Slow), 80);
        drain.Leave();

        var reading = work.Read();

        reading.Held.Should().Be(TimeSpan.FromMilliseconds(330));
        reading.Long.Should().Equal(Entry(nameof(Slow), onGrain: true, count: 2, total: 280, longest: 200));
    }

    [Fact]
    public void ManyShortTurnsInOneDrain_AreABatch()
    {
        var drain = Drain(onGrain: false);
        for (var i = 0; i < 64; i++)
            Turn(drain, typeof(Fast), 2);
        drain.Leave();

        work.Read().Long.Should().Equal(Entry(HubWorkTimes.Batch, onGrain: false, count: 1, total: 128, longest: 128));
    }

    /// <summary>The work that caused the pause may well outlast it.</summary>
    [Fact]
    public void WorkStillRunningAtTheEnd_IsCounted_AndOnlyItsPartInsideTheWindow()
    {
        var drain = Drain();
        Turn(drain, typeof(Slow), 1000);
        work.Restart();
        clock.Pass(300);

        var reading = work.Read();

        reading.Held.Should().Be(TimeSpan.FromMilliseconds(300));
        reading.Long.Should().Equal(Entry(nameof(Slow), onGrain: true, count: 1, total: 300, longest: 300));

        clock.Pass(100);
        drain.Leave();
        work.Read().Long.Should().Equal([Entry(nameof(Slow), onGrain: true, count: 1, total: 400, longest: 400)],
            "work that ends is in the table once, not beside its running entry");
        work.Restart();
        reading = work.Read();
        reading.Held.Should().Be(TimeSpan.Zero, "a new window starts empty");
        reading.Long.Should().BeEmpty();
    }

    [Theory]
    [InlineData(typeof(Version))]
    [InlineData(null)]
    public void ATypeThatIsNotThePlatforms_IsNotNamed(Type? message)
    {
        var drain = Drain();
        Turn(drain, message, 200);
        work.Read().Long.Should().ContainSingle().Which.Kind.Message.Should().Be(HubWorkTimes.Other);
        drain.Leave();
        work.Read().Long.Should().ContainSingle().Which.Kind.Message.Should().Be(HubWorkTimes.Other);
    }

    [Fact]
    public void TheTableOfKindsIsBounded_AndLosesNoTime()
    {
        var types = typeof(HubWorkTimes).Assembly.GetTypes().DistinctBy(type => type.Name).Take(HubWorkTimes.MaxKinds + 40).ToArray();
        types.Should().HaveCount(HubWorkTimes.MaxKinds + 40);
        var drain = Drain();
        foreach (var type in types)
            Turn(drain, type, 100);
        drain.Leave();

        var reading = work.Read();

        reading.Long.Should().HaveCount(HubWorkTimes.MaxKinds + 1);
        reading.Long.Sum(entry => entry.Count).Should().Be(types.Length);
        reading.Long.Single(entry => entry.Kind.Message == HubWorkTimes.Other).Count.Should().Be(40);
    }

    [Fact]
    public void MoreDrainsThanSlots_AreCountedAsUntimed_AndASlotIsReused()
    {
        var drains = Enumerable.Range(0, HubWorkTimes.MaxDrains).Select(_ => Drain()).ToArray();
        work.Enter(onGrain: true).Should().BeNull();
        work.Read().Untimed.Should().Be(1);

        drains[7].Leave();
        work.Enter(onGrain: true).Should().NotBeNull();
    }

    [Fact]
    public void AShortTurn_AllocatesNothing()
    {
        var real = new HubWorkTimes(TimeProvider.System);
        Turns(real, 200);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Turns(real, 200);
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().Be(0);
        real.Read().Long.Should().BeEmpty("otherwise this measured the long path");

        static void Turns(HubWorkTimes work, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var drain = work.Enter(onGrain: true);
                drain?.NextTurn(typeof(Fast));
                drain?.Name(typeof(Slow));
                drain?.NextTurn(typeof(Fast));
                drain?.Leave();
            }
        }
    }

    private static ProcessLivenessSample At(double seconds) =>
        new(1, TimeSpan.FromSeconds(seconds), 0, 0, 0, TimeSpan.Zero, 1L << 30, true, 16, 0, 0);

    [Fact]
    public void ThePauseLine_KeepsItsText_AndEndsWithProcessorAndHubWork()
    {
        var used = new Queue<ProcessorUse>([
            new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), 4),
            new(TimeSpan.FromSeconds(6.2), TimeSpan.FromSeconds(1.3), 4),
            new(TimeSpan.FromSeconds(6.2), TimeSpan.FromSeconds(1.3), 4)]);
        ThreadPoolPauseWatch Watch(PauseUse? use) => new(TimeSpan.FromMilliseconds(250),
            () => throw new InvalidOperationException("no census expected"), use);
        var plain = Watch(null);
        var watch = Watch(new PauseUse(used.Dequeue, work));
        plain.Observe(At(10), TimeSpan.Zero, null);
        watch.Observe(At(10), TimeSpan.Zero, null);
        var drain = Drain();
        Turn(drain, typeof(Slow), 210);

        var before = plain.Observe(At(12.25), TimeSpan.Zero, TimeSpan.FromSeconds(2));
        var line = watch.Observe(At(12.25), TimeSpan.Zero, TimeSpan.FromSeconds(2));

        line.Should().Be(before + " cpu=1.20s of 9.00s processors=4 throttled=0.30s hubWork=0.21s"
            + " long(>50ms): Slow/grain x1 0.21s max 0.21s");
        drain.Leave();
    }

    [Fact]
    public void WithoutAPause_NoLineIsWritten_WhateverTheHubsDid()
    {
        var watch = new ThreadPoolPauseWatch(TimeSpan.FromMilliseconds(250), () => throw new InvalidOperationException(),
            new PauseUse(() => new(TimeSpan.Zero, null, 4), work));
        var drain = Drain();
        Turn(drain, typeof(Slow), 5000);
        for (var i = 0; i < 5; i++)
            watch.Observe(At(10 + i * 0.25), TimeSpan.Zero, i == 0 ? null : TimeSpan.FromMilliseconds(1)).Should().BeNull();
        drain.Leave();
    }

    [Fact]
    public void OnlyTheFiveLargestKindsAreNamed_TheRestIsOneSum()
    {
        var use = new PauseUse(() => new(TimeSpan.Zero, null, 4), work);
        use.Restart(TimeSpan.Zero);
        var drain = Drain();
        foreach (var (type, i) in typeof(HubWorkTimes).Assembly.GetTypes().DistinctBy(type => type.Name).Take(7).Select((type, i) => (type, i)))
            Turn(drain, type, 1000 - i * 100);
        drain.Leave();

        var line = use.Render(TimeSpan.FromSeconds(5));

        line.Should().EndWith("; 2 more 0.90s");
        line.Split(" max ").Should().HaveCount(6);
    }

    /// <summary>A machine that cannot say whether it was throttled must not be read as one that was not.</summary>
    [Fact]
    public void AnUnreadableThrottleCounter_ReadsNa_NeverZero()
    {
        foreach (var path in new[] { null, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) })
        {
            var use = new PauseUse(new ProcessorUseProbe(path).Read, null);
            use.Restart(TimeSpan.Zero);
            use.Render(TimeSpan.FromSeconds(2)).Should().Contain(" throttled=n/a hubWork=n/a");
        }
    }

    [Theory]
    [InlineData("usage_usec 5\nnr_throttled 3\nthrottled_usec 1500000\n", 1500)]
    [InlineData("nr_periods 5\nnr_throttled 3\nthrottled_time 1500000000\n", 1500)]
    [InlineData("usage_usec 5\nthrottled_usec 0\n", 0)]
    [InlineData("usage_usec 5\nuser_usec 5\n", null)]
    [InlineData("throttled_usec what\n", null)]
    public void TheThrottledTime_IsReadFromBothVersionsOfTheFile(string text, int? milliseconds) =>
        ProcessorUseProbe.ThrottledIn(text).Should().Be(
            milliseconds is { } value ? TimeSpan.FromMilliseconds(value) : null);
}

/// <summary>The same, measured by the turn loop of a real hub.</summary>
public class AHubsLongWorkIsNamedInThePauseTest : HubTestBase
{
    private record SlowQuestion;
    private record FastQuestion;
    private record Answer;

    private const string HostId = "an-address-nobody-may-read-in-the-log";
    private readonly HubWorkTimes work = new(TimeProvider.System);
    private int released;

    public AHubsLongWorkIsNamedInThePauseTest(ITestOutputHelper output) : base(output) => Services.AddSingleton(work);

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration) =>
        configuration
            .WithHandler<SlowQuestion>((hub, request) =>
            {
                SpinWait.SpinUntil(() => Volatile.Read(ref released) == 1, TestTimeouts.Convergence);
                hub.Post(new Answer(), o => o.ResponseFor(request));
                return request.Processed();
            })
            .WithHandler<FastQuestion>((hub, request) =>
            {
                hub.Post(new Answer(), o => o.ResponseFor(request));
                return request.Processed();
            });

    private IMessageHub Host() =>
        Mesh.GetHostedHub(CreateHostAddress(HostId), c => ConfigureHost(c).WithPostingIdentity(PostingIdentity.System), HostedHubCreation.Always)
        ?? throw new InvalidOperationException("no host");

    /// <summary>As the portal gets it: a message from another process is raw JSON until its turn unpacks it.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASlowHandler_IsNamedWhileItRuns_WithoutAnAddress(bool fromAnotherProcess)
    {
        var host = Host();
        await host.RunLevelChanged.Where(level => level == MessageHubRunLevel.Started)
            .Should().Within(TestTimeouts.Convergence).Emit("the host must start");
        var use = new PauseUse(() => new(TimeSpan.Zero, null, 4), work);
        use.Restart(TimeSpan.Zero);
        object question = new SlowQuestion();
        host.Post(new FastQuestion(), o => o.WithTarget(host.Address));
        host.Post(fromAnotherProcess ? new RawJson(JsonSerializer.Serialize(question, host.JsonSerializerOptions)) : question,
            o => o.WithTarget(host.Address));
        try
        {
            await Observable.Interval(TimeSpan.FromMilliseconds(20)).Select(_ => use.Render(TimeSpan.FromSeconds(1)))
                .Should().Within(TestTimeouts.Convergence).Match(
                    line => line.Contains("SlowQuestion/other x1 ", StringComparison.Ordinal)
                        && !line.Contains("FastQuestion", StringComparison.Ordinal)
                        && !line.Contains(HostId, StringComparison.Ordinal),
                    "the running handler is named by its message, without its address",
                    TestContext.Current.CancellationToken);
        }
        finally
        {
            Volatile.Write(ref released, 1);
        }
    }
}
