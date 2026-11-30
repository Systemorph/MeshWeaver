using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// ONE registry can answer under two public names (its original host and a second name a separate
/// package service serves). The module-published wake-up names the registry by ONE of them
/// (<see cref="ModulePublished.Registry"/> — its <c>HomeUrl</c>, or the host the publish arrived on),
/// and the consumer used to match that against its configured <see cref="PluginRegistryReference.Url"/>
/// by host alone — so a consumer that configured the OTHER name dropped every wake-up as "a registry
/// this installation does not consume" and waited for the 30-minute safety net. Pinned here: either
/// side may now declare aliases (<c>PluginCatalog:Registries:N:Aliases:M</c> /
/// <c>PluginCatalog:RegistryUrlAliases:M</c> on the consumer, <see cref="ModulePublished.Aliases"/>
/// from <c>PluginCatalog:HomeUrlAliases:M</c> on the registry), any configured name matching any
/// announced name is a match, a mismatch is still dropped, the host rule is unchanged
/// (case-insensitive, unreadable values match nothing), and the notice stays wire-compatible.
/// </summary>
public class ARegistryIsRecognisedUnderAnyOfItsNamesTest
{
    private const string Original = "https://registry.example.com";
    private const string Second = "https://packages.example.com";

    private static ModulePublished Notice(string registry, params string[] aliases) => new()
    {
        Registry = registry,
        Aliases = aliases.Length == 0 ? null : aliases,
        Package = "Plugins/Foo",
    };

    private static PluginRegistryReference Configured(string url, params string[] aliases) =>
        new() { Name = "Plugins", Url = url, Aliases = [.. aliases] };

    [Fact]
    public void AConsumerAlias_MatchesANoticeAnnouncedUnderTheOtherName()
    {
        var registry = Configured(Second, Original);

        RegistryUpdateReconciler.MatchRegistry([registry], Notice(Original))
            .Should().BeSameAs(registry, "the consumer declared the announced host as an alias of its registry");
    }

    [Fact]
    public void WithoutAliases_TheOtherNameIsStillDropped()
    {
        // Negative control: the defect as it was — same registry, other name, nothing declared.
        RegistryUpdateReconciler.MatchRegistry([Configured(Second)], Notice(Original))
            .Should().BeNull("no configured name and no announced name share a host");
        RegistryUpdateReconciler.MatchRegistry([Configured(Second, "https://elsewhere.example.org")], Notice(Original, "https://third.example.net"))
            .Should().BeNull("aliases widen the match only to the names declared");
    }

    [Fact]
    public void ANoticeAlias_MatchesAConsumerThatConfiguredTheOtherName()
    {
        var registry = Configured(Second);

        RegistryUpdateReconciler.MatchRegistry([registry], Notice(Original, Second))
            .Should().BeSameAs(registry, "the registry announced its second name beside its home url");
    }

    [Fact]
    public void TheMatchIsCaseInsensitive_AndIgnoresSchemeDefaultPortAndTrailingSlash()
    {
        var registry = Configured("https://PACKAGES.example.com/", "HTTPS://Registry.Example.COM:443/");

        RegistryUpdateReconciler.MatchRegistry([registry], Notice("https://registry.EXAMPLE.com"))
            .Should().BeSameAs(registry);
        RegistryUpdateReconciler.MatchRegistry([Configured(Original)], Notice("https://elsewhere.example.org", "http://REGISTRY.example.com"))
            .Should().NotBeNull("a notice alias goes through the same host rule");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("mailto:ops@registry.example.com")]
    [InlineData("https://registry.example.com@evil.example.org")]
    [InlineData("ftp://registry.example.com")]
    [InlineData("::not a url::")]
    public void AMalformedAlias_IsIgnored_OnEitherSide(string malformed)
    {
        // A malformed alias names no registry: it neither matches its own copy nor breaks the
        // matching of the well-formed names beside it.
        RegistryUpdateReconciler.MatchRegistry([Configured(Second, malformed)], Notice(malformed))
            .Should().BeNull("an unreadable value matches nothing, not a second copy of itself");
        RegistryUpdateReconciler.MatchRegistry([Configured(Second, malformed, Original)], Notice(Original))
            .Should().NotBeNull("the well-formed alias beside it still matches");
        RegistryUpdateReconciler.MatchRegistry([Configured(Second)], Notice(Original, malformed, Second))
            .Should().NotBeNull("the well-formed notice alias beside it still matches");
        ModulePublished.AliasesFor(Original, [malformed]).Should().BeNull("the registry never broadcasts it");
    }

    [Fact]
    public void TheFirstConfiguredRegistryThatMatches_Wins()
    {
        var other = Configured("https://education.example.com");
        var plugins = Configured(Second, Original);

        RegistryUpdateReconciler.MatchRegistry([other, plugins], Notice(Original)).Should().BeSameAs(plugins);
    }

    [Fact]
    public void AliasesBindFromConfiguration_OnANamedRegistryAndOnTheLegacyPair()
    {
        var named = Bind(new Dictionary<string, string?>
        {
            ["PluginCatalog:Registries:0:Name"] = "Plugins",
            ["PluginCatalog:Registries:0:Url"] = Second,
            ["PluginCatalog:Registries:0:Aliases:0"] = Original,
        });
        named.EffectiveRegistries.Single().Aliases.Should().Equal(Original);

        var legacy = Bind(new Dictionary<string, string?>
        {
            ["PluginCatalog:RegistryUrl"] = Second,
            ["PluginCatalog:RegistryToken"] = "token",
            ["PluginCatalog:RegistryUrlAliases:0"] = Original,
        });
        legacy.EffectiveRegistries.Single().Aliases.Should().Equal(Original);
        RegistryUpdateReconciler.MatchRegistry(legacy.EffectiveRegistries, Notice(Original)).Should().NotBeNull();

        var registrySide = Bind(new Dictionary<string, string?> { ["PluginCatalog:HomeUrlAliases:0"] = Second });
        registrySide.HomeUrlAliases.Should().Equal(Second);

        Bind([]).EffectiveRegistries.Should().BeEmpty();
        Bind(new Dictionary<string, string?> { ["PluginCatalog:RegistryUrl"] = Second })
            .EffectiveRegistries.Single().Aliases.Should().BeEmpty("no aliases configured is the old behaviour");
    }

    [Fact]
    public void TheLegacyTokenCopy_KeepsTheAliases()
    {
        // WithLegacyTokens COPIES a reference to attach the legacy token — the copy the drain matches
        // against, so a copy that dropped the aliases would undo them silently.
        var options = new PluginCatalogOptions
        {
            RegistryToken = "legacy",
            Registries = [Configured(Second, Original)],
        };

        var copied = RegistryTokenResolver.WithLegacyTokens(options, options.EffectiveRegistries).Single();

        copied.Token.Should().Be("legacy");
        copied.Aliases.Should().Equal(Original);
    }

    [Fact]
    public void TheNotice_IsWireCompatible_InBothDirections()
    {
        // An older registry's body (no aliases) reads exactly as before.
        var old = ModulePublished.TryParse("""{"event":"module-published","registry":"https://registry.example.com","package":"Plugins/Foo"}""");
        old.Should().NotBeNull();
        old!.Aliases.Should().BeNull();
        old.AnnouncedNames().Should().Equal(Original);

        // A registry with no aliases sends the body it always sent — no "aliases" key at all.
        Notice(Original).Serialize().Should().NotContain("aliases");

        // A registry with aliases round-trips them; an older consumer's reader ignores the extra field.
        var body = Notice(Original, Second).Serialize();
        ModulePublished.TryParse(body)!.Aliases.Should().Equal(Second);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("registry").GetString().Should().Be(Original);
    }

    [Fact]
    public void TheRegistryCarriesOnlyItsOtherReadableNames()
    {
        ModulePublished.AliasesFor(Original, [$" {Second}/ ", "https://REGISTRY.example.com", "https://packages.EXAMPLE.com", ""])
            .Should().Equal([Second], "trimmed, its own host dropped, a repeated host kept once");
        ModulePublished.AliasesFor(Original, null).Should().BeNull();
        ModulePublished.AliasesFor(Original, []).Should().BeNull();
    }

    private static PluginCatalogOptions Bind(Dictionary<string, string?> values)
    {
        var options = new PluginCatalogOptions();
        new ConfigurationBuilder().AddInMemoryCollection(values).Build()
            .GetSection(PluginCatalogOptions.SectionName).Bind(options);
        return options;
    }
}
