using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Security;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🔑 <b>A deployment record's declared access grants</b> (Doc/Architecture/DeclaredAccessGrants) are computed
/// <c>AccessAssignment</c>s the ONE fold answers for: declared → held, dropped from the record → gone, a governed
/// grant untouched, an undeclared role refused by name, every member = every signed-in user and never an anonymous
/// visitor, and a grant on one scope reaches nothing else.
/// </summary>
public abstract class DeclaredAccessGrantsTestBase(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>The record this instance booted with.</summary>
    protected abstract IConfiguration BootRecord { get; }

    protected static IConfiguration FullRecord => Record(
        ("0", "/", RoleId, null, null, true),
        ("1", "/", RoleId, Tester, null, false),
        ("2", Cedent, "NoSuchRole", "someone", null, false));

    protected const string RoleId = "Underwriter";
    protected const string Cedent = "declaredcedent";
    protected const string Deal = "declaredcedent/deal1";
    protected const string Other = "othercedent";
    protected const string Tester = "rbuergi";
    protected const string Member = "any-member";
    protected const string Governed = "governed-uw";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => Bootstrap.Bootstrap(builder)
            .AddRowLevelSecurity()
            .AddGraph()
            .AddSpaceType()
            .ConfigureServices(services => services.AddSingleton(BootRecord))
            .ConfigureHub(c => c
                .WithQuiesceTimeout(TestQuiesceTimeout)
                .WithRequestTimeout(TimeSpan.FromSeconds(60)));

    protected static IConfiguration Record(params (string I, string Scope, string Role, string? User, string? Group, bool All)[] entries)
    {
        var data = new Dictionary<string, string?>();
        foreach (var e in entries)
        {
            data[$"{DeclaredAccessGrants.SectionKey}:{e.I}:Scope"] = e.Scope;
            data[$"{DeclaredAccessGrants.SectionKey}:{e.I}:Role"] = e.Role;
            if (e.User is not null) data[$"{DeclaredAccessGrants.SectionKey}:{e.I}:User"] = e.User;
            if (e.Group is not null) data[$"{DeclaredAccessGrants.SectionKey}:{e.I}:Group"] = e.Group;
            if (e.All) data[$"{DeclaredAccessGrants.SectionKey}:{e.I}:AllMembers"] = "true";
        }
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    protected IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();
    protected AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    protected async Task Seed(CancellationToken ct)
    {
        foreach (var scope in new[] { Cedent, Other })
            await MeshService.CreateNode(new MeshNode(scope)
            {
                Name = scope, NodeType = SpaceNodeType.NodeType, State = MeshNodeState.Active, Content = new Space(),
            }).Should().Within(TestTimeouts.CrossSilo).Emit("a cedent space", ct);
        using (Access.ImpersonateAsSystem())
        {
            await MeshService.CreateNode(new MeshNode(RoleId, "Role")
            {
                Name = RoleId, NodeType = RoleNodeType.NodeType, State = MeshNodeState.Active,
                Content = new Role { Id = RoleId, Permissions = Permission.Read },
            }).Should().Within(TestTimeouts.CrossSilo).Emit("the declared Underwriter role", ct);
            // a grant made by a governed activity — stored, and never the record's to touch
            await MeshService.CreateNode(AssignmentNodeFactory.UserRole(Governed, RoleId, Cedent) with
            {
                Content = new AccessAssignment
                {
                    AccessObject = Governed, DisplayName = Governed,
                    Roles = [new RoleAssignment { Role = RoleId }],
                    GovernedBy = "Governance/Activities/grant-uw",
                },
            }).Should().Within(TestTimeouts.CrossSilo).Emit("a governed grant", ct);
        }
    }

    protected Task<bool> Holds(string path, string user, bool held, CancellationToken ct)
        => Mesh.HoldsRole(path, user, RoleId).Where(h => h == held)
            .Should().Within(TestTimeouts.Convergence).Emit($"HoldsRole({path}, {user}) = {held}", ct);
}

/// <summary>Booted from a record that declares Underwriter for every member and for one user at the root, and an
/// undeclared role on a cedent.</summary>
public class DeclaredAccessGrantsTest(ITestOutputHelper output) : DeclaredAccessGrantsTestBase(output)
{
    protected override IConfiguration BootRecord => FullRecord;

    [Fact(Timeout = 180_000)]
    public async Task ADeclaredGrant_IsHeld_ByTheUserAndByEveryMember_NeverByAnAnonymousVisitor()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Holds(Deal, Tester, held: true, ct);
        await Holds(Deal, Member, held: true, ct);
        await Holds(Other, Member, held: true, ct);
        await Holds(Deal, WellKnownUsers.Anonymous, held: false, ct);
    }

    [Fact(Timeout = 180_000)]
    public async Task AGrantToAnUndeclaredRole_IsRefusedByName()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        var problems = await DeclaredAccessGrants.ObserveProblems(Mesh)
            .Where(p => p.Count > 0)
            .Should().Within(TestTimeouts.Convergence).Emit("the problem report", ct);
        problems.Should().ContainSingle(p => p.Contains("Access:DeclaredGrants:2") && p.Contains("'NoSuchRole'") && p.Contains("declared by no Role node"));
        problems.Should().NotContain(p => p.Contains("'Underwriter'"), "a declared role is not a problem");
    }

    [Fact]
    public void MalformedEntries_AreRefusedByName_AndTheNodesCarryTheirProvenance()
    {
        var (grants, problems) = DeclaredAccessGrants.Read(Record(
            ("0", "/", "", "a", null, false),
            ("1", "/", RoleId, "a", "g", false),
            ("2", "_Access", RoleId, "a", null, false),
            ("3", "/", RoleId, WellKnownUsers.Anonymous, null, false),
            ("4", "Widgets/", RoleId, null, "WidgetTeam/WidgetTeam", false),
            ("5", "/", "PlatformAdmin", null, null, true),
            ("6", "/", "admin", "a", null, false),
            ("7", "Admin", RoleId, "a", null, false),
            ("8", "a/../b", RoleId, "a", null, false),
            ("9", "/", RoleId, WellKnownUsers.Public, null, false),
            ("10", "/", RoleId, WellKnownUsers.System, null, false)));
        problems.Should().HaveCount(10);
        problems[0].Should().Contain("Access:DeclaredGrants:0: names no role");
        problems[1].Should().Contain("exactly one subject");
        problems[2].Should().Contain("not '/' or a node path");
        problems[3].Should().Contain("anonymous");
        problems[4].Should().Contain("may not grant 'PlatformAdmin'");
        problems[5].Should().Contain("may not grant 'admin'");
        problems[6].Should().Contain("Admin partition");
        problems[7].Should().Contain("not '/' or a node path");
        problems[8].Should().Contain("every member is declared with allMembers");
        problems[9].Should().Contain("the system or a service identity");
        var grant = grants.Should().ContainSingle().Subject;
        grant.Should().Be(new DeclaredAccessGrant(4, "Widgets", RoleId, "WidgetTeam/WidgetTeam"));
        var node = DeclaredAccessGrants.ToNode(grant);
        node.Namespace.Should().Be("Widgets/_Access");
        var assignment = node.Content.Should().BeOfType<AccessAssignment>().Subject;
        assignment.GovernedBy.Should().Be("record:Access:DeclaredGrants:4");
        DeclaredAccessGrants.IsRecordOwned(assignment).Should().BeTrue();
        DeclaredAccessGrants.ToNode(new DeclaredAccessGrant(0, "", RoleId, WellKnownUsers.Public)).Namespace.Should().Be("_Access");
    }
}

/// <summary>
/// The NEXT render of the same record, with the root grants dropped (one grant moved to another cedent): booted from it,
/// the dropped grants are gone — nothing was stored, so nothing outlives the record — while a governed grant is
/// untouched. A record change reaches a portal by a roll, which boots it from the new render.
/// </summary>
public class DeclaredAccessGrantsDroppedTest(ITestOutputHelper output) : DeclaredAccessGrantsTestBase(output)
{
    protected override IConfiguration BootRecord => Record(("0", Other, RoleId, Tester, null, false));

    [Fact(Timeout = 180_000)]
    public async Task AGrantTheRecordDrops_IsGone_AndAGovernedGrantIsUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        await Holds(Deal, Tester, held: false, ct);
        await Holds(Deal, Member, held: false, ct);
        await Holds(Other, Tester, held: true, ct);
        await Holds(Deal, Governed, held: true, ct);
        var stored = await MeshService.Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{Cedent}/_Access/{Governed}_Access"))
            .Select(change => change.Items.Select(n => n.ContentAs<AccessAssignment>(Mesh.JsonSerializerOptions)).OfType<AccessAssignment>().ToList())
            .Where(found => found.Count > 0)
            .Should().Within(TestTimeouts.Convergence).Emit("the governed grant is still stored", ct);
        DeclaredAccessGrants.IsRecordOwned(stored[0]).Should().BeFalse("a governed grant is not the record's");
    }
}
