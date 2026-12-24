// The nested records of the Deployment record — moved with it (see DeploymentContent.cs).
using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json.Serialization;
using System;

namespace MeshWeaver.Deployment;

// ─────────────────────────────────────────────────────────────────────────────────────────────
// The typed SHAPE of an instance: what the helm chart's templates used to encode as hard-coded
// Kubernetes concerns and what its per-environment values files used to carry by hand. Every
// record below is intent, recorded in git through the Deployment node, and projected onto the
// chart's values surface by HelmValues — and, next, straight onto manifests by the generator that
// replaces the hand-written chart. Where a template carried a 🚨 rationale for a number, that
// number is a property here with the same default and the rationale in its description, so the
// knowledge survives the move out of Go templates and into code.
//
// 🚨 Nothing secret. These records sync to a git repository: identifiers, sizes, names of secrets
// — never a value of one. The Key Vault half stays in Key Vault and is referenced by name only.
// ─────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The container registry service one instance HOSTS for the fleet (MeshWeaver#3353): an
/// off-the-shelf OCI <c>distribution</c> registry, blob-backed, fronted by <c>docker_auth</c>,
/// deployed by the portal chart under <c>registry.enabled</c>. Only the public instance sets it —
/// every other installation CONSUMES it through its own <see cref="DeploymentContent.ImageRepository"/>
/// (<c>{host}/memex-portal-ai</c>) and <see cref="DeploymentContent.ImagePullSecret"/>.
///
/// <para>Names only, as everywhere in the record: the TLS certificate, the token-signing key and
/// the HTTP secret are Key Vault OBJECTS named in <see cref="KeyVault"/>; the publisher's
/// password is stated as its bcrypt HASH, which is what <c>docker_auth</c> compares against and
/// which cannot be turned back into the password. The registry's own pull is decided by the
/// portal at <see cref="ValidationUrl"/> — the same instance-key gate the plugin registry uses —
/// so a consumer holds ONE credential for both.</para>
/// </summary>
public sealed record RegistrySpec
{
    /// <summary>The public host the registry serves on (<c>cr.meshweaver.cloud</c>). Consumers name it as the host of their image repository.</summary>
    [Description("Registry host (e.g. cr.meshweaver.cloud)")]
    public string? Host { get; init; }

    /// <summary>The <c>distribution</c> image, fully qualified with its tag. Pulled from ACR by the node identity — a registry cannot serve the image that boots it.</summary>
    [Description("Registry image (repository:tag)")]
    public string? Image { get; init; }

    /// <summary>The <c>docker_auth</c> image, fully qualified with its tag.</summary>
    [Description("Token-authentication image (repository:tag)")]
    public string? AuthImage { get; init; }

    /// <summary>The token issuer name the registry and the auth service agree on. Blank → <c>memex-registry</c>.</summary>
    [Description("Token issuer — blank means memex-registry")]
    public string? Issuer { get; init; }

    /// <summary>The Azure storage account holding the blobs. NAME only; the registry reaches it through its workload identity.</summary>
    [Description("Storage account holding the image blobs (name only)")]
    public string? StorageAccountName { get; init; }

    /// <summary>The blob container in that account. Blank → <c>registry</c>.</summary>
    [Description("Blob container — blank means registry")]
    public string? StorageContainer { get; init; }

    /// <summary>The Kubernetes ServiceAccount the registry pods run as — the one federated to the identity that reads the storage account and the vault.</summary>
    [Description("ServiceAccount the registry pods run as")]
    public string? ServiceAccount { get; init; }

    /// <summary>
    /// The client id of the registry's OWN workload identity — the one user-assigned identity that
    /// holds blob WRITE on <see cref="StorageAccountName"/>/<see cref="StorageContainer"/> and
    /// nothing else (Systemorph/Memex#922). When stated, the chart creates a DEDICATED
    /// ServiceAccount for the registry pods, annotated with this client id, so the registry no
    /// longer writes its blobs as the namespace's shared portal identity; <see cref="ServiceAccount"/>
    /// then names that dedicated account (blank → <c>memex-registry-sa</c>) and may not be the
    /// portal's own <c>memex-portal-sa</c>. Blank → the registry runs as <see cref="ServiceAccount"/>,
    /// an account the portal chart owns, exactly as before this field existed. An identifier, never
    /// a credential.
    /// </summary>
    [Description("Client id of the registry's own workload identity (blob write on its container only) — blank means the portal's")]
    public string? WorkloadIdentityClientId { get; init; }

    /// <summary>The Key Vault objects the registry reads — the TLS pair, the token-signing key, the HTTP secret. Names only.</summary>
    [Description("Key Vault objects (names only)")]
    public RegistryKeyVaultSpec? KeyVault { get; init; }

    /// <summary>The one account that may PUSH — CD's publish lane. Blank → <c>publisher</c>.</summary>
    [Description("Publisher username — blank means publisher")]
    public string? PublisherUsername { get; init; }

    /// <summary>
    /// The publisher password as its bcrypt HASH (<c>$2y$…</c>) — what <c>docker_auth</c> stores
    /// and compares against. A hash, never the password: it cannot be reversed, which is what makes
    /// it recordable in a git-synced node.
    /// </summary>
    [Description("Publisher password, bcrypt hash — never the password itself")]
    public string? PublisherPasswordBcrypt { get; init; }

    /// <summary>
    /// The portal endpoint that decides a PULL: the auth service forwards the caller's instance key
    /// there and grants <c>pull</c> when the portal answers 200 — so a consumer's plugin-registry
    /// key IS its image-pull credential. Blank → <c>https://memex.meshweaver.cloud/api/instances/token</c>,
    /// the key→JWT exchange: cheap (~0.2 s) and authoritative, where the catalog URL
    /// (<c>/api/plugins?ref=HEAD</c>) is a 14–18 s render that overruns the auth service's budget
    /// and is not a validator.
    /// </summary>
    [Description("Portal URL that validates a consumer's key — blank means the public instance's token exchange")]
    public string? ValidationUrl { get; init; }

    /// <summary>Where the registry POSTs its push/pull notifications (the portal's inbox). Blank → no notifications.</summary>
    [Description("Notification endpoint URL — blank means none")]
    public string? NotificationsUrl { get; init; }

    /// <summary>Registry replicas. Null → 1. Stateless in front of the blob store, so it scales freely.</summary>
    [Description("Replicas — blank means 1")]
    public int? Replicas { get; init; }
}

/// <summary>
/// The Key Vault objects a hosted registry reads (<see cref="RegistrySpec.KeyVault"/>): the
/// vault's coordinates and the NAMES of the TLS certificate, its private key, the HTTP secret and
/// the notification secret. Names only — the values live in the vault and reach the pods through
/// the CSI driver, the same path every other declared secret takes.
/// </summary>
public sealed record RegistryKeyVaultSpec
{
    /// <summary>The vault holding the registry's objects. Stated, never derived — a registry's TLS pair is not a portal secret, and naming the vault beside the objects keeps the four together.</summary>
    [Description("Key Vault name")]
    public string? Name { get; init; }

    /// <summary>The vault's Entra tenant. Blank → the record's <c>keyVaultSecrets.tenantId</c>.</summary>
    [Description("Tenant id — blank means the record's keyVaultSecrets tenant")]
    public string? TenantId { get; init; }

    /// <summary>The identity that reads the vault. Blank → the record's <c>keyVaultSecrets.identityClientId</c>.</summary>
    [Description("Identity client id — blank means the record's keyVaultSecrets identity")]
    public string? IdentityClientId { get; init; }

    /// <summary>The vault object holding the token-signing CERTIFICATE (PEM).</summary>
    [Description("Vault object: token-signing certificate")]
    public string? CertObject { get; init; }

    /// <summary>The vault object holding the token-signing private KEY (PEM).</summary>
    [Description("Vault object: token-signing private key")]
    public string? KeyObject { get; init; }

    /// <summary>The vault object holding the registry's HTTP secret (the one every replica must share for upload sessions). Blank → the chart generates none and the registry runs single-replica.</summary>
    [Description("Vault object: registry HTTP secret")]
    public string? HttpSecretObject { get; init; }

    /// <summary>The vault object holding the bearer the registry presents on notifications. Blank → unauthenticated notifications.</summary>
    [Description("Vault object: notification bearer secret")]
    public string? NotificationSecretObject { get; init; }
}

/// <summary>
/// Where this instance pulls its SEALED NodeType publications from before the portal starts — the
/// chart's <c>bundles</c> section, which renders the <c>bundle-identity</c> and <c>bundle-fetch</c>
/// init containers (Doc/Architecture/PluginBundlesInTheRegistry). Without it every pod compiles
/// the shipped NodeTypes itself, and a multi-pod instance can name an assembly in the shared
/// records that only the compiling pod holds.
///
/// <para>Stated on the record so an estate outside the fleet's own subscription can declare its
/// bundle source and still roll from the record alone: before this block existed the source lived
/// only in a hand-written values layer, and a record-driven roll either dropped it or was refused
/// for dropping it (MeshWeaver#6825).</para>
///
/// <para>The init container authenticates with the pod's <see cref="DeploymentContent.ImagePullSecret"/>:
/// the key that pulls the platform image pulls the bundles, so a record that states a registry here
/// states that Secret too. Names only — no credential.</para>
/// </summary>
public sealed record BundlesSpec
{
    /// <summary>The fleet registry host the publications are pulled from (e.g. <c>cr.meshweaver.cloud</c>). Blank → no bundle fetch renders.</summary>
    [Description("Registry host the sealed bundles are pulled from (e.g. cr.meshweaver.cloud)")]
    public string? Registry { get; init; }

    /// <summary>The source names to materialise, as the publisher named them (e.g. <c>plugins</c>, <c>reinsurance</c>). Required when <see cref="Registry"/> is set.</summary>
    [Description("Source names to materialise (e.g. plugins)")]
    public ImmutableList<string> Sources { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The framework identity to pull — the FALLBACK only. The identity is read from the running
    /// portal image (<c>meshweaver-framework.identity</c>, MeshWeaver#6052), so it follows every
    /// roll; this value is used only for an image that predates that file, and it does NOT follow a
    /// roll. Leave it blank on an image that carries the file.
    /// </summary>
    [Description("Fallback framework identity, used only for an image that predates the identity file")]
    public string? Identity { get; init; }

    /// <summary>
    /// The directory the init container fills AND the pre-warm reads — rendered as
    /// <c>PreWarm__PrebuiltBundleRoot</c>, so the two cannot disagree. Blank →
    /// <see cref="DefaultRoot"/>.
    /// </summary>
    [Description("Directory the bundles land in and the pre-warm reads — blank means /data/prebuilt-bundles")]
    public string? Root { get; init; }

    /// <summary>The fleet's bundle shelf: under the shared <c>/data</c> volume, where every AKS instance's pre-warm reads.</summary>
    public const string DefaultRoot = "/data/prebuilt-bundles";
}

/// <summary>CPU and memory for one side of a resource envelope, as Kubernetes quantities.</summary>
public sealed record ResourceQuantities
{
    /// <summary>CPU quantity (<c>"4"</c>, <c>"500m"</c>).</summary>
    [Description("CPU (e.g. 4 or 500m)")]
    public string? Cpu { get; init; }

    /// <summary>Memory quantity (<c>"8Gi"</c>).</summary>
    [Description("Memory (e.g. 8Gi)")]
    public string? Memory { get; init; }

    /// <summary>True when neither side is stated. Pure.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Cpu) && string.IsNullOrWhiteSpace(Memory);
}

/// <summary>
/// The portal container's RAM/CPU envelope — the standard-rung knob an operator sets first.
/// Requests decide where the pod may be scheduled and what it is guaranteed; limits bound the
/// blast radius on whatever node it lands on. An instance with NO envelope runs BestEffort:
/// unconstrained on the way up and able to OOM the whole node its neighbours share (the memex
/// shape before 2026-08-12). Size the limit for the post-roll NodeType warm-up burst, not for
/// steady state, or every self-update roll OOMs the pod.
/// </summary>
public sealed record ResourceEnvelope
{
    /// <summary>What the pod is guaranteed and scheduled by.</summary>
    [Description("Requests — guaranteed and used for scheduling")]
    public ResourceQuantities? Requests { get; init; }

    /// <summary>The ceiling; memory above it is an OOM kill.</summary>
    [Description("Limits — the ceiling (memory above it is an OOM kill)")]
    public ResourceQuantities? Limits { get; init; }

    /// <summary>True when nothing at all is stated. Pure.</summary>
    public bool IsEmpty => (Requests?.IsEmpty ?? true) && (Limits?.IsEmpty ?? true);
}

/// <summary>
/// KEDA autoscaling of the portal. While it is on, the autoscaler OWNS the replica count and the
/// chart renders no <c>replicas</c> field at all — rendering it would make helm and the HPA fight
/// over one field, and every upgrade would yank a scaled-out deployment back to the chart's
/// number. <see cref="MinReplicas"/> is then the single place the floor is written.
/// </summary>
public sealed record Autoscaling
{
    /// <summary>Whether KEDA owns the replica count.</summary>
    [Description("Autoscale with KEDA")]
    public bool Enabled { get; init; }

    /// <summary>The floor — also the Orleans cluster seed; 2 is the HA minimum.</summary>
    [Description("Minimum replicas (the HA floor; 2 seeds the Orleans cluster)")]
    public int MinReplicas { get; init; } = 2;

    /// <summary>The ceiling under load.</summary>
    [Description("Maximum replicas")]
    public int MaxReplicas { get; init; } = 8;

    /// <summary>% CPU utilisation to scale up past. Null → the chart's 70.</summary>
    [Description("CPU target % (scale up past this)")]
    public int? CpuTarget { get; init; }

    /// <summary>% memory utilisation to scale up past. Null → the chart's default (<c>keda.memoryTarget</c>).</summary>
    [Description("Memory target %")]
    public int? MemoryTarget { get; init; }

    /// <summary>
    /// Also scale on the work queues' WAITING jobs (the chart's <c>keda.queueDepth</c>: a
    /// <c>metrics-api</c> trigger on <c>GET /api/queues/depth</c>) — for the instance whose pods run the
    /// agent threads the queues dispatch (Doc/Architecture/RunnerPoolsAndDispatchQueues). Null/false → off.
    /// </summary>
    [Description("Also scale on waiting work-queue jobs (the instance that holds the queues)")]
    public bool? ScaleOnQueueDepth { get; init; }

    /// <summary>The HPA's target of waiting jobs per pod when <see cref="ScaleOnQueueDepth"/> is on — a scaling target, never an admission bound. Null → the chart's 4.</summary>
    [Description("Waiting jobs per replica (scaling target)")]
    public int? WaitingPerReplica { get; init; }
}

/// <summary>
/// One persistent volume the portal mounts. <see cref="ClaimName"/> is THE field the chart reads:
/// an entry without one renders NOTHING for content/attachments/workspace, and for data/users it
/// falls back to an <c>emptyDir</c> — which is how a namespace once ran <c>/data</c> ephemeral and
/// every restart wiped the store-landed modules so nothing could ever activate (2026-08-20).
/// Size and storage class describe the claim; they provision nothing by themselves, the PVC
/// pre-exists in the namespace.
/// </summary>
public sealed record VolumeClaim
{
    /// <summary>The volume's role: <c>data</c>, <c>users</c>, <c>content</c>, <c>attachments</c>, <c>workspace</c>, <c>source-replica</c>, <c>postgres</c>.</summary>
    [Description("Role (data, users, content, attachments, workspace, …)")]
    public string Name { get; init; } = "";

    /// <summary>The pre-existing PVC to bind. Blank renders no volume (or an ephemeral one for data/users).</summary>
    [Description("PersistentVolumeClaim name — blank means ephemeral or unmounted")]
    public string? ClaimName { get; init; }

    /// <summary>Where it is mounted in the container.</summary>
    [Description("Mount path")]
    public string? MountPath { get; init; }

    /// <summary>Requested size (<c>"64Gi"</c>).</summary>
    [Description("Size (e.g. 64Gi)")]
    public string? Size { get; init; }

    /// <summary>Storage class. RWX (Azure Files) is a prerequisite for more than one replica.</summary>
    [Description("Storage class (RWX is required above one replica)")]
    public string? StorageClass { get; init; }

    /// <summary><c>ReadWriteMany</c> for anything more than one pod touches.</summary>
    [Description("Access mode (ReadWriteMany for shared volumes)")]
    public string? AccessMode { get; init; }

    /// <summary>
    /// Render the claim itself — the chart then creates the PersistentVolumeClaim named
    /// <see cref="ClaimName"/> (annotated <c>helm.sh/resource-policy: keep</c>, so a later
    /// uninstall leaves the data), which needs <see cref="Size"/> and <see cref="StorageClass"/>;
    /// <see cref="AccessMode"/> defaults to <c>ReadWriteMany</c>.
    ///
    /// <para>🚨 Default false, because existing instances' claims are UNMANAGED by helm — they were
    /// made by hand — and rendering them would fail the next upgrade with
    /// <c>resource already exists</c>. Set it only on a record whose claims do not exist yet: a
    /// brand-new Provision, which without it comes up on emptyDir or with Pending pods, since the
    /// chart renders no claim on its own.</para>
    /// </summary>
    [Description("Create the PersistentVolumeClaim — only on a record whose claims do not exist yet")]
    public bool Create { get; init; }

    /// <summary>
    /// Mount the volume read-only (<c>readOnly: true</c> on the container's mount and on the pod's
    /// claim). Default false. A CONSUMER of the shared artifact store mounts it this way
    /// (Doc/Architecture/SharedArtifactStore): the store has one owner and one producer, and a portal
    /// that can write it is a second writer nobody sweeps.
    /// </summary>
    [Description("Mount read-only")]
    public bool ReadOnly { get; init; }
}

/// <summary>
/// The environment's shared artifact store as this record takes part in it
/// (Doc/Architecture/SharedArtifactStore, maintainer 2026-10-19). The store holds the
/// content-addressed build output every portal used to copy onto its own <c>/data</c> — prebuilt
/// bundles first — on ONE share the environment's CONTROL instance owns.
///
/// <para><b>Owner</b> — the control record. <see cref="Volume"/> names one of the record's own
/// <see cref="DeploymentContent.Volumes"/>, declared like any other (<c>create</c>, size, class), mounted
/// writable. The owner's operator creates and resizes it; the owner's standing prune job sweeps it.</para>
///
/// <para><b>Consumer</b> — every other instance of the environment. <see cref="Volume"/> names a
/// <c>readOnly</c> volume whose claim is the STATIC read-only binding of the owner's share in this
/// namespace, created by the operator step <c>hosting-artifact-store-bind</c> from
/// <see cref="SourceNamespace"/> / <see cref="SourceClaim"/> — the share itself is read off the owner's
/// bound volume, never typed into a record.</para>
///
/// <para>Either role renders <c>PreWarm__PrebuiltBundleRoot</c> as <c>&lt;mount&gt;/{rid}/prebuilt-bundles</c>
/// (<see cref="DeploymentPortalConfig.BundleRoot"/>), so every reader of the bundle root reads the store.
/// Names only — no credential.</para>
/// </summary>
public sealed record ArtifactStoreSpec
{
    /// <summary><see cref="OwnerRole"/> or <see cref="ConsumerRole"/> (case-insensitive). Blank → the record takes no part.</summary>
    [Description("Owner (the control instance) or Consumer (every other instance)")]
    public string? Role { get; init; }

    /// <summary>The name of the record's volume that carries the store (an entry of <c>volumes</c>).</summary>
    [Description("The volume (by name) that carries the store")]
    public string? Volume { get; init; }

    /// <summary>Consumer only: the namespace of the OWNER's claim (the control instance's namespace).</summary>
    [Description("Consumer: the owner's namespace")]
    public string? SourceNamespace { get; init; }

    /// <summary>Consumer only: the OWNER's claim name, whose bound share this namespace binds read-only.</summary>
    [Description("Consumer: the owner's claim")]
    public string? SourceClaim { get; init; }

    /// <summary>
    /// OWNER only — the upstream this environment's store REPLICATES FROM, one way, by pulling
    /// (Doc/Architecture/SharedArtifactStore, increment 4). Set on a client environment's control,
    /// whose store is then a consumer of the upstream control's publications and the owner for its
    /// own fleet. Null → the store is filled only by its own producers. Never needs write access to
    /// the upstream store: the sync pulls sealed publications from the upstream's registry with a
    /// pull credential this environment holds.
    /// </summary>
    [Description("Owner: replicate sealed publications one way from an upstream registry")]
    public ArtifactStoreUpstream? Upstream { get; init; }

    /// <summary>
    /// OWNER only — the sources this environment tracks ITSELF (repositories the upstream build
    /// server does not build), built by this control at the platform its portals run and published
    /// into its own store under their own source names (increment 5). Empty → none.
    /// </summary>
    [Description("Owner: local sources this control builds into its own store")]
    public ImmutableList<ArtifactStoreLocalSource> LocalSources { get; init; } = ImmutableList<ArtifactStoreLocalSource>.Empty;

    /// <summary>
    /// OWNER only — the sources whose SEALED MODULE SETS (<c>modules/*.module.nupkg</c> of each source's
    /// current generation in this store) a local-source build compiles against. Empty → the upstream's
    /// sources. On a control with no upstream — ours, whose store the build server fills — name the
    /// build server's sources here (e.g. <c>plugins</c>), or a local source that needs a module cannot
    /// compile.
    /// </summary>
    [Description("Owner: sources whose sealed module sets the local build compiles against (blank: the upstream's)")]
    public ImmutableList<string> LocalBuildModuleSources { get; init; } = ImmutableList<string>.Empty;

    /// <summary>OWNER only — when the local-source build runs (a cron expression). Blank → <see cref="DefaultLocalBuildSchedule"/>.</summary>
    [Description("Owner: cron schedule of the local-source build (blank: every 30 minutes)")]
    public string? LocalBuildSchedule { get; init; }

    /// <summary>
    /// OWNER only — the image repository of the platform's TESTER (<c>mw-plugin-test</c>), whose
    /// <c>compile</c> verb is the one bundle producer; its tag follows the portal image's tag, so the
    /// compiler is always the platform the portals run. Required when <see cref="LocalSources"/> is set.
    /// </summary>
    [Description("Owner: tester image repository for the local-source build (tag follows the portal)")]
    public string? TesterImageRepository { get; init; }

    /// <summary>The default schedule of the upstream sync and the local-source build: every 30 minutes.</summary>
    public const string DefaultLocalBuildSchedule = "*/30 * * * *";

    /// <summary>The directory under a per-architecture store that holds the shared module tier (increment 3).</summary>
    public const string ModuleDirectory = "modules";

    /// <summary>The owner role.</summary>
    public const string OwnerRole = "Owner";

    /// <summary>The consumer role.</summary>
    public const string ConsumerRole = "Consumer";

    /// <summary>The directory under a per-architecture store that holds the prebuilt bundles — the layout every data volume carries today.</summary>
    public const string BundleDirectory = "prebuilt-bundles";

    /// <summary>
    /// The placeholder for the runtime identifier in the rendered bundle root
    /// (<c>&lt;mount&gt;/{rid}/prebuilt-bundles</c>): a compatibility key names no architecture, so the store
    /// keeps one bundle store per architecture and each portal expands this to its own at boot.
    /// </summary>
    public const string RuntimeIdentifierPlaceholder = "{rid}";
}

/// <summary>
/// Where a client environment's control replicates its store FROM (Doc/Architecture/SharedArtifactStore,
/// increment 4): an upstream registry, the sources to replicate, and the pull credential — by Secret
/// NAME, never a value. The sync is pull-based and one-way: it reads sealed publications
/// (<c>&lt;registry&gt;/plugins/&lt;source&gt;:&lt;identity&gt;</c>, the layout every bundle fetch already reads)
/// and writes each into the local store as its own generation, moving <c>_current</c> last, so a
/// local portal never reads a half-copied publication. It deletes nothing; retention is the owner's
/// prune job.
/// </summary>
public sealed record ArtifactStoreUpstream
{
    /// <summary>The upstream registry host (e.g. <c>cr.example.com</c>). Blank → no sync.</summary>
    [Description("Upstream registry host the sealed publications are pulled from")]
    public string? Registry { get; init; }

    /// <summary>The source names to replicate, as the publisher named them (e.g. <c>plugins</c>). Required with <see cref="Registry"/>.</summary>
    [Description("Source names to replicate (e.g. plugins)")]
    public ImmutableList<string> Sources { get; init; } = ImmutableList<string>.Empty;

    /// <summary>
    /// The <c>kubernetes.io/dockerconfigjson</c> Secret, in the owner's namespace, holding this
    /// environment's pull credential for <see cref="Registry"/> — a reference, never the credential.
    /// Required with <see cref="Registry"/>.
    /// </summary>
    [Description("Secret (dockerconfigjson) holding the upstream pull credential — a name, never a value")]
    public string? PullSecret { get; init; }

    /// <summary>Framework identities to replicate BESIDE the control image's own (which is always replicated) — e.g. a portal one build behind.</summary>
    [Description("Extra framework identities to replicate besides the control image's own")]
    public ImmutableList<string> Identities { get; init; } = ImmutableList<string>.Empty;

    /// <summary>When the sync runs (cron). Blank → every 30 minutes.</summary>
    [Description("Cron schedule of the sync (blank: every 30 minutes)")]
    public string? Schedule { get; init; }
}

/// <summary>
/// One source a control builds ITSELF into its store (Doc/Architecture/SharedArtifactStore, increment
/// 5): a git repository the upstream build server does not build. The build checks it out, compiles it
/// with the platform's own tester at the portal image's tag, and publishes the bundles as a sealed
/// generation of <see cref="Source"/>.
/// </summary>
public sealed record ArtifactStoreLocalSource
{
    /// <summary>The publication source name (a registry name component: lowercase letters, digits, <c>.</c>, <c>_</c>, <c>-</c>).</summary>
    [Description("Publication source name")]
    public string? Source { get; init; }

    /// <summary>The repository's HTTPS clone URL.</summary>
    [Description("HTTPS clone URL of the repository")]
    public string? Repository { get; init; }

    /// <summary>The branch or tag to build. Blank → <c>main</c>.</summary>
    [Description("Branch or tag to build (blank: main)")]
    public string? Ref { get; init; }

    /// <summary>A Secret in the owner's namespace whose <c>token</c> key holds a read token for the repository — a name, never a value. Blank → anonymous clone.</summary>
    [Description("Secret holding a read token (key: token) — a name, never a value")]
    public string? CredentialSecret { get; init; }
}

/// <summary>
/// Sticky sessions at the ingress. A Blazor circuit and its per-circuit hubs live on ONE pod
/// (<c>[PreferLocalPlacement]</c>), so a client bouncing between pods loses its session — the
/// cookie pins it. The nginx/AGIC annotation maps are the controller-specific spellings of the
/// same intent.
///
/// <para>The chart reads it (MeshWeaver#6825): when <see cref="Enabled"/>, the portal ingress
/// carries <c>nginx.ingress.kubernetes.io/affinity: cookie</c>, the
/// <c>session-cookie-name</c> from <see cref="CookieName"/> when stated, then
/// <see cref="NginxAnnotations"/> over both, and the flat <c>ingress.annotations</c> over all of
/// them — a hand-written annotation still wins. Disabled or absent renders none of it. The chart's
/// ingresses are nginx-shaped (the gRPC and MCP ingresses carry nginx annotations only), so
/// <see cref="AgicAnnotations"/> stays recorded intent and is not rendered.</para>
/// </summary>
public sealed record SessionAffinity
{
    /// <summary>Whether sessions are pinned to a pod.</summary>
    [Description("Pin sessions to one pod")]
    public bool Enabled { get; init; } = true;

    /// <summary>The affinity cookie name (<c>MEMEX_AFFINITY</c>).</summary>
    [Description("Affinity cookie name")]
    public string? CookieName { get; init; }

    /// <summary>ingress-nginx annotations expressing the affinity.</summary>
    [Description("nginx annotations")]
    public ImmutableSortedDictionary<string, string> NginxAnnotations { get; init; }
        = ImmutableSortedDictionary<string, string>.Empty;

    /// <summary>Application Gateway annotations expressing the affinity.</summary>
    [Description("Application Gateway annotations")]
    public ImmutableSortedDictionary<string, string> AgicAnnotations { get; init; }
        = ImmutableSortedDictionary<string, string>.Empty;
}

/// <summary>
/// How the host reaches the portal: the ingress class, the TLS secret and the annotations the
/// controller needs. The TLS secret is the FLAT field the chart reads — a nested
/// <c>tls: {secretName}</c> block was a dead key that left <c>spec.tls</c> without a secret and had
/// the controller serve ANOTHER host's default certificate (live cert errors, 2026-08-20, twice).
/// The secret pre-exists in the namespace; issuing and renewing it is the TLS step, not this record.
/// </summary>
public sealed record IngressSpec
{
    /// <summary>Ingress class (<c>webapprouting.kubernetes.azure.com</c> on AKS app routing).</summary>
    [Description("Ingress class")]
    public string? ClassName { get; init; }

    /// <summary>The <c>kubernetes.io/tls</c> secret for the host. Blank → <c>{namespace}-tls</c>.</summary>
    [Description("TLS secret name — blank means {namespace}-tls")]
    public string? TlsSecret { get; init; }

    /// <summary>
    /// The cert-manager <c>ClusterIssuer</c> that issues <see cref="TlsSecret"/>, rendered into the
    /// ingress as <c>cert-manager.io/cluster-issuer</c>. <b>Defaults to
    /// <see cref="DefaultClusterIssuer"/></b>, so an instance declared with a host and a TLS secret
    /// asks for its certificate without anyone writing an annotation — and a record written before
    /// this field existed gets one too, because an absent JSON member leaves this initializer
    /// standing.
    ///
    /// <para>🚨 This is a DEFAULT, not an override: a hand-written
    /// <c>cert-manager.io/cluster-issuer</c> in <see cref="Annotations"/> wins, so a record that
    /// names its own issuer keeps it. <c>none</c> is the explicit opt-out for a Secret created by
    /// other means (a self-signed local install, a certificate uploaded by hand) — the ingress then
    /// asks cert-manager for nothing, deliberately.</para>
    ///
    /// <para>Why it is typed rather than "just an annotation": a Provision renders the values from
    /// THIS record, never from a repository overlay. fabrikam.example.com had the issuer in its
    /// overlay and not on its record, so the rendered ingress asked for no certificate and the
    /// controller served another host's for nine hours (2026-09-15).</para>
    /// </summary>
    [Description("cert-manager ClusterIssuer for the TLS secret — 'none' opts out")]
    public string? ClusterIssuer { get; init; } = DefaultClusterIssuer;

    /// <summary>The fleet's ClusterIssuer: Let's Encrypt's production endpoint, what every public host is issued from.</summary>
    public const string DefaultClusterIssuer = "letsencrypt-prod";

    /// <summary>The value of <see cref="ClusterIssuer"/> that means "ask cert-manager for nothing".</summary>
    public const string NoClusterIssuer = "none";

    /// <summary>
    /// Controller annotations. The OIDC login callback answers with several large Set-Cookie
    /// headers; a large claims set exceeds nginx's default 4k proxy_buffer_size and the LOGIN
    /// answers 502, deterministically per user (2026-08-23) — hence
    /// <c>proxy-buffer-size: 16k</c> on every fleet instance.
    /// </summary>
    [Description("Ingress annotations")]
    public ImmutableSortedDictionary<string, string> Annotations { get; init; }
        = ImmutableSortedDictionary<string, string>.Empty;

    /// <summary>Sticky sessions. Null → not stated here.</summary>
    [Description("Session affinity")]
    public SessionAffinity? SessionAffinity { get; init; }
}

/// <summary>
/// The Next.js React front end (<c>clients/portal-next</c>), served at <c>/next</c> beside the
/// Blazor portal. 🚂 It ships INSIDE the platform portal image and the portal process serves it
/// (policy <c>portal-next-in-platform-image</c>) — so <see cref="Enabled"/> is the whole declaration, and /next is always the build
/// the portal runs (the chart's <c>templates/memex-portal/_portal-next.tpl</c>). When it is on, the chart also routes the
/// <c>/next</c> ingress path to it and renders <c>Portal__ReactAppUrl</c> into the portal's
/// ConfigMap, which is what lights up the per-user "Try the new frontend" toggle. Null → the
/// section renders nothing and the chart's own default (off) stands, so every record that does not
/// mention it deploys exactly as before.
///
/// <para>🚨 WHY IT IS A RECORD FIELD, measured. Until this existed the record could not say it, so
/// on both production portals <c>portal-next</c> ran as CLUSTER-ONLY DRIFT — a hand-applied
/// Deployment and Service with no Helm ownership, on an image tag that had never existed in ACR,
/// and 5+ days of <c>ImagePullBackOff</c> that no repository described because there was nowhere to
/// describe it (Systemorph/Memex#172). The overlays then carried a HAND-WRITTEN <c>portalNext:</c>
/// block under a header claiming the file is generated from this record — so the first re-render
/// would have deleted it and reverted <c>/next</c> to "not deployed", silently
/// (MeshWeaver.Plugins#1408).</para>
///
/// <para>🚂 ENABLED WITHOUT AN IMAGE IS THE BUNDLED SHAPE. It used to be refused, because the
/// chart's default image was the LOCAL developer tag (<c>meshweaver/portal-next:local</c>) and the
/// flag alone rendered an <c>ImagePullBackOff</c>; the chart's default is now the bundle. Hosting's
/// <c>HelmValues</c> lifts its refusal once this chart has shipped, and a record then states
/// <c>enabled</c> and nothing else.</para>
/// </summary>
public sealed record PortalNextSpec
{
    /// <summary>Whether the React front end is deployed and the <c>/next</c> path is routed to it.</summary>
    [Description("Deploy the React front end at /next")]
    public bool Enabled { get; init; }

    /// <summary>
    /// The DEVELOPER OVERRIDE: a separately built image (repository:tag) the chart runs in its own
    /// Deployment instead of the bundle. A deployment leaves it blank — an image here is a pin that no
    /// roll moves, which is what bundling /next into the portal image removed.
    /// </summary>
    [Description("Developer override: a separately built image (repository:tag) — blank serves /next from the portal image")]
    public string? Image { get; init; }

    /// <summary>Replicas. Null → the chart's 1. Stateless by design (every request mints its own token), so it scales with no sticky sessions.</summary>
    [Description("Developer override only: replicas of the separate image — blank means the chart's 1")]
    public int? Replicas { get; init; }

    /// <summary>
    /// The origin server-side rendering reaches the portal at, skipping the ingress round-trip.
    /// Blank → the chart's in-cluster Service. The BROWSER always talks same-origin, so this
    /// affects SSR only.
    /// </summary>
    [Description("Developer override only: the separate image's portal origin for server-side rendering — blank means the in-cluster Service")]
    public string? PortalOrigin { get; init; }
}

/// <summary>
/// One Key Vault secret the pod reads, by NAME: the configuration key it lands as, and the vault
/// object that holds it. <see cref="VaultSecret"/> may stay blank — it is then DERIVED from the
/// key by the fleet's naming rule <c>{keyVaultSecretPrefix}{Section}-{Key}</c>
/// (<c>Email__ClientSecret</c> → <c>memexcloud-Email-ClientSecret</c>), so a record that follows
/// the convention names each secret exactly once. A legacy object that does not follow it (the
/// unprefixed <c>github-app-privatekey</c>) states its name explicitly. Never a value.
/// </summary>
public sealed record KeyVaultSecretRef
{
    /// <summary>The configuration key the secret lands as — <c>Section__Key</c>, exactly as the portal reads it.</summary>
    [Description("Configuration key it lands as (Section__Key, e.g. Email__ClientSecret)")]
    public string Key { get; init; } = "";

    /// <summary>The vault object's name. Blank → derived from <see cref="Key"/> by the naming rule.</summary>
    [Description("Key Vault secret name — blank derives it as {prefix}{Section}-{Key}")]
    public string? VaultSecret { get; init; }

    /// <summary>
    /// A FLEET-SHARED vault object this one is a copy of (MeshWeaver.Plugins#1723) — the fleet
    /// GitHub App's private key lives under the control instance's prefix, and an instance that
    /// holds the same App maps it under its OWN prefix. The Provision materialises the copy
    /// (<c>hosting-kv-copy</c>) when the object is absent and keeps it as written when it exists,
    /// reporting a value that differs from the source as drift. Why a copy rather than a
    /// cross-prefix mapping: <c>hosting-kv-purge</c> deletes by prefix on teardown, so the first
    /// teardown of an instance mapping the shared object directly would take the fleet's credential
    /// with it. A NAME, never a value. Carried here (2026-09-13) so Plugins' Hosting module can
    /// compile against this contract (MeshWeaver.Plugins#1541) without a local copy of the record.
    /// </summary>
    [Description("Fleet-shared vault object this one is copied from on Provision (name only)")]
    public string? CopyFrom { get; init; }
}

/// <summary>
/// The pod's Key Vault secrets, DECLARED: the vault, the identity that reads it, and the secrets
/// by name. The chart renders the whole path from this one section — the SecretProviderClass
/// (<c>keyVaultSecrets</c> in values → <c>secretproviderclass.yaml</c>), the CSI volume, its
/// mount and the <c>envFrom</c> on the synced Secret — so a declared secret cannot be half-wired
/// and the record is the ONLY place a secret's NAME lives. Values never: the driver fetches them
/// from the vault at pod start.
///
/// <para>Why it exists: until 2026-08-30 every SecretProviderClass in the fleet was a hand-made
/// object, present in no repository, and the record could only point at it by name
/// (<see cref="KeyVaultSecretMount"/>, now the legacy escape hatch). Which secrets a pod carried
/// was knowable only from the cluster — and on the memex install a hand-made Secret patched onto
/// the live Deployment carried a SECOND copy of the Email configuration, in another letter case,
/// so which copy won was decided per pod start. The portal crashed with
/// <c>EmailConfigurationGuard</c>; nothing in any repo could see either half.</para>
///
/// <para>Adopting a hand-made SecretProviderClass: state its live <see cref="Name"/> and
/// <see cref="SyncedSecret"/> here, so <c>helm-release adopt</c> stamps ownership on the existing
/// objects instead of creating a second pair beside them — and drop the matching
/// <c>secretMounts</c> entry in the same change (a mount that names the same volume or class is a
/// named problem, never a silent duplicate).</para>
/// </summary>
public sealed record KeyVaultSecretsSpec
{
    /// <summary>The vault. Blank → the record's <c>keyVault</c>.</summary>
    [Description("Key Vault name — blank means the record's keyVault")]
    public string? VaultName { get; init; }

    /// <summary>The Entra tenant the vault lives in.</summary>
    [Description("Tenant id of the vault")]
    public string? TenantId { get; init; }

    /// <summary>
    /// The client id of the identity that READS the vault — the Key Vault Secrets Provider add-on's
    /// user-assigned identity (<c>az aks show … --query addonProfiles.azureKeyvaultSecretsProvider.identity.clientId</c>),
    /// which needs secret GET on the vault. An identifier, committed on purpose.
    /// </summary>
    [Description("Client id of the identity that reads the vault (the Key Vault Secrets Provider add-on's identity)")]
    public string? IdentityClientId { get; init; }

    /// <summary>The SecretProviderClass's name. Blank → <c>memex-portal-keyvault</c>. State the live name to adopt a hand-made one.</summary>
    [Description("SecretProviderClass name — blank means memex-portal-keyvault")]
    public string? Name { get; init; }

    /// <summary>The Kubernetes Secret the driver syncs into and the pod reads via envFrom. Blank → the SecretProviderClass's name.</summary>
    [Description("Synced Kubernetes Secret name — blank means the SecretProviderClass name")]
    public string? SyncedSecret { get; init; }

    /// <summary>The CSI volume's name. Blank → <c>kv-secrets</c>.</summary>
    [Description("Volume name — blank means kv-secrets")]
    public string? VolumeName { get; init; }

    /// <summary>Where the CSI volume is mounted (the mount is what keeps the sync alive). Blank → <c>/mnt/secrets-store</c>.</summary>
    [Description("Mount path — blank means /mnt/secrets-store")]
    public string? MountPath { get; init; }

    /// <summary>The secrets, by name. Empty renders nothing at all.</summary>
    [Description("The secrets, by name — configuration key and vault object")]
    public ImmutableList<KeyVaultSecretRef> Secrets { get; init; } = ImmutableList<KeyVaultSecretRef>.Empty;
}

/// <summary>
/// ⚠️ LEGACY ESCAPE HATCH — a Key Vault secret set the pod reads through a HAND-MADE
/// SecretProviderClass the record can only point at by name. Declare the secrets under
/// <see cref="KeyVaultSecretsSpec"/> instead: that renders the SecretProviderClass itself, so the
/// record says WHICH secrets, not merely where a cluster object lives. Kept for the transition —
/// all THREE halves still render from the chart: the CSI volume (its mount is what makes the driver
/// sync and rotate), the mount, and the <c>envFrom</c> on the synced Secret. Until 2026-08-23 they
/// were live <c>kubectl</c> patches that the next <c>helm upgrade</c> silently dropped, detaching
/// every AI provider key. The values in that Secret are secrets; this record names the objects only.
/// </summary>
public sealed record KeyVaultSecretMount
{
    /// <summary>The pod volume's name (<c>kv-secrets</c>).</summary>
    [Description("Volume name")]
    public string VolumeName { get; init; } = "";

    /// <summary>The SecretProviderClass in the namespace that maps vault secrets to keys.</summary>
    [Description("SecretProviderClass")]
    public string SecretProviderClass { get; init; } = "";

    /// <summary>The Kubernetes Secret the driver syncs it into (read via envFrom).</summary>
    [Description("Synced Kubernetes Secret name")]
    public string SyncedSecret { get; init; } = "";

    /// <summary>Where the CSI volume is mounted (the mount is what keeps the sync alive).</summary>
    [Description("Mount path")]
    public string MountPath { get; init; } = "";
}

/// <summary>
/// One language-model provider: its endpoint, the model ids it serves, its rank among providers.
/// A stated EMPTY endpoint is meaningful — it is how an instance turns a provider off that the
/// chart or a captured vault value would otherwise configure (AzureFoundry, 2026-08-25). Null
/// means "not stated here", and the projection then writes nothing for it.
/// </summary>
public sealed record ModelProvider
{
    /// <summary>The provider endpoint. "" = explicitly off; null = not stated.</summary>
    [Description("Endpoint — empty turns the provider off")]
    public string? Endpoint { get; init; }

    /// <summary>Model ids, by slot. A blank slot renders blank on purpose.</summary>
    [Description("Models, by slot")]
    public ImmutableList<string> Models { get; init; } = ImmutableList<string>.Empty;

    /// <summary>Rank among providers (0 first). Null → not stated.</summary>
    [Description("Order among providers (0 first)")]
    public int? Order { get; init; }

    /// <summary>Feature-flag for the provider. Null → not stated.</summary>
    [Description("Enabled")]
    public bool? Enabled { get; init; }

    /// <summary>
    /// Where this provider's endpoint PROCESSES prompts — an open vocabulary (<c>Eu</c>,
    /// <c>Global</c>, <c>Unknown</c>, or a region a module declares). Renders
    /// <c>{Section}__DataResidency</c>, which the catalog seeder stamps onto the section's model
    /// nodes. Null → not stated: the endpoint host may imply it, otherwise the models read Unknown,
    /// never EU.
    /// </summary>
    [Description("Processing region of the endpoint (Eu, Global, …) — blank = not stated")]
    public string? DataResidency { get; init; }

    /// <summary>What the endpoint does with prompts after answering (e.g. <c>ZDR</c>). Free text; renders <c>{Section}__DataRetention</c>. Null → not stated.</summary>
    [Description("Retention note, e.g. ZDR — blank = not stated")]
    public string? DataRetention { get; init; }

    /// <summary>
    /// The context window each model declares, in tokens, keyed by the model id as it appears in
    /// <see cref="Models"/> (<c>"z-ai/glm-5.3": 1048576</c>). The catalog seeder stamps it onto the
    /// model's node (<c>ModelDefinition.ContextWindowTokens</c>), which arms the context-window guard
    /// for that model; a model the map does not name stays unarmed, and the seeder says so by name.
    /// Declared, not derived (policy <c>declared-not-derived</c>): the record is the source of truth.
    ///
    /// <para>Renders as indexed PAIRS, <c>{Section}__ContextWindowTokens__{i}__Model</c> and
    /// <c>{Section}__ContextWindowTokens__{i}__Tokens</c>, in ordinal order of the model id —
    /// never with the id in the key: a model id carries <c>/</c>, which is not a valid ConfigMap or
    /// environment-variable name. A blank id renders nothing; a window that is not positive is
    /// refused at render. Empty → nothing rendered, so a record without the map renders exactly as
    /// before.</para>
    /// </summary>
    [Description("Context window in tokens per model id — a model not named stays unchecked")]
    public ImmutableDictionary<string, int> ContextWindowTokens { get; init; } =
        ImmutableDictionary<string, int>.Empty;
}

/// <summary>
/// Which model serves each tier — keyed by the instance's tier NODES (<c>Provider/Tier/{id}</c>):
/// <see cref="Utility"/>, <see cref="Chat"/>, <see cref="Reasoning"/>, <see cref="Review"/> and
/// <see cref="Coding"/>. One vocabulary from record to instance (Systemorph/MeshWeaver.Plugins#4862): a
/// tier renders as <c>AI__Tiers__{tier id}</c>, which the instance reads as the record's seed for the
/// tier node of that id.
///
/// <para>The old rank names <c>heavy</c>, <c>standard</c> and <c>light</c> are retired (Plugins#4882): a
/// stored record that still carries one has it ignored on read. Read a tier through <see cref="Model"/> or
/// <see cref="Declared"/>.</para>
/// </summary>
public sealed record ModelTiers
{
    /// <summary>The <c>utility</c> tier id — cheap background micro-jobs.</summary>
    public const string UtilityTier = "utility";

    /// <summary>The <c>chat</c> tier id — the everyday interactive round.</summary>
    public const string ChatTier = "chat";

    /// <summary>The <c>reasoning</c> tier id — multi-step analysis that is not code.</summary>
    public const string ReasoningTier = "reasoning";

    /// <summary>The <c>review</c> tier id — reviewing someone else's change.</summary>
    public const string ReviewTier = "review";

    /// <summary>The <c>coding</c> tier id — writing and changing code, the strongest model.</summary>
    public const string CodingTier = "coding";

    /// <summary>The tier ids this record names, cheapest first — the rank order of the shipped tier nodes.</summary>
    public static readonly ImmutableArray<string> TierIds =
        ImmutableArray.Create(UtilityTier, ChatTier, ReasoningTier, ReviewTier, CodingTier);

    /// <summary>The utility tier (background micro-jobs).</summary>
    [Description("Utility tier model")]
    public string? Utility { get; init; }

    /// <summary>The chat tier (the everyday round).</summary>
    [Description("Chat tier model")]
    public string? Chat { get; init; }

    /// <summary>The reasoning tier.</summary>
    [Description("Reasoning tier model")]
    public string? Reasoning { get; init; }

    /// <summary>The review tier (a second opinion on a change). The rank vocabulary had none.</summary>
    [Description("Review tier model")]
    public string? Review { get; init; }

    /// <summary>The coding tier (the strongest model).</summary>
    [Description("Coding tier model")]
    public string? Coding { get; init; }

    /// <summary>OBSOLETE forwarder of <see cref="Coding"/>: the <c>heavy</c> alias was removed in 4ba41fe5da (within major 4); kept so in-mesh source compiled against the older surface still builds. Reads <see cref="Coding"/>; an init sets it only when unset; never serialized.</summary>
    [Obsolete("The 'heavy' alias was removed in 4ba41fe5da; use Coding (the tier node's own name).", error: false)]
    [JsonIgnore]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string? Heavy
    {
        get => Coding;
        init => Coding ??= value;
    }

    /// <summary>OBSOLETE forwarder of <see cref="Reasoning"/>: the <c>standard</c> alias was removed in 4ba41fe5da (within major 4); kept so in-mesh source compiled against the older surface still builds. Reads <see cref="Reasoning"/>; an init sets it only when unset; never serialized.</summary>
    [Obsolete("The 'standard' alias was removed in 4ba41fe5da; use Reasoning (the tier node's own name).", error: false)]
    [JsonIgnore]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string? Standard
    {
        get => Reasoning;
        init => Reasoning ??= value;
    }

    /// <summary>OBSOLETE forwarder of <see cref="Chat"/>: the <c>light</c> alias was removed in 4ba41fe5da (within major 4); kept so in-mesh source compiled against the older surface still builds. Reads <see cref="Chat"/>; an init sets it only when unset; never serialized.</summary>
    [Obsolete("The 'light' alias was removed in 4ba41fe5da; use Chat (the tier node's own name).", error: false)]
    [JsonIgnore]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string? Light
    {
        get => Chat;
        init => Chat ??= value;
    }

    /// <summary>OBSOLETE forwarder: the legacy rank aliases no longer exist (removed in 4ba41fe5da), so none is ever in use. Always empty.</summary>
    /// <returns>An empty list.</returns>
    [Obsolete("The heavy/standard/light aliases were removed in 4ba41fe5da; there is nothing to sweep, this is always empty.", error: false)]
    public ImmutableList<string> LegacyAliasesInUse() => ImmutableList<string>.Empty;

    /// <summary>
    /// The model this record names for <paramref name="tierId"/> — trimmed, and null when blank or when
    /// the id is not one of <see cref="TierIds"/>. Case-insensitive, like a tier node's id. Pure.
    /// </summary>
    /// <param name="tierId">A tier id (<c>coding</c>).</param>
    /// <returns>The model id or node path, or null.</returns>
    public string? Model(string? tierId) =>
        Trimmed((tierId ?? "").Trim().ToLowerInvariant() switch
        {
            UtilityTier => Utility,
            ChatTier => Chat,
            ReasoningTier => Reasoning,
            ReviewTier => Review,
            CodingTier => Coding,
            _ => null,
        });

    /// <summary>Every tier this record names a model for, in <see cref="TierIds"/> order. Pure.</summary>
    /// <returns>(tier id, model) pairs; empty when no tier is named.</returns>
    public ImmutableList<KeyValuePair<string, string>> Declared() =>
        TierIds.Select(id => new KeyValuePair<string, string?>(id, Model(id)))
            .Where(t => t.Value is not null)
            .Select(t => new KeyValuePair<string, string>(t.Key, t.Value!))
            .ToImmutableList();

    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

    private static string? Trimmed(string? value) => Blank(value) ? null : value!.Trim();
}

/// <summary>The instance's AI providers and tier map. Keys ride the Key Vault half; these are endpoints and model ids.</summary>
public sealed record AiProviders
{
    /// <summary>Anthropic (direct or through an Azure AI services /anthropic/ endpoint).</summary>
    [Description("Anthropic")]
    public ModelProvider? Anthropic { get; init; }

    /// <summary>Azure AI Services (the /models endpoint).</summary>
    [Description("Azure AI Services")]
    public ModelProvider? AzureAis { get; init; }

    /// <summary>Azure AI Foundry — the MODEL provider only; embeddings read their own config.</summary>
    [Description("Azure AI Foundry (models only)")]
    public ModelProvider? AzureFoundry { get; init; }

    /// <summary>OpenRouter — the converged frontier catalog through one funded key.</summary>
    [Description("OpenRouter")]
    public ModelProvider? OpenRouter { get; init; }

    /// <summary>
    /// OpenRouter's EU ROUTE — the same account on <c>https://eu.openrouter.ai/api/v1</c>, requests
    /// decrypted and served in the EU only. It holds no key: the seeded <c>Provider/OpenRouterEU</c>
    /// references <c>Provider/OpenRouter</c>'s. Renders <c>OpenRouterEU__Models__N</c>,
    /// <c>OpenRouterEU__Endpoint</c> (an override of the EU default) and the section's
    /// <c>DataResidency</c> / <c>DataRetention</c>. Its <c>Order</c> and <c>Enabled</c> render
    /// nothing: the chart carries no such keys for it and nothing binds them.
    /// </summary>
    [Description("OpenRouter (EU route, the account key by reference)")]
    public ModelProvider? OpenRouterEU { get; init; }

    /// <summary>
    /// The processing region EVERY model this instance serves must satisfy — an open vocabulary
    /// (<c>Eu</c>). Renders <c>AI__RequiredDataResidency</c>; the portal then fails closed on any
    /// model or endpoint that does not satisfy it. Null → no requirement.
    /// </summary>
    [Description("Required processing region for every model (e.g. Eu) — blank = none")]
    public string? RequiredDataResidency { get; init; }

    /// <summary>The tier map.</summary>
    [Description("Model tiers")]
    public ModelTiers? Tiers { get; init; }
}

/// <summary>
/// Sign-in. Client ids are identifiers and live here; every client SECRET rides the Key Vault
/// half. A stated EMPTY client id is meaningful: the chart's defaults inject CHANGE_ME
/// placeholders for providers an instance never configured, which register half-schemes whose
/// empty secret throws on every request (no pod ever became ready, 2026-08-20) — "" makes the
/// app skip the scheme, null leaves the question to the vault half.
/// </summary>
public sealed record SignInSpec
{
    /// <summary>The authentication provider scheme; <c>Custom</c> on every fleet instance.</summary>
    [Description("Provider (Custom)")]
    public string? Provider { get; init; }

    /// <summary>The built-in developer login. Never on a public instance.</summary>
    [Description("Enable developer login")]
    public bool EnableDevLogin { get; init; }

    /// <summary>Entra app registration client id.</summary>
    [Description("Microsoft client id")]
    public string? MicrosoftClientId { get; init; }

    /// <summary>
    /// Entra tenant. Null → the chart's <c>organizations</c> (multi-tenant). Never "" — an env var
    /// cannot be null, so "" reached the portal as a tenant and the OIDC authority became
    /// <c>login.microsoftonline.com//v2.0</c>; every Microsoft sign-in 500-ed (2026-08-28).
    /// </summary>
    [Description("Microsoft tenant id — blank means multi-tenant")]
    public string? MicrosoftTenantId { get; init; }

    /// <summary>Google OAuth client id. "" = scheme off; null = not stated.</summary>
    [Description("Google client id — empty turns the scheme off")]
    public string? GoogleClientId { get; init; }

    /// <summary>LinkedIn OAuth client id. "" = scheme off; null = not stated.</summary>
    [Description("LinkedIn client id — empty turns the scheme off")]
    public string? LinkedInClientId { get; init; }

    /// <summary>Apple sign-in client id.</summary>
    [Description("Apple client id")]
    public string? AppleClientId { get; init; }

    /// <summary>
    /// True when <see cref="MicrosoftClientId"/> names the fleet's SHARED sign-in app for throwaway
    /// and test instances rather than an app registered for this instance alone. The control
    /// instance's governed Provision then ADDS this host's redirect URI
    /// (<c>https://{host}/signin-microsoft</c>) to that app and its Teardown REMOVES it, together
    /// with the client credential the Provision added under the deployment's id — through the
    /// operator identity, which owns the app, never by hand. Renders no portal key: the portal signs
    /// in through <see cref="MicrosoftClientId"/> exactly as for its own app. Entra has no wildcard
    /// web redirect URI, so a per-instance add and remove is the only shape; the app's redirect-URI
    /// limit bounds how many such instances may exist at once. Manual: MeshWeaver.Plugins
    /// <c>Hosting/SharedTestSignInApp</c>.
    /// </summary>
    [Description("Microsoft client id is the fleet's shared throwaway-instance app (Provision adds this host's redirect URI, Teardown removes it)")]
    public bool SharedThrowawayApp { get; init; }
}

/// <summary>
/// Approval step-up, rendered to <c>Authentication__StepUp__*</c>. Every field is optional and an
/// unstated one renders nothing, so the portal default applies — and the default of
/// <see cref="Enabled"/> is OFF: nothing changes until a record declares it. Declare
/// <see cref="EntraAuthenticationContext"/> BEFORE switching <see cref="Enabled"/> on, or every
/// Microsoft-account approval is refused as "not configured" (fail closed, by design). The tenant
/// admin's half — the authentication context and its Conditional Access policy — is listed on
/// <c>Doc/Architecture/ApprovalStepUp</c>.
/// </summary>
public sealed record StepUpSpec
{
    /// <summary>Every approval requires a step-up receipt.</summary>
    [Description("Require step-up on every approval")]
    public bool? Enabled { get; init; }

    /// <summary>The Conditional Access authentication context id (<c>c1</c>…<c>c99</c>) requested for Microsoft accounts.</summary>
    [Description("Entra authentication context id (c1–c99)")]
    public string? EntraAuthenticationContext { get; init; }

    /// <summary>The tenant step-up tokens must come from; required when the sign-in tenant is multi-tenant.</summary>
    [Description("Entra step-up tenant id — blank means the sign-in tenant")]
    public string? EntraTenantId { get; init; }

    /// <summary>Refuse a step-up token without an <c>amr</c> claim (portal default: true — <c>false</c> accepts <c>acrs</c> alone).</summary>
    [Description("Require an amr claim")]
    public bool? EntraRequireAmr { get; init; }

    /// <summary>Comma-separated <c>amr</c> values that count as phishing-resistant.</summary>
    [Description("Phishing-resistant amr values (comma-separated)")]
    public string? EntraPhishingResistantAmr { get; init; }

    /// <summary>Maximum age of the authentication when it arrives, in seconds (default 120).</summary>
    [Description("Maximum authentication age, seconds")]
    public int? MaxAuthAgeSeconds { get; init; }

    /// <summary>How long a receipt stays consumable, in seconds (default 300).</summary>
    [Description("Receipt lifetime, seconds")]
    public int? ReceiptLifetimeSeconds { get; init; }

    /// <summary>Whether the TOTP rung exists (default true).</summary>
    [Description("Allow the TOTP fallback")]
    public bool? AllowTotpFallback { get; init; }
}

/// <summary>
/// System email through Microsoft Graph (client-secret flow). The sender must be a DEDICATED mail
/// app holding <c>Mail.Send</c> as an admin-consented APPLICATION role — the portal's own sign-in
/// app carries only delegated scopes and cannot send in this flow; wiring it here looks complete
/// and delivers nothing. The client secret rides the Key Vault half — declared as
/// <c>Email__ClientSecret</c> under <see cref="KeyVaultSecretsSpec"/>. This section is the WHOLE
/// non-secret half: every <c>Email__*</c> key the chart's ConfigMap renders comes from here (the
/// shared <c>Email__SubscriptionClientState</c> webhook guard is a chart global). On 2026-08-30 the
/// memex install carried a SECOND copy of this section as a hand-made Secret on the live pod, in
/// another letter case, and which copy won was decided per pod start — hence "one home".
/// </summary>
public sealed record EmailSpec
{
    /// <summary>Whether outbound mail is on. Off falls through with almost no signal: one Error line per host start, /health still 200.</summary>
    [Description("Enable system email")]
    public bool Enabled { get; init; }

    /// <summary>The Graph sender app's client id.</summary>
    [Description("Sender app client id")]
    public string? ClientId { get; init; }

    /// <summary>The tenant the sender app lives in.</summary>
    [Description("Tenant id")]
    public string? TenantId { get; init; }

    /// <summary>The virtual inbox (an M365 shared mailbox, not a person).</summary>
    [Description("Mailbox address")]
    public string? MailboxAddress { get; init; }

    /// <summary>Managed identity instead of a client secret.</summary>
    [Description("Use managed identity")]
    public bool UseManagedIdentity { get; init; }

    /// <summary>
    /// Inbound mail through a Graph change-notification subscription on the mailbox. Needs the
    /// <c>Mail.ReadWrite</c> application permission and a public <see cref="WebhookBaseUrl"/>;
    /// on without either, the subscription is never created and inbound silently stays off.
    /// </summary>
    [Description("Enable inbound email (Graph subscription on the mailbox)")]
    public bool InboundEnabled { get; init; }

    /// <summary>The public base URL Graph calls back for notifications; the webhook is <c>{WebhookBaseUrl}/api/email</c>. Null → not stated.</summary>
    [Description("Public webhook base URL (Graph calls {url}/api/email)")]
    public string? WebhookBaseUrl { get; init; }

    /// <summary>Where the inbound triage lane's Forward action sends a mail. Empty makes the action report itself unavailable.</summary>
    [Description("Inbound forward address — empty disables Forward")]
    public string? InboundForwardAddress { get; init; }
}

/// <summary>
/// The GitHub App IDENTITY — identifiers, committed on purpose; the private key is the secret and
/// rides the Key Vault half. These live under the PORTAL config: committed one section up (under
/// the migration) they are never read, the overlay looks safe, and every deploy renders them
/// empty (2026-08-24 and again 2026-08-25, MeshWeaver#2210).
/// </summary>
public sealed record GitHubAppIdentity
{
    /// <summary>The App's client id.</summary>
    [Description("GitHub App client id")]
    public string? ClientId { get; init; }

    /// <summary>The installation id on the owner.</summary>
    [Description("Installation id")]
    public string? InstallationId { get; init; }

    /// <summary>The installation's owner (organisation).</summary>
    [Description("Installation owner")]
    public string? InstallationOwner { get; init; }

    /// <summary>
    /// The Key Vault object holding this App's PEM — read only when this identity is a record's
    /// <see cref="DeploymentContent.OpsGitHubApp"/>, i.e. the App a CONTROL instance dispatches
    /// this deployment's pipelines as. It names WHICH object the control instance must mount; it
    /// is never a secret itself. Blank on a record that states <c>keyVaultSecretPrefix</c> means
    /// the fleet's own name, <c>{keyVaultSecretPrefix}GitHub-App-PrivateKey</c>.
    /// <para>On <see cref="DeploymentContent.GitHubApp"/> — this portal's own identity — it is
    /// inert: that PEM arrives as <c>GitHub__App__PrivateKey</c> through the portal's secret
    /// mount, not through a record field.</para>
    /// </summary>
    [Description("Key Vault object holding the PEM (ops identity only)")]
    public string? PrivateKeySecret { get; init; }

    /// <summary>
    /// The configuration key the CONTROL instance reads this App's PEM from — the key its own
    /// record maps <see cref="PrivateKeySecret"/> onto (<c>GitHub__Apps__{id}__PrivateKey</c> in a
    /// <c>keyVaultSecrets</c> entry, read in-process as <c>GitHub:Apps:{id}:PrivateKey</c>). Blank
    /// means that derived default for the deployment's id. A control instance that has not mounted
    /// it refuses the dispatch NAMING both this key and the vault object — a dispatch as the wrong
    /// App would be worse than no dispatch.
    /// </summary>
    [Description("Configuration key the control instance reads the PEM from (ops identity only)")]
    public string? PrivateKeyConfigKey { get; init; }
}

/// <summary>
/// The instance-lifecycle operator: on the CONTROL instance, and only there. The identity it arms
/// can delete namespaces and drop databases across the fleet — this block on a tenant record
/// would hand that tenant's pod a start-a-cluster-powerful-job token. Off by default is a
/// security property. The environment is named keys (KEY=VALUE reach every operator Job);
/// nothing here is secret.
/// </summary>
public sealed record HostingOperatorSpec
{
    /// <summary>Whether this instance runs lifecycle actions for the fleet.</summary>
    [Description("Run the hosting operator here (the control instance only)")]
    public bool Enabled { get; init; }

    /// <summary>The namespace operator Jobs run in. Blank → <c>memex-ops</c>.</summary>
    [Description("Operator namespace")]
    public string? Namespace { get; init; }

    /// <summary>The service account the Jobs run as. Blank → <c>hosting-operator</c>.</summary>
    [Description("Operator service account")]
    public string? ServiceAccount { get; init; }

    /// <summary>The operator image — THE chart version it deploys, baked in.</summary>
    [Description("Operator image")]
    public string? Image { get; init; }

    /// <summary>Environment for every Job: resource group, DNS group, portal identity, OIDC issuer, ingress IP, paywall URL.</summary>
    [Description("Job environment (KEY=VALUE)")]
    public ImmutableSortedDictionary<string, string> Environment { get; init; }
        = ImmutableSortedDictionary<string, string>.Empty;

    /// <summary>
    /// WHICH executor runs this instance's lifecycle actions: <c>Job</c> (the in-cluster operator
    /// Job; needs <see cref="Enabled"/>, <see cref="Image"/> and the jobrunner token) or
    /// <c>Actions</c> (Systemorph/Memex <c>aks-ops.yml</c>, dispatched through the
    /// <c>systemorph-com</c> GitHub App and approved in the mesh, Plugins#1738). Independent of
    /// <see cref="Enabled"/> on purpose: the Actions path runs with the Job DISABLED, which is the
    /// point, since it leaves no cluster credential in the portal. Blank means <c>Job</c>.
    /// Renders <c>Hosting__Operator__Executor</c>, which the portal reads as
    /// <c>Hosting:Operator:Executor</c>.
    /// </summary>
    [Description("Executor: Job (in-cluster operator Job) or Actions (aks-ops.yml through the GitHub App)")]
    public string? Executor { get; init; }

    /// <summary>
    /// The ONE user id that may approve its own request: the maintainer of a single-admin
    /// installation, compared with the id the mesh stamps on the approval write. It is read by every
    /// approval gate of the installation (policy <c>sole-maintainer-approval</c>): instance actions on
    /// any executor, and operation requests. Each such approval is stamped and logged as a
    /// self-approval. Blank means nobody may, and the approver must differ from the requester.
    /// Renders <c>Hosting__Operator__Maintainer</c> (<c>Hosting:Operator:Maintainer</c>; the name
    /// predates the wider scope).
    /// </summary>
    [Description("Maintainer: the one user id that may approve its own request")]
    public string? Maintainer { get; init; }

    /// <summary>
    /// Whether the declared <see cref="Maintainer"/> SIGNS ALONE: their one valid signature satisfies
    /// a governed activity's <c>Signatures</c> gate of any <c>count</c> (policy
    /// <c>sole-maintainer-approval</c>; MeshWeaver.Plugins <c>SoleMaintainerApproval.SignsAloneKey</c>).
    /// For a single-person installation, such as a test instance with no confidential data, where a
    /// count-2 gate could otherwise never go green. False, the default, renders no key and keeps
    /// every count as it is. Declared HERE and only here, for the reason <see cref="Maintainer"/> is:
    /// a node or a standard an administrator can write would let them turn a two-person rule into a
    /// one-person rule for themselves. It changes nothing without a maintainer, and the signature must
    /// still be valid (eligible, own write, bound, fresh). Renders
    /// <c>Hosting__Operator__MaintainerSignsAlone</c> (<c>Hosting:Operator:MaintainerSignsAlone</c>).
    /// </summary>
    [Description("Maintainer signs alone: the maintainer's one signature satisfies a signature gate of any count")]
    public bool MaintainerSignsAlone { get; init; }

    /// <summary>
    /// Whether this is a CUSTOMER instance that governs itself (policy <c>customer-instance-governance</c>).
    /// When true, the governed actions the instance REQUESTS from its control instance are approved by
    /// the instance's OWN global administrators, attested by the instance over its signed lane, under
    /// the sole-maintainer rule with <see cref="Maintainer"/> as the declared maintainer. No
    /// administrator of the control instance is required for them. The instance may request only
    /// <c>Restart</c>, <c>Recycle</c>, <c>Logs</c> and <c>Sample</c>; rolls and every other kind stay
    /// with the control instance (policy <c>customer-instance-requests</c>). False, the default, keeps
    /// the control-side approval rule unchanged, which is right for every instance Systemorph manages.
    /// The control plane reads it from the record. The flag itself is not rendered into the portal's
    /// configuration; what it changes there is how the instance reads the record's <c>ai</c> block:
    /// with a model named in it, the record SEEDS the instance's model settings and is their CEILING
    /// (<see cref="DeploymentPortalConfig.ModelGovernanceKey"/>, policy <c>model-settings-seed-and-ceiling</c>).
    /// </summary>
    [Description("Customer-governed: the instance's own global administrators approve the actions it requests")]
    public bool CustomerGoverned { get; init; }

    /// <summary>
    /// The Key Vault objects this instance's OWN global administrators may write through the control lane
    /// (<c>instance-secret-write</c>; core <c>Doc/Architecture/SecretSealing</c>): object names, nothing else. The
    /// control plane refuses a write for any object not listed here, so an administrator of an installation can never
    /// write an arbitrary vault object, only the ones its record has already made theirs. <b>Empty by default</b>:
    /// until a record opts in, nothing changes for it. Read by the control plane from the record; never rendered
    /// into the portal's configuration.
    /// </summary>
    [Description("Self-service secrets: the vault objects this instance's own administrators may write through the control lane")]
    public System.Collections.Immutable.ImmutableList<string> SelfServiceSecrets { get; init; } =
        System.Collections.Immutable.ImmutableList<string>.Empty;

    /// <summary>
    /// 🔐 The Key Vault objects a GUEST may write for this record through a setup intake on another installation
    /// (<c>instance-secret-write</c> with <c>guest: true</c>; MeshWeaver.Plugins <c>InstanceSecretWrites</c> → guest intake): object
    /// names, each under this record's <see cref="DeploymentContent.KeyVaultSecretPrefix"/>. The control plane refuses a guest
    /// write for any object not listed here, and PARKS every admitted one for a global administrator's approval: a guest is
    /// no administrator anywhere. <b>Empty by default</b>: until a record opts in, nothing changes for it. Read by the control
    /// plane from the record; never rendered into the portal's configuration.
    /// </summary>
    [Description("Intake secrets: the vault objects a guest may write for this record through a setup intake")]
    public System.Collections.Immutable.ImmutableList<string> IntakeSecrets { get; init; } =
        System.Collections.Immutable.ImmutableList<string>.Empty;

    /// <summary>
    /// 🔐 The record ids of the installations whose setup intakes may file a guest's write for this record
    /// (<see cref="IntakeSecrets"/>). The speaking installation is established by its OWN announcement key, and must be listed
    /// here. <b>Empty by default.</b> Read by the control plane from the record; never rendered into the portal's configuration.
    /// </summary>
    [Description("Intake from: the installations whose setup intakes may file a guest's secret write for this record")]
    public System.Collections.Immutable.ImmutableList<string> IntakeFrom { get; init; } =
        System.Collections.Immutable.ImmutableList<string>.Empty;

    /// <summary>
    /// THE executor rule, shared by <see cref="DeploymentRecordExtensions.WithOperatorExecutor"/>
    /// and <see cref="DeploymentPortalConfig.PortalConfig"/> (so by both renderers): trimmed and
    /// case-folded to <c>Job</c> or <c>Actions</c>; null for blank, which the portal and the chart
    /// both read as Job. Returns false, with the trimmed value in <paramref name="canonical"/>, for
    /// anything else: the portal reads every value but <c>Actions</c> as Job, so a misspelling must
    /// be refused rather than delivered. Pure.
    /// </summary>
    public static bool TryCanonicalExecutor(string? raw, out string? canonical)
    {
        var value = (raw ?? "").Trim();
        canonical = value.Length == 0 ? null
            : string.Equals(value, "Actions", StringComparison.OrdinalIgnoreCase) ? "Actions"
            : string.Equals(value, "Job", StringComparison.OrdinalIgnoreCase) ? "Job"
            : value;
        return canonical is null or "Job" or "Actions";
    }
}

/// <summary>
/// The instance's OWN database, as a separate Helm release in its namespace (Doc/Architecture/
/// InClusterDatabases): a CloudNativePG Cluster on the cluster's <c>db</c> node pool — primary and
/// standby in two zones — whose owner credentials are generated in-cluster into the Secret
/// <c>{Release}-app</c>. Present → the portal connects to <c>{Release}-rw</c> and the Provision
/// installs the database release instead of creating a database on a shared server; absent → the
/// record's <see cref="DeploymentContent.DatabaseServer"/> / <see cref="DeploymentContent.DatabaseHost"/>
/// as before. Names and sizes only; nothing here is secret.
/// </summary>
public sealed record InClusterDatabaseSpec
{
    /// <summary>The database release (and CloudNativePG Cluster) name. Blank → <c>{namespace}-db</c>.</summary>
    [Description("Database release name — blank derives {namespace}-db")]
    public string? Release { get; init; }

    /// <summary>PostgreSQL instances: primary + standbys, each in its own zone. Null → 2.</summary>
    [Description("Instances (primary + standbys, one per zone)")]
    public int? Instances { get; init; }

    /// <summary>The volume size per instance. Blank → <c>32Gi</c>.</summary>
    [Description("Volume size per instance")]
    public string? Size { get; init; }

    /// <summary>The zonal StorageClass. Blank → <c>memex-db-premiumv2</c> (the platform's).</summary>
    [Description("Storage class — blank uses the platform's zonal Premium SSD v2 class")]
    public string? StorageClass { get; init; }
}

/// <summary>OpenTelemetry export.</summary>
public sealed record TelemetrySpec
{
    /// <summary>The OTLP collector endpoint.</summary>
    [Description("OTLP endpoint")]
    public string? OtlpEndpoint { get; init; }

    /// <summary>The OTLP protocol (<c>grpc</c>).</summary>
    [Description("OTLP protocol")]
    public string? OtlpProtocol { get; init; }
}

/// <summary>
/// The rollout drain. <see cref="DrainSeconds"/> is the answer to "how long may a user keep working
/// on the OLD build after a roll?": the pod's preStop waits for its last Blazor circuit to close,
/// bounded by this ceiling. 120s cut people off mid-task; the k8s default of 30s SIGKILLed the
/// portal mid-drain with a live Orleans silo, leaving ZOMBIE membership entries that timed out
/// writes mesh-wide. The session drain stops <see cref="ShutdownMarginSeconds"/> short of the
/// ceiling and RETURNS, so SIGTERM is delivered with room to shut down in (#1971).
/// </summary>
public sealed record DrainSpec
{
    /// <summary>Termination grace and the drain ceiling, seconds.</summary>
    [Description("Drain ceiling in seconds (termination grace)")]
    public int DrainSeconds { get; init; } = 1800;

    /// <summary>How much of the ceiling is reserved for the host's own shutdown.</summary>
    [Description("Shutdown margin in seconds")]
    public int ShutdownMarginSeconds { get; init; } = 120;
}

/// <summary>
/// The startup probe budget: <c>periodSeconds × failureThreshold</c> is how long a cold boot may
/// take before the pod is killed. The default 5 × 60 = 5 minutes fits a plain boot. It is what
/// bounds a NodeType BAKE (PreWarm gate) and a cold assembly-cache recycle on an SMB volume —
/// an identity flip on Azure Files exceeded it and looped (2026-08-29). The rollout's
/// progress deadline is DERIVED from this budget by the chart, never a second free number.
/// </summary>
public sealed record StartupProbeSpec
{
    /// <summary>Seconds between probes.</summary>
    [Description("Probe period in seconds")]
    public int PeriodSeconds { get; init; } = 5;

    /// <summary>Seconds one probe may take.</summary>
    [Description("Probe timeout in seconds")]
    public int TimeoutSeconds { get; init; } = 5;

    /// <summary>Failures before the pod is killed.</summary>
    [Description("Failures before the pod is killed")]
    public int FailureThreshold { get; init; } = 60;

    /// <summary>The whole budget in seconds. Pure.</summary>
    public int BudgetSeconds => PeriodSeconds * FailureThreshold;
}

/// <summary>
/// Where the portal keeps its state inside the pod. <see cref="DataRoot"/> holds what MUST survive
/// restarts and be SHARED across replicas (DataProtection keys, the NodeType assembly cache, the
/// NuGet cache) — it is the <c>data</c> volume. Content and users have their own volumes so a
/// heap-sized cache never fills the content share.
/// </summary>
public sealed record StorageLayout
{
    /// <summary>The persistence backend; <c>Filesystem</c> on every fleet instance.</summary>
    [Description("Persistence backend")]
    public string Backend { get; init; } = "Filesystem";

    /// <summary>The shared state root (the data volume's mount).</summary>
    [Description("Data root")]
    public string DataRoot { get; init; } = "/data";

    /// <summary>Where landed modules live. Blank → the data root.</summary>
    [Description("Modules root — blank means the data root")]
    public string? ModulesRoot { get; init; }

    /// <summary>The content collection's base path (the content volume's mount).</summary>
    [Description("Content path")]
    public string ContentPath { get; init; } = "/mnt/content";

    /// <summary>The content collection's name.</summary>
    [Description("Content collection name")]
    public string ContentName { get; init; } = "content";

    /// <summary>The content source type.</summary>
    [Description("Content source type")]
    public string ContentSourceType { get; init; } = "FileSystem";

    /// <summary>The graph store.</summary>
    [Description("Graph storage type")]
    public string GraphStorageType { get; init; } = "PostgreSql";

    /// <summary>The graph store's file path (the filesystem fallback). Blank → <c>{DataRoot}/graph</c>.</summary>
    [Description("Graph storage path — blank means {DataRoot}/graph")]
    public string? GraphStoragePath { get; init; }

    /// <summary>Where Claude Code keeps per-user config (the users volume). Null → not stated.</summary>
    [Description("Claude Code config root (per-user)")]
    public string? ClaudeCodeConfigDirRoot { get; init; }
}

// ─────────────────────────────── the LIVE-ONLY layers ───────────────────────────────
// Two things reach a running pod that no values file renders, and that a record with no slot for
// them cannot compare itself against: the chart's own Secret, whose keys come from the Key Vault
// "values half" an operator captured, and the inline `env:` entries somebody set with `kubectl`.
// Both are DECLARATIVE here — they render nothing. Their whole job is to make the record and the
// cluster comparable without a false diff, and to make an instance's ENV PRECEDENCE readable from
// one file. See HelmValues.EnvPrecedence.

/// <summary>
/// One environment variable set INLINE on the live Deployment's pod spec — the highest-precedence
/// layer there is, above every <c>envFrom</c>.
///
/// <para>🚨 THIS RENDERS NOTHING, DELIBERATELY. An inline entry is out-of-band by construction: the
/// chart never emits one, and <c>helm upgrade</c> does not remove one either — three-way merge
/// removes only what helm previously OWNED, measured 2026-09-03 on helm v3.21.1 and v4.2.4 with a
/// positive control (<c>Doc/Architecture/ChartDriftSemantics</c>). So an inline entry SURVIVES
/// every deploy and keeps outranking the ConfigMap and every synced Secret. Recording it does not
/// create it and dropping it does not delete it; what recording buys is that the record stops
/// silently DISAGREEING with the pod, and that a drift report can subtract what is known and
/// deliberate from what is a surprise.</para>
///
/// <para>🚨 NEVER A CREDENTIAL VALUE. Where the entry carries a secret — <c>memex</c> and
/// <c>memex-cloud</c> each hold a plugin-registry instance key inline, in plaintext, readable by
/// anything that can <c>get deploy</c> — set <see cref="IsSecret"/> and leave <see cref="Value"/>
/// null. <c>HelmValues.Problems</c> REFUSES a record that states both, because these nodes sync to
/// a git repository.</para>
/// </summary>
public sealed record InlineEnvOverride
{
    /// <summary>The environment variable's name, exactly as it appears on the pod (<c>Section__Key</c>).</summary>
    [Description("Environment variable name, as set on the pod")]
    public string Key { get; init; } = "";

    /// <summary>
    /// The value, when it is not a credential. Null means "not recorded" — either because it is a
    /// secret (<see cref="IsSecret"/>) or because nobody has written it down yet; the two are
    /// different and only the first is a good reason.
    /// </summary>
    [Description("Value — omit for a credential")]
    public string? Value { get; init; }

    /// <summary>True when the value is a credential. It is then NEVER recorded here.</summary>
    [Description("The value is a credential and is not recorded here")]
    public bool IsSecret { get; init; }

    /// <summary>
    /// What this entry stands over, if anything: the name of the <c>envFrom</c> source that also
    /// supplies the key (a synced Secret, or <c>memex-portal-config</c> for the chart's ConfigMap).
    /// Blank means the inline entry is the SOLE source — dropping it would EMPTY the key, which is
    /// the opposite of the usual worry and true of more entries than people expect
    /// (<c>PluginCatalog__RegistryUrl</c> on both fleet instances, <c>Features__Ai__Clis__*</c> on
    /// memex, <c>Speech__*</c> and <c>Commerce__BaseUrl</c> on memex-cloud).
    /// </summary>
    [Description("The envFrom source it shadows — blank means it is the only source")]
    public string? Shadows { get; init; }

    /// <summary>
    /// Whether the shadowed source is known to carry the SAME value. <c>true</c> = redundant today
    /// (removing it changes nothing now, but the next change to the other source will silently fail
    /// to take effect); <c>false</c> = the pod runs something no committed file states; null = not
    /// compared, which is the honest answer whenever the other source is a Secret, because a drift
    /// check must not copy the credentials it audits onto a CI runner's disk.
    /// </summary>
    [Description("Does the shadowed source agree? Unset means not compared (a Secret)")]
    public bool? AgreesWithShadowed { get; init; }

    /// <summary>Why it is still there, in one line. An entry with no reason is a to-do, not a decision.</summary>
    [Description("Why it is still set inline")]
    public string? Reason { get; init; }

    /// <summary>What retires it — an issue reference, so the entry has an end rather than a history.</summary>
    [Description("What retires it (issue reference)")]
    public string? RetiredBy { get; init; }

    /// <summary>
    /// The record's DECLARATION that this retired entry is to be removed although its shadowed source
    /// carries a DIFFERENT value — a deliberate value change, not a de-duplication. Without it, a
    /// retired entry whose <see cref="AgreesWithShadowed"/> is <c>false</c> refuses the Reconcile by
    /// name, because removing it changes what the portal reads.
    ///
    /// <para>🚨 A declaration on the row, never a flag on an action: the Reconcile reads it from the
    /// record, and the Hosting plugin acts on it only together with <see cref="RetiredBy"/>, a
    /// non-blank <see cref="Reason"/>, a recorded <see cref="Value"/>, <see cref="Shadows"/> naming the
    /// chart's ConfigMap and <see cref="ShadowedValue"/> stating what that ConfigMap carries. A
    /// credential (<see cref="IsSecret"/>) is never removed this way: the plan shows both values.
    /// The removal is its own destructive plan step, so it needs an approval, and the operator
    /// re-measures both values in the cluster before it writes (<c>Doc/Architecture/ChartDriftSemantics</c>
    /// → "Removing an entry despite a difference").</para>
    /// </summary>
    [Description("Remove it although the shadowed source carries a different value")]
    public bool RemoveDespiteDifference { get; init; }

    /// <summary>
    /// The value the shadowed source (<see cref="Shadows"/>) carries for this key — what the pod reads
    /// once the inline entry is gone. DECLARED rather than derived, because the chart renders many
    /// ConfigMap keys through its own templates, so no record renderer can recompute every one. Required
    /// by <see cref="RemoveDespiteDifference"/>; the operator refuses when the live source no longer
    /// carries exactly this value, and reads it back after the removal. Never a credential's value.
    /// </summary>
    [Description("The value the shadowed source carries (never a credential)")]
    public string? ShadowedValue { get; init; }
}

/// <summary>
/// A pod VOLUME on the live portal Deployment that no file renders — and every mount of it. The volume
/// twin of <see cref="InlineEnvOverride"/>: recorded so the record can STATE what the Audit reports as
/// <c>volumes live-only</c> / <c>mounts live-only</c>, and, through <see cref="RetiredBy"/>, END it.
///
/// <para>🚨 A live-only pod-spec field SURVIVES EVERY ROLL. <c>helm upgrade</c>'s three-way merge
/// removes only what helm previously owned, and a strategic merge keeps a list entry it does not name,
/// so each roll copies the volume into the new ReplicaSet (Doc/Architecture/ChartDriftSemantics).
/// Measured on <c>memex</c>: a Secret volume <c>hosting-jobrunner-token</c> at
/// <c>/var/run/secrets/hosting-operator</c>, from the retired Job-runner path, rode along on every
/// roll; once its Secret was deleted, every new pod stuck in <c>FailedMount</c>.</para>
///
/// <para>Declarative: recording an entry does not create the volume, and dropping it does not remove
/// it. Only an entry with <see cref="RetiredBy"/> is acted on — the Reconcile's
/// <c>RetireLiveOnlyVolume</c> remedy removes it (<c>hosting-volume-retire</c>) after re-measuring in
/// the cluster that the chart does not render it and that no container still reads
/// <see cref="MountPath"/>.</para>
/// </summary>
public sealed record LiveOnlyVolume
{
    /// <summary>The pod volume's name, exactly as on the Deployment's pod template.</summary>
    [Description("Pod volume name, as on the live Deployment")]
    public string Name { get; init; } = "";

    /// <summary>
    /// Where the containers mount it. Every live mount of the volume must be at this path, and the
    /// retirement refuses while any container still reads it (command, args, env, or a ConfigMap or
    /// Secret the container reads).
    /// </summary>
    [Description("Mount path in the containers")]
    public string MountPath { get; init; } = "";

    /// <summary>
    /// What the volume is made of, for the reader — <c>secret/&lt;name&gt;</c>,
    /// <c>configMap/&lt;name&gt;</c>, <c>pvc/&lt;name&gt;</c>. Names only, never a value; informational,
    /// the retirement measures the live template rather than trusting this.
    /// </summary>
    [Description("Its source, e.g. secret/<name> (names only)")]
    public string? Source { get; init; }

    /// <summary>Why it is (or was) there, in one line. An entry with no reason is a to-do, not a decision.</summary>
    [Description("Why it is on the pod")]
    public string? Reason { get; init; }

    /// <summary>What retires it — an issue reference, so the entry has an end rather than a history.</summary>
    [Description("What retires it (issue reference)")]
    public string? RetiredBy { get; init; }
}

/// <summary>
/// A foreign-language GATE sidecar in the portal pod — a participant that reaches the portal's
/// loopback-bound trusted gRPC endpoint, so that reachability across the shared pod network
/// namespace IS the authentication. It executes Code nodes of its language exactly as the
/// in-process Roslyn kernel executes C# ones.
///
/// <para>Recorded because it is a container the instance RUNS: on <c>memex</c> the python and node
/// gates have been in the pod since 2026-08-24 as a hand-applied <c>kubectl patch</c>, declared in
/// no repository, while the chart has supported rendering them from values all along. A record that
/// cannot state them describes an instance with one container where three run.</para>
/// </summary>
public sealed record GateSpec
{
    /// <summary>The language key the chart renders the sidecar under (<c>python</c>, <c>node</c>, <c>pandas</c>).</summary>
    [Description("Language (python, node, pandas)")]
    public string Language { get; init; } = "";

    /// <summary>Whether the gate is included. A gate RUNS when it is enabled AND an image is supplied.</summary>
    [Description("Enabled")]
    public bool Enabled { get; init; } = true;

    /// <summary>The sidecar image. Blank ⇒ no sidecar, so a bare install never crash-loops on a missing image.</summary>
    [Description("Sidecar image — blank means the gate does not run")]
    public string? Image { get; init; }

    /// <summary>The mesh address the gate registers at. Blank → the chart's default for the language.</summary>
    [Description("Mesh address — blank means the chart's default")]
    public string? Address { get; init; }
}

/// <summary>
/// A precondition on WHEN a Continuous deployment takes a candidate image — never on WHICH tags it
/// may take. Declared on the control instance's record (Systemorph/Memex
/// <c>docs/control-instance.md</c> §4):
/// <c>"rollGate": { "after": ["memex-cloud", "memex"], "soakMinutes": 120, "approval": "required" }</c>.
///
/// <para>A gated deployment rolls onto a platform build only once every deployment named in
/// <see cref="After"/> has converged on that build (or a newer one) and gone
/// <see cref="SoakMinutes"/> without a <c>StuckRoll</c> or a <c>Critical</c> issue, and its Roll
/// then ALWAYS waits for a human approval — the unattended routed-roll lane is refused for it. It
/// names no tag, no image and no ceiling, so it is not a pin: the record keeps
/// <c>updatePolicy: Continuous</c> and the fleet pattern, and the Memex repository's
/// <c>scripts/check-no-pins.py</c> (rule 6) refuses any other key in it.</para>
///
/// <para>Absent (the default, and every record before this type existed) ⇒ no gate at all, and the
/// deployment rolls exactly as before.</para>
/// </summary>
public sealed record RollGate
{
    /// <summary>The deployment ids that must have converged and soaked on a build before this one takes it.</summary>
    [Description("Deployments that must converge and soak on a build first")]
    public ImmutableList<string> After { get; init; } = ImmutableList<string>.Empty;

    /// <summary>How long each of <see cref="After"/> must have run the build without a StuckRoll or Critical issue.</summary>
    [Description("Soak time, in minutes, without a StuckRoll or Critical issue")]
    public int SoakMinutes { get; init; }

    /// <summary>Always <c>required</c>: every roll of a gated deployment waits for a global administrator's approval.</summary>
    [Description("Approval — always 'required'")]
    public string? Approval { get; init; }
}
