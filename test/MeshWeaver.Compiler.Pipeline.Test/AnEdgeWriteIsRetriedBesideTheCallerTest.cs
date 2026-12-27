using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data.Common;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// #9054. An edge write that met a store that was away for a moment left the build without its edges
/// until the next start. It is now tried again beside the caller (a start and a compile's publication
/// wait for the write, so they must not wait for the gaps), a bounded number of times. Virtual time.
/// </summary>
public class AnEdgeWriteIsRetriedBesideTheCallerTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Build = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly TestScheduler time = new();
    private readonly CapturingLogger log = new();
    private readonly string source = $"{TestPartition}/Retry{Guid.NewGuid():N}"[..30];
    private string EdgePath => DependencyEdgeSetPaths.PathFor(source);
    private FaultInjectingStorageAdapter Store => Mesh.ServiceProvider.GetRequiredService<FaultInjectingStorageAdapter>();

    /// <summary>The driver's "could not connect": a connection-class SQLSTATE.</summary>
    private sealed class StoreAway() : DbException("the store is away")
    {
        public override string SqlState => "08006";
    }

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder.AddFaultInjectingStorage());

    private DependencyEdgeSet Set(long? generation, string mvid = Build, string target = "Lib/A") => new()
    {
        Source = source,
        BuildMvid = mvid,
        StampVersion = generation,
        Edges = [new DependencyEdge { Target = target, Kind = DependencyEdgeKinds.NodeType }],
    };

    private async Task StoreTheType(string mvid = Build) =>
        await Store.Write(MeshNode.FromPath(source) with
            {
                NodeType = MeshNode.NodeTypePath,
                Version = 5,
                Content = new NodeTypeDefinition { LatestAssemblyMvid = mvid },
            }, Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the type is stored", TestContext.Current.CancellationToken);

    private async Task<DependencyEdgeSet?> Stored() =>
        (await Store.Read(EdgePath, Mesh.JsonSerializerOptions)
            .Should().Within(TestTimeouts.Convergence).Emit("the store answers", TestContext.Current.CancellationToken))
        ?.ContentAs<DependencyEdgeSet>(Mesh.JsonSerializerOptions);

    private static async Task Ends(IObservable<Unit> write, string because) =>
        await write.ToList().Should().Within(TestTimeouts.Convergence)
            .Emit(because, TestContext.Current.CancellationToken);

    private async Task WritePast(FaultSwitch fault)
    {
        await Ends(DependencyEdgeSetWriter.Write(Mesh, Set(5), log, time), "the caller does not wait for the retries");
        fault.ArrivalCount.Should().Be(1, "CONTROL: the write met the fault");
        (await Stored()).Should().BeNull("nothing is stored before the first gap has passed");
    }

    [Fact]
    public async Task ACompilesEdges_LandOnceTheStoreIsBack()
    {
        await StoreTheType();
        await WritePast(Store.FailOperations(EdgePath, StorageLegs.Write, _ => new StoreAway(), times: 1));

        time.AdvanceBy(StartupStepRetry.Gap(1).Ticks);

        ((await Stored())?.BuildMvid).Should().Be(Build);
        log.Errors.Should().BeEmpty("the edges are there");
    }

    [Fact]
    public async Task AnAdoptedBuildsEdges_LandOnceTheStoreIsBack()
    {
        await StoreTheType();
        var fault = Store.FailOperations(source, StorageLegs.Read, _ => new StoreAway(), times: 1);

        await Ends(DependencyEdgeSetWriter.WriteAdopted(Mesh, Set(null), log, time), "the adoption does not wait");
        fault.ArrivalCount.Should().Be(1, "CONTROL: the read of the record met the fault");
        time.AdvanceBy(StartupStepRetry.Gap(1).Ticks);

        var stored = await Stored();
        (stored?.BuildMvid).Should().Be(Build);
        (stored?.StampVersion).Should().Be(5L, "the generation is the record's, read by the retry");
    }

    /// <summary>A retry is late by design, so what happened during the gap wins.</summary>
    [Fact]
    public async Task ANewerBuildStoredDuringTheGap_IsKept()
    {
        await StoreTheType();
        await WritePast(Store.FailOperations(EdgePath, StorageLegs.Write, _ => new StoreAway(), times: 1));
        const string newer = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        await Ends(DependencyEdgeSetWriter.Write(Mesh, Set(6, newer, "Lib/B"), log, time), "the newer build's edges land");

        time.AdvanceBy(TimeSpan.FromMinutes(10).Ticks);

        ((await Stored())?.BuildMvid).Should().Be(newer);
    }

    [Fact]
    public async Task ATypeDeletedDuringTheGap_GetsNoEdgeRow()
    {
        await StoreTheType();
        await WritePast(Store.FailOperations(EdgePath, StorageLegs.Write, _ => new StoreAway(), times: 1));
        await Store.Delete(source).Should().Within(TestTimeouts.Convergence)
            .Emit("the type is deleted", TestContext.Current.CancellationToken);

        time.AdvanceBy(TimeSpan.FromMinutes(10).Ticks);

        (await Stored()).Should().BeNull();
        log.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task AStoreThatStaysAway_IsReportedOnce_AfterABoundedNumberOfAttempts()
    {
        await StoreTheType();
        var fault = Store.FailOperations(EdgePath, StorageLegs.Write, _ => new StoreAway());
        await WritePast(fault);

        var attemptsAt = new List<int>();
        foreach (var retry in Enumerable.Range(1, StartupStepRetry.MaxRetries))
        {
            log.Errors.Should().BeEmpty("retries are still to come");
            time.AdvanceBy(StartupStepRetry.Gap(retry).Ticks - 1);
            fault.ArrivalCount.Should().Be(retry, "the gap before retry {0} has not passed", retry);
            time.AdvanceBy(1);
            attemptsAt.Add(fault.ArrivalCount);
        }
        time.AdvanceBy(TimeSpan.FromMinutes(10).Ticks);

        attemptsAt.Should().Equal(Enumerable.Range(2, StartupStepRetry.MaxRetries));
        fault.ArrivalCount.Should().Be(1 + StartupStepRetry.MaxRetries, "the retries are bounded");
        log.Errors.Should().ContainSingle().Which.Should().Contain(source).And.Contain("no edge set for this build");
        fault.Release();
    }

    [Fact]
    public async Task AFaultThatIsNotTransient_IsReportedAtOnce_AndNotRetried()
    {
        await StoreTheType();
        var fault = Store.FailOperations(EdgePath, StorageLegs.Write, _ => new InvalidOperationException("a defect"));
        await WritePast(fault);

        log.Errors.Should().ContainSingle();
        time.AdvanceBy(TimeSpan.FromMinutes(10).Ticks);
        fault.ArrivalCount.Should().Be(1);
        fault.Release();
    }

    private sealed class CapturingLogger : ILogger
    {
        private ImmutableList<(LogLevel Level, string Message)> entries = [];
        public IEnumerable<string> Errors =>
            Volatile.Read(ref entries).Where(e => e.Level >= LogLevel.Error).Select(e => e.Message);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => ImmutableInterlocked.Update(ref entries, list => list.Add((logLevel, formatter(state, exception))));
    }
}
