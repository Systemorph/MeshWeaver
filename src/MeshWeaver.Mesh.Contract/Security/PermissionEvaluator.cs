using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Data;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// Static algorithm — the row-level-security permission evaluator. Pure
/// functions over <see cref="IMessageHub"/> + the process-wide
/// <see cref="IMeshNodeStreamCache"/>; no per-hub service instance, no
/// IMemoryCache layer. Per-scope state lives entirely in the cache via
/// <c>cache.GetQuery($"$security-access:{scope}", ...)</c> /
/// <c>cache.GetQuery($"$security-policy:{scope}", ...)</c> — shared across
/// every hub in the process.
///
/// <para>Application code never calls these directly — go through
/// <see cref="HubPermissionExtensions"/> (<c>hub.CheckPermission</c> /
/// <c>hub.GetEffectivePermissions</c>).</para>
/// </summary>
internal static partial class PermissionEvaluator
{
    // Built-in role definitions — fast in-memory path for the common case
    // (most prod tenants don't define custom Role MeshNodes).
    private static readonly Dictionary<string, Role> BuiltInRoles = new()
    {
        { "Admin", Role.Admin },
        { "Editor", Role.Editor },
        { "Viewer", Role.Viewer },
        { "Commenter", Role.Commenter },
        { "PlatformAdmin", Role.PlatformAdmin }
    };

    /// <summary>Whether <paramref name="roleId"/> is a built-in role (Admin, Editor, Viewer, Commenter, PlatformAdmin).</summary>
    internal static bool IsBuiltInRole(string roleId) => BuiltInRoles.ContainsKey(roleId);

    /// <summary>
    /// Whether <paramref name="roleRef"/>, granted at <paramref name="grantScope"/>, resolves to a role in
    /// <paramref name="roleNodes"/> by the fold's own rule (<see cref="RoleResolution"/>): built in, named by path,
    /// declared at <c>Role/{id}</c>, or declared at or above the scope. A diagnostic that reports an undeclared role
    /// asks this, so it cannot call a role declared when the fold would not resolve it.
    /// </summary>
    internal static bool ResolvesRole(IReadOnlyList<MeshNode> roleNodes, JsonSerializerOptions options, string roleRef, string? grantScope)
        => RoleResolution.Resolve(roleNodes, node => DeserializeRole(node, options), roleRef, grantScope, BuiltInRoles, ambiguity: null) is not null;

    private static readonly IReadOnlyDictionary<string, Permission> BuiltInRolePerms =
        BuiltInRoles.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Permissions, StringComparer.Ordinal);

    // Sanctioned dedicated identity for the IMeshNodeStreamCache hydrator;
    // granted Read only (see MeshNodeCacheIdentity in Hosting). Inlined as a
    // string literal to keep this class in Mesh.Contract — moving the
    // identity here would require pulling internal Hosting types up.
    private const string MeshNodeCacheIdentityAddress = "cache/mesh-node-cache";

    /// <summary>
    /// The platform scope. A "global admin" is, canonically, an admin on the
    /// <b>Admin partition</b> — <see cref="Permission.All"/> at this scope, granted
    /// by an <c>AccessAssignment</c> in the <c>Admin/_Access</c> namespace, reported by
    /// <c>hub.IsGlobalAdmin()</c>. The Admin partition is a standard partition holding
    /// platform-level data (invitations, inbox, models, global settings).
    ///
    /// <para>🚨 A global admin is NOT a data superuser, and there is NO global-admin
    /// short-circuit in <see cref="GetEffectivePermissions(IMessageHub,string,string)"/>.
    /// Being admin here grants NOTHING anywhere else — in particular <b>no Read on any
    /// other node</b>. That falls straight out of how scope works: a grant's scope is its
    /// own <c>{scope}/_Access</c> namespace (see <c>ComputeScopeRoles</c>) and only the
    /// ancestors of the target path are consulted (<c>GetScopeHierarchy</c>), so an
    /// <c>Admin/_Access</c> grant is simply never in a space's or user's scope walk.
    /// Purchased/gated content is therefore gated for admins too — entitlement is a record,
    /// never a side effect of being an admin. The ONLY blanket short-circuits below are for
    /// <see cref="WellKnownUsers.System"/> and a hub's own sync credential.</para>
    ///
    /// <para>Pinned by <c>AdminPartitionAdminTests.PlatformAdmin_HasNoStandingAccessToSpacesOrUsers</c>
    /// and <c>…_GrantsNoReadOnAnyOtherNode</c>. Documented in Doc/Architecture/AccessControl.md.
    /// Emergency cross-partition access is an explicit elevation (break-glass), never standing
    /// permission — do not "restore" a superuser branch here.</para>
    /// </summary>
    internal const string AdminScope = "Admin";

    private const string RoleQueryId = SecurityQueries.RolesQueryId;

    // Group access is resolved GLOBALLY — a group defined in one partition can be granted in
    // another (cross-partition licensing), so we read EVERY GroupMembership node (as System, like
    // the other $security-* queries) and expand the viewer's transitive group set in-memory. This
    // mirrors the Postgres rebuild, which reads memberships from the global auth mirror.
    private const string GroupMembershipNodeType = SecurityQueries.GroupMembershipNodeType;
    private const string MembershipQueryId = SecurityQueries.MembershipsQueryId;

    // Per-gated-type cached query key prefix — one shared upstream subscription per gated node
    // type, process-wide, like every other $security-* query.
    private const string GatedQueryPrefix = SecurityQueries.GatedNodesQueryIdPrefix;

    #region Public surface

    public static IObservable<bool> HasPermission(IMessageHub hub, string nodePath, Permission permission)
    {
        if (permission == Permission.None)
            return Observable.Return(true);
        var userId = ResolveUserId(hub);
        return HasPermission(hub, nodePath, userId, permission);
    }

    public static IObservable<bool> HasPermission(IMessageHub hub, string nodePath, string userId, Permission permission)
    {
        if (permission == Permission.None)
            return Observable.Return(true);
        return GetEffectivePermissions(hub, nodePath, userId)
            .Select(p => permission.IsMetBy(p));
    }

    public static IObservable<Permission> GetEffectivePermissions(IMessageHub hub, string nodePath)
    {
        var userId = ResolveUserId(hub);
        return GetEffectivePermissions(hub, nodePath, userId);
    }

    public static IObservable<Permission> GetEffectivePermissions(IMessageHub hub, string nodePath, string userId)
    {
        nodePath = ToMeshPath(nodePath);
        if (string.IsNullOrEmpty(userId))
            userId = WellKnownUsers.Anonymous;

        // System identity has full access — literally every permission, including the
        // privileged grants (Sync, Compile) deliberately excluded from Permission.All. An
        // explicit CheckPermission(System, Compile/Sync) must pass; the infra recompile that
        // fills the assembly cache runs under this identity.
        if (userId == WellKnownUsers.System)
            return Observable.Return(Permission.All | Permission.Sync | Permission.Compile);

        // MeshNodeCache's hydrator identity — granted Read only.
        if (userId == MeshNodeCacheIdentityAddress)
            return Observable.Return(Permission.Read);

        // 🚨 THE instance-level anonymous switch (Access:DenyAnonymous — AnonymousAccess). On a
        // deployment that states it, the logged-out subject holds NOTHING anywhere: no Anonymous
        // grant, no PartitionAccessPolicy.PublicRead, no NodeTypeGate public surface is consulted.
        // It sits HERE, at the entry every permission question passes through (the delivery gate,
        // AnonymousGate, the RLS node validator, CheckPermission), and ABOVE the fold, so no grant a
        // package installs later can reopen it. The Public leg a signed-in user's fold recurses
        // into goes through GetEffectivePermissionsCore, never through this entry, so a signed-in
        // user's inherited Public grants are untouched. Configuration is read only for the
        // anonymous subject — a signed-in caller's check never pays for it.
        // A VIRTUAL ambient context names its logged-out visitor (guest-…) rather than Anonymous,
        // and callers such as MeshNodeStreamCache pass `captured.ObjectId` straight in — so the
        // caller's ambient context is consulted too, or a virtual visitor would fold as signed in.
        var ambientAccess = hub.ServiceProvider.GetService<AccessService>();
        if (AnonymousAccess.Refuses(hub.ServiceProvider, userId,
                ambientAccess?.Context ?? ambientAccess?.CircuitContext))
            return Observable.Return(Permission.None);

        // 🚨 Every service the fold needs is resolved HERE, ONCE, on the caller's thread — never
        // inside a selector (#2679). The fold is long-lived by design (it re-emits on every
        // AccessAssignment change — see Doc/Architecture/PermissionApi), while the hub's DI scope
        // is not: a hub deactivating, an area disposing or a pod rolling disposes that scope while
        // the fold is still subscribed, and a GetRequiredService inside the SelectMany below (the
        // recursive Public leg, GetRole) then threw the container's ObjectDisposedException straight
        // into the subscriber's render chain on the very next emission. Every dependency travels
        // in `services` from here on — the Public leg and GetRole included — so a subscribed fold
        // never touches the scope again.
        var services = ResolveFoldServices(hub);

        // 🛡️ The API-token SCOPE cap (ApiTokenScope): a token that carries scopes holds at most
        // what they allow, whatever its owner's grants say. Read off the SAME snapshot the clamp
        // reads (captured on the caller's thread), applied to every emission of the fold — so a
        // grant made later still cannot lift a scoped token past its cap. Null for an unscoped
        // caller: the fold is then exactly what it was before scopes existed.
        var scopeCap = ApiTokenScope.PermissionCap(services.CapturedContext ?? services.CapturedCircuitContext);

        return (scopeCap is { } cap
                ? GetEffectivePermissionsCore(hub, nodePath, userId, services).Select(p => p & cap).DistinctUntilChanged()
                : GetEffectivePermissionsCore(hub, nodePath, userId, services))
            // The DI-scope half of the teardown contract (Doc/Architecture/ControlledIoPooling →
            // "The mesh teardown drains THREE things"): a fold that faults with an
            // ObjectDisposedException while the hub's OWN scope has been disposed is a hub going
            // away, not a permission failure — the same probe-gated classification
            // MessageHub.HandleInitialize makes for #2444 and RoutingGrain for #2638. It terminates
            // as the framework's typed hub-disposal signal (HubDisposingException — "the address
            // may reactivate; retry"), which every consumer already classifies as benign teardown:
            // the layout host serves its named transient frame at Debug, MessageService NACKs
            // ShuttingDown, CheckPermissionOutcome answers Undetermined. 🚨 Probe-gated on purpose:
            // an ObjectDisposedException from an unrelated disposed dependency on a LIVE scope is a
            // real defect and still faults the fold as one.
            .Catch<Permission, Exception>(ex => hub.IsTerminatedByScopeTeardown(ex)
                ? Observable.Throw<Permission>(new HubDisposingException(
                    hub.Address, $"the permission fold for '{nodePath}'", ex))
                : Observable.Throw<Permission>(ex));
    }

    /// <summary>
    /// Everything a SUBSCRIBED fold needs, resolved once per
    /// <see cref="GetEffectivePermissions(IMessageHub,string,string)"/> call on the caller's thread
    /// (<see cref="ResolveFoldServices"/>) and carried through the recursion. The fold must never
    /// resolve from <c>hub.ServiceProvider</c> after that point — see #2679.
    /// </summary>
    private sealed record FoldServices(
        IMeshNodeStreamCache Cache,
        ILogger? Logger,
        RoleAmbiguityLog? RoleAmbiguity,
        JsonSerializerOptions Options,
        IReadOnlyList<MeshNode> StaticNodes,
        IReadOnlyDictionary<string, PartitionAccessPolicy> StaticPolicies,
        IReadOnlyList<NodeTypeGate> Gates,
        ImmutableDictionary<string, string> StaticGatedNodes,
        AccessContext? CapturedContext,
        AccessContext? CapturedCircuitContext);

    private static FoldServices ResolveFoldServices(IMessageHub hub)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();

        // Type-declared subtree gates (issue #701). EMPTY on every mesh that declares none, and
        // every branch of the fold short-circuits on that — a deployment without gates runs the
        // exact fold it ran before, subscribes no extra query and pays nothing.
        var gates = CollectGates(hub);

        return new FoldServices(
            hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>(),
            hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("MeshWeaver.Mesh.Security.PermissionEvaluator"),
            hub.ServiceProvider.GetService<RoleAmbiguityLog>(),
            hub.JsonSerializerOptions,
            CollectStaticAccessAssignments(hub),
            CollectStaticPolicies(hub),
            gates,
            CollectStaticGatedNodes(hub, gates),
            // 🚨 Capture AccessContext on the CALLER'S thread before any Rx
            // scheduler hop. AsyncLocal does NOT flow through SubscribeOn/
            // ObserveOn — when the .Select lambdas in the fold land on TaskPool
            // (because cache.GetQuery uses SubscribeOn(TaskPoolScheduler)),
            // accessService.Context is null or contaminated. CircuitContext is
            // mesh-global so it survives, but the request-scoped context carries
            // the two flags the fold reads — IsApiToken (the API-token clamp) and
            // IsHub (the hub-credential early return) — so it has to be snapshotted
            // here. 🚨 AccessContext.Roles is NOT read: a Bearer token's Roles are a
            // mint-time snapshot and carry no authority anywhere in this evaluator.
            // The Public leg of the fold evaluates under the SAME captured viewer
            // context — it is the same viewer's check, and its API-token gate is
            // subsumed by the outer one (own | pub is gated on the combined value).
            accessService?.Context,
            accessService?.CircuitContext);
    }

    /// <summary>
    /// The fold proper — every input already resolved into <paramref name="services"/>. Recursion
    /// (the Public leg) and custom-role lookups stay inside this method and its service-taking
    /// helpers, so nothing here touches <c>hub.ServiceProvider</c>; <paramref name="hub"/> is
    /// only the address and options carrier.
    /// </summary>
    private static IObservable<Permission> GetEffectivePermissionsCore(
        IMessageHub hub, string nodePath, string userId, FoldServices services, bool honourLock = true)
    {
        var (cache, logger, _, options, staticNodes, staticPolicies, gates, staticGatedNodes,
            capturedContext, capturedCircuitContext) = services;

        // 🛡️ Hub credential (ImpersonateAsHub): ObjectId is the hub's OWN mesh address, never a
        // user/group identity — no AccessAssignment ever exists for a hub address. A hub
        // initializes + syncs its own EntityStore under this credential, and a sub-hub subscribes
        // to its parent/owner under it (JsonSynchronizationStream.CreateExternalClient with
        // impersonateAsHub: true). Grant Read on the hub's OWN path and its ANCESTOR scopes (the
        // sync direction) — never siblings or descendants. Returning here also keeps hub self-sync
        // off the cold permission-query path entirely. See AccessControl.md → "Hub credentials".
        var hubCredential = capturedContext ?? capturedCircuitContext;
        if (hubCredential?.IsHub == true
            && string.Equals(userId, hubCredential.ObjectId, StringComparison.Ordinal)
            && IsHubReadableScope(userId, nodePath))
            return Observable.Return(Permission.Read);

        // 🚨 NO SYNCHRONOUS STATIC SEED — the fold's FIRST emission already reflects every runtime
        // grant, deny and policy. It used to emit a "fast" snapshot computed from the STATIC
        // assignments and policies alone, then concat the enriched fold. That snapshot was the
        // verdict for every one-shot consumer — AccessControlPipeline (Take(1)), CheckPermission
        // awaited once, the RLS node validator — so a runtime change that SUBTRACTS (a Denied role,
        // a capping or inheritance-breaking _Policy) never took effect for them while a static
        // grant or a static PublicRead policy supplied the role: the deny was written, read back,
        // and ignored, for as long as the process lived (measured: a runtime Admin deny on a node
        // whose Admin came from a static grant answered Delete=true on every fresh check for 36 s,
        // then forever; the long-lived fold emitted [true, false]). The same snapshot also missed
        // runtime GRANTS layered on a static one, answering a spurious first denial. It is exactly
        // the leg-seed hazard spelled out below, applied to all four legs at once: a seed computed
        // from a subset of the inputs is fail-OPEN on every input that subtracts. Pinned by
        // RuntimeAccessChangeIsEffectiveTest. Static nodes still take part — the assignment leg
        // unions them in, and the static policy map is the fallback inside ComputeRoleState.

        // 🚨 THREE OF THESE FOUR LEGS MUST NEVER BE `StartWith`-SEEDED (issue #2742). CombineLatest
        // emits nothing until every source has, so a leg that starves parks the whole fold — and
        // seeding it empty is the obvious cure, already applied to ObserveGatedNodes below. It does
        // NOT generalise, and the rule that decides it is MONOTONICITY:
        //
        //   a leg may carry an empty seed ⟺ its contribution is purely ADDITIVE.
        //
        // ObserveGatedNodes is the only one that qualifies — GateGrant never subtracts, so an
        // as-yet-unseen gated node simply has no public surface and the pre-load window is strictly
        // more restrictive. Every other leg carries SUBTRACTION as well:
        //
        //   • ObserveEffectiveAssignments — ComputeScopeRoles derives Denied from the SAME nodes as
        //     Granted, so an empty seed drops runtime DENIALS of roles that survive it (a static
        //     grant, the self-partition Admin) → fail-OPEN. It also drops every runtime GRANT,
        //     which is what almost every real grant is: the first emission is then Permission.None,
        //     and because AccessControlPipeline takes the fold's FIRST emission as its verdict
        //     (CheckPermissionOutcome → TakeDecisionOutsideGate → Take(1)), a cold scope answers an
        //     entitled user "Access denied" — the false, actionable-looking verdict #974 exists to
        //     prevent. A hang is a bad answer; a wrong answer is worse.
        //   • ObserveScopePolicies — PermissionCap and BreaksInheritance are RESTRICTIONS, so their
        //     ABSENCE widens: an empty seed falls back to the static policy map, whose missing entry
        //     means cap = ~0 and inheritance unbroken → fail-OPEN.
        //   • ObserveAllMembershipNodes — the subject set decides which DENIALS match as much as
        //     which grants do, so an empty seed drops a group deny while keeping the viewer's direct
        //     grant → fail-OPEN.
        //
        // So the fold's liveness cannot be bought with a seed: there is no permissive seed that is
        // not a hole and no conservative seed that is not a spurious denial. A starving leg's only
        // sound terminal is an ERROR, which the fold already propagates as Undetermined →
        // ErrorType.Unavailable. Pinned by PermissionFoldLegSeedGuardTest; reasoned out in
        // Doc/Architecture/AccessControl → "The convergence contract".
        var enriched = ObserveRoleFold(hub, nodePath, userId, services, honourLock);

        return enriched
            .SelectMany(state =>
            {
                var (roleIds, permissionCap, publicGrant, locked, localRoleIds, roleScopes) = state;

                // 🔒 A locked account holds no effective permission anywhere — its own home partition
                // and every public surface included. Nothing else needs evaluating.
                if (locked)
                    return Observable.Return(Permission.None);

                // Fast path: every role is built-in → resolve synchronously.
                Permission rolePermsValue = Permission.None;
                ImmutableHashSet<string>? customRoleIds = null;
                foreach (var rid in roleIds)
                {
                    if (BuiltInRolePerms.TryGetValue(rid, out var p))
                        rolePermsValue |= p;
                    else
                        customRoleIds = (customRoleIds ?? ImmutableHashSet<string>.Empty).Add(rid);
                }

                // 🚨 This selector runs on EVERY emission of a long-lived fold, so it must not
                // resolve anything from the hub's scope (#2679): both the custom-role lookup and
                // the recursive Public leg take the services resolved once at the entry point.
                IObservable<Permission> rolePerms = customRoleIds is null
                    ? Observable.Return(rolePermsValue)
                    : Observable.Return(rolePermsValue).CombineLatest(
                        customRoleIds
                            .Select(id => GetRole(cache, options, id, roleScopes.GetValueOrDefault(id), services.RoleAmbiguity).Select(r => (Id: id, Role: r)))
                            .MergeInline()
                            // 🔒 Role.IsInheritable: a role declared isInheritable:false confers its
                            // permissions only where it was assigned, never on a descendant.
                            .Where(x => ConfersAt(x.Role, x.Id, localRoleIds))
                            .Aggregate(Permission.None, (acc, x) => acc | x.Role!.Permissions),
                        (builtIn, custom) => builtIn | custom);

                // 🚨 WhenBoth, never Zip: same answer (the first value of each side, once), but no gate
                // around the delivery. Zip forwards an error while holding its gate and takes that gate
                // again when it is disposed. A teardown ends this fold's queries on several threads at
                // once, so the Public leg's error held the Zip gate and waited for the SelectMany gate
                // above, while the subject's own error held the SelectMany gate and waited, disposing
                // this inner, for the Zip gate. Pinned by PermissionFoldTeardownLockOrderTest.
                IObservable<Permission> withPublic = (userId != WellKnownUsers.Anonymous && userId != WellKnownUsers.Public)
                    ? rolePerms.WhenBoth(GetEffectivePermissionsCore(hub, nodePath, WellKnownUsers.Public, services),
                        (own, pub) => own | pub)
                    : rolePerms;

                return withPublic.Select(p =>
                {
                    p &= permissionCap;
                    p |= publicGrant;   // public-read override — precedence over (roles ∩ cap)
                    // Use the snapshot captured on caller's thread, NOT
                    // accessService.Context (AsyncLocal doesn't flow through
                    // the Rx schedulers cache.GetQuery uses).
                    var currentContext = capturedContext ?? capturedCircuitContext;
                    // API-token capability: the token may use the API surface when its NODE
                    // permissions carry Api (a real Viewer/Editor grant) or when THIS path's
                    // public surface does (see PublicSurfaceCarriesApi). Both halves are
                    // recomputed from the live fold on every emission — nothing here reads the
                    // token's own claims.
                    //
                    // 🚨 IT USED TO READ THEM, and that was a staleness hole with a security
                    // side: the escape hatch was `ClaimsCarryApi(ctx)` over AccessContext.Roles,
                    // which for a Bearer request is the role list captured on the ApiToken node
                    // at MINT time (ApiToken.Roles → ValidateTokenResponse.Roles →
                    // UserContextMiddleware). A snapshot answers a question about NOW with a fact
                    // from THEN, and it is wrong in both directions:
                    //   • too RESTRICTIVE — a token minted before its owner was granted anything
                    //     (the ordinary case: most IdPs emit no role claims at all, so
                    //     ApiToken.Roles is empty) could not read a PublicRead partition that the
                    //     same person's browser renders fine, and NO later grant could fix it
                    //     because no later grant rewrites a minted token;
                    //   • too PERMISSIVE — the hatch outlived whatever produced it. A token whose
                    //     mint-time claims carried an Api-bearing role name kept the API surface
                    //     open FOREVER, over the top of a PartitionAccessPolicy that later said
                    //     `api: false`. Taking API reach away could not take it away from the
                    //     tokens that already existed.
                    // Deriving the capability from (publicGrant, permissionCap) — both live,
                    // both anchored to THIS path's scope chain — needs no extra query, no
                    // cross-schema fan-out (Doc/Architecture/CrossSchemaFanOutElimination) and no
                    // re-entry into the fold, so freshness costs nothing per request.
                    if (currentContext?.IsApiToken == true && !p.HasFlag(Permission.Api)
                        && !PublicSurfaceCarriesApi(publicGrant, permissionCap))
                        p = Permission.None;
                    logger?.LogTrace("User {UserId} has permissions {Permissions} on node {NodePath} (cap: {Cap})",
                        userId, p, nodePath, permissionCap);
                    return p;
                });
            })
            .DistinctUntilChanged();
    }

    /// <summary>
    /// 🔑 THE ROLE FOLD — the one place the roles a subject holds at <paramref name="nodePath"/> are
    /// derived. Both <see cref="GetEffectivePermissionsCore"/> (which turns the roles into
    /// permissions, caps them and ORs the public grant in) and <see cref="HoldsAnyRole"/> (which
    /// answers "does the viewer hold role R here?") consume THIS observable, so the two can never
    /// drift: the scope chain, the per-scope deny subtraction, <c>_Policy</c> inheritance breaks,
    /// transitive group membership, declared <c>GrantRule</c>s, the self-partition Admin and the
    /// account lock are all decided here, once. See the leg-seeding notes in
    /// <see cref="GetEffectivePermissionsCore"/> — none of these legs may be seeded.
    /// </summary>
    private static IObservable<(ImmutableHashSet<string> RoleIds, Permission PermissionCap, Permission PublicGrant, bool Locked, ImmutableHashSet<string> LocalRoleIds, ImmutableDictionary<string, string> RoleScopes)> ObserveRoleFold(
        IMessageHub hub, string nodePath, string userId, FoldServices services, bool honourLock)
    {
        var (cache, _, _, options, staticNodes, staticPolicies, gates, staticGatedNodes,
            capturedContext, capturedCircuitContext) = services;
        return Observable.CombineLatest(
                ObserveEffectiveAssignments(hub, cache, nodePath, staticNodes),
                ObserveScopePolicies(hub, cache, nodePath, staticPolicies),
                ObserveAllMembershipNodes(cache, options),
                ObserveGatedNodes(hub, cache, gates, staticGatedNodes),
                ObserveRepositoryOwnedContent(cache, options, nodePath),
                ObserveRuleGrants(cache, options, nodePath),
                // 🔒 The account lock (AccountLock, Admin/_AccountLock): a locked subject holds
                // NOTHING — applied after every other leg, the public grant included. NOT seeded:
                // it subtracts, so an optimistic "unlocked" before the register answers would be an
                // admission window (the monotonicity rule above). Doc/Architecture/AccountLockout.
                honourLock ? ObserveEffectiveLock(hub, userId, services) : Observable.Return(false),
                (nodes, policies, memberships, gatedNodes, repositoryOwned, ruleGrants, locked) =>
                {
                    // Match grants to the viewer OR any group they belong to (transitively). A group
                    // grant's subject is the group path, and memberships live UNDER the group node —
                    // off the target's scope walk, and possibly in another partition — so the group
                    // set is resolved globally here, then folded into the subjects ComputeScopeRoles
                    // matches on. Consistent with the Postgres rebuild's global group expansion.
                    var subjects = ResolveUserGroups(userId, memberships, options).Add(userId);
                    var (granted, denied) = ComputeScopeRoles(subjects, nodes, staticNodes, options);
                    // Declared type-scoped grants (GrantRule) join the GRANTED map at the partition
                    // root's scope — exactly where an AccessAssignment at `{partition}/_Access`
                    // would sit — so every later step (deny subtraction, _Policy caps and
                    // inheritance breaks, the repository-owned write cap) treats them as the
                    // ordinary roles they are.
                    granted = AddRuleGrants(granted, subjects, ruleGrants);
                    return (Granted: granted, Denied: denied, RuntimePolicies: policies, GatedNodes: gatedNodes,
                        RepositoryOwned: repositoryOwned, Locked: locked);
                })
            .Select(snap =>
            {
                var state = ComputeRoleState(snap.Granted, nodePath, userId, capturedContext, capturedCircuitContext, staticPolicies, snap.Denied, snap.RuntimePolicies);
                // 🚨 Content of a SYSTEM-OWNED partition (a one-way `_GitSync`) is written by its
                // importer alone — System, which short-circuits above this fold — so no ROLE may
                // confer Create/Update/Delete on it, whatever grants exist (#5140). A cap rather
                // than a validator so that every seam that asks this fold — the RLS node
                // validator, the [RequiresPermission] delivery gate on a patch, the delete
                // pre-flight, the menus — gets the same answer. See RepositoryOwnedWriteCap.
                var cap = snap.RepositoryOwned
                    ? state.PermissionCap & ~RepositoryOwnedWriteCap
                    : state.PermissionCap;
                // The gate contributes to the PUBLIC grant — ORed in after (roles ∩ cap), exactly
                // like PartitionAccessPolicy.PublicRead — so a declared public surface needs no
                // role and no AccessAssignment row of any kind. It only ever ADDS Read.
                return (state.RoleIds, PermissionCap: cap,
                    state.PublicGrant | GateGrant(gates, snap.GatedNodes, nodePath), snap.Locked, state.LocalRoleIds, state.RoleScopes);
            });
    }

    /// <summary>
    /// Whether a role the fold put in the subject's role set at a path actually CONFERS there:
    /// the role must be declared (built-in or a <c>Role</c> node — an undeclared id confers
    /// nothing), and a role declared <c>isInheritable: false</c> confers only where it was assigned
    /// (<paramref name="localRoleIds"/>), never on a descendant. Shared by the permission fold and
    /// <see cref="HoldsAnyRole"/> so the two read the flag identically.
    /// </summary>
    private static bool ConfersAt(Role? role, string roleId, ImmutableHashSet<string> localRoleIds)
        => role is not null && (role.IsInheritable || localRoleIds.Contains(roleId));

    /// <summary>
    /// Live: whether <paramref name="userId"/> holds <paramref name="roleId"/> at
    /// <paramref name="nodePath"/>, decided by <see cref="ObserveRoleFold"/> — the SAME fold the
    /// permissions come from. Holding a role is a statement about ROLES, not permissions: a
    /// <c>_Policy</c> cap that clamps permissions does not take a role away, while an inheritance
    /// break, a deny at or below the grant and an account lock do (they remove it from the fold's
    /// role set). For a signed-in subject a role granted to <see cref="WellKnownUsers.Public"/>
    /// counts too, exactly as the permission fold ORs the Public leg in.
    /// </summary>
    public static IObservable<bool> HoldsRole(IMessageHub hub, string nodePath, string userId, string roleId)
        => string.IsNullOrEmpty(roleId) ? Observable.Return(false) : HoldsAnyRole(hub, nodePath, userId, [roleId]);

    /// <summary>
    /// Live: whether <paramref name="userId"/> holds ANY of <paramref name="roleIds"/> at <paramref name="nodePath"/> — ONE
    /// <see cref="ObserveRoleFold"/> (plus the Public leg) for the whole set, never one per role. An empty set asks for
    /// nothing and is refused by the caller-facing extension; here it answers false (fail closed).
    /// </summary>
    public static IObservable<bool> HoldsAnyRole(IMessageHub hub, string nodePath, string userId, IReadOnlyCollection<string> roleIds)
    {
        var roles = roleIds.Where(r => !string.IsNullOrEmpty(r)).ToImmutableHashSet(StringComparer.Ordinal);
        if (roles.IsEmpty)
            return Observable.Return(false);
        nodePath = ToMeshPath(nodePath);
        if (string.IsNullOrEmpty(userId))
            userId = WellKnownUsers.Anonymous;

        // System is the infrastructure identity with every permission; it holds every role too, so a
        // server-side step running as System is never refused by a role it cannot be granted. A
        // viewer-facing check never runs as System (authorize as the caller, execute as System).
        if (userId == WellKnownUsers.System)
            return Observable.Return(true);
        // The cache hydrator and a hub credential are not people and hold no role.
        if (userId == MeshNodeCacheIdentityAddress)
            return Observable.Return(false);

        var ambientAccess = hub.ServiceProvider.GetService<AccessService>();
        if (AnonymousAccess.Refuses(hub.ServiceProvider, userId,
                ambientAccess?.Context ?? ambientAccess?.CircuitContext))
            return Observable.Return(false);

        var services = ResolveFoldServices(hub);
        var hubCredential = services.CapturedContext ?? services.CapturedCircuitContext;
        if (hubCredential?.IsHub == true
            && string.Equals(userId, hubCredential.ObjectId, StringComparison.Ordinal))
            return Observable.Return(false);

        var own = HeldBySubject(hub, nodePath, userId, roles, services);
        // The fold ORs a signed-in subject's own roles with the Public leg's, and a role granted to Public is held by
        // every signed-in viewer for the same reason. 🔒 The LOCK is the subject's own and is applied AFTER the OR, as the
        // permission fold applies it after the public grant: a locked account holds nothing, Public's roles included.
        var answer = userId == WellKnownUsers.Anonymous || userId == WellKnownUsers.Public
            ? own.Select(x => !x.Locked && x.Held)
            : own.CombineLatest(HeldBySubject(hub, nodePath, WellKnownUsers.Public, roles, services),
                (mine, pub) => !mine.Locked && (mine.Held || (!pub.Locked && pub.Held)));
        return answer
            .DistinctUntilChanged()
            .Catch<bool, Exception>(ex => hub.IsTerminatedByScopeTeardown(ex)
                ? Observable.Throw<bool>(new HubDisposingException(
                    hub.Address, $"the role fold for '{string.Join(",", roles)}' on '{nodePath}'", ex))
                : Observable.Throw<bool>(ex));
    }

    /// <summary>One subject's leg: whether its account is locked, and whether it holds any of the roles (declared and,
    /// for a non-inheritable role, assigned on the path's own scope).</summary>
    private static IObservable<(bool Locked, bool Held)> HeldBySubject(
        IMessageHub hub, string nodePath, string subject, ImmutableHashSet<string> roles, FoldServices services)
        => ObserveRoleFold(hub, nodePath, subject, services, honourLock: true)
            .Select(state =>
            {
                if (state.Locked)
                    return Observable.Return((Locked: true, Held: false));
                var candidates = roles.Intersect(state.RoleIds);
                if (candidates.IsEmpty)
                    return Observable.Return((Locked: false, Held: false));
                return candidates
                    .Select(id => GetRole(services.Cache, services.Options, id, state.RoleScopes.GetValueOrDefault(id), services.RoleAmbiguity).Select(role => ConfersAt(role, id, state.LocalRoleIds)))
                    .MergeInline()
                    .Any(confers => confers)
                    .Select(held => (Locked: false, Held: held));
            })
            .Switch()
            .DistinctUntilChanged();

    public static IObservable<Role?> GetRole(IMessageHub hub, string roleId)
    {
        if (string.IsNullOrEmpty(roleId))
            return Observable.Return<Role?>(null);
        if (BuiltInRoles.TryGetValue(roleId, out var builtIn))
            return Observable.Return<Role?>(builtIn);

        // Resolved ONCE, at call time on a live hub — the fold's own lookups go through the
        // service-taking overload below with the cache they already hold (#2679).
        // No grant scope: only Role/{id} and an explicit path resolve, never a same-id node
        // somewhere in the mesh (RoleResolution).
        return GetRole(hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>(), hub.JsonSerializerOptions, roleId,
            grantScope: null, hub.ServiceProvider.GetService<RoleAmbiguityLog>());
    }

    /// <summary>
    /// <see cref="GetRole(IMessageHub,string)"/> over an already-resolved cache — the overload the
    /// subscribed fold uses, so a custom-role lookup on a later emission never resolves from a scope
    /// that may since have been disposed.
    /// <para>🔒 Resolved by the PATH of the declaring node for a grant at <paramref name="grantScope"/>
    /// (<see cref="RoleResolution"/>), never by the first same-id node the global query returns: a
    /// Role node with the same id in any partition its author can write must not decide what the
    /// role confers.</para>
    /// </summary>
    private static IObservable<Role?> GetRole(IMeshNodeStreamCache cache, JsonSerializerOptions options, string roleId,
        string? grantScope, RoleAmbiguityLog? ambiguity)
    {
        if (string.IsNullOrEmpty(roleId))
            return Observable.Return<Role?>(null);
        if (BuiltInRoles.TryGetValue(roleId, out var builtIn))
            return Observable.Return<Role?>(builtIn);

        return ObserveAllRoleNodes(cache, options)
            .Take(1)
            .Select(nodes => RoleResolution.Resolve(
                nodes, node => DeserializeRole(node, options), roleId, grantScope, BuiltInRoles, ambiguity));
    }

    public static IObservable<Role> GetRoles(IMessageHub hub)
    {
        return ObserveAllRoleNodes(hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>(), hub.JsonSerializerOptions)
            .Take(1)
            .SelectMany(nodes =>
            {
                var seen = ImmutableHashSet<string>.Empty;
                var result = ImmutableList<Role>.Empty;
                foreach (var br in BuiltInRoles.Values)
                {
                    seen = seen.Add(br.Id);
                    result = result.Add(br);
                }
                // The same declaration a scope-less resolution prefers, whatever order the query returned.
                foreach (var node in RoleResolution.InPreferenceOrder(nodes))
                {
                    var r = DeserializeRole(node, hub.JsonSerializerOptions);
                    if (r == null || seen.Contains(r.Id))
                        continue;
                    seen = seen.Add(r.Id);
                    result = result.Add(r);
                }
                return result;
            });
    }

    /// <summary>
    /// Whether the API surface reaches <paramref name="nodePath"/>: the AND of every
    /// <see cref="PartitionAccessPolicy"/> cap on its scope chain (a scope that breaks inheritance
    /// resets it) still carries <see cref="Permission.Api"/>. This is the POLICY half of the API-token
    /// clamp, independent of any role grant — a scope that sets <c>api: false</c> is "not reachable
    /// through the API" whoever is asking and whatever admitted the read (a node type's own rule, an
    /// own-scope shortcut). The grant half stays in the fold. Reads the same scope-policy chain the
    /// fold reads, so the two never disagree about which policy applies.
    /// </summary>
    /// <param name="hub">The hub whose policies are read (the mesh hub).</param>
    /// <param name="nodePath">The node path.</param>
    /// <returns>Live: true while the scope chain's cap carries <see cref="Permission.Api"/>.</returns>
    public static IObservable<bool> GetApiCapability(IMessageHub hub, string nodePath)
    {
        var path = ToMeshPath(nodePath);
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var staticPolicies = CollectStaticPolicies(hub);
        return ObserveScopePolicies(hub, cache, path, staticPolicies)
            .Select(runtimePolicies =>
            {
                // ALL BITS = no cap, exactly as ComputeRoleState folds it.
                var cap = (Permission)~0;
                foreach (var scope in GetScopeHierarchy(path))
                {
                    PartitionAccessPolicy? policy = null;
                    if (runtimePolicies.TryGetValue(scope, out var rp))
                        policy = rp;
                    else if (staticPolicies.TryGetValue(scope, out var sp))
                        policy = sp;
                    if (policy is null)
                        continue;
                    if (policy.BreaksInheritance)
                        cap = (Permission)~0;
                    cap &= policy.GetPermissionCap();
                }
                return cap.HasFlag(Permission.Api);
            })
            .DistinctUntilChanged();
    }

    /// <summary>
    /// 🛡️ Whether a policy that RESTRICTS sits on the path BELOW <paramref name="ancestorPath"/> down
    /// to <paramref name="descendantPath"/>: a scope strictly beneath the ancestor and at or above the
    /// descendant whose <c>_Policy</c> breaks inheritance or caps any permission. Reads the same
    /// runtime-then-static policy chain the fold reads, so the two never disagree about which policy
    /// applies. A delegation that decides a path by an ancestor's permissions (satellite access
    /// follows its main node) uses this to know when the scopes it skipped would have answered
    /// differently. Additive policies (<c>PublicRead</c>) never count: they cannot make the
    /// descendant stricter.
    /// </summary>
    /// <param name="hub">The hub whose policies are read (the mesh hub).</param>
    /// <param name="ancestorPath">The path whose permissions are delegated to.</param>
    /// <param name="descendantPath">The path the decision is about.</param>
    /// <returns>Live: true while such a policy exists; false when the descendant is not strictly
    /// beneath the ancestor.</returns>
    public static IObservable<bool> ObserveRestrictingPolicyBetween(
        IMessageHub hub, string ancestorPath, string descendantPath)
    {
        if (ScopesBetween(ancestorPath, descendantPath) is not { } scopes)
            return Observable.Return(false);
        var (descendant, between) = scopes;
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var staticPolicies = CollectStaticPolicies(hub);
        return ObserveScopePolicies(hub, cache, descendant, staticPolicies)
            .Select(runtimePolicies => between.Any(scope =>
            {
                var policy = runtimePolicies.TryGetValue(scope, out var rp) ? rp
                    : staticPolicies.TryGetValue(scope, out var sp) ? sp
                    : null;
                return policy is not null
                       && (policy.BreaksInheritance || policy.GetPermissionCap() != (Permission)~0);
            }))
            .DistinctUntilChanged();
    }

    /// <summary>
    /// 🛡️ The assignment twin of <see cref="ObserveRestrictingPolicyBetween"/>: whether a role is
    /// DENIED to <paramref name="userId"/> — directly or through any group they belong to,
    /// transitively — on a scope strictly beneath <paramref name="ancestorPath"/> and at or above
    /// <paramref name="descendantPath"/>, where it removes a role the subject HOLDS at that scope
    /// (granted at or above it, by an assignment or a declared GrantRule). Such a denial subtracts
    /// that role from everything the descendant inherits, so a delegation that decides the
    /// descendant by the ancestor's permissions alone would never see it; a denial of a role the
    /// subject does not hold there removes nothing and does not count
    /// (<see cref="RemovesAHeldRole"/>). Reads the same assignment, rule-grant, policy and membership legs, and the
    /// same subject expansion, as the fold, so the two never disagree about which denial applies —
    /// including the fold's <see cref="WellKnownUsers.Public"/> leg: for a signed-in caller (neither
    /// Anonymous nor Public) a role denied to Public, or to a group Public belongs to, counts too.
    /// </summary>
    /// <param name="hub">The hub whose assignments are read (the mesh hub).</param>
    /// <param name="ancestorPath">The path whose permissions are delegated to.</param>
    /// <param name="descendantPath">The path the decision is about.</param>
    /// <param name="userId">The identity the decision is for.</param>
    /// <returns>Live: true while such a denial exists; false when the descendant is not strictly
    /// beneath the ancestor.</returns>
    public static IObservable<bool> ObserveDeniedRoleBetween(
        IMessageHub hub, string ancestorPath, string descendantPath, string userId)
    {
        if (string.IsNullOrEmpty(userId) || ScopesBetween(ancestorPath, descendantPath) is not { } scopes)
            return Observable.Return(false);
        var (descendant, between) = scopes;
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var options = hub.JsonSerializerOptions;
        var staticNodes = CollectStaticAccessAssignments(hub);
        var staticPolicies = CollectStaticPolicies(hub);
        return Observable.CombineLatest(
                ObserveEffectiveAssignments(hub, cache, descendant, staticNodes),
                ObserveAllMembershipNodes(cache, options),
                ObserveRuleGrants(cache, options, descendant),
                ObserveScopePolicies(hub, cache, descendant, staticPolicies),
                (nodes, memberships, ruleGrants, runtimePolicies) =>
                {
                    bool DeniedBetween(string subject)
                    {
                        var subjects = ResolveUserGroups(subject, memberships, options).Add(subject);
                        var (granted, denied) = ComputeScopeRoles(subjects, nodes, staticNodes, options);
                        granted = AddRuleGrants(granted, subjects, ruleGrants);
                        return RemovesAHeldRole(
                            granted, denied, descendant, between, subject, staticPolicies, runtimePolicies);
                    }
                    // The fold ORs a signed-in caller's own roles with the Public leg, and a denial to
                    // Public narrows that leg at the descendant — so it is an intervening denial for the
                    // caller too. A true only asks for the landing check, which folds the descendant
                    // exactly.
                    return DeniedBetween(userId)
                           || (userId != WellKnownUsers.Anonymous && userId != WellKnownUsers.Public
                               && DeniedBetween(WellKnownUsers.Public));
                })
            .DistinctUntilChanged();
    }

    /// <summary>
    /// Whether the denials on <paramref name="between"/> change the roles the subject holds at
    /// <paramref name="nodePath"/>. Decided by the fold's OWN role computation,
    /// <see cref="ComputeRoleState"/>, run twice over the same live grants and policies — once with
    /// every denial, once without those on the scopes in between — so it cannot drift from what the
    /// fold does: an inheritance break anywhere on the path (above the main node included) clears
    /// what it clears, a grant deeper than a denial re-grants, and the self-scope Admin is added
    /// where the fold adds it. A denial that removes nothing must not force the landing check: that
    /// check folds the landing alone and would lose the surfaces the main node carries without any
    /// role (a type gate's public cover), refusing a satellite the denial never touched (review of
    /// #7723).
    /// </summary>
    private static bool RemovesAHeldRole(
        ImmutableDictionary<string, ImmutableHashSet<string>> granted,
        ImmutableDictionary<string, ImmutableHashSet<string>> denied,
        string nodePath, ImmutableList<string> between, string subject,
        IReadOnlyDictionary<string, PartitionAccessPolicy> staticPolicies,
        ImmutableDictionary<string, PartitionAccessPolicy> runtimePolicies)
    {
        var withEveryDenial = ComputeRoleState(
            granted, nodePath, subject, null, null, staticPolicies, denied, runtimePolicies).RoleIds;
        var withoutTheDenialsBetween = ComputeRoleState(
            granted, nodePath, subject, null, null, staticPolicies, denied.RemoveRange(between), runtimePolicies).RoleIds;
        return !withEveryDenial.SetEquals(withoutTheDenialsBetween);
    }

    /// <summary>
    /// The scopes strictly beneath <paramref name="ancestorPath"/> and at or above
    /// <paramref name="descendantPath"/>, with the normalised descendant; null when the descendant
    /// is not strictly beneath the ancestor. Both paths are normalised with the fold's own segment
    /// rules (<see cref="GetScopeHierarchy"/> drops empty segments), so a doubled or edge '/' in
    /// either spelling cannot make the ancestry test disagree with the scopes the fold reads.
    /// </summary>
    private static (string Descendant, ImmutableList<string> Between)? ScopesBetween(
        string ancestorPath, string descendantPath)
    {
        var ancestor = NormalizeScope(ancestorPath);
        var descendant = NormalizeScope(descendantPath);
        if (descendant.Length == 0
            || !(ancestor.Length == 0 || descendant.StartsWith(ancestor + "/", StringComparison.Ordinal)))
            return null;
        return (descendant, GetScopeHierarchy(descendant)
            .Where(scope => scope.Length > ancestor.Length)
            .ToImmutableList());
    }

    public static IObservable<PartitionAccessPolicy?> GetPolicy(IMessageHub hub, string targetNamespace)
    {
        var ns = ToMeshPath(targetNamespace);
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var staticPolicies = CollectStaticPolicies(hub);
        return ObserveScopePolicies(hub, cache, ns, staticPolicies)
            .Select(policies => policies.TryGetValue(ns, out var policy) ? policy : null);
    }

    /// <summary>
    /// The effective <see cref="PartitionAccessPolicy.RedirectOnDenied"/> for <paramref name="targetNamespace"/>:
    /// the nearest scope — self, then each ancestor up to root — that sets one, normalized (no leading '/'),
    /// or <c>null</c> if none. Reuses the exact scope-policy chain the permission evaluation reads, so a
    /// policy set once at a partition root applies to every node beneath it.
    /// </summary>
    public static IObservable<string?> GetRedirectOnDenied(IMessageHub hub, string targetNamespace)
    {
        var ns = ToMeshPath(targetNamespace);
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var staticPolicies = CollectStaticPolicies(hub);
        var fromPolicy = ObserveScopePolicies(hub, cache, ns, staticPolicies)
            .Select(policies =>
            {
                // Nearest scope (self first) with a RedirectOnDenied wins; walk to root.
                for (var s = ns; ; s = GetParentScope(s))
                {
                    if (policies.TryGetValue(s, out var p) && !string.IsNullOrWhiteSpace(p.RedirectOnDenied))
                        return p.RedirectOnDenied!.TrimStart('/');
                    if (string.IsNullOrEmpty(s)) break;
                }
                return (string?)null;
            });

        // Type-declared fallback (issue #701): a NodeTypeGate supplies the redirect its instances
        // would otherwise each have to materialise into a `_Policy` node. An actual `_Policy` STILL
        // WINS — a deployment mid-migration keeps every hand-tuned policy it already carries, and
        // this only fills the gap where none exists.
        var gates = CollectGates(hub);
        if (gates.Count == 0)
            return fromPolicy.DistinctUntilChanged();

        var staticGatedNodes = CollectStaticGatedNodes(hub, gates);
        return Observable.CombineLatest(
                fromPolicy,
                ObserveGatedNodes(hub, cache, gates, staticGatedNodes),
                (policyRedirect, gatedNodes) => policyRedirect
                    ?? NodeTypeGateEvaluator.ResolveRedirect(gates, gatedNodes, ns))
            .DistinctUntilChanged();
    }

    /// <summary>
    /// The effective <see cref="PartitionAccessPolicy.PublicPreview"/> for
    /// <paramref name="targetNamespace"/>: the nearest scope — self, then each ancestor up to root —
    /// that STATES a value wins, and <c>false</c> when none does. Reuses the exact scope-policy chain
    /// the permission evaluation reads, so a flag set once at a partition root applies to every node
    /// beneath it and a deeper scope can state <c>false</c> to opt that subtree back out.
    ///
    /// <para>🚨 This answers a DISCLOSURE question, never an access one: it says whether a page the
    /// gate refuses may still state its own name, summary and mark in a link preview. Nothing here
    /// grants Read, and no caller may use it to serve content — see
    /// <see cref="PartitionAccessPolicy.PublicPreview"/>.</para>
    ///
    /// <para>Deliberately NO <c>NodeTypeGate</c> fallback, unlike
    /// <see cref="GetRedirectOnDenied"/>: a gate declares where a denied viewer is SENT, which is
    /// navigation, and inferring a disclosure decision from it would opt partitions in that nobody
    /// opted in. This flag is stated on a <c>_Policy</c> or it is off.</para>
    /// </summary>
    public static IObservable<bool> GetPublicPreview(IMessageHub hub, string targetNamespace)
    {
        var ns = ToMeshPath(targetNamespace);
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var staticPolicies = CollectStaticPolicies(hub);
        // A link preview is a disclosure TO a logged-out caller (the unfurler). On an instance closed to
        // anonymous callers (Access:DenyAnonymous) only the OPERATOR may open it: a `true` counts only
        // when a STATIC policy — the instance's own declaration, e.g. the portal's `Seo:PublicPreview`
        // root policy — states it. A policy written in the mesh can still say `false`, never `true`.
        // Refusing every preview there made the declared instance-wide opt-in inert on exactly the
        // private instances that set it.
        var declaredOnly = AnonymousAccess.IsDenied(hub.ServiceProvider);
        return ObserveScopePolicies(hub, cache, ns, staticPolicies)
            .Select(policies => EffectivePublicPreview(policies, staticPolicies, ns, declaredOnly))
            .DistinctUntilChanged();
    }

    /// <summary>
    /// The nearest scope (self first, walking to root) that STATES <see cref="PartitionAccessPolicy.PublicPreview"/>
    /// decides; <c>false</c> when none does. A stated <c>false</c> is an answer and stops the walk — that is what
    /// makes opting a subtree back out of an inherited <c>true</c> possible at all. With
    /// <paramref name="declaredOnly"/> (an instance closed to anonymous callers) a stated <c>true</c> decides only
    /// when <paramref name="staticPolicies"/> states it at that scope; a stored <c>true</c> is skipped and the walk
    /// continues. Pure.
    /// </summary>
    /// <param name="policies">The effective policy per scope (static and stored).</param>
    /// <param name="staticPolicies">The statically declared policies per scope.</param>
    /// <param name="ns">The target scope.</param>
    /// <param name="declaredOnly">Whether only a declared policy may switch previews on.</param>
    /// <returns>Whether the scope's pages may describe themselves in a link preview.</returns>
    internal static bool EffectivePublicPreview(
        IReadOnlyDictionary<string, PartitionAccessPolicy> policies,
        IReadOnlyDictionary<string, PartitionAccessPolicy> staticPolicies,
        string ns,
        bool declaredOnly)
    {
        for (var s = ns; ; s = GetParentScope(s))
        {
            var stored = policies.TryGetValue(s, out var p) ? p.PublicPreview : null;
            // A `false` — stored or effective — always decides: anyone may opt a scope out.
            if (stored == false)
                return false;
            if (!declaredOnly)
            {
                if (stored is { } open)
                    return open;
            }
            else
            {
                // On a closed instance only the DECLARATION at this scope decides. The effective map holds ONE
                // policy per scope, so a stored policy may have replaced the declared one — whatever the stored
                // one states (`true`, or nothing at all), the declaration underneath is read directly, so a
                // declared opt-out cannot be bypassed by writing over it. A stored `true` with no declaration
                // here is skipped and the walk continues, so a subtree that opted itself in still inherits the
                // operator's declared answer above it (PR #7293 review, three rounds).
                if (staticPolicies.TryGetValue(s, out var declared) && declared.PublicPreview is { } declaredHere)
                    return declaredHere;
            }
            if (string.IsNullOrEmpty(s)) break;
        }
        return false;
    }

    #endregion

    #region Static node collection

    private static IReadOnlyList<MeshNode> CollectStaticAccessAssignments(IMessageHub hub)
    {
        var providers = hub.ServiceProvider.GetServices<IStaticNodeProvider>();
        var result = new List<MeshNode>();
        foreach (var p in providers)
        {
            foreach (var n in p.GetStaticNodes())
            {
                if (n.NodeType == SecurityCollections.AccessAssignmentNodeType && n.Content != null)
                    result.Add(n);
            }
        }
        return result;
    }

    /// <summary>
    /// The mesh's type-declared subtree gates (<see cref="NodeTypeGate"/>), or an empty list when
    /// none is configured — which is the default and the fast path everywhere it is consulted.
    /// </summary>
    private static IReadOnlyList<NodeTypeGate> CollectGates(IMessageHub hub)
        => hub.ServiceProvider.GetService<MeshConfiguration>()?.NodeTypeGates ?? [];

    /// <summary>
    /// The STATIC nodes whose type carries a gate, as <c>path → nodeType</c>. Static providers are
    /// read synchronously, so a gate anchored on a statically declared node applies on the very
    /// first emission with no synced-query cold start.
    /// </summary>
    private static ImmutableDictionary<string, string> CollectStaticGatedNodes(
        IMessageHub hub, IReadOnlyList<NodeTypeGate> gates)
    {
        if (gates.Count == 0)
            return ImmutableDictionary<string, string>.Empty;

        var gatedTypes = new HashSet<string>(
            gates.Select(g => g.NodeType), StringComparer.OrdinalIgnoreCase);
        var result = ImmutableDictionary<string, string>.Empty;
        foreach (var provider in hub.ServiceProvider.GetServices<IStaticNodeProvider>())
        {
            foreach (var node in provider.GetStaticNodes())
            {
                if (string.IsNullOrEmpty(node.NodeType) || string.IsNullOrEmpty(node.Path))
                    continue;
                if (gatedTypes.Contains(node.NodeType))
                    result = result.SetItem(node.Path, node.NodeType);
            }
        }
        return result;
    }

    /// <summary>
    /// <see cref="Permission.Read"/> when <paramref name="nodePath"/> sits on a declared public
    /// surface of its nearest gated ancestor-or-self; otherwise <see cref="Permission.None"/>.
    /// A gate NEVER subtracts — "everything else is closed" is the framework's pre-existing
    /// deny-by-default, not something the gate asserts.
    /// </summary>
    private static Permission GateGrant(
        IReadOnlyList<NodeTypeGate> gates,
        IReadOnlyDictionary<string, string> gatedNodes,
        string nodePath)
        => gates.Count > 0
           && NodeTypeGateEvaluator.IsAnonymouslyReadable(gates, gatedNodes, nodePath)
            ? Permission.Read
            : Permission.None;

    private static IReadOnlyDictionary<string, PartitionAccessPolicy> CollectStaticPolicies(IMessageHub hub)
    {
        var providers = hub.ServiceProvider.GetServices<IStaticNodeProvider>();
        var result = new Dictionary<string, PartitionAccessPolicy>(StringComparer.Ordinal);
        foreach (var p in providers)
        {
            foreach (var n in p.GetStaticNodes())
            {
                if (n.NodeType == SecurityCollections.PartitionAccessPolicyNodeType
                    && n.Id == "_Policy"
                    && n.Content is PartitionAccessPolicy policy)
                {
                    result[n.Namespace ?? ""] = policy;
                }
            }
        }
        return result;
    }

    #endregion

    #region Scope hierarchy / role-state composition

    private static (ImmutableHashSet<string> RoleIds, Permission PermissionCap, Permission PublicGrant, ImmutableHashSet<string> LocalRoleIds, ImmutableDictionary<string, string> RoleScopes) ComputeRoleState(
        ImmutableDictionary<string, ImmutableHashSet<string>> scopeToRoles,
        string nodePath,
        string userId,
        // Captured snapshots from the caller's thread (not read via
        // AsyncLocal here — this method may run on a Rx scheduler thread).
        AccessContext? capturedContext,
        AccessContext? capturedCircuitContext,
        IReadOnlyDictionary<string, PartitionAccessPolicy> staticPolicies,
        ImmutableDictionary<string, ImmutableHashSet<string>>? scopeToDeniedRoles = null,
        ImmutableDictionary<string, PartitionAccessPolicy>? runtimePolicies = null)
    {
        var roleIds = ImmutableHashSet<string>.Empty;
        // ALL BITS SET = "no cap". `p &= permissionCap` (line ~179) must never strip a permission
        // a role legitimately grants. Permission.All excludes the privileged bits (Sync, Compile),
        // so using it as the default cap silently masked Compile out of every Editor/Admin's
        // effective set — the Compile gate then refused the very users meant to hold it.
        var permissionCap = (Permission)~0;
        var publicGrant = Permission.None;
        var isSelfScopeOwner = userId != WellKnownUsers.Anonymous
                               && userId != WellKnownUsers.Public;
        // 🔒 Role.IsInheritable: the roles granted AT the target's own scope (the last scope on the
        // chain), after that scope's denies. A role declared isInheritable:false counts only from
        // this set — a grant made on an ANCESTOR reaches a descendant through roleIds alone, and the
        // role's flag (which is only known once the role node is read) decides whether it may.
        var localRoleIds = ImmutableHashSet<string>.Empty;
        // 🔒 The DEEPEST scope each surviving role was granted at on the chain: the scope its
        // definition is resolved for (RoleResolution: a role declared at or above the grant's
        // scope counts, a same-id node anywhere else never does).
        var roleScopes = ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);
        foreach (var scope in GetScopeHierarchy(nodePath))
        {
            localRoleIds = scopeToRoles.TryGetValue(scope, out var grantedHere)
                ? grantedHere
                : ImmutableHashSet<string>.Empty;
            if (scopeToDeniedRoles is not null
                && scopeToDeniedRoles.TryGetValue(scope, out var deniedHere))
                localRoleIds = localRoleIds.Except(deniedHere);

            PartitionAccessPolicy? policy = null;
            if (runtimePolicies is not null && runtimePolicies.TryGetValue(scope, out var rp))
                policy = rp;
            else if (staticPolicies.TryGetValue(scope, out var sp))
                policy = sp;

            if (policy is not null && policy.BreaksInheritance)
            {
                roleIds = ImmutableHashSet<string>.Empty;
                roleScopes = roleScopes.Clear();
                permissionCap = (Permission)~0;   // reset to "no cap" (all bits) — see above
            }

            if (scopeToRoles.TryGetValue(scope, out var roles))
            {
                roleIds = roleIds.Union(roles);
                foreach (var r in roles)
                    roleScopes = roleScopes.SetItem(r, scope);
            }
            if (policy is not null)
            {
                var scopeCap = policy.GetPermissionCap();
                permissionCap &= scopeCap;
                // A deeper cap suppresses an inherited public grant, matching the SQL
                // longest-prefix fold. Apply this scope's grant afterwards: PublicRead
                // still overrides Read=false at the SAME scope and needs no role.
                publicGrant &= scopeCap;
                if (policy.PublicRead)
                    publicGrant |= Permission.Read;
            }

            if (scopeToDeniedRoles is not null
                && scopeToDeniedRoles.TryGetValue(scope, out var deniedRoles))
            {
                roleIds = roleIds.Except(deniedRoles);
                roleScopes = roleScopes.RemoveRange(deniedRoles);
            }

            if (isSelfScopeOwner
                && string.Equals(scope, userId, StringComparison.OrdinalIgnoreCase))
                roleIds = roleIds.Add(Role.Admin.Id);
        }

        // 🚨 CLAIM ROLES ARE DELIBERATELY NOT FOLDED INTO NODE PERMISSIONS. They used to be —
        // AddClaimRoles(capturedContext/capturedCircuitContext) appended AccessContext.Roles to
        // roleIds RIGHT HERE, after the per-scope walk and after the deny subtraction. That made
        // every claim role a GLOBAL, UNDENIABLE grant on the entire mesh: the API token attaches
        // the user's DB/platform roles as claims, so a portal admin's `get` by exact path read
        // gated PAID course content they had never bought (memex, 2026-08-05 — 79,650 chars of
        // AgenticPrimerDe/02-CodeWunsch served to an unentitled caller), while `search` over the
        // SQL fold — which never sees claims — correctly denied the same node. The two read paths
        // disagreeing IS the paywall bypass.
        //
        // The access model (AGENTS.md, "Global admin"): a platform role grants the PLATFORM
        // gates, deliberately NOT cross-partition data access — it must not read a course it has
        // not bought. So node data permissions come from AccessAssignment nodes and policies
        // ONLY, matching the SQL path row for row.
        //
        // 🚨 Claim roles now have NO job here at all. They kept one until 2026-09-01 — the
        // API-token capability hatch in GetEffectivePermissionsCore — and that last foothold was
        // itself a staleness hole, because a Bearer context's Roles are the snapshot taken when
        // the token was MINTED: it could not see a grant made afterwards, and it could not lose a
        // capability revoked afterwards. The capability is now derived from this path's own live
        // public grant and policy cap (PublicSurfaceCarriesApi). AccessContext.Roles is read
        // NOWHERE in this file; a future "just check the claims" is a regression, not a shortcut.
        // Pinned by PaywallRealGateShapeTests (DbRoleClaim_DoesNotGrantNodeRead and siblings) and
        // by ApiTokenCapabilityFreshnessTest.
        return (roleIds, permissionCap, publicGrant, localRoleIds, roleScopes);
    }

    /// <summary>
    /// True when the PUBLIC surface of the path being evaluated carries the API capability —
    /// the API-token clamp's only escape hatch besides a real <see cref="Permission.Api"/> in the
    /// caller's own node permissions.
    ///
    /// <para>A public surface is a <c>PartitionAccessPolicy.PublicRead</c> scope or a declared
    /// <c>NodeTypeGate</c> segment: content every anonymous browser already reads. It is public on
    /// EVERY surface — a page anyone may read is not secret from an API client — so a Bearer
    /// context is admitted to it even with no role of its own. That is what keeps MCP tokens
    /// working on <c>Doc/</c>, <c>Agent/</c> and every installed package partition, which
    /// <c>PackageInstaller</c> makes readable through exactly this policy and not through an
    /// <c>AccessAssignment</c>.</para>
    ///
    /// <para>🚨 <paramref name="permissionCap"/> is what makes this a DECISION rather than a hole.
    /// The public grant is ORed in after the cap on purpose (a public page stays readable to a
    /// browser even on a capped partition), but the API capability it confers is NOT: a scope on
    /// the chain that sets <c>api: false</c> means "not reachable through the API", and that must
    /// bind here or the policy is decorative. The old claim-based hatch could not honour it — a
    /// mint-time role snapshot knows nothing about a policy written afterwards.</para>
    ///
    /// <para>Undetermined is NOT a grant: this predicate is only ever consulted on a fold emission,
    /// where both inputs are known. A fold that cannot reach a verdict terminates with an error
    /// (see the leg-seeding note in <see cref="GetEffectivePermissionsCore"/>), which surfaces as
    /// <c>Undetermined</c> / <c>ErrorType.Unavailable</c> and refuses the delivery — never as a
    /// permissive default.</para>
    /// </summary>
    /// <param name="publicGrant">The public grant folded for this path (Read, or None).</param>
    /// <param name="permissionCap">The AND of every policy cap on this path's scope chain.</param>
    private static bool PublicSurfaceCarriesApi(Permission publicGrant, Permission permissionCap)
        => publicGrant.HasFlag(Permission.Read) && permissionCap.HasFlag(Permission.Api);

    private static List<string> GetScopeHierarchy(string nodePath)
    {
        var scopes = new List<string> { "" };
        if (!string.IsNullOrEmpty(nodePath))
        {
            var segments = nodePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i <= segments.Length; i++)
                scopes.Add(string.Join("/", segments.Take(i)));
        }
        return scopes;
    }

    private static string GetParentScope(string scope)
    {
        if (string.IsNullOrEmpty(scope)) return string.Empty;
        var idx = scope.LastIndexOf('/');
        return idx < 0 ? string.Empty : scope[..idx];
    }

    /// <summary>
    /// True when <paramref name="hubAddress"/> may Read <paramref name="scope"/> as a hub
    /// credential: the scope lies on the hub's OWN VERTICAL CHAIN — the hub's path itself, an
    /// ANCESTOR of it (EntityStore self-sync + a sub-hub reading its parent/owner), or a
    /// DESCENDANT of it (the hub reading its own subtree: child cells, satellites). SIBLINGS and
    /// the empty (mesh) root are NOT readable — a hub never reaches sideways out of its own chain.
    /// </summary>
    private static bool IsHubReadableScope(string hubAddress, string scope)
        => !string.IsNullOrEmpty(scope)
            && (string.Equals(hubAddress, scope, StringComparison.Ordinal)
                || hubAddress.StartsWith(scope + "/", StringComparison.Ordinal)   // scope is an ancestor of the hub
                || scope.StartsWith(hubAddress + "/", StringComparison.Ordinal));  // scope is a descendant of the hub

    private static (ImmutableDictionary<string, ImmutableHashSet<string>> Granted,
                    ImmutableDictionary<string, ImmutableHashSet<string>> Denied) ComputeScopeRoles(
        IReadOnlySet<string> subjects,
        IEnumerable<MeshNode> allNodes,
        IReadOnlyList<MeshNode> staticAssignments,
        JsonSerializerOptions options)
    {
        var granted = ImmutableDictionary<string, ImmutableHashSet<string>>.Empty;
        var denied = ImmutableDictionary<string, ImmutableHashSet<string>>.Empty;

        void Consume(MeshNode node)
        {
            if (node.NodeType != SecurityCollections.AccessAssignmentNodeType)
                return;
            var ns = node.Namespace ?? "";
            var scope = ns.EndsWith("/_Access", StringComparison.Ordinal)
                ? ns[..^"/_Access".Length]
                : (ns == "_Access" ? "" : null);
            if (scope is null)
                return;

            var assignment = DeserializeAssignment(node, options);
            if (assignment == null || !subjects.Contains(assignment.AccessObject))
                return;

            foreach (var ra in assignment.Roles)
            {
                if (string.IsNullOrEmpty(ra.Role))
                    continue;
                var target = ra.Denied ? denied : granted;
                var existing = target.TryGetValue(scope, out var roles)
                    ? roles
                    : ImmutableHashSet<string>.Empty;
                if (ra.Denied)
                    denied = denied.SetItem(scope, existing.Add(ra.Role));
                else
                    granted = granted.SetItem(scope, existing.Add(ra.Role));
            }
        }

        foreach (var node in allNodes)
            Consume(node);
        foreach (var node in staticAssignments)
            Consume(node);

        return (granted, denied);
    }

    #endregion

    #region Per-partition observable chains (AccessAssignment + Policy)

    /// <summary>
    /// 🚨 <b>THE FOLD READS PER PARTITION, NEVER PER SCOPE</b> (issue #3093). The partition of
    /// <paramref name="nodePath"/> — its first segment — is the ONLY place a grant on any scope of
    /// that path can live: a grant sits at <c>{scope}/_Access/{id}</c>, and every scope on the
    /// chain except the root is a prefix of the path. Two anchored reads therefore answer the whole
    /// chain: this partition's grants, plus the ROOT scope's (which belongs to no partition).
    ///
    /// <para><b>What it replaced, and why that was O(nodes).</b> The previous shape recursed the
    /// chain, opening a process-wide cached query per SCOPE. A node's own path is always the LEAF
    /// of its own chain, so every node ever permission-checked minted its own live
    /// <c>$security-access:{path}</c> + <c>$security-policy:{path}</c> pair — and the per-user RLS
    /// filter on a shared synced query checks EVERY node in the snapshot before its first emission.
    /// Measured on this tree (SecurityQueryScaleTest): RLS-filtering a 4-node listing opened 13
    /// security queries, a 32-node listing 69; both are 5 now.
    /// The count now depends on how many PARTITIONS a listing spans, not on how many nodes it
    /// shows, and it no longer depends on path depth at all.</para>
    ///
    /// <para><b>Why the verdict cannot change.</b> The fold never depended on which scopes were
    /// READ, only on which are CONSULTED: <see cref="ComputeScopeRoles"/> buckets whatever nodes it
    /// is handed by each node's OWN namespace, and <see cref="ComputeRoleState"/> then walks
    /// <see cref="GetScopeHierarchy"/> and reads only the buckets on the target path's chain. A
    /// partition-wide read is a strict superset of the per-scope walk, so nothing a grant or a DENY
    /// depends on can go missing — the direction that matters, because a short read here reads as
    /// "denied" and a missing group DENY fails OPEN (#2011, Doc/Architecture/UnanchoredSecurityReads).</para>
    ///
    /// <para>The Admin special case is GONE because <c>path:</c> anchoring is exactly what it
    /// needed: <c>Admin</c> is excluded from <c>searchable_schemas</c>, so the old namespace-only
    /// query never reached <c>admin.access</c> and platform-admin grants silently never loaded.
    /// Every partition now takes the route Admin had to be special-cased into.</para>
    /// </summary>
    private static IObservable<IEnumerable<MeshNode>> ObserveEffectiveAssignments(
        IMessageHub hub, IMeshNodeStreamCache cache, string nodePath, IReadOnlyList<MeshNode> staticNodes)
    {
        // The ROOT scope's grants live at `_Access/{id}` — the registered global satellite whose
        // schema is `system_access`, so the router pins this read to that ONE schema
        // (SecurityQueryShapesTest.TheRootAccessLegPinsTheRegisteredGlobalSchema). ONE process-wide
        // cached subscription for the whole mesh.
        var root = SecurityQuery(cache, SecurityQueries.RootAssignmentsQueryId, hub.JsonSerializerOptions,
            SecurityQueries.RootAssignments);

        var statics = Observable.Return<IEnumerable<MeshNode>>(staticNodes.ToArray());
        var partition = GetPartition(nodePath);

        var withStatics = string.IsNullOrEmpty(partition)
            ? Observable.CombineLatest(root, statics, UnionByPath)
            : Observable.CombineLatest(
                SecurityQuery(cache, SecurityQueries.PartitionAssignmentsQueryId(partition), hub.JsonSerializerOptions,
                    SecurityQueries.PartitionAssignments(partition)),
                root,
                statics,
                (own, rootNodes, staticList) => UnionByPath(UnionByPath(own, rootNodes), staticList));

        return withStatics.DistinctUntilChanged(MeshNodeListPathEquality.Instance);
    }

    /// <summary>
    /// The policy twin of <see cref="ObserveEffectiveAssignments"/>: the <c>_Policy</c> nodes of
    /// <paramref name="scope"/>'s partition plus the root one, as a <c>namespace → policy</c> map.
    /// <see cref="ComputeRoleState"/> reads only the scopes on the target path's chain, so a
    /// partition-wide map is a superset that changes no verdict. See #3093 for the measurement.
    /// </summary>
    private static IObservable<ImmutableDictionary<string, PartitionAccessPolicy>> ObserveScopePolicies(
        IMessageHub hub, IMeshNodeStreamCache cache, string scope,
        IReadOnlyDictionary<string, PartitionAccessPolicy> staticPolicies)
    {
        // Root: the node at exactly `_Policy`, read by PATH so the router has a first segment and
        // never fans out (#2194 — the path-less spelling UNION-ed every partition schema 179× per
        // five minutes on memex-cloud for a row that cannot exist there; see SecurityQueries.RootPolicy).
        // One process-wide subscription.
        var root = SecurityQuery(cache, SecurityQueries.RootPolicyQueryId, hub.JsonSerializerOptions,
            SecurityQueries.RootPolicy);

        var partition = GetPartition(scope);
        var nodes = string.IsNullOrEmpty(partition)
            ? root
            : Observable.CombineLatest(
                SecurityQuery(cache, SecurityQueries.PartitionPoliciesQueryId(partition), hub.JsonSerializerOptions,
                    SecurityQueries.PartitionPolicies(partition)),
                root,
                UnionByPath);

        var staticMap = staticPolicies.Aggregate(
            ImmutableDictionary<string, PartitionAccessPolicy>.Empty,
            (acc, kvp) => acc.SetItem(kvp.Key, kvp.Value));

        var options = hub.JsonSerializerOptions;
        return nodes
            .Select(policyNodes =>
            {
                // Runtime policies layer OVER the static map, exactly as the per-scope recursion's
                // parent→child fold did (the root leg started from statics and each child scope
                // SetItem'd its own namespace on top).
                var dict = staticMap;
                foreach (var node in policyNodes)
                {
                    if (node.Id != "_Policy") continue;
                    var policy = node.Content as PartitionAccessPolicy
                                 ?? DeserializePolicy(node, options);
                    if (policy is null) continue;
                    dict = dict.SetItem(node.Namespace ?? string.Empty, policy);
                }
                return dict;
            })
            .DistinctUntilChanged();
    }

    /// <summary>
    /// The permissions no role confers on the CONTENT of a system-owned partition: everything that
    /// writes it. Read, and every non-CRUD capability, are left to the ordinary fold.
    /// </summary>
    internal const Permission RepositoryOwnedWriteCap = Permission.Create | Permission.Update | Permission.Delete;

    /// <summary>
    /// 🚨 Whether <paramref name="nodePath"/> is CONTENT of a SYSTEM-OWNED partition — one with a
    /// ONE-WAY <c>{partition}/_GitSync</c> (<see cref="AccessAssignmentGuard.IsSystemOwned"/>), whose
    /// content is its repository's projection and is rewritten by the importer on every sync
    /// (#5140).
    ///
    /// <para><b>Why this is a leg of the fold.</b> Ownership used to be enforced through the GRANTS
    /// alone — <c>AccessAssignmentGuard.IsForbiddenOnSystemOwned</c> refuses a new Admin/Editor
    /// grant there and <c>SystemOwnedAccessRetractionHandler</c> retracts the ones present when the
    /// sync config is CREATED. Both act on an event and neither re-examines a partition afterwards,
    /// so a partition whose sync predates them kept its human Admin, and that grant kept conferring
    /// write. Measured 2026-10-08 on three live partitions across two portals, one of them edited
    /// directly by its leftover Admin the day before. Asked here, the rule is a property of the
    /// PARTITION and holds whatever grants exist; and because every gate asks this fold, the RLS
    /// validator, the patch delivery gate, the delete pre-flight and the menus agree.</para>
    ///
    /// <para><b>Content only.</b> A path with any <c>_</c>-prefixed segment is a satellite and keeps
    /// its own rules: <c>_Access</c> is already capped to entitlements (and is where the platform
    /// admin's #5904 grant repair writes), <c>_GitSync</c> keeps its access rule (a platform admin
    /// may delete it, which is how a partition stops being system-owned), and annotations, threads
    /// and activities are what an entitlement exists to write. A BIJECTIVE sync is not
    /// system-owned. System never reaches this leg (it short-circuits at the entry point), so the
    /// importer is untouched.</para>
    ///
    /// <para>🚨 <b>Not seeded</b>, per the monotonicity rule in <see cref="GetEffectivePermissionsCore"/>:
    /// this leg SUBTRACTS, so an optimistic <c>false</c> seed would be a write window. One cached
    /// query per partition, anchored on the config's own path (<see cref="SecurityQueries.PartitionSyncConfig"/>).</para>
    /// </summary>
    private static IObservable<bool> ObserveRepositoryOwnedContent(
        IMeshNodeStreamCache cache, JsonSerializerOptions options, string nodePath)
    {
        var segments = (nodePath ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!AccessAssignmentGuard.IsContentPath(nodePath))
            return Observable.Return(false);

        var partition = segments[0];
        return SecurityQuery(cache, SecurityQueries.PartitionSyncConfigQueryId(partition), options,
                SecurityQueries.PartitionSyncConfig(partition))
            .Select(nodes => nodes.Any(n =>
                string.Equals(n.Path, AccessAssignmentGuard.SyncConfigPath(partition), StringComparison.OrdinalIgnoreCase)
                && AccessAssignmentGuard.IsSystemOwned(n, options)))
            .DistinctUntilChanged();
    }

    /// <summary>
    /// The declared <see cref="GrantRule"/>s that apply to <paramref name="nodePath"/>'s partition,
    /// paired with that partition (the scope the granted role sits at) — subject-agnostic; the fold
    /// keeps the rules whose subject is the viewer or one of the viewer's groups.
    ///
    /// <para>Two reads, both cached process-wide: the rule set (<c>$security-grant-rules</c>, one
    /// anchored read of <c>Admin/_GrantRule</c>), and — only while at least one rule is declared —
    /// the partition ROOT (<c>$security-root:{partition}</c>, a point read in the partition's own
    /// schema). A mesh that declares no rule never opens the second; once opened, the root read has
    /// the lifetime of the partition's other anchored fold reads (<c>_Access</c>, <c>_Policy</c>,
    /// sync config) — cached until the partition is torn down
    /// (<see cref="SecurityQueries.PartitionAnchoredQueryIds"/>), never released when the last rule
    /// goes, so a re-declared rule never replays a root snapshot from before. Both re-emit on change, so a
    /// new matching partition, a retyped root, or an edited or deleted rule takes effect on the
    /// next emission — nothing is materialised, so nothing has to be swept.</para>
    ///
    /// <para>🚨 <b>Not seeded</b>, although the leg is purely additive: an empty seed would give an
    /// entitled member a spurious first DENIAL, which every one-shot gate takes as its verdict (the
    /// reasoning in <see cref="GetEffectivePermissionsCore"/>). It is an ordinary anchored read and
    /// answers like the grant leg does.</para>
    /// </summary>
    private static IObservable<(string Scope, ImmutableArray<GrantRule> Rules)> ObserveRuleGrants(
        IMeshNodeStreamCache cache, JsonSerializerOptions options, string nodePath)
    {
        var partition = GetPartition(nodePath);
        var none = (Scope: partition, Rules: ImmutableArray<GrantRule>.Empty);
        if (string.IsNullOrEmpty(partition) || partition.StartsWith('_'))
            return Observable.Return(none);

        return SecurityQuery(cache, SecurityQueries.GrantRulesQueryId, options, SecurityQueries.GrantRules)
            .Select(nodes => GrantRuleEvaluator.ReadRules(nodes, options))
            .Select(rules => rules.IsEmpty
                ? Observable.Return(ImmutableArray<GrantRule>.Empty)
                : SecurityQuery(cache, SecurityQueries.PartitionRootQueryId(partition), options,
                        SecurityQueries.PartitionRoot(partition))
                    .Select(roots => GrantRuleEvaluator.Matching(rules,
                        roots.FirstOrDefault(n => string.Equals(n.Path, partition, StringComparison.Ordinal)),
                        options)))
            .Switch()
            .DistinctUntilChanged(GrantRuleListEquality.Instance)
            .Select(rules => (Scope: partition, Rules: rules));
    }

    /// <summary>
    /// Adds every rule in <paramref name="ruleGrants"/> whose subject is in
    /// <paramref name="subjects"/> (the viewer plus their groups, transitively) to the granted map
    /// at the partition root's scope. Pure.
    /// </summary>
    private static ImmutableDictionary<string, ImmutableHashSet<string>> AddRuleGrants(
        ImmutableDictionary<string, ImmutableHashSet<string>> granted,
        IReadOnlySet<string> subjects,
        (string Scope, ImmutableArray<GrantRule> Rules) ruleGrants)
    {
        if (ruleGrants.Rules.IsDefaultOrEmpty || string.IsNullOrEmpty(ruleGrants.Scope))
            return granted;
        foreach (var rule in ruleGrants.Rules)
        {
            if (!subjects.Contains(rule.AccessObject.Trim()))
                continue;
            var existing = granted.TryGetValue(ruleGrants.Scope, out var roles)
                ? roles
                : ImmutableHashSet<string>.Empty;
            granted = granted.SetItem(ruleGrants.Scope, existing.Add(rule.Role.Trim()));
        }
        return granted;
    }

    /// <summary>Value equality over a matched rule list — records compare by value.</summary>
    private sealed class GrantRuleListEquality : IEqualityComparer<ImmutableArray<GrantRule>>
    {
        public static readonly GrantRuleListEquality Instance = new();

        public bool Equals(ImmutableArray<GrantRule> x, ImmutableArray<GrantRule> y)
            => x.IsDefaultOrEmpty ? y.IsDefaultOrEmpty : !y.IsDefault && x.SequenceEqual(y);

        public int GetHashCode(ImmutableArray<GrantRule> obj) => obj.IsDefault ? 0 : obj.Length;
    }

    /// <summary>
    /// The partition a path or scope belongs to — its first non-empty segment, which is the schema
    /// its <c>_Access</c> / <c>_Policy</c> nodes live in (one schema per partition). Empty for the
    /// root scope, which belongs to no partition.
    /// </summary>
    /// <summary>
    /// The mesh path a permission question is about. 🚨 A path written in REFERENCE form —
    /// <c>@/acme/x</c> or <c>@acme/x</c>, the spelling of markdown links, autocomplete and every tool
    /// argument — names <c>acme/x</c>; no mesh path segment begins with <c>@</c>. Taken verbatim, the
    /// fold read <c>@</c> as the PARTITION and issued <c>path:@ scope:descendants
    /// nodeType:AccessAssignment … limit:all</c> plus its <c>_Policy</c> twin: the query parser strips
    /// the <c>@</c> (#6828), leaving no first segment, so Postgres served both as a UNION over every
    /// partition schema (#7090). The scope chain was wrong the same way (<c>@</c>, <c>@/acme</c>, …),
    /// so no grant on the real path applied and the verdict failed CLOSED. Stripped HERE, at every
    /// public entry, with the same rule the query parser applies to <c>path:</c>/<c>namespace:</c>.
    /// </summary>
    private static string ToMeshPath(string? pathOrReference)
        => string.IsNullOrEmpty(pathOrReference)
            ? string.Empty
            : QueryParser.StripReferencePrefix(pathOrReference);

    /// <summary>
    /// A path or reference as the scope the fold reads for it: the reference prefix stripped and
    /// the segments joined exactly as <see cref="GetScopeHierarchy"/> splits them (empty segments
    /// dropped), so <c>A//B/</c>, <c>/A/B</c> and <c>@/A/B</c> all name <c>A/B</c>.
    /// </summary>
    private static string NormalizeScope(string? pathOrReference)
        => string.Join("/", ToMeshPath(pathOrReference).Split('/', StringSplitOptions.RemoveEmptyEntries));

    private static string GetPartition(string? pathOrScope)
    {
        if (string.IsNullOrEmpty(pathOrScope))
            return string.Empty;
        // 🚨 The FIRST NON-EMPTY segment, exactly as GetScopeHierarchy splits — a leading or
        // doubled '/' must not resolve the partition to the empty string, which would silently
        // drop this partition's grants and fail the whole path CLOSED.
        var segments = pathOrScope.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 0 ? string.Empty : segments[0];
    }

    /// <summary>
    /// The instances of every gated node type, as <c>path → nodeType</c> — the set a target path is
    /// matched against to find its nearest gated ancestor. One process-wide cached query PER GATED
    /// TYPE (there is normally one), the same global shape <see cref="ObserveAllMembershipNodes"/>
    /// already uses, and bounded by the number of gated nodes rather than by their children.
    ///
    /// <para>🚨 Each per-type query is <c>StartWith</c>-seeded with an EMPTY list, and the fold
    /// below then starts from <paramref name="staticGatedNodes"/>. This observable feeds a
    /// <c>CombineLatest</c> that gates EVERY permission check, and CombineLatest emits nothing
    /// until every source has: a gated-type query that is slow (or that never matches because no
    /// such node exists yet) would otherwise stall the whole fold and hang every read. The empty
    /// seed also starts STRICTER — before a query answers, only the statically-known gated nodes
    /// are in the map, so an as-yet-unseen gated node has no public surface and is denied — which
    /// makes the pre-load window more restrictive, never a bypass.</para>
    /// </summary>
    private static IObservable<ImmutableDictionary<string, string>> ObserveGatedNodes(
        IMessageHub hub, IMeshNodeStreamCache cache, IReadOnlyList<NodeTypeGate> gates,
        ImmutableDictionary<string, string> staticGatedNodes)
    {
        if (gates.Count == 0)
            return Observable.Return(staticGatedNodes);

        var options = hub.JsonSerializerOptions;
        var perType = gates
            .Select(gate => SecurityQuery(cache, $"{GatedQueryPrefix}{gate.NodeType}", options,
                    SecurityQueries.GatedNodes(gate.NodeType))
                .StartWithInline(Array.Empty<MeshNode>()))
            .ToArray();

        return Observable.CombineLatest(perType)
            .Select(lists =>
            {
                var map = staticGatedNodes;
                foreach (var list in lists)
                {
                    foreach (var node in list)
                    {
                        if (!string.IsNullOrEmpty(node.Path) && !string.IsNullOrEmpty(node.NodeType))
                            map = map.SetItem(node.Path, node.NodeType);
                    }
                }
                return map;
            });
    }

    /// <summary>
    /// The ONE seam through which the security fold reads the mesh — every permission-deciding
    /// query, global or anchored, is built here.
    ///
    /// <para>🚨 It exists to make the completeness declaration structural rather than remembered.
    /// <c>IMeshNodeStreamCache.GetQuery</c> takes query STRINGS and builds its own
    /// <see cref="MeshQueryRequest"/>, so nothing in this fold can call
    /// <see cref="MeshQueryRequest.Complete"/>; a query that merely states no limit is served by the
    /// cross-schema fan-out as a 50-row PAGE, and the caller cannot tell. Routing every read through
    /// <see cref="SecurityQueries.Enumeration"/> means a security query cannot be truncatable no
    /// matter what string its author wrote — which is the point, because the failure it prevents is
    /// silent: a truncated result reads exactly like "this grants nothing" (issue #2011).</para>
    /// </summary>
    private static IObservable<IEnumerable<MeshNode>> SecurityQuery(
        IMeshNodeStreamCache cache, object queryId, JsonSerializerOptions options, params string[] queries)
        // The SHARED entry, never a person-reader view: the fold decides for the subject it is
        // handed, and restoring an ambient person around its emissions made the message gate's
        // continuation act as that person (IMeshNodeStreamCache.GetSharedQuery). Several queries
        // are answered as ONE live union by path.
        => cache.GetSharedQuery(queryId, options, queries.Select(SecurityQueries.Enumeration).ToArray());

    // 🚨 Both global queries take the cache they read from rather than the hub they were asked on
    // (#2679): the fold resolves it ONCE at its entry point, so a later emission — after the hub's
    // scope has been disposed — never resolves from that scope.
    /// <summary>
    /// The live custom-role catalog the fold resolves roles from (<see cref="GetRole(IMessageHub,string)"/>
    /// takes ONE value of it per evaluation, so the fold itself does not re-emit when a role
    /// definition changes). A live verdict that must follow role definitions observes this
    /// catalog's own emissions — they are what "the role query converged" looks like.
    /// </summary>
    /// <param name="hub">The hub whose node-stream cache serves the catalog.</param>
    internal static IObservable<MeshNode[]> ObserveRoleCatalog(IMessageHub hub)
        => ObserveAllRoleNodes(hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>(), hub.JsonSerializerOptions);

    private static IObservable<MeshNode[]> ObserveAllRoleNodes(IMeshNodeStreamCache cache, JsonSerializerOptions options)
        => SecurityQuery(cache, RoleQueryId, options, SecurityQueries.Roles)
            .Select(arr => arr.ToArray());

    /// <summary>
    /// Whether the account lock (<see cref="AccountLock"/>) APPLIES to <paramref name="userId"/>: a lock
    /// is in force on them AND they do not hold platform administration (<see cref="Permission.All"/> at
    /// scope <c>Admin</c>, evaluated WITHOUT the lock). A lock never removes an administrator — their
    /// Admin grant is removed by another administrator first — and this makes that invariant hold
    /// whatever wrote the record: a raw patch, a retype, an import, a validator that did not run. So
    /// no lock record can lock the last administrator out, nor a platform administrator themselves.
    ///
    /// <para>The administrator question is asked only while a lock is in force on the subject, so an
    /// unlocked subject pays nothing for it. Not seeded, like the register it starts from.</para>
    /// </summary>
    private static IObservable<bool> ObserveEffectiveLock(IMessageHub hub, string userId, FoldServices services)
        => !AccountLocks.IsLockable(userId)
            ? Observable.Return(false)
            : AccountLocks.ObserveRecordInForce(services.Cache, services.Options, userId)
                .Select(locked => locked
                    ? GetEffectivePermissionsCore(hub, AdminScope, userId, services, honourLock: false)
                        .Select(adminScope => !adminScope.HasFlag(Permission.All))
                    : Observable.Return(false))
                .Switch()
                .DistinctUntilChanged();

    /// <summary>
    /// Every <c>GroupMembership</c> node in the mesh, cached process-wide and read as System (like
    /// the other <c>$security-*</c> queries), so group access resolves GLOBALLY — a group and its
    /// members can live in a different partition than the grant (cross-partition licensing).
    /// <para>🚨 "Every" includes the SYSTEM partition's groups — the plan tiers
    /// <c>Admin/Tiers/{tier}</c>. A declared fan-out never reaches a system partition, so the read
    /// is the union of the fan-out and the anchored Admin read (<see cref="SecurityQueries.MembershipReads"/>);
    /// with the fan-out alone every plan-tier grant matched nobody.</para>
    /// </summary>
    private static IObservable<IEnumerable<MeshNode>> ObserveAllMembershipNodes(IMeshNodeStreamCache cache, JsonSerializerOptions options)
        => SecurityQuery(cache, MembershipQueryId, options, [.. SecurityQueries.MembershipReads]);

    /// <summary>
    /// The groups <paramref name="userId"/> belongs to, transitively — the SAME membership query and
    /// the SAME expansion the fold matches group grants with, so a declared point read
    /// (<see cref="DeclaredPointRead"/>) admits a group's members exactly when a grant to that group
    /// would. Live: re-emits when a membership changes. Never includes <paramref name="userId"/>.
    /// </summary>
    /// <param name="hub">The hub asking; its stream cache and serializer options are resolved once, here.</param>
    /// <param name="userId">The caller.</param>
    internal static IObservable<ImmutableHashSet<string>> ObserveUserGroups(IMessageHub hub, string userId)
    {
        var cache = hub.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var options = hub.JsonSerializerOptions;
        return ObserveAllMembershipNodes(cache, options)
            .Select(memberships => ResolveUserGroups(userId, memberships, options));
    }

    #endregion

    #region Helpers

    private static string ResolveUserId(IMessageHub hub)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var context = accessService?.Context ?? accessService?.CircuitContext;
        var userId = context?.ObjectId;
        if (string.IsNullOrEmpty(userId) || context?.IsVirtual == true)
            userId = WellKnownUsers.Anonymous;
        return userId;
    }

    /// <summary>
    /// The transitive set of groups <paramref name="userId"/> belongs to, expanded from all
    /// <c>GroupMembership</c> nodes. A membership's <c>Member</c> may itself be a group, so nested
    /// groups are followed (BFS). Never includes <paramref name="userId"/> itself.
    /// </summary>
    private static ImmutableHashSet<string> ResolveUserGroups(
        string userId, IEnumerable<MeshNode> memberships, JsonSerializerOptions options)
    {
        // member -> the groups it is DIRECTLY a member of. Built once per snapshot when the cache shares
        // one (MeshWeaver#9614); a snapshot it could not share is indexed here, as every check used to.
        var edges = memberships is PermissionInputSnapshot shared
            ? shared.GroupsByMember
            : PermissionInputSnapshot.IndexGroups(memberships
                .Where(node => node.NodeType == GroupMembershipNodeType)
                .Select(node => DeserializeMembership(node, options)));

        var result = ImmutableHashSet<string>.Empty;
        if (edges.Count == 0)
            return result;
        var visited = new HashSet<string>(StringComparer.Ordinal) { userId };
        var queue = new Queue<string>();
        queue.Enqueue(userId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!edges.TryGetValue(current, out var groups))
                continue;
            foreach (var g in groups)
                if (visited.Add(g))   // a group may itself be a member of another group (nesting)
                {
                    result = result.Add(g);
                    queue.Enqueue(g);
                }
        }
        return result;
    }

    private static GroupMembership? DeserializeMembership(MeshNode node, JsonSerializerOptions options)
        => DeserializeContent<GroupMembership>(node, options);

    private static IEnumerable<MeshNode> UnionByPath(
        IEnumerable<MeshNode> first, IEnumerable<MeshNode> second)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<MeshNode>();
        foreach (var n in first)
            if (!string.IsNullOrEmpty(n.Path) && seen.Add(n.Path))
                result.Add(n);
        foreach (var n in second)
            if (!string.IsNullOrEmpty(n.Path) && seen.Add(n.Path))
                result.Add(n);
        return result;
    }

    /// <summary>
    /// Snapshot equality for a scope's assignment list — by path AND CONTENT.
    ///
    /// <para>🚨 Path-only equality was a SILENT SWALLOW. The fold downstream
    /// (<see cref="ComputeScopeRoles"/> → <see cref="DeserializeAssignment"/>) is driven entirely by
    /// each node's CONTENT (<c>roles</c>, <c>denied</c>, <c>accessObject</c>). Comparing only the set
    /// of paths meant any emission that CORRECTED an assignment's content while the path set stayed
    /// the same was suppressed by the <c>DistinctUntilChanged</c> in
    /// <see cref="ObserveEffectiveAssignments"/> — permanently, not merely late. The subscriber kept the
    /// first snapshot forever, so a grant that arrived content-empty and was filled in a beat later
    /// never reached the evaluator. That is the <c>PaywallRealGateShapeTests</c> buyer-wait hang
    /// (reproduced 1-in-7 locally): the timeout could be raised to any value and it would still hang,
    /// because the correcting emission was discarded rather than delayed. It also meant EDITING an
    /// assignment in production (flip a role, set <c>denied</c>) was invisible to every live
    /// subscriber whose path set did not change.</para>
    ///
    /// <para>Erring toward "changed" is the SAFE direction: a false "different" costs one extra fold
    /// (and the final <c>DistinctUntilChanged()</c> on the resulting <see cref="Permission"/> stops it
    /// reaching subscribers), whereas a false "same" drops a permission change on the floor.</para>
    ///
    /// <para>🚨 <b>It compares WITHOUT rendering anything</b> (core #9856/#9857, Memex #1412). It used
    /// to build a path → signature-string dictionary for BOTH lists on every emission, the signature
    /// being the assignment rendered as text (<c>GetRawText()</c>, or a <c>string.Join</c> over the
    /// roles). A partition's assignment list is re-compared on every change to it, for every live
    /// permission subscriber, so that was two dictionaries and one string per grant, per subscriber,
    /// per change. On 2026-12-21 a portal replica whose heap sat at 11.6 GiB went GC-bound and then
    /// ran out of memory; its heap-step sampler named exactly these allocations as the leading churn
    /// (<c>System.String</c> 44–52 %, <c>Entry[String,String][]</c>,
    /// <c>IListSelectIterator[RoleAssignment,String]</c>, <c>MeshNode[]</c>) at 0.7–1 GiB per second.
    /// Equality now walks both lists in place: the common case — same paths in the same order —
    /// allocates nothing, and only a reordered list builds one path index. The verdict is the same
    /// as the signature comparison's, field for field (<see cref="ContentEquals"/>).</para>
    /// </summary>
    internal sealed class MeshNodeListPathEquality : IEqualityComparer<IEnumerable<MeshNode>>
    {
        public static readonly MeshNodeListPathEquality Instance = new();

        public bool Equals(IEnumerable<MeshNode>? x, IEnumerable<MeshNode>? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            var xs = x as IReadOnlyList<MeshNode> ?? x.ToArray();
            var ys = y as IReadOnlyList<MeshNode> ?? y.ToArray();

            // Fast path, no allocation: the same non-empty addresses in the same order with equal
            // content. Two lists that agree element by element fold to the same path → content map, so
            // "equal" here is exactly the indexed comparison's verdict. Anything else falls through to
            // it. Compared by (Namespace, Id), never by Path: Path is DERIVED and builds a fresh string
            // on every read, and equal pairs always mean equal paths (the converse can fail when an id
            // carries a '/', which only sends the pair to the indexed comparison).
            if (xs.Count == ys.Count)
            {
                var aligned = true;
                for (var i = 0; i < xs.Count && aligned; i++)
                    aligned = !(string.IsNullOrEmpty(xs[i].Namespace) && string.IsNullOrEmpty(xs[i].Id))
                              && string.Equals(xs[i].Namespace ?? "", ys[i].Namespace ?? "", StringComparison.Ordinal)
                              && string.Equals(xs[i].Id, ys[i].Id, StringComparison.Ordinal)
                              && ContentEquals(xs[i].Content, ys[i].Content);
                if (aligned) return true;
            }

            // Reordered, duplicated or different: index by path (last occurrence wins, empty paths are
            // skipped — the semantics the signature dictionaries had) and compare content in place.
            var xIndex = LastByPath(xs);
            var yIndex = LastByPath(ys);
            if (xIndex.Count != yIndex.Count) return false;
            foreach (var (path, node) in xIndex)
            {
                if (!yIndex.TryGetValue(path, out var other)) return false;
                if (!ContentEquals(node.Content, other.Content)) return false;
            }
            return true;
        }

        private static Dictionary<string, MeshNode> LastByPath(IReadOnlyList<MeshNode> nodes)
        {
            var map = new Dictionary<string, MeshNode>(nodes.Count, StringComparer.Ordinal);
            for (var i = 0; i < nodes.Count; i++)
                if (!string.IsNullOrEmpty(nodes[i].Path))
                    map[nodes[i].Path] = nodes[i];
            return map;
        }

        /// <summary>
        /// Whether two contents fold alike, compared in place. Same-shape JSON is compared by its raw
        /// UTF-8 bytes (what the signature's raw text compared, without rendering it); a typed <see cref="AccessAssignment"/> by the fields
        /// <see cref="ComputeScopeRoles"/> consumes (its <c>Roles</c> collection makes record value
        /// equality unreliable). Mixed shapes, and anything unrecognised, fall back to the old signature
        /// strings — rare, and erring toward "changed" is the safe direction.
        /// </summary>
        internal static bool ContentEquals(object? a, object? b)
        {
            if (ReferenceEquals(a, b)) return true;
            switch (a, b)
            {
                case (null, _) or (_, null):
                    return ContentSignature(a) == ContentSignature(b);
                case (JsonElement ja, JsonElement jb):
                    return RawTextEquals(ja, jb);
                case (AccessAssignment aa, AccessAssignment ab):
                    if (!string.Equals(aa.AccessObject, ab.AccessObject, StringComparison.Ordinal)) return false;
                    var ra = aa.Roles ?? [];
                    var rb = ab.Roles ?? [];
                    if (ra.Count != rb.Count) return false;
                    for (var i = 0; i < ra.Count; i++)
                        if (!string.Equals(ra[i]?.Role, rb[i]?.Role, StringComparison.Ordinal)
                            || (ra[i]?.Denied ?? false) != (rb[i]?.Denied ?? false))
                            return false;
                    return true;
                default:
                    return string.Equals(ContentSignature(a), ContentSignature(b), StringComparison.Ordinal);
            }
        }

        // Raw-text equality of two JSON values without materialising either as a string: equal raw
        // UTF-8 bytes are equal raw text, and JsonMarshal hands out the document's own bytes.
        private static bool RawTextEquals(JsonElement a, JsonElement b)
        {
            if (a.ValueKind != b.ValueKind) return false;
            return JsonMarshal.GetRawUtf8Value(a)
                .SequenceEqual(JsonMarshal.GetRawUtf8Value(b));
        }

        /// <summary>
        /// The old text form of a content, kept for the rare mixed-shape comparison. JSON-shaped
        /// content by its raw text; a typed <see cref="AccessAssignment"/> by the fields the fold reads;
        /// anything unrecognised by <c>ToString()</c>, which at worst reports "changed".
        /// </summary>
        private static string ContentSignature(object? content) => content switch
        {
            null => string.Empty,
            JsonElement je => je.GetRawText(),
            JsonNode jn => jn.ToJsonString(),
            AccessAssignment aa =>
                $"{aa.AccessObject}|{string.Join(",", aa.Roles.Select(r => $"{r.Role}:{r.Denied}"))}",
            var other => other.ToString() ?? string.Empty,
        };

        public int GetHashCode(IEnumerable<MeshNode> obj) => obj.Count();
    }

    /// <summary>
    /// Deserializes a node's content into <typeparamref name="TContent"/>, accepting every content
    /// shape a mesh emission can legally carry: an already-typed instance, a <see cref="JsonElement"/>
    /// (storage read), or a <see cref="JsonNode"/> (the AS-WRITTEN shape — application code builds
    /// content as <c>JsonObject</c>, and the change-notification entity supplement forwards it
    /// verbatim). 🚨 The <see cref="JsonNode"/> arm is load-bearing: without it, a raw-entity
    /// emission (issue #889 — the buyer's grant delivered via the pedestrian's notification
    /// supplement) silently deserialized to <c>null</c>, the grant folded to nothing, and
    /// permissions evaluated <see cref="Permission.None"/> even though the assignment was present
    /// and content-complete. <see cref="MeshNodeListPathEquality"/> already treats JsonNode as a
    /// first-class content shape — the deserializers must agree.
    /// </summary>
    private static TContent? DeserializeContent<TContent>(MeshNode node, JsonSerializerOptions options)
        where TContent : class
    {
        switch (node.Content)
        {
            case TContent typed:
                return typed;
            case JsonElement je:
                try { return JsonSerializer.Deserialize<TContent>(je.GetRawText(), options); }
                catch { return null; }
            case JsonNode jn:
                try { return JsonSerializer.Deserialize<TContent>(jn.ToJsonString(), options); }
                catch { return null; }
            default:
                return null;
        }
    }

    private static AccessAssignment? DeserializeAssignment(MeshNode node, JsonSerializerOptions options)
        => DeserializeContent<AccessAssignment>(node, options);

    private static PartitionAccessPolicy? DeserializePolicy(MeshNode node, JsonSerializerOptions options)
        => DeserializeContent<PartitionAccessPolicy>(node, options);

    private static Role? DeserializeRole(MeshNode node, JsonSerializerOptions options)
        => DeserializeContent<Role>(node, options);

    #endregion
}
