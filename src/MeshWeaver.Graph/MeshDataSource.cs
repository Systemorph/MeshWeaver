using System.Reactive;
﻿using System.Collections.Immutable;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using MeshWeaver.Json;
using MeshWeaver.Data;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Domain;
using MeshWeaver.Kernel;
using MeshWeaver.Mesh;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Graph.Security;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Services.LanguageServer;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MeshWeaver.Compiler;
namespace MeshWeaver.Graph;

/// <summary>
/// Extension methods for MeshDataSource configuration.
/// </summary>
public static class MeshDataSourceExtensions
{
    /// <summary>
    /// Declares this hub a <b>transient probe</b>: it applies a NodeType's configuration purely
    /// so its <see cref="MeshWeaver.Domain.ITypeRegistry"/> / <see cref="MeshDataSource.ContentType"/>
    /// can be read, and is disposed in the same breath. Such a hub gets the data context (which is
    /// what carries the type information) but NOT the per-node control plane —
    /// the own-node subscription, the persistence sampler, the compile / release-request / sources
    /// watchers.
    ///
    /// <para><b>Why this exists.</b> Those watchers are long-lived, self-healing machinery for a
    /// node that lives for months. Installing them on a hub that lives for microseconds is a pure
    /// mismatch: each one immediately opens mesh-node streams (spinning up a <c>sync/</c> sub-hub
    /// apiece) and then faults as the hub is torn down out from under it —
    /// <c>HubDisposingException: Hub … is shutting down — cannot create '/MeshNode'</c> — which the
    /// watchers report as a fault and retry. Measured on the AKS portals: ~22 error/warning log
    /// lines per probe, every one of them attributable to this teardown race and none of them
    /// actionable. Skipping the control plane removes the machinery that had nothing to do, so
    /// there is no fault to report and no <c>sync/</c> sub-hub to create.</para>
    ///
    /// <para>The probe still gets everything it reads: <c>WithContentType</c> registers into the
    /// hub's <c>TypeRegistry</c> from the data-source configuration (data-context build), the
    /// <c>GetDataRequest</c>/<c>SchemaReference</c> handler is a plain message handler, and
    /// <c>DataContext.DataSources</c> / <c>TypeSources</c> are built as usual.</para>
    ///
    /// <para>🚨 A probe hub must never be used to WRITE. With no own-node subscription and no
    /// persistence sampler it has no node identity and would not persist anything.</para>
    /// </summary>
    /// <param name="config">The hub configuration to mark.</param>
    /// <param name="startDataSources">FALSE only for a probe that reads nothing but the type
    /// registry (the schema validation/lookup probes): its data sources are configured but never
    /// started, so no sync/ stream can race the probe's immediate dispose (the CD-killing
    /// ProbeHubCostTest flake). Leave TRUE (default) for any probe that snapshots data — the
    /// model probe's reads depend on started sources.</param>
    public static MessageHubConfiguration AsTransientNodeProbe(
        this MessageHubConfiguration config, bool startDataSources = true)
        => config.Set(new TransientNodeProbe(startDataSources));

    /// <summary>
    /// Marker that records every <see cref="AddMeshDataSource(MessageHubConfiguration, Func{MeshDataSource, MeshDataSource})"/>
    /// call's configuration callback. Used to make AddMeshDataSource idempotent at the
    /// framework-registration level — handlers, init hooks, and the gate are registered
    /// exactly once — while still composing every caller's configuration into a SINGLE
    /// <see cref="MeshDataSource"/> at data-context build time.
    /// <para>
    /// Without this composition, the per-thread / per-node hub got TWO MeshDataSource
    /// instances (one from <c>ConfigureDefaultNodeHub</c>'s <c>AddDefaultLayoutAreas</c>
    /// → <c>AddMeshDataSource()</c>, one from the NodeType's HubConfiguration's
    /// <c>AddMeshDataSource(s =&gt; s.WithContentType&lt;T&gt;())</c>). DataContext
    /// dedupes by <c>ds.Id = Hub.Address.ToString()</c> keeping the LAST one, so
    /// <c>WithContentType&lt;T&gt;</c> from the NodeType layered onto a fresh
    /// data source whose <c>WithMeshNodes()</c> ran on a different in-memory
    /// <c>InstanceCollection</c> than every other framework consumer indexed against.
    /// Cross-emitter visibility broke; <c>GetDataRequest(MeshNodeReference)</c>
    /// returned <c>Data=null</c>.
    /// </para>
    /// </summary>
    private sealed record MeshDataSourceMarker
    {
        public ImmutableList<Func<MeshDataSource, MeshDataSource>> Configurations { get; init; } =
            ImmutableList<Func<MeshDataSource, MeshDataSource>>.Empty;
    }

    /// <summary>
    /// Adds a MeshDataSource to the data context, configured via the provided function.
    /// <para>
    /// <b>Idempotent</b>: subsequent calls compose their <paramref name="configuration"/>
    /// callback onto the <em>same</em> MeshDataSource produced at data-context build
    /// time. Framework registrations (handlers, init hooks, init gate, validator
    /// pipeline) happen exactly once on the first call. See
    /// <see cref="MeshDataSourceMarker"/> for the why.
    /// </para>
    /// MeshNodes are always included automatically (own node only, not children).
    /// DataReference(string.Empty) returns Content of the MeshNode, not the MeshNode itself.
    /// For NodeType nodes, SchemaReference returns the ContentType schema via subhub forwarding.
    /// </summary>
    public static MessageHubConfiguration AddMeshDataSource(
        this MessageHubConfiguration config,
        Func<MeshDataSource, MeshDataSource> configuration)
    {
        var existingMarker = config.Get<MeshDataSourceMarker>();
        if (existingMarker is not null)
        {
            // Subsequent call — append configuration; framework bits already registered.
            return config.Set(existingMarker with
            {
                Configurations = existingMarker.Configurations.Add(configuration)
            });
        }

        // First call — record marker, register everything ONCE. The AddData lambda
        // reads the FINAL marker at build time so all subsequently-appended
        // configuration callbacks compose into the single MeshDataSource.
        var marker = new MeshDataSourceMarker
        {
            Configurations = ImmutableList.Create(configuration)
        };
        return config
            .Set(marker)
            .AddData(data =>
            {
                data.Workspace.Hub.TypeRegistry.WithType(typeof(MeshNodeReference), nameof(MeshNodeReference));

                // Pull the FINAL marker from the live hub configuration — captures
                // every subsequent AddMeshDataSource call's appended configuration.
                var finalMarker = data.Workspace.Hub.Configuration.Get<MeshDataSourceMarker>()
                    ?? marker;

                var dataSource = new MeshDataSource(data.Workspace.Hub.Address.ToString(), data.Workspace)
                    .WithMeshNodes();
                foreach (var cfg in finalMarker.Configurations)
                    dataSource = cfg(dataSource);

                return data
                    .Configure(rm => rm
                        .ForReducedStream<InstanceCollection>(reduced => reduced
                            .AddWorkspaceReference<MeshNodeReference, MeshNode>(
                                (ci, r, initial) => ReduceToMeshNode(
                                    ci, r, initial, data.Workspace.Hub.JsonSerializerOptions)))
                        .ForReducedStream<MeshNode>(reduced => reduced
                            .AddPatchFunction(PatchMeshNode))
                        .AddWorkspaceReferenceStream<MeshNode>(
                            (workspace, reference, configuration) =>
                            {
                                if (reference is not MeshNodeReference meshRef) return null;

                                // MeshNodeReference(path) with a non-null Path that isn't this
                                // hub's own address — return the per-node remote stream from
                                // the workspace's cache (opens one on first call, returns the
                                // same instance thereafter — see Workspace._remoteStreamCache).
                                // Compare against Address.Path (segments only): ToString() on a
                                // hosted hub appends "~<host>" and would never match a caller-
                                // supplied path, so own-hub reads would incorrectly be routed
                                // remote.
                                if (meshRef.Path is { Length: > 0 } targetPath
                                    && !string.Equals(targetPath, workspace.Hub.Address.Path, StringComparison.Ordinal))
                                {
                                    // 🚨 Sanctioned plumbing: this reduce callback MUST return an
                                    // ISynchronizationStream<MeshNode>, which GetMeshNodeStream
                                    // (a MeshNodeStreamHandle / IObservable<MeshNode>) cannot
                                    // satisfy. Route through the internal unchecked overload; the
                                    // public GetRemoteStream<MeshNode> logs a discouraged-usage warning.
                                    return ((Workspace)workspace).GetRemoteStreamUnchecked<MeshNode, MeshNodeReference>(
                                        new Address(targetPath), new MeshNodeReference());
                                }

                                // MeshNodeReference() — own MeshNode. Reduce from the data
                                // source's PRIMARY EntityStore stream rather than the
                                // workspace's CollectionReference("MeshNode") stream. The
                                // workspace builds a separate cached reduced stream for
                                // CollectionReference, and writes via dsStream.Update on the
                                // primary EntityStore don't always propagate to that cached
                                // reduced stream's subscribers (the propagation bug behind
                                // ThreadSubmissionServer's watcher missing AppendUserInput
                                // updates and the cluster of delegation/streaming test
                                // failures). Reducing directly from the primary keeps both
                                // the watcher and any other own-MeshNodeReference subscriber
                                // pinned to the same stream that workspace.UpdateMeshNode
                                // writes through.
                                //
                                // Stamp the hub's own path on the MeshNodeReference so
                                // ReduceToMeshNode picks the NodeType MeshNode (matching
                                // n.Path == hub.Address.Path) rather than a sibling Release
                                // satellite that lives in the same InstanceCollection.
                                // Without this, FirstOrDefault was non-deterministic and
                                // GetCompilationPathRequest occasionally returned a Release
                                // MeshNode — fresh instance hubs ended up bound to the
                                // wrong assembly (V1 vs V2 in the recompile tests).
                                var ownDataSource = workspace.DataContext
                                    .GetDataSourceForType(typeof(MeshNode));
                                var primary = ownDataSource?.GetStreamForPartition(null);
                                // 🚨 ReduceShared, NOT Reduce — this InstanceCollection stream is a
                                // NAMELESS INTERMEDIATE that no caller owns. A plain Reduce builds a
                                // new one per call and registers it for disposal on `primary`, the
                                // data source's hub-lifetime stream — so every call permanently
                                // added a `sync/{id}` sub-hub (its own service scope, TypeRegistry
                                // and JsonSerializerOptions, ~140 KB). This factory runs uncached on
                                // every call that passes a `configuration`, i.e. once per inbound
                                // SubscribeRequest, so an unsubscribe reaped the subscription's own
                                // stream and left this intermediate behind forever: the residual
                                // measured in Systemorph/MeshWeaver#1324 after #1415 closed the
                                // eviction-parking retainer. Same defect as #1345 (an unmemoized
                                // Workspace.GetStream) one layer down at stream.Reduce.
                                //
                                // Sharing is safe here precisely because the intermediate is
                                // ownerless: nobody disposes it, and it carries no caller-specific
                                // configuration. The caller-specific half stays a fresh Reduce below.
                                var collectionStream = primary
                                    ?.ReduceShared<InstanceCollection>(new CollectionReference(nameof(MeshNode)));
                                var ownPathReference = string.IsNullOrEmpty(meshRef.Path)
                                    ? new MeshNodeReference(workspace.Hub.Address.Path)
                                    : meshRef;
                                return collectionStream
                                    ?.Reduce((WorkspaceReference<MeshNode>)ownPathReference, configuration);
                            }))
                    .WithDataSource(_ => dataSource)
                    .WithDefaultDataReference(workspace =>
                    {
                        var hubPath = workspace.Hub.Address.Path;
                        return workspace.GetStream<MeshNode>()
                            ?.Select(nodes => (object?)nodes?.FirstOrDefault(n => n.Path == hubPath))
                            ?? Observable.Return<object?>(null);
                    });
            })
            .WithServices(services => services
                .AddSingleton<OwnNodeCache>()
                // Which stored row this hub's copy was built on: every own save is conditional on it (#9133).
                .AddSingleton<OwnNodeStoreState>()
                // A MeshNode leaving this hub's workspace through a DataChangeRequest is a delete,
                // so it answers to the delete-validator chain too — not to RLS alone.
                .AddScoped<MeshWeaver.Data.Validation.IDataValidator, MeshWeaver.Graph.Security.MeshNodeDeletionDataValidator>()
                // …and a MeshNode ENTERING it is a create (a raw storage write), so it answers to the
                // create-validator chain — not to RLS alone.
                .AddScoped<MeshWeaver.Data.Validation.IDataValidator, MeshWeaver.Graph.Security.MeshNodeCreationDataValidator>())
            // A field the node's TYPE declares stamped (NodeTypeDefinition.StampedFields) is written by
            // this hub alone: a client write that would change one is refused here, naming it, before
            // the merge runs. Doc/Architecture/StampedFields.
            .AddStampedFieldGuard()
            // A client patch or synced write-back that RETYPES this node into a PartitionAccessPolicy
            // is judged for placement against the node this hub holds: the one write route that
            // reaches the owner without a validator chain. See PolicyPlacementValidator.
            .AddPolicyPlacementGuard()
            // InitializeHubRequest, HeartBeatEvent, ShutdownRequest, DisposeRequest,
            // and DeliveryFailure are bypassed by the framework — see MessageService.cs.
            .WithInitializationGate(MeshNodeExtensions.MeshNodeInitGateName, d => d.Message is CreateNodeRequest)
            // 🚨 REACTIVE init, NOT the synchronous overload. SyncBuildupActions run INSIDE
            // MessageHubConfiguration.Build, and SubscribeToOwnDeletion resolves the own-node
            // stream — which creates another hub (SynchronizationStream's ctor always calls
            // GetHostedHub(…, Always) for its sync sub-hub). So the synchronous overload makes hub
            // construction RE-ENTER hub construction: a second hub — and a second container build
            // — inside the first one's Build, before StartMessageProcessing. Running it as a
            // BuildupAction defers it to InitializeHubRequest, after Build has returned, where the
            // hub exists, its container is settled, and a disposal racing the construction has one
            // frame to finish instead of a tree. That is reason enough to keep the reactive form.
            //
            // ⚠️ Withdrawn: the claim that this nesting KILLED the process. This comment used to
            // say "the registry builder is not re-entrant, so the process died with an access
            // violation (SIGSEGV / exit=139)". That was read off a stack and never tested.
            // Measured 2026-08-18 on MeshWeaver.FutuRe.Test (59/59, exit=0, 23 s): 1,350 nested
            // Builds in one GREEN run, every one a sync/{clientId} hub built inside another hub's
            // Build. Nested construction is the framework's steady state, not a crash signature —
            // and in every #613 core dump the FAULTING thread is the background GC thread, with no
            // managed frames at all. See #613 and Doc/Architecture/DebuggingNativeCrashes.
            .WithInitialization(SubscribeToOwnDeletionInit)
            .WithNodeOperationHandlers()
            // Per-node-hub contract for resolving (assembly + HubConfiguration) of the
            // NodeType this hub is responsible for. Kept as a fallback for hubs / callers
            // that haven't migrated to the stream.Update path; the new slow path in
            // NodeTypeService.ResolveViaStream replaces this for the common case. Cheap
            // on non-NodeType nodes — they fall through to Success=false.
            .WithHandler<GetCompilationPathRequest>(NodeTypeContractHandler.Handle)
            .WithHandler<CreateReleaseRequest>(HandleCreateRelease)
            .WithHandler<RunTestsRequest>(HandleRunTests)
            // Compile-dispatch handler: InstallCompileWatcher posts
            // DispatchCompileTrigger when it observes Status=Pending. The
            // handler runs on this hub's ActionBlock — single-threaded, no
            // cross-scheduler ambiguity — and owns the Pending→Compiling
            // transition + activity dispatch. Routing the work through a
            // hub message instead of executing in the watcher's Subscribe
            // callback eliminates the deadlock where the callback fired on
            // the workspace emission thread and waited on a GetQuery
            // cold-cache (Acme TodoDataChangeWorkflowTest layout-area hang).
            .WithHandler<DispatchCompileTrigger>(NodeTypeCompilationHelpers.HandleDispatchCompile)
            // Persistence I/O handlers: MeshNodeTypeSource posts these instead of
            // calling IStorageAdapter directly from the workspace update pipeline.
            // Routing them through the hub's actor inbox serialises writes per node
            // and keeps the data source pure — no debounce buffer, no FlushOnDispose,
            // no IStorageAdapter dependency in the type source itself.
            .WithHandler<SaveMeshNodeRequest>(HandleSaveMeshNode)
            .WithHandler<DeleteMeshNodeRequest>(HandleDeleteMeshNode)
            // Post-load INodeValidator-Read hook for MeshNodeReference reads.
            .AddDeliveryPipeline(AddReadValidatorPipeline);
            // NOTE: a NodeType's schema is answered by its DataContext.SchemaProvider
            // (NodeTypeDataModelAreas.InstanceSchemaProvider, installed by AddNodeTypeView). The
            // GetDataRequest interceptor that used to live here answered only a bare SchemaReference
            // (never the `schema/…` unified path MCP and the GUI send), returned the delivery
            // unprocessed so the default handler answered NodeTypeDefinition FIRST, and subscribed a
            // 10 s own-node wait on every non-NodeType hub for every schema read.
    }

    /// <summary>
    /// Per-node hub handler for <see cref="SaveMeshNodeRequest"/>: writes the
    /// supplied <see cref="MeshNode"/> through <see cref="IStorageAdapter.Write"/>.
    /// Fire-and-forget Subscribe — the hub's inbox serialises requests so writes
    /// for the same path arrive in order; failures log and drop. Posted from
    /// <c>MeshNodeTypeSource.UpdateImpl</c> on every workspace change.
    /// </summary>
    private static IMessageDelivery HandleSaveMeshNode(
        IMessageHub hub, IMessageDelivery<SaveMeshNodeRequest> request)
    {
        // 🚨 ONLY THE HUB'S OWN POST IS A RAW WRITE. The persistence sampler and the deferred
        // re-post below post this to their own hub, and what they persist is state an already-
        // checked write produced. Any other sender — another hub, in-mesh code, a client whose
        // delivery an ingress forwarded — is asking for a node write, and gets the checked one.
        // This handler used to write whatever any sender named: no permission check, no
        // validator, and SignalR/gRPC forward any delivery to any address, so an anonymous
        // connection could overwrite any node. (A participant cannot pose as the self-post by
        // writing this hub's address as the sender: its delivery carries the ingress stamp, and the
        // type is [InfrastructureOnly], so the hub refuses it before this handler runs. The stamp
        // is checked here too, so the two layers do not lean on each other.)
        if (!IsOwnPersistencePost(hub, request))
            return ForwardSaveToCheckedWrite(hub, request);

        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (persistence is null)
            return request.Processed();

        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.SaveMeshNodeHandler");
        var node = request.Message.Node;
        // The instance the sampler marked as requested — reference identity is how a FAILED write
        // un-marks exactly that save (PendingOwnSave.MarkWriteFailed). Resolved here, on the hub's
        // inbox, because the write's terminal callback may run after the provider is disposed.
        var sampled = node;
        var pendingSave = hub.ServiceProvider.GetService<OwnNodeCache>()?.PendingSave;
        // Persist with Version >= 1 — JsonSerializerOptions has
        // DefaultIgnoreCondition=WhenWritingDefault, so Version=0 is omitted on
        // serialisation, which breaks downstream readers that rely on the field
        // for optimistic concurrency. Static-init writes of AddMeshNodes-
        // registered types hit this path with Version=0; bump to 1 here so the
        // persisted JSON always carries the field.
        if (node.Version == 0)
            node = node with { Version = 1 };
        // 🚨 "Delete wins": drop a resurrecting write to a just-deleted path. The persistence
        // sampler (SubscribeToOwnDeletion) posts SaveMeshNodeRequest on every own-node change;
        // a per-node hub that activated AFTER a delete holds a stale Current (IsDeleted=false,
        // so the sampler's own gate doesn't fire) and would RE-PERSIST the deleted row here —
        // the confirmed SpaceDeletionPartitionDropTests resurrection. The owning hub recorded the
        // delete in the mesh-scoped registry, so tombstone this hub's cache and skip the write.
        var recentlyDeleted = hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();
        var flushed = hub.ServiceProvider.GetService<PostCommitFlushRegistry>();
        if (recentlyDeleted?.IsRecentlyDeleted(node.Path) == true)
        {
            var ownCache = hub.ServiceProvider.GetService<OwnNodeCache>();
            if (ownCache is not null) ownCache.IsDeleted = true;
            flushed?.Forget(node.Path);
            logger?.LogDebug("[SaveMeshNode] skip resurrecting write to recently-deleted {Path}", node.Path);
            return request.Processed();
        }
        // 🚨 ONE change, ONE durable write (#1249). A patch-driven change is ALREADY durable by the
        // time this handler runs: DataExtensions.ApplyMeshNodePatchInTurn chains
        // IPostCommitFlush.Flush off the post-commit emission and the caller's PatchDataResponse ack
        // off THAT. The sampler that posted this request saw the same commit and would write it a
        // second time — and because the two routes are unordered (flush from an emission thread,
        // this one through the hub inbox) that second write lands as a version REGRESSION whenever
        // the row moved on in between. MonotonicWriteGuard then fires a CONFLICT on a strictly
        // SEQUENTIAL writer, and the base-less merge that resolves it keeps the string SUPERSET /
        // array UNION — silently re-adding text or elements the newer write DELETED. The guard's
        // alarm was right; its input was ours. See PostCommitFlushRegistry for the whole mechanism,
        // including why comparing VERSIONS (not snapshot identity) is what makes this sound.
        var alreadyFlushed = flushed?.HighWater(node.Path) ?? 0L;
        if (node.Version <= alreadyFlushed)
        {
            // 🚨 CONFIRMED versus CLAIMED (#1557). A confirmed mark means the row IS durable at or
            // above this state, so dropping is right. An unresolved CLAIM means the flush has taken
            // the version but its write is still in flight — whether it lands is not yet known, and
            // dropping there would lose the write outright if the flush then failed or answered the
            // "I do not own this path" sentinel. So defer instead: wait for the claim to resolve and
            // write only if it reports that nothing was persisted.
            //
            // The claim is what makes the suppression ORDERED rather than timed. Before it, this
            // handler could read a not-yet-raised mark, write a stale version over a row that had
            // moved on, and have MonotonicWriteGuard's base-less merge keep the string SUPERSET —
            // re-adding deleted text. ~4% of runs on the 2-vCPU runner, each one a real resurrection.
            var pending = flushed?.PendingClaim(node.Path);
            if (pending is null)
            {
                MarkStored();
                logger?.LogDebug(
                    "[SaveMeshNode] skip {Path} at version={Version} — the post-commit flush already "
                    + "persisted version={PersistedVersion}", node.Path, node.Version, alreadyFlushed);
                return request.Processed();
            }

            logger?.LogDebug(
                "[SaveMeshNode] defer {Path} at version={Version} — the post-commit flush has CLAIMED "
                + "version={ClaimedVersion} and its write is still in flight",
                node.Path, node.Version, alreadyFlushed);
            // 🚨 The deferred write goes back THROUGH THE HUB, and the subscription dies with it.
            //
            // The claim resolves on whatever thread the flush completes on — a storage/emission
            // thread, not this hub's inbox. Calling the write directly from there would bypass the
            // single-threaded action block every other handler is serialised by, and the
            // subscription would outlive teardown: precisely the two properties the actor model
            // exists to guarantee. Re-posting SaveMeshNodeRequest puts the retry back in the queue,
            // where it is ordered against every other message and refused outright once the hub is
            // shutting down.
            //
            // It cannot loop: a resolved claim is REMOVED from the registry, so the re-posted
            // request reads a high-water of 0 for that version and writes. If a NEWER claim exists
            // by then it defers once more against THAT one, which resolves in its turn.
            // Held on the hub only until the claim resolves (#3432): a permanent registration here
            // was one retained closure per deferred save for the hub's whole life.
            hub.SubscribeHeldUntilTerminal(pending.Take(1), claim => claim.Subscribe(
                persisted =>
                {
                    if (persisted)
                    {
                        MarkStored();
                        logger?.LogDebug(
                            "[SaveMeshNode] drop deferred {Path} at version={Version} — the flush persisted it",
                            node.Path, node.Version);
                    }
                    else
                    {
                        logger?.LogDebug(
                            "[SaveMeshNode] re-enqueue deferred {Path} at version={Version} — the flush "
                            + "did not persist it", node.Path, node.Version);
                        hub.Post(new SaveMeshNodeRequest(sampled));
                    }
                },
                ex => logger?.LogWarning(ex,
                    "[SaveMeshNode] deferred write for {Path} (version={Version}) could not resolve its "
                    + "flush claim", node.Path, node.Version)));
            return request.Processed();
        }
        WriteSampledNode(persistence, hub, node, sampled, pendingSave, logger);
        return request.Processed();

        // 🚨 The tracker must learn that another write stored this state (MeshWeaver#9684). The registry
        // forgets it after 30 s; a hub that closed later then wrote the state again, and called it lost when
        // the write lane was already closed. Only on the store's own answer: a mark raised by a claim proves
        // nothing, and the state stays pending for the dispose flush.
        void MarkStored()
        {
            if (flushed?.IsStored(node.Path, node.Version) == true)
                pendingSave?.MarkPersisted(sampled);
        }
    }

    /// <summary>
    /// Whether <paramref name="request"/> is this hub's own persistence post — sent by this hub
    /// (host part ignored, as the router does) and not injected by a participant ingress.
    /// </summary>
    private static bool IsOwnPersistencePost(IMessageHub hub, IMessageDelivery request)
        => !request.IsFromParticipant()
           && request.Sender is { } sender
           && (sender with { Host = null }).Equals(hub.Address with { Host = null });

    /// <summary>
    /// A <see cref="SaveMeshNodeRequest"/> from anyone but the hub itself is a request to write a
    /// node, so it takes the checked write: a <see cref="CreateOrUpdateNodeRequest"/> under the
    /// delivery's own access context — Create or Update permission by existence, and every node
    /// validator. A delivery without an identity has nobody to check for and is refused. Mirrors
    /// the <see cref="DeleteMeshNodeRequest"/> forwarder.
    ///
    /// <para>🚨 <b>The save keeps its version.</b> What a save carries is a whole-node SNAPSHOT, and
    /// the checked upsert takes content wholesale without looking at the incoming
    /// <see cref="MeshNode.Version"/>. So the snapshot's version travels as
    /// <see cref="CreateOrUpdateNodeRequest.SnapshotVersion"/>: a snapshot taken before the node's
    /// latest write is refused instead of putting the node back. The raw path below never needed
    /// to say so — a save at or below the flushed version is dropped
    /// (<see cref="PostCommitFlushRegistry"/>) and a strictly lower one is refused by the storage
    /// guard — and forwarding without the version dropped both.</para>
    ///
    /// <para><b>A refused save is answered.</b> The sender receives a
    /// <see cref="DeliveryFailure"/> naming why — a caller that observes its post sees a
    /// <see cref="DeliveryFailureException"/>; one that only posts sees nothing, and the refusal
    /// is in this hub's log at Warning.</para>
    /// </summary>
    private static IMessageDelivery ForwardSaveToCheckedWrite(
        IMessageHub hub, IMessageDelivery<SaveMeshNodeRequest> request)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.SaveMeshNodeHandler");
        var node = request.Message.Node;
        var caller = request.AccessContext;
        if (node is null || string.IsNullOrEmpty(node.Path))
        {
            logger?.LogWarning(
                "[SaveMeshNode] refused a save from {Sender} on {Address}: it names no node — nothing was written",
                request.Sender, hub.Address);
            return request.Processed();
        }
        if (caller is null || string.IsNullOrEmpty(caller.ObjectId))
        {
            logger?.LogWarning(
                "[SaveMeshNode] refused a save of {Path} from {Sender}: it is not this hub's own persistence "
                + "post and carries no access context, so there is nobody to check the write for — nothing "
                + "was written", node.Path, request.Sender);
            return request.Processed();
        }

        var upsert = new CreateOrUpdateNodeRequest(node)
        {
            RequestedBy = caller.ObjectId,
            // The same floor the raw path applies before it writes (Version 0 is persisted as 1),
            // so "this snapshot carries no version" compares exactly as it did there.
            SnapshotVersion = Math.Max(node.Version, 1),
        };
        hub.NodeOperationIssuingHub()
            .Observe(upsert, o => o.WithTarget(hub.NodeOperationTarget()).WithAccessContext(caller))
            .Subscribe(
                d =>
                {
                    if (d.Message.Success)
                        return;
                    logger?.LogWarning(
                        "[SaveMeshNode] the checked write of {Path} requested by {User} from {Sender} was "
                        + "refused: {Error}", node.Path, caller.ObjectId, request.Sender, d.Message.Error);
                    AnswerRefusedSave(hub, request,
                        d.Message.Error ?? $"The save of '{node.Path}' was refused.",
                        d.Message switch
                        {
                            { RejectionReason: NodeUpsertRejectionReason.Unauthorized } => ErrorType.Forbidden,
                            { FailureKind: NodeUpsertFailureKind.StaleSnapshot } => ErrorType.Rejected,
                            _ => ErrorType.Failed,
                        });
                },
                ex =>
                {
                    logger?.LogWarning(ex,
                        "[SaveMeshNode] the checked write of {Path} requested by {User} from {Sender} failed",
                        node.Path, caller.ObjectId, request.Sender);
                    // A refusal ahead of the handler (the permission gate on the upsert) arrives
                    // here already classified — keep its classification.
                    AnswerRefusedSave(hub, request,
                        $"The save of '{node.Path}' failed: {ex.Message}",
                        ex is DeliveryFailureException { Failure: { } failure }
                            ? failure.ErrorType
                            : ErrorType.Failed);
                });
        return request.Processed();
    }

    /// <summary>
    /// Answers the sender of a forwarded save that was not written. Posted as the response to the
    /// save, so it reaches a caller that observes its post and is dropped by one that does not.
    /// </summary>
    private static void AnswerRefusedSave(
        IMessageHub hub, IMessageDelivery<SaveMeshNodeRequest> request, string reason, ErrorType errorType)
    {
        if (!request.MayAnswer())
            return;
        hub.Post(new DeliveryFailure(request, reason) { ErrorType = errorType },
            o => o.ResponseFor(request));
    }

    /// <summary>
    /// The sampler's durable write — extracted so the deferred path (a sampled state held behind an
    /// unresolved post-commit flush claim, see <c>PostCommitFlushRegistry</c>) writes through
    /// exactly the same code, including the <c>MonotonicWriteGuard</c> refusal contract below.
    /// </summary>
    /// <para>🚨 <b>A FAILED WRITE IS NEVER DROPPED.</b> The sampler marks a state "requested" the
    /// moment the hub accepts its save, and the dispose-time flush (<see cref="FlushPendingOwnSave"/>)
    /// skips every requested state. So a write that FAILED in the store — a transient outage, a
    /// connect timeout — used to leave its state marked as saved while the row stayed behind: a
    /// recycle then reloaded the older row and the change was silently gone (the in-RAM state was
    /// the only copy). A failure now un-marks that save, so the state reads as unsaved again and is
    /// re-attempted by the next sampled save, by a paced retry
    /// (<see cref="PendingOwnSave.ScheduleFailedSaveRetry"/>) or, at the latest, by the dispose flush —
    /// which first waits for this write to SETTLE, so a failure that lands after teardown began is still
    /// re-attempted. 🚨 The paced retry is what saves a QUIET node (#9040): a node that reached its last
    /// state has no next save, and while anything keeps addressing its hub there is no dispose either, so
    /// one store timeout left the row behind and every query answered the older state. The retry is
    /// bounded, its pauses grow, and its exhaustion is said in the Error line.</para>
    /// <para>🚨 <b>ONE WRITE AT A TIME, IN ORDER.</b> Every own write — and the dispose flush — is
    /// queued on <see cref="PendingOwnSave.Enqueue"/>, so a write starts only once the previous one
    /// has terminated. Without it an older write still in flight (the file-system adapter's pool runs
    /// writes concurrently, and its backend has no conditional write) could land after a newer write
    /// or after the flush and roll the row back.</para>
    private static void WriteSampledNode(
        IStorageAdapter persistence, IMessageHub hub, MeshNode node, MeshNode sampled,
        PendingOwnSave? pending, ILogger? logger)
    {
        logger?.LogDebug("[SaveMeshNode] start path={Path} version={Version}",
            node.Path, node.Version);
        // Resolved on the handler's turn: the write's error callback can run after teardown.
        var sealRegistry = hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();
        var ownCache = hub.ServiceProvider.GetService<OwnNodeCache>();
        // Storage adapter's own Changes feed publishes the Updated event
        // (see IStorageAdapter.Changes / InMemoryStorageAdapter.Write) — no
        // separate fan-out from the handler.
        var written = node;
        var merged = false;
        var write = persistence.SaveOwnNode(
                hub, hub.ServiceProvider.GetService<OwnNodeStoreState>(), node, hub.JsonSerializerOptions, logger)
            .Do(saved => merged = saved?.Merged == true)
            .Select(saved => saved?.Row)
            .Catch<MeshNode?, NodeDeletedUpdateRefusedException>(ex =>
            {
                // "Delete wins": the row is gone, so this state is not stored and must not be tried again.
                pending?.MarkPersisted(sampled);
                logger?.LogInformation(ex, "[SaveMeshNode] dropped the save of {Path} at version={Version}",
                    node.Path, node.Version);
                return Observable.Empty<MeshNode?>();
            })
            .Do(
                saved =>
                {
                    // The other hub's change and this one are both in the row, and the hub's memory takes the
                    // row over by itself (OwnNodeSave).
                    if (merged)
                    {
                        pending?.MarkPersisted(sampled);
                        return;
                    }

                    // MonotonicWriteGuard refusal contract: a refused backward write emits the
                    // STORED (winning) node, whose Version is strictly ABOVE what we wrote. The
                    // durable row is on another lineage (a second activation's clock, or this
                    // hub was seeded from a stale cache snapshot) — every further write from
                    // this hub's current clock would be refused too, which is the permanent
                    // wedge of 2026-07-30 (the Init watchdog's forced-Idle refused every 90s).
                    // Rebase THIS owner onto the durable truth so the next write lands — LIVE
                    // hubs only, same rule as FlushPendingWrites: a save draining during
                    // Quiescing/teardown is the stale-snapshot shape the guard exists to drop,
                    // and rebasing mid-teardown would spin new writes on a dying hub. Either
                    // way, never fall through to the "persisted" log for a refused write.
                    if (saved is not null && saved.Version > written.Version)
                    {
                        // Superseded by a newer durable row: nothing for the final flush to re-write.
                        pending?.MarkPersisted(sampled);
                        if (hub.RunLevel <= MessageHubRunLevel.Started)
                            AdoptDurableTruth(hub, saved, written.Version, logger);
                        else
                            logger?.LogWarning(
                                "[SaveMeshNode] write at Version={RefusedVersion} for {Path} was refused "
                                + "(durable row at Version={StoredVersion}) during teardown — dropped, "
                                + "the guard's refusal is final for a disposing hub.",
                                written.Version, saved.Path, saved.Version);
                        return;
                    }
                    pending?.MarkPersisted(sampled);
                    logger?.LogDebug("[SaveMeshNode] persisted path={Path} version={Version}",
                        saved?.Path, saved?.Version);
                },
                ex =>
                {
                    // Error for a store fault: an acknowledged own-node state is NOT durable. It stays
                    // pending (un-marked below) and is re-attempted — see the summary. A refusal by an
                    // in-flight deletion is the guard doing its job, and is logged lower — see
                    // SaveFailureLevel.
                    var sealRefused = ex is SubtreeDeletionInFlightException;
                    var reattempted = false;
                    TimeSpan? retryIn = null;
                    if (pending is not null)
                    {
                        pending.NoteFailure(sampled, ex);
                        if (!sealRefused)
                        {
                            // A store fault is retried on its own, paced.
                            reattempted = pending.MarkWriteFailed(sampled);
                            if (reattempted)
                                retryIn = pending.ScheduleFailedSaveRetry(sampled);
                        }
                        else if (sealRegistry is not null)
                            // A delete seal's row guard refused it (#6856): pending again, and if
                            // the seal already lifted the sampler is nudged to post it.
                            reattempted = OnSealRefusedSave(pending, sampled, () => SealStillHolds(sealRegistry, node.Path));
                        else
                            // No registry here to say when the seal lifts: pending, never timed.
                            reattempted = pending.MarkWriteFailed(sampled);
                    }
                    logger?.Log(SaveFailureLevel(ex), ex,
                        "[SaveMeshNode] the store write of {Path} (version={Version}) FAILED — the state is "
                        + "not durable. {Disposition}",
                        node.Path, node.Version, FailedSaveDisposition(reattempted, sealRefused, retryIn));
                })
            .Select(_ => Unit.Default);
        // 🚨 ONE store write per node at a time, in order. The write is queued behind the previous
        // one (PendingOwnSave.Enqueue): an older write still in flight can never land AFTER a newer
        // one — or after the dispose flush, which joins the same queue — and roll the row back. The
        // outcome was handled above; the queue only carries the settle, so nothing is swallowed.
        // A sampled write is a whole snapshot: when a newer one is already queued behind it, its turn
        // is skipped (PendingOwnSave.Enqueue — MeshWeaver#9034).
        // 🚨 Asked when the write's turn COMES, not when the save was handled: the node can be deleted and
        // created again while the save waits in the inbox or behind an earlier write, and this state would
        // then put the deleted node back over the recreate. Subscribing the write admits it at the store in
        // the same call (SubtreeDeletionGuardStorageAdapter), and a delete that opens after that waits for it.
        var current = Observable.Defer(() =>
        {
            if (ownCache?.IsOfDeletedNode(node) != true)
                return write;
            pending?.MarkPersisted(sampled);
            logger?.LogInformation(
                "[SaveMeshNode] dropped the save of {Path} at version={Version}: it is a state of a node that was "
                + "deleted since", node.Path, node.Version);
            return Observable.Return(Unit.Default);
        });
        if (pending is not null)
            pending.Enqueue(() => current, supersedableAtVersion: node.Version);
        else
            current.Subscribe(_ => { }, _ => { });
    }

    /// <summary>
    /// Owner-side reconciliation after a <c>MonotonicWriteGuard</c> refusal: the durable row is
    /// AHEAD of this hub's in-memory own-node state (a forked lineage — stale activation seed or
    /// a second writer), so re-adopt the stored node through the sanctioned own-write path.
    /// <c>UpdateOwn</c> floors its mint on the version the lambda returns, so the adopted state
    /// commits at <c>stored.Version + 1</c>, the workspace pipeline raises
    /// <c>_ownNodeVersionFloor</c> and re-emits to every mirror, and the persistence sampler's
    /// next save LANDS — converged in one bounded cycle. This is reconciliation at the point of a
    /// detected conflict, never a watchdog: it runs only when an actual write was refused, and
    /// each further cycle requires a NEW foreign write to the row. If the in-memory state already
    /// advanced past the stored version, the lambda no-ops (UpdateOwn completes with the
    /// unchanged node and skips the write).
    /// <para>🚨 The MINT here is the point, which is what separates this from
    /// <c>MeshNodeStreamHandle.AdoptPersisted</c> (the change-feed reconcile in
    /// <c>SubscribeToOwnDeletion</c>). There, adopting an already-durable external write is a pure
    /// OBSERVATION — minting above it manufactures a revision that exists nowhere and the sampler
    /// persists it (#1432). Here a write was REFUSED, so this hub MUST climb strictly above the
    /// durable row or its next save is refused too. Same word, opposite requirement.</para>
    /// </summary>
    private static void AdoptDurableTruth(IMessageHub hub, MeshNode stored, long refusedVersion, ILogger? logger)
    {
        logger?.LogWarning(
            "[SaveMeshNode] write at Version={RefusedVersion} for {Path} was refused — the durable row is at "
            + "Version={StoredVersion} (forked lineage: stale activation seed or a second writer). Rebasing this "
            + "owner onto the durable truth so subsequent writes land.",
            refusedVersion, stored.Path, stored.Version);
        // Own-node adoption is infrastructure (same class as cache hydration / sync heartbeats):
        // run it under the system identity, matching MeshNodeStreamCache / PathResolutionService.
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        using (accessService?.ImpersonateAsSystem())
        {
            hub.GetWorkspace().GetMeshNodeStream(stored.Path)
                .Update(current => stored.Version > current.Version ? stored : current)
                .Subscribe(
                    _ => { },
                    ex => logger?.LogWarning(ex,
                        "[SaveMeshNode] durable-truth rebase failed for {Path}", stored.Path));
        }
    }

    /// <summary>
    /// Per-node hub handler for the legacy <see cref="DeleteMeshNodeRequest"/>: FORWARDS it to the
    /// validated delete — a <see cref="DeleteNodeRequest"/> issued under the DELIVERY's own
    /// <see cref="AccessContext"/> — and never touches storage itself.
    ///
    /// <para>🚨 It used to call <see cref="IStorageAdapter.Delete"/> on whatever path the message
    /// named, with no permission check and no <see cref="INodeValidator"/>. Nothing in the platform
    /// posts this message, but every ingress can deliver it: the SignalR and gRPC connection hubs
    /// forward any delivery to any address (an unauthenticated client arrives as Anonymous), and
    /// in-mesh code holds an <see cref="IMessageHub"/>. So the handler was an unchecked raw delete of
    /// ANY node, reachable by anyone who could open a connection. Routing it through
    /// <see cref="DeleteNodeRequest"/> gives it exactly the checks a delete gets everywhere else:
    /// the <c>[RequiresPermission(Delete)]</c> gate, the delete-validator chain and, when
    /// <see cref="DeleteMeshNodeRequest.Recursive"/> is set, the recursive pre-flight.</para>
    ///
    /// <para>A delivery with NO access context names nobody to check, so it is refused here rather
    /// than forwarded — never run as the hub or as System. Pinned by
    /// <c>DeleteMeshNodeRequestIsAValidatedDeleteTest</c>.</para>
    /// </summary>
    private static IMessageDelivery HandleDeleteMeshNode(
        IMessageHub hub, IMessageDelivery<DeleteMeshNodeRequest> request)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.DeleteMeshNodeHandler");
        var path = request.Message.Path;
        var caller = request.AccessContext;
        if (caller is null || string.IsNullOrEmpty(caller.ObjectId))
        {
            logger?.LogWarning(
                "[DeleteMeshNode] refused a delete of {Path} from {Sender}: the delivery carries no "
                + "access context, so there is nobody to check Delete for — nothing was deleted",
                path, request.Sender);
            return request.Processed();
        }

        var delete = new DeleteNodeRequest(path)
        {
            Recursive = request.Message.Recursive,
            DeletedBy = caller.ObjectId
        };
        hub.NodeOperationIssuingHub()
            .Observe(delete, o => o.WithTarget(hub.NodeOperationTarget()).WithAccessContext(caller))
            .Subscribe(
                d =>
                {
                    if (!d.Message.Success)
                        logger?.LogWarning(
                            "[DeleteMeshNode] the validated delete of {Path} requested by {User} was refused "
                            + "({Reason}): {Error}",
                            path, caller.ObjectId, d.Message.RejectionReason, d.Message.Error);
                },
                ex => logger?.LogWarning(ex,
                    "[DeleteMeshNode] the validated delete of {Path} requested by {User} failed",
                    path, caller.ObjectId));
        return request.Processed();
    }

    /// <summary>
    /// Delivery-pipeline step: for <see cref="GetDataRequest"/> against
    /// <see cref="MeshNodeReference"/>, loads the per-node hub's own MeshNode and
    /// runs every <see cref="INodeValidator"/> with
    /// <see cref="NodeOperation.Read"/>. On rejection, posts a null-Data response
    /// and short-circuits (does not pass through to the default handler).
    /// On pass, invokes the next pipeline step normally.
    ///
    /// Sync-delivery shape (Doc/Architecture/AsynchronousCalls.md): the lambda
    /// returns <c>delivery.Forwarded()</c> immediately. The reactive chain
    /// (read own node → run validators → decide) is driven via Subscribe and
    /// posts the response *only* when validators have all passed (or fired the
    /// error response when one denies). No <c>await</c> on hub round-trips, no
    /// <c>ToTask</c>; validator results stay <c>IObservable</c> end-to-end.
    /// </summary>
    private static AsyncPipelineConfig AddReadValidatorPipeline(AsyncPipelineConfig pipeline)
    {
        var hub = pipeline.Hub;
        ILogger? logger = null;
        return pipeline.AddPipeline((delivery, ct, next) =>
        {
            if (delivery.Message is not GetDataRequest req
                || req.Reference is not MeshNodeReference)
                return next.Invoke(delivery, ct);

            // OwnNodeCache is kept fresh by SubscribeToOwnDeletion's long-standing
            // subscription to workspace.GetMeshNodeStream() — synchronous read,
            // no per-delivery Take(1).
            var cache = hub.ServiceProvider.GetService<OwnNodeCache>();
            // 🚨 Two gates, because one of them is asynchronous. `cache.IsDeleted` is set from the
            // storage.Changes feed (see the delSub below) — i.e. AFTER the delete has already been
            // acked to the caller. A read that lands in that window found IsDeleted == false and was
            // served the stale `cache.Current`, so a Delete that returned "Deleted:" was immediately
            // followed by a Get that returned the node
            // (MeshPluginTest.FullCrudWorkflow_CreateGetUpdateDelete).
            //
            // RecentlyDeletedRegistry is populated SYNCHRONOUSLY by the delete handler, before the
            // fan-out that reaches this hub, so it is authoritative exactly in the window the change
            // feed has not covered yet. The persistence sampler already consults it to stop a
            // resurrecting activation-save; the READ path has to consult it for the same reason.
            var recentlyDeleted = hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();
            if (cache?.IsDeleted == true
                || recentlyDeleted?.IsRecentlyDeleted(hub.Address.Path) == true)
            {
                // 🚨 SAY WHY IT IS NULL. This tombstone is null BY DESIGN, and for years it was
                // indistinguishable on the wire from "there is nothing at this path" — so
                // InstanceSyncWorker.PullOne read it as "absent ⇒ create it" and re-applied a node
                // whose delete was still in flight (#1471). The reason field is what lets a caller
                // that must not resurrect (a replicator, an importer, an upsert) tell the two
                // apart; callers that legitimately treat both as absence (GetMeshNode's documented
                // MeshNode? contract) are unaffected.
                hub.Post(
                    new GetDataResponse(null, 0) { Absence = DataAbsenceReason.DeleteInProgress },
                    o => o.ResponseFor(delivery));
                return Observable.Return(delivery.Processed());
            }

            var validators = hub.ServiceProvider.GetServices<INodeValidator>()
                .Where(v => v.SupportedOperations.Count == 0 || v.SupportedOperations.Contains(NodeOperation.Read))
                .ToList();
            if (validators.Count == 0)
                return next.Invoke(delivery, ct);

            var node = cache?.Current;
            if (node == null)
                return next.Invoke(delivery, ct);

            // Identity precedence: prefer the per-delivery AccessContext (always
            // set by Orleans RequestContext propagation + MessageHubGrain.DeliverMessage
            // / OrleansRoutingService) over the AsyncLocal accessService.Context
            // which is reset to null in UserServiceDeliveryPipeline's `finally`
            // before the per-delivery Subscribe callback chain finishes — so on
            // subsequent calls the AsyncLocal would surface as null and the
            // user-scope shortcut in RlsNodeValidator would never trigger,
            // forcing the permission check down the anonymous path → "Access denied".
            var accessService = hub.ServiceProvider.GetService<AccessService>();
            var validatorAccessCtx = delivery.AccessContext
                ?? accessService?.Context
                ?? accessService?.CircuitContext;
            var context = new NodeValidationContext
            {
                Operation = NodeOperation.Read,
                Node = node,
                AccessContext = validatorAccessCtx,
                // The node hub reading its OWN node for one caller — a point read, which a type's
                // declared point read may admit (DeclaredPointRead). A listing never sets this.
                IsPointRead = true,
            };

            // Sync-delivery shape (Doc/Architecture/AsynchronousCalls.md): the
            // pipeline lambda returns delivery.Forwarded() immediately. The
            // Subscribe below drives the verdict — every validator runs to
            // completion (.Concat over each validator's IObservable<NodeValidationResult>);
            // failures accumulate; on natural completion we either fire next
            // (no failures) or post the joined error response (one or more
            // failures). next.Invoke is fire-and-forget — its Task is not
            // observed by anyone since the default handler posts its own response.
            var failures = ImmutableList<NodeValidationResult>.Empty;
            // Resolved while the hub is live; the verdict may arrive after its scope has closed.
            logger ??= hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(MeshDataSource));
            validators
                .Select(v => v.Validate(context))
                .Concat()
                .Subscribe(
                    result =>
                    {
                        if (!result.IsValid)
                            failures = failures.Add(result);
                    },
                    ex =>
                    {
                        // Fail closed: a throwing validator is a denial, not a pass-through.
                        // Without this handler the fault was unobserved and the caller sat
                        // on the request timeout instead of getting a clean error response.
                        if (hub.IsGoingAway(ex))
                        {
                            // No verdict was reached because this activation is ending: the
                            // retryable refusal, so the caller asks the next one.
                            hub.AnswerPipelineFault(delivery, ex, logger);
                            return;
                        }
                        TryLogWarning(hub, ex,
                            "Read validator faulted for {MessageType} on {Hub} — failing closed",
                            delivery.Message.GetType().Name, hub.Address);
                        hub.Post(
                            new GetDataResponse(null, 0)
                            {
                                Error = $"Validation failed: {ex.Message}"
                            },
                            o => o.ResponseFor(delivery));
                    },
                    () =>
                    {
                        if (failures.IsEmpty)
                            // The verdict may arrive off the turn, so a fault in the rest of the
                            // pipeline is seen by nobody else: InvokeDetached answers it.
                            next.InvokeDetached(hub, delivery, ct, logger);
                        else
                            hub.Post(
                                new GetDataResponse(null, 0)
                                {
                                    Error = string.Join("; ",
                                        failures.Select(f => f.ErrorMessage))
                                },
                                o => o.ResponseFor(delivery));
                    });

            return Observable.Return(delivery.Forwarded());
        });
    }

    /// <summary>
    /// Adds a MeshDataSource with default configuration (MeshNodes only).
    /// DataReference(string.Empty) returns Content of the MeshNode, not the MeshNode itself.
    /// For NodeType nodes, SchemaReference returns the ContentType schema via subhub forwarding.
    /// </summary>
    public static MessageHubConfiguration AddMeshDataSource(this MessageHubConfiguration config)
    {
        return config.AddMeshDataSource(source => source);
    }

    /// <summary>
    /// True when <paramref name="notified"/> is the echo of the own state this hub last held: the same
    /// version of the same INCARNATION. A later incarnation (a delete and a re-create of the path, which
    /// restarts the version counter) is never an echo, whatever its version — suppressing it left the
    /// live hub's own-node deleted latch set over the stored replacement, so every read answered
    /// <c>DeleteInProgress</c> (#9092).
    ///
    /// <para>The incarnation is the creation date. A row written before the store kept one has none, and
    /// no update adds it, so a dated node over an undated one is a later incarnation once the held node
    /// was deleted (#10267). Without a known deletion it is treated as the same node: the held copy may
    /// only be missing the date. When both are undated, nothing tells them apart but the version.</para>
    /// </summary>
    /// <param name="notified">The durable node the change feed carried or the re-read returned.</param>
    /// <param name="lastHeld">The own node this hub last held, or null before its first emission.</param>
    /// <param name="heldNodeDeleted">Whether the node this hub holds is known to be deleted.</param>
    /// <returns><c>true</c> to skip the adoption as an echo.</returns>
    internal static bool IsSelfWriteEcho(MeshNode notified, MeshNode? lastHeld, bool heldNodeDeleted)
        => lastHeld is not null
           && notified.Version == lastHeld.Version
           && !(heldNodeDeleted && notified.CreatedDate != default && lastHeld.CreatedDate == default)
           && !(notified.CreatedDate != default && lastHeld.CreatedDate != default
                && StorageIncarnation.Normalize(notified.CreatedDate)
                   > StorageIncarnation.Normalize(lastHeld.CreatedDate));

    /// <summary>
    /// True when an entity-less notification only repeats what this hub already holds, so the own-node
    /// re-read it would trigger is an echo before it starts (<see cref="IsSelfWriteEcho"/> would discard
    /// its answer) and need not be issued.
    ///
    /// <para><b>Why.</b> PostgreSQL delivers a process's own NOTIFY back to it, and that notification
    /// never carries the row. Without this test, EVERY write a live node hub made cost one extra
    /// one-row read whose answer was thrown away — the store's one-row lane then carries a read per
    /// write (#9672).</para>
    ///
    /// <para>Deliberately narrow; everything else re-reads as before. An update with no version hint is
    /// unclassifiable. A <see cref="DataChangeKind.Created"/> may be a new incarnation that restarted the
    /// version counter at exactly the version held (#9092), and the payload carries no creation date to
    /// tell. The same goes for any notification on a hub whose own node is marked deleted. A version
    /// other than the one held says the row moved, or that the mirror did. And while an earlier re-read
    /// is still owed, the notification is that read's retry.</para>
    /// </summary>
    /// <param name="notification">The entity-less notification for this hub's own path.</param>
    /// <param name="lastHeld">The own node this hub last held, or null before its first emission.</param>
    /// <param name="ownNodeDeleted">Whether the hub's own node is marked deleted.</param>
    /// <param name="reReadOwed">Whether an earlier trigger has not been answered by a read yet.</param>
    /// <returns><c>true</c> to issue no re-read.</returns>
    internal static bool IsNotifiedSelfWriteEcho(
        DataChangeNotification notification, MeshNode? lastHeld, bool ownNodeDeleted, bool reReadOwed)
        => !reReadOwed
           && !ownNodeDeleted
           && notification.Kind == DataChangeKind.Updated
           && notification.Version is { } version
           && lastHeld is not null
           && version == lastHeld.Version;

    /// <summary>
    /// Per-hub long-standing cache: holds the latest own MeshNode (kept fresh by a
    /// subscription to <c>workspace.GetMeshNodeStream()</c> at hub init) and the
    /// IsDeleted flag flipped by <c>IDataChangeNotifier</c>. Both fields
    /// are read synchronously by the read pipeline — no per-delivery Take(1), no
    /// per-delivery subscription. The subscription stays alive for the hub's
    /// lifetime; updates flow through naturally as the workspace's MeshNode
    /// reducer re-emits.
    /// </summary>
    public sealed class OwnNodeCache
    {
        /// <summary>The currently cached own-node snapshot (null until first emission).</summary>
        public volatile MeshNode? Current;
        /// <summary>
        /// Whether the cached node has been deleted. Setting it to <c>true</c> records a NEW deletion
        /// (see <see cref="DeletionMark"/>); clearing it is the unconditional form — the own-node
        /// change handler clears through <see cref="ClearDeletionIfUnchanged"/> instead.
        /// </summary>
        public bool IsDeleted
        {
            get => IsDeletedAt(DeletionMark);
            set
            {
                if (value) MarkDeleted();
                else System.Threading.Interlocked.And(ref deletion, ~DeletedBit);
            }
        }

        // Bit 0: deleted. The bits above: how many deletions this hub has recorded. One word, so a
        // deletion and a conditional clear can never interleave half-way (ClearDeletionIfUnchanged).
        private long deletion;
        private const long DeletedBit = 1L;

        /// <summary>Whether the node was deleted when <paramref name="mark"/> was taken.</summary>
        /// <param name="mark">A <see cref="DeletionMark"/>.</param>
        internal static bool IsDeletedAt(long mark) => (mark & DeletedBit) != 0;

        /// <summary>
        /// The deletion state as of now, to hand back to <see cref="ClearDeletionIfUnchanged"/>.
        /// Every deletion yields a new mark, so a mark taken before a deletion never equals one taken
        /// after it.
        /// </summary>
        internal long DeletionMark => System.Threading.Interlocked.Read(ref deletion);

        /// <summary>Records a deletion: sets the flag and advances the deletion count.</summary>
        internal void MarkDeleted()
        {
            long seen, next;
            do
            {
                seen = System.Threading.Interlocked.Read(ref deletion);
                next = (((seen >> 1) + 1) << 1) | DeletedBit;
            }
            while (System.Threading.Interlocked.CompareExchange(ref deletion, next, seen) != seen);
        }

        /// <summary>
        /// 🚨 Clears the flag ONLY when no deletion was recorded since <paramref name="mark"/> was
        /// taken — one compare-and-set, so a deletion landing concurrently is never overwritten. An
        /// adoption asked for BEFORE a delete lands on the owner's turn, AFTER the delete marked the
        /// node: the node it adopts is the deleted one, and clearing the flag for it would let the
        /// dispose-time flush write that deleted node back once a recreate supersedes the tombstone.
        /// </summary>
        internal void ClearDeletionIfUnchanged(long mark)
            => System.Threading.Interlocked.CompareExchange(ref deletion, mark & ~DeletedBit, mark);

        // UtcTicks of the creation date of the durable state adopted last; 0 while none was adopted, or
        // when that row carries no date: no incarnation is known then, and only the flag decides.
        private long adoptedIncarnation;

        // UtcTicks of the creation date of the node that replaced a deleted UNDATED one; 0 while none did.
        private long undatedNodeReplacedAt;

        /// <summary>Records which incarnation this hub holds, BEFORE the deletion flag is cleared for it.</summary>
        /// <param name="node">The adopted node.</param>
        /// <param name="replacesUndated">Whether it took the place of a deleted node without a creation date.</param>
        internal void RecordAdopted(MeshNode node, bool replacesUndated)
        {
            var incarnation = StorageIncarnation.Normalize(node.CreatedDate).UtcTicks;
            if (replacesUndated)
                System.Threading.Interlocked.Exchange(ref undatedNodeReplacedAt, incarnation);
            System.Threading.Interlocked.Exchange(ref adoptedIncarnation, incarnation);
        }

        /// <summary>
        /// 🚨 Whether <paramref name="node"/> is a state of a node this hub knows was DELETED: the deletion
        /// stands, or the hub has since adopted a later incarnation of the path (created after it). Such a
        /// state is never written. Neither the tombstone nor the version guard stops it: a recreate
        /// supersedes the first and restarts at version 1, below the deleted node's version. Where the
        /// deleted node had no creation date, an undated state last changed before the new node existed is
        /// the deleted node's (#10267). A state with neither date is unknown and is written.
        /// </summary>
        internal bool IsOfDeletedNode(MeshNode node)
            // The flag first: it is cleared only after the adopted incarnation was recorded.
            => IsDeleted
               || (node.CreatedDate != default
                   ? StorageIncarnation.Normalize(node.CreatedDate).UtcTicks
                       < System.Threading.Interlocked.Read(ref adoptedIncarnation)
                   : node.LastModified != default
                     && StorageIncarnation.Normalize(node.LastModified).UtcTicks
                       < System.Threading.Interlocked.Read(ref undatedNodeReplacedAt));

        /// <summary>
        /// The own-node persistence sampler's save tracker for this hub — shared with
        /// <c>HandleSaveMeshNode</c>, so a FAILED store write can un-mark its save
        /// (<see cref="PendingOwnSave.MarkWriteFailed"/>) and the dispose flush re-attempts it.
        /// </summary>
        internal PendingOwnSave PendingSave { get; } = new();

        /// <summary>
        /// 🚨 The latest own-node instance that is KNOWN to be already persisted — stamped by
        /// <c>MeshNodeTypeSource.BuildInstanceCollection</c> for every state that ARRIVED from
        /// persistence or from the routing-supplied own-node stream (both are, by construction,
        /// already-durable: the fallback read comes straight from storage, and the routing
        /// stream is fed by the storage/catalog change feed). The persistence sampler skips
        /// emissions that are reference-identical to this snapshot: a load is a READ, and
        /// echoing it back to storage is at best a redundant rewrite on every activation
        /// (file/mtime churn — the perpetually-git-dirty <c>samples/Graph/Data</c> trees) and
        /// was, before persisted content types carried their <c>[JsonExtensionData]</c>
        /// buffers, the write that persisted the content-narrowing loss on pure activation
        /// (prod <c>Systemorph/Event/DAV2026</c>).
        /// <para>Reference identity — not value equality — keeps this fail-open: every state a
        /// LOCAL write produces is a fresh <c>with</c>-copy (<c>UpdateImpl</c> stamps a new
        /// instance; the cross-hub patch path deserializes one), so a genuine write can never
        /// be suppressed. An identity-breaking hop merely degrades to the old behaviour — a
        /// redundant (now lossless) echo.</para>
        /// </summary>
        public volatile MeshNode? PersistedSnapshot;
    }

    /// <summary>
    /// 🚨 Pending-save tracker for the own-node persistence sampler — the state the
    /// dispose-time final flush reads so a write that was APPLIED AND ACKED inside the
    /// 200 ms <c>Sample</c> window is never dropped on hub teardown.
    ///
    /// <para><b>The defect this closes (CI run 30068597014,
    /// <c>TwoSiloRecycleConvergenceTest</c>):</b> a <c>PatchDataRequest</c> that lands in the
    /// owner hub's Quiescing window (after <c>Dispose()</c> posted the
    /// <c>DisposeRequest</c>, before <c>RunLevel</c> reaches <c>DisposeHostedHubs</c> — the
    /// ShuttingDown NACK gate) is processed normally: the patch commits in-RAM and the
    /// owner posts <c>PatchDataResponse</c> Success. The persistence sampler then holds the
    /// new state in its 200 ms <c>Sample</c> buffer — and the ShutDown phase's
    /// <c>DisposeImpl</c> disposed that subscription with the save still pending. The
    /// acknowledged write was durably LOST: the next activation loaded the stale persisted
    /// version. Creates/deletes were already covered (<c>MeshNodeTypeSource</c>'s
    /// <c>FlushPendingWrites</c> reactive dispose action); updates were not — this tracker
    /// plus <see cref="FlushPendingOwnSave"/> gives the update sampler the same guarantee.</para>
    ///
    /// <para>Holds only <see cref="MeshNode"/> references (never the hub), so stamping it
    /// from inside the sampler's timer chain cannot recreate the TimerQueue-roots-the-hub
    /// leak the sampler's static-local-function shape exists to prevent.</para>
    /// </summary>
    /// <summary>
    /// The persistence sampler's decision of WHAT to post, separated so its ordering is testable:
    /// every gated own state is tracked, every arrival — and every NUDGE (a delete seal lifted
    /// without a delete, #6856) — is a payload-free trigger, and at each sample tick the sampler reads
    /// the LATEST tracked state that has no dispatched save (<see cref="PendingOwnSave.TakeUnsaved"/>).
    /// 🚨 No trigger carries a snapshot: a value captured anywhere else could be delivered after a
    /// newer one and make the tick post an older state over a newer row. Reading at the tick, the
    /// sampler can only ever post the newest state it has seen.
    /// </summary>
    /// <param name="gatedOwn">The own-node states that passed the sampler's gates.</param>
    /// <param name="nudges">Payload-free requests to post the latest unsaved state again.</param>
    /// <param name="pending">The own-save tracker.</param>
    /// <param name="ticks">The sample ticks; null samples on <paramref name="interval"/>.</param>
    /// <param name="interval">The sample interval when <paramref name="ticks"/> is null.</param>
    /// <param name="scheduler">Schedules the window when <paramref name="ticks"/> is null; ignored when
    /// <paramref name="ticks"/> is supplied, because that stream already carries the timing.</param>
    /// <returns>The states to post, newest only.</returns>
    internal static IObservable<MeshNode> OwnSaveTicks(
        IObservable<MeshNode> gatedOwn, IObservable<System.Reactive.Unit> nudges, PendingOwnSave pending,
        IObservable<long>? ticks, TimeSpan interval, System.Reactive.Concurrency.IScheduler? scheduler = null)
    {
        var triggers = gatedOwn
            // 🚨 Track every save-worthy state BEFORE the Sample buffer: the dispose-time
            // FlushPendingOwnSave persists the latest tracked state whose save was never dispatched,
            // so a write acked inside the Sample window survives hub teardown (see PendingOwnSave).
            .Do(pending.Track)
            .Select(_ => System.Reactive.Unit.Default)
            .MergeInline(nudges)
            .MergeInline(pending.RefusalNudges)
            // The paced retry of a save the STORE failed (#9040). Its timer lives in this subscription, so
            // it dies with the sampler, and a later failure replaces an earlier one's pending retry.
            .MergeInline(pending.FailedSaveRetries
                .Select(pause => Observable.Timer(pause, scheduler ?? FlowFree.Default))
                .Switch()
                .Select(_ => System.Reactive.Unit.Default));
        return (ticks is null ? triggers.SampleWhenPending(interval, scheduler) : triggers.Sample(ticks))
            .Select(_ => pending.TakeUnsaved())
            .Where(node => node is not null)
            .Select(node => node!);
    }

    /// <summary>
    /// <see cref="Observable.Sample{TSource}(IObservable{TSource}, TimeSpan)"/> without the timer that runs
    /// while nothing is pending: a one-shot window opens at the first trigger after a quiet period and
    /// emits once when it closes (#5388).
    ///
    /// <para><b>The defect this removes.</b> <c>Sample(interval)</c> arms a PERIODIC timer at subscribe
    /// and keeps it for the life of the subscription, firing every <paramref name="interval"/> whether or
    /// not a value arrived. Every own-node persistence sampler (one per node hub) therefore queued a
    /// thread-pool item five times a second for as long as the hub lived. On memex-cloud (portal 4.0.14377,
    /// 2026-11-28) the queue census named it: 3,535 of 4,091 and 2,613 of 3,699 queued items were
    /// <c>PeriodicTimer =&gt; MeshDataSourceExtensions.OwnSaveTicks</c>, and the pool completed 100,000-250,000
    /// items per 10 s of mostly empty ticks.</para>
    /// </summary>
    internal static IObservable<System.Reactive.Unit> SampleWhenPending<T>(
        this IObservable<T> triggers, TimeSpan interval, System.Reactive.Concurrency.IScheduler? scheduler = null)
        => Observable.Create<System.Reactive.Unit>(observer =>
        {
            var gate = new object();
            var armed = false;
            var window = new System.Reactive.Disposables.SerialDisposable();
            var upstream = triggers.Subscribe(
                _ =>
                {
                    lock (gate)
                    {
                        if (armed) return;
                        armed = true;
                    }

                    // Flow-free: the window batches every later trigger too (other users' edits on
                    // this node), and the save it emits is the hub's own identity-free self-write —
                    // it must not run under the flow of whichever trigger opened it (FlowFree).
                    window.Disposable = Observable.Timer(interval, scheduler ?? FlowFree.Default)
                        .Subscribe(__ =>
                        {
                            // Closed BEFORE it emits: a trigger that lands while the downstream runs opens the next window.
                            lock (gate) armed = false;
                            observer.OnNext(System.Reactive.Unit.Default);
                        });
                },
                observer.OnError,
                () =>
                {
                    // Sample's contract: a value pending when the source completes is emitted, then the
                    // sequence completes. Cancel the window first so it cannot emit a second time.
                    bool flush;
                    lock (gate)
                    {
                        flush = armed;
                        armed = false;
                    }

                    window.Disposable = System.Reactive.Disposables.Disposable.Empty;
                    if (flush)
                        observer.OnNext(System.Reactive.Unit.Default);
                    observer.OnCompleted();
                });
            return new System.Reactive.Disposables.CompositeDisposable(upstream, window);
        });

    /// <summary>
    /// Dispatches one own save (#6856): the save is RESERVED (marked requested) BEFORE it is posted,
    /// and the reservation is rolled back when the post is not accepted. Marked after the post, a
    /// refusal that came back before the mark found nothing to unmark — the failure was then taken for
    /// "superseded", the late mark recorded a failed save as dispatched, and a quiet node's
    /// acknowledged state was never posted again.
    /// </summary>
    /// <param name="pending">The own-save tracker.</param>
    /// <param name="node">The state to save.</param>
    /// <param name="post">Posts the save; <c>true</c> when the hub accepted it.</param>
    /// <returns><c>true</c> when the save was accepted.</returns>
    internal static bool DispatchOwnSave(PendingOwnSave pending, MeshNode node, Func<MeshNode, bool> post)
    {
        pending.MarkRequested(node);
        var accepted = post(node);
        if (!accepted)
            pending.MarkWriteFailed(node);
        return accepted;
    }

    /// <summary>
    /// The level a failed own-node store write is logged at.
    /// <para>A store fault (an outage, a timeout, a constraint) is <see cref="LogLevel.Error"/>: an
    /// acknowledged state is not durable, and nothing else reports it.</para>
    /// <para>A <see cref="SubtreeDeletionInFlightException"/> is <see cref="LogLevel.Information"/>.
    /// The write was refused because the node, or a subtree that contains it, is being deleted. That
    /// refusal is the designed outcome of a delete racing a save (Doc/Architecture/RecursiveDeleteDrain),
    /// and the guard that raised it already logs it at Warning
    /// (<c>[SubtreeDeletionGuard] REFUSED write</c>). If the delete commits, the node is gone and the
    /// pending state is moot. If the delete aborts, the save is still pending and is re-attempted by the
    /// next sampled save or the dispose flush, whose own failure is reported as a dispose-action fault.
    /// At Error, every delete of a space that holds an active hub — an agent thread asked to delete the
    /// space it lives in is the everyday case — raised an incident and a ticket for a correct outcome
    /// (#7887, and #6953 before it).</para>
    /// </summary>
    /// <param name="ex">The exception the store write failed with.</param>
    /// <returns>The level to log the failure at.</returns>
    internal static LogLevel SaveFailureLevel(Exception ex)
        => ex is SubtreeDeletionInFlightException ? LogLevel.Information : LogLevel.Error;

    /// <summary>What happens next to a save the store did not take, for its log line.</summary>
    /// <param name="reattempted">Whether the failed state is pending again.</param>
    /// <param name="sealRefused">Whether an in-flight deletion refused it, rather than a store fault.</param>
    /// <param name="retryIn">The pause before the paced retry, or null when none is scheduled.</param>
    /// <returns>The sentence that ends the log line.</returns>
    private static string FailedSaveDisposition(bool reattempted, bool sealRefused, TimeSpan? retryIn)
    {
        if (!reattempted)
            return "A newer save of this node already superseded it.";
        if (sealRefused)
            return "It stays pending: the end of the deletion, the next save or the hub's dispose flush re-attempts it.";
        if (retryIn is { } pause)
            return $"It stays pending and is retried in {pause.TotalSeconds:0} s, unless a newer save goes first.";
        return $"GAVE UP after {PendingOwnSave.MaxFailedSaveRetries} retries: it stays pending, and only the next save or the hub's dispose flush re-attempts it.";
    }

    /// <summary>
    /// A save refused by a delete seal's row guard (#6856). It becomes pending again — and when the
    /// seal has ALREADY lifted (its abort nudge and sample tick ran before this refusal arrived, and
    /// found the save still marked requested), the sampler is nudged now, so a quiet node's
    /// acknowledged state is posted without waiting for another edit or the teardown flush. Checked
    /// AFTER the save is unmarked: if the seal still holds here, its later lift nudges the sampler and
    /// finds the save pending — either ordering schedules it exactly once, and a refusal while the seal
    /// still holds schedules nothing (no retry loop against a sealed row).
    /// </summary>
    /// <param name="pending">The own-save tracker.</param>
    /// <param name="sampled">The refused save's instance.</param>
    /// <param name="sealStillHolds">Whether a seal still guards the path.</param>
    /// <returns><c>true</c> when the refused save is pending again.</returns>
    internal static bool OnSealRefusedSave(PendingOwnSave pending, MeshNode sampled, Func<bool> sealStillHolds)
    {
        if (!pending.MarkWriteFailed(sampled))
            return false; // a newer save superseded it
        if (!sealStillHolds())
            pending.NudgeAfterRefusal();
        return true;
    }

    private static bool SealStillHolds(RecentlyDeletedRegistry registry, string path)
        => registry.IsVersionGuardedDeletionInFlight(path) || registry.IsUnderActiveDeletion(path, out string? _);

    /// <summary>
    /// Makes a failed save due at the first instant of the hub's shutdown
    /// (<see cref="PendingOwnSave.RetryFailedSaveNow"/>). A signal that faults leaves a failed save to the
    /// dispose flush, which can come too late on a stopping silo, so that is logged.
    /// </summary>
    /// <param name="shuttingDown">The hub's shutdown signal.</param>
    /// <param name="pending">The own-save tracker.</param>
    /// <param name="logger">Resolved while the hub is alive; never the hub itself.</param>
    /// <param name="path">The node's path, for the log line.</param>
    /// <returns>The subscription to the signal.</returns>
    internal static IDisposable RetryFailedSaveOnShutdown(
        IObservable<Unit> shuttingDown, PendingOwnSave pending, ILogger? logger, string path)
        => shuttingDown.Subscribe(
            _ => pending.RetryFailedSaveNow(),
            ex => logger?.LogWarning(ex,
                "[SaveMeshNode] the shutdown signal of {Path} faulted: a failed save is no longer retried at once "
                + "when the hub shuts down, only by its pause or the dispose flush", path));

    internal sealed class PendingOwnSave
    {
        private volatile MeshNode? latest;
        // Not volatile: written through Volatile/Interlocked, which a volatile field would refuse
        // to take by ref (CS0420).
        private MeshNode? requested;
        // The settle of the most recently QUEUED store write (one Unit once it terminates, either
        // way). Swapped under queueGate together with the write's ticket, so concurrent enqueuers
        // still form one chain and a later ticket is always a later turn.
        private IObservable<Unit> lastWrite = Observable.Return(Unit.Default);

        /// <summary>Latest own-node state that passed the sampler's gates (candidate for save).</summary>
        public void Track(MeshNode node) => latest = node;

        /// <summary>
        /// Adopts <paramref name="committed"/> — the own node as the hub's AUTHORITATIVE store holds
        /// it at teardown — as the latest state when it is NEWER than everything the sampler tracked
        /// and than the persisted snapshot. Returns whether it was adopted.
        ///
        /// <para>🚨 The sampler tracks emissions of the REDUCED own-node stream, which lives on its own
        /// <c>sync/</c> hub. The host's DisposeHostedHubs phase disposes that hub and the store's hub
        /// in PARALLEL, so an own write still queued on the store's hub when the reduced stream's hub
        /// has already gone commits to the store and is never emitted to the tracker. The flush then
        /// read the older tracked state, and the committed write was lost on recycle. Reading the
        /// store itself closes that: by the ShutDown phase every hosted hub — the store's included —
        /// has drained its queue, so the store holds every write it accepted.</para>
        ///
        /// <para>Strictly newer only, by the node's own monotonic <see cref="MeshNode.Version"/>: a
        /// state the sampler already tracked, or one that arrived from storage, is never adopted, so a
        /// load is never echoed back. With nothing to compare against (no tracked state and no
        /// persisted snapshot) nothing is adopted.</para>
        /// </summary>
        /// <param name="committed">The own node read from the authoritative store, or null.</param>
        /// <param name="persistedSnapshot">The latest instance known to be persisted.</param>
        /// <returns><c>true</c> when <paramref name="committed"/> became the latest state.</returns>
        public bool TrackCommitted(MeshNode? committed, MeshNode? persistedSnapshot)
        {
            if (committed is null)
                return false;
            var tracked = latest;
            if (tracked is null && persistedSnapshot is null)
                return false;
            var baseline = Math.Max(tracked?.Version ?? long.MinValue, persistedSnapshot?.Version ?? long.MinValue);
            if (committed.Version <= baseline)
                return false;
            latest = committed;
            return true;
        }

        /// <summary>Marks <paramref name="node"/>'s save as dispatched — its
        /// <c>SaveMeshNodeRequest</c> was ACCEPTED by the hub (not rejected by the
        /// teardown guard), so the inbox will process it before the FIFO-ordered
        /// phase-advance <c>ShutdownRequest</c>s and the storage write runs on the
        /// mesh IO pool, which outlives the hub.</summary>
        public void MarkRequested(MeshNode node) => Volatile.Write(ref requested, node);

        private readonly ISubject<Unit> _refusalNudges = Subject.Synchronize(new Subject<Unit>());

        /// <summary>Nudges the sampler to post the latest unsaved state (see <see cref="OnSealRefusedSave"/>).</summary>
        public void NudgeAfterRefusal() => _refusalNudges.OnNext(Unit.Default);

        /// <summary>The nudges <see cref="NudgeAfterRefusal"/> sends; merged into the sampler's triggers.</summary>
        public IObservable<Unit> RefusalNudges => _refusalNudges.AsObservable();

        /// <summary>How many times one state's failed store write is retried on its own.</summary>
        internal const int MaxFailedSaveRetries = 10;

        /// <summary>The pause before retry <paramref name="retry"/> (1-based): 5 s, doubling, at most 5 min.</summary>
        internal static TimeSpan FailedSaveRetryPause(int retry)
            => TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Max(0, retry - 1))));

        private readonly ISubject<TimeSpan> _failedSaveRetries = Subject.Synchronize(new Subject<TimeSpan>());
        private readonly object retryGate = new();
        private MeshNode? lastFailed;
        private int failedRetries;
        private bool shuttingDown;

        /// <summary>The pauses <see cref="ScheduleFailedSaveRetry"/> asks for; the sampler waits them out and posts again.</summary>
        public IObservable<TimeSpan> FailedSaveRetries => _failedSaveRetries.AsObservable();

        /// <summary>
        /// Asks the sampler to post the latest unsaved state again after a pause, because the STORE failed
        /// the write of <paramref name="node"/> (#9040). A payload-free nudge like
        /// <see cref="NudgeAfterRefusal"/>: the sampler stays the one poster and reads the newest state at
        /// its tick, so a state saved meanwhile is not written again. The budget is per state — a newer
        /// state starts afresh — and never resets while the same state keeps failing.
        /// </summary>
        /// <param name="node">The exact instance whose write failed, already un-marked.</param>
        /// <returns>The pause — zero once the hub is shutting down — or null when this state's
        /// <see cref="MaxFailedSaveRetries"/> are used up.</returns>
        public TimeSpan? ScheduleFailedSaveRetry(MeshNode node)
        {
            TimeSpan pause;
            lock (retryGate)
            {
                if (!ReferenceEquals(lastFailed, node))
                {
                    lastFailed = node;
                    failedRetries = 0;
                }

                if (failedRetries >= MaxFailedSaveRetries)
                    return null;
                failedRetries++;
                pause = shuttingDown ? TimeSpan.Zero : FailedSaveRetryPause(failedRetries);
            }

            _failedSaveRetries.OnNext(pause);
            return pause;
        }

        /// <summary>
        /// The hub starts shutting down: a state waiting out its retry pause is due NOW, and so is one whose
        /// write fails from here on. 🚨 Neither the pause nor the dispose flush may decide this: the flush runs
        /// only once the hub has finished quiescing, and a silo stop can dispose the write lanes before that
        /// (MeshWeaver#9684) — the state was then refused, and lost with the pod. A retry without a pause still
        /// counts against <see cref="MaxFailedSaveRetries"/>, so a store that stays down is not asked for ever;
        /// the dispose flush stays the last attempt. A hub with no failed save is not nudged. Nothing waits for this.
        /// </summary>
        public void RetryFailedSaveNow()
        {
            lock (retryGate)
            {
                shuttingDown = true;
                if (lastFailed is null)
                    return;
            }

            if (TakeUnsaved() is not null)
                _failedSaveRetries.OnNext(TimeSpan.Zero);
        }

        /// <summary>
        /// The store write of <paramref name="node"/> FAILED: un-mark it, so the latest state reads
        /// as unsaved again and the dispose flush re-attempts it. A no-op — returning false — when
        /// a newer save has been requested since, which supersedes this one.
        /// </summary>
        /// <param name="node">The exact instance whose save was marked requested.</param>
        /// <returns>True when the failed save was still the requested one and is now pending again.</returns>
        public bool MarkWriteFailed(MeshNode node)
            => ReferenceEquals(Interlocked.CompareExchange(ref requested, null, node), node);

        /// <summary>
        /// Queues one store write of this node behind every write queued before it: <paramref name="write"/>
        /// is subscribed only once the previous write has TERMINATED (succeeded or failed), so this
        /// node's writes reach the store one at a time and in order — an older write can never land
        /// after a newer one, nor after the dispose flush, which is queued here too. Eager, like
        /// <c>IoPoolExtensions.Run</c>: the chain feeds a <see cref="ReplaySubject{T}"/> that replays
        /// the write's own outcome (its error included) to whoever subscribes, now or later. Not a
        /// retry: a failed write settles the slot and the next one runs.
        /// </summary>
        /// <param name="write">The cold write; invoked when its turn comes.</param>
        /// <returns>The write's outcome, replayed.</returns>
        /// <remarks><para>When <paramref name="supersedableAtVersion"/> is given, the write is SKIPPED at
        /// its turn if a later supersedable write of a state at least as new is queued behind it.</para>
        /// <para>🚨 <b>Why.</b> The sampler enqueues one write per sampled state (every 200 ms while the
        /// node changes), and the store runs one partition's writes one at a time on a serial lane. When
        /// the lane is slower than the node changes — a hot agent thread on a loaded database — this
        /// node's queue grows by one full-row write per sample, and every one of them ran, in order,
        /// though each is a whole snapshot that the next one replaces. On control (MeshWeaver#9034)
        /// thread nodes reached queue depths in the hundreds: the database spent its CPU writing states
        /// nobody would read, and each pod shutdown failed the whole backlog — one Error line per queued
        /// version, 94,042 of them in eight hours. A skipped write's state is covered by the write that
        /// superseded it, and the dispose flush still writes whatever was not persisted.</para>
        ///
        /// <para>The condition is deliberately narrow: only a later write at the same or a higher
        /// <see cref="MeshNode.Version"/> supersedes (a deferred re-post of an OLDER state never skips a
        /// newer one), and the dispose flush is never supersedable.</para></remarks>
        /// <param name="supersedableAtVersion">The version of the state this write persists, or null for
        /// a write that must always run. A skipped write completes without a value.</param>
        public IObservable<Unit> Enqueue(Func<IObservable<Unit>> write, long? supersedableAtVersion = null)
        {
            var outcome = new ReplaySubject<Unit>();
            var settled = outcome
                .Materialize()
                .Where(n => n.Kind != NotificationKind.OnNext)
                .Select(_ => Unit.Default)
                .Take(1);
            IObservable<Unit> previous;
            long ticket;
            // Ticket and chain position are taken together, so a later ticket is always a later turn.
            lock (queueGate)
            {
                ticket = ++enqueued;
                if (supersedableAtVersion is { } queuedVersion
                    && (newestSupersedable is not { } newest || queuedVersion >= newest.Version))
                    newestSupersedable = (ticket, queuedVersion);
                previous = lastWrite;
                lastWrite = settled;
            }
            var turn = Observable.Defer(() =>
            {
                if (supersedableAtVersion is { } version && IsSuperseded(ticket, version))
                {
                    Interlocked.Increment(ref skippedWrites);
                    return Observable.Empty<Unit>();
                }
                return write();
            });
            previous.IgnoreElements().Concat(turn).Subscribe(outcome);
            return outcome;
        }

        private bool IsSuperseded(long ticket, long version)
        {
            lock (queueGate)
                return newestSupersedable is { } newest && newest.Ticket > ticket && newest.Version >= version;
        }

        private readonly object queueGate = new();
        private long enqueued;
        private (long Ticket, long Version)? newestSupersedable;
        private long skippedWrites;

        /// <summary>How many queued writes were skipped because a newer queued state superseded them.</summary>
        public long SkippedWrites => Interlocked.Read(ref skippedWrites);

        /// <summary>The latest gated state whose save was never dispatched — or null when
        /// everything the sampler saw has a dispatched save. Reference identity is exact
        /// here: <c>Sample</c> forwards the same instance the gate chain stamped.</summary>
        private MeshNode? persisted;

        /// <summary>
        /// Records that <paramref name="node"/>'s store write SUCCEEDED (or was superseded by a newer
        /// durable row). The final flush trusts only this — never a dispatch reservation (#6856).
        /// </summary>
        public void MarkPersisted(MeshNode node) => Volatile.Write(ref persisted, node);

        /// <summary>
        /// The latest tracked state that is not known to be PERSISTED — what the dispose-time flush
        /// writes. 🚨 A save reserved for dispatch is NOT persisted: its post can still be rejected
        /// (the hub began shutting down) after this flush decided, and a flush that trusted the
        /// reservation would leave an acknowledged state unsaved for good (#6856).
        /// </summary>
        public MeshNode? TakeUnpersisted()
        {
            var l = latest;
            return l is null || ReferenceEquals(l, Volatile.Read(ref persisted)) ? null : l;
        }

        private MeshNode? unanswered;

        /// <summary>
        /// Remembers that a write of <paramref name="node"/> ended before the store answered, so the store may
        /// hold it. It stays true whatever a later attempt meets: a closed write lane says nothing about the
        /// write that was cut off before it.
        /// </summary>
        /// <param name="node">The exact tracked instance that was being written.</param>
        /// <param name="ex">How its write ended.</param>
        public void NoteFailure(MeshNode node, Exception ex)
        {
            if (ex.LeavesTheOutcomeOpen())
                Volatile.Write(ref unanswered, node);
        }

        /// <summary>Whether the store may hold <paramref name="node"/> although no write of it was confirmed.</summary>
        /// <param name="node">The tracked instance, or null.</param>
        /// <returns>True when an earlier write of it was cut off (<see cref="NoteFailure"/>).</returns>
        public bool MayBeStored(MeshNode? node)
            => node is not null && ReferenceEquals(node, Volatile.Read(ref unanswered));

        public MeshNode? TakeUnsaved()
        {
            var l = latest;
            return l is null || ReferenceEquals(l, Volatile.Read(ref requested)) ? null : l;
        }
    }


    /// <summary>200 ms <see cref="Observable.Sample{TSource}(IObservable{TSource}, TimeSpan)"/>
    /// window for the persistence subscriber on the own-MeshNode stream:
    /// rapid editor-style updates collapse to one save per window, latest wins.</summary>
    private static readonly TimeSpan SaveSampleInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Resolves the static node SERVED at <paramref name="hubPath"/>: the first
    /// non-<see cref="MeshNode.IsDefinitionOnly"/> static node across every registered
    /// <see cref="IStaticNodeProvider"/> whose <see cref="MeshNode.Path"/> matches
    /// (case-insensitive). Definition-only type-defs (DB-synced NodeType catalogs) are
    /// skipped — Postgres owns the runtime node at their path
    /// (Doc/Architecture/NodeTypeCatalogs.md).
    ///
    /// <para>This is the ONE resolution shared by <see cref="MeshDataSource.WithMeshNodes"/>
    /// (which serves a matching node via <c>WithInitialData</c>, bypassing persistence
    /// entirely) and the persistence-sampler gate in <see cref="SubscribeToOwnDeletion"/>
    /// (which must NOT auto-persist such a node — its path routes to a partition schema
    /// that is by design never provisioned, and a persisted echo is never served back by
    /// this hub). Keeping both on the same lookup guarantees "served static" ⇔ "not
    /// auto-persisted" can never drift apart.</para>
    /// </summary>
    /// <remarks>Thin alias over <see cref="StaticNodeProviderExtensions.FindServedStaticNode"/> —
    /// the ONE definition, shared with the create path and the plugin installer's shadowing
    /// pre-flight so every "who serves this path" seam answers identically (#1209).</remarks>
    internal static MeshNode? FindServedStaticNode(IServiceProvider serviceProvider, string hubPath)
        => serviceProvider.FindServedStaticNode(hubPath);

    /// <summary>
    /// Emits a diagnostic that can NEVER take down its caller — the ONLY sanctioned way to log from
    /// an error path in this file (a <c>catch</c> body or an Rx <c>onError</c> handler).
    ///
    /// <para>🚨 Why the empty catch here is legitimate, and why it is the only one allowed:
    /// resolving and using a logger is itself fallible. <c>GetService&lt;ILoggerFactory&gt;()</c> and
    /// <c>CreateLogger(...)</c> both throw <c>ObjectDisposedException</c> once the container is
    /// disposing, and a provider can throw on write if the sink is gone. On an error path the
    /// caller is ALREADY handling a failure, so a throwing logger converts a handled fault into an
    /// unhandled one — thrown out of a catch block or out of an Rx onError, where nothing is left
    /// to observe it. During hub teardown or a re-entrant hub build (see SubscribeToOwnDeletion)
    /// that is precisely when logging is least available and a secondary throw is most damaging.</para>
    ///
    /// <para>This swallow hides ONLY a logging failure — never the original error, which the caller
    /// has already dealt with. It is deliberately the single place that risk is absorbed, instead of
    /// an empty catch at every call site.</para>
    /// </summary>
    private static void TryLogWarning(IMessageHub hub, Exception error, string message, params object?[] args)
    {
        try
        {
            hub.ServiceProvider.GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(MeshDataSource))
                .LogWarning(error, message, args);
        }
        catch
        {
            // Intentionally empty — see the note above. Logging must not be able to escalate.
        }
    }

    /// <summary>
    /// Reactive wrapper so the own-node subscription runs as a BuildupAction (on
    /// <c>InitializeHubRequest</c>) rather than a SyncBuildupAction (inside
    /// <c>MessageHubConfiguration.Build</c>). A named static method, not a lambda: the observable
    /// <c>WithInitialization</c> overload de-duplicates on DELEGATE IDENTITY, and a fresh lambda
    /// per configurator call would stack N subscriptions instead of collapsing to one.
    /// <para>
    /// Skipped entirely on a <see cref="TransientNodeProbe"/> hub — see
    /// <see cref="AsTransientNodeProbe"/> for why a probe must not run the node control plane.
    /// </para>
    /// </summary>
    private static IObservable<Unit> SubscribeToOwnDeletionInit(IMessageHub hub)
    {
        if (hub.Configuration.Get<TransientNodeProbe>() is not null)
            return Observable.Return(Unit.Default);

        SubscribeToOwnDeletion(hub);
        return Observable.Return(Unit.Default);
    }

    /// <summary>
    /// Reclaims this node's collectible <c>NodeAssemblyLoadContext</c>(s) at the only point where no
    /// thread can still be executing their compiled types. Which point that is depends on WHY the
    /// node hub is disposing, so the callback picks between two:
    ///
    /// <list type="bullet">
    /// <item><b>The mesh is alive</b> (prod steady state: the node was deleted, its hub evicted or
    ///   recycled). Nothing else is going to tell us it is safe and the mesh may run for months, so
    ///   unload NOW — deferring would leak this ALC for the process lifetime, which is exactly the
    ///   late-project CI OOM / GC-stall this hook was added to fix. No mesh-wide teardown is in
    ///   progress, so no <see cref="IoPoolRegistry.DrainAll()"/> is pending behind us.</item>
    /// <item><b>The mesh is tearing down.</b> This callback runs from <c>MessageHub.DisposeImpl</c>,
    ///   i.e. STRICTLY BEFORE <see cref="IMessageHub.DisposalCompleted"/> — but the pooled
    ///   layout-render leaves that execute this node's compiled types are cancelled and JOINED only
    ///   by <see cref="IoPoolRegistry.DrainAll()"/>, which every teardown orchestrator runs AFTER
    ///   <c>DisposalCompleted</c> (<c>MeshTeardownExtensions.WaitForDisposalAndIoDrainAsync</c>,
    ///   <c>MonolithMeshTestBase</c>, <c>HubTestBase</c>). Unloading here therefore frees the
    ///   LoaderAllocator out from under a leaf still inside <c>IoPool.SubscribeThroughPool</c>, and
    ///   its next read of a NodeType-compiled type's GC statics is an
    ///   <c>AccessViolationException</c> → SIGABRT (issue #613). So we hand the unload to
    ///   <see cref="MeshTeardownSignal"/>, which fires only after every drain phase — precisely the
    ///   role its own documentation assigns it ("everything that must not run before teardown truly
    ///   ends — disposing the service scope, unloading node ALCs — subscribes here").</item>
    /// </list>
    ///
    /// <para>With no <see cref="MeshTeardownSignal"/> registered there is no terminal signal to wait
    /// for, so we keep the immediate unload rather than leak: a never-reclaimed ALC is the
    /// regression this hook exists to prevent.</para>
    /// </summary>
    private static void UnloadNodeAssemblyContexts(
        ICompilationCacheService compilationCache,
        string sanitizedNodeName,
        IMessageHub meshHub,
        MeshTeardownSignal? teardownSignal)
    {
        if (teardownSignal is null || !meshHub.IsDisposing)
        {
            compilationCache.UnloadNodeContexts(sanitizedNodeName);
            return;
        }

        // ReplaySubject(1)-backed and completing, so this subscription releases itself as soon as
        // the report arrives — and a subscriber that attaches after teardown already finished still
        // gets it immediately (never a silently-skipped unload).
        teardownSignal.Completed
            .Subscribe(_ => compilationCache.UnloadNodeContexts(sanitizedNodeName));
    }

    /// <summary>
    /// Releases a hub's NodeType-assembly lease under the SAME phase rule as
    /// <see cref="UnloadNodeAssemblyContexts"/>, and for the same reason: releasing the last lease
    /// is what runs the deferred <c>Unload</c>, so doing it inline from
    /// <c>MessageHub.DisposeImpl</c> would free the LoaderAllocator before
    /// <see cref="IoPoolRegistry.DrainAll()"/> has joined the pooled leaves still running that
    /// assembly's code (issue #613 — AccessViolation → SIGABRT). Mesh alive ⇒ release now, so a
    /// long-lived process reclaims the ALC as soon as its last user is gone. Mesh tearing down ⇒
    /// hand it to <see cref="MeshTeardownSignal"/>, which fires after every drain phase.
    /// </summary>
    private static void ReleaseNodeTypeLease(
        IDisposable lease, IMessageHub meshHub, MeshTeardownSignal? teardownSignal)
    {
        if (teardownSignal is null || !meshHub.IsDisposing)
        {
            lease.Dispose();
            return;
        }

        // ReplaySubject(1)-backed and COMPLETING, so this subscription releases itself as soon as
        // the report arrives (and a subscriber attaching after teardown finished still gets it) —
        // the same self-releasing shape UnloadNodeAssemblyContexts relies on, so nothing is rooted.
        // The error arm is not decoration: a faulted signal would otherwise leave the lease held
        // for the process lifetime, which is the ALC leak this whole mechanism exists to bound —
        // so release on error too, and say so.
        teardownSignal.Completed.Subscribe(
            _ => lease.Dispose(),
            ex =>
            {
                // 🚨 RELEASE FIRST, LOG SECOND — A DIAGNOSTIC MUST NEVER PREVENT THE CLEANUP IT
                // DESCRIBES (#5064). Control reaches this method only when `meshHub.IsDisposing`
                // is already true (the guard above returned otherwise), so this arm runs while the
                // hub's service scope is being closed underneath it and the resolve below
                // can throw `ObjectDisposedException: … this LifetimeScope … has already been
                // disposed`. With the resolve ahead of the release, that throw propagated out of
                // the Rx error handler and `lease.Dispose()` never ran — so the collectible
                // AssemblyLoadContext stayed held for the process lifetime, which is precisely the
                // ALC leak this whole mechanism exists to bound. One statement of ordering removes
                // that: the release cannot be skipped, and a lost warning is all a dead scope costs.
                //
                // 🚨 And the resolve deliberately stays HERE rather than being hoisted to the top
                // of the method, which is the correction applied to the other sites in #5064.
                // Hoisting it would put the same possible throw AHEAD of the release on EVERY
                // path — including the normal-completion one, which does not resolve at all today
                // — turning a lost log line into a guaranteed leak. The same precedent is already
                // in `HostedHubsCollection.ReadOwnerCause`: a best-effort teardown diagnostic is
                // read where it is needed and is never allowed to fault the teardown.
                lease.Dispose();
                meshHub.ServiceProvider.GetService<ILogger<MeshDataSource>>()?.LogWarning(ex,
                    "Teardown signal faulted before the NodeType assembly lease was released — "
                    + "releasing it now so the collectible context is not held for the process lifetime");
            });
    }

    private static IObservable<MeshNode> ReopenedOwnNode(IMessageHub hub, IWorkspace workspace, string subscriber)
        => ActivityControlPlaneExtensions.ReopenAfterFault<MeshNode>(
            hub, () => workspace.GetMeshNodeStream(),
            hub.ServiceProvider.GetService<ILogger<MeshDataSource>>(), subscriber, throughShutdown: true);

    private static void SubscribeToOwnDeletion(IMessageHub hub)
    {
        var cache = hub.ServiceProvider.GetService<OwnNodeCache>();
        if (cache == null)
            return;

        // Mesh-scoped "delete wins" tombstone. The owning hub's storage.Changes handler below
        // records/clears this so a per-node hub that (re)activates AFTER a delete can see the
        // delete and drop its resurrecting activation-save (MeshNodeTypeSource.UpdateImpl) —
        // the per-hub cache.IsDeleted only covers THIS hub instance. See RecentlyDeletedRegistry.
        var recentlyDeleted = hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();

        // Long-standing subscription to the own-node reducer: every new emission
        // updates the cache and feeds the persistence sampler. No Take(1); the
        // cache stays current for the hub's entire lifetime, so the read
        // pipeline can read it synchronously.
        try
        {
            var workspace = hub.GetWorkspace();
            // 🚨 Re-opened after a fault (#10146): these subscriptions live as long as the hub and nothing
            // else would open them again. Without it one fault ended the sampler, and every later own
            // write that is not flushed on commit existed only in memory. They keep delivering while the
            // hub shuts down: a quiescing hub still accepts and acknowledges writes.
            var ownStream = ReopenedOwnNode(hub, workspace, "Own-node persistence");

            var nodeSub = ownStream
                .Subscribe(node => cache.Current = node, _ => { });
            hub.RegisterForDisposal(nodeSub);

            // 🚨 Memory: reclaim this node's compiled assembly when the node hub
            // disposes. CompilationCacheService is a top-level singleton whose root
            // container is NEVER disposed in tests (TestBase deliberately skips SP
            // dispose — it broke 40+ tests reading singletons post-dispose) and lives
            // for the whole process in prod. So a node's collectible
            // NodeAssemblyLoadContext would otherwise survive long after its hub is
            // gone, accumulating across every compile and driving the late-project CI
            // OOM / GC-stall. RegisterForDisposal fires on hub teardown regardless of
            // SP disposal, so unloading here gives each ALC a per-node lifetime — the
            // disk release artifacts stay on the shared cache mount for cheap reload.
            var compilationCache = hub.ServiceProvider.GetService<ICompilationCacheService>();
            if (compilationCache != null)
            {
                var sanitizedNodeName = compilationCache.SanitizeNodeName(hub.Address.Path);
                // Captured HERE, during buildup, while the parent scope is guaranteed alive.
                // MessageHubConfiguration.ParentHub re-resolves from ParentServiceProvider, which is
                // routinely already torn down by the time a disposal callback runs (see the
                // parentAddress note in MessageHub.DisposeImpl) — so the mesh hub and the terminal
                // signal must both be resolved now, not from inside the callback.
                var meshHub = hub.GetMeshHub();
                var teardownSignal = hub.ServiceProvider.GetService<MeshTeardownSignal>();
                hub.RegisterForDisposal(_ =>
                    UnloadNodeAssemblyContexts(compilationCache, sanitizedNodeName, meshHub, teardownSignal));

                // 🚨 …and the OTHER half of that ownership: the ALC unloaded above belongs to a
                // NODE TYPE, and every INSTANCE hub of that type executes the same assembly. So an
                // instance hub leases its NodeType's context for its whole lifetime, and the
                // NodeType hub's disposal (or a recompile's superseded-context eviction) defers the
                // unload until the last of them is gone. Without the lease the unload raises
                // Unloading under live hubs, TypeRegistry drops the types, and every
                // Workspace.GetStream<T>() on those hubs throws "Type T is unknown." for the rest of
                // their life — the /Store outage, pinned by NodeTypeAlcSharedWithInstancesTest.
                // Reclaim is unaffected: Unload is cooperative, so the context could not have been
                // collected while those hubs held references to its types anyway.
                //
                // 🚨 RELEASING the lease is itself phase-sensitive, because releasing the LAST one
                // is what performs the deferred Unload — so a bare RegisterForDisposal(lease) would
                // free the LoaderAllocator from inside MessageHub.DisposeImpl, i.e. BEFORE
                // DisposalCompleted and therefore before IoPoolRegistry.DrainAll() joins the pooled
                // leaves still executing this ALC's compiled types. That is issue #613's phase
                // inversion exactly (AccessViolation → SIGABRT), re-entered through the lease. It
                // has to obey the same rule as the unload above, so it goes through the same gate.
                var nodeTypeLease = new SerialDisposable();
                hub.RegisterForDisposal(_ =>
                    ReleaseNodeTypeLease(nodeTypeLease, meshHub, teardownSignal));
                hub.RegisterForDisposal(ownStream
                    .Select(node => node?.NodeType)
                    .Where(nodeType => !string.IsNullOrWhiteSpace(nodeType))
                    // 🚨 Take(1) is correct here and is NOT the freeze-the-binding kind: this feeds
                    // a one-shot lease acquisition, not a live view. The lease cannot go stale
                    // either — a node whose NodeType CHANGES is recycled by NodeTypeRebindWatcher,
                    // so this hub (and with it this lease) dies rather than holding a lease on the
                    // type it no longer is.
                    .Take(1)
                    // SerialDisposable, not SingleAssignmentDisposable: a hub torn down before its
                    // own node arrives has already disposed this, and assigning then releases the
                    // lease immediately instead of throwing.
                    .Subscribe(
                        nodeType => nodeTypeLease.Disposable =
                            compilationCache.LeaseNodeContexts(compilationCache.SanitizeNodeName(nodeType!)),
                        ex => hub.ServiceProvider.GetService<ILogger<MeshDataSource>>()?
                            .LogWarning(ex, "Could not lease the NodeType assembly context for {Path}",
                                hub.Address.Path)));
            }

            // 🚨 Memory: same per-node reclaim for the LSP workspace cache. The language service is a
            // singleton whose _cache holds one AdhocWorkspace — a full Roslyn CSharpCompilation +
            // SyntaxTrees + symbol graph — per NodeType path, never evicted once queried. Drop this
            // node's entry on hub teardown so that managed Roslyn heap (the 619 MB memex managed leak)
            // is released with the node instead of held for the process lifetime. No-op for nodes the
            // language service never cached.
            var languageService = hub.ServiceProvider.GetService<IMeshLanguageService>();
            if (languageService != null)
                hub.RegisterForDisposal(_ => languageService.Evict(hub.Address.Path));

            // Persistence sampler: posts SaveMeshNodeRequest to the per-node
            // hub at most every SaveSampleInterval, with the latest version of
            // the own MeshNode. The handler subscribes to IStorageAdapter.SaveNode
            // (already async at the storage adapter); this pipeline never blocks.
            // DistinctUntilChanged() uses MeshNode's record value-equality so
            // routing-stream echoes (same content) are dropped while genuine
            // edits (changed Name / Content / etc.) pass through even when
            // Version is unchanged — the workspace doesn't auto-bump Version
            // on every UpdateImpl, so a Version-only key would silently drop
            // edits that didn't go through a Version-bumping write path.
            // 🚨 cache.IsDeleted gate is required: after a Delete, the workspace
            // reducer can still emit the cached MeshNode (the reducer doesn't
            // tombstone the value), and Sample buffers the last value through the
            // 200 ms window. Without this guard, the per-node hub re-writes the
            // node to storage ~150 ms after a recursive parent delete removes it,
            // breaking Recursive_Delete_RemovesEntireSubtree (the sibling
            // children-check then fails with "has children").
            // 🚨 Install the persistence sampler via a STATIC local function so its Subscribe closure
            // captures ONLY its parameters — never this method's `hub`. Observable.Sample arms a
            // PERIODIC timer on the global DefaultScheduler (a process-wide TimerQueue root); for a hub
            // abandoned at RunLevel=1 (a partial activation that never reaches teardown, so the
            // RegisterForDisposal below never fires) that timer keeps the closure — and through it the
            // hub — alive forever (the recurring MeshHub_IsCollected leak: TimerQueue → PeriodicTimer →
            // Sample<MeshNode> → … → MessageHub). Holding `hub` weakly INSIDE a non-static lambda is NOT
            // enough: the lambda also captures the method's OUTER closure (which holds `hub` for the
            // RegisterForDisposal / compile-watcher uses below), transitively pinning the hub. A
            // `static` local function cannot capture the enclosing scope, so the hub is referenced
            // solely by the WeakReference and an abandoned hub stays collectable; a live hub is kept
            // reachable via the mesh/cache so sampling persists normally; the sampler self-disposes
            // once the hub is collected, and on a DISPOSING hub (past Started) it stops posting but
            // keeps tracking so the dispose-time FlushPendingOwnSave persists the latest state —
            // teardown's DisposeImpl bounds the chain's lifetime via RegisterForDisposal(saveSub).
            static IDisposable InstallPersistenceSampler(
                IObservable<MeshNode> own, IObservable<System.Reactive.Unit> resumeNudges, OwnNodeCache nodeCache,
                WeakReference<IMessageHub> weakHub, TimeSpan interval,
                PendingOwnSave pending)
            {
                var sub = new System.Reactive.Disposables.SingleAssignmentDisposable();
                sub.Disposable = OwnSaveTicks(own
                    // 🚨 Initial-load echo suppression: a state that ARRIVED from
                    // persistence/routing (reference-identical to PersistedSnapshot,
                    // stamped by MeshNodeTypeSource.BuildInstanceCollection) is already
                    // durable — a load is a READ and must not write storage. Before this
                    // gate, pure activation re-saved the just-loaded node 200 ms later,
                    // which both churned every FS-persisted file on activation and
                    // persisted the content-narrowing loss when the content had
                    // materialized through a narrower registered type. Local writes are
                    // fresh instances (UpdateImpl `with`-stamps; patches deserialize),
                    // so they always pass; an identity-breaking hop fails open to a
                    // redundant (lossless) echo. See OwnNodeCache.PersistedSnapshot.
                    .Where(n => n != null && !nodeCache.IsDeleted
                        && !ReferenceEquals(n, nodeCache.PersistedSnapshot))
                    .DistinctUntilChanged(),
                        resumeNudges, pending, ticks: null, interval)
                    .Subscribe(node =>
                    {
                        if (nodeCache.IsDeleted) return;
                        if (!weakHub.TryGetTarget(out var saveHub))
                        {
                            // Hub collected (abandoned at RunLevel=1, never disposed) — stop
                            // sampling so the TimerQueue releases the chain.
                            sub.Dispose();
                            return;
                        }
                        if (saveHub.RunLevel > MessageHubRunLevel.Started)
                        {
                            // Hub is tearing down (Quiescing or later). Do NOT post — the inbox
                            // may already reject it — and do NOT self-dispose: the chain must
                            // keep tracking quiesce-window writes (a PatchDataRequest is still
                            // processed and ACKED during Quiescing), and `sub.Dispose()` here once
                            // silently DISCARDED the pending save — half of the
                            // acked-write-lost-on-recycle defect (CI run 30068597014). Teardown
                            // bounds the chain's lifetime: DisposeImpl disposes it via the
                            // RegisterForDisposal(saveSub) registration.
                            // 🚨 WRITE it, now (MeshWeaver#9684) — do not leave it to the dispose flush
                            // alone. That one runs only when the hub has finished quiescing, which can
                            // take longer (up to ~42 s) than a silo stop waits before it disposes the
                            // write lanes: the flush was then refused and the acknowledged state lost.
                            FlushWhileDisposing(saveHub, nodeCache, pending);
                            return;
                        }
                        // Per-node hub auto-persists its OWN MeshNode on every change. SaveMeshNodeRequest
                        // is [SystemMessage] (PostPipeline accepts a null AccessContext — per-node hub
                        // self-write); no ImpersonateAsHub stamping (the hub address polluted CreatedBy via
                        // the AsyncLocal leak, fixed 2026-05-22). See AccessContextPropagation.md.
                        // 🚨 A PATCH-driven change is already durable when this fires — the post-commit
                        // flush wrote it and the caller's ack chained off that write. The duplicate is
                        // dropped in HandleSaveMeshNode against PostCommitFlushRegistry, NOT here:
                        // this gate chain runs in the same synchronous fan-out as the flush (and, having
                        // subscribed at hub init, runs BEFORE it), so nothing the flush stamps can be
                        // visible at this point. The handler reads the mark after the flush settled (#1249).
                        // Only a delivery the hub ACCEPTED counts as dispatched — Post returns
                        // Failed("Hub is shutting down") from the hoisted teardown guard when the
                        // RunLevel flipped between our check above and the post. An accepted
                        // delivery is FIFO-ordered ahead of the phase-advance ShutdownRequests,
                        // so its handler runs and the storage write lands on the IO pool.
                        // 🚨 WasAcceptedForDelivery, not `!= Failed` (MeshWeaver#1174): a post the
                        // intake DROPPED comes back Ignored, and the reservation is rolled back.
                        DispatchOwnSave(pending, node,
                            n => saveHub.Post(new SaveMeshNodeRequest(n)) is { WasAcceptedForDelivery: true });
                    });
                return sub;
            }

            // Static: captures no hub (only the registry, the cache and the pending-save tracker), so
            // the subscription the sampler holds on the mesh singleton's subject cannot pin a hub.
            static IObservable<System.Reactive.Unit> SealRefusedSaveNudges(
                RecentlyDeletedRegistry? registry, OwnNodeCache nodeCache, string path)
                => registry is null
                    ? Observable.Never<System.Reactive.Unit>()
                    // The end of the LAST deletion guard on the path — a seal's lift or a subtree / row
                    // deletion scope's end — never one kind only (#6856). A NUDGE, never a snapshot:
                    // the sampler reads the newest state itself.
                    : registry.DeletionGuardsLifted(path).Where(_ => !nodeCache.IsDeleted);

            // 🚨 The sampler is ONLY for persistence-backed hubs. A hub whose own MeshNode is
            // served from a static source (WithMeshNodes' WithInitialData branch: AddMeshNodes
            // built-in type definitions like Code/Markdown/User, static partition definitions)
            // has NO persistence backing — the static source wins again on every activation, so
            // a persisted echo is never read back by this hub. Auto-persisting it anyway was the
            // boot-time 42P01 noise on every portal start: a type-def path routes to a Postgres
            // schema named after the lowercased type (code/markdown/user) that is BY DESIGN never
            // provisioned (schema creation is gated to partition-owning creates — the ghost-schema
            // invariant), so every boot logged `SaveMeshNode failed … relation "code.mesh_nodes"
            // does not exist`. On FileSystem it littered degraded duplicates (delegate-typed
            // HubConfiguration and default-suppressed fields are lost on serialisation) that
            // shadow the static definition in persistence-first readers. Static definitions are
            // never auto-persisted — Doc/Architecture/NodeTypeCatalogs.md. Same resolution as
            // WithMeshNodes (FindServedStaticNode) so serving and persisting stay in lockstep.
            if (FindServedStaticNode(hub.ServiceProvider, hub.Address.Path) is null)
            {
                var pending = cache.PendingSave;
                // 🚨 A save the OWNER's delete seal refused (its row guard, #6856) is re-dispatched
                // when the seal lifts without a delete. An own write acknowledged before the seal can
                // reach the sampler while the path is sealed; that write is refused, stays pending, and
                // nothing else would retry it until the next change or the dispose flush. The retry
                // goes THROUGH the sampler, never beside it, so own saves keep one poster and one order.
                var resumeNudges = SealRefusedSaveNudges(
                    hub.ServiceProvider.GetService<RecentlyDeletedRegistry>(), cache, hub.Address.Path);
                var saveSub = InstallPersistenceSampler(
                    ownStream, resumeNudges, cache, new WeakReference<IMessageHub>(hub), SaveSampleInterval, pending);
                hub.RegisterForDisposal(saveSub);
                // Captures the tracker only, never the hub (see InstallPersistenceSampler).
                hub.RegisterForDisposal(RetryFailedSaveOnShutdown(hub.ShuttingDown, pending,
                    hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("MeshWeaver.Graph.SaveMeshNodeHandler"),
                    hub.Address.Path));
                // 🚨 Final flush — the update-path twin of MeshNodeTypeSource's
                // FlushPendingWrites dispose action (which covers creates/deletes). A write
                // that commits and ACKS during the Quiescing window sits in the 200 ms Sample
                // buffer above; without this flush, DisposeImpl disposed the sampler with the
                // save still pending and the ACKED write was durably lost — the reactivated
                // hub loaded the stale persisted version (TwoSiloRecycleConvergenceTest flake,
                // CI run 30068597014: post-recycle patch acked, store never advanced).
                // Registered as a REACTIVE dispose action: the returned observable's write
                // leaf runs on the mesh IO pool (outlives this hub); a fault surfaces through
                // DisposeImpl's [DISPOSE-ACTION] logging, never silently.
                // Block-bodied lambda: binds the Func<IMessageHub, IObservable<Unit>>
                // (reactive dispose action) overload unambiguously — an expression lambda
                // is also convertible to Action<IMessageHub>, which would never subscribe
                // the (cold) flush observable.
                hub.RegisterForDisposal(h =>
                {
                    return FlushPendingOwnSave(h, cache, pending);
                });
            }

            // Per-NodeType compile auto-watcher: fires RunCompile whenever the own
            // MeshNode emits with CompilationStatus = Pending. Replaces the legacy
            // NodeTypeService cache-miss path; the MeshNode property IS the trigger.
            var compilationService = hub.ServiceProvider.GetService<IMeshNodeCompilationService>();
            if (compilationService != null)
            {
                var watcherSub = NodeTypeCompilationHelpers.InstallCompileWatcher(
                    hub, workspace, compilationService);
                hub.RegisterForDisposal(watcherSub);
                // Stream-update release trigger watcher — see
                // RequestViaStreamUpdate.md. Clients flip
                // NodeTypeDefinition.RequestedReleaseAt on the NodeType node
                // and this watcher promotes that into Status=Pending, which
                // the compile watcher above turns into a Roslyn run.
                var releaseReqSub = NodeTypeCompilationHelpers
                    .InstallReleaseRequestWatcher(hub, workspace);
                hub.RegisterForDisposal(releaseReqSub);
                // MeshWeaver#9425 — the clock the release watcher's abandoned-in-flight settle lacked:
                // an in-flight status that outlives the floor with no live owner raises its own request.
                hub.RegisterForDisposal(AbandonedInFlightWatchdog.Install(hub, workspace));
                // #5057 — a release that landed after the settle stopped waiting for it is
                // adopted when it lands: while the own record names an UnreleasedBuildPath, that
                // one path is watched through a synced path: query and the pointer follows it.
                var lateReleaseSub = LateReleaseAdoption.Install(hub, workspace);
                hub.RegisterForDisposal(lateReleaseSub);
                // Sources / IsDirty watcher — discovers source paths via the
                // shared NodeSources synced query (Initial only), then binds
                // to each source path's own MeshNode stream
                // (workspace.GetMeshNodeStream(path)). Every per-path emission
                // (which propagates from the owning hub's OWN-stream via the
                // synchronization protocol) recomputes
                // CurrentSourceVersions on the NodeType's OWN MeshNode.
                // IsDirty derives from CurrentSourceVersions vs
                // CompiledSources at read time — UI affordances (Compile
                // button) and tests observe staleness directly without
                // polling and without dependence on the IDataChangeNotifier
                // change-detection layer.
                var sourcesSub = NodeTypeCompilationHelpers
                    .InstallSourcesWatcher(hub, workspace);
                hub.RegisterForDisposal(sourcesSub);
                // Adopted-build source stamp (#1834). A prebuilt adoption is written
                // CROSS-HUB, so it cannot see this hub's CurrentSourceVersions — it asks
                // (RequestedSourceStampAt) and the owner answers with its own authoritative
                // snapshot. Without it the adopted build is born IsDirty and the release
                // request an install issues one step later recompiles what was just adopted.
                var stampSub = NodeTypeCompilationHelpers
                    .InstallAdoptedSourceStampWatcher(hub, workspace);
                hub.RegisterForDisposal(stampSub);
            }

            // 🚨 NO compile-state mirror here any more (#5389). The phase-1 dual-write of issue
            // #748 copied every NodeType's operational compile members onto the fixed-id
            // satellite {type}/_Activity/compile-state — and phase 2, flipping readers to that
            // satellite, never happened: nothing in the platform or in any node repo reads it
            // (every compile gate and view reads the NodeType node itself). What the write DID
            // do is route one CreateOrUpdateNodeRequest per NodeType through the node-operation
            // hub on every activation and, whenever the state moved (a compile; a framework roll
            // re-stamps every type), ACTIVATED one extra grain per NodeType for a record nobody
            // opens. Measured on
            // memex-cloud: the satellites are the destinations of the boot-time placement
            // timeouts (#5334 — every sample `messagehub/*/_Activity/compile-state`), of the
            // activation faults behind a stalled path resolution (#5531 — six of seven retained samples
            // the same satellite), and the oldest leg of 8 of 51 routing back-pressure crossings
            // after the #5327/#5375 roll; Plugins' gate measured the same writes as the
            // per-package nodeops tax (#4141, closed into #2543 without an answer to "do these
            // need to be N round-trips at all"). They do not — they need to be ZERO.
            // Doc/Architecture/CompileStateSatelliteRetired carries the measurement.
        }
        catch (Exception ex)
        {
            // The EXPECTED case is a workspace with no MeshNodeReference reducer (a hub without
            // MeshDataSource) — leave Current = null and let the pipeline fall through.
            //
            // 🚨 It must still be VISIBLE. This block guards the whole own-node subscription setup
            // above, and that setup is not cheap: `ownStream.Subscribe(...)` synchronously
            // materialises the reduced stream, which can lazily construct ANOTHER hub
            // (HostedHubsCollection.CreateHub → MessageHub..ctor → full type registration). A bare
            // `catch {}` therefore swallowed every failure of a re-entrant hub build during THIS
            // hub's initialization and left the hub running in a partial state with no breadcrumb —
            // which is why the FutuRe.Test SIGSEGV (exit=139, issue #613) has no precursor in any
            // log. Logging here does not change control flow; it just stops the failure being
            // invisible. If the next dump is preceded by this line, the crash has a cause we can
            // name instead of a stack we have to guess from.
            TryLogWarning(hub, ex,
                "Own-node subscription setup failed on {Hub} — OwnNodeCache stays empty and the "
                + "persistence sampler is not installed for this hub", hub.Address);
        }

        // Per-node hub reconciles its own cached state when the mesh hub
        // writes storage directly (HandleCreateNodeRequest / HandleUpdateNodeRequest).
        // Without this bridge, the per-node hub's workspace would stay stale
        // on the pre-write MeshNode and subsequent SubscribeRequests would
        // serve the wrong content. The change-feed Subject lives on the
        // adapter; this hub subscribes to its own path only.
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (storage is null)
            return;
        var ownPath = hub.Address.Path;
        // 🚨 LOOP GUARD: track the node we most recently wrote (via saveSub
        // posting SaveMeshNodeRequest above) and skip notifications that match
        // it. Without this guard, a write that round-trips through the change
        // feed (adapter.Write → _changes.OnNext → this subscriber →
        // stream.Update → ownStream emit → saveSub → SaveMeshNodeRequest →
        // adapter.Write → _changes.OnNext …) spins forever. Each iteration's
        // Update bumps a property (Version, LastModified) so plain Equals
        // doesn't catch it. Locally observed: hub sync/YNizhNpYBUurwYhhyLjfTw
        // emitted UpdateStreamRequest every ~600 ms for 1 h+ in
        // Threading.Test's DelegationWriteCountTest after the VersionWriting
        // Changes-forwarding fix (f28449035) connected the loop.
        // The whole node, not only its version: an echo is the SAME incarnation at the same version.
        // A delete-then-recreate restarts the counter, so the recreate can arrive at exactly the
        // version this hub last held — and suppressing it as an echo left the hub latched deleted
        // over a stored replacement (#9092).
        var lastSelfWrite = new System.Reactive.Subjects.BehaviorSubject<MeshNode?>(null);
        // Re-opened after a fault (#10146): a stale mark would no longer recognise this hub's own echoes.
        var saveEchoSub = ReopenedOwnNode(hub, hub.GetWorkspace(), "Own-write echo mark")
            .Where(n => n is not null)
            .Subscribe(n => lastSelfWrite.OnNext(n));
        hub.RegisterForDisposal(saveEchoSub);

        // 🚨 THE DURABLE FEED DOES NOT ALWAYS CARRY THE NODE — and the notification that arrives
        // WITHOUT one is precisely the CROSS-PROCESS notification this reconcile exists for.
        // `Entity = null` is the CONTRACT of every source whose notification can outrun row
        // visibility: PG's LISTEN/NOTIFY (PostgreSqlChangeListener parses `{path, op}` out of the
        // NOTIFY payload — there is no node in it), the Cosmos change feed, the Snowflake poller
        // ("Entity = null (subscribers re-read…)"). Until this branch existed, every one of them
        // was DISCARDED here, so a mirror in another process could be arbitrarily far behind a
        // rival's write and would never be told (#1440, and the deterministic cross-hub write
        // conflict in #1814).
        //
        // 🚨 The fix is a RE-READ, never a supplement. Populating `Entity` from the payload is the
        // defect StorageAdapterMeshQueryProvider REMOVED (#1250): whenever the supplement changed
        // the outcome, the re-read was the one that was right — the row it re-added was one the
        // read had excluded by RLS, by satellite-table routing (#1193), by a path filter or past
        // the load cap — and it raced row visibility besides. Reading keeps the PROVENANCE the
        // adoption below depends on: what the store returns IS the durable state, by construction.
        //
        // 🚨 It cannot feed itself (the #223 write-storm shape). The trigger's only effects are a
        // READ and an AdoptPersisted, and AdoptPersisted neither mints nor writes — it records the
        // durable version so the persistence sampler and the dispose-time flush both skip it. No
        // write on this path ⇒ no notification of our own to re-trigger it.
        //
        // The subject is deliberately NOT disposed: `delSub` publishes into it, and disposing the
        // subject first would turn a write landing in the teardown window into an
        // ObjectDisposedException thrown back into the adapter's change-feed fan-out — the exact
        // ordering trap the synced-query pipelines document. An OnNext into a subject whose only
        // subscription is already disposed is a harmless no-op.
        var reReadTrigger = new System.Reactive.Subjects.Subject<Unit>();
        // Triggers asked for, and how many of them a SUCCESSFUL read has answered. Unequal = a re-read is
        // owed (pending, running or failed), and then no notification may be skipped as an echo: it is
        // the retry the failure arm below promises.
        long reReadsAsked = 0, reReadsAnswered = 0;
        void TriggerReRead()
        {
            Interlocked.Increment(ref reReadsAsked);
            reReadTrigger.OnNext(Unit.Default);
        }
        // 🚨 THE coalescer (ReReadCoalescing): a storm on this path collapses to at most one read
        // per quiet window, the last trigger always reads, and reads are serialised — one at a
        // time, so a second burst can never interleave its adoption with the first's. The
        // process-wide StorageChangeFeedRelay coalesces through the SAME operator and window;
        // it once read ahead of it and 200 notifications cost 201 reads (#4139).
        var reReadSub = reReadTrigger
            .CoalesceReReads(_ => Observable.Defer(() =>
                {
                    // Taken as the read STARTS: it answers every trigger up to here and none after.
                    var asked = Interlocked.Read(ref reReadsAsked);
                    return storage.Read(ownPath, hub.JsonSerializerOptions)
                        .Do(_ => Interlocked.Exchange(ref reReadsAnswered, asked));
                })
                .Catch((Exception ex) =>
                {
                    // Surfaced, not swallowed: without this the coalescer's serialised queue would
                    // terminate on the first transient read failure and this hub would stop
                    // reconciling for the rest of its life. The next notification re-reads.
                    TryLogWarning(hub, ex,
                        "Own-node re-read after an entity-less change notification failed on "
                        + "{Hub} — the mirror stays on its current state until the next "
                        + "notification", hub.Address);
                    return Observable.Empty<MeshNode?>();
                }))
            .Subscribe(node =>
            {
                // null = the row is gone (a delete landed between the notification and the read).
                // The Deleted notification carries that fact on its own branch; nothing to adopt.
                if (node is not null)
                    AdoptDurable(node);
            });
        hub.RegisterForDisposal(reReadSub);

        var delSub = storage.Changes.Subscribe(notification =>
        {
            // Not this hub's node: ONE ordinal string compare, no read, no allocation. Every
            // notification in the process reaches every live node hub, so this discard is on the
            // hot path of the cross-process feed and has to stay this cheap.
            if (!string.Equals(notification.Path, ownPath, StringComparison.OrdinalIgnoreCase))
                return;

            switch (notification.Kind)
            {
                case DataChangeKind.Deleted:
                    cache.IsDeleted = true;
                    // The row is gone, so the post-commit flush's durable-version mark no longer
                    // describes anything: a same-id recreate legitimately restarts at Version = 1
                    // and must not be read as "already persisted" (#1249).
                    hub.ServiceProvider.GetService<PostCommitFlushRegistry>()?.Forget(ownPath);
                    // The mesh-scoped tombstone is populated synchronously by the delete handler
                    // (HandleDeleteNodeRequest, before the fan-out that activates this hub) — no
                    // MarkDeleted needed here; this only tracks the own-node cache flag.
                    return;

                case DataChangeKind.Created:
                case DataChangeKind.Updated:
                    if (notification.Entity is MeshNode newNode)
                    {
                        // An in-process publish: the adapter committed BEFORE publishing, so the
                        // entity IS the durable state and no read is needed.
                        AdoptDurable(newNode);
                        return;
                    }
                    // Entity-less, but it names the version this hub already holds: the feed's echo of
                    // our own write. The re-read's answer would be discarded, so it is not issued.
                    if (IsNotifiedSelfWriteEcho(notification, lastSelfWrite.Value, cache.IsDeleted,
                            Interlocked.Read(ref reReadsAnswered) != Interlocked.Read(ref reReadsAsked)))
                        return;
                    // Entity-less ⇒ the durable CROSS-PROCESS feed. Trigger the coalesced re-read.
                    TriggerReRead();
                    return;
            }
        });
        hub.RegisterForDisposal(delSub);

        // 🚨 A declared hole in the cross-process feed (Plugins#3000): a commit another process
        // made to THIS node while the channel was down will never arrive above, and the mirror
        // would serve — and the next own write build on — the pre-gap state indefinitely (the
        // stale-snapshot shape behind #1814). Same remedy as an entity-less notification: the
        // coalesced re-read, adopted forward-only (AdoptPersisted), so a gap that changed nothing
        // here adopts nothing. A row the re-read finds ABSENT is left alone, exactly as on the
        // notification path: the delete itself reaches this hub as a lifecycle request
        // (HandleDeleteNodeRequest's fan-out), not through the feed.
        var gapSub = storage.ChangeFeedGaps.Subscribe(
            _ => TriggerReRead(),
            ex => TryLogWarning(hub, ex,
                "Change-feed gap subscription faulted on {Hub} — a later gap will not re-read this "
                + "node", hub.Address));
        hub.RegisterForDisposal(gapSub);
        return;

        // Adopts a state that is ALREADY DURABLE, whether it arrived ON the notification (an
        // in-process publish) or was just read back for one that carried none (the cross-process
        // feed). Both provenances are identical by construction — the store committed first —
        // which is what makes AdoptPersisted the right call for either.
        void AdoptDurable(MeshNode newNode)
        {
            // Taken NOW, on the notification: the adoption below lands later, on the owner's turn, and
            // a delete recorded in between must survive it (ClearDeletionIfUnchanged).
            var deletionMark = cache.DeletionMark;
            var heldNodeDeleted = OwnNodeCache.IsDeletedAt(deletionMark);
            var replacesUndated = heldNodeDeleted && lastSelfWrite.Value?.CreatedDate == default(DateTimeOffset);
            // 🚨 Echo-suppression, by INCARNATION and version, never by version alone: a node created in
            // place of a deleted one restarts the counter and may arrive at exactly the version held
            // (#9092, #10267). The held version of the same or an earlier incarnation is skipped: adopting
            // our own write would close the loop. The re-read returns the version the write landed at, so
            // it is covered too.
            if (IsSelfWriteEcho(newNode, lastSelfWrite.Value, heldNodeDeleted))
                return;
            // 🚨 `cache.IsDeleted` is NOT reset here — only once the adoption below has LANDED. The
            // flag says "the node this hub holds in RAM was deleted", and a recreate does not change
            // what this hub holds until it is adopted. A delete tears its owner down, and a recreate
            // of the same path can reach the dying owner while it is still subscribed here; a
            // tearing-down hub refuses the adoption (HubDisposingException). Reset up front, the flag
            // then sat cleared over the PRE-delete node, and the dispose-time flush wrote that deleted
            // node back over the recreate (ADyingOwnerNeverOverwritesTheRecreateTest; the Feedback
            // hand-over's redirect, overwritten by the second copy it had just deleted).
            // A genuine (re)create/update SUPERSEDES the tombstone so a same-id recreate persists
            // normally (a self-write echo was already suppressed above). The storage write seam has
            // usually done this already, synchronously at the commit (#3008); this covers the
            // cross-process feed, where the write committed in another process. Supersede — not
            // Clear — so the delete stays on record and AcceptOwnNodeEmission can still recognise
            // the recreate's version rewind when the routing-supplied own-node stream delivers it.
            recentlyDeleted?.Supersede(ownPath, newNode.Version);
            try
            {
                // 🚨 ADOPTION, NOT A WRITE — `newNode` is the node as PERSISTED, at the version
                // storage already holds it under. AdoptPersisted lands it VERBATIM: it does not
                // mint (an `Update` here minted durable+1 — a phantom revision that exists
                // nowhere, which the persistence sampler then wrote back, #1432) and it records
                // the durable version so neither the sampler nor the dispose-time flush echoes the
                // observation to storage. Provenance is the discriminator: only the durable change
                // feed reaches this line, so nothing here has to guess whether content is "already
                // durable" — it is, by construction. Every genuine change keeps going through
                // Update and mints.
                //
                // 🚨 FORWARD-ONLY (AdoptPersisted's built-in guard) — never move the in-RAM
                // node BACKWARD. The durable write + its change notification are OFF-TURN, so
                // under a write burst this notification LAGS the in-RAM stream: by the time it
                // arrives, the in-RAM commit may already carry many newer writes. A blind
                // `_ => newNode` overwrite re-applied that STALE persisted snapshot over fresher
                // in-RAM state and silently dropped every field added since it was persisted —
                // the concurrent cross-hub-write data-loss bug (CrossHubPatchAtomicityTest: a
                // burst of cross-mirror dict-adds settling with entries permanently lost). The
                // single-write echo-suppression above only skips the EXACT latest version, not
                // the older lagging echoes. The IN-RAM commit is authoritative (the owner's
                // monotonic Version is the one clock); a persisted snapshot may only REPLACE it
                // when it is STRICTLY NEWER (a genuine out-of-band external write). A lagged
                // own-write echo (version <= live) is a no-op, so the in-RAM stream only ever
                // moves forward.
                hub.GetWorkspace().GetMeshNodeStream()
                    .AdoptPersisted(newNode, heldNodeDeleted)
                    .Subscribe(
                        // The in-RAM node is the durable one now: this hub's own state is live again
                        // — unless a delete was recorded after this adoption was asked for, in which
                        // case the node it adopted is the deleted one and the mark stands.
                        adopted =>
                        {
                            cache.RecordAdopted(adopted, replacesUndated);
                            cache.ClearDeletionIfUnchanged(deletionMark);
                        },
                        ex => TryLogWarning(hub, ex,
                            "Own-node refresh from change notification failed on {Hub}",
                            hub.Address));
            }
            catch (Exception ex)
            {
                // Expected: workspace has no MeshNodeReference reducer. Logged for the same
                // reason as the setup guard above — this path also reaches stream
                // materialisation, so a silent swallow here hides a real fault.
                TryLogWarning(hub, ex,
                    "Own-node change-notification reconcile failed on {Hub}", hub.Address);
            }
        }
    }

    /// <summary>
    /// Dispose-time final flush for the own-node persistence sampler: persists the latest
    /// save-worthy own-node state whose <see cref="SaveMeshNodeRequest"/> was never
    /// dispatched (see <see cref="PendingOwnSave"/>). Runs as a REACTIVE dispose action in
    /// <c>DisposeImpl</c> — the storage adapter is mesh-scoped and runs its async leaf on
    /// the mesh IO pool, which outlives this hub, so the write completes in the background;
    /// the hub never awaits. Applies the same guards as <c>HandleSaveMeshNode</c>
    /// (recently-deleted tombstone, Version >= 1) plus the sampler's own gates re-checked
    /// at flush time (IsDeleted, PersistedSnapshot identity, and the post-commit flush's
    /// durable-version high-water — see <see cref="PostCommitFlushRegistry"/>). A fault
    /// propagates to DisposeImpl's Catch wrapper and is logged as
    /// <c>[DISPOSE-ACTION] … faulted</c>. Before deciding, it adopts the own node from the
    /// authoritative store when that is newer than what the sampler tracked
    /// (<see cref="PendingOwnSave.TrackCommitted"/>): a write that commits after the reduced
    /// own-node stream's hub is gone is still persisted.
    /// </summary>
    private static IObservable<System.Reactive.Unit> FlushPendingOwnSave(
        IMessageHub hub, OwnNodeCache cache, PendingOwnSave pending, bool isLastFlush = true)
    {
        // 🚨 Resolve what the flush needs NOW, while the provider is alive; then wait for the last
        // store write to SETTLE before deciding. A save dispatched just before teardown is still in
        // flight here, and if it then FAILS it un-marks itself (MarkWriteFailed) — deciding before
        // it settled would read "already saved" and the failed state would be lost on recycle.
        var flushed = hub.ServiceProvider.GetService<PostCommitFlushRegistry>();
        var persistence = hub.ServiceProvider.GetService<IStorageAdapter>();
        var recentlyDeleted = hub.ServiceProvider.GetService<RecentlyDeletedRegistry>();
        var stored = hub.ServiceProvider.GetService<OwnNodeStoreState>();
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.SaveMeshNodeHandler");
        var options = hub.JsonSerializerOptions;
        // 🚨 The AUTHORITATIVE store, resolved now while the workspace is alive. The tracker sees only
        // what the reduced own-node stream emitted, and that stream's hub can be torn down before an
        // own write queued on the store's hub commits — see PendingOwnSave.TrackCommitted.
        var store = ResolveOwnStore(hub, logger);
        var ownPath = hub.Address.Path;
        // Queued behind every own write still in flight (PendingOwnSave.Enqueue), so the flush both
        // decides after they settled AND can never be overtaken by one of them.
        return Observable.Defer(() => pending.Enqueue(() =>
        {
            if (pending.TrackCommitted(CommittedOwnNode(store, ownPath), cache.PersistedSnapshot))
                // Information, not Debug: this fires only in the teardown race window, and the loss it
                // closes was invisible precisely because nothing was logged.
                logger?.LogInformation(
                    "[SaveMeshNode] dispose-flush adopted the store's newer committed state for {Path}: "
                    + "the reduced own-node stream was torn down before it emitted it", ownPath);
            return Observable
                .Defer(() => FlushUnsaved(
                    hub, stored, cache, pending, flushed, persistence, recentlyDeleted, options, logger))
                .RetryWhileClosing()
                .Do(_ => { }, ex => ReportUnsaved(pending, ownPath, isLastFlush, ex, logger));
        }));
    }

    /// <summary>
    /// The pauses between the attempts of a closing hub's save. Short on purpose: the next activation of
    /// this address may already be running, and a silo stop waits only so long before it closes the lanes.
    /// </summary>
    internal static readonly ImmutableArray<TimeSpan> ClosingSavePauses =
    [
        TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)
    ];

    /// <summary>No further attempt starts once a closing hub's save has been failing for this long.</summary>
    internal static readonly TimeSpan ClosingSaveWindow = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Attempts a closing hub's save again when the STORE failed it (MeshWeaver#9034). The hub is the only
    /// holder of the state, and nothing comes after its last flush: one more store timeout used to lose it.
    /// The attempts are part of the flush, so a silo stop, which waits for the flush, waits for them too.
    ///
    /// <para>Not attempted again: a write refused by a deletion, and one that met a closed write lane or was
    /// cancelled with it. There is no store left to ask then.</para>
    /// </summary>
    /// <param name="attempt">The cold save; it reads the newest unsaved state on each subscription.</param>
    /// <param name="scheduler">Runs the pauses and the clock; null for the default.</param>
    /// <returns>The save's outcome, or the last attempt's failure.</returns>
    internal static IObservable<Unit> RetryWhileClosing(
        this IObservable<Unit> attempt, System.Reactive.Concurrency.IScheduler? scheduler = null)
        => Observable.Defer(() =>
        {
            var clock = scheduler ?? FlowFree.Default;
            DateTimeOffset? firstFailure = null;
            IObservable<Unit> From(int retry) => attempt.Catch((Exception ex) =>
            {
                firstFailure ??= clock.Now;
                return ex.IsWorthAnotherAttempt()
                       && retry < ClosingSavePauses.Length
                       && clock.Now + ClosingSavePauses[retry] - firstFailure < ClosingSaveWindow
                    ? Observable.Timer(ClosingSavePauses[retry], clock).SelectMany(_ => From(retry + 1))
                    : Observable.Throw<Unit>(ex);
            });
            return From(0);
        });

    private static bool IsWorthAnotherAttempt(this Exception ex)
        => ex is not (SubtreeDeletionInFlightException or ObjectDisposedException or OperationCanceledException);

    /// <summary>
    /// True when the write was asked for and the answer never came: a stop that cancels an executing write,
    /// a timeout or a connection lost while waiting may come after the store has committed. A database driver
    /// reports the last two as a <see cref="System.Data.Common.DbException"/> around the cause.
    ///
    /// <para>False whenever the outcome IS known: the write never started
    /// (<see cref="WriteNotStartedException"/>, a closed lane, a refused connection), or the server answered
    /// with an error, which a <see cref="System.Data.Common.DbException.SqlState"/> shows.</para>
    /// </summary>
    internal static bool LeavesTheOutcomeOpen(this Exception ex) => ex switch
    {
        WriteNotStartedException => false,
        OperationCanceledException or TimeoutException => true,
        System.Data.Common.DbException { SqlState: null, InnerException: { } cause }
            => cause is IOException || cause.LeavesTheOutcomeOpen(),
        _ => false,
    };

    /// <summary>
    /// Names the state a closing hub could not save. Error when nothing attempts it any more: the change was
    /// acknowledged, and this line is its only trace. It says NOT SAVED only when that is known, and
    /// NOT CONFIRMED when the store may have committed this write or an earlier one of the same state
    /// (<see cref="PendingOwnSave.MayBeStored"/>). Before the last flush it is a Warning, and a deletion's
    /// refusal is no loss at all (<see cref="SaveFailureLevel"/>).
    /// </summary>
    internal static void ReportUnsaved(
        PendingOwnSave pending, string path, bool isLastFlush, Exception ex, ILogger? logger)
    {
        var refusedByDeletion = ex is SubtreeDeletionInFlightException;
        var state = pending.TakeUnpersisted();
        var lost = !refusedByDeletion && (isLastFlush || !ex.IsWorthAnotherAttempt());
        logger?.Log(
            refusedByDeletion ? SaveFailureLevel(ex) : lost ? LogLevel.Error : LogLevel.Warning, ex,
            "[SaveMeshNode] the closing hub of {Path} could not save version={Version}. {Disposition}",
            path, state?.Version,
            refusedByDeletion ? "The node is being deleted."
            : lost && (ex.LeavesTheOutcomeOpen() || pending.MayBeStored(state))
                ? "NOT CONFIRMED: a write of it was cut off before the store answered, so the store may or may "
                  + "not hold this version."
            : lost ? "NOT SAVED: nothing attempts it again, the store keeps the older state."
            : "Its last flush attempts it once more.");
    }

    /// <summary>
    /// The persistence sampler's save on a hub that is already tearing down (MeshWeaver#9684): the same
    /// write as <see cref="FlushPendingOwnSave"/>, queued on the same chain, made when the state arrives
    /// instead of when the hub has finished quiescing. The dispose flush still runs behind it and writes
    /// whatever is newer — or this state again when this write failed, which is why a failure here is a
    /// Warning and not yet a loss.
    /// </summary>
    private static void FlushWhileDisposing(IMessageHub hub, OwnNodeCache cache, PendingOwnSave pending)
        => Observable.Defer(() => FlushPendingOwnSave(hub, cache, pending, isLastFlush: false))
            .Subscribe(
                _ => { },
                ex => TryLogWarning(hub, ex,
                    "[SaveMeshNode] saving {Hub} while it is being disposed failed — its dispose flush attempts "
                    + "the same state once more", hub.Address));

    /// <summary>
    /// The MeshNode data source's store stream — the one every own write commits to (see
    /// <c>MeshNodeStreamHandle.UpdateOwn</c>). Null, logged, when it cannot be resolved; the flush then
    /// writes only what the sampler tracked.
    /// </summary>
    private static ISynchronizationStream<EntityStore>? ResolveOwnStore(IMessageHub hub, ILogger? logger)
    {
        try
        {
            return hub.GetWorkspace().DataContext.GetDataSourceForType(typeof(MeshNode))
                ?.GetStreamForPartition(null);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex,
                "[SaveMeshNode] dispose-flush for {Path} could not resolve the MeshNode store; it writes "
                + "only what the persistence sampler tracked", hub.Address.Path);
            return null;
        }
    }

    /// <summary>The own node as <paramref name="store"/> currently holds it, matched on the full path.</summary>
    /// <remarks>Read off the store hub's thread (the flush runs on the own-write queue). <c>Current</c> is
    /// an immutable snapshot swapped by reference, so the read is atomic; the full fence makes the store
    /// hub's last committed swap visible here by construction (ARM64 included) instead of relying on the
    /// barriers the shutdown handshake happens to carry.</remarks>
    private static MeshNode? CommittedOwnNode(ISynchronizationStream<EntityStore>? store, string path)
    {
        Interlocked.MemoryBarrier();
        return store?.Current?.Value?.Collections.GetValueOrDefault(nameof(MeshNode)) is { } collection
            ? collection.Instances.Values.OfType<MeshNode>()
                .FirstOrDefault(n => string.Equals(n.Path, path, StringComparison.OrdinalIgnoreCase))
            : null;
    }

    private static IObservable<System.Reactive.Unit> FlushUnsaved(
        IMessageHub hub, OwnNodeStoreState? stored,
        OwnNodeCache cache, PendingOwnSave pending, PostCommitFlushRegistry? flushed,
        IStorageAdapter? persistence, RecentlyDeletedRegistry? recentlyDeleted,
        JsonSerializerOptions options, ILogger? logger)
    {
        if (pending.TakeUnpersisted() is not { } tracked)
            return Observable.Return(System.Reactive.Unit.Default);
        var node = tracked;
        if (cache.IsOfDeletedNode(node) || ReferenceEquals(node, cache.PersistedSnapshot))
            return Observable.Return(System.Reactive.Unit.Default);

        // 🚨 Normalise BEFORE the high-water gate below, exactly as HandleSaveMeshNode does: this is
        // the version that would actually be persisted, so it must also be the one the suppression
        // predicate compares. Comparing the raw 0 against an absent mark (also 0) would read
        // "already flushed" and silently drop the dispose flush of a never-versioned node.
        if (node.Version == 0)
            node = node with { Version = 1 };

        // Same route-collapse gate as HandleSaveMeshNode: a patch-driven state is already durable
        // (the post-commit flush wrote it and the caller's ack chained off that write), so flushing
        // it again at teardown is the duplicate #1249 is about. A pending own write that never went
        // through a patch has no mark and still flushes — the DisposalPendingSaveFlushTest case.
        if (node.Version <= (flushed?.HighWater(node.Path) ?? 0L))
            return Observable.Return(System.Reactive.Unit.Default);

        if (persistence is null)
            return Observable.Return(System.Reactive.Unit.Default);

        // "Delete wins" — same tombstone guard as HandleSaveMeshNode: never let the flush
        // resurrect a just-deleted path.
        if (recentlyDeleted?.IsRecentlyDeleted(node.Path) == true)
            return Observable.Return(System.Reactive.Unit.Default);

        logger?.LogDebug("[SaveMeshNode] dispose-flush start path={Path} version={Version}",
            node.Path, node.Version);
        return persistence.SaveOwnNode(hub, stored, node, options, logger)
            .Select(saved => saved?.Row)
            .Catch<MeshNode?, NodeDeletedUpdateRefusedException>(ex =>
            {
                // The row is gone: a closing hub never brings a deleted node back.
                logger?.LogInformation(ex, "[SaveMeshNode] dispose-flush dropped {Path} at version={Version}",
                    node.Path, node.Version);
                return Observable.Return<MeshNode?>(null);
            })
            .Do(saved =>
            {
                // Known durable from here: a later flush of this teardown writes only what is newer.
                pending.MarkPersisted(tracked);
                logger?.LogDebug(
                    "[SaveMeshNode] dispose-flush persisted path={Path} version={Version}",
                    saved?.Path, saved?.Version);
            }, ex => pending.NoteFailure(tracked, ex))
            .Select(_ => System.Reactive.Unit.Default);
    }

    private static IMessageDelivery HandleCreateRelease(
        IMessageHub hub, IMessageDelivery<CreateReleaseRequest> request)
    {
        var compilationService = hub.ServiceProvider.GetService<IMeshNodeCompilationService>();
        if (compilationService is null)
        {
            hub.Post(new CreateReleaseResponse(false, Error: "No compilation service"),
                o => o.ResponseFor(request));
            return request.Processed();
        }

        var workspace = hub.GetWorkspace();
        var force = request.Message.Force;

        // Wait for any in-progress compile (Compiling or Pending) to settle
        // before deciding what to do. With AwaitCompilationSettled now gating
        // on BOTH Compiling and Pending, an explicit CreateRelease arriving in
        // the auto-watcher's Pending window holds for that activity rather
        // than racing it into a second concurrent compile (each parallel
        // activity issues two WriteToParent DataChangeRequests on the mesh
        // hub, and the two activities then squabble over the parent's
        // LatestReleasePath + ReleaseNotes — the explicit release's
        // notes-carrying write gets clobbered last-write-wins).
        var ownStream = workspace.GetMeshNodeStream();
        ownStream
            .AwaitCompilationSettled(hub.JsonSerializerOptions)
            .Take(1)
            // 🚨 AlreadyUpToDate is decided from IsDirty, i.e. from the PUBLISHED source snapshot,
            // which trails a source write — so it is decided only once that snapshot shows the
            // versions the sources' owners hold (or is refused when that cannot be established).
            // Same rule as the release-request watcher: NodeTypeCompilationHelpers.AwaitSourceSnapshotCurrent.
            .SelectMany(settled => settled.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions) is { } requestedAgainst
                ? NodeTypeCompilationHelpers.AwaitSourceSnapshotCurrent(
                    hub, ownStream, requestedAgainst, hub.Address.Path,
                    hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("MeshWeaver.Graph.HandleCreateRelease"))
                : Observable.Return(new NodeTypeCompilationHelpers.SourceSnapshotCurrency(settled, true)))
            // …and settled AGAIN, against the node the decision acts on: another release may have
            // entered Pending/Compiling during the owner reads or the snapshot wait, and deciding
            // against that in-flight node would hand DispatchPendingFlip a running compile whose
            // inputs may predate this request. A snapshot that showed the owners' versions keeps
            // showing them (versions only move forward), so currency survives this second wait.
            .SelectMany(snapshot => ownStream
                .AwaitCompilationSettled(hub.JsonSerializerOptions)
                .Take(1)
                .Select(settledAgain => snapshot with { Node = settledAgain }))
            // The whole wait ends at the first instant of teardown — never a decision on a dying hub.
            .TakeUntil(hub.ShuttingDown)
            .Subscribe(snapshot =>
            {
                var ownNode = snapshot.Node;
                var def = ownNode.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
                if (def is null)
                {
                    hub.Post(new CreateReleaseResponse(false, Error: "Hub is not a NodeType"),
                        o => o.ResponseFor(request));
                    return;
                }

                // Decide AlreadyUpToDate off the OBSERVED dirty state
                // (CurrentSourceVersions vs CompiledSources) — written
                // authoritatively by InstallSourcesWatcher off each source's LIVE
                // per-node stream. A fresh meshService.Query here reads the
                // synced/index layer, which lags a just-landed source edit and
                // falsely reports "up to date" → the recompile is skipped (the V2
                // build never happens). IsDirty is the documented
                // edit→dirty→recompile→clean signal and AwaitCompilationSettled
                // already handed us the live def, so this needs no re-query.
                // 🚨 Framework-version gate (issue #464, Defect 1): "up to date" must ALSO mean
                // "compiled against the CURRENT framework". After a platform self-update the cached
                // assembly's CompiledFrameworkVersion no longer matches the live FrameworkVersion —
                // the bytes are ABI-stale and would MissingMethodException at runtime. Without this
                // guard a source-clean, framework-stale type reports AlreadyUpToDate and never
                // rebuilds. Treat a framework mismatch as needing a rebuild (never AlreadyUpToDate).
                var frameworkCurrent = string.Equals(
                    def.CompiledFrameworkVersion,
                    NodeTypeCompilationHelpers.FrameworkVersion,
                    StringComparison.Ordinal);
                if (!force && snapshot.Established && !def.IsDirty && frameworkCurrent
                    && !string.IsNullOrEmpty(def.LatestReleasePath))
                {
                    hub.Post(new CreateReleaseResponse(true, AlreadyUpToDate: true),
                        o => o.ResponseFor(request));
                    return;
                }
                DispatchPendingFlip(workspace, hub, request);
            });

        return request.Processed();
    }

    /// <summary>
    /// Acks the <see cref="CreateReleaseRequest"/> and flips the OWN MeshNode's
    /// <see cref="NodeTypeDefinition.CompilationStatus"/> to
    /// <see cref="CompilationStatus.Pending"/>. The per-NodeType hub's
    /// auto-watcher (<see cref="NodeTypeCompilationHelpers.InstallCompileWatcher"/>)
    /// sees the flip and dispatches ONE activity-based compile (the single
    /// compile pipeline). Going through <c>RunCompile</c> inline here used to
    /// race the kickoff-watcher's activity and produce two concurrent compiles
    /// — each activity's two <see cref="MeshNode"/> writes leaked as mesh-hub
    /// DataChangeRequests, and the two terminal writes trampled each other's
    /// <see cref="NodeTypeDefinition.LatestReleasePath"/>. Delegating to the
    /// watcher means the activity captures the LIVE NodeType state (with the
    /// just-written <see cref="NodeTypeDefinition.ReleaseNotes"/>) and seeds
    /// the new Release MeshNode with them.
    /// </summary>
    private static void DispatchPendingFlip(
        IWorkspace workspace,
        IMessageHub hub,
        IMessageDelivery<CreateReleaseRequest> request)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.HandleCreateRelease");
        logger?.LogInformation(
            "[CreateRelease] DispatchPendingFlip on {HubPath} (request={RequestId})",
            hub.Address.Path, request.Id);
        // Ack first — the watcher's compile is async and the requester
        // shouldn't be blocked on Roslyn. Subscribers waiting for the Release
        // MeshNode use Query / GetMeshNodeStream on the Release
        // namespace; that's the canonical "compile finished" signal.
        hub.Post(new CreateReleaseResponse(true),
            o => o.ResponseFor(request));
        // Status-guarded flip: NodeTypeDefinition.CompilationStatus is the
        // single source of truth for "is a compile requested or in flight".
        // If status is already Pending (queued) or Compiling (running), the
        // caller's request collapses into that pending/in-flight cycle — we do
        // NOT re-flip Pending, which would cause the watcher to fire a SECOND
        // activity that races the first into the parent's terminal write.
        // The status field itself is the lock; no in-memory single-flight
        // needed.
        workspace.GetMeshNodeStream().Update(curr =>
            {
                if (curr.Content is not NodeTypeDefinition def) return curr;
                if (def.CompilationStatus == CompilationStatus.Pending
                    || def.CompilationStatus == CompilationStatus.Compiling)
                    return curr;
                // THE Pending door (#3390) — the CreateReleaseRequest dispatch records what it is
                // for, so a second request for the same inputs arriving while this compile runs is
                // absorbed rather than parked behind it.
                return curr with
                {
                    Content = NodeTypeCompilationHelpers.DispatchPending(def, hub)
                };
            })
            .Subscribe(
                _ => { },
                ex => logger?.LogWarning(ex,
                    "[CreateRelease] failed to flip Pending for {HubPath}", hub.Address.Path));
    }





    // StartCompile relocated to NodeTypeCompilationHelpers.RunCompile so the
    // per-NodeType-hub auto-watcher and the CreateReleaseRequest handler share
    // one body. The watcher fires on CompilationStatus = Pending; the handler
    // is the UI "Create Release" path. Both paths land on the same write-back
    // sequence (Compiling → Ok/Error + AssemblyLocation + change-feed Publish).


    private static IMessageDelivery HandleRunTests(
        IMessageHub hub, IMessageDelivery<RunTestsRequest> request)
    {
        var compilationService = hub.ServiceProvider.GetService<IMeshNodeCompilationService>();
        var meshService = hub.ServiceProvider.GetService<IMeshService>();
        if (compilationService is null || meshService is null)
        {
            hub.Post(new RunTestsResponse([], Error: "No compilation or mesh service"),
                o => o.ResponseFor(request));
            return request.Processed();
        }

        var hubPath = hub.Address.Path;
        var partitionRoot = hub.Address.Segments.Length > 0 ? hub.Address.Segments[0] : hubPath;

        meshService.Query<MeshNode>(MeshQueryRequest.FromQuery(
                $"namespace:{hubPath}/Test nodeType:Code"))
            .Take(1)
            // 🚨 TWO arms, not one. This chain is the query FAN-IN, which terminates with a
            // QueryProviderStalledException when a provider never answers — and a one-arm Subscribe
            // hands an OnError to Rx's default handler, which RETHROWS it on whichever pool thread
            // delivered the terminal. That is an unhandled exception AND a RunTestsRequest that
            // never gets a response: the caller waits out its own RequestTimeout with nothing in
            // the log to attribute it to. Answer the caller with the failure instead.
            .Subscribe(queryResult =>
            {
                var testNodes = queryResult.Items
                    .Where(n => n.Content is CodeConfiguration cc && !string.IsNullOrEmpty(cc.Code))
                    .ToList();

                if (testNodes.Count == 0)
                {
                    hub.Post(new RunTestsResponse([]), o => o.ResponseFor(request));
                    return;
                }

                var activityPaths = new System.Collections.Concurrent.ConcurrentBag<string>();
                var remaining = testNodes.Count;

                foreach (var testNode in testNodes)
                {
                    var code = testNode.ContentAs<CodeConfiguration>(hub.JsonSerializerOptions)!;
                    var submissionId = Guid.NewGuid().ToString("N");
                    var activityNamespace = $"{partitionRoot}/_Activity";
                    var activityPath = $"{activityNamespace}/{submissionId}";

                    var activityNode = new MeshNode(submissionId, activityNamespace)
                    {
                        Name = $"Test {testNode.Name ?? testNode.Path}",
                        NodeType = ActivityNodeType.NodeType,
                        MainNode = partitionRoot,
                        State = MeshNodeState.Active,
                        Content = new ActivityLog("TestExecution")
                        {
                            Id = submissionId,
                            HubPath = testNode.Path,
                            Status = ActivityStatus.Running
                        }
                    };

                    meshService.CreateNode(activityNode)
                        .Subscribe(
                            _ =>
                            {
                                // Through the issuing seam like every targeted post in this file:
                                // the identity function on this per-node hub, never the router.
                                hub.NodeOperationIssuingHub().Post(
                                    new SubmitCodeRequest(code.Code ?? string.Empty)
                                    {
                                        Id = submissionId,
                                        ActivityLogPath = activityPath
                                    },
                                    o => o.WithTarget(new Address(activityPath)));
                                activityPaths.Add(activityPath);
                                if (Interlocked.Decrement(ref remaining) == 0)
                                    hub.Post(new RunTestsResponse([.. activityPaths]),
                                        o => o.ResponseFor(request));
                            },
                            _ =>
                            {
                                if (Interlocked.Decrement(ref remaining) == 0)
                                    hub.Post(new RunTestsResponse([.. activityPaths]),
                                        o => o.ResponseFor(request));
                            });
                }
            },
            ex => hub.Post(
                new RunTestsResponse([], Error: $"Could not read the test nodes: {ex.Message}"),
                o => o.ResponseFor(request)));

        return request.Processed();
    }

    /// <summary>
    /// Reduces InstanceCollection to MeshNode for MeshNodeReference.
    /// Returns the MeshNode whose Path matches <see cref="MeshNodeReference.Path"/>;
    /// when no path is specified, falls back to the first MeshNode in the collection.
    /// <para>
    /// The path filter is critical when the InstanceCollection contains multiple
    /// MeshNode entries — after V1+V2 compiles, the hub's data source has the
    /// NodeType definition AND its Release satellite nodes side-by-side. Plain
    /// <c>FirstOrDefault</c> picked whichever happened to be enumerated first,
    /// causing GetCompilationPathRequest to return a Release MeshNode (or a
    /// stale snapshot) and instances to bind to the wrong assembly.
    /// </para>
    /// </summary>
    internal static ChangeItem<MeshNode> ReduceToMeshNode(
        ChangeItem<InstanceCollection> current, MeshNodeReference reference, bool initial,
        JsonSerializerOptions options)
    {
        var instances = current.Value?.Instances.Values.OfType<MeshNode>();
        var node = !string.IsNullOrEmpty(reference.Path)
            ? instances?.FirstOrDefault(n =>
                string.Equals(n.Path, reference.Path, StringComparison.OrdinalIgnoreCase))
            : instances?.FirstOrDefault();
        if (initial || current.ChangeType != ChangeType.Patch)
            return new(node, current.StreamId, current.Version);

        // Patch path with a targeted reference: emit ONLY when an EntityUpdate
        // actually concerns the referenced node. 🚨 NO sibling fallback — the old
        // `?? current.Updates.FirstOrDefault()` surfaced a SIBLING node (a
        // Source/Release/_Activity satellite patched in the same collection) as
        // this stream's value with a bumped Version. Every own-node subscriber
        // then saw a foreign node masquerading as the own node; UpdateOwn's echo
        // detection accepted it as "my write landed" and completed with a
        // pre-write state — the lost-compile-dispatch wedge behind the
        // FrameworkStaleInstanceRenderTest CI flake (run 29749071939). A patch
        // whose updates all target siblings does not change the referenced node:
        // emit a null-Value item so the reduced pipeline's not-null filter drops
        // it (pinned by MeshNodeReducePatchTest).
        if (!string.IsNullOrEmpty(reference.Path))
        {
            foreach (var u in current.Updates)
            {
                // u.Value is a JsonElement when the update was derived from a JSON
                // patch (cross-hub / mirror path) — `is MeshNode` alone would miss
                // it and previously fell into the sibling fallback by luck.
                // Deserialize to probe the target path; a delete-shaped update
                // (Value null) is matched via OldValue.
                var valueNode = AsMeshNode(u.Value, options);
                var candidate = valueNode ?? AsMeshNode(u.OldValue, options);
                if (candidate is null
                    || !string.Equals(candidate.Path, reference.Path, StringComparison.OrdinalIgnoreCase))
                    continue;
                return new(valueNode, current.ChangedBy, current.StreamId,
                    ChangeType.Patch, current.Version, [u]);
            }
            if (current.Updates.Count == 0)
                // Patch with no Updates at all — fall back to full value instead of
                // returning null (which silently drops the emission and blocks live updates).
                return new(node, current.StreamId, current.Version);
            // Updates exist but none targets the referenced node — sibling-only churn.
            return new(null, current.ChangedBy, current.StreamId,
                ChangeType.Patch, current.Version, []);
        }

        // No-path reference (legacy single-instance shape): keep the historical
        // first-update behaviour.
        var change = current.Updates.FirstOrDefault();
        if (change == null)
        {
            // Patch with no matching Updates — fall back to full value instead of
            // returning null (which silently drops the emission and blocks live updates).
            return new(node, current.StreamId, current.Version);
        }
        var changedNode = AsMeshNode(change.Value, options);
        return new(changedNode, current.ChangedBy, current.StreamId,
            ChangeType.Patch, current.Version, [change]);
    }

    /// <summary>
    /// Converts an <see cref="EntityUpdate"/> payload to a <see cref="MeshNode"/>:
    /// typed instances pass through; JsonElement payloads (cross-hub / mirror
    /// patches) are deserialized; anything else — including undeserializable
    /// JSON — yields null.
    /// </summary>
    private static MeshNode? AsMeshNode(object? value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case MeshNode m:
                return m;
            case JsonElement je:
                try
                {
                    return je.Deserialize<MeshNode>(options);
                }
                catch (JsonException)
                {
                    return null;
                }
            default:
                return null;
        }
    }

    /// <summary>
    /// PatchFunction for MeshNode — converts JsonElement back to MeshNode with proper EntityUpdate objects.
    /// </summary>
    private static ChangeItem<MeshNode> PatchMeshNode(
        ISynchronizationStream<MeshNode> stream, MeshNode current,
        JsonElement updated, JsonPatch? patch, string changedBy)
    {
        // One hub read, through RequireHub() — see the note on StandardReducers' patch functions
        // (#3321 step 3): a reducer must return a change, so its only refusal channel is the
        // TRANSIENT HubDisposingException, which ToChangeItem maps to its modelled `null`.
        var hub = stream.RequireHub();
        // 🚨 Lossless: the owner must never NARROW the content it commits (MeshWeaver#9604) — a
        // member this activation's build of the content type lacks would be dropped here.
        MeshNode? updatedNode;
        using (ContentMemberCoverage.Lossless())
            updatedNode = updated.Deserialize<MeshNode>(hub.JsonSerializerOptions);
        return new(updatedNode!, changedBy, stream.StreamId, ChangeType.Patch, hub.Version,
            [new EntityUpdate(nameof(MeshNode), updatedNode?.Id, updatedNode) { OldValue = current }]);
    }

    /// <summary>
    /// Adds a content type to the MeshDataSource. This calls AddMeshDataSource which includes MeshNodes.
    /// </summary>
    public static MessageHubConfiguration WithContentType<T>(this MessageHubConfiguration config) where T : class
    {
        return config.AddMeshDataSource(source => source.WithContentType<T>());
    }
}

/// <summary>
/// Data source for mesh nodes that provides unified access to:
/// - MeshNode instances (via MeshNodeTypeSource)
/// - Partition objects like CodeConfiguration (via PartitionTypeSource)
///
/// This data source aggregates multiple type sources and allows partition-based
/// access to objects stored in the hub's persistence partition.
/// </summary>
public record MeshDataSource : GenericUnpartitionedDataSource<MeshDataSource>, IContentTypeSource
{
    private readonly IStorageAdapter? _persistenceCore;
    private readonly string _hubPath;
    private readonly ILogger? _logger;

    /// <summary>
    /// The ContentType registered via WithContentType&lt;T&gt;().
    /// Used by NodeTypeService to identify the content type for this node type.
    /// </summary>
    public Type? ContentType { get; private init; }


    /// <summary>
    /// Initializes a new instance of the data source, resolving the storage adapter
    /// and logger from the workspace's hub and capturing the hub's path (segments only).
    /// </summary>
    /// <param name="id">The data-source identifier.</param>
    /// <param name="workspace">The workspace this data source belongs to.</param>
    public MeshDataSource(object id, IWorkspace workspace) : base(id, workspace)
    {
        _persistenceCore = workspace.Hub.ServiceProvider.GetService<IStorageAdapter>();
        // Use Address.Path (segments only) — ToString() on a hosted address (Orleans
        // per-node grain hubs) appends "~<host>" (e.g. ".../msg1-assistant~mesh/<guid>"),
        // which never matches static-node Paths or persistence keys (both segment-only).
        // With ToString(), static-node lookup falls through to persistence → empty
        // InstanceCollection → GetDataRequest with MeshNodeReference returns null Data,
        // breaking every history/response read on grains backed by IStaticNodeProvider.
        _hubPath = workspace.Hub.Address.Path;
        _logger = workspace.Hub.ServiceProvider.GetService<ILogger<MeshDataSource>>();
    }

    /// <summary>
    /// Adds MeshNode type source with persistence sync.
    /// For built-in nodes (registered via AddMeshNodes), uses the in-memory node directly
    /// without querying persistence. For all other nodes, loads from persistence.
    /// Idempotent - if MeshNode is already registered, returns this unchanged.
    /// </summary>
    public MeshDataSource WithMeshNodes()
    {
        // Check if MeshNode is already registered to avoid duplicates
        if (TypeSources.ContainsKey(typeof(MeshNode)))
            return this;

        // Register MeshNode in TypeRegistry for JSON serialization
        Workspace.Hub.TypeRegistry.WithType(typeof(MeshNode), nameof(MeshNode));

        _logger?.LogDebug("[DIAG-MeshDataSource] WithMeshNodes hubPath='{HubPath}'", _hubPath);

        // Routing layer (MessageHubGrain / MonolithRoutingService) already loaded the node
        // when resolving the address; MeshNodeTypeSource takes it as the routing seed (and,
        // on Orleans, as the enriched node). ONE-SHOT on both hosts — see OwnNodeStreamHolder:
        // live changes reach this hub as the writes themselves and through IMeshChangeFeed,
        // never through this stream (#3432).
        var ownStream = Workspace.Hub.Configuration.Get<OwnNodeStreamHolder>()?.Stream;

        // Check if this hub path is served from a static source: AddMeshNodes built-ins
        // (NodeType, Markdown, Agent, etc.) and IStaticNodeProvider providers
        // (DocumentationNodeProvider, DefaultPartitionProvider, …). Static-served nodes are
        // pre-loaded — no persistence involved. Definition-only static nodes (a DB-synced
        // NodeType catalog's in-memory type-def) are NOT the runtime node at this path —
        // Postgres owns the nodeType:NodeType partition root, so those fall through to
        // persistence (Doc/Architecture/NodeTypeCatalogs.md). Shares
        // MeshDataSourceExtensions.FindServedStaticNode with the persistence-sampler gate in
        // SubscribeToOwnDeletion: a hub served from WithInitialData below has no persistence
        // backing, so the sampler must never post SaveMeshNodeRequest for it.
        var staticNode = MeshDataSourceExtensions.FindServedStaticNode(
            Workspace.Hub.ServiceProvider, _hubPath);
        _logger?.LogDebug("[DIAG-MeshDataSource] static lookup hubPath='{HubPath}', found={Found}",
            _hubPath, staticNode != null);
        if (staticNode != null)
        {
            Workspace.Hub.OpenGate(MeshNodeExtensions.MeshNodeInitGateName);
            // No WithKey: MeshNode's [Key] Id is the convention, so the mesh's definition already keys
            // it. Re-stating it bound a keyed MeshNode override on every node hub's type registry.
            return WithType<MeshNode>(ts => ts.WithInitialData([staticNode]));
        }

        if (_persistenceCore == null)
        {
            _logger?.LogWarning("MeshDataSource: No persistence core, using basic MeshNode type source");
            Workspace.Hub.OpenGate(MeshNodeExtensions.MeshNodeInitGateName);
            return WithType<MeshNode>(ts => ts);
        }

        return WithTypeSource(typeof(MeshNode),
                new MeshNodeTypeSource(Workspace, Id, _persistenceCore, _hubPath, ownStream));
        // Note: persistence ref is still passed because creates+deletes go
        // straight to disk (insta write); only updates ride the Sample(200ms)
        // queue → SaveMeshNodeRequest. See Doc/Architecture/AsynchronousCalls.md
        // "MeshNode write semantics" for the split.
    }


    /// <summary>
    /// Registers a content type for UI integration (editor generation, etc.).
    /// Content is accessed via MeshNode.Content - there's no separate TypeSource.
    /// </summary>
    public MeshDataSource WithContentType<T>() where T : class
        => WithContentType(typeof(T));

    /// <summary>
    /// Registers a content type for UI integration using a runtime Type.
    /// Use this for dynamically compiled types.
    /// Content is accessed via MeshNode.Content - there's no separate TypeSource.
    /// </summary>
    public MeshDataSource WithContentType(Type dataType)
    {
        // Register the content type in TypeRegistry for JSON serialization
        Workspace.Hub.TypeRegistry.WithType(dataType, dataType.Name);

        // Also record it in the MESH-WIDE content-type registry. This is the single reliable
        // choke point where a dynamically-compiled NodeType's CLR content type is in hand (this
        // call is made by the compiled HubConfiguration when a node's hub cold-activates). Unlike
        // the per-hub TypeRegistry above — which lives in THIS hub's frozen JsonSerializerOptions —
        // the mesh singleton is process-wide and survives a re-import, so the degrade seams can
        // re-type content that the domain-agnostic cache hub deserialised to a bare JsonElement
        // (the GitSync-reimport-renders-empty bug). See IMeshContentTypeRegistry.
        //
        // 🚨 The NodeType path is what makes the entry EXACT. A content type's discriminator is its
        // bare CLR name, unique only inside its own package — one customer repo ships `Currency` in
        // four packages — so a name-keyed entry has to refuse whenever two packages collide, and the
        // refusal leaves consumers reading a default-valued record. Keyed by NodeType path there is
        // nothing to collide: every reader has `node.NodeType` in hand and gets ITS package's type.
        // The path arrives ambiently (NodeTypePathHolder) because this call site lives in mesh
        // content, not in this repo.
        Workspace.Hub.ServiceProvider.GetService<Mesh.Services.IMeshContentTypeRegistry>()
            ?.Register(dataType, Workspace.Hub.Configuration.Get<NodeTypePathHolder>()?.Path);

        // Store ContentType for UI integration (editor generation, etc.)
        // Content is accessed via MeshNode.Content - there's no separate TypeSource
        return this with { ContentType = dataType };
    }

    /// <summary>
    /// Adds a type source that loads objects from a sub-partition of the hub.
    /// </summary>
    /// <typeparam name="T">The type to load from the partition.</typeparam>
    /// <param name="subPartition">The sub-partition path relative to the hub (e.g., "Source"). If null, uses hub path directly.</param>
    /// <param name="collectionName">The collection name to use. If null, uses subPartition or type name.</param>
    public MeshDataSource WithType<T>(string? subPartition, string? collectionName = null) where T : class
    {
        if (_persistenceCore == null)
        {
            _logger?.LogWarning("MeshDataSource: No persistence core, using basic type source for {Type}", typeof(T).Name);
            return WithType<T>(null);
        }

        // Register the type with the specified collection name if provided
        var effectiveCollectionName = collectionName ?? subPartition ?? typeof(T).Name;
        if (effectiveCollectionName != typeof(T).Name)
        {
            Workspace.Hub.TypeRegistry.WithType(typeof(T), effectiveCollectionName);
        }

        var partitionTypeSource = new PartitionTypeSource<T>(Workspace, Id, _persistenceCore, _hubPath, subPartition, collectionName);
        return WithTypeSource(typeof(T), partitionTypeSource);
    }

    /// <summary>
    /// Creates an instance of the ContentType, initializing properties from a MeshNode.
    /// Pre-populates ContentType properties from MeshNode properties using [MeshNodeProperty] attribute mappings.
    /// </summary>
    /// <param name="node">The MeshNode to copy properties from</param>
    /// <returns>A new instance of ContentType with MeshNode properties mapped, or null if no ContentType is registered</returns>
    public object? CreateContentInstance(MeshNode node)
    {
        if (ContentType == null)
        {
            _logger?.LogDebug("No ContentType registered for MeshDataSource");
            return null;
        }

        // If node already has content of the correct type, return it
        if (node.Content != null)
        {
            if (ContentType.IsInstanceOfType(node.Content))
                return node.Content;

            // If content is JsonElement, deserialize it using Hub's JsonSerializerOptions
            // This ensures proper handling of polymorphic types, custom converters, and type discriminators
            if (node.Content is System.Text.Json.JsonElement jsonElement)
            {
                try
                {
                    var deserialized = System.Text.Json.JsonSerializer.Deserialize(jsonElement.GetRawText(), ContentType, Workspace.Hub.JsonSerializerOptions);
                    if (deserialized != null)
                        return deserialized;
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Failed to deserialize JsonElement content for {Path}", node.Path);
                    // Fall through to create new instance
                }
            }
        }

        // Create a new instance
        object instance;
        try
        {
            instance = Activator.CreateInstance(ContentType) ?? throw new InvalidOperationException($"Could not create instance of {ContentType.Name}");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not create instance of {ContentType} for node {Path}. Ensure it has a parameterless constructor.",
                ContentType.Name, node.Path);
            return null;
        }

        // Pre-populate ContentType properties from MeshNode properties via [MeshNodeProperty] mappings
        var mappings = GetMeshNodePropertyMappings(ContentType);

        // Map MeshNode.Name
        if (mappings.TryGetValue("Name", out var nameProp) && !string.IsNullOrEmpty(node.Name))
        {
            instance = SetPropertyValue(instance, nameProp, node.Name);
        }

        // Map MeshNode.Icon
        if (mappings.TryGetValue("Icon", out var iconProp) && !string.IsNullOrEmpty(node.Icon))
        {
            instance = SetPropertyValue(instance, iconProp, node.Icon);
        }

        // Map MeshNode.Category
        if (mappings.TryGetValue("Category", out var catProp) && !string.IsNullOrEmpty(node.Category))
        {
            instance = SetPropertyValue(instance, catProp, node.Category);
        }

        return instance;
    }

    /// <summary>
    /// Gets all MeshNode property mappings from a ContentType.
    /// Returns a dictionary from MeshNode property name to ContentType PropertyInfo.
    /// </summary>
    private static Dictionary<string, PropertyInfo> GetMeshNodePropertyMappings(Type contentType)
    {
        var mappings = new Dictionary<string, PropertyInfo>();

        foreach (var prop in contentType.GetProperties())
        {
            var attr = prop.GetCustomAttribute<MeshNodePropertyAttribute>();
            if (attr?.MeshNodeProperty != null)
            {
                mappings[attr.MeshNodeProperty] = prop;
            }
        }

        return mappings;
    }

    /// <summary>
    /// Sets a property value on an object, handling both mutable classes and immutable records.
    /// For records, uses the "with" pattern by creating a new instance.
    /// </summary>
    private static object SetPropertyValue(object instance, PropertyInfo property, object? value)
    {
        if (value == null)
            return instance;

        // Check if property has a setter
        if (property.SetMethod != null && property.SetMethod.IsPublic)
        {
            property.SetValue(instance, value);
            return instance;
        }

        // For records with init-only setters, we need to create a new instance
        // Check if this is a record type by looking for <Clone>$ method
        var cloneMethod = instance.GetType().GetMethod("<Clone>$");
        if (cloneMethod != null)
        {
            // Clone the instance
            var cloned = cloneMethod.Invoke(instance, null);
            if (cloned != null)
            {
                // Set the property via the backing field
                var backingField = instance.GetType().GetField($"<{property.Name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                if (backingField != null)
                {
                    backingField.SetValue(cloned, value);
                    return cloned;
                }
            }
        }

        return instance;
    }
}
