using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Security;

/// <summary>
/// Node validator that enforces Row-Level Security based on permissions.
/// Checks if the current user has the required permission for the operation.
/// </summary>
public class RlsNodeValidator : INodeValidator, IOwnerEnforcedNodeValidator, ISystemReadTransparentNodeValidator
{
    private readonly IMessageHub _hub;
    private readonly ILogger<RlsNodeValidator> _logger;
    private readonly NodeTypeAccessRuleSet _accessRules;
    private readonly TimeSpan _establishmentBudget;

    /// <summary>
    /// Initializes a new instance of the row-level-security node validator.
    /// </summary>
    /// <param name="hub">The message hub used for permission checks.</param>
    /// <param name="logger">The logger used to record access grants and denials.</param>
    /// <param name="accessRules">
    /// The mesh's per-node-type access rules. 🚨 The INDEX, not the raw enumerable — this validator
    /// used to build its own dictionary while the delete handler's pre-flight consulted NO rule at
    /// all, which is how a satellite's Delete came to be governed by two disagreeing answers
    /// (#2913). Sharing the index is what makes them one.
    /// </param>
    public RlsNodeValidator(
        IMessageHub hub,
        ILogger<RlsNodeValidator> logger,
        NodeTypeAccessRuleSet accessRules)
    {
        _hub = hub;
        _logger = logger;
        _accessRules = accessRules;
        // 🚨 DERIVED from the enclosing mesh-operation budget, never configured on its own — issue
        // #1198. This bound only earns its keep by firing BEFORE the operation that encloses it,
        // and the previous shape (its own options class, its own 30 s default) made that ordering
        // an accident of two numbers happening to be unequal. They were equal, so this bound could
        // never win and every starved delete reported its caller's impatience instead of the read
        // that starved. MeshOperationOptions.PermissionEstablishmentBudget is the deepest rung of
        // a ladder that contracts by construction — see that type.
        _establishmentBudget =
            (hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
            .PermissionEstablishmentBudget;
        // Resolved while the hub is alive; the budget fires later (Doc/Architecture/TimeoutIsError).
        _reportTimeout = hub.ServiceProvider.TimeoutTerminalReporter();
    }

    private readonly Action<TimeoutTerminal> _reportTimeout;

    /// <summary>
    /// This validator handles Read, Create, Update, and Delete operations.
    /// Read validation is enforced via MeshCatalog.ValidateReadAsync for node reads.
    /// Update is validated on the canonical <c>stream.Update</c> patch path: the
    /// per-node hub runs the registered <see cref="INodeValidator"/>s (this one
    /// included) before applying the RFC 7396 merge patch, in addition to the
    /// inbound <c>[RequiresPermission(Permission.Update)]</c> gate on
    /// <c>PatchDataRequest</c>.
    /// </summary>
    public IReadOnlyCollection<NodeOperation> SupportedOperations =>
        [NodeOperation.Read, NodeOperation.Create, NodeOperation.Update, NodeOperation.Delete];

    /// <summary>
    /// Validates an operation against row-level security, granting system and own-scope
    /// writes outright and otherwise checking the hub rule, the custom per-type access
    /// rule, and the effective permissions for the required permission.
    /// </summary>
    /// <param name="context">The validation context describing the node and operation.</param>
    /// <returns>An observable that emits the validation result for the operation.</returns>
    public IObservable<NodeValidationResult> Validate(NodeValidationContext context)
    {
        // System bypass + own-scope shortcuts — pure sync, no observable needed.
        var userId = GetUserId(context);
        if (userId == WellKnownUsers.System)
            return Observable.Return(NodeValidationResult.Valid());

        // 🛡️ An API token's principal is bound to its writer (ApiTokenPrincipalBinding) — ahead of the
        // own-scope shortcut, which would otherwise let a person write any token into their own partition.
        if (context.Operation is NodeOperation.Create or NodeOperation.Update
            && ApiTokenPrincipalBinding.Refusal(context.ExistingNode, context.Node, userId,
                context.AccessContext?.Locale, _hub.JsonSerializerOptions) is { } principalRefusal)
            return Observable.Return(NodeValidationResult.Unauthorized(principalRefusal));
        // 🛡️ The API-token SCOPE cap (ApiTokenScope) — ahead of every shortcut below. The own-scope
        // shortcut grants a user everything in their own partition without asking the fold, so a
        // cap applied only inside the fold would let a token scoped to, say, the device relay
        // still read and write its owner's whole home. Refused BY NAME: the message lists the
        // scopes the token carries, so a token carrying only a value no site claims is told so
        // rather than silently treated as unscoped.
        if (ScopeRefusal(context) is { } scopeRefusal)
        {
            _logger.LogDebug("RLS: {Operation} on {Path} refused by the API-token scope cap — {Refusal}",
                context.Operation, context.Node.Path, scopeRefusal);
            return Observable.Return(NodeValidationResult.Unauthorized(scopeRefusal));
        }

        // 🚨 The instance-level anonymous switch (Access:DenyAnonymous — AnonymousAccess). The
        // permission fold already refuses the anonymous subject, but the chain below consults a
        // hub rule and a per-type INodeTypeAccessRule FIRST, and either may answer without ever
        // reaching the fold. Refusing here keeps "no anonymous access" true for every node
        // operation, whatever a type's own rule says. A NAMED anonymous caller, or any caller whose
        // context is VIRTUAL (a logged-out visitor, whatever id it carries — and a request's audit
        // id such as CreatedBy cannot override that). A null principal on a non-virtual context is
        // an unresolved internal one, left exactly as it was.
        var loggedOut = context.AccessContext?.IsVirtual == true
                        || (userId is not null && AnonymousAccess.IsAnonymousSubject(userId));
        if (loggedOut && AnonymousAccess.IsDenied(_hub.ServiceProvider))
        {
            _logger.LogDebug(
                "RLS: {Operation} on {Path} refused — this instance denies anonymous access (Access:DenyAnonymous)",
                context.Operation, context.Node.Path);
            return Observable.Return(NodeValidationResult.Unauthorized(LocalizationCatalog.Get(
                "access.anonymousDenied.signInRequired", context.AccessContext?.Locale,
                context.Node.Path)));
        }

        // 🔒 A LOCKED account (AccountLock) holds nothing — ahead of the own-scope shortcut, which grants a
        // person their own home without asking the fold, and of the per-type rules, which may grant
        // where the fold would not. The fold refuses a locked subject too; this is the seam that
        // answers before it. An unreadable lock register is not a decision: fail closed, named — and so is
        // one that does not answer within the establishment budget, or completes without a verdict.
        if (AccountLocks.IsLockable(userId))
        {
            var path = context.Node.Path ?? string.Empty;
            return GateOnLock(
                    AccountLocks.ObserveLocked(_hub, userId).TakeDecisionOutsideGate(),
                    _establishmentBudget,
                    System.Reactive.Concurrency.DefaultScheduler.Instance,
                    () => NodeValidationResult.Unauthorized(
                        LocalizationCatalog.Get("auth.accountLocked", context.AccessContext?.Locale)),
                    () => ValidateUnlocked(context, userId),
                    cause =>
                    {
                        if (cause is TimeoutException)
                            _reportTimeout(new TimeoutTerminal(TimeoutTerminalKinds.PermissionEstablishment, path,
                                $"the account-lock verdict for '{userId}' on '{path}' reached no verdict within "
                                + $"{_establishmentBudget.TotalSeconds:0.#}s"));
                        return Unestablished(context, userId, path, cause);
                    })
                .Catch((Exception ex) => Unestablished(context, userId, path, ex));
        }
        return ValidateUnlocked(context, userId);
    }

    /// <summary>
    /// The account-lock leg of <see cref="Validate"/>, with the same three terminals as
    /// <see cref="ValidateThroughChain"/>: the lock verdict is bounded by <paramref name="budget"/>
    /// (silence is a <see cref="TimeoutException"/>), a fault is a fault, and a verdict stream that
    /// COMPLETES without a value is "no verdict" (a null cause) — each answered by
    /// <paramref name="unestablished"/>, never by the unlocked chain. Fail closed: only an explicit
    /// "not locked" reaches <paramref name="unlocked"/>. Only the LOCK read is bounded here; the
    /// unlocked chain keeps its own terminal.
    /// </summary>
    /// <param name="lockVerdict">One lock verdict (already taken outside the gate).</param>
    /// <param name="budget">The permission-establishment budget.</param>
    /// <param name="scheduler">The scheduler the budget runs on.</param>
    /// <param name="locked">The refusal for a locked subject.</param>
    /// <param name="unlocked">The rest of the validation, for a subject that is not locked.</param>
    /// <param name="unestablished">The answer when no verdict was reached; the cause is null when the
    /// verdict stream completed empty.</param>
    internal static IObservable<NodeValidationResult> GateOnLock(
        IObservable<bool> lockVerdict,
        TimeSpan budget,
        System.Reactive.Concurrency.IScheduler scheduler,
        Func<NodeValidationResult> locked,
        Func<IObservable<NodeValidationResult>> unlocked,
        Func<Exception?, IObservable<NodeValidationResult>> unestablished)
        => lockVerdict
            .Take(1)
            .Timeout(budget, scheduler)
            .Select(verdict => (Verdict: (bool?)verdict, Cause: (Exception?)null))
            .DefaultIfEmpty((Verdict: null, Cause: null))
            .Catch((Exception ex) => Observable.Return((Verdict: (bool?)null, Cause: (Exception?)ex)))
            .SelectMany(outcome => outcome.Verdict switch
            {
                true => Observable.Return(locked()),
                false => unlocked(),
                null => unestablished(outcome.Cause),
            });

    /// <summary>The ownership shortcuts and the ordinary chain, for a subject that is not locked.</summary>
    private IObservable<NodeValidationResult> ValidateUnlocked(NodeValidationContext context, string? userId)
    {
        // 🚨 AUTHENTICATED, never "non-empty": a pseudo-identity owns nothing. The logged-out caller
        // arrives NAMED (WellKnownUsers.Anonymous), so the old `!IsNullOrEmpty(userId)` gate let an
        // anonymous caller create a root named `Anonymous` — matching `nodePath == userId` below —
        // past every access rule, and be granted Admin on it. (Found in review of the in-mesh
        // partition-owner create; pinned by AnAnonymousCaller_CannotClaimAPartitionNamedAfterThe-
        // PseudoIdentity.)
        if (WellKnownUsers.IsAuthenticated(userId))
        {
            // 🛡️ Only a STORED MainNode speaks for ownership (#7598, review of #7601). On a create the
            // node is the caller's proposal, so its MainNode is whatever the caller wrote: trusting it
            // let a person create anywhere — a service's token namespace in the Admin partition
            // included — by naming themselves. A create is decided by the path (ownScope below); an
            // update by the node it replaces; a read or delete by the stored node itself. Every
            // platform writer that sets MainNode to the user writes under `{userId}/…`, which the path
            // shortcut already covers.
            var trustedMainNode = context.Operation switch
            {
                NodeOperation.Create => null,
                NodeOperation.Update => context.ExistingNode?.MainNode,
                _ => context.Node.MainNode,
            };
            // …and only one that is the node or one of its ancestors (MainNodeTrust): a stored pointer
            // to the writer's home from a node elsewhere is not ownership of that node.
            var ownMainNode = !string.IsNullOrEmpty(trustedMainNode)
                && MainNodeTrust.IsAncestorOrSelf(trustedMainNode, context.Node.Path)
                && string.Equals(trustedMainNode, userId, StringComparison.OrdinalIgnoreCase);

            // Per-user own-scope shortcut: every user owns the partition
            // named after their userId. A node at `{userId}` or `{userId}/…`
            // is in their own partition, granted unconditionally without
            // walking the access-rule chain.
            var nodePath = context.Node.Path;
            var ownScope = !string.IsNullOrEmpty(nodePath)
                && (nodePath.Equals(userId, StringComparison.OrdinalIgnoreCase)
                    || nodePath.StartsWith(userId + "/", StringComparison.OrdinalIgnoreCase));

            if (ownMainNode || ownScope)
                return OwnScopeShortcut(context, userId);
        }

        return ValidateThroughChain(context, userId);
    }

    /// <summary>
    /// The own-scope shortcuts' verdict — <see cref="NodeValidationResult.Valid"/> without walking
    /// the access-rule chain, EXCEPT for a write to the CONTENT of a SYSTEM-OWNED partition (#5140).
    ///
    /// <para>The permission fold caps Create/Update/Delete out of every role on such content
    /// (<c>PermissionEvaluator.ObserveRepositoryOwnedContent</c>), and a shortcut that answers before
    /// the fold would be the one seam where that rule does not hold — a user whose own home carries
    /// a one-way <c>_GitSync</c> could still create and delete there while the patch path refused
    /// their updates. So for exactly that case the shortcut is not taken and the ordinary chain
    /// decides, which reaches the fold. Reads, satellites (any <c>_</c>-prefixed segment) and every
    /// partition without a one-way sync keep the shortcut, so the common case pays one point read
    /// on writes only.</para>
    /// </summary>
    private IObservable<NodeValidationResult> OwnScopeShortcut(NodeValidationContext context, string? userId)
    {
        var path = context.Node.Path;
        var segments = (path ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (context.Operation == NodeOperation.Read || !AccessAssignmentGuard.IsContentPath(path))
            return Observable.Return(NodeValidationResult.Valid());

        return NodeTypeAccessRuleGate
            .ReadSubjectNode(_hub, AccessAssignmentGuard.SyncConfigPath(segments[0]))
            .Take(1)
            .SelectMany(sync => AccessAssignmentGuard.IsSystemOwned(sync, _hub.JsonSerializerOptions)
                ? ValidateThroughChain(context, userId)
                : Observable.Return(NodeValidationResult.Valid()))
            // A probe that cannot answer reaches no decision — and an undecided write is not
            // admitted (the chain below fails closed the same way).
            .Catch((Exception ex) => Observable.Return(
                UnestablishedCheck(context, userId, path ?? string.Empty, ex)));
    }

    /// <summary>The ordinary decision: hub rule → per-type rule → partition-owner create → the
    /// permission fold.</summary>
    private IObservable<NodeValidationResult> ValidateThroughChain(NodeValidationContext context, string? userId)
    {
        var requiredPermission = context.Operation switch
        {
            NodeOperation.Read => Permission.Read,
            NodeOperation.Create => GetCreatePermission(context.Node),
            NodeOperation.Update => Permission.Update,
            // Ordinary content is deleted with Update OR Delete; a partition root or a governance
            // satellite keeps demanding Delete — the ONE rule, DeletePermission.RequiredFor.
            NodeOperation.Delete => DeletePermission.RequiredFor(context.Node.Path),
            _ => Permission.None
        };

        if (requiredPermission == Permission.None)
            return Observable.Return(NodeValidationResult.Valid());

        // Compose: hub-rule → custom-rule → permission check. Each step returns
        // an observable; chain via SelectMany. A null result from one step means
        // "fall through" — re-emit by wrapping with Observable.Return; otherwise
        // pass to the next step in the chain.
        //
        // Take(1) closes the final stream: CheckPermission rides
        // SecurityService.HasPermission, which is hot and never completes
        // (lives on the live AccessAssignment synced query). Without Take(1)
        // the .Concat() in RunCreationValidatorsObs would wait forever on the
        // first validator and the create handler would never post a response.
        //
        // 🚨 …and it is TakeDecisionOutsideGate, not a bare Take(1) — issue #899. This is the
        // single highest-leverage placement in the repo: every validated create / update /
        // delete funnels through here, and the CALLER chains the REAL WRITE onto this
        // verdict (RunCreationValidatorsObs → persist + WriteAndPublishCreated;
        // RunDeletionValidatorsObs → the delete + its publish). Both remaining branches
        // reach the permission fold — CheckCustomRule's INodeTypeAccessRule implementations
        // (SatelliteAccessRule, Space/User/PartitionNodeType) call hub.CheckPermission just
        // as CheckPermission does — and on a warm cache that fold emits synchronously during
        // Subscribe while holding its CombineLatest gate. Without the hop the write and its
        // (synchronous, by contract) change-feed fan-out run inside that lock, which is one
        // half of the two-hub lock-order inversion. Placing it here rather than inside
        // CheckPermission covers the custom-rule path too.
        var pathToCheck = PathToCheck(context);

        return CheckHubRule(context, userId)
            .SelectMany(hubResult => hubResult != null
                ? Observable.Return<NodeValidationResult?>(hubResult)
                : CheckCustomRule(context, userId))
            .SelectMany(customResult => customResult != null
                ? Observable.Return<NodeValidationResult?>(customResult)
                : CheckPartitionOwnerCreate(context, userId))
            .SelectMany(ownerResult => ownerResult != null
                ? Observable.Return(ownerResult)
                : CheckPermission(context, userId, requiredPermission, pathToCheck))
            .TakeDecisionOutsideGate()
            // A DENIED point read is re-decided through the type's declared point read INSIDE the
            // deadline below, so a stalled admission is bounded and classified like the check itself.
            .SelectMany(result => ReconsiderPointRead(context, userId, result))
            // 🚨 THE TERMINAL. Placed here rather than inside CheckPermission so it covers EVERY
            // branch: CheckCustomRule's INodeTypeAccessRule implementations reach the same
            // permission fold, and the denial path's ownerless-partition probe is a mesh read too.
            // See UnestablishedCheck for why this chain otherwise has no terminal at all (#1446).
            .Timeout(_establishmentBudget)
            .Catch((Exception ex) =>
            {
                if (ex is TimeoutException)
                    _reportTimeout(new TimeoutTerminal(TimeoutTerminalKinds.PermissionEstablishment, pathToCheck,
                        $"the permission check on '{pathToCheck}' for '{userId}' reached no verdict within "
                        + $"{_establishmentBudget.TotalSeconds:0.#}s"));
                return Unestablished(context, userId, pathToCheck, ex);
            })
            // 🚨 THE THIRD TERMINAL — and it is an ALLOW without this line (issue #2742). The chain
            // above ends on a value or a fault, but the fold behind it can also COMPLETE WITHOUT
            // EVER EMITTING: CombineLatest completes the moment any source completes having produced
            // no value, so one silent leg empties the whole fold. `Take(1)` then completes empty,
            // `Timeout` forwards that completion unchanged (it bounds silence BEFORE a terminal, not
            // an empty one), the `Catch` above never sees an error — and this validator emits NO
            // NodeValidationResult at all. RunCreationValidatorsObs's Concat simply skips a validator
            // that yields nothing, so "no verdict" became "nothing objected" and the write proceeded.
            // Measured on this tree before the fix: a user holding NO grant created a node under an
            // evaluator returning Observable.Empty<Permission>() — State = Active, CreatedBy = that
            // user. Same defect and same shape as the message gate's (HubPermissionExtensions
            // .CheckPermissionOutcome); both had two terminals represented where the fold has three.
            //
            // Answered as UNAVAILABLE, not a denial, for the reason UnestablishedCheck documents: no
            // verdict was reached, so the honest report is an availability failure. Fail-CLOSED — the
            // operation does not proceed. A chain that produced a value never reaches this line.
            //
            // 🚨 Built LAZILY, via nullable + DefaultIfEmpty() + a Select — never
            // `DefaultIfEmpty(UnestablishedCheck(…))`, whose argument is an ordinary C# expression
            // and is therefore evaluated on EVERY validation: UnestablishedCheck LOGS A WARNING, so
            // that shape would emit "the permission check could NOT be established" for every
            // healthy create / update / delete in the mesh — a log flood asserting the opposite of
            // what happened.
            .Select(result => (NodeValidationResult?)result)
            .DefaultIfEmpty()
            .Select(result => result
                ?? UnestablishedCheck(context, userId, pathToCheck, cause: null));
    }

    /// <summary>
    /// 🚨 <b>THIS HUB GOING AWAY IS NOT A VERDICT (#9863).</b> The answer when the check reached no
    /// decision: <see cref="UnestablishedCheck"/>, except for a DELETE whose fault is the teardown
    /// of the hub this validator is scoped to, which is re-raised.
    ///
    /// <para>The validator is scoped PER HUB. On a leaf whose activation a delete or a recycle
    /// disposed, the fold resolves from the dead scope and faults with the container's
    /// <see cref="ObjectDisposedException"/>. Folding that into <c>Unavailable</c> answered a delete
    /// pre-flight with "the permission check could not be established", which the pre-flight cannot
    /// tell from a starved read, so the retry of a torn recursive delete was refused instead of
    /// being re-asked on the fresh activation. Re-raised, the fault reaches the teardown arm every
    /// delete runner already has (<c>ValidateDeleteRequest</c>'s and the leaf leg's): it is answered
    /// <c>ShuttingDown</c>, <c>RideOutRecyclingLeaf</c> re-asks the next activation, and that
    /// activation's live scope decides. Only a delete is re-raised, because only the delete runners
    /// are known to classify it; every other operation keeps the fail-closed <c>Unavailable</c>.</para>
    /// </summary>
    private IObservable<NodeValidationResult> Unestablished(
        NodeValidationContext context, string? userId, string pathToCheck, Exception? cause)
        => cause is not null && context.Operation == NodeOperation.Delete && IsTeardownOfThisHub(cause)
            ? Observable.Throw<NodeValidationResult>(cause)
            : Observable.Return(UnestablishedCheck(context, userId, pathToCheck, cause));

    /// <summary>
    /// 🚨 A hub whose scope is gone cannot answer a permission question, and asking it anyway is
    /// FAIL-OPEN (#9863). The fold is read through the hub: its scope resolves the services
    /// (<c>PermissionEvaluator.GetEffectivePermissions</c> faulted with the container's
    /// <see cref="ObjectDisposedException"/> in CI), and its configuration names the evaluator. Once the
    /// hub is disposed, that configuration no longer carries the
    /// <see cref="EffectivePermissionsDelegate"/>, so the lookup falls back to
    /// <c>MessageHubPermissionExtensions.DefaultEvaluator</c>, which answers <c>Permission.All</c>.
    /// Measured on a disposed per-node hub: a delete and an update by a caller who holds no grant
    /// were both Valid. So the fold is never consulted on a hub whose scope is disposed. The
    /// teardown is raised as this hub's <see cref="HubDisposingException"/>, and
    /// <see cref="Unestablished"/> lets it reach a delete runner (which re-asks the fresh
    /// activation) or answers it as the fail-closed <c>Unavailable</c>.
    /// </summary>
    private HubDisposingException? TornDown(NodeValidationContext context)
        => _hub.IsServiceScopeDisposed()
            ? new HubDisposingException(_hub.Address,
                $"the {context.Operation} permission verdict for '{context.Node.Path}'")
            : null;

    /// <summary>
    /// Whether <paramref name="ex"/> exists only because the hub this validator is scoped to is
    /// being torn down: its own <see cref="HubDisposingException"/>, or a disposed-container fault
    /// that the hub's own scope probe confirms. Another scope's disposal is a real fault.
    /// </summary>
    private bool IsTeardownOfThisHub(Exception ex)
        => FaultClassifier.Classify(ex, new TeardownContext(_hub.IsServiceScopeDisposed, _hub.Address)).IsTeardown;

    /// <summary>
    /// A POINT read (<see cref="NodeValidationContext.IsPointRead"/>) the chain DENIED is re-decided
    /// through the node type's declared point read (<see cref="DeclaredPointRead"/>), which may admit
    /// it. Every other result — a grant, an unavailable check, a write, and every read a listing is
    /// filtering — is returned unchanged, so a node admitted this way never appears in a listing.
    /// </summary>
    private IObservable<NodeValidationResult> ReconsiderPointRead(
        NodeValidationContext context, string? userId, NodeValidationResult result)
    {
        // The declaration decides about the caller's CONTEXT, flags and all — never a context
        // rebuilt from an id, which would drop IsVirtual / IsApiToken. No context, no declaration.
        if (result.IsValid || !context.IsPointRead || context.Operation != NodeOperation.Read
            || result.Reason != NodeRejectionReason.Unauthorized || context.AccessContext is not { } caller)
            return Observable.Return(result);
        return DeclaredPointRead.Admits(_hub, context.Node.Path, caller)
            .TakeDecisionOutsideGate()
            .DefaultIfEmpty(false)
            .Select(admitted => admitted ? NodeValidationResult.Valid() : result);
    }

    /// <summary>
    /// The scope a decision is taken on: for a CREATE that is the PARENT (the node itself does not
    /// exist yet and carries no grants), for everything else the node's own path.
    /// </summary>
    private static string PathToCheck(NodeValidationContext context)
        => context.Operation == NodeOperation.Create
            ? context.Node.GetParentPath() ?? context.Node.Path
            : context.Node.Path;

    /// <summary>
    /// 🚨 The result when this validator reached NO decision — #1446, and the ONLY terminal the
    /// chain above is guaranteed to have.
    ///
    /// <para>Everything on the way to a verdict can fail to produce ANY outcome. The fold behind
    /// <c>GetEffectivePermissions</c> is a <c>CombineLatest</c> over the grant and policy reads of
    /// the target's scope and every ancestor scope — and, through its <c>Zip</c> against the
    /// <c>Public</c> evaluation of the same path, a second copy of that fold. A leg that STARVES
    /// (the cross-silo case: the owning activation lives on a peer silo that never answers) never
    /// emits, never completes and never errors — <c>SyncedQueryMeshNodes</c> gates on
    /// <c>SeenInitial</c> over a merge containing a Subject that is never completed, so the leg can
    /// only stall. <c>TakeDecisionOutsideGate</c>'s <c>Take(1)</c> bounds the number of EMISSIONS,
    /// not the wait, so <c>RunCreationValidatorsObs</c>'s <c>Concat</c> then blocked on validator #1
    /// with nothing left to end it: <c>CreateNodeRequest</c> sat <c>Executing</c> for 33 s until its
    /// CALLER's <c>RequestTimeout</c> gave up — which reports the caller's impatience rather than
    /// the read that starved.</para>
    ///
    /// <para>🚨 <b>This is not a ceiling that turns a slow check into a denial.</b> The answer past
    /// the budget is UNAVAILABLE — neither a grant (unsafe) nor a denial (a lie that sends a
    /// correctly-entitled caller to request permissions they already hold, and files an availability
    /// incident as a policy decision so nobody looks for the read that starved). Same vocabulary and
    /// the same reasoning as <c>CompilationStatus.Unavailable</c> for a starved SOURCE read (#1218),
    /// and as <c>PermissionCheckOutcome.Undetermined</c>, which already gives the message GATE this
    /// distinction for a FAULTED fold. A fault is folded in here for the same reason: it says the
    /// check could not be established, not that access is refused. Still fail-CLOSED — the operation
    /// does not proceed; it just stops claiming to know why.</para>
    /// </summary>
    private NodeValidationResult UnestablishedCheck(
        NodeValidationContext context, string? userId, string pathToCheck, Exception? cause)
    {
        // THREE roads lead here, and they are NOT the same defect: a stall means nothing answered
        // in time, a fault means something answered badly, and a null cause means the chain
        // TERMINATED WITHOUT AN ANSWER (#2742 — a silent leg emptied the fold; there is no exception
        // to name because nothing ever threw). Saying "did not answer within 30s" about a
        // NullReferenceException would point the reader at a starving peer silo that was never
        // involved — the same mis-naming this fix exists to stop doing to the CALLER.
        // 🚨 A FOURTH road, and it is the one that can NAME the culprit: the query fan-in serving a
        // leg of the fold reached its own (strictly inner) bound with a provider that never emitted
        // an Initial. Reporting that as "did not answer within {_establishmentBudget}s" would print
        // THIS level's budget for a bound one rung down and name no provider — the same
        // mis-attribution the TimeoutException arm exists to avoid, one level deeper. Say which
        // provider starved, because nothing above the fan-in can.
        var why = cause is null
            ? "completed without producing a verdict (a source of the permission fold emitted nothing)"
            : cause is QueryProviderStalledException stalled
                ? $"could not be read: query provider(s) [{stalled.Providers}] did not emit an "
                  + $"Initial within {stalled.Budget.TotalSeconds:0.###}s"
                : cause is TimeoutException
                    ? $"did not answer within {_establishmentBudget.TotalSeconds:0}s"
                    : $"failed ({cause.GetType().Name}: {cause.Message})";

        _logger.LogWarning(cause,
            "RLS: the {Operation} permission check on {Path} could NOT be established — the "
            + "effective-permission read of {CheckedPath} for {UserId} {Why}. Reporting an "
            + "availability failure, not a decision",
            context.Operation, context.Node.Path, pathToCheck, userId ?? "(anonymous)", why);

        return NodeValidationResult.Unavailable(
            $"The {context.Operation} permission check for node '{context.Node.Path}' could not be "
            + $"established: the effective-permission read of '{pathToCheck}' {why}. This is an "
            + "availability failure, NOT a decision about your access — the operation was not "
            + "evaluated and may be retried.");
    }

    /// <summary>
    /// A TOP-LEVEL create of a partition-owning type, by an authenticated identity, is allowed —
    /// the rule <c>SpaceAccessRule</c> states for a Space, keyed here on the type's DECLARATION
    /// (<see cref="MeshWeaver.Graph.Configuration.NodeTypeDefinition.OwnsPartition"/>) so that it holds for a type declared in
    /// mesh content (<c>Crm/Client</c>) too. Emits <c>null</c> ("no opinion") for anything else,
    /// and the standard permission check decides.
    ///
    /// <para>🚨 <b>Why a rule is needed at all.</b> The standard check decides a create on the
    /// PARENT, and a top-level node has none: it falls back to the node's own path, where no grant
    /// can exist before the node does. So without this every owning type that lacks its own
    /// <see cref="INodeTypeAccessRule"/> was un-creatable for everyone, platform admins included —
    /// the "logic lost in the Organization→Space migration" that <c>SpaceAccessRule</c> restored for
    /// Space alone. The creator becomes the new partition's Admin
    /// (<c>InMeshPartitionOwnerPostCreationHandler</c>), exactly as a Space's creator does.</para>
    ///
    /// <para>Runs only when no per-type rule answered, so Space and User keep their own rules. It
    /// grants nothing beyond what any signed-in user already has — creating a Space.
    /// "Authenticated" is <see cref="WellKnownUsers.IsAuthenticated"/>: the logged-out caller
    /// arrives NAMED, so "has a user id" would grant this to the internet.</para>
    ///
    /// <para>🚨 An UNAUTHENTICATED caller is REFUSED here outright — never handed on to the standard
    /// check. Creating a partition is unavailable to a visitor regardless of grants, which is what
    /// <c>SpaceAccessRule</c> says for a Space; delegating would let an <c>Anonymous</c> grant on the
    /// root scope decide it.</para>
    /// </summary>
    private IObservable<NodeValidationResult?> CheckPartitionOwnerCreate(NodeValidationContext context, string? userId)
    {
        if (context.Operation != NodeOperation.Create
            || !string.IsNullOrEmpty(context.Node.Namespace))
            return Observable.Return<NodeValidationResult?>(null);

        var authenticated = WellKnownUsers.IsAuthenticated(userId);
        return PartitionOwningTypes.OwnsPartitionOnce(_hub, context)
            .Select(owns => owns switch
            {
                true when authenticated => NodeValidationResult.Valid(),
                true => NodeValidationResult.Unauthorized(LocalizationCatalog.Get(
                    "access.partitionCreate.signInRequired", context.AccessContext?.Locale,
                    context.Node.Path)),
                null => PartitionOwningTypes.Undetermined(context),
                false => (NodeValidationResult?)null,
            });
    }

    private IObservable<NodeValidationResult?> CheckHubRule(NodeValidationContext context, string? userId)
    {
        if (string.IsNullOrEmpty(context.Node.NodeType))
            return Observable.Return<NodeValidationResult?>(null);

        // _nodeTypeService.GetAccessRule was always returning null
        // (the underlying _accessRules dict in NodeTypeService was never
        // populated). Removed in Stage 4 of the NodeTypeService deletion —
        // hub-rule path falls through to the next rule in the chain.
        return Observable.Return<NodeValidationResult?>(null);
    }

    private IObservable<NodeValidationResult?> CheckCustomRule(NodeValidationContext context, string? userId)
    {
        if (TornDown(context) is { } tornCustom)
            return Observable.Throw<NodeValidationResult?>(tornCustom);
        if (_accessRules.Find(context.Node.NodeType, context.Operation) is not { } accessRule)
            return Observable.Return<NodeValidationResult?>(null);

        return accessRule.HasAccess(context, userId).Select<bool, NodeValidationResult?>(hasAccess =>
        {
            if (hasAccess)
            {
                _logger.LogTrace(
                    "RLS: Custom access rule granted {UserId} - {Operation} on {Path} (NodeType: {NodeType})",
                    userId ?? "(anonymous)", context.Operation, context.Node.Path, context.Node.NodeType);
                return NodeValidationResult.Valid();
            }

            _logger.LogDebug(
                "RLS: Custom access rule denied {UserId} - {Operation} on {Path} (NodeType: {NodeType})",
                userId ?? "(anonymous)", context.Operation, context.Node.Path, context.Node.NodeType);
            return NodeValidationResult.Unauthorized(
                $"Access denied: {context.Operation} permission required for node '{context.Node.Path}'");
        });
    }

    private IObservable<NodeValidationResult> CheckPermission(
        NodeValidationContext context, string? userId, Permission requiredPermission,
        string pathToCheck)
    {
        if (TornDown(context) is { } torn)
            return Observable.Throw<NodeValidationResult>(torn);
        var effectiveUserId = userId ?? WellKnownUsers.Anonymous;

        // 🚨 Permission.Sync is a write-authoriser that bypasses the content read-only cap: a
        // partition whose _Policy denies Create/Update/Delete (Agent, Model, Doc) still admits a
        // static-repo SYNC write when the caller holds Sync. Sync does NOT grant Read — a private
        // partition stays private. So Sync is ORed in for write operations only.
        // See Permission.Sync / Doc/Architecture/StaticRepoImport.md.
        var isWrite = context.Operation
            is NodeOperation.Create or NodeOperation.Update or NodeOperation.Delete;

        IObservable<bool> hasPermissionObs = requiredPermission == Permission.Comment
            ? _hub.GetEffectivePermissions(pathToCheck, effectiveUserId)
                .Select(p => p.HasFlag(Permission.Comment) || p.HasFlag(Permission.Update) || p.HasFlag(Permission.Sync))
            : isWrite
                ? _hub.GetEffectivePermissions(pathToCheck, effectiveUserId)
                    .Select(p => requiredPermission.IsMetBy(p) || p.HasFlag(Permission.Sync))
                : _hub.CheckPermission(pathToCheck, effectiveUserId, requiredPermission);

        // 🚨 TakeDecisionOutsideGate BEFORE the projection, not only at the end of Validate — the
        // denial branch below does REAL WORK (a storage probe for the ownerless-partition
        // diagnosis), and the permission fold emits synchronously while holding its CombineLatest
        // gate on a warm cache (#899). Taking the decision off the gate here keeps that I/O out of
        // the lock; the outer TakeDecisionOutsideGate in Validate stays for the other branches.
        return hasPermissionObs.TakeDecisionOutsideGate().SelectMany(hasPermission =>
        {
            if (hasPermission)
            {
                _logger.LogTrace(
                    "RLS: Access granted for user {UserId} - {Operation} on {Path}",
                    userId ?? "(anonymous)", context.Operation, context.Node.Path);
                return Observable.Return(NodeValidationResult.Valid());
            }

            _logger.LogDebug(
                "RLS: Access denied for user {UserId} - {Operation} on {Path} requires {Permission}",
                userId ?? "(anonymous)", context.Operation, context.Node.Path, requiredPermission);
            var denial = $"Access denied: {context.Operation} permission required for node '{context.Node.Path}'";

            // A write refused by a partition that carries NO grants at all is not an ordinary
            // permission decision — it is the #638 residue (a create that provisioned the
            // partition and never recorded its ownership), and "Access denied" tells nobody that.
            // Diagnose it HERE because this is where the generic message is minted; the probe runs
            // only on a denial, so the granted path is untouched.
            if (context.Operation is not (NodeOperation.Create or NodeOperation.Update))
                return Observable.Return(NodeValidationResult.Unauthorized(denial));

            // 🚨 #5904 — the ONE widening on this denial path: a platform admin issuing a grant on a
            // partition nobody else can grant on (ownerless, or system-owned). It answers false for
            // everything else, so the diagnosis below is untouched for every other denial.
            return PlatformAdminGrantRepair.MayIssue(_hub, context, effectiveUserId)
                .SelectMany(mayIssue => mayIssue
                    ? Observable.Return(GrantedAsPlatformRepair(context, effectiveUserId))
                    : DiagnoseDenial(context, effectiveUserId, requiredPermission, denial));
        });
    }

    private NodeValidationResult GrantedAsPlatformRepair(NodeValidationContext context, string userId)
    {
        _logger.LogWarning(
            "RLS: platform admin {UserId} issues grant {Path} on a partition nobody else can grant on "
            + "(ownerless or system-owned) — #5904",
            userId, context.Node.Path);
        return NodeValidationResult.Valid();
    }

    private IObservable<NodeValidationResult> DiagnoseDenial(
        NodeValidationContext context, string effectiveUserId, Permission requiredPermission, string denial)
    {
        // The principal is passed so the probe can name the ONE denial the durable store
        // disagrees with (#4061 finding 2) — see DescribeDeniedWrite — and the permission so it
        // can tell that from a settled denial whose grant simply lacks it (#6637). It changes no
        // verdict.
        return PartitionWriteGuardValidator.DescribeDeniedWriteIn(
                _hub, context.Node.Path, effectiveUserId, requiredPermission, context.AccessContext?.Locale)
            .Take(1)
            .Select(diagnosis => NodeValidationResult.Unauthorized(
                diagnosis is null ? denial : $"{denial}. {diagnosis}"))
            .Catch<NodeValidationResult, Exception>(ex =>
            {
                // The diagnosis is a courtesy on top of a decision already taken — a failing
                // probe must never change the verdict, but it IS logged.
                _logger.LogDebug(ex,
                    "RLS: ownerless-partition diagnosis failed for {Path} — reporting the plain denial",
                    context.Node.Path);
                return Observable.Return(NodeValidationResult.Unauthorized(denial));
            });
    }

    /// <summary>
    /// Determines the required permission for a Create operation based on node type.
    /// Comment creation requires Comment permission, Thread creation requires Update permission.
    /// </summary>
    private static Permission GetCreatePermission(MeshNode node) => node.NodeType switch
    {
        CommentsGate.CommentNodeTypeName => Permission.Comment,
        _ => Permission.Create
    };

    /// <summary>
    /// The API-token scope cap's verdict on this operation: <c>null</c> when the caller is unscoped
    /// or its scopes allow the operation, otherwise the refusal (localized, naming the scope
    /// required and every scope the token carries).
    ///
    /// <para>Two rules. The OPERATION needs the node permission it exercises inside the token's
    /// cap (<see cref="ApiTokenScope.PermissionCap(AccessContext)"/>). And a WRITE to an
    /// <c>ApiToken</c> record needs <see cref="ApiTokenScope.Tokens"/>, and may only produce a
    /// token scoped to a subset of the writer's own scopes (<see cref="ApiTokenScope.MintRefusal"/>)
    /// — otherwise a token holding <c>write</c> could mint an unscoped token, or patch its own
    /// record's scopes away, and the cap would be one write deep.</para>
    /// </summary>
    private string? ScopeRefusal(NodeValidationContext context)
    {
        var caller = context.AccessContext;
        if (!ApiTokenScope.IsScoped(caller))
            return null;

        var demanded = NodeTypeAccessRuleGate.PermissionFor(context.Operation);
        if (!ApiTokenScope.AllowsPermission(caller, demanded))
            return LocalizationCatalog.Get("access.apiTokenScope.refused", caller!.Locale,
                ApiTokenScope.Format(caller.Scopes),
                ApiTokenScope.ScopeFor(demanded) ?? demanded.ToString(),
                context.Operation, context.Node.Path);

        // Both the proposed AND the existing type: a write that retypes a token record (to, say,
        // Markdown) is still a write to a token record — the verdict authenticates its content
        // whatever its type says. The owner's gate holds the same rule for the routed update,
        // which never runs this validator (AccessControlPipeline.CapScopedTokenRecordWrite).
        if (context.Operation == NodeOperation.Read
            || !(ApiTokenScope.IsTokenRecordType(context.Node.NodeType)
                 || ApiTokenScope.IsTokenRecordType(context.ExistingNode?.NodeType)))
            return null;

        // A write to a token record. Its index rows (ApiTokenIndex) carry no scopes of their own:
        // they need the Tokens scope and nothing more; the token record itself must stay within
        // the writer's cap. A delete removes authority and needs only the Tokens scope.
        var token = context.Operation == NodeOperation.Delete
            ? null
            : context.Node.ContentAs<ApiToken>(_hub.JsonSerializerOptions);
        var refusal = token is { TokenHash.Length: > 0 }
            ? ApiTokenScope.RecordMintRefusal(caller, token.Scopes, token.UserId, token.ServiceIdentityPath)
            : ApiTokenScope.Refusal(caller, ApiTokenScope.Tokens);
        return refusal is null
            ? null
            : LocalizationCatalog.Get("access.apiTokenScope.mintRefused", caller!.Locale,
                ApiTokenScope.Format(caller.Scopes), context.Node.Path, refusal);
    }

    /// <summary>
    /// Extracts the user ID from the validation context.
    /// A recursive-delete cascade leg executed under the delivery-stamped SYSTEM
    /// context acts as system; otherwise the explicit request identity
    /// (CreatedBy/UpdatedBy/DeletedBy) is checked first, then the AccessContext
    /// (the logged-in user).
    /// </summary>
    private static string? GetUserId(NodeValidationContext context)
    {
        // 🚨 A CASCADE-LEG delete executed under the SYSTEM context acts as system, even
        // though DeletedBy carries the original caller for the audit trail. The recursive
        // delete authorizes the WHOLE subtree up front under the caller (root permission
        // check + the [RequiresPermission(Delete)] gate on every descendant's pre-flight
        // ValidateDeleteRequest) and then commits under the system identity — because the
        // plan contains the subtree's own _Access grant satellites, and re-deriving the
        // principal from DeletedBy here re-decided that authorization MID-COMMIT against
        // state the cascade itself was deleting, aborting the subtree half-deleted
        // (issue #1128, "partial-deleted=31"). BOTH signals are required:
        //  • CascadeRootPath — only the subtree fan-out stamps it; and
        //  • the SYSTEM AccessContext — carried on the DELIVERY by the fan-out's explicit
        //    WithAccessContext stamp and threaded into this context by the delete handler.
        // A leaked ambient "system-security" (the bootstrap-ImpersonateAsSystem AsyncLocal
        // residue AccessControlPipeline.ResolveIdentity documents) has CascadeRootPath null
        // and therefore never matches — DeletedBy/CreatedBy stay authoritative for every
        // direct request, exactly as before (RlsIntegrationTests' DeletedBy shape).
        if (context.Request is DeleteNodeRequest { CascadeRootPath: not null }
            && context.AccessContext?.ObjectId == WellKnownUsers.System)
            return WellKnownUsers.System;

        // Check explicit request identity first
        var requestUserId = context.Request switch
        {
            CreateNodeRequest createReq => createReq.CreatedBy,
            DeleteNodeRequest deleteReq => deleteReq.DeletedBy,
            _ => null
        };
        // 🚨 …but never OVER an authenticated non-platform caller (RequestIdentity): the field
        // exists for the platform posting on someone's behalf, and a client that typed
        // CreatedBy = system-security into a message body was authorised as System.
        if (!string.IsNullOrEmpty(requestUserId))
            return RequestIdentity.Resolve(requestUserId, context.AccessContext);

        // Fall back to AccessContext (authenticated session user)
        if (!string.IsNullOrEmpty(context.AccessContext?.ObjectId))
            return context.AccessContext.ObjectId;

        return null;
    }
}
