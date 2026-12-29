using System;
using System.Diagnostics;
using System.Linq;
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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Systemorph/MeshWeaver#10447 - a delete first waits for the writes admitted before it began. When such a
/// write is only QUEUED in a write lane that keeps serving others, it is waiting its turn, not stuck, and the
/// delete must not give up on it after one stage budget. The commit stage has made that distinction since #1198
/// (<see cref="DeleteCommitQueuedBehindAMovingLaneTest"/>).
/// </summary>
public class DeleteWaitsForAWriteQueuedInAMovingLaneTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string LaneName = "pg:10447-moving-lane";
    private const int Holders = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan HoldEach = TimeSpan.FromMilliseconds(700);

    private readonly LatentDeleteStorageAdapter storage = new(new InMemoryStorageAdapter());

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStorageAdapter>(storage);
            services.AddSingleton(new MeshOperationOptions { Timeout = Budget });
            return services;
        }));

    [Fact(Timeout = 120000)]
    public async Task ADeleteWaitsForAWriteThatIsQueuedBehindOthers()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = Mesh.ServiceProvider.GetRequiredService<IoPoolRegistry>();
        var lane = registry.Get(LaneName);
        var node = await NodeFactory.CreateNode(
                new MeshNode("settle-queued-lane", TestPartition) { Name = "seed", NodeType = "Markdown" })
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);
        storage.LatencyRoot = node.Path;
        storage.WriteLane = lane;

        using var work = new CompositeDisposable();
        for (var i = 0; i < Holders; i++)
            work.Add(lane.InvokeObservable(_ => Observable.Timer(HoldEach)).Subscribe());
        SpinWait.SpinUntil(() => Behind(registry) >= Holders - 1, TestTimeouts.Convergence);

        // The write is admitted, and takes its place in the lane behind every holder.
        var asked = Stopwatch.GetTimestamp();
        long wrote = 0;
        work.Add(Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>()
            .Write(node with { Name = "queued before the delete" }, Mesh.JsonSerializerOptions)
            .Subscribe(_ => Interlocked.Exchange(ref wrote, Stopwatch.GetTimestamp())));

        var answered = await NodeFactory.DeleteNode(node.Path)
            .Materialize().Take(1)
            .Should().Within(TestTimeouts.WriteConvergence).Emit(cancellationToken: ct);
        var deleteTook = Stopwatch.GetElapsedTime(asked);
        SpinWait.SpinUntil(() => Interlocked.Read(ref wrote) != 0, TestTimeouts.Convergence);
        var writeTook = Stopwatch.GetElapsedTime(asked, Interlocked.Read(ref wrote));
        Output.WriteLine($"write landed after {writeTook.TotalSeconds:0.0}s, delete answered after "
                         + $"{deleteTook.TotalSeconds:0.0}s: {answered.Kind} {answered.Exception?.Message}");

        writeTook.Should().BeGreaterThan(Budget, "the write must wait longer than one stage budget");
        answered.Exception.Should().BeNull("the write was waiting its turn in a moving lane, not stuck");
        (await storage.Inner.Exists(node.Path).Should().Within(TestTimeouts.Convergence)
            .Emit(cancellationToken: ct)).Should().BeFalse("the node must be gone");
    }

    private static int Behind(IoPoolRegistry registry)
        => registry.Snapshot().FirstOrDefault(reading => reading.Name == LaneName).Admission?.BehindCap ?? 0;
}
