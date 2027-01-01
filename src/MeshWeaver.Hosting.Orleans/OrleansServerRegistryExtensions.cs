using MeshWeaver.Hosting;
using MeshWeaver.Connection.Orleans;
using MeshWeaver.Hosting.Persistence;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MeshWeaver.Graph;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>
/// Host-builder extension methods that configure a host as a MeshWeaver Orleans silo server,
/// wiring the Orleans silo, mesh services, streams and grain call filters.
/// </summary>
public static class OrleansServerRegistryExtensions
{
    /// <summary>
    /// Configures the application host as a MeshWeaver Orleans mesh server at the given address,
    /// applying the standard silo configuration and any caller-supplied Orleans customisation.
    /// </summary>
    /// <param name="hostBuilder">The application host builder to configure.</param>
    /// <param name="address">The mesh address this server hosts.</param>
    /// <param name="orleansConfiguration">Optional additional Orleans silo configuration applied after the standard setup.</param>
    /// <param name="configurePubSubStore">Optional DURABLE backing for the streaming pub-sub
    /// subscription registry — see <see cref="ConfigureMeshWeaverServer"/>. A host that can ever run
    /// more than one silo MUST supply this; leaving it null keeps the single-silo-only in-memory
    /// store. Supplying it also requires the persistence to declare
    /// <see cref="CrossProcessChangeDelivery"/>, or the silo refuses to start (#4802).</param>
    /// <returns>The configured mesh host application builder for further chaining.</returns>
    public static MeshHostApplicationBuilder UseOrleansMeshServer(
        this IHostApplicationBuilder hostBuilder,
        Address address,
        Func<ISiloBuilder, ISiloBuilder>? orleansConfiguration = null,
        Action<ISiloBuilder>? configurePubSubStore = null
        )
    {
        var meshBuilder = hostBuilder.CreateOrleansConnectionBuilder(address);
        meshBuilder.Host.UseOrleans(silo =>
        {
            silo.ConfigureMeshWeaverServer(configurePubSubStore);
            if(orleansConfiguration is not null)
                orleansConfiguration.Invoke(silo);
        });
        return meshBuilder.UseOrleansMeshServer();
    }
    /// <summary>
    /// Configures the host as a MeshWeaver Orleans mesh server using a generated mesh address
    /// and the standard silo configuration.
    /// </summary>
    /// <param name="hostBuilder">The host builder to configure.</param>
    /// <returns>The configured mesh host builder for further chaining.</returns>
    public static MeshHostBuilder UseOrleansMeshServer(this IHostBuilder hostBuilder)
        => hostBuilder.UseOrleansMeshServer(configurePubSubStore: null);

    /// <summary>
    /// Configures the host as a MeshWeaver Orleans mesh server using a generated mesh address, with
    /// an optional DURABLE PubSubStore — the marker of a host that runs as one of several silos,
    /// which since #4802 also means it registers no Orleans memory stream. See
    /// <see cref="ConfigureMeshWeaverServer"/>.
    /// </summary>
    /// <param name="hostBuilder">The host builder to configure.</param>
    /// <param name="configurePubSubStore">The durable PubSubStore registration, or null for a
    /// single-process host.</param>
    /// <returns>The configured mesh host builder for further chaining.</returns>
    public static MeshHostBuilder UseOrleansMeshServer(
        this IHostBuilder hostBuilder, Action<ISiloBuilder>? configurePubSubStore)
    {
        var meshBuilder = hostBuilder.CreateOrleansConnectionBuilder();
        meshBuilder.Host.UseOrleans(silo =>
        {
            silo.ConfigureMeshWeaverServer(configurePubSubStore);
        });
        return meshBuilder.UseOrleansMeshServer();
    }

    internal static TBuilder UseOrleansMeshServer<TBuilder>(this TBuilder builder)
        where TBuilder : MeshBuilder
    {

        builder.ConfigureHub(conf => conf
            .WithTypes(typeof(StreamActivity))
            .AddMeshTypes()
        );

        return builder;
    }

    /// <summary>
    /// Applies the standard MeshWeaver silo configuration: the PubSub store grain storage, memory
    /// streams for a SINGLE-PROCESS host only, and the access-context incoming grain call filter.
    ///
    /// <para>🚨 <b>Since #4802 a multi-silo host (a durable <paramref name="configurePubSubStore"/>)
    /// registers NO memory stream.</b> Every cross-silo leg there is a directed grain call and every
    /// commit travels on the store's own feed, so the history below describes why the durable store
    /// was once a correctness decision for the stream; it remains the marker of a multi-silo host.</para>
    ///
    /// <para>🚨 <b><paramref name="configurePubSubStore"/> is a correctness decision, not a tuning
    /// knob (issue #1729).</b> Cross-silo delivery to every <c>StreamRoutedAddressTypes</c> hub
    /// (<c>mesh</c>, <c>portal</c>, <c>client</c>, <c>cache</c>, <c>import</c>) — which includes
    /// every REPLY to such a hub — rides an Orleans memory stream, and whether that stream can find
    /// its subscriber is decided entirely by what backs <see cref="StreamProviders.PubSubStore"/>.
    /// With the in-memory default, the subscription registry dies with the silo that happened to
    /// host the <c>PubSubRendezvousGrain</c>: the consumer's handle stays valid, the publish still
    /// reports success, and the message is DISCARDED with no error anywhere. Every rolling deploy
    /// creates that silo departure, which is how memex-cloud served ~50 % of anonymous content reads
    /// and hung the rest for a full 60 s reply budget across several image rolls.</para>
    ///
    /// <para>So: <b>a host that can ever run more than one silo MUST pass a durable store</b> (the
    /// portal derives it from its clustering provider — Postgres for AdoNet clustering). Leaving it
    /// null selects <c>AddMemoryGrainStorage</c>, which is correct ONLY for a process that is a
    /// cluster of one by construction: the Monolith, a local <c>UseLocalhostClustering</c> silo, the
    /// bake silo, and in-process <c>TestCluster</c> fixtures (whose "silos" share one process and one
    /// memory store, which is exactly why an in-process cluster cannot reproduce this defect).</para>
    ///
    /// <para>Full reference:
    /// <c>src/MeshWeaver.Documentation/Data/Architecture/OrleansStreamPubSubDurability.md</c>.</para>
    /// </summary>
    /// <param name="silo">The Orleans silo builder to configure.</param>
    /// <param name="configurePubSubStore">Registers the grain storage named
    /// <see cref="StreamProviders.PubSubStore"/>. When null, an in-memory store is registered —
    /// single-silo hosts only. The delegate is invoked INSTEAD of the memory registration, so the
    /// store has exactly one provider and no accidental last-one-wins shadowing. A non-null delegate
    /// marks a multi-silo host, and such a silo refuses to start unless its persistence declares
    /// <see cref="CrossProcessChangeDelivery"/> (#4802; see <c>CrossProcessChangeDeliveryValidator</c>).</param>
    /// <returns>The same silo builder for further chaining.</returns>
    public static ISiloBuilder ConfigureMeshWeaverServer(
        this ISiloBuilder silo,
        Action<ISiloBuilder>? configurePubSubStore = null)
    {
        // 🚨 SILO-ONLY, deliberately not in AddOrleansMeshServices. IClusterMembershipService and
        // ILocalSiloDetails exist only in a silo's container, and AddOrleansMeshServices also runs on
        // the Orleans CLIENT host — registering there would produce a service that throws on
        // resolution. Consumers treat "not registered" as "no cluster" (ClusterMemberState.Unknown),
        // which is exactly right for a client, a monolith, or a test.
        silo.ConfigureServices(services =>
        {
            services.TryAddSingleton<IClusterMembership, OrleansClusterMembership>();
            // 🚨 The EDGE sibling, registered under the SAME silo-only rule and for the same reason
            // ISiloStatusOracle exists nowhere else. It is what lets the pod-hub claim re-assert
            // itself when the grain directory it publishes into is re-partitioned — see
            // IClusterMembershipFeed and OrleansRoutingService.AttachPodHub. Absent on a client or
            // a monolith, where membership cannot change under this process at all.
            services.TryAddSingleton<IClusterMembershipFeed, OrleansClusterMembershipFeed>();
            // What a pod-hub claim is checked against after a refused answer (#10488). See IPodHubDirectory.
            services.TryAddSingleton<IPodHubDirectory, PodHubDirectory>();
            // #6865: the cluster-wide DRAIN signal membership cannot give (a draining pod stays
            // Active). The roster is what MessageHubGrain's singleton hand-off reads so it never picks
            // a draining peer; the announcer is how a draining silo fills its peers' rosters.
            // Silo-only for the same reason as the two above.
            services.TryAddSingleton<ClusterDrainRoster>();
            services.AddHostedService<ClusterDrainAnnouncer>();
            // #9479: a draining silo places new per-node hubs on a silo that stays. Replaces Orleans'
            // prefer-local director in THIS process only, which is what makes it safe in a cluster of
            // two builds — see the class remarks.
            // The signal is the mesh's own singleton; a silo built without the mesh services gets an idle one.
            services.TryAddSingleton<HostDrainSignal>();
            services.AddKeyedSingleton<global::Orleans.Runtime.Placement.IPlacementDirector, DrainAwarePreferLocalPlacementDirector>(
                typeof(global::Orleans.Runtime.PreferLocalPlacement));
            // 🚨 Issue #5037. Placing a [StatelessWorker] (routing/default above all) must never wait
            // on a REMOTE directory partition for an answer that can only be "not registered" — see
            // StatelessWorkerGrainDirectoryResolver. Silo-only for the same reason as the two above:
            // a grain directory resolver exists only where placement does.
            services.AddSingleton<global::Orleans.Runtime.GrainDirectory.IGrainDirectoryResolver,
                StatelessWorkerGrainDirectoryResolver>();
            // 🚨 Issue #6189. A silo must never SEND a request the silos of the previous platform
            // generation cannot DECODE: during a rolling update both generations share one cluster
            // for the whole drain window. Orleans 10.4 added content-addressed manifest retrieval
            // (IClusterManifestSystemTarget.GetSiloManifestHash / GetSiloManifestByHash /
            // GetClusterManifestHashSummary — aliases 3D9B7FE6, 93B8854F, 25AE6E4A) ON by default,
            // with no capability negotiation. A 10.3 silo has no invokable for those aliases, so
            // every manifest refresh a 10.4 silo made against it failed in Connection.ProcessIncoming
            // with "Unable to resolve type alias" (121 errors over one roll on memex, 2026-10-06).
            // The direct path — ISiloManifestSystemTarget.GetSiloManifest, alias 1857A4C8 — is
            // understood by every 10.x silo, and it is the one this setting selects. The hash path
            // only saves refetching identical manifests, which a cluster of a handful of silos never
            // notices. Pinned by CrossGenerationManifestExchangeTest; see RollingUpdateBuildTolerance.
            services.Configure<global::Orleans.Configuration.ClusterManifestOptions>(
                options => options.EnableContentAddressedRetrieval = false);
            // Issue #6395. A healthy silo must not be voted dead by a probe stall that a live
            // process recovers from. ClusterMembershipTolerance widens Orleans' probe window for
            // every MeshWeaver silo; it is registered FIRST in the container, so a host's, a
            // deployment's or a test fixture's explicit ClusterMembershipOptions still wins.
            // Pinned by ClusterMembershipToleranceTest.
            services.AddMeshWeaverClusterMembershipTolerance();
            // #7842: the per-silo carrier that tells the ASKER of a refused reply, addressed by silo
            // and alive through ShuttingDown — see ISiloLocalDeliveryService. Silo-only: a grain
            // service and its client exist only where Orleans runs system targets.
            services.AddGrainService<SiloLocalDeliveryService>();
            services.AddSingleton<SiloLocalDeliveryClient>();
            // #9152: a placement Orleans cancels because THIS silo is stopping logs "Failed to
            // address message" at Warning, not Error — shutdown is lifecycle, not a fault (the
            // #9861 rule). Silo-only: only a silo places. See ShutdownPlacementLogLevel.
            services.AddShutdownPlacementLogLevel();
        });

        // 🚨 INSTEAD of, never in addition to. Two providers under the same name leave the
        // effective store decided by registration order — a deployment that had correctly asked
        // for durability could still be running on RAM. OrleansPubSubStoreConfigurationTest pins
        // "exactly one, and it is the caller's" for precisely that reason.
        if (configurePubSubStore is null)
        {
            // 🚨 THE MEMORY STREAM IS A SINGLE-PROCESS FACILITY NOW — #4802. Only a host that is a
            // cluster of one by construction (the Monolith, a localhost silo, the bake silo, an
            // in-process TestCluster, which also hosts client-side hubs that need it) registers it.
            silo.AddMemoryStreams(StreamProviders.Memory);
            silo.AddMemoryGrainStorage(StreamProviders.PubSubStore);
        }
        else
        {
            // A MULTI-SILO host registers NO memory stream. Its queue grains live in the RAM of one
            // silo each, so every roll lost what they held and the pulling agents retried against a
            // departed silo on every membership change (#4802's SiloUnavailableException site). Every
            // cross-silo leg is a directed grain call here — forward deliveries, NACKs (RoutingGrain
            // .PostFailure), and the pod-hub claim — and every commit reaches every silo through the
            // store's own feed (PostgreSQL LISTEN/NOTIFY). The PubSubStore is still registered as
            // supplied: it is harmless without a stream, and its presence is what marks this host
            // multi-silo.
            configurePubSubStore(silo);
            // 🚨 #4802: a durable PubSubStore is this host saying "I run as one of several silos",
            // and several silos are correct only over a store whose change feed reaches every
            // process. The silo REFUSES to start unless its persistence declares that — see
            // CrossProcessChangeDeliveryValidator. Single-process hosts (null above) never meet it.
            silo.Services.AddSingleton<global::Orleans.IConfigurationValidator,
                CrossProcessChangeDeliveryValidator>();
        }

        return silo.AddIncomingGrainCallFilter<AccessContextGrainCallFilter>();
    }

    internal static MeshHostApplicationBuilder CreateOrleansConnectionBuilder(this IHostApplicationBuilder hostBuilder, Address address)
    {
        var builder = new MeshHostApplicationBuilder(hostBuilder, address);
        builder.ConfigureMeshWeaver();
        builder.ConfigureServices(services =>
            services.AddOrleansMeshServices());

        return builder;
    }
    internal static MeshHostBuilder CreateOrleansConnectionBuilder(this IHostBuilder hostBuilder)
    {
        var builder = new MeshHostBuilder(hostBuilder, AddressExtensions.CreateMeshAddress());
        builder.ConfigureMeshWeaver();
        builder.Host.ConfigureServices(services =>
        {
            services.AddOrleansMeshServices();
        });

        return builder;
    }

    /// <summary>
    /// Registers the default Orleans mesh services — partitioned in-memory persistence, the
    /// Orleans routing service and the mesh catalog (with its process-local change feed) —
    /// using try-add semantics so a caller may register replacements first.
    /// </summary>
    /// <param name="services">The service collection to add the mesh services to.</param>
    /// <returns>The same service collection for further chaining.</returns>
    public static IServiceCollection AddOrleansMeshServices(this IServiceCollection services)
    {
        // Register defaults if not already registered - user can register their own first.
        // Partition routing is the default (see OrleansConnectionExtensions for rationale).
        services.AddPartitionedInMemoryPersistence();
        services.TryAddSingleton<IRoutingService, OrleansRoutingService>();
        // Deterministic streaming-readiness signal (silo lifecycle → Active) that the routing
        // service orders its Orleans stream subscriptions on — see OrleansStreamingReadiness.
        services.AddOrleansStreamingReadiness();
        // 🚨 Cancel + JOIN the pooled I/O before the silo releases. The silo is itself a hosted
        // service, so it stops BEFORE MeshTeardownHostedService (which drains in StoppedAsync) —
        // every grain has already deactivated and unloaded its collectible ALC by then. A pooled
        // leaf still executing that ALC's code when it unloads is the use-after-unload SIGSEGV
        // at process exit (#613). Subscribed at stage First ⇒ stops LAST, so grains keep their
        // full chance to flush before the terminal drain. See IoPoolSiloTeardown.
        services.AddIoPoolSiloTeardown();
        // A stalled ThreadPool names its own frames: the liveness heartbeat (when the host arms it)
        // captures the pool workers' stacks once on a tick with no completions and work queued —
        // the [POOLSTALL] line (MeshWeaver#5388).
        services.AddThreadPoolWorkerStacks();
        // 🚨 Let ACCEPTED routing work LAND before the silo stops (issue #2638). RoutingGrain's
        // turn is O(1), so Orleans' grain deactivation never waits on a route; the leg runs on
        // the routing pool but holds its permit only for the subscribe; and the per-node delivery
        // plus every NACK were detached from even that. The silo stop therefore ran — grains
        // deactivated, transport stopped, mesh drained, container disposed — over legs that were
        // still executing, and their tails died resolving grain proxies from a disposed DI container
        // scope. RoutingQuiescence counts that work; its participant holds the silo stop at stage
        // Active (BEFORE membership announces ShuttingDown and BEFORE any grain deactivates) until
        // the count is zero, bounded, so each leg lands or is NACK'd over a live transport.
        services.AddRoutingQuiescence().AddSiloStopTimeline(); // #6392: timestamps every silo stop stage (SiloStopTimeline) so a departing silo's own log shows where its stop spent its time
        // The root mesh hub's cross-silo REPLY stream (core#694 layer 2) — see
        // RootMeshHubReplyStreamService for the full story.
        services.AddRootMeshHubReplyStream();
        // Same wiring as the monolith: defined NodeTypes register their content types at start,
        // instance or no instance (see ContentTypeRegistrationSweep).
        services.AddContentTypeRegistrationSweep();

        // Mesh-scoped registry of the last per-grain activation failure. MessageHubGrain
        // records the real activation error here (the same one it feeds to _hubReadyRaw.OnError);
        // RoutingGrain falls back to it when a persistent activation-fault loop would otherwise
        // NACK the raw Orleans rejection ("DeactivateOnIdle was called … Rejecting now") instead
        // of the actual cause (a compilation failure). See issue #464, Defect 3.
        // The registry listens to cache-only invalidations so every replica clears stale errors
        // without turning a database echo into a second logical event delivery.
        services.TryAddSingleton(sp => sp.GetService<IMeshInvalidationFeed>() is { } invalidations
            ? GrainActivationFailureRegistry.FromInvalidationFeed(invalidations)
            : new GrainActivationFailureRegistry(sp.GetService<IMeshChangeFeed>()));

        // 🚨 No Orleans change feed (#4802). IMeshChangeFeed is the process-local feed AddMeshCatalog
        // registers; what another silo committed reaches this process through the STORAGE layer's
        // own cross-process feed (PostgreSQL LISTEN/NOTIFY → IStorageAdapter.Changes →
        // StorageChangeFeedRelay → IMeshInvalidationFeed). The memory-stream broadcast that used to
        // sit here was already shadowed by that registration's TryAdd, and its subscriber grain was
        // one activation per CLUSTER, so it never delivered to every silo. Durable Streams Are Mesh
        // Nodes → "Cross-silo change notifications".
        services.AddMeshCatalog();

        return services;
    }


}
