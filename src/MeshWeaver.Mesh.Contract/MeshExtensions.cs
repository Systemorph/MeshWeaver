using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
// The NodeType transition gate's outcome, named once so its switch arms stay readable.
using TransitionOutcome = MeshWeaver.Mesh.DetachedReplyOutcome<(MeshWeaver.Data.LocalizableText Refusal, MeshWeaver.Mesh.Services.NodeRejectionReason Reason)?>;

namespace MeshWeaver.Mesh;

/// <summary>
/// Extension methods for mesh configuration and type registration.
/// </summary>
public static class MeshExtensions
{
    /// <summary>
    /// How loudly a FAILED delete is reported, from the two facts that decide it: whether the
    /// failure was a not-found, and whether anything had already been removed when it happened.
    ///
    /// <para>🚨 Extracted so the decision is testable on its own — it lives at the bottom of a long
    /// classification chain inside a <c>Catch</c>, which is the one place a severity is easiest to
    /// get wrong and hardest to pin.</para>
    ///
    /// <para><b>The rule the rest of that chain already follows:</b> a torn subtree is an Error and
    /// nothing else is. A delete that removed nodes and then failed left the tree half-gone
    /// (<c>partialCount &gt; 0</c>); one that failed having removed nothing mutated nothing. So a
    /// not-found with no partial deletion is a <see cref="LogLevel.Warning"/> — worth seeing,
    /// because a caller may be naming a path that was never there, but not a fault. Anything else
    /// stays <see cref="LogLevel.Error"/>, including every <c>unexpected</c>: an unclassified
    /// failure is precisely when loud is correct.</para>
    /// </summary>
    internal static LogLevel DeleteFailureLevel(bool isNotFound, int partialCount)
        => isNotFound && partialCount == 0 ? LogLevel.Warning : LogLevel.Error;

    /// <summary>
    /// Registers mesh-related types with the hub's type registry.
    /// </summary>
    /// <param name="config">The message hub configuration.</param>
    /// <returns>The configured message hub configuration.</returns>
    public static MessageHubConfiguration AddMeshTypes(this MessageHubConfiguration config)
    {
        // Register mesh-related types with short names for data consistency
        // Using short names ensures TypeSource registrations use the same collection name
        config.TypeRegistry.WithType(typeof(PingRequest), nameof(PingRequest));
        config.TypeRegistry.WithType(typeof(PingResponse), nameof(PingResponse));
        config.TypeRegistry.WithType(typeof(MeshNode), nameof(MeshNode));
        config.TypeRegistry.WithType(typeof(MeshNodeState), nameof(MeshNodeState));
        // MeshChangeEvent once rode the Orleans memory stream for a cross-silo change-feed relay
        // that is retired (#4802: cross-process delivery is the storage layer's own feed). The
        // registration stays because the Orleans allowed-types gate (MeshTypeNameFilter) only
        // permits IMessageDelivery + types the hub's ITypeRegistry knows, and a silo of the
        // previous generation may still serialize one during a rolling update.
        config.TypeRegistry.WithType(typeof(MeshWeaver.Mesh.Services.MeshChangeEvent), nameof(MeshWeaver.Mesh.Services.MeshChangeEvent));
        config.TypeRegistry.WithType(typeof(MeshWeaver.Mesh.Services.MeshChangeKind), nameof(MeshWeaver.Mesh.Services.MeshChangeKind));
        // AccessContext rides as a TYPED field on every IMessageDelivery. Unregistered, the
        // polymorphic resolver stamps it a full-name $type ("MeshWeaver.Messaging.AccessContext") —
        // harmless for the typed field (it round-trips) but it's ongoing log noise (the
        // PolymorphicTypeInfoResolver "serializing UNREGISTERED type" warning fires once per hub) and
        // dirties persisted deliveries. Register it (full-name READ alias FIRST, short name LAST) so
        // it serialises with a stable short discriminator on every hub that applies AddMeshTypes.
        config.TypeRegistry.WithType(typeof(MeshWeaver.Messaging.AccessContext), typeof(MeshWeaver.Messaging.AccessContext).FullName!);
        config.TypeRegistry.WithType(typeof(MeshWeaver.Messaging.AccessContext), nameof(MeshWeaver.Messaging.AccessContext));
        // Core identity/activity node-content types live in THIS assembly but were never registered
        // anywhere, so any hub reading a {user} root node ("User") or its _UserActivity satellite
        // ("UserActivityRecord") got an untyped JsonElement ("TypeRegistry lacks the $type
        // discriminator") → "renders empty, reactive waits time out" — the chat-window-disappears /
        // home-areas-hang-on-"awaiting first data" class of bug. Register them in the core registry
        // every host applies. (PartitionAccessPolicy is already registered via AddGraph; the AI
        // partition hubs additionally get all three via AddAITypes.)
        // Full-name READ alias FIRST (legacy nodes persisted with a full-name $type), short nameof LAST
        // so this hub keeps WRITING the short name. See WithGraphTypes for the full rationale.
        config.TypeRegistry.WithType(typeof(MeshWeaver.Mesh.Security.User), typeof(MeshWeaver.Mesh.Security.User).FullName!);
        config.TypeRegistry.WithType(typeof(MeshWeaver.Mesh.Security.User), nameof(MeshWeaver.Mesh.Security.User));
        config.TypeRegistry.WithType(typeof(MeshWeaver.Mesh.Activity.UserActivityRecord), typeof(MeshWeaver.Mesh.Activity.UserActivityRecord).FullName!);
        config.TypeRegistry.WithType(typeof(MeshWeaver.Mesh.Activity.UserActivityRecord), nameof(MeshWeaver.Mesh.Activity.UserActivityRecord));
        // The forward dependency edge set a NodeType compile writes (Doc/Architecture/DependencyGraph)
        // — registered in the core registry so the write's $type resolves on every hub that reads it.
        config.TypeRegistry.WithType(typeof(DependencyEdgeSet), nameof(DependencyEdgeSet));
        config.TypeRegistry.WithType(typeof(CreateNodeRequest), nameof(CreateNodeRequest));
        config.TypeRegistry.WithType(typeof(CreateNodeResponse), nameof(CreateNodeResponse));
        config.TypeRegistry.WithType(typeof(NodeCreationRejectionReason), nameof(NodeCreationRejectionReason));
        config.TypeRegistry.WithType(typeof(DeleteNodeRequest), nameof(DeleteNodeRequest));
        config.TypeRegistry.WithType(typeof(DeleteNodeResponse), nameof(DeleteNodeResponse));
        config.TypeRegistry.WithType(typeof(NodeDeletionRejectionReason), nameof(NodeDeletionRejectionReason));
        config.TypeRegistry.WithType(typeof(MoveNodeRequest), nameof(MoveNodeRequest));
        config.TypeRegistry.WithType(typeof(MoveNodeResponse), nameof(MoveNodeResponse));
        config.TypeRegistry.WithType(typeof(NodeMoveRejectionReason), nameof(NodeMoveRejectionReason));
        config.TypeRegistry.WithType(typeof(CopyNodeRequest), nameof(CopyNodeRequest));
        config.TypeRegistry.WithType(typeof(CopyNodeResponse), nameof(CopyNodeResponse));
        config.TypeRegistry.WithType(typeof(NodeCopyRejectionReason), nameof(NodeCopyRejectionReason));
        config.TypeRegistry.WithType(typeof(MeshNodeReference), nameof(MeshNodeReference));
        config.TypeRegistry.WithType(typeof(ExecuteScriptRequest), nameof(ExecuteScriptRequest));
        config.TypeRegistry.WithType(typeof(ExecuteScriptResponse), nameof(ExecuteScriptResponse));

        // Per-node pre-flight delete validation. Posted by HandleDeleteNodeRequest to each
        // node in the subtree. Owning hub runs local INodeValidators + domain rules.
        config.TypeRegistry.WithType(typeof(ValidateDeleteRequest), nameof(ValidateDeleteRequest));
        config.TypeRegistry.WithType(typeof(ValidateDeleteResponse), nameof(ValidateDeleteResponse));
        // The version-guarded delete's commit/abort message to the owner that took its seal (#6856).
        config.TypeRegistry.WithType(typeof(ReleaseDeleteSeal), nameof(ReleaseDeleteSeal));
        config.TypeRegistry.WithType(typeof(ReleaseDeleteSealResponse), nameof(ReleaseDeleteSealResponse));

        // NodeType compilation lookup. Posted by NodeTypeService → owning per-node hub
        // (per the GetCompilationPathRequest contract). Registered here so that any hub
        // posting the request (e.g. from another silo or via a portal client) shares the
        // same short type name and the JSON discriminator round-trips.
        config.TypeRegistry.WithType(typeof(GetCompilationPathRequest), nameof(GetCompilationPathRequest));
        config.TypeRegistry.WithType(typeof(GetCompilationPathResponse), nameof(GetCompilationPathResponse));

        // Explicit compile trigger + test runner. Posted from layout area buttons and tests
        // to the owning NodeType hub, which checks IsUpToDate and flips CompilationStatus.
        config.TypeRegistry.WithType(typeof(CreateReleaseRequest), nameof(CreateReleaseRequest));
        config.TypeRegistry.WithType(typeof(CreateReleaseResponse), nameof(CreateReleaseResponse));
        config.TypeRegistry.WithType(typeof(RunTestsRequest), nameof(RunTestsRequest));
        config.TypeRegistry.WithType(typeof(RunTestsResponse), nameof(RunTestsResponse));
        // The top bar's Update asks the page hub to recycle itself if, at the press, a newer build is available.
        config.TypeRegistry.WithType(typeof(UpdateToNewestBuildRequest), nameof(UpdateToNewestBuildRequest));
        config.TypeRegistry.WithType(typeof(UpdateToNewestBuildResponse), nameof(UpdateToNewestBuildResponse));

        // Import/Delete types
        config.TypeRegistry.WithType(typeof(ImportNodesRequest), nameof(ImportNodesRequest));
        config.TypeRegistry.WithType(typeof(ImportNodesResponse), nameof(ImportNodesResponse));
        config.TypeRegistry.WithType(typeof(ImportContentRequest), nameof(ImportContentRequest));
        config.TypeRegistry.WithType(typeof(ImportContentResponse), nameof(ImportContentResponse));
        config.TypeRegistry.WithType(typeof(SyncContentFilesRequest), nameof(SyncContentFilesRequest));
        config.TypeRegistry.WithType(typeof(InlineContentFile), nameof(InlineContentFile));
        // #3233 — the out-of-band handle rides the same request as the inline files, so it needs the
        // same short name on every hub that carries one; unregistered, a receiving hub resolves it
        // as an untyped JsonElement and the staged write silently reads nothing.
        config.TypeRegistry.WithType(typeof(StagedContentFile), nameof(StagedContentFile));
        // The upload write — decided and committed on the owning node's hub (#6585).
        config.TypeRegistry.WithType(typeof(SaveContentFileRequest), nameof(SaveContentFileRequest));
        config.TypeRegistry.WithType(typeof(DeleteContentRequest), nameof(DeleteContentRequest));
        config.TypeRegistry.WithType(typeof(DeleteContentResponse), nameof(DeleteContentResponse));

        // Document parts (Doc/Architecture/DocumentParts). The append rides from ANY producer hub to
        // the document's own hub, and the part / annotation content is read by every hub that lists a
        // document — all of them need the short discriminators, or a receiving hub sees an untyped
        // JsonElement and the request handler never matches.
        // The approval decision the personal inbox sends to an approval's own hub (Approve all).
        config.TypeRegistry.WithType(typeof(DecideApprovalRequest), nameof(DecideApprovalRequest));
        config.TypeRegistry.WithType(typeof(DecideApprovalResponse), nameof(DecideApprovalResponse));
        config.TypeRegistry.WithType(typeof(AppendDocumentTextRequest), nameof(AppendDocumentTextRequest));
        config.TypeRegistry.WithType(typeof(AppendDocumentTextResponse), nameof(AppendDocumentTextResponse));
        config.TypeRegistry.WithType(typeof(DocumentLogTarget), nameof(DocumentLogTarget));
        config.TypeRegistry.WithType(typeof(DocumentPart), nameof(DocumentPart));
        config.TypeRegistry.WithType(typeof(DocumentPartAnnotation), nameof(DocumentPartAnnotation));

        return config;
    }

    /// <summary>
    /// Overrides the default 30-second ceiling applied to mesh persistence operations
    /// (create, update, delete, move). Raise this for long-running tests or batch jobs;
    /// lower it to fail faster in environments where slow ops are suspicious.
    ///
    /// <para>This is the ONE mesh-operation bound there is to configure: every bound nested inside
    /// it — a descendant hub answering a pre-flight fan-out, a cascade leg, an authorization fold —
    /// is derived from it and contracts strictly, so the innermost level is always the one that
    /// fires. See <see cref="MeshOperationOptions"/> for the ladder and why equal-by-coincidence
    /// budgets were issue #1198.</para>
    ///
    /// <para>It is a setting of the MESH: registered in the services every hub and the mesh-wide query
    /// fan-in resolve from, so all of them read the same ladder.</para>
    /// </summary>
    /// <param name="builder">The mesh being built.</param>
    /// <param name="timeout">The bound of a whole mesh operation; at least 1 ms.</param>
    public static MeshBuilder WithMeshOperationTimeout(this MeshBuilder builder, TimeSpan timeout)
        => builder.ConfigureServices(services =>
            services.AddSingleton(new MeshOperationOptions { Timeout = timeout }));

    /// <summary>
    /// The timeout on ONE hub's own services. The mesh-wide query fan-in is built from the mesh's
    /// services and cannot see it, so the innermost rung keeps its default of 15 s and the ladder is
    /// no longer one ladder (MeshWeaver#9201).
    /// </summary>
    /// <param name="config">The hub configuration.</param>
    /// <param name="timeout">The bound of a whole mesh operation; at least 1 ms.</param>
    [Obsolete("Configure the mesh, not a hub: builder.WithMeshOperationTimeout(timeout). "
              + "The query fan-in cannot see a hub-level value.")]
    public static MessageHubConfiguration WithMeshOperationTimeout(
        this MessageHubConfiguration config, TimeSpan timeout)
        => config.WithServices(services =>
        {
            services.AddSingleton(new MeshOperationOptions { Timeout = timeout });
            return services;
        });

    private sealed record NodeOperationHandlersMarker;

    private sealed record NodeOperationExecutionMarker;

    /// <summary>
    /// Declares this hub a node-CRUD EXECUTION TARGET: <see cref="NodeOperationTarget"/> will send
    /// <see cref="CreateNodeRequest"/> and friends here instead of to the root mesh hub. Implies
    /// <see cref="WithNodeOperationHandlers"/>; idempotent.
    ///
    /// <para>🚨 <b>This is deliberately NOT the same marker as
    /// <see cref="WithNodeOperationHandlers"/>.</b> Every per-node hub registers the handlers (via
    /// <c>AddMeshDataSource</c>) because it must be able to RECEIVE node ops addressed to its own
    /// node — the delete fan-out posts <c>DeleteNodeRequest</c> to <c>new Address(path)</c>, and the
    /// create handler forwards its <c>Argument</c> the same way. Handling ops for YOUR node says
    /// nothing about being a good place to EXECUTE someone else's write, so the two capabilities need
    /// two markers. Conflating them targets a caller's own node hub, and per-node hubs are exactly
    /// the ones carrying <c>AddAccessControlPipeline</c>, whose
    /// <c>CreateNodePermissionAttribute</c> anchors its check at the RECEIVING HUB's path: a learner
    /// copying a course module into their own partition was denied
    /// "lacks Create permission on 'TestCourse/Module1/Ex1'" — Create evaluated on the read-only
    /// source they were merely rendering. Silent privilege reduction, and the exact hazard
    /// <c>EducationLayoutAreas.EnsurePersonalCopy</c> documents.</para>
    ///
    /// <para>So this marker goes only on hubs that are a genuine off-router work queue and carry no
    /// per-node access pipeline: the dedicated <c>import/{id}</c> hub, an MCP session hub, the Blazor
    /// portal hub.</para>
    /// </summary>
    /// <param name="config">The hub configuration.</param>
    /// <returns>The configuration for chaining.</returns>
    public static MessageHubConfiguration WithNodeOperationExecution(this MessageHubConfiguration config)
        => config.Get<NodeOperationExecutionMarker>() is not null
            ? config
            : config.Set(new NodeOperationExecutionMarker()).WithNodeOperationHandlers();

    /// <summary>
    /// The address node CRUD (<see cref="CreateNodeRequest"/> and friends) must be TARGETED at: the
    /// NEAREST hub up the parent chain that opted in via <see cref="WithNodeOperationExecution"/>
    /// and is not the root mesh hub.
    ///
    /// <para>🚨 <b>The mesh hub is the ROUTER — it must not execute work.</b> Targeting it makes every
    /// create/delete/move run on the router's own action block; a burst starves real
    /// <c>SubscribeRequest</c> traffic and the whole portal wedges (prod 2026-06-11:
    /// "11× CreateOrUpdateNodeRequest + 3× CreateNodeRequest@mesh/&lt;self&gt; stale &gt;60s"). The
    /// dedicated <c>import/{id}</c> hub exists precisely to keep bulk creates off the router, but
    /// <c>MeshService</c> used to post to <c>GetMeshHub()</c> unconditionally — so that isolation
    /// bought nothing. This walk is what makes it real.</para>
    ///
    /// <para>When NO ancestor opted in — the common case for a per-node hub (a thread hub creating
    /// its <c>_Notification</c> satellite, a NodeType <c>Source</c> hub writing a compile activity)
    /// — the operation lands on the mesh's dedicated OFF-ROUTER execution hub
    /// (<see cref="NodeOperationFallbackTarget"/>), never on the router itself.</para>
    /// </summary>
    /// <param name="hub">The hub issuing the operation.</param>
    /// <returns>The address to target.</returns>
    public static Address NodeOperationTarget(this IMessageHub hub)
    {
        // Walk with the SAME self-reference guard GetMeshHub uses: a hub whose ParentHub resolves
        // to itself (the root) would otherwise spin this loop forever — an infinite loop on the
        // CRUD path, which presents as a hang, not an error.
        var current = hub;
        while (current is not null)
        {
            if (current.Configuration.Get<NodeOperationExecutionMarker>() is not null
                && !string.Equals(current.Address.Type, AddressExtensions.MeshType, StringComparison.Ordinal))
                return current.Address;
            var parent = current.Configuration.ParentHub;
            if (parent is null || ReferenceEquals(parent, current))
                break;
            current = parent;
        }
        return NodeOperationFallbackTarget(hub);
    }

    /// <summary>
    /// Address-id prefix of the mesh's dedicated node-operation execution hub. A <c>portal/</c>
    /// address on purpose: <c>portal</c> is already a stream-routed address type
    /// (<c>MeshConfiguration.DefaultStreamRoutedAddressTypes</c>), so on Orleans the RoutingGrain
    /// dispatches to it over the cluster-wide memory stream exactly as it does for the MCP session
    /// hubs and the gRPC transport hub — no new address type, no new routing rule.
    /// </summary>
    private const string NodeOperationHubPrefix = "nodeops-";

    /// <summary>
    /// The address of <paramref name="mesh"/>'s dedicated node-operation execution hub. Pure
    /// address arithmetic — it does NOT materialise the hub, so it is safe to call from inside a
    /// node-operation handler (materialising re-enters <c>GetHostedHub</c>).
    /// </summary>
    private static Address NodeOperationHubAddress(IMessageHub mesh) =>
        AddressExtensions.CreatePortalAddress($"{NodeOperationHubPrefix}{mesh.Address.Id}");

    /// <summary>
    /// True when <paramref name="hub"/> is the mesh's ONE central node-operation execution hub —
    /// i.e. the hub the <see cref="NodeOperationTarget"/> FALLBACK resolves to for every caller
    /// that declared no execution hub of its own.
    ///
    /// <para>That used to be the mesh hub itself, so the invariants that must run exactly once per
    /// create (above all <see cref="EnsurePartitionBootstrap"/>) tested <c>ReferenceEquals(hub,
    /// hub.GetMeshHub())</c>. Now the fallback is <c>portal/nodeops-{meshId}</c>, and the mesh hub
    /// still qualifies for the teardown path where that hub cannot be materialised — so the test is
    /// "is this the central execution hub", never "is this the router".</para>
    ///
    /// <para>Deliberately does NOT match the OTHER execution hubs (the static-repo <c>import</c>
    /// hub, an MCP session hub, a Blazor portal hub): those opted in explicitly, provision their
    /// own roots, and must not redo the central bootstrap — exactly as before.</para>
    /// </summary>
    private static bool IsCentralNodeOperationHub(IMessageHub hub)
    {
        var mesh = hub.GetMeshHub();
        return ReferenceEquals(hub, mesh) || hub.Address.Equals(NodeOperationHubAddress(mesh));
    }

    /// <summary>
    /// The mesh's ONE dedicated node-CRUD execution hub — <c>portal/nodeops-{meshId}</c>, hosted by
    /// the mesh hub, created on first use and shared thereafter.
    ///
    /// <para>🚨 This exists because the previous fallback was <c>hub.GetMeshHub().Address</c>, i.e.
    /// THE ROUTER. Every per-node hub (thread, NodeType <c>Source</c>, activity) has no
    /// <see cref="WithNodeOperationExecution"/> ancestor, so every create/delete/move it issued ran
    /// on the mesh hub's single-threaded action block AND its response came back stamped
    /// <c>Sender = mesh/{id}</c>. Both halves are exactly what <c>ROUTER_TRAFFIC</c> reports —
    /// production 2026-08 logged <c>"RawJson has the mesh hub as sender (sender: mesh/…, target:
    /// …/Source/FNodeTypeAtomicSolution)"</c> once per per-node hub, which is why it was the single
    /// largest source of ERROR lines: the "sender" role is reported by the RECEIVING hub, so the
    /// count scales with the number of node hubs, not with the number of message types.</para>
    ///
    /// <para>Safe to target because it carries NO per-node access pipeline: a
    /// <c>CreateNodePermissionAttribute</c> anchors its check at the RECEIVING hub's path, which is
    /// why <see cref="WithNodeOperationExecution"/> must never land on a per-node hub (the learner
    /// course-install denial). <c>portal/nodeops-{meshId}</c> is an infrastructure hub with no node
    /// of its own — the same shape as the MCP session hub and the Blazor portal hub, both of which
    /// already execute node CRUD off the router.</para>
    ///
    /// <para>Returns <c>null</c> only when the hub cannot be materialised (the mesh is already
    /// tearing down); callers then fall back to the mesh address — the historical behaviour, and at
    /// that point the operation is being dropped anyway.</para>
    /// </summary>
    /// <param name="hub">Any hub in the mesh; the execution hub is resolved from its mesh root.</param>
    /// <returns>The shared execution hub, or <c>null</c> while the mesh is disposing.</returns>
    public static IMessageHub? NodeOperationExecutionHub(this IMessageHub hub)
    {
        var mesh = hub.GetMeshHub();
        // Teardown: never materialise a hub during disposal (HostedHubsCollection refuses it and
        // logs a warning). The caller falls back to the historical target so the shutdown path
        // behaves as before.
        if (mesh.RunLevel >= MessageHubRunLevel.DisposeHostedHubs)
            return null;

        var routingService = mesh.ServiceProvider.GetService<IRoutingService>();
        // 🚨 INHERIT THE ROUTER'S PERMISSION EVALUATOR. A hub's configuration starts EMPTY —
        // MessageHubExtensions.CreateMessageHub builds a fresh MessageHubConfiguration and nothing
        // is inherited from the parent — and HubPermissionExtensions.ResolveEvaluator does NOT walk
        // the parent chain: `hub.Configuration.Get<EffectivePermissionsDelegate>() ??
        // DefaultEvaluator`, whose default returns Permission.All (no gating). So moving node CRUD
        // onto a hub that did not copy the evaluator would make RlsNodeValidator grant EVERY write.
        // Copying the mesh hub's own delegate keeps the gate byte-for-byte what it was on the
        // router — and keeps a mesh deliberately built WITHOUT RLS ungated, exactly as before.
        // (Pinned by OwnerlessPartitionRepairTest: without this the stranger's create succeeds.)
        var permissionEvaluator = mesh.Configuration.Get<EffectivePermissionsDelegate>();
        return mesh.GetHostedHub(
            NodeOperationHubAddress(mesh),
            config =>
            {
                // Same wiring as SessionHubResolver's MCP session hub: its own IWorkspace (the
                // node-operation handlers reach mesh-node streams through it) plus the routing
                // registration that makes responses land here cross-silo.
                config = config
                    // 🚨 SHARE THE MESH HUB'S TYPE REGISTRY — this hub is the mesh's serialization
                    // identity for node content, not a separate one. A hub LEARNS a content type as
                    // a serialization side effect (PolymorphicTypeInfoResolver auto-registers an
                    // unregistered non-collectible type under its short name), and that warms only
                    // the SERIALISING hub. Node CRUD used to run on the mesh hub, so the mesh
                    // registry is where every dynamically-registered content type landed — and the
                    // `cache/{meshId}` hub, whose registry chains to it, is what reads node Content
                    // back for validators and views. Give this hub a private child registry instead
                    // and the mesh (hence the cache) never learns the type: `$type` fails to resolve
                    // and Content degrades to an untyped JsonElement, so `Content is T` goes false —
                    // update validators stop firing (NodeOperationsWithUpdateValidatorTest) and
                    // views render empty. Exactly the `Source/…` NodeType content shape from the
                    // production ROUTER_TRAFFIC line, so this is a live risk, not a test artefact.
                    // Sharing keeps the learning byte-for-byte where it was before the retarget.
                    .WithTypeRegistry(mesh.TypeRegistry)
                    .AddData()
                    .WithNodeOperationExecution()
                    .WithInitialization(h =>
                    {
                        if (routingService is not null)
                            h.RegisterForDisposal(routingService.RegisterStream(h));
                    });
                return permissionEvaluator is null
                    ? config
                    : config.WithPermissionEvaluator(permissionEvaluator);
            },
            HostedHubCreation.Always);
    }

    private static Address NodeOperationFallbackTarget(IMessageHub hub)
        => hub.NodeOperationExecutionHub()?.Address ?? hub.GetMeshHub().Address;

    /// <summary>
    /// The hub a node-operation request/response exchange should be ISSUED ON. The caller's own hub
    /// — except when that hub is the ROOT MESH HUB, the mesh's ROUTER: a request posted there makes
    /// the router an END of the delivery in both directions (the request goes out stamped
    /// <c>Sender = mesh/{id}</c> and its response is addressed straight back at <c>mesh/{id}</c>),
    /// which is exactly what the <c>ROUTER_TRAFFIC</c> detector reports — and, for a target-less
    /// request, EXECUTES the work on the router's single-threaded action block, starving the
    /// routing it exists to do.
    ///
    /// <para>This is the one shared seam for every mesh-singleton service that takes the DI-injected
    /// <see cref="IMessageHub"/> (which in the mesh's root container IS the router) and issues
    /// request/response work on it: the plugin-catalog boot services, the log-incident ingest, the
    /// content importers, one-shot <c>GetMeshNode</c> reads. They all hop onto
    /// <see cref="NodeOperationExecutionHub"/> — the mesh's dedicated off-router execution hub,
    /// routing-registered so responses land on it cross-silo, sharing the mesh's type registry and
    /// permission evaluator. For any hub that is NOT the router this returns the hub unchanged, so
    /// portal/session/import-hub callers keep their identity byte-for-byte.</para>
    ///
    /// <para>Identity is unaffected: the ambient <c>AccessService</c> is the mesh-wide singleton
    /// every hosted hub's provider chains to, so an <c>ImpersonateAsSystem</c> (or any ambient
    /// context) active at Subscribe time is read identically by this hub's post pipeline.</para>
    ///
    /// <para>Falls back to the hub itself only while the mesh is tearing down
    /// (<see cref="NodeOperationExecutionHub"/> returns <c>null</c>) — the historical behaviour, at
    /// a point where the operation is being dropped anyway.</para>
    /// </summary>
    /// <param name="hub">The hub the caller holds — returned unchanged unless it is the root mesh hub.</param>
    /// <returns>The off-router issuing hub.</returns>
    public static IMessageHub NodeOperationIssuingHub(this IMessageHub hub) =>
        string.Equals(hub.Address.Type, AddressExtensions.MeshType, StringComparison.Ordinal)
            ? hub.NodeOperationExecutionHub() ?? hub
            : hub;

    /// <summary>
    /// Address-id prefix of the mesh's dedicated READ-issuing hub. A <c>portal/</c> address for the
    /// same reason <see cref="NodeOperationHubPrefix"/> is one: <c>portal</c> is already a
    /// stream-routed address type, so a reply addressed here is dispatched cross-silo by the
    /// existing routing rules — no new address type, no new routing rule.
    /// </summary>
    private const string ReadIssuingHubPrefix = "reads-";

    /// <summary>
    /// The address of <paramref name="mesh"/>'s dedicated read-issuing hub. Pure address
    /// arithmetic — it does NOT materialise the hub.
    /// </summary>
    private static Address ReadIssuingHubAddress(IMessageHub mesh) =>
        AddressExtensions.CreatePortalAddress($"{ReadIssuingHubPrefix}{mesh.Address.Id}");

    /// <summary>
    /// The mesh's ONE dedicated read-issuing hub — <c>portal/reads-{meshId}</c>, hosted by the mesh
    /// hub, created on first use and shared thereafter.
    ///
    /// <para>🚨 <b>It deliberately registers NO handlers.</b> That is the whole point: the only
    /// thing its single-threaded action block ever dispatches is the REPLY to a read a caller is
    /// waiting on, so a bounded read cannot be starved by unrelated work. Contrast
    /// <see cref="NodeOperationExecutionHub"/>, which is the mesh's node-CRUD EXECUTION hub — every
    /// <c>CreateNodeRequest</c>/<c>CreateOrUpdateNodeRequest</c> in the mesh runs on its block, one
    /// at a time, and the turn loop does not advance until the current turn's observable completes
    /// (<c>MessageService.DrainOne</c>).</para>
    ///
    /// <para>Everything else is wired exactly as the execution hub is, so the two differ in
    /// precisely one respect: it shares the mesh hub's TYPE REGISTRY (a hub with a private registry
    /// never learns a dynamically-registered content type, and the payload degrades to an untyped
    /// <c>JsonElement</c>), it inherits the mesh hub's PERMISSION EVALUATOR (a hub's configuration
    /// starts empty and <c>ResolveEvaluator</c> does not walk the parent chain, so an uncopied
    /// evaluator silently grants <see cref="Permission.All"/>), and it registers itself with the
    /// ROUTING SERVICE so replies land on it cross-silo.</para>
    ///
    /// <para>Returns <c>null</c> only when the hub cannot be materialised (the mesh is already
    /// tearing down). <see cref="ReadIssuingHub"/> then falls back to the caller's own hub — which,
    /// for a router caller, puts the router on an end of the read (#7136); a caller that can settle
    /// the read without posting uses <see cref="TryReadIssuingHub"/> instead.</para>
    /// </summary>
    /// <param name="hub">Any hub in the mesh; the read hub is resolved from its mesh root.</param>
    /// <returns>The shared read-issuing hub, or <c>null</c> while the mesh is disposing.</returns>
    public static IMessageHub? MeshReadHub(this IMessageHub hub)
    {
        var mesh = hub.GetMeshHub();
        // Teardown: never materialise a hub during disposal (HostedHubsCollection refuses it and
        // logs a warning). The caller falls back to its own hub, at which point the read is being
        // abandoned anyway.
        if (mesh.RunLevel >= MessageHubRunLevel.DisposeHostedHubs)
            return null;

        var routingService = mesh.ServiceProvider.GetService<IRoutingService>();
        var permissionEvaluator = mesh.Configuration.Get<EffectivePermissionsDelegate>();
        return mesh.GetHostedHub(
            ReadIssuingHubAddress(mesh),
            config =>
            {
                config = config
                    .WithTypeRegistry(mesh.TypeRegistry)
                    .WithInitialization(h =>
                    {
                        if (routingService is not null)
                            h.RegisterForDisposal(routingService.RegisterStream(h));
                    });
                return permissionEvaluator is null
                    ? config
                    : config.WithPermissionEvaluator(permissionEvaluator);
            },
            HostedHubCreation.Always);
    }

    /// <summary>
    /// The hub a bounded, request/response READ must be ISSUED ON — the caller's own hub, except
    /// when that hub is the ROOT MESH HUB (the router), where the read hops onto
    /// <see cref="MeshReadHub"/>.
    ///
    /// <para>🚨 <b>Why this is not <see cref="NodeOperationIssuingHub"/>.</b> Both exist to keep the
    /// router from being an end of a delivery, and for a WRITE the node-operation seam is right: a
    /// target-less <c>CreateOrUpdateNodeRequest</c> posted there EXECUTES on the mesh's node-CRUD
    /// hub, and a write ack arriving after the writes queued ahead of it is the ordering that hub
    /// exists to impose. A READ is the opposite case. It is bounded (<see cref="ReadBudget"/>), a
    /// person is usually waiting on it, and it shares nothing with node CRUD but the action block —
    /// so issuing it on the execution hub means its reply, once delivered, waits in that block's
    /// buffer behind every write in flight. The turn loop advances only when the current turn's
    /// observable completes, so a bulk node-CRUD burst (a content upload's per-file indexing, a
    /// package install, a bake) holds the reply for as long as the burst lasts and the read's
    /// budget expires on an answer that already arrived. On <c>/api/content</c> that is the
    /// ~10.3 s-then-503 of <see href="https://github.com/Systemorph/MeshWeaver/issues/2901">#2901</see>
    /// — see <c>Doc/Architecture/ContentRoute503</c>.</para>
    ///
    /// <para>For any hub that is NOT the router this returns the hub unchanged, so a per-node,
    /// portal, session or import-hub caller keeps its identity byte-for-byte — those are real
    /// actors whose own block is the right place for their own replies.</para>
    ///
    /// <para>Identity is unaffected: the ambient <c>AccessService</c> is the mesh-wide singleton
    /// every hosted hub's provider chains to, so an <c>ImpersonateAsSystem</c> (or any ambient
    /// context) active at Subscribe time is read identically by this hub's post pipeline.</para>
    /// </summary>
    /// <param name="hub">The hub the caller holds — returned unchanged unless it is the root mesh hub.</param>
    /// <returns>The off-router read-issuing hub.</returns>
    public static IMessageHub ReadIssuingHub(this IMessageHub hub) =>
        hub.TryReadIssuingHub() ?? hub;

    /// <summary>
    /// <see cref="ReadIssuingHub"/> without its last-resort fallback: the caller's own hub when it
    /// is not the router, the shared read hub (<see cref="MeshReadHub"/>) when it is — and
    /// <c>null</c> when the caller IS the router and that hub cannot be had (the mesh is past
    /// <see cref="MessageHubRunLevel.DisposeHostedHubs"/>, or its construction faulted).
    ///
    /// <para>🚨 <b>Why the null matters.</b> <see cref="ReadIssuingHub"/> answers that case with the
    /// router itself, so a read issued through it in the teardown window LEAVES THE ROUTER — exactly
    /// the <c>ROUTER_TRAFFIC ORIGIN</c> line of
    /// <see href="https://github.com/Systemorph/MeshWeaver/issues/7136">#7136</see>
    /// (<c>GetDataRequest was POSTED with the mesh hub as sender</c>). A caller that can settle the
    /// read without posting — <c>GetMeshNodeOutcome</c> answers it
    /// <see cref="NodeReadStatus.Unavailable"/> — takes this overload and never puts the router on
    /// an end of the delivery.</para>
    /// </summary>
    /// <param name="hub">The hub the caller holds — returned unchanged unless it is the root mesh hub.</param>
    /// <returns>The off-router read-issuing hub, or <c>null</c> when the caller is the router and
    /// no off-router hub can be materialised.</returns>
    public static IMessageHub? TryReadIssuingHub(this IMessageHub hub) =>
        string.Equals(hub.Address.Type, AddressExtensions.MeshType, StringComparison.Ordinal)
            ? hub.MeshReadHub()
            : hub;

    /// <summary>
    /// Address-id prefix of the mesh's dedicated STREAM-SUBSCRIBING hub. A <c>portal/</c> address
    /// for the same reason <see cref="NodeOperationHubPrefix"/> and
    /// <see cref="ReadIssuingHubPrefix"/> are: <c>portal</c> is already a stream-routed address
    /// type, so an owner's fan-out addressed here is dispatched cross-silo by the existing routing
    /// rules — no new address type, no new routing rule.
    /// </summary>
    private const string StreamHubPrefix = "streams-";

    /// <summary>
    /// The address of <paramref name="mesh"/>'s dedicated stream-subscribing hub. Pure address
    /// arithmetic — it does NOT materialise the hub.
    /// </summary>
    private static Address StreamHubAddress(IMessageHub mesh) =>
        AddressExtensions.CreatePortalAddress($"{StreamHubPrefix}{mesh.Address.Id}");

    /// <summary>
    /// The mesh's ONE dedicated stream-subscribing hub — <c>portal/streams-{meshId}</c>, hosted by
    /// the mesh hub, created on first use and shared thereafter.
    ///
    /// <para>🚨 <b>Why a THIRD hub and not one of the other two seams
    /// (<see href="https://github.com/Systemorph/MeshWeaver/issues/4614">#4614</see>).</b> A
    /// SUBSCRIPTION is not a bounded request/response, and its sender is not incidental. The
    /// address a <c>SubscribeRequest</c> leaves from IS the subscriber the owner keys its
    /// per-subscriber stream by: it is the target of the <c>SubscribeAck</c>
    /// (<c>ResponseFor(delivery)</c>), of every outbound <c>DataChangedEvent</c>
    /// (<c>WithTarget(request.Subscriber)</c>), of <c>StreamErrorEvent</c> and of the
    /// <c>StreamEndedEvent</c> announcement — and it is also the hub that HOSTS the
    /// <c>sync/{streamId}</c> sub-hub those frames must be routed to by
    /// <c>DataExtensions.RouteStreamMessage</c>. So the subscriber hub has to be a real actor with
    /// the data plugin on it. <see cref="MeshReadHub"/> deliberately registers NO handlers — it
    /// would receive the fan-out and route it nowhere — and
    /// <see cref="NodeOperationExecutionHub"/> runs every create/upsert in the mesh one turn at a
    /// time, which is the #2901 queueing a rendered frame must not sit behind.</para>
    ///
    /// <para><b>Wired like the node-stream cache's own <c>cache/{meshId}</c> hub</b>
    /// (<c>MeshNodeStreamCache</c>), which is the process-wide precedent for exactly this: a
    /// mesh-singleton that needs to be a stream SUBSCRIBER and therefore refuses to let the router
    /// be one. It shares the mesh hub's TYPE REGISTRY (a hub with a private registry never learns a
    /// dynamically-registered content type, and the payload degrades to an untyped
    /// <c>JsonElement</c>), inherits the mesh hub's PERMISSION EVALUATOR (a hub's configuration
    /// starts empty and <c>ResolveEvaluator</c> does not walk the parent chain, so an uncopied
    /// evaluator silently grants <see cref="Permission.All"/>), inherits the mesh hub's POSTING
    /// IDENTITY (the hosted <c>sync/{id}</c> sub-hubs take it from their host — a background
    /// <c>UpdateStreamRequest</c> from a "User but no user" hub fails the never-null AccessContext
    /// guard in a storm), carries <c>AddData()</c> for the workspace and the stream route, and
    /// registers itself with the ROUTING SERVICE so the fan-out lands on it cross-silo.</para>
    ///
    /// <para>🚨 <b>Returns <c>null</c> for a TEARDOWN RACE ONLY, and that is why it asks
    /// <see cref="IMessageHub.TryGetHostedHub"/> rather than the plain overload.</b>
    /// <c>GetHostedHub</c> answers null for conditions that belong at opposite log levels (#3243),
    /// and here they call for opposite BEHAVIOUR: a mesh going down means the subscription is being
    /// abandoned anyway, so falling back to the caller's own hub costs nothing — while a
    /// configuration that THREW would, under the same <c>?? hub</c>, silently put the subscription
    /// back on the router, which is the exact defect this seam exists to prevent, with the real
    /// error swallowed. So a fault is THROWN: <c>RenderResolvedArea</c> builds the stream inside an
    /// <c>Observable.Defer</c>, so the throw surfaces as the render's own <c>"Error: …"</c> instead
    /// of a silently-degraded success. (Copilot on #4622.)</para>
    /// </summary>
    /// <param name="hub">Any hub in the mesh; the stream hub is resolved from its mesh root.</param>
    /// <returns>The shared stream-subscribing hub, or <c>null</c> while the mesh is disposing.</returns>
    /// <exception cref="InvalidOperationException">The hub could not be constructed for a reason
    /// that is NOT a shutdown race — a faulted configuration, or an unclassified null.</exception>
    public static IMessageHub? MeshStreamHub(this IMessageHub hub)
    {
        var mesh = hub.GetMeshHub();
        // Teardown: never materialise a hub during disposal (HostedHubsCollection refuses it and
        // logs a warning). The caller falls back to its own hub, at which point the subscription is
        // being abandoned anyway.
        if (mesh.RunLevel >= MessageHubRunLevel.DisposeHostedHubs)
            return null;

        var routingService = mesh.ServiceProvider.GetService<IRoutingService>();
        var permissionEvaluator = mesh.Configuration.Get<EffectivePermissionsDelegate>();
        var result = mesh.TryGetHostedHub(
            StreamHubAddress(mesh),
            config =>
            {
                config = config
                    .WithTypeRegistry(mesh.TypeRegistry)
                    .WithPostingIdentity(mesh.Configuration.PostingIdentity)
                    .AddData()
                    .WithInitialization(h =>
                    {
                        if (routingService is not null)
                            h.RegisterForDisposal(routingService.RegisterStream(h));
                    });
                return permissionEvaluator is null
                    ? config
                    : config.WithPermissionEvaluator(permissionEvaluator);
            },
            HostedHubCreation.Always);

        if (result.Hub is not null)
            return result.Hub;
        if (result.IsShutdownRace)
            return null;
        throw new InvalidOperationException(
            $"The mesh's stream-subscribing hub ({StreamHubAddress(mesh)}) could not be created "
            + $"({result.Outcome}). Falling back to the caller's hub would put the subscription on "
            + "the ROUTER — the defect this seam exists to prevent — so the subscription is "
            + "refused instead.",
            result.Error);
    }

    /// <summary>
    /// The hub a REMOTE SYNCHRONIZATION STREAM must be SUBSCRIBED FROM — the caller's own hub,
    /// except when that hub is the ROOT MESH HUB (the router), where the subscription hops onto
    /// <see cref="MeshStreamHub"/>.
    ///
    /// <para>🚨 This seam is the one fix for the whole
    /// <see href="https://github.com/Systemorph/MeshWeaver/issues/4614">#4614</see> /
    /// <see href="https://github.com/Systemorph/MeshWeaver/issues/4615">#4615</see> /
    /// <see href="https://github.com/Systemorph/MeshWeaver/issues/4617">#4617</see> cluster,
    /// because those three are ONE delivery family seen from both ends: the subscriber posts the
    /// <c>SubscribeRequest</c> (#4614's <c>sender: mesh/{id}</c>) and the owner then answers that
    /// same address with the <c>SubscribeAck</c> (#4615's <c>target: mesh/{id}</c>), the
    /// <c>DataChangedEvent</c>s and the <c>StreamEndedEvent</c> (#4617). Hopping any of the REPLIES
    /// is not available — a reply goes where the request came from, by definition — so the sender
    /// of the subscribe is the only address in the family a caller may choose, and choosing it
    /// silences all four report shapes at once.</para>
    ///
    /// <para>For any hub that is NOT the router this returns the hub unchanged, so a per-node,
    /// portal, MCP-session or Blazor-circuit subscriber keeps its identity byte-for-byte — which
    /// matters here more than for the other two seams, because the subscriber address is also the
    /// key the owner's per-subscriber bookkeeping and the workspace's remote-stream cache use.</para>
    /// </summary>
    /// <param name="hub">The hub the caller holds — returned unchanged unless it is the root mesh hub.</param>
    /// <returns>The off-router stream-subscribing hub.</returns>
    public static IMessageHub StreamSubscribingHub(this IMessageHub hub) =>
        string.Equals(hub.Address.Type, AddressExtensions.MeshType, StringComparison.Ordinal)
            ? hub.MeshStreamHub() ?? hub
            : hub;


    /// <summary>
    /// Registers handlers for mesh node operations. Idempotent — calling twice on the
    /// same configuration is a no-op on the second call. Without this guard, every
    /// extra call would add a duplicate set of handlers; each delivery would invoke
    /// HandleCreateNodeRequest/Update/etc. twice, producing two responses per request
    /// (the second one observing the side-effects of the first → spurious
    /// "Node already exists"/"Node not found" failures). Concrete trigger: any hub
    /// that gets both <see cref="MeshBuilder"/>'s <c>AddMesh</c> and
    /// <c>AddDefaultLayoutAreas</c> (which calls <c>AddMeshDataSource</c>, which
    /// calls this).
    /// </summary>
    public static MessageHubConfiguration WithNodeOperationHandlers(this MessageHubConfiguration config)
    {
        if (config.Get<NodeOperationHandlersMarker>() is not null)
            return config;
        return config
            .Set(new NodeOperationHandlersMarker())
            .AddMeshTypes()
            .WithHandler<CreateNodeRequest>(HandleCreateNodeRequest)
            .WithHandler<CreateNodesRequest>(HandleCreateNodesRequest)
            .WithHandler<CreateOrUpdateNodeRequest>(HandleCreateOrUpdateNodeRequest)
            .WithHandler<DeleteNodeRequest>(HandleDeleteNodeRequest)
            .WithHandler<ValidateDeleteRequest>(HandleValidateDeleteRequest)
            .WithHandler<ReleaseDeleteSeal>(HandleReleaseDeleteSeal)
            .WithHandler<MoveNodeRequest>(HandleMoveNodeRequest)
            .WithHandler<CopyNodeRequest>(HandleCopyNodeRequest)
            .WithHandler<HeartBeatEvent>(HandleHeartBeat);
    }

    /// <summary>
    /// Registers only the <see cref="HeartBeatEvent"/> handler. Use on hubs that
    /// should swallow heartbeats silently (e.g. per-node hubs spawned from a
    /// NodeType's configuration) without pulling in the full node-operation
    /// handler set. Without this handler the message service logs a warning per
    /// heartbeat, so targets that receive heartbeats but don't need to keep an
    /// Orleans grain alive should still register it as a no-op.
    /// </summary>
    public static MessageHubConfiguration WithHeartBeatHandler(this MessageHubConfiguration config)
        => config.WithHandler<HeartBeatEvent>(HandleHeartBeat);

    /// <summary>
    /// Handles HeartBeatEvent: signals the Orleans grain to delay deactivation.
    /// Walks up the parent hub chain because GrainKeepAliveCallback is set on the
    /// grain's top-level hub, not on child hubs (threads, messages, _Exec).
    /// In monolith mode, no GrainKeepAliveCallback is registered → no-op.
    /// </summary>
    private static IMessageDelivery HandleHeartBeat(
        IMessageHub hub, IMessageDelivery<HeartBeatEvent> delivery)
    {
        var current = hub;
        while (current != null)
        {
            var callback = current.Configuration.Get<GrainKeepAliveCallback>();
            if (callback != null)
            {
                // Debug, NOT Information: this fires once per HeartBeatEvent (per sync stream,
                // every 45s). At the accumulation scale a wedge produces (hundreds-to-thousands
                // of live streams) an Information line here was ~11% of the pod's CPU (console
                // logger) and pure Loki ingest noise — the heartbeat itself is the signal, the
                // log line is diagnostics.
                var logger = hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("MeshWeaver.GrainKeepAlive");
                // Debug, NOT Information: this fires for EVERY sync-stream keep-alive heartbeat on EVERY
                // open stream, every heartbeat interval — the single highest-volume log line on a busy
                // portal (≈half of all log lines + ~11% of CPU under load, measured via dotnet-trace on
                // the wedged e2e portal: ConsoleLoggerProcessor.ProcessLogQueue). At Information it ships
                // to Loki on every tick and bleeds ingest budget for zero diagnostic value (a grain
                // staying alive is the expected steady state). Keep it at Debug for when a deactivation
                // is actually being investigated.
                logger?.LogDebug("HeartBeat: keeping grain alive for {Hub} (callback on {Parent})",
                    hub.Address, current.Address);
                callback.KeepAlive();
                break;
            }
            var parent = current.Configuration.ParentHub;
            if (parent == current) break;
            current = parent;
        }
        AnswerAHeartbeatForAStreamThisOwnerDoesNotServe(hub, delivery);
        return delivery.Processed();
    }

    /// <summary>
    /// 🚨 The owner's half of the sync-stream liveness check (#6047, #5011). A subscriber's
    /// heartbeat names the stream it believes this owner serves
    /// (<see cref="HeartBeatEvent.StreamId"/>). When this activation serves no such stream — the
    /// address was handed off or recycled and the previous activation's goodbye never reached the
    /// subscriber (it rides the router a lingering host has already refused) — the subscriber holds
    /// a read that receives nothing, and before this its ONLY way to learn so was its own process's
    /// change notification (PostgreSQL LISTEN). Answering with <see cref="StreamEndedEvent"/> sends it
    /// through the re-ask it already has for an announced end (bounded, teardown-gated, run as
    /// System), so the held read follows its owner with no dependency on the change feed.
    ///
    /// <para>Silent in every other case, exactly as before: a heartbeat with no stream id (an
    /// <c>_Exec</c> keep-alive, an older subscriber), a hub with no workspace, a stream this owner
    /// does serve, and an owner that is itself tearing down — a dying hub must not speak for an
    /// address it is leaving (routing a message to a deactivating grain resurrects it). Never a
    /// watchdog: one answer per heartbeat the subscriber already sends, and the subscriber names a
    /// stream only while it holds an ACKNOWLEDGED subscription, so a subscribe still in flight to a
    /// slow-initialising owner is never answered "unknown".</para>
    /// </summary>
    private static void AnswerAHeartbeatForAStreamThisOwnerDoesNotServe(
        IMessageHub hub, IMessageDelivery<HeartBeatEvent> delivery)
    {
        var streamId = delivery.Message.StreamId;
        var subscriber = delivery.Sender;
        if (string.IsNullOrEmpty(streamId) || subscriber is null)
            return;
        if (hub.RunLevel > MessageHubRunLevel.Started || hub is MessageHub { IsDisposing: true })
            return;
        if (hub.ServiceProvider.GetService<IWorkspace>() is not Workspace workspace
            || workspace.ServesClientSubscription(subscriber, streamId))
            return;
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("MeshWeaver.GrainKeepAlive");
        logger?.LogInformation(
            "HeartBeat: {Owner} serves no stream {StreamId} for {Subscriber} — this activation never "
            + "received that subscription (hand-off / recycle the subscriber was not told about); "
            + "announcing its end so the subscriber re-subscribes",
            hub.Address, streamId, subscriber);
        // Issued from the stream seam (#4614/#4617): a heartbeat handled by the ROOT MESH HUB must not
        // make the router the origin of a StreamEndedEvent. For every other owner the seam is the
        // identity, and the subscriber matches the end on its StreamId alone
        // (JsonSynchronizationStream's StreamEndedEvent registration), so the sender does not change
        // what it does.
        hub.StreamSubscribingHub().Post(new StreamEndedEvent(streamId) { Activation = ShutdownNack.ActivationToken(hub) },
            o => o.WithTarget(subscriber));
    }

    /// <summary>
    /// The refusal keys the SINGULAR and the BULK create leg BOTH use, named here rather than
    /// spelled twice (#4507). A key that exists in no catalog renders as a raw
    /// <c>activity.node.…</c> token, which <c>LocalizationTest</c> cannot see — it compares the two
    /// catalogs against each other and is silent about a key that is in neither — so a typo in one
    /// of two copies would reach a reader. Every key used on exactly one leg stays inline at its
    /// site, where the sentence is.
    /// </summary>
    private const string NodeTypeNotRegisteredKey = "activity.node.create.nodeTypeNotRegistered";

    /// <inheritdoc cref="NodeTypeNotRegisteredKey"/>
    private const string ValidationFailedKey = "activity.node.create.validationFailed";

    /// <inheritdoc cref="NodeTypeNotRegisteredKey"/>
    private const string UnexpectedErrorKey = "activity.node.create.unexpectedError";

    /// <inheritdoc cref="NodeTypeNotRegisteredKey"/>
    private const string NoMeshConfigurationKey = "activity.node.create.noMeshConfiguration";

    /// <summary>
    /// The verdict a create, copy or move gives when one of its legs went silent past the mesh
    /// operation budget (<see cref="LifecycleVerdictStalledException"/>).
    /// </summary>
    private const string CreateStalledKey = "activity.node.create.stalled";

    /// <summary>
    /// The verdict a create gives when its write was not admitted to the write stage in time
    /// (<see cref="CreateWriteNotAdmittedException"/>, MeshWeaver#7464): nothing was written.
    /// </summary>
    private const string CreateWriteNotAdmittedKey = "activity.node.create.writeNotAdmitted";

    /// <summary>
    /// The verdict a create gives when its deadline passed while its write still WAITED in a store
    /// write lane (<see cref="StoreWriteTurn"/>, MeshWeaver#7464): the write was withdrawn before it
    /// started, so nothing was written.
    /// </summary>
    private const string CreateWriteWithdrawnKey = "activity.node.create.writeWithdrawn";

    /// <summary>
    /// The refusal a create gives when one of its creation validators COMPLETED WITHOUT A VERDICT
    /// (#6391) — no verdict is not consent, so the create is refused <c>Unavailable</c>.
    /// </summary>
    private const string ValidatorGaveNoVerdictKey = "activity.node.create.validatorGaveNoVerdict";

    /// <summary>
    /// The verdict a create gives when its row is written but a post-creation handler has not
    /// finished by the deadline — written, outcome unknown, nothing cancelled or rolled back.
    /// </summary>
    private const string CreatePostCreationOutcomeUnknownKey = "activity.node.create.postCreationOutcomeUnknown";

    // The stages of HandleCreateNodeRequest's detached chain, in order. Recorded on the request's
    // fate trail (CREATE_STAGE …) and named in a stalled verdict, so a create that went silent says
    // WHERE — the one thing the #6149 trail (`CREATE_CHAIN_SUBSCRIBED → HANDLER_EXIT`) could not.
    private const string CreateStageAuthorshipSource = "authorship-source";
    private const string CreateStageExistenceRead = "existence-read";
    private const string CreateStagePartitionBootstrap = "partition-bootstrap";
    private const string CreateStageWriteGuards = "write-guards";
    private const string CreateStageValidators = "validators";
    private const string CreateStageNodeTypeResolution = "nodetype-resolution";
    private const string CreateStageWriteAdmission = "write-admission";
    private const string CreateStageWrite = "write";
    private const string CreateStagePostCreationHandlers = "post-creation-handlers";

    /// <summary>
    /// What a stalled create's store-write state means, for its Error line (MeshWeaver#7464): at stage
    /// <c>write</c>, whether the store lane had STARTED the insert (it may commit later) or the write
    /// never reached a lane (it parked before the store); at any other stage the store was not reached.
    /// </summary>
    /// <param name="stage">The stage the create stalled at.</param>
    /// <param name="state">Where the create's store write was when the deadline passed.</param>
    /// <returns>A short explanation naming which leg was silent.</returns>
    internal static string DescribeStoreWrite(string stage, StoreWriteTurnState state) =>
        (stage, state) switch
        {
            (CreateStageWrite, StoreWriteTurnState.Started) =>
                "the store lane had started the insert and it did not finish in time — it may still commit, so read the target before retrying",
            (CreateStageWrite, StoreWriteTurnState.LeafReturned) =>
                "the store lane's insert had already RETURNED (the row may be committed) - what held this create past its deadline ran AFTER the insert, inside the lane's turn: the change-feed publish and the rest of the create's chain, not the store - read the target before retrying",
            (CreateStageWrite, StoreWriteTurnState.NotQueued) =>
                "the write never reached a store write lane — it parked before the store, or the store has no lane",
            (CreateStageWrite, _) =>
                "the write was in the store lane but could not be withdrawn",
            _ => "the create had not reached its store write",
        };

    // Rx's LocalScheduler keeps a cancelled absolute-deadline WorkItem in its priority queue
    // until the deadline. The WorkItem retains Timeout.Absolute._, including its fallback
    // observable. Keep that fallback's closure separate from the lifecycle handler's closure:
    // the latter owns the hub, request, and services and would otherwise keep a disposed mesh
    // alive for the whole operation budget even when the operation completed immediately.
    // ONE tracker for every lifecycle deadline (create, copy, move): a fallback written as a
    // lambda inside the handler shares the handler's display class — and with it the hub —
    // because C# hoists every captured local of a scope into one closure object. The fallback
    // must therefore be BUILT here, so its Defer closes over this tracker alone.
    private sealed class LifecycleStageProgress(
        string operation, string subject, TimeSpan budget, string initialStage, Action<TimeoutTerminal> reportTimeout)
    {
        private string stage = initialStage;
        // WHEN each stage was entered (#9855): a stalled verdict named only the stage it ended in, so
        // a move that stalled at delete-source could not say whether the delete was slow or the copy
        // had spent the budget before it. The timeline answers that from the one line that is logged.
        private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        private ImmutableList<(string Stage, TimeSpan At)> entered = [(initialStage, TimeSpan.Zero)];

        public void Enter(string next)
        {
            System.Threading.Volatile.Write(ref stage, next);
            var at = clock.Elapsed;
            ImmutableInterlocked.Update(ref entered, list => list[^1].Stage == next ? list : list.Add((next, at)));
        }

        /// <summary>Every stage entered so far, with the seconds after the request it was entered at.</summary>
        internal string Timeline() => DescribeTimeline(System.Threading.Volatile.Read(ref entered));

        /// <summary>
        /// The operation asked for one target write. Never taken back: a withdrawn create answers at once,
        /// and a list it left on answering lost it before the verdict could count it.
        /// </summary>
        public void Issued(string path) => ImmutableInterlocked.Update(ref issued, paths => paths.Add(path));

        // HOW FAR the target writes got (MeshWeaver#10467): the paths still outstanding, cut at ten, could
        // not tell a copy that was writing steadily but too slowly from one that a single leg had stopped.
        private int planned;
        private ImmutableHashSet<string> issued = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        private ImmutableDictionary<string, TimeSpan> landed =
            ImmutableDictionary.Create<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        private ImmutableHashSet<string> failed = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);
        private MeshWeaver.Mesh.Threading.CopyCreates? creates;

        /// <summary>The copy's creates: those that have not started are withdrawn when the deadline fires.</summary>
        public void Withdraws(MeshWeaver.Mesh.Threading.CopyCreates? group) => creates = group;

        /// <summary>How many target writes the operation makes in all.</summary>
        public void Planned(int count) => System.Threading.Volatile.Write(ref planned, count);

        /// <summary>One target write was answered as written, now.</summary>
        public void Landed(string path)
        {
            var at = clock.Elapsed;
            ImmutableInterlocked.Update(ref landed, writes => writes.SetItem(path, at));
        }

        /// <summary>One target write was answered with a failure. The operation goes on with the others.</summary>
        public void Failed(string path) => ImmutableInterlocked.Update(ref failed, paths => paths.Add(path));

        private string Describe()
        {
            var current = System.Threading.Volatile.Read(ref stage);
            var total = System.Threading.Volatile.Read(ref planned);
            if (total == 0)
                return current;
            // First the decision, then the counts: after GiveUp no further write starts, so what was asked
            // for and had not started is final. `landed` is read last, and a write that landed in between
            // counts as written, not as running. Every planned write is in exactly one of the groups.
            // `failed` is read before GiveUp: a withdrawn write is answered with a failure too.
            var refused = System.Threading.Volatile.Read(ref failed);
            var givenUp = creates?.GiveUp();
            var asked = System.Threading.Volatile.Read(ref issued);
            var neverIssued = total - asked.Count;
            var written = System.Threading.Volatile.Read(ref landed);
            var unanswered = asked.Where(p => !written.ContainsKey(p) && !refused.Contains(p)).ToImmutableArray();
            var running = unanswered.Where(p => givenUp?.Started.Contains(p) != false).ToImmutableArray();
            var withdrawn = unanswered.Except(running)
                .Select(p => (Path: p, Stage: givenUp?.Withdrawn.GetValueOrDefault(p) ?? "not begun"))
                .ToImmutableArray();
            return $"{current} ({DescribeWrites(total, written.Values.ToImmutableArray(), running, withdrawn, neverIssued, refused)})";
        }

        public IObservable<T> StalledVerdict<T>() => Observable.Defer(() =>
        {
            var stalled = new LifecycleVerdictStalledException(operation, subject, Describe(), budget, Timeline());
            reportTimeout(new TimeoutTerminal(TimeoutTerminalKinds.LifecycleStalled, subject, stalled.Message));
            return Observable.Throw<T>(stalled);
        });
    }

    /// <summary>
    /// How far a copy's target writes had got when its deadline fired: how many of how many are at the
    /// target, when the first and the last of them were written, which are still being written (the first
    /// ten by name), and how many were withdrawn before they started.
    /// </summary>
    /// <param name="planned">How many writes the copy makes in all.</param>
    /// <param name="landed">When each write was answered as written, counted from the request.</param>
    /// <param name="running">The target paths whose write had started and has not been answered.</param>
    /// <param name="withdrawn">The target paths that were withdrawn, each with the stage it was waiting at.</param>
    /// <param name="neverIssued">How many writes the copy had not even asked for yet.</param>
    /// <param name="failed">The target paths whose write was answered with a failure before the deadline.</param>
    /// <returns>The sentence part the stalled verdict puts in parentheses behind its stage.</returns>
    internal static string DescribeWrites(
        int planned, IReadOnlyCollection<TimeSpan> landed, IReadOnlyCollection<string> running,
        IReadOnlyCollection<(string Path, string Stage)> withdrawn, int neverIssued,
        IReadOnlyCollection<string> failed)
    {
        const int named = 10;
        var progress = landed.Count == 0
            ? $"0 of {planned} written"
            : FormattableString.Invariant(
                $"{landed.Count} of {planned} written, the first at {landed.Min().TotalSeconds:0.0}s and the last at {landed.Max().TotalSeconds:0.0}s");
        var more = running.Count > named ? $" and {running.Count - named} more" : "";
        var writing = running.Count == 0
            ? ""
            : $"; {running.Count} still being written: {string.Join(", ", running.Order(StringComparer.Ordinal).Take(named))}{more}";
        var stages = withdrawn.GroupBy(w => w.Stage, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Count()} waiting at {g.Key}, first {g.Select(w => w.Path).Order(StringComparer.Ordinal).First()}")
            .Concat(neverIssued > 0 ? new[] { $"{neverIssued} not asked for yet" } : Array.Empty<string>());
        var notWritten = withdrawn.Count + Math.Max(0, neverIssued);
        var taken = notWritten == 0
            ? ""
            : $"; {notWritten} withdrawn before they started and not written ({string.Join("; ", stages)})";
        var moreFailed = failed.Count > named ? $" and {failed.Count - named} more" : "";
        var failures = failed.Count == 0
            ? ""
            : $"; {failed.Count} failed: {string.Join(", ", failed.Order(StringComparer.Ordinal).Take(named))}{moreFailed}";
        return $"{progress}{failures}{writing}{taken}";
    }

    /// <summary>
    /// Whether the steps up to a create's write left its post-creation leg less than half of the one
    /// budget they share, so a leg that did not finish is not evidence against its handlers (#10510). Pure.
    /// </summary>
    private static bool PostCreationGotLessThanHalf(TimeSpan budget, TimeSpan left) => left < budget / 2;

    /// <summary>
    /// What the post-creation leg of ONE create is doing right now — written by the leg as it
    /// enters each step, read by the verdict deadline on whatever thread the timer fires on.
    /// </summary>
    private sealed class PostCreationStage
    {
        private string current = "not started";

        public string Current => System.Threading.Volatile.Read(ref current);

        public void Enter(string detail) => System.Threading.Volatile.Write(ref current, detail);
    }

    // Observable.Timer's scheduled work likewise retains its observer after Dispose. Clear the
    // callbacks when post-creation work ends, so a cancelled deadline cannot retain its hub.
    private sealed class CreateDeadlineSignal(Action onDeadline, Action<Exception> onError)
    {
        private Action? deadline = onDeadline;
        private Action<Exception>? error = onError;

        public void Fire(long _)
        {
            System.Threading.Interlocked.Exchange(ref error, null);
            System.Threading.Interlocked.Exchange(ref deadline, null)?.Invoke();
        }

        public void Fail(Exception exception)
        {
            System.Threading.Interlocked.Exchange(ref deadline, null);
            System.Threading.Interlocked.Exchange(ref error, null)?.Invoke(exception);
        }

        public void Cancel()
        {
            System.Threading.Interlocked.Exchange(ref deadline, null);
            System.Threading.Interlocked.Exchange(ref error, null);
        }
    }

    /// <summary>
    /// The prefix of every copy verdict that is an AVAILABILITY failure rather than a refusal — a
    /// stalled leg, or a source that storage holds but the caller's query did not return. The copy's
    /// rejection vocabulary has no <c>Unavailable</c> member (it is a public enum; widening it would
    /// break exhaustive switches downstream), so this is how the move tells "retry" from "refused".
    /// </summary>
    private const string CopyUnavailablePrefix = "Copy reached no verdict:";

    /// <summary>Catalog keys for the copy and move verdicts this process authors.</summary>
    private const string CopyStalledKey = "activity.node.copy.stalled";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string CopySourceNotFoundKey = "activity.node.copy.sourceNotFound";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string CopySourceNotIndexedKey = "activity.node.copy.sourceNotIndexed";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string CopySourceUndeterminedKey = "activity.node.copy.sourceUndetermined";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveStalledKey = "activity.node.move.stalled";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveDeleteStalledKey = "activity.node.move.deleteStalled";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveCaseRenameStalledKey = "activity.node.move.caseRenameStalled";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveOntoItselfKey = "activity.node.move.ontoItself";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveIntoOwnSubtreeKey = "activity.node.move.intoOwnSubtree";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveCaseRenameRestoredKey = "activity.node.move.caseRenameRestored";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveAcrossPartitionsKey = "activity.node.move.acrossPartitionsRequiresDelete";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveAuthorshipRefusedKey = "activity.node.move.authorshipRefused";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveEntitlementUndeterminedKey = "activity.node.move.entitlementUndetermined";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string CopyAuthorshipRefusedKey = "activity.node.copy.preserveAuthorshipRefused";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string CopyAuthorshipUndeterminedKey = "activity.node.copy.preserveAuthorshipUndetermined";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveCaseRenameUnresolvedKey = "activity.node.move.caseRenameUnresolved";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveCaseRenameDeleteFailedKey = "activity.node.move.caseRenameDeleteFailed";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveCaseRenameRestoreFailedKey = "activity.node.move.caseRenameRestoreFailed";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveCaseRenameCopyUnsettledKey = "activity.node.move.caseRenameCopyUnsettled";

    /// <inheritdoc cref="CopyStalledKey"/>
    private const string MoveCaseRenameCopyWroteKey = "activity.node.move.caseRenameCopyWrote";

    /// <summary>
    /// Fully synchronous handler — returns <see cref="IMessageDelivery"/>, never <see cref="Task"/>.
    /// Its storage / change-feed leaves are ALREADY <see cref="IObservable{T}"/> (or reach the I/O
    /// boundary through <c>IIoPool</c>) and are composed via <c>SelectMany</c>/<c>Subscribe</c>; the
    /// terminal response is posted from inside the deepest callback. The handler itself returns
    /// <c>request.Processed()</c> immediately so the hub scheduler is never blocked.
    ///
    /// <para>🚨 This doc-comment used to claim the async work was wrapped in
    /// <c>Observable.FromAsync</c>. It is not, and it must not be: <c>Observable.FromAsync</c> is
    /// FORBIDDEN outside <c>IoPool</c> (it runs the synchronous prologue on the SUBSCRIBING thread —
    /// the hub scheduler — with no concurrency bound). The claim was stale and advertised a banned
    /// pattern to the next reader; corrected here rather than left for someone to copy.</para>
    ///
    /// <para>🚨 <b>Every terminal path answers — that is an invariant, not a best effort (#981).</b>
    /// The response is posted from a composed observable, so a chain that terminates WITHOUT posting
    /// would leave the requester's <c>hub.Observe</c> callback pending forever. Two things close that:
    /// <list type="number">
    ///   <item>a declined write (the <c>null</c> try-then-claim sentinel) FAULTS via
    ///     <see cref="RequireClaimedWrite"/> instead of being filtered away, so the single-adapter
    ///     path answers exactly like the composite <c>PersistenceService</c> already did;</item>
    ///   <item>the terminal <c>onCompleted</c> arm posts a failure when — and only when — nothing
    ///     emitted AND nothing answered, so an empty completion can never be silent.</item>
    /// </list>
    /// Every terminal post goes through the local <c>Respond</c>, which is what makes (2) exact.
    /// The <c>RequestFateLedger</c> trail still distinguishes a terminated chain from a merely slow
    /// one — see <c>Doc/Architecture/DebuggingMessageFlow</c>.</para>
    /// See <c>Doc/Architecture/AsynchronousCalls</c>.
    /// </summary>
    /// <summary>
    /// #7380 — a create the store could not be reached for is recorded as a pending write, so the
    /// platform re-issues it once, as the same writer, when the store answers again
    /// (<see cref="PendingWriteRecovery"/>). The ONE re-issue itself is never recorded again: a
    /// pending write that is refused a second time is reported and dropped by the recovery.
    /// </summary>
    private static void RecordPendingWrite(
        IMessageHub hub, CreateNodeRequest refused, AccessContext? writer, Exception fault, ILogger logger)
    {
        if (refused.ReissuedAfterUnavailable)
            return;
        if (hub.ServiceProvider.GetService<PendingWriteLedger>() is not { } ledger)
        {
            logger.LogWarning(
                "[CreateNode] {Path}: no PendingWriteLedger on this host, so the create refused as unavailable is "
                + "NOT recorded and nothing will re-issue it", refused.Node.Path);
            return;
        }
        ledger.Record(
                new PendingWrite(refused.Node, refused.CreatedBy, writer, DateTimeOffset.UtcNow,
                    $"{fault.GetType().Name}: {fault.Message}", refused.AuthorshipFrom, refused.Argument),
                hub.JsonSerializerOptions)
            .Subscribe(
                _ => { },
                recordFault => logger.LogError(recordFault,
                    "[CreateNode] {Path}: the create refused as unavailable could NOT be recorded as a pending write, "
                    + "so nothing will re-issue it — the writer must repeat it", refused.Node.Path));
    }

    /// <summary>
    /// #10411 — an additional node of a create (<see cref="INodePostCreationHandler.GetAdditionalNodes"/>) that
    /// the store could not be reached for: recorded as a pending write, so <see cref="PendingWriteRecovery"/>
    /// creates it once when the store answers again. Written as System, like the write it stands in for. The
    /// re-issue is an insert: a node somebody stored at the path meanwhile stands. Completes once the record is
    /// in, so the create is answered after it, and never faults: these writes do not decide the create.
    /// </summary>
    private static IObservable<MeshNode> RecordPendingAdditionalNode(
        IMessageHub hub, MeshNode additional, Exception fault, ILogger logger)
    {
        if (hub.ServiceProvider.GetService<PendingWriteLedger>() is not { } ledger)
        {
            logger.LogWarning(
                "[CreateNode] {Path}: no PendingWriteLedger on this host, so nothing writes this additional node again",
                additional.Path);
            return Observable.Empty<MeshNode>();
        }
        return ledger.Record(
                new PendingWrite(additional with { State = MeshNodeState.Active }, WellKnownUsers.System,
                    WellKnownUsers.SystemContext, DateTimeOffset.UtcNow, $"{fault.GetType().Name}: {fault.Message}"),
                hub.JsonSerializerOptions)
            .IgnoreElements()
            .Select(_ => additional)
            .Catch<MeshNode, Exception>(recordFault =>
            {
                logger.LogError(recordFault,
                    "[CreateNode] {Path}: the additional node could NOT be recorded as a pending write, so nothing "
                    + "writes it again", additional.Path);
                return Observable.Empty<MeshNode>();
            });
    }

    /// <summary>
    /// #9926 — a SINGLE create that lost the store after its write had started: recorded with the stamp of
    /// this attempt, so <see cref="PendingWriteRecovery"/> creates the node if it is missing and completes
    /// it if this attempt stored it. The caller is answered after the record is in, and is promised a
    /// settlement only when there is one.
    /// </summary>
    /// <param name="hub">The handling hub.</param>
    /// <param name="refused">The request as captured.</param>
    /// <param name="stamp">The creation stamp this attempt minted; <c>null</c> when it minted none (a
    /// carried date, a confirmation), so that a stored row could not be recognised as this attempt's.</param>
    /// <param name="writer">The context the request was delivered with.</param>
    /// <param name="fault">What the store answered.</param>
    /// <param name="logger">The create's logger.</param>
    /// <param name="answer">Answers the caller, once; told whether the outcome will be settled.</param>
    private static void RecordUnansweredCreate(
        IMessageHub hub, CreateNodeRequest refused, DateTimeOffset? stamp, AccessContext? writer, Exception fault,
        ILogger logger, Action<bool> answer)
    {
        // The one re-issue is reported by the recovery, and never recorded again.
        if (refused.ReissuedAfterUnavailable)
        {
            answer(false);
            return;
        }
        if (hub.ServiceProvider.GetService<PendingWriteLedger>() is not { } ledger)
        {
            logger.LogWarning(
                "[CreateNode] {Path}: no PendingWriteLedger on this host, so nothing settles the create whose write lost "
                + "its answer — read the node before retrying", refused.Node.Path);
            answer(false);
            return;
        }
        ledger.Record(
                new PendingWrite(refused.Node, refused.CreatedBy, writer, DateTimeOffset.UtcNow,
                    $"{fault.GetType().Name}: {fault.Message}", refused.AuthorshipFrom, refused.Argument)
                {
                    AttemptStamps = stamp is { } minted ? [minted] : [],
                    // A batch of one: its settlement is reported at the level the refusal is read at.
                    Batch = Guid.NewGuid().ToString("N"),
                },
                hub.JsonSerializerOptions)
            .Subscribe(
                _ => { },
                recordFault =>
                {
                    logger.LogError(recordFault,
                        "[CreateNode] {Path}: the create whose write lost its answer could NOT be recorded, so nothing "
                        + "settles it — read the node before retrying", refused.Node.Path);
                    answer(false);
                },
                () => answer(stamp is not null));
    }

    /// <summary>
    /// Forwards a create's <see cref="CreateNodeRequest.Argument"/> to the new node's hub, as the requester.
    ///
    /// <para>🚨 ISSUED OFF THE ROUTER (#1140). It keeps carrying the ORIGINAL requester's AccessContext as a
    /// stamped VALUE, so the target hub's permission check is against the user, whichever hub it leaves
    /// from.</para>
    /// </summary>
    private static void ForwardArgument(
        IMessageHub hub, string path, object argument, AccessContext? requester, ILogger logger)
    {
        logger.LogDebug(
            "[ArgFwd] Forwarding {ArgType} to {NodePath} (accessCtx={AccessCtx})",
            argument.GetType().Name, path, requester?.ObjectId ?? "(null)");
        var delivery = hub.NodeOperationIssuingHub().Post(argument, o =>
        {
            o = o.WithTarget(new Address(path));
            return requester is not null ? o.WithAccessContext(requester) : o;
        });
        logger.LogDebug(
            "[ArgFwd] Post returned delivery={DeliveryNull} for {ArgType} → {NodePath}",
            delivery == null ? "null" : delivery.Id, argument.GetType().Name, path);
    }

    /// <summary>
    /// #9926 — a batch create that lost the store AFTER its write had started. Whether a node was stored
    /// is not known, and a read-back that finds nothing does not settle it: the store may still commit
    /// the statement. So every node the batch attempted is recorded as a pending write that also carries
    /// the stamp of this attempt, and <see cref="PendingWriteRecovery"/> settles each of them once when
    /// the store answers again: created if it is missing, completed if this attempt stored it.
    /// </summary>
    /// <param name="hub">The handling hub.</param>
    /// <param name="requested">The nodes as the caller sent them.</param>
    /// <param name="attempted">The nodes as this request stamped and wrote them, in caller order.</param>
    /// <param name="superseded">Earlier unsettled attempts at the same paths, whose stamps still count.</param>
    /// <param name="createdBy">The resolved requester.</param>
    /// <param name="writer">The context the request was delivered with.</param>
    /// <param name="fault">What the store answered.</param>
    /// <param name="logger">The create's logger.</param>
    /// <param name="answer">Answers the caller. Runs once, after EVERY record is in the ledger (and in
    /// its journal, when there is one): a caller that retries at once must find all of them. Told
    /// <c>false</c> when a node could not be recorded: nothing settles that one, so the answer must not
    /// promise it.</param>
    private static void RecordUnansweredBatch(
        IMessageHub hub, ImmutableList<MeshNode> requested, ImmutableList<MeshNode> attempted,
        ImmutableList<PendingWrite> superseded, string? createdBy, AccessContext? writer, Exception fault, ILogger logger,
        Action<bool> answer)
    {
        if (hub.ServiceProvider.GetService<PendingWriteLedger>() is not { } ledger)
        {
            logger.LogWarning(
                "[CreateNodes] no PendingWriteLedger on this host, so nothing settles the {Count} node(s) whose write "
                + "lost its answer — read them before retrying", attempted.Count);
            answer(false);
            return;
        }
        var asSent = requested.ToDictionary(n => n.Path, StringComparer.Ordinal);
        var earlier = superseded.ToLookup(w => w.Path, StringComparer.OrdinalIgnoreCase);
        var batch = Guid.NewGuid().ToString("N");
        var refusedAt = DateTimeOffset.UtcNow;
        var allRecorded = true;
        attempted
            .Select((node, position) =>
            {
                var sent = asSent[node.Path];
                var stamps = earlier[node.Path].SelectMany(w => w.AttemptStamps).ToImmutableList();
                // A stamp the caller carried (an import) is the same on every attempt, so it cannot say
                // WHICH attempt wrote a row; only a minted one proves that the row is this one's.
                if (sent.CreatedDate == default || MeshNode.StorageStable(sent.CreatedDate) != node.CreatedDate)
                    stamps = stamps.Add(node.CreatedDate);
                return ledger.Record(
                    new PendingWrite(sent, createdBy, writer, refusedAt, $"{fault.GetType().Name}: {fault.Message}")
                    {
                        AttemptStamps = stamps,
                        Batch = batch,
                        BatchPosition = position,
                    },
                    hub.JsonSerializerOptions)
                    .Catch<System.Reactive.Unit, Exception>(recordFault =>
                    {
                        allRecorded = false;
                        logger.LogError(recordFault,
                            "[CreateNodes] {Path}: the node whose write lost its answer could NOT be recorded, so nothing "
                            + "settles it — read it before retrying", node.Path);
                        return Observable.Return(System.Reactive.Unit.Default);
                    });
            })
            .Concat()
            .Subscribe(
                _ => { },
                ex =>
                {
                    logger.LogError(ex, "[CreateNodes] recording a batch whose write lost its answer failed");
                    answer(false);
                },
                () => answer(allRecorded));
    }

    /// <summary>
    /// #9926 — decides what a refused re-issue means for a write whose first answer was lost. If the row
    /// at the path carries one of the write's own creation stamps, the first attempt WAS stored and its
    /// post-creation steps never ran: they run now, on the row as it is, so an edit made meanwhile is
    /// kept. Any other row belongs to another writer, and the outcome stays as it was.
    ///
    /// <para>🚨 A critical step that fails does NOT remove the row, unlike in a create that is still running:
    /// another writer or replica may have finished the node meanwhile. It stays and is reported. Never
    /// faults.</para>
    ///
    /// <para>Steps that have not finished within the request budget are reported, not waited for: a
    /// re-issued create has the same bound on the same steps, and without it one step that never ends
    /// would hold the recovery and every later request for the path. They are not cancelled, and the row
    /// is then reported as kept, so a step that fails later is logged and removes nothing.</para>
    ///
    /// <para>🚨 A JUDGED refusal is never bypassed: when the re-issue was refused by a check or a
    /// permission, the steps do not run. The row stays and is reported.</para>
    /// </summary>
    /// <param name="hub">The hub the steps are issued from — never the router.</param>
    /// <param name="refused">The outcome of the re-issue.</param>
    /// <param name="judged">Whether the re-issue was refused by a judgement (<c>true</c>), or by nothing
    /// that judged it (<c>false</c>: the path is taken, or the store is away); <c>null</c> when that
    /// cannot be told, and then a stored row is reported and not touched.</param>
    /// <param name="budgetElapsed">Ticks once the request budget is spent
    /// (<see cref="MessageHubExtensions.RequestBudgetElapsed"/>).</param>
    internal static IObservable<PendingWriteOutcome> CompleteStoredCreate(
        IMessageHub hub, PendingWriteOutcome refused, bool? judged, IObservable<System.Reactive.Unit> budgetElapsed)
    {
        var write = refused.Write;
        return Observable.Defer(() =>
        {
            var logger = hub.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("MeshWeaver.Mesh.CreateNodes");
            if (hub.ServiceProvider.GetService<IStorageAdapter>() is not { } persistence)
                return Observable.Return(refused);
            // 🚨 The row is NEVER removed here. Another writer or replica may have finished the node: a batch
            // retry elsewhere can upsert the same row, which keeps its creation stamp and version, and then run
            // its steps. No read made before a delete excludes that, and a finished node that somebody was told
            // exists must not disappear. A node that stays without its steps is reported by name instead.
            string Keep(Exception? cause)
            {
                logger.LogError(cause,
                    "[PendingWrite] {Path} is stored, but its post-creation steps are not known to be complete. It is KEPT, "
                    + "because another writer may have finished it. Read it: if it is incomplete, delete it and create it again",
                    write.Path);
                return "It is kept, because another writer may have finished it. Read it: if it is incomplete, delete it "
                       + "and create it again.";
            }
            return persistence.Read(write.Path, hub.JsonSerializerOptions)
                .Take(1)
                .DefaultIfEmpty(null)
                .SelectMany(stored =>
                {
                    if (stored is null || !write.AttemptStamps.Contains(stored.CreatedDate))
                        return Observable.Return(refused);
                    if (judged is null)
                        return Observable.Return(refused with
                        {
                            Verdict = PendingWriteVerdict.Dropped,
                            Detail = $"{refused.Detail} The first attempt had been stored; it is kept, and its "
                                     + "post-creation steps did not run.",
                        });
                    if (judged is true)
                        return Observable.Return(refused with
                        {
                            Verdict = PendingWriteVerdict.Dropped,
                            Detail = $"{refused.Detail} The first attempt had been stored; its post-creation steps did not run. {Keep(null)}",
                        });
                    // Who decides about the row: 0 nobody yet, 1 the steps, 2 the elapsed budget. The two
                    // race, and only one of them may tell the caller what became of the row.
                    var decidedBy = 0;
                    var steps = hub.ServiceProvider.GetService<AccessService>()
                        .RunAs(write.Writer, () =>
                        {
                            // What a create does once its row is written, in the same order.
                            if (write.Argument is { } argument)
                                ForwardArgument(hub, stored.Path, argument, write.Writer, logger);
                            return RunPostCreationHandlersObs(hub, stored, write.CreatedBy, logger);
                        })
                        .IgnoreElements()
                        .Select(_ => refused)
                        .Concat(Observable.Defer(() =>
                        {
                            Interlocked.CompareExchange(ref decidedBy, 1, 0);
                            ActivatePendingControlPlane(hub, stored, logger);
                            return Observable.Return(refused with
                            {
                                Verdict = PendingWriteVerdict.Completed,
                                Detail = "the first attempt had been stored; its post-creation steps ran now",
                            });
                        }))
                        .Catch<PendingWriteOutcome, Exception>(ex =>
                        {
                            if (Interlocked.CompareExchange(ref decidedBy, 1, 0) == 2)
                            {
                                logger.LogError(ex,
                                    "[PendingWrite] a post-creation step of {Path} failed after its request budget. The row was "
                                    + "already reported as kept, so it stays, without that step", write.Path);
                                return Observable.Empty<PendingWriteOutcome>();
                            }
                            return Observable.Return(refused with
                            {
                                Verdict = PendingWriteVerdict.Dropped,
                                Detail = $"the first attempt had been stored, but a post-creation step failed: {ex.Message} {Keep(ex)}",
                            });
                        })
                        // Released with the hub, not with the subscriber: giving up the WAIT must not cut
                        // a slow step off half-way.
                        .Replay(1).AutoConnectOwnedBy(hub, nameof(CompleteStoredCreate));
                    return budgetElapsed
                        .Where(_ => Interlocked.CompareExchange(ref decidedBy, 2, 0) == 0)
                        .Select(_ => refused with
                        {
                            Verdict = PendingWriteVerdict.Dropped,
                            Detail = "the first attempt had been stored and is kept, but its post-creation steps did not "
                                     + "finish within the request budget; they were not cancelled",
                        })
                        .MergeInline(steps)
                        .Take(1);
                });
        })
        .Catch<PendingWriteOutcome, Exception>(ex => Observable.Return(refused with
        {
            Verdict = PendingWriteVerdict.Dropped,
            Detail = $"{refused.Detail} Whether the first attempt was stored could not be read: {ex.GetType().Name}: {ex.Message}",
        }));
    }

    private static IMessageDelivery HandleCreateNodeRequest(
        IMessageHub hub,
        IMessageDelivery<CreateNodeRequest> request)
    {
        var logger = hub.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("MeshWeaver.Mesh.CreateNode");
        var meshConfig = hub.ServiceProvider.GetService<MeshConfiguration>();
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        // Resolved once and threaded through both save paths (confirm + create) so the
        // Created/Updated publish is composed into the storage observable via the
        // StorageAdapterChangeFeedExtensions helpers — no chance of publishing the
        // event before the storage write has committed.
        var changeFeed = hub.ServiceProvider.GetService<IMeshChangeFeed>();
        // 🚨 Captured HERE, on the handler's turn, and closed over — never read from inside the
        // disposal action below. `Configuration.ParentHub` re-resolves from ParentServiceProvider,
        // and by the time a ShutDown-phase registrant runs, that scope (or an ancestor of it) can
        // already be closed: the resolve throws ObjectDisposedException, the verdict is never
        // produced, and the caller burns its whole budget on the silence this registration exists
        // to remove. Identical rule and identical incident to
        // `DataExtensions.RegisterOwnerDisposingNack` on the UPDATE leg.
        var parentHub = hub.Configuration.ParentHub;

        // 🚨 #981 — the ONE place a terminal CreateNodeResponse leaves this handler.
        //
        // The reply is owed by a DETACHED reactive chain (this handler returns Processed()
        // immediately), and that chain has several branches that post a failure and then return
        // Observable.Empty. So "the chain completed without emitting" is NOT the same question as
        // "the requester was left unanswered" — and only the second one is a defect. Recording the
        // answer here is what lets the terminal backstop below be EXACT: it fires only when nothing
        // at all answered, so a branch that already posted a Fail is never answered twice and a
        // success is never converted into a spurious failure.
        //
        // Every terminal post in this handler goes through here. A future branch that posts and
        // returns Empty therefore suppresses the backstop automatically — the invariant does not
        // depend on anyone remembering which branches can precede an empty completion.
        //
        // 🚨 An INTERLOCKED claim, not a plain bool, and the gate now REFUSES a second answer
        // rather than merely recording the first (#3510). Two things need that:
        //   • the ShutDown-phase disposal NACK registered below runs on the DISPOSING thread, not
        //     on this chain's, so "did anybody answer" has to be a race-free question — the same
        //     `AckOnce` shape the patch leg's `RegisterOwnerDisposingNack` claims;
        //   • exactly one terminal per correlation is what the #981 backstop already assumes. It
        //     was enforced only for the backstop itself; making the claim the gate extends it to
        //     every branch, which is what lets the NACK below be registered ONCE, at handler
        //     entry, instead of per branch.
        var responded = 0;
        bool TryClaimResponse() => System.Threading.Interlocked.Exchange(ref responded, 1) == 0;
        void Respond(CreateNodeResponse response)
        {
            if (!TryClaimResponse())
                return;
            PostCreateVerdict(hub, request, response, parentHub, logger);
        }

        // 🚨 THE OWNER-SIDE DISPOSAL NACK FOR THE CREATE LEG (#3510's remaining half).
        // Registered HERE — before the fail-fast returns below, so no branch can leave the handler
        // without it — and claimed through the same gate, so a branch that already answered makes
        // it a no-op. See RegisterCreateOwnerDisposingNack for what it does and what it costs.
        RegisterCreateOwnerDisposingNack(hub, request, parentHub, TryClaimResponse, logger);

        if (meshConfig == null)
        {
            Respond(CreateNodeResponse.FailWith(
                LocalizableText.Keyed("MeshConfiguration not available", NoMeshConfigurationKey),
                NodeCreationRejectionReason.Unknown));
            return request.Processed();
        }

        // FAIL CLOSED on missing storage: a create that cannot persist must error,
        // never ack. The old fallback (save = Observable.Return(node)) reported
        // Success while writing NOTHING — on the 2026-06-11 prod portal every MCP
        // create was acked "Created: …" and silently lost. Storage-less meshes are
        // not a supported mode (tests use AddInMemoryPersistence); a null adapter
        // here is always a wiring defect on the responding hub — name it loudly.
        if (persistence == null)
        {
            logger.LogError(
                "[CreateNode] REFUSED {Path}: no IStorageAdapter on hub {Hub} — the create would be acked but never persisted. " +
                "Register persistence (AddPartitioned*Persistence / AddInMemoryPersistence) on this hub's service provider.",
                request.Message.Node.Path, hub.Address);
            Respond(CreateNodeResponse.FailWith(
                LocalizableText.Keyed(
                    $"No storage adapter on hub '{hub.Address}' — refusing to create '{request.Message.Node.Path}' because it could not be persisted.",
                    "activity.node.create.noStorageAdapter",
                    ("hub", hub.Address.ToString()), ("path", request.Message.Node.Path)),
                NodeCreationRejectionReason.Unknown));
            return request.Processed();
        }

        var createRequest = request.Message;

        // Surface the AccessContext that travelled with the message delivery.
        // Local diagnostic: flip MeshWeaver.Mesh.IMeshCatalog to Debug in
        // appsettings to read which identity each CreateNodeRequest carries.
        // Stays off CI by default — test/appsettings.json keeps Warning.
        logger.LogDebug(
            "[CreateNode] received path={Path} accessCtx.ObjectId={Caller} accessCtx.Name={Name} accessCtx.IsVirtual={Virtual}",
            createRequest.Node.Path,
            request.AccessContext?.ObjectId ?? "(null)",
            request.AccessContext?.Name ?? "(null)",
            request.AccessContext?.IsVirtual);

        // Identity resolution (RequestIdentity): an authenticated non-platform sender IS the
        // requester, whatever CreatedBy the message body names; only the platform may post on
        // somebody else's behalf. With no explicit CreatedBy, the sender's identity is used.
        if (RequestIdentity.Resolve(createRequest.CreatedBy, request.AccessContext) is { Length: > 0 } requester
            && !string.Equals(requester, createRequest.CreatedBy, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(createRequest.CreatedBy))
                logger.LogWarning(
                    "[CreateNode] {Path}: the message names CreatedBy={Claimed} but the delivery is {Sender} — "
                    + "authorising and recording it as the sender (a client cannot choose its own identity)",
                    createRequest.Node.Path, createRequest.CreatedBy, requester);
            createRequest = createRequest with { CreatedBy = requester };
        }

        var capturedRequest = createRequest;
        var node = createRequest.Node;

        // 0. Path validation (sync — fail-fast).
        if (string.IsNullOrWhiteSpace(node.Id) || string.IsNullOrWhiteSpace(node.Path))
        {
            Respond(CreateNodeResponse.FailWith(
                LocalizableText.Keyed("Node path and Id must not be empty",
                    CreateNodesRequest.EmptyPathOrIdKey),
                NodeCreationRejectionReason.ValidationFailed));
            return request.Processed();
        }

        // 0b. Reject nodes that are neither typed nor have content. A bare MeshNode with
        // no NodeType and no Content can't spawn a useful per-node hub (no content type
        // means no AddMeshDataSource / GetDataRequest handler), so it's always a caller bug.
        if (string.IsNullOrWhiteSpace(node.NodeType) && node.Content == null)
        {
            Respond(CreateNodeResponse.FailWith(
                LocalizableText.Keyed(
                    "Node must have a NodeType or Content set; bare nodes are not allowed.",
                    "activity.node.create.bareNode"),
                NodeCreationRejectionReason.ValidationFailed));
            return request.Processed();
        }

        // 0c. Structural fail-fast: an Activity MeshNode must NEVER be anchored at a top-level /
        // ownerless path. A bare `_Activity/{id}` (empty owner, MainNode="") — or any `_Activity`
        // folder with no owning node before it — has no per-node hub to route to, so every poster
        // (SubmitCodeRequest / DataChangeRequest) and every subscriber (the GUI progress panels)
        // NotFound-storms the router (the prod `_Activity/import-*` / `_Activity/compile-*` storm).
        // Reject at the create boundary — loudly, at the source — instead of letting the phantom
        // escape downstream. Runs BEFORE EnsurePartitionBootstrap + the validators (and BEFORE the
        // System bypass inside those validators) because this is a STRUCTURAL invariant that holds
        // for every identity, including System-driven compile/import/startup activities. Covers all
        // creators: CreateNode AND CreateOrUpdateNode (whose inner create funnels through here).
        if (ActivityNodeGuard.OwnerlessRefusal(node) is { } ownerlessRefusal)
        {
            logger.LogError("[CreateNode] REFUSED ownerless Activity {Path}: {Reason}",
                node.Path, ownerlessRefusal.English);
            Respond(CreateNodeResponse.FailWith(ownerlessRefusal, NodeCreationRejectionReason.InvalidPath));
            return request.Processed();
        }

        // 0d. Structural fail-fast: an AccessAssignment must be scoped to the node it is filed
        // under. A grant is scoped by MainNode, NOT by its folder — so `Admin/_Access/{user}_Access`
        // with an EMPTY MainNode is a ROOT grant (All on every partition, every space, every user's
        // private home) that merely looks like a platform-admin grant. memex 2026-07-28: 43 accounts
        // held exactly that shape against ONE correctly-scoped admin, and they were still being
        // created that day. Every KNOWN writer sets MainNode correctly, so an unknown path produces
        // them — which is precisely why this belongs at the boundary rather than in each writer.
        // Runs with the other STRUCTURAL invariants: before the validators and before their System
        // bypass, because a root grant is catastrophic regardless of who writes it.
        //
        // 🚨 The guard MUST see the NORMALISED node, hence the call above. MeshNode.MainNode defaults
        // to Path, so a satellite created the ordinary way (`MeshNode.FromPath("{p}/_Access/a1")`,
        // no explicit MainNode) arrives with MainNode == its own path while the path encodes scope
        // "{p}" — a mismatch the guard refuses. Normalising first is what makes the framework's own
        // documented satellite shape legal; guarding the RAW node rejected every caller that relies
        // on the auto-derivation this method has always performed.
        node = NormalizeSatelliteMainNode(node, meshConfig);

        if (AccessAssignmentGuard.ScopeRefusal(node) is { } scopeRefusal)
        {
            logger.LogError("[CreateNode] REFUSED mis-scoped AccessAssignment {Path}: {Reason}",
                node.Path, scopeRefusal.English);
            Respond(CreateNodeResponse.FailWith(scopeRefusal, NodeCreationRejectionReason.InvalidPath));
            return request.Processed();
        }

        // 1. Read existing — persistence first (catalog.GetNode auto-creates from templates),
        //    then fall back to the in-memory config. persistence.GetNode is already
        //    IObservable so we don't need to wrap it in Observable.FromAsync.
        // A relocation's create carries authorship by naming its stored source (AuthorshipFrom):
        // granted only with the move entitlement, and read from storage, never from the message.
        MeshNode? authorshipSource = null;
        // 🚨 THE VERDICT DEADLINE (#6149/#6105/#6107). The #981 backstop below covers a chain that
        // COMPLETES unanswered; it cannot see one that never terminates. Every leg of this chain —
        // the existence read, the bootstrap probes, the write guards, a plugin-contributed
        // validator, the NodeType probe, the save — is an observable some other component supplies,
        // and one that simply goes quiet left the requester waiting out its OWN request timeout
        // with no verdict and no stage (production: `CREATE_CHAIN_SUBSCRIBED → HANDLER_EXIT
        // state=Processed`, then nothing for 60 s). HandleDeleteNodeRequest has always bounded its
        // stages at MeshOperationOptions.Timeout — rung 1 of the ladder, "the whole mesh operation,
        // as its CALLER bounds it", 30 s against the hub's 60 s request timeout — and the create
        // now does the same: the chain reaches a verdict by `deadline`, and the verdict NAMES the
        // stage that went silent, which is what the trail could not say.
        var operationOptions = hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions();
        var createBudget = operationOptions.Timeout;
        var deadline = DateTimeOffset.UtcNow + createBudget;
        // 🚨 Resolved ONCE, here, on the handler's turn while the hub is alive (MeshWeaver#9250), and
        // shared by every deadline of this create. The post-creation leg used to resolve its own
        // reporter inside the write's OnNext: when the handling hub was disposed while its write was
        // in flight, that resolve threw ObjectDisposedException out of the observer, the serial
        // write lane logged the caller's fault at Error, and the requester was never answered.
        var reportTimeoutTerminal = hub.ServiceProvider.TimeoutTerminalReporter();
        var createProgress = new LifecycleStageProgress("CreateNode", node.Path, createBudget, CreateStageAuthorshipSource,
            reportTimeoutTerminal);
        // Whether the store has STARTED this create's write (MeshWeaver#7464). A write still queued
        // in a store lane when the deadline passes is withdrawn there and answered "nothing was
        // written" — only a STARTED write leaves the outcome unknown.
        var writeTurn = new StoreWriteTurn();
        // A create of a copy can be taken back until it starts to write (MeshWeaver#10467); null otherwise.
        var copyTurn = hub.ServiceProvider.GetService<CopyCreateRegistry>()
            ?.TurnFor(capturedRequest.CopyGroup, node.Path, writeTurn);
        void EnterCreateStage(string stage)
        {
            createProgress.Enter(stage);
            if (copyTurn is not null)
                copyTurn.Stage = stage;
            hub.NoteRequestStage(request.Id, $"CREATE_STAGE {stage}");
        }

        // The VERIFIED stored source this create relocates, or null — what the content guard may
        // compare a relocation against (NodeValidationContext.RelocatedFrom). Never the message's
        // claim: see RelocationSourceFor.
        MeshNode? relocationSource = null;
        var existingObs = AuthorshipSourceFor(hub, capturedRequest, persistence, logger)
            .Do(source => authorshipSource = source)
            .SelectMany(source => RelocationSourceFor(hub, capturedRequest, persistence, source))
            .Do(source => relocationSource = source)
            .SelectMany(_ =>
            {
                EnterCreateStage(CreateStageExistenceRead);
                return persistence != null
                    ? persistence.Read(node.Path, hub.JsonSerializerOptions)
                    : Observable.Return<MeshNode?>(null);
            });

        // Handler-side trail (#981). This handler returns Processed() immediately and owes its
        // reply from the DETACHED chain below, so the pipeline's own HANDLER_EXIT stage proves
        // nothing about whether the reply is coming. These stages are what let a pending-callback
        // report say "the chain completed empty" (nothing will ever answer) rather than "no reply
        // yet" — the ambiguity that left two #981 captures unexplained. `emitted` is written and
        // read on the chain's own terminal arms only.
        var emitted = false;
        // #9926 — set as this create hands its row to the store: from then on, a lost connection no longer
        // means that nothing was written. The stamp is what recognises the row afterwards.
        var writeStarted = false;
        DateTimeOffset? mintedStamp = null;
        hub.NoteRequestStage(request.Id, $"CREATE_CHAIN_SUBSCRIBED path={node.Path}");


        existingObs
            .Select(existing =>
            {
                if (existing == null)
                {
                    // A definition-only catalog type-def is NOT a real node at this path (Postgres
                    // owns the nodeType:NodeType partition root) — it must never stand in as an
                    // "existing" node and block creating the real PG root. See NodeTypeCatalogs.md.
                    // FindServedStaticNode applies exactly that rule.
                    var configNode = hub.ServiceProvider.FindServedStaticNode(node.Path);
                    if (configNode is not null)
                        // FromStatic: persistence holds NOTHING here — the refusal below comes from a
                        // static provider CLAIMING the path, which is a configuration collision, not
                        // a duplicate node. It gets its own message (#1209).
                        return (Node: configNode, FromStatic: true);
                }
                return (Node: existing, FromStatic: false);
            })
            .SelectMany(found =>
            {
                var (existingNode, fromStatic) = found;
                if (existingNode != null)
                {
                    // Transient → Active confirmation path.
                    if (existingNode.State == MeshNodeState.Transient && node.State == MeshNodeState.Active)
                    {
                        var confirmedNode = existingNode with
                        {
                            State = MeshNodeState.Active,
                            Name = node.Name ?? existingNode.Name,
                            Icon = node.Icon ?? existingNode.Icon,
                            Category = node.Category ?? existingNode.Category,
                            Content = node.Content ?? existingNode.Content
                        };
                        // 🚨 The icon rule (IconSafety) BEFORE this write: the confirmation writes
                        // straight to storage and never reaches the creation validators below, so
                        // an icon supplied here would otherwise land unchecked. Same CHANGE-not-state
                        // rule as every other icon boundary; a refusal leaves the transient as it was.
                        if (!string.Equals(confirmedNode.Icon, existingNode.Icon, StringComparison.Ordinal)
                            && IconSafety.Refusal(confirmedNode.Icon) is { } iconRefusal)
                        {
                            logger.LogWarning("[CreateNode] REFUSED confirmation of {Path}: {Refusal}",
                                node.Path, iconRefusal);
                            Respond(CreateNodeResponse.FailWith(
                                IconSafety.LocalizedRefusal(node.Path, iconRefusal),
                                NodeCreationRejectionReason.ValidationFailed));
                            return Observable.Empty<(string mode, MeshNode node)>();
                        }
                        // Commit-then-publish: Updated event fires inside the helper's
                        // .Do operator, which runs only after the storage write emits
                        // (post-commit). The no-persistence fallback below skips the
                        // publish entirely — historically that path published an Updated
                        // event with no backing write, so cross-replica subscribers saw
                        // a phantom row update.
                        writeStarted = true;
                        var saveObs = persistence != null
                            ? persistence.WriteAndPublishUpdated(confirmedNode, hub.JsonSerializerOptions, changeFeed)
                                .RequireClaimedWrite(hub, request.Id, persistence, confirmedNode.Path)
                            : Observable.Return(confirmedNode);
                        return saveObs.Select(savedConfirmed => (mode: "confirm", node: savedConfirmed));
                    }
                    // Node exists & not a confirmation → fail.
                    // 🚨 Two very different situations reach this line, and conflating them is what
                    // made #1209 undiagnosable. A DURABLE row at the path is a plain duplicate. A
                    // STATIC provider claiming the path while persistence holds nothing is a
                    // configuration collision whose downstream symptom is a 30 s timeout somewhere
                    // else entirely (the caller falls back to an UPDATE, which activates the hub on
                    // the static node — a hub with no persistence backing that emits one v0 snapshot
                    // and never again). Say which one it is, name the claimant, and name the cure.
                    var collision = fromStatic
                        ? hub.ServiceProvider.DescribeStaticServeCollision(node.Path)
                        : null;
                    if (collision is not null)
                        logger.LogWarning(
                            "[CreateNode] REFUSED {Path}: static/durable claim collision. {Detail}",
                            node.Path, collision);
                    Respond(CreateNodeResponse.FailWith(
                        collision is not null
                            // Verbatim on purpose: DescribeStaticServeCollision composes an
                            // inventory of the claiming providers and the cure, which no catalog
                            // template can carry — the case LocalizableText.Verbatim exists for.
                            // The plain duplicate below IS our sentence, so it is keyed.
                            ? LocalizableText.Verbatim(collision)
                            : LocalizableText.Keyed($"Node already exists at path: {node.Path}",
                                "activity.node.create.alreadyExists", ("path", node.Path)),
                        NodeCreationRejectionReason.NodeAlreadyExists));
                    return Observable.Empty<(string mode, MeshNode node)>();
                }

                // 1b. Auto-set MainNode for satellite types before validation: the OWNING MAIN NODE —
                // the namespace with its satellite tail cut off (`{owner}/_Access` → `{owner}`), which
                // for the legacy no-segment placement (`{owner}` itself) is the namespace unchanged.
                // NOT the raw namespace: that is the satellite CONTAINER, a path no node lives at, and
                // every consumer of MainNode reads it as a real node — SatelliteAccessRule DELEGATES the
                // satellite's permissions to it, `rebuild_user_effective_permissions` projects an
                // AccessAssignment's grant at prefix COALESCE(main_node, namespace) (so a container
                // stamp granted access one level too deep — under `{scope}/_Access` instead of on
                // `{scope}`), satellite-table scope filters match `main_node` as the attachment point,
                // and the access-granted notification named "{scope}/_Access" instead of the node that
                // was shared. A root-level satellite (`_Access/{id}`, the root-scope grant) has no
                // owner: MainNode = "" is that shape's documented value (see ActivityNodeGuard).
                // 🚨 Already APPLIED ABOVE, before the AccessAssignment scope guard — that guard
                // compares MainNode against the scope the path encodes, so it must run on the
                // normalised node. Retained here (idempotent: the condition is false once MainNode
                // has been rewritten) because it is the `if` of the chain whose `else if` is 1b'.
                if (!string.IsNullOrEmpty(node.NodeType)
                    && !string.IsNullOrEmpty(node.Namespace)
                    && meshConfig.IsSatelliteNodeType(node.NodeType)
                    && node.MainNode == node.Path)
                {
                    node = NormalizeSatelliteMainNode(node, meshConfig);
                }
                // 1b'. Repair a STALE SELF-DEFAULT MainNode on a MAIN (non-satellite) node — a
                // MainNode frozen at the namespace the node was BORN in, which a record rebase does
                // not move. The rule, both shapes it covers and why each needs its exact trigger live
                // on RepairStaleSelfDefaultMainNode; this is the `else` of the chain whose `if` is 1b.
                else
                {
                    node = RepairStaleSelfDefaultMainNode(node, meshConfig);
                }

                // 1c. SELF-HEALING PARTITION BOOTSTRAP. Ensure the partition's Space root +
                //     creator grant exist BEFORE the requested child is validated/persisted.
                //     A missing root makes the bare partition address un-routable (GetDataRequest
                //     routing loop → faulted data source), and RLS would otherwise deny the first
                //     child-write into a fresh partition. Sequenced ahead of the validators via
                //     SelectMany so root + grant are in place by the time RLS / the write-guard run.
                //     See EnsurePartitionBootstrap.
                // 2. Validators → 3. NodeType existence → 4-7. Enrich + save + change feed + version
                EnterCreateStage(CreateStagePartitionBootstrap);
                return EnsurePartitionBootstrap(hub, node, capturedRequest, logger, request.Id)
                    // 1d. A SYSTEM-OWNED space grants nobody write access. Sequenced AFTER the
                    //     bootstrap (which may have just created the partition) and ahead of the
                    //     validators, and folded into the same rejection tuple so the failure is
                    //     posted by the one code path that already knows how.
                    .SelectMany(_ =>
                    {
                        EnterCreateStage(CreateStageWriteGuards);
                        return SystemOwnedGrantRejection(hub, node);
                    })
                    // 1e. BROAD GRANTS only through a governed activity (BroadGrantGuard) — whoever
                    //     writes, System included: this runs ahead of the validators' System bypass.
                    //     Log-only until Access:BroadGrantGuard:Mode says Enforce.
                    .SelectMany(systemOwned => systemOwned is not null
                        ? Observable.Return<LocalizableText?>(systemOwned)
                        : BroadGrantRejection(hub, node, request.AccessContext, "CreateNode", logger))
                    // 1f. A governedBy BACK-REFERENCE is a claim, checked where it is made: only
                    //     the activity it names, while executing, may write it (any node type —
                    //     an Admin/Provision request is the case that motivated it).
                    .SelectMany(broad => broad is not null
                        ? Observable.Return<LocalizableText?>(broad)
                        : GovernedClaimRejection(hub, node, existing: null, request.AccessContext, "CreateNode", logger))
                    // 🚨 The key now travels the whole way (#4507). This used to hand on
                    // `grantRejection.English` and throw the key away at this frame, because
                    // CreateNodeResponse.Fail had no keyed surface to render into; it now carries
                    // the ActivityLog MeshWeaver#3917 named as the follow-up, so the refusal a
                    // guard composed is the refusal a viewer reads in their own language.
                    .SelectMany(grantRejection =>
                    {
                        if (grantRejection is not null)
                            return Observable.Return<(LocalizableText? Refusal, NodeCreationRejectionReason Reason)?>(
                                (grantRejection, NodeCreationRejectionReason.ValidationFailed));
                        EnterCreateStage(CreateStageValidators);
                        // 🚨 The stage is refined per validator (#6391): "validators" alone named
                        // every registered validator, and the core ones all answer synchronously
                        // for a System write, so a stalled verdict could not say which one — or whether the
                        // chain stalled before ANY validator was asked (resolving them).
                        return RunCreationValidatorsObs(
                            hub, node, capturedRequest,
                            onStage: detail => EnterCreateStage($"{CreateStageValidators}: {detail}"),
                            relocatedFrom: relocationSource);
                    })
                    .SelectMany(validationError =>
                    {
                        if (validationError != null)
                        {
                            logger.LogWarning(
                                "Validator rejected node creation at {Path}: {Error}",
                                node.Path, validationError.Value.Refusal?.English);
                            Respond(CreateNodeResponse.FailWith(
                                validationError.Value.Refusal
                                ?? LocalizableText.Keyed("Validation failed", ValidationFailedKey),
                                validationError.Value.Reason));
                            return Observable.Empty<(string mode, MeshNode node)>();
                        }

                        // 3. NodeType existence check. Recognise types from
                        // (a) MeshConfiguration.Nodes (config-time AddMeshNodes),
                        // (b) IStaticNodeProvider (the canonical seed surface — see
                        //     Doc/Architecture/TestStateIsolation), and
                        // (c) persistence (dynamically-created NodeType definitions).
                        //
                        // 🚨 The rule itself lives on NodeTypeResolution and is shared with the
                        // UPDATE boundary (issue #2993). Two copies of this predicate is how a
                        // create that refuses and an update that accepts drift apart — and the
                        // difference only ever surfaces as an instance nobody can read.
                        EnterCreateStage(CreateStageNodeTypeResolution);
                        var typeExistsObs = NodeTypeResolution.Resolve(hub, node.NodeType);

                        return typeExistsObs.SelectMany(verdict =>
                        {
                            if (!verdict.Resolves)
                            {
                                // 🚨 When something is provably IN THE WAY, say so. The bare
                                // "not registered" sends the reader off to create a node that is
                                // already sitting at that path — which is how a Store plugin root
                                // at `Feedback` (declaration: `Feedback/Feedback`) swallowed every
                                // instance that named the bare path (#5008/#2231).
                                Respond(CreateNodeResponse.FailWith(
                                    verdict.Occupant is { } occupant
                                        ? NodeTypeResolution.Occupied(
                                            node.Path, node.NodeType!, occupant)
                                        : LocalizableText.Keyed(
                                            $"NodeType '{node.NodeType}' is not registered",
                                            NodeTypeNotRegisteredKey,
                                            ("nodeType", node.NodeType ?? "")),
                                    NodeCreationRejectionReason.InvalidNodeType));
                                return Observable.Empty<(string mode, MeshNode node)>();
                            }

                            // 4. Active state + creation stamps (Created/LastModified + identity).
                            //    Always stamp CreatedDate so the UI never has to guess a creation
                            //    time; if the caller pre-set it (import flow) we preserve it.
                            //
                            // 🚨 STORAGE-STABLE, INCLUDING THE CALLER'S OWN VALUE (#4506). The stamp
                            // is minted through MeshNode.StorageStableNow and a caller-supplied one
                            // is floored the same way, because BOTH end up in the same
                            // microsecond-resolution column and the node this create EMITS is what
                            // CompensateFailedCreate later compares the durable row against. An
                            // unfloored stamp makes the rollback disown the very row it wrote — see
                            // MeshNode.StorageStable for the measurement.
                            var now = MeshNode.StorageStableNow();
                            var identity = capturedRequest.CreatedBy;
                            var newNode = node with
                            {
                                State = MeshNodeState.Active,
                                // 🚨 The instant is the OWNER's clock for a person or service —
                                // a carried value is honoured only for the platform (import,
                                // repair) and for a relocation, whose stamps are the STORED
                                // source's (authorshipSource), never the message's.
                                CreatedDate = authorshipSource is { } fromCD
                                    ? (fromCD.CreatedDate == default ? now : MeshNode.StorageStable(fromCD.CreatedDate))
                                    : RequestIdentity.Moment(node.CreatedDate, identity, now),
                                // A person or service never records somebody else as the author;
                                // only the platform (an import, a repair) preserves a carried stamp,
                                // and a relocation carries its STORED source's (AuthorshipFrom).
                                CreatedBy = authorshipSource is { } fromC
                                    ? fromC.CreatedBy
                                    : RequestIdentity.Author(node.CreatedBy, identity),
                                LastModified = authorshipSource is { } fromLM
                                    ? (fromLM.LastModified == default ? now : MeshNode.StorageStable(fromLM.LastModified))
                                    : RequestIdentity.Moment(node.LastModified, identity, now),
                                LastModifiedBy = authorshipSource is { } fromM
                                    ? fromM.LastModifiedBy
                                    : RequestIdentity.Author(node.LastModifiedBy, identity),
                                // Stamp an initial Version of 1 so the post-save JSON includes the
                                // field (the hub's JsonSerializerOptions has
                                // DefaultIgnoreCondition=WhenWritingDefault → Version=0 is omitted
                                // on serialisation, which breaks callers that read it back for
                                // optimistic-concurrency Update).
                                Version = node.Version > 0 ? node.Version : 1,
                            };

                            // 5. Persist the RAW node — enrichment lives ONLY at the
                            //    hub-instantiation site (the factory), never on the create
                            //    path. HubConfiguration is a non-serialisable delegate that
                            //    persistence drops anyway, and pre-persist enrichment would
                            //    re-enter routing through workspace.GetMeshNodeStream →
                            //    SubscribeRequest → catalog and create a runtime activation
                            //    cycle. CreateNode emits the node as-stored; consumers that
                            //    need an enriched node ask the factory at activation time.
                            //
                            // 🚨 ADMITTED, then written (MeshWeaver#7464). A store writes a partition
                            // through a serial lane, and this handler used to start every create's
                            // write the moment its checks passed — so a flood into one partition
                            // queued INSIDE the store, where a write that had not started looked like
                            // one that was running, and the deadline could only answer "outcome
                            // unknown" (7,875 of one import's 9,400 part-creates). The write now
                            // waits for one of its partition's few slots HERE, and a create not
                            // admitted by its cutoff is refused before anything reached the store:
                            // a definite "nothing was written", Unavailable, safe to retry. The
                            // cutoff is one rung inside the deadline (MeshOperationOptions.Nest),
                            // which leaves an admitted write the rest of the budget to commit.
                            IObservable<(string mode, MeshNode node)> Write() => Observable.Defer(() =>
                            {
                                if (copyTurn is not null && !copyTurn.TryStart())
                                    return Observable.Throw<(string mode, MeshNode node)>(new CopyCreateWithdrawnException(newNode.Path));
                                EnterCreateStage(CreateStageWrite);
                                var enriched = newNode;
                                writeStarted = true;
                                // A carried or relocated date is the same on every attempt: it proves nothing.
                                mintedStamp = newNode.CreatedDate == now && MeshNode.StorageStable(node.CreatedDate) != now ? now : null;
                                logger.LogDebug("[CreateNode] step=save-start path={Path} persistence={HasPersistence} adapter={Adapter}",
                                    enriched.Path, persistence != null, persistence?.GetType().Name);
                                // Commit-then-publish: Created event fires inside the helper's
                                // .Do operator, which runs only after the storage write emits
                                // (post-commit). No-persistence fallback skips the publish —
                                // see the confirm branch above for the rationale.
                                //
                                // 🚨 A CREATE IS AN INSERT, decided BY THE STORE (#7347). The
                                // existence read in step 1 is a snapshot: two creates of one path —
                                // on two replicas, or two turns of one — can both read "absent" and
                                // both reach this line. The ordinary upsert applies at EQUAL versions
                                // (IStorageAdapter.WriteIfVersion's contract note), so both used to
                                // commit at version 1, last-write-wins, and BOTH answered Success:
                                // every "create-only claim" in the fleet (incident filing, control-lane
                                // single-use claims, step-up, seeding) granted itself twice. The write
                                // is therefore the store's insert-if-absent, and a lost race answers
                                // exactly what step 1 answers for a row it could see.
                                var saveObs = persistence != null
                                    ? persistence.InsertAndPublishCreated(enriched, hub.JsonSerializerOptions, changeFeed)
                                        // Subscribed under this create's turn, so a store lane it
                                        // waits in reports queued/started (StoreWriteTurn).
                                        .TrackStoreWriteTurn(writeTurn)
                                        .SelectMany(inserted =>
                                        {
                                            if (inserted is not false)
                                                return Observable.Return(inserted is true ? enriched : null);
                                            logger.LogInformation(
                                                "[CreateNode] REFUSED {Path}: another create committed the path after this one's existence read — the store's insert-if-absent decided",
                                                enriched.Path);
                                            Respond(CreateNodeResponse.FailWith(
                                                LocalizableText.Keyed($"Node already exists at path: {enriched.Path}",
                                                    "activity.node.create.alreadyExists", ("path", enriched.Path)),
                                                NodeCreationRejectionReason.NodeAlreadyExists));
                                            return Observable.Empty<MeshNode?>();
                                        })
                                        .RequireClaimedWrite(hub, request.Id, persistence, enriched.Path)
                                        .Do(s => logger.LogDebug("[CreateNode] step=save-emit path={Path} version={Version}",
                                            s.Path, s.Version))
                                    : Observable.Return(enriched);
                                return saveObs.Select(saved => (mode: "create", node: saved));
                            });

                            if (hub.ServiceProvider.GetService<CreateWriteAdmission>() is not { } admission)
                                return Write();
                            EnterCreateStage(CreateStageWriteAdmission);
                            var partition = CreateWriteAdmission.PartitionOf(newNode.Path);
                            // 🚨 Per SUBTREE as well (MeshWeaver#9339): a hot subtree whose writes
                            // queue one behind the other in its store lane may take only a few of
                            // the partition's slots, never all of them, so a create into a quiet
                            // subtree is not refused behind it.
                            var subtree = CreateWriteAdmission.LaneOf(newNode.Path);
                            var admitBy = deadline - (createBudget - operationOptions.Nest(createBudget));
                            return admission.Run(partition, subtree, admitBy, Write)
                                .Catch<(string mode, MeshNode node), CreateWriteNotAdmittedException>(notAdmitted =>
                                {
                                    hub.NoteRequestStage(request.Id, $"CREATE_STAGE {CreateStageWriteAdmission} refused");
                                    logger.LogWarning(
                                        "[CreateNode] REFUSED {Path}: {Reason} — nothing was written; the caller may retry",
                                        newNode.Path, notAdmitted.Message);
                                    Respond(CreateNodeResponse.FailWith(
                                        LocalizableText.Keyed(
                                            $"Creating '{newNode.Path}' did not start: the write stage of partition '{partition}' "
                                            + (subtree.Length == 0 ? "" : $"(subtree '{subtree}') ")
                                            + "stayed saturated by earlier creates until this one's turn could no longer come in time, "
                                            + "so nothing was written. Retrying is safe.",
                                            CreateWriteNotAdmittedKey,
                                            ("path", newNode.Path), ("partition", partition)),
                                        NodeCreationRejectionReason.Unavailable));
                                    return Observable.Empty<(string mode, MeshNode node)>();
                                });
                        });
                    });
            })
            .EndWhenWithdrawn(copyTurn, node.Path)
            // ONE result — and the deadline below bounds only the wait FOR it, never the
            // post-creation leg that owns the reply after it. 🚨 Not the absolute-time Timeout
            // overload: that one bounds the whole SEQUENCE, i.e. until completion, and Take(1)
            // completes only once the OnNext below returns. The post-creation leg resolves its
            // handlers and asks each one's Matches synchronously INSIDE that OnNext, so a parked
            // Matches kept the sequence open past the deadline: the stalled verdict fired as well
            // — a second timeout terminal on a create whose post-creation deadline had already
            // answered it, naming the stale stage 'write' (timeout == error,
            // Doc/Architecture/TimeoutIsError). The first-element overload is decided by an atomic
            // race: once the node has arrived, the deadline can no longer fire.
            .Take(1)
            .Timeout(
                Observable.Timer(deadline),
                _ => Observable.Never<long>(),
                createProgress.StalledVerdict<(string mode, MeshNode node)>())
            .Subscribe(
                tuple =>
                {
                    var resultNode = tuple.node;
                    var mode = tuple.mode;
                    emitted = true;
                    writeTurn.Close();
                    // What the steps up to the write left of the ONE budget for the post-creation leg (#10510).
                    var leftForPostCreation = deadline - DateTimeOffset.UtcNow;
                    hub.NoteRequestStage(request.Id, $"CREATE_CHAIN_EMITTED mode={mode}");

                    // MeshChangeEvent.Created/Updated already published inside the
                    // save observable via WriteAndPublishCreated/WriteAndPublishUpdated
                    // — guarantees the event fires only after the storage write committed.
                    // This Subscribe handles the remaining side-effects (live-query
                    // notification, response Post, version-history write, logging) which
                    // happen after the change-feed publish in the chain.

                    // Live Query delta is surfaced by the storage adapter's
                    // Changes feed (IStorageAdapter.Changes) from inside its Write —
                    // no separate notify path from this handler.

                    // Version history is now written inside PersistenceService.SaveNode
                    // (chained off the post-save MeshNode emission) — no explicit
                    // WriteVersion needed here, and no race between competing save paths.

                    if (mode == "confirm")
                    {
                        // Workspace fan-out for transient confirmation (fire-and-forget — same
                        // semantics as the previous code).
                        // 🚨 ISSUED OFF THE ROUTER (#1140). `hub` here is whichever hub is HANDLING
                        // the CreateNodeRequest, and the mesh hub registers these handlers too
                        // (MeshBuilder.AddMesh → WithNodeOperationHandlers), so a create addressed
                        // at the mesh runs this line on the ROUTER and the fan-out leaves stamped
                        // `Sender = mesh/{id}`. NodeOperationIssuingHub is the identity function
                        // for the node-operation hub that normally handles this, so the ordinary
                        // path is byte-for-byte unchanged.
                        hub.NodeOperationIssuingHub().Post(DataChangeRequest.Update([resultNode]),
                            o => o.WithTarget(new Address(resultNode.Path)));
                    }

                    logger.LogInformation(
                        mode == "confirm" ? "Confirmed transient node at {Path}" : "Node created at {Path} by {CreatedBy}",
                        resultNode.Path, capturedRequest.CreatedBy ?? "system");

                    // Forward the optional Argument to the new node's hub (fire-and-forget).
                    // This lets a single CreateNodeRequest atomically create the node AND
                    // queue its first piece of work — e.g. a Thread's first
                    // ThreadInput.AppendUserInput — without a second client round-trip. We
                    // preserve the original requester's AccessContext so the target hub's
                    // permission attribute checks against the user, not the mesh hub.
                    if (mode == "create" && capturedRequest.Argument is { } arg)
                        ForwardArgument(hub, resultNode.Path, arg, request.AccessContext, logger);

                    // Run post-creation handlers and post the terminal response. On every
                    // terminal path (success/error) a response MUST go out so the caller never
                    // waits forever.
                    //
                    // 🚨 ALL-OR-NOTHING (#638). A create is provision → write the row → run the
                    // post-creation handlers, and a handler that declares FailsCreateOnError is
                    // part of the create's CONTRACT, not a side effect (the Space creator-Admin
                    // grant: a Space whose grant never landed is an ownerless, un-writable,
                    // un-deletable partition — the ghost roots this issue is named after).
                    // Reporting Fail while LEAVING the row was the whole defect: the caller
                    // cannot retry (create answers "already exists") and cannot clean up (nobody
                    // has rights on the partition). So a failed critical handler now COMPENSATES:
                    // the row this create wrote is deleted again, and the response carries the
                    // ORIGINAL cause plus the rollback outcome.
                    logger.LogDebug("[CreateNode] step=post-handlers-start path={Path}", resultNode.Path);
                    hub.NoteRequestStage(request.Id, "CREATE_POST_HANDLERS_START");
                    // Deferred inside (as is CompensateFailedCreate below): a hub disposed while the
                    // write was in flight must reach the error arm, never throw out of this callback.
                    //
                    // 🚨 The SAME deadline — but as a VERDICT, never as a cancellation. The row is
                    // already written here, and a post-creation handler still running may yet land
                    // its own writes (the creator grant), so neither disposing it nor rolling the
                    // row back is safe: either would race work that is still in flight. What the
                    // caller is owed is the truth, on time — "written, a post-creation step has not
                    // finished, the outcome is unknown" — claimed through the same once-only gate,
                    // so a handler that completes (or fails and compensates) later is not answered
                    // twice. The handler chain itself runs on untouched.
                    //
                    // 🚨 And the verdict NAMES what the leg was waiting on (#6391), as the
                    // validators stage does. "Its post-creation handlers had not finished" named
                    // every registered handler at once — and was said of creates no handler
                    // applies to (`Admin/_Notification/…`, a boot `_Activity`). For such a node the
                    // leg does only two things: it RESOLVES the handlers and asks each one's
                    // Matches, and for a handler a module registered both go through a forwarding
                    // proxy into that module's own container. So the stage is refined to
                    // `resolving`, `matching <handler> (i/n)`, `<handler> (i/n)`,
                    // `<handler> (i/n): discovering additional nodes` and
                    // `<handler> (i/n): additional nodes`, set as the leg enters each.
                    var postCreationStage = new PostCreationStage();
                    // Resolved at the handler's entry, while the hub was alive (#9250): this OnNext
                    // may run after the handling hub's container is gone.
                    var reportPostCreationTimeout = reportTimeoutTerminal;
                    void EnterPostCreationStage(string detail)
                    {
                        postCreationStage.Enter(detail);
                        hub.NoteRequestStage(request.Id, $"CREATE_STAGE {CreateStagePostCreationHandlers}: {detail}");
                    }
                    var postCreationSignal = new CreateDeadlineSignal(() =>
                    {
                        // 🚨 CLAIMED FIRST, then said. This used to READ the gate, write the Error
                        // line and only then claim through Respond — so a handler chain finishing
                        // in between answered `Ok` under a line that says 'outcome unknown'. The
                        // line is the instrument this failure is read through, so it is written
                        // only for a verdict that IS the create's answer.
                        //
                        // 🚨 And POSTED before it is said. Once the gate is claimed every later
                        // Respond is refused, so nothing may stand between the claim and the post:
                        // a logging provider that throws (ILogger rethrows what its providers
                        // throw) would otherwise leave the request claimed and unanswered — the
                        // silence this deadline exists to prevent. The verdict is built first,
                        // posted right after the claim, and only then written to the trail and log.
                        var waitingAt = $"{CreateStagePostCreationHandlers}: {postCreationStage.Current}";
                        var seconds = createBudget.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
                        var verdict = CreateNodeResponse.FailWith(
                            LocalizableText.Keyed(
                                $"'{resultNode.Path}' was written, but a post-creation step had not finished within {seconds}s "
                                + $"(it was waiting at '{waitingAt}'); "
                                + "the outcome is unknown — read the node before retrying.",
                                CreatePostCreationOutcomeUnknownKey,
                                ("path", resultNode.Path), ("seconds", seconds), ("stage", waitingAt)),
                            NodeCreationRejectionReason.Unavailable);
                        if (!TryClaimResponse())
                            return;
                        PostCreateVerdict(hub, request, verdict, parentHub, logger);
                        reportPostCreationTimeout(new TimeoutTerminal(
                            TimeoutTerminalKinds.CreatePostCreation, resultNode.Path,
                            $"'{resultNode.Path}' was written, but a post-creation step had not finished within "
                            + $"{seconds}s (waiting at '{waitingAt}')"));
                        hub.NoteRequestStage(request.Id, $"CREATE_STAGE {CreateStagePostCreationHandlers} deadline");
                        // 🚨 One deadline covers the write AND this leg, so a write that took most of it
                        // ends here too, and the line then blamed handlers that had been given next to
                        // nothing (#10510). Two TEMPLATES, not one value: error telemetry carries the
                        // template only.
                        if (PostCreationGotLessThanHalf(createBudget, leftForPostCreation))
                            logger.LogError(
                                "[CreateNode] {Path} was written only after {Written}s of its {Budget}s, so its post-creation handlers had not finished in the {Left}s that remained (waiting at {Stage}) — more than half of the budget was used before they started; answering 'outcome unknown'",
                                resultNode.Path, Math.Round((createBudget - leftForPostCreation).TotalSeconds, 1),
                                createBudget.TotalSeconds, Math.Round(Math.Max(0, leftForPostCreation.TotalSeconds), 1), waitingAt);
                        else
                            logger.LogError(
                                "[CreateNode] {Path} was written, but its post-creation handlers had not finished within {Budget}s (waiting at {Stage}) — answering 'outcome unknown'",
                                resultNode.Path, createBudget.TotalSeconds, waitingAt);
                    },
                    // A ONE-SHOT, so it takes the error arm (SubscribeErrorArmRatchetGuard): a faulting
                    // timer source is logged here rather than left with nowhere to go.
                    ex => logger.LogWarning(ex,
                        "[CreateNode] {Path}: the post-creation verdict deadline could not post its answer",
                        resultNode.Path));
                    var postCreationDeadline = Observable.Timer(deadline).Subscribe(
                        postCreationSignal.Fire, postCreationSignal.Fail);
                    RunPostCreationHandlersObs(hub, resultNode, capturedRequest.CreatedBy, logger, EnterPostCreationStage)
                        .Finally(() =>
                        {
                            postCreationSignal.Cancel();
                            postCreationDeadline.Dispose();
                        })
                        .Subscribe(
                            _ => { },
                            ex =>
                            {
                                hub.NoteRequestStage(request.Id,
                                    $"CREATE_POST_HANDLERS_ERROR {ex.GetType().Name}");
                                logger.LogError(ex,
                                    "Post-creation handler chain errored at {Path} — rolling the create back (#638)",
                                    resultNode.Path);
                                CompensateFailedCreate(hub, resultNode, mode, logger)
                                    .Subscribe(
                                        // 🚨 {error} and {outcome} stay as the upstream fault's
                                        // and the compensation's own English. A named argument
                                        // carries a VALUE, not a second catalog key, so a nested
                                        // sentence cannot resolve in the reader's language through
                                        // it — the shape activity.node.upsert.addressRecycling
                                        // already uses for its "Underlying report: {error}" clause.
                                        outcome => Respond(CreateNodeResponse.FailWith(
                                            LocalizableText.Keyed(
                                                $"Create failed in a post-creation step: {ex.Message} {outcome.Message}",
                                                "activity.node.create.postCreationFailed",
                                                ("error", ex.Message), ("outcome", outcome.Message)),
                                            NodeCreationRejectionReason.Unknown)),
                                        // The compensation itself already converts its own faults into
                                        // an outcome string; this branch exists so a response goes out
                                        // even if it faults on a path we did not foresee — never a
                                        // silent swallow, never a caller left waiting.
                                        compensationEx => Respond(CreateNodeResponse.FailWith(
                                            LocalizableText.Keyed(
                                                $"Create failed in a post-creation step: {ex.Message} "
                                                + $"Rolling back '{resultNode.Path}' FAILED ({compensationEx.Message}) — "
                                                + "the partially-created node is still present and must be removed manually.",
                                                "activity.node.create.postCreationRollbackFailed",
                                                ("error", ex.Message), ("path", resultNode.Path),
                                                ("rollbackError", compensationEx.Message)),
                                            NodeCreationRejectionReason.Unknown)));
                            },
                            () =>
                            {
                                logger.LogDebug("[CreateNode] step=post-handlers-done path={Path} — posting Ok", resultNode.Path);
                                hub.NoteRequestStage(request.Id, "CREATE_POST_HANDLERS_DONE");
                                Respond(CreateNodeResponse.Ok(resultNode));
                                // 🚨 STRICTLY AFTER the response (#3153) — see the method's remarks.
                                ActivatePendingControlPlane(hub, resultNode, logger);
                            });
                },
                ex =>
                {
                    // 🚨 THE CHAIN'S DEADLINE IS NOT A VERDICT ONCE THE NODE WAS EMITTED (#6391).
                    // The post-creation leg runs INSIDE this chain's OnNext, and Take(1) completes
                    // the chain only when that OnNext returns. A leg that is still on the stack
                    // when the deadline passes — a handler resolution that parks the thread — is
                    // therefore answered by the post-creation verdict above, and when it finally
                    // returns, Rx's Timeout (which holds its expiry back while an OnNext is in
                    // flight) delivers the stalled fallback HERE. It used to be logged as
                    // "reached no verdict — stalled at stage write": a second Error line, for a
                    // create that was written and already answered, naming a stage that had
                    // finished. Nothing is owed here: the row is written and the answer was given.
                    if (ex is LifecycleVerdictStalledException && System.Threading.Volatile.Read(ref emitted))
                    {
                        hub.NoteRequestStage(request.Id, "CREATE_CHAIN_DEADLINE_AFTER_EMIT");
                        logger.LogDebug(
                            "[CreateNode] {Path}: the chain's deadline expired while the post-creation leg "
                            + "was still running inside its emission; that leg owns the verdict.",
                            node.Path);
                        return;
                    }
                    hub.NoteRequestStage(request.Id, $"CREATE_CHAIN_ERROR {ex.GetType().Name}");
                    if (ex is CopyCreateWithdrawnException)
                    {
                        // The copy that issued this create has given up and says so itself, once, with the
                        // number of creates it withdrew (#10467). Nothing was written and nothing failed here.
                        writeTurn.Close();
                        logger.LogDebug("[CreateNode] withdrawn path={Path}: {Reason}", node.Path, ex.Message);
                        Respond(CreateNodeResponse.FailWith(
                            LocalizableText.Keyed(
                                $"Node creation at '{node.Path}' was cancelled before it completed.",
                                "activity.node.create.cancelled", ("path", node.Path)),
                            NodeCreationRejectionReason.Unavailable));
                        return;
                    }
                    if (ex is LifecycleVerdictStalledException { Stage: CreateStageWrite } && writeTurn.TryWithdraw())
                    {
                        // 🚨 QUEUED, NOT RUNNING: THE OUTCOME IS KNOWN (MeshWeaver#7464). The deadline
                        // passed while this create's write still waited in a store write lane — behind
                        // another write of its subtree (a hot row whose statement runs into the
                        // command timeout), or for a slot of the store's write budget. The lane had
                        // not invoked it, and TryWithdraw has now made sure it never will (decided
                        // under the turn's lock against the lane's start check). So nothing was
                        // written, and "reached no verdict — read the target before retrying" would
                        // be false modesty that makes every caller pay a read: the 12-08 stall's row
                        // never landed. Unavailable, retry is safe — the admission refusal's answer.
                        writeTurn.Close();
                        hub.NoteRequestStage(request.Id, $"CREATE_STAGE {CreateStageWrite} withdrawn");
                        logger.LogWarning(
                            "[CreateNode] REFUSED {Path}: its write still waited in the store's write lane when the {Budget}s deadline passed — withdrawn before it started, nothing was written; the caller may retry",
                            node.Path, createBudget.TotalSeconds);
                        var seconds = createBudget.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
                        Respond(CreateNodeResponse.FailWith(
                            LocalizableText.Keyed(
                                $"Creating '{node.Path}' did not start: its write was still waiting for its turn in the store "
                                + $"when the {seconds}s deadline passed, so it was withdrawn and nothing was written. Retrying is safe.",
                                CreateWriteWithdrawnKey,
                                ("path", node.Path), ("seconds", seconds)),
                            NodeCreationRejectionReason.Unavailable));
                        return;
                    }
                    writeTurn.Close();
                    if (ex is LifecycleVerdictStalledException stalled)
                    {
                        var storeWrite = writeTurn.State;
                        hub.NoteRequestStage(request.Id, $"CREATE_STORE_WRITE {storeWrite}");
                        // 🚨 A LEG THAT WENT SILENT DECIDED NOTHING. Unavailable — "not evaluated,
                        // retry is meaningful" (#1446) — and never ValidationFailed, which would tell
                        // the caller their request was wrong because some read never answered. Error
                        // level: a stalled leg is an availability failure an operator must see, and
                        // the line names the stage so the next occurrence is attributable.
                        //
                        // 🚨 ...and, at stage write, WHERE THE STORE WRITE WAS (MeshWeaver#7464). Only
                        // the request trail carried it, and the trail is not in the log store: the
                        // 2026-12-14 stall of a single webhook-inbox create on a fixed build could not
                        // be told apart as "the lane had STARTED the insert and the store (or the
                        // embedding round-trip inside its leaf) did not finish in time" from "the write
                        // never reached a lane at all" — two different defects with two different
                        // owners. A queued write never reaches this line (it is withdrawn above).
                        logger.LogError(ex,
                            "[CreateNode] {Path} reached no verdict within {Budget}s — stalled at stage {Stage}; store write: {StoreWrite} ({StoreWriteMeaning})",
                            node.Path, createBudget.TotalSeconds, stalled.Stage, storeWrite,
                            DescribeStoreWrite(stalled.Stage, storeWrite));
                        Respond(CreateNodeResponse.FailWith(
                            LocalizableText.Keyed(stalled.Message, CreateStalledKey,
                                ("path", node.Path), ("stage", stalled.Stage),
                                ("seconds", stalled.BudgetSeconds)),
                            NodeCreationRejectionReason.Unavailable));
                    }
                    else if (StoreReachability.IsStoreUnreachable(ex) && writeStarted)
                    {
                        // 🚨 THE WRITE HAD STARTED (#9926), so "nothing was written" would be a claim nobody
                        // can make: the connection went away while the insert waited for its answer, and the
                        // store may still commit it. Recorded first, answered then: a caller that retries at
                        // once must find the record. Same line start and level as the arm below.
                        logger.LogError(ex,
                            "[CreateNode] STORE UNREACHABLE at {Path}: {ExceptionType}: {ExceptionMessage} — "
                            + "the write had STARTED and its answer was lost, so whether the node was stored is not "
                            + "known yet. The fault is the data store, not this create.",
                            node.Path, ex.GetType().Name, ex.Message);
                        RecordUnansweredCreate(hub, capturedRequest, mintedStamp, request.AccessContext, ex, logger,
                            settled => Respond(CreateNodeResponse.FailWith(
                                settled
                                    ? StoreReachability.NodeCreationSettledLater(node.Path)
                                    : StoreReachability.NodeCreationOutcomeUnknown(node.Path),
                                NodeCreationRejectionReason.Unavailable)));
                    }
                    else if (StoreReachability.IsStoreUnreachable(ex))
                    {
                        // 🚨 AN UNREACHABLE STORE IS NOT A VERDICT (#3050/#3051). The existence Read
                        // that opens this chain, the NodeType probe and the save all go to the same
                        // backend, and when it is briefly unreachable the driver's connect timeout
                        // arrives here. It used to fall into the branch below and be answered
                        // `Unknown` under the words "Unexpected error during node creation" — which
                        // sent operators hunting for a defect in a create path that was fine, and
                        // told callers their create had been REFUSED when it had never been
                        // ATTEMPTED. A caller that reads "refused" and mints a fresh id on its next
                        // attempt writes a DUPLICATE (#2229); `Unavailable` is the reason value that
                        // already means "not evaluated, retry is meaningful" (#1446), so this is the
                        // wire the two ends were missing, not a new concept.
                        //
                        // 🚨 It is NOT a retry, and must never become one. The bounded retry already
                        // ran upstream (TransientStorageFaults.RetryTransientConnect, #2521:
                        // 250 → 500 → 1000 ms, then the last error surfaces). A fault that reaches
                        // THIS arm is one whose budget is honestly spent; retrying it here would aim
                        // a second, unbounded-in-aggregate retry at the resource that is already the
                        // bottleneck — the non-choice #3031 states for the render path.
                        //
                        // 🚨 It is judged by the CONDITION and therefore outranks the type test
                        // below: an InvalidOperationException WRAPPING a driver connect fault is
                        // still the store being unreachable, and answering it `ValidationFailed`
                        // would tell the caller their request was invalid because a database was
                        // down. Same argument CancellationClassifier makes for the timeout impostor.
                        //
                        // Stays at Error — an availability failure is something an operator must see
                        // (#974). What changes is the WORDING: it names the store, not the create.
                        logger.LogError(ex,
                            "[CreateNode] STORE UNREACHABLE at {Path}: {ExceptionType}: {ExceptionMessage} — "
                            + "the create was NOT attempted and nothing was written. The fault is the data "
                            + "store, not this create; the caller is answered Unavailable, so a retry with "
                            + "the same node id is meaningful.",
                            node.Path, ex.GetType().Name, ex.Message);
                        Respond(CreateNodeResponse.FailWith(
                            StoreReachability.NodeCreationNotAttempted(node.Path),
                            NodeCreationRejectionReason.Unavailable));
                        RecordPendingWrite(hub, capturedRequest, request.AccessContext, ex, logger);
                    }
                    else if (ex is InvalidOperationException)
                    {
                        logger.LogWarning(ex, "Node creation failed for path {Path}", node.Path);
                        // Verbatim: the sentence is the faulting component's own — a storage
                        // adapter's "no writable storage provider accepted the node", a validator's
                        // throw. No catalog can carry text this process did not author.
                        Respond(CreateNodeResponse.FailWith(
                            LocalizableText.Verbatim(ex.Message),
                            NodeCreationRejectionReason.ValidationFailed));
                    }
                    else if (CancellationClassifier.IsCooperativeCancellation(ex))
                    {
                        // 🚨 A CANCELLATION IS NOT A FAULT (#2152). The token the create composed
                        // under fired — the caller went away, the hub is tearing down, the host is
                        // shutting down, the I/O pool was drained. Nothing failed, no row was
                        // written, and there is nothing to investigate; reporting it at fail: level
                        // put 491 lines of routine teardown in front of on-call in three days and
                        // made a real storage failure on the same path look identical to them.
                        //
                        // It is judged by the CONDITION, not by the type: a timeout raised on a
                        // token carries a TimeoutException cause and stays a fault on the branch
                        // below, with its exception and its Error level (see CancellationClassifier).
                        //
                        // The caller is still ANSWERED, and answered accurately — Unavailable says
                        // "not evaluated, retry is meaningful", which is exactly true of a create
                        // that was cut short. Never a swallow.
                        logger.LogDebug(ex,
                            "[CreateNode] cancelled path={Path} — {Cancellation}. The create was cut "
                            + "short before it completed; nothing was written and nothing failed.",
                            node.Path, CancellationClassifier.Describe(ex));
                        Respond(CreateNodeResponse.FailWith(
                            LocalizableText.Keyed(
                                $"Node creation at '{node.Path}' was cancelled before it completed.",
                                "activity.node.create.cancelled", ("path", node.Path)),
                            NodeCreationRejectionReason.Unavailable));
                    }
                    else
                    {
                        // 🚨 The exception type and its own words are IN THE MESSAGE, not only on
                        // the attached exception (#2153). `LogError(ex, …)` does print the exception
                        // — that half of the ticket's premise was wrong — but a capture that loses
                        // the burst's trailing lines keeps the message and drops the exception, and
                        // the incident then carries no fault at all. Naming the fault in the first
                        // line makes it survive; the parser reads the type back out of it.
                        logger.LogError(ex,
                            "Unexpected error during node creation at {Path}: {ExceptionType}: {ExceptionMessage}",
                            node.Path, ex.GetType().Name, ex.Message);
                        Respond(CreateNodeResponse.FailWith(
                            LocalizableText.Keyed($"Unexpected error: {ex.Message}",
                                UnexpectedErrorKey, ("error", ex.Message)),
                            NodeCreationRejectionReason.Unknown));
                    }
                },
                () =>
                {
                    // 🚨 THE NO-SILENT-HANG BACKSTOP (#981).
                    //
                    // This chain owes the reply, and it can terminate WITHOUT emitting: several
                    // branches return `Observable.Empty<(string, MeshNode)>()`, and every upstream
                    // leaf (the existence Read, EnsurePartitionBootstrap, the validators, the
                    // NodeType Exists probe, the save) is an adapter-supplied observable that is
                    // free to complete empty. Most of those branches post a Fail first — those are
                    // ANSWERED and must be left alone. What must never happen is the remainder:
                    // termination with no answer, which leaves the requester's `hub.Observe`
                    // callback pending FOREVER. That is the #981 signature exactly
                    // (`CreateNodeRequest@mesh/<self>`, unanswered, every queue empty, nothing
                    // wedged on an action block) — a hang is never a legitimate outcome, so the
                    // backstop is the invariant, not a guess.
                    //
                    // 🚨 It is gated on BOTH flags, and each guard is load-bearing:
                    //   • `emitted`   — the chain produced a node, so the reply is owed by the
                    //                   post-creation Subscribe above, whose own arms both answer.
                    //                   Answering here would race a success into a failure.
                    //   • `responded` — a branch already answered (already-exists, validation,
                    //                   unknown NodeType). Answering again would post a SECOND
                    //                   response for one correlation.
                    // So the only case left is genuinely unanswerable-otherwise, and the only
                    // correct answer for it is a failure: nothing emitted ⇒ no node was created
                    // ⇒ no Ok can ever be right.
                    if (emitted || System.Threading.Volatile.Read(ref responded) != 0)
                        return;
                    hub.NoteRequestStage(request.Id,
                        $"CREATE_CHAIN_COMPLETED_EMPTY path={node.Path} (unanswered — replying Fail)");
                    logger.LogError(
                        "[CreateNode] chain for {Path} COMPLETED WITHOUT emitting a node and without posting a "
                        + "response — answering Fail so the caller is not left waiting. Find the upstream that "
                        + "completed empty (a Where that dropped the only element, an Observable.Empty branch, or "
                        + "a storage leaf that completed without emitting).",
                        node.Path);
                    Respond(CreateNodeResponse.FailWith(
                        LocalizableText.Keyed(
                            $"Could not create '{node.Path}': the create pipeline terminated without producing a node "
                            + "and without reporting a reason. This is a defect in the create chain, not a rejection of "
                            + "the request — retrying is unlikely to help until it is fixed.",
                            "activity.node.create.chainTerminatedWithoutResult", ("path", node.Path)),
                        NodeCreationRejectionReason.Unknown));
                });

        return request.Processed();
    }

    /// <summary>
    /// 🚨 Did a route actually TAKE this reply — the predicate both create-verdict posts check.
    ///
    /// <para><c>null</c> and <see cref="MessageDeliveryState.Failed"/> are the refusals
    /// <c>MessageService.PostImplGeneric</c> returns when the hub (and its parent) are past
    /// <c>DisposeHostedHubs</c>, stamped <c>POST_REFUSED_SHUTTING_DOWN</c>.
    /// <see cref="MessageDeliveryState.Ignored"/> belongs with them and is the one that reads like
    /// a success: the storm breaker and the aggregate shedder return it WITHOUT enqueueing
    /// anything, so treating it as carried would claim the once-only gate, skip the parent
    /// fallback, and leave the caller waiting out its budget for a verdict that was dropped on the
    /// floor. <c>MessageHub.TryDeliverNackInProcess</c> already rejects exactly this pair
    /// (<c>is not (Failed or Ignored)</c>) for the same reason; this is that rule, not a new
    /// one.</para>
    /// </summary>
    /// <param name="delivery">The post's result, or <c>null</c> when the transport returned none.</param>
    /// <returns><c>true</c> when the reply was accepted for delivery.</returns>
    private static bool WasCarried(IMessageDelivery? delivery)
        => delivery is not null
           && delivery.WasAcceptedForDelivery;

    /// <summary>
    /// 🚨 Posts a terminal <see cref="CreateNodeResponse"/> and VERIFIES that a route took it —
    /// claim-then-verify, the same shape <c>DataExtensions.PostPatchVerdict</c> uses on the UPDATE
    /// leg and for the same reason (#3196, carried to the create leg by #3510).
    ///
    /// <para><b>Why the post's result cannot be discarded.</b> The once-only gate is claimed BEFORE
    /// this runs, which is right — two racing arms must not both answer. But latching is also what
    /// disables the ONE route that still works during teardown: once claimed,
    /// <see cref="RegisterCreateOwnerDisposingNack"/>'s claim returns false and its NACK is never
    /// minted. So a post that is REFUSED — <c>MessageService.PostImplGeneric</c> stamps
    /// <c>POST_REFUSED_SHUTTING_DOWN</c> and hands back a <see cref="MessageDeliveryState.Failed"/>
    /// delivery once this hub is past <c>DisposeHostedHubs</c> — would throw the verdict away AND
    /// shut the door behind it.</para>
    ///
    /// <para>The fallback is the PARENT, and the immediate parent only. Walking the chain to the
    /// first ancestor that can still post is correct about the caller and was MEASURED at ~10× on
    /// teardown (MeshWeaver.Content.Test 29 s → 176 s) because every hub going down with a delivery
    /// outstanding then wakes callers mid-drain; it was implemented and reverted for that, and the
    /// note lives on <c>RegisterOwnerDisposingNack</c>.</para>
    ///
    /// <para>A miss on both routes is a checked fact, not a guess, so it is logged rather than
    /// swallowed — the caller is then genuinely unreachable from this process and will fall back to
    /// its own bound.</para>
    /// </summary>
    /// <param name="hub">The hub that owes the reply.</param>
    /// <param name="request">The in-flight create being answered.</param>
    /// <param name="response">The verdict.</param>
    /// <param name="parent">The parent hub, captured on the handler's turn — never resolved here,
    /// which can run at disposal time.</param>
    /// <param name="logger">Logger for the both-routes-missed case.</param>
    private static void PostCreateVerdict(
        IMessageHub hub,
        IMessageDelivery<CreateNodeRequest> request,
        CreateNodeResponse response,
        IMessageHub? parent,
        ILogger logger)
    {
        if (WasCarried(hub.Post(response, o => o.ResponseFor(request))))
            return;

        ReportVerdictWithNoRoute(hub, request, response, parent, logger, "[CreateNode]");
    }

    /// <summary>
    /// Last-resort route for a create verdict this hub can no longer post, and the honest report
    /// when there is none.
    ///
    /// <para>🚨 The level is CALIBRATED, not chosen once. A parent already past
    /// <see cref="MessageHubRunLevel.DisposeHostedHubs"/> means the whole tree is going down, which
    /// is the ROUTINE teardown shape — logging it at Warning would put a line in front of on-call
    /// on every shutdown that had a create in flight, the same noise the create chain's cancellation
    /// arm was demoted for. A parent that is still up and whose post is nevertheless refused is a
    /// different fact: somebody in this process may be waiting for an answer that existed, and that
    /// IS worth a Warning.</para>
    /// </summary>
    private static void ReportVerdictWithNoRoute(
        IMessageHub hub,
        IMessageDelivery<CreateNodeRequest> request,
        CreateNodeResponse response,
        IMessageHub? parent,
        ILogger logger,
        string channel)
    {
        if (parent is null || parent.RunLevel >= MessageHubRunLevel.DisposeHostedHubs)
        {
            logger.LogDebug(
                "{Channel} {Hub} owes a verdict for {Path} and no route remains — its own post is "
                + "closed (run level {RunLevel}) and its parent is past DisposeHostedHubs, i.e. the "
                + "whole tree is going down. Request {RequestId}.",
                channel, hub.Address, request.Message.Node.Path, hub.RunLevel, request.Id);
            return;
        }

        if (WasCarried(parent.Post(response, o => o.ResponseFor(request))))
            return;

        logger.LogWarning(
            "{Channel} the verdict for request {RequestId} on {Hub} reached NO route: this hub's "
            + "post was refused (run level {RunLevel}) and its parent {Parent}, which is still up, "
            + "could not carry it either. A requester in this process is now waiting out its own "
            + "bound for an answer that existed. Path: {Path}.",
            channel, request.Id, hub.Address, hub.RunLevel, parent.Address,
            request.Message.Node.Path);
    }

    /// <summary>
    /// 🚨 <b>Owner-side disposal NACK for an in-flight <see cref="CreateNodeRequest"/> — the
    /// remaining half of #3510, and the exact counterpart of
    /// <c>DataExtensions.RegisterOwnerDisposingNack</c> on the UPDATE leg.</b>
    ///
    /// <para><b>The asymmetry it removes.</b> <see cref="HandleCreateNodeRequest"/> returns
    /// <c>Processed()</c> immediately and owes its reply from a DETACHED reactive chain whose legs
    /// reach storage, the partition bootstrap, the validators and the post-creation handlers — all
    /// of which can be waiting on something that dies with this hub. Rx's <c>onCompleted</c>
    /// backstop covers "the chain ended without emitting"; NOTHING covered "the chain never
    /// terminated at all", which is the outcome a hub going away under it produces. The requester
    /// was then left with silence: CD 7950's trail ends
    /// <c>HANDLER_ENTER → UPSERT_READ absent → create → HANDLER_EXIT state=Processed ⇒ (nothing)</c>,
    /// and the install ran out its ten-minute bound with no name for what happened. #3603's
    /// <see cref="InnerCreateVerdictBound"/> made that a NAMED refusal instead of a hang, but a
    /// refusal is still a failure: where the update leg is told <c>OwnerDisposing</c> and re-drives
    /// against the fresh activation and SUCCEEDS, the create leg could only say "the outcome is
    /// unknown".</para>
    ///
    /// <para><b>Why the code is <see cref="MeshNodeErrorCode.OwnerDisposing"/> and what it claims
    /// here.</b> On the patch leg the code carries "provably NEVER applied", because the owner
    /// registers it at handler entry, where the merge demonstrably has not run. A create is not
    /// that shape: the row may already be written when the hub goes. So this NACK claims only what
    /// the code's retry contract needs — <i>this activation went away owing the verdict, and a
    /// re-drive against the fresh one is meaningful</i> — and the message says so rather than
    /// promising rollback. The re-drive is safe BY CONSTRUCTION: a create whose row did land is
    /// answered <see cref="NodeCreationRejectionReason.NodeAlreadyExists"/>, which the upsert's
    /// create arm already folds into the update path, and which a direct caller reads as the
    /// definite answer it is.</para>
    ///
    /// <para><b>Transport: the PARENT, and no sink.</b> Disposal actions run in the ShutDown phase,
    /// where this hub's own <c>Post</c> is gated closed, so the NACK posts through the parent —
    /// correlation rides <c>ResponseFor</c>'s RequestId, never the posting hub's identity. There is
    /// deliberately no <c>ILatePatchVerdictSink</c> analogue: that registry serves
    /// <c>MeshNodeStreamHandle.UpdateRemote</c>'s armed write watches, whose ~2 s bounded wait has
    /// usually closed by the time a late verdict lands. A create's waiter is an ordinary
    /// <c>hub.Observe</c> callback that stays armed for the caller's whole budget, so the post IS
    /// the designed seam here — the same distinction <c>RoutePatchVerdict</c> draws when it posts
    /// FIRST on the live path.</para>
    ///
    /// <para><b>What it costs, stated rather than hidden.</b> One registrant per create, held in the
    /// hub's composite until the hub is disposed — <c>RegisterForDisposal</c> has no unregister, and
    /// giving it one would be a member added to <c>IMessageHub</c>. The UPDATE leg already registers
    /// two to four per patch on the owning hub (<c>RegisterOwnerDisposingNack</c>, the ack watcher's
    /// <c>postSub</c>/<c>deferSub</c>/<c>flushSub</c>), so this is the established multiplicity, at
    /// half of it.</para>
    /// </summary>
    /// <param name="hub">The hub handling the create — the activation whose disposal strands it.</param>
    /// <param name="request">The in-flight create to NACK on disposal.</param>
    /// <param name="parent">The parent hub, captured on the handler's turn. 🚨 Never resolved from
    /// inside the disposal action: a hub's lifetime scope (or an ancestor's) can already be closed
    /// when a ShutDown-phase registrant runs, and the resolve then throws where the verdict is owed.</param>
    /// <param name="tryClaimResponse">Claims the handler's once-only response gate; false ⇒ the
    /// create has already been answered and this registration is a no-op.</param>
    /// <param name="logger">Logger, captured on the handler's turn for the same reason as
    /// <paramref name="parent"/>.</param>
    private static void RegisterCreateOwnerDisposingNack(
        IMessageHub hub,
        IMessageDelivery<CreateNodeRequest> request,
        IMessageHub? parent,
        Func<bool> tryClaimResponse,
        ILogger logger)
    {
        var hubPath = hub.Address.ToString();
        hub.RegisterForDisposal(_ =>
        {
            if (!tryClaimResponse())
                return;
            // Composed ONCE and used for both halves, so MeshNodeError.Message and the keyed
            // refusal cannot drift into two differently-worded reports of one teardown.
            var disposalRefusal = LocalizableText.Keyed(
                $"the activation '{hubPath}' handling this create was disposed before the create "
                + "chain reached a verdict — the create was NOT completed by that activation; "
                + "re-drive it against the fresh one (a row that did land answers "
                + "NodeAlreadyExists). 🚨 The hub is NAMED in the sentence, not only in the "
                + "structured payload: the requester is usually in another process and sees none of "
                + "this hub's log, so an unnamed teardown leaves the next occurrence unattributable "
                + "from the only side that can see it.",
                "activity.node.create.ownerDisposing", ("hub", hubPath));
            var nodeErr = new MeshNodeError(
                MeshNodeErrorCode.OwnerDisposing, hubPath, disposalRefusal.English);
            var resp = CreateNodeResponse.FailWith(disposalRefusal, NodeCreationRejectionReason.Unavailable)
                with { NodeError = nodeErr };
            hub.NoteRequestStage(request.Id, "CREATE_OWNER_DISPOSING_NACK");
            // 🚨 This hub's OWN Post is gated closed in the ShutDown phase, so the NACK travels
            // through the parent — and where even that cannot carry it, the report is calibrated
            // rather than shouted. See ReportVerdictWithNoRoute. The framework's last-resort
            // in-process carrier (MessageHub.TryDeliverNackInProcess, #4072) covers a
            // DeliveryFailure in that state; a typed reply has no such bypass, and inventing one
            // for this leg would be a second transport for every ordinary create.
            ReportVerdictWithNoRoute(hub, request, resp, parent, logger,
                "[CreateNode] OwnerDisposing NACK:");
        });
    }

    /// <summary>
    /// Turns <see cref="IStorageAdapter.Write"/>'s DECLINE sentinel into the SAME speaking fault the
    /// composite <c>PersistenceService.Write</c> already raises for the identical condition — and
    /// records <c>CREATE_SAVE_DECLINED</c> on the request's fate trail so a capture names the adapter
    /// that declined instead of just saying the chain went empty (#981, #1011).
    ///
    /// <para><b>The asymmetry this removes.</b> <c>null</c> from <c>Write</c> is the documented
    /// try-then-claim sentinel — "this adapter does not own this path", NOT "the write succeeded".
    /// <c>PersistenceService</c> folds it across its writable providers and, when every one declines,
    /// THROWS <i>"Could not save '{path}': no writable storage provider accepted the node."</i>, which
    /// the create handler's <c>onError</c> arm answers correctly. But the resolved
    /// <see cref="IStorageAdapter"/> is not always that composite: the non-partitioned wirings resolve
    /// a single adapter (decorated), and several of those decline by contract —
    /// <c>PathFilteringStorageAdapter</c> for a non-matching path, <c>PostgreSqlPathRoutingAdapter</c>
    /// / <c>SnowflakePathRoutingAdapter</c> for an unroutable partition, <c>RoutingProxyAdapter</c>
    /// when no partition hub claims the path, <c>StaticNodeStorageAdapter</c> always. The old
    /// <c>.Where(n => n is not null)</c> dropped that null, the chain completed empty, and no response
    /// was ever posted — so ONE condition either failed cleanly or HUNG FOREVER depending purely on
    /// which adapter the hub happened to resolve. Whether a caller gets an answer must not depend on
    /// the storage wiring underneath it.</para>
    ///
    /// <para>The fault is an <see cref="InvalidOperationException"/> for the same reason: that is what
    /// <c>PersistenceService</c> throws, so both paths now produce a byte-identically-shaped
    /// <c>CreateNodeResponse.FailWith(Verbatim(ex.Message), ValidationFailed)</c> from the one
    /// <c>onError</c> arm.</para>
    /// </summary>
    /// <param name="save">The adapter write (already composed with its change-feed publish).</param>
    /// <param name="hub">The hub handling the request — used to record the ledger stage.</param>
    /// <param name="requestId">The awaited request's delivery id.</param>
    /// <param name="adapter">The adapter that produced the sentinel, named in the fault + stage.</param>
    /// <param name="path">The path that was not claimed.</param>
    /// <returns>The saved node, or a fault naming the declining adapter. Never a silent completion.</returns>
    private static IObservable<MeshNode> RequireClaimedWrite(
        this IObservable<MeshNode?> save,
        IMessageHub hub,
        string? requestId,
        IStorageAdapter adapter,
        string path)
        => save.SelectMany(saved =>
        {
            if (saved is not null)
                return Observable.Return(saved);
            hub.NoteRequestStage(requestId,
                $"CREATE_SAVE_DECLINED adapter={adapter.GetType().Name} path={path}");
            return Observable.Throw<MeshNode>(new InvalidOperationException(
                $"Could not save '{path}': the storage adapter '{adapter.GetType().Name}' declined the write "
                + "(the try-then-claim null sentinel — no writable storage provider accepted the node)."));
        });

    /// <summary>
    /// COMPENSATING ROLLBACK for a create whose CRITICAL post-creation step failed (#638) —
    /// the second half of "a create is all-or-nothing".
    ///
    /// <para>Only a handler that declares <c>INodePostCreationHandler.FailsCreateOnError</c>
    /// reaches here (<see cref="RunPostCreationHandlersObs"/> swallows best-effort handlers), so
    /// the create's contract is genuinely unmet: the canonical case is a top-level
    /// <c>Space</c> whose creator-Admin grant did not land, which used to leave a partition
    /// root nobody owns — un-writable (RLS denies everyone), un-deletable, and un-re-creatable
    /// ("Node already exists"). Removing the row is what makes the caller's retry work.</para>
    ///
    /// <para><b>It deletes ONLY the row THIS create wrote.</b> Two guards, in order:
    /// <list type="number">
    ///   <item><c>mode == "create"</c> — the transient→Active <i>confirm</i> path targets a node
    ///     that ALREADY existed before the request, so there is nothing of ours to remove.</item>
    ///   <item>A lineage check against the durable row: only a row whose
    ///     <see cref="MeshNode.CreatedDate"/> is still the stamp this create wrote is removed. A
    ///     different stamp means the path is no longer "our" node (a concurrent recreate), and
    ///     the rollback stands down and says so rather than destroying someone else's state. A row
    ///     the store returns with NO stamp establishes neither and is reported
    ///     <see cref="RollbackDisposition.Undetermined"/>.</item>
    /// </list>
    /// Re-running it is harmless: an already-absent row reports "nothing to roll back".</para>
    ///
    /// <para>🚨 <b>The check only works because the stamp is STORAGE-STABLE</b>
    /// (<see cref="MeshNode.StorageStable"/>, #4506). It compares an in-memory value against the
    /// same value after a round trip through a column, so a stamp the column cannot hold exactly
    /// makes the rollback disown the row it just wrote. That is not hypothetical — it is what a raw
    /// <c>DateTimeOffset.UtcNow</c> (100 ns) does against PostgreSQL <c>timestamptz</c>
    /// (microseconds), and the failure mode is silent and in the WORSE direction: the ghost row
    /// survives and the caller is told to clean up by hand. Both create paths therefore mint and
    /// floor through <see cref="MeshNode.StorageStableNow"/>; do not reintroduce a bare
    /// <c>UtcNow</c> stamp on a node.</para>
    ///
    /// <para>🚨 <b>It is a lineage check, NOT a transactional guarantee, and the gap is the read.</b>
    /// The read and <c>DeleteAndPublish</c> are two separate storage turns with nothing holding the
    /// row between them, and nothing serialises the path either — the create handler returns
    /// <c>Processed()</c> immediately and this chain runs on the IO pool, not inside a hub turn. So
    /// a delete-then-recreate that lands in the gap has its REPLACEMENT deleted. Closing that needs
    /// a conditional delete in the <see cref="IStorageAdapter"/> contract (the DELETE-side twin of
    /// <see cref="IStorageAdapter.WriteIfVersion"/>) implemented by every backend, which is tracked
    /// on #4506 — it is deliberately not worked around here. See
    /// <c>Doc/Architecture/BulkCreateCompensation</c> for exactly which interleavings the check does
    /// and does not exclude.</para>
    ///
    /// <para><b>Partition artifacts are deliberately NOT dropped.</b> A top-level create may have
    /// provisioned the partition's backing store (schema + tables) through
    /// <c>OwnsPartitionProvisioningValidator</c> before the row was written. Provisioning is
    /// idempotent, so leaving it costs the retry nothing — whereas DROPping it is not reversible
    /// and would destroy data whenever the schema was NOT introduced by this create (exactly the
    /// case when a user retries a create over the residue of an earlier one). An empty
    /// provisioned schema with no root is inert; the write guard's speaking error names that
    /// state (<c>PartitionWriteGuardValidator.DescribeOwnerlessPartition</c>). The additional
    /// nodes a handler emits (e.g. the <c>Admin/Partition/{id}</c> definition) are written only
    /// AFTER its <c>Handle</c> succeeded (the <c>Concat</c> in the runner), so a failed critical
    /// handler leaves none behind.</para>
    ///
    /// <para>Emits exactly one <see cref="RollbackOutcome"/> — a human-readable sentence, which the
    /// caller appends to the original failure, plus whether a row is still there. A rollback that
    /// could not run is REPORTED, never swallowed.</para>
    /// </summary>
    private static IObservable<RollbackOutcome> CompensateFailedCreate(
        IMessageHub hub, MeshNode created, string mode, ILogger logger)
    {
        if (!string.Equals(mode, "create", StringComparison.Ordinal))
            return Observable.Return(new RollbackOutcome(RollbackDisposition.NothingToRemove,
                $"The node at '{created.Path}' existed before this request, so nothing was rolled back."));

        // 🚨 DEFERRED, with the Catch below OUTSIDE it: this builder resolves the handling hub's
        // services, and both callers (the single create's error arm, the bulk rollback's Concat)
        // may run it after that hub is disposed. Resolved eagerly, the ObjectDisposedException left
        // the caller's Subscribe callback — or aborted the bulk Concat before later ghosts were
        // compensated — instead of becoming the Undetermined outcome every other rollback fault is.
        return Observable.Defer(() =>
        {
            var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
            if (persistence is null)
                return Observable.Return(new RollbackOutcome(RollbackDisposition.NothingToRemove,
                    "Nothing was persisted (no storage adapter), so there was nothing to roll back."));

            var changeFeed = hub.ServiceProvider.GetService<IMeshChangeFeed>();
            var accessService = hub.ServiceProvider.GetService<AccessService>();

            return persistence.Read(created.Path, hub.JsonSerializerOptions)
                .Take(1)
                .DefaultIfEmpty(null)
                .SelectMany(stored =>
                {
                    if (stored is null)
                        return Observable.Return(new RollbackOutcome(RollbackDisposition.NothingToRemove,
                            $"No row remains at '{created.Path}' — nothing to roll back."));

                    // 🚨 NO STAMP AT ALL IS NOT "SOMEBODY ELSE'S ROW" (#4506). The create path always
                    // stamps CreatedDate, so `created.CreatedDate` is never default here — but the
                    // STORED value can be, and then the lineage check has established NOTHING rather
                    // than established a mismatch. A row written before its table had the column carries
                    // none, and no update adds it; a store without the column returns none for any row,
                    // ours included. Answering LeftInPlace there told
                    // the operator a specific, false thing — "the stored row is no longer the one this
                    // request wrote" — about a row nothing was compared on. Undetermined is the state
                    // that says what actually happened, and it is quoted for a human exactly the same
                    // way; neither state deletes anything.
                    if (stored.CreatedDate == default)
                    {
                        logger.LogError(
                            "[CreateNode] rollback UNDETERMINED at {Path}: the store returned a row carrying NO creation "
                            + "stamp, so it could not be compared with this create's ({OurCreated:O}) — not deleting a row "
                            + "whose lineage was never established",
                            created.Path, created.CreatedDate);
                        return Observable.Return(new RollbackOutcome(RollbackDisposition.Undetermined,
                            $"The node at '{created.Path}' was NOT rolled back: the store returned the row without a "
                            + "creation stamp, so whether it is the one this request wrote could NOT be established. "
                            + "Check it manually before retrying."));
                    }

                    if (stored.CreatedDate != created.CreatedDate)
                    {
                        logger.LogError(
                            "[CreateNode] rollback STOOD DOWN at {Path}: the stored row (created {StoredCreated:O}) is not "
                            + "the one this create wrote (created {OurCreated:O}) — refusing to delete a node we did not create",
                            created.Path, stored.CreatedDate, created.CreatedDate);
                        return Observable.Return(new RollbackOutcome(RollbackDisposition.LeftInPlace,
                            $"The node at '{created.Path}' was NOT rolled back: the stored row is no longer the one this "
                            + "request wrote. Remove it manually before retrying."));
                    }

                    // The rollback is infrastructure repairing its OWN half-finished write, on a node
                    // whose ownership grant is exactly what failed — so it runs as System (the caller
                    // provably cannot authorize a delete on a partition nobody was granted).
                    return AsSystem(accessService,
                            () => persistence.DeleteAndPublish(created.Path, changeFeed, created.NodeType).Take(1))
                        .Do(_ => logger.LogWarning(
                            "[CreateNode] rolled back partially-created node at {Path} — the create is all-or-nothing (#638)",
                            created.Path))
                        .Select(_ => new RollbackOutcome(RollbackDisposition.Removed,
                            $"The partially-created node at '{created.Path}' was rolled back; the create can be retried."));
                });
        })
            .Catch<RollbackOutcome, Exception>(ex =>
            {
                // 🚨 UNDETERMINED, not "still present". The fault may be the READ that would have
                // established presence, so asserting a row is there is a claim this branch never
                // made — and on a batch it would be counted as a surviving row.
                logger.LogError(ex,
                    "[CreateNode] ROLLBACK FAILED at {Path} — whether the partially-created node remains is undetermined",
                    created.Path);
                return Observable.Return(new RollbackOutcome(RollbackDisposition.Undetermined,
                    $"Rolling back '{created.Path}' FAILED ({ex.Message}) — whether a row remains there could NOT be "
                    + "established; check it manually before retrying."));
            })
            .Take(1);
    }

    /// <summary>
    /// What ONE <see cref="CompensateFailedCreate"/> established about the path it was pointed at.
    ///
    /// <para>🚨 FOUR states, not a boolean. A batch rollback reports a COUNT, and a count built from
    /// "removed, or anything else" says things that were never established: an already-absent row is
    /// not one this rollback removed, and a rollback whose READ failed has not established that a
    /// row is still there. Those are three different sentences and two different consequences —
    /// which is <see cref="Undetermined"/>'s whole reason for existing, the same distinction
    /// <c>Doc/Architecture/UndeterminedIsNotNo</c> draws for a gate.</para>
    /// </summary>
    private enum RollbackDisposition
    {
        /// <summary>This rollback deleted the row this create wrote. It is gone, by our hand.</summary>
        Removed,

        /// <summary>There was no row of ours to remove — none was written (the confirm path, or no
        /// storage adapter), or none remained. Nothing is left behind, and nobody did it here.</summary>
        NothingToRemove,

        /// <summary>A row was READ and deliberately NOT removed, because it is no longer the one
        /// this request wrote. Something IS there, and only a human can decide about it.</summary>
        LeftInPlace,

        /// <summary>Neither was established: the read or the delete failed. Whether a row remains is
        /// UNKNOWN — never report it as either.</summary>
        Undetermined,
    }

    /// <summary>
    /// The outcome of ONE <see cref="CompensateFailedCreate"/>: what it established, plus the
    /// sentence the caller appends to the original cause.
    ///
    /// <para>The singular create rolls back exactly one node and can simply quote the sentence. A
    /// BULK create rolls back the failed node plus every node whose post-creation handlers never
    /// ran (#4449), so the outcome has to be readable WITHOUT parsing prose: the batch counts what
    /// it actually removed, says separately how many had nothing left to remove, and quotes verbatim
    /// every path a human has to look at.</para>
    /// </summary>
    /// <param name="Disposition">What this rollback established about the path.</param>
    /// <param name="Message">The human-readable outcome sentence.</param>
    private readonly record struct RollbackOutcome(RollbackDisposition Disposition, string Message);

    /// <summary>
    /// Handles <see cref="CreateNodesRequest"/> — the BULK sibling of
    /// <see cref="HandleCreateNodeRequest"/>. One request creates N plain nodes with ONE batched
    /// existence read, ONE partition bootstrap per distinct partition, the full validator/RLS +
    /// type-existence pass for EVERY node BEFORE anything is written, then ONE
    /// <see cref="StorageAdapterChangeFeedExtensions.InsertManyAndPublishCreated"/> in caller order with the change-feed
    /// <c>Created</c> publishes following post-commit in that same order, and the post-creation
    /// handlers per created node. Satellites and <c>AccessAssignment</c> nodes are refused (their
    /// guards and side effects are deliberately per-node); existing paths are skipped and
    /// reported, never overwritten. Validate-all-then-write: a pre-write failure writes NOTHING.
    ///
    /// Fully synchronous handler — returns <see cref="IMessageDelivery"/>, never Task; the
    /// terminal response is posted from inside the reactive chain (see
    /// <see cref="HandleCreateNodeRequest"/>'s note).
    /// </summary>
    private static IMessageDelivery HandleCreateNodesRequest(
        IMessageHub hub,
        IMessageDelivery<CreateNodesRequest> request)
    {
        var logger = hub.ServiceProvider.GetRequiredService<ILoggerFactory>()
            .CreateLogger("MeshWeaver.Mesh.CreateNodes");
        var meshConfig = hub.ServiceProvider.GetService<MeshConfiguration>();
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        var changeFeed = hub.ServiceProvider.GetService<IMeshChangeFeed>();

        // 🚨 LocalizableText, not string (#4507). CreateNodesResponse.Error is the ENGLISH wire
        // value services fold into logs and exception messages; the refusal a viewer reads travels
        // KEYED on the response's ActivityLog, which this overload attaches. Text this process did
        // not author reaches it as LocalizableText.Verbatim, and that name is the review signal.
        void PostFail(LocalizableText refusal, NodeCreationRejectionReason reason, string? failedPath = null,
            ImmutableList<MeshNode>? created = null)
            => hub.Post(CreateNodesResponse.FailWith(refusal, reason, failedPath, created),
                o => o.ResponseFor(request));

        if (meshConfig == null)
        {
            PostFail(LocalizableText.Keyed("MeshConfiguration not available", NoMeshConfigurationKey),
                NodeCreationRejectionReason.Unknown);
            return request.Processed();
        }
        // FAIL CLOSED on missing storage — same contract as the singular create (a create that
        // cannot persist must error, never ack).
        if (persistence == null)
        {
            logger.LogError(
                "[CreateNodes] REFUSED batch of {Count}: no IStorageAdapter on hub {Hub} — the creates would be acked but never persisted.",
                request.Message.Nodes?.Count ?? 0, hub.Address);
            PostFail(
                LocalizableText.Keyed(
                    $"No storage adapter on hub '{hub.Address}' — refusing the batch because it could not be persisted.",
                    "activity.node.bulkCreate.noStorageAdapter", ("hub", hub.Address.ToString())),
                NodeCreationRejectionReason.Unknown);
            return request.Processed();
        }

        // Same identity rule as the singular create (RequestIdentity): an authenticated
        // non-platform sender is the requester, whatever the message body names.
        var createdBy = RequestIdentity.Resolve(request.Message.CreatedBy, request.AccessContext);

        var nodes = request.Message.Nodes ?? ImmutableList<MeshNode>.Empty;
        if (nodes.Count == 0)
        {
            hub.Post(CreateNodesResponse.Ok(ImmutableList<MeshNode>.Empty, ImmutableList<string>.Empty),
                o => o.ResponseFor(request));
            return request.Processed();
        }

        // ——— Phase 0: synchronous structural guards — the whole batch fails on the first offender,
        // so a caller can never land half a plan behind a refusal it didn't see. ———
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in nodes)
        {
            // A null entry (deserialization artifact / caller bug) must refuse the batch as a
            // structured response, never surface as a NullReferenceException.
            if (candidate is null)
            {
                PostFail(
                    LocalizableText.Keyed("Batch contains a null node entry",
                        "activity.node.bulkCreate.nullEntry"),
                    NodeCreationRejectionReason.ValidationFailed);
                return request.Processed();
            }
            // The per-NODE structural rules live on the request itself (CreateNodesRequest.BulkRefusal)
            // — ONE statement of what may travel in a bulk create, so a caller that has to split a set
            // into "batchable" and "not" (StaticRepoImporter, per write stage) asks the same function
            // instead of re-deriving it. Only the BATCH-level rules stay here: a null entry and a
            // duplicate path are properties of the list, not of any node in it.
            if (CreateNodesRequest.BulkRefusalText(candidate) is { } refusal)
            {
                PostFail(refusal.Error, refusal.Reason, candidate.Path);
                return request.Processed();
            }
            if (!seenPaths.Add(candidate.Path))
            {
                PostFail(
                    LocalizableText.Keyed($"Duplicate path in batch: '{candidate.Path}'",
                        "activity.node.bulkCreate.duplicatePath", ("path", candidate.Path)),
                    NodeCreationRejectionReason.InvalidPath, candidate.Path);
                return request.Processed();
            }
        }

        var options = hub.JsonSerializerOptions;
        var capturedBy = createdBy;
        // What the write phase reported as committed — read by the terminal error path so a storage
        // failure mid-batch reports what actually landed instead of guessing.
        var written = ImmutableList<MeshNode>.Empty;
        // The nodes the write phase ATTEMPTED, exactly as stamped (set right before the write
        // subscribes). The write can throw after partially committing (each node commits on
        // its own, then a later one faults) WITHOUT emitting — `written` then stays empty although
        // nodes exist. The error path probes these paths and rolls back what landed; the STAMPED
        // nodes are kept, not just their paths, because the rollback recognises its own rows by the
        // creation stamp this request minted.
        ImmutableList<MeshNode> attempted = ImmutableList<MeshNode>.Empty;
        // Earlier attempts at the same paths whose answer was lost and which are not settled yet (#9926):
        // this request takes them over, and gives back the ones it does not write.
        var ledger = hub.ServiceProvider.GetService<PendingWriteLedger>();
        var superseded = ImmutableList<PendingWrite>.Empty;

        // ——— Phase 1: existence — ONE batched authoritative read plus the static/config fallback
        // the singular create consults (a definition-only catalog type-def is NOT a real node). ———
        (ledger?.TakeOver(nodes.Select(n => n.Path).ToImmutableList()) ?? Observable.Return(superseded))
            .Do(taken => superseded = taken)
            .SelectMany(_ => persistence.ReadMany(nodes.Select(n => n.Path).ToArray(), options)
                .Select(existingNode => existingNode.Path)
                .ToList())
            .SelectMany(persistedPaths =>
            {
                var existing = new HashSet<string>(persistedPaths, StringComparer.Ordinal);
                foreach (var candidate in nodes)
                {
                    if (existing.Contains(candidate.Path))
                        continue;
                    // Same ONE predicate the singular create and every serve seam use (#1209) —
                    // a definition-only catalog type-def is not a real node at this path.
                    if (hub.ServiceProvider.FindServedStaticNode(candidate.Path) is not null)
                        existing.Add(candidate.Path);
                }

                var existingPaths = nodes.Where(n => existing.Contains(n.Path))
                    .Select(n => n.Path).ToImmutableList();
                var toCreate = nodes
                    .Where(n => !existing.Contains(n.Path))
                    // The 1b' stale-self-default MainNode repair from the singular path — the SAME
                    // helper, not a second copy of the rule (satellites are refused above, so the
                    // satellite normalization does not apply here).
                    .Select(n => RepairStaleSelfDefaultMainNode(n, meshConfig))
                    .ToImmutableList();

                if (toCreate.Count == 0)
                {
                    hub.Post(CreateNodesResponse.Ok(ImmutableList<MeshNode>.Empty, existingPaths),
                        o => o.ResponseFor(request));
                    return Observable.Empty<(ImmutableList<MeshNode> Created, ImmutableList<string> Existing)>();
                }

                // ——— Phase 2: partition bootstrap ONCE per distinct partition (the bootstrap
                // itself is idempotent and re-healing; batching it is pure round-trip economy). ———
                var bootstrap = toCreate
                    .Where(n => !string.IsNullOrEmpty(n.Namespace))
                    .GroupBy(n => n.Segments[0], StringComparer.Ordinal)
                    .Select(group => EnsurePartitionBootstrap(
                        hub, group.First(),
                        new CreateNodeRequest(group.First()) { CreatedBy = capturedBy }, logger))
                    .Concat()
                    .ToList()
                    .Select(_ => System.Reactive.Unit.Default);

                // ——— Phase 3: validators (RLS included) for EVERY node, sequential, before any
                // write. First failure fails the whole request — nothing has been written yet. ———
                var validate = toCreate
                    .Select(n => RunCreationValidatorsObs(
                            hub, n, new CreateNodeRequest(n) { CreatedBy = capturedBy })
                        .Select(error => (Node: n, Error: error)))
                    .Concat()
                    .Where(t => t.Error != null)
                    .Take(1)
                    .Select(t => ((MeshNode Node, (LocalizableText? Refusal, NodeCreationRejectionReason Reason)? Error)?)t)
                    .DefaultIfEmpty(null);

                // ——— Phase 4: type existence per DISTINCT NodeType (static provider, else
                // persistence — same recognition order as the singular create). ———
                var typesToProbe = toCreate
                    .Select(n => n.NodeType)
                    .Where(t => !string.IsNullOrEmpty(t))
                    .Select(t => t!)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                // 🚨 THE SAME VERDICT AS THE SINGULAR CREATE, not a second predicate. This probed
                // with `persistence.Exists` while claiming "the same recognition order as the
                // singular create" — true until the singular path gained the content test, after
                // which a CreateNodesRequest could still land an instance naming a path a
                // Store/Plugin root occupies, exactly as the singular create refused it. A bulk
                // writer that accepts what the singular one refuses is the #2993 drift wearing a
                // different verb, and installers use the bulk one. Review finding on the #5008
                // change; `NodeTypeResolution.Resolve` already consults the static provider first,
                // so the fast path is kept by the predicate rather than duplicated here.
                var probeTypes = typesToProbe
                    .Select(type => NodeTypeResolution.Resolve(hub, type)
                        .Select(verdict => (Type: type, Verdict: verdict)))
                    .Concat()
                    .Where(t => !t.Verdict.Resolves)
                    .Take(1)
                    .Select(t => ((string Type, NodeTypeVerdict Verdict)?)t)
                    .DefaultIfEmpty(null);

                return bootstrap
                    .SelectMany(_ => validate)
                    .SelectMany(validationFailure =>
                    {
                        if (validationFailure is { } failure)
                        {
                            logger.LogWarning(
                                "[CreateNodes] validator rejected {Path}: {Error} — batch of {Count} refused, nothing written",
                                failure.Node.Path, failure.Error!.Value.Refusal?.English, toCreate.Count);
                            PostFail(
                                failure.Error.Value.Refusal
                                ?? LocalizableText.Keyed("Validation failed", ValidationFailedKey),
                                failure.Error.Value.Reason, failure.Node.Path);
                            return Observable.Empty<(ImmutableList<MeshNode>, ImmutableList<string>)>();
                        }

                        return probeTypes.SelectMany(missingType =>
                        {
                            if (missingType is { } missing)
                            {
                                var offender = toCreate.First(n => string.Equals(
                                    n.NodeType, missing.Type, StringComparison.Ordinal));
                                // The occupant travels with the verdict, so the BULK refusal names
                                // what is in the way exactly as the singular one does — otherwise a
                                // caller learns the remedy or not depending on which verb they used.
                                PostFail(
                                    missing.Verdict.Occupant is { } occupant
                                        ? NodeTypeResolution.Occupied(
                                            offender.Path, missing.Type, occupant)
                                        : LocalizableText.Keyed(
                                            $"NodeType '{missing.Type}' is not registered",
                                            NodeTypeNotRegisteredKey, ("nodeType", missing.Type)),
                                    NodeCreationRejectionReason.InvalidNodeType, offender.Path);
                                return Observable.Empty<(ImmutableList<MeshNode>, ImmutableList<string>)>();
                            }

                            // ——— Phase 5: stamps — identical to the singular create, INCLUDING the
                            // storage-stable mint (#4506): every node this batch emits carries a
                            // timestamp its own row can hold exactly, because the rollback compares
                            // these values against the durable ones. ———
                            var now = MeshNode.StorageStableNow();
                            var stamped = toCreate.Select(n => n with
                            {
                                State = MeshNodeState.Active,
                                CreatedDate = RequestIdentity.Moment(n.CreatedDate, capturedBy, now),
                                CreatedBy = RequestIdentity.Author(n.CreatedBy, capturedBy),
                                LastModified = RequestIdentity.Moment(n.LastModified, capturedBy, now),
                                LastModifiedBy = RequestIdentity.Author(n.LastModifiedBy, capturedBy),
                                Version = n.Version > 0 ? n.Version : 1,
                            }).ToImmutableList();

                            // ——— Phase 6: ordered INSERTS. The Created publishes follow the last
                            // commit in caller order, so stream caches, live queries AND the
                            // resolution caches invalidate for every node.
                            //
                            // 🚨 Never an upsert (#9926): a path another create committed after the
                            // phase-1 read is that create's node. It is reported as existing, exactly
                            // as if phase 1 had seen it, and its steps are left to its own create. ———
                            attempted = stamped;
                            if (ledger is not null)
                                stamped
                                    .SelectMany(n => superseded.Where(w => string.Equals(w.Path, n.Path, StringComparison.OrdinalIgnoreCase)))
                                    .Select(write => PendingWriteRecovery.SettleIsolated(ledger,
                                        new PendingWriteOutcome(write, PendingWriteVerdict.Superseded, null), logger))
                                    .Concat()
                                    .Subscribe(
                                        _ => { },
                                        ex => logger.LogError(ex, "[CreateNodes] settling superseded pending writes failed"));
                            return persistence.InsertManyAndPublishCreated(stamped, options, changeFeed)
                                .Do(result => written = result.Created)
                                .SelectMany(result =>
                                {
                                    var (list, taken) = result;
                                    if (!taken.IsEmpty)
                                        logger.LogInformation(
                                            "[CreateNodes] {Count} path(s) were created by another request after this one's "
                                            + "existence read, and are left to it: {Paths}", taken.Count, string.Join(", ", taken));
                                    if (list.Count + taken.Count != stamped.Count)
                                    {
                                        // No handler has run for ANY of these rows, so they are the
                                        // same ghosts a mid-batch storage fault leaves: roll them back.
                                        var accepted = list.Select(n => n.Path).ToHashSet(StringComparer.Ordinal);
                                        return RollBackPartialLanding(
                                                hub, stamped.Where(n => accepted.Contains(n.Path)).ToImmutableList(),
                                                stamped.Count,
                                                $"Storage accepted {list.Count + taken.Count} of {stamped.Count} nodes — the batch did not land completely.",
                                                logger)
                                            // Unknown even when every row was removed: the storage DECLINED
                                            // part of the batch, and declining is not an outage that ends.
                                            .Do(rollback => PostFail(rollback.Report, NodeCreationRejectionReason.Unknown))
                                            .SelectMany(_ => Observable.Empty<(ImmutableList<MeshNode>, ImmutableList<string>)>());
                                    }

                                    // ——— Phase 7: post-creation handlers per created node,
                                    // sequential, with the singular create's COMPENSATING
                                    // ROLLBACK on a critical failure (best-effort handlers
                                    // log-and-continue inside the runner). ———
                                    return RunBulkPostCreationHandlers(
                                        hub, list, existingPaths.AddRange(taken), capturedBy, logger, PostFail);
                                });
                        });
                    });
            })
            .Finally(() =>
            {
                // A node that already exists, or a batch refused before its write: still unsettled.
                var attemptedPaths = attempted.Select(n => n.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                ledger?.Restore(superseded.Where(w => !attemptedPaths.Contains(w.Path)));
            })
            .Subscribe(
                result =>
                {
                    logger.LogInformation(
                        "[CreateNodes] created {Created} node(s), {Existing} already existed, by {CreatedBy}",
                        result.Item1.Count, result.Item2.Count, capturedBy ?? "system");
                    hub.Post(CreateNodesResponse.Ok(result.Item1, result.Item2),
                        o => o.ResponseFor(request));
                },
                ex =>
                {
                    // Not Unavailable: that says "send the same request again", and a retry would skip
                    // a row that was stored late, whose post-creation steps then never run.
                    void PostUnsettled() => PostFail(
                        StoreReachability.BulkCreationOutcomeUnknown(nodes.Count), NodeCreationRejectionReason.Unknown);

                    void ReportError()
                    {
                        if (written.Count > 0)
                        {
                            logger.LogError(ex,
                                "[CreateNodes] failed AFTER {Written} node(s) were persisted — reporting the partial landing",
                                written.Count);
                            PostFail(
                                LocalizableText.Keyed($"Nodes persisted but a later step failed: {ex.Message}",
                                    "activity.node.bulkCreate.laterStepFailed", ("error", ex.Message)),
                                NodeCreationRejectionReason.Unknown, created: written);
                        }
                        else if (StoreReachability.IsStoreUnreachable(ex))
                        {
                            // 🚨 The singular create's rule, on the sibling verb (#3050/#3051). A
                            // guard that covers one create verb and not the other is a guard on
                            // neither: an installer copying 50-250 nodes hits THIS handler, and a
                            // whole batch answered `Unknown` under "unexpected error" reads as a
                            // refusal it must not retry. See StoreReachability for why this is a
                            // classification and never a retry.
                            //
                            // 🚨 Deliberately BELOW the partial-landing branch. "Nothing was written"
                            // is half of what this answer asserts, and it is FALSE once the batch has
                            // committed a window (Postgres writes each window in its own
                            // transaction). A partially-landed batch keeps its own louder report,
                            // whatever made the rest fail.
                            //
                            // The count is the REQUEST's, never `attempted` — the store can be
                            // unreachable at the phase-1 existence ReadMany, long before anything is
                            // stamped, and "Bulk creation of 0 node(s)" would then be the one number
                            // in the sentence that is wrong.
                            logger.LogError(ex,
                                "[CreateNodes] STORE UNREACHABLE for a batch of {Count}: {ExceptionType}: "
                                + "{ExceptionMessage} — {Durability}. The fault is the data store, "
                                + "not this batch; the caller is answered Unavailable, and the same request "
                                + "can be sent again.",
                                nodes.Count, ex.GetType().Name, ex.Message,
                                !attempted.IsEmpty
                                    ? "the write had STARTED and its answer was lost; each node is settled once when the store "
                                      + "answers again (see the [PendingWrite] SETTLED line)"
                                    : "nothing was written");
                            // 🚨 Which sentence is a claim about the DATA, so pick it on evidence.
                            // `attempted` is set once the batch has been stamped and handed to
                            // the store, so a fault after that point may have landed part of it.
                            // Saying "nothing was written" there would be false.
                            if (attempted.IsEmpty)
                                PostFail(StoreReachability.BulkCreationNotAttempted(nodes.Count),
                                    NodeCreationRejectionReason.Unavailable);
                            else
                                RecordUnansweredBatch(hub, nodes, attempted, superseded, capturedBy,
                                    request.AccessContext, ex, logger,
                                    recorded =>
                                    {
                                        if (recorded)
                                            PostFail(StoreReachability.BulkCreationMayHavePartiallyLanded(nodes.Count),
                                                NodeCreationRejectionReason.Unavailable);
                                        else
                                            PostUnsettled();
                                    });
                        }
                        else if (ex is InvalidOperationException)
                        {
                            logger.LogWarning(ex, "[CreateNodes] batch refused");
                            // Verbatim — the faulting component's own words, as on the singular leg.
                            PostFail(LocalizableText.Verbatim(ex.Message),
                                NodeCreationRejectionReason.ValidationFailed);
                        }
                        else
                        {
                            logger.LogError(ex, "[CreateNodes] unexpected error");
                            PostFail(
                                LocalizableText.Keyed($"Unexpected error: {ex.Message}",
                                    UnexpectedErrorKey, ("error", ex.Message)),
                                NodeCreationRejectionReason.Unknown);
                        }
                    }

                    // The write can partially COMMIT and then throw without emitting (each
                    // node is its own transaction) — `written` is then empty although
                    // nodes exist. The attempted paths were all absent before the write (existence-
                    // filtered), so what is present NOW landed in this batch, unless it carries another
                    // creation stamp: then another create took the path meanwhile, and it is not ours.
                    //
                    // The stamps compare exactly: every date this batch wrote, minted or carried, was cut to
                    // what a store keeps (RequestIdentity.Moment). A row read back with NO date proves
                    // neither, so it is passed on too: the rollback never deletes it, it reports the path
                    // as undetermined and a person looks at it (#10264).
                    //
                    // 🚨 And it is ROLLED BACK, not merely reported (#9910). Not one post-creation
                    // handler has run for these rows, and the obvious next step — retrying the batch —
                    // skips every path that already exists, so their handlers would NEVER run: the
                    // invisible ghost population of #4449, reached through the store instead of
                    // through a handler. Removing them is what makes the same request retryable.
                    //
                    // Best-effort probe: a failing read falls back to the plain report rather than
                    // masking the error. So does a probe that finds nothing: a commit whose answer was
                    // lost can still become visible after this read, so it proves no absence either —
                    // with rows found or without, an unreachable store leaves the batch recorded as
                    // pending, and the recovery settles it (#9926).
                    if (!attempted.IsEmpty && written.Count == 0)
                        persistence.ReadMany(attempted.Select(n => n.Path).ToArray(), options)
                            .Where(n => n.CreatedDate == default
                                || attempted.Any(a => string.Equals(a.Path, n.Path, StringComparison.Ordinal)
                                    && a.CreatedDate == n.CreatedDate))
                            .Select(n => n.Path)
                            .ToList()
                            .Catch<IList<string>, Exception>(probeEx =>
                            {
                                logger.LogWarning(probeEx,
                                    "[CreateNodes] partial-landing probe failed — reporting without it");
                                return Observable.Return((IList<string>)new List<string>());
                            })
                            .SelectMany(found =>
                            {
                                if (found.Count == 0)
                                    return Observable.Return(((LocalizableText Report, bool NothingRemains)?)null);
                                var present = found.ToHashSet(StringComparer.Ordinal);
                                var landed = attempted.Where(n => present.Contains(n.Path)).ToImmutableList();
                                logger.LogError(ex,
                                    "[CreateNodes] the write failed AFTER {Written} of {Count} node(s) were persisted — "
                                    + "rolling them back, because none of their post-creation handlers ran",
                                    landed.Count, attempted.Count);
                                return RollBackPartialLanding(hub, landed, attempted.Count, ex.Message, logger,
                                        answerLost: StoreReachability.IsStoreUnreachable(ex))
                                    .Select(rollback => ((LocalizableText Report, bool NothingRemains)?)rollback);
                            })
                            .Subscribe(
                                rolledBack =>
                                {
                                    if (rolledBack is not { } rollback)
                                    {
                                        ReportError();
                                        return;
                                    }
                                    var unreachable = StoreReachability.IsStoreUnreachable(ex);
                                    // 🚨 Unavailable says "retry the same request", and that is only
                                    // true when no row is left for the retry to skip.
                                    void Report() => PostFail(rollback.Report,
                                        rollback.NothingRemains && unreachable
                                            ? NodeCreationRejectionReason.Unavailable
                                            : NodeCreationRejectionReason.Unknown);
                                    if (unreachable)
                                        RecordUnansweredBatch(hub, nodes, attempted, superseded, capturedBy,
                                            request.AccessContext, ex, logger, recorded =>
                                            {
                                                if (recorded || !rollback.NothingRemains)
                                                    Report();
                                                else
                                                    PostUnsettled();
                                            });
                                    else
                                        Report();
                                },
                                // Every rollback fault is already an Undetermined outcome, so this is
                                // a defect in the report itself — and the caller is still answered.
                                rollbackEx =>
                                {
                                    logger.LogError(rollbackEx,
                                        "[CreateNodes] rolling back a partial landing failed");
                                    ReportError();
                                });
                    else
                        ReportError();
                });

        return request.Processed();
    }

    /// <summary>
    /// Rolls back the rows of a bulk create whose WRITE did not land completely (#9910), and says
    /// what remains. Storage commits a batch in several transactions, so a fault in a later one
    /// leaves the earlier rows durable — and no post-creation handler has run for any of them. A
    /// retry skips existing paths, so those handlers would never run at all.
    ///
    /// <para>Reverse caller order (children before parents) and the per-row lineage check are
    /// <see cref="CompensateFailedCreate"/>'s contract, the same one a failed handler uses: a row
    /// this request did not write is left alone and named.</para>
    /// </summary>
    /// <param name="hub">The handling hub.</param>
    /// <param name="landed">The rows found durable, AS THIS REQUEST STAMPED THEM, in caller order.</param>
    /// <param name="attempted">How many nodes the write phase attempted.</param>
    /// <param name="cause">The original failure's own words.</param>
    /// <param name="logger">The create's logger.</param>
    /// <param name="answerLost">The store was lost while a part was being written, so that part may still
    /// be stored: the report must not say that nothing remains (#9926).</param>
    /// <returns>One report — the cause, then what was removed and what a human has to look at — and
    /// whether nothing remains of the batch.</returns>
    private static IObservable<(LocalizableText Report, bool NothingRemains)> RollBackPartialLanding(
        IMessageHub hub, ImmutableList<MeshNode> landed, int attempted, string cause, ILogger logger,
        bool answerLost = false)
        => landed.Reverse()
            .Select(node => CompensateFailedCreate(hub, node, "create", logger))
            .Concat()
            .ToList()
            .Select(outcomes =>
            {
                var removed = outcomes.Count(o => o.Disposition == RollbackDisposition.Removed);
                var needsAHuman = outcomes
                    .Where(o => o.Disposition is RollbackDisposition.LeftInPlace or RollbackDisposition.Undetermined)
                    .Select(o => o.Message)
                    .ToImmutableList();
                var english = $"The batch failed while it was being written: {cause} "
                    + $"{landed.Count} of its {attempted} node(s) had already been written; {removed} of those were rolled back.";
                // The per-row outcomes are data: a list of variable length no template can carry.
                var details = string.Join(" ", needsAHuman);
                if (needsAHuman.IsEmpty && answerLost)
                    return (LocalizableText.Keyed(
                        english + " The write that was running when the store was lost may still be stored. "
                        + StoreReachability.SettledLater, "activity.node.bulkCreate.rolledBackUnanswered",
                        ("cause", cause), ("landed", landed.Count), ("total", attempted), ("removed", removed)), true);
                return (needsAHuman.IsEmpty
                    ? LocalizableText.Keyed(english + " Nothing from this batch remains.", "activity.node.bulkCreate.rolledBack",
                        ("cause", cause), ("landed", landed.Count), ("total", attempted), ("removed", removed))
                    : LocalizableText.Keyed(english + " " + details, "activity.node.bulkCreate.rolledBackPartly",
                        ("cause", cause), ("landed", landed.Count), ("total", attempted), ("removed", removed),
                        ("details", details)), needsAHuman.IsEmpty);
            });

    /// <summary>
    /// PHASE 7 of the bulk create: the post-creation handlers, per created node, in caller order —
    /// WITH the compensating rollback the singular create has had since #638. Emits the created +
    /// existing pair when every node's handlers completed, and NOTHING (having posted the failure
    /// itself, like every other refusal in this handler) when a critical one did not.
    ///
    /// <para>🚨 <b>A bulk create leaves TWO populations of ghost rows, not one</b> (#4449). Storage
    /// writes ALL rows in phase 6 before any handler runs, and the handlers then run sequentially,
    /// so a <c>FailsCreateOnError</c> fault at index <i>k</i> leaves: node <i>k</i>, whose critical
    /// handler failed — the singular path's case — AND nodes <i>k+1…n</i>, whose handlers NEVER RAN.
    /// The second population is the larger hazard because it is invisible: those rows are
    /// indistinguishable from successfully-created ones by inspection, yet nothing ever granted
    /// their owner, announced their partition, or ran whatever else their type's contract requires.
    /// Both are compensated here; nodes <i>0…k-1</i> completed and are KEPT.</para>
    ///
    /// <para>🚨 <b>In REVERSE order (n … k).</b> Caller order is the bulk create's contract —
    /// parents before children — so the rollback walks it backwards and a child is removed before
    /// its parent.</para>
    ///
    /// <para>🚨 <b>The first fault must STOP the chain, and only a fault does that reliably.</b> The
    /// obvious shape — catch per index into a failure element, then <c>Take(1)</c> — was MEASURED
    /// not to stop it: <c>Observable.Concat(IEnumerable&lt;IObservable&lt;T&gt;&gt;)</c> went on to
    /// subscribe every later node although the downstream had already disposed, so nodes
    /// <i>k+1…n</i> ran their handlers after all. That is not merely wasted work: those handlers
    /// write side effects (a creator grant, an <c>Admin/Partition</c> definition) for rows this
    /// request is about to remove, and the rollback would leave them orphaned. So the per-index
    /// <c>Catch</c> RE-THROWS, tagged with the index — a fault terminates a <c>Concat</c> by
    /// construction — and the single <c>Catch</c> that turns it into a decision sits DOWNSTREAM,
    /// where it can run at most once per batch because there is no later node left to fault.</para>
    ///
    /// <para><b>Why deleting rows is safe here.</b> Two independent facts, both load-bearing:
    /// everything in <paramref name="created"/> is by construction this request's OWN (phase 1
    /// filters out every pre-existing path into <c>existingPaths</c>, which is reported and never
    /// touched); and <see cref="CompensateFailedCreate"/> re-reads each row and compares
    /// <see cref="MeshNode.CreatedDate"/> before deleting, so a path a concurrent writer has
    /// re-created is left alone and SAID SO rather than destroyed. Additional nodes a handler emits
    /// are written only after its <c>Handle</c> succeeded, so a failed critical handler leaves
    /// none — the same reasoning as the singular path.</para>
    /// </summary>
    private static IObservable<(ImmutableList<MeshNode>, ImmutableList<string>)>
        RunBulkPostCreationHandlers(
            IMessageHub hub,
            ImmutableList<MeshNode> created,
            ImmutableList<string> existingPaths,
            string? createdBy,
            ILogger logger,
            Action<LocalizableText, NodeCreationRejectionReason, string?, ImmutableList<MeshNode>?> postFail)
    {
        // The FIRST critical failure with the index it happened at, or null when all completed.
        var firstFailure = created
            // 🚨 Defer FIRST. RunPostCreationHandlersObs does real work on the way to returning its
            // observable — it resolves the handlers and asks each one's Matches — and that runs
            // while the Concat ENUMERATES, which is outside the observable the Catch below is
            // attached to. A handler whose Matches throws would therefore reach the outer error arm
            // UNTAGGED, and the batch would report a partial landing having compensated nothing.
            // Deferring moves the call inside the subscription, so a synchronous throw and a
            // reactive fault take the SAME rollback path.
            .Select((node, index) => Observable
                .Defer(() => RunPostCreationHandlersObs(hub, node, createdBy, logger))
                // TAG AND RE-THROW — never swallow into an element here (see the remarks): the
                // fault is what stops the Concat before the next node's handlers run.
                .Catch<System.Reactive.Unit, Exception>(
                    ex => Observable.Throw<System.Reactive.Unit>(new BulkPostCreationFault(index, ex))))
            .Concat()
            // The runner's Unit values carry nothing: only COMPLETION (every node's handlers are
            // done) and the tagged FAULT are information.
            .IgnoreElements()
            .Select(_ => (BulkPostCreationFault?)null)
            .Catch<BulkPostCreationFault?, Exception>(ex => ex is BulkPostCreationFault tagged
                ? Observable.Return<BulkPostCreationFault?>(tagged)
                // Anything untagged did not come from a handler chain and is not this method's to
                // decide — it belongs to the outer error arm, which probes the store and reports
                // what actually landed. Never swallowed.
                : Observable.Throw<BulkPostCreationFault?>(ex))
            .DefaultIfEmpty(null);

        return firstFailure.SelectMany(failure =>
        {
            if (failure is not { } f)
                return Observable.Return<(ImmutableList<MeshNode>, ImmutableList<string>)>(
                    (created, existingPaths));

            var survivors = created.Take(f.Index).ToImmutableList();
            var ghosts = created.Skip(f.Index).ToImmutableList();
            var failedPath = created[f.Index].Path;

            logger.LogError(f.Cause,
                "[CreateNodes] critical post-creation handler failed at {Path} ({Position} of {Count}) — "
                + "rolling back that node and the {NeverRan} node(s) whose handlers never ran; "
                + "{Kept} node(s) created before it are kept",
                failedPath, f.Index + 1, created.Count, ghosts.Count - 1, survivors.Count);

            // REVERSE: index n down to k, spelled as an index walk so it cannot be read as (or
            // silently become) an in-place reversal of the batch's caller order.
            return Enumerable.Range(0, ghosts.Count)
                .Select(i => CompensateFailedCreate(hub, ghosts[ghosts.Count - 1 - i], "create", logger))
                .Concat()
                .ToList()
                .SelectMany(outcomes =>
                {
                    // 🚨 Each number says ONLY what was established (see RollbackDisposition): rows
                    // this rollback deleted, rows that had nothing left to delete, and the paths a
                    // human has to look at — a row deliberately left in place, or one whose state
                    // could not be determined. Never one count standing for all four.
                    var removed = outcomes.Count(o => o.Disposition == RollbackDisposition.Removed);
                    var nothingToRemove = outcomes.Count(o => o.Disposition == RollbackDisposition.NothingToRemove);
                    var needsAHuman = outcomes
                        .Where(o => o.Disposition is RollbackDisposition.LeftInPlace or RollbackDisposition.Undetermined)
                        .Select(o => o.Message)
                        .ToImmutableList();
                    postFail(
                        // 🚨 Verbatim, and the one refusal on either create leg that stays so by
                        // DESIGN rather than by provenance. This sentence is ASSEMBLED — four
                        // counts, two clauses that appear only sometimes, and a variable-length
                        // tail of per-node rollback outcomes. A catalog template cannot carry a
                        // shape that changes per occurrence; keying it would mint one {detail}
                        // placeholder holding the whole report and translate nothing, which is the
                        // pretence LocalizableText.Verbatim exists to keep visible.
                        LocalizableText.Verbatim(
                        $"Create failed in a post-creation step for '{failedPath}': {f.Cause.Message} "
                        + $"Rolled back {removed} of the {ghosts.Count} node(s) this batch wrote — that node, and the "
                        + $"{ghosts.Count - 1} whose post-creation handlers never ran"
                        + (nothingToRemove > 0 ? $" ({nothingToRemove} had no row left to remove)" : string.Empty)
                        + $"; the {survivors.Count} node(s) created before it completed and were kept."
                        + (needsAHuman.IsEmpty ? string.Empty : " " + string.Join(" ", needsAHuman))),
                        NodeCreationRejectionReason.Unknown,
                        failedPath,
                        survivors);
                    return Observable.Empty<(ImmutableList<MeshNode>, ImmutableList<string>)>();
                });
        });
    }

    /// <summary>
    /// A critical post-creation handler's failure, carrying the INDEX of the batch entry it happened
    /// on. It exists so the fault can do two jobs at once: TERMINATE the sequential handler chain —
    /// which is the only reliable way to keep a later node's handlers from running — and still say
    /// WHICH node failed, so the rollback knows where to cut. Never leaves
    /// <see cref="RunBulkPostCreationHandlers"/>: the caller is answered with
    /// <see cref="Cause"/>'s message, not with this wrapper.
    /// </summary>
    private sealed class BulkPostCreationFault(int index, Exception cause)
        : Exception($"Post-creation handlers failed for batch entry {index}: {cause.Message}", cause)
    {
        /// <summary>The failing node's position in the batch's caller order.</summary>
        public int Index { get; } = index;

        /// <summary>The handler's own failure — the ORIGINAL cause the caller is told about.</summary>
        public Exception Cause { get; } = cause;
    }

    /// <summary>
    /// The <c>Space</c> node type name — referenced by literal so this Mesh.Contract-level
    /// handler needs no dependency on the MeshWeaver.Graph assembly that defines the type.
    /// </summary>
    private const string PartitionRootNodeTypeName = "Space";

    /// <summary>The <c>AccessAssignment</c> node type name — same rationale as <see cref="PartitionRootNodeTypeName"/>.</summary>
    private const string AccessAssignmentNodeTypeName = CreateNodesRequest.AccessAssignmentNodeType;

    /// <summary>
    /// SELF-HEALING PARTITION BOOTSTRAP — the centralized invariant that every mesh partition
    /// has a persisted ROOT node (<c>Namespace==""</c>, <c>Id==partition</c>, NodeType
    /// <c>Space</c>). Without that root a <see cref="GetDataRequest"/> targeting the bare
    /// partition address has no terminal node to resolve to → the router loops → the
    /// partition's data source (<c>ds/&lt;Partition&gt;</c>) faults → catalog UIs break. The
    /// invariant used to be written in three scattered places (the static-repo importer,
    /// onboarding, the Space post-creation handler); here it is centralized on the one create
    /// handler every node create flows through, and made idempotent + re-healing.
    ///
    /// <para>For a CHILD create (non-empty namespace that is NOT itself an <c>_Access</c>
    /// assignment) it (1) re-creates the partition's <c>Space</c> root if it is absent —
    /// provisioning the partition's backing store first — and (2) grants the creator Admin under
    /// <c>{partition}/_Access</c> if absent. Both writes run under
    /// <see cref="AccessService.ImpersonateAsSystem"/> (a brand-new partition is owned by
    /// nobody, so the creator cannot authorize its own root/grant — the canonical
    /// infrastructure-write case).</para>
    ///
    /// <para><b>Gated to stay inside the existing security + partition model — it never
    /// implicitly creates a partition for someone who couldn't create there anyway:</b></para>
    /// <list type="bullet">
    ///   <item><b>Central node-operation hub only</b> (<see cref="IsCentralNodeOperationHub"/> —
    ///     the mesh's dedicated <c>portal/nodeops-{meshId}</c> execution hub, which is what the
    ///     <see cref="NodeOperationTarget"/> fallback resolves to; the mesh hub itself still counts
    ///     for the teardown path). Other create handlers — the static-repo import hub (which
    ///     already provisions its own roots and runs as System), MCP session / portal hubs, and
    ///     per-node hubs — don't redo it.</item>
    ///   <item><b>Host uses the Space partition model.</b> Skips entirely when the <c>Space</c>
    ///     node type is not registered (a host serving raw / doc / embedded partitions has its
    ///     own root mechanism — forcing a <c>Space</c> root there is wrong, and would fail the
    ///     type-existence check).</item>
    ///   <item><b>Authoritative existence.</b> Root + grant are probed by EXACT path through the
    ///     storage adapter AND the static/config node provider (a partition whose root is a
    ///     static node — e.g. the seeded test root — is NOT re-created). EXACT path is mandatory:
    ///     <c>scope:descendants</c> emits <c>LIKE 'P/%'</c> and never matches the
    ///     <c>namespace=""</c> root.</item>
    ///   <item><b>Authorization gate.</b> The heal runs ONLY when the creator actually holds
    ///     <see cref="Permission.Create"/> on the partition (the same predicate RLS uses). An
    ///     unauthorized creator triggers NO heal — the requested child is then denied by the
    ///     validators exactly as before, so the bootstrap can never launder an implicit-space
    ///     creation past <c>PartitionWriteGuardValidator</c>'s "no partition, no write" rule.
    ///     <b>One exception, and it grants the caller nothing</b>: an OWNERLESS partition (a root
    ///     exists, names a real creator, and <c>{partition}/_Access</c> is completely empty) has
    ///     its ORIGINAL creator's grant restored — see
    ///     <see cref="RepairOwnerlessPartitionGrant"/>. Gating that repair on the permission of
    ///     the very user whose grant is missing is what made the #638 residue self-heal for
    ///     platform admins only.</item>
    /// </list>
    ///
    /// <para><b>No recursion:</b> the root create (empty namespace) and the grant create (path
    /// under <c>/_Access/</c>) are exactly the two node shapes skipped at the top, so they never
    /// re-enter the bootstrap. A ROOT-SCOPE grant (<c>_Access/{subject}_Access</c>, scope
    /// <c>""</c>) does not match that <c>/_Access/</c> test — it is stopped instead by the
    /// partition-segment gate below, which is what keeps <c>_Access</c> from being mistaken for a
    /// partition and provisioned as a schema (#714). <b>Idempotent + race-safe:</b> a concurrent
    /// first-writer that loses the create race sees "already exists" and treats it as success. <b>Re-heals:</b>
    /// root + grant presence are re-probed on every child create, so a partition left half-broken
    /// (root-missing, root GHOSTED — a row with no type and no content, grant-missing,
    /// grant-less altogether, or any combination) is repaired on the next child create —
    /// nothing is permanently cached as "bootstrapped".</para>
    /// </summary>
    /// <param name="requestId">
    /// The awaited create delivery's id, or <c>null</c> for callers with no correlation to report
    /// against (the batch create). Used ONLY to record <c>BOOTSTRAP_PERM_*</c> stages on the
    /// <c>RequestFateLedger</c>; <c>NoteRequestStage</c> is a no-op when nothing awaits the id.
    /// </param>
    private static IObservable<System.Reactive.Unit> EnsurePartitionBootstrap(
        IMessageHub hub, MeshNode node, CreateNodeRequest request, ILogger logger, string? requestId = null)
    {
        // Central node-operation hub only — see remarks and IsCentralNodeOperationHub.
        if (!IsCentralNodeOperationHub(hub))
            return Observable.Return(System.Reactive.Unit.Default);

        // Skip the two node shapes the bootstrap itself writes: a partition root (empty
        // namespace) and an _Access assignment. Skipping them is what guarantees the root/grant
        // writes below never re-enter this method (no recursion / no infinite re-entry).
        if (string.IsNullOrEmpty(node.Namespace)
            || node.Path.Contains("/_Access/", StringComparison.Ordinal))
            return Observable.Return(System.Reactive.Unit.Default);

        // Only when the host uses the Space partition model. A host without the Space NodeType
        // (raw doc/embedded servers, minimal test hosts) has its own root mechanism — never force
        // a Space root onto it (that would also fail the type-existence check downstream).
        if (hub.ServiceProvider.FindStaticNode(PartitionRootNodeTypeName) is null)
            return Observable.Return(System.Reactive.Unit.Default);

        var partition = node.Segments.Count > 0 ? node.Segments[0] : null;
        if (string.IsNullOrEmpty(partition))
            return Observable.Return(System.Reactive.Unit.Default);

        // 🚨 The first segment must actually BE a partition (#714). A partition becomes a
        // backing-store SCHEMA derived from its name, so only a name satisfying the ONE shared
        // rule can be bootstrapped — anything else would provision a schema the router refuses
        // to route to, i.e. a ghost by construction.
        //
        // The shape this caught: a ROOT-SCOPE access grant lives at
        // `_Access/{subject}_Access` (namespace `_Access`, scope ""). The skip test above is
        // `Path.Contains("/_Access/")`, whose leading slash matches `{P}/_Access/…` but NOT that
        // root-scope path — so it fell through here, `Segments[0]` read `_Access` as a PARTITION,
        // and the bootstrap created a `Space` root at `_Access` AND provisioned a schema
        // literally named `_access`. The router resolves a `_`-prefixed first segment ONLY via a
        // registered PartitionDefinition with an explicit schema (`_Access` → `system_access`)
        // and never derives one from the name, so nothing could ever read or write `_access`.
        // The rule is general, not an `_Access` special case: no `_`-prefixed satellite container
        // (`_Thread`, `_Activity`, …) and no URL-shaped junk segment is a bootstrappable
        // partition.
        if (!PartitionDefinition.IsValidPartitionSegment(partition))
            return Observable.Return(System.Reactive.Unit.Default);

        // Never bootstrap a system-managed MIRROR partition (User, Auth). These reject ALL
        // interactive writes (PartitionWriteGuardValidator Rule 1), so a create attempt into e.g.
        // `Auth/…` — which this method reaches BEFORE the validators run — would otherwise heal a
        // bogus Space root + creator-Admin grant on `Auth` (the RLS CheckPermission below passes for
        // a global admin), and THEN have the child write rejected by the structural guard, leaving
        // the errant grant (and its "you've been given access to Auth" email) behind. The mirror is
        // middleware-only; there is nothing to bootstrap.
        if (WellKnownPartitions.IsMirror(partition))
            return Observable.Return(System.Reactive.Unit.Default);

        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        var meshService = hub.ServiceProvider.GetService<IMeshService>();
        if (persistence is null || meshService is null)
            return Observable.Return(System.Reactive.Unit.Default);

        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var creator = request.CreatedBy;
        var isRealCreator = !string.IsNullOrEmpty(creator)
            && !string.Equals(creator, WellKnownUsers.System, StringComparison.OrdinalIgnoreCase);
        var grantPath = isRealCreator ? $"{partition}/_Access/{creator}_Access" : null;

        // Authoritative existence probes (persistence + static/config fallback), run together.
        // The ROOT probe keeps its SOURCE: only a DURABLE row may be repaired in place (a
        // static/config root lives in configuration, never in the store — rewriting it into
        // storage would materialise a config entry as data). See RepairGhostRoot.
        var rootObs = ReadRootWithSource(hub, persistence, partition);
        var grantObs = grantPath is null
            ? Observable.Return<MeshNode?>(null)
            : ReadNodeAuthoritative(hub, persistence, grantPath);
        // A GitSynced partition is SYSTEM-OWNED by definition — its content is rewritten from the
        // repo and only system-security writes it. That is the ownership signal the root itself
        // does not carry (HealPartitionRoot writes the root as System, so root.CreatedBy is
        // never the owner), and it is what distinguishes "I am creating my own partition" from
        // "I am a deploy touching somebody else's".
        var syncObs = ReadNodeAuthoritative(hub, persistence, AccessAssignmentGuard.SyncConfigPath(partition));

        return Observable.Zip(rootObs, grantObs, syncObs, (root, grant, sync) => (root, grant, sync))
            .SelectMany(t =>
            {
                // 🚨 EXISTENCE IS NOT ENOUGH — the root must be USABLE (#638). A row that is
                // there but carries neither a NodeType nor Content is a GHOST: the residue of a
                // create that wrote the row and then failed. `root is not null` accepted exactly
                // that residue as "the partition is fine", so the one seam that re-heals
                // partitions skipped the only partitions that actually needed healing — a ghost
                // root can be neither read, nor created ("already exists"), nor routed to.
                //
                // 🚨 …but a root SERVED by a static node provider is configuration, never residue
                // (#9626). The create path refuses every write at a path a static provider claims
                // (FindServedStaticNode → "static/durable claim collision"), so a heal there can
                // never land: it only costs a round trip and a Warning that names the wrong path
                // and the wrong cure. `ApiToken` is the case of record — its static NodeType node
                // carries neither NodeType nor Content, so every token-index write tried to heal it.
                var rootUsable = IsUsableRoot(t.root.Node)
                    || (t.root.Node is not null && !t.root.Durable);
                // For a System / unattributed creator there is no per-creator grant to ensure.
                var grantExists = !isRealCreator || t.grant is not null;
                if (rootUsable && grantExists)
                    return Observable.Return(System.Reactive.Unit.Default);

                // Authorization gate — heal ONLY for a creator who could legitimately create here.
                // System short-circuits to Permission.All; an unauthorized creator gets no heal,
                // so the requested child is denied by the validators exactly as before.
                var effectiveUser = string.IsNullOrEmpty(creator) ? WellKnownUsers.Anonymous : creator;
                // 🚨 TakeDecisionOutsideGate, not a bare Take(1) — #899. The continuation
                // below CREATES the partition root and mints the creator grant, i.e. it
                // writes and publishes to the change feed. Running that inside the
                // permission fold's CombineLatest gate makes every shared gate the
                // (synchronous, by contract) fan-out touches half of a lock-order inversion.
                // See HubPermissionExtensions.TakeDecisionOutsideGate.
                // 🔍 #981 — the stage that splits "the fold is STILL RUNNING" from "the fold
                // TERMINATED". Every capture so far shows the create's chain subscribed and no
                // terminal stage after it, which is ambiguous precisely here: this permission fold
                // is the one place in the create path that can legitimately take SECONDS (a
                // cold-start synced query on a fresh partition), and it is bounded at 15 s — well
                // above the 2 s quiescing budget that DETECTS the pending callback. So a capture
                // that ends at BOOTSTRAP_PERM_AWAIT is a create waiting on a slow-but-healthy
                // authorization probe, and one that reaches a verdict/timeout/empty stage is not.
                // Without this pair the two are indistinguishable in the trail.
                hub.NoteRequestStage(requestId,
                    $"BOOTSTRAP_PERM_AWAIT partition={partition} user={effectiveUser}");
                // 🚨 The tri-state, not a swallow (#2901). The verdict path is byte-identical —
                // the heal runs only on a positive Create grant — but the probe now says WHICH of
                // the two negatives it reached, and CheckPermissionOutcome also materialises the
                // fold that COMPLETES WITHOUT EMITTING, which the `.Timeout` above provably cannot
                // catch (it faults on silence, not on a clean finish) and which the hand-rolled
                // DefaultIfEmpty below exists to backstop.
                return hub.CheckPermissionOutcome(partition, effectiveUser, Permission.Create)
                    .TakeDecisionOutsideGate()
                    .Timeout(TimeSpan.FromSeconds(15))
                    .Catch<PermissionCheckOutcome, Exception>(ex => Observable.Return(
                        PermissionCheckOutcome.Undetermined(
                            $"the bootstrap authorization probe did not complete: {ex.GetType().Name}")))
                    .Select(outcome =>
                    {
                        if (!outcome.IsUndetermined)
                            return outcome.IsGranted;
                        hub.NoteRequestStage(requestId,
                            $"BOOTSTRAP_PERM_UNDETERMINED {outcome.UndeterminedReason}");
                        logger.LogDebug(
                            "[PartitionBootstrap] authorization probe for {User} on '{Partition}' reached "
                            + "no verdict; skipping heal (retryable, not a refusal): {Reason}",
                            effectiveUser, partition, outcome.UndeterminedReason);
                        return false;
                    })
                    // 🚨 An authorization probe that COMPLETES WITHOUT A VERDICT must not vanish.
                    //
                    // `TakeDecisionOutsideGate()` is `Take(1).SelectMany(...)`, and the `.Timeout`
                    // above CANNOT catch this case: Timeout faults on SILENCE, not on a clean
                    // finish. So a fold that completes without emitting would sail past every bound
                    // in this chain, EnsurePartitionBootstrap would emit nothing, and the create's
                    // whole chain would terminate unanswered — the same shape as the
                    // `.Where(n => n is not null)` that used to swallow a declined write.
                    //
                    // Today this is UNREACHABLE through the shipped evaluator, and the reason is
                    // worth writing down because it is also why a STALL is the realistic failure:
                    // the fold rides `SyncedQueryMeshNodes`, whose `allChanges` merges a
                    // `Subject` that is never completed — so that substrate can never complete at
                    // all, only stall (which the Timeout above does catch). But
                    // `EffectivePermissionsDelegate` is a DI extension point: an evaluator that
                    // answers `Observable.Empty<Permission>()` is a legal implementation, and the
                    // framework must not hang because one did. Fail CLOSED with the same verdict
                    // the faulted-fold arm already produces, and say so loudly — a guard that is
                    // inert today costs nothing and removes an entire silent-hang class.
                    .Select(verdict => (bool?)verdict)
                    .DefaultIfEmpty(null)
                    .Select(verdict =>
                    {
                        if (verdict is null)
                        {
                            hub.NoteRequestStage(requestId,
                                $"BOOTSTRAP_PERM_COMPLETED_EMPTY partition={partition} user={effectiveUser}");
                            logger.LogError(
                                "[PartitionBootstrap] the authorization probe for {User} on '{Partition}' COMPLETED "
                                + "WITHOUT A VERDICT — treating it as denied (heal skipped) so the create still "
                                + "answers. An EffectivePermissionsDelegate must emit a decision; find the evaluator "
                                + "that completed empty.",
                                effectiveUser, partition);
                            return false;
                        }
                        hub.NoteRequestStage(requestId,
                            $"BOOTSTRAP_PERM_VERDICT authorized={verdict.Value}");
                        return verdict.Value;
                    })
                    .SelectMany(authorized =>
                    {
                        if (!authorized)
                            // 🚨 #638 — the ONE heal that must NOT sit behind this gate. A
                            // partition whose creator-grant never landed denies EVERYONE,
                            // starting with the very user whose grant is missing, so gating the
                            // repair on that user's permission makes the residue self-heal only
                            // for a platform admin. The repair below is deliberately NOT "grant
                            // the caller what they asked for": it restores the grant of the
                            // partition root's ORIGINAL creator, and only when the partition
                            // carries no grants AT ALL — the framework repairing its own failed
                            // bookkeeping, not an authorization decision.
                            return RepairOwnerlessPartitionGrant(
                                hub, partition, t.root.Node,
                                systemOwned: AccessAssignmentGuard.IsSystemOwned(
                                    t.sync, hub.JsonSerializerOptions),
                                persistence, meshService, accessService, logger);

                        // 🚨 A partition whose REMOVAL is in flight or on record is not healed —
                        // neither its root nor its creator grant (#3451). The grant matters as much
                        // as the root: `{P}/_Access/{creator}_Access` written into a partition that
                        // is going away is the "fresh policy 67 ms later" half of the incident, and
                        // it is what made the resurrected shells undeletable. Checked here, AFTER
                        // the permission fold, so the decision is as close to the writes as it can
                        // be; HealPartitionRoot re-asks at its own point of effect.
                        if (PartitionRemovalOnRecord(hub, partition) is { } removal)
                        {
                            logger.LogWarning(
                                "[PartitionBootstrap] NOT healing partition '{Partition}': {Reason}. "
                                + "Neither a root nor a creator grant is written — a repair must never "
                                + "bring a deleted partition back (#3451).", partition, removal);
                            return Observable.Return(System.Reactive.Unit.Default);
                        }

                        var healRoot = rootUsable
                            ? Observable.Return(System.Reactive.Unit.Default)
                            : HealPartitionRoot(hub, partition, meshService, accessService, logger,
                                // A DURABLE but unusable row is repaired in place; an absent root
                                // (or a static/config one) takes the ordinary create path.
                                ghost: t.root.Durable ? t.root.Node : null);
                        // 🚨 A deploy is not an ownership claim. Running `git_hub_sync update` on
                        // `Skill` — a partition that had existed for weeks — wrote one activity
                        // node into it and walked away with Admin, reproducibly, on every sync.
                        // The self-heal still does its job for a user's own partition, which is
                        // what it exists for; it just no longer fires on a SYSTEM-OWNED one, where
                        // the caller is a deployer and never the owner.
                        // ONE definition (AccessAssignmentGuard.IsSystemOwned): a BIJECTIVE
                        // sync is not system-owned — there the mesh nodes are the working
                        // copy, so its creator keeps the ordinary ownership of the space.
                        var systemOwned = AccessAssignmentGuard.IsSystemOwned(
                            t.sync, hub.JsonSerializerOptions);
                        var mintGrant = isRealCreator && !grantExists && !systemOwned;
                        if (isRealCreator && !grantExists && systemOwned)
                            logger.LogInformation(
                                "[PartitionBootstrap] '{Creator}' gets NO grant on GitSynced partition "
                                + "'{Partition}' — it is system-owned; writing into it is a deploy, "
                                + "not an ownership claim", creator, partition);
                        return healRoot.SelectMany(_ => mintGrant
                            ? CreateCreatorGrant(partition, creator!, meshService, accessService, logger)
                            : Observable.Return(System.Reactive.Unit.Default));
                    });
            });
    }

    /// <summary>
    /// Reads a single node by EXACT path authoritatively: the storage adapter first, then the
    /// static/config node provider. The storage adapter already answers null for an absent PG
    /// schema. A real read fault must propagate: treating it as absence makes bootstrap attempt
    /// to create an existing root or grant, then misreport that nested create as the child's
    /// refusal (#6055/#6056).
    ///
    /// <para>🚨 A DEFINITION-ONLY static entry is NOT a node at this path and must never answer an
    /// existence probe — the same rule <c>HandleCreateNodeRequest</c> and the batch create already
    /// apply. A NodeType whose discriminator equals its catalog's partition name registers its
    /// type definition at the bare partition path (<c>@Agent</c>, <c>@Skill</c>, <c>@Harness</c>);
    /// <see cref="MeshNode.IsDefinitionOnly"/> is what declares that entry a DEFINITION rather than
    /// a served node, and it is the platform's only name-keyed home for the non-serialisable
    /// <c>HubConfiguration</c> delegate. Letting it answer here made
    /// <c>EnsurePartitionBootstrap</c> believe the partition root already existed, so
    /// <c>HealPartitionRoot</c> never ran: no durable root was written, while every other seam
    /// correctly saw nothing. That is exactly the ghost partition
    /// root of #902 — present to the existence check, absent to reads, un-creatable ("already
    /// exists"), with no version history — and it is why the platform's agent catalog could not be
    /// repaired by any route. See Doc/Architecture/NodeTypeCatalogs.md.</para>
    /// </summary>
    private static IObservable<MeshNode?> ReadNodeAuthoritative(
        IMessageHub hub, IStorageAdapter persistence, string path)
        => persistence.Read(path, hub.JsonSerializerOptions)
            .Take(1)
            .DefaultIfEmpty(null)
            .Select(n => n ?? StaticNodeAt(hub, path));

    /// <summary>
    /// The static/config node genuinely SERVED at <paramref name="path"/>, or <c>null</c> — a
    /// definition-only entry is a type definition, not a node, and never counts as one.
    /// </summary>
    private static MeshNode? StaticNodeAt(IMessageHub hub, string path) =>
        hub.ServiceProvider.FindStaticNode(path) is { IsDefinitionOnly: false } served ? served : null;

    /// <summary>
    /// <see cref="ReadNodeAuthoritative"/> for a partition ROOT, keeping WHERE the node came
    /// from: <c>Durable</c> is true only for a row that really sits in the store. The bootstrap
    /// needs that distinction because it may REPAIR an unusable root in place, and only a durable
    /// row may be rewritten — a static/config root is configuration, and writing it into storage
    /// would turn a config entry into data.
    /// </summary>
    private static IObservable<(MeshNode? Node, bool Durable)> ReadRootWithSource(
        IMessageHub hub, IStorageAdapter persistence, string path)
        => persistence.Read(path, hub.JsonSerializerOptions)
            .Take(1)
            .DefaultIfEmpty(null)
            .Select(n => n is not null ? (n, true) : (StaticNodeAt(hub, path), false));

    /// <summary>
    /// Is this partition root node USABLE, i.e. a real root rather than the GHOST residue of a
    /// half-completed create (#638/#902)?
    ///
    /// <para>A root that carries NEITHER a <see cref="MeshNode.NodeType"/> NOR
    /// <see cref="MeshNode.Content"/> is nothing anyone can use: no type means no per-node hub
    /// configuration and no content type, so the bare partition address has no terminal node to
    /// resolve to. It is what a create leaves behind when the row lands and everything after it
    /// fails. Either one present is enough — the bootstrap's OWN roots are typed
    /// (<c>Space</c>) with no content, while an imported/typed root may carry content instead —
    /// so this test repairs the residue without ever touching a legitimately-minimal root.</para>
    /// </summary>
    private static bool IsUsableRoot(MeshNode? root) =>
        root is not null
        && (!string.IsNullOrWhiteSpace(root.NodeType) || root.Content is not null);

    /// <summary>
    /// Writes the partition's missing <c>Space</c> root under System. Idempotent — a
    /// concurrent-create "already exists" is success.
    ///
    /// <para>When <paramref name="ghost"/> is supplied — a DURABLE row that exists but is not a
    /// usable root — the root is repaired IN PLACE instead (see <see cref="RepairGhostRoot"/>).
    /// Going through <c>CreateNode</c> there could never work: the row makes the create answer
    /// "already exists", which this method treats as success, so the ghost survived every
    /// bootstrap that ran over it.</para>
    ///
    /// <para>🚨 <b>A REPAIR MUST NOT BE ABLE TO CREATE A PARTITION (#3451).</b> This method used
    /// to open with <c>EnsurePartitionProvisioned</c> on every provider — the API whose own
    /// contract calls it "the ONLY trigger for partition creation" — and #3436 tried to make that
    /// safe by probing first and skipping the heal when every provider reported the backing store
    /// gone. A probe is not an exclusion: it is read at one instant and acted on at another, and
    /// the delete drops the store at step 5 (AFTER the drain), so a probe taken while the delete
    /// was draining answered a truthful <c>true</c> and authorised a <c>CREATE SCHEMA</c> that ran
    /// after the <c>DROP</c>. Neither the <see cref="RecentlyDeletedRegistry"/> subtree scope nor
    /// <c>SubtreeDeletionGuardStorageAdapter</c> could see it: both guard <see cref="IStorageAdapter"/>
    /// WRITES, and provisioning is a DDL side-channel that never crosses a storage adapter.</para>
    ///
    /// <para>So the call is gone. In every state where a heal is legitimate the provisioning was a
    /// NO-OP by construction — a ghost row means the store it was read from exists, and an absent
    /// root over a live store is exactly a store that is already provisioned — so removing it costs
    /// nothing and removes the capability that made resurrection reachable. What is left is a plain
    /// row write into whatever store already routes the partition: refused by the subtree guard
    /// while the delete is in flight, and failing loudly (Postgres <c>42P01</c>) afterwards instead
    /// of silently minting a shell over a schema it re-created itself.</para>
    ///
    /// <para>🚨 <b>REPAIR, never RESURRECTION (#3436).</b> With NO root at all, this method is
    /// additionally refused whenever the partition's removal is in flight or on record
    /// (<see cref="PartitionRemovalOnRecord"/>) or every provider definitively answers that the
    /// store is GONE. That is what four deleted partitions came back through on the systemorph
    /// staff portal — bare, differently typed <c>Space</c> shells with a fresh <c>_Policy</c> 67 ms
    /// later, whose policy granted Delete to nobody who could have deleted the original, so the
    /// shell was then undeletable through the ordinary API. A ghost repair is exempt from the
    /// store probe by construction: a durable row means the store it was read from exists.</para>
    /// </summary>
    private static IObservable<System.Reactive.Unit> HealPartitionRoot(
        IMessageHub hub, string partition, IMeshService meshService,
        AccessService? accessService, ILogger logger, MeshNode? ghost = null)
    {
        if (ghost is not null)
            return RepairGhostRoot(hub, partition, ghost, accessService, logger);

        var providers = hub.ServiceProvider.GetServices<IPartitionStorageProvider>().ToArray();
        var root = new MeshNode(partition)
        {
            NodeType = PartitionRootNodeTypeName,
            State = MeshNodeState.Active,
            Name = partition,
        };

        // 🚨 Evaluated at the POINT OF EFFECT (Observable.Defer + a probe subscribed here), not
        // earlier in the chain: the whole defect class is a decision taken at one instant and acted
        // on at another. The removal record is read first because it is synchronous, free, and
        // always decides — the store probe can only ever REINFORCE it.
        return Observable
            .Defer(() => Observable.Return(PartitionRemovalOnRecord(hub, partition)))
            .SelectMany(removal => removal is not null
                ? Observable.Return<string?>(removal)
                : PartitionStoreConfirmedAbsent(providers, partition, logger)
                    .Select(absent => absent
                        ? "every storage provider reports its backing store is gone"
                        : null))
            .SelectMany(refusal => refusal is not null
                ? Observable.Return(System.Reactive.Unit.Default)
                    .Do(_ => logger.LogWarning(
                        "[PartitionBootstrap] NOT creating a Space root for '{Partition}': {Reason}, "
                        + "so the partition was deleted. Healing a root here would resurrect it as an "
                        + "empty shell (#3436/#3451); the child write that triggered this is refused "
                        + "by the partition write guard instead.", partition, refusal))
                : AsSystem(accessService, () => meshService.CreateNode(root).Take(1))
                    .Select(_ => System.Reactive.Unit.Default)
                    .Catch<System.Reactive.Unit, Exception>(ex => IsAlreadyExists(ex)
                        ? Observable.Return(System.Reactive.Unit.Default)
                        : Observable.Throw<System.Reactive.Unit>(ex))
                    .Do(_ => logger.LogInformation(
                        "[PartitionBootstrap] created missing Space root for partition '{Partition}'", partition)));
    }

    /// <summary>
    /// Is this partition's REMOVAL in flight, or on record? The exclusion that
    /// <c>SubtreeDeletionGuardStorageAdapter</c> enforces for node-row writes, asked here for the
    /// one decision that is not a node-row write: whether the self-healing bootstrap may bring a
    /// partition back (#3451). Returns the reason, or <c>null</c> when nothing about this partition
    /// has been deleted.
    ///
    /// <para><b>Two records, two lifetimes, and both already exist</b> — this adds no new state and
    /// no new timer:</para>
    /// <list type="bullet">
    ///   <item><see cref="RecentlyDeletedRegistry.IsUnderActiveDeletion"/> — the hard invariant with
    ///     an exact lifetime: opened before the deletion plan is enumerated and released when the
    ///     operation completes, which is AFTER the partition drop (step 5 runs inside the scope).</item>
    ///   <item><see cref="RecentlyDeletedRegistry.IsRecentlyDeleted"/> — the "delete wins" tombstone,
    ///     marked SYNCHRONOUSLY at the delete source for every path including the root, and cleared
    ///     by a real re-create (<see cref="RecentlyDeletedRegistry.Supersede"/>, run by the storage
    ///     write seam). This is the half that <b>outlives the drop</b>, which is what #3436 asked
    ///     for: a probe-based decision taken before the drop is still refused when it lands after
    ///     it, because the tombstone was already on record when the probe ran.</item>
    /// </list>
    ///
    /// <para>🚨 <b>It always decides.</b> The registry is registered unconditionally by
    /// <c>MeshBuilder</c> at the mesh ROOT (deliberately — the delete handler and the persistence
    /// container must share one instance), so this resolves with <c>GetRequiredService</c> and has
    /// no arming condition. A guard that goes silent when its input is missing is the shape that
    /// let #3436's first draft boot clean on a host whose providers were all read-only.</para>
    ///
    /// <para>A legitimate delete-then-recreate is unaffected: creating the partition again goes
    /// through <c>OwnsPartitionProvisioningValidator</c> / the installer, whose root write crosses
    /// the storage seam and supersedes the tombstone — after which this answers <c>null</c> and the
    /// bootstrap heals that partition's children exactly as before.</para>
    /// </summary>
    private static string? PartitionRemovalOnRecord(IMessageHub hub, string partition)
    {
        var registry = hub.ServiceProvider.GetRequiredService<RecentlyDeletedRegistry>();
        if (registry.IsUnderActiveDeletion(partition, out var deletionRoot))
            return $"its deletion is in flight (subtree '{deletionRoot}')";
        return registry.IsRecentlyDeleted(partition)
            ? "it was just deleted and nothing has re-created it since"
            : null;
    }

    /// <summary>
    /// Is the partition's backing store confirmed GONE across every provider? The same global-OR
    /// fold <c>PartitionWriteGuardValidator</c> applies, and for the same reason: a provider only
    /// knows its OWN store, so a single <c>false</c> means "not mine", never "nowhere".
    /// <list type="bullet">
    ///   <item>any <c>true</c> → the store exists somewhere → NOT absent;</item>
    ///   <item>every provider <c>false</c> → confirmed absent in every store;</item>
    ///   <item>anything else (a <c>null</c>, a probe fault, no providers) → indeterminate → NOT
    ///     absent. Fail OPEN, so a probe hiccup can never block a legitimate root heal.</item>
    /// </list>
    /// </summary>
    private static IObservable<bool> PartitionStoreConfirmedAbsent(
        IReadOnlyList<IPartitionStorageProvider> providers, string partition, ILogger logger)
    {
        if (providers.Count == 0)
            return Observable.Return(false);

        var probes = providers
            .Select(p => p.PartitionExists(partition)
                .Take(1)
                .Timeout(TimeSpan.FromSeconds(5))
                .Catch<bool?, Exception>(ex =>
                {
                    logger.LogDebug(ex,
                        "[PartitionBootstrap] existence probe failed for '{Partition}' via {Provider}; "
                        + "treating as indeterminate", partition, p.Name);
                    return Observable.Return<bool?>(null);
                })
                // 🚨 A probe that COMPLETES WITHOUT EMITTING is not caught by the Timeout above —
                // Timeout faults on silence, not on a clean finish (#2901). Without this the
                // CombineLatest below would never emit and the whole create would hang unanswered;
                // "no answer" is indeterminate, which is what null means.
                .DefaultIfEmpty(null))
            .ToList();

        return Observable.CombineLatest(probes)
            .Take(1)
            .Select(results => results.Count > 0 && results.All(r => r == false))
            // Same rule one level up, and the same verdict: nothing observed ⇒ NOT confirmed absent
            // ⇒ the heal is allowed. Fail OPEN, exactly as an indeterminate probe does.
            .DefaultIfEmpty(false);
    }

    /// <summary>
    /// Repairs a GHOST partition root — a durable row with no type and no content — IN PLACE, so
    /// the partition becomes routable again without losing the node's lineage (#638/#902).
    ///
    /// <para>The write is stamped at <see cref="MeshNode.NextVersion(long)"/> of the row we just
    /// read, i.e. forward BY CONSTRUCTION: <c>MonotonicWriteGuardStorageAdapter</c> refuses any
    /// write landing below the stored version, and a ghost never sits at 0 (it is the residue of
    /// a node that WAS written), so a repair minted from a blank snapshot is silently discarded —
    /// the same flooring #909 added to the create-or-update path. Id/Namespace/CreatedDate ride
    /// along from the ghost, so this is the SAME node repaired, not a new one shadowing it.</para>
    ///
    /// <para>Runs as System (a partition whose root is broken grants nobody anything) and writes
    /// through the storage adapter + change feed rather than the node's own hub: activating a hub
    /// on a content-less root is precisely what used to hang, and the change-feed publish is what
    /// invalidates the resolution caches that still hold the ghost as unroutable. Errors are NOT
    /// swallowed — they propagate and fail the create that triggered the heal, with the real cause.</para>
    ///
    /// <para>The write is conditional on the row that was read (#9133): an edit made at the same moment mints
    /// the same next version, and an ordinary write would replace it. When the row moved it is read again: a
    /// root that is usable by now is left alone, one that still is not is repaired on top of the edit, and one
    /// that is gone is not written.</para>
    /// </summary>
    private static IObservable<System.Reactive.Unit> RepairGhostRoot(
        IMessageHub hub, string partition, MeshNode ghost, AccessService? accessService, ILogger logger, int attempt = 1)
    {
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (persistence is null)
            return Observable.Return(System.Reactive.Unit.Default);
        var changeFeed = hub.ServiceProvider.GetService<IMeshChangeFeed>();

        var repaired = ghost with
        {
            NodeType = PartitionRootNodeTypeName,
            State = MeshNodeState.Active,
            Name = string.IsNullOrWhiteSpace(ghost.Name) ? partition : ghost.Name,
            Version = MeshNode.NextVersion(ghost.Version),
            LastModified = DateTimeOffset.UtcNow,
            LastModifiedBy = WellKnownUsers.System,
        };

        void Repaired() => logger.LogWarning(
            "[PartitionBootstrap] repaired GHOST root of partition '{Partition}' in place (v{From} → v{To}): the row "
            + "existed but carried no type and no content — the residue of a half-completed create (#638)",
            partition, ghost.Version, repaired.Version);

        // To the store, version 0 as a condition means "no row", which is not what was read.
        if (ghost.Version == 0)
            return AsSystem(accessService,
                    () => persistence.WriteAndPublishUpdated(repaired, hub.JsonSerializerOptions, changeFeed).Take(1))
                .Select(_ => System.Reactive.Unit.Default)
                .Do(_ => Repaired());

        return AsSystem(accessService,
                () => persistence.WriteIfVersion(repaired, ghost.Version, hub.JsonSerializerOptions).Take(1))
            .SelectMany(applied =>
            {
                if (applied is not false)
                {
                    if (applied is true)
                        changeFeed?.Publish(MeshChangeEvent.Updated(repaired));
                    Repaired();
                    return Observable.Return(System.Reactive.Unit.Default);
                }
                return AsSystem(accessService, () => persistence.Read(partition, hub.JsonSerializerOptions).Take(1).DefaultIfEmpty())
                    .SelectMany(row =>
                        row is null
                            ? Observable.Throw<System.Reactive.Unit>(new InvalidOperationException(
                                $"The root of partition '{partition}' was removed while it was being repaired; it is not written again."))
                        : IsUsableRoot(row) ? Observable.Return(System.Reactive.Unit.Default)
                        : attempt >= MaxRootRepairs
                            ? Observable.Throw<System.Reactive.Unit>(new InvalidOperationException(
                                $"The root of partition '{partition}' could not be repaired: it changed during each of {MaxRootRepairs} attempts."))
                        : RepairGhostRoot(hub, partition, row, accessService, logger, attempt + 1));
            });
    }

    /// <summary>How often a root repair starts over because the row changed meanwhile.</summary>
    private const int MaxRootRepairs = 5;

    /// <summary>
    /// Restores the grant of a partition root's ORIGINAL creator when the partition carries NO
    /// access grants at all (#638) — the framework repairing its own failed bookkeeping.
    ///
    /// <para><b>Why it must run for an UNAUTHORIZED caller.</b> A partition with zero grants
    /// denies everyone, and the first person it denies is the user whose grant went missing. The
    /// bootstrap's ordinary heal sits behind <c>CheckPermission(partition, creator, Create)</c>,
    /// which that user can never pass — so the residue self-healed only for a platform admin who
    /// happened to write into it.</para>
    ///
    /// <para><b>Why it is not a privilege escalation.</b> It never grants the CALLER anything.
    /// The subject is taken from the ROOT's <see cref="MeshNode.CreatedBy"/> — the identity that
    /// created the partition and should have been granted Admin by the create that failed — and
    /// only when:
    /// <list type="bullet">
    ///   <item>a root exists and names a real (non-System, non-anonymous) creator — a
    ///     System-created root has no owner to restore, and inventing one is not repair;</item>
    ///   <item>the partition is not SYSTEM-OWNED (GitSynced) — those are owned by the deploy;</item>
    ///   <item>and <c>{partition}/_Access</c> is EMPTY — in the store AND in configuration (a
    ///     statically-seeded grant is a grant). One remaining grant means the partition's
    ///     ownership is intact and a missing individual grant is a deliberate access decision, not
    ///     a broken create. (An indeterminate probe counts as "has grants": no repair.)</item>
    /// </list>
    /// The write itself is idempotent — a lost race sees "already exists" and is success.</para>
    /// </summary>
    private static IObservable<System.Reactive.Unit> RepairOwnerlessPartitionGrant(
        IMessageHub hub, string partition, MeshNode? root, bool systemOwned, IStorageAdapter persistence,
        IMeshService meshService, AccessService? accessService, ILogger logger)
    {
        if (root is null || systemOwned)
            return Observable.Return(System.Reactive.Unit.Default);

        var owner = root.CreatedBy;
        if (string.IsNullOrEmpty(owner)
            || string.Equals(owner, WellKnownUsers.System, StringComparison.OrdinalIgnoreCase)
            || string.Equals(owner, WellKnownUsers.Anonymous, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(System.Reactive.Unit.Default);

        // A CONFIGURED grant is a grant: static nodes never reach the store, so the durable probe
        // below would read a perfectly-owned partition as ownerless.
        if (hub.ServiceProvider.EnumerateStaticNodes()
            .Any(n => n.Path.StartsWith($"{partition}/_Access/", StringComparison.OrdinalIgnoreCase)))
            return Observable.Return(System.Reactive.Unit.Default);

        return persistence.ListChildPaths($"{partition}/_Access")
            .Take(1)
            .Select(children => children.NodePaths?.Any() == true)
            // Indeterminate (an unreadable / not-yet-provisioned store) is NOT "no grants":
            // fail closed and repair nothing.
            .Catch<bool, Exception>(ex =>
            {
                logger.LogDebug(ex,
                    "[PartitionBootstrap] could not list '{Partition}/_Access'; skipping the ownerless-partition repair",
                    partition);
                return Observable.Return(true);
            })
            .SelectMany(hasGrants => hasGrants
                ? Observable.Return(System.Reactive.Unit.Default)
                : Observable.Defer(() =>
                {
                    logger.LogWarning(
                        "[PartitionBootstrap] partition '{Partition}' carries NO access grants at all — restoring the "
                        + "grant of its ORIGINAL creator '{Owner}' (root.CreatedBy). This repairs a create whose "
                        + "creator-Admin grant never landed (#638); the caller is granted nothing.",
                        partition, owner);
                    return CreateCreatorGrant(partition, owner!, meshService, accessService, logger);
                }));
    }

    /// <summary>
    /// Writes the creator's Admin <c>AccessAssignment</c> under <c>{partition}/_Access</c> as
    /// System, mirroring exactly the shape onboarding / <c>SpacePostCreationHandler</c> write
    /// (id <c>{creator}_Access</c>, the <c>Admin</c> role, <c>MainNode = partition</c>).
    /// Idempotent — a concurrent-create "already exists" is success.
    /// </summary>
    private static IObservable<System.Reactive.Unit> CreateCreatorGrant(
        string partition, string creator, IMeshService meshService,
        AccessService? accessService, ILogger logger)
    {
        var grant = new MeshNode($"{creator}_Access", $"{partition}/_Access")
        {
            NodeType = AccessAssignmentNodeTypeName,
            Name = $"{creator} Access",
            MainNode = partition,
            State = MeshNodeState.Active,
            Content = new AccessAssignment
            {
                AccessObject = creator,
                DisplayName = creator,
                Roles = [new RoleAssignment { Role = Role.Admin.Id, Denied = false }]
            }
        };

        return AsSystem(accessService, () => meshService.CreateNode(grant).Take(1))
            .Select(_ => System.Reactive.Unit.Default)
            .Catch<System.Reactive.Unit, Exception>(ex => IsAlreadyExists(ex)
                ? Observable.Return(System.Reactive.Unit.Default)
                : Observable.Throw<System.Reactive.Unit>(ex))
            .Do(_ => logger.LogInformation(
                "[PartitionBootstrap] granted {Role} to creator '{Creator}' on partition '{Partition}'",
                Role.Admin.Id, creator, partition));
    }

    /// <summary>
    /// Establishes the well-known System identity on the write's OWN subscribe thread so the cold
    /// <see cref="IMeshService.CreateNode"/> captures System into its <c>CreatedBy</c> at its
    /// <c>Defer</c> (a brand-new partition root/grant is owned by nobody — the canonical
    /// infrastructure-write). Mirrors <c>StaticRepoImporter.AsSystem</c>.
    /// </summary>
    private static IObservable<T> AsSystem<T>(AccessService? access, Func<IObservable<T>> write)
        => access.RunAsSystem(write);

    /// <summary>
    /// True if the exception (or any inner) reports an "already exists" outcome — the idempotent-create
    /// success signal when a concurrent first-writer won the race.
    /// </summary>
    private static bool IsAlreadyExists(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e.Message?.Contains("already exists", StringComparison.OrdinalIgnoreCase) == true)
                return true;
        return false;
    }

    /// <summary>
    /// <see cref="Exception.Data"/> key naming the delete STAGE a <see cref="TimeoutException"/>
    /// came out of. Issue #1198: the delete pipeline bounds SIX independent stages with the same
    /// budget, and a bare <c>.Timeout(t)</c> throws <c>"The operation has timed out."</c> with no
    /// context — so every one of them logged as the same indistinguishable
    /// <c>[DeleteNode] timeout</c> and the next occurrence was unreadable.
    ///
    /// <para>Six SIBLING stages sharing one budget is correct — only one of them runs at a time, so
    /// they never race each other, and the stage name is what tells them apart. What was NOT
    /// correct, and is the other half of #1198, is a NESTED bound sharing that same value: those do
    /// overlap, and the outer one always starts its clock first, so the inner one could never fire.
    /// Nested levels now take a contracted rung — see <see cref="MeshOperationOptions"/>.</para>
    /// </summary>
    private const string DeleteStageDataKey = "DeleteStage";

    /// <summary>
    /// <see cref="Exception.Data"/> key carrying the descendant paths that never answered the
    /// pre-flight <see cref="ValidateDeleteRequest"/> fan-out. That fan-out waits for EVERY
    /// descendant under ONE budget, so a single unresponsive per-node hub times out the whole
    /// delete — and until now it did so anonymously.
    /// </summary>
    private const string DeleteUnansweredDataKey = "DeleteUnansweredPaths";

    /// <summary><see cref="Exception.Data"/> key carrying the paths already removed from storage
    /// when the operation failed — the ONE key <see cref="HierarchicalPathDeletion"/> also writes,
    /// so it is that class's constant rather than a second spelling (#7348).</summary>
    private const string DeletedPathsDataKey = HierarchicalPathDeletion.DeletedPathsDataKey;

    /// <summary>
    /// <see cref="Exception.Data"/> key carrying the <see cref="NodeDeletionRejectionReason"/> a
    /// cascade LEAF answered with, when its own delete failed (issue #6351). The cascade wraps the
    /// leaf's refusal in an <see cref="InvalidOperationException"/> to name the path, and without
    /// this the root read that wrapper's TYPE as the reason: a leaf that answered
    /// <see cref="NodeDeletionRejectionReason.Unavailable"/> (its commit stage ran out of time) was
    /// reported upward as <see cref="NodeDeletionRejectionReason.ValidationFailed"/> with an
    /// "Unexpected error:" prefix, which <c>MeshService.DeleteNode</c> then surfaces as an
    /// <see cref="UnauthorizedAccessException"/> — an availability failure presented to the caller
    /// as a permission denial.
    /// </summary>
    private const string CascadeLeafRejectionDataKey = "CascadeLeafRejection";

    /// <summary>
    /// A stage-naming <c>Timeout</c>. The factory runs ONLY when the timeout fires, so it can
    /// report state accumulated up to that moment (which descendants went silent, which paths were
    /// already deleted) — the whole point being that the single error log can say WHERE the delete
    /// ran out of time instead of only THAT it did (issue #1198).
    /// </summary>
    private static IObservable<T> TimeoutAtStage<T>(
        this IObservable<T> source, TimeSpan timeout, Func<TimeoutException> onTimeout)
        => source.Timeout(timeout, Observable.Defer(() => Observable.Throw<T>(onTimeout())));

    /// <summary>Builds the stage-tagged <see cref="TimeoutException"/> the delete pipeline throws.</summary>
    private static TimeoutException DeleteStageTimeout(string stage, string detail)
    {
        var ex = new TimeoutException($"[DeleteNode:{stage}] {detail}");
        ex.Data[DeleteStageDataKey] = stage;
        return ex;
    }

    /// <summary>
    /// The <see cref="DeleteNodeRequest.ExpectedVersion"/> precondition, decided by the OWNING
    /// node hub inside its own commit turn (#6621, #6673). Emits once when the delete may proceed
    /// (no precondition, or the owner's LIVE version matches). Otherwise it calls
    /// <paramref name="onChanged"/> with the owner's version, <paramref name="onAbsent"/> when the
    /// node is already gone, or <paramref name="onUnestablished"/> when no verdict could be reached,
    /// and completes EMPTY, so the caller's pipeline posts that one verdict and stops.
    ///
    /// <para>🚨 <b>Why the owner, and why its turn.</b> An own write (<c>UpdateOwn</c>) is
    /// acknowledged from the owner's in-memory commit, one persistence-sampler interval before it is
    /// stored. Compared against the DURABLE row, a delete expecting V matched while the owner had
    /// already acknowledged V+1, and then removed that acknowledged change (#6673). The owner's live
    /// version includes every write it has acknowledged. The comparison runs on the turn every own
    /// write and every cross-hub patch commits on, and on a match the OWNER seals the path in that
    /// same turn, in its own process (<see cref="RecentlyDeletedRegistry.TakeOwnerDeleteSeal"/>,
    /// #6856), so each own write is either committed before the comparison (and seen by it) or
    /// deferred until this delete's commit or abort (and never acknowledged before it). A cross-hub
    /// patch is acknowledged only after its durable flush, which the owner's row guard refuses. Check
    /// and seal are therefore one step, whichever process runs the delete. The seal is released by the
    /// commit/abort message <see cref="ReleaseOwnerSeal"/> sends, or by the owner's teardown.</para>
    /// </summary>
    private static IObservable<System.Reactive.Unit> ExpectedVersionHoldsOnTheOwner(
        IMessageHub issuingHub,
        IStorageAdapter persistence,
        System.Text.Json.JsonSerializerOptions options,
        string path,
        long? expectedVersion,
        DeleteSealLease? sealLease,
        AccessContext? callerAccessContext,
        TimeSpan budget,
        ILogger logger,
        Action<long> onChanged,
        Action onAbsent,
        Action<string> onUnestablished)
    {
        if (expectedVersion is not { } expected)
            return Observable.Return(System.Reactive.Unit.Default);

        var ask = new ValidateDeleteRequest(path) { ExpectedVersion = expected, SealId = sealLease?.SealId };
        IObservable<IMessageDelivery<ValidateDeleteResponse>> Ask() => Observable
            .Defer(() =>
            {
                sealLease?.MarkAsked();
                return issuingHub.Observe(ask, o => ReaskedDeleteLegOptions(o, path, callerAccessContext));
            })
            .Take(1);

        return OwnerVersionVerdict(
                () => RideOutRecyclingLeaf(Ask, path, DeleteStage.CheckExpectedVersion, logger)
                    .Select(d => d.Message)
                    // The owner's own answer, before it is read as a verdict: whether it names a
                    // seal it took decides where this delete's commit/abort message goes (#6856).
                    .Do(answer => sealLease?.Answered(answer)),
                () => persistence.Read(path, options),
                path, expected)
            .TimeoutAtStage(budget, () => DeleteStageTimeout(
                DeleteStage.CheckExpectedVersion,
                $"the owning hub of '{path}' did not answer its expected-version check within "
                + $"{budget.TotalSeconds:0}s"))
            .SelectMany(verdict =>
            {
                if (verdict.IsValid)
                    return Observable.Return(System.Reactive.Unit.Default);
                switch (verdict.Reason)
                {
                    case NodeDeletionRejectionReason.NodeNotFound:
                        logger.LogInformation(
                            "[DeleteNode] already-absent path={Path} — gone before its expected-version check",
                            path);
                        onAbsent();
                        break;
                    case NodeDeletionRejectionReason.Conflict when verdict.ActualVersion is { } actual:
                        logger.LogInformation(
                            "[DeleteNode] version-conflict path={Path} expected={Expected} actual={Actual} "
                            + "(the owner's live version) — nothing deleted",
                            path, expected, actual);
                        onChanged(actual);
                        break;
                    default:
                        logger.LogWarning(
                            "[DeleteNode] expected-version-unestablished path={Path} reason={Reason}: {Error}",
                            path, verdict.Reason, verdict.Errors.FirstOrDefault());
                        onUnestablished(verdict.Errors.FirstOrDefault() ?? "no verdict");
                        break;
                }
                return Observable.Empty<System.Reactive.Unit>();
            });
    }

    /// <summary>
    /// What a version-guarded delete knows about the OWNER's seal it asked for (#6856): its id,
    /// whether the ask went out, and the owner's answer (which names the process holding the seal).
    /// Written by the ask's pipeline, read once when the delete's scope is disposed.
    /// </summary>
    internal sealed class DeleteSealLease(string sealId)
    {
        private int _asked;
        private ValidateDeleteResponse? _answer;

        /// <summary>The seal id the ask carries (<see cref="ValidateDeleteRequest.SealId"/>).</summary>
        public string SealId { get; } = sealId;

        /// <summary>True once the version-guarded ask was sent.</summary>
        public bool Asked => System.Threading.Volatile.Read(ref _asked) != 0;

        /// <summary>The owner's last answer, or null when none arrived.</summary>
        public ValidateDeleteResponse? Answer => System.Threading.Volatile.Read(ref _answer);

        /// <summary>Records that the ask was sent.</summary>
        public void MarkAsked() => System.Threading.Volatile.Write(ref _asked, 1);

        /// <summary>Records the owner's answer.</summary>
        /// <param name="answer">The answer as the owner sent it.</param>
        public void Answered(ValidateDeleteResponse answer) => System.Threading.Volatile.Write(ref _answer, answer);

        private int _released;

        /// <summary>True for the one caller that sends this delete's release.</summary>
        public bool TryClaimRelease() => System.Threading.Interlocked.Exchange(ref _released, 1) == 0;
    }

    /// <summary>
    /// Sends the version-guarded delete's COMMIT or ABORT to the owner that took its seal (#6856).
    /// Committed when the root row was removed (by this delete, or found already gone), aborted on
    /// every other terminal. It goes to the node-operation hub of the owner's process
    /// (<see cref="ValidateDeleteResponse.SealedBy"/>) — that address still resolves after the row is
    /// gone, and the owner's own address does not — and that hub releases the seal in its process.
    /// An owner that answered without naming a seal took none. When no answer arrived at all, the owner
    /// may still have sealed, so an abort is sent to the node itself, which still exists; a seal its
    /// process does not hold is a no-op there.
    /// </summary>
    private static IObservable<System.Reactive.Unit> ReleaseOwnerSeal(
        DeleteSealLease lease,
        IMessageHub issuingHub,
        string path,
        bool rootRemoved,
        AccessContext? callerAccessContext,
        TimeSpan bound,
        ILogger logger,
        RecentlyDeletedRegistry? registry)
        => Observable.Defer(() =>
        {
            // Once per delete: the success path releases before its response, the scope's disposal
            // is the release on every other path.
            if (!lease.TryClaimRelease())
                return Observable.Return(System.Reactive.Unit.Default);
            // The STORE's answer decides, as the mesh observed it — not how far this pipeline got:
            // Committed when the root row was removed, Indeterminate while a root delete this process
            // issued has not answered (an unsubscribe does not stop it), an abort only otherwise.
            // Taken first, on every path, so the record never outlives this delete.
            // Keyed by THIS delete (its seal id), never by path: a concurrent delete of the same path
            // must not consume — or be answered by — another delete's storage call.
            var verdict = registry?.TakeRootDeleteVerdict(lease.SealId) ?? RootDeleteVerdict.NotRemoved;
            if (!lease.Asked)
                return Observable.Return(System.Reactive.Unit.Default); // the owner was never asked: no seal
            var answer = lease.Answer;
            Address target;
            if (answer is null)
            {
                if (rootRemoved)
                    return Observable.Return(System.Reactive.Unit.Default); // a removal needs a confirmed verdict
                target = new Address(path);
            }
            else if (answer.SealedBy is { } sealedBy)
                target = sealedBy;
            else
                return Observable.Return(System.Reactive.Unit.Default); // the owner took no seal
            var outcome = SealOutcomeFor(rootRemoved, verdict);
            logger.LogDebug("[DeleteNode] owner seal release sent path={Path} seal={SealId} outcome={Outcome} to={Target}",
                path, lease.SealId, outcome, target);
            return issuingHub
                .Observe(new ReleaseDeleteSeal(path, lease.SealId, outcome), o => callerAccessContext is null
                    ? o.WithTarget(target)
                    : o.WithTarget(target).WithAccessContext(callerAccessContext))
                .Take(1)
                .Timeout(bound)
                .Select(_ => System.Reactive.Unit.Default)
                // Not swallowed into silence: the owner still releases on its own teardown, and this
                // line says why its writes waited for that. The delete's own verdict stands either way.
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex,
                        "[DeleteNode] the {Outcome} for '{Path}' was not acknowledged by its owner (seal {SealId}); "
                        + "the owner's writes to it stay deferred until that activation is torn down",
                        outcome, path, lease.SealId);
                    return Observable.Return(System.Reactive.Unit.Default);
                });
        });

    /// <summary>
    /// The outcome a version-guarded delete's release names (#6856). 🚨 A root storage delete still
    /// running decides first: Indeterminate even when an earlier pass removed the row, because that
    /// late call can still remove a node created after the release — the owner fences. Then a removal
    /// (recorded by the pipeline, or answered by the store) is Committed; otherwise Aborted.
    /// </summary>
    /// <param name="rootRemoved">The pipeline recorded the root's removal.</param>
    /// <param name="verdict">What the store answered, per <see cref="RecentlyDeletedRegistry.TakeRootDeleteVerdict"/>.</param>
    /// <returns>A <see cref="DeleteSealOutcome"/> value.</returns>
    internal static string SealOutcomeFor(bool rootRemoved, RootDeleteVerdict verdict)
        => verdict == RootDeleteVerdict.Unanswered
            ? DeleteSealOutcome.Indeterminate
            : rootRemoved || verdict == RootDeleteVerdict.Removed
                ? DeleteSealOutcome.Committed
                : DeleteSealOutcome.Aborted;

    /// <summary>
    /// Waits, inside the delete's open subtree scope, for every write the storage guard ADMITTED at
    /// or under <paramref name="path"/> before the scope opened (#6719). The scope refuses new writes;
    /// this drains the ones already on their way, so none of them can commit after the storage delete
    /// and recreate the node. Emits at once when nothing is pending — the common case. Bounded as its
    /// own stage: a write that never terminates fails the delete BY NAME, listing what it waited on,
    /// instead of being outrun by it.
    /// <para>A row-only delete (<paramref name="rowOnly"/>, <c>KeepDescendants</c>) waits for writes to
    /// the ROW alone — it guards and removes only that row, so writes to the descendants it keeps stay
    /// admitted and must neither hold it up nor time it out.</para>
    /// <para>🚨 The bound measures a write that does NOT MOVE, not the wait (#10447). While every pending
    /// write is only queued in write lanes that keep serving others, each sample restarts the bound and is
    /// reported to the caller, for at most <see cref="SettleCreditBudgets"/> budgets of wall-clock time. One
    /// write that is running or parked without moving still fails the delete after one budget. A shutdown
    /// of <paramref name="issuingHub"/> ends the wait at once.</para>
    /// </summary>
    private static IObservable<System.Reactive.Unit> AdmittedWritesSettled(
        IMessageHub issuingHub, RecentlyDeletedRegistry? registry, string path, bool rowOnly, TimeSpan budget,
        Action<string> reportProgress)
        => Observable.Defer(() =>
        {
            if (registry is null || registry.AdmittedWritesUnder(path, rowOnly).Count == 0)
                return Observable.Return(System.Reactive.Unit.Default);

            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var first = registry.ReadAdmittedWrites(path, rowOnly);
            // The latest sample and the one before it: what "moving" means in the failure text.
            var samples = (Previous: first, Current: first);
            var interval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(100).Ticks, budget.Ticks / 10));
            var moving = Observable.Interval(interval)
                .TakeUntil(Observable.Timer(TimeSpan.FromTicks(budget.Ticks * SettleCreditBudgets)))
                .Scan(samples, (last, _) => (last.Current, registry.ReadAdmittedWrites(path, rowOnly)))
                .Do(pair => samples = pair)
                .Where(pair => pair.Current.AdvancedSince(pair.Previous))
                .Do(_ => reportProgress("waiting for earlier writes that are queued in the store"))
                .Select(_ => false);
            var shutdown = issuingHub.ShuttingDown
                .SelectMany(_ => Observable.Throw<bool>(new ObjectDisposedException(
                    issuingHub.Address.ToString(),
                    $"The delete of '{path}' stopped waiting for earlier writes because the process is shutting "
                    + "down. Nothing was deleted.")));

            return registry.AdmittedWritesSettled(path, rowOnly)
                .Select(_ => true)
                .MergeInline(moving)
                .MergeInline(shutdown)
                .TimeoutAtStage(budget, () => DeleteStageTimeout(
                    DeleteStage.SettleAdmittedWrites,
                    $"write(s) admitted {(rowOnly ? "to" : "under")} '{path}' before the delete began did not "
                    + $"settle within {System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalSeconds:0}s: "
                    + $"{registry.ReadAdmittedWrites(path, rowOnly).Describe(samples.Previous)}. "
                    + "Nothing was deleted."))
                .Where(settled => settled)
                .Take(1)
                .Select(_ => System.Reactive.Unit.Default);
        });

    /// <summary>
    /// The asker's reading of the owner's answer to a version-guarded <see cref="ValidateDeleteRequest"/>
    /// (#6673, #6750). Emits exactly one verdict; only an answer that CONFIRMS the expected version
    /// (<see cref="ValidateDeleteResponse.ConfirmedVersion"/>) is valid. Everything that is not a
    /// decision of the owner is <see cref="NodeDeletionRejectionReason.Unavailable"/> — never a match,
    /// and never a validation verdict:
    /// <list type="bullet">
    /// <item><description>a valid answer without the echo — an owner on an image that predates the
    /// check ran the ordinary validators and answered a plain Ok, during a mixed-version roll;</description></item>
    /// <item><description>the owner could not be asked and storage says the row still exists;</description></item>
    /// <item><description>the owner could not be asked AND the storage read that would tell "gone" from
    /// "unreachable" faulted too. Before #6750 that second fault escaped to the handler's terminal arm
    /// and was reported as <c>Unknown</c>/<c>ValidationFailed</c>.</description></item>
    /// </list>
    /// </summary>
    /// <param name="askOwner">One cold, recycling-tolerant ask of the owner.</param>
    /// <param name="readStored">The storage read, used only when the owner could not be asked.</param>
    /// <param name="path">The node being deleted.</param>
    /// <param name="expected">The version the deleter read.</param>
    internal static IObservable<ValidateDeleteResponse> OwnerVersionVerdict(
        Func<IObservable<ValidateDeleteResponse>> askOwner,
        Func<IObservable<MeshNode?>> readStored,
        string path,
        long expected)
        => askOwner()
            .Select(answer => answer.IsValid && answer.ConfirmedVersion != expected
                ? ValidateDeleteResponse.FromError(
                    $"the owning hub of '{path}' answered without confirming version {expected} — it predates "
                    + "the version-guarded check (a mixed-version roll), so the version was never compared",
                    NodeDeletionRejectionReason.Unavailable)
                : answer)
            // The owner could not be asked (routing refused the address, the request faulted).
            // Only storage can say whether that is because the node is gone; anything else is no
            // verdict at all, and the delete fails CLOSED — never "the version matched".
            .Catch((Exception ex) => readStored()
                .DefaultIfEmpty(null)
                .Take(1)
                .Select(stored => stored is null
                    ? ValidateDeleteResponse.FromError(
                        $"Node not found at path: {path}", NodeDeletionRejectionReason.NodeNotFound)
                    : ValidateDeleteResponse.FromError(
                        $"the owning hub of '{path}' could not be asked for its live version: {ex.Message}",
                        NodeDeletionRejectionReason.Unavailable))
                .Catch((Exception readEx) => Observable.Return(ValidateDeleteResponse.FromError(
                    $"the owning hub of '{path}' could not be asked for its live version ({ex.Message}), "
                    + $"and its stored row could not be read either ({readEx.Message})",
                    NodeDeletionRejectionReason.Unavailable))));

    /// <summary>
    /// The owner's half of <see cref="ExpectedVersionHoldsOnTheOwner"/>: compares
    /// <paramref name="expected"/> with this hub's OWN node's live version inside the MeshNode
    /// primary stream's commit turn — the turn <c>UpdateOwn</c> and the in-turn cross-hub patch
    /// commit on, so the comparison is ordered against every write this owner has acknowledged.
    /// It writes nothing (the turn returns no change).
    /// </summary>
    private static IObservable<ValidateDeleteResponse> CompareLiveVersionInOwnerTurn(
        IMessageHub hub, string path, long expected, TimeSpan bound,
        string? sealId = null, RecentlyDeletedRegistry? sealRegistry = null, Address? sealReleaseAddress = null,
        Func<MeshNode, Func<Func<bool>, IObservable<bool>>>? fenceFor = null)
    {
        var workspace = hub.GetWorkspace();
        var primary = workspace.DataContext.GetDataSourceForType(typeof(MeshNode))?.GetStreamForPartition(null);
        var own = workspace.GetStream(new MeshNodeReference());
        if (primary is null || own is null)
            return Observable.Return(ValidateDeleteResponse.FromError(
                $"the hub at '{path}' holds no MeshNode stream, so it cannot answer for the node's live version",
                NodeDeletionRejectionReason.Unavailable));

        // A cold activation answers only once its node has loaded: the reduced own-node stream is
        // derived from the primary, so once it carries the node the primary's next turn sees it.
        return own
            .Where(change => change.Value is not null)
            .Take(1)
            .Timeout(bound, Observable.Defer(() => Observable.Throw<ChangeItem<MeshNode>>(
                new TimeoutException(
                    $"[ValidateDelete] the own node at '{path}' did not load within {bound.TotalSeconds:0}s"))))
            .SelectMany(_ => Observable.Create<(ValidateDeleteResponse Answer, bool Sealed)>(observer =>
            {
                primary.Update(store =>
                {
                    var sealedHere = false;
                    var current = store?.Collections.GetValueOrDefault(nameof(MeshNode))?.Instances.Values
                        .OfType<MeshNode>()
                        .FirstOrDefault(n => string.Equals(n.Path, path, StringComparison.OrdinalIgnoreCase));
                    ValidateDeleteResponse answer;
                    if (current is null)
                        answer = ValidateDeleteResponse.FromError(
                            $"Node not found at path: {path}", NodeDeletionRejectionReason.NodeNotFound);
                    else if (current.Version != expected)
                        answer = ValidateDeleteResponse.FromError(
                                $"'{path}' is at version {current.Version}, not {expected}",
                                NodeDeletionRejectionReason.Conflict) with { ActualVersion = current.Version };
                    else if (sealId is not null && sealRegistry is not null && sealReleaseAddress is not null)
                    {
                        // 🚨 THE OWNER'S SEAL (#6856), taken in the turn that confirmed the version:
                        // every own write either committed before this turn (and is in the version
                        // compared) or runs after it and is deferred until the deleter commits or
                        // aborts. Held by THIS process, so it stops this owner whichever process the
                        // delete runs in; released by ReleaseDeleteSeal or by this hub's teardown.
                        // 🚨 Refused when this delete's abort overtook the comparison: it has already
                        // given up, and a seal taken now would have no release left to receive.
                        sealedHere = sealRegistry.TakeOwnerDeleteSeal(sealId, path, hub.RegisterForDisposalDetachable,
                            fenceFor?.Invoke(current));
                        answer = sealedHere
                            ? ValidateDeleteResponse.Ok() with
                            {
                                ConfirmedVersion = expected, SealedBy = sealReleaseAddress
                            }
                            : ValidateDeleteResponse.FromError(
                                $"the delete of '{path}' was aborted before its version check ran",
                                NodeDeletionRejectionReason.Unavailable);
                    }
                    else
                        answer = ValidateDeleteResponse.Ok() with { ConfirmedVersion = expected };
                    observer.OnNext((answer, sealedHere));
                    observer.OnCompleted();
                    return (ChangeItem<EntityStore>?)null; // a comparison, not a write
                }, observer.OnError);
                return System.Reactive.Disposables.Disposable.Empty;
            }))
            // 🚨 And confirmed only once every write of the row this PROCESS admitted before the seal
            // has settled. The seal's row guard stops new ones, but a flush already below the guard
            // (an own write acknowledged before the comparison, on its way to the store) would land
            // after a delete on another silo removed the row, and store the node again; the deleter's
            // own settle step sees only ITS process. Bounded like the compare: a write that does not
            // settle releases the seal and the answer is "no verdict", never a match.
            .SelectMany(result => !result.Sealed || sealRegistry is null || sealId is null
                ? Observable.Return(result.Answer)
                : sealRegistry.AdmittedWritesSettled(path, rowOnly: true)
                    .Select(_ => result.Answer)
                    .Timeout(bound, Observable.Defer(() =>
                    {
                        sealRegistry.ReleaseOwnerDeleteSeal(sealId, path, DeleteSealOutcome.Aborted);
                        return Observable.Return(ValidateDeleteResponse.FromError(
                            $"write(s) of '{path}' admitted before its seal did not settle within "
                            + $"{bound.TotalSeconds:0}s: "
                            + $"{string.Join(", ", sealRegistry.AdmittedWritesUnder(path, rowOnly: true).Take(10))}",
                            NodeDeletionRejectionReason.Unavailable));
                    })));
    }

    /// <summary>
    /// The STORE FENCE an owner runs when it is torn down while it holds a version-guarded delete's
    /// seal (#6856, the owner's decision on its review). The deleter may still be alive and paused
    /// before the store; once this activation is gone a replacement could acknowledge a write that
    /// the paused delete, still holding the confirmed version, would then remove. So the stored row is
    /// moved past the confirmed version with a compare-and-set (<see cref="IStorageAdapter.WriteIfVersion"/>,
    /// the store's own atomic primitive, which the backend runs on its I/O pool): the paused delete's
    /// compare-and-delete then refuses with Conflict, and the node survives with the state the owner
    /// confirmed (<paramref name="confirmed"/>, one version on). Emits <c>true</c> when the row is
    /// already gone (the delete won — nothing to fence, and the caller tombstones the path), <c>false</c>
    /// otherwise. A row already past the confirmed version needs no fence; a lost compare-and-set reads
    /// again, because whatever moved the row decides what is left to do.
    /// </summary>
    internal static IObservable<bool> FenceTheConfirmedRow(
        IStorageAdapter storage, MeshNode confirmed, System.Text.Json.JsonSerializerOptions options, ILogger logger,
        Func<bool> stop, RecentlyDeletedRegistry? registry = null, int attempt = 0)
        // 🚨 The WRITABLE row is what the fence moves and what it may find gone. A plain read also
        // serves read-only fallback content (shipped content under a removed override, at version 0),
        // and a compare-and-set expecting that version would INSERT the deleted override again.
        => Observable.Defer(() => stop()
                ? Observable.Return(false)
                : storage.ExistsInWritableStorage(confirmed.Path).Take(1))
            .SelectMany(exists => stop()
                ? Observable.Return(false)
                : !exists
                    ? Observable.Return(true)
                    : storage.Read(confirmed.Path, options).Take(1).DefaultIfEmpty(null)
                        .SelectMany(stored =>
                        {
                            if (stop())
                                return Observable.Return(false); // the delete's own verdict arrived
                            if (stored is null)
                                return Observable.Return(true);
                            // Already past the confirmed version: the paused delete is refused anyway.
                            // A version-0 row is no versioned writable row (fallback content): never
                            // fence it — expecting 0 is the insert-if-absent form.
                            if (stored.Version > confirmed.Version || stored.Version <= 0)
                                return Observable.Return(false);
                            // 🚨 Another INCARNATION — the node was deleted and created again (a new
                            // CreatedDate). Its version can be at or below the confirmed one, and the
                            // fence would overwrite the new node with the old confirmed state. Leave it.
                            if (stored.CreatedDate != confirmed.CreatedDate)
                                return Observable.Return(false);
                            var fence = confirmed with { Version = MeshNode.NextVersion(confirmed.Version) };
                            // The fence's write — and only it — passes the row guard its seal holds.
                            return Observable.Using(
                                    () => registry?.AdmitFenceWrite(fence) ?? System.Reactive.Disposables.Disposable.Empty,
                                    _ => storage.WriteIfVersion(fence, stored.Version, options).Take(1))
                                .Take(1)
                                .DefaultIfEmpty(null)
                                .SelectMany(applied =>
                                {
                                    if (applied == true)
                                    {
                                        logger.LogInformation(
                                            "[DeleteNode] owner torn down holding a delete seal: fenced '{Path}' at "
                                            + "version {Fence} (confirmed {Confirmed}) — a delete still on its way is refused",
                                            confirmed.Path, fence.Version, confirmed.Version);
                                        return Observable.Return(false);
                                    }
                                    if (attempt < MaxFenceAttempts)
                                        return FenceTheConfirmedRow(storage, confirmed, options, logger, stop, registry, attempt + 1);
                                    // The row kept moving: that is a FAULT, not a proof — the guard stays.
                                    return Observable.Throw<bool>(new InvalidOperationException(
                                        $"could not fence '{confirmed.Path}' after {attempt + 1} compare-and-set attempts"));
                                });
                        }))
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex,
                    "[DeleteNode] the store fence for '{Path}' failed — the owner keeps the path sealed until the "
                    + "delete's commit or abort arrives, or the next deferred write runs the fence again",
                    confirmed.Path);
                return Observable.Throw<bool>(ex);
            });

    /// <summary>The I/O pool the owner-teardown store fence runs on (#6856).</summary>
    internal const string OwnerDeleteFencePool = "owner-delete-fence";

    /// <summary>How often the store fence re-reads after a lost compare-and-set.</summary>
    private const int MaxFenceAttempts = 4;

    /// <summary>Stage names — one per bounded stage of <see cref="HandleDeleteNodeRequest"/>.</summary>
    private static class DeleteStage
    {
        public const string ReadRoot = "read-root";
        public const string SettleAdmittedWrites = "settle-admitted-writes";
        public const string CheckPermission = "check-permission";
        public const string ValidateRoot = "validate-root";
        public const string CheckExpectedVersion = "check-expected-version";
        public const string CollectPaths = "collect-paths";
        public const string PreValidateDescendants = "pre-validate-descendants";
        public const string Commit = "commit";
    }

    /// <summary>
    /// 100% reactive delete handler — no <c>await</c>, no <c>Observable.FromAsync</c> wrapping
    /// blocking <c>IMeshStorage</c> calls. Because <see cref="IMeshService.DeleteNode"/> now
    /// targets the node's own hub (via <c>new Address(path)</c>), this handler always runs on
    /// the node's own hub and can therefore:
    /// <list type="bullet">
    /// <item>Read its own node via <c>hub.GetWorkspace().GetStream&lt;MeshNode&gt;().Take(1)</c> —
    /// the workspace's MeshNode type source is a replay-cached stream that emits the own node
    /// synchronously on subscribe (see <c>Doc/Architecture/CqrsAndContentAccess</c>).</item>
    /// <item>Discover children via <c>meshService.ObserveQuery&lt;MeshNode&gt;</c> with
    /// <c>namespace:{path}</c> — reactive query, no <c>IAsyncEnumerable</c> enumeration on
    /// the thread pool.</item>
    /// <item>Fan out recursive child deletes via <c>Observable.Merge</c> + <c>ToArray</c> —
    /// each child bounded by <c>Timeout</c>, so a lost response surfaces as a failure instead
    /// of hanging forever. No <c>Interlocked</c> counter.</item>
    /// </list>
    /// </summary>
    /// <summary>
    /// Central delete orchestrator. Four phases:
    /// <list type="number">
    /// <item><description><b>Collect.</b> Root + (recursive) descendants via
    /// <see cref="IStorageAdapter"/> (storage adapter — no workspace/type-source detour).</description></item>
    /// <item><description><b>Permission.</b> Check <see cref="Permission.Delete"/> for
    /// every path via <c>SecurityService</c>. Any denial fails the whole op
    /// with the full list of denied paths in the <see cref="ActivityLog"/>.</description></item>
    /// <item><description><b>Validate.</b> Run <see cref="INodeValidator"/> chain for
    /// every node. Errors block; warnings block unless
    /// <see cref="DeleteNodeRequest.ConfirmWarnings"/> is set. Custom hubs that want
    /// cross-hub validation can additionally post <see cref="ValidateDeleteRequest"/>
    /// — there's a default handler registered by <see cref="WithNodeOperationHandlers"/>
    /// on every hub that opts in.</description></item>
    /// <item><description><b>Commit.</b> Bulk-delete via <see cref="IStorageAdapter"/>
    /// directly, bottom-up. Publish change events. Reply + DisposeRequest(s) from the
    /// mesh hub so FIFO guarantees the caller sees the Ok before the deleted hubs tear
    /// down.</description></item>
    /// </list>
    /// </summary>
    private static IMessageDelivery HandleDeleteNodeRequest(
        IMessageHub hub,
        IMessageDelivery<DeleteNodeRequest> request)
    {
        var logger = hub.ServiceProvider.GetRequiredService<ILogger<MeshNode>>();
        var opts = hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions();
        var persistence = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var storage = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var workspace = hub.ServiceProvider.GetRequiredService<IWorkspace>();
        // 🚨 RESOLVED HERE, NOT IN THE COMMIT STAGE'S CONTINUATION (#5064). The commit stage runs
        // inside a `SelectMany` several `Timeout`-bounded stages deep, and by then this delete has
        // begun disposing the per-node hubs of the paths it removed — `hub.ServiceProvider` is an
        // child service scope that can be closed under it, and the DI container then throws
        // `ObjectDisposedException` at RESOLUTION, outside every `.Catch` in the pipeline, failing
        // the whole delete with `partial-deleted=0`. The registry is a mesh-lifetime singleton, so
        // only the lookup path was short-lived; the SNAPSHOT still has to be taken where the stage
        // opens, and it is.
        var ioPools = hub.ServiceProvider.GetService<IoPoolRegistry>();
        // Resolved while this hub is alive (#5064): a delete stage's timeout surfaces in the
        // pipeline's error sink, several stages deep (timeout == error, Doc/Architecture/TimeoutIsError).
        var reportDeleteStageTimeout = hub.ServiceProvider.TimeoutTerminalReporter();
        // The delete-validator chain, resolved while this hub is alive (#5064), for the record
        // satellites the pre-flight validates in-process rather than at their own hubs.
        var deletionValidators = DeletionValidators(hub);
        var deletionJsonOptions = hub.JsonSerializerOptions;
        var meshHub = ResolveMeshHub(hub);
        // 🚨 THE HUB THIS DELETE'S TWO FAN-OUTS ARE ISSUED ON — never the router (issue #2477).
        // A recursive delete posts one request PER DESCENDANT twice over: the pre-flight
        // ValidateDeleteRequest and, after it, the bottom-up DeleteNodeRequest. Issued from
        // `meshHub` those go out stamped `Sender = mesh/{id}` and every answer is addressed
        // straight back at `mesh/{id}` — both ends of both exchanges are the ROUTER, which is
        // exactly what ROUTER_TRAFFIC reports (two ERROR lines per recursive delete, plus a third
        // whenever a leaf refuses) and, worse, parks the whole cascade's continuations on the
        // router's single-threaded action block. It scales with the SUBTREE SIZE, on a path a user
        // triggers by deleting a Space — the prod 2026-06-11 starvation shape.
        //
        // 🚨 IDENTITY IS UNCHANGED, and that is the load-bearing fact here: both fan-outs stamp
        // their AccessContext EXPLICITLY (`WithAccessContext` — the pre-flight carries the
        // CALLER's, the commit the System context decided above), so the leaf's
        // [RequiresPermission(Delete)] gate reads `delivery.AccessContext.ObjectId` and never the
        // sender address. The post pipeline's own fallback chain is hub-independent too: the
        // AccessService is the mesh-wide singleton this hosted hub's provider chains to, neither
        // hub carries a standing identity, and both are PostingIdentity.User — so even the
        // `callerAccessContext is null` branch resolves to the same identity as before. Same
        // argument MeshService.IssuingHub documents for the delete this cascade re-enters from.
        //
        // `meshHub` deliberately stays the router below: per-node hubs are HOSTED by it, so the
        // commit's hub-disposal lookup must ask it, and the reply to our own caller keeps posting
        // from it (a response the router sends is routing's own duty — see RouterTrafficRule).
        var issuingHub = meshHub.NodeOperationIssuingHub();
        // "Delete wins" tombstone — populated SYNCHRONOUSLY here so it is in place before this
        // delete's response returns, i.e. before any later hub activation can resurrect the row.
        // (Null on meshes without Graph — the resurrect race is Graph's per-node-hub save path.)
        var recentlyDeleted = hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();

        var deleteRequest = request.Message;
        // 🚨 Capture the caller's identity FROM THE DELIVERY at handler entry.
        // accessService.Context is set by the delivery pipeline before this
        // handler runs, but it gets LOST across the .SelectMany boundary into
        // the workspace stream callback (the callback runs on the workspace's
        // emission scheduler; AsyncLocal flow is not preserved). Reading
        // accessService.Context inside CheckDeletePermissionForNode would
        // therefore see null and fall through to CircuitContext (the
        // DevLogin admin in tests) — masking the actual caller in non-test
        // setups. Capture explicitly here and thread the userId through.
        var senderUserId = request.AccessContext?.ObjectId
                           ?? accessService?.Context?.ObjectId
                           ?? accessService?.CircuitContext?.ObjectId
                           ?? WellKnownUsers.Anonymous;
        if (string.IsNullOrEmpty(deleteRequest.DeletedBy)
            && !string.IsNullOrEmpty(senderUserId)
            && senderUserId != WellKnownUsers.Anonymous)
            deleteRequest = deleteRequest with { DeletedBy = senderUserId };
        // A DeletedBy in the message body never outranks an authenticated non-platform sender
        // (RequestIdentity) — RLS authorises the delete as DeletedBy.
        else if (RequestIdentity.Resolve(deleteRequest.DeletedBy, request.AccessContext) is { Length: > 0 } deleter
                 && !string.Equals(deleter, deleteRequest.DeletedBy, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "[DeleteNode] {Path}: the message names DeletedBy={Claimed} but the delivery is {Sender} — "
                + "authorising it as the sender (a client cannot choose its own identity)",
                deleteRequest.Path, deleteRequest.DeletedBy, deleter);
            deleteRequest = deleteRequest with { DeletedBy = deleter };
        }

        var capturedRequest = deleteRequest;
        var path = capturedRequest.Path;
        var startedAt = DateTime.UtcNow;

        // 🚨 THE CALLER HEARS THAT THE DELETE IS ADVANCING. A recursive delete is sized by the
        // subtree, and its own bounds already measure the gap between removals rather than the
        // whole operation (#3392) — but the CALLER's RequestTimeout was still a total-duration cap,
        // so a delete that outlived it finished, posted its reply, and nobody was waiting: measured
        // 2026-10-09 on memex, deleting the retired NodeType Crm/Client (hundreds of
        // `_Activity/compile-*` satellites) failed its governed request at 60 s with "No response
        // received … DeleteNodeRequest → portal/nodeops-…" and Crm/Client was gone a few seconds
        // later. Every answered pre-flight leg and every removal is real progress; reported
        // (sampled, so a wide fan-out costs one message per interval, not one per leaf) as a
        // RequestProgress, it restarts the caller's deadline, which then fires on silence only.
        // Posted from the node-operation hub: the root's own per-node hub is disposed by the
        // commit, and the router must not originate it.
        var requestProgress = new Subject<string>();
        // Long-lived until the operation terminates, so a fault is handled INSIDE onNext: Sample
        // delivers on a timer thread, where a throw would be unhandled, and a failed report must
        // never fail the delete — the caller's deadline is then simply not restarted.
        var progressRelay = requestProgress
            .Sample(DeleteProgressReportInterval)
            .Subscribe(
                stage =>
                {
                    try
                    {
                        issuingHub.ReportRequestProgress(request, stage);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex,
                            "[DeleteNode] {Path}: could not report progress to the caller {Sender} — "
                            + "its deadline is not restarted by this report",
                            path, request.Sender);
                    }
                },
                ex => logger.LogWarning(ex,
                    "[DeleteNode] {Path}: the progress relay faulted — the caller hears no further "
                    + "progress", path));

        // 🚨 A CASCADE LEG IS NESTED BY CONSTRUCTION, AND ITS BUDGET MUST SAY SO — issue #1198.
        // The recursive delete's commit stage fans one DeleteNodeRequest out per leaf, and every
        // leaf re-enters THIS handler and bounds its own six stages. With one shared constant that
        // made the leaf's bound exactly equal to the commit stage holding it open, so the leaf —
        // the only level that knows WHICH of its stages ran out of time — could never be the one
        // to fire; the root always gave up first and reported an anonymous `stage=commit`.
        // CascadeRootPath is the structural signal that a caller is already holding a bound open,
        // so it is what selects the contracted rung. See MeshOperationOptions for the ladder.
        var budget = capturedRequest.CascadeRootPath is null ? opts.Timeout : opts.NestedTimeout;

        logger.LogInformation(
            "[DeleteNode] start path={Path} recursive={Recursive} confirmWarnings={Confirm} deletedBy={DeletedBy}",
            path, capturedRequest.Recursive, capturedRequest.ConfirmWarnings,
            capturedRequest.DeletedBy ?? "system");

        var baseActivity = new ActivityLog("NodeDeletion")
        {
            HubPath = path,
            Start = startedAt,
            User = !string.IsNullOrEmpty(capturedRequest.DeletedBy)
                ? new UserInfo(capturedRequest.DeletedBy, capturedRequest.DeletedBy)
                : null
        };

        void PostFailed(string error, NodeDeletionRejectionReason reason, ImmutableList<LogMessage> logMessages, ImmutableList<string>? affected = null, int removedBeforeFailure = 0)
        {
            var failLog = baseActivity with
            {
                Messages = logMessages,
                AffectedPaths = affected ?? [path],
                End = DateTime.UtcNow,
                Status = ActivityStatus.Failed
            };
            hub.Post(
                DeleteNodeResponse.Fail(error, reason) with
                {
                    Log = failLog,
                    RemovedBeforeFailure = removedBeforeFailure
                },
                o => o.ResponseFor(request));
        }

        // 🚨 THE NODE WAS ALREADY GONE — a SUCCESS, and one that says what it did (#4668).
        //
        // The delete verb's postcondition is "no node exists at `path`". An absent node already
        // satisfies it, so the only thing left to decide is what to TELL the caller — and until
        // this, the answer was a NodeNotFound rejection that `IMeshService.DeleteNode` turned into
        // `InvalidOperationException: Node not found: …`. That exception reached users: a second
        // viewer of a collaborative document, whose comment marker was still on screen after
        // someone else deleted the comment, clicked Delete and was told the thing they wanted gone
        // could not be removed BECAUSE it was already gone. Same for a double-clicked button.
        //
        // It cannot be fixed by asking first. A client-side existence check is precisely the shape
        // CreateOrUpdateNodeRequest exists to retire on the create side: the check's negative can
        // be stale by the time the delete lands, and a point read of an absent node is itself a
        // framework defect (it terminates the stream on a routing NotFound and arms the
        // storm-breaker for that path). The operation is where the race is decidable, because the
        // owning hub serialises it.
        //
        // 🚨 And it is NOT a swallow. The response says `AlreadyAbsent`, the activity log is
        // Succeeded with an EMPTY AffectedPaths, and the log line is its own sentence — so a prune
        // that removed nothing, or a mistyped path, is still legible to anyone who looks. Every
        // OTHER delete failure is untouched: a denial, a validator refusal, a timeout, a
        // cancellation and a mid-cascade NotFound all still fail exactly as loudly as before.
        void PostAlreadyAbsent()
        {
            var absentLog = baseActivity with
            {
                Messages =
                [
                    new LogMessage($"Nothing to delete at '{path}': the node was already gone.",
                            LogLevel.Information)
                        .WithKey("activity.delete.alreadyAbsent", ("path", path))
                ],
                AffectedPaths = ImmutableList<string>.Empty,
                End = DateTime.UtcNow,
                Status = ActivityStatus.Succeeded
            };
            hub.Post(
                DeleteNodeResponse.NothingToDelete() with { Log = absentLog },
                o => o.ResponseFor(request));
        }

        // Accumulator for per-node activity messages emitted by each leaf's
        // own delete handler (validator warnings, etc.) — surfaced in the
        // top-level activity log on success.
        var collectedMessages = ImmutableList.CreateBuilder<LogMessage>();

        // Accumulates every path this operation actually removed from storage, as it happens.
        // 🚨 The commit's `.Timeout(...)` UNSUBSCRIBES from the fan-out, which throws away the
        // deleted-path list HierarchicalPathDeletion attaches to its OWN error — so before this,
        // a timed-out delete ALWAYS reported `partial-deleted=0` no matter how much of the
        // subtree was already gone. That zero was read as "the operation made zero progress" and
        // sent issue #1198's triage looking exclusively at the pre-commit stages.
        var deletedProgress = ImmutableList.CreateBuilder<string>();
        IReadOnlyList<string> SnapshotProgress()
        {
            lock (deletedProgress) return deletedProgress.ToImmutable();
        }

        // 1. Load the root MeshNode directly from persistence — avoids
        //    activating the per-node hub at `path` (which workspace.GetMeshNodeStream
        //    would trigger via SubscribeRequest). Per-node hub cold-start
        //    activation can take 5-45s in CI (NodeType compile, dependency
        //    load, JIT), causing the previous 5s Timeout to throw NodeNotFound
        //    even when the node clearly exists in storage. The delete flow
        //    only needs the node's content to validate + plan — it does NOT
        //    need the live per-node hub state.
        persistence.Read(path, hub.JsonSerializerOptions)
            .DefaultIfEmpty(null!)
            .TimeoutAtStage(budget, () => DeleteStageTimeout(
                DeleteStage.ReadRoot,
                $"storage did not return the node at '{path}' within {budget.TotalSeconds:0}s"))
            .SelectMany(rootNode =>
            {
                if (rootNode is null)
                {
                    // Information, at the same rung as the "[DeleteNode] succeeded" line below and
                    // for the same reason: this IS the operation's outcome, and an operator reading
                    // the delete's own log must be able to tell the two outcomes apart. One line
                    // per delete either way — no new volume. See PostAlreadyAbsent.
                    logger.LogInformation(
                        "[DeleteNode] already-absent path={Path} — nothing to delete, postcondition "
                        + "already held by={DeletedBy}",
                        path, capturedRequest.DeletedBy ?? "system");
                    PostAlreadyAbsent();
                    return Observable.Empty<System.Reactive.Unit>();
                }

                // 🚨 Resolve step 5's post-deletion handlers HERE, while this hub's scope is
                //    still alive. Resolving them after the cascade reads hub.ServiceProvider once
                //    the root's own hub is gone and its scope closed, and the DI container then answers
                //    ObjectDisposedException at RESOLUTION — outside the per-handler .Catch, so it
                //    escapes as "Delete failed" even though step 5's contract is that a handler
                //    failure cannot un-delete anything. Resolving early keeps them RUNNING; a
                //    guard around the resolution would silently skip the side effect that drops a
                //    partition's backing store, leaking a database.
                var postDeletionHandlers = ResolvePostDeletionHandlers(hub, rootNode, logger);

                // 2. Validate + check Delete permission for THIS node (root of the
                //    operation). Descendants are validated by their own per-node
                //    hub when fan-out fires a non-recursive DeleteNodeRequest at
                //    each leaf's address — never load all descendant nodes upfront.
                return CheckDeletePermissionForNode(
                        hub, senderUserId, rootNode, capturedRequest, request.AccessContext, logger)
                    .TimeoutAtStage(budget, () => DeleteStageTimeout(
                        DeleteStage.CheckPermission,
                        $"the effective-permission fold for '{path}' did not settle within "
                        + $"{budget.TotalSeconds:0}s (user '{senderUserId}')"))
                    .SelectMany(preflight =>
                    {
                        if (preflight.Verdict is DeletePreflight.Denied)
                        {
                            logger.LogWarning("[DeleteNode] permission-denied path={Path}", path);
                            PostFailed(
                                $"Delete permission denied for '{path}'",
                                NodeDeletionRejectionReason.Unauthorized,
                                [new LogMessage($"Delete permission denied for '{path}'", LogLevel.Error)
                                    .WithKey("activity.delete.permissionDenied", ("path", path))],
                                ImmutableList.Create(path));
                            return Observable.Empty<System.Reactive.Unit>();
                        }

                        // 🚨 NOT a denial — no verdict was reached at all. Refused all the same
                        // (fail-closed), but reported as Unavailable so nobody reads an availability
                        // failure as a statement about the caller's rights and sends a
                        // correctly-entitled user to request permissions they already hold (#1446).
                        if (preflight.Verdict is DeletePreflight.Unestablished)
                        {
                            var unestablished =
                                $"The delete permission check for '{path}' could not be established: "
                                + $"{preflight.Detail}. This is an availability failure, NOT a decision "
                                + "about your access — the delete was not evaluated and may be retried.";
                            logger.LogWarning(
                                "[DeleteNode] permission-unestablished path={Path}: {Detail}",
                                path, preflight.Detail);
                            PostFailed(
                                unestablished,
                                NodeDeletionRejectionReason.Unavailable,
                                [new LogMessage(unestablished, LogLevel.Error)
                                    .WithKey("activity.delete.permissionUnestablished",
                                        ("path", path), ("detail", preflight.Detail))],
                                ImmutableList.Create(path));
                            return Observable.Empty<System.Reactive.Unit>();
                        }

                        // 2b. 🚨 Is this node DELETABLE at all? Stage 1's existence gate reads
                        //     across EVERY storage provider, read-only ones included, while the
                        //     commit can only remove through the WRITABLE ones — so a node served
                        //     solely by a read-only provider (static Agent/Harness/LanguageModel
                        //     definitions, embedded documentation) passed the gate and then died
                        //     in the commit with "no writable storage provider has this node":
                        //     an ERROR that reads like a routing bug (#1433).
                        //
                        //     Asking here, BEFORE any storage side effect, is the part that
                        //     matters. HierarchicalPathDeletion walks the subtree BOTTOM-UP, so
                        //     the undeletable root is reached LAST — refusing at the commit means
                        //     every writable descendant has already been removed and the operation
                        //     still fails: a half-destroyed subtree. Refusing here removes nothing.
                        //
                        //     Root only. Descendants come from ListDescendantPaths, which
                        //     enumerates WRITABLE providers exclusively (deliberately — a
                        //     read-only provider can neither be deleted from nor leak survivors),
                        //     so no read-only path can reach the plan; a cascade leaf carries
                        //     CascadeRootPath and skips the probe. And the check is only ever a
                        //     PRE-flight: PersistenceService.Delete still refuses at commit, so
                        //     an adapter that cannot answer (the interface default, null) loses
                        //     the early diagnosis, never the protection.
                        return (capturedRequest.CascadeRootPath is null
                                ? persistence.FindDeleteBlockingProvider(path)
                                : Observable.Return<string?>(null))
                            .TimeoutAtStage(budget, () => DeleteStageTimeout(
                                DeleteStage.ValidateRoot,
                                $"the storage-provider probe for '{path}' did not answer within "
                                + $"{budget.TotalSeconds:0}s"))
                            .SelectMany(blockingProvider =>
                            {
                                if (blockingProvider is not null)
                                {
                                    var msg = $"Cannot delete '{path}': it is served by the "
                                        + $"read-only storage provider '{blockingProvider}'. "
                                        + "Nothing was deleted.";
                                    logger.LogWarning(
                                        "[DeleteNode] read-only-provider path={Path} provider={Provider}",
                                        path, blockingProvider);
                                    PostFailed(msg, NodeDeletionRejectionReason.ValidationFailed,
                                        [new LogMessage(msg, LogLevel.Error)
                                            .WithKey("activity.delete.readOnlyProvider",
                                                ("path", path), ("provider", blockingProvider))],
                                        ImmutableList.Create(path));
                                    return Observable.Empty<System.Reactive.Unit>();
                                }

                                // 2c. 🚨 A row-only delete (KeepDescendants) is refused unless the
                                //     loaded target is a NodeType definition (#6751). It skips the
                                //     has-children refusal and drains only the root, while every
                                //     post-deletion handler still runs — so on a partition root the
                                //     partition-drop handler would drop the store the request asked
                                //     to keep, and on an ordinary parent the children would be left
                                //     orphaned under a path with no node. A NodeType row is the one
                                //     shape whose path prefixes records (its Source/, a leaf type's
                                //     instances) that are not its children in the lifecycle sense.
                                //     Refused here, before any scope or side effect.
                                if (capturedRequest.KeepDescendants
                                    && RowOnlyDeleteRefusal(path, rootNode, capturedRequest) is { } refusal)
                                {
                                    logger.LogWarning(
                                        "[DeleteNode] row-only-refused path={Path} nodeType={NodeType} recursive={Recursive}",
                                        path, rootNode.NodeType, capturedRequest.Recursive);
                                    PostFailed(refusal.Message,NodeDeletionRejectionReason.ValidationFailed,
                                        [refusal], ImmutableList.Create(path));
                                    return Observable.Empty<System.Reactive.Unit>();
                                }

                                return RunDeletionValidatorsWithWarningsObs(hub, rootNode, capturedRequest, request.AccessContext)
                            .TimeoutAtStage(budget, () => DeleteStageTimeout(
                                DeleteStage.ValidateRoot,
                                $"the INodeValidator chain for '{path}' did not complete within "
                                + $"{budget.TotalSeconds:0}s"))
                            .SelectMany(vresult =>
                            {
                                if (vresult.Error is { Length: > 0 } err)
                                {
                                    logger.LogWarning("[DeleteNode] validator-rejected path={Path} err={Err}", path, err);
                                    PostFailed(
                                        $"Cannot delete '{path}': {err}",
                                        NodeDeletionRejectionReason.ValidationFailed,
                                        [new LogMessage($"Cannot delete '{path}': {err}", LogLevel.Error)
                                            .WithKey("activity.delete.validatorRejected",
                                                ("path", path), ("error", err))],
                                        ImmutableList.Create(path));
                                    return Observable.Empty<System.Reactive.Unit>();
                                }

                                if (!vresult.Warnings.IsEmpty && !capturedRequest.ConfirmWarnings)
                                {
                                    logger.LogInformation(
                                        "[DeleteNode] warnings-require-confirmation path={Path} warnings={Count}",
                                        path, vresult.Warnings.Count);
                                    var msgs = vresult.Warnings
                                        .Select(w => new LogMessage($"'{path}': {w}", LogLevel.Warning)
                                            .WithKey("activity.delete.validationWarning",
                                                ("path", path), ("warning", w)))
                                        .ToImmutableList();
                                    PostFailed(
                                        $"Delete of '{path}' has {vresult.Warnings.Count} warning(s) (first: {vresult.Warnings[0]}). Set ConfirmWarnings=true to proceed.",
                                        NodeDeletionRejectionReason.WarningsRequireConfirmation,
                                        msgs,
                                        ImmutableList.Create(path));
                                    return Observable.Empty<System.Reactive.Unit>();
                                }

                                var warningMsgs = vresult.Warnings
                                    .Select(w => new LogMessage($"'{path}': {w}", LogLevel.Warning)
                                        .WithKey("activity.delete.validationWarning",
                                            ("path", path), ("warning", w)))
                                    .ToImmutableList();
                                lock (collectedMessages) collectedMessages.AddRange(warningMsgs);

                                // 3. Collect descendant paths (paths only — no content).
                                //    🚨 The subtree-deletion scope opens BEFORE the plan is
                                //    enumerated: from here until the operation completes
                                //    (success or failure — Observable.Using releases the
                                //    scope on OnError / OnCompleted / unsubscribe alike),
                                //    the storage write guard refuses every in-process write
                                //    at or under `path`, so nothing can be created between
                                //    planning and commit (issue #839's mid-flight Release
                                //    satellites). Cross-process writers are covered by the
                                //    storage-verified drain loop in DeleteSubtreeUntilDrained.
                                //    🚨 The ExpectedVersion precondition (#6621) is checked HERE,
                                //    inside the scope and before the plan: from this point no
                                //    in-process write can move the node, so a version that matches
                                //    now still matches at the commit. Checked any earlier, a write
                                //    landing during the permission / validator stages would slip
                                //    between the check and the delete — the read-then-delete race
                                //    the precondition exists to close.
                                //    🚨 And it is decided by the OWNER, in its commit turn, with
                                //    the path sealed against own writes first (#6673) — see
                                //    ExpectedVersionHoldsOnTheOwner. The seal rides the same
                                //    scope, so it is lifted exactly when the subtree guard is.
                                //    🚨 And the scope only stops NEW writes. A write the
                                //    storage guard admitted a moment before the scope opened
                                //    is still on its way to the store; committed after the
                                //    storage delete, it would recreate the node this delete
                                //    reports removed (#6719). So the delete first waits for
                                //    every write admitted under `path` to settle, and only
                                //    then checks the version, plans and removes — the writes
                                //    are ordered BEFORE the delete, never after it (a row-only
                                //    delete waits for writes to the row alone — see below).
                                //    A row-only delete (KeepDescendants) removes nothing under
                                //    `path`, so it guards the ROW alone (BeginRowDeletion): a
                                //    subtree scope would refuse writers the operation never
                                //    touches, and the row guard still keeps the precondition
                                //    below sound for the one node it deletes.
                                //    🚨 And the OWNER takes a seal of its own when it confirms the
                                //    version (#6856): the seal above lives in THIS process, and an
                                //    owner on another silo never reads it. The owner's seal is
                                //    released by this delete's commit or abort message, sent when
                                //    the scope below is disposed — on every terminal path, success
                                //    included (the success path disposes it before its response).
                                var sealLease = capturedRequest.ExpectedVersion is null || recentlyDeleted is null
                                    ? null
                                    : new DeleteSealLease(Guid.NewGuid().ToString("N"));
                                // Its root storage calls are recorded per delete from here on, and the
                                // record closes when the release decides the outcome (#6856).
                                if (sealLease is not null)
                                    recentlyDeleted!.OpenRootDeletes(sealLease.SealId);
                                return Observable.Using(
                                    () =>
                                    {
                                        if (recentlyDeleted is null)
                                            return System.Reactive.Disposables.Disposable.Empty;
                                        var deletionScope = capturedRequest.KeepDescendants
                                            ? recentlyDeleted.BeginRowDeletion(path)
                                            : recentlyDeleted.BeginSubtreeDeletion(path);
                                        return sealLease is null
                                            ? deletionScope
                                            // The owner's release FIRST (CompositeDisposable disposes in
                                            // order): a write the owner deferred hears this delete's
                                            // outcome, not the anonymous lift of the local seal behind it.
                                            : new System.Reactive.Disposables.CompositeDisposable(
                                                System.Reactive.Disposables.Disposable.Create(() => ReleaseOwnerSeal(
                                                        sealLease, issuingHub, path,
                                                        SnapshotProgress().Contains(path, StringComparer.OrdinalIgnoreCase),
                                                        request.AccessContext, budget, logger, recentlyDeleted)
                                                    .Subscribe(_ => { }, ex => logger.LogWarning(ex,
                                                        "[DeleteNode] owner seal release for '{Path}' faulted", path))),
                                                deletionScope,
                                                recentlyDeleted.BeginVersionGuardedDeletion(path));
                                    },
                                    subtreeScope => AdmittedWritesSettled(
                                        issuingHub, recentlyDeleted, path, capturedRequest.KeepDescendants, budget,
                                        requestProgress.OnNext)
                                    .SelectMany(_ => ExpectedVersionHoldsOnTheOwner(
                                        issuingHub, persistence, hub.JsonSerializerOptions, path,
                                        capturedRequest.ExpectedVersion, sealLease, request.AccessContext, budget, logger,
                                        onChanged: actual =>
                                        {
                                            var msg = $"Did not delete '{path}': it changed since it was read "
                                                + $"(expected version {capturedRequest.ExpectedVersion}, found {actual}). "
                                                + "Nothing was deleted; re-read the node and decide again.";
                                            PostFailed(msg, NodeDeletionRejectionReason.Conflict,
                                                [new LogMessage(msg, LogLevel.Warning)
                                                    .WithKey("activity.delete.versionConflict",
                                                        ("path", path),
                                                        ("expected", capturedRequest.ExpectedVersion!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                                                        ("actual", actual.ToString(System.Globalization.CultureInfo.InvariantCulture)))],
                                                ImmutableList.Create(path));
                                        },
                                        onAbsent: PostAlreadyAbsent,
                                        onUnestablished: detail =>
                                        {
                                            var msg = $"Did not delete '{path}': its expected version could not be "
                                                + $"checked against the owning hub ({detail}). Nothing was deleted; "
                                                + "this is an availability failure, not a verdict about the node.";
                                            PostFailed(msg, NodeDeletionRejectionReason.Unavailable,
                                                [new LogMessage(msg, LogLevel.Error)
                                                    .WithKey("activity.delete.versionUnestablished",
                                                        ("path", path), ("detail", detail))],
                                                ImmutableList.Create(path));
                                        }))
                                    .SelectMany(_ => CollectPathsForDelete(
                                        hub, path, capturedRequest.Recursive, capturedRequest.KeepDescendants, budget, logger))
                                    .SelectMany(collected =>
                                    {
                                        if (!capturedRequest.Recursive && !capturedRequest.KeepDescendants
                                            && collected.HasUnlistedChildren)
                                        {
                                            logger.LogDebug("[DeleteNode] has-children path={Path}", path);
                                            var msg = $"Node at '{path}' has children. Use recursive delete to remove it.";
                                            PostFailed(msg, NodeDeletionRejectionReason.HasChildren,
                                                [new LogMessage(msg, LogLevel.Error)
                                                    .WithKey("activity.delete.hasChildren", ("path", path))]);
                                            return Observable.Empty<System.Reactive.Unit>();
                                        }

                                        // 3b. Bulk-atomic pre-validation (recursive only). Post
                                        //     ValidateDeleteRequest at every descendant address and
                                        //     wait for all responses; if any descendant rejects the
                                        //     delete, abort the whole operation BEFORE any storage
                                        //     side effects fire. Without this, sibling deletes that
                                        //     pass validation would race ahead via Observable.Merge
                                        //     in HierarchicalPathDeletion and physically delete
                                        //     before the failing sibling reports — leaving the
                                        //     subtree partially destroyed when the user expected an
                                        //     all-or-nothing failure.
                                        //     🚨 TWO bounds, ordered by construction (#1198): the
                                        //     stage keeps `budget`, and every LEG of the fan-out
                                        //     takes one rung inside it via MeshOperationOptions.Nest
                                        //     — strictly smaller, so a leaf that never answers is
                                        //     refused BY NAME instead of consuming the whole
                                        //     subtree's budget anonymously. Derived, never a second
                                        //     constant: equal budgets are what this issue is named
                                        //     after.
                                        //     🚨 And a THIRD rung, for one read on an error path
                                        //     only: a leg that reported an absence is confirmed
                                        //     against the store of record before it is allowed to
                                        //     refuse the subtree (#4680). It runs inside the leg's
                                        //     own .Catch — past the leg bound — so it takes the
                                        //     rung below it, derived the same way.
                                        var legBudget = opts.Nest(budget);
                                        var absenceProbeBudget = opts.Nest(legBudget);
                                        // Record satellites (MeshOperationOptions.RecordSatelliteSegments)
                                        // are not sent to their own hubs: each is read from storage
                                        // and put through the SAME delete-validator chain, under the
                                        // caller's identity, in-process. That chain walks the row's
                                        // own access rule against its STORED MainNode, so the verdict
                                        // equals the leaf's ValidateDeleteRequest without activating
                                        // a hub per row. The commit removes them in batches.
                                        var recordRows = collected.ToDelete
                                            .Where(p => IsBatchableRecordSatellite(p, path, collected.ToDelete, opts))
                                            .ToList();
                                        var askedOneByOne = recordRows.Count == 0
                                            ? collected.ToDelete
                                            : collected.ToDelete.Except(recordRows);
                                        var preValidate = capturedRequest.Recursive
                                            ? PreValidateDescendantsObs(
                                                issuingHub, path, askedOneByOne, request.AccessContext,
                                                budget, legBudget, storage, absenceProbeBudget, logger,
                                                progress: requestProgress)
                                                .SelectMany(perNodeFailure => perNodeFailure is not null
                                                    ? Observable.Return(perNodeFailure)
                                                    : PreValidateRecordSatellitesInProcess(
                                                        deletionValidators, storage, deletionJsonOptions,
                                                        path, recordRows, request.AccessContext, legBudget,
                                                        requestProgress))
                                            : Observable.Return<(string Path, string Error, NodeDeletionRejectionReason Reason)?>(null);

                                        return preValidate.SelectMany(failure =>
                                        {
                                            if (failure is { } f)
                                            {
                                                if (f.Reason == NodeDeletionRejectionReason.Unauthorized)
                                                {
                                                    // A permission denial on a descendant is an EXPECTED
                                                    // outcome, refused atomically BEFORE any deletion —
                                                    // name the real condition at Warning, and answer with
                                                    // Unauthorized, not a generic validation failure
                                                    // mislabelled "unexpected" (issue #1128).
                                                    logger.LogWarning(
                                                        "[DeleteNode] permission-denied path={Root} deniedAt={Path} — refused before any deletion: {Err}",
                                                        path, f.Path, f.Error);
                                                    PostFailed(
                                                        f.Error,
                                                        NodeDeletionRejectionReason.Unauthorized,
                                                        [new LogMessage(f.Error, LogLevel.Error)],
                                                        collected.ToDelete.ToImmutableList());
                                                    return Observable.Empty<System.Reactive.Unit>();
                                                }

                                                logger.LogWarning(
                                                    "[DeleteNode] pre-validation failed path={Root} blockedBy={Path} reason={Reason} err={Err}",
                                                    path, f.Path, f.Reason, f.Error);
                                                var msg = $"Cannot delete '{f.Path}': {f.Error}";
                                                PostFailed(
                                                    msg,
                                                    // 🚨 f.Reason, not a hard-coded ValidationFailed
                                                    // (#1198) — a descendant whose permission check
                                                    // could not be ESTABLISHED answers Unavailable,
                                                    // and that distinction is the difference between
                                                    // "retry, something is starving" and "your
                                                    // content is not deletable".
                                                    f.Reason,
                                                    [new LogMessage(msg, LogLevel.Error)
                                                        .WithKey("activity.delete.blockedByDescendant",
                                                            ("path", f.Path), ("error", f.Error))],
                                                    collected.ToDelete.ToImmutableList());
                                                return Observable.Empty<System.Reactive.Unit>();
                                            }

                                        // 4. Bottom-up fan-out with storage-verified drain.
                                        //    Descendants → per-node hubs (each re-enters this
                                        //    handler with Recursive=false); root → local storage
                                        //    delete (already validated above). After each pass the
                                        //    subtree is RE-ENUMERATED from storage; anything that
                                        //    appeared mid-flight is deleted in a follow-up pass
                                        //    (bounded), and success is only reported once the
                                        //    enumeration comes back empty. The "delete wins"
                                        //    tombstones are marked per pass inside
                                        //    DeleteSubtreeUntilDrained, BEFORE any leaf hub is
                                        //    activated (see the resurrect-race note there).
                                        logger.LogDebug(
                                            "[DeleteNode] committing path={Path} count={Count}",
                                            path, collected.ToDelete.Count);

                                        // 🚨 Execute the COMMIT under the SYSTEM identity, not the
                                        // caller's. The authorization decision for the whole cascade
                                        // was taken atomically ABOVE, before any mutation: the caller's
                                        // Delete permission on the root (phase 2) plus the per-leaf
                                        // [RequiresPermission(Delete)] delivery gate that every
                                        // descendant's ValidateDeleteRequest just passed (pre-flight).
                                        // Re-evaluating the CALLER's permission per-leaf DURING the
                                        // commit was issue #1128: the plan contains the subtree's own
                                        // `_Access` grant satellites, the bottom-up fan-out deletes
                                        // them early, the caller's authorization evaporates MID-COMMIT,
                                        // and the cascade aborted half-done ("partial-deleted=31" with
                                        // no rollback) even though the caller was fully authorized when
                                        // the operation was admitted. Decide once, up front, under the
                                        // caller; execute the already-decided cascade under system.
                                        // DeletedBy still carries the caller for the audit trail, and
                                        // per-leaf validators still run at each leaf's own hub.
                                        var executionContext = new AccessContext
                                        {
                                            ObjectId = WellKnownUsers.System,
                                            Name = WellKnownUsers.System
                                        };

                                        // 🚨 THE BOUND MEASURES THE GAP BETWEEN REMOVALS, NOT THE
                                        // OPERATION'S DURATION (issue #3392). DeleteSubtreeUntilDrained
                                        // emits exactly ONCE, at the very end of a multi-pass drain, so
                                        // an inter-emission Timeout over it degenerates into a
                                        // total-duration cap: a delete that was removing nodes steadily
                                        // was killed at `budget` purely for taking `budget`, and the
                                        // message then compared the removals against the pre-drain
                                        // SNAPSHOT — which is how "did not drain … 162 of 161 planned
                                        // path(s) were already removed" happened. (Whether an operation
                                        // fitted was decided by how the CALLER chunked it: 36 chunked
                                        // calls of a 1394-node Space each got a fresh budget, while a
                                        // 106-node Space on the single-call path did not.) Merging the
                                        // per-path progress ticks in restores what Timeout is for — a
                                        // NO-PROGRESS watchdog. A drain that keeps removing rows keeps
                                        // resetting the clock; one that stops removing for `budget`
                                        // still fails, and MaxDeleteDrainPasses still bounds the passes.
                                        // 🚨 The baseline for the queue reading below, taken as the
                                        // stage OPENS. A depth sampled once at the timeout cannot
                                        // exonerate a cap: a leaf can wait most of the budget for a
                                        // slot, be granted it, and only then stall — by which time
                                        // the depth is zero. Differencing the wait buckets against
                                        // this makes the reading cover the WINDOW, which is the
                                        // only thing the watchdog's verdict is about.
                                        // The REGISTRY was resolved at handler entry (#5064); only
                                        // the SNAPSHOT belongs here, because it is a point-in-time
                                        // reading taken as the stage opens.
                                        var poolsAtStageStart = ioPools?.Snapshot();
                                        // A leaf QUEUED behind a write lane that is still granting slots to others is waiting
                                        // its turn, not stuck: credit the watchdog for exactly that (#1198).
                                        var queueCredit = QueueWaitCredit(ioPools, budget);

                                        var drainProgress = new Subject<string>();
                                        return drainProgress
                                            // Every removal is progress the caller is told about.
                                            .Do(removed => requestProgress.OnNext($"removed {removed}"))
                                            .Select(_ => (IReadOnlyList<string>?)null)
                                            .MergeInline(queueCredit)
                                            .Select(_ => (IReadOnlyList<string>?)null)
                                            .MergeInline(DeleteSubtreeUntilDrained(
                                                    meshHub, issuingHub, storage, path, collected.ToDelete,
                                                    capturedRequest, executionContext,
                                                    recentlyDeleted, logger, collectedMessages,
                                                    deletedProgress, drainProgress, absenceProbeBudget,
                                                    sealLease?.SealId,
                                                    // The incarnation the delete read (#6856): only
                                                    // that node may be removed, never one created
                                                    // in its place since.
                                                    rootNode.CreatedDate == default ? null : rootNode.CreatedDate)
                                                .Select(d => (IReadOnlyList<string>?)d))
                                            .TimeoutAtStage(budget, () =>
                                            {
                                                var done = SnapshotProgress();
                                                // 🚨 WHICH PATHS THE DRAIN IS STUCK ON (#1198). The
                                                // count of what SUCCEEDED does not identify what
                                                // failed, and the shared `[DeleteNode] timeout` line
                                                // prints an `unanswered=` field that only the
                                                // pre-flight stage ever filled — so a commit-stage
                                                // timeout rendered `unanswered=-`, which does not mean
                                                // "not measured", it reads as "nothing is outstanding".
                                                // Measured on memex-cloud 2026-09-14T08:45:38Z:
                                                // `stage=commit partial-deleted=3 unanswered=-` for
                                                // 'Hosting/TriageStatus' — three removed, the rest
                                                // stuck, and the field that exists to name them said
                                                // there were none. The plan and the progress are both
                                                // in hand here; the difference is the answer.
                                                //
                                                // Stated as "planned but not yet recorded removed"
                                                // rather than "remaining", because a drain can remove
                                                // MORE than it planned (a resurrected child; see the
                                                // no-progress note above), so this set is the paths
                                                // the PLAN still owes — never a claim about what else
                                                // storage may hold.
                                                var stuck = collected.ToDelete
                                                    .Except(done, StringComparer.OrdinalIgnoreCase)
                                                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                                                    .ToArray();
                                                // 🚨 WAS THE DRAIN STUCK, OR WAS IT NEVER ADMITTED?
                                                // (#1198, the last item this issue stayed open on.)
                                                // "Made no progress" has two causes that the
                                                // watchdog cannot tell apart on its own: the store
                                                // took the call and went silent, or the next leaf
                                                // removal never got an I/O pool slot because
                                                // unrelated writes from every other partition were
                                                // ahead of it — the cap-1 `pg:{provider}` write
                                                // pool is ONE process-wide gate, not one per
                                                // partition. Those call for opposite responses and
                                                // the line named neither, which is why the
                                                // 2026-09-06 `0 of 1 planned` and 2026-09-14
                                                // `3 of 9 planned` occurrences were both
                                                // undecidable from the report they produced.
                                                //
                                                // The reading is free here — IoPoolRegistry is
                                                // mesh-scoped and every counter is lock-free — and
                                                // its two answers are not symmetric. Nothing queued
                                                // at the end AND nothing admitted during the stage
                                                // waiting a second rules out THE POOL GATES: no cap
                                                // held this drain up. It does not say where the
                                                // drain WAS stuck, only where it was not. The other
                                                // answer is a lead, so the sentence says "had work
                                                // queued", never "caused".
                                                var queueing = IoPoolQueueReport.Describe(
                                                    ioPools, poolsAtStageStart);
                                                var ex = DeleteStageTimeout(
                                                    DeleteStage.Commit,
                                                    $"the bottom-up delete of '{path}' made no progress for "
                                                    + $"{budget.TotalSeconds:0}s — {done.Count} of "
                                                    + $"{collected.ToDelete.Count} planned path(s) removed "
                                                    + "from storage so far"
                                                    + (stuck.Length == 0
                                                        ? ", and every planned path is already removed"
                                                        : $"; still owed by the plan: {string.Join(", ", stuck.Take(10))}"
                                                          + (stuck.Length > 10
                                                              ? $" (+{stuck.Length - 10} more)"
                                                              : string.Empty))
                                                    + $". At the timeout: {queueing}");
                                                // Carry the REAL progress: the timeout discards the fan-out's
                                                // own bookkeeping, and reporting 0 here is what made #1198 look
                                                // like a pre-commit failure.
                                                ex.Data[DeletedPathsDataKey] = done;
                                                ex.Data[DeleteUnansweredDataKey] = (IReadOnlyList<string>)stuck;
                                                return ex;
                                            })
                                            // Only the drain's own emission carries a result; the ticks are
                                            // timer resets. Take(1) then tears the merge down — the ticks
                                            // never complete on their own.
                                            .Where(d => d is not null)
                                            .Take(1)
                                            .Select(d => d!)
                                            // 5. Post-deletion side effects for the ROOT node — e.g.
                                            //    dropping the backing partition store when a
                                            //    partition-owning Space root is deleted. The subtree
                                            //    is already gone, so a handler failure can't
                                            //    un-delete anything: it lands as a Warning on the
                                            //    activity and the response stays Ok.
                                            // Handlers resolved BEFORE the cascade (see
                                            // ResolvePostDeletionHandlers): by here the root's own
                                            // hub is gone and its scope closed, so resolving now
                                            // throws instead of running them.
                                            .SelectMany(deletedPaths =>
                                                RunPostDeletionHandlersObs(
                                                        postDeletionHandlers, rootNode, capturedRequest.DeletedBy, logger, collectedMessages)
                                                    .Select(_ => deletedPaths))
                                            // 🚨 The owner's seal is released — and the release ACKNOWLEDGED —
                                            // BEFORE the success response (#6856). The owner's row guard is
                                            // held by another hub, so posting the release and answering at
                                            // once let a caller that recreates the path immediately reach
                                            // that guard first and be refused as "being deleted".
                                            .SelectMany(deletedPaths => sealLease is null
                                                ? Observable.Return(deletedPaths)
                                                : ReleaseOwnerSeal(sealLease, issuingHub, path,
                                                        SnapshotProgress().Contains(path, StringComparer.OrdinalIgnoreCase),
                                                        request.AccessContext, budget, logger, recentlyDeleted)
                                                    .Select(_ => deletedPaths))
                                            // 🚨 LAST, after the seal release (whose Committed outcome
                                            // tombstones the root once more): a path the delete marked that
                                            // a read-only provider still serves keeps no tombstone (#9095).
                                            .SelectMany(deletedPaths => WithdrawTombstonesStillServed(
                                                    storage, recentlyDeleted,
                                                    collected.ToDelete.Concat(deletedPaths).Append(path)
                                                        .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
                                                    meshHub.JsonSerializerOptions, logger)
                                                .Select(_ => deletedPaths))
                                            .Do(deletedPaths =>
                                            {
                                                var messages = collectedMessages.ToImmutable();
                                                var okLog = baseActivity.Append(messages) with
                                                {
                                                    AffectedPaths = deletedPaths.ToImmutableList(),
                                                    End = DateTime.UtcNow,
                                                    Status = messages.Any(m => m.LogLevel >= LogLevel.Warning)
                                                        ? ActivityStatus.Warning
                                                        : ActivityStatus.Succeeded
                                                };

                                                logger.LogInformation(
                                                    "[DeleteNode] succeeded path={Path} count={Count} warnings={Warnings} by={DeletedBy}",
                                                    path, deletedPaths.Count,
                                                    messages.Count(m => m.LogLevel >= LogLevel.Warning),
                                                    capturedRequest.DeletedBy ?? "system");

                                                // MeshChangeEvent.Deleted is published per-path inside
                                                // FanOutDeleteSubtree's storage.DeleteAndPublish — once
                                                // per leaf, immediately after its commit. The previous
                                                // shape published from here AFTER all deletes completed,
                                                // which (a) delayed subscribers' invalidation until the
                                                // slowest leaf finished, and (b) duplicated per-leaf
                                                // publishes that already happened during descendant
                                                // re-entries through this same handler.

                                                // 🚨 ResponseFor(request) — NOT a hand-rolled
                                                // WithTarget(request.Sender)+WithProperty(RequestId).
                                                // Both set the same target + request-id correlation,
                                                // but ResponseFor ALSO auto-propagates the request's
                                                // AccessContext. This post runs deep inside the fan-out
                                                // .Do/.SelectMany continuation, on the workspace
                                                // emission scheduler where the ambient AsyncLocal
                                                // AccessContext is WIPED (the same reason the handler
                                                // captures senderUserId at entry). Without the
                                                // propagated context the fail-closed PostPipeline DROPS
                                                // this success response — the caller then never gets a
                                                // reply and its DeleteNodeRequest times out at 60s even
                                                // though the delete SUCCEEDED ("DeleteNodeResponse posted
                                                // with no AccessContext" → "[STALE-CALLBACK]
                                                // DeleteNodeRequest > 30000ms" → the delete wedges).
                                                // PostFailed already uses ResponseFor, so failure
                                                // responses were fine — only success wedged.
                                                // 🚨 RELEASE THE SUBTREE-DELETION GUARD BEFORE THE SUCCESS
                                                // RESPONSE — the response IS the "torn down" signal, so a
                                                // caller that recreates the same path the moment it lands
                                                // (delete → recreate is ordinary usage; see
                                                // WorkspaceCacheEvictionTest.NewSubscriber_AfterRecreate_
                                                // GetsFreshSnapshot) must not be refused by the guard.
                                                //
                                                // Observable.Using alone CANNOT give that ordering: Rx
                                                // disposes the resource only when the subscription is torn
                                                // down, which happens AFTER OnCompleted has propagated
                                                // downstream — so the scope outlived the response by ~5 ms
                                                // (measured), and every write in that window was refused
                                                // with "the subtree '…' is currently being deleted".
                                                //
                                                // That window was always there; it was MASKED because the
                                                // whole delete used to run inline on the per-node hub's
                                                // TURN, so the caller's follow-up create was queued behind
                                                // it and could never interleave. The moment the permission
                                                // decision hops off the fold's gate (#899,
                                                // TakeDecisionOutsideGate) the pipeline leaves the turn and
                                                // the race is real and near-certain — the accidental
                                                // serialisation is gone. Fixing the ORDERING is the root
                                                // cause; keeping the pipeline pinned to the turn would only
                                                // restore the accident.
                                                //
                                                // Everything the guard protects (plan, commit, drain,
                                                // post-deletion handlers) has completed above. The
                                                // enclosing Observable.Using stays as the safety net for
                                                // the error / timeout / unsubscribe paths, and
                                                // SubtreeDeletionScope.Dispose is Interlocked-idempotent,
                                                // so this early release plus the Using's release is one
                                                // decrement, never two.
                                                subtreeScope.Dispose();

                                                meshHub.Post(
                                                    DeleteNodeResponse.Ok() with { Log = okLog },
                                                    o => o.ResponseFor(request));
                                            })
                                            .Select(_ => System.Reactive.Unit.Default);
                                        });
                                    }));
                            });
                            });
                    });
            })
            // The operation has answered (or is about to, from the error arm) — no more progress.
            .Finally(progressRelay.Dispose)
            .Subscribe(
                _ => { },
                ex =>
                {
                    var isTimeout = ex is TimeoutException;
                    // 🚨 BOTH SOURCES, UNION'd — neither one alone can be trusted to be complete
                    // (#1198).
                    //
                    // `ex.Data[DeletedPathsDataKey]` is written by SEVERAL sites, and they are fed by the
                    // same set of real removals: the commit stage's own TimeoutAtStage arm and the
                    // drain-pass fold read `SnapshotProgress()` directly, the max-pass branch writes
                    // the drain fold's accumulated total, and `HierarchicalPathDeletion` attaches its
                    // OWN builder — which is appended in a `.Do(...)` on the same `deleteOne` emission
                    // `RecordDeleted` appends from. Every one of them spells the key through
                    // DeletedPathsDataKey (= HierarchicalPathDeletion.DeletedPathsDataKey), and
                    // ExceptionDataKeysAreNeverLiteralsGuard holds it that way (#7348).
                    //
                    // So neither side is provably a SUPERSET of the other: two builders fed off one
                    // emission with no ordering between them means an in-flight removal can be in
                    // either and not yet the other. Hence the union rather than a preference.
                    //
                    // What `ex.Data` CAN be is absent entirely. A terminal raised by a plain
                    // `.Timeout(...)` that is not one of the six stages — `ConfirmDescendantGone`'s
                    // absence probe, a leaf's own re-entrant NestedTimeout surfacing through this
                    // handler, i.e. exactly the `stage=unattributed` case — carries no `Data` at all,
                    // and reading `partial` off it alone printed `partial-deleted=0`. That zero is NOT
                    // A MEASUREMENT: it is "not measured" wearing the same rendering as "none", which
                    // is the defect class the `unanswered=` comment below spells out for its own
                    // field, and the ORIGINAL #1198 occurrence is an instance of it — a bare
                    // `System.TimeoutException: The operation has timed out.` reported over a subtree
                    // whose real progress this closure knew.
                    //
                    // Reading the accumulator too closes it for EVERY terminal, not just for the ones
                    // that stamped: a torn subtree is reported as torn whatever raised the fault. The
                    // union costs nothing and cannot under-report either side.
                    var recordedProgress = SnapshotProgress();
                    var stampedProgress = ex.Data[DeletedPathsDataKey] as IReadOnlyList<string>
                        ?? Array.Empty<string>();
                    var partial = stampedProgress.Count == 0
                        ? recordedProgress
                        : recordedProgress.Count == 0
                            ? stampedProgress
                            : (IReadOnlyList<string>)stampedProgress
                                .Concat(recordedProgress)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToArray();
                    // Which of the pipeline's six bounded stages ran out of time. Unset means the
                    // exception came from somewhere that is not one of them (a nested Timeout — e.g.
                    // a leaf's own ValidateDeleteRequest read — surfacing through this handler).
                    // 🚨 The STORE refused the root's compare-and-delete (#6856): a row newer than the
                    // version the owner confirmed was written after that check. The same Conflict the
                    // owner's own refusal answers — the deleter re-reads and decides again. What the
                    // cascade removed before reaching the root (a recursive delete removes children
                    // first) is named, because it is not restored.
                    if (ex is DeleteVersionConflictException conflict)
                    {
                        var removedFirst = partial
                            .Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
                            .ToImmutableList();
                        logger.LogInformation(
                            "[DeleteNode] version-conflict-at-store path={Path} expected={Expected} stored={Stored} "
                            + "descendants-removed={Removed} — the root row was not deleted",
                            path, conflict.ExpectedVersion, conflict.StoredVersion, removedFirst.Count);
                        // The delete pass tombstoned the root BEFORE its commit ("delete wins"),
                        // and the commit was refused: the row lives on at StoredVersion. Left as it
                        // is, the tombstone keeps the surviving node "gone for good" for its whole
                        // TTL and every save to it is refused as NotFound — unless a change
                        // notification for the newer row happens to arrive AFTER the mark, which a
                        // write from another process need not do. Superseding at the stored
                        // version is the fact itself: a durable row exists there. Descendant
                        // tombstones stay — those rows really were removed.
                        recentlyDeleted?.Supersede(path, conflict.StoredVersion);
                        // Nothing removed ⇒ the same sentence (and key) as the owner's refusal.
                        // Descendants already removed ⇒ "nothing was deleted" would be false, so the
                        // sentence says only the ROOT was kept and the partial note below names the rest.
                        var conflictMsg = removedFirst.Count == 0
                            ? $"Did not delete '{path}': it changed since it was read "
                              + $"(expected version {conflict.ExpectedVersion}, found {conflict.StoredVersion}). "
                              + "Nothing was deleted; re-read the node and decide again."
                            : $"Did not delete '{path}': it changed since it was read "
                              + $"(expected version {conflict.ExpectedVersion}, found {conflict.StoredVersion}). "
                              + "The node itself was kept; re-read it and decide again.";
                        var conflictLog = collectedMessages.ToImmutable().Add(
                            new LogMessage(conflictMsg, LogLevel.Warning)
                                .WithKey(removedFirst.Count == 0
                                        ? "activity.delete.versionConflict"
                                        : "activity.delete.versionConflictRootKept",
                                    ("path", path),
                                    ("expected", conflict.ExpectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                                    ("actual", conflict.StoredVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                        var tornNote = removedFirst.Count > 0
                            ? $"{removedFirst.Count} node(s) under '{path}' were already removed before this failure, "
                              + "so the subtree is partially deleted; the delete is idempotent - retrying it is "
                              + "meaningful and removes what is left."
                            : null;
                        if (tornNote is not null)
                            conflictLog = conflictLog.Add(new LogMessage(tornNote, LogLevel.Warning)
                                .WithKey("activity.delete.partialRetriable",
                                    ("path", path), ("count", removedFirst.Count)));
                        PostFailed(tornNote is null ? conflictMsg : $"{conflictMsg} {tornNote}",
                            NodeDeletionRejectionReason.Conflict, conflictLog,
                            removedFirst.IsEmpty ? ImmutableList.Create(path) : removedFirst,
                            removedFirst.Count);
                        return;
                    }
                    var stage = ex.Data[DeleteStageDataKey] as string ?? "unattributed";
                    // A stage's own deadline decided this delete's verdict: a timeout terminal.
                    if (ex is TimeoutException && ex.Data.Contains(DeleteStageDataKey))
                        reportDeleteStageTimeout(new TimeoutTerminal(
                            TimeoutTerminalKinds.DeleteStage, path, ex.Message));
                    var unanswered = ex.Data[DeleteUnansweredDataKey] as IReadOnlyList<string>
                        ?? Array.Empty<string>();
                    // "Node not found" pulled from the inner DeliveryFailureException —
                    // when the subscribe call hits a non-existent owner address the
                    // sync stream surfaces "No node found at '<path>'". Normalise to
                    // a NodeNotFound rejection with a "not found" phrase callers can
                    // match (Should().WithMessage("*not found*")).
                    var isNotFound = ex.Message.IndexOf("No node found", StringComparison.OrdinalIgnoreCase) >= 0
                        || ex.Message.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0;
                    // Map DeliveryFailureException by ErrorType — a forwarded RLS denial
                    // surfaces as DeliveryFailureException(Unauthorized) and would
                    // otherwise fall through to Unknown, hiding the access-denied
                    // signal from callers.
                    var dfxReason = ex is DeliveryFailureException dfx
                        ? dfx.Failure?.ErrorType switch
                        {
                            ErrorType.Unauthorized => (NodeDeletionRejectionReason?)NodeDeletionRejectionReason.Unauthorized,
                            ErrorType.NotFound => NodeDeletionRejectionReason.NodeNotFound,
                            _ => null,
                        }
                        : null;
                    // 🚨 Name the real condition (issue #1128): a permission denial is an
                    // EXPECTED outcome, never an "unexpected" fail-level event. When it
                    // arrives here with NOTHING deleted it is a plain Warning; when nodes
                    // were already deleted before the denial, the subtree is left torn —
                    // that partial mutation stays a LOUD error until the day it can no
                    // longer happen (the commit now runs under the system identity after
                    // up-front authorization, so this leg is a canary, not a code path).
                    // A cascade leaf's own verdict (#6351), when the fault is a leaf that refused.
                    // Unknown says nothing, so it is treated as absent and the type-based mapping
                    // below decides, exactly as before.
                    var leafReason = ex.Data[CascadeLeafRejectionDataKey] is NodeDeletionRejectionReason lr
                                     && lr != NodeDeletionRejectionReason.Unknown
                        ? (NodeDeletionRejectionReason?)lr
                        : null;
                    var isUnauthorized = (dfxReason ?? leafReason) == NodeDeletionRejectionReason.Unauthorized;
                    // 🚨 A CANCELLATION IS NOT A FAULT — and with nothing deleted it is not even an
                    // inconsistency (#2182). The delete pipeline composes under tokens that fire on
                    // ordinary teardown (a cleaned-up parent partition cascading into its `_Access`
                    // satellites, grain/hub deactivation, host shutdown), and `[DeleteNode]
                    // unexpected … partial-deleted=0` said "unexpected" about a state that is
                    // neither unexpected nor a state: the node was never touched. The word that has
                    // to stay LOUD is a torn subtree, and that is the branch below — a delete that
                    // was cancelled AFTER removing nodes really did leave the tree half-gone.
                    // A timeout is a different condition and keeps its own branch and its Error.
                    var isCancelled = !isTimeout && CancellationClassifier.IsCooperativeCancellation(ex);
                    // 🚨 TEARDOWN IS NOT A VERDICT — the delete's half of the rule
                    // HandleValidateDeleteRequest follows. A cascade LEAF runs this handler on its
                    // own per-node hub, and several stages resolve from that hub after a storage
                    // read (post-deletion handlers, the access-rule gate, the permission fold, the
                    // validators). A recycle that disposes the hub in between faulted the leg with
                    // "Unexpected error: Instances cannot be resolved …" and refused the whole
                    // recursive delete. With NOTHING removed, the honest answer is the transient
                    // ShuttingDown the commit re-asks on (RideOutRecyclingLeaf), carried by the mesh
                    // hub because this one may no longer be able to post. Once anything was removed
                    // it is a torn state and keeps its loud branch below.
                    if (partial.Count == 0 && !isTimeout && !isCancelled && !isUnauthorized
                        && IsTeardownOfThisHub(hub, ex))
                    {
                        logger.LogInformation(
                            "[DeleteNode] {Path}: this activation was disposed mid-delete ({Error}) with "
                            + "nothing removed — answering ShuttingDown so the caller re-asks the fresh "
                            + "activation; this is not a verdict about the delete",
                            path, ex.GetType().Name);
                        AnswerFromLiveOrParent(hub, meshHub, request, new DeliveryFailure(request)
                        {
                            ErrorType = ErrorType.ShuttingDown,
                            Message = ShutdownNack.RetryForTheAuthoritativeAnswer(
                                hub.Address,
                                $"{ShutdownNack.FormatActivationTag(hub)}, {ex.GetType().Name}",
                                $"cannot finish DeleteNodeRequest for '{path}'")
                        }, logger);
                        return;
                    }
                    if (isUnauthorized && partial.Count > 0)
                        logger.LogError(ex,
                            "[DeleteNode] permission-denied MID-COMMIT path={Path} — {Partial} node(s) were "
                            + "already deleted before the denial; the subtree is left partially deleted",
                            path, partial.Count);
                    else if (isUnauthorized)
                        logger.LogWarning(
                            "[DeleteNode] permission-denied path={Path}: {Reason}", path, ex.Message);
                    else if (isTimeout)
                        // 🚨 stage= is the whole point of issue #1198: six stages share one budget,
                        // and only two of them can leave the subtree untouched. unanswered= names
                        // what that stage is STILL WAITING ON, and stage= is what says in whose
                        // vocabulary to read it:
                        //   stage=pre-validate-descendants ⇒ the descendant hubs that went silent.
                        //     That stage waits for EVERY descendant under a single timeout, so one
                        //     wedged per-node hub stops the whole delete and used to do it anonymously.
                        //   stage=commit ⇒ the planned paths not yet recorded as removed — the drain
                        //     stalled and these are what it still owes.
                        // 🚨 BOTH must fill it, or the field lies rather than abstains. Until #1198's
                        // commit arm landed, only the pre-flight stage set it, so a commit-stage
                        // timeout printed `unanswered=-` — and `-` is the SAME rendering this line
                        // uses for "there is nothing outstanding". Measured on memex-cloud
                        // 2026-09-14T08:45:38Z: `stage=commit partial-deleted=3 unanswered=-`, which
                        // told the operator the drain owed nothing while it was stuck on the rest of
                        // the subtree. A field that renders "not measured" identically to "none" is
                        // the defect this issue is now a spec for.
                        logger.LogError(ex,
                            "[DeleteNode] timeout path={Path} stage={Stage} partial-deleted={Partial} "
                            + "unanswered={Unanswered}",
                            path, stage, partial.Count,
                            unanswered.Count == 0
                                ? "-"
                                : string.Join(", ", unanswered.Take(20))
                                  + (unanswered.Count > 20 ? $" (+{unanswered.Count - 20} more)" : ""));
                    else if (isCancelled && partial.Count > 0)
                        // Cancelled MID-COMMIT: nodes are already gone and the rest never will be.
                        // That IS an inconsistency and stays a loud error, naming what was removed.
                        logger.LogError(ex,
                            "[DeleteNode] CANCELLED MID-COMMIT path={Path} — {Partial} node(s) were already "
                            + "deleted before the cancellation; the subtree is left partially deleted",
                            path, partial.Count);
                    else if (isCancelled)
                        logger.LogDebug(ex,
                            "[DeleteNode] cancelled path={Path} — {Cancellation}, partial-deleted=0. The "
                            + "operation was aborted before any node was removed, so nothing is inconsistent.",
                            path, CancellationClassifier.Describe(ex));
                    else
                        // 🚨 A NOT-FOUND THAT MUTATED NOTHING IS NOT AN ERROR (#1422). Every other
                        // pair in this chain already tests `partial.Count` and this branch never
                        // did: unauthorized is Error only once nodes were already removed (#1128),
                        // and cancelled likewise (#2182) -- both on the reasoning that what has to
                        // stay LOUD is a TORN SUBTREE. A delete whose target was already gone tore
                        // nothing, and the commonest way to reach it is a cascade racing a
                        // concurrent delete of the same satellites. Reported at Error it minted a
                        // ticket and, through a shared fingerprint, kept REOPENING a fixed one:
                        // #1422 was closed on its own subject twice and reopened twice by these
                        // lines. `unexpected` keeps Error whatever the count -- it is by definition
                        // a state nobody classified, and that is exactly when loud is right.
                        logger.Log(
                            DeleteFailureLevel(isNotFound, partial.Count), ex,
                            "[DeleteNode] {Kind} path={Path} partial-deleted={Partial}",
                            isNotFound ? "not-found" : "unexpected", path, partial.Count);
                    // Say "cancelled", never "Unexpected error" — this string is what a user, an
                    // agent or a test reads, and retrying a cancelled delete is meaningful in a way
                    // retrying an "unexpected error" is not. One local so the ACTIVITY LOG and the
                    // response carry the same sentence; "A task was canceled." is no more readable
                    // in the activity a user opens than it was in the pod log (#2182).
                    var cancelledMessage = partial.Count > 0
                        ? $"Delete of '{path}' was cancelled after removing {partial.Count} node(s) — "
                          + "the subtree is left partially deleted."
                        : $"Delete of '{path}' was cancelled before any node was removed.";
                    // Keyed per BRANCH, not once over the ternary: "not found" and "cancelled" are
                    // sentences this code OWNS and can translate, while `ex.Message` is upstream text
                    // no catalog can carry — so that arm stays unkeyed and renders its English exactly
                    // as before (#3236). notFoundAtPath is its own key rather than
                    // activity.delete.notFound because this arm deliberately carries the RESPONSE's
                    // wording (the quoted path, just below), and a key's English must match the
                    // fallback stored beside it.
                    var failMsg = isNotFound
                        ? new LogMessage($"Node not found at path '{path}'", LogLevel.Error)
                            .WithKey("activity.delete.notFoundAtPath", ("path", path))
                        : isCancelled
                            ? new LogMessage(cancelledMessage, LogLevel.Error)
                                .WithKey(
                                    partial.Count > 0
                                        ? "activity.delete.cancelledPartial"
                                        : "activity.delete.cancelled",
                                    ("path", path), ("count", partial.Count))
                            : new LogMessage(ex.Message, LogLevel.Error);
                    var failMsgs = collectedMessages.ToImmutable().Add(failMsg);
                    // A delete that failed AFTER removing nodes has left a torn subtree. The caller is told so
                    // in so many words, with the one fact it needs next: the delete is idempotent, so asking
                    // again is meaningful and removes the rest (#6351).
                    // A permission denial is a DECISION, and asking again changes nothing (#6351), so it
                    // carries no retry advice; its torn state is still counted on the response
                    // (RemovedBeforeFailure) and logged loudly above as MID-COMMIT.
                    var tornSubtreeNote = partial.Count > 0 && !isUnauthorized
                        ? $" {partial.Count} node(s) under '{path}' were already removed before this failure, "
                          + "so the subtree is partially deleted; the delete is idempotent - retrying it is "
                          + "meaningful and removes what is left."
                        : string.Empty;
                    // 🚨 EVERY torn failure says so — not only a timeout and a leaf that answered
                    // Unavailable (#8993). Until this, a failure classified `unexpected` (a leaf's own
                    // refusal, a drain that never emptied), a mid-cascade not-found and a mid-commit
                    // denial removed nodes and answered without a word about it: the activity carried
                    // no partialRetriable record, the response text named only the last fault, and an
                    // InvalidOperationException mapped to ValidationFailed — which IMeshService.DeleteNode
                    // turns into an "access denied" exception. The subtree was left half-deleted with
                    // nothing telling its caller to finish it. (A denial is the one exception, above.) A bottom-up delete removes the root
                    // LAST, so a torn subtree always still has its root, and the delete is idempotent:
                    // the record below plus RemovedBeforeFailure is the resumable state.
                    if (tornSubtreeNote.Length > 0)
                        failMsgs = failMsgs.Add(
                            new LogMessage(tornSubtreeNote.Trim(), LogLevel.Warning)
                                .WithKey("activity.delete.partialRetriable",
                                    ("path", path), ("count", partial.Count)));
                    var classifiedReason = isTimeout || isCancelled
                        // 🚨 A stage that ran out of time DECIDED nothing — it is an
                        // availability failure, and Unknown said neither that nor anything
                        // else (#1198). Same vocabulary as NodeRejectionReason.Unavailable and
                        // CompilationStatus.Unavailable: fail-closed, but stop implying the
                        // content was judged. A cancellation decided nothing either (#2182).
                        ? NodeDeletionRejectionReason.Unavailable
                        : (dfxReason
                            ?? leafReason
                            ?? (isNotFound
                                ? NodeDeletionRejectionReason.NodeNotFound
                                : (ex is InvalidOperationException
                                    ? NodeDeletionRejectionReason.ValidationFailed
                                    : NodeDeletionRejectionReason.Unknown)));
                    PostFailed(
                        (isTimeout
                            // The stage detail rides along so the CALLER sees it too — the response
                            // is what a user, an agent or a test reads, and "exceeded 30s" alone is
                            // exactly as unreadable there as it was in the log.
                            ? $"Delete of '{path}' exceeded {budget.TotalSeconds:0}s timeout "
                              + $"in stage '{stage}': {ex.Message}"
                            : (isCancelled
                                ? cancelledMessage
                                : (isNotFound
                                    ? $"Node not found at path '{path}'"
                                    : (isUnauthorized || leafReason is not null
                                        // Already legible ("Access denied: user 'x' lacks Delete
                                        // permission on 'y'"; "Delete failed for 'x': …" naming a
                                        // leaf's own classified refusal) — no "Unexpected error:"
                                        // prefix, which would misdescribe a classified outcome.
                                        ? ex.Message
                                        : $"Unexpected error: {ex.Message}")))) + tornSubtreeNote,
                        TornDeleteRejectionReason(classifiedReason, partial.Count),
                        failMsgs,
                        partial.ToImmutableList(),
                        partial.Count);
                });

        return request.Processed();
    }

    /// <summary>
    /// Phase 1 — enumerate the paths to delete, AUTHORITATIVELY from storage via
    /// <see cref="IStorageAdapter.ListDescendantPaths"/>. **Paths only** — no
    /// content is loaded; validators that need a live node use
    /// <c>workspace.GetMeshNodeStream(path)</c> downstream.
    ///
    /// <para>🚨 The plan must NOT come from the catalog query (<c>IMeshService.Query</c>):
    /// that index is eventually consistent — stale after writes per
    /// <c>Doc/Architecture/CqrsAndContentAccess.md</c> — and planning off it let
    /// dozens of live descendants survive a "successful" recursive delete
    /// (issue #839: 32/~90 and 68 survivors on 2026-08-05/06). Storage enumeration
    /// needs no RLS exemption either — it is infrastructure below the security
    /// layer, and the handler already gated the operation on the caller's Delete
    /// permission at the root (Phase 2); per-leaf checks fire at each descendant's
    /// own hub via the recursive DeleteNodeRequest fan-out.</para>
    ///
    /// <para>The enumeration is strict descendants (root excluded) so the
    /// bottom-up fan-out in <see cref="HierarchicalPathDeletion.DeleteSubtree"/>
    /// terminates at the root rather than re-entering through it. The root path
    /// is added to the returned set afterwards so it is deleted last (when it
    /// becomes a leaf).</para>
    ///
    /// <para><c>HasUnlistedChildren</c> counts DIRECT children only (one extra
    /// path segment) — the pre-existing non-recursive contract. Deeper satellite
    /// descendants under node-less segments (<c>{path}/_Thread/{id}</c>) never
    /// blocked a non-recursive delete and still don't.</para>
    /// </summary>
    private static IObservable<(bool RootExists, ImmutableHashSet<string> ToDelete, bool HasUnlistedChildren)>
        CollectPathsForDelete(
            IMessageHub hub,
            string path,
            bool recursive,
            bool keepDescendants,
            TimeSpan timeout,
            ILogger logger)
    {
        var storage = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var empty = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase);

        if (keepDescendants)
            // Row-only (DeleteNodeRequest.KeepDescendants): the plan is the root and nothing else,
            // and the has-children refusal does not apply — so nothing under it is enumerated (#6751).
            return Observable.Return((RootExists: true, empty.Add(path), HasUnlistedChildren: false));

        if (!recursive)
        {
            // Non-recursive: only delete the root if it has no DIRECT children.
            return storage.ListDescendantPaths(path)
                .Take(1)
                .Select(descendants => (
                    RootExists: true,
                    empty.Add(path),
                    descendants.Any(d => IsDirectChildOf(d, path))))
                .TimeoutAtStage(timeout, () => DeleteStageTimeout(
                    DeleteStage.CollectPaths,
                    $"the storage enumeration of children under '{path}' did not answer within "
                    + $"{timeout.TotalSeconds:0}s"));
        }

        return storage.ListDescendantPaths(path)
            .Take(1)
            .Select(descendants =>
            {
                var set = empty
                    .Union(descendants.Where(p => !string.IsNullOrEmpty(p)))
                    .Add(path);
                logger.LogDebug("[DeleteNode] collected path={Path} total={Count}", path, set.Count);
                return (RootExists: true, set, false);
            })
            .TimeoutAtStage(timeout, () => DeleteStageTimeout(
                DeleteStage.CollectPaths,
                $"the storage enumeration of the subtree under '{path}' did not answer within "
                + $"{timeout.TotalSeconds:0}s"));
    }

    /// <summary>
    /// The rejection reason a failed delete answers once <paramref name="removedBeforeFailure"/> nodes
    /// had already left storage (#8993). A torn subtree is not a validation verdict: an
    /// <see cref="InvalidOperationException"/> that reached the error arm used to answer
    /// <see cref="NodeDeletionRejectionReason.ValidationFailed"/>, which <c>IMeshService.DeleteNode</c>
    /// surfaces as an access-denied exception, and <see cref="NodeDeletionRejectionReason.Unknown"/>
    /// says nothing. Both become <see cref="NodeDeletionRejectionReason.ChildDeletionFailed"/> — part
    /// of the subtree could not be deleted, so the parent (removed last) was kept. Every other
    /// classified reason (a denial, an availability failure, a mid-cascade not-found, a leaf's own
    /// verdict) is a fact about the cause and is kept as it is.
    /// </summary>
    /// <param name="classified">The reason the failure classified to on its own.</param>
    /// <param name="removedBeforeFailure">How many nodes the operation removed before it failed.</param>
    internal static NodeDeletionRejectionReason TornDeleteRejectionReason(
        NodeDeletionRejectionReason classified, int removedBeforeFailure)
        => removedBeforeFailure > 0
           && classified is NodeDeletionRejectionReason.ValidationFailed or NodeDeletionRejectionReason.Unknown
            ? NodeDeletionRejectionReason.ChildDeletionFailed
            : classified;

    /// <summary>
    /// Why a row-only delete (<see cref="DeleteNodeRequest.KeepDescendants"/>) of
    /// <paramref name="rootNode"/> is refused, or <c>null</c> when it may proceed (#6751). It may
    /// proceed only for a NodeType definition row (<c>nodeType: NodeType</c>) and never together
    /// with <see cref="DeleteNodeRequest.Recursive"/>. Deliberately the strict node-type test, not
    /// a "carries type content" one: a <c>Space</c> partition ROOT can carry type content, and a
    /// row-only delete of it would run the partition-drop handler over a subtree the request asked
    /// to keep. For the same reason a partition root is refused even when it IS a NodeType row (a
    /// top-level type — <see cref="PartitionDefinition.IsPartitionRoot"/> is structural).
    /// </summary>
    /// <param name="path">The delete's target path.</param>
    /// <param name="rootNode">The target as read from storage.</param>
    /// <param name="request">The delete request.</param>
    internal static LogMessage? RowOnlyDeleteRefusal(string path, MeshNode rootNode, DeleteNodeRequest request)
    {
        if (!request.KeepDescendants)
            return null;
        if (request.Recursive)
            return new LogMessage(
                    $"Cannot delete '{path}': a delete cannot both remove the subtree (Recursive) and keep it "
                    + "(KeepDescendants). Nothing was deleted.", LogLevel.Error)
                .WithKey("activity.delete.keepDescendantsContradiction", ("path", path));
        // 🚨 A namespace-less, one-segment node is a partition ROOT whatever its NodeType
        // (PartitionDefinition.IsPartitionRoot) — a top-level NodeType row included. The
        // partition-drop post-deletion handler matches it STRUCTURALLY and would drop the very
        // store this request asked to keep, so the NodeType marker cannot admit it.
        if (PartitionDefinition.IsPartitionRoot(rootNode))
            return new LogMessage(
                    $"Cannot delete '{path}' alone (KeepDescendants): it is a partition root, and deleting it "
                    + "drops the partition's store with everything under it. Nothing was deleted.", LogLevel.Error)
                .WithKey("activity.delete.keepDescendantsPartitionRoot", ("path", path));
        if (string.Equals(rootNode.NodeType, MeshNode.NodeTypePath, StringComparison.OrdinalIgnoreCase))
            return null;
        var nodeType = rootNode.NodeType ?? string.Empty;
        return new LogMessage(
                $"Cannot delete '{path}' alone (KeepDescendants): only a NodeType definition may be removed "
                + $"without the nodes under it, and this node is of type '{nodeType}'. Nothing was deleted.",
                LogLevel.Error)
            .WithKey("activity.delete.keepDescendantsNotNodeType", ("path", path), ("nodeType", nodeType));
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is exactly one path segment below
    /// <paramref name="parent"/> (i.e. a direct child, not a deeper descendant).
    /// </summary>
    private static bool IsDirectChildOf(string candidate, string parent)
        => candidate.Length > parent.Length + 1
           && candidate[parent.Length] == '/'
           && candidate.StartsWith(parent, StringComparison.OrdinalIgnoreCase)
           && candidate.IndexOf('/', parent.Length + 1) < 0;

    /// <summary>
    /// Upper bound on enumerate → delete passes in <see cref="DeleteSubtreeUntilDrained"/>.
    /// Each pass beyond the first only runs when the post-pass storage enumeration found
    /// survivors (mid-flight creations from another process); a subtree that cannot be
    /// drained within this bound fails the operation LOUDLY instead of reporting success
    /// over live descendants.
    /// </summary>
    private const int MaxDeleteDrainPasses = 5;

    /// <summary>
    /// How many stage budgets of queue wait a commit may be credited in total. The credit is what keeps the
    /// no-progress watchdog honest about WHAT it measures, so it must also be bounded: a drain that is
    /// queued for longer than this still fails, naming the pools (IoPoolQueueReport).
    /// </summary>
    private const int QueueCreditBudgets = 4;

    /// <summary>
    /// For how many stage budgets a delete keeps waiting for earlier writes that are only queued (#10447).
    /// With the one budget that then still runs, the wait ends within three: 90 s at the default, inside the
    /// two minutes the importers give a whole delete, a bound that progress reports do not extend.
    /// </summary>
    private const int SettleCreditBudgets = 2;

    /// <summary>
    /// Ticks for the commit stage's no-progress watchdog while its work is QUEUED behind a write lane that is
    /// still moving (#1198). The watchdog measures the gap between this delete's own removals, but a leaf's
    /// removal ends in ONE write on a cap-1 pg:/sf: pool, and a write that is queued behind other writers
    /// cannot remove anything until its turn - the wait is not a stall.
    ///
    /// <para>A sample earns credit only when BOTH hold since the previous sample: some lane that holds queued
    /// work GRANTED slots (the lane is advancing, so whoever is queued is served in order), and NO cap-1 write
    /// lane that held work (in flight or waiting) stood still. The second condition is what ties the credit to
    /// this delete without attributing pool admissions to callers: a cap-1 lane admits one writer at a time,
    /// so a leaf that was ADMITTED and then hung holds its lane's only slot and that lane cannot admit anyone
    /// else. Whichever lane the leaf is in, the sample sees a lane with work that did not advance, and no
    /// unrelated advancing lane can reset the watchdog for it - an admitted stuck leaf still fails at one
    /// budget. The rule errs only toward the old behaviour: an unrelated lane that stalls denies credit, so a
    /// queued leaf may fail at one budget as it did before #1198.</para>
    ///
    /// <para>The registry's <see cref="SerialWriteLane"/>s are read too (MeshWeaver#7464): the Postgres
    /// backend writes each partition schema through one, so a delete leaf queued behind a write parked on a
    /// database lock waits in a lane that does not move. Such a lane knows whether its head is a delete, so a
    /// delete queued behind a write of another kind earns credit (EarnsQueueCredit), while a lane whose head
    /// is a delete that stood still still denies it.</para>
    ///
    /// <para>What it cannot see is a leaf stuck OUTSIDE every pool while the lanes advance for others. That
    /// is why total credit is capped at QueueCreditBudgets budgets: past it the watchdog fails as before,
    /// naming the pools (IoPoolQueueReport). Read-only: lock-free counters from IoPoolRegistry.Snapshot,
    /// which mints nothing.</para>
    /// </summary>
    private static IObservable<IReadOnlyList<string>?> QueueWaitCredit(IoPoolRegistry? ioPools, TimeSpan budget)
    {
        if (ioPools is null)
            return Observable.Never<IReadOnlyList<string>?>();

        var interval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMilliseconds(100).Ticks, budget.Ticks / 10));
        var ceiling = TimeSpan.FromTicks(budget.Ticks * QueueCreditBudgets);

        return Observable.Interval(interval)
            .Select(_ => WriteLaneAdmissions(ioPools))
            .Scan(
                (Previous: (ImmutableDictionary<string, WriteLaneState>?)null,
                 Current: ImmutableDictionary<string, WriteLaneState>.Empty),
                (acc, current) => (acc.Current, current))
            .Select(pair => pair.Previous is { } previous && EarnsQueueCredit(previous, pair.Current))
            .Scan(
                (Credited: TimeSpan.Zero, Tick: false),
                (acc, earned) => earned && acc.Credited + interval <= ceiling
                    ? (acc.Credited + interval, true)
                    : (acc.Credited, false))
            .Where(state => state.Tick)
            .Select(_ => (IReadOnlyList<string>?)null);
    }

    /// <summary>
    /// One write lane at one sample, as the queue credit reads it (MeshWeaver#7464).
    /// </summary>
    /// <param name="Admitted">Writes the lane has admitted so far (monotonic).</param>
    /// <param name="Busy">Whether it holds work, in flight or waiting.</param>
    /// <param name="Queued">Whether work is waiting on it.</param>
    /// <param name="HeadMayBeDelete">
    /// Whether the write in flight may be a delete. Always <c>true</c> for a cap-1 pool, whose
    /// leaves carry no kind; a <see cref="SerialWriteLane"/> knows.
    /// </param>
    /// <param name="WaitingDeletes">Deletes queued on the lane; 0 for a pool, which cannot tell.</param>
    internal readonly record struct WriteLaneState(
        long Admitted, bool Busy, bool Queued, bool HeadMayBeDelete, int WaitingDeletes);

    /// <summary>
    /// The write lanes as one point-in-time reading: the cap-1 pg:/sf: POOLS and the registry's
    /// <see cref="SerialWriteLane"/>s (the Postgres backend's per-schema lanes, MeshWeaver#7464), per
    /// lane the admissions so far, whether it holds work, whether work is queued on it, and — for a
    /// serial lane — whether its head is a delete and how many deletes wait.
    /// </summary>
    internal static ImmutableDictionary<string, WriteLaneState> WriteLaneAdmissions(
        IoPoolRegistry ioPools) =>
        ioPools.Snapshot()
            .Where(reading => reading.MaxConcurrency == 1
                              && (reading.Name.StartsWith(IoPoolNames.PostgresAdapterPrefix, StringComparison.Ordinal)
                                  || reading.Name.StartsWith(IoPoolNames.SnowflakeAdapterPrefix, StringComparison.Ordinal)))
            .Select(reading => (Key: "pool:" + reading.Name, State: new WriteLaneState(
                (long)reading.QueueWait.Samples,
                reading.InFlight > 0 || reading.Waiting > 0,
                reading.Waiting > 0,
                HeadMayBeDelete: true,
                WaitingDeletes: 0)))
            .Concat(ioPools.SerialLaneSnapshot()
                .Select(lane => (Key: "lane:" + lane.Name, State: new WriteLaneState(
                    lane.Admitted,
                    lane.InFlight > 0 || lane.Waiting > 0 || lane.AwaitingBudget,
                    // A turn waiting for a budget slot is QUEUED (on the budget), not executing: a
                    // saturated budget must not make a waiting delete read as a stalled executing one.
                    lane.Waiting > 0 || lane.AwaitingBudget,
                    lane.HeadIsDelete,
                    lane.WaitingDeletes + (lane.AwaitingDelete ? 1 : 0)))))
            .ToImmutableDictionary(entry => entry.Key, entry => entry.State, StringComparer.Ordinal);

    /// <summary>
    /// Whether the interval between two write-lane readings earns queue credit (see QueueWaitCredit).
    ///
    /// <para>It earns when no lane whose head MAY be a delete stood still while holding work, and
    /// either a lane with queued work advanced, or a delete is queued in a serial lane behind a write
    /// that is NOT a delete. The first is the #1198 rule. The second is MeshWeaver#7464: a
    /// <see cref="SerialWriteLane"/> parked on a database lock by another kind of write holds every
    /// delete queued behind it, and those deletes are waiting their turn, not stuck — while a lane
    /// whose head is a delete that stood still may be THIS delete's own admitted leaf hanging, so it
    /// still denies credit exactly as a cap-1 pool always has.</para>
    /// </summary>
    internal static bool EarnsQueueCredit(
        ImmutableDictionary<string, WriteLaneState> previous,
        ImmutableDictionary<string, WriteLaneState> current)
    {
        var advanced = false;
        var deleteWaitsBehindAnotherWrite = false;
        foreach (var (name, now) in current)
        {
            if (!previous.TryGetValue(name, out var was))
                continue;
            var moved = now.Admitted > was.Admitted;
            if (was.Busy && now.Busy && !moved && (was.HeadMayBeDelete || now.HeadMayBeDelete))
                return false;
            if (now.Queued && moved)
                advanced = true;
            if (now.WaitingDeletes > 0 && was.WaitingDeletes > 0 && !now.HeadMayBeDelete && !was.HeadMayBeDelete)
                deleteWaitsBehindAnotherWrite = true;
        }
        return advanced || deleteWaitsBehindAnotherWrite;
    }

    /// <summary>
    /// How often a running delete tells its caller it is still advancing (<see cref="RequestProgress"/>),
    /// at most. One report per interval in which something advanced — never one per leaf, so a
    /// 1,400-node cascade costs a handful of messages. Any value well inside the caller's
    /// <c>RequestTimeout</c> works; it only has to keep the caller's silence clock from reaching it
    /// while removals continue.
    /// </summary>
    private static readonly TimeSpan DeleteProgressReportInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Runs <see cref="FanOutDeleteSubtree"/> passes until storage VERIFIES the subtree is
    /// empty. After each pass the subtree is re-enumerated authoritatively
    /// (<see cref="IStorageAdapter.ListDescendantPaths"/>); survivors — nodes that appeared
    /// mid-flight, e.g. compile-watcher <c>Release</c> satellites written from another
    /// process — are tombstoned and deleted in a follow-up pass. Success is ONLY reported
    /// once an enumeration comes back empty; exhausting <see cref="MaxDeleteDrainPasses"/>
    /// with survivors still present fails the operation (issue #839: the previous shape
    /// reported success off a point-in-time plan and never looked back at storage).
    /// </summary>
    private static IObservable<IReadOnlyList<string>> DeleteSubtreeUntilDrained(
        IMessageHub meshHub,
        IMessageHub issuingHub,
        IStorageAdapter storage,
        string rootPath,
        ImmutableHashSet<string> plannedPaths,
        DeleteNodeRequest baseRequest,
        AccessContext? callerAccessContext,
        RecentlyDeletedRegistry? recentlyDeleted,
        ILogger logger,
        ImmutableList<LogMessage>.Builder collectedMessages,
        ImmutableList<string>.Builder deletedProgress,
        IObserver<string> progress,
        TimeSpan absenceProbeBudget,
        string? rootDeleteKey = null,
        DateTimeOffset? rootIncarnation = null)
        => RunDeletePass(
            meshHub, issuingHub, storage, rootPath, plannedPaths, baseRequest, callerAccessContext,
            recentlyDeleted, logger, collectedMessages, deletedProgress, progress,
            absenceProbeBudget, pass: 1, deletedSoFar: ImmutableList<string>.Empty, rootDeleteKey, rootIncarnation);

    private static IObservable<IReadOnlyList<string>> RunDeletePass(
        IMessageHub meshHub,
        IMessageHub issuingHub,
        IStorageAdapter storage,
        string rootPath,
        ImmutableHashSet<string> toDelete,
        DeleteNodeRequest baseRequest,
        AccessContext? callerAccessContext,
        RecentlyDeletedRegistry? recentlyDeleted,
        ILogger logger,
        ImmutableList<LogMessage>.Builder collectedMessages,
        ImmutableList<string>.Builder deletedProgress,
        IObserver<string> progress,
        TimeSpan absenceProbeBudget,
        int pass,
        ImmutableList<string> deletedSoFar,
        string? rootDeleteKey = null,
        DateTimeOffset? rootIncarnation = null)
    {
        // 🚨 "Delete wins" — tombstone every path of THIS pass BEFORE the fan-out.
        // FanOutDeleteSubtree ACTIVATES each leaf's per-node hub to process its own
        // delete, and that activation's save (the workspace sees the just-loaded node
        // as an "add") is exactly what resurrects the row. Marking here — before any
        // leaf hub is activated — guarantees the resurrecting save's guard already
        // sees the tombstone. Marking only on success (after the delete) lost a
        // check-before-mark race: the activation save checked ~14 ms before the mark
        // and slipped through.
        foreach (var dp in toDelete)
            recentlyDeleted?.MarkDeleted(dp);
        recentlyDeleted?.MarkDeleted(rootPath);

        return FanOutDeleteSubtree(
                meshHub, issuingHub, storage, rootPath, toDelete, baseRequest, callerAccessContext,
                logger, collectedMessages, deletedProgress, progress, absenceProbeBudget,
                rootAlreadyDeleted: pass > 1, rootDeleteKey, rootIncarnation)
            .Catch<IReadOnlyList<string>, Exception>(ex =>
            {
                // Fold this pass's partial deletions into the accumulated total so
                // the caller's failure response reports every path actually removed.
                var passDeleted = ex.Data[DeletedPathsDataKey] as IReadOnlyList<string>
                    ?? Array.Empty<string>();
                ex.Data[DeletedPathsDataKey] = (IReadOnlyList<string>)deletedSoFar.AddRange(passDeleted);
                return Observable.Throw<IReadOnlyList<string>>(ex);
            })
            .SelectMany(deletedPaths =>
            {
                var acc = deletedSoFar.AddRange(deletedPaths);

                // VERIFY against storage — the plan was a point-in-time snapshot;
                // only an empty re-enumeration proves the subtree is actually gone.
                //
                // 🚨 TWO reads, because ONE cannot see the whole subtree (issue #3392).
                // ListDescendantPaths is STRICT descendants by contract, so the root — the one
                // path the operation is actually FOR — was outside the check entirely, and the
                // `.Remove(rootPath)` below took it out a second time for any backend that does
                // surface it. A root whose own delete removed nothing (PersistenceService.Delete
                // completes successfully when no WRITABLE provider's containment read matched —
                // "already gone" and "I could not see it" are the same answer there) therefore
                // reported a fully drained subtree with one node still in storage: exactly the
                // seven Spaces logged `deleted` and found with one node left. Success now requires
                // BOTH halves — no descendants AND no root — and a surviving root is fed straight
                // back into the next pass, where the root branch's DeleteIfExists removes it.
                // A row-only delete (KeepDescendants) owes the root and nothing else: what lives
                // under it is kept by request, so it is never a survivor to drain — and is never
                // ENUMERATED either (#6751): listing a subtree only to discard it costs a full
                // descendant scan on exactly the rows (NodeType definitions with their Source/ and
                // instances) this mode exists for.
                var descendants = baseRequest.KeepDescendants
                    ? Observable.Return<IReadOnlyCollection<string>>(Array.Empty<string>())
                    : storage.ListDescendantPaths(rootPath).Take(1);
                return descendants
                    .SelectMany(survivors => storage
                        // Writable-only: a path a READ-ONLY provider still serves is not a
                        // survivor of a delete that was never allowed to touch it.
                        .ExistsInWritableStorage(rootPath)
                        .Take(1)
                        .Select(rootSurvives => (survivors, rootSurvives)))
                    .SelectMany(verified =>
                    {
                        var survivorSet = verified.survivors
                            .Where(p => !string.IsNullOrEmpty(p))
                            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase)
                            .Remove(rootPath);
                        if (survivorSet.IsEmpty && !verified.rootSurvives)
                            return Observable.Return((IReadOnlyList<string>)acc);

                        if (pass >= MaxDeleteDrainPasses)
                        {
                            var what = survivorSet.IsEmpty
                                ? "the root node itself is still present in writable storage"
                                : $"{survivorSet.Count} descendant(s) still present "
                                  + $"(e.g. '{survivorSet.First()}')"
                                  + (verified.rootSurvives
                                      ? ", and so is the root node itself"
                                      : string.Empty);
                            var ex = new InvalidOperationException(
                                $"Recursive delete of '{rootPath}' could not drain the subtree after "
                                + $"{pass} pass(es): {what}. Either a writer keeps re-creating nodes "
                                + "under the subtree faster than they can be deleted, or a storage "
                                + "provider is accepting the delete without removing the row.");
                            ex.Data[DeletedPathsDataKey] = (IReadOnlyList<string>)acc;
                            return Observable.Throw<IReadOnlyList<string>>(ex);
                        }

                        logger.LogInformation(
                            "[DeleteNode] drain pass {Pass} path={Path} survivors={Count} "
                            + "rootSurvives={RootSurvives} — still present after the pass; "
                            + "deleting them too",
                            pass + 1, rootPath, survivorSet.Count, verified.rootSurvives);

                        return RunDeletePass(
                            meshHub, issuingHub, storage, rootPath, survivorSet, baseRequest,
                            callerAccessContext, recentlyDeleted, logger, collectedMessages,
                            deletedProgress, progress, absenceProbeBudget, pass + 1, acc, rootDeleteKey, rootIncarnation);
                    });
            });
    }

    /// <summary>
    /// 🚨 The delete's counterpart of <see cref="TombstoneWhatNoProviderServes"/> (#9095). The delete pass
    /// tombstones every planned path BEFORE its fan-out — on purpose: the fan-out activates each leaf's hub,
    /// and that activation's save would otherwise resurrect the row. But "its writable copies were removed"
    /// is not "it is gone": <c>PersistenceService.FindDeleteBlockingProvider</c> allows deleting a writable
    /// OVERRIDE of read-only content (a db-synced copy of a shipped node), and the read-only original goes on
    /// being served at the same path. Once the delete is VERIFIED drained, the marks on the paths some
    /// provider still serves are withdrawn — asked in ONE batched read (<see cref="IStorageAdapter.ReadMany"/>,
    /// every provider that serves reads) — so the served original is not hidden as <c>DeleteInProgress</c>
    /// for the tombstone's lifetime. Only a LIVE mark is withdrawn
    /// (<see cref="RecentlyDeletedRegistry.Withdraw"/>); a re-create's supersede stands. When the read fails,
    /// the marks stand and the failure is named at Warning — the state before this withdrawal existed.
    /// </summary>
    internal static IObservable<System.Reactive.Unit> WithdrawTombstonesStillServed(
        IStorageAdapter storage,
        RecentlyDeletedRegistry? registry,
        IReadOnlyCollection<string> marked,
        JsonSerializerOptions options,
        ILogger logger)
        => registry is null || marked.Count == 0
            ? Observable.Return(System.Reactive.Unit.Default)
            : Observable.Defer(() => storage.ReadMany(marked, options))
                .Select(node => node.Path)
                .ToList()
                .Select(served =>
                {
                    var withdrawn = served.Count(registry.Withdraw);
                    if (withdrawn > 0)
                        logger.LogInformation(
                            "[DeleteNode] {Count} deleted path(s) are still served by a read-only provider "
                            + "(e.g. '{Path}'); their delete tombstones are withdrawn", withdrawn, served[0]);
                    return System.Reactive.Unit.Default;
                })
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex,
                        "[DeleteNode] whether the {Count} deleted path(s) are still served could not be "
                        + "established; their delete tombstones stand until they expire", marked.Count);
                    return Observable.Return(System.Reactive.Unit.Default);
                });

    /// <summary>
    /// Bottom-up traversal of the path set via <see cref="HierarchicalPathDeletion"/>.
    /// <para>
    /// <b>Root path:</b> deleted via local <see cref="IStorageAdapter.Delete"/>
    /// — already validated by the calling handler before fan-out. This avoids
    /// self-recursion that would arise if we posted <see cref="DeleteNodeRequest"/>
    /// at our own address (the same handler would re-enter). On drain passes
    /// (<paramref name="rootAlreadyDeleted"/>) the root row is usually gone —
    /// <see cref="IStorageAdapter.DeleteIfExists"/> makes the re-delete idempotent
    /// while still removing (and publishing) a root that was re-created mid-flight.
    /// </para>
    /// <para>
    /// <b>Descendant paths:</b> posted as non-recursive <see cref="DeleteNodeRequest"/>
    /// at each leaf's own per-node hub. Each leaf runs its own validation,
    /// permission check, and storage delete via the same handler (Recursive=false
    /// branch).
    /// </para>
    /// <para>
    /// Collected per-leaf activity messages are accumulated into
    /// <paramref name="collectedMessages"/> for the top-level activity log.
    /// </para>
    /// <para>
    /// <b>Two hubs, two duties (issue #2477).</b> <paramref name="meshHub"/> is the ROUTER and is
    /// used only for what only it can answer — resolving mesh-wide services and DISPOSING the
    /// per-node hub at a deleted path, which is hosted by it. <paramref name="issuingHub"/> is
    /// <see cref="NodeOperationIssuingHub"/>, and it is what POSTS the per-leaf
    /// <see cref="DeleteNodeRequest"/>s and observes their answers, so neither end of the cascade's
    /// request/response traffic is the router.
    /// </para>
    /// </summary>
    private static IObservable<IReadOnlyList<string>> FanOutDeleteSubtree(
        IMessageHub meshHub,
        IMessageHub issuingHub,
        IStorageAdapter storage,
        string rootPath,
        ImmutableHashSet<string> descendantPaths,
        DeleteNodeRequest baseRequest,
        AccessContext? callerAccessContext,
        ILogger logger,
        ImmutableList<LogMessage>.Builder collectedMessages,
        ImmutableList<string>.Builder deletedProgress,
        IObserver<string> progress,
        TimeSpan absenceProbeBudget,
        bool rootAlreadyDeleted = false,
        string? rootDeleteKey = null,
        DateTimeOffset? rootIncarnation = null)
    {
        // 🚨 Record each commit AS IT LANDS, not at the end. The caller bounds this whole fan-out
        // with one Timeout, and a timeout UNSUBSCRIBES — discarding the deleted-path list
        // HierarchicalPathDeletion only attaches to its own OnError. Without this sink a timed-out
        // delete reports partial-deleted=0 however much of the subtree it removed, which is
        // exactly the false "zero progress" reading in issue #1198.
        void RecordDeleted(string deleted)
        {
            lock (deletedProgress) deletedProgress.Add(deleted);
            // 🚨 Publish the removal OUTSIDE the lock. This tick is what the commit stage's bound
            // measures the gap between, so it turns that bound into a NO-PROGRESS watchdog
            // (issue #3392); calling into the downstream operators under the progress lock would
            // put an unrelated pipeline inside it.
            progress.OnNext(deleted);
        }

        // 🚨 RESOLVE THE MESH SINGLETONS HERE, ONCE, WHILE THE SCOPE IS ALIVE — never inside the
        // per-path continuations below (Systemorph/MeshWeaver#5064).
        //
        // `meshHub.ServiceProvider` is a child service scope, and these continuations run
        // as each leaf's delete COMMITS — by which point this delete has already disposed the
        // per-node hubs of the paths it removed (`hostedHub?.Dispose()` below is this pipeline's
        // own act). A resolution against a closed scope throws
        // `ObjectDisposedException: … this LifetimeScope … has already been disposed` at RESOLUTION,
        // which is outside every per-item `.Catch` in the pipeline, so the whole delete aborted:
        // measured in production as `[DeleteNode] unexpected path=… partial-deleted=0` for
        // `Northwind/Guide/_Access/Anonymous_Access`, `Store/Licences/Enterprise` and
        // `Store/Licences/Free` — three silently failed deletes, subtrees left in place.
        //
        // 🚨 Hoisting, not guarding. Both services are MESH-LIFETIME SINGLETONS — only the child
        // scope used to LOOK THEM UP is short-lived, so the captured instance is the same object
        // the continuation would have resolved, and it stays valid for the whole operation.
        // Guarding the resolution instead (`?.` on a null service) would silently skip the change
        // publish and the stream-cache invalidation, which is how a deleted node keeps being
        // served from a `Replay(1)` entry.
        //
        // This is the same correction, and for the same reason, that `ResolvePostDeletionHandlers`
        // already applies to step 5's handlers — the pattern, swept to every site in this
        // pipeline rather than only the one an incident happened to name.
        var changeFeed = meshHub.ServiceProvider.GetService<IMeshChangeFeed>();
        var streamCache = meshHub.ServiceProvider.GetService<IMeshNodeStreamCache>();
        var rootDeletes = meshHub.ServiceProvider.GetService<RecentlyDeletedRegistry>();
        // 🚨 ONE LANE FOR EVERY LEAF OF THE CASCADE (#6351). Unbounded, the bottom-up walk posted
        // a leaf delete per planned path at once, every one of them ended in a write on the cap-1
        // `pg:{provider}` pool, and the leaves at the back of that self-made queue tripped their own
        // no-progress watchdogs while the cascade was progressing — failing the whole delete
        // (`[DeleteNode] unexpected path=Marketing partial-deleted=1383`, 219 behind the cap).
        var operationOptions = meshHub.ServiceProvider.GetService<MeshOperationOptions>()
            ?? new MeshOperationOptions();
        var fanOutConcurrency = operationOptions.CascadeFanOutConcurrency;

        // 🚨 RECORD SATELLITES LEAVE IN BATCHES, BEFORE THE PER-NODE WALK. A row under a declared
        // record segment (MeshOperationOptions.RecordSatelliteSegments, `_Activity` by default),
        // whose owner this delete already validated, needs no hub of its own to be removed. Posting
        // it a DeleteNodeRequest activated a per-node hub per row, and a NodeType carrying hundreds
        // of `_Activity/compile-*` records took more than 60 s to delete (memex.systemorph.com,
        // Crm/Client, 2026-10-09). They go first: they are satellites of nodes the walk removes
        // later, so children-before-parents holds across the two lanes too.
        var descendants = descendantPaths.Remove(rootPath);
        var recordRows = descendants
            .Where(p => IsBatchableRecordSatellite(p, rootPath, descendants, operationOptions))
            .ToList();
        var perNode = recordRows.Count == 0 ? descendants : descendants.Except(recordRows);

        return DeleteRecordSatellitesInBatches(
                meshHub, storage, recordRows, operationOptions.RecordSatelliteBatchSize,
                changeFeed, streamCache, RecordDeleted, logger)
            .SelectMany(batched => PerNodeWalk()
                .Select(walked => (IReadOnlyList<string>)batched.Concat(walked).ToList())
                .Catch<IReadOnlyList<string>, Exception>(ex =>
                {
                    // The walk's partial list rides on the exception; the batched rows were removed
                    // too, and the caller's failure report must name every path that left storage.
                    var walked = ex.Data[DeletedPathsDataKey] as IReadOnlyList<string> ?? [];
                    ex.Data[DeletedPathsDataKey] = (IReadOnlyList<string>)batched.Concat(walked).ToList();
                    return Observable.Throw<IReadOnlyList<string>>(ex);
                }));

        // The root's compare-and-delete (#6856). Removed ⇒ publish, invalidate and dispose exactly as
        // the unconditional branch does. Not removed ⇒ the store says which: no row is the
        // postcondition already holding (idempotent, as DeleteIfExists is on a drain pass); a row is a
        // write the deleter never saw, and the delete answers Conflict naming its version.
        // 🚨 "Removed here" and "already gone" get the SAME local cleanup: in both the row is absent
        // when this delete answers. Gone by another process's hand, its notification need not have
        // reached this one, so without the publish, the stream-cache invalidation and the owner's
        // disposal a live stream here would go on replaying the pre-delete node.
        IObservable<string> GuardedRootDelete(string path, long confirmedVersion)
            => Observable.Defer(() =>
                {
                    // 🚨 OBSERVED BY THE MESH, through to the store's real answer (#6856): a timed-out or
                    // cancelled pipeline does not stop a storage delete that is already running, so the
                    // call is subscribed once by the registry and recorded on its actual termination;
                    // this pipeline only reads the replay. The release asks that record whether the row
                    // was removed, not whether this pipeline got as far as noting it.
                    // 🚨 And only the INCARNATION the delete read (#6856): a node deleted and created
                    // again since starts over at version 1, which "version <= confirmed" alone accepts —
                    // a late root delete would remove the node created in its place.
                    var call = rootIncarnation is { } incarnation
                        ? storage.DeleteIfIncarnationAtMost(path, confirmedVersion, incarnation, meshHub.JsonSerializerOptions)
                        : storage.DeleteIfVersionAtMost(path, confirmedVersion, meshHub.JsonSerializerOptions);
                    return rootDeletes is null || rootDeleteKey is null
                        ? call
                        : rootDeletes.ObserveRootDelete(rootDeleteKey, call);
                })
                .Take(1)
                .SelectMany(removed => removed
                    ? Observable.Return(path)
                    // Only a WRITABLE survivor is a conflict: a read-only provider's row (shipped
                    // content under a writable override) is never this delete's to remove, and the
                    // drain's completion contract counts writable rows only. So writable existence
                    // decides, and the plain read only supplies the version for the message.
                    : storage.ExistsInWritableStorage(path)
                        .Take(1)
                        .SelectMany(survives => !survives
                            ? Observable.Return(path)
                            : storage.Read(path, meshHub.JsonSerializerOptions)
                                .Take(1)
                                .DefaultIfEmpty(null)
                                .SelectMany(stored => stored is null
                                    ? Observable.Return(path)
                                    : Observable.Throw<string>(
                                        new DeleteVersionConflictException(path, confirmedVersion, stored.Version)))))
                .Do(_ =>
                {
                    changeFeed?.Publish(MeshChangeEvent.Deleted(path));
                    streamCache?.Invalidate(path);
                    meshHub.RetireHubAt(path, "DeleteNode", logger);
                })
                .Do(RecordDeleted);

        IObservable<IReadOnlyList<string>> PerNodeWalk() => HierarchicalPathDeletion.DeleteSubtreeBounded(
            rootPath,
            perNode,
            maxConcurrentDeletes: fanOutConcurrency,
            deleteOne: path =>
            {
                if (string.Equals(path, rootPath, StringComparison.OrdinalIgnoreCase))
                {
                    // Root: delete locally via storage — already validated by the
                    // calling handler. Avoids re-entering this same handler via
                    // hub.Observe (which would cause an infinite request loop).
                    //
                    // Commit-then-publish: DeleteAndPublish chains the
                    // MeshChangeEvent.Deleted publish into the storage observable
                    // so it fires only AFTER storage.Delete emits (post-commit).
                    // Descendant deletes re-enter this same handler and hit this
                    // branch for THEIR own path, so each leaf publishes once.
                    logger.LogDebug("[DeleteNode] storage.Delete (root) {Path}", path);

                    // 🚨 A version-guarded delete removes the root ONLY while its stored row is
                    //    still at or below the version the owner confirmed (#6856). The condition
                    //    is in the storage delete itself, so a newer row written between the
                    //    owner's check and this commit — by another process, or by any writer
                    //    that never passed this process's seal — is refused here instead of
                    //    removed. On every pass, drain passes included: a row re-created NEWER
                    //    than the confirmed version mid-flight is a change the deleter never saw.
                    if (baseRequest.ExpectedVersion is { } confirmedVersion)
                        return GuardedRootDelete(path, confirmedVersion);

                    if (rootAlreadyDeleted)
                        // Drain pass: the root row was deleted in pass 1. DeleteIfExists
                        // is the idempotent variant — a no-op when the row is gone, a
                        // real delete + publish when something re-created it mid-flight.
                        return storage.DeleteIfExists(path)
                            .Do(removed =>
                            {
                                if (removed)
                                    changeFeed?.Publish(MeshChangeEvent.Deleted(path));
                            })
                            .Select(_ => path)
                            .Do(RecordDeleted);

                    return storage.DeleteAndPublish(path, changeFeed)
                        .Do(_ =>
                        {
                            // Storage adapter's Changes feed fires the Deleted
                            // event from inside storage.Delete — no extra notify here.
                            // 🚨 Invalidate the process-wide MeshNodeStreamCache so
                            // subsequent reads of this path don't see the pre-delete
                            // value held in the Replay(1) entry.
                            // Resolved once at the top of this method, NOT here: this
                            // continuation runs post-commit, after the hub disposal
                            // below has closed scopes under it (#5064).
                            streamCache?.Invalidate(path);
                            // 🚨 Dispose the per-node hub at this path if one was
                            // activated — the cache invalidate clears the
                            // process-wide cache entry, but the hub itself retains
                            // its own MeshNodeReference reducer state and would
                            // re-emit the cached pre-delete value to the next
                            // subscriber. Disposing forces routing to re-activate
                            // a fresh hub on the next request, which reads from
                            // (now-empty) storage and emits null.
                            // Symptom this addresses: CreateNode_IdChanged saw the
                            // transient after delete because the per-node hub for
                            // the transient path still held the cached node in its
                            // own data-source stream.
                            meshHub.RetireHubAt(path, "DeleteNode", logger);
                        })
                        .Do(RecordDeleted);
                }

                // Descendant: fan-out via per-node hub. The leaf hub re-enters
                // this same handler with Recursive=false → validates + deletes itself.
                // Stamp the caller's AccessContext explicitly — this Observe fires
                // from a SelectMany continuation on the workspace's emission
                // scheduler where AsyncLocal is unreliable; without an explicit
                // stamp, the owner's [RequiresPermission(Delete)] denies on
                // whatever hub-self identity is ambient (`sync/<id>`).
                logger.LogDebug("[DeleteNode] post leaf delete {Path}", path);
                // 🚨 ISSUED OFF THE ROUTER (issue #2477) — `issuingHub`, never `meshHub`. One post
                // per leaf, each awaiting its own answer: from the router this stamped every leaf
                // request `Sender = mesh/{id}` and addressed every DeleteNodeResponse straight back
                // at it, so the router was both ends of the entire cascade and its action block ran
                // the continuations. Identity is untouched — the AccessContext is stamped
                // explicitly below (the System context the commit decided), and the leaf's
                // [RequiresPermission(Delete)] gate reads that, never the sender address.
                //
                // 🚨 A leaf that answers ShuttingDown is RE-ASKED, never counted as a failed commit
                // (RideOutRecyclingLeaf) — the same recycle that could refuse the pre-flight can
                // land between the pre-flight and this leg. The re-ask is safe because the leaf's
                // delete is idempotent: if the dying activation had already removed the row, the
                // next one answers AlreadyAbsent and the arm below records nothing — the only cost
                // is that this operation then under-reports that one removal, never over-reports.
                return RideOutRecyclingLeaf(
                        () => issuingHub.Observe(
                                // CascadeRootPath rides to the leaf's handler so per-leaf validators
                                // exempt space-teardown invariants (last-admin) exactly like the
                                // pre-flight ValidateDeleteRequest(p, rootPath) already does.
                                // ExpectedVersion is the ROOT's precondition (#6621) — never a leaf's.
                                baseRequest with
                                {
                                    Path = path, Recursive = false, CascadeRootPath = rootPath,
                                    ExpectedVersion = null,
                                },
                                o => ReaskedDeleteLegOptions(o, path, callerAccessContext))
                            .Take(1)
                            .Catch<IMessageDelivery<DeleteNodeResponse>, Exception>(ex =>
                                AsRecyclingWhenStillStored<IMessageDelivery<DeleteNodeResponse>>(
                                    ex, storage, path, absenceProbeBudget, logger)),
                        path, "commit", logger)
                    .SelectMany(delivery =>
                    {
                        if (delivery.Message is DeleteNodeResponse resp && resp.Success)
                        {
                            if (resp.Log?.Messages is { Count: > 0 } msgs)
                                lock (collectedMessages) collectedMessages.AddRange(msgs);
                            // 🚨 THE SECOND COMMIT-SIDE SHAPE OF THE SAME RACE (review on #4696).
                            // The `.Catch` below only sees the leaf whose hub is GONE, so the post
                            // does not route. When the hub is still ACTIVATED the post routes fine
                            // and the handler answers NothingToDelete() — Success=true,
                            // AlreadyAbsent=true (#4668) — which lands HERE, in the success branch.
                            // Returning the path would have `.Do(RecordDeleted)` count a removal
                            // this cascade did not perform, which is exactly the truthfulness this
                            // fix exists to keep: the operation must say what IT removed. Somebody
                            // else removed this one, so emit nothing, identically to the
                            // confirmed-gone arm below.
                            if (resp.AlreadyAbsent)
                                return Observable.Empty<string>();
                            return Observable.Return(path);
                        }
                        var failResp = delivery.Message as DeleteNodeResponse;
                        var reason = failResp?.Error ?? "Unknown error";
                        var leafFailure = new InvalidOperationException(
                            $"Delete failed for '{path}': {reason}");
                        // The leaf's OWN verdict rides up with the wrapper, so the root reports
                        // what the leaf said — not what the wrapper's type suggests (#6351).
                        if (failResp is not null)
                            leafFailure.Data[CascadeLeafRejectionDataKey] = failResp.RejectionReason;
                        return Observable.Throw<string>(leafFailure);
                    })
                    // 🚨 THE LEAF VANISHED WHILE THE CASCADE WAS IN FLIGHT — #4680, the commit half
                    // of the same fact the pre-flight now settles. The plan is a snapshot, so a
                    // concurrent delete can remove one of its leaves at ANY point after it is taken;
                    // the pre-flight's window is merely the first one. With no row at the address
                    // and no activated hub to short-circuit on, this post does not ROUTE, and the
                    // whole recursive delete failed — `[DeleteNode] not-found … partial-deleted=0`
                    // — because one node the caller wanted gone was gone.
                    //
                    // Confirmed against the store of record, never off the routing sentence (see
                    // ConfirmDescendantGone), and the leg then emits NOTHING: the path is not
                    // recorded as removed, so the operation still SAYS what it removed — this
                    // cascade removed nothing here, somebody else did. A leaf that is genuinely
                    // present and merely unreachable still fails the commit exactly as before.
                    //
                    // 🚨 This cannot make a delete report success over a live node. "Drained" is
                    // decided by DeleteSubtreeUntilDrained's own storage RE-ENUMERATION, which is
                    // independent of every leg's verdict: a path that is still there comes back as
                    // a survivor and is deleted in a follow-up pass, and a subtree that never
                    // drains still fails loudly at MaxDeleteDrainPasses.
                    .Catch<string, Exception>(ex =>
                    {
                        if (ex is not DeliveryFailureException { Failure.ErrorType: ErrorType.NotFound })
                            return Observable.Throw<string>(ex);
                        return ConfirmDescendantGone(storage, path, absenceProbeBudget, logger)
                            .SelectMany(gone =>
                            {
                                if (!gone)
                                    return Observable.Throw<string>(ex);
                                logger.LogInformation(
                                    "[DeleteNode] cascade leaf already gone {Path} — removed by "
                                    + "another writer while the recursive delete of '{Root}' was in "
                                    + "flight, so its postcondition already holds and this cascade "
                                    + "reports it as removed by nobody",
                                    path, rootPath);
                                return Observable.Empty<string>();
                            });
                    })
                    .Do(RecordDeleted);
            });
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a RECORD satellite that a recursive delete of
    /// <paramref name="rootPath"/> may handle without a per-node hub. That holds when its first
    /// satellite segment is declared in <see cref="MeshOperationOptions.RecordSatelliteSegments"/>,
    /// it is a row under that container (not the container path itself), and its owner is the
    /// root or a node in <paramref name="plan"/>, so the row leaves together with what it belongs
    /// to. A row whose owner is not in the plan takes the ordinary per-node lane.
    ///
    /// <para>This predicate grants nothing. Every such row is still validated, under the caller's
    /// identity and against its stored node, by <see cref="PreValidateRecordSatellitesInProcess"/>
    /// before anything is removed.</para>
    /// </summary>
    /// <param name="path">The candidate descendant.</param>
    /// <param name="rootPath">The root of the recursive delete.</param>
    /// <param name="plan">The paths this delete (or this drain pass) removes.</param>
    /// <param name="options">The mesh's operation options, which declare the record segments.</param>
    internal static bool IsBatchableRecordSatellite(
        string path, string rootPath, ImmutableHashSet<string> plan, MeshOperationOptions options)
    {
        if (options.RecordSatelliteSegments.IsEmpty || string.IsNullOrEmpty(path))
            return false;
        var container = SatelliteTableMapping.SatelliteContainerOf(path);
        if (container is null || string.Equals(container, path, StringComparison.OrdinalIgnoreCase))
            return false;
        var segment = container[(container.LastIndexOf('/') + 1)..];
        if (!options.RecordSatelliteSegments.Contains(segment))
            return false;
        var owner = SatelliteTableMapping.OwnerOfSatellitePath(path);
        if (string.IsNullOrEmpty(owner))
            return false;
        return string.Equals(owner, rootPath, StringComparison.OrdinalIgnoreCase)
               || plan.Contains(owner);
    }

    /// <summary>
    /// The pre-flight for record satellites (<see cref="IsBatchableRecordSatellite"/>), run
    /// IN-PROCESS instead of at each row's own hub. Each row is read from storage and put through
    /// the same delete-validator chain <see cref="HandleValidateDeleteRequest"/> runs, under the
    /// caller's <paramref name="callerAccessContext"/>. That chain includes the RLS validator, which
    /// walks the row's own type access rule (for an activity, <c>SatelliteAccessRule</c>: Update on
    /// the STORED <see cref="MeshNode.MainNode"/>). So the verdict is the leaf's own verdict, without
    /// activating a hub per row. Emits the first refusal as <c>(Path, Error, Reason)</c>, or
    /// <c>null</c> when every row passes.
    ///
    /// <para>A row that is already gone blocks nothing (the #4680 rule). A read or chain that does
    /// not answer within <paramref name="legTimeout"/> refuses the delete as
    /// <see cref="NodeDeletionRejectionReason.Unavailable"/>, by the row's name. At most
    /// <see cref="PreValidateFanOutConcurrency"/> rows are in flight at once, and every answered row
    /// is reported to <paramref name="progress"/>.</para>
    /// </summary>
    private static IObservable<(string Path, string Error, NodeDeletionRejectionReason Reason)?>
        PreValidateRecordSatellitesInProcess(
            IReadOnlyList<INodeValidator> validators,
            IStorageAdapter storage,
            System.Text.Json.JsonSerializerOptions jsonOptions,
            string rootPath,
            IReadOnlyList<string> rows,
            AccessContext? callerAccessContext,
            TimeSpan legTimeout,
            IObserver<string>? progress)
    {
        if (rows.Count == 0)
            return Observable.Return<(string, string, NodeDeletionRejectionReason)?>(null);

        return rows
            .Select(row => Observable.Defer(() => storage.Read(row, jsonOptions))
                .Take(1)
                .SelectMany(node => node is null
                    ? Observable.Return<(string, string, NodeDeletionRejectionReason)?>(null)
                    : RunDeletionValidatorsObs(
                            validators, callerAccessContext, node,
                            new DeleteNodeRequest(row) { CascadeRootPath = rootPath }, rootPath)
                        .Select(err => err is { } e
                            ? ((string, string, NodeDeletionRejectionReason)?)(row, e.ErrorMessage ?? "Validation failed", e.Reason)
                            : null))
                .Timeout(legTimeout, Observable.Defer(() => Observable.Return<(string, string, NodeDeletionRejectionReason)?>(
                    (row,
                        $"the validation of record satellite '{row}' did not answer within {legTimeout.TotalSeconds:0}s",
                        NodeDeletionRejectionReason.Unavailable))))
                .Do(_ => progress?.OnNext(row)))
            .MergeBounded(PreValidateFanOutConcurrency)
            .Where(failure => failure is not null)
            .Take(1)
            .DefaultIfEmpty(null);
    }

    /// <summary>
    /// Removes record satellites (<see cref="IsBatchableRecordSatellite"/>) through
    /// <see cref="IStorageAdapter.DeleteMany"/>, <paramref name="batchSize"/> rows per call, one
    /// call after another, CHILDREN FIRST (longest path first, across batches too). Emits once:
    /// every path a batch actually removed.
    ///
    /// <para>Each removed path gets the per-node side effects that do not need the row's own hub.
    /// It is published as <see cref="MeshChangeEvent.Deleted"/> in that order, and invalidated in
    /// the process-wide stream cache. A per-node hub that is activated at the path is disposed (the
    /// same disposal the root's own commit does). The path is reported through
    /// <paramref name="recordDeleted"/>, which ticks the commit's no-progress watchdog once per
    /// row. The "delete wins" tombstone and the subtree write guard were set by the caller before
    /// this runs. A row that was already gone is not in a batch's result. It is not reported as
    /// removed, which is the same truthfulness the per-node lane keeps.</para>
    ///
    /// <para>A failing batch fails the commit like a failing leaf does. The exception carries the
    /// paths the earlier batches removed, and the rows the failing batch itself names as removed
    /// (<see cref="BatchDeletePartiallyAppliedException"/>, #7396), which are retired like any
    /// other removed row.</para>
    /// </summary>
    private static IObservable<IReadOnlyList<string>> DeleteRecordSatellitesInBatches(
        IMessageHub meshHub,
        IStorageAdapter storage,
        IReadOnlyList<string> paths,
        int batchSize,
        IMeshChangeFeed? changeFeed,
        IMeshNodeStreamCache? streamCache,
        Action<string> recordDeleted,
        ILogger logger)
    {
        if (paths.Count == 0)
            return Observable.Return<IReadOnlyList<string>>([]);

        var ordered = paths
            .OrderByDescending(p => p.Length)
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToList();
        logger.LogDebug(
            "[DeleteNode] removing {Count} record satellite(s) in batches of {BatchSize}",
            ordered.Count, batchSize);

        var removedSoFar = ImmutableList<string>.Empty;
        return ordered
            .Chunk(batchSize)
            .Select(batch => Observable.Defer(() => storage.DeleteMany(batch)).Take(1)
                // 🚨 A batch that fails PART-WAY names the rows it removed (#7396). They get the
                // same per-node side effects as a completed batch's rows, and they join the
                // removed set the failure carries, so the commit's failure report names them.
                .Do(Retire, error => Retire(BatchDeletePartiallyAppliedException.RemovedBy(error))))
            .Concat()
            .Aggregate(ImmutableList<string>.Empty, (all, removed) => all.AddRange(removed))
            .Select(all => (IReadOnlyList<string>)all)
            .Catch<IReadOnlyList<string>, Exception>(ex =>
            {
                ex.Data[DeletedPathsDataKey] = (IReadOnlyList<string>)removedSoFar;
                return Observable.Throw<IReadOnlyList<string>>(ex);
            });

        void Retire(IReadOnlyList<string> removed)
        {
            foreach (var p in removed)
            {
                changeFeed?.Publish(MeshChangeEvent.Deleted(p));
                streamCache?.Invalidate(p);
                meshHub.RetireHubAt(p, "DeleteNode", logger);
                removedSoFar = removedSoFar.Add(p);
                recordDeleted(p);
            }
        }
    }

    /// <summary>
    /// How many descendant <see cref="ValidateDeleteRequest"/>s the delete pre-flight keeps IN
    /// FLIGHT at once.
    ///
    /// <para><b>Why a cap at all.</b> A bare <c>Observable.Merge</c> subscribes every leg
    /// immediately, so a recursive delete posted ONE request per descendant simultaneously — 83 of
    /// them in the 2026-09-10 occurrence of issue #1198, and a Space of ~1,400 nodes is an ordinary
    /// shape here. Each post can ACTIVATE that leaf's per-node hub (NodeType compile, dependency
    /// load, a storage read), so the fan-out is an unbounded activation burst, which is this repo's
    /// documented route to a wedge: storm → action block saturated → liveness probe times out →
    /// pod pulled from the Service → 502 → SIGKILL. <c>Merge</c>'s own <c>maxConcurrent</c> is the
    /// bound, never a <c>SemaphoreSlim</c> (which would park a hub thread).</para>
    ///
    /// <para><b>Why not smaller.</b> The cap is a runaway-fan-out STOP, not a throttle: it has to
    /// stay wide enough that a healthy fan-out of any realistic subtree still settles well inside
    /// the stage budget. 64 is four times the per-adapter storage READ cap
    /// (<c>IoPoolOptions.PostgresRead</c> = 16) that each leg's own node read contends for, so for a
    /// subtree spanning the usual handful of satellite adapters this cap is never the narrower
    /// gate — the storage pool is.</para>
    ///
    /// <para><b>And it cannot strand the fan-out</b>, because every leg now carries its own bound
    /// (see <see cref="PreValidateDescendantsObs"/>): a silent leaf holds its slot for one leg
    /// budget and then reports ITSELF, which ends the stage with that leaf named.</para>
    /// </summary>
    private const int PreValidateFanOutConcurrency = 64;

    /// <summary>
    /// 🚨 IS THIS PLANNED DESCENDANT ACTUALLY GONE? — the one reading that tells "already deleted"
    /// apart from "present, and its hub will not answer" (#4680). Emits <c>true</c> ONLY when the
    /// store of record says there is no row at <paramref name="path"/>.
    ///
    /// <para><b>Why the question exists.</b> A recursive delete plans its subtree by enumerating
    /// storage ONCE, and every later stage — the bulk-atomic pre-flight, then the bottom-up commit
    /// — addresses that snapshot. A concurrent delete that removes one of the planned leaves in
    /// between leaves the operation holding a path that really is gone, and both stages then
    /// refused the WHOLE subtree over a node that is already in exactly the state the caller asked
    /// for. That is #4668's decision one level down: an absent node satisfies the delete's
    /// postcondition for ITSELF.</para>
    ///
    /// <para>🚨 <b>The refusal's own wording cannot decide it</b>, which is why this takes a read.
    /// The absence arrives in two vocabularies and both are ambiguous. While the leaf's per-node
    /// hub is still activated, routing short-circuits on the hosted address, the request IS
    /// delivered, and the handler answers <see cref="NodeDeletionRejectionReason.NodeNotFound"/> —
    /// a verdict about what the handler could read, not evidence that the row is gone. Otherwise
    /// the post does not route at all and the caller sees <c>"No node found at 'X'. Closest
    /// ancestor is … This usually means the node is missing, has no NodeType, or has an invalid
    /// NodeType"</c> — three different facts in one sentence, and the last two are precisely what
    /// the pre-flight exists to refuse BEFORE any storage side effect fires (#1198/#1446: a
    /// partially destroyed subtree). Treating either as "already gone" would wave a present-but-
    /// broken node straight into the commit.</para>
    ///
    /// <para>🚨 <b>It FAILS CLOSED, and the return type is what makes that structural.</b> The
    /// value is "confirmed gone", not "exists" — so a probe that errors, or does not answer within
    /// <paramref name="probeBudget"/>, emits <c>false</c> and the caller's original refusal stands.
    /// "I could not tell" can never be read as "it was gone".</para>
    ///
    /// <para>The read costs nothing on the healthy path: it is taken ONLY on a leg that has already
    /// failed, never per planned descendant.</para>
    /// </summary>
    /// <param name="storage">The store of record — the same adapter the plan was enumerated from.</param>
    /// <param name="path">The planned descendant whose absence is being confirmed.</param>
    /// <param name="probeBudget">Bound on this one read. Derived with
    /// <c>MeshOperationOptions.Nest</c> from the bound of the leg it runs inside, because it runs
    /// in that leg's <c>.Catch</c> — past the point the leg's own bound still covers.</param>
    /// <param name="logger">Where an unreadable store is reported.</param>
    private static IObservable<bool> ConfirmDescendantGone(
        IStorageAdapter storage,
        string path,
        TimeSpan probeBudget,
        ILogger logger)
        => storage.Exists(path)
            .Take(1)
            .Select(exists => !exists)
            .Timeout(probeBudget)
            .Catch<bool, Exception>(ex =>
            {
                logger.LogWarning(ex,
                    "[DeleteNode] existence probe failed {Path} — the store could not say whether "
                    + "the node is there, so it is NOT confirmed gone and the original refusal stands",
                    path);
                return Observable.Return(false);
            });

    /// <summary>End the pre-flight on its first refusal, or null after every leg has answered.
    /// The timeout observes ALL leg answers before valid ones are filtered, so it measures a gap
    /// in progress rather than the total duration of a large, bounded fan-out. The scheduler seam
    /// drives that ordering in virtual time without changing the production clock.</summary>
    internal static IObservable<T?> FinishDeletePreflight<T>(
        IObservable<T?> answers,
        TimeSpan timeout,
        Func<TimeoutException> onTimeout,
        IScheduler? scheduler = null) where T : struct
    {
        var failure = Observable.Defer(() => Observable.Throw<T?>(onTimeout()));
        var timed = scheduler is null
            ? answers.Timeout(timeout, failure)
            : answers.Timeout(timeout, failure, scheduler);
        return timed.Where(answer => answer.HasValue).Take(1).DefaultIfEmpty(null);
    }

    /// <summary>
    /// The post options of a delete leg sent to a node's own hub: a <see cref="ValidateDeleteRequest"/>
    /// (#8645) or the commit's <see cref="DeleteNodeRequest"/> to a descendant (#10432). Targeted at
    /// <paramref name="path"/> and stamped <see cref="PostOptions.ReasksOnShutdown"/>, because every
    /// producer runs inside <see cref="RideOutRecyclingLeaf{T}"/>, which re-asks a <c>ShuttingDown</c>
    /// answer on the address's next activation. So the discard is teardown-normal.
    /// </summary>
    internal static PostOptions ReaskedDeleteLegOptions(PostOptions o, string path, AccessContext? callerAccessContext)
    {
        o = o.WithTarget(new Address(path)).ReaskingOnShutdown();
        return callerAccessContext is null ? o : o.WithAccessContext(callerAccessContext);
    }

    /// <summary>
    /// 🚨 RIDE OUT A RECYCLING LEAF — the rider both halves of a recursive delete use for a leg
    /// that answers <see cref="ErrorType.ShuttingDown"/>.
    ///
    /// <para><see cref="ErrorType.ShuttingDown"/> is a PROMISE ("the address may reactivate …
    /// retry to get the authoritative answer"), never a verdict, and both the pre-flight and the
    /// commit treated it as one: it fell through to their generic arms and refused the whole
    /// recursive delete. That is how an unrelated recycle refused a governed DeleteSpace — the
    /// pre-flight's own post ACTIVATES each leaf, an activation can cold-compile its NodeType, and
    /// the resulting Release recycles that type's dependency network, disposing the very leaf
    /// hubs that were validating (measured on memex.systemorph.com; see DisposedScopeAndDyingHubs
    /// → "A pre-flight on a hub a recycle disposes").</para>
    ///
    /// <para>Same rider shape as the point read (<c>MeshNodeStreamExtensions.GetMeshNodeOutcome</c>):
    /// the first ShuttingDown re-asks at once (zero latency for the sub-second recycle), later ones
    /// on <see cref="MeshNodeStreamExtensions.RecyclingReProbePace"/> so a wedged teardown is paced,
    /// not hammered. There is deliberately NO count of its own: the ride-out lives INSIDE the leg's
    /// existing bound, which the caller applies around this, so nothing here widens a budget — a
    /// leaf that recycles for the entire leg is still refused, by name, as Unavailable.</para>
    /// </summary>
    /// <param name="ask">One cold ask of the leaf; every subscription posts afresh, which is what
    /// lets a re-ask land on the leaf's NEXT activation.</param>
    /// <param name="path">The leaf, for the log line.</param>
    /// <param name="stage">Which half of the delete is asking, for the log line.</param>
    /// <param name="logger">Where each re-ask is recorded.</param>
    /// <param name="onRecycling">Called once per recycling answer, so the caller's timeout can say
    /// the leaf recycled rather than that it never replied.</param>
    /// <param name="reAsks">How many re-asks have already been spent; 0 from every caller.</param>
    private static IObservable<T> RideOutRecyclingLeaf<T>(
        Func<IObservable<T>> ask,
        string path,
        string stage,
        ILogger logger,
        Action? onRecycling = null,
        int reAsks = 0)
        => ask().Catch<T, Exception>(ex =>
        {
            if (!IsRecyclingAnswer(ex, path))
                return Observable.Throw<T>(ex);
            onRecycling?.Invoke();
            logger.LogDebug(
                "[DeleteNode] {Stage} leaf {Path} answered ShuttingDown (re-ask #{ReAsk}) — its "
                + "activation is recycling, asking the next one: {Message}",
                stage, path, reAsks + 1, ex.Message);
            return reAsks == 0
                ? RideOutRecyclingLeaf(ask, path, stage, logger, onRecycling, reAsks + 1)
                : Observable.Timer(MeshNodeStreamExtensions.RecyclingReProbePace)
                    .SelectMany(_ => RideOutRecyclingLeaf(ask, path, stage, logger, onRecycling, reAsks + 1));
        });

    /// <summary>
    /// Reads "the node was deleted" from a leaf of a running commit as what it is while the leaf's row is
    /// still stored: an activation that went down, to be asked again (#10432).
    ///
    /// <para>The commit marks every path as deleted BEFORE its fan-out (see <c>RunDeletePass</c>), so a
    /// leaf hub torn down with the request still parked answers <see cref="DeletedAddressNack"/>, the
    /// final form, instead of <see cref="ErrorType.ShuttingDown"/>. The mark is this delete's own; the row
    /// decides. Any other fault, and a row that is gone, keep the original answer. A store that cannot
    /// say counts as "not gone", so the leaf is asked again within the commit's own bound.</para>
    /// </summary>
    private static IObservable<T> AsRecyclingWhenStillStored<T>(
        Exception fault, IStorageAdapter storage, string path, TimeSpan probeBudget, ILogger logger)
    {
        if (fault is not DeliveryFailureException { Failure: { ErrorType: ErrorType.NotFound } failure }
            || !string.Equals(failure.Message, DeletedAddressNack.Message(path), StringComparison.OrdinalIgnoreCase))
            return Observable.Throw<T>(fault);
        return ConfirmDescendantGone(storage, path, probeBudget, logger)
            .SelectMany(gone => Observable.Throw<T>(
                gone ? fault : new HubDisposingException(new Address(path), nameof(DeleteNodeRequest), fault)));
    }

    /// <summary>
    /// Whether a leg's fault is the transient "this LEAF's activation is going away" answer — typed
    /// on <see cref="ErrorType.ShuttingDown"/>, or a <see cref="HubDisposingException"/> raised for
    /// the leaf's OWN address, never on message text, so a real refusal can never be mistaken for a
    /// recycle.
    ///
    /// <para>🚨 Address-scoped, never a bare <see cref="HubDisposingException.IsHubDisposal"/>: a
    /// typed disposal raised for some OTHER hub (a dependency the answer needed) says nothing about
    /// whether re-asking this leaf can help, and treating it as a recycle would re-ask a healthy leaf
    /// until the leg ran out instead of reporting the real failure at once.</para>
    /// </summary>
    private static bool IsRecyclingAnswer(Exception ex, string leafPath)
        => ex is DeliveryFailureException { Failure.ErrorType: ErrorType.ShuttingDown }
           || ActivityControlPlaneExtensions.IsOwnHubDisposing(ex, new Address(leafPath));

    /// <summary>
    /// Bulk-atomic pre-flight: post <see cref="ValidateDeleteRequest"/> at every
    /// descendant address (root excluded — already validated by the caller) and
    /// return the FIRST failure as <c>(Path, Error, Reason)</c>, or <c>null</c>
    /// if all descendants pass. Subscribed before any storage side effects fire,
    /// so a single failing descendant aborts the whole subtree delete with no
    /// partial state — sibling deletes that pass validation never run.
    ///
    /// <para>🚨 This pre-flight is ALSO the per-descendant PERMISSION check
    /// (issue #1128): <see cref="ValidateDeleteRequest"/> carries the same
    /// <c>[RequiresPermission(Delete)]</c> delivery gate as the leaf
    /// <see cref="DeleteNodeRequest"/> fan-out, evaluated at each leaf's own hub
    /// under the caller's <see cref="AccessContext"/>. An Unauthorized refusal
    /// here is the atomic up-front denial — reported as
    /// <see cref="NodeDeletionRejectionReason.Unauthorized"/> so callers see a
    /// legible permission denial, never a partially deleted subtree. The commit
    /// that follows a fully-granted pre-flight then runs under the system
    /// identity, immune to the cascade deleting its own <c>_Access</c> grants.</para>
    ///
    /// <para>🚨 <paramref name="issuingHub"/> is the OFF-ROUTER issuing hub
    /// (<see cref="NodeOperationIssuingHub"/>), never the root mesh hub: this fan-out posts one
    /// request per descendant and awaits every answer, so issuing it on the router made the router
    /// both ends of the whole exchange — the <c>ROUTER_TRAFFIC</c> report, and the cascade's
    /// continuations running on the routing action block (issue #2477). The permission verdict is
    /// unaffected because the delivery's <c>AccessContext</c> is stamped explicitly below; the
    /// leaf's gate reads that, never the sender address.</para>
    ///
    /// <para>🚨 <b>Every leg carries its OWN bound (<paramref name="legTimeout"/>), and the whole
    /// fan-out is capped at <see cref="PreValidateFanOutConcurrency"/> in flight</b> — the
    /// behavioural half of issue #1198. <paramref name="timeout"/> measures the GAP between leg
    /// answers, not the total duration: a healthy 31k-node space cannot finish inside a 25-second
    /// total cap with only 64 legs in flight. A descendant whose per-node hub never answers is
    /// refused by NAME, at a rung strictly inside the stage, while its siblings finish normally.</para>
    /// </summary>
    /// <param name="issuingHub">The off-router issuing hub that posts every leg.</param>
    /// <param name="rootPath">The subtree root being deleted.</param>
    /// <param name="allPaths">The delete plan; the root is excluded here.</param>
    /// <param name="callerAccessContext">Stamped on every leg — see the remarks.</param>
    /// <param name="timeout">The STAGE no-progress backstop: resets on every leg answer,
    /// including a valid answer that carries no refusal.</param>
    /// <param name="legTimeout">One leg's bound. Must be strictly smaller than
    /// <paramref name="timeout"/> — derive it with <c>MeshOperationOptions.Nest</c> rather than
    /// configuring a second value, because equal budgets are not an ordering (#1198).</param>
    /// <param name="storage">The store of record, consulted ONLY on a leg that reported an
    /// absence — see <c>AlreadyGoneBlocksNothing</c> below (#4680).</param>
    /// <param name="absenceProbeBudget">Bound on that one existence read. One rung inside
    /// <paramref name="legTimeout"/>, derived by <c>MeshOperationOptions.Nest</c> at the call site:
    /// the read runs INSIDE the leg's <c>.Catch</c>, which the leg's own bound no longer covers.</param>
    /// <param name="logger">Where a per-leaf refusal is reported.</param>
    /// <param name="includeRoot">Ask the ROOT too — <paramref name="rootPath"/> is added to the set
    /// whether or not <paramref name="allPaths"/> already carries it. A delete validates its root in-process before
    /// this fan-out, so it leaves this false; a MOVE has no such earlier stage — the source root is
    /// as much "going away" as every descendant — so it asks the root's own hub the same question,
    /// which is also what runs the root's <c>[RequiresPermission(Delete)]</c> gate on the NODE rather
    /// than only on its namespace.</param>
    private static IObservable<(string Path, string Error, NodeDeletionRejectionReason Reason)?> PreValidateDescendantsObs(
        IMessageHub issuingHub,
        string rootPath,
        ImmutableHashSet<string> allPaths,
        AccessContext? callerAccessContext,
        TimeSpan timeout,
        TimeSpan legTimeout,
        IStorageAdapter storage,
        TimeSpan absenceProbeBudget,
        ILogger logger,
        bool includeRoot = false,
        IObserver<string>? progress = null)
    {
        var descendants = (includeRoot ? allPaths.Add(rootPath) : allPaths)
            .Where(p => includeRoot || !string.Equals(p, rootPath, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (descendants.Length == 0)
            return Observable.Return<(string, string, NodeDeletionRejectionReason)?>(null);

        // A DESCENDANT THAT IS ALREADY GONE BLOCKS NOTHING (#4680) — see ConfirmDescendantGone for
        // why the verdict has to come from storage and never from the refusal's own wording. This
        // wrapper is the pre-flight's half: gone ⇒ no blocker, otherwise the refusal stands
        // verbatim, reason and message untouched.
        IObservable<(string, string, NodeDeletionRejectionReason)?> AlreadyGoneBlocksNothing(
            string leaf, string error, NodeDeletionRejectionReason reason)
        {
            var asRefused = ((string, string, NodeDeletionRejectionReason)?)(leaf, error, reason);
            return ConfirmDescendantGone(storage, leaf, absenceProbeBudget, logger)
                .Select(gone =>
                {
                    if (!gone)
                        return asRefused;
                    // Information, at the same rung as the delete's own outcome lines: a plan that
                    // named a path nobody could delete because it had already been deleted is a
                    // fact an operator reading this delete must be able to see. One line per
                    // vanished leaf, on a path that is rare by construction.
                    logger.LogInformation(
                        "[DeleteNode] pre-flight descendant already gone {Path} — it vanished "
                        + "between the plan and the pre-flight, so the delete's postcondition "
                        + "already holds for it and it blocks the recursive delete of '{Root}' "
                        + "no more than a leaf this operation had removed itself",
                        leaf, rootPath);
                    return null;
                });
        }

        // 🚨 Who has NOT answered yet — filled when a leg is actually POSTED, never seeded up
        // front (issue #1198). The merge below is capped, so at any instant some legs have not
        // been subscribed at all; a map seeded with every descendant would let the stage backstop
        // name paths nobody ever asked. That is the same class of untruth as the `unanswered=-`
        // this issue already fixed on the commit stage: a field that does not abstain, it asserts.
        // Method-local (never static), and concurrent because Merge answers on many threads.
        var unanswered = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(
            StringComparer.OrdinalIgnoreCase);
        var posted = 0;

        // One ask of the leaf. Cold: every subscription posts a fresh ValidateDeleteRequest, which
        // is what lets a re-ask below land on the leaf's NEXT activation.
        IObservable<IMessageDelivery<ValidateDeleteResponse>> Ask(string p) => Observable
            .Defer(() => issuingHub
                // 🚨 Stamp the caller's AccessContext on every ValidateDeleteRequest.
                // This post fires from a SelectMany continuation on the workspace's
                // emission scheduler where AsyncLocal AccessContext is unreliable —
                // without an explicit stamp, the PostPipeline falls back to whatever
                // hub-self impersonation is ambient (e.g. `sync/<streamId>`) and the
                // owner's [RequiresPermission(Delete)] gate denies. The original
                // request's AccessContext carries the caller's full identity + roles,
                // captured at handler entry where AsyncLocal was correct.
                .Observe(new ValidateDeleteRequest(p, rootPath), o => ReaskedDeleteLegOptions(o, p, callerAccessContext)))
            .Take(1);

        var perPath = descendants.Select(p =>
        {
            // How many times THIS leaf answered "recycling" — read only by the leg's timeout
            // message, so a leaf that recycled for the whole leg says so instead of "never replied".
            var recyclingAnswers = 0;
            return Observable
            .Defer(() =>
            {
                // Outstanding from the moment this leg is posted, not from the moment the fan-out
                // was planned — see the note on `unanswered` above.
                //
                // 🚨 COUNT FIRST, then mark outstanding. The stage backstop reads both from another
                // thread and prints them as "{pending} of {posted}"; with the writes the other way
                // round a snapshot taken between them reads `1 of 0`, which is not a number anyone
                // can act on. This order can only ever under-report by one — "0 of 1 posted", which
                // is true: the request is counted before it can be outstanding.
                System.Threading.Interlocked.Increment(ref posted);
                unanswered.TryAdd(p, 0);
                // 🚨 A leaf that answers "I am recycling" is re-asked, never refused — see
                // RideOutRecyclingLeaf. Before this, ShuttingDown fell through to the generic arm
                // below and refused the whole recursive delete as ValidationFailed.
                return RideOutRecyclingLeaf(() => Ask(p), p, "pre-flight", logger,
                    () => System.Threading.Interlocked.Increment(ref recyclingAnswers));
            })
            .SelectMany(d =>
            {
                // An answered leg is progress, whatever it says — the caller is told (see
                // HandleDeleteNodeRequest's requestProgress).
                progress?.OnNext($"pre-flight answered {p}");
                var resp = d.Message as ValidateDeleteResponse;
                if (resp is null || resp.IsValid)
                    return Observable.Return<(string, string, NodeDeletionRejectionReason)?>(null);
                // 🚨 THE LEAF ITSELF SAYS IT IS NOT THERE (#4680). This half is reached only while
                // the leaf's per-node hub is still activated — routing short-circuits on an
                // already-hosted address, so the request IS delivered, the handler reads null and
                // answers NodeNotFound. The other half of the same fact arrives as a routing
                // failure in the Catch below; both are confirmed the same way, against storage,
                // because a verdict is not evidence that the row is gone.
                if (resp.Reason == NodeDeletionRejectionReason.NodeNotFound)
                    return AlreadyGoneBlocksNothing(p, resp.Errors[0], resp.Reason);
                // 🚨 The descendant's OWN reason, not a blanket ValidationFailed (#1198). When its
                // permission fold could not be established it says so, and that is the answer the
                // operator needs — re-labelling it as a validation verdict is what makes the next
                // occurrence unreadable all over again.
                return Observable.Return<(string, string, NodeDeletionRejectionReason)?>(
                    (p, resp.Errors[0], resp.Reason));
            })
            // 🚨 ONE BOUND PER LEG — the behavioural half of issue #1198. Before this the whole
            // fan-out shared ONE bound, so a single silent per-node hub consumed the entire
            // subtree's budget and the delete was refused by an anonymous "7 of 83 descendant(s)
            // did not answer" (memex-cloud 2026-09-10, path sglauser/AgenticBusiness). The list
            // was the diagnostic half, landed in #1294; what it could not do is ATTRIBUTE — every
            // healthy leaf had answered in milliseconds and still paid the silent one's 30 s.
            //
            // The rung is one INSIDE the stage that encloses this fan-out, derived by
            // MeshOperationOptions.Nest at the call site, never a constant of its own: strictly
            // below `timeout` so the leg's named refusal always beats the stage's anonymous one,
            // and strictly above the bound the leaf's own HandleValidateDeleteRequest takes (one
            // rung deeper again) so a leaf that IS alive still gets to say which of ITS reads
            // starved. Equal budgets are not an ordering — that is the defect this issue is named
            // after, and it is the reason the value is derived rather than written.
            .TimeoutAtStage(legTimeout, () =>
            {
                var recycled = System.Threading.Volatile.Read(ref recyclingAnswers);
                return DeleteStageTimeout(
                    DeleteStage.PreValidateDescendants,
                    recycled == 0
                        ? $"the descendant '{p}' did not answer ValidateDeleteRequest within "
                          + $"{legTimeout.TotalSeconds:0}s — its per-node hub never replied, so THIS ONE node "
                          + $"refused the recursive delete of '{rootPath}' and the subtree is untouched"
                        // A different fact, so a different sentence: the leaf DID answer, every
                        // time, and every answer was "recycling". Saying "never replied" would send
                        // an operator after a wedged hub when the thing to find is a recycle loop.
                        : $"the descendant '{p}' was still recycling after {recycled} ShuttingDown "
                          + $"answer(s) within {legTimeout.TotalSeconds:0}s — no activation of it stayed "
                          + $"up long enough to validate, so THIS ONE node refused the recursive delete "
                          + $"of '{rootPath}' and the subtree is untouched");
            })
            .Catch<(string, string, NodeDeletionRejectionReason)?, Exception>(ex =>
            {
                // The [RequiresPermission(Delete)] gate on ValidateDeleteRequest refused
                // this leaf for the CALLER — the atomic up-front permission denial. It is
                // an expected outcome, decided before any deletion; classify it so the
                // caller gets Unauthorized with the gate's legible message ("Access
                // denied: user 'x' lacks Delete permission on 'y'"), not a fail-level
                // "unexpected" report (issue #1128).
                if (ex is DeliveryFailureException { Failure.ErrorType: ErrorType.Unauthorized })
                {
                    logger.LogDebug(
                        "[DeleteNode] pre-flight permission denied {Path}: {Message}", p, ex.Message);
                    return Observable.Return<(string, string, NodeDeletionRejectionReason)?>(
                        (p, ex.Message, NodeDeletionRejectionReason.Unauthorized));
                }
                // 🚨 THE POST DID NOT ROUTE — the dominant shape of a vanished descendant (#4680),
                // and the one a repro measured: with no row at the address and no activated hub to
                // short-circuit on, routing refuses before any handler is reached and the leg sees
                // `No node found at 'X'. Closest ancestor is …`. That sentence names THREE possible
                // facts, so it decides nothing on its own; AlreadyGoneBlocksNothing asks the store
                // which one it is, and keeps today's refusal — reason and message unchanged — for
                // a node that IS there and merely will not load.
                if (ex is DeliveryFailureException { Failure.ErrorType: ErrorType.NotFound })
                    return AlreadyGoneBlocksNothing(
                        p, ex.Message, NodeDeletionRejectionReason.ValidationFailed);
                // 🚨 The leg's own bound lapsed: this leaf never spoke. That is an AVAILABILITY
                // failure, not a verdict — same vocabulary and the same reasoning as
                // NodeDeletionRejectionReason.Unavailable everywhere else on this path, and the
                // difference between "retry, a hub is not answering" and "your content is not
                // deletable". Reporting it as ValidationFailed would send an operator looking for
                // a validator that does not exist.
                if (ex is TimeoutException)
                {
                    logger.LogWarning(
                        "[DeleteNode] pre-flight leaf silent {Path}: {Message}", p, ex.Message);
                    return Observable.Return<(string, string, NodeDeletionRejectionReason)?>(
                        (p, ex.Message, NodeDeletionRejectionReason.Unavailable));
                }
                logger.LogWarning(ex,
                    "[DeleteNode] pre-validate descendant failed {Path}", p);
                return Observable.Return<(string, string, NodeDeletionRejectionReason)?>(
                    (p, ex.Message, NodeDeletionRejectionReason.ValidationFailed));
            })
            // Answered — pass, fail, or its own leg bound lapsing. Whatever is LEFT in the map
            // when the STAGE backstop fires is what neither answered nor reported itself.
            .Do(answer => unanswered.TryRemove(p, out _));
        });

        // Collect every descendant's outcome; emit the first non-null failure
        // (or null when all pass). Merge — not Concat — so independent
        // per-leaf hubs validate in parallel; the failure with the lowest
        // emission order wins via FirstOrDefault. Bounded: see
        // PreValidateFanOutConcurrency for why an unbounded fan-out is a storm.
        return FinishDeletePreflight(perPath.MergeBounded(PreValidateFanOutConcurrency), timeout,
            () =>
            {
                var pending = unanswered.Keys
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var sent = System.Threading.Volatile.Read(ref posted);
                var ex = DeleteStageTimeout(
                    DeleteStage.PreValidateDescendants,
                    $"the pre-flight fan-out for '{rootPath}' made no progress for "
                    + $"{timeout.TotalSeconds:0}s: {pending.Length} of {sent} posted "
                    + $"ValidateDeleteRequest(s) still outstanding ({descendants.Length} descendant(s) "
                    + $"planned, at most {PreValidateFanOutConcurrency} in flight). Each leg carries "
                    + $"its own {legTimeout.TotalSeconds:0}s bound and reports itself by name"
                    + (pending.Length == 0
                        ? string.Empty
                        : $": {string.Join(", ", pending.Take(10))}"
                          + (pending.Length > 10 ? $" (+{pending.Length - 10} more)" : string.Empty)));
                ex.Data[DeleteUnansweredDataKey] = (IReadOnlyList<string>)pending;
                return ex;
            });
    }

    /// <summary>
    /// What the delete pre-flight concluded for ONE node. Deliberately TRI-state: a check that
    /// could not be established is neither a grant (unsafe) nor a denial (a lie that files an
    /// availability incident as a policy decision) — same vocabulary and the same reasoning as
    /// <see cref="NodeRejectionReason.Unavailable"/> and <c>PermissionCheckOutcome.Undetermined</c>.
    /// Both non-<see cref="Allowed"/> verdicts refuse the delete; only the REPORT differs.
    /// </summary>
    private enum DeletePreflight
    {
        /// <summary>The caller may delete this node.</summary>
        Allowed,

        /// <summary>A verdict was reached and it is NO.</summary>
        Denied,

        /// <summary>No verdict was reached — the check faulted or produced nothing. Fail-CLOSED.</summary>
        Unestablished
    }

    /// <summary>
    /// The delete pre-flight for a single node: may <paramref name="userId"/> delete
    /// <paramref name="node"/>?
    ///
    /// <para>🚨 <b>The node type's registered <see cref="INodeTypeAccessRule"/> decides when there is
    /// one</b> — the SAME rule, resolved through the SAME <see cref="NodeTypeAccessRuleSet"/>, that
    /// <c>RlsNodeValidator</c> consults for Read/Create/Update/Delete (issue #2913). This used to
    /// demand <see cref="Permission.Delete"/> outright and never look at a rule, so a satellite's
    /// lifecycle was governed by two disagreeing answers: <c>SatelliteAccessRule</c> maps a
    /// satellite's Delete to <see cref="Permission.Update"/> on its <see cref="MeshNode.MainNode"/>
    /// (creating a satellite is a modification of its main node, and so is removing it), while this
    /// pre-flight demanded Delete. An <c>Editor</c> holds Update and not Delete — so an Editor
    /// could PUBLISH a satellite and then be refused when erasing it. "I can turn it on but not
    /// off" is the exact failure a revocable-consent feature exists to prevent.</para>
    ///
    /// <para><b>Nothing widens for a node type that has no rule.</b>
    /// <see cref="NodeTypeAccessRuleSet.Find"/> returning null means "no rule has an opinion", and
    /// the fallback below is byte-for-byte the previous check — <see cref="Permission.Delete"/> on
    /// <see cref="MeshNode.MainNode"/> (or the node's own path). Closed by default, unchanged.</para>
    ///
    /// <para><b>A rule that faults denies.</b> Its fault becomes
    /// <see cref="DeletePreflight.Unestablished"/> — the delete is refused. There is deliberately no
    /// <c>.Catch(_ =&gt; true)</c> shape anywhere on this path: the identical instinct on the
    /// security-fold twin is what made a group deny fail OPEN (#2011).</para>
    ///
    /// <para>The SYSTEM identity is decided before any rule is consulted, exactly as
    /// <c>RlsNodeValidator.Validate</c> does — so a rule never sees, and can never refuse, the
    /// cascade commit that runs as infrastructure. Behaviour is unchanged: the permission fold
    /// already short-circuits System to <see cref="Permission.All"/>.</para>
    /// </summary>
    private static IObservable<(DeletePreflight Verdict, string? Detail)> CheckDeletePermissionForNode(
        IMessageHub hub,
        string userId,
        MeshNode node,
        DeleteNodeRequest request,
        AccessContext? deliveryAccessContext,
        ILogger logger)
    {
        if (userId == WellKnownUsers.System)
            return Observable.Return((DeletePreflight.Allowed, (string?)null));

        // 🚨 NodeTypeAccessRuleGate.Find, not a direct NodeTypeAccessRuleSet lookup — the delivery
        // gate resolves through the same call (#3061), so "which rule governs this?" has exactly
        // one implementation on both seams.
        var accessRule = NodeTypeAccessRuleGate.Find(hub, node.NodeType, NodeOperation.Delete);

        return accessRule is null
            ? CheckDeletePermissionByPath(hub, userId, node, logger)
            : CheckDeletePermissionByRule(hub, userId, node, request, deliveryAccessContext, accessRule, logger);
    }

    /// <summary>
    /// The rule-governed leg of <see cref="CheckDeletePermissionForNode"/>. The context is built
    /// exactly as <see cref="RunDeletionValidatorsWithWarningsObs"/> builds it, so the rule sees the
    /// same inputs on both paths — including the DELIVERY's AccessContext, which is the only copy
    /// that survives the scheduler hops between handler entry and here.
    ///
    /// <para>🚨 The evaluation itself lives in <see cref="NodeTypeAccessRuleGate.Evaluate"/>, shared
    /// with the <c>[RequiresPermission]</c> DELIVERY gate (issue #3061). When it was written out
    /// here, the gate — which runs FIRST — never consulted a rule at all, and refused every
    /// satellite delete the rule permits.</para>
    /// </summary>
    private static IObservable<(DeletePreflight Verdict, string? Detail)> CheckDeletePermissionByRule(
        IMessageHub hub,
        string userId,
        MeshNode node,
        DeleteNodeRequest request,
        AccessContext? deliveryAccessContext,
        INodeTypeAccessRule accessRule,
        ILogger logger)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Delete,
            Node = node,
            Request = request,
            AccessContext = deliveryAccessContext ?? accessService?.Context ?? accessService?.CircuitContext,
            DeleteCascadeRootPath = request.CascadeRootPath ?? request.Path
        };

        // 🚨 THROUGH NodeTypeAccessRuleGate, never a local copy of the evaluation — issue #3061.
        // The three terminals (verdict / fault / completed-without-emitting), the
        // TakeDecisionOutsideGate hop and the "detail names the exception TYPE, never its message"
        // rule used to be written out HERE, which is exactly how this seam and the DELIVERY gate
        // came to answer the same question two ways. Both now call the same evaluation; the only
        // thing that stays local is the projection onto this method's own vocabulary.
        return NodeTypeAccessRuleGate.EvaluateUnlessLocked(hub, accessRule, context, userId, logger)
            .Do(outcome =>
            {
                if (!outcome.IsGranted && !outcome.IsUndetermined)
                    logger.LogDebug(
                        "[DeleteNode] rule-denied for {User} on {Path} (the {NodeType} access rule refused)",
                        userId, node.Path, node.NodeType);
            })
            // FAIL CLOSED on both non-granted legs, and say WHICH one it was: a rule reaches the
            // same starve-able permission fold every other check does, so "it refused" and "it could
            // not reach a verdict" are different facts and only the first is about the caller.
            .Select(outcome => outcome.IsGranted
                ? (DeletePreflight.Allowed, (string?)null)
                : outcome.IsUndetermined
                    ? (DeletePreflight.Unestablished, outcome.UndeterminedReason)
                    : (DeletePreflight.Denied, (string?)null));
    }

    /// <summary>
    /// The default leg of <see cref="CheckDeletePermissionForNode"/> — used when NO
    /// <see cref="INodeTypeAccessRule"/> governs the node type. Demands
    /// <see cref="Permission.Delete"/> on the node's primary path, i.e. closed by default.
    /// </summary>
    private static IObservable<(DeletePreflight Verdict, string? Detail)> CheckDeletePermissionByPath(
        IMessageHub hub,
        string userId,
        MeshNode node,
        ILogger logger)
    {
        var pathToCheck = node.MainNode ?? node.Path;

        // 🚨 TakeDecisionOutsideGate, NOT a bare Take(1) — issue #899.
        //
        // Take(1) is still required (GetEffectivePermissions rides the live AccessAssignment
        // synced query and is hot, so without it the chain never completes and the handler
        // hangs), but it is NOT sufficient. HandleDeleteNodeRequest chains
        // `.SelectMany(verdict => <the entire delete pipeline>)` onto this, and on a warm
        // permission cache the fold emits synchronously during Subscribe while holding its
        // CombineLatest gate — so the validator run, the storage delete, the cache
        // invalidation and the change-feed publish ALL ran inside that lock. Two per-node
        // hubs deleting concurrently (a recursive space delete fans one DeleteNodeRequest per
        // leaf) then acquired {own fold gate, shared synced-query gate} in opposite orders and
        // deadlocked: both action blocks parked forever and the delete posted neither a
        // DeleteNodeResponse nor a failure.
        //
        // The decision is unchanged — still taken inside the fold; only the pipeline that
        // follows is moved off the gate.
        return hub.GetEffectivePermissions(pathToCheck, userId)
            .TakeDecisionOutsideGate()
            .Select(perms =>
            {
                var denied = !DeletePermission.RequiredFor(node.Path).IsMetBy(perms);
                if (denied)
                    logger.LogDebug(
                        "[DeleteNode] permission-denied for {User} on {Path} (effective={Perms})",
                        userId, node.Path, perms);
                return ((DeletePreflight Verdict, string? Detail)?)
                    (denied ? DeletePreflight.Denied : DeletePreflight.Allowed, null);
            })
            // 🚨 A fold that COMPLETES WITHOUT EMITTING is not a grant — and it was not even a
            // response: with no emission the caller's SelectMany ran nothing, so the delete posted
            // NEITHER a DeleteNodeResponse nor a failure and the caller waited out its own timeout.
            // Same third terminal RlsNodeValidator grew for the same fold (#2742). Lazy by
            // construction so the message is composed only when it is used.
            .DefaultIfEmpty()
            .Select(outcome => outcome
                ?? (DeletePreflight.Unestablished,
                    $"the effective-permission read of '{pathToCheck}' completed without producing a "
                    + "verdict (a source of the permission fold emitted nothing)"));
    }

    /// <summary>
    /// Default handler for <see cref="ValidateDeleteRequest"/>. Fetches the target node
    /// (via <see cref="IStorageAdapter"/>), runs the hub's registered
    /// <see cref="INodeValidator"/> chain for <see cref="NodeOperation.Delete"/>, and
    /// returns the first validator failure as an Error (empty Warnings in the default
    /// implementation — custom hubs can override this handler to emit Warnings).
    ///
    /// <para>🚨 Everything here runs on a CONTRACTED rung, never the operation budget — issue
    /// #1198. This handler exists only to answer a caller's pre-flight fan-out, which is already
    /// holding a bound open; bounding the read at that same value meant the descendant could never
    /// be the one to give up, so its answer — the only one that knows which node and which read —
    /// was always discarded in favour of the caller's anonymous "N descendants did not answer".</para>
    ///
    /// <para>🚨 <b>And the rung moved one deeper when the caller's fan-out gained a PER-LEG bound.</b>
    /// The leg the caller holds open around this exchange is itself
    /// <see cref="MeshOperationOptions.NestedTimeout"/>; a handler bounded at that same value can
    /// never fire first, because the caller's clock starts one post, one route and one activation
    /// earlier. So this takes <c>Nest(NestedTimeout)</c> — one rung inside the leg — and the
    /// ordering stage &gt; leg &gt; answer holds by construction rather than by coincidence. That is
    /// the same argument, applied one level out, that <see cref="MeshOperationOptions"/> states for
    /// the ladder as a whole.</para>
    /// </summary>
    /// <summary>
    /// The owner's half of the version-guarded delete's commit/abort message (#6856): releases the
    /// seal this hub took when it confirmed the version (<see cref="CompareLiveVersionInOwnerTurn"/>).
    /// A seal this process does not hold — already released by a teardown, or never taken — is a no-op.
    /// </summary>
    private static IMessageDelivery HandleReleaseDeleteSeal(
        IMessageHub hub,
        IMessageDelivery<ReleaseDeleteSeal> request)
    {
        var release = request.Message;
        var registry = hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();
        var logger = hub.ServiceProvider.GetRequiredService<ILogger<MeshNode>>();
        void Answer(bool released)
        {
            logger.LogDebug("[DeleteNode] owner seal release path={Path} seal={SealId} outcome={Outcome} released={Released}",
                release.Path, release.SealId, release.Outcome, released);
            hub.Post(new ReleaseDeleteSealResponse(released), o => o.ResponseFor(request));
        }

        if (!RecentlyDeletedRegistry.IsKnownSealOutcome(release.Outcome))
        {
            // An open vocabulary: an unknown outcome is reported, and it releases nothing.
            logger.LogWarning("[DeleteNode] seal release for '{Path}' names the unknown outcome '{Outcome}' — "
                + "the seal is left in place until a known outcome or the owner's teardown releases it",
                release.Path, release.Outcome);
            Answer(false);
            return request.Processed();
        }
        if (registry?.ReleaseOwnerDeleteSeal(release.SealId, release.Path, release.Outcome) == true)
        {
            // A seal whose owner was torn down may still be fencing: answer once it settled, so the
            // delete's success never reaches its caller while the fence could still write the row.
            registry.OwnerSealSettled(release.SealId).Take(1).Subscribe(
                _ => Answer(true),
                ex =>
                {
                    logger.LogWarning(ex, "[DeleteNode] seal {SealId} for '{Path}' did not settle", release.SealId, release.Path);
                    Answer(true);
                });
            return request.Processed();
        }
        // No seal held. On the node's OWN hub an abort may have overtaken the version check (the
        // deleter got no answer and addressed the node), and it then leaves a mark that makes the check
        // refuse the seal. The mark is STATE a message creates, so it is created only for a sender who
        // may delete this node — checked here, explicitly, since the message itself carries no
        // permission attribute. The second release call re-reads the registry, so a seal taken while
        // the check ran is released rather than marked.
        var onOwner = string.Equals(hub.Address.Path, release.Path, StringComparison.OrdinalIgnoreCase);
        var userId = request.AccessContext?.ObjectId;
        if (registry is null || !onOwner || string.IsNullOrEmpty(userId)
            || !string.Equals(release.Outcome, DeleteSealOutcome.Aborted, StringComparison.Ordinal))
        {
            Answer(false);
            return request.Processed();
        }
        var bind = (Func<IDisposable, IDisposable>)hub.RegisterForDisposalDetachable;
        // 🚨 The SAME verdict the delete itself takes (CheckDeletePermissionForNode — the node type's
        // Delete rule when it declares one, DeletePermission.RequiredFor otherwise), so every deleter
        // the delete admits — a comment's author without Update included — can leave its early-abort
        // mark, and nobody else can.
        var abortPersistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        (abortPersistence is null
                ? Observable.Return<MeshNode?>(null)
                : ReadNodeAuthoritative(hub, abortPersistence, release.Path))
            .SelectMany(node => node is null
                ? hub.CheckPermissionOutcome(release.Path, userId, DeletePermission.RequiredFor(release.Path)).TakeDecisionOutsideGate()
                : CheckDeletePermissionForNode(hub, userId, node, new DeleteNodeRequest(release.Path), request.AccessContext, logger)
                    .Select(verdict => verdict.Verdict == DeletePreflight.Allowed
                        ? PermissionCheckOutcome.Granted
                        : PermissionCheckOutcome.Denied))
            .Take(1)
            .Subscribe(
                outcome => Answer(outcome.IsGranted
                    && registry.ReleaseOwnerDeleteSeal(release.SealId, release.Path, release.Outcome, bind)),
                ex =>
                {
                    logger.LogWarning(ex, "[DeleteNode] early abort for '{Path}' (seal {SealId}): the sender's "
                        + "delete permission could not be checked — no mark left", release.Path, release.SealId);
                    Answer(false);
                });
        return request.Processed();
    }

    private static IMessageDelivery HandleValidateDeleteRequest(
        IMessageHub hub,
        IMessageDelivery<ValidateDeleteRequest> request)
    {
        var logger = hub.ServiceProvider.GetRequiredService<ILogger<MeshNode>>();
        var persistence = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var opts = hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions();
        var path = request.Message.Path;

        // 🚨 EVERYTHING the answer needs is taken HERE, at handler entry, while this hub is
        // provably alive — never inside the continuation after the storage read. This handler runs
        // on the DESCENDANT's own per-node hub, which the pre-flight activates by posting to it; an
        // activation can cold-compile its NodeType, the resulting Release recycles the type's
        // dependency network, and that cascade can dispose THIS hub while the read is in flight.
        // Measured on memex.systemorph.com: ~15 leaves of one DeleteSpace answered "Validation
        // error: Instances cannot be resolved … LifetimeScope … already been disposed" and the
        // whole delete was refused. See DisposedScopeAndDyingHubs → "A pre-flight on a hub a
        // recycle disposes".
        //
        // Hoisting is NOT the whole fix, and that page says why: INodeValidator is scoped PER HUB,
        // so a validator resolved here can still reach back into the dead scope from its own body.
        // What the hoist buys is that the CONTINUATION no longer faults on its own; what makes the
        // outcome correct is the teardown classification in the Catch below, which answers such a
        // fault as the transient ShuttingDown the pre-flight re-asks on — never as a validation
        // verdict about the caller's delete.
        var validators = DeletionValidators(hub);
        // The DELIVERY's AccessContext first — the same order the root-node runner uses, and for
        // the same reason: the ambient AsyncLocal does not survive the hop onto the storage read's
        // thread, and the pre-flight stamps the caller's identity on this delivery explicitly.
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var accessContext = request.AccessContext ?? accessService?.Context ?? accessService?.CircuitContext;
        // Captured, never re-read later: Configuration.ParentHub re-resolves from the parent's
        // ServiceProvider, which is the DI touch a teardown path must not make.
        var parent = hub.Configuration.ParentHub;

        // One rung inside the caller's per-leg bound — see the remarks above. Derived, so the
        // ordering cannot drift apart again: there is nothing to drift against.
        var nested = opts.Nest(opts.NestedTimeout);

        // 🚨 The OWNER-TURN half of a version-guarded delete (#6673): compare against the LIVE
        // version, in the commit turn, and nothing else — see ValidateDeleteRequest.ExpectedVersion.
        if (request.Message.ExpectedVersion is { } expectedVersion)
        {
            // The owner's seal (#6856) is taken in the comparing turn itself, so the registry is
            // resolved here, while this hub is provably alive.
            var sealRegistry = request.Message.SealId is null
                ? null
                : hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();
            // Where the deleter sends its commit/abort: this PROCESS's node-operation hub, which still
            // resolves after the row is gone (the node's own address does not).
            var sealReleaseAddress = sealRegistry is null ? null : hub.NodeOperationTarget();
            // The store fence the seal runs if this activation is torn down while it holds it — the
            // store and options resolved now, while this hub is alive.
            var jsonOptions = hub.JsonSerializerOptions;
            // The fence's store I/O runs on the I/O pool, off every hub and off the seal lane; only
            // its completion returns to the lane, as a command.
            var fencePool = sealRegistry is null
                ? null
                : hub.ServiceProvider.GetService<MeshWeaver.Mesh.Threading.IoPoolRegistry>()?.Get(OwnerDeleteFencePool);
            Func<MeshNode, Func<Func<bool>, IObservable<bool>>>? fenceFor = sealRegistry is null
                ? null
                : confirmed => stop => fencePool is null
                    ? FenceTheConfirmedRow(persistence, confirmed, jsonOptions, logger, stop, sealRegistry)
                    : fencePool.InvokeObservable(_ => FenceTheConfirmedRow(persistence, confirmed, jsonOptions, logger, stop, sealRegistry));
            CompareLiveVersionInOwnerTurn(hub, path, expectedVersion, nested, request.Message.SealId, sealRegistry,
                    sealReleaseAddress, fenceFor)
                .Select(answer => (object)answer)
                // 🚨 Teardown is classified exactly as the validator branch below classifies it
                // (#6750): ShuttingDown, which RideOutRecyclingLeaf re-asks on — never Unavailable,
                // which would fail the guarded delete over a recycle nobody asked for.
                .Catch((Exception ex) => Observable.Return(
                    OwnerTurnFaultAnswer(hub, request, path, ex, logger)))
                // One-shot: the chain answers once and completes, so a terminal error arm is
                // correct here — it reports a fault the Catch above did not turn into an answer.
                .Subscribe(
                    answer => AnswerFromLiveOrParent(hub, parent, request, answer, logger),
                    ex => logger.LogWarning(ex,
                        "[ValidateDelete] {Path}: the live-version check produced no answer — "
                        + "the caller's leg bound reports it", path));
            return request.Processed();
        }

        var existingNodeObs = persistence.Read(path, hub.JsonSerializerOptions);

        // Running validators against a fabricated DeleteNodeRequest keeps
        // RunDeletionValidatorsObs unchanged — every validator sees the same inputs it
        // would see during the real delete.
        var proxyDeleteRequest = new DeleteNodeRequest(path);

        existingNodeObs
            .Timeout(nested, Observable.Defer(() => Observable.Throw<MeshNode?>(
                new TimeoutException(
                    $"[ValidateDelete] storage did not return the node at '{path}' within "
                    + $"{nested.TotalSeconds:0}s"))))
            .SelectMany(node =>
            {
                if (node == null)
                    return Observable.Return<object>(
                        ValidateDeleteResponse.FromError(
                            $"Node not found at path: {path}",
                            NodeDeletionRejectionReason.NodeNotFound));

                return RunDeletionValidatorsObs(
                        validators, accessContext, node, proxyDeleteRequest, request.Message.RootPath)
                    .Select(err => (object)(err is null
                        ? ValidateDeleteResponse.Ok()
                        // 🚨 Carry the REASON, not just the text. RunDeletionValidatorsObs already
                        // distinguishes an availability failure from a verdict (#1446), and
                        // flattening every descendant refusal into ValidationFailed here re-made
                        // exactly the mistake that fix exists to stop: an unestablished permission
                        // check reported as a policy decision, so nobody looks for the starved read.
                        : ValidateDeleteResponse.FromError(
                            err.Value.ErrorMessage ?? "Validation failed", err.Value.Reason)));
            })
            .Catch((Exception ex) =>
            {
                // 🚨 TEARDOWN IS NOT A VERDICT. A fault that exists only because THIS activation is
                // going away says nothing about whether the node may be deleted, and answering it
                // as ValidationFailed refused a whole DeleteSpace over a recycle nobody asked for.
                // HubDisposingException.IsDisposedContainer already states the rule: a hub whose
                // scope has been closed cannot serve anything, so the delivery is answered as
                // RETRYABLE. The pre-flight rides that out and re-asks the fresh activation.
                if (IsTeardownOfThisHub(hub, ex))
                    return Observable.Return<object>(TeardownNack(hub, request, path, ex, logger));

                logger.LogWarning(ex, "[ValidateDelete] {Path} failed — treating as error", path);
                return Observable.Return<object>(
                    ValidateDeleteResponse.FromError(
                        $"Validation error: {ex.Message}",
                        // A read that ran out of time did not DECIDE anything — same vocabulary as
                        // NodeRejectionReason.Unavailable one level in.
                        ex is TimeoutException
                            ? NodeDeletionRejectionReason.Unavailable
                            : NodeDeletionRejectionReason.ValidationFailed));
            })
            .Subscribe(answer => AnswerFromLiveOrParent(hub, parent, request, answer, logger));

        return request.Processed();
    }

    /// <summary>
    /// Runs the create-validator chain — every <see cref="INodeValidator"/> that takes part in a
    /// create — for <paramref name="node"/> under <paramref name="accessContext"/>, exactly as
    /// <see cref="CreateNodeRequest"/> runs it. Emits the first refusal, or <c>null</c> when every
    /// validator lets the create through.
    /// <para>For create paths that do not go through <see cref="CreateNodeRequest"/> — a
    /// <c>MeshNode</c> entering a workspace collection through a <c>DataChangeRequest</c> — so that
    /// they are answerable to the same guards. Validators are resolved on the caller's thread.</para>
    /// </summary>
    internal static IObservable<(LocalizableText? Refusal, NodeCreationRejectionReason Reason)?> RunCreationValidators(
        this IMessageHub hub, MeshNode node, AccessContext? accessContext)
        => RunCreationValidatorsObs(hub, node, new CreateNodeRequest(node), accessContext);

    /// <summary>
    /// Runs the delete-validator chain — every <see cref="INodeValidator"/> that takes part in a
    /// delete — for <paramref name="node"/> under <paramref name="accessContext"/>, exactly as
    /// <see cref="DeleteNodeRequest"/> runs it for a single (non-recursive) delete. Emits the first
    /// refusal, or <c>null</c> when every validator lets the delete through.
    /// <para>For delete paths that do not go through <see cref="DeleteNodeRequest"/> — a
    /// <c>MeshNode</c> leaving a workspace collection through a <c>DataChangeRequest</c> — so that
    /// they are answerable to the same guards. Validators are resolved on the caller's thread.</para>
    /// </summary>
    internal static IObservable<(string? ErrorMessage, NodeDeletionRejectionReason Reason)?> RunDeletionValidators(
        this IMessageHub hub, MeshNode node, AccessContext? accessContext)
        => RunDeletionValidatorsObs(DeletionValidators(hub), accessContext, node, new DeleteNodeRequest(node.Path));

    /// <summary>
    /// Every registered <see cref="INodeValidator"/> that takes part in a delete, resolved NOW.
    /// Call it where the hub is known to be alive — at handler entry — never from a continuation.
    /// </summary>
    private static IReadOnlyList<INodeValidator> DeletionValidators(IMessageHub hub)
        => hub.ServiceProvider.GetServices<INodeValidator>()
            .Where(v => v.SupportedOperations.Count == 0
                        || v.SupportedOperations.Contains(NodeOperation.Delete))
            .ToList();

    /// <summary>
    /// Whether <paramref name="ex"/> is THIS hub going away rather than a fault of the work: the
    /// hub has left service, the fault is a <see cref="HubDisposingException"/> raised for THIS
    /// hub's address (<see cref="ActivityControlPlaneExtensions.IsOwnHubDisposing(Exception, Address)"/> — another
    /// hub's typed disposal is that hub's business and stays a real failure here), or it is the DI
    /// container's "scope already disposed" and the hub's own scope confirms it
    /// (<see cref="ScopeTeardown.IsTerminatedByScopeTeardown"/> — the probe that keeps an unrelated
    /// disposed dependency from being mistaken for a teardown).
    /// </summary>
    /// <summary>
    /// The answer a <see cref="ValidateDeleteRequest"/> gets when THIS activation is being torn
    /// down under it: a <see cref="ErrorType.ShuttingDown"/> nack, the retryable promise
    /// <see cref="RideOutRecyclingLeaf{T}"/> re-asks the fresh activation on. Never a verdict.
    /// </summary>
    private static DeliveryFailure TeardownNack(
        IMessageHub hub, IMessageDelivery request, string path, Exception ex, ILogger logger)
    {
        logger.LogInformation(
            "[ValidateDelete] {Path}: this activation was disposed while validating "
            + "({Error}) — answering ShuttingDown so the pre-flight re-asks the fresh "
            + "activation; this is not a verdict about the delete",
            path, ex.GetType().Name);
        return new DeliveryFailure(request)
        {
            ErrorType = ErrorType.ShuttingDown,
            Message = ShutdownNack.RetryForTheAuthoritativeAnswer(
                hub.Address,
                $"{ShutdownNack.FormatActivationTag(hub)}, {ex.GetType().Name}",
                $"cannot finish ValidateDeleteRequest for '{path}'")
        };
    }

    /// <summary>
    /// The answer of the OWNER-TURN half of a version-guarded delete when its live-version
    /// comparison faulted (#6750): a teardown of this activation is the retryable
    /// <see cref="TeardownNack"/>, exactly as the validator branch answers it; any other fault is
    /// no verdict — <see cref="NodeDeletionRejectionReason.Unavailable"/>.
    /// </summary>
    internal static object OwnerTurnFaultAnswer(
        IMessageHub hub, IMessageDelivery request, string path, Exception ex, ILogger logger)
        => IsTeardownOfThisHub(hub, ex)
            ? TeardownNack(hub, request, path, ex, logger)
            : ValidateDeleteResponse.FromError(
                $"the live-version check of '{path}' failed: {ex.Message}",
                NodeDeletionRejectionReason.Unavailable);

    private static bool IsTeardownOfThisHub(IMessageHub hub, Exception ex)
        => hub.IsShuttingDown
           || hub.RunLevel > MessageHubRunLevel.Started
           || FaultClassifier.Classify(ex, new TeardownContext(hub.IsServiceScopeDisposed, hub.Address)).IsTeardown;

    /// <summary>
    /// Posts the answer to <paramref name="request"/> from this hub while it can still post, and
    /// through its PARENT once <c>RunLevel &gt;= DisposeHostedHubs</c> has closed its own gate — the
    /// same carrier <c>MessageService.NackThroughParent</c> uses. Correlation rides
    /// <c>ResponseFor</c>'s RequestId, never the posting hub's identity, so the caller cannot tell
    /// the difference. Without it an answer computed on an activation a recycle disposed was
    /// dropped, and the caller waited out its whole leg for nothing.
    /// </summary>
    private static void AnswerFromLiveOrParent(
        IMessageHub hub, IMessageHub? parent, IMessageDelivery request, object answer, ILogger logger)
    {
        try
        {
            if (hub.RunLevel < MessageHubRunLevel.DisposeHostedHubs)
            {
                hub.Post(answer, o => o.ResponseFor(request));
                return;
            }
            if (parent is not null && parent.RunLevel < MessageHubRunLevel.DisposeHostedHubs)
            {
                parent.Post(answer, o => o.ResponseFor(request));
                return;
            }
            logger.LogDebug(
                "[NodeOperation] no live carrier for the answer to {RequestId} from {Address} "
                + "(hub {RunLevel}, parent {ParentRunLevel}) — the caller's leg bound reports it",
                request.Id, hub.Address, hub.RunLevel, parent?.RunLevel);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[NodeOperation] posting the answer to {RequestId} from {Address} failed",
                request.Id, hub.Address);
        }
    }

    /// <summary>
    /// Emits the rejection reason when the node is a privileged grant on a SYSTEM-OWNED partition
    /// — a ONE-WAY GitSync; a bijective one is the working copy and grants are legal there — else
    /// <c>null</c>. See <see cref="AccessAssignmentGuard.IsForbiddenOnSystemOwned"/>
    /// for why that shape is refused.
    ///
    /// <para><b>The storage read is paid for only by the shape that can fail.</b> The pure checks
    /// run first — node type, grant path, and whether the assignment confers write at all — so the
    /// hot path (an entitlement's <c>Viewer</c> grant, written on every enrollment) never touches
    /// persistence. Only an Admin/Editor grant costs the one <c>{partition}/_GitSync</c> read, which
    /// is the same probe <c>EnsurePartitionBootstrap</c> already performs on this path.</para>
    ///
    /// <para>Content is materialised through the TYPED accessor, never a raw <c>JsonElement</c>
    /// test: a grant arrives typed on the hub that owns it, as <c>JsonObject</c> from the node
    /// builders, and as <c>JsonElement</c> over the wire — and a shape test that misses would read
    /// "no roles", i.e. silently allow exactly what this guard exists to refuse.</para>
    /// </summary>
    private static IObservable<LocalizableText?> SystemOwnedGrantRejection(IMessageHub hub, MeshNode node)
    {
        if (!string.Equals(node.NodeType, AccessAssignmentGuard.AccessAssignmentNodeType,
                StringComparison.OrdinalIgnoreCase))
            return Observable.Return<LocalizableText?>(null);

        var scope = AccessAssignmentGuard.ScopeFromPath(node.Path);
        if (string.IsNullOrEmpty(scope))
            return Observable.Return<LocalizableText?>(null);

        var assignment = node.ContentAs<AccessAssignment>(hub.JsonSerializerOptions);
        if (!AccessAssignmentGuard.ConfersWriteAccess(assignment))
            return Observable.Return<LocalizableText?>(null);

        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (persistence is null)
            return Observable.Return<LocalizableText?>(null);

        var partition = AccessAssignmentGuard.PartitionOf(scope);
        return ReadNodeAuthoritative(hub, persistence, AccessAssignmentGuard.SyncConfigPath(partition))
            .Select(sync => AccessAssignmentGuard.SystemOwnedRefusal(
                node, assignment,
                systemOwned: AccessAssignmentGuard.IsSystemOwned(sync, hub.JsonSerializerOptions)));
    }

    /// <summary>
    /// The broad-grant guard at a write boundary (<see cref="BroadGrantGuard"/>): emits the refusal
    /// when the write is a broad grant that no executing governed activity accounts for AND the
    /// guard enforces, else <c>null</c>. In <see cref="BroadGrantMode.LogOnly"/> (the default for
    /// the first week) it only logs <c>[BroadGrantGuard] WOULD REFUSE</c> — one line per finding,
    /// naming the seat, the shape, the subject and the writer, so the inventory of writers that
    /// still need to stamp their context is a single grep.
    ///
    /// <para>The pure predicate runs first, so the hot path (an ordinary node, a user's own
    /// grant) costs nothing; only a finding that CLAIMS a governed activity pays the one read of
    /// the activity node.</para>
    /// </summary>
    private static IObservable<LocalizableText?> BroadGrantRejection(
        IMessageHub hub, MeshNode node, AccessContext? writer, string seat, ILogger logger)
    {
        var configuration = hub.ServiceProvider.GetService<IConfiguration>();
        var mode = BroadGrantGuard.Mode(configuration);
        if (mode == BroadGrantMode.Off)
            return Observable.Return<LocalizableText?>(null);

        var assignment = string.Equals(node.NodeType, AccessAssignmentGuard.AccessAssignmentNodeType,
                StringComparison.OrdinalIgnoreCase)
            ? node.ContentAs<AccessAssignment>(hub.JsonSerializerOptions)
            : null;
        if (BroadGrantGuard.EvaluateWrite(node, assignment, writer, hub.JsonSerializerOptions) is not { } finding)
            return Observable.Return<LocalizableText?>(null);

        var claimed = BroadGrantGuard.ClaimedActivity(node, writer, hub.JsonSerializerOptions);
        var allowed = BroadGrantGuard.GovernedStandards(configuration);
        var verified = claimed is null
            ? Observable.Return(false)
            : hub.IsGovernedActivityExecuting(claimed, allowed);

        return verified.Select(governed =>
        {
            if (governed)
            {
                logger.LogInformation(
                    "[BroadGrantGuard] governed {Kind} {Path} subject={Subject} writer={Writer} seat={Seat} governedBy={Activity}",
                    finding.Kind, finding.Path, finding.Subject, finding.Writer, seat, claimed);
                return null;
            }
            logger.LogWarning(
                "[BroadGrantGuard] WOULD REFUSE {Kind} {Path} subject={Subject} writer={Writer} onBehalfOf={OnBehalfOf} seat={Seat} governedBy={Activity} mode={Mode}",
                finding.Kind, finding.Path, finding.Subject, finding.Writer, writer?.OnBehalfOf, seat, claimed, mode);
            return mode == BroadGrantMode.Enforce ? BroadGrantGuard.Refusal(finding) : (LocalizableText?)null;
        });
    }

    /// <summary>
    /// The governed-claim check at a write boundary: emits the refusal when the write INTRODUCES a
    /// <c>governedBy</c> back-reference (<see cref="BroadGrantGuard.IntroducedClaim"/>) that its
    /// writer does not account for — the writer's context is not that activity, or the activity is
    /// not executing an allowlisted standard — AND the guard enforces, else <c>null</c>. In
    /// <see cref="BroadGrantMode.LogOnly"/> it logs <c>[BroadGrantGuard] WOULD REFUSE GovernedClaim</c>.
    ///
    /// <para>Any node type. The broad-grant guard sees grants and policies; a node a control plane
    /// ACTS on because it names an activity (<c>Admin/Provision/{package}</c>) is the same claim,
    /// and without this check its <c>governedBy</c> was whatever its creator typed.</para>
    /// </summary>
    private static IObservable<LocalizableText?> GovernedClaimRejection(
        IMessageHub hub, MeshNode node, MeshNode? existing, AccessContext? writer, string seat, ILogger logger)
    {
        var configuration = hub.ServiceProvider.GetService<IConfiguration>();
        var mode = BroadGrantGuard.Mode(configuration);
        if (mode == BroadGrantMode.Off
            || BroadGrantGuard.IntroducedClaim(node, existing, hub.JsonSerializerOptions) is not { } claim)
            return Observable.Return<LocalizableText?>(null);

        var verified = BroadGrantGuard.WriterIsClaimedActivity(claim, writer)
            ? hub.IsGovernedActivityExecuting(claim, BroadGrantGuard.GovernedStandards(configuration))
            : Observable.Return(false);

        return verified.Select(governed =>
        {
            if (governed)
                return null;
            logger.LogWarning(
                "[BroadGrantGuard] WOULD REFUSE GovernedClaim {Path} nodeType={NodeType} claims={Activity} writer={Writer} writerGovernedBy={WriterActivity} seat={Seat} mode={Mode}",
                node.Path, node.NodeType, claim, writer?.ObjectId, writer?.GovernedBy, seat, mode);
            return mode == BroadGrantMode.Enforce ? BroadGrantGuard.ClaimRefusal(node.Path, claim, writer) : (LocalizableText?)null;
        });
    }

    /// <summary>
    /// What the governed activity at <paramref name="activityPath"/> IS — standard, state, signed
    /// inputs (<see cref="GovernedActivityFacts"/>) — read authoritatively from storage, the same
    /// identity-independent read the write boundary's verifier uses. Emits null when there is no
    /// such activity or it cannot be read. Cold; emits once; never throws.
    ///
    /// <para>For a control plane that acts on a governed node AFTER it was written: decide on
    /// <see cref="GovernedActivityFacts.HasStarted"/> and on the signed inputs, never on
    /// <see cref="GovernedActivityFacts.IsExecuting"/> — the activity may have finished in between.</para>
    /// </summary>
    public static IObservable<GovernedActivityFacts?> ReadGovernedActivity(this IMessageHub hub, string activityPath)
    {
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (persistence is null || string.IsNullOrWhiteSpace(activityPath))
            return Observable.Return<GovernedActivityFacts?>(null);
        return ReadNodeAuthoritative(hub, persistence, activityPath.Trim())
            .Select(activity => GovernedActivityFacts.Read(activity, hub.JsonSerializerOptions))
            .Take(1)
            .DefaultIfEmpty(null)
            .Catch((Exception _) => Observable.Return<GovernedActivityFacts?>(null));
    }

    /// <summary>
    /// 🚨 THE entitlement to relocate <paramref name="sourcePath"/> to <paramref name="targetPath"/>
    /// WITH ITS AUTHORSHIP. ONE function, so the move, the copy handler's <c>PreserveAuthorship</c>
    /// gate and the create handler's <c>AuthorshipFrom</c> gate cannot drift apart. Cold; emits once.
    ///
    /// <para>Two conditions, both checked on the source NODE (so a node-level deny holds). First, the
    /// caller may DELETE the source — the demand <see cref="DeletePermission.RequiredFor"/> sets: Update
    /// or Delete for ordinary content (policy <c>delete-suffices-for-content</c>) — and may carry its
    /// content, which is that same Update-or-Delete on the source. A caller who holds that on the node
    /// could edit or remove it in place, so carrying its authorship within the partition grants nothing
    /// they do not already have. Second, the relocation must not
    /// hand the caller a node authored by someone else in a place the source's governance does not
    /// cover: <see cref="AccessContextScope"/> impersonates <see cref="MeshNode.CreatedBy"/>, so an
    /// Editor (who deletes content with Update) who could carry an administrator's authorship into a
    /// partition of their own would have owner-scoped work run AS that administrator. So the target
    /// must be in the SAME partition as the source — the node stays under the governance that
    /// already covered it, and the caller gains nothing they could not do by editing it in place — or
    /// the caller must hold <see cref="Permission.Delete"/> itself (an administrator) on the source.
    /// Anything else is refused — and so is the move: a move never re-authors a node, because its
    /// resumability and its relocation provenance both rest on the stamps travelling verbatim.</para>
    /// </summary>
    private static IObservable<PermissionCheckOutcome> MoveEntitlement(
        IMessageHub hub, string sourcePath, string targetPath, AccessContext? caller = null)
        => Observable.Defer(() =>
        {
            // The caller is resolved ONCE, here, while the subscribing turn still holds it — every
            // check below is explicit about whom it asks about.
            var accessService = hub.ServiceProvider.GetService<AccessService>();
            var context = caller ?? accessService?.Context ?? accessService?.CircuitContext;
            var userId = context?.ObjectId;
            if (string.IsNullOrEmpty(userId))
                return Observable.Return(PermissionCheckOutcome.Denied);
            var logger = hub.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("MeshWeaver.Mesh.Services.IMeshCatalog");
            var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();

            // 🚨 Checked on the SOURCE NODE itself, never only its namespace, and through the SAME
            // rule-aware verdict the delete pre-flight takes (CheckDeletePermissionForNode): a
            // node-level deny holds, and a node type whose own rule decides Delete (a satellite, a
            // comment) is asked that rule rather than the rule-less default. CreateNodeRequest.
            // AuthorshipFrom is caller-settable and reads the stamps straight from storage, so a
            // namespace-only check would let a caller denied the source borrow its author.
            var mayDelete = (persistence is null
                    ? Observable.Return<MeshNode?>(null)
                    : ReadNodeAuthoritative(hub, persistence, sourcePath))
                // A node type that declares a Delete rule is asked that rule; every other source is
                // checked on ITS OWN path — never its MainNode, which the rule-less delete fallback
                // consults, so a deny on a sibling such as 'Acme/Doc/_Meta' holds here.
                .SelectMany(node => node is null || NodeTypeAccessRuleGate.Find(hub, node.NodeType, NodeOperation.Delete) is null
                    ? hub.CheckPermissionOutcome(sourcePath, userId, DeletePermission.RequiredFor(sourcePath)).TakeDecisionOutsideGate()
                    : CheckDeletePermissionForNode(hub, userId, node, new DeleteNodeRequest(sourcePath), context, logger)
                        .Select(verdict => verdict.Verdict switch
                        {
                            DeletePreflight.Allowed => PermissionCheckOutcome.Granted,
                            DeletePreflight.Denied => PermissionCheckOutcome.Denied,
                            _ => PermissionCheckOutcome.Undetermined(
                                verdict.Detail ?? $"whether '{sourcePath}' may be deleted could not be established"),
                        }))
                .Take(1)
                .DefaultIfEmpty(PermissionCheckOutcome.Undetermined(
                    $"whether '{sourcePath}' may be deleted produced no answer"));
            // 🚨 …AND the right to UPDATE OR DELETE the source. A type's Delete rule can grant deletion to someone
            // who may not edit the node (a comment's author deletes their own comment with only Comment
            // permission), and carrying a node's stamps is an authority over its content: without this,
            // such a caller could lend the node's CreatedBy to content of their own through a free-form
            // AuthorshipFrom create. For ordinary content the delete demand already IS Update-or-Delete:
            // a role that carries Delete without Update keeps relocating content within its partition
            // (policy delete-suffices-for-content), while Comment alone still carries nothing.
            IObservable<PermissionCheckOutcome> And(IObservable<PermissionCheckOutcome> first, Permission next) =>
                first.SelectMany(o => o.IsGranted
                    ? hub.CheckPermissionOutcome(sourcePath, userId, next).TakeDecisionOutsideGate()
                    : Observable.Return(o));
            var mayCarry = And(mayDelete, PermissionDemand.UpdateOrDelete);
            return DeletePermission.SamePartition(sourcePath, targetPath)
                ? mayCarry
                : And(mayCarry, Permission.Delete);
        });

    /// <summary>
    /// The stored node whose authorship a create may carry over (<see cref="CreateNodeRequest.AuthorshipFrom"/>),
    /// or null. Null when the request names none, or when the requester is the platform (whose
    /// carried stamps are kept anyway). Otherwise the requester must be entitled to RELOCATE the source
    /// with its authorship (<c>MoveEntitlement</c>) — the entitlement a move of it requires, the same
    /// gate <see cref="CopyNodeRequest.PreserveAuthorship"/> applies: Update or Delete on the source
    /// node (policy <c>delete-suffices-for-content</c>), plus Delete on it when the target lies in
    /// another partition — and the node is read from storage.
    /// A refusal or an unreadable source logs and yields null, so the create records the
    /// requester: authorship is never taken from the message. Cold; emits once.
    /// </summary>
    private static IObservable<MeshNode?> AuthorshipSourceFor(
        IMessageHub hub, CreateNodeRequest request, IStorageAdapter? persistence, ILogger logger)
    {
        var from = request.AuthorshipFrom?.Trim();
        if (string.IsNullOrEmpty(from) || persistence is null || RequestIdentity.IsPlatform(request.CreatedBy))
            return Observable.Return<MeshNode?>(null);
        return MoveEntitlement(hub, from, request.Node.Path)
            .Take(1)
            .SelectMany(outcome =>
            {
                if (outcome.IsGranted)
                    return ReadNodeAuthoritative(hub, persistence, from)
                        // 🚨 A relocation re-creates the SAME node, so its type never changes. Carrying a
                        // source's stamps onto a node of ANOTHER type would let a requester borrow a
                        // System-authored source's authorship for content of their own — and a node's
                        // System stamp is what a declared point read trusts as platform issuance
                        // (DeclaredPointRead, MeshWeaver#4306). Same type, or the requester is recorded.
                        .Select(source =>
                        {
                            if (source is null
                                || string.Equals(source.NodeType, request.Node.NodeType, StringComparison.OrdinalIgnoreCase))
                                return source;
                            logger.LogWarning(
                                "[CreateNode] {Path}: not carrying authorship from {From} — its type {SourceType} is not "
                                + "the new node's {NodeType}; recording the requester",
                                request.Node.Path, from, source.NodeType, request.Node.NodeType);
                            return null;
                        });
                logger.LogWarning(
                    "[CreateNode] {Path}: not carrying authorship from {From} — {Requester} lacks the move entitlement "
                    + "(Delete on its namespace{Undetermined}); recording the requester",
                    request.Node.Path, from, request.CreatedBy,
                    outcome.IsUndetermined ? $", undetermined: {outcome.UndeterminedReason}" : "");
                return Observable.Return<MeshNode?>(null);
            })
            .DefaultIfEmpty(null);
    }

    /// <summary>
    /// 🚨 The stored node a create RELOCATES, verified — never the message's claim
    /// (<see cref="CreateNodeRequest.AuthorshipFrom"/> is caller-settable). A non-platform requester
    /// gets the source <see cref="AuthorshipSourceFor"/> already verified: the move entitlement
    /// (Delete on its namespace) held and the SAME NodeType. The platform — whose stamps are kept
    /// anyway, so the authorship read is skipped for it — gets the stored source read here, again
    /// only of the same NodeType. Null when the request names no source. A failed read is NOT turned
    /// into null: it fails the create as the unavailability it is, never as a content refusal
    /// (review on #6971). Cold; emits once.
    /// </summary>
    private static IObservable<MeshNode?> RelocationSourceFor(
        IMessageHub hub, CreateNodeRequest request, IStorageAdapter? persistence, MeshNode? verifiedAuthorshipSource)
    {
        var from = request.AuthorshipFrom?.Trim();
        if (string.IsNullOrEmpty(from) || persistence is null)
            return Observable.Return<MeshNode?>(null);
        if (verifiedAuthorshipSource is not null)
            return Observable.Return<MeshNode?>(verifiedAuthorshipSource);
        if (!RequestIdentity.IsPlatform(request.CreatedBy))
            return Observable.Return<MeshNode?>(null);
        return ReadNodeAuthoritative(hub, persistence, from)
            .Select(source => source is not null
                && string.Equals(source.NodeType, request.Node.NodeType, StringComparison.OrdinalIgnoreCase)
                    ? source
                    : null)
            .DefaultIfEmpty(null);
    }

    /// <summary>
    /// Whether <paramref name="activityPath"/> names a governed activity that is EXECUTING one of
    /// <paramref name="allowed"/> standards — the check <see cref="BroadGrantGuard"/> runs at the
    /// write boundary, for a control plane that has to authorize a governed request itself (the
    /// Store's provisioning, say). Uses the registered <see cref="IGovernedActivityVerifier"/> when
    /// there is one. Cold; emits once; never throws (an unreadable activity is <c>false</c>).
    /// </summary>
    public static IObservable<bool> IsGovernedActivityExecuting(
        this IMessageHub hub, string activityPath, IReadOnlySet<string> allowed) =>
        (hub.ServiceProvider.GetService<IGovernedActivityVerifier>() is { } verifier
                ? verifier.IsExecuting(activityPath, allowed)
                : DefaultGovernedActivityCheck(hub, activityPath, allowed))
            .Take(1)
            .DefaultIfEmpty(false)
            .Catch((Exception _) => Observable.Return(false));

    /// <summary>
    /// The default <see cref="IGovernedActivityVerifier"/>: reads the activity node authoritatively
    /// and checks, shape-tolerantly over its raw content, that its <c>state</c> is <c>Executing</c>
    /// and its <c>standard</c> is on the allowlist. Core does not reference the Governance
    /// package's types, so it reads the two fields the package's <c>ActivityContent</c> serialises.
    ///
    /// <para>No impersonation is needed and none is opened: <see cref="ReadNodeAuthoritative"/>
    /// reads the <see cref="IStorageAdapter"/> directly, which no adapter filters by the ambient
    /// <see cref="AccessContext"/> — the same identity-independent read the partition bootstrap's
    /// grant and <c>_GitSync</c> probes use. An activity the WRITER cannot read is therefore still
    /// seen, which is the point: the guard asks what the activity IS, not what the writer may see.</para>
    /// </summary>
    private static IObservable<bool> DefaultGovernedActivityCheck(
        IMessageHub hub, string activityPath, IReadOnlySet<string> allowed)
    {
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (persistence is null)
            return Observable.Return(false);
        return ReadNodeAuthoritative(hub, persistence, activityPath)
            .Select(activity => GovernedActivityExecuting(activity, allowed, hub.JsonSerializerOptions));
    }


    /// <summary>
    /// Whether an activity node is EXECUTING an allowlisted standard — read from its raw content
    /// (<c>state</c>: the enum name or <see cref="BroadGrantGuard.GovernanceActivityStateExecuting"/>; <c>standard</c>: a path or an id). Pure.
    /// </summary>
    internal static bool GovernedActivityExecuting(
        MeshNode? activity, IReadOnlySet<string> allowed, System.Text.Json.JsonSerializerOptions? options) =>
        GovernedActivityFacts.Read(activity, options) is { IsExecuting: true } facts
        && allowed.Contains(facts.StandardId);

    /// <summary>
    /// Sync-friendly observable variant of the creation-validator runner. Iterates
    /// validators sequentially via <c>Concat</c> (preserves short-circuit semantics —
    /// stops at the first failure), emits the first failure as a tuple or <c>null</c>
    /// if all pass. Consumers compose via <c>SelectMany</c>; no <c>await</c>.
    /// </summary>
    /// <summary>
    /// The carrier for a refusal an <see cref="INodeValidator"/> supplied, or null when it supplied
    /// none. Shared by every runner, so validator-supplied text has ONE unkeyed site.
    /// </summary>
    /// <param name="message">The validator's <see cref="NodeValidationResult.ErrorMessage"/>.</param>
    /// <returns>The carrier, or null.</returns>
    internal static LocalizableText? ValidatorRefusalText(string? message)
        // 🚨 Verbatim, and that is the honest classification. INodeValidator hands back a plain
        // string, and its implementers are RLS, the app-integrity validators and plugin-contributed
        // ones outside this repo — so the runner knows the sentence but never the key. A validator
        // that localizes renders it in the writer's locale before handing it back.
        => message is { Length: > 0 } ? LocalizableText.Verbatim(message) : null;

    /// <summary>
    /// The validators the new node's OWN NodeType declares (<see cref="NodeTypeValidatorAttribute"/> in its
    /// compiled <c>Source/</c>), constructed against the executing hub's services exactly as a scoped DI
    /// validator is (MeshWeaver#9803). They run AFTER the registered validators, so RLS and the structural
    /// guards still answer first.
    ///
    /// <para>A node-native package has no DI container in which to register a validator, and the create
    /// executes on a hub that is not the new node's — so without this, nothing such a package declared could
    /// ever refuse a create. Empty when the NodeType declares none, when the mesh has no
    /// <see cref="NodeTypeValidatorRegistry"/>, and when this process has not loaded a build of the NodeType
    /// yet (logged at Debug: loading one here would compile or hydrate inside every create — see the
    /// attribute's remarks).</para>
    ///
    /// <para>🚨 A declared validator that cannot be CONSTRUCTED is not skipped: it becomes a validator that
    /// refuses the create as <see cref="NodeRejectionReason.Unavailable"/>, naming it. The NodeType said this
    /// rule guards its creates; a rule that could not be asked is not consent.</para>
    /// </summary>
    internal static IEnumerable<INodeValidator> DeclaredNodeTypeValidators(IMessageHub hub, MeshNode node)
    {
        var registry = hub.ServiceProvider.GetService<NodeTypeValidatorRegistry>();
        if (registry is null || node.NodeType is not { Length: > 0 } nodeType)
            return [];
        if (!registry.TryGet(nodeType, out var declared))
        {
            hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(MeshExtensions))
                .LogDebug(
                    "Create of {Path}: no loaded build of NodeType {NodeType} in this process, so its declared "
                    + "create validators (if any) are not consulted (MeshWeaver#9803).",
                    node.Path, node.NodeType);
            return [];
        }
        if (declared.IsDefaultOrEmpty)
            return [];
        return declared.Select(type => ConstructDeclaredValidator(hub.ServiceProvider, type, nodeType)).ToList();
    }

    private static INodeValidator ConstructDeclaredValidator(IServiceProvider services, Type type, string nodeType)
    {
        try
        {
            return (INodeValidator)ActivatorUtilities.CreateInstance(services, type);
        }
        catch (Exception ex)
        {
            return new UnconstructibleDeclaredValidator(type, nodeType, ex);
        }
    }

    /// <summary>
    /// Stands in for a declared validator whose construction threw: refuses every create it is asked about
    /// as <see cref="NodeRejectionReason.Unavailable"/>, naming the validator, the NodeType and the cause.
    /// </summary>
    private sealed class UnconstructibleDeclaredValidator(Type type, string nodeType, Exception cause) : INodeValidator
    {
        public IReadOnlyCollection<NodeOperation> SupportedOperations { get; } = [NodeOperation.Create];

        public IObservable<NodeValidationResult> Validate(NodeValidationContext context)
            => Observable.Return(NodeValidationResult.Unavailable(
                $"Creating '{context.Node.Path}' was refused: NodeType '{nodeType}' declares the create "
                + $"validator {type.Name}, which could not be constructed ({cause.GetType().Name}: "
                + $"{cause.Message}). Nothing was written."));

        public override string ToString() => type.Name;
    }

    private static IObservable<(LocalizableText? Refusal, NodeCreationRejectionReason Reason)?> RunCreationValidatorsObs(
        IMessageHub hub,
        MeshNode node,
        CreateNodeRequest request,
        AccessContext? accessContext = null,
        Action<string>? onStage = null,
        MeshNode? relocatedFrom = null)
    {
        // Named BEFORE the validators are resolved: resolving is DI construction of every scoped
        // validator, and a construction that blocks would otherwise read as a silent validator.
        onStage?.Invoke("resolving");
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Create,
            Node = node,
            Request = request,
            AccessContext = accessContext ?? accessService?.Context ?? accessService?.CircuitContext,
            RelocatedFrom = relocatedFrom,
        };

        var validators = hub.ServiceProvider.GetServices<INodeValidator>()
            .Concat(DeclaredNodeTypeValidators(hub, node))
            .Where(v => v.SupportedOperations.Count == 0
                        || v.SupportedOperations.Contains(NodeOperation.Create))
            .ToList();

        if (validators.Count == 0)
            return Observable.Return<(LocalizableText?, NodeCreationRejectionReason)?>(null);

        // Each validator is named at the moment Concat SUBSCRIBES to it (Defer), i.e. when it is
        // the one the chain is waiting on — so a stalled verdict reads
        // "validators: RlsNodeValidator (i/n)", never a bare stage name (#6391).
        //
        // 🚨 EXACTLY ONE VERDICT PER VALIDATOR (#6391). The INodeValidator contract is "emits
        // exactly one NodeValidationResult and completes"; the runner holds every validator to it
        // instead of trusting it:
        //  • Take(1) — the FIRST emission is that validator's verdict. Concat subscribes to
        //    validator i+1 only when validator i COMPLETES, so a validator that answered from a
        //    live read and stayed subscribed (a hot fold that never completes) held every validator
        //    after it, and as the last one the whole create, until the create's own deadline.
        //  • An EMPTY completion is a refusal — a validator that completes without emitting gave
        //    no verdict, and "no verdict" is not consent (the #2742 rule, generalised from RLS to
        //    every validator). Concat used to skip it, and the create proceeded as if it had passed.
        // A validator that never answers at all is deliberately NOT bounded here: the create's own
        // budget answers it and names it (the stage above), and why it does not answer is that
        // validator's defect to find — a per-validator timeout would only hide it.
        return validators
            .Select((v, i) => Observable.Defer(() =>
                {
                    onStage?.Invoke($"{ModuleServiceProxy.Label(v)} ({i + 1}/{validators.Count})");
                    return v.Validate(context);
                })
                .Take(1)
                .Select(result => (Result: (NodeValidationResult?)result, Validator: ModuleServiceProxy.Label(v)))
                .DefaultIfEmpty((Result: null, Validator: ModuleServiceProxy.Label(v))))
            .Concat()
            .Where(verdict => verdict.Result is not { IsValid: true })
            .Select(verdict =>
            {
                if (verdict.Result is not { } result)
                    return ((LocalizableText?, NodeCreationRejectionReason)?)(
                        LocalizableText.Keyed(
                            $"Creating '{node.Path}' was refused: creation validator {verdict.Validator} "
                            + "completed without a verdict. No verdict is not consent, so nothing was "
                            + "written; a validator must emit exactly one result.",
                            ValidatorGaveNoVerdictKey,
                            ("path", node.Path), ("validator", verdict.Validator)),
                        // Unavailable, not ValidationFailed: nothing objected to the request — the
                        // check was never established (#1446). Still fail-closed: nothing is written.
                        NodeCreationRejectionReason.Unavailable);
                var reason = result.Reason switch
                {
                    NodeRejectionReason.NodeAlreadyExists => NodeCreationRejectionReason.NodeAlreadyExists,
                    NodeRejectionReason.InvalidNodeType => NodeCreationRejectionReason.InvalidNodeType,
                    NodeRejectionReason.InvalidPath => NodeCreationRejectionReason.InvalidPath,
                    NodeRejectionReason.Unauthorized => NodeCreationRejectionReason.ValidationFailed,
                    // 🚨 An unestablished check must NOT arrive as ValidationFailed (#1446) — that
                    // is the collapse the distinction exists to prevent.
                    NodeRejectionReason.Unavailable => NodeCreationRejectionReason.Unavailable,
                    _ => NodeCreationRejectionReason.ValidationFailed
                };
                // 🚨 Verbatim, and that is the honest classification. INodeValidator hands back a
                // plain string, and its implementers are RLS, the app-integrity validators and
                // plugin-contributed ones outside this repo — so this frame knows the sentence but
                // never the key. Minting a template with one {detail} placeholder would translate
                // nothing; keying a validator's refusal is that validator's change to make, and
                // this carrier is ready for it the day it does.
                return ((LocalizableText?, NodeCreationRejectionReason)?)(
                    ValidatorRefusalText(result.ErrorMessage),
                    reason);
            })
            .Take(1)
            .DefaultIfEmpty(null);
    }

    /// <summary>
    /// 🚨 <b>#3153 — a control-plane request filed by a CREATE must actually run.</b>
    ///
    /// <para>A <c>RequestedXxx</c> field is a request addressed to a watcher the owning per-node
    /// hub installs in its <c>WithInitialization</c> (see
    /// <c>Doc/Architecture/RequestViaStreamUpdate</c>), and that watcher runs <b>on activation</b>.
    /// A create only writes the row: nothing activates the owner, so the watcher never sees the
    /// request. It sits at <c>Requested</c> with no error, no log line and no failed state — until
    /// something unrelated happens to open the node (a page view, a stream subscription, an MCP
    /// <c>get</c>), at which point it runs within seconds. Measured on memex.meshweaver.cloud: a
    /// <c>Store/Subscription</c> created via MCP sat untouched for 4.5 h and completed 20 s after
    /// the first read. The same node created from the admin UI activated in 31 s, because the open
    /// page kept the hub alive — which is why this never showed up from the UI.</para>
    ///
    /// <para>Every non-UI writer hits it: MCP and agents, scripts, and the billing webhook the
    /// control plane explicitly anticipates as "one more authorized writer of this same node".
    /// <c>Problem()</c> validators exist so a bad request cannot sit silently forever; this
    /// reintroduced exactly that failure for a <b>well-formed</b> one.</para>
    ///
    /// <para>🚨 <b>Why it is gated on the content and not done for every create.</b> Opening the
    /// stream is what activates the owner, and a cold per-node activation can take 5–45 s in CI
    /// (NodeType compile, dependency load, JIT) — the same cost the delete path documents avoiding.
    /// A bulk install fans <c>CreateOrUpdateNodeRequest</c> out into an inner <c>CreateNodeRequest</c>
    /// per node, so activating unconditionally would wake a hub per imported file — 141 for
    /// <c>Hosting</c>, 425 for the core samples. Inert data needs no watcher; only a node that
    /// actually carries a pending request does.</para>
    ///
    /// <para>🚨 <b>Fire-and-forget, strictly after the response.</b> The caller is already answered,
    /// so activation can never delay, fail or gate a create — a control plane that could not be
    /// woken is a warning naming the path, and the node is still exactly as created. Subscribed
    /// (never left cold), bounded, and errors are surfaced rather than swallowed.</para>
    /// </summary>
    private static void ActivatePendingControlPlane(IMessageHub hub, MeshNode node, ILogger logger)
    {
        if (!CarriesPendingRequest(node.Content, hub.JsonSerializerOptions, node.Path, logger))
            return;

        logger.LogDebug(
            "[CreateNode] {Path} carries a pending control-plane request — activating its owner so "
            + "the WithInitialization watcher observes it.", node.Path);

        // The read IS the activation (SubscribeRequest to the owner). One emission is enough: the
        // watcher is installed during activation and keeps running on the now-live hub, so nothing
        // here has to stay subscribed for it to finish its work.
        //
        // 🚨 DEFERRED, because this runs AFTER the response: the caller, once answered, may dispose
        // the very hub handling this create (a retired node-operation hub, a test tearing its mesh
        // down), and GetMeshNodeStream resolves the workspace out of that hub's DI scope EAGERLY.
        // Called bare, the ObjectDisposedException left this Subscribe callback synchronously —
        // no error arm can see a throw at construction — and unwound into whichever pool thread
        // completed the post-creation chain: an unhandled exception, and a test host that exits 2
        // after a clean summary (core run 36104469492). Inside Defer the factory's throw is an
        // OnError, reported by the arm below like any other activation that did not happen.
        Observable.Defer(() => hub.GetMeshNodeStream(node.Path))
            .Where(n => n is not null)
            .Take(1)
            .Timeout(ControlPlaneActivationBudget)
            .Subscribe(
                _ => logger.LogDebug("[CreateNode] {Path}: owner activated for its control plane.", node.Path),
                ex => logger.LogWarning(ex,
                    "[CreateNode] {Path} was created with a pending control-plane request, but its "
                    + "owner could not be activated within {Budget}s — the request will not run until "
                    + "something next opens this node. The node itself is created and unchanged.",
                    node.Path, ControlPlaneActivationBudget.TotalSeconds));
    }

    /// <summary>
    /// How long the activation above may take before it is abandoned. Generous, because it bounds a
    /// COLD per-node activation (NodeType compile, dependency load, JIT — 5–45 s in CI), not a
    /// healthy one. Abandoning costs only the warning: nothing downstream waits on it.
    /// </summary>
    private static readonly TimeSpan ControlPlaneActivationBudget = TimeSpan.FromMinutes(2);

    /// <summary>
    /// TRUE when <paramref name="content"/> carries a pending <c>RequestedXxx</c> — the ONE
    /// convention <c>Doc/Architecture/RequestViaStreamUpdate</c> defines for addressing the owning
    /// hub's watcher ("Add a <c>RequestedXxx</c> field to the node's content and watch it from the
    /// owning hub"). Read off the SERIALIZED shape so it works for a typed CLR content and for the
    /// JSON a cross-hub create arrives as, without this assembly knowing any domain type.
    ///
    /// <para>Null, absent and empty-string values are not requests — <c>RequestedStatus = null</c>
    /// is precisely "nothing is being asked for". Never throws: a content that cannot be
    /// serialized here is answered "no pending request", which costs at most the pre-#3153
    /// behaviour for that node rather than failing a create that has already succeeded.</para>
    /// </summary>
    private static bool CarriesPendingRequest(
        object? content, JsonSerializerOptions options, string path, ILogger logger)
    {
        if (content is null)
            return false;
        try
        {
            var element = content as JsonElement? ?? JsonSerializer.SerializeToElement(content, options);
            if (element.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var property in element.EnumerateObject())
            {
                if (!property.Name.StartsWith("requested", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (property.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    continue;
                if (property.Value.ValueKind == JsonValueKind.String
                    && string.IsNullOrEmpty(property.Value.GetString()))
                    continue;
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex,
                "[CreateNode] could not inspect the content of {Path} for a pending control-plane "
                + "request; treating it as carrying none.", path);
            return false;
        }
    }

    /// <summary>
    /// Sync-friendly observable variant of the post-creation handler runner. Returns
    /// an observable that emits no values and completes once all handlers have run.
    /// Failures from individual handlers are logged but never break the chain — they
    /// surface as <c>OnNext(false)</c> elements that the caller can ignore. Additional
    /// nodes from each handler are persisted via <c>IStorageAdapter</c> wrapped in
    /// <c>Observable.FromAsync</c>; no <c>await</c> in handler code itself.
    /// </summary>
    private static IObservable<System.Reactive.Unit> RunPostCreationHandlersObs(
        IMessageHub hub,
        MeshNode node,
        string? createdBy,
        ILogger logger,
        Action<string>? onStage = null)
        // 🚨 DEFERRED: the builder resolves the handling hub's services, and its callers run it from
        // inside Subscribe callbacks that may fire after that hub is disposed — an eager
        // ObjectDisposedException would leave the callback instead of reaching its error arm.
        => Observable.Defer(() => BuildPostCreationHandlers(hub, node, createdBy, logger, onStage));

    private static IObservable<System.Reactive.Unit> BuildPostCreationHandlers(
        IMessageHub hub,
        MeshNode node,
        string? createdBy,
        ILogger logger,
        Action<string>? onStage)
    {
        if (string.IsNullOrEmpty(node.NodeType))
            return Observable.Empty<System.Reactive.Unit>();

        // Named BEFORE anything is resolved (#6391): resolving is DI construction of every handler
        // registration, and one that blocks would otherwise read as a silent handler.
        onStage?.Invoke("resolving");
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        // 🚨 The announcement channel for the additional nodes below (#2087). A bulk/raw storage
        // write that skips it lands a node that EXISTS in Postgres and does not exist to the
        // running mesh — see WriteAndPublishCreated for the full mechanism.
        var changeFeed = hub.ServiceProvider.GetService<IMeshChangeFeed>();
        // Matching is the HANDLER's decision (INodePostCreationHandler.Matches), as it is on the
        // deletion side: the default IS the NodeType compare, and a structural handler (a
        // partition-owning type declared in mesh content) answers from the node's shape.
        //
        // 🚨 Each handler is NAMED before it is asked (#6391). A handler a MODULE registered is a
        // forwarding proxy here (ModuleServiceProxy), and every call on it — Matches included —
        // first resolves the module's instance from the module's OWN container. So asking a
        // handler whether it applies can wait on a container that has nothing to do with this
        // node, and that happens for EVERY create in the mesh, whatever its type. The label is
        // taken without resolving anything, so the stalled verdict can still say which one.
        var registered = hub.ServiceProvider.GetServices<INodePostCreationHandler>().ToList();
        var handlers = registered
            .Where((h, i) =>
            {
                onStage?.Invoke($"matching {ModuleServiceProxy.Label(h)} ({i + 1}/{registered.Count})");
                return h.Matches(node);
            })
            .ToList();

        if (handlers.Count == 0)
            return Observable.Empty<System.Reactive.Unit>();

        // For each matching handler: invoke Handle, then persist any additional nodes it returns.
        // Sequentially via Concat to preserve the original order's side-effect dependencies.
        // Handle's error is propagated ONLY for handlers that declare FailsCreateOnError (a
        // required-side-effect handler — e.g. the Space creator-Admin grant); the create handler's
        // Subscribe turns that into a CreateNodeResponse.Fail. Best-effort handlers (onboarding
        // seeds) keep log-and-continue. NEVER blanket-swallow a critical grant into a silent Ok —
        // that shipped ownerless, un-navigable Spaces (AGENTS.md: no .Catch(Observable.Empty)).
        // Concat ENUMERATES this one handler at a time — the next lambda runs only when the previous
        // handler's sequence completed — so the stage set at its top is the handler being waited on.
        return handlers
            .Select((handler, position) =>
            {
                var handlerStage = $"{ModuleServiceProxy.Label(handler)} ({position + 1}/{handlers.Count})";
                onStage?.Invoke(handlerStage);
                var rawHandle = handler.Handle(node, createdBy);
                var handleObs = handler.FailsCreateOnError
                    ? rawHandle.Do(_ => { }, ex => logger.LogError(ex,
                        "Critical post-creation handler {Handler} failed for node {Path} — failing the create",
                        ModuleServiceProxy.Label(handler), node.Path))
                    : rawHandle.Catch<System.Reactive.Unit, Exception>(ex =>
                    {
                        logger.LogWarning(ex,
                            "Post-creation handler {Handler} failed for node {Path}",
                            ModuleServiceProxy.Label(handler), node.Path);
                        return Observable.Return(System.Reactive.Unit.Default);
                    });

                // DISCOVERED here, before Handle is subscribed, so it is its own stage: a handler
                // that parks in GetAdditionalNodes (or in enumerating what it returned) must not
                // read as a stalled Handle. Materialised ONCE, inside the try — the sequence may be
                // lazy, and its enumeration is the handler's code as much as the call is.
                onStage?.Invoke($"{handlerStage}: discovering additional nodes");
                IReadOnlyCollection<MeshNode> additional;
                try
                {
                    additional = (handler.GetAdditionalNodes(node) ?? Array.Empty<MeshNode>()).ToArray();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Post-creation handler {Handler}.GetAdditionalNodes threw for node {Path}",
                        ModuleServiceProxy.Label(handler), node.Path);
                    additional = Array.Empty<MeshNode>();
                }

                // Back to the handler's own stage at the moment Handle is SUBSCRIBED.
                var handle = handleObs;
                handleObs = Observable.Defer(() =>
                {
                    onStage?.Invoke(handlerStage);
                    return handle;
                });

                if (persistence == null || additional.Count == 0)
                    return handleObs;

                var saveExtras = additional
                    // 🚨 …AndPublishCreated, never a bare Write (#2087). These are BRAND-NEW nodes
                    // — a Space's creator-Admin grant, an Admin/Partition definition, onboarding
                    // seeds — written straight to storage on the create path of every node whose
                    // type has a post-creation handler, i.e. on essentially every imported root.
                    // Without the announcement the row is in Postgres and does not exist to the
                    // running mesh: PathResolutionService's cached miss for that path is never
                    // evicted, MeshNodeStreamCache and the Orleans path-cache invalidator are never
                    // told, and routing answers "No node found at '…'" for the life of the process.
                    // The DataChangeRequest.Update posted below is NOT a substitute — it targets the
                    // new node's own address (which is what has to become reachable in the first
                    // place) and feeds synced queries, not the resolution caches. This is the
                    // #817/#824 announce-loss shape on a mutation path that never adopted the
                    // helpers.
                    .Select(extra => persistence.WriteAndPublishCreated(
                            extra with { State = MeshNodeState.Active }, hub.JsonSerializerOptions, changeFeed)
                        .Where(saved => saved is not null)
                        .Select(saved => saved!)
                        .Do(saved =>
                        {
                            // 🚨 THE ANNOUNCEMENT DECLARES ITS OWN CONTEXT (#4061). It is an
                            // INFRASTRUCTURE write the framework makes on the node type's behalf —
                            // the node above is already persisted, and this only tells the running
                            // mesh so — but DataChangeRequest is [RequiresPermission(Update)], so
                            // the receiving hub's gate decides it against whatever identity the
                            // delivery carries. Carrying none meant carrying whatever ambient
                            // AccessContext happened to be set at that instant, which is a property
                            // of what the persistence layer last did rather than of this write: for
                            // a Space created by an ORDINARY user the additional node is
                            // Admin/Partition/{id}, the caller holds nothing under `Admin`, and the
                            // gate answered "Access denied: user '…' lacks Update permission on
                            // 'Admin/Partition/{id}'" — intermittently, because a sibling handler's
                            // ImpersonateAsSystem scope (SpaceNodeType's creator-Admin grant) often
                            // had not been torn down yet and the post rode it. Both identities were
                            // measured 41 ms apart in ONE run of PostCreationAnnouncementContextTest.
                            //
                            // 🚨 It is WellKnownUsers.SystemContext carried as a VALUE, not
                            // ImpersonateAsHub and not an ambient ImpersonateAsSystem scope, and
                            // both alternatives were MEASURED to fail here:
                            //   • a HUB credential grants Permission.Read on the hub's OWN path and
                            //     its ancestors and nothing else (PermissionEvaluator's hub-credential
                            //     early return, guarded by IsHubReadableScope) — an Update on some
                            //     OTHER node's path is not in it, so the gate answered "user
                            //     'portal/nodeops-…' lacks Update permission on '…'" verbatim; and
                            //   • an AsyncLocal scope only covers what runs synchronously inside it,
                            //     while this .Do runs from a previous Rx stage's completion on
                            //     whatever thread that stage finished on — which is exactly how the
                            //     ambient came to be the caller's here in the first place.
                            // WellKnownUsers.SystemContext documents itself for this case, and it grants
                            // the caller nothing: the row is already written either way, and the
                            // additional nodes come from an INodePostCreationHandler registered in
                            // src/, never from the request.
                            // 🚨 ISSUED OFF THE ROUTER (#1140). The identity above is carried as a
                            // stamped VALUE and is therefore independent of the issuing hub — which
                            // is exactly why the hop is safe here: it moves where the delivery comes
                            // FROM, never whose permissions decide it.
                            hub.NodeOperationIssuingHub().Post(DataChangeRequest.Update([saved]),
                                o => o.WithTarget(new Address(saved.Path))
                                    .WithAccessContext(WellKnownUsers.SystemContext));
                            logger.LogInformation(
                                "Post-creation handler created additional node at {Path}", saved.Path);
                        })
                        .Catch<MeshNode, Exception>(ex =>
                        {
                            logger.LogWarning(ex,
                                "Failed to persist post-creation additional node from {Handler} for {Path}",
                                ModuleServiceProxy.Label(handler), node.Path);
                            // An outage is not a refusal: the create answers success, so the node is still owed (#10411).
                            return StoreReachability.IsStoreUnreachable(ex)
                                ? RecordPendingAdditionalNode(hub, extra, ex, logger)
                                : Observable.Empty<MeshNode>();
                        })
                        .Select(_ => System.Reactive.Unit.Default))
                    .Concat();

                return handleObs.Concat(Observable.Defer(() =>
                {
                    onStage?.Invoke($"{handlerStage}: additional nodes");
                    return saveExtras;
                }));
            })
            .Concat();
    }

    /// <summary>
    /// 🚨 Resolves the post-deletion handlers for <paramref name="node"/> BEFORE anything is
    /// deleted, and hands the list to <see cref="RunPostDeletionHandlersObs"/> to invoke AFTER.
    ///
    /// <para>Resolving them afterwards reads <c>hub.ServiceProvider</c> when the hub is the one
    /// that owned the node just deleted — its scope is closed by then, and the DI container answers
    /// <c>ObjectDisposedException: … this LifetimeScope … has already been disposed</c>. That
    /// throw lands at RESOLUTION, outside the per-handler <c>.Catch</c> below, so it escapes as
    /// <c>Delete failed for '&lt;path&gt;'</c> even though step 5's whole contract is that a
    /// handler failure cannot un-delete anything and must stay a warning.</para>
    ///
    /// <para>Resolving early keeps the handlers RUNNING. Guarding the resolution instead would
    /// silently skip them — and they are the side effects that drop a partition's backing store
    /// when a partition ROOT is deleted, so skipping them leaks a database.</para>
    ///
    /// <para>Selection asks each handler (<see cref="INodePostDeletionHandler.Matches"/>) rather
    /// than comparing NodeType strings here, and reports the one case where an EMPTY result is a
    /// defect rather than a normal outcome — see the body.</para>
    /// </summary>
    private static IReadOnlyList<INodePostDeletionHandler> ResolvePostDeletionHandlers(
        IMessageHub hub, MeshNode node, ILogger logger)
    {
        // 🚨 Matching is the HANDLER's decision (INodePostDeletionHandler.Matches), not a
        // NodeType string compare done here. The default Matches IS that compare, so per-type
        // handlers are unchanged; the partition teardown answers structurally, which is the only
        // way it can cover a partition root typed by an IN-MESH NodeType (#3436). The old
        // "untyped node ⇒ no handlers" short-circuit went with it: an untyped partition root is
        // still a partition root, and skipping its teardown leaked its schema too.
        var handlers = hub.ServiceProvider.GetServices<INodePostDeletionHandler>()
            .Where(h => h.Matches(node))
            .ToList();

        // 🚨 THE DETECTOR THAT CANNOT BE SKIPPED. It lives in the pipeline, not in a host's
        // registration chain, so it fires on every host — including one that never called
        // AddGraph and therefore never registered the boot gate. Deleting a partition ROOT with
        // no teardown handler is exactly the #3436 defect: the recursive delete removes the
        // mesh_nodes rows and NOTHING drops the backing store, so the schema (with every
        // satellite table under it) is orphaned, invisible to every Space listing, and — once a
        // later child write bootstraps a fresh root and policy over it — un-deletable through the
        // ordinary API. Critical, named, and carrying the partition, because the only cheap
        // repair is to run the teardown by hand before the partition is resurrected.
        if (handlers.Count == 0 && PartitionDefinition.IsPartitionRoot(node))
            logger.LogCritical(
                "[DeleteNode] partition ROOT '{Path}' (nodeType '{NodeType}') was deleted with NO "
                + "INodePostDeletionHandler matching it — the partition's backing store was NOT "
                + "dropped and its Admin/Partition definition was NOT removed. The schema is now "
                + "ORPHANED. Register the partition teardown (AddGraph does) and drop partition "
                + "'{Partition}' manually.",
                node.Path, node.NodeType ?? "(none)", node.Id);

        return handlers;
    }

    /// <summary>
    /// Runs the registered <see cref="INodePostDeletionHandler"/>s matching the deleted
    /// ROOT node's type, sequentially (<c>Concat</c>), after the subtree has been removed
    /// from persistence. A handler failure is logged and appended to
    /// <paramref name="collectedMessages"/> as a Warning — the nodes are already gone, so
    /// the delete response stays Ok (with Warning status) rather than reporting a failure
    /// for a deletion that DID happen. Emits exactly once (also with zero handlers) so the
    /// delete chain's <c>SelectMany</c> always proceeds to post the response.
    ///
    /// <para>Takes the handlers ALREADY RESOLVED (see
    /// <see cref="ResolvePostDeletionHandlers"/>) rather than resolving them here: by the time
    /// this runs, the root's own hub is disposed and its scope closed.</para>
    /// </summary>
    private static IObservable<System.Reactive.Unit> RunPostDeletionHandlersObs(
        IReadOnlyList<INodePostDeletionHandler> handlers,
        MeshNode node,
        string? deletedBy,
        ILogger logger,
        ImmutableList<LogMessage>.Builder collectedMessages)
    {

        if (handlers.Count == 0)
            return Observable.Return(System.Reactive.Unit.Default);

        return handlers
            .Select(handler => handler.Handle(node, deletedBy)
                .Catch<System.Reactive.Unit, Exception>(ex =>
                {
                    logger.LogError(ex,
                        "Post-deletion handler {Handler} failed for node {Path}",
                        handler.GetType().Name, node.Path);
                    lock (collectedMessages)
                        collectedMessages.Add(new LogMessage(
                            $"Post-deletion cleanup ({handler.GetType().Name}) failed for '{node.Path}': {ex.Message}",
                            LogLevel.Warning)
                            .WithKey("activity.delete.cleanupFailed",
                                ("handler", handler.GetType().Name), ("path", node.Path),
                                ("error", ex.Message)));
                    return Observable.Return(System.Reactive.Unit.Default);
                }))
            .Concat()
            .ToList()
            .Select(_ => System.Reactive.Unit.Default);
    }

    /// <summary>
    /// Walks up <see cref="MessageHubConfiguration.ParentHub"/> to the topmost hub —
    /// the mesh hub, which is never torn down by its own operations and is therefore
    /// the stable place to post terminal delete replies + DisposeRequests from.
    /// Public so callers (e.g. activity tracking) can resolve the mesh hub from
    /// any child hub's scope when they need to target node-CRUD handlers that
    /// live only on the root.
    /// </summary>
    public static IMessageHub GetMeshHub(this IMessageHub hub)
    {
        var current = hub;
        while (current.Configuration.ParentHub is { } parent && !ReferenceEquals(parent, current))
            current = parent;
        return current;
    }

    private static IMessageHub ResolveMeshHub(IMessageHub hub) => hub.GetMeshHub();

    /// <summary>
    /// Retires what this process still holds for a path a removal has just taken out of storage:
    /// the node-stream cache entry, and the per-node hub activated under that address, if there
    /// is one. Never builds a hub (<see cref="HostedHubCreation.Never"/>), so a cold address costs
    /// nothing.
    ///
    /// <para>🚨 The hub executing the removal is never disposed HERE, from inside its own handler: a
    /// dying hub cannot deliver its own last frame, and that frame is the operation's reply. The
    /// method answers <c>true</c> instead, and the caller retires that hub only after its reply has
    /// been posted from a hub that outlives it (#7171: <c>MeshOperations.Move</c> targets the
    /// SOURCE node's own hub, so the executing hub is exactly the one the move leaves behind).</para>
    ///
    /// <para>The disposal is the same best-effort step the delete commit takes: the row is gone and
    /// its cache entry is invalidated, so a hub that refuses to dispose still re-reads storage on
    /// its next activation. The refusal is logged with the operation that asked, never dropped.</para>
    /// </summary>
    /// <returns><c>true</c> when the hub hosted at <paramref name="path"/> IS
    /// <paramref name="executingHub"/>, which the caller must retire after its reply.</returns>
    private static bool RetireRemovedPath(
        IMessageHub meshHub,
        IMessageHub executingHub,
        IMeshNodeStreamCache? streamCache,
        ILogger logger,
        string path,
        string operation)
    {
        streamCache?.Invalidate(path);
        return meshHub.RetireHubAt(path, operation, logger, executingHub);
    }

    /// <summary>
    /// Stops the per-node hub activated at a path whose row is gone, if there is one. Never builds one.
    ///
    /// <para>A failure does not undo the removal, so it is reported and not thrown: the hub that kept
    /// running still answers from the removed node's state, and this line is the only trace of it. Hence a
    /// Warning naming the reason. While the mesh itself is stopping every hub goes down with it, so there
    /// it is only Debug.</para>
    /// </summary>
    /// <returns><c>true</c> when the hub at <paramref name="path"/> IS <paramref name="executingHub"/>. It
    /// is left running, and the caller retires it after its reply.</returns>
    internal static bool RetireHubAt(
        this IMessageHub meshHub, string path, string operation, ILogger logger, IMessageHub? executingHub = null)
        => logger.StopHubOfRemovedNode(
            () => meshHub.GetHostedHub(new Address(path), c => c, HostedHubCreation.Never),
            () => meshHub.IsShuttingDown, path, operation, executingHub);

    /// <summary>The step behind <see cref="RetireHubAt"/>, with the hub lookup as an argument.</summary>
    internal static bool StopHubOfRemovedNode(
        this ILogger logger, Func<IMessageHub?> find, Func<bool> meshIsStopping, string path, string operation,
        IMessageHub? executingHub = null)
    {
        try
        {
            var hosted = find();
            if (hosted is not null && ReferenceEquals(hosted, executingHub))
                return true;
            hosted?.Dispose();
        }
        catch (Exception ex)
        {
            logger.Log(meshIsStopping() ? LogLevel.Debug : LogLevel.Warning, ex,
                "[{Operation}] {Path} was removed, but its hub could not be stopped and may still answer "
                + "from the removed node ({Reason}: {Message})",
                operation, path, ex.GetType().Name, ex.Message);
        }
        return false;
    }

    /// <summary>
    /// Sync-friendly observable variant of the deletion-validator runner. Iterates
    /// validators sequentially via <c>Concat</c> (preserves short-circuit semantics —
    /// stops at the first failure); emits the first failure as a tuple or <c>null</c>
    /// if all pass. No <c>await</c>.
    ///
    /// <para>🚨 It takes its validators and its <see cref="AccessContext"/> as ARGUMENTS and
    /// resolves nothing: its caller runs it in a continuation after a storage read, on a per-node
    /// hub a recycle can dispose in the meantime, so the resolve belongs at the caller's handler
    /// entry (<see cref="DeletionValidators"/>). It used to resolve both here, and a disposed scope
    /// then refused a whole recursive delete as a validation verdict.</para>
    /// </summary>
    private static IObservable<(string? ErrorMessage, NodeDeletionRejectionReason Reason)?> RunDeletionValidatorsObs(
        IReadOnlyList<INodeValidator> validators,
        AccessContext? accessContext,
        MeshNode node,
        DeleteNodeRequest request,
        string? cascadeRootPath = null)
    {
        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Delete,
            Node = node,
            Request = request,
            AccessContext = accessContext,
            DeleteCascadeRootPath = cascadeRootPath ?? request.Path
        };

        if (validators.Count == 0)
            return Observable.Return<(string?, NodeDeletionRejectionReason)?>(null);

        return validators
            .Select(v => v.Validate(context))
            .Concat()
            .Where(result => !result.IsValid)
            .Select(result =>
            {
                var reason = result.Reason switch
                {
                    NodeRejectionReason.NodeNotFound => NodeDeletionRejectionReason.NodeNotFound,
                    NodeRejectionReason.HasChildren => NodeDeletionRejectionReason.HasChildren,
                    NodeRejectionReason.Unauthorized => NodeDeletionRejectionReason.ValidationFailed,
                    NodeRejectionReason.Unavailable => NodeDeletionRejectionReason.Unavailable,
                    _ => NodeDeletionRejectionReason.ValidationFailed
                };
                return ((string?, NodeDeletionRejectionReason)?)(result.ErrorMessage, reason);
            })
            .Take(1)
            .DefaultIfEmpty(null);
    }

    /// <summary>
    /// Delete-specific validator runner that collects BOTH errors (first-only, short-circuit)
    /// AND warnings (all, aggregated). Returns one tuple per node: (firstError or null, all
    /// warnings emitted by validators that accepted the delete).
    /// </summary>
    private static IObservable<(string? Error, ImmutableList<string> Warnings)>
        RunDeletionValidatorsWithWarningsObs(
            IMessageHub hub,
            MeshNode node,
            DeleteNodeRequest request,
            AccessContext? deliveryAccessContext = null)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Delete,
            Node = node,
            Request = request,
            // 🚨 The DELIVERY's AccessContext first — the ambient AsyncLocal does not
            // survive the scheduler hops between handler entry and this call (the same
            // reason the handler captures senderUserId at entry), and for a cascade-leg
            // delete the delivery carries the explicit SYSTEM execution stamp that
            // RlsNodeValidator's cascade bypass keys on (issue #1128). Falling back to
            // the ambient context preserves the pre-existing behavior for callers that
            // did not thread the delivery through.
            AccessContext = deliveryAccessContext ?? accessService?.Context ?? accessService?.CircuitContext,
            // This runner validates the ROOT node of the delete. For a standalone delete the
            // cascade root is the request path itself; a leaf delete issued by the subtree
            // fan-out carries the ORIGINAL root so validators exempt space-teardown invariants
            // (see DeleteNodeRequest.CascadeRootPath).
            DeleteCascadeRootPath = request.CascadeRootPath ?? request.Path
        };

        var validators = hub.ServiceProvider.GetServices<INodeValidator>()
            .Where(v => v.SupportedOperations.Count == 0
                        || v.SupportedOperations.Contains(NodeOperation.Delete))
            .ToList();

        if (validators.Count == 0)
            return Observable.Return<(string?, ImmutableList<string>)>((null, ImmutableList<string>.Empty));

        return validators
            .Select(v => v.Validate(context))
            .Concat()
            .ToList()
            .Select(results =>
            {
                var firstError = results.FirstOrDefault(r => !r.IsValid);
                var warnings = results
                    .Where(r => r.IsValid && !string.IsNullOrEmpty(r.Warning))
                    .Select(r => r.Warning!)
                    .ToImmutableList();
                return ((string?)firstError?.ErrorMessage, warnings);
            });
    }

    /// <summary>
    /// Hard deadline for any forward-and-await-response pattern in node operation handlers.
    /// Proper error propagation should bring a real response back well before this fires —
    /// the safety catch only runs if the framework lost the response somewhere. When it
    /// trips it logs an ERROR with enough context to find and fix the propagation bug.
    /// </summary>
    private static readonly TimeSpan NodeOpForwardTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Total deadline for the upsert's inner <c>CreateNodeRequest</c> — the CREATE leg's answer to
    /// "the owner went away and the response is never coming" (#3510).
    ///
    /// <para>🚨 STRICTLY ABOVE <see cref="LatePatchResponseRegistry.WriteVerdictBound"/>, on that
    /// property's own instruction: <i>"Anything waiting on a write must bound itself STRICTLY ABOVE
    /// this, so the framework's terminal wins and names the cause."</i> Bounding AT it would fire
    /// this refusal one moment before the framework could say <c>OwnerUnreachable</c> — #2819's trap,
    /// where the failure carrying the explanation is never the one anybody reads. The same +5 s
    /// margin <c>TestTimeouts</c> derives for the same reason.</para>
    ///
    /// <para>🚨 This is NOT a widened bound: the leg had NO terminal guarantee at all. When
    /// <c>PackageInstaller.SettleRetypedRoot</c> recycles the package root it just retyped — which it
    /// does on EVERY plugin package install — the inner create's response never arrives, so neither
    /// the onNext nor the onError arm ever runs and the caller waits out its entire budget in
    /// silence. Making the leg total converts an unbounded hang into a named refusal; it does not
    /// buy headroom.</para>
    ///
    /// <para>🚨 <b>And it is the BACKSTOP, not the answer.</b> The owner-side NACK it used to name as
    /// #3510's remaining half now exists — <see cref="RegisterCreateOwnerDisposingNack"/> — so a
    /// create whose handling activation is disposed under it is answered
    /// <see cref="MeshNodeErrorCode.OwnerDisposing"/> in milliseconds and re-driven against the
    /// fresh activation, exactly as the UPDATE leg is. This bound still covers every OTHER way the
    /// response can fail to arrive (a leg parked on something that is not a hub teardown, a route
    /// that never answers), and reaching it remains a refusal with a name rather than a hang.</para>
    /// </summary>
    internal static TimeSpan InnerCreateVerdictBound =>
        LatePatchResponseRegistry.WriteVerdictBound + TimeSpan.FromSeconds(5);

    /// <summary>
    /// Single-verb upsert handler for <see cref="CreateOrUpdateNodeRequest"/>.
    /// Two strict paths, both honoring "the per-node hub is the sole owner of
    /// its state — direct writes to persistence are illegal":
    ///
    /// <list type="number">
    /// <item><b>Missing target</b> → forward as <see cref="CreateNodeRequest"/>.
    /// The per-node hub spins up and persists its own initial state.</item>
    /// <item><b>Existing target</b> → call
    /// <c>workspace.GetMeshNodeStream(path).Update(state =&gt; UpdateAccordingToSourceNode(state, sourceNode, options))</c>.
    /// The Update routes to the owning per-node hub via the data-sync
    /// protocol; the hub applies the change to its own MeshNode through its
    /// own workspace's <c>MeshNodeReference</c> reducer; <c>MeshNodeTypeSource</c>
    /// debounces and persists. NEVER direct <c>persistence.Write</c> — that
    /// bypasses the sole-owner rule.</item>
    /// </list>
    ///
    /// <para>Reads-from-persistence are allowed (existence check is a
    /// routing-layer discovery) — only writes go through the per-node hub.
    /// All flow is reactive; no <c>await</c>, no <c>Task.FromAsync</c>.</para>
    /// </summary>
    private static IMessageDelivery HandleCreateOrUpdateNodeRequest(
        IMessageHub hub,
        IMessageDelivery<CreateOrUpdateNodeRequest> request)
    {
        var logger = hub.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("MeshWeaver.Mesh.Services.IMeshCatalog");
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        var startedAt = DateTime.UtcNow;
        var inboundRequest = request.Message;
        var node = inboundRequest.Node;

        // RequestIdentity: an authenticated non-platform sender is the requester, whatever
        // RequestedBy the message body names.
        var requestedBy = RequestIdentity.Resolve(inboundRequest.RequestedBy, request.AccessContext);
        if (!string.IsNullOrEmpty(requestedBy)
            && !string.Equals(requestedBy, inboundRequest.RequestedBy, StringComparison.Ordinal))
            inboundRequest = inboundRequest with { RequestedBy = requestedBy };

        var baseActivity = new ActivityLog("NodeUpsert")
        {
            HubPath = node.Path,
            AffectedPaths = ImmutableList<string>.Empty.Add(node.Path),
            Start = startedAt,
            User = !string.IsNullOrEmpty(requestedBy)
                ? new UserInfo(requestedBy, requestedBy)
                : null,
        };

        if (string.IsNullOrWhiteSpace(node.Id) || string.IsNullOrWhiteSpace(node.Path))
        {
            PostFail(
                LocalizableText.Keyed("Node path and Id must not be empty",
                    "activity.node.upsert.emptyPathOrId"),
                NodeUpsertRejectionReason.InvalidPath);
            return request.Processed();
        }

        // Same STRUCTURAL invariant as CreateNode: an AccessAssignment's MainNode must name the
        // partition/scope its path sits under. Guarding only the create path would leave the hole
        // open — an upsert could set MainNode back to empty afterwards, which silently converts a
        // partition grant into a ROOT grant (All on every partition). Both write paths, or neither.
        //
        // 🚨 And — exactly as on the create path — the guard must see the NORMALISED node: MainNode
        // defaults to Path, so an un-normalised satellite reads as "scoped to itself" and trips the
        // mismatch branch. Normalising here also fixes a real asymmetry: upsert never derived a
        // satellite's MainNode, so an upserted satellite pointed at itself instead of its owner.
        var upsertMeshConfig = hub.ServiceProvider.GetService<MeshConfiguration>();
        if (upsertMeshConfig != null)
            node = NormalizeSatelliteMainNode(node, upsertMeshConfig);

        if (AccessAssignmentGuard.ScopeRefusal(node) is { } upsertScopeRefusal)
        {
            logger.LogError("[UpsertNode] REFUSED mis-scoped AccessAssignment {Path}: {Reason}",
                node.Path, upsertScopeRefusal.English);
            PostFail(upsertScopeRefusal, NodeUpsertRejectionReason.InvalidPath);
            return request.Processed();
        }

        if (inboundRequest.Patch is not null)
        {
            PostFail(
                LocalizableText.Keyed("Patch-mode upserts are not yet supported.",
                    "activity.node.upsert.patchNotSupported"),
                NodeUpsertRejectionReason.PatchFailed);
            return request.Processed();
        }

        var existingObs = persistence != null
            ? persistence.Read(node.Path, hub.JsonSerializerOptions)
            : Observable.Return<MeshNode?>(null);

        var inboundCtx = request.AccessContext;

        // 🚨 THE READ LEG'S DEADLINE (MeshWeaver#9563). Everything up to the decision "create or update"
        // — the write guards and the read of the stored node — waits on the store, and a store that
        // goes quiet emits nothing, so none of the three arms below ran: the caller waited out its own
        // 60 s request timeout behind a trail ending at HANDLER_EXIT, and could not tell whether
        // anything had been written. The create has bounded the same leg since #6149. The bound is the
        // ladder's rung below the whole operation, so it fires before the caller gives up; at that
        // point nothing has been written, and the refusal says so.
        var readBound = (hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions())
            .NestedTimeout;
        var reportReadTimeout = hub.ServiceProvider.TimeoutTerminalReporter();
        var readStage = "the check of the write guards";
        var answered = false;

        // Same rule as the create path: a SYSTEM-OWNED space grants nobody write access. Guarding
        // only the create would leave the hole open through the UPDATE branch below — an existing
        // Viewer grant could simply be upserted up to Admin, which is the identical ownership claim
        // with a version bump instead of a create. Both write paths, or neither.
        var gatedExisting = SystemOwnedGrantRejection(hub, node)
            // Same broad-grant guard as the create path: an upsert that turns a grant into a Public
            // grant, or writes a policy, is the same act with a version bump.
            .SelectMany(systemOwned => systemOwned is not null
                ? Observable.Return<LocalizableText?>(systemOwned)
                : BroadGrantRejection(hub, node, inboundCtx, "UpsertNode", logger))
            // Same governed-claim check as the create path. An upsert that KEEPS the claim the
            // stored node already carries introduces nothing; one that adds or changes it is
            // checked — so the existing node is read only when the incoming one claims anything.
            .SelectMany(broad => broad is not null
                ? Observable.Return<LocalizableText?>(broad)
                : BroadGrantGuard.GovernedByOf(node, hub.JsonSerializerOptions) is null
                    ? Observable.Return<LocalizableText?>(null)
                    : existingObs.Take(1).DefaultIfEmpty(null)
                        .SelectMany(existing => GovernedClaimRejection(hub, node, existing, inboundCtx, "UpsertNode", logger)))
            .SelectMany(grantRejection =>
            {
                if (grantRejection is null)
                {
                    readStage = "the read of the stored node";
                    hub.NoteRequestStage(request.Id, "UPSERT_READ started");
                    return existingObs;
                }
                // The caller is answered here, so the empty completion below is not a missing answer.
                answered = true;
                logger.LogError("[UpsertNode] REFUSED grant {Path}: {Reason}",
                    node.Path, grantRejection.English);
                PostFail(grantRejection, NodeUpsertRejectionReason.ValidationFailed);
                return Observable.Empty<MeshNode?>();
            })
            // Take(1) BEFORE Timeout: one answer is all this leg needs, and the bound covers the wait
            // for it — not a gap between emissions.
            .Take(1)
            .Timeout(readBound, Observable.Defer(() =>
            {
                hub.NoteRequestStage(request.Id, "UPSERT_READ no verdict");
                var stalled = $"{readStage} gave no answer for '{node.Path}' within "
                              + $"{readBound.TotalSeconds:0.###}s; nothing was written, so the write can be retried";
                reportReadTimeout(new TimeoutTerminal(
                    TimeoutTerminalKinds.LifecycleStalled, $"UpsertNode {node.Path}", stalled));
                return Observable.Throw<MeshNode?>(new TimeoutException(stalled));
            }), CreateVerdictClock.For(hub.ServiceProvider));

        // 🚨 THREE terminal states, not two (MeshWeaver#2454). A two-arm Subscribe answers the
        // caller on a value and on a fault — and says NOTHING when the source COMPLETES EMPTY. The
        // handler has already returned `Processed()` by then, so the delivery trail records
        // `HANDLER_ENTER … → HANDLER_EXIT state=Processed` with no reply ever posted, and the caller
        // waits out its entire budget. That is #2454's signature verbatim, and it is a per-node hub
        // that cannot quiesce: measured on shard 3 as `PendingCallbacks=1[CreateOrUpdateNodeRequest]`
        // holding a mesh disposal open for 19 s.
        //
        // `DefaultIfEmpty()` would be the wrong repair here: it emits `null`, which this onNext arm
        // reads as "the node does not exist" and turns into a CREATE. An empty read means the read
        // produced no answer, which is not the same thing — inventing a create from it would be a
        // silent write on missing information. So empty gets its own outcome, and it is a refusal.
        //
        // Same idiom as SelfUpdateHostedService's `.DefaultIfEmpty(SelfUpdateVerdict.NoOutcome())`
        // and for the same stated reason: "the only thing that stops a third one being added is
        // making 'produced nothing' itself an outcome that gets reported."
        gatedExisting.Subscribe(
            existing =>
            {
                answered = true;
                // Trail stages (MeshWeaver#2543): after HANDLER_EXIT this handler owes its reply from
                // detached work, and the pending-callback report could only say "no reply yet".
                if (existing is null)
                {
                    hub.NoteRequestStage(request.Id, "UPSERT_READ absent → create");
                    DispatchInnerCreate();
                    return;
                }
                if (inboundRequest.SnapshotVersion is { } snapshotVersion)
                {
                    // A write that states the version its snapshot was taken at takes its own
                    // branch: write access is established FIRST, and only then is the stored
                    // node compared with what was offered. See ApplyUnderVersionPrecondition.
                    hub.NoteRequestStage(request.Id, "UPSERT_READ existing → version precondition");
                    WhenWriteAccessIsEstablished(() => ApplyUnderVersionPrecondition(existing, snapshotVersion));
                    return;
                }
                if (IsNoOpUpsert(existing, node, hub.JsonSerializerOptions, upsertMeshConfig, inboundRequest.Folds))
                {
                    hub.NoteRequestStage(request.Id, "UPSERT_READ existing → no-op probe");
                    SkipNoOpIfAuthorized(existing);
                    return;
                }
                hub.NoteRequestStage(request.Id, "UPSERT_READ existing → update");
                ApplyUpdateViaStream(existing, existing.NodeType);
            },
            ex =>
            {
                answered = true;
                hub.NoteRequestStage(request.Id, "UPSERT_READ faulted");
                logger.LogWarning(ex,
                    "[CreateOrUpdate] persistence read failed for {Path}", node.Path);
                PostFail(
                    LocalizableText.Keyed($"Persistence read failed: {ex.Message}",
                        "activity.node.upsert.readFailed", ("error", ex.Message)),
                    NodeUpsertRejectionReason.Unknown, NodeUpsertRejection.ClassifyFailureKind(ex));
            },
            () =>
            {
                if (answered)
                    return;
                logger.LogWarning(
                    "[CreateOrUpdate] the existing-node read for {Path} completed WITHOUT a result — "
                    + "neither a node nor a fault. Answering the caller with a refusal rather than "
                    + "leaving it to wait out its budget (MeshWeaver#2454).", node.Path);
                PostFail(
                    LocalizableText.Keyed(
                        "The existing-node read completed without producing a result or a fault, so the "
                        + "upsert could not decide between create and update. Retry; if it recurs, the "
                        + "storage adapter's Read is completing empty rather than emitting null.",
                        "activity.node.upsert.readCompletedEmpty"),
                    NodeUpsertRejectionReason.Unknown);
            });

        return request.Processed();

        void DispatchInnerCreate()
        {
            // Claimed by whichever arm answers first, so the three terminal states cannot double-post.
            var innerAnswered = false;
            var inner = new CreateNodeRequest(node) { CreatedBy = requestedBy };
            // 🚨 PRE-REGISTERING Observe(request, options) — never Post-then-Observe(delivery) (#981).
            //
            // This runs OFF the hub action block: `existingObs` is `persistence.Read(...)`, which for
            // any adapter that is not a synchronous in-memory hit (partition-routed / embedded-resource
            // / pooled backends) emits on an I/O thread. So `hub.Post` here is NOT reentrant into the
            // turn loop — `KickDrain` finds `draining == false` and schedules the turn onto
            // `turnScheduler` STRAIGHT AWAY, on another thread, while this thread walks on to the next
            // statement. `PostImplGeneric` also runs `ScheduleNotify` synchronously, so POSTED /
            // RECEIVED / ENQUEUED are already behind us by the time `Post` returns.
            //
            // With the old `Post(...)` + `Observe(forwarded)` pair, everything between those two
            // statements was unprotected: preempt this thread (a saturated CI runner does exactly
            // that) and the turn can run the whole create and post its `CreateNodeResponse` first.
            // `HandleCallbacks` finds no subject for the correlation, treats the response as consumed
            // and DROPS it — then this line registers a subject that nothing will ever answer. The
            // upsert never replies, and the caller's callback sits pending until the teardown
            // quiescing budget reports it as a leaked `CreateNodeRequest@mesh/<self>`.
            //
            // It also destroyed the evidence: `RequestFateLedger` starts a trail at REGISTRATION, so
            // the post-hoc overload lost POSTED/RECEIVED/ENQUEUED/ROUTED and left a trail reading
            // "AWAITING → REGISTERED_AFTER_POST" and nothing else — which is precisely the capture
            // that could not name this mechanism.
            //
            // `Observe(request, options)` registers the AsyncSubject BEFORE posting, so the response
            // is buffered no matter how early it lands, and the trail records every stage.
            //
            // Identity is unaffected by the swap. The overload re-seeds emissions from the AMBIENT
            // context, which is exactly what is unreliable on this thread (MeshService.CreateNode's
            // note) — but nothing here leans on it: `inner.CreatedBy` pins the identity as a request
            // FIELD, the post stamps `inboundCtx` explicitly, `ApplyUpdateViaStream` opens its own
            // `SwitchAccessContext(inboundCtx)`, and PostOk/PostFail are `ResponseFor` posts.
            // Resolved while this hub is alive; the verdict deadline fires later.
            var reportTimeout = hub.ServiceProvider.TimeoutTerminalReporter();
            hub.Observe(inner, o =>
                {
                    var withTarget = o.WithTarget(hub.Address);
                    return inboundCtx is not null ? withTarget.WithAccessContext(inboundCtx) : withTarget;
                })
                // 🚨 Take(1) BEFORE Timeout, so the deadline is TOTAL rather than Rx's
                // inter-emission one — the exact trap #3550 removed from the release wave.
                .Take(1)
                // The bound runs on the mesh's CreateVerdictClock — the real clock unless a test
                // registered a virtual one to drive this very refusal without sitting it out.
                .Timeout(InnerCreateVerdictBound, CreateVerdictClock.For(hub.ServiceProvider))
                .Subscribe(
                    d =>
                    {
                        innerAnswered = true;
                        if (d.Message is CreateNodeResponse cr && cr.Success && cr.Node is not null)
                            PostOk(cr.Node, isCreate: true, $"Created node at '{node.Path}'",
                                "activity.node.created");
                        // Upsert semantics must be RACE-FREE: the read-then-branch above is a
                        // TOCTOU — the node can materialise between the persistence read (null)
                        // and the inner create's own existence check (e.g. an earlier write of
                        // the same path flushing through the DEBOUNCED per-node persist, the
                        // partition bootstrap's root heal, or any concurrent creator). A verb
                        // named create-OR-update must never fail "already exists" — losing the
                        // create race simply means the node exists NOW, so fall through to the
                        // update path (same treat-as-success rule EnsurePartitionBootstrap
                        // documents for its own root-create race).
                        else if ((d.Message as CreateNodeResponse)?.RejectionReason
                                 == NodeCreationRejectionReason.NodeAlreadyExists)
                        {
                            logger.LogDebug(
                                "[CreateOrUpdate] lost the create race for {Path}; applying as update",
                                node.Path);
                            // 🚨 existingNodeType: null — NOT node.NodeType. We lost the race, so we
                            // never read the node that won it and have no idea what type it carries;
                            // the inner create was refused at its existence check, BEFORE its own
                            // NodeType check ever ran. Passing the incoming type here would make the
                            // gate compare a value against itself and pass having checked nothing —
                            // the create-race shape of the #2993 hole. Unknown means: prove the type
                            // resolves.
                            //
                            // A version precondition travels with it: the durable row was absent
                            // when this handler read it, so there is no stored version to compare
                            // up front — the write lambda compares against the node as this hub
                            // holds it. Same rule as the existing-node branch: the precondition is
                            // only evaluated for a caller established to hold write access.
                            if (inboundRequest.SnapshotVersion is not null)
                                WhenWriteAccessIsEstablished(() => ApplyUpdateViaStream(node, existingNodeType: null, existingIsStored: false));
                            else
                                ApplyUpdateViaStream(node, existingNodeType: null, existingIsStored: false);
                        }
                        // 🚨 AN OwnerDisposing NACK IS NOT RE-DRIVEN HERE, AND THE REASON IS
                        // STRUCTURAL (#3510). The obvious symmetry with the patch leg — re-enqueue
                        // against the fresh activation, capped at
                        // MeshNodeStreamHandle.MaxOwnerDisposingReenqueues — would be UNREACHABLE
                        // code on this branch, and unreachable code that looks like a recovery is
                        // worse than none: it reads to the next person as a covered case.
                        //
                        // The inner create is posted to THIS hub's own address (see the #981 note
                        // above, which is why it must stay that way), so the ONLY activation whose
                        // disposal can mint that NACK for it is this hub — and a hub past
                        // DisposeHostedHubs cannot take a re-drive. A re-attempt would buy a second
                        // InnerCreateVerdictBound of silence before the identical refusal, which is
                        // the band-aid shape this repository refuses.
                        //
                        // 🚨 AND A CALLER-SIDE RE-DRIVE IS NOT SHIPPED EITHER, ON EVIDENCE. The
                        // obvious next move — re-post from `MeshService.CreateNode`, the way
                        // `MeshNodeStreamHandle` re-enqueues a patch — was written and MEASURED, and
                        // it does not work on this lane: node CRUD executes on
                        // `portal/nodeops-{meshId}`, a stream-ROUTED address that is unregistered
                        // when its hub is disposed and is NOT re-materialised by posting to it. The
                        // re-post is answered `RouteMessage: NotFound … No node found at
                        // 'portal/nodeops-…'`, so the retry buys one extra round trip before the
                        // identical failure — a bound-widening band-aid, not a recovery. Making that
                        // address re-form is its own change; until it does, a retry here would be a
                        // promise the transport cannot keep.
                        //
                        // What this branch does IS the Expectation #3510 states — *"the install
                        // fails in milliseconds with a name instead of running out a 10-minute
                        // bound"*: the caller is answered IMMEDIATELY, carrying the owner's own
                        // words and its structured code, instead of waiting out
                        // InnerCreateVerdictBound for "the outcome is unknown".
                        else
                            PostFail(
                                // The inner Error is the create handler's own words — verbatim
                                // upstream output, so it carries no key of ours. Only the
                                // no-response literal is this handler's sentence.
                                (d.Message as CreateNodeResponse)?.Error is { Length: > 0 } innerError
                                    ? LocalizableText.Verbatim(innerError)
                                    : LocalizableText.Keyed("Inner CreateNode returned no response",
                                        "activity.node.upsert.innerCreateNoResponse"),
                                MapCreateRejection((d.Message as CreateNodeResponse)?.RejectionReason));
                    },
                    ex =>
                    {
                        innerAnswered = true;
                        if (ex is TimeoutException)
                        {
                            hub.NoteRequestStage(request.Id, "UPSERT_CREATE_NO_VERDICT");
                            reportTimeout(new TimeoutTerminal(
                                TimeoutTerminalKinds.CreateVerdict, node.Path,
                                $"the inner CreateNode for '{node.Path}' produced no response within "
                                + $"{InnerCreateVerdictBound.TotalSeconds:0}s"));
                            logger.LogWarning(
                                "[CreateOrUpdate] the inner CreateNode for {Path} produced no response "
                                + "within {Bound} — answering the caller with a refusal rather than "
                                + "leaving it to wait out its budget. The outcome is unknown: the node "
                                + "may already be persisted while post-creation work or its response "
                                + "is still pending. A missing response does not prove rollback.",
                                node.Path, InnerCreateVerdictBound);
                            PostFail(
                                LocalizableText.Keyed(
                                    $"The create for '{node.Path}' produced no response within "
                                    + $"{InnerCreateVerdictBound.TotalSeconds:0}s. The outcome is unknown; "
                                    + "the node may already have been persisted. Check its state before retrying.",
                                    "activity.node.upsert.createNoVerdict",
                                    ("path", node.Path),
                                    ("seconds", InnerCreateVerdictBound.TotalSeconds.ToString("0"))),
                                NodeUpsertRejectionReason.Unknown);
                            return;
                        }
                        logger.LogWarning(ex,
                            "[CreateOrUpdate] inner CreateNode faulted for {Path}", node.Path);
                        PostFail(
                            LocalizableText.Keyed($"Inner CreateNode faulted: {ex.Message}",
                                "activity.node.upsert.innerCreateFaulted", ("error", ex.Message)),
                            NodeUpsertRejectionReason.Unknown, NodeUpsertRejection.ClassifyFailureKind(ex));
                    },
                    () =>
                    {
                        // The third terminal state, for the same reason the READ leg above has one
                        // (#2454): a two-arm Subscribe says NOTHING when the source completes empty,
                        // and the handler has already returned Processed() by then.
                        if (innerAnswered)
                            return;
                        hub.NoteRequestStage(request.Id, "UPSERT_CREATE_COMPLETED_EMPTY");
                        logger.LogWarning(
                            "[CreateOrUpdate] the inner CreateNode for {Path} COMPLETED without a "
                            + "response and without a fault. Answering the caller with a refusal "
                            + "(#3510).", node.Path);
                        PostFail(
                            LocalizableText.Keyed(
                                $"The create for '{node.Path}' completed without producing a response. It "
                                + "was NOT applied; retry against the fresh activation.",
                                "activity.node.upsert.createCompletedEmpty", ("path", node.Path)),
                            NodeUpsertRejectionReason.Unknown);
                    });
        }

        // 🚨 THE VERSION PRECONDITION (CreateOrUpdateNodeRequest.SnapshotVersion). Full-instance
        // mode takes Content wholesale and never looks at the incoming Version, so a snapshot
        // written back after the node moved on puts every member it carries back to its older
        // value and is acknowledged as a success. A caller that states the version its snapshot
        // was taken at is refused instead when the node is past it — answered, with both versions
        // named, never applied and never dropped.
        //
        // STALE means two things at once: the node carries a strictly higher version than the one
        // offered, AND applying the snapshot would change it. The second half is not a loophole.
        // A cross-hub `stream.Update` hands its caller the node it computed locally, at the BASE
        // version (only the owner mints), so the common "write, then save what the write
        // returned" idiom always offers a version one behind the row it just produced — carrying
        // exactly what that row holds. A snapshot that would change nothing has nothing to put
        // back, and is acknowledged as unchanged whatever its version.
        //
        // Two readings, because neither alone is the node's current state:
        //   • `existing` — the DURABLE row this handler read. Trails an own-node write by the
        //     persistence sampler's debounce.
        //   • `live` — the node as THIS hub holds it, inside the write lambda (WriteThroughStream).
        //     For a node this hub does not own that is its mirror, which trails the owner.
        // Both only ever trail, so a version above the offered one on EITHER is proof the node has
        // moved on — that verdict is right whatever the owner holds, which is what makes a guard
        // on a mirror sound here (Doc/Architecture/ConditionalWritesAcrossHubs). When both trail,
        // the write leaves as a merge patch carrying the base value of each changed leaf, and the
        // owner refuses a leaf it has since changed; the re-attempt runs the lambda against newer
        // state and lands here.
        //
        // Strictly greater, never "different": a snapshot AT the current version writes, and so
        // does one carrying a higher version — the same strict-regression rule
        // MonotonicWriteGuardStorageAdapter applies to a raw write.
        bool IsStaleAgainst(MeshNode held, long snapshotVersion) =>
            held.Version > snapshotVersion
            && !IsNoOpUpsert(held, node, hub.JsonSerializerOptions, upsertMeshConfig, inboundRequest.Folds);

        void ApplyUnderVersionPrecondition(MeshNode existing, long snapshotVersion)
        {
            if (IsStaleAgainst(existing, snapshotVersion))
            {
                PostStaleSnapshot(existing.Version, snapshotVersion);
                return;
            }
            if (IsNoOpUpsert(existing, node, hub.JsonSerializerOptions, upsertMeshConfig, inboundRequest.Folds))
            {
                // Write access is already established (WhenWriteAccessIsEstablished), which is
                // all SkipNoOpIfAuthorized would have asked.
                logger.LogDebug(
                    "[CreateOrUpdate] no-op upsert for {Path}: identical to persisted state; skipped",
                    node.Path);
                PostOk(existing, isCreate: false,
                    $"Node at '{node.Path}' unchanged — no-op upsert skipped",
                    "activity.node.unchanged");
                return;
            }
            ApplyUpdateViaStream(existing, existing.NodeType);
        }

        void PostStaleSnapshot(long heldVersion, long snapshotVersion)
        {
            hub.NoteRequestStage(request.Id,
                $"UPSERT_STALE_SNAPSHOT held={heldVersion} offered={snapshotVersion}");
            logger.LogWarning(
                "[CreateOrUpdate] REFUSED {Path}: the write requested by {User} carries a snapshot taken at "
                + "Version={SnapshotVersion}, and the node is at Version={HeldVersion}. Applying it would put "
                + "every member the snapshot carries back to its older value. Nothing was written.",
                node.Path, requestedBy, snapshotVersion, heldVersion);
            PostFail(
                LocalizableText.Keyed(
                    $"The write to '{node.Path}' carries a snapshot taken at version {snapshotVersion}, and "
                    + $"the node is now at version {heldVersion}. Nothing was written: applying it would "
                    + "undo the changes made since. Read the node again and apply the change to what it "
                    + "holds now.",
                    "activity.node.upsert.staleSnapshot",
                    ("path", node.Path),
                    ("offeredVersion", snapshotVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("storedVersion", heldVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                NodeUpsertRejectionReason.Unknown, NodeUpsertFailureKind.StaleSnapshot);
        }

        // 🚨 A refusal that names the stored version is a statement ABOUT THE NODE, so the version
        // precondition is not looked at until the requester is established to hold write access —
        // the same predicate SkipNoOpIfAuthorized applies before it acknowledges a no-op, and the
        // same evaluator the owner's [RequiresPermission(Update)] gate on PatchDataRequest asks.
        // Anyone else is refused here, whatever version they offered: an answer that depended on
        // the version would let a caller who may not read the node find its version by offering
        // one after another.
        //
        // Three outcomes, never two (MeshWeaver#2454 / #3674): granted, denied, and NO VERDICT —
        // a probe that faulted, stalled past its bound or completed empty. No verdict is refused
        // as well, and says that it is not a denial.
        void WhenWriteAccessIsEstablished(Action evaluate)
        {
            IObservable<bool> probe;
            if (requestedBy is not { Length: > 0 } requester)
                probe = Observable.Return(false);
            else
            {
                // The evaluator snapshots the ambient AccessContext on the calling thread (the
                // API-token clamp, the hub credential). This runs inside the persistence-read
                // callback, where that AsyncLocal is not reliably set — restore the inbound
                // identity around the synchronous capture, as WriteThroughStream does.
                var accessService = hub.ServiceProvider.GetService<AccessService>();
                using (inboundCtx is not null && accessService is not null
                    ? accessService.SwitchAccessContext(inboundCtx)
                    : null)
                {
                    probe = hub.GetEffectivePermissions(node.Path, requester)
                        .TakeDecisionOutsideGate()
                        .Timeout(NodeOpForwardTimeout)
                        .Select(p => p.HasFlag(Permission.Update) || p.HasFlag(Permission.Sync));
                }
            }

            DetachedReplyOutcome.Of(probe)
                .Subscribe(
                    outcome =>
                    {
                        // A switch EXPRESSION over the closed outcome, so the compiler proves every
                        // termination is answered (a missing case is CS8509, an error in CI).
                        Action reply = outcome switch
                        {
                            DetachedReplyOutcome<bool>.Emitted(true) => evaluate,
                            DetachedReplyOutcome<bool>.Emitted(false) => RefuseUnauthorized,
                            DetachedReplyOutcome<bool>.Faulted(var probeError) => () => RefuseUndetermined(probeError),
                            DetachedReplyOutcome<bool>.CompletedEmpty => () => RefuseUndetermined(null),
                        };
                        reply();
                    },
                    // The subscriber's OWN contract, never the probe's: the probe's fault arrives
                    // as `Faulted` on the outcome above.
                    ex => logger.LogWarning(ex,
                        "[CreateOrUpdate] the version-precondition gate for {Path} threw while acting on its outcome",
                        node.Path));

            void RefuseUnauthorized()
            {
                logger.LogWarning(
                    "[CreateOrUpdate] REFUSED {Path}: {User} does not hold Update on it, so the "
                    + "write's version precondition was not evaluated. Nothing was written.",
                    node.Path, requestedBy);
                PostFail(
                    LocalizableText.Keyed(
                        $"Access denied: the write to '{node.Path}' needs Update permission on "
                        + "the node. Nothing was written.",
                        "activity.node.upsert.preconditionUnauthorized", ("path", node.Path)),
                    NodeUpsertRejectionReason.Unauthorized);
            }

            // A fault and an empty completion are both NON-verdicts: refused, and said to be so.
            void RefuseUndetermined(Exception? probeError)
            {
                if (probeError is not null)
                    logger.LogWarning(probeError,
                        "[CreateOrUpdate] REFUSED {Path}: the permission probe for {User} faulted, so "
                        + "the write's version precondition was not evaluated. Nothing was written.",
                        node.Path, requestedBy);
                else
                    logger.LogWarning(
                        "[CreateOrUpdate] REFUSED {Path}: the permission probe for {User} completed "
                        + "without a verdict, so the write's version precondition was not evaluated. "
                        + "Nothing was written.",
                        node.Path, requestedBy);
                PostFail(
                    LocalizableText.Keyed(
                        $"The write to '{node.Path}' was not evaluated: whether the requester may "
                        + "write the node could not be established. This is not a denial and nothing "
                        + "was written — retry.",
                        "activity.node.upsert.preconditionUndetermined", ("path", node.Path)),
                    NodeUpsertRejectionReason.Unknown,
                    NodeUpsertRejection.ClassifyFailureKind(probeError));
            }
        }

        // 🚨 THE NO-OP UPSERT GUARD — the owner-side churn breaker. An upsert whose applied fields
        // are IDENTICAL to the persisted state must not reach the owner: the stream write
        // unconditionally re-stamps LastModified and mints a fresh Version, which re-broadcasts the
        // node to every subscriber (the deploy screen-flicker), appends a version-history row, and
        // for NodeType/Code nodes can flip IsDirty into a pointless recompile + hub recycle. A full
        // re-sync of unchanged content (a GitSync re-import whose _Activity manifest was lost, a
        // plugin re-install without a manifest) hits this for EVERY node. Acknowledge with the
        // persisted state instead — but only for a caller who could have written anyway
        // (SkipNoOpIfAuthorized): success-without-write must never become a permission bypass or a
        // content-confirmation oracle for callers the owner would have refused.
        void SkipNoOpIfAuthorized(MeshNode existing)
        {
            // 🚨 THREE terminal states, not two (MeshWeaver#2454 / #3674) — and on THIS leg the
            // empty one is not a theoretical Rx corner, it is a documented outcome of the source.
            // `GetEffectivePermissions` terminating without ever emitting is half of what
            // HubPermissionExtensions classifies as `Undetermined` — "because it FAULTED, or
            // because it terminated without ever emitting (issue #2742)". Against a two-arm
            // Subscribe that is SILENCE: neither PostOk nor the write path runs, nothing is
            // logged, the handler has already returned Processed(), and the caller waits out its
            // whole budget for a verdict that is never coming. That is #3674's shape on the branch
            // a RE-INSTALL takes (CD 7950: "[FAIL] Chess … idempotence: re-install failed"), since
            // re-installing identical content is precisely a no-op upsert.
            DetachedReplyOutcome.Of(
                    string.IsNullOrEmpty(requestedBy)
                        ? Observable.Return(false)
                        // 🚨 TakeDecisionOutsideGate, not a bare Take(1) — #899. Both branches of
                        // the Subscribe below do real work (PostOk, or ApplyUpdateViaStream — a
                        // cross-hub stream write that publishes). See
                        // HubPermissionExtensions.TakeDecisionOutsideGate.
                        : hub.GetEffectivePermissions(node.Path, requestedBy!)
                            .TakeDecisionOutsideGate()
                            .Timeout(NodeOpForwardTimeout)
                            .Select(p => p.HasFlag(Permission.Update) || p.HasFlag(Permission.Sync))
                            .Catch((Exception _) => Observable.Return(false)))
                .Subscribe(
                    outcome =>
                    {
                        // A switch EXPRESSION over the closed outcome: the compiler proves every
                        // termination is answered. Every arm but "authorized" takes the write path:
                        // not (provably) authorized → the normal owner path stays the single
                        // authority on allow/deny; it will refuse exactly as before.
                        Action reply = outcome switch
                        {
                            DetachedReplyOutcome<bool>.Emitted(true) => SkipNoOp,
                            DetachedReplyOutcome<bool>.Emitted(false) => TakeWritePath,
                            DetachedReplyOutcome<bool>.Faulted(var probeError) => () =>
                            {
                                logger.LogDebug(probeError,
                                    "[CreateOrUpdate] no-op permission probe failed for {Path}; taking the write path",
                                    node.Path);
                                TakeWritePath();
                            },
                            // A NON-VERDICT, not a denial. Treated exactly as the fault is: the
                            // optimisation steps aside and the owner stays the single authority on
                            // allow/deny. Answering "skipped" here would be a success-without-write
                            // on unproven authority; answering nothing at all is what #3674 is.
                            DetachedReplyOutcome<bool>.CompletedEmpty => () =>
                            {
                                logger.LogWarning(
                                    "[CreateOrUpdate] the no-op permission probe for {Path} COMPLETED "
                                    + "without a verdict; taking the write path rather than leaving the "
                                    + "caller to wait out its budget (MeshWeaver#3674).",
                                    node.Path);
                                TakeWritePath();
                            },
                        };
                        reply();

                        void SkipNoOp()
                        {
                            logger.LogDebug(
                                "[CreateOrUpdate] no-op upsert for {Path}: identical to persisted state; skipped",
                                node.Path);
                            PostOk(existing, isCreate: false,
                                $"Node at '{node.Path}' unchanged — no-op upsert skipped",
                                "activity.node.unchanged");
                        }

                        void TakeWritePath() => ApplyUpdateViaStream(existing, existing.NodeType);
                    },
                    // The subscriber's OWN contract, never the probe's: the probe's fault arrives
                    // as `Faulted` on the outcome above.
                    ex => logger.LogWarning(ex,
                        "[CreateOrUpdate] the no-op probe for {Path} threw while acting on its outcome",
                        node.Path));
        }

        // 🚨 THE UPDATE-PATH NODETYPE GATE (issue #2993). The CREATE branch has always refused a
        // NodeType that resolves to nothing; this branch did not, which made `update` a supported
        // route to CREATE the orphan condition — an instance whose per-node hub can never activate,
        // so it reads as Unavailable, renders empty and never reaches a verdict, with nothing
        // naming why. Every upsert writer (GitSync import, plugin install, node copy/move, webhook,
        // instance sync, MCP) arrives here, so this is the one seam that covers them all.
        //
        // It judges a CHANGE, never a state: an upsert that keeps the node's current NodeType (or
        // omits it — the null-keeps-state convention) is preserving what is already stored, and
        // refusing that would make an already-mistyped node permanently un-editable. See
        // NodeTypeResolution.ChangesNodeType.
        //
        // The ONE bypass is CreateOrUpdateNodeRequest.AllowUnresolvableNodeType — the import
        // ordering escape hatch, documented on the property and pinned to its single caller by
        // UnresolvableNodeTypeBypassGuard. It is never silent: taking it logs a warning here.
        void ApplyUpdateViaStream(MeshNode existing, string? existingNodeType, bool existingIsStored = true)
        {
            if (!NodeTypeResolution.ChangesNodeType(node.NodeType, existingNodeType))
            {
                WriteThroughStream(existing);
                return;
            }

            if (inboundRequest.AllowUnresolvableNodeType)
            {
                logger.LogWarning(
                    "[CreateOrUpdate] {Path}: writing NodeType '{NodeType}' WITHOUT the existence "
                    + "check — the caller took CreateOrUpdateNodeRequest.AllowUnresolvableNodeType "
                    + "(the import ordering escape hatch). If '{NodeType}' never lands, this node "
                    + "is stranded: it will read as Unavailable. See Doc/Architecture/DanglingNodeTypes.",
                    node.Path, node.NodeType, node.NodeType);
                WriteUnlessATransitionRuleRefuses(existing, existingIsStored);
                return;
            }

            // Total by construction, same rule and same reason as the write leg below
            // (MeshWeaver#2454 / #3674): this subscription is on the handler's DETACHED reply path,
            // so a probe that completed without an answer would post nothing at all and leave the
            // caller to wait out its budget. `Resolve` ends in `IStorageAdapter.Read` (falling back
            // to `Exists`), whose implementations are free to complete empty — the routing proxy's
            // is a request/response `Observe(...).Take(1)`, which is empty the moment the partition
            // hub answers nothing.
            DetachedReplyOutcome.Of(NodeTypeResolution.ResolveWithShippedTypes(
                    hub, node, inboundRequest.ShippedNodeTypes, inboundCtx))
                .Subscribe(
                    outcome =>
                    {
                        // A switch EXPRESSION over the closed outcome: the compiler proves every
                        // termination is answered (a missing case is CS8509, an error in CI).
                        Action reply = outcome switch
                        {
                            DetachedReplyOutcome<NodeTypeVerdict>.Emitted({ Resolves: true }) =>
                                () => WriteUnlessATransitionRuleRefuses(existing, existingIsStored),
                            DetachedReplyOutcome<NodeTypeVerdict>.Emitted(var verdict) => () => RefuseUnregistered(verdict),
                            DetachedReplyOutcome<NodeTypeVerdict>.Faulted(var probeError) => () => RefuseProbeFault(probeError),
                            DetachedReplyOutcome<NodeTypeVerdict>.CompletedEmpty => RefuseProbeSilence,
                        };
                        reply();

                        void RefuseProbeFault(Exception probeError)
                        {
                            // 🚨 A VERDICT AND A NON-VERDICT ARE NOT THE SAME ANSWER. The probe
                            // faulted, so we do NOT know whether the type exists — refuse (a write
                            // here could strand the node permanently) but say which of the two it
                            // is, and classify it as Unknown rather than InvalidNodeType so a
                            // caller cannot read it as "go create that type".
                            logger.LogWarning(probeError,
                                "[CreateOrUpdate] {Path}: the NodeType existence probe for '{NodeType}' "
                                + "faulted; refusing the update rather than risking a dangling type.",
                                node.Path, node.NodeType);
                            PostFail(
                                NodeTypeResolution.ProbeFailed(node.Path, node.NodeType!, probeError),
                                NodeUpsertRejectionReason.Unknown);
                        }

                        void RefuseProbeSilence()
                        {
                            // Silence is a non-verdict too, and by the same rule it is a refusal
                            // that says so — never "not registered", which would send the caller
                            // off to create a type that may well already exist.
                            logger.LogWarning(
                                "[CreateOrUpdate] {Path}: the NodeType existence probe for '{NodeType}' "
                                + "COMPLETED without an answer; refusing the update rather than "
                                + "risking a dangling type (MeshWeaver#3674).",
                                node.Path, node.NodeType);
                            PostFail(
                                NodeTypeResolution.ProbeFailed(node.Path, node.NodeType!,
                                    new InvalidOperationException(
                                        "the existence probe completed without producing an answer")),
                                NodeUpsertRejectionReason.Unknown);
                        }

                        void RefuseUnregistered(NodeTypeVerdict verdict)
                        {
                            // 🚨 "Not registered" and "the path is TAKEN" are different remedies, and
                            // only one of them is "create the type" (#5008/#2231). The verdict carries
                            // the occupant when something is provably in the way, so say which.
                            logger.LogWarning(
                                "[CreateOrUpdate] REFUSED {Path}: NodeType '{NodeType}' is not registered "
                                + "(it was '{ExistingNodeType}'){Occupant}. An update may not introduce a "
                                + "NodeType that resolves to nothing.",
                                node.Path, node.NodeType, existingNodeType,
                                verdict.Occupant is { } occupied ? $" — {occupied}" : string.Empty);
                            PostFail(
                                NodeTypeResolution.LocalizedRefusalFor(verdict, node.Path, node.NodeType!),
                                NodeUpsertRejectionReason.InvalidNodeType);
                        }
                    },
                    // The subscriber's OWN contract, never the probe's: the probe's fault arrives
                    // as `Faulted` on the outcome above, so anything reaching here is a throw out of
                    // PostFail / WriteThroughStream.
                    ex => logger.LogWarning(ex,
                        "[CreateOrUpdate] the NodeType gate for {Path} threw while acting on its outcome",
                        node.Path));
        }

        // A RETYPE is judged by the validators whose rule turns on the type
        // (INodeTypeTransitionValidator), because this branch runs no validator chain of its own.
        // Without this, a node created as one type and retyped here skips a rule its create would
        // have met: a Markdown node at `{p}/_Storage/_Policy` retyped to PartitionAccessPolicy is
        // stored where the permission fold never reads it (PolicyPlacementValidator). Only reached
        // when the NodeType CHANGES, so an unchanged node is never re-judged.
        //
        // `existingIsStored: false` is the lost-create-race branch, which never read the node that
        // won: the gate then reads it itself, so the winner's real type is what the rule judges.
        void WriteUnlessATransitionRuleRefuses(MeshNode existing, bool existingIsStored)
        {
            DetachedReplyOutcome.Of(NodeTypeTransitionGate.FirstRefusal(
                    hub, node, existingIsStored ? existing : null, inboundCtx))
                .Subscribe(
                    outcome =>
                    {
                        // A switch EXPRESSION over the closed outcome: the compiler proves every
                        // termination is answered (a missing case is CS8509, an error in CI).
                        Action reply = outcome switch
                        {
                            TransitionOutcome.Emitted(null) => () => WriteThroughStream(existing),
                            TransitionOutcome.Emitted({ } refused) => () =>
                            {
                                logger.LogWarning("[CreateOrUpdate] REFUSED {Path}: {Refusal}",
                                    node.Path, refused.Refusal.English);
                                PostFail(refused.Refusal, refused.Reason == NodeRejectionReason.Unavailable
                                    ? NodeUpsertRejectionReason.Unknown
                                    : NodeUpsertRejectionReason.ValidationFailed);
                            },
                            TransitionOutcome.Faulted(var gateError) => () => RefuseNotJudged(gateError),
                            TransitionOutcome.CompletedEmpty => () => RefuseNotJudged(null),
                        };
                        reply();

                        // The gate faulted or answered nothing: no verdict, so refuse — and say
                        // it was not judged rather than that it was invalid.
                        void RefuseNotJudged(Exception? gateError)
                        {
                            logger.LogWarning(gateError,
                                "[CreateOrUpdate] {Path}: the NodeType transition gate reached no verdict; refusing.",
                                node.Path);
                            PostFail(
                                LocalizableText.Keyed(
                                    $"Updating '{node.Path}' was refused: whether it may change the node's type "
                                    + "could not be decided, so nothing was written. This is NOT a statement "
                                    + "about the request; retry shortly.",
                                    "activity.node.update.transitionNotJudged", ("path", node.Path)),
                                NodeUpsertRejectionReason.Unknown);
                        }
                    },
                    ex => logger.LogWarning(ex,
                        "[CreateOrUpdate] the NodeType transition gate for {Path} threw while acting on its outcome",
                        node.Path));
        }

        void WriteThroughStream(MeshNode existing)
        {
            // From here the reply rides the per-node owner's PatchDataResponse (its own trail
            // carries the PATCH_* stages); a trail ending at this stage is waiting on that owner.
            hub.NoteRequestStage(request.Id, $"UPSERT_WRITE_THROUGH_STREAM path={existing.Path}");
            // Apply the update through the canonical mesh-node stream write API
            // (UpdateNodeRequest retired). hub.GetMeshNodeStream(path).Update routes
            // to the owning per-node hub via the IMeshNodeStreamCache (RFC 7396 merge
            // patch); the owner re-validates RLS + stamps auditing authoritatively and
            // its MeshNodeTypeSource debounces + persists. A denial surfaces on the
            // returned observable's OnError (the cache's write gate raises it when the
            // caller's permissions are warm).
            //
            // AccessContext: this runs inside the persistence-read Subscribe callback,
            // which may land on a non-handler thread where the AsyncLocal identity is
            // no longer set. Stamp the inbound identity around the synchronous
            // Update() call so its eager AccessContext capture (for both the merge
            // lambda and the outbound patch's WithAccessContext) sees the originating
            // user rather than null.
            var accessService = hub.ServiceProvider.GetService<AccessService>();
            using (inboundCtx is not null && accessService is not null
                ? accessService.SwitchAccessContext(inboundCtx)
                : null)
            {
                // Apply the source-node update onto the LIVE node (the lambda parameter),
                // not a separately-read `existing` snapshot — avoids clobbering a concurrent
                // edit.
                //
                // 🚨 But the VERSION and the identity stamps are floored on the DURABLE row this
                // handler already read, not on the owner's live snapshot. Version is the node's
                // monotonic persistence clock, and `MonotonicWriteGuardStorageAdapter` REFUSES any
                // write that lands below the stored row. When the owner's live snapshot is BEHIND
                // durable truth — a hub that could not hydrate the stored node and started from a
                // blank `MeshNode.FromPath` — the mint comes out at 1, the guard refuses it, and
                // the owner's `AdoptDurableTruth` rebase then re-adopts the stored row: the
                // upsert's content is discarded while the request reports SUCCESS.
                //
                // That is not a corner case, it is how a GHOST PARTITION ROOT becomes permanent
                // (#902/#638): a content-less root at some version can be neither read, nor
                // created ("Node already exists"), nor upserted — every repair is silently thrown
                // away, which is exactly how the platform's Agent catalog stayed gone with no
                // mechanism anywhere able to restore it. Flooring on the row we JUST read makes
                // the write forward by construction, so the repair lands on the first attempt.
                // Content is untouched by this: it still comes from `live`.
                // The fold step, as a named function so the merge reads in the order it runs:
                // full-instance merge, then the folds that override the members they name.
                MeshNode FoldOntoLive(MeshNode mergedNode, MeshNode liveNode) =>
                    inboundRequest.Folds is { Count: > 0 }
                        ? mergedNode with
                        {
                            Content = ContentFolds.Apply(
                                mergedNode.Content, liveNode, inboundRequest.Folds, hub.JsonSerializerOptions),
                        }
                        : mergedNode;

                // The version this hub held when the write lambda last ran and found the
                // snapshot stale — 0 while it has not. Written by the lambda, which the write
                // path may run more than once (a conflict re-attempt runs it against newer
                // state), and read once the write has settled; the LAST run is the one whose
                // result the write reports.
                long staleAgainstVersion = 0;

                // The icon rule (IconSafety) for the one update verb that runs no validator chain.
                // Judged INSIDE the write lambda, against `live` — the node the merge is applied to —
                // never against the durable row read above, which can trail it: a stored icon the
                // owner has since repaired would otherwise compare "unchanged" and be written back.
                // Same CHANGE-not-state rule as IconMarkupValidator: a merge that leaves the live icon
                // as it is passes whatever it holds. Last run wins, like staleAgainstVersion.
                string? iconRefusal = null;

                var write = hub.GetMeshNodeStream(node.Path)
                    // 1b', on the MERGED node. The create path repairs a stale self-default MainNode
                    // before it is ever stored; the update path has to repair it AFTERWARDS, because
                    // the stale value lives on `live` and a full-instance source provably cannot move
                    // a MainNode back onto the node's own path. Running it on the merge result is
                    // what makes a re-import heal the six Skill nodes #2939 measured — a
                    // GetMeshNodeStream patch CAN express it, which is the route MeshNode.MainNode's
                    // remarks name as the only one that restores a main node.
                    // 🚨 The FOLDS run here and nowhere else (#4928). This lambda is the one place
                    // in the upsert that holds `live` — the node as its owner currently has it — so
                    // it is the only place a rule like `Sum 1` can be turned into a value. Applying
                    // them on `existing` (the durable row this handler read) would reintroduce the
                    // very staleness the fold exists to remove: that read is a snapshot, `live` is
                    // the merge target.
                    //
                    // Order matters and is not arbitrary: the full-instance merge runs FIRST and
                    // takes `Content` wholesale, then the folds overwrite exactly the members they
                    // name. A fold therefore always beats the incoming content for its own member,
                    // which is what makes `Content = record` plus `Sum(accessCount, 1)` mean "take
                    // my content, except the counter, which you compute".
                    .Update(live =>
                    {
                        // 🚨 The version precondition's second reading (ApplyUnderVersionPrecondition
                        // holds the first): `live` is the node as this hub holds it NOW, which the
                        // durable row can trail. Past the offered version and changed by the
                        // snapshot ⇒ stale ⇒ return `live` untouched, which the write path
                        // completes as a no-op with nothing posted, and the settle arm below
                        // answers the refusal.
                        if (inboundRequest.SnapshotVersion is { } offered && IsStaleAgainst(live, offered))
                        {
                            Volatile.Write(ref staleAgainstVersion, live.Version);
                            return live;
                        }
                        Volatile.Write(ref staleAgainstVersion, 0);
                        var merged = UpdateAccordingToSourceNode(live, node, hub.JsonSerializerOptions);
                        var refusedIcon = string.Equals(merged.Icon, live.Icon, StringComparison.Ordinal)
                            ? null
                            : IconSafety.Refusal(merged.Icon);
                        Volatile.Write(ref iconRefusal, refusedIcon);
                        if (refusedIcon is not null)
                            return live;
                        return RepairStaleSelfDefaultMainNode(
                            FoldOntoLive(merged, live) with
                            {
                                Version = Math.Max(live.Version, existing.Version),
                                // Identity fields the merge is meant to PRESERVE — recovered from the
                                // durable row when the live snapshot has none, so a repaired node keeps
                                // its own lineage instead of being reborn with a default creation stamp.
                                CreatedDate = live.CreatedDate == default ? existing.CreatedDate : live.CreatedDate,
                                CreatedBy = live.CreatedBy ?? existing.CreatedBy,
                            },
                            upsertMeshConfig);
                    });

                // 🚨 THREE terminal states, not two (MeshWeaver#2454 / #3674). This was the LAST
                // two-arm subscription on the upsert's reply path — the read leg and
                // DispatchInnerCreate above each grew a third arm; this one did not, and it is
                // the leg an EXISTING node takes. An empty completion here is not hypothetical:
                // `Update` on a cross-hub path is `IMeshNodeStreamCache.Update`, whose per-path
                // queue forwards the write's own terminal to the caller's result subject, and its
                // COMPLETE arm calls `req.Result.OnCompleted()` for "a write that completed
                // without ever emitting" — MeshNodeStreamCache says so in that arm's own comment.
                // Upstream, `UpdateRemote`'s late-NACK re-enqueue completes the caller through
                // `ChainTerminal`, whose onCompleted arm can claim the terminal with no emission
                // behind it. Both reach a two-arm Subscribe as SILENCE, and the handler has
                // already returned Processed(), so the caller waits out its whole budget for a
                // verdict that is never coming — #3674's "neither applied nor refused".
                //
                // Composed through DetachedReplyOutcome so exactly one outcome arrives on every
                // path: totality is a property of the composition, not of remembering to write the
                // arm. The onError arm below is the subscriber's OWN contract (a throw out of
                // PostOk/PostFail), never the write's — the write's fault arrives as `Faulted` on
                // the outcome.
                DetachedReplyOutcome.Of(write)
                    .Subscribe(
                        outcome =>
                        {
                            // A switch EXPRESSION over the closed outcome: the compiler proves every
                            // termination is answered (a missing case is CS8509, an error in CI).
                            Action reply = outcome switch
                            {
                                DetachedReplyOutcome<MeshNode>.Emitted(var updated) => () => AnswerApplied(updated),
                                DetachedReplyOutcome<MeshNode>.Faulted(var ex) => () => AnswerFaulted(ex),
                                DetachedReplyOutcome<MeshNode>.CompletedEmpty => AnswerCompletedEmpty,
                            };
                            reply();

                            void AnswerApplied(MeshNode updated)
                            {
                                if (Volatile.Read(ref iconRefusal) is { } refusedIconDetail)
                                {
                                    logger.LogWarning("[CreateOrUpdate] REFUSED {Path}: {Refusal}",
                                        node.Path, refusedIconDetail);
                                    PostFail(
                                        IconSafety.LocalizedRefusal(node.Path, refusedIconDetail),
                                        NodeUpsertRejectionReason.ValidationFailed);
                                    return;
                                }
                                if (inboundRequest.SnapshotVersion is { } offered
                                    && Volatile.Read(ref staleAgainstVersion) is > 0 and var heldVersion)
                                {
                                    PostStaleSnapshot(heldVersion, offered);
                                    return;
                                }
                                PostOk(updated, isCreate: false, $"Updated node at '{node.Path}'",
                                    "activity.node.updated");
                            }

                            void AnswerFaulted(Exception ex)
                            {
                                var reason = NodeUpsertRejection.Classify(ex);
                                logger.LogWarning(ex,
                                    "[CreateOrUpdate] inner UpdateNode faulted for {Path} ({Reason})",
                                    node.Path, reason);
                                // 🚨 A RECYCLE IS NOT A VERDICT ABOUT THE WRITE (MeshWeaver#4484).
                                // The owner refusing an intake because it is restarting says nothing
                                // about the node, the payload or the caller — and flattening it to
                                // Unknown told a caller who had done everything right that something
                                // unnameable had gone wrong. It matters most for the one route that
                                // CAUSES the recycle: retyping a stranded node is the sanctioned
                                // repair (#2993), the retype makes the rebind watcher recycle the
                                // owner, and a second repair moments later races the first. The
                                // caller is told which condition it hit and that the address comes
                                // back, so "retry" is a decision rather than a guess.
                                PostFail(
                                    reason == NodeUpsertRejectionReason.AddressRecycling
                                        ? LocalizableText.Keyed(
                                            $"The owner of '{node.Path}' is recycling, so the write "
                                            + "was refused on arrival and NOTHING was written — the "
                                            + "address reactivates, so this is worth retrying. "
                                            + $"Underlying report: {ex.Message}",
                                            "activity.node.upsert.addressRecycling",
                                            ("path", node.Path), ("error", ex.Message))
                                        : LocalizableText.Keyed($"Inner UpdateNode faulted: {ex.Message}",
                                            "activity.node.upsert.innerUpdateFaulted", ("error", ex.Message)),
                                    reason, NodeUpsertRejection.ClassifyFailureKind(ex));
                            }

                            void AnswerCompletedEmpty()
                            {
                                hub.NoteRequestStage(request.Id, "UPSERT_UPDATE_COMPLETED_EMPTY");
                                logger.LogWarning(
                                    "[CreateOrUpdate] the update write for {Path} COMPLETED without a "
                                    + "result and without a fault. Answering the caller with a refusal "
                                    + "rather than leaving it to wait out its budget (MeshWeaver#3674).",
                                    node.Path);
                                PostFail(
                                    LocalizableText.Keyed(
                                        $"The update of '{node.Path}' completed without producing a result "
                                        + "or a fault, so the write is NOT confirmed. The outcome is "
                                        + "unknown: the owner may have committed it without acknowledging. "
                                        + "Check the node's state before retrying.",
                                        "activity.node.upsert.updateCompletedEmpty", ("path", node.Path)),
                                    NodeUpsertRejectionReason.Unknown);
                            }
                        },
                        ex => logger.LogWarning(ex,
                            "[CreateOrUpdate] the update reply for {Path} threw while being posted",
                            node.Path));
            }
        }

        // `logKey` is the catalog key whose ENGLISH is `logLine`; the transcript resolves it in the
        // viewer's language at render time while `logLine` stays the fallback (#3236).
        void PostOk(MeshNode result, bool isCreate, string logLine, string logKey)
        {
            hub.NoteRequestStage(request.Id, isCreate ? "UPSERT_REPLY ok created" : "UPSERT_REPLY ok updated");
            var okLog = baseActivity.Append(
                new LogMessage(logLine, Microsoft.Extensions.Logging.LogLevel.Information)
                    .WithKey(logKey, ("path", node.Path))) with
            {
                End = DateTime.UtcNow,
                Status = ActivityStatus.Succeeded,
            };
            hub.Post(
                isCreate
                    ? CreateOrUpdateNodeResponse.Created(result, okLog)
                    : CreateOrUpdateNodeResponse.Updated(result, okLog),
                o => o.ResponseFor(request));
        }

        // The failure twin of PostOk, and keyed for the same reason (#3917): the transcript is a
        // RENDERED surface read by whoever is looking at it, so a refusal must resolve in THEIR
        // language while `refusal.English` stays the fallback.
        //
        // 🚨 `CreateOrUpdateNodeResponse.Error` stays ENGLISH deliberately. It is a wire field: every
        // consumer in src/ is a service (ModuleDiscoveryService, PackageInstaller, GitHubSyncService,
        // GitHubWebhookProcessor, IssueService, StaticRepoImporter, NodeCopyHelper), none of them a
        // viewer surface, and StaticRepoImporter folds it into an exception message. Localizing it
        // would translate a value code reads and logs — the same reason wire identifiers are never
        // translated — while giving no viewer a German sentence. The LOCALIZED surface is the
        // ActivityLog on the same response, which is what a viewer actually reads.
        void PostFail(LocalizableText refusal, NodeUpsertRejectionReason reason, string? failureKind = null)
        {
            hub.NoteRequestStage(request.Id, $"UPSERT_REPLY fail reason={reason}");
            var failLog = baseActivity.Append(
                refusal.ToLogMessage(Microsoft.Extensions.Logging.LogLevel.Error)) with
            {
                End = DateTime.UtcNow,
                Status = ActivityStatus.Failed,
            };
            hub.Post(
                CreateOrUpdateNodeResponse.Fail(refusal.English, reason, failLog) with
                {
                    FailureKind = failureKind
                },
                o => o.ResponseFor(request));
        }

        static NodeUpsertRejectionReason MapCreateRejection(NodeCreationRejectionReason? r) => r switch
        {
            NodeCreationRejectionReason.InvalidPath => NodeUpsertRejectionReason.InvalidPath,
            NodeCreationRejectionReason.InvalidNodeType => NodeUpsertRejectionReason.InvalidNodeType,
            NodeCreationRejectionReason.ValidationFailed => NodeUpsertRejectionReason.ValidationFailed,
            _ => NodeUpsertRejectionReason.Unknown,
        };
    }

    /// <summary>
    /// Point a satellite's <c>MainNode</c> at its OWNING main node — the namespace with the
    /// satellite tail cut off (<c>{owner}/_Access</c> → <c>{owner}</c>) — when it still carries the
    /// record's self-default (<c>MainNode == Path</c>, i.e. never explicitly set).
    ///
    /// <para>Shared by BOTH write paths so they agree. <c>CreateNode</c> has always done this;
    /// <c>UpsertNode</c> did not, which left a satellite upserted without an explicit MainNode
    /// pointing at ITSELF — the exact shape every MainNode consumer misreads (SatelliteAccessRule
    /// delegates permissions to it, <c>rebuild_user_effective_permissions</c> projects a grant at
    /// <c>COALESCE(main_node, namespace)</c>, satellite scope filters match it as the attachment
    /// point). The <c>AccessAssignment</c> scope guard runs on BOTH paths, so both must normalise
    /// before it or the guard rejects the framework's own default shape.</para>
    ///
    /// <para>Idempotent: once MainNode differs from Path the node is returned unchanged, so calling
    /// it twice on one write is safe.</para>
    ///
    /// <para>🚨 <b>A satellite is recognised by its ID as well as by its type</b> (#2383). Gating
    /// this on <c>IsSatelliteNodeType</c> alone covered only the types whose definition node carries
    /// <see cref="MeshNode.IsSatelliteType"/> — the ones that also live in their own satellite TABLE.
    /// The <c>_</c>-prefixed SIBLINGS that share <c>mesh_nodes</c> (<c>_Policy</c>, <c>_Provider</c>,
    /// <c>_GitSync</c>, <c>_DefaultInstallLedger</c>) were therefore normalised by NOTHING, and every
    /// writer had to remember the field by hand — which most of them did not, leaving self-referential
    /// satellites in <c>mesh_nodes</c>. Flagging those types instead was not an option: the flag also
    /// RELOCATES a node (<c>CreateLayoutArea</c> files a flagged type under <c>{ns}/_{Type}/{id}</c>)
    /// and routes it to a satellite table, which would hide <c>{ns}/_Policy</c> from the permission
    /// evaluator's <c>id = '_Policy'</c> lookup. Parentage and storage are different questions; this
    /// asks only the first, via <see cref="SatelliteTableMapping.IsSiblingSatellite"/>.</para>
    ///
    /// <para>The owner still comes from <see cref="SatelliteTableMapping.OwnerOfSatellitePath"/> over
    /// the NAMESPACE, which is what keeps a satellite CONTAINER collapsing correctly
    /// (<c>{owner}/_Access</c> → <c>{owner}</c>) while leaving a partition that merely happens to
    /// start with an underscore intact (<c>_Setting/_Policy</c> → <c>_Setting</c>, NOT <c>""</c> —
    /// the empty prefix is a ROOT-scope grant under <c>COALESCE(main_node, namespace)</c>).</para>
    ///
    /// <para>The trigger stays <c>MainNode == Path</c>, so this can only ever rewrite the record's
    /// never-explicitly-set default — a MainNode a caller set deliberately is untouched, and a genuine
    /// main node has no satellite-shaped id to match.</para>
    /// </summary>
    private static MeshNode NormalizeSatelliteMainNode(MeshNode node, MeshConfiguration meshConfig) =>
        !string.IsNullOrEmpty(node.NodeType)
        && !string.IsNullOrEmpty(node.Namespace)
        && node.MainNode == node.Path
        && (meshConfig.IsSatelliteNodeType(node.NodeType)
            || SatelliteTableMapping.IsSiblingSatellite(node))
            ? node with { MainNode = SatelliteTableMapping.OwnerOfSatellitePath(node.Namespace) }
            : node;

    /// <summary>
    /// <b>1b′.</b> Repair a STALE SELF-DEFAULT <see cref="MeshNode.MainNode"/> on a MAIN
    /// (non-satellite) node. <b>The one copy of the rule</b> — it used to be pasted into the singular
    /// and the batch create paths, and a third copy was needed for the update path, which is exactly
    /// how two guards drift apart.
    ///
    /// <para><see cref="MeshNode.MainNode"/> is a STORED property: unlike the computed
    /// <see cref="MeshNode.Path"/>/<c>Segments</c> it does NOT follow a <c>with { Namespace = … }</c>
    /// rebase, and its default is evaluated ONCE at construction. A node built in one namespace and
    /// moved to another therefore keeps a MainNode naming the namespace it was BORN in — and because
    /// the field is non-nullable, that stale value is indistinguishable on the wire from a deliberate
    /// satellite pointer (<see cref="MeshNode.HasExplicitMainNode"/> reads <c>true</c>), so every
    /// upsert faithfully persists it. The node then drops out of <c>is:main</c> — SQL
    /// <c>n.main_node = n.path</c> — while <c>get</c> still returns it, <c>Active</c> and fully
    /// formed. Nothing errors, nothing logs, no status flips (#2939).</para>
    ///
    /// <para>🚨 <b>Restoring <c>MainNode == Path</c> is NECESSARY BUT NOT SUFFICIENT for a decentral
    /// node to become searchable.</b> A second, independent defect produces the same symptom —
    /// <c>MeshQueryRequest.FromQueries</c> builds a union but fills the legacy single <c>Query</c>
    /// field with <c>list[0]</c>, and <c>StaticNodeQueryProvider</c> reads <c>Query</c> while
    /// <c>StorageAdapterMeshQueryProvider</c> iterates <c>EffectiveQueries</c>, so a static node
    /// matched only by query #2 is silently absent (#2942). The skill query set leads with the
    /// platform catalog and follows with the package partition, i.e. exactly query #2. Both halves
    /// are required; neither alone restores visibility.</para>
    ///
    /// <para><b>Two shapes, and the second needs BOTH of its halves.</b></para>
    /// <list type="number">
    /// <item><description><b>The bare-Id default.</b> A node first built BARE
    /// (<c>new MeshNode("Datenextraktion")</c> → MainNode defaults to the bare Id) and only LATER
    /// given a namespace. Persisted, the bare value flows Node.MainNode → NavigationContext.PrimaryPath
    /// → NavigationService.CurrentNamespace → the chat composer's StartThread namespace → a thread
    /// created under the NON-EXISTENT "Datenextraktion" partition → Postgres 42P01
    /// (<c>relation "datenextraktion.mesh_nodes" does not exist</c>).</description></item>
    /// <item><description><b>The namespaced default frozen in ANOTHER PARTITION</b> —
    /// <c>Skill/deployment</c> on <c>Hosting/Skill/deployment</c>, seven live nodes on
    /// memex.meshweaver.cloud (a reachability sweep of all 53 packages found the unreachable set to
    /// be EXACTLY the set where <c>main_node != path</c>, with no false positives). Matching requires that MainNode's LAST SEGMENT is this node's own Id
    /// (which is what makes it a self-default rather than a pointer at some other node) AND that it
    /// names a different PARTITION (first segment). Either half alone over-reaches: a non-satellite
    /// node may legitimately point MainNode at a parent inside its own partition
    /// (<c>GitHubSyncConfig</c>'s <c>MainNode = spacePath</c>; a <c>~/Threads</c> app tile's
    /// <c>{owner}/Threads</c> target, whose last segment IS the tile's id), and it may legitimately
    /// point at another partition under a different id (an app tile targeting
    /// <c>Store/Foo</c> with id <c>Store-Foo</c>). Both are left untouched.</description></item>
    /// </list>
    ///
    /// <para>Satellites are handled by <see cref="NormalizeSatelliteMainNode"/> (1b) and excluded
    /// here. A null <paramref name="meshConfig"/> means the satellite question cannot be answered, so
    /// nothing is repaired — the same fail-safe the call sites already applied.</para>
    /// </summary>
    private static MeshNode RepairStaleSelfDefaultMainNode(MeshNode node, MeshConfiguration? meshConfig) =>
        meshConfig is not null
        && !string.IsNullOrEmpty(node.NodeType)
        && !string.IsNullOrEmpty(node.Namespace)
        && !meshConfig.IsSatelliteNodeType(node.NodeType)
        && IsStaleSelfDefaultMainNode(node)
            ? node with { MainNode = node.Path }
            : node;

    /// <summary>
    /// The shape test behind <see cref="RepairStaleSelfDefaultMainNode"/>, split out so it can be
    /// read (and asserted on) without a <see cref="MeshConfiguration"/>.
    ///
    /// <para>Allocation-free, and deliberately so — this runs on every create and every upsert in
    /// the mesh. <see cref="MeshNode.Path"/> is a computed interpolation, so materialising it here
    /// would allocate a string per call on the hot path; the "is MainNode this node's own path"
    /// question is asked through <see cref="MeshNode.HasExplicitMainNode"/> (which compares it
    /// segment-wise against <c>Namespace</c>/<c>Id</c>), and the partition comparison runs on
    /// <c>Namespace</c> directly, whose first segment IS the node's partition.</para>
    ///
    /// <para>🚨 <b>Public because the FORWARD fix and the BACKWARD repair must share one
    /// predicate</b> (#2970). This method is what the write paths above apply to every node they
    /// create or upsert, so new corruption cannot be minted; <c>StaleMainNodeRepair</c> applies the
    /// SAME method to rows already persisted. Two predicates would drift, and the drift would be
    /// invisible in exactly the way this defect already is — a repair that skipped a shape the
    /// guard refuses would leave rows corrupt with nothing reporting it. Widening a shape here
    /// therefore widens both halves at once, which is the point.</para>
    /// </summary>
    /// <param name="node">The node whose <see cref="MeshNode.MainNode"/> is under test.</param>
    /// <returns>
    /// <c>true</c> when <see cref="MeshNode.MainNode"/> is this node's own self-default frozen at a
    /// path the node no longer occupies — the shape that drops it out of <c>is:main</c>
    /// (SQL <c>n.main_node = n.path</c>). <c>false</c> for a healthy node AND for a deliberate
    /// cross-node pointer, both of which must be left untouched.
    /// </returns>
    public static bool IsStaleSelfDefaultMainNode(this MeshNode node)
    {
        var mainNode = node.MainNode;
        var id = node.Id;
        // HasExplicitMainNode false ⇒ MainNode already IS this node's own path: nothing stale.
        if (string.IsNullOrEmpty(mainNode) || string.IsNullOrEmpty(id) || !node.HasExplicitMainNode)
            return false;
        // (a) the bare-Id default — no namespace at construction time.
        if (string.Equals(mainNode, id, StringComparison.Ordinal))
            return true;
        var ns = node.Namespace;
        if (string.IsNullOrEmpty(ns))
            return false;
        // (b) a namespaced default: MainNode's last segment is this node's own Id …
        if (mainNode.Length <= id.Length
            || mainNode[mainNode.Length - id.Length - 1] != '/'
            || !mainNode.AsSpan(mainNode.Length - id.Length).SequenceEqual(id.AsSpan()))
            return false;
        // 🚨 A global skill MIRROR is a DELIBERATE pointer: the Store's PreInstall writes
        // Skill/{id} with MainNode = {plugin}/Skill/{id} as its ownership marker (IsOwnMirror), and
        // that shape — same Id, different partition — is exactly this predicate's "frozen in another
        // partition" test, so every mirror was "repaired" back onto its own path on create and could
        // never again be refreshed or retracted. The global registry is the one single-segment
        // "Skill" namespace; the other half of the historical Hosting/Skill ⇄ Skill cycle (the
        // SOURCE pointing at the mirror) still matches below and is still repaired.
        // Only the mirror marker shape — {plugin}/Skill/{id} — is exempt; any other cross-partition
        // pointer in the registry stays repairable.
        if (node.NodeType == "Skill" && string.Equals(ns, "Skill", StringComparison.Ordinal)
            && mainNode.Length > id.Length + "/Skill/".Length
            && mainNode.AsSpan(0, mainNode.Length - id.Length).EndsWith("/Skill/".AsSpan(), StringComparison.Ordinal))
            return false;
        // … and it was frozen in a DIFFERENT partition. The partition is the first segment of the
        // NAMESPACE, which is the first segment of Path without building Path.
        return !FirstSegment(mainNode).SequenceEqual(FirstSegment(ns));
    }

    private static ReadOnlySpan<char> FirstSegment(string path)
    {
        var slash = path.IndexOf('/');
        return slash < 0 ? path.AsSpan() : path.AsSpan(0, slash);
    }

    /// <summary>
    /// True when applying <paramref name="sourceNode"/> onto <paramref name="existing"/> via
    /// <see cref="UpdateAccordingToSourceNode"/> would change nothing but the churn stamps
    /// (LastModified/Version) — the write can then be skipped entirely. MUST mirror that merge
    /// field-for-field (same null-keeps-state convention, except <see cref="MeshNode.MainNode"/>,
    /// whose "was it set?" test is <see cref="MeshNode.HasExplicitMainNode"/> because it is
    /// non-nullable);
    /// a field added there without a compare here would silently stop landing on
    /// unchanged-otherwise nodes — which is precisely what #2631 was. Content compares
    /// structurally through the hub's serializer (bridging typed content against the persisted
    /// <see cref="JsonElement"/> representation); any doubt — a serialization failure, a mixed
    /// shape — reports "changed", which merely takes today's write path. Conservative by
    /// construction: it can only ever under-skip, never over-skip.
    /// </summary>
    private static bool IsNoOpUpsert(
        MeshNode existing, MeshNode sourceNode, JsonSerializerOptions options,
        MeshConfiguration? meshConfig, IReadOnlyCollection<ContentFold>? folds = null)
    {
        // 🚨 A FOLD IS NEVER A NO-OP (#4928). This comparison answers "does the incoming node differ
        // from the stored row" — and a fold's whole point is that the incoming node does NOT carry
        // the value it wants written. `Sum 1` on a node whose seed content already equals the stored
        // content compares EQUAL, so without this the upsert is acknowledged as a skip, the update
        // lambda never runs, and the counter silently does not move. The caller is told success.
        //
        // It cannot be decided more cleverly here: whether a fold changes anything depends on the
        // LIVE node, which this comparison does not have (it holds the durable row this handler
        // read). The owner-side lambda is where that is knowable, so the honest answer is to stop
        // claiming no-op and let the write path decide — the same shape as the stale-MainNode
        // repair below, which also takes the write path to let the merge settle it.
        if (folds is { Count: > 0 })
            return false;

        // 🚨 The STORED row may itself need the 1b' repair, and then this write is not a no-op even
        // when every field matches. A stale self-default MainNode cannot be moved by the incoming
        // node — a full instance can express "point elsewhere" but never "point back at myself"
        // (see MeshNode.HasExplicitMainNode's residual limitation), so a re-import of a corrupted
        // node compares equal, skips, and the row stays invisible to `is:main` forever. Taking the
        // write path lets the merge below heal it; once healed this reads false again and the skip
        // resumes, so the cost is exactly one write per corrupted node.
        if (!ReferenceEquals(RepairStaleSelfDefaultMainNode(existing, meshConfig), existing))
            return false;
        // Mirror the merge's operational-ownership rule (PreserveMeshOwnedOperational) BEFORE
        // comparing, or the skip could never fire for a NodeType node: the incoming copy's stale
        // bookkeeping would read as a content difference on every re-import, take the write path,
        // and bump Version + LastModified for nothing. That churn is what marks the node
        // "server-modified" and makes the two-way sync start preserving a server copy nobody
        // edited — issue #748's stated harm, at its cheapest seam.
        sourceNode = PreserveMeshOwnedOperational(existing, sourceNode, options);
        if ((sourceNode.Name ?? existing.Name) != existing.Name
            || (sourceNode.NodeType ?? existing.NodeType) != existing.NodeType
            || (sourceNode.Icon ?? existing.Icon) != existing.Icon
            || (sourceNode.Category ?? existing.Category) != existing.Category
            || (sourceNode.Description ?? existing.Description) != existing.Description
            || (sourceNode.Order ?? existing.Order) != existing.Order
            || (sourceNode.State == default ? existing.State : sourceNode.State) != existing.State
            || (sourceNode.PreRenderedHtml ?? existing.PreRenderedHtml) != existing.PreRenderedHtml
            // 🚨 MainNode's "was it set?" test is MeshNode.HasExplicitMainNode, NOT a null check
            // — the field is non-nullable and defaults to the node's own path, so read that
            // property's remarks before touching this line. Missing entirely until #2631: an
            // upsert whose only change was MainNode was reported as a successful no-op and moved
            // nothing (MeshWeaver.Plugins #839's RefreshAppTiles sweep: "1390 of 1443 record(s)
            // refreshed" with not one mainNode changed).
            || (sourceNode.HasExplicitMainNode ? sourceNode.MainNode : existing.MainNode)
                != existing.MainNode)
            return false;
        var excludeApplied = sourceNode.ExcludeFromContext ?? existing.ExcludeFromContext;
        if (!ReferenceEquals(excludeApplied, existing.ExcludeFromContext)
            && (excludeApplied is null || existing.ExcludeFromContext is null
                || !excludeApplied.SequenceEqual(existing.ExcludeFromContext)))
            return false;
        var contentApplied = sourceNode.Content ?? existing.Content;
        if (ReferenceEquals(contentApplied, existing.Content))
            return true;
        if (existing.Content is null)
            return false;
        try
        {
            return JsonElement.DeepEquals(
                JsonSerializer.SerializeToElement(contentApplied, options),
                JsonSerializer.SerializeToElement(existing.Content, options));
        }
        catch (Exception)
        {
            return false; // unserializable content → the write path decides, exactly as before
        }
    }

    /// <summary>
    /// Merge function for <see cref="CreateOrUpdateNodeRequest"/>'s full-instance
    /// upsert. Copies every writable field from <paramref name="sourceNode"/>
    /// onto <paramref name="state"/>; preserves <paramref name="state"/>'s
    /// identity (Id, Path, CreatedDate, CreatedBy, Version) and stamps a
    /// fresh LastModified. <see cref="MeshNode.MainNode"/> is writable too, but
    /// only when the source names one other than its own path — see
    /// <see cref="MeshNode.HasExplicitMainNode"/>. Falls back to <paramref name="sourceNode"/> when
    /// <paramref name="state"/> is null (defensive — the create path
    /// dispatches CreateNodeRequest before reaching this lambda, so state
    /// should always be non-null here).
    /// </summary>
    private static MeshNode UpdateAccordingToSourceNode(
        MeshNode state, MeshNode sourceNode, JsonSerializerOptions options)
    {
        // A create is an import too: with no live state there is no operational value to prefer,
        // so the source's embedded compile verdict is dropped rather than written as the type's
        // initial live state (NodeTypeOperationalContent.PreserveLiveOperational, live: null).
        if (state is null) return NodeTypeOperationalContent.WithoutOperational(sourceNode, options);
        sourceNode = PreserveMeshOwnedOperational(state, sourceNode, options);
        return state with
        {
            Name = sourceNode.Name ?? state.Name,
            NodeType = sourceNode.NodeType ?? state.NodeType,
            Icon = sourceNode.Icon ?? state.Icon,
            Category = sourceNode.Category ?? state.Category,
            // Description / Order / ExcludeFromContext were MISSING here: an upsert of an
            // EXISTING node silently dropped them — a GitSync re-import could never land a
            // frontmatter change to these fields (the chrome-less brochures kept their headers
            // while freshly-created nodes worked). Same null-keeps-state convention as the
            // rest: clearing a field is an explicit stream.Update, not an absent source value.
            Description = sourceNode.Description ?? state.Description,
            Order = sourceNode.Order ?? state.Order,
            ExcludeFromContext = sourceNode.ExcludeFromContext ?? state.ExcludeFromContext,
            Content = sourceNode.Content ?? state.Content,
            State = sourceNode.State == default ? state.State : sourceNode.State,
            PreRenderedHtml = sourceNode.PreRenderedHtml ?? state.PreRenderedHtml,
            // 🚨 NOT the null-keeps-state idiom: MainNode is non-nullable and defaults to the
            // node's OWN path, so an untouched source is indistinguishable from one deliberately
            // set to self, and copying it blindly would demote every satellite an upsert touches
            // to a main node. MeshNode.HasExplicitMainNode carries the rule and its one
            // limitation. (NormalizeSatelliteMainNode and the AccessAssignment scope guard both
            // run on the incoming node BEFORE this merge, so what arrives here is already
            // normalised and validated — until #2631 that validated value was then thrown away.)
            MainNode = sourceNode.HasExplicitMainNode ? sourceNode.MainNode : state.MainNode,
            LastModified = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// 🚨 The MESH-OWNED compile bookkeeping on a NodeType node
    /// (<see cref="NodeTypeOperationalContent.MemberNames"/>) is never taken from an UPSERT's
    /// incoming copy — it comes from <paramref name="state"/>, the node as its owner currently
    /// holds it. Issue #748.
    ///
    /// <para><b>Why this belongs HERE and nowhere else.</b> Every upsert writer holds a copy of the
    /// node that is stale by construction: a repo file embeds whatever verdict it carried when it was
    /// exported, an installer ships the package author's, and a sync's <c>existing</c> snapshot comes
    /// from the eventually-consistent query index — which lags the compile pipeline, because the
    /// compile does not run under the importer's lock. Letting any of those land REGRESSES live
    /// compile state to a stale verdict: a healthy type reverts to the previous <c>Pending</c> with a
    /// dangling <c>latestReleasePath</c> (memex 2026-08-02, four SocialMedia types), or a
    /// weeks-old "Ok" claims an assembly that no longer exists and the type parks on a cold cache
    /// (the stale-green class). <c>StaticRepoImporter</c> used to patch this up client-side against
    /// exactly that lagged snapshot — which is the CQRS rule's forbidden shape ("never read a single
    /// node's content from the query") and could only ever be as fresh as the index.</para>
    ///
    /// <para>The owner's merge is the one place where the question has an authoritative answer, and
    /// answering it here covers EVERY upsert writer (GitSync import, plugin install, webhook,
    /// instance sync, MCP) instead of one. Cross-hub, the effect is stronger than "read fresher":
    /// the members end up equal to the value this handle already holds, so they DROP OUT of the RFC
    /// 7396 patch entirely and the owner keeps its own — a stale mirror cannot even express the
    /// regression. Deliberate writes are unaffected: every compile-state writer (the watchers,
    /// <c>RequestNodeTypeRelease</c>, the MCP compile tool) goes through
    /// <c>GetMeshNodeStream(path).Update</c>, never through an upsert.</para>
    ///
    /// <para>Absent-in-live means absent in the result: a compile verdict baked into a repo file can
    /// never seed a node that has none. Non-NodeType nodes and content carrying no operational
    /// member return the SAME instance — no reshaping, no cost.</para>
    /// </summary>
    private static MeshNode PreserveMeshOwnedOperational(
        MeshNode state, MeshNode sourceNode, JsonSerializerOptions options) =>
        NodeTypeOperationalContent.PreserveLiveOperational(
            // The upsert convention is null-keeps-state, so an incoming node that omits NodeType is
            // still an update OF a NodeType node. Probe on the EFFECTIVE type or the rule would be
            // silently skipped for exactly those writers that ship the sparsest node — but only
            // reshape when the LIVE node actually is a NodeType, so a non-NodeType upsert (the
            // overwhelming majority) returns the same instance, exactly as the doc above promises.
            sourceNode.NodeType is null && state.NodeType is not null
                ? sourceNode with { NodeType = state.NodeType }
                : sourceNode,
            state,
            options);

    /// <summary>
    /// Sync handler for MoveNodeRequest — validate the source as a DELETE, copy the subtree to the
    /// target, then reactively delete every source path. Composition is pure
    /// <see cref="IObservable{T}"/> end-to-end: <c>delete pre-flight</c> → <c>CopyNode</c> →
    /// <c>ListDescendantPaths</c> → <c>storage.DeleteMany</c>, with change notifications fired so
    /// the query catalog refreshes. No <c>await</c>. Mirror shape of
    /// <see cref="HandleCopyNodeRequest"/>.
    ///
    /// <para>🚨 A move REMOVES the source, so it is answerable to everything a delete of the source
    /// is answerable to. The delete leg below goes straight to storage — it has to, because the
    /// copy has already re-created the subtree and a cascade of <see cref="DeleteNodeRequest"/>s
    /// would re-decide, half-way through, a question the move must decide before it writes
    /// anything. Before this pre-flight existed, that leg was the ONLY removal of the source and it
    /// ran no <see cref="INodeValidator"/> at all: moving <c>Admin/Tiers/pro</c> elsewhere dropped
    /// an in-use plan tier from the ladder past <c>TierInUseDeletionGuard</c>, and every other delete
    /// guard (the last-admin invariant, the partition-root guard, a node-level Delete denial) was
    /// bypassable the same way. Now the source subtree — root included — is put through the SAME
    /// pre-flight a recursive delete runs (<see cref="PreValidateDescendantsObs"/>: one
    /// <see cref="ValidateDeleteRequest"/> per path, answered by that node's own hub under the
    /// caller's identity, so the <c>[RequiresPermission(Delete)]</c> gate runs on the NODE and the
    /// node's delete-validator chain runs with the move's source as the cascade root), plus the
    /// read-only-provider probe a delete runs on its root. Any refusal refuses the move before the
    /// copy creates anything.</para>
    ///
    /// <para>The TARGET half needs nothing here: the copy leg creates every node through
    /// <see cref="CreateNodeRequest"/>, which runs the create permission and the create-validator
    /// chain per node.</para>
    ///
    /// <para><b>The planning window is closed by the delete's own subtree write scope.</b> The
    /// pre-flight validates the subtree as storage lists it when the move starts; the delete leg
    /// re-enumerates after the copy. A node created under the source in between would be carried by
    /// the copy (it is <c>RequireComplete</c>) and removed by the delete leg without having been
    /// asked. So the move holds <see cref="RecentlyDeletedRegistry.BeginSubtreeDeletion"/> on the
    /// source from BEFORE the pre-flight enumerates to the end of the delete leg — exactly the scope
    /// <c>HandleDeleteNodeRequest</c> holds from planning to commit — and the storage write guard
    /// refuses every in-process write at or under the source meanwhile. The scope is released
    /// BEFORE the response is posted, so a caller acting on the answer never meets it.</para>
    /// </summary>
    private static IMessageDelivery HandleMoveNodeRequest(
        IMessageHub hub,
        IMessageDelivery<MoveNodeRequest> request)
    {
        var logger = hub.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("MeshWeaver.Mesh.Services.IMeshCatalog");
        var moveRequest = request.Message;
        var storage = hub.ServiceProvider.GetRequiredService<IStorageAdapter>();
        var changeFeed = hub.ServiceProvider.GetService<IMeshChangeFeed>();
        // Resolved at handler entry, like the delete's (#5064): the delete leg runs several stages
        // deep, and it RETIRES the source's per-node hubs, so nothing it needs is resolved there.
        var meshHub = ResolveMeshHub(hub);
        var streamCache = meshHub.ServiceProvider.GetService<IMeshNodeStreamCache>();
        // Set when the delete leg removed the path this very hub is hosted at. See the success
        // continuation for why that hub is retired only after its reply.
        var executingHubRemoved = 0;
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var sourcePath = moveRequest.SourcePath;
        var targetPath = moveRequest.TargetPath;

        // 🚨 WHERE THE TARGET LIES, decided before anything is read or written (#6951). The mesh keys
        // paths case-insensitively (the registry, the in-memory store, the file system), so a target
        // that equals the source ignoring case is the SAME key there: copy-then-delete created nothing
        // (the copy "resumed" onto the source itself) and the delete leg then removed the only copy —
        // a move onto itself, or a case-only rename, reported success and destroyed the subtree. A
        // target inside the source's subtree was refused only by accident, by the subtree-deletion
        // scope refusing the copy's own writes. Both are now refused by name; a case-only rename is
        // a legitimate rename and relocates through a staging sibling (RenameCaseOnly below).
        var relation = MovePaths.Classify(sourcePath, targetPath);
        if (relation == MovePathRelation.Same)
            return RefuseMove(LocalizableText.Keyed(
                $"Cannot move '{sourcePath}' onto itself: the target is the source. Nothing was moved.",
                MoveOntoItselfKey, ("path", sourcePath)));
        if (relation == MovePathRelation.IntoOwnSubtree)
            return RefuseMove(LocalizableText.Keyed(
                $"Cannot move '{sourcePath}' to '{targetPath}': the target lies inside the subtree being "
                + "moved, so the copy would write into what the move then deletes. Nothing was moved.",
                MoveIntoOwnSubtreeKey, ("source", sourcePath), ("target", targetPath)));
        var stagingPath = relation == MovePathRelation.CaseOnlyRename
            ? MovePaths.CaseRenameStaging(targetPath)
            : null;
        // Which leg of a case-only rename is running (1 source → staging, 2 staging → target,
        // 3 staging → source to restore): what a stalled verdict must say about where the data is.
        var renameLeg = 0;

        IMessageDelivery RefuseMove(LocalizableText error)
        {
            logger.LogWarning("[MoveNode] {Source} -> {Target} refused: {Error}", sourcePath, targetPath, error.English);
            hub.Post(MoveNodeResponse.Fail(error.English, NodeMoveRejectionReason.ValidationFailed)
                    with { Log = MoveTranscript(error, sourcePath, null) },
                o => o.ResponseFor(request));
            return request.Processed();
        }

        // 🚨 PreserveAuthorship — the copy leg of a MOVE re-creates the SAME node at a new path, so
        // its creation and modification stamps travel with it verbatim (issue #3263). This is why
        // the request is posted here rather than through IMeshService.CopyNode: that surface says
        // nothing about authorship, and a move is the one caller for which it is not free to invent
        // it. Same seam MeshService uses — the issuing hub posts to the node-operation target and
        // stamps the caller's AccessContext, so the per-node creates inside the copy authorise as
        // the mover, exactly as before.
        //
        // 🚨 RequireComplete — the copy leg must carry EVERY node storage holds under the source,
        // and refuse before creating anything when it cannot (issue #3272). The same argument as
        // above applies to posting the request directly: IMeshService.CopyNode cannot say it, and a
        // MOVE is the one caller for which "carried less than everything" means the delete leg
        // below destroys the remainder.
        static CopyNodeRequest CopyRequestFor(string from, string to) => new(from, to)
        {
            IncludeDescendants = true,
            IncludeSatellites = true,
            PreserveAuthorship = true,
            RequireComplete = true,
        };
        var callerContext = request.AccessContext
            ?? accessService?.Context ?? accessService?.CircuitContext;

        // 🚨 ONE MOVE-WIDE DEADLINE (#6107), and the pre-flight's ladder nested ONE RUNG INSIDE it.
        // The move is rung 1 — "the whole mesh operation, as its CALLER bounds it" — so it reaches a
        // verdict by `moveDeadline`, whatever its stages are doing, and the caller's 60 s request
        // timeout is never the first terminal. The pre-flight stage, its legs and the absence probe
        // are the same three rungs HandleDeleteNodeRequest derives (stage > leg > absence probe),
        // each strictly inside the move's own bound so the pre-flight's attribution — WHICH
        // descendant went silent — can still fire first. Never new constants.
        var opts = hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions();
        var moveBudget = opts.Timeout;
        var moveDeadline = DateTimeOffset.UtcNow + moveBudget;
        var moveProgress = new LifecycleStageProgress("MoveNode", $"{sourcePath} -> {targetPath}", moveBudget, MoveStagePreflight,
            hub.ServiceProvider.TimeoutTerminalReporter());
        // The stage the CURRENT relocation leg reached — what a failed leg of a case-only rename
        // reads to decide what it may undo (#6951). Reset at the start of every leg.
        var moveStage = MoveStagePreflight;
        void EnterMoveStage(string stage)
        {
            moveStage = stage;
            moveProgress.Enter(stage);
            hub.NoteRequestStage(request.Id, $"MOVE_STAGE {stage}");
        }
        var budget = opts.NestedTimeout;
        var legBudget = opts.Nest(budget);
        var absenceProbeBudget = opts.Nest(legBudget);
        // Off the router, exactly as the delete issues its fan-out (#2477).
        var issuingHub = hub.NodeOperationIssuingHub();

        // 🚨 The source must be DELETABLE — see the remarks. Emits once when it is; errors with a
        // MoveRefusedException naming the path and the reason when it is not.
        IObservable<System.Reactive.Unit> SourceMayBeDeleted(string from) => Observable.Defer(() => storage.FindDeleteBlockingProvider(from))
            .Take(1)
            .DefaultIfEmpty(null)
            .Timeout(budget, Observable.Defer(() => Observable.Throw<string?>(new TimeoutException(
                $"[MoveNode] the storage-provider probe for '{from}' did not answer within "
                + $"{budget.TotalSeconds:0}s"))))
            .SelectMany(blockingProvider => blockingProvider is not null
                ? Observable.Throw<System.Reactive.Unit>(new MoveRefusedException(
                    $"Cannot move '{from}': it is served by the read-only storage provider "
                    + $"'{blockingProvider}', so it cannot be removed from where it is. Nothing was moved.",
                    NodeMoveRejectionReason.ValidationFailed))
                : storage.ListDescendantPaths(from)
                    .Take(1)
                    .Timeout(budget, Observable.Defer(() => Observable.Throw<IReadOnlyCollection<string>>(new TimeoutException(
                        $"[MoveNode] storage did not enumerate the subtree of '{from}' within "
                        + $"{budget.TotalSeconds:0}s"))))
                    .SelectMany(descendants => PreValidateDescendantsObs(
                        issuingHub,
                        from,
                        descendants
                            .Where(p => !string.IsNullOrEmpty(p))
                            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
                        callerContext,
                        budget,
                        legBudget,
                        storage,
                        absenceProbeBudget,
                        logger,
                        includeRoot: true))
                    .SelectMany(failure => failure is { } f
                        ? Observable.Throw<System.Reactive.Unit>(new MoveRefusedException(
                            $"Cannot move '{from}': moving it deletes '{f.Path}' from where it is, "
                            + $"and that delete is refused: {f.Error}. Nothing was moved.",
                            f.Reason switch
                            {
                                NodeDeletionRejectionReason.Unavailable => NodeMoveRejectionReason.Unavailable,
                                _ => NodeMoveRejectionReason.ValidationFailed,
                            }))
                        : Observable.Return(System.Reactive.Unit.Default)))
            // A probe or enumeration that ran out of time DECIDED nothing: refused (fail-closed),
            // but reported as Unavailable — the same vocabulary the delete uses — never as a verdict.
            .Catch((TimeoutException ex) => Observable.Throw<System.Reactive.Unit>(new MoveRefusedException(
                $"Cannot move '{from}' now: whether it may be deleted from where it is could not be "
                + $"established ({ex.Message}). Nothing was moved; the move may be retried.",
                NodeMoveRejectionReason.Unavailable)));

        // Move = delete pre-flight of the source → Copy (with satellites + descendants) →
        // reactive delete of every source path.
        // Delete only fires after Copy succeeds (SelectMany short-circuits on copy error).
        // Source-subtree enumeration is AUTHORITATIVE from storage (ListDescendantPaths),
        // never the eventually-consistent catalog query — the same stale-plan defect that
        // left recursive-delete survivors (issue #839) would leave source rows behind here.
        //
        // 🚨 The whole sequence runs inside the source's SUBTREE-DELETION SCOPE — the same
        // RecentlyDeletedRegistry.BeginSubtreeDeletion the recursive delete holds from planning
        // to commit. It opens on Subscribe, BEFORE the pre-flight enumerates, so no in-process
        // writer can create a node under the source that the pre-flight never validated and the
        // delete leg would then remove. WithinSubtreeDeletion releases it BEFORE the result
        // reaches the subscriber that posts the response — a caller acting on "moved" (or on
        // the refusal) must never meet the scope still held, which Observable.Using alone
        // cannot guarantee.
        //
        // GetRequiredService, never GetService: MeshBuilder registers the registry at the mesh
        // ROOT unconditionally, so there is no supported host without it — and a move that ran
        // BARE when it did not resolve would reopen exactly this window with nothing to say so.
        // Same resolution, for the same reason, as PartitionRemovalOnRecord above.
        var registry = hub.ServiceProvider.GetRequiredService<RecentlyDeletedRegistry>();
        IObservable<MeshNode> Relocate(string from, string to) =>
            registry.WithinSubtreeDeletion(from, () => MoveWithinScope(from, to));

        // 🚨 A CASE-ONLY RENAME (#6951) is two ordinary relocations through a staging sibling:
        // source → staging, then staging → target. Each leg is a move between keys that differ in
        // EVERY store — case-sensitive (Postgres rows) or not (in-memory, the file system on
        // macOS/Windows) — so each leg's copy writes a new key, its delete removes the old one, and
        // each runs the whole move contract: the delete pre-flight, the subtree-deletion scope of
        // ITS source, satellites, authorship, completeness. Renaming in place is not expressible
        // through IStorageAdapter, and on a case-insensitive file system it would also need a
        // directory rename the store does not offer.
        //
        // 🚨 A failed leg NEVER deletes at its target (AfterFailedRenameLeg). Refused before it wrote
        // anything: nothing to undo. Its copy failed having provably written nothing: a failed SECOND
        // leg moves the subtree back from staging (leg 3). Its copy wrote anything, or cannot say what
        // it wrote — the copy creates the root before its descendants, so a refused DESCENDANT leaves
        // the root at the leg's target — or its delete failed part-way after a complete copy: Unknown,
        // naming the source, the staging path (the minted address that may hold the only complete
        // copy) and the target, and nothing further is done. The operator resolves.
        IObservable<MeshNode> RenameCaseOnly(string staging) =>
            Observable.Defer(() =>
                {
                    renameLeg = 1;
                    moveStage = MoveStagePreflight;
                    return Relocate(sourcePath, staging);
                })
                .Catch((Exception failed) => AfterFailedRenameLeg(failed, staging, staging, secondLeg: false))
                .SelectMany(_ => Observable.Defer(() =>
                    {
                        renameLeg = 2;
                        moveStage = MoveStagePreflight;
                        return Relocate(staging, targetPath);
                    })
                    .Catch((Exception failed) => AfterFailedRenameLeg(failed, staging, targetPath, secondLeg: true)))
                .Do(renamed => logger.LogInformation(
                    "[MoveNode] {Source} renamed by case to {Target} through staging {Staging}",
                    sourcePath, renamed.Path, staging));

        IObservable<MeshNode> AfterFailedRenameLeg(Exception failed, string staging, string legTarget, bool secondLeg)
        {
            // Out of time: anything more would run past the verdict deadline; the stalled verdict
            // names all three paths.
            if (failed is LifecycleVerdictStalledException)
                return Observable.Throw<MeshNode>(failed);
            var stage = moveStage;
            if (stage == MoveStagePreflight)
                // Refused before this leg wrote anything: leg 1 changed nothing; leg 2 left the whole
                // subtree at the staging path, which is moved back.
                return secondLeg
                    ? RestoreAfterFailedRename(staging, failed, null)
                    : Observable.Throw<MeshNode>(failed);
            if (stage == MoveStageDeleteSource)
            {
                // This leg's copy landed in full and the delete of its source failed part-way: the
                // leg's source may now be incomplete, so nothing may be moved back from it. The
                // COMPLETE copy is at the leg's target — the staging path after leg 1, the requested
                // target after leg 2 — and the answer says so (review of #6976).
                var removed = secondLeg ? staging : sourcePath;
                return Observable.Throw<MeshNode>(RenameUnresolved(staging, null,
                    $"the copy to '{legTarget}' had landed in full, and removing '{removed}' then failed part-way "
                    + $"({failed.Message}), so '{removed}' may be incomplete. The complete subtree is at '{legTarget}'.",
                    MoveCaseRenameDeleteFailedKey,
                    ("removed", removed), ("legTarget", legTarget), ("error", failed.Message)));
            }
            if (failed is not MoveCopyLegFailedException copyLeg)
                // The copy leg failed without saying what it wrote.
                return Observable.Throw<MeshNode>(RenameUnresolved(staging, null,
                    failed.Message, MoveCaseRenameUnresolvedKey, ("reason", failed.Message)));
            // 🚨 A FAILED LEG NEVER DELETES AT ITS TARGET (review of #6976). Nothing on this platform
            // proves that a row at the target is still the one this copy inserted — writes are not
            // insert-only, the deletion scope is in-process, and no compare-and-delete checks identity
            // across silos — so a compensating delete could remove somebody else's node. The leg is
            // therefore undone only when its copy PROVABLY WROTE NOTHING (no create landed, nothing
            // resumed, nothing outstanding or uncertain): then a failed second leg moves the subtree
            // back from staging, and a failed first leg's own verdict stands. Anything else is Unknown,
            // naming source, staging and target; the target is left as it is — the operator resolves.
            // Where the COMPLETE copy is differs by leg and is said (review of #6976): a failed copy
            // in leg 1 never touched the source; a failed copy in leg 2 never touched staging.
            var complete = secondLeg ? staging : sourcePath;
            if (copyLeg.WrittenUnsettled)
                return Observable.Throw<MeshNode>(RenameUnresolved(staging, copyLeg.Log,
                    $"{copyLeg.Message} What the copy to '{legTarget}' wrote could not be established, so nothing "
                    + $"was removed there and nothing was moved back. The complete subtree is at '{complete}'.",
                    MoveCaseRenameCopyUnsettledKey,
                    ("legTarget", legTarget), ("error", copyLeg.Message), ("complete", complete)));
            if (!copyLeg.Written.IsEmpty)
            {
                var listed = string.Join(", ", copyLeg.Written);
                return Observable.Throw<MeshNode>(RenameUnresolved(staging, copyLeg.Log,
                    $"{copyLeg.Message} The copy to '{legTarget}' had already written {listed}; a failed rename never "
                    + "deletes at its target, so that was left as it is and nothing was moved back. The complete "
                    + $"subtree is at '{complete}'.",
                    MoveCaseRenameCopyWroteKey,
                    ("legTarget", legTarget), ("error", copyLeg.Message), ("paths", listed), ("complete", complete)));
            }
            return secondLeg
                ? RestoreAfterFailedRename(staging, copyLeg, copyLeg.Log)
                // Leg 1: the copy wrote nothing and the source was never touched — the copy leg's own
                // verdict (and transcript) is the answer.
                : Observable.Throw<MeshNode>(copyLeg);
        }

        IObservable<MeshNode> RestoreAfterFailedRename(string staging, Exception failed, ActivityLog? failedLog)
        {
            renameLeg = 3;
            moveStage = MoveStagePreflight;
            var why = failed.Message;
            return Relocate(staging, sourcePath)
                .Select(_ => (Exception?)null)
                .Catch((Exception restoreFailed) => Observable.Return<Exception?>(restoreFailed))
                .SelectMany(restoreFailed => Observable.Throw<MeshNode>(restoreFailed is null
                    ? new MoveFailedException(
                        LocalizableText.Keyed(
                            $"Cannot rename '{sourcePath}' to '{targetPath}': {why} The subtree was moved back to "
                            + $"'{sourcePath}'; nothing was renamed.",
                            MoveCaseRenameRestoredKey,
                            ("source", sourcePath), ("target", targetPath), ("reason", why)),
                        MoveReasonOf(failed),
                        failedLog)
                    : RenameUnresolved(staging, failedLog,
                        $"{why} Moving it back to '{sourcePath}' failed too ({restoreFailed.Message}).",
                        MoveCaseRenameRestoreFailedKey,
                        ("error", why), ("restoreError", restoreFailed.Message))));
        }

        // The answer when where the subtree now is cannot be established: Unknown, naming all three
        // paths, and nothing further is done — the staging path is the recovery data. Every cause
        // has its OWN catalog key (`clause` is that key's English middle sentence), so the whole
        // answer renders in the viewer's language; only upstream text (an exception's own message,
        // a failed leg's English verdict) travels as a raw argument.
        MoveFailedException RenameUnresolved(string staging, ActivityLog? innerLog, string clause, string key,
            params (string Name, object? Value)[] args) => new(
            LocalizableText.Keyed(
                $"Renaming '{sourcePath}' to '{targetPath}' failed after the subtree had started to leave "
                + $"'{sourcePath}' for the staging path '{staging}': {clause} Where each node now is could not "
                + $"be established, so nothing more was done. Read '{sourcePath}', '{staging}' and '{targetPath}' "
                + "before retrying.",
                key,
                [("source", sourcePath), ("target", targetPath), ("staging", staging), .. args]),
            NodeMoveRejectionReason.Unknown,
            innerLog);

        (stagingPath is null ? Relocate(sourcePath, targetPath) : RenameCaseOnly(stagingPath))
            // Disposing the scope's subscription releases it (Observable.Using), so a stalled move
            // never leaves the source's subtree-deletion scope held behind its verdict.
            .Timeout(moveDeadline, moveProgress.StalledVerdict<MeshNode>())
            .Subscribe(
                movedNode =>
                {
                    changeFeed?.Publish(MeshChangeEvent.Created(movedNode));
                    logger.LogInformation("Node moved {Source} -> {Target}", sourcePath, targetPath);
                    Reply(MoveNodeResponse.Ok(movedNode), o => o.ResponseFor(request));
                },
                ex =>
                {
                    if (ex is MoveRefusedException refused)
                    {
                        logger.LogWarning("[MoveNode] {Source} -> {Target} refused: {Error}",
                            sourcePath, targetPath, refused.Message);
                        Reply(MoveNodeResponse.Fail(refused.Message, refused.Reason), o => o.ResponseFor(request));
                        return;
                    }
                    if (ex is MoveCopyLegFailedException copyLeg)
                    {
                        // The copy leg's OWN classification and transcript, carried — see
                        // MoveReasonForCopy. Nothing was deleted: the delete leg runs only after a
                        // successful copy.
                        // A taken target is a refusal the caller is answered with, not a fault (#8073),
                        // and so is a target a create validator refused by name (#8126): the copy leg
                        // has already said so at its own site — at Error with its stack whenever the
                        // verdict was not a typed refusal, so the copy site, not this line, carries the
                        // fault. Unknown and Unavailable (nothing decided) stay at Error here.
                        if (copyLeg.Reason is NodeMoveRejectionReason.TargetAlreadyExists
                            or NodeMoveRejectionReason.ValidationFailed)
                            logger.LogWarning("[MoveNode] {Source} -> {Target} refused in its copy leg ({Reason}): {Error}",
                                sourcePath, targetPath, copyLeg.Reason, copyLeg.Message);
                        else
                            logger.LogError("[MoveNode] {Source} -> {Target} failed in its copy leg ({Reason}): {Error}",
                                sourcePath, targetPath, copyLeg.Reason, copyLeg.Message);
                        Reply(MoveNodeResponse.Fail(copyLeg.Message, copyLeg.Reason) with { Log = copyLeg.Log },
                            o => o.ResponseFor(request));
                        return;
                    }
                    if (ex is MoveFailedException moveFailed)
                    {
                        logger.LogError("[MoveNode] {Source} -> {Target} failed ({Reason}): {Error}",
                            sourcePath, targetPath, moveFailed.Reason, moveFailed.Message);
                        Reply(MoveNodeResponse.Fail(moveFailed.Message, moveFailed.Reason)
                                with { Log = MoveTranscript(moveFailed.Text, sourcePath, moveFailed.InnerLog) },
                            o => o.ResponseFor(request));
                        return;
                    }
                    if (ex is LifecycleVerdictStalledException { } renameStalled
                        && stagingPath is not null
                        && (renameLeg > 1 || renameStalled.Stage != MoveStagePreflight))
                    {
                        // A case-only rename past its first pre-flight: the subtree may already be
                        // (partly) at the staging path, so "nothing was removed" would be false.
                        logger.LogError(ex, "[MoveNode] case-only rename {Source} -> {Target} through {Staging} reached no "
                            + "verdict within {Budget}s — stalled in leg {Leg} at stage {Stage}",
                            sourcePath, targetPath, stagingPath, moveBudget.TotalSeconds, renameLeg, renameStalled.Stage);
                        var renameText = LocalizableText.Keyed(
                            $"Renaming '{sourcePath}' to '{targetPath}' reached no verdict within {renameStalled.BudgetSeconds}s "
                            + $"at stage '{renameStalled.Stage}', after the subtree had started to leave '{sourcePath}' for the "
                            + $"staging path '{stagingPath}'. Read '{sourcePath}', '{stagingPath}' and '{targetPath}' before retrying.",
                            MoveCaseRenameStalledKey,
                            ("source", sourcePath), ("target", targetPath), ("staging", stagingPath),
                            ("stage", renameStalled.Stage), ("seconds", renameStalled.BudgetSeconds));
                        Reply(MoveNodeResponse.Fail(renameText.English, NodeMoveRejectionReason.Unknown)
                                with { Log = NodeCreationFailure.Transcript("NodeMove", renameText, sourcePath) },
                            o => o.ResponseFor(request));
                        return;
                    }
                    if (ex is LifecycleVerdictStalledException stalled)
                    {
                        // Before the delete leg nothing at the source was touched ⇒ Unavailable,
                        // "retry is meaningful". In the delete leg the copy has LANDED and which
                        // source rows are gone is unknown ⇒ Unknown, with that state spelled out.
                        var inDelete = stalled.Stage == MoveStageDeleteSource;
                        logger.LogError(ex, "[MoveNode] {Source} -> {Target} reached no verdict within {Budget}s — stalled at stage {Stage}",
                            sourcePath, targetPath, moveBudget.TotalSeconds, stalled.Stage);
                        var text = inDelete
                            ? LocalizableText.Keyed(
                                $"{stalled.Message} The copy at '{targetPath}' had already landed.",
                                MoveDeleteStalledKey,
                                ("source", sourcePath), ("target", targetPath), ("seconds", stalled.BudgetSeconds))
                            : LocalizableText.Keyed(stalled.Message, MoveStalledKey,
                                ("path", $"{sourcePath} -> {targetPath}"), ("stage", stalled.Stage),
                                ("seconds", stalled.BudgetSeconds));
                        Reply(MoveNodeResponse.Fail(text.English,
                                    inDelete ? NodeMoveRejectionReason.Unknown : NodeMoveRejectionReason.Unavailable)
                                with { Log = NodeCreationFailure.Transcript("NodeMove", text, sourcePath) },
                            o => o.ResponseFor(request));
                        return;
                    }
                    var msg = ex.Message ?? "Unknown error";
                    var reason = msg.StartsWith(CopyNodeRequest.IncompleteCopyRefusal, StringComparison.Ordinal)
                        ? NodeMoveRejectionReason.ValidationFailed
                        : msg.Contains("already exists", StringComparison.OrdinalIgnoreCase)
                            ? NodeMoveRejectionReason.TargetAlreadyExists
                            : msg.Contains("not found", StringComparison.OrdinalIgnoreCase)
                                ? NodeMoveRejectionReason.SourceNotFound
                                : NodeMoveRejectionReason.Unknown;
                    logger.LogError(ex, "Move {Source} -> {Target} failed", sourcePath, targetPath);
                    Reply(MoveNodeResponse.Fail(msg, reason), o => o.ResponseFor(request));
                });

        return request.Processed();

        // 🚨 EVERY TERMINAL REPLY GOES THROUGH HERE (#7171). When the delete leg removed the path this
        // very hub is hosted at (MeshOperations.Move targets the SOURCE node's own hub), the hub must
        // be retired, and that holds whatever the verdict: a case-only rename that moved the subtree
        // to staging and then failed its second leg leaves the source address naming no node just as
        // a success does. The reply then goes first, from the mesh hub, which outlives this one (the
        // delete commit answers from there for the same reason), and ResponseFor carries the
        // request's AccessContext. Only then is this hub disposed; left alive it would go on serving
        // every subscriber it had, under an address that names no node. A hub whose path the move did
        // not remove answers from itself, as before.
        void Reply(MoveNodeResponse response, Func<PostOptions, PostOptions> options)
        {
            if (System.Threading.Volatile.Read(ref executingHubRemoved) == 0)
            {
                hub.Post(response, options);
                return;
            }
            meshHub.Post(response, options);
            logger.LogInformation(
                "[MoveNode] {Source} -> {Target} answered (success={Success}); retiring the hub {Address} that "
                + "executed it, because the move removed the path it is hosted at",
                sourcePath, targetPath, response.Success, hub.Address);
            hub.Dispose();
        }

        IObservable<MeshNode> MoveWithinScope(string from, string to) =>
            Observable.Defer(() =>
                {
                    EnterMoveStage(MoveStagePreflight);
                    return SourceMayBeDeleted(from);
                })
                // 🚨 A MOVE CARRIES ITS AUTHORSHIP OR DOES NOT HAPPEN (MoveEntitlement). Within the
                // source's partition the delete demand is enough; into another partition the mover must
                // hold Delete on the source — otherwise an Editor could carry an administrator's
                // authorship somewhere that administrator's governance does not reach, and owner-scoped
                // work there would run AS them. Refused before the copy writes anything, never turned
                // into a re-authoring copy: the stamps are what make a half-landed move resumable.
                .SelectMany(_ => MoveEntitlement(hub, from, to, callerContext))
                .SelectMany(entitlement => entitlement.IsGranted
                    ? Observable.Return(System.Reactive.Unit.Default)
                    : Observable.Throw<System.Reactive.Unit>(entitlement.IsUndetermined
                        ? new MoveFailedException(
                            LocalizableText.Keyed(
                                $"Cannot move '{from}' now: whether it may be relocated with its authorship could not "
                                + $"be established ({entitlement.UndeterminedReason}). Nothing was moved; the move may "
                                + "be retried.",
                                MoveEntitlementUndeterminedKey,
                                ("source", from), ("reason", entitlement.UndeterminedReason ?? string.Empty)),
                            NodeMoveRejectionReason.Unavailable, null)
                        : new MoveFailedException(
                            DeletePermission.SamePartition(from, to)
                                ? LocalizableText.Keyed(
                                    $"Cannot move '{from}': a move carries the node's authorship, which requires the right "
                                    + "to edit and to delete it. Nothing was moved.",
                                    MoveAuthorshipRefusedKey,
                                    ("source", from))
                                : LocalizableText.Keyed(
                                    $"Cannot move '{from}' to '{to}': moving it into another partition requires the right to "
                                    + "delete it there as an administrator (Delete on its namespace). Nothing was moved; an "
                                    + "Editor can move it within its own partition, or copy it.",
                                    MoveAcrossPartitionsKey,
                                    ("source", from), ("target", to)),
                            NodeMoveRejectionReason.ValidationFailed, null)))
                .Do(_ => EnterMoveStage(MoveStageCopy))
                // 🚨 The copy leg is ONE RUNG INSIDE the move (#9855): its bound is nested inside what
                // is left of the move's, so a slow copy is answered in the copy stage — the source
                // untouched — instead of landing at the end of the move's budget and leaving the delete
                // leg too little to finish (a stall at delete-source, answered Unknown with the subtree
                // at both paths). Read here, when the copy starts, so the pre-flight's time is counted.
                .SelectMany(_ => hub.NodeOperationIssuingHub().Observe(
                    CopyRequestFor(from, to) with { Budget = MoveCopyLegBudget(opts, moveDeadline - DateTimeOffset.UtcNow) }, o =>
                {
                    o = o.WithTarget(hub.NodeOperationTarget());
                    return callerContext != null ? o.WithAccessContext(callerContext) : o;
                }))
                .SelectMany(d => d.Message is { Success: true, Node: { } copiedRoot }
                    ? Observable.Return(copiedRoot)
                    : Observable.Throw<MeshNode>(new MoveCopyLegFailedException(
                        d.Message.Error ?? "Node copy failed", MoveReasonForCopy(d.Message), d.Message.Log)
                    {
                        Written = d.Message.Written,
                        WrittenUnsettled = d.Message.WrittenUnsettled,
                    }))
                .Do(_ => EnterMoveStage(MoveStageDeleteSource))
                .SelectMany(copied =>
                    storage.ListDescendantPaths(from)
                        .Take(1)
                        .Timeout(TimeSpan.FromSeconds(15))
                        .SelectMany(descendants =>
                        {
                            var paths = descendants
                                .Where(p => !string.IsNullOrEmpty(p))
                                .Append(from)
                                .ToImmutableList();

                            if (paths.IsEmpty)
                                return Observable.Return(copied);

                            // Bottom-up delete (longest path first) so parent storage entries
                            // are removed only after their descendants. Each delete is its own
                            // observable; Merge runs them concurrently, ToList awaits all.
                            //
                            // Commit-then-publish: DeleteAndPublish chains the
                            // MeshChangeEvent.Deleted into the storage observable, so the
                            // event for each path fires only after that path's storage
                            // commit completes. The storage adapter's Changes feed
                            // fires the Deleted notification from inside its Delete.
                            // Children before parents, then ONE batch: the path set is already
                            // authoritative and already committed to, so there is nothing to gain
                            // from paying a round-trip per row (IStorageAdapter.DeleteMany).
                            var ordered = paths.OrderByDescending(p => p.Length).ToList();
                            // 🚨 "DELETE WINS" — every path the batch's own verdict names as removed
                            // is TOMBSTONED, as the delete tombstones what it removes, and nothing
                            // else (TombstonedBatchDelete). Pinned by AMovedAwayAddressIsGoneForGoodTest
                            // and ACancelledMoveDeleteLeavesNoTombstoneTest.
                            // 🚨 RETIREMENT runs on the batch's verdict itself, inside the leg and
                            // BEFORE the tombstone's presence probe — so a probe the move's deadline
                            // cancels can never cost the confirmed removals their retirement. A delete
                            // leg that fails PART-WAY retires what it removed too (#7396): the rows
                            // the batch names as gone are gone whatever the verdict, so their hubs and
                            // cache entries go with them, and the rows it did not remove keep theirs.
                            // The failure itself still reaches the move's verdict unchanged.
                            return TombstonedBatchDelete(storage, registry, ordered, hub.JsonSerializerOptions,
                                    RetireMovedAway, logger)
                                .Select(_ => copied);

                            void RetireMovedAway(IReadOnlyList<string> deleted)
                            {
                                foreach (var p in deleted)
                                {
                                    changeFeed?.Publish(MeshChangeEvent.Deleted(p));
                                    // 🚨 A MOVED-AWAY ADDRESS IS RETIRED, exactly as a deleted
                                    // one is (#7171). The delete commit invalidates the stream
                                    // cache and disposes the per-node hub of every path it
                                    // removes; this leg removed the source rows and did
                                    // neither, so the source's activation went on serving
                                    // under an address that names no node — fanning frames
                                    // out to its old subscribers, while the router, which
                                    // resolves that address to "no node", could carry neither
                                    // forward traffic nor the terminal NACK that would have
                                    // made it evict a dead circuit. Measured on memex,
                                    // 2026-10-26: after `BusinessPlan2026/Plyona` moved, the
                                    // router logged hundreds of undeliverable NACKs a minute
                                    // to sender `BusinessPlan2026/Plyona`.
                                    if (RetireRemovedPath(meshHub, hub, streamCache, logger, p, "MoveNode"))
                                        System.Threading.Interlocked.Exchange(ref executingHubRemoved, 1);
                                }
                            }
                        }));
    }

    /// <summary>
    /// The move's delete leg: one <see cref="IStorageAdapter.DeleteMany"/> of <paramref name="ordered"/>
    /// (children first), TOMBSTONING in <paramref name="registry"/> exactly the paths the batch's own
    /// verdict says it removed — and nothing else, and never ahead of that verdict.
    ///
    /// <para><b>Why the tombstone.</b> The registry is what tells the mesh a path is gone FOR GOOD: the
    /// dying source owner NACKs a read <see cref="ErrorType.NotFound"/> instead of the transient
    /// <see cref="ErrorType.ShuttingDown"/> (<see cref="IAddressTombstones"/>), the per-node read path
    /// answers <c>DeleteInProgress</c>, and every "delete wins" guard drops a resurrecting save. This leg
    /// used to remove the rows and mark nothing, so a read that reached the source's owner while the
    /// move retired it was told "ask again" about an address that never comes back, and spent its whole
    /// budget (#1029, re-entered through the move; MeshWeaver.Plugins CI run 42223717088).</para>
    ///
    /// <para><b>🚨 Only the batch's verdict may tombstone, because it is the only signal that is both
    /// complete and ordered.</b> A tombstone on a row that is still stored hides it, drops its saves,
    /// and is LATCHED by the hubs that meet it (the save guard marks its own-node cache deleted), so a
    /// wrong mark is not undone by withdrawing it. Two weaker signals were tried on #7930 and each put a
    /// mark on a stored row:</para>
    /// <list type="bullet">
    ///   <item><description>Marking AHEAD of the batch: the move's deadline (<c>Timeout(moveDeadline, …)</c>)
    ///     disposes a held batch with no error passing through, and the marks stood on rows never
    ///     removed.</description></item>
    ///   <item><description>Marking from the store's CHANGE FEED: a composite store merges its providers'
    ///     raw feeds, so one store's <c>Deleted</c> marked a path another writable store had failed to
    ///     remove and still served; and a <c>Deleted</c> delivered late — after a durable re-create had
    ///     superseded the tombstone — marked the replacement absent, because nothing orders a feed event
    ///     against the registry's supersede.</description></item>
    /// </list>
    /// <para>The batch's verdict has neither defect: the composite unions per-store results and names
    /// only the paths no writable store still holds (<see cref="BatchDeletePartiallyAppliedException.RemovedBy"/>
    /// on a part-way failure, #7396). Of those, only the paths no provider SERVES any more are marked —
    /// a removed writable override of read-only content is still served
    /// (<see cref="TombstoneWhatNoProviderServes"/>, one batched read). The source hubs of the confirmed
    /// removals are retired on the verdict itself, before that read, so a read the move's deadline
    /// cancels decides only whether a tombstone is set — never whether a removed path is retired. Both
    /// are applied on the verdict, inside the source's
    /// subtree-deletion scope — whose write guard refuses every in-process write under the source until
    /// the move has finished, so no re-create can be ordered between the removal and its mark, and no
    /// save can slip in to resurrect a row before it is marked.</para>
    ///
    /// <para><b>What it deliberately does not mark:</b> a batch DISPOSED before its verdict (the move's
    /// deadline, a teardown) marks nothing. A removal that commits anyway after that is unknown to this
    /// leg — which also leaves its hub un-retired, exactly as before this method — and its row carries
    /// no tombstone: the conservative direction, which never hides a stored row.</para>
    /// </summary>
    internal static IObservable<IReadOnlyList<string>> TombstonedBatchDelete(
        IStorageAdapter storage,
        RecentlyDeletedRegistry registry,
        IReadOnlyList<string> ordered,
        JsonSerializerOptions options,
        Action<IReadOnlyList<string>> retire,
        ILogger logger)
        => storage.DeleteMany(ordered)
            .Take(1)
            .Select(removed => (Removed: removed, Error: (Exception?)null))
            .Catch((Exception error) => Observable.Return(
                (Removed: BatchDeletePartiallyAppliedException.RemovedBy(error), Error: (Exception?)error)))
            // The confirmed removals are retired HERE, synchronously on the verdict — never behind the
            // presence probe below, which decides the TOMBSTONE and nothing else.
            .Do(verdict => retire(verdict.Removed))
            .SelectMany(verdict => TombstoneWhatNoProviderServes(storage, registry, verdict.Removed, options, logger)
                .Select(_ => verdict))
            .SelectMany(verdict => verdict.Error is { } error
                ? Observable.Throw<IReadOnlyList<string>>(error)
                : Observable.Return(verdict.Removed));

    /// <summary>
    /// Tombstones each of <paramref name="removed"/> that NO provider serves any more, asked in ONE
    /// batched read: <see cref="IStorageAdapter.ReadMany"/>, which a composite answers across every
    /// provider that serves reads, read-only ones included (Postgres answers it in one statement).
    ///
    /// <para>🚨 "Its writable copies were removed" is not "it is gone". A writable OVERRIDE of
    /// read-only content (a db-synced copy of a shipped node) is deletable —
    /// <c>PersistenceService.FindDeleteBlockingProvider</c> allows it on purpose — and the batch then
    /// removes only the override, while the read-only original goes on being served at the same path.
    /// Tombstoning it would make the dying owner answer <see cref="ErrorType.NotFound"/> and every read
    /// answer <c>DeleteInProgress</c> for a node that is still served (review of #7930). When the batched
    /// read fails, nothing is marked and the failure is named at Warning: an unmarked removed path is the
    /// conservative direction, a marked served one hides a node.</para>
    /// </summary>
    private static IObservable<System.Reactive.Unit> TombstoneWhatNoProviderServes(
        IStorageAdapter storage,
        RecentlyDeletedRegistry registry,
        IReadOnlyList<string> removed,
        JsonSerializerOptions options,
        ILogger logger)
        => removed.Count == 0
            ? Observable.Return(System.Reactive.Unit.Default)
            : Observable.Defer(() => storage.ReadMany(removed, options))
                .Select(node => node.Path.Trim('/'))
                .ToList()
                .Select(served =>
                {
                    var stillServed = served.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var path in removed)
                        if (!stillServed.Contains(path.Trim('/')))
                            registry.MarkDeleted(path);
                    return System.Reactive.Unit.Default;
                })
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex,
                        "[MoveNode] whether the {Count} removed path(s) are still served could not be "
                        + "established; none of them is given a delete tombstone", removed.Count);
                    return Observable.Return(System.Reactive.Unit.Default);
                });

    /// <summary>
    /// Sync handler for <see cref="CopyNodeRequest"/>. Implements copy as
    /// <c>Query</c> (initial set of source + subtree) → <c>Select(CreateNode)</c>
    /// for each, all in observable composition. No <c>await</c>, no persistence read,
    /// no remote MeshNodeReference subscription. Per <c>Doc/Architecture/AsynchronousCalls.md</c>.
    /// </summary>
    private static IMessageDelivery HandleCopyNodeRequest(
        IMessageHub hub,
        IMessageDelivery<CopyNodeRequest> request)
    {
        var logger = hub.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("MeshWeaver.Mesh.Services.IMeshCatalog");
        var copyRequest = request.Message;
        var meshService = hub.ServiceProvider.GetRequiredService<MeshWeaver.Mesh.Services.IMeshService>();
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        var sourcePath = copyRequest.SourcePath;
        var targetPath = copyRequest.TargetPath;

        // 🚨 Capture the caller's identity at handler entry — it is live on the delivery here
        // (MessageHub restored it from delivery.AccessContext before this body ran). The per-node
        // CreateNode calls below are subscribed from SelectMany continuations on the workspace
        // emission scheduler, where the AsyncLocal AccessContext is WIPED. Without re-establishing
        // the caller's identity at each create's post site, MeshService.CaptureContext reads null,
        // the CreateNodeRequest posts with no AccessContext, and the PostPipeline fails closed —
        // the cross-partition copy/move bug (only the root landed; recursive children errored with
        // "AccessContext must never be null … message=CreateNodeRequest"). Mirrors the explicit
        // WithAccessContext stamping FanOutDeleteSubtree already does for recursive deletes.
        var callerAccessContext = request.AccessContext
            ?? accessService?.Context ?? accessService?.CircuitContext;

        // 🚨 THE VERDICT DEADLINE (#6105). This chain owes the reply and used to carry no bound of
        // its own: the stages below bound only some of their reads (15 s each), and the per-node
        // creates were bounded by nothing but the hub's 60 s request timeout — the SAME bound the
        // copy's own caller holds, whose clock started first. So a create that went silent made
        // the copy answer only AFTER its caller had given up: "the detached reply chain outlives
        // the 60 s RequestTimeout". The copy now reaches a verdict by `copyDeadline` — rung 1 of the
        // ladder, as HandleDeleteNodeRequest bounds its stages — and the verdict names the stage,
        // and for the create leg the TARGET paths still outstanding.
        // A caller that is itself bounded (the move's copy leg, #9855) passes a SMALLER bound, nested
        // inside what is left of its own; anything else — absent, not positive, or not smaller — is
        // the configured operation budget, as every plain copy has always had.
        var configuredCopyBudget = (hub.ServiceProvider.GetService<MeshOperationOptions>() ?? new MeshOperationOptions()).Timeout;
        var copyBudget = CopyBudget(copyRequest.Budget, configuredCopyBudget);
        var copyDeadline = DateTimeOffset.UtcNow + copyBudget;
        var copyProgress = new LifecycleStageProgress("CopyNode", $"{sourcePath} -> {targetPath}", copyBudget, "authorship-entitlement",
            hub.ServiceProvider.TimeoutTerminalReporter());
        void EnterCopyStage(string stage)
        {
            copyProgress.Enter(stage);
            hub.NoteRequestStage(request.Id, $"COPY_STAGE {stage}");
        }

        // 🚨 WHAT A FAILED COPY LEFT AT THE TARGET (#6951). The creates below land one by one, root
        // first, so a copy that fails part-way has changed the target. Every failure response says so
        // (CopyNodeResponse.Written / WrittenUnsettled), so a caller — the case-only rename of a move —
        // can tell "provably nothing was written" from everything else. It is never a list to delete:
        // `written` holds every target path a create landed at or a resumed relocation stood in for
        // (#6310), and `unsettled` says the set may be incomplete — creates still outstanding when the
        // copy ran out of time, or a create that failed after it may have written (CreateMayHaveWritten).
        var written = ImmutableList<string>.Empty;
        var unsettled = false;
        var createStarted = false;

        // 🚨 A COPY THAT HAS ANSWERED STARTS NO FURTHER WRITE (MeshWeaver#10467). Each create below has a
        // budget of its own that ends after this copy's, so creates still waiting for their turn went on
        // to write after the caller had been told that the copy failed. At the deadline the ones that
        // have not started are withdrawn; the ones being written finish and are named in the verdict.
        var copyCreateRegistry = hub.ServiceProvider.GetService<CopyCreateRegistry>();
        var copyCreates = copyCreateRegistry?.Open();
        copyProgress.Withdraws(copyCreates);
        void CloseCopyCreates()
        {
            if (copyCreates is not null)
                copyCreateRegistry?.Close(copyCreates);
        }

        // Wraps a per-node CreateNode so its eager AccessContext capture (MeshService.CaptureContext)
        // sees the caller's identity even though this runs on a scheduler thread. The scope opens on
        // Subscribe — exactly when the cold CreateNode's Defer reads the AsyncLocal and posts.
        //
        // 🚨 RunAs, not Observable.Using (#1790, and Copilot flagged it on this PR). Rx disposes a
        // Using resource on whichever thread the INNER observable terminates on — for a routed
        // CreateNodeRequest that is the owning hub's response thread, so the subscribing thread was
        // left latched to the impersonated identity. RunAs owns both ends of one synchronous
        // Subscribe frame. This site was the single entry MeshExtensions.cs held in
        // ImpersonationScopeSites.allow; the satellite sweep above widens the window (more creates
        // per copy), so it is closed here rather than left for the ledger.
        IObservable<MeshNode> CreateUnderCaller(MeshNode node) =>
            accessService.RunAs(callerAccessContext, () => copyCreates is null
                ? meshService.CreateNode(node)
                : copyCreates.Within(() => meshService.CreateNode(node)));

        // A PRESERVING copy carries authorship by naming the stored source (CreateNodeRequest.
        // AuthorshipFrom): the create handler re-checks the move entitlement and reads the stamps
        // from storage, because a requester never chooses its own author stamps.
        IObservable<MeshNode> CreatePreservingAuthorship(MeshNode node, string fromPath) =>
            Observable.Defer(() => hub.NodeOperationIssuingHub()
                .Observe(new CreateNodeRequest(node)
                    {
                        CreatedBy = callerAccessContext?.ObjectId,
                        AuthorshipFrom = fromPath,
                        CopyGroup = copyCreates?.Id,
                    },
                    o => callerAccessContext is null
                        ? o.WithTarget(hub.NodeOperationTarget())
                        : o.WithTarget(hub.NodeOperationTarget()).WithAccessContext(callerAccessContext))
                .SelectMany(d => d.Message is { Success: true, Node: { } created }
                    ? Observable.Return(created)
                    : Observable.Throw<MeshNode>(d.Message.ToException(node.Path))));

        // 🚨 A RELOCATION IS RESUMABLE (#6310). A preserving copy is the copy leg of a MOVE, and a
        // move is copy-then-delete: when its reply is lost (#6107) the copy can land while the
        // delete never runs, leaving the SAME node at both addresses. Re-issuing the move must then
        // finish it, not refuse it — a create refused with NodeAlreadyExists is checked against
        // what is stored at the target, and when the target IS this source node relocated (same
        // NodeType, same CreatedBy, same CreatedDate — stamps a preserving create copies verbatim
        // from the stored source and that no other create can mint) the existing node stands in
        // for the create. Anything else at the target is a genuine collision and the original
        // refusal stands.
        //
        // 🚨 …and the SOURCE must be unchanged since that copy landed. When the first attempt ended,
        // its subtree-deletion scope was released with the source still in place, so the old address
        // can be written before the retry; resuming would then keep the stale target and the delete
        // leg would destroy the newer source. A preserving create copies LastModified verbatim, so
        // "unchanged" is: the source's LastModified is one the TARGET has carried — its current one
        // (nobody wrote to the target since), or one of its recorded versions (somebody did, and the
        // target's own later state is then its newer state, kept). A source edited after the copy
        // carries a stamp minted after it, which neither can hold. Where neither proves it — history
        // not retained and the target edited — the relocation is refused, never guessed.
        IObservable<MeshNode> AlreadyRelocated(MeshNode stored, string relocatedPath, Exception refusal) =>
            persistence is null
                ? Observable.Throw<MeshNode>(refusal)
                : ReadNodeAuthoritative(hub, persistence, relocatedPath)
                    .SelectMany(existing => !IsSameNodeRelocated(stored, existing)
                        ? Observable.Throw<MeshNode>(refusal)
                        : TargetHasCarried(relocatedPath, existing!, stored.LastModified)
                            .SelectMany(sourceUnchanged =>
                            {
                                if (!sourceUnchanged)
                                {
                                    logger.LogWarning(
                                        "[CopyNode] {Target} holds {Source} relocated by an earlier attempt, but the source has "
                                        + "changed since that copy landed (source lastModified={SourceModified:O}, never carried "
                                        + "by the target) — refusing to resume, so the source's newer state is not destroyed",
                                        relocatedPath, stored.Path, stored.LastModified);
                                    var changed = new InvalidOperationException(
                                        $"Node already exists: {relocatedPath} — it holds '{stored.Path}' relocated by an earlier "
                                        + "attempt, but the source has been modified since that copy landed, so resuming would "
                                        + "discard the modification. Nothing was changed.");
                                    changed.Data[NodeCreationFailure.RejectionReasonKey] = NodeCreationRejectionReason.NodeAlreadyExists;
                                    return Observable.Throw<MeshNode>(changed);
                                }
                                logger.LogInformation(
                                    "[CopyNode] {Target} already holds {Source} relocated (createdBy={CreatedBy} createdDate={CreatedDate:O}) — "
                                    + "resuming a half-landed relocation instead of refusing it",
                                    relocatedPath, stored.Path, existing!.CreatedBy, existing.CreatedDate);
                                return Observable.Return(existing!);
                            }));

        // Whether the node at `path` has ever carried `lastModified`: its current stamp, else any
        // recorded version's (oldest first, stopping at the first match). Cold; emits once. A history
        // read that fails decides nothing and is reported as "not established" — a refusal.
        IObservable<bool> TargetHasCarried(string path, MeshNode current, DateTimeOffset lastModified)
        {
            if (SameInstant(current.LastModified, lastModified))
                return Observable.Return(true);
            var versions = hub.ServiceProvider.GetService<IVersionQuery>();
            if (versions is null || !versions.RetainsHistory)
                return Observable.Return(false);
            return versions.GetVersions(path)
                .ToList()
                .SelectMany(summaries => summaries
                    .OrderBy(v => v.Version)
                    .ToObservable()
                    .Select(v => versions.GetVersion(path, v.Version, hub.JsonSerializerOptions).Take(1))
                    .Concat()
                    .Where(version => version is not null && SameInstant(version.LastModified, lastModified))
                    .Take(1)
                    .Select(_ => true)
                    .DefaultIfEmpty(false))
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex,
                        "[CopyNode] could not read the version history of {Target} to establish whether its source changed "
                        + "since an earlier relocation — refusing to resume", path);
                    return Observable.Return(false);
                });
        }

        IObservable<MeshNode> CreateRetargeted(MeshNode stored)
        {
            var retargeted = RetargetNode(stored, sourcePath, targetPath, preserveAuthorship: copyRequest.PreserveAuthorship);
            // The create ITSELF: a failure is classified before anything else reads it — one that may
            // have written leaves what the copy wrote unsettled.
            var created = (copyRequest.PreserveAuthorship
                    ? CreatePreservingAuthorship(retargeted, stored.Path)
                    : CreateUnderCaller(retargeted))
                .Catch((Exception ex) => CreateMayHaveWritten(retargeted.Path, ex)
                    .SelectMany(mayHaveWritten =>
                    {
                        if (mayHaveWritten)
                            Volatile.Write(ref unsettled, true);
                        return Observable.Throw<MeshNode>(ex);
                    }));
            // A resumed target stands in for the create: the target holds the node either way.
            var create = (copyRequest.PreserveAuthorship
                    ? created.Catch((Exception ex) => IsNodeAlreadyExists(ex)
                        ? AlreadyRelocated(stored, retargeted.Path, ex)
                        : Observable.Throw<MeshNode>(ex))
                    : created)
                .Do(_ =>
                {
                    ImmutableInterlocked.Update(ref written, w => w.Add(retargeted.Path));
                    copyProgress.Landed(retargeted.Path);
                });
            // Which TARGET creates have not been written is what a stalled verdict has to name.
            return Observable.Defer(() =>
            {
                copyProgress.Issued(retargeted.Path);
                return create.Do(_ => { }, _ => copyProgress.Failed(retargeted.Path));
            });
        }

        // 🚨 A FAILED CREATE DOES NOT PROVE IT WROTE NOTHING (#6951, review of #6976).
        // HandleCreateNodeRequest writes the row and only then runs its post-creation steps; a failed
        // critical step rolls the row back, and when that rollback fails — or a step runs past the
        // create's deadline — the create answers a failure over a row that stays. So:
        //   • NodeAlreadyExists: the path was taken before this create — nothing of ours is there.
        //   • a refusal the handler judged (ValidationFailed / InvalidPath / InvalidNodeType): judged
        //     before the write in the ordinary case, but not by construction (a storage write that
        //     faults is reported ValidationFailed too), so it is ESTABLISHED by reading the path:
        //     no row ⇒ nothing landed; a row ⇒ possibly ours (the path was free when this create
        //     ran, or it would have answered NodeAlreadyExists).
        //   • anything else — Unavailable, Unknown, an unclassified fault: the create may have
        //     written, or may still land; possibly written.
        // A path answered `true` here makes what the copy wrote UNSETTLED: a caller can then never
        // claim that the copy wrote nothing.
        IObservable<bool> CreateMayHaveWritten(string path, Exception ex)
        {
            var reason = ex.Data[NodeCreationFailure.RejectionReasonKey] as NodeCreationRejectionReason?;
            if (reason == NodeCreationRejectionReason.NodeAlreadyExists || IsNodeAlreadyExists(ex))
                return Observable.Return(false);
            if (reason is not (NodeCreationRejectionReason.ValidationFailed
                or NodeCreationRejectionReason.InvalidPath
                or NodeCreationRejectionReason.InvalidNodeType))
                return Observable.Return(true);
            if (persistence is null)
                return Observable.Return(false);
            return persistence.Read(path, hub.JsonSerializerOptions)
                .Take(1)
                .DefaultIfEmpty(null)
                .Select(row => row is not null)
                .Catch((Exception readFailed) =>
                {
                    logger.LogWarning(readFailed,
                        "[CopyNode] could not read {Path} after its create was refused — counting it as possibly written",
                        path);
                    return Observable.Return(true);
                });
        }

        // The storage inventory below emits on its own scheduler on a persistent store. Query is
        // constructed AFTER that emission, so MeshService cannot recover the request's AsyncLocal
        // identity there. Pin the viewer captured from this delivery on both the main and satellite
        // queries; an unresolved viewer must fail, not turn a present source into "not found".
        IObservable<QueryResultChange<MeshNode>> QueryUnderCaller(string query)
        {
            var requestQuery = MeshQueryRequest.FromQuery(query).Complete();
            return meshService.Query<MeshNode>(callerAccessContext?.ObjectId is { } viewer
                ? requestQuery.ForViewer(viewer)
                : requestQuery.RequireViewer());
        }

        // 🚨 A completeness check with nothing to check against would PASS — the one shape a guard
        // must never have. RequireComplete asserts the copy covers what STORAGE holds; with no
        // storage adapter there is no inventory, the difference is empty for want of a left-hand
        // side, and the move's delete leg would run on an assurance nobody established. Refuse
        // instead. (Unreachable on a real mesh: HandleMoveNodeRequest resolves the same adapter with
        // GetRequiredService, so a mesh without one cannot issue this request at all.)
        if (copyRequest.RequireComplete && persistence is null)
        {
            CloseCopyCreates();
            logger.LogError("[CopyNode] refusing {Source} -> {Target}: no IStorageAdapter to enumerate the stored subtree",
                sourcePath, targetPath);
            hub.Post(CopyNodeResponse.Fail(
                    $"{CopyNodeRequest.IncompleteCopyRefusal} a subtree it cannot enumerate: no "
                    + "IStorageAdapter is registered, so completeness cannot be established.",
                    NodeCopyRejectionReason.ValidationFailed),
                o => o.ResponseFor(request));
            return request.Processed();
        }

        // 🚨 A QUERY RESULT IS A PROJECTION, NOT THE NODE. The subtree query below decides WHICH
        // paths this caller may copy — that part is authoritative, because it is the read the
        // row-level security filter runs through. What comes back is NOT the stored node: a
        // provider is free to omit columns, and the production one does. PostgreSqlSqlGenerator's
        // SELECT list carries id/namespace/name/node_type/description/category/icon/display_order/
        // last_modified/version/state/content/desired_id/main_node/sync_behavior/
        // exclude_from_context and NOTHING ELSE — `created_by`, `created_date` and
        // `last_modified_by` exist as real columns (PostgreSqlStorageAdapter.AuthorCols reads them,
        // the INSERT writes them) but no query projects them. So on PG every node this handler saw
        // arrived with CreatedBy null and CreatedDate default, the create path filled the blanks
        // with "now, by the caller", and a MOVE — copy + delete of the source — destroyed the real
        // authorship of the whole subtree with nothing left to recover it from (issue #3263).
        //
        // Re-creating a node is a lifecycle operation, so it reads the node from STORAGE, exactly
        // as the move's delete leg enumerates from storage rather than the catalog (#839). The
        // query stays in charge of WHICH nodes; storage is in charge of WHAT they are.
        //
        // 🚨 DefaultIfEmpty, not just Take(1): an adapter whose Read COMPLETES EMPTY for a path it
        // cannot serve would otherwise end this node's sequence without an emission — the copy
        // would produce no root, post no response, and the move that awaits it would sit out the
        // hub's request timeout.
        //
        // 🚨 And the empty case is NOT the same question for the two operations. For a plain copy
        // the stamps are cleared anyway, so falling back to the projection loses nothing and keeps
        // a copy possible on a store that cannot answer a point read. For a PRESERVING copy the
        // projection is precisely the thing that destroyed the authorship, so falling back to it
        // would re-open this bug behind the fix — quietly, on exactly the store that cannot answer.
        // It REFUSES instead, and because the delete leg only runs after the copy succeeds, a
        // refused read leaves the source and its stamps untouched rather than moving them away.
        IObservable<MeshNode> ProjectionFallback(MeshNode projected) =>
            copyRequest.PreserveAuthorship
                ? Observable.Throw<MeshNode>(new InvalidOperationException(
                    $"Authoritative read of '{projected.Path}' returned nothing — refusing to relocate it "
                    + "from a query projection, which does not carry createdBy/createdDate/lastModifiedBy."))
                : Observable.Return(projected);

        IObservable<MeshNode> Authoritative(MeshNode projected) =>
            persistence is null
                ? ProjectionFallback(projected)
                : persistence.Read(projected.Path, hub.JsonSerializerOptions)
                    .Take(1)
                    .DefaultIfEmpty()
                    .SelectMany(stored => stored is not null
                        ? Observable.Return(stored)
                        : ProjectionFallback(projected));

        // 🚨 PRESERVED AUTHORSHIP IS NOT FREE FOR THE ASKING. CopyNodeRequest is a wire message, so
        // the flag is caller-settable, and a node whose CreatedBy names someone else is not inert:
        // AccessContextScope.FromNode impersonates exactly that identity, so an unguarded flag would
        // let anyone who can read a node mint one, in a place they control, that owner-scoped work
        // then runs AS its author.
        //
        // The flag exists for one operation, so it is gated on that operation's own entitlement
        // (MoveEntitlement): the delete demand on the source — Update or Delete for ordinary
        // content (policy delete-suffices-for-content) — and, into another partition, Delete
        // itself, which is what MoveNodePermissionAttribute requires of a mover. A caller who
        // holds it could have MOVED the node and preserved the
        // stamps that way, so the flag grants nothing the platform did not already grant them; a
        // caller who does not is refused. UNDETERMINED is a refusal too, reported as unavailability
        // rather than as a denial (#974/#2742) — a fold that reached no answer must never read as
        // one, in either direction.
        // 🚨 A refusal names the REQUESTED SOURCE only, never the carried node that failed and never
        // that node's undetermined reason, so it cannot disclose anything about a node beyond the one
        // the caller named. The operator's log carries the detail.
        (LocalizableText Message, bool Undetermined) AuthorshipRefusalFor(string failedPath, PermissionCheckOutcome outcome)
        {
            logger.LogWarning(
                "[CopyNode] preserveAuthorship {Source} -> {Target}: '{Carried}' may not carry its authorship ({Outcome})",
                sourcePath, targetPath, failedPath, outcome.UndeterminedReason ?? "denied");
            return outcome.IsUndetermined
                ? (LocalizableText.Keyed(
                    $"Cannot determine now whether '{sourcePath}' may be relocated with its authorship. "
                    + "Nothing was copied; the copy may be retried.",
                    CopyAuthorshipUndeterminedKey,
                    ("source", sourcePath)), true)
                : (LocalizableText.Keyed(
                    $"Preserving authorship on a copy of '{sourcePath}' requires the right to delete "
                    + "everything it carries and, outside its own partition, Delete on it — the same "
                    + "entitlement a move of it with its authorship requires.",
                    CopyAuthorshipRefusedKey,
                    ("source", sourcePath)), false);
        }

        // The ROOT, up front — before the inventory is even read.
        IObservable<(LocalizableText Message, bool Undetermined)?> AuthorshipPreservationRefusal() =>
            !copyRequest.PreserveAuthorship
                ? Observable.Return<(LocalizableText, bool)?>(null)
                : MoveEntitlement(hub, sourcePath, targetPath, callerAccessContext)
                    .Select(outcome => outcome.IsGranted
                        ? ((LocalizableText, bool)?)null
                        : AuthorshipRefusalFor(sourcePath, outcome));

        // Every other carried node — asked over the exact selection the copy is about to write (see the
        // create stage). Emits the first refusal, or null. An undetermined answer is a refusal too.
        IObservable<(LocalizableText Message, bool Undetermined)?> CarriedAuthorshipRefusal(IEnumerable<string> carried) =>
            carried
                .Select(p => MoveEntitlement(hub, p, targetPath + p[sourcePath.Length..], callerAccessContext)
                    .Select(outcome => (Path: p, Outcome: outcome)))
                .ToObservable()
                // Stack-safe bounded fan-out — a bare Merge(n) recurses per queued inner that
                // completes synchronously (a warm permission cache), see MergeBoundedRatchetGuard.
                .MergeBounded(8)
                .Where(r => !r.Outcome.IsGranted)
                .Select(r => ((LocalizableText, bool)?)AuthorshipRefusalFor(r.Path, r.Outcome))
                .Take(1)
                .DefaultIfEmpty(null);

        // 🚨 EVERY path storage holds under the source — the AUTHORITATIVE inventory, and the SAME
        // enumeration the move's delete leg is planned from (IStorageAdapter.ListDescendantPaths,
        // "a native prefix enumeration across every table of the partition"). Two things are read
        // off it below: WHICH satellite containers exist (the content query cannot tell us — see
        // SatellitesUnder), and, under RequireComplete, whether this copy is about to leave
        // something behind that the delete leg would then destroy (issue #3272).
        IObservable<IReadOnlyCollection<string>> StoredSubtreePaths() =>
            persistence is null || !(copyRequest.IncludeSatellites || copyRequest.RequireComplete)
                ? Observable.Return<IReadOnlyCollection<string>>(Array.Empty<string>())
                // Null-persistence is only reachable here for a NON-RequireComplete copy — the
                // refusal above already ended the other case.
                : persistence.ListDescendantPaths(sourcePath)
                    .Take(1)
                    .Timeout(TimeSpan.FromSeconds(15));

        // 🚨 THE SUBTREE QUERY RETURNS NO METADATA SATELLITES, ON ANY BACKEND — which is why this
        // exists. A content query resolves to ONE storage table: on Postgres from the query path's
        // satellite segment (PostgreSqlPartitionedMeshQuery.NeedsFanOut → ResolveTable), and in the
        // in-repo StorageAdapterMeshQueryProvider from the same signal
        // (IsSatelliteTargetedQuery → IsExcludedFromResults, which mirrors PG's table separation so
        // the two agree). `path:{main} scope:subtree` is a mesh_nodes read, so a _Comment/_Thread/
        // _Access row is not in it. The delete leg meanwhile enumerates STORAGE, which holds every
        // table — so a move copied none of them and deleted all of them, and reported success.
        //
        // 🚨 The cure is NOT to enumerate the copy from storage as well: the query is the read that
        // ROW-LEVEL SECURITY filters, and copying straight out of the store would let a caller
        // duplicate rows they cannot read into a location they control. Storage says only WHICH
        // CONTAINERS EXIST (a path set, never content); each container is then READ BACK THROUGH THE
        // SAME RLS-FILTERED QUERY, in the one shape every backend resolves to the satellite table:
        // `path:{owner}/_Segment scope:subtree`. Containers are the unit rather than individual
        // satellites so the sweep is one query per container that actually exists — typically none
        // — instead of one per satellite row; `scope:subtree` from the container carries nesting
        // stored in the same table (a _Thread's _ThreadMessage children) with it, and a nested
        // satellite stored in another table gets its own container (StorageContainerOf).
        IObservable<IReadOnlyList<MeshNode>> SatellitesUnder(
            IReadOnlyCollection<string> storedPaths,
            ImmutableHashSet<string> owners,
            ImmutableHashSet<string> alreadyCarried)
        {
            if (!copyRequest.IncludeSatellites)
                return Observable.Return<IReadOnlyList<MeshNode>>(Array.Empty<MeshNode>());
            // 🚨 StorageContainerOf, not SatelliteContainerOf: each container query is answered from
            // ONE table, so a satellite nested under another one but stored in its own table (a
            // transcript's _DocumentPart rows under a _Thread) needs a container that resolves to
            // ITS table — through the first container it was never read, and the completeness
            // guard below refused every move of a node with an indexed chat transcript.
            var containers = storedPaths
                .Select(SatelliteTableMapping.StorageContainerOf)
                .Where(c => !string.IsNullOrEmpty(c))
                .Select(c => c!)
                // Only containers hanging off a main node this copy is actually carrying — so
                // IncludeDescendants=false keeps the root's satellites and not a child's, and a
                // main node the caller may not read never has its satellites swept in behind it.
                .Where(c => owners.Contains(SatelliteTableMapping.OwnerOfSatellitePath(c)))
                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            if (containers.IsEmpty)
                return Observable.Return<IReadOnlyList<MeshNode>>(Array.Empty<MeshNode>());
            logger.LogDebug("[CopyNode] sweeping {Count} satellite container(s) under {Source}",
                containers.Count, sourcePath);
            return containers
                .ToObservable()
                // No .Catch here on purpose: a container query that fails must FAIL THE COPY, so the
                // move's delete leg never runs. Swallowing it would rebuild the very defect this
                // sweep exists to close, one level down.
                .SelectMany(container => QueryUnderCaller($"path:{QueryParser.PathLiteral(container)} scope:subtree")
                    .Take(1)
                    .Timeout(TimeSpan.FromSeconds(15))
                    .SelectMany(change => copyRequest.RequireComplete
                        && (change.SnapshotIncomplete || change.SilentProviders is { Count: > 0 })
                            ? Observable.Throw<MeshNode>(new InvalidOperationException(
                                $"{CopyNodeRequest.IncompleteCopyRefusal} the query of satellite container '{container}' returned an incomplete snapshot."))
                            : change.Items.ToObservable()))
                .Where(n => n is not null && !alreadyCarried.Contains(n.Path))
                .Distinct(n => n.Path, StringComparer.OrdinalIgnoreCase)
                .ToList()
                .Select(list => (IReadOnlyList<MeshNode>)list);
        }

        // A copy failure this process authored, carried with its catalog key so a viewer reads it
        // in their own language (the response's Log), while Error stays the English a log greps.
        CopyNodeResponse CopyFail(LocalizableText text, NodeCopyRejectionReason reason) =>
            new((MeshNode?)null)
            {
                Error = text.English,
                RejectionReason = reason,
                Log = NodeCreationFailure.Transcript("NodeCopy", text, sourcePath),
            };

        // The source is absent from the caller's subtree query, and the query is eventually
        // consistent — its negative is no answer about EXISTENCE (#5856). Decided in an order that
        // discloses nothing to a caller who may not read the source:
        //   1. the caller's Read on the source (skipped only for the platform). DENIED ⇒ "not
        //      found", whether or not it exists — denied and deleted stay indistinguishable.
        //      UNDETERMINED ⇒ an availability failure, again whether or not it exists, so the answer
        //      carries no existence signal either.
        //   2. only for a caller who may read it: storage. Absent ⇒ SourceNotFound. Stored ⇒ the
        //      query has not caught up — an availability failure, retryable, never "not found".
        IObservable<(MeshNode Root, int Desc, int Sat)> SourceMissingVerdict()
        {
            EnterCopyStage("source-existence");
            var viewer = callerAccessContext?.ObjectId;
            var notFound = CopyFail(
                LocalizableText.Keyed($"Source node not found at path: {sourcePath}",
                    CopySourceNotFoundKey, ("path", sourcePath)),
                NodeCopyRejectionReason.SourceNotFound);
            var access = RequestIdentity.IsPlatform(viewer)
                ? Observable.Return(PermissionCheckOutcome.FromVerdict(true))
                : hub.CheckPermissionOutcome(sourcePath, viewer ?? "", Permission.Read)
                    .TakeDecisionOutsideGate();
            return access
                .SelectMany(outcome =>
                {
                    if (outcome.IsUndetermined)
                        return Observable.Return(CopyFail(
                            LocalizableText.Keyed(
                                $"{CopyUnavailablePrefix} whether the caller may read '{sourcePath}' could not be "
                                + $"established ({outcome.UndeterminedReason}). Nothing was copied; the copy may be retried.",
                                CopySourceUndeterminedKey,
                                ("path", sourcePath), ("reason", outcome.UndeterminedReason ?? "")),
                            NodeCopyRejectionReason.Unknown));
                    if (!outcome.IsGranted || persistence is null)
                        return Observable.Return(notFound);
                    return persistence.Read(sourcePath, hub.JsonSerializerOptions)
                        .Take(1)
                        .DefaultIfEmpty(null)
                        .Select(stored => stored is null
                            ? notFound
                            : CopyFail(
                                LocalizableText.Keyed(
                                    $"{CopyUnavailablePrefix} '{sourcePath}' is stored, but the subtree query under "
                                    + "the caller did not return it yet. Nothing was copied; the copy may be retried.",
                                    CopySourceNotIndexedKey, ("path", sourcePath)),
                                NodeCopyRejectionReason.Unknown));
                })
                .SelectMany(response =>
                {
                    hub.Post(response, o => o.ResponseFor(request));
                    return Observable.Empty<(MeshNode Root, int Desc, int Sat)>();
                });
        }

        logger.LogDebug("[CopyNode] start source={Source} target={Target} (descendants={Desc} satellites={Sat} preserveAuthorship={Preserve} requireComplete={Complete})",
            sourcePath, targetPath, copyRequest.IncludeDescendants, copyRequest.IncludeSatellites,
            copyRequest.PreserveAuthorship, copyRequest.RequireComplete);

        // Subtree query covers source + descendants (satellites come from the sweep above).
        // Query's first emission is the initial result set; we Take(1) and project each
        // node into a CreateNode call at the new target path.
        AuthorshipPreservationRefusal()
            .SelectMany(refusal =>
            {
                if (refusal is { } denied)
                {
                    logger.LogWarning("[CopyNode] REFUSED preserveAuthorship {Source} -> {Target}: {Reason}",
                        sourcePath, targetPath, denied.Message.English);
                    hub.Post(CopyNodeResponse.Fail(denied.Message.English,
                            denied.Undetermined
                                ? NodeCopyRejectionReason.Unknown
                                : NodeCopyRejectionReason.Unauthorized)
                            with { Log = NodeCreationFailure.Transcript("NodeCopy", denied.Message, sourcePath) },
                        o => o.ResponseFor(request));
                    return Observable.Empty<(MeshNode Root, int Desc, int Sat)>();
                }

                EnterCopyStage("stored-inventory");
                return StoredSubtreePaths().SelectMany(storedPaths =>
                    // 🚨 The path is a quoted LITERAL (#7542): spliced bare, a space in it split the
                    // term — `path:P/Lic Rubin` read as the filter `path:P/Lic` plus the free-text
                    // word `Rubin` — so the query never returned a source storage still listed, and
                    // every move of a node with a space in its path refused deterministically.
                    QueryUnderCaller($"path:{QueryParser.PathLiteral(sourcePath)} scope:subtree")
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(15))
            .DefaultIfEmpty()
            .SelectMany(change =>
            {
                if (change is null || change.SnapshotIncomplete || change.SilentProviders is { Count: > 0 })
                    return Observable.Throw<(MeshNode Root, int Desc, int Sat)>(new InvalidOperationException(
                        $"{CopyNodeRequest.IncompleteCopyRefusal} the source query for '{sourcePath}' returned no complete snapshot."));

                var nodes = change.Items;
                logger.LogDebug("[CopyNode] subtree returned {Count} nodes", nodes.Count);
                var sourceNode = nodes.FirstOrDefault(n =>
                    string.Equals(n.Path, sourcePath, StringComparison.Ordinal));
                if (sourceNode == null)
                    // 🚨 The QUERY decides which paths the caller may copy; it does NOT decide that
                    // the source is absent (#5856). A query's negative is eventually consistent, and
                    // "not found" for a record storage holds sent the move's caller off believing
                    // its source was gone. Existence is decided by storage — see SourceMissingVerdict.
                    return SourceMissingVerdict();

                // Filter subtree by include flags (descendants vs satellites). A backend that DOES
                // return satellite rows here (they are all one store in memory) keeps working — the
                // sweep below de-duplicates against what this already carries.
                var others = nodes
                    .Where(n => !string.Equals(n.Path, sourcePath, StringComparison.Ordinal))
                    .Where(n =>
                    {
                        var isSatellite = !string.Equals(n.MainNode, n.Path, StringComparison.Ordinal);
                        return isSatellite ? copyRequest.IncludeSatellites : copyRequest.IncludeDescendants;
                    })
                    .ToList();

                var mainPaths = others
                    .Where(n => string.Equals(n.MainNode, n.Path, StringComparison.Ordinal))
                    .Select(n => n.Path)
                    .Append(sourcePath)
                    .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
                var carriedByQuery = others
                    .Select(n => n.Path)
                    .Append(sourcePath)
                    .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

                EnterCopyStage("satellite-sweep");
                return SatellitesUnder(storedPaths, mainPaths, carriedByQuery)
                    .SelectMany(satellites =>
                    {
                        EnterCopyStage("create");
                        createStarted = true;
                        var toCopy = others.Concat(satellites).ToList();
                        var descCount = toCopy.Count(n =>
                            string.Equals(n.MainNode, n.Path, StringComparison.Ordinal));
                        var satCount = toCopy.Count - descCount;
                        copyProgress.Planned(toCopy.Count + 1);

                        // 🚨 The refusal (#3272). A MOVE deletes the source, so a copy that carries
                        // less than everything storage holds is silent data loss the moment the
                        // delete leg runs. Assert coverage BEFORE creating anything: nothing is
                        // written at the target, nothing is removed at the source, and the caller
                        // is told which paths could not be carried. A plain copy never sets this —
                        // it deletes nothing, so carrying less loses nothing.
                        if (copyRequest.RequireComplete)
                        {
                            var carried = toCopy.Select(n => n.Path)
                                .Append(sourcePath)
                                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
                            var orphaned = storedPaths
                                .Where(p => !string.IsNullOrEmpty(p) && !carried.Contains(p))
                                .OrderBy(p => p, StringComparer.Ordinal)
                                .ToImmutableList();
                            if (!orphaned.IsEmpty)
                            {
                                var named = string.Join(", ", orphaned.Take(10));
                                logger.LogError(
                                    "[CopyNode] refusing {Source} -> {Target}: {Count} path(s) would be left behind: {Paths}",
                                    sourcePath, targetPath, orphaned.Count, named);
                                hub.Post(CopyNodeResponse.Fail(
                                        $"{CopyNodeRequest.IncompleteCopyRefusal} {orphaned.Count} "
                                        + $"node(s) stored under {sourcePath}: {named}"
                                        + (orphaned.Count > 10 ? ", …" : ""),
                                        NodeCopyRejectionReason.ValidationFailed),
                                    o => o.ResponseFor(request));
                                return Observable.Empty<(MeshNode Root, int Desc, int Sat)>();
                            }
                        }

                        // 🚨 EVERY CARRIED NODE MAY CARRY ITS AUTHORSHIP — asked of the EXACT selection the
                        // creates below write (toCopy: the secured subtree query's rows plus the satellite
                        // sweep), before the first of them. A preserving create the entitlement does not
                        // cover is re-stamped for the requester, so one such node would leave the copy half
                        // re-authored, and a move would then delete the originals and could no longer
                        // recognise its own half-landed copy on a retry. The root was asked up front.
                        if (copyRequest.PreserveAuthorship && toCopy.Count > 0)
                            return CarriedAuthorshipRefusal(toCopy.Select(n => n.Path))
                                .SelectMany(refusal =>
                                {
                                    if (refusal is not { } denied)
                                        return CreateAll();
                                    logger.LogWarning("[CopyNode] REFUSED preserveAuthorship {Source} -> {Target}: {Reason}",
                                        sourcePath, targetPath, denied.Message.English);
                                    hub.Post(CopyNodeResponse.Fail(denied.Message.English,
                                                denied.Undetermined
                                                    ? NodeCopyRejectionReason.Unknown
                                                    : NodeCopyRejectionReason.Unauthorized)
                                            with { Log = NodeCreationFailure.Transcript("NodeCopy", denied.Message, sourcePath) },
                                        o => o.ResponseFor(request));
                                    return Observable.Empty<(MeshNode Root, int Desc, int Sat)>();
                                });
                        return CreateAll();

                        // Create root, then create all children in parallel via Merge — Move
                        // semantics require all inserts to complete before the source is deleted.
                        // Every create runs under the caller's identity (CreateUnderCaller) so the
                        // routed per-descendant CreateNodeRequest carries a valid AccessContext
                        // across the scheduler hop.
                        //
                        // 🚨 Authoritative(...) on EVERY node, satellites included (#3263): a query
                        // row is a PROJECTION and does not carry created_by/created_date/
                        // last_modified_by on Postgres, so a preserving copy that re-created from it
                        // would rewrite the authorship it exists to keep. The satellites the sweep
                        // found arrived through the same query surface, so they go through the same
                        // storage read.
                        IObservable<(MeshNode Root, int Desc, int Sat)> CreateAll() => Authoritative(sourceNode)
                            .SelectMany(CreateRetargeted)
                            .SelectMany(rootCreated =>
                            {
                                if (toCopy.Count == 0)
                                    return Observable.Return<(MeshNode Root, int Desc, int Sat)>((rootCreated, descCount, satCount));
                                // 🚨 Every create runs to ITS OWN verdict before the copy answers —
                                // a failure is collected, never allowed to cut the rest off (#6951).
                                // Cutting them off unsubscribed creates whose requests were already
                                // posted, so they could still land AFTER the copy had reported what it
                                // wrote, and a caller undoing the copy would leave them behind.
                                return toCopy.ToObservable()
                                    .SelectMany(node => Authoritative(node)
                                        .SelectMany(CreateRetargeted)
                                        .Select(_ => (Exception?)null)
                                        .Catch((Exception ex) => Observable.Return<Exception?>(ex)))
                                    .ToList()
                                    .SelectMany(outcomes => outcomes.FirstOrDefault(e => e is not null) is { } firstFailure
                                        ? Observable.Throw<(MeshNode Root, int Desc, int Sat)>(firstFailure)
                                        : Observable.Return<(MeshNode Root, int Desc, int Sat)>((rootCreated, descCount, satCount)));
                            });
                    });
            }));
            })
            .Take(1)
            .Timeout(copyDeadline, copyProgress.StalledVerdict<(MeshNode Root, int Desc, int Sat)>())
            .Finally(CloseCopyCreates)
            .Subscribe(
                t =>
                {
                    hub.Post(CopyNodeResponse.Ok(t.Root, t.Desc, t.Sat), o => o.ResponseFor(request));
                    logger.LogInformation("Copied {Source} -> {Target} (descendants={Desc}, satellites={Sat})",
                        sourcePath, targetPath, t.Desc, t.Sat);
                },
                ex =>
                {
                    if (ex is LifecycleVerdictStalledException stalled)
                    {
                        logger.LogError(ex, "[CopyNode] {Source} -> {Target} reached no verdict within {Budget}s — stalled at stage {Stage}",
                            sourcePath, targetPath, copyBudget.TotalSeconds, stalled.Stage);
                        hub.Post(CopyFail(
                                LocalizableText.Keyed($"{CopyUnavailablePrefix} {stalled.Message}", CopyStalledKey,
                                    ("path", $"{sourcePath} -> {targetPath}"), ("stage", stalled.Stage),
                                    ("seconds", stalled.BudgetSeconds)),
                                NodeCopyRejectionReason.Unknown)
                            with
                            {
                                Written = Volatile.Read(ref written),
                                WrittenUnsettled = Volatile.Read(ref createStarted) || Volatile.Read(ref unsettled),
                            },
                            o => o.ResponseFor(request));
                        return;
                    }
                    var msg = ex.Message ?? "Unknown error";
                    var reason = CopyReasonForFailure(ex, msg);
                    // 🚨 A TAKEN TARGET IS THE CALLER'S ANSWER, NOT A FAULT (#8073). A create refused
                    // with a TYPED NodeAlreadyExists is a deterministic refusal — the reply below names
                    // it, nothing was written at the target, nothing was removed at the source — exactly
                    // as a plain CreateNodeRequest onto an occupied path, which logs nothing at all. An
                    // Error line with a stack for it was filed as an incident every time a user or an
                    // agent moved a file onto a name that was already taken. Only the TYPED verdict
                    // qualifies: a fault whose message merely contains "already exists" (a storage error,
                    // say) still lands at Error with its stack below.
                    //
                    // 🚨 The same holds for a create a VALIDATOR refused by name (#8126): a Space moved
                    // under another node meets the partition-ownership guard ("a 'Space' owns its
                    // partition, so it must be created at the top level"), typed InvalidPath. It is a
                    // deterministic verdict on the request — every retry meets it again, nothing was
                    // written, the reply names it in the caller's language — not a fault of the mesh.
                    // A check that could not be ESTABLISHED arrives typed Unavailable (#1446) and stays
                    // at Error, as does every untyped failure.
                    if (IsTypedCreateRefusal(ex))
                        logger.LogWarning("[CopyNode] {Source} -> {Target} refused: {Error}",
                            sourcePath, targetPath, msg);
                    else
                        logger.LogError(ex, "Copy {Source} -> {Target} failed", sourcePath, targetPath);
                    hub.Post(CopyNodeResponse.Fail(msg, reason)
                            with
                            {
                                Written = Volatile.Read(ref written),
                                WrittenUnsettled = Volatile.Read(ref unsettled),
                            },
                        o => o.ResponseFor(request));
                });

        return request.Processed();
    }

    /// <summary>
    /// The namespace a path lives in — everything before its last segment, or the path itself when
    /// it has none. Deliberately the SAME computation
    /// <see cref="MoveNodePermissionAttribute"/> uses to decide which namespace a move must hold
    /// Delete on, because the copy handler's preserve-authorship gate asks that same question and
    /// the two answers must not be able to drift apart.
    /// </summary>
    private static string NamespaceOf(string path)
    {
        var lastSlash = path.LastIndexOf('/');
        return lastSlash > 0 ? path[..lastSlash] : path;
    }

    /// <summary>
    /// Builds a new MeshNode by relocating <paramref name="node"/> from <paramref name="oldRoot"/>
    /// to <paramref name="newRoot"/>. Path is derived from Namespace + Id; MainNode is rewritten
    /// when it pointed inside the old subtree.
    ///
    /// <para>🚨 <paramref name="preserveAuthorship"/> decides the four stamps, and it is the ONLY
    /// thing that decides them — the create at the target keeps whatever this method leaves set
    /// (<c>CreatedDate == default ? now : …</c>) and fills in whatever it clears.</para>
    /// <list type="bullet">
    /// <item><b>A MOVE preserves them.</b> The node at the target IS the node that was at the
    /// source. <c>CreatedDate</c> and <c>CreatedBy</c> are documented on <see cref="MeshNode"/> as
    /// "set once at creation time; never updated thereafter" / "never changed", and
    /// <c>LastModified</c>/<c>LastModifiedBy</c> answer "who last wrote this content" — a
    /// relocation writes no content. This method used to stamp <c>LastModified = UtcNow</c>
    /// unconditionally, which is half of issue #3263; the other half is the projection the copy
    /// used to read its nodes from (see <c>Authoritative</c> in
    /// <see cref="HandleCopyNodeRequest"/>). A move that should be recorded belongs in the
    /// activity log, not on top of who wrote the thing.</item>
    /// <item><b>A COPY clears them</b> so the create path stamps the copier and the moment of the
    /// copy. Clearing is deliberate: inheriting the original's <c>CreatedBy</c> would hand the
    /// copy an owner who never touched it, and <c>AccessContextScope</c> impersonates exactly that
    /// identity. It also makes a copy's stamps identical on every backend instead of depending on
    /// which fields the store's query happens to project.</item>
    /// </list>
    /// </summary>
    private static MeshNode RetargetNode(MeshNode node, string oldRoot, string newRoot, bool preserveAuthorship)
    {
        var newPath = string.Equals(node.Path, oldRoot, StringComparison.Ordinal)
            ? newRoot
            : node.Path.StartsWith(oldRoot + "/", StringComparison.Ordinal)
                ? newRoot + node.Path[oldRoot.Length..]
                : node.Path;
        var segs = newPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var ns = segs.Length > 1 ? string.Join("/", segs.Take(segs.Length - 1)) : "";
        var id = segs[^1];
        var newMainNode = string.Equals(node.MainNode, oldRoot, StringComparison.Ordinal)
            ? newRoot
            : node.MainNode.StartsWith(oldRoot + "/", StringComparison.Ordinal)
                ? newRoot + node.MainNode[oldRoot.Length..]
                : node.MainNode;
        var relocated = node with
        {
            Id = id,
            Namespace = ns,
            MainNode = newMainNode,
        };
        return preserveAuthorship
            ? relocated
            : relocated with
            {
                CreatedDate = default,
                CreatedBy = null,
                LastModified = default,
                LastModifiedBy = null,
            };
    }

    /// <summary>
    /// Whether a create surface's exception is the typed <see cref="NodeCreationRejectionReason.NodeAlreadyExists"/>
    /// refusal (<see cref="NodeCreationFailure.ToException(CreateNodeResponse,string)"/> stamps it on
    /// <see cref="Exception.Data"/>) — never read off the wording.
    /// </summary>
    private static bool IsNodeAlreadyExists(Exception ex) =>
        ex.Data[NodeCreationFailure.RejectionReasonKey] is NodeCreationRejectionReason.NodeAlreadyExists;

    /// <summary>
    /// Whether a per-node create failed with a TYPED refusal of the request itself — the target is
    /// taken (<see cref="NodeCreationRejectionReason.NodeAlreadyExists"/>), a validator refused it
    /// (<see cref="NodeCreationRejectionReason.ValidationFailed"/>), or its path cannot hold that node
    /// (<see cref="NodeCreationRejectionReason.InvalidPath"/>, e.g. a partition-owning type created
    /// below the top level, #8126). Each is a deterministic verdict the caller is answered with, so a
    /// copy logs it at Warning. <see cref="NodeCreationRejectionReason.Unavailable"/> (a check that
    /// could not be established), <see cref="NodeCreationRejectionReason.InvalidNodeType"/> (which a
    /// type that failed to compile also produces) and every untyped failure are NOT refusals of the
    /// request and stay at Error.
    /// </summary>
    private static bool IsTypedCreateRefusal(Exception ex) =>
        ex.Data[NodeCreationFailure.RejectionReasonKey] is NodeCreationRejectionReason.NodeAlreadyExists
            or NodeCreationRejectionReason.ValidationFailed
            or NodeCreationRejectionReason.InvalidPath;

    /// <summary>
    /// Whether <paramref name="existing"/> — what storage holds at a relocation's target — IS
    /// <paramref name="source"/> relocated there by an earlier preserving copy (#6310). Identity is
    /// decided by the stamps such a create copies verbatim from the stored source and that are never
    /// changed afterwards (<see cref="MeshNode.CreatedDate"/>, floored exactly as the create floors it,
    /// and <see cref="MeshNode.CreatedBy"/>), plus the <see cref="MeshNode.NodeType"/>. A source with no
    /// creation stamp has no identity to recognise, so it is never matched: the create at its target
    /// would have minted a fresh one.
    /// </summary>
    private static bool IsSameNodeRelocated(MeshNode source, MeshNode? existing) =>
        existing is not null
        && source.CreatedDate != default
        && string.Equals(existing.NodeType, source.NodeType, StringComparison.Ordinal)
        && string.Equals(existing.CreatedBy, source.CreatedBy, StringComparison.Ordinal)
        && MeshNode.StorageStable(existing.CreatedDate) == MeshNode.StorageStable(source.CreatedDate);

    /// <summary>Two stamps are the same instant as storage keeps them (floored as the create floors them); an unset stamp matches nothing.</summary>
    private static bool SameInstant(DateTimeOffset a, DateTimeOffset b) =>
        a != default && MeshNode.StorageStable(a) == MeshNode.StorageStable(b);

    /// <summary>
    /// A move refused BEFORE it wrote anything — the source cannot be deleted from where it is. An
    /// expected outcome (Warning, not Error) carrying the reason the response reports.
    /// </summary>
    private sealed class MoveRefusedException(string message, NodeMoveRejectionReason reason)
        : InvalidOperationException(message)
    {
        public NodeMoveRejectionReason Reason { get; } = reason;
    }

    /// <summary>
    /// A move that FAILED after it began to change storage — a case-only rename whose second leg
    /// failed (#6951) — carried with the reason the answer reports and a message saying where the
    /// subtree now is.
    /// </summary>
    private sealed class MoveFailedException(LocalizableText text, NodeMoveRejectionReason reason, ActivityLog? innerLog)
        : InvalidOperationException(text.English)
    {
        public NodeMoveRejectionReason Reason { get; } = reason;

        /// <summary>The answer, English plus catalog key — rendered in the viewer's language.</summary>
        public LocalizableText Text { get; } = text;

        /// <summary>The failed leg's own transcript (its localized refusal), carried onto the answer.</summary>
        public ActivityLog? InnerLog { get; } = innerLog;
    }

    /// <summary>
    /// A move's failure transcript: the failed leg's own lines (when it carried any) followed by the
    /// move's keyed answer — last, so a reader taking the tail reads the move's verdict.
    /// </summary>
    private static ActivityLog MoveTranscript(LocalizableText text, string path, ActivityLog? inner)
        => inner is null || inner.Messages.IsEmpty
            ? NodeCreationFailure.Transcript("NodeMove", text, path)
            : new ActivityLog("NodeMove")
                {
                    HubPath = path,
                    AffectedPaths = ImmutableList<string>.Empty.Add(path),
                }
                .Append(inner.Messages)
                .Append(text.ToLogMessage(LogLevel.Error))
                with
                {
                    End = DateTime.UtcNow,
                    Status = ActivityStatus.Failed,
                };

    /// <summary>
    /// The move reason a failed relocation leg carries: its own when it is one of the move's typed
    /// failures, <see cref="NodeMoveRejectionReason.Unknown"/> otherwise.
    /// </summary>
    private static NodeMoveRejectionReason MoveReasonOf(Exception failed) => failed switch
    {
        MoveRefusedException refused => refused.Reason,
        MoveCopyLegFailedException copyLeg => copyLeg.Reason,
        MoveFailedException moveFailed => moveFailed.Reason,
        _ => NodeMoveRejectionReason.Unknown,
    };

    /// <summary>
    /// A move whose COPY LEG answered with a failure — carried with the move reason it maps to, so the
    /// move reports the copy's own classification instead of re-deriving one from the wording (the
    /// substring test read "not found" in any message as <see cref="NodeMoveRejectionReason.SourceNotFound"/>,
    /// #5856).
    /// </summary>
    private sealed class MoveCopyLegFailedException(string message, NodeMoveRejectionReason reason, ActivityLog? log)
        : InvalidOperationException(message)
    {
        public NodeMoveRejectionReason Reason { get; } = reason;

        /// <summary>The copy's own transcript — its localized refusal — carried onto the move's answer.</summary>
        public ActivityLog? Log { get; } = log;

        /// <summary>What the failed copy wrote at its target (<see cref="CopyNodeResponse.Written"/>).</summary>
        public ImmutableList<string> Written { get; init; } = ImmutableList<string>.Empty;

        /// <summary>Whether that set may be incomplete (<see cref="CopyNodeResponse.WrittenUnsettled"/>).</summary>
        public bool WrittenUnsettled { get; init; }
    }

    // The stages of HandleMoveNodeRequest, named in a stalled verdict and stamped as MOVE_STAGE.
    /// <summary>
    /// The bound a move gives its copy leg (#9855): one rung inside what is LEFT of the move's own
    /// budget (<see cref="MeshOperationOptions.Nest"/>), so the copy's verdict can fire before the
    /// move's and a copy that lands leaves the delete leg at least the nesting reserve. Nothing left
    /// gives the smallest bound the ladder allows; the move's own deadline is then about to answer.
    /// </summary>
    /// <param name="options">The mesh operation budget ladder.</param>
    /// <param name="remaining">What is left of the move's budget when the copy starts.</param>
    /// <returns>A bound strictly inside <paramref name="remaining"/>.</returns>
    internal static TimeSpan MoveCopyLegBudget(MeshOperationOptions options, TimeSpan remaining)
        => remaining > TimeSpan.Zero ? options.Nest(remaining) : TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// The bound a copy runs under: the caller's, when it is positive and smaller than the configured
    /// one (#9855); otherwise the configured operation budget.
    /// </summary>
    /// <param name="requested">The caller's bound (<see cref="CopyNodeRequest.Budget"/>), if any.</param>
    /// <param name="configured">The configured operation budget.</param>
    /// <returns>The bound the copy's verdict deadline uses.</returns>
    internal static TimeSpan CopyBudget(TimeSpan? requested, TimeSpan configured)
        => requested is { } r && r > TimeSpan.Zero && r < configured ? r : configured;

    /// <summary>Renders a stage timeline as <c>stage at 0.0s, next at 1.2s</c>, invariantly.</summary>
    /// <param name="entered">The stages in the order they were entered.</param>
    /// <returns>The timeline text.</returns>
    internal static string DescribeTimeline(IReadOnlyList<(string Stage, TimeSpan At)> entered)
        => string.Join(", ", entered.Select(e => FormattableString.Invariant($"{e.Stage} at {e.At.TotalSeconds:0.0}s")));

    private const string MoveStagePreflight = "delete-preflight";
    private const string MoveStageCopy = "copy";
    private const string MoveStageDeleteSource = "delete-source";

    /// <summary>
    /// The copy reason a failed copy maps to. A per-node create carries its OWN typed verdict
    /// (<see cref="NodeCreationFailure.RejectionReasonKey"/>, stamped by
    /// <see cref="NodeCreationFailure.ToException(CreateNodeResponse,string)"/>), and that verdict wins:
    /// reading the wording alone filed a create a validator REFUSED as <see cref="NodeCopyRejectionReason.Unknown"/>,
    /// so a move's caller could not tell a deterministic refusal — which every retry meets again — from a
    /// failure worth retrying (#6952: the feedback hand-over retried one refused relocation on every
    /// activation). The wording is the fallback for a failure that carries no typed verdict.
    /// </summary>
    private static NodeCopyRejectionReason CopyReasonForFailure(Exception ex, string message) =>
        IsNodeAlreadyExists(ex) ? NodeCopyRejectionReason.TargetAlreadyExists
        : ex.Data[NodeCreationFailure.RejectionReasonKey] is NodeCreationRejectionReason.ValidationFailed
            or NodeCreationRejectionReason.InvalidNodeType
            or NodeCreationRejectionReason.InvalidPath
            ? NodeCopyRejectionReason.ValidationFailed
        : message.Contains("already exists", StringComparison.OrdinalIgnoreCase)
            ? NodeCopyRejectionReason.TargetAlreadyExists
        : message.Contains("not found", StringComparison.OrdinalIgnoreCase)
            ? NodeCopyRejectionReason.SourceNotFound
            : NodeCopyRejectionReason.Unknown;

    /// <summary>
    /// The move reason a failed copy leg maps to. <see cref="NodeCopyRejectionReason.Unknown"/> is an
    /// availability failure exactly when the copy said so (<see cref="CopyUnavailablePrefix"/>).
    /// </summary>
    private static NodeMoveRejectionReason MoveReasonForCopy(CopyNodeResponse copy) => copy.RejectionReason switch
    {
        NodeCopyRejectionReason.SourceNotFound => NodeMoveRejectionReason.SourceNotFound,
        NodeCopyRejectionReason.TargetAlreadyExists => NodeMoveRejectionReason.TargetAlreadyExists,
        NodeCopyRejectionReason.ValidationFailed
            or NodeCopyRejectionReason.Unauthorized
            or NodeCopyRejectionReason.TargetNamespaceNotFound => NodeMoveRejectionReason.ValidationFailed,
        _ => copy.Error?.StartsWith(CopyUnavailablePrefix, StringComparison.Ordinal) == true
            ? NodeMoveRejectionReason.Unavailable
            : NodeMoveRejectionReason.Unknown,
    };

    /// <summary>
    /// 🚨 A lifecycle operation (create, copy, move) whose detached chain did not reach a verdict by
    /// its <see cref="MeshOperationOptions.Timeout"/> deadline — some leg went silent. Carries the
    /// STAGE that was running, so the verdict names where the silence was (#6149/#6105/#6107).
    /// A <see cref="TimeoutException"/> by type, so every generic classifier still reads it as a
    /// bound that fired; the handlers match it FIRST and answer it as an availability failure,
    /// never as a refusal.
    /// </summary>
    private sealed class LifecycleVerdictStalledException(string operation, string path, string stage, TimeSpan budget,
        string? timeline = null)
        : TimeoutException(FormattableString.Invariant(
            $"{operation} of '{path}' reached no verdict within {budget.TotalSeconds:0}s: it was still ")
            + $"waiting at stage '{stage}'. Nothing refused the request; whether the stage's own work "
            + "lands later is unknown, so read the target before retrying."
            + (string.IsNullOrEmpty(timeline) ? string.Empty : $" Stages entered (seconds after the request): {timeline}."))
    {
        /// <summary>Each stage entered, with when (#9855) — which leg spent the budget.</summary>
        public string? Timeline { get; } = timeline;

        /// <summary>The stage that was running when the deadline fired.</summary>
        public string Stage { get; } = stage;

        /// <summary>The budget, formatted once, invariantly, for a catalog argument.</summary>
        public string BudgetSeconds { get; } =
            budget.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reactive variant of the move-validator runner. Iterates validators sequentially
    /// via <c>Concat</c> (preserves short-circuit semantics — stops at the first failure),
    /// emits the first failure as a tuple or <c>null</c> if all pass.
    /// </summary>
    private static IObservable<(string? ErrorMessage, NodeMoveRejectionReason Reason)?> RunMoveValidatorsObs(
        IMessageHub hub,
        MeshNode node,
        MoveNodeRequest request)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Move,
            Node = node,
            Request = request,
            AccessContext = accessService?.Context ?? accessService?.CircuitContext
        };

        var validators = hub.ServiceProvider.GetServices<INodeValidator>();
        return validators
            .Where(v => v.SupportedOperations.Count == 0 || v.SupportedOperations.Contains(NodeOperation.Move))
            .Select(v => v.Validate(context))
            .Concat()
            .Where(result => !result.IsValid)
            .Select(result =>
            {
                var reason = result.Reason switch
                {
                    NodeRejectionReason.NodeNotFound => NodeMoveRejectionReason.SourceNotFound,
                    NodeRejectionReason.Unauthorized => NodeMoveRejectionReason.ValidationFailed,
                    NodeRejectionReason.Unavailable => NodeMoveRejectionReason.Unavailable,
                    _ => NodeMoveRejectionReason.ValidationFailed
                };
                return ((string?, NodeMoveRejectionReason)?)(result.ErrorMessage, reason);
            })
            .Take(1)
            .DefaultIfEmpty(null);
    }
}
