using System;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The rig of Systemorph/MeshWeaver#10447: a node whose store writes take their turn in a
/// <see cref="SerialWriteLane"/>, the way the Postgres backend writes, and a delete that starts while one is
/// still on its way.
/// </summary>
public abstract class DeleteWaitsForAnEarlierWriteTestBase(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private protected readonly LatentDeleteStorageAdapter Store = new(new InMemoryStorageAdapter());

    /// <summary>Ends every write that was left hanging, so the mesh can stop.</summary>
    protected readonly TaskCompletionSource<int> Hang = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One stage budget of the delete.</summary>
    protected virtual TimeSpan Budget => TimeSpan.FromSeconds(4);

    /// <summary>The running test's cancellation.</summary>
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected RecentlyDeletedRegistry Registry =>
        Mesh.ServiceProvider.GetRequiredService<RecentlyDeletedRegistry>();

    /// <summary>The outermost adapter, the one every writer goes through.</summary>
    protected IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStorageAdapter>(Store);
            services.AddSingleton(new MeshOperationOptions { Timeout = Budget });
            return services;
        }));

    /// <summary>A write lane of the mesh, on a budget of its own.</summary>
    protected SerialWriteLane Lane(string name)
    {
        var pools = Mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>();
        return pools.GetSerialLane($"pg:{name}", pools.Get($"pg-write:{name}"));
    }

    /// <summary>Queues <paramref name="count"/> writes that each hold the lane for <paramref name="each"/>.</summary>
    protected static IDisposable Occupy(SerialWriteLane lane, int count, TimeSpan each)
        => new CompositeDisposable(Enumerable.Range(0, count).Select(_ => lane
            .Run(async ct =>
            {
                await Task.Delay(each, ct);
                return 0;
            }).Subscribe(_ => { }, _ => { })));

    /// <summary>A stored node whose further writes go through <paramref name="lane"/>.</summary>
    protected async Task<MeshNode> Seed(string id, SerialWriteLane lane)
    {
        var node = await NodeFactory.CreateNode(
                new MeshNode(id, TestPartition) { Name = "seed", NodeType = "Markdown" })
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: Ct);
        Store.LatencyRoot = node.Path;
        Store.WriteLane = lane;
        return node;
    }

    /// <summary>Starts the write the delete has to wait for.</summary>
    protected IDisposable StartWrite(MeshNode node, Action? landed = null)
        => Storage.Write(node with { Name = "written before the delete" }, Mesh.JsonSerializerOptions)
            .Subscribe(_ => landed?.Invoke(), _ => { });

    /// <summary>Runs a delete to its answer and measures it.</summary>
    protected async Task<(Notification<bool> Answer, TimeSpan Took)> Delete(string path)
    {
        var asked = Stopwatch.GetTimestamp();
        var answer = await NodeFactory.DeleteNode(path).Materialize().Take(1)
            .Select(answer => (answer, Stopwatch.GetElapsedTime(asked)))
            .Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: Ct);
        Output.WriteLine($"delete answered after {answer.Item2.TotalSeconds:0.0}s: {answer.answer.Kind} "
                         + answer.answer.Exception?.Message);
        return answer;
    }

    /// <summary>Completes once the delete of <paramref name="path"/> has begun.</summary>
    protected Task DeleteHasBegun(string path) => ScopeIs(path, open: true);

    /// <summary>Waits until a delete of <paramref name="path"/> is, or is no longer, in flight.</summary>
    protected async Task ScopeIs(string path, bool open)
        => await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Select(_ => Registry.IsUnderActiveDeletion(path, out var _))
            .Where(active => active == open)
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: Ct);

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        Hang.TrySetResult(0);
        await base.DisposeAsync();
    }
}

/// <summary>
/// Systemorph/MeshWeaver#10447: a delete first waits for the writes admitted before it began. A write that is
/// only QUEUED in a lane that keeps serving others is waiting its turn, so the delete waits on, within a
/// bound, and tells its caller; a write that is stuck still fails it after one budget.
/// </summary>
public class DeleteWaitsForAWriteQueuedInAMovingLaneTest(ITestOutputHelper output)
    : DeleteWaitsForAnEarlierWriteTestBase(output)
{
    private static readonly TimeSpan HoldEach = TimeSpan.FromMilliseconds(700);
    private const string StuckIsExpected = "the delete must give up on this write; that is the subject";

    [Fact]
    public async Task ADeleteWaitsForAWriteThatIsQueuedBehindOthers()
    {
        var lane = Lane("10447-moving");
        var node = await Seed("settle-queued", lane);
        using var others = Occupy(lane, 10, HoldEach);
        var landed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = Stopwatch.GetTimestamp();
        using var write = StartWrite(node, () => landed.TrySetResult(Stopwatch.GetTimestamp()));

        var (answer, _) = await Delete(node.Path);

        answer.Exception.Should().BeNull("the write was waiting its turn in a moving lane, not stuck");
        Stopwatch.GetElapsedTime(asked, await landed.Task.WaitAsync(TestTimeouts.Convergence, Ct))
            .Should().BeGreaterThan(Budget, "the write must wait longer than one stage budget");
        (await Store.Inner.Exists(node.Path).Should().Within(TestTimeouts.Convergence)
            .Emit(cancellationToken: Ct)).Should().BeFalse("the node must be gone");
    }

    /// <summary>
    /// The interface posts the request from its own hub and waits for the answer with that hub's request
    /// timeout. The wait is far longer than that timeout here, so only progress reports can carry it.
    /// </summary>
    [Fact]
    public async Task ThePersonWhoDeletesIsToldAndKeepsWaiting()
    {
        var deadline = TimeSpan.FromSeconds(3);
        var client = GetClient(c => ConfigureClient(c).WithRequestTimeout(deadline));
        var lane = Lane("10447-interface");
        var node = await Seed("settle-interface", lane);
        using var others = Occupy(lane, 10, HoldEach);
        using var write = StartWrite(node);

        var asked = Stopwatch.GetTimestamp();
        var reply = await LongDeleteKeepsItsCallerTest.Delete(client, node.Path)
            .Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: Ct);

        reply.Message.Success.Should().BeTrue(reply.Message.Error ?? "the delete must succeed");
        Stopwatch.GetElapsedTime(asked).Should().BeGreaterThan(deadline,
            "the wait must outlive the caller's own timeout, or this shows nothing");
    }

    /// <summary>A write that runs and never ends is not excused by another lane that moves.</summary>
    [Fact]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.DeleteStage, StuckIsExpected)]
    public async Task AStuckWriteStillFailsTheDeleteAfterOneBudget()
    {
        var node = await Seed("settle-stuck", Lane("10447-stuck"));
        Store.InWriteLane = _ => Hang.Task;
        using var unrelated = Occupy(Lane("10447-unrelated"), 40, HoldEach);
        using var write = StartWrite(node);

        var (answer, took) = await Delete(node.Path);

        answer.Exception.Should().NotBeNull("the write never ends");
        answer.Exception?.Message.Should().Contain("running in write lane 'pg:10447-stuck'");
        took.Should().BeLessThan(Budget * 2, "an unrelated lane must not buy a stuck write more time");
    }

    [Fact]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.DeleteStage, StuckIsExpected)]
    public async Task AWriteQueuedBehindAStuckOneFailsTheDeleteAfterOneBudget()
    {
        var lane = Lane("10447-blocked");
        var node = await Seed("settle-blocked", lane);
        using var head = lane.Run(_ => Hang.Task).Subscribe(_ => { }, _ => { });
        using var write = StartWrite(node);

        var (answer, took) = await Delete(node.Path);

        answer.Exception.Should().NotBeNull("the lane never moves");
        answer.Exception?.Message.Should().Contain("queued in write lane 'pg:10447-blocked', which is stuck");
        took.Should().BeLessThan(Budget * 2, "a lane that stands still buys no time");
    }

    /// <summary>The importers bound a whole delete themselves, so patience must end by the clock.</summary>
    [Fact]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.DeleteStage, StuckIsExpected)]
    public async Task TheWaitEndsWithinThreeBudgetsEvenWhileTheLaneMoves()
    {
        var lane = Lane("10447-endless");
        var node = await Seed("settle-endless", lane);
        using var others = Occupy(lane, 60, HoldEach);
        using var write = StartWrite(node);

        var (answer, took) = await Delete(node.Path);

        answer.Exception.Should().NotBeNull("the queue is longer than the delete may wait");
        answer.Exception?.Message.Should().Contain("which is moving");
        took.Should().BeGreaterThan(Budget * 2, "a moving lane is worth waiting for");
        took.Should().BeLessThan(Budget * 4, "three budgets and the stages before the wait");
    }

    [Fact]
    public async Task AWriteThatArrivesWhileTheDeleteWaitsIsRefusedByName()
    {
        var lane = Lane("10447-late");
        var node = await Seed("settle-late", lane);
        using var others = Occupy(lane, 10, HoldEach);
        using var write = StartWrite(node);
        var delete = Delete(node.Path);
        await DeleteHasBegun(node.Path);

        var late = await Storage.Write(node with { Name = "too late" }, Mesh.JsonSerializerOptions)
            .Materialize().Take(1)
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: Ct);
        delete.IsCompleted.Should().BeFalse("the delete must still be waiting when the late write arrives");

        late.Exception.Should().BeOfType<SubtreeDeletionInFlightException>("the writer must be told, not ignored");
        late.Exception?.Message.Should().Contain(node.Path);
        (await delete).Answer.Exception.Should().BeNull();
    }
}

/// <summary>#10447: a stopping process must not sit out a delete's wait for an earlier write.</summary>
public class ADeleteWaitingForAWriteEndsWithTheProcessTest(ITestOutputHelper output)
    : DeleteWaitsForAnEarlierWriteTestBase(output)
{
    /// <summary>Far beyond the test's own patience: only the shutdown can end the wait.</summary>
    protected override TimeSpan Budget => TimeSpan.FromMinutes(5);

    [Fact]
    public async Task TheWaitEndsWhenTheMeshShutsDown()
    {
        var node = await Seed("settle-shutdown", Lane("10447-shutdown"));
        Store.InWriteLane = _ => Hang.Task;
        using var write = StartWrite(node);
        using var delete = NodeFactory.DeleteNode(node.Path).Subscribe(_ => { }, _ => { });
        await DeleteHasBegun(node.Path);
        var registry = Registry;

        Mesh.Dispose();

        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Where(_ => !registry.IsUnderActiveDeletion(node.Path, out var _))
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the delete lets go of the node while the write still hangs", cancellationToken: Ct);
        Hang.Task.IsCompleted.Should().BeFalse("the write must still hang, or its end is what ended the wait");
    }
}
