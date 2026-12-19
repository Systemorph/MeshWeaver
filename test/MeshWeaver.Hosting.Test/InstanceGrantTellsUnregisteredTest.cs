using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// <b>The Grant surface tells the truth about an unregistered ID</b> (#9424).
///
/// <para>Admin ▸ Instance grants answered "Granted" for any ID, including one no installation has
/// ever registered under — while the plan setter on the same tab answered "No registered instance
/// carries that ID" for it. The admin read "Granted" as "that installation now has it". The grant
/// entry is still written (a registration merges into it), but the answer now says that no
/// installation received it. The registered case is the negative control: it must still say
/// "Granted".</para>
/// </summary>
public class InstanceGrantTellsUnregisteredTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).AddPluginCatalog();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private static readonly PluginGrantEntry Entry = new() { Source = "Plugins", PackageId = PluginGrantEntry.AllPackages };

    private async Task SeedRegisteredInstance(string instanceId)
    {
        var path = $"{TestPartition}/{MeshWeaverInstanceNodeType.NodeType}/{instanceId}";
        await Access.RunAsSystem(() => NodeFactory.CreateNode(MeshNode.FromPath(path) with
            {
                NodeType = MeshWeaverInstanceNodeType.NodeType,
                Content = new MeshWeaverInstance { InstanceId = instanceId },
            }))
            .Should().Within(TestTimeouts.Convergence)
            .Emit($"seeding {path}", cancellationToken: TestContext.Current.CancellationToken);
    }

    private Task<InstanceGrantAdminSettingsTab.GrantWriteOutcome> Grant(string instanceId, bool revoke = false) =>
        Access.RunAsSystem(() => InstanceGrantAdminSettingsTab.WriteGrant(Mesh, instanceId, Entry, revoke, "test-admin"))
            .Should().Within(TestTimeouts.Convergence)
            .Emit($"granting {instanceId}", cancellationToken: TestContext.Current.CancellationToken);

    private Task<PluginGrant?> StoredGrant(string instanceId) =>
        Access.RunAsSystem(() => Mesh.GetMeshNode(MeshWeaverInstanceNodeType.GrantPath(instanceId), TimeSpan.FromSeconds(10)).Take(1))
            .Select(node => node?.ContentAs<PluginGrant>(Mesh.JsonSerializerOptions))
            .Should().Within(TestTimeouts.Convergence)
            .Emit($"reading the grant of {instanceId}", cancellationToken: TestContext.Current.CancellationToken);

    private static string Message(InstanceGrantAdminSettingsTab.GrantWriteOutcome outcome, string instanceId) =>
        InstanceGrantAdminSettingsTab.GrantResultMessage(key => key, outcome, Entry, instanceId);

    /// <summary>THE DEFECT: an ID no installation registered under. The answer says so, not "Granted";
    /// the entry is still kept for when it registers.</summary>
    [Fact]
    public async Task GrantingAnUnregisteredId_SaysNoInstallationHasRegistered()
    {
        const string id = "never-registered";
        var outcome = await Grant(id);

        Assert.False(outcome.Revoked);
        Assert.False(outcome.Registered, "no MeshWeaverInstance carries this id, so the lookup must say so");
        var message = Message(outcome, id);
        Assert.StartsWith("instanceGrants.notRegistered", message);
        Assert.DoesNotContain("instanceGrants.granted", message);

        var stored = await StoredGrant(id);
        Assert.Contains(stored?.Entries ?? [], e => e.Source == Entry.Source && e.PackageId == Entry.PackageId);
    }

    /// <summary>NEGATIVE CONTROL: the same grant for a REGISTERED id still answers "Granted".</summary>
    [Fact]
    public async Task GrantingARegisteredId_StillSaysGranted()
    {
        const string id = "registered-one";
        await SeedRegisteredInstance(id);

        var outcome = await Grant(id);

        Assert.True(outcome.Registered, "the seeded instance record must be found by the plan setter's lookup");
        Assert.StartsWith("instanceGrants.granted", Message(outcome, id));
    }

    /// <summary>A withdrawal confirms no registration and says "Withdrawn" as before.</summary>
    [Fact]
    public async Task Withdrawing_SaysWithdrawn()
    {
        const string id = "withdrawn-one";
        await Grant(id);
        var outcome = await Grant(id, revoke: true);

        Assert.True(outcome.Revoked);
        Assert.Null(outcome.Registered);
        Assert.StartsWith("instanceGrants.revoked", Message(outcome, id));
    }

    /// <summary>A lookup that cannot answer is said as such — never as "Granted".</summary>
    [Fact]
    public void AnUnansweredLookup_IsNotReportedAsGranted()
    {
        var message = Message(new InstanceGrantAdminSettingsTab.GrantWriteOutcome(false, null, "stalled"), "x");
        Assert.StartsWith("instanceGrants.registrationUnknown", message);
        Assert.Contains("stalled", message);
    }

    /// <summary>Both catalogues carry the new strings, so the UI never shows a raw key.</summary>
    [Fact]
    public void TheNewStrings_AreInEveryCatalogue()
    {
        foreach (var lang in new[] { "en", "de" })
        {
            var keys = MeshWeaver.Messaging.LocalizationCatalog.KeysFor(lang);
            Assert.Contains("instanceGrants.notRegistered", keys);
            Assert.Contains("instanceGrants.registrationUnknown", keys);
        }
    }
}
