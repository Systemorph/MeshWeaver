// The Deployment record — the ONE input every renderer reads (Helm via the Hosting module, the Aspire adapter, the portal binding its own record from configuration). Moved out of the in-mesh Hosting module (MeshWeaver.Plugins Hosting/Deployment/Source) on 2026-09-08, byte-compatible on the wire ($type + camelCase). Zero MeshWeaver dependencies by design: this assembly rides the published Aspire package.
using System.Collections.Immutable;
using System.ComponentModel;
using System;
using System.Text.Json.Serialization;

namespace MeshWeaver.Deployment;

/// <summary>
/// Content of an Hosting/Deployment node — one operated MeshWeaver installation (a namespace on a
/// cluster, its host, its database). This is the INTENDED state, recorded in git; what the cluster
/// actually runs is read live and compared against it (see <c>DeploymentLayoutAreas</c>).
///
/// Immutable; every mutation goes through <c>workspace.GetMeshNodeStream(path).Update(...)</c>.
///
/// 🚨 NOTHING SECRET GOES IN HERE. These nodes sync to a git repository, so they carry only
/// identifiers and topology — never connection strings, client secrets, or Key Vault VALUES. The
/// Key Vault fields below name secrets; they never hold them.
/// </summary>
public record DeploymentContent
{
    /// <summary>Public host the portal serves on (e.g. "memex.systemorph.com"). Null → not routed yet.</summary>
    public string? Host { get; init; }

    /// <summary>Kubernetes namespace. Conventionally the same token as the node id.</summary>
    public string? Namespace { get; init; }

    /// <summary>Cluster the namespace lives on (e.g. "memexaks-cluster").</summary>
    public string? Cluster { get; init; }

    /// <summary>Database name on the shared PostgreSQL server — one database per deployment.</summary>
    public string? Database { get; init; }

    /// <summary>PostgreSQL server hosting <see cref="Database"/> (e.g. "memexaks-pg"). Name only.</summary>
    public string? DatabaseServer { get; init; }

    /// <summary>Container image repository this deployment pulls (e.g. "meshweaver.azurecr.io/memex-portal-ai").</summary>
    public string? ImageRepository { get; init; }

    /// <summary>
    /// Image tag this deployment is INTENDED to run. Empty means "whatever the self-updater picks",
    /// which is the normal state — pin it only to hold a deployment back deliberately.
    /// The tag actually running is read from the cluster, never stored here.
    /// </summary>
    public string? PinnedImageTag { get; init; }

    /// <summary>
    /// The Kubernetes Secret (type <c>kubernetes.io/dockerconfigjson</c>) in the instance's own
    /// namespace that the pods present when they pull <see cref="ImageRepository"/>. A NAME only —
    /// the credential inside it is the instance's plugin-registry key, written by the provision's
    /// <c>hosting-pull-secret</c> step from the vault object <c>hosting-kv-ensure</c> already
    /// requires. Blank → none: the fleet's ACR pull rides the node identity, so an instance on
    /// <c>meshweaver.azurecr.io</c> states nothing here.
    ///
    /// <para>🚨 The rule the fleet follows (maintainer directive, 2026-09-08): every installation
    /// EXCEPT the one serving the images pulls them from that portal's <c>/v2</c> — the
    /// read-through mirror — instead of ACR, at creation and on every self-update. The mirror
    /// instance itself stays on ACR, because a portal cannot serve the image that boots it. So a
    /// record whose <see cref="ImageRepository"/> names a registry other than ACR MUST name this
    /// Secret (<c>HelmValues.Problems</c> refuses it otherwise): without one the very first pull
    /// answers 401 and the instance never starts. It renders as <c>portal.imagePullSecret</c>,
    /// and the registry host of the repository renders as <c>selfUpdate.registry</c> so the
    /// self-updater polls and rolls against the same registry the pods pull from.</para>
    /// </summary>
    [Description("Image pull Secret name in the instance namespace — required when the image registry is not ACR")]
    public string? ImagePullSecret { get; init; }

    /// <summary>The PLATFORM image self-update policy: Continuous (default), Stable, or None — or
    /// <c>InstanceAdmin</c> (<see cref="DeploymentPortalConfig.InstanceAdminUpdatePolicy"/>), which hands
    /// the policy to the instance's own administrators and renders nothing. Governs the image roll only.</summary>
    public string? UpdatePolicy { get; init; }

    /// <summary>
    /// The version PATTERN the platform self-update follows under <c>Continuous</c> — a glob over the
    /// registry tag, e.g. <c>3.0.0-ci*</c> (the fleet's line while no clean release above 3.0.0
    /// exists). <c>Continuous</c> without a pattern is Stable (clean releases only).
    ///
    /// <para>🚨 This and <see cref="UpdatePolicy"/> render as <c>SelfUpdate__DefaultPolicy</c> /
    /// <c>SelfUpdate__DefaultPattern</c>. The self-updater seeds them onto <c>Admin/UpdatePolicy</c>
    /// when that node is created and, when <see cref="UpdatePolicy"/> is set, converges an EXISTING
    /// node's policy and pattern to them at every start (policy
    /// <c>self-update-record-authoritative</c>). With no policy declared, the node is edited on the
    /// instance (Settings → Updates). Maintainer, 2026-09-19: <i>"need to put this to the config where we start"</i>, after
    /// memex-cloud sat frozen for a week on a policy node that had no <c>policy</c> field at all.</para>
    /// </summary>
    [Description("Version pattern the Continuous self-update follows, e.g. 3.0.0-ci* — seeds Admin/UpdatePolicy and, with a declared policy, is kept on it at every start")]
    public string? UpdatePattern { get; init; }

    /// <summary>
    /// A precondition on WHEN this deployment takes a candidate image — see <see cref="MeshWeaver.Deployment.RollGate"/>.
    /// Null (the default) ⇒ no gate: the deployment rolls exactly as it did before the field existed.
    /// It names no tag, so it never narrows <see cref="UpdatePattern"/>; the control plane reads it
    /// to hold a routed roll until the named deployments have converged and soaked, and to refuse
    /// that roll the unattended lane.
    /// </summary>
    [Description("Roll gate — take a build only after the named deployments converged and soaked, always with approval")]
    public RollGate? RollGate { get; init; }

    /// <summary>
    /// The DEFAULT per-package (module) update policy this instance seeds onto every install
    /// record it creates — <c>Auto</c> (track the registry unattended), <c>Notify</c> (remind,
    /// a person clicks Update) or <c>None</c> (pinned). Renders as
    /// <c>PluginCatalog__DefaultUpdatePolicy</c>. Separate from <see cref="UpdatePolicy"/> on
    /// purpose: an instance may pin its platform and still track its modules, or the reverse.
    /// A package's own record stays the runtime authority once installed.
    /// </summary>
    [Description("Default per-module update policy seeded at install: Auto, Notify or None")]
    public string? ModuleUpdatePolicy { get; init; }

    /// <summary>Who this deployment is for — a customer name, or "Systemorph" for our own.</summary>
    public string? Owner { get; init; }

    /// <summary>What it is for, in one line. Shown in the overview.</summary>
    public string? Purpose { get; init; }

    /// <summary>True when this deployment serves the plugin registry other deployments read from.</summary>
    public bool IsPluginRegistry { get; init; }

    /// <summary>
    /// The id this deployment is REGISTERED under at the plugin registry — the value its
    /// <c>PluginCatalog__InstanceId</c> carries and the <c>MeshWeaverInstance</c> record's id. Blank
    /// means the deployment id (the fleet's convention: <c>memex</c>, <c>memex-cloud</c>). A key
    /// rotation adopts the new hash on THIS instance, so a mismatch here rotates the wrong instance
    /// out from under a running portal — state it when the two differ.
    /// </summary>
    [Description("Instance id at the plugin registry — blank means the deployment id")]
    public string? RegistryInstanceId { get; init; }

    // ───────────────────────────── the deployment KIND and the host joins ─────────────────────────────
    // Plugins Hosting/MacStudioFleet §2: a Mac Studio is ONE record in the control instance's registry
    // (Deployments/<mac>, kind mac-host), and its id is the key every satellite (execution queue, module
    // inventory, status) is filed under. The joins below carry what were free-text slugs kept equal by
    // hand; RegistryInstanceId above is the registry join. All are INIT PROPERTIES on purpose: an
    // optional primary-constructor parameter would replace the record's signature and break every
    // module compiled against it.

    /// <summary>The <see cref="Kind"/> of a Mac Studio host record (Plugins Hosting/MacStudioFleet §2).</summary>
    public const string MacHostKind = "mac-host";

    /// <summary>
    /// What KIND of deployment this record describes. Null — every record before this field — is an
    /// AKS instance: a namespace on a cluster, observed through the cluster's metrics, exactly as
    /// before. <c>mac-host</c> (<see cref="MacHostKind"/>) is a Mac Studio host: the fleet watch does
    /// not sample it from the cluster, and its status is written by the authenticated heartbeat path.
    /// </summary>
    [Description("Deployment kind — blank is an AKS instance, mac-host a Mac Studio host")]
    public string? Kind { get; init; }

    /// <summary>
    /// True when <see cref="Kind"/> names a Mac Studio host (<see cref="MacHostKind"/>, trimmed,
    /// case-insensitive). A derivation, never a field: not serialized, so a record at rest carries
    /// only <see cref="Kind"/>.
    /// </summary>
    [JsonIgnore]
    public bool IsMacHost => string.Equals(Kind?.Trim(), MacHostKind, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The machine this record IS — a hardware serial or a stable machine id. Set on a
    /// <see cref="MacHostKind"/> record; null on an AKS instance, which is a namespace, not a
    /// machine. An identifier, never a credential.
    /// </summary>
    [Description("Machine id of a host record (hardware serial or stable machine id)")]
    public string? Machine { get; init; }

    /// <summary>The host's node name on the private network. Null when the record is not on it.</summary>
    [Description("Node name on the private network")]
    public string? NetworkName { get; init; }

    /// <summary>
    /// The instances that live ON this host — their deployment ids, the host's local control
    /// instance first. Null states nothing (an AKS instance, or a host whose instances are not listed
    /// yet); an empty list says the host runs none.
    /// </summary>
    [Description("Instances on this host (deployment ids, the local control instance first)")]
    public ImmutableList<string>? Instances { get; init; }

    /// <summary>
    /// Where this host is DECLARED to stand (<see cref="HostSite"/>) — set on a <see cref="MacHostKind"/>
    /// record whose machine was placed at a known site, e.g. handed to a client as its dedicated machine.
    /// Null (the default, and every record before this field) declares no site: the fleet board says
    /// "no site declared" and compares nothing. What the control instance OBSERVES — the approximate
    /// location of the heartbeat's egress address — lives on the host's status, never here
    /// (Plugins Hosting/MacStudioFleet §2c).
    /// </summary>
    [Description("Declared site of a host record — the premises the machine stands in")]
    public HostSite? Site { get; init; }

    /// <summary>
    /// Whether the control instance hands this HOST fleet build jobs. Null (the default) states nothing:
    /// the host takes what its owner's heartbeat opt-in accepts, exactly as before the field. <c>false</c>
    /// declines them on the control side whatever the heartbeat advertises — a claim naming this machine
    /// is refused by name — while the host stays enrolled, keeps reporting its signed heartbeat and stays
    /// device-managed. It is the record-level switch for a machine handed to a client, and it never turns
    /// jobs ON: <c>true</c> is the same as null, since only the owner's opt-in can offer the machine
    /// (Plugins Hosting/MacStudioFleet §2c, Hosting/BackLease §13.2).
    /// </summary>
    [Description("False: control hands this host no fleet build jobs, whatever its heartbeat opt-in says")]
    public bool? AcceptsFleetJobs { get; init; }

    /// <summary>Lifecycle: Planned, Live, Suspended, Decommissioned. Null is treated as Live.</summary>
    public string? Status { get; init; }

    /// <summary>Key Vault holding this deployment's secrets (e.g. "Systemorph"). NAME only.</summary>
    public string? KeyVault { get; init; }

    /// <summary>Prefix its Key Vault secrets share (e.g. "memex-"). A prefix, never a value.</summary>
    public string? KeyVaultSecretPrefix { get; init; }

    /// <summary>
    /// Key Vault secret NAME of this deployment's OWN announcement key (MeshWeaver.Plugins#1913) —
    /// e.g. <c>fabrikam-Hosting-AnnouncementKey</c>. A NAME, never a value. The same vault object is
    /// mounted twice: into this deployment's pod as <c>Hosting__ControlInbox__Secret</c> (so its
    /// self-updater signs with it) and into the control instance as
    /// <c>Hosting__PlatformWebhookSecret__{deploymentId}</c> (so the inbox can verify it).
    ///
    /// <para>🚨 Declaring it is also a BINDING: the control plane then accepts a self-update
    /// announcement naming this record ONLY when it verifies with this record's own key — never with
    /// the fleet-wide inbox secret — and that key authorises nothing but this record's self-update
    /// events (never a build fact, a triage event or an operations callback). Blank keeps the
    /// fleet-secret path this record used before (Doc/Architecture/SelfUpdateAnnouncementKey).</para>
    /// </summary>
    [Description("Key Vault secret NAME of this deployment's own self-update announcement key")]
    public string? AnnouncementKeySecret { get; init; }

    /// <summary>
    /// Key Vault secret NAME of the key the CONTROL LANE uses for this deployment
    /// (Doc/Architecture/ControlLane) — e.g. <c>memexcloud-Hosting-ControlLaneKey</c>. A NAME, never
    /// a value. The same vault object is mounted twice: into this deployment's pod as
    /// <c>ControlLane__Key</c> (which ARMS the lane there) and into the control instance as
    /// <c>Hosting__PlatformWebhookSecret__{deploymentId}</c> (the deployment's own key slot, which
    /// signs requests to it and verifies its reports).
    ///
    /// <para>🚨 Declaring it is the BINDING: the control instance sends a lane request to this
    /// record's instance only when the record claims the key — a key the record does not claim
    /// authorises nothing. Because the control instance holds ONE key per deployment in that slot, a
    /// record that also declares <see cref="AnnouncementKeySecret"/> must name the SAME object.</para>
    /// </summary>
    [Description("Key Vault secret NAME of the key the control lane signs requests to this deployment with")]
    public string? ControlLaneKeySecret { get; init; }

    /// <summary>Grafana base URL for this deployment's logs. Empty → no logs link in the overview.</summary>
    public string? GrafanaBaseUrl { get; init; }

    /// <summary>
    /// Path, relative to the repository root, of the per-environment cluster config for this
    /// deployment (e.g. "deployments/aks/memex"). Lets the overview link a record to the files that
    /// realise it.
    /// </summary>
    public string? ConfigPath { get; init; }

    /// <summary>
    /// URL of the git repository holding this deployment's config and this record itself
    /// (e.g. "https://github.com/Systemorph/Memex"). With <see cref="ConfigPath"/> it lets the
    /// record link straight to the files that realise it.
    /// </summary>
    public string? Repository { get; init; }

    /// <summary>Free-form operator notes (markdown) — quirks, migrations, anything worth knowing.</summary>
    public string? Notes { get; init; }

    // ───────────────────────────────── the instance spec ─────────────────────────────────
    // What it takes to CREATE this deployment, not merely to describe one that exists. Every
    // field below is read by Hosting/InstanceAction when it provisions or tears the instance
    // down; recording them is what makes an instance reproducible by someone other than whoever
    // built the last one.

    /// <summary>
    /// The plugin repositories this instance mounts. Empty means the instance comes up with NO
    /// plugins and its Plugin Catalog reads "not configured" — a legitimate state for a bare
    /// deployment, and a silent surprise for any other, which is why it is recorded rather than
    /// assumed. Rendered into the portal's own <c>PluginCatalog</c> configuration by
    /// <see cref="DeploymentPortalConfig.ConfigurationEntries"/>.
    /// </summary>
    public ImmutableList<PluginRepoMount> PluginRepos { get; init; } = ImmutableList<PluginRepoMount>.Empty;

    /// <summary>
    /// Packages a FRESH instance seeds itself with. Package ids (<c>Edu</c>) or explicit
    /// <c>Source/Package</c> patterns (<c>Plugins/Edu</c>, <c>Plugins/*</c>); a bare id is qualified
    /// against <see cref="PluginRepos"/>, because the catalog matches source-scoped and FAILS CLOSED
    /// on an unqualified one. Rendered into <c>PluginCatalog:InstallByDefault</c>, which the portal
    /// seeds once per package. 🚨 A list that names packages only (no <c>Source/*</c>) is an
    /// EXPLICIT set: the instance installs exactly those and what they declare in <c>requires</c>,
    /// and the registry's <c>preInstalled</c> baseline is NOT added on top unless
    /// <c>PluginCatalog:InstallPreInstalledPackages=true</c> says so (policy
    /// <c>declared-package-set-is-exact</c>). An empty list, or one with a whole-source pattern, keeps the baseline.
    /// </summary>
    public ImmutableList<string> PreInstall { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The grants a plugin REGISTRY seeds into every new instance registration — package patterns
    /// (<c>Plugins/*</c>, <c>Education/Edu</c>), the portal's <c>PluginCatalog:DefaultGrants:N</c>.
    /// Read only by a registry (<see cref="IsPluginRegistry"/>): a consumer registers AT a registry
    /// and never mints grants itself. Empty renders nothing, so the chart's default (no seed) stands
    /// and a newly registered instance is granted only what its registration key or an admin adds.
    ///
    /// <para>Rendered on every route from this one declaration (Memex#116): the Helm values'
    /// <c>pluginCatalog.defaultGrants</c>, and <see cref="DeploymentPortalConfig.BootConfigurationEntries"/>
    /// plus the Aspire route's portal keys through <see cref="DeploymentPortalConfig.RegistrySeedEntries"/>
    /// — and only for a record with <see cref="IsPluginRegistry"/>: on any other record the list renders
    /// nothing.
    /// Before it existed the seed lived only in a hand-edited overlay, and a re-render from the record
    /// silently dropped it.</para>
    /// </summary>
    [Description("Grants a plugin registry seeds into every new instance registration (e.g. Plugins/*)")]
    public ImmutableList<string> DefaultGrants { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The single-registry catalog URL (<c>PluginCatalog:RegistryUrl</c>) — the registry whose
    /// <c>/api/plugins</c> this instance consumes when it declares no named consumer mount
    /// (<see cref="PluginRepos"/> without <see cref="PluginRepoMount.IsRegistrySource"/>).
    /// A registry MAY name itself here, and that is not dead configuration: it makes the registry a
    /// consumer of its own catalog (<c>PluginCatalogOptions.EffectiveRegistries</c> — the update
    /// reconciler, the Store's registry section, module refresh and pin audit). Its token half is a
    /// credential and comes from the vault only, never from the record.
    ///
    /// <para>Rendered on every route from this one declaration (Memex#116): the Helm values'
    /// <c>pluginCatalog.registryUrl</c>, and <see cref="DeploymentPortalConfig.BootConfigurationEntries"/>
    /// plus the Aspire route's portal keys through <see cref="DeploymentPortalConfig.RegistryUrlEntries(string?)"/>.
    /// Blank renders nothing. Before it existed the URL lived only in a hand-edited overlay, and a
    /// re-render from the record silently dropped it.</para>
    /// </summary>
    [Description("Single-registry catalog URL this instance consumes (PluginCatalog:RegistryUrl); a registry may name itself")]
    public string? RegistryUrl { get; init; }

    /// <summary>
    /// The other public base URLs of the single registry <see cref="RegistryUrl"/> names — one
    /// registry answering under two names. Rendered as <c>PluginCatalog:RegistryUrlAliases:N</c>
    /// (<see cref="DeploymentPortalConfig.RegistryUrlEntries(string?, System.Collections.Generic.IEnumerable{string}?)"/>),
    /// on every route, and only beside a stated <see cref="RegistryUrl"/>; the portal reads them only
    /// to recognise a module-published wake-up the registry announced under another of its names.
    /// A named consumer mount declares its own (<see cref="PluginRepoMount.Aliases"/>). Empty renders
    /// nothing.
    /// </summary>
    [Description("Other public URLs of the single registry RegistryUrl names (PluginCatalog:RegistryUrlAliases); only the module-published wake-up reads them")]
    public ImmutableList<string> RegistryUrlAliases { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// A plugin REGISTRY's other public base URLs besides its own home URL — a second public name a
    /// separate package service answers on. Rendered as <c>PluginCatalog:HomeUrlAliases:N</c>
    /// (<see cref="DeploymentPortalConfig.HomeUrlAliasEntries"/>), on every route, and ONLY for a
    /// record with <see cref="IsPluginRegistry"/> (a consumer broadcasts nothing). The registry
    /// carries them on every module-published wake-up it sends, so a consumer that configured it
    /// under any of its names recognises the notice. Empty renders nothing.
    /// </summary>
    [Description("A plugin registry's other public URLs (PluginCatalog:HomeUrlAliases), carried on its module-published wake-ups")]
    public ImmutableList<string> HomeUrlAliases { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// Key Vault secret NAME holding the MAIN database connection string. Blank → the convention
    /// <c>{KeyVaultSecretPrefix}db-connection</c> (<see cref="DeploymentPortalConfig.DatabaseSecretName"/>).
    /// A NAME, never a value — the value lives in the vault, written by the provision's
    /// <c>hosting-kv-ensure</c> step or by an operator's hand.
    /// </summary>
    public string? DatabaseConnectionSecret { get; init; }

    /// <summary>
    /// Azure storage account backing this deployment's file shares and content (the PVC storage
    /// class and blob/content storage). NAME only. Blank → the deployment rides the cluster's
    /// shared account, which is the fleet default today.
    /// </summary>
    public string? StorageAccount { get; init; }

    /// <summary>
    /// Key Vault secret NAME holding the MAIN storage account's connection string. Blank → the
    /// convention <c>{KeyVaultSecretPrefix}storage-connection</c>
    /// (<see cref="DeploymentPortalConfig.StorageSecretName"/>). A NAME, never a value — same rule as every
    /// other field here.
    /// </summary>
    public string? StorageConnectionSecret { get; init; }

    /// <summary>
    /// Module assemblies this instance must BOOT — the database driver, the AI engine, the MCP
    /// endpoint (<c>MeshWeaver.Hosting.PostgreSql.dll</c>, <c>MeshWeaver.AI.dll</c>,
    /// <c>MeshWeaver.Mcp.dll</c>, …). Rendered into <c>Modules:Required</c> by
    /// <see cref="DeploymentPortalConfig.ModuleEntries"/>, so a missing module STALLS the rollout instead of
    /// booting green without the feature (the 2026-08-26/27 AI-engine shape).
    ///
    /// <para>🚨 <c>Modules:Required</c> configuration overrides the image's own list BY INDEX —
    /// entry N here replaces the image's entry N, it never appends — and an indexed override
    /// replaces only the entries it NAMES. So this list is NOT the complete required set on its
    /// own (#4476): shorter than the image's, the image's tail survives and the instance requires
    /// modules this record never names; EMPTY, nothing is rendered at all and the image's list
    /// stands in full, so emptying this list does not relax the requirement — it restores it.</para>
    ///
    /// <para>Set <see cref="RequiredModulesAuthoritative"/> to say "these and only these". That is
    /// what makes an empty list mean "require nothing", and it is the only way to state the set
    /// without knowing how long the image's list is — which this record cannot know, and which has
    /// already grown from seven entries to nine underneath a record that picked a free slot.</para>
    /// </summary>
    public ImmutableList<string> RequiredModules { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// 🚨 <see cref="RequiredModules"/> (plus <see cref="RequiredModuleSlots"/>) is the COMPLETE
    /// required set for this instance: the image's own <c>Modules:Required</c> list does not apply,
    /// including when this record names none.
    ///
    /// <para>Renders the scalar <c>Modules:RequiredIsAuthoritative=true</c>, which an array merge
    /// cannot touch — the entries beside it are still index-merged, and a scalar is what carries a
    /// claim an empty list could never make. Without it the entries are a by-index OVERLAY on the
    /// image's list, which is what every record was before #4476 and what they all still are.</para>
    ///
    /// <para>🚨 Opt-in on purpose. The image's list is the PLATFORM's floor — the AI engine, the
    /// chat renderer and the collaboration pack are each named there because losing one silently is
    /// a measured outage — and every fleet record names five against the image's nine. Taking a
    /// partial list as authoritative by default would have un-required four modules on every
    /// instance the day it shipped. Where this is false, the running host REPORTS which required
    /// modules came from the image and not from this record, so the gap is visible rather than
    /// inferred (<c>MeshBuilderModuleActivation.UnstatedRequired</c>).</para>
    /// </summary>
    [Description("The required-module list is the complete set (the image's own list does not apply)")]
    public bool RequiredModulesAuthoritative { get; init; }

    /// <summary>
    /// Where this deployment's database backups go — the path of a <c>Hosting/BackupStore</c> node.
    /// Blank → the fleet default store. A teardown that is asked to back up and finds NO store
    /// resolvable is REFUSED, never silently skipped.
    /// </summary>
    public string? BackupStore { get; init; }

    /// <summary>
    /// Days without recorded activity before the instance is SUSPENDED automatically — the
    /// reversible paywall + verified dump, exactly the manual Suspend. Null = never. The idle
    /// reconciler acts only when a status sample actually carries an activity timestamp
    /// (<c>DeploymentStatusContent.LastActivityAt</c>); no signal, no automatic action.
    /// </summary>
    public int? IdleSuspendDays { get; init; }

    /// <summary>
    /// Days a suspension may stand before the instance is TORN DOWN automatically. The suspension
    /// IS the notice period. Null = never automatically. See <c>IdlePolicy</c>.
    /// </summary>
    public int? IdleTeardownDays { get; init; }

    /// <summary>
    /// Public DNS zone this deployment's host lives in (e.g. <c>meshweaver.cloud</c>). Provision
    /// adds the A-record in it; teardown removes it. Blank → DNS is managed outside this record,
    /// and both phases skip it and SAY SO rather than guessing a zone.
    /// </summary>
    public string? DnsZone { get; init; }

    /// <summary>
    /// Helm release name for this deployment. Blank → the namespace. Recorded because a release
    /// named differently from its namespace is invisible until an upgrade targets the wrong one.
    /// </summary>
    public string? HelmRelease { get; init; }

    /// <summary>
    /// Intended portal replicas. Null → the chart's default. Intent only: what is RUNNING is
    /// sampled into Hosting/DeploymentStatus, never written back here. A suspension records the
    /// value it scaled DOWN from here, so reactivation restores the same shape.
    /// </summary>
    public int? Replicas { get; init; }

    /// <summary>
    /// When this instance was suspended. Null → never, or already reactivated. The grace period
    /// before a teardown may proceed is measured from here, so it is part of the RECORD rather
    /// than something reconstructed from an activity log.
    /// </summary>
    public DateTimeOffset? SuspendedAt { get; init; }

    /// <summary>
    /// Days a suspension is held before this instance may be torn down. 0 → the platform default.
    /// The suspension IS the notice period: the host answers with the paywall throughout it and
    /// the owner can export their data the whole time.
    /// </summary>
    public int GracePeriodDays { get; init; }

    /// <summary>Why the instance was suspended, in one line. Shown to nobody but operators.</summary>
    public string? SuspensionReason { get; init; }

    // ───────────────────────────────── the instance SHAPE ─────────────────────────────────
    // What the helm chart's values used to carry per environment, by hand, and what its
    // templates hard-coded — typed here so the record is the ONLY source of an instance's
    // deployment. HelmValues projects this onto the chart's values surface today; the manifest
    // generator that replaces the hand-written chart projects the same fields tomorrow. Every
    // property is optional: a null means "not stated here" and renders NOTHING, so a record that
    // omits a section neither invents a value nor blanks one the Key Vault half supplies.
    // See InstanceShape.cs for the records and the rationale each carries.

    /// <summary>
    /// The database server's HOST as the portal connects to it. Blank → derived from
    /// <see cref="DatabaseServer"/> as an Azure flexible server
    /// (<c>{server}.postgres.database.azure.com</c>), or the in-cluster service when no server is
    /// named. Always the FQDN, never the private IP: the IP changes on server maintenance.
    /// </summary>
    [Description("Database host (FQDN) — blank derives it from the server name")]
    public string? DatabaseHost { get; init; }

    /// <summary>The database port. Null → 5432.</summary>
    [Description("Database port")]
    public int? DatabasePort { get; init; }

    /// <summary>The database user the portal and the migration connect as. Blank → <c>postgres</c>. The password is a secret and rides the Key Vault half.</summary>
    [Description("Database user")]
    public string? DatabaseUsername { get; init; }

    /// <summary>
    /// Whether the chart runs its own in-cluster Postgres. False on every fleet instance — they
    /// share an Azure flexible server, and the retired in-cluster StatefulSet must STAY at zero;
    /// rendering it again would scale a dead database back up beside the live one.
    /// </summary>
    [Description("Run an in-cluster Postgres (self-host only)")]
    public bool InClusterPostgres { get; init; }

    /// <summary>
    /// The instance's OWN database release — a CloudNativePG Cluster in its namespace on the
    /// cluster's <c>db</c> pool (Doc/Architecture/InClusterDatabases). Present → the portal connects
    /// to <c>{release}-rw</c> with credentials generated in-cluster; exclusive with
    /// <see cref="InClusterPostgres"/>, <see cref="DatabaseServer"/> and <see cref="DatabaseHost"/>.
    /// </summary>
    [Description("The instance's own database release (in-cluster, CloudNativePG)")]
    public InClusterDatabaseSpec? InClusterDatabase { get; init; }

    /// <summary>The migration image repository; its last segment must be <c>memex-migration</c> (the only name the operator rolls — <c>DeploymentPortalConfig.EffectiveMigrationRepository</c> refuses another). Blank → <c>memex-migration</c> beside the portal repository (the fleet's pairing).</summary>
    [Description("Migration image repository — blank derives it from the portal's")]
    public string? MigrationImageRepository { get; init; }

    /// <summary>The portal's HTTP port inside the pod. Null → 8080.</summary>
    [Description("HTTP port")]
    public int? HttpPort { get; init; }

    /// <summary>The RAM/CPU envelope — the first thing an operator sizes.</summary>
    [Description("Resources (RAM / CPU)")]
    public ResourceEnvelope? Resources { get; init; }

    /// <summary>KEDA autoscaling. Null → not stated; the chart renders a fixed <see cref="Replicas"/>.</summary>
    [Description("Autoscaling")]
    public Autoscaling? Autoscaling { get; init; }

    /// <summary>
    /// The node labels the PORTAL pods must land on — the pod spec's <c>nodeSelector</c>, rendered
    /// by the chart from <c>portal.nodeSelector</c>. Null or empty → no selector, and the scheduler
    /// places the portal on any schedulable node, which is what every record that does not state it
    /// gets.
    ///
    /// <para>Nullable on purpose: the writer omits nulls, so a record that does not state a selector
    /// serialises exactly as it did before this field existed. An empty map would be written as
    /// <c>{}</c> into every portal's <c>Deployment__Record</c>, change every rendered ConfigMap, and
    /// roll every instance for nothing.</para>
    ///
    /// <para>Why the record owns it: a selector set on the live Deployment by hand survives
    /// <c>helm upgrade</c> only until the next render that leaves it out, and the chart-drift audit
    /// reports it as live-only on every pass (Systemorph/Memex#148). Declaring it here makes it a
    /// value the record renders, so the audit compares it like any other field.</para>
    ///
    /// <para>The labels must exist on at least one node pool the instance's portal may use; the
    /// record does not check that, because node pools are infrastructure and not part of the
    /// record. A selector no node satisfies leaves the new pods Pending during a roll while the
    /// old ones keep serving.</para>
    /// </summary>
    [Description("Portal node selector (node labels the portal pods must land on)")]
    public ImmutableSortedDictionary<string, string>? PortalNodeSelector { get; init; }

    /// <summary>The persistent volumes the portal mounts.</summary>
    [Description("Volumes")]
    public ImmutableList<VolumeClaim> Volumes { get; init; } = ImmutableList<VolumeClaim>.Empty;

    /// <summary>How the host reaches the portal.</summary>
    [Description("Ingress")]
    public IngressSpec? Ingress { get; init; }

    /// <summary>
    /// The Next.js React front end served at <c>/next</c> beside the Blazor portal. Null → nothing
    /// renders and the chart's default (off) stands, so a record that does not mention it deploys
    /// exactly as before. Stating it here is what stops a re-render of the values file from
    /// DELETING a deployed front end: the block used to live only in a hand-written overlay under
    /// a header claiming the file is generated from this record (MeshWeaver.Plugins#1408).
    /// </summary>
    [Description("React front end at /next")]
    public PortalNextSpec? PortalNext { get; init; }

    /// <summary>
    /// The pod's FIRST Key Vault secret class, DECLARED by name — the chart renders the
    /// SecretProviderClass, the CSI volume, its mount and the envFrom from this one section.
    /// Null → nothing renders. Names only, never values; see <see cref="KeyVaultSecretsSpec"/>.
    ///
    /// <para>An instance that reads MORE than one vault-secret set declares the rest in
    /// <see cref="KeyVaultSecretClasses"/>; the two together are the instance's classes, in that
    /// order, and that order is env PRECEDENCE.</para>
    /// </summary>
    [Description("Key Vault secrets (declared by name)")]
    public KeyVaultSecretsSpec? KeyVaultSecrets { get; init; }

    /// <summary>
    /// ADDITIONAL Key Vault secret classes — one entry per further SecretProviderClass the instance
    /// reads, same shape as <see cref="KeyVaultSecrets"/>.
    ///
    /// <para>🚨 WHY IT EXISTS, measured. <c>memex</c> runs TWO classes: the hand-made <c>memex-kv</c>
    /// (13 keys — the connection string, the GitHub App private key, the AI provider keys) and the
    /// chart-owned <c>memex-portal-keyvault</c> (the plugin-registry token). With one slot the
    /// record had to CHOOSE, and whichever it named a re-render DROPPED the other. On 2026-09-06
    /// the record named <c>memex-kv</c> while the deployed overlay named <c>memex-portal-keyvault</c>:
    /// a re-render from the record would have removed the class that had just fixed the registry
    /// poll (MeshWeaver#3201 / Memex#164) AND rendered a class for <c>memex-kv</c> naming a vault
    /// object that does not exist — a failed CSI mount, i.e. a portal that cannot start. The record
    /// could not describe the instance, so re-deriving the overlay from it was destructive.</para>
    ///
    /// <para>ORDER IS PRECEDENCE. The classes are appended to the pod's <c>envFrom</c> after the
    /// chart's ConfigMap and Secret, in this order; Kubernetes keeps the LAST entry on a key clash.
    /// A key declared by two classes is therefore ambiguous to a reader and is a named problem —
    /// see <c>HelmValues.Problems</c>.</para>
    /// </summary>
    [Description("Additional Key Vault secret classes (a second SecretProviderClass, and further)")]
    public ImmutableList<KeyVaultSecretsSpec> KeyVaultSecretClasses { get; init; }
        = ImmutableList<KeyVaultSecretsSpec>.Empty;

    /// <summary>
    /// Configuration keys the chart's OWN Secret (<c>memex-portal-secrets</c>) supplies, by NAME.
    /// That Secret is rendered from the Key Vault "values half" — the captured
    /// <c>secrets.memex_portal.*</c> block that <c>helm-release</c> layers under the committed
    /// overlay — so its keys are decided outside this record and outside the repository.
    ///
    /// <para>Declarative: this renders NOTHING. It exists so the record knows what that layer
    /// supplies, which is what makes the precedence stack complete and shadow analysis honest. On
    /// <c>memex</c> six of its eleven keys are ALSO supplied by a declared class
    /// (<c>Ai__KeyProtection__MasterKey</c>, <c>Authentication__Microsoft__ClientSecret</c>,
    /// <c>AzureFoundry__ApiKey</c>, <c>ConnectionStrings__memex</c>, <c>OpenRouter__ApiKey</c>,
    /// <c>PluginCatalog__RegistryToken</c>) and the class wins, because it sits later in
    /// <c>envFrom</c>. Without this list, a reader of the record cannot tell that the chart's Secret
    /// even carries them.</para>
    ///
    /// <para>NAMES ONLY. Never a value — the same rule as every other field here.</para>
    /// </summary>
    [Description("Keys the chart's own Secret supplies, from the Key Vault values half (names only)")]
    public ImmutableList<string> VaultValuesKeys { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// Environment variables set INLINE on the live Deployment — the layer above every
    /// <c>envFrom</c>, and the only one no file renders.
    ///
    /// <para>Declarative: this renders NOTHING, and that is the point. <c>helm upgrade</c> does not
    /// remove an inline entry (three-way merge removes only what helm previously owned, measured
    /// 2026-09-03), so one SURVIVES every deploy and keeps outranking the ConfigMap and every synced
    /// Secret. A record that cannot state them disagrees with the pod at every read, which makes
    /// every real difference indistinguishable from the known ones. See
    /// <see cref="InlineEnvOverride"/> — and never record a credential's value there.</para>
    /// </summary>
    [Description("Inline env entries on the live Deployment (declarative — renders nothing)")]
    public ImmutableList<InlineEnvOverride> InlineEnv { get; init; }
        = ImmutableList<InlineEnvOverride>.Empty;

    /// <summary>
    /// Pod VOLUMES (and their mounts) on the live Deployment that no file renders — the volume twin of
    /// <see cref="InlineEnv"/>.
    ///
    /// <para>Declarative: this renders NOTHING. A live-only volume survives every roll, so the record
    /// can only state it and — with <see cref="LiveOnlyVolume.RetiredBy"/> — end it through Reconcile.
    /// See <see cref="LiveOnlyVolume"/>.</para>
    /// </summary>
    [Description("Live-only pod volumes on the Deployment (declarative — renders nothing)")]
    public ImmutableList<LiveOnlyVolume> LiveOnlyVolumes { get; init; }
        = ImmutableList<LiveOnlyVolume>.Empty;

    /// <summary>
    /// Foreign-language GATE sidecars in the portal pod (python, node, pandas). Empty → the pod runs
    /// the portal container alone. Rendered into the chart's <c>grpc.gates</c>.
    /// </summary>
    [Description("Language gate sidecars")]
    public ImmutableList<GateSpec> Gates { get; init; } = ImmutableList<GateSpec>.Empty;

    /// <summary>
    /// ⚠️ LEGACY — mounts of HAND-MADE SecretProviderClasses, by name. Declare the secrets under
    /// <see cref="KeyVaultSecrets"/> instead; kept for the transition (a mount that names the same
    /// volume or class as the declaration is a named problem).
    /// </summary>
    [Description("Key Vault secret mounts (legacy — hand-made SecretProviderClass by name)")]
    public ImmutableList<KeyVaultSecretMount> SecretMounts { get; init; } = ImmutableList<KeyVaultSecretMount>.Empty;

    /// <summary>AI providers and the tier map.</summary>
    [Description("AI providers")]
    public AiProviders? Ai { get; init; }

    /// <summary>Sign-in providers — client ids; secrets ride the Key Vault half.</summary>
    [Description("Sign-in")]
    public SignInSpec? SignIn { get; init; }

    /// <summary>System email through Microsoft Graph.</summary>
    [Description("Email")]
    public EmailSpec? Email { get; init; }

    /// <summary>The GitHub App identity (identifiers only).</summary>
    [Description("GitHub App")]
    public GitHubAppIdentity? GitHubApp { get; init; }

    /// <summary>
    /// The App that OPERATES this deployment — the identity a CONTROL instance dispatches this
    /// deployment's pipelines as (infra deploy, helm release, cluster operations). A client estate
    /// gets its OWN App, installed on that client's config repository only, so one client's
    /// pipelines can never be started with another client's credential and revoking a client is
    /// one uninstall (the maintainer's decision, 2026-09-15).
    ///
    /// <para><b>Unset means the control instance's own App</b> — how <c>memex</c>,
    /// <c>memex-cloud</c> and <c>build</c> keep working: the dispatcher falls back to the App the
    /// portal is configured with (<c>GitHub:App:*</c>). This block is read by the CONTROL instance
    /// about ANOTHER deployment; it is never rendered into this deployment's own portal
    /// configuration, and a portal that reads its own <see cref="GitHubApp"/> is unaffected.</para>
    /// </summary>
    [Description("The App the control instance dispatches this deployment's pipelines as")]
    public GitHubAppIdentity? OpsGitHubApp { get; init; }

    /// <summary>The lifecycle operator — the control instance only.</summary>
    [Description("Hosting operator")]
    public HostingOperatorSpec? Operator { get; init; }

    /// <summary>
    /// The container registry service this instance HOSTS for the fleet (MeshWeaver#3353) —
    /// <c>cr.meshweaver.cloud</c>, an off-the-shelf blob-backed OCI registry the portal chart
    /// deploys beside the portal under <c>registry.enabled</c>. Only the PUBLIC instance sets it;
    /// null → nothing renders and no registry runs in the namespace. Every other installation is a
    /// consumer: it names <c>{host}/memex-portal-ai</c> as its <see cref="ImageRepository"/> and
    /// the pull Secret in <see cref="ImagePullSecret"/>, and pulls with its plugin-registry key.
    /// Names only — see <see cref="RegistrySpec"/>.
    /// </summary>
    [Description("Container registry this instance hosts (the public instance only)")]
    public RegistrySpec? Registry { get; init; }

    /// <summary>
    /// The registry this instance pulls its sealed NodeType publications from before the portal
    /// starts — the chart's <c>bundles</c> section (see <see cref="BundlesSpec"/>). Null, or a blank
    /// <see cref="BundlesSpec.Registry"/>, renders nothing and no bundle fetch runs. When stated, the
    /// pre-warm root (<c>PreWarm__PrebuiltBundleRoot</c>) renders from <see cref="BundlesSpec.Root"/>
    /// through <see cref="DeploymentPortalConfig.BundleRoot"/>, so the shelf the init container fills
    /// is the one the portal reads.
    /// </summary>
    [Description("Sealed NodeType bundles fetched from a registry before the portal starts")]
    public BundlesSpec? Bundles { get; init; }

    /// <summary>
    /// This record's part in the environment's shared artifact store — Owner (the control instance)
    /// or Consumer (every other instance); see <see cref="ArtifactStoreSpec"/> and
    /// Doc/Architecture/SharedArtifactStore. Null → the record keeps its bundles on its own volume, as
    /// before.
    /// </summary>
    [Description("Shared artifact store (Owner on control, Consumer elsewhere)")]
    public ArtifactStoreSpec? ArtifactStore { get; init; }

    /// <summary>
    /// The standing build hosts this record runs (the operations record only) — one warm host per
    /// release channel; see <see cref="BuildHostsBlock"/> and Doc/Architecture/BuildHosts. Null →
    /// none, and nothing renders.
    /// </summary>
    [Description("Standing build hosts per release channel (the operations record only)")]
    public BuildHostsBlock? BuildHosts { get; init; }

    /// <summary>
    /// The node pools' spare slots (the control record only) — one low-priority placeholder per declared
    /// pool, sized like a portal pod, that a surge pod preempts so a surge-first roll never deadlocks on a
    /// full pool; see <see cref="NodeHeadroomSlot"/> and Doc/Architecture/DeploymentAKS ("A spare slot per node pool"). Empty → none,
    /// and nothing renders.
    /// </summary>
    [Description("Spare node slots per node pool (the control record only)")]
    public ImmutableList<NodeHeadroomSlot> NodeHeadroom { get; init; }
        = ImmutableList<NodeHeadroomSlot>.Empty;

    /// <summary>
    /// The platform SET each standing build host channel runs, by channel — MESH-OWNED, never authored
    /// (<see cref="BuildHostsBlock"/>, Doc/Architecture/BuildHosts). Written only by core's CD through the
    /// operations instance; GitSync strips it on export and keeps the live value on import
    /// (<c>NodeTypeOperationalContent.DeploymentMemberNames</c>), so the record in git never names a
    /// build and no authored change can roll a host back.
    /// <para>🚨 Each channel's set is ONE scalar — a <see cref="BuildHostChannel.ToSetToken"/> token —
    /// never an object of separate fields: a cross-hub write is a three-way merge that decides every
    /// LEAF on its own, so a stale hand-over whose version is refused could still land a digest the
    /// newer one did not change and leave a mixed set. As one leaf, the stale write conflicts as a
    /// whole and its retry is refused as older (review of #7156 / MeshWeaver.Plugins#4166).</para>
    /// </summary>
    // CD-written state, never edited by a person: kept OUT of the generated record editor (the editor
    // honours [Browsable(false)]), so it shows no untranslated label and cannot be hand-edited — this
    // assembly carries no MeshWeaver reference for a [Translation] (review of #7156).
    [Browsable(false)]
    [Description("The platform set each build host channel runs (written by CD, never authored)")]
    public ImmutableSortedDictionary<string, string>? BuildHostSets { get; init; }

    /// <summary>The set channel <paramref name="channel"/> runs, or null (absent or not a set token).</summary>
    public BuildHostChannel? BuildHostSet(string channel) =>
        BuildHostSets is { } sets && sets.TryGetValue(channel, out var token) ? BuildHostChannel.FromSetToken(token) : null;

    /// <summary>The set of the VERSIONED deployment alias <paramref name="alias"/> names (<c>alias/&lt;name&gt;</c> →
    /// <c>v/&lt;version&gt;</c>), or null when the alias is absent or names no deployed version
    /// (Doc/Architecture/DeployTestSwitchLatest §3).</summary>
    public BuildHostChannel? BuildHostAliasSet(string alias) =>
        BuildHostSetKeys.AliasTarget(BuildHostSets, alias) is { } version ? BuildHostVersionSet(version) : null;

    /// <summary>The set of versioned deployment <paramref name="version"/>, or null.</summary>
    public BuildHostChannel? BuildHostVersionSet(string version) =>
        BuildHostSets is { } sets && sets.TryGetValue(BuildHostSetKeys.Version(version), out var token) ? BuildHostChannel.FromSetToken(token) : null;

    /// <summary>OpenTelemetry export.</summary>
    [Description("Telemetry")]
    public TelemetrySpec? Telemetry { get; init; }

    /// <summary>The rollout drain. Null → the platform defaults (1800 s ceiling, 120 s margin).</summary>
    [Description("Rollout drain")]
    public DrainSpec? Drain { get; init; }

    /// <summary>The startup probe budget. Null → the platform default (5 × 60 = 5 minutes).</summary>
    [Description("Startup probe")]
    public StartupProbeSpec? StartupProbe { get; init; }

    /// <summary>Where the portal keeps its state. Null → the platform layout.</summary>
    [Description("Storage layout")]
    public StorageLayout? Storage { get; init; }

    /// <summary>
    /// Orleans clustering: <c>AdoNet</c> or <c>Localhost</c>. Blank → AdoNet when the instance runs
    /// more than one pod (fixed replicas above 1, or autoscaling), else Localhost. "Localhost" on a
    /// multi-pod instance is single-process membership: every pod becomes its OWN one-silo cluster,
    /// every singleton runs N times, node writes collide and cross-pod calls fail (measured live
    /// 2026-08-25) — which is why the derivation exists.
    /// </summary>
    [Description("Orleans clustering — blank derives it from the replica count")]
    public string? OrleansClustering { get; init; }

    /// <summary>The self-updater's restart floor. Blank → <c>01:00:00</c>, matched to the publication tick.</summary>
    [Description("Minimum interval between self-update rolls")]
    public string? MinRollInterval { get; init; }

    /// <summary>
    /// Converge onto every newly published NodeType build (MeshWeaver#2192). Off, every publication
    /// wave leaves serving pods on their old assemblies behind the Recycle banner until the
    /// type-hosting silos go GC-bound at 17–20 GB while still Ready. Null → not stated.
    /// </summary>
    [Description("Auto-recycle on a stale NodeType build")]
    public bool? AutoRecycleOnStaleBuild { get; init; }

    /// <summary>
    /// Close this instance to logged-OUT callers — renders <c>Access__DenyAnonymous</c>. On, every
    /// permission check for the Anonymous subject resolves to no access whatever <c>_Access</c>
    /// grants, <c>PublicRead</c> policies or gate surfaces the mesh carries, and a logged-out
    /// caller's query answers nothing; signed-in users are unaffected. Null → not stated (the image
    /// default, off). See <c>Doc/Architecture/AccessControl</c> → "Closing an instance to anonymous
    /// callers".
    /// </summary>
    [Description("Deny all anonymous (logged-out) access")]
    public bool? DenyAnonymous { get; init; }

    /// <summary>
    /// Approval step-up — every approval needs a fresh, phishing-resistant authentication — rendered to
    /// <c>Authentication__StepUp__*</c>. Null renders nothing and step-up stays OFF. See
    /// <c>Doc/Architecture/ApprovalStepUp</c> for the tenant admin's half (the authentication context
    /// and its Conditional Access policy), which must exist before this is switched on.
    /// </summary>
    [Description("Approval step-up")]
    public StepUpSpec? ApprovalStepUp { get; init; }

    /// <summary>
    /// 🚨 May this instance PATCH ITS OWN portal Deployment when it detects a newer release — the
    /// chart's <c>selfUpdate.canPatch</c>, which renders the self-patch Role AND
    /// <c>SelfUpdate__CanPatch</c> from one value. The fleet default is <c>false</c>: an instance
    /// hands a detected release to the control instance's inbox and the control plane opens the
    /// Roll. <c>true</c> is for an install that has no control instance to hand to — a standalone
    /// Kubernetes install, and the CONTROL INSTANCE ITSELF, whose hand-over is a write into its own
    /// mesh: when that mesh is degraded the hand-over is exactly what fails, and the roll that
    /// would recover the mesh is the one it cannot open. Null → not stated, the chart default.
    /// </summary>
    [Description("Self-patch the portal Deployment on a detected release (renders selfUpdate.canPatch)")]
    public bool? SelfPatch { get; init; }

    /// <summary>
    /// Boot modules placed at an EXPLICIT index past the contiguous <see cref="RequiredModules"/>
    /// list — the by-index override. <c>Modules:Required</c> replaces the image's entry N and never
    /// appends, so "require MCP without touching the image's slots 5 and 6" is slot 7 here, not a
    /// sixth list entry (the Memex#131 replacement that silently un-required a module).
    /// </summary>
    [Description("Boot modules at explicit slots (by-index override)")]
    public ImmutableSortedDictionary<int, string> RequiredModuleSlots { get; init; }
        = ImmutableSortedDictionary<int, string>.Empty;

    /// <summary>
    /// Webhook inbox targets by slot. Both fleet slots are stated explicitly where used, because a
    /// hand-set <c>env:</c> on the live Deployment permanently shadows whatever the ConfigMap renders
    /// for the same name (#2235).
    /// </summary>
    [Description("Webhook inbox targets, by slot (legacy — prefer the typed slots)")]
    public ImmutableList<string> WebhookInboxTargets { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// 🚨 The webhook inbox slots WITH their authentication (MeshWeaver.Plugins#1442). The chart
    /// renders two keys per slot — <c>WebhookInbox__Targets__N</c> (where a delivery goes) and
    /// <c>WebhookInbox__Targets__N__SecretConfigKey</c> (the configuration key holding the HMAC the
    /// inbox verifies <c>X-Hub-Signature-256</c> against; empty = accept unverified). Stating the
    /// second half in the free-form extras is how memex-cloud's key was reverted by the next
    /// automated write while the target survived (Systemorph/Memex#205): reachability was typed,
    /// authentication was not, and the two came apart. Here they are one record per slot.
    /// <para>When this list is set, <see cref="WebhookInboxTargets"/> must be empty
    /// (<c>HelmValues.Problems</c> names a record that states both), and an extra naming a
    /// slot's key is a collision, not an override.</para>
    /// </summary>
    [Description("Webhook inbox slots: target + the config key holding its HMAC secret")]
    public ImmutableList<WebhookInboxSlot> WebhookInbox { get; init; } = ImmutableList<WebhookInboxSlot>.Empty;

    /// <summary>
    /// 🔑 DECLARED ACCESS GRANTS: which subject holds which role on which scope of THIS instance, stated on its record
    /// (Doc/Architecture/DeclaredAccessGrants). Rendered as <c>Access__DeclaredGrants__N__*</c>; the portal turns each
    /// entry into a COMPUTED <c>AccessAssignment</c> (a static node, never a stored row) whose <c>governedBy</c> names the
    /// record, so the record is the only source: dropping an entry drops the grant, and nothing a person or a governed
    /// activity granted is touched. A grant to a role no <c>Role</c> node declares confers nothing and is reported by
    /// name. Only for instances whose owner decided their access on the record (e.g. a test instance where every
    /// member is a tester); a customer instance decides access through governed activities instead.
    /// </summary>
    [Description("Declared access grants: scope, role and subject (user, group or every member)")]
    public ImmutableList<AccessGrantDeclaration> AccessGrants { get; init; } = ImmutableList<AccessGrantDeclaration>.Empty;

    /// <summary>The Social plugin's LinkedIn app client id (identifier only).</summary>
    [Description("Social LinkedIn client id")]
    public string? SocialLinkedInClientId { get; init; }

    /// <summary>
    /// The advanced rung: portal configuration keys (<c>Section__Key</c>) beyond the typed surface,
    /// rendered verbatim under the portal config. A key the chart's ConfigMap names renders through
    /// its own line (its default or transform applies); one it does not name renders through the
    /// ConfigMap's pass-through (Doc/Architecture/DeploymentEnvLayers, "The pass-through").
    /// <para>Not every extra reaches the container, and the exceptions are refused rather than lost
    /// where they can be. <see cref="DeploymentPortalConfig.PortalConfig"/> lets a typed key win over
    /// an extra that differs from it only by case, so that extra never reaches the chart; the Helm
    /// renderer's <c>HelmValues.Problems</c> (MeshWeaver.Plugins) refuses such an extra at plan time.
    /// In the chart, a case-twin of a key the ConfigMap names and a <c>Modules__Required__N</c> slot
    /// outside its literal block fail the render, naming the key. A blank value renders nothing,
    /// so the code default applies.</para>
    /// </summary>
    [Description("Extra portal configuration (Section__Key = value)")]
    public ImmutableSortedDictionary<string, string> ExtraPortalConfig { get; init; }
        = ImmutableSortedDictionary<string, string>.Empty;

    /// <summary>
    /// The environment's FEATURE FLAGS — rendered verbatim to the chart's <c>.Values.features</c>
    /// (<c>Features__Flags__&lt;name&gt;__*</c>, Doc/Architecture/EnvironmentComposition): an enabled flag
    /// installs the packages it names, a declared-but-disabled flag excludes them. Empty renders
    /// nothing, so the chart default (<c>features: {}</c>) stands.
    /// <para>🚨 Memex#376: a flag that lived only in an overlay's <c>features:</c> block (memex-cloud's
    /// <c>fleetops</c> off) had no home on the record, so once every roll re-applies the record (policy
    /// <c>record-change-applies-itself</c>) it would have been dropped and fleet ops re-enabled. The
    /// record now expresses it; <c>hosting-deploy</c> refuses any upgrade that would still drop a value
    /// the live release carries.</para>
    /// </summary>
    [Description("Feature flags rendered to the chart's features (name → enabled / description / packages)")]
    public ImmutableSortedDictionary<string, FeatureFlagSpec> Features { get; init; }
        = ImmutableSortedDictionary<string, FeatureFlagSpec>.Empty;
}

/// <summary>
/// One environment feature flag, in the chart's own shape (<c>features.&lt;name&gt;</c>): whether it is
/// enabled, a description, and the packages it installs (enabled) or excludes (disabled). A flag that
/// states neither <see cref="Enabled"/> nor packages renders nothing for that key.
/// </summary>
public sealed record FeatureFlagSpec
{
    /// <summary>On or off; null leaves the chart's declaration (a shared values file) to decide.</summary>
    [Description("Whether the flag is on")]
    public bool? Enabled { get; init; }

    /// <summary>What the flag is for — rendered as <c>Features__Flags__&lt;name&gt;__Description</c>.</summary>
    [Description("What the flag is for")]
    public string? Description { get; init; }

    /// <summary>The packages the flag installs when enabled and excludes when disabled (e.g. <c>Plugins/Hosting</c>).</summary>
    [Description("Packages the flag installs (enabled) or excludes (disabled)")]
    public ImmutableList<string> Packages { get; init; } = ImmutableList<string>.Empty;
}

/// <summary>
/// One webhook inbox slot: where a delivery is routed and how it is authenticated — both halves
/// of what the chart renders per slot, on one record so they cannot be edited, rendered, reverted
/// or migrated independently (MeshWeaver.Plugins#1442).
/// </summary>
public sealed record WebhookInboxSlot
{
    /// <summary>The mesh path the slot routes deliveries to, e.g. <c>Hosting/PlatformBuilds</c>.</summary>
    [Description("Target path the slot routes deliveries to")]
    public string Target { get; init; } = "";

    /// <summary>
    /// The CONFIGURATION KEY holding this slot's shared HMAC secret — never the secret itself. When
    /// set, the inbox verifies <c>X-Hub-Signature-256</c> over the raw body and answers 401 to a
    /// delivery it cannot verify; blank keeps the unverified contract, which is the only safe default
    /// for a slot whose sender does not sign GitHub-style (a Stripe target signs
    /// <c>Stripe-Signature</c>, which this endpoint does not speak).
    /// </summary>
    [Description("Configuration key holding the slot's HMAC secret (blank = unverified)")]
    public string? SecretConfigKey { get; init; }
}

/// <summary>
/// One declared access grant on a deployment record (<see cref="DeploymentContent.AccessGrants"/>): the subject
/// <see cref="To"/> holds <see cref="Role"/> on <see cref="Scope"/>.
/// </summary>
public sealed record AccessGrantDeclaration
{
    /// <summary>The scope: <c>/</c> (the instance root, the default) or a node path such as a partition.</summary>
    [Description("Scope: / for the instance root, or a node path")]
    public string Scope { get; init; } = "/";

    /// <summary>The role id (a built-in role or one a <c>Role</c> node declares).</summary>
    [Description("Role id")]
    public string Role { get; init; } = "";

    /// <summary>Who holds it — exactly one of a user, a group, or every member.</summary>
    [Description("Subject: a user, a group, or every member")]
    public AccessGrantSubject To { get; init; } = new();
}

/// <summary>
/// The subject of a declared grant — EXACTLY ONE of <see cref="User"/>, <see cref="Group"/> or
/// <see cref="AllMembers"/>. Every member means every signed-in user of the instance (never an anonymous visitor):
/// the platform's <c>Public</c> subject, which the permission fold ORs into every signed-in viewer's roles.
/// </summary>
public sealed record AccessGrantSubject
{
    /// <summary>A user id.</summary>
    [Description("User id")]
    public string? User { get; init; }

    /// <summary>A group path.</summary>
    [Description("Group path")]
    public string? Group { get; init; }

    /// <summary>Every signed-in user of the instance.</summary>
    [Description("Every signed-in user of the instance")]
    public bool AllMembers { get; init; }
}
