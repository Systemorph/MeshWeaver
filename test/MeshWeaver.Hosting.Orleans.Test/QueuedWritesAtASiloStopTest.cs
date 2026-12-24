using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// 🚨 #9684: writes that hubs ACKNOWLEDGED, still queued on one write lane when their silo stops. The stop
/// waited a flat time for the hubs and then disposed the lane, which refuses whatever is still queued —
/// although the lane was working through it. The refused state was held by nothing else: the next
/// activation reads the older row. Before the fix 10 of these 12 writes were lost, and with production's
/// 15 s bound the tail of a longer queue was.
/// </summary>
[Collection(nameof(ProcessDumping))]
public class QueuedWritesAtASiloStopTest(QueuedWritesAtASiloStopTest.Cluster mesh, ITestOutputHelper output)
    : IClassFixture<QueuedWritesAtASiloStopTest.Cluster>
{
    private const int Nodes = 12;

    /// <summary>Every acknowledged write is in the store once the silo has stopped.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AcceptedWrites_StillQueuedWhenTheSiloStops_ReachTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        const int owner = 1;
        var paths = await QueuedWrites.ActivateOn(mesh, owner, Nodes, ct);
        QueuedWrites.PutOnOneLane(mesh, owner, TimeSpan.FromMilliseconds(400));

        var access = mesh.Silo(owner).GetRequiredService<AccessService>();
        foreach (var path in paths)
        {
            var own = mesh.Hub(owner).GetHostedHub(new Address(path), HostedHubCreation.Never);
            Assert.NotNull(own);
            await access.RunAsSystem(() => own.GetWorkspace().GetMeshNodeStream().Update(n => n with { Name = "v2" }))
                .Should().Within(TestTimeouts.Convergence).Emit("the owner acknowledges the write", ct);
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await mesh.Drain(owner);
        output.WriteLine($"stop took {clock.Elapsed}");

        var lost = paths.Where(p => mesh.Stored(p)?.Name != "v2").ToArray();
        output.WriteLine($"lost {lost.Length} of {Nodes}");
        lost.Should().BeEmpty("a write the owner acknowledged must be in the store after an orderly stop");

        // And it is what the next activation, on the silo that is left, goes on from.
        var reader = mesh.Silo(0);
        var read = await reader.GetRequiredService<AccessService>().RunAsSystem(() => paths
                .Select(p => reader.GetRequiredService<IMeshNodeStreamCache>()
                    .GetStream(p, mesh.Hub(0).JsonSerializerOptions).Take(1).Select(n => n.Name))
                .Merge().ToList())
            .Should().Within(TestTimeouts.Convergence).Emit("the survivor activates every node", ct);
        read.Should().OnlyContain(name => name == "v2", "the next activation starts from the acknowledged state");
    }

    /// <summary>Its own cluster: the case stops a silo.</summary>
    public class Cluster : QueuedWritesCluster;
}

/// <summary>
/// The same stop, with the writes sent by ANOTHER silo. Such a patch is saved by the owner's post-commit
/// flush, which queues on the lane on its own: the hub's dispose has nothing left to write and settles
/// while the patch still waits, so waiting for the hubs alone does not cover it (#9684). Before the fix 11
/// of the 12 were lost. The caller was not told otherwise: it hears that its write is NOT confirmed.
/// </summary>
[Collection(nameof(ProcessDumping))]
public class ARemoteCallersQueuedWriteAtASiloStopTest(ARemoteCallersQueuedWriteAtASiloStopTest.Cluster mesh, ITestOutputHelper output)
    : IClassFixture<ARemoteCallersQueuedWriteAtASiloStopTest.Cluster>
{
    private const int Nodes = 12;

    /// <summary>The accepted patches are saved, and no caller hears "landed" for one that is not.</summary>
    [Fact(Timeout = 240_000)]
    public async Task ItsPatchesAreSaved_AndNoCallerIsToldOtherwise()
    {
        var ct = TestContext.Current.CancellationToken;
        const int owner = 1;
        var paths = await QueuedWrites.ActivateOn(mesh, owner, Nodes, ct);
        QueuedWrites.PutOnOneLane(mesh, owner, TimeSpan.FromMilliseconds(400));

        var caller = mesh.Hub(0);
        var access = mesh.Silo(0).GetRequiredService<AccessService>();
        var cache = mesh.Silo(0).GetRequiredService<IMeshNodeStreamCache>();
        var verdicts = access.RunAsSystem(() => paths
                .Select(path => cache.Update(path, n => n with { Name = "v2" }, caller.JsonSerializerOptions)
                    .Take(1)
                    .Select(n => (Path: path, Verdict: $"ok {n.Name}"))
                    .Catch((Exception ex) => Observable.Return((Path: path, Verdict: $"{ex.GetType().Name}: {ex.Message}"))))
                .Merge())
            .Replay();
        using var connection = verdicts.Connect();
        // The first write is through, so the others are queued behind it on the owner's lane.
        await verdicts.Take(1).Should().Within(TestTimeouts.Convergence).Emit("the first write lands", ct);

        await mesh.Drain(owner);
        var answers = await verdicts.ToList().Timeout(TestTimeouts.Convergence).RunAsync(ct);
        foreach (var (path, verdict) in answers)
            output.WriteLine($"stored={mesh.Stored(path)?.Name} told={verdict}");
        answers.Count.Should().Be(Nodes, "every caller gets an answer");
        answers.Where(a => a.Verdict == "ok v2" && mesh.Stored(a.Path)?.Name != "v2").Should().BeEmpty(
            "a caller must not be told its write landed when the store does not hold it");
        paths.Where(p => mesh.Stored(p)?.Name != "v2").Should().BeEmpty(
            "the owner accepted every patch before the stop, and its lane was still working through them");
    }

    /// <summary>Its own cluster: the case stops a silo.</summary>
    public class Cluster : QueuedWritesCluster;
}

/// <summary>
/// #9684, the other way to miss the lane: a hub that is still waiting for an answer when its silo stops.
/// Its dispose flush runs only after that wait, by which time the stop has disposed the lanes. The write
/// is therefore saved when it is made, not when the hub has finished waiting.
/// </summary>
[Collection(nameof(ProcessDumping))]
public class AQuiescingHubsWriteAtASiloStopTest(AQuiescingHubsWriteAtASiloStopTest.Cluster mesh, ITestOutputHelper output)
    : IClassFixture<AQuiescingHubsWriteAtASiloStopTest.Cluster>
{
    private sealed record NeverAnswered : IRequest<object>;

    /// <summary>A write acknowledged while the hub waits is in the store after the stop.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AWriteOfAHubThatStillWaitsForAnAnswer_ReachesTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        const int owner = 1;
        var path = (await QueuedWrites.ActivateOn(mesh, owner, 1, ct)).Single();
        QueuedWrites.PutOnOneLane(mesh, owner, TimeSpan.Zero);
        var own = mesh.Hub(owner).GetHostedHub(new Address(path), HostedHubCreation.Never);
        Assert.NotNull(own);
        var access = mesh.Silo(owner).GetRequiredService<AccessService>();

        // The hub asks something that never answers, so its teardown holds in its quiesce phase.
        var silent = own.GetHostedHub(new Address("silent", "one"), c => c
            .WithHandler<NeverAnswered>((_, request) => request.Processed()));
        using var asked = access.RunAsSystem(() => own.Observe(new NeverAnswered(), o => o.WithTarget(silent.Address)))
            .Subscribe(_ => { }, _ => { });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var drained = mesh.Drain(owner);
        await own.ShuttingDown.Should().Within(TestTimeouts.Convergence).Emit("the stop disposes the hub", ct);
        await access.RunAsSystem(() => own.GetWorkspace().GetMeshNodeStream().Update(n => n with { Name = "v2" }))
            .Should().Within(TestTimeouts.Convergence).Emit("the owner acknowledges the write", ct);

        await drained;
        output.WriteLine($"stop took {clock.Elapsed}; stored={mesh.Stored(path)?.Name}");

        mesh.Stored(path)?.Name.Should().Be("v2",
            "the owner acknowledged the write; the answer the hub still waits for has nothing to do with saving it");
    }

    /// <summary>Hubs that wait ten seconds for an answer, against a stop that waits one.</summary>
    public class Cluster : QueuedWritesCluster
    {
        protected override Type SiloConfiguratorType => typeof(Configurator);
    }

    /// <inheritdoc />
    public class Configurator : QueuedWritesSiloConfigurator
    {
        protected override MeshBuilder ConfigureAdditional(MeshBuilder builder)
            => base.ConfigureAdditional(builder)
                .ConfigureDefaultNodeHub(config => config.WithQuiesceTimeout(TimeSpan.FromSeconds(10)));
    }
}

/// <summary>What the cases above arrange: nodes activated on one silo, their writes on one slow lane.</summary>
internal static class QueuedWrites
{
    /// <summary>Creates nodes named v1 and proves each is activated on silo <paramref name="owner"/>.</summary>
    public static async Task<ImmutableArray<string>> ActivateOn(
        FaultInjectionCluster mesh, int owner, int count, CancellationToken ct)
    {
        var services = mesh.Silo(owner);
        var hub = mesh.Hub(owner);
        var access = services.GetRequiredService<AccessService>();
        var ns = $"stop-{Guid.NewGuid():N}";
        var paths = ImmutableArray<string>.Empty;
        for (var i = 0; i < count; i++)
        {
            var path = $"{ns}/n{i}";
            await access.RunAsSystem(() => services.GetRequiredService<IMeshService>().CreateNode(
                    new MeshNode($"n{i}", ns) { Name = "v1", NodeType = "Markdown", State = MeshNodeState.Active }))
                .Should().Within(TestTimeouts.Convergence).Emit("the node is created", ct);
            await access.RunAsSystem(() => hub.NodeOperationIssuingHub()
                    .Observe(new PingRequest(), o => o.WithTarget(new Address(path))))
                .Should().Within(TestTimeouts.Convergence).Emit("the owner answers", ct);
            hub.GetHostedHub(new Address(path), HostedHubCreation.Never).Should().NotBeNull(
                $"{path} must be activated on silo {owner}, or the stop has nothing of it to flush");
            paths = paths.Add(path);
        }
        return paths;
    }

    /// <summary>Sends the silo's writes through one lane, as PostgreSQL does for one partition's subtree.</summary>
    public static void PutOnOneLane(FaultInjectionCluster mesh, int silo, TimeSpan roundTrip)
    {
        var registry = mesh.Silo(silo).GetRequiredService<IoPoolRegistry>();
        mesh.Storage(silo).WriteThroughLanes(
            _ => registry.GetSerialLane("pg:test:stop", registry.Get(IoPoolNames.FileSystem)), roundTrip);
    }
}

/// <summary>Two silos whose stop waits one second, not fifteen, for the hubs' disposals.</summary>
public abstract class QueuedWritesCluster : FaultInjectionCluster
{
    protected override Type SiloConfiguratorType => typeof(QueuedWritesSiloConfigurator);
}

/// <inheritdoc />
// It builds an IoPoolSiloTeardown, which can dump the process — see ProcessDumping.
[Collection(nameof(ProcessDumping))]
public class QueuedWritesSiloConfigurator : FaultInjectionSiloConfigurator
{
    protected override MeshBuilder ConfigureAdditional(MeshBuilder builder)
        => builder.ConfigureServices(services =>
        {
            services.AddSingleton(sp => new IoPoolSiloTeardown(
                sp, sp.GetRequiredService<ILogger<IoPoolSiloTeardown>>())
            {
                DisposalBudget = TimeSpan.FromSeconds(1),
            });
            return services;
        });
}
