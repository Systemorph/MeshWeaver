using System.Collections.Immutable;
using System.Globalization;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Graph;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeshWeaver.GitSync;

/// <summary>
/// Applies verified GitHub <c>issues</c> / <c>issue_comment</c> webhook events to the mesh so
/// synced <see cref="GitHubIssue"/> nodes stay live without polling. The event payload already
/// carries the full issue object, so this needs <b>no OAuth token</b>: it maps the payload
/// directly onto the <c>{spacePath}/_Issue/{number}</c> node of every Space configured to sync
/// that repository, merging in the new comment on a comment event and preserving comments already
/// synced. The write runs under the system identity (an infrastructure mirror update, the same
/// identity model as the instance-sync pull and <c>StaticRepoImporter</c>).
///
/// <para><b>A <c>push</c> to a sync source's configured branch keeps GitSync'd Spaces CURRENT</b>
/// (policy <c>sources-sync-on-push</c>; <c>Doc/Architecture/SourcesSyncOnPush</c>). Every Space
/// whose sync config targets that repository + branch gets a headless import <b>at the pushed
/// commit</b> (<see cref="GitHubActivityExtensions.UpdateToPushedCommitFromGitHub"/>,
/// <c>force: false</c> so two-way conflict resolution still protects server-side edits). Inside the
/// import every module is judged alone by its manifest hash (policy
/// <c>module-sync-per-manifest-hash</c>): unchanged writes nothing, changed syncs, and a module whose
/// declared platform floor is above the running platform is the ONE decline. The mesh writes run
/// under the system identity; the GitHub pull authenticates as the sync config's CREATOR (their
/// connected credential, or the GitHub App when they have none).</para>
///
/// <para>🚨 <b>A red CI on the branch does not hold sources.</b> The import used to wait for a
/// GREEN build of the branch, and that re-introduced the whole-repository hold
/// <c>module-sync-per-manifest-hash</c> had removed: on 2026-10-04 MeshWeaver.Plugins' main was red
/// from 14:39Z, no green build arrived for 15 h, and every instance froze on a stale AI module and a
/// Hosting module that called a member it did not have. A broken commit is safe to take because the
/// per-NodeType compile keeps the last good build of a type whose new sources do not compile, and
/// the readiness gate refuses a type that regressed — the residual risk is stated on the doc
/// page.</para>
///
/// <para>🚨 <b>AT THE PUSHED COMMIT, not "latest".</b> Every machine trigger names the commit it
/// imports (<c>Doc/Architecture/SyncRefContract</c>, MeshWeaver.Plugins#1430): the delivery carries
/// <c>after</c>, and the fallback reconcile (<see cref="ReconcileBranches"/>) names the head it
/// resolved. Only a person's button resolves the branch at fetch time.</para>
///
/// <para>🚨 <b>…and never an OLDER one than the Space holds.</b> A delivery can arrive long after its
/// push; one whose commit the Space already contains is skipped, and one that cannot be ordered is
/// replaced by the branch's current head (<see cref="TriggerSyncOnPush"/>).</para>
///
/// <para><b>A lost delivery self-repairs.</b> GitHub does not redeliver a webhook on its own, so a
/// periodic reconcile (<see cref="GitSyncBranchReconcileService"/>) resolves each configured
/// branch's head with one cheap ref lookup and imports where a source is not on it.</para>
///
/// <para><c>workflow_run</c> still records the repository's <see cref="BuildCompletion"/> — the
/// green-build FACT the plugin catalog consumes — but no longer triggers an import: the push already
/// did, and a green build arriving for an OLDER commit after a newer push had landed would have
/// moved the Space backwards.</para>
///
/// <para>Register the repo webhook with <c>Pushes</c> (required — it is the sync trigger),
/// <c>Workflow runs</c> (the build record) and <c>Issues</c>/<c>Issue comments</c>.</para>
///
/// <para>Pull-request events are intentionally ignored: PR state is read LIVE (delegated) and
/// never materialized, so there is no node to refresh. Reactive end-to-end — no
/// <c>async</c>/<c>await</c>. Signature verification (<see cref="VerifySignature"/>) is a pure
/// static so the HTTP endpoint can reject a forged request before any work is scheduled.</para>
/// </summary>
public sealed class GitHubWebhookProcessor
{
    private readonly IMessageHub hub;
    private readonly IMeshService meshService;
    private readonly GitHubRepoIdentityResolver? identities;
    private readonly ILogger? logger;
    private readonly IReadOnlyList<GitHubContentWorkflow> contentWorkflows;

    /// <summary>The seal-hold reason last WRITTEN onto each sync config, so a hold that persists
    /// across deliveries of the same commit is recorded once and a hold at a NEW commit is recorded
    /// again. Instance state on a mesh-scoped singleton — never static (AGENTS.md).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> recordedSealHolds =
        new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="GitHubWebhookProcessor"/> class.</summary>
    /// <param name="hub">The hub this processor issues its reads and writes from.</param>
    /// <param name="meshService">Mesh query surface for the sync-config fan-out.</param>
    /// <param name="identities">
    /// Canonical repository identity, for matching a config that stores a repository's OLD name
    /// after a rename (#1856). Null degrades to stored-string matching alone — which is exactly what
    /// the zero-match warning then says.
    /// </param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="contentWorkflowOptions">Repository-level content-workflow overrides.</param>
    public GitHubWebhookProcessor(
        IMessageHub hub,
        IMeshService meshService,
        GitHubRepoIdentityResolver? identities = null,
        ILogger<GitHubWebhookProcessor>? logger = null,
        IOptions<GitHubContentWorkflowOptions>? contentWorkflowOptions = null)
    {
        this.hub = hub;
        this.meshService = meshService;
        this.identities = identities;
        this.logger = logger;
        contentWorkflows = contentWorkflowOptions?.Value.Repositories.ToArray() ?? [];
    }

    /// <summary>
    /// Verifies GitHub's <c>X-Hub-Signature-256</c> header (<c>sha256=&lt;hex&gt;</c>) is the
    /// HMAC-SHA256 of the raw request body under the shared <paramref name="secret"/>, in constant
    /// time. Returns false on any missing/misshaped input rather than throwing.
    /// </summary>
    public static bool VerifySignature(string? secret, byte[] body, string? signatureHeader)
    {
        if (string.IsNullOrEmpty(secret) || body is null || string.IsNullOrEmpty(signatureHeader))
            return false;
        const string prefix = "sha256=";
        if (!signatureHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var provided = signatureHeader[prefix.Length..].ToLowerInvariant();
        var expected = Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant();
        var a = Encoding.ASCII.GetBytes(expected);
        var b = Encoding.ASCII.GetBytes(provided);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>
    /// Processes one verified webhook (event name + parsed payload) and emits the number of issue
    /// nodes updated across all Spaces that sync the event's repository. Non-issue events, a
    /// payload without an issue, or an unmatched repo all emit <c>0</c>.
    /// </summary>
    public IObservable<int> Process(string eventType, JsonElement payload)
        => ProcessWithOutcome(eventType, payload).Select(outcome => outcome.Updated);

    /// <summary>
    /// <see cref="Process"/>, plus WHY a delivery recorded nothing (MeshWeaver#9506). A
    /// <c>workflow_run</c> delivery that records no build carries the refusing guard in
    /// <see cref="WebhookOutcome.Reason"/>, so the HTTP answer can name it instead of a bare
    /// <c>"updated":0</c>. Other events carry a <c>null</c> reason.
    /// </summary>
    /// <param name="eventType">The <c>X-GitHub-Event</c> header.</param>
    /// <param name="payload">The verified payload.</param>
    /// <returns>One outcome: the count <see cref="Process"/> emits and, when nothing was recorded, why.</returns>
    public IObservable<WebhookOutcome> ProcessWithOutcome(string eventType, JsonElement payload)
    {
        if (string.Equals(eventType, "workflow_run", StringComparison.OrdinalIgnoreCase))
            return ProcessWorkflowRun(payload);
        return ProcessOther(eventType, payload).Select(updated => new WebhookOutcome(updated, null));
    }

    private IObservable<int> ProcessOther(string eventType, JsonElement payload)
    {
        if (string.Equals(eventType, "push", StringComparison.OrdinalIgnoreCase))
            return ProcessPush(payload);
        var isIssues = string.Equals(eventType, "issues", StringComparison.OrdinalIgnoreCase);
        var isComment = string.Equals(eventType, "issue_comment", StringComparison.OrdinalIgnoreCase);
        if (!isIssues && !isComment)
            return Observable.Return(0);
        if (!payload.TryGetProperty("issue", out var issueEl) || issueEl.ValueKind != JsonValueKind.Object)
            return Observable.Return(0);
        if (!TryGetRepoUrl(payload, out var repoUrl))
            return Observable.Return(0);
        if (GitHubRepoIdentityResolver.Parse(repoUrl) is not { } target)
        {
            logger?.LogWarning(
                "GitHub webhook ({Event}) carried a repository url that cannot be parsed to owner/repo: '{Repo}'.",
                eventType, repoUrl);
            return Observable.Return(0);
        }

        var issue = MapIssue(issueEl);
        // A comment event carries only the NEW comment (not the full list) and no token to fetch
        // the rest — so merge it into whatever comments were already synced onto the node.
        GitHubIssueComment? newComment = isComment
            && payload.TryGetProperty("comment", out var cEl) && cEl.ValueKind == JsonValueKind.Object
                ? MapComment(cEl)
                : null;

        return MatchingSpaces(target, eventType).SelectMany(spaces =>
        {
            // A zero match is reported by ConfigsTargeting — at Warning, naming BOTH sides. Nothing
            // to add here; a second line would only split the diagnosis across two records.
            if (spaces.Count == 0)
                return Observable.Return(0);
            logger?.LogInformation("GitHub webhook ({Event}) → refreshing issue #{Number} in {Count} Space(s).",
                eventType, issue.Number, spaces.Count);
            return spaces
                .Select(space => UpsertFromWebhook(space, issue, newComment))
                .MergeBounded(4)
                .ToList()
                .Select(list => list.Count);
        });
    }

    // ── push → auto-update ───────────────────────────────────────────────────

    /// <summary>
    /// One parsed <c>push</c> event: the branch and the union of file paths the push touched.
    /// <see cref="ChangedPaths"/> is <see langword="null"/> when the change set is UNKNOWN
    /// (GitHub caps the <c>commits</c> array at 20 — a larger push must sync every candidate
    /// rather than silently skipping a subdirectory it can't see).
    /// </summary>
    /// <param name="Branch">The pushed branch.</param>
    /// <param name="ChangedPaths">The union of paths the push touched, or null when unknown.</param>
    /// <param name="HeadSha">The commit the branch points at AFTER the push (<c>after</c>) — the one
    /// commit a push-triggered import may land on. Empty when the payload carried none.</param>
    /// <param name="Forced">True for a force push: the branch was rewritten, so an older commit can be
    /// the branch's new head.</param>
    internal sealed record PushEvent(
        string Branch, IReadOnlyList<string>? ChangedPaths, string HeadSha = "", bool Forced = false);

    /// <summary>A Space sync source to update: the Space path, the source id (null = primary),
    /// and the user whose GitHub credential authenticates the pull — the sync config's CREATOR
    /// (the human who set the sync up; the activity-owner model), falling back to the system
    /// identity, which <see cref="GitHubSyncService"/> resolves to the GitHub App.</summary>
    internal sealed record PushTarget(string SpacePath, string? SourceId, string UserId);

    /// <summary>
    /// One sync source a green build imports, and the commit it imports AT — the built commit, or,
    /// when the build is not sealed for this instance, the commit that IS
    /// (<see cref="SealedSyncGate.DecideBuild"/>). Carried per target because one delivery can land
    /// different sources on different commits: a repository's seal attributes by marker, so every
    /// source of it agrees, but a legacy seal attributed by commit can differ per source.
    /// </summary>
    /// <param name="Target">The sync source.</param>
    /// <param name="Commit">The commit to import at.</param>
    /// <param name="LandsOnSeal">True when <paramref name="Commit"/> is the sealed commit rather
    /// than the built one.</param>
    /// <param name="Reason">Log copy: why this commit.</param>
    /// <param name="Notice">🚨 The gate's statement as VIEWER-LOCALIZED lines, carried onto the
    /// import's own activity (review on #4576). Without it the only explanation of why a commit no
    /// build named had landed was a server log line, while the activity — the artefact a person
    /// reads — called that commit "the built commit".</param>
    internal sealed record BuildImport(
        PushTarget Target, string Commit, bool LandsOnSeal, string Reason,
        ImmutableList<LogMessage> Notice)
    {
        /// <summary>The source's sync config as the selection read it — what the push order is judged on.</summary>
        internal GitHubSyncConfig? Config { get; init; }
    }

    /// <summary>
    /// Parses a <c>push</c> payload. False for non-branch refs (tag pushes) and branch
    /// deletions — there is nothing to import from either.
    /// </summary>
    internal static bool TryParsePush(JsonElement payload, out PushEvent push)
    {
        push = null!;
        const string headsPrefix = "refs/heads/";
        var @ref = GetString(payload, "ref");
        if (@ref is null || !@ref.StartsWith(headsPrefix, StringComparison.Ordinal))
            return false;
        if (payload.TryGetProperty("deleted", out var del) && del.ValueKind == JsonValueKind.True)
            return false;

        IReadOnlyList<string>? changed = null;
        if (payload.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Array)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            var commitCount = 0;
            foreach (var commit in commits.EnumerateArray())
            {
                commitCount++;
                set.UnionWith(GetArray(commit, "added", Self));
                set.UnionWith(GetArray(commit, "modified", Self));
                set.UnionWith(GetArray(commit, "removed", Self));
            }
            // payload.size = commits in the push; the commits array is capped at 20.
            var size = GetInt(payload, "size");
            changed = size > commitCount ? null : set.ToList();
        }
        push = new PushEvent(@ref[headsPrefix.Length..], changed, GetString(payload, "after") ?? "",
            Forced: payload.TryGetProperty("forced", out var forced) && forced.ValueKind == JsonValueKind.True);
        return true;

        static string? Self(JsonElement el)
            => el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }

    /// <summary>
    /// A verified <c>push</c> to a branch → a headless import AT THE PUSHED COMMIT for every sync
    /// source that targets this repository + branch and is not already on it (policy
    /// <c>sources-sync-on-push</c>).
    ///
    /// <para>🚨 <b>No CI verdict is waited for.</b> This used to log and import nothing, deferring
    /// to the repository's GREEN build — and a red branch therefore held every module of every Space
    /// of that repository, for as long as it stayed red (2026-10-04: 15 h, fleet-wide). What makes a
    /// broken commit safe to take is per NodeType, not per repository: a type whose new sources do not
    /// compile keeps serving its last good build, the readiness gate refuses a type that REGRESSED on
    /// a new image, and a module that needs a newer platform is declined alone. See
    /// <c>Doc/Architecture/SourcesSyncOnPush</c> for what that does and does not cover.</para>
    ///
    /// <para>A push carries no build, so nothing here records a <see cref="BuildCompletion"/>; that
    /// fact still comes from <see cref="ProcessWorkflowRun"/>.</para>
    /// </summary>
    private IObservable<int> ProcessPush(JsonElement payload)
    {
        if (!TryParsePush(payload, out var push) || !TryGetRepoUrl(payload, out var repoUrl))
            return Observable.Return(0);
        if (!IsCommitSha(push.HeadSha))
        {
            // A branch push always carries `after`; one without it names no commit, and an
            // unattended import without a commit is refused (no branch-HEAD fallback — #1430). The
            // periodic reconcile resolves the head itself, so nothing is lost by declining here.
            logger?.LogWarning(
                "GitHub push webhook ({Repo}@{Branch}) carried no commit sha ('after') — not importing "
                + "on it; the branch reconcile resolves the head itself.", repoUrl, push.Branch);
            return Observable.Return(0);
        }
        if (GitHubRepoIdentityResolver.Parse(repoUrl) is not { } target)
        {
            logger?.LogWarning(
                "GitHub push webhook carried a repository url that cannot be parsed to owner/repo: '{Repo}'.",
                repoUrl);
            return Observable.Return(0);
        }
        return TriggerSyncOnPush(target, push)
            .Catch((Exception ex) =>
            {
                // A failed trigger must not fail the delivery: a non-2xx makes GitHub redeliver, and
                // the branch reconcile is the retry for a push whose import never started.
                logger?.LogWarning(ex,
                    "GitHub push webhook ({Repo}@{Branch} {Sha}): triggering the sync failed — the "
                    + "branch reconcile will bring the sources to the head.",
                    repoUrl, push.Branch, push.HeadSha);
                return Observable.Return(0);
            });
    }

    /// <summary>
    /// 🚨 <b>A push never takes a Space back</b> (<c>Doc/Architecture/SourcesSyncOnPush</c>, "A late
    /// delivery"). A delivery says when a push HAPPENED, not when it arrives: a stored or redelivered
    /// one can arrive days late, and importing it at its own commit replaces everything that landed
    /// since. So each selected source is judged against the commit it already holds:
    /// <list type="bullet">
    ///   <item>the pushed commit CONTAINS it — or the source holds nothing yet — import as pushed;</item>
    ///   <item>it contains the pushed commit — nothing to import, and the log says so;</item>
    ///   <item>neither can be shown (a force push, a diverged history, a source whose configuration
    ///     changed since its last attempt, a failed comparison) — the delivery is replaced by the branch's
    ///     CURRENT head for every source of the repository, which is right whatever the order was.</item>
    /// </list>
    /// A revert is a new commit on top, so it passes as any other push.
    /// </summary>
    /// <param name="repo">The repository.</param>
    /// <param name="push">The parsed push; its <c>HeadSha</c> is a full commit id.</param>
    /// <returns>The number of imports triggered.</returns>
    private IObservable<int> TriggerSyncOnPush(RepoIdentity repo, PushEvent push)
        => MatchingSyncTargets(repo, push.Branch, push.HeadSha, SyncTrigger.Push).SelectMany(targets =>
        {
            if (targets.Count == 0)
                return Observable.Return(Import(repo, push.Branch, push.HeadSha, SyncTrigger.Push, targets));
            var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
            // Sources that hold the same commit get the same answer, so each is asked for once. A source
            // whose configuration changed since its last attempt has no answer to share.
            return targets
                .GroupBy(t => (Held: HeldCommit(t), t.Target.UserId, Changed: ConfigChanged(t)))
                .Select(group => OrderOf(sync, push, group.Key.Held, group.First())
                    .Select(order => (Order: order, Targets: group.ToImmutableList())))
                .MergeBounded(4)
                .ToList()
                .SelectMany(judged =>
                {
                    if (judged.FirstOrDefault(j => j.Order == PushOrder.Unknown) is { Targets: { } unordered })
                        return ImportBranchHead(sync, repo, push, unordered[0]);
                    foreach (var older in judged.Where(j => j.Order == PushOrder.Older).SelectMany(j => j.Targets))
                        logger?.LogInformation(
                            "GitSync push of {Repo}@{Branch} ({Sha}) is OLDER than {Held}, which {Space} already "
                            + "holds — a late delivery; not importing it, the source stays where it is.",
                            repo, push.Branch, push.HeadSha, HeldCommit(older), older.Target.SpacePath);
                    ImmutableList<BuildImport> newer =
                        [.. judged.Where(j => j.Order == PushOrder.Newer).SelectMany(j => j.Targets)];
                    if (newer.Count > 0)
                        return Observable.Return(Import(repo, push.Branch, push.HeadSha, SyncTrigger.Push, newer));
                    logger?.LogInformation(
                        "GitSync push of {Repo}@{Branch} ({Sha}): a late delivery — all {Count} matched source(s) "
                        + "already hold newer content, nothing to import.",
                        repo, push.Branch, push.HeadSha, targets.Count);
                    return Observable.Return(0);
                });
        });

    /// <summary>How a pushed commit relates to the one a source holds.</summary>
    private enum PushOrder
    {
        /// <summary>The pushed commit contains the held one, or the source holds none.</summary>
        Newer,

        /// <summary>The held commit contains the pushed one.</summary>
        Older,

        /// <summary>Neither could be shown.</summary>
        Unknown,
    }

    /// <summary>The newest commit a source has taken: the last one it ATTEMPTED — a declined or failed
    /// attempt at a newer commit still means the older one is out of date — else the one it holds.</summary>
    private static string? HeldCommit(BuildImport import)
        => IsCommitSha(import.Config?.LastAttemptedCommitSha) ? import.Config!.LastAttemptedCommitSha
            : IsCommitSha(import.Config?.ContentCommitSha) ? import.Config!.ContentCommitSha
            : null;

    private static bool ConfigChanged(BuildImport import)
        => import.Config is { } config && GitHubSyncService.AttemptedUnderAnotherConfig(config);

    private IObservable<PushOrder> OrderOf(GitHubSyncService sync, PushEvent push, string? held, BuildImport import)
    {
        // The same commit again is a re-attempt, which the per-source skips already judged.
        if (held is null || string.Equals(held, push.HeadSha, StringComparison.OrdinalIgnoreCase))
            return Observable.Return(PushOrder.Newer);
        if (push.Forced || ConfigChanged(import) || import.Config?.RepositoryUrl is not { Length: > 0 } url)
            return Observable.Return(PushOrder.Unknown);
        var userId = import.Target.UserId;
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        IObservable<bool> Contains(string ancestor, string descendant) => accessService
            .RunAsSystem(() => sync.IsAncestor(url, ancestor, descendant, userId))
            .Take(1)
            .DefaultIfEmpty(false)
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex, "GitSync push: comparing {Ancestor} with {Descendant} in {Repo} failed.",
                    ancestor, descendant, url);
                return Observable.Return(false);
            });
        return Contains(held, push.HeadSha).SelectMany(newer => newer
            ? Observable.Return(PushOrder.Newer)
            : Contains(push.HeadSha, held).Select(older => older ? PushOrder.Older : PushOrder.Unknown));
    }

    /// <summary>The push whose order could not be shown, replaced by the branch's current head. A head
    /// that cannot be resolved imports NOTHING: the branch reconcile asks again.</summary>
    private IObservable<int> ImportBranchHead(
        GitHubSyncService sync, RepoIdentity repo, PushEvent push, BuildImport unordered)
        => hub.ServiceProvider.GetRequiredService<AccessService>()
            .RunAsSystem(() => sync.GetBranchHead(
                unordered.Config!.RepositoryUrl!, push.Branch, unordered.Target.UserId))
            .Take(1)
            .SelectMany(head =>
            {
                if (!IsCommitSha(head))
                {
                    logger?.LogWarning(
                        "GitSync push of {Repo}@{Branch} ({Sha}): the branch resolved to '{Head}', which is not "
                        + "a commit sha — not importing.", repo, push.Branch, push.HeadSha, head);
                    return Observable.Return(0);
                }
                logger?.LogInformation(
                    "GitSync push of {Repo}@{Branch} ({Sha}) could not be ordered against {Held}, which {Space} "
                    + "holds — importing the branch's current head {Head} instead.",
                    repo, push.Branch, push.HeadSha, HeldCommit(unordered), unordered.Target.SpacePath, head);
                return TriggerSyncAtCommit(repo, push.Branch, head, SyncTrigger.Push);
            });

    /// <summary>
    /// What started an unattended import — log copy and the activity title. OPEN string constants
    /// (policy <c>open-vocabulary-string-constants</c>).
    /// </summary>
    internal static class SyncTrigger
    {
        /// <summary>A <c>push</c> webhook delivery for the configured branch.</summary>
        public const string Push = "push";

        /// <summary>The periodic branch reconcile — the self-repair for a lost delivery.</summary>
        public const string Reconcile = "branch reconcile";
    }

    /// <summary>Whether <paramref name="sha"/> is a full 40-hex commit id other than the all-zero
    /// id GitHub sends for a deleted ref.</summary>
    /// <param name="sha">The candidate.</param>
    internal static bool IsCommitSha(string? sha)
        => sha is { Length: 40 }
           && sha.All(Uri.IsHexDigit)
           && sha.Any(c => c != '0');

    /// <summary>
    /// The unattended import, AT <paramref name="commit"/>, for every sync source that targets this
    /// repository + branch and is not already on it. TRIGGERS the updates (each its own activity,
    /// fire-and-forget with error logging) and emits the number triggered — it does NOT await the
    /// imports, so the webhook response returns within GitHub's delivery timeout.
    ///
    /// <para>🚨 <paramref name="commit"/>, never the branch — the #1430 fix: the candidate filter and
    /// the import must agree about which tree lands. See <c>Doc/Architecture/SyncRefContract</c>.</para>
    ///
    /// <para>A push payload's file list is deliberately NOT used to skip a source by its
    /// <c>Subdirectory</c>: the import is diff-scoped from the source's last commit, so an untouched
    /// subdirectory imports as a cheap no-op, and the source's recorded commit then moves with the
    /// branch — which is what keeps the reconcile from fetching it again. The
    /// <c>lastSyncCommitSha</c> check keeps a redelivery free, and the final-verdict arm of
    /// <see cref="CommitSkipReason"/> keeps a non-converging source from re-cloning on every delivery
    /// (#3945).</para>
    /// </summary>
    /// <param name="repo">The repository the trigger is for.</param>
    /// <param name="branch">The branch it names — a source configured for another branch is skipped.</param>
    /// <param name="commit">The commit to import at — a branch HEAD the caller resolved. A pushed commit
    /// goes through <see cref="TriggerSyncOnPush"/>, which first checks that it is not an old one.</param>
    /// <param name="trigger">A <see cref="SyncTrigger"/> value — log copy.</param>
    /// <returns>The number of imports triggered.</returns>
    internal IObservable<int> TriggerSyncAtCommit(RepoIdentity repo, string branch, string commit, string trigger)
        => MatchingSyncTargets(repo, branch, commit, trigger)
            .Select(targets => Import(repo, branch, commit, trigger, targets));

    /// <summary>Starts the import of every selected source, each its own activity, and returns how many.</summary>
    private int Import(
        RepoIdentity repo, string branch, string commit, string trigger, IReadOnlyList<BuildImport> targets)
    {
        if (targets.Count == 0)
        {
            // "No source NEEDS updating" (already at this commit, wrong branch, export-only) is a
            // NORMAL outcome and stays at Information. "No source TARGETS this repository at all"
            // is a different animal and is reported at Warning by ConfigsTargeting — the two must
            // not read alike, which is exactly how #1856 hid for four days.
            logger?.LogInformation(
                "GitSync {Trigger} of {Repo}@{Branch} ({Sha}) matched no sync source that needs updating.",
                trigger, repo, branch, commit);
            return 0;
        }
        logger?.LogInformation(
            "GitSync {Trigger} of {Repo}@{Branch} ({Sha}) → importing {Count} sync source(s) AT THAT COMMIT.",
            trigger, repo, branch, commit, targets.Count);
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        foreach (var target in targets)
        {
            var t = target.Target;
            var landing = target.Commit;
            // 🚨 RunAsSystem, never `Observable.Using(() => ImpersonateAsSystem(), …)` — #1790.
            // Rx disposes a Using's resource on whichever thread the INNER observable
            // terminates on, so the subscribing thread stays latched as system-security while
            // the restore lands somewhere else entirely. RunAsSystem opens the scope, composes
            // AND subscribes the work inside it, and leaves it on the same thread.
            // 🚨 OWNED UNTIL THE IoPool DRAIN (MeshWeaver#8510). This import is fire-and-forget: its
            // only owner used to be nobody, so a silo stop that cancelled the pools mid-import (or
            // after its activity finished but before the no-op cleanup returned) found it still
            // attached and logged "pool 'Layout' was cancelled with N subscription(s) still attached"
            // at Error on every such stop. The handle is released when the import concludes.
            hub.SubscribeOwnedUntilIoDrain(
                accessService.RunAsSystem(
                    // 🚨 A COMMIT, NOT "latest" — see the remarks.
                    () => hub.UpdateToPushedCommitFromGitHub(
                        t.SpacePath, t.UserId, landing, trigger, sourceId: t.SourceId)),
                "GitHubWebhookProcessor.TriggerSyncAtCommit",
                    activity => logger?.LogInformation(
                        "GitSync {Trigger} import of {Space} at {Sha} completed ({Activity}).",
                        trigger, t.SpacePath, landing, activity),
                    exception => logger?.LogWarning(exception,
                        "GitSync {Trigger} import of {Space} at {Sha} (source {Source}) failed.",
                        trigger, t.SpacePath, landing, t.SourceId ?? "(primary)"));
        }
        return targets.Count;
    }

    /// <summary>
    /// 🚨 <b>The self-repair for a lost push delivery</b> (policy <c>sources-sync-on-push</c>).
    /// GitHub does not redeliver a failed webhook by itself, so a delivery that never arrived would
    /// leave every Space of that repository on its old commit until the next push. This pass reads
    /// every sync config, resolves each distinct (repository, branch) head with ONE ref lookup
    /// (<see cref="GitHubSyncService.GetBranchHead"/>, as the first config's creator), and runs the
    /// very same per-source selection a push runs at that head — so a source already on it, or
    /// settled at it with a final verdict, costs the ref lookup and nothing else.
    ///
    /// <para>Never faults: a repository whose head cannot be resolved is logged at Warning and the
    /// rest still reconcile.</para>
    /// </summary>
    /// <returns>The number of imports triggered across every repository.</returns>
    public IObservable<int> ReconcileBranches()
    {
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        return QueryConfigNodesAsSystem().SelectMany(c =>
        {
            var groups = c.Items
                .Select(node => (Node: node, Config: SyncedConfig(node)))
                .Where(x => x.Config is { RepositoryUrl.Length: > 0 }
                            && x.Config.Direction != SyncDirection.ExportOnly
                            && ToPushTarget(x.Node) is not null)
                .Select(x => (x.Node, Config: x.Config!, Repo: GitHubRepoIdentityResolver.Parse(x.Config!.RepositoryUrl)))
                .Where(x => x.Repo is not null)
                .GroupBy(x => (Repo: x.Repo!.ToString(), Branch: BranchOf(x.Config)), new RepoBranchComparer())
                .ToList();
            if (groups.Count == 0)
                return Observable.Return(0);
            logger?.LogInformation(
                "GitSync branch reconcile: {Configs} sync config(s), {Groups} distinct repository branch(es).",
                c.Items.Count, groups.Count);
            return groups
                .Select(g =>
                {
                    var first = g.First();
                    var repo = first.Repo!;
                    var branch = g.Key.Branch;
                    var userId = ToPushTarget(first.Node)!.UserId;
                    return accessService
                        .RunAsSystem(() => sync.GetBranchHead(first.Config.RepositoryUrl!, branch, userId))
                        .Take(1)
                        .SelectMany(head => IsCommitSha(head)
                            ? TriggerSyncAtCommit(repo, branch, head, SyncTrigger.Reconcile)
                            : Observable.Return(0).Do(_ => logger?.LogWarning(
                                "GitSync branch reconcile: {Repo}@{Branch} resolved to '{Head}', which is "
                                + "not a commit sha — not importing.", repo, branch, head)))
                        .Catch((Exception ex) =>
                        {
                            logger?.LogWarning(ex,
                                "GitSync branch reconcile: the head of {Repo}@{Branch} could not be "
                                + "resolved — its sources stay where they are until the next pass or push.",
                                repo, branch);
                            return Observable.Return(0);
                        });
                })
                .MergeBounded(4)
                .Sum();
        });
    }

    /// <summary>The branch a config syncs. Every config this processor selects from is read through
    /// <see cref="SyncedConfig"/>, so this is already the branch of this instance's platform line.</summary>
    private static string BranchOf(GitHubSyncConfig config) => GitSyncLine.StoredBranchOf(config);

    /// <summary>
    /// A sync config AS THIS INSTANCE SYNCS IT (<see cref="GitSyncLine.Effective"/>) — the branch its
    /// platform line reads (policy <c>major-lines-run-separately</c>). Both selections read through here
    /// — a push's targets and the branch reconcile's groups — so a v3 instance resolves and matches
    /// <c>main3</c> for a source stored as <c>main</c>, and a push to the other line's branch selects
    /// nothing.
    /// </summary>
    private GitHubSyncConfig? SyncedConfig(MeshNode node)
        => GitSyncLine.Effective(hub.ServiceProvider, node.ContentAs<GitHubSyncConfig>(hub.JsonSerializerOptions, logger));

    /// <summary>Groups repository branches the way GitHub names them: case-insensitively.</summary>
    private sealed class RepoBranchComparer : IEqualityComparer<(string Repo, string Branch)>
    {
        public bool Equals((string Repo, string Branch) x, (string Repo, string Branch) y)
            => string.Equals(x.Repo, y.Repo, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.Branch, y.Branch, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Repo, string Branch) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Repo),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Branch));
    }

    /// <summary>
    /// Whether one sync source should import for a push or reconcile of <paramref name="branch"/> at
    /// <paramref name="headSha"/>: the branch must match, the source must be allowed to import, and
    /// the source must not already sit on that commit.
    /// </summary>
    /// <remarks>Expressed as "there is no reason to skip it" so the predicate and the log line
    /// (<see cref="SkipReason"/>) can never disagree about why a Space was left behind.</remarks>
    internal static bool ConfigMatchesBuild(GitHubSyncConfig? cfg, string branch, string headSha)
        => SkipReason(cfg, branch, headSha) is null;

    /// <summary>The distinct sync sources whose config targets <paramref name="repo"/> AND
    /// matches the trigger's branch, minus those already at <paramref name="headSha"/>.</summary>
    private IObservable<IReadOnlyList<BuildImport>> MatchingSyncTargets(
        RepoIdentity repo, string branch, string headSha, string trigger)
        => ConfigsTargeting(repo, $"{trigger} of {branch}")
            // Each candidate's content is parsed ONCE per delivery and threaded through: the gate's
            // inputs and the classification loop below read the same parse (review on #8053).
            .Select(match => (Match: match, Parsed: match.Configs
                .Select(node => (Node: node, Config: SyncedConfig(node)))
                .ToList()))
            .SelectMany(read => GateInputs(read.Parsed, headSha).Select(gate => (read.Match, read.Parsed, gate)))
            // 🚨 The seal walk is BLOCKING file I/O on the bundle share (MeshWeaver#8791): it runs on a
            // cancellable FileSystem leaf, never inline here. Inline, it ran on whichever thread
            // delivered the config query — inside ANOTHER leaf's admission region, with no token —
            // and a silo stop waited out its whole 30 s join on a File.ReadAllText stuck closing a
            // handle on the share.
            .SelectMany(read => ReadSeal().Select(seal => (read.Match, read.Parsed, read.gate, seal)))
            .Select(read =>
            {
                var (match, parsed, gate, seal) = read;
                // 🚨 Classify EVERY candidate and say what happened to it. A fan-out that reports
                // only its winners cannot be audited: "updated 34" and "updated 34 of 43" look
                // identical in the log, which is how #1326 stayed invisible for days. One line per
                // skipped config, naming the reason, is what makes a future omission findable.
                //
                // 🚨 …and the candidates that never REACHED this classification are the other half.
                // A config that targets a different repository is dropped one level up, silently and
                // correctly — but when that silence swallows EVERY config, this line used to read
                // "43 sync config(s) in the mesh, 0 selected, 0 skipped": a healthy-looking count,
                // no skips, and no clue that nothing was ever even a candidate. Hence {Targeting}
                // here, and the Warning ConfigsTargeting raises (#1856).
                // 🚨 What THIS instance's identity has sealed (MeshWeaver.Plugins#1430) — read once
                // per delivery. A module-bearing repository's sources advance only to the commit
                // sealed for this instance; the green build alone proved the tree compiles
                // somewhere, not here. Repositories the instance runs no publication of are
                // unaffected (SealedSyncGate: no attributable seal ⇒ today's behaviour).
                var identity = seal.Identity;
                var publishedRoot = seal.PublishedRoot;
                var (sealedForThisIdentity, readOutcome) = seal.Reading;
                // 🚨 An UNREADABLE index is stated, never read as "nothing sealed" (#3461) — but it
                // no longer holds a single source (policy module-sync-per-manifest-hash): the seal
                // decides ADOPTION only, and what cannot be read is whether bytes can be adopted.
                // The sources arrive at the built commit; each changed NodeType compiles from them.
                if (SealedSyncGate.RefusedForUnreadableIndex(readOutcome, identity) is { HoldReason: { } unreadable })
                    logger?.LogWarning(
                        "Sync {Trigger} of {Repo}@{Branch} ({Sha}): {Unreadable}. The sources still sync at "
                        + "that commit; no prebuilt bytes are adopted on this reading.",
                        trigger, repo, branch, headSha, unreadable);
                // 🚨 The half a hold cannot state about itself (#4063): whether the registry has
                // sealed a NEWER line that this instance does not run. Without it "not sealed for
                // this instance" reads the same whether the lane stopped publishing or this image
                // fell behind — opposite remedies, and the wrong one was chosen twice
                // (MeshWeaver.Plugins#1823, #1798). Read once per delivery, beside the seals.
                var newerLine = seal.NewerLine;
                var held = 0;
                var landed = 0;
                var gateEvaluated = 0;
                string? heldReason = null;
                var picked = new List<BuildImport>();
                var skipped = new List<string>();
                foreach (var (node, cfg) in parsed)
                {
                    // 🚨 Only the CONFIGURATION half here; the per-commit skips are asked about the
                    // commit that would LAND, after the gate has named it (review on #4576).
                    if (ConfigurationSkipReason(cfg, branch) is { } reason)
                    {
                        skipped.Add($"{node.Path} ({reason})");
                        continue;
                    }
                    // 🚨 MeshWeaver#8020 — a Space whose package the instance declares RETIRED is not
                    // fetched, imported, or given an Activity. Asked before the seal gate: no commit
                    // changes the answer, only the flag does (read live, so turning it on resumes).
                    if (gate.Retired(node.Path, cfg) is { } retired)
                    {
                        skipped.Add($"{node.Path} ({RetiredPackageSyncGate.SkipPhrase(retired)})");
                        continue;
                    }
                    gateEvaluated++;
                    // 🚨 The built commit, always (policy module-sync-per-manifest-hash): the seal no
                    // longer holds or redirects a source. Each module of the tree is then judged by
                    // its manifest hash inside the import — unchanged writes nothing, changed syncs,
                    // a floor above the running platform declines that module alone. The hold and
                    // redirect arms below are kept for the plan's shape; DecideBuild takes neither.
                    var plan = SealedSyncGate.DecideBuild(
                        repo, headSha, cfg?.LastSyncCommitSha, sealedForThisIdentity, identity, newerLine);
                    if (!plan.Proceed)
                    {
                        held++;
                        heldReason ??= plan.HoldReason;
                        skipped.Add($"{node.Path} ({plan.HoldReason})");
                        RecordSealHold(node, cfg, plan.HoldReason);
                        continue;
                    }
                    if (plan.Redirected)
                        // The BUILD is held either way — its commit is not what this source receives —
                        // so the census and the Warning below count it; what differs is whether there
                        // is anything to import.
                        held++;
                    // 🚨 The per-commit skips, asked about the commit that LANDS (review on #4576).
                    // For an ordinary delivery that is head_sha and this is byte-for-byte the old
                    // behaviour; for a redirect it is the sealed commit, so a source already holding
                    // that tree imports nothing — and a source that cannot converge at it is not
                    // re-fetched on every green build of its repository (#4499's storm, one commit
                    // over). A source ALREADY at the sealed commit must still say why the build did
                    // not arrive (#4063); a final verdict is deliberately NOT recorded as a hold,
                    // because a hold clears the attempt pair that licences this very skip.
                    if (CommitSkipReason(cfg, plan.Commit!, gate.DeclineConditionNow, gate.ListGaps.GetValueOrDefault(node.Path)) is { } landingReason)
                    {
                        if (plan.Redirected)
                        {
                            heldReason ??= plan.Reason;
                            // 🚨 The two skips are recorded DIFFERENTLY, and which one fired decides
                            // it. A source already ON the sealed commit imports nothing, and its node
                            // must still say why the build did not arrive (#4063/#4065) — that hold is
                            // the only trace of the delivery. A FINAL-VERDICT skip is deliberately
                            // NOT recorded: a hold clears the attempt pair that licences this very
                            // skip, so writing one would turn a refusal per commit back into one per
                            // delivery (#4499).
                            if (IsAlreadyAt(cfg, plan.Commit!))
                                RecordSealHold(node, cfg, plan.Reason);
                        }
                        skipped.Add($"{node.Path} ({landingReason}"
                            + (plan.Redirected ? $" — {plan.Reason})" : ")"));
                        continue;
                    }
                    if (plan.Redirected)
                    {
                        heldReason ??= plan.Reason;
                        landed++;
                    }
                    if (ToPushTarget(node) is not { } pushTarget)
                    {
                        skipped.Add($"{node.Path} (path carries no '{GitHubSyncService.ConfigId}' segment)");
                        continue;
                    }
                    picked.Add(new BuildImport(
                        pushTarget, plan.Commit!, plan.Redirected, plan.Reason, plan.Notice) { Config = cfg });
                }

                var targets = (IReadOnlyList<BuildImport>)picked
                    .DistinctBy(t => (t.Target.SpacePath, t.Target.SourceId))
                    .ToList();

                logger?.LogInformation(
                    "Sync {Trigger} of {Repo}@{Branch} ({Sha}): {Candidates} sync config(s) in the mesh, "
                    + "{Targeting} targeting this repository, {Selected} selected, {Skipped} skipped{SkipDetail}.",
                    trigger, repo, branch, headSha, match.Candidates, match.Configs.Count, targets.Count,
                    skipped.Count, skipped.Count == 0 ? string.Empty : " — " + string.Join("; ", skipped));
                // 🚨 THE INSTANCE-LEVEL FACT, published (#4063). The per-space note #4065 writes is
                // read one node at a time by an operator who already suspects something; the census
                // states "this identity has no publication of repository X at or after its last
                // green build" on /health, where a freeze and a quiet week stop looking the same.
                // The publication reading is recorded on EVERY delivery, not only at boot, so the
                // denominator is as fresh as the deliveries — the boot-only reconciler is precisely
                // what left the 2026-09-12 freeze unstated for nine hours.
                //
                // A release is recorded only when the gate actually RAN and let everything through
                // (gateEvaluated > 0 && held == 0). A delivery in which every config was dropped by
                // SkipReason never asked the gate anything, and clearing a standing hold on that
                // would be a verdict taken from a measurement that was not made.
                if (hub.ServiceProvider.GetService<SealedSyncCensus>() is { } census)
                {
                    var now = DateTimeOffset.UtcNow;
                    census.RecordPublication(new SealedPublicationReading(
                        identity, publishedRoot, [.. sealedForThisIdentity], now));
                    if (held > 0)
                        census.RecordHold(repo.ToString(), headSha, heldReason ?? "held", held, now);
                    else if (gateEvaluated > 0)
                        census.RecordRelease(repo.ToString());
                }

                if (held > 0)
                    // Its own line, at Warning: a source held back by the seal is content that
                    // quietly stops arriving until the registry seals this commit for this identity
                    // — an operator must be able to find it without reading the skip detail.
                    logger?.LogWarning(
                        "Sync {Trigger} of {Repo}@{Branch} ({Sha}): {Held} sync source(s) HELD — the commit is "
                        + "not sealed for this instance's framework identity {Identity}; {Landed} of them "
                        + "import the commit that IS sealed instead, and none receives this commit until it is "
                        + "sealed for this identity (MeshWeaver.Plugins#1430, #3845).",
                        trigger, repo, branch, headSha, held, identity, landed);

                return targets;
            });

    /// <summary>
    /// 🚨 <b>A source the seal HELD must say so ON ITS OWN NODE — a hold that exists only as a log
    /// line is indistinguishable from a source that is simply up to date</b>
    /// (Systemorph/MeshWeaver#4063).
    ///
    /// <para><b>Measured, 2026-09-12 04:0xZ, on BOTH production portals.</b>
    /// <c>Hosting/_GitSync</c> read <c>lastSyncOutcome: Imported</c>, <c>lastSyncCommitSha ==
    /// lastAttemptedCommitSha == 24c2d024</c>, <c>lastAttemptWasFinal: true</c> — the exact
    /// signature of a SETTLED source — while <c>Hosting/v1.17.1</c> and <c>v1.18.0</c> had been
    /// tagged by a green <c>main</c> run nine hours earlier and the space had never seen them. Every
    /// green build in between reached <see cref="MatchingSyncTargets"/>, was held by
    /// <see cref="SealedSyncGate"/>, and left NOTHING behind: the record said "final", the note was
    /// empty, and the only trace was a Warning in a log an operator must already suspect something
    /// to go looking in. Two sessions read "settled" off that node before the activity list gave the
    /// hold away.</para>
    ///
    /// <para>So the hold is written where the outcome is, through the same
    /// <see cref="GitHubSyncService.RecordHold"/> the boot-time reconciler already uses — which also
    /// CLEARS the attempt pair, so a hold never leaves a #3945 "already attempted, final at this
    /// commit" licence standing for the delivery that follows it. Nothing else moves: not the
    /// baseline commit, not the sync horizon.</para>
    ///
    /// <para><b>Said once per REASON, not once per delivery.</b> A repository's green builds arrive
    /// at its CI cadence — a re-run, a <c>schedule</c> probe and a <c>repository_dispatch</c>
    /// re-verification all carry the same head sha — and the reason string names that sha, so an
    /// unchanged hold writes nothing and a hold at a NEW commit writes once. Same rule, same
    /// instance-state shape as <c>SealedPublicationSyncReconciler.RecordHold</c>; the dictionary is
    /// an instance field on a mesh-scoped singleton, never static.</para>
    ///
    /// <para>Best-effort by construction: a failed record is logged and swallowed. The delivery has
    /// already decided not to import, GitHub is answered 200 either way, and turning a missing note
    /// into a non-2xx would trade an invisible hold for a redelivery storm.</para>
    /// </summary>
    /// <param name="node">The sync-config node the gate held.</param>
    /// <param name="config">Its content, or null when it could not be read.</param>
    /// <param name="reason">The gate's hold reason — the exact string the log line carries.</param>
    private void RecordSealHold(MeshNode node, GitHubSyncConfig? config, string? reason)
    {
        if (reason is not { Length: > 0 } || ToPushTarget(node) is not { } target)
            return;
        // Already said, and unchanged: neither the node nor the operator learns anything from a
        // second write of the same sentence.
        if (recordedSealHolds.TryGetValue(node.Path, out var previous)
            && string.Equals(previous, reason, StringComparison.Ordinal))
            return;
        recordedSealHolds[node.Path] = reason;
        if (config is not null
            && string.Equals(config.LastSyncNote, reason, StringComparison.Ordinal)
            && string.Equals(config.LastSyncOutcome, GitHubSyncService.HeldOutcome, StringComparison.Ordinal))
            return;
        if (hub.ServiceProvider.GetService<GitHubSyncService>() is not { } sync)
            return;
        // RunAsSystem, never Observable.Using(ImpersonateAsSystem) — #1790; and the webhook request
        // is anonymous, so there is no ambient identity that could write {space}/_GitSync.
        hub.ServiceProvider.GetService<AccessService>()
            .RunAsSystem(() => sync.RecordHold(target.SpacePath, target.SourceId, reason))
            .Subscribe(
                _ => { },
                ex => logger?.LogWarning(ex,
                    "Green build: {Space} was held by the publication seal, and recording that hold "
                    + "on its sync config failed — the node still reads as settled.",
                    target.SpacePath));
    }

    /// <summary>
    /// Why a config that DOES target this repo is not being updated, or <c>null</c> when it is.
    /// The reason strings are log copy — a skipped Space must be traceable to the exact predicate
    /// that dropped it, never inferred from its absence.
    ///
    /// <para>🚨 <b>Issue #3945 — the last arm is the one that stops a non-converging source
    /// re-cloning its whole repository on every green build.</b> Until it existed, exactly ONE
    /// reason made a delivery free — <c>lastSyncCommitSha == headSha</c> — and that same field is
    /// deliberately HELD by <c>GitHubSyncService.MayAdvanceBaseline</c> whenever an import did not
    /// converge (#675 / #677 / #2229 item C). So the cheapness gate and the convergence guard were
    /// one field, and a source that could never converge paid a full <c>git fetch --depth 1</c> of
    /// its ENTIRE repository plus a full parse on every delivery, at the SOURCE repository's CI
    /// cadence: measured 2026-09-10, <c>Essentials/_GitSync</c> on memex.meshweaver.cloud had been
    /// doing that against MeshWeaver.Plugins since 2026-08-10 — 31 days, 436 commits — while its 33
    /// siblings on the same repository, same webhook, same schedule, were skipped for free.</para>
    ///
    /// <para>🚨 <b>And why it is TWO conditions, not one.</b> Today's re-clone-on-every-delivery is
    /// also, accidentally, the retry loop for the failures <c>StaticRepoImporter.IsContentVerdict</c>
    /// deliberately refuses to call final — an unreachable store, an owner that did not answer, a
    /// hub that went down mid-import. Skipping on "same commit, already attempted" ALONE would make
    /// every one of those wait for the next commit, which on a quiet repository is never: a fix that
    /// strands every self-healing source. So the skip also requires the recorded verdict to be FINAL
    /// at that commit (<see cref="GitHubSyncConfig.LastAttemptWasFinal"/> ←
    /// <see cref="StaticRepoImportResult.VerdictIsFinal"/>) — a preserved node or an
    /// all-content-verdict refusal settles; <c>ImportedWithErrors</c>, a whole-import <c>Failed</c>
    /// and a truncated listing do not.</para>
    ///
    /// <para>The baseline stays untouched, so nothing here weakens the guards above it: the next
    /// NEW commit re-attempts the whole source unscoped, and the GUI's own "Update to latest"
    /// (<c>GitHubSyncService.ReimportAtCommit</c>) never consults this predicate at all.</para>
    /// </summary>
    private static string? SkipReason(GitHubSyncConfig? cfg, string branch, string headSha)
        => ConfigurationSkipReason(cfg, branch) ?? CommitSkipReason(cfg, headSha, declineConditionNow: null, listGapNow: null);

    /// <summary>
    /// What one fan-out reads ONCE besides the configs: the retired-package classifier
    /// (<see cref="RetiredPackageSyncGate"/>) and — only when a candidate carries a recorded decline —
    /// the decline condition as this instance has it now (<see cref="GitHubSyncService.DeclineConditionNow"/>).
    /// A mesh without either reader decides exactly as before.
    /// </summary>
    /// <param name="Retired">Config path + content → the retirement, or null.</param>
    /// <param name="DeclineConditionNow">Recorded outcomes → the condition recomputed under the current
    /// inputs; null when no candidate needed it.</param>
    /// <param name="ListGaps">Config path → the gap the Space's node list has now, for the sources that wait
    /// for a whole list at the delivered commit (<see cref="GitHubSyncService.WaitsForAWholeListAt"/>).</param>
    private sealed record FanOutGate(
        Func<string, GitHubSyncConfig?, RetiredSyncSource?> Retired,
        Func<IEnumerable<ModuleSyncOutcome>?, string?>? DeclineConditionNow,
        ImmutableDictionary<string, string> ListGaps);

    /// <summary>What this instance's identity has sealed, and the newest line above it — read once per
    /// delivery.</summary>
    /// <param name="Identity">This process's framework identity.</param>
    /// <param name="PublishedRoot">The published bundle root the reading was taken under, or null.</param>
    /// <param name="Reading">The seal reading for <paramref name="Identity"/>.</param>
    /// <param name="NewerLine">A newer sealed line this instance does not run, or null.</param>
    private sealed record SealReading(
        string Identity,
        string? PublishedRoot,
        (IReadOnlyList<SealedSource> Sources, SealedReadOutcome Outcome) Reading,
        PublicationLine? NewerLine);

    /// <summary>
    /// The seal reading for this delivery, read on a cancellable <see cref="IoPoolNames.FileSystem"/>
    /// leaf — the same shape <c>GitHubActivityExtensions.PlanRequestedImport</c> uses. The marker walk
    /// touches the bundle share (a network file system on a cluster), so it must stay reachable by the
    /// pool's cancel at a silo stop (MeshWeaver#8791). No configured root reads as
    /// <see cref="SealedReadOutcome.NotConfigured"/> without touching any pool; a mesh with no
    /// <see cref="IoPoolRegistry"/> reads as <see cref="SealedReadOutcome.Unreadable"/>, said once at
    /// Warning, exactly as the activity path does.
    /// </summary>
    private IObservable<SealReading> ReadSeal()
    {
        var identity = PrebuiltAssemblySeeder.LiveFrameworkMvid;
        var publishedRoot = hub.ServiceProvider.GetService<IConfiguration>()
            ?[ShippedPrebuiltBundles.PublishedRootConfigKey];
        if (string.IsNullOrWhiteSpace(publishedRoot))
            return Observable.Return(new SealReading(identity, publishedRoot, ([], SealedReadOutcome.NotConfigured), null));
        if (hub.ServiceProvider.GetService<IoPoolRegistry>() is not { } pools)
        {
            logger?.LogWarning(
                "[SealedSync] no IoPoolRegistry is registered, so the seal under {Root} cannot be read on a "
                + "drained pool — this delivery reads it as unreadable and adopts no prebuilt bytes.",
                publishedRoot);
            return Observable.Return(new SealReading(identity, publishedRoot, ([], SealedReadOutcome.Unreadable), null));
        }
        return pools.Get(IoPoolNames.FileSystem)
            .InvokeBlocking(ct => new SealReading(
                identity,
                publishedRoot,
                SealedPublicationIndex.ReadingFor(publishedRoot, identity, ct, logger),
                SealedPublicationIndex.NewerLineThan(publishedRoot, identity, ct, logger)));
    }

    private IObservable<FanOutGate> GateInputs(
        IReadOnlyCollection<(MeshNode Node, GitHubSyncConfig? Config)> sources, string commit)
    {
        var retired = hub.ServiceProvider.GetService<RetiredPackageSyncGate>() is { } gate
            ? gate.Classifier()
            : Observable.Return<Func<string, GitHubSyncConfig?, RetiredSyncSource?>>((_, _) => null);
        var candidates = sources.Select(s => s.Config).ToList();
        var needsDecline = candidates.Any(c => c?.LastAttemptDeclinedUnder is { Length: > 0 });
        var decline = needsDecline && hub.ServiceProvider.GetService<GitHubSyncService>() is { } sync
            ? sync.DeclineConditionNow(candidates).Select(f => (Func<IEnumerable<ModuleSyncOutcome>?, string?>?)f)
            : Observable.Return<Func<IEnumerable<ModuleSyncOutcome>?, string?>?>(null);
        return retired.Take(1).SelectMany(r => decline.Take(1)
            .SelectMany(d => ListGapsNow(sources, commit).Select(gaps => new FanOutGate(r, d, gaps))));
    }

    /// <summary>One list per Space that waits for a whole one at this commit, and none for any other source.</summary>
    private IObservable<ImmutableDictionary<string, string>> ListGapsNow(
        IEnumerable<(MeshNode Node, GitHubSyncConfig? Config)> sources, string commit)
    {
        var none = ImmutableDictionary.Create<string, string>(StringComparer.Ordinal);
        return sources
            .Where(s => GitHubSyncService.WaitsForAWholeListAt(s.Config, commit))
            .SelectMany(s => ToPushTarget(s.Node) is { } target
                ? new[] { (s.Node.Path, Partition: target.SpacePath.Split('/')[0]) }
                : [])
            .GroupBy(s => s.Partition, StringComparer.Ordinal)
            .Select(waiting => StaticRepoImporter.PartitionListGapNow(hub, waiting.Key)
                .Select(gap => gap is null ? [] : waiting.Select(s => KeyValuePair.Create(s.Path, gap)).ToArray()))
            .ToObservable()
            .Concat()
            .Aggregate(none, (gaps, found) => gaps.AddRange(found));
    }

    /// <summary>
    /// The half of <see cref="SkipReason"/> that is about the CONFIGURATION and no commit — asked
    /// BEFORE the seal gate, because none of these answers can change with the commit that lands.
    /// </summary>
    private static string? ConfigurationSkipReason(GitHubSyncConfig? cfg, string branch)
        => cfg is null ? "config content could not be read"
            : cfg.Direction == SyncDirection.ExportOnly ? "direction is ExportOnly"
            : !string.Equals(cfg.Branch, branch, StringComparison.OrdinalIgnoreCase)
                ? $"branch '{cfg.Branch}' != built branch '{branch}'"
            : null;

    /// <summary>
    /// 🚨 The half of <see cref="SkipReason"/> that is about ONE COMMIT — and it is asked about the
    /// commit that would actually LAND, which since MeshWeaver#3845 is not always the built one.
    ///
    /// <para><b>Why the order matters</b> (review on #4576). Asked about <c>head_sha</c> BEFORE
    /// <see cref="SealedSyncGate.DecideBuild"/>, "already at this commit" skipped a source sitting on
    /// an UNSEALED tip — a Space a person's tip import had put there before the gate existed — so the
    /// delivery that should have brought it back to the sealed commit never reached the gate at all,
    /// and the later per-landing check was unreachable. Asked about <see cref="BuildImport.Commit"/>
    /// instead, the two skips mean what they say: the source already holds the tree that would land,
    /// or it has a final verdict on it.</para>
    /// </summary>
    private static string? CommitSkipReason(
        GitHubSyncConfig? cfg, string commit,
        Func<IEnumerable<ModuleSyncOutcome>?, string?>? declineConditionNow,
        string? listGapNow)
        => cfg is null ? "config content could not be read"
            : IsAlreadyAt(cfg, commit)
                ? "already at this commit"
            // 🚨 Ordered AFTER "already at this commit" on purpose: a converged source keeps
            // reporting the reason it has always reported, so this arm's appearance in a log is
            // itself the signal that a source is settled-but-not-converged.
            // 🚨 #4499 — the SAME predicate the seal reconciler asks, so the two unattended triggers
            // cannot disagree; it also requires the verdict to have been reached under the source's
            // CURRENT configuration, so an operator's correction re-attempts at the same commit.
            : GitHubSyncService.HasFinalVerdictAt(cfg, commit)
                ? $"already attempted at this commit with a final verdict ('{cfg.LastSyncOutcome}') — "
                  + "re-reading the same bytes under the same configuration re-derives it; a new "
                  + "commit or an edit of the source re-attempts"
            // MeshWeaver#10356 — the deletions of this commit wait for a whole list. While it has a gap, another
            // import would fetch the repository and leave them out again. Once it is whole, one import makes
            // up for them; so does one that may land a declined module.
            : GitHubSyncService.WaitsForAWholeListAt(cfg, commit)
                ? listGapNow is { } gap && (cfg.LastAttemptDeclinedUnder is null || DeclineStillHolds(cfg, commit, declineConditionNow))
                    ? $"already imported at this commit but for its deletions, and the list of the Space's nodes is still incomplete ({gap})"
                    : null
            // 🚨 MeshWeaver#8020 — a decline waits for what blocks it, never for the next pass. The
            // reconcile used to re-fetch a declined commit (and mint an Activity) every 10 minutes
            // on every replica; it is re-attempted only once the condition it was declined under
            // (the running platform, the newer platform, a dependency's loaded version) changes.
            : DeclineStillHolds(cfg, commit, declineConditionNow)
                ? $"already declined at this commit under the condition that still holds "
                  + $"('{cfg.LastAttemptDeclinedUnder}') — a roll, a dependency activation, a new commit "
                  + "or an edit of the source re-attempts"
            : null;

    private static bool DeclineStillHolds(
        GitHubSyncConfig cfg, string commit, Func<IEnumerable<ModuleSyncOutcome>?, string?>? declineConditionNow)
        => declineConditionNow is not null
           && GitHubSyncService.HasDeclineVerdictAt(cfg, commit, declineConditionNow(cfg.ModuleOutcomes));

    /// <summary>Whether a source already holds the content of <paramref name="commit"/> — the
    /// "already at this commit" half of <see cref="CommitSkipReason"/>, named so the loop can ask the
    /// same question when it decides whether a skip is a HOLD to record.</summary>
    private static bool IsAlreadyAt(GitHubSyncConfig? cfg, string commit)
        => cfg is not null
           && (SealedSyncGate.SameCommit(cfg.LastSyncCommitSha, commit)
               || string.Equals(cfg.LastSyncCommitSha, commit, StringComparison.OrdinalIgnoreCase));

    /// <summary>Maps a config node path (<c>{space}/_GitSync</c> or <c>{space}/_GitSync/{sourceId}</c>)
    /// to the Space + source id it configures.</summary>
    internal static PushTarget? ToPushTarget(MeshNode configNode)
    {
        var parts = configNode.Path.Split('/');
        var idx = Array.IndexOf(parts, GitHubSyncService.ConfigId);
        if (idx <= 0)
            return null;
        var space = string.Join('/', parts[..idx]);
        var sourceId = idx == parts.Length - 1 ? null : string.Join('/', parts[(idx + 1)..]);
        var userId = configNode.CreatedBy is { Length: > 0 } creator ? creator : WellKnownUsers.System;
        return new PushTarget(space, sourceId, userId);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The full <c>GitHubSyncConfig</c> node set, queried under the SYSTEM identity. The webhook
    /// HTTP request is anonymous — its authorization is the verified HMAC signature — and
    /// <c>_GitSync</c> satellites are not anonymous-readable, so an ambient-identity query
    /// silently matches nothing on an access-gated portal (the DevLogin test fallback masked
    /// exactly this). Same identity model as the write path below.
    /// </summary>
    /// <remarks>
    /// 🚨 TWO silent-drop guards, both of which this read shipped without and both of which cost
    /// spaces their updates (#1326: 9 of 43 permanently stale while every webhook reported success).
    ///
    /// <para><b>Complete(), not a page.</b> The query carries no <c>path:</c> and no
    /// <c>namespace:</c>, so on Postgres it is the UNPINNED shape served by the cross-schema
    /// fan-out — which answers a request that states no limit with the 50 most recently modified
    /// rows. This is a fan-out over EVERY configured sync source: a config that falls out of that
    /// window is not "missing from a list", it is a Space that never syncs again. Worse, it is
    /// self-reinforcing — a successful sync rewrites the config node (<c>RecordSeenCommit</c>), so
    /// the spaces that DID update stay in the window and the stragglers sink further out of it,
    /// which is exactly the "the same 9 every time, each a different number of commits behind"
    /// signature. Same defect as #1216 one caller over.</para>
    ///
    /// <para><b>Initial, not just the first emission.</b> A bare <c>Take(1)</c> can capture a
    /// pre-Initial emission and export the fan-out as an EMPTY candidate set — observed on a live
    /// instance and already guarded this way in <c>GitHubSyncService</c>. Filtering on
    /// <see cref="QueryChangeType.Initial"/> waits for the snapshot the fan-out is asking for.</para>
    /// </remarks>
    private IObservable<QueryResultChange<MeshNode>> QueryConfigNodesAsSystem()
    {
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        // RunAsSystem, never `Observable.Using(() => ImpersonateAsSystem(), …)` — store and restore
        // of the identity must land on the same thread (AGENTS.md; #1790).
        return accessService.RunAsSystem(() => meshService
            .Query<MeshNode>(MeshQueryRequest
                // Every {Space}/_GitSync config — the webhook cannot know which space a push
                // belongs to until it has read them all, so mesh-wide by nature (#3202).
                .FromQuery(MeshWideQuery.OfType(GitHubSyncService.ConfigNodeType))
                .Complete())
            .Where(c => c.ChangeType == QueryChangeType.Initial)
            .Take(1));
    }

    // ── workflow_run → build-completion record ───────────────────────────────

    /// <summary>
    /// 🚨 <b>The <c>workflow_run</c> triggers under which the repository's CONTENT CI is eligible to
    /// publish — an ALLOW-LIST, so an event name nobody has considered is REFUSED rather than
    /// admitted.</b> This is HOW the workflow started, never evidence of WHAT it checked; the
    /// independent <see cref="IsRepositoryContentWorkflow"/> guard supplies that identity. A
    /// deny-list here fails open: the next trigger GitHub invents would publish.
    ///
    /// <para><b>Why each one is admitted.</b>
    /// <list type="bullet">
    /// <item><c>push</c> — the branch moved and its content CI ran. The original case.</item>
    /// <item><c>repository_dispatch</c> — GitHub only ever runs a dispatched workflow from the
    /// DEFAULT branch, and the run's <c>head_sha</c> is that branch's tip. This is how the CONTENT
    /// CI re-verifies every satellite after a platform release: no commit to push, the same tree, a
    /// genuine green verdict on it.</item>
    /// <item><c>schedule</c> — the content CI's scheduled self-check; a cron run only exists on the
    /// default branch. An unrelated scheduled workflow is rejected by workflow identity.</item>
    /// <item><c>workflow_dispatch</c> — may target ANY ref, so it is admitted here and
    /// DISCRIMINATED by the head_branch check. Aimed at the default branch it is a manual
    /// re-verification of that tree — and the only recovery lever when a merge burst cancelled the
    /// push-triggered run.</item>
    /// </list></para>
    ///
    /// <para><b>Deliberately NOT admitted.</b> <c>pull_request</c> / <c>pull_request_target</c> are
    /// green UNMERGED code; <c>dynamic</c> is GitHub's Copilot reviewer, which completes green on the
    /// default branch and is not a build at all; anything unknown fails closed. <c>merge_group</c> is
    /// absent ON PURPOSE — a queue run's <c>head_branch</c> is the temporary
    /// <c>gh-readonly-queue/{base}/pr-{n}-{sha}</c> ref (measured on this repository's own queue,
    /// 2026-09-02), so the head_branch guard already rejects it and an entry here would be a line no
    /// test could reach.</para>
    ///
    /// <para>🚨 <b>The measurement that widened this (2026-09-02,
    /// <c>Systemorph/MeshWeaver.Plugins#1194</c>).</b> The test was <c>event == "push"</c> alone, and
    /// it DISCARDED REAL PUBLISH SIGNALS. <c>Systemorph/MeshWeaver.Reinsurance</c>'s <c>main</c> built
    /// green three times at <c>636ebd5</c> — 11:17, 12:27 and 12:55Z — every one of them
    /// <c>event=repository_dispatch</c> (the release-follow lane, which rebuilds every module against
    /// a new platform pin without a commit to push). All three were dropped here, and
    /// <c>Underwriting/_GitSync</c> on <c>memex.systemorph.com</c> sat <b>38 h</b> behind a merged
    /// main while the webhook was armed and healthy and every delivery answered 200 OK — no error, no
    /// warning, nothing to grep. (The other half of that incident was a genuinely red push lane,
    /// where this gate behaved correctly and is meant to.)</para>
    ///
    /// <para>🚨 Before #3978 this allow-list and the branch check were the WHOLE decision. A green
    /// scheduled PR updater therefore published a red repository tree twenty times, and a green
    /// push-triggered chart check could do the same. The workflow-path guard is deliberately not
    /// folded into this trigger predicate: HOW and WHAT are independent payload facts and each must
    /// fail closed.</para>
    ///
    /// <para><b>An accepted re-verification of unchanged content must not cause churn.</b> A source
    /// already sitting on the built sha is skipped by <see cref="SkipReason"/>. 🚨 That claim was
    /// FALSE for two years for a source whose import did not converge, because
    /// <c>lastSyncCommitSha</c> is deliberately held back there. #3945 supplies the separate
    /// "already attempted these exact bytes with a final verdict" arm. Dropping <c>schedule</c> or
    /// <c>repository_dispatch</c> would lose genuine content-CI signals; the trigger set remains
    /// broad, while #3978 independently proves which workflow may carry the verdict.</para>
    /// </summary>
    private static readonly ImmutableHashSet<string> PublishSignalTriggers =
        ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            "push", "repository_dispatch", "schedule", "workflow_dispatch");

    /// <summary>The admitted triggers as log copy — ordered so the line is stable, built once so the
    /// rejection log cannot drift from the set it is reporting.</summary>
    private static readonly string PublishSignalTriggerList =
        string.Join(", ", PublishSignalTriggers.OrderBy(t => t, StringComparer.Ordinal));

    /// <summary>
    /// Whether a <c>workflow_run</c> trigger is eligible to carry a content-CI verdict.
    /// Fail-closed: an empty, missing or unrecognised event name is NOT eligible.
    /// </summary>
    /// <remarks>See <see cref="PublishSignalTriggers"/> for why each admitted trigger is admitted,
    /// and for the 2026-09-02 measurement that replaced the single-value <c>== "push"</c> test.</remarks>
    internal static bool IsPublishSignalTrigger(string? runEvent)
        => runEvent is { Length: > 0 } && PublishSignalTriggers.Contains(runEvent);

    /// <summary>
    /// Whether a run's <c>head_branch</c> IS the repository's default branch — the second, independent
    /// guard, and the one that discriminates the admitted triggers that can target any ref. Fail-closed:
    /// a payload whose branch or default branch cannot be read is not publishable.
    /// </summary>
    internal static bool IsDefaultBranchBuild(string? headBranch, string? defaultBranch)
        => headBranch is { Length: > 0 } && defaultBranch is { Length: > 0 }
           && string.Equals(headBranch, defaultBranch, StringComparison.OrdinalIgnoreCase);

    /// <summary>The conventional content-CI path every GitSync repository uses. The node-repo
    /// scaffold and the shared gate both own this filename, so it is a repository contract rather
    /// than a display name a maintainer can casually edit.</summary>
    internal const string StandardContentWorkflowPath = ".github/workflows/ci.yml";

    /// <summary>Core predates the node-repo convention and is one of the platform exceptions.</summary>
    internal const string CoreContentWorkflowPath = ".github/workflows/dotnet-test.yml";

    /// <summary><c>Systemorph/Memex</c> — the deployment-configuration repository whose
    /// <c>mesh/Deployments</c> tree two portals sync — predates the convention exactly as core does,
    /// and its content CI is <c>Memex Build</c>.</summary>
    internal const string MemexContentWorkflowPath = ".github/workflows/build.yml";

    /// <summary>
    /// 🚨 <b>The platform's OWN repositories whose content CI predates the node-repo convention.</b>
    /// These are DECLARATIONS, not special cases: the fleet ships the platform, so the fact "this
    /// repository's content CI is at P" travels with the platform rather than waiting for every
    /// portal's configuration to be edited. An override under
    /// <see cref="GitHubContentWorkflowOptions"/> still wins, for a repository the platform does not
    /// know about.
    ///
    /// <para><b>Measured 2026-09-11, with the denominator.</b> Nine repositories hold an
    /// <c>Admin/_Build/{owner}.{repo}</c> record — the same nine on memex.meshweaver.cloud and on
    /// memex.systemorph.com, both listings <c>truncated:false</c>. Eight satisfy the convention or
    /// core's exception. The ninth, <c>Systemorph/Memex</c>, has NO <c>.github/workflows/ci.yml</c>
    /// at all (its workflows are <c>build.yml</c>, <c>config-key-coverage.yml</c>,
    /// <c>deploy-drift.yml</c>, <c>helm-release.yml</c>, <c>image-pins.yml</c>, <c>smoke.yml</c>) —
    /// so on the convention alone every one of its deliveries would be refused and
    /// <c>Deployments/_GitSync</c> would freeze on BOTH portals, silently, which is precisely the
    /// MeshWeaver.Plugins#1194 shape #3978 exists to avoid recreating.</para>
    /// </summary>
    private static readonly ImmutableArray<(RepoIdentity Repository, string Path)> PlatformContentWorkflows =
    [
        (new RepoIdentity("Systemorph", "MeshWeaver"), CoreContentWorkflowPath),
        (new RepoIdentity("Systemorph", "Memex"), MemexContentWorkflowPath),
    ];

    /// <summary>Where a repository's content-CI path came from — the third state made nameable.</summary>
    internal enum ContentWorkflowSource
    {
        /// <summary>A deployment declared it under <c>GitHub:ContentWorkflows:Repositories</c>.</summary>
        Configured,

        /// <summary>The platform declares it for one of its own repositories
        /// (<see cref="PlatformContentWorkflows"/>).</summary>
        Platform,

        /// <summary>Nobody declared anything: the node-repo CONVENTION is being presumed. Correct for
        /// every repository whose CI calls the shared <c>node-repo-validate</c> lane, because that
        /// lane's <c>check-content-ci-path.py</c> reds if the file moves — and a PRESUMPTION for
        /// anything else, which is why a refusal under this source is reported differently.</summary>
        Convention,
    }

    /// <summary>One repository's content-CI path and where that path came from.</summary>
    internal sealed record ContentWorkflowDeclaration(string Path, ContentWorkflowSource Source);

    /// <summary>
    /// The one workflow whose green verdict proves a repository's CONTENT, <b>and where that claim
    /// comes from</b>. A trigger says why a workflow ran; it does not say what that workflow
    /// checked. GitHub sends the stable workflow file path in every <c>workflow_run</c> payload, so
    /// identity is keyed on that path rather than on the mutable display name.
    ///
    /// <para>🚨 <b>Returning the SOURCE, not just the path, is the point.</b> A bare path collapses
    /// "this deployment declared <c>ci.yml</c>" into "nobody declared anything and <c>ci.yml</c> was
    /// presumed" — the same two-answers-in-one shape as the trigger proxy #3978 removed, one level
    /// down. They must stay apart because they have OPPOSITE failure modes: a refusal under a
    /// declaration is routine (some other workflow finished green), while a refusal under a
    /// presumption may be a repository whose content CI is somewhere else entirely and whose every
    /// Space is therefore frozen. <see cref="ReportRefusedWorkflow"/> is what acts on the
    /// difference.</para>
    ///
    /// <para>Fail-closed by construction: a repository with no workflow at its expected path has no
    /// automatic publish signal — exactly like a repository with no content CI at all. An unrelated
    /// green workflow can never stand in for it.</para>
    /// </summary>
    internal static ContentWorkflowDeclaration ContentWorkflowFor(
        RepoIdentity repository,
        IEnumerable<GitHubContentWorkflow>? overrides = null)
    {
        var configured = overrides?.FirstOrDefault(entry =>
            GitHubRepoIdentityResolver.Parse(entry.Repository)?.Matches(repository) == true
            && !string.IsNullOrWhiteSpace(entry.Path));
        if (configured is not null)
            return new ContentWorkflowDeclaration(configured.Path.Trim(), ContentWorkflowSource.Configured);
        foreach (var (declared, path) in PlatformContentWorkflows)
            if (declared.Matches(repository))
                return new ContentWorkflowDeclaration(path, ContentWorkflowSource.Platform);
        return new ContentWorkflowDeclaration(
            StandardContentWorkflowPath, ContentWorkflowSource.Convention);
    }

    /// <summary>The path <see cref="ContentWorkflowFor"/> resolves, without its source.</summary>
    internal static string ExpectedContentWorkflowPath(
        RepoIdentity repository,
        IEnumerable<GitHubContentWorkflow>? overrides = null)
        => ContentWorkflowFor(repository, overrides).Path;

    /// <summary>Whether this run is the repository's declared-by-convention content CI. Paths are
    /// Git paths and therefore compared case-sensitively; a missing path means nothing was proved.</summary>
    internal static bool IsRepositoryContentWorkflow(
        RepoIdentity repository,
        string? workflowPath,
        IEnumerable<GitHubContentWorkflow>? overrides = null)
        => workflowPath is { Length: > 0 }
           && string.Equals(
               workflowPath,
               ExpectedContentWorkflowPath(repository, overrides),
               StringComparison.Ordinal);

    /// <summary>
    /// A verified <c>workflow_run</c> → the repository's <see cref="BuildCompletion"/> node.
    ///
    /// <para>GitSync records a FACT and stops there: "repo X built green at sha Y". It does not know
    /// or care who is listening. Consumers — today the plugin catalog — SUBSCRIBE to the node's
    /// stream and decide for themselves whether anything they care about actually changed. That
    /// keeps the two sides decoupled at compile time (the node's content type lives in
    /// MeshWeaver.Graph, which both reference) and means a second consumer costs nothing here.</para>
    ///
    /// <para><b>Only a completed, successful CONTENT-CI run is recorded.</b> A failed or cancelled run may still
    /// have produced artifacts; writing that as a build completion is how a broken build reaches
    /// consumers. Every green run of that one workflow rewrites the node — including doc-only
    /// commits, reverts, and re-runs of an unchanged tree — because deciding "did anything change"
    /// needs content identity, which is the consumer's business, not the webhook's. Green probes,
    /// deploys, chart checks and PR updaters prove no content and are ignored.</para>
    ///
    /// <para><b>Three independent guards decide "is this a publish signal".</b> The run's TRIGGER must
    /// be one of <see cref="PublishSignalTriggers"/> (an allow-list — unknown events fail closed),
    /// its <c>head_branch</c> must be the repository's default branch
    /// (<see cref="IsDefaultBranchBuild"/>), AND the run's stable workflow file path must be that
    /// repository's content CI (<see cref="IsRepositoryContentWorkflow"/>). None subsumes another:
    /// trigger is HOW it ran, branch is WHICH tree, and workflow path is WHAT it proved.</para>
    ///
    /// <para>Written under the SYSTEM identity: the webhook request is anonymous (its authorization
    /// is the verified HMAC signature), so an ambient-identity write would be refused on an
    /// access-gated portal. Same identity model as the issue upsert and the push auto-update.</para>
    /// </summary>
    private IObservable<WebhookOutcome> ProcessWorkflowRun(JsonElement payload)
    {
        var action = GetString(payload, "action");
        if (!string.Equals(action, "completed", StringComparison.OrdinalIgnoreCase))
            return Refused("action", $"the delivery's action is '{action}', not 'completed'");
        if (!payload.TryGetProperty("workflow_run", out var run) || run.ValueKind != JsonValueKind.Object)
        {
            // A signed, completed delivery with no run object is a malformed payload, not a routine
            // refusal — nothing can be recorded and nothing else will say so (#9506).
            logger?.LogWarning(
                "workflow_run webhook: a completed delivery carried no 'workflow_run' object — no build record.");
            return Refused("payload", "the delivery carries no 'workflow_run' object");
        }
        var conclusion = GetString(run, "conclusion");
        if (!string.Equals(conclusion, "success", StringComparison.OrdinalIgnoreCase))
            return Refused("conclusion", $"the run concluded '{conclusion}', not 'success'");

        // 🚨 #9506: the two guards below refused at Debug, so an instance logging at Warning showed
        // nothing when a green run of the repository's OWN content CI on its default branch recorded
        // no build. Refusing other workflows, or the content CI on another branch, is routine and stays
        // at Debug; refusing THIS shape — or a payload whose branch cannot be read — is not.
        var hasRepoUrl = TryGetRepoUrl(payload, out var repoUrl);
        var headBranch = GetString(run, "head_branch") ?? "";
        var defaultBranch = payload.TryGetProperty("repository", out var repoElement)
                            && repoElement.ValueKind == JsonValueKind.Object
            ? GetString(repoElement, "default_branch") ?? ""
            : "";
        // Evaluated only where the trigger guard refuses: every admitted delivery parses its target once, below.
        bool IsContentCiOnDefaultBranch() => hasRepoUrl
            && IsDefaultBranchBuild(headBranch, defaultBranch)
            && GitHubRepoIdentityResolver.Parse(repoUrl) is { } guardTarget
            && IsRepositoryContentWorkflow(guardTarget, GetString(run, "path"), contentWorkflows);

        // 🚨 The run must be a build of THE DEFAULT BRANCH'S OWN TREE, expressed as an ALLOW-LIST of
        // triggers (see PublishSignalTriggers) — never a deny-list. `workflow_run` fires for far more
        // than the repo's content CI: measured on the education hook, GitHub's own Copilot reviewer
        // arrives as action=completed / conclusion=success with event="dynamic", and every
        // `pull_request` run of the content workflow arrives green too. Those are green builds of code
        // the default branch has not accepted; importing on one would publish a feature branch. The
        // branch check below catches most of them, but only because a PR's head_branch is its source
        // branch — filtering on the trigger states the actual requirement instead of relying on that
        // coincidence.
        var runEvent = GetString(run, "event") ?? "";
        if (!IsPublishSignalTrigger(runEvent))
        {
            var reason = $"the run was triggered by '{runEvent}', which is not a publish trigger "
                         + $"(admitted: {PublishSignalTriggerList})";
            if (IsContentCiOnDefaultBranch())
                logger?.LogWarning(
                    "workflow_run webhook for {Repo}: green content-CI run '{Workflow}' on the default branch "
                    + "'{Branch}' records NO build — refused by the trigger guard: {Reason}.",
                    repoUrl, GetString(run, "name"), headBranch, reason);
            else
                logger?.LogDebug(
                    "workflow_run webhook: green '{Workflow}' run was triggered by '{Event}', which is not a "
                    + "build of the default branch's own tree (admitted: {Admitted}) — not a publish signal.",
                    GetString(run, "name"), runEvent, PublishSignalTriggerList);
            return Refused("trigger", reason);
        }

        if (!hasRepoUrl)
        {
            logger?.LogWarning(
                "workflow_run webhook: green '{Workflow}' run carried no readable repository "
                + "(full_name / html_url) — no build record.", GetString(run, "name"));
            return Refused("repository", "the delivery carries no readable repository full_name or html_url");
        }

        // 🚨 Only the DEFAULT branch's green builds are publishable — the SECOND, INDEPENDENT guard,
        // deliberately not folded into the trigger check above. A PR-branch run is green UNMERGED
        // code — recording it would make the plugin-update watcher offer (or, for an opted-in record,
        // unattended-install) content the default branch never accepted, at that branch's sha
        // (Copilot catch). Fail closed: no branch match, no record — a payload whose branch we cannot
        // read must not become an update either. This is also what discriminates the one admitted
        // trigger that can target any ref (`workflow_dispatch`), and what already rejects a
        // merge-queue run, whose head_branch is the temporary `gh-readonly-queue/…` ref.
        if (!IsDefaultBranchBuild(headBranch, defaultBranch))
        {
            var unreadable = headBranch.Length == 0 || defaultBranch.Length == 0;
            // Name EVERY unreadable field (#9689): with both absent, naming only the first sends the
            // reader to fix one field and find the refusal unchanged.
            var missing = (headBranch.Length == 0, defaultBranch.Length == 0) switch
            {
                (true, true) => "head_branch and repository.default_branch are",
                (true, false) => "head_branch is",
                _ => "repository.default_branch is",
            };
            var reason = unreadable
                ? $"the run cannot be matched to the default branch: {missing} missing from the payload"
                : $"the run's head_branch '{headBranch}' is not the repository's default branch '{defaultBranch}'";
            if (unreadable)
                // Unreadable is the absence of evidence, never a routine refusal.
                logger?.LogWarning(
                    "workflow_run webhook for {Repo}: green '{Workflow}' run cannot be matched to the default "
                    + "branch — head_branch '{Branch}', repository.default_branch '{Default}' ({Missing} "
                    + "missing from the payload) — no build record.",
                    repoUrl, GetString(run, "name"), headBranch, defaultBranch, missing);
            else
                logger?.LogDebug(
                    "workflow_run webhook for {Repo}: green build on '{Branch}' is not the default branch "
                    + "('{Default}') — not publishable, no build record.", repoUrl, headBranch, defaultBranch);
            return Refused("branch", reason);
        }

        var headSha = GetString(run, "head_sha") ?? "";
        if (headSha.Length == 0)
        {
            logger?.LogWarning("workflow_run webhook for {Repo} carried no head_sha — ignoring.", repoUrl);
            return Refused("head_sha", "the run carries no head_sha");
        }

        if (GitHubRepoIdentityResolver.Parse(repoUrl) is not { } target)
        {
            logger?.LogWarning(
                "workflow_run webhook carried a repository url that cannot be parsed to owner/repo: '{Repo}'.",
                repoUrl);
            return Refused("repository", $"the repository url '{repoUrl}' cannot be parsed to owner/repo");
        }
        var (owner, repo) = (target.Owner, target.Repo);

        // 🚨 A trigger is only HOW the workflow started. It says nothing about WHAT the workflow
        // proved. A scheduled PR updater and a push-triggered chart check both used to pass the two
        // guards above and overwrite BuildCompletion even while the repository's content CI was
        // red (#3978). The workflow FILE is the repository-level identity: display names are mutable,
        // while the fleet's content-CI path is part of the node-repo contract.
        var workflowPath = GetString(run, "path");
        var declaration = ContentWorkflowFor(target, contentWorkflows);
        if (!IsRepositoryContentWorkflow(target, workflowPath, contentWorkflows))
        {
            if (string.IsNullOrWhiteSpace(workflowPath))
            {
                // "The payload did not say WHAT ran" is its own answer and always deserves a human:
                // it is not a refusal on the evidence, it is the absence of evidence.
                logger?.LogWarning(
                    "workflow_run webhook for {Repo}: green '{Workflow}' run carried no workflow path, "
                    + "so it cannot be verified as the repository content CI at '{Expected}' — no build record.",
                    repoUrl, GetString(run, "name"), declaration.Path);
                return Refused("workflow", $"the run carries no workflow path, so it cannot be verified "
                                           + $"as the content CI at '{declaration.Path}'");
            }
            return ReportRefusedWorkflow(
                    target, repoUrl, GetString(run, "name"), workflowPath, declaration)
                .Select(_ => new WebhookOutcome(0,
                    $"workflow: '{workflowPath}' is not this repository's content CI '{declaration.Path}'"));
        }

        var completion = new BuildCompletion
        {
            RepositoryUrl = repoUrl,
            Branch = GetString(run, "head_branch") ?? "",
            HeadSha = headSha,
            WorkflowName = GetString(run, "name"),
            // The path the run was ADMITTED on, not the name it happens to display. This is what
            // lets a later refusal tell "this repository's content CI has never been seen" from
            // "some other workflow finished green" — see ReportRefusedWorkflow.
            WorkflowPath = workflowPath,
            RunId = GetLong(run, "id"),
            RunNumber = GetLong(run, "run_number"),
            CompletedAtUtc = GetDate(run, "updated_at"),
            Conclusion = "success",
        };

        var path = BuildCompletion.PathFor(owner, repo);
        var slash = path.LastIndexOf('/');
        var node = new MeshNode(path[(slash + 1)..], path[..slash])
        {
            NodeType = BuildCompletion.NodeType,
            Name = $"{owner}/{repo} build",
            State = MeshNodeState.Active,
            Content = completion,
        };

        logger?.LogInformation(
            "workflow_run webhook ({Repo}@{Branch} {Sha}, {Workflow} #{RunNumber}) → recording build completion at {Path}.",
            repoUrl, completion.Branch, headSha, completion.WorkflowName, completion.RunNumber, path);

        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        // Off-router issuing: the webhook processor holds the DI root mesh hub — a target-less
        // CreateOrUpdateNodeRequest posted there runs on the router (ROUTER_TRAFFIC).
        return Observable.Using(
                () => accessService.ImpersonateAsSystem(),
                _ => hub.NodeOperationIssuingHub()
                    .Observe<CreateOrUpdateNodeResponse>(new CreateOrUpdateNodeRequest(node)).FirstAsync())
            .SelectMany(d =>
            {
                if (!d.Message.Success)
                {
                    // Never throw: GitHub retries a non-2xx delivery, so a write failure would turn
                    // into a delivery storm. Surface it and report "nothing recorded".
                    //
                    // 🚨 The line NAMES WHAT THE DROP COST, because nothing else will (#3374). The
                    // comment below states the invariant this path breaks — the record and the sync
                    // "hang off this one green-build event so they cannot disagree about what
                    // shipped" — and here they disagree: neither happened, GitHub is answered 200 so
                    // it will not redeliver, and no other lane retries this. A reader who finds only
                    // "recording … failed" has to derive all of that from the source; 154 of these
                    // were logged on memex-cloud in one week and every one of them cost that
                    // derivation. The sibling failure path below already states its outcome
                    // ("recorded, but triggering the sync failed"); this one now meets the same bar.
                    logger?.LogWarning(
                        "Recording build completion at {Path} failed: {Error}. The green build of "
                        + "{Repo} at {Sha} is NOT recorded AND the sync it authorises did NOT run. "
                        + "GitHub is answered 200, so there is no redelivery, and nothing retries "
                        + "this elsewhere — the build fact is lost unless someone replays it.",
                        path, d.Message.Error, repoUrl, headSha);
                    // 🚨 …and now the fact is KEPT rather than only mourned (#3374). The warning
                    // above is the floor, not the record: on memex-cloud the ATTEMPT is logged at
                    // Information and Information is not emitted, so 154 of these in one week had
                    // no denominator at all. The node is queryable, survives the pod, and carries
                    // the payload verbatim, so the lost build can be REPLAYED.
                    //
                    // Still returns 0 and still answers GitHub 200 — recording the miss must not
                    // change the delivery's outcome, and a non-2xx is the redelivery storm the
                    // comment above exists to avoid.
                    return RecordMissedBuildFact(target, completion, d.Message.Error)
                        .Select(_ => new WebhookOutcome(0, $"write: recording the build failed: {d.Message.Error}"));
                }
                // 🚨 The build record is a FACT for its consumers (the plugin catalog). It no longer
                // triggers an import (policy sources-sync-on-push): the PUSH that started this build
                // already brought the sources, and a green build of an OLDER commit finishing after a
                // newer push had landed would have moved the Space backwards. A red build therefore
                // holds nothing either — see ProcessPush.
                return Observable.Return(new WebhookOutcome(1, null));
            });
    }

    /// <summary>A <c>workflow_run</c> refusal: nothing recorded, and the guard that said no.</summary>
    private static IObservable<WebhookOutcome> Refused(string guard, string detail)
        => Observable.Return(new WebhookOutcome(0, $"{guard}: {detail}"));

    /// <summary>
    /// Keeps a green build the mesh refused to record, at
    /// <c>Admin/_MissedBuild/{owner}.{repo}</c> (Systemorph/MeshWeaver#3374).
    ///
    /// <para><b>Never fails the delivery.</b> Every outcome — a refusal, a throw — is logged and
    /// swallowed. This runs on a path that has ALREADY lost the build fact; turning that into a
    /// non-2xx would trade a silent loss for the redelivery storm the caller's comment exists to
    /// avoid, and turning it into a throw would lose the caller's own warning too.</para>
    ///
    /// <para>🚨 <b>It shares a failure domain with the write that just failed, and says so.</b>
    /// This is a different node with a different owning hub, so it survives the per-node faults
    /// actually observed (an owner returning no verdict; initial state not arriving) — but a
    /// cluster-wide fault takes both. When it does, the log line is all that is left, which is why
    /// the refusal below is logged at Warning naming what is now unrecorded, rather than counted as
    /// a success.</para>
    /// </summary>
    private IObservable<System.Reactive.Unit> RecordMissedBuildFact(
        RepoIdentity target, BuildCompletion completion, string? error)
    {
        var path = MissedBuildFact.PathFor(target.Owner, target.Repo);
        var slash = path.LastIndexOf('/');
        var node = new MeshNode(path[(slash + 1)..], path[..slash])
        {
            NodeType = MissedBuildFact.NodeType,
            Name = $"{target.Owner}/{target.Repo} missed build",
            State = MeshNodeState.Active,
            Content = MissedBuildFact.For(completion, error, DateTimeOffset.UtcNow),
        };

        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        return Observable.Using(
                () => accessService.ImpersonateAsSystem(),
                _ => hub.NodeOperationIssuingHub()
                    .Observe<CreateOrUpdateNodeResponse>(new CreateOrUpdateNodeRequest(node))
                    .FirstAsync())
            .Select(r =>
            {
                if (r.Message.Success)
                    logger?.LogInformation(
                        "Missed build fact for {Repo} at {Sha} recorded at {Path} — replay it from "
                        + "there, or let the next green build of the same workflow supersede it.",
                        completion.RepositoryUrl, completion.HeadSha, path);
                else
                    logger?.LogWarning(
                        "Could not record the missed build fact at {Path} either: {Error}. The "
                        + "green build of {Repo} at {Sha} is now recorded NOWHERE — this log line "
                        + "is the only remaining witness.",
                        path, r.Message.Error, completion.RepositoryUrl, completion.HeadSha);
                return System.Reactive.Unit.Default;
            })
            .Catch((Exception ex) =>
            {
                logger?.LogWarning(ex,
                    "Could not record the missed build fact at {Path} either. The green build of "
                    + "{Repo} at {Sha} is now recorded NOWHERE — this log line is the only "
                    + "remaining witness.",
                    path, completion.RepositoryUrl, completion.HeadSha);
                return Observable.Return(System.Reactive.Unit.Default);
            });
    }

    /// <summary>
    /// 🚨 <b>The positive signal for the one failure mode this gate can cause: a SILENT freeze.</b>
    ///
    /// <para>#3978 made the repository's own content CI the publish signal, which is correct and
    /// which has exactly one way to go wrong — the platform expects a path the repository does not
    /// use. Then every delivery is refused, GitHub is answered 200, every Space that syncs the
    /// repository stops advancing, and nothing says so. That is MeshWeaver.Plugins#1194 verbatim,
    /// whose ENTIRE cost was that 38 h of deliveries all reported success while nothing arrived. A
    /// gate whose failure is indistinguishable from its success is not a gate.</para>
    ///
    /// <para><b>The report is CONDITIONED, because an unconditional one would be noise and noise is
    /// how a real line gets missed.</b> Refusing a green run is the NORMAL case: core refuses ~200 a
    /// day (Chart Gate, Hosting Operator, the synthetic probe), and the <c>*/10</c> PR-updater cron
    /// alone is 144 a day in three satellites. Two facts narrow it to the shape that is actually an
    /// outage:</para>
    /// <list type="number">
    ///   <item><b>Does anything sync this repository?</b> No sync config ⇒ no Space can be frozen,
    ///   so the refusal cost nothing. Matched on the STORED url only — no canonical resolution, and
    ///   deliberately not <see cref="ConfigsTargeting"/>, whose zero-match Warning would then fire
    ///   on every refused run of every repository this mesh does not sync.</item>
    ///   <item><b>Has the expected content CI EVER been accepted for it?</b> Read off
    ///   <see cref="BuildCompletion.WorkflowPath"/> — the path the last accepted run was admitted
    ///   on. If it equals what is expected today, the content CI exists and is arriving, and this
    ///   refusal is some other workflow finishing green. If it does not — or there is no record at
    ///   all — the mesh has never once identified this repository's content CI.</item>
    /// </list>
    ///
    /// <para>So the Warning fires exactly when a repository the mesh SYNCS has had a publishable
    /// green run refused while no run has ever been accepted at the expected path, and it SELF-
    /// CLEARS the moment one is: the repository's next genuine content-CI build writes the path and
    /// every later refusal drops back to Debug. It is the same read the gate itself makes, so the
    /// two cannot disagree.</para>
    ///
    /// <para><b>The residual, stated rather than implied.</b> A repository that has already
    /// published, and THEN moves its content CI, keeps a record whose path still equals the expected
    /// one, so this stays quiet. That case is covered a layer up instead: the shared
    /// <c>node-repo-validate</c> lane runs <c>check-content-ci-path.py</c> against every satellite's
    /// tree, so moving the file reds that repository's own CI, and
    /// <c>CoreContentCiRemainsAtThePublishSignalPath</c> does the same for core. Neither covers a
    /// repository that calls neither — which is why <see cref="PlatformContentWorkflows"/> declares
    /// those rather than leaving them to the convention.</para>
    ///
    /// <para>Reactive end-to-end and never faulting: this runs on a delivery that has already
    /// decided its outcome, so a failure to REPORT must not change that outcome (and must not turn
    /// a 200 into the redelivery storm a non-2xx would cause).</para>
    /// </summary>
    /// <param name="target">The repository the refused run belongs to.</param>
    /// <param name="repoUrl">Its url, as the log lines name it.</param>
    /// <param name="workflowName">The refused run's display name — copy for the log line only.</param>
    /// <param name="actualPath">The refused run's stable workflow path.</param>
    /// <param name="declaration">The path expected for this repository, and where that came from.</param>
    /// <returns>Always one <c>Unit</c>; the refusal itself is the caller's answer.</returns>
    private IObservable<System.Reactive.Unit> ReportRefusedWorkflow(
        RepoIdentity target,
        string repoUrl,
        string? workflowName,
        string actualPath,
        ContentWorkflowDeclaration declaration)
        => SpacesSyncingByStoredUrl(target)
            .SelectMany(spaces => spaces.Count == 0
                ? Observable.Return(System.Reactive.Unit.Default).Do(_ => logger?.LogDebug(
                    "workflow_run webhook for {Repo}: green '{Workflow}' is '{Actual}', not the "
                    + "repository content CI at '{Expected}' — not a publish signal. No sync "
                    + "config targets this repository, so nothing was withheld.",
                    repoUrl, workflowName, actualPath, declaration.Path))
                : ContentCiHasEverBeenAccepted(target, declaration.Path).Select(seen =>
                {
                    if (seen)
                        logger?.LogDebug(
                            "workflow_run webhook for {Repo}: green '{Workflow}' is '{Actual}', not "
                            + "the repository content CI at '{Expected}' — not a publish signal. "
                            + "That content CI has published before, so this is a routine refusal.",
                            repoUrl, workflowName, actualPath, declaration.Path);
                    else
                        logger?.LogWarning(
                            "workflow_run webhook for {Repo}: I COULD NOT DETERMINE THIS "
                            + "REPOSITORY'S CONTENT CI. A green '{Workflow}' ('{Actual}') on the "
                            + "default branch was refused because the content CI is expected at "
                            + "'{Expected}' ({Source}), and NO run has ever been accepted at that "
                            + "path. {SpaceCount} Space(s) sync this repository ({Spaces}) and every "
                            + "one of them is FROZEN until a green run arrives from '{Expected}' — "
                            + "GitHub is answered 200, so nothing else will report this. Either the "
                            + "repository's content CI is elsewhere, in which case declare it under "
                            + "'{Section}:Repositories' as {{ Repository: '{Repo}', Path: '<its "
                            + "path>' }}, or it has no content CI, in which case it has no automatic "
                            + "publish signal.",
                            repoUrl, workflowName, actualPath, declaration.Path, declaration.Source,
                            spaces.Count, string.Join(", ", spaces), declaration.Path,
                            GitHubContentWorkflowOptions.ConfigSection, repoUrl);
                    return System.Reactive.Unit.Default;
                }))
            .Catch((Exception ex) =>
            {
                // The refusal already stands; failing to CLASSIFY it must not change the delivery's
                // outcome. Said at Warning rather than swallowed, because the thing that just failed
                // is the freeze detector itself.
                logger?.LogWarning(ex,
                    "workflow_run webhook for {Repo}: green '{Workflow}' ('{Actual}') was refused as "
                    + "not the content CI at '{Expected}', but whether that refusal freezes a synced "
                    + "Space could not be determined.",
                    repoUrl, workflowName, actualPath, declaration.Path);
                return Observable.Return(System.Reactive.Unit.Default);
            });

    /// <summary>
    /// The distinct Space paths whose sync config names <paramref name="incoming"/> by its STORED
    /// url — no canonical resolution and, deliberately, no zero-match report.
    ///
    /// <para>This is the cheap half of <see cref="ConfigsTargeting"/> and it is used only to decide
    /// whether a REFUSAL cost anything. Using the full matcher here would fire its zero-match
    /// Warning on every refused run of every repository the mesh does not sync — hundreds a day —
    /// and burying that Warning is exactly the outcome it exists to prevent. The cost of the
    /// narrower match is that a repository whose configs still store an OLD name reads as unsynced
    /// and is reported at Debug; its first accepted delivery repoints those urls, after which the
    /// stored match succeeds.</para>
    /// </summary>
    private IObservable<IReadOnlyList<string>> SpacesSyncingByStoredUrl(RepoIdentity incoming)
        => QueryConfigNodesAsSystem().Select(c => (IReadOnlyList<string>)c.Items
            .Select(node => GitHubRepoIdentityResolver.Parse(
                node.ContentAs<GitHubSyncConfig>(hub.JsonSerializerOptions, logger)?.RepositoryUrl) is { } id
                && incoming.Matches(id)
                    ? node.Path.Split('/', 2)[0]
                    : null)
            .Where(s => s is { Length: > 0 })
            .Select(s => s!)
            .Distinct(StringComparer.Ordinal)
            .ToImmutableArray());

    /// <summary>
    /// Whether a run at <paramref name="expectedPath"/> has ever been ACCEPTED for this repository —
    /// read off the build record's own <see cref="BuildCompletion.WorkflowPath"/>.
    ///
    /// <para>🚨 A <c>scope:children</c> LISTING of <c>Admin/_Build</c>, never a point read of
    /// <c>Admin/_Build/{owner}.{repo}</c>. The whole question here is about a repository that may
    /// have NO record, and a point read of an absent node makes its owner answer a routing NotFound
    /// that terminates the stream and opens the storm-breaker on that path — which would then
    /// fast-fail the WRITES the next genuine build needs. The listing answers existence and content
    /// in one query, which is what the CQRS rule asks for.</para>
    ///
    /// <para>The listing is path-scoped because the Admin partition is invisible to an unscoped
    /// query — <see cref="BuildCompletion.WatchQuery"/> carries that reasoning and its measurement,
    /// and is reused here rather than restated.</para>
    /// </summary>
    private IObservable<bool> ContentCiHasEverBeenAccepted(RepoIdentity target, string expectedPath)
    {
        var recordPath = BuildCompletion.PathFor(target.Owner, target.Repo);
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        // RunAsSystem, never Observable.Using(ImpersonateAsSystem): store and restore of the
        // identity must land on the same thread (AGENTS.md; #1790). The webhook request is
        // anonymous, so there is no ambient identity that could read the Admin partition.
        return accessService.RunAsSystem(() => meshService
                .Query<MeshNode>(MeshQueryRequest.FromQuery(BuildCompletion.WatchQuery).Complete())
                .Where(c => c.ChangeType == QueryChangeType.Initial)
                .Take(1))
            .Select(c => c.Items
                .Where(n => string.Equals(n.Path, recordPath, StringComparison.Ordinal))
                .Select(n => n.ContentAs<BuildCompletion>(hub.JsonSerializerOptions, logger))
                .Any(b => b is not null
                          && string.Equals(b.WorkflowPath, expectedPath, StringComparison.Ordinal)));
    }

    /// <summary>The distinct Space paths whose GitHub sync config targets <paramref name="repo"/>.</summary>
    private IObservable<IReadOnlyList<string>> MatchingSpaces(RepoIdentity repo, string context)
        => ConfigsTargeting(repo, context)
            .Select(match => (IReadOnlyList<string>)match.Configs
                .Select(n => n.Path.Split('/', 2)[0])
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList());

    // ── which configs target this repository (rename-tolerant) ───────────────

    /// <summary>
    /// One delivery's fan-out, CLASSIFIED: how many sync configs exist at all, which of them target
    /// the incoming repository, and which of those only matched because the repository was RENAMED
    /// (their stored url still names it by an old name).
    /// </summary>
    /// <param name="Candidates">Every sync config in the mesh — the denominator.</param>
    /// <param name="Configs">The configs that target this repository.</param>
    /// <param name="Renamed">The subset matched only via canonical identity — a stale stored url.</param>
    internal sealed record RepoMatch(
        int Candidates, IReadOnlyList<MeshNode> Configs, IReadOnlyList<MeshNode> Renamed);

    /// <summary>
    /// Every sync config that targets <paramref name="incoming"/> — the ONE matching seam every
    /// webhook path funnels through, so the rename tolerance and the zero-match report cannot drift
    /// apart between the issue fan-out and the green-build fan-out.
    ///
    /// <para><b>Stored strings first.</b> A stored <c>owner/repo</c> that already equals the incoming
    /// one is a match, for free, with no network call — which is every repository that was never
    /// renamed, i.e. essentially all of them. Only when NOTHING matched does the canonical lookup
    /// run, and it is cached per repository (<see cref="GitHubRepoIdentityResolver.Ttl"/>), so even a
    /// hook whose repository this mesh does not sync at all costs one lookup an hour rather than one
    /// per delivery.</para>
    ///
    /// <para>🚨 <b>A stored url that stops matching is INVISIBLE without this.</b> GitHub redirects a
    /// renamed repository's old url, so git, the REST API and every manual sync keep working —
    /// nothing errors, nothing 404s. Only equality breaks, and only in this one comparison
    /// (#1856).</para>
    /// </summary>
    /// <param name="incoming">The repository the delivery is FOR (payload → always the current name).</param>
    /// <param name="context">Human copy for the log line: the event, or "green build of main".</param>
    /// <returns>The classified match. Never faults — a resolution failure degrades to "no match".</returns>
    internal IObservable<RepoMatch> ConfigsTargeting(RepoIdentity incoming, string context)
        => QueryConfigNodesAsSystem().SelectMany(c =>
        {
            var stored = c.Items
                .Select(node => (
                    Node: node,
                    Url: node.ContentAs<GitHubSyncConfig>(hub.JsonSerializerOptions, logger)?.RepositoryUrl))
                .Select(x => (x.Node, x.Url, Id: GitHubRepoIdentityResolver.Parse(x.Url)))
                .ToList();

            var direct = stored.Where(x => incoming.Matches(x.Id)).Select(x => x.Node).ToList();
            if (direct.Count > 0)
                return Observable.Return(new RepoMatch(stored.Count, direct, []));

            // Nothing matched by stored string. Either this repository is genuinely foreign, or one
            // of the stored urls is an OLD NAME of it. Ask GitHub what each stored url resolves to
            // today — grouped, so a repository configured by ten Spaces costs ONE lookup.
            var groups = stored
                .Where(x => x.Id is not null && x.Url is { Length: > 0 })
                .GroupBy(x => x.Id!.ToString(), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (identities is null || groups.Count == 0)
                return Observable.Return(Report(
                    new RepoMatch(stored.Count, [], []),
                    incoming, context, groups.Select(g => (g.Key, (RepoIdentity?)null)).ToList()));

            return groups
                .Select(g => identities
                    .Resolve(g.First().Url!, g.First().Node.CreatedBy)
                    .Select(canonical => (Group: g, Canonical: canonical)))
                .MergeBounded(4)
                .ToList()
                .Select(resolved =>
                {
                    var renamed = resolved
                        .Where(r => incoming.Matches(r.Canonical))
                        .SelectMany(r => r.Group.Select(x => x.Node))
                        .ToList();
                    if (renamed.Count > 0)
                        RepointToCanonical(resolved
                            .Where(r => incoming.Matches(r.Canonical))
                            .SelectMany(r => r.Group.Select(x => (x.Node, x.Url!)))
                            .ToList(), incoming);
                    return Report(
                        new RepoMatch(stored.Count, renamed, renamed),
                        incoming, context,
                        resolved.Select(r => (r.Group.Key, r.Canonical)).ToList());
                });
        });

    /// <summary>
    /// 🚨 <b>A delivery that matches NOTHING is the loudest thing this processor can say.</b> It
    /// means every Space that syncs the repository has just been skipped, silently, and will stay
    /// skipped on every future delivery until someone notices — which is precisely what took four
    /// days in #1856. Warning, naming BOTH sides: the repository the payload is for, and every
    /// repository the mesh compared it against (with what each resolves to today, when known).
    ///
    /// <para>Information is the wrong level for it: an unmatched delivery is not a routine outcome
    /// of a healthy mesh, it is a hook pointing at a repository nothing syncs — a stale config, a
    /// rename, or a hook installed on the wrong repository. Each of the three wants a human.</para>
    /// </summary>
    private RepoMatch Report(
        RepoMatch match, RepoIdentity incoming, string context,
        IReadOnlyList<(string Stored, RepoIdentity? Canonical)> compared)
    {
        if (match.Configs.Count > 0)
        {
            if (match.Renamed.Count > 0)
                logger?.LogWarning(
                    "GitHub webhook ({Context}) for {Repo} matched {Count} sync config(s) only by "
                    + "CANONICAL identity — the repository was RENAMED and their stored url still "
                    + "names it {Stored}. Repointing them: {Configs}.",
                    context, incoming, match.Renamed.Count,
                    string.Join(", ", compared
                        .Where(x => incoming.Matches(x.Canonical))
                        .Select(x => x.Stored)
                        .Distinct(StringComparer.OrdinalIgnoreCase)),
                    string.Join(", ", match.Renamed.Select(n => n.Path)));
            return match;
        }

        const int cap = 25;
        var listed = compared
            .Select(x => x.Canonical is null || string.Equals(x.Stored, x.Canonical.ToString(), StringComparison.OrdinalIgnoreCase)
                ? x.Stored
                : $"{x.Stored} → {x.Canonical}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var shown = listed.Count <= cap
            ? string.Join(", ", listed)
            : string.Join(", ", listed.Take(cap)) + $", (+{listed.Count - cap} more)";

        logger?.LogWarning(
            "GitHub webhook ({Context}) for {Repo} matched NONE of the {Candidates} sync config(s) in "
            + "the mesh — nothing will sync for this delivery. Compared against: {Compared}. If this "
            + "repository was RENAMED, the stored url is stale: GitHub redirects the old name so "
            + "every other operation keeps working, while the payload always carries the CURRENT "
            + "name and can never string-match the old one. Otherwise the hook is installed on a "
            + "repository this mesh does not sync.",
            context, incoming, match.Candidates, shown.Length == 0 ? "(no config carries a parseable url)" : shown);
        return match;
    }

    /// <summary>
    /// Records the repository's CURRENT url on a config that only matched by canonical identity, so
    /// the drift is repaired instead of merely tolerated: the next delivery matches on the free path,
    /// the Space's GitHub settings stop showing a name the repository no longer has, and the
    /// resolver is not asked again.
    ///
    /// <para>Fire-and-forget under the SYSTEM identity (a webhook request is anonymous — its
    /// authorization is the verified HMAC), and never allowed to fail the delivery: a failed repair
    /// leaves the canonical matching doing its job, whereas a non-2xx would make GitHub redeliver.
    /// The write touches ONLY <c>RepositoryUrl</c>, so the RFC 7396 merge patch cannot clobber a
    /// concurrent <c>LastSyncCommitSha</c> from the import this same delivery is about to trigger.</para>
    /// </summary>
    private void RepointToCanonical(
        IReadOnlyList<(MeshNode Node, string Url)> configs, RepoIdentity canonical)
    {
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
        var workspace = hub.GetWorkspace();
        foreach (var (node, url) in configs)
        {
            var repointed = RepointUrl(url, canonical);
            if (string.Equals(repointed, url, StringComparison.Ordinal))
                continue;
            // 🚨 RunAsSystem, never Observable.Using (#1790): the Using shape opens the AsyncLocal
            // scope on the SUBSCRIBING thread and disposes it wherever the work terminates, leaving
            // the subscriber running as System.
            accessService
                // 🚨 The TYPED overload (#3623). The untyped shape read the config through
                // `ContentAs<GitHubSyncConfig>(…) ?? new GitHubSyncConfig()`, which answers the same
                // empty record for "no content yet" and for "content is present and this build
                // cannot read it" — and the write then persisted that empty record, erasing the
                // token reference, the branch, the path mapping and `LastSyncCommitSha` on a repo
                // whose only sin was being renamed. Here `null` means ABSENT and only absent;
                // unreadable content faults, the write does NOT happen, and the onError arm below
                // says so — which is the right outcome, because canonical matching already covers
                // this delivery and a repair is never worth the record.
                .RunAsSystem(() => workspace.GetMeshNodeStream(node.Path)
                    .Update<GitHubSyncConfig>((current, cfg) => current with
                    {
                        Content = (cfg ?? new GitHubSyncConfig()) with { RepositoryUrl = repointed }
                    }))
                .Subscribe(
                    _ => logger?.LogInformation(
                        "Repointed {Config} from '{Old}' to '{New}' — the repository was renamed.",
                        node.Path, url, repointed),
                    exception => logger?.LogWarning(exception,
                        "Could not repoint {Config} to '{New}'; canonical matching still covers it.",
                        node.Path, repointed));
        }
    }

    /// <summary>
    /// The stored url with its owner/repo replaced by <paramref name="canonical"/>, KEEPING the
    /// original scheme and host — a GitHub Enterprise config must not be silently repointed at
    /// github.com. Falls back to the canonical github.com url when the stored value is not an
    /// absolute uri (the <c>owner/repo</c> shorthand <c>ParseRepoUrl</c> also accepts).
    /// </summary>
    /// <param name="storedUrl">The url currently on the config.</param>
    /// <param name="canonical">The repository's current identity.</param>
    /// <returns>The url to store.</returns>
    internal static string RepointUrl(string storedUrl, RepoIdentity canonical)
        => Uri.TryCreate(storedUrl.Trim(), UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Authority}/{canonical.Owner}/{canonical.Repo}"
            : canonical.Url;

    /// <summary>Upserts the issue node for one Space, preserving already-synced comments and
    /// merging the webhook's new comment when present. Written under the system identity.</summary>
    private IObservable<MeshNode> UpsertFromWebhook(string space, GitHubIssue issue, GitHubIssueComment? newComment)
    {
        var path = IssueService.IssuePath(space, issue.Number);
        return ReadExisting(path).SelectMany(existing =>
        {
            var comments = existing?.Comments ?? ImmutableList<GitHubIssueComment>.Empty;
            if (newComment is not null)
                comments = comments.RemoveAll(c => c.Id == newComment.Id).Add(newComment);
            var merged = issue with { Comments = comments };
            var node = new MeshNode(issue.Number.ToString(), IssueService.IssueNamespace(space))
            {
                NodeType = IssueService.NodeType,
                Name = issue.Title is { Length: > 0 } t ? $"#{issue.Number} {t}" : $"Issue #{issue.Number}",
                State = MeshNodeState.Active,
                MainNode = space,
                Content = merged,
            };
            var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();
            // Off-router issuing — same reason as RecordBuildCompletion above.
            return Observable.Using(
                    () => accessService.ImpersonateAsSystem(),
                    _ => hub.NodeOperationIssuingHub()
                        .Observe<CreateOrUpdateNodeResponse>(new CreateOrUpdateNodeRequest(node)).FirstAsync())
                .SelectMany(d => d.Message.Success
                    ? Observable.Return(d.Message.Node ?? node)
                    : Observable.Throw<MeshNode>(new InvalidOperationException(
                        $"Webhook upsert of issue #{issue.Number} into {space} failed: {d.Message.Error}")));
        });
    }

    /// <summary>Tolerant read of the existing issue node's content (null on absent — never a point read).</summary>
    private IObservable<GitHubIssue?> ReadExisting(string path)
        => meshService.Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{path}"))
            .Take(1)
            .Select(c => c.Items.FirstOrDefault(n => string.Equals(n.Path, path, StringComparison.OrdinalIgnoreCase)))
            .Select(n => n.ContentAs<GitHubIssue>(hub.JsonSerializerOptions, logger));

    private static bool TryGetRepoUrl(JsonElement payload, out string url)
    {
        url = "";
        if (!payload.TryGetProperty("repository", out var r) || r.ValueKind != JsonValueKind.Object)
            return false;
        var full = GetString(r, "full_name");
        if (!string.IsNullOrEmpty(full)) { url = $"https://github.com/{full}"; return true; }
        var html = GetString(r, "html_url");
        if (!string.IsNullOrEmpty(html)) { url = html!; return true; }
        return false;
    }

    /// <summary>
    /// The webhook payload's issue object as a <see cref="GitHubIssue"/> snapshot.
    ///
    /// <para>🚨 <b>Every field a reader depends on must be here, because this snapshot REPLACES the
    /// node's content</b> — a field this mapper omits is not merely absent, it is overwritten with the
    /// default on the next event. <see cref="GitHubIssueStateReason.Unknown"/> makes that concrete:
    /// it means "the reason was not established", so dropping <c>state_reason</c> would have a live
    /// webhook assert something FALSE about a human's close decision. Pinned by
    /// <c>AWebhookIssueSnapshotKeepsItsCloseDecisionTest</c>, which also holds this mapper and
    /// <c>OctokitGitHubRepoClient.ToIssue</c> to the same answer, so the next field added to one and
    /// forgotten in the other fails there rather than in production.</para>
    ///
    /// <para>Internal, not private, for the same reason the publish-signal predicates are: it is a
    /// pure function of a payload and needs no mesh, so its table is pinned in core.</para>
    /// </summary>
    internal static GitHubIssue MapIssue(JsonElement e) => new()
    {
        Number = GetInt(e, "number"),
        Title = GetString(e, "title"),
        Body = GetString(e, "body"),
        State = string.Equals(GetString(e, "state"), "closed", StringComparison.OrdinalIgnoreCase)
            ? GitHubIssueState.Closed : GitHubIssueState.Open,
        AuthorLogin = e.TryGetProperty("user", out var u) ? GetString(u, "login") : null,
        Labels = GetArray(e, "labels", el => GetString(el, "name")),
        Assignees = GetArray(e, "assignees", el => GetString(el, "login")),
        CommentsCount = GetInt(e, "comments"),
        Url = GetString(e, "html_url"),
        CreatedAt = GetDate(e, "created_at"),
        UpdatedAt = GetDate(e, "updated_at"),
        ClosedAt = GetDate(e, "closed_at"),
        // GitHub sends `state_reason: null` for an open issue, which GetString reads as null and
        // Parse answers Unknown for — correct, because an open issue carries no close decision.
        StateReason = GitHubIssueStateReasons.Parse(GetString(e, "state_reason")),
    };

    private static GitHubIssueComment MapComment(JsonElement c) =>
        new(GetLong(c, "id"),
            c.TryGetProperty("user", out var u) ? GetString(u, "login") : null,
            GetString(c, "body"),
            GetDate(c, "created_at"),
            GetString(c, "html_url"));

    private static string? GetString(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static long GetLong(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static DateTimeOffset? GetDate(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
           && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var d)
            ? d : null;

    private static ImmutableList<string> GetArray(JsonElement e, string name, Func<JsonElement, string?> select)
    {
        if (!e.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return ImmutableList<string>.Empty;
        var builder = ImmutableList.CreateBuilder<string>();
        foreach (var el in arr.EnumerateArray())
        {
            var s = select(el);
            if (!string.IsNullOrEmpty(s)) builder.Add(s!);
        }
        return builder.ToImmutable();
    }
}

/// <summary>
/// What one verified webhook delivery did (MeshWeaver#9506): how many nodes it updated — the count
/// <see cref="GitHubWebhookProcessor.Process"/> emits — and, for a <c>workflow_run</c> that recorded
/// no build, which guard refused it or which step failed, as <c>"&lt;guard&gt;: &lt;detail&gt;"</c>.
/// </summary>
/// <param name="Updated">Nodes updated; <c>0</c> when nothing was recorded.</param>
/// <param name="Reason">Why nothing was recorded, or <c>null</c> when something was (or the event carries no reason).</param>
public sealed record WebhookOutcome(int Updated, string? Reason);
