using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Fixture;
using Microsoft.Extensions.Logging.Abstractions;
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
    private bool faultWhileConcluding;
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
            return Observable.Return(Unit.Default);
        },
        new UnservedAddressAuditOptions { OnVerdict = (a, v) =>
        {
            verdicts.Add((a, v));
            if (faultWhileConcluding)
                throw new InvalidOperationException("a fault in the middle of a round");
        } },
        NullLogger.Instance, time, () => offset);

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

    /// <summary>A build without the question: the call faults.</summary>
    [Fact]
    public void AMemberWithoutTheQuestion_LeavesItUndecided()
    {
        answer = (silo, _) => silo.Equals(B)
            ? Observable.Throw<string[]>(new NotSupportedException("no such method"))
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
}
