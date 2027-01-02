using System.Collections.Generic;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Drives the broad-grant guard THROUGH the create write boundary (<c>BroadGrantRejection</c> in
/// <c>MeshExtensions</c>), not only through its pure predicates (<see cref="BroadGrantGuardTest"/>).
/// The enforcement is the security-relevant half of the guard, and its setting flips from
/// <see cref="BroadGrantMode.LogOnly"/> to <see cref="BroadGrantMode.Enforce"/>. These tests pin
/// what each mode does to the SAME write, so the flip changes exactly one thing.
///
/// <para>Every write here runs as System, so the RLS validators after the guard are bypassed and the
/// guard is the only thing that can refuse. A refusal therefore IS the guard's refusal, and its
/// catalog key is asserted so it cannot be some other validator's.</para>
/// </summary>
public abstract class BroadGrantGuardAtTheWriteBoundaryTestBase(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    /// <summary>The executor's activity, as the Governance package writes it.</summary>
    protected const string ActivityPath = "Governance/Activities/grant-public-guide";

    /// <summary>The platform identity with no statement of why it writes: the sweep's shape.</summary>
    protected static readonly AccessContext System = new()
    {
        ObjectId = WellKnownUsers.System,
        Name = WellKnownUsers.System,
    };

    /// <summary>The executor's identity: System, stamped with the activity it is executing.</summary>
    protected static readonly AccessContext Executor = System with { GovernedBy = ActivityPath };

    /// <summary>A grant of Viewer at <paramref name="scope"/>, with the executor's back-reference when given.</summary>
    protected static MeshNode Grant(string scope, string subject, string? governedBy = null) =>
        new($"{subject}_Access", $"{scope}/_Access")
        {
            Name = $"{subject} access",
            NodeType = AccessAssignmentGuard.AccessAssignmentNodeType,
            MainNode = scope,
            State = MeshNodeState.Active,
            Content = new AccessAssignment
            {
                AccessObject = subject,
                Roles = [new RoleAssignment { Role = "Viewer" }],
                GovernedBy = governedBy,
            },
        };

    /// <summary>
    /// The Store's plan-tier grant (<c>PlanGroups.TierGrant</c> in MeshWeaver.Plugins, written by
    /// <c>PluginGate.SeedGating</c> as System): <c>{scope}/_Access/plantier-{tier}</c>, a grant of
    /// <paramref name="roles"/> (Viewer unless given) to the tier GROUP <c>Admin/Tiers/{tier}</c>, with no
    /// <c>governedBy</c> and no <c>OnBehalfOf</c> - the writes Systemorph/MeshWeaver#9421 measured.
    /// </summary>
    protected static MeshNode TierGrant(
        string scope, string tier, string[]? roles = null, string? subject = null, string? id = null) =>
        new(id ?? $"plantier-{tier}", $"{scope}/_Access")
        {
            Name = $"plan tier {tier}",
            NodeType = AccessAssignmentGuard.AccessAssignmentNodeType,
            MainNode = scope,
            State = MeshNodeState.Active,
            Content = new AccessAssignment
            {
                AccessObject = subject ?? $"Admin/Tiers/{tier}",
                Roles = [.. (roles ?? new[] { "Viewer" }).Select(r => new RoleAssignment { Role = r })],
            },
        };

    /// <summary>Writes the activity node the default verifier reads, in the given state.</summary>
    protected Task WriteActivity(string state, string standard = "Governance/Standards/access.grant-broad") =>
        Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>().Write(
                new MeshNode("grant-public-guide", "Governance/Activities")
                {
                    Name = "Grant the guide to everyone",
                    NodeType = "Activity",
                    State = MeshNodeState.Active,
                    Content = new JsonObject { ["state"] = state, ["standard"] = standard },
                },
                Mesh.JsonSerializerOptions)
            .Should().Emit();

    /// <summary>
    /// A node a control plane ACTS on because it names an activity — the shape of
    /// <c>Admin/Provision/{package}</c> — with <c>governedBy</c> set to <paramref name="claim"/>.
    /// Not a grant, so the broad-grant shapes never see it: only the governed-claim check can.
    /// </summary>
    protected static MeshNode ClaimingNode(string scope, string id, string? claim) =>
        new(id, scope)
        {
            Name = $"request {id}",
            NodeType = "Markdown",
            State = MeshNodeState.Active,
            Content = claim is null
                ? new JsonObject { ["packageId"] = id }
                : new JsonObject { ["packageId"] = id, ["governedBy"] = claim },
        };

    /// <summary>Upserts <paramref name="node"/> as <paramref name="writer"/>; the response either way.</summary>
    protected Task<CreateOrUpdateNodeResponse> Upsert(MeshNode node, AccessContext writer) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAs(writer, () => ObserveNodeOperation(new CreateOrUpdateNodeRequest(node)))
            .Select(d => d.Message)
            .Should().Within(TestTimeouts.Convergence).Emit($"the upsert of {node.Path} must settle either way");

    /// <summary>
    /// Creates <paramref name="node"/> as <paramref name="writer"/> and returns the failure, or null
    /// when the create succeeded. Both outcomes are an emission, so a hang is a failure, not a pass.
    /// </summary>
    protected Task<Exception?> Create(MeshNode node, AccessContext writer) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>()
            .RunAs(writer, () => NodeFactory.CreateNode(node))
            .Select(_ => (Exception?)null)
            .Catch((Exception ex) => Observable.Return<Exception?>(ex))
            .Should().Within(TestTimeouts.Convergence).Emit($"the create of {node.Path} must settle either way");
}

/// <summary>The guard in <see cref="BroadGrantMode.Enforce"/>: the mode the setting flips to.</summary>
public class BroadGrantGuardEnforcedAtTheWriteBoundaryTest(ITestOutputHelper output)
    : BroadGrantGuardAtTheWriteBoundaryTestBase(output)
{
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) =>
        base.ConfigureMesh(builder).ConfigureServices(services =>
        {
            // LAYER the mode onto the host's configuration, never replace it: a bare
            // AddSingleton<IConfiguration> would drop every other key the mesh needs to boot.
            var configured = services.LastOrDefault(d => d.ServiceType == typeof(IConfiguration));
            if (configured is not null)
                services.Remove(configured);
            return services.AddSingleton<IConfiguration>(sp =>
            {
                var builder = new ConfigurationBuilder();
                if (Materialise(configured, sp) is { } host)
                    builder.AddConfiguration(host);
                return builder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [BroadGrantGuard.ModeKey] = nameof(BroadGrantMode.Enforce),
                }).Build();
            });
        });

    private static IConfiguration? Materialise(ServiceDescriptor? descriptor, IServiceProvider sp)
        => descriptor is null ? null
            : descriptor.ImplementationFactory is { } factory ? (IConfiguration)factory(sp)
            : descriptor.ImplementationInstance is IConfiguration instance ? instance
            : throw new InvalidOperationException(
                "The IConfiguration registration is neither a factory nor an instance, so this test "
                + "cannot layer the guard's mode onto it.");

    /// <summary>The 2026-09-29 shape: a System grant to everybody, with no governed activity behind it.</summary>
    [Fact]
    public async Task AnUngovernedGrantToEveryone_IsRefused_WithTheGuardsKeyedRefusal()
    {
        var grant = Grant("broadgrantenforced", WellKnownUsers.Public);

        var failure = await Create(grant, System);

        failure.Should().NotBeNull("Enforce refuses a broad grant that no executing governed activity accounts for");
        var refusal = failure?.RefusalText();
        refusal.Should().NotBeNull("the refusal must travel keyed, so a German viewer reads it in German");
        (refusal?.MessageKey).Should().Be(BroadGrantGuard.RefusalKey,
            "every writer here is System, so no validator after the guard can have refused it");
        (refusal?.Message ?? "").Should().Contain(grant.Path);
        (refusal?.Message ?? "").Should().Contain(BroadGrantGuard.StandardsKey,
            "the refusal names the allowlist setting instead of a list that can go stale");
    }

    /// <summary>The one way through: the executor's context and the grant name one EXECUTING activity.</summary>
    [Fact]
    public async Task AGrantByAnExecutingGovernedActivity_Passes()
    {
        await WriteActivity("Executing");

        var failure = await Create(Grant("broadgrantgoverned", WellKnownUsers.Public, ActivityPath), Executor);

        failure.Should().BeNull("an executing allowlisted activity is the one writer a broad grant is for");
    }

    /// <summary>
    /// The negative control for <see cref="AGrantByAnExecutingGovernedActivity_Passes"/>: the same
    /// claim and the same grant, with an activity that is only READY. If the verifier were not
    /// consulted, or read nothing and defaulted to true, this would pass too.
    /// </summary>
    [Fact]
    public async Task AGrantClaimingAnActivityThatIsNotExecuting_IsRefused()
    {
        await WriteActivity("Ready");

        var failure = await Create(Grant("broadgrantready", WellKnownUsers.Public, ActivityPath), Executor);

        failure.Should().NotBeNull("an activity that is not executing authorises nothing");
        (failure?.RefusalText()?.MessageKey).Should().Be(BroadGrantGuard.RefusalKey);
    }

    /// <summary>
    /// The finding this pins (Plugins#2601 review): a writer with standing rights creates a node that
    /// merely CLAIMS a governed activity. The activity really is executing — signed for something
    /// else — so a reader that checks only "is the named activity executing" is fooled. The write
    /// boundary refuses it because the writer is not that activity.
    /// </summary>
    [Fact]
    public async Task ANodeClaimingAnActivityItsWriterIsNotExecuting_IsRefused()
    {
        await WriteActivity("Executing", "Governance/Standards/package.provision");

        var failure = await Create(ClaimingNode("governedclaimspoof", "Parties", ActivityPath), System);

        failure.Should().NotBeNull("a governedBy back-reference is written only by the activity it names");
        (failure?.RefusalText()?.MessageKey).Should().Be(BroadGrantGuard.ClaimRefusalKey,
            "every writer here is System, so no validator after the guard can have refused it");
    }

    /// <summary>The executor's own write: context and node name one executing activity.</summary>
    [Fact]
    public async Task ANodeWrittenByTheActivityItClaims_Passes()
    {
        await WriteActivity("Executing", "Governance/Standards/package.provision");

        var failure = await Create(ClaimingNode("governedclaimexecutor", "Reporting", ActivityPath), Executor);

        failure.Should().BeNull("the governance executor writing its own back-reference is the claim made true");
    }

    /// <summary>Negative control: the writer IS the activity, but the activity is not executing.</summary>
    [Fact]
    public async Task ANodeClaimingAnActivityThatIsNotExecuting_IsRefused()
    {
        await WriteActivity("Ready", "Governance/Standards/package.provision");

        var failure = await Create(ClaimingNode("governedclaimready", "Reporting", ActivityPath), Executor);

        (failure?.RefusalText()?.MessageKey).Should().Be(BroadGrantGuard.ClaimRefusalKey,
            "an activity that is not executing authorises nothing");
    }

    /// <summary>
    /// The owner's own bookkeeping rewrites the node with the claim it already carries (the provision
    /// watcher's state stamps): that introduces nothing and must pass, or the check would refuse
    /// every governed request's progress. Changing the claim on the same node is checked again.
    /// </summary>
    [Fact]
    public async Task AnUpsertThatKeepsTheStoredClaim_Passes_AndOneThatChangesIt_IsRefused()
    {
        await WriteActivity("Executing", "Governance/Standards/package.provision");
        (await Create(ClaimingNode("governedclaimkeep", "Reporting", ActivityPath), Executor))
            .Should().BeNull("the executor creates the governed request");

        var kept = await Upsert(ClaimingNode("governedclaimkeep", "Reporting", ActivityPath) with { Name = "running" }, System);
        kept.Success.Should().BeTrue($"keeping the stored claim introduces nothing — {kept.Error}");

        var changed = await Upsert(ClaimingNode("governedclaimkeep", "Reporting", "Governance/Activities/another"), System);
        changed.Success.Should().BeFalse("a changed claim is a new claim, checked like a create");
    }

    /// <summary>
    /// The client-name gate's caller grants (MeshWeaver.Plugins <c>Governance/ClientNameGate</c>):
    /// each standard's executor writes ONE NameCheckCaller grant for ONE service identity, as
    /// System, on the scope the standard fixes. That is a <see cref="BroadGrantKind.SystemForOther"/>
    /// shape, so under Enforce it lands only because the standard is on the default allowlist —
    /// before it was, triage's publication-check grant was refused and every post was held.
    /// </summary>
    [Theory]
    [InlineData("namecheck.caller.grant", "Governance/NameChecks")]
    [InlineData("publicationcheck.caller.grant", "Governance/PublicationChecks")]
    public async Task ACallerGrantByItsExecutingNameGateStandard_Passes(string standard, string scope)
    {
        BroadGrantGuard.DefaultGovernedStandards.Should().Contain(standard);
        await WriteActivity("Executing", $"Governance/Standards/{standard}");

        var failure = await Create(Grant(scope, "svc-name-gate-caller", ActivityPath), Executor);

        failure.Should().BeNull($"{standard} is a governed standard that issues one narrow caller grant");
    }

    /// <summary>
    /// The negative control for <see cref="ACallerGrantByItsExecutingNameGateStandard_Passes"/>: the
    /// same grant, the same executor, an activity that IS executing — but a standard that exists and
    /// was never meant to grant (<c>hosting.roll</c>). If the allowlist were not consulted, or every
    /// executing activity counted, this would pass too.
    /// </summary>
    [Fact]
    public async Task ACallerGrantByAnExecutingNonGrantingStandard_IsRefused()
    {
        BroadGrantGuard.DefaultGovernedStandards.Should().NotContain("hosting.roll");
        await WriteActivity("Executing", "Governance/Standards/hosting.roll");

        var failure = await Create(Grant("Governance/PublicationChecks", "svc-name-gate-caller", ActivityPath), Executor);

        failure.Should().NotBeNull("an executing activity authorises a broad grant only when its standard is allowlisted");
        (failure?.RefusalText()?.MessageKey).Should().Be(BroadGrantGuard.RefusalKey);
    }

    /// <summary>
    /// Systemorph/MeshWeaver#9421, both seats: the Store's gating pass writes one Viewer grant per paid plan
    /// to that plan's group, as System, under no governed activity. On a package root it lands.
    /// </summary>
    [Theory]
    [InlineData("personal")]
    [InlineData("pro")]
    [InlineData("dedicated")]
    [InlineData("enterprise")]
    public async Task ThePlanTierGrantOfTheStore_IsWritten_AtBothSeats(string tier)
    {
        await WriteRoot($"PlanCreate{tier}", BroadGrantGuard.PackageRootNodeType);
        await WriteRoot($"PlanUpsert{tier}", BroadGrantGuard.PackageRootNodeType);

        (await Create(TierGrant($"PlanCreate{tier}", tier), System)).Should().BeNull("a package opens to a paid plan");
        var upsert = await Upsert(TierGrant($"PlanUpsert{tier}", tier), System);
        upsert.Success.Should().BeTrue($"a package opens to a paid plan - {upsert.Error}");
    }

    /// <summary>
    /// The grant that lands on a package is refused on every root that is not one: a person's home, a
    /// Space, a root that does not exist, a root whose type only resembles the package type.
    /// </summary>
    [Theory]
    [InlineData("planhome", "User")]
    [InlineData("PlanSpace", "Space")]
    [InlineData("PlanLookalike", "store/plugin")]
    [InlineData("PlanNoRoot", null)]
    public async Task ThePlanTierGrantOnARootThatIsNoPackage_IsRefused(string root, string? rootType)
    {
        if (rootType is not null)
            await WriteRoot(root, rootType);

        await RefusedAtBothSeats(TierGrant(root, "pro"));
    }

    /// <summary>Every variation of the shape on a real package root stays refused at both seats.</summary>
    [Theory]
    [InlineData("Editor", null, null)]
    [InlineData("Viewer,Commenter", null, null)]
    [InlineData("Viewer", "jdoe", null)]
    [InlineData("Viewer", "Admin/Tiers/free", null)]
    [InlineData("Viewer", "Admin/Tiers/free", "plantier-free")]
    [InlineData("Viewer", "Admin/Tiers/everyone", "plantier-everyone")]
    [InlineData("Viewer", "Admin/Tiers/personal", "plantier-learn")]
    [InlineData("Viewer", "Admin/Tiers/learn", "plantier-learn")]
    [InlineData("Viewer", "Admin/Tiers/pro/extra", null)]
    [InlineData("Viewer", "Admin/Groups/pro", null)]
    [InlineData("Viewer", "Public", null)]
    [InlineData("Viewer", null, "tiergrant")]
    public async Task AnyVariationOnAPackage_IsRefused(string roles, string? subject, string? id)
    {
        await WriteRoot("PlanVariation", BroadGrantGuard.PackageRootNodeType);

        await RefusedAtBothSeats(TierGrant("PlanVariation", "pro", roles.Split(','), subject, id));
    }

    /// <summary>A path inside the package, and the Admin partition even if its root claimed to be a package.</summary>
    [Fact]
    public async Task AnotherScopeThanAPackageRoot_IsRefused()
    {
        await WriteRoot("PlanScope", BroadGrantGuard.PackageRootNodeType);

        await RefusedAtBothSeats(TierGrant("PlanScope/Child", "pro"));
        await RefusedAtBothSeats(TierGrant("Admin", "pro"));
    }

    /// <summary>
    /// Raw content that spells the subject twice. The platform and the permission projection both read
    /// <c>accessObject</c> exactly, so the guard judges the subject that is granted: everybody there is
    /// refused, and everybody under the other spelling is a subject nobody reads.
    /// </summary>
    [Fact]
    public async Task ContentNamingTwoSubjects_IsJudgedByTheOneThatIsGranted()
    {
        await WriteRoot("PlanTwoSubjects", BroadGrantGuard.PackageRootNodeType);

        await RefusedAtBothSeats(TwoSubjects(granted: WellKnownUsers.Public, ignored: "Admin/Tiers/pro"));

        var harmless = TwoSubjects(granted: "Admin/Tiers/pro", ignored: WellKnownUsers.Public);
        (await Create(harmless, System)).Should().BeNull("the granted subject is the plan's group");
        var stored = await Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>()
            .Read(harmless.Path, Mesh.JsonSerializerOptions).Should().Emit();
        (stored.ContentAs<AccessAssignment>(Mesh.JsonSerializerOptions)?.AccessObject).Should().Be("Admin/Tiers/pro");

        static MeshNode TwoSubjects(string granted, string ignored) => TierGrant("PlanTwoSubjects", "pro") with
        {
            Content = new JsonObject
            {
                ["$type"] = "AccessAssignment",
                ["AccessObject"] = ignored,
                ["accessObject"] = granted,
                ["roles"] = new JsonArray(new JsonObject { ["$type"] = "RoleAssignment", ["role"] = "Viewer" }),
            },
        };
    }

    /// <summary>
    /// 🚨 What the exemption does NOT stop, pinned so nobody reads it as more than it is: the writer is not
    /// identified. Any code running as System, on any package root, gets the same answer as the Store.
    /// Nothing about the package's price, plan or audience is consulted.
    /// </summary>
    [Fact]
    public async Task AnySystemWriter_OnAnyPackage_Passes_WhateverThePackageDeclares()
    {
        await WriteRoot("PlanNotSoldByPlan", BroadGrantGuard.PackageRootNodeType,
            new JsonObject { ["tier"] = "enterprise", ["price"] = 900 });

        (await Create(TierGrant("PlanNotSoldByPlan", "personal"), System)).Should().BeNull(
            "core cannot read the Store's plan rule, so this residual is part of the decision on #9421");
    }

    private async Task RefusedAtBothSeats(MeshNode grant)
    {
        var failure = await Create(grant, System);
        failure.Should().NotBeNull($"{grant.Path} is not the Store's plan-tier grant");
        (failure?.RefusalText()?.MessageKey).Should().Be(BroadGrantGuard.RefusalKey);
        (await Upsert(grant, System)).Success.Should().BeFalse($"{grant.Path} is not the Store's plan-tier grant");
    }

    private Task WriteRoot(string root, string nodeType, JsonObject? content = null) =>
        Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>().Write(
                new MeshNode(root) { Name = root, NodeType = nodeType, State = MeshNodeState.Active, Content = content },
                Mesh.JsonSerializerOptions)
            .Should().Emit();

    /// <summary>A user's own acquisition stamps OnBehalfOf: Enforce must not refuse every System grant.</summary>
    [Fact]
    public async Task ASystemGrantOnBehalfOfItsOwnSubject_Passes()
    {
        var failure = await Create(Grant("broadgrantownacquisition", "jdoe"), System with { OnBehalfOf = "jdoe" });

        failure.Should().BeNull("a subscription, coupon or purchase grants the one user acquiring access");
    }
}

/// <summary>The guard in its default mode, <see cref="BroadGrantMode.LogOnly"/>: it observes and refuses nothing.</summary>
public class BroadGrantGuardLogOnlyAtTheWriteBoundaryTest(ITestOutputHelper output)
    : BroadGrantGuardAtTheWriteBoundaryTestBase(output)
{
    /// <summary>
    /// The same write <see cref="BroadGrantGuardEnforcedAtTheWriteBoundaryTest.AnUngovernedGrantToEveryone_IsRefused_WithTheGuardsKeyedRefusal"/>
    /// refuses. With no mode configured the host is in LogOnly, so the write lands.
    /// </summary>
    [Fact]
    public async Task AnUngovernedGrantToEveryone_IsWritten()
    {
        BroadGrantGuard.Mode(Mesh.ServiceProvider.GetService<IConfiguration>())
            .Should().Be(BroadGrantMode.LogOnly, "the test host configures no mode, so the default applies");

        var failure = await Create(Grant("broadgrantlogonly", WellKnownUsers.Public), System);

        failure.Should().BeNull("LogOnly logs WOULD REFUSE and refuses nothing");
    }

    /// <summary>The claim check follows the same mode: in LogOnly a spoofed claim is logged, not refused.</summary>
    [Fact]
    public async Task ANodeClaimingAnActivityItsWriterIsNotExecuting_IsWritten()
    {
        await WriteActivity("Executing", "Governance/Standards/package.provision");

        var failure = await Create(ClaimingNode("governedclaimlogonly", "Parties", ActivityPath), System);

        failure.Should().BeNull("LogOnly logs WOULD REFUSE GovernedClaim and refuses nothing");
    }
}
