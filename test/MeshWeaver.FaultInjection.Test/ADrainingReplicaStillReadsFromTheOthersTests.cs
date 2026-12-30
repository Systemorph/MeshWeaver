using System;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Orleans;
using MeshWeaver.Hosting.Orleans.Test;
using MeshWeaver.Mesh;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime;
using Xunit;

namespace MeshWeaver.FaultInjection.Test;

/// <summary>
/// <b>#10488: a replica that DRAINS still serves people, so it still reads nodes owned by other
/// replicas.</b> Between the first <c>/drain</c> probe and SIGTERM the pod keeps its open sessions for as
/// long as they last. Nothing in that phase may refuse its reads: the router's stop gate opens at
/// <c>ApplicationStopping</c>, not at the drain.
///
/// <para>A page that is already open receives the next change, and a page opened during the drain loads.
/// Negative control: with the router's gate made to follow the drain signal, the second read gives up with
/// "the ROUTE to it refused 17 re-subscribes".</para>
/// </summary>
public class ADrainingReplicaStillReadsFromTheOthersTest(ADrainingReplicaStillReadsFromTheOthersTest.Cluster mesh)
    : IClassFixture<ADrainingReplicaStillReadsFromTheOthersTest.Cluster>
{
    private const int Owner = 0;
    private const int Draining = 1;

    /// <summary>Beyond the 8 s after which a refused read gives up, so a give-up shows as itself.</summary>
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(15);

    [Fact(Timeout = 180_000)]
    public async Task AReplicaThatDrains_ReadsNodesOwnedElsewhere()
    {
        var ct = TestContext.Current.CancellationToken;
        using var open = await HeldRead.Arrange(mesh, Owner, Draining, "drain-open", ct);

        var leaving = mesh.Silo(Draining).GetRequiredService<ILocalSiloDetails>().SiloAddress;
        mesh.Silo(Draining).GetRequiredService<HostDrainSignal>().Begin().Should().BeTrue("the drain begins now");
        await mesh.Silo(Owner).GetRequiredService<ClusterDrainRoster>().Changes
            .Where(set => set.Contains(leaving))
            .Should().Within(TestTimeouts.CrossSilo).Emit("the other silo knows that this one drains", ct);

        await open.WriteFrom(mesh, Owner, "v2").Should().Within(Prompt).Emit("the owner's silo writes the node", ct);
        await open.Delivers("v2").Should().Within(Prompt).Emit(
            "a page that was open when the drain began receives the next change", ct);

        using (await HeldRead.Arrange(mesh, Owner, Draining, "drain-new", ct)) { }
    }

    /// <summary>Two silos on production's directory, no memory stream; its own, because a drain cannot be undone.</summary>
    public class Cluster : FaultInjectionCluster
    {
        /// <inheritdoc />
        protected override int SiloCount => 2;

        /// <inheritdoc />
        protected override Type SiloConfiguratorType => typeof(MultiSiloClaimHoldConfigurator);

        /// <inheritdoc />
        protected override bool UsesDistributedGrainDirectory => false;
    }
}
