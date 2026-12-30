using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// Registers the controlled I/O pools as mesh-scoped singletons.
/// </summary>
public static class IoPoolServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IoPoolRegistry"/> (and its <see cref="IoPoolOptions"/>)
    /// as singletons. Uses <c>TryAddSingleton</c> so a host that pre-registered
    /// custom caps wins. Called once from <c>MeshBuilder</c>; the registry is then
    /// resolvable by every leaf adapter via <c>sp.GetService&lt;IoPoolRegistry&gt;()</c>
    /// and disposed with the mesh.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// Optional override of the default caps, e.g. <c>o =&gt; o with { Blob = 64 }</c>.
    /// </param>
    public static IServiceCollection AddIoPools(
        this IServiceCollection services,
        Func<IoPoolOptions, IoPoolOptions>? configure = null)
    {
        services.TryAddSingleton(_ =>
            configure is null ? new IoPoolOptions() : configure(new IoPoolOptions()));
        services.TryAddSingleton<IoPoolRegistry>();
        // The create write stage's per-partition admission (MeshWeaver#7464): mesh-scoped, so every
        // node-operations hub of this mesh shares one count per partition.
        services.TryAddSingleton(sp =>
        {
            var options = sp.GetService<MeshWeaver.Mesh.Services.MeshOperationOptions>()
                          ?? new MeshWeaver.Mesh.Services.MeshOperationOptions();
            return new CreateWriteAdmission(options.CreateWritesInFlightPerPartition, options.CreateWritesInFlightPerSubtree);
        });
        // The copies whose not yet started creates are taken back when the copy gives up (#10467).
        services.TryAddSingleton<CopyCreateRegistry>();
        // The drainable-subscribe scheduler for layout-area renders. Lets LayoutAreaHost (which sits
        // BELOW this assembly and cannot reference IoPoolRegistry) route its render subscribes through
        // the drainable Layout pool via the IPooledSubscribeScheduler abstraction, so teardown's
        // DrainAll() cancel+joins them before the scope disposes / NodeType ALCs unload (the endemic
        // teardown SIGSEGV).
        services.TryAddSingleton<IPooledSubscribeScheduler, IoPoolSubscribeScheduler>();
        // The blocking-read edge for code below this assembly — the XML-documentation reader's cold
        // read of a documentation file runs here, never on the thread that is building a view
        // (Doc/Architecture/XmlDocumentationReader).
        services.TryAddSingleton<IBlockingReadScheduler, IoPoolBlockingReadScheduler>();
        // The async half of mesh teardown — resources enqueue async cleanup here from
        // their sync Dispose(); the mesh's DisposeAsync drains it before the scope dies.
        services.TryAddSingleton<AsyncDisposeQueue>();
        // The terminal "all is done" signal — completed exactly once by the teardown
        // orchestrator (MeshTeardownExtensions) after EVERY drain phase, carrying the
        // TeardownReport. Subscribe to this (never to DisposalCompleted alone) before
        // disposing the scope / unloading node ALCs / starting the next mesh.
        services.TryAddSingleton<MeshTeardownSignal>();
        // …and the point AFTER it: every collectible load context this mesh retired has really been
        // collected (Plugins#1605). The signal above fires when teardown has REQUESTED the unloads;
        // the next mesh must not start until they have happened — see CollectibleContextUnloads.
        services.TryAddSingleton<CollectibleContextUnloads>();
        // Closes a hosted hub's OWN lifetime scope in teardown ORDER: now on a live mesh, after the
        // drains above (DrainAll → AsyncDisposeQueue → the signal) while the mesh is tearing down.
        // HostedHubsCollection sits BELOW this assembly and resolves the abstraction; without it a
        // child scope closed on the hub's DisposalCompleted alone went down UNDER the pooled leaves
        // and query pipelines still resolving from it (the ObjectDisposedException straggler class).
        services.TryAddSingleton<IHubScopeDisposalSequencer, TeardownOrderedScopeDisposal>();
        // Mesh-scoped, so in-flight activity runs are counted per mesh and the counter dies with
        // it (NoStaticState). Teardown quiesces on this — see ActivityTracker.
        services.TryAddSingleton<ActivityTracker>();
        // Teardown drains of a disposing hub run on dedicated threads, never behind the pool's queue (#5799).
        services.TryAddSingleton<IDisposalDrainScheduler, DisposalDrainLane>();
        return services;
    }
}
