using MeshWeaver.Mesh.Services;
using System.Collections.Immutable;
using MeshWeaver.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Entry point for the MeshWeaver plugin catalog — the mesh's git-based "app store". Registers the
/// <c>Package</c> node type (the install-record shape) and the <see cref="PackageManifest"/> content
/// type so install records round-trip across hubs. The catalog browse/install UI + a source-configured
/// catalog node build on top of this. Git-based end to end; NO NuGet.
/// </summary>
public static class PluginCatalogConfigurationExtensions
{
    /// <summary>The NodeType of a catalog node (source-configured browse/install view).</summary>
    public const string CatalogNodeType = "PluginCatalog";

    /// <summary>
    /// Registers the plugin catalog on the mesh builder: the <c>Package</c> install-record node type
    /// and the <c>PluginCatalog</c> browse node type, plus their content types on the mesh + every
    /// per-node hub so they round-trip across hubs.
    /// </summary>
    /// <typeparam name="TBuilder">The concrete mesh builder type.</typeparam>
    /// <param name="builder">The mesh builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static TBuilder AddPluginCatalog<TBuilder>(this TBuilder builder) where TBuilder : MeshBuilder
        => (TBuilder)builder
            .AddMeshNodes(CreatePackageNodeType())
            .AddMeshNodes(CreateCatalogNodeType())
            .AddMeshNodes(CreateInstalledPartitionPolicy())
            .AddMeshNodes(CreateRegistryCredentialNodeType())
            .AddMeshNodes(CreateSigningKeyNodeType())
            .AddMeshNodes(CreateSealingKeyNodeType())
            .AddMeshNodes(CreateModuleDiscoveryNodeType())
            .AddMeshNodes(CreateDefaultInstallLedgerNodeType())
            .AddMeshNodes(CreateRegistryReconcileLedgerNodeType())
            // A CI lane's platform freeze, filed on the registry as a retention reference (#7378).
            .AddMeshNodes(CreatePlatformFreezeNodeType())
            // "Reload module M on this instance" — the request node, its executor and the
            // per-process reporter (Doc/Architecture/ModuleReload).
            .AddModuleReload()
            // "Reboot this instance" — sync, land, roll, verify in one step; plus the instance's own
            // wedge watchdog (Doc/Architecture/InstanceReboot).
            .AddInstanceReboot()
            // Each installed package's own partition counts for action-handler rules, read live
            // from its install record (Doc/Architecture/ActionLinkContracts).
            .ConfigureServices(services => services
                .AddSingleton<MeshWeaver.ActionLinks.IActionHandlerRuleNamespaceSource,
                    InstalledPackageActionHandlerRuleNamespaces>())
            // Infrastructure credential, never pickable content.
            .AddAutocompleteExcludedTypes(PluginRegistryCredentials.NodeType)
            // The registry's token signing key — infrastructure, never pickable content.
            .AddAutocompleteExcludedTypes(SyncTokenSigningKeys.NodeType, SecretSealingKeys.NodeType)
            // Bookkeeping, never pickable content — same reason as the credential above.
            .AddAutocompleteExcludedTypes(InstanceAutoRegistrationService.LedgerNodeType)
            // The per-registry reconcile state (#2888) — bookkeeping, never pickable content.
            .AddAutocompleteExcludedTypes(RegistryUpdateReconciler.LedgerNodeType)
            // The build-completion subscriber. A mesh-scoped SINGLETON, so its subscriptions live
            // and die with the mesh rather than surviving disposal into the next test
            // (Doc/Architecture/NoStaticState). The IHostedService registration is what STARTS it —
            // the host only starts services registered under the interface, so the bare singleton
            // alone would leave the build-node subscription never opened (Copilot catch). Forwarded
            // to the same instance so start/stop and the mesh singleton are one object.
            .ConfigureServices(services => services
                // 🚨 The registry's listing cache (#4222). GET /api/plugins resolved its sources
                // FRESH on every request and each listing re-fetched the whole plugins repository
                // from GitHub and re-parsed ~70 manifests — measured 12-19 s to first byte from
                // inside two production portals, and 2,028 attempt timeouts over 33.6 days on the
                // control instance alone. Mesh-scoped SINGLETON, because the thing that has to
                // outlive a request is precisely what the per-request source factory cannot hold;
                // and mesh-scoped rather than static so a test mesh cannot inherit another's
                // catalog (Doc/Architecture/NoStaticState).
                .AddSingleton(sp => new PackageListingCache(
                    PackageListingCache.WindowOf(
                        sp.GetService<IConfiguration>()?[PackageListingCache.WindowSecondsConfigKey]),
                    sp.GetService<ILoggerFactory>()?.CreateLogger<PackageListingCache>()))
                .AddSingleton<PluginUpdateWatcher>()
                .AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
                    sp => sp.GetRequiredService<PluginUpdateWatcher>())
                // 🚨 The watcher above is the REGISTRY's input — it needs a GitHub webhook and a
                // catalog node naming a source repo, so on a registry-only consumer it opens zero
                // subscriptions and is live-and-inert. That was the whole of #1318: such an
                // installation could install but could never learn there was anything to install.
                // This is the CONSUMER's input — it READS the registry feed it already
                // authenticates to, at boot, instead of waiting for a webhook that cannot arrive.
                // Both are registered unconditionally and both are inert on a deployment that is
                // not the shape they serve; they hand the same decision to PackageUpdateReconciler.
                .AddSingleton(sp => new FlagRetireReadHealth(sp.GetService<TimeProvider>() ?? TimeProvider.System))
                .AddSingleton<RegistryUpdateReconciler>()
                .AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
                    sp => sp.GetRequiredService<RegistryUpdateReconciler>())
                // Where a pod re-fetches the SHIPPED bytes a NodeType record names when its own
                // assembly store lacks them, instead of compiling them (MeshWeaver#6052 ask 2).
                // Mesh-scoped: its in-flight cache dies with the mesh.
                .AddSingleton<IShippedBuildSource>(
                    sp => new RegistryShippedBuildSource(sp.GetRequiredService<IMessageHub>()))
                // The declared registries' bundles for installed packages in untracked partitions are
                // offered BEFORE the boot sweep judges them (IBootBundleSource) — never only after the
                // bake, where a refused readiness would refuse their stamps too. Mesh-scoped.
                .AddSingleton<MeshWeaver.Hosting.IBootBundleSource>(
                    sp => new RegistryBundlesBeforeSweep(sp.GetRequiredService<IMessageHub>()))
                // The first step of every test run on this mesh (MeshOperations.RunTests reads
                // it): resolve the target set from the feed, read what is installed, converge,
                // or refuse naming the skew (maintainer, 2026-10-04).
                .AddSingleton<ITestRunPreflight>(sp => new CatalogTestRunPreflight(
                    sp.GetRequiredService<IMessageHub>(),
                    sp.GetService<ILoggerFactory>()?.CreateLogger<CatalogTestRunPreflight>()))
                // Resolves an inbound instance key to its instance + grant for the /api/plugins
                // surface. Mesh-scoped singleton so its short-lived cache dies with the mesh
                // (Doc/Architecture/NoStaticState) — a revoked grant must not outlive a test either.
                .AddSingleton<InstanceRegistryAuthenticator>()
                // Issues and revokes the SYNC LICENCE that authenticator then reads. One writer for
                // every issuer (the admin tab, a fulfilled order, a redeemed coupon, an automated
                // provision), so a licence carries its terms — and its attribution — however it was
                // granted. Mesh-scoped like the authenticator it feeds.
                .AddSingleton<SyncLicenseService>()
                // Mints (once, per registry) and rotates the key that signs short-lived sync access
                // tokens. Mesh-scoped so its cache dies with the mesh, like the authenticator.
                .AddSingleton<SyncTokenSigningKeyService>()
                .AddSingleton<SecretSealingKeyService>()
                // The SECOND issuer's key source (#2483): GitHub's OIDC JWKS, read once an hour and
                // shared. Mesh-scoped for the same reason as everything above — a key set held in a
                // static field would outlive the mesh and bleed across tests and deployments. A
                // fetch that fails FAILS CLOSED: the observable errors, so the authenticator answers
                // "undetermined" (503 + Retry-After) rather than "unknown token", and never accepts.
                .AddSingleton<GitHubOidcKeyService>()
                // The plan ladder (Admin/Tiers/*) a plan-scoped grant entry is decided against —
                // read once per minute, on the caller, by the authenticator above. Mesh-scoped so
                // the cache dies with the mesh.
                .AddSingleton<PlanTierLadder>()
                // …and the guard that keeps the ladder from losing a plan instances still stand on:
                // deleting Admin/Tiers/{id} under them makes their plan unknown, which licenses only
                // the free tier (#5894). Scoped, like every INodeValidator — it runs on the owning
                // per-node hub where the delete root is validated.
                .AddScoped<INodeValidator, TierInUseDeletionGuard>()
                // The plan on the instance record — promoted by a global admin, read by every
                // registry decision (#2804).
                .AddSingleton<InstancePlanService>()
                // The consent that gates an open registration, and the live views the Hosting
                // app renders it from (#2804 program, slice 3).
                .AddSingleton<InstanceConsentService>()
                // Registration bootstrap keys (mwr_) — minted on the admin surface, validated by
                // the /api/instances/register endpoint. Mesh-scoped like everything above.
                .AddSingleton<RegistrationKeyService>()
                .AddSingleton<InstanceRegistrationClient>()
                // The deployment configuration as an authorizing principal
                // (deployment-config:{instance}): what PackageEntitlement verifies a commercial
                // package named EXACTLY in InstallByDefault against. It captures the named entries
                // and the instance id ONCE, here, from the options the host bound from its deployment
                // configuration — never re-reading that mutable object. Mesh-scoped — the requirement
                // closure the boot selection admits dies with the mesh.
                .AddSingleton(sp => new DeploymentConfigAuthority(sp.GetService<PluginCatalogOptions>()))
                // 🚨 THE ONE DEFAULT-INSTALL PATH. Two phases in one service, deliberately: phase 1
                // auto-registers this installation at the configured registry when
                // PluginCatalog:BootstrapKey is set and no instance key is stored yet, and phase 2
                // installs what this deployment comes up with — the packages declaring
                // `preInstalled` (the platform baseline, every boot) plus the operator's
                // InstallByDefault seed (a fresh installation only), in dependency order.
                // They are ONE service because phase 2 needs the key phase 1 mints; two hosted
                // services would race each other over the same partitions. Same two-registration
                // idiom as the watcher — the IHostedService forward is what STARTS it.
                // What the registry PROVED retired, read by the compile control plane so a retired
                // package's types are skipped quietly (MeshWeaver#8619).
                .AddSingleton<MeshWeaver.Graph.IRetiredPackages, MeshWeaver.Graph.RetiredPackageLedger>()
                .AddSingleton<InstanceAutoRegistrationService>()
                .AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
                    sp => sp.GetRequiredService<InstanceAutoRegistrationService>())
                // Resolves the effective registry token: configured token, else the stored
                // auto-registration credential (decrypted), else empty.
                .AddSingleton<RegistryTokenResolver>()
                // Signs this installation in to an instance it is registered with, as the service
                // identity linked to it there (Doc/Architecture/InstanceIdentity).
                .AddSingleton<MeshWeaver.Mesh.Security.IInstanceSignIn, InstanceSignIn>()
                // The same signature on the console line, for a log reader (Telemetry:ErrorReports:PrintSignature,
                // off by default).
                .AddErrorSignatureToConsole()
                // Instance telemetry (Doc/Architecture/InstanceTelemetry): what this instance says
                // about itself on every token exchange — platform version, commit, home URL and a
                // package summary memoised off the combo reader — stamped by the registry as the
                // instance record's LastSeen* fields.
                .AddSingleton<InstanceTelemetryReader>()
                // …and its error digest: one more ILoggerProvider folds every Error/Critical record
                // into a bounded ledger of SIGNATURES (template + exception type + frame, never a
                // line), and the reporter delivers what is new or escalated to every registry this
                // instance pulls from, where it becomes triage input. Opt-out:
                // Telemetry:ErrorReports:Enabled=false. Same two-registration idiom: the
                // IHostedService forward is what STARTS the reporter.
                .AddSingleton<ErrorSignatureCollector>()
                .AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(
                    sp => new ErrorSignatureLoggerProvider(sp.GetRequiredService<ErrorSignatureCollector>()))
                .AddSingleton<InstanceErrorReporter>()
                .AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
                    sp => sp.GetRequiredService<InstanceErrorReporter>())
                // What the update reconcile has already searched for leftover types in this process (#10356).
                .AddSingleton<LeftoverTypeSearches>()
                // Re-runs the install hooks for ALREADY-installed packages once at startup. Packages
                // installed before hooks existed never registered their agent/skill sources, so on a
                // live instance every user's picker is missing them — and nothing else would fix it
                // until the next package update. Idempotent: on a repaired instance it writes nothing.
                .AddSingleton<InstalledPackageRepairService>()
                .AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
                    sp => sp.GetRequiredService<InstalledPackageRepairService>())
                // 🚨 Referential integrity for install records (#3451). A record lives in the
                // `Plugins` partition and therefore OUTLIVES the partition it points at, so deleting
                // an installed space used to leave the repair pass above aiming at nothing on every
                // boot, forever. Core deliberately knows nothing about `Plugins/Package`, so the
                // discriminator comes from THIS side: the catalog registers its own structural
                // post-deletion handler next to the platform's partition teardown.
                .AddSingleton<Mesh.Services.INodePostDeletionHandler>(sp =>
                    new InstallRecordPartitionTeardownHandler(
                        sp.GetRequiredService<IMessageHub>(),
                        sp.GetService<ILoggerFactory>()
                            ?.CreateLogger<InstallRecordPartitionTeardownHandler>()))
                // Auto-discovery of a configured repo's modules (#833). Registered LAST of the
                // package services because its boot scan deliberately waits for
                // InstanceAutoRegistrationService.Completed — both touch the same partitions. Inert
                // unless a source sets AutoDiscover, so it costs an unconfigured instance nothing.
                // Same two-registration idiom: the IHostedService forward is what STARTS it.
                .AddSingleton<ModuleDiscoveryService>()
                .AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
                    sp => sp.GetRequiredService<ModuleDiscoveryService>())
                // Reads this instance's COMBO — every module it carries with its source and pinned
                // ref, folding the {Space}/_GitSync and Plugins/{id} shapes into one list. The input
                // the candidate-release deploy gate verifies an image against
                // (Doc/Architecture/CandidateReleaseProtocol). A plain singleton, NOT a hosted
                // service: it is a pull-on-demand READER — it starts nothing, subscribes to nothing,
                // and writes nothing, so it costs an instance that never calls it exactly nothing.
                .AddSingleton<InstanceComboReader>()
                // The NodeType page's Code area reads a source file FROM ITS REPOSITORY, as the viewer
                // (their own connected GitHub account, never a server credential). Placed here because
                // the file's coordinate comes from the records this catalog writes (Plugins/{id}) and
                // the {Space}/_GitSync entries beside them. Pull-on-demand, like the reader above.
                .AddSingleton<MeshWeaver.Graph.ICodeSourceFiles, GitHubCodeSourceFiles>()
                // Every instance reports what it runs (Doc/Architecture/DeploymentInventory): the
                // platform build, framework identity, update policy and the combo above, to the
                // control instance's fleet inbox once the default install settles and hourly after.
                // Inert without Hosting:Deployment — a report under a guessed id would overwrite
                // another instance's inventory. Same two-registration idiom: the IHostedService
                // forward is what STARTS it.
                .AddSingleton<DeploymentReportService>()
                .AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
                    sp => sp.GetRequiredService<DeploymentReportService>())
                // The runtime modules/ writer (#1664 step 7) — lands a compiled module's
                // assemblies + activation record; restart-as-activation. Inert until called:
                // Slice C's PackageInstaller binary branch is its caller. Mesh-scoped so its
                // bounded IO pool dies with the mesh.
                // 🚨 Constructed with the resolved MODULE ROOT, never the default: the default is
                // AppContext.BaseDirectory, which is READ-ONLY in the container, so a landing there
                // fails with a denied-path error the publisher sees as HTTP 409. See ModuleRoot.
                // The boot's progress (BootProgress): what the boot page and memex-local render
                // while the portal is not ready. Persisted under the CONFIGURED module root only —
                // the default root is the read-only app directory.
                .AddSingleton(sp =>
                {
                    var configured = sp.GetService<IConfiguration>()?[ModuleRoot.ConfigKey];
                    return string.IsNullOrWhiteSpace(configured)
                        ? new BootProgress()
                        : new BootProgress(
                            System.IO.Path.Combine(ModuleRoot.Resolve(configured), "boot"),
                            sp.GetService<Mesh.Threading.IoPoolRegistry>()?.Get(Mesh.Threading.IoPoolNames.FileSystem),
                            sp.GetService<ILogger<BootProgress>>());
                })
                .AddSingleton<BundleOfferingMemo>()
                // 🚨 …and the resolved module root of THIS platform line (ModuleRoot.ResolveLine): two
                // majors share the volume during a roll, and each must land into, read and sweep
                // only its own tree.
                .AddSingleton(sp => new ModuleLandingService(
                    sp.GetService<ILogger<ModuleLandingService>>(),
                    ModuleRoot.ResolveLine(sp.GetService<IConfiguration>()))
                {
                    // 🚨 MeshWeaver#4963 — reads of the activation record run HERE, never on the
                    // service's cap-1 landing lane, so a bundle-index request no longer waits out
                    // every publish landing in flight. See ModuleLandingService.GetActivation.
                    ReadPool = sp.GetService<Mesh.Threading.IoPoolRegistry>()
                        ?.Get(Mesh.Threading.IoPoolNames.FileSystem)
                        ?? Mesh.Threading.IoPool.Unbounded,
                    // MeshWeaver.Plugins#7719: a poll that arrives right after a publish is answered
                    // from the list before it, instead of waiting out a read of the whole share.
                    ServesPreviousListWhileReading = true,
                })
                // 🚨 The registry's shelf, one per platform LINE (policy major-lines-run-separately,
                // MeshWeaver.Plugins#5550): this process's own line is the landing service above, and
                // every other line a publish stocks gets a landing service of its own, rooted at that
                // line's tree — so a publish of one line never moves another line's head.
                .AddSingleton(sp => new ModuleShelfLines(
                    sp.GetRequiredService<ModuleLandingService>(),
                    sp.GetService<IConfiguration>()?[ModuleRoot.ConfigKey],
                    BundleLine.RunningLine(sp),
                    loggerFactory: sp.GetService<ILoggerFactory>()))
                // 🚨 MeshWeaver#6067 follow-up — what the GitSync import consults before it writes a
                // package's sources: the module generation this process LOADED per package, so a
                // package whose `requires` floor the loaded dependency does not meet is declined
                // rather than compiled against a build that lacks what it calls.
                .AddSingleton<MeshWeaver.GitSync.ILoadedPackageModules>(sp =>
                    new LoadedPackageModuleReader(sp.GetRequiredService<ModuleLandingService>()))
                // 🚨 MeshWeaver#6195 — the COMPILE half of the same floor: a replica that does not
                // run what a NodeType's package requires never compiles it, so it can never stamp
                // its own older dependency generation onto the record every replica reads as Error.
                // It reads the loaded modules off the landing service's maintained snapshot, never a
                // volume walk per call: it sits on every hydration, i.e. on the activation path.
                // 🚨 Policy major-lines-run-separately — the branch every GitSync source reads on THIS
                // instance's line, from the record's lineRefs (the declaration the registry serves each
                // line by): a v3 instance syncs main3, a v4 instance main, from the same stored config.
                .AddSingleton<MeshWeaver.GitSync.IGitSyncLineRefs>(DeclaredLineGitSyncRefs.Create)
                .AddSingleton<MeshWeaver.Graph.Configuration.INodeTypeDependencyFloor>(sp =>
                    new NodeTypeDependencyFloorReader(
                        sp.GetRequiredService<IMessageHub>(),
                        new ServedLoadedPackageModuleReader(sp.GetRequiredService<ModuleLandingService>()),
                        sp.GetService<ILogger<NodeTypeDependencyFloorReader>>()))
                // The restart-as-activation READER (#1979): which landed modules are not loaded in
                // THIS process. Registered beside the writer and rooted at the same resolved
                // module root — a reader looking at a different directory than the writer is how
                // "installed, and nothing happened" becomes unexplainable. A plain singleton: it
                // starts nothing and writes nothing, so an instance that never asks pays nothing.
                // 🚨 It is registered rather than merely constructible so a NodeType's layout area
                // can resolve it from hub.ServiceProvider — the Store's install step is the
                // surface where the missing last step is actually met.
                // 🚨 The LIVE-FIRST activation (policy module-live-update-default): what the
                // self-update check calls before it would announce a restart — every landed module
                // that can be swapped in live is, and only the rest still needs the restart.
                .AddSingleton(sp => new ModuleLiveActivation(
                    sp.GetRequiredService<PendingModuleActivations>(),
                    sp.GetRequiredService<ModuleLandingService>(),
                    sp.GetRequiredService<MeshWeaver.Mesh.ModuleContexts>(),
                    sp.GetRequiredService<MeshWeaver.Graph.Configuration.ModuleLiveUpdater>(),
                    sp.GetRequiredService<Mesh.Threading.IoPoolRegistry>(),
                    sp.GetService<ILogger<ModuleLiveActivation>>()))
                .AddSingleton(sp => new PendingModuleActivations(
                    ModuleRoot.ResolveLine(sp.GetService<IConfiguration>()))
                {
                    // 🚨 MeshWeaver#4655 — the pool every reading of the volume is TAKEN on, so no
                    // probe thread ever walks it. Without this line the reader falls back to the
                    // unbounded pool: still off the caller's thread (the property this fix is), but
                    // outside the mesh's own IO budget, which is where a walk of a shared network
                    // volume belongs.
                    IoPool = sp.GetService<Mesh.Threading.IoPoolRegistry>()
                        ?.Get(Mesh.Threading.IoPoolNames.FileSystem)
                        ?? Mesh.Threading.IoPool.Unbounded,
                    Logger = sp.GetService<ILogger<PendingModuleActivations>>(),
                    EarlierMajor = new(() => ModuleSetStore.OfEarlierMajor(
                        sp.GetService<IConfiguration>()?[ModuleRoot.ConfigKey], ModuleRoot.RunningMajor)),
                    // The registry's answer for the modules it holds wins over the AppDomain's: two
                    // generations of one name coexist after a live swap until the old one is
                    // collected (policy module-live-update-default).
                    ModuleContexts = sp.GetService<MeshWeaver.Mesh.ModuleContexts>(),
                    // 🚨 #3538 — the modules MeshBuilder.InstallAssemblies refused: its link probe
                    // declined them, or their registration threw. Without this set they read as
                    // PENDING, and every surface promises a restart that re-runs the same
                    // measurement and refuses again.
                    QuarantinedModules = sp.GetServices<IncompatibleModule>()
                        .Select(m => m.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase),
                    // 🚨 #3649 — the modules it loaded from their PREVIOUS generation because the
                    // head one does not load here. Without this set they read as PENDING (the
                    // generation the set activates is not the one loaded), and every surface
                    // promises a restart that falls back again.
                    FallbackModules = [.. sp.GetServices<FallbackModule>()],
                    // 🚨 MeshWeaver#4550 — the two inputs that tell the boot's #4161 DECLINE from an
                    // ordinary pending update. Without them a declined generation reads as "landed
                    // but not yet loaded" and every surface promises a restart that re-runs the same
                    // comparison: measured on memex.systemorph.com 2026-09-16, eight modules named
                    // that way across a restart that could not clear one of them. The names come
                    // from the SAME configuration key the boot loader reads, and the identities are
                    // the two readings this platform states about itself — the surface identity it
                    // compiles content against, and the producer reading a module packer takes off
                    // its anchor, which is the scheme every bundle in the fleet states in.
                    ImageShippedModules = sp.GetService<IConfiguration>() is { } moduleConfiguration
                        ? MeshBuilderModuleActivation.BaselineModuleNames(moduleConfiguration)
                        : ImmutableHashSet<string>.Empty.WithComparer(StringComparer.OrdinalIgnoreCase),
                    PlatformIdentities =
                    [
                        Graph.Configuration.PrebuiltAssemblySeeder.LiveFrameworkMvid,
                        MeshWeaver.Compiler.FrameworkBuildIdentity.ProducerStatedIdentity,
                        // TRANSITION reading (policy platform-backwards-compatibility): a bundle
                        // packed before the compatibility key states this build's g<sha>, and it
                        // still matches the build that produced this image.
                        MeshWeaver.Compiler.FrameworkBuildIdentity.ProducerStatedProvenance,
                    ],
                })
                // 🚨 MeshWeaver#4655 — takes the FIRST reading of the module volume at host start,
                // so the startup probe finds one rather than being the caller that pays for it.
                // Registered HERE, beside the reader, because the two are one mechanism: a reading
                // taken into a different instance would warm a snapshot no probe reads. It cannot
                // delay the listener (it subscribes a pooled observable and returns) and gates
                // nothing — a probe that beats it answers 'not measured' and REFUSES, in
                // microseconds, which is the honest answer and clears itself.
                .AddModuleVolumeReading()
                // The COUNT that proves the distribution lane works (#1782 gap 4). Adoption's only
                // evidence used to be a log line, and the most important miss — "the registry does
                // not advertise this package for my lane" — had no line at all. With lazy
                // compile-on-access replacing instance pre-bake (#1746), a miss is absorbed so
                // completely that the lane can go dark while every surface looks like a healthy
                // day; that is exactly what 2026-08-20 was. A plain singleton, process-scoped and
                // bounded: a diagnostic, never a source of truth.
                .AddSingleton<BundleAdoptionLedger>()
                // 🚨 THE ENTITLEMENT ANCHOR (#1782 gap 2) — the registry's own catalog, read as the
                // authority on which SOURCE carries which package. A local install record is a
                // cache of that binding, and a cache miss must send the question upstream rather
                // than answer "not entitled". Singleton because it keeps the last successful
                // observation, which is what keeps a previously observed entitlement working while
                // the registry is unreachable.
                .AddSingleton(sp => new PackageOriginAnchor(
                    sp.GetRequiredService<IMessageHub>(),
                    sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build(),
                    sp.GetService<ILoggerFactory>()))
                // …and the record that makes a degraded entitlement answer legible. Every refusal
                // on the bundle routes is byte-identical on the wire (#1777), which is right for
                // the caller and blind for the operator: "not granted" and "I could not reach the
                // registry to find out" leave the same trace. Bounded, process-scoped diagnostic.
                .AddSingleton<PackageEntitlementLedger>()
                // The registry's record of bundles PUSHED to the fleet's OCI registry — the seam
                // the bundle and catalog indexes read their per-package `artifact` from
                // (Doc/Architecture/PluginBundlesInTheRegistry). The platform's default records
                // nothing, so the field stays null until a host registers a recorder; TryAdd so a
                // host's own registration, made before this, is the one that answers.
                .WithPublicationArtifactsDefault())
            .ConfigureHub(config =>
            {
                config.TypeRegistry.AddPluginCatalogTypes();
                return config;
            })
            .ConfigureDefaultNodeHub(config =>
            {
                config.TypeRegistry.AddPluginCatalogTypes();
                return config;
            });

    // NOTE: the old AddPluginCatalog(sourceRepoPath, …) overload — which seeded a browsable
    // "Plugins" Space + a PluginCatalog node — was removed. The catalog is now a platform-admin
    // About tab (read-only installed inventory; provisioning is the Store's job), and a registry
    // instance exposes its source via /api/plugins. Install records still live in the "Plugins"
    // partition (as Package nodes), but there is no browsable Space root, so no user can navigate
    // into it and hit "Access denied on 'Plugins'".

    /// <summary>Registers the plugin-catalog content types under their short names.</summary>
    /// <param name="typeRegistry">The type registry to populate.</param>
    /// <returns>The same type registry, for chaining.</returns>
    public static ITypeRegistry AddPluginCatalogTypes(this ITypeRegistry typeRegistry)
        => typeRegistry
            .WithType(typeof(PackageManifest), nameof(PackageManifest))
            .WithType(typeof(PluginCatalogContent), nameof(PluginCatalogContent))
            // The catalog template's bound rows (CatalogLayoutAreas.CatalogTemplate) — written to the
            // area's /data and read back from a row-scoped click with RowAs<T>().
            .WithType(typeof(CatalogPageView), nameof(CatalogPageView))
            .WithType(typeof(CatalogTileRow), nameof(CatalogTileRow))
            .WithType(typeof(CatalogCardRow), nameof(CatalogCardRow))
            .WithType(typeof(CatalogOrphanRow), nameof(CatalogOrphanRow))
            .WithType(typeof(PluginManifest), nameof(PluginManifest))
            .WithType(typeof(PluginRegistryCredential), nameof(PluginRegistryCredential))
            .WithType(typeof(SyncTokenSigningKey), nameof(SyncTokenSigningKey))
            .WithType(typeof(SecretSealingKey), nameof(SecretSealingKey))
            .WithType(typeof(ModuleDiscovery), nameof(ModuleDiscovery))
            .WithType(typeof(DefaultInstallLedger), nameof(DefaultInstallLedger))
            .WithType(typeof(RegistryReconcileLedger), nameof(RegistryReconcileLedger))
            // The ledger's own parts. Both were auto-registered under their short names, which
            // WORKS and logs a Warning on every write — and the auto route is a short-name gamble
            // across namespaces, where an explicit registration is the documented contract. They
            // are named here for the same reason ModuleInventoryContent below is.
            .WithType(typeof(RegistryReconcileEntry), nameof(RegistryReconcileEntry))
            .WithType(typeof(UndeliveredModule), nameof(UndeliveredModule))
            .WithType(typeof(ServedPackage), nameof(ServedPackage))
            // 🚨 The module-inventory record every instance writes about ITSELF, and it was the one
            // type on this surface that was never registered (#3625). DeploymentReportService
            // stamped a hand-written discriminator, "ModuleInventoryContent", that named NO CLR
            // type at all — so the cure its own comment describes ("content without the
            // discriminator materialises as NOTHING") did not work: the reading hub could not
            // resolve the name, the value degraded back to a raw JsonElement, and the node still
            // materialised as nothing. Registering the real record and stamping nameof() is what
            // makes Ops/Modules/{deployment} readable as DeploymentReport.
            .WithType(typeof(DeploymentReport), nameof(DeploymentReport))
            // A CI lane's platform freeze as filed on the registry (#7378).
            .WithType(typeof(PlatformFreezeReference), nameof(PlatformFreezeReference));

    private static MeshNode CreatePackageNodeType() => new(PackageInstaller.PackageNodeType)
    {
        Name = "Package",
        Icon = "/static/NodeTypeIcons/box.svg",
        HubConfiguration = config => config
            .AddDefaultLayoutAreas()
            .AddMeshDataSource(s => s.WithContentType<PackageManifest>())
            .AddModuleReloadViews()
            // 🚨 The install record decides who may write it (MeshWeaver.Plugins#5055): writers state
            // facts under their own keys and THIS hub folds them against current state.
            .WithInitialization(InstallRecordGate.Arm)
            // 🚨 …and THIS hub lands and removes the package's module, one operation at a time, so an
            // uninstall's tombstone is never followed by a landing that started before it.
            .WithInitialization(ModuleLandingOwner.Arm),
    };

    /// <summary>
    /// Registers the module reload (<c>Doc/Architecture/ModuleReload</c>): the request node type —
    /// whose own hub runs <see cref="ModuleReloadExecutor"/> — the per-process
    /// <see cref="ModuleReloadAgent"/> armed on the mesh hub, and the content types on every hub that
    /// reads a request.
    /// </summary>
    /// <typeparam name="TBuilder">The concrete mesh builder type.</typeparam>
    /// <param name="builder">The mesh builder.</param>
    public static TBuilder AddModuleReload<TBuilder>(this TBuilder builder) where TBuilder : MeshBuilder
    {
        builder.AddMeshNodes(new MeshNode(ModuleReloadRequest.NodeType)
        {
            Name = "Module Reload",
            Icon = "/static/NodeTypeIcons/box.svg",
            ExcludeFromContext = new HashSet<string> { "search", "create" },
            HubConfiguration = config => config
                .AddDefaultLayoutAreas()
                .AddMeshDataSource(source => source.WithContentType<ModuleReloadRequest>())
                // The request's page renders its keyed outcome in the viewer's language (#9116).
                .AddModuleReloadRequestViews()
                .WithInitialization(ModuleReloadExecutor.Arm),
        });
        builder.AddMeshNodes(new MeshNode(PackageUninstallRequest.NodeType)
        {
            Name = "Package Uninstall",
            Icon = "/static/NodeTypeIcons/box.svg",
            ExcludeFromContext = new HashSet<string> { "search", "create" },
            HubConfiguration = config => config
                .AddDefaultLayoutAreas()
                .AddMeshDataSource(source => source.WithContentType<PackageUninstallRequest>())
                // The request's page renders its keyed outcome in the viewer's language (#9116).
                .AddPackageUninstallViews()
                .WithInitialization(PackageUninstallExecutor.Arm),
        });
        // 🚨 The ONE restart coordinator (MeshWeaver.Plugins#5055): every retirement that needs a
        // restart states it on this node, and THIS hub dispatches one restart for the batch.
        builder.AddMeshNodes(new MeshNode(PackageRestartCoordinator.NodeType)
        {
            Name = "Package Restart Coordinator",
            Icon = "/static/NodeTypeIcons/box.svg",
            ExcludeFromContext = new HashSet<string> { "search", "create" },
            HubConfiguration = config => config
                .AddDefaultLayoutAreas()
                .AddMeshDataSource(source => source.WithContentType<PackageRestartCoordinatorState>())
                .WithInitialization(PackageRestartCoordinator.Arm),
        });
        builder.AddAutocompleteExcludedTypes(ModuleReloadRequest.NodeType);
        builder.AddAutocompleteExcludedTypes(PackageUninstallRequest.NodeType);
        builder.AddAutocompleteExcludedTypes(PackageRestartCoordinator.NodeType);
        builder.ConfigureServices(services => services.AddSingleton(sp =>
        {
            var contexts = sp.GetService<MeshWeaver.Mesh.ModuleContexts>();
            return new ModuleReloadAgent { LoadedGenerations = () => ModuleActivationStatus.ServedModuleGenerations(contexts) };
        }));
        builder.ConfigureHub(config => AddModuleReloadTypes(config)
            .WithInitialization(hub => hub.ServiceProvider.GetRequiredService<ModuleReloadAgent>().Arm(hub)));
        builder.ConfigureDefaultNodeHub(AddModuleReloadTypes);
        return builder;
    }

    private static MessageHubConfiguration AddModuleReloadTypes(MessageHubConfiguration config) => config
        .WithType<ModuleReloadRequest>(nameof(ModuleReloadRequest))
        .WithType<ModuleReloadItem>(nameof(ModuleReloadItem))
        .WithType<ModuleReloadReplica>(nameof(ModuleReloadReplica))
        .WithType<PackageUninstallRequest>(nameof(PackageUninstallRequest))
        .WithType<PackageUninstallPartition>(nameof(PackageUninstallPartition))
        .WithType<PackageRestartCoordinatorState>(nameof(PackageRestartCoordinatorState))
        .WithType<PackageRestartFact>(nameof(PackageRestartFact))
        .WithType<PackageRestartMember>(nameof(PackageRestartMember))
        .WithType<PackageRestartDispatch>(nameof(PackageRestartDispatch));

    /// <summary>
    /// Registers the instance reboot (<c>Doc/Architecture/InstanceReboot</c>): the request node type —
    /// whose own hub runs <see cref="InstanceRebootExecutor"/> — the per-process
    /// <see cref="InstanceRebootAgent"/> (step 5's verification) and <see cref="RebootWatchdog"/>
    /// armed on the mesh hub, the platform's own verification checks, the <see cref="WedgeSignals"/>
    /// sink components report load/binding faults to, and the content types on every hub that reads a
    /// request. A host binds <see cref="InstanceRebootOptions"/> to change the defaults.
    /// </summary>
    /// <typeparam name="TBuilder">The concrete mesh builder type.</typeparam>
    /// <param name="builder">The mesh builder.</param>
    public static TBuilder AddInstanceReboot<TBuilder>(this TBuilder builder) where TBuilder : MeshBuilder
    {
        builder.AddMeshNodes(new MeshNode(InstanceRebootRequest.NodeType)
        {
            Name = "Instance Reboot",
            Icon = "/static/NodeTypeIcons/box.svg",
            ExcludeFromContext = new HashSet<string> { "search", "create" },
            HubConfiguration = config => config
                .AddDefaultLayoutAreas()
                .AddMeshDataSource(source => source.WithContentType<InstanceRebootRequest>())
                // The request's page renders its keyed outcome in the viewer's language (#7322).
                .AddInstanceRebootViews()
                .WithInitialization(InstanceRebootExecutor.Arm),
        });
        builder.AddAutocompleteExcludedTypes(InstanceRebootRequest.NodeType);
        builder.ConfigureServices(services =>
        {
            services.TryAddSingleton<InstanceRebootOptions>();
            services.TryAddSingleton<WedgeSignals>();
            services.AddSingleton<InstanceRebootAgent>();
            services.AddSingleton<RebootWatchdog>();
            services.AddSingleton<IInstanceRebootCheck, NodeTypeBakeRebootCheck>();
            services.AddSingleton<IInstanceRebootCheck, PendingModuleActivationRebootCheck>();
            services.AddSingleton<IInstanceRebootCheck, ContentTypesRebootCheck>();
            services.AddSingleton<IInstanceRebootCheck, SingletonsResumedRebootCheck>();
            return services;
        });
        builder.ConfigureHub(config => AddInstanceRebootTypes(config)
            .WithInitialization(hub => hub.ServiceProvider.GetRequiredService<InstanceRebootAgent>().Arm(hub))
            .WithInitialization(hub => hub.ServiceProvider.GetRequiredService<RebootWatchdog>().Arm(hub)));
        builder.ConfigureDefaultNodeHub(AddInstanceRebootTypes);
        return builder;
    }

    private static MessageHubConfiguration AddInstanceRebootTypes(MessageHubConfiguration config) => config
        .WithType<InstanceRebootRequest>(nameof(InstanceRebootRequest))
        .WithType<InstanceRebootStep>(nameof(InstanceRebootStep))
        .WithType<InstanceRebootReplica>(nameof(InstanceRebootReplica))
        .WithType<InstanceRebootCheck>(nameof(InstanceRebootCheck));

    private static MeshNode CreateCatalogNodeType() => new(CatalogNodeType)
    {
        Name = "Plugin Catalog",
        Icon = "/static/NodeTypeIcons/box.svg",
        HubConfiguration = config => config.AddPluginCatalogViews(),
    };

    // The auto-registration credential (the instance key this installation received when it
    // registered itself at a registry). Admin-partition nodes; the partition's access control is
    // the gate, and the key itself is enc:-protected at rest when a master key is configured.
    private static MeshNode CreateRegistryCredentialNodeType() => new(PluginRegistryCredentials.NodeType)
    {
        Name = "Plugin Registry Credential",
        IsSatelliteType = false,
        ExcludeFromContext = new HashSet<string> { "search", "create", "content" },
        HubConfiguration = config => config
            .AddMeshDataSource(s => s.WithContentType<PluginRegistryCredential>()),
    };

    // The HMAC key this registry signs short-lived sync access tokens with. Sits beside the registry
    // credential for the same reasons: an Admin-partition secret whose partition access control is
    // the gate, enc:-protected at rest, and never content a user creates. ONE node per registry at a
    // FIXED path — that is what lets two replicas racing to mint it collide and resolve to one key.
    // The control instance's secret-sealing key pair (public half in the clear, private half enc:-protected).
    private static MeshNode CreateSealingKeyNodeType() => new(SecretSealingKeys.NodeType)
    {
        Name = "Secret Sealing Key",
        IsSatelliteType = false,
        ExcludeFromContext = new HashSet<string> { "search", "create", "content" },
        HubConfiguration = config => config
            .AddMeshDataSource(s => s.WithContentType<SecretSealingKey>()),
    };

    private static MeshNode CreateSigningKeyNodeType() => new(SyncTokenSigningKeys.NodeType)
    {
        Name = "Sync Token Signing Key",
        IsSatelliteType = false,
        ExcludeFromContext = new HashSet<string> { "search", "create", "content" },
        HubConfiguration = config => config
            .AddMeshDataSource(s => s.WithContentType<SyncTokenSigningKey>()),
    };

    // What a configured plugin repo carries and what this instance did with it (#833). An
    // Admin-partition record, like the BuildCompletion node it sits beside: it describes modules
    // that may not exist here at all, so it cannot live on any of them. Not pickable content —
    // it is infrastructure a platform admin reads, never something a user creates.
    private static MeshNode CreateModuleDiscoveryNodeType() => new(ModuleDiscovery.NodeType)
    {
        Name = "Module Discovery",
        Icon = "/static/NodeTypeIcons/box.svg",
        IsSatelliteType = false,
        ExcludeFromContext = new HashSet<string> { "create" },
        HubConfiguration = config => config
            .AddDefaultLayoutAreas()
            .AddMeshDataSource(s => s.WithContentType<ModuleDiscovery>()),
    };

    // 🚨 The default-install ledger's own NodeType. Registering the CONTENT type
    // (AddPluginCatalogTypes' WithType<DefaultInstallLedger>) is only half of it: CreateNode
    // validates node.NodeType against the registered NodeType MeshNodes, so without this the
    // ledger write died every boot with "NodeType 'DefaultInstallLedger' is not registered"
    // (memex 2026-08-10, 07:16:45 and 11:46:24). RecordSeeded swallows that as a warning —
    // correctly, since a lost ledger must not fail a boot — so the failure was silent, and the
    // ledger stayed permanently empty. Consequence: SeedLedger() always answered "nothing seeded",
    // so EVERY boot re-ran the FULL default install (upserting every plugin partition root) rather
    // than the intended repair-only pass, and the "a failed package is retried next boot" design
    // could never distinguish a repair from a re-run of work already done.
    // Same trap ApiToken and MeshWeaverInstance hit — the content type is not the node type.
    private static MeshNode CreateDefaultInstallLedgerNodeType() =>
        new(InstanceAutoRegistrationService.LedgerNodeType)
        {
            Name = "Default Install Ledger",
            Icon = "/static/NodeTypeIcons/box.svg",
            // Bookkeeping, not a satellite of anything: it is a single node in the Plugins
            // partition, addressed by a fixed path, exactly like the credential node type.
            IsSatelliteType = false,
            ExcludeFromContext = new HashSet<string> { "search", "create", "content" },
            HubConfiguration = config => config
                .AddMeshDataSource(s => s.WithContentType<DefaultInstallLedger>()),
        };

    // The reconcile ledger (#2888): same shape and same two-half registration as the default-install
    // ledger above — WithType registers the CONTENT type, this registers the NODE type CreateNode
    // validates against; without it the write dies with "NodeType is not registered" and the
    // deferred-reconcile record this exists to keep would be silently lost.
    private static MeshNode CreatePlatformFreezeNodeType() =>
        new(PlatformFreezeReferences.NodeType)
        {
            Name = "Platform Freeze",
            Icon = "/static/NodeTypeIcons/box.svg",
            // Bookkeeping a store files under its operational space, never pickable content.
            IsSatelliteType = false,
            ExcludeFromContext = ImmutableHashSet.Create("search", "create", "content"),
            HubConfiguration = config => config
                .AddMeshDataSource(s => s.WithContentType<PlatformFreezeReference>()),
        };

    private static MeshNode CreateRegistryReconcileLedgerNodeType() =>
        new(RegistryUpdateReconciler.LedgerNodeType)
        {
            Name = "Registry Reconcile Ledger",
            Icon = "/static/NodeTypeIcons/box.svg",
            // Bookkeeping, not a satellite of anything: a single node in the Plugins partition,
            // addressed by a fixed path, exactly like the default-install ledger.
            IsSatelliteType = false,
            ExcludeFromContext = new HashSet<string> { "search", "create", "content" },
            HubConfiguration = config => config
                .AddMeshDataSource(s => s.WithContentType<RegistryReconcileLedger>()),
        };

    // Read-only, world-readable policy for the install-records partition — the same shape every
    // other built-in catalog ships (BuiltInAgentProvider / BuiltInSkillProvider / the model
    // catalog). The records are written exclusively as System (PackageInstaller), so no creator
    // grant is ever minted, and a platform admin's Admin/_Access grant is scoped to the Admin
    // partition — without this policy NO real signed-in principal holds Read on "Plugins", and the
    // installed-state query every catalog surface issues (CatalogLayoutAreas.ObserveInstalled,
    // `path:Plugins scope:children`) is denied for every real principal, platform admins included
    // (#811). PublicRead is safe: PackageManifest carries no secrets. The write caps keep the
    // partition non-writable for every non-System identity (System bypasses the evaluator, so the
    // installer's own record writes are unaffected).
    //
    // 🚨 THIS STATIC NODE IS NOT ENOUGH ON ITS OWN, and that is the whole of #1950. It covers the
    // LIVE evaluator — which reads it happily, so every in-memory test passed — but it has no row
    // anywhere, and Postgres pre-filters partition-scoped queries by public.partition_access, whose
    // rows come from rebuild_user_effective_permissions() folding mesh_nodes for
    // node_type='PartitionAccessPolicy' AND id='_Policy'. So on a PG mesh the partition was
    // invisible to every query for every principal. PackageInstaller.EnsureRecordsPartitionReadable
    // writes the DURABLE twin (at boot and on every install); this stays because it covers the
    // window before that write lands and the hosts with no SQL side at all. Both come from ONE
    // definition below so the two can never drift into disagreeing about the partition's access.
    private static MeshNode CreateInstalledPartitionPolicy() =>
        PackageInstaller.InstalledPartitionPolicy();
}
