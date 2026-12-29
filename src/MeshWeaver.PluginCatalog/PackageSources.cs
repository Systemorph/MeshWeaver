using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.GitSync;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// One package source this instance has configured, with the git ref it serves and a display name
/// for logs. Produced by <see cref="PackageSources.FromConfiguration"/> — the single reading of the
/// <c>PluginCatalog:Sources</c> config, shared by the registry endpoints (which SERVE these
/// sources) and by <see cref="InstanceAutoRegistrationService"/> (which INSTALLS the default packages
/// out of them). The registry is authoritative on each source's ref; a consumer's ref is advisory.
/// </summary>
/// <param name="Source">The package source itself.</param>
/// <param name="GitRef">The git ref this source is read at.</param>
/// <param name="Name">Display name (logs, grant matching).</param>
public sealed record ConfiguredPackageSource(IPackageSource Source, string GitRef, string Name)
{
    /// <summary>
    /// The repo URL (or local path) this source was configured with — <c>PluginCatalog:Sources:N:RepoPath</c>.
    /// Empty for a source that did not come from that list (a DI-registered source, a remote registry
    /// read over <c>/api/plugins</c>), which is precisely a source whose modules this instance cannot
    /// wire a <c>_GitSync</c> to.
    /// </summary>
    public string RepoPath { get; init; } = "";

    /// <summary>
    /// The prebuilt-assembly client for this source, when it is a REMOTE REGISTRY that can serve
    /// them. Null for every other source shape — a git/GitHub/node-repo source has source files and
    /// no bake behind it, so there is nothing to adopt and the install compiles as it always has.
    ///
    /// <para>Carried here rather than resolved at the install site because the registry URL and this
    /// installation's instance key are known only where the source is CONSTRUCTED; rediscovering
    /// them later would mean a second copy of that resolution, which is how a consumer ends up
    /// silently fetching from the wrong registry.</para>
    /// </summary>
    public PluginBundleClient? Bundles { get; init; }

    /// <summary>The path prefix inside the repo the modules live under
    /// (<c>PluginCatalog:Sources:N:Subdir</c>); empty = the repository root.</summary>
    public string Subdir { get; init; } = "";

    /// <summary>
    /// Whether this instance ENUMERATES the repo's modules and reports the ones it does not carry
    /// (<c>PluginCatalog:Sources:N:AutoDiscover</c>, default <c>false</c>). Discovery alone writes
    /// nothing into a Space — it makes absence VISIBLE, which is the whole complaint behind #833: a
    /// module with no sync entry is simply not on the mesh and nothing says so.
    /// </summary>
    public bool AutoDiscover { get; init; }

    /// <summary>
    /// Whether a discovered-but-absent module is PROVISIONED without interaction
    /// (<c>PluginCatalog:Sources:N:AutoSync</c>, default <c>false</c>) — Space + declared access +
    /// <c>{Space}/_GitSync</c>, all written as SYSTEM. Ignored unless
    /// <see cref="AutoDiscover"/> is on: there is nothing to sync that was never discovered.
    /// </summary>
    public bool AutoSync { get; init; }

    /// <summary>
    /// Whether <see cref="RepoPath"/> is NOT a URL — a path read off this host's disk (whether it
    /// exists is the fetch's business, reported at listing time), i.e. a MOUNTED WORKING TREE,
    /// which is what a self-registry <c>memex-local</c> serves. Read by the default
    /// install: a package an operator's <c>InstallByDefault</c> pattern selects out of a local
    /// checkout is RECONCILED on every boot, not seeded once, because a mounted tree is standing
    /// operator intent — the portal exists to mirror it — and no other mechanism refreshes it
    /// (<c>PluginUpdateWatcher</c> needs GitHub webhooks a local install never receives,
    /// <c>RegistryUpdateReconciler</c> does nothing without a registry; MeshWeaver#3359).
    /// Cost when nothing changed: none — the install short-circuits on the content hash.
    /// </summary>
    public bool LocalCheckout { get; init; }

    /// <summary>
    /// True for a source the instance's own administrators added on the instance
    /// (<see cref="PackageSources.FromInstance"/>). Such a source selects packages but never carries
    /// the deployment configuration's authority, whatever its name (Doc/Architecture/InstanceRepositoryAccess).
    /// </summary>
    public bool InstanceLocal { get; init; }

    /// <summary>
    /// The ref this source was CONFIGURED with (<c>PluginCatalog:Sources:N:Ref</c>) — the ref served to
    /// a line <see cref="LineRefs"/> does not name. <see cref="GitRef"/> is the ref actually read, which
    /// <see cref="ForLine"/> moves. Empty for a source that did not come from configuration.
    /// </summary>
    public string ConfiguredRef { get; init; } = "";

    /// <summary>
    /// The ref this source is served at per platform line (<c>PluginCatalog:LineRefs:{name}:{major}</c>,
    /// policy <c>major-lines-run-separately</c>). Empty — the default — keeps the single configured ref.
    /// </summary>
    public System.Collections.Immutable.ImmutableSortedDictionary<string, string> LineRefs { get; init; }
        = System.Collections.Immutable.ImmutableSortedDictionary<string, string>.Empty;

    /// <summary>
    /// This source as read for a caller on <paramref name="line"/>: <see cref="GitRef"/> becomes the ref
    /// <see cref="LineRefs"/> declares for that line, else <see cref="ConfiguredRef"/>. A source that
    /// declares no line refs is returned unchanged, whatever the line. Pure.
    /// </summary>
    /// <param name="line">The caller's platform major, or null when unstated.</param>
    /// <returns>The source at the line's ref.</returns>
    public ConfiguredPackageSource ForLine(string? line)
    {
        if (LineRefs.Count == 0)
            return this;
        var target = PlatformLine.Normalize(line) is { } l && LineRefs.TryGetValue(l, out var lineRef)
            ? lineRef
            : string.IsNullOrEmpty(ConfiguredRef) ? GitRef : ConfiguredRef;
        return string.Equals(target, GitRef, StringComparison.Ordinal) ? this : this with { GitRef = target };
    }
}

/// <summary>
/// Builds the git-based <see cref="IPackageSource"/> for a repo path/ref — the ONE place that maps a
/// configured source (a URL → <see cref="GitHubPackageSource"/> via GitSync's client, a local path →
/// <see cref="GitPackageSource"/> via the git CLI) so the <c>PluginCatalog</c> node view and the
/// registry REST endpoints construct sources identically. Git-based end to end, no NuGet.
/// </summary>
public static class PackageSources
{
    /// <summary>
    /// Reads a configured/declared <c>Format</c>. Defaults to the node-native repo format (what
    /// MeshWeaver.Plugins ships); a <c>package.json</c> manifest repo opts in with
    /// <c>package-json</c>.
    ///
    /// <para>This is deliberately the ONE place the default lives. It used to be an inline literal
    /// on the configuration path only, so the two readers of a <c>PluginCatalog</c> node disagreed
    /// about the same repository — see <see cref="PluginCatalogContent.Format"/>.</para>
    /// </summary>
    public static bool IsNodeRepoFormat(string? format) =>
        !string.Equals(format ?? "node-repo", "package-json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The format rule for a SOURCE: a declared <paramref name="format"/> wins, exactly as
    /// <see cref="IsNodeRepoFormat(string?)"/> reads it; an UNDECLARED format on a LOCAL checkout is
    /// detected from the layout on disk; an undeclared format on a URL stays the shipped default
    /// (there is nothing to inspect before the fetch).
    ///
    /// <para>Why detection, not a default: #3384 unified the two readers of a catalog node on the
    /// declared format with the shipped default — and thereby turned every undeclared
    /// <c>package.json</c> catalog into an empty page (the browse view had read package.json before,
    /// so nothing had ever needed declaring). Measured on the Plugins pin move to 3.0.0-ci.7917:
    /// <c>CatalogRenderTest.Catalog_ListsPackagesFromGitSource_AsCards</c> and
    /// <c>RestartRequiredCardTest.ALandedModule_PutsTheRestartNoteOnItsPackageCard</c> rendered the
    /// catalog shell with zero cards over a <c>catalog/&lt;id&gt;/package.json</c> checkout. The layout
    /// says which format a checkout is; only ambiguity falls back to the default.</para>
    /// </summary>
    public static bool IsNodeRepoFormatOrDetected(string? format, string? sourceRepoPath, string? sourceSubdir)
    {
        if (!string.IsNullOrWhiteSpace(format) || string.IsNullOrWhiteSpace(sourceRepoPath) || IsUrl(sourceRepoPath))
            return IsNodeRepoFormat(format);
        return DetectedFormatIsNodeRepo(sourceRepoPath.Trim(), (sourceSubdir ?? "").Trim());
    }

    /// <summary>
    /// The layout rule: a checkout is <c>package.json</c>-format when <c>&lt;subdir&gt;/&lt;id&gt;/package.json</c>
    /// exists and NO <c>&lt;x&gt;/index.json</c> Space root exists at the repo root or under the subdir;
    /// everything else — node-repo roots, both shapes at once, an unreadable or absent directory —
    /// is the shipped node-repo format. Unambiguous evidence for the manifest shape is the only thing
    /// that overrides the default.
    /// </summary>
    internal static bool DetectedFormatIsNodeRepo(string repo, string subdir)
    {
        try
        {
            // A rooted subdir would make Path.Combine DROP the repo and scan outside it; that is not
            // a layout to read, it is an input to refuse — the default, never a scan elsewhere.
            if (Path.IsPathRooted(subdir))
                return true;
            var subdirPath = string.IsNullOrEmpty(subdir) ? repo : Path.Combine(repo, subdir);
            static bool AnyChildHas(string root, string file) =>
                Directory.Exists(root)
                && Directory.EnumerateDirectories(root).Any(d => File.Exists(Path.Combine(d, file)));
            var anyIndex = AnyChildHas(repo, "index.json") || AnyChildHas(subdirPath, "index.json");
            var anyPackage = AnyChildHas(subdirPath, "package.json");
            return anyIndex || !anyPackage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Rendering a catalog page must never throw over a malformed path; the default is the
            // behaviour every reader had before detection existed.
            return true;
        }
    }

    /// <summary>
    /// Builds a package source for <paramref name="sourceRepoPath"/> (a URL or local path), or
    /// <c>null</c> when the path is empty / a URL source has no <see cref="IGitHubRepoClient"/>.
    /// <paramref name="nodeRepo"/> selects the format for BOTH a URL and a local path: <c>true</c>
    /// (what the registry, the catalog node and its watcher all use by default) reads a node-native
    /// repo — <c>&lt;Plugin&gt;/index.json</c> Space roots, node-per-file
    /// (<see cref="NodeRepoPackageSource"/>); <c>false</c> reads a <c>package.json</c>-manifest repo
    /// (<see cref="GitHubPackageSource"/> for a URL, <see cref="GitPackageSource"/> via the git CLI
    /// for a local path).
    ///
    /// <para>Resolve it with <see cref="IsNodeRepoFormat"/> rather than defaulting the
    /// <c>bool</c> — the parameter defaults to <c>false</c>, which is the WRONG default for a
    /// declared source and is exactly how #3384 happened.</para>
    /// </summary>
    public static IPackageSource? FromRepo(
        IMessageHub hub, string? sourceRepoPath, string? sourceSubdir, ILogger? logger = null, bool nodeRepo = false)
    {
        if (sourceRepoPath is not { Length: > 0 } src)
            return null;
        var subdir = sourceSubdir ?? "";
        // 🚨 ONE wrapping site (#4222), and the construction is split out so it stays that way. This
        // factory runs PER REQUEST — PluginRegistryEndpoints.Sources rebuilds every source on every
        // GET /api/plugins — so a cache the source instance owned would be thrown away with it, and
        // the mesh-scoped PackageListingCache is where it has to live. What is cached is the SOURCE
        // snapshot, pre-grant-filter: the per-caller decisions still run on every request, so one
        // instance's catalog can never be served to another (#3768). A new source SHAPE added to
        // Build below is cached by construction rather than by whoever adds it remembering.
        //
        // 🚨 REMOTE sources only, and that is a correctness boundary rather than a tuning choice. The
        // defect is a repository fetched OVER THE NETWORK per request (12-19 s to first byte); a
        // LOCAL directory read is cheap, has no webhook to invalidate it, and its listed version is
        // contractually a function of the files on disk RIGHT NOW — a mounted source must report an
        // edit on the very next listing (LocalSourceContentVersionTest). Caching one would make a
        // local-dev or air-gapped registry report yesterday's content for five minutes.
        var inner = Build(hub, src, subdir, logger, nodeRepo);
        if (inner is null)
            return null;
        // 🚨 The ORIGIN rides on the source built from the configured repository, never on what a
        // listed manifest authors (MeshWeaver#6526): the install funnel stamps it onto the record,
        // and an unattended update is bound to it (InstallOrigin).
        return InstallOrigin.Bind(
            IsUrl(src) ? Cached(hub, inner, src, subdir, nodeRepo) : inner,
            InstallOrigin.ForRepo(src, subdir));
    }

    private static IPackageSource? Build(
        IMessageHub hub, string src, string subdir, ILogger? logger, bool nodeRepo)
    {
        if (IsUrl(src))
        {
            var client = hub.ServiceProvider.GetService<IGitHubRepoClient>();
            if (client is null)
            {
                logger?.LogWarning("Catalog source {Src} is a URL but no IGitHubRepoClient is registered.", src);
                return null;
            }
            // The registry HOLDS the credential: resolve the GitHub App INSTALLATION token FRESH
            // before each fetch — the same machine identity GitSync's ResolveAuth uses (its 1h token
            // is re-minted transparently). Passing token:"" once threw inside the old Octokit-based
            // client (its empty Credentials), so any configured URL source 500'd the /api/plugins
            // endpoint. When the App is unconfigured (or absent) the provider yields an empty token →
            // anonymous access to a public repo (the REST client sends no Authorization header).
            //
            // 🚨 A source that DECLARED its own credential (PluginCatalog:Sources:N:TokenKey — a
            // vault-delivered token — or :InstallationOwner — the App installation on another
            // account) is read with THAT and nothing else: GitSourceCredentials fails closed and by
            // name when the declared credential cannot be produced, so a private repository in a
            // second organisation is never retried with the instance's own installation token nor
            // anonymously. Resolved by repository URL, which is why every caller of this factory —
            // the configured list, a catalog node, the update watcher — gets the same answer.
            var tokenProvider = SourceTokenProvider(hub, src);
            // 🚨 The LISTING gets the client's FILTERED fetch (#4222): it parses each package's
            // manifest and nothing else, and the git client now selects those blobs BEFORE the
            // transfer instead of pulling the repository and discarding 98% of it. Measured
            // against MeshWeaver.Plugins on 2026-09-16: 47.8 MB / 13 s becomes 1.3 MB / 3.3 s.
            // `FetchPackageFiles` deliberately keeps the plain fetch — an install needs the whole
            // package folder.
            return nodeRepo
                ? new NodeRepoPackageSource(client.Fetch, src, tokenProvider, logger)
                {
                    NarrowFetch = client.Fetch,
                    IsAncestor = client.IsAncestor,
                }
                : new GitHubPackageSource(client.Fetch, src, tokenProvider, subdir, logger)
                {
                    NarrowFetch = client.Fetch,
                    IsAncestor = client.IsAncestor,
                };
        }
        // A LOCAL path in node-repo format: read the checkout straight off disk. This is what lets
        // a registry serve plugins with NO GitHub credential at all — the local-dev / air-gapped
        // equivalent of the App identity, and the only way a local stack can serve the node-native
        // repo MeshWeaver.Plugins actually ships (before this, a local path silently fell through
        // to the package.json source below and listed nothing).
        if (nodeRepo)
            return new NodeRepoPackageSource(LocalDirectoryFetch(hub, logger), src, "", logger);

        var git = new GitCli(hub.ServiceProvider.GetRequiredService<IoPoolRegistry>());
        return new GitPackageSource(git, src, subdir, logger);
    }

    /// <summary>
    /// Routes <paramref name="inner"/>'s listing through the mesh's <see cref="PackageListingCache"/>
    /// when one is registered (<c>AddPluginCatalog</c>), so the repository is read once per freshness
    /// window instead of once per request (#4222). A mesh without the catalog registered — a bare
    /// test mesh, a CLI — gets the source unchanged.
    /// </summary>
    private static IPackageSource Cached(
        IMessageHub hub, IPackageSource inner, string repoUrl, string subdir, bool nodeRepo)
        => hub.ServiceProvider.GetService<PackageListingCache>() is { } cache
            ? cache.Wrap(inner, repoUrl, subdir, nodeRepo ? NodeRepoFormat : ManifestRepoFormat)
            : inner;

    /// <summary>Format discriminator for a node-native repo, so two readings of one repository cannot share a cache entry.</summary>
    private const string NodeRepoFormat = "node";

    /// <summary>Format discriminator for a <c>package.json</c>-manifest repo.</summary>
    private const string ManifestRepoFormat = "package.json";

    /// <summary>
    /// The git package sources this instance has configured, in configured order — the ONE reading
    /// of the <c>PluginCatalog:Sources:N:{RepoPath,Subdir,Ref,Format,Name}</c> list (e.g. the
    /// plugins repo AND an education repo). When no <c>Sources</c> list is configured the legacy
    /// single-source keys apply (<c>PluginCatalog:SourceRepoPath/SourceSubdir/SourceRef/SourceFormat</c>).
    /// Empty when nothing is configured.
    ///
    /// <para>Lives here rather than in the registry endpoints because BOTH consumers of the config
    /// must read it identically: the registry serves these sources over <c>/api/plugins</c>, and
    /// <see cref="InstanceAutoRegistrationService"/> installs the default packages out of the very same
    /// list on the registry instance itself (which is not a consumer of its own HTTP surface).</para>
    /// </summary>
    /// <param name="hub">Hub supplying the git client / IO pool the sources are built on.</param>
    /// <param name="config">Configuration carrying the <c>PluginCatalog</c> section.</param>
    /// <param name="logger">Optional logger for unusable source entries.</param>
    public static IReadOnlyList<ConfiguredPackageSource> FromConfiguration(
        IMessageHub hub, IConfiguration config, ILogger? logger = null)
    {
        ConfiguredPackageSource? Build(
            string? repo, string? subdir, string? gitRef, string? format, string? name,
            string? autoDiscover, string? autoSync)
        {
            var source = FromRepo(hub, repo, subdir, logger, IsNodeRepoFormatOrDetected(format, repo, subdir));
            return source is null
                ? null
                : new ConfiguredPackageSource(source, gitRef ?? "HEAD", name ?? repo ?? "")
                {
                    ConfiguredRef = gitRef ?? "HEAD",
                    // Declared per source NAME on the record (PluginRepoMount.LineRefs) and applied
                    // below for THIS instance's own line: every in-process reader — the default
                    // install, discovery, the update watcher — reads the repository at the ref of
                    // the line this instance runs, and the registry endpoints re-target per caller.
                    LineRefs = PlatformLine.RefsFor(config, name ?? repo),
                    RepoPath = repo ?? "",
                    Subdir = subdir ?? "",
                    // The same split FromRepo makes: a URL is fetched, anything else is read off
                    // this host's disk — and is therefore a working tree this portal mirrors.
                    LocalCheckout = IsLocalCheckout(repo),
                    // Both default to FALSE: an instance that configures nothing keeps today's
                    // behaviour exactly (no enumeration, no unattended Space creation). Opting in is
                    // a deliberate deployment decision, made in the same place the source itself is
                    // configured (the Helm values — #829).
                    AutoDiscover = Flag(autoDiscover),
                    AutoSync = Flag(autoSync),
                };
        }

        var ownLine = PlatformLine.Of(config);
        var configured = config.GetSection("PluginCatalog:Sources").GetChildren()
            .Select(s => Build(
                s["RepoPath"], s["Subdir"] ?? "", s["Ref"], s["Format"], s["Name"],
                s["AutoDiscover"], s["AutoSync"]))
            .OfType<ConfiguredPackageSource>()
            .Select(s => s.ForLine(ownLine))
            .ToList();
        if (configured.Count > 0)
            return configured;

        var legacy = Build(
            config["PluginCatalog:SourceRepoPath"],
            config["PluginCatalog:SourceSubdir"] ?? "catalog",
            config["PluginCatalog:SourceRef"],
            config["PluginCatalog:SourceFormat"],
            name: "registry",
            config["PluginCatalog:SourceAutoDiscover"],
            config["PluginCatalog:SourceAutoSync"]);
        return legacy is null ? [] : [legacy.ForLine(ownLine)];
    }

    /// <summary>
    /// The install origins (<see cref="InstallOrigin.ForRepo"/>) of the repositories the configuration
    /// DECLARES as package sources, from the same keys <see cref="FromConfiguration"/> reads. A declared
    /// repository counts even when its source cannot be built here, for example without a git client: the
    /// registry pass leaves its packages alone (MeshWeaver#9447), and an instance that cannot reach its
    /// own mount for a while must not lose those packages to the registry.
    /// </summary>
    /// <param name="config">Configuration (section <c>PluginCatalog</c>).</param>
    /// <returns>The declared origins; empty when none is declared.</returns>
    internal static ImmutableHashSet<string> DeclaredOrigins(IConfiguration config)
    {
        var listed = config.GetSection("PluginCatalog:Sources").GetChildren()
            .Select(s => InstallOrigin.ForRepo(s["RepoPath"], s["Subdir"]))
            .OfType<string>()
            .ToImmutableHashSet(StringComparer.Ordinal);
        return !listed.IsEmpty
            || InstallOrigin.ForRepo(config["PluginCatalog:SourceRepoPath"],
                config["PluginCatalog:SourceSubdir"] ?? "catalog") is not { } legacy
            ? listed
            : [legacy];
    }

    /// <summary>
    /// The package sources this instance's global administrators added ON THE INSTANCE
    /// (<c>Admin/PackageSource-*</c>, <see cref="InstancePackageSourceCatalog"/>) as configured
    /// sources, minus any repository <paramref name="configured"/> already names — the record's
    /// declaration wins (policy <c>declared-not-derived</c>). Each is a node-native repository read
    /// over <see cref="FromRepo"/>, so its token is resolved per repository exactly as a configured
    /// source's is (<see cref="GitSourceCredentials"/>: the instance's own App while it is connected).
    /// Empty on a mesh that keeps no instance sources.
    ///
    /// <para>🚨 Deliberately NOT folded into <see cref="FromConfiguration"/>: that list is also what a
    /// REGISTRY serves over <c>/api/plugins</c>, and an instance-local source is never published to
    /// anybody (Doc/Architecture/InstanceRepositoryAccess). Readers that INSTALL on this instance ask
    /// for both.</para>
    /// </summary>
    /// <param name="hub">Hub supplying the catalog and the git client.</param>
    /// <param name="configured">The configured sources, whose repositories take precedence.</param>
    /// <param name="logger">Optional logger.</param>
    public static IReadOnlyList<ConfiguredPackageSource> FromInstance(
        IMessageHub hub, IReadOnlyList<ConfiguredPackageSource> configured, ILogger? logger = null)
    {
        var catalog = hub.ServiceProvider.GetService<InstancePackageSourceCatalog>();
        if (catalog is null)
            return [];
        var known = configured
            .Select(c => GitSourceCredentials.NormalizeRepository(c.RepoPath))
            .Where(r => r is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. catalog.Sources
            .Where(s => known.Add(GitSourceCredentials.NormalizeRepository(s.Repo) ?? ""))
            .Select(s => FromRepo(hub, s.Repo, "", logger, IsNodeRepoFormat(format: null)) is { } source
                ? new ConfiguredPackageSource(source, InstancePackageSources.RefOf(s), InstancePackageSources.NameOf(s))
                {
                    RepoPath = s.Repo,
                    InstanceLocal = true,
                }
                : null)
            .Where(s => s is not null)
            .Select(s => s!)];
    }

    /// <summary>
    /// A fetch delegate that snapshots a local directory as if it were a repo checkout — the
    /// filesystem counterpart of <c>IGitHubRepoClient.Fetch</c>. Blocking file IO, so it runs on
    /// the FileSystem <see cref="IIoPool"/>: never inline on the caller's (hub) thread.
    ///
    /// <para><c>.git</c> and other dot-directories are skipped — a working checkout carries a large
    /// object store that is not repo CONTENT, and walking it would dwarf the actual files. The
    /// snapshot's "commit sha" is a content hash of the file set, so an unchanged directory yields
    /// a stable ref and the installer's checksum gate correctly reports "nothing to do".</para>
    /// </summary>
    private static Func<string, string, string?, string, IObservable<RepoSnapshot>> LocalDirectoryFetch(
        IMessageHub hub, ILogger? logger)
    {
        var pool = hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.FileSystem)
                   ?? IoPool.Unbounded;
        // The snapshot WALKS the tree (a listing, then one read per file), so the pool's token is
        // checked per listed entry (before the sort drains the listing) and before each read: a drain
        // at teardown stops it at the next file. A cancel faults the leaf; it never yields a
        // partial snapshot.
        return (root, _, _, _) => pool.InvokeBlocking(ct =>
        {
            if (!Directory.Exists(root))
            {
                logger?.LogWarning("Local plugin source '{Root}' does not exist — serving nothing.", root);
                return new RepoSnapshot("local-missing", []);
            }

            var files = new List<RepoFile>();
            var hash = new System.Text.StringBuilder();
            var listed = new List<string>();
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                listed.Add(path);
            }
            foreach (var path in listed.OrderBy(p => p, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                // Skip dot-directories (.git, .github, …) — infrastructure, not repo content.
                if (relative.Split('/').Any(seg => seg.StartsWith('.')))
                    continue;
                var file = IsProbablyText(relative)
                    ? new RepoFile(relative, File.ReadAllText(path))
                    : new RepoFile(relative, "", File.ReadAllBytes(path));
                // Hash the payload we actually return, not its size or timestamp: equal-length
                // edits must move the source version too. Reading once also keeps the fingerprint
                // and the returned snapshot about the same bytes if the checkout changes mid-read.
                var contentHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(file.Bytes));
                hash.Append(relative.Length).Append(':').Append(relative)
                    .Append(':').Append(contentHash).Append(';');
                files.Add(file);
            }

            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(hash.ToString())))[..12].ToLowerInvariant();
            logger?.LogInformation(
                "Local plugin source '{Root}': {Count} file(s), content ref {Sha}", root, files.Count, sha);
            return new RepoSnapshot($"local-{sha}", files);
        });
    }

    // Binary files (icons, images) must travel as bytes; reading them as text corrupts them.
    private static bool IsProbablyText(string relativePath) =>
        Path.GetExtension(relativePath).ToLowerInvariant() is
            ".json" or ".md" or ".cs" or ".csx" or ".txt" or ".yml" or ".yaml" or ".xml"
            or ".js" or ".ts" or ".css" or ".html" or ".svg" or ".sql" or ".py" or ".lock" or "";

    /// <summary>
    /// The token provider for the URL source <paramref name="repositoryUrl"/>: the credential its
    /// configured source declared (<see cref="GitSourceCredentials"/>), else the instance's own
    /// App installation (<see cref="AppInstallationTokenProvider"/>). The declaration is looked up
    /// on EACH call, like the token itself, so it follows the configuration rather than the moment
    /// this source was built. A mesh that registers no <see cref="GitSourceCredentials"/> (a bare
    /// test mesh) reads the declaration straight from its <see cref="IConfiguration"/>.
    /// </summary>
    private static Func<IObservable<string>> SourceTokenProvider(IMessageHub hub, string repositoryUrl)
    {
        var services = hub.ServiceProvider;
        var declared = services.GetService<GitSourceCredentials>()
                       ?? new GitSourceCredentials(
                           services.GetService<IConfiguration>(),
                           services.GetService<GitHubAppTokenService>());
        var fallback = AppInstallationTokenProvider(hub);
        return () => declared.TokenOrDefault(repositoryUrl, fallback);
    }

    /// <summary>
    /// A token provider that yields the GitHub App INSTALLATION token when the App identity is
    /// configured (<c>GitHub:App:ClientId</c> + <c>GitHub:App:PrivateKey</c>), else an empty string
    /// (anonymous access to a public repo). Resolved lazily on each call so a re-minted token is
    /// always current and an unconfigured/absent service degrades gracefully rather than throwing.
    /// </summary>
    private static Func<IObservable<string>> AppInstallationTokenProvider(IMessageHub hub)
    {
        var appTokens = hub.ServiceProvider.GetService<GitHubAppTokenService>();
        // The configured/anonymous choice is made PER CALL, not when the source is built: the
        // instance's own App can be connected (or its secrets finish loading) after a long-lived
        // source was constructed, and a delegate captured as anonymous would read anonymously for
        // the rest of its life (Doc/Architecture/InstanceRepositoryAccess).
        return () => appTokens is null
            ? Observable.Return(string.Empty)
            : appTokens.GetInstallationTokenOrAnonymous();
    }

    /// <summary>
    /// Reads a boolean source flag. Only a value <see cref="bool.TryParse(string, out bool)"/> reads
    /// as <c>true</c> opts in — so <c>true</c>, <c>True</c> and <c>TRUE</c> all enable it (parsing is
    /// case-insensitive and we trim surrounding whitespace), while an ABSENT or NON-BOOLEAN value
    /// (<c>""</c>, <c>yes</c>, <c>1</c>, <c>on</c>) leaves the flag OFF. These flags create Spaces on
    /// their own, so a value that is not a boolean at all must never be read as consent.
    /// </summary>
    private static bool Flag(string? value) =>
        bool.TryParse(value?.Trim(), out var parsed) && parsed;

    /// <summary>
    /// Whether a configured <c>Repo</c> names a LOCAL CHECKOUT (a mounted node-repo path) rather
    /// than something to clone — the same split <see cref="ConfiguredPackageSource.LocalCheckout"/>
    /// is computed from, exposed so consumers do not have to mirror it.
    ///
    /// <para>🚨 It is public because the alternative is a second copy that drifts. MeshWeaver.Plugins
    /// carries its own <c>RegistryPackages.IsMountedPath</c>, written against this private predicate
    /// and therefore against a rule it cannot see change (Plugins#1563). Two definitions of "is this
    /// a path or a URL" is exactly the shape the script centralization (Plugins#1426) has been
    /// removing everywhere else: a mount misread as a URL is polled anonymously and 404s; a URL
    /// misread as a mount is read off a filesystem path that does not exist.</para>
    ///
    /// <para>Null, empty and whitespace answer <see langword="false"/> — an absent repo is not a
    /// local checkout, and reporting one would make an unconfigured source look mounted.</para>
    /// Pure.
    /// </summary>
    public static bool IsLocalCheckout(string? repo) =>
        !string.IsNullOrWhiteSpace(repo) && !IsUrl(repo!.Trim());

    internal static bool IsUrl(string s) =>
        s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("git@", StringComparison.Ordinal);
}
