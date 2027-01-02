using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json.Nodes;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Pins the BROAD-GRANT GUARD's shapes (<see cref="BroadGrantGuard"/>): a grant to everybody, a
/// grant the platform writes for somebody else, and a partition access policy are written only by
/// an executing governed activity. The incident: 2026-09-29, a new free plugin granted to 72 users
/// in three minutes by a System sweep writing "for no one in particular".
/// </summary>
public class BroadGrantGuardTest
{
    private static readonly AccessContext System = new() { ObjectId = WellKnownUsers.System };
    private static readonly AccessContext Person = new() { ObjectId = "rbuergi" };

    private static (MeshNode Node, AccessAssignment Assignment) Grant(
        string subject, bool denied = false, string scope = "Parties", string role = "Viewer")
    {
        var assignment = new AccessAssignment
        {
            AccessObject = subject,
            Roles = [new RoleAssignment { Role = role, Denied = denied }],
        };
        var node = new MeshNode($"{subject}_Access", $"{scope}/_Access")
        {
            NodeType = AccessAssignmentGuard.AccessAssignmentNodeType,
            MainNode = scope,
            Content = assignment,
        };
        return (node, assignment);
    }

    // ── the three shapes ───────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Public")]
    [InlineData("Anonymous")]
    public void AGrantToEverybody_IsBroad_WhoeverWritesIt(string subject)
    {
        var (node, assignment) = Grant(subject);
        (BroadGrantGuard.Evaluate(node, assignment, Person)?.Kind).Should().Be(BroadGrantKind.PublicSubject);
        (BroadGrantGuard.Evaluate(node, assignment, System)?.Kind).Should().Be(BroadGrantKind.PublicSubject);
    }

    /// <summary>A Denied assignment only removes access — the Store's gating — and always passes.</summary>
    [Fact]
    public void ADenyForEverybody_IsNotBroad()
    {
        var (node, assignment) = Grant("Public", denied: true);
        BroadGrantGuard.Evaluate(node, assignment, System).Should().BeNull();
    }

    /// <summary>The 72-users shape: System writing a grant for a user it is not acting for.</summary>
    [Fact]
    public void ASystemGrantForNoOneInParticular_IsBroad()
    {
        var (node, assignment) = Grant("jdoe");
        var finding = BroadGrantGuard.Evaluate(node, assignment, System);
        finding.Should().Be(new BroadGrantFinding(
            BroadGrantKind.SystemForOther, node.Path, "jdoe", WellKnownUsers.System));
    }

    // ── the plan-tier shape (Systemorph/MeshWeaver#9421) ───────────────────────────────────

    /// <summary>
    /// The Store's plan-tier grant is recognised, and is STILL a finding: the pure predicate never lets it
    /// through. Only the write boundary does, after reading that the root is a package.
    /// </summary>
    [Theory]
    [InlineData("personal")]
    [InlineData("pro")]
    [InlineData("dedicated")]
    [InlineData("enterprise")]
    public void ThePlanTierGrantOfTheStore_IsRecognised_AndStillAFinding(string tier)
    {
        var (node, assignment) = PlanTierGrant(tier);
        BroadGrantGuard.PlanTierGrantScope(node, assignment).Should().Be("SocialMedia");
        (BroadGrantGuard.Evaluate(node, assignment, System)?.Kind).Should().Be(BroadGrantKind.SystemForOther);
    }

    /// <summary>Exactly ONE role entry, a granted built-in Viewer, spelled as the platform spells it.</summary>
    [Theory]
    [InlineData("Editor")]
    [InlineData("Commenter")]
    [InlineData("Admin")]
    [InlineData("viewer")]
    [InlineData("Viewer ")]
    [InlineData("SocialMedia/Viewer")]
    [InlineData("Viewer", "Commenter")]
    [InlineData("Viewer", "Viewer")]
    [InlineData("Viewer", "")]
    public void AnyOtherRoleList_IsNotThePlanTierShape(params string[] roles) =>
        NotThePlanTierShape(PlanTierGrant("pro", roles: roles));

    /// <summary>A denied entry beside the Viewer, or a denied Viewer alone, is not what the Store writes.</summary>
    [Fact]
    public void ADenyEntry_IsNotThePlanTierShape()
    {
        var (node, assignment) = PlanTierGrant("pro");
        NotThePlanTierShape((node, assignment with
        {
            Roles = [new RoleAssignment { Role = "Viewer" }, new RoleAssignment { Role = "Editor", Denied = true }],
        }));
        BroadGrantGuard.PlanTierGrantScope(node, assignment with
        {
            Roles = [new RoleAssignment { Role = "Viewer", Denied = true }],
        }).Should().BeNull();
    }

    /// <summary>The subject is the group of the tier the id names: no person, no other group, no variant spelling.</summary>
    [Theory]
    [InlineData("jdoe")]
    [InlineData("Admin/Tiers/enterprise")]
    [InlineData("Admin/Tiers/pro/extra")]
    [InlineData("Admin/Tiers/pro/")]
    [InlineData(" Admin/Tiers/pro")]
    [InlineData("Admin/Tiers/")]
    [InlineData("Admin/Tiers")]
    [InlineData("Admin/Tiers/Pro")]
    [InlineData("admin/tiers/pro")]
    [InlineData("Admin/Groups/pro")]
    [InlineData("SocialMedia/Tiers/pro")]
    public void AnotherSubject_IsNotThePlanTierShape(string subject) =>
        NotThePlanTierShape(PlanTierGrant("pro", subject: subject));

    /// <summary>
    /// Only the paid plans the Store writes a grant for (<c>PlanGroups.Tiers</c> less <c>free</c>). Every
    /// signed-in viewer holds the free plan, so it is no paid entitlement; the self-hosting tiers are never a
    /// group; <c>learn</c> is retired, and <c>PlanTiers.Canonical</c> maps it to <c>personal</c> before the Store
    /// builds a grant, so <c>plantier-learn</c> is never written; and a group somebody adds under
    /// <c>Admin/Tiers</c> is not a plan the platform knows.
    /// </summary>
    [Theory]
    [InlineData("free")]
    [InlineData("learn")]
    [InlineData("selfhosting-mini")]
    [InlineData("everyone")]
    [InlineData("selfhosting")]
    [InlineData("PRO")]
    [InlineData("")]
    public void AnUnlistedTier_IsNotThePlanTierShape(string tier) =>
        NotThePlanTierShape(PlanTierGrant(tier));

    /// <summary>
    /// A retired id beside its canonical group (<c>plantier-learn</c> granting <c>Admin/Tiers/personal</c>) is no
    /// grant the Store writes: <c>PlanGroups.TierGrantId</c> and <c>Subscriptions.TierPath</c> both pass the tier
    /// through <c>PlanTiers.Canonical</c>, so the id and the subject name the same canonical tier. A pair that
    /// differs stays a finding.
    /// </summary>
    [Fact]
    public void ARetiredIdBesideItsCanonicalGroup_IsNotThePlanTierShape() =>
        NotThePlanTierShape(PlanTierGrant("personal", id: "plantier-learn"));

    [Theory]
    [InlineData("tiergrant")]
    [InlineData("plantier-")]
    [InlineData("Plantier-pro")]
    [InlineData("plantier-pro_Access")]
    [InlineData("plantier-pro/more")]
    public void AnotherId_IsNotThePlanTierShape(string id) =>
        NotThePlanTierShape(PlanTierGrant("pro", id: id));

    /// <summary>
    /// One partition root and nothing else: not a path inside a partition, not the Admin partition, not a
    /// second <c>_Access</c> below the first (whose grant takes effect at the FIRST one's scope).
    /// </summary>
    [Theory]
    [InlineData("SocialMedia/Deep/_Access", "SocialMedia/Deep")]
    [InlineData("Admin/_Access", "Admin")]
    [InlineData("admin/_Access", "admin")]
    [InlineData("Admin/_Access/x/_Access", "Admin")]
    [InlineData("SocialMedia/_access", "SocialMedia")]
    public void AnotherScope_IsNotThePlanTierShape(string container, string scope)
    {
        var (node, assignment) = PlanTierGrant("pro");
        NotThePlanTierShape((new MeshNode(node.Id, container)
        {
            NodeType = node.NodeType, MainNode = scope, Content = assignment,
        }, assignment));
    }

    [Theory]
    [InlineData("Public")]
    [InlineData("Anonymous")]
    public void AGrantToEveryoneAtAPlanTierId_IsStillAPublicGrant(string subject)
    {
        var (node, assignment) = PlanTierGrant("pro", subject: subject);
        BroadGrantGuard.PlanTierGrantScope(node, assignment).Should().BeNull();
        (BroadGrantGuard.Evaluate(node, assignment, System)?.Kind).Should().Be(BroadGrantKind.PublicSubject);
    }

    private static void NotThePlanTierShape((MeshNode Node, AccessAssignment Assignment) grant)
    {
        BroadGrantGuard.PlanTierGrantScope(grant.Node, grant.Assignment).Should().BeNull();
        (BroadGrantGuard.Evaluate(grant.Node, grant.Assignment, System)?.Kind).Should().Be(BroadGrantKind.SystemForOther);
    }

    private static (MeshNode Node, AccessAssignment Assignment) PlanTierGrant(
        string tier, string[]? roles = null, string? subject = null, string? id = null)
    {
        var assignment = new AccessAssignment
        {
            AccessObject = subject ?? $"Admin/Tiers/{tier}",
            Roles = [.. (roles ?? new[] { "Viewer" }).Select(r => new RoleAssignment { Role = r })],
        };
        var node = new MeshNode(id ?? $"plantier-{tier}", "SocialMedia/_Access")
        {
            NodeType = AccessAssignmentGuard.AccessAssignmentNodeType,
            MainNode = "SocialMedia",
            Content = assignment,
        };
        return (node, assignment);
    }

    /// <summary>A user's own acquisition (subscription, coupon, purchase) stamps OnBehalfOf and passes.</summary>
    [Fact]
    public void ASystemGrantOnBehalfOfItsOwnSubject_Passes()
    {
        var (node, assignment) = Grant("jdoe");
        BroadGrantGuard.Evaluate(node, assignment, System with { OnBehalfOf = "jdoe" }).Should().BeNull();
    }

    [Fact]
    public void ASystemGrantOnBehalfOfSomebodyElse_IsBroad()
    {
        var (node, assignment) = Grant("jdoe");
        (BroadGrantGuard.Evaluate(node, assignment, System with { OnBehalfOf = "someone" })?.Kind)
            .Should().Be(BroadGrantKind.SystemForOther);
    }

    /// <summary>A person sharing their space with a colleague is an ordinary write, not a broad one.</summary>
    [Fact]
    public void APersonGrantingOneColleague_IsNotBroad()
    {
        var (node, assignment) = Grant("colleague", role: "Editor", scope: "rbuergi/Project");
        BroadGrantGuard.Evaluate(node, assignment, Person).Should().BeNull();
    }

    [Fact]
    public void ThePlatformsOwnGrant_IsNotBroad()
    {
        var (node, assignment) = Grant(WellKnownUsers.System, role: "Admin");
        BroadGrantGuard.Evaluate(node, assignment, System).Should().BeNull();
    }

    [Fact]
    public void APartitionAccessPolicy_IsBroad_WhoeverWritesIt()
    {
        var policy = new MeshNode("_Policy", "Parties") { NodeType = BroadGrantGuard.AccessPolicyNodeType };
        (BroadGrantGuard.Evaluate(policy, null, Person)?.Kind).Should().Be(BroadGrantKind.AccessPolicy);
    }

    [Fact]
    public void AnOrdinaryNode_IsNotEvaluated()
    {
        var doc = new MeshNode("Doc", "rbuergi") { NodeType = "Markdown" };
        BroadGrantGuard.Evaluate(doc, null, System).Should().BeNull();
    }

    // ── the one way through: a governed activity ───────────────────────────────────────────

    /// <summary>Both the context and the node must name the same activity; either alone is no claim.</summary>
    [Fact]
    public void AClaimNeedsTheContextAndTheNodeToAgree()
    {
        const string activity = "Governance/Activities/grant-public-guide";
        var node = new MeshNode("Public_Access", "Parties/_Access")
        {
            NodeType = AccessAssignmentGuard.AccessAssignmentNodeType,
            MainNode = "Parties",
            Content = new JsonObject { ["accessObject"] = "Public", ["governedBy"] = activity },
        };

        BroadGrantGuard.ClaimedActivity(node, System with { GovernedBy = activity }, null).Should().Be(activity);
        BroadGrantGuard.ClaimedActivity(node, System, null).Should().BeNull();
        BroadGrantGuard.ClaimedActivity(node, System with { GovernedBy = "Governance/Activities/other" }, null).Should().BeNull();

        var unmarked = node with { Content = new JsonObject { ["accessObject"] = "Public" } };
        BroadGrantGuard.ClaimedActivity(unmarked, System with { GovernedBy = activity }, null).Should().BeNull();
    }

    /// <summary>The claim survives a typed hop: the executor's back-reference is a real field on the grant.</summary>
    [Fact]
    public void ATypedGrantCarriesItsClaim()
    {
        const string activity = "Governance/Activities/grant-public-guide";
        var (node, assignment) = Grant("Public");
        var typed = node with { Content = assignment with { GovernedBy = activity } };
        BroadGrantGuard.ClaimedActivity(typed, System with { GovernedBy = activity }, null).Should().Be(activity);
    }

    public static IEnumerable<object[]> ActivityStates() =>
    [
        ["Executing", "Governance/Standards/access.grant-broad", true],
        [4, "access.grant-broad", true],
        ["Ready", "access.grant-broad", false],
        ["Done", "access.grant-broad", false],
        ["Executing", "release.cut", false],
        // Public links (#4306): the three link standards may write their governed grants…
        ["Executing", "Governance/Standards/link.publish", true],
        ["Executing", "link.revoke", true],
        ["Executing", "group.org-create", true],
        // A group scoped to one path may write its one grant and its manager's…
        ["Executing", "Governance/Standards/group.scoped-create", true],
        ["Ready", "group.scoped-create", false],
        ["Executing", "group.scoped-create-anything", false],
        // …only while executing, and a look-alike id is not on the list.
        ["Ready", "link.publish", false],
        ["Executing", "link.publish-anything", false],
        // package.provision-set (policy package-set-one-signature-round): one signed activity writes the request for a set.
        ["Executing", "Governance/Standards/package.provision-set", true],
        ["Ready", "package.provision-set", false],
        ["Executing", "package.provision-sets", false],
    ];

    [Theory]
    [MemberData(nameof(ActivityStates))]
    public void OnlyAnExecutingAllowlistedActivity_Counts(object state, string standard, bool expected)
    {
        var content = new JsonObject
        {
            ["state"] = state is int n ? JsonValue.Create(n) : JsonValue.Create((string)state),
            ["standard"] = standard,
        };
        var activity = new MeshNode("grant", "Governance/Activities") { Content = content };
        MeshExtensions.GovernedActivityExecuting(activity, BroadGrantGuard.DefaultGovernedStandards, null)
            .Should().Be(expected);
    }

    // ── a governed activity's facts: what a LATER reader decides on ───────────────────────

    /// <summary>
    /// The provision watcher runs AFTER the executor's create, by which time the activity may be
    /// Done. "Has started" is monotone, so a governed request is not refused for having been seen
    /// late (Plugins#2601 review); "is executing" flips under it.
    /// </summary>
    [Theory]
    [InlineData("Executing", true, true)]
    [InlineData("Done", true, false)]
    [InlineData("Failed", true, false)]
    [InlineData("Ready", false, false)]
    [InlineData("Gating", false, false)]
    [InlineData("Proposed", false, false)]
    [InlineData("Rejected", false, false)]
    public void HasStarted_IsMonotone_IsExecuting_IsNot(string state, bool started, bool executing)
    {
        var facts = GovernedActivityFacts.Read(Activity(new JsonObject
        {
            ["standard"] = "Governance/Standards/package.provision",
            ["state"] = state,
        }), null);

        (facts?.HasStarted).Should().Be(started);
        (facts?.IsExecuting).Should().Be(executing);
    }

    [Theory]
    [InlineData(4, "Executing")]
    [InlineData(5, "Done")]
    [InlineData(6, "Failed")]
    [InlineData(3, "3")]
    public void ANumericState_IsNamed(int number, string name)
    {
        var facts = GovernedActivityFacts.Read(Activity(new JsonObject
        {
            ["standard"] = "package.remove",
            ["state"] = number,
        }), null);

        (facts?.State).Should().Be(name);
    }

    [Fact]
    public void TheSignedInputsAndTheStandardId_AreRead()
    {
        var facts = GovernedActivityFacts.Read(Activity(new JsonObject
        {
            ["standard"] = "Governance/Standards/package.provision",
            ["state"] = "Done",
            ["inputs"] = new JsonObject { ["package"] = " Reporting ", ["blank"] = "  " },
        }), null);

        (facts?.StandardId).Should().Be("package.provision");
        (facts?.Input("package")).Should().Be("Reporting");
        (facts?.Input("blank")).Should().BeNull();
        (facts?.Input("absent")).Should().BeNull();
    }

    [Fact]
    public void AnActivityWithoutAStandard_HasNoFacts()
    {
        GovernedActivityFacts.Read(Activity(new JsonObject { ["state"] = "Executing" }), null).Should().BeNull();
        GovernedActivityFacts.Read(null, null).Should().BeNull();
    }

    // ── a claim introduced, or only kept ──────────────────────────────────────────────────

    [Fact]
    public void AClaimIsIntroducedWhenNewOrChanged_NotWhenKept()
    {
        static MeshNode Claiming(string? claim) => new("Reporting", "Admin/Provision")
        {
            Content = claim is null ? new JsonObject() : new JsonObject { ["governedBy"] = claim },
        };

        BroadGrantGuard.IntroducedClaim(Claiming("A"), null, null).Should().Be("A");
        BroadGrantGuard.IntroducedClaim(Claiming("A"), Claiming(null), null).Should().Be("A");
        BroadGrantGuard.IntroducedClaim(Claiming("B"), Claiming("A"), null).Should().Be("B");
        BroadGrantGuard.IntroducedClaim(Claiming("A"), Claiming("A"), null).Should().BeNull();
        BroadGrantGuard.IntroducedClaim(Claiming(null), Claiming("A"), null).Should().BeNull();
    }

    [Fact]
    public void OnlyTheActivityItself_IsTheClaimedWriter()
    {
        BroadGrantGuard.WriterIsClaimedActivity("Governance/Activities/a", System).Should().BeFalse();
        BroadGrantGuard.WriterIsClaimedActivity("Governance/Activities/a", Person).Should().BeFalse();
        BroadGrantGuard.WriterIsClaimedActivity("Governance/Activities/a", System with { GovernedBy = "Governance/Activities/b" })
            .Should().BeFalse();
        BroadGrantGuard.WriterIsClaimedActivity("Governance/Activities/a", System with { GovernedBy = "Governance/Activities/a" })
            .Should().BeTrue();
    }

    private static MeshNode Activity(JsonObject content) =>
        new("act", "Governance/Activities") { Content = content };

    // ── settings ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheModeDefaultsToLogOnly()
    {
        BroadGrantGuard.Mode(null).Should().Be(BroadGrantMode.LogOnly);
        BroadGrantGuard.Mode(Config((BroadGrantGuard.ModeKey, "nonsense"))).Should().Be(BroadGrantMode.LogOnly);
        BroadGrantGuard.Mode(Config((BroadGrantGuard.ModeKey, "Enforce"))).Should().Be(BroadGrantMode.Enforce);
    }

    [Fact]
    public void TheAllowlistCanBeReplacedByConfiguration()
    {
        BroadGrantGuard.GovernedStandards(null).Should().Contain("access.grant-broad");
        var configured = BroadGrantGuard.GovernedStandards(Config((BroadGrantGuard.StandardsKey + ":0", "only.this")));
        configured.Count.Should().Be(1);
        configured.Should().Contain("only.this");
    }

    private static IConfiguration Config(params (string Key, string Value)[] pairs) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)))
            .Build();
}
