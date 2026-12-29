using System;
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
/// #9563: a create-or-update decides between create and update from a read of the stored node. When
/// the store never answers that read, the caller must still get a verdict — it used to wait out its
/// own request timeout behind a trail that ended at <c>HANDLER_EXIT</c>, unable to tell whether
/// anything had been written.
///
/// <para>The store is the real in-memory one, below the production decorators; only the read of the
/// one path stays silent. The bound is the production one, driven on the mesh's virtual clock.</para>
/// </summary>
public class AnUpsertWhoseReadIsNeverAnsweredIsRefusedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string NodeId = "never-answered-read";

    private readonly InMemoryStorageAdapter rows = new();
    private readonly SerializedVirtualClock clock = new();
    private ParkedWriteStorageAdapter? store;

    private ParkedWriteStorageAdapter Store => store ??= new ParkedWriteStorageAdapter(rows);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services => services
            .AddSingleton<IStorageAdapter>(Store)
            .AddSingleton(new CreateVerdictClock(clock))));

    private string Path => $"{TestPartition}/{NodeId}";

    private TimeSpan Bound =>
        (Mesh.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions()).NestedTimeout;

    [Fact]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled,
        "the bound on the upsert's read of the stored node, fired on the virtual clock, is the behaviour under test")]
    public async Task TheCallerIsToldThatNothingWasWritten_AndALateAnswerWritesNothing()
    {
        var pending = await UpsertWithAWaitingRead();

        clock.AdvanceBy(Bound);

        var answer = await pending.WaitAsync(TestTimeouts.Quick, TestContext.Current.CancellationToken);
        answer.Message.Success.Should().BeFalse();
        answer.Message.Error.Should().Contain("the read of the stored node gave no answer");
        answer.Message.Error.Should().Contain("nothing was written");

        // The store answers after all: "absent", which is what makes an upsert create the node. The
        // caller has been told that nothing was written, so the answer must find nobody waiting.
        Store.AnswerReads();
        // The next upsert runs on the same node-operation hub, so whatever the late answer could have
        // started there is ahead of it.
        var next = await Upsert($"{NodeId}-next").WaitAsync(
            TestTimeouts.Convergence, TestContext.Current.CancellationToken);
        next.Message.Success.Should().BeTrue(next.Message.Error ?? "");

        (await Stored()).Should().BeNull("a refused upsert must not write when the store answers late");
    }

    /// <summary>
    /// CONTROL: the same waiting read, answered inside the bound, does lead to the write — so the case
    /// above is empty because of the refusal, not because this answer never writes.
    /// </summary>
    [Fact]
    public async Task AnAnswerInsideTheBound_StillWrites()
    {
        var pending = await UpsertWithAWaitingRead();

        clock.AdvanceBy(Bound - TimeSpan.FromSeconds(1));
        pending.IsCompleted.Should().BeFalse("the bound has not passed");
        Store.AnswerReads();

        var answer = await pending.WaitAsync(TestTimeouts.Convergence, TestContext.Current.CancellationToken);
        answer.Message.Success.Should().BeTrue(answer.Message.Error ?? "");
        (await Stored()).Should().NotBeNull();
    }

    private async Task<Task<IMessageDelivery<CreateOrUpdateNodeResponse>>> UpsertWithAWaitingRead()
    {
        Store.LeaveReadsUnanswered(Path);
        var pending = Upsert(NodeId);
        await Store.ReadSilent.Should().Within(TestTimeouts.Convergence).Emit(
            "the upsert asks the store for the node before it decides between create and update");
        pending.IsCompleted.Should().BeFalse("the store has not answered and the clock has not moved");
        return pending;
    }

    private Task<IMessageDelivery<CreateOrUpdateNodeResponse>> Upsert(string id)
        => Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() => ObserveNodeOperation(
                new CreateOrUpdateNodeRequest(new MeshNode(id, TestPartition)
                {
                    Name = "Upserted", NodeType = "Markdown"
                })))
            .FirstAsync().Await(TestContext.Current.CancellationToken);

    /// <summary>The row in the store itself, asked below the read that waited.</summary>
    private Task<MeshNode?> Stored()
        => rows.Read(Path, Mesh.JsonSerializerOptions).FirstAsync().Await(TestContext.Current.CancellationToken);
}
