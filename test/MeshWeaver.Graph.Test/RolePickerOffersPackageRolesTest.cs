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
/// 🔒 <b>The Access Control role picker offers a role declared in a package partition</b>
/// (MeshWeaver#9530). A package declares its roles in its own partition and a grant names such a
/// role by its PATH; the permission fold honours that reference on a node anywhere in the mesh, so
/// the Add Assignment dialog must be able to offer it. Before the fix the picker searched only the
/// root roles and the scope's own chain, and a package role on a node outside the package could be
/// granted only by hand-writing an AccessAssignment over MCP. These tests EXECUTE the picker's
/// queries against a mesh rather than reading their text.
/// </summary>
public class RolePickerOffersPackageRolesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Package = "rppackage";          // the partition that declares the role
    private const string RoleId = "SampleOperator";
    private const string RolePath = Package + "/" + RoleId;
    private const string Team = "rpteam";                 // a space outside the package
    private const string Scope = Team;                     // where the grant is being made
    private const string ChainRoleId = "TeamReader";       // declared on the scope's own chain

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => Bootstrap.Bootstrap(builder)
            .AddRowLevelSecurity()
            .AddGraph()
            .AddSpaceType()
            .ConfigureHub(c => c
                .WithQuiesceTimeout(TestQuiesceTimeout)
                .WithRequestTimeout(TimeSpan.FromSeconds(60)));

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private async Task Seed(CancellationToken ct)
    {
        foreach (var space in new[] { Package, Team })
            await Create(new MeshNode(space)
            {
                Name = space, NodeType = SpaceNodeType.NodeType,
                State = MeshNodeState.Active, Content = new Space(),
            }, ct);
        await Create(RoleNode(RoleId, Package), ct);
        await Create(RoleNode(ChainRoleId, Team), ct);
    }

    private static MeshNode RoleNode(string id, string ns) => new(id, ns)
    {
        Name = id, NodeType = RoleNodeType.NodeType, State = MeshNodeState.Active,
        Content = new Role { Id = id, DisplayName = id, Permissions = Permission.Read },
    };

    private Task<MeshNode> Create(MeshNode node, CancellationToken ct)
        => MeshService.CreateNode(node).Should().Within(TestTimeouts.CrossSilo).Emit($"seed {node.Path}", ct);

    /// <summary>One reading of everything the picker would offer at <paramref name="scope"/>, as the viewer.</summary>
    private IObservable<IReadOnlyList<string>> OfferedOnce(string scope)
        => AccessControlLayoutArea.RoleQueries(scope)
            .Select(query => MeshService.Query<MeshNode>(MeshQueryRequest.FromQuery(query))
                .Where(c => c.ChangeType == QueryChangeType.Initial)
                .Select(c => c.Items.Select(n => n.Path).ToArray())
                .Take(1))
            .Concat()
            .Aggregate(new List<string>(), (all, paths) => { all.AddRange(paths); return all; })
            .Select(all => (IReadOnlyList<string>)all);

    /// <summary>Re-reads until <paramref name="expected"/> is offered (the index trails the store, never a sleep);
    /// on the deadline it returns the last reading so the assertion names what WAS offered.</summary>
    private Task<IReadOnlyList<string>> Offered(string scope, string expected, CancellationToken ct)
    {
        IReadOnlyList<string> last = [];
        return Observable.Interval(TimeSpan.FromMilliseconds(100)).StartWith(0L)
            .Select(_ => OfferedOnce(scope)).Concat()
            .Do(paths => last = paths)
            .Where(paths => paths.Contains(expected))
            .FirstAsync()
            .Timeout(TestTimeouts.WriteConvergence)
            .Catch<IReadOnlyList<string>, TimeoutException>(_ => Observable.Return(last))
            .Await(ct);
    }

    [Fact(Timeout = 180_000)]
    public async Task APackageRole_IsOfferedOnANodeOutsideThePackage_ByItsPath()
    {
        await Seed(TestContext.Current.CancellationToken);
        var offered = await Offered(Scope, RolePath, TestContext.Current.CancellationToken);
        Output.WriteLine($"offered at {Scope}: {string.Join(", ", offered)}");
        offered.Should().Contain(RolePath,
            "a role declared in a package partition is granted by its path, so the picker must offer it there");
        offered.Should().Contain($"{Team}/{ChainRoleId}", "the roles on the scope's own chain stay offered");
    }

    /// <summary>
    /// 🔒 The cross-partition leg is filtered by the VIEWER's read access (review of #9648): a viewer
    /// who reads the team but not the package is offered the team's role and NOT the package's. The
    /// control: the same queries under the admin identity offer the package role, so its absence for
    /// the viewer is the permission filter, not index lag.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task APackageRoleTheViewerCannotRead_IsNotOffered()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        const string viewer = "rp-restricted-viewer";
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        Task<MeshNode> user, grant;
        using (access.ImpersonateAsSystem())
        {
            user = Create(new MeshNode(viewer)
            {
                NodeType = UserNodeType.NodeType, Name = viewer, State = MeshNodeState.Active,
                Content = new User { FullName = viewer, Email = $"{viewer}@meshweaver.io" },
            }, ct);
        }
        await user;
        using (access.ImpersonateAsSystem())
            grant = Create(AssignmentNodeFactory.UserRole(viewer, "Viewer", Team), ct);
        await grant;

        var asAdmin = await Offered(Scope, RolePath, ct);
        asAdmin.Should().Contain(RolePath, "CONTROL: the package role is indexed and offered to an identity that reads it");

        TestUsers.DevLogin(Mesh, new AccessContext { ObjectId = viewer, Name = viewer, Email = $"{viewer}@meshweaver.io" });
        try
        {
            var asViewer = await Offered(Scope, $"{Team}/{ChainRoleId}", ct);
            Output.WriteLine($"offered to {viewer} at {Scope}: {string.Join(", ", asViewer)}");
            asViewer.Should().Contain($"{Team}/{ChainRoleId}", "the viewer reads the team, so its role is offered");
            asViewer.Should().NotContain(RolePath,
                "the viewer cannot read the package partition, so its role definition is not enumerated to them");
        }
        finally
        {
            TestUsers.DevLogin(Mesh);
        }
    }

    [Fact]
    public void ThePicker_DeclaresItsCrossPartitionReach()
    {
        var queries = AccessControlLayoutArea.RoleQueries(Scope);
        queries.Should().Contain(AccessAssignment.PackageRolesQuery);
        new QueryParser().Parse(AccessAssignment.PackageRolesQuery).IsSufficientlySpecified().Should().BeTrue(
            "an unanchored read must say partitions:all out loud, or the mesh refuses it");
    }

    /// <summary>
    /// MeshWeaver#9693: a property without <c>[MeshNodeCollection]</c> fails BY NAME as a plain
    /// <see cref="InvalidOperationException"/> — never wrapped in a <see cref="TypeInitializationException"/>
    /// that would break the whole layout-area type for the process. The control: the real property reads.
    /// </summary>
    [Fact]
    public void AMissingCollectionAttribute_FailsByName_NotAsATypeInitializationError()
    {
        var bare = typeof(AccessAssignment).GetProperty(nameof(AccessAssignment.DisplayName))!;
        var failure = Record.Exception(() => AccessControlLayoutArea.ReadRoleQueryTemplates(bare));
        failure.Should().BeOfType<InvalidOperationException>();
        failure!.Message.Should().Contain("carries no [MeshNodeCollectionAttribute]");

        AccessControlLayoutArea.ReadRoleQueryTemplates().Should().NotBeEmpty("the real Roles property declares its picker queries");
    }
}
