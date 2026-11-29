using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Security;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🔑 <b><c>hub.HoldsRole(path, roleId)</c> answers from the SAME role fold the permissions come
/// from</b> (Doc/Architecture/RoleChecks). A business step gated on a role — "only an Underwriter may
/// bind" — asks this, never a second evaluator, so a grant, an ancestor grant, an inheritance break,
/// a group membership and a deny mean for a role exactly what they mean for a permission. Positive
/// and negative cases, and the live flip both ways.
/// </summary>
public class HoldsRoleTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string RoleId = "Underwriter";
    private const string LocalRoleId = "DeskOnly";
    private const string CedentA = "rolecedenta";
    private const string DealA = "rolecedenta/deal1";
    private const string DeepA = "rolecedenta/deal1/layer";
    private const string CedentB = "rolecedentb";
    private const string DealB = "rolecedentb/deal9";

    private const string Direct = "uw-direct";        // granted on the deal itself
    private const string Ancestor = "uw-ancestor";    // granted on the cedent (inheritable)
    private const string OnB = "uw-cedent-b";         // granted on the OTHER cedent
    private const string Denied = "uw-denied";        // granted on the cedent, denied on the deal
    private const string ViaGroup = "uw-group-member";
    private const string GroupId = "underwriters";
    private const string Nobody = "uw-none";
    private const string Local = "uw-local";          // non-inheritable role granted on the cedent
    private const string Undeclared = "uw-undeclared"; // granted a role id no Role node declares
    private const string AccessAdmin = "cedent-a-admin"; // manages access on cedent A (Admin there), nothing on B

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => Bootstrap.Bootstrap(builder)
            .AddRowLevelSecurity()
            .AddGraph()
            .AddSpaceType()
            .ConfigureHub(c => c
                .WithQuiesceTimeout(TestQuiesceTimeout)
                .WithRequestTimeout(TimeSpan.FromSeconds(60)));

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();
    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private async Task Seed(CancellationToken ct)
    {
        foreach (var scope in new[] { CedentA, CedentB })
            await MeshService.CreateNode(new MeshNode(scope)
            {
                Name = scope, NodeType = SpaceNodeType.NodeType,
                State = MeshNodeState.Active, Content = new Space(),
            }).Should().Within(TestTimeouts.CrossSilo).Emit("the creator may create a Space", ct);

        using (Access.ImpersonateAsSystem())
        {
            // Declared roles — content, never derived (policy declared-not-derived).
            await MeshService.CreateNode(new MeshNode(RoleId, "Role")
            {
                Name = "Underwriter", NodeType = RoleNodeType.NodeType, State = MeshNodeState.Active,
                Content = new Role { Id = RoleId, DisplayName = "Underwriter", Permissions = Permission.Read },
            }).Should().Within(TestTimeouts.CrossSilo).Emit("the Underwriter role is declared", ct);
            await MeshService.CreateNode(new MeshNode(LocalRoleId, "Role")
            {
                Name = "Desk only", NodeType = RoleNodeType.NodeType, State = MeshNodeState.Active,
                Content = new Role { Id = LocalRoleId, Permissions = Permission.Read, IsInheritable = false },
            }).Should().Within(TestTimeouts.CrossSilo).Emit("a non-inheritable role is declared", ct);

            await Create(AssignmentNodeFactory.UserRole(Direct, RoleId, DealA), ct);
            await Create(AssignmentNodeFactory.UserRole(Ancestor, RoleId, CedentA), ct);
            await Create(AssignmentNodeFactory.UserRole(OnB, RoleId, CedentB), ct);
            await Create(AssignmentNodeFactory.UserRole(Denied, RoleId, CedentA), ct);
            await Create(AssignmentNodeFactory.UserRole(Denied, RoleId, DealA, denied: true), ct);
            await Create(AssignmentNodeFactory.UserRole(Local, LocalRoleId, CedentA), ct);
            await Create(AssignmentNodeFactory.UserRole(Undeclared, "NoSuchRole", CedentA), ct);
            await Create(AssignmentNodeFactory.UserRole(AccessAdmin, "Admin", CedentA), ct);

            await Create(AssignmentNodeFactory.UserRole(GroupId, RoleId, CedentA,
                accessObject: $"{CedentA}/{GroupId}"), ct);
            await Create(new MeshNode(GroupId, CedentA)
            {
                Name = GroupId, NodeType = "Group", MainNode = CedentA,
                Content = new AccessObject { Description = "underwriters" },
            }, ct);
            await Create(new MeshNode($"{ViaGroup}_Membership", $"{CedentA}/{GroupId}")
            {
                Name = ViaGroup, NodeType = "GroupMembership", MainNode = CedentA,
                Content = new GroupMembership
                {
                    Member = ViaGroup, DisplayName = ViaGroup,
                    Groups = [new MembershipEntry { Group = $"{CedentA}/{GroupId}" }],
                },
            }, ct);
        }
    }

    private Task<MeshNode> Create(MeshNode node, CancellationToken ct)
        => MeshService.CreateNode(node).Should().Within(TestTimeouts.CrossSilo).Emit($"seed {node.Path}", ct);

    private async Task<bool> Holds(string path, string user, string role = RoleId)
        => await Mesh.HoldsRole(path, user, role).Should().Within(TestTimeouts.CrossSilo).Emit($"HoldsRole({path}, {user}, {role})", TestContext.Current.CancellationToken);

    private Task<bool> Reaches(string path, string user, bool held, CancellationToken ct)
        => Mesh.HoldsRole(path, user, RoleId)
            .Where(h => h == held)
            .Should().Within(TestTimeouts.Convergence)
            .Emit($"HoldsRole({path}, {user}) must reach {held}", ct);

    [Fact(Timeout = 180_000)]
    public async Task AGrantOnTheNodesOwnScope_IsHeld()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(DealA, Direct)).Should().BeTrue("the role is granted on this very node");
        (await Holds(DeepA, Direct)).Should().BeTrue("and inherited below it");
        (await Holds(CedentA, Direct)).Should().BeFalse("a grant on the deal confers nothing on its parent");
    }

    [Fact(Timeout = 180_000)]
    public async Task AnInheritableGrantOnAnAncestor_IsHeldBelow()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(CedentA, Ancestor)).Should().BeTrue();
        (await Holds(DealA, Ancestor)).Should().BeTrue("an inheritable role granted on the cedent reaches its deals");
        (await Holds(DeepA, Ancestor)).Should().BeTrue();
    }

    [Fact(Timeout = 180_000)]
    public async Task AGrantOnAnotherPartition_IsNotHeld()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(DealB, OnB)).Should().BeTrue("the control: the role is held on its own cedent");
        (await Holds(DealA, OnB)).Should().BeFalse("an Underwriter on cedent B holds nothing on cedent A");
        (await Holds(DealA, Nobody)).Should().BeFalse("a viewer with no grant holds no role");
    }

    [Fact(Timeout = 180_000)]
    public async Task ADenyBelowAGrant_Wins()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(CedentA, Denied)).Should().BeTrue("the control: granted on the cedent");
        (await Holds(DealA, Denied)).Should().BeFalse("Denied on the deal removes the inherited role");
        (await Holds(DeepA, Denied)).Should().BeFalse("and everything below the deny");
    }

    [Fact(Timeout = 180_000)]
    public async Task AGroupGrant_IsHeldByItsMembers()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(DealA, ViaGroup)).Should().BeTrue("the role is granted to a group the viewer belongs to");
        (await Holds(DealB, ViaGroup)).Should().BeFalse("but only where the group's grant reaches");
    }

    [Fact(Timeout = 180_000)]
    public async Task ANonInheritableRole_IsHeldOnlyWhereAssigned_AndAnUndeclaredRoleNever()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(CedentA, Local, LocalRoleId)).Should().BeTrue("assigned on this scope");
        (await Holds(DealA, Local, LocalRoleId)).Should().BeFalse("isInheritable:false stops where it was assigned");
        (await Holds(CedentA, Undeclared, "NoSuchRole")).Should().BeFalse(
            "a role id no Role node declares confers nothing — the same rule as the permission fold");
    }

    [Fact(Timeout = 180_000)]
    public async Task GrantingAndRevoking_FlipsTheLiveStream()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        const string late = "uw-late";
        var held = new List<bool>();
        using var subscription = Mesh.HoldsRole(DealA, late, RoleId).Subscribe(held.Add);
        await Reaches(DealA, late, held: false, ct);

        MeshNode grant;
        using (Access.ImpersonateAsSystem())
            grant = await Create(AssignmentNodeFactory.UserRole(late, RoleId, CedentA), ct);
        await Reaches(DealA, late, held: true, ct);

        await Access.RunAsSystem(() => MeshService.DeleteNode(grant.Path))
            .Should().Within(TestTimeouts.CrossSilo).Emit("the grant is revoked", ct);
        await Reaches(DealA, late, held: false, ct);

        held.Should().ContainInOrder([false, true, false],
            "ONE subscription saw the role appear and disappear without being re-subscribed");
    }

    [Fact(Timeout = 180_000)]
    public async Task TheCurrentViewerOverload_AnswersForTheDevLoginPersona()
    {
        await Seed(TestContext.Current.CancellationToken);
        TestUsers.DevLogin(Mesh, new AccessContext { ObjectId = Ancestor, Name = "Underwriter persona" });
        (await Mesh.HoldsRole(DealA, RoleId).Should().Within(TestTimeouts.CrossSilo).Emit("the persona's verdict on cedent A", TestContext.Current.CancellationToken))
            .Should().BeTrue("the persona holds the role on cedent A");
        (await Mesh.HoldsAnyRole(DealB, [RoleId, LocalRoleId]).Should().Within(TestTimeouts.CrossSilo).Emit("the persona's verdict on cedent B", TestContext.Current.CancellationToken))
            .Should().BeFalse("and none of them on cedent B");

        TestUsers.DevLogin(Mesh, new AccessContext { ObjectId = Nobody, Name = "No-role persona" });
        (await Mesh.HoldsRole(DealA, RoleId).Should().Within(TestTimeouts.CrossSilo).Emit("the persona's verdict on cedent A", TestContext.Current.CancellationToken))
            .Should().BeFalse("a persona with no grant holds no role");
    }

    // ── the lookups: who holds a role, and which roles a user holds where ─────────────────────────────────────

    private Task<RoleHoldersView> HoldersAt(string scope, string viewer, Func<RoleHoldersView, bool> until, CancellationToken ct)
        => Mesh.GetRoleHolders(scope, viewer, RoleId).Where(until)
            .Should().Within(TestTimeouts.Convergence).Emit($"the holders of {RoleId} on {scope} as {viewer}", ct);

    [Fact(Timeout = 180_000)]
    public async Task TheHoldersLookup_ListsTheGranted_ShowsTheDenied_AndOmitsTheRevoked()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        var view = await HoldersAt(DealA, AccessAdmin, v => v.Visible && v.Rows.Any(r => r.Subject == ViaGroup), ct);
        foreach (var r in view.Rows) Output.WriteLine($"{r.Subject} {r.Role} on '{r.AssignedOn}' {r.How} denied={r.Denied} holds={r.Holds}");

        view.Rows.Should().Contain(r => r.Subject == Direct && r.How == "Direct" && r.Holds, "granted on the deal itself");
        view.Rows.Should().Contain(r => r.Subject == Ancestor && r.How == "Inherited" && r.AssignedOn == CedentA && r.Holds,
            "granted on the cedent, inherited here");
        view.Rows.Should().Contain(r => r.Subject == ViaGroup && r.Via == $"{CedentA}/{GroupId}" && r.Holds, "a member, through the group");
        view.Rows.Should().Contain(r => r.Subject == $"{CedentA}/{GroupId}" && r.Via == null, "and the group itself");
        view.Rows.Should().Contain(r => r.Subject == Denied && r.Denied && r.AssignedOn == DealA, "a denial is shown AS a denial");
        view.Rows.Where(r => r.Subject == Denied).Should().OnlyContain(r => !r.Holds, "and the denied subject holds nothing here");
        view.Rows.Should().NotContain(r => r.Subject == OnB, "an Underwriter on cedent B is not a holder on cedent A");

        await Access.RunAsSystem(() => MeshService.DeleteNode($"{CedentA}/_Access/{Ancestor}_Access"))
            .Should().Within(TestTimeouts.CrossSilo).Emit("the grant is revoked", ct);
        await HoldersAt(DealA, AccessAdmin, v => v.Visible && v.Rows.All(r => r.Subject != Ancestor), ct);
    }

    [Fact(Timeout = 180_000)]
    public async Task AViewerWhoMayNotManageAccess_SeesNoMembership()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        foreach (var viewer in new[] { Nobody, Direct, OnB })
        {
            var view = await HoldersAt(DealA, viewer, _ => true, ct);
            view.Visible.Should().BeFalse($"{viewer} may not manage access on cedent A");
            view.Rows.Should().BeEmpty($"so {viewer} learns nothing about who holds roles there");
        }
        (await HoldersAt(DealB, AccessAdmin, _ => true, ct)).Visible.Should().BeFalse("cedent A's admin manages nothing on B");

        var others = await Mesh.GetRolesOf(Ancestor, Nobody).Should().Within(TestTimeouts.Convergence).Emit("another user's roles as a viewer who manages nothing", ct);
        others.Should().BeEmpty("another user's roles are hidden from a viewer who manages nothing");
        var everywhere = await Mesh.GetHoldersOfRole(RoleId, AccessAdmin)
            .Where(rows => rows.Any(r => r.Subject == Ancestor)).Should().Within(TestTimeouts.Convergence).Emit("holders of the role", ct);
        everywhere.Should().NotContain(r => r.Subject == OnB, "the mesh-wide list shows only the scopes the viewer manages");
    }

    [Fact(Timeout = 180_000)]
    public async Task TheRolesOfAUser_ListWhereTheyHoldWhat()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        var own = await Mesh.GetRolesOf(ViaGroup, ViaGroup).Where(rows => rows.Count > 0)
            .Should().Within(TestTimeouts.Convergence).Emit("the member's own roles", ct);
        own.Should().Contain(r => r.Role == RoleId && r.AssignedOn == CedentA && r.Via == $"{CedentA}/{GroupId}" && r.Holds,
            "a user sees their own roles, including through a group");
        var denied = await Mesh.GetRolesOf(Denied, Denied).Where(rows => rows.Count >= 2)
            .Should().Within(TestTimeouts.Convergence).Emit("the denied user's own rows", ct);
        denied.Should().Contain(r => r.AssignedOn == DealA && r.Denied && !r.Holds, "the deny on the deal, as a deny");
        denied.Should().Contain(r => r.AssignedOn == CedentA && !r.Denied && r.Holds, "the grant on the cedent, held there");
    }

    [Fact(Timeout = 180_000)]
    public async Task ARoleGrantedToPublic_IsHeldBySignedInViewers_ButNeverByALockedAccount()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        const string locked = "uw-locked";
        using (Access.ImpersonateAsSystem())
            await Create(AssignmentNodeFactory.UserRole("public-uw", RoleId, CedentB, accessObject: WellKnownUsers.Public), ct);
        await Mesh.HoldsRole(DealB, Nobody, RoleId).Where(h => h)
            .Should().Within(TestTimeouts.Convergence).Emit("a role granted to Public is held by a signed-in viewer", ct);
        await Mesh.HoldsRole(DealB, locked, RoleId).Where(h => h)
            .Should().Within(TestTimeouts.Convergence).Emit("the control: the account holds it before it is locked", ct);

        using (Access.ImpersonateAsSystem())
            await Create(new MeshNode(locked, AccountLock.Namespace)
            {
                NodeType = AccountLock.NodeTypeName, Name = locked,
                Content = new AccountLock { UserId = locked, LockedAt = DateTimeOffset.UtcNow, LockedBy = "test" },
            }, ct);
        await Mesh.HoldsRole(DealB, locked, RoleId).Where(h => !h)
            .Should().Within(TestTimeouts.Convergence).Emit("a locked account holds nothing — not even what Public holds", ct);
    }

    [Fact]
    public void AnEmptyRoleList_IsRefused_NeverAnsweredEitherWay()
    {
        Action act = () => Mesh.HoldsAnyRole(DealA, Nobody, Array.Empty<string>());
        act.Should().Throw<ArgumentException>("a role gate built from an empty list is a caller defect");
    }
}
