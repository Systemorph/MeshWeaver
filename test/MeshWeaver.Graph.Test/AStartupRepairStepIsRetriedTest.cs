using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Graph.Security;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// #8935. <see cref="SelfTypedDeclarationDurableRepair"/> runs once per start. A step that met a store
/// that was away for a moment used to stay failed until the process started again; it is now tried
/// again on the same start, a bounded number of times and at growing gaps. Virtual time throughout.
/// </summary>
public class AStartupRepairStepIsRetriedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private readonly TestScheduler time = new();

    /// <summary>The driver's "could not connect": a connection-class SQLSTATE.</summary>
    private sealed class StoreAway() : DbException("the store is away")
    {
        public override string SqlState => "08006";
    }

    private static MeshNode Fossil(string id) => new(id) { NodeType = id, Content = new NodeTypeDefinition() };

    /// <summary>Over the mesh's own store: the read, or the retype, faults once; the retry heals the row.</summary>
    [Theory]
    [InlineData(StorageLegs.Read)]
    [InlineData(StorageLegs.Write)]
    public async Task ARowTheFirstPassCouldNotReach_IsHealedOnTheSameStart(StorageLegs leg)
    {
        var ct = TestContext.Current.CancellationToken;
        var options = Mesh.JsonSerializerOptions;
        const string path = "SelfTypedFossil";
        var store = new FaultInjectingStorageAdapter(Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>());
        await store.Write(Fossil(path), options).Should().Within(TestTimeouts.Convergence).Emit("the fossil is stored", ct);
        var fault = store.FailOperations(path, leg, _ => new StoreAway(), times: 1);
        var stats = new SelfTypedDeclarationDurableRepair.SweepStats();

        var done = new List<bool>();
        using var sweep = SelfTypedDeclarationDurableRepair.SweepLanes(
                [run => SelfTypedDeclarationDurableRepair.Sweep(
                    store.ReadMany([path], options), store, "path routing", options, run, logger: null)],
                stats, logger: null, time)
            .Subscribe(_ => { }, () => done.Add(true));

        fault.ArrivalCount.Should().Be(1, "CONTROL: the first pass met the fault");
        done.Should().BeEmpty("the pass waits for its retry");
        time.AdvanceBy(StartupStepRetry.Gap(1).Ticks - 1);
        done.Should().BeEmpty("the gap has not passed");
        time.AdvanceBy(1);

        done.Should().Equal([true], "one retry was enough");
        var healed = await store.Read(path, options).Should().Within(TestTimeouts.Convergence).Emit("the row is read", ct);
        (healed?.NodeType).Should().Be(MeshNode.NodeTypePath);
        stats.Retyped.Should().Be(1);
        stats.Read.Should().Be(1, "a repeated lane counts its rows once");
        stats.FailureCount.Should().Be(0, "a step that succeeded in the end is not a failed step");
    }

    /// <summary>The hosted service runs its lanes through the retry, and drops a pending one when it is stopped.</summary>
    [Fact]
    public void TheHostedService_StopsItsRetriesWhenTheHostStops()
    {
        var service = new SelfTypedDeclarationDurableRepair(Mesh) { Scheduler = time };
        var fault = Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>()
            .FailOperations(_ => true, StorageLegs.Read, _ => new StoreAway(), description: "every path");

        service.StartAsync(TestContext.Current.CancellationToken).IsCompletedSuccessfully.Should().BeTrue(
            "a start never waits for the repair");
        var first = fault.ArrivalCount;
        first.Should().BePositive("CONTROL: the first pass met the fault");
        time.AdvanceBy(StartupStepRetry.Gap(1).Ticks);
        var second = fault.ArrivalCount;
        second.Should().BeGreaterThan(first, "the service retries on the same start");

        service.StopAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        time.AdvanceBy(TimeSpan.FromMinutes(10).Ticks);
        fault.ArrivalCount.Should().Be(second, "a stopped host runs no further retry");
        fault.Release();
    }

    /// <summary>A store that stays away: a bounded number of attempts at growing gaps, then ONE failed step.</summary>
    [Fact]
    public void AStoreThatStaysAway_EndsAfterGrowingGaps_WithOneFailedStep()
    {
        var attempts = new List<TimeSpan>();
        var healthy = 0;
        var stats = new SelfTypedDeclarationDurableRepair.SweepStats();
        var completed = false;

        using var sweep = SelfTypedDeclarationDurableRepair.SweepLanes(
                [
                    run => SelfTypedDeclarationDurableRepair.Sweep(
                        Observable.Defer(() =>
                        {
                            attempts.Add(TimeSpan.FromTicks(time.Clock));
                            return Observable.Throw<MeshNode>(new StoreAway());
                        }),
                        Store, "partition 'A'", Mesh.JsonSerializerOptions, run, logger: null),
                    run => SelfTypedDeclarationDurableRepair.Sweep(
                        Observable.Defer(() => { healthy++; return Observable.Empty<MeshNode>(); }),
                        Store, "partition 'B'", Mesh.JsonSerializerOptions, run, logger: null),
                ],
                stats, logger: null, time)
            .Subscribe(_ => { }, () => completed = true);

        healthy.Should().Be(1, "the next lane does not wait for the gap");
        time.AdvanceBy(TimeSpan.FromMinutes(10).Ticks);

        completed.Should().BeTrue("the retries are bounded");
        attempts.Should().HaveCount(1 + StartupStepRetry.MaxRetries);
        var gaps = attempts.Zip(attempts.Skip(1), (a, b) => b - a).ToList();
        gaps.Should().Equal(Enumerable.Range(1, StartupStepRetry.MaxRetries).Select(StartupStepRetry.Gap));
        gaps.Should().BeInAscendingOrder();
        healthy.Should().Be(1, "a lane without a fault is not run again");
        stats.FailureCount.Should().Be(1, "one step failed, however often it was tried");
        stats.Failures.Should().ContainSingle().Which.Should().Contain("partition 'A'");
    }

    /// <summary>A fault a retry cannot change is reported at once, as before.</summary>
    [Fact]
    public void AFaultThatIsNotTransient_IsNotRetried()
    {
        var reads = 0;
        var stats = new SelfTypedDeclarationDurableRepair.SweepStats();
        var completed = false;

        using var sweep = SelfTypedDeclarationDurableRepair.SweepLanes(
                [run => SelfTypedDeclarationDurableRepair.Sweep(
                    Observable.Defer(() =>
                    {
                        reads++;
                        return Observable.Throw<MeshNode>(new InvalidOperationException("a defect"));
                    }),
                    Store, "path routing", Mesh.JsonSerializerOptions, run, logger: null)],
                stats, logger: null, time)
            .Subscribe(_ => { }, () => completed = true);

        completed.Should().BeTrue("nothing is scheduled for a defect");
        reads.Should().Be(1);
        stats.FailureCount.Should().Be(1);
    }

    private IStorageAdapter Store => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage());
}
