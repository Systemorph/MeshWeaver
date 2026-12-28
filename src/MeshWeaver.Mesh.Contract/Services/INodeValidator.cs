using System.Reactive;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;

namespace MeshWeaver.Mesh.Services;

/// <summary>
/// Unified validator interface for all node operations.
/// Replaces INodeReadValidator, INodeCreationValidator, INodeUpdateValidator, INodeDeletionValidator.
/// </summary>
public interface INodeValidator
{
    /// <summary>
    /// Validates a node operation. Returns an observable that emits exactly one
    /// <see cref="NodeValidationResult"/> and completes — reactive surface, no
    /// <c>await</c>/<c>ToTask</c> in consumers (composes via SelectMany / Concat).
    /// </summary>
    IObservable<NodeValidationResult> Validate(NodeValidationContext context);

    /// <summary>
    /// Operations this validator handles. Empty collection means all operations.
    /// Use this to create validators that only handle specific operations.
    /// </summary>
    IReadOnlyCollection<NodeOperation> SupportedOperations { get; }
}

/// <summary>
/// Marker for <see cref="INodeValidator"/>s whose enforcement is authoritative ONLY on
/// the owning per-node hub — RLS and structural-partition guards, re-checked there via the
/// <c>[RequiresPermission]</c> pipeline and the Create/Delete handlers. The client-side
/// update pipeline (<c>IMeshService.UpdateNode</c>) SKIPS these: running a permission /
/// partition check on the <em>caller's</em> hub is both redundant with the owner's check
/// and unreliable (the caller may not resolve the owner's effective permissions — the
/// cause of the cache-only-write-gate CI flakes). App-integrity validators (version,
/// name, …) do NOT implement this marker and therefore run client-side, so
/// <c>UpdateNode</c> surfaces their rejection before issuing the write.
/// </summary>
public interface IOwnerEnforcedNodeValidator
{
}

/// <summary>
/// Marker for an Update-capable <see cref="INodeValidator"/> whose rule turns on the node's TYPE, so
/// a write that RETYPES a node must be judged by it on every update route. The upsert
/// (<c>CreateOrUpdateNodeRequest</c>) runs no validator chain on its update branch. When that
/// branch changes a node's NodeType, it runs the validators carrying this marker, with an
/// <see cref="NodeOperation.Update"/> context, before it writes. Otherwise a node created as
/// one type and retyped there would skip a rule its create would have met.
/// <c>PolicyPlacementValidator</c> is the first such rule.
/// </summary>
public interface INodeTypeTransitionValidator
{
}

/// <summary>
/// Marker for a Read-capable <see cref="INodeValidator"/> that admits a read by
/// <see cref="MeshWeaver.Mesh.Security.WellKnownUsers.System"/> UNCONDITIONALLY — whatever the node
/// and whatever any other node in the mesh holds. Row-level security is the one in the platform
/// (its system bypass is its first line).
///
/// <para><b>What the marker licenses.</b> A secured read answered as System is then exactly the raw
/// read: no grant, membership or policy can move its result. So a LIVE secured query running as
/// System may skip the re-read for a change that cannot touch its rows, exactly as a raw query does
/// (<c>NodeTypeChangeRelevance</c>, Doc/Architecture/LiveQueryRequeryCost). A Read validator WITHOUT
/// this marker switches that pruning off for every System query in the mesh — the safe direction:
/// the re-read simply runs, as it always used to.</para>
///
/// <para>🚨 Only implement it when the claim holds by construction. A validator whose verdict for
/// System could depend on another node (a grant, a flag, a parent) must NOT carry it, or a System
/// live query would miss a change that moved its result.</para>
/// </summary>
public interface ISystemReadTransparentNodeValidator
{
}

/// <summary>
/// Context for node validation containing all relevant information.
/// </summary>
public record NodeValidationContext
{
    /// <summary>
    /// The operation being validated.
    /// </summary>
    public required NodeOperation Operation { get; init; }

    /// <summary>
    /// The node being operated on.
    /// For Create: the new node being created.
    /// For Read: the node being read.
    /// For Update: the updated node (new state).
    /// For Delete: the node being deleted.
    /// </summary>
    public required MeshNode Node { get; init; }

    /// <summary>
    /// For Update operations, the existing node before modification.
    /// Null for other operations.
    /// </summary>
    public MeshNode? ExistingNode { get; init; }

    /// <summary>
    /// The original request object (CreateNodeRequest, DeleteNodeRequest).
    /// Null for Read operations and for the canonical stream.Update write path
    /// (which carries no request object — RLS runs on the patch via RlsDataValidator).
    /// </summary>
    public object? Request { get; init; }

    /// <summary>
    /// The current user's access context.
    /// May be null for anonymous operations.
    /// </summary>
    public AccessContext? AccessContext { get; init; }

    /// <summary>
    /// For Delete operations, the root path of the cascade this node is being deleted as
    /// part of — the original <c>DeleteNodeRequest.Path</c>. Equal to <see cref="Node"/>'s
    /// path when the node is the delete root; an ancestor path when the node is a descendant
    /// pulled in by a recursive delete; null when unknown (e.g. a standalone
    /// <c>ValidateDeleteRequest</c> with no cascade context). Invariant validators use this
    /// to tell "the whole partition is going away" apart from "this single node is being
    /// removed while its partition stays".
    /// </summary>
    public string? DeleteCascadeRootPath { get; init; }

    /// <summary>
    /// The ONE resolution of "does this node's NodeType own its partition?" that the checks of THIS
    /// operation share (<c>PartitionOwningTypes.OwnsPartitionOnce</c>). A fresh context is built per
    /// operation, so the memo cannot outlive it or cross users; see
    /// <see cref="PartitionOwnershipMemo"/> for why sharing it is a deliberate semantic change and
    /// for the window that is deliberately NOT collapsed.
    /// </summary>
    public PartitionOwnershipMemo PartitionOwnership { get; init; } = new();

    /// <summary>
    /// For a Read: true when the read is a POINT read — addressed to <see cref="Node"/>'s own path
    /// (the node hub's own data read) — and false for a row a listing or query is filtering. Only a
    /// point read may be admitted by a node type's declared point read
    /// (<see cref="MeshWeaver.Mesh.Security.DeclaredPointRead"/>), so a node admitted that way never
    /// appears in a listing. Defaults to false: a seam that does not say it serves a point read is
    /// treated as a listing, which is the closed direction.
    /// </summary>
    public bool IsPointRead { get; init; }

    /// <summary>
    /// For a Create that RELOCATES a stored node (the copy leg of a move): that stored source, as the
    /// create handler READ and VERIFIED it — the requester holds the move entitlement on it (or is
    /// the platform) and it has the new node's NodeType. Null for every other create, and never taken
    /// from the message: <see cref="CreateNodeRequest.AuthorshipFrom"/> is only a claim. A validator
    /// may treat content equal to this source's as carried rather than newly written.
    /// </summary>
    public MeshNode? RelocatedFrom { get; init; }
}

/// <summary>
/// Unified validation result for all node operations. A result carries either an error
/// (<see cref="IsValid"/>=false + <see cref="ErrorMessage"/>) or an advisory warning
/// (<see cref="IsValid"/>=true + non-null <see cref="Warning"/>) — the latter is used
/// by delete handlers to require explicit user confirmation via
/// <c>DeleteNodeRequest.ConfirmWarnings</c>.
/// </summary>
public record NodeValidationResult(bool IsValid, string? ErrorMessage = null, NodeRejectionReason Reason = NodeRejectionReason.Unknown)
{
    /// <summary>
    /// Advisory message from a validator that accepts the operation but wants the caller
    /// to be aware of a condition (e.g., "the subtree contains 50 nodes — proceed?").
    /// Only meaningful when <see cref="IsValid"/> is true. Delete handlers gate warnings
    /// behind <c>DeleteNodeRequest.ConfirmWarnings</c> — first request returns the
    /// warnings so the UI can confirm, second request (with flag set) proceeds.
    /// </summary>
    public string? Warning { get; init; }

    /// <summary>
    /// Creates a successful validation result.
    /// </summary>
    public static NodeValidationResult Valid() => new(true);

    /// <summary>
    /// Creates a successful validation result carrying an advisory warning.
    /// </summary>
    public static NodeValidationResult ValidWithWarning(string warning) =>
        new(true) { Warning = warning };

    /// <summary>
    /// Creates a failed validation result with an error message.
    /// </summary>
    public static NodeValidationResult Invalid(string error, NodeRejectionReason reason = NodeRejectionReason.ValidationFailed)
        => new(false, error, reason);

    /// <summary>
    /// Creates an unauthorized validation result.
    /// </summary>
    public static NodeValidationResult Unauthorized(string? message = null)
        => new(false, message ?? "Access denied", NodeRejectionReason.Unauthorized);

    /// <summary>
    /// Creates a node not found validation result.
    /// </summary>
    public static NodeValidationResult NotFound(string? path = null)
        => new(false, path != null ? $"Node not found at path: {path}" : "Node not found", NodeRejectionReason.NodeNotFound);

    /// <summary>
    /// Creates a "could not be established" result — the validator reached NO decision because a
    /// read it depends on did not answer. See <see cref="NodeRejectionReason.Unavailable"/> for why
    /// this must never be collapsed into <see cref="Unauthorized"/>.
    /// </summary>
    public static NodeValidationResult Unavailable(string message)
        => new(false, message, NodeRejectionReason.Unavailable);
}

/// <summary>
/// Per-node-type access rule that replaces the standard RLS permission check.
/// Register via DI to provide custom access logic for specific node types.
/// When RlsNodeValidator encounters a node whose type has a registered access rule,
/// it delegates to the rule instead of checking AccessAssignment permissions.
/// </summary>
public interface INodeTypeAccessRule
{
    /// <summary>
    /// The node type this rule applies to (e.g. "VUser").
    /// </summary>
    string NodeType { get; }

    /// <summary>
    /// Operations this rule handles. Must be a subset of the RLS validator's operations.
    /// </summary>
    IReadOnlyCollection<NodeOperation> SupportedOperations { get; }

    /// <summary>
    /// Checks whether the given user/context has access for the operation.
    /// Returns an observable that emits <c>true</c> to allow / <c>false</c> to deny.
    /// Reactive surface — composes with the rest of the data-layer chain without
    /// awaiting hub round-trips.
    /// </summary>
    IObservable<bool> HasAccess(NodeValidationContext context, string? userId);
}

/// <summary>
/// An <see cref="INodeTypeAccessRule"/> that also speaks for permissions OUTSIDE the CRUD four —
/// <see cref="Permission.Comment"/>, <see cref="Permission.Thread"/>, <see cref="Permission.Execute"/>
/// and the like — on the node it governs.
///
/// <para><b>Why a second interface.</b> <see cref="INodeTypeAccessRule.SupportedOperations"/> is
/// expressed in <see cref="NodeOperation"/>s, so a rule could never have an opinion about a
/// <c>[RequiresPermission(Permission.Thread)]</c> delivery at its own node: the delivery gate maps
/// only Read/Update/Delete to an operation (<see cref="NodeTypeAccessRuleGate.SubjectOperationFor"/>)
/// and left every other permission to the raw path fold. A node type that must declare "who may use
/// THIS node" for a non-CRUD permission — a conversation that a person may write into without
/// holding a write grant on the data around it — had no declared place to say so.</para>
///
/// <para><b>Same contract as the CRUD half.</b> Consulted ONLY after the standard fold DENIED, and
/// only about the node at the hub being addressed (the node the rule governs) — never about a node
/// that does not exist yet, so <see cref="Permission.Create"/> is never asked here. A rule that
/// refuses leaves the denial standing; a rule that faults or completes empty is
/// <see cref="PermissionCheckOutcome.Undetermined(string)"/>, still fail-closed
/// (<see cref="NodeTypeAccessRuleGate.EvaluatePermission"/>). The CRUD permissions are never routed
/// here: they are decided through <see cref="INodeTypeAccessRule.HasAccess"/>, so a rule cannot give
/// two different answers to one question.</para>
/// </summary>
public interface INodeTypePermissionRule : INodeTypeAccessRule
{
    /// <summary>
    /// The non-CRUD permissions this rule decides on its own node. Read, Create, Update and Delete
    /// listed here are ignored (<see cref="NodeTypeAccessRuleSet.FindPermissionRule"/>).
    /// </summary>
    IReadOnlyCollection<Permission> SupportedPermissions { get; }

    /// <summary>
    /// Whether <paramref name="userId"/> holds <paramref name="permission"/> on
    /// <paramref name="node"/>. Emits <c>true</c> to grant, <c>false</c> to leave the denial standing.
    /// </summary>
    /// <param name="node">The node the rule governs — the subject of the check.</param>
    /// <param name="accessContext">The caller's context as the asking seam captured it; may be null.</param>
    /// <param name="userId">The identity being decided for.</param>
    /// <param name="permission">One of <see cref="SupportedPermissions"/>.</param>
    /// <returns>One verdict.</returns>
    IObservable<bool> HasPermission(MeshNode node, AccessContext? accessContext, string? userId, Permission permission);
}

/// <summary>
/// Unified rejection reasons for all node operations.
/// </summary>
public enum NodeRejectionReason
{
    /// <summary>
    /// Unknown or unspecified reason.
    /// </summary>
    Unknown,

    /// <summary>
    /// General validation failure.
    /// </summary>
    ValidationFailed,

    /// <summary>
    /// User is not authorized to perform the operation.
    /// </summary>
    Unauthorized,

    /// <summary>
    /// The requested node was not found.
    /// </summary>
    NodeNotFound,

    /// <summary>
    /// A node already exists at the specified path.
    /// </summary>
    NodeAlreadyExists,

    /// <summary>
    /// The specified NodeType is invalid or not registered.
    /// </summary>
    InvalidNodeType,

    /// <summary>
    /// The node path is invalid.
    /// </summary>
    InvalidPath,

    /// <summary>
    /// Cannot delete a node that has children (when recursive=false).
    /// </summary>
    HasChildren,

    /// <summary>
    /// Concurrent modification conflict.
    /// </summary>
    ConcurrencyConflict,

    /// <summary>
    /// The node is hidden from the user.
    /// </summary>
    NodeHidden,

    /// <summary>
    /// The validator reached NO decision: a read it depends on could not be established (#1446).
    ///
    /// <para>🚨 Deliberately distinct from <see cref="Unauthorized"/>, and the distinction is the
    /// whole point. "Denied" is a statement about the caller's entitlements; this is a statement
    /// about the infrastructure. Collapsing the two sends a correctly-entitled user to request
    /// permissions they already hold, and — worse — makes an availability incident look like a
    /// policy decision, so nobody goes looking for the read that starved. Same reasoning, and the
    /// same vocabulary, as <c>CompilationStatus.Unavailable</c> (#1218) and
    /// <c>PermissionCheckOutcome.Undetermined</c>.</para>
    ///
    /// <para>Still fail-CLOSED: the operation does not proceed. It simply stops claiming to know
    /// why.</para>
    /// </summary>
    Unavailable
}

/// <summary>
/// Post-creation handler invoked after a node is successfully persisted.
/// Used for side effects like granting initial access to the creator.
/// Register via DI as a singleton; matched by NodeType.
/// </summary>
public interface INodePostCreationHandler
{
    /// <summary>
    /// The node type this handler applies to (e.g. "Organization"), used by the default
    /// <see cref="Matches"/>. A handler that matches STRUCTURALLY overrides <see cref="Matches"/>
    /// and this property is then only a diagnostic label.
    /// </summary>
    string NodeType { get; }

    /// <summary>
    /// Does this handler apply to <paramref name="createdNode"/>? The default is the historical
    /// rule — case-insensitive equality with <see cref="NodeType"/>.
    ///
    /// <para>🚨 The creation-side twin of <see cref="INodePostDeletionHandler.Matches"/> (#3436): a
    /// NodeType string cannot name a partition-owning type declared in mesh CONTENT
    /// (<c>Crm/Client</c>), so the handler that makes such a root a whole partition — its creator's
    /// Admin grant, its <c>Admin/Partition</c> definition — answers from the node's SHAPE instead.
    /// Without the seam a top-level instance of such a type was created without an owner.</para>
    /// </summary>
    /// <param name="createdNode">The persisted node.</param>
    /// <returns><c>true</c> when <see cref="Handle"/> should run for this node.</returns>
    bool Matches(MeshNode createdNode) =>
        !string.IsNullOrEmpty(createdNode.NodeType)
        && NodeType.Equals(createdNode.NodeType, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Executes after the node has been saved to persistence. Reactive — returns
    /// <see cref="IObservable{T}"/> (never Task); compose any mesh writes with the reactive
    /// primitives. Failures are logged; whether they also FAIL the create is controlled by
    /// <see cref="FailsCreateOnError"/> (default best-effort).
    /// </summary>
    /// <param name="createdNode">The persisted node</param>
    /// <param name="createdBy">The ObjectId of the creating user (may be null)</param>
    IObservable<Unit> Handle(MeshNode createdNode, string? createdBy);

    /// <summary>
    /// When <c>true</c>, a failure of <see cref="Handle"/> FAULTS the create — the
    /// <c>CreateNodeResponse</c> comes back as a failure instead of a silent Ok. Use it when the
    /// side effect is a REQUIRED part of the create's contract: e.g. granting the creator
    /// ownership of a brand-new partition — a Space that "created successfully" but left its
    /// creator without the owner <c>AccessAssignment</c> is a broken, un-navigable node, and
    /// swallowing that error (the old <c>.Catch(Observable.Empty)</c>) is exactly the band-aid
    /// that shipped ownerless spaces. Default <c>false</c> keeps best-effort seeds
    /// (composer/settings defaults) log-and-continue. Only <see cref="Handle"/> is gated;
    /// <see cref="GetAdditionalNodes"/> writes never fail the create: one the store could not be reached for
    /// is written when the store answers again (<see cref="PendingWriteLedger"/>), any other failure is logged.
    /// </summary>
    bool FailsCreateOnError => false;

    /// <summary>
    /// Returns additional nodes that should be created as side effects of the primary node creation.
    /// These are persisted directly (bypassing the hub message pipeline) to avoid deadlocks.
    /// Default implementation returns empty.
    /// </summary>
    /// <param name="createdNode">The persisted node</param>
    /// <returns>Additional nodes to persist</returns>
    IEnumerable<MeshNode> GetAdditionalNodes(MeshNode createdNode) => [];
}

/// <summary>
/// Post-deletion handler invoked after a node (and, for a recursive delete, its subtree)
/// has been successfully removed from persistence — the deletion-side mirror of
/// <see cref="INodePostCreationHandler"/>. Used for side effects that must follow the
/// node's removal, e.g. tearing down the backing partition store when a partition-owning
/// root (<c>Space</c>) is deleted. Register via DI as a singleton; matched by NodeType.
/// Handlers run only for the ROOT of the delete operation, not for every descendant.
/// </summary>
public interface INodePostDeletionHandler
{
    /// <summary>
    /// The node type this handler applies to (e.g. "Space"), used by the default
    /// <see cref="Matches"/>. A handler that matches STRUCTURALLY overrides
    /// <see cref="Matches"/> and this property is then only a diagnostic label.
    /// </summary>
    string NodeType { get; }

    /// <summary>
    /// Does this handler apply to <paramref name="deletedNode"/>? The default is the
    /// historical rule — case-insensitive equality with <see cref="NodeType"/>.
    ///
    /// <para>🚨 <b>The seam exists because a NodeType string cannot express every deletion-side
    /// side effect</b> (MeshWeaver#3436). Tearing down a partition's backing store has to fire for
    /// EVERY partition root, and a partition root can carry a NodeType declared in mesh CONTENT
    /// (<c>Store/Plugin</c>) that no <c>src/</c>-side registration, allow-list or
    /// <c>OwnsPartition</c> scan can enumerate — including one installed after boot. Such a
    /// handler answers <see cref="PartitionDefinition.IsPartitionRoot"/> here instead, and is
    /// therefore complete by construction rather than by a list somebody has to remember to
    /// extend. Keying it on the type was how two hand-maintained registrations came to stand for
    /// "every partition-owning type", and how the third one leaked four schemas.</para>
    /// </summary>
    /// <param name="deletedNode">The node as it was loaded before deletion.</param>
    /// <returns><c>true</c> when <see cref="Handle"/> should run for this node.</returns>
    bool Matches(MeshNode deletedNode) =>
        !string.IsNullOrEmpty(deletedNode.NodeType)
        && NodeType.Equals(deletedNode.NodeType, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Executes after the node has been removed from persistence. Reactive — returns
    /// <see cref="IObservable{T}"/> (never Task); compose any mesh writes with the reactive
    /// primitives. Failures are logged and surfaced as warnings on the deletion activity —
    /// they never un-delete the node, so the response stays Ok.
    /// </summary>
    /// <param name="deletedNode">The node as it was loaded before deletion</param>
    /// <param name="deletedBy">The ObjectId of the deleting user (may be null)</param>
    IObservable<Unit> Handle(MeshNode deletedNode, string? deletedBy);
}
