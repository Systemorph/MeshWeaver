using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MeshWeaver.Data;
using MeshWeaver.Graph;
using MeshWeaver.Hosting;
using MeshWeaver.Hosting.Persistence.Parsers;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.GitSync;

/// <summary>
/// The mesh ↔ GitHub sync engine. EXPORT ("sync back") mirrors a Space's content
/// subtree into a GitHub repo as a single commit; IMPORT creates a new Space (or
/// re-imports an existing one) from a repo at a chosen branch or commit, reusing the
/// documented <see cref="StaticRepoImporter"/> pipeline.
///
/// <para>🚨 Reactive end-to-end (no <c>async</c>/<c>await</c>/<c>Task</c> in any
/// signature). Every blocking/async leaf — GitHub REST calls and the OAuth HTTP — runs
/// inside <see cref="IIoPool"/> per <c>Doc/Architecture/ControlledIoPooling.md</c>.
/// File-format parse/serialize is pure in-memory CPU and runs synchronously (no pool).</para>
/// </summary>
public sealed class GitHubSyncService
{
    /// <summary>The fixed node id of a Space's GitHub-sync config satellite (<c>{space}/_GitSync</c>).</summary>
    public const string ConfigId = AccessAssignmentGuard.SyncConfigId;
    /// <summary>The <see cref="MeshNode.NodeType"/> of the sync config node.</summary>
    public const string ConfigNodeType = "GitHubSyncConfig";
    /// <summary>The <see cref="MeshNode.NodeType"/> identifying a Space (the unit GitHub sync acts on).</summary>
    public const string SpaceNodeType = "Space";

    private readonly IMessageHub hub;
    private readonly IMeshService meshService;
    private readonly IGitHubRepoClient repoClient;
    private readonly GitHubCredentialService credentials;
    private readonly GitHubAppTokenService? appTokens;
    private readonly GitHostingProviders providers;
    private readonly ILogger? logger;
    private readonly JsonSerializerOptions strictImportOptions;
    private readonly LateBoundParserRegistries parserRegistries;
    private readonly GitSyncPolicy policy;

    private sealed class SyncSnapshotParseException(string message, string commitSha)
        : InvalidOperationException(message)
    {
        public string CommitSha { get; } = commitSha;
    }

    /// <summary>Initializes a new instance of the <c>GitHubSyncService</c> class.</summary>
    /// <param name="hub">The message hub used for node create/update and workspace access.</param>
    /// <param name="meshService">Mesh service used for node creation and descendant queries.</param>
    /// <param name="repoClient">The GitHub repo client that performs the actual push/fetch operations.</param>
    /// <param name="credentials">Per-user GitHub credential store providing the OAuth access token.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="appTokens">The GitHub App identity, when configured.</param>
    public GitHubSyncService(
        IMessageHub hub,
        IMeshService meshService,
        IGitHubRepoClient repoClient,
        GitHubCredentialService credentials,
        ILogger<GitHubSyncService>? logger = null,
        GitHubAppTokenService? appTokens = null)
    {
        this.hub = hub;
        this.meshService = meshService;
        this.repoClient = repoClient;
        this.credentials = credentials;
        this.appTokens = appTokens;
        this.logger = logger;
        // The hosting providers (Azure Repos, …) a URL may belong to: registered beside the sync
        // (GitHubSyncConfiguration.AddGitHubSyncServices + AddGitHostingProvider).
        providers = hub.ServiceProvider.GetRequiredService<GitHostingProviders>();
        // The deployment's limits (GitSync:AllowedPartitions, GitSync:Export:Enabled) —
        // Doc/Architecture/SensitiveContentInLogs. Absent keys keep every partition and export open.
        policy = GitSyncPolicy.From(hub.ServiceProvider);
        // A newer authored record must not be materialized by an older image while silently
        // dropping properties it does not know. Keep the normal options for hub traffic and
        // export; only GitSync's repository read is strict. The object converter lets a strict
        // read's JsonException escape, and ParseSnapshot refuses the whole snapshot before any
        // node is written or the commit is acknowledged.
        strictImportOptions = StrictImportOptions(hub.JsonSerializerOptions);
        parserRegistries = new LateBoundParserRegistries(
            () => hub.ServiceProvider.GetServices<IFileFormatParser>().ToArray(),
            hub.JsonSerializerOptions, strictImportOptions);
    }

    // Resolved at USE, not captured at construction — see LateBoundParserRegistries (fb-1fa1722b).
    private FileFormatParserRegistry parsers => parserRegistries.Normal;
    private FileFormatParserRegistry strictImportParsers => parserRegistries.Strict;

    /// <summary>
    /// The rule a repository import reads node files under: the hub's options with unknown members
    /// refused. ONE definition — the import uses it, and a repository that holds node files can run the
    /// same rule over them before a merge instead of restating it (#10197).
    ///
    /// <para>🚨 Whatever is tightened here must still accept everything the export writes;
    /// <c>TheImportAcceptsWhatTheExportWritesTest</c> holds that for every registered content type.</para>
    /// </summary>
    /// <param name="hubOptions">The importing hub's serializer options.</param>
    /// <returns>A new, strict copy of <paramref name="hubOptions"/>.</returns>
    public static JsonSerializerOptions StrictImportOptions(JsonSerializerOptions hubOptions)
    {
        var strictOptions = new JsonSerializerOptions(hubOptions)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        strictOptions.TypeInfoResolver = new StrictImportTypeInfoResolver(
            strictOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver());
        return strictOptions;
    }

    /// <summary>The git hosting providers a repository URL is resolved against.</summary>
    internal GitHostingProviders HostingProviders => providers;

    /// <summary>The sync-config node path for a Space: <c>{spacePath}/_GitSync</c>.</summary>
    /// <param name="spacePath">The Space (partition root) path.</param>
    /// <returns>The config node path.</returns>
    public static string ConfigPath(string spacePath) => $"{spacePath}/{ConfigId}";

    /// <summary>
    /// The sync-config node path for one of a Space's sync sources. The PRIMARY source
    /// (null/empty <paramref name="sourceId"/>) lives at <c>{spacePath}/_GitSync</c>;
    /// every additional source is a child: <c>{spacePath}/_GitSync/{sourceId}</c>. All
    /// sources carry the same <see cref="GitHubSyncConfig"/> content (repo, branch,
    /// <see cref="GitHubSyncConfig.Direction"/>, last-sync state).
    /// </summary>
    /// <param name="spacePath">The Space (partition root) path.</param>
    /// <param name="sourceId">The source id, or null/empty for the primary source.</param>
    /// <returns>The config node path for that source.</returns>
    public static string ConfigPath(string spacePath, string? sourceId) =>
        string.IsNullOrEmpty(sourceId) ? ConfigPath(spacePath) : $"{spacePath}/{ConfigId}/{sourceId}";

    // ══════════════════════════════════════════════════════════════════════════
    //  EXPORT — mesh → GitHub (the "sync back")
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Mirrors the Space subtree into the configured GitHub repo of one sync source as a
    /// single commit, authenticated as <paramref name="userId"/>, and stores the resulting
    /// commit SHA on that source's <see cref="GitHubSyncConfig"/>. Rejected when the
    /// source's <see cref="GitHubSyncConfig.Direction"/> is
    /// <see cref="SyncDirection.ImportOnly"/>. Emits the push result.
    /// <paramref name="progress"/> (when the caller runs as an activity: <c>ctx.Log</c>)
    /// receives per-node problems — e.g. a node skipped from the export — so they land on
    /// the activity log instead of only in the server log.
    /// </summary>
    public IObservable<GitHubPushResult> SyncToGitHub(
        string spacePath, string userId, string? sourceId = null,
        Action<string, LogLevel>? progress = null)
    {
        // The deployment's export limit comes first: on an instance that does not export (or does
        // not sync this partition), nothing is read, resolved or pushed.
        if (policy.ExportRefusal(spacePath) is { } policyRefusal)
            return Observable.Throw<GitHubPushResult>(policyRefusal.ToException());
        return ReadConfig(spacePath, sourceId).Take(1).SelectMany(config =>
        {
            if (config?.RepositoryUrl is not { Length: > 0 } repoUrl)
                return Observable.Throw<GitHubPushResult>(new InvalidOperationException(
                    "No repository URL is set for this Space yet. In the Repository section above, enter a " +
                    "URL like https://github.com/owner/repo (the repo is created automatically if it doesn't " +
                    "exist), then Sync."));

            // The guard (SyncDirectionGuards.ExportGuard): the import-only direction rule, the same
            // for every provider.
            if (SyncDirectionGuards.ExportGuard(config) is { } refusal)
                return Observable.Throw<GitHubPushResult>(refusal.ToException());

            return ResolveAuthFor(repoUrl, userId).SelectMany(auth =>
            {
                var token = auth.Token;
                return SnapshotNodes(spacePath, SyncIgnore.For(config)).SelectMany(nodes =>
                    SerializeAll(nodes, spacePath, progress).SelectMany(files =>
                    {
                        // App-identity exports author as the bot (no personal credential involved).
                        // A hosting provider's push (Azure Repos, …) authors as that provider's
                        // instance identity — a GitHub noreply address means nothing there.
                        var (name, email) = auth.Credential is not null
                            ? AuthorIdentity(auth.Credential)
                            : auth.Provider is { } hosting
                                ? (hosting.CommitAuthorName, hosting.CommitAuthorEmail)
                                : ("meshweaver-app[bot]", "meshweaver-app[bot]@users.noreply.github.com");
                        var request = new GitHubPushRequest
                        {
                            RepositoryUrl = repoUrl,
                            Branch = config.Branch,
                            Subdirectory = config.Subdirectory,
                            Files = files.ToImmutableList(),
                            CommitMessage = $"Sync {spacePath} from MeshWeaver",
                            AuthorName = name,
                            AuthorEmail = email,
                            AccessToken = token,
                            CreatePrivateIfMissing = config.CreateRepoIfMissing,
                            CreateBranchIfMissing = config.CreateBranchIfMissing,
                        };
                        logger?.LogInformation(
                            "Exporting {Count} node(s) of {Space} → {Repo}@{Branch}",
                            files.Count, spacePath, repoUrl, config.Branch);
                        // Record the commit by MERGING only the last-sync fields atop the latest
                        // node content (stream.Update read-modify-write) — never a full-content write,
                        // so a concurrent repo-field edit in the GUI editor is not clobbered.
                        // 🚨 The attempt pair (#3945) is left to its default — i.e. CLEARED. An
                        // export advances the conflict horizon, and the horizon is what decides
                        // which live nodes an import preserves, so any "final at commit X" verdict
                        // an earlier import recorded is stale the moment this lands: the next green
                        // build must attempt again rather than skip on it.
                        return repoClient.Push(request).SelectMany(result =>
                            RecordSyncResult(spacePath, CommittedOutcome, result.CommitSha,
                                    advanceHorizon: true, sourceId)
                                .Select(_ => result));
                    }));
            });
        });
    }

    /// <summary>Root + descendants of the Space, filtered to exportable content nodes.</summary>
    private IObservable<IReadOnlyList<MeshNode>> SnapshotNodes(string spacePath, SyncIgnore ignore)
    {
        var root = hub.GetWorkspace().GetMeshNodeStream(spacePath)
            .Where(n => n is not null).Take(1).Timeout(TimeSpan.FromSeconds(30));
        // Wait for the query's INITIAL snapshot — a bare Take(1) can capture an empty pre-Initial
        // emission, silently exporting the Space as root-only (observed on a live instance: a
        // commit that wrote just index.json + README.md for a Space with ~50 descendants). Same
        // pattern as PartitionSyncAdminLayoutArea.DiscoverPartitions.
        var descendants = meshService
            .Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{spacePath} scope:descendants"))
            .Where(c => c.ChangeType == QueryChangeType.Initial)
            .Take(1).Timeout(TimeSpan.FromSeconds(30))
            .Select(c => (IEnumerable<MeshNode>)c.Items);
        return root.CombineLatest(descendants, (r, desc) =>
        {
            var all = new List<MeshNode>();
            if (r is not null) all.Add(r);
            all.AddRange(desc);
            return Filter(all, spacePath, ignore);
        });
    }

    /// <summary>
    /// Keeps content nodes only: drops satellite/governance subtrees (a <c>_</c>-prefixed
    /// segment after the partition root — <c>_GitSync</c>, <c>_Access</c>, <c>_Activity</c>,
    /// threads, notifications, …), honours <see cref="SyncBehavior"/>, and applies the Space's
    /// gitignore-style <paramref name="ignore"/> rules (<see cref="GitHubSyncConfig.Ignore"/> /
    /// <see cref="SyncIgnore.Default"/>) to the path relative to the partition root. Public because the
    /// NodeType Code page names a file the way the exporter writes it, which depends on which nodes it
    /// exports.
    /// </summary>
    public static IReadOnlyList<MeshNode> Filter(List<MeshNode> all, string partition, SyncIgnore ignore)
    {
        var excludedRoots = all
            .Where(n => n.SyncBehavior == SyncBehavior.ExcludeThisAndChildren)
            .Select(n => n.Path)
            .ToArray();
        bool underExcluded(string p) =>
            excludedRoots.Any(r => p.StartsWith(r + "/", StringComparison.Ordinal));
        string relative(string p) =>
            p.StartsWith(partition + "/", StringComparison.Ordinal) ? p[(partition.Length + 1)..] : "";

        return all
            .Where(n => !string.IsNullOrEmpty(n.Path)
                        && !n.Segments.Skip(1).Any(s => s.StartsWith('_'))
                        && n.SyncBehavior == SyncBehavior.Include
                        && !underExcluded(n.Path)
                        && !ignore.IsIgnored(relative(n.Path)))
            .GroupBy(n => n.Path, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
    }

    private IObservable<IReadOnlyList<RepoFile>> SerializeAll(
        IReadOnlyList<MeshNode> nodes, string partition, Action<string, LogLevel>? progress = null)
    {
        if (nodes.Count == 0)
            return Observable.Return((IReadOnlyList<RepoFile>)Array.Empty<RepoFile>());
        var allPaths = nodes.Select(n => n.Path).ToArray();
        return nodes
            .Select(n => SerializeOne(n, partition, allPaths, progress))
            .MergeBounded(8)
            .Where(f => f is not null).Select(f => f!)
            .ToList()
            .Select(list => AppendReadme(list, nodes, partition));
    }

    /// <summary>
    /// Adds a top-level <c>README.md</c> rendered from the Space root's body so the GitHub
    /// repo page shows a landing page. The authoritative root remains <c>index.json</c>;
    /// import skips an undeclared display <c>README.md</c> so it never becomes a stray node.
    /// An authored README already exported as a node takes precedence over generated text.
    /// </summary>
    private IReadOnlyList<RepoFile> AppendReadme(IList<RepoFile> files, IReadOnlyList<MeshNode> nodes, string partition)
    {
        var list = files.ToList();
        if (list.Any(f => string.Equals(f.Path, "README.md", StringComparison.OrdinalIgnoreCase)))
            return list;
        var root = nodes.FirstOrDefault(n => string.Equals(n.Path, partition, StringComparison.Ordinal));
        var readme = root is null ? null : BuildReadme(root);
        if (!string.IsNullOrEmpty(readme))
            list.Add(new RepoFile("README.md", readme));
        return list;
    }

    private static string? BuildReadme(MeshNode root)
    {
        var body = root.Content switch
        {
            Space s => string.IsNullOrWhiteSpace(s.Body) ? null : s.Body,
            MarkdownContent mc => mc.Content,
            string str => str,
            System.Text.Json.JsonElement je => JsonString(je, "body") ?? JsonString(je, "content"),
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(body)) return body;
        var name = root.Name ?? root.Id;
        return $"# {name}\n";
    }

    private static string? JsonString(System.Text.Json.JsonElement e, string name) =>
        e.ValueKind == System.Text.Json.JsonValueKind.Object
        && e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
            ? v.GetString() : null;

    internal IObservable<RepoFile?> SerializeOne(
        MeshNode node, string partition, string[] allPaths, Action<string, LogLevel>? progress = null)
    {
        // A repo file must not carry a compile verdict: the operational members on a NodeType node
        // (status, assembly pointers, source-version maps) are MESH-owned bookkeeping that would
        // otherwise ride into git and — being stale the moment the next compile runs — stamp a
        // stale green back onto any mesh that later imports the file. Export the authored
        // definition only. (Export-only seam on purpose: the file parsers are shared with the
        // filesystem persistence backend, which must keep round-tripping the full node.)
        node = NodeTypeOperationalContent.StripOperational(node, hub.JsonSerializerOptions);
        var serializer = parsers.GetSerializerFor(node);
        if (serializer is null)
        {
            // Every node MUST round-trip to the mirror. The registry always includes the universal
            // JSON serializer (JsonFileParser.CanSerialize => true — any content type, the exact
            // inverse of the JSON import), so this is unreachable in practice. If a future change
            // ever left the registry without that fallback, FAIL LOUD rather than silently dropping
            // the node: a dropped node is pruned by the next import — silent data loss, the very
            // failure mode this guard exists to make impossible.
            var message =
                $"No serializer for node '{node.Path}' (type {node.NodeType}). Export must serialize " +
                "every node; the universal JSON fallback is missing from the parser registry.";
            logger?.LogError(message);
            progress?.Invoke(message, LogLevel.Error);
            throw new InvalidOperationException(message);
        }
        var ext = serializer.SupportedExtensions.FirstOrDefault() ?? ".json";
        // An AUTHORED file format (.md, .cs) reaches the mirror without the mesh's authorship stamps.
        // The Markdown parser round-trips CreatedBy/CreatedDate for the file-system store (#7352),
        // but a mirror of hand-edited pages is not where they belong: every page created or imported
        // in the mesh would gain a creator id and an instant on its next export, and two meshes
        // exporting the same content would disagree byte-for-byte. The mirror's .md bytes are
        // therefore exactly what they were before #7352. JSON files are the full node and keep them,
        // as they always have.
        if (!string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
            node = node with { CreatedBy = null, CreatedDate = default };
        var repoPath = NodeFileMapper.ToRepoPath(node.Path, partition, ext, NodeFileMapper.HasChildren(node.Path, allPaths));
        // Serialize is pure in-memory work — no pool, just project the value into the chain.
        return Observable.Return<RepoFile?>(new RepoFile(repoPath, serializer.Serialize(node)));
    }

    private (string Name, string Email) AuthorIdentity(GitHubCredential cred)
    {
        var ctx = hub.ServiceProvider.GetService<AccessService>()?.Context;
        var login = cred.GitHubLogin;
        var name = !string.IsNullOrEmpty(ctx?.Name) ? ctx!.Name : (login ?? "MeshWeaver");
        var email = !string.IsNullOrEmpty(ctx?.Email) ? ctx!.Email!
            : !string.IsNullOrEmpty(login) ? $"{login}@users.noreply.github.com"
            : "noreply@meshweaver.cloud";
        return (name, email);
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  IMPORT — GitHub → new Space, and re-import an existing Space at any commit
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Creates a new Space (provisioning its partition + granting the user admin) and
    /// imports all nodes from the repo at <paramref name="commitish"/> (branch or SHA).
    /// <paramref name="progress"/> receives per-file problems (a repo file that failed to
    /// parse and was therefore dropped) so an owning activity can surface them.
    /// </summary>
    public IObservable<StaticRepoImportResult> ImportFromGitHub(
        string repositoryUrl, string commitish, string newSpaceId, string newSpaceName,
        string? subdirectory, string userId,
        Action<string, LogLevel>? progress = null)
    {
        // Capture identity synchronously BEFORE the async credentials.Get hop — the SelectMany
        // continuation runs without the AsyncLocal AccessContext, and the Space create below must run
        // as the USER (so they become its admin). Re-assert it on the create's subscribe so
        // meshService.CreateNode's own at-call capture picks it up. (Same async-boundary fix as
        // UpdateConfig / EnsureConfigNode — the GitSync CI access-context flake.)
        if (policy.PartitionRefusal(newSpaceId) is { } policyRefusal)
            return Observable.Throw<StaticRepoImportResult>(policyRefusal.ToException());
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var ctx = accessService?.Context ?? accessService?.CircuitContext;
        return ResolveReadAuth(userId, repositoryUrl).SelectMany(auth =>
        {
            var token = auth.Token;
            // Pre-create the Space under the USER so they become its admin and the
            // partition is provisioned, THEN import the content (under System, per-write).
            var spaceNode = new MeshNode(newSpaceId)
            {
                NodeType = SpaceNodeType,
                Name = newSpaceName,
                State = MeshNodeState.Active,
                Content = new Space(),
            };
            logger?.LogInformation("Importing {Repo}@{Ref} into new Space {Space}", repositoryUrl, commitish, newSpaceId);
            var createSpace = accessService is null || ctx is null
                ? meshService.CreateNode(spaceNode)
                : Observable.Using(() => accessService.SwitchAccessContext(ctx), _ => meshService.CreateNode(spaceNode));
            return createSpace
                .SelectMany(_ => FetchAndImport(repositoryUrl, commitish, subdirectory, token, newSpaceId,
                    SyncIgnore.For(null), progress))
                .Select(x => x.Result);
        });
    }

    /// <summary>
    /// Re-imports an existing Space to the state of <paramref name="commitish"/> (a
    /// branch or commit SHA) from one sync source, mirroring the repo into the partition
    /// (add/update/prune), and records the resolved commit SHA on that source's config.
    /// Rejected when the source's <see cref="GitHubSyncConfig.Direction"/> is
    /// <see cref="SyncDirection.ExportOnly"/>. This is the "change the commit and
    /// re-import to that state" operation.
    /// <paramref name="progress"/> (when the caller runs as an activity: <c>ctx.Log</c>)
    /// receives per-file problems — a repo file that failed to parse and was therefore
    /// dropped from the import — so they land on the activity log, not only in Loki.
    /// <paramref name="force"/> ignores the source's two-way setting and overwrites/prunes
    /// from the repo regardless (the deliberate-discard escape hatch).
    /// </summary>
    public IObservable<StaticRepoImportResult> ReimportAtCommit(
        string spacePath, string commitish, string userId, string? sourceId = null,
        Action<string, LogLevel>? progress = null, bool force = false)
        => ReimportAtCommitCore(spacePath, commitish, userId, sourceId, progress, force, reconcile: false,
            mayLandAnOlderCommit: true);

    /// <summary>
    /// <see cref="ReimportAtCommit"/> with the RECONCILE switch
    /// (<see cref="ImportConflictPolicy.Reconcile"/>): the import re-evaluates the partition even
    /// when its content fingerprint matches a prior import, while every conflict protection stays
    /// armed. For the sealed-publication reconciler, which has measured that the live sources
    /// disagree with the bytes baked from this very commit. A DISTINCT name, not an overload: an
    /// added overload makes every dependent's <c>cref</c> to the original ambiguous (CS0419 under
    /// warnings-as-errors — the shape that bit MeshWeaver.SocialMedia on 2026-09-04).
    /// </summary>
    public IObservable<StaticRepoImportResult> ReconcileAtCommit(
        string spacePath, string commitish, string userId, string? sourceId = null,
        Action<string, LogLevel>? progress = null)
        => ReimportAtCommitCore(spacePath, commitish, userId, sourceId, progress, force: false, reconcile: true,
            mayLandAnOlderCommit: false);

    private IObservable<StaticRepoImportResult> ReimportAtCommitCore(
        string spacePath, string commitish, string userId, string? sourceId,
        Action<string, LogLevel>? progress, bool force, bool reconcile, bool mayLandAnOlderCommit)
    {
        if (policy.PartitionRefusal(spacePath) is { } policyRefusal)
            return Observable.Throw<StaticRepoImportResult>(policyRefusal.ToException());
        return ReadConfig(spacePath, sourceId).Take(1).SelectMany(config =>
        {
            if (config?.RepositoryUrl is not { Length: > 0 } repoUrl)
                return Observable.Throw<StaticRepoImportResult>(new InvalidOperationException(
                    "No GitHub repository configured for this Space."));
            // The guard (SyncDirectionGuards.ReimportGuard): the export-only direction rule, the
            // same for every provider.
            if (SyncDirectionGuards.ReimportGuard(config) is { } refusal)
                return Observable.Throw<StaticRepoImportResult>(refusal.ToException());
            // Two-way (config.TwoWay): don't overwrite/prune nodes changed on the server since the last
            // recorded sync (config.LastSyncedAt) — they are carried back on the next commit. `force`
            // overrides. Overwrites stay git-first when TwoWay is off (unchanged legacy behavior) —
            // but a BIDIRECTIONAL source additionally protects server-side ADDITIONS from the prune
            // (issue #604): the mesh is an editing surface too, so a node created/changed on the
            // server since the last sync and not yet committed to the branch is NOT a stale extra to
            // mirror away. One-directional import (repo → mesh mirror) keeps FullReplace semantics.
            // 🚨 An Ignore set that changed since the last LANDED import reconciles (#8953): with a
            // manifest.lock every module hash is unchanged by an Ignore-only edit, so a hash-judged
            // import writes nothing, holds every module root, and never retires what the new
            // pattern excludes (#7611). Reconciling re-evaluates the modules once; the landed import
            // then records the set, and later pushes are judged by module hash again.
            var ignoreChanged = IgnoreChangedSinceLastImport(config);
            if (ignoreChanged)
                logger?.LogInformation(
                    "[GitSync] {Space}: the Ignore set changed since the last landed import — reconciling, "
                    + "so what it now excludes is evaluated for retirement (#8953).", spacePath);
            var policy = new ImportConflictPolicy(config.TwoWay, config.LastSyncedAt, force,
                PreserveServerAdditions: config.Direction == SyncDirection.Bidirectional)
            {
                Reconcile = reconcile || ignoreChanged,
            };
            return ResolveReadAuth(userId, repoUrl).SelectMany(auth =>
            {
                var token = auth.Token;
                logger?.LogInformation("Re-importing {Space} at {Ref} (twoWay={TwoWay}, force={Force})",
                    spacePath, commitish, config.TwoWay, force);
                // Baseline for the git-diff scope: the last SUCCESSFULLY-synced commit. `force` ignores
                // it (deliberate full overwrite/prune). Because RecordSyncResult only advances the baseline on a clean
                // success (below), this base always names a commit the mesh REALLY reached — so the diff
                // is cumulative and self-heals a previously-failed push (its files are still in the diff
                // until an import actually lands them).
                return FetchAndImport(repoUrl, commitish, config.Subdirectory, token, spacePath,
                        SyncIgnore.For(config), progress, policy,
                        baseSha: force ? null : config.LastSyncCommitSha,
                        heldModuleVersions: config.ModuleVersions,
                        // A source that already retired its deleted folder under THIS configuration
                        // stays retired on later commits, whose diff from the retirement commit is
                        // empty — the one fact the git proof cannot re-derive (SourceRetirement).
                        previouslyRetired: IsRetiredUnderCurrentConfig(config),
                        beforeWrite: sha => RecordWriteBegins(spacePath, sourceId, sha))
                    // 🚨 A REFUSAL IS A CONCLUSION, AND EVERY CONCLUSION RECORDS ITSELF (#3581).
                    // The empty-subdirectory refusal below was the one branch that escaped that
                    // rule: it logged, it threw, and it wrote NOTHING to the config node — so from
                    // outside, a source refusing on every single pass is indistinguishable from one
                    // that is working. Measured on memex.systemorph.com (#4499): two Spaces refusing
                    // ~32×/hour, for an unbounded duration, visible only as a log line, and by
                    // design it can never resolve on its own — the subdirectory does not exist in
                    // the repository and no amount of retrying will create it.
                    //
                    // Recorded and then RE-THROWN: the caller's error contract is unchanged, and
                    // this is not a swallow — the fault still propagates exactly as it did.
                    .Catch<(StaticRepoImportResult Result, string CommitSha, BundleHoldDecision Hold, ImmutableList<ModuleSyncOutcome> Modules), SyncSubdirectoryEmptyException>(
                        refusal => RecordSyncResult(
                                spacePath, RefusedOutcome,
                                // Nothing landed: the SEEN pointer and the horizon stay where they
                                // are — this refusal imported nothing at this commit.
                                seenCommitSha: null, advanceHorizon: false, sourceId,
                                note: refusal.Message,
                                // 🚨 …but the refusal IS an attempt, with a verdict about exactly
                                // these bytes as this source reads them, and it is FINAL: the same
                                // commit under the same subdirectory yields the same empty listing,
                                // every time. Recording it that way is what stops the loop #4499
                                // measured — ~32 refusals/hour, each a full fetch of the repository
                                // and an Activity node, at ONE unchanged sealed commit — because
                                // both unattended triggers skip a final verdict
                                // (HasFinalVerdictAt). Scoped to the configuration it read under,
                                // so correcting the subdirectory re-attempts at once; and final
                                // only when the listing was complete — an empty answer from a
                                // truncated tree says nothing about the repository.
                                attemptedCommitSha: refusal.CommitSha,
                                attemptWasFinal: refusal.ListingIsComplete,
                                attemptedConfig: config)
                            .SelectMany(_ => Observable
                                .Throw<(StaticRepoImportResult, string, BundleHoldDecision, ImmutableList<ModuleSyncOutcome>)>(refusal)))
                    .Catch<(StaticRepoImportResult Result, string CommitSha, BundleHoldDecision Hold, ImmutableList<ModuleSyncOutcome> Modules), SyncSnapshotParseException>(
                        refusal => RecordSyncResult(
                                spacePath, RefusedOutcome,
                                seenCommitSha: null, advanceHorizon: false, sourceId,
                                note: refusal.Message,
                                attemptedCommitSha: refusal.CommitSha,
                                // The bytes are unchanged, but the running image's content types
                                // are not: a later image must retry this SAME commit.
                                attemptWasFinal: false,
                                attemptedConfig: config)
                            .SelectMany(_ => Observable
                                .Throw<(StaticRepoImportResult, string, BundleHoldDecision, ImmutableList<ModuleSyncOutcome>)>(refusal)))
                    // 🚨 RECOMPILE WHAT THE SYNC CHANGED — part of the sync transaction, not a
                    // follow-up human step. Importing new Source/Code nodes and walking away leaves
                    // every affected NodeType serving its STALE assembly (the "assembly is the
                    // deliverable" failure the AGENTS.md deploy procedure hand-patched; paid again
                    // 2026-08-03/04). The set derives from what actually LANDED (written + pruned
                    // node paths — an unchanged/content-only sync releases nothing) and covers the
                    // owning types AND every shared=@ sharer, mesh-wide; releases are requested
                    // under SYSTEM, consistent with how the import's own writes land, and the set
                    // is logged onto the sync's activity via `progress`.
                    .SelectMany(x =>
                    {
                        var changed = x.Result.WrittenPaths.AddRange(x.Result.PrunedPaths);
                        return changed.Count == 0
                            ? Observable.Return(x)
                            : hub.ReleaseAffectedNodeTypes(changed, progress).Select(_ => x);
                    })
                    // The newest commit is held for its platform floor: land the newest older one that
                    // fits (policy package-min-mesh-version, MeshWeaver#10258), BEFORE the verdict about
                    // the newest is recorded, so the record ends with both facts.
                    .SelectMany(x => (mayLandAnOlderCommit && !force
                                      && ModuleSyncDecision.WholeSpaceHeldOnItsFloor(x.Modules)
                            ? LandNewestFittingCommit(
                                spacePath, sourceId, userId, config, repoUrl, x.CommitSha, token, progress)
                            : Observable.Return(FittingCommit.None))
                        .Select(fitting => (x.Result, x.CommitSha, x.Hold, x.Modules, Fitting: fitting)))
                    // 🚨 Only advance the last-sync baseline when the mesh is now IN SYNC with the repo.
                    // A two-way import that PRESERVED server-newer nodes leaves the mesh AHEAD of the repo
                    // (those edits aren't committed back yet); advancing LastSyncedAt would move the
                    // baseline past them, so the NEXT update would no longer see them as "newer on the
                    // server" and would overwrite them — losing the very edits two-way just protected.
                    // A FAILED import must ALSO not advance the baseline — otherwise the next diff would
                    // start past the commit whose nodes never landed, permanently skipping them.
                    // 🚨 A NO-OP update ("Skipped": the content fingerprint matched a prior import, so
                    // NOTHING was verified against the live partition) must not advance the conflict
                    // horizon either — it would move it past pending uncommitted server changes and
                    // disarm the very protection above, so a LATER push would prune a server-side
                    // addition (the second route to the #675 data loss — issue #677). It DOES record
                    // the commit as SEEN (LastSyncCommitSha only): the repo content at this commit is
                    // what the mesh already imported, so the up-to-date display and the git-diff base
                    // stay correct — a repo commit touching no node files must not leave the Space
                    // forever "behind". A clean RECONCILING import (nothing preserved) records both.
                    // 🚨 "did anything fail", NOT the literal "Failed". The importer has TWO
                    // failure-bearing outcomes — a whole-import "Failed" and the per-file
                    // "ImportedWithErrors" — and only the first was tested here, so a partial
                    // import advanced the baseline past the commit whose nodes never landed. The
                    // webhook's SkipReason then answered "already at this commit" for every later
                    // build, so the miss was PERMANENT until the repo produced a new commit, and
                    // the Space's own UI read "up to date" the whole time (#2229 item C). The
                    // canonical case: a repo shipping an instance of a type it introduces — the
                    // instance is refused "NodeType 'X' is not registered" on the first pass, and
                    // the retry that would land it once the type node exists never ran.
                    // 🚨 EVERY conclusion records WHEN it happened and WHAT it was (issue #3581) —
                    // including the two branches that deliberately advance nothing else. Before this,
                    // an import that preserved server-newer nodes or landed nothing wrote to the
                    // config node at all, so a source could sync every day and leave no trace of it:
                    // measured on both AKS portals, `Edu/_GitSync` carried a `lastSyncedAt` from
                    // July/August beside a `lastSyncCommitSha` from that morning, and the only way to
                    // date the sync was to compare the node's own `lastModified` against pair tags in
                    // ACR. The recency fields are pure observability — nothing branches on them —
                    // which is exactly why they can be stamped where the horizon must not be.
                    .SelectMany(x =>
                    {
                        // 🚨 A partially-held Space does NOT hold this commit, so the baseline stays
                        // where it is — the same rule a two-way import that preserved server-newer
                        // nodes (#675/#677) and one whose nodes did not all land (#2229 item C) have
                        // always followed, with a third member: sources this instance deliberately
                        // did not take. Every consumer of LastSyncCommitSha keeps meaning what it
                        // means — one commit the mesh genuinely holds — and the held files stay in
                        // the next diff, so the import is cumulative and self-healing. See
                        // Doc/Architecture/AdoptThenSyncPerNodeType → "What a partially-held Space is".
                        // 🚨 A DECLINED module did not land either (policy
                        // module-sync-per-manifest-hash): its files stay in the next diff exactly
                        // like a held type's, so the baseline stays too.
                        var anyDeclined = x.Modules.Any(m => m.Outcome == ModuleSyncOutcomeKind.Declined);
                        var landed = MayAdvanceBaseline(x.Result) && !x.Hold.Holds;
                        var mayAdvance = landed && !anyDeclined;
                        var skipped = string.Equals(x.Result.Outcome, "Skipped",
                            StringComparison.OrdinalIgnoreCase);
                        return RecordSyncResult(spacePath, x.Result.Outcome,
                                // A commit whose nodes did not all land is NOT "seen": advancing
                                // here is the #2229 item C hole, and the guard stays where it was.
                                seenCommitSha: mayAdvance ? x.CommitSha : null,
                                // The conflict horizon moves only on a RECONCILING import — never on
                                // a fingerprint-matched no-op (#677), never on one that preserved
                                // server-newer nodes (#675).
                                advanceHorizon: mayAdvance && !skipped,
                                sourceId,
                                // A retirement the import HELD (a NodeType the repository dropped
                                // while the mesh still has instances) is drift the sync cannot close
                                // by itself — it is stated on the config, where the settings tab and
                                // the status surface read it, not only in the activity log.
                                // A retirement the import HELD, and/or the NodeTypes whose sources
                                // wait for their bundle — both are drift the sync cannot close by
                                // itself, stated where the settings tab and the status surface read
                                // it rather than only in the activity log.
                                note: Notes(RetiredNote(x.Result), PartitionListNote(x.Result), HeldNote(x.Result), BundleHeldNote(x.Hold), ModuleDeclinedNote(x.Modules),
                                    x.Fitting.Note),
                                // 🚨 #3945 — the SECOND, weaker pointer, and the whole reason it is
                                // a second one. "We have already looked at exactly these bytes" is
                                // not "the mesh holds this commit", and one field answering both is
                                // what made a source that cannot converge re-clone its entire
                                // repository on every green build of the source repository. This one
                                // is stamped whatever the outcome; whether it may LICENCE a skip is
                                // the flag beside it, never this sha alone.
                                attemptedCommitSha: x.CommitSha,
                                // A decline is a verdict about the RUNNING platform, not about
                                // these bytes: a roll changes it at the same commit, so it is never
                                // recorded as final.
                                attemptWasFinal: x.Result.VerdictIsFinal && !anyDeclined,
                                attemptedConfig: config,
                                // #9390 — the whole tree landed and only a retirement is held: the
                                // baseline stays, and this says which content the mesh carries.
                                contentCommitSha: !x.Hold.Holds && !anyDeclined && HoldsOnlyRetirements(x.Result)
                                    ? x.CommitSha
                                    : null,
                                // 🚨 MeshWeaver#8020 — …but a decline is not "retry on every pass"
                                // either. When the declines are the ONLY thing keeping this verdict
                                // from being final, the condition they wait for is recorded, and the
                                // triggers skip this commit until it changes (or the repo moves).
                                // …except when an older commit was imported instead and did not finish,
                                // or the search for one got no answer: then the next pass has something
                                // to do.
                                attemptDeclinedUnder: FinalButForTheList(x.Result) && anyDeclined && x.Fitting.Settled
                                    ? ModuleSyncDecision.AttemptDeclineCondition(x.Modules)
                                    : null,
                                attemptListGap: FinalButForTheList(x.Result) ? x.Result.PartitionListGap : null,
                                // 🚨 The hold is on the RECORD, not only in the log (#4063's lesson
                                // one level down): a held source that says nothing is
                                // indistinguishable from one that is up to date, and this list is
                                // what the seal reconciler asks before it re-fetches anything.
                                bundleHeld: x.Hold.Held,
                                // 🚨 Per-module: the outcome of every module (unchanged / synced /
                                // declined), and the manifest hashes the Space now HOLDS — advanced
                                // only when the import's nodes all landed, so a module that did not
                                // fully land is never read as unchanged next time (#2229 item C).
                                // A landed tree that states NO module records an EMPTY map, which
                                // clears the old hashes (review on #5701): a module that returns
                                // later must never be read as unchanged against a hash recorded
                                // before it left.
                                modules: x.Modules,
                                // An older commit that landed instead has recorded its own hashes.
                                moduleVersions: landed && x.Fitting.Result is null
                                    ? ModuleSyncDecision.Recorded(x.Modules)
                                    : null)
                            .Do(_ => RecordModuleCensus(spacePath, x.Modules))
                            .Select(_ => x.Fitting.Result is { } fitted
                                ? fitted with
                                {
                                    FittingCommitSha = x.Fitting.CommitSha,
                                    DeclinedModules = x.Result.DeclinedModules,
                                    UnverifiedFloorModules = x.Result.UnverifiedFloorModules,
                                    UnverifiedFloorAvailablePlatform = x.Result.UnverifiedFloorAvailablePlatform,
                                }
                                : x.Result);
                    });
            });
        });
    }

    /// <summary>What came of looking for an older commit that fits (<see cref="LandNewestFittingCommit"/>).</summary>
    /// <param name="CommitSha">The commit that was imported, or null when none was.</param>
    /// <param name="Result">Its import's result, or null when none ran to a result.</param>
    /// <param name="Settled">False when an import began and did not finish, or GitHub did not answer the
    /// search, so a retry has something to do.</param>
    private sealed record FittingCommit(string? CommitSha, StaticRepoImportResult? Result, bool Settled)
    {
        public static readonly FittingCommit None = new(null, null, true);

        /// <summary>The sentence for <see cref="GitHubSyncConfig.LastSyncNote"/>, or null.</summary>
        public string? Note => (Result, Settled) switch
        {
            ({ } result, _) =>
                $"Until then this Space takes {Short(CommitSha)}, the newest commit whose platform floor is stamped "
                + $"and met here ({result.Outcome})",
            (null, true) => null,
            // Still owed: said here as well, not only in the activity log (MeshWeaver#10484).
            (null, false) when CommitSha is null =>
                "Whether an older commit fits this platform could not be read; the next pass searches again.",
            (null, false) =>
                $"The import of {Short(CommitSha)}, an older commit that fits this platform, did not finish; "
                + "the next pass tries again.",
        };
    }

    /// <summary>
    /// The commits an older one must contain before it may be imported in place of a held one: the
    /// baseline, and what an import last began to write. Empty — import nothing — when the source has no
    /// baseline, when its last attempt read another configuration, or when nothing shows whether
    /// content newer than the baseline was written (a record from before
    /// <see cref="GitHubSyncConfig.LastWriteCommitSha"/>, unless its last attempt is what the mesh holds). Pure.
    /// </summary>
    /// <param name="config">The source's config.</param>
    internal static ImmutableList<string> MustContain(GitHubSyncConfig config)
        => config.LastSyncCommitSha is { Length: > 0 } baseline
           && !AttemptedUnderAnotherConfig(config)
           && LastWriteOf(config) is { Length: > 0 } written
            ? string.Equals(baseline, written, StringComparison.OrdinalIgnoreCase) ? [baseline] : [baseline, written]
            : [];

    /// <summary>What an import last began to write, as far as the record shows it. Pure.</summary>
    private static string? LastWriteOf(GitHubSyncConfig config)
        => config.LastWriteCommitSha is { Length: > 0 } written ? written
            : config.LastAttemptedCommitSha is { Length: > 0 } attempted
              && string.Equals(attempted, config.ContentCommitSha, StringComparison.OrdinalIgnoreCase)
                ? attempted
                : null;

    /// <summary>Records that an import of <paramref name="commitSha"/> begins to write
    /// (<see cref="GitHubSyncConfig.LastWriteCommitSha"/>). Writes nothing when it is recorded already.</summary>
    private IObservable<Unit> RecordWriteBegins(string spacePath, string? sourceId, string commitSha)
        => ReadConfig(spacePath, sourceId).Take(1).SelectMany(config =>
            string.Equals(config?.LastWriteCommitSha, commitSha, StringComparison.OrdinalIgnoreCase)
                ? Observable.Return(Unit.Default)
                : hub.GetWorkspace().GetMeshNodeStream(ConfigPath(spacePath, sourceId))
                    .Update(node => node with
                    {
                        Content = (Extract<GitHubSyncConfig>(node) ?? new GitHubSyncConfig()) with
                        {
                            LastWriteCommitSha = commitSha,
                        },
                    })
                    .Take(1)
                    .Select(_ => Unit.Default));

    /// <summary>
    /// 🚨 <b>The newest version this platform can use, when the newest one needs a newer platform</b>
    /// (policy <c>package-min-mesh-version</c>, MeshWeaver#10258). Only the newest commit used to be
    /// judged, so a package that changes almost daily stayed at an old version for as long as the
    /// platform lagged, although versions in between fitted.
    ///
    /// <para>The candidates are the commits that changed the package's floor witness, newest first: those
    /// that stamp a floor. The first one is imported whose floor is stamped for exactly its sources and met
    /// here, judged as the newest commit was. It must contain everything the mesh was ever given
    /// (<see cref="MustContain"/>), read again right before the import, because another process may have
    /// imported something newer meanwhile. A package with a compiled module is left alone: the
    /// registry serves only the module's newest version, and its sources must not run ahead of it.</para>
    ///
    /// <para>Never faults: when no commit can be shown to fit, the newest stays held as before. A commit
    /// that cannot be judged is passed over, so it never hides an older one that fits. When GitHub itself
    /// did not answer (<see cref="MayAnswerLater"/>) the search stops instead, because a newer commit
    /// may fit, and the next pass searches again.</para>
    /// </summary>
    private IObservable<FittingCommit> LandNewestFittingCommit(
        string spacePath, string? sourceId, string userId, GitHubSyncConfig config, string repoUrl,
        string heldCommit, string token, Action<string, LogLevel>? progress)
    {
        var mustContain = MustContain(config);
        if (mustContain.IsEmpty)
            return Observable.Return(FittingCommit.None);
        var folder = config.Subdirectory?.Trim().Trim('/') is { Length: > 0 } sub ? sub + "/" : "";
        return NewestFittingCommit(repoUrl, folder, heldCommit, config, mustContain, token)
            .Select(commit => (Commit: commit, Settled: true))
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "[ModuleSync] {Space}: whether a commit older than {Held} fits this platform could not be read — "
                    + "it stays held", spacePath, Short(heldCommit));
                return Observable.Return((Commit: (string?)null, Settled: !MayAnswerLater(ex)));
            })
            .SelectMany(found => found.Commit is not { } commit
                ? Observable.Return(FittingCommit.None with { Settled = found.Settled })
                : ReadConfig(spacePath, sourceId).Take(1).SelectMany(now =>
                    now is null || !MustContain(now).SequenceEqual(mustContain)
                        ? Observable.Return(FittingCommit.None)
                        : ReimportAtCommitCore(spacePath, commit, userId, sourceId, progress,
                                force: false, reconcile: false, mayLandAnOlderCommit: false)
                            .Select(result => new FittingCommit(commit, result, result.VerdictIsFinal))
                            .Catch((Exception ex) =>
                            {
                                logger?.LogWarning(ex, "[ModuleSync] {Space}: importing {Commit} in place of {Held} failed",
                                    spacePath, Short(commit), Short(heldCommit));
                                return Observable.Return(new FittingCommit(commit, null, Settled: false));
                            })));
    }

    /// <summary>Whether a read failed because GitHub did not answer it now (a rate limit, a server error, a
    /// transport failure) — nothing about the commit that was read. Pure.</summary>
    /// <param name="exception">The read's fault.</param>
    internal static bool MayAnswerLater(Exception exception) => exception switch
    {
        GitHubRateLimitExceededException => true,
        GitHubApiException api => (int)api.StatusCode >= 500,
        _ => exception is HttpRequestException or TimeoutException or OperationCanceledException,
    };

    /// <summary>The newest commit before <paramref name="heldCommit"/> that fits, or null.</summary>
    private IObservable<string?> NewestFittingCommit(
        string repoUrl, string folder, string heldCommit, GitHubSyncConfig config,
        ImmutableList<string> mustContain, string token)
    {
        var running = RunningPlatform;
        return repoClient.ListCommitsTouching(repoUrl, folder + ModuleFloorWitness.FileName, heldCommit, token)
            .SelectMany(commits => FirstFitting(commits
                .Where(c => !string.Equals(c, heldCommit, StringComparison.OrdinalIgnoreCase))
                .TakeWhile(c => !string.Equals(c, config.ContentCommitSha, StringComparison.OrdinalIgnoreCase))
                .ToImmutableList()));

        IObservable<string?> FirstFitting(ImmutableList<string> rest)
            => rest.IsEmpty
                ? Observable.Return<string?>(null)
                : JudgeOrPassOver(rest[0]).SelectMany(verdict => verdict switch
                {
                    ModuleSyncOutcomeKind.Synced => Observable.Return<string?>(rest[0]),
                    // The Space already holds this one: everything further back is older.
                    ModuleSyncOutcomeKind.Unchanged => Observable.Return<string?>(null),
                    _ => FirstFitting(rest.RemoveAt(0)),
                });

        IObservable<string> JudgeOrPassOver(string commit)
            => Judge(commit).Catch((Exception ex) =>
            {
                if (MayAnswerLater(ex))
                    return Observable.Throw<string>(ex);
                logger?.LogWarning(ex, "[ModuleSync] {Repo}: commit {Commit} could not be judged — passed over",
                    repoUrl, Short(commit));
                return Observable.Return(ModuleSyncOutcomeKind.Declined);
            });

        // The cheap questions first: one file, then the ancestry, and the whole package only for a
        // commit that passes both.
        IObservable<string> Judge(string commit)
            => repoClient.GetFileText(repoUrl, folder + "index.json", commit, token)
                .SelectMany(index => PlatformFloor.Evaluate(ModuleSyncDecision.DeclaredFloor(index), running).IsHeld
                    ? Observable.Return(ModuleSyncOutcomeKind.Declined)
                    : mustContain.ToObservable()
                        .Select(ancestor => repoClient.IsAncestor(repoUrl, ancestor, commit, token))
                        .Concat()
                        .All(contained => contained)
                        .SelectMany(contained => contained
                            ? JudgeTree(commit)
                            : Observable.Return(ModuleSyncOutcomeKind.Declined)));

        IObservable<string> JudgeTree(string commit)
            => repoClient.Fetch(repoUrl, commit, config.Subdirectory, token).SelectMany(snapshot =>
            {
                var readings = ModuleSyncDecision.Read(snapshot.Files, snapshot.ListingIsComplete);
                if (readings is not [{ Root: "", FloorVerified: true, CompiledModule: null }])
                    return Observable.Return(ModuleSyncOutcomeKind.Declined);
                return LoadedPackageModulesNow(readings[0].Requires)
                    .SelectMany(loaded => NewerPlatformNow().Select(newer => ModuleSyncDecision.Judge(
                        readings, config.ModuleVersions, running, newer, loaded, reconcile: false)[0].Outcome));
            });
    }

    /// <summary>
    /// Whether an import's outcome permits ADVANCING this source's last-sync baseline
    /// (<c>LastSyncedAt</c> + <c>LastSyncCommitSha</c>). Pure — the whole decision in one place, so
    /// it can be stated as a fact rather than re-derived inside a reactive chain.
    ///
    /// <para>Four reasons to hold the baseline where it is:</para>
    /// <list type="bullet">
    ///   <item><b>Preserved &gt; 0</b> — a two-way import kept server-newer nodes, so the mesh is
    ///     AHEAD of the repo. Advancing past them makes the NEXT diff overwrite the very edits
    ///     two-way just protected (#675/#677).</item>
    ///   <item><b>Failed &gt; 0</b> — 🚨 <b>the #2229 item C hole.</b> Some nodes did not land. The
    ///     guard used to test the outcome LITERAL <c>"Failed"</c> only, and a per-file failure
    ///     reports <c>"ImportedWithErrors"</c> — a different string — so a partial import advanced
    ///     the pointer past the commit whose nodes never landed. Every later sync then answered
    ///     "already at this commit" (<c>GitHubWebhookProcessor.SkipReason</c>) and the miss became
    ///     PERMANENT until the repo produced a new commit, with the Space's own UI reading "up to
    ///     date" throughout. The canonical case is a repo shipping an instance of a type it
    ///     introduces: the instance is refused <c>NodeType 'X' is not registered</c> on the pass
    ///     that also writes the type node, so the retry that would land it never ran.</item>
    ///   <item><b>A gap in the partition's own node list</b>
    ///     (<see cref="StaticRepoImportResult.PartitionListGap"/>, #10356) — the deletions were left out.
    ///     Past this commit no trigger would try them again.</item>
    ///   <item><b>Outcome "Failed"</b> — the whole import failed; it carries no per-file tally to
    ///     read, so the literal is still the signal for that one.</item>
    /// </list>
    ///
    /// <para>A "Skipped" (fingerprint-matched no-op) outcome is NOT judged here — it is allowed
    /// through to <c>RecordSyncResult</c> with <c>advanceHorizon: false</c>, which advances the SEEN commit only and deliberately
    /// leaves the conflict horizon alone.</para>
    ///
    /// <para>🚨 <b>This is NOT the question "would attempting again change anything" (#3945), and it
    /// must never be relaxed into it.</b> Holding the baseline is what keeps un-landed content
    /// reachable; but because <c>GitHubWebhookProcessor.SkipReason</c> also read this same field to
    /// decide whether a delivery was FREE, holding it made every later green build of the source
    /// repository pay a full clone — 10/h on core, for as long as the source did not converge. That
    /// second question now has its own pair of fields
    /// (<see cref="GitHubSyncConfig.LastAttemptedCommitSha"/> +
    /// <see cref="GitHubSyncConfig.LastAttemptWasFinal"/>), fed by
    /// <see cref="StaticRepoImportResult.VerdictIsFinal"/>, so this one can stay exactly as
    /// conservative as #675 / #677 / #2229 item C need it to be.</para>
    /// </summary>
    /// <param name="result">The import outcome to judge.</param>
    /// <returns><c>true</c> when the mesh is genuinely in sync with the repo at this commit.</returns>
    internal static bool MayAdvanceBaseline(StaticRepoImportResult result)
        => result.Preserved == 0
           && result.Failed == 0
           && result.PartitionListGap is null
           && !string.Equals(result.Outcome, "Failed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the ONLY thing an import left undone is one or more NodeType retirements held for their
    /// remaining instances (#9390): every node the commit carries landed, nothing was refused, and the
    /// kept state is exactly the held types. Such an import does not advance the baseline
    /// (<see cref="MayAdvanceBaseline"/>), but its commit does describe the mesh's content
    /// (<see cref="GitHubSyncConfig.LastContentCommitSha"/>). Pure.
    /// </summary>
    /// <param name="result">The import outcome to judge.</param>
    internal static bool HoldsOnlyRetirements(StaticRepoImportResult result)
        => result.HeldNodeTypePaths.Count > 0
           && result.Failed == 0
           && !result.PruneRefused
           && result.Preserved == result.HeldNodeTypePaths.Count
           && string.Equals(result.Outcome, "Imported", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 🚨 <b>Whether this source already holds a FINAL verdict on <paramref name="commitSha"/> AS IT
    /// IS CONFIGURED NOW</b> — the one predicate every unattended trigger asks before it fetches
    /// (the green-build webhook's <c>SkipReason</c> and the seal reconciler), so the two can never
    /// disagree about whether an attempt could change anything (#3945, #4499).
    ///
    /// <para>Three conditions, all recorded by the attempt itself in one patch: the attempt read
    /// this commit, its verdict was final (<see cref="GitHubSyncConfig.LastAttemptWasFinal"/>), and
    /// it read it under the configuration the source carries NOW
    /// (<see cref="GitHubSyncConfig.LastAttemptedConfigFingerprint"/> ==
    /// <see cref="SourceFingerprint"/>). The last one is what lets an operator's correction take
    /// effect at the same commit: before it, a refused source whose subdirectory was fixed stayed
    /// skipped until the repository happened to move.</para>
    ///
    /// <para>Commits compare by prefix (at least 7 hex characters), because a seal marker and a
    /// webhook payload do not always carry the same length of the same sha.</para>
    /// </summary>
    /// <param name="config">The source's config, or null when unreadable (never settled).</param>
    /// <param name="commitSha">The commit a trigger is about to import.</param>
    /// <returns><c>true</c> when re-reading that commit under this configuration re-derives the
    /// recorded verdict, so the fetch can accomplish nothing.</returns>
    internal static bool HasFinalVerdictAt(GitHubSyncConfig? config, string? commitSha)
        => config is { LastAttemptWasFinal: true }
           && AttemptedUnderCurrentConfig(config, commitSha);

    /// <summary>
    /// 🚨 <b>Whether this source's last attempt at <paramref name="commitSha"/> was final but for
    /// module DECLINES, and every one of them still waits on the same condition</b> (MeshWeaver#8020)
    /// — the sibling of <see cref="HasFinalVerdictAt"/> for the one verdict that is about the RUNNING
    /// platform rather than the bytes.
    ///
    /// <para>A decline is never recorded final, because a roll (or a dependency activation) changes
    /// it at the same commit. Read as merely "not final", it made the branch reconcile re-fetch the
    /// declined commit and mint a new Activity on every pass, on every replica: measured on
    /// memex-cloud 2026-11-02, the same decline 14 and 9 times in one day. So the attempt records the
    /// condition (<see cref="GitHubSyncConfig.LastAttemptDeclinedUnder"/>) and a trigger recomputes it
    /// under the CURRENT inputs (<paramref name="currentCondition"/>, from
    /// <see cref="ModuleSyncDecision.CurrentDeclineCondition"/>): equal — skip, the attempt would
    /// re-derive the same decline; different — attempt. Same commit and configuration scoping as
    /// <see cref="HasFinalVerdictAt"/>, so a new commit or an operator's edit re-attempts at once.</para>
    /// </summary>
    /// <param name="config">The source's config, or null when unreadable (never settled).</param>
    /// <param name="commitSha">The commit a trigger is about to import.</param>
    /// <param name="currentCondition">The decline condition recomputed under the inputs this instance
    /// has NOW; null when it could not be computed (never settles).</param>
    internal static bool HasDeclineVerdictAt(GitHubSyncConfig? config, string? commitSha, string? currentCondition)
        => config is { LastAttemptWasFinal: false, LastAttemptDeclinedUnder: { Length: > 0 } recorded }
           && currentCondition is { Length: > 0 }
           && string.Equals(recorded, currentCondition, StringComparison.Ordinal)
           && AttemptedUnderCurrentConfig(config, commitSha);

    /// <summary>Whether the run would have reached a final verdict if the list of the Space's nodes had been
    /// whole. Pure.</summary>
    private static bool FinalButForTheList(StaticRepoImportResult result)
        => (result.PartitionListGap is null ? result : result with { PruneRefused = false }).VerdictIsFinal;

    /// <summary>
    /// Whether the last attempt at <paramref name="commitSha"/> left nothing undone but its deletions, because
    /// the list of the Space's nodes had a gap (<see cref="GitHubSyncConfig.LastAttemptListGap"/>). While the
    /// gap is there, a trigger skips the commit: fetching and importing it again would leave the same
    /// deletions out. Pure.
    /// </summary>
    internal static bool WaitsForAWholeListAt(GitHubSyncConfig? config, string? commitSha)
        => config is { LastAttemptListGap: { Length: > 0 } }
           && AttemptedUnderCurrentConfig(config, commitSha);

    /// <summary>The commit + configuration half the verdict predicates share: the last attempt read
    /// <paramref name="commitSha"/> (prefix match, ≥ 7 hex) under the configuration the source
    /// carries now.</summary>
    private static bool AttemptedUnderCurrentConfig(GitHubSyncConfig config, string? commitSha)
        => config is { LastAttemptedCommitSha: { Length: > 0 } attempted }
           && commitSha is { Length: > 0 }
           && Math.Min(attempted.Length, commitSha.Length) >= 7
           && (attempted.StartsWith(commitSha, StringComparison.OrdinalIgnoreCase)
               || commitSha.StartsWith(attempted, StringComparison.OrdinalIgnoreCase))
           && string.Equals(config.LastAttemptedConfigFingerprint, SourceFingerprint(config),
               StringComparison.Ordinal);

    /// <summary>Whether the source's configuration (its branch, its folder) changed since its last
    /// recorded attempt, so the attempted commit says nothing about where the source stands now. False
    /// when no fingerprint was recorded. Pure.</summary>
    /// <param name="config">The source.</param>
    internal static bool AttemptedUnderAnotherConfig(GitHubSyncConfig config)
        => config.LastAttemptedConfigFingerprint is { Length: > 0 } attempted
           && !string.Equals(attempted, SourceFingerprint(config), StringComparison.Ordinal);

    /// <summary>
    /// The inputs a decline condition is computed from, as this instance has them NOW — the running
    /// platform, the newer platform it knows of, and the modules it has loaded — read through the
    /// same two readers an import uses (each degrades to "nothing known" on a fault, said at
    /// Warning). Read once per trigger pass, and only when a candidate carries a recorded decline.
    /// </summary>
    /// <param name="configs">The candidates: their recorded declines name the dependencies to read.</param>
    internal IObservable<Func<IEnumerable<ModuleSyncOutcome>?, string?>> DeclineConditionNow(
        IEnumerable<GitHubSyncConfig?> configs)
        => LoadedPackageModulesNow(configs
            .SelectMany(c => c?.ModuleOutcomes ?? [])
            .Where(m => m.Outcome == ModuleSyncOutcomeKind.Declined)
            .Select(m => m.UnmetRequirement)
            .OfType<string>()).SelectMany(loaded => NewerPlatformNow().Select(newer =>
        {
            var running = RunningPlatform;
            return (Func<IEnumerable<ModuleSyncOutcome>?, string?>)(outcomes =>
                ModuleSyncDecision.CurrentDeclineCondition(outcomes, running, newer, loaded));
        }));

    /// <summary>The Ignore half of <see cref="SourceFingerprint"/>, alone (#8953).</summary>
    /// <param name="config">The source configuration.</param>
    /// <returns>A short hex fingerprint.</returns>
    internal static string IgnoreFingerprint(GitHubSyncConfig config)
    {
        // Exactly as SourceFingerprint reads the Ignore set (and SyncIgnore applies it).
        var canonical = string.Join("\n", (config.Ignore ?? SyncIgnore.Default)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0 && !p.StartsWith('#'))
            .Select(p => p.ToLowerInvariant()));
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash)[..16];
    }

    /// <summary>
    /// Whether the Ignore set differs from the one the last LANDED import applied
    /// (<see cref="GitHubSyncConfig.LastImportedIgnoreFingerprint"/>; #8953). A source that has not
    /// recorded one yet answers false: it reconciles nothing and records the set on its next landed
    /// import.
    /// </summary>
    /// <param name="config">The source configuration.</param>
    /// <returns>True when the next import must reconcile.</returns>
    internal static bool IgnoreChangedSinceLastImport(GitHubSyncConfig config)
        => config.LastImportedIgnoreFingerprint is { Length: > 0 } applied
           && !string.Equals(applied, IgnoreFingerprint(config), StringComparison.Ordinal);

    /// <summary>
    /// The fingerprint of everything in a source's configuration that decides what an import at a
    /// given commit READS and how it WRITES: repository, branch, subdirectory, ignore patterns,
    /// direction and the two-way switch. The recorded last-sync fields are deliberately excluded —
    /// they are the verdict, not its input. Pure and stable across processes (SHA-256 of a
    /// canonical text), so a replica that did not make the attempt reaches the same answer.
    ///
    /// <para>Normalised the way the import itself reads each value: the subdirectory as
    /// <c>FetchAndImport</c> trims it (and case-SENSITIVE, because git paths are), an unset ignore
    /// list as <see cref="SyncIgnore.Default"/>, a blank branch as <c>main</c>. An edit that changes
    /// nothing the import reads therefore does not disturb a settled source.</para>
    /// </summary>
    /// <param name="config">The source configuration.</param>
    /// <returns>A short hex fingerprint.</returns>
    internal static string SourceFingerprint(GitHubSyncConfig config)
    {
        var canonical = string.Join("\n",
            (config.RepositoryUrl ?? "").Trim().TrimEnd('/').ToLowerInvariant(),
            string.IsNullOrWhiteSpace(config.Branch) ? "main" : config.Branch.Trim(),
            (config.Subdirectory ?? "").Trim().Trim('/'),
            // Exactly as SyncIgnore reads them: trimmed, blank and '#' comment lines dropped, and
            // case-folded because the matcher is case-INSENSITIVE. Unset means the default rules;
            // an explicit empty list stays distinct from it (it syncs Release/ too).
            string.Join("", (config.Ignore ?? SyncIgnore.Default)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0 && !p.StartsWith('#'))
                .Select(p => p.ToLowerInvariant())),
            config.Direction.ToString(),
            config.TwoWay ? "two-way" : "git-first");
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash)[..16];
    }

    /// <summary>
    /// The <see cref="GitHubSyncConfig.LastSyncNote"/> an import earns when it HELD a NodeType the
    /// repository retired while the mesh still holds instances of it
    /// (<see cref="StaticRepoImportResult.HeldNodeTypePaths"/>) — the in-mesh content the
    /// repository does not hold, named where an operator looks for the source's state. <c>null</c>
    /// when nothing was held, which also clears an older note (a note describes the LAST attempt
    /// only). Pure.
    /// </summary>
    /// <param name="result">The import's outcome.</param>
    internal static string? HeldNote(StaticRepoImportResult result)
        => result.HeldNodeTypePaths.Count == 0
            ? null
            : $"{result.HeldNodeTypePaths.Count} NodeType(s) the repository no longer carries are held "
              + "for their remaining instances (pending retirement — not pruned): "
              + string.Join(", ", result.HeldNodeTypePaths)
              + ". Retype or delete the instances in the mesh, or restore the type in the repository; "
              + "the next sync completes whichever you chose.";

    /// <summary>
    /// The <see cref="GitHubSyncConfig.LastSyncNote"/> of a pass that deleted nothing because the list of the
    /// partition's nodes had gaps (<see cref="StaticRepoImportResult.PartitionListGap"/>). <c>null</c> otherwise. Pure.
    /// </summary>
    /// <param name="result">The import's outcome.</param>
    internal static string? PartitionListNote(StaticRepoImportResult result)
        => result.PartitionListGap is not { } gap
            ? null
            : $"Nothing was deleted on this pass: the list of the Space's nodes was incomplete ({gap}). "
              + "They follow as soon as the list is whole.";

    /// <summary>
    /// The <see cref="GitHubSyncConfig.LastSyncNote"/> an import earns when it HELD one or more
    /// NodeTypes' sources for their bundle (MeshWeaver#3845 hole 4) — what is held, what each waits
    /// for, and what releases it. <c>null</c> when nothing was held, which also clears an older note.
    /// Pure.
    /// </summary>
    /// <param name="hold">The import's hold decision.</param>
    internal static string? BundleHeldNote(BundleHoldDecision hold)
        => hold is null || !hold.Holds
            ? null
            : $"{hold.Held.Count} NodeType(s) are held at the sources their adopted bytes were built "
              + "from, because no bundle for this instance's framework identity carries the "
              + "fingerprint the repository's sources would produce: "
              + string.Join(", ", hold.Held.Select(h => $"{h.Path} (has {h.HeldFingerprint}, waits for {h.WantedFingerprint})"))
              + ". The rest of the Space is at this commit; these advance when a publication carrying "
              + "that fingerprint lands, when the repository produces a new commit whose bundle is "
              + "here, or when this instance rolls onto a platform that has one.";

    /// <summary>Joins the notes an attempt earned into the one field that carries them — a note
    /// describes the LAST attempt, and two holds of different kinds are two sentences about it, not a
    /// reason to drop one. Null when there is nothing to say.</summary>
    private static string? Notes(params string?[] notes)
        => notes.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray() is { Length: > 0 } present
            ? string.Join(" ", present)
            : null;

    /// <summary>
    /// Asks GitHub — LIVE, nothing stored — for the configured branch's current HEAD commit,
    /// and reports whether the Space's last sync matches it ("are we on the latest on this
    /// branch?"). The branch name comes from the (local) config; the HEAD comes straight from
    /// GitHub, so the answer can never drift. Delegates rather than replicating branch state.
    /// </summary>
    public IObservable<BranchState> AskBranchState(string spacePath, string userId, string? sourceId = null)
    {
        return ReadConfig(spacePath, sourceId).Take(1).SelectMany(config =>
        {
            if (config?.RepositoryUrl is not { Length: > 0 } repoUrl)
                return Observable.Throw<BranchState>(new InvalidOperationException(
                    "No GitHub repository configured for this Space."));
            return ResolveReadAuth(userId, repoUrl).SelectMany(auth =>
            {
                var token = auth.Token;
                var branch = string.IsNullOrWhiteSpace(config.Branch) ? "main" : config.Branch;
                // Fetch resolves the branch ref to its current HEAD commit on GitHub.
                return repoClient.Fetch(repoUrl, branch, config.Subdirectory, token)
                    .Select(snapshot => new BranchState(
                        branch,
                        snapshot.CommitSha,
                        config.LastSyncCommitSha,
                        UpToDate: string.Equals(snapshot.CommitSha, config.LastSyncCommitSha, StringComparison.Ordinal)));
            });
        });
    }

    /// <summary>
    /// The commit <paramref name="branch"/> of <paramref name="repositoryUrl"/> points at RIGHT NOW —
    /// one ref lookup (<see cref="IGitHubRepoClient.GetHeadSha"/>), no tree read. The branch
    /// reconcile (policy <c>sources-sync-on-push</c>) asks this to catch a push whose webhook never
    /// arrived, and then imports AT the sha it got back, never at the branch.
    /// </summary>
    /// <param name="repositoryUrl">The repository.</param>
    /// <param name="branch">The branch to resolve.</param>
    /// <param name="userId">Whose GitHub credential authenticates the lookup (the App when they
    /// have none).</param>
    public IObservable<string> GetBranchHead(string repositoryUrl, string branch, string userId)
        => ResolveReadAuth(userId, repositoryUrl).SelectMany(auth => repoClient.GetHeadSha(repositoryUrl, branch, auth.Token));

    /// <summary>
    /// Whether <paramref name="descendantSha"/> contains <paramref name="ancestorSha"/>, as
    /// <see cref="IGitHubRepoClient.IsAncestor"/> answers it: false also when that could not be
    /// established. Authenticates as <see cref="GetBranchHead"/> does.
    /// </summary>
    /// <param name="repositoryUrl">The repository.</param>
    /// <param name="ancestorSha">The commit that may be contained.</param>
    /// <param name="descendantSha">The commit that may contain it.</param>
    /// <param name="userId">Whose GitHub credential authenticates the lookup.</param>
    /// <returns>True only when the containment was shown.</returns>
    public IObservable<bool> IsAncestor(string repositoryUrl, string ancestorSha, string descendantSha, string userId)
        => ResolveReadAuth(userId, repositoryUrl)
            .SelectMany(auth => repoClient.IsAncestor(repositoryUrl, ancestorSha, descendantSha, auth.Token));

    /// <summary>A resolved GitHub authentication: the token plus the user credential when the token is theirs (null = App identity).</summary>
    private sealed record ResolvedGitHubAuth(string Token, GitHubCredential? Credential, IGitHostingProvider? Provider = null);

    /// <summary>
    /// The authentication for a READ of <paramref name="repositoryUrl"/> (import, re-import, branch
    /// state, branch head): a URL a hosting provider claims takes that provider's instance identity
    /// (<see cref="ProviderAuth"/>) — never a user's GitHub credential, which means nothing there;
    /// every other URL takes <see cref="ResolveAuth"/>, unchanged.
    /// </summary>
    private IObservable<ResolvedGitHubAuth> ResolveReadAuth(string userId, string repositoryUrl)
        => Observable.Defer(() => providers.For(repositoryUrl) is { } provider
            ? ProviderAuth(provider)
            : ResolveAuth(userId, repositoryUrl));

    /// <summary>
    /// A hosting provider's instance identity (<see cref="IGitHostingProvider.GetAccessToken"/>): one
    /// token, for reads and pushes alike.
    /// </summary>
    private static IObservable<ResolvedGitHubAuth> ProviderAuth(IGitHostingProvider provider)
        => provider.GetAccessToken().Select(token => new ResolvedGitHubAuth(token, null, provider));

    /// <summary>
    /// The authentication for an EXPORT to <paramref name="repositoryUrl"/>: a URL a hosting provider
    /// claims takes that provider's instance identity (<see cref="ProviderAuth"/>); every other URL
    /// takes <see cref="ResolveAuth"/> without a source's read credential.
    /// </summary>
    private IObservable<ResolvedGitHubAuth> ResolveAuthFor(string repositoryUrl, string userId)
    {
        // 🚨 This is the EXPORT route (a push), and a source's declared credential is a READ
        // credential — provisioned with Contents: Read, for the import and reconcile call sites
        // that pass their repository to ResolveAuth. A push therefore keeps the identity it always
        // had: the user's, else the instance's own App installation.
        return Observable.Defer(() => providers.For(repositoryUrl) is { } provider
            ? ProviderAuth(provider)
            : ResolveAuth(userId, repositoryUrl: null));
    }

    /// <summary>
    /// Resolves the token for a GitHub READ of <paramref name="repositoryUrl"/> (null for an
    /// operation that must not take a source's read credential — the export): the
    /// user's connected credential when present; else the credential the repository's configured
    /// source DECLARED (<see cref="GitSourceCredentials"/> — a vault-delivered token, or the App
    /// installation on a named account); else the platform's <b>GitHub App installation token</b>
    /// (the machine identity — server-side operations like the plugin registry's sync never
    /// require a personal login). Errors only when no identity is available.
    ///
    /// <para>🚨 A DECLARED source credential that cannot be produced FAULTS
    /// (<see cref="GitSourceCredentialException"/>) — it never falls through to the instance's own
    /// installation, whose token reads nothing in another organisation and would report the
    /// missing credential as a missing repository.</para>
    /// </summary>
    private IObservable<ResolvedGitHubAuth> ResolveAuth(string userId, string? repositoryUrl) =>
        credentials.Get(userId).Take(1).SelectMany(cred =>
            cred?.AccessToken is { Length: > 0 } token
                ? Observable.Return(new ResolvedGitHubAuth(token, cred))
                // The per-repository choice is reactive (declared, else the instance App for an
                // instance-local source once its catalogs have listed, else the default below), so a
                // cold replica never skips a declaration (Doc/Architecture/InstanceRepositoryAccess).
                : hub.ServiceProvider.GetService<GitSourceCredentials>() is { } sourceCredentials && repositoryUrl is not null
                    ? sourceCredentials.TokenOrDefault(repositoryUrl, () => DefaultAppToken().Select(a => a.Token))
                        .Select(t => new ResolvedGitHubAuth(t, null))
                    : DefaultAppToken(forExport: repositoryUrl is null));

    /// <summary>
    /// The App installation token, decided once the identity can be. 🚨 An EXPORT (a push; no
    /// repository read credential applies) takes only the DEPLOYMENT's App: the instance's own App is
    /// read-only (contents: read) and would be refused by GitHub at the push.
    /// </summary>
    private IObservable<ResolvedGitHubAuth> DefaultAppToken(bool forExport = false) =>
                (appTokens?.WhenReady ?? Observable.Return(System.Reactive.Unit.Default)).SelectMany(_ =>
                    (forExport ? appTokens is { IsDeploymentConfigured: true } : appTokens is { IsConfigured: true })
                        ? appTokens.GetInstallationToken().Select(t => new ResolvedGitHubAuth(t, null))
                        : Observable.Throw<ResolvedGitHubAuth>(new InvalidOperationException(
                            "Connect your GitHub account first (GitHub Sync settings → Connect), or configure the " +
                            "GitHub App identity (GitHub:App:ClientId + GitHub:App:PrivateKey).")));

    /// <summary>The decision <see cref="ResolveAuth"/> mints from, with what it needs to mint.</summary>
    private sealed record ReadDecision(
        GitHubReadIdentity Identity, GitHubCredential? Credential,
        GitSourceCredentials? Sources, GitSourceCredential? Declared);

    /// <summary>
    /// The ONE decision of which identity reads <paramref name="repositoryUrl"/> for
    /// <paramref name="userId"/>: the person's connected credential, else the source's declared
    /// credential (a configured source's, or the instance's own App for an instance-local source),
    /// else the GitHub App, else none — the order <see cref="ResolveAuth"/> takes through
    /// <see cref="GitSourceCredentials.TokenOrDefault"/>; <see cref="ReadIdentityFor"/> names it.
    /// </summary>
    private IObservable<ReadDecision> DecideRead(string userId, string? repositoryUrl) =>
        credentials.Get(userId).Take(1).SelectMany(cred =>
        {
            if (cred?.AccessToken is { Length: > 0 })
                return Observable.Return(new ReadDecision(
                    new GitHubReadIdentity(GitHubReadIdentityKind.PersonConnected, Login: cred.GitHubLogin),
                    cred, null, null));
            // Decided once the App identity and the instance's own stores can be (the read waits the
            // same way — ResolveAuth / GitSourceCredentials.TokenOrDefault), so a cold replica does not
            // name the default identity for a repository an instance-local source declares.
            return (appTokens?.WhenReady ?? Observable.Return(System.Reactive.Unit.Default)).Take(1).Select(_ =>
            {
                var sources = hub.ServiceProvider.GetService<GitSourceCredentials>();
                if (repositoryUrl is not null && sources?.For(repositoryUrl) is { } declared)
                    return new ReadDecision(
                        declared.InstanceApp
                            ? new GitHubReadIdentity(GitHubReadIdentityKind.InstanceAppInstallation)
                            : declared.TokenKey is not null
                                ? new GitHubReadIdentity(GitHubReadIdentityKind.SourceToken,
                                    TokenKey: GitSourceCredentials.ConfigurationKey(declared.TokenKey))
                                : new GitHubReadIdentity(GitHubReadIdentityKind.SourceInstallation,
                                    InstallationOwner: declared.InstallationOwner),
                        null, sources, declared);
                return appTokens is { IsConfigured: true }
                    ? new ReadDecision(new GitHubReadIdentity(GitHubReadIdentityKind.AppInstallation), null, null, null)
                    : new ReadDecision(new GitHubReadIdentity(GitHubReadIdentityKind.None), null, null, null);
            });
        });

    /// <summary>
    /// Which identity a GitHub READ of <paramref name="repositoryUrl"/> by <paramref name="userId"/>
    /// authenticates as — by name, never a token. Naming the App installation reads (and, when none is cached, makes) the same cached mint the read uses. The same decision
    /// the import, update and branch check take (<see cref="ResolveAuth"/>); the GitSync activities
    /// write it on their log so an operator can read WHO read the repository (an App installation,
    /// not a personal access token).
    ///
    /// <para>The instance's App installation is named from the installation its token was MINTED
    /// for (<see cref="GitHubAppTokenService.GetInstallation"/>, the same cached mint the read uses),
    /// never from configuration: with no <c>GitHub:App:InstallationId</c> and no installation on the
    /// configured owner, the mint falls back to the first installation, and naming the configured
    /// owner would attribute the read to an account that did not perform it.</para>
    /// </summary>
    public IObservable<GitHubReadIdentity> ReadIdentityFor(string userId, string? repositoryUrl) =>
        DecideRead(userId, repositoryUrl).SelectMany(d =>
            d.Identity.Kind == GitHubReadIdentityKind.AppInstallation && appTokens is not null
                ? appTokens.GetInstallation().Select(installation => d.Identity with
                {
                    InstallationId = installation.Id,
                    InstallationOwner = installation.Account,
                })
                : Observable.Return(d.Identity));

    /// <summary>
    /// The loaded package modules (<see cref="ILoadedPackageModules"/>), or an empty reading on a
    /// mesh that registers no module host — and on one whose reading FAULTS, said at Warning: an
    /// import must not stop because the module host could not be read, and an empty reading judges
    /// nothing, which is exactly the behaviour before the dependency rule existed.
    ///
    /// <para>A dependency of <paramref name="requirements"/> with no loaded module is added at the version
    /// its package root declares on this mesh (<see cref="LoadedPackageModule.ContentOnly"/>;
    /// MeshWeaver#9390). A root read that faults or stays silent is treated like the module reading: said
    /// at Warning, and that dependency is not judged. The load of a NodeType judges it again.</para>
    /// </summary>
    /// <param name="requirements">The requirements the caller is about to judge.</param>
    private IObservable<ImmutableDictionary<string, LoadedPackageModule>> LoadedPackageModulesNow(
        IEnumerable<string> requirements)
        => hub.ServiceProvider.GetService<ILoadedPackageModules>() is { } loaded
            ? loaded.Read().Take(1)
                .DefaultIfEmpty(ImmutableDictionary<string, LoadedPackageModule>.Empty)
                .SelectMany(modules => WithContentOnly(modules, requirements))
                .Catch((Exception exception) =>
                {
                    logger?.LogWarning(exception,
                        "[ModuleSync] the loaded package modules could not be read — this import judges "
                        + "no dependency floor (MeshWeaver#6067)");
                    return Observable.Return(ImmutableDictionary<string, LoadedPackageModule>.Empty);
                })
            : Observable.Return(ImmutableDictionary<string, LoadedPackageModule>.Empty);

    private IObservable<ImmutableDictionary<string, LoadedPackageModule>> WithContentOnly(
        ImmutableDictionary<string, LoadedPackageModule> modules, IEnumerable<string> requirements)
    {
        var unloaded = requirements
            .Select(PackageRequirement.DependencyId)
            .Where(id => id.Length > 0
                         && !modules.Keys.Any(k => string.Equals(k, id, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToImmutableList();
        return unloaded.IsEmpty
            ? Observable.Return(modules)
            : ContentPackageVersions.Read(hub, unloaded, ContentReadBudget, (dependency, exception) =>
                    logger?.LogWarning(exception,
                        "[ModuleSync] the package root of {Dependency} could not be read — requirements on "
                        + "it are not judged here (MeshWeaver#9390)", dependency))
                .Select(versions => modules.AddRange(versions.Select(v => KeyValuePair.Create(
                    v.Key, new LoadedPackageModule("", v.Value) { ContentOnly = true }))));
    }

    /// <summary>The bound on reading one dependency's package root: an indexed read that answers at once, so
    /// it expires only on a resolution that went silent.</summary>
    private static readonly TimeSpan ContentReadBudget = TimeSpan.FromSeconds(30);

    private string? RunningPlatform
        => hub.ServiceProvider.GetService<INewerPlatformReading>() is { } reading
            ? reading.RunningPlatform
            : PrebuiltAdoptionPolicy.RunningPlatformVersion;

    /// <summary>
    /// A platform NEWER than the running one that this instance knows is available
    /// (<see cref="INewerPlatformReading"/>), or null — on a mesh that registers no reading, and on one
    /// whose reading FAULTS, said at Warning: an import must not stop because the self-update state
    /// could not be read, and null holds nothing, which is exactly the behaviour before the
    /// unverified-floor rule existed. The reading bounds its own reads.
    /// </summary>
    private IObservable<string?> NewerPlatformNow()
        => hub.ServiceProvider.GetService<INewerPlatformReading>() is { } reading
            ? reading.NewerPlatform(hub).Take(1)
                .DefaultIfEmpty(null)
                .Catch((Exception exception) =>
                {
                    logger?.LogWarning(exception,
                        "[ModuleSync] whether a newer platform is available could not be read — this import "
                        + "holds no module on an unverified floor");
                    return Observable.Return<string?>(null);
                })
            : Observable.Return<string?>(null);

    private IObservable<(StaticRepoImportResult Result, string CommitSha, BundleHoldDecision Hold, ImmutableList<ModuleSyncOutcome> Modules)> FetchAndImport(
        string repoUrl, string commitish, string? subdirectory, string token, string spaceId,
        SyncIgnore ignore, Action<string, LogLevel>? progress = null, ImportConflictPolicy? policy = null,
        string? baseSha = null, IReadOnlyDictionary<string, string>? heldModuleVersions = null,
        bool previouslyRetired = false, Func<string, IObservable<Unit>>? beforeWrite = null)
    {
        return repoClient.Fetch(repoUrl, commitish, subdirectory, token)
            .SelectMany(fetched => NewerPlatformNow()
                .Select(newer => (Snapshot: fetched, NewerPlatform: newer)))
            .SelectMany(read =>
        {
            var snapshot = read.Snapshot;
            // 🚨 A CONFIGURED SUBDIRECTORY THAT MATCHES NOTHING IS A CONFIGURATION ERROR, NOT AN
            // EMPTY REPO (issue #1326). The tree filter compares the configured prefix against repo
            // paths with StringComparison.Ordinal — correct, because git paths ARE case-sensitive —
            // so a casing/typo mismatch yields ZERO files, and an empty snapshot flows on as "the
            // repo carries nothing": every existing node becomes absent-from-the-source and, under
            // the default FullReplace, the import MIRRORS THE WHOLE SPACE AWAY. Refuse loudly and
            // name the subdirectory instead. Only guarded when a subdirectory is configured — a
            // genuinely empty repo (no subdirectory) is a legitimate first-sync state.
            if (snapshot.Files.Count == 0 && !string.IsNullOrWhiteSpace(subdirectory))
            {
                // 🚨 …UNLESS GIT SAYS THE FOLDER WAS DELETED (Doc/Architecture/SourceRetirement). An
                // empty listing is ALSO what a renamed or removed package produces, and refusing it
                // forever left every node the package had imported live — DeepSign's menu entries sat
                // beside their Signature replacements on both production meshes for weeks. The two are
                // told apart by the last commit this source IMPORTED: if the folder had files there
                // and has none now, git deleted it — a retirement, not a typo. A typo has no files at
                // either commit, so it is still refused.
                return SourceRetiredSince(repoUrl, baseSha, snapshot, subdirectory, token, previouslyRetired)
                    .SelectMany(retired => retired
                        ? Begin(beforeWrite, snapshot.CommitSha)
                            .SelectMany(_ => RetireDeletedSource(spaceId, snapshot.CommitSha, subdirectory, progress))
                        : RefuseEmptySnapshot(repoUrl, snapshot, subdirectory, spaceId, progress));
            }
            // 🚨 #6067 follow-up — what this process RUNS for each package the tree requires, read once
            // per import, so a package whose declared dependency floor is not met is declined below
            // instead of having its sources compiled against that build.
            var readings = ModuleSyncDecision.Read(snapshot.Files, snapshot.ListingIsComplete);
            return LoadedPackageModulesNow(readings.SelectMany(r => r.Requires))
                .SelectMany(loaded => ImportSnapshot(repoUrl, snapshot, readings, loaded, read.NewerPlatform,
                    subdirectory, token, spaceId, ignore, progress, policy, baseSha, heldModuleVersions,
                    beforeWrite));
        });
    }

    private static IObservable<Unit> Begin(Func<string, IObservable<Unit>>? beforeWrite, string commitSha)
        => beforeWrite?.Invoke(commitSha) ?? Observable.Return(Unit.Default);

    /// <summary>
    /// Whether the configured subdirectory, empty at <paramref name="snapshot"/>, was DELETED in the
    /// repository rather than never there. True when the source already recorded the retirement
    /// under this configuration, or when the folder HAD files at the last commit this source
    /// imported (<paramref name="baseSha"/>) — a typo has none at either commit. False — refuse —
    /// whenever that cannot be shown: no base (a first import), an incomplete listing at either
    /// commit, or a read that faults. Every unknown answers "refuse", the direction that deletes
    /// nothing.
    /// </summary>
    private IObservable<bool> SourceRetiredSince(
        string repoUrl, string? baseSha, RepoSnapshot snapshot, string subdirectory, string token,
        bool previouslyRetired)
    {
        if (!snapshot.ListingIsComplete)
            return Observable.Return(false);
        if (previouslyRetired)
            return Observable.Return(true);
        if (string.IsNullOrEmpty(baseSha)
            || string.Equals(baseSha, snapshot.CommitSha, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(false);
        // A READ of the folder at the base commit, not a diff: compare may answer null when the
        // diff is unavailable or incomplete. A fetch at a sha is what every sync already does;
        // this one runs only on the rare empty-subdirectory path.
        return repoClient.Fetch(repoUrl, baseSha, subdirectory, token)
            .Take(1)
            .Select(atBase => atBase.ListingIsComplete && atBase.Files.Count > 0)
            .DefaultIfEmpty(false)
            .Catch((Exception exception) =>
            {
                logger?.LogWarning(exception,
                    "[GitSync] could not read '{Subdirectory}' at the last imported commit {Base} in {Repo} — "
                    + "the empty subdirectory at {Head} is refused rather than read as a deletion.",
                    subdirectory, Short(baseSha), repoUrl, Short(snapshot.CommitSha));
                return Observable.Return(false);
            });
    }

    /// <summary>
    /// Retires what a deleted source folder imported (<see cref="StaticRepoImporter.RetireSource"/>)
    /// and answers it in the import's own shape, so the caller records it like any other conclusion.
    /// </summary>
    private IObservable<(StaticRepoImportResult Result, string CommitSha, BundleHoldDecision Hold, ImmutableList<ModuleSyncOutcome> Modules)> RetireDeletedSource(
        string spaceId, string commitSha, string subdirectory, Action<string, LogLevel>? progress)
    {
        var folder = subdirectory.Trim().Trim('/');
        logger?.LogWarning(
            "[GitSync] {Space}: the repository no longer carries '{Subdirectory}' at {Sha} — retiring the "
            + "nodes this source imported.", spaceId, folder, Short(commitSha));
        return StaticRepoImporter.RetireSource(hub, spaceId, $"{spaceId} source retired at {Short(commitSha)}", logger)
            .Do(result => progress?.Invoke(
                PartitionListNote(result) ?? $"The repository no longer carries '{folder}' at {Short(commitSha)}: retired "
                + $"{result.PrunedPaths.Count} node(s) this source had imported"
                + (result.HeldNodeTypePaths.Count > 0
                    ? $", holding {result.HeldNodeTypePaths.Count} NodeType(s) that still have instances."
                    : "."),
                LogLevel.Information))
            .Select(result => (result, commitSha, BundleHoldDecision.Nothing, ImmutableList<ModuleSyncOutcome>.Empty));
    }

    /// <summary>The refusal of an empty snapshot under a configured subdirectory (#1326, #4499).</summary>
    private IObservable<(StaticRepoImportResult Result, string CommitSha, BundleHoldDecision Hold, ImmutableList<ModuleSyncOutcome> Modules)> RefuseEmptySnapshot(
        string repoUrl, RepoSnapshot snapshot, string subdirectory, string spaceId,
        Action<string, LogLevel>? progress)
    {
        var message =
            $"No files found under subdirectory '{subdirectory.Trim().Trim('/')}' at "
            + $"{Short(snapshot.CommitSha)} in {repoUrl}. Refusing to import an empty snapshot — "
            + "it would prune the whole Space. Check the subdirectory (including its exact "
            + "capitalisation — git paths are case-sensitive) on the sync source.";
        logger?.LogWarning("[GitSync] {Space}: {Message}", spaceId, message);
        progress?.Invoke(message, LogLevel.Error);
        // 🚨 TYPED so the caller can RECORD this conclusion without matching on the message
        // text (#4499). It derives from InvalidOperationException, so anything that already
        // catches that keeps behaving exactly as before.
        return Observable.Throw<(StaticRepoImportResult, string, BundleHoldDecision, ImmutableList<ModuleSyncOutcome>)>(
            new SyncSubdirectoryEmptyException(message)
            {
                // The commit the listing was READ at, and whether that listing was whole —
                // together what makes the recorded refusal a final verdict (#4499).
                CommitSha = snapshot.CommitSha,
                ListingIsComplete = snapshot.ListingIsComplete,
            });
    }

    /// <summary>Imports a fetched, non-empty (or subdirectory-less) snapshot — the ordinary path.</summary>
    private IObservable<(StaticRepoImportResult Result, string CommitSha, BundleHoldDecision Hold, ImmutableList<ModuleSyncOutcome> Modules)> ImportSnapshot(
        string repoUrl, RepoSnapshot snapshot, ImmutableList<ModuleReading> readings,
        ImmutableDictionary<string, LoadedPackageModule> loaded,
        string? newerPlatform, string? subdirectory, string token, string spaceId, SyncIgnore ignore,
        Action<string, LogLevel>? progress, ImportConflictPolicy? policy, string? baseSha,
        IReadOnlyDictionary<string, string>? heldModuleVersions, Func<string, IObservable<Unit>>? beforeWrite)
    {
        // 🚨 EVERY MODULE SYNCS, JUDGED ALONE BY ITS MANIFEST HASH (policy
        // module-sync-per-manifest-hash; Doc/Architecture/ModuleSyncPerManifestHash). This
        // replaces the whole-Space hold the sealed-publication gate used to take BEFORE the
        // fetch: an unchanged module writes nothing, a changed one syncs, and a module declaring
        // a platform floor above the running one is the ONE decline — its paths are neither
        // written nor pruned, and no sibling waits for it. A tree with no manifest.lock states no
        // module and imports exactly as before.
        // 🚨 …and a floor nobody stamped for THESE sources is no floor on an instance that is
        // behind (ModuleSyncDecision.HoldUnverifiedFloors — memex.systemorph.com 2026-10-09).
        var running = RunningPlatform;
        var modules = ModuleSyncDecision.Judge(
            readings, heldModuleVersions, running, newerPlatform, loaded,
            reconcile: policy is { Force: true } or { Reconcile: true });
        // 🚨 MeshWeaver#8020 — every decline carries the condition it waits for, stamped with the
        // SAME function the unattended triggers ask (ModuleSyncDecision.DeclineCondition), so a
        // re-attempt under an unchanged condition is skipped rather than re-fetched every pass.
        modules = modules
            .Select(m => m.Outcome == ModuleSyncOutcomeKind.Declined
                ? m with { DeclinedUnder = ModuleSyncDecision.DeclineCondition(m, running, newerPlatform, loaded) }
                : m)
            .ToImmutableList();
        var notWritten = modules
            .Where(m => m.Outcome is ModuleSyncOutcomeKind.Unchanged or ModuleSyncOutcomeKind.Declined)
            .ToList();
        var declined = modules.Where(m => m.Outcome == ModuleSyncOutcomeKind.Declined).ToList();
        foreach (var decline in declined)
            logger?.LogWarning("[ModuleSync] {Space}: {Reason}", spaceId, decline.Reason);
        // Two declines, two remedies (#6111 review): a platform floor above the running
        // platform waits for a roll; an unmet `requires` waits for its dependency to load.
        // A third: a floor not stamped for these sources waits for the stamp or the roll, and
        // declares nothing false, so it is named apart (with its platforms as data, not prose).
        var declinedNames = declined
            .Where(m => m.UnmetRequirement is null && !m.FloorUnverified)
            .Select(m => $"{m.Module} (≥ {m.Floor})")
            .ToImmutableList();
        var unverifiedFloorNames = declined
            .Where(m => m.FloorUnverified)
            .Select(m => m.Module)
            .ToImmutableList();
        var unmetRequirementNames = declined
            .Where(m => m.UnmetRequirement is not null)
            .Select(m => $"{m.Module} (requires {m.UnmetRequirement})")
            .ToImmutableList();
        // Nothing of this tree is written when every file sits under a module that is unchanged
        // or declined — the whole import is a no-op, and says which.
        if (notWritten.Count > 0
            && snapshot.Files.All(f => notWritten.Any(m => IsAtOrUnder(f.Path, m.Root))))
        {
            logger?.LogInformation(
                "[ModuleSync] {Space}: nothing written at {Sha} — {Modules}", spaceId,
                Short(snapshot.CommitSha), string.Join("; ", notWritten.Select(m => m.Reason)));
            var noop = new StaticRepoImportResult(spaceId,
                "manifest:" + string.Join(",", notWritten.Select(m => $"{m.Module}={m.IncomingVersion}")),
                NoOpOutcome(declinedNames.Count + unverifiedFloorNames.Count, unmetRequirementNames.Count))
            {
                DeclinedModules = declinedNames,
                UnmetRequirementModules = unmetRequirementNames,
                UnverifiedFloorModules = unverifiedFloorNames,
                UnverifiedFloorAvailablePlatform = unverifiedFloorNames.IsEmpty ? null : newerPlatform,
            };
            return Observable.Return((noop, snapshot.CommitSha, BundleHoldDecision.Nothing, modules));
        }
        // Only the modules that are not written are held; a module rooted at the Space root
        // always takes the no-op arm above (it covers every file), so every root here is a
        // real folder.
        var moduleHeld = new SyncIgnore(Array.Empty<string>())
            .WithHeldPaths(notWritten.Select(m => m.Root).Where(r => r.Length > 0));
        var importIgnore = ignore.WithHeldPaths(notWritten.Select(m => m.Root).Where(r => r.Length > 0));
        // Git-diff scope: when we know the last SUCCESSFULLY-synced commit (a routine
        // webhook/update — not a force, not a first import), ask GitHub what changed between it
        // and the head and import ONLY those nodes. A null answer (no base, force, force-push,
        // truncated, or a compare error) falls back to a full import — never a silent
        // under-import. This is what stops a routine push from re-materialising the whole
        // partition and storming the live compiler (the memex-cloud outage loop, 2026-07-23).
        var readmePolicy = ReadmeFilePolicy.From(snapshot);
        // Reconciliation measures drift in the live mesh, not changes between Git commits.
        // B..B is empty even when another import replaced the live nodes with A.
        var diff = string.IsNullOrEmpty(baseSha) || policy?.Force == true || policy?.Reconcile == true
            ? Observable.Return<IReadOnlyList<string>?>(null)
            : repoClient.GetChangedPaths(repoUrl, baseSha!, snapshot.CommitSha, subdirectory, token);
        return diff.SelectMany(changedFiles =>
            ParseSnapshot(snapshot, spaceId, importIgnore, readmePolicy, progress).SelectMany(parsed =>
                // 🚨 ADOPT, THEN SYNC, PER NODETYPE (MeshWeaver#3845 hole 4). The seal got this
                // tree onto the commit this instance's bundles were baked from — a REPOSITORY
                // fact. Whether one NodeType's sources may move is a per-TYPE fact, and a
                // publication can be sealed, at the right commit, under the right identity, and
                // still not carry the bundle a given type needs. So an adopted type whose compile
                // input would move onto a fingerprint no bundle for this identity records is HELD:
                // its sources are neither written nor pruned, and the rest of the Space imports.
                // See Doc/Architecture/AdoptThenSyncPerNodeType.
                BundleKeyedHoldReading.Decide(hub, spaceId, parsed.Children, logger)
                    .SelectMany(hold =>
                    {
                        // A module's own node can live BESIDE its folder (`Hosting.json` for
                        // `Hosting/`), which the file-level ignore does not reach — so parsed
                        // nodes are filtered by node path through the same matcher.
                        var children = parsed.Children
                            .Where(n => !hold.HoldsNode(spaceId, n.Path)
                                        && !moduleHeld.IsIgnored(RelativeTo(spaceId, n.Path)))
                            .ToList();
                        // 🚨 The ignore rules travel WITH the source (issue #1326): the importer's prune
                        // needs them to tell "the repo dropped this node" from "this node never syncs".
                        // The HELD paths ride the same way — a held node is absent from `children`
                        // above, and without telling the prune it would read that absence as a
                        // deletion and remove the very sources this hold exists to keep.
                        // 🚨 So does the fetch's COMPLETENESS verdict (issue #3589): a truncated GitHub
                        // tree arrives as HTTP 200 with a partial file list, and the prune's inference
                        // ("absent from the source ⇒ deleted from the source") is unsound on one. The
                        // import still upserts everything it did read — only the deletion half is
                        // withheld, because a stale extra is recoverable and a silent delete is not.
                        var source = new InMemoryStaticRepoSource(
                            spaceId, children, parsed.Root, parsed.ContentSyncs,
                            importIgnore.WithHeldPaths(hold.HeldPaths),
                            listingIsComplete: snapshot.ListingIsComplete,
                            ownsReadme: readmePolicy.IsPackage);
                        var changedNodePaths = ChangedNodePaths(changedFiles, spaceId);
                        if (changedNodePaths is not null)
                            logger?.LogInformation(
                                "[GitSync] {Space}: git-diff {Base}..{Head} → {Count} changed node(s) — "
                                + "importing only those (full partition left untouched).",
                                spaceId, Short(baseSha), Short(snapshot.CommitSha), changedNodePaths.Count);
                        foreach (var abstained in hold.Abstained)
                            logger?.LogInformation(
                                "[BundleHold] {Space}: not judged — {Reason}", spaceId, abstained);
                        // 🚨 NOT through `progress` (review on #4595): that sink persists the
                        // sentence as English with no catalog key, and the held types are already
                        // named on the activity by the KEYED line every import path logs at the
                        // end (`LogImportOutcome` → `BundleHeldLine`, en + de). Two writers of
                        // one fact, one of them untranslatable, is the #3236 shape.
                        return Begin(beforeWrite, snapshot.CommitSha)
                            .SelectMany(_ => StaticRepoImporter.ImportSource(
                                hub, source, logger, policy, changedNodePaths))
                            // The held types travel ON the result, so the one activity line every
                            // import path logs can name them and the baseline decision below can
                            // see them without a second channel.
                            .Select(result => (
                                result with
                                {
                                    BundleHeldNodeTypePaths = [.. hold.Held.Select(h => h.Path)],
                                    DeclinedModules = declinedNames,
                                    UnmetRequirementModules = unmetRequirementNames,
                                    UnverifiedFloorModules = unverifiedFloorNames,
                                    UnverifiedFloorAvailablePlatform =
                                        unverifiedFloorNames.IsEmpty ? null : newerPlatform,
                                },
                                snapshot.CommitSha,
                                Hold: hold,
                                Modules: modules));
                    })));
    }

    /// <summary>
    /// Maps the <c>git diff</c>'s subdirectory-relative changed FILE paths to the set of changed
    /// NODE paths (the importer's <c>changedNodePaths</c> scope), via <see cref="NodeFileMapper"/> —
    /// the canonical inverse of the export path mapping. <see langword="null"/> in → null out (diff
    /// unknown → full import). Content-collection assets (<c>{node}/content/**</c>) are excluded:
    /// they sync through a separate, unscoped path, so they never need to gate a node upsert.
    /// </summary>
    private static IReadOnlySet<string>? ChangedNodePaths(IReadOnlyList<string>? changedFiles, string spaceId)
    {
        if (changedFiles is null) return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in changedFiles)
        {
            if (string.IsNullOrWhiteSpace(rel) || ContentAssetMapper.IsContentPath(rel))
                continue;
            var (id, ns) = NodeFileMapper.FromRelativePath(rel);
            if (string.IsNullOrEmpty(id))
                continue;
            set.Add(ns.Length == 0 ? $"{spaceId}/{id}" : $"{spaceId}/{ns}/{id}");
        }
        return set;
    }

    private static string Short(string? sha) =>
        string.IsNullOrEmpty(sha) ? "(none)" : sha.Length <= 8 ? sha : sha[..8];

    /// <summary>Whether a Space-relative path is <paramref name="root"/> or beneath it; every path
    /// is under the empty root (a Space that IS the module).</summary>
    private static bool IsAtOrUnder(string relativePath, string root)
        => root.Length == 0
           || string.Equals(relativePath, root, StringComparison.OrdinalIgnoreCase)
           || (relativePath.Length > root.Length + 1
               && relativePath[root.Length] == '/'
               && relativePath.StartsWith(root, StringComparison.OrdinalIgnoreCase));

    /// <summary>A node's absolute path relative to its Space, the shape <see cref="SyncIgnore"/>
    /// matches; a path outside the Space is returned whole.</summary>
    private static string RelativeTo(string spaceId, string? nodePath)
        => nodePath is { Length: > 0 } path && path.StartsWith(spaceId + "/", StringComparison.OrdinalIgnoreCase)
            ? path[(spaceId.Length + 1)..]
            : nodePath ?? "";

    private IObservable<(MeshNode? Root, IReadOnlyList<MeshNode> Children, IReadOnlyList<StaticContentSync> ContentSyncs)> ParseSnapshot(
        RepoSnapshot snapshot, string spaceId, SyncIgnore ignore, ReadmeFilePolicy readmePolicy,
        Action<string, LogLevel>? progress = null)
    {
        if (snapshot.Files.Count == 0)
            return Observable.Return(((MeshNode?)null, (IReadOnlyList<MeshNode>)Array.Empty<MeshNode>(),
                (IReadOnlyList<StaticContentSync>)Array.Empty<StaticContentSync>()));

        // Apply the Space's ignore rules on import too — a repo that carries ignored paths (e.g.
        // Release/ bookkeeping from an older export) must not re-create those nodes NOR re-sync their
        // content. Then split off the git-committed content-collection assets ({node}/content/**):
        // their raw bytes are mirrored into the owning node's content collection (never parsed as a
        // node), so committed course videos/posters land and stop getting wiped. Everything else flows
        // to node parsing as before.
        var kept = snapshot.Files.Where(f => !ignore.IsIgnored(f.Path)).ToArray();
        // Cheap path-only precheck first (no byte materialization for the common node file), then
        // classify only the content paths — f.Bytes is realized ONLY for an actual content asset.
        var classified = kept
            .Select(f => (File: f, Asset: ContentAssetMapper.IsContentPath(f.Path)
                ? ContentAssetMapper.TryClassify(f.Path, () => f.Bytes)
                : null))
            .ToArray();
        var contentSyncs = ContentAssetMapper.ToContentSyncs(
            spaceId, classified.Where(c => c.Asset is not null).Select(c => c.Asset!));

        var nodeFiles = classified.Where(c => c.Asset is null).Select(c => c.File).ToArray();
        var parse = Observable.Defer(() => nodeFiles
            .Select(file => ParseFile(file, spaceId, readmePolicy.IsDeclaredNode)
                .Select(parsed => (parsed.Node, parsed.IsRoot, parsed.Problem, File: file)))
            .MergeBounded(8)
            .ToList());

        return parse
            // A refusal may rest on a build of the content type this process has not caught up with:
            // read the files once more when a newer one could be registered (#10438).
            .SelectMany(list => RegisterPublishedTypesOf([.. list.Where(x => x.Problem is not null).Select(x => x.File)])
                .SelectMany(replaced => replaced ? parse : Observable.Return(list)))
            .Select(list =>
            {
                // 🚨 ONE write for every parse problem, not one per failing file. Each progress call
                // is a stream.Update that re-serialises the whole activity node, so per-file reporting
                // over n failures is O(n²) — and these parses run concurrently under Merge(8), so the
                // writes raced on a single node too. Every failing path is still named, so the audit
                // trail is unchanged; it simply arrives as one entry.
                var problems = list.Where(x => x.Problem is not null).Select(x => x.Problem!).ToArray();
                if (problems.Length > 0)
                {
                    var message =
                        $"{problems.Length} file(s) could not be parsed; refusing the snapshot without "
                        + $"writing nodes or acknowledging its commit:{Environment.NewLine}"
                        + string.Join(Environment.NewLine, problems);
                    progress?.Invoke(
                        message,
                        LogLevel.Error);
                    throw new SyncSnapshotParseException(message, snapshot.CommitSha);
                }

                var parsedNodes = list.Where(x => x.Node is not null).ToArray();
                var root = parsedNodes.FirstOrDefault(x => x.IsRoot).Node;
                var children = parsedNodes.Where(x => !x.IsRoot).Select(x => x.Node!).ToList();
                return (root, (IReadOnlyList<MeshNode>)children, contentSyncs);
            });
    }

    /// <summary>
    /// Registers the PUBLISHED build of every content type the refused files name, where this process
    /// still holds an older one, and answers whether any was replaced. An older build does not know
    /// the members a newer one added, so without this the outcome of an import depended on whether an
    /// instance of the type happened to be active on the process that ran it (#10438).
    /// </summary>
    private IObservable<bool> RegisterPublishedTypesOf(IReadOnlyCollection<RepoFile> refused)
    {
        var registration = hub.ServiceProvider.GetService<ContentTypeOnDemandRegistration>();
        if (registration is null || refused.Count == 0)
            return Observable.Return(false);
        return refused
            .Select(file => DeclaredNodeType(file.Content))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(nodeType => registration.EnsurePublishedBuild(hub, nodeType))
            .Concat()
            .ToList()
            .Select(outcomes => outcomes.Any(o => o.Status is ContentTypeRegistrationStatus.Registered));
    }

    /// <summary>The <c>nodeType</c> a JSON node file declares, or null. Only JSON files carry content
    /// that is read against its type; every other format is refused for reasons no build changes.</summary>
    private static string? DeclaredNodeType(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var member in document.RootElement.EnumerateObject())
                if (string.Equals(member.Name, nameof(MeshNode.NodeType), StringComparison.OrdinalIgnoreCase)
                    && member.Value.ValueKind == JsonValueKind.String
                    && member.Value.GetString() is { Length: > 0 } nodeType)
                    return nodeType;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses one repo file into a node. A parse PROBLEM is RETURNED, never written straight to the
    /// activity: <see cref="ParseSnapshot"/> collects every problem and reports them in ONE write.
    ///
    /// <para>🚨 Why it is returned rather than logged here. Each <c>progress</c> call is a
    /// <c>stream.Update</c> on the activity node, and every such write re-serialises that node's whole
    /// content to compute its patch — so a line per failing file over n failures costs O(n²) CPU and
    /// allocation. These parses also run under <c>.Merge(8)</c>, so the per-file writes were
    /// concurrent on one node as well as quadratic. Same defect class as #1341 / #1172.</para>
    /// </summary>
    internal IObservable<(MeshNode? Node, bool IsRoot, string? Problem)> ParseFile(
        RepoFile file, string spaceId, bool readmeIsNode = false)
    {
        // A generated repository README is display-only; a package manifest can instead declare
        // this same file as a real node. Honor that declaration on the Git sync update lane too.
        if (!readmeIsNode && string.Equals(file.Path, "README.md", StringComparison.OrdinalIgnoreCase))
            return Observable.Return(((MeshNode?)null, false, (string?)null));

        var ext = System.IO.Path.GetExtension(file.Path);
        // file.Content is already an in-memory string — the parse is pure CPU, no pool.
        // A file whose parser(s) all THREW is a malformed or incompatible node file. Refuse the
        // entire snapshot before writing any nodes, and name the failure on the activity and sync
        // config. Files with no registered parser (.yml, .py, …) stay silent — repos
        // legitimately carry non-node files.
        // The relative path handed to the parser must carry the SPACE prefix for CHILD nodes:
        // the parser derives the node path from it and bakes it into the content's
        // PrerenderedHtml as the base for RELATIVE markdown links (LinkUrlCleanupExtension).
        // Parsing with the bare in-repo path prerendered "../.." on
        // {space}/TDD/Exercise/X against "TDD/Exercise/X" — every relative link in the
        // stored prerender lost the partition segment (core #582). The id/namespace the
        // parser derives from the prefixed path are overridden by the rebase below either
        // way, so only the prerender base changes. The root index keeps the bare path (its
        // namespace is the space itself; prefixing would double it).
        var isRoot = NodeFileMapper.IsRootIndex(file.Path);
        var parseRelativePath = isRoot ? file.Path : $"{spaceId}/{file.Path}";
        string? problem = null;
        var parsed = strictImportParsers.TryParse(ext, file.Path, file.Content, parseRelativePath, (path, ex) =>
        {
            logger?.LogWarning(ex, "Failed to parse {Path} — GitSync snapshot refused.", path);
            // #6638 — the refusal names the FILE and the FIELD (a member MeshNode no longer has),
            // so the fix — removing it from the file — is readable from the sync node alone.
            problem = UnmappedNodeMembers.DescribeRefusal(path, file.Content, ex, strictImportOptions);
        });
        if (parsed is null) return Observable.Return(((MeshNode?)null, false, problem));
        // A Skill/Agent file that reached only the catch-all markdown parser was NOT parsed: refuse the
        // snapshot (same loud path as any unparseable file) rather than store MarkdownContent.
        if (ParserBoundNodeTypes.Describe(file.Path, parsed) is { } unparsedProblem)
        {
            logger?.LogError("GitSync snapshot refused: {Problem}", unparsedProblem);
            return Observable.Return(((MeshNode?)null, false, (string?)unparsedProblem));
        }
        // #3474 — the repo→mesh half of the NodeType content ownership rule, at the seam where a
        // repo file becomes a node: the file's MESH-OWNED compile bookkeeping never enters the
        // mesh. An UPDATE keeps the live node's values regardless (PreserveLiveOperational); a
        // CREATE has no live node, and until this line a first import wrote the file's verdict
        // verbatim as the type's initial live state — a repo whose files predate the export strip
        // (SerializeAll → StripOperational) is exactly the case the export side cannot reach.
        // 🚨 This line also covers the STATIC-REPO path: ParseSnapshot builds the nodes an
        // InMemoryStaticRepoSource serves (the serveFromPartition partitions — Agent, Model,
        // Harness, Skill) by mapping every file through THIS method. Split the two and that path
        // silently regains the file's verdict, with no test near it.
        parsed = NodeTypeOperationalContent.WithoutOperational(parsed, hub.JsonSerializerOptions);
        if (isRoot)
        {
            var root = parsed with
            {
                Id = spaceId,
                Namespace = "",
                MainNode = spaceId,
                NodeType = string.IsNullOrEmpty(parsed.NodeType) ? SpaceNodeType : parsed.NodeType,
            };
            return Observable.Return(((MeshNode?)root, true, problem));
        }
        var (id, ns) = NodeFileMapper.FromRelativePath(file.Path);
        var rebasedNs = string.IsNullOrEmpty(ns) ? spaceId : $"{spaceId}/{ns}";
        var node = parsed with { Id = id, Namespace = rebasedNs, MainNode = $"{rebasedNs}/{id}" };
        return Observable.Return(((MeshNode?)node, false, problem));
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  Config read / write
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Live config stream for GUI display — the <b>synced</b> <c>GetQuery</c> (Replay/RefCount,
    /// re-emits on change), the same pattern <c>ModelProviderService</c> uses for its per-user
    /// satellite nodes. A point <c>GetMeshNodeStream</c> read is NOT used here: the config lives at
    /// the hidden <c>{space}/_GitSync</c> satellite path, whose per-node hub does not serve the
    /// single-node reducer reliably (it timed out → "not configured"). Emits the config or null.
    /// </summary>
    public IObservable<GitHubSyncConfig?> WatchConfig(string spacePath, string? sourceId = null) =>
        WatchConfigNode(spacePath, sourceId).Select(Extract<GitHubSyncConfig>);

    /// <summary>Live <see cref="MeshNode"/> stream for one sync-source config node of the Space
    /// (or null when absent) — the synced <c>GetQuery</c>. The GUI editor binds to this node by
    /// path via <c>GetMeshNodeStream</c>; this stream is for service-side reads/displays.</summary>
    public IObservable<MeshNode?> WatchConfigNode(string spacePath, string? sourceId = null)
    {
        var path = ConfigPath(spacePath, sourceId);
        return hub.GetWorkspace()
            .GetQuery($"gitsync-cfg:{path}", $"path:{path} select:path,id,name,nodeType,content")
            .Select(nodes => nodes?.FirstOrDefault(n => string.Equals(n.Path, path, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Live stream of ALL of the Space's sync-source config nodes: the primary
    /// (<c>{space}/_GitSync</c>, when present) followed by every additional source
    /// (<c>{space}/_GitSync/{sourceId}</c>), ordered by source id. Re-emits when a source is
    /// added, removed, or edited — the synced <c>GetQuery</c> over the <c>_GitSync</c>
    /// namespace, combined with the primary's own stream.
    /// </summary>
    public IObservable<IReadOnlyList<MeshNode>> WatchConfigNodes(string spacePath)
    {
        var primaryPath = ConfigPath(spacePath);
        var children = hub.GetWorkspace()
            .GetQuery($"gitsync-cfgs:{spacePath}", $"namespace:{primaryPath} nodeType:{ConfigNodeType} select:path,id,namespace,name,nodeType,content")
            .Select(nodes => (nodes ?? [])
                .Where(n => string.Equals(n.Namespace, primaryPath, StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                .ToList());
        return WatchConfigNode(spacePath).CombineLatest(children, (primary, extra) =>
        {
            var all = new List<MeshNode>();
            if (primary is not null) all.Add(primary);
            all.AddRange(extra);
            return (IReadOnlyList<MeshNode>)all;
        });
    }

    /// <summary>
    /// Adds a sync source to the Space: creates the <c>{space}/_GitSync/{sourceId}</c>
    /// config node (with defaults) named <paramref name="name"/>, where the id is the
    /// sanitized name. Create-on-absent — adding a source whose id already exists returns
    /// the existing node untouched. Configure the repo/branch/direction afterwards through
    /// the standard node editor bound to the returned node's path.
    /// </summary>
    public IObservable<MeshNode> AddSyncSource(string spacePath, string name)
    {
        var sourceId = SanitizeSourceId(name);
        if (string.IsNullOrEmpty(sourceId))
            return Observable.Throw<MeshNode>(new ArgumentException(
                "The sync-source name must contain at least one letter or digit.", nameof(name)));
        return EnsureConfigNode(spacePath, sourceId, name);
    }

    /// <summary>
    /// Removes an ADDITIONAL sync source (<c>{space}/_GitSync/{sourceId}</c>). The primary
    /// source node is never removed this way — clear its repository URL instead.
    /// </summary>
    public IObservable<bool> RemoveSyncSource(string spacePath, string sourceId)
    {
        if (string.IsNullOrEmpty(sourceId))
            return Observable.Throw<bool>(new ArgumentException(
                "The primary sync source cannot be removed — clear its repository URL instead.",
                nameof(sourceId)));
        return meshService.DeleteNode(ConfigPath(spacePath, sourceId));
    }

    /// <summary>Sanitizes a display name into a node id: letters/digits/dash/underscore only.</summary>
    private static string SanitizeSourceId(string name) =>
        new string(name.Trim()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray()).Trim('-');

    /// <summary>
    /// Create-on-absent the Space's <c>_GitSync</c> config node (with defaults) so the standard
    /// node editor has a node to bind to. Existing node untouched. 🚨 Create-on-absent reads
    /// existence via the keyed <c>GetQuery</c> (empty-on-absent) and seeds through the
    /// node-lifecycle <c>CreateNode</c> — NEVER a point <c>GetMeshNodeStream(path).Update</c> on an
    /// absent path (that NotFound-storms). Mirrors <c>AiSettingsNodeType.EnsureExists</c>.
    /// Returns the existing or newly-created node.
    /// </summary>
    public IObservable<MeshNode> EnsureConfigNode(string spacePath, string? sourceId = null, string? name = null)
    {
        // Capture identity synchronously BEFORE the async WatchConfigNode hop (same reason as
        // UpdateConfig). meshService.CreateNode captures the AccessContext at its CALL — which here
        // happens inside the SelectMany continuation, where the AsyncLocal has been dropped, so the
        // Create is denied; the Catch below then degrades that denial into a 30s wait for a node that
        // never lands (the GitSync EnsureConfigNode / Editing_a_field CI timeout). Re-assert the
        // captured context on the create's subscribe so CreateNode's own capture picks it up.
        // The deployment's allow-list answers BEFORE the create: the create's Catch below reads a
        // rejection as a lost race and waits for a node that, here, can never be written.
        if (policy.PartitionRefusal(spacePath) is { } policyRefusal)
            return Observable.Throw<MeshNode>(policyRefusal.ToException());
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var ctx = accessService?.Context ?? accessService?.CircuitContext;
        return WatchConfigNode(spacePath, sourceId).Take(1).SelectMany(existing =>
        {
            if (existing is not null) return Observable.Return(existing);
            // Primary source: {space}/_GitSync. Additional source: {space}/_GitSync/{sourceId}.
            var node = string.IsNullOrEmpty(sourceId)
                ? new MeshNode(ConfigId, spacePath)
                : new MeshNode(sourceId, ConfigPath(spacePath));
            node = node with
            {
                NodeType = ConfigNodeType,
                Name = name ?? (string.IsNullOrEmpty(sourceId) ? "GitHub Sync" : sourceId),
                State = MeshNodeState.Active,
                MainNode = spacePath,
                Content = new GitHubSyncConfig(),
            };
            // CreateNode is create-only (rejects an existing node) — if a concurrent caller won the
            // race, fall back to reading the now-present node rather than surfacing the conflict.
            var create = accessService is null || ctx is null
                ? meshService.CreateNode(node)
                : Observable.Using(() => accessService.SwitchAccessContext(ctx), _ => meshService.CreateNode(node));
            return create
                .Catch<MeshNode, Exception>(_ => WatchConfigNode(spacePath, sourceId).Where(n => n is not null).Select(n => n!).Take(1));
        });
    }

    /// <summary>One-shot config read for actions (Sync / Re-import). The synced query's first
    /// emission already reflects a committed write (the GUI auto-saves the repo URL on edit, so by
    /// Sync time the config is present).
    ///
    /// <para>🚨 Answers the config AS THIS INSTANCE SYNCS IT (<see cref="GitSyncLine.Effective"/>): its
    /// branch is the one this instance's platform line reads, so every import, export, branch check and
    /// pull request a caller starts from here reads that line's branch (policy
    /// <c>major-lines-run-separately</c>). A config WRITE never starts from this —
    /// <see cref="UpdateConfig"/> reads the stored node — so the stored branch is never rewritten.</para>
    /// </summary>
    public IObservable<GitHubSyncConfig?> ReadConfig(string spacePath, string? sourceId = null)
        => WatchConfig(spacePath, sourceId).Take(1).Select(c => GitSyncLine.Effective(hub.ServiceProvider, c));

    /// <summary>Persists the repository settings (preserving the recorded last-sync state).</summary>
    public IObservable<MeshNode> SaveConfig(
        string spacePath, string? repositoryUrl, string branch, string? subdirectory,
        bool createBranchIfMissing, bool createRepoIfMissing,
        SyncDirection direction = SyncDirection.Bidirectional, string? sourceId = null,
        bool twoWay = false)
        => UpdateConfig(spacePath, c => c with
        {
            RepositoryUrl = string.IsNullOrWhiteSpace(repositoryUrl) ? null : repositoryUrl.Trim(),
            Branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch.Trim(),
            Subdirectory = string.IsNullOrWhiteSpace(subdirectory) ? null : subdirectory.Trim().Trim('/'),
            CreateBranchIfMissing = createBranchIfMissing,
            CreateRepoIfMissing = createRepoIfMissing,
            Direction = direction,
            TwoWay = twoWay,
        }, sourceId);

    /// <summary>Read-modify-write a config field (current value from the synced query; null when absent).</summary>
    private IObservable<MeshNode> UpdateConfig(
        string spacePath, Func<GitHubSyncConfig, GitHubSyncConfig> update, string? sourceId = null)
    {
        // 🚨 Capture the caller's identity SYNCHRONOUSLY, here on the calling thread, BEFORE the
        // ReadConfig hop. ReadConfig's SelectMany continuation can run on a pool thread where the
        // AsyncLocal AccessContext has been dropped, so WriteConfig's CreateOrUpdateNodeRequest would
        // post under a null/system identity and RLS denies Create on {space}/_GitSync. It passes
        // locally only because ReadConfig completes synchronously when the config node is absent (the
        // continuation stays on the caller thread); under CI load ReadConfig emits async and the
        // context is lost — the GitSync-suite flake ("Access denied: Create permission required for
        // '{space}/_GitSync'", + the dependent waits that then time out). Thread it explicitly to the
        // write's post via WithAccessContext so it never depends on the AsyncLocal surviving the hop.
        if (policy.PartitionRefusal(spacePath) is { } policyRefusal)
            return Observable.Throw<MeshNode>(policyRefusal.ToException());
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var ctx = accessService?.Context ?? accessService?.CircuitContext;
        // The STORED config, never ReadConfig's line-resolved one: a settings save must not persist
        // the branch this instance's line happens to read in place of the one the source declares.
        return WatchConfig(spacePath, sourceId).Take(1).SelectMany(current =>
            WriteConfig(spacePath, ctx, update(current ?? new GitHubSyncConfig()), sourceId));
    }

    /// <summary>The <see cref="GitHubSyncConfig.LastSyncOutcome"/> an EXPORT records. Imports record
    /// the importer's own outcome literal; the export path has no such tally, so it states its own.
    /// A wire value, never display text — the settings tab localizes it for the viewer.</summary>
    internal const string CommittedOutcome = "Committed";

    /// <summary>
    /// 🚨 <b>The ONE write path for every last-sync field</b> (issue #3581). Merges the recency pair
    /// — <see cref="GitHubSyncConfig.LastSyncAttemptAt"/> (always <c>now</c>) and
    /// <see cref="GitHubSyncConfig.LastSyncOutcome"/> — plus, when the caller says the outcome earns
    /// them, <see cref="GitHubSyncConfig.LastSyncCommitSha"/> and the
    /// <see cref="GitHubSyncConfig.LastSyncedAt"/> conflict horizon, atop the latest node content via
    /// <c>GetMeshNodeStream(path).Update</c> (read-modify-write). Touching only these fields means a
    /// concurrent GUI edit of the repository fields is never clobbered, and re-writing an unchanged
    /// value costs nothing: the write travels as an RFC 7396 merge patch of what actually changed.
    ///
    /// <para>🚨 <b>The clocks are separate ON PURPOSE and must stay so.</b> Folding the horizon
    /// into the recency stamp is the one change that must never be made — it would advance the
    /// horizon on exactly the outcomes that suppress it (a fingerprint-matched no-op, an import that
    /// preserved server-newer nodes, one that landed nothing), moving it past pending uncommitted
    /// server changes, disarming the two-way protection and letting a later push prune them
    /// (#675 / #677 / #2229 item C). What #3581 asked for was one write PATH; what it must never
    /// become is one FIELD. This is that path: the decision is stated once here instead of being
    /// re-derived at each call site.</para>
    /// </summary>
    /// <param name="spacePath">The Space whose sync source is being recorded.</param>
    /// <param name="outcome">The importer's outcome literal, or <see cref="CommittedOutcome"/>.</param>
    /// <param name="seenCommitSha">The commit the mesh has genuinely reached, or <c>null</c> to keep
    /// the recorded one — a partial or failed import must not move the diff base past nodes that
    /// never landed.</param>
    /// <param name="advanceHorizon">Whether this outcome RECONCILED mesh and repo.</param>
    /// <param name="sourceId">The sync source (null = the primary).</param>
    /// <param name="note">The hold reason / finding to state on the config, or null to clear it.</param>
    /// <param name="attemptedCommitSha">The commit an IMPORT attempt actually read, or <c>null</c>
    /// to CLEAR the attempt pair — which every non-import conclusion does, because an export moves
    /// the conflict horizon (so an earlier verdict at that commit is stale) and a hold means no
    /// attempt ran at all (#3945).</param>
    /// <param name="attemptWasFinal">Whether that attempt's verdict is final at that commit
    /// (<see cref="StaticRepoImportResult.VerdictIsFinal"/>). Meaningless without
    /// <paramref name="attemptedCommitSha"/>, and written in the same patch as it.</param>
    /// <param name="attemptedConfig">The configuration the attempt READ UNDER — the one it was
    /// dispatched with, never the one current at write time: an edit made while the import ran must
    /// not be recorded as already judged (#4499). Meaningless without
    /// <paramref name="attemptedCommitSha"/>.</param>
    private IObservable<MeshNode> RecordSyncResult(
        string spacePath, string outcome, string? seenCommitSha, bool advanceHorizon,
        string? sourceId = null, string? note = null,
        string? attemptedCommitSha = null, bool attemptWasFinal = false,
        GitHubSyncConfig? attemptedConfig = null,
        string? attemptDeclinedUnder = null,
        string? attemptListGap = null,
        ImmutableList<BundleHeldNodeType>? bundleHeld = null,
        ImmutableList<ModuleSyncOutcome>? modules = null,
        ImmutableDictionary<string, string>? moduleVersions = null,
        string? contentCommitSha = null)
    {
        var now = DateTimeOffset.UtcNow;
        return hub.GetWorkspace().GetMeshNodeStream(ConfigPath(spacePath, sourceId)).Update(node =>
        {
            var cur = Extract<GitHubSyncConfig>(node) ?? new GitHubSyncConfig();
            return node with
            {
                Content = cur with
                {
                    LastSyncAttemptAt = now,
                    LastSyncOutcome = outcome,
                    LastSyncCommitSha = seenCommitSha ?? cur.LastSyncCommitSha,
                    LastContentCommitSha = ContentCommitAfter(
                        cur.LastContentCommitSha, outcome, seenCommitSha, attemptedCommitSha, contentCommitSha),
                    LastSyncedAt = advanceHorizon ? now : cur.LastSyncedAt,
                    // A record from before the field: kept while its last attempt still shows it.
                    LastWriteCommitSha = LastWriteOf(cur),
                    // 🚨 #8953 — the Ignore set a LANDED import applied (a commit the mesh now holds,
                    // read under that set), so the next import reconciles only when it changes again.
                    LastImportedIgnoreFingerprint = seenCommitSha is { Length: > 0 } && attemptedConfig is not null
                        ? IgnoreFingerprint(attemptedConfig)
                        : cur.LastImportedIgnoreFingerprint,
                    // A hold's reason, or cleared by an attempt that ran: the note describes the
                    // LAST attempt only, never an older one.
                    LastSyncNote = note,
                    // 🚨 #3945 — ALWAYS written, never merged with what was already there. Unlike
                    // the baseline above (`?? cur.…`, a HIGH-WATER MARK that only ever advances)
                    // this pair describes the LAST ATTEMPT, so an older value surviving a conclusion
                    // that set none would licence a skip for an attempt that never happened. The
                    // RFC 7396 diff a cross-hub `stream.Update` ships emits a key present in the
                    // stored node and absent from the new content as `null` — an RFC 7396 REMOVE —
                    // so passing null here genuinely clears the stored value.
                    LastAttemptedCommitSha = attemptedCommitSha,
                    // Never true on its own: the flag is only ever read beside the sha, and a true
                    // with no sha would be a licence attached to no commit.
                    LastAttemptWasFinal = attemptedCommitSha is { Length: > 0 } && attemptWasFinal,
                    // 🚨 #4499 — the scope of that verdict, cleared with the pair: a fingerprint
                    // attached to no attempt would describe nothing.
                    LastAttemptedConfigFingerprint =
                        attemptedCommitSha is { Length: > 0 } && attemptedConfig is not null
                            ? SourceFingerprint(attemptedConfig)
                            : null,
                    // 🚨 MeshWeaver#8020 — what a decline-only verdict waits for, cleared with the
                    // pair: a condition attached to no attempt would licence a skip of nothing.
                    LastAttemptDeclinedUnder = attemptedCommitSha is { Length: > 0 } ? attemptDeclinedUnder : null,
                    LastAttemptListGap = attemptedCommitSha is { Length: > 0 } ? attemptListGap : null,
                    // 🚨 #3845 hole 4 — the NodeTypes whose sources this attempt held back, with the
                    // fingerprint each waits for. Written on EVERY conclusion like the attempt pair
                    // above (null clears it), because it describes the LAST attempt: a stale entry
                    // would make the seal reconciler re-fetch for a hold that no longer exists, and a
                    // missing one would leave a hold nothing asks about.
                    BundleHeldNodeTypes = bundleHeld is { IsEmpty: false } held ? held : null,
                    // Policy module-sync-per-manifest-hash — the LAST attempt's per-module outcomes
                    // (null clears them: a conclusion that judged no module describes none), and
                    // the hashes the Space holds, which only an import that landed moves.
                    ModuleOutcomes = modules is { IsEmpty: false } judged ? judged : null,
                    // null keeps what the Space holds (nothing landed); an empty map CLEARS it.
                    ModuleVersions = moduleVersions is null
                        ? cur.ModuleVersions
                        : moduleVersions.IsEmpty ? null : moduleVersions,
                },
            };
        });
    }

    /// <summary>
    /// The <see cref="GitHubSyncConfig.LastContentCommitSha"/> a conclusion leaves behind (#9390). Pure.
    /// An advanced baseline names the content itself (null); an import that held only retirements names
    /// its own commit; a conclusion that wrote nothing — no attempt ran, or the attempt was a no-op —
    /// keeps what was recorded; any other attempt clears it, because no single commit describes the mesh.
    /// </summary>
    /// <param name="current">What the config records now.</param>
    /// <param name="outcome">The conclusion's outcome literal.</param>
    /// <param name="seenCommitSha">The baseline this conclusion advances to, or null.</param>
    /// <param name="attemptedCommitSha">The commit an import attempted, or null when none ran.</param>
    /// <param name="contentCommitSha">The commit an import that held only retirements landed, or null.</param>
    internal static string? ContentCommitAfter(
        string? current, string outcome, string? seenCommitSha, string? attemptedCommitSha, string? contentCommitSha)
        => seenCommitSha is { Length: > 0 } ? null
            : contentCommitSha is { Length: > 0 } ? contentCommitSha
            : attemptedCommitSha is null or "" || string.Equals(outcome, "Skipped", StringComparison.OrdinalIgnoreCase)
              || outcome is DeclinedOutcome or RequirementUnmetOutcome
                ? current
                : null;

    /// <summary>The outcome literal recorded when a source is held back from a commit (by the
    /// sealed-publication gate, or the reconciler) rather than attempted.</summary>
    public const string HeldOutcome = "Held";

    /// <summary>
    /// The outcome literal recorded when an import wrote NOTHING because every module of the tree
    /// declares a platform floor above the running platform (policy
    /// <c>module-sync-per-manifest-hash</c>). Per module, never per Space: a Space whose tree carries
    /// other modules imports them and records their outcome, with the declined ones named in
    /// <see cref="GitHubSyncConfig.ModuleOutcomes"/>.
    /// </summary>
    public const string DeclinedOutcome = "Declined";

    /// <summary>
    /// The outcome literal recorded when an import wrote NOTHING and every module it declined was
    /// held on an unmet <c>requires</c> — a LOADED dependency below the stated range (an absent
    /// dependency is not judged; that module syncs) — rather than
    /// on a platform floor. Its remedy is loading a satisfying dependency, never rolling the
    /// platform, so it is never recorded as <see cref="DeclinedOutcome"/>.
    /// </summary>
    public const string RequirementUnmetOutcome = "RequirementUnmet";

    /// <summary>
    /// The outcome of an import that wrote nothing: <see cref="DeclinedOutcome"/> when any module
    /// was declined on its platform floor, <see cref="RequirementUnmetOutcome"/> when every decline
    /// was an unmet requirement, otherwise <c>Skipped</c> (everything unchanged). Pure.
    /// </summary>
    /// <param name="floorDeclines">Modules declined on a platform floor.</param>
    /// <param name="requirementDeclines">Modules held on an unmet requirement.</param>
    internal static string NoOpOutcome(int floorDeclines, int requirementDeclines)
        => floorDeclines > 0 ? DeclinedOutcome
            : requirementDeclines > 0 ? RequirementUnmetOutcome
            : "Skipped";

    /// <summary>
    /// The <see cref="GitHubSyncConfig.LastSyncNote"/> sentence for the modules an import declined —
    /// each with its declared floor and the running platform — or null when none was. Pure.
    /// </summary>
    /// <param name="modules">The import's per-module outcomes.</param>
    internal static string? ModuleDeclinedNote(IReadOnlyList<ModuleSyncOutcome>? modules)
        => modules?.Where(m => m.Outcome == ModuleSyncOutcomeKind.Declined).ToList() is { Count: > 0 } declined
            ? $"{declined.Count} module(s) not written: "
              + string.Join("; ", declined.Select(m => m.Reason))
              + ". Every other module of this Space synced."
            : null;

    /// <summary>
    /// States this import's per-module outcomes on <c>/health</c> (<see cref="SealedSyncCensus"/>)
    /// — a declined module is the one per-module fact an operator must be able to find without
    /// opening the Space. Best-effort: a mesh without the census records nothing.
    /// </summary>
    private void RecordModuleCensus(string spacePath, ImmutableList<ModuleSyncOutcome> modules)
    {
        if (hub.ServiceProvider.GetService<SealedSyncCensus>() is not { } census)
            return;
        var now = DateTimeOffset.UtcNow;
        // The Space's WHOLE module set is replaced (review on #5701): a module the tree no longer
        // carries — or every module, when the tree states none — leaves the census with it, so a
        // decline cannot outlive the module it was about.
        census.RecordSpaceModules(spacePath, [.. modules.Select(m => new ModuleOutcomeReading(
            spacePath, m.Module, m.Outcome, m.IncomingVersion, m.Reason, now))]);
    }

    /// <summary>
    /// A source that REFUSED to import — the fetch succeeded and the import was declined, so the
    /// Space is not merely behind, it is not being synced at all and will not recover on its own.
    ///
    /// <para>🚨 Distinct from <see cref="HeldOutcome"/>, which is a source waiting for a seal it
    /// will eventually get. A refusal is a CONFIGURATION fault: re-reading the same commit under the
    /// same configuration re-derives it identically, so it is recorded as a FINAL verdict and the
    /// unattended triggers stop re-attempting it (<see cref="HasFinalVerdictAt"/>) until the source
    /// is edited or the repository produces a new commit (#4499 — measured at ~32 refusals/hour
    /// across two Spaces on memex.systemorph.com, each a full fetch at one unchanged sealed commit,
    /// for an unbounded duration, with nothing but a log line to show for it).</para>
    /// </summary>
    public const string RefusedOutcome = "Refused";

    /// <summary>
    /// A source whose subdirectory the repository DELETED — proven from git, not inferred from an
    /// empty listing — and whose imported nodes were therefore retired
    /// (<see cref="StaticRepoImporter.RetireSource"/>; <c>Doc/Architecture/SourceRetirement</c>).
    /// The same word as <see cref="StaticRepoImporter.RetiredOutcome"/>, which the import result
    /// carries and this records.
    /// </summary>
    public const string RetiredOutcome = StaticRepoImporter.RetiredOutcome;

    /// <summary>
    /// Whether <paramref name="config"/> recorded a retirement under the configuration it carries
    /// NOW — so a corrected or re-pointed subdirectory is judged afresh instead of inheriting it.
    /// Pure.
    /// </summary>
    /// <param name="config">The source configuration.</param>
    internal static bool IsRetiredUnderCurrentConfig(GitHubSyncConfig config)
        => string.Equals(config.LastSyncOutcome, RetiredOutcome, StringComparison.Ordinal)
           && string.Equals(config.LastAttemptedConfigFingerprint, SourceFingerprint(config), StringComparison.Ordinal);

    /// <summary>
    /// The <see cref="GitHubSyncConfig.LastSyncNote"/> a retirement earns: what went and what is
    /// left for a person to decide. <c>null</c> for every other outcome. Pure.
    /// </summary>
    /// <param name="result">The import's outcome.</param>
    internal static string? RetiredNote(StaticRepoImportResult result)
        => !string.Equals(result.Outcome, RetiredOutcome, StringComparison.Ordinal) || result.PartitionListGap is not null
            ? null
            : $"The repository no longer carries this source's folder: {result.PrunedPaths.Count} node(s) "
              + "it had imported were retired on this pass. The partition root and this sync source remain — "
              + "if the package is gone for good, remove it through the Store's governed removal "
              + "(Provision → Remove); if the folder returns, the next sync imports it again.";

    /// <summary>
    /// Records that this source was HELD from advancing, and why — onto the config, so the reason
    /// is visible where the outcome is (2026-09-08: a source held for hours showed only
    /// <c>Skipped</c>). Moves nothing else: not the commit, not the horizon. Cold.
    ///
    /// <para>🚨 It also CLEARS the attempt pair (#3945), by leaving it at its default. A hold means
    /// no import ran, and a seal that has not arrived yet is the archetype of a condition that
    /// clears without the commit moving — so a hold must never leave a "final at this commit"
    /// licence standing for the delivery that follows it.</para>
    /// </summary>
    public IObservable<MeshNode> RecordHold(string spacePath, string? sourceId, string reason)
        => RecordSyncResult(spacePath, HeldOutcome, seenCommitSha: null, advanceHorizon: false,
            sourceId, note: reason);

    /// <summary>Writes the FULL config (no read) — used by <see cref="SaveConfig"/> (a programmatic
    /// / test API). The GUI does NOT use this: it edits the node through the standard
    /// <c>MeshNodeContentEditorControl</c> which binds directly to the node stream.</summary>
    private IObservable<MeshNode> WriteConfig(
        string spacePath, AccessContext? ctx, GitHubSyncConfig config, string? sourceId = null)
    {
        var node = (string.IsNullOrEmpty(sourceId)
            ? new MeshNode(ConfigId, spacePath)
            : new MeshNode(sourceId, ConfigPath(spacePath))) with
        {
            NodeType = ConfigNodeType,
            Name = string.IsNullOrEmpty(sourceId) ? "GitHub Sync" : sourceId,
            State = MeshNodeState.Active,
            MainNode = spacePath,
            Content = config,
        };
        // Carry the caller's identity (captured in UpdateConfig before the async ReadConfig hop) on
        // the create — otherwise RLS denies Create on {space}/_GitSync when the AsyncLocal is gone.
        // Off-router issuing (NodeOperationIssuingHub): the DI root mesh hub must be neither end
        // of the exchange, nor execute the target-less request (ROUTER_TRAFFIC).
        return hub.NodeOperationIssuingHub().Observe<CreateOrUpdateNodeResponse>(
                new CreateOrUpdateNodeRequest(node),
                o => ctx is null ? o : o.WithAccessContext(ctx))
            .FirstAsync()
            .Select(d => d.Message)
            .SelectMany(resp => resp.Success
                ? Observable.Return(resp.Node!)
                : Observable.Throw<MeshNode>(new InvalidOperationException(
                    $"Failed to save GitHub sync config: {resp.Error}")));
    }

    // ContentAs (tolerant): typed → as-is, degraded JsonElement → recovered, otherwise
    // null and LOGGED LOUD. Replaces a bare `catch { return null; }` that silently
    // no-op'd GitHub sync on a degraded config node.
    private T? Extract<T>(MeshNode? node) where T : class
        => node.ContentAs<T>(hub.JsonSerializerOptions, logger);
}

/// <summary>
/// A sync source whose configured subdirectory matches NOTHING in the named repository at the
/// commit being synced. The fetch succeeded; the import is declined because an empty snapshot
/// under <c>FullReplace</c> would mirror the whole Space away (#1326).
///
/// <para>🚨 It exists as a TYPE so the conclusion can be RECORDED on the sync config without
/// matching on message text (#4499). Derived from <see cref="InvalidOperationException"/>, which
/// is what this path threw before, so every existing catch behaves identically.</para>
///
/// <para>This is a CONFIGURATION fault, not a transient: it repeats identically on every pass and
/// clears only when someone edits the source. That is precisely why it has to be visible on the
/// node — a retry will never fix it, and a log line is not a state.</para>
/// </summary>
public sealed class SyncSubdirectoryEmptyException(string message) : InvalidOperationException(message)
{
    /// <summary>The commit whose listing matched nothing — the commit the refusal is a verdict
    /// about. Null only when the thrower did not know it.</summary>
    public string? CommitSha { get; init; }

    /// <summary>Whether that listing was the repository's COMPLETE tree at <see cref="CommitSha"/>
    /// (<see cref="RepoSnapshot.ListingIsComplete"/>). Only a complete listing makes "nothing under
    /// this subdirectory" a verdict that re-reading cannot change.</summary>
    public bool ListingIsComplete { get; init; }
}
