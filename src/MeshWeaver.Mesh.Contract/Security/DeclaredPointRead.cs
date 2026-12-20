using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh.Security;

/// <summary>
/// Decides a node type's DECLARED point read (<see cref="PointReadDeclaration"/>): whether a caller
/// may read the ONE node at a path because the node's type declares it and the node names the
/// caller's audience (MeshWeaver#4306).
///
/// <para><b>Consulted only for a point read, and only after the standard check DEFINITIVELY
/// denied.</b> The seams that serve a single node at its own path ask it on a denial: the RLS node
/// validator for a read whose context says it is a point read
/// (<see cref="NodeValidationContext.IsPointRead"/>, set by the node hub's own data read), the
/// <c>[RequiresPermission]</c> delivery gate for a Read on the hub's own path — and there ONLY for
/// the allow-listed request shapes (<see cref="RequestShape"/>: the node itself, or a layout area the
/// type declares) — and the node-stream cache's read gate. An undetermined check is
/// never re-decided here. Its answer replaces the denial only when it ADMITS. Listings and queries
/// never ask it — a query's row filter leaves <see cref="NodeValidationContext.IsPointRead"/> false,
/// and the Postgres permission table knows nothing of it — so a node admitted this way is invisible
/// to every listing. It is not a grant row and it never enters the permission fold.</para>
///
/// <para><b>Live.</b> <see cref="Admits"/> reads the node from its OWNER's current state (the owner's
/// own answer first, then the node stream, as System — never a stored snapshot or a mirror the owner
/// has already moved past), follows the type's
/// declaration, withdraws at the node's expiry and follows a group audience's memberships. A seam
/// takes the first verdict; the node stream keeps following it and cuts an admitted subscription
/// when it turns false (revocation, expiry, a changed audience, a removed declaration).</para>
///
/// <para><b>Fail closed.</b> No node, a node the platform did not issue, a node outside the declared
/// namespace, a type the platform does not own, no declaration, a revoked or expired node, an
/// unmatched subject, an anonymous caller (named, or on a VIRTUAL context) on an instance that denies
/// anonymous access, an API-token caller, and every fault all answer <c>false</c>.</para>
/// </summary>
public static class DeclaredPointRead
{
    /// <summary>The <c>NodeTypeDefinition</c> property that carries the declaration.</summary>
    public const string DeclarationProperty = "pointRead";

    /// <summary>
    /// Whether <paramref name="caller"/> may point-read the node at <paramref name="path"/> through
    /// its type's declared point read — LIVE: re-emits when the node, its type's declaration, the
    /// expiry or a group audience's memberships change it. Everything is read here as System from
    /// the owners' current state, never taken from a caller-supplied context. Cold.
    /// </summary>
    /// <param name="hub">The hub asking.</param>
    /// <param name="path">The exact path being read.</param>
    /// <param name="caller">The caller's context; null or virtual is the anonymous caller.</param>
    /// <param name="area">Null for a read of the node itself; otherwise the layout area of the node to
    /// render (<c>""</c> = the default area), admitted only when the declaration lists it
    /// (<see cref="PointReadDeclaration.Areas"/>).</param>
    public static IObservable<bool> Admits(IMessageHub hub, string path, AccessContext? caller, string? area = null)
        => AdmitsCore(hub, path, caller, area, undecidedIsError: false);

    /// <summary>
    /// <see cref="Admits"/> for a seam that FOLLOWS an admitted read and must tell "the declaration
    /// no longer admits" from "it could not be decided" (MeshWeaver#7825, review of #7832): a lookup
    /// that faults, or an ownership re-check that stalls past the permission-establishment budget, is
    /// an ERROR on the verdict here — never <c>false</c> — so the follow ends the read as NO VERDICT
    /// instead of as a denial. Every decided outcome is the same as <see cref="Admits"/>. Cold.
    /// </summary>
    /// <param name="hub">The hub asking.</param>
    /// <param name="path">The exact path being read.</param>
    /// <param name="caller">The caller's context; null or virtual is the anonymous caller.</param>
    /// <param name="area">As for <see cref="Admits"/>.</param>
    public static IObservable<bool> AdmitsOrUndecided(IMessageHub hub, string path, AccessContext? caller, string? area = null)
        => AdmitsCore(hub, path, caller, area, undecidedIsError: true);

    private static IObservable<bool> AdmitsCore(IMessageHub hub, string path, AccessContext? caller, string? area, bool undecidedIsError)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable.Defer(() =>
        {
            var userId = SubjectOf(caller);
            // 🚨 An API token is admitted by the permission fold or not at all: the fold clamps a
            // token by its scope's live `api` policy (PermissionEvaluator), which a declaration —
            // a browser surface — must not reopen.
            // A System caller never needs a declaration (the fold grants it everything), so a System
            // identity reaching this point is an ambient context leaking into a caller's place — refused.
            if (string.IsNullOrEmpty(path) || caller?.IsApiToken == true
                || string.Equals(userId, WellKnownUsers.System, StringComparison.OrdinalIgnoreCase)
                || AnonymousAccess.Refuses(hub.ServiceProvider, userId, caller))
                return Observable.Return(false);
            var options = hub.JsonSerializerOptions;
            var access = hub.ServiceProvider.GetService<AccessService>();
            // A stored existence probe first, so a path with nothing stored opens no live read (a
            // point read of an absent node terminates NotFound). A stale NEGATIVE refuses — the
            // closed direction; content is never decided from this snapshot.
            return UnlessLocked(hub, userId, hub.ReadStoredNode(path)
                .Take(1)
                .DefaultIfEmpty(null)
                .SelectMany(stored => stored is null
                    ? Observable.Return(false)
                    : OwnerCurrent(hub, access, path, undecidedIsError)
                        .Select(node => Decide(hub, access, node, userId, caller, options, area, undecidedIsError))
                        .Switch()))
                .DistinctUntilChanged()
                .Catch((Exception ex) =>
                {
                    hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(DeclaredPointRead))
                        .LogWarning(ex, "The declared point read of {Path} for {User} could not be decided — refused", path, userId);
                    return undecidedIsError ? Observable.Throw<bool>(ex) : Observable.Return(false);
                });
        });
    }

    /// <summary>
    /// <paramref name="verdict"/>, unless a lock applies to <paramref name="userId"/>
    /// (<see cref="AccountLocks.ObserveLocked(IMessageHub,string?)"/>) — then <c>false</c>, live: a
    /// lock landing while the read is followed withdraws the admission on the same subscription. A
    /// declaration's audience (the public, the matching user) never admits a locked account.
    /// </summary>
    private static IObservable<bool> UnlessLocked(IMessageHub hub, string? userId, IObservable<bool> verdict)
        => !AccountLocks.IsLockable(userId)
            ? verdict
            : AccountLocks.ObserveLocked(hub, userId)
                .Select(locked => locked ? Observable.Return(false) : verdict)
                .Switch();

    /// <summary>
    /// The live Read verdict of a POINT read of <paramref name="path"/> for <paramref name="viewer"/>,
    /// decided the way the RLS validator decides a point read: the node type's own
    /// <see cref="INodeTypeAccessRule"/> for Read when one governs, otherwise the permission fold —
    /// both evaluated AS <paramref name="viewer"/> — and, only when that is a DEFINITIVE denial, the
    /// declared point read. For a page that must follow whether its viewer may still read the node
    /// it shows. Never use it to filter a listing: a listing is not a point read.
    ///
    /// <para>🚨 <b>The standard leg runs under the viewer's context, never the ambient one</b>
    /// (MeshWeaver#4306, follow-up 3). The fold reads the caller's flags off the AMBIENT context
    /// (the API-token clamp reads <see cref="AccessContext.IsApiToken"/>), so a check composed under
    /// whatever context happened to be ambient answered a Bearer viewer as if it were a browser — and
    /// a browser viewer as if it were a token when a token was ambient.</para>
    ///
    /// <para>🚨 <b>The type's rule is consulted, as at every other point-read seam</b> (follow-up 4).
    /// A rule that DENIES outranks a grant the fold would give; a rule that GRANTS admits; a rule
    /// that faults or answers nothing is UNDETERMINED, which fails closed and is never re-decided
    /// through the declaration — exactly as the RLS validator treats it.</para>
    ///
    /// <para>🚨 <b>Live in all of its inputs</b> (review of #7013). The standard leg is
    /// <see cref="ObserveStandardRead"/> — see there for what it follows.</para>
    /// </summary>
    /// <param name="hub">The hub asking.</param>
    /// <param name="path">The exact path being read.</param>
    /// <param name="viewer">The viewer's context as the render turn resolved it — its virtual and API-token flags are kept; null is the anonymous viewer.</param>
    public static IObservable<bool> ObservePointRead(IMessageHub hub, string path, AccessContext? viewer)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable.Defer(() =>
        {
            var userId = SubjectOf(viewer);
            // The instance-level anonymous switch outranks every rule, as at the RLS validator.
            if (string.IsNullOrEmpty(path) || AnonymousAccess.Refuses(hub.ServiceProvider, userId, viewer))
                return Observable.Return(false);
            return ObserveStandardRead(hub, path, viewer)
                .Select(outcome => outcome.IsGranted
                    ? Observable.Return(true)
                    // "We could not check" is never laundered into a declaration question.
                    : outcome.IsUndetermined
                        ? Observable.Return(false)
                        : Admits(hub, path, viewer))
                .Switch()
                .DistinctUntilChanged()
                .Catch((Exception ex) =>
                {
                    Logger(hub)?.LogWarning(ex, "The point-read verdict of {Path} for {User} could not be decided — refused", path, userId);
                    return Observable.Return(false);
                });
        });
    }

    /// <summary>
    /// 🚨 <b>THE live standard-read path</b> of a point read of <paramref name="path"/> for
    /// <paramref name="viewer"/>: the type's <see cref="INodeTypeAccessRule"/> for Read when one
    /// governs, otherwise the permission fold — re-decided whenever an input of that decision
    /// changes, for the whole subscription. Use it wherever a verdict must FOLLOW the read (an open
    /// page, an admitted subscription), never to filter a listing.
    ///
    /// <list type="bullet">
    ///   <item><description><b>The node is the OWNER's current revision</b>, never a stored snapshot:
    ///     storage is only an existence probe (a point read of an absent node opens no live read), then
    ///     every revision the owner acknowledges re-selects the rule and re-supplies its
    ///     <see cref="NodeValidationContext.Node"/> — a repointed <see cref="MeshNode.MainNode"/> or a
    ///     changed <see cref="MeshNode.NodeType"/> decides the very next verdict. A node the owner no
    ///     longer has is <see cref="PermissionCheckOutcome.Denied"/>.</description></item>
    ///   <item><description><b>A rule is re-ASKED, because its contract is one verdict</b>
    ///     (<c>NodeTypeAccessRuleSet</c>'s lease takes the first; <c>SpaceAccessRule</c> does too). It is
    ///     asked again on every revision, whenever the viewer's live permission fold on the node or its
    ///     <see cref="MeshNode.MainNode"/> re-emits, and whenever an access input commits anywhere in
    ///     the mesh (<see cref="IMeshInvalidationFeed"/>: an <c>AccessAssignment</c>,
    ///     <c>GroupMembership</c>, <c>PartitionAccessPolicy</c> or <c>Role</c>) — so a revoked grant
    ///     withdraws a rule's earlier grant on the SAME subscription. No timer, no poll.</description></item>
    ///   <item><description><b>Every evaluation runs AS <paramref name="viewer"/></b>, each one
    ///     re-established under <see cref="ImpersonationScopeExtensions.RunAs{T}(AccessService?, AccessContext?, Func{IObservable{T}})"/>
    ///     at the moment it subscribes — a re-evaluation triggered from another thread never inherits
    ///     that thread's context.</description></item>
    ///   <item><description><b>Fail closed.</b> A rule or fold that faults or completes without a
    ///     verdict is <see cref="PermissionCheckOutcome.Undetermined(string)"/>.</description></item>
    /// </list>
    /// </summary>
    /// <param name="hub">The hub asking.</param>
    /// <param name="path">The exact path being read.</param>
    /// <param name="viewer">The viewer's context, flags and all; null is the anonymous viewer.</param>
    public static IObservable<PermissionCheckOutcome> ObserveStandardRead(IMessageHub hub, string path, AccessContext? viewer)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return StandingReadWithPendingMarker(hub, path, viewer)
            .Select(outcome => outcome ?? PermissionCheckOutcome.Undetermined($"the Read check on '{path}' is being re-decided"))
            .DistinctUntilChanged();
    }

    /// <summary>
    /// <see cref="ObserveStandardRead"/> for a seam that must tell a re-check IN FLIGHT apart from a
    /// settled verdict: the same live standard read — the same inputs, the same fail-closed
    /// classification — except that while a signal has withdrawn an established verdict and its
    /// re-check has not answered yet, it emits <c>null</c> ("being re-decided") where
    /// <see cref="ObserveStandardRead"/> emits an undetermined outcome. The re-check is bounded by the
    /// permission-establishment budget; past it the answer IS undetermined — and that budget bounds
    /// the whole PENDING PERIOD, not each evaluation, so access commits that keep replacing a stalled
    /// re-check cannot hold it pending past the budget (<see cref="BoundPendingPeriods"/>).
    ///
    /// <para>🚨 For an owner-side subscription that follows a STANDING grant (MeshWeaver#7298, the
    /// residual of #7016). Ending a subscription is terminal, and every access commit on the node's
    /// scopes — any group membership or role anywhere in the mesh — withdraws the verdict while it is
    /// re-checked; a subscription that ended on the pending marker would end on every unrelated
    /// commit. A <c>null</c> HOLDS instead: it admits nothing new and ends nothing already admitted,
    /// and only the settled answer — granted, denied or undetermined — decides.</para>
    /// </summary>
    /// <param name="hub">The hub asking.</param>
    /// <param name="path">The exact path being read.</param>
    /// <param name="viewer">The viewer's context, flags and all; null is the anonymous viewer.</param>
    public static IObservable<PermissionCheckOutcome?> ObserveStandingRead(IMessageHub hub, string path, AccessContext? viewer)
    {
        ArgumentNullException.ThrowIfNull(hub);
        var budget = (hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
            .PermissionEstablishmentBudget;
        return BoundPendingPeriods(StandingReadWithPendingMarker(hub, path, viewer), budget, path, Scheduler.Default);
    }

    /// <summary>
    /// 🚨 Gives every CONTINUOUS pending period of <paramref name="standing"/> one deadline, however
    /// many withdrawals it spans (review of #7329, thread 4391236664). Each evaluation is bounded by
    /// the budget, but every access commit replaces the evaluation in flight and restarts ITS
    /// timeout — so a stalled rule under commits arriving faster than the budget stayed pending
    /// forever, and an already-admitted subscription that holds on pending stayed open on a verdict
    /// nobody could reach. A <c>null</c> repeated by a further invalidation is the SAME period and
    /// never restarts the deadline; past it the answer IS undetermined, and only a settled verdict
    /// ends the period.
    /// </summary>
    /// <param name="standing">The standing verdict with its pending marker (<c>null</c>).</param>
    /// <param name="budget">The permission-establishment budget one pending period may last.</param>
    /// <param name="path">The path being read, for the undetermined outcome's reason.</param>
    /// <param name="scheduler">Where the deadline runs.</param>
    internal static IObservable<PermissionCheckOutcome?> BoundPendingPeriods(
        IObservable<PermissionCheckOutcome?> standing, TimeSpan budget, string path, IScheduler scheduler) =>
        standing
            // One pending period: consecutive nulls collapse, so the deadline below starts once.
            .DistinctUntilChanged()
            .Select(outcome => outcome is null
                ? Observable.Timer(budget, scheduler)
                    .Select(_ => (PermissionCheckOutcome?)PermissionCheckOutcome.Undetermined(
                        $"the Read check on '{path}' stayed undecided past the permission-establishment budget ({budget})"))
                    .StartWithInline((PermissionCheckOutcome?)null)
                : Observable.Return(outcome))
            .Switch()
            .DistinctUntilChanged();

    /// <summary>The live standing Read with its pending marker and no bound on a pending period; see <see cref="ObserveStandingRead"/>.</summary>
    private static IObservable<PermissionCheckOutcome?> StandingReadWithPendingMarker(IMessageHub hub, string path, AccessContext? viewer)
    {
        // 🔒 A locked account (AccountLock) is DENIED here, live: the type's rule (a profile readable by
        // every signed-in user) would otherwise admit it without asking the fold, and a lock that lands
        // while the read is open withdraws it on the same subscription.
        var subject = SubjectOf(viewer);
        if (AccountLocks.IsLockable(subject))
            return AccountLocks.ObserveLocked(hub, subject)
                .Select(locked => locked
                    ? Observable.Return<PermissionCheckOutcome?>(PermissionCheckOutcome.Denied)
                    : StandingReadUnlocked(hub, path, viewer))
                .Switch();
        return StandingReadUnlocked(hub, path, viewer);
    }

    private static IObservable<PermissionCheckOutcome?> StandingReadUnlocked(IMessageHub hub, string path, AccessContext? viewer)
    {
        return Observable.Defer(() =>
        {
            if (string.IsNullOrEmpty(path))
                return Observable.Return<PermissionCheckOutcome?>(PermissionCheckOutcome.Denied);
            var userId = SubjectOf(viewer);
            var identity = viewer ?? new AccessContext { ObjectId = WellKnownUsers.Anonymous, Name = WellKnownUsers.Anonymous };
            var access = hub.ServiceProvider.GetService<AccessService>();
            var logger = Logger(hub);
            return hub.ReadStoredNode(path)
                .Take(1)
                .DefaultIfEmpty(null)
                .SelectMany(stored => stored is null
                    ? Observable.Return<PermissionCheckOutcome?>(PermissionCheckOutcome.Denied)
                    // Off the mirror's gate, in order, before a revision subscribes a rule or a fold.
                    : OffTheGate(OwnerCurrent(hub, access, path)
                            .DistinctUntilChanged(node => node?.Version ?? long.MinValue))
                        .Select(node => node is null
                            ? Observable.Return<PermissionCheckOutcome?>(PermissionCheckOutcome.Denied)
                            : StandardRead(hub, access, path, node, identity, userId, logger))
                        .Select(evaluation => (evaluation, withdraw: true))
                        .SwitchFailClosed())
                .DistinctUntilChanged()
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex, "The Read check of {Path} for {User} could not reach a verdict — undetermined, refused", path, userId);
                    return Observable.Return<PermissionCheckOutcome?>(
                        PermissionCheckOutcome.Undetermined($"the Read check on '{path}' failed ({ex.GetType().Name})"));
                });
        });
    }

    /// <summary>
    /// The standard leg for ONE owner revision: the governing rule (looked up afresh on each
    /// evaluation), or — when no rule governs — the
    /// permission fold, each re-decided as ONE verdict on every signal of the ONE input set
    /// (<see cref="ReadInputsChanged"/>). Both branches share the set, the pending withdrawal
    /// (<see cref="SwitchFailClosed"/>), the viewer's context and the per-evaluation budget.
    /// </summary>
    private static IObservable<PermissionCheckOutcome?> StandardRead(
        IMessageHub hub, AccessService? access, string path, MeshNode node, AccessContext viewer, string userId, ILogger? logger)
    {
        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Read,
            Node = node,
            AccessContext = viewer,
            IsPointRead = true,
        };
        // 🚨 Each evaluation is ONE verdict, bounded by the same budget the RLS validator holds a
        // check to: a re-evaluation that never answers times out INTO Classified and is undetermined
        // — refused. The idle live subscription itself is never timed out; only each evaluation is.
        // Liveness comes from the signals, never from an evaluation staying subscribed: the fold
        // resolves a custom role from ONE value of the role catalog, so a fold kept open would keep
        // that value.
        var budget = (hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
            .PermissionEstablishmentBudget;
        // 🚨 The governing rule is resolved on EVERY evaluation, never once per revision: the rule
        // set answers from the rules that can serve NOW (a module's rule that was absent can arrive,
        // one that could not be produced can recover), so a rule captured with the revision would
        // keep re-checking a lookup that no longer holds — a captured "no rule" grants through the
        // fold after a denying rule has arrived.
        IObservable<bool> Evaluate() => NodeTypeAccessRuleGate.Find(hub, node.NodeType, NodeOperation.Read) is { } rule
            ? rule.HasAccess(context, userId)
            : hub.CheckPermission(path, userId, Permission.Read);
        // 🚨 The signals are ATTACHED before the first evaluation is seeded (MeshWeaver#7367): a seed
        // emitted ahead of them let a commit that landed after the first evaluation read its inputs,
        // but before the feed handler attached, go unannounced — the verdict kept the old decision.
        return OffTheGate(AttachedThenSeeded(ReadInputsChanged(hub, access, node, viewer, userId), false))
            .Select(withdraw => (evaluation: Classified(
                access.RunAs(viewer, () => Observable.Defer(Evaluate).Take(1).Timeout(budget)),
                path, userId, logger).Select(outcome => (PermissionCheckOutcome?)outcome), withdraw))
            .SwitchFailClosed();
    }

    /// <summary>
    /// 🚨 <b>THE input set of a Read decision — the contract: any input the evaluation reads must be
    /// a signal here.</b> Derived from what the evaluation actually consults:
    /// <list type="bullet">
    ///   <item><description>the permission fold on the node, on its <see cref="MeshNode.MainNode"/>
    ///     (<c>SatelliteAccessRule</c>), on the PARTITION ROOT of each (<c>StorageBindingAccessRule</c>
    ///     reads Update on the root; a descendant's <c>_Policy</c> can break inheritance so the node's
    ///     own fold never moves) and on <c>Admin</c> (<c>IsGlobalAdmin</c>: <c>SpaceAccessRule</c>,
    ///     <c>GitHubSyncConfigAccessRule</c>) — each subscribed AS the viewer, and re-subscribed on
    ///     every role-catalog value so its mask is computed under the CURRENT role definitions;</description></item>
    ///   <item><description>the custom-role catalog's own emissions — the fold resolves a role from ONE
    ///     catalog value and does not re-emit on a role change or deletion;</description></item>
    ///   <item><description>access-input commits on the invalidation feed that can reach this node
    ///     (<see cref="AffectsRead(MeshChangeEvent, System.Collections.Immutable.ImmutableHashSet{string})"/>: grants, policies and sync configs on its scopes, memberships,
    ///     roles, path-placed typeless deletions) — the content a rule reads from storage
    ///     (<c>{space}/_GitSync</c>) is among them;</description></item>
    ///   <item><description>every declared feed gap.</description></item>
    /// </list>
    /// A fold's or the catalog's INITIAL value establishes the verdict (no withdrawal); every later
    /// signal withdraws it until its re-check answers. A fold that faults faults this signal, which
    /// the caller reports as undetermined — never a silent stop.
    /// </summary>
    private static IObservable<bool> ReadInputsChanged(
        IMessageHub hub, AccessService? access, MeshNode node, AccessContext viewer, string userId)
    {
        var catalog = PermissionEvaluator.ObserveRoleCatalog(hub);
        // 🚨 The watched folds are RE-SUBSCRIBED on every role-catalog value. A fold resolves a custom
        // role from ONE catalog value and never recomputes when a definition changes, so a watcher
        // kept across a role change holds a mask computed under the OLD definition. A later
        // convergence of its assignments then lands as a non-change (e.g. None → None after a
        // promotion and a revocation) and is suppressed — the one signal that should have corrected
        // a re-check that read the assignments from before their commit. A fold re-subscribed under
        // the current catalog makes that convergence a change (Read → None). The first generation's
        // initial values establish the verdict; a later generation's withdraw it like any signal.
        var folds = catalog
            .Select((_, generation) => FoldScopes(node)
                .Select(p => access.RunAs(viewer, () => hub.GetEffectivePermissions(p, userId))
                    .DistinctUntilChanged()
                    .Select((_, index) => generation > 0 || index > 0))
                .MergeInline())
            .Switch();
        var scopes = ReadScopes(node);
        var feed = hub.ServiceProvider.GetService<IMeshInvalidationFeed>();
        var commits = feed is null
            ? Observable.Never<bool>()
            // The feed's handler is forwarded as-is and the filter runs as an Rx operator, so a fault
            // in AffectsRead reaches this signal's OnError (reported undetermined by the caller)
            // instead of being thrown out of the feed's delivery callback.
            : Observable.Create<MeshChangeEvent>(observer => feed.Subscribe(observer.OnNext))
                .Where(change => AffectsRead(change, scopes))
                .Select(_ => true);
        // A gap is a declared hole in the feed: commits made elsewhere in that window were never
        // announced here, so any of them may have moved this decision.
        var gaps = feed is null
            ? Observable.Never<bool>()
            : feed.Gaps.Select(_ => true);
        var roles = catalog.Select((_, index) => index > 0);
        return InlineRxOperators.MergeInline(folds, commits, gaps, roles);
    }

    /// <summary>
    /// The paths whose live permission fold is part of a Read decision about <paramref name="node"/>:
    /// the node, its <see cref="MeshNode.MainNode"/>, the partition root of each, and <c>Admin</c>.
    /// </summary>
    internal static IReadOnlyList<string> FoldScopes(MeshNode node)
        => new[] { node.Path, node.MainNode, RootOf(node.Path), RootOf(node.MainNode), PermissionEvaluator.AdminScope }
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => p!.Trim('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string? RootOf(string? path)
        => string.IsNullOrEmpty(path) ? null : path.Trim('/').Split('/', 2)[0];

    /// <summary>
    /// 🚨 <b>Fail closed while pending.</b> Switches to each new evaluation, and when the signal that
    /// started it WITHDRAWS (a change after the verdict was established) and a verdict has already
    /// been emitted, the evaluation starts with the "re-check pending" marker (<c>null</c>, which
    /// <see cref="ObserveStandardRead"/> reports as undetermined) — only its own answer can grant
    /// again. A stall therefore stays refused, and a stream of signals can never keep an earlier
    /// grant alive by restarting the evaluation that would have replaced it.
    /// The signals that ESTABLISH a verdict (the first evaluation, a fold's initial value) withdraw
    /// nothing, so opening a page does not blink.
    /// </summary>
    private static IObservable<PermissionCheckOutcome?> SwitchFailClosed(
        this IObservable<(IObservable<PermissionCheckOutcome?> evaluation, bool withdraw)> evaluations)
        => Observable.Defer(() =>
        {
            var emitted = 0;
            PermissionCheckOutcome? pending = null;
            return evaluations
                .Select(next => next.withdraw && Volatile.Read(ref emitted) == 1
                    ? next.evaluation.StartWithInline(pending)
                    : next.evaluation)
                .Switch()
                .Do(_ => Volatile.Write(ref emitted, 1));
        });

    /// <summary>
    /// Re-emits each notification of <paramref name="source"/> as its OWN pool work item, in order —
    /// off every source gate (the permission fold's <c>CombineLatest</c>, the node-stream mirror, the
    /// invalidation feed's delivery) before the caller re-evaluates, so a re-evaluation that enters
    /// another fold never runs inside the gate that signalled it (the #899 lock-order hazard
    /// <c>HubPermissionExtensions.TakeDecisionOutsideGate</c> documents). Per notification, never a
    /// long-lived <c>ObserveOn</c>: each notification is an <c>Observable.Return(value, Scheduler.Default)</c>
    /// that completes after one pool work item (the <c>HopOffGate</c> shape in
    /// <c>HubPermissionExtensions</c>), so no scheduled loop — and no thread — is held per open
    /// subscription. The identity is NOT carried across the hop — the
    /// caller re-establishes it (<c>RunAs(viewer)</c>) for each evaluation.
    /// </summary>
    internal static IObservable<T> OffTheGate<T>(IObservable<T> source)
        => source.Select(value => Observable.Return(value, ReEvaluationScheduler)).Concat();

    /// <summary>The scheduler <see cref="OffTheGate{T}"/> hops through — a pool work item per notification.</summary>
    internal static System.Reactive.Concurrency.IScheduler ReEvaluationScheduler => System.Reactive.Concurrency.Scheduler.Default;

    /// <summary>
    /// The scopes whose access inputs can change a Read decision about <paramref name="node"/>: every
    /// ancestor-or-self of its path and of its <see cref="MeshNode.MainNode"/>, the root, and the
    /// <c>Admin</c> partition (where the platform-admin predicate lives).
    /// </summary>
    internal static System.Collections.Immutable.ImmutableHashSet<string> ReadScopes(MeshNode node)
        => ReadScopes(node.Path, node.MainNode);

    /// <summary>
    /// <see cref="ReadScopes(MeshNode)"/> for a read known only by its path (and, when known, its
    /// <see cref="MeshNode.MainNode"/>) — the node-stream cache's read gate decides before it holds a node.
    /// </summary>
    internal static System.Collections.Immutable.ImmutableHashSet<string> ReadScopes(string? nodePath, string? mainNode = null)
    {
        var scopes = System.Collections.Immutable.ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        scopes.Add("");
        scopes.Add(PermissionEvaluator.AdminScope);
        foreach (var path in new[] { nodePath, mainNode })
        {
            var segments = (path ?? "").Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 1; i <= segments.Length; i++)
                scopes.Add(string.Join('/', segments.Take(i)));
        }
        return scopes.ToImmutable();
    }

    /// <summary>
    /// Whether a committed change can move a Read decision about a node whose scopes are
    /// <paramref name="scopes"/>: a grant (<c>{scope}/_Access/…</c>), a partition policy
    /// (<c>{scope}/_Policy</c>) or a sync config (<c>{scope}/_GitSync</c> — a one-way sync is what
    /// admits a platform admin to a system-owned Space) ON one of those scopes, matched by namespace
    /// and id so a deletion that carries no node type still counts; any group membership or role
    /// definition, which can widen or narrow a principal anywhere; and a deletion whose node type is
    /// unknown only when its PATH places it: the node or one of its scopes, or a group membership.
    /// </summary>
    internal static bool AffectsRead(MeshChangeEvent change, System.Collections.Immutable.ImmutableHashSet<string> scopes)
        => AffectsRead(change, scopes.Contains);

    /// <summary>
    /// <see cref="AffectsRead(MeshChangeEvent, System.Collections.Immutable.ImmutableHashSet{string})"/>
    /// for a decision whose scopes are a PREDICATE rather than a set. An open secured query decides
    /// many rows, under a whole subtree: a grant on any scope above or below its anchors can move one of
    /// them (MeshWeaver#7365).
    /// </summary>
    /// <param name="change">The committed change.</param>
    /// <param name="isScope">Whether a scope path (no leading or trailing slash; <c>""</c> is the root) is one the decision reads.</param>
    internal static bool AffectsRead(MeshChangeEvent change, Func<string, bool> isScope)
    {
        if (string.Equals(change.NodeType, SecurityQueries.GroupMembershipNodeType, StringComparison.Ordinal)
            || string.Equals(change.NodeType, SecurityQueries.RoleNodeType, StringComparison.Ordinal))
            return true;
        var ns = (change.Namespace ?? "").Trim('/');
        const string accessSegment = "_Access";
        if (string.Equals(change.NodeType, AccessAssignmentNodeType, StringComparison.Ordinal)
            || string.Equals(ns, accessSegment, StringComparison.OrdinalIgnoreCase)
            || ns.EndsWith("/" + accessSegment, StringComparison.OrdinalIgnoreCase))
        {
            var scope = string.Equals(ns, accessSegment, StringComparison.OrdinalIgnoreCase)
                ? ""
                : ns.EndsWith("/" + accessSegment, StringComparison.OrdinalIgnoreCase)
                    ? ns[..^(accessSegment.Length + 1)]
                    : ns;
            return isScope(scope);
        }
        if (string.Equals(change.NodeType, PartitionAccessPolicyNodeType, StringComparison.Ordinal)
            || string.Equals(change.Id, PartitionPolicyId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(change.Id, AccessAssignmentGuard.SyncConfigId, StringComparison.OrdinalIgnoreCase))
            return isScope(ns);
        // A deletion that carries NO node type (the delete pipeline's DeleteAndPublish publishes the
        // path alone — for EVERY deletion) is scoped by its PATH, never taken wholesale: a signal
        // withdraws the verdict until its re-check answers, so a mesh-wide match would blink every
        // open page on every delete. It counts when it removed the node or one of its ancestors, or
        // a group membership (a GroupMembership lives under its group as `{member}_Membership`).
        // A typeless ROLE deletion cannot be placed by path (a Role may live anywhere); the viewer's
        // live folds — node, MainNode, Admin — carry what a role change does to this decision.
        if (change.Kind != MeshChangeKind.Deleted || !string.IsNullOrEmpty(change.NodeType))
            return false;
        return isScope((change.Path ?? "").Trim('/'))
               || (change.Id ?? "").EndsWith(MembershipIdSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private const string AccessAssignmentNodeType = "AccessAssignment";
    private const string PartitionAccessPolicyNodeType = "PartitionAccessPolicy";
    private const string PartitionPolicyId = "_Policy";
    private const string MembershipIdSuffix = "_Membership";

    /// <summary>A verdict stream with all three terminals represented: a fault or an empty completion is undetermined.</summary>
    private static IObservable<PermissionCheckOutcome> Classified(IObservable<bool> verdicts, string path, string userId, ILogger? logger)
        => verdicts
            .Select(PermissionCheckOutcome.FromVerdict)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "The Read check of {Path} for {User} could not reach a verdict — undetermined, refused", path, userId);
                return Observable.Return(PermissionCheckOutcome.Undetermined($"the Read check on '{path}' failed ({ex.GetType().Name})"));
            })
            .Select(outcome => (PermissionCheckOutcome?)outcome)
            .DefaultIfEmpty()
            .Select(outcome => outcome ?? PermissionCheckOutcome.Undetermined($"the Read check on '{path}' completed without a verdict"));

    private static ILogger? Logger(IMessageHub hub)
        => hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(DeclaredPointRead));

    /// <summary>
    /// What <paramref name="declaration"/> admits on a node whose content is <paramref name="content"/>,
    /// at <paramref name="now"/>: the subject and the instant the admission ends; null when it admits
    /// nobody (no subject, revoked, no expiry where one is declared, or already expired). An expiry
    /// that carries no offset is read as UTC, never in the host's zone. Pure.
    /// </summary>
    /// <param name="declaration">The type's declaration.</param>
    /// <param name="content">The node's content as JSON.</param>
    /// <param name="now">The instant to judge the expiry at.</param>
    public static PointReadAdmission? Admission(PointReadDeclaration declaration, JsonElement? content, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        if (content is not { ValueKind: JsonValueKind.Object } body || string.IsNullOrWhiteSpace(declaration.SubjectProperty))
            return null;
        if (!string.IsNullOrWhiteSpace(declaration.RevokedProperty)
            && body.TryGetProperty(declaration.RevokedProperty!, out var revoked)
            && revoked.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            return null;
        DateTimeOffset? until = null;
        if (!string.IsNullOrWhiteSpace(declaration.ExpiresProperty))
        {
            if (!(body.TryGetProperty(declaration.ExpiresProperty!, out var expires)
                  && expires.ValueKind == JsonValueKind.String
                  // An expiry written without an offset is a UTC instant (every stored instant is
                  // UTC). DateTimeStyles.None would read it in the HOST's zone, so the same node
                  // admitted on a UTC pod and was refused, already expired, on a host east of UTC
                  // in the hour after its midnight (MeshWeaver#9205).
                  && DateTimeOffset.TryParse(expires.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                      System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                  && now < at))
                return null;
            until = at;
        }
        return body.TryGetProperty(declaration.SubjectProperty, out var subject)
               && subject.ValueKind == JsonValueKind.String
               && subject.GetString()?.Trim() is { Length: > 0 } named
            ? new PointReadAdmission(named, until)
            : null;
    }

    /// <summary>
    /// Whether <paramref name="node"/> sits where <paramref name="declaration"/> honours a point read:
    /// a DIRECT child of the declared namespace. A declaration that names none admits nobody. Pure.
    /// </summary>
    /// <param name="declaration">The type's declaration.</param>
    /// <param name="node">The node being read.</param>
    public static bool InDeclaredNamespace(PointReadDeclaration declaration, MeshNode node)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(node);
        var declared = declaration.Namespace?.Trim().Trim('/');
        return !string.IsNullOrEmpty(declared)
               && string.Equals((node.Namespace ?? "").Trim().Trim('/'), declared, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The ONE shape of request a declared point read may admit at a node's own hub, or null for
    /// every other shape — an ALLOW-list, never a deny-list (the read's reference comes from the data
    /// layer, <see cref="ReadRequests.ReferenceOf"/>):
    /// <list type="bullet">
    ///   <item><description>a data read or subscription for the node
    ///     itself — a <see cref="MeshNodeReference"/> naming no path or exactly <paramref name="hubPath"/>
    ///     — answered as a read of the node (<see cref="PointReadRequest.Area"/> null);</description></item>
    ///   <item><description>a data read or subscription for a
    ///     LAYOUT AREA of the node — answered with that area's name (<c>""</c> for the default area),
    ///     which the declaration must list.</description></item>
    /// </list>
    /// A collection, an entity or pointer reference, a query, a stream of another path and every
    /// other message is NOT a point read: the hub's workspace holds more than the node (its
    /// satellites), so admitting such a request would serve rows the declaration never named. Pure.
    /// </summary>
    /// <param name="message">The delivered message.</param>
    /// <param name="hubPath">The path of the hub it was delivered to.</param>
    public static PointReadRequest? RequestShape(object? message, string hubPath)
    {
        return ReadRequests.ReferenceOf(message) switch
        {
            MeshNodeReference node when string.IsNullOrEmpty(node.Path)
                                        || string.Equals(node.Path.Trim().Trim('/'), hubPath.Trim().Trim('/'), StringComparison.OrdinalIgnoreCase)
                => new PointReadRequest(Area: null),
            LayoutAreaReference layout => new PointReadRequest(Area: layout.Area ?? ""),
            _ => null,
        };
    }

    /// <summary>Whether <paramref name="declaration"/> lists <paramref name="area"/> among the areas a point read may render (<c>""</c> = the default area). Pure.</summary>
    /// <param name="declaration">The type's declaration.</param>
    /// <param name="area">The requested area.</param>
    public static bool DeclaresArea(PointReadDeclaration declaration, string area)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var requested = (area ?? "").Trim();
        return declaration.Areas.Any(a => string.Equals((a ?? "").Trim(), requested, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether the node's last write was made by the platform's System identity — the only issuer a declared point read admits. Pure.</summary>
    /// <param name="node">The node.</param>
    public static bool IsPlatformIssued(MeshNode node)
        => string.Equals(node.LastModifiedBy?.Trim(), WellKnownUsers.System, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="caller"/> may read THIS revision of a node through its type's declared
    /// point read — decided on the revision's own content (issuance, revocation, expiry, audience),
    /// then live for its expiry, its type's declaration and a group audience's memberships
    /// (MeshWeaver#4306, follow-up 1). A seam that forwards a node's revisions to a declaration-only
    /// caller asks this for EACH revision before forwarding it, so the revision that revokes or
    /// narrows the read is never delivered; it combines it with <see cref="Admits"/>, which decides
    /// from the owner's current state. Fails closed exactly as <see cref="Admits"/> does. Cold.
    /// </summary>
    /// <param name="hub">The hub asking.</param>
    /// <param name="revision">The revision about to be served.</param>
    /// <param name="caller">The caller's context; null or virtual is the anonymous caller.</param>
    /// <param name="area">Null for a read of the node itself; otherwise the layout area to render (<c>""</c> = the default area).</param>
    public static IObservable<bool> AdmitsRevision(IMessageHub hub, MeshNode? revision, AccessContext? caller, string? area = null)
        => AdmitsRevisionCore(hub, revision, caller, area, undecidedIsError: false);

    /// <summary>
    /// <see cref="AdmitsRevision"/> for a seam that FOLLOWS an admitted read: a lookup that faults, or
    /// an ownership re-check that stalls, is an ERROR on the verdict — never <c>false</c> — so the
    /// follow ends the read as NO VERDICT instead of as a denial (MeshWeaver#7825, review of #7832).
    /// See <see cref="AdmitsOrUndecided"/>. Cold.
    /// </summary>
    /// <param name="hub">The hub asking.</param>
    /// <param name="revision">The revision about to be served.</param>
    /// <param name="caller">The caller's context; null or virtual is the anonymous caller.</param>
    /// <param name="area">As for <see cref="AdmitsRevision"/>.</param>
    public static IObservable<bool> AdmitsRevisionOrUndecided(IMessageHub hub, MeshNode? revision, AccessContext? caller, string? area = null)
        => AdmitsRevisionCore(hub, revision, caller, area, undecidedIsError: true);

    private static IObservable<bool> AdmitsRevisionCore(
        IMessageHub hub, MeshNode? revision, AccessContext? caller, string? area, bool undecidedIsError)
    {
        ArgumentNullException.ThrowIfNull(hub);
        return Observable.Defer(() =>
        {
            var userId = SubjectOf(caller);
            if (revision is null || string.IsNullOrEmpty(revision.Path) || RefusedOutright(hub, userId, caller))
                return Observable.Return(false);
            return UnlessLocked(hub, userId,
                    Decide(hub, hub.ServiceProvider.GetService<AccessService>(), revision, userId, caller, hub.JsonSerializerOptions, area, undecidedIsError))
                .DistinctUntilChanged()
                .Catch((Exception ex) =>
                {
                    hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(DeclaredPointRead))
                        .LogWarning(ex, "The declared point read of revision {Version} of {Path} for {User} could not be decided — refused",
                            revision.Version, revision.Path, userId);
                    return undecidedIsError ? Observable.Throw<bool>(ex) : Observable.Return(false);
                });
        });
    }

    /// <summary>
    /// The callers a declaration never admits, whatever the node says: an API token (admitted by the
    /// permission fold or not at all), a System identity in a caller's place, and a logged-out caller
    /// on an instance that denies anonymous access. The same refusals <see cref="Admits"/> makes.
    /// </summary>
    private static bool RefusedOutright(IMessageHub hub, string userId, AccessContext? caller)
        => caller?.IsApiToken == true
           || string.Equals(userId, WellKnownUsers.System, StringComparison.OrdinalIgnoreCase)
           || AnonymousAccess.Refuses(hub.ServiceProvider, userId, caller);

    /// <summary>The verdict for ONE revision of the node: issuance, declaration, namespace, content, then the audience and the expiry, live.</summary>
    private static IObservable<bool> Decide(
        IMessageHub hub, AccessService? access, MeshNode? node, string userId, AccessContext? caller, JsonSerializerOptions options,
        string? area, bool undecidedIsError)
    {
        if (node is null || !IsPlatformIssued(node) || string.IsNullOrEmpty(node.NodeType))
            return Observable.Return(false);
        return DeclarationOf(hub, access, node.NodeType!, undecidedIsError)
            .Select(declaration =>
                declaration is not null
                && InDeclaredNamespace(declaration, node)
                && (area is null || DeclaresArea(declaration, area))
                && Admission(declaration, ContentOf(node, options), DateTimeOffset.UtcNow) is { } admission
                    ? SubjectAdmits(hub, admission.Subject, userId, caller)
                        .CombineLatest(Open(admission.Until), (subject, open) => subject && open)
                    : Observable.Return(false))
            .Switch();
    }

    /// <summary><c>true</c> until <paramref name="until"/>, then <c>false</c>; always <c>true</c> when nothing ends it.</summary>
    private static IObservable<bool> Open(DateTimeOffset? until)
        => until is { } at
            ? Observable.Timer(at).Select(_ => false).StartWithInline(true)
            : Observable.Return(true);

    /// <summary>
    /// Whether <paramref name="subject"/> names <paramref name="userId"/>: <see cref="WellKnownUsers.Anonymous"/>
    /// names every caller, <see cref="WellKnownUsers.Public"/> every signed-in one, a user id that user,
    /// and any other value a group — matched through the same transitive membership expansion the
    /// permission fold uses. Live for a group.
    /// </summary>
    private static IObservable<bool> SubjectAdmits(IMessageHub hub, string subject, string userId, AccessContext? caller)
    {
        if (string.Equals(subject, WellKnownUsers.Anonymous, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(true);
        var signedIn = WellKnownUsers.IsAuthenticated(userId) && caller?.IsVirtual != true;
        if (string.Equals(subject, WellKnownUsers.Public, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(signedIn);
        if (!signedIn)
            return Observable.Return(false);
        if (string.Equals(subject, userId, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(true);
        return PermissionEvaluator.ObserveUserGroups(hub, userId)
            .Select(groups => groups.Contains(subject))
            .DistinctUntilChanged();
    }

    /// <summary>
    /// The declaration of <paramref name="nodeType"/>, read only from a type the platform OWNS: the
    /// host-declared configuration node, or a stored type node in a system-owned partition (one-way
    /// <c>_GitSync</c>), followed live. A host-declared type is authoritative — a stored node at the
    /// same path cannot replace its declaration. Null for any other type, and when no declaration
    /// is present.
    /// </summary>
    private static IObservable<PointReadDeclaration?> DeclarationOf(IMessageHub hub, AccessService? access, string nodeType, bool undecidedIsError)
    {
        var options = hub.JsonSerializerOptions;
        if (hub.ServiceProvider.FindServedStaticNode(nodeType) is { } declared)
            return Observable.Return(Parse(declared, options));
        var partition = nodeType.Split('/', 2)[0];
        if (partition.Length == 0)
            return Observable.Return<PointReadDeclaration?>(null);
        return SystemOwned(hub, access, partition, undecidedIsError)
            .Select(owned => owned
                // The type node from its OWNER first, like the instance: a warm mirror must not keep
                // admitting by a declaration the owner has already withdrawn or narrowed.
                ? OwnerCurrent(hub, access, nodeType, undecidedIsError).Select(type => type is null ? null : Parse(type, options))
                : Observable.Return<PointReadDeclaration?>(null))
            .Switch()
            .DistinctUntilChanged();
    }

    /// <summary>
    /// Whether <paramref name="partition"/> is system-owned (a one-way <c>_GitSync</c> naming a
    /// repository) — LIVE, from the sync config's OWNER (MeshWeaver#7298, F5).
    ///
    /// <para>🚨 <b>The owner, never the store.</b> Ownership used to be read from STORAGE and re-read on
    /// the invalidation feed (review of #7016). But the owner of the sync config acknowledges a write
    /// before it persists it (it samples its saves), and the feed announces the change only once the
    /// row lands — so in that window an ownership change the owner had ALREADY acknowledged (turned
    /// two-way, emptied) still admitted a fresh point read from the stale row, and an open admission
    /// stayed open. Now the store is only the EXISTENCE probe (a point read of an absent node opens no
    /// live read; a stale negative refuses — the closed direction), and the content is the owner's
    /// current revision, then followed live (<see cref="OwnerCurrent"/>): the very next revision that
    /// ends the ownership withdraws the declaration, persisted or not.</para>
    ///
    /// <para>The existence probe is re-taken on every commit to the config and on every declared feed
    /// gap (<see cref="OwnershipChanged"/>), so a config created or deleted is picked up; a config the
    /// owner no longer has answers not-owned.</para>
    /// </summary>
    private static IObservable<bool> SystemOwned(IMessageHub hub, AccessService? access, string partition, bool undecidedIsError)
    {
        var options = hub.JsonSerializerOptions;
        var syncPath = AccessAssignmentGuard.SyncConfigPath(partition);
        var budget = (hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
            .PermissionEstablishmentBudget;
        var logger = Logger(hub);
        return FollowOwnership(
            OwnershipChanged(hub, partition),
            () => hub.ReadStoredNode(syncPath)
                .Take(1)
                .DefaultIfEmpty(null)
                .Select(stored => stored is null
                    ? Observable.Return(false)
                    : OwnerCurrent(hub, access, syncPath, undecidedIsError).Select(sync => AccessAssignmentGuard.IsSystemOwned(sync, options)))
                .Switch(),
            budget,
            Scheduler.Default,
            () => logger?.LogWarning(
                "The ownership of {Partition} could not be re-read within the permission-establishment budget ({Budget}) — not system-owned, its declarations refused",
                partition, budget),
            stalledIsUndecided: undecidedIsError);
    }

    /// <summary>
    /// The live ownership decision of <see cref="SystemOwned"/>, composed over its two inputs: the
    /// signals that can change it (<paramref name="changed"/>) and ONE re-read of it
    /// (<paramref name="read"/>), taken first and again on every signal (MeshWeaver#7367).
    ///
    /// <para>🚨 <b>Signals first.</b> The signals are attached BEFORE the first read is taken
    /// (<see cref="AttachedThenSeeded{T}"/>), so a commit that lands after that read captured its value
    /// is announced to this subscription and re-read — never missed in a setup window.</para>
    ///
    /// <para>🚨 <b>Every re-read is bounded</b> by the permission-establishment budget until its FIRST
    /// answer; past it the partition is NOT owned. Without a bound, a re-read that stalled after a
    /// withdrawal kept the previous decision in force for as long as it stalled. The budget bounds the
    /// whole CONTINUOUS unanswered period, not each re-read (the <see cref="BoundPendingPeriods"/>
    /// shape): a signal that replaces a re-read still in flight continues the SAME period and never
    /// restarts its deadline, so signals arriving faster than the budget cannot hold a stalled
    /// re-check — and with it the previous decision — open indefinitely. Only an answer ends the period. The trade-off is
    /// decided for fail-closed: a <c>false</c> ends an admitted subscription
    /// (<c>RevisionAdmission.AdmitEachRevision</c> treats it as terminal), and every sync writes
    /// <c>_GitSync</c>, so an ownership re-read that cannot answer within the budget ends the open
    /// declared reads of that partition's types. That is the same classification every other
    /// permission check makes of a timeout (undetermined — refused), and the reader re-subscribes
    /// to a fresh decision; the alternative — keeping a decision nobody can re-establish — is the
    /// hole. A re-read in flight withdraws nothing, so a sync that rewrites the config without
    /// changing its ownership does not blink an open read.</para>
    /// </summary>
    /// <param name="changed">Fires whenever the ownership may have changed.</param>
    /// <param name="read">One re-read of the ownership: its first value decides, later values follow it live.</param>
    /// <param name="budget">How long one re-read may take to answer.</param>
    /// <param name="scheduler">Where the budget runs.</param>
    /// <param name="onStalled">Called when a re-read did not answer within the budget.</param>
    /// <param name="stalledIsUndecided">When true, a re-read past the budget is an ERROR on the
    /// decision (a <see cref="TimeoutException"/>) rather than <c>false</c>, so a seam that follows an
    /// admitted read ends it as NO VERDICT instead of as a denial (MeshWeaver#7825, review of #7832).</param>
    internal static IObservable<bool> FollowOwnership(
        IObservable<Unit> changed, Func<IObservable<bool>> read, TimeSpan budget, IScheduler scheduler, Action? onStalled = null,
        bool stalledIsUndecided = false)
        => AttachedThenSeeded(changed, Unit.Default)
            // Each re-read is pending (null) until it answers; a replacement re-read starts pending too.
            .Select(_ => Observable.Defer(read).Select(owned => (bool?)owned).StartWithInline((bool?)null))
            .Switch()
            // One unanswered period: consecutive pending markers collapse, so its deadline starts once.
            .DistinctUntilChanged()
            .Select(owned => owned is { } answered
                ? Observable.Return(answered)
                : Observable.Timer(budget, scheduler).SelectMany(_ =>
                {
                    onStalled?.Invoke();
                    return stalledIsUndecided
                        ? Observable.Throw<bool>(new TimeoutException(
                            $"the ownership re-check did not answer within {budget}"))
                        : Observable.Return(false);
                }))
            .Switch()
            .DistinctUntilChanged();

    /// <summary>
    /// <paramref name="signals"/> with <paramref name="seed"/> emitted once they are ATTACHED — the
    /// shape every live decision here starts from (MeshWeaver#7367). <c>StartWith</c> emits its seed
    /// before it subscribes its source, so the first evaluation it seeds runs before the
    /// invalidation feed's handler is attached, and a commit landing in between is announced to
    /// nobody. Here the signals are subscribed first (in order, on the subscribing thread), then
    /// the seed is emitted; the output is serialized.
    /// </summary>
    /// <typeparam name="T">The signal type.</typeparam>
    /// <param name="signals">What re-triggers the decision.</param>
    /// <param name="seed">What triggers the first decision.</param>
    internal static IObservable<T> AttachedThenSeeded<T>(IObservable<T> signals, T seed)
        => Observable.Merge(ImmediateScheduler.Instance, signals, Observable.Return(seed, ImmediateScheduler.Instance));

    /// <summary>
    /// Fires on every commit that can change whether <paramref name="partition"/> is system-owned —
    /// its <c>_GitSync</c> config written or deleted — and on every declared feed gap (a commit
    /// made in that window was never announced). Never fires on a host without an invalidation feed.
    /// </summary>
    private static IObservable<Unit> OwnershipChanged(IMessageHub hub, string partition)
    {
        if (hub.ServiceProvider.GetService<IMeshInvalidationFeed>() is not { } feed)
            return Observable.Never<Unit>();
        var syncPath = AccessAssignmentGuard.SyncConfigPath(partition).Trim('/');
        // The feed's handler is forwarded as-is and the filter runs as an Rx operator, so a fault in
        // it reaches the verdict's OnError (refused) rather than the feed's delivery callback.
        var commits = Observable.Create<MeshChangeEvent>(observer => feed.Subscribe(observer.OnNext))
            .Where(change => string.Equals((change.Path ?? "").Trim('/'), syncPath, StringComparison.OrdinalIgnoreCase)
                             || (string.Equals(change.Id, AccessAssignmentGuard.SyncConfigId, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals((change.Namespace ?? "").Trim('/'), partition, StringComparison.OrdinalIgnoreCase)))
            .Select(_ => Unit.Default);
        return commits.MergeInline(feed.Gaps.Select(_ => Unit.Default));
    }

    /// <summary>
    /// The node at <paramref name="path"/> as its OWNER holds it now, then live. The first revision is
    /// the owner's own answer (a point read of its node, as System), so a write the owner has
    /// acknowledged — a revocation above all — decides the very next read; the process-wide node
    /// stream mirror can trail that acknowledgement, so it only FOLLOWS afterwards, and any mirror
    /// revision older than the owner's is ignored.
    ///
    /// <para>🚨 <b>The hub's OWN path is read locally</b> (MeshWeaver#7298, F8). When
    /// <paramref name="hub"/> IS the owner, the owner's current state is its own-node stream — no
    /// round-trip. The round-trip was not merely redundant there: a gated, declaration-only read the
    /// hub sent to ITSELF under a caller's context (<c>hub.GetMeshNode(hub.Address.Path)</c>) is
    /// decided at this hub's delivery gate, and the System probe this method posted carried the SAME
    /// sender, so the gate's per-sender ordering (<c>SenderOrderedRelease</c>) queued the probe behind
    /// the very read whose verdict waited for it — the read timed out and failed closed. Remote paths
    /// keep the owner round-trip.</para>
    /// </summary>
    private static IObservable<MeshNode?> OwnerCurrent(IMessageHub hub, AccessService? access, string path, bool undecidedIsError = false)
    {
        if (IsOwnPath(hub, path))
            return SystemRead(hub, access, path);
        var ownerRead = OwnerReadOf(
            access is null
                ? hub.GetMeshNodeOutcome(path)
                : access.RunAsSystem(() => hub.GetMeshNodeOutcome(path)),
            path, undecidedIsError);
        return ownerRead
            .Take(1)
            .SelectMany(current => current is null
                ? Observable.Return<MeshNode?>(null)
                : SystemRead(hub, access, path)
                    .Where(mirror => mirror is null || mirror.Version >= current.Version)
                    .StartWithInline(current));
    }

    /// <summary>
    /// The owner's answer as a node: present → the node; absent or being deleted → <c>null</c> (a
    /// refusal downstream). An UNAVAILABLE answer — the owner could not be read — is <c>null</c> too,
    /// except when <paramref name="undecidedIsError"/>: then it is an ERROR on the read, so a seam
    /// that follows an admitted read ends it as NO VERDICT, never as a decided denial
    /// (MeshWeaver#7825, review of #7832). <see cref="MeshNodeStreamExtensions.GetMeshNode"/> folds
    /// the two into one <c>null</c>, which is why the outcome is read here.
    /// </summary>
    /// <param name="outcome">The owner's read outcome.</param>
    /// <param name="path">The path read, for the error.</param>
    /// <param name="undecidedIsError">Whether an unavailable answer is an error rather than <c>null</c>.</param>
    internal static IObservable<MeshNode?> OwnerReadOf(IObservable<NodeReadOutcome> outcome, string path, bool undecidedIsError)
        => outcome.SelectMany(o => undecidedIsError && o.Status == NodeReadStatus.Unavailable
            ? Observable.Throw<MeshNode?>(new InvalidOperationException(
                $"the owner of '{path}' could not be read ({o.Failure?.GetType().Name ?? "no answer"})", o.Failure))
            : Observable.Return(o.Node));

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="hub"/>'s own node — decided exactly as
    /// <c>IWorkspace.GetMeshNodeStream(path)</c> decides it, so "own" here is precisely the case the node
    /// stream serves from the hub's local own-node reducer.
    /// </summary>
    private static bool IsOwnPath(IMessageHub hub, string path)
        => string.Equals(path, hub.Address.Path, StringComparison.Ordinal)
           || string.Equals(path, hub.Address.ToString(), StringComparison.Ordinal);

    /// <summary>The node at <paramref name="path"/> from the node-stream mirror, live, read as System — the node-stream read gate passes System straight through, so this never re-enters it.</summary>
    private static IObservable<MeshNode?> SystemRead(IMessageHub hub, AccessService? access, string path)
        => access is null
            ? hub.GetMeshNodeStream(path).Select(n => (MeshNode?)n)
            : access.RunAsSystem(() => hub.GetMeshNodeStream(path).Select(n => (MeshNode?)n));

    private static PointReadDeclaration? Parse(MeshNode typeNode, JsonSerializerOptions options)
        => ContentOf(typeNode, options) is { ValueKind: JsonValueKind.Object } content
           && content.TryGetProperty(DeclarationProperty, out var declaration)
           && declaration.ValueKind == JsonValueKind.Object
            ? declaration.Deserialize<PointReadDeclaration>(options)
            : null;

    private static JsonElement? ContentOf(MeshNode node, JsonSerializerOptions options)
    {
        try
        {
            return node.Content switch
            {
                null => null,
                JsonElement element => element,
                var typed => JsonSerializer.SerializeToElement(typed, typed.GetType(), options),
            };
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static string SubjectOf(AccessContext? caller)
        => caller is null || caller.IsVirtual || string.IsNullOrEmpty(caller.ObjectId)
            ? WellKnownUsers.Anonymous
            : caller.ObjectId;
}

/// <summary>A request a declared point read may admit: a read of the node itself (<paramref name="Area"/> null) or of one of its layout areas.</summary>
/// <param name="Area">Null for the node itself; the layout area's name otherwise (<c>""</c> = the default area).</param>
public sealed record PointReadRequest(string? Area);

/// <summary>What a declared point read admits on one node revision: the subject, and the instant the admission ends (null when nothing ends it).</summary>
/// <param name="Subject">The admitted grant subject.</param>
/// <param name="Until">The instant the admission ends, or null.</param>
public sealed record PointReadAdmission(string Subject, DateTimeOffset? Until);
