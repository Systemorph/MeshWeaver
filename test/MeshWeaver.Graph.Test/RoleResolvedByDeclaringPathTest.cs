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
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🔒 <b>A custom role is resolved by the PATH of the node that declares it</b> (RoleResolution).
/// The fold used to take the first Role node anywhere in the mesh whose content id matched, so a
/// same-id Role in any partition its author could write decided what the role conferred for every
/// holder. These tests pin that a duplicate changes nothing, that a role declared at a scope still
/// resolves for the grants under it and nowhere else, and that the built-in roles are untouched.
/// </summary>
public class RoleResolvedByDeclaringPathTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string PlatformRoleId = "ClaimsReader";
    private const string ScopedRoleId = "DeskReader";
    private const string CedentA = "rrcedenta";
    private const string DealA = "rrcedenta/deal1";
    private const string CedentB = "rrcedentb";
    private const string Home = "rrhome";           // a partition the signed-in test user writes

    private const string Holder = "rr-holder";       // PlatformRoleId on cedent A
    private const string HomeHolder = "rr-home-holder"; // PlatformRoleId on the shadow's own partition
    private const string DeskHolder = "rr-desk";      // ScopedRoleId on the deal, declared on cedent A
    private const string ForeignHolder = "rr-foreign"; // ScopedRoleId on cedent B, declared only on A
    private const string EditorHolder = "rr-editor";  // built-in Editor on cedent A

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
    private string? shadowWriter;

    private async Task Seed(CancellationToken ct)
    {
        foreach (var scope in new[] { CedentA, CedentB, Home })
            await Create(new MeshNode(scope)
            {
                Name = scope, NodeType = SpaceNodeType.NodeType,
                State = MeshNodeState.Active, Content = new Space(),
            }, ct);

        // Written AS THE SIGNED-IN USER, not as System: a same-id copy of the platform role with every
        // permission, in a partition that user may write, and a role declared on cedent A only.
        shadowWriter = (await Create(RoleNode(PlatformRoleId, Home, Permission.All), ct)).LastModifiedBy;
        await Create(RoleNode(ScopedRoleId, CedentA, Permission.Read), ct);
        // A second, wider copy of the scoped role BELOW the scope it is granted at counts for nothing.
        await Create(RoleNode(ScopedRoleId, DealA, Permission.All), ct);

        using (Access.ImpersonateAsSystem())
        {
            await Create(RoleNode(PlatformRoleId, "Role", Permission.Read), ct);
            await Create(AssignmentNodeFactory.UserRole(Holder, PlatformRoleId, CedentA), ct);
            await Create(AssignmentNodeFactory.UserRole(HomeHolder, PlatformRoleId, Home), ct);
            await Create(AssignmentNodeFactory.UserRole(DeskHolder, ScopedRoleId, CedentA), ct);
            await Create(AssignmentNodeFactory.UserRole(ForeignHolder, ScopedRoleId, CedentB), ct);
            await Create(AssignmentNodeFactory.UserRole(EditorHolder, "Editor", CedentA), ct);
        }
    }

    private static MeshNode RoleNode(string id, string ns, Permission permissions) => new(id, ns)
    {
        Name = id, NodeType = RoleNodeType.NodeType, State = MeshNodeState.Active,
        Content = new Role { Id = id, DisplayName = id, Permissions = permissions },
    };

    private Task<MeshNode> Create(MeshNode node, CancellationToken ct)
        => MeshService.CreateNode(node).Should().Within(TestTimeouts.CrossSilo).Emit($"seed {node.Path}", ct);

    private async Task<Permission> At(string path, string user)
        => await Mesh.GetEffectivePermissions(path, user).Take(1).Timeout(TestTimeouts.CrossSilo).FirstAsync().Await();

    [Fact(Timeout = 180_000)]
    public async Task ASameIdRoleInAUserPartition_ChangesNothing()
    {
        await Seed(TestContext.Current.CancellationToken);
        shadowWriter.Should().NotBe(WellKnownUsers.System, "the copy is a person's write, not the platform's");

        var onCedent = await At(CedentA, Holder);
        onCedent.HasFlag(Permission.Read).Should().BeTrue("the platform declaration confers Read");
        onCedent.HasFlag(Permission.Update).Should().BeFalse("a same-id copy in another partition must not widen the role");
        onCedent.HasFlag(Permission.Delete).Should().BeFalse();

        var onHome = await At(Home, HomeHolder);
        onHome.HasFlag(Permission.Read).Should().BeTrue();
        onHome.HasFlag(Permission.Update).Should().BeFalse(
            "even for a grant in the copy's own partition, the platform declaration outranks it");
    }

    [Fact(Timeout = 180_000)]
    public async Task ARoleDeclaredAtAScope_ResolvesForGrantsUnderIt()
    {
        await Seed(TestContext.Current.CancellationToken);
        var onDeal = await At(DealA, DeskHolder);
        onDeal.HasFlag(Permission.Read).Should().BeTrue("the role is declared on the cedent the grant sits at");
        onDeal.HasFlag(Permission.Update).Should().BeFalse(
            "the shallowest declaration wins; a wider copy below the grant's scope counts for nothing");
    }

    [Fact(Timeout = 180_000)]
    public async Task AnAssignmentInAnotherPartition_DoesNotPickUpAForeignRole()
    {
        await Seed(TestContext.Current.CancellationToken);
        (await At(CedentB, ForeignHolder)).HasFlag(Permission.Read).Should().BeFalse(
            "the role is declared on cedent A only, so a grant on cedent B names nothing that counts");
    }

    [Fact(Timeout = 180_000)]
    public async Task BuiltInRoles_AreUnaffected()
    {
        await Seed(TestContext.Current.CancellationToken);
        var editor = await At(DealA, EditorHolder);
        editor.HasFlag(Permission.Update).Should().BeTrue();
        editor.HasFlag(Permission.Create).Should().BeTrue();
        (await Mesh.HoldsRole(DealA, Holder, PlatformRoleId)
            .Should().Within(TestTimeouts.CrossSilo).Emit("HoldsRole", TestContext.Current.CancellationToken))
            .Should().BeTrue("HoldsRole reads the same resolution");
    }

    // ── The resolution itself, pure ─────────────────────────────────────────────────────────

    private static readonly IReadOnlyDictionary<string, Role> BuiltIns = new Dictionary<string, Role>
    {
        ["Admin"] = Role.Admin, ["Editor"] = Role.Editor, ["Viewer"] = Role.Viewer,
    };

    private static MeshNode Declared(string ns, string id, Permission p, string? by = "alice")
        => new(id, ns) { NodeType = RoleNodeType.NodeType, LastModifiedBy = by, Content = new Role { Id = id, Permissions = p } };

    private static Role? Resolve(IReadOnlyList<MeshNode> nodes, string roleRef, string? grantScope, RoleAmbiguityLog? ambiguity = null)
        => RoleResolution.Resolve(nodes, n => n.Content as Role, roleRef, grantScope, BuiltIns, ambiguity);

    [Fact]
    public void Pure_AForeignCopyNeverResolves_AndOrderDoesNotMatter()
    {
        var platform = Declared("Role", "Underwriter", Permission.Read, by: null);
        var shadow = Declared("mallory", "Underwriter", Permission.All, by: "mallory");
        Resolve([shadow, platform], "Underwriter", "cedent/deal")!.Permissions.Should().Be(Permission.Read);
        Resolve([platform, shadow], "Underwriter", "cedent/deal")!.Permissions.Should().Be(Permission.Read);
        Resolve([shadow], "Underwriter", "cedent/deal").Should().BeNull("a declaration off the grant's chain never counts");
        Resolve([shadow], "Underwriter", "mallory/x")!.Permissions.Should().Be(Permission.All,
            "on its own chain, with nothing above it, the declaration is the role");
    }

    [Fact]
    public void Pure_ASystemStampConfersNoStanding_APackageRoleIsNamedByPath()
    {
        // An import writes under the system identity whoever owns the repository, so the stamp is no
        // evidence of who authored the definition: a system-stamped copy off the chain never counts.
        var package = Declared("TimeTracking", "Recorder", Permission.Read | Permission.Create, by: WellKnownUsers.System);
        var imported = Declared("mallory", "Recorder", Permission.All, by: WellKnownUsers.System);
        Resolve([imported, package], "Recorder", "employee-1/TimeTracking/Days").Should().BeNull();
        Resolve([imported, package], "TimeTracking/Recorder", "employee-1/TimeTracking/Days")!.Permissions
            .Should().Be(Permission.Read | Permission.Create, "a grant names a package's role by its path");
    }

    [Fact]
    public void Pure_ShallowestChainDeclarationWins_AndBelowTheGrantDoesNotCount()
    {
        var top = Declared("cedent", "Desk", Permission.Read);
        var deeper = Declared("cedent/deal", "Desk", Permission.All);
        Resolve([deeper, top], "Desk", "cedent/deal")!.Permissions.Should().Be(Permission.Read);
        Resolve([deeper], "Desk", "cedent").Should().BeNull("a declaration below the grant's scope does not count");
    }

    [Fact]
    public void Pure_PathReference_ResolvesThatNodeAlone_AndBuiltInsCannotBeRedefined()
    {
        var a = Declared("Governance", "Caller", Permission.Read);
        var b = Declared("mallory", "Caller", Permission.All);
        Resolve([b, a], "Governance/Caller", null)!.Permissions.Should().Be(Permission.Read);
        Resolve([b, a], "nowhere/Caller", null).Should().BeNull();
        Resolve([Declared("Role", "Editor", Permission.All)], "Editor", "x")!.Permissions.Should().Be(Role.Editor.Permissions);
        Resolve([], "Editor", null).Should().Be(Role.Editor);
    }

    [Fact]
    public void Pure_AnAmbiguousId_WarnsNamingBothPaths()
    {
        var logger = new CapturingLogger();
        var id = "Ambiguous" + Guid.NewGuid().ToString("N");
        var platform = Declared("Role", id, Permission.Read, by: null);
        var shadow = Declared("mallory", id, Permission.All, by: "mallory");
        var ambiguity = new RoleAmbiguityLog(logger);
        Resolve([shadow, platform], id, "cedent", ambiguity);
        Resolve([platform, shadow], id, "cedent", ambiguity);
        logger.Warnings.Should().HaveCount(1, "once per distinct set of declarations, whatever array carries it");
        logger.Warnings[0].Should().Contain($"Role/{id}").And.Contain($"mallory/{id}");
    }

    [Fact]
    public void Pure_TheWarnOnceStateIsPerInstance_NotPerProcess()
    {
        // NoStaticState: the dedup lives on the mesh's RoleAmbiguityLog, so a second mesh (a second
        // instance) reports the same ambiguity again instead of inheriting the first one's memory.
        var id = "Ambiguous" + Guid.NewGuid().ToString("N");
        MeshNode[] nodes = [Declared("Role", id, Permission.Read, by: null), Declared("mallory", id, Permission.All, by: "mallory")];
        var first = new CapturingLogger();
        var second = new CapturingLogger();
        Resolve(nodes, id, "cedent", new RoleAmbiguityLog(first));
        Resolve(nodes, id, "cedent", new RoleAmbiguityLog(second));
        first.Warnings.Should().HaveCount(1);
        second.Warnings.Should().HaveCount(1, "each mesh holds its own warn-once state");
    }

    [Fact]
    public void Pure_RoleResolution_HoldsNoStaticFields()
    {
        typeof(RoleResolution)
            .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .Where(f => !f.IsLiteral)
            .Select(f => f.Name)
            .Should().BeEmpty("static state is forbidden (NoStaticState.md); the warn-once set is the mesh's RoleAmbiguityLog");
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
