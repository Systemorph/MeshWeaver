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
/// Structural write guard that enforces two partition invariants <b>independently of
/// per-node permissions</b> — it runs alongside <see cref="RlsNodeValidator"/> in the
/// create/update validation chain and a rejection here blocks the operation even when
/// RLS would have granted it (validators compose with AND semantics: the first failure
/// wins).
///
/// <list type="number">
///   <item><b>System-managed mirror partitions are middleware-only.</b> The <c>User</c>
///     and <c>Auth</c> partitions are the auth-lookup mirror (User / Group / Role / VUser /
///     ApiToken rows, copied there by the V27 <c>mirror_access_object_to_auth_schema</c>
///     trigger and by onboarding under <c>ImpersonateAsSystem</c>). No interactive user —
///     not even a platform admin — writes content into them. Without this guard a path
///     like <c>User/{user}/SomeNodeType</c> slips through the legacy <c>User/{user}/…</c>
///     passthrough in <c>UserNodeType.UserAccessRule</c> and lands a content node in the
///     mirror schema (the <c>ReinsuranceContractCheck</c> incident).</item>
///   <item><b>No implicit space creation ("no partition, no write").</b> A normal user
///     write whose top-level partition does not already exist is rejected, rather than
///     silently provisioning a brand-new Postgres schema on first touch. Spaces are
///     created <i>explicitly</i> via the <c>Space</c> node type (which provisions the
///     partition under System before the root write); writing never creates a space as a
///     side effect.</item>
///   <item><b>Top-level ⟺ partition-owning.</b> A top-level node (empty namespace) IS a
///     partition root, so only a NodeType whose <see cref="NodeTypeDefinition.OwnsPartition"/>
///     is <c>true</c> (<c>User</c>, <c>Space</c>) may be created there. A top-level node of
///     any other type — even from a global/platform admin — is rejected (the prod
///     <c>HelloWorld</c> Markdown incident). Unlike rule 2 this is fail-CLOSED and does NOT
///     consult the existence probe, so a pre-existing ("ghost") schema cannot launder a
///     non-partition node into legitimacy. It is the converse of
///     <see cref="OwnsPartitionProvisioningValidator"/>'s "OwnsPartition ⇒ top-level" check.</item>
/// </list>
///
/// <para><b>Exemptions</b> (all legitimate paths that must keep working):
/// <list type="bullet">
///   <item><see cref="WellKnownUsers.System"/> — middleware, onboarding, eager partition
///     provisioning. This is exactly the identity that writes the mirror and creates new
///     partition schemas; it bypasses both rules. One write it cannot make: a create under the
///     retired <c>User</c> partition while every writable store says that partition is not there
///     (MeshWeaver#9123, <see cref="RefuseWhenRetiredUserPartitionIsAbsent"/>).</item>
///   <item>The caller's <b>own</b> partition (<c>{userId}/…</c>) — always exists after
///     onboarding.</item>
///   <item>Creating a <c>Space</c> — the explicit partition-creation path, owned by
///     <c>SpaceTopLevelValidator</c> which provisions the schema first.</item>
///   <item>Global-satellite namespaces (names starting with <c>_</c>, e.g. <c>_Access</c>,
///     <c>_Activity</c>) — framework partitions whose schema name differs from the
///     namespace, so the existence probe can't resolve them; they are never
///     "implicitly created spaces".</item>
/// </list></para>
///
/// <para><b>Fails open on rule 2.</b> Existence is probed via
/// <see cref="IPartitionStorageProvider.PartitionExists"/>, which emits <c>null</c>
/// when it cannot tell. Each provider only knows its own store, so the probes are combined
/// as a global OR: <b>any</b> provider answering <c>true</c> allows the write, and the guard
/// rejects for non-existence ONLY when <b>every</b> provider definitively answers <c>false</c>
/// (the partition is confirmed absent in all stores). A mix of <c>false</c> and <c>null</c> —
/// e.g. Postgres says "not my schema" while the filesystem provider that actually owns the
/// partition can't tell — is indeterminate and allows the write, so a non-owning provider can
/// never veto a partition another provider owns, and a probe hiccup can never wedge legitimate
/// writes to a real space. Rule 1 (the mirror block) is pure path+identity logic and always
/// enforced.</para>
/// </summary>
public sealed class PartitionWriteGuardValidator : INodeValidator, IOwnerEnforcedNodeValidator
{
    private readonly IMessageHub _hub;
    private readonly ILogger<PartitionWriteGuardValidator> _logger;

    /// <summary>
    /// Top-level partitions written ONLY by the middleware / DB mirror trigger. Immutable
    /// constant lookup (never mutated at runtime) — case-insensitive so <c>user</c>,
    /// <c>User</c>, <c>auth</c>, <c>Auth</c> all match.
    /// </summary>
    // Canonical set lives in Mesh.Contract (WellKnownPartitions.Mirror) so the write guard, the
    // self-healing partition bootstrap, and the last-admin invariant all enforce the SAME notion of
    // "system-managed mirror" — they must never drift.
    private static readonly ImmutableHashSet<string> ReservedMirrorPartitions = WellKnownPartitions.Mirror;

    /// <summary>
    /// Initializes a new instance of the partition write-guard validator.
    /// </summary>
    /// <param name="hub">The message hub providing static-node lookup and partition storage providers.</param>
    /// <param name="logger">The logger used to record blocked writes and probe failures.</param>
    public PartitionWriteGuardValidator(
        IMessageHub hub,
        ILogger<PartitionWriteGuardValidator> logger)
    {
        _hub = hub;
        _logger = logger;
    }

    /// <summary>Create + Update only — reads and deletes don't provision or write content.</summary>
    public IReadOnlyCollection<NodeOperation> SupportedOperations =>
        [NodeOperation.Create, NodeOperation.Update];

    /// <summary>
    /// Validates a create or update, enforcing the partition invariants: system-managed
    /// mirror partitions are middleware-only, writes never implicitly create a partition,
    /// and only partition-owning node types may be created at the top level.
    /// </summary>
    /// <param name="context">The validation context describing the node and operation.</param>
    /// <returns>An observable that emits the validation result for the operation.</returns>
    public IObservable<NodeValidationResult> Validate(NodeValidationContext context)
    {
        var userId = GetUserId(context);

        // System identity = middleware / onboarding / Space provisioning. This is the
        // path that legitimately writes the mirror AND creates new partition schemas, so
        // it bypasses both rules.
        if (string.Equals(userId, WellKnownUsers.System, StringComparison.OrdinalIgnoreCase))
            return context.Operation == NodeOperation.Create && IsUnderRetiredUserPartition(context.Node.Path)
                ? RefuseWhenRetiredUserPartitionIsAbsent(context)
                : Observable.Return(NodeValidationResult.Valid());

        var partition = GetFirstSegment(context.Node.Path);
        if (string.IsNullOrEmpty(partition))
            return Observable.Return(NodeValidationResult.Valid());

        // Rule 1 — system-managed mirror is middleware-only. Applies to Create AND Update
        // (don't let a user edit a mirror row either) and ignores per-node permissions.
        //
        // Transitional exception: the threading / comment subsystems still emit own-scope
        // SATELLITE nodes under the legacy shape `User/{user}/_Thread|_Comment|_Notification/…`
        // (UserNodeType.UserAccessRule has a matching legacy passthrough; autocomplete maps
        // these back to the user scope). Those carry a `_`-prefixed satellite segment right
        // after the username — let them fall through to RLS (which still gates by permission)
        // so we don't break the un-migrated thread/comment flow. Everything else in the mirror
        // — standalone content nodes (the `User/rsalzmann/ReinsuranceContractCheck` incident)
        // and bare mirror-row writes — is blocked; that content belongs in the user's own
        // partition (`{username}/…`) or an explicitly-created Space.
        if (ReservedMirrorPartitions.Contains(partition))
        {
            var segments = context.Node.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var isLegacyOwnScopeSatellite = segments.Length >= 3 && segments[2].StartsWith('_');
            if (isLegacyOwnScopeSatellite)
                // Transitional thread/comment satellite — allow, RLS still gates by permission.
                // Return here: the mirror's schema name differs from the namespace (V27 renamed
                // `user`→`auth`), so it must NOT reach the Rule-2 existence probe below.
                return Observable.Return(NodeValidationResult.Valid());

            _logger.LogWarning(
                "PartitionWriteGuard: blocked {Operation} by {User} into system mirror partition '{Partition}' at {Path}",
                context.Operation, userId ?? "(anonymous)", partition, context.Node.Path);
            return Observable.Return(NodeValidationResult.Invalid(
                $"The '{partition}' partition is a system-managed lookup mirror (users, groups, roles, " +
                $"tokens) written only by the platform middleware. Cannot {context.Operation} '{context.Node.Path}' " +
                $"there. Put your content in your own space ('{userId}/…') or a Space you create.",
                NodeRejectionReason.Unauthorized));
        }

        // Rule 2 (no implicit creation) is about provisioning a NEW partition — only a
        // Create can do that. Updates always target an existing node, so skip.
        if (context.Operation != NodeOperation.Create)
            return Observable.Return(NodeValidationResult.Valid());

        // Rule 3 — a TOP-LEVEL node IS a partition root, so only a partition-OWNING
        // NodeType (NodeTypeDefinition.OwnsPartition — User, Space, or a type declared in mesh
        // content such as Crm/Client) may be created there.
        // Everything else at the root ('') is illegal — content belongs inside a partition,
        // never as a bare top-level node (the prod `HelloWorld` Markdown / `BadTypeProbe`
        // incident). This is fail-CLOSED and structural: it does NOT depend on the
        // existence probe below (a ghost schema must not be able to launder a non-partition
        // node into legitimacy). It is the converse of OwnsPartitionProvisioningValidator's
        // "OwnsPartition ⇒ top-level" check — together they pin "top-level ⟺ owns a partition".
        //
        // Applies to EVERY non-System caller, INCLUDING a global/platform admin — admin is a
        // data-management role, not a licence to drop content at the root. Only System (the
        // partition provisioner / onboarding / migration, bypassed at the top of this method)
        // may write a non-owning node top-level.
        if (string.IsNullOrEmpty(context.Node.Namespace))
        {
            NodeValidationResult RefuseNonOwning()
            {
                var ownPath = string.IsNullOrEmpty(userId)
                    ? $"<your-id>/{context.Node.Id}"
                    : $"{userId}/{context.Node.Id}";
                _logger.LogWarning(
                    "PartitionWriteGuard: blocked top-level Create by {User} of non-partition node '{Path}' (NodeType {NodeType})",
                    userId ?? "(anonymous)", context.Node.Path, context.Node.NodeType ?? "(untyped)");
                // Worded in the CALLER's language — this is the message the create returns to them.
                return NodeValidationResult.Invalid(
                    LocalizationCatalog.Get(
                        "access.partitionCreate.notOwningTopLevel", context.AccessContext?.Locale,
                        context.Node.Path, context.Node.NodeType ?? "untyped", ownPath),
                    NodeRejectionReason.InvalidPath);
            }

            // A type registered in src/ answers synchronously — and falls through to the rules below
            // exactly as before.
            if (_hub.ServiceProvider.FindStaticNode(context.Node.NodeType ?? string.Empty) is { } staticType)
            {
                if (staticType.ContentAs<NodeTypeDefinition>(_hub.JsonSerializerOptions) is not { OwnsPartition: true })
                    return Observable.Return(RefuseNonOwning());
            }
            else
            {
                // 🚨 A type declared in MESH CONTENT (Crm/Client) is invisible to FindStaticNode, and
                // asking only the static registry refused every top-level create of one as "must be a
                // Space". Read its declaration. An owning type's top-level create IS the explicit
                // partition-creation path — OwnsPartitionProvisioningValidator provisions the
                // partition before the root write — so rule 2's existence probe below does not apply:
                // the partition is being created by this very write (the same reason a Space is
                // exempt from it).
                return PartitionOwningTypes.OwnsPartitionOnce(_hub, context)
                    .Select(owns => owns switch
                    {
                        true => NodeValidationResult.Valid(),
                        false => RefuseNonOwning(),
                        null => PartitionOwningTypes.Undetermined(context),
                    });
            }
        }

        // Creating a Space IS the explicit partition-creation path — SpaceTopLevelValidator
        // provisions the schema under System before the root write. Defer to it.
        if (string.Equals(context.Node.NodeType, "Space", StringComparison.OrdinalIgnoreCase))
            return Observable.Return(NodeValidationResult.Valid());

        // The caller's own partition always exists post-onboarding.
        if (!string.IsNullOrEmpty(userId)
            && string.Equals(partition, userId, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(NodeValidationResult.Valid());

        // Global-satellite namespaces (_Access, _Activity, _UserActivity, _Thread, …) are
        // framework partitions whose schema name differs from the namespace, so the probe
        // can't resolve them — and they are never implicitly-created spaces. Exempt.
        if (partition.StartsWith('_'))
            return Observable.Return(NodeValidationResult.Valid());

        var providers = _hub.ServiceProvider.GetServices<IPartitionStorageProvider>().ToList();
        if (providers.Count == 0)
            return Observable.Return(NodeValidationResult.Valid());

        // Probe every provider. Reject ONLY on a definitive negative (some provider says the
        // partition does not exist and none says it does). Indeterminate / errored probes
        // (null) fall through to allow — a probe hiccup must never block a write to a space
        // that really exists.
        var probes = providers
            .Select(p => p.PartitionExists(partition)
                .Take(1)
                .Timeout(TimeSpan.FromSeconds(5))
                .Catch<bool?, Exception>(ex =>
                {
                    _logger.LogDebug(ex,
                        "PartitionWriteGuard: existence probe failed for '{Partition}' via {Provider}; treating as indeterminate",
                        partition, p.Name);
                    return Observable.Return<bool?>(null);
                }))
            .ToList();

        return Observable.CombineLatest(probes)
            .Take(1)
            .Select(results =>
            {
                // Existence is a global OR across providers: each provider only knows its OWN
                // store, so a single `false` means "not in MY store", NOT "doesn't exist
                // anywhere". A non-owning provider must never veto a partition another provider
                // owns — e.g. the Postgres provider returns `false` for the filesystem-backed
                // ACME partition, while the FileSystem provider (which actually has it) can't
                // give a definitive answer and returns `null`. So:
                //   • any `true`            → the partition exists somewhere   → allow
                //   • EVERY provider `false`→ confirmed absent in every store  → reject
                //   • anything else (some `null`, none `true`) → indeterminate → allow (fail open)
                if (results.Any(r => r == true))
                    return NodeValidationResult.Valid();

                if (results.Count > 0 && results.All(r => r == false))
                {
                    _logger.LogWarning(
                        "PartitionWriteGuard: blocked implicit creation of partition '{Partition}' by {User} at {Path}",
                        partition, userId ?? "(anonymous)", context.Node.Path);
                    return NodeValidationResult.Invalid(
                        $"Space '{partition}' does not exist. Writing never creates a space implicitly " +
                        $"(\"no partition, no write\") — create the space explicitly first, then write into it. " +
                        $"Cannot create '{context.Node.Path}'.",
                        NodeRejectionReason.InvalidPath);
                }

                // Mixed (some provider unsure) or all indeterminate → allow.
                return NodeValidationResult.Valid();
            });
    }

    /// <summary>The pre-v10 user layout, <c>User/{id}/…</c>. The partition's own name is no write into it.</summary>
    private static bool IsUnderRetiredUserPartition(string? path) =>
        path is not null && path.StartsWith("User/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The one refusal the System identity meets (MeshWeaver#9123): a create at <c>User/{id}/…</c> on a
    /// store that has no <c>User</c> partition. V27 renamed its schema to <c>auth</c>, and a user's
    /// home has been the partition <c>{id}</c> since v10, so such a create can never land. It reached
    /// the store and came back as an unexplained <c>42P01 relation "user.mesh_nodes" does not exist</c>,
    /// logged at Error as an unexpected failure — on the control instance, system agents writing scratch
    /// nodes to what they took for their home.
    ///
    /// <para>Refused only when EVERY writable provider says the partition does not exist. A store that
    /// still holds the legacy layout, and one that cannot tell (in-memory, file system, a failed probe),
    /// keep accepting the write. A read-only provider cannot take the write, so it has no vote.</para>
    /// </summary>
    private IObservable<NodeValidationResult> RefuseWhenRetiredUserPartitionIsAbsent(NodeValidationContext context)
    {
        var writable = _hub.ServiceProvider.GetServices<IPartitionStorageProvider>()
            .Where(p => !p.IsReadOnly)
            .ToList();
        if (writable.Count == 0)
            return Observable.Return(NodeValidationResult.Valid());

        return Observable.CombineLatest(writable
                .Select(p => Observable.Defer(() => p.PartitionExists("User"))
                    .Take(1)
                    .Timeout(TimeSpan.FromSeconds(5))
                    // No answer is indeterminate, never absent — and it must not leave the create unanswered.
                    .DefaultIfEmpty(null)
                    .Catch<bool?, Exception>(ex =>
                    {
                        _logger.LogDebug(ex,
                            "PartitionWriteGuard: existence probe failed for 'User' via {Provider}; treating as indeterminate",
                            p.Name);
                        return Observable.Return<bool?>(null);
                    }))
                .ToList())
            .Take(1)
            .Select(answers =>
            {
                if (!answers.All(exists => exists == false))
                    return NodeValidationResult.Valid();
                _logger.LogWarning(
                    "PartitionWriteGuard: blocked Create by System at {Path} — this store has no 'User' partition",
                    context.Node.Path);
                return NodeValidationResult.Invalid(
                    $"Cannot create '{context.Node.Path}': this store has no 'User' partition. "
                    + "A user's home is the partition named after the user ('{id}/…'), not 'User/{id}/…'. "
                    + "Nothing was written; create the node in a partition that exists.",
                    NodeRejectionReason.InvalidPath);
            });
    }

    /// <summary>
    /// The speaking diagnosis for a PROVISIONED-BUT-OWNERLESS partition (#638) — the sibling of
    /// this guard's "no partition, no write" message, for the state where the partition DOES
    /// exist but carries no access grants at all. Emits the message, or <c>null</c> when the
    /// partition is not in that state.
    ///
    /// <para><b>Why it is not a rejection rule of this validator.</b> An ownerless partition must
    /// stay writable for the people who can repair it (a platform admin re-granting ownership),
    /// so refusing structurally here would block exactly the repair. The state is only ever
    /// SURFACED — on the denial that already happens (<c>RlsNodeValidator</c> calls this when it
    /// refuses a create/update), turning a generic "Access denied" into a message that names the
    /// situation and the way out. The knowledge lives here, with the other partition-health
    /// rules, so the two messages stay one family.</para>
    ///
    /// <para><b>Probes, all on the DENIAL path only</b> (so the happy path pays nothing). The
    /// partition ROOT must exist first — an absent partition is a different state entirely, and
    /// the one this guard's "no partition, no write" rule already names. Then: the children of
    /// <c>{partition}/_Access</c>, and a <c>{partition}/_Policy</c> <c>PartitionAccessPolicy</c>.
    /// A partition governed by a policy (the installed catalogs — Agent, Doc, Store) legitimately
    /// has no grants and is not broken; an indeterminate probe says nothing rather than crying
    /// wolf.</para>
    /// </summary>
    /// <param name="hub">The hub whose service provider resolves the storage adapter.</param>
    /// <param name="nodePath">The path being written; its first segment is the partition.</param>
    /// <returns>The diagnosis, or <c>null</c> when the partition is healthy / not diagnosable.</returns>
    public static IObservable<string?> DescribeOwnerlessPartition(IMessageHub hub, string? nodePath)
        => DescribeDeniedWrite(hub, nodePath, deniedUserId: null);

    /// <summary>
    /// 🚨 <b>The same probe, told which principal was refused — and therefore able to name the
    /// ONE denial that is provably suspect</b> (#4061, finding 2).
    ///
    /// <para>A write refused on a partition whose durable store HOLDS a grant for the very
    /// principal that was refused is not an ordinary permission decision: the permission fold and
    /// the store disagree, and the store is the one that is authoritative. Until this overload the
    /// generic "Access denied" was the ONLY thing said about it — the overload above answers
    /// <c>null</c> for exactly this case, because grants EXIST, so the situation in which the
    /// denial is least trustworthy produced the least information.</para>
    ///
    /// <para>That is what an intermittent CI failure looked like from the outside
    /// (<c>SpaceDeletionPartitionDropTests</c>, a Space deleted and recreated under the same id:
    /// <c>Access denied: Create permission required for node '&lt;space&gt;/page'</c>, no
    /// diagnosis, and the run's own log showed the creator's grant had been written durably and
    /// returned before the denied create began). The denial could not say whether the fold had
    /// answered from a snapshot older than the write that authorised it, and nothing else could
    /// say it either.</para>
    ///
    /// <para>🚨 <b>This does not change any verdict, and must not.</b> The decision is already
    /// taken when this runs; the store-side grant is EVIDENCE, never an authorisation — reading it
    /// as one would be a second, unreviewed permission path that bypasses roles, denies, policies
    /// and group expansion entirely. It says what it saw and stops.</para>
    /// </summary>
    /// <param name="hub">The hub whose service provider resolves the storage adapter.</param>
    /// <param name="nodePath">The path being written; its first segment is the partition.</param>
    /// <param name="deniedUserId">The principal the write was refused for, or <c>null</c> to skip
    /// the disagreement check and answer exactly as the legacy overload does.</param>
    /// <returns>The diagnosis, or <c>null</c> when the partition is healthy / not diagnosable.</returns>
    public static IObservable<string?> DescribeDeniedWrite(
        IMessageHub hub, string? nodePath, string? deniedUserId)
        => DescribeDeniedWriteIn(hub, nodePath, deniedUserId, locale: null);

    /// <summary>
    /// <see cref="DescribeDeniedWrite(IMessageHub, string?, string?)"/>, with the refused caller's
    /// language for the diagnoses that are catalog-backed (the repository-owned refusal, #5140).
    /// </summary>
    /// <param name="hub">The hub whose service provider resolves the storage adapter.</param>
    /// <param name="nodePath">The path being written; its first segment is the partition.</param>
    /// <param name="deniedUserId">The principal the write was refused for, or <c>null</c>.</param>
    /// <param name="locale">The caller's language tag (<c>AccessContext.Locale</c>), or <c>null</c>
    /// for the catalog's default.</param>
    /// <returns>The diagnosis, or <c>null</c> when the partition is healthy / not diagnosable.</returns>
    public static IObservable<string?> DescribeDeniedWriteIn(
        IMessageHub hub, string? nodePath, string? deniedUserId, string? locale)
        => DescribeDeniedWriteIn(hub, nodePath, deniedUserId, deniedPermission: null, locale);

    /// <summary>
    /// <see cref="DescribeDeniedWriteIn(IMessageHub, string?, string?, string?)"/>, told which
    /// permission was refused — which lets the disagreement check READ the grant it found instead of
    /// assuming it would have granted (#6637). A readable <see cref="AccessAssignment"/> whose roles
    /// do not carry <paramref name="deniedPermission"/> is not a disagreement: the denial is settled,
    /// and the note names the roles the principal does hold.
    /// </summary>
    /// <param name="hub">The hub whose service provider resolves the storage adapter.</param>
    /// <param name="nodePath">The path being written; its first segment is the partition.</param>
    /// <param name="deniedUserId">The principal the write was refused for, or <c>null</c>.</param>
    /// <param name="deniedPermission">The permission the write required, or <c>null</c> when unknown
    /// (then a grant at the principal's path is reported as a disagreement, as before).</param>
    /// <param name="locale">The caller's language tag (<c>AccessContext.Locale</c>), or <c>null</c>
    /// for the catalog's default.</param>
    /// <returns>The diagnosis, or <c>null</c> when the partition is healthy / not diagnosable.</returns>
    public static IObservable<string?> DescribeDeniedWriteIn(
        IMessageHub hub, string? nodePath, string? deniedUserId, Permission? deniedPermission, string? locale)
    {
        ArgumentNullException.ThrowIfNull(hub);
        if (GetFirstSegment(nodePath) is not { } partition)
            return Observable.Return<string?>(null);
        return ProbeOwnership(hub, partition)
            // The one arm that reads further — the grant at the principal's path — is taken here;
            // every other state is described synchronously below, in the same order as always.
            .SelectMany(state => state is { Ownerless: false, ConfiguredGrant: false, GrantPaths: { } grants }
                                 && !(state.SystemOwned && AccessAssignmentGuard.IsContentPath(nodePath))
                ? Disagreement(hub, partition, deniedUserId, deniedPermission, grants, locale)
                : Observable.Return(Describe(state)));

        string? Describe(OwnershipState? state) => state switch
            {
                null => null,
                // 🚨 The grants probe could not answer: say NOTHING. Neither "ownerless" nor "the
                // store disagrees" is known — fail closed to no diagnosis, as this always did.
                { GrantPaths: null } => null,
                // 🚨 A SYSTEM-OWNED partition that still carries grants: no role writes its CONTENT
                // (the fold caps Create/Update/Delete there, #5140), so a denied content write is the
                // rule working, not the store disagreeing with the fold. Without this branch a
                // leftover Admin's refusal was diagnosed below as a #4061 disagreement and told to
                // report a bug. Satellites keep their own rules and fall through.
                { Ownerless: false, SystemOwned: true } when AccessAssignmentGuard.IsContentPath(nodePath) =>
                    LocalizationCatalog.Get("access.systemOwned.writeRefused", locale,
                        partition, AccessAssignmentGuard.SyncConfigPath(partition)),
                // 🚨 A CONFIGURED (static) grant is a grant: the partition is owned, and its grant is
                // not in the store, so the durable-vs-fold disagreement check has nothing to compare.
                // Silent — exactly what the pre-#5904 early return answered.
                { ConfiguredGrant: true } => null,
                // Grants (or a policy) exist, so this is NOT the #638 residue — routed to
                // Disagreement above, which reads the refused principal's grant if there is one.
                { Ownerless: false, GrantPaths: not null } => null,
                // 🚨 A SYSTEM-OWNED partition is not restored to its creator — the bootstrap's
                // repair deliberately skips it (the repo owns it; retraction took the creator's Admin
                // away on purpose), so telling the creator they "regain access on their next write"
                // sent them round a loop that could never close (#5904). Name the door that is open.
                { SystemOwned: true } =>
                    $"'{partition}' exists but carries NO access grants at all — it is SYSTEM-OWNED (it has "
                    + $"'{partition}/_GitSync'), so it is owned by its repository and nobody holds a grant on it "
                    + "until one is issued; its creator is not restored. A platform admin grants a Viewer "
                    + $"(or Commenter) entitlement under '{partition}/{AccessSegment}'.",
                _ =>
                    $"'{partition}' exists but carries NO access grants at all — its partition was provisioned while its "
                    + "ownership was never recorded, so it denies everyone (a broken partition, not an ordinary permission "
                    + "decision). Its original creator regains access automatically on their next write into it; anyone "
                    + $"else needs a platform admin to grant access under '{partition}/{AccessSegment}'.",
            };
    }

    /// <summary>
    /// 🚨 True when <paramref name="partition"/> exists and carries NO access grants and no
    /// <c>_Policy</c> — the OWNERLESS state <see cref="DescribeDeniedWrite"/> diagnoses — or when it is
    /// SYSTEM-OWNED (a one-way <c>_GitSync</c>, <see cref="AccessAssignmentGuard.IsSystemOwned"/>). These
    /// are the two partitions NOBODY can grant access on the ordinary way: an ownerless one denies
    /// everyone, and a system-owned one grants write to nobody but the importer, so no person ever
    /// holds the <see cref="Permission.Create"/> on <c>{partition}/_Access</c> that issuing a grant
    /// demands. They are exactly where a platform admin's explicit grant is the sanctioned repair
    /// (<see cref="PlatformAdminGrantRepair"/>, #5904). An indeterminate probe answers <c>false</c>.
    /// </summary>
    /// <param name="hub">The hub whose service provider resolves the storage adapter.</param>
    /// <param name="partition">The top-level partition.</param>
    /// <returns>Whether nobody but a platform admin can issue a grant there.</returns>
    public static IObservable<bool> IsUngrantable(IMessageHub hub, string? partition)
        => ProbeOwnership(hub, partition)
            .Select(state => state is { Ownerless: true } or { SystemOwned: true });

    /// <summary>What <see cref="ProbeOwnership"/> saw on an EXISTING partition.</summary>
    /// <param name="Ownerless">No grant (durable or configured) and no <c>_Policy</c>.</param>
    /// <param name="SystemOwned">It has a ONE-WAY <c>_GitSync</c>.</param>
    /// <param name="ConfiguredGrant">A static/config node supplies a grant under <c>{partition}/_Access</c>.</param>
    /// <param name="GrantPaths">The durable grant paths under <c>{partition}/_Access</c>, or <c>null</c>
    /// when that listing could not be read (indeterminate — never "no grants").</param>
    private sealed record OwnershipState(
        bool Ownerless, bool SystemOwned, bool ConfiguredGrant, IReadOnlyList<string>? GrantPaths);

    /// <summary>
    /// The shared probe behind <see cref="DescribeDeniedWrite"/> and <see cref="IsUngrantable"/>. Emits
    /// <c>null</c> when the partition is not diagnosable (absent, reserved, a satellite namespace, no
    /// storage). Runs only on a denial path, so the happy path pays nothing.
    ///
    /// <para><b>Probes.</b> The partition ROOT must exist first — an absent partition is a different
    /// state entirely, and the one this guard's "no partition, no write" rule already names. Then: the
    /// children of <c>{partition}/_Access</c>, a <c>{partition}/_Policy</c>
    /// <c>PartitionAccessPolicy</c> (a partition governed by a policy — the installed catalogs, Agent,
    /// Doc, Store — legitimately has no grants and is not broken), and <c>{partition}/_GitSync</c>. An
    /// indeterminate grants probe counts as "has grants": it says nothing rather than crying wolf.</para>
    /// </summary>
    private static IObservable<OwnershipState?> ProbeOwnership(IMessageHub hub, string? partition)
    {
        if (string.IsNullOrEmpty(partition)
            || partition.StartsWith('_')
            || ReservedMirrorPartitions.Contains(partition))
            return Observable.Return<OwnershipState?>(null);

        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (persistence is null)
            return Observable.Return<OwnershipState?>(null);

        // A grant can also come from CONFIGURATION (a static node seeded by the host or a test
        // fixture). Those never appear in the store, so the durable probe below would call a
        // perfectly-owned partition ownerless.
        var configuredGrant = hub.ServiceProvider.EnumerateStaticNodes()
            .Any(n => n.Path.StartsWith($"{partition}/{AccessSegment}/", StringComparison.OrdinalIgnoreCase));

        // 🚨 The grant PATHS, not merely whether there ARE any — the disagreement check needs to know
        // WHOSE. Fail CLOSED on an indeterminate probe: null paths read as "has grants".
        var grantPaths = persistence.ListChildPaths($"{partition}/{AccessSegment}")
            .Take(1)
            .Select(children => (IReadOnlyList<string>?)(children.NodePaths?.ToArray() ?? []))
            .Catch<IReadOnlyList<string>?, Exception>(_ => Observable.Return<IReadOnlyList<string>?>(null));

        // 🚨 Same rule as the grants probe above: a `_Policy` can be shipped as a STATIC node by a
        // built-in catalog (Agent, Doc, … via IStaticNodeProvider) and never appear in the store, so
        // a durable-only probe would call a properly policy-governed partition ownerless. Checked
        // first because it is a pure in-memory lookup — a static hit skips the storage read entirely.
        var policyIsStatic = hub.ServiceProvider.EnumerateStaticNodes()
            .Any(n => string.Equals(n.Path, $"{partition}/{PartitionPolicySegment}",
                StringComparison.OrdinalIgnoreCase));
        var hasPolicy = policyIsStatic
            ? Observable.Return(true)
            : ReadOrNull($"{partition}/{PartitionPolicySegment}").Select(policy => policy is not null);

        var systemOwned = ReadOrNull(AccessAssignmentGuard.SyncConfigPath(partition))
            .Select(sync => AccessAssignmentGuard.IsSystemOwned(sync, hub.JsonSerializerOptions));

        // The partition must actually BE there. Probed first so the other reads are never paid for a
        // partition that isn't there.
        return ReadOrNull(partition)
            .Select(root => root ?? StaticRootAt(hub, partition))
            .SelectMany(root => root is null
                ? Observable.Return<OwnershipState?>(null)
                : Observable.Zip(grantPaths, hasPolicy, systemOwned,
                    (paths, policy, owned) => (OwnershipState?)new OwnershipState(
                        Ownerless: !configuredGrant && paths is { Count: 0 } && !policy,
                        SystemOwned: owned,
                        ConfiguredGrant: configuredGrant,
                        GrantPaths: paths)));

        IObservable<MeshNode?> ReadOrNull(string path) =>
            persistence.Read(path, hub.JsonSerializerOptions)
                .Take(1)
                .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null))
                .DefaultIfEmpty(null);
    }

    /// <summary>
    /// The note for a denial the durable store disagrees with, or <c>null</c>.
    ///
    /// <para>Matched on the grant path's own shape — <c>{partition}/_Access/{principal}_Access</c>,
    /// the id every creator grant is minted under — rather than by deserialising each grant. A
    /// denial is not a place to pay N content reads, and the id is in the path by construction of
    /// the one writer that mints them. A grant written under some other id simply does not match:
    /// this says less than it could, never more than it knows.</para>
    ///
    /// <para>🚨 <b>A grant at the principal's path is not yet a disagreement — its ROLES decide
    /// (#6637).</b> The path match alone fired the note on a grant whose roles were Viewer and
    /// Commenter for a refused Create: the denial was settled and correct, and the note told the
    /// caller the opposite and invited a retry that could not succeed. So, when the refused
    /// permission is known, the grant is READ (one node, on a denial path only): a typed
    /// <see cref="AccessAssignment"/> whose granted roles all resolve and none carries the permission
    /// yields a plain note naming the roles held. The disagreement note stays for every case the
    /// evidence still supports — the roles DO carry the permission, the node is not a readable
    /// AccessAssignment (untyped content — the fold skips it), a role does not resolve, or the
    /// permission is unknown. Like the rest of this probe it changes no verdict.</para>
    /// </summary>
    private static IObservable<string?> Disagreement(
        IMessageHub hub, string partition, string? deniedUserId, Permission? deniedPermission,
        IReadOnlyList<string> grantPaths, string? locale)
    {
        if (string.IsNullOrEmpty(deniedUserId) || grantPaths.Count == 0)
            return Observable.Return<string?>(null);
        var expected = $"{partition}/{AccessSegment}/{deniedUserId}{AccessIdSuffix}";
        if (!grantPaths.Any(p => string.Equals(p, expected, StringComparison.OrdinalIgnoreCase)))
            return Observable.Return<string?>(null);
        if (deniedPermission is not { } permission
            || hub.ServiceProvider.GetService<IStorageAdapter>() is not { } persistence)
            return Observable.Return<string?>(DisagreementNote(partition, deniedUserId, expected));

        return persistence.Read(expected, hub.JsonSerializerOptions)
            .Take(1)
            .DefaultIfEmpty(null)
            .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null))
            .SelectMany(node =>
            {
                var assignment = string.Equals(node?.NodeType, AccessAssignmentNodeType.NodeType, StringComparison.Ordinal)
                    ? node!.ContentAs<AccessAssignment>(hub.JsonSerializerOptions)
                    : null;
                // The fold applies a grant only to the principal its AccessObject names; a row at
                // this principal's path that names someone else says nothing about their roles.
                if (assignment is null
                    || !string.Equals(assignment.AccessObject, deniedUserId, StringComparison.Ordinal))
                    return Observable.Return<string?>(DisagreementNote(partition, deniedUserId, expected));
                // As the fold does: a role that is also DENIED in the same grant is not held.
                var denied = assignment.Roles
                    .Where(r => r.Denied && !string.IsNullOrEmpty(r.Role))
                    .Select(r => r.Role)
                    .ToImmutableHashSet(StringComparer.Ordinal);
                var held = assignment.Roles
                    .Where(r => !r.Denied && !string.IsNullOrEmpty(r.Role) && !denied.Contains(r.Role))
                    .Select(r => r.Role)
                    .Distinct(StringComparer.Ordinal)
                    .ToImmutableList();
                // Settled only on evidence that cannot be stale: the built-in roles' permissions are
                // fixed. A custom role is read from a cached role stream and may lag the edit that
                // gave it the permission, so it keeps the disagreement note.
                if (held.Any(id => !BuiltInRolePermissions.ContainsKey(id)))
                    return Observable.Return<string?>(DisagreementNote(partition, deniedUserId, expected));
                var permissions = held.Aggregate(Permission.None, (acc, id) => acc | BuiltInRolePermissions[id]);
                return Observable.Return<string?>(WouldAuthorize(permissions, permission)
                    ? DisagreementNote(partition, deniedUserId, expected)
                    : SettledNote(expected, deniedUserId, held, permission, partition, locale));
            })
            .Catch<string?, Exception>(_ => Observable.Return<string?>(DisagreementNote(partition, deniedUserId, expected)));
    }

    /// <summary>The fixed permissions of the built-in roles — the only roles whose definition a
    /// settled diagnosis may rely on (#6637).</summary>
    private static readonly ImmutableDictionary<string, Permission> BuiltInRolePermissions =
        new[] { Role.Admin, Role.Editor, Role.Viewer, Role.Commenter, Role.PlatformAdmin }
            .ToImmutableDictionary(r => r.Id, r => r.Permissions, StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="held"/> authorizes a write that requires <paramref name="required"/>,
    /// by the write authorizer's own predicate (<c>RlsNodeValidator.CheckPermission</c>): Comment is
    /// granted by Comment, Update or Sync; Create, Update and Delete also by Sync.
    /// </summary>
    private static bool WouldAuthorize(Permission held, Permission required) => required switch
    {
        Permission.Comment => held.HasFlag(Permission.Comment) || held.HasFlag(Permission.Update) || held.HasFlag(Permission.Sync),
        Permission.Create or Permission.Update or Permission.Delete or PermissionDemand.UpdateOrDelete
            => required.IsMetBy(held) || held.HasFlag(Permission.Sync),
        _ => required.IsMetBy(held),
    };

    /// <summary>
    /// The note for a refusal the principal's own readable grant does NOT contradict: its roles do
    /// not carry the refused permission, so the denial is a settled decision (#6637).
    /// </summary>
    private static string SettledNote(
        string grantPath, string deniedUserId, IReadOnlyList<string> roles, Permission permission,
        string partition, string? locale)
        => LocalizationCatalog.Get("access.denial.rolesLackPermission", locale,
            grantPath, deniedUserId,
            roles.Count == 0 ? "—" : string.Join(", ", roles),
            permission, partition);

    /// <summary>The #4061 note: the durable store holds a grant the fold did not honour.</summary>
    private static string DisagreementNote(string partition, string deniedUserId, string expected)
    {
        // 🚨 It says what it SAW, and names both causes rather than picking one. This probe reads
        // PATHS, not content — so "the fold read a stale snapshot" and "that node is not a grant
        // the fold can read" are equally consistent with the evidence, and asserting the first
        // would send a reader to retry a state that retrying cannot fix.
        return $"🚨 '{partition}/{AccessSegment}' holds a node at '{expected}' — the path a grant "
               + $"for '{deniedUserId}' is minted under — that this permission check did not "
               + "honour. The durable store and the permission fold disagree, so this denial is "
               + "not a settled decision about your access. Two known causes: the fold answered "
               + "from a snapshot older than the write that granted it (retrying the same "
               + "operation normally succeeds), or that node is not a readable AccessAssignment "
               + "(its content degraded to untyped JSON, so the fold skips it and retrying will "
               + "not help). Please report it with this message (MeshWeaver#4061).";
    }

    /// <summary>The id suffix <c>SpacePostCreationHandler</c> mints a creator grant under —
    /// <c>{principal}_Access</c> — which is what puts the principal in the grant's PATH.</summary>
    private const string AccessIdSuffix = "_Access";

    /// <summary>
    /// The static/config node served at a partition path, or <c>null</c> — a definition-only entry
    /// (a NodeType registered at its catalog's bare partition name) is a type definition, not a
    /// partition root, and must not answer an existence probe.
    /// </summary>
    private static MeshNode? StaticRootAt(IMessageHub hub, string partition) =>
        hub.ServiceProvider.FindStaticNode(partition) is { IsDefinitionOnly: false } served ? served : null;

    /// <summary>The satellite folder every access grant lives under.</summary>
    private const string AccessSegment = "_Access";

    /// <summary>
    /// The per-partition <see cref="MeshWeaver.Mesh.Security.PartitionAccessPolicy"/> node id —
    /// mirrors <c>PackageInstaller.PartitionPolicyId</c> (which lives in a package this project
    /// must not reference).
    /// </summary>
    private const string PartitionPolicySegment = "_Policy";

    /// <summary>
    /// First path segment (the top-level partition). Mirrors
    /// <c>PostgreSqlPartitionStorageProvider.GetFirstSegment</c>.
    /// </summary>
    private static string? GetFirstSegment(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var normalized = path.Trim('/');
        if (normalized.Length == 0) return null;
        var slash = normalized.IndexOf('/');
        return slash < 0 ? normalized : normalized[..slash];
    }


    /// <summary>
    /// Identity for the operation — explicit request identity first
    /// (CreatedBy/UpdatedBy), then the authenticated session context. Same precedence as
    /// <see cref="RlsNodeValidator"/> so the System bypass agrees across validators.
    /// </summary>
    private static string? GetUserId(NodeValidationContext context)
    {
        var requestUserId = context.Request switch
        {
            CreateNodeRequest createReq => createReq.CreatedBy,
            _ => null
        };
        if (!string.IsNullOrEmpty(requestUserId))
            return requestUserId;

        return string.IsNullOrEmpty(context.AccessContext?.ObjectId)
            ? null
            : context.AccessContext.ObjectId;
    }
}
