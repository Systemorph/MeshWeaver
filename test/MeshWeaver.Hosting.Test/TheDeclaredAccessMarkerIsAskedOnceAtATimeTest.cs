using System;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using MeshWeaver.PluginCatalog;
using Xunit;
using static MeshWeaver.PluginCatalog.PackageInstaller;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// #9417: after an install the marker of the declared access is read back. That read used to ask ten times a second
/// without waiting for an answer, and it reported a store that never answered as "{marker} is absent, so the partition
/// is unreadable". Now one question is open at a time, and only an answer of the store counts as absence.
/// </summary>
public class TheDeclaredAccessMarkerIsAskedOnceAtATimeTest
{
    private static (MarkerReading? Reading, int Asked) Run(Func<int, IObservable<bool>> store)
    {
        var clock = new HistoricalScheduler(DateTimeOffset.Parse("2026-12-01T14:27:00Z"));
        var asked = 0;
        MarkerReading? reading = null;
        using var _ = AwaitMarker(() => store(++asked), clock).Subscribe(r => reading = r);
        clock.AdvanceBy(DeclaredAccessVerifyBudget + TimeSpan.FromSeconds(1));
        return (reading, asked);
    }

    [Fact]
    public void AStoreThatNeverAnswers_IsUnread_AndIsAskedOnce()
    {
        var run = Run(_ => Observable.Never<bool>());

        run.Reading!.Value.Verdict.Should().Be(MarkerVerdict.Unread, "no answer is not an answer of 'absent'");
        run.Asked.Should().Be(1, "a stalled store is not given more reads on top");
    }

    [Fact]
    public void AStoreThatFallsSilentAfterANo_IsUnread()
    {
        var run = Run(n => n == 1 ? Observable.Return(false) : Observable.Never<bool>());

        run.Reading!.Value.Verdict.Should().Be(MarkerVerdict.Unread);
        run.Asked.Should().Be(2);
    }

    [Fact]
    public void AStoreThatFaults_IsAskedAgain_AndItsFaultIsKept()
    {
        var run = Run(_ => Observable.Throw<bool>(new InvalidOperationException("store down")));

        run.Reading!.Value.Verdict.Should().Be(MarkerVerdict.Unread);
        run.Reading.Value.Fault!.Message.Should().Be("store down");
        run.Asked.Should().BeGreaterThan(1);
        Run(n => n < 3 ? Observable.Throw<bool>(new InvalidOperationException("store down")) : Observable.Return(true))
            .Reading!.Value.Verdict.Should().Be(MarkerVerdict.Present, "one fault does not decide it");
    }

    [Fact]
    public void AMarkerTheStoreSaysIsNotThere_IsStillAbsent() =>
        Run(_ => Observable.Return(false)).Reading!.Value.Verdict.Should().Be(MarkerVerdict.Absent,
            "control: the alarm for a partition nobody can read stays");

    [Fact]
    public void AMarkerThatLandsLate_IsPresent_AndEndsTheReading()
    {
        var run = Run(n => Observable.Return(n >= 4));

        run.Reading!.Value.Verdict.Should().Be(MarkerVerdict.Present);
        run.Asked.Should().Be(4);
    }
}
