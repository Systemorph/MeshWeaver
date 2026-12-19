using System.Collections.Concurrent;
using System.Reactive.Linq;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Reactive;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.ContentCollections;

/// <summary>
/// Default <see cref="IContentService"/> implementation. Aggregates collection configs from all
/// registered providers, lazily instantiates and caches <see cref="ContentCollection"/> instances,
/// resolves mapped collections, and falls back to the parent hub's content service when a
/// collection is not found locally.
/// </summary>
public class ContentService : IContentService
{
    private readonly IMessageHub hub;
    private readonly AccessService accessService;
    private readonly ConcurrentDictionary<string, ContentCollectionConfig> collectionConfigs;
    // Promise cache: each entry is a ReplaySubject-backed one-shot (ContentCollection.Initialize
    // via Pool.Run) — the first subscriber triggers creation, every later one replays it.
    // Values are observables, never resolved single values, so late subscribers and concurrent
    // first-callers share exactly one initialization.
    private readonly ConcurrentDictionary<string, IObservable<ContentCollection?>> collections = new();

    // Stores opened for raw file I/O only (OpenStore) — never scanned, never watched. Kept apart
    // from `collections` so an initialized collection is never displaced by a bare store.
    private readonly PromiseCache<string, ContentCollection> stores = new();

    // Cache for resolved mapped configs
    private readonly ConcurrentDictionary<string, ContentCollectionConfig> resolvedMappedConfigs = new();

    // Lazy parent lookup to avoid circular dependency during construction
    private IContentService? parentContentService;
    private bool parentResolved;
    private readonly Lock parentLock = new();
    private readonly ILogger<ContentService> logger;
    /// <summary>
    /// Initializes the content service, collecting collection configurations from every
    /// registered <see cref="IContentCollectionConfigProvider"/> (later registrations win).
    /// </summary>
    /// <param name="hub">The owning message hub.</param>
    /// <param name="accessService">The access service used for permission checks.</param>
    public ContentService(IMessageHub hub, AccessService accessService)
    {
        this.hub = hub;
        this.accessService = accessService;

        // Add collections from providers (later registrations override earlier ones)
        var providers = hub.ServiceProvider.GetServices<IContentCollectionConfigProvider>();
        collectionConfigs = new(providers
            .SelectMany(p => p.GetCollections())
            .GroupBy(c => c.Name)
            .ToDictionary(g => g.Key, g => g.Last()));
        logger = hub.ServiceProvider.GetRequiredService<ILogger<ContentService>>();
    }

    private IContentService? GetParentContentService()
    {
        if (parentResolved)
            return parentContentService;

        lock (parentLock)
        {
            if (parentResolved)
                return parentContentService;

            // Get parent content service if available - walk up the parent chain
            try
            {
                var currentParent = hub.Configuration.ParentHub;
                var visited = new HashSet<IMessageHub>();
                while (currentParent != null && currentParent != hub)
                {
                    // Prevent infinite loops
                    if (!visited.Add(currentParent))
                        break;

                    var parentCs = currentParent.ServiceProvider.GetService<IContentService>();
                    if (parentCs != null)
                    {
                        parentContentService = parentCs;
                        break;
                    }
                    // Try next parent in chain
                    currentParent = currentParent.Configuration.ParentHub;
                }
            }
            catch (Exception ex)
            {
                // Parent may not have content service, that's ok
                System.Diagnostics.Debug.WriteLine($"Error getting parent ContentService for {hub.Address}: {ex.Message}");
            }

            parentResolved = true;
            return parentContentService;
        }
    }

    /// <summary>
    /// Resolves a mapped config by looking up the source collection and applying the subdirectory.
    /// This is called lazily when the collection is accessed, avoiding circular dependencies.
    /// </summary>
    private ContentCollectionConfig? ResolveMappedConfig(ContentCollectionConfig mappedConfig)
    {
        if (mappedConfig.SourceType != MappedContentCollectionConfigProvider.MappedSourceType)
            return mappedConfig;

        // Check cache first
        if (resolvedMappedConfigs.TryGetValue(mappedConfig.Name, out var cached))
            return cached;

        var settings = mappedConfig.Settings;
        if (settings == null ||
            !settings.TryGetValue(MappedContentCollectionConfigProvider.SourceCollectionKey, out var sourceCollectionName) ||
            !settings.TryGetValue(MappedContentCollectionConfigProvider.SubdirectoryKey, out var subdirectory))
        {
            return null;
        }

        // Look up the source collection from parent content service
        var parent = GetParentContentService() ?? this;
        ContentCollectionConfig? sourceConfig = null;

        sourceConfig = parent.GetCollectionConfig(sourceCollectionName);

        if (sourceConfig == null)
        {
            logger.LogDebug(
                "No source collection '{Source}' found for mapped collection '{Mapped}'", sourceCollectionName, mappedConfig.Name);
            return null;
        }

        // Resolve base path to absolute path if it's relative
        var basePath = sourceConfig.BasePath ?? "";
        if (!string.IsNullOrEmpty(basePath) && !Path.IsPathRooted(basePath))
        {
            basePath = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), basePath));
        }

        // Create derived config with combined path
        var fullPath = string.IsNullOrEmpty(subdirectory)
            ? basePath
            : Path.Combine(basePath, subdirectory);

        // Ensure the directory exists for FileSystem source type
        if (sourceConfig.SourceType == "FileSystem" && !string.IsNullOrEmpty(fullPath))
        {
            try
            {
                Directory.CreateDirectory(fullPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to create content directory '{Path}'", fullPath);
            }
        }

        var resolvedConfig = sourceConfig with
        {
            Name = mappedConfig.Name,
            BasePath = fullPath,
            Address = mappedConfig.Address,
            IsEditable = mappedConfig.IsEditable,
            // 🚨 Child-visibility comes from the MAPPING, never the source. The portal registers its
            // `storage` backing store hidden (ExposeInChildren=false) on purpose; inheriting that flag
            // here made GetAllCollectionConfigs — which filters on it — drop EVERY mapped per-node
            // collection, so the Files tab of Posts/AzureBellCurveMeme rendered only its Back button
            // while a by-name upload still worked (triage fb-5639c3b3). The mapping declares itself
            // child-visible (MapContentCollection: "writable per-node view").
            ExposeInChildren = mappedConfig.ExposeInChildren,
            // 🚨 HTTP publication comes from the MAPPING, never the source. Inheriting the backing
            // store's flag here would publish every per-node view over it (issue #587).
            IsStatic = mappedConfig.IsStatic,
            Settings = sourceConfig.Settings is { } src
                ? new Dictionary<string, string>(src) { ["BasePath"] = fullPath }
                : new Dictionary<string, string> { ["BasePath"] = fullPath }
        };

        // Cache the resolved config
        resolvedMappedConfigs[mappedConfig.Name] = resolvedConfig;

        return resolvedConfig;
    }

    /// <summary>
    /// Composes provider creation + collection initialization as a cold observable — no async
    /// bridging. <see cref="ContentCollection.Initialize"/> is itself the ReplaySubject-backed,
    /// pool-run promise cache, so the parse runs only when this pipeline is first subscribed.
    /// </summary>
    private IObservable<ContentCollection?> CreateCollection(ContentCollectionConfig config)
    {
        var factory = hub.ServiceProvider.GetKeyedService<IStreamProviderFactory>(config.SourceType);
        if (factory is null)
            return Observable.Throw<ContentCollection?>(
                new ArgumentException($"Unknown source type {config.SourceType}"));

        return factory.Create(config)
            .Take(1)
            .Select(provider =>
            {
                var collection = new ContentCollection(config, provider, hub);
                // 🚨 The collection DIES WITH THE HUB it resolves services from. Without this,
                // nothing ever disposed it: this service is not IDisposable, its per-name cache
                // outlives every consumer, and the file-system watcher AttachMonitor hangs on the
                // provider kept firing after the hub's scope was gone — IngestContentFile then
                // resolved IoPoolRegistry from a disposed LifetimeScope on the watcher's native
                // callback thread (the teardown-straggler class the defensive catches in
                // ContentCollection describe). RegisterForDisposal is late-safe: a collection
                // created while the hub is already disposing is disposed immediately.
                hub.RegisterForDisposal(collection);
                return collection;
            })
            .SelectMany(collection => collection.Initialize().Select(_ => (ContentCollection?)collection));
    }

    /// <inheritdoc />
    public IObservable<ContentCollection?> GetCollection(string collection)
    {
        // Try local collections first (matches GetCollectionConfig's local-first pattern)
        if (collections.TryGetValue(collection, out var localCollection))
            return localCollection;

        var config = collectionConfigs.GetValueOrDefault(collection);
        if (config is not null)
        {
            // Resolve mapped config lazily before initializing
            if (config.SourceType == MappedContentCollectionConfigProvider.MappedSourceType)
            {
                config = ResolveMappedConfig(config);
                if (config == null)
                    return Observable.Return<ContentCollection?>(null);
            }
            return InitializeCollection(config);
        }

        // Delegate to parent if not found locally
        var parent = GetParentContentService();
        if (parent is not null)
            return parent.GetCollection(collection);

        return Observable.Return<ContentCollection?>(null);
    }

    private IObservable<ContentCollection?> InitializeCollection(ContentCollectionConfig config)
    {
        collectionConfigs[config.Name] = config;
        // Per-name single-flight via GetOrAdd; the entry replays creation to every subscriber.
        // A failed creation logs, evicts its cache entry (so the next access retries with a
        // fresh pipeline) and resolves null — callers see "collection not found", not a fault
        // replayed forever.
        return collections.GetOrAdd(config.Name, name =>
            CreateCollection(config)
                .Catch((Exception ex) =>
                {
                    collections.TryRemove(name, out _);

                    // 🚨 A hub-disposal fault is NOT "no such collection". The hub is being
                    // recycled, so it cannot host the collection's SynchronizationStream right
                    // now — but the collection is configured and the node is coming straight back.
                    // Collapsing that into null made every caller report the terminal "Target
                    // content collection 'content' not found", which is a lie the caller cannot
                    // recover from: the plugin installer read it as a real failure and declared a
                    // package's committed binaries lost rather than asking again a moment later
                    // (StaleStampRootBindingTest, the test that turned main red — the trail was
                    // "Creating content collection 'content' failed: HubDisposingException"
                    // logged as a warning, then a not-found the caller acted on). Rethrow so the
                    // TRANSIENT verdict survives to the messaging layer, which classifies it as
                    // ErrorType.ShuttingDown; the cache entry is already evicted, so the next
                    // access builds a fresh pipeline against the reactivated hub.
                    if (HubDisposingException.IsHubDisposal(ex))
                    {
                        logger.LogDebug(ex,
                            "Content collection '{Collection}' could not be created because its hub is "
                            + "recycling — surfacing as transient, not as a missing collection", name);
                        return Observable.Throw<ContentCollection?>(ex);
                    }

                    logger.LogWarning(ex, "Creating content collection '{Collection}' failed", name);
                    return Observable.Return<ContentCollection?>(null);
                })
                .Replay(1)
                // 🚨 OWNED by the hub, not a bare AutoConnect(1): the promise resolves a provider
                // factory and a ContentCollection off this hub's scope, and its first subscriber
                // may be a layout render that lands on the pool after the hub has torn down. The
                // hub's ShutDown releases the connection (an in-flight creation is unsubscribed, a
                // still-queued one is cancelled), and a GetCollection after that terminates with
                // ObjectDisposedException instead of resolving from a closed scope or replaying a
                // collection the hub has already disposed.
                .AutoConnectOwnedBy(hub, nameof(ContentService)));
    }

    /// <summary>
    /// Whether the hosting hub's content service also declares <paramref name="collection"/> — the
    /// store <see cref="GetCollectionConfig"/> falls back to, and whose registrations a child hub's
    /// container inherits.
    /// </summary>
    internal bool HostDeclares(string collection)
        => GetParentContentService()?.GetCollectionConfig(collection) is not null;

    /// <inheritdoc />
    public ContentCollectionConfig? GetCollectionConfig(string collection)
    {
        // Try local configs first
        if (collectionConfigs.TryGetValue(collection, out var config))
        {
            // Resolve mapped config lazily
            if (config.SourceType == MappedContentCollectionConfigProvider.MappedSourceType)
            {
                return ResolveMappedConfig(config);
            }
            return config;
        }

        // Delegate to parent if not found locally
        var parent = GetParentContentService();
        if (parent is not null)
            return parent.GetCollectionConfig(collection);

        return null;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<ContentCollectionConfig> GetAllCollectionConfigs()
    {
        // Get local configs, resolving any mapped configs
        // Filter out configs with ExposeInChildren=false (hidden backing stores)
        var configs = collectionConfigs.Values
            .Select(config => config.SourceType == MappedContentCollectionConfigProvider.MappedSourceType
                ? ResolveMappedConfig(config)
                : config)
            .Where(c => c != null && c.ExposeInChildren)
            .Cast<ContentCollectionConfig>()
            .ToList();

        // Add parent configs that aren't overridden locally
        var parent = GetParentContentService();
        if (parent is not null)
        {
            var parentConfigs = parent.GetAllCollectionConfigs();
            foreach (var parentConfig in parentConfigs)
            {
                if (!collectionConfigs.ContainsKey(parentConfig.Name) && parentConfig.ExposeInChildren)
                {
                    configs.Add(parentConfig);
                }
            }
        }

        return configs;
    }

    /// <inheritdoc />
    public void AddConfiguration(ContentCollectionConfig contentCollectionConfig)
    {
        var name = contentCollectionConfig.Name;
        var existing = collectionConfigs.GetValueOrDefault(name);
        this.collectionConfigs[name] = contentCollectionConfig;
        // Invalidate cached collection when BasePath changes (e.g., switching between
        // Articles and Reports). Skip when new config has no BasePath (e.g., ContentPage
        // adds HubStreamProvider configs that shouldn't evict a working FileSystem collection).
        if (existing != null
            && !string.IsNullOrEmpty(contentCollectionConfig.BasePath)
            && existing.BasePath != contentCollectionConfig.BasePath)
        {
            this.collections.TryRemove(name, out _);
            stores.Invalidate(name);
        }
    }

    /// <summary>
    /// 🚨 <b>MeshWeaver#8158 — the collection's STORE, for raw file I/O, without loading the
    /// collection.</b> <see cref="GetCollection"/> INITIALIZES what it opens: it reads and parses
    /// every markdown file under the collection root and attaches a change watcher, because the
    /// hub that owns a collection serves it. A hub that only moves bytes through someone else's
    /// collection — the out-of-band transfer staging one blob in the destination's
    /// <c>_staging</c> folder — needs none of that, and paid for all of it: on a client partition's
    /// content share the scan is a network round-trip per file, unbounded by any deadline, and the
    /// upload's write was not even posted until it finished. A watcher attached there would also
    /// re-ingest every later change of that collection on a hub that does not own it.
    ///
    /// <para>Opens a bare store once per <paramref name="config"/> name and keeps it until the
    /// config's base path changes (<see cref="AddConfiguration"/>). It never reuses a collection
    /// <see cref="GetCollection"/> opened under the same name, because that one may still be
    /// scanning. A failed open is evicted, so the next caller tries again, and it reaches the caller
    /// as an error.</para>
    /// </summary>
    /// <param name="config">The resolved (never mapped) config of the collection to open.</param>
    /// <returns>A collection whose file operations work; its markdown stream is never loaded.</returns>
    internal IObservable<ContentCollection> OpenStore(ContentCollectionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        // 🚨 Never the entry in `collections`, even when one exists: it may still be SCANNING, and
        // waiting it out is the stall this method exists to remove. A second, bare instance over
        // the same store costs one provider and no I/O.
        return stores.GetOrAdd(config.Name, _ => CreateStore(config)
            .Replay(1)
            .AutoConnectOwnedBy(hub, nameof(ContentService)));
    }

    /// <summary>Provider + collection, with no <see cref="ContentCollection.Initialize"/>.</summary>
    private IObservable<ContentCollection> CreateStore(ContentCollectionConfig config)
    {
        var factory = hub.ServiceProvider.GetKeyedService<IStreamProviderFactory>(config.SourceType);
        if (factory is null)
            return Observable.Throw<ContentCollection>(
                new ArgumentException($"Unknown source type {config.SourceType}"));
        return factory.Create(config)
            .Take(1)
            .Select(provider =>
            {
                var collection = new ContentCollection(config, provider, hub);
                // Dies with the hub, as every collection this service opens does (see CreateCollection).
                hub.RegisterForDisposal(collection);
                return collection;
            });
    }

    /// <inheritdoc />
    public IObservable<Stream?> GetContent(string collection, string path)
        => GetCollection(collection)
            .SelectMany(coll => coll is null
                ? Observable.Throw<Stream?>(new ArgumentException($"Collection '{collection}' not found"))
                : coll.GetContent(path));

    /// <inheritdoc />
    public IObservable<ContentCollection> GetCollections()
        => collections.Values.ToArray()
            .MergeInline()
            .Where(c => c is not null)
            .Select(c => c!);

}
