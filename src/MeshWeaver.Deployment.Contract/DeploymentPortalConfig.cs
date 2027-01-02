using System.Collections.Immutable;

namespace MeshWeaver.Deployment;

/// <summary>
/// The PURE derivations every renderer of a <see cref="DeploymentContent"/> shares — what the
/// record MEANS as portal configuration, independent of who renders it: the Helm chart (through the
/// in-mesh Hosting module's <c>HelmValues</c>), the Aspire adapter (a local container), and the
/// portal reading its own record. One place, so a Kubernetes pod and an Aspire container receive
/// the same keys for the same record, and a difference between the two is a bug here rather than
/// a drift between two renderers (the record/overlay gate measured 41 silent differences between
/// two renderers of one intent on 2026-09-06 — this type is why there will not be a third).
///
/// <para>Ported verbatim from the in-mesh <c>InstanceSpec</c> and <c>HelmValues</c> on 2026-09-08;
/// the in-mesh code delegates here. Hub-free, allocation-light, unit-testable without a mesh.</para>
/// </summary>
public static class DeploymentPortalConfig
{
    /// <summary>
    /// The portal key the record's <c>operator.maintainerSignsAlone</c> renders. Reserved for the typed
    /// field: an <c>ExtraPortalConfig</c> entry naming it, in any case, is never passed through, so the
    /// flag cannot be switched on behind a record that says false (policy <c>sole-maintainer-approval</c>).
    /// </summary>
    public const string MaintainerSignsAloneKey = "Hosting__Operator__MaintainerSignsAlone";

    /// <summary>The portal key carrying a standing build host channel's platform set — the instance's
    /// claim barrier (<c>Hosting:Builds:Channels:&lt;channel&gt;:PlatformVersion</c>).</summary>
    public static string BuildHostPlatformVersionKey(string channel) => $"Hosting__Builds__Channels__{channel}__PlatformVersion";

    /// <summary>
    /// The portal key that tells the instance how its model settings relate to this record (policy
    /// <c>model-settings-seed-and-ceiling</c>): rendered as <see cref="ModelGovernanceSeedAndCeiling"/>
    /// on a customer-governed record (<see cref="HostingOperatorSpec.CustomerGoverned"/>) whose
    /// <c>ai</c> block names at least one model, and not at all otherwise — an absent key is the
    /// instance's default, where the record's model list IS the instance's. Reserved for the typed
    /// fields: an <c>ExtraPortalConfig</c> entry naming it, in any case, is never passed through, so no
    /// extra can lift a record's ceiling or impose one the record does not declare.
    /// </summary>
    public const string ModelGovernanceKey = "AI__ModelGovernance";

    /// <summary>
    /// The prefix of the record's per-tier seed: <c>AI__Tiers__{tier id}</c> (<c>AI:Tiers:coding</c> to the
    /// portal), one key per tier the record's <c>ai.tiers</c> names, keyed by the instance's tier NODE id
    /// (<see cref="ModelTiers.TierIds"/>). Replaces the retired <c>ModelTier__*</c> rank keys (Plugins#4882).
    /// </summary>
    public const string TierKeyPrefix = "AI__Tiers__";

    /// <summary>
    /// The value of <see cref="ModelGovernanceKey"/> on a customer-governed record: the record SEEDS the
    /// instance's model settings and is their CEILING. The instance's own administrator may narrow
    /// within it (switch a declared model off, choose a declared model per tier) and never exceed it.
    /// </summary>
    public const string ModelGovernanceSeedAndCeiling = "SeedAndCeiling";

    /// <summary>The configuration key prefix the portal reads its catalog wiring from.</summary>
    public const string CatalogSection = "PluginCatalog";

    /// <summary>The configuration key prefix the portal reads its module policy from.</summary>
    public const string ModulesSection = "Modules";

    /// <summary>
    /// The key a record states with that its own <c>Modules:Required</c> entries are the COMPLETE
    /// required set for the instance — see <see cref="DeploymentContent.RequiredModulesAuthoritative"/>.
    /// The reader is <c>MeshWeaver.Mesh.MeshBuilderModuleActivation.RequiredIsAuthoritativeKey</c>;
    /// the string is repeated rather than shared because this assembly deliberately carries ZERO
    /// MeshWeaver references (it ships inside the published Aspire package), and
    /// <c>RequiredModuleAuthorityTest</c> holds the two spellings together.
    /// </summary>
    public const string RequiredIsAuthoritativeKey = $"{ModulesSection}:RequiredIsAuthoritative";

    /// <summary>
    /// The HIGHEST <c>Modules:Required:N</c> index the HELM CHART renders. It names every key
    /// literally (no <c>range</c>, which the key-literal guards cannot see), so the list has a
    /// hand-written ceiling and a slot above it reaches no container IN KUBERNETES.
    ///
    /// <para>🚨 <b>A chart property, not a contract one.</b> The Aspire route has no such ceiling —
    /// it injects whatever <see cref="PortalConfig"/> emits as container environment — so a slot
    /// above this delivers correctly on a laptop and vanishes in the cluster, which is precisely why
    /// it is worth naming rather than a reason to stay quiet. <see cref="ChartModuleSlotProblems"/>
    /// is scoped to the chart for the same reason: a route-neutral "the spec cannot come up" surface
    /// that carried it would be false for an Aspire run.</para>
    ///
    /// <para>🚨 And the consequence is worse than it was. An unrendered slot used to mean "the
    /// image's entry at that index stands", which is merely wrong; under
    /// <see cref="RequiredIsAuthoritativeKey"/> it means the module is NOT REQUIRED AT ALL, because
    /// the claim excludes the image's list. <c>RequiredModuleAuthorityTest</c> holds this number to
    /// the chart's actual block — a constant that drifts from the template is the Memex#128/#131
    /// shape wearing a different hat.</para>
    /// </summary>
    public const int MaxChartRenderedRequiredModuleSlot = 19;

    /// <summary>Conventional suffix of the vault secret holding the main DB connection string.</summary>
    public const string DatabaseSecretSuffix = "db-connection";

    /// <summary>Conventional suffix of the vault secret holding the storage connection string.</summary>
    public const string StorageSecretSuffix = "storage-connection";

    /// <summary>Azure Database for PostgreSQL host suffix appended to a bare server name.</summary>
    public const string AzurePostgresDomain = ".postgres.database.azure.com";

    /// <summary>The in-cluster Postgres service a record without a server name resolves to.</summary>
    public const string InClusterPostgresService = "memex-postgres-service";

    /// <summary>The portal's in-cluster service name (what <c>Mcp:BaseUrl</c> points at in Kubernetes).</summary>
    public const string PortalService = "memex-portal-service";

    /// <summary>Default self-update spacing when the record states none.</summary>
    public const string DefaultMinRollInterval = "01:00:00";

    // ───────────────────────────────── secret NAMES (never values) ─────────────────────────────

    /// <summary>
    /// The Key Vault secret NAME the main database connection string lives under: the record's
    /// explicit <see cref="DeploymentContent.DatabaseConnectionSecret"/>, else the convention
    /// <c>{KeyVaultSecretPrefix}db-connection</c>. Always a name — the VALUE never appears on any
    /// record. Pure.
    /// </summary>
    public static string DatabaseSecretName(DeploymentContent? record) =>
        !string.IsNullOrWhiteSpace(record?.DatabaseConnectionSecret)
            ? record!.DatabaseConnectionSecret!.Trim()
            : (record?.KeyVaultSecretPrefix ?? "").Trim() + DatabaseSecretSuffix;

    /// <summary>
    /// The Key Vault secret NAME the storage connection string lives under, or null when the
    /// record names no <see cref="DeploymentContent.StorageAccount"/>. Pure.
    /// </summary>
    public static string? StorageSecretName(DeploymentContent? record) =>
        string.IsNullOrWhiteSpace(record?.StorageAccount) ? null
        : !string.IsNullOrWhiteSpace(record!.StorageConnectionSecret)
            ? record.StorageConnectionSecret!.Trim()
            : (record.KeyVaultSecretPrefix ?? "").Trim() + StorageSecretSuffix;

    // ───────────────────────────────── database + ports ────────────────────────────────────────

    /// <summary>The StorageClass a database release uses when the record names none — installed once per cluster by the platform.</summary>
    public const string DefaultDatabaseStorageClass = "memex-db-premiumv2";

    /// <summary>The owner role a database release bootstraps when the record names no user.</summary>
    public const string DatabaseReleaseOwner = "memex";

    /// <summary>
    /// The instance's own database release name (<see cref="DeploymentContent.InClusterDatabase"/>),
    /// or null when the record has none: the stated name, else <c>{namespace}-db</c>, else null
    /// (a release with no name and no namespace is a <see cref="SpecProblems"/> entry, never a guess).
    /// </summary>
    public static string? DatabaseRelease(DeploymentContent d) =>
        d.InClusterDatabase is not { } db ? null
        : !string.IsNullOrWhiteSpace(db.Release) ? db.Release!.Trim()
        : !string.IsNullOrWhiteSpace(d.Namespace) ? d.Namespace!.Trim() + "-db"
        : null;

    /// <summary>The database release's instances (primary + standbys), 2 unless stated.</summary>
    public static int DatabaseReleaseInstances(DeploymentContent d) => d.InClusterDatabase?.Instances ?? 2;

    /// <summary>The database release's volume size per instance, <c>32Gi</c> unless stated.</summary>
    public static string DatabaseReleaseSize(DeploymentContent d) =>
        string.IsNullOrWhiteSpace(d.InClusterDatabase?.Size) ? "32Gi" : d.InClusterDatabase!.Size!.Trim();

    /// <summary>The database release's StorageClass, the platform's unless stated.</summary>
    public static string DatabaseReleaseStorageClass(DeploymentContent d) =>
        string.IsNullOrWhiteSpace(d.InClusterDatabase?.StorageClass) ? DefaultDatabaseStorageClass : d.InClusterDatabase!.StorageClass!.Trim();

    /// <summary>
    /// Database host: the instance's own database release's primary Service (<c>{release}-rw</c>),
    /// else the explicit FQDN, else the Azure server's FQDN, else the chart's bundled in-cluster service.
    /// </summary>
    public static string DatabaseHost(DeploymentContent d) =>
        DatabaseRelease(d) is { } release ? release + "-rw"
        : !string.IsNullOrWhiteSpace(d.DatabaseHost) ? d.DatabaseHost!.Trim()
        : !string.IsNullOrWhiteSpace(d.DatabaseServer) ? d.DatabaseServer!.Trim() + AzurePostgresDomain
        : InClusterPostgresService;

    /// <summary>Database port, 5432 unless stated.</summary>
    public static int DatabasePort(DeploymentContent d) => d.DatabasePort ?? 5432;

    /// <summary>Database user: the stated one, else the database release's owner (<c>memex</c>), else <c>postgres</c>.</summary>
    public static string DatabaseUsername(DeploymentContent d) =>
        !string.IsNullOrWhiteSpace(d.DatabaseUsername) ? d.DatabaseUsername!.Trim()
        : d.InClusterDatabase is not null ? DatabaseReleaseOwner
        : "postgres";

    /// <summary>Database name, trimmed ("" when unset).</summary>
    public static string DatabaseName(DeploymentContent d) => (d.Database ?? "").Trim();

    /// <summary>The JDBC string the migration uses — host, port and database, never a credential.</summary>
    public static string JdbcConnectionString(DeploymentContent d) =>
        $"jdbc:postgresql://{DatabaseHost(d)}:{DatabasePort(d)}/{DatabaseName(d)}";

    /// <summary>HTTP port the portal listens on, 8080 unless stated.</summary>
    public static int HttpPort(DeploymentContent d) => d.HttpPort ?? 8080;

    /// <summary>
    /// Orleans clustering: the stated provider, else <c>AdoNet</c> for a multi-pod record
    /// (autoscaling or more than one replica), else <c>Localhost</c>.
    /// </summary>
    public static string OrleansClustering(DeploymentContent d) =>
        !string.IsNullOrWhiteSpace(d.OrleansClustering) ? d.OrleansClustering!.Trim()
        : (d.Autoscaling?.Enabled ?? false) || (d.Replicas ?? 1) > 1 ? "AdoNet"
        : "Localhost";

    // ───────────────────────────────── images ──────────────────────────────────────────────────

    /// <summary>
    /// The tag a render resolves to: the record's pin when it states one, else the caller's
    /// resolved tag, else null — a roll never guesses <c>latest</c>.
    /// </summary>
    public static string? Tag(DeploymentContent d, string? resolvedTag) =>
        !string.IsNullOrWhiteSpace(d.PinnedImageTag) ? d.PinnedImageTag!.Trim()
        : !string.IsNullOrWhiteSpace(resolvedTag) ? resolvedTag!.Trim()
        : null;

    /// <summary>The portal image reference, or null when the record names no repository or no tag resolves.</summary>
    public static string? PortalImage(DeploymentContent d, string? resolvedTag)
    {
        var tag = Tag(d, resolvedTag);
        return string.IsNullOrWhiteSpace(d.ImageRepository) || tag is null
            ? null
            : $"{d.ImageRepository!.Trim()}:{tag}";
    }

    /// <summary>
    /// The migration image paired with the portal's: the explicit
    /// <see cref="DeploymentContent.MigrationImageRepository"/>, else <c>memex-migration</c> beside
    /// the portal repository (<see cref="PairedMigrationRepository"/>, the operator's pairing rule).
    /// Same tag, always — a migration from a different build lands the schema half-applied.
    /// </summary>
    public static string? MigrationImage(DeploymentContent d, string? resolvedTag)
    {
        var tag = Tag(d, resolvedTag);
        if (tag is null) return null;
        var repository = EffectiveMigrationRepository(d);
        return repository is null ? null : $"{repository}:{tag}";
    }

    /// <summary>
    /// The migration repository a record deploys: the explicit
    /// <see cref="DeploymentContent.MigrationImageRepository"/> when its last path segment is
    /// <c>memex-migration</c> AND it is on the portal repository's registry host, else (blank)
    /// <see cref="PairedMigrationRepository"/>. An explicit repository on ANOTHER host also THROWS:
    /// the self-updater has one registry, derived from the portal image. An explicit
    /// repository with ANY other name THROWS: the AKS operator rolls only a <c>memex-migration</c>
    /// repository (<c>hosting-deploy</c>'s <c>migration_image_for</c> ignores another name and
    /// <c>hosting-migrate</c> refuses it), so accepting one would tell the self-updater one
    /// repository while the release runs another, and the next roll is refused. The ONE source for
    /// both <see cref="MigrationImage"/> and <see cref="SelfUpdateMigrationRepository"/>. Pure.
    /// </summary>
    public static string? EffectiveMigrationRepository(DeploymentContent d)
    {
        if (string.IsNullOrWhiteSpace(d.MigrationImageRepository))
            return PairedMigrationRepository(d.ImageRepository);
        var repository = d.MigrationImageRepository!.Trim();
        var name = repository[(repository.LastIndexOf('/') + 1)..];
        if (!string.Equals(name, DefaultSelfUpdateMigrationRepository, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"migrationImageRepository '{repository}' does not name a {DefaultSelfUpdateMigrationRepository} repository. "
                + "The operator rolls only <registry>/<path>/memex-migration (hosting-deploy migration_image_for, hosting-migrate), "
                + "so the self-updater would list one repository while the release runs another. Leave it blank to pair it "
                + "with the portal repository, or name a memex-migration repository.");
        // The self-updater has ONE registry (SelfUpdate__Registry / selfUpdate.registry), derived from
        // the PORTAL repository's host, and lists both repositories there. A migration repository on
        // another host would be deployed from that host and polled on the portal's, so the next roll
        // targets an image that does not exist. Hosts compare as RepositoryHost reads them: equal
        // ignoring case, and a hostless reference matches only another hostless one.
        var portalHost = RepositoryHost(d.ImageRepository);
        var migrationHost = RepositoryHost(repository);
        return string.Equals(portalHost, migrationHost, StringComparison.OrdinalIgnoreCase)
            ? repository
            : throw new InvalidOperationException(
                $"migrationImageRepository '{repository}' is on registry '{migrationHost ?? "(none)"}' but imageRepository "
                + $"'{d.ImageRepository?.Trim()}' is on '{portalHost ?? "(none)"}'. The self-updater lists both repositories on "
                + "the ONE registry derived from the portal image, so it would poll a migration repository the instance never "
                + "deployed. Put the migration repository on the portal's registry, or leave it blank to pair it.");
    }

    /// <summary>The self-updater's portal repository when the image names none (<c>SelfUpdateOptions.PortalRepository</c>).</summary>
    public const string DefaultSelfUpdatePortalRepository = "memex-portal-ai";

    /// <summary>The self-updater's migration repository when the image names none (<c>SelfUpdateOptions.MigrationRepository</c>).</summary>
    public const string DefaultSelfUpdateMigrationRepository = "memex-migration";

    /// <summary>
    /// The repository PATH of an image repository reference — everything after the registry host
    /// (<c>meshweaver.azurecr.io/memex-control</c> → <c>memex-control</c>), or the whole value
    /// when it names no host. Null for a blank reference. Pure.
    /// </summary>
    public static string? RepositoryPath(string? imageRepository)
    {
        var repository = (imageRepository ?? "").Trim();
        if (repository.Length == 0) return null;
        var host = RepositoryHost(repository);
        var path = host is null ? repository : repository[(host.Length + 1)..];
        return path.Length == 0 ? null : path;
    }

    /// <summary>
    /// The registry HOST of an image repository reference (<c>ghcr.io/systemorph/memex-portal-ai</c>
    /// → <c>ghcr.io</c>), or null when it names none. A first segment is a host only when it looks
    /// like one (a dot, a port, or <c>localhost</c>) — the Docker reference grammar's rule;
    /// <c>library/x</c> is a path, not a host. Pure.
    /// </summary>
    public static string? RepositoryHost(string? imageRepository)
    {
        var repository = (imageRepository ?? "").Trim();
        var slash = repository.IndexOf('/');
        if (slash <= 0) return null;
        var first = repository[..slash];
        return first.Contains('.') || first.Contains(':') || first == "localhost" ? first : null;
    }

    /// <summary>The self-updater's registry when the image names none (<c>SelfUpdateOptions.Registry</c>).</summary>
    public const string DefaultSelfUpdateRegistry = "meshweaver.azurecr.io";

    /// <summary>
    /// <c>SelfUpdate__Registry</c> for a record: the host of the repository its pods pull, or null
    /// when it names none or names the image's default. Rendered only under
    /// <see cref="PortalConfigOptions.SelfUpdateRegistryKey"/> (Aspire): under Helm the chart renders
    /// the same key from <c>selfUpdate.registry</c>, which the operator derives from the image host.
    /// Without it an Aspire record on <c>ghcr.io/systemorph/memex-portal-ai</c> renders the repository
    /// PATH alone and the updater lists it on <c>meshweaver.azurecr.io</c>. Pure.
    /// </summary>
    public static string? SelfUpdateRegistry(DeploymentContent d)
    {
        var host = RepositoryHost(d.ImageRepository);
        return host is null || string.Equals(host, DefaultSelfUpdateRegistry, StringComparison.OrdinalIgnoreCase) ? null : host;
    }

    /// <summary>
    /// The bundle registry a record declares (<see cref="DeploymentContent.Bundles"/>), trimmed, or
    /// null when it declares none — the ONE test for "this record fetches bundles", shared by the
    /// pre-warm root below and the Helm renderer's <c>bundles</c> section. Pure.
    /// </summary>
    public static string? BundleRegistry(DeploymentContent d) =>
        string.IsNullOrWhiteSpace(d.Bundles?.Registry) ? null : d.Bundles!.Registry!.Trim();

    /// <summary>
    /// The bundle sources a record declares, trimmed, blanks dropped, in the record's order. Empty
    /// when it declares none. Pure.
    /// </summary>
    public static ImmutableList<string> BundleSources(DeploymentContent d) =>
        (d.Bundles?.Sources ?? ImmutableList<string>.Empty)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToImmutableList();

    /// <summary>
    /// <c>PreWarm__PrebuiltBundleRoot</c> for a record that fetches bundles: its
    /// <see cref="BundlesSpec.Root"/>, else <see cref="BundlesSpec.DefaultRoot"/>; null for a record
    /// that fetches none, so every other record renders as before. The chart's <c>bundles.root</c>
    /// defaults to this key, so the shelf the init container fills and the directory the pre-warm
    /// reads come from one value (MeshWeaver#6825). Pure.
    /// </summary>
    public static string? BundleRoot(DeploymentContent d) =>
        ArtifactStoreBundleRoot(d)
        ?? (BundleRegistry(d) is null ? null
            : string.IsNullOrWhiteSpace(d.Bundles!.Root) ? BundlesSpec.DefaultRoot : d.Bundles.Root!.Trim());

    /// <summary>
    /// The record's artifact-store role, canonical (<see cref="ArtifactStoreSpec.OwnerRole"/> /
    /// <see cref="ArtifactStoreSpec.ConsumerRole"/>), or null when it states none — or one this
    /// contract does not know, which <see cref="ArtifactStoreProblems"/> names. Pure.
    /// </summary>
    public static string? ArtifactStoreRole(DeploymentContent d)
    {
        var role = d.ArtifactStore?.Role?.Trim();
        if (string.IsNullOrEmpty(role)) return null;
        if (string.Equals(role, ArtifactStoreSpec.OwnerRole, StringComparison.OrdinalIgnoreCase)) return ArtifactStoreSpec.OwnerRole;
        if (string.Equals(role, ArtifactStoreSpec.ConsumerRole, StringComparison.OrdinalIgnoreCase)) return ArtifactStoreSpec.ConsumerRole;
        return null;
    }

    /// <summary>
    /// The volume that carries the record's artifact store — the <see cref="DeploymentContent.Volumes"/>
    /// entry <see cref="ArtifactStoreSpec.Volume"/> names — or null when the record takes no part or the
    /// entry is missing. Pure.
    /// </summary>
    public static VolumeClaim? ArtifactStoreVolume(DeploymentContent d)
    {
        if (ArtifactStoreRole(d) is null) return null;
        var name = d.ArtifactStore!.Volume?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        return d.Volumes.FirstOrDefault(v => string.Equals(v.Name?.Trim(), name, StringComparison.Ordinal));
    }

    /// <summary>
    /// <c>&lt;store mount&gt;/{rid}/prebuilt-bundles</c> for a record that takes part in the shared artifact
    /// store, else null — one bundle store per runtime identifier, the placeholder expanded by the portal
    /// at boot to its own (core <c>BundleRootRuntimeIdentifier</c>). Pure.
    /// </summary>
    public static string? ArtifactStoreBundleRoot(DeploymentContent d)
    {
        var mount = ArtifactStoreVolume(d)?.MountPath?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(mount) ? null : $"{mount}/{ArtifactStoreSpec.RuntimeIdentifierPlaceholder}/{ArtifactStoreSpec.BundleDirectory}";
    }

    /// <summary>
    /// <c>&lt;store mount&gt;/{rid}/modules</c> — the shared MODULE tier (increment 3) — for a record that
    /// takes part in the shared artifact store, else null. Rendered as <c>Modules__SharedRoot</c>; the
    /// portal expands the placeholder at boot. Pure.
    /// </summary>
    public static string? ArtifactStoreModuleRoot(DeploymentContent d)
    {
        var mount = ArtifactStoreVolume(d)?.MountPath?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(mount) ? null : $"{mount}/{ArtifactStoreSpec.RuntimeIdentifierPlaceholder}/{ArtifactStoreSpec.ModuleDirectory}";
    }

    /// <summary>
    /// The upstream registry an OWNER replicates its store from (increment 4), trimmed, or null when the
    /// record states none or is not the owner. Pure.
    /// </summary>
    public static string? ArtifactStoreUpstreamRegistry(DeploymentContent d) =>
        ArtifactStoreRole(d) == ArtifactStoreSpec.OwnerRole
        && d.ArtifactStore!.Upstream?.Registry is { } registry && !string.IsNullOrWhiteSpace(registry)
            ? registry.Trim()
            : null;

    /// <summary>The upstream sync's schedule: the stated cron, else <see cref="ArtifactStoreSpec.DefaultLocalBuildSchedule"/>. Pure.</summary>
    public static string ArtifactStoreUpstreamSchedule(DeploymentContent d) =>
        d.ArtifactStore?.Upstream?.Schedule is { } cron && !string.IsNullOrWhiteSpace(cron)
            ? cron.Trim()
            : ArtifactStoreSpec.DefaultLocalBuildSchedule;

    /// <summary>
    /// The sources whose sealed module sets a local-source build compiles against: the declared
    /// <see cref="ArtifactStoreSpec.LocalBuildModuleSources"/>, else the upstream's sources (a client
    /// environment's control builds against what it replicates). Pure.
    /// </summary>
    public static ImmutableList<string> ArtifactStoreLocalBuildModuleSources(DeploymentContent d) =>
        d.ArtifactStore is not { } spec ? ImmutableList<string>.Empty
        : !spec.LocalBuildModuleSources.IsEmpty ? spec.LocalBuildModuleSources.Select(x => x.Trim()).ToImmutableList()
        : spec.Upstream?.Sources.Select(x => x.Trim()).ToImmutableList() ?? ImmutableList<string>.Empty;

    /// <summary>The local-source build's schedule: the stated cron, else <see cref="ArtifactStoreSpec.DefaultLocalBuildSchedule"/>. Pure.</summary>
    public static string ArtifactStoreLocalBuildSchedule(DeploymentContent d) =>
        d.ArtifactStore?.LocalBuildSchedule is { } cron && !string.IsNullOrWhiteSpace(cron)
            ? cron.Trim()
            : ArtifactStoreSpec.DefaultLocalBuildSchedule;

    /// <summary>
    /// A registry name component (<c>[a-z0-9._-]+</c>) — the alphabet a source name must keep, because
    /// the sync addresses <c>&lt;registry&gt;/plugins/&lt;source&gt;</c> and the store names
    /// <c>&lt;identity&gt;/&lt;source&gt;/</c> with it. Pure.
    /// </summary>
    public static bool IsSourceName(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Trim() is { } v && v is not ("." or "..")
        && v.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-');

    /// <summary>
    /// A local source's name: a lowercase DNS label of at most 36 characters, because it also names
    /// the build's CronJob (<c>artifact-build-&lt;source&gt;</c>, which Kubernetes caps at 52). Pure.
    /// </summary>
    public static bool IsLocalSourceName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() is { Length: <= 36 } v
        && v.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
        && v[0] != '-' && v[^1] != '-';

    /// <summary>A Kubernetes object name (DNS-1123 label alphabet, ≤ 253). Pure.</summary>
    private static bool IsObjectName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 253
        && value.Trim().All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')
        && char.IsAsciiLetterOrDigit(value.Trim()[0]) && char.IsAsciiLetterOrDigit(value.Trim()[^1]);

    /// <summary>A registry host (<c>host[:port]</c>, no scheme, no path). Pure.</summary>
    private static bool IsRegistryHost(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Trim().All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':')
        && !value.Contains("://", StringComparison.Ordinal);

    /// <summary>
    /// Why an OWNER's upstream sync (increment 4) or local-source build (increment 5) cannot render a
    /// working job — named at plan time. Called by <see cref="ArtifactStoreProblems"/>. Pure.
    /// </summary>
    private static IEnumerable<string> ArtifactStoreReplicationProblems(DeploymentContent d, string role)
    {
        var spec = d.ArtifactStore!;
        var upstream = spec.Upstream;
        // ANY stated upstream field counts (review of MeshWeaver#7009): an upstream carrying only
        // identities or a schedule is a replication somebody asked for, and must be validated as one —
        // never left to render nothing in silence.
        var statesUpstream = upstream is not null
            && (!string.IsNullOrWhiteSpace(upstream.Registry) || !upstream.Sources.IsEmpty
                || !string.IsNullOrWhiteSpace(upstream.PullSecret) || !upstream.Identities.IsEmpty
                || !string.IsNullOrWhiteSpace(upstream.Schedule));
        if (role != ArtifactStoreSpec.OwnerRole)
        {
            if (statesUpstream)
                yield return "the artifact-store CONSUMER states upstream — only the OWNER (the environment's control) replicates from an upstream; a consumer reads its owner's store";
            if (!spec.LocalSources.IsEmpty || !spec.LocalBuildModuleSources.IsEmpty)
                yield return "the artifact-store CONSUMER states localSources — local sources are built by the environment's control, the store's OWNER";
            yield break;
        }
        var upstreamSources = ImmutableHashSet<string>.Empty;
        if (statesUpstream)
        {
            if (!IsRegistryHost(upstream!.Registry))
                yield return $"artifactStore.upstream.registry '{upstream.Registry}' is not a registry host (host[:port], no scheme, no path)";
            if (upstream.Sources.IsEmpty)
                yield return "artifactStore.upstream states no sources — name the publications to replicate (e.g. plugins)";
            foreach (var bad in upstream.Sources.Where(x => !IsSourceName(x)))
                yield return $"artifactStore.upstream.sources entry '{bad}' is not a registry name component ([a-z0-9._-])";
            if (!IsObjectName(upstream.PullSecret))
                yield return "artifactStore.upstream.pullSecret names no Secret — the sync pulls with this environment's own credential, referenced by Secret name";
            foreach (var bad in upstream.Identities.Where(x => string.IsNullOrWhiteSpace(x) || !x.Trim().All(char.IsAsciiLetterOrDigit)))
                yield return $"artifactStore.upstream.identities entry '{bad}' is not a framework identity (letters and digits only)";
            upstreamSources = upstream.Sources.Where(IsSourceName).Select(x => x.Trim()).ToImmutableHashSet();
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var local in spec.LocalSources)
        {
            if (!IsLocalSourceName(local.Source))
            {
                yield return $"artifactStore.localSources entry '{local.Source}' is not a lowercase DNS label of at most 36 characters — it names the build's CronJob (artifact-build-<source>, within the 52-character limit) as well as the publication";
                continue;
            }
            var name = local.Source!.Trim();
            if (!seen.Add(name))
                yield return $"artifactStore.localSources names '{name}' twice — one source, one producer";
            if (upstreamSources.Contains(name))
                yield return $"artifactStore.localSources names '{name}', which upstream also replicates — a local build would race the sync on one prefix; a local source must carry its own name";
            if (string.IsNullOrWhiteSpace(local.Repository)
                || !local.Repository.Trim().StartsWith("https://", StringComparison.Ordinal)
                || local.Repository.Trim().Any(char.IsWhiteSpace))
                yield return $"artifactStore.localSources '{name}' states no https repository URL";
            if (!string.IsNullOrWhiteSpace(local.Ref)
                && !local.Ref.Trim().All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/'))
                yield return $"artifactStore.localSources '{name}' ref '{local.Ref}' is not a branch or tag name";
            if (!string.IsNullOrWhiteSpace(local.CredentialSecret) && !IsObjectName(local.CredentialSecret))
                yield return $"artifactStore.localSources '{name}' credentialSecret '{local.CredentialSecret}' is not a Secret name";
        }
        foreach (var bad in spec.LocalBuildModuleSources.Where(x => !IsSourceName(x)))
            yield return $"artifactStore.localBuildModuleSources entry '{bad}' is not a registry name component ([a-z0-9._-])";
        if (spec.LocalSources.IsEmpty && !spec.LocalBuildModuleSources.IsEmpty)
            yield return "artifactStore.localBuildModuleSources is set but no localSources — it names the module sets a local build compiles against, and nothing is built";
        if (!spec.LocalSources.IsEmpty
            && (string.IsNullOrWhiteSpace(spec.TesterImageRepository)
                || spec.TesterImageRepository.Trim().Any(char.IsWhiteSpace)
                || spec.TesterImageRepository.Contains('@')
                || spec.TesterImageRepository.Trim()[(spec.TesterImageRepository.Trim().LastIndexOf('/') + 1)..].Contains(':')))
            yield return "artifactStore.localSources is set but testerImageRepository is not an image repository (no tag, no digest) — the build compiles with the platform's tester at the portal's tag";
    }

    /// <summary>
    /// Why a volume's <see cref="VolumeClaim.ReadOnly"/> cannot be honoured: the chart mounts <c>data</c>,
    /// <c>users</c> and <c>dumps</c> at its own fixed paths, outside the generic persistence mount that
    /// renders <c>readOnly</c>, so on those three the flag would be silently writable under Helm while
    /// Aspire mounts it read-only. Refused by name instead. Empty when no such volume is declared. Pure.
    /// </summary>
    public static ImmutableList<string> ReadOnlyVolumeProblems(DeploymentContent d) =>
        d.Volumes
            .Where(v => v is { ReadOnly: true } && v.Name?.Trim() is "data" or "users" or "dumps")
            .Select(v => $"volume '{v.Name.Trim()}' is declared readOnly, but the chart mounts data, users and dumps at fixed paths that are always writable — readOnly is honoured only on the other volumes (persistence.<name>.readOnly)")
            .ToImmutableList();

    /// <summary>
    /// Why the record's <c>artifactStore</c> block cannot render a working store — named at plan time,
    /// in the record's own words, rather than as a pod that reads nothing or a portal that can write a
    /// store it does not own. Empty when the block is absent or sound. Pure.
    /// </summary>
    public static ImmutableList<string> ArtifactStoreProblems(DeploymentContent d)
    {
        var spec = d.ArtifactStore;
        if (spec is null || (string.IsNullOrWhiteSpace(spec.Role) && string.IsNullOrWhiteSpace(spec.Volume)))
            return ImmutableList<string>.Empty;
        var problems = ImmutableList.CreateBuilder<string>();
        var role = ArtifactStoreRole(d);
        if (role is null)
        {
            problems.Add($"artifactStore.role '{spec.Role}' is neither {ArtifactStoreSpec.OwnerRole} (the control instance) nor {ArtifactStoreSpec.ConsumerRole} (every other instance)");
            return problems.ToImmutable();
        }
        var volume = ArtifactStoreVolume(d);
        if (volume is null)
        {
            problems.Add($"artifactStore.volume '{spec.Volume}' names no entry of volumes — the store must be one of the record's declared volumes");
            return problems.ToImmutable();
        }
        if (string.IsNullOrWhiteSpace(volume.ClaimName))
            problems.Add($"the artifact-store volume '{volume.Name}' names no claimName — it would render no volume at all");
        if (string.IsNullOrWhiteSpace(volume.MountPath) || !volume.MountPath!.Trim().StartsWith('/'))
            problems.Add($"the artifact-store volume '{volume.Name}' states no absolute mountPath — the bundle root renders under it");
        else if (volume.MountPath.Trim().TrimEnd('/') is "/data" or "")
            problems.Add($"the artifact-store volume '{volume.Name}' is mounted at /data — the store is its own share beside the instance's data volume, never the data volume itself");
        if (volume.Name.Trim() is "data" or "users" or "dumps")
            problems.Add($"the artifact-store volume is named '{volume.Name.Trim()}' — data, users and dumps are mounted at the chart's own fixed paths and skipped by the generic mount, so the store would not be at its mountPath; give it a dedicated name (e.g. artifacts)");
        if (BundleRegistry(d) is not null)
            problems.Add("the record declares both bundles.registry and artifactStore — one bundle root, one source: a consumer of the shared store reads it, it does not also fetch from a registry");
        if (role == ArtifactStoreSpec.OwnerRole)
        {
            if (volume.ReadOnly)
                problems.Add($"the artifact-store OWNER mounts '{volume.Name}' read-only — the owner creates, resizes and prunes the store, so it mounts it writable");
            if (!string.IsNullOrWhiteSpace(spec.SourceNamespace) || !string.IsNullOrWhiteSpace(spec.SourceClaim))
                problems.Add("the artifact-store OWNER states sourceNamespace/sourceClaim — those name the owner's claim for a CONSUMER; drop them");
        }
        else
        {
            if (!volume.ReadOnly)
                problems.Add($"the artifact-store CONSUMER mounts '{volume.Name}' writable — set readOnly: true; the store has one owner and one producer, and a portal that can write it is a second writer nobody sweeps");
            if (volume.Create)
                problems.Add($"the artifact-store CONSUMER sets create: true on '{volume.Name}' — a consumer's claim is the static read-only binding of the owner's share (hosting-artifact-store-bind), never a new empty volume");
            if (string.IsNullOrWhiteSpace(spec.SourceNamespace) || string.IsNullOrWhiteSpace(spec.SourceClaim))
                problems.Add("the artifact-store CONSUMER states no sourceNamespace and sourceClaim — the binding reads the OWNER's share from that claim");
        }
        problems.AddRange(ArtifactStoreReplicationProblems(d, role));
        return problems.ToImmutable();
    }

    /// <summary>
    /// <c>SelfUpdate__PortalRepository</c> for a record: the repository its pods pull
    /// (<see cref="DeploymentContent.ImageRepository"/>), or null when that IS the image's default —
    /// so a record on <c>memex-portal-ai</c> renders exactly as before. Pure.
    /// </summary>
    public static string? SelfUpdatePortalRepository(DeploymentContent d)
    {
        var path = RepositoryPath(d.ImageRepository);
        return path is null || string.Equals(path, DefaultSelfUpdatePortalRepository, StringComparison.Ordinal) ? null : path;
    }

    /// <summary>
    /// <c>SelfUpdate__MigrationRepository</c> for a record: the path of the migration repository the
    /// instance actually deploys, or null when that IS the image's default. The explicit
    /// <see cref="DeploymentContent.MigrationImageRepository"/> wins; a blank one is DERIVED the way
    /// the operator pairs it (<c>hosting-deploy</c>'s <c>migration_image_for</c>): <c>memex-migration</c>
    /// in the portal repository's own directory. So <c>ghcr.io/systemorph/memex-portal-ai</c> deploys
    /// <c>ghcr.io/systemorph/memex-migration</c> and renders <c>systemorph/memex-migration</c> here —
    /// falling back to the bare default instead would make the updater roll to
    /// <c>ghcr.io/memex-migration:&lt;tag&gt;</c>, a repository the instance never deployed. Pure.
    /// </summary>
    public static string? SelfUpdateMigrationRepository(DeploymentContent d)
    {
        var path = RepositoryPath(EffectiveMigrationRepository(d));
        return path is null || string.Equals(path, DefaultSelfUpdateMigrationRepository, StringComparison.Ordinal) ? null : path;
    }

    /// <summary>
    /// <c>memex-migration</c> beside a portal repository (<c>ghcr.io/systemorph/memex-portal-ai</c> →
    /// <c>ghcr.io/systemorph/memex-migration</c>, <c>meshweaver.azurecr.io/memex-control</c> →
    /// <c>meshweaver.azurecr.io/memex-migration</c>, bare <c>memex-control</c> →
    /// <c>memex-migration</c>) — the operator's pairing rule (<c>hosting-deploy</c>'s
    /// <c>migration_image_for</c>), never a substring replace (which leaves <c>memex-control</c>
    /// naming the portal itself). The ONE derivation behind both <see cref="MigrationImage"/> and
    /// <see cref="SelfUpdateMigrationRepository"/>, so the image Aspire deploys and the repository
    /// the self-updater lists cannot disagree. Null for a blank portal repository. Pure.
    /// </summary>
    public static string? PairedMigrationRepository(string? portalRepository)
    {
        var portal = (portalRepository ?? "").Trim();
        if (portal.Length == 0) return null;
        var slash = portal.LastIndexOf('/');
        return slash < 0 ? DefaultSelfUpdateMigrationRepository : $"{portal[..slash]}/{DefaultSelfUpdateMigrationRepository}";
    }

    // ───────────────────────────────── modules ─────────────────────────────────────────────────

    /// <summary>
    /// The <c>Modules:Required:N</c> entries for a record's boot modules — trimmed, <c>.dll</c>
    /// appended when the author wrote the bare assembly name, deduplicated case-insensitively,
    /// order preserved.
    ///
    /// <para>🚨 <b>These entries override the image's own list BY INDEX, and an indexed override
    /// replaces only the entries it NAMES.</b> The tail of a longer list stays exactly where it
    /// was, so this list is NOT the complete required set on its own (#4476): a list shorter than
    /// the image's leaves the image's remaining entries required, and an EMPTY list renders nothing
    /// at all, so the image's list stands in full — emptying a record's
    /// <see cref="DeploymentContent.RequiredModules"/> does not relax the requirement, it restores
    /// it. Neither this renderer nor the record can know how long the image's list is; the image
    /// ships from another repository and has already grown from seven entries to nine underneath a
    /// record that picked "the first free slot".</para>
    ///
    /// <para>A record says "these and only these" with
    /// <see cref="DeploymentContent.RequiredModulesAuthoritative"/>, which renders
    /// <see cref="RequiredIsAuthoritativeKey"/> beside the entries. That is a SCALAR key, so it
    /// cannot be index-merged away, and it is what makes the empty list mean "require nothing".</para>
    /// </summary>
    public static ImmutableList<string> ModuleEntries(IEnumerable<string>? requiredModules)
    {
        var names = (requiredModules ?? Enumerable.Empty<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(WithDllSuffix)
            .ToArray();
        var entries = ImmutableList.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var name in names)
            if (seen.Add(name))
                entries.Add($"{ModulesSection}:Required:{index++}={name}");
        return entries.ToImmutable();
    }

    /// <summary>
    /// The boot-module slots: the contiguous <see cref="ModuleEntries"/> first, then the record's
    /// explicit <see cref="DeploymentContent.RequiredModuleSlots"/> where no contiguous entry took
    /// the slot. Sorted by slot.
    /// </summary>
    public static ImmutableSortedDictionary<int, string> ModuleSlots(DeploymentContent d)
    {
        var builder = ImmutableSortedDictionary.CreateBuilder<int, string>();
        var contiguous = ModuleEntries(d.RequiredModules);
        for (var i = 0; i < contiguous.Count; i++)
            builder[i] = contiguous[i][(contiguous[i].IndexOf('=') + 1)..];
        foreach (var (slot, assembly) in d.RequiredModuleSlots)
        {
            if (builder.ContainsKey(slot) || string.IsNullOrWhiteSpace(assembly))
                continue;
            builder[slot] = WithDllSuffix(assembly);
        }
        return builder.ToImmutable();
    }

    // ───────────────────────────────── plugin catalog wiring ───────────────────────────────────

    /// <summary>
    /// The mounts that are actually usable, with their problems collected. A half-configured mount
    /// is REPORTED rather than dropped — dropping it is how an instance comes up empty with nothing
    /// anywhere saying why. Pure.
    /// </summary>
    public static (ImmutableList<PluginRepoMount> Usable, ImmutableList<string> Problems) Validate(
        IEnumerable<PluginRepoMount>? mounts)
    {
        var usable = ImmutableList.CreateBuilder<PluginRepoMount>();
        var problems = ImmutableList.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokenKeys = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        var lineRefKeys = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mount in mounts ?? Enumerable.Empty<PluginRepoMount>())
        {
            if (mount is null)
                continue;
            if (mount.Problem() is { } problem)
            {
                problems.Add(problem);
                continue;
            }
            if (!seen.Add(mount.NormalizedName))
            {
                problems.Add($"plugin mount '{mount.NormalizedName}' is declared twice");
                continue;
            }
            // Two source names may differ and still key their token identically (`a-b` and `a_b`
            // are both `a_b`): one repository would then be handed the other's vault token. The
            // second is refused by name; nothing is rendered for it.
            if (mount.SourceTokenConfigKey is { } tokenKey)
            {
                if (tokenKeys.TryGetValue(tokenKey, out var holder))
                {
                    problems.Add(
                        $"plugin mount '{mount.NormalizedName}' keys its token as '{tokenKey}', which mount "
                        + $"'{holder}' already uses — rename one so each source's token has its own key");
                    seen.Remove(mount.NormalizedName);
                    continue;
                }
                tokenKeys[tokenKey] = mount.NormalizedName;
            }
            // The same rule for the name-keyed per-line refs (PluginCatalog:LineRefs:{segment}): two
            // sources keyed alike would read each other's line refs, so the second is refused.
            if (mount.NormalizedLineRefs.Count > 0)
            {
                if (lineRefKeys.TryGetValue(mount.KeySegment, out var lineHolder))
                {
                    problems.Add(
                        $"plugin mount '{mount.NormalizedName}' keys its lineRefs as '{mount.KeySegment}', which mount "
                        + $"'{lineHolder}' already uses — rename one so each source's line refs have their own key");
                    seen.Remove(mount.NormalizedName);
                    continue;
                }
                lineRefKeys[mount.KeySegment] = mount.NormalizedName;
            }
            usable.Add(mount);
        }
        return (usable.ToImmutable(), problems.ToImmutable());
    }

    /// <summary>
    /// The flat <c>Key=Value</c> catalog configuration a new instance is deployed with — consumer
    /// mounts as <c>PluginCatalog:Registries:N:*</c>, registry sources as
    /// <c>PluginCatalog:Sources:N:*</c>, the pre-install seed as <c>PluginCatalog:InstallByDefault:N</c>.
    /// Deterministic and ordered.
    /// </summary>
    public static ImmutableList<string> ConfigurationEntries(
        IEnumerable<PluginRepoMount>? mounts, IEnumerable<string>? preInstall)
    {
        var (usable, _) = Validate(mounts);
        var entries = ImmutableList.CreateBuilder<string>();
        var consumers = usable.Where(m => !m.IsRegistrySource).ToArray();
        for (var i = 0; i < consumers.Length; i++)
        {
            entries.Add($"{CatalogSection}:Registries:{i}:Name={consumers[i].NormalizedName}");
            entries.Add($"{CatalogSection}:Registries:{i}:Url={consumers[i].NormalizedUrl}");
        }
        entries.AddRange(RegistryAliasEntries(consumers));
        var sources = usable.Where(m => m.IsRegistrySource).ToArray();
        for (var i = 0; i < sources.Length; i++)
        {
            entries.Add($"{CatalogSection}:Sources:{i}:Name={sources[i].NormalizedName}");
            entries.Add($"{CatalogSection}:Sources:{i}:RepoPath={sources[i].NormalizedUrl}");
            entries.Add($"{CatalogSection}:Sources:{i}:Ref={sources[i].EffectiveRef}");
            // The source's OWN credential, by reference: the configuration key its token lands in
            // (the value comes from the vault — SourceCredentialSecrets), or the account whose
            // App installation reads it. Neither stated → neither key, and the source is read
            // with the instance's own installation exactly as before.
            if (sources[i].SourceTokenConfigKey is { } tokenKey)
                entries.Add($"{CatalogSection}:Sources:{i}:TokenKey={tokenKey}");
            if (sources[i].NormalizedInstallationOwner is { } owner)
                entries.Add($"{CatalogSection}:Sources:{i}:InstallationOwner={owner}");
        }
        entries.AddRange(LineRefEntries(sources));
        var patterns = InstallPatterns(mounts, preInstall);
        for (var i = 0; i < patterns.Count; i++)
            entries.Add($"{CatalogSection}:InstallByDefault:{i}={patterns[i]}");
        return entries.ToImmutable();
    }

    /// <summary>
    /// The configuration section the per-line refs of the registry's git sources render into,
    /// NAME-keyed (<c>PluginCatalog:LineRefs:{source key segment}:{major}={ref}</c>) so the Helm route,
    /// whose <c>Sources:N</c> list the chart renders, and the boot/Aspire route, which renders it here,
    /// cannot disagree about which index a line ref belongs to (policy <c>major-lines-run-separately</c>).
    /// </summary>
    public const string LineRefsSection = CatalogSection + ":LineRefs";

    /// <summary>
    /// The per-line ref entries of the usable registry-source mounts (<see cref="PluginRepoMount.LineRefs"/>),
    /// in source then line order. Empty when no source declares any — so a record without them renders
    /// exactly what it rendered before. Pure.
    /// </summary>
    /// <param name="mounts">The deployment's plugin mounts.</param>
    /// <returns>Flat <c>Key=Value</c> entries.</returns>
    public static ImmutableList<string> LineRefEntries(IEnumerable<PluginRepoMount>? mounts)
    {
        var entries = ImmutableList.CreateBuilder<string>();
        foreach (var source in (mounts ?? Enumerable.Empty<PluginRepoMount>()).Where(m => m is { IsRegistrySource: true }))
            foreach (var (line, lineRef) in source.NormalizedLineRefs)
                entries.Add($"{LineRefsSection}:{source.KeySegment}:{line}={lineRef}");
        return entries.ToImmutable();
    }

    /// <summary>
    /// The vault objects the git sources' own tokens are delivered from, as secret mappings: one
    /// per usable registry-source mount naming a <see cref="PluginRepoMount.SecretName"/> — the
    /// vault object, landing as the environment key
    /// (<see cref="PluginRepoMount.SourceTokenEnvKey"/>) the portal reads through
    /// <c>PluginCatalog:Sources:N:TokenKey</c>. A renderer adds these to the record's declared
    /// vault secrets, so naming the secret ON THE MOUNT is the whole declaration: the record never
    /// repeats it under <c>keyVaultSecrets</c>, and the two can never disagree. Names only. Pure.
    /// </summary>
    public static ImmutableList<KeyVaultSecretRef> SourceCredentialSecrets(IEnumerable<PluginRepoMount>? mounts)
    {
        var (usable, _) = Validate(mounts);
        return usable
            .Where(m => m.SourceTokenEnvKey is not null)
            .Select(m => new KeyVaultSecretRef { Key = m.SourceTokenEnvKey!, VaultSecret = m.NormalizedSecretName })
            .ToImmutableList();
    }

    /// <summary>
    /// The <c>InstallByDefault</c> patterns for the declared pre-installs — an unqualified id is
    /// qualified against every usable mount (the catalog fails closed on a bare id); an id that
    /// already carries a source passes through untouched.
    /// </summary>
    public static ImmutableList<string> InstallPatterns(
        IEnumerable<PluginRepoMount>? mounts, IEnumerable<string>? preInstall)
    {
        var ids = (preInstall ?? Enumerable.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToArray();
        if (ids.Length == 0)
            return ImmutableList<string>.Empty;
        var (usable, _) = Validate(mounts);
        var sourceNames = usable.Select(m => m.NormalizedName).ToArray();
        var patterns = ImmutableList.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            if (id.Contains('/') || sourceNames.Length == 0)
            {
                if (seen.Add(id)) patterns.Add(id);
                continue;
            }
            foreach (var source in sourceNames)
            {
                var pattern = $"{source}/{id}";
                if (seen.Add(pattern)) patterns.Add(pattern);
            }
        }
        return patterns.ToImmutable();
    }

    /// <summary>
    /// The registration-seed grants a record declares (<see cref="DeploymentContent.DefaultGrants"/>),
    /// trimmed, blanks dropped, duplicates kept once, in declared order — the ONE normalisation every
    /// renderer uses, so the Helm values, the boot file and the Aspire keys of a record cannot disagree.
    /// Two entries are duplicates only when they GRANT the same thing (<see cref="GrantIdentity"/>): the
    /// source and the plan compare case-insensitively, the package id ordinally, as the grant matches
    /// (<c>PluginGrantEntry.Matches</c>) — so <c>Plugins/Foo</c> and <c>Plugins/foo</c> are two grants
    /// and both are kept (issue #6744). Empty for none. Pure.
    /// </summary>
    public static ImmutableList<string> DefaultGrantPatterns(IEnumerable<string>? grants)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return (grants ?? Enumerable.Empty<string>())
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim())
            .Where(g => seen.Add(GrantIdentity(g)))
            .ToImmutableList();
    }

    /// <summary>
    /// The registration-seed grants a record renders: <see cref="DefaultGrantPatterns"/> of its
    /// <see cref="DeploymentContent.DefaultGrants"/> for a plugin REGISTRY, and NONE for any other record —
    /// a consumer registers AT a registry and never seeds grants, so rendering its list would only be
    /// inert, misleading configuration (issue #6744). Every renderer reads the record through this.
    /// </summary>
    public static ImmutableList<string> RegistrySeedPatterns(DeploymentContent? record) =>
        record is { IsPluginRegistry: true }
            ? DefaultGrantPatterns(record.DefaultGrants)
            : ImmutableList<string>.Empty;

    /// <summary>
    /// What a <c>Source/Package[@plan]</c> grant grants, as a comparable key: the source and the plan
    /// upper-cased invariantly, the package id as written, and a bare source read as <c>Source/*</c>.
    /// </summary>
    private static string GrantIdentity(string pattern)
    {
        var at = pattern.LastIndexOf('@');
        var plan = at < 0 ? "" : pattern[(at + 1)..].Trim().ToUpperInvariant();
        var body = at < 0 ? pattern : pattern[..at].Trim();
        var slash = body.IndexOf('/');
        var source = (slash < 0 ? body : body[..slash]).Trim().ToUpperInvariant();
        var package = slash < 0 ? "*" : body[(slash + 1)..].Trim();
        return $"{source}/{package}@{plan}";
    }

    /// <summary>
    /// The flat <c>PluginCatalog:DefaultGrants:N=pattern</c> entries for the declared grants
    /// (<see cref="DefaultGrantPatterns"/>). Empty for none — nothing renders, so the portal's
    /// default (no seed) stands. Pure.
    /// </summary>
    public static ImmutableList<string> DefaultGrantEntries(IEnumerable<string>? grants) =>
        Entries(DefaultGrantPatterns(grants));

    /// <summary>
    /// The flat <c>PluginCatalog:DefaultGrants:N=pattern</c> entries a RECORD renders
    /// (<see cref="RegistrySeedPatterns"/>) — none for a record that is not a
    /// plugin registry. Pure.
    /// </summary>
    public static ImmutableList<string> RegistrySeedEntries(DeploymentContent? record) =>
        Entries(RegistrySeedPatterns(record));

    private static ImmutableList<string> Entries(ImmutableList<string> patterns) =>
        patterns.Select((g, i) => $"{CatalogSection}:DefaultGrants:{i}={g}").ToImmutableList();

    /// <summary>
    /// The single-registry URL a record declares (<see cref="DeploymentContent.RegistryUrl"/>),
    /// trimmed and without a trailing slash — the same rule as <see cref="PluginRepoMount.NormalizedUrl"/>
    /// and the ONE normalisation every renderer uses. Null for a blank or absent value. Pure.
    /// </summary>
    public static string? NormalizedRegistryUrl(string? url)
    {
        var u = (url ?? "").Trim().TrimEnd('/');
        return u.Length == 0 ? null : u;
    }

    /// <summary>
    /// The flat <c>PluginCatalog:RegistryUrl=url</c> entry for the declared registry URL
    /// (<see cref="NormalizedRegistryUrl"/>). Empty for none — nothing renders, so the portal's
    /// default (no single registry) stands. Pure.
    /// </summary>
    public static ImmutableList<string> RegistryUrlEntries(string? url) => RegistryUrlEntries(url, null);

    /// <summary>
    /// The flat <c>PluginCatalog:RegistryUrl=url</c> entry plus one
    /// <c>PluginCatalog:RegistryUrlAliases:N=alias</c> per declared alias of that registry
    /// (<see cref="PluginRepoMount.NormalizeAliases"/>). Aliases render only beside a stated URL — an
    /// alias of no registry names nothing. Empty for no URL. Pure.
    /// </summary>
    /// <param name="url">The declared single-registry URL.</param>
    /// <param name="aliases">That registry's other public URLs.</param>
    /// <returns>Flat <c>Key=Value</c> entries.</returns>
    public static ImmutableList<string> RegistryUrlEntries(string? url, IEnumerable<string>? aliases)
    {
        if (NormalizedRegistryUrl(url) is not { } u)
            return ImmutableList<string>.Empty;
        return ImmutableList.Create($"{CatalogSection}:RegistryUrl={u}")
            .AddRange(PluginRepoMount.NormalizeAliases(aliases, u)
                .Select((a, i) => $"{CatalogSection}:RegistryUrlAliases:{i}={a}"));
    }

    /// <summary>
    /// The <c>PluginCatalog:Registries:N:Aliases:M=alias</c> entries of the consumer mounts, N being
    /// the mount's index among the USABLE consumer mounts (<see cref="Validate"/>) — the same index
    /// <see cref="ConfigurationEntries"/> gives its <c>Name</c>/<c>Url</c> and the chart's registries
    /// list is built in. Empty when no consumer declares any, so a record without aliases renders
    /// exactly what it rendered before. Pure.
    /// </summary>
    /// <param name="mounts">The deployment's plugin mounts.</param>
    /// <returns>Flat <c>Key=Value</c> entries.</returns>
    public static ImmutableList<string> RegistryAliasEntries(IEnumerable<PluginRepoMount>? mounts)
    {
        var (usable, _) = Validate(mounts);
        var consumers = usable.Where(m => !m.IsRegistrySource).ToArray();
        var entries = ImmutableList.CreateBuilder<string>();
        for (var i = 0; i < consumers.Length; i++)
        {
            var aliases = consumers[i].NormalizedAliases;
            for (var j = 0; j < aliases.Count; j++)
                entries.Add($"{CatalogSection}:Registries:{i}:Aliases:{j}={aliases[j]}");
        }
        return entries.ToImmutable();
    }

    /// <summary>
    /// The <c>PluginCatalog:HomeUrlAliases:N=alias</c> entries a RECORD renders — the plugin
    /// registry's other public URLs (<see cref="DeploymentContent.HomeUrlAliases"/>), carried on its
    /// module-published wake-ups — and NONE for a record that is not a plugin registry, whose list
    /// would be inert configuration. Pure.
    /// </summary>
    /// <param name="record">The deployment record.</param>
    /// <returns>Flat <c>Key=Value</c> entries.</returns>
    public static ImmutableList<string> HomeUrlAliasEntries(DeploymentContent? record) =>
        record is { IsPluginRegistry: true }
            ? PluginRepoMount.NormalizeAliases(record.HomeUrlAliases, null)
                .Select((a, i) => $"{CatalogSection}:HomeUrlAliases:{i}={a}")
                .ToImmutableList()
            : ImmutableList<string>.Empty;

    /// <summary>
    /// The FULL flat configuration a new instance is born with: the catalog wiring plus the
    /// module policy — one deterministic list, so "what will this instance boot with" is
    /// answerable from the record alone.
    /// </summary>
    public static ImmutableList<string> BootConfigurationEntries(DeploymentContent? record)
    {
        var entries = ConfigurationEntries(record?.PluginRepos, record?.PreInstall);
        if (record is null)
            return entries;

        // The registration seed a REGISTRY hands every new instance (Memex#116) — declared on the
        // record, so the boot file carries it exactly as the Helm values and the Aspire keys do.
        entries = entries.AddRange(RegistrySeedEntries(record));

        // The single-registry URL (Memex#116) — likewise declared on the record, never only an overlay —
        // with that registry's other public names, and a registry's own other names.
        entries = entries.AddRange(RegistryUrlEntries(record.RegistryUrl, record.RegistryUrlAliases));
        entries = entries.AddRange(HomeUrlAliasEntries(record));

        // 🚨 ModuleSlots, NOT ModuleEntries: the same slots PortalConfig emits. This route used to
        // render the contiguous list alone and drop every explicit RequiredModuleSlots entry, so
        // the two renderers of ONE record described different required sets — the drift this type
        // exists to make impossible. Harmless while both were read as a by-index OVERLAY; with the
        // claim beside them the two routes would state two different COMPLETE sets, and the one
        // that dropped a slot would say a module is not required at all.
        foreach (var (slot, assembly) in ModuleSlots(record))
            entries = entries.Add($"{ModulesSection}:Required:{slot}={assembly}");

        // The authority claim rides with the entries it qualifies, on BOTH routes — an entry list
        // delivered without it reads as a by-index overlay, which is what it was before #4476.
        return record.RequiredModulesAuthoritative
            ? entries.Add($"{RequiredIsAuthoritativeKey}=true")
            : entries;
    }

    /// <summary>
    /// The required-module slots this record declares that the HELM CHART does not render — a slot
    /// above <see cref="MaxChartRenderedRequiredModuleSlot"/> or below 0, neither of which its
    /// literal-key block carries. Empty when every slot is inside the block.
    ///
    /// <para>🚨 <b>Scoped to the chart on purpose, and NOT folded into
    /// <see cref="SpecProblems(IEnumerable{PluginRepoMount}, IEnumerable{string})"/>.</b> The Aspire
    /// route injects whatever <see cref="PortalConfig"/> emits, ceiling and all, so it delivers such
    /// a slot correctly — a route-neutral "why the spec cannot come up" answer that named it would
    /// be false for an Aspire run. A Helm renderer asks this ALONGSIDE the spec problems; anything
    /// else must not.</para>
    ///
    /// <para>Reported rather than dropped, for the same reason <see cref="Validate"/> reports a
    /// half-configured mount: a slot the chart does not carry is invisible at deploy time — helm
    /// succeeds, the ConfigMap is well-formed, and the module is quietly not required. It is also
    /// the nastiest shape of all, because it WORKS under Aspire and disappears in the cluster.
    /// Pure.</para>
    /// </summary>
    public static ImmutableList<string> ChartModuleSlotProblems(DeploymentContent? record)
    {
        if (record is null)
            return ImmutableList<string>.Empty;
        var problems = ImmutableList.CreateBuilder<string>();
        foreach (var (slot, assembly) in ModuleSlots(record))
        {
            if (slot > MaxChartRenderedRequiredModuleSlot)
                problems.Add(
                    $"required module '{assembly}' is declared at slot {slot}, above the highest "
                    + $"slot the Helm chart renders ({MaxChartRenderedRequiredModuleSlot}) — in "
                    + "Kubernetes it would reach no container, so the module would not be required "
                    + "at all (the Aspire route delivers it, so this works locally and disappears "
                    + "in the cluster). Raise the chart's Modules__Required__N block (one hasKey "
                    + "entry per index) and MaxChartRenderedRequiredModuleSlot together, or move "
                    + "the entry into the contiguous requiredModules list.");
            // 🚨 The SAME asymmetry at the other end, and the same remedy shape. A negative slot is
            // not an unbound entry: the reader enumerates the section's CHILDREN rather than
            // binding a CLR array, so an injected `Modules:Required:-1` is returned and the module
            // IS required under Aspire. The chart's literal-key block starts at 0, so in Kubernetes
            // the key reaches no container and the module is required by nobody — works locally,
            // disappears in the cluster, exactly like a slot above the ceiling. Raising the ceiling
            // cannot fix this one, so the remedy names the only two that can.
            else if (slot < 0)
                problems.Add(
                    $"required module '{assembly}' is declared at slot {slot}, below the lowest slot "
                    + "the Helm chart renders (0) — in Kubernetes it would reach no container, so "
                    + "the module would not be required at all (the Aspire route delivers it, "
                    + "because the reader enumerates the section's children rather than binding an "
                    + "array — so this works locally and disappears in the cluster). Move the entry "
                    + "into the contiguous requiredModules list — or give it a slot that is FREE "
                    + "(past that list, whose entries win at the indices they occupy, so a slot "
                    + "inside it is dropped just as silently) and no higher than "
                    + $"{MaxChartRenderedRequiredModuleSlot}.");
        }
        return problems.ToImmutable();
    }

    /// <summary>
    /// Why this record's POSITIONAL boot-module slots cannot be trusted, or an empty list when it
    /// declares none — the ROUTE-NEUTRAL half, wrong under Aspire exactly as in the cluster.
    ///
    /// <para>🚨 <b>A slot names an index in an array whose OTHER HALF this record cannot read.</b>
    /// <c>Modules:Required</c> merges by index, so slot N means "replace whatever the image's own
    /// list holds at N" — and the image's list lives in another repository, versions on its own
    /// schedule and is not given to the record at render time. The advice that produced every one
    /// of these slots ("put it at the first free index") is therefore a measurement of a list the
    /// record does not own, taken once and silently invalidated by the next append.</para>
    ///
    /// <para>🚨 <b>It has already happened twice, on the same instance.</b> Memex#131:
    /// <c>Modules__Required__5</c> named MCP over an image whose index 5 had become
    /// <c>MeshWeaver.Social.dll</c>. Memex#378, measured 2026-09-16 and unchanged at record v92 on
    /// 2026-09-17: <c>requiredModuleSlots {"7": "MeshWeaver.Mcp.dll"}</c> over an image whose list
    /// has grown from seven entries to nine, so index 7 is now
    /// <c>MeshWeaver.Markdown.Collaboration.dll</c> — the collaboration pack is REQUIRED BY NOBODY
    /// on the public instance, and a pod that never landed it reports Healthy and rolls out green.
    /// Neither shadow was visible: the module is not MISSING (nothing asks for it), so the
    /// readiness contract has nothing to say, and the override is rendered, so the key-coverage
    /// gate passes.</para>
    ///
    /// <para><b>The rule, and why it is this one.</b> A positional slot is sound only where the
    /// record owns the WHOLE index space — which is exactly what
    /// <see cref="DeploymentContent.RequiredModulesAuthoritative"/> claims (#4476/#4483). Under the
    /// claim the image's list does not apply at any index, so no entry of it can be shadowed and a
    /// slot is merely a position in the record's own set. Without the claim the slot's meaning is
    /// whatever the image happened to ship that day, and no amount of care in the record can fix
    /// that — so this reports it rather than waiting for the next append to make it wrong
    /// again.</para>
    ///
    /// <para>🚨 <b>This is a rule with no production caller yet</b>, exactly like
    /// <see cref="ChartModuleSlotProblems"/> beside it: the one renderer that asks a record "why
    /// can you not be deployed" is <c>HelmValues.Problems</c> in MeshWeaver.Plugins, and it asks
    /// neither. Until it does, both are pinned here and reach no deploy — stated so the next reader
    /// does not mistake a defined surface for an enforced one.</para>
    ///
    /// <para>A slot BELOW ZERO is NOT this surface's business, and measuring said so: the reader
    /// enumerates <c>GetSection("Modules:Required").GetChildren()</c> rather than binding a CLR
    /// array, so an injected <c>Modules:Required:-1</c> IS returned and the module IS required on
    /// the Aspire route. It is the chart that drops it — the literal-key block starts at 0 — which
    /// makes it the ceiling's question at the other end, and <see cref="ChartModuleSlotProblems"/>
    /// reports it there.</para>
    ///
    /// <para>Pure.</para>
    /// </summary>
    public static ImmutableList<string> PositionalModuleSlotProblems(DeploymentContent? record)
    {
        if (record is null || record.RequiredModuleSlots.IsEmpty)
            return ImmutableList<string>.Empty;

        if (record.RequiredModulesAuthoritative)
            return ImmutableList<string>.Empty;

        var problems = ImmutableList.CreateBuilder<string>();

        // 🚨 The RENDERED slots, never the raw map. <see cref="ModuleSlots"/> drops a blank entry
        // and drops an explicit slot the contiguous list already occupies, so the raw map contains
        // entries that emit no key at all — and a problem saying "the key IS rendered" about one of
        // those would be false where it matters most, in the sentence explaining why nothing else
        // reports this. Above the contiguous count is exactly the explicit half that survived: the
        // list's own entries occupy 0..count-1 and nothing else.
        var contiguous = ModuleEntries(record.RequiredModules).Count;
        foreach (var (slot, assembly) in ModuleSlots(record).Where(entry => entry.Key >= contiguous))
            problems.Add(
                $"required module '{WithDllSuffix(assembly)}' is declared at SLOT {slot}, and this record "
                + "does not claim the complete set — so the slot replaces whatever the IMAGE's own "
                + $"{ModulesSection}:Required list holds at index {slot}, which this record cannot "
                + "read and which versions on its own schedule (it has already grown from seven "
                + "entries to nine underneath a slot chosen as 'the first free index', twice: "
                + "Memex#131 and Memex#378). The replaced module is then required by nobody, which "
                + "nothing reports — it is not missing, so readiness is silent, and the key IS "
                + "rendered, so coverage passes. State the complete set in requiredModules and set "
                + "requiredModulesAuthoritative, after which no index of the image's list applies "
                + "and a slot can shadow nothing.");
        return problems.ToImmutable();
    }

    /// <summary>
    /// A stated module name as the render writes it — trimmed, with the <c>.dll</c> suffix added
    /// when it is not already there. ONE rule, asked by every place that turns a record's word into
    /// a <c>Modules:Required</c> value, so a record cannot be normalized one way into the entries
    /// and another into a problem that names it. Pure.
    /// </summary>
    private static string WithDllSuffix(string? stated)
    {
        var name = (stated ?? "").Trim();
        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll";
    }

    /// <summary>
    /// Why the instance spec cannot bring an instance up, or an empty list when it can — the
    /// per-mount problems plus "packages declared for pre-install with nowhere to install from".
    /// </summary>
    public static ImmutableList<string> SpecProblems(
        IEnumerable<PluginRepoMount>? mounts, IEnumerable<string>? preInstall)
    {
        var (usable, problems) = Validate(mounts);
        var builder = problems.ToBuilder();
        var wanted = (preInstall ?? Enumerable.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToArray();
        if (wanted.Length > 0 && usable.Count == 0)
            builder.Add(
                $"{wanted.Length} package(s) are declared for pre-install but the deployment mounts "
                + "no plugin repository — nothing could be installed from anywhere");
        return builder.ToImmutable();
    }

    // ───────────────────────────────── the portal config surface ───────────────────────────────

    /// <summary>The portal config section the record's <see cref="DeploymentContent.AccessGrants"/> render under
    /// (<c>Access__DeclaredGrants__N__Scope|Role|User|Group|AllMembers</c>).</summary>
    public const string AccessGrantsKey = "Access__DeclaredGrants";

    /// <summary>
    /// Every portal configuration key a record declares, as the portal reads it
    /// (<c>Section__Key</c>) — THE parity contract. The Helm chart renders exactly this map into the
    /// portal ConfigMap; the Aspire adapter injects exactly this map as container environment,
    /// with two documented substitutions (<see cref="PortalConfigOptions.DatabaseKeys"/> and
    /// <see cref="PortalConfigOptions.McpBaseUrl"/>), so both routes hand the process the same
    /// surface. Typed keys win over <see cref="DeploymentContent.ExtraPortalConfig"/>,
    /// case-insensitively.
    /// </summary>
    public static SortedDictionary<string, string> PortalConfig(DeploymentContent d, PortalConfigOptions? options = null)
    {
        options ??= PortalConfigOptions.Helm;
        var c = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Set(string key, string? value) { if (value is not null) c[key] = value; }
        void SetBool(string key, bool? value) { if (value is bool b) c[key] = b ? "true" : "false"; }

        if (options.DatabaseKeys)
        {
            Set("MEMEX_DATABASENAME", DatabaseName(d));
            Set("MEMEX_HOST", DatabaseHost(d));
            Set("MEMEX_JDBCCONNECTIONSTRING", JdbcConnectionString(d));
            Set("MEMEX_PORT", DatabasePort(d).ToString());
            Set("MEMEX_USERNAME", DatabaseUsername(d));
        }
        Set("ASPNETCORE_HTTP_PORTS", HttpPort(d).ToString());
        Set("Mcp__BaseUrl", options.McpBaseUrl ?? (options.InClusterMcpBaseUrl ? $"http://{PortalService}:{HttpPort(d)}" : null));

        var s = d.Storage ?? new StorageLayout();
        Set("Deployment__Backend", s.Backend);
        Set("Deployment__DataRoot", s.DataRoot);
        Set("Modules__Root", string.IsNullOrWhiteSpace(s.ModulesRoot) ? s.DataRoot : s.ModulesRoot!.Trim());
        Set("Graph__Storage__Type", s.GraphStorageType);
        Set("Graph__Storage__BasePath", string.IsNullOrWhiteSpace(s.GraphStoragePath)
            ? s.DataRoot.TrimEnd('/') + "/graph" : s.GraphStoragePath!.Trim());
        Set("Storage__Name", s.ContentName);
        Set("Storage__SourceType", s.ContentSourceType);
        Set("Storage__BasePath", s.ContentPath);
        Set("ClaudeCode__ConfigDirRoot", s.ClaudeCodeConfigDirRoot);
        // The bundle shelf (MeshWeaver#6825): rendered only for a record that fetches bundles, and
        // from the same value the chart's bundle-fetch init container fills — one source for both.
        Set("PreWarm__PrebuiltBundleRoot", BundleRoot(d));
        // A CONSUMER of the shared artifact store reads a store it does not own, on a read-only mount:
        // its per-portal bundle sweep is not scheduled at all — report-only would still append a ledger
        // under the read-only root and rescan the shared store per consumer — and never armed
        // (Doc/Architecture/SharedArtifactStore). The owner runs the one sweep.
        if (ArtifactStoreRole(d) == ArtifactStoreSpec.ConsumerRole)
        {
            Set("PreWarm__PrebuiltBundleRetention__Enabled", "false");
            Set("PreWarm__PrebuiltBundleRetention__Delete", "false");
        }
        // The shared MODULE tier beside the bundles (increment 3): every role reads it; only the OWNER
        // publishes its landings there. A record outside the store renders neither, so its modules stay
        // on its own volume exactly as before.
        Set("Modules__SharedRoot", ArtifactStoreModuleRoot(d));
        if (ArtifactStoreRole(d) == ArtifactStoreSpec.OwnerRole && ArtifactStoreModuleRoot(d) is not null)
            Set("Modules__PublishToShared", "true");

        Set("Deployment__Orleans__Clustering", OrleansClustering(d));
        Set("SelfUpdate__MinRollInterval", string.IsNullOrWhiteSpace(d.MinRollInterval) ? DefaultMinRollInterval : d.MinRollInterval!.Trim());
        // 🚨 The record's platform policy and pattern are AUTHORITATIVE when declared (policy
        // `self-update-record-authoritative`): the first creation of Admin/UpdatePolicy copies them,
        // and at every start the self-updater converges an EXISTING node's policy and pattern to
        // them (a seed-only reading left an instance whose node predated the seeding on a stale
        // node for ever — Doc/Architecture/SelfUpdateFreeze, "The build instance"). Absent renders
        // nothing, and nothing is the chart's own default (Stable, no pattern) and leaves an
        // existing node as its admin set it — a record that says nothing must not narrow or widen
        // what the image ships.
        // The value binds to an ENUM on the pod (SelfUpdateOptions.DefaultPolicy): a misspelling that
        // reached the ConfigMap would abort the host in the configuration binder, on the new
        // ReplicaSet, while the old pods keep serving — the #2210 shape. So the renderer refuses
        // anything but the three names, and emits them in their canonical casing.
        // 🚨 …unless the record hands the policy to the instance's own administrators
        // (InstanceAdminUpdatePolicy): then NEITHER key renders, the node is seeded once and stays as
        // they set it in Settings → Updates. The pattern is withheld too — a rendered pattern would
        // still seed a fresh node and is what the instance's registry line (PlatformLine) reads first.
        var adminOwned = IsInstanceAdminUpdatePolicy(d.UpdatePolicy);
        Set("SelfUpdate__DefaultPolicy", adminOwned ? null : UpdatePolicyName(d.UpdatePolicy));
        Set("SelfUpdate__DefaultPattern", adminOwned || string.IsNullOrWhiteSpace(d.UpdatePattern) ? null : d.UpdatePattern!.Trim());
        // The repositories the self-updater LISTS and rolls to are the ones the record's pods pull
        // (Systemorph/MeshWeaver.Plugins#2994): the image's default (memex-portal-ai /
        // memex-migration) is right for most of the fleet and wrong for every instance on another
        // repository — control, on memex-control, listed memex-portal-ai and would have rolled
        // itself onto the working instances' image. Rendered only where the record DIFFERS from the
        // default, the same rule as SelfUpdate__Registry: restating a default hides the one record
        // where the value matters.
        Set("SelfUpdate__PortalRepository", SelfUpdatePortalRepository(d));
        Set("SelfUpdate__MigrationRepository", SelfUpdateMigrationRepository(d));
        // Those are PATHS on a registry. Under Helm the chart names the registry (selfUpdate.registry,
        // from the image host); under Aspire nothing else does, so the record's host renders here.
        if (options.SelfUpdateRegistryKey)
            Set("SelfUpdate__Registry", SelfUpdateRegistry(d));
        // The per-PACKAGE default update policy (Auto | Notify | None) the instance seeds onto every
        // install record — separate from the platform's own image policy (Admin/UpdatePolicy) since
        // 2026-09-14. Absent renders nothing: the chart's default keeps the legacy AutoUpdateByDefault
        // mapping (true → Auto).
        Set("PluginCatalog__DefaultUpdatePolicy", string.IsNullOrWhiteSpace(d.ModuleUpdatePolicy) ? null : d.ModuleUpdatePolicy!.Trim());
        SetBool("Modules__AutoRecycleOnStaleBuild", d.AutoRecycleOnStaleBuild);
        SetBool("Access__DenyAnonymous", d.DenyAnonymous);
        if (d.ApprovalStepUp is { } stepUp)
        {
            SetBool("Authentication__StepUp__Enabled", stepUp.Enabled);
            Set("Authentication__StepUp__Entra__AuthenticationContext", stepUp.EntraAuthenticationContext);
            Set("Authentication__StepUp__Entra__TenantId", stepUp.EntraTenantId);
            SetBool("Authentication__StepUp__Entra__RequireAmr", stepUp.EntraRequireAmr);
            Set("Authentication__StepUp__Entra__PhishingResistantAmr", stepUp.EntraPhishingResistantAmr);
            Set("Authentication__StepUp__MaxAuthAgeSeconds", stepUp.MaxAuthAgeSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Set("Authentication__StepUp__ReceiptLifetimeSeconds", stepUp.ReceiptLifetimeSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SetBool("Authentication__StepUp__AllowTotpFallback", stepUp.AllowTotpFallback);
        }
        foreach (var (slot, assembly) in ModuleSlots(d))
            Set($"Modules__Required__{slot}", assembly);
        // 🚨 Rendered only when the record CLAIMS it, and never as "false": the reader takes an
        // explicit false as a withdrawal, and a record that says nothing must leave the merged
        // reading exactly as it was. The key is a scalar, so it survives the by-index merge that
        // the entries above cannot — which is the whole reason the empty list can mean "none".
        if (d.RequiredModulesAuthoritative)
            Set(RequiredIsAuthoritativeKey.Replace(":", "__"), "true");

        // The per-line refs of the registry's git sources (policy major-lines-run-separately). Under Helm
        // the chart renders the Sources list from its own values and knows nothing of line refs, so they
        // reach the pod through this map's pass-through, name-keyed; under Aspire the boot entries below
        // carry the identical keys. A record that declares none renders nothing here.
        if (!options.IncludeBootEntries)
            foreach (var entry in LineRefEntries(Validate(d.PluginRepos).Usable))
            {
                var eq = entry.IndexOf('=');
                Set(entry[..eq].Replace(":", "__"), entry[(eq + 1)..]);
            }

        // The catalog wiring rides with the record on BOTH routes, but the chart delivers it through
        // the operator's catalog config file (BootConfigurationEntries → HOSTING_CATALOG_CONFIG)
        // rather than the portal ConfigMap, so it is emitted here only for a renderer with no second
        // file — the Aspire adapter.
        if (options.IncludeBootEntries)
            foreach (var entry in ConfigurationEntries(d.PluginRepos, d.PreInstall)
                         .AddRange(RegistrySeedEntries(d))
                         .AddRange(RegistryUrlEntries(d.RegistryUrl, d.RegistryUrlAliases))
                         .AddRange(HomeUrlAliasEntries(d)))
            {
                var eq = entry.IndexOf('=');
                Set(entry[..eq].Replace(":", "__"), entry[(eq + 1)..]);
            }

        // A registry's other public names (the module-published wake-up's alias matching). The chart's
        // pluginCatalog values know nothing of them, so under Helm they reach the pod through this
        // map's pass-through, as the line refs do; the consumer mounts' aliases are keyed by the SAME
        // usable-consumer index the chart's registries list is built in (Validate), and the
        // configuration binder merges them onto that entry's Name/Url. Under Aspire the boot entries
        // above carry the identical keys. A record that declares none renders nothing here.
        if (!options.IncludeBootEntries)
            foreach (var entry in RegistryAliasEntries(d.PluginRepos)
                         .AddRange(RegistryUrlEntries(d.RegistryUrl, d.RegistryUrlAliases)
                             .Where(e => e.StartsWith(CatalogSection + ":RegistryUrlAliases:", StringComparison.Ordinal)))
                         .AddRange(HomeUrlAliasEntries(d)))
            {
                var eq = entry.IndexOf('=');
                Set(entry[..eq].Replace(":", "__"), entry[(eq + 1)..]);
            }

        Set("OTEL_EXPORTER_OTLP_ENDPOINT", d.Telemetry?.OtlpEndpoint);
        Set("OTEL_EXPORTER_OTLP_PROTOCOL", d.Telemetry?.OtlpProtocol);

        Set("GitHub__App__ClientId", d.GitHubApp?.ClientId);
        Set("GitHub__App__InstallationId", d.GitHubApp?.InstallationId);
        Set("GitHub__App__InstallationOwner", d.GitHubApp?.InstallationOwner);

        if (d.SignIn is { } signIn)
        {
            Set("Authentication__Provider", string.IsNullOrWhiteSpace(signIn.Provider) ? "Custom" : signIn.Provider!.Trim());
            SetBool("Authentication__EnableDevLogin", signIn.EnableDevLogin);
            Set("Authentication__Microsoft__ClientId", signIn.MicrosoftClientId);
            Set("Authentication__Microsoft__TenantId", signIn.MicrosoftTenantId);
            Set("Authentication__Google__ClientId", signIn.GoogleClientId);
            Set("Authentication__LinkedIn__ClientId", signIn.LinkedInClientId);
            Set("Authentication__Apple__ClientId", signIn.AppleClientId);
        }
        Set("Social__LinkedIn__ClientId", d.SocialLinkedInClientId);

        if (d.Ai is { } ai)
        {
            Provider(c, "Anthropic", ai.Anthropic, "Features__Ai__Providers__Anthropic");
            Provider(c, "AzureAIS", ai.AzureAis, null);
            Provider(c, "AzureFoundry", ai.AzureFoundry, "Features__Ai__Providers__AzureFoundry");
            Provider(c, "OpenRouter", ai.OpenRouter, null);
            // The EU route renders models, endpoint override and the processing marks — never an
            // Order or a feature flag: the chart carries neither for it, and nothing binds them.
            // Its keys are new, so they take the chart's contract outright: only non-blank values,
            // trimmed. There is no "" = off here — a blank endpoint means the EU default, and a blank
            // model slot names nothing. (The older sections keep their explicit-empty semantics.)
            Provider(c, "OpenRouterEU", ai.OpenRouterEU is { } eu
                ? eu with
                {
                    Endpoint = string.IsNullOrWhiteSpace(eu.Endpoint) ? null : eu.Endpoint.Trim(),
                    Models = eu.Models.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).ToImmutableList(),
                    Order = null,
                    Enabled = null,
                }
                : null, null);
            Set("AI__RequiredDataResidency", string.IsNullOrWhiteSpace(ai.RequiredDataResidency) ? null : ai.RequiredDataResidency.Trim());
            // One tier vocabulary (Plugins#4862): each tier renders keyed by its tier NODE's id, which
            // is how the instance reads the record's seed for that node.
            if (ai.Tiers is { } tiers)
                foreach (var (tier, model) in tiers.Declared())
                    Set($"{TierKeyPrefix}{tier}", model);
            // Policy model-settings-seed-and-ceiling: on a customer-governed record that names models,
            // the record's model lists and tiers are the instance's SEED and CEILING, not its value.
            Set(ModelGovernanceKey, IsModelCeiling(d) ? ModelGovernanceSeedAndCeiling : null);
        }

        if (d.Email is { } email)
        {
            SetBool("Email__Enabled", email.Enabled);
            Set("Email__ClientId", email.ClientId);
            Set("Email__TenantId", email.TenantId);
            Set("Email__MailboxAddress", email.MailboxAddress);
            SetBool("Email__UseManagedIdentity", email.UseManagedIdentity);
            SetBool("Email__InboundEnabled", email.InboundEnabled);
            Set("Email__WebhookBaseUrl", email.WebhookBaseUrl);
            Set("Email__Inbound__ForwardAddress", email.InboundForwardAddress);
        }

        // Declared access grants (Doc/Architecture/DeclaredAccessGrants): one indexed block per entry. The portal's
        // DeclaredAccessGrants reads these exact keys; DeclaredAccessGrantKeysTest pins the two spellings together.
        for (var i = 0; i < d.AccessGrants.Count; i++)
        {
            var g = d.AccessGrants[i];
            var prefix = $"{AccessGrantsKey}__{i}__";
            c[prefix + "Scope"] = string.IsNullOrWhiteSpace(g.Scope) ? "/" : g.Scope.Trim();
            c[prefix + "Role"] = g.Role.Trim();
            Set(prefix + "User", string.IsNullOrWhiteSpace(g.To.User) ? null : g.To.User.Trim());
            Set(prefix + "Group", string.IsNullOrWhiteSpace(g.To.Group) ? null : g.To.Group.Trim());
            if (g.To.AllMembers)
                c[prefix + "AllMembers"] = "true";
        }

        if (d.WebhookInbox.Count > 0)
            for (var i = 0; i < d.WebhookInbox.Count; i++)
            {
                Set($"WebhookInbox__Targets__{i}", d.WebhookInbox[i].Target);
                c[$"WebhookInbox__Targets__{i}__SecretConfigKey"] = d.WebhookInbox[i].SecretConfigKey ?? "";
            }
        else
            for (var i = 0; i < d.WebhookInboxTargets.Count; i++)
                Set($"WebhookInbox__Targets__{i}", d.WebhookInboxTargets[i]);

        if (d.Operator is { Enabled: true })
            Set("Hosting__Operator__Enabled", "true");

        // The executor switch (Plugins#1738), independent of Enabled: the Actions executor runs with
        // the in-cluster Job disabled. Blank emits nothing, and the portal and the chart then both
        // mean Job. ActionsExecutor reads Hosting:Operator:Executor and Hosting:Operator:Maintainer.
        // Canonicalised HERE, not only in WithOperatorExecutor: a record read from JSON or built
        // with an initializer never passes the transform, and the Aspire path hands this value
        // straight to the container. A misspelling fails closed on both renderers.
        if (d.Operator is { } operatorSpec)
        {
            if (!HostingOperatorSpec.TryCanonicalExecutor(operatorSpec.Executor, out var operatorExecutor))
                throw new InvalidOperationException($"operator executor '{operatorSpec.Executor}' is neither Job nor Actions. The portal reads every other value as Job, so it would silently keep the in-cluster operator Job.");
            Set("Hosting__Operator__Executor", operatorExecutor);
            Set("Hosting__Operator__Maintainer", string.IsNullOrWhiteSpace(operatorSpec.Maintainer) ? null : operatorSpec.Maintainer.Trim());
            // Policy sole-maintainer-approval: rendered only when true, so an absent key keeps every
            // signature count as it is. The portal reads it only beside a declared maintainer.
            Set(MaintainerSignsAloneKey, operatorSpec.MaintainerSignsAlone ? "true" : null);
        }

        // The build queue's CLAIM BARRIER per standing build host channel (Doc/Architecture/BuildHosts):
        // the instance hands a run on channel <c> only to a host that runs the set the record names,
        // read from Hosting:Builds:Channels:<c>:PlatformVersion (MeshWeaver.Plugins
        // BuildHostQueue.DesiredPlatformConfigKey). Rendered from the SAME field the chart renders the
        // host's images from, so one record write moves both the hosts and the barrier. Only for an
        // ENABLED block and a non-blank version; a record without the block renders nothing new.
        // The set is the record's MESH-OWNED BuildHostSets (written by CD, kept across imports), for
        // each channel the AUTHORED block runs.
        if (d.BuildHosts is { Enabled: true } buildHosts)
            foreach (var channel in buildHosts.Channels.Keys)
                if (!string.IsNullOrWhiteSpace(channel) && d.BuildHostSet(channel)?.PlatformVersion is { } version && !string.IsNullOrWhiteSpace(version))
                    Set(BuildHostPlatformVersionKey(channel.Trim()), version.Trim());

        foreach (var (key, value) in d.ExtraPortalConfig)
            // 🚨 The sole-signer flag is RESERVED for the typed field, rendered or not: an extra must
            // never re-enable it (in any case) on a record whose operator.maintainerSignsAlone is false —
            // on the Aspire route there is no other guard (policy sole-maintainer-approval). The same
            // holds for the model-governance key (policy model-settings-seed-and-ceiling). Compared as
            // CONFIGURATION keys, not strings: .NET reads `AI:ModelGovernance` and `AI__ModelGovernance`
            // as one setting, so a colon-spelled extra is the same key and is refused the same way.
            if (!c.Keys.Any(rendered => SameConfigKey(rendered, key))
                && !SameConfigKey(key, MaintainerSignsAloneKey)
                && !SameConfigKey(key, ModelGovernanceKey))
                c[key] = value ?? "";

        return c;
    }

    /// <summary>
    /// Whether two environment-variable names address the same configuration setting: case-insensitive,
    /// with <c>__</c> and <c>:</c> as the same section separator — exactly as the .NET environment
    /// configuration provider reads them. Pure.
    /// </summary>
    private static bool SameConfigKey(string a, string b) =>
        string.Equals(a.Replace("__", ":", StringComparison.Ordinal), b.Replace("__", ":", StringComparison.Ordinal),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="d"/> makes its model settings the instance's SEED and CEILING (policy
    /// <c>model-settings-seed-and-ceiling</c>): the record is customer-governed
    /// (<see cref="HostingOperatorSpec.CustomerGoverned"/>) AND its <c>ai</c> block names at least one
    /// model under a provider. A customer record that names no model carries no model settings to cap
    /// with, so it stays on the default reading. Pure.
    /// </summary>
    /// <param name="d">The deployment record.</param>
    /// <returns>True when the record renders <see cref="ModelGovernanceKey"/>.</returns>
    public static bool IsModelCeiling(DeploymentContent d) =>
        d.Operator is { CustomerGoverned: true }
        && d.Ai is { } ai
        && new[] { ai.Anthropic, ai.AzureAis, ai.AzureFoundry, ai.OpenRouter, ai.OpenRouterEU }
            .Any(p => p is not null && p.Models.Any(m => !string.IsNullOrWhiteSpace(m)));

    private static void Provider(SortedDictionary<string, string> c, string section, ModelProvider? p, string? flagKey)
    {
        if (p is null) return;
        if (p.Endpoint is not null) c[$"{section}__Endpoint"] = p.Endpoint;
        for (var i = 0; i < p.Models.Count; i++) c[$"{section}__Models__{i}"] = p.Models[i]?.Trim() ?? "";
        if (p.Order is int order) c[$"{section}__Order"] = order.ToString();
        if (flagKey is not null && p.Enabled is bool enabled) c[flagKey] = enabled ? "true" : "false";
        if (!string.IsNullOrWhiteSpace(p.DataResidency)) c[$"{section}__DataResidency"] = p.DataResidency.Trim();
        if (!string.IsNullOrWhiteSpace(p.DataRetention)) c[$"{section}__DataRetention"] = p.DataRetention.Trim();
        var windows = ContextWindowPairs(section, p);
        for (var i = 0; i < windows.Count; i++)
        {
            c[$"{section}__ContextWindowTokens__{i}__Model"] = windows[i].Model;
            c[$"{section}__ContextWindowTokens__{i}__Tokens"] = windows[i].Tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// A provider's declared context windows (<see cref="ModelProvider.ContextWindowTokens"/>) as the
    /// ordered pairs the portal reads: blank ids dropped, ids trimmed, ordinal order — so the rendered
    /// keys are stable across renders. A window that is not positive throws: it would render a key the
    /// seeder must reject, and the record is where that mistake belongs to be named.
    /// </summary>
    /// <param name="section">The provider's configuration section, for the error text.</param>
    /// <param name="p">The provider.</param>
    /// <returns>The pairs, in rendering order.</returns>
    public static IReadOnlyList<(string Model, int Tokens)> ContextWindowPairs(string section, ModelProvider p)
    {
        var pairs = p.ContextWindowTokens
            .Where(e => !string.IsNullOrWhiteSpace(e.Key))
            .Select(e => (Model: e.Key.Trim(), Tokens: e.Value))
            .OrderBy(e => e.Model, StringComparer.Ordinal)
            .ToList();
        foreach (var (model, tokens) in pairs)
            if (tokens <= 0)
                throw new InvalidOperationException(
                    $"ai.{section}.contextWindowTokens['{model}'] is {tokens} — a context window is a positive token "
                    + "count. Name the model's documented window, or leave it out of the map (the guard then stays "
                    + "unarmed for that model).");
        return pairs;
    }

    /// <summary>The platform self-update policies the portal binds (<c>UpdatePolicyKind</c>), in the casing the binder reads.</summary>
    public static readonly IReadOnlyList<string> UpdatePolicyNames = ["Continuous", "Stable", "None"];

    /// <summary>
    /// The record <see cref="DeploymentContent.UpdatePolicy"/> that hands the instance's platform update
    /// policy to its OWN administrators (policy <c>customer-instance-governance</c>). It is a record
    /// value, never a pod value: the renderer emits neither <c>SelfUpdate__DefaultPolicy</c> nor
    /// <c>SelfUpdate__DefaultPattern</c> for it, so <c>Admin/UpdatePolicy</c> is seeded once and never
    /// converged (policy <c>self-update-record-authoritative</c> applies only to a declared policy).
    /// </summary>
    public const string InstanceAdminUpdatePolicy = "InstanceAdmin";

    /// <summary>Whether <paramref name="policy"/> is <see cref="InstanceAdminUpdatePolicy"/> — trimmed, case-insensitive. Pure.</summary>
    /// <param name="policy">A record's <see cref="DeploymentContent.UpdatePolicy"/>.</param>
    public static bool IsInstanceAdminUpdatePolicy(string? policy) =>
        string.Equals((policy ?? "").Trim(), InstanceAdminUpdatePolicy, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The canonical spelling of a record's <see cref="DeploymentContent.UpdatePolicy"/>, or
    /// <c>null</c> for blank. Any other value throws: it would render into a key the pod binds to an
    /// enum and abort the new replica's host in the configuration binder.
    /// </summary>
    public static string? UpdatePolicyName(string? policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
            return null;
        var wanted = policy.Trim();
        return UpdatePolicyNames.FirstOrDefault(n => string.Equals(n, wanted, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException(
                   $"updatePolicy '{wanted}' is not a platform update policy — one of {string.Join(", ", UpdatePolicyNames)}. "
                   + "It renders as SelfUpdate__DefaultPolicy, which the portal binds to an enum: a misspelling would "
                   + "abort the new replica's host in the configuration binder while the old pods keep serving.");
    }

}

/// <summary>
/// The places the two renderers legitimately differ, stated as options so the difference is
/// declared rather than discovered: in Kubernetes the database is a server the record names and
/// the portal is reached through its Service; under Aspire the database is an Aspire resource
/// whose connection string Aspire injects (<c>ConnectionStrings__memex</c>) and the portal's URL
/// is the endpoint Aspire allocates. The plugin-catalog boot wiring and the self-update registry
/// (<see cref="SelfUpdateRegistryKey"/>) are emitted as keys only under Aspire, because Helm
/// carries each through a second file of its own (the catalog config file, <c>selfUpdate.registry</c>).
/// </summary>
/// <param name="DatabaseKeys">Emit the <c>MEMEX_*</c> database keys (Helm: yes; Aspire: no — the Postgres resource supplies them).</param>
/// <param name="McpBaseUrl">The MCP back-connection URL to emit, when the caller knows it as text.</param>
/// <param name="InClusterMcpBaseUrl">When <paramref name="McpBaseUrl"/> is null: derive it from the in-cluster portal Service (Helm: yes; Aspire: no — the adapter sets the key to the endpoint Aspire allocates, which is not text until publish, so the derivation emits NOTHING rather than a blank).</param>
/// <param name="IncludeBootEntries">Emit the plugin-catalog wiring (<c>PluginCatalog__*</c>) as portal keys (Aspire: yes; Helm: no — the operator's catalog config file carries the same entries).</param>
public sealed record PortalConfigOptions(bool DatabaseKeys, string? McpBaseUrl, bool InClusterMcpBaseUrl, bool IncludeBootEntries)
{
    /// <summary>
    /// Emit <c>SelfUpdate__Registry</c> from the record's image host (Aspire: yes; Helm: no — the
    /// chart renders it from <c>selfUpdate.registry</c>).
    /// </summary>
    public bool SelfUpdateRegistryKey { get; init; }

    /// <summary>The chart's view: database keys from the record, the in-cluster Service as the MCP base URL, catalog wiring via the catalog file.</summary>
    public static PortalConfigOptions Helm { get; } = new(DatabaseKeys: true, McpBaseUrl: null, InClusterMcpBaseUrl: true, IncludeBootEntries: false);

    /// <summary>
    /// The Aspire view: no database keys (the Postgres resource injects them); the MCP base URL is
    /// <paramref name="mcpBaseUrl"/> when given as text, else NOT emitted here — the adapter sets
    /// <c>Mcp__BaseUrl</c> to the endpoint reference Aspire allocates; catalog wiring as env.
    /// </summary>
    public static PortalConfigOptions Aspire(string? mcpBaseUrl) => new(DatabaseKeys: false, McpBaseUrl: mcpBaseUrl, InClusterMcpBaseUrl: false, IncludeBootEntries: true) { SelfUpdateRegistryKey = true };
}
