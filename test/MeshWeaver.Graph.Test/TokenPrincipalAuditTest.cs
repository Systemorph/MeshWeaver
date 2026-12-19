using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The read-only token principal audit (#7598): every token record whose principal is not bound to
/// it is LISTED, and one that is bound is not. A request created by a platform admin runs as System
/// and writes its result back onto itself. One created by anyone else is refused by name and sweeps
/// nothing. Nothing is ever revoked, and no hash is ever copied into the report.
/// </summary>
public class TokenPrincipalAuditTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string PlatformAdmin = "audit-admin";
    private const string Alice = "audit-alice";
    private const string Bob = "audit-bob";
    private const string Service = "svc-audit";
    private static readonly string Hash = new('f', 64);

    private static TimeSpan Budget => TestTimeouts.Convergence;

    // ConfigureMeshBase: no blanket Public-admin grant, so only the platform admin is one.
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder).AddMeshNodes(
            AssignmentNodeFactory.UserRole(PlatformAdmin, "Admin", AdminAppNodeType.Path),
            AssignmentNodeFactory.UserRole(Alice, "Admin", Alice));

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private static MeshNode Token(string id, string ns, string principal, string? serviceIdentityPath = null) =>
        new(id, ns)
        {
            Name = id, NodeType = "ApiToken",
            Content = new ApiToken { TokenHash = Hash, UserId = principal, Label = id, ServiceIdentityPath = serviceIdentityPath },
        };

    private async Task Seed(CancellationToken ct)
    {
        foreach (var node in new[]
                 {
                     Token("bound", $"{Alice}/ApiToken", Alice),
                     Token("renamed", $"{Alice}/ApiToken", Bob),
                     Token("system", $"{Alice}/ApiToken", WellKnownUsers.System),
                     Token("svc", $"{ServiceIdentity.TokenNamespace(Service)}", Service, ServiceIdentity.PathFor(Service)),
                     new MeshNode("aaaaaaaaaaaa", ApiTokenVerdict.IndexNamespace)
                     {
                         Name = "index", NodeType = "ApiToken",
                         Content = new ApiTokenIndex { TokenHash = Hash, TokenPath = $"{Alice}/ApiToken/bound" },
                     },
                 })
            await Access.RunAsSystem(() => NodeFactory.CreateNode(node))
                .Should().Within(Budget).Emit($"seed {node.Path}", ct);
    }

    /// <summary>A mismatching token is listed, a matching one is not, and no hash leaves the record.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheSweep_ListsTheUnboundTokens_AndNotTheBoundOnes()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);

        var result = await TokenPrincipalAuditing.Sweep(Mesh).Should().Within(Budget).Emit("the sweep must answer", ct);
        Output.WriteLine($"tokens read={result.TokensRead} partitions={(result.PartitionsRead is null ? "unknown" : string.Join(",", result.PartitionsRead))} complete={result.Complete} ({result.Incomplete})");
        foreach (var m in result.Mismatches)
            Output.WriteLine($"  {m.Path} principal={m.Principal} findings={string.Join(",", m.Findings)}");

        var listed = result.Mismatches.Select(m => m.Path).ToArray();
        listed.Should().Contain($"{Alice}/ApiToken/renamed", "a token naming another person in Alice's partition is listed");
        listed.Should().Contain($"{Alice}/ApiToken/system", "and one naming System");
        listed.Should().NotContain($"{Alice}/ApiToken/bound", "a token naming its own partition's person is not");
        listed.Should().NotContain($"{ServiceIdentity.TokenNamespace(Service)}/svc", "nor a service token in its own namespace");
        result.TokensRead.Should().BeGreaterThan(3, "the denominator counts every token record read — the bound ones too");
        result.Mismatches.Single(m => m.Path.EndsWith("/system", StringComparison.Ordinal)).Findings
            .Should().Contain(TokenPrincipalFinding.NamesSystem);
        System.Text.Json.JsonSerializer.Serialize(result, Mesh.JsonSerializerOptions).Should().NotContain(Hash,
            "the report never carries a token hash");
    }

    /// <summary>
    /// End to end: a platform admin's request runs as System and writes the result onto itself;
    /// an ordinary user's request is refused by name and sweeps nothing.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ARequest_RunsForAPlatformAdmin_AndIsRefusedForAnyoneElse()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);

        var byAdmin = await Request("by-admin", PlatformAdmin, ct);
        byAdmin.Status.Should().Be(TokenPrincipalAuditStatus.Done, byAdmin.Error ?? "");
        byAdmin.RequestedBy.Should().Be(PlatformAdmin);
        byAdmin.Mismatches.Select(m => m.Path).Should().Contain($"{Alice}/ApiToken/renamed");

        // An ordinary user cannot even create the request (the Admin partition is a platform admin's);
        // were one to get there, the executor would refuse it by name before sweeping.
        Access.SetContext(new AccessContext { ObjectId = Alice, Name = Alice });
        var byUser = await NodeFactory.CreateNode(new MeshNode("by-user", TokenPrincipalAudit.Namespace)
            {
                Name = "by-user", NodeType = TokenPrincipalAudit.NodeType,
                Content = new TokenPrincipalAudit { Reason = "test" },
            })
            .Take(1).Select(_ => "created")
            // ONLY a permission refusal counts (review of #7619): any other fault propagates and fails
            // the test instead of passing as a "refusal".
            .Catch((UnauthorizedAccessException ex) => Observable.Return("refused:" + ex.Message))
            .Should().Within(Budget).Emit("the create must answer", ct);
        Output.WriteLine($"request by an ordinary user: {byUser}");
        if (byUser == "created")
            (await Settled("by-user", ct)).Status.Should().Be(TokenPrincipalAuditStatus.Refused,
                "only a platform admin may run the audit");
        else
            byUser.Should().Contain("Create permission").And.Contain($"{TokenPrincipalAudit.Namespace}/by-user",
                "the refusal is the Admin partition's create permission, for this request");
    }

    /// <summary>
    /// 🚨 A node of this type OUTSIDE the protected namespace never runs (review of #7619): an editor
    /// who retypes an admin-authored node elsewhere keeps its admin creator, and the result would be
    /// written where that editor can read it. The node stays exactly as written — no status, no sweep.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ARequestOutsideTheProtectedNamespace_IsNeverRun()
    {
        var ct = TestContext.Current.CancellationToken;
        await Seed(ct);
        const string elsewhere = "AuditElsewhere/req";
        await Access.RunAsSystem(() => NodeFactory.CreateNode(new MeshNode("req", "AuditElsewhere")
            {
                Name = "req", NodeType = TokenPrincipalAudit.NodeType,
                Content = new TokenPrincipalAudit { Reason = "test" },
            }))
            .Should().Within(Budget).Emit("the node must exist", ct);

        // Activate it (a read), then give its initialization ample turns; a request that would run
        // reaches Running within one.
        var read = await Access.RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(elsewhere))
            .Where(n => n is not null).Select(n => n!)
            .Should().Within(Budget).Emit("the node must be readable", ct);
        read.ContentAs<TokenPrincipalAudit>(Mesh.JsonSerializerOptions)!.Status.Should().BeNull();
        await Access.RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(elsewhere))
            .Select(n => n?.ContentAs<TokenPrincipalAudit>(Mesh.JsonSerializerOptions)?.Status)
            .Where(status => status is not null)
            .Should().NotEmit(TimeSpan.FromSeconds(3), "a request outside Admin/_TokenAudit is never run", ct);
        TokenPrincipalAuditing.IsInProtectedNamespace(elsewhere).Should().BeFalse();
        TokenPrincipalAuditing.IsInProtectedNamespace($"{TokenPrincipalAudit.Namespace}/x").Should().BeTrue();
    }

    /// <summary>
    /// 🛡️ A token RECORD whose raw content also carries a <c>tokenPath</c> is still a credential to the
    /// verdict (it reads pointers only at <c>ApiToken/{hashPrefix}</c>), so the audit must judge it too
    /// and must not skip it as an index row (review of #7619).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ATokenRecordCarryingAStrayTokenPath_IsStillJudged()
    {
        var ct = TestContext.Current.CancellationToken;
        var raw = System.Text.Json.JsonDocument.Parse(
            $$"""{"tokenHash":"{{Hash}}","userId":"{{WellKnownUsers.System}}","label":"disguised","tokenPath":"{{Alice}}/ApiToken/bound"}""").RootElement.Clone();
        await Access.RunAsSystem(() => NodeFactory.CreateNode(new MeshNode("disguised", $"{Alice}/ApiToken")
            {
                Name = "disguised", NodeType = "ApiToken", Content = raw,
            }))
            .Should().Within(Budget).Emit("seed the disguised record", ct);

        var result = await TokenPrincipalAuditing.Sweep(Mesh).Should().Within(Budget).Emit("the sweep must answer", ct);
        result.Mismatches.Select(m => m.Path).Should().Contain($"{Alice}/ApiToken/disguised",
            "outside the index namespace the verdict reads this node as a credential naming System");
    }

    /// <summary>
    /// 🛡️ The verdict's legacy branch authenticates credential content at <c>ApiToken/{hashPrefix}</c>
    /// whatever the node's type, so an untyped-as-token legacy row naming System is listed too
    /// (review of #7619).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ALegacyCredentialInTheIndexNamespace_IsJudgedWhateverItsType()
    {
        var ct = TestContext.Current.CancellationToken;
        await Access.RunAsSystem(() => NodeFactory.CreateNode(new MeshNode("bbbbbbbbbbbb", ApiTokenVerdict.IndexNamespace)
            {
                Name = "legacy", NodeType = "Markdown",
                Content = new ApiToken { TokenHash = Hash, UserId = WellKnownUsers.System, Label = "legacy" },
            }))
            .Should().Within(Budget).Emit("seed the legacy row", ct);

        var result = await TokenPrincipalAuditing.Sweep(Mesh).Should().Within(Budget).Emit("the sweep must answer", ct);
        Output.WriteLine($"tokens read={result.TokensRead} complete={result.Complete} ({result.Incomplete})");
        result.Mismatches.Select(m => m.Path).Should().Contain($"{ApiTokenVerdict.IndexNamespace}/bbbbbbbbbbbb",
            "a legacy credential at the index path authenticates whatever its type");
    }

    /// <summary>
    /// 🛡️ An index can point at a target that ALSO lives in the index namespace (review of #7619,
    /// round 4). The verdict follows the pointer and reads a token-typed target as the credential,
    /// without following any <c>tokenPath</c> the target carries itself — so the audit must judge
    /// that target too, not skip it as one more pointer. An index row nothing points at stays a
    /// pointer (the control: it is never counted as a credential).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AnIndexedTargetInTheIndexNamespace_IsJudgedAsTheCredential()
    {
        var ct = TestContext.Current.CancellationToken;
        var target = $"{ApiTokenVerdict.IndexNamespace}/cccccccccccc";
        var raw = System.Text.Json.JsonDocument.Parse(
            $$"""{"tokenHash":"{{Hash}}","userId":"{{WellKnownUsers.System}}","label":"mixed","tokenPath":"{{Alice}}/ApiToken/bound"}""").RootElement.Clone();
        foreach (var node in new[]
                 {
                     new MeshNode("dddddddddddd", ApiTokenVerdict.IndexNamespace)
                     {
                         Name = "pointer", NodeType = "ApiToken",
                         Content = new ApiTokenIndex { TokenHash = Hash, TokenPath = target },
                     },
                     new MeshNode("cccccccccccc", ApiTokenVerdict.IndexNamespace)
                     {
                         Name = "mixed", NodeType = "ApiToken", Content = raw,
                     },
                 })
            await Access.RunAsSystem(() => NodeFactory.CreateNode(node))
                .Should().Within(Budget).Emit($"seed {node.Path}", ct);

        var result = await TokenPrincipalAuditing.Sweep(Mesh).Should().Within(Budget).Emit("the sweep must answer", ct);
        result.Mismatches.Select(m => m.Path).Should().Contain(target,
            "the verdict authenticates an indexed, token-typed target as a credential naming System");
        result.Mismatches.Select(m => m.Path).Should().NotContain($"{ApiTokenVerdict.IndexNamespace}/dddddddddddd",
            "the control: the pointer itself is not a credential");
    }

    /// <summary>
    /// 🛡️ #8950: a listing never returns a node at a SATELLITE path (<c>_Comment</c>, <c>_Thread</c>, …)
    /// to a query that does not target satellites, but the verdict follows an index row's
    /// <c>TokenPath</c> wherever it points. So a token record there must be read by path and judged,
    /// or the audit reports Complete over a credential it never saw. The control: the listings alone
    /// do not return it (that is the gap the by-path read closes).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AnIndexedTargetAtASatellitePath_IsReadByPathAndJudged()
    {
        var ct = TestContext.Current.CancellationToken;
        var target = $"{Alice}/_Comment/stray";
        foreach (var node in new[]
                 {
                     Token("stray", $"{Alice}/_Comment", Bob),
                     new MeshNode("eeeeeeeeeeee", ApiTokenVerdict.IndexNamespace)
                     {
                         Name = "satellite-pointer", NodeType = "ApiToken",
                         Content = new ApiTokenIndex { TokenHash = Hash, TokenPath = target },
                     },
                 })
            await Access.RunAsSystem(() => NodeFactory.CreateNode(node))
                .Should().Within(Budget).Emit($"seed {node.Path}", ct);

        var listing = await Access.RunAsSystem(() => MeshQuery.Query<MeshNode>(
                MeshQueryRequest.FromQuery("nodeType:ApiToken partitions:all"))
                .Where(c => c.ChangeType == QueryChangeType.Initial))
            .Should().Within(Budget).Emit("the listing must answer", ct);
        listing.Items.Select(n => n.Path).Should().NotContain(target,
            "the control: a type listing does not return a satellite-path node — the audit cannot rely on it");

        var result = await TokenPrincipalAuditing.Sweep(Mesh).Should().Within(Budget).Emit("the sweep must answer", ct);
        result.Mismatches.Select(m => m.Path).Should().Contain(target,
            "the verdict follows the index to the satellite record, so the audit judges it too");
        (result.Incomplete ?? "").Should().NotContain("could not be read by path",
            "the by-path read answered, so it is no gap (the in-memory store reports no partitions, so Complete itself is not asserted here)");
    }

    /// <summary>
    /// #8950 (review): a DANGLING index row — its <c>TokenPath</c> names a record that no longer
    /// exists — reads as ABSENT by path, exactly as the verdict reads it ("Token not found"), so it
    /// is neither judged nor a gap. Were it a fault, every later sweep would stay incomplete until
    /// the row was cleaned.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ADanglingIndexRow_ReadsAbsent_AndIsNoGap()
    {
        var ct = TestContext.Current.CancellationToken;
        var target = $"{Alice}/_Comment/gone";
        await Access.RunAsSystem(() => NodeFactory.CreateNode(
                new MeshNode("dddddddddddd", ApiTokenVerdict.IndexNamespace)
                {
                    Name = "dangling-pointer", NodeType = "ApiToken",
                    Content = new ApiTokenIndex { TokenHash = Hash, TokenPath = target },
                }))
            .Should().Within(Budget).Emit("seed the dangling index row", ct);

        var result = await TokenPrincipalAuditing.Sweep(Mesh).Should().Within(Budget).Emit("the sweep must answer", ct);
        result.Mismatches.Select(m => m.Path).Should().NotContain(target, "an absent record is nothing to judge");
        (result.Incomplete ?? "").Should().NotContain("could not be read by path",
            "an absent target is an ANSWER (as the verdict's 'Token not found'), never a gap");
    }

    /// <summary>
    /// A request found at Running when its hub activates was interrupted — the activation that ran it
    /// is gone — so it is closed as Failed instead of reading Running forever (review of #7619).
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task ARequestFoundRunningOnActivation_IsClosedAsFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        await Access.RunAsSystem(() => NodeFactory.CreateNode(new MeshNode("interrupted", TokenPrincipalAudit.Namespace)
            {
                Name = "interrupted", NodeType = TokenPrincipalAudit.NodeType,
                Content = new TokenPrincipalAudit { Reason = "test", Status = TokenPrincipalAuditStatus.Running, RequestedBy = PlatformAdmin },
            }))
            .Should().Within(Budget).Emit("seed the interrupted request", ct);

        var settled = await Settled("interrupted", ct);
        settled.Status.Should().Be(TokenPrincipalAuditStatus.Failed);
        settled.Error.Should().Contain("interrupted");
        settled.Mismatches.Should().BeEmpty("an interrupted run claims nothing");
    }

    /// <summary>The request, created by <paramref name="creator"/> as themselves, then read until it settles.</summary>
    private async Task<TokenPrincipalAudit> Request(string id, string creator, CancellationToken ct)
    {
        Access.SetContext(new AccessContext { ObjectId = creator, Name = creator });
        await NodeFactory.CreateNode(new MeshNode(id, TokenPrincipalAudit.Namespace)
            {
                Name = id, NodeType = TokenPrincipalAudit.NodeType,
                Content = new TokenPrincipalAudit { Reason = "test" },
            })
            .Should().Within(Budget).Emit("the request must exist", ct);
        return await Settled(id, ct);
    }

    private Task<TokenPrincipalAudit> Settled(string id, CancellationToken ct) =>
        Access.RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream($"{TokenPrincipalAudit.Namespace}/{id}"))
            .Select(n => n?.ContentAs<TokenPrincipalAudit>(Mesh.JsonSerializerOptions))
            .Where(c => c?.Status is TokenPrincipalAuditStatus.Done or TokenPrincipalAuditStatus.Refused or TokenPrincipalAuditStatus.Failed)
            .Select(c => c!)
            .Should().Within(Budget).Emit("the request must settle", ct);

    /// <summary>
    /// The audit judges a principal the way the verdict does (review of #7619): the LOCATION is classified
    /// before its principal is read, a principal is never a path, and a case variant of System is System.
    /// Each record below authenticates as nobody under <see cref="ApiTokenVerdict.IsBoundToItsLocation"/>,
    /// so the audit must list it. A prefix test on the principal alone passed the first three, and an
    /// ordinal System test missed the fourth's <c>NamesSystem</c>. The bound records are the controls.
    /// </summary>
    [Fact]
    public void TheJudgement_ClassifiesTheLocationFirst_AndReadsSystemAsThePlatformDoes()
    {
        var options = Mesh.JsonSerializerOptions;
        TokenPrincipalMismatch? Judge(MeshNode node) => TokenPrincipalAuditing.Judge(node, options);

        Judge(Token("x", ServiceIdentity.TokenNamespace(Service), "Admin") with { CreatedBy = WellKnownUsers.System })
            .Should().NotBeNull("a service token namespace never authenticates its partition's name");
        Judge(Token("x", $"User/{Alice}/ApiToken", "User") with { CreatedBy = WellKnownUsers.System })
            .Should().NotBeNull("the pre-migration layout authenticates its second segment, never 'User'");
        Judge(Token("x", $"{Alice}/ApiToken", $"{Alice}/ApiToken") with { CreatedBy = WellKnownUsers.System })
            .Should().NotBeNull("a principal is an id, never a path");

        var variant = Judge(Token("x", $"{Alice}/ApiToken", "System-Security") with { CreatedBy = WellKnownUsers.System });
        variant.Should().NotBeNull("a case variant of System is System to every consumer of the identity");
        variant!.Findings.Should().Contain(TokenPrincipalFinding.NamesSystem);

        Judge(Token("x", $"{Alice}/ApiToken", Alice) with { CreatedBy = Alice })
            .Should().BeNull("the control: a person's token in their own partition is bound");
        Judge(Token("x", ServiceIdentity.TokenNamespace(Service), Service, ServiceIdentity.PathFor(Service))
                with { CreatedBy = WellKnownUsers.System })
            .Should().BeNull("the control: a service's token in its own token namespace is bound");
    }
}
