using System;
using System.Collections.Generic;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#8868: on 2026-12-15 two recycle cascades on the company instance faulted with
/// <c>Creating 'Admin/_Recycle/…' did not start: its write was still waiting for its turn in the store when the 30s
/// deadline passed, so it was withdrawn and nothing was written. Retrying is safe.</c> The cascade logged
/// "NOTHING in its dependency network was recycled" and every live activation kept its old build, although the store
/// had said, in so many words, that asking again was safe. <see cref="ActivationRecycle.Request"/> now asks again,
/// bounded, through <see cref="ActivationRecycle.RetryingUnavailableWrites{T}"/>; these cases pin that rule on a
/// virtual clock.
/// </summary>
public class ActivationRecycleWriteRetryTest
{
    private static Exception Refused(NodeCreationRejectionReason reason) =>
        new InvalidOperationException($"refused: {reason}") { Data = { [NodeCreationFailure.RejectionReasonKey] = reason } };

    /// <summary>Runs the retry over a scripted sequence of attempt outcomes; returns what it delivered.</summary>
    private static (int Calls, string? Value, Exception? Error, List<TimeSpan> CallTimes, List<int> Retries) Run(
        params Func<IObservable<string>>[] script) => Run(ActivationRecycle.WriteAttempts, null, script);

    private static (int Calls, string? Value, Exception? Error, List<TimeSpan> CallTimes, List<int> Retries) Run(
        int attempts, Func<TimeSpan, bool>? abandon, params Func<IObservable<string>>[] script)
    {
        var clock = new HistoricalScheduler(DateTimeOffset.Parse("2026-12-15T09:30:00Z"));
        var start = clock.Now;
        var calls = 0;
        var times = new List<TimeSpan>();
        var retries = new List<int>();
        string? value = null;
        Exception? error = null;
        using var _ = ActivationRecycle.RetryingUnavailableWrites(
                () =>
                {
                    times.Add(clock.Now - start);
                    return script[Math.Min(calls++, script.Length - 1)]();
                },
                attempts, clock, (_, attempt) => retries.Add(attempt),
                abandon is null ? null : () => abandon(clock.Now - start))
            .Subscribe(v => value = v, e => error = e);
        clock.AdvanceBy(TimeSpan.FromMinutes(30));
        return (calls, value, error, times, retries);
    }

    [Fact]
    public void A_withdrawn_write_is_asked_again_after_5s_then_15s_and_its_success_is_the_answer()
    {
        var run = Run(
            () => Observable.Throw<string>(Refused(NodeCreationRejectionReason.Unavailable)),
            () => Observable.Throw<string>(Refused(NodeCreationRejectionReason.Unavailable)),
            () => Observable.Return("Admin/_Recycle/x"));

        run.Error.Should().BeNull("the third attempt landed");
        run.Value.Should().Be("Admin/_Recycle/x");
        run.Calls.Should().Be(3);
        run.CallTimes.Should().Equal([TimeSpan.Zero, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)],
            "paced 5 s, then 15 s — never a tight retry");
        run.Retries.Should().Equal([1, 2], "each retry is reported with the attempt that failed");
    }

    [Fact]
    public void The_retry_is_bounded_and_the_last_unavailable_propagates()
    {
        var run = Run(() => Observable.Throw<string>(Refused(NodeCreationRejectionReason.Unavailable)));

        run.Calls.Should().Be(ActivationRecycle.WriteAttempts, "the store is asked at most WriteAttempts times");
        var error = run.Error.Should().BeOfType<InvalidOperationException>("a store that stays unavailable still faults the request, loudly").Subject;
        ActivationRecycle.IsRetryableWriteFailure(error).Should().BeTrue("the error that propagates is the store's own");
    }

    /// <summary>
    /// 2026-12-22: the store's write lane stayed held through all three attempts, and the cascade left every live
    /// activation on its old build. Nobody waits for a cascade, so it outlasts a lane held for minutes.
    /// </summary>
    [Fact]
    public void A_cascade_outlasts_a_write_lane_held_for_minutes()
    {
        Func<IObservable<string>> refused = () => Observable.Throw<string>(Refused(NodeCreationRejectionReason.Unavailable));
        Func<IObservable<string>>[] script = [refused, refused, refused, refused, refused, () => Observable.Return("Admin/_Recycle/x")];

        Run(ActivationRecycle.WriteAttempts, null, script).Error.Should().NotBeNull(
            "control: a caller that waits for the answer still gets it after three attempts");
        var cascade = Run(ActivationRecycle.CascadeWriteAttempts, null, script);

        cascade.Error.Should().BeNull();
        cascade.Value.Should().Be("Admin/_Recycle/x");
        cascade.CallTimes.Should().Equal(
            [TimeSpan.Zero, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(140), TimeSpan.FromSeconds(200)],
            "a longer wait asks once a minute, it does not press on a held lane");
    }

    [Fact]
    public void A_mesh_that_stops_ends_the_wait_with_the_stores_own_error()
    {
        var run = Run(ActivationRecycle.CascadeWriteAttempts, elapsed => elapsed > TimeSpan.FromMinutes(1),
            () => Observable.Throw<string>(Refused(NodeCreationRejectionReason.Unavailable)));

        run.Calls.Should().Be(3, "the pause that ended after the stop asks nobody");
        ActivationRecycle.IsRetryableWriteFailure(run.Error!).Should().BeTrue();
    }

    [Theory]
    [InlineData(NodeCreationRejectionReason.ValidationFailed)]
    [InlineData(NodeCreationRejectionReason.Unknown)]
    public void Negative_control_a_refusal_of_the_request_itself_is_never_retried(NodeCreationRejectionReason reason)
    {
        var run = Run(() => Observable.Throw<string>(Refused(reason)));

        run.Calls.Should().Be(1, $"{reason} judged the request; asking again cannot change the answer");
        run.Error.Should().NotBeNull();
        run.Retries.Should().BeEmpty();
    }

    [Fact]
    public void An_error_without_a_typed_reason_is_not_retried() =>
        ActivationRecycle.IsRetryableWriteFailure(new TimeoutException("no reason attached")).Should().BeFalse();
}
