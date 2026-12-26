using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// #9926 — a batch create whose store connection is lost WHILE it waits for the write's answer. The
/// caller cannot be told whether the nodes were stored: a read-back that finds nothing proves nothing,
/// because the store may still commit the statement. Until #9926 that stayed unknown for good, and rows
/// that landed late were nodes whose post-creation handlers never ran, which every retry skips as
/// "already exists". Now each node is settled once, when the store answers again.
/// </summary>
public class ABatchWhoseAnswerWasLostIsSettledTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Marker = "lostbatch";
    private const string Writer = "lost-batch-writer";

    private readonly ConcurrentQueue<string> handlerRan = new();

    private FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private PendingWriteLedger Ledger => Mesh.ServiceProvider.GetRequiredService<PendingWriteLedger>();

    /// <summary>The injector goes in BEFORE the base adds in-memory persistence.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage())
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

    private static ImmutableList<MeshNode> NewBatch()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return Enumerable.Range(0, 3)
            .Select(i => MeshNode.FromPath($"{TestPartition}/{Marker}{suffix}{i}") with
            {
                NodeType = "Markdown",
                Name = $"Node {i} of a batch",
                State = MeshNodeState.Active,
            })
            .ToImmutableList();
    }

    private Task<CreateNodesResponse> CreateBatch(ImmutableList<MeshNode> batch, CancellationToken ct) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAs(new AccessContext { ObjectId = Writer, Name = "Lost Batch Writer" },
                () => ObserveNodeOperation(new CreateNodesRequest(batch) { CreatedBy = Writer }))
            .Select(d => d.Message)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the batch create is answered", ct);

    private Task<IList<MeshNode>> Stored(IEnumerable<MeshNode> batch, CancellationToken ct) =>
        Storage.Inner.ReadMany(batch.Select(n => n.Path).ToArray(), Mesh.JsonSerializerOptions).ToList()
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the store answers the read", ct);

    /// <summary>The verdict of every node of <paramref name="batch"/>, in the order they were settled.</summary>
    private Task<IList<PendingWriteOutcome>> Settled(ImmutableList<MeshNode> batch, CancellationToken ct)
    {
        var paths = batch.Select(n => n.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Ledger.Outcomes.Where(o => paths.Contains(o.Write.Path)).Take(batch.Count).ToList()
            .Should().Within(TestTimeouts.CrossSilo)
            .Emit("every node of the batch is settled", ct);
    }

    private void TheStoreAnswersAgain() =>
        Storage.DeliverChangeFeedGap(new ChangeFeedGap(
            "postgresql:mesh_node_changes", DateTimeOffset.UtcNow.AddSeconds(-40), DateTimeOffset.UtcNow,
            "the connection was lost and resumed (#9926)"));

    private async Task<FaultSwitch> AnsweredUnknown(ImmutableList<MeshNode> batch, CancellationToken ct, int lostAt = 0)
    {
        var lost = Storage.LoseWriteAnswer(batch[lostAt].Path);
        var answer = await CreateBatch(batch, ct);
        lost.ArrivalCount.Should().Be(1, "CONTROL: the batch write really lost its answer (" + answer.Error + ")");
        answer.Success.Should().BeFalse("nobody knows yet whether the batch was stored");
        answer.RejectionReason.Should().Be(NodeCreationRejectionReason.Unavailable, "an outage is not a verdict");
        if (lostAt == 0)
            answer.Error.Should().Contain("not known yet", "the answer must not claim to know");
        answer.Error.Should().Contain("Sending the same request again is safe", "the same ids cannot duplicate a node");
        (await Stored(batch, ct)).Should().BeEmpty("CONTROL: the read-back finds nothing, although the write may still land");
        handlerRan.Should().BeEmpty();
        return lost;
    }

    /// <summary>
    /// The write lands AFTER the caller was answered: the node is completed, the rest of the batch is
    /// created, and every post-creation handler runs exactly once, in caller order. With
    /// <paramref name="lostAt"/> above 0 the batch had already stored a node, which was rolled back.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AWriteThatLandsLate_GetsItsPostCreationSteps_ExactlyOnce(int lostAt)
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        using var lost = await AnsweredUnknown(batch, ct, lostAt);

        var settled = Settled(batch, ct);
        lost.Release(); // the store commits the statement it still held
        TheStoreAnswersAgain();
        var outcomes = await settled;

        outcomes.Select(o => o.Verdict).Should().Equal(
            batch.Select((_, i) => i == lostAt ? PendingWriteVerdict.Completed : PendingWriteVerdict.Landed),
            string.Join("; ", outcomes.Select(o => $"{o.Write.Path}: {o.Detail}")));
        handlerRan.Should().Equal(batch.Select(n => n.Path), "each handler runs once, in caller order");

        var again = await CreateBatch(batch, ct);
        again.Success.Should().BeTrue(again.Error ?? "");
        again.Existing.Should().Equal(batch.Select(n => n.Path), "sending the same request again duplicates nothing");
        handlerRan.Should().HaveCount(batch.Count, "a node that is already complete is not completed twice");
    }

    /// <summary>The batch never landed: each node is created once, as its writer, in caller order.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ABatchThatNeverLanded_IsCreated_ExactlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        // Not released before the end: the store never commits the held statement while the test looks.
        using var lost = await AnsweredUnknown(batch, ct);

        var settled = Settled(batch, ct);
        TheStoreAnswersAgain();
        var outcomes = await settled;

        outcomes.Select(o => o.Verdict).Should().AllBe(PendingWriteVerdict.Landed,
            string.Join("; ", outcomes.Select(o => $"{o.Write.Path}: {o.Detail}")));
        handlerRan.Should().Equal(batch.Select(n => n.Path), "each handler runs once, in caller order");
        var stored = await Stored(batch, ct);
        stored.Should().HaveCount(batch.Count);
        stored.Select(n => n.CreatedBy).Should().AllBe(Writer, "it runs as the original writer, not as the platform");
    }

    /// <summary>
    /// A row at the path that this batch did NOT write is another writer's finished node. It is left
    /// alone, and its handlers are not run a second time.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ANodeAnotherWriterCreatedMeanwhile_IsLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        using var lost = await AnsweredUnknown(batch, ct);

        var foreign = batch[0] with
        {
            Name = "somebody else's",
            CreatedBy = "somebody-else",
            CreatedDate = MeshNode.StorageStableNow().AddMinutes(-1),
            Version = 1,
        };
        var settled = Settled(batch, ct);
        await Storage.Inner.Write(foreign, Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the other writer's row", ct);
        TheStoreAnswersAgain();
        var outcomes = await settled;

        outcomes.Single(o => o.Write.Path == foreign.Path).Verdict.Should().Be(PendingWriteVerdict.AlreadyPresent);
        handlerRan.Should().Equal(batch.Skip(1).Select(n => n.Path), "only this batch's own nodes were completed");
        (await Stored([foreign], ct)).Single().Name.Should().Be("somebody else's");
    }

    /// <summary>
    /// The caller sends the same request again BEFORE the platform settled the batch: the new request
    /// takes the paths over, and nothing is created or completed beside it.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ACallerThatRetriesFirst_TakesTheBatchOver()
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        using var lost = await AnsweredUnknown(batch, ct);

        var settled = Settled(batch, ct);
        lost.Release(); // the late row is there before the retry reads
        var retried = await CreateBatch(batch, ct);
        TheStoreAnswersAgain();
        var outcomes = await settled;

        retried.Success.Should().BeTrue(retried.Error ?? "");
        outcomes.Should().HaveCount(batch.Count);
        outcomes.Should().NotContain(o => o.Verdict == PendingWriteVerdict.Dropped);
        handlerRan.Order(StringComparer.Ordinal).Should().Equal(batch.Select(n => n.Path), "every handler runs once, whoever settles the node");
        (await Stored(batch, ct)).Should().HaveCount(batch.Count);
    }
}
