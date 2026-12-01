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
/// 🔑 <b>A role a package declares in its OWN partition and grants on a cedent is named BY PATH, on both sides</b>
/// (Doc/Architecture/RoleChecks → "Which declaration a grant gets"). The grant carries the declaring path, the
/// process move asks <c>hub.HoldsRole</c> for the same path, and the fold compares the two verbatim. A bare id
/// resolves only at <c>Role/{id}</c> or at a declaration at or above the grant's scope, which a package partition
/// is not — so a bare-id grant confers nothing, and a bare-id CHECK is not held under a by-path grant. Measured
/// 2026-12-01 on a client instance: a move that asked for the bare id answered "does not hold" for a viewer holding
/// the role by path on the cedent, and equally under a bare-id grant. The by-path role also confers its declared
/// permissions there: a package role that carries the Editor set makes its holder an editor of the cedent.
/// </summary>
public class ARoleGrantedByPathTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Package = "rbppkg";                 // the package's partition, where the role is declared
    private const string RoleNs = "rbppkg/Roles";
    private const string RoleId = "DeskOperator";
    private const string RolePath = "rbppkg/Roles/DeskOperator";
    private const string Cedent = "rbpcedent";
    private const string Submission = "rbpcedent/Submissions/S1";
    private const string Run = "rbpcedent/Submissions/S1/Import";
    private const string OtherCedent = "rbpcedentb";

    private const string ByPath = "rbp-by-path";             // granted RolePath on the cedent
    private const string Bare = "rbp-bare";                  // granted the bare RoleId on the cedent
    private const string Elsewhere = "rbp-elsewhere";        // granted RolePath on the OTHER cedent

    /// <summary>The built-in Editor set, as a package role declares it ("Read, Create, Update, Comment, …").</summary>
    private static readonly Permission EditorSet = Role.Editor.Permissions;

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
        foreach (var scope in new[] { Package, Cedent, OtherCedent })
            await Create(new MeshNode(scope)
            {
                Name = scope, NodeType = SpaceNodeType.NodeType,
                State = MeshNodeState.Active, Content = new Space(),
            }, ct);

        using (Access.ImpersonateAsSystem())
        {
            await Create(new MeshNode(RoleId, RoleNs)
            {
                Name = "Desk operator", NodeType = RoleNodeType.NodeType, State = MeshNodeState.Active,
                Content = new Role { Id = RoleId, DisplayName = "Desk operator", Permissions = EditorSet },
            }, ct);
            await Create(AssignmentNodeFactory.UserRole(ByPath, RolePath, Cedent), ct);
            await Create(AssignmentNodeFactory.UserRole(Bare, RoleId, Cedent), ct);
            await Create(AssignmentNodeFactory.UserRole(Elsewhere, RolePath, OtherCedent), ct);
        }
    }

    private Task<MeshNode> Create(MeshNode node, CancellationToken ct)
        => MeshService.CreateNode(node).Should().Within(TestTimeouts.CrossSilo).Emit($"seed {node.Path}", ct);

    private async Task<bool> Holds(string path, string user, string role)
        => await Mesh.HoldsRole(path, user, role).Should().Within(TestTimeouts.CrossSilo)
            .Emit($"HoldsRole({path}, {user}, {role})", TestContext.Current.CancellationToken);

    private async Task<Permission> At(string path, string user)
        => await Mesh.GetEffectivePermissions(path, user).Should().Within(TestTimeouts.CrossSilo)
            .Emit($"GetEffectivePermissions({path}, {user})", TestContext.Current.CancellationToken);

    [Fact(Timeout = 180_000)]
    public async Task AByPathGrantOnTheCedent_IsHeldByPath_OnANodeUnderIt()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(Cedent, ByPath, RolePath)).Should().BeTrue("granted by path on the cedent itself");
        (await Holds(Submission, ByPath, RolePath)).Should().BeTrue("and inherited by a submission under it");
        (await Holds(Run, ByPath, RolePath)).Should().BeTrue("and by a run under the submission: the node a move is taken on");
        (await Holds(Run, Elsewhere, RolePath)).Should().BeFalse("a by-path grant on another cedent does not reach this one");
    }

    [Fact(Timeout = 180_000)]
    public async Task ABareIdCheck_IsNotHeldUnderAByPathGrant()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(Run, ByPath, RoleId)).Should().BeFalse(
            "the fold compares the reference verbatim: a move that asks for the bare id is not answered by a by-path grant");
    }

    [Fact(Timeout = 180_000)]
    public async Task ABareIdGrantOnTheCedent_ResolvesToNothing()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await Holds(Run, Bare, RoleId)).Should().BeFalse(
            "a bare id resolves at Role/{id} or at or above the grant's scope only; the package partition is neither");
        (await Holds(Run, Bare, RolePath)).Should().BeFalse("and a bare-id grant is not the by-path role either");
        (await At(Run, Bare)).HasFlag(Permission.Update).Should().BeFalse("an unresolved role confers no permission");
    }

    [Fact(Timeout = 180_000)]
    public async Task AByPathRoleWithTheEditorSet_MakesItsHolderAnEditorOfTheCedent()
    {
        await Seed(TestContext.Current.CancellationToken);
        var onSubmission = await At(Submission, ByPath);
        onSubmission.HasFlag(Permission.Read).Should().BeTrue();
        onSubmission.HasFlag(Permission.Create).Should().BeTrue();
        onSubmission.HasFlag(Permission.Update).Should().BeTrue("the role's Editor set confers Update on a submission under the cedent");
        onSubmission.HasFlag(Permission.Comment).Should().BeTrue();
        onSubmission.HasFlag(Permission.Delete).Should().BeFalse("the Editor set holds no Delete");
        (await At(OtherCedent, ByPath)).HasFlag(Permission.Update).Should().BeFalse("and nothing on another cedent");
    }
}
