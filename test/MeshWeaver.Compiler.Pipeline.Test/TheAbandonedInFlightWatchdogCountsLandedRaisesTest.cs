using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🚨 <b>The watchdog's raise budget counts LANDED raises, never write-lambda runs</b> (MeshWeaver#9725).
/// The write path re-runs an update lambda — a commit deferred behind a delete seal or an active-deletion
/// scope, a Conflict/OwnerDisposing re-enqueue — so a counter bumped inside it counted ATTEMPTS: telemetry
/// showed the "Max-th raise" Error three times inside 3.4 ms, the signature of one raise whose lambda ran
/// three times, which also exhausts a budget of three after a single real request. Here a fake write runs
/// the lambda several times and lands once. Negative control: counting inside the lambda (the previous
/// shape) exhausts the budget on the first raise and these tests go red.
/// </summary>
public class TheAbandonedInFlightWatchdogCountsLandedRaisesTest
{
    private static readonly JsonSerializerOptions Options = new();
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly DateTimeOffset HourAgo = Now.AddHours(-1);

    private static NodeTypeDefinition Abandoned() => new()
    {
        CompilationStatus = CompilationStatus.Compiling,
        LastCompileStartedAt = HourAgo,
        LastReleaseRequestHandledAt = HourAgo,
        RequestedReleaseAt = HourAgo,
    };

    private static MeshNode Node(NodeTypeDefinition def) => new("Probe", "type") { Content = def };

    /// <summary>A write that runs the lambda <paramref name="runs"/> times (as a deferred commit or a
    /// re-enqueue does) and lands the LAST run's result once.</summary>
    private static Func<Func<MeshNode, MeshNode>, IObservable<MeshNode>> ReRunningWrite(MeshNode stored, int runs)
        => lambda => Observable.Defer(() =>
        {
            var result = stored;
            for (var i = 0; i < runs; i++)
                result = lambda(stored);
            return Observable.Return(result);
        });

    /// <summary>Collects what a synchronous observable emits on subscribe — no blocking wait.</summary>
    private static List<T> Drain<T>(IObservable<T> source)
    {
        var emitted = new List<T>();
        using var _ = source.Subscribe(emitted.Add);
        return emitted;
    }

    [Fact]
    public void ALambdaRunThreeTimesForOneRaise_CountsOneRaise()
    {
        var observed = Abandoned();
        var budget = new AbandonedInFlightWatchdog.RaiseBudget(AbandonedInFlightWatchdog.MaxRaisesPerActivation);

        var outcome = Drain(AbandonedInFlightWatchdog.Raise(ReRunningWrite(Node(observed), runs: 3), observed, Now, Options, budget)).Should().ContainSingle().Which;

        outcome.Should().Be(AbandonedInFlightWatchdog.RaiseOutcome.Raised,
            "one landed write is one raise, however many times the write path ran its lambda");
        budget.Exhausted.Should().BeFalse("only one of the three permitted raises landed");
    }

    [Fact]
    public void TheBudgetIsExhaustedByTheMaxthLandedRaise_AndSaysSoExactlyOnce()
    {
        var observed = Abandoned();
        var budget = new AbandonedInFlightWatchdog.RaiseBudget(AbandonedInFlightWatchdog.MaxRaisesPerActivation);
        var outcomes = new AbandonedInFlightWatchdog.RaiseOutcome[AbandonedInFlightWatchdog.MaxRaisesPerActivation];

        for (var i = 0; i < outcomes.Length; i++)
            outcomes[i] = Drain(AbandonedInFlightWatchdog.Raise(ReRunningWrite(Node(observed), runs: 3), observed, Now, Options, budget)).Should().ContainSingle().Which;

        var expected = Enumerable.Repeat(AbandonedInFlightWatchdog.RaiseOutcome.Raised, outcomes.Length - 1)
            .Append(AbandonedInFlightWatchdog.RaiseOutcome.RaisedAndExhausted);
        outcomes.Should().Equal(expected, "every landed raise counts once and only the Max-th one exhausts the budget");
        budget.Exhausted.Should().BeTrue();

        budget.Reset();
        budget.Exhausted.Should().BeFalse("reaching Ok starts a fresh budget for the next abandoned episode");
    }

    [Fact]
    public void AnEpisodeThatMovedOnBeforeTheLastRun_RaisesNothingAndCountsNothing()
    {
        var observed = Abandoned();
        var budget = new AbandonedInFlightWatchdog.RaiseBudget(AbandonedInFlightWatchdog.MaxRaisesPerActivation);
        // The stored record is a NEW episode (a compile started after the observation): the owner-side
        // re-verify must leave it alone.
        var moved = Node(observed with { LastCompileStartedAt = Now.AddSeconds(-5) });

        var outcome = Drain(AbandonedInFlightWatchdog.Raise(ReRunningWrite(moved, runs: 2), observed, Now, Options, budget)).Should().ContainSingle().Which;

        outcome.Should().Be(AbandonedInFlightWatchdog.RaiseOutcome.NotRaised);
        budget.Exhausted.Should().BeFalse();
        AbandonedInFlightWatchdog.RaiseIfStillAbandoned(moved, observed, Now, Options)
            .Should().BeSameAs(moved, "a moved-on episode is returned unchanged — a no-op write");
    }

    [Fact]
    public void AWriteThatNeverLands_CountsNothing()
    {
        var observed = Abandoned();
        var budget = new AbandonedInFlightWatchdog.RaiseBudget(1);
        var ran = 0;

        Drain(AbandonedInFlightWatchdog.Raise(lambda => { lambda(Node(observed)); ran++; return Observable.Empty<MeshNode>(); },
                observed, Now, Options, budget))
            .Should().BeEmpty("a write that did not land is no raise");
        ran.Should().Be(1);
        budget.Exhausted.Should().BeFalse("a budget of ONE is untouched by a raise that never landed");
    }

    [Fact]
    public void TheRaiseMovesTheRequestForwardOnly()
    {
        var observed = Abandoned();
        RequestedReleaseAt(AbandonedInFlightWatchdog.RaiseIfStillAbandoned(Node(observed), observed, Now, Options))
            .Should().Be(Now);

        var later = Now.AddMinutes(5);
        var withNewer = observed with { RequestedReleaseAt = later };
        RequestedReleaseAt(AbandonedInFlightWatchdog.RaiseIfStillAbandoned(Node(withNewer), withNewer, Now, Options))
            .Should().Be(later, "a newer standing request is never moved backwards");
    }

    private static DateTimeOffset? RequestedReleaseAt(MeshNode node)
    {
        var def = node.ContentAs<NodeTypeDefinition>(Options);
        def.Should().NotBeNull("the raise keeps the record a NodeTypeDefinition");
        return def is { } d ? d.RequestedReleaseAt : null;
    }
}
