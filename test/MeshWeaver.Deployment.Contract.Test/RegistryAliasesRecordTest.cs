using MeshWeaver.Deployment;
using Xunit;

namespace MeshWeaver.Deployment.Contract.Test;

/// <summary>
/// One registry can answer under two public names, and the module-published wake-up names it by only
/// one — so the record can declare the others, and every route renders them: a consumer mount's
/// <c>aliases</c> as <c>PluginCatalog:Registries:N:Aliases:M</c>, the single registry's
/// <c>registryUrlAliases</c> as <c>PluginCatalog:RegistryUrlAliases:M</c>, and a plugin registry's own
/// <c>homeUrlAliases</c> as <c>PluginCatalog:HomeUrlAliases:M</c>. Pinned here: the fields read from the
/// record's JSON, the boot file, the Aspire keys and the Helm pass-through carry the same keys, a record
/// that declares none renders nothing new, and the aliases are normalised once.
/// </summary>
public class RegistryAliasesRecordTest
{
    private const string ConsumerJson = """
        {
          "$type": "DeploymentContent",
          "host": "portal.example.com",
          "pluginRepos": [ { "name": "Plugins", "url": "https://packages.example.com", "aliases": [ "https://registry.example.com/" ] } ],
          "registryUrl": "https://packages.example.com",
          "registryUrlAliases": [ " https://registry.example.com " ]
        }
        """;

    private const string RegistryJson = """
        {
          "$type": "DeploymentContent",
          "host": "registry.example.com",
          "isPluginRegistry": true,
          "pluginRepos": [ { "name": "Plugins", "url": "https://github.com/Systemorph/MeshWeaver.Plugins", "isRegistrySource": true } ],
          "homeUrlAliases": [ "https://packages.example.com" ]
        }
        """;

    [Fact]
    public void TheRecordsJson_CarriesEveryAlias_AndWritesThemBack()
    {
        var consumer = DeploymentRecordJson.Read(ConsumerJson)!;
        Assert.Equal(["https://registry.example.com/"], consumer.PluginRepos[0].Aliases);
        Assert.Equal([" https://registry.example.com "], consumer.RegistryUrlAliases);
        var written = DeploymentRecordJson.Write(consumer);
        Assert.Contains("\"aliases\"", written);
        Assert.Contains("\"registryUrlAliases\"", written);

        var registry = DeploymentRecordJson.Read(RegistryJson)!;
        Assert.Equal(["https://packages.example.com"], registry.HomeUrlAliases);
        Assert.Contains("\"homeUrlAliases\"", DeploymentRecordJson.Write(registry));
    }

    [Fact]
    public void TheBootFile_CarriesTheConsumersAliases_Normalised()
    {
        var entries = DeploymentPortalConfig.BootConfigurationEntries(DeploymentRecordJson.Read(ConsumerJson)!);

        Assert.Contains("PluginCatalog:Registries:0:Url=https://packages.example.com", entries);
        Assert.Contains("PluginCatalog:Registries:0:Aliases:0=https://registry.example.com", entries);
        Assert.Contains("PluginCatalog:RegistryUrlAliases:0=https://registry.example.com", entries);
        Assert.DoesNotContain(entries, e => e.StartsWith("PluginCatalog:HomeUrlAliases", StringComparison.Ordinal));
    }

    [Fact]
    public void ARegistrysOwnAliases_RenderOnEveryRoute_AndOnlyForARegistry()
    {
        var registry = DeploymentRecordJson.Read(RegistryJson)!;

        Assert.Contains("PluginCatalog:HomeUrlAliases:0=https://packages.example.com",
            DeploymentPortalConfig.BootConfigurationEntries(registry));
        Assert.Equal("https://packages.example.com",
            DeploymentPortalConfig.PortalConfig(registry, PortalConfigOptions.Aspire("http://localhost:8080"))["PluginCatalog__HomeUrlAliases__0"]);
        Assert.Equal("https://packages.example.com",
            DeploymentPortalConfig.PortalConfig(registry, PortalConfigOptions.Helm)["PluginCatalog__HomeUrlAliases__0"]);

        // A consumer broadcasts nothing, so its list would be inert configuration — none renders.
        var consumer = registry with { IsPluginRegistry = false };
        Assert.Empty(DeploymentPortalConfig.HomeUrlAliasEntries(consumer));
        Assert.False(DeploymentPortalConfig.PortalConfig(consumer, PortalConfigOptions.Helm).ContainsKey("PluginCatalog__HomeUrlAliases__0"));
    }

    [Fact]
    public void BothPortalRoutes_CarryTheConsumersAliases_UnderTheSameKeys()
    {
        var record = DeploymentRecordJson.Read(ConsumerJson)!;
        var aspire = DeploymentPortalConfig.PortalConfig(record, PortalConfigOptions.Aspire("http://localhost:8080"));
        var helm = DeploymentPortalConfig.PortalConfig(record, PortalConfigOptions.Helm);

        foreach (var config in new[] { aspire, helm })
        {
            Assert.Equal("https://registry.example.com", config["PluginCatalog__Registries__0__Aliases__0"]);
            Assert.Equal("https://registry.example.com", config["PluginCatalog__RegistryUrlAliases__0"]);
        }
        // Helm still delivers the Name/Url/RegistryUrl through the chart's values, never the ConfigMap.
        Assert.False(helm.ContainsKey("PluginCatalog__Registries__0__Url"));
        Assert.False(helm.ContainsKey("PluginCatalog__RegistryUrl"));
    }

    [Fact]
    public void ARecordWithoutAliases_RendersNoAliasKey_OnAnyRoute()
    {
        var record = new DeploymentContent { Host = "portal.example.com" }
            .WithPluginRepo("Plugins", "https://packages.example.com")
            .WithRegistryUrl("https://packages.example.com");

        Assert.DoesNotContain(DeploymentPortalConfig.BootConfigurationEntries(record), e => e.Contains("Aliases", StringComparison.Ordinal));
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
            Assert.DoesNotContain(DeploymentPortalConfig.PortalConfig(record, options).Keys, k => k.Contains("Aliases", StringComparison.Ordinal));
    }

    [Fact]
    public void AliasesAreTrimmed_Deduplicated_AndNeverRepeatThePrimary()
    {
        Assert.Equal(["https://b.example"],
            PluginRepoMount.NormalizeAliases([" https://b.example/ ", "", "HTTPS://B.EXAMPLE", "https://a.example/"], "https://a.example"));
        Assert.Empty(PluginRepoMount.NormalizeAliases(null, null));

        // An alias of no registry names nothing: without a RegistryUrl the aliases render nothing.
        Assert.Empty(DeploymentPortalConfig.RegistryUrlEntries(null, ["https://b.example"]));
        Assert.Equal(["PluginCatalog:RegistryUrl=https://a.example", "PluginCatalog:RegistryUrlAliases:0=https://b.example"],
            DeploymentPortalConfig.RegistryUrlEntries("https://a.example/", ["https://b.example", "https://a.example"]));
    }

    [Fact]
    public void TheFluentSurface_SetsTheMountsAliasesByName()
    {
        var record = new DeploymentContent()
            .WithPluginRepo("Plugins", "https://packages.example.com")
            .WithPluginRepo("Education", "https://edu.example.com")
            .WithPluginRepoAliases("plugins", "https://registry.example.com");

        Assert.Equal(["https://registry.example.com"], record.PluginRepos[0].Aliases);
        Assert.Empty(record.PluginRepos[1].Aliases);
        Assert.Equal(["PluginCatalog:Registries:0:Aliases:0=https://registry.example.com"],
            DeploymentPortalConfig.RegistryAliasEntries(record.PluginRepos));
    }

    [Fact]
    public void ARegistrySourceWithAliases_IsRefusedByName()
    {
        var source = new PluginRepoMount
        {
            Name = "Plugins", Url = "https://github.com/Systemorph/MeshWeaver.Plugins", IsRegistrySource = true,
            Aliases = ["https://github.com/Systemorph/Other"],
        };

        Assert.Contains("aliases", source.Problem());
        Assert.Null((source with { IsRegistrySource = false }).Problem());
    }
}
