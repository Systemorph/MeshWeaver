using MeshWeaver.Deployment;
using Xunit;

namespace MeshWeaver.Deployment.Contract.Test;

/// <summary>
/// The fluent surface is a set of PURE transforms of the record: each call returns a new record,
/// leaves its input untouched, composes, and needs no Aspire — the same calls serve an AppHost,
/// the setup wizard, the template generator and a test. Defaults come from the record, never
/// from the builder.
/// </summary>
public class FluentBuilderTest
{
    /// <summary>
    /// A new instance ASKS FOR ITS CERTIFICATE without anyone saying so. The issuer is a record
    /// default, not something an overlay writes as an annotation: fabrikam.example.com had the
    /// annotation in its checked-in overlay and not on its record, a Provision renders from the
    /// record, and the host was served another instance's certificate for nine hours
    /// (2026-09-15). The default is what makes that shape unreachable for the next instance.
    /// </summary>
    [Fact]
    public void AnInstanceWithATlsSecretAsksForItsCertificateByDefault()
    {
        // Declared with nothing but a host and a TLS secret.
        var declared = new DeploymentContent()
            .WithHost("portal.example.com")
            .WithIngress(className: "nginx", tlsSecret: "portal-tls");
        Assert.Equal(IngressSpec.DefaultClusterIssuer, declared.Ingress!.ClusterIssuer);

        // The bare shape carries it too — a record that never calls WithIngress, and a record
        // written before the field existed, both deserialize onto this initializer.
        Assert.Equal(IngressSpec.DefaultClusterIssuer, new IngressSpec().ClusterIssuer);
        var old = DeploymentRecordJson.Read("""
            {"host":"portal.example.com","ingress":{"className":"nginx","tlsSecret":"portal-tls",
             "annotations":{"nginx.ingress.kubernetes.io/proxy-buffer-size":"16k"}}}
            """);
        Assert.Equal(IngressSpec.DefaultClusterIssuer, old!.Ingress!.ClusterIssuer);
    }

    /// <summary>
    /// The default never overrides a decision. An explicit issuer stands, and <c>none</c> — the
    /// opt-out for a Secret created by other means — survives the round trip rather than being
    /// helpfully replaced by the fleet's issuer.
    /// </summary>
    [Fact]
    public void AnExplicitIssuerStandsAndNoneIsKept()
    {
        var staging = new DeploymentContent().WithIngress(tlsSecret: "portal-tls", clusterIssuer: "letsencrypt-staging");
        Assert.Equal("letsencrypt-staging", staging.Ingress!.ClusterIssuer);

        var optedOut = new DeploymentContent().WithIngress(tlsSecret: "portal-tls", clusterIssuer: IngressSpec.NoClusterIssuer);
        Assert.Equal(IngressSpec.NoClusterIssuer, optedOut.Ingress!.ClusterIssuer);
        var reread = DeploymentRecordJson.Read(DeploymentRecordJson.Write(optedOut));
        Assert.Equal(IngressSpec.NoClusterIssuer, reread!.Ingress!.ClusterIssuer);

        // And a later call that says nothing about the issuer leaves the decision alone.
        Assert.Equal("letsencrypt-staging", staging.WithIngress(className: "nginx").Ingress!.ClusterIssuer);
    }

    [Fact]
    public void EveryTransformLeavesItsInputUntouched()
    {
        var bare = new DeploymentContent();
        var built = bare
            .WithHost("portal.example.com", "example.com")
            .WithNamespace("portal")
            .WithDatabase("portal", server: "pg-portal")
            .WithImage("ghcr.io/systemorph/memex-portal-ai", tag: "3.1.0")
            .WithPluginRepo("plugins", "https://github.com/Systemorph/MeshWeaver.Plugins", gitRef: "main")
            .PreInstall("MeshWeaver.Plugins/Hosting")
            .WithRequiredModule("MeshWeaver.Hosting.Postgres")
            .WithVolume("data", "/data", size: "128Gi")
            .WithReplicas(2)
            .WithKeyVault("kv-portal", "portal-")
            .WithKeyVaultSecrets(s => s.Map("Email__ClientSecret", "email-clientsecret"))
            .WithSignIn(microsoftClientId: "client", microsoftTenantId: "tenant")
            .WithEmail(mailboxAddress: "portal@example.com")
            .WithAi(a => a.OpenRouter(["anthropic/claude-sonnet-4"]).TierModels(coding: "anthropic/claude-opus-4"))
            .WithOperator(ns: "hosting")
            .WithStartupProbe(periodSeconds: 10, failureThreshold: 60)
            .WithPortalConfig("Features__Onboarding__InvitationOnly", "true");

        // The input is what it was.
        Assert.Equal(DeploymentRecordJson.Write(new DeploymentContent()), DeploymentRecordJson.Write(bare));

        // And the output carries every call.
        Assert.Equal("portal.example.com", built.Host);
        Assert.Equal("portal", built.Namespace);
        Assert.Equal("portal", built.Database);
        Assert.Equal("3.1.0", built.PinnedImageTag);
        Assert.Single(built.PluginRepos);
        Assert.Equal(["MeshWeaver.Plugins/Hosting"], built.PreInstall);
        Assert.Contains("MeshWeaver.Hosting.Postgres", built.RequiredModules);
        Assert.Single(built.Volumes);
        Assert.Equal(2, built.Replicas);
        Assert.Equal("kv-portal", built.KeyVault);
        Assert.Contains(built.KeyVaultSecrets!.Secrets, s => s.Key == "Email__ClientSecret" && s.VaultSecret == "email-clientsecret");
        Assert.Equal("client", built.SignIn!.MicrosoftClientId);
        Assert.Equal("portal@example.com", built.Email!.MailboxAddress);
        Assert.Equal("anthropic/claude-opus-4", built.Ai!.Tiers!.Coding);
        Assert.Equal("hosting", built.Operator!.Namespace);
        Assert.Equal(60, built.StartupProbe!.FailureThreshold);
        Assert.Equal("true", built.ExtraPortalConfig["Features__Onboarding__InvitationOnly"]);
    }

    /// <summary>
    /// The EU-only AI keys a record carries reach the portal config under exactly the names the
    /// portal reads and the chart renders: the EU route's section (<c>OpenRouterEU__*</c>), the
    /// instance requirement (<c>AI__RequiredDataResidency</c>) and a section's own processing marks
    /// (<c>{Section}__DataResidency</c> / <c>__DataRetention</c>). A record that states none of
    /// them renders none — every existing record renders byte-identically.
    /// </summary>
    [Fact]
    public void TheEuAiKeysRenderUnderThePortalsNames()
    {
        var record = new DeploymentContent().WithAi(a => a
            .OpenRouter(["z-ai/glm-5.3"])
            .OpenRouterEU(["z-ai/glm-5.3", "mistralai/mistral-medium-3"])
            .RequiredDataResidency(" Eu ")
            .TierModels(coding: "Provider/OpenRouterEU/z-ai/glm-5.3"));
        record = record with
        {
            Ai = record.Ai! with
            {
                Anthropic = new ModelProvider { Models = ["claude-sonnet-5"], DataResidency = "Eu", DataRetention = "ZDR" },
                // An Order / Enabled stated on the EU route anyway renders NOTHING — the chart has no
                // OpenRouterEU__Order and no feature flag reader, and Memex's key coverage would red.
                OpenRouterEU = record.Ai.OpenRouterEU! with { Order = 3, Enabled = true, DataResidency = "Eu" },
            },
        };

        var c = DeploymentPortalConfig.PortalConfig(record, PortalConfigOptions.Helm);

        Assert.Equal("z-ai/glm-5.3", c["OpenRouterEU__Models__0"]);
        Assert.Equal("mistralai/mistral-medium-3", c["OpenRouterEU__Models__1"]);
        Assert.False(c.ContainsKey("OpenRouterEU__Order"), "no Order key exists for the EU route");
        Assert.False(c.ContainsKey("Features__Ai__Providers__OpenRouterEU"), "no feature flag is rendered for the EU route");
        Assert.Equal("Eu", c["OpenRouterEU__DataResidency"]);
        Assert.False(c.ContainsKey("OpenRouterEU__Endpoint"), "no override stated — the portal's EU default stands");
        Assert.Equal("Eu", c["AI__RequiredDataResidency"]);
        Assert.Equal("Eu", c["Anthropic__DataResidency"]);
        Assert.Equal("ZDR", c["Anthropic__DataRetention"]);
        Assert.Equal("Provider/OpenRouterEU/z-ai/glm-5.3", c["AI__Tiers__coding"]);
        Assert.False(c.ContainsKey("OpenRouter__DataResidency"), "an unstated mark renders nothing");

        var endpoint = new DeploymentContent().WithAi(a => a.OpenRouterEU([], endpoint: " https://eu.openrouter.example/api/v1 "));
        Assert.Equal("https://eu.openrouter.example/api/v1",
            DeploymentPortalConfig.PortalConfig(endpoint, PortalConfigOptions.Helm)["OpenRouterEU__Endpoint"]);

        // Blank renders nothing — the chart's contract for these keys: a blank endpoint is the EU
        // default, a blank model slot names nothing, and neither becomes an empty key.
        var blanks = new DeploymentContent().WithAi(a => a.OpenRouterEU(["", " z-ai/glm-5.3 ", "  "], endpoint: "  "));
        var bc = DeploymentPortalConfig.PortalConfig(blanks, PortalConfigOptions.Helm);
        Assert.False(bc.ContainsKey("OpenRouterEU__Endpoint"), "a blank endpoint renders no key");
        Assert.Equal("z-ai/glm-5.3", bc["OpenRouterEU__Models__0"]);
        Assert.False(bc.ContainsKey("OpenRouterEU__Models__1"), "blank slots render no key");

        var plain = DeploymentPortalConfig.PortalConfig(new DeploymentContent().WithAi(a => a.OpenRouter(["z-ai/glm-5.3"])), PortalConfigOptions.Helm);
        Assert.DoesNotContain(plain.Keys, k => k.StartsWith("OpenRouterEU__", StringComparison.Ordinal)
                                               || k.EndsWith("__DataResidency", StringComparison.Ordinal)
                                               || k.EndsWith("__DataRetention", StringComparison.Ordinal)
                                               || k == "AI__RequiredDataResidency");

        // The record round-trips through its JSON form with the new fields intact.
        var back = DeploymentRecordJson.Read(DeploymentRecordJson.Write(record))!;
        Assert.Equal("Eu", back.Ai!.RequiredDataResidency);
        Assert.Equal(2, back.Ai.OpenRouterEU!.Models.Count);
        Assert.Equal("ZDR", back.Ai.Anthropic!.DataRetention);
    }

    /// <summary>A model name reaches the instance without the spaces typed around it, for every provider.</summary>
    [Fact]
    public void AModelNameRendersWithoutTheSpacesAroundIt()
    {
        var provider = new ModelProvider { Models = ["  z-ai/glm-5.3 "] };
        var c = DeploymentPortalConfig.PortalConfig(new DeploymentContent
        {
            Ai = new AiProviders
            {
                Anthropic = provider, AzureAis = provider, AzureFoundry = provider, OpenRouter = provider, OpenRouterEU = provider,
            },
        }, PortalConfigOptions.Helm);
        foreach (var section in new[] { "Anthropic", "AzureAIS", "AzureFoundry", "OpenRouter", "OpenRouterEU" })
            Assert.Equal("z-ai/glm-5.3", c[$"{section}__Models__0"]);
    }

    /// <summary>A model name of spaces only is an empty slot, and the slots after it keep their number.</summary>
    [Fact]
    public void AModelNameOfSpacesOnlyRendersAsAnEmptySlot()
    {
        var c = DeploymentPortalConfig.PortalConfig(new DeploymentContent
        {
            Ai = new AiProviders { OpenRouter = new ModelProvider { Models = ["   ", "z-ai/glm-5.3"] } },
        }, PortalConfigOptions.Helm);
        Assert.Equal("", c["OpenRouter__Models__0"]);
        Assert.Equal("z-ai/glm-5.3", c["OpenRouter__Models__1"]);
    }

    /// <summary>
    /// Systemorph/MeshWeaver.Plugins#4366 — the per-model context-window map
    /// (<c>ai.&lt;provider&gt;.contextWindowTokens</c>) reaches the portal as indexed PAIRS, never with the
    /// model id in the key (an id carries <c>/</c>, which no ConfigMap or environment variable may). Read
    /// from the record's JSON exactly as a deployment record states it; blank ids render nothing, the
    /// order is ordinal and therefore stable, and a non-positive window is refused at render.
    /// </summary>
    [Fact]
    public void TheContextWindowMapRendersAsIndexedPairs()
    {
        const string json = """
            {
              "ai": {
                "openRouterEU": {
                  "models": [ "z-ai/glm-5.3", "anthropic/claude-opus-5.5" ],
                  "contextWindowTokens": { "z-ai/glm-5.3": 202752, "anthropic/claude-opus-5.5": 1000000, "  ": 5 }
                }
              }
            }
            """;
        var record = DeploymentRecordJson.Read(json)!;
        Assert.Equal(202752, record.Ai!.OpenRouterEU!.ContextWindowTokens["z-ai/glm-5.3"]);

        var c = DeploymentPortalConfig.PortalConfig(record, PortalConfigOptions.Helm);

        Assert.Equal("anthropic/claude-opus-5.5", c["OpenRouterEU__ContextWindowTokens__0__Model"]);
        Assert.Equal("1000000", c["OpenRouterEU__ContextWindowTokens__0__Tokens"]);
        Assert.Equal("z-ai/glm-5.3", c["OpenRouterEU__ContextWindowTokens__1__Model"]);
        Assert.Equal("202752", c["OpenRouterEU__ContextWindowTokens__1__Tokens"]);
        Assert.False(c.ContainsKey("OpenRouterEU__ContextWindowTokens__2__Model"), "a blank id renders nothing");
        Assert.DoesNotContain(c.Keys, k => k.Contains('/'));
        // The models list is untouched — the map is additive.
        Assert.Equal("z-ai/glm-5.3", c["OpenRouterEU__Models__0"]);

        // A record without the map renders no window key at all.
        var plain = DeploymentPortalConfig.PortalConfig(
            new DeploymentContent().WithAi(a => a.OpenRouterEU(["z-ai/glm-5.3"])), PortalConfigOptions.Helm);
        Assert.DoesNotContain(plain.Keys, k => k.Contains("__ContextWindowTokens__", StringComparison.Ordinal));

        // The map survives the record's JSON round trip.
        var back = DeploymentRecordJson.Read(DeploymentRecordJson.Write(record))!;
        Assert.Equal(1000000, back.Ai!.OpenRouterEU!.ContextWindowTokens["anthropic/claude-opus-5.5"]);

        // A window that is not positive is a record mistake, named at render.
        var zero = record with
        {
            Ai = record.Ai with
            {
                OpenRouterEU = record.Ai.OpenRouterEU with
                {
                    ContextWindowTokens = record.Ai.OpenRouterEU.ContextWindowTokens.SetItem("z-ai/glm-5.3", 0),
                },
            },
        };
        var refused = Assert.Throws<InvalidOperationException>(
            () => DeploymentPortalConfig.PortalConfig(zero, PortalConfigOptions.Helm));
        Assert.Contains("z-ai/glm-5.3", refused.Message);
    }

    [Fact]
    public void TheActionsExecutorReachesTheConfigWithTheOperatorJobOff()
    {
        // Plugins#1738: the control instance runs its actions through aks-ops.yml and the GitHub App,
        // with the in-cluster Job disabled. The switch must therefore render on its own, and the
        // Job flag must NOT come along with it.
        var record = new DeploymentContent().WithOperatorExecutor(" actions ", "rbuergi");
        Assert.False(record.Operator!.Enabled);
        Assert.Equal("Actions", record.Operator.Executor);
        Assert.Equal("rbuergi", record.Operator.Maintainer);

        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
        {
            var config = DeploymentPortalConfig.PortalConfig(record, options);
            Assert.Equal("Actions", config["Hosting__Operator__Executor"]);
            Assert.Equal("rbuergi", config["Hosting__Operator__Maintainer"]);
            Assert.False(config.ContainsKey("Hosting__Operator__Enabled"), "the executor switch must not arm the operator Job");
        }

        // Switching back keeps the maintainer, and an operator without an executor emits no key.
        Assert.Equal("rbuergi", record.WithOperatorExecutor("Job").Operator!.Maintainer);
        var jobOnly = DeploymentPortalConfig.PortalConfig(new DeploymentContent().WithOperator(), PortalConfigOptions.Helm);
        Assert.False(jobOnly.ContainsKey("Hosting__Operator__Executor"), "blank means Job, and the chart's default says so");
        Assert.False(jobOnly.ContainsKey("Hosting__Operator__Maintainer"));

        // The portal reads anything but "Actions" as Job, so a misspelling must not reach it.
        Assert.Throws<ArgumentException>(() => new DeploymentContent().WithOperatorExecutor("Action"));

        // The maintainer is trimmed on the way in; null keeps it, blank clears it.
        Assert.Equal("rbuergi", new DeploymentContent().WithOperatorExecutor("Actions", "  rbuergi ").Operator!.Maintainer);
        Assert.Null(record.WithOperatorExecutor("Actions", "  ").Operator!.Maintainer);

        // A record that never passed the transform (JSON, an initializer) renders the same way on
        // both renderers, and a misspelling fails closed on both rather than reaching the portal.
        var raw = new DeploymentContent { Operator = new HostingOperatorSpec { Executor = " actions ", Maintainer = " rbuergi " } };
        var misspelled = new DeploymentContent { Operator = new HostingOperatorSpec { Executor = "Action" } };
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
        {
            var config = DeploymentPortalConfig.PortalConfig(raw, options);
            Assert.Equal("Actions", config["Hosting__Operator__Executor"]);
            Assert.Equal("rbuergi", config["Hosting__Operator__Maintainer"]);
            Assert.Throws<InvalidOperationException>(() => DeploymentPortalConfig.PortalConfig(misspelled, options));
        }
    }

    [Fact]
    public void MaintainerSignsAloneRendersOnlyWhenTrue_OnBothRenderers_AndSurvivesTheContract()
    {
        // Policy sole-maintainer-approval: the record declares that the maintainer's one signature
        // satisfies a signature gate of any count. It must survive the JSON contract, render the
        // literal "true" on both renderers, and default to false with NO key.
        var alone = new DeploymentContent
        {
            Operator = new HostingOperatorSpec { Executor = "Actions", Maintainer = "rbuergi", MaintainerSignsAlone = true },
        };
        var json = DeploymentRecordJson.Write(alone);
        Assert.Contains("\"maintainerSignsAlone\":true", json);
        Assert.True(DeploymentRecordJson.Read(json)!.Operator!.MaintainerSignsAlone);
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
        {
            var config = DeploymentPortalConfig.PortalConfig(alone, options);
            Assert.Equal("true", config["Hosting__Operator__MaintainerSignsAlone"]);
            Assert.Equal("rbuergi", config["Hosting__Operator__Maintainer"]);
        }

        // Negative controls: a record that does not name it reads false and renders no key, before
        // and after a round trip, and switching it off removes the key.
        var plain = DeploymentRecordJson.Read("{\"operator\":{\"executor\":\"Actions\",\"maintainer\":\"rbuergi\"}}")!;
        Assert.False(plain.Operator!.MaintainerSignsAlone);
        Assert.False(DeploymentPortalConfig.PortalConfig(plain, PortalConfigOptions.Helm).ContainsKey("Hosting__Operator__MaintainerSignsAlone"));
        var off = alone with { Operator = alone.Operator with { MaintainerSignsAlone = false } };
        Assert.False(DeploymentPortalConfig.PortalConfig(off, PortalConfigOptions.Helm).ContainsKey("Hosting__Operator__MaintainerSignsAlone"));

        // The key is RESERVED for the typed field: an extra naming it, in any case, never re-enables it
        // behind a record that says false — on either renderer.
        var shadowed = off with
        {
            ExtraPortalConfig = off.ExtraPortalConfig
                .SetItem("Hosting__Operator__MaintainerSignsAlone", "true")
                .SetItem("HOSTING__OPERATOR__MAINTAINERSIGNSALONE", "true")
                // .NET configuration reads ':' and '__' as the same separator — the same setting.
                .SetItem("Hosting:Operator:MaintainerSignsAlone", "true"),
        };
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
            Assert.DoesNotContain(DeploymentPortalConfig.PortalConfig(shadowed, options).Keys,
                k => SameSetting(k, "Hosting__Operator__MaintainerSignsAlone"));
    }

    // Whether an environment name addresses the given setting as .NET configuration reads it.
    private static bool SameSetting(string key, string setting) =>
        string.Equals(key.Replace("__", ":"), setting.Replace("__", ":"), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void ACustomerGovernedRecordSurvivesTheContractAndRendersNothingIntoThePortal()
    {
        // Policy customer-instance-governance (Plugins#2495): the record DECLARES that the instance's
        // own administrators approve what it requests. The control plane reads it from the record,
        // so it must survive the JSON contract, and it must default to false so every record that
        // never names it keeps the control-side rule.
        var governed = new DeploymentContent
        {
            Operator = new HostingOperatorSpec { Maintainer = "customer.admin", CustomerGoverned = true },
        };
        var json = DeploymentRecordJson.Write(governed);
        Assert.Contains("\"customerGoverned\":true", json);
        Assert.True(DeploymentRecordJson.Read(json)!.Operator!.CustomerGoverned);
        Assert.Equal("customer.admin", DeploymentRecordJson.Read(json)!.Operator!.Maintainer);

        // Negative control: a record that does not name it reads false, before and after a round trip.
        var plain = DeploymentRecordJson.Read("{\"operator\":{\"maintainer\":\"rbuergi\"}}")!;
        Assert.False(plain.Operator!.CustomerGoverned);
        Assert.False(DeploymentRecordJson.Read(DeploymentRecordJson.Write(plain))!.Operator!.CustomerGoverned);

        // It is the control plane's input only, so neither renderer emits a key for it.
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
            Assert.DoesNotContain(DeploymentPortalConfig.PortalConfig(governed, options).Keys,
                k => k.Contains("CustomerGoverned", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SelfServiceSecrets_AreEmptyByDefault_SurviveTheContract_AndRenderNothingIntoThePortal()
    {
        var plain = DeploymentRecordJson.Read("{\"operator\":{\"maintainer\":\"rbuergi\"}}")!;
        Assert.Empty(plain.Operator!.SelfServiceSecrets);
        var optedIn = new DeploymentContent
        {
            Operator = new HostingOperatorSpec { SelfServiceSecrets = ["Google--OAuth--ClientSecret"] },
        };
        var json = DeploymentRecordJson.Write(optedIn);
        Assert.Contains("\"selfServiceSecrets\":[\"Google--OAuth--ClientSecret\"]", json);
        Assert.Equal(["Google--OAuth--ClientSecret"], DeploymentRecordJson.Read(json)!.Operator!.SelfServiceSecrets);
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
            Assert.DoesNotContain(DeploymentPortalConfig.PortalConfig(optedIn, options).Keys,
                k => k.Contains("SelfService", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SelfServiceSecrets_NeverReachThePortal_ThroughTheDeploymentRecordPayload()
    {
        // The portal also receives the record itself (Deployment__Record, via WritePortal); the allow-list is
        // read by the control plane ABOUT the deployment and must not travel there either.
        var optedIn = new DeploymentContent
        {
            Operator = new HostingOperatorSpec { Maintainer = "rbuergi", SelfServiceSecrets = ["Google--OAuth--ClientSecret"] },
        };
        var portal = DeploymentRecordJson.WritePortal(optedIn);
        Assert.DoesNotContain("Google--OAuth--ClientSecret", portal);
        Assert.Empty(DeploymentRecordJson.Read(portal)!.Operator!.SelfServiceSecrets);
        Assert.Equal("rbuergi", DeploymentRecordJson.Read(portal)!.Operator!.Maintainer);   // the rest of the block survives
        Assert.Contains("Google--OAuth--ClientSecret", DeploymentRecordJson.Write(optedIn)); // the control-side form keeps it
    }

    [Fact]
    public void IntakeAllowLists_AreEmptyByDefault_SurviveTheContract_AndNeverReachThePortal()
    {
        // A guest's setup-intake write (MeshWeaver.Plugins InstanceSecretWrites → guest intake) is admitted on these two lists;
        // a typed round trip that dropped them would silently revoke the record's opt-in.
        var plain = DeploymentRecordJson.Read("{\"operator\":{\"maintainer\":\"rbuergi\"}}")!;
        Assert.Empty(plain.Operator!.IntakeSecrets);
        Assert.Empty(plain.Operator!.IntakeFrom);
        var optedIn = new DeploymentContent
        {
            KeyVault = "vault",
            KeyVaultSecretPrefix = "acme-",
            Operator = new HostingOperatorSpec { Maintainer = "rbuergi", IntakeSecrets = ["acme-GitHub-Webhook-Secret"], IntakeFrom = ["portal-a"] },
        };
        var json = DeploymentRecordJson.Write(optedIn);
        Assert.Contains("\"intakeSecrets\":[\"acme-GitHub-Webhook-Secret\"]", json);
        Assert.Contains("\"intakeFrom\":[\"portal-a\"]", json);
        var back = DeploymentRecordJson.Read(json)!.Operator!;
        Assert.Equal(["acme-GitHub-Webhook-Secret"], back.IntakeSecrets);
        Assert.Equal(["portal-a"], back.IntakeFrom);
        var portal = DeploymentRecordJson.WritePortal(optedIn);
        Assert.DoesNotContain("acme-GitHub-Webhook-Secret", portal);
        Assert.DoesNotContain("portal-a", portal);
        Assert.Equal("rbuergi", DeploymentRecordJson.Read(portal)!.Operator!.Maintainer);
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
            Assert.DoesNotContain(DeploymentPortalConfig.PortalConfig(optedIn, options).Keys,
                k => k.Contains("Intake", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ACustomerGovernedRecordThatNamesModels_RendersTheSeedAndCeilingReading_OnBothRenderers()
    {
        // Policy model-settings-seed-and-ceiling (Plugins#2604): on a customer-governed record that
        // names models, the record SEEDS the instance's model settings and is their CEILING. The
        // instance learns that from ONE key; the model lists themselves render exactly as before.
        var governed = new DeploymentContent
        {
            Operator = new HostingOperatorSpec { Maintainer = "customer.admin", CustomerGoverned = true },
            Ai = new AiProviders
            {
                OpenRouterEU = new ModelProvider { Models = ["z-ai/glm-5.3", "moonshotai/kimi-k2.6"] },
                RequiredDataResidency = "Eu",
                Tiers = new ModelTiers { Coding = "Provider/OpenRouterEU/z-ai/glm-5.3" },
            },
        };
        Assert.True(DeploymentPortalConfig.IsModelCeiling(governed));
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
        {
            var config = DeploymentPortalConfig.PortalConfig(governed, options);
            Assert.Equal(DeploymentPortalConfig.ModelGovernanceSeedAndCeiling, config[DeploymentPortalConfig.ModelGovernanceKey]);
            Assert.Equal("z-ai/glm-5.3", config["OpenRouterEU__Models__0"]);
            Assert.Equal("Provider/OpenRouterEU/z-ai/glm-5.3", config["AI__Tiers__coding"]);
        }

        // Negative controls: a record that is not customer-governed keeps the default reading (no key),
        // and so does a customer-governed record that names no model — it has no model settings to cap with.
        var managed = governed with { Operator = governed.Operator! with { CustomerGoverned = false } };
        var noModels = governed with { Ai = governed.Ai! with { OpenRouterEU = new ModelProvider { Models = [" "] } } };
        var noAi = governed with { Ai = null };
        foreach (var record in new[] { managed, noModels, noAi })
        {
            Assert.False(DeploymentPortalConfig.IsModelCeiling(record));
            Assert.False(DeploymentPortalConfig.PortalConfig(record, PortalConfigOptions.Helm).ContainsKey(DeploymentPortalConfig.ModelGovernanceKey));
        }

        // The key is RESERVED for the typed fields: an extra can neither impose a ceiling the record does
        // not declare nor lift one it does — in any case, on either renderer.
        var imposed = managed with
        {
            ExtraPortalConfig = managed.ExtraPortalConfig
                .SetItem("AI__ModelGovernance", "SeedAndCeiling")
                .SetItem("ai__modelgovernance", "SeedAndCeiling")
                // The colon spelling is the same setting to .NET configuration (review of #6809).
                .SetItem("AI:ModelGovernance", "SeedAndCeiling"),
        };
        var lifted = governed with
        {
            ExtraPortalConfig = governed.ExtraPortalConfig
                .SetItem("AI__MODELGOVERNANCE", "Record")
                .SetItem("ai:modelgovernance", "Record"),
        };
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
        {
            Assert.DoesNotContain(DeploymentPortalConfig.PortalConfig(imposed, options).Keys,
                k => SameSetting(k, DeploymentPortalConfig.ModelGovernanceKey));
            var liftedConfig = DeploymentPortalConfig.PortalConfig(lifted, options);
            Assert.Single(liftedConfig.Keys, k => SameSetting(k, DeploymentPortalConfig.ModelGovernanceKey));
            Assert.Equal(DeploymentPortalConfig.ModelGovernanceSeedAndCeiling, liftedConfig[DeploymentPortalConfig.ModelGovernanceKey]);
        }
    }

    [Fact]
    public void TheSameRecordRendersTheSameKeysForHelmAndForAspire()
    {
        // The two renderers differ in exactly the ways PortalConfigOptions names: Helm emits the
        // MEMEX_* database keys from the record (Aspire's Postgres resource injects its own) and
        // the in-cluster Mcp__BaseUrl (the adapter sets that key to the endpoint Aspire allocates,
        // so the derivation emits nothing for it — never a blank); Aspire emits the plugin-catalog
        // boot wiring as env (Helm hands the same entries to the operator's catalog config file),
        // and SelfUpdate__Registry when the image host is not the default (the chart renders it from
        // selfUpdate.registry; the memex fixture is on the default host, so it renders neither).
        // Everything else is one derivation, key for key.
        var record = DeploymentRecordJson.ReadFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "memex.json"));
        var helm = DeploymentPortalConfig.PortalConfig(record, PortalConfigOptions.Helm);
        var aspire = DeploymentPortalConfig.PortalConfig(record, PortalConfigOptions.Aspire(mcpBaseUrl: null));

        var helmOnly = helm.Keys.Except(aspire.Keys).ToList();
        var aspireOnly = aspire.Keys.Except(helm.Keys).ToList();

        Assert.False(aspire.ContainsKey("Mcp__BaseUrl"), "the Aspire view must not emit a blank Mcp__BaseUrl — the adapter owns that key");
        Assert.True(helmOnly.All(k => k.StartsWith("MEMEX_", StringComparison.Ordinal) || k == "Mcp__BaseUrl"),
            "keys Helm renders and Aspire does not, beyond the database keys and the in-cluster MCP URL: " + string.Join(", ", helmOnly));
        Assert.True(aspireOnly.All(k => k.StartsWith("PluginCatalog__", StringComparison.Ordinal) || k == "SelfUpdate__Registry"),
            "keys Aspire renders and Helm does not, beyond the catalog boot wiring and the self-update registry: " + string.Join(", ", aspireOnly));
        Assert.True(helmOnly.Count > 0 && aspireOnly.Count > 0, "the memex record should exercise both documented differences");

        var shared = helm.Keys.Intersect(aspire.Keys).ToList();
        var differing = shared.Where(k => helm[k] != aspire[k]).ToList();
        Assert.True(shared.Count > 40, $"only {shared.Count} shared keys — the memex record renders far more");
        Assert.True(differing.Count == 0,
            "shared keys whose value differs between the renderers: " + string.Join(", ", differing));
    }

    /// <summary>
    /// Systemorph/MeshWeaver.Plugins#2994: control runs <c>meshweaver.azurecr.io/memex-control</c>,
    /// and nothing rendered that into the self-updater, whose default lists <c>memex-portal-ai</c> —
    /// the working instances' image. The record's repository now renders as
    /// <c>SelfUpdate__PortalRepository</c> (and an explicit migration repository as
    /// <c>SelfUpdate__MigrationRepository</c>) on both renderers; a record on the default
    /// repositories renders neither key (the negative control), so the fleet's other records render
    /// byte-identically.
    /// </summary>
    [Fact]
    public void ARecordOnANonDefaultRepository_TellsTheSelfUpdaterWhichRepositoryToList()
    {
        var control = new DeploymentContent
        {
            ImageRepository = "meshweaver.azurecr.io/memex-control",
            MigrationImageRepository = "meshweaver.azurecr.io/memex-migration",
        };
        var mirrored = new DeploymentContent
        {
            ImageRepository = "cr.example.test:5000/estate/memex-control",
            MigrationImageRepository = "cr.example.test:5000/estate/ctl/memex-migration",
        };
        // A migration repository the AKS operator cannot roll (any name but memex-migration) is
        // REFUSED by both derivations, never rendered: the updater would list it while the release
        // runs the paired memex-migration, and the next roll is refused.
        var unrollable = new DeploymentContent
        {
            ImageRepository = "cr.example.test:5000/estate/memex-control",
            MigrationImageRepository = "cr.example.test:5000/estate/memex-migration-ctl",
        };
        Assert.Throws<InvalidOperationException>(() => DeploymentPortalConfig.SelfUpdateMigrationRepository(unrollable));
        Assert.Throws<InvalidOperationException>(() => DeploymentPortalConfig.MigrationImage(unrollable, "t"));
        // A memex-migration repository on ANOTHER registry is refused too: the updater has ONE
        // registry, derived from the portal image, so it would poll ghcr.io for ops/memex-migration
        // while the release deployed it from cr.example. Hostless vs hosted is a different host.
        foreach (var crossRegistry in new[]
        {
            new DeploymentContent { ImageRepository = "ghcr.io/acme/memex-control", MigrationImageRepository = "cr.example/ops/memex-migration" },
            new DeploymentContent { ImageRepository = "memex-control", MigrationImageRepository = "meshweaver.azurecr.io/memex-migration" },
        })
        {
            Assert.Throws<InvalidOperationException>(() => DeploymentPortalConfig.SelfUpdateMigrationRepository(crossRegistry));
            Assert.Throws<InvalidOperationException>(() => DeploymentPortalConfig.MigrationImage(crossRegistry, "t"));
        }
        // Host comparison ignores case (registry hosts are DNS names).
        Assert.Equal("MeshWeaver.AzureCR.io/memex-migration", DeploymentPortalConfig.EffectiveMigrationRepository(
            new DeploymentContent { ImageRepository = "meshweaver.azurecr.io/memex-control", MigrationImageRepository = "MeshWeaver.AzureCR.io/memex-migration" }));
        var fleet = new DeploymentContent { ImageRepository = "meshweaver.azurecr.io/memex-portal-ai" };
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
        {
            var c = DeploymentPortalConfig.PortalConfig(control, options);
            Assert.Equal("memex-control", c["SelfUpdate__PortalRepository"]);
            Assert.False(c.ContainsKey("SelfUpdate__MigrationRepository"), "memex-migration IS the default — restating it renders nothing");

            var m = DeploymentPortalConfig.PortalConfig(mirrored, options);
            Assert.Equal("estate/memex-control", m["SelfUpdate__PortalRepository"]);
            Assert.Equal("estate/ctl/memex-migration", m["SelfUpdate__MigrationRepository"]);

            // A BLANK migration repository is derived the way the operator pairs it — memex-migration
            // in the portal repository's directory — never the bare default, which on a registry
            // with an owner segment names a repository the instance never deployed.
            var ghcr = DeploymentPortalConfig.PortalConfig(new DeploymentContent { ImageRepository = "ghcr.io/systemorph/memex-portal-ai" }, options);
            Assert.Equal("systemorph/memex-portal-ai", ghcr["SelfUpdate__PortalRepository"]);
            Assert.Equal("systemorph/memex-migration", ghcr["SelfUpdate__MigrationRepository"]);
            // The repositories are PATHS; the registry they live on is the other half of the tuple.
            // Aspire renders it from the record (nothing else would); Helm leaves it to the chart's
            // selfUpdate.registry, so the same ConfigMap never carries the key twice.
            if (options.SelfUpdateRegistryKey)
            {
                Assert.Equal("ghcr.io", ghcr["SelfUpdate__Registry"]);
                Assert.Equal("cr.example.test:5000", m["SelfUpdate__Registry"]);
                Assert.False(c.ContainsKey("SelfUpdate__Registry"), "meshweaver.azurecr.io IS the default");
            }
            else
            {
                Assert.False(ghcr.ContainsKey("SelfUpdate__Registry"), "Helm: the chart renders selfUpdate.registry");
            }
            var blankControl = DeploymentPortalConfig.PortalConfig(new DeploymentContent { ImageRepository = "meshweaver.azurecr.io/memex-control" }, options);
            Assert.False(blankControl.ContainsKey("SelfUpdate__MigrationRepository"), "memex-migration beside a host-level repository IS the default");
            // ...and the image Aspire DEPLOYS as its migration (MemexHostingExtensions.Images calls
            // MigrationImage) is that same repository — never the portal image a substring replace
            // left on memex-control.
            Assert.Equal("meshweaver.azurecr.io/memex-migration:t",
                DeploymentPortalConfig.MigrationImage(new DeploymentContent { ImageRepository = "meshweaver.azurecr.io/memex-control" }, "t"));
            Assert.Equal("ghcr.io/systemorph/memex-migration:t",
                DeploymentPortalConfig.MigrationImage(new DeploymentContent { ImageRepository = "ghcr.io/systemorph/memex-portal-ai" }, "t"));

            // Negative control: the default repositories, and no repository at all, render nothing.
            foreach (var quiet in new[] { fleet, new DeploymentContent() })
            {
                var q = DeploymentPortalConfig.PortalConfig(quiet, options);
                Assert.False(q.ContainsKey("SelfUpdate__PortalRepository"), "the image default stands");
                Assert.False(q.ContainsKey("SelfUpdate__MigrationRepository"), "the image default stands");
                Assert.False(q.ContainsKey("SelfUpdate__Registry"), "the image default stands");
            }
        }
        Assert.Equal("library/memex-control", DeploymentPortalConfig.RepositoryPath("library/memex-control"));
        Assert.Equal("memex-control", DeploymentPortalConfig.RepositoryPath("localhost/memex-control"));
        Assert.Null(DeploymentPortalConfig.RepositoryPath("  "));
    }

    [Fact]
    public void ABareRecordStatesItsStorageAndPort()
    {
        // Rule (c): defaults live on the record. A bare record already renders a bootable portal.
        var config = DeploymentPortalConfig.PortalConfig(new DeploymentContent(), PortalConfigOptions.Aspire(mcpBaseUrl: null));
        Assert.Equal("PostgreSql", config["Graph__Storage__Type"]);
        Assert.Equal("Filesystem", config["Deployment__Backend"]);
        Assert.Equal("8080", config["ASPNETCORE_HTTP_PORTS"]);
    }

    /// <summary>
    /// What a NEW instance starts with: the record's platform policy and pattern render as the
    /// self-updater's seed keys, and a record that says nothing renders neither — the chart's own
    /// default (Stable, no pattern) must not be narrowed or widened by silence.
    /// </summary>
    [Fact]
    public void UpdatePolicyAndPattern_SeedANewInstance_ThroughTheConfig()
    {
        var record = new DeploymentContent().WithUpdatePolicy("Continuous").WithUpdatePattern(" 3.0.0-ci* ");
        Assert.Equal("3.0.0-ci*", record.UpdatePattern);
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080") })
        {
            var config = DeploymentPortalConfig.PortalConfig(record, options);
            Assert.Equal("Continuous", config["SelfUpdate__DefaultPolicy"]);
            Assert.Equal("3.0.0-ci*", config["SelfUpdate__DefaultPattern"]);

            var silent = DeploymentPortalConfig.PortalConfig(new DeploymentContent(), options);
            Assert.False(silent.ContainsKey("SelfUpdate__DefaultPolicy"), "an absent policy renders nothing — the image's own default stands");
            Assert.False(silent.ContainsKey("SelfUpdate__DefaultPattern"), "an absent pattern renders nothing");
        }
        Assert.Null(new DeploymentContent().WithUpdatePattern("  ").UpdatePattern);

        // The key binds to an enum on the pod: the renderer emits the canonical casing and refuses
        // a misspelling by name, instead of letting it abort the new replica's host.
        var lower = DeploymentPortalConfig.PortalConfig(new DeploymentContent().WithUpdatePolicy(" stable "), PortalConfigOptions.Helm);
        Assert.Equal("Stable", lower["SelfUpdate__DefaultPolicy"]);
        var misspelled = new DeploymentContent().WithUpdatePolicy("Continuos");
        var refusal = Assert.Throws<InvalidOperationException>(() => DeploymentPortalConfig.PortalConfig(misspelled, PortalConfigOptions.Helm));
        Assert.Contains("Continuos", refusal.Message);
        Assert.Contains("SelfUpdate__DefaultPolicy", refusal.Message);
    }

    /// <summary>
    /// 🚨 <c>updatePolicy: InstanceAdmin</c> hands the policy to the instance's own administrators:
    /// BOTH renderers (Helm and Aspire — the one derivation every caller passes through) emit neither
    /// self-update key, even with a pattern stated, and never refuse the value. CONTROL: a declared
    /// policy still renders both keys under both options.
    /// </summary>
    [Fact]
    public void InstanceAdminPolicy_RendersNoSelfUpdateKey_InEveryRenderer()
    {
        foreach (var options in new[] { PortalConfigOptions.Helm, PortalConfigOptions.Aspire("http://localhost:8080"), PortalConfigOptions.Aspire(mcpBaseUrl: null) })
        {
            foreach (var spelling in new[] { DeploymentPortalConfig.InstanceAdminUpdatePolicy, " instanceadmin " })
            {
                var config = DeploymentPortalConfig.PortalConfig(
                    new DeploymentContent().WithUpdatePolicy(spelling).WithUpdatePattern("4.*"), options);
                Assert.False(config.ContainsKey("SelfUpdate__DefaultPolicy"), $"'{spelling}' renders no policy key");
                Assert.False(config.ContainsKey("SelfUpdate__DefaultPattern"), $"'{spelling}' renders no pattern key either");
            }
            var declared = DeploymentPortalConfig.PortalConfig(
                new DeploymentContent().WithUpdatePolicy("Continuous").WithUpdatePattern("4.*"), options);
            Assert.Equal("Continuous", declared["SelfUpdate__DefaultPolicy"]);
            Assert.Equal("4.*", declared["SelfUpdate__DefaultPattern"]);
        }
        Assert.True(DeploymentPortalConfig.IsInstanceAdminUpdatePolicy(" INSTANCEADMIN "));
        Assert.False(DeploymentPortalConfig.IsInstanceAdminUpdatePolicy("Continuous"));
        Assert.False(DeploymentPortalConfig.IsInstanceAdminUpdatePolicy(null));
    }

    /// <summary>
    /// 🚂 /next is served from the portal image when no image is stated (policy
    /// <c>portal-next-in-platform-image</c>), so a record pinned to an override image must be able to
    /// move to that bundled shape: an EMPTY image clears the override (its replicas and origin with it),
    /// while a null one keeps whatever the record states.
    /// </summary>
    [Fact]
    public void WithPortalNext_AnEmptyImage_MovesAPinnedRecordToTheBundledFrontEnd()
    {
        var pinned = new DeploymentContent().WithPortalNext(image: "registry.example.test/portal-next:1", replicas: 2, portalOrigin: "http://x:8080");
        Assert.Equal("registry.example.test/portal-next:1", pinned.PortalNext!.Image);

        var kept = pinned.WithPortalNext();
        Assert.Equal("registry.example.test/portal-next:1", kept.PortalNext!.Image);
        Assert.Equal(2, kept.PortalNext.Replicas);

        var bundled = pinned.WithPortalNext(image: "");
        Assert.True(bundled.PortalNext!.Enabled);
        Assert.Null(bundled.PortalNext.Image);
        Assert.Null(bundled.PortalNext.Replicas);
        Assert.Null(bundled.PortalNext.PortalOrigin);
        Assert.Equal("registry.example.test/portal-next:1", pinned.PortalNext.Image);
    }
}
