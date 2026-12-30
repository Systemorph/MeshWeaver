using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.Plugin.Packaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// 🚨 <b>A package's sync source FOLLOWS its publication</b> — the automatic half of what a manual
/// <c>Store/Provision</c> of an already-present package does to its <c>{partition}/_GitSync</c>
/// (<c>SystemInstall.WireSync</c> → <c>ReconcileSyncContent</c> rewrites <c>repositoryUrl</c> and
/// <c>subdirectory</c>, keeps everything else). Doc: <c>Doc/Architecture/SyncSourceFollowsPublication</c>.
///
/// <para><b>The defect.</b> Crm moved from its own repository (since archived) into the plugins
/// repository, and the registry publishes it from there. On the company instance <c>Crm/_GitSync</c>
/// still named the archived repository, so the partition counted as SYNC-OWNED
/// (<see cref="PartitionContentOwnership"/>): the unattended update lane held every newer Crm
/// ("the installer is NOT the owner of Crm's content"), the sync never delivered one (nothing is
/// published from an archived repository again), Crm stayed at 4.2, and TimeTracking 4.9 —
/// <c>requires Crm@^4.3.0</c> — could not load. Nothing moved the sync until a person provisioned.</para>
///
/// <para><b>The rule</b> — the update lane re-points <c>{partition}/_GitSync</c> from R1 to R2 when ALL
/// of these hold, and leaves it exactly as it is otherwise:</para>
/// <list type="number">
///   <item>the registry serves the package with a hosted repository R2 (<see cref="PackageManifest.RepositoryUrl"/>);</item>
///   <item>the partition's primary <c>_GitSync</c> IMPORTS (not export-only) from a repository R1 ≠ R2;</item>
///   <item>the registry's listing names R1 for NO package — a repository the registry also lists
///     (a fork it serves, or the same repository at another folder) is a source somebody chose
///     deliberately, and is never touched;</item>
///   <item>R1 is demonstrably the package's FORMER publication: the install record says the
///     package was installed from R1, or GitHub reports R1 archived. A custom source with neither
///     is unrelated to the move and is left alone.</item>
/// </list>
/// <para>Only on a pass whose record is set to update automatically: a package an administrator
/// keeps on Notify or pinned is not moved behind their back — it says what a provision would do.</para>
///
/// <para><b>The write</b> is the provision's: as System, the typed config, <c>repositoryUrl</c> and
/// <c>subdirectory</c> set to the publication's, every other field kept — except the two commit
/// baselines, which name commits of R1 and mean nothing in R2, so the next import is a first import
/// at the commit sealed for R2. Idempotent: re-decided inside the write against the CURRENT config,
/// and once it names R2 the rule's step 2 no longer holds. The next sealed import of R2 lands the
/// package, and the update lane then adopts it (<see cref="PartitionContentOwnership.SyncDelivered"/>).</para>
/// </summary>
public static class SyncSourceFollowsPublication
{
    /// <summary>What the rule decided.</summary>
    public enum Outcome
    {
        /// <summary>Nothing to decide: no publication repository, or no importing GitHub sync source.</summary>
        NotApplicable,

        /// <summary>The sync source already imports the publication's repository and folder.</summary>
        AlreadyFollows,

        /// <summary>The sync source names a repository the registry lists — a deliberate choice; left alone.</summary>
        LeftListedSource,

        /// <summary>The sync source names a repository with no evidence it ever published this package; left alone.</summary>
        LeftUnrelatedSource,

        /// <summary>The sync source's repository url could not be identified as <c>owner/repo</c>; left alone.</summary>
        LeftUnidentifiedSource,

        /// <summary>A two-way sync source (it commits server-side edits back): never moved unattended.</summary>
        LeftTwoWaySource,

        /// <summary>The sync source follows a publication that moved: re-point it.</summary>
        Repoint,
    }

    /// <summary>The decision, with the sentence a log line quotes and, for a re-point, the target.</summary>
    /// <param name="Outcome">What was decided.</param>
    /// <param name="Reason">Log copy — always populated.</param>
    /// <param name="RepositoryUrl">The repository to sync from (re-point only).</param>
    /// <param name="Subdirectory">The folder within it (re-point only).</param>
    public sealed record Decision(Outcome Outcome, string Reason, string? RepositoryUrl = null, string? Subdirectory = null)
    {
        /// <summary>True only for <see cref="Outcome.Repoint"/>.</summary>
        public bool Repoints => Outcome == Outcome.Repoint;
    }

    /// <summary>The <c>owner/repo</c> identity of a url or slug, lowercased, folder-free; empty when unparseable.</summary>
    /// <param name="repositoryUrl">A url or slug.</param>
    public static string RepositoryOf(string? repositoryUrl) => TrackedRepositories.Normalize(repositoryUrl);

    /// <summary>The repositories a registry listing names, as <see cref="RepositoryOf"/> identities. Pure.</summary>
    /// <param name="listing">Every package the registry serves this pass.</param>
    public static IReadOnlySet<string> ListedRepositories(IEnumerable<PackageManifest> listing) =>
        listing
            .Select(p => RepositoryOf(p.RepositoryUrl))
            .Where(r => r.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The rule, pure — every arm drivable without a mesh.
    /// </summary>
    /// <param name="candidate">The package as the registry serves it now.</param>
    /// <param name="record">The install record, or null.</param>
    /// <param name="sync">The partition's primary sync config, or null when there is none.</param>
    /// <param name="listedRepositories">Every repository the registry's listing names (<see cref="ListedRepositories"/>).</param>
    /// <param name="syncRepositoryArchived">Whether GitHub reports R1 archived: null = not asked or unknown.</param>
    public static Decision Decide(
        PackageManifest candidate,
        PackageManifest? record,
        GitHubSyncConfig? sync,
        IReadOnlySet<string> listedRepositories,
        bool? syncRepositoryArchived)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(listedRepositories);
        var published = RepositoryOf(candidate.RepositoryUrl);
        if (published.Length == 0)
            return new Decision(Outcome.NotApplicable,
                $"the registry names no repository for '{candidate.Id}', so there is no publication to follow");
        if (sync is null || string.IsNullOrWhiteSpace(sync.RepositoryUrl) || sync.Direction == SyncDirection.ExportOnly)
            return new Decision(Outcome.NotApplicable,
                $"'{candidate.Id}' has no importing GitHub sync source");

        var folder = string.IsNullOrWhiteSpace(candidate.SourceFolder) ? candidate.Id : candidate.SourceFolder!.Trim().Trim('/');
        var syncing = RepositoryOf(sync.RepositoryUrl);
        var syncingTree = TrackedRepositories.Normalize(sync.RepositoryUrl, sync.Subdirectory);
        var publishedTree = TrackedRepositories.Normalize(candidate.RepositoryUrl, folder);
        if (string.Equals(syncingTree, publishedTree, StringComparison.OrdinalIgnoreCase))
            return new Decision(Outcome.AlreadyFollows,
                $"'{candidate.Id}' already syncs from {publishedTree}, where the registry publishes it");

        if (syncing.Length == 0)
            return new Decision(Outcome.LeftUnidentifiedSource,
                $"'{candidate.Id}' syncs from '{sync.RepositoryUrl}', which could not be identified as an "
                + $"owner/repo repository — left alone; a Store/Provision of '{candidate.Id}' moves it to {publishedTree}");

        // 🚨 A TWO-WAY source carries server-side edits back to its repository. Moving it unattended
        // would point that write-back at the publication's repository, as System — a person decides
        // that (a provision), never this lane.
        if (sync.TwoWay)
            return new Decision(Outcome.LeftTwoWaySource,
                $"'{candidate.Id}' syncs two-way from {syncingTree}; a two-way source is never moved "
                + $"unattended — a Store/Provision of '{candidate.Id}' moves it to {publishedTree}");

        // 🚨 Step 3 before step 4: a repository the registry lists is a live publication somebody
        // chose, whatever else is true of it — including the publication's own repository at
        // another folder. Never moved.
        if (listedRepositories.Contains(syncing))
            return new Decision(Outcome.LeftListedSource,
                $"'{candidate.Id}' syncs from {syncingTree}, "
                + $"which the registry also lists — a deliberately chosen source, left alone although the "
                + $"registry publishes the package from {publishedTree}");

        var installedFrom = RepositoryOf(record?.RepositoryUrl);
        var recordNamesIt = string.Equals(installedFrom, syncing, StringComparison.OrdinalIgnoreCase);
        var archived = syncRepositoryArchived == true;
        if (!recordNamesIt && !archived)
            return new Decision(Outcome.LeftUnrelatedSource,
                $"'{candidate.Id}' syncs from {syncingTree}, which the registry does not list and which "
                + "nothing shows to be this package's former publication (the install record names "
                + $"{(installedFrom.Length == 0 ? "no repository" : installedFrom)}, and GitHub "
                + $"{(syncRepositoryArchived is null ? "could not say whether it is archived" : "reports it live")}) "
                + $"— left alone; a Store/Provision of '{candidate.Id}' moves it to {publishedTree}");

        var evidence = recordNamesIt && archived
            ? $"the install record names {syncing} and GitHub reports it archived"
            : recordNamesIt
                ? $"the install record says '{candidate.Id}' was installed from {syncing}"
                : $"GitHub reports {syncing} archived";
        return new Decision(Outcome.Repoint,
            $"'{candidate.Id}' syncs from {syncingTree}, which the registry no longer lists, and {evidence}; "
            + $"the registry publishes it from {publishedTree}",
            candidate.RepositoryUrl!.Trim(), folder);
    }

    /// <summary>
    /// The config after a re-point (pure): the provision's write — repository and folder set, every
    /// other field kept, the two commit baselines (commits of the OLD repository) cleared.
    /// </summary>
    /// <param name="current">The config as it stands.</param>
    /// <param name="decision">A <see cref="Outcome.Repoint"/> decision.</param>
    public static GitHubSyncConfig Repointed(GitHubSyncConfig current, Decision decision)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(decision);
        if (!decision.Repoints)
            return current;
        return current with
        {
            RepositoryUrl = decision.RepositoryUrl,
            Subdirectory = decision.Subdirectory,
            LastSyncCommitSha = null,
            LastContentCommitSha = null,
            LastWriteCommitSha = null,
            LastAttemptedCommitSha = null,
        };
    }

    /// <summary>
    /// The reactive half, run by the update lane on a SYNC-OWNED package before it holds it. Reads
    /// the partition's primary <c>_GitSync</c> as System, decides, asks GitHub whether R1 is
    /// archived only when that is the one missing piece of evidence, and on a re-point writes the
    /// config as System and says so at Warning. Cold; emits the decision once; never faults (a
    /// failure is said and answers <see cref="Outcome.NotApplicable"/>, so the lane holds as before).
    /// </summary>
    /// <param name="hub">The calling hub.</param>
    /// <param name="candidate">The package as the registry serves it.</param>
    /// <param name="record">Its install record.</param>
    /// <param name="listedRepositories">Every repository the registry's WHOLE listing names — or null
    /// on a pass that reads only part of it (one watched repository's listing): rule 3 cannot be
    /// established there, so such a pass never re-points.</param>
    /// <param name="logger">Diagnostics.</param>
    public static IObservable<Decision> Reconcile(
        IMessageHub hub,
        PackageManifest candidate,
        PackageManifest record,
        IReadOnlySet<string>? listedRepositories,
        ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(hub);
        if (listedRepositories is null)
            return Observable.Return(new Decision(Outcome.NotApplicable,
                "this pass reads one repository's listing, not the registry's whole listing"));
        var access = hub.ServiceProvider.GetRequiredService<AccessService>();
        var partition = PackageInstaller.TargetPartitionOf(candidate.Id, candidate);
        var configPath = GitHubSyncService.ConfigPath(partition);
        return Observable.Defer(() =>
                ReadConfig(hub, access, configPath)
                    .SelectMany(read =>
                    {
                        var first = Decide(candidate, record, read.Config, listedRepositories, null);
                        // Ask GitHub only when "is it archived" is the ONE thing standing between the
                        // sync source and a re-point — never for a source that is already decided.
                        if (first.Outcome != Outcome.LeftUnrelatedSource
                            || hub.ServiceProvider.GetService<GitHubRepoIdentityResolver>() is not { } resolver)
                            return Observable.Return((Decision: first, Archived: (bool?)null));
                        return resolver.IsArchived(read.Config!.RepositoryUrl!, read.CreatedBy)
                            .Take(1)
                            .DefaultIfEmpty(null)
                            // Bounded: an unanswered GitHub read is "unknown", which re-points nothing.
                            .Timeout(ReadBudget, Observable.Return<bool?>(null))
                            .Select(archived => (Decision: Decide(candidate, record, read.Config, listedRepositories, archived), Archived: archived));
                    })
                    .SelectMany(x => x.Decision.Repoints
                        ? Repoint(hub, access, configPath, candidate, record, listedRepositories, x.Decision, x.Archived, logger)
                        : Said(x.Decision, candidate, logger)))
            .Take(1)
            .DefaultIfEmpty(new Decision(Outcome.NotApplicable, "the sync source could not be read"))
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "[SyncFollowsPublication] {Id}: whether {Config} follows the publication could not be "
                    + "decided; it is left as it is this pass.", candidate.Id, configPath);
                return Observable.Return(new Decision(Outcome.NotApplicable, ex.Message));
            });
    }

    /// <summary>The bound on each read this check makes (the config, GitHub's archived flag). The
    /// update lane runs on a cold pod at boot too; a stalled read must cost this, never the pass.</summary>
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(15);

    private sealed record ConfigRead(GitHubSyncConfig? Config, string? CreatedBy);

    /// <summary>The primary config, read as System (<c>_GitSync</c> nodes are RLS-filtered). Null config when absent.</summary>
    private static IObservable<ConfigRead> ReadConfig(IMessageHub hub, AccessService access, string configPath)
    {
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (storage is null)
            return Observable.Return(new ConfigRead(null, null));
        return access.RunAsSystem(() => storage.Read(configPath, hub.JsonSerializerOptions).Take(1))
            .Select(node => new ConfigRead(node?.ContentAs<GitHubSyncConfig>(hub.JsonSerializerOptions), node?.CreatedBy))
            .DefaultIfEmpty(new ConfigRead(null, null))
            // Bounded: an unanswered read decides nothing (no config ⇒ NotApplicable ⇒ the lane holds as before).
            .Timeout(ReadBudget, Observable.Return(new ConfigRead(null, null)));
    }

    private static IObservable<Decision> Said(Decision decision, PackageManifest candidate, ILogger? logger)
    {
        if (decision.Outcome is Outcome.LeftListedSource or Outcome.LeftUnrelatedSource
            or Outcome.LeftUnidentifiedSource or Outcome.LeftTwoWaySource)
            logger?.LogInformation("[SyncFollowsPublication] {Id}: {Reason}.", candidate.Id, decision.Reason);
        return Observable.Return(decision);
    }

    private static IObservable<Decision> Repoint(
        IMessageHub hub, AccessService access, string configPath, PackageManifest candidate, PackageManifest record,
        IReadOnlySet<string> listedRepositories, Decision decision, bool? archived, ILogger? logger)
    {
        string? from = null;
        // 🚨 Re-decided INSIDE the write against the config as it stands: a person or a provision that
        // moved it meanwhile wins, and a second pass finds it already following (idempotent).
        // RunAsSystem, never Observable.Using (#1790).
        return access.RunAsSystem(() => hub.GetMeshNodeStream(configPath)
                .Update<GitHubSyncConfig>((node, current) =>
                {
                    if (current is null)
                        return node;
                    var again = Decide(candidate, record, current, listedRepositories, archived);
                    if (!again.Repoints)
                        return node;
                    from = TrackedRepositories.Normalize(current.RepositoryUrl, current.Subdirectory);
                    return node with { Content = Repointed(current, again) };
                }))
            .Take(1)
            .Select(_ =>
            {
                if (from is null)
                {
                    logger?.LogInformation(
                        "[SyncFollowsPublication] {Id}: {Config} changed before the re-point was written; "
                        + "nothing was written and the next pass decides against it.", candidate.Id, configPath);
                    return new Decision(Outcome.AlreadyFollows, "the config changed before the write");
                }
                logger?.LogWarning(
                    "[SyncFollowsPublication] {Id}: RE-POINTED {Config} from {From} to {To}#{Folder} as System — "
                    + "{Reason}. Its two commit baselines named commits of {From} and were cleared, so the next "
                    + "sealed import of the new repository is a first import; the update lane then adopts what "
                    + "it lands. Nothing else on the config changed (direction, branch, ignore rules kept).",
                    candidate.Id, configPath, from, decision.RepositoryUrl, decision.Subdirectory, decision.Reason, from);
                return decision;
            });
    }
}
