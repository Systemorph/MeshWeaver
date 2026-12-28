using System;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Text;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Issue #9473: a NACK whose grain call ended in an Orleans PLACEMENT timeout was dropped after one
/// attempt, and its sender waited out its whole request budget.
///
/// <para>The router treated every <see cref="TimeoutException"/> as a response timeout, where the callee
/// still holds the request and a second send duplicates it (#1172). A placement timeout is raised while
/// Orleans is still looking for a silo for the target grain, so the call was never sent to anyone and
/// sending it again duplicates nothing.</para>
/// </summary>
public class ANackIsSentAgainAfterAPlacementTimeoutTest
{
    private const string GrainKey = "Doc/Architecture/PolicyNotProse";

    private const string PlacementTimeoutText =
        "Grain placement operation timed out for grain messagehub/" + GrainKey + ".";

    private const string ResponseTimeoutText =
        "Response did not arrive on time in 00:00:30 for message: Request "
        + "[routing/default]->[messagehub/" + GrainKey + "] DeliverMessage";

    private static readonly Func<int, TimeSpan> NoBackoff = _ => TimeSpan.Zero;

    private static readonly IMessageDelivery Delivered =
        new MessageDelivery<string>("nack", new PostOptions(new Address("mesh")), System.Text.Json.JsonSerializerOptions.Default);

    /// <summary>The fix: the second attempt finds a settled membership and the sender hears its NACK.</summary>
    [Fact]
    public async Task ANackThatTimedOutInPlacement_IsSentOnceMore_AndArrives()
    {
        var sends = 0;

        var result = await RoutingGrain.DeliverNackToGrainObservable(
                () => ++sends == 1
                    ? Task.FromException<IMessageDelivery>(new TimeoutException(PlacementTimeoutText))
                    : Task.FromResult(Delivered),
                GrainKey, "t9473-a", NullLogger.Instance, NoBackoff, Scheduler.Immediate)
            .Await(TestContext.Current.CancellationToken);

        sends.Should().Be(2, "the first call never left this silo, so the NACK was still undelivered");
        result.Should().BeSameAs(Delivered);
    }

    /// <summary>The bound: each attempt can cost 30 s, so a second placement timeout ends it.</summary>
    [Fact]
    public async Task ANackThatKeepsTimingOutInPlacement_StopsAfterTheSecondAttempt()
    {
        var sends = 0;

        await Assert.ThrowsAsync<TimeoutException>(() => RoutingGrain.DeliverNackToGrainObservable(
                () =>
                {
                    sends++;
                    return Task.FromException<IMessageDelivery>(new TimeoutException(PlacementTimeoutText));
                },
                GrainKey, "t9473-b", NullLogger.Instance, NoBackoff, Scheduler.Immediate)
            .Await(TestContext.Current.CancellationToken));

        sends.Should().Be(2);
    }

    /// <summary>
    /// The callee may hold these, so they are still sent exactly once: a response timeout, and a
    /// placement timeout of ANOTHER grain that the callee itself tried to call.
    /// </summary>
    [Theory]
    [InlineData(ResponseTimeoutText)]
    [InlineData("Grain placement operation timed out for grain messagehub/Some/Other/Node.")]
    [InlineData("Grain placement operation timed out for grain messagehub/Sub/" + GrainKey + ".")] // only ENDS in our key
    public async Task ANackTheCalleeMayHold_IsStillSentExactlyOnce(string timeoutText)
    {
        var sends = 0;

        await Assert.ThrowsAsync<TimeoutException>(() => RoutingGrain.DeliverNackToGrainObservable(
                () =>
                {
                    sends++;
                    return Task.FromException<IMessageDelivery>(new TimeoutException(timeoutText));
                },
                GrainKey, "t9473-c", NullLogger.Instance, NoBackoff, Scheduler.Immediate)
            .Await(TestContext.Current.CancellationToken));

        sends.Should().Be(1, "the callee may already hold this NACK (#1172)");
    }

    /// <summary>A forward delivery is unchanged: its sender gets a verdict, so it does not pay another 30 s.</summary>
    [Fact]
    public async Task AForwardDelivery_IsNotSentAgainAfterAPlacementTimeout()
    {
        var sends = 0;

        await Assert.ThrowsAsync<TimeoutException>(() => RoutingGrain.DeliverToGrainObservable(
                () =>
                {
                    sends++;
                    return Task.FromException<IMessageDelivery>(new TimeoutException(PlacementTimeoutText));
                },
                GrainKey, "t9473-d", NullLogger.Instance, backoff: NoBackoff, scheduler: Scheduler.Immediate)
            .Await(TestContext.Current.CancellationToken));

        sends.Should().Be(1);
    }

    /// <summary>
    /// The marker is Orleans' prose, and a reworded message would silently switch the re-send off. So it
    /// is read out of the shipped assembly. This pins the wording only, not the exception's type or wrapping. Repair the marker if this fails; do not delete the test.
    /// </summary>
    [Fact]
    public void ThePlacementTimeoutMarker_IsStillTheShippedOrleansWording()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Orleans.Runtime.dll");
        File.Exists(path).Should().BeTrue("without the shipped assembly this test would verify nothing");

        // Literals are UTF-16 and may start at an odd offset, so both alignments are read.
        var raw = File.ReadAllBytes(path);
        var present = new[] { 0, 1 }.Any(offset => Encoding.Unicode
            .GetString(raw, offset, raw.Length - offset)
            .Contains(OrleansRoutingService.PlacementTimeoutMarker, StringComparison.OrdinalIgnoreCase));

        present.Should().BeTrue($"'{OrleansRoutingService.PlacementTimeoutMarker}' is Orleans' own text");
    }
}
