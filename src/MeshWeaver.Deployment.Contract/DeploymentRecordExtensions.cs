using System.Collections.Immutable;

namespace MeshWeaver.Deployment;

/// <summary>
/// The fluent language over the Deployment record. Every method is a PURE record transform
/// (<c>record with { … }</c>): immutable, composable, usable from an Aspire AppHost, a test, the
/// setup wizard or the template generator alike — and its only output is a
/// <see cref="DeploymentContent"/>, so nothing is configurable fluently that the record cannot
/// hold, by construction (maintainer, 2026-09-08: "create fluent language to configure … the record
/// must be the only input").
///
/// <para>Rules, stated once: every field of the record is reachable here; defaults come from the
/// record's own defaults, never from the builder (a method with no argument given leaves the
/// field as it is); a null argument means "leave unchanged" unless the method's name says
/// otherwise; list-valued fields are APPENDED to (call the <c>Clear…</c> form to start over), map-valued
/// fields are merged key-wise. The Aspire adapter's <c>IResourceBuilder</c> methods of the same
/// names delegate here one-to-one, so the table in
/// <c>Doc/Architecture/ConfiguringAnInstanceFromAspire</c> (method → record field → Helm value →
/// config key) is the parity contract for both.</para>
/// </summary>
public static class DeploymentRecordExtensions
{
    // ── identity ────────────────────────────────────────────────────────────────────────────────

    /// <summary>The public host the portal serves on, and optionally the DNS zone the record's DNS step writes into.</summary>
    public static DeploymentContent WithHost(this DeploymentContent d, string host, string? dnsZone = null) =>
        d with { Host = host, DnsZone = dnsZone ?? d.DnsZone };

    /// <summary>The Kubernetes namespace (conventionally the deployment id) and, optionally, the Helm release name.</summary>
    public static DeploymentContent WithNamespace(this DeploymentContent d, string ns, string? helmRelease = null) =>
        d with { Namespace = ns, HelmRelease = helmRelease ?? d.HelmRelease };

    /// <summary>The cluster the namespace lives on.</summary>
    public static DeploymentContent WithCluster(this DeploymentContent d, string cluster) => d with { Cluster = cluster };

    /// <summary>Who this instance is for and what it is for.</summary>
    public static DeploymentContent WithOwner(this DeploymentContent d, string owner, string? purpose = null) =>
        d with { Owner = owner, Purpose = purpose ?? d.Purpose };

    /// <summary>The lifecycle status word the record carries (<c>Planned</c>, <c>Provisioning</c>, <c>Live</c>, …).</summary>
    public static DeploymentContent WithStatus(this DeploymentContent d, string status) => d with { Status = status };

    /// <summary>Free-form operator notes (markdown). Replaces; use <see cref="AppendNote"/> to add a dated paragraph.</summary>
    public static DeploymentContent WithNotes(this DeploymentContent d, string? notes) => d with { Notes = notes };

    /// <summary>Appends a paragraph to the notes, separated by a blank line.</summary>
    public static DeploymentContent AppendNote(this DeploymentContent d, string paragraph) =>
        d with { Notes = string.IsNullOrWhiteSpace(d.Notes) ? paragraph : d.Notes.TrimEnd() + "\n\n" + paragraph };

    /// <summary>The config repository and path this record is written through to.</summary>
    public static DeploymentContent WithConfigRepository(this DeploymentContent d, string repository, string? configPath = null) =>
        d with { Repository = repository, ConfigPath = configPath ?? d.ConfigPath };

    /// <summary>Grafana base URL for this instance's dashboards.</summary>
    public static DeploymentContent WithGrafana(this DeploymentContent d, string? baseUrl) => d with { GrafanaBaseUrl = baseUrl };

    // ── database ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The PostgreSQL database: its name, optionally the server (Azure server name, FQDN derived),
    /// user, explicit host/port, and the Key Vault secret NAME holding the connection string.
    /// </summary>
    public static DeploymentContent WithDatabase(
        this DeploymentContent d,
        string database,
        string? server = null,
        string? username = null,
        string? host = null,
        int? port = null,
        string? connectionSecret = null) =>
        d with
        {
            Database = database,
            DatabaseServer = server ?? d.DatabaseServer,
            DatabaseUsername = username ?? d.DatabaseUsername,
            DatabaseHost = host ?? d.DatabaseHost,
            DatabasePort = port ?? d.DatabasePort,
            DatabaseConnectionSecret = connectionSecret ?? d.DatabaseConnectionSecret,
        };

    /// <summary>Run an in-cluster Postgres (self-host only) instead of a managed server.</summary>
    public static DeploymentContent WithInClusterPostgres(this DeploymentContent d, bool enabled = true) =>
        d with { InClusterPostgres = enabled };

    /// <summary>
    /// The instance's OWN database release — a CloudNativePG Cluster in its namespace on the db node
    /// pool (Doc/Architecture/InClusterDatabases). Blank release → <c>{namespace}-db</c>.
    /// </summary>
    public static DeploymentContent WithInClusterDatabase(
        this DeploymentContent d, string? release = null, int? instances = null, string? size = null, string? storageClass = null) =>
        d with { InClusterDatabase = new InClusterDatabaseSpec { Release = release, Instances = instances, Size = size, StorageClass = storageClass } };

    // ── images ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The portal image repository and, optionally, the tag to PIN (empty = the self-updater
    /// decides), the image pull Secret name (required off ACR) and an explicit migration repository.
    /// </summary>
    public static DeploymentContent WithImage(
        this DeploymentContent d,
        string repository,
        string? tag = null,
        string? pullSecret = null,
        string? migrationRepository = null) =>
        d with
        {
            ImageRepository = repository,
            PinnedImageTag = tag ?? d.PinnedImageTag,
            ImagePullSecret = pullSecret ?? d.ImagePullSecret,
            MigrationImageRepository = migrationRepository ?? d.MigrationImageRepository,
        };

    /// <summary>Pin the image tag (a deliberate hold or a deliberate roll); null unpins.</summary>
    public static DeploymentContent WithPinnedImageTag(this DeploymentContent d, string? tag) => d with { PinnedImageTag = tag };

    /// <summary>Self-update policy name (<c>None</c>, <c>Continuous</c>, <c>Stable</c>).</summary>
    public static DeploymentContent WithUpdatePolicy(this DeploymentContent d, string policy) => d with { UpdatePolicy = policy };

    /// <summary>
    /// The version pattern the Continuous self-update follows (<c>3.0.0-ci*</c> on the fleet's
    /// line). Together with <see cref="WithUpdatePolicy"/> it renders into the portal's config
    /// (<c>SelfUpdate__DefaultPolicy</c> / <c>SelfUpdate__DefaultPattern</c>), seeds its
    /// <c>Admin/UpdatePolicy</c> on first creation and, once a policy is declared, is converged onto
    /// the existing node at every start (policy <c>self-update-record-authoritative</c>).
    /// Null or blank clears it. See <see cref="DeploymentContent.UpdatePattern"/>.
    /// </summary>
    public static DeploymentContent WithUpdatePattern(this DeploymentContent d, string? pattern) =>
        d with { UpdatePattern = string.IsNullOrWhiteSpace(pattern) ? null : pattern.Trim() };

    /// <summary>
    /// Declare (or replace) one environment FEATURE FLAG (<see cref="DeploymentContent.Features"/>),
    /// rendered to the chart's <c>features.&lt;name&gt;</c>: an enabled flag installs
    /// <paramref name="packages"/>, a disabled one excludes them (Doc/Architecture/EnvironmentComposition).
    /// </summary>
    public static DeploymentContent WithFeature(
        this DeploymentContent d, string name, bool enabled, params string[] packages) =>
        d with
        {
            Features = d.Features.SetItem(name.Trim(), new FeatureFlagSpec
            {
                Enabled = enabled,
                Packages = packages.Select(p => p.Trim()).Where(p => p.Length > 0).ToImmutableList(),
            }),
        };

    /// <summary>
    /// Gate WHEN this deployment takes a build: only after every deployment in
    /// <paramref name="after"/> has converged on it and soaked <paramref name="soakMinutes"/>
    /// without a StuckRoll or Critical issue, and always with an approval
    /// (<see cref="DeploymentContent.RollGate"/>). Names no tag — the update pattern is untouched.
    /// Rendered nowhere: the CONTROL instance reads it about this deployment.
    /// </summary>
    public static DeploymentContent WithRollGate(this DeploymentContent d, IEnumerable<string> after, int soakMinutes) =>
        d with
        {
            RollGate = new RollGate
            {
                After = after.Select(id => id.Trim()).Where(id => id.Length > 0).ToImmutableList(),
                SoakMinutes = soakMinutes,
                Approval = "required",
            },
        };

    /// <summary>
    /// The default update policy every package installed on this instance is SEEDED with —
    /// <c>Auto</c>, <c>Notify</c> or <c>None</c> (<c>PluginCatalog:DefaultUpdatePolicy</c>); a package
    /// re-stamped later keeps its own. Independent of <see cref="WithUpdatePolicy"/>, which moves the
    /// platform IMAGE only.
    /// </summary>
    public static DeploymentContent WithModuleUpdatePolicy(this DeploymentContent d, string? policy) => d with { ModuleUpdatePolicy = policy };

    /// <summary>Minimum interval between self-update rolls (a <see cref="TimeSpan"/> string, e.g. <c>01:00:00</c>).</summary>
    public static DeploymentContent WithMinRollInterval(this DeploymentContent d, string? interval) => d with { MinRollInterval = interval };

    /// <summary>Recycle a node's hub automatically when its NodeType build goes stale.</summary>
    public static DeploymentContent WithAutoRecycleOnStaleBuild(this DeploymentContent d, bool? enabled = true) =>
        d with { AutoRecycleOnStaleBuild = enabled };

    /// <summary>
    /// Close the instance to logged-out callers (<c>Access:DenyAnonymous</c>): no anonymous read
    /// anywhere, regardless of the anonymous grants installed packages write. Signed-in users keep
    /// their access, including inherited Public grants.
    /// </summary>
    public static DeploymentContent WithDenyAnonymous(this DeploymentContent d, bool? enabled = true) =>
        d with { DenyAnonymous = enabled };

    /// <summary>
    /// Approval step-up (<c>Authentication:StepUp:*</c>): every approval then needs a fresh,
    /// phishing-resistant authentication. Declare <paramref name="entraAuthenticationContext"/> (the
    /// tenant's Conditional Access authentication context) before switching it on.
    /// </summary>
    public static DeploymentContent WithApprovalStepUp(this DeploymentContent d, bool? enabled = true,
        string? entraAuthenticationContext = null, string? entraTenantId = null) =>
        d with
        {
            ApprovalStepUp = (d.ApprovalStepUp ?? new StepUpSpec()) with
            {
                Enabled = enabled,
                EntraAuthenticationContext = entraAuthenticationContext ?? d.ApprovalStepUp?.EntraAuthenticationContext,
                EntraTenantId = entraTenantId ?? d.ApprovalStepUp?.EntraTenantId,
            },
        };

    /// <summary>
    /// Let this instance PATCH its own portal Deployment on a detected release — the chart's
    /// <c>selfUpdate.canPatch</c>, one value for the self-patch Role and <c>SelfUpdate__CanPatch</c>.
    /// The fleet hands over; the control instance, whose hand-over is a write into its own mesh,
    /// states <see langword="true"/>.
    /// </summary>
    public static DeploymentContent WithSelfPatch(this DeploymentContent d, bool? enabled = true) =>
        d with { SelfPatch = enabled };

    // ── plugin catalog ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Mount a plugin repository: a registry to consume (<paramref name="isRegistrySource"/> false)
    /// or, on the registry installation, a git repo to serve. The name is the registry/source name
    /// a bare pre-install id is qualified against.
    /// </summary>
    public static DeploymentContent WithPluginRepo(
        this DeploymentContent d,
        string name,
        string url,
        string? gitRef = null,
        bool isRegistrySource = false,
        string? secretName = null) =>
        d with
        {
            PluginRepos = d.PluginRepos.Add(new PluginRepoMount
            {
                Name = name, Url = url, Ref = gitRef, IsRegistrySource = isRegistrySource, SecretName = secretName,
            }),
        };

    /// <summary>
    /// Mount a GIT repository this deployment reads its packages from directly (a registry source),
    /// with the source's OWN credential by reference: <paramref name="secretName"/> — the Key Vault
    /// secret NAME holding a token for that repository — or <paramref name="installationOwner"/> —
    /// the account whose installation of the instance's GitHub App reads it. State at most one;
    /// neither means the instance's own App installation. This is how one instance reads
    /// repositories in more than one organisation.
    /// </summary>
    public static DeploymentContent WithPluginSource(
        this DeploymentContent d,
        string name,
        string url,
        string? gitRef = null,
        string? secretName = null,
        string? installationOwner = null) =>
        d with
        {
            PluginRepos = d.PluginRepos.Add(new PluginRepoMount
            {
                Name = name, Url = url, Ref = gitRef, IsRegistrySource = true,
                SecretName = secretName, InstallationOwner = installationOwner,
            }),
        };

    /// <summary>Removes every plugin mount.</summary>
    public static DeploymentContent ClearPluginRepos(this DeploymentContent d) => d with { PluginRepos = ImmutableList<PluginRepoMount>.Empty };

    /// <summary>Packages a fresh boot seeds itself with (bare ids are qualified against the mounts).</summary>
    public static DeploymentContent PreInstall(this DeploymentContent d, params string[] packageIds) =>
        d with { PreInstall = d.PreInstall.AddRange(packageIds) };

    /// <summary>Removes every pre-install.</summary>
    public static DeploymentContent ClearPreInstall(this DeploymentContent d) => d with { PreInstall = ImmutableList<string>.Empty };

    /// <summary>Grants this registry seeds into every new instance registration (<c>Plugins/*</c>).</summary>
    public static DeploymentContent DefaultGrants(this DeploymentContent d, params string[] patterns) =>
        d with { DefaultGrants = d.DefaultGrants.AddRange(patterns) };

    /// <summary>The single-registry catalog URL this instance consumes (<c>PluginCatalog:RegistryUrl</c>); a registry may name itself.</summary>
    public static DeploymentContent WithRegistryUrl(this DeploymentContent d, string? url) => d with { RegistryUrl = url };

    /// <summary>The other public URLs of the single registry <see cref="DeploymentContent.RegistryUrl"/> names (<c>PluginCatalog:RegistryUrlAliases</c>).</summary>
    public static DeploymentContent WithRegistryUrlAliases(this DeploymentContent d, params string[] aliases) =>
        d with { RegistryUrlAliases = d.RegistryUrlAliases.AddRange(aliases) };

    /// <summary>A plugin registry's other public URLs (<c>PluginCatalog:HomeUrlAliases</c>), carried on its module-published wake-ups.</summary>
    public static DeploymentContent WithHomeUrlAliases(this DeploymentContent d, params string[] aliases) =>
        d with { HomeUrlAliases = d.HomeUrlAliases.AddRange(aliases) };

    /// <summary>
    /// The other public URLs of the consumer mount named <paramref name="name"/>
    /// (<c>PluginCatalog:Registries:N:Aliases</c>); every mount with that name (case-insensitive) gets them.
    /// </summary>
    public static DeploymentContent WithPluginRepoAliases(this DeploymentContent d, string name, params string[] aliases) =>
        d with
        {
            PluginRepos = d.PluginRepos
                .Select(m => string.Equals(m.NormalizedName, (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
                    ? m with { Aliases = m.Aliases.AddRange(aliases) }
                    : m)
                .ToImmutableList(),
        };

    /// <summary>This deployment IS the plugin registry (serves repos, consumes none).</summary>
    public static DeploymentContent AsPluginRegistry(this DeploymentContent d, bool isRegistry = true) => d with { IsPluginRegistry = isRegistry };

    /// <summary>The instance id at the plugin registry (blank = the deployment id).</summary>
    public static DeploymentContent WithRegistryInstanceId(this DeploymentContent d, string? instanceId) => d with { RegistryInstanceId = instanceId };

    /// <summary>The deployment kind (unset = an AKS instance; <see cref="DeploymentContent.MacHostKind"/> = a Mac Studio host). A null argument leaves it unchanged.</summary>
    public static DeploymentContent WithKind(this DeploymentContent d, string? kind) => d with { Kind = kind ?? d.Kind };

    /// <summary>
    /// This record is a Mac Studio HOST (<see cref="DeploymentContent.MacHostKind"/>): the machine it is,
    /// its node name on the private network, and the instances that live on it (local control instance first).
    /// An omitted network name keeps the one already declared; instances are APPENDED to the declared list.
    /// </summary>
    public static DeploymentContent AsMacHost(this DeploymentContent d, string machine, string? networkName = null, params string[] instances) =>
        d with
        {
            Kind = DeploymentContent.MacHostKind,
            Machine = machine,
            NetworkName = networkName ?? d.NetworkName,
            Instances = instances.Length == 0 ? d.Instances : (d.Instances ?? ImmutableList<string>.Empty).AddRange(instances),
        };

    /// <summary>
    /// Where this host is declared to stand (<see cref="DeploymentContent.Site"/>); null declares no site. The observed
    /// location of its heartbeat is the control instance's reading, never set here (Plugins Hosting/MacStudioFleet §2c).
    /// </summary>
    public static DeploymentContent WithSite(this DeploymentContent d, HostSite? site) => d with { Site = site };

    /// <summary>
    /// The record-level fleet-jobs switch (<see cref="DeploymentContent.AcceptsFleetJobs"/>): <c>false</c> makes the control
    /// instance hand this host no fleet build job whatever its heartbeat opt-in says; null states nothing.
    /// </summary>
    public static DeploymentContent WithFleetJobs(this DeploymentContent d, bool? accepts) => d with { AcceptsFleetJobs = accepts };

    /// <summary>
    /// Pull the sealed NodeType publications of <paramref name="sources"/> from
    /// <paramref name="registry"/> before the portal starts (the chart's <c>bundles</c> section). The
    /// framework identity is read from the running image; <paramref name="identity"/> is only the
    /// fallback for an image that predates the identity file. <paramref name="root"/> blank →
    /// <see cref="BundlesSpec.DefaultRoot"/>. The pod's <see cref="DeploymentContent.ImagePullSecret"/>
    /// is the credential, so state it too.
    /// </summary>
    public static DeploymentContent WithBundles(
        this DeploymentContent d, string registry, IEnumerable<string> sources, string? identity = null, string? root = null) =>
        d with
        {
            Bundles = new BundlesSpec
            {
                Registry = registry,
                Sources = (sources ?? Enumerable.Empty<string>()).ToImmutableList(),
                Identity = identity,
                Root = root,
            },
        };

    /// <summary>
    /// Take part in the environment's shared artifact store (Doc/Architecture/SharedArtifactStore):
    /// <paramref name="role"/> <see cref="ArtifactStoreSpec.OwnerRole"/> on the control instance,
    /// <see cref="ArtifactStoreSpec.ConsumerRole"/> everywhere else. <paramref name="volume"/> names a
    /// volume declared with <see cref="WithVolume"/> (read-only for a consumer); a consumer also names
    /// the owner's namespace and claim, whose share its namespace binds read-only.
    /// </summary>
    public static DeploymentContent WithArtifactStore(
        this DeploymentContent d, string role, string volume, string? sourceNamespace = null, string? sourceClaim = null) =>
        d with
        {
            ArtifactStore = new ArtifactStoreSpec
            {
                Role = role,
                Volume = volume,
                SourceNamespace = sourceNamespace,
                SourceClaim = sourceClaim,
            },
        };

    /// <summary>
    /// Keep <paramref name="replicas"/> spare slot(s) of <paramref name="cpu"/> / <paramref name="memory"/> on node pool
    /// <paramref name="pool"/> (the control record only; <see cref="NodeHeadroomSlot"/>). A pool already declared is
    /// REPLACED, never declared twice.
    /// </summary>
    public static DeploymentContent WithNodeHeadroom(
        this DeploymentContent d, string pool, string cpu, string memory, int replicas = NodeHeadroomSlot.DefaultReplicas) =>
        d with
        {
            NodeHeadroom = d.NodeHeadroom
                .RemoveAll(s => string.Equals(s.Pool, pool, StringComparison.Ordinal))
                .Add(new NodeHeadroomSlot { Pool = pool, Cpu = cpu, Memory = memory, Replicas = replicas }),
        };

    // ── modules ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Boot modules the image MUST load (assembly file names; <c>.dll</c> appended when omitted).
    /// 🚨 A non-empty list overrides the image's own list BY INDEX, entry for entry — it is NOT the
    /// complete set on its own, and the image's tail past it stays required. Say "these and only
    /// these" with <see cref="WithRequiredModulesAuthoritative"/>.
    /// </summary>
    public static DeploymentContent WithRequiredModules(this DeploymentContent d, params string[] assemblies) =>
        d with { RequiredModules = d.RequiredModules.AddRange(assemblies) };

    /// <summary>One boot module (see <see cref="WithRequiredModules"/>).</summary>
    public static DeploymentContent WithRequiredModule(this DeploymentContent d, string assembly) => d.WithRequiredModules(assembly);

    /// <summary>Removes every required module.</summary>
    public static DeploymentContent ClearRequiredModules(this DeploymentContent d) =>
        d with { RequiredModules = ImmutableList<string>.Empty, RequiredModuleSlots = ImmutableSortedDictionary<int, string>.Empty };

    /// <summary>A boot module at an explicit slot (a by-index override of the image's list).</summary>
    public static DeploymentContent WithRequiredModuleSlot(this DeploymentContent d, int slot, string assembly) =>
        d with { RequiredModuleSlots = d.RequiredModuleSlots.SetItem(slot, assembly) };

    /// <summary>
    /// States that this record's required modules are the COMPLETE set — the image's own
    /// <c>Modules:Required</c> list does not apply, including when the record names none. Renders
    /// <c>Modules:RequiredIsAuthoritative=true</c>, the one thing an index-merged array cannot say.
    /// </summary>
    public static DeploymentContent WithRequiredModulesAuthoritative(this DeploymentContent d, bool authoritative = true) =>
        d with { RequiredModulesAuthoritative = authoritative };

    // ── shape ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Replica count. Two or more implies <c>AdoNet</c> clustering unless stated otherwise.</summary>
    public static DeploymentContent WithReplicas(this DeploymentContent d, int replicas) => d with { Replicas = replicas };

    /// <summary>Orleans clustering provider (<c>Localhost</c>, <c>AdoNet</c>, <c>AzureTables</c>); null derives it from the replica count.</summary>
    public static DeploymentContent WithOrleansClustering(this DeploymentContent d, string? clustering) => d with { OrleansClustering = clustering };

    /// <summary>HTTP port the portal listens on.</summary>
    public static DeploymentContent WithHttpPort(this DeploymentContent d, int port) => d with { HttpPort = port };

    /// <summary>CPU / memory requests and limits (Kubernetes quantities, e.g. <c>4</c>, <c>8Gi</c>).</summary>
    public static DeploymentContent WithResources(
        this DeploymentContent d,
        string? requestsCpu = null, string? requestsMemory = null,
        string? limitsCpu = null, string? limitsMemory = null)
    {
        var r = d.Resources ?? new ResourceEnvelope();
        return d with
        {
            Resources = r with
            {
                Requests = new ResourceQuantities { Cpu = requestsCpu ?? r.Requests?.Cpu, Memory = requestsMemory ?? r.Requests?.Memory },
                Limits = new ResourceQuantities { Cpu = limitsCpu ?? r.Limits?.Cpu, Memory = limitsMemory ?? r.Limits?.Memory },
            },
        };
    }

    /// <summary>
    /// Requires the portal pods to land on nodes carrying <paramref name="label"/> =
    /// <paramref name="value"/> (<see cref="DeploymentContent.PortalNodeSelector"/>). Calling it
    /// again with the same label replaces that label's value; other labels stay.
    /// </summary>
    public static DeploymentContent WithPortalNodeSelector(this DeploymentContent d, string label, string value) =>
        d with { PortalNodeSelector = (d.PortalNodeSelector ?? ImmutableSortedDictionary<string, string>.Empty).SetItem(label, value) };

    /// <summary>Horizontal autoscaling bounds and targets.</summary>
    public static DeploymentContent WithAutoscaling(
        this DeploymentContent d, bool enabled = true, int? minReplicas = null, int? maxReplicas = null,
        int? cpuTarget = null, int? memoryTarget = null)
    {
        var a = d.Autoscaling ?? new Autoscaling();
        return d with
        {
            Autoscaling = a with
            {
                Enabled = enabled,
                MinReplicas = minReplicas ?? a.MinReplicas,
                MaxReplicas = maxReplicas ?? a.MaxReplicas,
                CpuTarget = cpuTarget ?? a.CpuTarget,
                MemoryTarget = memoryTarget ?? a.MemoryTarget,
            },
        };
    }

    /// <summary>
    /// A persistent volume: its name, mount path, size, the claim name (defaults to <c>memex-{name}</c>
    /// when created by the chart), storage class, access mode, and whether the chart CREATES the claim
    /// (a fresh namespace) or binds an existing one.
    /// </summary>
    public static DeploymentContent WithVolume(
        this DeploymentContent d,
        string name,
        string mountPath,
        string? size = null,
        string? claimName = null,
        string? storageClass = null,
        string? accessMode = null,
        bool create = false)
    {
        var existing = d.Volumes.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        var volume = (existing ?? new VolumeClaim { Name = name }) with
        {
            MountPath = mountPath,
            Size = size ?? existing?.Size,
            ClaimName = claimName ?? existing?.ClaimName ?? $"memex-{name}",
            StorageClass = storageClass ?? existing?.StorageClass,
            AccessMode = accessMode ?? existing?.AccessMode,
            Create = create || (existing?.Create ?? false),
        };
        var volumes = existing is null ? d.Volumes.Add(volume) : d.Volumes.Replace(existing, volume);
        return d with { Volumes = volumes };
    }

    /// <summary>
    /// A volume mounted READ-ONLY — how a consumer of the shared artifact store mounts the owner's share
    /// (Doc/Architecture/SharedArtifactStore). A separate method rather than a new optional parameter on
    /// <see cref="WithVolume"/>, whose CLR signature already-compiled callers bind to. The claim is never
    /// created by the chart (a read-only volume binds a claim something else made).
    /// </summary>
    public static DeploymentContent WithReadOnlyVolume(this DeploymentContent d, string name, string mountPath, string claimName)
    {
        var existing = d.Volumes.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        var volume = (existing ?? new VolumeClaim { Name = name }) with
        {
            MountPath = mountPath,
            ClaimName = claimName,
            Create = false,
            ReadOnly = true,
        };
        var volumes = existing is null ? d.Volumes.Add(volume) : d.Volumes.Replace(existing, volume);
        return d with { Volumes = volumes };
    }

    /// <summary>Removes every volume.</summary>
    public static DeploymentContent ClearVolumes(this DeploymentContent d) => d with { Volumes = ImmutableList<VolumeClaim>.Empty };

    /// <summary>
    /// Ingress class, TLS secret, the cert-manager ClusterIssuer, annotations (merged) and
    /// cookie-based session affinity.
    ///
    /// <para><paramref name="clusterIssuer"/> is a DEFAULT that is already there: a new
    /// <see cref="IngressSpec"/> starts at <see cref="IngressSpec.DefaultClusterIssuer"/>, so an
    /// instance declared with a host and a TLS secret asks cert-manager for its certificate with no
    /// further call. Pass it to name a different issuer, or
    /// <see cref="IngressSpec.NoClusterIssuer"/> when the Secret is created by other means.</para>
    /// </summary>
    public static DeploymentContent WithIngress(
        this DeploymentContent d,
        string? className = null,
        string? tlsSecret = null,
        IEnumerable<KeyValuePair<string, string>>? annotations = null,
        bool? sessionAffinity = null,
        string? affinityCookie = null,
        string? clusterIssuer = null)
    {
        var i = d.Ingress ?? new IngressSpec();
        var merged = i.Annotations;
        foreach (var (k, v) in annotations ?? Enumerable.Empty<KeyValuePair<string, string>>()) merged = merged.SetItem(k, v);
        var affinity = i.SessionAffinity;
        if (sessionAffinity is not null || affinityCookie is not null)
            affinity = (affinity ?? new SessionAffinity()) with
            {
                Enabled = sessionAffinity ?? affinity?.Enabled ?? true,
                CookieName = affinityCookie ?? affinity?.CookieName,
            };
        return d with
        {
            Ingress = i with
            {
                ClassName = className ?? i.ClassName,
                TlsSecret = tlsSecret ?? i.TlsSecret,
                ClusterIssuer = clusterIssuer ?? i.ClusterIssuer,
                Annotations = merged,
                SessionAffinity = affinity,
            },
        };
    }

    /// <summary>
    /// The React front end at <c>/next</c>: on/off, and the developer override (a separately built image,
    /// its replicas and SSR origin). 🚂 With no image it is served from the portal image (policy
    /// <c>portal-next-in-platform-image</c>) — so a null argument KEEPS what the record states, and an
    /// EMPTY <paramref name="image"/> CLEARS a stated one: that is how a record moves from a pinned
    /// override to the bundled front end (the override's replicas and origin go with it).
    /// </summary>
    public static DeploymentContent WithPortalNext(this DeploymentContent d, bool enabled = true, string? image = null, int? replicas = null, string? portalOrigin = null)
    {
        var p = d.PortalNext ?? new PortalNextSpec();
        if (image is { Length: 0 })
            return d with { PortalNext = new PortalNextSpec { Enabled = enabled } };
        return d with { PortalNext = p with { Enabled = enabled, Image = image ?? p.Image, Replicas = replicas ?? p.Replicas, PortalOrigin = portalOrigin ?? p.PortalOrigin } };
    }

    /// <summary>Startup probe cadence and the failure threshold (their product is the startup budget).</summary>
    public static DeploymentContent WithStartupProbe(this DeploymentContent d, int? periodSeconds = null, int? timeoutSeconds = null, int? failureThreshold = null)
    {
        var p = d.StartupProbe ?? new StartupProbeSpec();
        return d with
        {
            StartupProbe = p with
            {
                PeriodSeconds = periodSeconds ?? p.PeriodSeconds,
                TimeoutSeconds = timeoutSeconds ?? p.TimeoutSeconds,
                FailureThreshold = failureThreshold ?? p.FailureThreshold,
            },
        };
    }

    /// <summary>Rollout drain: how long a pod keeps serving after the stop signal, and the shutdown margin.</summary>
    public static DeploymentContent WithDrain(this DeploymentContent d, int? drainSeconds = null, int? shutdownMarginSeconds = null)
    {
        var s = d.Drain ?? new DrainSpec();
        return d with { Drain = s with { DrainSeconds = drainSeconds ?? s.DrainSeconds, ShutdownMarginSeconds = shutdownMarginSeconds ?? s.ShutdownMarginSeconds } };
    }

    /// <summary>The storage layout (backend, data root, content path, graph storage, …) as a transform of the current one.</summary>
    public static DeploymentContent WithStorageLayout(this DeploymentContent d, Func<StorageLayout, StorageLayout> configure) =>
        d with { Storage = configure(d.Storage ?? new StorageLayout()) };

    /// <summary>Object storage account name and the secret NAME of its connection string.</summary>
    public static DeploymentContent WithStorageAccount(this DeploymentContent d, string? account, string? connectionSecret = null) =>
        d with { StorageAccount = account, StorageConnectionSecret = connectionSecret ?? d.StorageConnectionSecret };

    /// <summary>A language gate sidecar (<c>python</c>, <c>node</c>, …).</summary>
    public static DeploymentContent WithGate(this DeploymentContent d, string language, string? image = null, string? address = null, bool enabled = true)
    {
        var existing = d.Gates.FirstOrDefault(g => string.Equals(g.Language, language, StringComparison.OrdinalIgnoreCase));
        var gate = (existing ?? new GateSpec { Language = language }) with { Image = image ?? existing?.Image, Address = address ?? existing?.Address, Enabled = enabled };
        return d with { Gates = existing is null ? d.Gates.Add(gate) : d.Gates.Replace(existing, gate) };
    }

    // ── secrets by NAME ─────────────────────────────────────────────────────────────────────────

    /// <summary>The Key Vault this instance's secrets are NAMED in, and the per-instance name prefix.</summary>
    public static DeploymentContent WithKeyVault(this DeploymentContent d, string vault, string? prefix = null) =>
        d with { KeyVault = vault, KeyVaultSecretPrefix = prefix ?? d.KeyVaultSecretPrefix };

    /// <summary>
    /// This deployment's OWN self-update announcement key, by vault object NAME (Plugins#1913,
    /// Doc/Architecture/SelfUpdateAnnouncementKey). Declaring it also binds the record: the control
    /// plane then accepts a self-update announcement for it only when signed with this key. The
    /// mounts that deliver the value (<c>Hosting__ControlInbox__Secret</c> on this instance,
    /// <c>Hosting__PlatformWebhookSecret__{id}</c> on the control instance) are ordinary
    /// <see cref="Map"/> entries; this renders nothing by itself.
    /// </summary>
    public static DeploymentContent WithAnnouncementKeySecret(this DeploymentContent d, string? vaultSecret) =>
        d with { AnnouncementKeySecret = vaultSecret };

    /// <summary>
    /// The key the control lane uses for this deployment, by vault object NAME
    /// (Doc/Architecture/ControlLane). Declaring it binds the record: the control instance sends lane
    /// requests to this instance only while it is declared. The mounts (<c>ControlLane__Key</c> on
    /// this instance, <c>Hosting__PlatformWebhookSecret__{id}</c> on the control instance) are
    /// ordinary <see cref="Map"/> entries; this renders nothing by itself.
    /// </summary>
    public static DeploymentContent WithControlLaneKeySecret(this DeploymentContent d, string? vaultSecret) =>
        d with { ControlLaneKeySecret = vaultSecret };

    /// <summary>
    /// The chart-owned Key Vault secret class: which vault objects land under which configuration
    /// keys (names only, never values). <paramref name="map"/> receives the class to extend with
    /// <see cref="Map"/>.
    /// </summary>
    public static DeploymentContent WithKeyVaultSecrets(
        this DeploymentContent d,
        Func<KeyVaultSecretsSpec, KeyVaultSecretsSpec> map,
        string? vaultName = null, string? tenantId = null, string? identityClientId = null,
        string? className = null, string? syncedSecret = null, string? volumeName = null, string? mountPath = null)
    {
        var s = d.KeyVaultSecrets ?? new KeyVaultSecretsSpec();
        s = s with
        {
            VaultName = vaultName ?? s.VaultName ?? d.KeyVault,
            TenantId = tenantId ?? s.TenantId,
            IdentityClientId = identityClientId ?? s.IdentityClientId,
            Name = className ?? s.Name,
            SyncedSecret = syncedSecret ?? s.SyncedSecret,
            VolumeName = volumeName ?? s.VolumeName,
            MountPath = mountPath ?? s.MountPath,
        };
        return d with { KeyVaultSecrets = map(s) };
    }

    /// <summary>Maps one configuration key onto a vault object NAME (an object may feed several keys).</summary>
    public static KeyVaultSecretsSpec Map(this KeyVaultSecretsSpec s, string key, string vaultSecret) =>
        s with { Secrets = s.Secrets.Add(new KeyVaultSecretRef { Key = key, VaultSecret = vaultSecret }) };

    /// <summary>An additional (second, third, …) Key Vault secret class.</summary>
    public static DeploymentContent WithKeyVaultSecretClass(this DeploymentContent d, KeyVaultSecretsSpec secretClass) =>
        d with { KeyVaultSecretClasses = d.KeyVaultSecretClasses.Add(secretClass) };

    /// <summary>Keys the chart's own Secret supplies from the Key Vault values half (names only).</summary>
    public static DeploymentContent WithVaultValuesKeys(this DeploymentContent d, params string[] keys) =>
        d with { VaultValuesKeys = d.VaultValuesKeys.AddRange(keys) };

    /// <summary>A legacy hand-made SecretProviderClass mount, by name.</summary>
    public static DeploymentContent WithSecretMount(this DeploymentContent d, string volumeName, string secretProviderClass, string syncedSecret, string mountPath) =>
        d with { SecretMounts = d.SecretMounts.Add(new KeyVaultSecretMount { VolumeName = volumeName, SecretProviderClass = secretProviderClass, SyncedSecret = syncedSecret, MountPath = mountPath }) };

    /// <summary>Records an inline env entry that exists on the live Deployment (declarative — renders nothing).</summary>
    public static DeploymentContent WithInlineEnv(this DeploymentContent d, string key, string? value = null, bool isSecret = false, string? shadows = null, bool? agreesWithShadowed = null, string? reason = null) =>
        d with { InlineEnv = d.InlineEnv.Add(new InlineEnvOverride { Key = key, Value = value, IsSecret = isSecret, Shadows = shadows, AgreesWithShadowed = agreesWithShadowed, Reason = reason }) };

    /// <summary>
    /// Records a pod volume (and its mounts) that exists only on the live Deployment (declarative — renders
    /// nothing). With <paramref name="retiredBy"/> set, Reconcile removes it once nothing renders it or reads
    /// <paramref name="mountPath"/>. Appends, like <see cref="WithInlineEnv"/>: one entry per pod volume
    /// name is the caller's contract, and the retirement remedy refuses a volume retired twice by name
    /// rather than choosing between two entries.
    /// </summary>
    public static DeploymentContent WithLiveOnlyVolume(this DeploymentContent d, string name, string mountPath, string? source = null, string? reason = null, string? retiredBy = null) =>
        d with { LiveOnlyVolumes = d.LiveOnlyVolumes.Add(new LiveOnlyVolume { Name = name, MountPath = mountPath, Source = source, Reason = reason, RetiredBy = retiredBy }) };

    // ── sign-in, email, integrations ────────────────────────────────────────────────────────────

    /// <summary>Sign-in providers by CLIENT ID (secrets are Key Vault names, mapped separately).</summary>
    public static DeploymentContent WithSignIn(
        this DeploymentContent d,
        string? provider = null,
        string? microsoftClientId = null, string? microsoftTenantId = null,
        string? googleClientId = null, string? linkedInClientId = null, string? appleClientId = null,
        bool? enableDevLogin = null)
    {
        var s = d.SignIn ?? new SignInSpec();
        return d with
        {
            SignIn = s with
            {
                Provider = provider ?? s.Provider,
                MicrosoftClientId = microsoftClientId ?? s.MicrosoftClientId,
                MicrosoftTenantId = microsoftTenantId ?? s.MicrosoftTenantId,
                GoogleClientId = googleClientId ?? s.GoogleClientId,
                LinkedInClientId = linkedInClientId ?? s.LinkedInClientId,
                AppleClientId = appleClientId ?? s.AppleClientId,
                EnableDevLogin = enableDevLogin ?? s.EnableDevLogin,
            },
        };
    }

    /// <summary>Outbound (and optionally inbound) email through Microsoft Graph — the non-secret half.</summary>
    public static DeploymentContent WithEmail(
        this DeploymentContent d,
        bool enabled = true,
        string? mailboxAddress = null, string? clientId = null, string? tenantId = null,
        bool? useManagedIdentity = null, bool? inboundEnabled = null, string? webhookBaseUrl = null, string? inboundForwardAddress = null)
    {
        var e = d.Email ?? new EmailSpec();
        return d with
        {
            Email = e with
            {
                Enabled = enabled,
                MailboxAddress = mailboxAddress ?? e.MailboxAddress,
                ClientId = clientId ?? e.ClientId,
                TenantId = tenantId ?? e.TenantId,
                UseManagedIdentity = useManagedIdentity ?? e.UseManagedIdentity,
                InboundEnabled = inboundEnabled ?? e.InboundEnabled,
                WebhookBaseUrl = webhookBaseUrl ?? e.WebhookBaseUrl,
                InboundForwardAddress = inboundForwardAddress ?? e.InboundForwardAddress,
            },
        };
    }

    /// <summary>The GitHub App identity the instance acts as.</summary>
    public static DeploymentContent WithGitHubApp(this DeploymentContent d, string clientId, string installationId, string? installationOwner = null) =>
        d with { GitHubApp = new GitHubAppIdentity { ClientId = clientId, InstallationId = installationId, InstallationOwner = installationOwner ?? d.GitHubApp?.InstallationOwner } };

    /// <summary>
    /// The App a CONTROL instance dispatches THIS deployment's pipelines as — a client estate's own
    /// App, installed on that client's config repository only. The PEM never passes through here:
    /// <paramref name="privateKeySecret"/> names the Key Vault object, and
    /// <paramref name="privateKeyConfigKey"/> the key the control instance reads it from. Both may
    /// be left to their derived defaults (<c>{keyVaultSecretPrefix}GitHub-App-PrivateKey</c> and
    /// <c>GitHub__Apps__{id}__PrivateKey</c>).
    /// </summary>
    public static DeploymentContent WithOpsGitHubApp(
        this DeploymentContent d,
        string clientId,
        string? installationId = null,
        string? installationOwner = null,
        string? privateKeySecret = null,
        string? privateKeyConfigKey = null) =>
        d with
        {
            OpsGitHubApp = new GitHubAppIdentity
            {
                ClientId = clientId,
                InstallationId = installationId ?? d.OpsGitHubApp?.InstallationId,
                InstallationOwner = installationOwner ?? d.OpsGitHubApp?.InstallationOwner,
                PrivateKeySecret = privateKeySecret ?? d.OpsGitHubApp?.PrivateKeySecret,
                PrivateKeyConfigKey = privateKeyConfigKey ?? d.OpsGitHubApp?.PrivateKeyConfigKey,
            },
        };

    /// <summary>The LinkedIn client id the Social plugin posts with.</summary>
    public static DeploymentContent WithSocialLinkedIn(this DeploymentContent d, string? clientId) => d with { SocialLinkedInClientId = clientId };

    /// <summary>AI providers and model tiers, as a transform of the current block (see the <c>AiProviders</c> helpers).</summary>
    public static DeploymentContent WithAi(this DeploymentContent d, Func<AiProviders, AiProviders> configure) =>
        d with { Ai = configure(d.Ai ?? new AiProviders()) };

    /// <summary>OpenRouter models (and optionally an endpoint / order).</summary>
    public static AiProviders OpenRouter(this AiProviders a, IEnumerable<string> models, string? endpoint = null, int? order = null, bool? enabled = null) =>
        a with { OpenRouter = Provider(a.OpenRouter, models, endpoint, order, enabled) };

    /// <summary>OpenRouter's EU route: models on the EU endpoint (optionally an endpoint override), the account key by reference.</summary>
    public static AiProviders OpenRouterEU(this AiProviders a, IEnumerable<string> models, string? endpoint = null) =>
        a with { OpenRouterEU = Provider(a.OpenRouterEU, models, endpoint, null, null) };

    /// <summary>The processing region every model this instance serves must satisfy (e.g. <c>Eu</c>); null/blank clears it.</summary>
    public static AiProviders RequiredDataResidency(this AiProviders a, string? region) =>
        a with { RequiredDataResidency = string.IsNullOrWhiteSpace(region) ? null : region.Trim() };

    /// <summary>Anthropic models behind an endpoint (an Azure AI Foundry Anthropic endpoint, or Anthropic's own).</summary>
    public static AiProviders Anthropic(this AiProviders a, IEnumerable<string> models, string? endpoint = null, int? order = null, bool? enabled = null) =>
        a with { Anthropic = Provider(a.Anthropic, models, endpoint, order, enabled) };

    /// <summary>Azure AI Foundry models.</summary>
    public static AiProviders AzureFoundry(this AiProviders a, IEnumerable<string> models, string? endpoint = null, int? order = null, bool? enabled = null) =>
        a with { AzureFoundry = Provider(a.AzureFoundry, models, endpoint, order, enabled) };

    /// <summary>Azure AI Services models.</summary>
    public static AiProviders AzureAis(this AiProviders a, IEnumerable<string> models, string? endpoint = null, int? order = null, bool? enabled = null) =>
        a with { AzureAis = Provider(a.AzureAis, models, endpoint, order, enabled) };

    /// <summary>
    /// Which model serves each tier, by the instance's tier-node names (Plugins#4862) — a tier left
    /// null keeps what the record already names.
    /// </summary>
    public static AiProviders TierModels(this AiProviders a, string? chat = null, string? reasoning = null, string? coding = null, string? utility = null, string? review = null)
    {
        var t = a.Tiers ?? new ModelTiers();
        return a with
        {
            Tiers = t with
            {
                Chat = chat ?? t.Chat,
                Reasoning = reasoning ?? t.Reasoning,
                Coding = coding ?? t.Coding,
                Utility = utility ?? t.Utility,
                Review = review ?? t.Review,
            },
        };
    }

    /// <summary>
    /// OBSOLETE forwarder, removed in 4ba41fe5da and restored so in-mesh source compiled against the older
    /// surface still builds within major 4: <paramref name="heavy"/> is <c>coding</c>, <paramref name="standard"/>
    /// is <c>reasoning</c>, <paramref name="light"/> is <c>chat</c>. Use <see cref="TierModels"/>.
    /// </summary>
    [Obsolete("Tiers(heavy, standard, light, utility) was removed in 4ba41fe5da; use TierModels(chat, reasoning, coding, utility, review).", error: false)]
    public static AiProviders Tiers(this AiProviders a, string? heavy = null, string? standard = null, string? light = null, string? utility = null) =>
        a.TierModels(chat: light, reasoning: standard, coding: heavy, utility: utility);

    private static ModelProvider Provider(ModelProvider? current, IEnumerable<string> models, string? endpoint, int? order, bool? enabled)
    {
        var p = current ?? new ModelProvider();
        return p with
        {
            Models = p.Models.AddRange(models),
            Endpoint = endpoint ?? p.Endpoint,
            Order = order ?? p.Order,
            Enabled = enabled ?? p.Enabled,
        };
    }

    // ── operations ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The hosting operator this instance runs actions through (the control instance sets it).</summary>
    public static DeploymentContent WithOperator(this DeploymentContent d, bool enabled = true, string? ns = null, string? serviceAccount = null, string? image = null, IEnumerable<KeyValuePair<string, string>>? environment = null)
    {
        var o = d.Operator ?? new HostingOperatorSpec();
        var env = o.Environment;
        foreach (var (k, v) in environment ?? Enumerable.Empty<KeyValuePair<string, string>>()) env = env.SetItem(k, v);
        return d with { Operator = o with { Enabled = enabled, Namespace = ns ?? o.Namespace, ServiceAccount = serviceAccount ?? o.ServiceAccount, Image = image ?? o.Image, Environment = env } };
    }

    /// <summary>
    /// Which executor runs this instance's lifecycle actions, <c>Job</c> (the in-cluster operator
    /// Job that <see cref="WithOperator"/> arms) or <c>Actions</c> (<c>aks-ops.yml</c> through the
    /// GitHub App, which runs with the operator disabled), and the one user id that may approve its
    /// own request. Leaves <see cref="HostingOperatorSpec.Enabled"/> as it is. Anything but Job or
    /// Actions throws: the portal reads every other value as Job, so a misspelling would silently
    /// keep the path this switch exists to leave. The maintainer is trimmed: null keeps the current
    /// one, blank clears it.
    /// </summary>
    public static DeploymentContent WithOperatorExecutor(this DeploymentContent d, string executor, string? maintainer = null)
    {
        if (!HostingOperatorSpec.TryCanonicalExecutor(executor, out var canonical) || canonical is null)
            throw new ArgumentException($"operator executor '{executor}' is neither Job nor Actions", nameof(executor));
        var o = d.Operator ?? new HostingOperatorSpec();
        var who = maintainer is null ? o.Maintainer : string.IsNullOrWhiteSpace(maintainer) ? null : maintainer.Trim();
        return d with { Operator = o with { Executor = canonical, Maintainer = who } };
    }

    /// <summary>The container registry this instance HOSTS (the public instance only).</summary>
    public static DeploymentContent WithRegistry(this DeploymentContent d, Func<RegistrySpec, RegistrySpec> configure) =>
        d with { Registry = configure(d.Registry ?? new RegistrySpec()) };

    /// <summary>OTLP telemetry export.</summary>
    public static DeploymentContent WithTelemetry(this DeploymentContent d, string? otlpEndpoint, string? otlpProtocol = null) =>
        d with { Telemetry = new TelemetrySpec { OtlpEndpoint = otlpEndpoint, OtlpProtocol = otlpProtocol ?? d.Telemetry?.OtlpProtocol } };

    /// <summary>Where this instance's database backups go (a <c>Hosting/BackupStore</c> path).</summary>
    public static DeploymentContent WithBackupStore(this DeploymentContent d, string? backupStore) => d with { BackupStore = backupStore };

    /// <summary>Idle policy in days (null = never).</summary>
    public static DeploymentContent WithIdlePolicy(this DeploymentContent d, int? suspendAfterDays, int? teardownAfterDays = null) =>
        d with { IdleSuspendDays = suspendAfterDays, IdleTeardownDays = teardownAfterDays };

    /// <summary>The grace period a suspended instance keeps its data for.</summary>
    public static DeploymentContent WithGracePeriod(this DeploymentContent d, int days) => d with { GracePeriodDays = days };

    /// <summary>A webhook inbox slot: the target path and the configuration key holding its HMAC secret.</summary>
    public static DeploymentContent WithWebhookInbox(this DeploymentContent d, string target, string? secretConfigKey = null) =>
        d with { WebhookInbox = d.WebhookInbox.Add(new WebhookInboxSlot { Target = target, SecretConfigKey = secretConfigKey }) };

    /// <summary>
    /// A declared access grant (Doc/Architecture/DeclaredAccessGrants): <paramref name="role"/> on <paramref name="scope"/>
    /// (<c>/</c> = the instance root) for exactly one subject — a <paramref name="user"/>, a <paramref name="group"/> or
    /// <paramref name="allMembers"/> (every signed-in user of the instance).
    /// </summary>
    public static DeploymentContent WithAccessGrant(this DeploymentContent d, string scope, string role,
        string? user = null, string? group = null, bool allMembers = false) =>
        d with { AccessGrants = d.AccessGrants.Add(new AccessGrantDeclaration
        {
            Scope = scope, Role = role, To = new AccessGrantSubject { User = user, Group = group, AllMembers = allMembers },
        }) };

    /// <summary>The advanced rung: one portal configuration key (<c>Section__Key</c>) beyond the typed surface.</summary>
    public static DeploymentContent WithPortalConfig(this DeploymentContent d, string key, string value) =>
        d with { ExtraPortalConfig = d.ExtraPortalConfig.SetItem(key, value) };

    /// <summary>Several portal configuration keys at once (merged).</summary>
    public static DeploymentContent WithPortalConfig(this DeploymentContent d, IEnumerable<KeyValuePair<string, string>> entries)
    {
        var map = d.ExtraPortalConfig;
        foreach (var (k, v) in entries) map = map.SetItem(k, v);
        return d with { ExtraPortalConfig = map };
    }
}
