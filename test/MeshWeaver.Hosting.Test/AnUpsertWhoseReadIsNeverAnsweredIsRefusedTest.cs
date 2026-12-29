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

    [Fact]
    [ExpectsTimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled,
        "the bound on the upsert's read of the stored node, fired on the virtual clock, is the behaviour under test")]
    public async Task TheCallerIsToldThatNothingWasWritten()
    {
        var path = $"{TestPartition}/{NodeId}";
        Store.NeverAnswerReadsOf(path);

        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var pending = access.RunAsSystem(() => ObserveNodeOperation(
                new CreateOrUpdateNodeRequest(new MeshNode(NodeId, TestPartition)
                {
                    Name = "Never written", NodeType = "Markdown"
                })))
            .FirstAsync().Await(TestContext.Current.CancellationToken);
        await Store.ReadSilent.Should().Within(TestTimeouts.Convergence).Emit(
            "the upsert asks the store for the node before it decides between create and update");
        pending.IsCompleted.Should().BeFalse("the store has not answered and the clock has not moved");

        var budget = (Mesh.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
            .NestedTimeout;
        clock.AdvanceBy(budget);

        var answer = await pending.WaitAsync(TestTimeouts.Quick, TestContext.Current.CancellationToken);
        answer.Message.Success.Should().BeFalse();
        answer.Message.Error.Should().Contain("the read of the stored node gave no answer");
        answer.Message.Error.Should().Contain("nothing was written");

        // Asked below the silent read: the refusal's claim holds.
        var stored = await rows.Read(path, Mesh.JsonSerializerOptions)
            .FirstAsync().Await(TestContext.Current.CancellationToken);
        stored.Should().BeNull();
    }
}
