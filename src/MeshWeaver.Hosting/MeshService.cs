using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting;

/// <summary>
/// Scoped IMeshService implementation.
/// Writes go through hub messaging (<c>hub.Observe(request, …)</c>) — no direct persistence dependency.
/// Reads go through MeshQuery (aggregated query providers).
/// Identity is captured from AccessService and stamped on each delivery.
///
/// The CRUD observables use <c>Observable.Defer(...)</c> over <c>hub.Observe(request, …)</c>,
/// composing outcomes with <c>.SelectMany</c> and surfacing handler rejection / routing
/// <see cref="DeliveryFailure"/> as <c>Observable.Throw</c>.
/// <b>Never <see cref="Observable.FromAsync(System.Func{System.Threading.Tasks.Task})"/></b>
/// (forbidden outside <c>IoPool</c>: it runs the prologue on the subscribing thread and bounds
/// nothing), and <b>never Task return types</b> on the public surface.
/// See <c>Doc/Architecture/AsynchronousCalls</c>.
///
/// <para>🚨 <b>Boundedness here comes from the HUB, per leg — this class adds no ceiling of its
/// own, deliberately.</b> Every write below is a <c>hub.Observe(request, …)</c>, and
/// <c>MessageHub.Observe</c> applies the hub's <c>RequestTimeout</c> (default 60 s, set with
/// <c>WithRequestTimeout</c>) to its own response subject: a lost, misrouted or never-answered
/// request surfaces as a named <see cref="TimeoutException"/>, a routing failure as a
/// <see cref="DeliveryFailure"/>. The DELETE path is additionally bounded by
/// <see cref="MeshOperationOptions.Timeout"/> — applied SERVER-side by
/// <c>MeshExtensions.HandleDeleteNodeRequest</c>, which owns the fan-out it is bounding.</para>
///
/// <para>🚨 This class used to CLAIM a second, client-side ceiling — "each call is bounded by
/// MeshOperationOptions.Timeout … never a hang" — that nothing applied: <c>OpTimeout</c> was
/// declared here and never read, and <c>Doc/Architecture/AsynchronousCalls</c> told authors to
/// write <c>.Timeout(OpTimeout)</c> on this surface as if it were already the rule. #1270 deleted
/// the dead property and the false claim rather than switching the ceiling ON, and the reason is
/// worth keeping: <b>a client-side ceiling makes the CALLER abandon a write that is still
/// running.</b> It cancels nothing — the create is mid-flight in the mesh — so the operation's
/// continuation outlives the caller's DI scope and resolves services from it after disposal. Tried
/// on this PR's first CI run and it did exactly that: <c>[FATAL ERROR]
/// System.ObjectDisposedException : Instances cannot be resolved … from this LifetimeScope</c> on a
/// thread-pool thread, killing a test host that had reported 90/90 passing. A bound whose own
/// failure mode is an unhandled exception in someone else's scope is not an improvement over no
/// bound; making abandonment safe is a separate, larger change. Bound a mesh operation with the
/// hub's <c>RequestTimeout</c>, which is enforced where the request actually lives.</para>
/// </summary>
internal sealed class MeshService(
    IEnumerable<IMeshQueryProvider> providers,
    IMessageHub hub)
    : IMeshService
{
    private readonly MeshQuery _query = new(providers, hub);

    /// <summary>
    /// The mesh hub address where CRUD handlers (CreateNode, UpdateNode, DeleteNode) are registered.
    /// MUST walk up to the root mesh hub via <see cref="MeshExtensions.GetMeshHub"/> — the previous
    /// `hub.Address` shortcut assumed MeshService was only ever instantiated on the mesh hub itself,
    /// but the Scoped DI registration (PersistenceExtensions.AddCoreAndWrapperServices) gives every
    /// child hub (Blazor circuit, MCP child hub, kernel hub, …) its own scoped instance with that
    /// child's `IMessageHub`. From a child hub, `hub.Address` returns the child — UpdateNodeRequest
    /// then targets the child, which has no handler → "No handler found for message type
    /// UpdateNodeRequest" (prod 2026-05-23 broke every MCP write). Walking ParentHub up to the mesh
    /// root is the documented contract — see <see cref="MeshExtensions.GetMeshHub"/>'s comment.
    ///
    /// Cached on first access: the parent chain is stable for the lifetime of this scoped service,
    /// and GetMeshHub walks ParentHub on every call, so caching avoids the walk per CRUD request.
    /// </summary>
    private Address? _nodeOperationTarget;
    private Address NodeOperationTarget => _nodeOperationTarget ??= hub.NodeOperationTarget();

    /// <summary>
    /// The hub the node-operation request is POSTED FROM (and whose action block observes the
    /// response). Normally the caller's own hub — but when that hub is the ROOT MESH HUB it is the
    /// mesh's ROUTER, and the router must be neither end of a delivery: a request posted there
    /// reaches its handler stamped <c>Sender = mesh/{id}</c>, which is exactly what the
    /// <c>ROUTER_TRAFFIC</c> detector reports. Issuing on the dedicated node-operation execution
    /// hub instead keeps request AND response entirely off the router (both ends are that hub, so
    /// the post is local and never routed at all).
    ///
    /// <para>Identity is unaffected: <see cref="ConfigurePost"/> stamps the caller's captured
    /// <c>AccessContext</c> on the delivery explicitly, and the <c>CreatedBy</c>/<c>DeletedBy</c>/
    /// <c>RequestedBy</c> fields carry it in the request itself — neither depends on which hub the
    /// post originates from.</para>
    ///
    /// <para>Cached alongside <see cref="_nodeOperationTarget"/>: the parent chain is stable for
    /// this scoped service's lifetime. 🚨 <b>The HUB is not</b> — see
    /// <see cref="IssuingHub"/>. The ADDRESS is what is stable, which is why
    /// <see cref="_nodeOperationTarget"/> may be cached outright and this may not.</para>
    /// </summary>
    private IMessageHub? _issuingHub;

    /// <summary>
    /// 🚨 <b>A cached hub REFERENCE has to be revalidated; a cached ADDRESS does not.</b> The
    /// previous form was <c>_issuingHub ??= hub.NodeOperationIssuingHub()</c>, which pins one
    /// activation of <c>portal/nodeops-{meshId}</c> for this service's whole lifetime. That hub can
    /// die underneath it — a routed <c>DisposeRequest</c>, a recycle, a teardown that wedges — and
    /// a hub past <c>Started</c> can serve nothing: its intake refuses every delivery and a direct
    /// <c>Observe(...)</c> faults. Every node operation this service issues from then on is
    /// answered <i>"hub … is shutting down"</i>, for as long as the service lives, with nothing
    /// that recovers it short of a process restart.
    ///
    /// <para><b>It is NOT reached by the registry's retire-and-replace</b> (Systemorph/MeshWeaver#5136).
    /// That takes a hub at <c>RunLevel &gt;= ShutDown</c> out from under its ADDRESS so the next
    /// LOOKUP mints a successor — it cannot reach a reference somebody has already put in a field.
    /// Revalidating here is the other half of the same repair, and it is where a cached reference
    /// belongs: at the read, once, O(1).</para>
    ///
    /// <para><b>Why the predicate is "winding down" and not "dead".</b> Below <c>ShutDown</c> the
    /// re-ask deliberately resolves the SAME hub — the registry answers an existing-hub lookup with
    /// it, by design, because it is still draining work it accepted and a successor there would put
    /// two activations on one address. The caller then gets the documented transient
    /// <c>ShuttingDown</c> NACK it is meant to re-ask on, exactly as before. At or past
    /// <c>ShutDown</c> the same call gets the successor. So this changes nothing in the window where
    /// the old reference was still correct, and only differs where it had become unusable.</para>
    ///
    /// <para>This is not a retry and not a watchdog: nothing re-posts, nothing polls, and a caller
    /// that hits the transient NACK is answered by the existing protocol.</para>
    ///
    /// <para>🚨 The seam call stays INSIDE this expression, and that is load-bearing rather than
    /// stylistic: <c>RouterAsNodeOperationOriginRatchetGuard</c> reads a post's receiver as
    /// off-router by binding the receiver's NAME to a seam call it can see in the same file, and it
    /// does not follow a method call. Hiding the resolve behind a helper method took all five of
    /// this class's posts out of the compliant set and reported them as new router-origin sites —
    /// a false positive, but one that would have been "fixed" by widening the guard.</para>
    /// </summary>
    private IMessageHub IssuingHub => _issuingHub = UsableIssuingHub ?? hub.NodeOperationIssuingHub();

    /// <summary>
    /// The cached issuing hub while it can still serve, otherwise <c>null</c> so
    /// <see cref="IssuingHub"/> resolves again. <c>RunLevel &gt; Started</c> covers the phased
    /// shutdown; <c>IsDisposing</c> covers the window where <c>Dispose()</c> has been entered and
    /// the run level has not advanced yet — the same pair the data layer's own winding-down
    /// predicate uses. A hub at <c>Starting</c> is deliberately NOT winding down.
    /// </summary>
    private IMessageHub? UsableIssuingHub =>
        _issuingHub is { IsDisposing: false, RunLevel: <= MessageHubRunLevel.Started } cached
            ? cached
            : null;

    // 🗑️ `OpTimeout` lived here, declared and never read (#1270). It is gone rather than wired up
    // — see the class remarks for why a client-side ceiling on these writes is the wrong repair.

    private AccessContext? CaptureContext()
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        return accessService?.Context ?? accessService?.CircuitContext;
    }

    private PostOptions ConfigurePost(PostOptions o, AccessContext? captured)
    {
        o = o.WithTarget(NodeOperationTarget);
        return captured != null ? o.WithAccessContext(captured) : o;
    }

    /// <summary>
    /// Targets the node's own hub directly (not the mesh hub). The handler runs there with
    /// the node's OWN workspace available for reactive reads via <c>GetStream&lt;MeshNode&gt;</c> —
    /// no persistence fallback, no <c>Observable.FromAsync</c> wrapping of blocking async calls.
    /// </summary>
    private PostOptions ConfigurePostToNode(PostOptions o, string path, AccessContext? captured)
    {
        o = o.WithTarget(new Address(path));
        return captured != null ? o.WithAccessContext(captured) : o;
    }

    // === Node CRUD via messaging ===

    // Public CRUD observables are wrapped in Observable.Defer so the underlying
    // hub.Observe(request, options) — which posts immediately on call — only fires
    // when the consumer subscribes. Without this, a chain like
    //   GetMeshNode(target).SelectMany(existing => existing != null
    //                                   ? Observable.Return(0)
    //                                   : nodeFactory.CreateNode(node).Select(_ => 1))
    // would post the create request the moment the observable is *constructed*,
    // racing the existence check and corrupting the conditional logic.
    public IObservable<MeshNode> CreateNode(MeshNode node)
    {
        // 🚨 Capture the caller's identity EAGERLY — at the call site, where the
        // ImpersonateAsSystem / user AsyncLocal is still correct — and pin it onto the
        // request as CreatedBy. A request FIELD survives the cross-hub post AND a Subscribe
        // that lands on an emission thread (PG/remote-stream) where the AsyncLocal is gone;
        // the ambient context does not (CaptureContext inside the Defer below reads it at
        // Subscribe, which is exactly when it's lost). The owner's RlsNodeValidator reads
        // CreatedBy first, so a System write authorises against a read-only-_Policy partition.
        // (prod 2026-06-18: System compile/import writes posted as Anonymous → the Doc/_Policy
        // Create=false cap denied them → activities never landed → phantom-path NotFound storm.)
        var captured = CaptureContext();
        // The copy this create is part of, if any — ambient while the copy composes it (#10467).
        var copyGroup = CopyCreates.CurrentId;
        return RequireSubscribe(Observable.Defer(() =>
        {
            var request = new CreateNodeRequest(node) { CopyGroup = copyGroup };
            if (string.IsNullOrEmpty(request.CreatedBy)
                && captured?.ObjectId is { Length: > 0 } callerId)
                request = request with { CreatedBy = callerId };
            return IssuingHub.Observe(request, o => ConfigurePost(o, captured))
                .SelectMany(d =>
                {
                    var r = d.Message;
                    if (r.Success && r.Node != null)
                        return Observable.Return(r.Node);
                    // Typed reason preserved on Exception.Data — see NodeCreationFailure.
                    return Observable.Throw<MeshNode>(r.ToException(node.Path));
                });
        }).CarryAccessContext(hub.ServiceProvider), $"{nameof(CreateNode)}(path='{node.Path}')");
    }

    public IObservable<CreateNodesResponse> CreateNodes(IReadOnlyCollection<MeshNode> nodes)
    {
        // Same eager identity capture as CreateNode — see the 🚨 note there: the request FIELD
        // survives the cross-hub post and an emission-thread Subscribe; the ambient context does not.
        var captured = CaptureContext();
        return RequireSubscribe(Observable.Defer(() =>
        {
            var request = new CreateNodesRequest(nodes as ImmutableList<MeshNode> ?? nodes.ToImmutableList());
            if (string.IsNullOrEmpty(request.CreatedBy)
                && captured?.ObjectId is { Length: > 0 } callerId)
                request = request with { CreatedBy = callerId };
            return IssuingHub.Observe(request, o => ConfigurePost(o, captured))
                .SelectMany(d =>
                {
                    var r = d.Message;
                    if (r.Success)
                        return Observable.Return(r);
                    // ONE mapping for both create verbs — see NodeCreationFailure. The copy that
                    // used to live here dropped the typed reason AND (once #4507 gave the bulk leg
                    // a transcript) the localizable refusal, so a bulk caller on the sanctioned
                    // surface could neither classify the failure nor show it in the viewer's
                    // language, unlike the singular one.
                    return Observable.Throw<CreateNodesResponse>(r.ToException());
                });
        }).CarryAccessContext(hub.ServiceProvider), $"{nameof(CreateNodes)}({nodes.Count} nodes)");
    }

    public IObservable<MeshNode> UpdateNode(MeshNode node)
        // Canonical write via the mesh-node stream (UpdateNodeRequest retired). The
        // NodeUpdatePipeline restores the deleted handler's client-side pre-checks —
        // existence (→ InvalidOperationException "Node not found") and app-integrity
        // INodeValidators (→ UnauthorizedAccessException) — then issues stream.Update.
        // RLS on the patch is enforced authoritatively by the owning hub's
        // [RequiresPermission(Update)] pipeline and surfaced by UpdateRemote as
        // UnauthorizedAccessException; the owner re-stamps auditing and persists durably
        // (the PatchDataResponse acks off the storage flush, so a subsequent read sees the
        // write). Observable.Defer keeps the write cold so it fires on Subscribe.
        => RequireSubscribe(Observable.Defer(() => NodeUpdatePipeline.UpdateWithValidation(hub, node))
            .CarryAccessContext(hub.ServiceProvider), $"{nameof(UpdateNode)}(path='{node.Path}')");

    public IObservable<MeshNode> CreateOrUpdateNode(MeshNode node)
    {
        // Eager-capture the caller's identity (same reasoning as CreateNode): pin it onto the request as
        // RequestedBy so a System/user write authorises even after the cross-hub post + a Subscribe that
        // lands on an emission thread where the AsyncLocal is gone. The owner's CreateOrUpdate handler
        // checks Create (absent) or Update (present) dynamically — race-free, unlike a client-side
        // CreateNode/UpdateNode split.
        var captured = CaptureContext();
        return RequireSubscribe(Observable.Defer(() =>
        {
            var request = new CreateOrUpdateNodeRequest(node);
            if (string.IsNullOrEmpty(request.RequestedBy)
                && captured?.ObjectId is { Length: > 0 } callerId)
                request = request with { RequestedBy = callerId };
            return IssuingHub.Observe(request, o => ConfigurePost(o, captured))
                .SelectMany(d =>
                {
                    var r = d.Message;
                    if (r.Success && r.Node != null)
                        return Observable.Return(r.Node);
                    return Observable.Throw<MeshNode>(r.RejectionReason switch
                    {
                        NodeUpsertRejectionReason.Unauthorized or NodeUpsertRejectionReason.ValidationFailed =>
                            new UnauthorizedAccessException(r.Error ?? "Access denied"),
                        _ => new InvalidOperationException(r.Error ?? "Node upsert failed")
                    });
                });
        }).CarryAccessContext(hub.ServiceProvider), $"{nameof(CreateOrUpdateNode)}(path='{node.Path}')");
    }

    public IObservable<bool> DeleteNode(string path)
    {
        // Same eager-capture as CreateNode: pin the caller's identity as DeletedBy at the call
        // site so it survives the cross-hub post / emission-thread Subscribe (RlsNodeValidator
        // reads DeletedBy first → System deletes authorise against read-only-_Policy partitions).
        var captured = CaptureContext();
        return RequireSubscribe(Observable.Defer(() =>
        {
            var request = new DeleteNodeRequest(path) { Recursive = true };
            if (string.IsNullOrEmpty(request.DeletedBy)
                && captured?.ObjectId is { Length: > 0 } callerId)
                request = request with { DeletedBy = callerId };
            return IssuingHub.Observe(request, o => ConfigurePost(o, captured))
                .SelectMany(d =>
                {
                    var r = d.Message;
                    if (r.Success)
                        // 🚨 THE `bool` IS THE HONEST HALF, and until #4668 it was a dead channel —
                        // this method emitted `true` or threw, so no caller has ever seen `false`
                        // and none can misread the new value as a failure. `true` = this call
                        // removed the node; `false` = it was ALREADY gone, so nothing was removed
                        // and the postcondition held before we arrived. Both are successes: a
                        // caller that only wants the node gone ignores the value (that is the
                        // idempotent read), a caller that wants to know what happened branches on
                        // it. Throwing for the second case is what put `Node not found` in front of
                        // a user who had done nothing wrong.
                        return Observable.Return(!r.AlreadyAbsent);
                    return Observable.Throw<bool>(r.RejectionReason switch
                    {
                        NodeDeletionRejectionReason.ValidationFailed =>
                            new UnauthorizedAccessException(r.Error ?? "Access denied"),
                        NodeDeletionRejectionReason.Unauthorized =>
                            new UnauthorizedAccessException(r.Error ?? "Access denied"),
                        // Still a failure, and deliberately so: reaching this now means the absence
                        // was discovered MID-CASCADE, on a subtree that may be partially removed —
                        // not the "there was nothing to do" case above.
                        // 🚨 And when it WAS partially removed, the response's own text is the only
                        // place that says so (#8993) — replacing it with the bare sentence dropped the
                        // torn-subtree statement on the floor.
                        NodeDeletionRejectionReason.NodeNotFound =>
                            new InvalidOperationException(r.RemovedBeforeFailure > 0 && r.Error is { Length: > 0 } torn
                                ? $"Node not found: {path}. {torn}"
                                : $"Node not found: {path}"),
                        _ => new InvalidOperationException(r.Error ?? "Node deletion failed")
                    });
                });
        }).CarryAccessContext(hub.ServiceProvider), $"{nameof(DeleteNode)}(path='{path}')");
    }

    public IObservable<MeshNode> CopyNode(string sourcePath, string targetPath,
        bool includeDescendants = true, bool includeSatellites = false)
        => RequireSubscribe(Observable.Defer(() =>
        {
            var captured = CaptureContext();
            var req = new CopyNodeRequest(sourcePath, targetPath)
            {
                IncludeDescendants = includeDescendants,
                IncludeSatellites = includeSatellites
            };
            return IssuingHub.Observe(req, o => ConfigurePost(o, captured))
                .SelectMany(d =>
                {
                    var r = d.Message;
                    if (r.Success && r.Node != null)
                        return Observable.Return(r.Node);
                    return Observable.Throw<MeshNode>(r.RejectionReason switch
                    {
                        NodeCopyRejectionReason.TargetAlreadyExists =>
                            new InvalidOperationException(r.Error ?? "Target already exists"),
                        NodeCopyRejectionReason.SourceNotFound =>
                            new InvalidOperationException($"Source node not found: {sourcePath}"),
                        NodeCopyRejectionReason.Unauthorized =>
                            new UnauthorizedAccessException(r.Error ?? "Access denied"),
                        _ => new InvalidOperationException(r.Error ?? "Node copy failed")
                    });
                });
        }).CarryAccessContext(hub.ServiceProvider), $"{nameof(CopyNode)}(source='{sourcePath}', target='{targetPath}')");

    /// <summary>
    /// The guard every write verb returns through: a call whose observable is collected without ever
    /// being subscribed did NOTHING, and says so on <c>MeshWeaver.Mesh.RequireSubscribe</c> — as
    /// <c>MeshNodeStreamHandle.Update</c> always did (#10195). OUTERMOST, so the caller's own Subscribe
    /// is what it sees. A call that IS subscribed and never answered needs no guard here: the hub's
    /// <c>RequestTimeout</c> ends it with a named <see cref="TimeoutException"/> (see the class remarks).
    /// </summary>
    private IObservable<T> RequireSubscribe<T>(IObservable<T> write, string call)
        => new RequireSubscribeObservable<T>(write, $"{nameof(IMeshService)}.{call}", hub.ServiceProvider);

    // === Query (delegated to MeshQuery — IObservable only) ===

    public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request)
    {
        var stamped = StampViewer(request);
        // The reader scope covers BOTH answers: the refusal's empty Initial is delivered on the
        // SUBSCRIBING turn, which need not be the reader's.
        return (RefusesAnonymousViewer(ViewerOf(request, stamped)) || RefusesScopedReader()
            // One definitive, empty Initial read from NO partition — an answer, not silence, so a
            // consumer waiting on the Initial is released rather than parked.
            ? Observable.Return(EmptyChange<T>(QueryChangeType.Initial))
            : UnlessLocked(ViewerOf(request, stamped), _query.Query<T>(stamped),
                index => EmptyChange<T>(index == 0 ? QueryChangeType.Initial : QueryChangeType.Reset), live: true))
            .CarryAccessContext(hub.ServiceProvider, ReaderIdentity());
    }

    public IObservable<T?> Select<T>(string path, string property)
        => RefusesAnonymousViewer(AmbientViewer()) || RefusesScopedReader()
            ? Observable.Return(default(T))
            : UnlessLocked(AmbientViewer(), _query.Select<T>(path, property), _ => default(T));

    public IObservable<IReadOnlyCollection<QueryResult>> Query(MeshQueryRequest request)
    {
        var stamped = StampViewer(request);
        return (RefusesAnonymousViewer(ViewerOf(request, stamped)) || RefusesScopedReader()
            ? Observable.Return<IReadOnlyCollection<QueryResult>>(Array.Empty<QueryResult>())
            : UnlessLocked(ViewerOf(request, stamped), _query.Query(stamped),
                _ => (IReadOnlyCollection<QueryResult>)Array.Empty<QueryResult>()))
            .CarryAccessContext(hub.ServiceProvider, ReaderIdentity());
    }

    /// <summary>
    /// The identity a query's emissions are delivered under: the caller's own, captured with the
    /// read (the same ambient context <see cref="StampViewer"/> resolved the viewer from).
    ///
    /// <para>🚨 A query EMITS on whatever turn produced the change — a write the platform made as
    /// <c>system-security</c>, or another person's edit — and that turn's identity is ambient while
    /// the subscriber's callback runs. A layout area that issues its next read inside that callback
    /// (<c>query.SelectMany(_ => mesh.Query(…))</c>, the shape of every view that waits for content)
    /// then resolves that read for the WRITER, and shows the viewer what only the writer may read.
    /// Restoring the reader's identity around each emission keeps the callback, and every read and
    /// write it issues, on the reader's own grants. Only a person is a reader
    /// (<see cref="AccessService.ReaderOf"/>): the platform and infrastructure identities pass the
    /// stream through unchanged, as does no ambient context.
    /// See Doc/Architecture/AccessContextPropagation → "Emissions arrive as the reader".</para>
    /// </summary>
    private AccessContext? ReaderIdentity() => AccessService.ReaderOf(CaptureContext());

    /// <summary>
    /// 🚨 The READ half of the instance-level anonymous switch (<c>Access:DenyAnonymous</c> —
    /// <see cref="AnonymousAccess"/>). The permission half sits in <c>PermissionEvaluator</c> and
    /// covers every C# check — including the in-process query provider, whose rows pass the RLS
    /// node validator. But the SQL-backed providers (PostgreSQL, Snowflake, Cosmos — in
    /// MeshWeaver.Plugins) filter rows in the DATABASE against the <c>Anonymous</c> subject's
    /// projected grants and never consult the C# evaluator, so a logged-out caller's query would
    /// still see every <c>Anonymous_Access</c> row. Refusing here, at the one call boundary every
    /// secured read passes, closes that path for every backend at once.
    ///
    /// <para>Only a viewer RESOLVED to anonymous is refused — an explicit <c>UserId = ""</c> /
    /// <c>Anonymous</c>, or an ambient logged-out context (every HTTP, circuit, SignalR and gRPC
    /// entry point stamps one). A read whose viewer is still UNRESOLVED at this boundary is
    /// internal (a hub action block, a background service; see <see cref="StampViewer"/>) and is
    /// left exactly as it was: it is not a logged-out caller, and pinning it here is what once
    /// installed a package with 0 nodes.</para>
    /// </summary>
    /// <param name="viewer">The viewer the read resolved to, or null when unresolved.</param>
    /// <returns><c>true</c> when the read must answer "nothing".</returns>
    private bool RefusesAnonymousViewer(string? viewer)
        => viewer is not null
           && AnonymousAccess.IsAnonymousSubject(viewer)
           && AnonymousAccess.IsDenied(hub.ServiceProvider);

    /// <summary>
    /// 🔒 The READ half of the account lock (<see cref="AccountLock"/>) for every secured read the
    /// boundary serves — live query, snapshot query, select, autocomplete: a viewer whose account is
    /// locked reads NOTHING. The permission half sits in <c>PermissionEvaluator</c> (a locked subject
    /// folds to <see cref="Permission.None"/>), but the SQL-backed providers filter rows in the database
    /// against the viewer's projected grants and never consult the C# fold — so this boundary, which
    /// every secured read passes, is what closes that path for every backend at once.
    ///
    /// <para><b>Decided per SUBSCRIPTION, for its whole lifetime.</b> Nothing is decided when the
    /// observable is composed: each subscription follows the live verdict, the provider's stream is
    /// subscribed only while no lock applies, and the moment one does it is DISPOSED and replaced by
    /// <paramref name="whenLocked"/> (for a change stream: an empty <c>Initial</c> when locked from the
    /// start, a <c>Reset</c> read from no partition that clears every row held so far otherwise). An
    /// unlock re-subscribes the provider. The snapshot shapes are live too (a provider forwards later
    /// frames), so they are gated the same way.</para>
    ///
    /// <para><b>As the reader, whatever thread the verdict arrives on.</b> The provider's stream is
    /// constructed by the caller (its call-time capture intact) and subscribed under the reader's
    /// identity captured here, so a provider that resolves the ambient viewer at subscribe time sees
    /// the reader — never the register's System read that produced the verdict.</para>
    ///
    /// <para><b>"Not known yet" is not "not locked".</b> Before the register has answered (a fresh
    /// process) the provider is not subscribed; the verdict is awaited within
    /// <see cref="MeshOperationOptions.PermissionEstablishmentBudget"/>, and a register that cannot
    /// answer in that budget, or faults, faults the read — an availability failure, never a read.</para>
    /// </summary>
    /// <param name="viewer">The viewer the read resolved to, or null when unresolved.</param>
    /// <param name="served">The provider's stream, constructed by the caller.</param>
    /// <param name="whenLocked">What a locked viewer receives, given the index of the verdict.</param>
    /// <param name="live">True for a change stream, which stays open while locked (an unlock re-opens
    /// the provider); false for the snapshot shapes, whose answer completes — as the provider's does.</param>
    private IObservable<T> UnlessLocked<T>(string? viewer, IObservable<T> served, Func<int, T> whenLocked, bool live = false)
    {
        if (viewer is not { } subject || !AccountLocks.IsLockable(subject))
            return served;
        var access = hub.ServiceProvider.GetService<AccessService>();
        var reader = CaptureContext();
        var servedAsReader = access.RunAs(reader, () => served);
        // Materialized, so the selected branch's COMPLETION completes the read: the verdict stream is
        // live and never completes, and a snapshot read (an autocomplete awaited to its last frame)
        // must still end when its provider does.
        return LockVerdict(subject, reader?.Locale)
            .Select((locked, index) => (locked
                    ? live
                        ? Observable.Return(whenLocked(index)).Concat(Observable.Never<T>())
                        : Observable.Return(whenLocked(index))
                    : servedAsReader)
                .Materialize())
            .Switch()
            .Dematerialize();
    }

    /// <summary>
    /// The live lock verdict for <paramref name="viewer"/>, its FIRST answer bounded by the
    /// permission-establishment budget; no answer in time faults as an availability failure, told in
    /// the reader's language (<paramref name="locale"/>, captured at the read's entry).
    /// </summary>
    private IObservable<bool> LockVerdict(string viewer, string? locale)
    {
        var budget = (hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
            .PermissionEstablishmentBudget;
        var catalog = Catalog;
        // 🚨 Every LATER verdict leaves the register's emission before anything acts on it (#899):
        // what follows a verdict is a PROVIDER SUBSCRIPTION, never run inside the read that produced
        // it. In order (Concat), so a lock and the unlock after it are never seen reversed.
        var changes = catalog.ObserveLocked(viewer)
            .Select(locked => Observable.Return(locked, System.Reactive.Concurrency.Scheduler.Default))
            .Concat();
        return Observable.Defer(() => catalog.IsLocked(viewer) is { } known
                // 🚨 …but the FIRST verdict, when the standing read already holds it, is decided on the
                // SUBSCRIBING thread, off an immutable snapshot: the provider is then subscribed inside
                // the caller's own Subscribe — deterministically, never on a hop that a teardown or the
                // caller's next step could overtake. Later changes follow, de-duplicated.
                ? changes.StartWithInline(known).DistinctUntilChanged()
                : changes)
            .Timeout(Observable.Timer(budget), _ => Observable.Never<long>())
            .Catch((TimeoutException ex) => Observable.Throw<bool>(new TimeoutException(
                LockVerdictUnavailable(viewer, budget, locale), ex)));
    }

    /// <summary>
    /// The text of the lock verdict's availability failure in <paramref name="locale"/>, the budget
    /// formatted in that locale's culture (catalog key <c>accountLock.verdictUnavailable</c>).
    /// </summary>
    internal static string LockVerdictUnavailable(string viewer, TimeSpan budget, string? locale)
        => LocalizationCatalog.GetNamed("accountLock.verdictUnavailable", locale,
            new Dictionary<string, object>
            {
                ["account"] = viewer,
                ["seconds"] = Math.Round(budget.TotalSeconds, 1),
            });

    private AccountLockCatalog Catalog => hub.ServiceProvider.GetRequiredService<AccountLockCatalog>();

    private static QueryResultChange<T> EmptyChange<T>(QueryChangeType changeType) => new()
    {
        ChangeType = changeType,
        Items = [],
        Partitions = [],
    };

    /// <summary>
    /// 🛡️ The READ half of the API-token scope cap (<see cref="ApiTokenScope"/>): a caller whose
    /// token carries scopes but none that allows <see cref="Permission.Read"/> reads NOTHING through
    /// a query. For the same reason as the anonymous switch above: the SQL-backed providers filter
    /// rows in the database against the viewer's projected grants and never consult the C# fold the
    /// cap lives in, and the in-process providers rebuild the row check's context from the viewer's
    /// id alone. Refusing here, at the one call boundary every secured read passes, closes that path
    /// for every backend at once. A token WITH a read-allowing scope is capped to reading anyway, so
    /// the providers' own filtering is the whole answer for it; an unscoped caller is untouched.
    /// Decided off the caller's context on the CALLING thread, like <see cref="StampViewer"/>.
    /// </summary>
    private bool RefusesScopedReader()
        => !ApiTokenScope.AllowsPermission(CaptureContext(), Permission.Read);

    /// <summary>
    /// The ambient viewer for the reads that carry no request to stamp (<see cref="Select{T}"/>,
    /// <see cref="Autocomplete"/>): the anonymous subject when the ambient context is a logged-out
    /// one (named <c>Anonymous</c>, or virtual), the context's id otherwise, and null when there is
    /// no ambient context at all — unresolved, and therefore never refused.
    /// </summary>
    private string? AmbientViewer()
    {
        var context = CaptureContext();
        if (context is null)
            return null;
        // An EXISTING context that is virtual or names nobody is a logged-out one — the same reading
        // the permission resolver gives it. Only the absence of any context is unresolved.
        return context.IsVirtual || string.IsNullOrEmpty(context.ObjectId)
            ? WellKnownUsers.Anonymous
            : context.ObjectId;
    }

    /// <summary>
    /// The viewer a stamped read will be evaluated as, for the anonymous refusal: what
    /// <see cref="StampViewer"/> resolved — except that a read which named no viewer of its own and
    /// runs under a logged-out ambient context (<see cref="AmbientViewer"/>: virtual, or naming
    /// nobody) is the anonymous subject, whatever id that context carries.
    /// </summary>
    private string? ViewerOf(MeshQueryRequest original, MeshQueryRequest stamped)
        => original.UserId is null
           && AmbientViewer() is { } ambient
           && AnonymousAccess.IsAnonymousSubject(ambient)
            ? WellKnownUsers.Anonymous
            : stamped.UserId;

    /// <summary>
    /// 🚨 THE identity boundary for every secured read. Resolves the viewer ONCE, here, and stamps
    /// it on the request so nothing downstream has to guess.
    ///
    /// <para><b>Why here and not in the providers.</b> The five storage providers used to each
    /// resolve identity themselves, at SUBSCRIBE time, off the ROOT singleton
    /// <see cref="AccessService"/>. By then the read has typically hopped a scheduler, an
    /// <c>IIoPool</c> or a change feed, so whether the caller's ambient <c>AsyncLocal</c> was still
    /// theirs depended on Rx plumbing rather than on anything the author wrote — the same code
    /// returned the caller's rows in one context and the Anonymous view in another.
    /// <see cref="MeshService"/> is the SCOPED service: its hub's provider sees the circuit's
    /// <see cref="AccessService"/>, and this method runs synchronously on the caller's own thread,
    /// which is the last moment the ambient context is reliably theirs. See
    /// <c>Doc/Architecture/QueryIdentity</c>.</para>
    ///
    /// <para><b>Why an unresolved viewer is not silent.</b> Falling back to
    /// <see cref="WellKnownUsers.Anonymous"/> never widens anything — but for a read aimed into a
    /// named partition it returns NOTHING, and an empty result set is indistinguishable from "the
    /// record does not exist". Every HTTP, circuit, SignalR and gRPC entry point in this codebase
    /// stamps an explicit Anonymous context for a logged-out caller, so reaching this branch means
    /// the read is running somewhere no entry point established identity at all — a hub action
    /// block, an Rx continuation, a background service. That is worth a warning that names the
    /// query.</para>
    /// </summary>
    /// <param name="request">The read to stamp.</param>
    /// <returns>The request, carrying the caller's viewer when one could be resolved here.</returns>
    private MeshQueryRequest StampViewer(MeshQueryRequest request)
    {
        // 🚨 An explicitly-stamped UserId always wins — including the EMPTY string, which is the
        // "evaluate as the anonymous visitor" marker tests and public surfaces pass deliberately.
        // Stamping over it with the ambient (DevLogin admin) context made an anonymous-view
        // assertion observe the admin's view instead (2026-05-22 trace).
        var identity = QueryIdentityResolver.Resolve(request, CaptureContext()?.ObjectId);

        // 🚨 Stamp ONLY what we actually resolved. Pinning the Anonymous FALLBACK here would make
        // this boundary the last word, and it is not: a caller whose ambient context is empty at
        // CALL time can still have one at SUBSCRIBE time — the plugin installer constructs its
        // queries outside the ImpersonateAsSystem scope it subscribes them in. An unconditional
        // stamp froze those reads as Anonymous and the Store package installed 0 nodes (caught by
        // the cross-repo plugins gate, which is the only thing that compiles and RUNS the node
        // repos). Leaving UserId null preserves the provider's late resolution byte-for-byte; the
        // provider is also where the unresolved-viewer diagnostic fires, because that is where the
        // answer becomes final. See Doc/Architecture/QueryIdentity.
        return identity.IsUnresolved ? request : request with { UserId = identity.UserId };
    }

    public IObservable<IReadOnlyCollection<QueryResult>> Autocomplete(
        string basePath, string prefix,
        AutocompleteMode mode = AutocompleteMode.RelevanceFirst,
        int limit = 10,
        string? contextPath = null,
        string? context = null)
        => RefusesAnonymousViewer(AmbientViewer()) || RefusesScopedReader()
            ? Observable.Return<IReadOnlyCollection<QueryResult>>(Array.Empty<QueryResult>())
            : UnlessLocked(AmbientViewer(), _query.Autocomplete(basePath, prefix, mode, limit, contextPath, context),
                _ => (IReadOnlyCollection<QueryResult>)Array.Empty<QueryResult>());

    public IObservable<string?> GetPreRenderedHtml(string path)
        // This is an exact-node read for a page, not discovery. The query index can trail a
        // completed edit; reading the owner keeps the first response on the live source too.
        => hub.GetMeshNode(path).Select(MarkdownBody.Render);
}
