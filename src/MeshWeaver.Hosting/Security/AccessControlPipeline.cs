using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reflection;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Messaging.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting.Security;

/// <summary>
/// Delivery pipeline step that checks <see cref="RequiresPermissionAttribute"/> on incoming messages.
/// When a message type is decorated with [RequiresPermission(...)], the pipeline calls
/// <see cref="RequiresPermissionAttribute.GetPermissionChecks"/> to determine which
/// (path, permission) pairs to validate against the sender's effective permissions.
/// If any check fails, a <see cref="DeliveryFailure"/> with <see cref="ErrorType.Unauthorized"/>
/// is sent back and the message is marked as processed.
///
/// <para>🚨 A check that could not be EVALUATED is reported as
/// <see cref="ErrorType.Unavailable"/>, never as a denial (issue #974). The pipeline refuses the
/// delivery either way — fail-closed is unchanged — but a faulted permission fold produces no
/// verdict, so claiming "user 'x' lacks Read on 'y'" would be a false, actionable-looking
/// statement that sends a correctly-entitled user to request permissions they already hold. The
/// distinction is decided inside the fold (<c>hub.CheckPermissionOutcome</c> →
/// <see cref="PermissionCheckOutcome"/>), rides the chain as a tri-state, and is flattened onto
/// the bus vocabulary exactly once, at the <see cref="DeliveryFailure"/> that crosses the hub
/// boundary.</para>
/// </summary>
public static class AccessControlPipeline
{
    private static readonly ConcurrentDictionary<Type, RequiresPermissionAttribute?> AttributeCache = new();

    /// <summary>
    /// True when the gate could not run because THIS HUB IS GONE — it is shutting down (its own
    /// disposal, or an ancestor's freeze), or the failure is the disposed lifetime scope its
    /// services resolve from.
    ///
    /// <para>Both halves are needed and neither is sufficient. <see cref="IMessageHub.IsShuttingDown"/>
    /// alone misses the RECYCLE window this exists for: the delivery is being evaluated on a hub
    /// whose disposal has already COMPLETED, so it is not "shutting down" any more, it is gone —
    /// and the only evidence left is the <see cref="ObjectDisposedException"/> its scope throws.
    /// The exception test alone would over-claim: an <see cref="ObjectDisposedException"/> from
    /// something the HANDLER touched on a live hub is a real fault, not a recycle, so the message
    /// is matched on the service scope wording the rest of the codebase already keys on (the same
    /// two shapes <c>TeardownStragglerCapturer</c> filters).</para>
    /// </summary>
    /// <summary>
    /// The refusal a delivery gets when it reached a hub that is GONE (see <see cref="IsHubGone(IMessageHub, Exception)"/>).
    ///
    /// <para>🚨 THE WORDING IS CONTRACT, exactly as <c>MessageService.NackThroughParent</c>'s is.
    /// The mesh classifies delivery failures by their MESSAGE TEXT as well as their ErrorType, and
    /// this sentence must be matched as TRANSIENT by every one of
    /// <c>MeshNodeStreamCache.IsTransientOwnerFailure</c>, <c>RoutingGrain.IsTransientFailure</c>
    /// and <c>AreaErrorClassifier.IsTransientHubFailure</c> — that is the whole point: the caller
    /// must RE-PROBE and land on the fresh activation instead of taking a corpse's answer as
    /// final. It therefore carries their markers verbatim ("is shutting down", "Rejecting now").
    /// Reword it casually and #2727 comes back silently — nothing fails to compile, the delivery
    /// is still refused, and the caller simply stops retrying again. Pinned by
    /// <c>RecycledHubRefusalTest</c>.</para>
    /// </summary>
    /// <summary><see cref="RecyclingRefusal(Address, string, Exception)"/> for a reason string.</summary>
    internal static string RecyclingRefusal(Address address, string messageTypeName, string? reason) =>
        ShutdownNack.RejectingNow(
            address,
            $"its access gate could not reach a verdict: {reason}",
            $"cannot evaluate access for {messageTypeName}");

    internal static string RecyclingRefusal(Address address, string messageTypeName, Exception error) =>
        ShutdownNack.RejectingNow(
            address,
            $"its lifetime scope is gone, {error.GetType().Name}",
            $"cannot evaluate access for {messageTypeName}");

    /// <summary>
    /// <see cref="IsHubGone(IMessageHub, Exception)"/> for a path that has a REASON STRING rather
    /// than an exception — the permission fold reports an undetermined outcome as text.
    /// </summary>
    internal static bool IsHubGone(IMessageHub hub, string? reason)
        => hub.IsShuttingDown || HubDisposingException.IsDisposedContainerReason(reason);

    internal static bool IsHubGone(IMessageHub hub, Exception error)
    {
        return hub.IsShuttingDown || HubDisposingException.IsDisposedContainer(error);
    }

    /// <summary>
    /// One (path, permission) check together with the outcome the fold reached for it. Carries the
    /// tri-state (<see cref="PermissionCheckOutcome"/>) AND the identity of the check that produced
    /// it, so the <see cref="DeliveryFailure"/> can name the exact path/permission that refused the
    /// delivery — the whole point of running the checks in order.
    /// </summary>
    private sealed record EvaluatedCheck(string Path, Permission Permission, PermissionCheckOutcome Outcome);

    /// <summary>
    /// Re-decides a DENIED check through the node type's own <see cref="INodeTypeAccessRule"/> —
    /// the authority <c>MeshExtensions.CheckDeletePermissionForNode</c> already consults, resolved
    /// through the same <see cref="NodeTypeAccessRuleGate"/> so the two cannot drift (issue #3061).
    ///
    /// <para><b>What it may change, and what it may not.</b> It is only ever reached from a
    /// definitive DENIAL — never from a grant (nothing to reconsider) and never from an undetermined
    /// fold (there is no verdict to reconsider, and "we could not check" must not be laundered into
    /// a rule question). Its answer replaces the denial ONLY when the rule grants; a rule that
    /// refuses leaves the delivery refused, and a rule that cannot reach a verdict answers
    /// <see cref="PermissionCheckOutcome.Undetermined(string)"/>, which is still
    /// <c>IsGranted = false</c>. Fail-closed on every leg.</para>
    ///
    /// <para><b>Four conditions, each of which returns the original denial unchanged:</b>
    /// <list type="bullet">
    ///   <item><description>the check is not on THIS hub's own path — a rule at this hub speaks for
    ///     the node at this hub, nothing else;</description></item>
    ///   <item><description>the permission does not name an operation a rule can decide about that
    ///     node (<see cref="NodeTypeAccessRuleGate.SubjectOperationFor"/> — notably Create, whose
    ///     subject is a node that does not exist yet);</description></item>
    ///   <item><description>nothing is served at that path, so there is no node type to look
    ///     up;</description></item>
    ///   <item><description>no rule governs (node type, operation) — <c>Find</c> returning null is
    ///     "no rule has an opinion", and the standard check's denial stands.</description></item>
    /// </list></para>
    ///
    /// <para>🚨 A node READ that FAULTS answers Undetermined, not the original denial. Falling back
    /// to the denial would make a transient storage fault silently restore the pre-fix behaviour —
    /// the gate's own input deciding whether the gate ran, which is the shape AGENTS.md bans and
    /// <c>MissingEvaluatorFailsClosedTests</c> pins one level up. Undetermined is still fail-closed;
    /// it just stops claiming a verdict nobody reached.</para>
    /// </summary>
    private static IObservable<PermissionCheckOutcome> ReconsiderThroughNodeTypeRule(
        IMessageHub hub,
        IMessageDelivery delivery,
        string hubPath,
        (string Path, Permission Permission) check,
        string userId,
        AccessContext? trustedCaller,
        ILogger? logger,
        PermissionCheckOutcome? whenNoRule = null)
    {
        // What the standard check said, returned unchanged wherever no rule speaks: a denial on the
        // reconsideration path, a grant on the declared-delete-rule path below.
        var unchanged = whenNoRule ?? PermissionCheckOutcome.Denied;
        if (!string.Equals(check.Path, hubPath, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(unchanged);

        // 🚨 A delete-shaped message is re-decided as a DELETE, whatever permission its standard check
        // demanded: ordinary content is deleted with Update or Delete (DeletePermission.RequiredFor), and
        // mapping that back to NodeOperation.Update would ask the type's rule the wrong question — a rule that
        // lets a commenter delete their own comment says nothing about updating it, and a rule that
        // lets someone post into a thread says nothing about deleting it.
        var operation = CascadeRootOf(delivery.Message) is not null
            ? NodeOperation.Delete
            : NodeTypeAccessRuleGate.SubjectOperationFor(check.Permission);
        // A non-CRUD permission (Comment, Thread, Execute, …) about THIS hub's own node is decided by
        // the node type's INodeTypePermissionRule when it declares one. Create still maps to nothing
        // on either branch — its subject is a node that does not exist yet.
        if (operation is null && !NodeTypeAccessRuleSet.IsRuleDecidablePermission(check.Permission))
            return Observable.Return(unchanged);

        return NodeTypeAccessRuleGate.ReadSubjectNode(hub, hubPath)
            .SelectMany(node =>
            {
                if (node is null)
                    return Observable.Return(unchanged);

                var accessService = hub.ServiceProvider.GetService<AccessService>();
                if (operation is null)
                {
                    if (NodeTypeAccessRuleGate.FindPermissionRule(hub, node.NodeType, check.Permission) is not { } permissionRule)
                        return Observable.Return(unchanged);
                    logger?.LogDebug(
                        "AccessControlPipeline: {Permission} on {Path} was denied by the standard check — "
                        + "re-deciding through the {NodeType} permission rule, which governs this node type",
                        check.Permission, check.Path, node.NodeType);
                    return NodeTypeAccessRuleGate.EvaluatePermissionUnlessLocked(hub, permissionRule, node,
                        delivery.AccessContext ?? accessService?.Context ?? accessService?.CircuitContext,
                        userId, check.Permission, logger);
                }

                // 🚨 The caller is EXACTLY the trusted context the standard check's identity came from
                // (ResolveCaller: the delivery's own context, or the circuit's) — with ALL its flags, so
                // a virtual visitor stays virtual and an API token stays a token. Never the ambient
                // context, which can still hold the bootstrap's System identity, and never a context
                // rebuilt from an id, which drops those flags. When the source context is unknown (an
                // identity carried only as a string, or none at all), the declaration is NOT consulted.
                var callerContext = trustedCaller;
                // 🚨 ONLY a point read of THIS node — the node itself, or a layout area the type
                // declares — may be re-decided through its declared point read. The hub's workspace
                // holds more than the node (its satellites), so any other shape (a collection, an
                // entity, a pointer, another path, any other message) keeps the standard denial.
                var pointRead = callerContext is null ? null : DeclaredPointRead.RequestShape(delivery.Message, hubPath);
                if (NodeTypeAccessRuleGate.Find(hub, node.NodeType, operation.Value) is not { } rule)
                    return operation == NodeOperation.Read
                        ? NodeTypeAccessRuleGate.ReconsiderPointRead(hub, hubPath, callerContext, PermissionCheckOutcome.Denied, pointRead)
                        : Observable.Return(unchanged);

                var context = new NodeValidationContext
                {
                    Operation = operation.Value,
                    Node = node,
                    // The DELIVERY's context, exactly as CheckDeletePermissionByRule builds it —
                    // it is the only copy that survives the scheduler hops to here.
                    AccessContext = delivery.AccessContext
                                    ?? accessService?.Context
                                    ?? accessService?.CircuitContext,
                    // A ValidateDeleteRequest / DeleteNodeRequest issued as part of a cascade names
                    // its root; invariant validators use it to tell "the whole subtree is going
                    // away" from "this one node is". Absent for every other message shape.
                    DeleteCascadeRootPath = CascadeRootOf(delivery.Message)
                };
                logger?.LogDebug(
                    "AccessControlPipeline: {Permission} on {Path} was denied by the standard check — "
                    + "re-deciding through the {NodeType} access rule, which governs this node type",
                    check.Permission, check.Path, node.NodeType);
                var verdict = NodeTypeAccessRuleGate.EvaluateUnlessLocked(hub, rule, context, userId, logger);
                // A Read on the hub's OWN path is a point read: a type's declared point read may
                // still admit it when the type's rule refused (DeclaredPointRead).
                return operation == NodeOperation.Read
                    ? verdict.SelectMany(outcome => NodeTypeAccessRuleGate.ReconsiderPointRead(hub, hubPath, callerContext, outcome, pointRead))
                    : verdict;
            })
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "AccessControlPipeline: could not read the node at {Path} to apply its node-type "
                    + "access rule — reporting UNAVAILABLE rather than a denial nobody established",
                    hubPath);
                return Observable.Return(PermissionCheckOutcome.Undetermined(
                    $"the node at '{hubPath}' could not be read to apply its node-type access rule "
                    + $"({ex.GetType().Name})"));
            });
    }

    /// <summary>
    /// 🛡️ The API-token scope cap's rule for an API-token RECORD (<see cref="ApiTokenScope"/>), decided
    /// at the owner's gate. A scoped token holding <c>write</c> holds Update on its owner's own records,
    /// its own token record included — and the fold the gate asks is path-only, so it cannot tell that
    /// record from a note. Rewriting the record would let the token strip its own scopes (or retype the
    /// record out of the token-record rule's sight while the verdict still authenticates its content)
    /// and be unscoped on its next request, so the cap would be one write deep.
    ///
    /// <para>So, for a SCOPED caller on a node whose type is an API-token record: every write is
    /// refused, except a delete by a token holding <see cref="ApiTokenScope.Tokens"/> (deleting
    /// removes authority; the delete handler's RLS chain applies the same rule). Minting a NEW token
    /// is a create, which the RLS validator decides with the subset rule
    /// (<see cref="ApiTokenScope.MintRefusal"/>). Reads, unscoped callers and every other node type
    /// pass unchanged — and the node is read only on that narrow path.</para>
    /// </summary>
    private static IObservable<PermissionCheckOutcome> CapScopedTokenRecordWrite(
        IMessageHub hub,
        IMessageDelivery delivery,
        string hubPath,
        (string Path, Permission Permission) check,
        AccessContext? caller,
        PermissionCheckOutcome outcome,
        ILogger? logger)
    {
        if (!outcome.IsGranted
            || !ApiTokenScope.IsScoped(caller)
            || (check.Permission & ~(Permission.Read | Permission.Export)) == Permission.None
            || !string.Equals(check.Path, hubPath, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(outcome);

        var deleteByTokensScope = CascadeRootOf(delivery.Message) is not null
                                  && ApiTokenScope.Allows(caller, ApiTokenScope.Tokens);
        return NodeTypeAccessRuleGate.ReadSubjectNode(hub, hubPath)
            .Take(1)
            .DefaultIfEmpty()
            .Select(node =>
            {
                if (node is null || !ApiTokenScope.IsTokenRecordType(node.NodeType) || deleteByTokensScope)
                    return outcome;
                logger?.LogDebug(
                    "AccessControlPipeline: {Permission} on API-token record {Path} refused — the caller's "
                    + "token is scoped to [{Scopes}] and a scoped token never rewrites a token record",
                    check.Permission, check.Path, ApiTokenScope.Format(caller!.Scopes));
                return PermissionCheckOutcome.Denied;
            })
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "AccessControlPipeline: could not read the node at {Path} to apply the API-token "
                    + "record rule — reporting UNAVAILABLE rather than a grant nobody established",
                    hubPath);
                return Observable.Return(PermissionCheckOutcome.Undetermined(
                    $"the node at '{hubPath}' could not be read to apply the API-token record rule "
                    + $"({ex.GetType().Name})"));
            });
    }

    /// <summary>
    /// The cascade root a delete-shaped message belongs to, or <c>null</c> for every other message.
    /// Mirrors what <c>MeshExtensions.CheckDeletePermissionByRule</c> puts on the context, so a rule
    /// sees the same input whichever seam asked it.
    /// </summary>
    private static string? CascadeRootOf(object message) => message switch
    {
        ValidateDeleteRequest v => v.RootPath ?? v.Path,
        DeleteNodeRequest d => d.CascadeRootPath ?? d.Path,
        _ => null
    };

    /// <summary>
    /// Adds the access control pipeline step to a per-node hub. Checks
    /// <see cref="RequiresPermissionAttribute"/> on incoming messages and rejects
    /// unauthorized deliveries via <see cref="DeliveryFailure"/>. Also wires up
    /// the <see cref="GetPermissionRequest"/> handler so every per-node hub
    /// answers "what permissions does the caller have on this path?" via the
    /// canonical message-bus path — this is what <see cref="MeshNodeStreamCache"/>
    /// uses to gate <c>MeshNodeStreamCache.GetStream</c> per user.
    /// </summary>
    public static MessageHubConfiguration AddAccessControlPipeline(this MessageHubConfiguration config)
        => config
        .WithHandler<GetPermissionRequest>(HandleGetPermission)
        // A subscription this gate admits through a declared point read on its first verdict ends
        // when that delegated read ends — revoked, expired, narrowed (#4306, follow-up 2).
        .WithClientSubscriptionReadAdmission(DeclaredReadSubscriptionFollow.Follow)
        .AddDeliveryPipeline(pipeline =>
        {
            var hub = pipeline.Hub;
            // Hub-level permission rules (e.g., WithPublicRead) read from the
            // hub's configuration only — no DI resolution at registration time.
            var hubPermissions = hub.Configuration.Get<HubPermissionRuleSet>();

            // CRITICAL: do NOT resolve SecurityService / AccessService /
            // ILoggerFactory at pipeline-registration time. This callback runs
            // synchronously inside MessageService.ctor (which is itself being
            // resolved by the DI container during MessageHub construction). Resolving
            // any scoped service that transitively depends on IMessageHub here
            // creates a circular DI resolution → stack overflow on hub
            // creation. Instead, resolve lazily per-delivery via the closure
            // below — by then the hub's DI scope is fully built.
            ILogger? logger = null;
            // One per hub, owned by this closure — the hub's lifetime is its lifetime (#6589).
            var ordered = new SenderOrderedRelease(hub);

            return pipeline.AddPipeline((delivery, ct, next) =>
            {
                var attr = GetAttribute(delivery.Message.GetType());
                if (attr == null)
                    return next.Invoke(delivery, ct);
                var senderKey = SenderOrderedRelease.KeyOf(delivery);

                // 🚨 SWEEP (issue #974). Everything down to the reactive chain runs SYNCHRONOUSLY
                // on the delivery thread, OUTSIDE the fold's classifier — and every line of it can
                // throw on a hub that is mid-disposal: `hub.Configuration` and
                // `hub.ServiceProvider.GetRequiredService` raise ObjectDisposedException once the
                // DI scope is torn down, and `attr.GetPermissionChecks` runs attribute-supplied
                // code. Un-guarded, such a throw escapes the pipeline entirely and the caller sees
                // an unclassified fault (or, worse, parks until its request timeout) — the exact
                // "removing a catch MOVES the failure" edge #970's own review sweep found in
                // LoadDbRolesAsync, where the hub and workspace were resolved outside the
                // classified chain. A disposing hub is an availability condition, so it gets the
                // same honest answer the fold legs give: refuse the delivery, report Unavailable.
                bool rlsDisabled;
                bool unsecuredDeclared;
                string? userId = null;
                AccessContext? trustedCaller = null;
                var hubPath = string.Empty;
                var pendingChecks = ImmutableList<(string Path, Permission Permission)>.Empty;
                // Checks a hub-level rule grants, held back only because the caller's lock verdict was
                // not yet a DETERMINED "unlocked" — decided below as the rule's grant unless locked.
                var hubGrantedPendingLock = ImmutableHashSet<(string Path, Permission Permission)>.Empty;
                try
                {
                    rlsDisabled = hub.Configuration.Get<EffectivePermissionsDelegate>() is null;
                    // Resolved unconditionally now: the missing-evaluator branch below has to be
                    // able to REPORT itself, so the logger can no longer hang off the RLS-on path.
                    unsecuredDeclared = hub.Configuration.Get<UnsecuredMeshDeclaration>() is not null;
                    logger ??= hub.ServiceProvider.GetService<ILoggerFactory>()
                        ?.CreateLogger("MeshWeaver.AccessContext");
                    if (!rlsDisabled)
                    {
                        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();

                        userId = ResolveIdentity(delivery, accessService);
                        // The CONTEXT that identity came from, flags and all — what a declared point
                        // read decides about (null when the identity carries no trusted context).
                        trustedCaller = ResolveCaller(delivery, accessService);

                        // Restore the sender's AccessContext onto this scope's AccessService so
                        // the permission fold snapshots the CALLER (PermissionEvaluator captures
                        // `accessService.Context ?? accessService.CircuitContext` on this thread,
                        // before any Rx scheduler hop). The fold reads exactly two flags off it:
                        //   • IsApiToken — the API-token clamp, which zeroes the permission set
                        //     for a Bearer context this path's live policy does not admit; and
                        //   • IsHub — the hub-credential early return.
                        // Neither has anything to do with Roles.
                        //
                        // 🚨 THE CONDITION USED TO BE `Roles: { Count: > 0 }` (issue #2976), and
                        // that was the runtime form of the rule this file already states below:
                        // the gate's own INPUT decided whether the gate ran, so "the clamp did not
                        // run" and "the clamp passed" were indistinguishable. Its comment justified
                        // itself in terms of claim-based role resolution — a mechanism that no
                        // longer exists (the 2026-08-05 paywall fix took claim roles out of node
                        // permissions; #2974 removed their last foothold, the API-token capability
                        // hatch). AccessContext.Roles is read NOWHERE in PermissionEvaluator, so
                        // the condition survived with its reason gone — and it was never the right
                        // one: a token minted through an IdP that emits no role claims (the
                        // ORDINARY case; ApiToken.Roles is usually empty) arrived here with
                        // Roles = [], the restore was skipped, capturedContext was null, IsApiToken
                        // was never seen and the Bearer delivery was evaluated as an interactive
                        // session. The exact-read path was never exposed — MeshNodeStreamCache
                        // .GetStreamRaw captures the caller itself — so the hole was precisely the
                        // MESSAGE-ROUTED checks this pipeline gates. Pinned by
                        // RoutedApiTokenClampTest.
                        //
                        // 🚨 A REAL PRINCIPAL, not "any context": a hub-shaped ObjectId (sync/,
                        // mesh/, node/, activity/, portal/) is NOT a user identity and must never
                        // be installed as one — the mesh-wide rule AccessService.SetContext's leak
                        // tripwire, UserServiceDeliveryPipeline's `shouldStamp` and
                        // MeshNodeStreamCache's pass-through all encode. Those keep falling back to
                        // the hub/System rules exactly as before; only the empty-ObjectId anonymous
                        // context is likewise skipped, since it names nobody to restore.
                        if (delivery.AccessContext is { } userCtx
                            && !string.IsNullOrEmpty(userCtx.ObjectId)
                            && !AccessService.LooksLikeHubPrincipal(userCtx.ObjectId))
                        {
                            accessService.SetContext(userCtx);
                        }

                        // Log identity resolution details for debugging access issues
                        if (string.IsNullOrEmpty(userId))
                            logger?.LogWarning(
                                "AccessControlPipeline: ANONYMOUS delivery — hub={Hub}, message={MessageType}, " +
                                "delivery.AccessContext={DeliveryContext}, accessService.Context={ServiceContext}, " +
                                "circuitContext={CircuitContext}, sender={Sender}",
                                hub.Address,
                                delivery.Message.GetType().Name,
                                delivery.AccessContext?.ObjectId ?? "(null)",
                                accessService.Context?.ObjectId ?? "(null)",
                                accessService.CircuitContext?.ObjectId ?? "(null)",
                                delivery.Sender);

                        hubPath = string.Join("/", hub.Address.Segments);

                        // Filter the permission checks attribute decided this delivery needs;
                        // hub-level rules (e.g. WithPublicRead) get short-circuited synchronously
                        // here so the reactive pipeline below only handles the remaining checks.
                        foreach (var check in attr.GetPermissionChecks(delivery, hubPath))
                        {
                            // 🛡️ A hub-level grant never lifts the API-token scope cap (review of
                            // #7585): a capped check falls through to the fold, which applies it.
                            if (hubPermissions != null
                                && ApiTokenScope.AllowsPermission(trustedCaller, check.Permission)
                                && hubPermissions.HasPermission(check.Permission, delivery, userId))
                            {
                                // 🔒 …nor reaches a LOCKED account (AccountLock): a hub rule such as the
                                // User hub's "any signed-in id reads" never asks the fold. Skipped on
                                // this turn only on a DETERMINED unlocked verdict (the steady state);
                                // otherwise held, and decided below as the rule's grant unless the
                                // live lock verdict says locked.
                                if (!AccountLocks.IsLockable(userId)
                                    || hub.ServiceProvider.GetService<AccountLockCatalog>()?.IsLocked(userId) == false)
                                    continue;
                                hubGrantedPendingLock = hubGrantedPendingLock.Add(check);
                            }
                            pendingChecks = pendingChecks.Add(check);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // NOT a swallow: the delivery is refused (next is never invoked) and the
                    // reason is both logged and carried to the caller. It is classified, because
                    // "the gate could not run" is not the same fact as "you are not allowed".
                    //
                    // 🚨 …and "the gate could not run BECAUSE THIS HUB IS GONE" is a third fact
                    // again, which is what issue #2727 is. A delivery routed to a hub that has
                    // since been RECYCLED reaches this pipeline holding the OLD hub's captured
                    // `hub`, whose lifetime scope core#2438 now genuinely closes — so the first
                    // `GetRequiredService` throws ObjectDisposedException and every such delivery
                    // was answered `Unavailable` with a sentence carrying none of the markers the
                    // transient classifiers match (MeshNodeStreamCache.IsTransientOwnerFailure,
                    // RoutingGrain.IsTransientFailure, AreaErrorClassifier.IsTransientHubFailure).
                    // The caller therefore treated a hub that is COMING BACK as a terminal answer
                    // and never re-probed: RecycleSurvivesItsOwnDisposeTest reads null for an
                    // address that is alive one activation later, SilentReadNackTest gets a
                    // non-NACK, and a layout render wedges instead of retrying. Before #2438 the
                    // scope never actually closed, so the same ordering resolved from a zombie
                    // scope and passed — the bug was always here, the leak fix only exposed it.
                    //
                    // So: recognise it, and answer it in the vocabulary the rest of the mesh
                    // already speaks for a recycling address — the SAME wording MessageService's
                    // shutting-down gate uses, markers included ("is shutting down", "the address
                    // may reactivate (recycle / restart)", "Rejecting now"), so the existing
                    // re-probe machinery rides it out and lands on the fresh activation.
                    // Refusal is unchanged: `next` is still never invoked, so nothing is granted.
                    if (IsHubGone(hub, ex))
                    {
                        AnswerGoneHub(hub, delivery, ex, logger);
                        // 🚨 Forwarded, NOT Failed — the SAME shape both sibling branches use, and
                        // for the same reason. The authoritative typed DeliveryFailure has just been
                        // posted; returning a Failed delivery on top of it makes ReportFailure post a
                        // SECOND, unclassified one for the same request (that is what
                        // MessageService.FailureAlreadyReported exists to suppress, and this path has
                        // no marker to carry). Two answers to one correlation is strictly worse than
                        // the misclassification this fix removes.
                        return Observable.Return(delivery.Forwarded());
                    }

                    logger?.LogWarning(ex,
                        "AccessControlPipeline: could not evaluate access for {MessageType} on {Hub} — "
                        + "reporting UNAVAILABLE (retryable), not a denial",
                        delivery.Message.GetType().Name, hub.Address);
                    hub.Post(
                        new DeliveryFailure(delivery)
                        {
                            ErrorType = ErrorType.Unavailable,
                            Message =
                                $"Permission check unavailable on '{hub.Address}' — the access gate could not run, "
                                + $"so no verdict was reached. This is NOT a statement about this user's rights. "
                                + $"Retry shortly. Cause: {ex.GetType().Name}: {ex.Message}"
                        },
                        o => o.ResponseFor(delivery));
                    return Observable.Return(delivery.Forwarded());
                }

                // 🚨 THE GATE DOES NOT SKIP ITSELF. This pipeline exists only to enforce
                // [RequiresPermission]; reaching it with no EffectivePermissionsDelegate means the
                // gate was installed without the evaluator it needs, and the old behaviour —
                // `rlsDisabled ⇒ next.Invoke` — let EVERY permission check through while looking
                // exactly like a mesh where every check passed. That is the "a gate never tests its
                // own inputs" rule (AGENTS.md) in runtime form: an input-shaped condition that
                // silently converts "could not run" into "allowed".
                //
                // In THIS tree the state is unreachable by construction — AddAccessControlPipeline
                // has exactly one caller and it sits in the same expression as AddRowLevelSecurity,
                // so pipeline-installed ⟺ delegate-installed. The branch is for the embedder who
                // wires the pipeline by hand, and for the day that single call site is split.
                //
                // Reported as Unavailable, not Unauthorized, for the reason issue #974 established:
                // no verdict was reached, so claiming the user lacks a permission would be a false
                // and actionable-looking statement. Fail closed, and say honestly why.
                if (rlsDisabled && !unsecuredDeclared)
                {
                    var message =
                        $"Permission check unavailable on '{hub.Address}' — the access control pipeline is "
                        + $"installed but no EffectivePermissionsDelegate is registered, so no verdict can be "
                        + $"reached for {delivery.Message.GetType().Name}. Register one with "
                        + $"AddRowLevelSecurity(), or declare the mesh ungated on purpose with "
                        + $"AllowUnsecuredMesh(reason).";
                    logger?.LogError("AccessControlPipeline: {Message}", message);
                    hub.Post(
                        new DeliveryFailure(delivery)
                        {
                            ErrorType = ErrorType.Unavailable,
                            Message = message
                        },
                        o => o.ResponseFor(delivery));
                    return Observable.Return(delivery.Forwarded());
                }

                if (rlsDisabled || pendingChecks.IsEmpty)
                {
                    // Nothing to evaluate — runs on this turn, unless an earlier delivery from the
                    // SAME sender is still waiting for its verdict: then it queues behind it, or it
                    // would overtake it (#6589, see SenderOrderedRelease).
                    if (!ordered.IsWaiting(senderKey))
                        return next.Invoke(delivery, ct);
                    ordered.Release<EvaluatedCheck?>(senderKey, delivery, Observable.Return<EvaluatedCheck?>(null),
                        _ => next.Invoke(delivery, ct).Subscribe(
                            _ => { },
                            ex => logger?.LogError(ex,
                                "AccessControlPipeline: downstream pipeline faulted for {MessageType} on {Hub}",
                                delivery.Message.GetType().Name, hub.Address)),
                        _ => { },
                        logger);
                    return Observable.Return(delivery.Forwarded());
                }

                // Sync-delivery shape (Doc/Architecture/AsynchronousCalls.md): the
                // pipeline lambda returns delivery.Forwarded() immediately. The
                // reactive chain runs each permission check via the IObservable<bool>
                // surface (.HasPermission), short-circuits on the first decisive
                // outcome, and either posts the rejection response or fires next from
                // inside Subscribe — fire-and-forget for next.Invoke (its Task is not
                // observed by anyone since downstream handlers post their own response).
                // 🚨 Always pass an explicit userId (defaulting to Anonymous)
                // — never the no-arg overload that would read accessService.Context,
                // which can hold stale "system-security" from hub-init's
                // ImpersonateAsSystem scope. See ResolveIdentity's comment.
                var effectiveUserId = userId ?? WellKnownUsers.Anonymous;
                // 🚨 The verdict is evaluated NOW, concurrently with later deliveries — but it is
                // ACTED ON (next invoked, or the refusal posted) in arrival order per sender
                // (#6589). The decision completes off this turn (TakeDecisionOutsideGate hops to
                // the pool), so acting on it the moment it arrived let a sender's later write run
                // its handler before an earlier one: 20 patches posted in order to a node were
                // applied 1,3,2,… and the last one posted did not stay. See SenderOrderedRelease.
                ordered.Release(senderKey, delivery, pendingChecks.ToObservable()
                    // 🚨 CheckPermissionOutcome, NOT CheckPermission + a local .Catch(→false)
                    // — issue #974. The fold is the only party that knows whether it reached a
                    // verdict, so it is the only place that may decide "denied" vs. "could not
                    // determine". It hands back a PermissionCheckOutcome and the tri-state rides
                    // the whole chain to the responder below; nothing downstream re-derives the
                    // difference from a bare false or an exception message.
                    //
                    // What was here before: `.Catch<bool, Exception>(_ => Observable.Return(false))`.
                    // Fail-closed, and a LIE — a faulted fold arrived at the caller as "Access
                    // denied: user 'x' lacks Read permission on 'y'", which is an actionable-looking
                    // sentence that sends a correctly-entitled user to request permissions they
                    // already hold. The replacement is still fail-closed (Undetermined carries
                    // IsGranted=false, so the `!evaluated.Outcome.IsGranted` filter below gates
                    // exactly as before) — it simply stops claiming to know why.
                    //
                    // No Timeout here: the access cache must always be a
                    // reactive Subscribe over the hierarchical union
                    // (self + ancestors) of AccessAssignment streams,
                    // which is already populated synchronously from
                    // IStaticNodeProvider at SecurityService construction.
                    // A 10s wait was a workaround for a wedged cache —
                    // fix the cache, don't ceiling-block here. If the
                    // cache genuinely never emits, that's a framework
                    // bug to surface, not paper over with a deny.
                    .Select(check => (hubGrantedPendingLock.Contains(check)
                            ? AccountLocks.ObserveLocked(hub, effectiveUserId)
                                .Select(locked => locked ? PermissionCheckOutcome.Denied : PermissionCheckOutcome.FromVerdict(true))
                                // A lock register that cannot be read reaches no verdict — fail closed, named.
                                .Catch((Exception ex) => Observable.Return(PermissionCheckOutcome.Undetermined(
                                    $"whether the account '{effectiveUserId}' is locked could not be read ({ex.GetType().Name})")))
                            : hub.CheckPermissionOutcome(check.Path, effectiveUserId, check.Permission))
                        // 🚨 TakeDecisionOutsideGate, NOT a bare Take(1) — issue #899. This is
                        // the BROADEST generator of the Rx lock-order inversion in the repo:
                        // the all-granted branch below invokes `next`, i.e. the ENTIRE
                        // downstream handler for EVERY [RequiresPermission] message. On a warm
                        // permission cache the fold emits synchronously during Subscribe while
                        // holding its CombineLatest gate, so with a bare Take(1) that whole
                        // handler body — storage writes, cache invalidation, the (synchronous,
                        // by contract) change-feed fan-out — ran inside the lock, and two hubs
                        // doing it at once deadlock on {own fold gate, shared synced-query
                        // gate}. The Take(1) is still needed (CheckPermission rides the live
                        // AccessAssignment synced stream and never completes, so Concat below
                        // would never advance); TakeDecisionOutsideGate keeps it and adds the
                        // hop. Placed AFTER the Catch so the fail-closed path leaves the gate
                        // too. Identity is unaffected: the inner UserServiceDeliveryPipeline
                        // re-stamps AccessService.Context from delivery.AccessContext before
                        // the handler body runs, and the pool hop flows ExecutionContext
                        // anyway. See HubPermissionExtensions.TakeDecisionOutsideGate.
                        .TakeDecisionOutsideGate()
                        // 🚨 THE NODE TYPE'S OWN RULE IS THE AUTHORITY, and the raw fold above does
                        // not know it exists — issue #3061. `attr.GetPermissionChecks` yields a RAW
                        // (hubPath, Permission) pair, so this gate demanded Delete on a satellite's
                        // own path while the satellite's registered INodeTypeAccessRule says a
                        // satellite's Delete is Update on its MainNode. #2913 taught
                        // MeshExtensions.CheckDeletePermissionForNode to resolve that rule; it did
                        // not teach the gate, and the gate runs FIRST — so on production a recursive
                        // delete of Edu/Course was refused for all 72 of its `_Activity` satellites
                        // ("lacks Delete permission on 'Edu/Course/_Activity/compile-…'") by a check
                        // the node's own type says should pass, and the orphan could not be removed
                        // through any API. Both seams now go through NodeTypeAccessRuleGate.
                        //
                        // Reached ONLY on a definitive denial, and that ordering is load-bearing in
                        // two directions. It costs nothing on the hot path (a granted SubscribeRequest
                        // never reads a node), and it never turns an UNDETERMINED fold into a rule
                        // question — "we could not check" must stay "we could not check".
                        //
                        // 🚨 …and for a DELETE-shaped message a GRANT is re-decided too, when the node's
                        // type declares a Delete rule. Deleting ordinary content demands Update or Delete
                        // (DeletePermission.RequiredFor), so a scoped Editor passes the standard check on
                        // a node whose own rule demands Delete (a Partition record, a Space) — and a
                        // version-guarded ValidateDeleteRequest would then take the owner's seal without
                        // the rule ever being asked. The rule IS the decision, in both directions; a node
                        // type without one keeps the standard grant unchanged.
                        .SelectMany(outcome => outcome.IsUndetermined
                            ? Observable.Return(outcome)
                            : outcome.IsGranted
                                // System is authorised before any rule, exactly as the delete handler
                                // and RlsNodeValidator do — infrastructure deletion never meets a rule.
                                ? CascadeRootOf(delivery.Message) is not null
                                  && !string.Equals(effectiveUserId, WellKnownUsers.System, StringComparison.Ordinal)
                                    ? ReconsiderThroughNodeTypeRule(
                                        hub, delivery, hubPath, check, effectiveUserId, trustedCaller, logger,
                                        whenNoRule: outcome)
                                    : Observable.Return(outcome)
                                : ReconsiderThroughNodeTypeRule(
                                    hub, delivery, hubPath, check, effectiveUserId, trustedCaller, logger))
                        // 🛡️ The API-token scope cap's TOKEN-RECORD rule, at the one seam every
                        // owner-side write passes (review of #7585). The RLS validator carries the
                        // same rule but is owner-enforced, so the canonical stream.Update never runs it.
                        .SelectMany(outcome => CapScopedTokenRecordWrite(
                            hub, delivery, hubPath, check, trustedCaller, outcome, logger))
                        .Select(outcome => new EvaluatedCheck(check.Path, check.Permission, outcome)))
                    // Concat, not Merge: the checks run ONE AT A TIME, in order — which is what
                    // makes the termination below actually save the remaining evaluations, and
                    // what makes the FIRST decisive outcome (not an arbitrary racing one) the
                    // answer the caller gets.
                    .Concat()
                    // 🚨 TERMINATES at the first decisive outcome — it does not merely ignore the
                    // rest. Where+Take(1) disposes the Concat subscription, so the remaining
                    // inner observables are never subscribed; CheckPermissionOutcome is built
                    // inside Observable.Defer, so "never subscribed" means the fold never runs.
                    // The guard this replaces (a `decided` bool consulted in all three Subscribe
                    // callbacks) suppressed the duplicate POST while letting every remaining check
                    // evaluate anyway. That is work whose result cannot change the answer, spent
                    // at the exact moment the system is least able to afford it: an Undetermined
                    // outcome means a degraded dependency (wedged access cache, unreachable
                    // Postgres, hub mid-disposal), and every superfluous check re-hits it. This
                    // repo has twice watched that shape become the outage — the 429 wedge that
                    // leaked round hubs into a 502, and the NotFound storm that wedged a portal
                    // (Doc/Architecture/ErrorPropagationAndWedges.md). Refusing early is both the
                    // cheaper and the safer answer.
                    .Where(evaluated => !evaluated.Outcome.IsGranted)
                    .Take(1)
                    // Exactly ONE decision emission, by construction: the check that refused the
                    // delivery, or null meaning "every check was granted". The single-decision
                    // invariant is now the SHAPE of the stream rather than a mutable flag three
                    // callbacks have to remember to consult.
                    .Select(evaluated => (EvaluatedCheck?)evaluated)
                    .DefaultIfEmpty(),
                        refusal =>
                        {
                            if (refusal is null)
                            {
                                // All checks passed — invoke next. next is a cold
                                // IObservable now; Subscribe to run the downstream side
                                // effect (the old Task was hot/already-running).
                                // onError is mandatory: a faulted downstream chain would
                                // otherwise vanish unobserved inside the security pipeline.
                                next.Invoke(delivery, ct).Subscribe(
                                    _ => { },
                                    ex => logger?.LogError(ex,
                                        "AccessControlPipeline: downstream pipeline faulted after permission pass for {MessageType} on {Hub}",
                                        delivery.Message.GetType().Name, hub.Address));
                                return;
                            }

                            var effectiveUser = userId ?? "(anonymous)";

                            // 🚨 The tri-state ends HERE, and this is the one place it is allowed
                            // to (issue #974). Everything up to this point carried a
                            // PermissionCheckOutcome; the ANSWER has to go back to the caller as a
                            // DeliveryFailure, which crosses a hub (and, in the Orleans portal, a
                            // SILO) boundary and carries a single flat ErrorType. So the tri-state
                            // is projected onto the bus vocabulary exactly once, at the boundary
                            // that flattens it — never re-derived afterwards from the message text.
                            //
                            //   Denied       → ErrorType.Unauthorized  ("we checked; you may not")
                            //   Undetermined → ErrorType.Unavailable   ("we could not check")
                            //
                            // Both refuse the delivery — the fail-closed behaviour is UNCHANGED
                            // and `next` is not invoked on either leg. What changes is that the
                            // second one stops impersonating the first.
                            // 🚨 THREE outcomes, not two — because "we could not check" has two very
                            // different causes and only one of them is about this mesh being busy.
                            //
                            //   Denied                      → Unauthorized  ("we checked; you may not")
                            //   Undetermined, hub GONE      → ShuttingDown  ("this activation is going away")
                            //   Undetermined, hub healthy   → Unavailable   ("we could not check")
                            //
                            // The middle one is issue #2673, measured. When the owner is recycled
                            // mid-read the fold cannot reach a verdict, and answering that as
                            // Unavailable — with wording no transient classifier matches
                            // (MeshNodeStreamCache.IsTransientOwnerFailure and friends key on
                            // "is shutting down" / "Rejecting now") — makes GetMeshNode take it as
                            // TERMINAL and resolve NULL for a node that exists at an address that
                            // reactivates. Measured shape:
                            //   "Permission check unavailable for user 'Roland' on
                            //    'TestData/reprobe-recovers' (Read) — no verdict was reached"
                            //   → [TEST] recovered in 62 ms: (null)
                            // Answering it in the recycling vocabulary instead makes the caller
                            // re-probe, which is what lands it on the fresh activation.
                            //
                            // Fail-closed is UNCHANGED on every leg: `next` is never invoked here.
                            var (errorType, message) = refusal.Outcome.IsUndetermined
                                ? IsHubGone(hub, refusal.Outcome.UndeterminedReason)
                                    ? (ErrorType.ShuttingDown,
                                        RecyclingRefusal(hub.Address, delivery.Message.GetType().Name,
                                            refusal.Outcome.UndeterminedReason))
                                    : (ErrorType.Unavailable,
                                        $"Permission check unavailable for user '{effectiveUser}' on '{refusal.Path}' "
                                        + $"({refusal.Permission.Describe()}) — no verdict was reached, so this is NOT a statement "
                                        + $"about this user's rights. Retry shortly. Cause: {refusal.Outcome.UndeterminedReason}")
                                : (ErrorType.Unauthorized,
                                    $"Access denied: user '{effectiveUser}' lacks {refusal.Permission.Describe()} permission on '{refusal.Path}'");

                            // Include the triggering message + sender so a denial on a rogue/reserved path
                            // (e.g. 'login') names its caller instead of being an unattributable warning.
                            logger?.LogWarning("AccessControlPipeline: {Message} (triggered by message={MessageType} sender={Sender} hub={Hub})",
                                message, delivery.Message.GetType().Name, delivery.Sender, hub.Address);

                            hub.Post(
                                new DeliveryFailure(delivery)
                                {
                                    ErrorType = errorType,
                                    Message = message
                                },
                                o => o.ResponseFor(delivery));
                        },
                        ex =>
                        {
                            // Reaching here means the fault escaped CheckPermissionOutcome's
                            // classifier — it came from the Rx machinery BETWEEN the folds
                            // (ToObservable / Concat / the TakeDecisionOutsideGate scheduler hop),
                            // not from a fold itself. Same honest answer, same reason: we did not
                            // reach a verdict, so we must not claim one.
                            //
                            // Fail closed: `next` is NOT invoked (a fall-through would hang the
                            // caller, because downstream handlers assume a check already happened).
                            // But the refusal is reported as Unavailable, not Unauthorized — the
                            // old "Access denied: permission check failed for user 'x'" told an
                            // entitled user to go ask for permissions they already had.
                            var effectiveUser = userId ?? "(anonymous)";
                            var message =
                                $"Permission check unavailable for user '{effectiveUser}' on '{hubPath}' — the check "
                                + $"itself failed, so no verdict was reached. This is NOT a statement about this "
                                + $"user's rights. Retry shortly. Cause: {ex.GetType().Name}: {ex.Message}";
                            logger?.LogWarning(ex, "AccessControlPipeline: {Message}", message);

                            hub.Post(
                                new DeliveryFailure(delivery)
                                {
                                    ErrorType = ErrorType.Unavailable,
                                    Message = message
                                },
                                o => o.ResponseFor(delivery));
                        },
                        logger);

                return Observable.Return(delivery.Forwarded());
            });
        });

    /// <summary>
    /// Answers a delivery whose access gate could not run because <paramref name="hub"/> is GONE
    /// (<see cref="IsHubGone(IMessageHub, Exception)"/>): the recycling refusal,
    /// <see cref="ErrorType.ShuttingDown"/>, so the caller re-probes the fresh activation.
    ///
    /// <para>🚨 Posted through this hub's own <c>Post</c>, UNCONDITIONALLY — the same carrier
    /// <see cref="AnswerReleasedAtTeardown"/> uses, for the same reason (#8958). This used to post
    /// through the PARENT and only while the parent was below
    /// <see cref="MessageHubRunLevel.DisposeHostedHubs"/>, skipping the answer altogether during a
    /// whole-tree teardown on the ground that "nobody is waiting anyway" — the #2778 assumption
    /// #3303/#4023 removed elsewhere, and false here too: a sibling that is
    /// <see cref="MessageHubRunLevel.Quiescing"/> waits for exactly this answer and pays its whole
    /// quiesce budget without it. Past <c>DisposeHostedHubs</c> the post layer itself carries a
    /// correlated answer — through a live parent, else in-process to a requester still Quiescing
    /// (<c>MessageService.PostImplGeneric</c>, #4072) — so choosing a carrier here could only drop
    /// one. Pinned by <c>GoneHubRefusalReachesAQuiescingRequesterTest</c>.</para>
    /// </summary>
    internal static void AnswerGoneHub(IMessageHub hub, IMessageDelivery delivery, Exception error, ILogger? logger)
    {
        var messageType = delivery.Message.GetType().Name;
        logger?.LogDebug(error,
            "AccessControlPipeline: {MessageType} reached {Hub} after that hub was disposed — "
            + "NACKing as SHUTTING DOWN so the caller re-probes the fresh activation, "
            + "not as a permission verdict",
            messageType, hub.Address);
        var failure = new DeliveryFailure(delivery)
        {
            ErrorType = ErrorType.ShuttingDown,
            Message = RecyclingRefusal(hub.Address, messageType, error)
        };
        try
        {
            hub.Post(failure, o => o.ResponseFor(delivery));
        }
        catch (Exception postError)
        {
            // A hub whose scope closed BEFORE it reached DisposeHostedHubs still runs the post
            // pipeline, which resolves from that scope and throws. Any throw here leaves the
            // answer unposted, so the parent is the carrier left — the route this branch took
            // before #8958, kept for exactly this window. Nothing propagates: this runs inside
            // the gate's own failure branch, and a throw would only cost the caller its answer.
            var parent = hub.Configuration.ParentHub;
            if (parent is not null && parent.RunLevel < MessageHubRunLevel.DisposeHostedHubs)
            {
                logger?.LogDebug(postError,
                    "AccessControlPipeline: {Hub} could not post its own refusal of {MessageType}; "
                    + "answering through the parent {Parent}",
                    hub.Address, messageType, parent.Address);
                try
                {
                    parent.Post(failure, o => o.ResponseFor(delivery));
                }
                catch (Exception parentError)
                {
                    logger?.LogWarning(parentError,
                        "AccessControlPipeline: the parent {Parent} of {Hub} could not carry the refusal of "
                        + "{MessageType} (id={DeliveryId}) either — the refusal is DROPPED",
                        parent.Address, hub.Address, messageType, delivery.Id);
                }
            }
            else
            {
                logger?.LogWarning(postError,
                    "AccessControlPipeline: {Hub} could not post its own refusal of {MessageType} "
                    + "(id={DeliveryId}) and no live parent can carry it (parent={Parent} at {ParentRunLevel}) — "
                    + "the refusal is DROPPED; the requester learns of it only from its own budget",
                    hub.Address, messageType, delivery.Id, parent?.Address, parent?.RunLevel);
            }
        }
    }

    /// <summary>
    /// Answers a gated delivery whose permission verdict this hub's disposal released before it was
    /// acted on. A hub going down for a recycle answers the recycling NACK
    /// (<see cref="ErrorType.ShuttingDown"/>, wording matched as transient by every re-probe
    /// classifier), so the caller asks the fresh activation instead of waiting out its budget. A hub
    /// going down because its NODE WAS DELETED answers the authoritative
    /// <see cref="ErrorType.NotFound"/> with <see cref="DeliveryFailure.NodeAbsent"/> and
    /// <see cref="DeletedAddressNack"/>'s wording — the same fork <c>MessageService.NackThroughParent</c>
    /// takes — because "retry" is a lie for an address that will not reactivate (#1029).
    ///
    /// <para>Posted through this hub's own Post, unconditionally: past
    /// <see cref="MessageHubRunLevel.DisposeHostedHubs"/> the post layer itself carries a correlated
    /// answer — through a live parent, else in-process to a requester still Quiescing on it
    /// (<c>MessageService.PostImplGeneric</c>) — so choosing a carrier here could only drop one.</para>
    /// </summary>
    private static void AnswerReleasedAtTeardown(
        IMessageHub hub, IMessageDelivery delivery, IAddressTombstones? tombstones, ILogger? logger)
    {
        var messageType = delivery.Message.GetType().Name;
        var deleted = IsDeleted(tombstones, hub.Address.Path, logger);
        logger?.LogDebug(
            "AccessControlPipeline: {MessageType} (id={DeliveryId}) on {Hub} was still waiting for its "
            + "permission verdict when the hub was disposed — NACKing as {ErrorType}",
            messageType, delivery.Id, hub.Address, deleted ? ErrorType.NotFound : ErrorType.ShuttingDown);
        hub.Post(
            deleted
                ? new DeliveryFailure(delivery)
                {
                    ErrorType = ErrorType.NotFound,
                    Message = DeletedAddressNack.Message(hub.Address.Path),
                    NodeAbsent = true
                }
                : new DeliveryFailure(delivery)
                {
                    ErrorType = ErrorType.ShuttingDown,
                    Message = RecyclingRefusal(hub.Address, messageType,
                        "the hub was disposed before the permission verdict for this delivery was acted on")
                },
            o => o.ResponseFor(delivery));
    }

    /// <summary>
    /// Whether <paramref name="path"/> carries a live delete tombstone. A mesh without one (bare
    /// messaging fixtures) or a lookup that faults mid-teardown reads as "not deleted" — the
    /// transient classification — and never costs the sender its answer.
    /// </summary>
    private static bool IsDeleted(IAddressTombstones? tombstones, string path, ILogger? logger)
    {
        try
        {
            return tombstones?.IsDeleted(path) ?? false;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex,
                "AccessControlPipeline: could not read the delete tombstone for {Path} — classifying as transient",
                path);
            return false;
        }
    }

    /// <summary>
    /// 🚨 <b>Per-sender FIFO for gated deliveries (#6589).</b> A <see cref="RequiresPermissionAttribute"/>
    /// delivery is not handled on the turn that received it: the pipeline returns at once and the
    /// handler runs when the permission verdict arrives, which is OFF the turn — the decision hops to
    /// the pool (<c>TakeDecisionOutsideGate</c>, #899), and a cold permission cache answers later
    /// still. Acted on as each verdict arrived, two writes from one sender raced to their handlers,
    /// and the second could commit first: measured on a freshly activated node, 20 patches posted
    /// in order were applied <c>1,3,2,4,…</c> and <c>…,16,15,19,17,18,20</c>, so "the last write
    /// posted is the value that stays" failed under CI load.
    ///
    /// <para>The verdicts are still EVALUATED concurrently and as early as before — only the ACTING
    /// on them (invoking <c>next</c>, or posting the refusal) is released in the order the deliveries
    /// reached this hub, per sender: the ordering an actor guarantees between one sender and one
    /// receiver. It is deliberately per SENDER, not per hub: a verdict that itself needs a reply from
    /// this hub (the node-type rule reading the node, an access-cache refresh) arrives from another
    /// sender, so it can never queue behind the delivery that waits for it. The hub's turn is not
    /// held either way — the sync-delivery shape is unchanged.</para>
    ///
    /// <para>Each lane is created on demand and retires when it drains, so an idle hub keeps no
    /// state per sender.</para>
    /// </summary>
    private sealed class SenderOrderedRelease
    {
        private readonly ConcurrentDictionary<string, Lane> lanes = new(StringComparer.Ordinal);
        private readonly IMessageHub hub;
        private CompositeDisposable? connections;
        private IAddressTombstones? tombstones;

        /// <summary>Creates the per-hub release whose in-flight verdict connections <paramref name="hub"/> owns.</summary>
        public SenderOrderedRelease(IMessageHub hub) => this.hub = hub;

        /// <summary>
        /// The owner of every verdict connection: one <see cref="CompositeDisposable"/> registered with
        /// the hub, so the hub's disposal releases a verdict that never terminates instead of leaving it
        /// subscribed (and the delivery it captures retained) past the hub. Registered on first use —
        /// on a delivery, when the hub is fully built — never at pipeline registration, which runs
        /// inside the hub's own construction.
        /// </summary>
        private CompositeDisposable Connections()
        {
            var existing = Volatile.Read(ref connections);
            if (existing is not null)
                return existing;
            // The delete tombstone answers a released delivery at TEARDOWN, when this hub's own
            // scope may already be gone — so it is resolved here, on first use while the hub is
            // live. It is a mesh singleton (optional: bare messaging fixtures register none).
            Volatile.Write(ref tombstones, hub.ServiceProvider.GetService<IAddressTombstones>());
            var created = new CompositeDisposable();
            var winner = Interlocked.CompareExchange(ref connections, created, null);
            if (winner is not null)
                return winner;
            hub.RegisterForDisposal(created);
            return created;
        }

        /// <summary>The ordering key of a delivery: its sender.</summary>
        public static string KeyOf(IMessageDelivery delivery) => delivery.Sender?.ToString() ?? string.Empty;

        /// <summary>True while an earlier delivery from <paramref name="key"/> still waits for its release.</summary>
        public bool IsWaiting(string key) => lanes.TryGetValue(key, out var lane) && lane.IsWaiting;

        /// <summary>
        /// Starts evaluating <paramref name="decision"/> now and acts on its single answer — through
        /// <paramref name="onDecision"/>, or <paramref name="onFault"/> — only after every earlier
        /// release for <paramref name="key"/> has been acted on.
        /// </summary>
        public void Release<T>(
            string key, IMessageDelivery delivery, IObservable<T> decision,
            Action<T> onDecision, Action<Exception> onFault, ILogger? logger)
        {
            // Hot from here: the verdict is computed concurrently with everything queued ahead.
            var verdict = decision.Take(1).Replay(1);
            var owner = Connections();

            // 🚨 EVERY gated delivery is answered exactly once — including the one whose verdict the
            // hub's disposal RELEASED before it was acted on. Disposing `owner` (the hub's ShutDown
            // phase) unsubscribes the verdict from its upstream and emits NOTHING to the release
            // below, so without this the delivery got no handler, no refusal and no NACK: the sender
            // waited out its whole budget. Measured: RecycleNode's own read reached the activity hub
            // it had just asked to dispose (still Started, so it was admitted), its Read verdict was
            // in flight off the turn when the teardown released it, and GetMeshNode timed out after
            // 60 s with `ROUTED onTarget=True state=Submitted` and nothing after it
            // (ActivityActionReferenceDurabilityTest). The answer is the recycling NACK — the
            // address is coming back, so the caller re-probes and lands on the fresh activation.
            // `settled` makes it exactly one answer: whichever of {acted on, released} comes first.
            var settled = 0;
            var abandon = Disposable.Create(() =>
            {
                if (Interlocked.Exchange(ref settled, 1) != 0)
                    return;
                try { AnswerReleasedAtTeardown(hub, delivery, Volatile.Read(ref tombstones), logger); }
                catch (Exception ex)
                {
                    logger?.LogError(ex, "AccessControlPipeline: answering a delivery released at teardown threw");
                }
            });
            // An owner already disposed runs `abandon` on the spot: the delivery is answered now.
            owner.Add(abandon);
            verdict.ConnectOwnedBy(owner);

            bool Claim()
            {
                if (Interlocked.Exchange(ref settled, 1) != 0)
                    return false;
                // Settled — drop the teardown answer; `Remove` disposes it, which is now a no-op.
                owner.Remove(abandon);
                return true;
            }

            var release = Observable.Create<System.Reactive.Unit>(observer => verdict.Subscribe(
                value =>
                {
                    if (!Claim())
                        return;
                    try { onDecision(value); }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "AccessControlPipeline: acting on a permission verdict threw");
                    }
                },
                ex =>
                {
                    if (Claim())
                    {
                        try { onFault(ex); }
                        catch (Exception inner)
                        {
                            logger?.LogError(inner, "AccessControlPipeline: answering a failed permission check threw");
                        }
                    }
                    observer.OnCompleted();
                },
                observer.OnCompleted));

            while (true)
            {
                var lane = lanes.GetOrAdd(key, _ => new Lane(this, key, logger));
                if (lane.TryEnqueue(release))
                    return;
                // The lane drained and retired between GetOrAdd and the enqueue — take a fresh one.
                lanes.TryRemove(new KeyValuePair<string, Lane>(key, lane));
            }
        }

        /// <summary>
        /// One sender's queue: a <see cref="System.Reactive.Subjects.Subject{T}"/> drained by
        /// <c>Concat</c>, so a release starts only once the one ahead of it has completed (the
        /// sanctioned serialization shape). Retires itself when the backlog drains.
        /// </summary>
        private sealed class Lane
        {
            private readonly SenderOrderedRelease owner;
            private readonly string key;
            private readonly System.Reactive.Subjects.Subject<IObservable<System.Reactive.Unit>> inbox = new();
            private readonly Lock gate = new();
            private int pending;
            private bool completed;

            public Lane(SenderOrderedRelease owner, string key, ILogger? logger)
            {
                this.owner = owner;
                this.key = key;
                inbox.Concat().Subscribe(
                    _ => { },
                    ex => logger?.LogError(ex, "AccessControlPipeline: ordered release lane for {Sender} faulted", key));
            }

            public bool IsWaiting
            {
                get { lock (gate) return !completed && pending > 0; }
            }

            public bool TryEnqueue(IObservable<System.Reactive.Unit> release)
            {
                lock (gate)
                {
                    if (completed)
                        return false;
                    pending++;
                    inbox.OnNext(release.Finally(Done));
                    return true;
                }
            }

            private void Done()
            {
                lock (gate)
                {
                    if (completed || --pending > 0)
                        return;
                    completed = true;
                    inbox.OnCompleted();
                }
                owner.lanes.TryRemove(new KeyValuePair<string, Lane>(key, this));
            }
        }
    }

    /// <summary>
    /// Sync handler for <see cref="GetPermissionRequest"/>. The hub always
    /// evaluates permissions on its OWN path (<c>hub.Address.ToString()</c>) —
    /// the request never carries a path; routing decides which hub responds.
    /// Resolves the per-hub scoped <c>SecurityService</c> and replies
    /// via Subscribe — no await, no scope juggling at the caller site.
    /// </summary>
    internal static IMessageDelivery HandleGetPermission(IMessageHub hub, IMessageDelivery<GetPermissionRequest> request)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.GetPermission");
        var ownPath = hub.Address.ToString();
        logger?.LogDebug("[GP] enter hub={Hub}", ownPath);

        if (hub.Configuration.Get<EffectivePermissionsDelegate>() is null)
        {
            logger?.LogDebug("[GP] RLS not enabled → posting None");
            hub.Post(new GetPermissionResponse(Permission.None), o => o.ResponseFor(request));
            return request.Processed();
        }

        // Resolve the originating user explicitly via the same ResolveIdentity
        // path the pre-handler permission pipeline uses — NEVER the no-arg
        // GetEffectivePermissions(ownPath), which falls back to
        // accessService.Context. That AsyncLocal at handler-entry holds
        // "system-security" from SecurityService's bootstrap-time
        // ImpersonateAsSystem scope (it leaks past the using-block because the
        // bootstrap action-block thread captured the context at construction).
        // Trusting it returned Permission.All for every caller — including
        // anonymous deliveries — and silently turned every GetPermission
        // probe into a System-level reply.
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        var userId = ResolveIdentity(request, accessService) ?? WellKnownUsers.Anonymous;

        // 🚨 EVERY terminal answers — #1362/#1364's rule, applied here too (#1446). The fold can
        // complete WITHOUT emitting (an empty static seed plus an `enriched` leg that completes
        // having produced nothing), and a Subscribe with no completion arm discards that terminal
        // silently: the request is then owed a reply that nobody will ever post, and the caller
        // learns about it only when its own RequestTimeout fires — naming the caller's impatience
        // rather than the fold that produced nothing. DefaultIfEmpty turns "completed with no
        // verdict" into an explicit one, so all three arms lead to exactly one Post.
        hub.GetEffectivePermissions(ownPath, userId)
            .Take(1)
            .Select(perms => (Permission?)perms)
            .DefaultIfEmpty(null)
            .Subscribe(perms =>
            {
                if (perms is null)
                    logger?.LogWarning(
                        "[GP] the permission fold for hub={Hub} user={User} COMPLETED without a "
                        + "verdict — answering None rather than leaving the request unanswered",
                        ownPath, userId);
                else
                    logger?.LogDebug("[GP] reply hub={Hub} user={User} perms={Perms}", ownPath, userId, perms);
                hub.Post(new GetPermissionResponse(perms ?? Permission.None), o => o.ResponseFor(request));
            },
            ex =>
            {
                logger?.LogWarning(ex, "[GP] stream error hub={Hub}", ownPath);
                hub.Post(new GetPermissionResponse(Permission.None), o => o.ResponseFor(request));
            });

        return request.Processed();
    }

    /// <summary>
    /// Resolves the user identity from sources in priority order:
    /// 1. delivery.AccessContext — stamped by the sender's PostPipeline (source of truth)
    /// 2. SubscribeRequest.Identity — explicit identity on the subscription (survives Orleans routing)
    /// 3. accessService.CircuitContext — Blazor circuit (monolith only)
    ///
    /// 🚨 NOT consulted: accessService.Context (the AsyncLocal). This pipeline
    /// runs BEFORE UserServiceDeliveryPipeline (pipelines compose outside-in
    /// via Aggregate), so the AsyncLocal at this point reflects whatever was
    /// on the action-block thread when the hub initialized — typically
    /// "system-security" because SecurityService ran under
    /// `using ImpersonateAsSystem()` during its bootstrap. Trusting that
    /// value gave Anonymous deliveries System-level permissions on every
    /// hub whose SecurityService had initialized (symptom 2026-05-22:
    /// UserHubAccessTest.AnonymousUser_CannotReadUserHub passed an
    /// anonymous GetDataRequest because ResolveIdentity returned
    /// "system-security" and System has Permission.All).
    /// </summary>
    private static string? ResolveIdentity(IMessageDelivery delivery, AccessService accessService)
    {
        // 1. Delivery AccessContext (source of truth from sender)
        var userId = delivery.AccessContext?.ObjectId;
        if (!string.IsNullOrEmpty(userId))
            return userId;

        // 2. Explicit identity on SubscribeRequest (survives Orleans serialization)
        if (delivery.Message is SubscribeRequest sub && !string.IsNullOrEmpty(sub.Identity))
            return sub.Identity;

        // 3. Blazor circuit context (monolith only — set per-circuit-activity,
        //    not contaminated by hub-init impersonations).
        return accessService.CircuitContext?.ObjectId;
    }

    /// <summary>
    /// The trusted CONTEXT behind <see cref="ResolveIdentity"/>'s answer, taken from the same sources in
    /// the same order — the delivery's own context, or the Blazor circuit's — and returned WHOLE, so
    /// its flags (<see cref="AccessContext.IsVirtual"/>, <see cref="AccessContext.IsApiToken"/>) reach a
    /// declared point read intact. Null when the identity is carried only as a string
    /// (<c>SubscribeRequest.Identity</c>, whose flags are unknown) or when there is none: a declared
    /// point read then admits nothing. Never the ambient <see cref="AccessService.Context"/>.
    /// </summary>
    /// <param name="delivery">The delivery being gated.</param>
    /// <param name="accessService">The receiving hub's access service (its CIRCUIT context only — never its ambient one).</param>
    public static AccessContext? ResolveCaller(IMessageDelivery delivery, AccessService accessService)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(accessService);
        if (!string.IsNullOrEmpty(delivery.AccessContext?.ObjectId))
            return delivery.AccessContext;
        if (delivery.Message is SubscribeRequest sub && !string.IsNullOrEmpty(sub.Identity))
            return null;
        return string.IsNullOrEmpty(accessService.CircuitContext?.ObjectId) ? null : accessService.CircuitContext;
    }

    private static RequiresPermissionAttribute? GetAttribute(Type messageType)
        => AttributeCache.GetOrAdd(messageType, static type =>
            type.GetCustomAttribute<RequiresPermissionAttribute>(inherit: true));
}
