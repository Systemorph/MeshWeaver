using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Fixture;
using Microsoft.Extensions.Logging;
using Microsoft.Reactive.Testing;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// The rules of <see cref="UnservedAddressAudit"/> (#10443) on virtual time: an address is judged gone
/// only when EVERY member answered "no" on an unchanged membership, and the questions stay few whatever
/// number of addresses is refused.
/// </summary>
public class UnservedAddressAuditTest
{
    private static readonly SiloAddress A = SiloAddress.New(IPAddress.Loopback, 1, 1);
    private static readonly SiloAddress B = SiloAddress.New(IPAddress.Loopback, 2, 1);

    private readonly TestScheduler time = new();
    private readonly List<(string Address, UnservedAddressVerdict Verdict)> verdicts = [];
    private readonly List<(SiloAddress Silo, string[] Addresses)> questions = [];
    private readonly List<(SiloAddress Silo, string[] Addresses)> reasserted = [];
    private readonly List<string> told = [];
    private readonly WarningLog log = new();
    private bool faultWhileConcluding;
    private Func<IObservable<Unit>> reassert = () => Observable.Return(Unit.Default);
    private Func<MembershipView> membership = () => new MembershipView(1, [A, B], false);
    private Func<SiloAddress, string[], IObservable<string[]>> answer = (_, _) => Observable.Return(Array.Empty<string>());

    private UnservedAddressAudit Audit(double offset = 0) => new(
        () => Observable.Defer(() => Observable.Return(membership())),
        (silo, addresses) =>
        {
            questions.Add((silo, addresses));
            return answer(silo, addresses);
        },
        (silo, addresses) =>
        {
            reasserted.Add((silo, addresses));
            return reassert();
        },
        new UnservedAddressAuditOptions { OnVerdict = (a, v) =>
        {
            verdicts.Add((a, v));
            if (faultWhileConcluding)
                throw new InvalidOperationException("a fault in the middle of a round");
        } },
        log, time, () => offset);

    private void Refuse(UnservedAddressAudit audit, string address, string sender = "owner") =>
        audit.Refused(address, sender, () => () => told.Add($"{sender}:{address}"))?.Subscribe();

    private void Advance(double seconds) => time.AdvanceBy(TimeSpan.FromSeconds(seconds).Ticks);

    /// <summary>Refuses once, lets the grace pass, refuses again and lets the round run.</summary>
    private void RefusePastTheGrace(UnservedAddressAudit audit, string address = "cache/x")
    {
        Refuse(audit, address);
        Advance(31);
        Refuse(audit, address);
        Advance(1);
    }

    [Fact]
    public void AllMembersSayNo_TheAddressIsGone_AndItsSendersAreTold()
    {
        var audit = Audit();
        Refuse(audit, "cache/x");
        Advance(31);
        Refuse(audit, "cache/x", "first");
        Refuse(audit, "cache/x", "second");
        Refuse(audit, "cache/x", "second");
        Advance(1);

        verdicts.Should().Equal(("cache/x", UnservedAddressVerdict.Gone));
        told.Should().Equal("first:cache/x", "second:cache/x");
        reasserted.Should().BeEmpty();
    }

    [Fact]
    public void InsideTheGrace_NobodyIsAsked()
    {
        var audit = Audit();
        for (var i = 0; i < 29; i++)
        {
            Refuse(audit, "cache/x");
            Advance(1);
        }
        questions.Should().BeEmpty("a claim that is still landing is not worth a question");
        told.Should().BeEmpty();
    }

    [Fact]
    public void OneMemberHostsIt_ItIsLeftAlone_AndThatMemberClaimsAgain()
    {
        answer = (silo, addresses) => Observable.Return(silo.Equals(B) ? addresses : []);
        RefusePastTheGrace(Audit());

        verdicts.Should().Equal(("cache/x", UnservedAddressVerdict.Hosted));
        told.Should().BeEmpty("a live subscriber keeps its subscription (#2756)");
        reasserted.Should().ContainSingle().Which.Silo.Should().Be(B);
    }

    [Fact]
    public void TwoMembersHostIt_NothingIsDecided_AndNoClaimIsTouched()
    {
        answer = (_, addresses) => Observable.Return(addresses);
        RefusePastTheGrace(Audit());

        verdicts.Should().Equal(("cache/x", UnservedAddressVerdict.Undecided));
        told.Should().BeEmpty();
        reasserted.Should().BeEmpty("a claim is never taken from another host");
    }

    /// <summary>A build without the question: it is not asked.</summary>
    [Fact]
    public void AMemberWithoutTheQuestion_LeavesItUndecided()
    {
        answer = (silo, _) => silo.Equals(B)
            ? Observable.Throw<string[]>(new QuestionNotKnownException(silo))
            : Observable.Return(Array.Empty<string>());
        RefusePastTheGrace(Audit());

        verdicts.Should().Equal(("cache/x", UnservedAddressVerdict.Undecided));
        told.Should().BeEmpty("the member that could not answer may host it");
    }

    [Fact]
    public void AMemberThatNeverAnswers_LeavesItUndecided()
    {
        answer = (silo, _) => silo.Equals(B)
            ? Observable.Never<string[]>()
            : Observable.Return(Array.Empty<string>());
        RefusePastTheGrace(Audit());
        verdicts.Should().BeEmpty("the member still has time to answer");
        Advance(5);

        verdicts.Should().Equal(("cache/x", UnservedAddressVerdict.Undecided));
        told.Should().BeEmpty();
    }

    [Fact]
    public void AMembershipThatMovesWhileTheQuestionIsOut_LeavesItUndecided()
    {
        var version = 0;
        membership = () => new MembershipView(++version, [A, B], false);
        RefusePastTheGrace(Audit());

        verdicts.Should().Equal(("cache/x", UnservedAddressVerdict.Undecided));
        told.Should().BeEmpty("a process that joined meanwhile was not asked");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AJoiningProcess_LeavesItUndecided(bool alreadyBefore)
    {
        var reads = 0;
        membership = () => new MembershipView(1, [A, B], alreadyBefore || ++reads > 1);
        RefusePastTheGrace(Audit());

        verdicts.Should().Equal(("cache/x", UnservedAddressVerdict.Undecided));
        told.Should().BeEmpty();
    }

    [Fact]
    public void AMembershipThatCannotBeRead_LeavesItUndecided()
    {
        membership = () => throw new InvalidOperationException("the table is not readable");
        RefusePastTheGrace(Audit());

        verdicts.Should().Equal(("cache/x", UnservedAddressVerdict.Undecided));
        told.Should().BeEmpty();
    }

    [Fact]
    public void AnAddressServedWhileTheQuestionIsOut_IsNotReportedGone()
    {
        answer = (_, _) => Observable.Timer(TimeSpan.FromSeconds(2), time).Select(_ => Array.Empty<string>());
        var audit = Audit();
        RefusePastTheGrace(audit);
        audit.Served("cache/x");
        Advance(5);

        questions.Should().HaveCount(2);
        verdicts.Should().BeEmpty("it registered and was delivered to, whatever the older answers say");
        told.Should().BeEmpty();
    }

    /// <summary>The load bound: the calls follow the members and the time, never the refused addresses.</summary>
    [Fact]
    public void HundredsOfRefusedAddresses_CostOneCallPerMemberAndRound()
    {
        var audit = Audit();
        var addresses = Enumerable.Range(0, 800).Select(i => $"cache/{i}").ToArray();
        foreach (var address in addresses)
            Refuse(audit, address);
        Advance(31);
        foreach (var address in addresses)
            for (var sender = 0; sender < 3; sender++)
                Refuse(audit, address, $"owner{sender}");
        Advance(1);

        questions.Should().HaveCount(2, "2,400 refusals of 800 addresses are one call to each of two members");
        questions.Select(q => q.Addresses.Length).Should().OnlyContain(n => n == UnservedAddressAudit.MaxAddressesPerRound);
        Advance(28);
        questions.Should().HaveCount(2, "the next round waits for the interval");
        Advance(2);
        questions.Should().HaveCount(4, "and then asks about the rest");
        told.Should().HaveCount(2400).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void TheOffset_MovesTheRound()
    {
        var audit = Audit(offset: 0.5);
        Refuse(audit, "cache/x");
        Advance(31);
        Refuse(audit, "cache/x");
        Advance(4);
        questions.Should().BeEmpty("half of the ten seconds have not passed");
        Advance(2);
        questions.Should().HaveCount(2);
    }

    /// <summary>The memory bound: a storm of distinct addresses is not recorded without end.</summary>
    [Fact]
    public void AStormOfDistinctAddresses_IsTrackedUpToTheCap_AndRoomComesBack()
    {
        var audit = Audit();
        for (var i = 0; i < UnservedAddressAudit.MaxAddresses + 1000; i++)
            Refuse(audit, $"cache/{i}");
        audit.Tracked.Should().Be(UnservedAddressAudit.MaxAddresses);

        Advance(61);
        Refuse(audit, "cache/late");
        audit.Tracked.Should().Be(1, "addresses that are no longer refused make room for one that is");
    }

    [Fact]
    public void ARoundThatFails_IsFollowedByExactlyOneMore()
    {
        faultWhileConcluding = true;
        var audit = Audit();
        RefusePastTheGrace(audit);
        var afterTheFailure = questions.Count;
        told.Should().BeEmpty("the round failed before it could tell anybody");
        faultWhileConcluding = false;
        Refuse(audit, "cache/x");
        Refuse(audit, "cache/y");
        Advance(31);

        questions.Should().HaveCount(afterTheFailure + 2, "one round asks each of the two members once");
        told.Should().Equal("owner:cache/x");
    }

    /// <summary>One gone address and one that only lost its directory entry, concluded by one round.</summary>
    private UnservedAddressAudit ConcludeOneGoneAndOneHosted()
    {
        answer = (silo, _) => Observable.Return(silo.Equals(B) ? new[] { "cache/alive" } : []);
        var audit = Audit();
        Refuse(audit, "cache/gone");
        Refuse(audit, "cache/alive");
        Advance(31);
        Refuse(audit, "cache/gone");
        Refuse(audit, "cache/alive");
        Advance(1);
        return audit;
    }

    /// <summary>Both go through the routing pool, so refusals sent first would queue ahead of the repair (#10448).</summary>
    [Fact]
    public void ALiveProcessIsRepaired_BeforeTheSendersOfAGoneOneAreTold()
    {
        reassert = () => Observable.Timer(TimeSpan.FromSeconds(3), time).Select(_ => Unit.Default);
        ConcludeOneGoneAndOneHosted();
        reasserted.Should().ContainSingle().Which.Addresses.Should().Equal("cache/alive");
        told.Should().BeEmpty("the claim is still being asserted");
        Advance(3);
        told.Should().Equal("owner:cache/gone");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARepairThatFailsOrHangs_DoesNotKeepTheVerdictBack(bool hangs)
    {
        reassert = () => hangs
            ? Observable.Never<Unit>()
            : Observable.Throw<Unit>(new InvalidOperationException("the process stopped"));
        ConcludeOneGoneAndOneHosted();
        reasserted.Should().ContainSingle();
        Advance(5);
        told.Should().Equal("owner:cache/gone");
    }

    [Fact]
    public void AnAddressServedWhileAnotherIsRepaired_IsNotReportedGone()
    {
        reassert = () => Observable.Timer(TimeSpan.FromSeconds(3), time).Select(_ => Unit.Default);
        ConcludeOneGoneAndOneHosted().Served("cache/gone");
        Advance(5);
        told.Should().BeEmpty("it was claimed again and delivered to before its senders were told");
    }

    /// <summary>Refuses the addresses every 40 s for that long, so that each round asks about them.</summary>
    private void KeepRefusing(UnservedAddressAudit audit, int minutes, params string[] addresses)
    {
        for (var passed = 0; passed < minutes * 60; passed += 40)
        {
            foreach (var address in addresses)
                Refuse(audit, address);
            Advance(40);
        }
    }

    [Theory]
    [InlineData("failed", "answered with an error")]
    [InlineData("older", "a build without the question")]
    [InlineData("silent", "did not answer in time")]
    [InlineData("unavailable", "did not answer in time")]
    [InlineData("joining", "still joining")]
    [InlineData("moved", "membership changed")]
    [InlineData("unreadable", "could not be read")]
    [InlineData("twice", "two processes host it")]
    public void AnAddressThatStaysUndecided_IsReportedWithCountAndReason_AndWithoutItsName(string cause, string reason)
    {
        var version = 0;
        membership = cause switch
        {
            "joining" => () => new MembershipView(1, [A, B], true),
            "moved" => () => new MembershipView(++version, [A, B], false),
            "unreadable" => () => throw new InvalidOperationException("the table is not readable"),
            _ => membership,
        };
        answer = (silo, addresses) => cause switch
        {
            "twice" => Observable.Return(addresses),
            _ when silo.Equals(A) => Observable.Return(Array.Empty<string>()),
            "older" => Observable.Throw<string[]>(new QuestionNotKnownException(silo)),
            "failed" => Observable.Throw<string[]>(new NotSupportedException("no such method")),
            "silent" => Observable.Never<string[]>(),
            "unavailable" => Observable.Throw<string[]>(new SiloUnavailableException("the process is not reachable")),
            _ => Observable.Return(Array.Empty<string>()),
        };
        KeepRefusing(Audit(), 20, "cache/x", "cache/y");

        var warning = log.Warnings.Where(w => w.Contains("undecided")).Should().ContainSingle().Which;
        warning.Should().Contain("2 refused address(es)").And.Contain(reason).And.NotContain("cache/");
    }

    /// <summary>More than one round holds, all refused again before each round: every one gets its turn.</summary>
    [Fact]
    public void AddressesPastOneRound_TakeTurns()
    {
        answer = (_, _) => Observable.Never<string[]>();
        var addresses = Enumerable.Range(0, 2 * UnservedAddressAudit.MaxAddressesPerRound + 1)
            .Select(i => $"cache/{i}").ToArray();
        KeepRefusing(Audit(), 20, addresses);

        questions.SelectMany(q => q.Addresses).Distinct().Should().HaveCount(addresses.Length);
    }

    [Fact]
    public void TheWarning_ComesAtMostOnceAnHour()
    {
        answer = (_, _) => Observable.Never<string[]>();
        var audit = Audit();
        KeepRefusing(audit, 70, "cache/x");
        log.Warnings.Should().ContainSingle();
        KeepRefusing(audit, 60, "cache/x");
        log.Warnings.Should().HaveCount(2);
    }

    /// <summary>A rollout step leaves rounds undecided for a while, and a verdict or a pause ends the phase.</summary>
    [Fact]
    public void ShortUndecidedPhases_AreNotReported()
    {
        var audit = Audit();
        for (var phase = 0; phase < 3; phase++)
        {
            answer = (_, _) => Observable.Never<string[]>();
            KeepRefusing(audit, 10, "cache/x");
            answer = (silo, addresses) => Observable.Return(silo.Equals(B) ? addresses : []);
            KeepRefusing(audit, 2, "cache/x");
        }
        answer = (_, _) => Observable.Never<string[]>();
        KeepRefusing(audit, 10, "cache/y");
        Advance(3600);
        KeepRefusing(audit, 10, "cache/y");

        verdicts.Should().Contain(("cache/x", UnservedAddressVerdict.Undecided))
            .And.Contain(("cache/y", UnservedAddressVerdict.Undecided));
        log.Warnings.Should().BeEmpty();
    }

    private sealed class WarningLog : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
