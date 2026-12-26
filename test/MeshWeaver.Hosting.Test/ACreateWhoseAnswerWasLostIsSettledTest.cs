using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// #9926 — the create of a SINGLE node whose store connection is lost while it waits for the write's
/// answer. The caller used to be told "nothing was written", which nobody knew, and a row that landed
/// late was taken for somebody else's: its post-creation handlers and its initialization message never
/// ran. The bulk create's cases are in <see cref="ABatchWhoseAnswerWasLostIsSettledTest"/>.
/// </summary>
public class ACreateWhoseAnswerWasLostIsSettledTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Marker = "lostsingle";
    private const string Writer = "lost-single-writer";

    /// <summary>The initialization message of a create (<see cref="CreateNodeRequest.Argument"/>).</summary>
    private sealed record FirstWork(string Text);

    private readonly ConcurrentQueue<string> handlerRan = new();
    private readonly ConcurrentQueue<string> firstWork = new();
    private readonly string journal = Path.Combine(Path.GetTempPath(), $"mw-lost-single-{Guid.NewGuid():N}");

    private FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private PendingWriteLedger Ledger => Mesh.ServiceProvider.GetRequiredService<PendingWriteLedger>();

    /// <summary>The injector goes in BEFORE the base adds in-memory persistence.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage()
                .ConfigureServices(services => services.AddSingleton(sp => new PendingWriteLedger(
                    journal, sp.GetRequiredService<IoPoolRegistry>().Get(IoPoolNames.FileSystem)))))
            .ConfigureHub(c => c.WithType<FirstWork>())
            .ConfigureDefaultNodeHub(c => c.WithHandler<FirstWork>((hub, delivery) =>
            {
                firstWork.Enqueue($"{hub.Address}: {delivery.Message.Text} by {delivery.AccessContext?.ObjectId}");
                return delivery.Processed();
            }))
            .ConfigureServices(services => services
                .AddSingleton<INodePostCreationHandler>(new RecordingHandler(handlerRan.Enqueue)));

    /// <summary>Records each node of these tests whose post-creation handlers ran.</summary>
    private sealed class RecordingHandler(Action<string> record) : INodePostCreationHandler
    {
        public string NodeType => "Markdown";

        public bool Matches(MeshNode createdNode) => createdNode.Id.StartsWith(Marker, StringComparison.Ordinal);

        public IObservable<Unit> Handle(MeshNode createdNode, string? createdBy)
        {
            record(createdNode.Path);
            return Observable.Return(Unit.Default);
        }
    }

    private static MeshNode NewNode() =>
        MeshNode.FromPath($"{TestPartition}/{Marker}{Guid.NewGuid().ToString("N")[..8]}") with
        {
            NodeType = "Markdown",
            Name = "A single node",
            State = MeshNodeState.Active,
        };

    private Task<CreateNodeResponse> Create(MeshNode node, CancellationToken ct, string writer = Writer) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAs(new AccessContext { ObjectId = writer, Name = writer },
                () => ObserveNodeOperation(new CreateNodeRequest(node)
                {
                    CreatedBy = writer,
                    Argument = new FirstWork("hello"),
                }))
            .Select(d => d.Message)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the create is answered", ct);

    private Task<MeshNode?> Stored(string path, CancellationToken ct) =>
        Storage.Inner.Read(path, Mesh.JsonSerializerOptions).Take(1).DefaultIfEmpty(null)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the store answers the read", ct);

    private Task<PendingWriteOutcome> Settled(string path, CancellationToken ct) =>
        Ledger.Outcomes.Where(o => o.Write.Path == path)
            .Should().Within(TestTimeouts.CrossSilo).Emit("the lost create is settled", ct);

    private Task FirstWorkArrives(CancellationToken ct) =>
        Observable.Interval(TimeSpan.FromMilliseconds(20)).Where(_ => !firstWork.IsEmpty).Take(1)
            .Should().Within(TestTimeouts.CrossSilo).Emit("the initialization message is delivered", ct);

    private void TheStoreAnswersAgain() =>
        Storage.DeliverChangeFeedGap(new ChangeFeedGap(
            "postgresql:mesh_node_changes", DateTimeOffset.UtcNow.AddSeconds(-40), DateTimeOffset.UtcNow,
            "the connection was lost and resumed (#9926)"));

    private async Task AnsweredUnknown(MeshNode node, FaultSwitch lost, int arrivals, CancellationToken ct)
    {
        var answer = await Create(node, ct);
        lost.ArrivalCount.Should().Be(arrivals, "CONTROL: the insert really lost its answer (" + answer.Error + ")");
        Ledger.Pending.Select(w => w.Path).Should().Contain(node.Path, "it is recorded BEFORE the caller is answered");
        answer.Success.Should().BeFalse("nobody knows yet whether the node was stored");
        answer.RejectionReason.Should().Be(NodeCreationRejectionReason.Unavailable, "an outage is not a verdict");
        answer.Error.Should().Contain("not known yet").And.Contain("Sending the same request again is safe");
        answer.Error.Should().NotContain("Nothing was written", "the write had started");
        (await Stored(node.Path, ct)).Should().BeNull("CONTROL: the read-back finds nothing, although the write may still land");
        handlerRan.Should().BeEmpty();
    }

    /// <summary>The write lands AFTER the caller was answered: everything the create still owed runs, once.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AWriteThatLandsLate_GetsItsPostCreationSteps_ExactlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var node = NewNode();
        using var lost = Storage.LoseWriteAnswer(node.Path);
        await AnsweredUnknown(node, lost, 1, ct);

        var settled = Settled(node.Path, ct);
        lost.Release(); // the store commits the statement it still held
        (await Create(node, ct)).RejectionReason.Should().Be(NodeCreationRejectionReason.NodeAlreadyExists,
            "a caller that retries first creates nothing beside the late row");
        TheStoreAnswersAgain();
        var outcome = await settled;

        outcome.Verdict.Should().Be(PendingWriteVerdict.Completed, outcome.Detail ?? "");
        handlerRan.Should().Equal([node.Path], "the handler runs once");
        await FirstWorkArrives(ct);
        firstWork.Should().Equal([$"{node.Path}: hello by {Writer}"], "the initialization message arrives once, as the writer's");
    }

    /// <summary>The write never landed: the node is created once, as its writer.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AWriteThatNeverLanded_IsCreated_ExactlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var node = NewNode();
        // Not released before the end: the store never commits the held statement while the test looks.
        using var lost = Storage.LoseWriteAnswer(node.Path);
        await AnsweredUnknown(node, lost, 1, ct);

        var settled = Settled(node.Path, ct);
        TheStoreAnswersAgain();
        var outcome = await settled;

        outcome.Verdict.Should().Be(PendingWriteVerdict.Landed, outcome.Detail ?? "");
        handlerRan.Should().Equal([node.Path], "the handler runs once");
        await FirstWorkArrives(ct);
        firstWork.Should().HaveCount(1);
        (await Stored(node.Path, ct))!.CreatedBy.Should().Be(Writer);
    }

    /// <summary>The retry loses its answer too, or cannot even read the path, and it is the FIRST attempt
    /// that lands. The second record must not make the platform forget it.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARetryThatFailsToo_KeepsTheFirstAttemptRecognisable(bool retryReachesItsWrite)
    {
        var ct = TestContext.Current.CancellationToken;
        var node = NewNode();
        using var lost = Storage.LoseWriteAnswer(node.Path, conditionalWrites: 2);
        await AnsweredUnknown(node, lost, 1, ct);
        if (retryReachesItsWrite)
            await AnsweredUnknown(node, lost, 2, ct);
        else
        {
            using var away = Storage.FailOperations(node.Path, StorageLegs.Read, _ => new StoreAway());
            (await Create(node, ct)).Error.Should().Contain("Nothing was written", "this attempt never started its write");
            await Observable.Interval(TimeSpan.FromMilliseconds(20))
                .Where(_ => Ledger.Pending.Any(w => w.Path == node.Path && w.Batch is null)).Take(1)
                .Should().Within(TestTimeouts.Convergence).Emit("CONTROL: the second record replaced the first", ct);
        }

        var settled = Settled(node.Path, ct);
        lost.Release(); // the held inserts commit in order, so the first one wins
        TheStoreAnswersAgain();
        var outcome = await settled;

        outcome.Verdict.Should().Be(PendingWriteVerdict.Completed, outcome.Detail ?? "");
        handlerRan.Should().Equal([node.Path], "the handler runs once");
    }

    /// <summary>A driver connection failure (SQLSTATE 08006).</summary>
    private sealed class StoreAway() : System.Data.Common.DbException("the store is away")
    {
        public override string? SqlState => "08006";
    }

    /// <summary>A row somebody else wrote at the path is finished: nothing of this create runs on it.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ANodeAnotherWriterCreatedMeanwhile_IsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var node = NewNode();
        using var lost = Storage.LoseWriteAnswer(node.Path);
        await AnsweredUnknown(node, lost, 1, ct);

        var settled = Settled(node.Path, ct);
        await Storage.Inner.Write(node with
            {
                Name = "somebody else's",
                CreatedBy = "somebody-else",
                CreatedDate = MeshNode.StorageStableNow().AddMinutes(-1),
                Version = 1,
            }, Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the other writer's row", ct);
        TheStoreAnswersAgain();

        (await settled).Verdict.Should().Be(PendingWriteVerdict.AlreadyPresent);
        handlerRan.Should().BeEmpty();
        firstWork.Should().BeEmpty();
    }

    /// <summary>What nobody can settle is not promised: a creation date the platform's own import carried is
    /// the same on every attempt, a confirmation keeps its transient node's, and an unwritable journal
    /// records nothing.</summary>
    [Theory(Timeout = 120_000)]
    [InlineData("carried date")]
    [InlineData("confirmation")]
    [InlineData("no record")]
    public async Task WhatCannotBeSettled_IsAnsweredWithoutAPromise(string because)
    {
        var ct = TestContext.Current.CancellationToken;
        var node = NewNode();
        var writer = Writer;
        switch (because)
        {
            case "carried date":
                node = node with { CreatedDate = MeshNode.StorageStableNow().AddDays(-30) };
                writer = WellKnownUsers.System;
                break;
            case "confirmation":
                await Storage.Inner.Write(node with { State = MeshNodeState.Transient, Version = 1 }, Mesh.JsonSerializerOptions)
                    .Should().Within(TestTimeouts.Convergence).Emit("the transient node", ct);
                break;
            default:
                await File.WriteAllTextAsync(journal, "a file where the journal directory belongs", ct);
                break;
        }
        using var lost = Storage.LoseWriteAnswer(node.Path);

        var answer = await Create(node, ct, writer);

        lost.ArrivalCount.Should().Be(1, "CONTROL: the write really lost its answer (" + answer.Error + ")");
        answer.RejectionReason.Should().Be(NodeCreationRejectionReason.Unavailable);
        answer.Error.Should().Contain("Read the node before sending the request again");
        answer.Error.Should().NotContain("Nothing was written").And.NotContain("The platform settles this");
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (File.Exists(journal))
            File.Delete(journal);
        if (Directory.Exists(journal))
            Directory.Delete(journal, recursive: true);
    }
}
