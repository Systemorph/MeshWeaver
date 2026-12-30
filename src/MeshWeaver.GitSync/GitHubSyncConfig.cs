using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json.Serialization;

using MeshWeaver.Messaging;

namespace MeshWeaver.GitSync;

/// <summary>
/// One GitHub sync source of a Space, stored as a MeshNode at <c>{spaceId}/_GitSync</c>
/// (the primary source) or <c>{spaceId}/_GitSync/{sourceId}</c> (each additional source).
/// Holds the repository the Space syncs with and the allowed <see cref="Direction"/> —
/// NOT a secret (the per-user OAuth credential lives separately at
/// <c>{userId}/_Provider/GitHub</c> and is never serialized into exported content).
/// Editable by Space admins.
///
/// <para>This record IS the editor: the GitHub Sync settings tab renders it through the
/// standard mesh-node editor (the same data-bound, <c>stream.Update</c>-persisting editor every
/// node uses), so these attributes drive the generated controls. The last-sync fields are written
/// by the sync operation and shown read-only — <see cref="BrowsableAttribute"/> hides them from
/// the editable form.</para>
/// </summary>
public record GitHubSyncConfig
{
    /// <summary>The target repository URL, e.g. <c>https://github.com/owner/repo</c>.</summary>
    [Description("Repository URL")]
    [Translation("de", "Repository-URL")]
    public string? RepositoryUrl { get; init; }

    /// <summary>The branch to commit to. Defaults to <c>main</c>.</summary>
    [Description("Branch")]
    [Translation("de", "Branch")]
    public string Branch { get; init; } = "main";

    /// <summary>
    /// Optional path prefix inside the repo to mirror the Space subtree into
    /// (e.g. <c>content</c>). Empty → the repository root. Mirror semantics apply
    /// only within this subdirectory; files elsewhere in the repo are untouched.
    /// </summary>
    [Description("Subdirectory (optional — blank = repository root)")]
    [Translation("de", "Unterverzeichnis (optional — leer = Repository-Wurzel)")]
    public string? Subdirectory { get; init; }

    /// <summary>
    /// The direction this source is allowed to sync in: bidirectional (default), export-only
    /// (mesh → repo — imports rejected) or import-only (repo → mesh — exports rejected).
    /// Enforced by <see cref="GitHubSyncService"/> on every sync operation.
    /// </summary>
    [Description("Sync direction")]
    [Translation("de", "Synchronisierungsrichtung")]
    public SyncDirection Direction { get; init; } = SyncDirection.Bidirectional;

    /// <summary>
    /// Two-way conflict resolution on <b>import</b> ("Update to latest"). When true, an update
    /// NEVER overwrites (or prunes) a node that was changed on the server SINCE THE LAST SYNC —
    /// the server copy is preserved and carried back to GitHub on the next commit ("newer on the
    /// server wins → GitHub"). When false (the default) import is git-first: the repo overwrites
    /// the live node, which silently loses local edits made between syncs. A <b>forced</b> update
    /// (<c>force: true</c>) overrides this and overwrites regardless — the escape hatch for
    /// deliberately discarding local changes back to the repo state.
    ///
    /// <para>"Since the last sync" is measured against <see cref="LastSyncedAt"/>: a node whose
    /// <c>MeshNode.LastModified</c> is newer than the last recorded sync counts as a local
    /// edit. Only takes effect once a first sync has recorded that timestamp.</para>
    /// </summary>
    [Description("Two-way (don't overwrite nodes changed on the server since the last sync — commit them back instead)")]
    [Translation("de", "Zweiweg (Nodes, die seit der letzten Synchronisierung auf dem Server geändert wurden, nicht überschreiben — stattdessen zurück committen)")]
    public bool TwoWay { get; init; }

    /// <summary>Create <see cref="Branch"/> if it does not exist yet. Default true.
    ///
    /// <para>🚨 <see cref="JsonIgnoreCondition.Never"/> is REQUIRED, not decoration. The hub
    /// serializer runs <c>DefaultIgnoreCondition = WhenWritingDefault</c>, which compares against
    /// <c>default(bool)</c> — i.e. <c>false</c>. A property whose initializer is <c>true</c>
    /// therefore has its <c>false</c> OMITTED on write, and the initializer puts <c>true</c> back on
    /// read: unticking this in the settings tab silently re-ticked itself, and an unattended
    /// provisioning could not express "never create anything in this repo" at all.</para>
    /// </summary>
    [Description("Create the branch if it doesn't exist")]
    [Translation("de", "Branch anlegen, falls er nicht existiert")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool CreateBranchIfMissing { get; init; } = true;

    /// <summary>Create the repository (private) if it does not exist yet. Default true.
    /// <see cref="JsonIgnoreCondition.Never"/> for the same reason as
    /// <see cref="CreateBranchIfMissing"/> — a <c>= true</c> bool cannot otherwise persist a
    /// <c>false</c>.</summary>
    [Description("Create the repository (private) if it doesn't exist")]
    [Translation("de", "Repository (privat) anlegen, falls es nicht existiert")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool CreateRepoIfMissing { get; init; } = true;

    /// <summary>
    /// Gitignore-style patterns for paths (relative to the Space root) that do NOT sync — neither
    /// exported to the repo nor imported from it. Unset → <see cref="SyncIgnore.Default"/>
    /// (<c>Release/</c>: the compile pipeline's release-request bookkeeping, one node per
    /// recompile, forever). Set to an empty list to sync everything; <c>!pattern</c> re-includes
    /// (last match wins); <c>*</c>/<c>**</c>/<c>?</c> globs as in <c>.gitignore</c>.
    /// </summary>
    [Description("Ignore patterns (gitignore-style, relative to the Space root; unset = default: Release/)")]
    [Translation("de", "Ignorier-Muster (gitignore-Stil, relativ zur Space-Wurzel; leer = Standard: Release/)")]
    [JsonConverter(typeof(IgnorePatternsJsonConverter))]
    public string[]? Ignore { get; init; }

    /// <summary>
    /// The two-way CONFLICT HORIZON: when a sync operation last actually RECONCILED mesh and repo —
    /// a commit/export, or an import that landed cleanly with nothing preserved. A node whose
    /// <c>LastModified</c> is newer than this counts as a pending server-side change and is
    /// protected from overwrite (<see cref="TwoWay"/>) and from the prune
    /// (<see cref="SyncDirection.Bidirectional"/>). 🚨 Deliberately NOT advanced by a no-op update
    /// (unchanged content fingerprint) nor by an import that preserved server-newer nodes — either
    /// would move the horizon past pending uncommitted changes and disarm the protection, so a later
    /// push would prune them (issues #675/#677). "Have we seen the commit?" is
    /// <see cref="LastSyncCommitSha"/>, not this field. Set by the sync operation; not user-editable.
    ///
    /// <para>🚨 <b>This is NOT "when did this source last sync", and must never be read — or
    /// labelled — as if it were</b> (issue #3581). The three suppressions above are deliberate and
    /// load-bearing, so a source that syncs every day can legitimately carry a horizon months old:
    /// measured 2026-09-07, <c>Edu/_GitSync</c> read <c>lastSyncedAt</c> 2026-07-11 on memex and
    /// 2026-08-07 on memex-cloud while both carried a <c>lastSyncCommitSha</c> from that morning.
    /// Neither field was wrong; the settings tab rendered the pair as ONE event and so reported a
    /// contradiction. "When did a sync last run here, and what came of it" is
    /// <see cref="LastSyncAttemptAt"/> + <see cref="LastSyncOutcome"/>.</para>
    /// </summary>
    [Browsable(false)]
    public DateTimeOffset? LastSyncedAt { get; init; }

    /// <summary>
    /// The last commit this source has seen/synced — the "up to date?" comparison
    /// (<see cref="GitHubSyncService.AskBranchState"/>) and the base for the git-diff import scope.
    /// Unlike <see cref="LastSyncedAt"/> it is safe to advance on a NO-OP update: it records "the
    /// repo content at this commit is what the mesh already imported", not "we reconciled at this
    /// moment" — so a repo commit touching no node files does not leave the Space forever "behind"
    /// (issue #677). Set by the sync operation; not user-editable.
    /// </summary>
    [Browsable(false)]
    public string? LastSyncCommitSha { get; init; }

    /// <summary>
    /// 🚨 <b>The commit whose whole tree the mesh holds although <see cref="LastSyncCommitSha"/> stays
    /// behind it</b> (#9390) — written only when the ONE thing an import left undone is a NodeType
    /// retirement held for its remaining instances
    /// (<c>StaticRepoImportResult.HeldNodeTypePaths</c>). Every node that commit carries landed; the
    /// mesh merely still has a type the commit dropped.
    ///
    /// <para>The baseline must stay behind (the next diff has to offer the retirement again), and that
    /// can last for months: until an operator retypes the instances. Anything that asked the baseline
    /// "what content is here?" was answered with the tree from before the retirement — the combo gate
    /// verified a Space at a three-month-old commit and read its long-replaced dependency
    /// ranges as Red. This field answers that question; <see cref="LastSyncCommitSha"/> keeps
    /// answering "from where does the next diff start?".</para>
    ///
    /// <para>Null whenever the baseline itself names the content, and whenever an attempt left
    /// something else undone, because then no single commit describes the mesh. Read it through
    /// <see cref="ContentCommitSha"/>. Set by the sync operation; not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public string? LastContentCommitSha { get; init; }

    /// <summary>
    /// 🚨 <b>The commit an import last BEGAN to write into the mesh</b>, stamped before its first write
    /// (MeshWeaver#10258). <see cref="LastSyncCommitSha"/> says what landed whole; an import that failed
    /// part of the way, held something back, or died with its process leaves newer content behind that
    /// baseline. When the newest commit is held for its platform floor, an older one is imported only if
    /// it contains this commit as well as the baseline, so that content is never replaced by older content.
    /// Null on a source no import has written since the field exists. Set by the sync operation; not
    /// user-editable.
    /// </summary>
    [Browsable(false)]
    public string? LastWriteCommitSha { get; init; }

    /// <summary>The commit that describes the content this source put into the mesh:
    /// <see cref="LastContentCommitSha"/> when a held retirement keeps the baseline behind, else
    /// <see cref="LastSyncCommitSha"/>.</summary>
    [JsonIgnore]
    [Browsable(false)]
    public string? ContentCommitSha =>
        string.IsNullOrWhiteSpace(LastContentCommitSha) ? LastSyncCommitSha : LastContentCommitSha;

    /// <summary>
    /// 🚨 <b>The RECENCY field: when a sync operation last RAN on this source to a verdict.</b>
    /// Stamped by EVERY conclusion — including the ones that deliberately advance nothing else (a
    /// fingerprint-matched no-op, a two-way import that preserved server-newer nodes, an import
    /// that landed nothing). It answers the first question of every "why is this partition
    /// compiling instead of adopting" investigation, which before issue #3581 could only be
    /// answered by comparing the node's own <c>lastModified</c> against pair tags in a container
    /// registry — and <c>lastModified</c> is not that clock either, since
    /// <c>stream.Update</c> does not re-stamp it.
    ///
    /// <para>🚨 Deliberately SEPARATE from <see cref="LastSyncedAt"/>, and the one change that must
    /// never be made is to fold them together: the horizon would then advance on exactly the
    /// outcomes that suppress it today, moving past pending uncommitted server changes, disarming
    /// the two-way protection and letting a later push prune them (issues #675 / #677 / #2229
    /// item C). One field cannot be both "the last instant we reconciled" and "the last instant we
    /// tried".</para>
    ///
    /// <para>Set by the sync operation; not user-editable. Absent on a source that has never
    /// synced, and on one whose last sync predates this field.</para>
    /// </summary>
    [Browsable(false)]
    public DateTimeOffset? LastSyncAttemptAt { get; init; }

    /// <summary>
    /// What the run recorded at <see cref="LastSyncAttemptAt"/>: the importer's own outcome literal
    /// (<c>Imported</c>, <c>ImportedWithErrors</c>, <c>Skipped</c>, <c>Failed</c>) for an import, or
    /// <c>Committed</c> for an export. A WIRE value, not display text — the settings tab localizes
    /// it for the viewer, and nothing branches on it (the baseline decision is
    /// <c>GitHubSyncService.MayAdvanceBaseline</c>'s, taken off the structured result).
    ///
    /// <para>Set by the sync operation; not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public string? LastSyncOutcome { get; init; }

    /// <summary>
    /// 🚨 <b>The commit the last IMPORT ATTEMPT targeted — which is NOT
    /// <see cref="LastSyncCommitSha"/></b> (issue #3945). That field means "the mesh is known to
    /// hold this commit's content" and is deliberately held back whenever an import did not fully
    /// converge (<c>GitHubSyncService.MayAdvanceBaseline</c>); this one means only "we have already
    /// looked at exactly these bytes". One field could not be both, which is why a source that can
    /// never converge re-cloned its whole repository on every green build of the source repository
    /// — at that repository's CI cadence, ~10/h on core.
    ///
    /// <para>Written on EVERY import conclusion, alongside
    /// <see cref="LastAttemptWasFinal"/>. CLEARED (null) by an export/commit and by a hold, because
    /// both change what a re-import would do: an export moves the conflict horizon, and a hold means
    /// no attempt ran at all. Absent on a source that has never imported, and on one whose last
    /// import predates this field — in both cases the next delivery attempts, which is the safe
    /// direction.</para>
    ///
    /// <para>Set by the sync operation; not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public string? LastAttemptedCommitSha { get; init; }

    /// <summary>
    /// 🚨 <b>Whether the attempt at <see cref="LastAttemptedCommitSha"/> reached a verdict that
    /// re-attempting the SAME commit provably cannot change</b>
    /// (<c>StaticRepoImportResult.VerdictIsFinal</c>) — the second half of the pair, and the half
    /// that stops issue #3945's fix becoming a worse bug.
    ///
    /// <para>🚨 <b>Without it, the fix would strand every self-healing source.</b> Today's
    /// re-clone-on-every-delivery is also, accidentally, the retry loop for the failures
    /// <c>StaticRepoImporter.IsContentVerdict</c> deliberately refuses to call final — an
    /// unreachable store, an owner that did not answer, a hub that went down mid-import. Skipping on
    /// "same commit, already attempted" alone would make those wait for the next commit, which on an
    /// idle repository is never. So the skip requires this flag too: a preserved node or an
    /// all-content-verdict refusal settles (skip — the same bytes meet the same rules), while
    /// <c>ImportedWithErrors</c>, a whole-import <c>Failed</c> and a truncated listing do not
    /// (attempt — the next delivery may land it).</para>
    ///
    /// <para>🚨 <b>Never true without <see cref="LastAttemptedCommitSha"/>.</b> The two are written
    /// in one <c>stream.Update</c> and mean nothing apart; <c>false</c> is the default and the safe
    /// reading of an absent value.</para>
    ///
    /// <para>Set by the sync operation; not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public bool LastAttemptWasFinal { get; init; }

    /// <summary>
    /// 🚨 <b>The <see cref="Ignore"/> set the last import that LANDED applied</b>
    /// (<c>GitHubSyncService.IgnoreFingerprint</c>; MeshWeaver#8953).
    ///
    /// <para>An Ignore pattern added after an import retires the nodes the sync imported under it
    /// (#7611) — but only an import that EVALUATES them can retire them. On a repository carrying
    /// <c>manifest.lock</c>, an Ignore-only edit leaves every module hash unchanged, so every module
    /// was judged Unchanged: the import was a no-op (or held the modules' roots), and nothing under
    /// the new pattern ever left. When the current Ignore set differs from this one the next import
    /// RECONCILES (every module re-evaluated, the git-diff scope off, every conflict protection kept),
    /// once; a landed import then records the set it applied, and later pushes are judged by module
    /// hash again. Absent on a source whose last import predates this field — which reconciles
    /// nothing (the cheap direction) and records the set on its next landed import.</para>
    ///
    /// <para>Set by the sync operation; not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public string? LastImportedIgnoreFingerprint { get; init; }

    /// <summary>
    /// 🚨 <b>The CONFIGURATION the attempt at <see cref="LastAttemptedCommitSha"/> read under</b>
    /// (<c>GitHubSyncService.SourceFingerprint</c>) — the third member of the attempt pair, and the
    /// one that makes "final" mean what it says (issue #4499).
    ///
    /// <para>A verdict is final for the BYTES AS THIS SOURCE READS THEM, not for the commit alone:
    /// the same commit read under a different <see cref="Subdirectory"/>, <see cref="Ignore"/> set,
    /// <see cref="Direction"/> or <see cref="TwoWay"/> setting is a different import and may reach a
    /// different verdict. Without this field the skip keyed on the commit only, so correcting a
    /// misconfigured source changed nothing until the repository happened to produce a new commit —
    /// which is exactly the case a refusal needs most: a subdirectory that matches nothing is fixed
    /// by editing the source, at the same commit. So a final verdict licenses a skip only while this
    /// fingerprint still equals the CURRENT configuration's; an edit re-attempts at once.</para>
    ///
    /// <para>Written in the same patch as the other two and cleared with them. Absent on a source
    /// whose last attempt predates this field — which never licenses a skip, so such a source
    /// attempts once more and records it (the safe direction).</para>
    ///
    /// <para>Set by the sync operation; not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public string? LastAttemptedConfigFingerprint { get; init; }

    /// <summary>
    /// 🚨 <b>What the attempt at <see cref="LastAttemptedCommitSha"/> is waiting for, when the only
    /// thing that kept its verdict from being final is a module DECLINE</b>
    /// (<c>ModuleSyncDecision.AttemptDeclineCondition</c>; MeshWeaver#8020).
    ///
    /// <para>A decline is a verdict about the RUNNING platform, not about the bytes, so it is never
    /// recorded as <see cref="LastAttemptWasFinal"/> — a roll changes it at the same commit. But
    /// treating it as merely "not final" made the branch reconcile (every 10 minutes, on every
    /// replica) re-fetch the same commit and mint a new Activity for the same decline on every pass:
    /// measured on memex-cloud 2026-11-02, one declined commit 14 times and another 9 times. This
    /// field names the condition — the running platform, the newer platform an unverified floor waits
    /// on, the loaded version of an unmet requirement's dependency — so the triggers skip the commit
    /// while that condition holds and re-attempt the moment it changes, or the repository moves.</para>
    ///
    /// <para>Written only when everything else about the attempt was final; null otherwise, and
    /// cleared with the attempt pair. Set by the sync operation; not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public string? LastAttemptDeclinedUnder { get; init; }

    /// <summary>
    /// Why the attempt at <see cref="LastAttemptedCommitSha"/> left its deletions out: the gap in the list of
    /// the Space's nodes (<c>StaticRepoImportResult.PartitionListGap</c>; MeshWeaver#10356). Null when
    /// the list was whole, or when something else kept the verdict open as well.
    ///
    /// <para>Such a gap can last (two paths that differ only in letter case), and importing the commit again
    /// then changes nothing. So the triggers read the list first and skip the commit while the gap is there
    /// (<c>GitHubSyncService.WaitsForAWholeListAt</c>). Cleared with the attempt pair. Set by the sync
    /// operation; not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public string? LastAttemptListGap { get; init; }

    /// <summary>
    /// WHY the last attempt did not move the source — the hold reason of the sealed-publication
    /// gate ("built at X, not sealed for this instance …"), or the reconciler's finding — so an
    /// operator reading the config sees the cause rather than only the outcome. Cleared by the
    /// next attempt that lands. Set by the sync operation; not user-editable.
    /// </summary>
    [Browsable(false)]
    public string? LastSyncNote { get; init; }

    /// <summary>
    /// 🚨 The NodeTypes whose SOURCES the last import held back because no bundle for this instance's
    /// framework identity carries the fingerprint they would produce — adopt-then-sync per NodeType
    /// (MeshWeaver#3845 hole 4; <c>Doc/Architecture/AdoptThenSyncPerNodeType</c>).
    ///
    /// <para><b>Why it is on the record and not only in a log.</b> #4063's lesson, one level down: a
    /// held source that says nothing is indistinguishable from one that is up to date. Each entry
    /// names the type, the fingerprint its sources have now, the fingerprint a bundle must record for
    /// the hold to release, and the framework identity the judgement was made under — so a reader can
    /// tell "waiting for a publication" from "judged under an identity this instance no longer
    /// runs", which a roll makes true of every entry.</para>
    ///
    /// <para>It is also what the seal reconciler asks before re-fetching: a publication arriving
    /// releases a source only when the inventory now carries a wanted fingerprint (or the identity
    /// moved), so an unrelated publication costs nothing. Written on every import conclusion; an
    /// import that holds nothing clears it. Not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public ImmutableList<BundleHeldNodeType>? BundleHeldNodeTypes { get; init; }

    /// <summary>
    /// 🚨 The module hash of every module this Space holds — the hash of the module's tree, which is
    /// what a settled <c>manifest.lock</c> states as <c>moduleVersion</c>, recomputed from the tree
    /// so an unsettled lock is never taken for it (<see cref="ModuleReading.EffectiveVersion"/>) —
    /// as of the last import that LANDED it — the key of the per-module sync decision (policy
    /// <c>module-sync-per-manifest-hash</c>, <see cref="ModuleSyncDecision"/>). An incoming module
    /// whose hash equals its entry here is unchanged and nothing is written for it.
    ///
    /// <para>Advanced only by an import whose nodes all landed (the <c>#2229 item C</c> rule the
    /// commit baseline follows): recording a hash for a module that did not fully land would make the
    /// next attempt read it as unchanged and the miss permanent. A declined module keeps the hash it
    /// had. Null on a Space that has never synced a module-bearing tree. Not user-editable.</para>
    /// </summary>
    [Browsable(false)]
    public ImmutableDictionary<string, string>? ModuleVersions { get; init; }

    /// <summary>
    /// The per-module outcome of the LAST import attempt — each module unchanged, synced, or
    /// declined with its reason (policy <c>module-sync-per-manifest-hash</c>). Written on every
    /// import conclusion, cleared by one whose tree states no module. It replaces the whole-Space
    /// <c>Held</c> the sealed-publication gate used to write: a module is judged alone, and a declined
    /// module never holds its siblings. Not user-editable.
    /// </summary>
    [Browsable(false)]
    public ImmutableList<ModuleSyncOutcome>? ModuleOutcomes { get; init; }
}
