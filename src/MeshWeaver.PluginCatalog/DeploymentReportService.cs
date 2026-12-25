using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Every instance reports what it runs — the platform build it serves, the framework identity its
/// bundles are keyed on, the update policy it follows and every module it carries with that
/// module's pinned coordinate — to the control instance's fleet inbox, once the default install has
/// settled and then on a fixed cadence (<c>Hosting:ReportInterval</c>, one hour by default).
/// </summary>
/// <remarks>
/// <para>
/// An instance is the only party that can answer this about itself: the control instance cannot
/// read another installation's nodes, and giving it a way to would be a far larger permission
/// decision than a fleet inventory deserves. Before this service the answer was a Code node an
/// operator ran by hand (<c>Hosting/Script/report-modules</c> on the control instance) — which,
/// measured 2026-08-19, had never run on any instance. A report nobody sends is an inventory
/// nobody has; this service is the same report on a clock.
/// </para>
/// <para>
/// The module list is <see cref="InstanceComboReader"/>'s combo, the ONE reader of "what does this
/// instance carry" — the candidate-release gate verifies an image against the same read, so the
/// fleet page and the deploy gate can never disagree about an instance's modules. The wire shape is
/// the control instance's inbox contract (<c>Hosting/Modules</c> in MeshWeaver.Plugins): a JSON body
/// keyed on <c>event: module-inventory</c>, signed GitHub-style with HMAC-SHA256 over the RAW body
/// in <c>X-Hub-Signature-256</c>. Fields the inbox does not read yet (<c>commitSha</c>,
/// <c>frameworkIdentity</c>, <c>updatePolicy</c>, <c>reporter</c>) ride along; an older control
/// instance ignores them, a newer one shows them.
/// </para>
/// <para>
/// Inert without <c>Hosting:Deployment</c>: a report filed under the wrong deployment id overwrites
/// ANOTHER instance's inventory and the fleet page renders that as fact, so the service refuses to
/// guess. Without <c>Hosting:ReportTo</c> it IS the control instance and writes the record locally
/// under <c>{Hosting:OperationalSpace}/Modules/{deployment}</c>, exactly where a reported one lands.
/// Full reference: <c>Doc/Architecture/DeploymentInventory</c>.
/// </para>
/// </remarks>
public sealed class DeploymentReportService : IHostedService, IDisposable
{
    private readonly IMessageHub hub;
    private readonly ILogger<DeploymentReportService> logger;

    /// <summary>
    /// ONE channel for every report — the boot report, the hourly tick and an on-demand
    /// <see cref="Report"/> all enqueue here and run one at a time, in request order. Two reports in
    /// flight at once are a defect, not a race to tolerate: the older read can land LAST and the
    /// record then says what the instance carried a moment ago, not now (measured on this test's
    /// first CI run — the boot report read one seeded module, an explicit report read two, and the
    /// boot report's write arrived second).
    /// </summary>
    private readonly ISubject<Guid> requests = Subject.Synchronize(new Subject<Guid>());
    private readonly Subject<(Guid Id, Notification<DeploymentReportOutcome> Result)> results = new();

    public DeploymentReportService(IMessageHub hub, ILogger<DeploymentReportService> logger)
    {
        this.hub = hub;
        this.logger = logger;
        httpPool = hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Http) ?? IoPool.Unbounded;
        http = hub.ServiceProvider.GetService<IHttpClientFactory>()?.CreateClient(HttpClientName) ?? SharedHttp;
        subscriptions.Add(requests
            .ObserveOn(TaskPoolScheduler.Default)
            .Select(id => Observable.Defer(RunOnce).Materialize().Select(result => (id, result)))
            .Concat()
            .Subscribe(results.OnNext, results.OnError));
    }

    public const string DeploymentKey = "Hosting:Deployment";
    public const string ReportToKey = "Hosting:ReportTo";
    public const string SecretKey = "Hosting:ModuleReportSecret";
    public const string OperationalSpaceKey = "Hosting:OperationalSpace";
    public const string IntervalKey = "Hosting:ReportInterval";
    public const string DefaultOperationalSpace = "Ops";
    public const string EventName = "module-inventory";
    public const string InboxRoute = "/api/hooks/Hosting/Modules";
    /// <summary>
    /// The route on a plugin REGISTRY a consumer delivers its report to (#6989) — the store whose
    /// prebuilt bundles it is served from, beside the report sink at <see cref="InboxRoute"/>.
    /// </summary>
    public const string StoreInboxRoute = "/api/instances/inventory";
    /// <summary>Where, under the operational space, a store files the reports its consumers delivered.</summary>
    public const string StoreReportsSegment = "ConsumerReports";
    public const string SignatureHeader = "X-Hub-Signature-256";
    public const string InventoryNodeType = "Hosting/ModuleInventory";
    /// <summary>
    /// The discriminator a LOCAL write stamps. Content written without a <c>$type</c> is stored
    /// perfectly and then materialises as NOTHING — the node keeps the whole document while every
    /// reader of the control instance's record type sees an empty record.
    ///
    /// <para>🚨 <b>It must name a REGISTERED CLR type, and for its first months it did not</b>
    /// (#3625). This was the literal <c>"ModuleInventoryContent"</c>, a name no type in the fleet
    /// carries — so the reading hub could not resolve it, the polymorphic converter degraded the
    /// value back to a raw <see cref="System.Text.Json.JsonElement"/>, and the node materialised as
    /// nothing anyway: exactly the outcome the paragraph above says this constant exists to
    /// prevent. Stamping a discriminator is only half the cure; the other half is that something
    /// can resolve it, which is why <see cref="DeploymentReport"/> is now registered in
    /// <c>AddPluginCatalogTypes</c> and this constant is derived from it with <c>nameof</c> rather
    /// than typed out. The old value was invisible to every instrument the platform had until the
    /// untyped-content shard gate was repaired and caught it on its first working run.</para>
    /// </summary>
    public const string InventoryContentType = nameof(DeploymentReport);
    /// <summary>
    /// The self-update policy node this reporter reads the policy off. The declaring type lives in
    /// Memex.Portal.Shared, which this assembly cannot reference; a parity test there keeps the two
    /// constants equal.
    /// </summary>
    public const string UpdatePolicyNodeType = "UpdatePolicy";
    public const string UpdatePolicyPartition = "Admin";
    public const string HttpClientName = "deployment-report";
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DeliveryBudget = TimeSpan.FromSeconds(60);
    private static readonly HttpClient SharedHttp = new() { Timeout = DeliveryBudget };

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly CompositeDisposable subscriptions = new();
    private readonly IIoPool httpPool;
    private readonly HttpClient http;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        subscriptions.Dispose();
        results.OnCompleted();
    }

    private void Start()
    {
        var settings = ReadSettings();
        if (settings.Deployment.Length == 0)
        {
            logger.LogInformation(
                "[DeploymentReport] inert: {Key} is not set, so this instance reports nothing. Set it to "
                + "the id of this instance's Hosting/Deployment record on the control instance to join "
                + "the fleet inventory.", DeploymentKey);
            return;
        }

        // The first report waits for the default install to settle — reporting mid-install would file
        // "this instance carries nothing" for an instance that is about to carry the baseline, and
        // the fleet page would render it as fact until the next tick.
        var autoRegistration = hub.ServiceProvider.GetService<InstanceAutoRegistrationService>();
        var defaultsDone = autoRegistration?.Completed.Take(1).Select(_ => Unit.Default)
            ?? Observable.Return(Unit.Default);

        subscriptions.Add(defaultsDone
            .SelectMany(_ => Observable.Timer(TimeSpan.Zero, settings.Interval, TaskPoolScheduler.Default))
            // Through the one channel like every report. A failed tick is a WARNING with the fault —
            // never a silent skip and never the end of the schedule: the next tick reports again.
            .Select(_ => Report().Catch((Exception exception) =>
            {
                logger.LogWarning(exception,
                    "[DeploymentReport] the report for {Deployment} failed; the next one runs in "
                    + "{Interval}.", settings.Deployment, settings.Interval);
                return Observable.Empty<DeploymentReportOutcome>();
            }))
            .Concat()
            .SubscribeOn(TaskPoolScheduler.Default)
            .Subscribe(
                outcome => logger.LogInformation(
                    "[DeploymentReport] {Deployment}: {Delivery} — {Detail}",
                    settings.Deployment, outcome.Delivery, outcome.Detail),
                exception => logger.LogError(exception,
                    "[DeploymentReport] the schedule for {Deployment} ended; nothing reports until the "
                    + "next boot.", settings.Deployment)));
    }

    /// <summary>
    /// Compose and deliver ONE report now. Cold: subscribing enqueues the request on the service's
    /// single channel, so it runs after every report requested before it and never beside one.
    /// Emits the outcome — where the report went and the report itself — or errors with the fault.
    /// </summary>
    public IObservable<DeploymentReportOutcome> Report() =>
        Observable.Create<DeploymentReportOutcome>(observer =>
        {
            var id = Guid.NewGuid();
            var subscription = results
                .Where(r => r.Id == id)
                .Select(r => r.Result)
                .Dematerialize()
                .Take(1)
                .Subscribe(observer);
            requests.OnNext(id);
            return subscription;
        });

    private IObservable<DeploymentReportOutcome> RunOnce()
    {
        var settings = ReadSettings();
        if (settings.Deployment.Length == 0)
            return Observable.Return(DeploymentReportOutcome.Skipped(
                $"no deployment id — set {DeploymentKey} to this instance's Hosting/Deployment record id; "
                + "nothing was reported."));

        var comboReader = hub.ServiceProvider.GetRequiredService<InstanceComboReader>();
        return comboReader.Read()
            .Take(1)
            .Zip(ReadUpdatePolicy(), (combo, policy) => (combo, policy))
            .Zip(ReadActivation(), (pair, activation) => WithRunning(
                Compose(settings, pair.combo, pair.policy), pair.combo, activation, LoadedGenerations()))
            .Zip(ReadAdoptedFrameworks(), (report, adopted) => report with
            {
                AdoptedFrameworkIdentities = adopted.Identities,
                AdoptedFrameworkInventoryComplete = adopted.Complete,
                Warnings = adopted.Complete ? report.Warnings
                    : report.Warnings.Add("adopted artifact inventory is incomplete; retention must not delete"),
            })
            .Zip(ReadServed(), (report, served) => (report, served))
            .Zip(ReadLatestArmed(hub, ReadBudget, logger), (pair, armed) => WithTarget(pair.report, pair.served, armed))
            // The stores first, and never instead of the sink: a store that cannot be reached is
            // logged at Warning per store and its retention then names this instance as silent
            // (fail closed there), while the sink's outcome stays this report's outcome.
            .SelectMany(report => DeliverToStores(report).SelectMany(_ => Deliver(settings, report)));
    }

    /// <summary>
    /// 🚨 #6989 — A STORE MUST HEAR FROM ITS CONSUMERS. A registry serves this instance bundles keyed
    /// on the framework identity this instance runs and adopts, out of the registry's OWN prebuilt
    /// store, and that store's retention may not delete an identity a consumer still uses. The
    /// report sink (<see cref="ReportToKey"/>, the control instance) is a different host, so before
    /// this the registry never saw a single report and its retention refused on every pass, for
    /// ever. Every registry this instance mounts (<see cref="PluginCatalogOptions.EffectiveRegistries"/>)
    /// therefore receives the same report at <see cref="StoreInboxRoute"/>, presented with the same
    /// credential this instance pulls with — so the registry files it under the instance id it
    /// AUTHENTICATED, never under one the body claims.
    ///
    /// <para>Never faults: one registry's refusal is logged at Warning with the store and the status
    /// and does not keep the report from the sink or from the other stores. Its consequence is not
    /// hidden — that store's retention names this instance as having no fresh report and collects
    /// nothing.</para>
    /// </summary>
    private IObservable<Unit> DeliverToStores(DeploymentReport report)
    {
        var options = hub.ServiceProvider.GetService<PluginCatalogOptions>();
        var resolver = hub.ServiceProvider.GetService<RegistryTokenResolver>();
        if (options is null || resolver is null)
            return Observable.Return(Unit.Default);
        var stores = RegistryTokenResolver.WithLegacyTokens(options, options.EffectiveRegistries)
            .Where(registry => Uri.TryCreate(registry.Url?.Trim(), UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            .ToImmutableList();
        if (stores.IsEmpty)
            return Observable.Return(Unit.Default);
        // A sender never names its registry identity: the store stamps the one it authenticated.
        var body = JsonSerializer.Serialize(report with { RegisteredInstance = null }, Json);
        return stores
            .Select(store => DeliverToStore(store, resolver, body, report.Deployment))
            .MergeInline()
            .ToList()
            .Select(_ => Unit.Default);
    }

    private IObservable<Unit> DeliverToStore(
        PluginRegistryReference store, RegistryTokenResolver resolver, string body, string deployment)
    {
        var url = store.Url.Trim().TrimEnd('/') + StoreInboxRoute;
        return resolver.ResolveToken(store)
            .Take(1)
            .SelectMany(token =>
            {
                if (token.Length == 0)
                {
                    logger.LogWarning(
                        "[DeploymentReport] {Deployment} holds no credential for the registry {Url}, so its "
                        + "report was NOT delivered there; that store's retention will count this instance as "
                        + "silent and collect nothing.", deployment, store.Url);
                    return Observable.Return(Unit.Default);
                }
                return httpPool.Invoke(async ct =>
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Post, url)
                        {
                            Content = new StringContent(body, Encoding.UTF8, "application/json"),
                        };
                        request.Headers.TryAddWithoutValidation("Authorization", $"{InstanceKeys.Scheme} {token}");
                        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                        {
                            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                            throw new DeploymentReportRejectedException(
                                $"the report for {deployment} was REJECTED by the store {url}: "
                                + $"{(int)response.StatusCode} {response.ReasonPhrase} {text}".TrimEnd());
                        }
                        return Unit.Default;
                    })
                    .Do(_ => logger.LogInformation(
                        "[DeploymentReport] {Deployment}: delivered to the store {Url}", deployment, url));
            })
            .Catch((Exception exception) =>
            {
                logger.LogWarning(exception,
                    "[DeploymentReport] the report for {Deployment} did not reach the store {Url}; that store's "
                    + "retention will count this instance as silent and collect nothing until a report arrives.",
                    deployment, url);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>
    /// The registry half of <see cref="DeliverToStores"/>: files a consumer's report on THIS store as a
    /// <see cref="InventoryNodeType"/> node at <c>{Hosting:OperationalSpace}/ConsumerReports/{instance}</c>,
    /// with <see cref="DeploymentReport.RegisteredInstance"/> set to the instance id the caller
    /// AUTHENTICATED as — whatever the body said. Executed as System: the authorization is the
    /// caller's registry credential, checked before this is called.
    /// </summary>
    /// <param name="hub">The registry's mesh hub.</param>
    /// <param name="registeredInstance">The authenticated caller's registry instance id.</param>
    /// <param name="report">The report as received.</param>
    /// <returns>The path the report was filed at. Cold.</returns>
    public static IObservable<string> FileStoreReport(IMessageHub hub, string registeredInstance, DeploymentReport report)
    {
        var config = hub.ServiceProvider.GetService<IConfiguration>();
        var ops = config?[OperationalSpaceKey]?.Trim();
        var stamped = report with { RegisteredInstance = registeredInstance };
        var payload = JsonNode.Parse(JsonSerializer.Serialize(stamped, Json))!.AsObject();
        payload["$type"] = InventoryContentType;
        var node = new MeshNode(registeredInstance, $"{(string.IsNullOrEmpty(ops) ? DefaultOperationalSpace : ops)}/{StoreReportsSegment}")
        {
            Name = $"{registeredInstance} — consumer report ({stamped.Modules.Count} module(s))",
            NodeType = InventoryNodeType,
            State = MeshNodeState.Active,
            Content = payload,
        };
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        return accessService
            .RunAsSystem(() => meshService.CreateOrUpdateNode(node))
            .Take(1)
            .Timeout(DeliveryBudget)
            .Select(written => written.Path);
    }

    /// <summary>
    /// The registry feed as the last full reconcile read it (<see cref="RegistryReconcileEntry.Served"/>
    /// on this instance's own ledger) — what makes a report say, per module, installed vs newest
    /// published, and name the TARGET SET. Never faults: an unreadable ledger reports no served
    /// rows, which the view renders as "not known", never as "up to date".
    /// </summary>
    private IObservable<ImmutableList<ServedPackage>?> ReadServed() =>
        hub.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
            hub.ServiceProvider.GetRequiredService<IStorageAdapter>()
                .Read(RegistryUpdateReconciler.LedgerPath, hub.JsonSerializerOptions)
                .Take(1)
                .DefaultIfEmpty(null)
                .Timeout(ReadBudget)
                .Select(node => node?.ContentAs<RegistryReconcileLedger>(hub.JsonSerializerOptions)?.Registries
                    .SelectMany(r => r.Served ?? ImmutableList<ServedPackage>.Empty)
                    .ToImmutableList()))
            .Catch<ImmutableList<ServedPackage>?, Exception>(ex =>
            {
                logger.LogWarning(ex, "[DeploymentReport] the registry reconcile ledger could not be read — "
                    + "this report carries no served versions and no target set");
                return Observable.Return<ImmutableList<ServedPackage>?>(null);
            });

    /// <summary>
    /// The newest ARMED platform this instance's self-updater can see — <c>latestAvailableTag</c> on
    /// <c>Admin/UpdatePolicy</c>, read off the same version-shaped tags core's <c>arm</c> job writes and
    /// <c>resolve-platform.py --armed</c> resolves. Null when the instance has no such node (a host
    /// without self-update) or it could not be read.
    /// </summary>
    /// <remarks>The ONE reader of this fact — <see cref="CatalogTestRunPreflight"/> calls it too, so a
    /// partition or NodeType rename cannot blind one reader while the other still sees the tag.</remarks>
    /// <param name="hub">The hub whose mesh is read.</param>
    /// <param name="budget">How long the read may take.</param>
    /// <param name="logger">Where an unreadable policy is logged, if anywhere.</param>
    internal static IObservable<string?> ReadLatestArmed(IMessageHub hub, TimeSpan budget, ILogger? logger = null)
    {
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        var query = $"path:{UpdatePolicyPartition} scope:children nodeType:{UpdatePolicyNodeType}";
        return accessService
            .RunAsSystem(() => meshService.Query<MeshNode>(MeshQueryRequest.FromQuery(query)))
            .Take(1)
            .Timeout(budget)
            .Select(change => change.Items
                .Select(node => StringProperty(node.Content, "latestAvailableTag", hub.JsonSerializerOptions))
                .FirstOrDefault(tag => tag is not null))
            .Catch((Exception exception) =>
            {
                logger?.LogDebug(exception, "[DeploymentReport] the newest armed tag could not be read.");
                return Observable.Return<string?>(null);
            });
    }

    /// <summary>A trimmed, non-blank string property of a node's content in whatever shape it
    /// arrives, else null.</summary>
    /// <param name="content">The content.</param>
    /// <param name="name">The property name (camelCase).</param>
    /// <param name="options">The hub's serializer options.</param>
    internal static string? StringProperty(object? content, string name, JsonSerializerOptions options)
    {
        if (content is null)
            return null;
        var element = content is JsonElement je
            ? je
            : JsonSerializer.SerializeToElement(content, content.GetType(), options);
        return element.ValueKind == JsonValueKind.Object
               && element.TryGetProperty(name, out var value)
               && value.ValueKind == JsonValueKind.String
               && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()?.Trim()
            : null;
    }

    /// <summary>
    /// The activation record — which generation, at which version, each landed module's head and
    /// previous slot name — read off the volume through <see cref="ModuleLandingService.GetActivation"/>
    /// (its own IO pool). Null when this host has no landing service or the read failed; then every
    /// row's <see cref="ModuleReport.RunningVersion"/> stays null ("not known").
    /// </summary>
    private IObservable<ModuleActivationList?> ReadActivation()
    {
        var landing = hub.ServiceProvider.GetService<ModuleLandingService>();
        if (landing is null)
            return Observable.Return<ModuleActivationList?>(null);
        return landing.GetActivation()
            .Take(1)
            .Timeout(ReadBudget)
            .Select(list => (ModuleActivationList?)list)
            .DefaultIfEmpty(null)
            .Catch<ModuleActivationList?, Exception>(ex =>
            {
                logger.LogWarning(ex, "[DeploymentReport] the module activation record could not be read — "
                    + "this report carries no running module versions");
                return Observable.Return<ModuleActivationList?>(null);
            });
    }

    /// <summary>Module → the generation leaf THIS process loaded it from — the same reader the
    /// module-reload agent reports with, so the report and a reload's per-replica row agree.</summary>
    private IReadOnlyDictionary<string, string> LoadedGenerations() =>
        hub.ServiceProvider.GetService<ModuleReloadAgent>()?.LoadedGenerations()
        ?? ModuleActivationStatus.LoadedModuleGenerations();

    /// <summary>
    /// Each package row's <see cref="ModuleReport.RunningVersion"/>: the version of the generation
    /// this process has LOADED for the package's compiled module, read against the activation
    /// record — the head's version when the head is loaded, the previous generation's when that is,
    /// else null (pure).
    /// </summary>
    /// <remarks>
    /// 🚨 Never the install record's version. A live module reload moves the activation record and
    /// the loaded generation and deliberately leaves <c>Plugins/{id}</c> alone (that record also
    /// describes the CONTENT install), so <see cref="ModuleReport.Version"/> keeps naming what was
    /// installed while this names what runs. Never the head's version either when the head is NOT
    /// what is loaded: a restart-path reload lands N+1 as head while this process still runs N until
    /// it restarts, and reporting the head would claim the code is live a restart early.
    /// </remarks>
    /// <param name="report">The composed report.</param>
    /// <param name="combo">The combo the report was composed from (carries each row's compiled module).</param>
    /// <param name="activation">The activation record, or null when it could not be read.</param>
    /// <param name="loadedGenerations">Module → the generation leaf this process loaded it from.</param>
    internal static DeploymentReport WithRunning(
        DeploymentReport report, InstanceCombo combo, ModuleActivationList? activation,
        IReadOnlyDictionary<string, string> loadedGenerations)
    {
        if (activation is null)
            return report;
        var compiledModules = combo.Modules
            .SelectMany(m => m.Package?.CompiledModule is { } compiled && !string.IsNullOrWhiteSpace(compiled)
                ? new[] { (m.ModuleId, Compiled: compiled) }
                : [])
            .GroupBy(m => m.ModuleId, StringComparer.OrdinalIgnoreCase)
            .ToImmutableDictionary(g => g.Key, g => g.First().Compiled, StringComparer.OrdinalIgnoreCase);
        return report with
        {
            Modules = report.Modules
                .Select(row => compiledModules.TryGetValue(row.Id, out var module)
                    ? row with { RunningVersion = RunningVersionOf(module, activation, loadedGenerations) }
                    : row)
                .ToImmutableList(),
        };
    }

    private static string? RunningVersionOf(
        string module, ModuleActivationList activation, IReadOnlyDictionary<string, string> loadedGenerations) =>
        ModuleActivationStatus.RunningVersion(module, activation, loadedGenerations);

    /// <summary>The report with the target set and each module's served version applied (pure).</summary>
    /// <param name="report">The composed report.</param>
    /// <param name="served">The served rows, or null when they could not be read.</param>
    /// <param name="latestArmed">The newest armed platform this instance can see, or null.</param>
    internal static DeploymentReport WithTarget(
        DeploymentReport report, ImmutableList<ServedPackage>? served, string? latestArmed = null)
    {
        if (served is null)
            return report with
            {
                LatestArmedPlatform = latestArmed,
                TargetPlatform = latestArmed,
                Warnings = report.Warnings.Add("no registry feed has been read in this process — served versions are unknown"),
            };
        var byId = TargetSet.ById(served);
        var target = TargetSet.Platform(served, latestArmed);
        return report with
        {
            TargetPlatform = target,
            LatestArmedPlatform = latestArmed,
            Modules = report.Modules
                .Select(m => byId.TryGetValue(m.Id, out var s)
                    ? m with { ServedVersion = s.Version, ServedModuleVersion = s.ModuleVersion, ServedMinMeshVersion = s.MinMeshVersion }
                    : m)
                .ToImmutableList(),
        };
    }

    private IObservable<(ImmutableList<string> Identities, bool Complete)> ReadAdoptedFrameworks() =>
        hub.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(() =>
            hub.ServiceProvider.GetRequiredService<IMeshService>()
                .Query<MeshNode>(MeshQueryRequest.FromQuery(MeshWideQuery.OfType(MeshNode.NodeTypePath)))
                .Where(change => change.ChangeType == QueryChangeType.Initial)
                .Take(1)
                .Timeout(ReadBudget)
                .Select(change =>
                {
                    // The SAME reading as the retention pass: a declaration-less static NodeType
                    // (no content) adopts nothing; content that cannot be read throws, and so does
                    // an EMPTY read — both land in the Catch below as an INCOMPLETE inventory, never
                    // a complete adopts-nothing one. See NodeTypeAdoptionStamp.AdoptedIdentitiesOf.
                    var identities = NodeTypeAdoptionStamp.AdoptedIdentitiesOf(
                        change.Items, hub.JsonSerializerOptions, logger);
                    return (Identities: identities.OrderBy(id => id, StringComparer.Ordinal).ToImmutableList(), Complete: true);
                }))
            .Catch<(ImmutableList<string> Identities, bool Complete), Exception>(ex =>
            {
                logger.LogWarning(ex, "[DeploymentReport] adopted artifact inventory could not be completed; retention must not delete");
                return Observable.Return((Identities: ImmutableList<string>.Empty, Complete: false));
            });

    private DeploymentReport Compose(Settings settings, InstanceCombo combo, string? updatePolicy)
    {
        var warnings = ImmutableList.CreateBuilder<string>();
        if (!combo.IsComplete)
            warnings.Add("a module source could not be read — this inventory is INCOMPLETE");
        // The reader's gate-oriented caveats (provenance shape, missing discovery records, moving
        // refs) are about reproducing a combo, not about what runs; the read FAILURES are what a
        // fleet operator must see, and they arrive as the caveats that are not one of the two
        // constant ones.
        foreach (var caveat in combo.Caveats)
            if (caveat != InstanceComboReader.ProvenanceCaveat
                && caveat != InstanceComboReader.NoDiscoveryCaveat
                && caveat.StartsWith("Could not read", StringComparison.Ordinal))
                warnings.Add(caveat);
        if (combo.Modules.Count == 0)
            warnings.Add("no modules were found — unusual for a running portal");

        var platformVersion = PlatformBuildInfo.PlatformVersion;
        if (string.IsNullOrWhiteSpace(platformVersion))
            warnings.Add("could not read the platform version");
        if (string.IsNullOrWhiteSpace(settings.Host))
            warnings.Add("could not read this instance's home url (PluginCatalog:HomeUrl)");

        return new DeploymentReport
        {
            Deployment = settings.Deployment,
            InstanceId = Blank(settings.InstanceId),
            Host = Blank(settings.Host),
            PlatformVersion = Blank(platformVersion),
            CommitSha = Blank(PlatformBuildInfo.CommitHash),
            FrameworkIdentity = Blank(PrebuiltAssemblySeeder.LiveFrameworkMvid),
            UpdatePolicy = Blank(updatePolicy),
            SampledAt = Stamp(DateTimeOffset.UtcNow),
            Modules = combo.Modules.Select(ModuleOf).ToImmutableList(),
            Warnings = warnings.ToImmutable(),
        };
    }

    /// <summary>
    /// One row per module. A module recorded under BOTH shapes reports as GitSync (the sync is what
    /// moves it) carrying the install record's version; the control instance's fold keeps exactly
    /// that.
    /// </summary>
    private static ModuleReport ModuleOf(ModuleCoordinate module) => new()
    {
        Id = module.ModuleId,
        Repository = Blank(module.GitSync?.RepositoryUrl),
        Ref = Blank(module.GitSync?.Branch),
        Subdirectory = Blank(module.GitSync?.Subdirectory),
        CommitSha = Blank(module.GitSync?.LastSyncCommitSha),
        LastSyncedAt = module.GitSync?.LastSyncedAt is { } at ? Stamp(at) : null,
        ModuleVersion = Blank(module.Package?.ModuleVersion) ?? Blank(module.Package?.Version),
        Origin = module.GitSync is not null ? "GitSync" : "Package",
        Version = Blank(module.Package?.ReleasedVersion) ?? Blank(module.Package?.Version),
        MinMeshVersion = Blank(module.Package?.MinMeshVersion),
        HeldUpdate = Blank(module.Package?.HeldUpdate),
        HeldSince = module.Package?.HeldSince is { } since ? Stamp(since) : null,
    };

    /// <summary>
    /// The self-update policy, read as a children listing of the Admin partition rather than a
    /// point read: an instance without the node (every non-portal host, every test mesh) must not
    /// trip the routing NotFound and its storm-breaker once an hour. Null when absent or unreadable.
    /// </summary>
    private IObservable<string?> ReadUpdatePolicy()
    {
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        var query = $"path:{UpdatePolicyPartition} scope:children nodeType:{UpdatePolicyNodeType}";
        return accessService
            .RunAsSystem(() => meshService.Query<MeshNode>(MeshQueryRequest.FromQuery(query)))
            .Take(1)
            .Timeout(ReadBudget)
            .Select(change => change.Items
                .Select(node => PolicyOf(node.Content))
                .FirstOrDefault(policy => policy is not null))
            .Catch((Exception exception) =>
            {
                logger.LogDebug(exception,
                    "[DeploymentReport] the update policy could not be read; the report carries none.");
                return Observable.Return<string?>(null);
            });
    }

    private string? PolicyOf(object? content)
    {
        if (content is null)
            return null;
        // Content arrives TYPED as often as raw. Serialize the CONCRETE runtime type with the mesh's
        // own options (never the object overload, which adopts a foreign type into this hub's
        // registry as a side effect of a read) and read the one property generically.
        var element = content is JsonElement je
            ? je
            : JsonSerializer.SerializeToElement(content, content.GetType(), hub.JsonSerializerOptions);
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("policy", out var policy))
            return null;
        return policy.ValueKind switch
        {
            JsonValueKind.String => Blank(policy.GetString()),
            JsonValueKind.Number => policy.GetRawText(),
            _ => null,
        };
    }

    private IObservable<DeploymentReportOutcome> Deliver(Settings settings, DeploymentReport report)
    {
        var body = JsonSerializer.Serialize(report, Json);

        if (settings.ReportTo.Length == 0)
            return WriteLocally(settings, report, body);

        if (settings.Secret.Length == 0)
        {
            // Loud: a control url without a signing secret is a misconfiguration, and the receiver
            // drops unsigned reports — sending one would only look like reporting.
            logger.LogWarning(
                "[DeploymentReport] {ReportToKey} is set but no signing secret is configured "
                + "({SecretKey}:{Deployment} or {SecretKey}); the receiver drops unsigned reports, so "
                + "nothing was sent.", ReportToKey, SecretKey, settings.Deployment, SecretKey);
            return Observable.Return(DeploymentReportOutcome.Skipped(
                $"{ReportToKey} is set but no signing secret is configured — nothing was sent.", report));
        }

        var url = settings.ReportTo.TrimEnd('/') + InboxRoute;
        var signature = Sign(body, settings.Secret);
        // 🚨 ONE id per report, on the request every retry of the HTTP pipeline re-sends (#10177). The inbox
        // stores a verified delivery under it, so an attempt that was stored but answered too late is met by
        // the next one as "already stored" and answered 2xx. Without it each attempt was a new inbox node: the
        // sender logged a failure for a report that had landed, and its retries added creates to the very
        // write stage whose saturation had made the first attempt slow.
        var deliveryId = Guid.NewGuid().ToString("D");
        return httpPool.Invoke(async ct =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add(SignatureHeader, signature);
            request.Headers.Add(WebhookInbox.GitHubDeliveryHeader, deliveryId);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new DeploymentReportRejectedException(
                    $"the report for {settings.Deployment} was REJECTED by {url}: "
                    + $"{(int)response.StatusCode} {response.ReasonPhrase} {text}".TrimEnd());
            }
            return DeploymentReportOutcome.Sent(
                $"{report.Modules.Count} module(s) to {url} ({(int)response.StatusCode})", report);
        });
    }

    private IObservable<DeploymentReportOutcome> WriteLocally(
        Settings settings, DeploymentReport report, string body)
    {
        var payload = JsonNode.Parse(body)!.AsObject();
        payload["$type"] = InventoryContentType;
        var node = new MeshNode(settings.Deployment, $"{settings.OperationalSpace}/Modules")
        {
            Name = $"{settings.Deployment} — {report.Modules.Count} module(s)",
            NodeType = InventoryNodeType,
            State = MeshNodeState.Active,
            Content = payload,
        };
        var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        // Infrastructure, not a user action: there is no principal on a clock tick, and the record is
        // the platform's own observation of itself.
        return accessService
            .RunAsSystem(() => meshService.CreateOrUpdateNode(node))
            .Take(1)
            .Timeout(DeliveryBudget)
            .Select(written => DeploymentReportOutcome.Written(
                $"{report.Modules.Count} module(s) at {written.Path}", report));
    }

    /// <summary>GitHub's webhook signature shape: <c>sha256=</c> + lowercase hex HMAC-SHA256 of the raw body.</summary>
    public static string Sign(string body, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return "sha256=" + Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
    }

    public static string Stamp(DateTimeOffset instant) =>
        instant.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Settings ReadSettings()
    {
        var config = hub.ServiceProvider.GetService<IConfiguration>();
        var options = hub.ServiceProvider.GetService<PluginCatalogOptions>() ?? new PluginCatalogOptions();
        string Setting(string key) => config?[key]?.Trim() ?? "";

        var deployment = Setting(DeploymentKey);
        // Per-deployment secret first, fleet-wide fallback — mirrors the receiver's resolution.
        var secret = deployment.Length > 0 ? Setting($"{SecretKey}:{deployment}") : "";
        if (secret.Length == 0)
            secret = Setting(SecretKey);
        var interval = TimeSpan.TryParse(Setting(IntervalKey), CultureInfo.InvariantCulture, out var parsed)
            && parsed > TimeSpan.Zero
                ? parsed
                : DefaultInterval;
        var ops = Setting(OperationalSpaceKey);
        return new Settings(
            deployment,
            Setting(ReportToKey),
            secret,
            ops.Length > 0 ? ops : DefaultOperationalSpace,
            interval,
            Blank(options.InstanceId) ?? Setting("PluginCatalog:InstanceId"),
            Blank(options.HomeUrl) ?? Setting("PluginCatalog:HomeUrl"));
    }

    private sealed record Settings(
        string Deployment,
        string ReportTo,
        string Secret,
        string OperationalSpace,
        TimeSpan Interval,
        string InstanceId,
        string Host);
}

/// <summary>The wire body of one report — the control instance's <c>Hosting/Modules</c> inbox contract.</summary>
public sealed record DeploymentReport
{
    public string Event { get; init; } = DeploymentReportService.EventName;
    public string Deployment { get; init; } = "";
    public string? InstanceId { get; init; }
    public string? Host { get; init; }
    public string? PlatformVersion { get; init; }
    public string? CommitSha { get; init; }
    public string? FrameworkIdentity { get; init; }
    /// <summary>Framework identities of the builds actually adopted by this instance's NodeTypes.</summary>
    public ImmutableList<string>? AdoptedFrameworkIdentities { get; init; }
    /// <summary>True only after a complete adoption-stamp read. Null identifies a legacy report.</summary>
    public bool? AdoptedFrameworkInventoryComplete { get; init; }
    public string? UpdatePolicy { get; init; }
    public string Reporter { get; init; } = "hosted";
    public string SampledAt { get; init; } = "";
    public ImmutableList<ModuleReport> Modules { get; init; } = [];
    public ImmutableList<string> Warnings { get; init; } = [];
    /// <summary>The TARGET platform (<see cref="TargetSet.Platform(System.Collections.Generic.IEnumerable{ServedPackage}, string?)"/>).</summary>
    public string? TargetPlatform { get; init; }
    /// <summary>The newest ARMED platform this instance's self-updater sees (<c>latestAvailableTag</c>).</summary>
    public string? LatestArmedPlatform { get; init; }
    /// <summary>
    /// The registry instance id a STORE authenticated the sender as, stamped by the store that filed
    /// the report (<see cref="DeploymentReportService.FileStoreReport"/>) and never by the sender —
    /// a sender's value is discarded. Null on a report the control instance's inbox filed. It is the
    /// key the store's retention files the report under, so one instance's key can never make
    /// another instance's record read as reported (#6989).
    /// </summary>
    public string? RegisteredInstance { get; init; }
}

public sealed record ModuleReport
{
    public string Id { get; init; } = "";
    public string? Repository { get; init; }
    public string? Ref { get; init; }
    public string? Subdirectory { get; init; }
    public string? CommitSha { get; init; }
    public string? LastSyncedAt { get; init; }
    public string? ModuleVersion { get; init; }
    public string Origin { get; init; } = "GitSync";
    /// <summary>The installed published SemVer, when the install record has one.</summary>
    public string? Version { get; init; }
    /// <summary>
    /// The version of the module CODE this instance is running — the generation this process loaded
    /// for the package's compiled module, read off the activation record, never off the install
    /// record. Differs from <see cref="Version"/> after a live module reload (the code moved, the
    /// content install did not). Null when not known: no compiled module, the image's own copy, a
    /// generation the record no longer names, or an unreadable record.
    /// </summary>
    public string? RunningVersion { get; init; }
    /// <summary>The installed version's platform floor.</summary>
    public string? MinMeshVersion { get; init; }
    /// <summary>Why a newer version is not installed — the install record's hold sentence.</summary>
    public string? HeldUpdate { get; init; }
    /// <summary>When the hold began (UTC, ISO-8601 with Z).</summary>
    public string? HeldSince { get; init; }
    /// <summary>The newest version the registry serves (the target version).</summary>
    public string? ServedVersion { get; init; }
    /// <summary>The served version's content hash.</summary>
    public string? ServedModuleVersion { get; init; }
    /// <summary>The served version's platform floor.</summary>
    public string? ServedMinMeshVersion { get; init; }
}

public enum DeploymentReportDelivery
{
    /// <summary>Nothing left this instance; <see cref="DeploymentReportOutcome.Detail"/> says why.</summary>
    Skipped,
    /// <summary>Written to this instance's own operational space — it IS the control instance.</summary>
    Written,
    /// <summary>Accepted by the control instance's inbox.</summary>
    Sent,
}

public sealed record DeploymentReportOutcome(
    DeploymentReportDelivery Delivery,
    string Detail,
    DeploymentReport? Report)
{
    public static DeploymentReportOutcome Skipped(string detail, DeploymentReport? report = null) =>
        new(DeploymentReportDelivery.Skipped, detail, report);
    public static DeploymentReportOutcome Written(string detail, DeploymentReport report) =>
        new(DeploymentReportDelivery.Written, detail, report);
    public static DeploymentReportOutcome Sent(string detail, DeploymentReport report) =>
        new(DeploymentReportDelivery.Sent, detail, report);
}

public sealed class DeploymentReportRejectedException(string message) : InvalidOperationException(message);
