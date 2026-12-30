using MeshWeaver.Graph.Configuration;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Data.Completion;
using MeshWeaver.Hosting.Completion;
using MeshWeaver.Hosting.Persistence.Http;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Activity;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using MeshWeaver.Compiler;
namespace MeshWeaver.Hosting.Persistence;

/// <summary>
/// Extension methods for registering persistence services.
/// </summary>
public static class PersistenceExtensions
{
    /// <summary>
    /// Keyed-service key used to expose the un-decorated <see cref="IStorageAdapter"/>
    /// to the version-writing decorator (and to <see cref="IVersionQuery"/> factory
    /// type-sniffing for <see cref="FileSystemStorageAdapter"/>).
    /// </summary>
    private const string InnerStorageAdapterKey = "inner";

    /// <summary>
    /// Resolves the RAW, un-decorated storage adapter as <typeparamref name="T"/>.
    ///
    /// <para>🚨 Backends that register a native <c>IMeshQueryProvider</c> over their own adapter
    /// MUST use this, never <c>sp.GetRequiredService&lt;IStorageAdapter&gt;() as TAdapter</c>. The
    /// default <see cref="IStorageAdapter"/> registration is a THREE-deep decorator chain
    /// (<c>SubtreeDeletionGuard</c> → <c>MonotonicWriteGuard</c> → <c>VersionWriting</c>, all
    /// <c>internal sealed</c>), so that cast is guaranteed to yield <c>null</c> once
    /// <see cref="DecorateStorageAdapterWithVersionWriting"/> has run — which
    /// <see cref="AddCoreAndWrapperServices"/> always does. Cosmos hit exactly this: its
    /// keyed-factory lane threw "the selected storage adapter is not Cosmos" at every startup,
    /// even with <c>Graph:Storage:Type = Cosmos</c> correctly set.</para>
    ///
    /// <para>Falls back to the undecorated registration for hosts that never ran the decorator,
    /// so this is safe to call from any registration lane.</para>
    /// </summary>
    /// <typeparam name="T">The concrete adapter type the caller needs.</typeparam>
    /// <returns>The raw adapter, or <c>null</c> when the selected backend is a different one.</returns>
    public static T? GetRawStorageAdapter<T>(this IServiceProvider serviceProvider)
        where T : class, IStorageAdapter
        => serviceProvider.GetKeyedService<IStorageAdapter>(InnerStorageAdapterKey) as T
           ?? serviceProvider.GetRequiredService<IStorageAdapter>() as T;

    /// <summary>Marker singleton: present once <see cref="DecorateStorageAdapterWithVersionWriting"/> ran.</summary>
    private sealed class VersionWritingDecoratedMarker { }

    /// <summary>
    /// Finds the last <see cref="IStorageAdapter"/> registration, re-exposes it as a
    /// keyed singleton with key "inner", then re-registers the default
    /// <see cref="IStorageAdapter"/> service as a <see cref="VersionWritingStorageAdapter"/>
    /// that wraps the inner. Replaces the historical
    /// <c>FileSystemPersistenceService.SaveNodeAsync</c> chokepoint deleted in the
    /// persistence cull (2026-05-12) — without this, every save path skipped the
    /// version-history snapshot.
    ///
    /// <para>This is also the ONE composition point for the write-integrity chain, so the
    /// <see cref="MonotonicWriteGuardStorageAdapter"/> is layered on here as the outermost
    /// decorator: every consumer that resolves <see cref="IStorageAdapter"/> from DI gets a
    /// store that refuses a backward <see cref="MeshNode.Version"/> write.</para>
    ///
    /// <para>Idempotency is via the <see cref="VersionWritingDecoratedMarker"/> singleton:
    /// the previous <c>descriptor.ImplementationType == typeof(VersionWritingStorageAdapter)</c>
    /// check never fired because the decorator is registered as a factory (so
    /// <c>ImplementationType</c> is null). Repeated calls (e.g.
    /// <c>UseOrleansMeshServer</c> wires <c>AddPartitionedInMemoryPersistence</c>
    /// as default, then the host calls another <c>Add…Persistence</c>) stacked
    /// decorators and duplicate keyed <c>"inner"</c> entries — the
    /// <see cref="System.Collections.IEnumerable"/>-mediated cycle that produced
    /// the StackOverflow at Orleans silo bootstrap.</para>
    /// </summary>
    private static void DecorateStorageAdapterWithVersionWriting(IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(VersionWritingDecoratedMarker)))
            return;

        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IStorageAdapter));
        if (descriptor == null) return;

        services.Remove(descriptor);

        // Republish the original descriptor under the keyed slot so the
        // decorator (and IVersionQuery factory) can resolve the inner.
        if (descriptor.ImplementationInstance is IStorageAdapter instance)
        {
            services.AddKeyedSingleton(InnerStorageAdapterKey, instance);
        }
        else if (descriptor.ImplementationFactory != null)
        {
            services.AddKeyedSingleton<IStorageAdapter>(
                InnerStorageAdapterKey,
                (sp, _) => (IStorageAdapter)descriptor.ImplementationFactory(sp));
        }
        else if (descriptor.ImplementationType != null)
        {
            services.AddKeyedSingleton<IStorageAdapter>(
                InnerStorageAdapterKey,
                (sp, _) => (IStorageAdapter)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType));
        }
        else
        {
            // Unknown descriptor shape — put it back as-is and bail.
            services.Add(descriptor);
            return;
        }

        // 🚨 SubtreeDeletionGuard is the OUTERMOST decorator — a write refused because its
        // subtree is being recursively deleted must produce NO side effect anywhere below
        // (no monotonic high-water observation, no version-history snapshot). Below it,
        // MonotonicWriteGuard sits ABOVE the version writer for the same reason: a refused
        // (backward) write must not produce a version-history snapshot either. The deletion
        // guard resolves RecentlyDeletedRegistry lazily (null on meshes without Graph →
        // pass-through) — the SAME mesh-scoped instance the delete handler opens its
        // BeginSubtreeDeletion scope on.
        services.AddSingleton<IStorageAdapter>(sp =>
            new SubtreeDeletionGuardStorageAdapter(
                new MonotonicWriteGuardStorageAdapter(
                    new VersionWritingStorageAdapter(
                        sp.GetRequiredKeyedService<IStorageAdapter>(InnerStorageAdapterKey),
                        sp.GetService<IVersionQuery>(),
                        // A C#-registered NodeType's KeepsHistory is read off the host's static
                        // nodes; the mesh hub's options (resolved at DELETE time, never at
                        // construction — the hub is built on top of this adapter) read the node
                        // being deleted. See VersionWritingStorageAdapter → "Types that keep no history".
                        staticNodeLookup: path => sp.FindStaticNode(path),
                        // Null when the hub is not resolvable → the decorator's own static fallback.
                        readOptions: () => sp.GetService<IMessageHub>()?.JsonSerializerOptions,
                        logger: sp.GetService<ILogger<VersionWritingStorageAdapter>>()),
                    sp.GetService<ILogger<MonotonicWriteGuardStorageAdapter>>()),
                sp.GetService<MeshWeaver.Mesh.Services.RecentlyDeletedRegistry>(),
                sp.GetService<ILogger<SubtreeDeletionGuardStorageAdapter>>()));

        // Sentinel so repeat calls (Orleans default + host-explicit persistence)
        // see the prior decoration and bail above instead of stacking another
        // decorator + another keyed "inner" entry.
        services.AddSingleton<VersionWritingDecoratedMarker>(new VersionWritingDecoratedMarker());
    }

    /// <summary>
    /// Adds persistence configured from Graph:Storage section.
    /// Uses the Type field to select the appropriate storage adapter factory.
    /// </summary>
    /// <param name="builder">The mesh builder</param>
    /// <param name="configuration">Configuration containing Graph:Storage section</param>
    /// <returns>The mesh builder for chaining</returns>
    public static TBuilder AddPersistenceFromConfig<TBuilder>(this TBuilder builder, IConfiguration configuration)
        where TBuilder : MeshBuilder
    {
        builder.ConfigureServices(services => services.AddPersistenceFromConfig(configuration));
        return builder.RegisterMeshQueryCoreOnMeshHub();
    }

    /// <summary>
    /// Registers <see cref="IMeshQueryCore"/> as a singleton on the top-most
    /// mesh hub's service container. Resolves to <see cref="StorageAdapterMeshQueryProvider"/>,
    /// the unsecured surface (no <c>SecurityService</c> dep) used by
    /// <see cref="MeshWeaver.Graph.SyncedQueryMeshNodes"/> and other infrastructure paths
    /// (NavigationService, VUserHelper, etc.).
    ///
    /// <para>Per-node hubs inherit the registration through child-level
    /// resolution, so <c>hub.ServiceProvider.GetRequiredService&lt;IMeshQueryCore&gt;()</c>
    /// works at every hub depth without walking the parent chain.</para>
    ///
    /// <para>This is the SINGLE registration point for <see cref="IMeshQueryCore"/>.
    /// Do not also register it on the root service collection — keeping it on the
    /// mesh hub avoids the AsiaRe-style "service has not been registered" failure
    /// when a per-hub container couldn't see a root-level singleton.</para>
    /// </summary>
    public static TBuilder RegisterMeshQueryCoreOnMeshHub<TBuilder>(this TBuilder builder)
        where TBuilder : MeshBuilder
    {
        // IMeshQueryCore registration moved to the root container — see
        // AddCoreAndWrapperServices / AddPartitionedCoreAndWrapperServices.
        // The cross-instance mirror handler was deleted in the persistence-cull
        // (2026-05-12); the new shape will fan out CreateNodeRequest per node.
        return builder;
    }

    /// <summary>
    /// Adds persistence configured from Graph:Storage section.
    /// Uses the Type field to select the appropriate storage adapter factory.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="configuration">Configuration containing Graph:Storage section</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddPersistenceFromConfig(this IServiceCollection services, IConfiguration configuration)
    {
        var storageConfig = configuration.GetSection("Graph:Storage").Get<GraphStorageConfig>();
        if (storageConfig == null)
        {
            throw new InvalidOperationException(
                "Graph:Storage configuration section is required. " +
                "Configure it in appsettings.json with at least Type and BasePath.");
        }

        return services.AddPersistence(storageConfig);
    }

    /// <summary>
    /// Adds persistence using the specified storage configuration.
    /// Uses the Type field to select the appropriate storage adapter factory.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="config">Storage configuration</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddPersistence(this IServiceCollection services, GraphStorageConfig config)
    {
        // Register FileSystem factory as default
        services.AddKeyedSingleton<IStorageAdapterFactory, FileSystemStorageAdapterFactory>(
            FileSystemStorageAdapterFactory.StorageType);

        // Register the storage adapter using the factory
        services.AddSingleton<IStorageAdapter>(sp =>
        {
            var factory = sp.GetKeyedService<IStorageAdapterFactory>(config.Type);
            if (factory == null)
            {
                throw new InvalidOperationException(
                    $"Unknown storage type: '{config.Type}'. " +
                    $"Ensure the appropriate storage factory is registered " +
                    $"(e.g., AddPostgreSqlStorageFactory, AddCosmosStorageFactory).");
            }

            return factory.Create(config, sp);
        });

        // Register common services and wrapper services
        return services.AddCoreAndWrapperServices();
    }

    /// <summary>
    /// Adds file system persistence to the mesh builder.
    /// </summary>
    /// <param name="builder">The mesh builder</param>
    /// <param name="baseDirectory">The base directory for storing JSON files</param>
    /// <param name="writeOptionsModifier">Optional modifier for JsonSerializerOptions when writing (e.g., to enable WriteIndented)</param>
    /// <returns>The mesh builder for chaining</returns>
    public static TBuilder AddFileSystemPersistence<TBuilder>(
        this TBuilder builder,
        string baseDirectory,
        Func<JsonSerializerOptions, JsonSerializerOptions>? writeOptionsModifier = null)
        where TBuilder : MeshBuilder
    {
        builder.ConfigureServices(services => services.AddFileSystemPersistence(baseDirectory, writeOptionsModifier));
        return builder.RegisterMeshQueryCoreOnMeshHub();
    }

    /// <summary>
    /// Adds file system persistence to the mesh builder.
    /// Alias for AddFileSystemPersistence using the "With" naming convention.
    /// </summary>
    /// <param name="builder">The mesh builder</param>
    /// <param name="basePath">The base path for storing JSON files</param>
    /// <param name="writeOptionsModifier">Optional modifier for JsonSerializerOptions when writing (e.g., to enable WriteIndented)</param>
    /// <returns>The mesh builder for chaining</returns>
    public static TBuilder WithFileSystemPersistence<TBuilder>(
        this TBuilder builder,
        string basePath,
        Func<JsonSerializerOptions, JsonSerializerOptions>? writeOptionsModifier = null)
        where TBuilder : MeshBuilder
        => builder.AddFileSystemPersistence(basePath, writeOptionsModifier);

    /// <summary>
    /// Adds in-memory persistence to the mesh builder (no file system backing).
    /// </summary>
    /// <param name="builder">The mesh builder</param>
    /// <returns>The mesh builder for chaining</returns>
    public static TBuilder AddInMemoryPersistence<TBuilder>(this TBuilder builder)
        where TBuilder : MeshBuilder
    {
        builder.ConfigureServices(services => services.AddInMemoryPersistence());
        return builder.RegisterMeshQueryCoreOnMeshHub();
    }

    /// <summary>
    /// Adds in-memory persistence to the mesh builder (no file system backing).
    /// Alias for AddInMemoryPersistence using the "With" naming convention.
    /// </summary>
    /// <param name="builder">The mesh builder</param>
    /// <returns>The mesh builder for chaining</returns>
    public static TBuilder WithInMemoryPersistence<TBuilder>(this TBuilder builder)
        where TBuilder : MeshBuilder
        => builder.AddInMemoryPersistence();

    /// <summary>
    /// Adds in-memory persistence (no file system backing) using a single
    /// <c>AdapterPersistenceService</c> singleton. Use this when the test
    /// or app does not need <see cref="IPartitionStorageProvider"/> rules
    /// (e.g. <c>EmbeddedResourcePartition</c>) — those go through the
    /// routing core and require <see cref="AddPartitionedInMemoryPersistence(IServiceCollection)"/>.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddInMemoryPersistence(this IServiceCollection services)
    {
        // The in-memory adapter owns its own IsolatedChangeFeed and surfaces it via
        // IStorageAdapter.Changes — synced-query providers subscribe there. No standalone
        // IDataChangeNotifier service needed. (An IsolatedChangeFeed, never a plain Subject:
        // see the field comment on InMemoryStorageAdapter for the fan-out abort it prevents.)
        services.TryAddSingleton<IStorageAdapter>(sp =>
            new InMemoryStorageAdapter(
                sp.GetService<ILogger<InMemoryStorageAdapter>>()));
        RegisterDefaultAssemblyStore(services);
        return services.AddCoreAndWrapperServices();
    }

    /// <summary>
    /// Adds in-memory persistence using the partition-routing stack. Each
    /// first-segment partition gets its own <c>AdapterPersistenceService</c>
    /// via <c>InMemoryPartitionedStoreFactory</c>; explicit
    /// <see cref="IPartitionStorageProvider"/> rules (e.g.
    /// <see cref="EmbeddedResourcePartitionStorageProvider"/> registered by
    /// <c>AddEmbeddedResourcePartition</c>) are honoured first-match-wins; the
    /// in-memory factory is the writable catch-all fallback. Static partitions
    /// (<see cref="PartitionDefinition"/> with <c>DataSource = "static"</c>) are
    /// surfaced read-only by <c>RoutingPersistenceServiceCore</c>.
    ///
    /// <para>Use this when the host registers <c>EmbeddedResourcePartition</c>
    /// rules — e.g. <c>MeshWeaver.Documentation.DocumentationExtensions.AddDocumentation</c>.
    /// Plain <see cref="AddInMemoryPersistence(IServiceCollection)"/> registers a
    /// single store and bypasses the routing core, so embedded-resource
    /// partitions wouldn't be reachable.</para>
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddPartitionedInMemoryPersistence(this IServiceCollection services)
    {
        // One shared in-memory adapter + provider — InMemoryPartitionStorageProvider
        // is a wildcard catch-all that handles every first-segment partition.
        services.AddSingleton<InMemoryStorageAdapter>(sp =>
            new InMemoryStorageAdapter(sp.GetService<ILoggerFactory>()?.CreateLogger<InMemoryStorageAdapter>()));
        services.AddSingleton<IPartitionStorageProvider>(sp =>
            new InMemoryPartitionStorageProvider(sp.GetRequiredService<InMemoryStorageAdapter>()));
        RegisterDefaultAssemblyStore(services);
        return services.AddPartitionedCoreAndWrapperServices();
    }

    /// <summary>
    /// Mesh-builder shortcut for <see cref="AddPartitionedInMemoryPersistence(IServiceCollection)"/>.
    /// Also registers <c>IMeshQueryCore</c> on the top-most mesh hub.
    /// </summary>
    public static TBuilder AddPartitionedInMemoryPersistence<TBuilder>(this TBuilder builder)
        where TBuilder : MeshBuilder
    {
        builder.ConfigureServices(services => services.AddPartitionedInMemoryPersistence());
        return builder.RegisterMeshQueryCoreOnMeshHub();
    }

    /// <summary>
    /// Adds an existing in-memory storage adapter instance.
    /// Useful for tests that need to seed data before the hub is initialized.
    /// </summary>
    public static IServiceCollection AddInMemoryPersistence(this IServiceCollection services, IStorageAdapter adapter)
    {
        services.AddSingleton(adapter);
        RegisterDefaultAssemblyStore(services);
        return services.AddCoreAndWrapperServices();
    }

    /// <summary>
    /// Default IAssemblyStore: per-process temp-dir FileSystem store. TryAddSingleton
    /// so callers that wire an explicit store (production: AddBlobAssemblyStore;
    /// dev monolith / test base: AddFileSystemAssemblyStore) still win. Without
    /// this fallback, dynamic NodeType compiles run with NullAssemblyStore — the
    /// compile produces a DLL but UploadToStoreIfNeeded silently skips, the
    /// NodeTypeDefinition write-back stamps Status=Ok with null
    /// LatestAssembly{Collection,Path}, and slow-path enrichment stalls every
    /// per-instance hub waiting for assembly fields that never arrive (repro:
    /// MeshNodeVersionSyncTest after AddInMemoryPersistence override that
    /// skipped the base class's AddFileSystemAssemblyStore call).
    /// </summary>
    private static void RegisterDefaultAssemblyStore(IServiceCollection services)
    {
        services.TryAddSingleton<IAssemblyStore>(sp =>
            new MeshWeaver.Compiler.FileSystemAssemblyStore(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    $"MeshWeaver-AssemblyStore-pid{System.Environment.ProcessId}"),
                sp.GetRequiredService<ILogger<MeshWeaver.Compiler.FileSystemAssemblyStore>>(),
                MeshWeaver.Compiler.AssemblyStoreExtensions.KeepVersionsPerType(
                    sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>())));
    }

    /// <summary>
    /// Resolves the mesh-scoped <see cref="IoPoolRegistry"/> from the provider, failing LOUDLY
    /// when none is registered — never falling back to <see cref="IoPool.Unbounded"/>. The
    /// unbounded pool is ledgerless by construction (<c>CurrentInFlight</c> is unconditionally 0),
    /// so I/O routed onto it is invisible to <c>IoPoolRegistry.DrainAll()</c> and the silo
    /// teardown join: a straggler file read can then enter hub construction while the mesh is
    /// tearing down and fault on an unloaded collectible ALC (the issue #613 exit=139 family).
    /// A missing registration is a wiring bug to surface at construction time, not to paper over.
    /// </summary>
    internal static IoPoolRegistry GetRequiredIoPoolRegistry(this IServiceProvider serviceProvider)
        => serviceProvider.GetService<IoPoolRegistry>()
           ?? throw new InvalidOperationException(
               $"No {nameof(IoPoolRegistry)} is registered in this service provider. File-system " +
               $"persistence bridges its file I/O through the mesh-scoped '{IoPoolNames.FileSystem}' " +
               "pool so mesh teardown can cancel and join it; silently falling back to the " +
               "ledgerless unbounded pool would make that I/O invisible to the teardown drain " +
               "(the issue #613 teardown-crash straggler source). Register the pools via " +
               $"{nameof(IoPoolServiceCollectionExtensions)}.{nameof(IoPoolServiceCollectionExtensions.AddIoPools)}() " +
               "— MeshBuilder does this by default — before adding file-system persistence.");

    /// <summary>
    /// Adds file system persistence that reads directly from disk.
    /// Uses the hub's JsonSerializerOptions for proper type polymorphism.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="baseDirectory">The base directory for storing JSON files</param>
    /// <param name="writeOptionsModifier">Optional modifier for JsonSerializerOptions when writing (e.g., to enable WriteIndented)</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddFileSystemPersistence(
        this IServiceCollection services,
        string baseDirectory,
        Func<JsonSerializerOptions, JsonSerializerOptions>? writeOptionsModifier = null)
    {
        // Factory, not an eager instance: module-contributed parsers (the AI module's agent
        // parser) and the mesh-scoped IoPoolRegistry can only be resolved from the provider.
        // Without the parsers every `.md` carrying `nodeType: Agent` degrades to a plain Markdown
        // node with no error anywhere; without the registry the adapter's file I/O would run on
        // the ledgerless unbounded pool, invisible to the teardown drain (issue #613) — so the
        // registry is resolved LOUDLY, and the logger keeps the change feed's fan-out faults visible.
        services.AddSingleton<IStorageAdapter>(sp => new FileSystemStorageAdapter(
            baseDirectory,
            sp.GetRequiredIoPoolRegistry(),
            writeOptionsModifier,
            logger: sp.GetService<ILoggerFactory>()?.CreateLogger<FileSystemStorageAdapter>(),
            contributedParsers: sp.GetServices<Parsers.IFileFormatParser>()));

        // Register common services and wrapper services
        return services.AddCoreAndWrapperServices();
    }

    /// <summary>
    /// Adds cached file system persistence that pre-loads all files into memory at startup.
    /// All reads are served from the in-memory cache with zero disk I/O.
    /// Designed for test scenarios where repeated disk I/O is a bottleneck.
    /// </summary>
    public static TBuilder AddCachedFileSystemPersistence<TBuilder>(
        this TBuilder builder,
        string baseDirectory,
        Func<JsonSerializerOptions, JsonSerializerOptions>? writeOptionsModifier = null)
        where TBuilder : MeshBuilder
    {
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStorageAdapter>(sp => new CachingStorageAdapter(
                baseDirectory,
                sp.GetRequiredIoPoolRegistry(),
                writeOptionsModifier,
                logger: sp.GetService<Microsoft.Extensions.Logging.ILogger<CachingStorageAdapter>>(),
                contributedParsers: sp.GetServices<Parsers.IFileFormatParser>()));
            return services.AddCoreAndWrapperServices();
        });
        return builder.RegisterMeshQueryCoreOnMeshHub();
    }

    // AddCachedPartitionedFileSystemPersistence deleted — no consumers in
    // src/, test/, samples/, or memex/. CachingStorageAdapter survives for
    // AddCachedFileSystemPersistence (single-partition fixture path).

    /// <summary>
    /// Adds a custom storage adapter with in-memory persistence service.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="storageAdapter">The custom storage adapter</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddPersistence(this IServiceCollection services, IStorageAdapter storageAdapter)
    {
        services.AddSingleton(storageAdapter);

        // Register common services and wrapper services
        return services.AddCoreAndWrapperServices();
    }

    /// <summary>
    /// Adds a custom storage adapter built LAZILY from the real container, with in-memory
    /// persistence service.
    ///
    /// <para>🚨 Prefer this over the instance overload whenever the adapter needs anything else out
    /// of DI. The instance overload forces the caller to have the adapter's dependencies in hand at
    /// REGISTRATION time, and the shortcut that reaches for — <c>services.BuildServiceProvider()</c>
    /// mid-registration — silently builds a SECOND, throwaway container: anything registered after
    /// that line is invisible to it, and any singleton it does resolve is a duplicate of the one the
    /// real container will hand everyone else. Both PostgreSQL simple-persistence lanes and the
    /// Snowflake one read their optional <c>IEmbeddingProvider</c> that way, so the adapter took a
    /// null (or a second instance) purely because of registration ORDER.</para>
    ///
    /// <para>The version-writing/write-guard decorator chain resolves the last
    /// <see cref="IStorageAdapter"/> registration whether it is an instance or a factory, so nothing
    /// downstream can tell the difference.</para>
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="storageAdapterFactory">Builds the adapter from the real service provider.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddPersistence(
        this IServiceCollection services,
        Func<IServiceProvider, IStorageAdapter> storageAdapterFactory)
    {
        // 🚨 The service type is EXPLICIT. `AddSingleton(factory)` has two applicable overloads for a
        // typed `Func<IServiceProvider, IStorageAdapter>` variable — the factory overload
        // (TService = IStorageAdapter) and the implementation-INSTANCE overload
        // (TService = Func<IServiceProvider, IStorageAdapter>, i.e. registering the delegate itself
        // as the service). Both compile. Picking the second would leave IStorageAdapter
        // unregistered, which is this PR's whole bug class arriving through the fix for it.
        services.AddSingleton<IStorageAdapter>(storageAdapterFactory);

        // Register common services and wrapper services
        return services.AddCoreAndWrapperServices();
    }

    // AddPersistence(IServiceCollection, IStorageService) deleted in the cull —
    // IStorageService is gone. Callers register an IStorageAdapter directly
    // and call AddCoreAndWrapperServices().

    /// <summary>
    /// Adds partitioned file system persistence where each top-level path segment
    /// gets its own isolated partition with separate caching.
    /// Files stay in the same directory tree; isolation is logical via routing.
    /// </summary>
    /// <param name="builder">The mesh builder</param>
    /// <param name="baseDirectory">The base directory for storing JSON files</param>
    /// <param name="writeOptionsModifier">Optional modifier for JsonSerializerOptions when writing</param>
    /// <returns>The mesh builder for chaining</returns>
    public static TBuilder AddPartitionedFileSystemPersistence<TBuilder>(
        this TBuilder builder,
        string baseDirectory,
        Func<JsonSerializerOptions, JsonSerializerOptions>? writeOptionsModifier = null)
        where TBuilder : MeshBuilder
    {
        builder.ConfigureServices(services => services.AddPartitionedFileSystemPersistence(baseDirectory, writeOptionsModifier));
        return builder.RegisterMeshQueryCoreOnMeshHub();
    }

    /// <summary>
    /// Adds partitioned file system persistence where each top-level path segment
    /// gets its own isolated partition with separate caching.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <param name="baseDirectory">The base directory for storing JSON files</param>
    /// <param name="writeOptionsModifier">Optional modifier for JsonSerializerOptions when writing</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddPartitionedFileSystemPersistence(
        this IServiceCollection services,
        string baseDirectory,
        Func<JsonSerializerOptions, JsonSerializerOptions>? writeOptionsModifier = null)
    {

        // In-memory routing for Release MeshNodes that the compile watcher
        // emits at {nodeTypePath}/Release/{version}. Registered BEFORE the
        // wildcard FileSystem provider so PersistenceService's first-match-wins
        // iteration picks it for any path containing a /Release/ segment.
        // Rationale: Release nodes are regenerated on every successful compile
        // — persisting them to disk only litters file-system partition
        // directories with per-compile snapshots that go stale across
        // path-format changes (e.g. the _Release → Release rename).
        services.AddSingleton<IPartitionStorageProvider>(sp =>
            new InMemoryPartitionStorageProvider(
                adapter: new InMemoryStorageAdapter(
                    sp.GetService<ILoggerFactory>()?.CreateLogger<InMemoryStorageAdapter>()),
                matches: ContainsReleaseSegment,
                name: "InMemory:Release",
                // Above the durable backends (100): Release nodes must stay
                // in-memory even though FileSystem/PG would claim them. The
                // matches predicate (now enforced by PathFilteringStorageAdapter)
                // scopes the claim to /Release/ paths only.
                priority: 150));

        // One shared FileSystemStorageAdapter + wildcard provider — handles every
        // first-segment partition rooted at baseDirectory. No per-segment store
        // provisioning. A DI factory (not an eager instance) because the mesh-scoped
        // IoPoolRegistry, the logger and the module-contributed parsers only exist on
        // the provider — the former eager `new` here dropped ALL three, so every read
        // and write of a partitioned file-system mesh ran on the ledgerless unbounded
        // pool (invisible to the teardown drain, issue #613) and change-feed fan-out
        // faults were swallowed silently.
        services.AddSingleton(sp => new FileSystemStorageAdapter(
            baseDirectory,
            sp.GetRequiredIoPoolRegistry(),
            writeOptionsModifier,
            logger: sp.GetService<ILoggerFactory>()?.CreateLogger<FileSystemStorageAdapter>(),
            contributedParsers: sp.GetServices<Parsers.IFileFormatParser>()));
        services.AddSingleton<IPartitionStorageProvider>(sp =>
            new FileSystemPartitionStorageProvider(sp.GetRequiredService<FileSystemStorageAdapter>()));

        // Default IAssemblyStore so dynamic NodeType compiles can persist their
        // bytes cross-silo; see RegisterDefaultAssemblyStore for the rationale.
        RegisterDefaultAssemblyStore(services);

        return services.AddPartitionedCoreAndWrapperServices();
    }

    /// <summary>
    /// Matches a path that contains <c>Release</c> as a whole path segment —
    /// the shape <see cref="MeshWeaver.Graph.MeshDataSourceExtensions"/>'s
    /// <c>TryCreateReleaseNode</c> emits at <c>{nodeTypePath}/Release/{version}</c>.
    /// Anchored at start, after a <c>/</c>, and bounded by <c>/</c> or end-of-string
    /// so partition names that merely start with "Release" don't accidentally
    /// match.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex _releaseSegmentRegex =
        new(@"(^|/)Release(/|$)",
            System.Text.RegularExpressions.RegexOptions.Compiled
            | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool ContainsReleaseSegment(string fullPath)
        => !string.IsNullOrWhiteSpace(fullPath) && _releaseSegmentRegex.IsMatch(fullPath);

    /// <summary>
    /// Includes a specific partition by name in selective partitioned persistence.
    /// When at least one IncludePartition call is made, only explicitly included partitions are loaded.
    /// If no IncludePartition calls are made, all partitions are loaded (backward compatibility).
    /// </summary>
    public static TBuilder IncludePartition<TBuilder>(this TBuilder builder, string partitionName)
        where TBuilder : MeshBuilder
    {
        builder.ConfigureServices(services =>
        {
            services.AddSingleton(new PartitionInclusion(partitionName));
            // Also surface every PartitionInclusion as a discoverable
            // Admin/Partition/{name} Partition MeshNode via a static provider.
            // TryAddEnumerable so a host calling IncludePartition multiple times
            // registers the provider once; the provider itself enumerates all
            // PartitionInclusion singletons resolved from DI.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IStaticNodeProvider, IncludedPartitionStaticProvider>());
            return services;
        });
        return builder;
    }

    /// <summary>Marker singleton: present once a core/wrapper-services pass ran.</summary>
    private sealed class CoreAndWrapperServicesMarker { }

    /// <summary>
    /// Adds partitioned persistence using a custom IPartitionedStoreFactory.
    ///
    /// <para>Idempotent — repeat calls (Orleans defaults the partitioned in-memory
    /// stack from <c>UseOrleansMeshServer</c>, the host typically calls another
    /// <c>Add…Persistence</c> right after, both of which funnel here) bail on a
    /// sentinel marker. Otherwise the duplicate <c>IStorageAdapter</c> +
    /// <c>IMeshQueryProvider</c> factory registrations stack and the DI container cycles
    /// through the IEnumerable fan-in.</para>
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddPartitionedCoreAndWrapperServices(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(CoreAndWrapperServicesMarker)))
            return services;


        // PersistenceService bundles all IPartitionStorageProvider adapters.
        // Pure delegation by path — no cache, no init, no factory wrapper.
        services.AddSingleton<IStorageAdapter>(sp =>
            new PersistenceService(
                sp.GetServices<IPartitionStorageProvider>(),
                sp.GetService<ILogger<PersistenceService>>()));

        // Default adapter-backed query provider — pedestrian exact-path probes
        // every backend needs in the IMeshQueryProvider fan-in. Native query
        // backends (Postgres, Cosmos) register their OWN IMeshQueryProvider
        // alongside this one; both are needed because the native provider
        // typically short-circuits scoped queries (path:X) back to this
        // pedestrian one for the actual row fetch.
        //
        // 🚨 AddSingleton, not TryAddSingleton: `TryAddSingleton<IMeshQueryProvider>`
        // is FIRST-WINS by service-type, so a backend that registered its own
        // IMeshQueryProvider BEFORE calling AddPartitionedCoreAndWrapperServices
        // would silently skip this registration, leaving the fan-in without the
        // pedestrian exact-path probe — symptom: PathResolver returns null for
        // any path the backend doesn't handle in fan-out mode (Postgres
        // partition-scoped path queries; repro:
        // PartitionLifecycleTests.LazyCreate_FirstWrite_EnablesSubsequentReads).
        // The CoreAndWrapperServicesMarker idempotency guard above guarantees
        // we only register this once per service collection.
        AddStorageAdapterMeshQueryProvider(services);
        services.AddSingleton<IMeshQueryProvider>(sp =>
            sp.GetRequiredService<StorageAdapterMeshQueryProvider>());

        // IMeshQueryCore — one boss for unsecured fan-out across every registered
        // IMeshQueryProvider. Hub null is OK; the unsecured surface takes options
        // explicitly and doesn't read hub.JsonSerializerOptions.
        services.TryAddSingleton<IMeshQueryCore>(sp =>
            // 🚨 The budget ladder is passed EXPLICITLY here, and it has to be: this instance is
            // built with a null hub (the unsecured surface takes options per call), so the fan-in's
            // own lazy `hub.ServiceProvider` lookup cannot reach it. `sp` is the MESH's
            // provider: it sees MeshBuilder.WithMeshOperationTimeout and NOT a value registered on a
            // hub's own services (MeshWeaver#9201). The security fold reads through THIS
            // registration, so the ladder's innermost rung is configured there or nowhere.
            new MeshQuery(
                sp.GetServices<IMeshQueryProvider>(), hub: null!,
                sp.GetService<MeshOperationOptions>() ?? new MeshOperationOptions()));

        // Versioning is per-backend. Default no-op; PostgreSQL / FileSystem
        // can override with their own IVersionQuery registration.
        services.TryAddSingleton<IVersionQuery>(sp => new NoOpVersionQuery());

        DecorateStorageAdapterWithVersionWriting(services);

        // The mesh's query predicate for providers that synthesize rows (the app directory).
        services.TryAddSingleton<IMeshNodeQueryMatcher, QueryEvaluatorMatcher>();

        // Static-node query provider for built-in catalogs (Agent, Model, Role).
        services.AddSingleton<IMeshQueryProvider>(sp =>
        {
            var providers = sp.GetServices<IStaticNodeProvider>();
            var config = sp.GetService<MeshConfiguration>();
            return new StaticNodeQueryProvider(
                providers,
                StaticNodeQueryProvider.BuildDefaultMatches(providers, config),
                config,
                sp.GetService<ILoggerFactory>(),
                sp.GetService<ModuleContexts>(),
                // Declared nodes on a satellite path (a declared access grant) are row-filtered
                // with the same validators the storage providers use — resolved lazily, in the scope
                // SingletonNodeValidators owns (MeshWeaver#6584), see there.
                sp.GetRequiredService<SingletonNodeValidators>().Validators,
                sp.GetService<AccessService>())
            {
                // What an open secured query follows grants on (MeshWeaver#7365), read at subscribe time.
                AccessFollowServices = sp,
            };
        });

        // AddMeshNodes seed flows through StaticMeshNodeListProvider, registered
        // in MeshBuilder.Build — no extra registration needed here.

        services.AddMeshCatalog();

        services.AddScoped<IMeshService>(sp =>
            new MeshService(
                sp.GetServices<IMeshQueryProvider>(),
                sp.GetRequiredService<IMessageHub>()));

        services.TryAddScoped<IChatCompletionOrchestrator>(sp =>
            new ChatCompletionOrchestrator(
                sp.GetRequiredService<IMeshService>(),
                sp.GetRequiredService<IMessageHub>(),
                sp.GetService<ILogger<ChatCompletionOrchestrator>>()));

        services.AddSingleton<CoreAndWrapperServicesMarker>(new CoreAndWrapperServicesMarker());
        return services;
    }

    /// <summary>
    /// Registers the pedestrian <see cref="StorageAdapterMeshQueryProvider"/> — a ROOT singleton — with the
    /// node-validator set its Read filter consults taken from <see cref="SingletonNodeValidators"/>, never
    /// from the root container. Every <see cref="INodeValidator"/> is scoped; resolved at the root, a module's
    /// was built in the module container's own root scope for no caller (MeshWeaver#6584).
    /// </summary>
    private static void AddStorageAdapterMeshQueryProvider(IServiceCollection services)
    {
        services.TryAddSingleton<SingletonNodeValidators>();
        services.TryAddSingleton(sp => new StorageAdapterMeshQueryProvider(
            sp.GetRequiredService<IStorageAdapter>(),
            sp.GetService<AccessService>(),
            sp.GetService<MeshConfiguration>(),
            sp.GetRequiredService<SingletonNodeValidators>().Validators,
            sp.GetServices<IPartitionStorageProvider>(),
            sp.GetService<ILogger<StorageAdapterMeshQueryProvider>>(),
            sp.GetService<IoPoolRegistry>(),
            sp.GetService<StorageAdapterQueryProviderOptions>(),
            // What an open secured query follows grants on (MeshWeaver#7365), read at subscribe time.
            sp));
    }

    /// <summary>
    /// Helper method to register common services and wrapper services.
    /// Shares the <see cref="CoreAndWrapperServicesMarker"/> sentinel with the
    /// partitioned overload so mixed callers (e.g. <c>UseOrleansMeshServer</c>
    /// + <c>AddFileSystemPersistence</c>) bail safely on the second pass
    /// instead of stacking duplicate registrations.
    /// </summary>
    private static IServiceCollection AddCoreAndWrapperServices(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(CoreAndWrapperServicesMarker)))
            return services;

        AddStorageAdapterMeshQueryProvider(services);
        // 🚨 AddSingleton, not TryAddSingleton — see the same-shape comment in
        // AddPartitionedCoreAndWrapperServices. Backends that register their own
        // IMeshQueryProvider (Postgres, Cosmos) BEFORE this method runs would
        // otherwise crowd the pedestrian provider out and break exact-path probes.
        services.AddSingleton<IMeshQueryProvider>(sp => sp.GetRequiredService<StorageAdapterMeshQueryProvider>());
        // IMeshQueryCore — one boss for unsecured fan-out (see comment on the
        // partitioned registration). Constructs MeshQuery over every
        // IMeshQueryProvider; null hub is OK because the IMeshQueryCore
        // surface takes options explicitly.
        services.TryAddSingleton<IMeshQueryCore>(sp =>
            // 🚨 The budget ladder is passed EXPLICITLY here, and it has to be: this instance is
            // built with a null hub (the unsecured surface takes options per call), so the fan-in's
            // own lazy `hub.ServiceProvider` lookup cannot reach it. `sp` is the MESH's
            // provider: it sees MeshBuilder.WithMeshOperationTimeout and NOT a value registered on a
            // hub's own services (MeshWeaver#9201). The security fold reads through THIS
            // registration, so the ladder's innermost rung is configured there or nowhere.
            new MeshQuery(
                sp.GetServices<IMeshQueryProvider>(), hub: null!,
                sp.GetService<MeshOperationOptions>() ?? new MeshOperationOptions()));

        // The mesh's query predicate for providers that synthesize rows (the app directory).
        services.TryAddSingleton<IMeshNodeQueryMatcher, QueryEvaluatorMatcher>();

        services.AddSingleton<StaticNodeQueryProvider>(sp =>
        {
            var providers = sp.GetServices<IStaticNodeProvider>();
            var config = sp.GetService<MeshConfiguration>();
            return new StaticNodeQueryProvider(
                providers,
                StaticNodeQueryProvider.BuildDefaultMatches(providers, config),
                config,
                sp.GetService<ILoggerFactory>(),
                sp.GetService<ModuleContexts>(),
                // Declared nodes on a satellite path (a declared access grant) are row-filtered
                // with the same validators the storage providers use — resolved lazily, in the scope
                // SingletonNodeValidators owns (MeshWeaver#6584), see there.
                sp.GetRequiredService<SingletonNodeValidators>().Validators,
                sp.GetService<AccessService>())
            {
                // What an open secured query follows grants on (MeshWeaver#7365), read at subscribe time.
                AccessFollowServices = sp,
            };
        });
        services.AddSingleton<IMeshQueryProvider>(sp => sp.GetRequiredService<StaticNodeQueryProvider>());

        services.TryAddSingleton<IVersionQuery>(sp =>
        {
            // Resolve through the keyed "inner" registration set up by
            // DecorateStorageAdapterWithVersionWriting — otherwise the lookup
            // recurses into the decorator and stack-overflows.
            var inner = sp.GetKeyedService<IStorageAdapter>(InnerStorageAdapterKey)
                        ?? sp.GetService<IStorageAdapter>();
            if (inner is FileSystemStorageAdapter fsAdapter)
                return new FileSystemVersionStore(fsAdapter.BaseDirectory, sp.GetRequiredIoPoolRegistry());
            return new NoOpVersionQuery();
        });

        DecorateStorageAdapterWithVersionWriting(services);

        services.AddMeshCatalog();


        services.AddScoped<IMeshService>(sp =>
            new MeshService(
                sp.GetServices<IMeshQueryProvider>(),
                sp.GetRequiredService<IMessageHub>()));
        services.TryAddScoped<IChatCompletionOrchestrator>(sp =>
            new ChatCompletionOrchestrator(
                sp.GetRequiredService<IMeshService>(),
                sp.GetRequiredService<IMessageHub>(),
                sp.GetService<ILogger<ChatCompletionOrchestrator>>()));

        services.AddSingleton<CoreAndWrapperServicesMarker>(new CoreAndWrapperServicesMarker());
        return services;
    }

    /// <summary>
    /// Registers <see cref="IPathResolver"/> + the shared mesh-node stream cache.
    /// (Old name <c>AddMeshCatalog</c> retained for back-compat; the MeshCatalog
    /// class itself is gone — path resolution lives in PathResolutionService now.)
    /// </summary>
    public static IServiceCollection AddMeshCatalog(this IServiceCollection services)
    {
        // Register the concrete process-local feed once, then expose that SAME instance through
        // the public seam. Orleans also resolves the concrete feed for local delivery; registering
        // the interface implementation separately would construct two Subjects and relay storage
        // notifications into one while consumers listened to the other.
        services.TryAddSingleton<InProcessMeshChangeFeed>();
        services.TryAddSingleton<IMeshChangeFeed>(sp =>
            sp.GetRequiredService<InProcessMeshChangeFeed>());
        services.TryAddSingleton<IMeshInvalidationFeed>(sp =>
            sp.GetRequiredService<InProcessMeshChangeFeed>());
        // #7380 — the durable record of creates refused while the store was unreachable, re-issued
        // once by PendingWriteRecovery when the store answers again. The journal directory (a volume
        // that is not the database) is optional; without it an intent lives for the process.
        services.TryAddSingleton(sp => new PendingWriteLedger(
            sp.GetService<IConfiguration>()?[PendingWriteLedger.JournalDirectoryKey],
            sp.GetService<IoPoolRegistry>()?.Get(IoPoolNames.FileSystem) ?? IoPool.Unbounded,
            sp.GetService<ILogger<PendingWriteLedger>>()));
        // Mesh-wide content-type resolver: the ONE $type→CLR-Type map for dynamically-compiled
        // NodeTypes, reachable from every hub (incl. the domain-agnostic cache hub) and retained
        // for the process lifetime. Populated at MeshDataSource.WithContentType; consulted by the
        // degrade seams (MeshNodeStreamCache, EnsureTypedContent) to re-type content that froze as
        // a bare JsonElement after a re-import — see IMeshContentTypeRegistry.
        services.TryAddSingleton<IMeshContentTypeRegistry, MeshContentTypeRegistry>();
        // PathResolutionService owns the positive-only per-path promise cache
        // (Replay(1).AutoConnect(0); null resolutions never cached) and
        // subscribes to IMeshChangeFeed internally for invalidation.
        services.TryAddSingleton<PathResolutionService>();
        services.TryAddSingleton<IPathResolver>(sp => sp.GetRequiredService<PathResolutionService>());
        // Replay-AutoConnect cache for MeshNode streams. Routing reads it for
        // compile readiness; grain activations read it for the assembly path;
        // path-resolution lookups share the same handle so a single live
        // upstream subscription per path serves every consumer.
        services.TryAddSingleton<MeshNodeStreamCache>();
        services.TryAddSingleton<IMeshNodeStreamCache>(sp => sp.GetRequiredService<MeshNodeStreamCache>());
        services.TryAddSingleton<MeshWeaver.Layout.INodeBoundListWriter, MeshWeaver.Mesh.NodeBoundListWriter>();
        // The synchronous view of the account-lock register (Admin/_AccountLock), read through the
        // cache above by the query boundary and the portal's admission — Doc/Architecture/AccountLockout.
        services.TryAddSingleton<MeshWeaver.Mesh.Security.AccountLockCatalog>();
        // What the cache could not TYPE, kept so /health can name it (2026-09-08): a mesh-scoped
        // instance, registered beside the seam that records into it.
        services.TryAddSingleton<ContentDegradationRegistry>();
        // "This pod has begun TERMINATING" (first /drain probe) — read by the grains of the hubs that
        // RelocateOnDrain, so an always-on singleton leaves a draining pod at once (HostDrainSignal).
        services.TryAddSingleton<HostDrainSignal>();
        // 🚨 The two bake verdicts that existed ONLY in a boot log, published so /health can carry
        // them (#3703, #3704). Registered HERE, beside ContentDegradationRegistry, for one reason
        // that is not tidiness: this is the registration whose container topology is PROVEN to
        // reach the host-side health check — `content-types` is read off a live portal's /health
        // today. A registry written on the mesh side and read from a different provider would be
        // an empty instrument wearing a green tick.
        services.TryAddSingleton<NodeTypeBakeReportRegistry>();
        services.TryAddSingleton<SourceDiscoveryRegistry>();
        // 🚨 The "since boot" boundary the live record census and the bind path's mid-roll yield
        // both split on — read from the OS HERE, on the startup thread, never on a hub turn
        // (ProcessBootClock). One instance per mesh, so the two readers cannot disagree.
        services.TryAddSingleton(ProcessBootClock.ReadFromProcess());
        // 🚨 …and the third, for the same reason and in the same place (#4063): what this identity
        // has SEALED, and which module-bearing repositories the publication seal is currently
        // freezing. The boot publication sweep and every green-build delivery record into it; the
        // host's SealedSyncHealthCheck prints it, census-tagged, whatever the status.
        services.TryAddSingleton<SealedSyncCensus>();
        // Late owner-response watch for cross-hub writes: UpdateRemote arms an entry per
        // posted patch; the cache hub's PatchDataResponse handler dispatches responses whose
        // 2s caller window already closed (see LatePatchResponseRegistry). Mesh-scoped
        // instance singleton — dies with the mesh.
        services.TryAddSingleton<LatePatchResponseRegistry>();
        // 🚨 The SAME instance under the seam MeshWeaver.Data can see. The owner side that mints
        // the OwnerDisposing NACK cannot reference MeshWeaver.Mesh.Contract (Data → Mesh.Contract
        // → Layout → Data is a cycle), so it resolves ILatePatchVerdictSink from Data.Contract and
        // hands the verdict straight to the waiting caller (#2778). Registered as a FACTORY over
        // the concrete singleton, never as a second AddSingleton — two instances would mean the
        // owner dispatching into a registry nobody armed, which reads exactly like "nobody was
        // waiting" and would restore the bug in a form no test could see.
        services.TryAddSingleton<ILatePatchVerdictSink>(sp =>
            sp.GetRequiredService<LatePatchResponseRegistry>());
        // 🚨 …and the SAME instance again under the seam the ROUTING layer can see. When a reply
        // cannot be forwarded at all — a whole-mesh teardown where the parent is already past
        // DisposeHostedHubs — HierarchicalRouting offers it here instead of dropping it with
        // nobody told (the shape NackReachesTheWaiterDuringTeardownTest keeps catching:
        // "cannot route PatchDataResponse to cache/…" while the caller sits armed). A FACTORY over
        // the same concrete singleton, for the same reason as the line above: a second instance
        // would take the reply into a registry nobody armed.
        services.TryAddSingleton<MeshWeaver.Messaging.IUndeliverableReplySink>(sp =>
            sp.GetRequiredService<LatePatchResponseRegistry>());
        // Post-commit durable-flush hook for the PatchDataRequest handler: chains the
        // owner's ack off the storage write so a cross-hub stream.Update completion
        // guarantees read-after-write (see IPostCommitFlush / StoragePostCommitFlush).
        services.TryAddSingleton<MeshWeaver.Data.IPostCommitFlush>(sp =>
            new StoragePostCommitFlush(sp.GetRequiredService<IMessageHub>()));
        // 🚨 #3478 — the mesh-ADMISSION gate every mesh-visible publication of this process's
        // build identity goes through (NodeType compile stamps on both write-back paths; the
        // module-set adoption record). Registered here, with the rest of the process-local mesh
        // services, so it is ALWAYS resolvable and the call sites never have to ask whether a
        // deployment happens to have one. It is Unarmed — a straight pass-through — until an
        // IMeshAdmissionAuthority is registered alongside it (AddNodeTypeBakeGate), so this
        // registration on its own changes nothing anywhere.
        services.TryAddSingleton(sp => new MeshPublicationGate(
            sp.GetServices<IMeshAdmissionAuthority>(),
            sp.GetService<ILogger<MeshPublicationGate>>()));
        // 🚨 …and the process-LOCAL half of the same change. A withheld compile stamp still happened
        // as a COMPILE, and the bake gate's regression retraction (#1214) is asking about exactly
        // that local fact — it had been reading the shared record as a proxy for it. Without this
        // signal, gating publication would turn #1214's self-healing stall into a permanent one.
        services.TryAddSingleton<LocalNodeTypeBuilds>();
        return services;
    }
}
