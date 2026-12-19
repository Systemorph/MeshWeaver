using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.AI;   // MeshOperations — its namespace is a frozen binary contract (#2370)
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ReadOutcome = MeshWeaver.AI.NodeReadOutcome;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#9713: the stringified-record pre-read of <c>MeshOperations.Update</c> judges every
/// item exactly once and FAILS CLOSED on every shape the read can take — a synchronous throw, an
/// <c>OnError</c>, an UNAVAILABLE outcome and a read that completes with no outcome at all. None
/// of these may fault the batch, and none may leave an item unjudged (a <c>null</c> verdict, which
/// lets the batch proceed to the write).
/// </summary>
public class UpdateStringifiedPreReadFailClosedTest
{
    private const string StoredText = """{"$type":"Guarded","label":"stored"}""";
    private const string Refusal = "Error: update refused — stringified record";

    private static MeshNode Candidate(string id) => new(id, "Test") { NodeType = "Test/Type", Content = StoredText };

    private static Task<string?> JudgeAsync(Func<MeshNode, IObservable<ReadOutcome>> read, params string[] ids)
    {
        var items = ImmutableList.CreateRange(Array.ConvertAll(ids, id => (Node: Candidate(id), Refusal: $"{Refusal} {id}")));
        return MeshOperations.JudgeStringifiedItems(items, read, n => n.Path, NullLogger.Instance)
            .ToList()
            .Select(all =>
            {
                all.Should().HaveCount(1, "the pre-read answers exactly once — never silence, never twice");
                return all[0];
            })
            .Timeout(TimeSpan.FromSeconds(10))
            .Await(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReassertingTheStoredString_IsAdmitted()
        => (await JudgeAsync(n => Observable.Return(ReadOutcome.Found(n with { Content = StoredText })), "a"))
            .Should().BeNull("re-sending the string the node already stores is the boundary's exemption — the positive control");

    [Fact]
    public async Task ADifferentStoredValue_IsRefused()
        => (await JudgeAsync(n => Observable.Return(ReadOutcome.Found(n with { Content = """{"label":"other"}""" })), "a"))
            .Should().StartWith(Refusal);

    [Fact]
    public async Task AReadThatFaults_AnswersUnavailable_AndDoesNotFaultTheBatch()
        => (await JudgeAsync(_ => Observable.Throw<ReadOutcome>(new InvalidOperationException("store gone")), "a"))
            .Should().StartWith(OperationSentinel.UnavailablePrefix).And.Contain("store gone");

    [Fact]
    public async Task AReadThatThrowsWhileComposed_AnswersUnavailable_AndDoesNotFaultTheBatch()
        => (await JudgeAsync(_ => throw new ObjectDisposedException("hub"), "a"))
            .Should().StartWith(OperationSentinel.UnavailablePrefix);

    [Fact]
    public async Task AReadThatCompletesWithoutAnOutcome_KeepsTheRefusal()
        => (await JudgeAsync(_ => Observable.Empty<ReadOutcome>(), "a"))
            .Should().StartWith(Refusal, "an item nothing judged must never be written");

    [Fact]
    public async Task AnUnavailableRead_IsNeverAdmitted()
        => (await JudgeAsync(_ => Observable.Return(ReadOutcome.Unavailable("no verdict in 10s")), "a"))
            .Should().StartWith(OperationSentinel.UnavailablePrefix).And.Contain("no verdict in 10s");

    [Fact]
    public async Task OneFailingItemInABatch_StopsTheBatch_EvenWhenTheOthersAreAdmitted()
        => (await JudgeAsync(
                n => n.Id == "bad"
                    ? Observable.Empty<ReadOutcome>()
                    : Observable.Return(ReadOutcome.Found(n with { Content = StoredText })),
                "good", "bad", "good2"))
            .Should().StartWith(Refusal).And.EndWith("bad");
}
