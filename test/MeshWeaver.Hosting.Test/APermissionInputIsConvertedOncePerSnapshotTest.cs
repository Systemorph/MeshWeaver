using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Security;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🔒 MeshWeaver#9614 — every permission check reads the mesh's memberships, roles and grants. The query behind
/// them was shared, the conversion of its rows was not: each check parsed every row again and rebuilt the whole
/// group graph, so a change that makes every open read re-check at once cost (open reads) x (rows), and the
/// re-checks of a whole pod missed their budget together. One snapshot is now converted once, for every hub.
/// </summary>
public class APermissionInputIsConvertedOncePerSnapshotTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Group = "Admin/Groups/readers";

    // Without the default mesh's grant to everyone: these checks must be able to say no.
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => ConfigureMeshBase(builder);

    private MeshNodeStreamCache Cache =>
        (MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();

    private async Task Create(MeshNode node, CancellationToken ct)
    {
        using (Mesh.ServiceProvider.GetRequiredService<AccessService>().ImpersonateAsSystem())
            await Mesh.ServiceProvider.GetRequiredService<IMeshService>().CreateNode(node)
                .Should().Within(TestTimeouts.Convergence).Emit($"the write of {node.Path}", ct);
    }

    private static MeshNode Membership(string member) => new($"{member}_Membership", Group)
    {
        NodeType = SecurityQueries.GroupMembershipNodeType, Name = member, State = MeshNodeState.Active,
        Content = new GroupMembership { Member = member, Groups = [new MembershipEntry { Group = Group }] },
    };

    private Task<IEnumerable<MeshNode>> Memberships(JsonSerializerOptions options, string withMember) =>
        Cache.GetSharedQuery(SecurityQueries.MembershipsQueryId, options,
                [.. SecurityQueries.MembershipReads.Select(SecurityQueries.Enumeration)])
            .Where(rows => rows.Any(n => n.Id == $"{withMember}_Membership"))
            .Take(1).Timeout(TestTimeouts.Convergence).FirstAsync().Await();

    /// <summary>
    /// Two hubs (two serializer options) read the SAME converted snapshot, and a membership written afterwards
    /// arrives in a NEW one. Red before the fix: each read had its own copy of every row.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task EveryReaderSharesOneConversion_AndAChangeIsANewSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        await Create(Membership("alice"), ct);

        var first = await Memberships(Mesh.JsonSerializerOptions, "alice");
        var again = await Memberships(Mesh.JsonSerializerOptions, "alice");
        var otherHub = await Memberships(new JsonSerializerOptions(Mesh.JsonSerializerOptions), "alice");

        first.Single(n => n.Id == "alice_Membership").Content.Should().BeOfType<GroupMembership>();
        ReferenceEquals(first, again).Should().BeTrue("a second check must not convert every membership again");
        ReferenceEquals(first, otherHub).Should().BeTrue("nor may a check that runs on another hub");

        await Create(Membership("bob"), ct);
        var after = await Memberships(Mesh.JsonSerializerOptions, "bob");
        ReferenceEquals(first, after).Should().BeFalse("a changed input is a new snapshot, never the old one served again");
    }

    /// <summary>
    /// The verdict still follows the memberships while a check is open: nobody gets in before the group does,
    /// the member gets in when added, and is out again when the membership is removed. A stranger never gets in.
    /// </summary>
    [Fact(Timeout = 240_000)]
    public async Task AnOpenCheckFollowsAMembershipThatIsAddedAndRemoved()
    {
        var ct = TestContext.Current.CancellationToken;
        const string space = "sharedinputs";
        await Create(new MeshNode(space) { NodeType = "Markdown", Name = space, State = MeshNodeState.Active }, ct);
        await Create(new MeshNode("readers_Access", $"{space}/_Access")
        {
            NodeType = "AccessAssignment", Name = "readers", MainNode = space, State = MeshNodeState.Active,
            Content = new AccessAssignment { AccessObject = Group, Roles = [new RoleAssignment { Role = "Viewer" }] },
        }, ct);

        IObservable<bool> MayRead(string user) =>
            Mesh.GetEffectivePermissions(space, user).Select(p => p.HasFlag(Permission.Read)).DistinctUntilChanged();

        var carol = MayRead("carol").Replay();
        using var open = carol.Connect();
        await carol.Where(may => !may).Should().Within(TestTimeouts.Convergence).Emit("not a member yet", ct);

        await Create(Membership("carol"), ct);
        await carol.Where(may => may).Should().Within(TestTimeouts.Convergence).Emit("a member reads", ct);
        (await MayRead("stranger").Take(1).Timeout(TestTimeouts.Convergence).FirstAsync().Await())
            .Should().BeFalse("sharing a snapshot shares rows, never a verdict");

        using (Mesh.ServiceProvider.GetRequiredService<AccessService>().ImpersonateAsSystem())
            await Mesh.ServiceProvider.GetRequiredService<IMeshService>().DeleteNode($"{Group}/carol_Membership")
                .Should().Within(TestTimeouts.Convergence).Emit("the membership is removed", ct);
        await carol.SkipWhile(may => !may).SkipWhile(may => may)
            .Should().Within(TestTimeouts.Convergence).Emit("a removed member no longer reads", ct);
    }

    /// <summary>
    /// The group graph is indexed once per snapshot, follows only named groups, and content that is not a
    /// platform permission record is never shared.
    /// </summary>
    [Fact]
    public void TheGroupGraphBelongsToTheSnapshot()
    {
        var snapshot = new PermissionInputSnapshot([Membership("alice"), Membership("bob"),
            new MeshNode("empty", Group) { NodeType = SecurityQueries.GroupMembershipNodeType }]);

        ReferenceEquals(snapshot.GroupsByMember, snapshot.GroupsByMember).Should().BeTrue();
        snapshot.GroupsByMember.Keys.Order().Should().Equal("alice", "bob");
        snapshot.GroupsByMember["alice"].Should().Equal(Group);

        PermissionInputSnapshot.IsPlatformContent(new GroupMembership { Member = "x" }).Should().BeTrue();
        using var unconverted = JsonDocument.Parse("{}");
        PermissionInputSnapshot.IsPlatformContent(unconverted.RootElement).Should().BeFalse(
            "a row that did not convert keeps the per-reader conversion and its report");
        PermissionInputSnapshot.IsPlatformContent(ImmutableList<string>.Empty).Should().BeFalse();
    }
}
