using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Hosting.Monolith.TestBase;

/// <summary>
/// Sample test users from samples/Graph/Data/User/.
/// Provides DevLogin-style user setup for tests without external auth providers.
/// </summary>
public static class TestUsers
{
    /// <summary>
    /// Default admin context for tests (DevLogin).
    /// Used by MonolithMeshTestBase.InitializeAsync() to log in a user.
    /// </summary>
    public static readonly AccessContext Admin = new()
    {
        ObjectId = "MMuster",
        Name = "MMuster",
        Email = "mmuster@example.com",
        Roles = ["Admin"]
    };

    /// <summary>
    /// Dedicated test user with Admin access.
    /// Has MMuster_Access.json and TestUser_Access.json in all sample data folders.
    /// </summary>
    public static readonly AccessContext TestUser = new()
    {
        ObjectId = "TestUser",
        Name = "Test User",
        Email = "testuser@meshweaver.io",
        Roles = ["Admin"]
    };

    /// <summary>
    /// Returns sample user MeshNodes matching samples/Graph/Data/User/*.json.
    /// Requires AddGraph() to register the User and AccessAssignment node types.
    /// </summary>
    public static MeshNode[] SampleUsers() =>
        SampleUserNames
            .SelectMany(name => new MeshNode[]
            {
                // 🚨 The PARTITION-ROOT User node ({name} at namespace="") — the exact shape onboarding
                // (UserOnboardingService.CreateUser) writes. This is what /{name} routing resolves to and
                // what makes the user's partition EXIST + reachable. Without it the user is not "properly
                // onboarded": a thread started from their home has no partition to land in, so routing to
                // {name} fails "No node found" (the not-reachable = wedge symptom). Seeding the catalog
                // entry below WITHOUT this root was the gap ThreadCreatableFromHomeTest pins.
                new(name) { Name = name, NodeType = "User" },
                // The User/{name} catalog / auth-mirror entry (the V27 trigger writes this in prod; seeded
                // here so AgentChatClient.LoadContextNode("User/{name}") resolves).
                new(name, "User") { Name = name, NodeType = "User" },
            })
            .ToArray();

    // TestUser is the default test-circuit identity (TestUsers.TestUser), so it leads the list.
    private static readonly string[] SampleUserNames =
        ["TestUser", "MMuster", "MRoe", "Alice", "Bob", "Carol", "David", "Emma"];

    /// <summary>
    /// AccessAssignment granting Public users Admin rights.
    /// Creates one assignment per default partition namespace so that
    /// access rights are visible in each partition's storage.
    /// </summary>
    public static MeshNode[] PublicAdminAccess()
    {
        var assignment = new AccessAssignment
        {
            AccessObject = WellKnownUsers.Public,
            DisplayName = "Public",
            Roles = [new RoleAssignment { Role = "Admin" }]
        };

        // Create an access assignment at each default partition root
        return
        [
            CreateAccessNode("", assignment),    // root level (fallback)
            CreateAccessNode("Admin", assignment),
            CreateAccessNode("User", assignment),
            CreateAccessNode("Portal", assignment),
            CreateAccessNode("Kernel", assignment),
            CreateAccessNode("ACME", assignment),
            CreateAccessNode("FutuRe", assignment),
            CreateAccessNode("Northwind", assignment),
            // Cornerstone's content and its suites live in MeshWeaver.Plugins now, but this file
            // is the SHARED test-user fixture both repos build against ($(MeshWeaverRoot)/test),
            // so the grant stays here — it is what those suites authenticate against.
            CreateAccessNode("Cornerstone", assignment),
            CreateAccessNode("MeshWeaver", assignment),
            CreateAccessNode("Doc", assignment),
            CreateAccessNode("Systemorph", assignment),
            CreateAccessNode("Type", assignment),
            CreateAccessNode("VUser", assignment),
        ];
    }

    private static MeshNode CreateAccessNode(string ns, AccessAssignment assignment) =>
        // Root scope assignments live at "_Access" (not "") so SecurityService.Consume
        // recognizes them as scope = "" (global). Empty Namespace would put them at
        // path "Public_Access" with no scope mapping.
        new(WellKnownUsers.Public + "_Access", ns.Length > 0 ? ns + "/_Access" : "_Access")
        {
            NodeType = "AccessAssignment",
            Name = "Public Access",
            Content = assignment,
            MainNode = ns.Length > 0 ? ns : "",
        };

    /// <summary>
    /// REAL root-scope Admin grants for the DevLogin identities (<see cref="Admin"/> /
    /// <see cref="TestUser"/>) — static AccessAssignment nodes, the same thing a dev mesh's
    /// login has. Suites that hand-roll ConfigureMesh (and so skip
    /// <see cref="PublicAdminAccess"/>) chain this in when their SETUP writes/reads run under
    /// the DevLogin circuit.
    ///
    /// <para>🚨 This exists because claim roles no longer grant node permissions
    /// (PermissionEvaluator — the paywall bypass: an API token attached DB roles as claims and
    /// the evaluator folded them into every node's permissions, undeniably; see
    /// PaywallRealGateShapeTests). Tests used to free-ride on <c>Roles = ["Admin"]</c>; access
    /// now comes from assignment NODES, in tests exactly as in production. Deliberately grants
    /// <see cref="Admin"/> (MMuster) ONLY — the harness's ambient setup identity.
    /// <see cref="TestUser"/> is excluded on purpose: suites use it as a SUBJECT (grant it
    /// Viewer/Editor per test and assert the resulting affordances — MenuAccessControlTest), and
    /// a baked-in root Admin would shadow every such role. Public, Anonymous, groups and
    /// per-test identities keep whatever the suite seeds, so security assertions stay
    /// meaningful.</para>
    /// </summary>
    public static MeshNode[] DevLoginAdminAccess() =>
        // Node id deliberately differs from the runtime convention ({subject}_Access): several
        // suites CREATE `_Access/MMuster_Access` themselves in SetupAccessRightsAsync, and a
        // static node at the same path makes that create collide (completes empty). The
        // evaluator folds assignments by accessObject, not node id, so this grants identically.
        new[] { Admin }.Select(u => new MeshNode($"{u.ObjectId}_DevLoginAccess", "_Access")
        {
            NodeType = "AccessAssignment",
            Name = $"{u.Name} — Admin (DevLogin)",
            Content = new AccessAssignment
            {
                AccessObject = u.ObjectId!,
                DisplayName = u.Name,
                Roles = [new RoleAssignment { Role = "Admin" }]
            },
            MainNode = "",
        }).ToArray();

    /// <summary>
    /// Adds sample users and access assignments as pre-seeded MeshNodes.
    /// Chain in ConfigureMesh: base.ConfigureMesh(builder).AddGraph().AddSampleUsers()
    /// </summary>
    public static MeshBuilder AddSampleUsers(this MeshBuilder builder)
        => builder.AddMeshNodes(SampleUsers());

    /// <summary>
    /// Logs in the default admin user (DevLogin) on the given hub.
    /// Called automatically by MonolithMeshTestBase.InitializeAsync().
    ///
    /// <para>Uses <see cref="AccessService.SetHostIdentity"/>: the xUnit host is a
    /// single-identity process (one test at a time — <c>maxParallelThreads: 1</c>), it has no
    /// Blazor circuit to set the AsyncLocal per activity, and this is normally called from
    /// <c>InitializeAsync</c>, whose AsyncLocal write is discarded when that async method
    /// returns. A multi-user server must NEVER use this API — see the remarks on
    /// <see cref="AccessService.SetHostIdentity"/>.</para>
    /// </summary>
    public static void DevLogin(IMessageHub mesh, AccessContext? user = null)
    {
        var accessService = mesh.ServiceProvider.GetRequiredService<AccessService>();
        accessService.SetHostIdentity(user ?? Admin);
    }
}
