using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Graph.Security;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A MEMBERSHIP OR GRANT MUST NAME ITS SUBJECT EXACTLY</b> —
/// <see cref="AccessSubjectExistenceValidator"/>.
///
/// <para>The incident: a global administrator wrote a <c>GroupMembership</c> with
/// <c>member: "MaxMuster"</c> for the account <c>maxmuster</c>. The write was accepted and the
/// person got nothing, because the permission fold matches subjects ordinally. These tests pin the
/// refusal at the ADD (naming the id that exists), the subjects and writers that must keep passing,
/// the change-not-state rule, and the non-verdict when the probe cannot answer.</para>
/// </summary>
public class AccessSubjectExistenceTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>A person's account, served as a static node at the root (path = id).</summary>
    private const string Account = "maxmuster";

    /// <summary>The same account, mistyped the way the incident did.</summary>
    private const string MistypedAccount = "MaxMuster";

    /// <summary>A person acting through MCP or the GUI — never a platform writer.</summary>
    private static readonly AccessContext Person = TestUsers.Admin;

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddMeshNodes(new MeshNode(Account) { Name = "Max Muster", NodeType = "User" });

    private AccessSubjectExistenceValidator Guard =>
        Mesh.ServiceProvider.GetServices<INodeValidator>()
            .OfType<AccessSubjectExistenceValidator>()
            .Single();

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private static string NewId(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private static MeshNode Membership(string groupPath, string member) =>
        new($"{member.Replace('/', '_')}_Membership", groupPath)
        {
            NodeType = GroupMembershipNodeType.NodeType,
            Name = $"{member} membership",
            Content = new GroupMembership
            {
                Member = member,
                Groups = [new MembershipEntry { Group = groupPath }],
            },
        };

    private static MeshNode Grant(string scope, string subject) =>
        new($"{subject.Replace('/', '_')}_Access", $"{scope}/_Access")
        {
            NodeType = AccessAssignmentNodeType.NodeType,
            Name = $"{subject} access",
            MainNode = scope,
            Content = new AccessAssignment
            {
                AccessObject = subject,
                Roles = [new RoleAssignment { Role = "Viewer" }],
            },
        };

    private Task<NodeValidationResult> Judge(
        MeshNode node, AccessContext? caller, NodeOperation operation = NodeOperation.Create,
        MeshNode? existing = null, AccessSubjectExistenceValidator? guard = null)
        => (guard ?? Guard).Validate(new NodeValidationContext
        {
            Operation = operation,
            Node = node,
            ExistingNode = existing,
            AccessContext = caller,
        }).Should().Within(TestTimeouts.Quick).Emit("the guard must reach a verdict",
            cancellationToken: TestContext.Current.CancellationToken);

    private const string Group = TestPartition + "/Team";

    // ——— the validator's own decisions ———————————————————————————————————————————————

    [Fact]
    public async Task AnExactAccountId_Passes()
    {
        (await Judge(Membership(Group, Account), Person)).IsValid.Should().BeTrue(
            "the account exists under exactly this id, so the fold will match it");
        (await Judge(Grant(TestPartition, Account), Person)).IsValid.Should().BeTrue();
    }

    /// <summary>THE INCIDENT: the account exists, but under another case.</summary>
    [Fact]
    public async Task ACaseVariantOfAnExistingAccount_IsRefused_NamingTheRealId()
    {
        var membership = await Judge(Membership(Group, MistypedAccount), Person);
        membership.IsValid.Should().BeFalse(
            "the fold matches ordinally — this membership would confer nothing, silently");
        membership.Reason.Should().Be(NodeRejectionReason.ValidationFailed);
        membership.ErrorMessage.Should().Contain($"did you mean '{Account}'",
            "the refusal is the repair instruction: it names the id that exists");

        var grant = await Judge(Grant(TestPartition, MistypedAccount), Person);
        grant.IsValid.Should().BeFalse();
        grant.ErrorMessage.Should().Contain($"did you mean '{Account}'");
    }

    [Fact]
    public async Task SurroundingWhitespace_IsRefused_NamingTheRealId()
    {
        var result = await Judge(Membership(Group, " " + Account), Person);
        result.IsValid.Should().BeFalse("' maxmuster' is no caller's id, so the fold never matches it");
        result.ErrorMessage.Should().Contain($"did you mean '{Account}'");
    }

    /// <summary>A STORED account (not a static one) — the storage leg of the probe.</summary>
    [Fact]
    public async Task AStoredAccount_PassesExactly_AndItsCaseVariantIsRefused()
    {
        var id = NewId("jroe");
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        await storage.Write(new MeshNode(id) { Name = "Jane Roe", NodeType = "User" }, Mesh.JsonSerializerOptions)
            .Take(1).Timeout(TestTimeouts.WriteConvergence).Await(TestContext.Current.CancellationToken);

        (await Judge(Membership(Group, id), Person)).IsValid.Should().BeTrue();

        var variant = await Judge(Membership(Group, id.ToUpperInvariant()), Person);
        variant.IsValid.Should().BeFalse();
        variant.ErrorMessage.Should().Contain($"did you mean '{id}'");
    }

    [Fact(Timeout = 120000)]
    public async Task AnExistingGroupPath_Passes()
    {
        var groupPath = $"{TestPartition}/{NewId("team")}";
        await MeshService.CreateNode(new MeshNode(groupPath.Split('/')[^1], TestPartition)
            {
                Name = "Team",
                NodeType = GroupNodeType.NodeType,
            })
            .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken);

        (await Judge(Grant(TestPartition, groupPath), Person)).IsValid.Should().BeTrue(
            "a grant to a group names the group's PATH, and the group node is there");
        (await Judge(Membership(Group, groupPath), Person)).IsValid.Should().BeTrue(
            "a nested group is a member by its path");
    }

    [Fact]
    public async Task AGroupPathThatDoesNotExist_IsRefused()
    {
        var result = await Judge(Grant(TestPartition, $"{TestPartition}/NoSuchGroup"), Person);
        result.IsValid.Should().BeFalse(
            "a group only comes into being by a write, so it is created first — a grant to a group "
            + "that is not there confers nothing");
        result.ErrorMessage.Should().Contain("No account or group").And.Contain("NoSuchGroup");
    }

    [Fact]
    public async Task AServicePrincipalWithoutARecord_IsRefused()
    {
        var result = await Judge(Grant(TestPartition, "svc-nobody"), Person);
        result.IsValid.Should().BeFalse("a service principal exists only once its record is written");
        result.ErrorMessage.Should().Contain("svc-nobody");
    }

    [Fact(Timeout = 120000)]
    public async Task AServicePrincipalWithARecord_Passes()
    {
        var objectId = NewId("svc-probe");
        var storage = Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
        await storage.Write(new MeshNode(objectId, ServiceIdentity.Namespace)
            {
                Name = objectId,
                NodeType = ServiceIdentity.NodeType,
            }, Mesh.JsonSerializerOptions)
            .Take(1).Timeout(TestTimeouts.WriteConvergence).Await(TestContext.Current.CancellationToken);

        (await Judge(Grant(TestPartition, objectId), Person)).IsValid.Should().BeTrue(
            "a service principal's id is matched by the fold, and its record lives at "
            + "Admin/_ServiceIdentity/{id}, not at the id itself");
    }

    /// <summary>
    /// The one absence that passes: a person's account id with no account and no variant yet —
    /// pre-provisioning (an HR onboarding grant before first sign-in) — with an advisory.
    /// </summary>
    [Fact]
    public async Task AnAccountIdThatDoesNotExistYet_Passes_WithAnAdvisory()
    {
        var result = await Judge(Grant(TestPartition, NewId("future-hire-")), Person);
        result.IsValid.Should().BeTrue(
            "a person's account comes into being by signing in, and measured producers grant before "
            + "that under the caller's identity");
        result.Warning.Should().Contain("grants nothing until");
    }

    [Theory]
    [InlineData(WellKnownUsers.Public)]
    [InlineData(WellKnownUsers.Anonymous)]
    [InlineData(WellKnownUsers.System)]
    public async Task AWellKnownSubject_Passes(string subject)
        => (await Judge(Grant(TestPartition, subject), Person)).IsValid.Should().BeTrue(
            "well-known subjects are never nodes and are matched by name");

    [Fact]
    public async Task ACaseVariantOfAWellKnownSubject_IsRefused()
    {
        var result = await Judge(Grant(TestPartition, "public"), Person);
        result.IsValid.Should().BeFalse("'public' is not 'Public' to the fold");
        result.ErrorMessage.Should().Contain("did you mean 'Public'");
    }

    [Fact]
    public async Task TheCallersOwnId_Passes_WithoutAnAccountNode()
    {
        var caller = new AccessContext { ObjectId = "ghost-caller", Name = "Ghost" };
        (await Judge(Grant(TestPartition, "ghost-caller"), caller)).IsValid.Should().BeTrue(
            "the caller's authenticated id is by construction the string the fold matches them by");
    }

    [Fact]
    public async Task PlatformWriters_AreExempt()
    {
        (await Judge(Membership(Group, MistypedAccount), WellKnownUsers.SystemContext)).IsValid
            .Should().BeTrue("System is the installer, importer, repair and invite path");
        (await Judge(Membership(Group, MistypedAccount),
                new AccessContext { ObjectId = "TestData/hub", IsHub = true })).IsValid
            .Should().BeTrue("a hub credential is framework plumbing");
        (await Judge(Membership(Group, MistypedAccount), caller: null)).IsValid
            .Should().BeTrue("no context means a framework seam, never a person");
    }

    [Fact]
    public async Task OtherNodeTypes_AreNotJudged()
    {
        var page = new MeshNode(NewId("page"), TestPartition) { NodeType = "Markdown", Name = "x" };
        (await Judge(page, Person)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task AnEmptySubject_Passes_WithAnAdvisory()
    {
        var result = await Judge(Membership(Group, ""), Person);
        result.IsValid.Should().BeTrue("a form may write the row before its subject is picked");
        result.Warning.Should().Contain("grants nothing",
            "an empty subject confers nothing, so the write says so rather than passing silently");
    }

    // ——— a CHANGE, never a state ————————————————————————————————————————————————————

    [Fact]
    public async Task AnUpdateLeavingABadSubjectUnchanged_Passes()
    {
        var stored = Membership(Group, MistypedAccount);
        var result = await Judge(stored with { Name = "renamed" }, Person, NodeOperation.Update, stored);
        result.IsValid.Should().BeTrue(
            "an existing bad row must stay editable — the guard judges what a write CHANGES");
    }

    [Fact]
    public async Task AnUpdateCorrectingTheSubject_Passes_AndOneChangingItToAnotherVariant_IsRefused()
    {
        var stored = Membership(Group, MistypedAccount);
        (await Judge(Membership(Group, Account), Person, NodeOperation.Update, stored)).IsValid
            .Should().BeTrue("correcting the subject to the id that exists is the repair");

        var worse = await Judge(Membership(Group, "MAXMUSTER"), Person, NodeOperation.Update, stored);
        worse.IsValid.Should().BeFalse("a CHANGED subject is judged like a new one");
        worse.ErrorMessage.Should().Contain($"did you mean '{Account}'");
    }

    // ——— the non-verdict ——————————————————————————————————————————————————————————

    [Fact]
    public async Task AFaultedProbe_IsUnavailable_NeverAbsent()
    {
        var guard = new AccessSubjectExistenceValidator(Mesh, NullLogger<AccessSubjectExistenceValidator>.Instance,
            new ScriptedStorage(
                readMany: Observable.Throw<MeshNode>(new InvalidOperationException("store offline")),
                exists: Observable.Return(false)));
        var result = await Judge(Membership(Group, NewId("someone")), Person, guard: guard);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(NodeRejectionReason.Unavailable,
            "a probe that could not answer is not 'the subject does not exist'");
        result.ErrorMessage.Should().Contain("store offline").And.Contain("NOT 'the subject does not exist'");
    }

    [Fact]
    public async Task ASilentProbe_IsUnavailable_NeverAbsent()
    {
        var guard = new AccessSubjectExistenceValidator(Mesh, NullLogger<AccessSubjectExistenceValidator>.Instance,
            new ScriptedStorage(readMany: Observable.Empty<MeshNode>(), exists: Observable.Empty<bool>()));
        var result = await Judge(Grant(TestPartition, $"{TestPartition}/Somewhere"), Person, guard: guard);
        result.IsValid.Should().BeFalse();
        result.Reason.Should().Be(NodeRejectionReason.Unavailable,
            "ReadMany omits what it cannot produce, and Exists completing without an answer is no 'no'");
    }

    [Fact]
    public void TheGuard_IsWiredIntoTheWritePipelines()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Guard.SupportedOperations.Should().Contain(NodeOperation.Create).And.Contain(NodeOperation.Update);
        typeof(IOwnerEnforcedNodeValidator).IsInstanceOfType(Guard).Should().BeFalse(
            "NodeUpdatePipeline skips owner-enforced validators client-side — the refusal must "
            + "surface to the caller before the write");
    }

    // ——— end to end: the write verbs ————————————————————————————————————————————————

    private async Task<string> NewGroup()
    {
        var id = NewId("grp");
        await MeshService.CreateNode(new MeshNode(id, TestPartition) { Name = id, NodeType = GroupNodeType.NodeType })
            .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken);
        return $"{TestPartition}/{id}";
    }

    [Fact(Timeout = 180000)]
    public async Task CreateNode_OfAMistypedMembership_IsRefused_AndTheExactOneLands()
    {
        var group = await NewGroup();

        var failure = await Record.ExceptionAsync(() =>
            MeshService.CreateNode(Membership(group, MistypedAccount))
                .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken));
        failure.Should().NotBeNull("the incident's write must not reach the store");
        failure!.Message.Should().Contain($"did you mean '{Account}'");

        var created = await MeshService.CreateNode(Membership(group, Account))
            .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken);
        created.Should().NotBeNull();
    }

    [Fact(Timeout = 180000)]
    public async Task UpdateNode_KeepsABadRowEditable_ButRefusesChangingItsSubjectToAnotherVariant()
    {
        var group = await NewGroup();
        // A row written before the rule (seeded by the platform writer, which is exempt).
        var path = (await Access.RunAsSystem(() => MeshService.CreateNode(Membership(group, MistypedAccount)))
            .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken)).Path;
        var live = await Mesh.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null).FirstAsync().Timeout(60.Seconds())
            .Await(TestContext.Current.CancellationToken);

        await MeshService.UpdateNode(live! with { Name = "still editable" })
            .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken);

        var failure = await Record.ExceptionAsync(() =>
            MeshService.UpdateNode(live! with
                {
                    Content = new GroupMembership
                    {
                        Member = "MAXMUSTER",
                        Groups = [new MembershipEntry { Group = group }],
                    },
                })
                .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken));
        failure.Should().NotBeNull("an update that CHANGES the subject is judged");
        failure!.Message.Should().Contain($"did you mean '{Account}'");
    }

    /// <summary>
    /// The invite continuation's own writer (<see cref="EventSubscriptionOps.AddToGroup"/>), run as
    /// System as <c>EventSubscriptionRunner</c> runs it, still lands.
    /// </summary>
    [Fact(Timeout = 180000)]
    public async Task TheInviteContinuation_RunAsSystem_StillLands()
    {
        var group = await NewGroup();
        var membership = await Access.RunAsSystem(() => EventSubscriptionOps.AddToGroup(MeshService, Account, group))
            .Take(1).Timeout(60.Seconds()).Await(TestContext.Current.CancellationToken);
        membership.Should().NotBeNull();
    }

    /// <summary>A storage adapter answering the probe from a script; every other member is unused.</summary>
    private sealed class ScriptedStorage(IObservable<MeshNode> readMany, IObservable<bool> exists) : IStorageAdapter
    {
        public IObservable<MeshNode> ReadMany(IReadOnlyCollection<string> paths, JsonSerializerOptions options) => readMany;
        public IObservable<bool> Exists(string path) => exists;
        public IObservable<MeshNode?> Read(string path, JsonSerializerOptions options) => throw new NotSupportedException();
        public IObservable<MeshNode?> Write(MeshNode node, JsonSerializerOptions options) => throw new NotSupportedException();
        public IObservable<string> Delete(string path) => throw new NotSupportedException();
        public IObservable<(IEnumerable<string> NodePaths, IEnumerable<string> DirectoryPaths)> ListChildPaths(string? parentPath)
            => throw new NotSupportedException();
        public IObservable<object> GetPartitionObjects(string nodePath, string? subPath, JsonSerializerOptions options)
            => throw new NotSupportedException();
        public IObservable<Unit> SavePartitionObjects(string nodePath, string? subPath, IReadOnlyCollection<object> objects, JsonSerializerOptions options)
            => throw new NotSupportedException();
        public IObservable<Unit> DeletePartitionObjects(string nodePath, string? subPath = null) => throw new NotSupportedException();
        public IObservable<DateTimeOffset?> GetPartitionMaxTimestamp(string nodePath, string? subPath = null) => throw new NotSupportedException();
    }
}
