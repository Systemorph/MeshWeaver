using System;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Orleans.TestingHost;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// The Orleans half of <c>AHubTurnInheritsNoPreviousUsersIdentityTest</c>: a GRAIN-hosted node
/// hub's turn must not inherit the circuit identity of the flow that started its drain.
///
/// <para>The shape is the co-hosted portal: a Blazor view on the silo's own process reaches a
/// grain-hosted hub through hosted-hub routing, so the post that starts that hub's drain runs on
/// the circuit's flow, never through the grain's <c>DeliverMessage</c>. carol's circuit flow
/// schedules work on the hub; inside that turn a second piece of work is enqueued from a CLEAN flow,
/// the way an unrelated caller would. It runs next, on the drain carol's flow started, and records
/// the ambient identity it sees.</para>
/// </summary>
public class AGrainHubTurnInheritsNoPreviousUsersIdentityTest(ITestOutputHelper output)
    : OrleansMeshTestBase(output)
{
    private static readonly AccessContext Carol = new() { ObjectId = "carol", Name = "Carol" };

    private IMessageHub SiloMesh =>
        ((InProcessSiloHandle)Cluster.Silos[0]).SiloHost.Services.GetRequiredService<IMessageHub>();

    [Fact(Timeout = 120_000)]
    public async Task A_grain_hub_turn_does_not_inherit_the_circuit_identity_that_started_its_drain()
    {
        var ct = TestContext.Current.CancellationToken;
        var clean = ExecutionContext.Capture()
                    ?? throw new InvalidOperationException("the test thread must not run with ExecutionContext flow suppressed");
        var client = GetClient($"ambient-{Guid.NewGuid():N}"[..30], "TestUser");

        var created = await client.Observe(
                new CreateNodeRequest(new MeshNode($"ambient-{Guid.NewGuid():N}"[..20], "TestUser")
                    { Name = "Ambient probe", NodeType = "Markdown" }),
                o => o.WithTarget(new Address("TestUser")))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        created.Message.Success.Should().BeTrue(created.Message.Error ?? "");
        var path = created.Message.Node?.Path
                   ?? throw new InvalidOperationException("a successful create names the created node's path");

        // Activate the node's grain-hosted hub on the silo.
        var access = SiloMesh.ServiceProvider.GetRequiredService<AccessService>();
        await access.RunAsSystem(() => SiloMesh.GetWorkspace().GetMeshNodeStream(path).Where(n => n is not null).Take(1))
            .Should().Within(TestTimeouts.Convergence).Emit($"{path} activates", ct);
        var hub = SiloMesh.GetHostedHub(new Address(path), HostedHubCreation.Never)
                  ?? throw new InvalidOperationException($"the read must activate the hub of {path}");

        var seen = new ReplaySubject<string>(1);
        await Task.Run(() =>
        {
            access.SetCircuitContext(Carol);
            hub.InvokeAsync(() =>
            {
                // Enqueued from a clean flow while carol's turn still runs: it lands behind it on
                // the drain carol's flow started.
                ExecutionContext.Run(clean.CreateCopy(), _ =>
                    hub.InvokeAsync(() => seen.OnNext(access.CircuitContext?.ObjectId ?? "(none)")), null);
            });
        }, ct);

        var observed = await seen.FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        Output.WriteLine($"OBSERVED grain-hub turn circuit identity: {observed}");
        observed.Should().NotBe("carol",
            because: "a grain-hosted hub's turn is no circuit's inbound activity; carol here is the " +
                     "identity of whichever flow started the drain, inherited through the pump task's " +
                     "captured ExecutionContext");
    }
}
