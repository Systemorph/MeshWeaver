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
        => await Mesh.HoldsRole(path, user, role).Take(1).Timeout(TestTimeouts.CrossSilo).FirstAsync().Await();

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
        (await Mesh.HoldsRole(DealA, RoleId).Take(1).Timeout(TestTimeouts.CrossSilo).FirstAsync().Await())
            .Should().BeTrue("the persona holds the role on cedent A");
        (await Mesh.HoldsAnyRole(DealB, [RoleId, LocalRoleId]).Take(1).Timeout(TestTimeouts.CrossSilo).FirstAsync().Await())
            .Should().BeFalse("and none of them on cedent B");

        TestUsers.DevLogin(Mesh, new AccessContext { ObjectId = Nobody, Name = "No-role persona" });
        (await Mesh.HoldsRole(DealA, RoleId).Take(1).Timeout(TestTimeouts.CrossSilo).FirstAsync().Await())
            .Should().BeFalse("a persona with no grant holds no role");
    }
}
