using MeshWeaver.Deployment;
using Xunit;

namespace MeshWeaver.Deployment.Contract.Test;

/// <summary>
/// A record's declared access grants (<c>accessGrants</c>, Doc/Architecture/DeclaredAccessGrants) read from its JSON,
/// render as <c>Access__DeclaredGrants__N__*</c> on BOTH routes, and only for the record that states them — another
/// instance's record renders none. The key spellings are the ones core's <c>DeclaredAccessGrants</c> reads
/// (<c>Access:DeclaredGrants:N:Scope|Role|User|Group|AllMembers</c>); DeclaredAccessGrantsTest pins the reader.
/// </summary>
public class AccessGrantsRecordTest
{
    private const string TestInstanceJson = """
        {
          "$type": "DeploymentContent",
          "host": "test.example.com",
          "accessGrants": [
            { "scope": "/", "role": "Underwriter", "to": { "allMembers": true } },
            { "role": "Underwriter", "to": { "user": "rbuergi" } },
            { "scope": "Widgets", "role": "AvpPricing", "to": { "group": "WidgetTeam/WidgetTeam" } }
          ]
        }
        """;

    [Fact]
    public void TheRecordsJson_CarriesTheGrants_AndWritesThemBack()
    {
        var record = DeploymentRecordJson.Read(TestInstanceJson)!;
        Assert.Equal(3, record.AccessGrants.Count);
        Assert.True(record.AccessGrants[0].To.AllMembers);
        Assert.Equal("/", record.AccessGrants[1].Scope);
        Assert.Equal("rbuergi", record.AccessGrants[1].To.User);
        Assert.Contains("\"accessGrants\"", DeploymentRecordJson.Write(record));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryRoute_RendersTheGrants_UnderTheKeysThePortalReads(bool helm)
    {
        var record = DeploymentRecordJson.Read(TestInstanceJson)!;
        var c = DeploymentPortalConfig.PortalConfig(record, helm ? PortalConfigOptions.Helm : PortalConfigOptions.Aspire("http://localhost:8080"));

        Assert.Equal("Access__DeclaredGrants", DeploymentPortalConfig.AccessGrantsKey);
        Assert.Equal("/", c["Access__DeclaredGrants__0__Scope"]);
        Assert.Equal("Underwriter", c["Access__DeclaredGrants__0__Role"]);
        Assert.Equal("true", c["Access__DeclaredGrants__0__AllMembers"]);
        Assert.Equal("rbuergi", c["Access__DeclaredGrants__1__User"]);
        Assert.False(c.ContainsKey("Access__DeclaredGrants__1__AllMembers"));
        Assert.Equal("Widgets", c["Access__DeclaredGrants__2__Scope"]);
        Assert.Equal("WidgetTeam/WidgetTeam", c["Access__DeclaredGrants__2__Group"]);
    }

    [Fact]
    public void AnotherInstancesRecord_RendersNoGrant()
    {
        var other = DeploymentRecordJson.Read("""{ "$type": "DeploymentContent", "host": "customer.example.com" }""")!;
        var c = DeploymentPortalConfig.PortalConfig(other, PortalConfigOptions.Helm);
        Assert.DoesNotContain(c.Keys, k => k.StartsWith("Access__DeclaredGrants", StringComparison.Ordinal));
    }
}
