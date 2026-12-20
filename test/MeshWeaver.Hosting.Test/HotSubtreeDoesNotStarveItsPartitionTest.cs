using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 MeshWeaver#9339 (one family with #9337, #9572 and MeshWeaver.Plugins#7879): a HOT subtree of a
/// partition must not refuse creates into the partition's OTHER subtrees.
///
/// <para><b>The defect.</b> The Postgres backend writes each top-level subtree of a partition
/// through a serial lane of its own (MeshWeaver.Plugins#6607), so one slow subtree holds back only
/// itself — in the store. But the create write stage in front of the store
/// (<c>CreateWriteAdmission</c>, #8822) counted slots per PARTITION: a hot subtree's creates took
/// every slot, each of them queued in that one serial lane, and a create into a quiet subtree
/// waited behind them until its cutoff refused it "the write stage of partition … stayed saturated".
/// On the control instance (12-18) that read "8 writing, 162 waiting": webhook inbox and review
/// verdict creates in <c>Hosting</c> refused while the triage threads' subtree was hot.</para>
///
/// <para><b>What must hold.</b> With a hot subtree's inserts running past the create budget and
/// more of its creates queued, a create into a sibling subtree is admitted at once and commits.</para>
/// </summary>
[ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled,
    "the hot subtree's creates run past their verdict deadline by design: they are the load under which the sibling create must still land")]
public class HotSubtreeDoesNotStarveItsPartitionTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>The create budget (rung 1) for this mesh.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    /// <summary>How long each hot insert runs once its lane starts it — well past the budget.</summary>
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(6);

    /// <summary>Slots of one partition; the per-subtree share stays at its default.</summary>
    private const int PartitionSlots = 4;

    private readonly HotRowLaneStorageAdapter _store = new(new InMemoryStorageAdapter(), lanePerSubtree: true);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
            {
                // Registered BEFORE the bootstrap's TryAddSingleton, so this IS the store of record.
                services.AddSingleton<IStorageAdapter>(_store);
                return services.AddSingleton(new MeshOperationOptions
                {
                    Timeout = Budget,
                    CreateWritesInFlightPerPartition = PartitionSlots,
                });
            }));

    [Fact(Timeout = 120000)]
    public async Task ACreateIntoAQuietSubtree_IsAdmittedAndCommits_WhileASiblingSubtreeIsSaturated()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid().ToString("N")[..8];
        var hotRoot = $"{TestPartition}/hot-{run}";
        var quietRoot = $"{TestPartition}/inbox-{run}";
        foreach (var root in new[] { hotRoot, quietRoot })
            (await Create(root).Should().Within(TestTimeouts.Convergence)
                .Emit($"{root} is created before the load starts", cancellationToken: ct)).Success.Should().BeTrue();

        // More hot creates than the partition has slots, each insert running past the budget: before
        // the subtree cap they took every slot, queued one behind the other in the hot lane.
        var leavesBefore = _store.LeavesRun;
        var hotPaths = Enumerable.Range(0, PartitionSlots + 2).Select(i => $"{hotRoot}/h{i}").ToArray();
        foreach (var path in hotPaths)
            _store.SlowInsert(path, Hold);
        var hotAnswers = hotPaths.Select(Create).Merge().ToList().Replay(1);
        using var hotConnection = hotAnswers.Connect();
        await Observable.Interval(TimeSpan.FromMilliseconds(20))
            .Where(_ => _store.LeavesRun > leavesBefore)
            .Take(1)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the first hot insert is running", cancellationToken: ct);

        var started = DateTimeOffset.UtcNow;
        var answer = await Create($"{quietRoot}/event-1").Should().Within(Budget + TimeSpan.FromSeconds(15))
            .Emit("the create into the quiet subtree is answered", cancellationToken: ct);
        var took = DateTimeOffset.UtcNow - started;
        Output.WriteLine($"quiet create answered after {took.TotalSeconds:0.00}s: success={answer.Success} {answer.RejectionReason}: {answer.Error}");

        answer.Success.Should().BeTrue(
            "a create into a quiet subtree must not be refused behind a hot sibling subtree — "
            + $"answered: {answer.RejectionReason}: {answer.Error}");
        took.Should().BeLessThan(Budget, "its own lane is idle, so it commits without waiting for the hot subtree");


        // The load was real: every hot create is answered, and the one whose insert was running
        // when its budget passed is the declared "reached no verdict" stall.
        var hotResults = await hotAnswers.Should().Within(Hold + TimeSpan.FromSeconds(15))
            .Emit("every hot create is answered", cancellationToken: ct);
        Output.WriteLine("hot creates: " + string.Join("; ", hotResults.Select(r => $"{r.Success}/{r.RejectionReason}")));
        hotResults.Should().HaveCount(hotPaths.Length);
        hotResults.Should().Contain(r => !r.Success && (r.Error ?? "").Contains("reached no verdict"),
            "the hot subtree's running insert outlives its budget");
    }

    private IObservable<CreateNodeResponse> Create(string path) =>
        ObserveNodeOperation(new CreateNodeRequest(MeshNode.FromPath(path) with
            {
                Name = path.Split('/')[^1],
                NodeType = "Markdown",
                State = MeshNodeState.Active,
            }))
            .Select(d => d.Message)
            .Take(1);

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _store.Dispose();
    }
}
