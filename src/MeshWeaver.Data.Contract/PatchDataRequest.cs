using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using MeshWeaver.Messaging.Security;

namespace MeshWeaver.Data;

/// <summary>
/// Partial-update request against a workspace reference. The hub handler resolves
/// <c>Reference</c> to its synchronization stream and applies <c>Patch</c> as a
/// JSON merge patch on the current value via <c>stream.Update(...)</c>.
/// Unlike <see cref="PatchDataChangeRequest"/> (which is the stream-sync protocol
/// and requires a pre-existing <c>StreamId</c>), this is a user-facing primitive
/// for one-off writes without a subscription.
/// </summary>
[RequiresPermission(Permission.Update)]
public record PatchDataRequest(WorkspaceReference Reference, RawJson Patch)
    : IRequest<PatchDataResponse>
{
    /// <summary>Identifier of the actor performing the change, if known.</summary>
    public string? ChangedBy { get; init; }

    /// <summary>
    /// The writer's BASE value at exactly the leaves <see cref="Patch"/> changes (same nested shape),
    /// i.e. the old value the diff was computed against. Lets the owner THREE-WAY merge a reordered/stale
    /// cross-hub patch instead of blindly applying last-write-wins: a field unchanged since this base
    /// applies as-is, a string changed on both sides merges by splice, a scalar changed on both sides is
    /// refused (keeping the newer live value). <c>null</c> ⇒ the legacy last-write-wins merge.
    /// See <c>MeshNodePatchMerge</c>.
    /// </summary>
    public RawJson? BaseValues { get; init; }

    /// <summary>
    /// The patch is ONE decision: when the owner refuses any of its fields (a conflict against
    /// <see cref="BaseValues"/>), it commits none of them and answers
    /// <see cref="MeshNodeErrorCode.Conflict"/>, so the writer decides again on fresh state.
    /// <para>The default (<c>false</c>) keeps the fields that did not conflict. That is right for
    /// independent fields and wrong for a guarded transition: a revoked invitation must not keep the
    /// acceptance time of the acceptance the owner refused (MeshWeaver#9586). An owner built before
    /// this member ignores it and keeps the default behaviour. Without <see cref="BaseValues"/>
    /// nothing is ever refused, so the member has no effect.</para>
    /// </summary>
    public bool AllOrNothing { get; init; }

    /// <summary>
    /// Set on the REPEAT of a write that a later write of the same writer has overtaken
    /// (MeshWeaver#9206): the entity version the write was based on when it was first sent. The owner
    /// applies the patch only while the entity is still at that version. Once anything newer was applied,
    /// a repeat that the entity already holds changes nothing, and any other repeat is refused as a whole
    /// with <see cref="MeshNodeErrorCode.Conflict"/> — an earlier write never replaces a later one.
    /// <para>The version decides, not the field values: a field changed and changed back looks untouched
    /// by its value. <c>null</c> for every first attempt. An owner built before this member ignores it and
    /// merges the patch against <see cref="BaseValues"/>.</para>
    /// </summary>
    public long? RepeatOfVersion { get; init; }
}

/// <summary>
/// Ack for <see cref="PatchDataRequest"/>. <c>Success</c> is <c>true</c> when the
/// stream applied the patch; <c>Version</c> carries the committed version so the
/// caller can reference it (e.g. in a subsequent optimistic-concurrency write).
/// </summary>
public record PatchDataResponse(bool Success, long Version)
{
    /// <summary>
    /// Inline <see cref="Data.ActivityLog"/> — patch completes synchronously.
    /// Carries merge outcome, validator decisions, stream-commit result.
    /// </summary>
    public ActivityLog? Log { get; init; }

    /// <summary>
    /// Free-text legacy error message. Prefer <see cref="NodeError"/> for
    /// structured failures — consumers can switch on the typed
    /// <see cref="MeshNodeErrorCode"/> instead of pattern-matching strings.
    /// Kept for back-compat with callers that only read <see cref="Error"/>.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Structured failure payload — populated by the owner-side handler when
    /// the operation fails with a recognizable cause (access denied,
    /// deserialization, conflict, etc.). Consumers translate this to a
    /// <see cref="MeshNodeStreamException"/> at the
    /// <c>MeshNodeStreamHandle</c> boundary; the Blazor layout-area pipeline
    /// renders a typed error card per <see cref="MeshNodeErrorCode"/>.
    /// <para>Both <see cref="NodeError"/> and <see cref="Error"/> are
    /// populated on failure — the latter is filled from
    /// <see cref="MeshNodeError.Message"/> so legacy string-only callers
    /// keep working.</para>
    /// </summary>
    public MeshNodeError? NodeError { get; init; }

    /// <summary>
    /// The version the patched ENTITY carries after this patch, as the OWNER committed it — the
    /// version it minted for an applied patch, or the live version when the patch changed nothing.
    /// Set on a successful MeshNode patch; <c>null</c> otherwise, and from an owner on an image that
    /// predates it. Not <see cref="PatchDataResponse.Version"/>, which is the hub's message version.
    /// <para>The writer's acknowledged node carries this version, so it can be named as a
    /// precondition (<c>DeleteNodeRequest.ExpectedVersion</c>) without a re-read (#6856). Before, the
    /// acknowledged node carried the writer's BASE version — one behind the owner — and naming it
    /// was refused as a conflict that never happened.</para>
    /// </summary>
    public long? CommittedVersion { get; init; }
}
