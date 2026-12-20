using System;
using System.Collections.Immutable;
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
/// <b>What the registered-instances list shows a global admin who is NOT the registrant</b> (#9424).
///
/// <para>An instance record lives in its REGISTRANT's partition (<c>{owner}/MeshWeaverInstance/{id}</c>),
/// and the grid on Admin ▸ Instance grants reads <c>MeshWideQuery.OfType("MeshWeaverInstance")</c> under
/// the VIEWER's identity (<c>InstanceGrantAdminSettingsTab.GrantRowsFeed</c>) — while its siblings that
/// need every instance (<c>FindInstancePath</c>, <c>SetPlan</c>) read as System. A global admin is a
/// platform admin, not a data superuser, so whether the grid shows the registrant's record to the admin
/// depends on one thing: does the admin hold Read on that path?</para>
///
/// <para>The viewer here is a DISTINCT identity holding Admin on the Admin partition only (the ambient
/// test identity Roland holds a root Admin grant, so a list read under it would pass vacuously). Three
/// facts, three readings: the premise (the viewer holds no Read on the record), the defect-shaped
/// assertion (the list shows the record to that viewer), and the negative control (the registrant's own
/// list shows it). The three together decide the cause: premise holds + assertion fails + control
/// passes = the grid reads under the viewer's identity.</para>
/// </summary>
public class InstanceListShowsEveryRegistrantsInstanceTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Registrant = "Alice";
    private const string Viewer = "list-viewer";
    private const string InstanceId = "their-install";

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

    /// <summary>The feed's own query and fold (<c>GrantRowsFeed</c>), settled on its first quiet frame,
    /// run under <paramref name="viewer"/>'s identity, projected through the grid's own <c>Rows</c>.</summary>
    private async Task<string[]> InstanceIdsListedTo(string viewer)
    {
        IObservable<ImmutableDictionary<string, MeshNode>> Feed() =>
            Mesh.ServiceProvider.GetRequiredService<IMeshService>()
                .Query<MeshNode>(new MeshQueryRequest
                {
                    Query = MeshWideQuery.OfType(MeshWeaverInstanceNodeType.NodeType),
                })
                .Scan(ImmutableDictionary<string, MeshNode>.Empty, CouponAdminSettingsTab.Accumulate)
                .Throttle(TimeSpan.FromMilliseconds(300))
                .Take(1);

        var map = await Access.RunAs(new AccessContext { ObjectId = viewer, Name = viewer }, () => Feed())
            .Should().Within(TestTimeouts.Convergence)
            .Emit($"the instance list as {viewer}", cancellationToken: TestContext.Current.CancellationToken);

        var rows = InstanceGrantAdminSettingsTab.Rows(
            map.Values, Mesh.JsonSerializerOptions, DateTimeOffset.UtcNow, zoneId: null,
            new InstanceGrantAdminSettingsTab.LastSeenStrings("never", "online {0} {1}", "offline {0} {1}"));
        return rows.Select(row => row.InstanceId).ToArray();
    }

    /// <summary>PREMISE: the viewer — a global admin who is not the registrant — holds no Read on the
    /// registrant's instance record. (If this fails, the viewer CAN read it and the list hypothesis is
    /// refuted.)</summary>
    [Fact]
    public async Task AGlobalAdminWhoIsNotTheRegistrant_HoldsNoReadOnTheRecord()
    {
        await SeedRegistrantsInstance();

        var permission = await Mesh.GetPermissionAsync(RecordPath, Viewer, TestContext.Current.CancellationToken);

        Assert.False(permission.HasFlag(Permission.Read),
            $"{Viewer} holds {permission} on {RecordPath}, so a list read under their identity CAN see it");
    }

    /// <summary>THE DEFECT SHAPE: the registered-instances list, as that global admin, shows the
    /// registrant's installation.</summary>
    [Fact]
    public async Task TheInstanceList_ShowsAnInstallationTheViewerDidNotRegister()
    {
        await SeedRegistrantsInstance();

        var listed = await InstanceIdsListedTo(Viewer);

        Assert.True(listed.Contains(InstanceId),
            $"the registered-instances list shows [{string.Join(", ", listed)}] to {Viewer}, "
            + $"but the record {RecordPath} exists");
    }

    /// <summary>NEGATIVE CONTROL: the registrant's own list shows the record, so the query, the fold and
    /// <c>Rows</c> work when Read is held.</summary>
    [Fact]
    public async Task TheInstanceList_ShowsTheRegistrantTheirOwnInstallation()
    {
        await SeedRegistrantsInstance();

        var listed = await InstanceIdsListedTo(Registrant);

        Assert.True(listed.Contains(InstanceId),
            $"the registered-instances list shows [{string.Join(", ", listed)}] to its own registrant {Registrant}, "
            + $"but the record {RecordPath} exists");
    }
}
