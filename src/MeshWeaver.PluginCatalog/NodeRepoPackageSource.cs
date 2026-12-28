using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.GitSync;
using MeshWeaver.Mesh.Security;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// An <see cref="IPackageSource"/> for NODE-NATIVE plugin repos — the shape the
/// <c>MeshWeaver.Plugins</c> repo ships (node-per-file, "the node is the manifest"). Each
/// <c>&lt;Plugin&gt;/</c> folder is one plugin — a mesh partition: <c>&lt;Plugin&gt;/index.json</c>
/// is its root (a <c>Space</c> or a <c>Store/Plugin</c>) (the partition root lives INSIDE the folder,
/// the same <c>NodeFileMapper</c> mapping GitSync uses), and the rest of the folder holds the
/// <c>NodeType</c> nodes, their <c>Source/*.cs</c> and docs — every file already a MeshNode at its
/// CANONICAL path (no per-partition rebase). Reuses GitSync's fetch so a deployed portal reads the
/// repo over HTTP.
///
/// <para>A plugin's <see cref="PackageManifest.Version"/> is the repo commit sha, so a new commit
/// surfaces as an available update; the installer then writes only the nodes that actually changed.</para>
/// </summary>
public sealed class NodeRepoPackageSource : IPackageSource
{
    /// <summary>
    /// The root node types that make a top-level folder an installable package: the classic
    /// <c>Space</c> root, the Store's <c>Store/Plugin</c> root (plugins + courses retyped for the
    /// storefront), and the Store package's own <c>Store/Catalog</c> root. All accepted during the
    /// transition — a repo may carry a mix.
    /// </summary>
    private static readonly ImmutableHashSet<string> RootNodeTypes =
        ImmutableHashSet.Create(StringComparer.Ordinal, "Space", "Store/Plugin", "Store/Catalog");

    private readonly Func<string, string, string?, string, IObservable<RepoSnapshot>> fetch;
    private readonly string repoUrl;
    private readonly Func<IObservable<string>> tokenProvider;
    private readonly ILogger? logger;

    /// <summary>
    /// Creates a node-repo source that resolves its access token FRESH before each fetch via
    /// <paramref name="tokenProvider"/> — so the registry hands in
    /// <see cref="GitHubAppTokenService.GetInstallationToken()"/>, whose short-lived (1h) installation
    /// token is re-minted transparently and never captured stale. The provider may emit an empty
    /// string for anonymous (public-repo) access.
    /// </summary>
    public NodeRepoPackageSource(
        Func<string, string, string?, string, IObservable<RepoSnapshot>> fetch,
        string repoUrl,
        Func<IObservable<string>> tokenProvider,
        ILogger? logger = null,
        string? defaultLicense = null)
    {
        this.fetch = fetch;
        this.repoUrl = repoUrl;
        this.tokenProvider = tokenProvider;
        this.logger = logger;
        // The licence this SOURCE's repo is published under, from its own LICENSE file. Applied
        // only where a package declares none — it records an existing grant, never invents one.
        this.defaultLicense = defaultLicense;
    }

    private readonly string? defaultLicense;

    /// <summary>
    /// The FILTERED fetch, when the caller has one — used by <see cref="ListPackages"/> so the
    /// listing transfers only the files it parses instead of the whole repository (#4222).
    ///
    /// <para>🚨 It is deliberately separate from the plain <c>fetch</c> this type also holds. The
    /// LISTING narrows to the manifests it parses; the INSTALL read narrows to the package's whole
    /// folder (MeshWeaver#5826) — never to the listing's predicate, which would install an empty
    /// package. Absent (a test stub, a local
    /// directory source) ⇒ the plain fetch, i.e. exactly the behaviour before this existed.</para>
    /// </summary>
    public Func<string, string, string?, string, Func<string, bool>, IObservable<RepoSnapshot>>?
        NarrowFetch { get; init; }

    /// <summary>The repository URL a listed package records (<see cref="PackageManifest.RepositoryUrl"/>):
    /// an http(s) URL with a trailing <c>.git</c> or slash removed; null for anything else (a local
    /// path). Pure.
    /// <para>🚨 Rebuilt from scheme, host, port and path only: a clone URL may carry a credential
    /// (<c>https://user:token@github.com/…</c>) or a query, and this value is PUBLISHED — in every
    /// listed manifest, through the registry, on every consumer's install record and Code page.</para>
    /// </summary>
    internal static string? HostedRepositoryUrl(string? repoUrl)
    {
        if (string.IsNullOrWhiteSpace(repoUrl)
            || !Uri.TryCreate(repoUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];
        var authority = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return path.Length == 0 ? null : authority + path;
    }

    /// <summary>
    /// 🚨 The ONLY files <see cref="ListPackages"/> reads: each plugin folder's
    /// <c>&lt;Plugin&gt;/index.json</c> root and its <c>&lt;Plugin&gt;/manifest.lock</c> sidecar.
    /// This predicate and the two loops below must name the same set — a file the predicate omits
    /// is a package the listing silently loses, so they are written against each other on purpose.
    /// </summary>
    internal static bool IsListingInput(string path)
    {
        var slash = path.IndexOf('/');
        if (slash <= 0 || path.IndexOf('/', slash + 1) >= 0)
            return false;
        var name = path.AsSpan(slash + 1);
        return name.Equals("index.json", StringComparison.OrdinalIgnoreCase)
               || name.Equals(ModuleManifest.FileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The listing's read: narrow when this source was given a filtered fetch, the whole
    /// repository when it was not.</summary>
    private IObservable<RepoSnapshot> ListingFetch(string gitRef, string token)
        => NarrowFetch is { } narrow
            ? narrow(repoUrl, gitRef, null, token, IsListingInput)
            : fetch(repoUrl, gitRef, null, token);

    /// <summary>
    /// Creates a node-repo source with a FIXED token (default empty = anonymous). Convenience for
    /// tests and public repos; the registry uses the token-provider overload so the App installation
    /// token stays fresh.
    /// </summary>
    public NodeRepoPackageSource(
        Func<string, string, string?, string, IObservable<RepoSnapshot>> fetch,
        string repoUrl,
        string token = "",
        ILogger? logger = null,
        string? defaultLicense = null)
        : this(fetch, repoUrl, () => Observable.Return(token), logger, defaultLicense)
    {
    }

    /// <summary>The root-level declaration file a node repository commits to retire packages.</summary>
    public const string RetiredFileName = "retired-packages.json";

    /// <summary>
    /// The packages this repository DECLARES retired (MeshWeaver#8619): the <c>retired</c> entries of
    /// <see cref="RetiredFileName"/> at the repository root. A repository with no such file declares
    /// nothing; a malformed entry (no id) is skipped and a malformed file declares nothing, both
    /// logged — never a guess, because a declaration is what an instance acts on by removing an
    /// install record. A fetch that FAULTS faults here, so a caller never reads "unreadable" as "none
    /// retired and none to keep".
    /// </summary>
    /// <param name="gitRef">The ref to read at.</param>
    public IObservable<IReadOnlyList<RetiredPackage>> ListRetired(string gitRef) =>
        tokenProvider().SelectMany(token => NarrowFetch is { } narrow
                ? narrow(repoUrl, gitRef, null, token, path => string.Equals(path, RetiredFileName, StringComparison.Ordinal))
                : fetch(repoUrl, gitRef, null, token))
            .Select(snapshot => ParseRetired(
                snapshot.Files.FirstOrDefault(f => string.Equals(f.Path, RetiredFileName, StringComparison.Ordinal))?.Content,
                logger));

    /// <summary>Parses a <see cref="RetiredFileName"/> body. Pure; never throws.</summary>
    /// <param name="content">The file body, or null when the repository has none.</param>
    /// <param name="logger">Receives a malformed file or entry.</param>
    internal static IReadOnlyList<RetiredPackage> ParseRetired(string? content, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(content))
            return [];
        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("retired", out var list)
                || list.ValueKind != JsonValueKind.Array)
                return [];
            var result = new List<RetiredPackage>();
            foreach (var entry in list.EnumerateArray())
            {
                string? Text(string name) =>
                    entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : null;
                if (Text("id") is not { Length: > 0 } id || id.Contains('/') || id.Trim() != id)
                {
                    logger?.LogWarning("Plugin source: a {File} entry names no valid package id and is skipped.", RetiredFileName);
                    continue;
                }
                result.Add(new RetiredPackage { Id = id, Reason = Text("reason"), RetiredAt = Text("retiredAt") });
            }
            return result.DistinctBy(r => r.Id, StringComparer.Ordinal).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "Plugin source: {File} is not valid JSON — it declares nothing retired.", RetiredFileName);
            return [];
        }
    }

    /// <inheritdoc />
    public IObservable<IReadOnlyList<PackageManifest>> ListPackages(string gitRef) =>
        tokenProvider().SelectMany(token => ListingFetch(gitRef, token))
            .Select(snapshot =>
            {
                // The CI-maintained manifest sidecar (`<Plugin>/manifest.lock`): its moduleVersion
                // rides on the catalog entry so a consumer can decide "nothing to sync" without
                // fetching a single package file. Tolerant: a missing/broken sidecar just leaves
                // ModuleVersion null (legacy commit-sha comparison applies).
                // Keep the WHOLE parsed manifest, not just its version. ModuleVersion answers
                // "did this module change at all"; the per-file hash map answers "what changed",
                // which is what a subscriber to the repo's BuildCompletion node diffs against the
                // install record's InstalledFiles to report an actual file list. Discarding Files
                // here would force a second fetch of the same sidecar later.
                var moduleManifests = new Dictionary<string, ModuleManifest>(StringComparer.Ordinal);
                foreach (var file in snapshot.Files)
                {
                    var slash = file.Path.IndexOf('/');
                    if (slash <= 0
                        || file.Path.IndexOf('/', slash + 1) >= 0
                        || !file.Path.AsSpan(slash + 1).Equals(ModuleManifest.FileName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var parsed = ModuleManifest.TryParse(file.Content, logger);
                    if (parsed is not null)
                        moduleManifests[file.Path[..slash]] = parsed;
                }

                var manifests = new List<PackageManifest>();
                foreach (var file in snapshot.Files)
                {
                    // A plugin root is `<Plugin>/index.json` — the partition root INSIDE its folder
                    // (the folder is the unit of import; NodeFileMapper maps root ↔ index.json) —
                    // whose node is one of the accepted root types (Space / Store/Plugin). Checked
                    // allocation-free: exactly one '/' and an `index.json` tail; only a match
                    // slices out the id.
                    var slash = file.Path.IndexOf('/');
                    if (slash <= 0
                        || file.Path.IndexOf('/', slash + 1) >= 0
                        || !file.Path.AsSpan(slash + 1).Equals("index.json", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var peeked = Peek(file.Content, file.Path);
                    if (peeked.NodeType is null || !RootNodeTypes.Contains(peeked.NodeType))
                        continue;
                    var id = file.Path[..slash];
                    manifests.Add(new PackageManifest
                    {
                        Id = id,
                        Name = peeked.Name ?? id,
                        Description = peeked.Description,
                        Kind = PackageKind.NodeRepo,
                        TargetPartition = id,
                        SourceFolder = id,
                        // 🚨 The module's OWN released SemVer when it has one, and only then the
                        // whole-repo commit sha. A sha is unorderable and repo-wide: every module in
                        // the repo "changed version" whenever any one of them did, and no dependent
                        // could express a constraint against it. The manifest's version is per module
                        // and ordered, so it is what a pin resolves to; the sha stays as the fallback
                        // for a module whose manifest predates versioning.
                        Version = moduleManifests.TryGetValue(id, out var mm) && mm.Version is { } semver
                            ? semver
                            : snapshot.CommitSha,
                        // The same version, stated as the release it is: the registry's anchor offers only
                        // a package that has one, and an install record without it keeps an old one.
                        ReleasedVersion = mm?.Version,
                        ModuleVersion = mm?.ModuleVersion,
                        // The candidate file set at this ref. Diffed against the install record's
                        // InstalledFiles to produce the added/modified/removed list; null when the
                        // module ships no manifest.lock (legacy commit-sha comparison applies).
                        ManifestFiles = mm?.Files,
                        // The lock is settled after the merge, so it can lag behind this index.json.
                        HashCoversDeclarations = mm is not null && mm.Covers(file),
                        // WHERE the files live — what the NodeType page's Code area reads a file
                        // from, as the viewer. Only a hosted repository: a local checkout's path
                        // names nothing a reader's browser or GitHub credential can reach.
                        RepositoryUrl = HostedRepositoryUrl(repoUrl),
                        Requires = peeked.Requires,
                        License = peeked.License ?? defaultLicense,
                        Category = peeked.Category,
                        Icon = peeked.Icon,
                        Price = peeked.Price,
                        Currency = peeked.Currency,
                        // The plan the package belongs to — what a plan-scoped grant licenses it by.
                        Tier = peeked.Tier,
                        // Contact-sales: commercial without a price (PackageEntitlement.IsCommercial).
                        ContactEmail = peeked.ContactEmail,
                        Poster = peeked.Poster,
                        // The package's own declaration that it belongs to the platform's default
                        // install — read off the ROOT's content, where the plugins repo authors it.
                        PreInstalled = peeked.PreInstalled,
                        // The package is an app EVERY instance carries (the default-apps lane): read
                        // off the same root content, for the same dead-metadata reason.
                        DefaultApp = peeked.DefaultApp,
                        // The declared public surface — what the installer's access step scopes a
                        // free package's public read to.
                        PublicSegments = peeked.PublicSegments,
                        // The declared PROTECTED surface — the segments that stay closed even on an
                        // otherwise public partition. Read here for the same dead-metadata reason as
                        // everything above, and this one had a security consequence: unread, a
                        // pre-installed partition declaring `_Submissions` got the fully-public
                        // policy and core's legacy-gate heal then retired the Store's own denies on
                        // the next boot (MeshWeaver#4716).
                        ProtectedSegments = peeked.ProtectedSegments,
                        // The compiled-module declaration (#1664) — what routes this package
                        // through the module bundle funnel on top of its content install — and
                        // its declared platform floor, the module lane's landing gate.
                        Module = peeked.Module,
                        MinMeshVersion = peeked.MinMeshVersion,
                        MaxMeshVersion = peeked.MaxMeshVersion,
                        CapReason = peeked.CapReason,
                        CapTracking = peeked.CapTracking,
                        // What this package needs its ENVIRONMENT to supply. Read here for the same
                        // dead-metadata reason as everything above: the install funnel's parameter
                        // gate keys on the manifest, so a field the listing drops is a gate that
                        // never fires.
                        Parameters = peeked.Parameters,
                        // The package ids this one REPLACES (a rename or a merge) — the declaration
                        // PackageSupersession retires them by. Same dead-metadata rationale: unread,
                        // a rename's declaration would retire nothing anywhere.
                        Supersedes = peeked.Supersedes ?? [],
                        // The hosts it can run on. Unread, the registry's listing dropped the
                        // declaration and every consumer's host gate let the package through (#9199).
                        Hosts = peeked.Hosts,
                    });
                }
                return (IReadOnlyList<PackageManifest>)manifests
                    .OrderBy(m => m.Id, StringComparer.Ordinal).ToList();
            });

    /// <inheritdoc />
    public IObservable<IReadOnlyList<PackageFile>> FetchPackageFiles(PackageManifest package, string gitRef) =>
        FetchFolder(package, gitRef, null).Select(fetched => fetched.Files);

    /// <inheritdoc />
    /// <remarks>An EXPLICIT implementation, so the class's public surface keeps ONE
    /// <c>FetchPackageFiles</c> and every <c>cref</c> to it — here and in dependent repos — stays
    /// unambiguous (CS0419 under <c>-warnaserror</c>).</remarks>
    IObservable<IReadOnlyList<PackageFile>> IPackageSource.FetchPackageFiles(
        PackageManifest package, string gitRef, IReadOnlyCollection<string>? paths) =>
        FetchFolder(package, gitRef, paths).Select(fetched => fetched.Files);

    /// <inheritdoc />
    /// <remarks>The commit is the snapshot's own — the one the transport resolved
    /// <paramref name="gitRef"/> to — so a registry serving this source can name it in its install
    /// response (MeshWeaver#3848).</remarks>
    IObservable<PackageFetch> IPackageSource.FetchPackage(
        PackageManifest package, string gitRef, IReadOnlyCollection<string>? paths) =>
        FetchFolder(package, gitRef, paths);

    /// <summary>
    /// The ancestry test behind <see cref="IPackageSource.PublishesCommit"/> — the transport's
    /// <see cref="IGitHubRepoClient.IsAncestor"/> (repository url, ancestor sha, descendant ref,
    /// token). Absent (a test stub, a local directory source) ⇒ ancestry is never established and a
    /// registry over this source serves only its configured ref (MeshWeaver#6718).
    /// </summary>
    public Func<string, string, string, string, IObservable<bool>>? IsAncestor { get; init; }

    /// <inheritdoc />
    IObservable<bool> IPackageSource.PublishesCommit(string commit, string gitRef) =>
        !PackageFetch.IsCommitSha(commit) || IsAncestor is not { } isAncestor
            ? Observable.Return(false)
            : tokenProvider().SelectMany(token => isAncestor(repoUrl, commit, gitRef, token));

    /// <summary>
    /// Fetches the package's files — every file of its <c>&lt;Plugin&gt;/</c> folder, or only
    /// <paramref name="paths"/> of it (the manifest-diff fast path) — moving ONLY those blobs.
    ///
    /// <para>🚨 <b>The install read used to move the whole repository for one folder</b>
    /// (MeshWeaver#5826, #2254). It called the plain fetch with no subdirectory and filtered the
    /// snapshot to <c>&lt;Plugin&gt;/</c> afterwards — so every package a booting instance installed
    /// cost the REGISTRY a whole-repository transfer of MeshWeaver.Plugins (measured 47.8 MB / 13 s
    /// on its own, #4222) before the first byte of the <c>/api/plugins/files</c> answer, against the
    /// consumer's 30 s per-attempt budget. On memex.systemorph.com the boot's fetch for
    /// <c>Anthropic</c> (2026-09-27) and <c>AppleIntelligence</c> (2026-09-28) spent all three
    /// attempts waiting for response headers (<c>HttpConnection.InitialFillAsync</c>) and the 90 s
    /// pipeline failed the package. The listing was narrowed by
    /// #4222; the install was left whole on the reasoning that narrowing it "would install an empty
    /// package" — true of the listing's manifest-only predicate, not of a predicate that keeps the
    /// package's whole folder.</para>
    ///
    /// <para>The predicate selects on the path the snapshot carries (repo-relative, no subdirectory),
    /// so the answer is byte-identical to the old post-filter; a client without a narrow
    /// implementation falls back to the interface's fetch-then-filter, which is that old read.</para>
    /// </summary>
    /// <param name="package">The package whose folder is read.</param>
    /// <param name="gitRef">The ref to read at.</param>
    /// <param name="paths">Repo-relative paths to restrict to, or <c>null</c> for the whole folder.</param>
    /// <returns>The package's files, carrying binary blobs as bytes, and the snapshot's commit.</returns>
    private IObservable<PackageFetch> FetchFolder(
        PackageManifest package, string gitRef, IReadOnlyCollection<string>? paths)
    {
        var selects = PackageFileFilter(package, paths);
        return tokenProvider().SelectMany(token => NarrowFetch is { } narrow
                ? narrow(repoUrl, gitRef, null, token, selects)
                : fetch(repoUrl, gitRef, null, token))
            .Select(snapshot => new PackageFetch(
                snapshot.Files
                    // 🚨 Carry `Binary` too. A non-UTF-8 blob (a course video/poster under
                    // `<Plugin>/content/**`) has an EMPTY `Content` by design — RepoFileCodec puts
                    // its bytes on `RepoFile.Binary` so a UTF-8 round-trip cannot corrupt them.
                    // Projecting only `Content` here is what served every binary as `content = ""`
                    // and left merged course videos 404ing until someone uploaded them by hand
                    // (issue #848).
                    // Filtered here as well: the fallback fetch returns the whole repository, and
                    // the answer must not depend on which of the two reads served it.
                    .Where(f => selects(f.Path))
                    .Select(f => new PackageFile(f.Path, f.Content, f.Binary))
                    .ToImmutableList(),
                snapshot.CommitSha));
    }

    /// <summary>
    /// Which repo-relative paths belong to an install read of <paramref name="package"/>: everything
    /// under its <c>&lt;Plugin&gt;/</c> folder (the whole plugin — root included — lives there), and,
    /// when <paramref name="paths"/> is given, only those of it. Pure.
    /// </summary>
    /// <param name="package">The package.</param>
    /// <param name="paths">The subset to keep, or <c>null</c> for the whole folder.</param>
    /// <returns>The path predicate.</returns>
    internal static Func<string, bool> PackageFileFilter(PackageManifest package, IReadOnlyCollection<string>? paths)
    {
        var folderPrefix = package.Id + "/";
        if (paths is null)
            return path => path.StartsWith(folderPrefix, StringComparison.Ordinal);
        var wanted = paths.ToImmutableHashSet(StringComparer.Ordinal);
        return path => path.StartsWith(folderPrefix, StringComparison.Ordinal) && wanted.Contains(path);
    }

    private readonly record struct PeekedRoot(
        string? NodeType, string? Name, string? Description,
        string? Category, string? Icon, decimal? Price, string? Currency, string? Poster,
        bool PreInstalled, bool DefaultApp, ImmutableList<string> Requires, ImmutableList<string> PublicSegments,
        ImmutableList<string> ProtectedSegments,
        string? License, string? ContactEmail, string? Module, string? MinMeshVersion,
        ImmutableList<PackageParameter> Parameters, string? Tier,
        string? MaxMeshVersion = null, string? CapReason = null, string? CapTracking = null,
        ImmutableList<string>? Supersedes = null, ImmutableList<string>? Hosts = null);

    // Reads the node's type/name/description — plus the storefront card fields (category/icon on
    // the node, price/currency/poster inside the content) — straight from the JSON: no MeshNode
    // deserialization, so the source needs no hub serializer options and unregistered content
    // types (PluginManifest / PluginContent) don't matter for listing.
    // A non-blank string member of a root's content, trimmed; null for absent, blank or non-string.
    private static string? NonBlank(JsonElement content, string name) =>
        content.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    private PeekedRoot Peek(string json, string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            decimal? price = null;
            string? currency = null;
            string? poster = null;
            string? contactEmail = null;
            var preInstalled = false;
            var defaultApp = false;
            var requires = ImmutableList<string>.Empty;
            string? license = null;
            var publicSegments = ImmutableList<string>.Empty;
            var protectedSegments = ImmutableList<string>.Empty;
            string? module = null;
            string? minMeshVersion = null;
            string? maxMeshVersion = null, capReason = null, capTracking = null;
            var parameters = ImmutableList<PackageParameter>.Empty;
            var supersedes = ImmutableList<string>.Empty;
            string? tier = null;
            ImmutableList<string>? hosts = null;
            if (r.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object)
            {
                // The package's PLAN ("tier": free / personal / pro / dedicated / enterprise) — what a
                // plan-scoped grant entry licenses it by. Same dead-metadata rationale as every field
                // below: the registry's entitlement decision keys on the manifest, so a tier the
                // listing drops is a plan that licenses nothing.
                if (content.TryGetProperty("tier", out var t) && t.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(t.GetString()))
                    tier = PlanTierRanks.Canonical(t.GetString());
                if (content.TryGetProperty("price", out var p) && p.ValueKind == JsonValueKind.Number
                    && p.TryGetDecimal(out var parsed))
                    price = parsed;
                if (content.TryGetProperty("currency", out var c) && c.ValueKind == JsonValueKind.String)
                    currency = c.GetString();
                if (content.TryGetProperty("poster", out var po) && po.ValueKind == JsonValueKind.String)
                    poster = po.GetString();
                // The sales contact ("contactEmail"). A contact-sales package normally names NO
                // price, so leaving this unread is what made it arrive as free — installable with
                // no admin and published by the access step. See PackageManifest.ContactEmail.
                if (content.TryGetProperty("contactEmail", out var ce) && ce.ValueKind == JsonValueKind.String)
                    contactEmail = ce.GetString();
                // Only a literal `true` opts in — anything else (absent, false, a string) leaves the
                // package out of the default install. A malformed value must never silently install
                // a package on every instance.
                if (content.TryGetProperty("preInstalled", out var pre))
                    preInstalled = pre.ValueKind == JsonValueKind.True;
                // Same literal-true rule for the default-apps lane (see PackageManifest.DefaultApp).
                if (content.TryGetProperty("defaultApp", out var defApp))
                    defaultApp = defApp.ValueKind == JsonValueKind.True;
                // 🚨 The plugin's declared dependencies ("Store@^1.0.0"). Read here because an
                // UNATTENDED install has to order by them: installing a package before the one it
                // depends on fails outright ("NodeType(s) not registered: Training/Tour" — Chess
                // installed before Training on the first live run). A human clicking Install picks
                // the order themselves, which is why this stayed unread for so long.
                // The package's own declared licence (SPDX id or expression). Absent leaves it
                // null — the source's DefaultLicense fills it, never a platform-wide guess.
                if (content.TryGetProperty("license", out var lic) && lic.ValueKind == JsonValueKind.String)
                    license = lic.GetString();
                if (content.TryGetProperty("requires", out var req) && req.ValueKind == JsonValueKind.Array)
                    requires = req.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .ToImmutableList();
                // The plugin's declared public surface ("publicSegments"). Read here because the
                // INSTALLER establishes the declared access at install time — a free package with
                // declared segments gets those public and the rest gated, and leaving the field
                // unread made it dead metadata (the same defect class `preInstalled` was, #920).
                if (content.TryGetProperty("publicSegments", out var pub) && pub.ValueKind == JsonValueKind.Array)
                    publicSegments = pub.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .ToImmutableList();
                // The plugin's declared PROTECTED surface ("protectedSegments") — the inverse
                // declaration: the child segments that must stay closed to Public/Anonymous even on
                // a partition published in full. Unread, the installer could neither pick a shape
                // that honours it nor stop its own legacy-gate heal from retiring the denies the
                // Store's gate writes for it (MeshWeaver#4716).
                if (content.TryGetProperty("protectedSegments", out var prot)
                    && prot.ValueKind == JsonValueKind.Array)
                    protectedSegments = prot.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .ToImmutableList();
                // The package's compiled-module declaration ("module": the entry-assembly name,
                // #1664). Read here because the INSTALL funnel and the registry's bundle index both
                // key on the manifest — leaving it unread would make it dead metadata, the defect
                // class `preInstalled`/`publicSegments`/`contactEmail` each had.
                if (content.TryGetProperty("module", out var mod) && mod.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(mod.GetString()))
                    module = mod.GetString();
                // The declared platform FLOOR ("minMeshVersion" — the field authors already
                // write): the module lane's landing gate. Same dead-metadata rationale as above.
                if (content.TryGetProperty("minMeshVersion", out var floor)
                    && floor.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(floor.GetString()))
                    minMeshVersion = floor.GetString();
                hosts = PackageHosts.Read(content);
                if (hosts is null && content.TryGetProperty("hosts", out var declaredHosts)
                    && declaredHosts is not { ValueKind: JsonValueKind.Null }
                    && !(declaredHosts.ValueKind == JsonValueKind.Array && declaredHosts.GetArrayLength() == 0))
                    logger?.LogWarning(
                        "Node-repo catalog: {Path} declares `hosts` as {Hosts}, which names no platform — "
                        + "the package is offered on every host.", path, declaredHosts.GetRawText());
                // The authored upper platform CAP and its two companions (policy
                // `package-mesh-version-cap`): build-and-test meaning only — the version a capped
                // package's modules build against — read so it is carried, not dropped.
                maxMeshVersion = NonBlank(content, "maxMeshVersion");
                capReason = NonBlank(content, "capReason");
                capTracking = NonBlank(content, "capTracking");
                // What the package needs its ENVIRONMENT to supply ("parameters": [{name, kind,
                // service, description, optional}]). Deserialized with the same web-style options
                // the package.json sources use, so one authored shape reads identically in both
                // repo formats. A malformed entry is dropped rather than taking the whole listing
                // down — but a DROPPED required parameter would silently disarm the install gate,
                // so the drop is logged.
                // The package ids this package REPLACES ("supersedes": ["OldName"]) — a rename or a
                // merge (Doc/Architecture/PackageSupersession). Only non-blank strings; the rest of
                // the id rule is applied where it is acted on (PackageSupersession.Decide).
                if (content.TryGetProperty("supersedes", out var sup) && sup.ValueKind == JsonValueKind.Array)
                    supersedes = [.. sup.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString() ?? "")
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Select(id => id.Trim())
                        .Distinct(StringComparer.Ordinal)];
                if (content.TryGetProperty("parameters", out var pars)
                    && pars.ValueKind == JsonValueKind.Array)
                    parameters = pars.EnumerateArray()
                        .Select(e => Parameter(e, path))
                        .Where(p => p is not null)
                        .Select(p => p!)
                        .ToImmutableList();
            }
            return new PeekedRoot(
                r.TryGetProperty("nodeType", out var nt) ? nt.GetString() : null,
                r.TryGetProperty("name", out var n) ? n.GetString() : null,
                r.TryGetProperty("description", out var d) ? d.GetString() : null,
                r.TryGetProperty("category", out var cat) ? cat.GetString() : null,
                r.TryGetProperty("icon", out var ic) ? ic.GetString() : null,
                price, currency, poster, preInstalled, defaultApp, requires, publicSegments, protectedSegments,
                license, contactEmail, module, minMeshVersion, parameters, tier,
                maxMeshVersion, capReason, capTracking, supersedes, hosts);
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "Node-repo catalog: {Path} is not valid JSON; skipped.", path);
            return default;
        }
    }

    /// <summary>Web-style options, so one authored <c>parameters</c> shape reads identically here and
    /// in the <c>package.json</c> sources (which deserialize the whole manifest with the same).</summary>
    private static readonly JsonSerializerOptions ParameterJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// One entry of the root's <c>parameters</c> array. A malformed entry — or one with no name — is
    /// DROPPED and NAMED: silently dropping a required parameter would disarm the install gate that
    /// exists to refuse a half-configured install, which is worse than the malformed manifest.
    /// </summary>
    private PackageParameter? Parameter(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            logger?.LogWarning(
                "Node-repo catalog: {Path} declares a non-object entry in `parameters`; skipped.", path);
            return null;
        }
        try
        {
            var parameter = element.Deserialize<PackageParameter>(ParameterJson);
            if (parameter is null || string.IsNullOrWhiteSpace(parameter.Name))
            {
                logger?.LogWarning(
                    "Node-repo catalog: {Path} declares a parameter with no name; skipped.", path);
                return null;
            }
            return parameter;
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex,
                "Node-repo catalog: {Path} declares an unreadable parameter; skipped.", path);
            return null;
        }
    }
}
