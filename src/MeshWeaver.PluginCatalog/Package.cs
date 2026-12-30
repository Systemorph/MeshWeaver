using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json.Serialization;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// How ONE installed package takes updates — the per-package policy, separate from the platform's
/// image policy on <c>Admin/UpdatePolicy</c> (maintainer, 2026-09-14: <i>"continuous update is set
/// globally; it should be separate for the platform and for each module"</i>). It governs BOTH
/// halves of a package update — its node content (<see cref="PackageUpdateReconciler"/>) and its
/// compiled module bundle (<see cref="RegistryUpdateReconciler"/>) — so a package is either
/// tracking its registry, reminding, or pinned, never one half without the other.
///
/// <para>🚨 The enum ORDER is binary contract: the hub serializer drops whichever member is zero on
/// write (<c>WhenWritingDefault</c>), which is why <see cref="PackageManifest.UpdatePolicy"/> is
/// nullable rather than this enum being reordered. Do not reorder.</para>
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PackageUpdatePolicy>))]
public enum PackageUpdatePolicy
{
    /// <summary>Land every change unattended — content and module — the moment the registry serves
    /// a newer content identity or a newer bundle for this platform.</summary>
    Auto,

    /// <summary>Tell the administrators once per candidate (a notification on the install record;
    /// the catalog card offers Update) and install nothing until a person acts.</summary>
    Notify,

    /// <summary>Pinned: neither land nor remind. Updates are applied only by an explicit install —
    /// the catalog's Update, the Store's Provision — never by the reconciler.</summary>
    None,
}

/// <summary>
/// What an installable package delivers into the mesh.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PackageKind>))]
public enum PackageKind
{
    /// <summary>Authored mesh content (agents, skills, model providers, docs, decks,
    /// course material) — installed by importing the folder's nodes into a partition.</summary>
    Content,

    /// <summary>A capability shipped as SOURCE: the manifest's <c>nodeTypeConfiguration</c> plus the
    /// package's <c>Source/*.cs</c> become a NodeType the mesh compiles live (Roslyn) on install via
    /// its existing compile/release flow — no rebuild, no NuGet.</summary>
    Code,

    /// <summary>A whole node-native plugin repo (node-per-file): a Space root carrying a
    /// <c>PluginManifest</c>, its <c>NodeType</c> nodes and their <c>Source/*.cs</c>, docs and data —
    /// each file is already a MeshNode at its CANONICAL path (no per-partition rebase). Installed by
    /// importing the nodes verbatim and compiling every NodeType live. This is the shape the
    /// <c>MeshWeaver.Plugins</c> repo ships (the node IS the manifest).</summary>
    NodeRepo,
}

/// <summary>
/// The manifest describing one installable package. In the plugins repo each installable folder
/// carries a <c>package.json</c> that deserializes to this record; it is also the content of the
/// <c>Package</c> node written to the installed-packages registry so the catalog can show
/// installed / update-available status. Kept deliberately small.
/// </summary>
public record PackageManifest
{
    /// <summary>Stable package id (e.g. <c>"data-analyst-agent"</c>). Also the installed-record id.</summary>
    public string Id { get; init; } = "";

    /// <summary>Human-readable display name.</summary>
    public string? Name { get; init; }

    /// <summary>One-line description shown in the catalog.</summary>
    public string? Description { get; init; }

    /// <summary>What the package delivers (content today; code later).</summary>
    public PackageKind Kind { get; init; } = PackageKind.Content;

    /// <summary>The mesh partition the package installs into (e.g. <c>"Agent"</c>, <c>"Skill"</c>).</summary>
    public string? TargetPartition { get; init; }

    /// <summary>Package version string (compared to the installed record for update-available status).</summary>
    public string? Version { get; init; }

    /// <summary>
    /// The module's content version from its CI-maintained <c>manifest.lock</c>
    /// (<see cref="ModuleManifest.ModuleVersion"/>) — a hash of the module's own files, unlike
    /// <see cref="Version"/> which is the whole-repo commit sha. When both the catalog entry and the
    /// installed record carry it, equality means "nothing to sync": the card shows Installed and an
    /// update request skips without fetching a single file. Null for packages without a manifest
    /// (legacy behavior applies).
    /// </summary>
    public string? ModuleVersion { get; init; }

    /// <summary>
    /// The module's RELEASED SemVer from its <c>manifest.lock</c>
    /// (<see cref="ModuleManifest.Version"/>) — the number published as the git tag
    /// <c>&lt;Module&gt;/vX.Y.Z</c> and the one dependents pin against.
    ///
    /// <para>🚨 Distinct from all three neighbours, and none of them substitutes for it:
    /// <see cref="Version"/> is the whole-repo commit sha, <see cref="ModuleVersion"/> is a content
    /// HASH (exact but unordered — it cannot express "newer"), and the plugin node's own
    /// <c>PluginContent.version</c> carries only the AUTHORED <c>MAJOR.MINOR</c>. The PATCH is
    /// derived by <c>gen-manifests.py</c> from the content hash, so ThreeBody reads <c>1.3</c> on
    /// its node while its lock and tag say <c>1.3.2</c>.</para>
    ///
    /// <para>Persisted because the portal otherwise has no way to name the version a module was
    /// actually released at: the lock is a repo artifact that GitSync does not carry into the mesh.
    /// A package feed that invented its own number instead would fork the version namespace away
    /// from the tags — the exact drift <c>tag-modules.py</c> exists to prevent ("one version, one
    /// tree — forever").</para>
    ///
    /// <para>Null for a package whose manifest predates versioning.</para>
    /// </summary>
    public string? ReleasedVersion { get; init; }

    /// <summary>The package's folder within the source repo. Set by the source while listing;
    /// not authored in <c>package.json</c>.</summary>
    public string? SourceFolder { get; init; }

    /// <summary>
    /// The registry SOURCE this package came from (<c>PluginCatalog:Sources:N:Name</c> — e.g.
    /// <c>Plugins</c>, <c>Education</c>). Stamped by the registry as it merges its sources; never
    /// authored in a repo. It is what lets a consumer scope an action to a source it trusts —
    /// specifically <c>PluginCatalog:InstallByDefault</c>, which must be able to say "install the
    /// platform repo" WITHOUT sweeping in paid course content the same instance may also be
    /// granted. Null when the registry predates this field: a source-scoped default then matches
    /// nothing, which fails closed (installs nothing) rather than installing the wrong thing.
    /// </summary>
    public string? Source { get; init; }

    /// <summary>
    /// 🚨 WHERE this install came from — the repository (and subdirectory) or the registry whose
    /// source performed it, in <see cref="InstallOrigin"/>'s canonical form. Install-record only:
    /// stamped by the install funnel (<see cref="CatalogLayoutAreas.InstallOrUpdate"/>) from the
    /// SOURCE's own identity, overwriting anything a listed manifest carried, and carried forward
    /// on a re-stamp by a source that names none (<c>PackageInstaller.SeedOrigin</c>).
    ///
    /// <para>It is what an UNATTENDED update binds to (MeshWeaver#6526): the update watcher takes a
    /// candidate only from the origin recorded here, so a second watched repository listing the same
    /// id is ignored. A record that predates the field ADOPTS its origin on its first unattended
    /// update when exactly one watched repository lists the package, and is refused — by name, on
    /// the platform bell — when two or more do (<see cref="InstallOrigin.Decide"/>).</para>
    /// </summary>
    public string? Origin { get; init; }

    /// <summary>
    /// The REPOSITORY the package's files come from (<c>https://github.com/{owner}/{repo}</c>) —
    /// stamped by a repository-backed source while listing (<see cref="NodeRepoPackageSource"/>),
    /// carried through a registry to its consumers, and kept on the install record. With
    /// <see cref="InstalledFromRef"/> and the <see cref="InstalledFiles"/> keys it names where each
    /// installed file lives, which is how the NodeType page's <c>Code</c> area reads a file from
    /// its repository as the viewer (<c>ICodeSourceFiles</c>). Not authored in a repo; null for a
    /// source with no repository (a local checkout, a hand-built catalog) and on records written
    /// before the field existed, which then show the mesh copy.
    ///
    /// <para>🚨 Naming the repository grants nothing: a private repository answers only a reader
    /// whose own GitHub account can see it.</para>
    /// </summary>
    public string? RepositoryUrl { get; init; }

    /// <summary>
    /// The licence this package is offered under, as an SPDX id or expression
    /// (<c>Apache-2.0</c>, <c>Apache-2.0 OR MIT</c>). Authored on the plugin root's
    /// <c>content.license</c>; when absent it is filled from the SOURCE's declared default (a
    /// repo's own LICENSE, recorded once in <c>PluginCatalog:Sources:N:DefaultLicense</c>).
    ///
    /// <para>🚨 Null means UNSPECIFIED, and must stay null rather than defaulting to anything.
    /// A fallback records a grant the copyright holder already made; inventing one for a
    /// third-party repo would assert a licence its author never gave. Surfacing "unspecified" is
    /// the honest answer, and it is what lets a UI ask before installing.</para>
    /// </summary>
    /// <summary>
    /// The <c>Graph:Storage:Type</c> this package PROVIDES, when it ships a storage backend —
    /// <c>PostgreSql</c>, <c>Cosmos</c>, <c>Snowflake</c>. Null for every ordinary package.
    ///
    /// <para>🚨 This is what lets the first-run setup wizard offer a database it does not yet have.
    /// A fresh instance has no storage, so it cannot install anything the ordinary way — but it CAN
    /// register, list what its plan entitles it to, and land a module: module installation runs
    /// BEFORE persistence selection reads <c>Graph:Storage</c>, which is the whole reason a storage
    /// backend can arrive as a boot pack at all (see <c>CosmosStorageProviderAttribute</c>).</para>
    ///
    /// <para>The name must match the key the pack registers its <c>IStorageAdapterFactory</c> under,
    /// or the wizard records a backend that never resolves and the instance fails at its NEXT boot
    /// with <c>Unknown storage type</c> — after the wizard is gone.</para>
    /// </summary>
    public string? StorageType { get; init; }

    public string? License { get; init; }

    /// <summary>
    /// The digest-addressed OCI reference of this package's bundle in the fleet's registry —
    /// <c>cr.meshweaver.cloud/plugins/&lt;source&gt;/&lt;package&gt;@sha256:…</c> — stamped by the
    /// REGISTRY on the catalog index (<c>/api/plugins</c>) from its record of pushed publications
    /// (<see cref="IPublicationArtifacts"/>). Null, the default, on every package the registry has
    /// not pushed and on every catalog before the field existed; never authored on a plugin root.
    /// Additive: a reader that predates it ignores it, and the setup wizard's listing keeps its shape.
    /// </summary>
    public string? Artifact { get; init; }

    /// <summary>
    /// For <see cref="PackageKind.Code"/> packages only: the NodeType configuration lambda source
    /// (e.g. <c>"config =&gt; config.WithContentType&lt;Widget&gt;().AddLayout(...)"</c>). The installer
    /// synthesizes a <c>NodeType</c> node with this configuration and imports the package's
    /// <c>Source/*.cs</c> files as its Code nodes; the mesh then compiles it live (Roslyn) — no
    /// rebuild, no NuGet.
    /// </summary>
    public string? NodeTypeConfiguration { get; init; }

    /// <summary>Ids of other packages this one depends on. Advisory for now.</summary>
    public ImmutableList<string> Requires { get; init; } = [];

    /// <summary>
    /// 🚨 The package ids THIS package replaces — a rename or a merge (the package root's
    /// <c>supersedes</c> array, <c>Doc/Architecture/PackageSupersession</c>). The package's own
    /// declaration, shipped by pull request and released with it, is the governed instruction to
    /// retire each one on every instance that installs this package: module retired, hubs closed,
    /// install record removed when there is one, the partition torn down — through the ONE
    /// package-uninstall request (<see cref="PackageSupersession"/>), and refused by name when the
    /// old partition holds user data or another installed package still requires it. Empty (the
    /// default) retires nothing; an id that is ABSENT here is never a removal.
    /// </summary>
    public ImmutableList<string> Supersedes { get; init; } = [];

    /// <summary>
    /// The parameters this package needs its ENVIRONMENT to supply — a connection string, another
    /// service's endpoint, a provisioned value (the package root's <c>parameters</c> array).
    ///
    /// <para>🚨 A declared parameter the environment does not supply REFUSES the install, loudly,
    /// naming the exact env var to provision (<see cref="PackageParameters.Require"/>, on the one
    /// install funnel). Never a half-configured install and never a silent skip: content that
    /// installs without its connection string fails at first use with nothing pointing back at the
    /// missing key. <c>Optional = true</c> opts a parameter out of the gate.</para>
    ///
    /// <para>Empty (the default) = the package needs nothing beyond the platform, which is every
    /// package before this field existed; the empty default round-trips loss-free under
    /// default-suppressing serialization.</para>
    /// </summary>
    public ImmutableList<PackageParameter> Parameters { get; init; } = [];

    /// <summary>
    /// The compiled MODULE this package delivers (#1664): the module's entry-assembly name WITHOUT
    /// extension (e.g. <c>MeshWeaver.Social</c>) — the same identity <c>Modules:Assemblies</c>
    /// entries and <c>modules/&lt;name&gt;/</c> folders use. Null (the default) = a pure content /
    /// code package, which is every package before this field existed.
    ///
    /// <para>Non-null routes the package through the module funnel ON TOP of its normal content
    /// install: after the content lands, the consumer fetches the package's bundle from the
    /// registry's <c>/api/plugins/bundles</c>, verifies the framework MVID
    /// (<c>PrebuiltAssemblySeeder.DeclineReason</c> — the ONE identity), and lands the module via
    /// <c>ModuleLandingService</c> (restart-as-activation). The registry side serves the module's
    /// bytes for any installed record carrying this field. A MIXED package — content nodes plus a
    /// compiled module in one Store product (the MeshWeaver.SocialMedia shape) — is exactly this
    /// field on an ordinary node-repo package.</para>
    ///
    /// <para>Authored on the plugin root's <c>content.module</c> (node-repo format) or a
    /// <c>package.json</c>; read while listing (<see cref="NodeRepoPackageSource"/>) and carried
    /// onto the install record by the ordinary record stamp, so the registry's bundle index can
    /// offer the module without re-reading the repo.</para>
    /// </summary>
    public string? Module { get; init; }

    /// <summary>
    /// The package's declared platform FLOOR (<c>content.minMeshVersion</c> — the field plugin
    /// authors already write): the minimum MeshWeaver version its author says the compiled module
    /// requires. 🚨 It HOLDS at runtime (policy <c>package-min-mesh-version</c>): a version whose
    /// floor is comparable with the running platform and strictly above it is not used — an
    /// update is held and the installed version keeps running (<see cref="HeldUpdate"/>), a fresh
    /// install is refused, a module bundle is not landed — decided by
    /// <see cref="MeshWeaver.Plugin.Packaging.PlatformFloor"/>, where a floor that cannot be
    /// ordered against the running version proceeds as advisory. The pack-time lint
    /// (<c>check-module-platform-floor.py</c>) still refuses a floor the build platform cannot
    /// satisfy. Null = none declared (most modules need none). Carried onto the install record and
    /// surfaced on the registry's bundle index.
    /// </summary>
    public string? MinMeshVersion { get; init; }

    /// <summary>
    /// The package's authored upper platform CAP (<c>content.maxMeshVersion</c>, policy
    /// <c>package-mesh-version-cap</c>, <c>Doc/Architecture/ModuleVersioning</c> → "The upper cap"):
    /// the newest platform set its modules may be BUILT and TESTED against. A capped package builds
    /// on the highest ready build-server deployment at or above <see cref="MinMeshVersion"/> and at
    /// or below this cap instead of <c>latest</c>. It has no runtime meaning: no install, update or
    /// landing decision reads it, and it never holds a platform roll. Null = none (the normal case:
    /// the package builds against <c>latest</c>). Validated by <c>resolve-platform.py
    /// --check-caps</c>.
    /// </summary>
    public string? MaxMeshVersion { get; init; }

    /// <summary>Why the package is capped (<c>content.capReason</c>, one line) — required beside
    /// <see cref="MaxMeshVersion"/>, null without one.</summary>
    public string? CapReason { get; init; }

    /// <summary>The node path of the item tracking the package's migration to <c>latest</c>
    /// (<c>content.capTracking</c>) — required beside <see cref="MaxMeshVersion"/>, null without one.</summary>
    public string? CapTracking { get; init; }

    /// <summary>
    /// The package is part of the platform's DEFAULT INSTALL: every instance that can see it in a
    /// catalog installs it automatically at startup (<see cref="InstanceAutoRegistrationService"/>),
    /// with public read established by the installer
    /// (<c>{TargetPartition}/_Policy · PublicRead = true</c>) so its content is reachable by every
    /// user — signed in or not — without a per-user or per-instance install step.
    ///
    /// <para>Authored on the package root's own content (<c>"preInstalled": true</c> inside the
    /// node-repo <c>index.json</c>'s <c>content</c>, or on a <c>package.json</c> manifest) and read
    /// off it while listing. It is the manifest's ONE statement of "this ships with the platform";
    /// nothing else needs configuring, and the flag is honoured identically on a registry instance
    /// (its own git sources) and on a consumer instance (the registries it pulls from).</para>
    ///
    /// <para>Default <c>false</c> — the CLR default — so it round-trips loss-free under
    /// default-suppressing serialization (the declared-<c>true</c> bool trap, see
    /// <see cref="AutoUpdate"/>).</para>
    /// </summary>
    public bool PreInstalled { get; init; }

    /// <summary>
    /// 🚨 This package is an APP every instance carries — the narrow DEFAULT-APPS lane (Threads,
    /// Examples). Authored as <c>"defaultApp": true</c> on the package root's content, read off it
    /// while listing exactly like <see cref="PreInstalled"/>.
    ///
    /// <para>Unlike <see cref="PreInstalled"/> — dropped wholesale on an instance whose deployment
    /// record names an explicit package set (policy <c>declared-package-set-is-exact</c>) — a default
    /// app is selected there too; the single exception, named in that policy. It is suppressed only by
    /// an explicit <c>PluginCatalog:InstallPreInstalledPackages=false</c>
    /// (<see cref="InstanceAutoRegistrationService"/>'s <c>DefaultAppsApply</c>). It adds NOTHING else:
    /// no public read, no gating change — pair it with <c>preInstalled</c> and <c>tier: free</c> on the
    /// root, which is what the platform's own default apps do.</para>
    ///
    /// <para>Default <c>false</c> — the CLR default — so it round-trips loss-free under
    /// default-suppressing serialization (the declared-<c>true</c> bool trap, see
    /// <see cref="AutoUpdate"/>).</para>
    /// </summary>
    public bool DefaultApp { get; init; }

    /// <summary>
    /// The host platforms this package can run on (<c>"hosts": ["mac"]</c> on the package root's content),
    /// or null for any host. Carried by the listing so an instance that reads the registry applies the
    /// same gate as one that reads the repository (<see cref="PackageHosts"/>): the default install skips
    /// a package whose hosts exclude the host. Null from a registry that predates the field, which keeps
    /// that instance's behaviour as it was.
    /// </summary>
    public ImmutableList<string>? Hosts { get; init; }

    /// <summary>
    /// What this package must be TOLD before it works, as its own manifest declares it — carried
    /// from the plugin's <c>content.configuration</c> so a CONSUMER (the first-run setup wizard)
    /// can render the declaration instead of hard-coding a form per plugin.
    ///
    /// <para>Empty, the default, means "nothing", which is every package's behaviour today: it
    /// installs and nothing is asked. Adoption is additive, and a reader that predates the field
    /// ignores it.</para>
    /// </summary>
    public ImmutableList<PackageConfigRequirement> Configuration { get; init; } = [];

    /// <summary>
    /// 🚨 Set on a catalog entry the registry declares in this instance's default set but REFUSES
    /// by plan tier (#4097) — the typed verdict the listing carries beside the granted packages
    /// (<see cref="RegistryListing.Refused"/>), folded into a manifest so the package card and the
    /// unattended default install can say it in the package's own row. Never on an installable
    /// entry, never on an install record (<see cref="JsonIgnoreAttribute"/>): a refused package is
    /// not installed, and <see cref="RegistryPackageSource.ListPackages"/> — what every other
    /// consumer reads — never carries one.
    /// </summary>
    [JsonIgnore]
    public Mesh.Security.PlanTierRefusal? Refusal { get; init; }

    /// <summary>Whether this entry is a plan-tier refusal rather than an installable package.</summary>
    [JsonIgnore]
    public bool IsRefused => Refusal is not null;

    /// <summary>The manifest-shaped row for a plan-tier refusal (#4097): the package's identity,
    /// its module and tier, pre-installed by definition, with <see cref="Refusal"/> set.</summary>
    public static PackageManifest FromRefusal(Mesh.Security.PlanTierRefusal refusal, string? source) => new()
    {
        Id = refusal.PackageId,
        Name = refusal.PackageId,
        Module = refusal.Module,
        Tier = refusal.RequiredTier,
        PreInstalled = true,
        Source = source,
        Refusal = refusal,
    };

    // ── storefront metadata (read off the root node when listing; all optional) ──

    /// <summary>The store's browse-by-category key (the root node's <c>category</c>).</summary>
    public string? Category { get; init; }

    /// <summary>The root node's icon — an inline <c>&lt;svg&gt;</c>, an emoji, or an image URL.</summary>
    public string? Icon { get; init; }

    /// <summary>The purchase price (the root content's <c>price</c>). Null = not purchasable.</summary>
    public decimal? Price { get; init; }

    /// <summary>ISO currency code of <see cref="Price"/>.</summary>
    public string? Currency { get; init; }

    /// <summary>
    /// The subscription PLAN this package belongs to (the root content's <c>tier</c> — <c>free</c>,
    /// <c>personal</c>, <c>pro</c>, <c>dedicated</c>, <c>enterprise</c>), lower-cased; null when the
    /// package declares none, which the registry reads as platform BASELINE (rank 0 — covered by
    /// every plan).
    ///
    /// <para>🚨 Read here because the registry's ENTITLEMENT decision keys on it: a plan-scoped
    /// grant entry (<c>Plugins/*@personal</c>) licenses the packages of a source by their tier,
    /// and leaving the field unread would make every such entry license nothing — the same
    /// dead-metadata class <c>preInstalled</c>, <c>contactEmail</c> and <c>module</c> each were.
    /// Carried onto the install record by the ordinary stamp, so the bundle index can decide
    /// without re-reading the repo.</para>
    /// </summary>
    public string? Tier { get; init; }

    /// <summary>
    /// The sales contact (the root content's <c>contactEmail</c>). Set = the package is sold
    /// CONTACT-SALES rather than self-service: the Store's cover offers "Contact sales" instead of a
    /// buy button, and the content is gated exactly as a priced package's is.
    ///
    /// <para>🚨 Read here because the ENTITLEMENT and ACCESS decisions key on the manifest, not on
    /// the Store's own view of the root: a contact-sales package that named no price used to arrive
    /// as FREE, so <see cref="PackageEntitlement.Authorize"/> waved it through with no admin and
    /// <see cref="PackageInstaller.EnsureDeclaredAccess"/> published the whole partition
    /// (<c>_Policy · PublicRead = true</c>) until the Store's <c>PluginGate</c> darkened it again.
    /// The package said "talk to us before you use this" and the install path could not hear it —
    /// the same dead-metadata defect <c>preInstalled</c> and <c>publicSegments</c> each had (#920).
    /// <see cref="PackageEntitlement.IsCommercial"/> now counts it.</para>
    /// </summary>
    public string? ContactEmail { get; init; }

    /// <summary>The store-card picture URL (the root content's <c>poster</c>).</summary>
    public string? Poster { get; init; }

    /// <summary>
    /// The partition's declared PUBLIC child segments (the root content's <c>publicSegments</c>).
    /// For a FREE package (<see cref="Price"/> 0 or absent) that declares any, the installer scopes
    /// the public read to exactly these segments: root Public+Anonymous Viewer grants (the cover and
    /// the declared segments become readable by everyone) plus Public+Anonymous Viewer DENIES on
    /// every other child segment — the same shape the Store's <c>CatalogGate</c>/<c>PluginGate</c>
    /// seed. Empty (the default) on a free package means the WHOLE partition is public
    /// (<c>_Policy · PublicRead = true</c>); on a priced package the field is advisory to the
    /// entitlement machinery and the installer writes nothing. Read off the root node while listing
    /// (<see cref="NodeRepoPackageSource"/>) or straight from a <c>package.json</c>; empty default
    /// round-trips loss-free under default-suppressing serialization.
    /// </summary>
    public ImmutableList<string> PublicSegments { get; init; } = [];

    /// <summary>
    /// The partition's declared PROTECTED child segments (the root content's
    /// <c>protectedSegments</c>) — the segments that must stay CLOSED to the Public/Anonymous
    /// subjects even on a partition that is otherwise published in full. The inverse of
    /// <see cref="PublicSegments"/>: that one names the only public surfaces of an otherwise gated
    /// partition, this one names the only gated surfaces of an otherwise public one. Underscore
    /// satellites are allowed and are the normal case — a submission inbox lives at
    /// <c>{partition}/_Submissions</c>.
    ///
    /// <para>🚨 <b>Read here because the ACCESS SHAPE keys on it, and leaving it unread published a
    /// submission inbox (MeshWeaver#4716).</b> This was dead metadata in core — the same defect class
    /// <c>preInstalled</c>, <c>publicSegments</c> and <c>contactEmail</c> each had (#920) — while the
    /// Store's <c>PluginGate</c> (in-mesh source in MeshWeaver.Plugins, invisible to any build or
    /// grep over this repository) authored and honoured it. Two consequences followed, and both are
    /// core's:</para>
    /// <list type="number">
    ///   <item>a partition declaring one still got the fully-public shape
    ///     (<c>_Policy · PublicRead = true</c>), under which a Public/Anonymous deny is INERT on the
    ///     C# read path — so the protection the Store applied was none there
    ///     (<c>PublicReadIsNotSuppressedByADenyTest</c>); and</item>
    ///   <item>the legacy-gate heal on
    ///     <see cref="PackageInstaller.EnsureDeclaredAccess"/>'s fully-public branch read those very
    ///     denies as pre-#902 damage and RETIRED them on the next boot, republishing the segment.</item>
    /// </list>
    /// <para>With the declaration visible, such a partition is published through root
    /// Public+Anonymous Viewer GRANTS instead — the one mechanism the C# evaluator and the SQL
    /// projection resolve identically — and the declared denies are never retired.</para>
    /// </summary>
    public ImmutableList<string> ProtectedSegments { get; init; } = [];

    // ── install-record metadata (null on catalog entries; set when written to the registry) ──

    /// <summary>
    /// The git ref this package was installed from. Null until installed.
    ///
    /// <para>🚨 An install records the EXACT COMMIT the source served
    /// (<see cref="PackageFetch.Commit"/> — the registry's install response carries it), so the
    /// combo verifier checks the installed content against that commit rather than the source
    /// repository's moving <c>HEAD</c> (MeshWeaver#3848). Only when the source cannot name a
    /// commit is the requested ref (a branch, <c>HEAD</c>) recorded instead — the shape every
    /// record written before the decision carries until its next update restamps it.</para>
    /// </summary>
    public string? InstalledFromRef { get; init; }

    /// <summary>When the package was installed (UTC). Null until installed.</summary>
    public DateTimeOffset? InstalledAtUtc { get; init; }

    /// <summary>Number of content nodes upserted on the last install. Null until installed.</summary>
    public int? InstalledNodeCount { get; init; }

    /// <summary>
    /// The principal that AUTHORIZED this install — the global admin who clicked Install on a
    /// commercial package (<see cref="PackageEntitlement.IsCommercial"/>), or the governed
    /// <c>package.provision</c> activity (<c>Governance/Activities/{id}</c>) whose verified
    /// signatures authorized it: the install record names WHICH activity, which is the audit. Null
    /// on a free package and on anything installed unattended (boot-time provisioning has no
    /// principal).
    ///
    /// <para>It exists so an UNATTENDED update can be authorized the same way the install was
    /// (#830): <see cref="PluginUpdateWatcher"/> re-verifies this principal before applying a
    /// commercial package's delta — a person must STILL be a global admin, so revoking the admin
    /// stops the syncing too; an activity must still verify for this package
    /// (<see cref="PackageEntitlement.WhyNotAuthorizingActivity"/>). A
    /// re-stamp carries the existing value forward (<c>PackageInstaller.SeedAuthorizedBy</c>) — the
    /// record built on an update starts from the catalog manifest, which never carries it.</para>
    /// </summary>
    public string? AuthorizedBy { get; init; }

    /// <summary>
    /// The module manifest's per-file hash map at install time (<see cref="ModuleManifest.Files"/>)
    /// — the baseline the NEXT update diffs against to touch only what really changed. Null until
    /// installed from a manifest-carrying package (a null baseline falls back to the legacy full
    /// install path).
    /// </summary>
    public ImmutableSortedDictionary<string, string>? InstalledFiles { get; init; }

    /// <summary>
    /// 🚨 The COMPARISON RULE under which a full install last compared every declared node of this
    /// package with the node the mesh stored (<see cref="PackageInstaller.InstallComparisonEpoch"/>);
    /// null on a record stamped before the rule was versioned.
    ///
    /// <para><b>Why the record has to carry it.</b> <see cref="InstalledFiles"/> and
    /// <see cref="ModuleVersion"/> are hashes of the SOURCE. The up-to-date exit and the
    /// incremental diff trust them as a statement about the MESH — "every file at this hash is
    /// stored as the package ships it" — and that statement is only as good as the comparison that
    /// decided, file by file, whether to write. When that comparison was blind to a member, the
    /// install skipped the write, stamped the file's hash anyway, and every later install read the
    /// equal hash and never looked again: <c>Governance/NameCheck</c> stayed
    /// <c>keepsHistory: true</c> through a reinstall on a platform whose comparison could see the
    /// difference (MeshWeaver.Plugins#2786). A record stamped under any OTHER rule than the installer
    /// reading it applies — older, or newer from a pod on a later image during a roll — is therefore
    /// not a baseline: the next install of the package is a full one, which compares every stored
    /// node with the package and stamps that installer's rule.</para>
    ///
    /// <para>Only a FULL install stamps the current rule. An incremental update compares only the
    /// files whose hash moved, so it carries the previous value forward.</para>
    /// </summary>
    public int? ComparisonEpoch { get; init; }

    /// <summary>
    /// 🚨 The declared files this install PARSED and could NOT turn into a node — the half of "is
    /// this file a node" that only the writer can answer (MeshWeaver#3659).
    ///
    /// <para><b>Why the record has to carry it.</b> The install-completeness sweep derives what a
    /// package owes the mesh from <see cref="InstalledFiles"/> through
    /// <see cref="PackageInstaller.NodePathForFile(string, MeshWeaver.Hosting.Persistence.Parsers.FileFormatParserRegistry)"/>,
    /// which holds PATHS and no bytes. That answers the by-design exclusions and the claimed-extension
    /// question — and it structurally cannot answer the third: a file whose extension IS claimed can
    /// still fail to become a node on its CONTENT. A well-formed <c>package.json</c> or
    /// <c>tsconfig.json</c> sitting inside a package folder carries no <c>$type</c>/<c>id</c>/
    /// <c>nodeType</c>, so <c>JsonFileParser</c> answers "no node here" and the installer writes
    /// nothing — while the sweep counts <c>{Pkg}/tsconfig</c> as a node the install owed the mesh and
    /// reports it ABSENT, at Error, on every boot of every pod, FOREVER. No reinstall can heal it: the
    /// same bytes fail the same way, so the line's own remedy ("reinstalling it now repairs it") is
    /// false for exactly this class, and it is spelled identically to the genuinely lost node the
    /// sweep exists to find.</para>
    ///
    /// <para><b>So the writer records it instead of the reader re-deriving it.</b> This is the same
    /// shape #3685 used for the extension half — ONE predicate, asked by the side that can answer —
    /// and deliberately NOT another exclusion list: a list would have to grow a case for every new
    /// carry-along shape, which is what let a <c>.tsx</c> and then a <c>package.json</c> through.</para>
    ///
    /// <para>🚨 <b><c>null</c> and empty are different answers, and only a WHOLE-PACKAGE look may
    /// produce the empty one.</b> <c>null</c> means no install has recorded an answer — a record
    /// stamped before this field existed, or one whose only writes since were partial — so the sweep
    /// behaves exactly as it did before rather than reading it as a clean zero. An EMPTY set is the
    /// positive claim that every declared node candidate has been parsed and all of them became
    /// nodes.</para>
    ///
    /// <para>🚨 An UPDATE examines only the files it fetched, so it may not make that claim on its
    /// own: <c>PackageInstaller.MergeUnreadableFiles</c> merges its findings onto an existing answer
    /// (carrying forward the files it did not look at, dropping those that have left the package),
    /// and where there is no existing answer to build on it returns <c>null</c> rather than an empty
    /// set. Two fetched files out of two hundred cannot certify the other one hundred and
    /// ninety-eight (Copilot review).</para>
    /// </summary>
    public ImmutableSortedSet<string>? UnreadableFiles { get; init; }

    /// <summary>
    /// 🚨 The declared files that ARE nodes but that this host deliberately does not hold: a
    /// package's NodeType definition rows (<c>nodeType: NodeType</c>) on a CLOSED TYPE SET
    /// (<c>Mesh:ClosedTypeSet=true</c>, <c>Doc/Architecture/ClosedTypeSet</c>, #6627). There a row
    /// can never define a type — it could only ever settle at the closed-set refusal and read as
    /// <c>Error</c> in every NodeType sweep — so the installer writes none and removes the ones it
    /// left before.
    ///
    /// <para><b>Why the record carries it.</b> The install-completeness sweep derives what a package
    /// owes the mesh from <see cref="InstalledFiles"/>; without this set every withheld row would be
    /// reported ABSENT and handed to the heal, which would reinstall the package to restore a node
    /// the installer will never write. Recorded by the writer, merged like
    /// <see cref="UnreadableFiles"/> (an incremental update only examined what it fetched), and
    /// excluded from the declared population and from the restore widening.</para>
    ///
    /// <para><c>null</c> on an open mesh and on every record written before this field existed.</para>
    /// </summary>
    public ImmutableSortedSet<string>? WithheldFiles { get; init; }

    /// <summary>
    /// 🚨 The declared files the install SKIPPED because the parser their type needs is not
    /// registered on the host that ran it (a <c>nodeType: Skill</c>/<c>Agent</c> file, whose parser
    /// the AI module contributes, on a host where that module has not landed yet). Unlike
    /// <see cref="UnreadableFiles"/> this is NOT a packaging defect: the very same bytes install
    /// cleanly the moment the parser is registered, so a record carrying any such file is PARTIAL —
    /// the next install pass retries the package in full once the parser is available
    /// (<c>PackageInstaller.OwesParserRetry</c>), and the completeness sweep neither reports these
    /// as absent nor as unreadable but under their own sentence.
    ///
    /// <para>Recorded by the writer, merged like <see cref="UnreadableFiles"/>. <c>null</c> on a
    /// record that never skipped one.</para>
    /// </summary>
    public ImmutableSortedSet<string>? PendingParserFiles { get; init; }

    /// <summary>
    /// 🚨 The node paths the package no longer ships that are STILL in the mesh (MeshWeaver#10356): a
    /// NodeType kept because it still has instances, with its own sources, or a node whose delete
    /// failed. <see cref="InstalledFiles"/> cannot say so: it becomes the new version's list with every
    /// install, so a later comparison no longer sees them as dropped. Every install asks for these again,
    /// and a path leaves the set when its node is gone, is claimed by a user, or ships
    /// again and its type carries no retirement mark any more.
    /// <c>null</c> when nothing is pending. A list, not a set: a set read from JSON compares by culture and
    /// would merge two paths that differ only in how an accent is written (MeshWeaver#10363).
    /// </summary>
    public ImmutableList<string>? PendingRemovals { get; init; }

    /// <summary>
    /// Opt IN to unattended updates for this installed package: when the source repo's CI goes
    /// green and this module's content hash actually moved, install the delta without waiting for
    /// a human to click Update. Unset — the platform default — the record stays on the reminder
    /// path (an "Update available" notification, nothing installed).
    ///
    /// <para><b>Seeded at install time from the deployment's policy</b>
    /// (<see cref="PluginCatalogOptions.AutoUpdateByDefault"/>): a deployment that opts in — ours
    /// do, via the Helm chart — gets every freshly installed package auto-updating with no
    /// per-package step, while the platform default stays explicit-opt-in. Thereafter the record's
    /// own value is the sole runtime authority in BOTH directions: an update re-stamp carries it
    /// forward (see <c>PackageInstaller.SeedAutoUpdate</c> — the re-stamp starts from the
    /// policy-less catalog manifest, so without the carry-forward every update would silently
    /// reset the opt-in), and flipping the deployment default later changes nothing for
    /// already-installed packages.</para>
    ///
    /// <para>Opted-in updates are still fenced three ways: the content-identity gate (an unchanged
    /// module is never touched), the additive install (a node the user ADDED is structurally
    /// invisible to the update), and the per-node
    /// <see cref="MeshWeaver.Mesh.MeshNode.SyncBehavior"/> claim (a node the user MODIFIED and
    /// claimed is skipped by both upsert and prune).</para>
    ///
    /// <para>Default <c>false</c> — the CLR default — so the flag round-trips loss-free under
    /// default-suppressing serialization (a declared-<c>true</c> bool loses its true→false
    /// transition; the trap already diagnosed on this codebase). Only meaningful on an INSTALL
    /// RECORD, and only consulted when the module's <see cref="ModuleVersion"/> has genuinely
    /// moved. See <c>Doc/Architecture/PluginUpdateOnGreenBuild</c>.</para>
    /// </summary>
    public bool AutoUpdate { get; init; }

    /// <summary>
    /// THE per-package update policy — <see cref="PackageUpdatePolicy.Auto"/> /
    /// <see cref="PackageUpdatePolicy.Notify"/> / <see cref="PackageUpdatePolicy.None"/> — the
    /// sole runtime authority for this package's unattended updates, content AND module, and
    /// independent of the platform's own image policy (<c>Admin/UpdatePolicy</c>). Seeded at
    /// install time from the deployment's <see cref="PluginCatalogOptions.DefaultUpdatePolicy"/>
    /// (<c>PackageInstaller.SeedUpdatePolicy</c>), carried forward untouched by every re-stamp,
    /// and editable per package by a global administrator on the catalog card
    /// (<c>PackageInstaller.SetUpdatePolicy</c>).
    ///
    /// <para><c>null</c> is the LEGACY shape — a record written before this field existed — and
    /// reads through <see cref="EffectiveUpdatePolicy"/> as what <see cref="AutoUpdate"/> said:
    /// <c>true</c> → Auto, <c>false</c> → Notify. Nullable on purpose (see the enum's order
    /// contract): an explicit <c>Auto</c>, the zero member, must survive the round trip.</para>
    /// </summary>
    public PackageUpdatePolicy? UpdatePolicy { get; init; }

    /// <summary>
    /// When a global administrator last set <see cref="UpdatePolicy"/> explicitly
    /// (<c>PackageInstaller.SetUpdatePolicy</c>) — null for a policy the installer SEEDED. Policy
    /// <c>packages-auto-update</c> moves every seeded reminder-only record to Auto
    /// (<see cref="PackageAutoUpdateMigration"/>) and keeps a policy an administrator chose; this
    /// stamp is how the two are told apart.
    /// </summary>
    public DateTimeOffset? UpdatePolicySetAt { get; init; }

    /// <summary>
    /// The policy this package actually follows. Every reconciler branches on THIS, never on a
    /// field. Pure.
    ///
    /// <para><see cref="UpdatePolicy"/> when declared, else the legacy <see cref="AutoUpdate"/> flag
    /// read as Auto / Notify — and when BOTH are present and DISAGREE, the flag wins. Every writer
    /// that knows the policy (<c>PackageInstaller.SetUpdatePolicy</c>, the install re-stamp) writes
    /// the two in step, so a disagreement can only come from a writer that knows the flag alone —
    /// an administrator's <c>patch autoUpdate: true</c> over MCP, an older module, a test — AFTER
    /// the stamp, and that later write is the operator's most recent decision. Reading the declared
    /// policy over it re-pinned every such record on its next update (Plugins'
    /// <c>AnOptedInRecordStaysOptedInThroughAnUpdate</c>, red on 3.0.0-ci.8601): install stamps
    /// <c>Notify</c>, the flag is flipped, the re-stamp read Notify and rebuilt the flag as false.</para>
    /// </summary>
    [JsonIgnore]
    public PackageUpdatePolicy EffectiveUpdatePolicy => UpdatePolicy switch
    {
        null => AutoUpdate ? PackageUpdatePolicy.Auto : PackageUpdatePolicy.Notify,
        PackageUpdatePolicy.Auto when !AutoUpdate => PackageUpdatePolicy.Notify,
        PackageUpdatePolicy.Notify or PackageUpdatePolicy.None when AutoUpdate => PackageUpdatePolicy.Auto,
        var declared => declared.Value,
    };

    /// <summary>
    /// The candidate <see cref="ModuleVersion"/> this installation has ALREADY told the user
    /// about — the reminder path's own silence gate, and the second half of
    /// Systemorph/MeshWeaver#3213.
    ///
    /// <para><b>Why <see cref="ModuleVersion"/> alone cannot do this job.</b> The content-identity
    /// gate in <c>PackageUpdateReconciler.Decide</c> asks <em>is the candidate INSTALLED?</em>.
    /// On the <see cref="AutoUpdate"/> path that is self-silencing: the apply advances
    /// <see cref="ModuleVersion"/>, so the next poll compares equal. On the reminder path nothing
    /// is installed — by design, the user has not acted — so the same comparison is
    /// <b>unsatisfiable</b> and evaluated false on every subsequent poll, forever. The notify path
    /// needs the other question, <em>have I already told them about this candidate?</em>, and this
    /// is where its answer lives.</para>
    ///
    /// <para>It is deliberately a fact on the DURABLE record rather than an in-memory de-dup
    /// cache: a cache loses its memory on every pod start and re-notifies, which is the symptom
    /// itself, and process-wide static state is forbidden here anyway.</para>
    ///
    /// <para>Written by the reconciler AFTER the reminder is raised (so a failed write costs a
    /// harmless repeat, which the notification's deterministic identity then absorbs, rather than
    /// a lost reminder). Null on every record that has never been reminded, which is every record
    /// written before this field existed — so the first poll after an upgrade reminds once and
    /// then goes quiet. A record whose <see cref="ModuleVersion"/> catches up (the user clicked
    /// Update) is silenced by the content-identity gate before this one is ever consulted, so a
    /// re-stamp that drops this field cannot resurrect the storm.</para>
    /// </summary>
    public string? NotifiedModuleVersion { get; init; }

    /// <summary>
    /// 🚨 Why the newest version the source serves is NOT installed here — set on the INSTALL
    /// RECORD when that candidate's declared <see cref="MinMeshVersion"/> is above the running
    /// platform (policy <c>package-min-mesh-version</c>, <see cref="PackagePlatformFloorGate"/>):
    /// <c>"held: {candidate} needs platform ≥ X, updates when the platform rolls to it"</c>.
    /// The installed version keeps running. Diagnostic copy for the record page and the log, not a
    /// UI string. Null when nothing is held — every successful install re-stamps the record from the
    /// candidate manifest and clears it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeldUpdate { get; init; }

    /// <summary>
    /// Whether the BLOCKING TICKET for <see cref="HeldUpdate"/> reached the control instance:
    /// <c>"blocking ticket dispatched: …"</c>, or <c>"NOT dispatched: {why}"</c> — no control inbox
    /// configured, the inbox refused it, or no dispatch channel is registered on this host. A hold
    /// nobody is told about is the defect the policy exists to remove, so the absence of a route
    /// is itself stated here. Null when nothing is held.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeldUpdateDispatch { get; init; }

    /// <summary>
    /// When the blocking ticket for the CURRENT <see cref="HeldUpdate"/> was last ACCEPTED by the
    /// control inbox — the de-duplication key: a ticket is sent once per held state
    /// (package, version, floor) and re-sent only when that state changes, after
    /// <see cref="PackagePlatformFloorGate.RedispatchInterval"/>, or when the last attempt was not
    /// accepted (null). Never set by a failed attempt.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? HeldUpdateDispatchedAt { get; init; }

    /// <summary>
    /// When the CURRENT hold began — stamped the first time <see cref="HeldUpdate"/> is set and kept
    /// while it stays set, whatever the sentence says (a newer version can be held in place of the one
    /// before). Cleared with the hold. The fleet version view's
    /// "held since" and the "not in prod for too long" rule read it (maintainer, 2026-10-04: a hold
    /// on the control instance went unseen from 09-18 until a manual refresh on 10-03).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? HeldSince { get; init; }

    /// <summary>
    /// Which update pass stated <see cref="HeldUpdate"/>: the origin of the listing that carried the held
    /// version. Two passes can reconcile one record; the one whose own listing is older leaves the
    /// other's note alone (<see cref="PackageHoldAuthority"/>). Cleared with the hold; null on a hold
    /// stated by a person's Update click or written before this field existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeldFrom { get; init; }

    /// <summary>
    /// The platform floor a process of this instance found MET, as <c>{version} needs platform ≥ {floor}</c>, stated
    /// when that process ended or replaced a floor hold. While the instance rolls, a process on an older platform
    /// reads the same record and must not state the hold again (MeshWeaver#10317,
    /// <see cref="PackagePlatformFloorGate.ShouldDispatch"/>). Cleared by the next install.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FloorMet { get; init; }

    /// <summary>When <see cref="FloorMet"/> was stated.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FloorMetAt { get; init; }

    /// <summary>
    /// Why an unattended update pass left this install alone although the listing it read differs: the listing
    /// is an OLDER version than the installed one (MeshWeaver#10317). Stated once per install and cleared by
    /// the next one; null when no pass has met an older listing since.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OlderListingSkipped { get; init; }

    /// <summary>
    /// The module manifest's per-file hash map as it stands AT THE CATALOG'S REF
    /// (<see cref="ModuleManifest.Files"/>) — the candidate side of the diff, where
    /// <see cref="InstalledFiles"/> is the installed side. Set by the source while listing; never
    /// authored and never written to the install record (the record stores the map it installed, as
    /// <see cref="InstalledFiles"/>).
    ///
    /// <para>Diffing the two yields the actual added/modified/removed file list that a
    /// build-completion subscriber reports, so nothing has to re-fetch the sidecar it already read.
    /// Null when the module ships no <c>manifest.lock</c> — the legacy commit-sha comparison applies
    /// then, and no file-level diff is available.</para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableSortedDictionary<string, string>? ManifestFiles { get; init; }

    /// <summary>
    /// Whether <see cref="ModuleVersion"/> was taken over the very <c>index.json</c> this listing read
    /// <see cref="Requires"/> from. A repository raises a requirement in <c>index.json</c> before its
    /// <c>manifest.lock</c> is settled; until then the listing carries the OLD hash with the NEW
    /// requirements, and the two say nothing about each other. Set by the source while listing, passed on
    /// by the registry, never written to the install record. False when it is not known — a listing from a
    /// registry that does not state it yet included.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HashCoversDeclarations { get; init; }

    /// <summary>
    /// 🚨 Install-record only: the uninstall currently retiring this package — set and cleared ONLY by
    /// the record's own hub (<see cref="InstallRecordGate.Fold"/>), never by a writer. While it is set
    /// the owner refuses every unattended stamp (MeshWeaver.Plugins#5055).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackageRetirement? RetiringBy { get; init; }

    /// <summary>Install-record only: requests that RELEASED their retirement, and when — kept by the
    /// owner for a retention window so a late Begin of the same request never re-grants it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<string, DateTimeOffset>? EndedRetirements { get; init; }

    /// <summary>Install-record only: facts writers stated under their own keys, pending the owner's
    /// fold (<see cref="InstallRecordGate"/>). Consumed by the owner, applied or refused.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<string, PackageRecordFact>? RecordFacts { get; init; }

    /// <summary>Install-record only: the owner's answer to each fact, under the fact's key, for its
    /// writer to read and remove.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<string, PackageRecordFactOutcome>? FactOutcomes { get; init; }

    /// <summary>Install-record only: why the record's own hub gave up on applying the facts stated on it
    /// (<see cref="InstallRecordGate"/>), and when. Written ONLY by that hub; cleared by its next
    /// successful fold.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackageRecordOwnerFault? OwnerFault { get; init; }

    /// <summary>
    /// 🚨 Install-record only: the module operations (landings, the uninstall's removal) the record's
    /// OWN hub executes one at a time, keyed by the fact key their writer stated them under — set and
    /// cleared ONLY by that hub (<see cref="ModuleLandingOwner"/>, MeshWeaver.Plugins#5055).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<string, PackageModuleOperation>? ModuleOperations { get; init; }

    /// <summary>
    /// 🚨 Install-record only: WHICH install this record is — minted once, when the gate CREATES the
    /// record (<see cref="InstallRecordGate.Write"/>), and kept by every stamp. An uninstall removes
    /// the record and a re-install creates a new one with a new value, so a landing planned against
    /// the earlier install is told apart from one planned against this one, although both name the
    /// same path (<see cref="PackageModuleOperation.RecordIncarnation"/>, MeshWeaver#7974 review).
    /// Null on a record created before the value existed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Incarnation { get; init; }

    /// <summary>
    /// Transport-only (never serialised): the <see cref="PackageRecordWriteIntent"/> the lane that
    /// handed this manifest to the install funnel writes its record with — so the funnel's signature
    /// does not change. Null is <see cref="PackageRecordWriteIntent.CreateAllowed"/>.
    /// </summary>
    [JsonIgnore]
    public string? WriteIntent { get; init; }
}

/// <summary>
/// A single file of a package folder read from the source at a git ref. A TEXT file carries its
/// UTF-8 text in <paramref name="Content"/> (and <see cref="Binary"/> is null); a BINARY file — a
/// course video/poster committed under <c>{package}/content/**</c>, a font, any non-UTF-8 blob —
/// carries its raw bytes in <see cref="Binary"/> and leaves <paramref name="Content"/> EMPTY,
/// because round-tripping arbitrary bytes through a UTF-8 string corrupts them. Read
/// <see cref="Bytes"/> for the content regardless of kind.
///
/// <para>This mirrors <see cref="MeshWeaver.GitSync.RepoFile"/> exactly, and that alignment is what
/// makes "merging publishes the package COMPLETELY" true (issue #848). The git transports already
/// classify binaries correctly and put their bytes on <c>RepoFile.Binary</c> — but the package
/// sources DROPPED that field, so every binary reached <c>POST /api/plugins/files</c> as
/// <c>content = ""</c> (the measured "0 chars") and the installer had nothing to write.</para>
///
/// <para><b>Wire form.</b> <c>System.Text.Json</c> encodes a <c>byte[]</c> as base64 in both
/// directions, so the registry payload carries binaries with no custom converter — at ~4/3 the raw
/// size. An OLD registry simply omits the field, leaving <see cref="Binary"/> null, and the consumer
/// then behaves exactly as before: producer and consumer roll independently.</para>
/// </summary>
/// <param name="RelativePath">Repo-relative path, e.g. <c>"data-analyst-agent/DataAnalyst.md"</c>.</param>
/// <param name="Content">The file's UTF-8 text (empty for a binary file — read <see cref="Bytes"/>).</param>
/// <param name="Binary">The file's raw bytes when it is NOT valid UTF-8 text; null for a text file.</param>
public sealed record PackageFile(string RelativePath, string Content, byte[]? Binary = null)
{
    /// <summary>True when this file holds raw (non-text) bytes that must never pass through the text API.</summary>
    /// <remarks>🚨 <see cref="JsonIgnoreAttribute"/> is load-bearing, not tidiness: this record IS the
    /// <c>/api/plugins/files</c> wire shape, and a serialized computed property would ship a SECOND
    /// full base64 copy of every binary (a 9 MB video twice over) in each response.</remarks>
    [JsonIgnore]
    public bool IsBinary => Binary is not null;

    /// <summary>The file's raw bytes: <see cref="Binary"/> for a binary file, else the UTF-8 encoding of <see cref="Content"/>.</summary>
    /// <remarks>See <see cref="IsBinary"/> — <see cref="JsonIgnoreAttribute"/> keeps the payload from
    /// carrying the bytes twice.</remarks>
    [JsonIgnore]
    public byte[] Bytes => Binary ?? System.Text.Encoding.UTF8.GetBytes(Content);
}

/// <summary>
/// A source of installable packages — a git repo at a chosen ref. Lists the packages (folders with
/// a manifest) and fetches a package folder's files, so <see cref="PackageInstaller"/> can import
/// them. The one MVP implementation reads a LOCAL git repo via the <c>git</c> CLI (no NuGet); a
/// GitHub-fetch implementation slots in behind the same interface later.
/// </summary>
public interface IPackageSource
{
    /// <summary>Lists installable packages at <paramref name="gitRef"/> (each top-level folder that
    /// carries a <c>package.json</c>).</summary>
    IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef);

    /// <summary>Fetches every file of <paramref name="package"/>'s folder at <paramref name="gitRef"/>
    /// (the manifest itself is included; the installer skips it).</summary>
    IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef);

    /// <summary>
    /// Fetches only the given <paramref name="paths"/> (repo-relative) of the package — the
    /// incremental-update fast path driven by a <see cref="ModuleManifest"/> diff. Null paths =
    /// everything. The default implementation filters the full fetch locally; remote sources
    /// (<see cref="RegistryPackageSource"/>) override it to move the filter to the server so
    /// unchanged files never travel. Paths absent from the package simply don't appear in the
    /// result.
    /// </summary>
    IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(
        PackageManifest package, string gitRef, IReadOnlyCollection<string>? paths) =>
        paths is null
            ? FetchPackageFiles(package, gitRef)
            : FetchPackageFiles(package, gitRef)
                .Select(files =>
                {
                    var wanted = paths as ISet<string> ?? new HashSet<string>(paths, StringComparer.Ordinal);
                    return (IReadOnlyList<PackageFile>)files
                        .Where(f => wanted.Contains(f.RelativePath))
                        .ToList();
                });

    /// <summary>
    /// The same read as
    /// <see cref="FetchPackageFiles(PackageManifest, string, IReadOnlyCollection{string})"/>,
    /// together with the exact commit the files were read at — what an install record stores
    /// (<see cref="PackageManifest.InstalledFromRef"/>) so the combo verifier can fetch the
    /// content the instance installed instead of whatever the source's moving ref says now
    /// (MeshWeaver#3848, decision "Record commit on install").
    ///
    /// <para>The default answers <see cref="PackageFetch.Commit"/> = <c>null</c>: a source that
    /// cannot name a commit says so, and the installer then records the ref it asked for, exactly
    /// as before. Sources that resolve a commit (a git snapshot, a registry that reports the one
    /// it served) override it, and so must every decorator that forwards to one.</para>
    /// </summary>
    /// <param name="package">The package whose folder is read.</param>
    /// <param name="gitRef">The ref to read at.</param>
    /// <param name="paths">Repo-relative paths to restrict to, or <c>null</c> for the whole folder.</param>
    /// <returns>The files and, when the source knows it, the commit they were read at.</returns>
    IObservable<PackageFetch> FetchPackage(
        PackageManifest package, string gitRef, IReadOnlyCollection<string>? paths) =>
        FetchPackageFiles(package, gitRef, paths).Select(files => new PackageFetch([.. files], null));

    /// <summary>
    /// Whether <paramref name="commit"/> was PUBLISHED on <paramref name="gitRef"/> — the ref
    /// itself or one of its ancestors — so a registry may serve a package's files at it.
    ///
    /// <para>A registry serves its own configured ref, never a ref a consumer names, with ONE
    /// exception: a snapshot token (MeshWeaver#6718). An incremental install reads the manifest,
    /// then the delta; the manifest read names the commit it was served at, and the delta asks for
    /// exactly that commit, so the two reads cannot straddle a ref that moved in between. The
    /// registry honours the token only when this answers <c>true</c>, so it can never become a way
    /// to read a package at a commit that exists only on an unmerged branch.</para>
    ///
    /// <para>The default answers <c>false</c> — ancestry not established, the token is not
    /// honoured, the registry serves its configured ref, and the consumer refuses the mismatched
    /// snapshot and installs in full. Sources backed by a git transport override it, and so must
    /// every decorator that forwards to one.</para>
    /// </summary>
    /// <param name="commit">The full commit sha the consumer asks for.</param>
    /// <param name="gitRef">The ref this source publishes (the registry's configured ref).</param>
    /// <returns>One value: whether the commit is reachable from the ref.</returns>
    IObservable<bool> PublishesCommit(string commit, string gitRef) => Observable.Return(false);

    /// <summary>
    /// The packages this source DECLARES retired at <paramref name="gitRef"/> (MeshWeaver#8619,
    /// <c>Doc/Architecture/RetiredPackageConvergence</c>) — an explicit declaration committed beside
    /// the packages (<c>retired-packages.json</c> at the repository root), never inferred from a
    /// package being absent from <see cref="ListPackages"/>.
    ///
    /// <para>The default answers none: a source that declares nothing retires nothing, which is the
    /// safe direction (an absent declaration is never a removal). A decorator that forwards to a
    /// source with a declaration must forward this too.</para>
    /// </summary>
    /// <param name="gitRef">The ref to read at.</param>
    /// <returns>The declared retirements; empty when none.</returns>
    IObservable<IReadOnlyList<RetiredPackage>> ListRetired(string gitRef) =>
        Observable.Return<IReadOnlyList<RetiredPackage>>([]);
}

/// <summary>
/// One package read: its files and the exact commit the source served them at, when the source
/// can name it (<see cref="IPackageSource.FetchPackage"/>).
/// </summary>
/// <param name="Files">The package's files. Held as an immutable snapshot (copied unless it
/// already is one), so the files a commit is stated for cannot change after the read; the
/// parameter keeps its <see cref="IReadOnlyList{T}"/> type because modules bind this record's
/// constructor exactly (the record-signature gate).</param>
/// <param name="Commit">The full commit sha the files were read at; <c>null</c> when the source
/// does not know it (an old registry, a source with no git snapshot behind it).</param>
public sealed record PackageFetch(IReadOnlyList<PackageFile> Files, string? Commit)
{
    /// <summary>The package's files, as an immutable snapshot taken when the read was recorded.</summary>
    public IReadOnlyList<PackageFile> Files { get; init => field = value.ToImmutableList(); } = Files.ToImmutableList();

    /// <summary>
    /// The ref an install record states for this read: the served <see cref="Commit"/> when it is
    /// a full commit sha, else <paramref name="requestedRef"/> — the pre-decision behaviour, which
    /// an existing install keeps until its next update restamps it. Pure.
    /// </summary>
    /// <param name="requestedRef">The ref the install asked the source for (a branch, <c>HEAD</c>).</param>
    /// <returns>What <see cref="PackageManifest.InstalledFromRef"/> records.</returns>
    public string InstalledFromRef(string requestedRef) =>
        IsCommitSha(Commit) ? Commit! : requestedRef;

    /// <summary>A 40- or 64-character hex string — a full git commit sha. Pure.</summary>
    /// <param name="value">The candidate.</param>
    /// <returns>Whether <paramref name="value"/> names one commit.</returns>
    public static bool IsCommitSha(string? value) =>
        value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);
}

/// <summary>
/// One configuration value a package needs — the registry-side twin of the plugin's own
/// <c>PluginConfigDeclaration</c>, so the wizard reads one shape whatever source served the catalog.
/// </summary>
/// <param name="Key">The configuration key in double-underscore form, e.g. <c>Reinsurance__ApiKey</c>.</param>
/// <param name="Secret">
/// Whether the value is a secret. A secret goes to the vault the instance's record names, never to a
/// node, a log line or a URL, and reaches the vault through the control instance — the portal
/// identity holds only read there.
/// </param>
/// <param name="Kind">
/// What it is about, which decides who answers it: <c>database</c>, <c>storage</c>, <c>registry</c>,
/// <c>observability</c> and <c>certificate</c> are platform-provided on an SME-tier instance;
/// <c>signIn</c>, <c>modelKey</c> and <c>mail</c> are the client's at either tier.
/// </param>
/// <param name="Purpose">What stops working without it.</param>
/// <param name="Validation">A regular expression the answer must match, or null for any non-empty value.</param>
/// <param name="ResourceHelp">How to obtain the RESOURCE this names, kept beside the field it fills.</param>
public sealed record PackageConfigRequirement(
    string Key,
    bool Secret = false,
    string? Kind = null,
    string? Purpose = null,
    string? Validation = null,
    string? ResourceHelp = null);
