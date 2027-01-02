using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Orleans.Test;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Testing.FaultInjection;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Hosting;
using Orleans.Metadata;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// <b>#9133: one node, two hubs, a write acknowledged by each.</b> On production's
/// <c>LocalGrainDirectory</c> a graceful leave of the silo that holds a node's directory entry lets a
/// second silo activate the node while the first activation is still winding down
/// (<c>Doc/Architecture/PodHubClaimReassertion</c> → "#9133"). The page accepts that overlap because it is
/// short. These cases measure what becomes of the writes made in it.
///
/// <para><b>The shape.</b> Three silos. The node is hosted on the owner silo; its directory entry is on the
/// leaving silo, chosen by the directory's own ring calculation. The owner acknowledges a write whose save
/// the store has not answered yet. The third silo leaves and is held in <c>ShuttingDown</c>, which ends the
/// owner's activation; that end is held as well (<see cref="DeactivationHold"/>). The reader silo then writes a DIFFERENT member of the node. Both
/// activations are asserted to overlap: without that the case measures nothing.</para>
/// </summary>
public abstract class WritesFromBothSidesOfADirectoryLeave(FaultInjectionCluster mesh, ITestOutputHelper output)
{
    private const int Silos = 3;
    /// <summary>Whether the old activation's save is the one the store answers last.</summary>
    protected abstract bool OwnersSaveLandsLast { get; }

    /// <summary>Both acknowledged writes are in the store when the leave is over.</summary>
    [Fact(Timeout = 240_000)]
    public async Task AWriteAcknowledgedByEachHub_IsInTheStoreAfterTheLeave()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < Silos; i++)
            mesh.DefaultDirectoryIsDistributed(i).Should().BeFalse(
                $"silo {i} must run production's LocalGrainDirectory, or this case measures the test default");

        var addresses = Enumerable.Range(0, Silos)
            .Select(i => mesh.Silo(i).GetRequiredService<ILocalSiloDetails>().SiloAddress).ToArray();
        var factory = mesh.Silo(0).GetRequiredService<IGrainFactory>();
        string ns, path;
        GrainId grain;
        int leaving;
        do
        {
            ns = $"both-sides-{Guid.NewGuid():N}";
            path = $"{ns}/Doc";
            grain = factory.GetGrain<IMessageHubGrain>(path).GetGrainId();
            var partition = PodHubRoles.DirectoryPartition(mesh, 0, grain).Owner;
            leaving = Array.FindIndex(addresses, a => a.Equals(partition));
        } while (leaving < 0);
        // The ring gives a departed silo's range to its predecessor. The reader is that silo: it then finds
        // no entry in its OWN partition and places the second activation on itself.
        var ring = Enumerable.Range(0, Silos).OrderBy(i => addresses[i].GetConsistentHashCode()).ToArray();
        var reader = ring[(Array.IndexOf(ring, leaving) + Silos - 1) % Silos];
        var owner = Enumerable.Range(0, Silos).Single(i => i != reader && i != leaving);
        var node = new Address(path);

        IObservable<T> AsSystem<T>(int silo, Func<IObservable<T>> act) =>
            mesh.Silo(silo).GetRequiredService<AccessService>().RunAsSystem(act);
        IMessageHub? HubOn(int silo) => mesh.Hub(silo).GetHostedHub(node, HostedHubCreation.Never);

        // The row is put in the store, not created through the owner silo: a create leaves subscriptions on
        // that silo, and those re-activate the node THERE as soon as the leave ends the first activation.
        await AsSystem(owner, () => mesh.Silo(owner).GetRequiredService<IStorageAdapter>().Write(
                new MeshNode("Doc", ns)
                {
                    Name = "v1", NodeType = "Markdown", State = MeshNodeState.Active, Version = 1,
                    LastModified = DateTimeOffset.UtcNow,
                }, mesh.Hub(owner).JsonSerializerOptions))
            .Should().Within(TestTimeouts.Convergence).Emit("the node is stored", ct);
        await AsSystem(owner, () => mesh.Hub(owner).NodeOperationIssuingHub()
                .Observe(new PingRequest(), o => o.WithTarget(node)))
            .Should().Within(TestTimeouts.Convergence).Emit("the node's hub answers", ct);
        var ownerHub = HubOn(owner);
        Assert.NotNull(ownerHub);
        HubOn(reader).Should().BeNull("before the leave only the owner silo hosts the node");
        output.WriteLine($"before: stored v{mesh.Stored(path)?.Version} name={mesh.Stored(path)?.Name}");

        // The old side: acknowledged, its save with the store and unanswered.
        using var ownerSave = mesh.Storage(owner).HoldWrites(path);
        var ownerSaving = mesh.Storage(owner).HeldWrites(path).Replay();
        using var c1 = ownerSaving.Connect();
        await AsSystem(owner, () => ownerHub.GetWorkspace().GetMeshNodeStream()
                .Update(n => n with { Name = "from the old hub" }))
            .Should().Within(TestTimeouts.Convergence).Emit("the old hub acknowledges its write", ct);
        await ownerSaving.Should().Within(TestTimeouts.Convergence).Emit("its save is with the store", ct);

        using var readerSave = mesh.Storage(reader).HoldWrites(path);
        var readerSaving = mesh.Storage(reader).HeldWrites(path).Replay();
        using var c2 = readerSaving.Connect();
        var readerCommitted = mesh.Storage(reader).LocalCommits.Where(c => c.Path == path).Take(1).Replay();
        using var c3 = readerCommitted.Connect();
        // When the old save lands last, only THAT save is slow: the new hub's is answered at once.
        if (OwnersSaveLandsLast)
            readerSave.Release();

        using var windingDown = mesh.Silo(owner).GetRequiredService<DeactivationHold>().Hold(grain);
        using var held = mesh.Silo(leaving).GetRequiredService<ShutdownHold>().Arm();
        var stopping = mesh.Drain(leaving);
        try
        {
            await held.Arrivals.Should().Within(TestTimeouts.CrossSilo).Emit("the leaving silo is held in ShuttingDown", ct);
            foreach (var silo in new[] { reader, owner })
                await PodHubRoles.PartitionMovedOff(mesh, silo, grain, addresses[leaving])
                    .Should().Within(TestTimeouts.CrossSilo).Emit($"silo {silo} no longer looks the node up on the leaving silo", ct);

            PodHubRoles.DirectoryPartition(mesh, reader, grain).Owner.Should().Be(addresses[reader],
                "the reader silo took over the leaving silo's range");
            // The old activation is on its way out and held there. Whatever its own silo still sends the node
            // waits in its queue, so the reader silo is the one that opens the node again.
            await windingDown.Arrivals.Should().Within(TestTimeouts.CrossSilo).Emit(
                "the owner silo is deactivating the node because its directory entry's silo leaves", ct);
            // The new side: a write of another member through the reader silo.
            await AsSystem(reader, () => mesh.Hub(reader).GetMeshNodeStream(path)
                    .Update(n => n with { Category = "from the new hub" }))
                .Should().Within(TestTimeouts.CrossSilo).Emit("the new hub acknowledges its write", ct);
            HubOn(reader).Should().NotBeNull("the reader silo must have activated the node a second time");
            mesh.Stored(path)?.Name.Should().Be("v1", "the old hub's save is still unanswered: the two hubs overlap");
            if (OwnersSaveLandsLast)
                await readerCommitted.Should().Within(TestTimeouts.Convergence).Emit("the new hub's save is committed", ct);
            else
                await readerSaving.Should().Within(TestTimeouts.Convergence).Emit("the new hub's save is with the store", ct);
            output.WriteLine($"overlap: v{mesh.Stored(path)?.Version} name={mesh.Stored(path)?.Name} category={mesh.Stored(path)?.Category}");

            var order = OwnersSaveLandsLast
                ? new[] { (ownerSave, owner) }
                : new[] { (ownerSave, owner), (readerSave, reader) };
            foreach (var (save, silo) in order)
            {
                var landed = mesh.Storage(silo).LocalCommits.Where(c => c.Path == path).Take(1).Replay();
                using var c = landed.Connect();
                save.Release();
                await landed.Should().Within(TestTimeouts.Convergence).Emit($"silo {silo}'s save is committed", ct);
                var row = mesh.Stored(path);
                output.WriteLine($"after silo {silo}: v{row?.Version} name={row?.Name} category={row?.Category}");
            }
        }
        finally
        {
            ownerSave.Release();
            readerSave.Release();
            windingDown.Release();
            held.Release();
            await stopping.WaitAsync(TestTimeouts.CrossSilo, ct);
        }

        // Settled: a later repair would count, so the row is given time to hold both.
        var final = await Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .Select(_ => mesh.Stored(path))
            .TakeUntil(Observable.Timer(TimeSpan.FromSeconds(15)))
            .TakeUntil(row => row is { Name: "from the old hub", Category: "from the new hub" })
            .LastAsync().Should().Within(TestTimeouts.CrossSilo).Emit("the row is read", ct);
        var beneath = await mesh.Storage(reader).ListDescendantPaths(path)
            .Should().Within(TestTimeouts.Convergence).Emit("the node's subtree is listed", ct);
        output.WriteLine($"conflict records: [{string.Join(", ", beneath)}]");
        output.WriteLine($"final: v{final?.Version} name={final?.Name} category={final?.Category}");
        final?.Name.Should().Be("from the old hub", "the old hub acknowledged this write");
        final?.Category.Should().Be("from the new hub", "the new hub acknowledged this write");
    }

    /// <summary>Three silos on production's directory; its own: the case stops a silo.</summary>
    public abstract class ThreeSilos : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => Silos;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(DeactivationHoldConfigurator);

        /// <inheritdoc />
        protected override bool UsesDistributedGrainDirectory => false;
    }
}

/// <summary>#9133: the store answers the new hub first, the old hub's save lands on top of it.</summary>
public class TheOldHubsSaveLandsLastTest(TheOldHubsSaveLandsLastTest.Cluster mesh, ITestOutputHelper output)
    : WritesFromBothSidesOfADirectoryLeave(mesh, output), IClassFixture<TheOldHubsSaveLandsLastTest.Cluster>
{
    /// <inheritdoc />
    protected override bool OwnersSaveLandsLast => true;

    /// <summary>Its own cluster.</summary>
    public class Cluster : ThreeSilos;
}

/// <summary>#9133: the store answers the old hub first, the new hub's save lands on top of it.</summary>
public class TheNewHubsSaveLandsLastTest(TheNewHubsSaveLandsLastTest.Cluster mesh, ITestOutputHelper output)
    : WritesFromBothSidesOfADirectoryLeave(mesh, output), IClassFixture<TheNewHubsSaveLandsLastTest.Cluster>
{
    /// <inheritdoc />
    protected override bool OwnersSaveLandsLast => false;

    /// <summary>Its own cluster.</summary>
    public class Cluster : ThreeSilos;
}

/// <summary><see cref="MultiSiloShutdownHoldConfigurator"/> plus the <see cref="DeactivationHold"/>.</summary>
public class DeactivationHoldConfigurator : MultiSiloShutdownHoldConfigurator
{
    /// <inheritdoc />
    public override void Configure(ISiloBuilder siloBuilder)
    {
        base.Configure(siloBuilder);
        siloBuilder.Services.AddSingleton<DeactivationHold>();
        siloBuilder.Services.AddSingleton<IConfigureGrainContextProvider>(
            sp => sp.GetRequiredService<DeactivationHold>());
    }
}

/// <summary>
/// Holds ONE activation in <c>Deactivating</c>: its grain has been told to end (<c>OnDeactivateAsync</c>
/// has run) and Orleans has not yet removed the activation. One instance per silo, never static.
/// </summary>
public sealed class DeactivationHold : IConfigureGrainContextProvider, IConfigureGrainContext
{
    private (GrainId Grain, FaultSwitch Fault)? _held;

    /// <summary>Holds the next deactivation of <paramref name="grain"/> on this silo until released.</summary>
    /// <param name="grain">The grain whose activation is held.</param>
    public FaultSwitch Hold(GrainId grain)
    {
        var fault = new FaultSwitch($"hold {grain} in Deactivating");
        _held = (grain, fault);
        return fault;
    }

    /// <inheritdoc />
    public bool TryGetConfigurator(GrainType grainType, GrainProperties properties,
        [NotNullWhen(true)] out IConfigureGrainContext? configurator)
    {
        // Node hubs only: Orleans' own grain contexts do not all have a lifecycle to join.
        var isNodeHub = grainType.ToString() == "messagehub";
        configurator = isNodeHub ? this : null;
        return isNodeHub;
    }

    /// <inheritdoc />
    public void Configure(IGrainContext context) =>
        context.ObservableLifecycle.Subscribe(nameof(DeactivationHold), GrainLifecycleStage.Activate,
            _ => Task.CompletedTask,
            ct => _held is { } held && held.Grain == context.GrainId && held.Fault.IsClosed
                ? held.Fault.Gate(Observable.Return(Unit.Default), "after OnDeactivateAsync").Await(ct)
                : Task.CompletedTask);
}
