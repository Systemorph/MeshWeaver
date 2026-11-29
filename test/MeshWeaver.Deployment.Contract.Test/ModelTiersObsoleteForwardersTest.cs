#pragma warning disable CS0618 // the point of this suite is to call the obsolete forwarders
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json.Serialization;
using MeshWeaver.Deployment;
using Xunit;

namespace MeshWeaver.Deployment.Contract.Test;

/// <summary>
/// Pins the public members commit 4ba41fe5da deleted within major 4 and that in-mesh source (the installed
/// Hosting package's InstanceAction) still calls: a public symbol that runtime-compiled code uses is retired
/// as an [Obsolete] forwarder (a warning, never error:true), never deleted. Deleting one fails here.
/// </summary>
public class ModelTiersObsoleteForwardersTest
{
    [Theory]
    [InlineData(nameof(ModelTiers.Heavy), nameof(ModelTiers.Coding))]
    [InlineData(nameof(ModelTiers.Standard), nameof(ModelTiers.Reasoning))]
    [InlineData(nameof(ModelTiers.Light), nameof(ModelTiers.Chat))]
    public void AliasPropertyIsAnObsoleteWarningOnlyStringForwarder(string alias, string target)
    {
        var p = typeof(ModelTiers).GetProperty(alias);
        Assert.NotNull(p);
        Assert.Equal(typeof(string), p!.PropertyType);
        Assert.NotNull(p.GetMethod);
        Assert.NotNull(p.SetMethod); // init
        var obsolete = p.GetCustomAttribute<ObsoleteAttribute>();
        Assert.NotNull(obsolete);
        Assert.False(obsolete!.IsError, "a forwarder is a warning, never error:true");
        Assert.NotNull(p.GetCustomAttribute<JsonIgnoreAttribute>());

        var tiers = new ModelTiers();
        typeof(ModelTiers).GetProperty(alias)!.SetValue(tiers, "m/x"); // init-only, set reflectively
        Assert.Equal("m/x", typeof(ModelTiers).GetProperty(target)!.GetValue(tiers));
        Assert.Equal("m/x", p.GetValue(tiers));
    }

    [Fact]
    public void AliasInitDoesNotOverrideTheTierNodeName()
    {
        var t = new ModelTiers { Coding = "m/coding", Heavy = "m/heavy" };
        Assert.Equal("m/coding", t.Coding);
        Assert.Equal("m/coding", t.Heavy);
        Assert.Equal("m/h", new ModelTiers { Heavy = "m/h" }.Coding);
        Assert.Equal("m/s", new ModelTiers { Standard = "m/s" }.Reasoning);
        Assert.Equal("m/l", new ModelTiers { Light = "m/l" }.Chat);
    }

    [Fact]
    public void LegacyAliasesInUseIsAlwaysEmpty()
    {
        var m = typeof(ModelTiers).GetMethod(nameof(ModelTiers.LegacyAliasesInUse), Type.EmptyTypes);
        Assert.NotNull(m);
        Assert.Equal(typeof(ImmutableList<string>), m!.ReturnType);
        Assert.False(m.GetCustomAttribute<ObsoleteAttribute>()!.IsError);
        Assert.Empty(new ModelTiers { Coding = "m/c", Heavy = "m/h" }.LegacyAliasesInUse());
    }

    [Fact]
    public void LegacyTiersFluentForwardsToTierModels()
    {
        var m = typeof(DeploymentRecordExtensions).GetMethod("Tiers");
        Assert.NotNull(m);
        Assert.Equal(typeof(AiProviders), m!.ReturnType);
        Assert.False(m.GetCustomAttribute<ObsoleteAttribute>()!.IsError);

        var a = new AiProviders().Tiers(heavy: "m/h", standard: "m/s", light: "m/l", utility: "m/u");
        Assert.Equal("m/h", a.Tiers!.Coding);
        Assert.Equal("m/s", a.Tiers.Reasoning);
        Assert.Equal("m/l", a.Tiers.Chat);
        Assert.Equal("m/u", a.Tiers.Utility);
    }

    [Fact]
    public void AliasesAreNeverSerialized()
    {
        var json = DeploymentRecordJson.Write(new DeploymentContent { Host = "h", Ai = new AiProviders { Tiers = new ModelTiers { Coding = "m/c" } } });
        foreach (var alias in new[] { "heavy", "standard", "light" })
            Assert.DoesNotContain(alias, json, StringComparison.OrdinalIgnoreCase);
    }
}
#pragma warning restore CS0618
