using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using MeshWeaver.Mesh.Threading;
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
    private readonly ManualTimeProvider clock = new();
    private volatile IObservable<Unit>? step;
    private Func<string, IObservable<bool>> refuses = _ => Observable.Return(false);

    /// <summary>The ledger's journal directory; none keeps the records for the process only.</summary>
    protected virtual string? Journal => null;

    private protected FaultInjectingStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    private protected PendingWriteLedger Ledger => Mesh.ServiceProvider.GetRequiredService<PendingWriteLedger>();

    /// <summary>The injector goes in BEFORE the base adds in-memory persistence.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage()
                .ConfigureServices(services => services.AddSingleton(sp => new PendingWriteLedger(
                    Journal, sp.GetRequiredService<IoPoolRegistry>().Get(IoPoolNames.FileSystem)))))
            .ConfigureHub(c => c.WithTimeoutClock(clock))
            .ConfigureServices(services => services
                .AddSingleton<INodePostCreationHandler>(new RecordingHandler(handlerRan.Enqueue, () => step))
                .AddSingleton<INodeValidator>(new Judge(path => refuses(path))));

    /// <summary>Records each node of these tests whose post-creation handlers ran.</summary>
    private sealed class RecordingHandler(Action<string> record, Func<IObservable<Unit>?> step) : INodePostCreationHandler
    {
        public string NodeType => "Markdown";

        public bool Matches(MeshNode createdNode) => createdNode.Id.StartsWith(Marker, StringComparison.Ordinal);

        public IObservable<Unit> Handle(MeshNode createdNode, string? createdBy)
        {
            record(createdNode.Path);
            return step() ?? Observable.Return(Unit.Default);
        }

        public bool FailsCreateOnError => true;
    }

    /// <summary>Refuses a create when the test says so.</summary>
    private sealed class Judge(Func<string, IObservable<bool>> refuses) : INodeValidator
    {
        public IReadOnlyCollection<NodeOperation> SupportedOperations { get; } = [NodeOperation.Create];

        public IObservable<NodeValidationResult> Validate(NodeValidationContext context) =>
            refuses(context.Node.Path).Select(refused => refused
                ? NodeValidationResult.Invalid("no longer allowed") : NodeValidationResult.Valid());
    }

    private protected static ImmutableList<MeshNode> NewBatch()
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

    private protected Task<CreateNodesResponse> CreateBatch(ImmutableList<MeshNode> batch, CancellationToken ct) =>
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
        Ledger.Pending.Select(w => w.Path).Should().Contain(batch.Select(n => n.Path),
            "every node is recorded BEFORE the caller is answered: it may retry at once");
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

    /// <summary>
    /// 🚨 Another create commits a path AFTER this batch read that it was free. That row is the other
    /// create's node, with its own post-creation steps: the batch reports it as existing, does not write
    /// over it and runs none of its steps. An upsert made both creates take the same row for theirs.
    /// </summary>
    /// <param name="answerLost">The batch then loses the store: the other row is still not counted as its own.</param>
    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANodeCreatedBetweenTheReadAndTheWrite_IsLeftToItsOwnCreate(bool answerLost)
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        var foreign = batch[1] with
        {
            Name = "somebody else's",
            CreatedBy = "somebody-else",
            CreatedDate = MeshNode.StorageStableNow().AddMinutes(-1),
            Version = 1,
        };
        var landed = 0;
        // The checks run after the existence read and before the write.
        refuses = path => path != foreign.Path
            ? Observable.Return(false)
            : Observable.Defer(() => Storage.Inner.Write(foreign, Mesh.JsonSerializerOptions))
                .Do(_ => Interlocked.Increment(ref landed)).Select(_ => false);

        using var lost = answerLost ? Storage.LoseWriteAnswer(batch[2].Path) : null;
        var answer = await CreateBatch(batch, ct);

        landed.Should().Be(1, "CONTROL: the other row was written while this batch was being checked");
        if (answerLost)
        {
            answer.RejectionReason.Should().Be(NodeCreationRejectionReason.Unavailable, answer.Error ?? "");
            answer.Error.Should().Contain("1 of its 3 node(s) had already been written; 1 of those were rolled back")
                .And.NotContain("manually", "nobody has to remove the other create's node");
            (await Stored(batch, ct)).Select(n => n.Name).Should().Equal(foreign.Name);
            return;
        }
        answer.Success.Should().BeTrue(answer.Error ?? "");
        answer.Created.Select(n => n.Path).Should().Equal(batch[0].Path, batch[2].Path);
        answer.Existing.Should().Equal(foreign.Path);
        handlerRan.Should().Equal([batch[0].Path, batch[2].Path], "the other create runs the steps of its own node");
        (await Stored([foreign], ct))[0].Name.Should().Be(foreign.Name, "the other create's row is not written over");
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

    /// <summary>
    /// A post-creation step of a late row never ends. The recovery reports that and goes on with the rest
    /// of the batch, and a later request for the same path is answered instead of waiting for the step.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AStepThatOutlastsTheBudget_HoldsNothing_AndItsLateFailureRemovesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        using var lost = await AnsweredUnknown(batch, ct);

        var settled = Settled(batch, ct);
        var slow = new Subject<Unit>();
        step = slow;
        lost.Release();
        TheStoreAnswersAgain();
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).Where(_ => handlerRan.Contains(batch[0].Path)).Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit("CONTROL: the late row's step is running", ct);
        step = null; // the rest of the batch is ordinary
        var retry = CreateBatch(batch, ct);
        clock.Advance(TimeSpan.FromMinutes(2)); // the mesh's request budget, without waiting it out

        var outcomes = await settled;
        outcomes.Select(o => o.Verdict).Should().Equal(
            PendingWriteVerdict.Dropped, PendingWriteVerdict.Landed, PendingWriteVerdict.Landed);
        outcomes[0].Detail.Should().Contain("did not finish", "the report names what is missing");
        (await retry).Success.Should().BeTrue("the later request is answered");
        slow.HasObservers.Should().BeTrue("giving up the wait does not cancel the step");
        slow.OnError(new InvalidOperationException("the step failed late"));
        (await Stored(batch, ct)).Should().HaveCount(batch.Count, "the row was reported as kept, so it stays");
    }

    /// <summary>
    /// 🚨 Another replica FINISHED the late row before this one settles it. A second run of a critical step
    /// then fails (its own node already exists), or a check refuses the re-issue; neither may remove a node
    /// that is complete and that a caller was told exists. Such a retry leaves this attempt's creation stamp
    /// and version 1 on the row, because the store's upsert keeps the first and writes the second again.
    /// </summary>
    /// <param name="trace">What the other replica left that can be seen.</param>
    [Theory(Timeout = 120_000)]
    [InlineData("the step's own node")]
    [InlineData("a rewritten row")]
    [InlineData("a rewritten row, and the re-issue is refused")]
    public async Task ANodeAnotherReplicaFinished_IsNeverRemoved(string trace)
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        if (trace == "the step's own node")
        {
            // The real critical step: a Space's creator grant, which is a create of a fixed path.
            var id = $"{Marker}space{Guid.NewGuid().ToString("N")[..8]}";
            batch = [new MeshNode(id) { Name = id, NodeType = "Space", State = MeshNodeState.Active }];
        }
        var late = batch[0];
        using var lost = await AnsweredUnknown(batch, ct);
        var settled = Settled(batch, ct);

        IObservable<Unit> TheOtherReplicaFinishesIt() => Storage.Inner.Read(late.Path, Mesh.JsonSerializerOptions)
            .Where(row => row is not null).Take(1)
            .SelectMany(row => Storage.Inner.Write(
                row! with { LastModified = MeshNode.StorageStableNow().AddSeconds(1) }, Mesh.JsonSerializerOptions))
            .Select(_ => Unit.Default);

        if (trace == "a rewritten row, and the re-issue is refused")
            refuses = path => path != late.Path
                ? Observable.Return(false)
                : Observable.Defer(() =>
                {
                    lost.Release(); // after the re-issue read "absent", before it is refused
                    return TheOtherReplicaFinishesIt().Select(_ => true);
                });
        else if (trace == "a rewritten row")
        {
            // It finishes the row while the settlement's own step is running, and that step then fails.
            step = Observable.Defer(TheOtherReplicaFinishesIt)
                .SelectMany(_ => Observable.Throw<Unit>(new InvalidOperationException("the step ran before")));
            lost.Release();
        }
        else
        {
            // Both rows are there before the settlement hears of either.
            using var quiet = Storage.HoldChangeFeed();
            lost.Release();
            await Storage.Inner.Write(PartitionOwnership.CreatorAdminGrant(late, Writer) with
                {
                    State = MeshNodeState.Active, Version = 1, CreatedDate = MeshNode.StorageStableNow(),
                }, Mesh.JsonSerializerOptions)
                .Should().Within(TestTimeouts.Convergence).Emit("the other replica's grant", ct);
        }
        TheStoreAnswersAgain();
        var outcomes = await settled;

        (await Stored([late], ct)).Should().ContainSingle("a finished node is never removed: " + outcomes[0].Detail);
        outcomes[0].Verdict.Should().Be(PendingWriteVerdict.Dropped, "the settlement reports what it could not decide");
        outcomes[0].Detail.Should().Contain("had been stored").And.Contain("It is kept");
    }

    /// <summary>A post-creation step of a late row fails in time: the unfinished row is removed, as in any
    /// create. That it is recognised as unedited pins the version the batch wrote. With a journal another
    /// process may have settled the same record, so there the row stays and is reported.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AStepThatFails_RemovesTheUnfinishedRow()
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        using var lost = await AnsweredUnknown(batch, ct);

        var settled = Settled(batch, ct);
        // Before the release: the late row's own commit already starts the settlement.
        step = Observable.Throw<Unit>(new InvalidOperationException("the step failed"));
        lost.Release();
        TheStoreAnswersAgain();
        var outcomes = await settled;

        outcomes[0].Verdict.Should().Be(PendingWriteVerdict.Dropped);
        outcomes[0].Detail.Should().Contain("had been stored, but a post-creation step failed: the step failed");
        handlerRan.Should().Contain(batch[0].Path, "CONTROL: the late row's step ran");
        if (Journal is null)
            (await Stored(batch, ct)).Should().BeEmpty("no node stays without a step its type requires");
        else
            (await Stored(batch, ct)).Select(n => n.Path).Should().Equal(batch[0].Path);
    }

    /// <summary>
    /// The re-issue is REFUSED by a check, and the lost write lands just then. Its row must not get the
    /// writer's post-creation steps past that judgement; the unfinished row goes.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ARowThatLandsBehindAJudgedRefusal_IsRemoved_NotCompleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        using var lost = await AnsweredUnknown(batch, ct);

        var settled = Settled(batch, ct);
        refuses = path => path != batch[0].Path
            ? Observable.Return(false)
            : Observable.Defer(() =>
            {
                lost.Release(); // after the re-issue read "absent", before it is refused
                return Observable.Interval(TimeSpan.FromMilliseconds(20))
                    .SelectMany(_ => Storage.Inner.Read(path, Mesh.JsonSerializerOptions))
                    .Where(row => row is not null).Take(1).Select(_ => true);
            });
        TheStoreAnswersAgain();
        var outcomes = await settled;

        outcomes.Select(o => o.Verdict).Should().Equal(
            PendingWriteVerdict.Dropped, PendingWriteVerdict.Landed, PendingWriteVerdict.Landed);
        outcomes[0].Detail.Should().Contain("no longer allowed").And.Contain("had been stored");
        handlerRan.Should().Equal(batch.Skip(1).Select(n => n.Path), "a refused create gets no post-creation step");
        (await Stored(batch, ct)).Any(n => n.Path == batch[0].Path).Should().Be(Journal is not null,
            "the unfinished row goes, unless another process may have settled the journalled record");
    }
}

/// <summary>The same cases with a journal: each record is then a file write away from the ledger, and the
/// caller must still not be answered before the last one is in.</summary>
public class AJournalledBatchWhoseAnswerWasLostIsSettledTest(ITestOutputHelper output)
    : ABatchWhoseAnswerWasLostIsSettledTest(output)
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"mw-lost-batch-{Guid.NewGuid():N}");

    /// <inheritdoc />
    protected override string? Journal => directory;

    /// <summary>The journal cannot be written, so nothing will settle the batch: the caller is told that,
    /// and is not told that sending the request again is safe.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ABatchThatCannotBeRecorded_IsAnsweredWithoutAPromise()
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = NewBatch();
        using var lost = Storage.LoseWriteAnswer(batch[0].Path);
        await File.WriteAllTextAsync(directory, "a file where the journal directory belongs", ct);

        var answer = await CreateBatch(batch, ct);

        lost.ArrivalCount.Should().Be(1, "CONTROL: the batch write really lost its answer");
        Ledger.Pending.Should().BeEmpty("CONTROL: nothing could be recorded");
        answer.Error.Should().Contain("Read the nodes before sending the request again");
        answer.Error.Should().NotContain("The platform settles this");
        answer.RejectionReason.Should().Be(NodeCreationRejectionReason.Unknown,
            "Unavailable would tell the caller to send the same request again");
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (File.Exists(directory))
            File.Delete(directory);
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}
