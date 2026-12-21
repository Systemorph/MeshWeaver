using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Systemorph/MeshWeaver#9553 - an access satellite stored UNDER A CHILD of a partition
/// (partition/child/_Access/id) must resolve to itself, exactly as a root-level one
/// (partition/_Access/id) does.
///
/// <para><b>The production reading.</b> On memex the node <c>Chess/AppTab/_Access/Public_Access</c> is
/// stored (version 1, Viewer denied) and is listed by <c>path:Chess scope:subtree
/// nodeType:AccessAssignment</c>, yet <c>RoutingGrain</c> logs <c>[ROUTE] NotFound: No node found at
/// 'Chess/AppTab/_Access/Public_Access'</c> right before every PluginGate pass. The root-level grants
/// and the child <c>Anonymous_Access</c> denies are not in that alarm.</para>
///
/// <para><b>What this pins, stage by stage, on the in-memory store.</b> Each case reads the stored row
/// three ways BEFORE it asserts anything, so a red run says which stage lost the path:
/// (0) a plain storage read of the exact path; (1) the resolver's OWN prefix-list query, run as System
/// through the mesh query pipeline; (2) <see cref="IPathResolver.ResolveRoute"/> itself. If every stage
/// is green here, the in-memory store and the resolver are cleared for this path shape and the loss is
/// in the provider that serves production (a Postgres provider that is not in this repository).</para>
/// </summary>
public class PathResolutionNestedSatelliteTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string SubjectId = "nested-satellite-subject";

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();
    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();
    private IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();

    /// <summary>The base mesh, not the default one: the default grants Public to Admin everywhere and
    /// would hide anything permission-shaped. The system identity does the resolving either way.</summary>
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => ConfigureMeshBase(builder);

    [Theory(Timeout = 60000)]
    [InlineData(true, "Public_Access")]
    [InlineData(true, "Anonymous_Access")]
    [InlineData(false, "Public_Access")]
    public async Task AStoredAccessSatellite_IsReadListedAndResolvedAsItself(bool underAChild, string id)
    {
        var ct = TestContext.Current.CancellationToken;
        Access.SetCircuitContext(TestUsers.Admin);

        var scope = underAChild
            ? $"{TestPartition}/apptab-{Guid.NewGuid().ToString("N")[..8]}"
            : TestPartition;
        if (underAChild)
        {
            await NodeFactory.CreateNode(MeshNode.FromPath(scope) with
                {
                    Name = "AppTab",
                    NodeType = "Markdown",
                    State = MeshNodeState.Active,
                })
                .Should().Within(TestTimeouts.Convergence)
                .Emit("the child the satellite hangs under", cancellationToken: ct);
        }

        // A root-level satellite gets a unique id: the base mesh may already hold {TestPartition}/_Access/Public_Access,
        // and a fixed id would then pin that existing row instead of the row this case creates. The child cases hang
        // under a fresh child, so their ids cannot collide and keep the production ids.
        var satelliteId = underAChild ? id : $"{id}-{Guid.NewGuid().ToString("N")[..8]}";
        var satellite = $"{scope}/_Access/{satelliteId}";
        await NodeFactory.CreateNode(Assignment(satelliteId, scope))
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the admin may write the access satellite", cancellationToken: ct);

        // STAGE 0 - the row is in the store at exactly this path.
        var stored = await Storage.Read(satellite, Mesh.JsonSerializerOptions)
            .DefaultIfEmpty(null)
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

        // STAGE 1 - the very query the path resolver sends (every prefix, deepest first), as System.
        var query = PathResolutionService.PrefixQuery(satellite.Split('/'))
            ?? throw new InvalidOperationException(
                $"STAGE 1 (fixture): the resolver wrote no prefix query for {satellite}");
        var listed = await Access.RunAsSystem(() =>
                MeshService.Query<MeshNode>(MeshQueryRequest.FromQuery(query)))
            .Select(change => change.Items.Select(n => n.Path).ToList())
            .FirstAsync()
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

        // STAGE 2 - the resolution routing uses.
        var resolver = Mesh.ServiceProvider.GetRequiredService<IPathResolver>();
        var resolved = await resolver.ResolveRoute(satellite)
            .Should().Within(TestTimeouts.Convergence).Emit(cancellationToken: ct);

        Output.WriteLine($"satellite   : {satellite}");
        Output.WriteLine($"stage 0 read: {(stored is null ? "NULL" : stored.Path)}");
        Output.WriteLine($"stage 1 query '{query}' -> [{string.Join(", ", listed)}]");
        Output.WriteLine($"stage 2 route: {(resolved is null ? "NULL" : $"prefix={resolved.Prefix} remainder={resolved.Remainder}")}");

        stored.Should().NotBeNull(
            $"STAGE 0 (storage): the row is not readable at {satellite} by a plain storage read - the fixture, not the resolver, is at fault");
        listed.Should().Contain(satellite,
            $"STAGE 1 (query provider): the resolver's own prefix query '{query}' did not return the stored row - the provider that answers it loses this satellite path");
        var route = resolved ?? throw new InvalidOperationException(
            $"STAGE 2 (resolver): ResolveRoute answered nothing for {satellite} - this is the [ROUTE] NotFound of the issue");
        route.Prefix.Should().Be(satellite,
            "STAGE 2 (resolver): the route must end at the stored satellite itself, not at an ancestor");
        route.Remainder.Should().BeNullOrEmpty(
            "STAGE 2 (resolver): nothing of the path may be left over once the satellite itself is matched");
    }

    private static MeshNode Assignment(string id, string scope) =>
        new(id, $"{scope}/_Access")
        {
            NodeType = "AccessAssignment",
            Name = $"{SubjectId} - denied Viewer on {scope}",
            MainNode = scope,
            Content = new AccessAssignment
            {
                AccessObject = SubjectId,
                DisplayName = SubjectId,
                Roles = [new RoleAssignment { Role = Role.Viewer.Id, Denied = true }],
            },
        };
}
