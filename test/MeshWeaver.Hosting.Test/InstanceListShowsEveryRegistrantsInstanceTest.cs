using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// <b>The registered-instances grid shows a global admin every registrant's installation</b> (#9424).
///
/// <para>An instance record lives in its REGISTRANT's partition (<c>{owner}/MeshWeaverInstance/{id}</c>;
/// an <c>mwr_</c> or open registration is created under the key's minting admin), and
/// Doc/Architecture/InstanceTelemetry names its readers: the owner, and a global admin through the
/// registry's Instance grants admin tab. That tab's grid is fed by
/// <c>InstanceGrantAdminSettingsTab.GrantRowsFeed</c>; these tests drive that very method, subscribed
/// under the viewer's identity - not a copy of its query and fold.</para>
///
/// <para>The viewer is a DISTINCT identity holding Admin on the Admin partition only: the ambient test
/// identity holds a root Admin grant, so a read under it would pass vacuously. A global admin is a
/// platform admin, not a data superuser - the premise test pins that the viewer holds no Read on the
/// registrant's record, and it must stay green: the grid's reach comes from the admin gate, never from
/// a wider read of the record.</para>
/// </summary>
public class InstanceListShowsEveryRegistrantsInstanceTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Registrant = "Alice";
    private const string Viewer = "list-viewer";
    private const string InstanceId = "their-install";

    private static readonly InstanceGrantAdminSettingsTab.LastSeenStrings Wording =
        new("never", "online {0} {1}", "offline {0} {1}");

    private static string RecordPath => $"{Registrant}/{MeshWeaverInstanceNodeType.NodeType}/{InstanceId}";

    // ConfigureMeshBase, NOT ConfigureMesh: the default adds a Public Admin grant on every partition,
    // which would make every identity in this test an admin of the registrant's partition.
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        ConfigureMeshBase(builder)
            .AddPluginCatalog()
            .AddSampleUsers()
            .AddMeshNodes(AssignmentNodeFactory.UserRole(Viewer, "Admin", scope: "Admin"));

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private async Task SeedRegistrantsInstance()
    {
        await Access.RunAsSystem(() => NodeFactory.CreateNode(MeshNode.FromPath(RecordPath) with
            {
                NodeType = MeshWeaverInstanceNodeType.NodeType,
                Content = new MeshWeaverInstance { InstanceId = InstanceId },
            }))
            .Should().Within(TestTimeouts.Convergence)
            .Emit($"seeding {RecordPath}", cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>The instance ids the grid's OWN feed (<c>InstanceGrantAdminSettingsTab.GrantRowsFeed</c>)
    /// shows on its first settled frame, subscribed under <paramref name="viewer"/>'s identity.</summary>
    private async Task<string[]> InstanceIdsTheGridShows(string viewer)
    {
        var rows = await Access.RunAs(new AccessContext { ObjectId = viewer, Name = viewer },
                () => InstanceGrantAdminSettingsTab.GrantRowsFeed(Mesh, zoneId: null, Wording).Take(1))
            .Should().Within(TestTimeouts.Convergence)
            .Emit($"the registered-instances grid as {viewer}", cancellationToken: TestContext.Current.CancellationToken);
        return rows.Select(row => row.InstanceId).ToArray();
    }

    /// <summary>PREMISE, and the guard on the fix: the viewer - a global admin who is not the registrant -
    /// holds no Read on the registrant's instance record. The grid must reach the record through the admin
    /// gate, not through a wider read of the record, so this stays green after the fix.</summary>
    [Fact]
    public async Task AGlobalAdminWhoIsNotTheRegistrant_HoldsNoReadOnTheRecord()
    {
        await SeedRegistrantsInstance();

        var permission = await Mesh.GetPermissionAsync(RecordPath, Viewer, TestContext.Current.CancellationToken);

        Assert.False(permission.HasFlag(Permission.Read),
            $"{Viewer} holds {permission} on {RecordPath}: the record's own read was widened");
    }

    /// <summary>THE DEFECT (#9424): the registered-instances grid of a global admin lists an installation
    /// another user registered.</summary>
    [Fact]
    public async Task TheRegisteredInstancesGrid_ShowsAGlobalAdminAnInstallationTheyDidNotRegister()
    {
        await SeedRegistrantsInstance();

        var listed = await InstanceIdsTheGridShows(Viewer);

        Assert.True(listed.Contains(InstanceId),
            $"the registered-instances grid shows [{string.Join(", ", listed)}] to the global admin {Viewer}, "
            + $"but {RecordPath} is registered");
    }

    /// <summary>CONTROL: the registrant's own grid lists the record, so the feed, its fold and <c>Rows</c>
    /// work where the viewer holds Read.</summary>
    [Fact]
    public async Task TheRegisteredInstancesGrid_ShowsTheRegistrantTheirOwnInstallation()
    {
        await SeedRegistrantsInstance();

        var listed = await InstanceIdsTheGridShows(Registrant);

        Assert.True(listed.Contains(InstanceId),
            $"the registered-instances grid shows [{string.Join(", ", listed)}] to its own registrant {Registrant}, "
            + $"but {RecordPath} is registered");
    }
}
