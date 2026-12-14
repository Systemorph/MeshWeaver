using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Fixture;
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
/// 🔒 <b>A plan-tier GROUP grant on a plan-gated package root reaches the package's children,
/// exactly as a direct user grant does.</b>
///
/// <para>The plan tiers are groups in the SYSTEM partition (<c>Admin/Tiers/{tier}</c>); a
/// subscriber's membership is <c>Admin/Tiers/{tier}/{viewer}_Membership</c>, and a plan-gated
/// package carries one <c>plantier-{tier}</c> Viewer grant per covering tier at its root. On the
/// partitioned Postgres store a declared fan-out (<c>partitions:all</c>) never enumerates a system
/// schema, so the fold's mesh-wide membership read came back without a single plan-tier
/// membership: every Pro/Enterprise subscriber resolved into no tier group, every
/// <c>plantier-*</c> grant matched nobody, and every child of a plan-gated package (its NodeTypes,
/// <c>SocialMedia/Post</c> on memex-cloud 2026-12-14) read as None — the paywall redirected paying
/// users to Subscribe, while a direct grant to a person kept working.</para>
///
/// <para>The in-memory store answers a fan-out from every partition, so this suite reproduces the
/// production store's contract with <see cref="SystemPartitionFanOutExclusion"/>: a query that
/// declares <c>partitions:all</c> never yields a row under <c>Admin/</c>; a query anchored to
/// <c>Admin</c> does. The first test pins that the model holds, so the regression test cannot pass
/// by the model silently not applying.</para>
/// </summary>
public class PlanTierGroupGrantReachesChildrenTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Package = "tierpkg";
    private const string ChildType = "tierpkg/Post";
    private const string Deep = "tierpkg/Post/Source/Post";
    private const string Tier = "Admin/Tiers/pro";
    private const string Subscriber = "pro-subscriber";
    private const string DirectReader = "direct-reader";
    private const string Stranger = "no-plan";

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder)
            .ConfigureServices(SystemPartitionFanOutExclusion.Apply);

    private async Task Seed(CancellationToken ct)
    {
        var meshService = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        using (access.ImpersonateAsSystem())
        {
            await meshService.CreateNode(new MeshNode(Package)
            {
                Name = "Plan-gated package", NodeType = SpaceNodeType.NodeType,
                State = MeshNodeState.Active, Content = new Space(),
            }).Should().Within(TestTimeouts.CrossSilo).Emit("the package root", ct);

            // The tier grant, shaped as the Store's gating pass writes it (PlanGroups.TierGrant).
            await Grant(meshService, "plantier-pro", Tier, ct);
            // The control: a direct grant to a person, which always reached the children.
            await Grant(meshService, $"{DirectReader}_Access", DirectReader, ct);

            // The subscriber's membership, where the subscription control plane writes it.
            await meshService.CreateNode(new MeshNode($"{Subscriber}_Membership", Tier)
            {
                Name = $"{Subscriber} — Pro plan", NodeType = SecurityQueries.GroupMembershipNodeType,
                State = MeshNodeState.Active,
                Content = new GroupMembership
                {
                    Member = Subscriber, DisplayName = Subscriber,
                    Groups = [new MembershipEntry { Group = Tier }],
                },
            }).Should().Within(TestTimeouts.CrossSilo).Emit("the plan-tier membership", ct);
        }
    }

    private static async Task Grant(IMeshService meshService, string id, string subject, CancellationToken ct)
        => await meshService.CreateNode(new MeshNode(id, $"{Package}/_Access")
        {
            NodeType = "AccessAssignment", Name = $"{subject} — Viewer", MainNode = Package,
            Content = new AccessAssignment
            {
                AccessObject = subject, DisplayName = subject,
                Roles = [new RoleAssignment { Role = "Viewer" }],
            },
        }).Should().Within(TestTimeouts.CrossSilo).Emit("the grant write must complete", ct);

    private async Task<Permission> At(string path, string user)
        => await Mesh.GetEffectivePermissions(path, user).Take(1).Timeout(TestTimeouts.CrossSilo).FirstAsync().Await();

    /// <summary>The model holds: the declared fan-out does not see the tier membership, the
    /// anchored read does — the production store's shape, not the in-memory one.</summary>
    [Fact(Timeout = 180_000)]
    public async Task TheDeclaredFanOut_DoesNotReachTheAdminPartition_TheAnchoredReadDoes()
    {
        await Seed(TestContext.Current.CancellationToken);
        var meshService = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        using (access.ImpersonateAsSystem())
        {
            var fanOut = await meshService.Query<MeshNode>(new MeshQueryRequest { Query = SecurityQueries.Memberships })
                .Take(1).Timeout(TestTimeouts.CrossSilo).FirstAsync().Await();
            fanOut.Items.Should().NotContain(n => n.Path is { } p && p.StartsWith("Admin/", StringComparison.Ordinal),
                "a declared fan-out never enumerates a system partition");

            var anchored = await meshService.Query<MeshNode>(new MeshQueryRequest { Query = SecurityQueries.SystemPartitionMemberships })
                .Take(1).Timeout(TestTimeouts.CrossSilo).FirstAsync().Await();
            anchored.Items.Should().Contain(n => n.Path == $"{Tier}/{Subscriber}_Membership",
                "a read anchored to Admin reaches the plan-tier memberships");
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task APlanTierGroupGrant_ReachesThePackagesChildren_LikeADirectGrant()
    {
        await Seed(TestContext.Current.CancellationToken);

        (await At(Package, DirectReader)).HasFlag(Permission.Read).Should().BeTrue();
        (await At(ChildType, DirectReader)).HasFlag(Permission.Read).Should().BeTrue("the control: a direct grant is inherited");

        (await At(Package, Subscriber)).HasFlag(Permission.Read).Should().BeTrue("the tier group holds Viewer at the root");
        (await At(ChildType, Subscriber)).HasFlag(Permission.Read).Should().BeTrue(
            "a Pro subscriber must read the package's NodeTypes — the plan-tier grant is inherited exactly as a direct one");
        (await At(Deep, Subscriber)).HasFlag(Permission.Read).Should().BeTrue("and every deeper descendant");

        (await At(ChildType, Stranger)).HasFlag(Permission.Read).Should().BeFalse("a viewer on no plan holds nothing");
    }
}

/// <summary>
/// The partitioned Postgres store's fan-out contract, applied to the in-memory store: a query that
/// declares <c>partitions:all</c> yields no row from the system partition <c>Admin</c>
/// (Doc/Architecture/SearchCoverageAndRefusal — "to reach a system partition the query must anchor
/// to it"). Every registered <see cref="IMeshQueryProvider"/> is wrapped; anything else passes through.
/// </summary>
internal sealed class SystemPartitionFanOutExclusion(IMeshQueryProvider inner) : IMeshQueryProvider
{
    private const string SystemPrefix = "Admin/";

    public static IServiceCollection Apply(IServiceCollection services)
    {
        var descriptors = services.Where(d => d.ServiceType == typeof(IMeshQueryProvider)).ToList();
        foreach (var d in descriptors)
        {
            services.Remove(d);
            services.Add(new ServiceDescriptor(typeof(IMeshQueryProvider),
                sp => new SystemPartitionFanOutExclusion(Resolve(d, sp)), d.Lifetime));
        }
        return services;
    }

    private static IMeshQueryProvider Resolve(ServiceDescriptor d, IServiceProvider sp)
        => (IMeshQueryProvider)(d.ImplementationInstance
            ?? d.ImplementationFactory?.Invoke(sp)
            ?? (d.ImplementationType is { } type
                ? ActivatorUtilities.CreateInstance(sp, type)
                : throw new InvalidOperationException("an IMeshQueryProvider registration with no implementation")));

    public string Name => inner.Name;

    public bool Matches(IReadOnlyList<string> queryNamespaces) => inner.Matches(queryNamespaces);

    public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
    {
        // The production store routes EACH query of a request on its own (PostgreSqlPartitionedMeshQuery):
        // a fan-out query is served without the system schemas, an anchored one by its own schema. So
        // Admin rows are dropped only when the request has a fan-out and no query anchored to Admin.
        var parser = new QueryParser();
        var parsed = request.EffectiveQueries.Select(q => parser.Parse(q)).ToList();
        var fanOut = parsed.Any(p => p.CrossPartition);
        var anchoredToSystem = parsed.Any(p => !p.CrossPartition
            && (p.Path ?? "").Split('/')[0].Equals("Admin", StringComparison.Ordinal));
        var results = inner.Query<T>(request, options);
        if (!fanOut || anchoredToSystem)
            return results;
        return results.Select(change =>
        {
            var kept = change.Items
                .Select((item, i) => (item, i))
                .Where(x => x.item is not MeshNode n || n.Path is not { } p || !p.StartsWith(SystemPrefix, StringComparison.Ordinal))
                .ToList();
            return kept.Count == change.Items.Count
                ? change
                : change with
                {
                    Items = kept.Select(x => x.item).ToList(),
                    Scores = change.Scores is { } s && s.Count == change.Items.Count
                        ? kept.Select(x => s[x.i]).ToList()
                        : null,
                };
        });
    }

    public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
        string basePath, string prefix, JsonSerializerOptions options,
        AutocompleteMode mode = AutocompleteMode.RelevanceFirst, int limit = 10,
        string? contextPath = null, string? context = null)
        => inner.Autocomplete(basePath, prefix, options, mode, limit, contextPath, context);

    public IObservable<T?> Select<T>(string path, string property, JsonSerializerOptions options)
        => inner.Select<T>(path, property, options);
}
