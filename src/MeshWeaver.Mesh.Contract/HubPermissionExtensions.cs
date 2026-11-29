using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.Mesh;


/// <summary>
/// Canonical client-side surface for permission checks. Application code
/// asks the hub for an answer; the extension dispatches through an
/// <see cref="EffectivePermissionsDelegate"/> registered in DI at startup
/// time. When <c>AddRowLevelSecurity()</c> ran, that delegate is
/// <see cref="PermissionEvaluator.GetEffectivePermissions(MeshWeaver.Messaging.IMessageHub, string, string)"/>; otherwise it's
/// the default <c>Observable.Return(Permission.All)</c>. <strong>No runtime
/// branching at the call site</strong> — same lambda for both worlds.
///
/// <para>Each extension returns an <see cref="IObservable{T}"/> end-to-end —
/// no Task, no await, no <c>FirstAsync()</c> bridge in src/. Tests bridge to
/// Task at their edge with <c>.FirstAsync().ToTask()</c>.</para>
/// </summary>
public static class HubPermissionExtensions
{
    /// <summary>
    /// Effective permissions for the current user (resolved from
    /// <see cref="AccessService.Context"/> / <see cref="AccessService.CircuitContext"/>)
    /// on <paramref name="nodePath"/>.
    /// </summary>
    public static IObservable<Permission> GetEffectivePermissions(
        this IMessageHub hub,
        string nodePath)
    {
        ArgumentNullException.ThrowIfNull(hub);
        var userId = ResolveUserId(hub);
        return ResolveEvaluator(hub)(hub, nodePath, userId);
    }

    /// <summary>
    /// Effective permissions for the explicit <paramref name="userId"/> on
    /// <paramref name="nodePath"/>.
    /// </summary>
    public static IObservable<Permission> GetEffectivePermissions(
        this IMessageHub hub,
        string nodePath,
        string userId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return ResolveEvaluator(hub)(hub, nodePath, userId);
    }

    /// <summary>
    /// True when the current user has <paramref name="permission"/> on
    /// <paramref name="nodePath"/>.
    /// </summary>
    public static IObservable<bool> CheckPermission(
        this IMessageHub hub,
        string nodePath,
        Permission permission)
    {
        ArgumentNullException.ThrowIfNull(hub);
        if (permission == Permission.None)
            return Observable.Return(true);
        return hub.GetEffectivePermissions(nodePath).Select(p => permission.IsMetBy(p));
    }

    /// <summary>
    /// True when <paramref name="userId"/> has <paramref name="permission"/> on
    /// <paramref name="nodePath"/>.
    /// </summary>
    public static IObservable<bool> CheckPermission(
        this IMessageHub hub,
        string nodePath,
        string userId,
        Permission permission)
    {
        ArgumentNullException.ThrowIfNull(hub);
        if (permission == Permission.None)
            return Observable.Return(true);
        return hub.GetEffectivePermissions(nodePath, userId).Select(p => permission.IsMetBy(p));
    }

    /// <summary>
    /// Runs ONE permission check and CLASSIFIES its outcome (issue #974): a verdict becomes
    /// <see cref="PermissionCheckOutcome.Granted"/> / <see cref="PermissionCheckOutcome.Denied"/>,
    /// while a fold that reaches NO verdict — because it FAULTED, or because it terminated without
    /// ever emitting (issue #2742) — becomes <see cref="PermissionCheckOutcome.Undetermined"/>.
    ///
    /// <para>🚨 <b>This observable always produces exactly one outcome.</b> That is contract, not a
    /// coincidence: every caller treats "no outcome" as "nothing refused the delivery", so an empty
    /// check is indistinguishable from an all-granted one. See the <c>DefaultIfEmpty</c> below.</para>
    ///
    /// <para>🚨 <b>This is the one place the distinction can be made, so it is the only place it is
    /// made.</b> The fold is the only party that knows whether it reached an answer. Callers branch
    /// on <see cref="PermissionCheckOutcome.IsUndetermined"/>; nothing upstream re-derives the
    /// difference from a <c>false</c> or from an exception message. Reporting a faulted fold as
    /// "Access denied" is not merely imprecise — it sends a correctly-entitled user to request
    /// permissions they already hold.</para>
    ///
    /// <para>The fault leg is a CLASSIFICATION, not a swallow: the reason travels out to the caller
    /// (which turns it into <see cref="MeshWeaver.Messaging.ErrorType.Unavailable"/> on the bus) and
    /// is logged by that caller. Nothing is defaulted to a verdict — and because
    /// <see cref="PermissionCheckOutcome.IsGranted"/> is <c>false</c> on the undetermined leg, a
    /// consumer that ignores the tri-state still fails CLOSED. Fail-closed and honest are not in
    /// tension here; the previous code was fail-closed and dishonest.</para>
    ///
    /// <para>🚨 Composed inside <see cref="Observable.Defer{TResult}(Func{IObservable{TResult}})"/>
    /// ON PURPOSE. Building the check touches <c>hub.Configuration</c> and
    /// <c>hub.ServiceProvider</c>, both of which THROW on a hub whose DI scope is mid-disposal —
    /// a synchronous throw that would otherwise escape past this classifier entirely and reach the
    /// delivery pipeline as an unclassified fault. That is the exact edge #970's own review sweep
    /// found in <c>LoadDbRolesAsync</c> (services resolved outside the classified chain); removing a
    /// <c>catch</c> MOVES a failure, it does not delete it, so the classifier's mouth has to be
    /// wide enough to swallow the composition too.</para>
    /// </summary>
    /// <param name="hub">The hub whose configured evaluator answers the check.</param>
    /// <param name="nodePath">Path the permission is evaluated on.</param>
    /// <param name="userId">The user the check is about — always explicit, never ambient.</param>
    /// <param name="permission">The permission being checked.</param>
    public static IObservable<PermissionCheckOutcome> CheckPermissionOutcome(
        this IMessageHub hub,
        string nodePath,
        string userId,
        Permission permission)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable
            .Defer(() => hub.CheckPermission(nodePath, userId, permission))
            .Select(PermissionCheckOutcome.FromVerdict)
            .Catch<PermissionCheckOutcome, Exception>(ex => Observable.Return(
                PermissionCheckOutcome.Undetermined(
                    $"permission fold on '{nodePath}' faulted: {ex.GetType().Name}: {ex.Message}")))
            // 🚨 SILENCE IS NOT CONSENT (issue #2742). A fold has THREE terminals, not two: it can
            // emit, it can fault — and it can COMPLETE WITHOUT EVER EMITTING. The third one had no
            // representation here, so it left this observable EMPTY, and an empty check is not a
            // refusal anywhere downstream: AccessControlPipeline's decision chain ends in
            // `.Take(1).Select(…).DefaultIfEmpty()`, whose null means "every check was granted" —
            // so it invoked `next` and DELIVERED the message. Measured on this tree before the fix:
            // an evaluator returning Observable.Empty<Permission>() let a [RequiresPermission(Read)]
            // GetDataRequest through with no failure at all. That is a full authorization BYPASS
            // arriving through the same door as the hang this issue is about — a leg of the
            // CombineLatest fold that produces no value. CombineLatest completes the instant ANY
            // source completes without having emitted, so one silent leg empties the whole fold;
            // the WithPermissionEvaluator seam (a public embedder extension point, see
            // MeshExtensions) reaches it directly.
            //
            // The tri-state already has the right word for "the fold produced no verdict", and it is
            // the same one a FAULT gets: Undetermined ⇒ IsGranted=false ⇒ fail CLOSED, reported as
            // ErrorType.Unavailable (retryable), never as "Access denied" — because no verdict was
            // reached, exactly as #974 established. Placed AFTER the Catch so it covers the whole
            // chain, and it can only fire on completion, so a healthy fold (which emits, then is
            // Take(1)'d by the caller) never sees it. Pinned by PermissionFoldSilentTerminalTest.
            //
            // 🚨 Built LAZILY, via nullable + DefaultIfEmpty() + a Select — never
            // `DefaultIfEmpty(Undetermined($"…"))`, whose argument is an ordinary C# expression and
            // is therefore evaluated on EVERY call: that shape formats the interpolated string and
            // allocates the outcome for every [RequiresPermission] delivery in the mesh, to hand it
            // to a branch that virtually never fires.
            .Select(outcome => (PermissionCheckOutcome?)outcome)
            .DefaultIfEmpty()
            .Select(outcome => outcome ?? PermissionCheckOutcome.Undetermined(
                $"permission fold on '{nodePath}' terminated without producing a verdict "
                + "(a source of the permission fold completed without emitting)"));
    }

    /// <summary>
    /// CLASSIFIED permission check for the CURRENT user (resolved from
    /// <see cref="AccessService.Context"/> / <see cref="AccessService.CircuitContext"/>) — the
    /// tri-state twin of <see cref="CheckPermission(IMessageHub,string,Permission)"/>, for callers
    /// that already run under the user's identity (a Blazor circuit, a layout-area render) and so
    /// have no explicit user id to pass.
    ///
    /// <para>🚨 Use this — never <c>CheckPermission(...).Catch(_ =&gt; Observable.Return(false))</c>
    /// — whenever the answer decides what a user is SHOWN or TOLD. That local catch is the shape
    /// issue #974 removed from <c>AccessControlPipeline</c>: it is fail-closed and a lie, and it
    /// turns a transient fold fault into a permanent-looking denial. See
    /// <see cref="CheckPermissionOutcome(IMessageHub,string,string,Permission)"/> for the full
    /// reasoning; identity is the only difference.</para>
    ///
    /// <para><b>Violators of that ban, and where the last one is (issue #2901).</b> The rule was
    /// stated here and then broken twice on the ANONYMOUS read path, which is the one place the
    /// lie is most expensive: a visitor who may well be entitled gets bounced to <c>/login</c>, or
    /// a public file answers "not found", while the actual fact is a degraded permission fold that
    /// nobody logged.
    /// <list type="bullet">
    ///   <item><description><c>AnonymousGate</c> (<c>Mesh.Contract</c>) — <b>fixed</b>: it now
    ///     returns the tri-state from <see cref="AnonymousGate.Evaluate"/>, and its boolean
    ///     projection <c>AllowAnonymous</c> is documented as usable only where "unknown" and "not
    ///     public" lead to the same action (sitemap, SEO metadata).</description></item>
    ///   <item><description><c>BlazorHostingExtensions.AllowContentRead</c> — in
    ///     <b>MeshWeaver.Plugins</b>, still on the swallow, and it is the half that makes
    ///     <c>/api/content</c> answer 404 for a fold that never reached a verdict. It cannot be
    ///     fixed from this repo; #2901 stays open until it is.</description></item>
    /// </list></para>
    ///
    /// <para>The identity is resolved INSIDE the deferred chain, so it is read at subscribe time
    /// (under the caller's ambient context) rather than when the observable was composed — and
    /// UNDER the classifier, because <c>ResolveUserId</c> touches <c>hub.ServiceProvider</c>, which
    /// throws on a hub whose DI scope is mid-disposal. Removing a <c>catch</c> MOVES a failure
    /// rather than deleting it, so the classifier has to be wide enough to cover the composition
    /// too — the same edge the explicit
    /// <see cref="Observable.Defer{TResult}(Func{IObservable{TResult}})"/> in the four-argument
    /// overload exists to close.</para>
    /// </summary>
    /// <param name="hub">The hub whose configured evaluator answers the check.</param>
    /// <param name="nodePath">Path the permission is evaluated on.</param>
    /// <param name="permission">The permission being checked.</param>
    public static IObservable<PermissionCheckOutcome> CheckPermissionOutcome(
        this IMessageHub hub,
        string nodePath,
        Permission permission)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable
            .Defer(() => hub.CheckPermissionOutcome(nodePath, ResolveUserId(hub), permission))
            .Catch<PermissionCheckOutcome, Exception>(ex => Observable.Return(
                PermissionCheckOutcome.Undetermined(
                    $"permission check on '{nodePath}' could not resolve the current user: "
                    + $"{ex.GetType().Name}: {ex.Message}")));
    }

    /// <summary>
    /// True when the current user (resolved from <see cref="AccessService.Context"/> /
    /// <see cref="AccessService.CircuitContext"/>) is a <b>global admin</b> — i.e. an
    /// admin on the <b>Admin partition</b> (<see cref="Permission.All"/> at scope
    /// <c>Admin</c>, granted by an <c>AccessAssignment</c> in <c>Admin/_Access</c>).
    /// <para>This is the ONE canonical platform-admin predicate — every "is this user a
    /// global/platform admin?" check goes through here, never an ad-hoc role-name or
    /// root-scope check.</para>
    ///
    /// <para>🚨 It answers "may this user run platform actions?", NOT "may this user read
    /// this data". A global admin is NOT a superuser: the grant is scoped to the Admin
    /// partition and confers <b>no Read on any other node</b> — spaces and user partitions
    /// evaluate to <see cref="Permission.None"/> for them, so gated content stays gated for
    /// admins too. Use this predicate to gate admin UI and platform operations; never as a
    /// stand-in for a read check on content. Doc/Architecture/AccessControl.md.</para>
    /// </summary>
    public static IObservable<bool> IsGlobalAdmin(this IMessageHub hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return hub.IsGlobalAdmin(ResolveUserId(hub));
    }

    /// <summary>
    /// True when <paramref name="userId"/> is a global admin — an admin on the Admin
    /// partition (<see cref="Permission.All"/> at scope <c>Admin</c>). See
    /// <see cref="IsGlobalAdmin(IMessageHub)"/>.
    /// </summary>
    public static IObservable<bool> IsGlobalAdmin(this IMessageHub hub, string userId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        // 🚨 A SERVICE principal never administers the platform, whatever a grant says: platform
        // administration is for people. The Admin-partition guard refuses such a grant at write
        // time; this is the read-side half, so a grant that got in by any other road (a group, a
        // hand-edited row) still confers nothing here. Doc/Architecture/ServiceIdentities.
        if (ServiceIdentity.IsServiceObjectId(userId))
            return Observable.Return(false);
        return hub.GetEffectivePermissions(PermissionEvaluator.AdminScope, userId)
            .Select(p => p.HasFlag(Permission.All));
    }

    /// <summary>
    /// Takes ONE authorization answer and <b>leaves the evaluator's Rx gate</b> before the
    /// caller's continuation runs. Use this — never a bare <c>.Take(1)</c> — whenever what
    /// follows the decision does REAL WORK (storage I/O, a hub write, a change-feed publish,
    /// invoking a downstream handler) rather than just projecting to a value or a UI control.
    ///
    /// <para><b>Why (issue #899).</b>
    /// <see cref="PermissionEvaluator.GetEffectivePermissions(IMessageHub,string,string)"/> is
    /// a <c>seed.Concat(enriched)</c> chain over an <c>Observable.CombineLatest</c> fold whose
    /// sources are cached <c>Replay(1)</c> queries. On a warm cache it therefore emits
    /// <b>synchronously during <c>Subscribe</c>, while holding that gate</b> (one gate per
    /// ancestor scope, nested). A bare <c>.Take(1).SelectMany(&lt;whole handler&gt;)</c> runs
    /// the ENTIRE handler body inside the lock. If the body then publishes a change, the
    /// (synchronous, by contract) fan-out walks shared gates — <c>PersistenceService.Changes</c>'s
    /// <c>Merge</c>, the process-wide <c>Replay(1)</c> in <c>IMeshNodeStreamCache</c> — and on
    /// into ANOTHER hub's fold. Two hubs doing that concurrently take {own fold gate, shared
    /// gate} in opposite orders and deadlock, with neither a success nor a failure response
    /// ever posted (the recursive-delete wedge in #899).</para>
    ///
    /// <para><b>This is the half that is safe to remove.</b> Synchronous change-feed delivery
    /// is a load-bearing contract — <c>PathResolutionService</c>'s resolution cache
    /// ("runs synchronously on the publisher's thread"), <c>MeshNodeStreamCache</c>'s
    /// failure-state reset ("the VERY NEXT read heals") and <c>Workspace</c>'s remote-stream
    /// eviction all depend on the invalidation landing before the writing call returns. Making
    /// the fan-out asynchronous breaks read-your-own-writes; releasing the gate does not. A
    /// cycle needs BOTH ingredients, so killing this one is sufficient.</para>
    ///
    /// <para>The decision is still TAKEN inside the fold — the evaluation and the answer are
    /// unchanged; only the continuation is moved off the gate, onto
    /// <see cref="Scheduler.Default"/>. This is what any pipeline that already hops through
    /// <c>IIoPool</c> gets for free, which is exactly why the Postgres-backed paths never
    /// reproduced the wedge and the fully-synchronous in-memory path did.</para>
    ///
    /// <para>🚨 Not needed for pure projections (a fold feeding a layout area,
    /// <c>.Select(p =&gt; control)</c>): those finish inside the gate and touch nothing shared.
    /// A hop there would only cost a scheduler round-trip. And like any <c>Take(1)</c>, this
    /// CLOSES the stream — never put it on a hot observable that a live data-bound view reads.</para>
    /// </summary>
    /// <typeparam name="T">The decision type — <see cref="Permission"/>, <c>bool</c>, or a
    /// validation result projected from one.</typeparam>
    /// <param name="decision">The authorization decision stream (hot and never-completing —
    /// it rides the live <c>AccessAssignment</c> synced query, hence the <c>Take(1)</c>).</param>
    public static IObservable<T> TakeDecisionOutsideGate<T>(this IObservable<T> decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return decision.Take(1).SelectMany(HopOffGate);
    }

    /// <summary>
    /// Re-emits <paramref name="value"/> on <see cref="Scheduler.Default"/> so the subscriber's
    /// continuation runs on a pool thread instead of on the emitting (gate-holding) thread.
    ///
    /// <para>🚨 <c>Observable.Return(value, scheduler)</c> inside <c>SelectMany</c>, NOT
    /// <c>ObserveOn(scheduler)</c>. Both leave the gate, but Rx's <c>ObserveOn</c> runs a
    /// long-running scheduled loop per subscription: measured on Rx 6.1.0, 64 live
    /// <c>ObserveOn(Scheduler.Default)</c> subscriptions took the process from 13 to <b>77</b>
    /// threads (released on dispose), while the <c>Observable.Return</c> form cost <b>3</b>. A
    /// permission check is subscribed per call, so <c>ObserveOn</c> would be a thread per
    /// in-flight check.</para>
    ///
    /// <para><b>Identity survives the hop.</b> <see cref="Scheduler.Default"/> queues through
    /// the thread pool with <c>ExecutionContext</c> capture, so the <c>AsyncLocal</c>
    /// <c>AccessService.Context</c> that is live on the emitting thread is still live in the
    /// continuation (verified against Rx 6.1.0). No <c>CarryAccessContext</c> wrap is needed
    /// on top of this — see Doc/Architecture/AccessContextPropagation.md.</para>
    /// </summary>
    private static IObservable<T> HopOffGate<T>(T value)
        => Observable.Return(value, Scheduler.Default);

    /// <summary>
    /// 🔑 LIVE: whether the CURRENT viewer (resolved from <see cref="AccessService.Context"/> /
    /// <see cref="AccessService.CircuitContext"/>) holds the role <paramref name="roleId"/> at
    /// <paramref name="nodePath"/>. Re-emits whenever a grant, a deny, a membership, a policy or a
    /// lock changes — a granted role turns it <c>true</c> without a reload, a revoked one
    /// <c>false</c>. Decided by the SAME role fold the permissions come from (scope chain,
    /// <see cref="Role.IsInheritable"/>, inheritance breaks, transitive group membership, Denied
    /// wins), never by a second evaluator; a role id that is neither built-in nor declared as a
    /// <c>Role</c> node is never held. See Doc/Architecture/RoleChecks.
    ///
    /// <para>Never complete it with <c>.Take(1)</c> when it feeds a view; a server-side decision
    /// takes one answer with <see cref="TakeDecisionOutsideGate{T}"/>.</para>
    /// </summary>
    public static IObservable<bool> HoldsRole(this IMessageHub hub, string nodePath, string roleId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable.Defer(() => hub.HoldsRole(nodePath, ResolveUserId(hub), roleId));
    }

    /// <summary>
    /// LIVE: whether <paramref name="userId"/> holds <paramref name="roleId"/> at
    /// <paramref name="nodePath"/>. See <see cref="HoldsRole(IMessageHub,string,string)"/>.
    /// </summary>
    public static IObservable<bool> HoldsRole(this IMessageHub hub, string nodePath, string userId, string roleId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentException.ThrowIfNullOrEmpty(roleId);
        return hub.HoldsAnyRole(nodePath, userId, [roleId]);
    }

    /// <summary>
    /// LIVE: whether the current viewer holds ANY of <paramref name="roleIds"/> at <paramref name="nodePath"/> (any-of),
    /// from ONE role fold for the whole set. 🚨 An empty list is REFUSED (<see cref="ArgumentException"/>): a role gate
    /// built from an empty list is a caller defect, and answering it either way would hide that — "no role asked" is
    /// the caller's own branch, never this method's.
    /// </summary>
    public static IObservable<bool> HoldsAnyRole(this IMessageHub hub, string nodePath, IReadOnlyCollection<string> roleIds)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(roleIds);
        if (roleIds.Count == 0)
            throw new ArgumentException("HoldsAnyRole needs at least one role id; a move that asks no role must not ask.", nameof(roleIds));
        return Observable.Defer(() => hub.HoldsAnyRole(nodePath, ResolveUserId(hub), roleIds));
    }

    /// <summary>
    /// LIVE: whether <paramref name="userId"/> holds ANY of <paramref name="roleIds"/> at <paramref name="nodePath"/>
    /// (any-of), from one role fold. An empty list is refused, as above.
    /// </summary>
    public static IObservable<bool> HoldsAnyRole(this IMessageHub hub, string nodePath, string userId, IReadOnlyCollection<string> roleIds)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(roleIds);
        if (roleIds.Count == 0)
            throw new ArgumentException("HoldsAnyRole needs at least one role id; a move that asks no role must not ask.", nameof(roleIds));
        // A hub built WITHOUT AddRowLevelSecurity (a session hub, an execution hub — they copy only
        // the permission evaluator) falls back to the MESH hub's role evaluator rather than to the
        // ungated default: a role gate must never read "held" because the asking hub happened to
        // be a child that inherited nothing (the #3121 shape, for roles).
        var evaluator = hub.Configuration.Get<HeldRoleDelegate>()
                        ?? hub.GetMeshHub().Configuration.Get<HeldRoleDelegate>()
                        ?? MessageHubPermissionExtensions.DefaultHeldRoleEvaluator;
        return evaluator(hub, nodePath, userId, roleIds);
    }

    /// <summary>
    /// LIVE: who holds roles at <paramref name="scope"/> — every assignment on the scope and its ancestors (one role, or
    /// all when <paramref name="roleId"/> is null), group grants expanded to their members, denials shown as such, and
    /// for each subject whether it HOLDS the role there (<see cref="HoldsRole(IMessageHub,string,string,string)"/>).
    /// Visible only to a viewer with the manage-access right on the scope; anyone else gets
    /// <see cref="RoleHoldersView.Visible"/> false and no rows. See Doc/Architecture/RoleChecks.
    /// </summary>
    public static IObservable<RoleHoldersView> GetRoleHolders(this IMessageHub hub, string scope, string? roleId = null)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable.Defer(() => PermissionEvaluator.ObserveRoleHolders(hub, scope, ResolveUserId(hub), roleId));
    }

    /// <summary><see cref="GetRoleHolders(IMessageHub,string,string)"/> for an explicit viewer.</summary>
    public static IObservable<RoleHoldersView> GetRoleHolders(this IMessageHub hub, string scope, string viewerId, string? roleId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return PermissionEvaluator.ObserveRoleHolders(hub, scope, viewerId, roleId);
    }

    /// <summary>
    /// LIVE: which roles <paramref name="userId"/> is assigned where, directly or through a group, with whether they
    /// hold each there. The current viewer sees every row when they ARE the user, otherwise only the rows on scopes they
    /// may manage access on. See Doc/Architecture/RoleChecks.
    /// </summary>
    public static IObservable<ImmutableList<RoleHolding>> GetRolesOf(this IMessageHub hub, string userId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable.Defer(() => PermissionEvaluator.ObserveRolesOf(hub, userId, ResolveUserId(hub)));
    }

    /// <summary>
    /// LIVE: who is assigned <paramref name="roleId"/> anywhere — users and groups (expanded to their members), denials
    /// as such, each with whether they hold it where it was assigned — shown only on scopes the current viewer may
    /// manage access on. See Doc/Architecture/RoleChecks.
    /// </summary>
    public static IObservable<ImmutableList<RoleHolding>> GetHoldersOfRole(this IMessageHub hub, string roleId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable.Defer(() => PermissionEvaluator.ObserveHoldersOfRole(hub, roleId, ResolveUserId(hub)));
    }

    /// <summary><see cref="GetHoldersOfRole(IMessageHub,string)"/> for an explicit viewer.</summary>
    public static IObservable<ImmutableList<RoleHolding>> GetHoldersOfRole(this IMessageHub hub, string roleId, string viewerId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return PermissionEvaluator.ObserveHoldersOfRole(hub, roleId, viewerId);
    }

    /// <summary><see cref="GetRolesOf(IMessageHub,string)"/> for an explicit viewer.</summary>
    public static IObservable<ImmutableList<RoleHolding>> GetRolesOf(this IMessageHub hub, string userId, string viewerId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return PermissionEvaluator.ObserveRolesOf(hub, userId, viewerId);
    }

    /// <summary>
    /// Resolve a role definition (built-in or custom) by id.
    /// </summary>
    public static IObservable<Role?> GetRole(this IMessageHub hub, string roleId)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return PermissionEvaluator.GetRole(hub, roleId);
    }

    /// <summary>All available roles — built-in + custom Role MeshNodes.</summary>
    public static IObservable<Role> GetRoles(this IMessageHub hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return PermissionEvaluator.GetRoles(hub);
    }

    /// <summary>
    /// The current <see cref="PartitionAccessPolicy"/> at <paramref name="targetNamespace"/>,
    /// or <c>null</c> if none.
    /// </summary>
    public static IObservable<PartitionAccessPolicy?> GetPolicy(
        this IMessageHub hub, string targetNamespace)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return PermissionEvaluator.GetPolicy(hub, targetNamespace);
    }

    /// <summary>
    /// The mesh path to REDIRECT a viewer to when they lack access to <paramref name="targetNamespace"/>
    /// — the nearest scope's <see cref="PartitionAccessPolicy.RedirectOnDenied"/> (normalized, no leading
    /// '/'), or <c>null</c> if none is configured. The GUI reads this on a real access-denied to send the
    /// viewer to a public page ("if no access, redirect here") instead of a dead-end error.
    /// </summary>
    public static IObservable<string?> GetRedirectOnDenied(
        this IMessageHub hub, string targetNamespace)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return PermissionEvaluator.GetRedirectOnDenied(hub, targetNamespace);
    }

    /// <summary>
    /// Whether <paramref name="targetNamespace"/> opts in to describing ITSELF in a link preview
    /// while its content stays gated — the nearest scope's
    /// <see cref="PartitionAccessPolicy.PublicPreview"/>, <c>false</c> when no scope states one.
    ///
    /// <para>🚨 A DISCLOSURE answer, never an access one: it never grants Read, and no caller may
    /// serve content on it. The only sanctioned consumers are the crawler-facing head and the share
    /// card / icon routes it declares, which between them disclose the node's <c>Name</c>, its
    /// authored summary and its <c>Icon</c> — and never its body.</para>
    /// </summary>
    public static IObservable<bool> GetPublicPreview(
        this IMessageHub hub, string targetNamespace)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return PermissionEvaluator.GetPublicPreview(hub, targetNamespace);
    }

    private static EffectivePermissionsDelegate ResolveEvaluator(IMessageHub hub) =>
        hub.Configuration.Get<EffectivePermissionsDelegate>()
        ?? MessageHubPermissionExtensions.DefaultEvaluator;

    private static string ResolveUserId(IMessageHub hub)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var context = accessService?.Context ?? accessService?.CircuitContext;
        var userId = context?.ObjectId;
        if (string.IsNullOrEmpty(userId) || context?.IsVirtual == true)
            userId = WellKnownUsers.Anonymous;
        return userId;
    }
}
