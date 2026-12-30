using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.ContentCollections;
using MeshWeaver.Data;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph;

/// <summary>Outcome of a <see cref="StaticRepoImporter.Import"/> run. <paramref name="Preserved"/> is
/// the number of live nodes a two-way import kept because they were newer on the server (see
/// <see cref="ImportConflictPolicy"/>) — BOTH kinds: kept-not-overwritten (the repo's copy differs) and
/// kept-not-pruned (the repo has no copy at all — a server-side addition). Non-zero means the mesh is
/// now AHEAD of the repo, so the caller must NOT advance its last-sync baseline until those changes are
/// committed back.</summary>
public sealed record StaticRepoImportResult(string Partition, string Fingerprint, string Outcome, int Count = 0, int Preserved = 0)
{
    /// <summary>
    /// The <see cref="Outcome"/> of an import that yielded: a running replica declares newer or more
    /// complete content for the partition (<see cref="IStaticRepoSource.DeclaredByReplica"/>), so
    /// this one wrote nothing and pruned nothing (MeshWeaver#10332).
    /// </summary>
    public const string SupersededOutcome = "SupersededByNewerReplica";

    /// <summary>
    /// The <see cref="Outcome"/> of an import that yielded because the record of what each replica
    /// declares could not be read or written while other replicas were running: importing without an
    /// order is what makes two replicas prune each other's nodes (MeshWeaver#10332).
    /// Not a verdict: a roll can recycle the record's owner, for example. So the owner of the source
    /// asks again on a bounded backoff, without waiting for the cluster's next membership change.
    /// </summary>
    public const string OrderUnknownOutcome = "DeclarationOrderUnknown";

    /// <summary>
    /// Whether this import yielded to another replica: it wrote and pruned nothing, and the owner of
    /// the source imports again when the cluster's membership changes.
    /// </summary>
    public bool Yielded => Outcome is SupersededOutcome or OrderUnknownOutcome;

    /// <summary>
    /// The commit whose content this import landed when that is NOT the one it was asked for: the
    /// newest commit was held for its platform floor, and this older one fits (MeshWeaver#10258).
    /// <see cref="DeclinedModules"/> and <see cref="UnverifiedFloorModules"/> then describe the held
    /// commit. Null otherwise.
    /// </summary>
    public string? FittingCommitSha { get; init; }

    /// <summary>
    /// The node paths this import actually WROTE (created or updated) — skipped-unchanged, claimed,
    /// preserved and failed nodes are absent. What a caller derives its recompile set from: only a
    /// node that really landed can leave a NodeType's assembly stale (an unchanged re-import writes
    /// nothing and must recompile nothing). The partition ROOT's write is not tracked — it lands
    /// through its own ensure path and is never a compile input. Empty on the Skipped/Failed
    /// outcomes, mirroring <c>InstallResult.WrittenPaths</c>.
    /// </summary>
    public ImmutableList<string> WrittenPaths { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The node paths this import PRUNED (deleted because the repo no longer carries them). A pruned
    /// <c>Source/Test</c> node affects its owning NodeType exactly like a written one — stale code
    /// must LEAVE the assembly — so recompile derivation takes the union of both lists.
    /// </summary>
    public ImmutableList<string> PrunedPaths { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// 🚨 The NodeType definition paths the source no longer carries that this import <b>refused to
    /// prune because the mesh still holds instances of them</b> — the retirement is PENDING, not
    /// done. Each is kept (with its own <c>Source/</c>/<c>Test/</c> subtree), stamped
    /// <see cref="NodeTypeDefinition.PendingRetirement"/>, named on the activity's ⏸ line, and
    /// counted as <see cref="Preserved"/> so the run is not <see cref="Converged"/>: the next sync
    /// asks the instance question again and completes the retirement once the instances are
    /// retyped or deleted.
    ///
    /// <para>Until 2026-09-08 this list named the types the import had pruned ANYWAY
    /// (<c>StrandedNodeTypePaths</c>), the instances left with no per-node hub. That is the sequence
    /// that took a client's record dark on <c>memex.systemorph.com</c> when a two-day-stale Crm sync
    /// finally delivered a retirement whose retype step had not happened on this portal. See
    /// <see cref="NodeTypeInstanceProbe"/> for the rule and its reasons.</para>
    /// </summary>
    public ImmutableList<string> HeldNodeTypePaths { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The part of <see cref="HeldNodeTypePaths"/> that an earlier import of the same partition had
    /// already held: the type carried that import's <see cref="NodeTypeDefinition.PendingRetirement"/>
    /// mark before this run began. The first attempt that held it keeps its log; a later one that finds
    /// only the same hold again has nothing new to say (<see cref="FoundNothingNew"/>, MeshWeaver#9588).
    /// </summary>
    public ImmutableList<string> HeldAgainNodeTypePaths { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// Whether the inline content files this import mirrored differ from the ones the previous import
    /// mirrored. The mirror writes every file on every run, so the number written cannot say this. True
    /// as well when no earlier import recorded its files: unknown is reported as changed.
    /// </summary>
    public bool ContentFilesChanged { get; init; }

    /// <summary>
    /// Whether the import found nothing a person has not been told already: every node it kept is a
    /// NodeType an earlier import had already held, and the source's content files are unchanged. The
    /// part the two "leave no trail" rules share (MeshWeaver#9588, MeshWeaver#8020).
    /// </summary>
    public bool FoundNothingNew =>
        !ContentFilesChanged
        && HeldNodeTypePaths.Count == HeldAgainNodeTypePaths.Count
        && Preserved == HeldAgainNodeTypePaths.Count;

    /// <summary>
    /// 🚨 The NodeType paths whose SOURCES this import held back because no bundle for this
    /// instance's framework identity carries the fingerprint they would produce — adopt-then-sync per
    /// NodeType (MeshWeaver#3845 hole 4; <c>Doc/Architecture/AdoptThenSyncPerNodeType</c>).
    ///
    /// <para>A DIFFERENT hold from <see cref="HeldNodeTypePaths"/>, which is a retirement the mesh
    /// still has instances for. This one is a delivery ordering: the type's bytes are here and
    /// serving, its sources match them, and the tree's newer sources wait for the bundle that was
    /// built from them. The caller that computed it (<c>GitHubSyncService</c>) sets this after the
    /// import so the one activity line every import path already logs can name the held types, and so
    /// the last-sync baseline is not advanced past content the mesh deliberately does not hold.</para>
    /// </summary>
    public ImmutableList<string> BundleHeldNodeTypePaths { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The modules this import did NOT write because each declares a platform floor above the
    /// running platform — the one per-module decline of policy <c>module-sync-per-manifest-hash</c>
    /// (<c>Doc/Architecture/ModuleSyncPerManifestHash</c>). Each entry is <c>module (≥ floor)</c>.
    /// Set by the caller that decided it (<c>GitHubSyncService</c>) so the one activity line every
    /// import path logs can name them; every sibling module synced. Empty when nothing was declined.
    /// </summary>
    public ImmutableList<string> DeclinedModules { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The modules this import did NOT write because each requires a newer version of a module this
    /// instance has loaded (a <c>requires</c> entry its loaded dependency does not satisfy; an absent
    /// dependency is not judged). A different
    /// remedy from <see cref="DeclinedModules"/>: the platform is not behind — the dependency is, and
    /// the import after a satisfying version loads syncs them. Each entry is
    /// <c>module (requires …)</c>. Empty when nothing was held on a requirement.
    /// </summary>
    public ImmutableList<string> UnmetRequirementModules { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The modules this import did NOT write because their sources changed after their platform floor
    /// was last stamped, while this instance runs behind a newer platform it knows of
    /// (<c>ModuleSyncDecision.HoldUnverifiedFloors</c>). A different remedy again: the floor declares
    /// nothing false — it is just not stamped for these sources yet — so they sync once the stamp lands
    /// or the platform rolls forward. Each entry is the module name; the platforms are carried apart
    /// (<see cref="UnverifiedFloorAvailablePlatform"/>). Empty when nothing was held this way.
    /// </summary>
    public ImmutableList<string> UnverifiedFloorModules { get; init; } = ImmutableList<string>.Empty;

    /// <summary>The newer platform this instance knew of when it held <see cref="UnverifiedFloorModules"/>,
    /// or null when it held none.</summary>
    public string? UnverifiedFloorAvailablePlatform { get; init; }

    /// <summary>
    /// How many source nodes this import could NOT land — the per-file failures the
    /// <c>ImportedWithErrors</c> outcome and the activity's ⚠ lines report.
    ///
    /// <para>🚨 This exists so the caller's last-sync guard can ask "did anything fail" instead of
    /// string-matching one outcome literal. It string-matched <c>"Failed"</c> only, and
    /// <c>ImportedWithErrors</c> is a DIFFERENT string — so a partial failure advanced
    /// <c>LastSyncCommitSha</c> past the commit whose nodes never landed, and
    /// <c>GitHubWebhookProcessor.SkipReason</c> then answered "already at this commit" for every
    /// later green build. The failure became permanent until the repo produced a new commit
    /// (#2229 item C); the invariant the guard's own comment states — "a FAILED import must ALSO
    /// not advance the baseline" — was never implemented for this outcome.</para>
    /// </summary>
    public int Failed { get; init; }

    /// <summary>
    /// 🚨 <b>Issue #4459 / #4456 — WHICH nodes did not land, and why.</b> The per-path twin of
    /// <see cref="Failed"/>, carried to the CALLER rather than only to the attempt activity's ⚠
    /// lines — the same argument <see cref="RefusedContent"/> already makes for content files.
    ///
    /// <para>Every other category the import can leave behind names its paths:
    /// <see cref="WrittenPaths"/>, <see cref="PrunedPaths"/>, <see cref="BlockedCreatePaths"/>,
    /// <see cref="HeldNodeTypePaths"/>, <see cref="RefusedContent"/>. Failures were the one reported
    /// as a bare NUMBER, and that is how one dropped node cost memex.systemorph.com an evening: a
    /// literal NUL byte in <c>Hosting/Deployment/Source/SelfUpdateRouting.cs</c> made Postgres refuse
    /// that one row, the import reported <c>ImportedWithContentErrors (41 node(s))</c> — naming
    /// neither the path nor even how many —, five Hosting NodeTypes parked on <c>CS0246</c>, and the
    /// operator's only visible symptom was a compile error on a symbol whose file is in git.</para>
    /// </summary>
    public ImmutableList<FailedImport> FailedPaths { get; init; } = ImmutableList<FailedImport>.Empty;

    /// <summary>
    /// The node paths this import could NOT create, for a reason no retry of the same pass can close,
    /// while the mesh has no node there at all. Two causes, one meaning:
    /// <list type="bullet">
    ///   <item>a CLAIM (a <see cref="SyncBehavior"/> other than <see cref="SyncBehavior.Include"/>, on
    ///     the node or an ancestor) refuses the create (issue #2211);</item>
    ///   <item>the node's <c>NodeType</c> is carried by no source in this pass and is absent from the
    ///     mesh, so the create pipeline would refuse it — the cross-partition/cross-repo case ordering
    ///     cannot help with, and a cycle where two nodes type each other (issue #2556).</item>
    /// </list>
    /// Non-empty means the source declares content that can never appear, and the <see cref="Outcome"/>
    /// is <c>ImportedWithBlockedCreates</c> — the import is recorded as a Warning rather than a
    /// Succeeded marker, so the next boot re-attempts instead of inheriting a green verdict for work
    /// that never happened. 🚨 It is deliberately NOT counted in <see cref="Failed"/>: a failure holds
    /// the caller's sync baseline so the SAME commit is retried, which is right for a node that might
    /// land next time and catastrophic for one that cannot — one unsatisfiable node would freeze every
    /// LATER commit of the repo too. Empty for a partition the operator decoupled wholesale ("sync:
    /// none" on its root), where declining everything IS the instruction.
    /// </summary>
    public ImmutableList<string> BlockedCreatePaths { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// How many WRITE REQUESTS this import posted to the mesh hub — the round-trip count, not the node
    /// count.
    ///
    /// <para>Plain creates travel in bulk (one <c>CreateNodesRequest</c> per chunk, which reaches
    /// storage as ONE <c>WriteMany</c> — on Postgres one batch per (schema, table) window), while
    /// updates, satellites and grants keep the per-node verb because their write has to route through
    /// the owning per-node hub. So this is <c>⌈bulk creates ÷ chunk⌉ + one per node written
    /// individually</c>, and on a first import of a whole partition it is a small fraction of
    /// <see cref="StaticRepoImportResult.Count"/>. It used to equal it exactly
    /// (Systemorph/MeshWeaver.Plugins#1013).</para>
    /// </summary>
    public int WriteRequests { get; init; }

    /// <summary>
    /// 🚨 <b>Issue #3101 — the owning nodes whose CONTENT SYNC was refused, each with the reason.</b>
    /// Non-empty means those Spaces' assets are NOT in the mesh and the <see cref="Outcome"/> is
    /// <c>ImportedWithRefusedContent</c>.
    ///
    /// <para>#3149 made the refusal escalate the outcome, which stops a green marker freezing the
    /// Space out of the mesh for ever. What it could not answer is <b>why</b>: the set was a list of
    /// bare paths, the response's <c>Error</c> was discarded at both call sites, and the activity
    /// summary was left guessing ("most often a delivery over the transport's size budget"). A
    /// caller — and the per-node ledger this import writes — now gets the transport's own verdict
    /// plus the producer's measurement: which file, how many packaged bytes, against which
    /// limit.</para>
    /// </summary>
    public ImmutableList<RefusedContentSync> RefusedContent { get; init; } =
        ImmutableList<RefusedContentSync>.Empty;

    /// <summary>
    /// 🚨 <b>Issue #3589.</b> True when this run could NOT ask the prune's question at all: the
    /// source listing came back incomplete (a TRUNCATED GitHub tree — HTTP 200, partial body), so
    /// "absent from the source" stopped being evidence of a deletion and
    /// <see cref="StaticRepoImporter.ComputePrunableNodes"/> returned empty before every other guard
    /// (#3614). Distinct from <c>PrunedPaths.Count == 0</c>, which cannot say WHY it is zero — the
    /// unfalsifiable silence the issue was reported on.
    /// </summary>
    public bool PruneRefused { get; init; }

    /// <summary>
    /// Why the list of the PARTITION's nodes had gaps, or null when it was whole. A delete takes everything
    /// below a node with it, so a pass that does not know what is there deletes nothing
    /// (<see cref="PruneRefused"/> is then true as well; MeshWeaver#10356). Creates and updates still land.
    /// Unlike a truncated source this is about the store at that moment, so the same commit is worth
    /// another try.
    /// </summary>
    public string? PartitionListGap { get; init; }

    /// <summary>
    /// 🚨 <b>Issue #3589 — the ONE question the content-addressed import marker answers.</b> True
    /// when this run left the partition EQUAL to the source content it hashed.
    ///
    /// <para>The marker at <c>{Partition}/_Activity/import-{fingerprint}</c> is a claim about the
    /// PARTITION ("this partition holds exactly content F"), and the next run reads it INSTEAD OF
    /// the partition. So only a run that made that claim true may stamp it green. Four ways a run
    /// leaves it false: it kept a live node back from an overwrite or from the prune
    /// (<see cref="Preserved"/>), some node did not land (<see cref="Failed"/>), the whole import
    /// failed (<see cref="Outcome"/>), or the prune could not run (<see cref="PruneRefused"/>).</para>
    ///
    /// <para><b>Measured on memex.systemorph.com, 2026-09-07/08.</b> The Crm import at 10:15Z
    /// correctly found five prune candidates the repository had deleted and preserved all five
    /// (<c>"Imported 23 node(s), kept 5 local change(s), pruned 0"</c>) — then stamped
    /// <c>import-0ff4e895224bfde0</c> <see cref="ActivityStatus.Succeeded"/> anyway. At 23:11Z the
    /// next sync read that marker, answered <c>Skipped</c> WITHOUT reading the partition, reported
    /// <c>Preserved = 0</c> — a zero it never measured — and
    /// <c>GitHubSyncService.MayAdvanceBaseline</c> read that zero as "the mesh is in sync" and
    /// advanced <c>LastSyncCommitSha</c> to the branch head. The partition was then permanently
    /// declared converged to a commit whose tree it demonstrably did not match, three retired
    /// <c>Crm/Source/Mail*</c> files still compiled into every Crm type.</para>
    /// </summary>
    public bool Converged =>
        Preserved == 0
        && Failed == 0
        && !PruneRefused
        && !string.Equals(Outcome, "Failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 🚨 <b>Issue #3945 — is this run's verdict FINAL for the content it read?</b> True when every
    /// reason this run did not converge is a property of THOSE BYTES, so a re-run against the same
    /// content re-derives the identical verdict and can accomplish nothing.
    ///
    /// <para><b>Not the same question as <see cref="Converged"/>, and the difference is the point.</b>
    /// <c>Converged</c> asks "is the partition now equal to the source?" — the question the
    /// content-addressed marker answers, and the one <c>GitHubSyncService.MayAdvanceBaseline</c>
    /// answers before it moves a sync source's baseline. This asks "would running again change the
    /// answer?" A converged run is trivially final; a run that kept live nodes back
    /// (<see cref="Preserved"/>) is NOT converged and IS final — the same bytes meet the same
    /// server-newer nodes and are kept back again.</para>
    ///
    /// <para><b>Final — re-running provably cannot help:</b></para>
    /// <list type="bullet">
    ///   <item><see cref="Preserved"/> &gt; 0 with nothing failed — two-way conflict resolution kept
    ///     server-newer nodes, or a bidirectional prune spared a server-side addition. Neither is a
    ///     transient condition: the protection is measured against
    ///     <c>GitHubSyncConfig.LastSyncedAt</c>, which no re-import moves.</item>
    ///   <item><c>Outcome == "ImportedWithContentErrors"</c> — the fold above emits this literal
    ///     only when EVERY per-node failure was an <c>IsContentVerdict</c> refusal, i.e. a rule
    ///     these bytes break (#3146).</item>
    /// </list>
    ///
    /// <para><b>NOT final — something outside the content may have changed by the next attempt:</b></para>
    /// <list type="bullet">
    ///   <item><c>Outcome == "ImportedWithErrors"</c> — at least one failure was NOT a content
    ///     verdict. <c>Unknown</c> ("Persistence read failed…", "Inner CreateNode faulted…") and
    ///     <c>PatchFailed</c> deliberately land here, and treating them as final is #3101 — a
    ///     partition frozen out of the mesh over a store blip.</item>
    ///   <item><c>Outcome == "Failed"</c> — the whole import faulted, carrying no per-file tally to
    ///     classify. Unknown means retryable.</item>
    ///   <item><see cref="PruneRefused"/> — the source listing came back truncated (#3589/#3614), so
    ///     this run never saw the whole content its verdict would be about.</item>
    /// </list>
    ///
    /// <para>🚨 <b>A caller may use this to skip WORK, never to record CONVERGENCE.</b> It says
    /// nothing about whether the mesh holds this content; only <see cref="Converged"/> does.</para>
    /// </summary>
    public bool VerdictIsFinal =>
        !PruneRefused
        && !string.Equals(Outcome, "Failed", StringComparison.OrdinalIgnoreCase)
        && (Failed == 0
            || string.Equals(Outcome, ContentErrorsOutcome, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The <see cref="Outcome"/> literal a pass earns when it had failures and <b>every one</b> of
    /// them was a content verdict (#3146) — the one outcome word that carries "re-reading these same
    /// bytes re-derives this same refusal". Named here, beside <see cref="VerdictIsFinal"/> which
    /// reads it and the fold in <c>StaticRepoImporter.Run</c> which writes it, so a re-wording
    /// cannot silently split the two.
    ///
    /// <para>🚨 <b>It is NOT a fingerprint-recording outcome (issue #4459).</b> The marker keeps it
    /// as a RECORD of what the pass found; it is no longer a licence to answer <c>Skipped</c> for
    /// the partition without reading it. A content verdict is earned by a NODE — one file that
    /// Postgres, a validator or RLS refuses — and a pass earns this word on the evidence of that one
    /// node even when forty others landed, so reading it as "this whole partition cannot import"
    /// froze a partition out of the mesh over a single unstorable byte. The refusal is remembered
    /// per node instead, in the import manifest (see <c>StaticRepoImporter.RefusedTokenPrefix</c>),
    /// which keeps #3146's storm protection — the failing write is not re-issued — without the
    /// freeze.</para>
    /// </summary>
    public const string ContentErrorsOutcome = "ImportedWithContentErrors";
}

/// <summary>
/// 🚨 <b>Issue #3101.</b> One owning node whose content sync did not succeed, and the reason — the
/// transport's own refusal text (which names the on-wire size and the limit it exceeded) with the
/// producer's budget measurement folded in by
/// <c>ContentImportExtensions.SyncContentFiles(...).Post()</c> when a single file is over budget.
///
/// <para>The reason is the half that was missing. "Refused" alone is indistinguishable between a
/// 141 MB asset tree the transport cannot carry, a content collection that is not configured on the
/// node, and a path that tried to escape the collection root — three problems with three different
/// fixes, reported identically.</para>
/// </summary>
/// <param name="NodePath">The owning node whose content collection the sync targeted.</param>
/// <param name="Reason">Why it did not succeed, with sizes and limits named where they apply.</param>
public sealed record RefusedContentSync(string NodePath, string Reason);

/// <summary>
/// 🚨 <b>Issue #4459 / #4456.</b> ONE source node whose write the import could not complete, the
/// reason the write path gave, and whether that reason was a verdict about the BYTES
/// (<paramref name="Deterministic"/> — see <c>StaticRepoImporter.IsContentVerdict</c>) rather than
/// about the moment.
///
/// <para>The reason is the half that was missing, exactly as it was for
/// <see cref="RefusedContentSync"/>: <c>ImportedWithContentErrors (41 node(s))</c> is
/// indistinguishable between a file Postgres cannot store, a validator refusing a rule, and RLS
/// declining the write — three problems with three different fixes, reported identically and with
/// no path at all.</para>
/// </summary>
/// <param name="NodePath">The source node whose write did not land.</param>
/// <param name="Reason">The write path's own message, so the fix is visible without the attempt log.</param>
/// <param name="Deterministic">True when the same bytes re-read at the same fingerprint break the
/// same rule — the fact the per-node refusal memory records so the next pass does not re-attempt it.</param>
public sealed record FailedImport(string NodePath, string Reason, bool Deterministic);

/// <summary>
/// Conflict policy for an import that reconciles against a LIVE partition — the GitHub
/// "Update to latest" path. Git-first by default (<see cref="GitFirst"/>): the repo overwrites the
/// live node and prunes extras. Two-way (<see cref="PreserveServerNewer"/>) instead PRESERVES a node
/// that was changed on the server since the last sync, so a local edit made between syncs is carried
/// back to the repo on the next commit rather than silently overwritten — "newer on the server wins".
/// <see cref="PreserveServerAdditions"/> is the PRUNE-only subset of that protection: a node
/// created/changed on the server since the last sync and ABSENT from the repo is kept (not pruned)
/// even when overwrite conflicts stay git-first — the bidirectional-space guard (issue #604), where
/// mesh-side edits are first-class and a full-mirror prune would destroy uncommitted additions.
/// A <see cref="Force"/> import ignores the policy and overwrites/prunes regardless (the
/// deliberate-discard escape hatch). Boot / built-in static-repo imports pass no policy →
/// <see cref="GitFirst"/> (one-way mirrors keep FullReplace semantics unchanged).
/// </summary>
public sealed record ImportConflictPolicy(
    bool PreserveServerNewer, DateTimeOffset? Since, bool Force = false,
    bool PreserveServerAdditions = false)
{
    /// <summary>The git-first default: the repo is authoritative; local edits are overwritten/pruned.</summary>
    public static readonly ImportConflictPolicy GitFirst = new(false, null, false);

    /// <summary>
    /// 🚨 A RECONCILING import (2026-09-08): re-evaluates the partition against the repo tree even
    /// when the content fingerprint matches a prior Succeeded import — the short-circuit that
    /// otherwise answers <c>Skipped</c> WITHOUT reading the partition. Unlike <see cref="Force"/> it
    /// keeps every conflict protection: a human's edit since the last sync is still preserved. It
    /// exists for exactly one caller — the sealed-publication reconciler, which has MEASURED that
    /// the live sources disagree with the bytes baked from this very commit (a bundle declined on
    /// its source fingerprint), so "already imported at this fingerprint" is a claim the partition
    /// no longer satisfies. An INIT property, not a constructor parameter: the positional
    /// constructor is public surface and widening it is a binary break.
    /// </summary>
    public bool Reconcile { get; init; }

    /// <summary>
    /// 🚨 <b>Only a HUMAN's write is a server edit.</b> The protection below exists for an edit a
    /// person made on the portal that is not in the repo yet. An import's OWN writes are not that —
    /// they land under the system identity, carry the import's clock, and on the next import read
    /// as "newer than the last sync" whenever the sync horizon could not advance (it is held while
    /// ANY node is preserved). Judged by timestamp alone, the previous import's writes were then
    /// preserved from the prune, so a file the repo DELETED could never leave the mesh: measured on
    /// memex.systemorph.com 2026-09-08 — three <c>Crm/Source/Mail*</c> files retired by a commit on
    /// 09-06 were still compiled into every Crm type two days later, and no bake of the repository
    /// could ever match the instance's sources again. Pure.
    /// </summary>
    public static bool IsHumanEdit(MeshNode? target) =>
        target?.LastModifiedBy is { Length: > 0 } author
        && !string.Equals(author, WellKnownUsers.System, StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="target"/> is a live node changed on the SERVER since the last sync
    /// (<see cref="Since"/>) by a person (<see cref="IsHumanEdit"/>) and must therefore be
    /// PRESERVED (not overwritten, not pruned) — unless this is a <see cref="Force"/> import.
    /// Requires a recorded <see cref="Since"/>: with no sync baseline there is nothing to protect,
    /// so a first import stays git-first. Pure — unit-testable.
    /// </summary>
    public bool PreservesServerCopyOf(MeshNode? target) =>
        PreserveServerNewer && !Force && Since is { } since
        && target is not null && target.LastModified > since && IsHumanEdit(target);

    /// <summary>
    /// True when <paramref name="target"/> must be kept from the PRUNE: it was created/changed on
    /// the server since the last sync (<see cref="Since"/>) by a person while the repo carries no
    /// copy — a server-side addition to be committed back, not a stale extra to remove. Applies
    /// under full two-way (<see cref="PreserveServerNewer"/>) AND under prune-only protection
    /// (<see cref="PreserveServerAdditions"/>); a <see cref="Force"/> import prunes regardless, and
    /// with no recorded baseline there is nothing to protect. Pure — unit-testable.
    /// </summary>
    public bool PreservesFromPruneOf(MeshNode? target) =>
        (PreserveServerNewer || PreserveServerAdditions) && !Force && Since is { } since
        && target is not null && target.LastModified > since && IsHumanEdit(target);
}

/// <summary>
/// Materializes an <see cref="IStaticRepoSource"/> into its partition through the canonical
/// create pipeline — content + prerender — tracked as a content-addressed <c>Activity</c> and
/// idempotent via the source fingerprint. See <c>Doc/Architecture/StaticRepoImport.md</c>.
///
/// <para>Idempotence, NOT mutual exclusion: the activity at
/// <c>{Partition}/_Activity/import-{fingerprint}</c> is a content-addressed MARKER. A
/// <see cref="ActivityStatus.Succeeded"/> one for the fingerprint is the durable "already imported"
/// record that short-circuits the next boot. It does not serialise anything — a marker left
/// <see cref="ActivityStatus.Running"/> is deliberately reclaimed rather than obeyed (see Reimport),
/// so two replicas booting together can both import. That is safe because every write on the path is
/// an upsert. Reactive end-to-end — no await.</para>
/// </summary>
public static class StaticRepoImporter
{
    /// <summary>
    /// Max CONCURRENT upserts/prunes per source (the <c>.Merge(BatchSize)</c> bound). Each
    /// <see cref="CreateOrUpdateNodeRequest"/> is heavyweight — it fans out an inner create + prerender
    /// + embedding + satellite/access — so a wide fan-out spikes CPU and pressures the import hub's
    /// action block on boot. Kept deliberately SMALL (≈5 in flight) so the boot import trickles rather
    /// than floods; sources still run sequentially (<c>.Concat()</c>), so this is the only concurrency.
    /// </summary>
    private const int BatchSize = 5;

    /// <summary>
    /// How many plain CREATES travel in ONE <see cref="CreateNodesRequest"/>
    /// (Systemorph/MeshWeaver.Plugins#1013). A stage's creates are chunked at this size, so the
    /// import costs ⌈creates/25⌉ cross-hub round-trips instead of one per node, and each request
    /// reaches storage as ONE <c>IStorageAdapter.WriteMany</c> — on Postgres one <c>NpgsqlBatch</c>
    /// per (schema, table) window rather than N separate statements.
    ///
    /// <para>Deliberately a few dozen rather than "the whole stage". The bulk handler validates,
    /// type-probes and runs post-creation handlers SEQUENTIALLY over its batch, so the request's
    /// duration grows with the chunk and has to stay well inside the hub's request timeout; and a
    /// refused batch is re-run one node at a time to attribute the failure, so the chunk also bounds
    /// what a single bad node costs. 25 removes 96% of the round-trips; 200 would remove 99.5% and
    /// buy that with an eight-times longer request and an eight-times more expensive fallback.</para>
    /// </summary>
    private const int BulkCreateBatchSize = 25;

    /// <summary>
    /// How many blocked-create paths the import NAMES in its summary + log line before summarising the
    /// rest as a count. Named, not counted: "0 imported" gave an operator nothing to act on (#2211).
    /// Bounded so a pathological source cannot write an unbounded line into the activity node.
    /// </summary>
    private const int BlockedPathsNamed = 10;

    /// <summary>
    /// Address-type prefix of the dedicated import hub (<c>import/{meshHubId}</c>). Declared
    /// stream-routed via <c>MeshBuilder.AddStreamRoutedAddressType(ImportAddressType)</c> in
    /// <c>AddGraph</c> so the silo's RoutingGrain dispatches to it over the cluster memory stream
    /// (and responses route back). Owned by this module — NOT hard-coded into the core
    /// <see cref="MeshConfiguration.DefaultStreamRoutedAddressTypes"/>. See <see cref="CreateImportHub"/>.
    /// </summary>
    public const string ImportAddressType = "import";

    /// <summary>
    /// "Sync context init" — imports EVERY registered <see cref="IStaticRepoSource"/> resolved from
    /// the hub. No-op when none is registered (so a host that registers no source is untouched).
    /// Runs under <see cref="AccessService.ImpersonateAsSystem"/> so the import's overwrite / create /
    /// prune are authorized on partitions whose <c>_Policy</c> is read-only to ordinary users:
    /// <c>RlsNodeValidator</c> short-circuits to Valid for the well-known System identity
    /// (it bypasses RLS entirely — it does NOT rely on a <see cref="MeshWeaver.Mesh.Security.Permission.Sync"/>
    /// grant, which the read-only <c>_Policy</c> cap would strip anyway). System-based sync is the
    /// intended mechanism for built-in static-repo content.
    /// Sources are imported sequentially (bounded boot load). Reactive — Subscribe to run.
    /// </summary>
    public static IObservable<StaticRepoImportResult> ImportAll(
        IMessageHub hub, ILogger? logger = null,
        IReadOnlyDictionary<string, PartitionSyncMode>? syncModeOverrides = null,
        IReadOnlySet<string>? indexedCatalogAssertions = null)
    {
        logger ??= hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.StaticRepoImporter");
        var sources = hub.ServiceProvider.GetServices<IStaticRepoSource>().ToArray();
        if (sources.Length == 0)
            return Observable.Empty<StaticRepoImportResult>();

        // When the caller names no assertion set, ask the SOURCES: each declares whether its catalog
        // must be verified against the search index (#354). The portal used to pass the AI partition
        // names here, which made the composition root know them — and a module cannot be delisted
        // from a list the host hard-codes (#2276). Same set, declared by its owner.
        indexedCatalogAssertions ??= sources
            .Where(source => source.AssertIndexedAfterImport)
            .Select(source => source.Partition)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Deploy-time per-partition mode override (Features:StaticRepoSync:Modes) — case-insensitive.
        // When a partition isn't listed the source's own default SyncMode is used (FullReplace for most,
        // Additive for the built-in AI catalogs). Null/empty = every source keeps its own default.
        var modeOverrides = syncModeOverrides is { Count: > 0 }
            ? new Dictionary<string, PartitionSyncMode>(syncModeOverrides, StringComparer.OrdinalIgnoreCase)
            : null;

        logger?.LogInformation("[StaticRepoImport] sync-context init: {Count} source(s).", sources.Length);
        var accessService = hub.ServiceProvider.GetService<AccessService>();

        // 🚨 The bulk create/upsert traffic of an import MUST NOT run on the ROOT MESH HUB's
        // action block. The mesh hub is the irreplaceable router; flooding it with
        // CreateOrUpdateNodeRequest (each fanning out an inner self-posted CreateNodeRequest)
        // stalls ALL routing → every node op 60s-times-out → portal-wide wedge (prod 2026-06-11:
        // 11× CreateOrUpdateNodeRequest + 3× CreateNodeRequest@mesh/<self> stale >60s while real
        // user SubscribeRequests starved). Run the whole import on a DEDICATED reachable hub
        // instead — see CreateImportHub. Its own single-threaded action block serialises the
        // import; the mesh hub stays free to route.
        var importHub = CreateImportHub(hub, logger);

        // The partitions the COMPILED static-repo sources own this run — the only set eligible for
        // source-owned pruning below (GitSync's ImportSource is NOT in this list and writes no marker).
        var currentSourcePartitions = sources
            .Select(s => s.Partition)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Establish System identity for the whole import subscription so each source's writes
        // capture it (CarryAccessContext) — disposed when the import completes.
        return Observable.Using(
            () => accessService?.ImpersonateAsSystem() ?? Disposable.Empty,
            // 🚨 Per-SOURCE isolation: one source faulting must NOT abort the others. Each
            // Import is guarded; a failure logs + yields a "Failed" result and the Concat
            // continues to the next source. (Per-FILE isolation lives one level deeper, in
            // Run's upsert loop, so a single bad node never fails its whole partition.)
            _ => sources
                .Select(s => Import(importHub, s, logger,
                        modeOverrides is not null && modeOverrides.TryGetValue(s.Partition, out var m)
                            ? m : null)
                    .Catch<StaticRepoImportResult, Exception>(ex =>
                    {
                        logger?.LogWarning(ex, "[StaticRepoImport] source {Partition} failed.", s.Partition);
                        return Observable.Return(new StaticRepoImportResult(s.Partition, string.Empty, "Failed"));
                    }))
                .Concat()
                // 🚨 After every source has imported, RECONCILE the source-owned catalog set: prune any
                // partition a compiled source USED to own but no longer does (e.g. the retired `command`
                // catalog after commands were unified into Skill). Source-owned ONLY — tracked via markers
                // this method writes, which GitSync/user partitions never get — so user data is never
                // touched. Guarded so a prune failure can't fail the whole import.
                .Concat(Observable.Defer(() =>
                    ReconcileSourceOwnedPartitions(importHub, currentSourcePartitions, logger)
                        .Catch<StaticRepoImportResult, Exception>(ex =>
                        {
                            logger?.LogWarning(ex, "[StaticRepoImport] source-owned partition reconcile failed.");
                            return Observable.Return(new StaticRepoImportResult("_SourceOwnedCatalogs", string.Empty, "Failed"));
                        })))
                // 🚨 #354 boot self-heal/assert: after every source has imported, verify each SERVED
                // catalog partition the caller flagged (indexedCatalogAssertions ∩ this run's sources)
                // is registered in the cross-schema search index (public.searchable_schemas) — force ONE
                // re-sync so a schema just provisioned is indexed, and surface a startup-failure
                // notification for any served catalog still absent (materialized but unindexed → index
                // queries return empty forever). No-op on in-memory backends / when nothing is flagged.
                .Concat(Observable.Defer(() =>
                    AssertCatalogPartitionsIndexed(
                        importHub, indexedCatalogAssertions, currentSourcePartitions, logger))));
    }

    /// <summary>
    /// Boot-time self-heal/assert that each SERVED AI-catalog partition is registered in the
    /// cross-schema search index (#354). The served set is <paramref name="candidateCatalogs"/> (the
    /// caller's built-in AI catalog partitions) intersected with the partitions actually backed by a
    /// registered <see cref="IStaticRepoSource"/> this run (<paramref name="currentSourcePartitions"/>)
    /// — a catalog served in-memory (no source registered) is left ALONE, never forced into the DB.
    ///
    /// <para>For the served set: FORCE one <see cref="ICrossSchemaQueryProvider.SyncSearchableSchemasAsync(bool,System.Threading.CancellationToken)"/>
    /// rebuild — bypassing the query-hot-path throttle, because this is a one-time boot action, never a
    /// per-query rebuild — so a schema THIS boot's import provisioned is indexed immediately; then read
    /// <see cref="ICrossSchemaQueryProvider.GetSearchableSchemasAsync"/> back. A served catalog still
    /// ABSENT (its PG schema was never provisioned — the "materialized but unindexed" residual, where
    /// index queries return 0 forever while exact-path <c>get</c> still works) is surfaced LOUDLY via
    /// <see cref="NotifyStartupFailure"/>, so an already-broken instance is visible and self-repairs on
    /// the next boot (which re-runs the import and re-forces this sync).</para>
    ///
    /// <para>No-op on in-memory backends (no <see cref="ICrossSchemaQueryProvider"/> is registered —
    /// those serve catalogs directly and have no searchable-schemas registry) and when nothing is
    /// flagged. The PG round-trips run on the <see cref="IIoPool"/>, off the subscribing thread;
    /// reactive end-to-end — no <c>FromAsync</c>, no <c>await</c>.</para>
    /// </summary>
    private static IObservable<StaticRepoImportResult> AssertCatalogPartitionsIndexed(
        IMessageHub hub, IReadOnlySet<string>? candidateCatalogs,
        IReadOnlyCollection<string> currentSourcePartitions, ILogger? logger)
    {
        if (candidateCatalogs is not { Count: > 0 })
            return Observable.Empty<StaticRepoImportResult>();

        // Only the catalogs SERVED FROM THE DB this run (a registered source owns them). A catalog
        // legitimately served in-memory (no source) is never forced into a PG schema.
        var served = currentSourcePartitions
            .Where(candidateCatalogs.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (served.Length == 0)
            return Observable.Empty<StaticRepoImportResult>();

        // The cross-schema search index exists only on partitioned SQL backends (Postgres/Snowflake).
        // In-memory serves catalogs directly — nothing to index, nothing to assert.
        var crossSchema = hub.ServiceProvider.GetService<ICrossSchemaQueryProvider>();
        if (crossSchema is null)
            return Observable.Empty<StaticRepoImportResult>();

        var pool = hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Query)
                   ?? IoPool.Unbounded;

        // Force ONE registry rebuild (bypass the throttle — boot self-heal, not the query hot path),
        // then read the registry back to assert. Both are PG round-trips → bridged through the IoPool.
        return pool.Invoke(ct => crossSchema.SyncSearchableSchemasAsync(force: true, ct))
            .SelectMany(_ => pool.Invoke(ct => crossSchema.GetSearchableSchemasAsync(ct)))
            .SelectMany(searchable =>
            {
                // searchable_schemas holds the LOWERCASED schema name; the catalog partition is the
                // verbatim first segment — OrdinalIgnoreCase covers the case fold.
                var indexed = new HashSet<string>(searchable, StringComparer.OrdinalIgnoreCase);
                var missing = served.Where(p => !indexed.Contains(p)).ToArray();

                foreach (var partition in missing)
                {
                    logger?.LogWarning(
                        "[StaticRepoImport] served AI catalog partition '{Partition}' is NOT registered in "
                        + "searchable_schemas after import — its index queries (search / children listing / "
                        + "catalog areas) return EMPTY while exact-path reads still work (#354). Surfacing a "
                        + "startup-failure notification; the next boot re-imports and re-forces the index sync.",
                        partition);
                    // The activity/notification target is the catalog partition root itself (click → the
                    // empty catalog). Best-effort under System via the existing startup-failure path; if the
                    // partition schema is genuinely absent the notification write logs and continues.
                    NotifyStartupFailure(
                        hub, partition, partition,
                        $"AI catalog partition '{partition}' is served from the database but is not provisioned "
                        + "into a searchable schema, so its catalog renders empty. The next restart re-imports "
                        + "and re-indexes it.",
                        logger);
                }

                if (missing.Length == 0)
                    logger?.LogInformation(
                        "[StaticRepoImport] catalog-index assert: all {Count} served AI catalog partition(s) "
                        + "are registered in searchable_schemas.", served.Length);

                return Observable.Return(new StaticRepoImportResult(
                    "_CatalogIndexAssert", string.Empty,
                    missing.Length > 0 ? "Unindexed" : "Indexed", missing.Length));
            })
            .Catch<StaticRepoImportResult, Exception>(ex =>
            {
                logger?.LogWarning(ex, "[StaticRepoImport] catalog-index assert failed (continuing).");
                return Observable.Return(new StaticRepoImportResult("_CatalogIndexAssert", string.Empty, "Failed"));
            });
    }

    /// <summary>Namespace under the Admin partition where one marker node per source-owned catalog
    /// partition is kept (id == partition name). The marker is the durable record that a partition was
    /// imported by a COMPILED <see cref="IStaticRepoSource"/> — and therefore the ONLY thing the
    /// reconcile below may prune. GitSync (<see cref="ImportSource"/>) writes no marker.</summary>
    internal const string SourceOwnedRegistryNamespace = "Admin/_SourceOwnedCatalogs";

    /// <summary>
    /// Orphaned source-owned partitions: those <paramref name="previouslyOwned"/> (recorded by a prior
    /// run's markers) that are no longer backed by a registered source (<paramref name="currentSources"/>).
    /// Pure + case-insensitive so it is unit-testable without a database — the "removing partitions"
    /// decision. A partition that is still a current source, or was never source-owned, is never returned.
    /// </summary>
    public static IReadOnlyList<string> ComputeOrphanedSourcePartitions(
        IEnumerable<string> previouslyOwned, IEnumerable<string> currentSources)
    {
        var current = new HashSet<string>(
            currentSources.Where(s => !string.IsNullOrEmpty(s)), StringComparer.OrdinalIgnoreCase);
        return previouslyOwned
            .Where(p => !string.IsNullOrEmpty(p) && !current.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Config section listing partitions whose source the DECLARATION has retired
    /// (<c>Features:StaticRepoSync:RetiredPartitions</c>). Only a partition named here (or in
    /// <see cref="BuiltInRetiredPartitions"/>) is ever retired as an orphan.</summary>
    public const string RetiredPartitionsConfigKey = "Features:StaticRepoSync:RetiredPartitions";

    /// <summary>Config key for <see cref="DefaultMaxPruneFraction"/>.</summary>
    public const string MaxPruneFractionConfigKey = "Features:StaticRepoSync:MaxPruneFraction";

    /// <summary>Partitions whose source was retired by a committed decision (the <c>command</c>
    /// catalog, unified into Skill). A declaration shipped in code.</summary>
    public static readonly IReadOnlySet<string> BuiltInRetiredPartitions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Command" };

    /// <summary>One prune may delete at most this fraction of a partition's nodes (above
    /// <see cref="PruneBoundFloor"/> nodes) — more is a misjudgement, not a sync.</summary>
    public const double DefaultMaxPruneFraction = 0.25;

    /// <summary>Prunes of at most this many nodes are never bounded (small partitions, one-off retirements).</summary>
    public const int PruneBoundFloor = 10;

    /// <summary>The verdict on orphaned source-owned partitions (policy <c>declared-not-derived</c>).</summary>
    /// <param name="Retire">Orphans the declaration itself retired — safe to retire.</param>
    /// <param name="CannotJudge">Orphans whose source is merely ABSENT on this process (module not
    /// landed, registration hidden): an absent contributor is not a removal, so nothing is pruned.</param>
    public sealed record OrphanVerdict(IReadOnlyList<string> Retire, IReadOnlyList<string> CannotJudge);

    /// <summary>
    /// Splits <see cref="ComputeOrphanedSourcePartitions"/>' result into what the declaration retired
    /// and what is merely absent. Absence of a source on THIS process proves nothing (the 4.x boot that
    /// deleted 1,491 <c>Provider</c> nodes ran before <c>MeshWeaver.AI</c> landed), so an orphan is only
    /// retired when named in <paramref name="declaredRetired"/>. Pure + case-insensitive.
    /// </summary>
    public static OrphanVerdict JudgeOrphanedSourcePartitions(
        IEnumerable<string> orphans, IEnumerable<string> declaredRetired)
    {
        var declared = new HashSet<string>(
            declaredRetired.Where(d => !string.IsNullOrEmpty(d)), StringComparer.OrdinalIgnoreCase);
        var list = orphans.ToArray();
        return new OrphanVerdict(
            list.Where(declared.Contains).ToArray(),
            list.Where(o => !declared.Contains(o)).ToArray());
    }

    /// <summary>
    /// True when deleting <paramref name="candidateCount"/> of <paramref name="partitionSize"/> nodes in
    /// one prune exceeds the bound: more than <see cref="PruneBoundFloor"/> nodes AND more than
    /// <paramref name="maxFraction"/> of the partition. Pure.
    /// </summary>
    public static bool ExceedsPruneBound(int candidateCount, int partitionSize,
        double maxFraction = DefaultMaxPruneFraction)
        => candidateCount > PruneBoundFloor
           && partitionSize > 0
           && candidateCount > partitionSize * maxFraction;

    private static IReadOnlyCollection<string> DeclaredRetiredPartitions(IMessageHub hub)
    {
        var configured = hub.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>()
            ?.GetSection(RetiredPartitionsConfigKey).GetChildren()
            .Select(c => c.Value).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!)
            ?? Enumerable.Empty<string>();
        return BuiltInRetiredPartitions.Concat(configured).ToArray();
    }

    private static double ConfiguredMaxPruneFraction(IMessageHub hub)
        => double.TryParse(
               hub.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>()?[MaxPruneFractionConfigKey],
               System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)
           && f is > 0 and <= 1
            ? f : DefaultMaxPruneFraction;

    /// <summary>
    /// The nodes an import should PRUNE for a partition running <paramref name="mode"/>: existing
    /// partition nodes absent from the current source (<paramref name="sourcePaths"/>), still
    /// <see cref="SyncBehavior.Include"/>, not governance (<c>_Policy</c>/<c>_Access</c>/<c>_Activity</c>),
    /// not at/under a claimed/excluded root (<paramref name="excludedRoots"/>), AND recorded as the
    /// source's own in the prior import manifest (<paramref name="previouslyOwnedPaths"/>).
    /// <list type="bullet">
    ///   <item><see cref="PartitionSyncMode.FullReplace"/> and <see cref="PartitionSyncMode.Additive"/>
    ///     — every such extra the source PREVIOUSLY owned. The two modes prune the same set.</item>
    ///   <item><see cref="PartitionSyncMode.UpsertOnly"/> — none (never prune).</item>
    /// </list>
    ///
    /// <para>🚨 <b>Provenance is required in every mode</b> (policy <c>prune-requires-provenance</c>;
    /// <c>Doc/Architecture/SourcesSyncOnPush</c>). <c>FullReplace</c> used to prune EVERY extra, so a
    /// node created in a synced partition at runtime was deleted by the next import because "it is
    /// not in the repository" — on the control instance a manual import of <c>Hosting</c> pruned 16
    /// such nodes, among them <c>Hosting/Babysitter</c> (the PR babysitter's live state) and every
    /// <c>Hosting/Queues/*</c> entry. A repository can only own what it put there; an extra that no
    /// manifest records — runtime state, a user's page, or a node whose provenance was lost with its
    /// manifest — is kept, and lingers rather than being guessed away.</para>
    /// Pure + case-insensitive so the prune DECISION is unit-testable without a database. This is the
    /// per-partition policy; the per-node <see cref="SyncBehavior"/> guard above applies in every mode
    /// (a claimed node is never a candidate).
    ///
    /// <para>🚨 <see cref="IsMeshMintedRelease"/> is the guard for what the MESH generated rather than
    /// the source: a compile-minted <c>{nodeTypePath}/Release/{version}</c> record cannot exist in any
    /// repo or embedded assembly, so its absence can never be evidence of a deletion. It is checked
    /// here — unconditionally, for every source and every mode — because #1326 fixed only the GitSync
    /// half via <paramref name="isExcludedFromMirror"/> (default <c>false</c>) and left every COMPILED
    /// source deleting its own release history on each import (issue #1422).</para>
    ///
    /// <para>🚨 <paramref name="isExcludedFromMirror"/> is the FIFTH guard and the one that stops the
    /// prune from eating what the source never carries BY DESIGN
    /// (<see cref="IStaticRepoSource.IsExcludedFromMirror"/>). "Absent from the source" is only
    /// evidence of a deletion for nodes the source WOULD have carried; for an ignored subtree
    /// (GitSync's <c>SyncIgnore</c>, default <c>Release/</c>) absence is the normal state, and
    /// treating it as a deletion destroyed 47 mesh-minted release records on memex-cloud
    /// (issue #1326). Governance spares <c>_</c>-prefixed segments only, which <c>Release/</c> is
    /// not — hence a guard of its own rather than a widened governance rule.</para>
    ///
    /// <para>🚨 <paramref name="listingIsComplete"/> is the SIXTH guard, and it comes FIRST because it
    /// is not about which nodes are prunable — it is about whether the question can be ASKED AT ALL
    /// (issue #3589). Every other guard refines the inference "absent from
    /// <paramref name="sourcePaths"/> ⇒ deleted from the source"; this one withdraws it. When the
    /// source could not enumerate itself completely (<see cref="IStaticRepoSource.ListingIsComplete"/>
    /// — GitHub returns HTTP 200 with a TRUNCATED recursive tree), an absent path is a read failure
    /// wearing a deletion's clothes, and <paramref name="sourcePaths"/> is not a set anything may be
    /// subtracted from. <b>The direction this closes:</b> nothing is pruned, so genuinely-retired
    /// nodes linger for one more import — visible, recoverable, and gone the next time the listing
    /// reads in full. <b>Why the other direction is worse:</b> it DELETES live nodes on the strength
    /// of a read that never happened, and the deletion is indistinguishable in every log from one the
    /// author intended.</para>
    /// </summary>
    /// <param name="existing">The partition's current nodes (the prune candidate set).</param>
    /// <param name="sourcePaths">The paths the source ships THIS run.</param>
    /// <param name="previouslyOwnedPaths">The prior manifest's keys — what the source PUT in the
    /// partition. Nothing outside it is ever pruned, in any mode.</param>
    /// <param name="excludedRoots">Claimed/excluded roots — nothing at or under one is pruned.</param>
    /// <param name="mode">The partition's <see cref="PartitionSyncMode"/>.</param>
    /// <param name="isExcludedFromMirror">The source's never-mirrored predicate (issue #1326).</param>
    /// <param name="listingIsComplete">Whether <paramref name="sourcePaths"/> is the source's COMPLETE
    /// listing. <c>false</c> prunes NOTHING, in every mode (issue #3589).</param>
    /// <returns>The nodes to delete — empty when the source listing is not complete.</returns>
    public static IReadOnlyList<MeshNode> ComputePrunableNodes(
        IEnumerable<MeshNode> existing,
        IEnumerable<string> sourcePaths,
        IEnumerable<string> previouslyOwnedPaths,
        IEnumerable<string> excludedRoots,
        PartitionSyncMode mode,
        Func<string, bool>? isExcludedFromMirror = null,
        bool listingIsComplete = true)
    {
        // 🚨 FIRST, ahead of every other guard including the mode: an INDETERMINATE source listing
        // cannot support a deletion in ANY mode. See the remarks above for which direction this
        // closes and why the opposite one is data loss rather than a nuisance.
        if (!listingIsComplete)
            return Array.Empty<MeshNode>();

        if (mode == PartitionSyncMode.UpsertOnly)
            return Array.Empty<MeshNode>();

        var source = new HashSet<string>(
            sourcePaths.Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
        var previouslyOwned = new HashSet<string>(
            previouslyOwnedPaths.Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
        var excluded = excludedRoots.ToArray();

        return existing
            .Where(t => !string.IsNullOrEmpty(t.Path)
                        && !source.Contains(t.Path)
                        && t.SyncBehavior == SyncBehavior.Include
                        && !IsGovernance(t)
                        && !IsMeshMintedRelease(t)
                        && isExcludedFromMirror?.Invoke(t.Path) != true
                        && !excluded.Any(root => IsAtOrUnder(t.Path, root))
                        // 🚨 PROVENANCE, in EVERY pruning mode (policy prune-requires-provenance): a
                        // node is the source's to delete only when the source PUT it there — it is in
                        // the prior import manifest. A node created in the partition at runtime (a
                        // babysitter's state, a queue entry, a user's page) was never in any manifest,
                        // so its absence from the repository is not evidence of anything. Unknown
                        // provenance (no manifest, an unreadable one) is NOT prunable.
                        && previouslyOwned.Contains(t.Path))
            .ToArray();
    }

    /// <summary>
    /// Reconciles the source-owned catalog set: (1) reads the existing markers under
    /// <see cref="SourceOwnedRegistryNamespace"/>, (2) DELETES every partition that is orphaned
    /// (<see cref="ComputeOrphanedSourcePartitions"/>) — its subtree AND its marker — and (3) writes a
    /// marker for each current source so the next run knows what it owns. Runs on the dedicated import
    /// hub under System (so cross-partition deletes authorise). Reactive end-to-end.
    /// </summary>
    private static IObservable<StaticRepoImportResult> ReconcileSourceOwnedPartitions(
        IMessageHub hub, IReadOnlyCollection<string> currentSourcePartitions, ILogger? logger)
    {
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();

        return ProvisionPartitions(hub, ["Admin"])
            .SelectMany(_ => meshService.Query<MeshNode>(
                    MeshQueryRequest.FromQuery($"namespace:{SourceOwnedRegistryNamespace} scope:children"))
                .Take(1))
            .SelectMany(change =>
            {
                var previouslyOwned = change.Items
                    .Select(n => n.Id)               // marker id == partition name
                    .Where(id => !string.IsNullOrEmpty(id))
                    .ToArray();
                var allOrphans = ComputeOrphanedSourcePartitions(previouslyOwned, currentSourcePartitions);
                // DECLARED, NOT DERIVED: an orphan is a source ABSENT on this process, which is not a
                // source the declaration dropped. Only declared retirements are retired; every other
                // orphan is "cannot judge" - skipped at Warning, its marker kept.
                var verdict = JudgeOrphanedSourcePartitions(allOrphans, DeclaredRetiredPartitions(hub));
                foreach (var skipped in verdict.CannotJudge)
                    logger?.LogWarning(
                        "[StaticRepoImport] source-owned partition '{Partition}' has no registered source on this "
                        + "process (module not landed or registration hidden) and is not declared retired in "
                        + "{Key}: NOT pruned - an absent contributor is not a removal.",
                        skipped, RetiredPartitionsConfigKey);
                var orphans = verdict.Retire;

                // Retire each DECLARED orphan through the manifest-driven retirement: only what the
                // source's own manifest recorded, never the partition root (which carries _Access /
                // _Policy and every runtime node). Guarded per-orphan.
                var prunes = orphans.Select(orphan =>
                {
                    logger?.LogInformation("[StaticRepoImport] retiring declared-retired source-owned partition '{Partition}'.", orphan);
                    return RetireSourceOn(hub, orphan, "declared retirement", logger)
                        .Select(r => r.PrunedPaths.Count)
                        .Concat(AsSystem(hub, () => meshService.DeleteNode($"{SourceOwnedRegistryNamespace}/{orphan}")).Select(_ => 0))
                        .Catch<int, Exception>(ex =>
                        {
                            logger?.LogWarning(ex, "[StaticRepoImport] retirement of '{Partition}' failed (continuing).", orphan);
                            return Observable.Return(0);
                        });
                });

                // Ensure a marker exists for every current source partition (idempotent upsert).
                // 🚨 The marker is a NESTED bookkeeping node under Admin/_SourceOwnedCatalogs/{p}, NOT a
                // partition root. It MUST NOT be a partition-owning NodeType (Space): a node whose type
                // has OwnsPartition=true is a partition root and OwnsPartitionProvisioningValidator
                // rejects it under any namespace ("A 'Space' owns its partition, so it must be top-level"
                // — InvalidPath). With NodeType=Space every marker write was rejected (Agent, Skill,
                // Provider, Doc, Harness), so the reconcile could never persist its ownership markers →
                // previouslyOwned read back EMPTY every run. Use the plain Markdown content type (matches
                // the MarkdownContent below, owns no partition) so the nested marker is valid.
                var markers = currentSourcePartitions.Select(p =>
                    Upsert(hub, new MeshNode(p, SourceOwnedRegistryNamespace)
                    {
                        NodeType = MarkdownNodeTypeName,
                        Name = p,
                        State = MeshNodeState.Active,
                        Content = new MarkdownContent { Content = $"Source-owned catalog marker for `{p}`." }
                    }).Catch<int, Exception>(_ => Observable.Return(0)));

                var work = prunes.Concat(markers).ToList();
                var prunedCount = orphans.Count;
                return (work.Count == 0 ? Observable.Return(0) : work.ToObservable().MergeBounded(BatchSize).Sum())
                    .Select(_ =>
                    {
                        logger?.LogInformation(
                            "[StaticRepoImport] source-owned reconcile: {Pruned} pruned, {Owned} owned.",
                            prunedCount, currentSourcePartitions.Count);
                        return new StaticRepoImportResult("_SourceOwnedCatalogs", string.Empty,
                            prunedCount > 0 ? "Pruned" : "Reconciled", prunedCount);
                    });
            });
    }

    /// <summary>
    /// Imports a SINGLE caller-supplied source on the dedicated import hub (off the router) — the
    /// runtime entry point for ad-hoc imports such as "GitHub → new Space". Mirrors
    /// <see cref="ImportAll"/>'s hub handling (create/reuse <c>import/{meshId}</c>) for one source.
    /// Per-write System impersonation lives inside <see cref="Import"/> (its <see cref="AsSystem"/>
    /// wrapper), so callers pre-create any user-owned partition root under the user first, then call
    /// this for the content. Reactive — Subscribe to run.
    /// </summary>
    /// <param name="changedNodePaths">Optional git-diff scope: when non-null, an EXISTING node whose
    /// path is NOT in this set is treated as unchanged and its upsert is skipped — even when the
    /// per-node manifest is missing/stale. Sourced from <c>git diff</c> between the last
    /// SUCCESSFULLY-synced commit and the new head (see <c>GitHubSyncService.FetchAndImport</c>), so
    /// a routine webhook push touches only the handful of nodes it actually changed instead of
    /// re-materialising the whole partition (the memex-cloud recompile storm, 2026-07-23). Null =
    /// full import (every node evaluated) — the safe fallback whenever the diff can't be computed.</param>
    public static IObservable<StaticRepoImportResult> ImportSource(
        IMessageHub meshHub, IStaticRepoSource source, ILogger? logger = null,
        ImportConflictPolicy? policy = null, IReadOnlySet<string>? changedNodePaths = null)
    {
        logger ??= meshHub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.StaticRepoImporter");
        var importHub = CreateImportHub(meshHub, logger);
        return Import(importHub, source, logger, policy: policy, changedNodePaths: changedNodePaths);
    }

    /// <summary>The <see cref="StaticRepoImportResult.Outcome"/> of <see cref="RetireSource"/>.</summary>
    public const string RetiredOutcome = "Retired";

    /// <summary>
    /// The nodes of <paramref name="partition"/> as one answer, or null when the read ended without one. The
    /// enumeration every deletion of this class is decided on.
    /// </summary>
    private static IObservable<QueryResultChange<MeshNode>?> NodesOf(IMeshService meshService, string partition) =>
        meshService.Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{partition} scope:descendants").Complete())
            .Take(1)
            .Select(change => (QueryResultChange<MeshNode>?)change)
            .DefaultIfEmpty(null);

    /// <summary>
    /// The gap the list of <paramref name="partition"/>'s nodes has right now, or null when it is whole: the
    /// question of <see cref="StaticRepoImportResult.PartitionListGap"/> without an import around it. A read
    /// that fails is a gap too.
    /// </summary>
    /// <param name="hub">The hub whose query service answers. The read runs as System, as an import does.</param>
    /// <param name="partition">The partition to list.</param>
    /// <returns>One value.</returns>
    public static IObservable<string?> PartitionListGapNow(IMessageHub hub, string partition) =>
        hub.ServiceProvider.GetService<AccessService>()
            .RunAsSystem(() => NodesOf(hub.ServiceProvider.GetRequiredService<IMeshService>(), partition))
            .Select(NodeTypeInstanceProbe.GapOf)
            .Catch((Exception ex) => Observable.Return<string?>(ex.Message));

    /// <summary>
    /// 🚨 <b>The source DELETED the whole folder this partition mirrors</b> — retire what the source
    /// put here, exactly as a per-file deletion prunes one node (<c>Doc/Architecture/SourceRetirement</c>).
    ///
    /// <para><b>Why it exists.</b> Deleting 24 of a package folder's 25 files pruned 24 nodes; deleting
    /// all 25 pruned NOTHING, because the caller refuses an empty snapshot (#1326 — an empty listing
    /// is also what a mistyped subdirectory produces) and <see cref="Import"/> derives the partitions
    /// it reads from the source's own nodes, of which an empty source has none. So a RENAMED or
    /// REMOVED package left every node it had imported live for good: DeepSign's two menu
    /// contributions stayed in every node's ⋯ More beside their Signature replacements on both
    /// production meshes. The caller proves the deletion from git before calling this (the folder had
    /// files at the last commit this source imported), which is what separates a retirement from a
    /// typo.</para>
    ///
    /// <para><b>What is removed is exactly what the prune would remove</b> —
    /// <see cref="ComputePrunableNodes"/> with an empty source: PROVENANCE-gated (only paths the
    /// source's import manifest records, so runtime data, release records and governance stay), a
    /// partition decoupled with "sync: none" is left alone, and a NodeType that still has instances
    /// anywhere on the mesh is HELD (<see cref="NodeTypeInstanceProbe"/>). Two differences, both
    /// deliberate: the partition ROOT stays — deleting it is recursive and would take the sync source,
    /// the access grants and every runtime node with it, which is the governed package removal's job,
    /// not a sync's — and an instance the source itself shipped, which this pass deletes, does not
    /// hold its type, so a type whose only instances were the package's own (a desk, a workspace)
    /// goes with them (<see cref="PlanRetirement"/>).</para>
    /// </summary>
    /// <param name="meshHub">The mesh hub; the work runs on the dedicated import hub.</param>
    /// <param name="partition">The partition whose source folder was deleted.</param>
    /// <param name="retiredBy">Who retired it — the text a held type's pending-retirement stamp carries.</param>
    /// <param name="logger">Optional logger; resolved from the hub when null.</param>
    /// <returns>One result: <see cref="RetiredOutcome"/>, the pruned paths, and the NodeTypes held
    /// for their instances (counted as <see cref="StaticRepoImportResult.Preserved"/>).</returns>
    public static IObservable<StaticRepoImportResult> RetireSource(
        IMessageHub meshHub, string partition, string retiredBy, ILogger? logger = null)
    {
        logger ??= meshHub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.StaticRepoImporter");
        return RetireSourceOn(CreateImportHub(meshHub, logger), partition, retiredBy, logger);
    }

    /// <summary><see cref="RetireSource"/> on an already-created import hub.</summary>
    private static IObservable<StaticRepoImportResult> RetireSourceOn(
        IMessageHub hub, string partition, string retiredBy, ILogger? logger)
    {
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        return ProvisionPartitions(hub, [partition])
            .SelectMany(_ => Observable.Zip(
                // An ENUMERATION gating a delete — .Complete(), for the reason Run gives.
                NodesOf(meshService, partition),
                ReadClaimedRoots(hub, [partition]),
                ReadNodeManifest(hub, partition),
                (existing, claimed, manifest) => (existing, claimed, manifest)))
            .Take(1)
            .SelectMany(read =>
            {
                var gap = NodeTypeInstanceProbe.GapOf(read.existing);
                if (read.existing is not { } existing || gap is not null)
                {
                    logger?.LogWarning(
                        "[StaticRepoImport] {Partition}: the source folder was deleted, but the list of the "
                        + "partition's nodes is incomplete ({Gap}). Nothing is retired on this pass; the next one asks again.",
                        partition, gap);
                    return Observable.Return(new StaticRepoImportResult(partition, "retired", RetiredOutcome)
                    {
                        PruneRefused = true,
                        PartitionListGap = gap,
                    });
                }
                var candidates = RetirementCandidates(partition, existing.Items, read.manifest.Keys, read.claimed);
                logger?.LogInformation(
                    "[StaticRepoImport] {Partition}: the source folder was deleted — retiring {Count} "
                    + "node(s) the source imported ({Types} NodeType(s) among them).",
                    partition, candidates.Count, NodeTypeInstanceProbe.NodeTypePathsAmong(candidates).Count);
                // Probe FIRST, decide on the whole set, then delete once: the decision is a pure
                // function of what the probe saw (PlanRetirement), so it cannot depend on how far an
                // index has caught up with deletes made a moment earlier.
                return NodeTypeInstanceProbe.Probe(hub, candidates, logger).SelectMany(probed =>
                {
                    var plan = PlanRetirement(candidates, probed);
                    NodeTypeInstanceProbe.Report(plan.Held, logger);
                    return NodeTypeInstanceProbe.Hold(hub, plan.Held, retiredBy, logger)
                        .SelectMany(_ => DeleteTopmost(hub, partition, plan.Delete, logger))
                        .Select(pruned => new StaticRepoImportResult(
                            partition, "retired", RetiredOutcome, 0, Preserved: plan.Held.Count)
                        {
                            PrunedPaths = pruned,
                            HeldNodeTypePaths = plan.Held.Select(h => h.NodeTypePath).ToImmutableList(),
                        });
                });
            });
    }

    /// <summary>
    /// What a retirement deletes and which NodeTypes it holds — a pure function of the candidates
    /// and of what the instance probe saw, so it is testable without a mesh.
    ///
    /// <para>A NodeType is held when it has an instance that will SURVIVE the retirement: one
    /// outside the retired set (a user's copy, another package's node), or one the probe could not
    /// name (a count above the named paths, or a truncated probe — unknown holds, as everywhere
    /// else). An instance the source itself shipped, and that the retirement deletes, does not hold
    /// its type: it goes in the same pass.</para>
    ///
    /// <para>A held type keeps its own subtree (<see cref="NodeTypeInstanceProbe.WithoutHeld"/>)
    /// and every ANCESTOR candidate too — a delete is recursive, so deleting a folder node above a
    /// held type would take the type with it. What is kept can in turn keep an instance alive, so
    /// the hold is iterated to its fixed point (it only ever grows, so it terminates).</para>
    /// </summary>
    /// <param name="candidates">The retirement candidates (<see cref="RetirementCandidates"/>).</param>
    /// <param name="probed">The probe's answer for the NodeTypes among them.</param>
    public static (IReadOnlyList<MeshNode> Delete, ImmutableList<NodeTypeInstanceProbe.StrandedInstances> Held)
        PlanRetirement(
            IReadOnlyList<MeshNode> candidates,
            IReadOnlyCollection<NodeTypeInstanceProbe.StrandedInstances> probed)
    {
        var held = ImmutableList<NodeTypeInstanceProbe.StrandedInstances>.Empty;
        while (true)
        {
            var heldPaths = held.Select(h => h.NodeTypePath).ToArray();
            var deleted = candidates
                .Where(n => !heldPaths.Any(t => IsAtOrUnder(n.Path, t) || IsAtOrUnder(t, n.Path)))
                .ToArray();
            bool Gone(string path) => deleted.Any(d => IsAtOrUnder(path, d.Path));
            var next = probed
                .Where(p => p.Truncated
                            // Nothing named is the probe's "nobody knows", never its "none".
                            || p.InstancePaths.IsEmpty
                            || p.Count > p.InstancePaths.Count
                            || p.InstancePaths.Any(instance => !Gone(instance)))
                .ToImmutableList();
            if (next.Count == held.Count)
                return (deleted, held);
            held = next;
        }
    }

    /// <summary>
    /// The nodes a retired source leaves to be deleted: <see cref="ComputePrunableNodes"/> against an
    /// EMPTY source (so every guard of the ordinary prune holds — provenance, governance, release
    /// records, claimed roots), minus the partition root. Pure.
    /// </summary>
    /// <param name="partition">The partition being retired.</param>
    /// <param name="existing">Its current nodes.</param>
    /// <param name="previouslyOwnedPaths">The import manifest's keys — what the source put there.</param>
    /// <param name="claimedRoots">Roots decoupled with "sync: none".</param>
    public static IReadOnlyList<MeshNode> RetirementCandidates(
        string partition, IEnumerable<MeshNode> existing, IEnumerable<string> previouslyOwnedPaths,
        IEnumerable<string> claimedRoots)
        => ComputePrunableNodes(
            existing, [], previouslyOwnedPaths, claimedRoots, PartitionSyncMode.FullReplace,
            isExcludedFromMirror: path => string.Equals(path, partition, StringComparison.OrdinalIgnoreCase),
            listingIsComplete: true);

    /// <summary>
    /// Deletes the TOPMOST of <paramref name="nodes"/> as System — a delete is recursive, so a
    /// candidate under another candidate goes with it — and answers the paths actually deleted. A
    /// delete that fails is logged and left out, like the ordinary prune's.
    /// </summary>
    private static IObservable<ImmutableList<string>> DeleteTopmost(
        IMessageHub hub, string partition, IReadOnlyCollection<MeshNode> nodes, ILogger? logger)
    {
        var topmost = nodes
            .Where(n => !nodes.Any(other => !ReferenceEquals(other, n)
                && !string.Equals(other.Path, n.Path, StringComparison.OrdinalIgnoreCase)
                && IsAtOrUnder(n.Path, other.Path)))
            .ToArray();
        if (topmost.Length == 0)
            return Observable.Return(ImmutableList<string>.Empty);
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        return topmost
            .Select(node => AsSystem(hub, () => meshService.DeleteNode(node.Path))
                .Select(_ =>
                {
                    logger?.LogInformation(
                        "[StaticRepoImport] {Partition}: retired {Path} (its source folder was deleted).",
                        partition, node.Path);
                    return (string?)node.Path;
                })
                .Catch<string?, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "[StaticRepoImport] {Partition}: retiring {Path} failed (continuing).",
                        partition, node.Path);
                    return Observable.Return<string?>(null);
                }))
            .ToObservable()
            .MergeBounded(BatchSize)
            .Where(p => p is not null)
            .Select(p => p!)
            .ToList()
            .Select(list => list.ToImmutableList());
    }

    /// <summary>
    /// Creates (or returns the existing) DEDICATED import hub — the reachable hosted hub the whole
    /// static-repo import runs on, so its bulk <see cref="CreateOrUpdateNodeRequest"/> /
    /// <see cref="CreateNodeRequest"/> traffic is processed on THIS hub's action block, never the
    /// root mesh hub's (the router must stay free — see <see cref="ImportAll"/>).
    ///
    /// <para>Same reachable-hosted-hub pattern as <c>MeshNodeStreamCache</c>'s cache hub:</para>
    /// <list type="bullet">
    ///   <item>A PROCESS-UNIQUE address <c>import/{meshHubId}</c> — the <c>import</c> address-type is
    ///     declared stream-routed in <see cref="MeshConfiguration.DefaultStreamRoutedAddressTypes"/>,
    ///     so the silo's RoutingGrain dispatches to it via the cluster memory stream (keyed by the
    ///     mesh hub's Id so each process gets its own subscription).</item>
    ///   <item><c>WithInitialization(... RegisterStream(hub))</c> — registers the hub with the routing
    ///     service BEFORE any request is posted, so responses (query results, ImportContent acks)
    ///     route back to it instead of falling into the mesh-type NotFound trap.</item>
    ///   <item><c>WithNodeOperationExecution()</c> — the node create/upsert handlers PLUS the
    ///     declaration that makes <c>MeshService</c> target this hub, so the import's posts are
    ///     handled locally (and the handler's inner self-posted <c>CreateNodeRequest</c> stays on
    ///     this hub too, never the mesh hub). Before that opt-in existed, <c>MeshService</c> posted
    ///     to <c>GetMeshHub()</c> unconditionally and this hub's isolation bought nothing — the bulk
    ///     creates still ran on the router.</item>
    ///   <item><c>AddData()</c> — an <see cref="IWorkspace"/> so the upsert-of-existing path
    ///     (<c>hub.GetMeshNodeStream(path).Update</c>) can dispatch through the shared
    ///     <c>IMeshNodeStreamCache</c>.</item>
    /// </list>
    /// <see cref="HostedHubCreation.Always"/> + the stable address makes this idempotent: repeated
    /// <see cref="ImportAll"/> calls (and direct test <see cref="Import"/> calls that pass the mesh
    /// hub) reuse the one hub.
    /// </summary>
    private static IMessageHub CreateImportHub(IMessageHub meshHub, ILogger? logger)
    {
        var routingService = meshHub.ServiceProvider.GetRequiredService<IRoutingService>();
        var importAddress = new Address(ImportAddressType, meshHub.Address.Id);
        logger?.LogInformation("[StaticRepoImport] dedicated import hub at {Address} (off the mesh router).", importAddress);
        return meshHub.GetHostedHub(
            importAddress,
            config => config
                // 🚨 The import is INFRASTRUCTURE that runs on THIS hub's own action block — a
                // different thread from the caller's ImpersonateAsSystem scope, so that AsyncLocal
                // does NOT reach here. Declare the hub System so its own node/partition/activity
                // writes carry the system-security identity instead of failing closed under the
                // never-null guard (the import-activity phantom + NotFound storm, prod 2026-06-18).
                .WithPostingIdentity(PostingIdentity.System)
                .AddData()
                .WithNodeOperationExecution()
                .WithInitialization(h => h.RegisterForDisposal(routingService.RegisterStream(h))),
            HostedHubCreation.Always)!;
    }

    /// <summary>
    /// Imports a single static-repo source into its partition: provisions the partition
    /// schema, stamps the content-addressed import marker (idempotent — a prior
    /// Succeeded activity for the same fingerprint short-circuits), then upserts every
    /// source node, prunes stale ones, and syncs content imports. Runs on the supplied
    /// (dedicated import) hub. Reactive — Subscribe to run.
    /// </summary>
    /// <param name="hub">The hub the import runs on (typically the dedicated import hub).</param>
    /// <param name="source">The static-repo source to materialize.</param>
    /// <param name="logger">Optional logger; resolved from the hub when null.</param>
    /// <param name="syncModeOverride">Optional deploy-time override of the partition's
    /// <see cref="PartitionSyncMode"/>; when null the source's own <see cref="IStaticRepoSource.SyncMode"/>
    /// is used.</param>
    /// <returns>An observable that emits the import outcome for the partition.</returns>
    public static IObservable<StaticRepoImportResult> Import(
        IMessageHub hub, IStaticRepoSource source, ILogger? logger = null,
        PartitionSyncMode? syncModeOverride = null, ImportConflictPolicy? policy = null,
        IReadOnlySet<string>? changedNodePaths = null) =>
        ImportAs(hub.GetImportingReplica(), hub, source, logger, syncModeOverride, policy, changedNodePaths);

    /// <summary>The import as a named replica — the seam a test uses to run two of them in one mesh.</summary>
    internal static IObservable<StaticRepoImportResult> ImportAs(
        ImportingReplica? replica, IMessageHub hub, IStaticRepoSource source, ILogger? logger = null,
        PartitionSyncMode? syncModeOverride = null, ImportConflictPolicy? policy = null,
        IReadOnlySet<string>? changedNodePaths = null)
    {
        logger ??= hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.StaticRepoImporter");
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        // Effective per-partition prune policy: the deploy-time override wins, else the source's default.
        var syncMode = syncModeOverride ?? source.SyncMode;

        var nodes = source.EnumerateSourceNodes();
        // The partition root (namespace="", id=Partition) is a STANDARD part of every import — a
        // proper Space so the partition is routable + listable and has a landing page. Sources may
        // customize it (the Doc welcome page); otherwise we synthesize a generic Space root. It is
        // included in the fingerprint so editing the welcome re-imports.
        var root = ResolveRoot(source);
        // The inline content files are part of the content-version too: a commit that only adds,
        // edits or removes one must not match the previous import's marker, or the mirror never
        // runs (MeshWeaver#4394 exposed the gap — see PartitionSourceFingerprint.Compute).
        var fingerprint = PartitionSourceFingerprint.Compute(
            nodes.Append(root).ToArray(), source.Versioned, hub.JsonSerializerOptions,
            source.EnumerateInlineContentSyncs());
        var activityId = $"import-{fingerprint}";
        var activityNamespace = $"{source.Partition}/_Activity";
        // 🚨 issue #919 — THE MARKER. Content-addressed BY DESIGN and therefore the ONE id that cannot
        // be minted fresh per attempt: a Succeeded one is the durable "this exact content is already
        // imported" record the short-circuit below reads, and that only works if the id is derived
        // from the content. It is NOT a lock — see the note on Reimport: a Running marker is reclaimed,
        // not obeyed, so it excludes nobody. It is written ONLY through the idempotent, repair-capable
        // Upsert (CreateOrUpdateNodeRequest floors the version on the durable row it just read, #902/#909,
        // so even a forked/ghost lock row heals in place) — never through the per-progress-line stream
        // Update that made a faulted row fatal.
        var activityPath = $"{activityNamespace}/{activityId}";
        // 🚨 issue #919 — THE ATTEMPT. Everything a RUN writes WHILE it runs — the opening progress line,
        // every per-file ⚠/🗑 diagnostic, the terminal summary — goes to a FRESH node per attempt.
        // Before this split the run logged into the deterministic lock node, so a single poisoned prior
        // row at that id (memex Store 2026-08-07: v166, 16 KB, unloadable by its own hub) made EVERY
        // retry re-target the same broken node and die identically — each progress write burning the
        // 30 s "no initial state arrived" abort — with no way out but deleting the row by hand in SQL.
        // A fresh id per attempt means a faulted attempt can never be re-targeted, while the marker keeps
        // the content-addressed id its short-circuit depends on. The attempt history is also the log an
        // operator wants:
        // one node per run, not a single node overwritten in place.
        var attemptId =
            $"{activityId}-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}";
        var attemptPath = $"{activityNamespace}/{attemptId}";

        // 🚨 Provision the partition schema BEFORE the activity-lock create. The lock node lives at
        // {Partition}/_Activity/… — i.e. INSIDE the partition schema. On a not-yet-provisioned
        // partition the create would fault (42P01, no lazy schema create — see GhostSchemaInvariant)
        // and be misreported as "AlreadyRunning". EnsurePartitionProvisioned is reactive + pooled +
        // promise-cached, so Run's later re-provision of the touched partitions is a no-op.
        return ProvisionPartitions(hub, [source.Partition])
            // 🚨 #10332 — before anything is written or pruned: does a running replica's declaration
            // overrule this one? Then this replica yields. See ImportDeclarations.
            .SelectMany(_ => replica is not null && source.DeclaredByReplica
                ? hub.DeclareImport(source, fingerprint, replica, node => Upsert(hub, node), logger)
                : Observable.Return<string?>(null))
            .SelectMany(yielded => yielded is null
                ? EvaluateSource()
                : Observable.Return(new StaticRepoImportResult(source.Partition, fingerprint, yielded)));

        IObservable<StaticRepoImportResult> EvaluateSource() => Observable.Return(Unit.Default)
            // Short-circuit: a Succeeded import activity for this fingerprint = already imported.
            // (Existence check via query — eventually consistent. Nothing downstream re-checks, so a
            // stale miss simply re-runs the whole import; that is wasteful but harmless, because every
            // write it makes is an idempotent upsert of the same content.)
            .SelectMany(_ => meshService.Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{activityPath}")))
            .Take(1)
            .SelectMany(change =>
            {
                var existing = change.Items.FirstOrDefault();

                // 🚨 issue #919 — THE IMPORT'S OWN BOOKKEEPING IS NOT SUBJECT TO THE ACCESS STATE IT
                // REPAIRS. The lock, the attempt and the manifests are infrastructure records ABOUT the
                // import, not partition content, so they are written under the well-known System identity
                // — established per write inside Upsert's AsSystem and (since #919) carried across the
                // stream cache's per-path serial queue, whose Concat subscribes a queued write on the
                // PREVIOUS write's settle thread where the caller's scope is long gone. Without that a
                // grant-less partition could not record the progress of the sync sent to repair it: the
                // write's initial-state read was refused and it died with "no initial state arrived …
                // within 30s" — the repair needed the grants it existed to write (memex Store, 2026-08-07).
                // Only the BOOKKEEPING is Systemed here; the imported CONTENT keeps the exact write path
                // (and identity) it always had.
                // 🚨 `outcome` rides in ActivityLog.ReturnValue, not in the summary text (#3146). The
                // skip arm below decides whether to re-run from it, and a decision that parses a log
                // line is one re-wording away from silently re-importing forever again.
                MeshNode BookkeepingNode(
                    string id, string name, ActivityStatus status, ImportMarkerVerdict? verdict = null,
                    params LogMessage[] messages) =>
                    new(id, activityNamespace)
                    {
                        Name = name,
                        NodeType = ActivityNodeType.NodeType,
                        MainNode = source.Partition,
                        State = MeshNodeState.Active,
                        Content = new ActivityLog(ActivityCategory.Import)
                        {
                            Id = id,
                            HubPath = source.Partition,
                            Status = status,
                            End = status == ActivityStatus.Running ? null : DateTime.UtcNow,
                            ReturnValue = verdict is null
                                ? null
                                : System.Text.Json.JsonSerializer.SerializeToElement(verdict),
                            Messages = ImmutableList.CreateRange(messages),
                        }
                    };

                var lockName = $"Import {source.Partition} ({nodes.Count} nodes)";

                // 🚨 THE MARKER IS A CLAIM ABOUT THE **FULL** CONTENT — so only a run that
                // evaluated the full content may write it (issue #1326).
                //
                // `fingerprint` hashes EVERY source node. `changedNodePaths` scopes the run to the
                // handful a git diff says moved; the rest are not even looked at. A scoped run that
                // stamped `import-{fingerprint}` Succeeded therefore asserted "this partition holds
                // exactly content F" on the evidence of a partial pass — and once written, that
                // marker is permanent: every later import of the same repo content computes the same
                // F, hits the short-circuit, and returns "Skipped" with 0 nodes WITHOUT EVER READING
                // THE PARTITION. GitHubSyncService then reads "Skipped" as "the mesh already has this
                // commit" and advances LastSyncCommitSha to the head, so the next diff base is the
                // head and the diff is empty forever. A Space that under-imported once could never
                // converge again — a manual update reported "Imported Skipped (0 node(s))" while
                // genuinely behind, and only `force` (which bypasses both the diff and the marker)
                // fixed it. That is the memex-cloud report of 2026-08-12, end to end.
                //
                // A scoped run therefore records its verdict on the ATTEMPT only. Nothing is lost:
                // the attempt node carries the full log, and the next unscoped import re-evaluates
                // the content instead of trusting a claim nobody checked. The routine webhook path
                // is unaffected — it is scoped, so it never reached the short-circuit anyway.
                // A measured live-source mismatch cannot be bounded by a Git diff, which only
                // describes changes between commits and may be empty at the recorded commit.
                var effectiveChangedNodePaths = policy?.Reconcile == true ? null : changedNodePaths;
                var isScopedRun = effectiveChangedNodePaths is not null;

                // Terminal stamp on the LOCK — through Upsert, the repair-capable verb, so it lands on a
                // node that may not exist yet (the early-failure path) AND on one left forked by a prior
                // half-write. The human-readable log lives on the attempt; the lock carries the verdict
                // plus a pointer to the attempt that produced it.
                IObservable<int> StampLock(
                    ActivityStatus status, string summary, ImportMarkerVerdict? verdict = null) =>
                    // A scoped run never touches the content-addressed marker — see isScopedRun.
                    isScopedRun
                    ? Observable.Return(0)
                    : Upsert(hub, BookkeepingNode(activityId, lockName, status, verdict,
                            new LogMessage(summary, status is ActivityStatus.Succeeded
                                ? Microsoft.Extensions.Logging.LogLevel.Information
                                : status is ActivityStatus.Warning
                                    ? Microsoft.Extensions.Logging.LogLevel.Warning
                                    : Microsoft.Extensions.Logging.LogLevel.Error)))
                        .Catch<int, Exception>(ex =>
                        {
                            logger?.LogWarning(ex,
                                "[StaticRepoImport] {Partition}: could not stamp the import lock at {Path} (attempt log is at {Attempt}).",
                                source.Partition, activityPath, attemptPath);
                            return Observable.Return(0);
                        });

                // The content-skip path: the content fingerprint matches a prior Succeeded import, so
                // verify ONLY the CRITICAL governance (partition ROOT + its read-only _Policy —
                // Harness/Agent/Skill/Provider PublicRead). These MUST exist on every boot: if dropped
                // after a prior import (a cross-partition prune, a manual delete, a botched migration)
                // the content-skip would otherwise leave the partition UNREADABLE FOREVER (the "user
                // 'rbuergi' lacks Read permission on 'harness'" composer denial). 🚨 READ-FIRST: check
                // existence via the query and write ONLY what is missing — the old unconditional
                // re-upsert made every boot a per-partition write fan-out (root + every governance node
                // activating its per-node hub), which on a loaded mesh queued behind the boot storm and
                // timed out at 30s apiece (memex 2026-07-22). A steady-state boot is now pure reads.
                // The query is eventually consistent: a stale miss upserts idempotently (harmless); a
                // stale hit merely defers the heal to the next boot — the same lag the Succeeded-marker
                // short-circuit already accepts. Best-effort so a self-heal hiccup never fails the import.
                IObservable<StaticRepoImportResult> SkipWithGovernanceHeal()
                {
                    var governance = nodes
                        .Where(n => n.NodeType == "PartitionAccessPolicy"
                                    || n.Segments.Skip(1).Any(seg => seg.StartsWith('_')))
                        .ToArray();
                    logger?.LogInformation(
                        "[StaticRepoImport] {Partition} already at {Fingerprint} — content skipped; verifying root + {Count} governance node(s).",
                        source.Partition, fingerprint, governance.Length);
                    // No attempt runs on the skip path (nothing is imported), so there is no activity to
                    // log to — passing the LOCK's path here would resurrect the very "write progress into
                    // the durable marker" shape #919 removed, on a node that may itself be the faulted one.
                    return EnsureRoot(hub, source, root, activityPath: null, logger, policy: null, refreshExisting: false)
                        .SelectMany(_ => governance.Length == 0
                            ? Observable.Return(0)
                            : governance
                                .Select(g => meshService
                                    .Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{g.Path}"))
                                    .Take(1)
                                    .SelectMany(c => c.Items.Any(n =>
                                            string.Equals(n.Path, g.Path, StringComparison.OrdinalIgnoreCase))
                                        ? Observable.Return(0)
                                        : Upsert(hub, Materialize(g)))
                                    .Catch<int, Exception>(_ => Observable.Return(0)))
                                .ToObservable().MergeBounded(BatchSize).Sum())
                        .Select(_ => new StaticRepoImportResult(source.Partition, fingerprint, "Skipped"))
                        .Catch<StaticRepoImportResult, Exception>(ex =>
                        {
                            logger?.LogWarning(ex,
                                "[StaticRepoImport] {Partition}: governance self-heal failed (continuing skipped).",
                                source.Partition);
                            return Observable.Return(new StaticRepoImportResult(source.Partition, fingerprint, "Skipped"));
                        });
                }

                // The full (re-)import path. Acquire/refresh the import lock via the IDEMPOTENT Upsert
                // (which tolerates a stale "already exists"). This RECLAIMS a dead lock left by a
                // crashed/raced prior import (Status=Running that never finished — e.g. a rollout
                // briefly running two pods, or a materialization fault) instead of skipping forever
                // ("AlreadyRunning", 0 nodes): the prod Agent/Harness/Command wedge. Under System
                // (Upsert wraps AsSystem) so the lock write authorizes on read-only-_Policy partitions.
                IObservable<StaticRepoImportResult> Reimport() =>
                    // 1. Stamp the MARKER Running (deterministic id, repair-capable Upsert). This
                    //    records that an import is under way; it does not exclude a concurrent one.
                    //    Skipped for a scoped run, which may not write the full-content marker at
                    //    all (see isScopedRun) — a Running stamp it never resolves would leave a
                    //    reclaimable-but-pointless row at an id no run will ever complete.
                    (isScopedRun
                        ? Observable.Return(0)
                        : Upsert(hub, BookkeepingNode(activityId, lockName, ActivityStatus.Running)))
                        // 2. Open a FRESH attempt node — the only node this run logs progress to (#919).
                        .SelectMany(_ => Upsert(hub, BookkeepingNode(
                            attemptId, $"{lockName} — attempt {DateTime.UtcNow:u}", ActivityStatus.Running)))
                        .SelectMany(_ => Run(hub, source, nodes, root, attemptPath, fingerprint, syncMode, logger, policy, effectiveChangedNodePaths))
                        // 3. Stamp the verdict on the lock. Succeeded here is what makes the NEXT boot
                        //    skip; ImportedWithErrors stays Warning and a guarded-to-Failed run stays
                        //    Failed, so both re-import — exactly the statuses Run wrote before the split.
                        //    (Run guards its own faults into a "Failed" RESULT rather than an exception,
                        //    so this arm — not the Catch below — is what a failed run reaches.)
                        .SelectMany(result => StampLock(
                                // 🚨 #3589 — the marker records WHAT THE RUN LEFT UNDONE, not only
                                // its outcome word. `Preserved` and `PruneRefused` are the two ways
                                // an "Imported" run leaves the partition unequal to the content the
                                // marker id names, and the skip arm reads them before it trusts the
                                // claim. Written for every run so an absent value can keep its one
                                // honest meaning: UNKNOWN.
                                verdict: new ImportMarkerVerdict(result.Outcome)
                                {
                                    Preserved = result.Preserved,
                                    PruneRefused = result.PruneRefused,
                                },
                                status: result.Outcome switch
                                {
                                    "ImportedWithErrors" => ActivityStatus.Warning,
                                    // 🚨 #3101 — a Space whose assets the transport refused has NOT
                                    // succeeded. Falling through to the `_ => Succeeded` default would
                                    // stamp the content-addressed marker green and skip the Space on
                                    // every later boot, which is the defect itself.
                                    "ImportedWithRefusedContent" => ActivityStatus.Warning,
                                    // 🚨 The LOCK's status is the durable short-circuit the next boot
                                    // reads. An import a claim stopped from creating declared nodes has
                                    // NOT succeeded, so it must not stamp Succeeded here either —
                                    // otherwise the very next boot skips before it can look (#2211).
                                    "ImportedWithBlockedCreates" => ActivityStatus.Warning,
                                    // 🚨 #3146 — Failed, not Warning, and that is load-bearing: it is
                                    // the status the skip arm reads to stop re-running content that
                                    // provably cannot import at this fingerprint.
                                    StaticRepoImportResult.ContentErrorsOutcome => ActivityStatus.Failed,
                                    "Failed" => ActivityStatus.Failed,
                                    _ => ActivityStatus.Succeeded,
                                },
                                summary: AttemptChangedNothing(result)
                                    ? $"{result.Outcome}: nothing changed — the attempt was not kept (MeshWeaver#9588)."
                                    : $"{result.Outcome}: {result.Count} node(s) imported — see {attemptPath}.")
                            // 4. 🚨 MeshWeaver#9588 — an attempt that changed nothing leaves no node behind.
                            //    The attempt id is fresh per run (#919), so keeping every one grew the
                            //    partition's `_Activity` by one node per no-op run — a diff-scoped
                            //    webhook import over a manifest-less tree reaches this arm on every push.
                            .SelectMany(stamped => AttemptChangedNothing(result)
                                ? ForgetNoOpAttempt(hub, source.Partition, attemptPath, logger)
                                : Observable.Return(Unit.Default))
                            .Select(_ => result))
                        .Catch<StaticRepoImportResult, Exception>(ex =>
                        {
                            logger?.LogWarning(ex,
                                "[StaticRepoImport] {Partition} ({Fingerprint}) import failed: {Message}",
                                source.Partition, fingerprint, ex.Message);
                            // Surface to the activity log + a GUI bell notification linking to it —
                            // a failed boot import must be SEEN, never a silent wedge. The diagnostics
                            // go to the ATTEMPT (fresh id, guaranteed live), the verdict to the lock.
                            NodeTypeCompilationActivity.MarkFailed(hub, attemptPath, ex.Message, logger!);
                            NotifyStartupFailure(hub, source.Partition, attemptPath, ex.Message, logger);
                            return StampLock(ActivityStatus.Failed, $"Import failed: {ex.Message} — see {attemptPath}.")
                                .Select(_ => new StaticRepoImportResult(source.Partition, fingerprint, "Failed"));
                        });

                // No Succeeded marker → import. 🚨 Read the marker through the TOLERANT ContentAs, NEVER
                // a raw `existing.Content is ActivityLog {…}` pattern: a node read back from storage/query
                // carries its Content as a JsonElement, not the typed record, so the pattern-match fails
                // on a genuine Succeeded marker and re-imports every single time. ContentAs recovers the
                // degraded JsonElement (typed → as-is, JsonElement → deserialized, else null + logged).
                var existingLog = existing?.ContentAs<ActivityLog>(hub.JsonSerializerOptions, logger);

                // 🚨 #4459/#4456 — A CONTENT VERDICT IS FINAL FOR THE NODE THAT EARNED IT, NEVER FOR
                // THE PARTITION. This arm used to answer "Skipped" for the whole partition whenever
                // the marker recorded ContentErrorsOutcome, on #3146's argument: the marker is
                // content-addressed, so re-running re-reads the same bytes and re-derives the same
                // refusal (memex-cloud paid 19 full passes in 3 h — ≈425 identical validation
                // failures plus a NodeType compile storm each — for not making it).
                //
                // The argument is right and the GRANULARITY was wrong, and the granularity is what
                // cost memex.systemorph.com an evening on 2026-09-15. A literal NUL byte in ONE
                // file — Hosting/Deployment/Source/SelfUpdateRouting.cs — is unstorable in a
                // Postgres text column, so that one row was refused while 40 others landed. The pass
                // earned ContentErrorsOutcome on the evidence of that single node, the marker
                // recorded it for the partition, and every later import answered:
                //
                //     Skipped — an earlier FULL import already recorded this exact content at
                //     fingerprint bb9801101e859a21 … so the partition was not re-read
                //
                // which is not true: the import lost a node, and the sentence claims the content was
                // recorded. Five Hosting NodeTypes stayed parked on CS0246 SelfUpdateRouting, among
                // them Hosting/InstanceAction — so NO instance action could run on the control
                // instance at all (no Sample, no Logs, no HelmRelease, no Roll) — and the operator's
                // one repair, a re-import, was refused by this arm with that same sentence.
                //
                // The memory now lives PER NODE, in the partition's import manifest (see
                // RefusedTokenPrefix and the refusal skip in Run's stage loop): the write that
                // provably fails is not re-issued — no storm, and #3146's measurement is pinned on
                // WRITE REQUESTS rather than on the word "Skipped" — while every other node in the
                // partition is evaluated again, so a re-import can still repair, create and prune.
                // ImportedWithContentErrors is therefore no longer a fingerprint-recording outcome:
                // the marker keeps it as a RECORD of what happened, never as a licence to skip.
                if (existingLog is not { Status: ActivityStatus.Succeeded })
                {
                    if (existingLog is { Status: ActivityStatus.Failed }
                        && MarkerOutcome(existingLog) == StaticRepoImportResult.ContentErrorsOutcome)
                        logger?.LogInformation(
                            "[StaticRepoImport] {Partition}: the marker at {Fingerprint} records a "
                            + "CONTENT verdict. Re-importing anyway — the refusal is remembered per "
                            + "node, so the refused write is not re-issued while the rest of the "
                            + "partition is evaluated. See {Path}.",
                            source.Partition, fingerprint, activityPath);
                    return Reimport();
                }

                // A FORCED import must re-apply even when the content fingerprint is unchanged: its
                // purpose is to overwrite/prune local edits back to the (possibly identical) repo
                // state, which the content-skip short-circuit below would otherwise bypass — leaving
                // the very local changes the caller asked to discard. Force always re-runs.
                if (policy?.Force == true)
                {
                    logger?.LogInformation(
                        "[StaticRepoImport] {Partition}: forced re-import at unchanged fingerprint {Fingerprint}.",
                        source.Partition, fingerprint);
                    return Reimport();
                }

                // 🚨 A RECONCILING import re-evaluates the partition too (2026-09-08). The marker
                // says "this partition held content F once"; the caller has MEASURED that it no
                // longer does — a sealed bundle baked from exactly this commit was declined because
                // the live sources disagree with it, which on memex.systemorph.com meant three files
                // a commit had deleted were still compiled into every type two days later. Unlike a
                // forced import the conflict policy stays armed: a person's edit is still preserved;
                // only the short-circuit that would have answered "Skipped" without reading the
                // partition is bypassed.
                if (policy?.Reconcile == true)
                {
                    logger?.LogInformation(
                        "[StaticRepoImport] {Partition}: reconciling re-import at unchanged fingerprint "
                        + "{Fingerprint} — the live partition was measured to disagree with it.",
                        source.Partition, fingerprint);
                    return Reimport();
                }

                // 🚨 issue #3589 — A SUCCEEDED MARKER IS A CLAIM ABOUT THE **PARTITION**, AND ONLY A
                // RUN THAT CONVERGED MAY MAKE IT.
                //
                // The id is content-addressed on the SOURCE, but what the next run reads out of it is
                // "this partition holds exactly content F" — and it reads that INSTEAD of the
                // partition. A run that kept live nodes back (from an overwrite or from the prune)
                // did not make that true; nor did one whose prune could not run at all (#3614). Both
                // stamped Succeeded anyway, so the very next trigger answered "Skipped" — and
                // GitHubSyncService then read Skipped's `Preserved = 0`, a zero nothing measured, as
                // "the mesh is in sync" and advanced LastSyncCommitSha to the branch head. The
                // partition is then declared converged to a commit whose tree it does not match, and
                // no later import ever looks again.
                //
                // Measured end to end on memex.systemorph.com: the 2026-09-07 10:15Z Crm import found
                // all five nodes the repo had deleted, preserved all five ("kept 5 local change(s),
                // pruned 0"), stamped import-0ff4e895224bfde0 Succeeded, and at 23:11Z the next sync
                // skipped and advanced the commit pointer. Three retired Crm/Source/Mail* files were
                // still compiled into every Crm type two days after the commit that deleted them, and
                // every Crm bundle stayed refused on its source fingerprint (#2813).
                //
                // 🚨 An ABSENT verdict is UNKNOWN, never zero — the marker predates this field, so
                // nothing recorded whether that run converged. Reading it as "converged" is exactly
                // the fail-open zero this fixes, and it is also what would leave every partition
                // ALREADY in this state stranded for ever: the residue is retired by the ONE
                // re-import an unknown verdict buys. That re-import is cheap and self-limiting — at
                // an unchanged fingerprint the per-node manifest matches, so it writes nothing and
                // recompiles nothing — and it ends the moment a converged run stamps a real verdict.
                if (!MarkerConverged(existingLog))
                {
                    logger?.LogInformation(
                        "[StaticRepoImport] {Partition}: the marker at {Fingerprint} says imported, but "
                        + "the run that wrote it did NOT converge (or recorded no verdict) — re-importing "
                        + "rather than skipping on a claim nothing checked.",
                        source.Partition, fingerprint);
                    return Reimport();
                }

                // 🚨 SELF-HEAL CONTENT, not just governance. A Succeeded marker means "imported once" —
                // but the content NODES can be dropped after the fact (a cross-partition prune, a manual
                // delete, a botched migration) while the marker + _Policy survive, leaving the partition's
                // skills MISSING FOREVER ("a user didn't see the core app skills", prod). Cheaply verify
                // a CONTENT sentinel is still present; if it's gone, fall through to the full idempotent
                // re-import instead of skipping. Eventually-consistent query: a stale miss re-imports
                // idempotently — wasteful, not wrong, which is the same property that lets two replicas
                // import concurrently (nothing serialises them; every write on the path is an upsert).
                return ReadNodeManifest(hub, source.Partition).SelectMany(currentManifest =>
                {
                    // A success marker is history; this manifest describes the LAST evaluated
                    // source. B -> A -> B must not skip merely because B succeeded before A
                    // replaced its nodes. Include the root so a root-only rollback is covered too.
                    // Older manifests omit the root and safely buy one incremental full pass.
                    var sourceTokens = nodes.Append(root)
                        .Where(n => !string.IsNullOrEmpty(n.Path))
                        .GroupBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
                        .ToImmutableDictionary(g => g.Key,
                            g => PartitionSourceFingerprint.ComputeNodeToken(g.First(), hub.JsonSerializerOptions),
                            StringComparer.OrdinalIgnoreCase);
                    if (currentManifest.Count != sourceTokens.Count
                        || sourceTokens.Any(entry => !currentManifest.TryGetValue(entry.Key, out var token)
                            || !string.Equals(token, entry.Value, StringComparison.Ordinal)))
                    {
                        logger?.LogInformation(
                            "[StaticRepoImport] {Partition}: historical marker at {Fingerprint} no longer "
                            + "matches the current import manifest — evaluating the full source.",
                            source.Partition, fingerprint);
                        effectiveChangedNodePaths = null;
                        isScopedRun = false;
                        return Reimport();
                    }

                    var contentSentinel = nodes.FirstOrDefault(n =>
                        n.NodeType != "PartitionAccessPolicy"
                        && !n.Segments.Skip(1).Any(seg => seg.StartsWith('_')));
                    if (contentSentinel is null)
                        return SkipWithGovernanceHeal(); // governance-only source — no content to verify

                    return meshService.Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{contentSentinel.Path}"))
                        .Take(1)
                        .SelectMany(sentinelChange =>
                        {
                            if (sentinelChange.Items.Any())
                                return SkipWithGovernanceHeal();
                            logger?.LogWarning(
                                "[StaticRepoImport] {Partition}: marker at {Fingerprint} says imported, but content sentinel '{Path}' is MISSING — self-healing via full re-import.",
                                source.Partition, fingerprint, contentSentinel.Path);
                            return Reimport();
                        });
                });
            });
    }

    private static IObservable<StaticRepoImportResult> Run(
        IMessageHub hub, IStaticRepoSource source, IReadOnlyList<MeshNode> nodes,
        MeshNode root, string activityPath, string fingerprint, PartitionSyncMode syncMode, ILogger? logger,
        ImportConflictPolicy? policy = null, IReadOnlySet<string>? changedNodePaths = null)
    {
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        // AppendLogs, not AppendLog: the batched overload takes a LogMessage the caller built, which
        // is what lets this sentence carry its catalog key (#3281). AppendLog's own `string message`
        // parameter cannot — it never sees a sentence, only text.
        NodeTypeCompilationActivity.AppendLogs(hub, activityPath,
            [
                new LogMessage($"Importing {nodes.Count} node(s) into {source.Partition}…",
                        Microsoft.Extensions.Logging.LogLevel.Information)
                    .WithKey("activity.import.importing",
                        ("count", nodes.Count), ("partition", source.Partition)),
            ],
            logger!);

        // Read the existing target subtree(s) ONCE. A source's nodes may span MULTIPLE partitions
        // (e.g. the model catalog: the read-only _Policy under "Model", the provider/model content
        // under "_Provider"), so read each touched partition's subtree. The snapshot yields each
        // target's SyncBehavior (skip decision), its identity (CreatedDate/CreatedBy, preserved on
        // overwrite), and the prune candidate set. Eventual consistency is tolerated here because the
        // import is idempotent, NOT because anything excludes a concurrent one: a second replica
        // running the same fingerprint writes byte-identical content, so a snapshot that misses its
        // writes re-upserts rather than diverging. (The marker at import-{fingerprint} is a
        // short-circuit record, not a lock — a Running one is reclaimed, not obeyed.)
        // 🚨 …and ALWAYS the source's own partition (review on #7641): when an Ignore pattern
        // excludes every remaining child (`*`, or the last one), `nodes` is empty and no partition
        // would be read — the snapshot comes back empty and the nodes the manifest records this
        // source importing are never even evaluated for retirement. The manifest is per
        // source.Partition, so that partition is always the one a prune may have to look at.
        var partitions = nodes
            .Select(n => FirstSegment(n.Path))
            .Append(source.Partition)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // 🚨 Reactively ensure each touched partition's storage (PG schema) exists BEFORE reading or
        // writing — via the STANDARD IPartitionStorageProvider.EnsurePartitionProvisioned, which is
        // reactive + POOLED (the PG impl runs CREATE SCHEMA on the pg pool and promise-caches it; the
        // schema name is lowercased correctly). Providers that don't own the partition no-op. This is
        // the canonical provisioning entry point — never declare PartitionDefinition nodes to force a
        // schema (that path used the namespace verbatim and provisioned the wrong CASE). No async,
        // no FromAsync — all IObservable. See Doc/Architecture/ControlledIoPooling.md + StaticRepoImport.md.
        // (source.Partition was already provisioned in Import before the activity lock; the promise
        // cache makes this a no-op for it and provisions any additional touched partition, e.g. _Provider.)
        var provision = ProvisionPartitions(hub, partitions);

        // 🚨 .Complete() — this read is an ENUMERATION, not a search, and it gates a DESTRUCTIVE
        // decision (issue #3589). A node this snapshot does not return is never a prune candidate,
        // which is silent and in the safe direction; but a node it does not return is ALSO absent
        // from the "what exists" half of every later comparison, and an unpinned read that inherits
        // a bound from anywhere pages a set the caller iterates as complete. Declaring it is the
        // point: no future limit may quietly turn this subtree read into a page.
        var existingSubtrees = partitions.Length == 0
            ? Observable.Return((Items: (IEnumerable<MeshNode>)Array.Empty<MeshNode>(), Gap: (string?)null))
            : Observable.Zip(partitions.Select(p => NodesOf(meshService, p)))
                .Select(lists => (
                    Items: lists.SelectMany(list => list?.Items ?? []),
                    Gap: lists.Select(NodeTypeInstanceProbe.GapOf).FirstOrDefault(gap => gap is not null)));

        return provision
            // Root-first: ensure the Space partition root exists (standard import step) before the
            // children. Children depend only on the schema (provisioned above), but the root is what
            // makes the partition a routable + listable Space with a landing page.
            //
            // 🚨 #6628 — EnsureRoot's answer is KEPT: the root is in the manifest like every other
            // source node, and the manifest may claim its token only when this write was acknowledged
            // (a claimed root is left untouched, and an "already exists" applied nothing).
            .SelectMany(_ => EnsureRoot(hub, source, root, activityPath, logger, policy))
            .SelectMany(rootOutcome => existingSubtrees.Take(1)
                .Select(listed => (listed.Items, listed.Gap, Root: rootOutcome)))
            .Take(1)
            // Authoritatively read each partition ROOT's claim (GetMeshNodeStream, NOT the lagged query
            // snapshot above): a just-set "sync: none" (ExcludeThisAndChildren) must be honoured even
            // before the eventually-consistent read-model catches up, or the next import silently
            // re-enables sync on the freshly-decoupled partition. CQRS: never decide on a single node's
            // content from the query. EnsureRoot already ensured the root exists, so this resolves promptly.
            .SelectMany(rooted => Observable.Zip(
                    ReadClaimedRoots(hub, partitions),
                    // Authoritative content-manifest read (owner round-trip, NOT the lagged `existing`
                    // query snapshot): the manifest a just-completed prior import wrote can be invisible
                    // to the eventually-consistent query, which would leave prune with an empty owned set
                    // and silently NOT prune a genuinely-removed source file. Same freshness guard as
                    // ReadClaimedRoots; absent (first import) resolves promptly to an empty set (#435).
                    // Only for a source that ships content files: the mirror is the manifest's one
                    // reader and does not run without them, and nothing else ever writes it, so the
                    // read would ask for a node that does not exist on every import (#10279).
                    source.EnumerateInlineContentSyncs().Count > 0
                        ? ReadContentManifest(hub, source.Partition)
                        : Observable.Return(PreviousContent.None),
                    // The per-node import manifest gets the SAME authoritative read: parsed from the
                    // lagged query snapshot it can miss the map a just-completed import wrote, which
                    // silently degraded the NEXT import to "everything changed" — a full re-write of
                    // every node (churn versions, and a release request for every type in the
                    // partition now that updates recompile what they change).
                    ReadNodeManifest(hub, source.Partition),
                    (claimedRoots, previousContent, nodeManifest) =>
                        (existingItems: rooted.Items, listGap: rooted.Gap, root: rooted.Root,
                            claimedRoots, previousContent, nodeManifest)))
            .SelectMany(snapshot =>
            {
                var existing = snapshot.existingItems
                    .Where(n => !string.IsNullOrEmpty(n.Path))
                    .GroupBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                // Per-node incremental diff. The previous import stored each source node's token in the
                // manifest ({partition}/_Activity/import-manifest — an ActivityLog whose ReturnValue holds
                // the {path→token} map), read AUTHORITATIVELY above (ReadNodeManifest). A node whose token
                // still matches AND is present is upserted-skipped below; a missing/empty manifest (first
                // import, or a wipe) hashes everything as changed → full import (safe). This is what makes
                // a one-node edit re-import one node.
                var manifest = snapshot.nodeManifest;
                // The git diff is the normal write scope, but a parser/model upgrade can change the
                // materialized source token for an unchanged JSON file (for example, a new typed
                // property that an older image silently discarded). Such nodes are re-evaluated below
                // only when the prior manifest proves their token changed.
                //
                // 🚨 A drifted path is only a CANDIDATE here, never a claim. Re-evaluating it can still
                // end without a write — the two-way policy preserves a server-newer node, or the upsert
                // fails — and recording its new source token for content that never landed is the
                // #1326 false claim again. The manifest claims ONLY the written set (#6628, see
                // WriteManifest), so a preserved drifted node keeps its prior token, which is exactly
                // what makes the next pass evaluate it again.

                // The content-collection file paths the source owned at the LAST import (read
                // authoritatively above from {partition}/_Activity/content-manifest). The inline content
                // mirror prunes ONLY these, so a user upload the source never tracked survives a boot
                // re-import (issue #435). Empty on first import / any parse failure → prune nothing.
                var previousContent = snapshot.previousContent;

                // Subtrees claimed wholesale — nothing at or under these paths is synced. A claimed
                // partition ROOT (authoritative read above) decouples its WHOLE subtree; a child claimed
                // in the snapshot decouples its own subtree.
                var excludedRoots = existing.Values
                    .Where(n => n.SyncBehavior == SyncBehavior.ExcludeThisAndChildren)
                    .Select(n => n.Path)
                    .Concat(snapshot.claimedRoots)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                bool IsClaimed(string path, MeshNode? target) =>
                    (target is not null && target.SyncBehavior != SyncBehavior.Include)
                    || excludedRoots.Any(root => IsAtOrUnder(path, root));

                // 🚨 issue #2556 — TYPE BEFORE INSTANCE. The create pipeline refuses a node whose
                // NodeType names nothing the mesh knows ("NodeType 'X' is not registered" — which is
                // an IStorageAdapter.Exists probe on the type's PATH, not a TypeRegistry fact). The
                // writes below used to go out in the source's own enumeration order, five at a time,
                // so a repo shipping an instance of a type it introduces had that instance refused
                // whenever enumeration happened to put it first. The #2229 baseline guard then held
                // the sync baseline so a later pass would retry — and the retry re-ran the SAME
                // ordering, so it failed identically, forever (memex-cloud: 6,902 refusals in 90
                // minutes; one node refused 40 times in 120). The order was the defect, not the
                // retry, so the fix is the order. See ImportWriteOrder for the two edges, the cycle
                // policy, and why ordering is sufficient (the type write is commit-then-publish, so
                // there is no registration lag left for it to merely postpone).
                var plan = ImportWriteOrder.Plan(nodes);
                if (plan.Cyclic.Count > 0)
                    logger?.LogWarning(
                        "[StaticRepoImport] {Partition}: {Count} node(s) form a NodeType dependency CYCLE, "
                        + "so no write order can satisfy them all: {Paths}. They are written in path order "
                        + "at the position their component becomes ready (never demoted to last, #1347); "
                        + "any member the type check then refuses is reported as a blocked create.",
                        source.Partition, plan.Cyclic.Count, string.Join(", ", plan.Cyclic));

                // Per source node: skip claimed; otherwise UPSERT through the single canonical verb
                // (CreateOrUpdateNodeRequest — the same path NodeCopyHelper uses). It creates absent
                // nodes and updates existing ones (version re-stamped by the owner), materializing
                // content + prerender through the real pipeline. Preserve owner identity on update.
                //
                // 🚨 STAGED, not one flat fan-out: everything inside a stage still runs BatchSize-wide
                // (the boot-load bound is unchanged), and a stage begins only once the previous one has
                // COMPLETED — which for a create means committed, so the type is visible to the probe
                // the next stage's instances run. A well-formed source is 2–3 stages, so this costs two
                // barriers, not N round-trips.
                return ProbeUnsatisfiableTypes(hub, nodes, plan, logger).SelectMany(unsatisfiableTypes =>
                {
                // A node whose NodeType this pass CANNOT put in place first — carried by no source and
                // absent from the mesh, or carried but inside a cycle with it.
                //
                // 🚨 This used to carry `target is null` inside it, with the comment "an UPDATE never
                // runs the create path's type check". That was true and is no longer: #2993 closed the
                // update path too, so the two cases have to be told apart HERE rather than relying on
                // the write boundary to look the other way. A node that does not exist yet is still a
                // blocked create (no write attempted, reported, self-heals — see
                // Doc/Architecture/ImportWriteOrdering); a node that ALREADY exists still takes the
                // write, now through the named bypass, and is reported as such.
                bool TypeCannotLand(MeshNode sourceNode) =>
                    !string.IsNullOrEmpty(sourceNode.NodeType)
                    && unsatisfiableTypes.Contains(sourceNode.NodeType!)
                    && !ImportWriteOrder.TypeIsOrderedAhead(plan, sourceNode);

                // 🚨 ONE WRITE PER STAGE, NOT ONE PER NODE (Systemorph/MeshWeaver.Plugins#1013).
                // The decision for a source node is PURE — claimed? blocked? outside the git diff?
                // unchanged? server-newer? — so it is taken here, in memory, for the whole stage
                // before anything is posted. Only the nodes that actually have to be written reach
                // a hub, and the ones that are plain CREATES (this pass read no node at that path)
                // travel together in ONE CreateNodesRequest per chunk: one cross-hub round-trip
                // instead of N, and ONE IStorageAdapter.WriteMany instead of N single Writes —
                // which on Postgres is one NpgsqlBatch per (schema, table) window rather than N
                // statements. The bulk verb is the SAME pipeline the singular create runs (partition
                // bootstrap, every validator including RLS, the type-existence probe, the
                // post-creation handlers), so nothing is bypassed: this is the canonical mesh verb,
                // just addressed to a list. Writes that are NOT plain creates keep the per-node
                // canonical upsert, because that is where the write has to route through the OWNING
                // per-node hub's stream — an update is applied by the node's own hub, never by the
                // mesh hub, and satellites and grants carry per-node lifecycle guards.
                bool IsBulkCreate(MeshNode node, MeshNode? target) =>
                    // Absent as far as this pass could tell. The snapshot is eventually consistent,
                    // so this can be stale — the bulk verb re-reads authoritatively and reports any
                    // path that turned out to exist in CreateNodesResponse.Existing, which falls
                    // back to the per-node upsert below rather than being dropped.
                    target is null
                    // The refusal rules of CreateNodesRequest itself, asked of the contract rather
                    // than re-derived here — one implementation, so the two cannot drift.
                    && CreateNodesRequest.BulkRefusal(node) is null;

                // The round-trip count this import reports back (StaticRepoImportResult.WriteRequests)
                // — the evidence that the writes really are batched, in the operator's own log line.
                var tally = new WriteTally();

                var upserted = Observable.Concat(plan.Stages
                    .Select(stage =>
                    {
                        // ——— Decide, in stage order, without touching the mesh. ———
                        var settled = new List<ImportItem>();
                        var bulk = new List<MeshNode>();
                        // 🚨 A single carries its BYPASS DECISION with it (#2993). An update that
                        // retypes an existing node to something this pass cannot put in place first
                        // has to ask the write boundary for the import ordering escape hatch BY NAME,
                        // and name what it did — so the flag and its ⚠ line are decided here, in the
                        // same pure pass as every other per-node decision, and travel to WriteOne.
                        var singles = new List<(MeshNode Node, bool Bypass, LogMessage? Log)>();
                        // A stage may carry the SAME path twice (ImportWritePlan keeps duplicates
                        // together in input order). The bulk verb refuses a batch with a duplicate
                        // path, and last-writer-wins is the semantics a duplicate has always had —
                        // so only the first copy is bulk-creatable and every later one takes the
                        // per-node upsert, which runs AFTER the batch (Concat below).
                        var seenInStage = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        foreach (var sourceNode in stage)
                        {
                            var path = sourceNode.Path;
                            existing.TryGetValue(path, out var target);
                            if (IsClaimed(path, target))
                            {
                                // 🚨 A CLAIMED SKIP OF A NODE THAT DOES NOT EXIST IS NOT A SKIP — it is a
                                // node the source declares that can NEVER appear, and it is counted and
                                // NAMED (see the terminal-status decision below). A claim means "this is
                                // the admin's now, don't overwrite it"; there is nothing to protect on a
                                // path the mesh has no node at, so a claim that blocks its CREATION is a
                                // claim that is wider than the thing it protects. That is issue #2211:
                                // Provider/{name} was claimed ExcludeThisAndChildren, so the 12 configured
                                // LanguageModel children were declined on every boot, the import wrote
                                // "Imported: 0 node(s)" and stamped the marker Succeeded — and Succeeded at
                                // that fingerprint is the durable short-circuit, so every later boot
                                // skipped before it could look at anything. Permanent AND invisible.
                                logger?.LogDebug(
                                    "[StaticRepoImport] {Partition}: skip claimed {Path}", source.Partition, path);
                                settled.Add(new ImportItem(
                                    Claimed: 1, Blocked: target is null ? path : null));
                                continue;
                            }

                            // 🚨 A TYPE THIS PASS CANNOT PUT IN PLACE IS DRIFT, NOT A FAILURE TO RETRY
                            // (#2556). Ordering fixes the case where the type is carried by this very
                            // import; it cannot fix a type that arrives from ANOTHER partition/repo, nor a
                            // cycle where two nodes type each other. Attempting the write anyway is what
                            // produced the 6,902 refusals: the create is refused, the ⚠ counts as a per-file
                            // FAILURE, and Failed>0 holds the git baseline — so one node whose type lives
                            // elsewhere froze every LATER commit of the same repo as well, while the same
                            // refusal was re-logged on every pass. Named as a BLOCKED CREATE instead: the
                            // marker is stamped Warning (so the next boot re-attempts and it self-heals the
                            // moment the defining source is installed), the path and the missing type are
                            // reported, and the baseline is free to move on. No write is attempted, so the
                            // refusal — and its log line — is not produced at all.
                            if (target is null && TypeCannotLand(sourceNode))
                            {
                                logger?.LogWarning(
                                    "[StaticRepoImport] {Partition}: {Path} declares NodeType '{NodeType}', which "
                                    + "this source does not carry ahead of it and the mesh does not have — the "
                                    + "create would be refused. Recorded as a blocked create; import the source "
                                    + "that defines '{NodeType}', or drop the node.",
                                    source.Partition, path, sourceNode.NodeType, sourceNode.NodeType);
                                settled.Add(new ImportItem(
                                    Blocked: path,
                                    Log: new LogMessage(
                                        $"🚫 {path}: NodeType '{sourceNode.NodeType}' is not carried by this "
                                        + "source and is absent from the mesh — no write order can create it.",
                                        Microsoft.Extensions.Logging.LogLevel.Warning)
                                        .WithKey("activity.import.nodeTypeCannotLand",
                                            ("path", path), ("nodeType", sourceNode.NodeType))));
                                continue;
                            }

                            var token = PartitionSourceFingerprint.ComputeNodeToken(sourceNode, hub.JsonSerializerOptions);

                            // 🅶 Git-diff scope: when the caller supplied the changed-path set (a webhook /
                            // reimport that diffed the last-synced commit against the new head), an EXISTING
                            // node NOT in that set is normally skipped. There is one measured exception:
                            // its current parsed-source token differs from the prior manifest. The raw file
                            // can be unchanged while a new platform model recognizes fields an older image
                            // discarded, so that token drift is evidence to re-evaluate this node. A missing
                            // manifest still skips out-of-diff nodes, preserving the guard against a stale
                            // manifest causing every webhook to re-materialise the partition → mass recompile
                            // storm (memex-cloud 2026-07-23). A node ABSENT from the DB is NOT skipped even if
                            // outside the diff (first materialisation / self-heal safety), and prune still runs
                            // over the full source set, so deletes are unaffected.
                            if (changedNodePaths is not null && target is not null
                                && !changedNodePaths.Contains(path))
                            {
                                var hasPriorToken = manifest.TryGetValue(path, out var priorToken);
                                var parsedSourceDrifted = hasPriorToken
                                    && (priorToken is null
                                        || (!string.Equals(priorToken, token, StringComparison.Ordinal)
                                            && !IsRefusalOf(priorToken, token)));
                                if (!parsedSourceDrifted)
                                {
                                    // 🚨 A server-newer node OUTSIDE the diff scope is still a pending
                                    // LOCAL change: the repo copy didn't change, so there is nothing to
                                    // apply — but the mesh is AHEAD of the repo for this node (the edit
                                    // isn't committed back yet). Count it PRESERVED so the caller does
                                    // not advance the conflict horizon (LastSyncedAt) past it — otherwise
                                    // a LATER repo edit to this file would no longer see it as "newer on
                                    // the server" and silently overwrite the edit (issue #677).
                                    if (policy?.PreservesServerCopyOf(target) == true)
                                    {
                                        logger?.LogDebug(
                                            "[StaticRepoImport] {Partition}: outside git-diff scope, {Path} is server-newer — counted preserved.",
                                            source.Partition, path);
                                        settled.Add(new ImportItem(Preserved: 1));
                                        continue;
                                    }
                                    logger?.LogDebug(
                                        "[StaticRepoImport] {Partition}: outside git-diff scope, skipping {Path}",
                                        source.Partition, path);
                                    settled.Add(new ImportItem());
                                    continue;
                                }

                                logger?.LogDebug(
                                    "[StaticRepoImport] {Partition}: {Path} is outside the git-diff scope, "
                                    + "but its parsed source token differs from the prior import — re-evaluating.",
                                    source.Partition, path);
                            }

                            // Incremental skip: unchanged since the last import (same source token) AND the
                            // node is actually present (so a DELETED node still re-imports). A node a runtime
                            // writer CHANGED since is NOT detected here — the token describes the source, not
                            // the live node — so only Force or Reconcile re-applies it (#6639). Skips the
                            // expensive cross-hub upsert + owner re-render. Token is over the RAW source node,
                            // matching what the manifest stored.

                            // 🚨 #4459/#4456 — THE REFUSAL IS REMEMBERED PER NODE, NOT PER PARTITION.
                            //
                            // A previous pass evaluated exactly these bytes at exactly this path and
                            // the write path refused them for a reason that is a verdict about the
                            // bytes (IsContentVerdict). Re-issuing that write re-derives the identical
                            // refusal — the cost #3146 measured on memex-cloud: 19 full passes in 3 h,
                            // ≈425 identical failing upserts plus a NodeType compile each.
                            //
                            // That memory USED to live on the content-addressed marker, as a verdict
                            // about the WHOLE partition, and answering "Skipped" on it is what turned
                            // one dropped node into an outage: on 2026-09-15 a literal NUL byte in
                            // Hosting/Deployment/Source/SelfUpdateRouting.cs made Postgres refuse that
                            // ONE row, the marker recorded a content verdict for the partition, and
                            // every later import answered "an earlier FULL import already recorded
                            // this exact content … the partition was not re-read" — a claim about 40
                            // nodes made on the evidence of 1. Five Hosting NodeTypes stayed parked on
                            // CS0246 and no instance action could run on the control instance.
                            //
                            // Per node, both hold: the write that provably fails is not re-issued (no
                            // storm), and every other node in the partition is still evaluated, so a
                            // re-import can still repair, create and prune (no freeze). Force and
                            // Reconcile bypass it — re-applying regardless is their whole purpose.
                            //
                            // 🚨 The sentence says "the mesh does not hold this content", NOT "the node
                            // is not in the mesh" — deliberately, because a refused write is not always
                            // a refused CREATE. An UPDATE refused on a node that already exists leaves
                            // that node PRESENT and STALE, and telling an operator it is absent would
                            // send them looking for the wrong thing.
                            if (policy?.Force != true && policy?.Reconcile != true
                                && manifest.TryGetValue(path, out var priorEntry)
                                && IsRefusalOf(priorEntry, token))
                            {
                                logger?.LogDebug(
                                    "[StaticRepoImport] {Partition}: {Path} was REFUSED at this exact "
                                    + "content by an earlier pass — reported, not re-attempted.",
                                    source.Partition, path);
                                // 🚨 #4469 — REPORT THE ORIGINAL REASON when the ledger kept one.
                                // The generic sentence is now the fallback for an entry written
                                // before reasons were recorded, not the only thing a remembered
                                // refusal can ever say: an operator who re-syncs and reads "the
                                // manifest says so, re-import with force to find out why" has been
                                // handed the shape of an answer instead of the answer.
                                // 🚨 #4469 — REPORT THE ORIGINAL REASON when the ledger kept one,
                                // under its OWN catalog key.
                                //
                                // 🚨 The existing key's TEMPLATE is left exactly as it was
                                // (Copilot review). Activity log messages are PERSISTED with their
                                // arguments, and pre-#4469 rows stored only `path`; adding
                                // `{reason}` to that template would make every historical import
                                // activity render a literal "{reason}" for ever, because
                                // LocalizationCatalog.GetNamed deliberately leaves an unknown
                                // placeholder visible. A second key is the only shape that can
                                // carry a new argument without rewriting the past — and it doubles
                                // as the correct wording for a ledger entry written before reasons
                                // were recorded, which genuinely has none to report.
                                var recordedReason = RefusalReasonOf(priorEntry);
                                var rememberedReason = recordedReason ?? RememberedRefusalReason;
                                var refusedBefore = recordedReason is null
                                    ? new LogMessage(
                                            $"⚠ {path} was REFUSED at this exact content by an earlier "
                                            + "import, so the mesh does NOT hold it — the same bytes "
                                            + "break the same rule, and no write was attempted. Fix the "
                                            + "source file, or re-import with force to see the refusal "
                                            + "again in full.",
                                            Microsoft.Extensions.Logging.LogLevel.Warning)
                                        .WithKey("activity.import.itemRefusedBefore", ("path", path))
                                    : new LogMessage(
                                            $"⚠ {path} was REFUSED at this exact content by an earlier "
                                            + "import, so the mesh does NOT hold it — the same bytes "
                                            + $"break the same rule, and no write was attempted "
                                            + $"({recordedReason}). Fix the source file in the "
                                            + "repository and re-import.",
                                            Microsoft.Extensions.Logging.LogLevel.Warning)
                                        .WithKey("activity.import.itemRefusedBeforeWithReason",
                                            ("path", path), ("reason", recordedReason));
                                settled.Add(new ImportItem(
                                    Failed: 1,
                                    FailedDeterministic: 1,
                                    Failure: new FailedImport(path, rememberedReason, true),
                                    Log: refusedBefore));
                                continue;
                            }

                            // Reconcile was requested because this ledger disagrees with the live
                            // sources; evaluate the write with conflict protection instead of trusting it.
                            // 🚨 Force bypasses this skip too (#6639). The manifest token records what the
                            // import last WROTE, not what the node holds now, so "token unchanged" cannot
                            // tell an untouched node from one a runtime writer overwrote since. A forced
                            // import exists to discard exactly that drift; skipping here made it report
                            // "Imported" while the drifted rows stayed as they were.
                            if (policy?.Reconcile != true && policy?.Force != true && target is not null
                                && manifest.TryGetValue(path, out var prevToken)
                                && string.Equals(prevToken, token, StringComparison.Ordinal))
                            {
                                // 🚨 Same shape as the diff-scope skip above: an unchanged repo copy of a
                                // SERVER-NEWER node means the mesh is ahead (a pending local edit, not
                                // yet committed back). Count it preserved so the conflict horizon stays
                                // put; skipping with 0 let the horizon advance past the edit and disarm
                                // the two-way protection for the next repo push (issue #677).
                                if (policy?.PreservesServerCopyOf(target) == true)
                                {
                                    logger?.LogDebug(
                                        "[StaticRepoImport] {Partition}: unchanged in repo, {Path} is server-newer — counted preserved.",
                                        source.Partition, path);
                                    settled.Add(new ImportItem(Preserved: 1));
                                    continue;
                                }
                                logger?.LogDebug(
                                    "[StaticRepoImport] {Partition}: unchanged, skipping {Path}", source.Partition, path);
                                settled.Add(new ImportItem());
                                continue;
                            }

                            // Two-way conflict resolution: a node changed on the SERVER since the last sync
                            // is NOT overwritten by the repo — it is preserved here and carried back to
                            // GitHub on the next commit ("newer on the server wins → GitHub"). Only reached
                            // once the repo's copy actually differs (past the incremental-skip above), i.e. a
                            // real conflict. A forced import ignores this and overwrites (deliberate discard).
                            if (policy?.PreservesServerCopyOf(target) == true)
                            {
                                logger?.LogInformation(
                                    "[StaticRepoImport] {Partition}: two-way — preserving server-newer {Path} (not overwritten).",
                                    source.Partition, path);
                                // 🚨 The activity line RIDES ALONG with the result instead of being written
                                // here. A per-item stream.Update re-serialises the whole activity node, so
                                // one write per kept/failed file is O(n²) — see the phase-level AppendLogs
                                // below and NodeTypeCompilationActivity.AppendLogs.
                                settled.Add(new ImportItem(
                                    Preserved: 1,
                                    Log: KeptLocalChangeLine(path)));
                                continue;
                            }

                            var materialized = Materialize(sourceNode);
                            if (target is not null)
                                materialized = materialized with
                                {
                                    CreatedDate = target.CreatedDate,
                                    CreatedBy = target.CreatedBy
                                };
                            // 🚨 Mesh-owned compile state is NOT carried over here any more (#748). It
                            // used to be — against `target`, which comes from the eventually-consistent
                            // `path:{p} scope:descendants` snapshot above. That snapshot is fine for the
                            // decisions it was read for (SyncBehavior, identity, prune candidates: all
                            // authored, all under the import's own lock) but NOT for the operational
                            // members, which the compile pipeline writes OUTSIDE that lock. Preserving
                            // from a lagged index is the CQRS rule's forbidden shape ("never read a
                            // single node's content from the query") and it actively regressed live
                            // state: after a framework roll, an import would stamp the pre-roll verdict
                            // back and a healthy type reverted to `Pending` with a dangling
                            // `latestReleasePath` (memex 2026-08-02). The rule now lives at the OWNER —
                            // MeshExtensions.PreserveMeshOwnedOperational, inside the upsert's merge —
                            // where the answer is authoritative and every upsert writer gets it.
                            if (seenInStage.Add(path) && IsBulkCreate(materialized, target))
                            {
                                bulk.Add(materialized);
                                continue;
                            }

                            // 🚨 THE ORDERING ESCAPE HATCH, MADE EXPLICIT (#2993). The node EXISTS and
                            // the source retypes it to something this pass cannot put in place first —
                            // a cycle member, or a type that arrives from another repo. Before #2993
                            // this landed because the update path checked nothing; now the update path
                            // refuses, so the importer has to ASK for the exemption by name. It is
                            // granted only for exactly the case that needs it (the type is
                            // unsatisfiable AND the write actually CHANGES the node's type — a
                            // re-import carrying the same already-dangling type is a round-trip the
                            // gate lets through on its own), and it is never silent: a ⚠ line names the
                            // path and the type in the import activity on every pass until the type
                            // lands, and the upsert handler logs a warning of its own.
                            //
                            // Refusing instead was rejected: a refusal counts as a per-file FAILURE,
                            // and Failed>0 holds the caller's git baseline — one cyclic pair would
                            // freeze every later commit of the repo. That is #2556's non-convergent
                            // loop, re-created.
                            var needsTypeBypass = target is not null
                                && TypeCannotLand(sourceNode)
                                && NodeTypeResolution.ChangesNodeType(sourceNode.NodeType, target.NodeType);
                            if (needsTypeBypass)
                                logger?.LogWarning(
                                    "[StaticRepoImport] {Partition}: {Path} is retyped to '{NodeType}', "
                                    + "which this pass cannot put in place first — taking the import "
                                    + "ordering escape hatch (AllowUnresolvableNodeType). See "
                                    + "Doc/Architecture/DanglingNodeTypes.",
                                    source.Partition, path, sourceNode.NodeType);
                            singles.Add((
                                materialized,
                                needsTypeBypass,
                                needsTypeBypass
                                    ? new LogMessage(
                                        $"⚠ {path}: written with NodeType '{sourceNode.NodeType}', which "
                                        + "this source does not carry ahead of it and the mesh does not "
                                        + "have. The node is STRANDED until that type lands — it will read "
                                        + "as Unavailable. Import the source that defines it, or retype "
                                        + "the node.",
                                        Microsoft.Extensions.Logging.LogLevel.Warning)
                                        .WithKey("activity.import.strandedByNodeType",
                                            ("path", path), ("nodeType", sourceNode.NodeType))
                                    : null));
                        }

                        // ——— Write. Settled outcomes first (they cost nothing), then the bulk
                        // creates, then the per-node writes — an update of a path this stage also
                        // creates therefore runs after that create, which is the last-writer-wins
                        // order a duplicate has always had.
                        //
                        // 🚨 The chunks are MERGED at BatchSize, not concatenated, and that is what
                        // keeps this a pure win. BatchSize bounds CONCURRENT HEAVY OPERATIONS, and one
                        // bulk request is internally sequential (validators .Concat(), then one
                        // WriteMany that builds each row — prerender, embedding — in order). Running
                        // the chunks one after another would therefore cut the import's concurrency
                        // from 5 to 1 and could make a large first import SLOWER than the per-node
                        // path it replaces, batching or not. Merged, the bound is unchanged — ~5 heavy
                        // operations in flight, the boot import still trickling rather than flooding —
                        // and each of those now carries 25 nodes instead of one. ———
                        return Observable.Concat(
                            settled.ToObservable(),
                            bulk.Chunk(BulkCreateBatchSize)
                                .Select(chunk => WriteBulk(hub, source.Partition, chunk, logger, tally))
                                .ToObservable()
                                .MergeBounded(BatchSize),
                            singles.Select(x => WriteOne(
                                    hub, source.Partition, x.Node, logger, tally, x.Bypass, x.Log))
                                .ToObservable()
                                // The barrier is BETWEEN stages (Observable.Concat above); inside one it is
                                // the same BatchSize fan-out the import always used.
                                .MergeBounded(BatchSize));
                    }))
                    // WrittenPaths ride along with the counts: only a node that really landed can
                    // leave a NodeType's assembly stale, so the recompile derivation downstream
                    // (GitHubSyncService → ReleaseAffectedNodeTypes) keys off exactly this list.
                    // Collected in ONE materialization pass (not per-element immutable Adds), so a
                    // large first import stays linear.
                    // The per-file activity LINES ride along the same way, for the same reason plus a
                    // sharper one: written one at a time they cost O(n²) (every stream.Update
                    // re-serialises the whole activity node), so the phase writes them together below.
                    .ToList()
                    .Select(results => (
                        Imported: results.Sum(x => x.Imported),
                        Failed: results.Sum(x => x.Failed),
                        FailedDeterministic: results.Sum(x => x.FailedDeterministic),
                        Preserved: results.Sum(x => x.Preserved),
                        Claimed: results.Sum(x => x.Claimed),
                        // The paths a claim blocks from EVER being created — the durable, actionable
                        // half of the claimed tally (#2211).
                        Blocked: results
                            .Where(x => x.Blocked is not null)
                            .Select(x => x.Blocked!)
                            .ToImmutableList(),
                        // 🚨 #4459/#4456 — the failures NAMED, collected in the same single
                        // materialization pass as every other path list. A bare count is what let one
                        // refused node sit unnoticed until five NodeTypes parked on it.
                        Failures: results
                            .Where(x => x.Failure is not null)
                            .Select(x => x.Failure!)
                            .ToImmutableList(),
                        Written: results
                            .Where(x => x.Written is not null)
                            .Select(x => x.Written!)
                            .ToImmutableList(),
                        Logs: results
                            .Where(x => x.Log is not null)
                            .Select(x => x.Log!)
                            .ToArray()));

                return upserted.SelectMany(count =>
                {
                    // 🚨 PHASE LOG, not per item. Every per-file line the upsert phase produced (the
                    // "↩ Kept local change" conflicts and the "⚠ Failed to import" diagnostics) lands
                    // in ONE stream.Update. Written per item this was the portal's biggest CPU burner:
                    // an Update re-serialises the WHOLE activity node to diff it, so n appends cost
                    // O(n²) — 5,239 writes over a 141 kB node = 719 MB serialised on ONE memex-cloud
                    // import, and 51% CFS throttling on the pod. Batching makes it O(n). The accepted
                    // cost is coarser live progress: you see the phase, not each file.
                    NodeTypeCompilationActivity.AppendLogs(hub, activityPath, count.Logs, logger!);

                    // Prune per the partition's PartitionSyncMode. In every mode the guards hold: a
                    // pruned node is absent from the source AND still Include AND not governance
                    // (_Policy/_Access/_Activity) AND not under a claimed subtree. The MODE narrows the
                    // candidate set: FullReplace prunes every such extra (mirror the partition to the
                    // repo); Additive prunes ONLY nodes the source PREVIOUSLY owned (the prior manifest's
                    // keys) so user-added nodes survive; UpsertOnly prunes nothing. See ComputePrunableNodes.
                    // 🚨 …and BEFORE all of that: source.ListingIsComplete. When the source could not
                    // enumerate itself in full (a TRUNCATED GitHub tree — HTTP 200, partial body), the
                    // prune's premise is gone and nothing is removed at all (issue #3589).
                    var sourceListingIsComplete = source.ListingIsComplete;
                    // …and the other half: the partition's own list. With a gap in it nobody knows what
                    // lies below a candidate, and its delete would take that along (MeshWeaver#10356).
                    var partitionListGap = snapshot.listGap;
                    // 🚨 #7611: a node the source's own DECLARED rules now exclude (a GitSync Ignore
                    // pattern added after it was imported) is no longer spared as never-mirrored. The
                    // provenance guard inside ComputePrunableNodes still has to pass, so only a node
                    // the prior manifest records this source putting here can leave; a node the mesh
                    // minted under the same pattern (the #1326 Release/ case) never was, and stays.
                    // Holds and never-mirrored slots are not "retired" (IsRetiredFromMirror) and
                    // stay spared exactly as before. So does a path whose manifest entry is a REFUSAL
                    // (review on #7641): it records a refused write, not that the source put the node
                    // here — see SparedAsNeverMirrored.
                    var toPrune = ComputePrunableNodes(
                        existing.Values, nodes.Select(n => n.Path), manifest.Keys, excludedRoots, syncMode,
                        SparedAsNeverMirrored(source, manifest),
                        sourceListingIsComplete && partitionListGap is null);
                    // 🚨 The retired-ancestor guard (WithoutRetiredAncestorsOfSurvivors) runs AFTER
                    // the conflict policy below, never before it (review on #7641): a retired node the
                    // guard keeps because of a surviving child must still reach the policy, or a
                    // server edit of that node is never counted Preserved and the baseline advances
                    // past it — deleting it on a later import once the child is gone.

                    // Never prune a node CREATED/changed on the server since the last sync when the
                    // policy protects it (two-way, OR prune-only protection for bidirectional spaces —
                    // issue #604). It isn't in the repo yet, but it's a local addition to be committed
                    // back — not a stale extra to remove. A forced import prunes it (the repo state wins).
                    // 🚨 A node KEPT here counts as PRESERVED exactly like a kept upsert conflict — it is
                    // the same statement: "this local change is not in the repo yet, so the mesh is AHEAD".
                    // Reporting 0 here let GitHubSyncService.ReimportAtCommit advance the sync baseline
                    // (LastSyncedAt) past the node it had just protected, so on the NEXT import the node was
                    // no longer "newer on the server" and got PRUNED — the server addition silently deleted
                    // one cycle later, which is precisely what that baseline guard exists to prevent.
                    // Deterministic repro: TwoWaySyncTest.TwoWay_ServerAddition_SurvivesEveryLaterRepoPush.
                    // THE BOUND (policy declared-not-derived): one prune that would take more than a
                    // small fraction of the partition is a misjudgement (a hidden contributor, a
                    // half-read source), never a sync. Refuse the WHOLE prune, loudly, keep everything.
                    var pruneBound = ConfiguredMaxPruneFraction(hub);
                    var pruneBoundRefused = ExceedsPruneBound(toPrune.Count, existing.Count, pruneBound);
                    if (pruneBoundRefused)
                    {
                        logger?.LogError(
                            "[StaticRepoImport] {Partition}: prune REFUSED - it would delete {Candidates} of {Total} "
                            + "node(s) (> {Fraction:P0}); nothing was removed. Verify the source is complete and its "
                            + "module landed, then raise {Key} deliberately if the removal is intended.",
                            source.Partition, toPrune.Count, existing.Count, pruneBound, MaxPruneFractionConfigKey);
                        toPrune = Array.Empty<MeshNode>();
                    }
                    var keptFromPrune = Array.Empty<MeshNode>();
                    if (policy is not null)
                    {
                        keptFromPrune = toPrune.Where(policy.PreservesFromPruneOf).ToArray();
                        if (keptFromPrune.Length > 0)
                            toPrune = toPrune.Where(n => !policy.PreservesFromPruneOf(n)).ToArray();
                        foreach (var kept in keptFromPrune)
                            logger?.LogInformation(
                                "[StaticRepoImport] {Partition}: keeping server-added {Path} (not pruned).",
                                source.Partition, kept.Path);
                    }

                    // 🚨 …and a RETIRED node is never deleted over a node that stays (review on
                    // #7641). DeleteNode is recursive, so retiring `Sp/Other` would take a
                    // mesh-minted `Sp/Other/Local` (or a Release record) with it — the very #1326
                    // loss the provenance guard exists to prevent. Such a node is kept until its
                    // subtree holds nothing that stays. The survivors include the nodes THIS import
                    // writes (`existing` is the snapshot read before the upserts) and the nodes the
                    // policy just kept (they are no longer in toPrune). Deterministic repros:
                    // AnIgnorePatternRetiresWhatTheSyncImportedTest.RetiringAnImportedParent_NeverDeletesAPolicyProtectedChildEdit
                    // and …RetiringAnEditedParent_CountsItsServerEditAsPreserved.
                    // 🚨 #8960 — a NodeType definition the POLICY kept (a server edit) keeps its own
                    // Source/ and Test/ too. The ancestor guard below only sees retired nodes that are
                    // still candidates, so an edited definition (no longer a candidate) never reaches
                    // it, and its unchanged sources were deleted while it stayed — a type with nothing
                    // to compile against. Preserved accounting is unchanged: only the definition was
                    // protected, its sources merely ride along.
                    toPrune = WithoutSourcesOfKeptNodeTypes(toPrune, keptFromPrune);
                    toPrune = WithoutRetiredAncestorsOfSurvivors(
                        toPrune, existing.Values.Concat(nodes), source.IsRetiredFromMirror);

                    // Collect the actually-pruned PATHS (not just a count): a pruned Source/Test
                    // node affects its owning NodeType exactly like a written one, so the recompile
                    // derivation downstream needs to see it. A failed prune contributes nothing.
                    // 🚨 EVERY successful prune names its path — server log AND activity log (issue
                    // #604): a prune is a destructive act on user data, and an aggregate count alone
                    // made a deleted node indistinguishable from a bug ("my page vanished and nothing
                    // says why"). The activity log is the diagnosis surface, so the deletion must be
                    // as auditable as the "⚠ Failed to import …" lines already are. It is named ONCE
                    // PER PHASE, not once per node: the pruned paths are collected here and appended
                    // in a single Update below (a per-node append is O(n²) — see the upsert phase).
                    // 🚨 A PRUNED NODETYPE TAKES ITS INSTANCES' RENDERER WITH IT — SO A NODETYPE WITH
                    // INSTANCES IS NOT PRUNED (#2993 hole B; refused, not merely reported, since
                    // 2026-09-08). ComputePrunableNodes has five guards and none of them is
                    // type-aware: a NodeType definition is pruned exactly like a Markdown node, and
                    // the instances that name it are left with no per-node hub — they do not error,
                    // they read as Unavailable and render empty. Until today the probe only REPORTED
                    // that and the delete went ahead; on memex.systemorph.com at 20:29Z the report
                    // named the one instance of Crm/Mail, the type was pruned in the same breath, a
                    // client's record went dark and the bake gate refused every rollout on the
                    // "regression". The retirement was deliberate upstream (Crm ef12089 retypes the
                    // record on the portal BEFORE the deploy) — it was the two-day-stale sync that
                    // delivered it before the retype had happened here. So: a type with instances is
                    // HELD (kept, with its own Source/Test subtree; stamped PendingRetirement; named
                    // on the activity; counted Preserved so the run is not Converged), and the next
                    // sync completes the retirement by itself once the instances are gone. Probed
                    // BEFORE the deletes, as System and mesh-wide, one query per NodeType candidate —
                    // nothing at all for the overwhelming majority of imports. A probe that cannot
                    // answer holds too: the deletion is irreversible, the read is not.
                    return NodeTypeInstanceProbe.Probe(hub, toPrune, logger).SelectMany(heldTypes =>
                    {
                        var heldPaths = heldTypes.Select(h => h.NodeTypePath).ToImmutableList();
                        // Read from the nodes as they were BEFORE Hold stamps them below. A snapshot that
                        // trails the last import's stamp reads as "new", which keeps one log too many.
                        var heldAgainPaths = NodeTypeInstanceProbe.AlreadyHeldBy(
                            toPrune, heldPaths, $"{source.Partition} import", hub.JsonSerializerOptions, logger);
                        // …and once more over the HELD types: a held NodeType (and its subtree) stays,
                        // so a retired ancestor of it must stay too (review on #7641).
                        var toPruneAfterHold = WithoutRetiredAncestorsOfSurvivors(
                            NodeTypeInstanceProbe.WithoutHeld(toPrune, heldPaths),
                            existing.Values.Concat(nodes), source.IsRetiredFromMirror);
                        // Says it on the process log at Warning AND yields the keyed activity line.
                        var heldReport = NodeTypeInstanceProbe.Report(heldTypes, logger);
                        var stamped = NodeTypeInstanceProbe.Hold(
                            hub, heldTypes, $"{source.Partition} import {fingerprint}", logger);

                        // Collect the actually-pruned PATHS (not just a count): a pruned Source/Test
                        // node affects its owning NodeType exactly like a written one, so the recompile
                        // derivation downstream needs to see it. A failed prune contributes nothing.
                        // 🚨 EVERY successful prune names its path — server log AND activity log (issue
                        // #604): a prune is a destructive act on user data, and an aggregate count alone
                        // made a deleted node indistinguishable from a bug ("my page vanished and nothing
                        // says why"). The activity log is the diagnosis surface, so the deletion must be
                        // as auditable as the "⚠ Failed to import …" lines already are. It is named ONCE
                        // PER PHASE, not once per node: the pruned paths are collected here and appended
                        // in a single Update below (a per-node append is O(n²) — see the upsert phase).
                        var pruned = toPruneAfterHold.Count == 0
                            ? Observable.Return(ImmutableList<string>.Empty)
                            : toPruneAfterHold
                                .Select(t => AsSystem(hub, () => meshService.DeleteNode(t.Path))
                                    .Select(_ =>
                                    {
                                        logger?.LogInformation(
                                            "[StaticRepoImport] {Partition}: pruned {Path} (absent from the source).",
                                            source.Partition, t.Path);
                                        return (string?)t.Path;
                                    })
                                    .Catch<string?, Exception>(ex =>
                                    {
                                        logger?.LogWarning(ex,
                                            "[StaticRepoImport] {Partition}: prune of {Path} failed (continuing).",
                                            source.Partition, t.Path);
                                        return Observable.Return<string?>(null);
                                    }))
                                .ToObservable()
                                .MergeBounded(BatchSize)
                                .Where(p => p is not null)
                                .Select(p => p!)
                                .ToList()
                                .Select(list => list.ToImmutableList());

                    return stamped.SelectMany(_ => pruned).SelectMany(prunedPaths =>
                    {

                        // 🚨 THE REFUSAL IS SAID OUT LOUD, and it names WHICH read came back
                        // indeterminate (issue #3589). "Pruned N" is only ever emitted for N > 0, so
                        // silence from this phase has always been unfalsifiable — it cannot tell
                        // "prune ran and found nothing" from "prune never reached" from "prune found
                        // the wrong set". A partition whose bundle is refused forever because three
                        // retired Source nodes survived is exactly the state this sentence makes
                        // legible. It is NOT a generic "prune skipped": UpsertOnly and an empty
                        // candidate set stay silent, because they are not failures.
                        var pruneRefusal = pruneBoundRefused
                            ? new[]
                            {
                                new LogMessage(
                                    $"⛔ Pruned nothing in {source.Partition}: the prune would delete more than "
                                    + "the allowed share of the partition at once, which is a misjudgement, not a sync.",
                                    Microsoft.Extensions.Logging.LogLevel.Error)
                                    .WithKey("activity.import.pruneRefusedBound",
                                        ("partition", source.Partition)),
                            }
                            : partitionListGap is not null
                            ? new[]
                            {
                                new LogMessage(
                                    $"⛔ Pruned nothing in {source.Partition}: the list of its nodes is incomplete "
                                    + $"({partitionListGap}), so nobody knows what a deletion would take along. "
                                    + "Creates and updates were made; the next import tries the deletions again.",
                                    Microsoft.Extensions.Logging.LogLevel.Warning)
                                    .WithKey("activity.import.pruneRefusedPartitionList",
                                        ("partition", source.Partition), ("reason", partitionListGap)),
                            }
                            : sourceListingIsComplete
                            ? Array.Empty<LogMessage>()
                            : new[]
                            {
                                new LogMessage(
                                    $"⛔ Pruned nothing in {source.Partition}: the SOURCE listing came back "
                                    + "INCOMPLETE (the repository tree was truncated), so a node missing from it "
                                    + "is an unread file, not a deleted one. Everything that was read has been "
                                    + "imported; nothing was removed.",
                                    Microsoft.Extensions.Logging.LogLevel.Warning)
                                    .WithKey("activity.import.pruneRefusedIncompleteListing",
                                        ("partition", source.Partition)),
                            };
                        if (partitionListGap is not null)
                            logger?.LogWarning(
                                "[StaticRepoImport] {Partition}: prune REFUSED — the list of the partition's nodes is "
                                + "incomplete ({Gap}). Nothing was deleted; the next import tries again.",
                                source.Partition, partitionListGap);
                        if (!sourceListingIsComplete)
                            logger?.LogWarning(
                                "[StaticRepoImport] {Partition}: prune REFUSED — the source listing is "
                                + "incomplete (truncated repository tree), so absence from it is not evidence "
                                + "of a deletion. {Candidates} existing node(s) were left untouched.",
                                source.Partition, existing.Values.Count);

                        // 🚨 PHASE LOG #2 — the prune phase's whole audit trail (every kept server
                        // addition + every pruned path) in ONE Update, same O(n) reason as above.
                        NodeTypeCompilationActivity.AppendLogs(hub, activityPath,
                            pruneRefusal
                                .Concat(keptFromPrune.Select(kept => new LogMessage(
                                    $"↩ Kept {kept.Path} (added on the server — commit to sync it back).",
                                    Microsoft.Extensions.Logging.LogLevel.Information)
                                    .WithKey("activity.import.keptServerAddition", ("path", kept.Path))))
                                .Concat(prunedPaths.Select(p => new LogMessage(
                                    $"🗑 Pruned {p} (absent from the repo).",
                                    Microsoft.Extensions.Logging.LogLevel.Information)
                                    .WithKey("activity.import.pruned", ("path", p))))
                                .Concat(heldReport is null
                                    ? Array.Empty<LogMessage>()
                                    : [heldReport])
                                .ToArray(),
                            logger!);

                        // Sync content-collection files (the assets behind @@content/<file> embeds)
                        // collection→collection into each owning node — AFTER the node upsert.
                        return SyncContentImports(hub, source, logger).SelectMany(embedContent =>
                        // Mirror inline (byte-carrying) content into each owning node's content
                        // collection — the git-committed {Space}/content/** binaries a GitSync import
                        // supplies. Binary-safe + mirroring (writes what the repo has, prunes what the
                        // SOURCE dropped) so committed course videos/posters land and stop getting wiped,
                        // while user uploads the source never tracked are preserved (issue #435).
                        SyncInlineContent(hub, source, previousContent, logger).SelectMany(inlineContent =>
                        {
                        var content = embedContent.Add(inlineContent);
                        var contentCount = content.Written;
                        // 🚨 #3101 — the owning nodes whose content sync did NOT succeed, each with
                        // the REASON. Folded into the terminal status below so a refused Space cannot
                        // stamp Succeeded, AND written as a per-node ledger so the person who
                        // committed the assets can see it on their own Space rather than having to
                        // read the partition's import bookkeeping.
                        var refusedContent = content.Refused;
                        // 🚨 #6628 — what the manifest may claim is what LANDED: every node write the
                        // owner acknowledged, plus the root when EnsureRoot's write was acknowledged.
                        // Not the git diff, not "the whole source because the run was unscoped" — a
                        // full run used to claim every source path that did not FAIL, including the
                        // ones it preserved, skipped as claimed, or never wrote at all, and the next
                        // pass then skipped them for good.
                        var landed = snapshot.root == RootOutcome.Written && !string.IsNullOrEmpty(root.Path)
                            ? count.Written.Add(root.Path)
                            : count.Written;
                        // Persist the per-node manifest LAST (after upserts + prune) so the NEXT import's
                        // diff sees exactly what's now in the partition. One write; survives prune (_Activity).
                        return WriteContentSyncLedgers(hub, source.Partition, content, logger)
                            .SelectMany(_ => WriteManifest(hub, source.Partition, nodes.Append(root).ToArray(), manifest,
                            prunedPaths, count.Failures, landed, hub.JsonSerializerOptions, logger)).Select(_ =>
                        {
                            // 🚨 Terminal status reflects per-file outcomes: ANY failed upsert →
                            // Warning (the ⚠ lines above pinpoint which files), all-clear →
                            // Succeeded. Written via Complete so the status + summary land in ONE
                            // atomic Update — a reader observing the terminal status always sees the
                            // full diagnostic log (no torn "Succeeded but the ⚠ lines didn't land yet").
                            var failed = count.Failed;
                            // 🚨 A CLAIM THAT BLOCKS A CREATE IS DRIFT THE IMPORT CANNOT CLOSE, AND IT
                            // MUST NOT BE RECORDED AS SUCCESS. A claimed node that EXISTS is the normal,
                            // deliberate steady state (the admin owns it) and stays Succeeded. A claimed
                            // path the mesh has NO node at is different in kind: the source declares it,
                            // the claim refuses its creation, and no boot can ever change that — issue
                            // #2211, where 12 configured models sat behind a subtree claim while the
                            // import wrote "Imported: 0 node(s)" and stamped Succeeded. Succeeded at this
                            // fingerprint IS the durable short-circuit, so recording it there froze the
                            // divergence permanently and invisibly.
                            //
                            // The one carve-out is a partition the operator DECOUPLED wholesale
                            // ("sync: none" on the partition root — PartitionSyncAdminLayoutArea): every
                            // skip there is exactly what was asked for, so it is stated, not escalated.
                            var partitionDecoupled = snapshot.claimedRoots.Any(r =>
                                string.Equals(r, source.Partition, StringComparison.OrdinalIgnoreCase));
                            var blockedCreates = partitionDecoupled
                                ? ImmutableList<string>.Empty
                                : count.Blocked;
                            // Stranding joins failures and blocked creates on the Warning side: the
                            // import DID what it was asked, and it also destroyed the renderer for
                            // live content. A green terminal status on that is the "my page went
                            // blank and nothing says why" shape, one level up. It is self-clearing —
                            // the pruned type is gone from `existing` next pass, so it can never be a
                            // prune candidate again and the very next import stamps Succeeded.
                            // 🚨 #3101 joins the Warning side for the SAME reason as a blocked create,
                            // argued above: the source declares the assets, the transport refuses them,
                            // and no boot can change that. Succeeded at this fingerprint IS the durable
                            // short-circuit, so stamping it froze a Space's assets out of the mesh
                            // permanently and invisibly — the content-layer twin of #2211.
                            var status = failed > 0 || blockedCreates.Count > 0 || heldTypes.Count > 0
                                             || refusedContent.Count > 0
                                ? ActivityStatus.Warning
                                : ActivityStatus.Succeeded;
                            // Preserved local state: kept-not-overwritten (upsert conflicts) PLUS
                            // kept-not-pruned (server additions) PLUS held NodeTypes (pending
                            // retirement). All three leave the mesh ahead of the repo, and a run that
                            // leaves the mesh ahead is not Converged — the marker must not licence the
                            // next trigger to skip the instance question the hold depends on.
                            var preserved = count.Preserved + keptFromPrune.Length + heldTypes.Count
                                + (snapshot.root == RootOutcome.Kept ? 1 : 0);
                            var preservedNote = preserved > 0 ? $", kept {preserved} local change(s)" : "";
                            // The claimed-skip count is stated whenever it is non-zero — "nothing seeded"
                            // must be greppable rather than silent, whatever the terminal status.
                            var claimedNote = count.Claimed > 0
                                ? $", skipped {count.Claimed} claimed node(s)"
                                : "";
                            // NAMED, not counted — "0 imported" alone gave an operator nothing to act
                            // on. Bounded so a pathological source cannot write an unbounded log line.
                            var blockedNote = blockedCreates.Count > 0
                                ? $" 🚫 {blockedCreates.Count} node(s) the source declares CANNOT BE CREATED — "
                                  + "either a claim (SyncBehavior other than Include, on the node or an "
                                  + "ancestor) refuses them, or their NodeType is carried by no source and "
                                  + "is absent from the mesh (the 🚫 lines above say which): "
                                  + string.Join(", ", blockedCreates.Take(BlockedPathsNamed))
                                  + (blockedCreates.Count > BlockedPathsNamed
                                      ? $", … (+{blockedCreates.Count - BlockedPathsNamed} more)"
                                      : "")
                                  + ". Un-claim them, import the source that defines the missing NodeType, "
                                  + "or drop them from the source."
                                : "";
                            // NAMED, not counted — "synced 0 content file(s)" is exactly what a Space
                            // with no content says, which is the ambiguity #3101 is about.
                            // 🚨 #3101 — the REASON rides with the path. "most often a delivery over
                            // the transport's size budget" was a GUESS standing in for a fact the
                            // response had already handed us and both call sites discarded. Three
                            // very different problems — an asset tree the transport cannot carry, a
                            // content collection that is not configured, a path escaping the root —
                            // read identically without it, and only one of them is about size.
                            // 🚨 #4459/#4456 — NAMED, not counted. Every other thing an import can
                            // leave behind names its paths; a failure was the one reported as a bare
                            // number, and "ImportedWithContentErrors (41 node(s))" is what an operator
                            // was given while a NodeType parked on the one file that did not land.
                            // Bounded exactly like blockedNote/refusedNote so a pathological source
                            // cannot write an unbounded log line.
                            var failedNote = count.Failures.Count > 0
                                ? $" ⚠ {count.Failures.Count} node(s) did NOT land — the mesh does NOT hold "
                                  + "this content, so anything referencing them will not compile: "
                                  + string.Join("; ", count.Failures.Take(BlockedPathsNamed)
                                      .Select(f => $"{f.NodePath} ({f.Reason})"))
                                  + (count.Failures.Count > BlockedPathsNamed
                                      ? $", … (+{count.Failures.Count - BlockedPathsNamed} more)"
                                      : "")
                                  + "."
                                : "";
                            var refusedNote = refusedContent.Count > 0
                                ? $" 📦 {refusedContent.Count} node(s) whose CONTENT SYNC WAS REFUSED — their "
                                  + "assets are NOT in the mesh: "
                                  + string.Join("; ", refusedContent.Take(BlockedPathsNamed)
                                      .Select(r => $"{r.NodePath} ({r.Reason})"))
                                  + (refusedContent.Count > BlockedPathsNamed
                                      ? $", … (+{refusedContent.Count - BlockedPathsNamed} more)"
                                      : "")
                                  + ". Recorded as Warning so the next boot re-attempts instead of "
                                  + "short-circuiting on a green marker, and stamped on each node's "
                                  + "own _Activity/content-sync ledger."
                                : "";
                            // The summary NAMES the pruned nodes (issue #604) — the count alone left
                            // a destructive import unauditable ("pruned 7" — which seven? unknown).
                            // 🚨 …and "pruned 0" alone cannot say WHY it is zero (issue #3589). The
                            // summary is the one line that is always written, so the refusal is
                            // stated HERE too rather than only in the phase log — a reader who sees
                            // "pruned 0" on a partition that plainly still holds retired files needs
                            // to be told the prune was refused, not that it looked and found nothing.
                            var prunedNote = prunedPaths.Count > 0
                                ? $"pruned {prunedPaths.Count} ({string.Join(", ", prunedPaths)})"
                                : partitionListGap is not null
                                    ? $"pruned 0 (REFUSED — the list of the partition's nodes was incomplete: {partitionListGap})"
                                : sourceListingIsComplete
                                    ? "pruned 0"
                                    : "pruned 0 (REFUSED — the source listing was incomplete)";
                            // The hold rides on the terminal summary too, not only on the ⏸ line
                            // above: the summary is what a reader sees first, and "pruned 0" reads as
                            // routine housekeeping unless it says what the prune refused and why.
                            var heldNote = heldReport is null ? "" : " " + heldReport.Message;
                            var summary = failed > 0
                                ? $"Imported {count.Imported} node(s), {failed} FAILED{preservedNote}{claimedNote}, {prunedNote}, synced {contentCount} content file(s).{failedNote}{blockedNote}{refusedNote}{heldNote}"
                                : $"Imported {count.Imported} node(s){preservedNote}{claimedNote}, {prunedNote}, synced {contentCount} content file(s).{blockedNote}{refusedNote}{heldNote}";
                            NodeTypeCompilationActivity.Complete(hub, activityPath, status,
                                new[]
                                {
                                    new LogMessage(summary,
                                        status is ActivityStatus.Warning
                                            ? Microsoft.Extensions.Logging.LogLevel.Warning
                                            : Microsoft.Extensions.Logging.LogLevel.Information)
                                },
                                logger!);
                            if (blockedCreates.Count > 0)
                                logger?.LogWarning(
                                    "[StaticRepoImport] {Partition}: {Blocked} node(s) the source declares can never be "
                                    + "created by this pass — a claim (SyncBehavior != Include on the node or an "
                                    + "ancestor) refuses them, or their NodeType is carried by no source and is absent "
                                    + "from the mesh: {Paths}. Recorded as Warning at {Fingerprint} so the next boot "
                                    + "re-attempts instead of short-circuiting on a green marker.",
                                    source.Partition, blockedCreates.Count,
                                    string.Join(", ", blockedCreates.Take(BlockedPathsNamed)), fingerprint);
                            else if (count.Claimed > 0)
                                logger?.LogInformation(
                                    "[StaticRepoImport] {Partition}: {Claimed} node(s) skipped as claimed (all present).",
                                    source.Partition, count.Claimed);
                            logger?.LogInformation(
                                "[StaticRepoImport] {Partition}: imported {Count} in {WriteRequests} write request(s), "
                                + "failed {Failed}, claimed {Claimed}, pruned {Pruned}, content {Content} at {Fingerprint}.",
                                source.Partition, count.Imported, tally.Requests, failed, count.Claimed,
                                prunedPaths.Count, contentCount, fingerprint);
                            // 🚨 #3101 — THE OUTCOME, not just the attempt's status. The attempt
                            // activity is the human-readable log; the OUTCOME is what StampLock turns
                            // into the marker, and the marker is the durable short-circuit. Colouring
                            // only the attempt would have left the lock stamped Succeeded and the Space
                            // skipped for ever — the fix would have looked right and changed nothing.
                            return new StaticRepoImportResult(source.Partition, fingerprint,
                                // 🚨 #3146 — a pass whose EVERY failure was a content verdict is a
                                // verdict about this fingerprint, not about this moment. It gets its
                                // own outcome so the marker can record "re-running these same bytes
                                // cannot help" — the one thing that stops the forever-loop. A single
                                // retryable failure among them keeps the ordinary Warning, because
                                // then a later pass genuinely might do better.
                                failed > 0 && count.FailedDeterministic == failed
                                    ? StaticRepoImportResult.ContentErrorsOutcome
                                : failed > 0 ? "ImportedWithErrors"
                                    : blockedCreates.Count > 0 ? "ImportedWithBlockedCreates"
                                    : refusedContent.Count > 0 ? "ImportedWithRefusedContent" : "Imported",
                                count.Imported, preserved)
                            {
                                WrittenPaths = count.Written,
                                PrunedPaths = prunedPaths,
                                HeldNodeTypePaths = heldPaths,
                                HeldAgainNodeTypePaths = heldAgainPaths,
                                ContentFilesChanged = content.Changed,
                                // 🚨 Carried to the CALLER, not just to the activity's ⚠ lines: the
                                // last-sync guard has to know a node did not land, or it advances
                                // the baseline past it and the miss is permanent (#2229 item C).
                                Failed = failed,
                                // 🚨 #4459/#4456 — and the PATHS with it, for the same reason
                                // RefusedContent carries its reasons: a caller (the GitSync activity,
                                // a webhook, a test) that has to read the attempt node to learn WHICH
                                // node is missing will not learn it at all.
                                FailedPaths = count.Failures,
                                BlockedCreatePaths = blockedCreates,
                                WriteRequests = tally.Requests,
                                // 🚨 #3101 — carried to the CALLER with the reason, not just to the
                                // activity's text. A caller (a webhook, a sync command, a test) that
                                // has to string-match a log line to learn that a Space's assets are
                                // stale is one re-wording away from not learning it at all.
                                RefusedContent = refusedContent,
                                // 🚨 #3589 — carried so the MARKER can record it. "pruned 0" cannot
                                // separate "looked and found nothing" from "could not look", and the
                                // second is not convergence: a run that could not ask the prune's
                                // question must not licence the next one to skip asking it too.
                                PruneRefused = !sourceListingIsComplete || partitionListGap is not null,
                                PartitionListGap = partitionListGap,
                            };
                        });
                        }));
                    });
                    });
                });
                });
            })
            .Catch<StaticRepoImportResult, Exception>(ex =>
            {
                // 🚨 issue #919 — `activityPath` here is the RUN's per-attempt node (minted fresh by
                // Reimport and created before Run is entered), never the deterministic lock: a run's
                // diagnostics belong on the attempt it came from. Reimport maps the "Failed" outcome
                // below onto the lock's terminal verdict.
                NodeTypeCompilationActivity.MarkFailed(hub, activityPath, ex.Message, logger!);
                logger?.LogWarning(ex, "[StaticRepoImport] {Partition} import failed.", source.Partition);
                NotifyStartupFailure(hub, source.Partition, activityPath, ex.Message, logger);
                return Observable.Return(new StaticRepoImportResult(source.Partition, fingerprint, "Failed"));
            });
    }

    /// <summary>
    /// The partition root node the importer materializes (<c>namespace="", id={Partition}</c>). Uses
    /// the source's <see cref="IStaticRepoSource.PartitionRoot"/> customization when provided,
    /// otherwise synthesizes a generic <c>Space</c> root with a default welcome — so creating a
    /// proper Space is a STANDARD part of every import, never per-source opt-in.
    /// </summary>
    private static MeshNode ResolveRoot(IStaticRepoSource source) =>
        source.PartitionRoot ?? new MeshNode(source.Partition)
        {
            Name = source.Partition,
            NodeType = SpaceNodeTypeName,
            State = MeshNodeState.Active,
            Content = new MarkdownContent
            {
                Content = $"""
                    # {source.Partition}

                    Welcome. Explore the contents from the menu above, or use the chat input below to
                    ask a question or start a new thread.
                    """
            }
        };

    /// <summary>The <c>Space</c> node type — referenced by name to avoid a portal-assembly dependency.</summary>
    private const string SpaceNodeTypeName = "Space";

    /// <summary>The <c>Markdown</c> node type — referenced by name; used for the source-owned-catalog
    /// bookkeeping markers, which are NESTED nodes and so must NOT be a partition-owning type.</summary>
    private const string MarkdownNodeTypeName = "Markdown";

    /// <summary>
    /// Provisions each partition's storage (PG schema + satellite tables) via the standard
    /// <see cref="IPartitionStorageProvider.EnsurePartitionProvisioned"/> (reactive, pooled,
    /// promise-cached, lowercases the schema). Providers that don't own a partition no-op. Idempotent
    /// — safe to call for the same partition more than once across the import.
    /// </summary>
    private static IObservable<System.Reactive.Unit> ProvisionPartitions(
        IMessageHub hub, IEnumerable<string> partitions)
    {
        var providers = hub.ServiceProvider.GetServices<IPartitionStorageProvider>().ToArray();
        var leaves = partitions
            .Where(p => !string.IsNullOrEmpty(p))
            .SelectMany(p => providers.Select(pr => pr.EnsurePartitionProvisioned(p)))
            .ToArray();
        return leaves.Length == 0
            ? Observable.Return(System.Reactive.Unit.Default)
            : InlineRxOperators.MergeInline(leaves).ToList().Select(_ => System.Reactive.Unit.Default);
    }

    /// <summary>
    /// Authoritatively read each partition ROOT and return the paths claimed with
    /// <see cref="SyncBehavior.ExcludeThisAndChildren"/> ("sync: none"). Uses the authoritative
    /// single-node read (<c>GetMeshNodeStream</c>), NOT <c>meshService.Query</c>: the
    /// eventually-consistent query LAGS a just-set claim, so a freshly decoupled partition would be
    /// silently re-synced on the next import (the prod Provider key clobber, 2026-06-25). EnsureRoot
    /// has already ensured each root exists, so each read resolves promptly.
    /// </summary>
    private static IObservable<string[]> ReadClaimedRoots(IMessageHub hub, string[] partitions)
    {
        if (partitions.Length == 0)
            return Observable.Return(Array.Empty<string>());
        var workspace = hub.GetWorkspace();
        return Observable.Zip(partitions.Select(p =>
                workspace.GetMeshNodeStream(p)
                    .Where(n => n is not null)
                    .Take(1)
                    .Timeout(TimeSpan.FromSeconds(10))
                    .Catch((Exception _) => Observable.Return<MeshNode?>(null))))
            .Select(roots => roots
                .Where(r => r is { SyncBehavior: SyncBehavior.ExcludeThisAndChildren })
                .Select(r => r!.Path)
                .ToArray());
    }

    /// <summary>
    /// Ensures the partition root exists as a proper <c>Space</c>. Read by EXACT path (not
    /// <c>scope:descendants</c>, which emits <c>LIKE 'P/%'</c> and never matches the
    /// <c>namespace=""</c> root). Absent → create through the canonical pipeline (a <c>Space</c>
    /// create triggers eager schema provisioning + the partition-definition/routing prime + the
    /// admin grant); present → overwrite to refresh the welcome, preserving owner identity. The
    /// create degrades to an overwrite on a concurrent-replica "already exists" so the import never
    /// faults on the lock race. With <paramref name="refreshExisting"/> <c>false</c> (the
    /// unchanged-fingerprint boot skip path) an existing root is left entirely untouched — the
    /// fingerprint covers the root, so a matching fingerprint means its content is current and the
    /// refresh write (which activates the root hub and can queue 30s behind a boot storm) is pure
    /// waste; only an ABSENT root is then (re)created. A root <paramref name="policy"/> preserves
    /// stays as it is.
    /// </summary>
    private static IObservable<RootOutcome> EnsureRoot(
        IMessageHub hub, IStaticRepoSource source, MeshNode root,
        string? activityPath, ILogger? logger, ImportConflictPolicy? policy, bool refreshExisting = true)
    {
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        // 🚨 Honour an admin's "stop sync" claim on the partition ROOT. If the EXISTING root carries a
        // non-Include SyncBehavior (ExcludeThisAndChildren = "sync: none" for the whole partition),
        // leave it ENTIRELY untouched: re-materialising it from the static source would reset its
        // SyncBehavior back to Include and silently re-enable sync — clobbering the admin's decouple,
        // and (via excludedRoots in Run) re-opening overwrite of every child. The root's schema /
        // routing / admin grant already exist (it is not absent), so skipping the upsert is safe.
        // Mirrors the per-node IsClaimed skip in Run; this is what makes setting a partition root to
        // ExcludeThisAndChildren a DURABLE, partition-wide decouple ("sync: none").
        return meshService.Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{source.Partition}"))
            .Take(1)
            .SelectMany(change =>
            {
                var existing = change.Items.FirstOrDefault(n =>
                    string.Equals(n.Path, source.Partition, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    NodeTypeCompilationActivity.AppendLogs(hub, activityPath,
                        [EnsuringRootLine(source.Partition)], logger!);
                    // Absent → create through the canonical verb — creating a Space triggers eager
                    // schema provisioning + the partition-definition/routing prime + the admin grant.
                    return Upsert(hub, Materialize(root)).Select(WrittenIfAcknowledged);
                }
                if (!refreshExisting)
                    return Observable.Return(RootOutcome.Untouched); // present + skip path: verified, nothing to write.
                // EXISTING root: check the claim AUTHORITATIVELY (GetMeshNodeStream), never only the
                // query snapshot — a JUST-SET "sync: none" lags the eventually-consistent query (the
                // same race ReadClaimedRoots guards; here the stakes are higher because the upsert
                // below would re-materialize the root and RESET its SyncBehavior to Include, silently
                // re-enabling sync for the whole partition). The root exists, so the read resolves
                // promptly; ONLY on timeout fall back to the query snapshot rather than skipping the
                // import. Any other failure (access, connectivity, deserialization) propagates — an
                // unverified claim must fail the import loudly, not proceed to an upsert that could
                // clobber a claimed root.
                return hub.GetWorkspace().GetMeshNodeStream(source.Partition)
                    .Where(n => n is not null)
                    .Take(1)
                    .Timeout(TimeSpan.FromSeconds(10))
                    .Catch((TimeoutException _) => Observable.Return<MeshNode?>(existing))
                    .SelectMany(current =>
                    {
                        if (current is { SyncBehavior: not SyncBehavior.Include })
                        {
                            logger?.LogDebug(
                                "[StaticRepoImport] {Partition}: root claimed (SyncBehavior={Behavior}) — leaving untouched.",
                                source.Partition, current.SyncBehavior);
                            return Observable.Return(RootOutcome.Untouched);
                        }
                        // The root follows the rule of every other node (#10438): what a person changed
                        // here since the last sync stays, in a two-way sync, until it is committed
                        // back. Counting it as kept holds the sync horizon; without that the next
                        // import would no longer see the edit as newer and would overwrite it.
                        if (policy?.PreservesServerCopyOf(current) == true)
                        {
                            logger?.LogInformation(
                                "[StaticRepoImport] {Partition}: two-way — preserving server-newer root (not overwritten).",
                                source.Partition);
                            NodeTypeCompilationActivity.AppendLogs(hub, activityPath,
                                [KeptLocalChangeLine(source.Partition)], logger!);
                            return Observable.Return(RootOutcome.Kept);
                        }
                        NodeTypeCompilationActivity.AppendLogs(hub, activityPath,
                            [EnsuringRootLine(source.Partition)], logger!);
                        // Existing (Include) root → overwrite to refresh the welcome, preserving
                        // owner identity. Same canonical path as every other node.
                        return Upsert(hub, Materialize(root)).Select(WrittenIfAcknowledged);
                    });
            });

        // An "already exists" answer satisfies presence and wrote nothing (#6628).
        static RootOutcome WrittenIfAcknowledged(int writes) =>
            writes > 0 ? RootOutcome.Written : RootOutcome.Untouched;
    }

    /// <summary>What <see cref="EnsureRoot"/> did with the partition root.</summary>
    private enum RootOutcome
    {
        /// <summary>Nothing was written: it is claimed, only its presence was asked for, or the write
        /// was answered "already exists".</summary>
        Untouched,

        /// <summary>The owner acknowledged the write.</summary>
        Written,

        /// <summary>A two-way sync kept what a person changed here since the last sync.</summary>
        Kept,
    }

    /// <summary>The activity line for a node whose server copy a two-way import kept.</summary>
    private static LogMessage KeptLocalChangeLine(string path) => new LogMessage(
        $"↩ Kept local change to {path} (newer on the server — commit to sync it back).",
        Microsoft.Extensions.Logging.LogLevel.Information)
        .WithKey("activity.import.keptLocalChange", ("path", path));

    /// <summary>
    /// Syncs the source's content-collection imports (<see cref="IStaticRepoSource.EnumerateContentImports"/>)
    /// — copies each declared source-collection folder into the owning node's content collection via the
    /// canonical <see cref="ContentImportExtensions.ImportContent"/> operation, posted to the node's hub
    /// under System (never a hand-rolled cross-hub write). Per-entry failures log and continue. Returns
    /// the total files imported.
    /// </summary>
    /// <summary>
    /// What one content-sync pass did: how many files landed, and which owning nodes the sync was
    /// REFUSED for.
    ///
    /// <para>🚨 <b>Issue #3101 — the refused set is the point.</b> Both content passes used to fold
    /// a failure into <c>0</c> files, which is indistinguishable from a Space that simply has no
    /// content. The import then summed zero, stamped <c>Succeeded</c>, and — because Succeeded at a
    /// fingerprint IS the durable short-circuit — every later import skipped the Space without
    /// looking. A Space whose assets are refused on every attempt reported exactly the same thing as
    /// one that was fully in sync, for ever, and the person who found out was a learner opening a
    /// page with a missing video.</para>
    ///
    /// <para>This is the same argument this method's own terminal-status block already makes for a
    /// blocked create (#2211): <i>"the source declares it, the claim refuses its creation, and no
    /// boot can ever change that … recording it there froze the divergence permanently and
    /// invisibly."</i> A transport that refuses a Space's assets is that shape verbatim.</para>
    /// </summary>
    /// <param name="Written">Files actually written by the pass.</param>
    /// <param name="Refused">Owning nodes whose sync did not succeed, each with the REASON.</param>
    /// <param name="Synced">Owning nodes whose sync DID succeed, with the files each received — the
    /// set whose ledger entries clear, so a Space that was refused and is now fixed stops claiming to
    /// be stale.</param>
    private sealed record ContentSyncCount(
        int Written,
        ImmutableList<RefusedContentSync> Refused,
        ImmutableList<(string NodePath, int Written)> Synced)
    {
        /// <summary>Whether the source's inline files differ from the previous import's.</summary>
        public bool Changed { get; init; }

        public static readonly ContentSyncCount None =
            new(0, ImmutableList<RefusedContentSync>.Empty,
                ImmutableList<(string, int)>.Empty);

        /// <summary>A pass that wrote <paramref name="written"/> files to <paramref name="nodePath"/>.</summary>
        public static ContentSyncCount Ok(string nodePath, int written) =>
            new(written, ImmutableList<RefusedContentSync>.Empty,
                ImmutableList.Create((nodePath, written)));

        /// <summary>A pass whose sync for <paramref name="nodePath"/> did not succeed, and why.</summary>
        public static ContentSyncCount Refusal(string nodePath, string reason) =>
            new(0, ImmutableList.Create(new RefusedContentSync(nodePath, reason)),
                ImmutableList<(string, int)>.Empty);

        public ContentSyncCount Add(ContentSyncCount other) =>
            new(Written + other.Written,
                Refused.AddRange(other.Refused),
                Synced.AddRange(other.Synced))
            { Changed = Changed || other.Changed };
    }

    private static IObservable<ContentSyncCount> SyncContentImports(IMessageHub hub, IStaticRepoSource source, ILogger? logger)
    {
        var imports = source.EnumerateContentImports();
        if (imports.Count == 0)
            return Observable.Return(ContentSyncCount.None);

        return imports
            .Select(import => AsSystem(hub, () => hub.ImportContent(import.NodePath)
                    .From(import.SourceCollection, import.SourcePath)
                    .To(import.TargetCollection, import.TargetPath)
                    .Post())
                // 🚨 #3101 — a refusal is NOT "zero files". The unsuccessful arm used to map to 0
                // silently, with no log at all, so a Space whose content was refused was
                // indistinguishable from one that has none.
                .Select(r =>
                {
                    if (r.Success)
                        return ContentSyncCount.Ok(import.NodePath, r.FilesImported);
                    // 🚨 #3101 — the REASON, not just the fact. r.Error was discarded outright here;
                    // it is the only thing that can tell an over-budget delivery from a missing
                    // collection, and the activity was left GUESSING at the cause in its place.
                    var reason = ReasonOf(r.Error);
                    logger?.LogWarning(
                        "[StaticRepoImport] {Partition}: content import for {Node} was REFUSED — "
                        + "its assets are NOT in the mesh: {Reason} Recorded on the import activity "
                        + "and on the node's own content-sync ledger so this fingerprint does not "
                        + "stamp Succeeded and skip the Space next boot.",
                        source.Partition, import.NodePath, reason);
                    return ContentSyncCount.Refusal(import.NodePath, reason);
                })
                .Catch<ContentSyncCount, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "[StaticRepoImport] {Partition}: content import for {Node} failed (continuing): {Reason}.",
                        source.Partition, import.NodePath, ex.Message);
                    return Observable.Return(ContentSyncCount.Refusal(import.NodePath, ReasonOf(ex.Message)));
                }))
            .ToObservable()
            .MergeBounded(BatchSize)
            .Aggregate(ContentSyncCount.None, (total, one) => total.Add(one));
    }

    /// <summary>
    /// Mirrors the source's inline content syncs (<see cref="IStaticRepoSource.EnumerateInlineContentSyncs"/>)
    /// — the byte-carrying content-collection files a GitSync import supplies (the git-committed
    /// <c>{Space}/content/**</c> binaries). Each group is posted as a <see cref="SyncContentFilesRequest"/>
    /// (via <see cref="ContentImportExtensions.SyncContentFiles"/>) under System to the owning node's hub,
    /// which writes the bytes and — mirroring — prunes files the SOURCE no longer carries.
    /// <para>🚨 issue #435: the mirror prunes ONLY files the source PREVIOUSLY owned
    /// (<paramref name="previous"/> = the prior content manifest), so a user upload the
    /// source never tracked survives a boot re-import — the content-file analogue of the per-node
    /// <c>Additive</c>/<c>SyncBehavior</c> prune protection. After the mirror, the CURRENT source-owned
    /// paths are persisted as the content manifest so the next import knows what it owns.</para>
    /// Per-group failures log and continue. Returns the total files written.
    /// </summary>
    private static IObservable<ContentSyncCount> SyncInlineContent(
        IMessageHub hub, IStaticRepoSource source,
        PreviousContent previous, ILogger? logger)
    {
        var syncs = source.EnumerateInlineContentSyncs();
        if (syncs.Count == 0)
            // No content this import → don't touch the collection (never an empty mirror that would wipe
            // user uploads) and leave the prior content manifest intact (conservative — a removed-to-zero
            // source set is not pruned, matching ContentAssetMapper's zero-asset behavior).
            return Observable.Return(ContentSyncCount.None);

        // The full collection-relative paths this source owns THIS import. Persisted as the content
        // manifest below so the NEXT import can tell a genuinely-removed source file (prune) from a user
        // upload the source never tracked (preserve). Same {TargetPath}/{file} form the mirror compares.
        var currentOwned = syncs
            .SelectMany(s => s.Files.Select(f => CombineContentPath(s.TargetPath, f.Path)))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // What the source ships now, to be compared with what the last import recorded.
        var contentFingerprint = PartitionSourceFingerprint.Compute([], versioned: false, null, syncs);

        return syncs
            .Select(sync => AsSystem(hub, () => hub.SyncContentFiles(sync.NodePath)
                    .To(sync.TargetCollection, sync.TargetPath)
                    .Add(sync.Files)
                    .Mirror(true)
                    // Prune only files the source PREVIOUSLY owned — preserves user uploads (#435).
                    .SourceOwned(previous.OwnedPaths)
                    .Post())
                // 🚨 #3101 — a REFUSED sync is not "zero files". This is the arm that made
                // AgenticEngineering's 106 MB of assets stop syncing silently: the oversized-delivery
                // guards (#1890/#2897/#3018/#3032) began refusing the delivery, `Success` came back
                // false, and it folded to 0 with no log — identical to a Space with no content.
                .Select(r =>
                {
                    if (r.Success)
                        return ContentSyncCount.Ok(sync.NodePath, r.FilesImported);
                    // 🚨 #3101 — the REASON. SyncContentFilesBuilder.Post now folds its own budget
                    // measurement into this Error when a file is individually over budget, so the
                    // sentence recorded here names the file, its packaged size and the limit
                    // instead of leaving the activity to guess.
                    var reason = ReasonOf(r.Error);
                    logger?.LogWarning(
                        "[StaticRepoImport] {Partition}: inline content sync for {Node} was REFUSED — "
                        + "its assets are NOT in the mesh: {Reason} A transport refusal is correct "
                        + "behaviour at the transport and a DELIVERY FAILURE at the content layer; "
                        + "recorded on the import activity AND on the node's own content-sync ledger, "
                        + "so this fingerprint does not stamp Succeeded and skip the Space next boot.",
                        source.Partition, sync.NodePath, reason);
                    return ContentSyncCount.Refusal(sync.NodePath, reason);
                })
                .Catch<ContentSyncCount, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "[StaticRepoImport] {Partition}: inline content sync for {Node} failed (continuing): {Reason}.",
                        source.Partition, sync.NodePath, ex.Message);
                    return Observable.Return(ContentSyncCount.Refusal(sync.NodePath, ReasonOf(ex.Message)));
                }))
            .ToObservable()
            .MergeBounded(BatchSize)
            .Aggregate(ContentSyncCount.None, (total, one) => total.Add(one))
            // Persist the current source-owned content set LAST (after the mirror) so the next import's
            // prune preserves user uploads. Best-effort: a failed write only makes the next import prune
            // nothing (conservative), never wrong.
            // A refused file did not land, so the set is recorded without its fingerprint: the import
            // that finally delivers it then reads as a change.
            .SelectMany(written => WriteContentManifest(hub, source.Partition, currentOwned,
                    written.Refused.IsEmpty ? contentFingerprint : null, logger)
                .Select(_ => written with { Changed = previous.Fingerprint != contentFingerprint }));
    }

    /// <summary>
    /// Joins a content sync's <paramref name="targetPath"/> (the collection sub-folder) with a file's
    /// <paramref name="filePath"/> (relative to it) into the collection-relative path the mirror compares
    /// against — forward slashes, no leading slash. Mirrors <c>SyncFiles.FullPath</c> in the handler so the
    /// persisted manifest lines up exactly with what the mirror enumerates and keeps.
    /// </summary>
    private static string CombineContentPath(string? targetPath, string? filePath)
    {
        var baseDir = (targetPath ?? string.Empty).Replace('\\', '/').Trim('/');
        var rel = (filePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        return baseDir.Length == 0 ? rel : $"{baseDir}/{rel}";
    }

    /// <summary>
    /// The NodeTypes this import pass CANNOT put in place before the nodes that name them (#2556) —
    /// so a create that names one is guaranteed to be refused, and attempting it is pure loss.
    ///
    /// <para>Only the AT-RISK types are probed: a type this plan writes in a strictly earlier stage
    /// than every node that needs it is satisfied by construction and is never asked about. What is
    /// left is (a) a type carried by NO source in this pass — the cross-partition / cross-repo case
    /// that a topological sort cannot help with by definition — and (b) a cycle member, whose type is
    /// carried but not orderable ahead of it. Both are then checked with the SAME rule the create path
    /// applies (<c>IStaticNodeProvider</c>, else <see cref="IStorageAdapter.Exists"/> on the type's
    /// path), evaluated once per DISTINCT type rather than once per node — the shape
    /// <c>PackageInstaller.ValidateBulkTypes</c> already uses.</para>
    ///
    /// <para>🚨 <see cref="IStorageAdapter.Exists"/>, deliberately, and NOT the eventually-consistent
    /// query: a stale negative here would report a perfectly importable node as blocked. The steady
    /// state is an EMPTY at-risk set, so a well-formed source pays nothing. A probe that faults
    /// degrades to "nothing is known to be missing" — the pre-fix behaviour of attempting the write
    /// and reporting whatever the create says — because a diagnostic must never be the thing that
    /// stops an import.</para>
    /// </summary>
    private static IObservable<ImmutableHashSet<string>> ProbeUnsatisfiableTypes(
        IMessageHub hub, IReadOnlyList<MeshNode> nodes, ImportWritePlan plan, ILogger? logger)
    {
        var none = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        var atRisk = nodes
            .Where(n => !string.IsNullOrEmpty(n.NodeType))
            .Where(n => !ImportWriteOrder.TypeIsOrderedAhead(plan, n))
            .Select(n => n.NodeType!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(t => hub.ServiceProvider.FindStaticNode(t) is null)
            .ToArray();
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (atRisk.Length == 0 || persistence is null)
            return Observable.Return(none);

        return atRisk
            .Select(type => persistence.Exists(type).Take(1).Select(exists => (Type: type, Exists: exists)))
            .ToObservable()
            .MergeBounded(BatchSize)
            .ToList()
            .Select(results => results
                .Where(r => !r.Exists)
                .Select(r => r.Type)
                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase))
            .Catch<ImmutableHashSet<string>, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "[StaticRepoImport] could not probe {Count} NodeType(s) for existence; proceeding "
                    + "without the blocked-create classification (a refused create is still reported).",
                    atRisk.Length);
                return Observable.Return(none);
            });
    }

    /// <summary>Top-level partition segment of a path (the part before the first '/').</summary>
    private static string FirstSegment(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        var slash = path.IndexOf('/');
        return slash < 0 ? path : path[..slash];
    }

    /// <summary>
    /// The never-mirrored guard <see cref="ComputePrunableNodes"/> receives on an import (issues
    /// #1326 and #7611): <c>true</c> spares <paramref name="source"/>'s excluded path from the prune.
    /// A path an owner's Ignore PATTERN now excludes (<see cref="IStaticRepoSource.IsRetiredFromMirror"/>)
    /// is no longer spared — but only when <paramref name="manifest"/> records a SUCCESSFUL import of
    /// it. A refusal entry (<see cref="RefusedTokenPrefix"/>) records that the source's write was
    /// REFUSED, which is no evidence the source ever put the node there (review on #7641): the node
    /// may be one the mesh created, and it stays spared exactly as before.
    /// </summary>
    /// <param name="source">The source being imported.</param>
    /// <param name="manifest">The prior import manifest (path → token).</param>
    /// <returns>The predicate: <c>true</c> = never-mirrored, never pruned.</returns>
    internal static Func<string, bool> SparedAsNeverMirrored(
        IStaticRepoSource source, IReadOnlyDictionary<string, string> manifest)
        => path => source.IsExcludedFromMirror(path)
                   && !(source.IsRetiredFromMirror(path)
                        && manifest.TryGetValue(path, out var token)
                        && !token.StartsWith(RefusedTokenPrefix, StringComparison.Ordinal));

    /// <summary>
    /// Drops every RETIRED prune candidate (<paramref name="isRetired"/>, issue #7611) that has a
    /// descendant which stays — an existing node that is not itself pruned and is not one of its
    /// governance satellites. <c>DeleteNode</c> deletes a subtree, so pruning such a node would delete
    /// the survivor with it (review on #7641). Candidates that are not retired are returned as before.
    ///
    /// <para>A retired NodeType definition kept this way keeps its own subtree too (its
    /// <c>Source/</c> and <c>Test/</c>) — exactly as a held type does
    /// (<see cref="NodeTypeInstanceProbe.WithoutHeld"/>). Every compiled type has a mesh-minted
    /// <c>Release/</c> record beneath it, so without this an Ignore pattern over a type would keep
    /// the definition, delete the sources it compiles from, and never put the type in front of the
    /// instance probe (review on #7641).</para>
    /// </summary>
    /// <param name="toPrune">The prune candidates.</param>
    /// <param name="existing">Every node that stays unless pruned: the partition snapshot the
    /// candidates were chosen from PLUS the nodes the same import writes.</param>
    /// <param name="isRetired">The source's retirement predicate.</param>
    /// <returns>The candidates whose recursive delete removes nothing that stays.</returns>
    internal static IReadOnlyList<MeshNode> WithoutRetiredAncestorsOfSurvivors(
        IReadOnlyList<MeshNode> toPrune, IEnumerable<MeshNode> existing, Func<string, bool> isRetired)
    {
        if (toPrune.Count == 0 || !toPrune.Any(n => isRetired(n.Path)))
            return toPrune;
        var pruned = toPrune.Select(n => n.Path).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        var survivors = existing
            .Where(n => !string.IsNullOrEmpty(n.Path) && !pruned.Contains(n.Path) && !IsGovernance(n))
            .Select(n => n.Path)
            .ToImmutableArray();
        var keptAncestors = toPrune
            .Where(n => isRetired(n.Path)
                        && survivors.Any(s => s.StartsWith(n.Path + "/", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (keptAncestors.Length == 0)
            return toPrune;
        var keptPaths = keptAncestors.Select(n => n.Path).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        return NodeTypeInstanceProbe.WithoutHeld(
                toPrune.Where(n => !keptPaths.Contains(n.Path)),
                NodeTypeInstanceProbe.NodeTypePathsAmong(keptAncestors))
            .ToImmutableList();
    }

    /// <summary>
    /// Drops from <paramref name="toPrune"/> every node at or under the <c>Source/</c> and
    /// <c>Test/</c> folders of a NodeType definition in <paramref name="kept"/> — the nodes the
    /// conflict policy protected from the prune (#8960). Those folders are the type's default
    /// sources; deleting them while the definition stays leaves a type with nothing to compile
    /// against. Pure, so the rule is unit-testable without a mesh.
    /// </summary>
    /// <param name="toPrune">The prune candidates (the kept nodes already removed).</param>
    /// <param name="kept">The nodes the policy kept from the prune.</param>
    /// <returns>The candidates that do not belong to a kept definition's sources or tests.</returns>
    internal static IReadOnlyList<MeshNode> WithoutSourcesOfKeptNodeTypes(
        IReadOnlyList<MeshNode> toPrune, IReadOnlyCollection<MeshNode> kept)
    {
        if (toPrune.Count == 0 || kept.Count == 0)
            return toPrune;
        var roots = NodeTypeInstanceProbe.NodeTypePathsAmong(kept)
            .SelectMany(type => new[] { type + "/Source", type + "/Test" })
            .ToArray();
        if (roots.Length == 0)
            return toPrune;
        return toPrune
            .Where(n => !roots.Any(root => IsAtOrUnder(n.Path, root)))
            .ToImmutableList();
    }

    /// <summary>True if <paramref name="path"/> equals <paramref name="root"/> or is a descendant.</summary>
    private static bool IsAtOrUnder(string path, string root) =>
        string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Governance / lifecycle satellites — a <c>_</c>-prefixed segment AFTER the partition root
    /// (<c>X/_Policy</c>, <c>X/_Access/…</c>, <c>X/_Activity/…</c>). Never pruned: the in-memory
    /// provider serves the access policy/assignments and the import history lives under
    /// <c>_Activity</c>. A <c>_</c>-prefixed FIRST segment is a partition root (e.g. the
    /// <c>_Provider</c> model-provider partition), NOT governance — hence <c>Skip(1)</c>.
    /// </summary>
    private static bool IsGovernance(MeshNode node) =>
        node.Segments.Skip(1).Any(seg => seg.StartsWith('_'));

    /// <summary>
    /// 🚨 A MESH-MINTED release record at <c>{nodeTypePath}/Release/{version}</c> — written by the
    /// compile pipeline (<c>MeshDataSourceExtensions.TryCreateReleaseNode</c>) every time a NodeType
    /// compiles. Never pruned, in any mode, by any source.
    ///
    /// <para><b>Why this is not covered by the existing guards (issue #1422 — the same data loss as
    /// #1326, on a different set of partitions).</b> The prune's rule is "absent from the source ⇒
    /// mirror it away". A release record is absent from EVERY source by construction: it does not
    /// exist until the mesh compiles the type, so no repo and no embedded assembly can ever carry it.
    /// <see cref="IsGovernance"/> spares <c>_</c>-prefixed segments only, which <c>Release</c> is not.
    /// #1326 put the protection behind <see cref="IStaticRepoSource.IsExcludedFromMirror"/> — but that
    /// hook DEFAULTS TO <c>false</c> and only <c>InMemoryStaticRepoSource</c> (GitSync) implements it,
    /// so every COMPILED source was left unguarded: <c>DocumentationStaticRepoSource</c> overrides
    /// neither the hook nor <see cref="IStaticRepoSource.SyncMode"/>, so the <c>Doc</c> partition ran
    /// the default <see cref="PartitionSyncMode.FullReplace"/> and deleted its release records on every
    /// import (issue #1422: four <c>Doc/…/Release/…</c> deletes minted 20 minutes earlier by the same
    /// run). The tell in production: source-owned partitions held exactly ONE release per NodeType
    /// while ordinary partitions accumulated dozens.</para>
    ///
    /// <para>The rule belongs HERE, at the one prune decision, rather than in each source's opt-in:
    /// "the mesh generated it, so its absence from the source is meaningless" is a property of the
    /// NODE, not of who is importing. It matches <c>SyncIgnore.Default</c>, which already declares
    /// <c>Release/</c> as the platform-wide never-syncs rule — the two now agree for every source
    /// instead of only for GitSync.</para>
    ///
    /// <para>Matched as a whole path SEGMENT after the partition root and case-insensitively (mesh
    /// paths do not distinguish case — the #1326 <c>release/</c> vs <c>Release/</c> lesson), so a
    /// partition or node whose name merely starts with "Release" is unaffected.</para>
    /// </summary>
    private static bool IsMeshMintedRelease(MeshNode node) =>
        node.Segments.Skip(1).Any(seg =>
            string.Equals(seg, ReleaseNodeType.ReleaseSegment, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Computes prerendered HTML for markdown nodes via the shared <see cref="MarkdownContent.Parse"/>
    /// (the exact call the runtime uses) so the materialized partition serves fully from the DB.
    /// Non-markdown content passes through unchanged.
    /// </summary>
    private static MeshNode Materialize(MeshNode node)
    {
        if (node.Content is MarkdownContent { Content.Length: > 0 } md)
        {
            var html = md.PrerenderedHtml ?? MarkdownContent.Parse(md.Content, node.Path, node.Path).PrerenderedHtml;
            return node with
            {
                State = MeshNodeState.Active,
                PreRenderedHtml = html,
                Content = md with { PrerenderedHtml = html }
            };
        }
        return node with { State = MeshNodeState.Active };
    }

    /// <summary>
    /// Establishes the well-known System identity ON THE WRITE'S OWN SUBSCRIBE THREAD. The single
    /// top-level <c>ImpersonateAsSystem</c> in <see cref="ImportAll"/> is NOT sufficient on the
    /// distributed/Orleans path: it sets an AsyncLocal on the (TaskPool) subscribe thread, but every
    /// cross-hub write is subscribed deep inside <c>.SelectMany</c>/<c>.Merge</c> lambdas that run on
    /// PG-query / remote-stream emission threads where that AsyncLocal is gone — so the write captures
    /// a null AccessContext, the owner's PostPipeline fails closed, and the write is silently dropped
    /// (while returning an optimistic snapshot). Re-establishing System synchronously around each
    /// write's subscribe makes <c>CreateNode</c>/<c>DeleteNode</c> capture System at their <c>Defer</c>,
    /// and makes <c>GetMeshNodeStream(...).Overwrite</c> capture System into its <c>capturedContext</c>
    /// (which the sync-stream post then carries). See Doc/Architecture/AccessContextPropagation.md.
    /// </summary>
    private static IObservable<T> AsSystem<T>(IMessageHub hub, Func<IObservable<T>> write)
        => hub.ServiceProvider.GetService<AccessService>().RunAsSystem(write);

    /// <summary>How long the removal of a no-op attempt may wait for the attempt's own terminal
    /// write to land before it deletes anyway.</summary>
    internal static readonly TimeSpan NoOpAttemptSettleBudget = TimeSpan.FromSeconds(30);

    /// <summary>How long the best-effort removal of a no-op attempt may take before it is abandoned
    /// with a Warning and the attempt stays in the partition.</summary>
    internal static readonly TimeSpan NoOpAttemptRemovalBudget = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 🚨 <b>Whether an import attempt changed NOTHING and found nothing a person must read</b>
    /// (MeshWeaver#9588): a clean <c>Imported</c> outcome with no node written or pruned, no write
    /// request issued, no failure, no preserved, blocked or refused node, no refused prune, no changed
    /// content file and no NodeType held for the first time
    /// (<see cref="StaticRepoImportResult.FoundNothingNew"/>). The import-level half of GitSync's <c>IsNoOpAttempt</c> (MeshWeaver#8020), which
    /// additionally reads the module-level holds its caller sets after the import. Pure.
    /// </summary>
    /// <param name="result">The run's result.</param>
    internal static bool AttemptChangedNothing(StaticRepoImportResult result)
        => string.Equals(result.Outcome, "Imported", StringComparison.Ordinal)
           && result.Count == 0
           && result.WrittenPaths.IsEmpty
           && result.PrunedPaths.IsEmpty
           && result.WriteRequests == 0
           && result.Failed == 0
           && result.FailedPaths.IsEmpty
           && result.BlockedCreatePaths.IsEmpty
           && result.RefusedContent.IsEmpty
           && !result.PruneRefused
           && result.FoundNothingNew;

    /// <summary>
    /// Removes the per-attempt node of a run that changed nothing — the model GitSync uses for its own
    /// unattended Activity (MeshWeaver#8020): the attempt exists while the run runs, and once it has
    /// concluded with no effect and no finding, the marker (or, for a scoped run, the caller's sync
    /// record) says everything the attempt could. Waits (bounded) for the attempt's own terminal write,
    /// which the run issues fire-and-forget, so the delete is not overtaken by it; then deletes as
    /// System. Best-effort and bounded: a failed removal is logged at Warning and leaves the attempt in
    /// place, exactly as before — never a fault of the import, which has concluded.
    /// </summary>
    private static IObservable<Unit> ForgetNoOpAttempt(
        IMessageHub hub, string partition, string attemptPath, ILogger? logger)
    {
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        return hub.GetWorkspace().GetMeshNodeStream(attemptPath)
            .Where(n => n?.ContentAs<ActivityLog>(hub.JsonSerializerOptions, logger) is { Status: not ActivityStatus.Running })
            .Take(1)
            .Select(_ => Unit.Default)
            .Timeout(NoOpAttemptSettleBudget, Observable.Return(Unit.Default))
            .Catch<Unit, Exception>(_ => Observable.Return(Unit.Default))
            .SelectMany(_ => AsSystem(hub, () => meshService.DeleteNode(attemptPath)))
            .Take(1)
            .Select(_ => Unit.Default)
            .DefaultIfEmpty(Unit.Default)
            .Timeout(NoOpAttemptRemovalBudget)
            .Catch<Unit, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "[StaticRepoImport] {Partition}: the attempt changed nothing, but {Attempt} could not be "
                    + "removed — it stays in the partition.",
                    partition, attemptPath);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>
    /// Surfaces a boot/startup import failure LOUDLY in the GUI. The activity at
    /// <paramref name="activityPath"/> already carries <c>Status=Failed</c> + the error
    /// (<c>MarkFailed</c>); this additionally raises a bell <see cref="NotificationService"/>
    /// Notification whose <c>TargetNodePath</c> LINKS to that activity log — so a failed boot
    /// import is something the operator SEES (a notification → click → activity log) instead of a
    /// silent wedge they must dig pod logs for. Created under System (the boot-import identity).
    /// Fire-and-forget: a notification hiccup must never fail the import, so the error arm only logs.
    ///
    /// <para>🚨 Addressed to the PLATFORM (<see cref="NotificationService.PlatformAddressee"/>): a
    /// failed startup import is something only an operator can act on, and nobody is individually
    /// responsible for it. Before the addressed model it was written as a satellite of the FAILING
    /// PARTITION — <c>{space}/_Notification/{id}</c> — which put it in the bell of everyone who
    /// could read that space and in no operator's bell in particular (60 of the newest 200 rows on
    /// memex-cloud; Systemorph/MeshWeaver#3156 §2). The activity log stays the click target, so the
    /// notification → activity-log path an operator follows is unchanged.</para>
    /// </summary>
    private static void NotifyStartupFailure(
        IMessageHub hub, string partition, string activityPath, string error, ILogger? logger)
    {
        var meshService = hub.ServiceProvider.GetService<IMeshService>();
        if (meshService is null)
            return;
        AsSystem(hub, () => NotificationService.CreateLocalizableNotification(
                meshService,
                recipient: NotificationService.PlatformAddressee,
                mainNodePath: partition,
                title: LocalizableText.Keyed(
                    $"Startup import failed: {partition}",
                    "notification.import.startupFailed.title", ("partition", partition)),
                // The importer's own sentence is keyed; an error that came back from the import is
                // VERBATIM upstream text no catalog can carry, and rides unkeyed exactly as the
                // activity transcript's Roslyn diagnostics do.
                message: string.IsNullOrWhiteSpace(error)
                    ? LocalizableText.Keyed(
                        "Import failed during startup.", "notification.import.startupFailed.body")
                    : LocalizableText.Verbatim(error),
                // System (not General): the platform/system-event category — the bell renders it
                // with error styling. No icon override: a bare Fluent name ("ErrorCircle") is not a
                // URL and rendered as a broken <img>; the type-based default icon is correct.
                type: NotificationType.System,
                targetNodePath: activityPath,
                createdBy: "system-security"))
            .Subscribe(
                _ => logger?.LogInformation(
                    "[StaticRepoImport] raised startup-failure notification for {Partition} → {ActivityPath}",
                    partition, activityPath),
                ex => logger?.LogWarning(ex,
                    "[StaticRepoImport] could not raise startup-failure notification for {Partition} (failure already in activity log {ActivityPath})",
                    partition, activityPath));
    }

    /// <summary>
    /// 🚨 <b>Issue #4459 / #4456 — the sigil that turns a manifest entry from "the partition holds
    /// this" into "this was REFUSED at this token".</b>
    ///
    /// <para>The per-node manifest is the <c>{path → token}</c> ledger of what the partition holds.
    /// Before this, a node whose write the owner REFUSED was recorded under its plain source token
    /// anyway — the same false claim the content-addressed marker used to make, one layer down: the
    /// ledger said "already at this content" about content that is not there. Recording the refusal
    /// INSTEAD keeps the ledger honest AND gives the next pass the one fact it needs to avoid
    /// re-attempting a write that provably fails (#3146's storm), WITHOUT freezing the whole
    /// partition on a per-node fact (#4459's outage).</para>
    ///
    /// <para>A prefix rather than a schema change, deliberately: an OLDER reader compares
    /// <c>"!abc"</c> to the token it computes (<c>"abc"</c>), sees a mismatch, and re-evaluates the
    /// node — the safe direction, and exactly what it did before this field existed. A NEWER reader
    /// on an older manifest sees no sigils and behaves as it always did. <c>'!'</c> cannot occur in a
    /// token: <see cref="PartitionSourceFingerprint.ComputeNodeToken"/> ends in
    /// <c>Convert.ToHexString</c>, so every token is <c>0-9A-F</c> and nothing else.</para>
    /// </summary>
    internal const string RefusedTokenPrefix = "!";

    /// <summary>
    /// 🚨 <b>Issue #4469 — the separator that puts the WHY next to the WHAT.</b> A refusal entry is
    /// <c>!{token}</c> or <c>!{token}|{reason}</c>, and the second form is what lets a NodeType's
    /// compile failure say <i>which</i> import lost <i>which</i> file for <i>what</i> reason instead
    /// of leaving an operator with a <c>CS0246</c> on a symbol whose file is in git.
    ///
    /// <para>Unambiguous by construction, in the same way the prefix is: a token is the output of
    /// <c>Convert.ToHexString</c> (<see cref="PartitionSourceFingerprint.ComputeNodeToken"/>), so it
    /// is <c>0-9A-F</c> and nothing else — the FIRST <c>'|'</c> therefore always ends the token, and
    /// a reason that itself contains one loses nothing. Both directions of compatibility hold, for
    /// the same reasons the prefix has: a reader that does not know the separator compares the whole
    /// value to the token it computes, sees a mismatch and re-evaluates the node (the safe
    /// direction); a reader that does know it, on an entry written before this, finds no separator
    /// and reports the refusal with <b>no reason recorded</b> — which is a different sentence from
    /// "no reason", and is said as such.</para>
    /// </summary>
    internal const string RefusedReasonSeparator = "|";

    /// <summary>
    /// The reason carried by a failure the run did not re-derive because a previous pass already
    /// recorded it (see the refusal-memory skip in the stage loop), for a ledger entry that predates
    /// <see cref="RefusedReasonSeparator"/> and therefore records none. It is a statement about the
    /// LEDGER, not about the bytes — the original message is on the attempt that first measured it —
    /// so it says which instrument answered rather than pretending to a diagnosis it did not run.
    /// </summary>
    private const string RememberedRefusalReason =
        "Refused at this exact content by an earlier import (recorded in the partition's import "
        + "manifest); no write was attempted. Re-import with force to re-derive the original reason.";

    /// <summary>
    /// The manifest value that records "<paramref name="token"/> was REFUSED here, for
    /// <paramref name="reason"/>" — see <see cref="RefusedTokenPrefix"/> and
    /// <see cref="RefusedReasonSeparator"/>. Pure.
    ///
    /// <para>The reason is bounded far more tightly than the one an activity line carries
    /// (<see cref="RefusalReasonMaxChars"/>): this is a LEDGER with one entry per node in the
    /// partition, and a pathological message repeated across a hundred of them would bloat a
    /// document every later import has to read before it can do anything.</para>
    /// </summary>
    private static string RefusedEntry(string token, string? reason)
    {
        var sanitized = SanitizeLedgerReason(reason);
        return sanitized.Length == 0
            ? RefusedTokenPrefix + token
            : RefusedTokenPrefix + token + RefusedReasonSeparator + sanitized;
    }

    /// <summary>
    /// 🚨 <b>The ledger must not become unstorable because of what it records about something
    /// unstorable.</b> The reason is a message from the WRITE PATH — the very layer that refused
    /// these bytes — so it can carry whatever the refusal was about, and this entry is then written
    /// back into a Postgres text column as part of the manifest. A refusal reason echoing a literal
    /// NUL would make the manifest write fail for exactly the reason the node's did, which is the
    /// incident this whole change set is about, one level of irony down. (The manifest write is
    /// best-effort, so the consequence would be a silently non-incremental next import rather than
    /// an outage — still a defect, and a cheap one to refuse.)
    ///
    /// <para>Every control character becomes a space (newlines included — an entry is one line),
    /// runs are collapsed, and the result is capped. The cap never splits a surrogate PAIR: cutting
    /// one in half leaves a lone surrogate, which is not valid text and is replaced downstream by
    /// U+FFFD — a second way to write something nobody can read. Pure.</para>
    /// </summary>
    private static string SanitizeLedgerReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return string.Empty;

        var builder = new System.Text.StringBuilder(
            Math.Min(reason.Length, LedgerReasonMaxChars + 1));
        var lastWasSpace = false;
        foreach (var ch in reason)
        {
            var c = char.IsControl(ch) || ch == '\0' ? ' ' : ch;
            if (c == ' ')
            {
                if (lastWasSpace || builder.Length == 0)
                    continue;
                lastWasSpace = true;
            }
            else
            {
                lastWasSpace = false;
            }
            if (builder.Length >= LedgerReasonMaxChars)
            {
                // Never end on a HIGH surrogate: its partner is what we are about to drop.
                if (char.IsHighSurrogate(builder[^1]))
                    builder.Length--;
                builder.Append('…');
                break;
            }
            builder.Append(c);
        }

        // A trailing separator space carries nothing.
        while (builder.Length > 0 && builder[^1] == ' ')
            builder.Length--;
        return builder.ToString();
    }

    /// <summary>How much of a refusal reason the per-node manifest keeps. See
    /// <see cref="RefusedEntry"/> for why it is shorter than the activity line's budget.</summary>
    private const int LedgerReasonMaxChars = 300;

    /// <summary>
    /// The token half of a manifest <paramref name="entry"/> — everything after the refusal sigil and
    /// before <see cref="RefusedReasonSeparator"/>. Pure; the entry itself for a non-refusal.
    /// </summary>
    private static string RefusedTokenPart(string entry)
    {
        var body = entry[RefusedTokenPrefix.Length..];
        var sep = body.IndexOf(RefusedReasonSeparator, StringComparison.Ordinal);
        return sep < 0 ? body : body[..sep];
    }

    /// <summary>
    /// True when <paramref name="entry"/> is a recorded refusal of exactly <paramref name="token"/> —
    /// i.e. a previous pass evaluated THESE bytes at THIS path and the write path refused them for a
    /// reason that is a verdict about the bytes. Any other token re-opens the question. Pure.
    /// </summary>
    private static bool IsRefusalOf(string entry, string token) =>
        IsRefusal(entry) && string.Equals(RefusedTokenPart(entry), token, StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="entry"/> records a refusal at all, whatever the token. Pure —
    /// this is the question <see cref="StaticRepoImportRefusals"/> asks, because the compile side
    /// wants "is this declared node missing from the mesh", not "is it missing at THIS content".
    /// </summary>
    internal static bool IsRefusal(string entry) =>
        entry.Length > RefusedTokenPrefix.Length
        && entry.StartsWith(RefusedTokenPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The reason recorded alongside a refusal <paramref name="entry"/>, or <see langword="null"/>
    /// when the entry is not a refusal or was written before reasons were kept. Pure.
    ///
    /// <para>🚨 <c>null</c> here means NOT RECORDED, never "no reason" — the caller says so rather
    /// than inventing a diagnosis, for the same reason the whole seam distinguishes
    /// could-not-answer from answered-and-empty.</para>
    /// </summary>
    internal static string? RefusalReasonOf(string entry)
    {
        if (!IsRefusal(entry))
            return null;
        var body = entry[RefusedTokenPrefix.Length..];
        var sep = body.IndexOf(RefusedReasonSeparator, StringComparison.Ordinal);
        if (sep < 0 || sep + 1 >= body.Length)
            return null;
        var reason = body[(sep + 1)..].Trim();
        return reason.Length == 0 ? null : reason;
    }

    private const string ManifestId = "import-manifest";

    /// <summary>Path of a partition's per-node import manifest (an <c>_Activity</c> node; survives prune).</summary>
    internal static string ManifestPath(string partition) => $"{partition}/_Activity/{ManifestId}";

    private const string ContentManifestId = "content-manifest";

    /// <summary>The category of the manifest's one message: the fingerprint of the files it names.</summary>
    private const string ContentFingerprintCategory = "content-fingerprint";

    /// <summary>What the previous import recorded about the source's inline content files.</summary>
    /// <param name="OwnedPaths">The collection-relative paths the source owned.</param>
    /// <param name="Fingerprint">The fingerprint of the files, or null when none was recorded.</param>
    private sealed record PreviousContent(IReadOnlyList<string> OwnedPaths, string? Fingerprint)
    {
        public static readonly PreviousContent None = new([], null);
    }

    /// <summary>
    /// Path of a partition's content-file manifest — an <c>_Activity</c> node (survives prune, exempt
    /// from governance pruning) whose <see cref="ActivityLog.ReturnValue"/> holds the collection-relative
    /// paths the source owned at the last import. Read on the next import to prune only genuinely-removed
    /// source files, preserving user uploads (issue #435).
    /// </summary>
    private static string ContentManifestPath(string partition) => $"{partition}/_Activity/{ContentManifestId}";

    /// <summary>
    /// Reads a partition's content manifest AUTHORITATIVELY (the owner round-trip via
    /// <see cref="MeshNodeStreamExtensions.GetMeshNode"/>, NOT the eventually-consistent query snapshot
    /// which can miss the manifest a just-completed import wrote — the same freshness guard as
    /// <see cref="ReadClaimedRoots"/>). Absent (first import) or any read failure resolves promptly to an
    /// empty set, so the next mirror prunes nothing rather than wrongly (issue #435).
    /// </summary>
    private static IObservable<PreviousContent> ReadContentManifest(IMessageHub hub, string partition)
        => hub.GetMeshNode(ContentManifestPath(partition), TimeSpan.FromSeconds(10))
            .Catch((Exception _) => Observable.Return<MeshNode?>(null))
            .Take(1)
            .Select(node => ParseContentManifest(node, hub.JsonSerializerOptions));

    /// <summary>
    /// Reads the partition's PER-NODE import manifest ({path → source-token} map) AUTHORITATIVELY —
    /// the owner round-trip via <see cref="MeshNodeStreamExtensions.GetMeshNode"/>, NOT the
    /// eventually-consistent query snapshot (same freshness guard as <see cref="ReadClaimedRoots"/> /
    /// <see cref="ReadContentManifest"/>). Parsed from the lagged snapshot, the manifest a
    /// just-completed import wrote could be invisible to the next import, silently degrading it to
    /// "everything changed": every node re-written (version churn) and — now that update channels
    /// recompile what an import lands — every type in the partition needlessly release-requested.
    /// Absent (first import) or any read failure resolves promptly to an empty map → full import,
    /// never a wrong one.
    /// </summary>
    private static IObservable<ImmutableDictionary<string, string>> ReadNodeManifest(IMessageHub hub, string partition)
        => hub.GetMeshNode(ManifestPath(partition), TimeSpan.FromSeconds(10))
            .Catch((Exception _) => Observable.Return<MeshNode?>(null))
            .Take(1)
            .Select(node => ParseManifest(node, hub.JsonSerializerOptions));

    /// <summary>
    /// Parses the list of source-owned content-collection paths a prior import stored in the content
    /// manifest node's <see cref="ActivityLog.ReturnValue"/>. Empty on absence / any parse failure → the
    /// next import's mirror prunes nothing (conservative — never wipes a user upload), never wrong.
    /// </summary>
    private static PreviousContent ParseContentManifest(MeshNode? manifestNode, JsonSerializerOptions opts)
    {
        if (manifestNode is null) return PreviousContent.None;
        try
        {
            var log = manifestNode.ContentAs<ActivityLog>(opts);
            if (log?.ReturnValue is not { } rv) return PreviousContent.None;
            return new PreviousContent(
                rv.Deserialize<List<string>>(opts) ?? [],
                log.Messages.FirstOrDefault(m => m.CategoryName == ContentFingerprintCategory)?.Message);
        }
        catch
        {
            return PreviousContent.None;
        }
    }

    /// <summary>
    /// Writes the partition's content-file manifest — an <c>_Activity</c> node whose
    /// <see cref="ActivityLog.ReturnValue"/> is the list of collection-relative paths the CURRENT source
    /// owns. Read back on the next import so the mirror prunes only genuinely-removed source files and
    /// preserves user uploads (issue #435). Best-effort: a failed write only makes the next import's
    /// mirror prune nothing, never a user upload.
    /// </summary>
    private static IObservable<int> WriteContentManifest(
        IMessageHub hub, string partition, IReadOnlyList<string> ownedPaths, string? fingerprint, ILogger? logger)
    {
        var node = new MeshNode(ContentManifestId, $"{partition}/_Activity")
        {
            Name = $"Content manifest ({partition})",
            NodeType = ActivityNodeType.NodeType,
            MainNode = partition,
            State = MeshNodeState.Active,
            Content = new ActivityLog(ActivityCategory.Import)
            {
                Status = ActivityStatus.Succeeded,
                ReturnValue = JsonSerializer.SerializeToElement(ownedPaths, hub.JsonSerializerOptions),
                // Beside the list, not in it: a replica of an older build reads ReturnValue as paths.
                Messages = fingerprint is null
                    ? []
                    : [new LogMessage(fingerprint, Microsoft.Extensions.Logging.LogLevel.Information)
                        { CategoryName = ContentFingerprintCategory }],
            },
        };

        return Upsert(hub, node)
            .Catch<int, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "[StaticRepoImport] {Partition}: content manifest write failed (next import's mirror prunes nothing).", partition);
                return Observable.Return(0);
            });
    }

    /// <summary>
    /// The deterministic id of a node's CONTENT-SYNC LEDGER — one <c>_Activity</c> node per owning
    /// node, upserted in place rather than minted per attempt (issue #3101).
    ///
    /// <para>🚨 Deterministic ON PURPOSE, and it is the opposite choice from the import ATTEMPT
    /// node. An attempt is history and gets a fresh id per run; a ledger is a STATE — "are this
    /// node's assets in the mesh right now?" — and a state that accumulates one row per boot is a
    /// state nobody reads. One row, updated, is also what makes the warning self-clearing: the pass
    /// that finally delivers the assets overwrites Warning with Succeeded, so the entry can never
    /// outlive the problem it reports.</para>
    /// </summary>
    private const string ContentSyncLedgerId = "content-sync";

    /// <summary>
    /// Normalises a refusal reason for recording: never null/empty (an empty reason is the silence
    /// this issue is about, one layer in), and bounded so a pathological transport message cannot
    /// write an unbounded activity line.
    /// </summary>
    private static string ReasonOf(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return "The sync did not succeed and reported no reason.";
        var trimmed = reason.Trim();
        if (trimmed.Length > RefusalReasonMaxChars)
            return trimmed[..RefusalReasonMaxChars] + "…";
        // Self-terminating, so every place that concatenates a reason onto a sentence reads as
        // prose rather than as "…not found. Recorded on…" / "…budget.. A transport refusal…".
        return trimmed[^1] is '.' or '!' or '?' or '…' ? trimmed : trimmed + ".";
    }

    /// <summary>How much of a refusal reason is recorded. Long enough for the budget sentence
    /// (which names a file path, a byte count and a limit), short enough that a hostile or
    /// pathological message cannot bloat an activity node.</summary>
    private const int RefusalReasonMaxChars = 1_000;

    /// <summary>
    /// 🚨 <b>Issue #3101 — THE AUTHOR-VISIBLE LEDGER.</b> Writes one <c>_Activity/content-sync</c>
    /// node per owning node whose content this pass tried to sync: <see cref="ActivityStatus.Warning"/>
    /// with the reason when the sync was refused, <see cref="ActivityStatus.Succeeded"/> with the file
    /// count when it landed.
    ///
    /// <para><b>Why the import activity was not enough.</b> #3149 put the refusal on
    /// <c>{Partition}/_Activity/import-…</c> — an operator record, one per import, in the partition's
    /// bookkeeping. The person this issue is about is the one who committed the video: they open the
    /// SPACE, and the Space said nothing. Reading a partition-wide import attempt to discover that
    /// your own page's assets are missing is the same distance from the problem as the learner who
    /// finds out by clicking play. A satellite on the node itself is where a node's own state
    /// belongs, and it is what the node's activity views already render.</para>
    ///
    /// <para><b>Why success is written too.</b> A warning that cannot clear is a worse signal than
    /// none: once the transport problem is fixed the Space would keep claiming its assets are stale
    /// for ever, and the next reader would learn to ignore the ledger. Writing the green state is
    /// what makes the red one worth believing — and "assets in sync at T, N file(s)" is the record
    /// an author wants anyway.</para>
    ///
    /// <para>🚨 <b>Scoped to this source's own partition.</b> A sync aimed at a node in ANOTHER
    /// partition is the pathological case (a mis-declared source), and a ledger write there would
    /// route through the create pipeline's partition bootstrap — provisioning a schema for a
    /// partition nobody asked for, as a side effect of reporting an error. Those refusals are still
    /// carried in the outcome, the summary and the log; only the satellite is withheld.</para>
    ///
    /// <para>Best-effort throughout: observability must never break the import it observes, so a
    /// failed ledger write logs and the import continues.</para>
    /// </summary>
    private static IObservable<int> WriteContentSyncLedgers(
        IMessageHub hub, string partition, ContentSyncCount content, ILogger? logger)
    {
        var refused = content.Refused
            .Where(r => IsInPartition(r.NodePath, partition))
            .GroupBy(r => r.NodePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => (NodePath: g.Key, Reason: string.Join(" · ", g.Select(r => r.Reason).Distinct())))
            .ToArray();
        var refusedPaths = refused.Select(r => r.NodePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A node with BOTH a refused and a successful pass is stale — the refused half never landed —
        // so the refusal wins and the green entry is not written over it.
        var synced = content.Synced
            .Where(p => IsInPartition(p.NodePath, partition) && !refusedPaths.Contains(p.NodePath))
            .GroupBy(p => p.NodePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => (NodePath: g.Key, Written: g.Sum(p => p.Written)))
            .ToArray();

        if (refused.Length == 0 && synced.Length == 0)
            return Observable.Return(0);

        var writes = refused
            .Select(r => LedgerNode(r.NodePath, ActivityStatus.Warning,
                new LogMessage(
                        $"📦 CONTENT SYNC REFUSED — this node's assets are NOT in the mesh. {r.Reason}",
                        Microsoft.Extensions.Logging.LogLevel.Warning)
                    // The lead is the platform's; the refusal REASON is the content pipeline's own
                    // sentence and rides verbatim as {reason}.
                    .WithKey("activity.contentSync.refused", ("reason", r.Reason))))
            .Concat(synced.Select(p => LedgerNode(p.NodePath, ActivityStatus.Succeeded,
                new LogMessage(
                        $"✔ Content assets in sync — {p.Written} file(s) delivered.",
                        Microsoft.Extensions.Logging.LogLevel.Information)
                    .WithKey("activity.contentSync.inSync", ("count", p.Written)))))
            .Select(node => Upsert(hub, node)
                .Catch<int, Exception>(ex =>
                {
                    logger?.LogWarning(ex,
                        "[StaticRepoImport] {Partition}: content-sync ledger write for {Node} failed "
                        + "(best-effort; the refusal is still on the import activity and in the outcome).",
                        partition, node.MainNode);
                    return Observable.Return(0);
                }))
            .ToObservable()
            .MergeBounded(BatchSize)
            .Sum();

        return writes;

        MeshNode LedgerNode(string nodePath, ActivityStatus status, LogMessage message) =>
            new(ContentSyncLedgerId, $"{nodePath}/_Activity")
            {
                Name = $"Content sync ({nodePath})",
                NodeType = ActivityNodeType.NodeType,
                MainNode = nodePath,
                State = MeshNodeState.Active,
                Content = new ActivityLog(ActivityCategory.Import)
                {
                    Id = ContentSyncLedgerId,
                    HubPath = nodePath,
                    Status = status,
                    End = DateTime.UtcNow,
                    Messages = ImmutableList.Create(message),
                },
            };
    }

    /// <summary>
    /// The "ensuring the Space root" progress line, shared by the create and the refresh arm so the
    /// two cannot drift apart in either language (#3281).
    /// </summary>
    private static LogMessage EnsuringRootLine(string partition) =>
        new LogMessage($"Ensuring Space root {partition}…",
                Microsoft.Extensions.Logging.LogLevel.Information)
            .WithKey("activity.import.ensuringRoot", ("partition", partition));

    /// <summary>
    /// True when <paramref name="nodePath"/> lives in <paramref name="partition"/> — it IS the
    /// partition root, or it is under it. Path comparison only; no read.
    /// </summary>
    private static bool IsInPartition(string? nodePath, string partition)
        => !string.IsNullOrWhiteSpace(nodePath)
           && (string.Equals(nodePath, partition, StringComparison.OrdinalIgnoreCase)
               || nodePath.StartsWith(partition + "/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Parses the <c>{path → source-token}</c> map a prior import stored in the manifest node's
    /// <see cref="ActivityLog.ReturnValue"/>. Empty on absence / any parse failure → the next import is a
    /// full (non-incremental) import, never a wrong one.
    /// </summary>
    internal static ImmutableDictionary<string, string> ParseManifest(MeshNode? manifestNode, JsonSerializerOptions opts)
        => TryParseManifest(manifestNode, opts) ?? ImmutableDictionary<string, string>.Empty;

    /// <summary>
    /// 🚨 <b>The same parse, with the FAILURE kept (#4469, Copilot review).</b> Returns
    /// <see langword="null"/> when the node exists but its manifest could not be read — corrupt
    /// content, an unreadable <c>ReturnValue</c>, a materialization fault — and an (possibly empty)
    /// map when it genuinely was read.
    ///
    /// <para><see cref="ParseManifest"/> collapses the two on purpose: for the IMPORT, "could not
    /// read" and "nothing recorded" both mean the same thing — do a full, non-incremental pass,
    /// which is conservative in the right direction. For a READER of the refusal ledger they are
    /// opposite answers: an unreadable manifest reported as the determined-empty set would claim
    /// "this partition's import lost nothing" on the evidence of a parse failure, and would
    /// suppress the attribution at exactly the moment the bookkeeping is broken. Same parse, one
    /// implementation, so the two can never drift about what a manifest SAYS — only about what an
    /// unreadable one MEANS.</para>
    /// </summary>
    internal static ImmutableDictionary<string, string>? TryParseManifest(
        MeshNode? manifestNode, JsonSerializerOptions opts)
    {
        if (manifestNode is null) return ImmutableDictionary<string, string>.Empty;
        try
        {
            var log = manifestNode.ContentAs<ActivityLog>(opts);
            // 🚨 Content that would not materialize as an ActivityLog at all is a node we could NOT
            // READ, not one recording nothing — the degrade path ObjectAsExtensions exists for.
            if (log is null) return null;
            if (log.ReturnValue is not { } rv) return ImmutableDictionary<string, string>.Empty;
            var map = rv.Deserialize<Dictionary<string, string>>(opts);
            return map is null
                ? null
                : map.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the partition's per-node import manifest — an <c>_Activity</c> node whose
    /// <see cref="ActivityLog.ReturnValue"/> is the <c>{path → source-token}</c> map computed by
    /// <see cref="ComputeManifest"/>. Read back on the next import to upsert only the delta.
    /// Best-effort: a failed manifest write only makes the next import non-incremental, never
    /// incorrect.
    /// </summary>
    /// <param name="hub">The hub issuing the write.</param>
    /// <param name="partition">The partition whose manifest this is.</param>
    /// <param name="nodes">Every source node of this run, root included.</param>
    /// <param name="previous">The manifest this run read at its start.</param>
    /// <param name="prunedPaths">The paths this run DELETED (successful deletes only).</param>
    /// <param name="failures">The nodes this run could NOT write.</param>
    /// <param name="writtenPaths">The paths whose write the owner ACKNOWLEDGED.</param>
    /// <param name="opts">Serializer options for the source tokens.</param>
    /// <param name="logger">Optional logger.</param>
    private static IObservable<int> WriteManifest(
        IMessageHub hub, string partition, IReadOnlyList<MeshNode> nodes,
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyCollection<string> prunedPaths, IReadOnlyCollection<FailedImport> failures,
        IReadOnlyCollection<string> writtenPaths,
        JsonSerializerOptions opts, ILogger? logger)
    {
        var map = ComputeManifest(nodes, previous, prunedPaths, failures, writtenPaths, opts);
        var node = new MeshNode(ManifestId, $"{partition}/_Activity")
        {
            Name = $"Import manifest ({partition})",
            NodeType = ActivityNodeType.NodeType,
            MainNode = partition,
            State = MeshNodeState.Active,
            Content = new ActivityLog(ActivityCategory.Import)
            {
                Status = ActivityStatus.Succeeded,
                ReturnValue = JsonSerializer.SerializeToElement((IReadOnlyDictionary<string, string>)map, opts),
            },
        };

        return Upsert(hub, node)
            .Catch<int, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "[StaticRepoImport] {Partition}: manifest write failed (next import non-incremental).", partition);
                return Observable.Return(0);
            });
    }

    /// <summary>
    /// The per-node import manifest one run leaves behind: <c>{path → source-token}</c>, where an
    /// entry is a CLAIM that the mesh holds that token's content at that path — the next import
    /// skips a present node whose entry matches its source token, without looking at it.
    ///
    /// <para>🚨 <b>A RUN CLAIMS ONLY WHAT LANDED (issue #6628).</b> Per path, exactly one of:</para>
    /// <list type="bullet">
    ///   <item><b>Written</b> (<paramref name="writtenPaths"/> — the owner acknowledged the write):
    ///     the path's CURRENT source token. The only clause that records a new claim.</item>
    ///   <item><b>Refused deterministically</b> and not also written: a
    ///     <see cref="RefusedEntry"/> for the current token, so the next pass reports the refusal
    ///     instead of re-deriving it (#4459/#4456).</item>
    ///   <item><b>Failed retryably</b> and not also written: NO entry, which makes the next pass
    ///     look again.</item>
    ///   <item><b>Anything else</b> — skipped as unchanged, preserved by the two-way policy, skipped
    ///     as claimed, a blocked create, outside a git-diff scope, or a previously-owned path the
    ///     source no longer carries: the entry the PREVIOUS manifest had, or none. This run measured
    ///     nothing new about that path, so it repeats what the last run that did measure recorded.
    ///     <paramref name="prunedPaths"/> (successful deletes) are the only previous entries that
    ///     leave (policy <c>prune-requires-provenance</c>).</item>
    /// </list>
    ///
    /// <para>Until #6628 the map was built from the SOURCE and narrowed afterwards: a git-diff-scoped
    /// run kept the previous token for out-of-scope paths (#1326) and failures were carved out
    /// (#4459), but a FULL run claimed every source path that did not fail — including paths it
    /// preserved, skipped as claimed, or whose write was answered "already exists" without being
    /// applied. Each of those recorded the new token over the old content, and from then on every
    /// non-force import skipped the node: on memex.systemorph.com two Code nodes stayed on a
    /// day-old revision while their partitions reported "an earlier FULL import already recorded
    /// this exact content". Building the map from what landed makes that claim impossible to
    /// write, whichever way the write went missing; it also subsumes the #1326 scope carve-out,
    /// since an out-of-scope path is not written.</para>
    ///
    /// <para>Honest entries are what make the incremental skip safe without a read-back: an entry is
    /// only ever the token of a write the owner acknowledged, carried forward until a later
    /// acknowledged write or a prune replaces it.</para>
    /// </summary>
    /// <param name="nodes">Every source node of this run, root included.</param>
    /// <param name="previous">The manifest this run read at its start.</param>
    /// <param name="prunedPaths">The paths this run DELETED (successful deletes only).</param>
    /// <param name="failures">The nodes this run could NOT write, each with whether the refusal is a
    /// verdict about the bytes.</param>
    /// <param name="writtenPaths">The paths whose write the owner ACKNOWLEDGED. A source may carry
    /// duplicate entries for one path, so a path can appear here and in
    /// <paramref name="failures"/>; what landed wins.</param>
    /// <param name="opts">Serializer options for the source tokens.</param>
    /// <returns>The manifest to persist.</returns>
    internal static ImmutableDictionary<string, string> ComputeManifest(
        IReadOnlyList<MeshNode> nodes,
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyCollection<string> prunedPaths,
        IReadOnlyCollection<FailedImport> failures,
        IReadOnlyCollection<string> writtenPaths,
        JsonSerializerOptions opts)
    {
        // 🚨 The token comes from the SOURCE node, keyed by path (g.First() for a duplicated path,
        // the same choice the skip in Run makes when it compares).
        var sourceTokens = nodes
            .Where(n => !string.IsNullOrEmpty(n.Path))
            .GroupBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
            .ToImmutableDictionary(
                g => g.Key,
                g => PartitionSourceFingerprint.ComputeNodeToken(g.First(), opts),
                StringComparer.OrdinalIgnoreCase);
        var written = writtenPaths.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = prunedPaths.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

        // 1. What this run did not measure: the previous entry, minus what it deleted.
        var builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, token) in previous)
            if (!removed.Contains(path))
                builder[path] = token;

        // 2. What this run did not write. A deterministic refusal is remembered as one (#4459); a
        //    retryable failure leaves no entry, which is what makes the next pass look again.
        foreach (var failure in failures)
        {
            if (written.Contains(failure.NodePath)
                || !sourceTokens.TryGetValue(failure.NodePath, out var token))
                continue;
            if (failure.Deterministic)
                // WITH THE REASON (#4469): a later NodeType compile reads it to say why the file
                // defining a symbol is not in the mesh.
                builder[failure.NodePath] = RefusedEntry(token, failure.Reason);
            else
                builder.Remove(failure.NodePath);
        }

        // 3. What this run WROTE — the only new claims, and the last word.
        foreach (var path in written)
            if (sourceTokens.TryGetValue(path, out var token))
                builder[path] = token;

        return builder.ToImmutable();
    }

    /// <summary>
    /// Counts the WRITE REQUESTS one import posts — the round-trip count reported as
    /// <see cref="StaticRepoImportResult.WriteRequests"/>. A mutable box rather than a returned value
    /// because the writes fan out across stages, chunks and the per-node fallbacks, and the number has
    /// to survive every one of those paths (including a batch that was refused and re-run node by
    /// node). Incremented at SUBSCRIBE, so it counts requests actually issued, never merely planned.
    /// </summary>
    private sealed class WriteTally
    {
        /// <summary>Write requests issued so far. Written via <see cref="Interlocked"/>.</summary>
        public int Requests;
    }

    /// <summary>
    /// What the content-addressed import marker records about the pass that wrote it (#3146),
    /// carried in <c>ActivityLog.ReturnValue</c>. Structured on purpose: the skip decision reads it,
    /// and a decision that parsed the summary text would silently start re-importing forever the
    /// first time somebody re-worded a log line.
    /// </summary>
    /// <param name="Outcome">The <c>StaticRepoImportResult.Outcome</c> of that pass.</param>
    private sealed record ImportMarkerVerdict(
        // 🚨 PINNED, not left to the serializer's naming policy. The reader matches this name to
        // decide whether to re-import, and the first version silently never matched: written by the
        // default policy it is "Outcome", and the reader looked for "outcome" — so the skip never
        // fired and the loop this fixes stayed exactly as it was, with every test green except the
        // one that measured the second pass.
        [property: System.Text.Json.Serialization.JsonPropertyName("outcome")]
        string Outcome)
    {
        /// <summary>
        /// 🚨 <b>Issue #3589 — how many live nodes the run KEPT BACK</b>
        /// (<see cref="StaticRepoImportResult.Preserved"/>): kept-not-overwritten plus
        /// kept-not-pruned. Zero is the marker's licence to skip; anything else says the run left
        /// the partition unequal to the content this marker's id names.
        ///
        /// <para>🚨 NULLABLE ON PURPOSE. <c>null</c> means the marker was written before this field
        /// existed (2026-09-08) and nothing recorded whether that run converged — <b>UNKNOWN, never
        /// zero</b>. That distinction is the whole fix: reading an absent field as zero is the
        /// fail-open that let a run which had just preserved five deleted files hand the next run a
        /// green light.</para>
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("preserved")]
        public int? Preserved { get; init; }

        /// <summary>
        /// 🚨 <b>Issue #3589 / #3614.</b> True when the run could not ask the prune's question —
        /// the source listing came back incomplete, so nothing was removed and nothing could be.
        /// A run that pruned nothing BECAUSE IT COULD NOT LOOK has not converged either, and must
        /// not licence a skip that would make the refusal permanent at this fingerprint.
        /// </summary>
        [System.Text.Json.Serialization.JsonPropertyName("pruneRefused")]
        public bool PruneRefused { get; init; }
    }

    /// <summary>
    /// ONE source node's contribution to the upsert phase's tally: the counters, the path it wrote or
    /// could not create, and the per-file activity line that rides along to the phase's single
    /// <c>AppendLogs</c> (written per item it is O(n²) — see the phase-log note at the call site).
    /// </summary>
    /// <param name="Imported">1 when the node was written, else 0.</param>
    /// <param name="Failed">1 when the write was attempted and faulted, else 0.</param>
    /// <param name="FailedDeterministic">1 when that fault was a CONTENT verdict — a rule this node
    /// breaks, which the same bytes will break again at the same fingerprint forever (#3146) — else
    /// 0. Always accompanied by <c>Failed: 1</c>; the pair is what separates "retry cannot help"
    /// from "the store blipped".</param>
    /// <param name="Preserved">1 when a server-newer copy was kept, else 0.</param>
    /// <param name="Claimed">1 when a claim declined the node, else 0.</param>
    /// <param name="Written">The path that landed, or <c>null</c>.</param>
    /// <param name="Blocked">The path that can never be created, or <c>null</c>.</param>
    /// <param name="Failure">The path that did NOT land and why, or <c>null</c> — always present
    /// when <c>Failed: 1</c>, so the caller can NAME what is missing instead of counting it
    /// (#4459/#4456).</param>
    /// <param name="Log">The activity line this item contributes, or <c>null</c>.</param>
    private readonly record struct ImportItem(
        int Imported = 0,
        int Failed = 0,
        int FailedDeterministic = 0,
        int Preserved = 0,
        int Claimed = 0,
        string? Written = null,
        string? Blocked = null,
        FailedImport? Failure = null,
        LogMessage? Log = null);

    /// <summary>
    /// The outcome a prior pass recorded on the marker, or <c>null</c> when it recorded none (every
    /// marker written before #3146, and every scoped run). Tolerant by construction: an unreadable
    /// or absent verdict answers null, which re-imports — the safe direction.
    /// </summary>
    /// <param name="log">The marker's activity log.</param>
    /// <returns>The recorded outcome string, or <c>null</c>.</returns>
    private static string? MarkerOutcome(ActivityLog log)
    {
        if (log.ReturnValue is not { } value)
            return null;
        try
        {
            return value.ValueKind == System.Text.Json.JsonValueKind.Object
                   && value.TryGetProperty("outcome", out var outcome)
                   && outcome.ValueKind == System.Text.Json.JsonValueKind.String
                ? outcome.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 🚨 <b>Issue #3589 — did the run that wrote this marker CONVERGE the partition to the content
    /// the marker's id names?</b> Only then is the marker a licence to answer <c>Skipped</c> without
    /// reading the partition.
    ///
    /// <para>Reads the two facts the run recorded: <see cref="ImportMarkerVerdict.Preserved"/> (live
    /// nodes it kept back — from an overwrite or from the prune) and
    /// <see cref="ImportMarkerVerdict.PruneRefused"/> (the prune could not run at all). Converged
    /// means kept nothing back and the prune was able to look.</para>
    ///
    /// <para>🚨 <b>ABSENT ⇒ FALSE, and that is the point.</b> A marker with no <c>preserved</c>
    /// field predates 2026-09-08: nothing recorded whether that run converged, so the honest answer
    /// is UNKNOWN and the safe reading of UNKNOWN is "look again". Every partition already carrying
    /// the residue this fixes is in exactly that state, and this is the branch that retires it —
    /// one re-import, which at an unchanged fingerprint writes nothing (the per-node manifest
    /// matches) and then stamps a real verdict, after which the skip is free again.</para>
    ///
    /// <para>Pure and total: an unreadable, non-object or non-numeric verdict answers <c>false</c>,
    /// never throws.</para>
    /// </summary>
    /// <param name="log">The marker's activity log.</param>
    /// <returns><c>true</c> only when the run recorded that it converged.</returns>
    private static bool MarkerConverged(ActivityLog log)
    {
        if (log.ReturnValue is not { } value)
            return false;
        try
        {
            if (value.ValueKind != System.Text.Json.JsonValueKind.Object
                || !value.TryGetProperty("preserved", out var preserved)
                || preserved.ValueKind != System.Text.Json.JsonValueKind.Number
                || !preserved.TryGetInt32(out var keptBack))
                return false;
            var pruneRefused = value.TryGetProperty("pruneRefused", out var refused)
                               && refused.ValueKind == System.Text.Json.JsonValueKind.True;
            return keptBack == 0 && !pruneRefused;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 🚨 TRUE when an upsert fault is a verdict about the CONTENT rather than about the moment
    /// (#3146) — a rule these bytes break, which they will break identically on every later pass
    /// while the fingerprint is unchanged.
    ///
    /// <para>The distinction is the whole fix. The marker is content-addressed, so a re-run at the
    /// same fingerprint re-reads the same nodes and re-derives the same verdict: re-running is only
    /// meaningful when something OUTSIDE the content could have changed. memex-cloud measured the
    /// cost of not making it — 19 full passes in 3 h, each ≈425 identical
    /// <c>InvalidOperationException</c>s ("A 'Space' owns its partition, so it must be top-level",
    /// "NodeType 'Northwind/Article' is not registered") plus a NodeType compile storm, on a portal
    /// already at 8/8 replicas.</para>
    ///
    /// <para>🚨 It is deliberately a SHORT allow-list of verdict-shaped faults, and everything else
    /// — a store blip, an owner that did not answer, a hub going down mid-import — stays retryable.
    /// Getting that backwards is the far worse failure: it is #3101 again, a partition frozen out of
    /// the mesh by a marker nobody re-examines. Unknown means retryable.</para>
    /// </summary>
    /// <param name="exception">The fault the upsert raised.</param>
    /// <returns><c>true</c> only when re-running at the same fingerprint provably cannot help.</returns>
    private static bool IsContentVerdict(Exception? exception)
    {
        // 🚨 The verdict is the owner's STRUCTURED reason, never the exception type. `Upsert` wraps
        // every failed CreateOrUpdateNodeResponse in one InvalidOperationException, and what sits
        // behind it is not alike: ValidationFailed is a rule these bytes break, while Unknown covers
        // "Persistence read failed: …" and "Inner CreateNode faulted: …" — a store briefly
        // unreachable. An earlier draft of this classifier keyed on the exception TYPE and therefore
        // called both deterministic, which would have marked a transient store fault final and
        // skipped that partition until its content changed: #3101's freeze, reintroduced by the fix
        // for #3146. Caught in review before it merged.
        // A rule about these bytes: the same content re-read at the same fingerprint breaks it
        // again. InvalidNodeType is the sample tree's "NodeType 'Northwind/Article' is not
        // registered"; InvalidPath is "A 'Space' owns its partition, so it must be top-level";
        // ValidationFailed is a registered INodeValidator refusing; Unauthorized is RLS, which a
        // re-import cannot talk its way past either.
        //
        // 🚨 Unknown is deliberately absent — it is where every unclassified infrastructure fault
        // lands ("Persistence read failed: …", "Inner CreateNode faulted: …"), and it MUST stay
        // retryable. PatchFailed is absent too: it can be a genuine content conflict, but equally a
        // lost race with a concurrent writer, and the safe direction for an ambiguous reason is to
        // re-import.
        return ExceptionChain.Contains(exception, static e =>
            e is UpsertRefusedException
            {
                Reason: NodeUpsertRejectionReason.InvalidPath
                    or NodeUpsertRejectionReason.InvalidNodeType
                    or NodeUpsertRejectionReason.ValidationFailed
                    or NodeUpsertRejectionReason.Unauthorized
            });
    }

    /// <summary>
    /// Writes ONE node through the canonical per-node upsert verb, isolated.
    ///
    /// <para>🚨 Per-FILE isolation. A single node's upsert faulting (bad content, a validator reject, a
    /// transient owner timeout) must NOT abort the whole partition import — the first failure used to
    /// propagate through <c>Merge</c> and kill every remaining node. So the fault is caught here: the
    /// exact path is logged AND a per-file ⚠ line is appended to the import activity (so the failure is
    /// diagnosable from the activity log after the fact), and it counts as a <c>Failed</c>. The Failed
    /// tally drives the terminal Warning status — the activity never reports a green Succeeded while
    /// hiding failures.</para>
    /// </summary>
    /// <param name="hub">The hub issuing the write.</param>
    /// <param name="partition">The partition being imported, for the log lines.</param>
    /// <param name="node">The materialized source node.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="tally">The round-trip counter this import reports back.</param>
    /// <param name="allowUnresolvableNodeType">🚨 The import ordering escape hatch, and the ONLY
    /// place in the fleet that sets it — see
    /// <see cref="CreateOrUpdateNodeRequest.AllowUnresolvableNodeType"/>. Decided in the stage loop,
    /// only for a node that ALREADY EXISTS whose NodeType this pass provably cannot put in place
    /// first, and always accompanied by <paramref name="extraLog"/>.</param>
    /// <param name="extraLog">A line that rides along with a SUCCESSFUL write — the ⚠ that names a
    /// node written with a NodeType which does not resolve yet. Batched into the phase log with
    /// every other per-file line, never written per item (O(n²) — see the phase-level AppendLogs).</param>
    private static IObservable<ImportItem> WriteOne(
        IMessageHub hub, string partition, MeshNode node, ILogger? logger, WriteTally tally,
        bool allowUnresolvableNodeType = false, LogMessage? extraLog = null) =>
        Observable.Defer(() =>
        {
            Interlocked.Increment(ref tally.Requests);
            return Upsert(hub, node, allowUnresolvableNodeType);
        })
            // 🚨 #6628 — only an ACKNOWLEDGED write is a written path. An "already exists" answer
            // applied nothing, so it is a not-landed, retryable outcome (the manifest keeps no claim
            // for it and the run is not Converged), never a write.
            .Select(acknowledged => acknowledged > 0
                ? new ImportItem(Imported: 1, Written: node.Path, Log: extraLog)
                : NotApplied(partition, node.Path!, logger))
            .Catch<ImportItem, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "[StaticRepoImport] {Partition}: upsert of {Path} failed (continuing).",
                    partition, node.Path);
                var deterministic = IsContentVerdict(ex);
                return Observable.Return(new ImportItem(
                    Failed: 1,
                    FailedDeterministic: deterministic ? 1 : 0,
                    Failure: new FailedImport(node.Path!, ex.Message, deterministic),
                    Log: new LogMessage(
                        $"⚠ Failed to import {node.Path}: {ex.Message}",
                        Microsoft.Extensions.Logging.LogLevel.Warning)
                        .WithKey("activity.import.itemFailed",
                            ("path", node.Path), ("error", ex.Message))));
            });

    /// <summary>
    /// The item for an upsert the owner answered WITHOUT applying it ("already exists", see
    /// <see cref="AcknowledgedWrites"/>): a retryable failure, named on the activity like any other
    /// node that did not land. Retryable, never deterministic — the same bytes are expected to land
    /// on the next pass, which is exactly what leaving no manifest claim for the path makes happen.
    /// </summary>
    /// <param name="partition">The partition being imported, for the log line.</param>
    /// <param name="path">The node path whose write was not applied.</param>
    /// <param name="logger">Optional logger.</param>
    private static ImportItem NotApplied(string partition, string path, ILogger? logger)
    {
        const string reason =
            "the owner answered 'already exists' and acknowledged no write, so the mesh may still hold "
            + "the previous content at this path";
        logger?.LogWarning(
            "[StaticRepoImport] {Partition}: upsert of {Path} was NOT applied ({Reason}) — not claimed "
            + "in the import manifest, so the next pass writes it again.",
            partition, path, reason);
        return new ImportItem(
            Failed: 1,
            Failure: new FailedImport(path, reason, false),
            Log: new LogMessage(
                    $"⚠ Failed to import {path}: {reason}",
                    Microsoft.Extensions.Logging.LogLevel.Warning)
                .WithKey("activity.import.itemFailed", ("path", path), ("error", reason)));
    }

    /// <summary>
    /// Writes a chunk of plain CREATES as ONE <see cref="CreateNodesRequest"/> — the bulk sibling of the
    /// singular create, running the identical pipeline (partition bootstrap once per partition, every
    /// validator including RLS for every node, the type-existence probe, then ONE
    /// <c>IStorageAdapter.WriteMany</c> and the post-creation handlers). This is the canonical mesh verb
    /// addressed to a list, NOT a direct storage write: the importer never reaches past the hub.
    ///
    /// <para>🚨 Two fallbacks, and both exist so that BATCHING CANNOT COST THE IMPORT ITS PER-FILE
    /// REPORTING:</para>
    /// <list type="number">
    ///   <item><b>A refused (or faulted) batch is re-run one node at a time.</b> The bulk verb is
    ///     validate-all-then-write — one offender refuses the whole request and can name at most one
    ///     path — while the import's contract is the opposite: every other node still has to land, and
    ///     the one that did not has to be NAMED in the activity log. Re-running attributes the failure
    ///     to the file that caused it and lands everything else, exactly as before batching. The cost is
    ///     paid only on the failing path.</item>
    ///   <item><b>A path the batch did NOT create falls through to the per-node upsert.</b> The importer
    ///     chose this chunk from an eventually-consistent snapshot, so "absent" can be stale; the bulk
    ///     verb re-reads authoritatively and reports such paths in <see cref="CreateNodesResponse.Existing"/>
    ///     rather than overwriting them. Those are UPDATES, and an update routes through the owning
    ///     per-node hub's stream — which is precisely what <see cref="Upsert"/> does. Dropping them here
    ///     would silently fail to apply a changed node.</item>
    /// </list>
    /// </summary>
    private static IObservable<ImportItem> WriteBulk(
        IMessageHub hub, string partition, IReadOnlyList<MeshNode> chunk, ILogger? logger, WriteTally tally)
    {
        if (chunk.Count == 0)
            return Observable.Empty<ImportItem>();
        // One node is not a batch: the singular verb reports its own failure without a second pass.
        if (chunk.Count == 1)
            return WriteOne(hub, partition, chunk[0], logger, tally);

        IObservable<ImportItem> PerNode(IEnumerable<MeshNode> nodes) =>
            nodes.Select(n => WriteOne(hub, partition, n, logger, tally)).ToObservable().MergeBounded(BatchSize);

        return Observable.Defer(() =>
            {
                Interlocked.Increment(ref tally.Requests);
                // Off-router issuing (#1140). This request is TARGET-LESS, so the hub it is posted
                // on both SENDS it and EXECUTES it. For a caller holding the DI-injected root hub
                // — which the importers do — that is a bulk create running on the ROUTER's action
                // block, the exact case the ROUTER_TRAFFIC line names ("import hub for bulk
                // imports"). NodeOperationIssuingHub is the identity function for every other
                // caller, so a portal/session/import-hub importer is byte-for-byte unchanged.
                return AsSystem(hub, () => hub.NodeOperationIssuingHub()
                    .Observe<CreateNodesResponse>(
                        new CreateNodesRequest(chunk.ToImmutableList())));
            })
            .FirstAsync()
            .Select(d => d.Message)
            // A transport fault says nothing about WHICH node is at fault, so it takes the same
            // per-node re-run a refusal does rather than failing the whole chunk unattributed.
            .Catch<CreateNodesResponse, Exception>(ex =>
            {
                logger?.LogWarning(ex,
                    "[StaticRepoImport] {Partition}: bulk create of {Count} node(s) FAULTED.",
                    partition, chunk.Count);
                return Observable.Return(CreateNodesResponse.Fail(ex.Message));
            })
            .SelectMany(response =>
            {
                if (!response.Success)
                {
                    logger?.LogInformation(
                        "[StaticRepoImport] {Partition}: bulk create of {Count} node(s) was refused "
                        + "({Error}{FailedPath}) — re-running the batch one node at a time so the "
                        + "failure is attributed to the node that caused it.",
                        partition, chunk.Count, response.Error,
                        response.FailedPath is null ? "" : $" at {response.FailedPath}");
                    return PerNode(chunk);
                }

                var created = response.Created
                    .Select(n => n.Path)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var landed = chunk
                    .Where(n => created.Contains(n.Path))
                    .Select(n => new ImportItem(Imported: 1, Written: n.Path))
                    .ToObservable();
                var leftOver = chunk.Where(n => !created.Contains(n.Path)).ToList();
                if (leftOver.Count == 0)
                    return landed;
                logger?.LogDebug(
                    "[StaticRepoImport] {Partition}: {Count} of {Total} node(s) in a bulk create already "
                    + "existed — applying them as updates through the per-node verb.",
                    partition, leftOver.Count, chunk.Count);
                return landed.Concat(PerNode(leftOver));
            });
    }

    /// <summary>
    /// Upsert a node through the SINGLE canonical verb <see cref="CreateOrUpdateNodeRequest"/> — the
    /// same path <c>NodeCopyHelper</c> uses. The handler creates the node when absent and updates it
    /// when present (the owner re-stamps Version), running the full pipeline (prerender, embedding,
    /// satellite + access). This is the documented step 4 of the static-repo import (see
    /// StaticRepoImport.md) — NOT a hand-rolled CreateNode/stream-Overwrite split. Returns 1.
    /// </summary>
    /// <param name="hub">The hub issuing the upsert.</param>
    /// <param name="node">The materialized source node to write.</param>
    /// <param name="allowUnresolvableNodeType">🚨 The import ordering escape hatch, and the ONLY
    /// place in the fleet that sets it. See
    /// <see cref="CreateOrUpdateNodeRequest.AllowUnresolvableNodeType"/> and <see cref="WriteOne"/>,
    /// which grants it only for a node that ALREADY EXISTS whose NodeType this pass provably cannot
    /// put in place first — and names it in the import activity when it does.</param>
    private static IObservable<int> Upsert(
        IMessageHub hub, MeshNode node, bool allowUnresolvableNodeType = false) =>
        // Off-router issuing (#1140) — same reasoning as WriteBulk: target-less, so the posting hub
        // executes it, and the importer's hub may be the root mesh hub (the ROUTER).
        AsSystem(hub, () => hub.NodeOperationIssuingHub()
            .Observe<CreateOrUpdateNodeResponse>(
                new CreateOrUpdateNodeRequest(node)
                {
                    AllowUnresolvableNodeType = allowUnresolvableNodeType,
                }))
            .FirstAsync()
            .Select(d => d.Message)
            .SelectMany(resp => AcknowledgedWrites(resp) is { } written
                ? Observable.Return(written)
                : Observable.Throw<int>(new UpsertRefusedException(
                    $"Upsert of '{node.Path}' failed: {resp.Error}",
                    resp.RejectionReason ?? NodeUpsertRejectionReason.Unknown)));

    /// <summary>
    /// What one <see cref="CreateOrUpdateNodeResponse"/> lets the importer CLAIM: <c>1</c> when the
    /// owner acknowledged the write (a node came back), <c>0</c> when it answered "already exists" —
    /// the node is present, which is all a caller like <see cref="EnsureRoot"/> needs, but NOTHING was
    /// applied, so the content at that path is whatever it was before — and <see langword="null"/>
    /// for any other refusal (the caller faults).
    ///
    /// <para>🚨 Issue #6628. "Already exists" used to answer <c>1</c>, the same as a write, because the
    /// upsert's callers only needed presence. The per-node import manifest needs more than presence:
    /// it records "the mesh holds THIS source token at this path", and the next import SKIPS a node
    /// whose token matches. A response that applied nothing, counted as written, put the new token
    /// in the manifest over the old content — and from then on every non-force import declined to
    /// look at that node again. Presence and acknowledgement are different facts; this keeps them
    /// apart.</para>
    /// </summary>
    /// <param name="response">The owner's answer to the upsert.</param>
    /// <returns><c>1</c> written, <c>0</c> present but not written, <see langword="null"/> refused.</returns>
    internal static int? AcknowledgedWrites(CreateOrUpdateNodeResponse response) =>
        response.Success
            ? 1
            : response.Error?.Contains("already exists", StringComparison.OrdinalIgnoreCase) == true
                ? 0
                : null;

    /// <summary>
    /// An upsert the owner REFUSED, carrying the structured
    /// <see cref="NodeUpsertRejectionReason"/> the response gave — so a caller can tell a verdict
    /// about the bytes from a verdict about the moment (#3146).
    ///
    /// <para>🚨 Without the reason there is nothing to classify on. <c>Upsert</c> wraps EVERY failed
    /// <c>CreateOrUpdateNodeResponse</c> in one exception type, and the reasons behind it are not
    /// alike at all: <c>ValidationFailed</c> is a rule these bytes break, while <c>Unknown</c> covers
    /// "Persistence read failed: …" and "Inner CreateNode faulted: …" — a store that was briefly
    /// unreachable. Reading the exception TYPE cannot separate them, and treating the pair as one is
    /// how "unknown means retryable" stops being true.</para>
    ///
    /// <para>Derives from <see cref="InvalidOperationException"/>, which is what this already was, so
    /// existing handling is unchanged.</para>
    /// </summary>
    /// <param name="message">The refusal message, unchanged from before.</param>
    /// <param name="reason">The owner's structured rejection reason.</param>
    internal sealed class UpsertRefusedException(string message, NodeUpsertRejectionReason reason)
        : InvalidOperationException(message)
    {
        /// <summary>Why the owner refused.</summary>
        public NodeUpsertRejectionReason Reason { get; } = reason;
    }
}
