using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Security;

/// <summary>
/// Refuses a write of a <see cref="GroupMembership"/> (<see cref="GroupMembership.Member"/>) or an
/// <see cref="AccessAssignment"/> (<see cref="AccessAssignment.AccessObject"/>) whose SUBJECT does
/// not exist under EXACTLY that id: when a subject exists under a case- or whitespace-variant of it,
/// the refusal names that id, so the refusal is the repair instruction; when a GROUP path or a
/// SERVICE principal does not exist at all, the refusal says so.
///
/// <para><b>The incident this closes.</b> A global administrator added a person to a group over
/// MCP <c>create</c> with <c>content.member: "MaxMuster"</c>; the account's id is
/// <c>maxmuster</c>. The write was ACCEPTED, and the person silently got nothing: the permission
/// fold (<c>PermissionEvaluator.ResolveUserGroups</c> for memberships, <c>ComputeScopeRoles</c> for
/// grants) matches subjects ORDINALLY, so a membership or grant naming a subject that no caller's
/// id ever equals is a row that confers nothing, forever, and nothing anywhere errors. The
/// evaluator's ordinal matching is deliberate and security-sensitive; this guard does not touch it.
/// It moves the failure to the ADD, where the person writing can still act on it.</para>
///
/// <para><b>Refuse, never rewrite.</b> An <see cref="INodeValidator"/> cannot change the node, and
/// a silent canonicalisation would hide a typo that might as easily name the WRONG person
/// (<c>JRoe</c> vs <c>jroe2</c>). A refusal that names the id that does exist is one round-trip for
/// the caller and leaves the decision with them.</para>
///
/// <para><b>It judges a CHANGE, never a state</b> — the same rule as
/// <see cref="DanglingNodeTypeValidator"/> and <see cref="IconMarkupValidator"/>. An update that
/// leaves the subject as stored passes even when the stored subject is already wrong, so an
/// existing bad row stays editable, and the update that CORRECTS it (to an existing id) passes
/// too.</para>
///
/// <para><b>Subjects that always pass, without a probe:</b></para>
/// <list type="bullet">
/// <item>the well-known subjects <see cref="WellKnownUsers.Anonymous"/>,
/// <see cref="WellKnownUsers.Public"/> and <see cref="WellKnownUsers.System"/> — they are never
/// nodes. A case variant of one of them (<c>public</c>) is refused, naming the exact spelling,
/// because the fold would match it no better than a mistyped user id;</item>
/// <item>the CALLER's own authenticated id (<see cref="AccessContext.ObjectId"/>, ordinal): it is,
/// by construction, the very string the fold matches that caller with — a self-grant, a
/// self-subscription, a creator's own membership;</item>
/// <item>an empty subject — it names nobody and was never the incident's shape; refusing it would
/// break a form that creates a grant before its subject is picked. It passes with an advisory and
/// a log line, like a not-yet-existing account id, so the confers-nothing row is visible.</item>
/// </list>
///
/// <para><b>Writers that are exempt:</b> the system identity (<see cref="WellKnownUsers.System"/> —
/// every <c>ImpersonateAsSystem</c> writer), a hub credential, and a write with no access context.
/// Those are the platform's own writers, and they are where a subject that does not exist YET is
/// legitimate: deployment-declared grants (<c>DeclaredAccessGrants</c>), the installer, GitSync
/// imports, the partition-bootstrap and logon repairs, and the invite continuations
/// (<c>EventSubscriptionRunner</c>), which run as System. A person — and an agent acting for one —
/// writes under their own identity, and that is the write this guard holds to the rule. The same
/// exemption, for the same reason, as <c>CreatableTypesCreationValidator</c>.</para>
///
/// <para><b>The one absence that is accepted — a person's account id that does not exist YET</b>
/// (one segment, not <c>svc-</c>, no stray whitespace, and no case variant of it exists either).
/// Measured producers write exactly that under the CALLER's identity, legitimately: an HR onboarding
/// grant for an employee who has not signed in yet (MeshWeaver.Plugins TimeTracking), an expense
/// approver named in a workspace's configuration (Expenses). Refusing it would break them, and
/// nothing about the write is a typo the guard can see. So it passes with an advisory
/// (<see cref="NodeValidationResult.ValidWithWarning"/>, logged), while a group or service principal
/// — which only ever comes into being by a write, and so is created FIRST — must exist. The
/// incident's shape (the account exists under another case) is refused either way.</para>
///
/// <para><b>Everything else is probed:</b> the subject itself (a user root node, a <c>Group</c>
/// node path, any node at that exact path), the trimmed and lower-cased variants (to find the id
/// that DOES exist), and, for a service principal id (<see cref="ServiceIdentity.ObjectIdPrefix"/>),
/// its <see cref="ServiceIdentity.PathFor">record</see>. The probe is
/// <see cref="IStorageAdapter.ReadMany"/> (repair-free — <see cref="IStorageAdapter.Read"/> can
/// write a legacy partition root on a ONE-SEGMENT miss, which every user id is) issued once PER
/// candidate, because the persistence service de-duplicates a batch case-insensitively and a
/// case-sensitive backend would then answer only one spelling; then the served static nodes. A
/// probe that found nothing is confirmed with <see cref="IStorageAdapter.Exists"/> before it is
/// called absence, and a probe that faults or completes without an answer is
/// <see cref="NodeValidationResult.Unavailable"/> — never "does not exist".</para>
///
/// <para>Not an <see cref="IOwnerEnforcedNodeValidator"/>: this is app integrity, not permission,
/// and it must surface to the caller BEFORE the write. Doc: <c>Doc/Architecture/GrantingAccess</c>
/// → <i>The subject must exist exactly</i>.</para>
/// </summary>
public sealed class AccessSubjectExistenceValidator : INodeValidator
{
    private readonly IMessageHub _hub;
    private readonly ILogger<AccessSubjectExistenceValidator> _logger;

    /// <summary>
    /// Initializes the subject-existence guard.
    /// </summary>
    /// <param name="hub">The hub whose storage adapter and static-node providers answer the
    /// existence question.</param>
    /// <param name="logger">The logger used to record refusals and probe faults.</param>
    public AccessSubjectExistenceValidator(IMessageHub hub, ILogger<AccessSubjectExistenceValidator> logger)
    {
        _hub = hub;
        _logger = logger;
        _storage = () => hub.ServiceProvider.GetService<IStorageAdapter>();
    }

    /// <summary>
    /// Test seam: the same guard answering from <paramref name="storage"/> instead of the hub's
    /// storage adapter, so a FAULTED and a SILENT probe can be pinned without a broken mesh.
    /// </summary>
    /// <param name="hub">The hub whose static-node providers and serializer options are used.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="storage">The storage adapter the probe reads.</param>
    internal AccessSubjectExistenceValidator(
        IMessageHub hub, ILogger<AccessSubjectExistenceValidator> logger, IStorageAdapter storage)
    {
        _hub = hub;
        _logger = logger;
        _storage = () => storage;
    }

    private readonly Func<IStorageAdapter?> _storage;

    /// <summary>Create and Update — the two writes that can introduce a subject.</summary>
    public IReadOnlyCollection<NodeOperation> SupportedOperations =>
        [NodeOperation.Create, NodeOperation.Update];

    /// <summary>
    /// Validates a write of a membership or grant, refusing it when its subject does not exist
    /// under exactly the id written.
    /// </summary>
    /// <param name="context">The validation context.</param>
    /// <returns>An observable emitting the single verdict.</returns>
    public IObservable<NodeValidationResult> Validate(NodeValidationContext context)
    {
        var node = context.Node;
        if (SubjectField(node.NodeType) is not { } field)
            return Observable.Return(NodeValidationResult.Valid());

        var subject = SubjectOf(node, _hub);

        // A CHANGE, never a state: the stored subject round-tripped is not a new write of it.
        if (context.Operation == NodeOperation.Update
            && context.ExistingNode is { } existing
            && string.Equals(SubjectOf(existing, _hub) ?? "", subject ?? "", StringComparison.Ordinal))
            return Observable.Return(NodeValidationResult.Valid());

        if (IsPlatformWriter(context.AccessContext))
            return Observable.Return(NodeValidationResult.Valid());

        // An empty subject names nobody, so the row confers nothing — but refusing it would break a
        // form that writes the row before its subject is picked. Visible, not refused.
        if (string.IsNullOrEmpty(subject))
            return Observable.Return(AcceptEmpty(node, field));

        if (WellKnownSubjects.Contains(subject))
            return Observable.Return(NodeValidationResult.Valid());
        if (WellKnownSubjects.FirstOrDefault(w => string.Equals(w, subject.Trim(), StringComparison.OrdinalIgnoreCase))
            is { } wellKnown)
            return Observable.Return(Refuse(node, field, subject, wellKnown));

        if (string.Equals(context.AccessContext?.ObjectId, subject, StringComparison.Ordinal))
            return Observable.Return(NodeValidationResult.Valid());

        return Observable.Defer(() => Probe(subject))
            .Select(verdict => verdict.Kind switch
            {
                SubjectKind.Exact => NodeValidationResult.Valid(),
                SubjectKind.Unanswered => NodeValidationResult.Unavailable(
                    ProbeFailedMessage(node.Path, field, subject,
                        "the existence probe completed without producing an answer")),
                SubjectKind.Absent when IsFutureAccountId(subject) => AcceptPending(node, field, subject),
                _ => Refuse(node, field, subject, verdict.Suggestion),
            })
            .Catch((Exception ex) =>
            {
                _logger.LogWarning(ex,
                    "AccessSubjectGuard: the existence probe for subject '{Subject}' faulted while "
                    + "validating '{Path}'; refusing as unavailable rather than guessing.",
                    subject, node.Path);
                return Observable.Return(NodeValidationResult.Unavailable(
                    ProbeFailedMessage(node.Path, field, subject, ex.Message)));
            });
    }

    /// <summary>
    /// Whether <paramref name="subject"/> has the shape of a PERSON's account id — one path segment,
    /// not a service principal, no surrounding whitespace — and so could still come into being by
    /// that person signing in. Only such a subject may be written before it exists: a group or a
    /// service principal is created by a write, so it is created FIRST, and a subject with stray
    /// whitespace can never be anyone's id.
    /// </summary>
    /// <param name="subject">The subject as written.</param>
    /// <returns>True for a plausible not-yet-existing account id.</returns>
    public static bool IsFutureAccountId(string subject) =>
        subject.Length > 0
        && string.Equals(subject, subject.Trim(), StringComparison.Ordinal)
        && !subject.Contains('/')
        && !ServiceIdentity.IsServiceObjectId(subject);

    private NodeValidationResult AcceptEmpty(MeshNode node, string field)
    {
        _logger.LogInformation(
            "AccessSubjectGuard: {NodeType} '{Path}' names no subject ({Field} is empty) — accepted; it "
            + "confers nothing until a subject is set.",
            node.NodeType, node.Path, field);
        return NodeValidationResult.ValidWithWarning(
            $"{field} on '{node.Path}' is empty: the row grants nothing to anyone until a subject is set.");
    }

    private NodeValidationResult AcceptPending(MeshNode node, string field, string subject)
    {
        _logger.LogInformation(
            "AccessSubjectGuard: {NodeType} '{Path}' names {Field} '{Subject}', which is no account yet "
            + "(nor any case variant of one) — accepted as a pre-provisioned subject; it confers "
            + "nothing until an account with exactly this id exists.",
            node.NodeType, node.Path, field, subject);
        return NodeValidationResult.ValidWithWarning(PendingMessage(node.Path, field, subject));
    }

    /// <summary>
    /// The advisory carried by an accepted write naming an account id that does not exist yet.
    /// </summary>
    /// <param name="path">The membership or grant being written.</param>
    /// <param name="field">The content field naming the subject.</param>
    /// <param name="subject">The subject as written.</param>
    /// <returns>The advisory text.</returns>
    public static string PendingMessage(string path, string field, string subject) =>
        $"No account '{subject}' exists yet: {field} '{subject}' on '{path}' grants nothing until a "
        + "person signs in with exactly this id. To add someone who has no account yet, prefer an "
        + "invitation, which binds to the account they actually create.";

    /// <summary>
    /// The three subjects that are never nodes and that the fold matches by name.
    /// </summary>
    public static readonly ImmutableHashSet<string> WellKnownSubjects =
        ImmutableHashSet.Create(StringComparer.Ordinal,
            WellKnownUsers.Anonymous, WellKnownUsers.Public, WellKnownUsers.System);

    /// <summary>
    /// The content field that names the subject for <paramref name="nodeType"/>, or <c>null</c>
    /// when the type carries no subject this guard judges.
    /// </summary>
    /// <param name="nodeType">The node's type.</param>
    /// <returns><c>member</c>, <c>accessObject</c>, or <c>null</c>.</returns>
    public static string? SubjectField(string? nodeType) =>
        string.Equals(nodeType, GroupMembershipNodeType.NodeType, StringComparison.OrdinalIgnoreCase)
            ? "member"
            : string.Equals(nodeType, AccessAssignmentNodeType.NodeType, StringComparison.OrdinalIgnoreCase)
                ? "accessObject"
                : null;

    /// <summary>
    /// The subject a membership or grant names, read in whatever shape the content arrives
    /// (typed, <c>JsonElement</c>, <c>JsonObject</c>); <c>null</c> for any other node.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="hub">The hub whose serializer options read the content.</param>
    /// <returns>The subject, or <c>null</c>.</returns>
    public static string? SubjectOf(MeshNode? node, IMessageHub hub)
    {
        if (node is null)
            return null;
        var options = hub.JsonSerializerOptions;
        return SubjectField(node.NodeType) switch
        {
            "member" => node.ContentAs<GroupMembership>(options)?.Member,
            "accessObject" => node.ContentAs<AccessAssignment>(options)?.AccessObject,
            _ => null,
        };
    }

    /// <summary>
    /// The platform's own writers: the system identity, a hub credential, and a write with no
    /// access context — see the class remarks for why those are where a not-yet-existing subject
    /// is legitimate.
    /// </summary>
    /// <param name="accessContext">The writing identity.</param>
    /// <returns>True when the write is exempt.</returns>
    public static bool IsPlatformWriter(AccessContext? accessContext) =>
        accessContext is null
        || accessContext.IsHub
        || string.Equals(accessContext.ObjectId, WellKnownUsers.System, StringComparison.Ordinal);

    /// <summary>What the probe established.</summary>
    private enum SubjectKind
    {
        /// <summary>A node sits at exactly the subject's path.</summary>
        Exact,
        /// <summary>A node sits at a case/whitespace variant only.</summary>
        NearMiss,
        /// <summary>Nothing sits at the subject or any variant.</summary>
        Absent,
        /// <summary>The probe completed without an answer.</summary>
        Unanswered,
    }

    /// <summary>The probe's verdict, with the id that does exist for a near miss.</summary>
    /// <param name="Kind">What the probe established.</param>
    /// <param name="Suggestion">The id that does exist, for a near miss.</param>
    private sealed record SubjectVerdict(SubjectKind Kind, string? Suggestion = null)
    {
        public static readonly SubjectVerdict Exact = new(SubjectKind.Exact);
        public static readonly SubjectVerdict Absent = new(SubjectKind.Absent);
        public static readonly SubjectVerdict Unanswered = new(SubjectKind.Unanswered);
    }

    /// <summary>
    /// The paths that would prove <paramref name="subject"/> — or a case variant of it — exists:
    /// the subject, its trimmed and lower-cased forms, and a service principal's record for each.
    /// </summary>
    private static ImmutableArray<(string Path, string SubjectId)> Candidates(string subject)
    {
        var trimmed = subject.Trim();
        var ids = new[] { subject, trimmed, trimmed.ToLowerInvariant() }
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal);
        var builder = ImmutableArray.CreateBuilder<(string, string)>();
        foreach (var id in ids)
        {
            builder.Add((id, id));
            if (ServiceIdentity.IsServiceObjectId(id))
                builder.Add((ServiceIdentity.PathFor(id), id));
        }
        return builder.ToImmutable();
    }

    private IObservable<SubjectVerdict> Probe(string subject)
    {
        var candidates = Candidates(subject);
        var services = _hub.ServiceProvider;
        var persistence = _storage();
        var options = _hub.JsonSerializerOptions;

        // One ReadMany PER candidate path — never one batch: PersistenceService.ReadMany folds a
        // batch through an OrdinalIgnoreCase set, so "MaxMuster" and "maxmuster" would collapse into
        // one probe, and a case-sensitive backend would then answer only the spelling that survived.
        var stored = persistence is null
            ? Observable.Return(ImmutableList<MeshNode>.Empty)
            : candidates
                .Select(c => Observable.Defer(() => persistence.ReadMany([c.Path], options)))
                .Concat()
                .Where(n => !string.IsNullOrEmpty(n.Path))
                .Aggregate(ImmutableList<MeshNode>.Empty, (list, n) => list.Add(n));

        return stored.SelectMany(rows =>
        {
            var found = rows
                .Concat(candidates
                    .Select(c => services.FindServedStaticNode(c.Path))
                    .OfType<MeshNode>())
                .Select(n => n.Path)
                .ToImmutableArray();

            // Exact: a node sits at the subject's own path (or at its service record's).
            var exactPaths = candidates
                .Where(c => string.Equals(c.SubjectId, subject, StringComparison.Ordinal))
                .Select(c => c.Path);
            if (found.Any(p => exactPaths.Contains(p, StringComparer.Ordinal)))
                return Observable.Return(SubjectVerdict.Exact);

            // Near miss: a node sits at a case/whitespace variant — name the id that exists.
            if (found.FirstOrDefault(p => !string.IsNullOrEmpty(p)) is { } nearPath)
                return Observable.Return(new SubjectVerdict(SubjectKind.NearMiss, SubjectIdOf(nearPath)));

            // Nothing answered. ReadMany omits what it cannot produce, so "absent" and "unanswered"
            // look alike here — confirm with Exists, the predicate the create path has always used,
            // and keep a completion without an answer apart from "no".
            if (persistence is null)
                return Observable.Return(SubjectVerdict.Absent);
            return Observable.Defer(() => persistence.Exists(subject))
                .Take(1)
                .Select(exists => exists ? SubjectVerdict.Exact : SubjectVerdict.Absent)
                .DefaultIfEmpty(SubjectVerdict.Unanswered);
        });
    }

    /// <summary>A probed path back to the subject id it proves: a service record path → its id.</summary>
    private static string SubjectIdOf(string path) =>
        path.StartsWith(ServiceIdentity.Namespace + "/", StringComparison.OrdinalIgnoreCase)
            ? path[(ServiceIdentity.Namespace.Length + 1)..]
            : path;

    private NodeValidationResult Refuse(MeshNode node, string field, string subject, string? suggestion)
    {
        _logger.LogWarning(
            "AccessSubjectGuard: refused {NodeType} '{Path}' — {Field} '{Subject}' names no existing "
            + "account or group{Suggestion}.",
            node.NodeType, node.Path, field, subject,
            suggestion is null ? "" : $" (did you mean '{suggestion}'?)");
        return NodeValidationResult.Invalid(RefusalMessage(node.Path, field, subject, suggestion));
    }

    /// <summary>
    /// The refusal: names the subject, says why the write would confer nothing, and — when a subject
    /// exists under a case variant — names the id to write instead.
    /// </summary>
    /// <param name="path">The membership or grant being written.</param>
    /// <param name="field">The content field naming the subject.</param>
    /// <param name="subject">The subject as written.</param>
    /// <param name="suggestion">The id that does exist, or <c>null</c>.</param>
    /// <returns>The refusal text.</returns>
    public static string RefusalMessage(string path, string field, string subject, string? suggestion) =>
        suggestion is not null
            ? $"No account or group '{subject}' — did you mean '{suggestion}'? Refusing to write "
              + $"{field} '{subject}' on '{path}': subjects are matched EXACTLY (case-sensitive), so "
              + "this would grant nothing to anyone. Write the id exactly as it exists."
            : $"No account or group '{subject}' exists — refusing to write {field} '{subject}' on "
              + $"'{path}': a membership or grant naming a subject that does not exist grants nothing "
              + "to anyone. Name an existing user id (exactly as stored) or a group path; to add a "
              + "person who has no account yet, invite them instead.";

    /// <summary>
    /// The non-verdict: the probe could not answer. Says plainly that this is NOT "the subject does
    /// not exist", so nobody goes off creating an account on the strength of it.
    /// </summary>
    /// <param name="path">The membership or grant being written.</param>
    /// <param name="field">The content field naming the subject.</param>
    /// <param name="subject">The subject as written.</param>
    /// <param name="reason">Why the probe did not answer.</param>
    /// <returns>The refusal text.</returns>
    public static string ProbeFailedMessage(string path, string field, string subject, string reason) =>
        $"Could not verify that '{subject}' exists, so the write of {field} on '{path}' was refused "
        + $"rather than risk a membership or grant that confers nothing: {reason}. This is NOT "
        + "'the subject does not exist' — retry shortly.";
}
