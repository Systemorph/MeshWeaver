using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Security;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 The permission fold decides for the subject it is HANDED, so its shared security queries
/// restore no reader around their emissions.
///
/// <para>Since the node cache hands a PERSON reader its own view of a shared query
/// (<c>ASharedNodeCacheAnswersEachReaderAsItselfTest</c>), a fold that read through that view
/// restored whichever person was ambient — in a platform turn that is the circuit/host identity,
/// because the turn's own <c>Context</c> is empty. The inbound message gate's continuation, which
/// forwards the very delivery it just authorised, then ran as that person: a portal hub's
/// <c>CreateNodeRequest</c> for a <c>VUser</c> node reached its owner stamped as the DevLogin user
/// and the VUser rule refused it (MeshWeaver.Plugins main, 2026-12-02 — Security.Test's
/// <c>PortalHub_CreateVUser_*</c> facts). The fold reads <see cref="IMeshNodeStreamCache.GetSharedQuery"/>.</para>
/// </summary>
public class ThePermissionFoldRestoresNoReaderTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder).AddRowLevelSecurity();

    /// <summary>
    /// The base logs in the DevLogin person as the HOST identity, so every flow — including the
    /// mesh's own turns — has a person as its circuit fallback. A create made as a portal HUB must
    /// still be decided as that hub.
    /// </summary>
    [Fact(Timeout = 20000)]
    public async Task A_hub_create_is_decided_as_the_hub_while_a_person_is_the_circuit_identity()
    {
        var ct = TestContext.Current.CancellationToken;
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var meshService = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        // Disposed with the test: the hub is built on the mesh's provider, not tracked by the base.
        using var portalHub = Mesh.ServiceProvider.CreateMessageHub(
            new Address("portal", "fold-" + Guid.NewGuid().ToString("N")[..8]), c => c);
        var id = "fold-visitor-" + Guid.NewGuid().ToString("N")[..8];

        access.CircuitContext.Should().NotBeNull(
            "the precondition: a PERSON is the circuit identity, which is what the reader view restored");

        using (access.ImpersonateAsHub(portalHub))
        {
            var created = await meshService.CreateNode(new MeshNode(id, "VUser")
                {
                    Name = "Guest",
                    NodeType = "VUser",
                    State = MeshNodeState.Active,
                    Content = new AccessObject { IsVirtual = true },
                })
                .Should().Within(TestTimeouts.Convergence)
                .Emit("the VUser rule admits a portal hub, and the create must reach the owner as that hub", ct);
            created.Path.Should().Be($"VUser/{id}");
        }
    }

    /// <summary>The fold's surface: the shared entry itself, whoever is ambient — a person included.</summary>
    [Fact]
    public void The_shared_query_is_the_shared_entry_for_a_person_too()
    {
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var cache = Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var options = Mesh.JsonSerializerOptions;
        var queryId = $"fold-shared-{Guid.NewGuid():N}";
        const string query = "nodeType:Markdown namespace:fold-shared";

        using (access.SwitchAccessContext(new AccessContext { ObjectId = "carol", Name = "Carol" }))
        {
            var a = cache.GetSharedQuery(queryId, options, query);
            var b = cache.GetSharedQuery(queryId, options, query);
            ReferenceEquals(a, b).Should().BeTrue(
                "the fold is handed the shared entry, not a view restoring carol around its emissions");
            ReferenceEquals(cache.GetQuery(queryId, options, query), a).Should().BeFalse(
                "while a person reading through GetQuery still gets their own restoring view");
        }
    }
}
