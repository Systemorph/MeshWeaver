using System.Collections.Immutable;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using MeshWeaver.Messaging.Security;

namespace MeshWeaver.Mesh;

/// <summary>
/// Request to create a new MeshNode in the catalog.
/// The node will be created with Transient state until the hub confirms.
/// Permission checked depends on node type: Thread/ThreadMessage → Thread,
/// Comment → Comment, everything else → Create.
/// </summary>
/// <param name="Node">The MeshNode to create</param>
[CreateNodePermission]
public record CreateNodeRequest(MeshNode Node)
    : IRequest<CreateNodeResponse>, IDiagnosticKeyed, IDetachedResponseContinuation
{
    /// <summary>
    /// The path of the node being created — so a bulk fan-out (N creates for N DISTINCT paths from
    /// one importer to the mesh hub) is told apart from ONE create retried in a loop. Both the
    /// pending-callback diagnostic and the ingestion storm breaker key on it; without it the whole
    /// fan-out is one bucket and the breaker drops it. See <see cref="IDiagnosticKeyed"/>.
    /// </summary>
    string IDiagnosticKeyed.DiagnosticKey => Node is { } node ? node.Path : string.Empty;

    /// <summary>
    /// The user or system requesting the creation.
    /// </summary>
    public string? CreatedBy { get; init; }

    /// <summary>
    /// 🚨 The STORED node whose authorship this create carries over — set by the copy leg of a
    /// MOVE (<see cref="CopyNodeRequest.PreserveAuthorship"/>, issue #3263) and by nothing else.
    ///
    /// <para>A person or service never chooses the author stamps of a node it creates: the stamps
    /// on the incoming node are replaced by the requester (<c>RequestIdentity.Author</c>), because
    /// <c>CreatedBy</c> is what owner-scoped work impersonates (<c>AccessContextScope.FromNode</c>)
    /// and what control planes read as "who asked". A relocation is the one exception, and it is
    /// granted here the way <c>CopyNodeRequest</c> grants it: the requester must hold Delete on
    /// the source's namespace (the entitlement a move of it requires), and the four stamps are then
    /// read from STORAGE at this path, never taken from the message. A caller who holds that could
    /// have moved the node anyway, so this grants nothing new.</para>
    /// </summary>
    public string? AuthorshipFrom { get; init; }

    /// <summary>
    /// The running copy this create belongs to; set by the copy itself (MeshWeaver#10467), <c>null</c> on
    /// every other create. When that copy gives up before this create has started to write, the create is
    /// withdrawn: it writes nothing and is answered <see cref="NodeCreationRejectionReason.Unavailable"/>.
    /// It decides nothing else, and grants nothing.
    /// </summary>
    public string? CopyGroup { get; init; }

    /// <summary>
    /// Optional initialization payload forwarded to the newly-created node's hub
    /// after persistence succeeds. Lets a single CreateNodeRequest atomically
    /// create the node AND queue the first message of work for it — e.g. a
    /// Thread's first <c>ThreadInput.AppendUserInput</c> —
    /// without a second client round-trip. The mesh hub posts <c>Argument</c>
    /// fire-and-forget to the new node's address with the original requester's
    /// AccessContext; the target hub processes it through its normal handler
    /// pipeline (including its own permission check).
    /// </summary>
    public object? Argument { get; init; }

    /// <summary>
    /// Set by the platform's pending-write recovery (<see cref="PendingWriteRecovery"/>, #7380) on the
    /// ONE re-issue of a create that was refused because the store could not be reached. A create
    /// carrying it that is refused as unavailable AGAIN is not recorded as a pending write a second
    /// time: the recovery reports it by name and drops it, so a pending write is never retried for
    /// ever. Setting it on any other create only opts that create out of being re-issued.
    /// </summary>
    public bool ReissuedAfterUnavailable { get; init; }
}

/// <summary>
/// Response for node creation request.
/// </summary>
/// <param name="Node">The created node (with updated State) or null if failed</param>
public record CreateNodeResponse(MeshNode? Node)
{
    /// <summary>
    /// Inline <see cref="Data.ActivityLog"/> — creation is synchronous, so by the
    /// time the response lands the activity is complete. Carries validator
    /// decisions, persist outcome, access-control messages.
    ///
    /// <para>🚨 <b>Non-null does NOT mean localizable</b> (#4507). <see cref="FailWith"/> attaches a
    /// transcript for every refusal it is given, INCLUDING a <see cref="LocalizableText.Verbatim"/>
    /// one — upstream words this process did not author, which are just as worth showing and simply
    /// render the same in every language. The localizable ones are those whose
    /// <see cref="LogMessage.MessageKey"/> is set, which is exactly the test
    /// <c>NodeCreationFailure.ToException</c> applies before stamping the refusal on the exception.
    /// A reader that needs the distinction asks the message, never the presence of this log.</para>
    /// </summary>
    public ActivityLog? Log { get; init; }

    /// <summary>
    /// Error message if the creation failed.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Indicates if the creation was successful.
    /// </summary>
    public bool Success => Error == null && Node != null;

    /// <summary>
    /// The rejection reason if the node was rejected.
    /// </summary>
    public NodeCreationRejectionReason? RejectionReason { get; init; }

    /// <summary>
    /// 🚨 Structured failure payload for the CREATE leg — the exact counterpart of
    /// <see cref="PatchDataResponse.NodeError"/> on the UPDATE leg, added for #3510.
    ///
    /// <para><b>Why <see cref="RejectionReason"/> could not carry it.</b>
    /// <see cref="NodeCreationRejectionReason"/> says why a create was REFUSED — a verdict about
    /// the request. <see cref="MeshNodeErrorCode.OwnerDisposing"/> says something different in
    /// kind: the activation that was handling the create went away, so there is no verdict about
    /// the request at all and a retry against the fresh activation is meaningful. That distinction
    /// is the whole content of the code, and the update leg has carried it since #3499; folding it
    /// into a rejection reason would have told the caller its request had been judged.</para>
    ///
    /// <para><b>Populated alongside <see cref="Error"/>, never instead of it</b>, exactly as on the
    /// patch leg: <see cref="Error"/> is filled from <see cref="MeshNodeError.Message"/> so a
    /// string-only caller keeps working, while a caller that can act on the code switches on it.
    /// It also survives the translation to an exception — <c>NodeCreationFailure.ToException</c>
    /// stamps it on <see cref="Exception.Data"/> under
    /// <see cref="NodeCreationFailure.NodeErrorKey"/>, so the sanctioned
    /// <c>IMeshService.CreateNode</c> surface, whose failure IS an exception, does not lose the
    /// code on the way out.</para>
    ///
    /// <para><c>null</c> on success and on every ordinary refusal — a create that was judged has a
    /// <see cref="RejectionReason"/>, not a node error.</para>
    /// </summary>
    public MeshNodeError? NodeError { get; init; }

    /// <summary>
    /// Creates a successful response with the created node.
    /// </summary>
    public static CreateNodeResponse Ok(MeshNode node) => new(node);

    /// <summary>
    /// Creates a failed response with an error message.
    ///
    /// <para>🚨 The refusal it carries is UNKEYED and travels on no transcript, so <see cref="Log"/>
    /// stays null and no viewer can read it in their own language. Reach for <see cref="FailWith"/>
    /// for any sentence composed inside the create legs; this one remains for callers outside them
    /// that only need a failed response shape.</para>
    /// </summary>
    public static CreateNodeResponse Fail(string error, NodeCreationRejectionReason reason = NodeCreationRejectionReason.Unknown)
        => new((MeshNode?)null) { Error = error, RejectionReason = reason };

    /// <summary>
    /// The refusal a viewer can actually READ (#4507): <see cref="Error"/> keeps the English wire
    /// value byte-for-byte, and <see cref="Log"/> carries the same sentence as a
    /// <c>LogMessage</c> which — when <paramref name="refusal"/> is keyed — resolves in the
    /// reader's language at render time.
    ///
    /// <para><b>Why the two halves, rather than localizing <see cref="Error"/> in place.</b>
    /// <see cref="Error"/> is a wire field: every consumer in <c>src/</c> is a service that folds it
    /// into an exception message or a log line (<c>PackageInstaller</c>, <c>ModuleDiscoveryService</c>,
    /// <c>GitHubSyncService</c>, <c>StaticRepoImporter</c>, <c>NodeCopyHelper</c>, and
    /// <c>NodeCreationFailure.ToException</c> itself). Translating it would put German into logs a
    /// reader greps in English — the identical decision the UPSERT leg records on
    /// <c>CreateOrUpdateNodeResponse.Error</c>, and the reason that leg's localized surface is its
    /// ActivityLog too. This gives the CREATE leg the transcript that note named as the follow-up.</para>
    ///
    /// <para>🚨 <b>A distinct NAME, not an overload of <see cref="Fail(string,NodeCreationRejectionReason)"/>.</b>
    /// A same-arity sibling would make <c>Fail(null, …)</c> ambiguous at every existing call site
    /// that spells the message as an untyped <c>null</c> — a SOURCE break in code this repo's
    /// compiler never sees, which is precisely the overload-ambiguity shape AGENTS.md lists among
    /// the break shapes no gate detects (raised in review on #4512).</para>
    /// </summary>
    /// <param name="refusal">The refusal — English plus, where this process authored the sentence,
    /// its catalog key.</param>
    /// <param name="reason">The typed rejection reason.</param>
    /// <returns>The failed response, with the refusal's transcript attached.</returns>
    public static CreateNodeResponse FailWith(
        LocalizableText refusal,
        NodeCreationRejectionReason reason = NodeCreationRejectionReason.Unknown)
        => new((MeshNode?)null)
        {
            Error = refusal.English,
            RejectionReason = reason,
            Log = NodeCreationFailure.Transcript("NodeCreation", refusal),
        };

}

/// <summary>
/// Reasons why a node creation request can be rejected.
/// </summary>
public enum NodeCreationRejectionReason
{
    /// <summary>
    /// Unknown or unspecified reason.
    /// </summary>
    Unknown,

    /// <summary>
    /// A node with the same path already exists.
    /// </summary>
    NodeAlreadyExists,

    /// <summary>
    /// The specified node type is invalid or not found.
    /// </summary>
    InvalidNodeType,

    /// <summary>
    /// The specified path is invalid.
    /// </summary>
    InvalidPath,

    /// <summary>
    /// Node content validation failed.
    /// </summary>
    ValidationFailed,

    /// <summary>
    /// The create was NOT evaluated: a check it depends on could not be established (#1446) —
    /// typically the security layer's grant/policy reads over the target's scope starving on a
    /// cross-silo activation that never answers.
    ///
    /// <para>🚨 An availability failure, not a verdict. Before this existed the create had no way to
    /// say so and simply sat Executing until the caller's <c>RequestTimeout</c> ended it, which
    /// reports the caller's impatience rather than the read that starved. Retrying is meaningful
    /// here in a way it never is for <see cref="ValidationFailed"/>.</para>
    /// </summary>
    Unavailable
}

/// <summary>
/// Request to create MANY new MeshNodes in one round-trip — the BULK sibling of
/// <see cref="CreateNodeRequest"/>, and the sanctioned batched path for callers that today fan
/// out one create request per node (a course install copies 50-250 nodes; each singular request
/// is its own mesh-hub round-trip plus a full per-node pipeline pass).
///
/// <para>Semantics, relative to N singular creates:</para>
/// <list type="bullet">
///   <item><b>Plain nodes only.</b> Satellites (any <c>_</c>-prefixed path segment) and
///     <c>AccessAssignment</c> nodes are REFUSED — their creation runs guards and side effects
///     that are deliberately per-node; send them through <see cref="CreateNodeRequest"/>.</item>
///   <item><b>Creates only.</b> A node whose path already exists is skipped and reported in
///     <see cref="CreateNodesResponse.Existing"/> — never overwritten, never confirmed
///     (no Transient→Active dance). Updates flow through the owning per-node hub's stream.</item>
///   <item><b>Validate-all, then write.</b> Every guard, validator (including RLS) and
///     type-existence probe runs for every node BEFORE anything is written; any failure fails
///     the whole request with <see cref="CreateNodesResponse.FailedPath"/> naming the offender
///     and NOTHING written.</item>
///   <item><b>Caller order is contract.</b> Nodes are written in request order (parents before
///     children is the caller's responsibility, exactly as with sequential singular creates)
///     and the change feed publishes <c>Created</c> per node in that same order, post-commit.</item>
/// </list>
/// </summary>
/// <param name="Nodes">The MeshNodes to create, in the order they must land.</param>
[CreateNodesPermission]
public record CreateNodesRequest(ImmutableList<MeshNode> Nodes)
    : IRequest<CreateNodesResponse>, IDetachedResponseContinuation
{
    /// <summary>
    /// The user or system requesting the creation — resolution identical to
    /// <see cref="CreateNodeRequest.CreatedBy"/>.
    /// </summary>
    public string? CreatedBy { get; init; }

    /// <summary>
    /// The <c>AccessAssignment</c> node type name. Named by literal here rather than by type so
    /// Mesh.Contract needs no dependency on the assembly that defines the type.
    /// </summary>
    public const string AccessAssignmentNodeType = "AccessAssignment";

    /// <summary>
    /// Why this node may NOT travel in a bulk create — or <c>null</c> when it may.
    ///
    /// <para>These ARE the handler's structural (phase 0) guards: it calls this, so there is exactly
    /// one statement of the rule. A caller that has to SPLIT a set into "what can go in one request"
    /// and "what must keep the per-node verb" — the static-repo importer does exactly that per write
    /// stage — asks this instead of re-deriving the rule, because a second copy drifts and the
    /// symptom would be a whole batch refused for a reason the caller thought it had excluded.</para>
    ///
    /// <para>Not covered here, because they are properties of a BATCH rather than of a node: a null
    /// entry and a duplicate path. The handler checks both itself.</para>
    /// </summary>
    /// <param name="node">The candidate node.</param>
    /// <returns>The refusal message and its reason, or <c>null</c> when the node is bulk-creatable.</returns>
    public static (string Error, NodeCreationRejectionReason Reason)? BulkRefusal(MeshNode node)
        => BulkRefusalText(node) is { } refusal ? (refusal.Error.English, refusal.Reason) : null;

    /// <summary>
    /// <see cref="BulkRefusal"/>'s answer with the catalog key beside the English, so the handler
    /// that REPORTS the refusal can render it in the viewer's language (#4507).
    ///
    /// <para>Same reason <c>AccessAssignmentGuard.ScopeRefusal</c> exists next to
    /// <c>IsScopeInvalid</c>: the rule is stated once, here, and the frame that finally speaks to a
    /// human is several hops away and cannot recover which branch fired. <see cref="BulkRefusal"/>
    /// stays as the string-only form for callers that only SPLIT a set (the static-repo importer)
    /// and never show the text.</para>
    /// </summary>
    /// <param name="node">The candidate node.</param>
    /// <returns>The keyed refusal and its reason, or <c>null</c> when the node is bulk-creatable.</returns>
    public static (LocalizableText Error, NodeCreationRejectionReason Reason)? BulkRefusalText(MeshNode node)
    {
        if (string.IsNullOrWhiteSpace(node.Id) || string.IsNullOrWhiteSpace(node.Path))
            return (LocalizableText.Keyed("Node path and Id must not be empty", EmptyPathOrIdKey),
                NodeCreationRejectionReason.ValidationFailed);
        if (string.IsNullOrWhiteSpace(node.NodeType) && node.Content == null)
            return (LocalizableText.Keyed(
                    $"Node '{node.Path}' must have a NodeType or Content set; bare nodes are not allowed.",
                    BareNodeKey, ("path", node.Path)),
                NodeCreationRejectionReason.ValidationFailed);
        // Satellites (_Access, _Activity, _Thread, …) carry per-node guards (ownerless-activity,
        // assignment scope/system-owned) and satellite-MainNode normalization that are deliberately
        // per-node lifecycle — refused here rather than half-supported.
        if (node.Segments.Any(segment => segment.StartsWith('_')))
            return (LocalizableText.Keyed(
                    $"'{node.Path}' is a satellite path — satellites are per-node lifecycle; use CreateNodeRequest/CreateOrUpdateNodeRequest.",
                    SatellitePathKey, ("path", node.Path)),
                NodeCreationRejectionReason.InvalidPath);
        if (string.Equals(node.NodeType, AccessAssignmentNodeType, StringComparison.OrdinalIgnoreCase))
            return (LocalizableText.Keyed(
                    $"'{node.Path}' is an AccessAssignment — grants are per-node lifecycle; use CreateNodeRequest.",
                    AccessAssignmentKey, ("path", node.Path)),
                NodeCreationRejectionReason.ValidationFailed);
        return null;
    }

    /// <summary>Catalog key for the empty path/Id branch of <see cref="BulkRefusalText"/> — shared
    /// with the singular create, whose sentence is identical.</summary>
    public const string EmptyPathOrIdKey = "activity.node.create.emptyPathOrId";

    /// <summary>Catalog key for the bare-node branch of <see cref="BulkRefusalText"/>.</summary>
    public const string BareNodeKey = "activity.node.bulkCreate.bareNode";

    /// <summary>Catalog key for the satellite-path branch of <see cref="BulkRefusalText"/>.</summary>
    public const string SatellitePathKey = "activity.node.bulkCreate.satellitePath";

    /// <summary>Catalog key for the AccessAssignment branch of <see cref="BulkRefusalText"/>.</summary>
    public const string AccessAssignmentKey = "activity.node.bulkCreate.accessAssignment";
}

/// <summary>
/// Response for <see cref="CreateNodesRequest"/>.
/// </summary>
/// <param name="Created">The nodes actually created (as stored), in request order.</param>
/// <param name="Existing">Paths that already existed and were skipped (never overwritten).</param>
public record CreateNodesResponse(ImmutableList<MeshNode> Created, ImmutableList<string> Existing)
{
    /// <summary>Error message if the request failed. A failure BEFORE the write means nothing
    /// was written; a storage failure mid-batch reports what landed in <see cref="Created"/>.
    ///
    /// <para>ENGLISH, always — it is the wire value services fold into exception messages and logs.
    /// The reader-facing copy of the same sentence is on <see cref="Log"/>. See
    /// <see cref="CreateNodeResponse.FailWith"/>.</para></summary>
    public string? Error { get; init; }

    /// <summary>
    /// Inline <see cref="Data.ActivityLog"/> — the singular create's <see cref="CreateNodeResponse.Log"/>
    /// on the BULK verb, and for the same reason (#4507): it is where a refusal travels with its
    /// catalog key, so a viewer reads it in their own language while <see cref="Error"/> stays the
    /// English wire value.
    ///
    /// <para><c>null</c> on success and on a refusal built through <see cref="Fail(string,NodeCreationRejectionReason,string,ImmutableList{MeshNode})"/>,
    /// which carries no transcript at all. Non-null does NOT imply localizable — see the note on
    /// <see cref="CreateNodeResponse.Log"/>.</para>
    /// </summary>
    public ActivityLog? Log { get; init; }

    /// <summary>The path of the node the failure was detected on, when attributable.</summary>
    public string? FailedPath { get; init; }

    /// <summary>The rejection reason when the request failed.</summary>
    public NodeCreationRejectionReason? RejectionReason { get; init; }

    /// <summary>Indicates the whole request succeeded.</summary>
    public bool Success => Error == null;

    /// <summary>Creates a successful response.</summary>
    public static CreateNodesResponse Ok(ImmutableList<MeshNode> created, ImmutableList<string> existing)
        => new(created, existing);

    /// <summary>Creates a failed response from UNKEYED text — see the note on
    /// <see cref="CreateNodeResponse.Fail(string,NodeCreationRejectionReason)"/>: no
    /// <see cref="Log"/> is attached at all, so there is nothing for a viewer to read in their own
    /// language.</summary>
    public static CreateNodesResponse Fail(
        string error,
        NodeCreationRejectionReason reason = NodeCreationRejectionReason.Unknown,
        string? failedPath = null,
        ImmutableList<MeshNode>? created = null)
        => new(created ?? ImmutableList<MeshNode>.Empty, ImmutableList<string>.Empty)
        {
            Error = error,
            RejectionReason = reason,
            FailedPath = failedPath,
        };

    /// <summary>Creates a failed response carrying the refusal on <see cref="Log"/> — the bulk twin
    /// of <see cref="CreateNodeResponse.FailWith"/>, and named apart from
    /// <see cref="Fail(string,NodeCreationRejectionReason,string,ImmutableList{MeshNode})"/> for the
    /// overload-ambiguity reason stated there.</summary>
    /// <param name="refusal">The refusal — English plus, where this process authored the sentence,
    /// its catalog key.</param>
    /// <param name="reason">The typed rejection reason.</param>
    /// <param name="failedPath">The node the failure was detected on, when attributable.</param>
    /// <param name="created">What had already landed, for a mid-batch storage failure.</param>
    /// <returns>The failed response, with the refusal's transcript attached.</returns>
    public static CreateNodesResponse FailWith(
        LocalizableText refusal,
        NodeCreationRejectionReason reason = NodeCreationRejectionReason.Unknown,
        string? failedPath = null,
        ImmutableList<MeshNode>? created = null)
        => new(created ?? ImmutableList<MeshNode>.Empty, ImmutableList<string>.Empty)
        {
            Error = refusal.English,
            RejectionReason = reason,
            FailedPath = failedPath,
            Log = NodeCreationFailure.Transcript("BulkNodeCreation", refusal, failedPath),
        };
}

/// <summary>
/// Permission attribute for <see cref="CreateNodesRequest"/>: the pipeline-level bound is the
/// union of the per-node-type mapped permissions (via
/// <see cref="CreateNodePermissionAttribute.GetPermissionForNodeType"/>) at the hub path — the
/// same coarse gate the singular create gets. The authoritative per-node, per-path check is the
/// RLS validator inside the handler, which runs for EVERY node before anything is written.
/// </summary>
public class CreateNodesPermissionAttribute() : RequiresPermissionAttribute(Permission.Create)
{
    /// <inheritdoc />
    public override IEnumerable<(string Path, Permission Permission)> GetPermissionChecks(
        IMessageDelivery delivery, string hubPath)
    {
        // Null request shape / null Nodes / null entries must not throw HERE — the pipeline
        // permission evaluation runs before the handler can return a structured failure. Fall back
        // to the Create floor; the handler then refuses the malformed batch cleanly.
        if (delivery.Message is not CreateNodesRequest { Nodes: not null } req)
        {
            yield return (hubPath, Permission.Create);
            yield break;
        }

        var permissions = req.Nodes
            .Where(n => n is not null)
            .Select(n => CreateNodePermissionAttribute.GetPermissionForNodeType(n.NodeType))
            .Distinct()
            .ToList();
        if (permissions.Count == 0)
            permissions.Add(Permission.Create);
        foreach (var permission in permissions)
            yield return (hubPath, permission);
    }
}

/// <summary>
/// Request to delete a MeshNode from the catalog.
/// </summary>
/// <param name="Path">The path of the node to delete</param>
[DeleteNodePermission]
public record DeleteNodeRequest(string Path)
    : IRequest<DeleteNodeResponse>, IDiagnosticKeyed, IDetachedResponseContinuation
{
    /// <summary>
    /// The path being deleted — tells a wide prune (N distinct paths) apart from one delete
    /// retried in a loop. See <see cref="IDiagnosticKeyed"/>.
    /// </summary>
    string IDiagnosticKeyed.DiagnosticKey => Path ?? string.Empty;

    /// <summary>
    /// If true, also delete all descendant nodes.
    /// </summary>
    public bool Recursive { get; init; }

    /// <summary>
    /// If true, delete the node at <see cref="Path"/> ALONE and leave everything under it in place:
    /// the has-children refusal is skipped, no subtree-deletion scope is opened, and the drain
    /// verifies the root's removal only — never deleting a descendant. The node still goes through
    /// the full lifecycle: the Delete permission check, the delete-validator chain, the
    /// <c>Deleted</c> change event, the stream-cache invalidation and the disposal of the per-node
    /// hub hosted at the path.
    ///
    /// <para>For a row whose path prefixes nodes that are not its children in the lifecycle sense —
    /// a NodeType definition, whose path prefixes its own <c>Source/</c> and, for a leaf-shaped
    /// type, its instances (#6627: the closed-type-set installer removes such a row and must keep
    /// the records under it). Contradicts <see cref="Recursive"/>; a request carrying both is
    /// refused.</para>
    ///
    /// <para>🚨 <b>Only for a NodeType definition</b> (#6751): the handler refuses it, before any
    /// side effect, unless the stored target's <c>NodeType</c> is <c>NodeType</c>. On any other node
    /// the post-deletion handlers would still run — a partition root's would drop the store the
    /// request asked to keep — and an ordinary parent's children would be orphaned.</para>
    /// </summary>
    public bool KeepDescendants { get; init; }

    /// <summary>
    /// If true, also delete satellite nodes (e.g. _Comment, _Activity, _Thread). By default
    /// satellites are preserved so an undo / restore can find prior activity. Set to <c>true</c>
    /// for hard-delete operations such as the Delete step inside a Move.
    /// </summary>
    public bool IncludeSatellites { get; init; }

    /// <summary>
    /// The user or system requesting the deletion.
    /// </summary>
    public string? DeletedBy { get; init; }

    /// <summary>
    /// If true, deletions proceed even when <see cref="ValidateDeleteRequest"/> responses carry
    /// warnings. Without this flag, any warning blocks the delete and is surfaced back to the
    /// caller (as <see cref="NodeDeletionRejectionReason.WarningsRequireConfirmation"/>) so the
    /// UI can render a confirmation dialog. The second call — with this flag set — proceeds.
    /// </summary>
    public bool ConfirmWarnings { get; init; }

    /// <summary>
    /// Root of the recursive delete this request is a leaf of, set ONLY by the subtree fan-out.
    /// Per-leaf validators use it the same way <see cref="ValidateDeleteRequest.RootPath"/> is
    /// used in pre-flight: an invariant that is moot when the whole subtree is going away (e.g.
    /// the space-admin "keep at least one admin" rule for an <c>_Access</c> grant whose space is
    /// itself being deleted) exempts the leaf. Without this, the fan-out's per-leaf delete
    /// re-enters the handler with no cascade context and the validator refuses the grant —
    /// pre-flight (which carries the root) passes while the actual delete fails. Guard-rail,
    /// not a security boundary: the leaf's own Delete permission check still applies.
    /// </summary>
    public string? CascadeRootPath { get; init; }

    /// <summary>
    /// Optional precondition: delete only if the node is STILL at this <see cref="MeshNode.Version"/>
    /// — the version the caller read when it decided the node may go (#6621). Null (the default)
    /// deletes whatever version is there, exactly as before.
    ///
    /// <para>🚨 <b>Checked by the owning node hub, in its commit turn, against its LIVE version.</b>
    /// A read-then-delete on a shared node cannot be made safe from outside: another writer can add
    /// to the node after the caller's last read and before the delete lands. So the delete opens the
    /// subtree-deletion scope, then asks the owner (a <see cref="ValidateDeleteRequest"/> carrying
    /// <see cref="ValidateDeleteRequest.ExpectedVersion"/>) to compare. The owner compares on the turn
    /// its own writes and cross-hub patches commit on, so every write it has acknowledged is in the
    /// compared version, including an own write it has not stored yet (#6673). On a match it seals the
    /// path in that same turn, in its own process (#6856): any later own write is deferred rather than
    /// acknowledged, until the delete's commit (refused) or abort (applied) message — or the owner's
    /// teardown — releases the seal. Check and delete are therefore one step, whichever process
    /// runs the delete.</para>
    ///
    /// <para>A mismatch answers <see cref="NodeDeletionRejectionReason.Conflict"/> and removes
    /// nothing; re-read the node and decide again. A node that is already gone still answers the
    /// idempotent success <see cref="DeleteNodeResponse.AlreadyAbsent"/>. An owner that cannot be
    /// asked while the node is still stored answers <see cref="NodeDeletionRejectionReason.Unavailable"/>
    /// and removes nothing.</para>
    ///
    /// <para>The storage delete is a compare-and-delete as well (#6856), so a row written past the
    /// owner — straight into the store — is refused there.</para>
    ///
    /// <para><b>Root only.</b> For a <see cref="Recursive"/> delete the check applies to the node at
    /// <see cref="DeleteNodeRequest.Path"/>; descendants are not version-checked (the cascade's leaf
    /// requests never carry it).</para>
    /// </summary>
    public long? ExpectedVersion { get; init; }
}

/// <summary>
/// Response for node deletion request.
/// </summary>
public record DeleteNodeResponse
{
    /// <summary>Inline <see cref="Data.ActivityLog"/> — deletion completes synchronously.</summary>
    public ActivityLog? Log { get; init; }

    /// <summary>
    /// Error message if the deletion failed.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Indicates if the deletion was successful.
    /// </summary>
    public bool Success => Error == null;

    /// <summary>
    /// The rejection reason if the node deletion was rejected.
    /// </summary>
    public NodeDeletionRejectionReason? RejectionReason { get; init; }

    /// <summary>
    /// True when there was NOTHING at <see cref="DeleteNodeRequest.Path"/> to delete: the node was
    /// already gone when this request reached its owner, so this call removed nothing and
    /// <see cref="Log"/> carries an empty <c>AffectedPaths</c>.
    ///
    /// <para>🚨 <b>This is a SUCCESS, and the distinction is the honest half of it</b> (#4668). The
    /// delete verb's postcondition is "no node exists at that path", and an absent node already
    /// satisfies it — refusing was the framework telling a user that the thing they asked to be rid
    /// of could not be got rid of BECAUSE it was already gone. That refusal reached real people: two
    /// viewers on one document, one deletes a comment, the other's still-rendered marker produces a
    /// `Node not found` dialog for an action that was correct and is now complete. The race cannot
    /// be closed by asking first — a client-side existence check is exactly the shape
    /// <see cref="CreateOrUpdateNodeRequest"/> exists to retire on the create side, and its negative
    /// can be stale by the time the delete lands.</para>
    ///
    /// <para><b>Reporting it is NOT optional.</b> "Already absent" and "removed it" are different
    /// facts — a prune that expected to remove something and removed nothing is worth seeing, and a
    /// mistyped path must not read as work done. Callers that only care about the postcondition
    /// ignore this flag (that is the idempotent read); callers that care WHAT HAPPENED branch on it.
    /// A response that simply swallowed the absence would be indistinguishable from a
    /// swallowed error, which is the thing this must never become.</para>
    /// </summary>
    public bool AlreadyAbsent { get; init; }

    /// <summary>
    /// On a FAILED recursive delete: how many nodes this operation had already removed when it failed.
    /// Zero means the subtree is untouched.
    ///
    /// <para>🚨 Greater than zero is a TORN subtree, and this is its resumable state (#8993). The
    /// delete is bottom-up, so the root — removed last — is still there, and the delete is
    /// idempotent: issuing it again removes what is left. <see cref="Error"/> says so in words and
    /// <see cref="Log"/> carries the <c>activity.delete.partialRetriable</c> record with the removed
    /// paths in <c>AffectedPaths</c>; this count is the same fact for a caller that branches on it.</para>
    /// </summary>
    public int RemovedBeforeFailure { get; init; }

    /// <summary>
    /// Creates a successful deletion response.
    /// </summary>
    public static DeleteNodeResponse Ok() => new();

    /// <summary>
    /// The node was ALREADY gone, so nothing was removed — a success that says so. See
    /// <see cref="AlreadyAbsent"/>.
    /// </summary>
    public static DeleteNodeResponse NothingToDelete() => new() { AlreadyAbsent = true };

    /// <summary>
    /// Creates a failed deletion response with an error message.
    /// </summary>
    public static DeleteNodeResponse Fail(string error, NodeDeletionRejectionReason reason = NodeDeletionRejectionReason.Unknown)
        => new() { Error = error, RejectionReason = reason };
}

/// <summary>
/// Reasons why a node deletion request can be rejected.
/// </summary>
public enum NodeDeletionRejectionReason
{
    /// <summary>
    /// Unknown or unspecified reason.
    /// </summary>
    Unknown,

    /// <summary>
    /// The node to delete was not found.
    ///
    /// <para>🚨 This is NO LONGER the answer to "the node was already gone when the request
    /// arrived" — that outcome is a SUCCESS carrying
    /// <see cref="DeleteNodeResponse.AlreadyAbsent"/> (#4668). What still reaches a caller as
    /// <c>NodeNotFound</c> is an absence discovered MID-OPERATION — a leaf that vanished under a
    /// cascade already in flight, surfacing as a routing failure from a subtree that may be
    /// partially removed. That is a genuinely different fact from "there was nothing to do", and
    /// its subtree is not in the state the caller asked for.</para>
    /// </summary>
    NodeNotFound,

    /// <summary>
    /// The node has children and recursive deletion was not requested.
    /// </summary>
    HasChildren,

    /// <summary>
    /// Deletion validation failed.
    /// </summary>
    ValidationFailed,

    /// <summary>
    /// A child node could not be deleted, so the parent was not deleted either.
    /// </summary>
    ChildDeletionFailed,

    /// <summary>
    /// The caller lacks <see cref="Security.Permission.Delete"/> permission on the node (or on
    /// one of its descendants for recursive deletes). The error text lists every path that was
    /// denied so the UI can show exactly what the user cannot delete.
    /// </summary>
    Unauthorized,

    /// <summary>
    /// One or more <see cref="ValidateDeleteRequest"/> responses carried warnings and
    /// <see cref="DeleteNodeRequest.ConfirmWarnings"/> was not set. Caller should surface the
    /// warnings (from <see cref="DeleteNodeResponse.Log"/>) and re-issue the request with
    /// <c>ConfirmWarnings=true</c> to proceed.
    /// </summary>
    WarningsRequireConfirmation,

    /// <summary>
    /// The delete was NOT evaluated: a check it depends on could not be established (#1446).
    /// See <see cref="NodeCreationRejectionReason.Unavailable"/>.
    /// </summary>
    Unavailable,

    /// <summary>
    /// The node is no longer at <see cref="DeleteNodeRequest.ExpectedVersion"/>: someone changed it
    /// after the caller read it. Nothing was deleted. The same optimistic-concurrency fact as
    /// <c>MeshNodeErrorCode.Conflict</c> on an update — re-read the node and decide again (#6621).
    /// </summary>
    Conflict
}

/// <summary>
/// Upsert a MeshNode at <see cref="Node"/>'s path. Single global verb that
/// dispatches to the create path when the node is missing and to the update
/// path when it already exists, so callers don't replay the existence dance
/// (delete-then-create races the per-node hub's disposal — this is the
/// designed alternative). Two payload modes:
///
/// <list type="number">
/// <item><b>Full instance</b>: leave <see cref="Patch"/> null. The handler
/// upserts the supplied <see cref="Node"/> as-is — Create on missing,
/// Update on existing. Used by node-copy / move / import flows where the
/// caller has the complete shape.</item>
/// <item><b>JSON Patch</b>: set <see cref="Patch"/>. 🚨 <b>NOT IMPLEMENTED — the handler
/// REFUSES every patch payload</b> (<c>NodeUpsertRejectionReason.PatchFailed</c>, "Patch-mode
/// upserts are not yet supported"), and no caller in this repo or MeshWeaver.Plugins sets it.
/// This entry used to describe the mode as serving "log lines, view-count bumps, status-flip
/// patterns"; it served none of them, because the mode does not exist. The property is kept as
/// the declared shape of the designed mode rather than deleted — see below.</item>
/// </list>
///
/// <para><b>A FOLD is now expressible — see <see cref="Folds"/> (#4928).</b> What follows is why it
/// had to be, and what is still true of the plain full-instance path.</para>
///
/// <para>🚨 <b>Full-instance mode alone cannot express a fold.</b>
/// Full-instance mode merges through <c>UpdateAccordingToSourceNode</c>, which takes
/// <c>Content = sourceNode.Content ?? state.Content</c> — content wholesale, computed by the caller
/// from a read that is stale by construction, so any <c>count + 1</c> in it is the OLD count plus one.
/// A caller needing both create-if-missing AND an owner-side fold therefore has no route today and
/// falls back to deciding create-vs-update from the eventually-consistent query index, which is the
/// exact shape this verb exists to retire. <see cref="Folds"/> is the repair: the caller declares the
/// RULE and the OPERAND, and the owner applies them inside the <c>Update</c> lambda it already runs.
/// <c>Doc/Architecture/ExpressingAWrite</c>.</para>
///
/// <para>Permission resolution is dynamic: missing target → <see cref="Permission.Create"/>
/// is checked; existing target → <see cref="Permission.Update"/> is checked.
/// Both checks run through the standard permission pipeline.</para>
/// </summary>
[CreateOrUpdateNodePermission]
public record CreateOrUpdateNodeRequest(MeshNode Node)
    : IRequest<CreateOrUpdateNodeResponse>, IDiagnosticKeyed, IDetachedResponseContinuation
{
    /// <summary>
    /// The path being upserted. This is THE bulk verb — <c>StaticRepoImporter</c> issues one per
    /// source node from a single import hub to a single mesh hub, so without this component the
    /// entire import is one storm-breaker bucket. See <see cref="IDiagnosticKeyed"/>.
    /// </summary>
    string IDiagnosticKeyed.DiagnosticKey => Node is { } node ? node.Path : string.Empty;

    /// <summary>Optional JSON Patch payload (Json.Patch.JsonPatch) to apply to
    /// the existing node. When null, <see cref="Node"/> is the full instance
    /// to upsert. Typed as <c>object?</c> so the patch type is owned by the
    /// caller's package (Json.Patch.Net) rather than pulling that dependency
    /// into Mesh.Contract — handlers cast on receipt.
    ///
    /// <para>🚨 <b>Setting this gets you a refusal, not a patch.</b> The handler rejects every
    /// non-null payload with <see cref="NodeUpsertRejectionReason.PatchFailed"/>. It is the
    /// declared shape of the mode designed in <c>Doc/Architecture/ExpressingAWrite</c> — where a
    /// caller-authored lambda lowers into patch operations the owner applies inside its own
    /// serialised <c>Update</c> — and stays here so that design has a place to land (#4928).</para></summary>
    public object? Patch { get; init; }

    /// <summary>The user or system requesting the upsert.</summary>
    public string? RequestedBy { get; init; }

    /// <summary>
    /// Declarative folds over TOP-LEVEL content members, applied against the node as the OWNER holds
    /// it rather than against anything the caller read (#4928).
    ///
    /// <para>This is what lets one upsert both CREATE a node when it is missing and ADD TO a value it
    /// already holds — the combination that had no expression before, and whose absence is why
    /// activity tracking still decides create-vs-update from the eventually-consistent query index
    /// (#1174). A fold carries the RULE and the OPERAND (<c>Sum 1</c>), never a result
    /// (<c>accessCount: 6</c>), so the caller does not have to have read the node.</para>
    ///
    /// <para>On the CREATE leg they are not applied: there is nothing to fold onto, so
    /// <see cref="Node"/>'s content is the seed verbatim — state the intended initial value there
    /// (<c>AccessCount = 1</c>), not a delta.</para>
    ///
    /// <para>Build them with <see cref="ContentFoldBuilder{T}"/> so a renamed property is a compile
    /// error rather than a fold that matches nothing.</para>
    ///
    /// <para>🚨 Caller-read-free is NOT the same as cluster-atomic. The upsert's write still leaves
    /// this hub as an RFC 7396 merge patch carrying the folded RESULT, so two mirrors folding from
    /// the same base can still lose an increment. See <see cref="ContentFolds"/>.</para>
    /// </summary>
    public ImmutableList<ContentFold>? Folds { get; init; }

    /// <summary>
    /// 🚨 <b>THE IMPORT ORDERING ESCAPE HATCH, and nothing else.</b> Set this and the update branch
    /// stops refusing a <see cref="MeshNode.NodeType"/> that resolves to nothing
    /// (<c>NodeTypeResolution.Resolves</c>) — i.e. it lets this one write CREATE the dangling-type
    /// condition issue #2993 is about.
    ///
    /// <para><b>Why it exists at all.</b> A static-repo import cannot always put a type in place
    /// before the instances that name it: two nodes may type each other (a cycle), or the type may
    /// arrive from another repo entirely. <c>Doc/Architecture/ImportWriteOrdering</c> settles the
    /// CREATE half — such a node is a reported <i>blocked create</i> and no write is attempted. The
    /// UPDATE half has no such classification, and until #2993 it needed none, because the update
    /// path checked nothing. Refusing there without a bypass would turn every re-import of an
    /// already-present cycle member into a failure that holds the caller's git baseline — the exact
    /// non-convergent loop #2556 removed.</para>
    ///
    /// <para><b>What taking it costs.</b> It is never silent: the handler logs a warning naming the
    /// path and the type on every write that takes it, and <c>StaticRepoImporter</c> — the ONE
    /// sanctioned caller — additionally names it in the import activity as a ⚠ line, so an operator
    /// sees it in the portal and it repeats on every import until the type lands.</para>
    ///
    /// <para>🚨 <b>Do not set this from anywhere else.</b> <c>UnresolvableNodeTypeBypassGuard</c>
    /// pins the call-site set, so a new caller fails CI naming this property. If your write needs
    /// it, the honest fix is almost always to write the NodeType first. Full reasoning:
    /// <c>Doc/Architecture/DanglingNodeTypes</c>.</para>
    /// </summary>
    public bool AllowUnresolvableNodeType { get; init; }

    /// <summary>
    /// The NodeType definition nodes the package being installed ships itself and a closed host
    /// withholds (#9830). The NodeType check of THIS write counts them as existing; it is not skipped,
    /// and every other type is judged as before.
    ///
    /// <para><b>Honoured only when all of this holds:</b> the request arrives as System (the
    /// installer's own identity), this host runs a closed type set, the written node is a partition
    /// root, and the list holds a real NodeType definition at exactly the path the root names, below
    /// that root. Otherwise the member has no effect. <c>PackageInstaller</c> is its only writer
    /// (<c>ShippedNodeTypesGuard</c>). <c>Doc/Architecture/ClosedTypeSet</c> → "Package installs".</para>
    /// </summary>
    public ImmutableList<MeshNode>? ShippedNodeTypes { get; init; }

    /// <summary>
    /// 🚨 <b>The version PRECONDITION of a write that carries a whole-node snapshot.</b> Set it to the
    /// <see cref="MeshNode.Version"/> the caller's snapshot was taken at, and the UPDATE branch
    /// refuses the write when the node has since moved PAST that version — the stored row or the
    /// node as this hub holds it carries a strictly higher one — and the write would change it.
    /// The refusal is answered, never
    /// dropped: <see cref="CreateOrUpdateNodeResponse.FailureKind"/> is
    /// <see cref="NodeUpsertFailureKind.StaleSnapshot"/> and the error names both versions.
    ///
    /// <para><b>Why it exists.</b> Full-instance mode takes <see cref="MeshNode.Content"/> wholesale
    /// and never looks at the incoming <see cref="MeshNode.Version"/>: the merge floors the version
    /// on the stored row and the owner mints above it. That is right for a writer that holds no
    /// snapshot (an import, a copy) and wrong for one that does — a snapshot read at version 5 and
    /// written back after the node reached 6 puts every member it carries back to its version-5
    /// value, and reports success. The raw <see cref="SaveMeshNodeRequest"/> path was protected
    /// from exactly that by the storage layer (a save at or below the flushed version is dropped;
    /// a strictly lower version is refused by <c>MonotonicWriteGuard</c>); forwarding the save to
    /// this verb without carrying its version lost the protection.
    /// <c>Doc/Architecture/ParticipantIngress</c> → "The forwarded save keeps its version".</para>
    ///
    /// <para><b>The rule is "not older", never "equal".</b> A snapshot at the current version
    /// writes, and so does one carrying a higher version (a caller that pre-incremented, or a
    /// replayed history) — the same strict-regression rule the storage guard applies.</para>
    ///
    /// <para><b>An older snapshot that would change nothing is not refused.</b> A cross-hub
    /// <c>stream.Update</c> hands its caller the node it computed locally, at the BASE version —
    /// only the owner mints — so "write, then save what the write returned" always offers a
    /// version one behind the row it just produced, carrying exactly what that row holds. There
    /// is nothing for such a snapshot to put back; it is acknowledged as unchanged.</para>
    ///
    /// <para><b>It is evaluated only for a caller established to hold write access.</b> A refusal
    /// that names the stored version is a statement about the node, so the precondition is not
    /// looked at until the requester is known to hold <see cref="Permission.Update"/> on the path;
    /// anyone else is refused as unauthorised, whatever version they offered.</para>
    ///
    /// <para><b>The CREATE branch ignores it</b> — there is no stored version to compare against.
    /// <c>null</c> (the default) states no precondition, which is every existing caller.</para>
    /// </summary>
    public long? SnapshotVersion { get; init; }
}

/// <summary>
/// Response for <see cref="CreateOrUpdateNodeRequest"/>.
/// </summary>
/// <param name="Node">The upserted node, or null on failure.</param>
public record CreateOrUpdateNodeResponse(MeshNode? Node)
{
    /// <summary>Activity log for the upsert.</summary>
    public ActivityLog? Log { get; init; }

    /// <summary>Error message if the upsert failed.</summary>
    public string? Error { get; init; }

    /// <summary>True when the upsert succeeded.</summary>
    public bool Success => Error == null && Node != null;

    /// <summary>True when the node was newly created; false when it already
    /// existed and was updated. Undefined when <see cref="Success"/> is false.</summary>
    public bool WasCreated { get; init; }

    /// <summary>Rejection reason if the upsert failed.</summary>
    public NodeUpsertRejectionReason? RejectionReason { get; init; }

    /// <summary>
    /// Open failure classification, when an inner write supplies a more specific outcome.
    /// Values such as <see cref="NodeUpsertFailureKind.Conflict"/> supplement the legacy
    /// <see cref="RejectionReason"/> without widening its wire enum. Unrecognised values remain
    /// named failures; they must not be interpreted as a retry instruction or a known outcome.
    /// </summary>
    public string? FailureKind { get; init; }

    /// <summary>Success response for a newly-created node.</summary>
    public static CreateOrUpdateNodeResponse Created(MeshNode node, ActivityLog? log = null)
        => new(node) { WasCreated = true, Log = log };

    /// <summary>Success response for a node that already existed and was updated.</summary>
    public static CreateOrUpdateNodeResponse Updated(MeshNode node, ActivityLog? log = null)
        => new(node) { WasCreated = false, Log = log };

    /// <summary>Failure response with an explanatory message and rejection reason.</summary>
    public static CreateOrUpdateNodeResponse Fail(string error,
        NodeUpsertRejectionReason reason = NodeUpsertRejectionReason.Unknown,
        ActivityLog? log = null)
        => new((MeshNode?)null) { Error = error, RejectionReason = reason, Log = log };
}

/// <summary>Rejection reasons for <see cref="CreateOrUpdateNodeRequest"/>.</summary>
public enum NodeUpsertRejectionReason
{
    /// <summary>Unknown / unclassified rejection.</summary>
    Unknown,
    /// <summary>The supplied node Path is invalid (empty, malformed, or otherwise unroutable).</summary>
    InvalidPath,
    /// <summary>The supplied <c>NodeType</c> is unknown or not allowed at this path.</summary>
    InvalidNodeType,
    /// <summary>A registered <c>INodeValidator</c> rejected the create/update.</summary>
    ValidationFailed,
    /// <summary>The caller does not have permission to create or update at this path.</summary>
    Unauthorized,
    /// <summary>The JSON Patch on an existing node failed to apply (e.g. test operation mismatch).</summary>
    PatchFailed,

    /// <summary>
    /// 🚨 <b>TRANSIENT — nothing was written, and the caller may retry.</b> The owning hub was
    /// recycling when the write arrived, so the intake gate refused it by its own contract ("the
    /// address may reactivate"). This is NOT a verdict about the node, the payload or the caller's
    /// permissions.
    ///
    /// <para>It exists because the honest answer was previously flattened to
    /// <see cref="Unknown"/> (MeshWeaver#4484). The sanctioned repair for a stranded node is an
    /// upsert that retypes it (#2993 — <c>patch</c> cannot write <c>nodeType</c>), and that retype
    /// makes the owner's rebind watcher recycle the owner. A human doing exactly the right thing
    /// twice in a row therefore raced their own first write, and got back
    /// <c>success=false reason=Unknown</c> — a sentence naming neither the recycle nor the retry
    /// that would have worked. A refusal a caller cannot act on is the defect; the race is the
    /// framework's to close separately.</para>
    /// </summary>
    AddressRecycling,

}

/// <summary>Open vocabulary for an upsert's inner-write failure. Modules may supply other values.</summary>
public static class NodeUpsertFailureKind
{
    /// <summary>The owner's conflict verdict after its bounded rebase; this adds no retry.</summary>
    public const string Conflict = "Conflict";

    /// <summary>The operation ended during teardown; whether the write was applied is unknown.</summary>
    public const string HubTeardown = "HubTeardown";

    /// <summary>
    /// The write carried <see cref="CreateOrUpdateNodeRequest.SnapshotVersion"/> and the node has
    /// moved past it. Nothing was written; re-read the node and re-apply the change to what it
    /// holds now. Retrying the same snapshot is refused the same way.
    /// </summary>
    public const string StaleSnapshot = "StaleSnapshot";
}

/// <summary>
/// How an upsert's inner failure becomes a <see cref="NodeUpsertRejectionReason"/> — pure, so the
/// classification is asserted without a mesh, a hub or a race.
/// </summary>
public static class NodeUpsertRejection
{
    /// <summary>
    /// The reason that describes <paramref name="error"/>.
    ///
    /// <para>Reads the messaging layer's OWN classification rather than the exception's
    /// user-facing text: <see cref="DeliveryFailure.ErrorType"/> is what
    /// <see cref="DeliveryFailureException"/> carries for exactly this purpose, and matching on a
    /// message would break the first time someone rewords it.</para>
    /// </summary>
    /// <param name="error">The fault the inner write produced, or <c>null</c>.</param>
    public static NodeUpsertRejectionReason Classify(Exception? error) => error switch
    {
        UnauthorizedAccessException => NodeUpsertRejectionReason.Unauthorized,
        DeliveryFailureException { Failure.ErrorType: ErrorType.ShuttingDown } =>
            NodeUpsertRejectionReason.AddressRecycling,
        // The same verdict after the write's sync stream stopped re-asking (MeshWeaver#8811): every
        // refusal it counted was the route's ShuttingDown answer and NO owner activation answered,
        // so nothing was written and the address comes back. Flattening it to Unknown made a caller
        // that defers while an address recycles (the content-index reconcile) log a rolling update
        // as an Error.
        SyncStreamOwnerRefusedException => NodeUpsertRejectionReason.AddressRecycling,
        _ => NodeUpsertRejectionReason.Unknown,
    };

    /// <summary>
    /// Preserves a structured inner-write outcome beside the unchanged legacy reason.
    /// A known legacy refusal takes precedence; an unclassified fault supplies no invented kind.
    /// </summary>
    /// <param name="error">The inner write's fault, or null.</param>
    public static string? ClassifyFailureKind(Exception? error)
    {
        if (Classify(error) != NodeUpsertRejectionReason.Unknown)
            return null;
        if (HubDisposedBeforeResponseException.IsHubDisposedBeforeResponse(error)
            || HubDisposingException.IsHubDisposal(error)
            || HubDisposingException.IsDisposedContainer(error))
            return NodeUpsertFailureKind.HubTeardown;
        return ExceptionChain.Contains(error, e =>
            e is MeshNodeStreamException { Error.Code: MeshNodeErrorCode.Conflict })
            ? NodeUpsertFailureKind.Conflict
            : null;
    }
}

/// <summary>
/// Permission attribute for <see cref="CreateOrUpdateNodeRequest"/>. Checks
/// <see cref="Permission.Create"/> on missing targets and <see cref="Permission.Update"/>
/// on existing targets — read by the handler at dispatch time, since the
/// existence answer requires a persistence read.
/// </summary>
public class CreateOrUpdateNodePermissionAttribute() : RequiresPermissionAttribute(Permission.Update)
{
    /// <inheritdoc />
    public override IEnumerable<(string Path, Permission Permission)> GetPermissionChecks(
        IMessageDelivery delivery, string hubPath)
    {
        // Static check at the routing layer cannot know "exists?" without a
        // persistence read — that's the handler's job. Bound the static check
        // to BOTH Create and Update on hubPath; the handler's actual read +
        // write (CreateNodeRequest for missing, stream.Update for existing)
        // re-checks permissions authoritatively. This static surface is just
        // for the "deny if neither permission" gate at the routing layer.
        yield return (hubPath, Permission.Create);
        yield return (hubPath, Permission.Update);
    }
}

/// <summary>
/// Request to copy a MeshNode (and its subtree) to a new path.
/// By default copies descendants but NOT satellites — explicitly set <see cref="IncludeSatellites"/>
/// to <c>true</c> to also copy satellite subtrees (e.g. for Move which is Copy+Delete).
/// Requires Read permission on the source and Create permission on the target.
///
/// <para>🚨 <see cref="IncludeSatellites"/> costs a second ENUMERATION, not just a filter — which is
/// what made issue #3272 silent for as long as it did. The subtree content query behind this
/// handler is a primary-table read on every backend, so it returns no <c>_Comment</c>/<c>_Thread</c>/
/// <c>_Access</c> row to filter in the first place; the satellites are swept separately, one
/// RLS-filtered query per satellite CONTAINER storage says exists.</para>
/// </summary>
/// <param name="SourcePath">The path to copy from.</param>
/// <param name="TargetPath">The path to copy to.</param>
public record CopyNodeRequest(string SourcePath, string TargetPath)
    : IRequest<CopyNodeResponse>, IDiagnosticKeyed, IDetachedResponseContinuation
{
    /// <summary>
    /// The target path — the thing being produced. Tells a wide copy fan-out apart from one copy
    /// retried in a loop. See <see cref="IDiagnosticKeyed"/>.
    /// </summary>
    string IDiagnosticKeyed.DiagnosticKey => TargetPath ?? string.Empty;

    /// <summary>If <c>true</c>, copies all descendant nodes (subtree) under the source.</summary>
    public bool IncludeDescendants { get; init; } = true;

    /// <summary>If <c>true</c>, copies satellite nodes (e.g. _Comment, _Activity) attached to the source.</summary>
    public bool IncludeSatellites { get; init; }

    /// <summary>
    /// 🚨 <c>true</c> only for the copy leg of a <see cref="MoveNodeRequest"/>: the node at the
    /// target IS the node that was at the source, so <see cref="MeshNode.CreatedDate"/>,
    /// <see cref="MeshNode.CreatedBy"/>, <see cref="MeshNode.LastModified"/> and
    /// <see cref="MeshNode.LastModifiedBy"/> travel with it VERBATIM. A relocation changes WHERE a
    /// node lives, never WHO wrote it or WHEN (issue #3263: one subtree move on
    /// memex.systemorph.com re-stamped ~80 nodes — a commercial proposal among them — as created
    /// that minute by whoever ran the move, unrecoverably).
    ///
    /// <para>A plain COPY leaves this <c>false</c>, and that is deliberate rather than incidental:
    /// the copy is a NEW node, so the four stamps are cleared here and the create path stamps the
    /// copier and the moment of the copy. Preserving them on a copy would be actively wrong —
    /// <c>AccessContextScope</c> derives the identity to impersonate from
    /// <see cref="MeshNode.CreatedBy"/>, so a copy that kept the original author would run
    /// owner-scoped work as someone who never touched it.</para>
    /// </summary>
    public bool PreserveAuthorship { get; init; }

    /// <summary>
    /// 🚨 <c>true</c> only for the copy leg of a <see cref="MoveNodeRequest"/>: the copy must carry
    /// EVERY node storage holds under the source, and REFUSES — before it creates anything — when
    /// it cannot. A move is copy-to-target + delete-the-source, so anything the copy leaves behind
    /// is data the delete leg then destroys; issue #3272 is exactly that, and it reported success.
    ///
    /// <para>The check is a set comparison against
    /// <see cref="Services.IStorageAdapter.ListDescendantPaths"/> — the SAME authoritative enumeration the
    /// move's delete leg is planned from, so the two legs are held to one inventory instead of two
    /// (the asymmetry that made the loss silent). A plain COPY leaves this <c>false</c>: it deletes
    /// nothing, so a copy that carries less than everything loses nothing.</para>
    ///
    /// <para>Failing this check fails the copy with
    /// <see cref="NodeCopyRejectionReason.ValidationFailed"/> and a message opening with
    /// <see cref="IncompleteCopyRefusal"/>, naming the paths that would have been orphaned. Nothing
    /// is created and nothing is deleted.</para>
    /// </summary>
    public bool RequireComplete { get; init; }

    /// <summary>
    /// 🚨 The bound the CALLER gives this copy, when the copy is one leg of a larger operation
    /// that owes a verdict by its own deadline — the copy leg of a <see cref="MoveNodeRequest"/>.
    /// <c>null</c> (every plain copy) means <c>MeshOperationOptions.Timeout</c>, as before; a value
    /// at or above that, or not positive, is ignored for the same.
    ///
    /// <para>Why it exists (MeshWeaver#9855): the move's copy leg used to take the SAME bound as
    /// the move itself, started later, so its own verdict could never fire first (the #1198
    /// equal-rungs defect) — and a copy that was merely slow LANDED near the end of the move's
    /// budget, leaving the delete leg the remainder. The move then stalled at
    /// <c>delete-source</c> and answered Unknown with the subtree at BOTH paths. The move now
    /// passes a bound NESTED inside what is left of its own, so a slow copy is answered in the
    /// copy stage (the source untouched) and a copy that lands leaves the delete its share.</para>
    /// </summary>
    public TimeSpan? Budget { get; init; }

    /// <summary>
    /// Opening words of the error a <see cref="RequireComplete"/> copy refuses with — the marker
    /// <c>HandleMoveNodeRequest</c> maps back to
    /// <see cref="NodeMoveRejectionReason.ValidationFailed"/>. Spelled once here so the producer and
    /// the reader cannot drift; the alternative is the substring guessing the move's other reasons
    /// still do.
    /// </summary>
    public const string IncompleteCopyRefusal = "Refused: the copy cannot carry";
}

/// <summary>
/// Response for <see cref="CopyNodeRequest"/>.
/// </summary>
/// <param name="Node">The root node at its new target path, or <c>null</c> if failed.</param>
public record CopyNodeResponse(MeshNode? Node)
{
    /// <summary>Inline activity log for the copy operation.</summary>
    public ActivityLog? Log { get; init; }

    /// <summary>Error message if the copy failed.</summary>
    public string? Error { get; init; }

    /// <summary>True if the copy succeeded.</summary>
    public bool Success => Error == null && Node != null;

    /// <summary>Rejection reason if the copy failed.</summary>
    public NodeCopyRejectionReason? RejectionReason { get; init; }

    /// <summary>Number of descendant nodes copied (excluding the root).</summary>
    public int DescendantsCopied { get; init; }

    /// <summary>Number of satellite nodes copied.</summary>
    public int SatellitesCopied { get; init; }

    /// <summary>
    /// On a FAILED copy: every target path it changed before it gave up — each create that landed,
    /// and each target it found already holding the same node relocated (#6310) and resumed onto. A
    /// copy runs every create it issued to its own verdict before it answers, so this is the whole set
    /// unless <see cref="WrittenUnsettled"/> says otherwise. Empty with <see cref="WrittenUnsettled"/>
    /// false means the copy PROVABLY wrote nothing at the target — the one case in which a caller (the
    /// case-only rename of a move, #6951) may treat the target as untouched. It is never a list to
    /// delete: nothing establishes that a row there is still the one this copy wrote.
    /// </summary>
    public ImmutableList<string> Written { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// True when what the failed copy wrote is not fully known: it ran out of time with creates it had
    /// issued still outstanding, or a create failed after it may have written (the create handler
    /// writes the row before its post-creation steps, so it can answer a failure over a row that
    /// stays). <see cref="Written"/> may then be incomplete and what the target holds is unknown.
    /// </summary>
    public bool WrittenUnsettled { get; init; }

    /// <summary>Creates a successful copy response.</summary>
    public static CopyNodeResponse Ok(MeshNode node, int descendantsCopied = 0, int satellitesCopied = 0)
        => new(node) { DescendantsCopied = descendantsCopied, SatellitesCopied = satellitesCopied };

    /// <summary>Creates a failed copy response.</summary>
    public static CopyNodeResponse Fail(string error,
        NodeCopyRejectionReason reason = NodeCopyRejectionReason.Unknown)
        => new((MeshNode?)null) { Error = error, RejectionReason = reason };
}

/// <summary>
/// Reasons why a copy request can be rejected.
/// </summary>
public enum NodeCopyRejectionReason
{
    /// <summary>Unknown or unspecified reason.</summary>
    Unknown,
    /// <summary>The source node was not found.</summary>
    SourceNotFound,
    /// <summary>A node already exists at the target path.</summary>
    TargetAlreadyExists,
    /// <summary>The target namespace does not exist.</summary>
    TargetNamespaceNotFound,
    /// <summary>The user does not have permission for the operation.</summary>
    Unauthorized,
    /// <summary>A validation rule rejected the copy.</summary>
    ValidationFailed,
}

/// <summary>
/// Request to move a MeshNode to a new path.
/// Implemented as Copy(IncludeSatellites=true, RequireComplete=true) + DeleteNode(source) — the
/// handler at the mesh hub orchestrates the two operations and posts the response.
/// Requires Delete permission on the source namespace and Create permission on the target namespace.
///
/// <para>🚨 The two legs must be held to ONE inventory. The delete leg enumerates STORAGE
/// (<c>ListDescendantPaths</c>, every table of the partition); when the copy leg enumerated only the
/// content query the difference between the two sets was destroyed — every <c>_Comment</c>,
/// <c>_Thread</c>, <c>_Approval</c> and <c>_Access</c> row under the moved node, with the move
/// reporting success (issue #3272). <see cref="CopyNodeRequest.RequireComplete"/> is what makes that
/// difference a REFUSAL instead: it is asserted before anything is created, so a move either
/// relocates the whole subtree or leaves it exactly where it was.</para>
/// </summary>
/// <param name="SourcePath">The current path of the node</param>
/// <param name="TargetPath">The new path for the node</param>
[MoveNodePermission]
public record MoveNodeRequest(string SourcePath, string TargetPath)
    : IRequest<MoveNodeResponse>, IDiagnosticKeyed, IDetachedResponseContinuation
{
    /// <summary>
    /// The source path — the node being moved. Tells a wide move fan-out apart from one move
    /// retried in a loop. See <see cref="IDiagnosticKeyed"/>.
    /// </summary>
    string IDiagnosticKeyed.DiagnosticKey => SourcePath ?? string.Empty;
}

/// <summary>
/// Permission attribute for <see cref="DeleteNodeRequest"/>: the demand
/// <see cref="DeletePermission.RequiredFor"/> sets for the node being deleted — Update or Delete for
/// ordinary content (either suffices, <see cref="PermissionDemand.IsMetBy"/>), Delete for a partition
/// root or a governance satellite — checked on the hub's path.
/// </summary>
public class DeleteNodePermissionAttribute() : RequiresPermissionAttribute(Permission.Delete)
{
    /// <inheritdoc />
    public override IEnumerable<(string Path, Permission Permission)> GetPermissionChecks(
        IMessageDelivery delivery, string hubPath)
    {
        yield return (hubPath, delivery.Message is DeleteNodeRequest delete
            ? DeletePermission.RequiredFor(delete.Path)
            : Permission.Delete);
    }
}

/// <summary>
/// Custom permission attribute for MoveNodeRequest. A move IS a delete at the source plus a create
/// at the target, so it demands those two: the delete demand
/// (<see cref="DeletePermission.RequiredFor"/> — Update or Delete for ordinary content) on the source
/// namespace and Create on the target namespace. Into ANOTHER partition the source demand is Delete itself: a move carries the node's
/// authorship verbatim, and only an administrator of the source may carry it out of the governance
/// that covered it.
/// </summary>
public class MoveNodePermissionAttribute() : RequiresPermissionAttribute(Permission.Update)
{
    /// <inheritdoc />
    public override IEnumerable<(string Path, Permission Permission)> GetPermissionChecks(
        IMessageDelivery delivery, string hubPath)
    {
        if (delivery.Message is MoveNodeRequest move)
        {
            // Within a partition: the delete demand. Into another partition: Delete itself, because
            // the node's authorship travels with it (MeshExtensions.MoveEntitlement).
            yield return (GetNamespace(move.SourcePath), DeletePermission.SamePartition(move.SourcePath, move.TargetPath)
                ? DeletePermission.RequiredFor(move.SourcePath)
                : Permission.Delete);
            yield return (GetNamespace(move.TargetPath), Permission.Create);
        }
        else
        {
            yield return (hubPath, Permission.Update);
        }
    }

    private static string GetNamespace(string path)
    {
        var lastSlash = path.LastIndexOf('/');
        return lastSlash > 0 ? path[..lastSlash] : path;
    }
}

/// <summary>
/// Response for node move request.
/// </summary>
/// <param name="Node">The moved node at its new path, or null if failed</param>
public record MoveNodeResponse(MeshNode? Node)
{
    /// <summary>Inline <see cref="Data.ActivityLog"/> — move completes synchronously.</summary>
    public ActivityLog? Log { get; init; }

    /// <summary>
    /// Error message if the move failed.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Indicates if the move was successful.
    /// </summary>
    public bool Success => Error == null && Node != null;

    /// <summary>
    /// The rejection reason if the move was rejected.
    /// </summary>
    public NodeMoveRejectionReason? RejectionReason { get; init; }

    /// <summary>
    /// Creates a successful move response.
    /// </summary>
    public static MoveNodeResponse Ok(MeshNode node) => new(node);

    /// <summary>
    /// Creates a failed move response with an error message.
    /// </summary>
    public static MoveNodeResponse Fail(string error, NodeMoveRejectionReason reason = NodeMoveRejectionReason.Unknown)
        => new((MeshNode?)null) { Error = error, RejectionReason = reason };
}

/// <summary>
/// Reasons why a node move request can be rejected.
/// </summary>
public enum NodeMoveRejectionReason
{
    /// <summary>
    /// Unknown or unspecified reason.
    /// </summary>
    Unknown,

    /// <summary>
    /// The source node was not found.
    /// </summary>
    SourceNotFound,

    /// <summary>
    /// A node already exists at the target path.
    /// </summary>
    TargetAlreadyExists,

    /// <summary>
    /// Move validation failed.
    /// </summary>
    ValidationFailed,

    /// <summary>
    /// The move was NOT evaluated: a check it depends on could not be established (#1446).
    /// See <see cref="NodeCreationRejectionReason.Unavailable"/>.
    /// </summary>
    Unavailable
}

/// <summary>
/// Permission attribute for CreateNodeRequest that maps the required permission
/// based on the node type being created. Thread/ThreadMessage nodes require
/// Thread permission; Comment nodes require Comment permission; all others require Create.
/// </summary>
public class CreateNodePermissionAttribute() : RequiresPermissionAttribute(Permission.Create)
{
    /// <summary>
    /// Maps node types to their required permission for creation.
    /// Thread and ThreadMessage → Thread; Comment → Comment; default → Create.
    /// </summary>
    /// <remarks>
    /// <c>MeshWeaverInstance</c> sits with ApiToken on <see cref="Permission.Api"/>: registering an
    /// installation is self-service credential creation in the user's OWN partition, the same class
    /// of act as minting a personal token. It grants no access by itself — what the instance may
    /// pull lives in admin-owned <c>PluginGrant</c> nodes under the Admin partition, which this
    /// permission deliberately does not reach.
    /// </remarks>
    public static Permission GetPermissionForNodeType(string? nodeType)
        => nodeType switch
        {
            "Thread" or "ThreadMessage" => Permission.Thread,
            "Comment" => Permission.Comment,
            "ApiToken" or "ModelProvider" or "MeshWeaverInstance" => Permission.Api,
            _ => Permission.Create
        };

    /// <inheritdoc />
    public override IEnumerable<(string Path, Permission Permission)> GetPermissionChecks(
        IMessageDelivery delivery, string hubPath)
    {
        var permission = delivery.Message is CreateNodeRequest req
            ? GetPermissionForNodeType(req.Node.NodeType)
            : Permission.Create;

        yield return (hubPath, permission);
    }
}

/// <summary>
/// The bridge between a failed <see cref="CreateNodeResponse"/> and the exception the
/// <c>IObservable&lt;MeshNode&gt;</c> create contract throws.
///
/// <para>🚨 <b>The typed reason used to be discarded at that boundary.</b> Both
/// <c>MeshService.CreateNode</c> and the since-deleted <c>HubNodePersistence.CreateNode</c> mapped
/// <see cref="NodeCreationRejectionReason.NodeAlreadyExists"/> to a bare
/// <see cref="InvalidOperationException"/> carrying the reason only in its MESSAGE — so every
/// caller that needed to tell "this path is already taken" from "validation failed" had to parse
/// English. `MeshNodeExtensions.IsAlreadyExistsRace` does exactly that, and matches
/// <c>"Node already exists:"</c> — which silently misses the third producer's wording,
/// <c>"Node already exists at path:"</c> (MeshExtensions). Two of three.</para>
///
/// <para>The reason now rides on <see cref="Exception.Data"/> under
/// <see cref="RejectionReasonKey"/>, so classification is typed. The message check remains as a
/// fallback for any producer that throws directly, and is deliberately prefix-only so it covers
/// BOTH wordings.</para>
/// </summary>
public static class NodeCreationFailure
{
    /// <summary>Key under which <see cref="CreateNodeResponse.RejectionReason"/> is carried on
    /// <see cref="Exception.Data"/>.</summary>
    public const string RejectionReasonKey = "MeshWeaver.NodeCreationRejectionReason";

    /// <summary>
    /// 🚨 Key under which <see cref="CreateNodeResponse.NodeError"/> is carried on
    /// <see cref="Exception.Data"/> (#3510) — so a caller that only ever sees the EXCEPTION can act
    /// on the structured <see cref="MeshNodeErrorCode"/> instead of pattern-matching a sentence.
    ///
    /// <para><see cref="RejectionReasonKey"/> cannot stand in for it: a rejection reason says why a
    /// create was JUDGED, and <see cref="MeshNodeErrorCode.OwnerDisposing"/> says there was no
    /// judgement at all — the activation went away owing one. Collapsing the two would tell a
    /// caller its request had been refused when it had never been evaluated, which is exactly the
    /// mistake #3050 corrected one branch over.</para>
    /// </summary>
    public const string NodeErrorKey = "MeshWeaver.MeshNodeError";

    /// <summary>
    /// 🚨 Key under which the KEYED refusal is carried on <see cref="Exception.Data"/> (#4507).
    ///
    /// <para>The sanctioned create surface — <c>IMeshService.CreateNode</c> — reports failure as an
    /// EXCEPTION, so everything on the response that is not the message dies at this boundary. That
    /// is where the localized half of the refusal was being lost: the one viewer surface for a
    /// failed create (the Create form's error dialog) only ever sees <c>ex.Message</c>, which is
    /// <see cref="CreateNodeResponse.Error"/> and therefore English by contract. Carrying the
    /// <see cref="LogMessage"/> across lets that dialog render the SAME sentence in the viewer's
    /// language — read it with <see cref="RefusalText"/>.</para>
    /// </summary>
    public const string RefusalKey = "MeshWeaver.NodeCreationRefusal";

    /// <summary>
    /// The exception for a failed create, with the typed reason attached. One place, so the two
    /// create surfaces cannot drift in either the mapping or the stamping.
    /// </summary>
    public static Exception ToException(this CreateNodeResponse response, string path)
    {
        Exception ex = response.RejectionReason switch
        {
            NodeCreationRejectionReason.ValidationFailed =>
                new UnauthorizedAccessException(response.Error ?? "Access denied"),
            NodeCreationRejectionReason.NodeAlreadyExists =>
                new InvalidOperationException($"Node already exists: {path}"),
            _ => new InvalidOperationException(response.Error ?? "Node creation failed")
        };
        ex.Data[RejectionReasonKey] = response.RejectionReason;
        if (response.NodeError is { } nodeError)
            ex.Data[NodeErrorKey] = nodeError;
        // The refusal the handler KEYED, so the exception-only surfaces keep the localizable half.
        // Last message, exactly as DataExtensions reads a DataChangeResponse's transcript: the
        // failure is appended last by Transcript, and a create that carried earlier lines (validator
        // decisions) still ends on the one that explains the refusal.
        if (response.Log?.Messages is [.., var refusal] && !string.IsNullOrEmpty(refusal.MessageKey))
            ex.Data[RefusalKey] = refusal;
        return ex;
    }

    /// <summary>
    /// The BULK twin (#4507, raised in review on #4512). <c>IMeshService.CreateNodes</c> reports
    /// failure by throwing exactly as the singular surface does, and it used to hand-roll its own
    /// <see cref="NodeCreationRejectionReason"/> switch — so a bulk caller lost BOTH the localizable
    /// refusal this change introduced AND the typed reason the singular leg has carried since #3407.
    /// Routing both verbs through one helper is what keeps them from drifting again.
    ///
    /// <para>There is no <c>path</c> parameter and no <c>NodeAlreadyExists</c> arm: a batch has no
    /// single offending path (the response names it in <see cref="CreateNodesResponse.FailedPath"/>
    /// when it is attributable), and an existing path is SKIPPED by this verb and reported in
    /// <see cref="CreateNodesResponse.Existing"/> rather than refused.</para>
    /// </summary>
    /// <param name="response">The failed bulk response.</param>
    /// <returns>The exception, with the typed reason and any keyed refusal attached.</returns>
    public static Exception ToException(this CreateNodesResponse response)
    {
        Exception ex = response.RejectionReason switch
        {
            NodeCreationRejectionReason.ValidationFailed =>
                new UnauthorizedAccessException(response.Error ?? "Access denied"),
            _ => new InvalidOperationException(response.Error ?? "Bulk node creation failed"),
        };
        ex.Data[RejectionReasonKey] = response.RejectionReason;
        if (response.Log?.Messages is [.., var refusal] && !string.IsNullOrEmpty(refusal.MessageKey))
            ex.Data[RefusalKey] = refusal;
        return ex;
    }

    /// <summary>
    /// The keyed refusal <see cref="ToException(CreateNodeResponse,string)"/> and
    /// <see cref="ToException(CreateNodesResponse)"/> stamp, or <c>null</c> when the failure carried
    /// none — which is the honest answer for an upstream sentence nobody here authored. Render it
    /// with <c>message.Localize(host.ViewerLocale())</c>; fall back to
    /// <see cref="Exception.Message"/>, which is the same sentence in English.
    /// </summary>
    /// <param name="ex">The exception a create surface threw.</param>
    /// <returns>The keyed refusal, or null.</returns>
    public static LogMessage? RefusalText(this Exception ex)
        => ex.Data[RefusalKey] as LogMessage;

    /// <summary>
    /// The one-line transcript a refusal travels on — the create legs' equivalent of the upsert
    /// handler's <c>baseActivity.Append(refusal.ToLogMessage(Error))</c>, and the reason both
    /// <c>Fail(LocalizableText, …)</c> overloads produce the same readable shape.
    ///
    /// <para>🚨 Built through <see cref="LocalizableText.ToLogMessage"/> on purpose: that is the one
    /// place the key, the English fallback and the argument REDUCTION (a domain object stored as
    /// JSON would otherwise render as raw JSON for one viewer and as its <c>ToString</c> for
    /// another, the <c>StreamIdentity</c> trap of #3282) are applied together.</para>
    /// </summary>
    /// <param name="category">The activity category — <c>"NodeCreation"</c> or <c>"BulkNodeCreation"</c>.</param>
    /// <param name="refusal">The refusal, English plus catalog key.</param>
    /// <param name="path">The node the refusal is about, when known.</param>
    /// <returns>A completed, failed transcript carrying exactly the refusal.</returns>
    internal static ActivityLog Transcript(string category, LocalizableText refusal, string? path = null)
        => new ActivityLog(category)
            {
                HubPath = path,
                AffectedPaths = path is { Length: > 0 }
                    ? ImmutableList<string>.Empty.Add(path)
                    : ImmutableList<string>.Empty,
            }
            .Append(refusal.ToLogMessage(Microsoft.Extensions.Logging.LogLevel.Error))
            with
            {
                End = DateTime.UtcNow,
                Status = ActivityStatus.Failed,
            };

    /// <summary>
    /// Whether a create failed because the path was already taken — typed first, message second.
    ///
    /// <para>The prefix is <c>"Node already exists"</c> without a colon ON PURPOSE: the producers
    /// word it two ways (<c>"…: {path}"</c> and <c>"…at path: {path}"</c>) and a caller classifying
    /// this must not depend on which one it met.</para>
    /// </summary>
    public static bool IsNodeAlreadyExists(this Exception ex)
        => (ex.Data[RejectionReasonKey] is NodeCreationRejectionReason reason
            && reason == NodeCreationRejectionReason.NodeAlreadyExists)
           || ex.Message.StartsWith("Node already exists", StringComparison.Ordinal);
}
