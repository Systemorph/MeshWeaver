namespace MeshWeaver.Mesh;

/// <summary>
/// A <em>static repository</em> that ships with the build (embedded docs, sample graphs, seed
/// data) and is materialized into its partition by the static-repo import on portal boot. The
/// repo is the <b>source</b>; the live serving copy is the materialized partition. One
/// implementation is registered per partition that should be DB-materialized.
///
/// <para>See <c>Doc/Architecture/StaticRepoImport.md</c>. The importer enumerates
/// <see cref="EnumerateSourceNodes"/>, fingerprints them via
/// <see cref="PartitionSourceFingerprint"/>, and — when the fingerprint differs from the one
/// recorded on the partition main node — materializes the nodes (content + prerender) through the
/// canonical create pipeline, tracked as a content-addressed <c>Activity</c>.</para>
/// </summary>
public interface IStaticRepoSource
{
    /// <summary>
    /// The top-level partition this repo materializes into (the partition namespace and the
    /// partition-root id), e.g. <c>"Doc"</c>. The materialized nodes live under this partition;
    /// the partition main node (<c>namespace="", id={Partition}</c>) records the imported
    /// fingerprint.
    /// </summary>
    string Partition { get; }

    /// <summary>
    /// Whether this repo's nodes carry meaningful versions. Selects the fingerprint mode:
    /// <c>true</c> → <c>(path, version)</c> (cheap); <c>false</c> → <c>(path, contentHash)</c>
    /// (embedded docs ship <c>Versioned=false</c>, so content is what changes).
    /// </summary>
    bool Versioned { get; }

    /// <summary>
    /// The partition's <see cref="PartitionSyncMode"/> — what the import PRUNES after upserting this
    /// source's nodes. Defaults to <see cref="PartitionSyncMode.FullReplace"/> (mirror the partition to
    /// the repo), which is the pre-existing behavior for every source that does not opt in. The built-in
    /// AI catalogs (Skill / Agent / Provider / Harness) override to <see cref="PartitionSyncMode.Additive"/>
    /// so a user's own skills/agents survive re-import. Independent of the per-node
    /// <see cref="SyncBehavior"/>, which still claims/protects individual nodes in any mode.
    /// </summary>
    PartitionSyncMode SyncMode => PartitionSyncMode.FullReplace;

    /// <summary>
    /// Whether this source's content depends on the RUNNING REPLICA — its settings or the modules it
    /// loaded — rather than on a commit every replica reads alike. Two replicas of one deployment then
    /// declare different content while a roll runs, and the import lets exactly one of the running ones
    /// win: the more complete declaration, then the one first made later. The others write and prune
    /// nothing (MeshWeaver#10332, policy <c>declared-not-derived</c>).
    ///
    /// <para>Whoever registers such a source also imports it again when the cluster's membership
    /// changes (<c>IClusterMembershipFeed</c>): a replica that yielded takes over once the replicas
    /// that overruled it are gone, which is how a rollback and a failed roll settle.</para>
    ///
    /// <para>Defaults to <c>false</c>. Leave it so for a source that mirrors a repository: which
    /// replica happens to import a commit says nothing about how new the commit is.</para>
    /// </summary>
    bool DeclaredByReplica => false;

    /// <summary>
    /// For a source that is <see cref="DeclaredByReplica"/>: what contributed to its content on this
    /// replica, one stable name each (a provider, a module). A replica on which one of them has not
    /// registered declares less without having dropped anything; naming them is what lets the import
    /// see that, warn about it, and never let the smaller declaration overrule the complete one.
    /// </summary>
    IReadOnlyCollection<string> Contributors => [];

    /// <summary>
    /// Whether the import must ASSERT this source's catalog reached the cross-schema search index
    /// (#354). After the import, <c>StaticRepoImporter.ImportAll</c> verifies each asserting
    /// partition is registered, force-re-syncs one that is not, and raises a startup-failure
    /// notification for any that materialized but stayed unindexed.
    ///
    /// <para>Defaults to <c>false</c> — the pre-existing behaviour for every source that does not
    /// opt in. The built-in AI catalogs (Agent / Provider / Harness / Skill) override to
    /// <c>true</c>: a skill that exists but is unfindable is indistinguishable from one that was
    /// never imported, and that is the failure this assertion exists to catch.</para>
    ///
    /// <para>🚨 It lives on the SOURCE rather than being passed in by the host. The portal used to
    /// hand <c>ImportAll</c> the AI partition names, which meant the composition root had to know
    /// them — and a module cannot be delisted from a list the host hard-codes (#2276). A source
    /// declaring its own requirement is the same shape as <see cref="SyncMode"/> above.</para>
    /// </summary>
    bool AssertIndexedAfterImport => false;

    /// <summary>
    /// All source nodes <b>with full content</b> (e.g. <c>MarkdownContent</c>), in any order
    /// (the fingerprint + import are order-independent). This is the authored content, read
    /// straight from the assembly — never from the live mesh.
    ///
    /// <para>These are the partition's <b>children</b> only — never the partition root. The
    /// <c>namespace=""</c> root is created as a proper <c>Space</c> by the importer as a standard
    /// step (see <see cref="PartitionRoot"/>); shipping it here would break the importer's
    /// descendants-scoped existing-read and prune logic.</para>
    /// </summary>
    IReadOnlyList<MeshNode> EnumerateSourceNodes();

    /// <summary>
    /// Whether <see cref="EnumerateSourceNodes"/> is the source's COMPLETE listing, or only as much
    /// of it as could be read. <c>false</c> means <b>the answer is indeterminate</b>: some of what
    /// the source carries is missing from the enumeration for a reason that has nothing to do with
    /// the author deleting it.
    ///
    /// <para>🚨 <b>The prune reads "absent from the source" as "deleted from the source".</b> That
    /// inference is only sound when the listing is COMPLETE — otherwise a read failure is laundered
    /// into a deletion, and under the default <see cref="PartitionSyncMode.FullReplace"/> the import
    /// mirrors away every node the reader happened not to see. So an incomplete listing prunes
    /// NOTHING (<c>StaticRepoImporter.ComputePrunableNodes</c> returns empty before any other guard)
    /// and says so on the import activity.</para>
    ///
    /// <para><b>Which direction this closes, and why the other one is worse (issue #3589).</b>
    /// Fail-closed leaves genuinely-retired nodes behind for one more import — visible, recoverable,
    /// and self-correcting the moment the listing can be read in full. Fail-open DELETES live user
    /// data on the strength of a read that never happened, and the deletion is indistinguishable
    /// from an intended one in every log. A stale extra is a nuisance; a silent delete is data
    /// loss.</para>
    ///
    /// <para>Defaults to <c>true</c> — a source that materializes its nodes from an embedded
    /// assembly, or from a full clone, cannot return a partial listing, so it has nothing to
    /// declare. The declaration exists for sources whose listing is a REMOTE READ that can come back
    /// partial: <c>InMemoryStaticRepoSource</c> carries GitHub's <c>truncated</c> flag from the
    /// recursive-tree response, which GitHub sets — on an HTTP 200 — when the tree exceeds its
    /// response cap.</para>
    /// </summary>
    bool ListingIsComplete => true;

    /// <summary>
    /// Optional customization of the partition <b>root</b> node (<c>namespace="", id={Partition}</c>).
    /// The importer always ensures a proper <c>Space</c> root exists for the partition as a standard
    /// step; when this returns <c>null</c> it synthesizes a generic <c>Space</c> root. Override it to
    /// ship a curated landing page (e.g. the Doc welcome page) — typically
    /// <c>new MeshNode(Partition) { NodeType = "Space", Content = new MarkdownContent { … } }</c>.
    ///
    /// <para>Use <c>NodeType = "Space"</c> as a string and <c>MarkdownContent</c> for the body — do
    /// NOT reference the <c>Space</c> record (it lives in the portal assembly). The importer
    /// prerenders the markdown into <c>PreRenderedHtml</c>, which the Space Overview renders.</para>
    /// </summary>
    MeshNode? PartitionRoot => null;

    /// <summary>
    /// 🚨 <b>The source does not mirror this node in EITHER direction</b> — it is never exported to
    /// the repo and never imported from it. Its absence from
    /// <see cref="EnumerateSourceNodes"/> is therefore <b>not evidence that it was deleted</b>, and
    /// the prune MUST skip it — unless <see cref="IsRetiredFromMirror"/> says the exclusion is a
    /// declared rule that retired a node this source previously imported (issue #7611). Path is the
    /// node's full mesh path. Default: nothing is excluded.
    ///
    /// <para><b>Why this exists (issue #1326 — data loss).</b> The prune's rule was "absent from the
    /// source ⇒ mirror it away", guarded only by governance (<c>_</c>-prefixed segments), the
    /// per-node <see cref="SyncBehavior"/> and claimed roots. A GitSync source additionally applies
    /// the Space's gitignore-style rules (<c>SyncIgnore</c>, default <c>Release/</c>) on BOTH the
    /// export and the import — so an ignored subtree is absent from the repo <b>by construction</b>,
    /// which made every such node a permanent prune candidate. Under the default
    /// <see cref="PartitionSyncMode.FullReplace"/> a forced import duly deleted them: 47 mesh-minted
    /// <c>Release/</c> bookkeeping records were destroyed on memex-cloud on 2026-08-12 as "absent
    /// from the repo". The ignore rule set is the single declaration of what does not sync; the
    /// prune was the one direction it was never applied to.</para>
    /// </summary>
    /// <param name="nodePath">Full mesh path of an existing node in the target partition.</param>
    /// <returns><c>true</c> when this source deliberately never carries the node.</returns>
    bool IsExcludedFromMirror(string nodePath) => false;

    /// <summary>
    /// 🚨 <b>The source's own DECLARED exclusion rules now exclude this node</b> — the narrow case
    /// of <see cref="IsExcludedFromMirror"/> in which the exclusion is a rule the Space's owner
    /// wrote (a GitSync Ignore pattern), not a slot the source never mirrors and not a hold
    /// (a NodeType whose sources this instance must keep). For such a node the prune's
    /// never-mirrored guard is lifted, and the node leaves the mesh when — and only when — the
    /// source's prior import manifest records that this source put it there.
    ///
    /// <para><b>Why (issue #7611).</b> An Ignore pattern added AFTER the first import used to leave
    /// the imported nodes in place for good: the prune skipped every ignored path (#1326), so they
    /// were neither synced nor removed — a frozen projection the repository no longer controls. On a
    /// one-way Space the write cap makes the Space system-owned, so no person, its Admin included,
    /// could delete them either. Provenance is what keeps this from re-opening #1326: a node the mesh
    /// minted under the same pattern was never in any manifest, so it is never a candidate.</para>
    /// Default: nothing is retired.
    /// </summary>
    /// <param name="nodePath">Full mesh path of an existing node in the target partition.</param>
    /// <returns><c>true</c> when the source's declared rules exclude a node it may previously have imported.</returns>
    bool IsRetiredFromMirror(string nodePath) => false;

    /// <summary>
    /// Optional content-collection <b>imports</b> — assets a node references through its content
    /// collection (e.g. an <c>@@content/logo.svg</c> embed) that ship in an embedded source
    /// collection (e.g. <c>DocContent</c>) and must be copied into the owning node's runtime content
    /// collection. After the node upsert the importer posts an <see cref="ImportContentRequest"/> per
    /// entry (under System) to the owning node's hub, which copies the source folder
    /// collection→collection, stream-to-stream. Default empty.
    /// </summary>
    IReadOnlyList<StaticContentImport> EnumerateContentImports() => [];

    /// <summary>
    /// Optional content-collection <b>files carried inline</b> (their raw bytes travel with the source,
    /// not via an embedded source collection) that must be MIRRORED into a node's content collection.
    /// This is how a GitSync import syncs the git-committed <c>{Space}/content/**</c> binaries (course
    /// videos/posters) into the mesh: the fetch captures each blob's bytes, and after the node upsert
    /// the importer posts a <see cref="SyncContentFilesRequest"/> per group (under System) to the owning
    /// node's hub, which writes the bytes AND — mirroring — deletes files under the folder the group no
    /// longer carries. Binary-safe (bytes never round-trip through a text/JSON string) and idempotent.
    /// Default empty. Independent of <see cref="EnumerateContentImports"/> (collection→collection copies).
    /// </summary>
    IReadOnlyList<StaticContentSync> EnumerateInlineContentSyncs() => [];
}

/// <summary>
/// A content-collection MIRROR shipped inline by an <see cref="IStaticRepoSource"/>: write
/// <paramref name="Files"/> into <paramref name="TargetCollection"/>/<paramref name="TargetPath"/> on
/// the node at <paramref name="NodePath"/>, pruning any file the folder still has that the set no longer
/// carries. The bytes travel with the source (binary-safe). Maps onto <see cref="SyncContentFilesRequest"/>.
/// </summary>
/// <param name="NodePath">The full path of the node whose hub owns the target collection (the Space root for the per-Space <c>content</c> collection).</param>
/// <param name="Files">The files to mirror, each path relative to <paramref name="TargetPath"/>.</param>
/// <param name="TargetCollection">The target content collection (default <c>content</c>).</param>
/// <param name="TargetPath">The folder within the collection to mirror the files under (empty for the collection root).</param>
public record StaticContentSync(
    string NodePath,
    IReadOnlyList<InlineContentFile> Files,
    string TargetCollection = "content",
    string TargetPath = "");

/// <summary>
/// A content-collection import shipped by an <see cref="IStaticRepoSource"/>: copy the
/// <paramref name="SourcePath"/> folder of <paramref name="SourceCollection"/> into
/// <paramref name="TargetCollection"/>/<paramref name="TargetPath"/> on the node at
/// <paramref name="NodePath"/>. Maps directly onto <see cref="ImportContentRequest"/>.
/// </summary>
public record StaticContentImport(
    string NodePath,
    string SourceCollection,
    string SourcePath,
    string TargetCollection = "content",
    string TargetPath = "");
