using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.GitSync;

/// <summary>
/// The unified public API for every GitHub operation, exposed as static
/// <see cref="IMessageHub"/> extensions. <b>Each operation runs as an activity</b> via
/// <see cref="ActivityRunner.RunActivity(IMessageHub, string, string, LogMessage, Func{ActivityContext, IObservable{Unit}}, Action{string})"/> — so progress, cancel, and a persisted log come for
/// free, and the GUI + tests share ONE entry point. Every method:
/// <list type="bullet">
///   <item>returns the <b>activity path</b> (subscribe to <c>GetMeshNodeStream(path)</c> for live
///     progress; cancel via <c>hub.CancelActivity(path)</c>);</item>
///   <item>delegates the actual GitHub I/O to <see cref="GitHubSyncService"/> /
///     <see cref="PullRequestService"/> — which bridge GitHub's REST API through <c>IIoPool</c> — so the
///     operation never replicates GitHub state and never blocks the action block.</item>
/// </list>
///
/// <para>🚨 Reactive end-to-end — no <c>async</c>/<c>await</c>. This is the agreed "run a GitHub
/// command as an activity" contract: testable in isolation (a test calls
/// <c>hub.CommitToGitHub(...)</c> and waits on the activity node's terminal <c>Status</c>), and the
/// GUI calls the exact same methods from its click actions.</para>
/// </summary>
public static class GitHubActivityExtensions
{
    /// <summary>
    /// 🚨 <b>Holds the Space's root for exactly as long as the import writes under it (#3510).</b>
    ///
    /// <para><b>Why an import needs the same lease an install takes.</b> #4009 established the rule
    /// — <i>the writer that is landing a tree under a root owns that root's lifetime</i> — and built
    /// the gate: <c>NodeTypeRebindWatcher.WaitWhileAnInstallHoldsIt</c> and
    /// <c>MeshOperations.Recycle</c>'s <c>WhenNoInstallHoldsRoot</c> both consult
    /// <see cref="PackageRootInstallLeases"/> before posting a <c>DisposeRequest</c>. But a gate is
    /// only as wide as the writers that actually TAKE the lease, and until this there was exactly
    /// ONE in the fleet: <c>PackageInstaller.HoldRootDuringInstall</c>. A GitSync import lands a
    /// whole partition tree — including the <c>NodeType</c> retypes that are precisely what
    /// <c>RequiresRebind</c> fires on — and held nothing, so both gates found no holder and
    /// proceeded. The root could then be recycled out from under the import's writes, which is
    /// #3510's shape with a different writer.</para>
    ///
    /// <para><b>Released on every ending, because "defer" must mean waiting for a state that always
    /// arrives.</b> <see cref="PackageRootInstallLeases.HoldDuring{T}"/> takes the hold through
    /// <c>Observable.Using</c>, so it is released on completion, on fault AND on unsubscribe — an
    /// import that fails releases, one whose caller navigates away releases, and the mesh takes the
    /// registry with it. No timer force-releases anything.</para>
    ///
    /// <para><b>What is deliberately NOT deferred:</b> anything BENEATH the root. The lease key is
    /// the Space path, matched exactly, so the per-type hubs that serve the recompiles an import
    /// triggers still recycle freely — the same carve-out <c>PackageInstaller</c> documents, and the
    /// reason neither can deadlock against the rebuilds it is waiting on.</para>
    ///
    /// <para>A mesh with no registry (a host that never registered it) passes straight through: the
    /// gate cannot exist there either, so holding would protect nothing.</para>
    /// </summary>
    /// <param name="hub">The hub the import runs on.</param>
    /// <param name="spacePath">The Space the import writes under — the lease key.</param>
    /// <param name="holder">One short phrase naming who holds it and why; printed verbatim by the
    /// recycle that defers, so it must never be blank (an unnamed holder reads as no holder).</param>
    /// <param name="import">The import, as a cold observable.</param>
    /// <returns><paramref name="import"/>, wrapped so the root is held for its subscription.</returns>
    internal static IObservable<string> HoldSpaceDuringImport(
        IMessageHub hub, string spacePath, string holder, IObservable<string> import)
    {
        var leases = hub.ServiceProvider.GetService<PackageRootInstallLeases>();
        return leases is null ? import : leases.HoldDuring(spacePath, holder, import);
    }

    /// <summary>
    /// 🚨 THE CLICK AUTHORIZES, THE SYSTEM EXECUTES — #820's install pattern, applied to the sync
    /// trigger (issue #811 part D, realized against this surface).
    ///
    /// <para>Every GitSynced Space is SYSTEM-OWNED by definition: the moment
    /// <c>{space}/_GitSync</c> exists, <see cref="SystemOwnedAccessRetractionHandler"/> retracts
    /// every write-conferring grant on the partition, so NO real principal holds Create there.
    /// An activity created under the caller's ambient identity therefore dies at
    /// <see cref="ActivityRunner.RunActivity(IMessageHub, string, string, LogMessage, Func{ActivityContext, IObservable{Unit}}, Action{string})"/>'s STEP 1 with <i>"Access denied: Create permission
    /// required for node '{space}/_Activity/…'"</i> — which is how every legitimate sync trigger,
    /// even the read-only <c>check</c>, failed for every real user once #805 shipped.</para>
    ///
    /// <para>So authorization is decided HERE, against what a user CAN legitimately hold on a
    /// system-owned space — read/entitlement for repo → space convergence, Update on the Space for
    /// space → repo commits, and for every op a PLATFORM ADMIN (an Admin-partition capability,
    /// never a per-space grant the retraction handler removes) — and the activity plus the sync
    /// itself then run under the System identity.
    /// <c>Observable.Using</c> opens the scope at Subscribe, so
    /// <c>RunActivity</c>'s EAGER identity capture (<c>MeshService.CreateNode</c> captures at the
    /// call site) lands inside it: the activity node's <c>CreatedBy</c> IS System, and every
    /// Append/Finish re-stamp of that owner runs as System too. An ambient System caller (the
    /// webhook's push-triggered update, provisioning flows) short-circuits — it already carries
    /// the executing identity.</para>
    ///
    /// <para>🚨 <b>The elevation rests on a PREMISE — the target IS a GitSynced Space — and the
    /// premise is checked before anything runs as System (#4933).</b> It never used to be. The
    /// trigger takes whatever first path segment its caller hands it (the MCP tool and
    /// <c>GitHubActionArea</c> both pass <c>path.Split('/')[0]</c>), <c>check</c>/<c>update</c> ask
    /// only for Read, and the System identity is exempt from
    /// <c>PartitionWriteGuardValidator</c>'s "no partition, no write" rule — so ANY readable first
    /// segment became a System-owned <c>{segment}/_Activity/{id}</c> create. Measured on
    /// memex.meshweaver.cloud 2026-09-18 15:35:29Z: <c>git_hub_sync space:WhatsNew op:check</c>,
    /// where <c>WhatsNew</c> is the root-level declaration of a built-in NodeType and no partition
    /// at all. Nothing on the create path provisions a partition (since #3451 the bootstrap's heal
    /// writes at most a root row), so the create died in the store as
    /// <c>42P01: relation "whatsnew.activities" does not exist</c> — one millisecond before the
    /// tool logged <c>MCP github_sync check failed for WhatsNew</c>. The store refusing it was the
    /// platform behaving as designed; the write should never have been attempted. On a REAL Space
    /// with no sync config the same hole is quieter and worse: a reader plants a System-owned node
    /// in somebody else's partition.</para>
    ///
    /// <para>So the sync config for the requested source is read FIRST, after authorization (an
    /// unauthorized caller learns nothing about what is configured) and as System (the identity
    /// every read inside the activity uses, so the two cannot disagree about what exists). Absent ⇒
    /// the trigger faults naming the path, and no Activity is created. The read is the keyed exact-path
    /// query — empty-on-absent, never a point read of a node that may not exist.</para>
    /// </summary>
    private static IObservable<string> TriggerAuthorizedAsSystem(
        IMessageHub hub,
        GitHubSyncService sync,
        string spacePath,
        string? sourceId,
        string operation,
        bool requiresCommitAuthority,
        Func<IObservable<string>> runActivity)
    {
        // REQUIRED, never optional: a missing AccessService would silently run the trigger under
        // the ambient (user) identity — the exact regression this authorization replaces (the same
        // treatment #820 gives the install trigger).
        var accessService = hub.ServiceProvider.GetRequiredService<AccessService>();

        // Capture the caller SYNCHRONOUSLY at the trigger — the permission probe below hops
        // schedulers where the AsyncLocal is gone.
        var caller = accessService.Context ?? accessService.CircuitContext;
        var userId = caller?.ObjectId;
        if (string.IsNullOrEmpty(userId) || caller?.IsVirtual == true)
            userId = WellKnownUsers.Anonymous;

        // 🚨 Premise first, elevation second (#4933) — see the summary. TWO sealed System scopes
        // rather than one around both: RunActivity captures its identity EAGERLY at the call, and
        // by the time the config read has answered the AsyncLocal of a single outer scope is gone,
        // so the activity would be created as whoever happened to be ambient on the emitting thread.
        var locale = caller?.Locale;
        IObservable<string> AsSystem() => accessService
            // The MATERIALIZED config, through the one read every operation inside the activity
            // decides on — so the gate and the work cannot disagree about what is configured.
            .RunAsSystem(() => sync.ReadConfig(spacePath, sourceId))
            // Fail CLOSED, loudly, on a wedged read — the same rule as the authorization probe
            // below. Silence here would leave the caller on "Starting…" with nothing running.
            .Timeout(TimeSpan.FromSeconds(15))
            .Catch<GitHubSyncConfig?, TimeoutException>(ex => Observable.Throw<GitHubSyncConfig?>(
                new TimeoutException(
                    LocalizationCatalog.Get("gitsync.trigger.configReadTimedOut", locale, operation, spacePath),
                    ex)))
            // A config NODE is not a configured Space: EnsureConfigNode mints `_GitSync` with an
            // empty RepositoryUrl the moment the settings tab opens, and the sync-source provider
            // treats that as untracked. The predicate is the one the operations themselves apply.
            .SelectMany(config => config?.RepositoryUrl is not { Length: > 0 }
                ? Observable.Throw<string>(new InvalidOperationException(
                    NotASyncedSpace(spacePath, sourceId, operation, locale)))
                : accessService.RunAsSystem(runActivity));

        if (string.Equals(userId, WellKnownUsers.System, StringComparison.Ordinal))
            return AsSystem();

        if (string.Equals(userId, WellKnownUsers.Anonymous, StringComparison.Ordinal))
            return Observable.Throw<string>(new UnauthorizedAccessException(
                $"Sign-in required: GitHub {operation} on '{spacePath}' needs an authenticated user."));

        // check / update (repo → space): Read on the Space. The repo is the source of truth and
        // the operation only converges the Space to it — a deploy is not an ownership claim — so
        // any signed-in reader (an entitlement holder, a PublicRead viewer) may trigger it.
        // commit (space → repo): the strongest authority a real principal can still hold — Update
        // on the Space (a user's own self-scoped partition; nobody on a system-owned space).
        // EVERY op additionally accepts a platform admin (hub.IsGlobalAdmin): triggering a sync is
        // a platform action, and a global admin is deliberately NOT a data superuser (#811's pin),
        // so they may hold no Read on the Space at all — without the OR, the very persona who runs
        // deploys could not even `check`. IsGlobalAdmin is an Admin-partition capability, never a
        // per-space grant, so the retraction handler cannot remove it.
        var required = requiresCommitAuthority ? Permission.Update : Permission.Read;
        var authorized = Observable.Zip(
            hub.CheckPermission(spacePath, userId, required),
            hub.IsGlobalAdmin(userId),
            (onSpace, isAdmin) => onSpace || isAdmin);

        return authorized
            .Take(1)
            // Fail CLOSED, loudly, on a wedged probe — never fall through to the ambient identity.
            .Timeout(TimeSpan.FromSeconds(15))
            .Catch<bool, TimeoutException>(ex => Observable.Throw<bool>(new TimeoutException(
                $"GitHub {operation} on '{spacePath}': the authorization probe for '{userId}' did not answer.",
                ex)))
            .SelectMany(ok => ok
                ? AsSystem()
                : Observable.Throw<string>(new UnauthorizedAccessException(requiresCommitAuthority
                    && string.Equals(operation, "reimport", StringComparison.Ordinal)
                    ? LocalizationCatalog.Get("gitsync.trigger.reimportNeedsCommitAuthority", locale, spacePath)
                    : requiresCommitAuthority && string.Equals(operation, "commit", StringComparison.Ordinal)
                    ? $"Access denied: committing '{spacePath}' to GitHub needs Update permission on " +
                      "the Space or a platform admin. The Space is system-owned (GitSynced), so " +
                      "per-space write grants do not exist — ask a platform admin, or change the " +
                      "repo and sync."
                    // The pull-request operations (branch, pull request, merge) write to the
                    // repository as commit does, so they need the same authority (#8928).
                    : requiresCommitAuthority
                    ? $"Access denied: GitHub {operation} on '{spacePath}' needs Update permission on " +
                      "the Space or a platform admin. The Space is system-owned (GitSynced), so " +
                      "per-space write grants do not exist — ask a platform admin."
                    : $"Access denied: GitHub {operation} on '{spacePath}' needs Read permission on " +
                      "the Space (or a platform admin), which the caller does not hold.")));
    }

    /// <summary>
    /// The refusal for a trigger aimed at something that is no GitSynced Space (#4933), worded in
    /// the CALLER's language — it is the text the GitHub action page and the MCP tool hand back.
    /// It names the path, because the production log line this replaces named only the operation,
    /// and it says what would make the call valid rather than only that it is not.
    /// </summary>
    /// <param name="spacePath">The first path segment the trigger was handed.</param>
    /// <param name="sourceId">The requested sync source, or null for the primary.</param>
    /// <param name="operation">The wire name of the operation (<c>check</c>, <c>update</c>, <c>commit</c>).</param>
    /// <param name="locale">The caller's language tag, read off their <see cref="AccessContext"/>.</param>
    private static string NotASyncedSpace(string spacePath, string? sourceId, string operation, string? locale)
        => string.IsNullOrEmpty(sourceId)
            ? LocalizationCatalog.Get("gitsync.trigger.notASyncedSpace", locale,
                operation, spacePath, GitHubSyncService.ConfigPath(spacePath))
            : LocalizationCatalog.Get("gitsync.trigger.noSuchSyncSource", locale,
                operation, spacePath, sourceId, GitHubSyncService.ConfigPath(spacePath, sourceId));

    /// <summary>Commit ("Sync now") — mirror the Space into the repo as one commit on the branch HEAD.
    /// <paramref name="sourceId"/> selects the sync source (null = the primary). The caller's click
    /// authorizes (Update on the Space, or platform admin); the activity and the sync execute as
    /// System. <paramref name="userId"/> stays the GitHub identity — whose credential pushes and
    /// who the commit is attributed to.</summary>
    public static IObservable<string> CommitToGitHub(
        this IMessageHub hub, string spacePath, string userId, Action<string>? onActivityCreated = null,
        string? sourceId = null)
    {
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        return TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId, "commit", requiresCommitAuthority: true,
            () => hub.RunActivity(spacePath, ActivityCategory.DataUpdate,
                new LogMessage($"Commit {spacePath} to GitHub", LogLevel.Information)
                    .WithKey("activity.gitsync.commit.title", ("space", spacePath)),
                ctx =>
                {
                    ctx.Log(new LogMessage(
                            "Serializing Space content and committing on the branch HEAD…",
                            LogLevel.Information)
                        .WithKey("activity.gitsync.commit.serializing"));
                    // ctx.Log as the progress sink: per-node export problems (skipped nodes) land on
                    // the activity log, and ActivityRunner.Finish rolls their level into the terminal
                    // status — instead of surfacing only in the server log.
                    return sync.SyncToGitHub(spacePath, userId, sourceId, ctx.Log).Select(r =>
                    {
                        var sha = r.CommitSha[..Math.Min(8, r.CommitSha.Length)];
                        ctx.Log(new LogMessage(
                                $"Committed {sha} ({r.FilesWritten} written, {r.FilesDeleted} removed)"
                                + (r.RepoCreated ? ", repository created" : "") + ".",
                                LogLevel.Information)
                            // Two keys rather than one with an optional clause: a translator cannot
                            // splice ", repository created" into the middle of a German sentence,
                            // and a {suffix} argument would carry untranslated English into it.
                            .WithKey(r.RepoCreated
                                    ? "activity.gitsync.commit.doneRepoCreated"
                                    : "activity.gitsync.commit.done",
                                ("sha", sha), ("written", r.FilesWritten), ("removed", r.FilesDeleted)));
                        return Unit.Default;
                    });
                }, onActivityCreated));
    }

    /// <summary>Checkout / update to latest — re-import the Space at the configured branch HEAD, or,
    /// for a repository whose publication is sealed for this instance, at the SEALED commit
    /// (<see cref="SealedSyncGate.DecideRequestedImport"/>, MeshWeaver#3845 hole 3).
    /// <paramref name="sourceId"/> selects the sync source (null = the primary). The caller's click
    /// authorizes (Read on the Space — the repo is authoritative, an update only converges to it);
    /// the activity and the import execute as System.
    ///
    /// <para>🚨 <b>"Latest" means the latest this instance can RUN.</b> A person pressing Update on a
    /// module repository used to read the branch tip whatever the seal said, and sources on a tree no
    /// bundle for this identity was baked from are declined on their fingerprint whoever asked. So the
    /// seal is asked first, inside the activity: an unattributable repository still reads the branch;
    /// an attributable one lands on the sealed commit — the activity says so in a Warning line naming
    /// both — or imports nothing and says which publication holds it and what releases it (roll the
    /// instance, or fix the publishing lane). <paramref name="force"/> discards local edits; it never
    /// selects the tree. See <c>Doc/Architecture/SyncRefContract</c>.</para></summary>
    public static IObservable<string> UpdateToLatestFromGitHub(
        this IMessageHub hub, string spacePath, string userId, Action<string>? onActivityCreated = null,
        string? sourceId = null, bool force = false)
    {
        var pr = hub.ServiceProvider.GetRequiredService<PullRequestService>();
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        // 🚨 #3510 — hold the Space's root for the whole import; see HoldSpaceDuringImport.
        return HoldSpaceDuringImport(hub, spacePath,
            $"GitSync: an import is writing '{spacePath}' from the branch HEAD",
            TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId, "update", requiresCommitAuthority: false,
            () => hub.RunActivity(spacePath, ActivityCategory.Import,
                new LogMessage(
                        force ? $"Force-update {spacePath} to latest" : $"Update {spacePath} to latest",
                        LogLevel.Information)
                    .WithKey(force
                            ? "activity.gitsync.update.titleForce"
                            : "activity.gitsync.update.title",
                        ("space", spacePath)),
                ctx =>
                {
                    IObservable<Unit> AtBranch()
                    {
                        ctx.Log(new LogMessage(
                                force
                                    ? "Fetching the branch HEAD from GitHub and overwriting local changes (force)…"
                                    : "Fetching the branch HEAD from GitHub and importing the deltas…",
                                LogLevel.Information)
                            .WithKey(force
                                ? "activity.gitsync.update.fetchingForce"
                                : "activity.gitsync.update.fetching"));
                        // ctx.Log as the progress sink: files dropped from the import (parse failures)
                        // append an Error line here and flip the terminal status to Failed.
                        return pr.UpdateToLatest(spacePath, userId, sourceId, ctx.Log, force).Select(r =>
                        {
                            // 🚨 NAME every pruned node on the user-facing activity (issue #604): a prune
                            // deletes user-visible data, and "pruned N" alone left no record of WHAT.
                            if (r.PrunedPaths.Count > 0)
                                ctx.Log(PrunedLine(r));
                            LogImportOutcome(ctx, r, commitish: null);
                            return Unit.Default;
                        });
                    }

                    return sync.ReadConfig(spacePath, sourceId).Take(1).SelectMany(config =>
                        NameReadIdentity(ctx, sync, userId, config?.RepositoryUrl).SelectMany(_ =>
                        // No repository, or export-only: the import path refuses it in its own words,
                        // exactly as before — the seal has nothing to decide about a source that
                        // cannot import.
                        config?.RepositoryUrl is not { Length: > 0 } || config.Direction == SyncDirection.ExportOnly
                            ? AtBranch()
                            : PlanRequestedImport(hub, config,
                                    string.IsNullOrWhiteSpace(config.Branch) ? "main" : config.Branch)
                                .SelectMany(plan => plan switch
                                {
                                    { Proceed: false } => Held(ctx, plan),
                                    { Redirected: true } => AtSealedCommit(ctx, sync, plan, spacePath, userId, sourceId, force),
                                    _ => AtBranch(),
                                })));
                }, onActivityCreated)));
    }

    /// <summary>
    /// 🚨 Asks the seal what a PERSON's import may land on (MeshWeaver#3845 hole 3) — the reading
    /// behind <see cref="SealedSyncGate.DecideRequestedImport"/>, taken the way every other lane
    /// takes it: what this instance's framework identity sealed, whether that reading is a statement
    /// or a failure to look (#3461), and the newest line above this one, which names a hold's
    /// direction (#4063).
    ///
    /// <para>The share is read on the FileSystem <see cref="IIoPool"/> — the published root is a
    /// mounted share, and a read off the pool is invisible to the registry's teardown drain
    /// (<c>PublicationSealArrivalService</c>, <c>InstanceAutoRegistrationService.ProvenRef</c>). A mesh
    /// with a published root but no pool registry cannot read it that way, and "could not read" is
    /// never "nothing sealed": the plan holds and the log says why.</para>
    ///
    /// <para>No published root configured is the one case the gate genuinely does not apply —
    /// nothing is sealed here, so the import reads what was asked.</para>
    /// </summary>
    /// <param name="hub">The hub whose services and configuration are read.</param>
    /// <param name="config">The sync source's configuration — its repository and last-sync commit.</param>
    /// <param name="requested">What was asked for: the configured branch, or the typed commitish.</param>
    private static IObservable<SealedSyncGate.ImportPlan> PlanRequestedImport(
        IMessageHub hub, GitHubSyncConfig config, string requested)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.GitSync.SealedSyncGate");
        var publishedRoot = hub.ServiceProvider.GetService<IConfiguration>()
            ?[ShippedPrebuiltBundles.PublishedRootConfigKey];
        var identity = PrebuiltAssemblySeeder.LiveFrameworkMvid;
        if (string.IsNullOrWhiteSpace(publishedRoot)
            || GitHubRepoIdentityResolver.Parse(config.RepositoryUrl) is not { } repo)
            return Observable.Return(SealedSyncGate.DecideRequestedImport(
                GitHubRepoIdentityResolver.Parse(config.RepositoryUrl) ?? new RepoIdentity("", ""),
                requested, config.LastSyncCommitSha, SealedReadOutcome.NotConfigured, [], identity, null));
        if (hub.ServiceProvider.GetService<IoPoolRegistry>() is not { } pools)
        {
            logger?.LogWarning(
                "[SealedSync] no IoPoolRegistry is registered, so the seal under {Root} cannot be read on a "
                + "drained pool — an import of {Repo} asked for '{Requested}' runs as asked, and no "
                + "prebuilt bytes can be verified for it.", publishedRoot, repo, requested);
            return Observable.Return(SealedSyncGate.DecideRequestedImport(
                repo, requested, config.LastSyncCommitSha, SealedReadOutcome.Unreadable, [], identity, null));
        }
        return pools.Get(IoPoolNames.FileSystem)
            .InvokeBlocking(ct => (
                Reading: SealedPublicationIndex.ReadingFor(publishedRoot, identity, ct, logger),
                NewerLine: SealedPublicationIndex.NewerLineThan(publishedRoot, identity, ct, logger)))
            .Select(read => SealedSyncGate.DecideRequestedImport(
                repo, requested, config.LastSyncCommitSha, read.Reading.Outcome, read.Reading.Sources,
                identity, read.NewerLine))
            .Do(plan =>
            {
                if (!plan.Proceed)
                    logger?.LogWarning("[SealedSync] an import of {Repo} asked for '{Requested}' is HELD — {Reason}",
                        repo, requested, plan.HoldReason);
                else if (plan.Redirected)
                    logger?.LogInformation("[SealedSync] an import of {Repo} asked for '{Requested}' lands on {Commit} — {Reason}",
                        repo, requested, plan.Commit, plan.Reason);
            });
    }

    /// <summary>A held import: the plan's own lines on the activity, and nothing imported. The
    /// Warning lines finish the activity as <c>Warning</c> — never a quiet <c>Succeeded</c>, never a
    /// <c>Failed</c> a retry could change (a retry cannot move a seal; the seal landing can).</summary>
    private static IObservable<Unit> Held(ActivityContext ctx, SealedSyncGate.ImportPlan plan)
    {
        foreach (var line in plan.Notice)
            ctx.Log(line);
        return Observable.Return(Unit.Default);
    }

    /// <summary>A redirected import: say what was asked and what lands, then import the sealed
    /// commit through the same path a typed commitish takes.</summary>
    private static IObservable<Unit> AtSealedCommit(
        ActivityContext ctx, GitHubSyncService sync, SealedSyncGate.ImportPlan plan,
        string spacePath, string userId, string? sourceId, bool force)
    {
        foreach (var line in plan.Notice)
            ctx.Log(line);
        var commit = plan.Commit!;
        var shortSha = Short(commit);
        ctx.Log(new LogMessage(
                $"Fetching {shortSha} — the commit this instance's bundles were baked from — from GitHub and "
                + "importing the deltas…", LogLevel.Information)
            .WithKey("activity.gitsync.seal.fetching", ("sha", shortSha)));
        return sync.ReimportAtCommit(spacePath, commit, userId, sourceId, ctx.Log, force).Select(r =>
        {
            if (r.PrunedPaths.Count > 0)
                ctx.Log(PrunedLine(r));
            LogImportOutcome(ctx, r, commitish: shortSha);
            return Unit.Default;
        });
    }

    /// <summary>
    /// 🚨 <b>THE UNATTENDED IMPORT — it reads the commit a build PROVED, never a branch tip.</b>
    /// Same authorization, activity and conflict semantics as
    /// <see cref="UpdateToLatestFromGitHub"/>; the one difference is the ref, and that difference is
    /// the whole point.
    ///
    /// <para><b>The sync-ref contract.</b> "Update to latest" resolves
    /// <see cref="GitHubSyncConfig.Branch"/> AT FETCH TIME, so what lands is whatever the branch
    /// points at in that instant — which for a machine trigger is a ref that MOVED after the trigger
    /// was decided. A human clicking Update is asking for exactly that and gets it; an unattended
    /// import must not, because nothing on the instance authorised the tree it would receive. So
    /// every machine-initiated import states an immutable commit here, and there is deliberately no
    /// branch-HEAD fallback: an empty <paramref name="commitSha"/> FAILS rather than degrading to
    /// the very behaviour this exists to remove.</para>
    ///
    /// <para><b>What it cost to learn (Systemorph/MeshWeaver.Plugins#1430, measured).</b> The
    /// <c>workflow_run</c> green-build trigger filtered candidates on the run's <c>head_sha</c> and
    /// then imported "latest". On 2026-09-06 a MeshWeaver.Plugins <c>main</c> run for
    /// <c>8d4920c93</c> finished at 22:38:18Z; by then <c>main</c> had moved past #1413 (the Payments
    /// split, merged 22:17:21Z). Both production portals imported #1413's <c>Store/*</c> sources at
    /// 22:38:39Z and 22:39:32Z — sources whose <c>IPaymentProvider</c> and Payments module their
    /// running platform did not carry — and <c>Store/Catalog</c>, <c>Order</c>, <c>Plugin</c> and
    /// <c>Maintenance</c> sat in compile <c>Error</c> for ~5 h, with the catalog and the checkout
    /// path dark on the commercial portal. The bake and the sources it was compiled from are ONE
    /// artefact; resolving the ref twice is what split them.</para>
    ///
    /// <para><b>Out-of-order builds can move a Space BACKWARDS, and that is the price.</b> Two green
    /// builds of one branch can finish out of order, so a later trigger may name an EARLIER commit —
    /// and it will be imported, because a compare whose base is not an ancestor yields no usable
    /// diff and falls back to a full import. Stated plainly rather than claimed away: what lands is
    /// still a tree CI proved, and the next green build brings the Space forward. It is also exactly
    /// the property the package path has always had (<c>PluginUpdateWatcher</c> reads
    /// <c>BuildCompletion.HeadSha</c> and installs at it), so this makes the two agree rather than
    /// introducing a new risk. Resolving the branch instead trades a recoverable step backwards for
    /// landing a tree NO build ever proved.</para>
    /// </summary>
    /// <param name="hub">The hub the activity and the import run on.</param>
    /// <param name="spacePath">The Space to bring to <paramref name="commitSha"/>.</param>
    /// <param name="userId">The GitHub identity whose credential authenticates the pull.</param>
    /// <param name="commitSha">The immutable commit a green build proved. Required.</param>
    /// <param name="onActivityCreated">Receives the activity path as soon as it exists.</param>
    /// <param name="sourceId">The sync source (null = the primary).</param>
    public static IObservable<string> UpdateToProvenCommitFromGitHub(
        this IMessageHub hub, string spacePath, string userId, string commitSha,
        Action<string>? onActivityCreated = null, string? sourceId = null)
    {
        // 🚨 NO BRANCH-HEAD FALLBACK. A caller that cannot name the proven commit has not
        // established one — and collapsing that unread state into "then use the branch" is exactly
        // how #1430 put an unvetted tree on two live portals. Fail, loudly, at the call.
        if (string.IsNullOrWhiteSpace(commitSha))
            return Observable.Throw<string>(new ArgumentException(
                $"An unattended GitHub import of '{spacePath}' must name the commit a build proved; "
                + "there is no branch-HEAD fallback (MeshWeaver.Plugins#1430). Trigger "
                + $"{nameof(UpdateToLatestFromGitHub)} only from a human action.",
                nameof(commitSha)));

        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        var shortSha = Short(commitSha);
        // 🚨 #3510 — hold the Space's root for the whole import; see HoldSpaceDuringImport.
        return HoldSpaceDuringImport(hub, spacePath,
            $"GitSync: an unattended import is writing '{spacePath}' at the built commit {shortSha}",
            TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId, "update", requiresCommitAuthority: false,
            () => ForgetANoOpAttempt(hub, spacePath, concluded => hub.RunActivity(spacePath, ActivityCategory.Import,
                new LogMessage(
                        $"Update {spacePath} to the built commit {shortSha}", LogLevel.Information)
                    .WithKey("activity.gitsync.updateToProvenCommit.title",
                        ("space", spacePath), ("sha", shortSha)),
                ctx =>
                {
                    ctx.Log(new LogMessage(
                            $"Fetching {shortSha} — the commit the build proved — from GitHub and "
                            + "importing the deltas…", LogLevel.Information)
                        .WithKey("activity.gitsync.updateToProvenCommit.fetching", ("sha", shortSha)));
                    // force: false — two-way conflict resolution still protects server-side edits,
                    // exactly as the button-driven update does.
                    return sync.ReimportAtCommit(spacePath, commitSha, userId, sourceId, ctx.Log, force: false)
                        .Select(r =>
                        {
                            if (r.PrunedPaths.Count > 0)
                                ctx.Log(PrunedLine(r));
                            LogImportOutcome(ctx, r, commitish: shortSha);
                            concluded(r);
                            return Unit.Default;
                        });
                }, onActivityCreated))));
    }

    /// <summary>
    /// 🚨 <b>The unattended import a PUSH (or the branch reconcile) triggers — at the pushed commit,
    /// with no CI verdict waited for</b> (policy <c>sources-sync-on-push</c>;
    /// <c>Doc/Architecture/SourcesSyncOnPush</c>).
    ///
    /// <para>Same authorization, activity and conflict semantics as
    /// <see cref="UpdateToProvenCommitFromGitHub"/>, and the same no-branch-fallback rule: the caller
    /// names the commit (the push's <c>after</c>, or the head the reconcile resolved). A DISTINCT
    /// surface rather than that method reused, because its activity calls the commit "the built
    /// commit" and "the commit the build proved" — and a pushed commit is precisely the one no build
    /// has proved yet. An activity that says otherwise misleads the person who reads it.</para>
    ///
    /// <para>Inside the import every module is judged alone by its manifest hash (policy
    /// <c>module-sync-per-manifest-hash</c>): unchanged writes nothing, changed syncs, and a module
    /// whose declared platform floor is above the running platform is declined alone.</para>
    /// </summary>
    /// <param name="hub">The hub the activity and the import run on.</param>
    /// <param name="spacePath">The Space to bring to <paramref name="commitSha"/>.</param>
    /// <param name="userId">The GitHub identity whose credential authenticates the pull.</param>
    /// <param name="commitSha">The pushed commit. Required — there is no branch-HEAD fallback.</param>
    /// <param name="trigger">What started it (<c>push</c>, <c>branch reconcile</c>) — shown on the
    /// activity.</param>
    /// <param name="onActivityCreated">Receives the activity path as soon as it exists.</param>
    /// <param name="sourceId">The sync source (null = the primary).</param>
    public static IObservable<string> UpdateToPushedCommitFromGitHub(
        this IMessageHub hub, string spacePath, string userId, string commitSha, string trigger,
        Action<string>? onActivityCreated = null, string? sourceId = null)
    {
        if (string.IsNullOrWhiteSpace(commitSha))
            return Observable.Throw<string>(new ArgumentException(
                $"An unattended GitHub import of '{spacePath}' must name the pushed commit; there is no "
                + "branch-HEAD fallback (MeshWeaver.Plugins#1430).", nameof(commitSha)));

        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        var shortSha = Short(commitSha);
        // 🚨 #3510 — hold the Space's root for the whole import; see HoldSpaceDuringImport.
        return HoldSpaceDuringImport(hub, spacePath,
            $"GitSync: an unattended import ({trigger}) is writing '{spacePath}' at the pushed commit {shortSha}",
            TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId, "update", requiresCommitAuthority: false,
            () => ForgetANoOpAttempt(hub, spacePath, concluded => hub.RunActivity(spacePath, ActivityCategory.Import,
                new LogMessage(
                        $"Update {spacePath} to the pushed commit {shortSha} ({trigger})", LogLevel.Information)
                    .WithKey("activity.gitsync.updateToPushedCommit.title",
                        ("space", spacePath), ("sha", shortSha), ("trigger", trigger)),
                ctx =>
                {
                    ctx.Log(new LogMessage(
                            $"Fetching {shortSha} — the pushed commit; no CI verdict is waited for, each "
                            + "module is judged by its manifest hash — and importing the deltas…",
                            LogLevel.Information)
                        .WithKey("activity.gitsync.updateToPushedCommit.fetching", ("sha", shortSha)));
                    // force: false — two-way conflict resolution still protects server-side edits.
                    return sync.ReimportAtCommit(spacePath, commitSha, userId, sourceId, ctx.Log, force: false)
                        .Select(r =>
                        {
                            if (r.PrunedPaths.Count > 0)
                                ctx.Log(PrunedLine(r));
                            LogImportOutcome(ctx, r, commitish: shortSha);
                            concluded(r);
                            return Unit.Default;
                        });
                }, onActivityCreated))));
    }

    /// <summary>
    /// 🚨 <b>An unattended import that lands on the SEALED commit rather than on the built one</b> —
    /// <see cref="UpdateToProvenCommitFromGitHub"/>'s sibling for the green-build lane's redirect
    /// (MeshWeaver#3845; review on #4576).
    ///
    /// <para><b>Why it is a separate surface and not a parameter.</b> The proven-commit activity
    /// titles its commit <i>"the built commit"</i> and its progress line <i>"the commit the build
    /// proved"</i>. For a redirect that is the one thing that is not true: the commit that lands is
    /// the one this instance's BUNDLES were baked from, and the built commit is precisely what did
    /// NOT arrive. An operator reading the activity — the artefact a person reads, not the server
    /// log — would be told the opposite of what happened. Adding an optional parameter to the
    /// proven-commit method instead would be a binary break for every assembly compiled against its
    /// current signature (a call site bakes its whole argument list), which for this framework
    /// includes prebuilt module bundles.</para>
    ///
    /// <para><paramref name="notice"/> is the gate's own statement, already keyed for the viewer's
    /// language (<c>SealedSyncGate.ImportPlan.Notice</c>): what was asked for, what lands, and what
    /// moves the Space further. It is logged onto the activity BEFORE the fetch, so the record says
    /// why before it says what.</para>
    /// </summary>
    /// <param name="hub">The hub the activity and the import run on.</param>
    /// <param name="spacePath">The Space to bring to <paramref name="commitSha"/>.</param>
    /// <param name="userId">The GitHub identity whose credential authenticates the pull.</param>
    /// <param name="commitSha">The sealed commit. Required — there is no branch-HEAD fallback.</param>
    /// <param name="notice">The gate's viewer-localized lines, or empty.</param>
    /// <param name="onActivityCreated">Receives the activity path as soon as it exists.</param>
    /// <param name="sourceId">The sync source (null = the primary).</param>
    public static IObservable<string> UpdateToSealedCommitFromGitHub(
        this IMessageHub hub, string spacePath, string userId, string commitSha,
        IReadOnlyList<LogMessage> notice, Action<string>? onActivityCreated = null,
        string? sourceId = null)
    {
        if (string.IsNullOrWhiteSpace(commitSha))
            return Observable.Throw<string>(new ArgumentException(
                $"An import of '{spacePath}' at the sealed commit must name it; there is no "
                + "branch-HEAD fallback (MeshWeaver.Plugins#1430).", nameof(commitSha)));

        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        var shortSha = Short(commitSha);
        // 🚨 #3510 — hold the Space's root for the whole import; see HoldSpaceDuringImport.
        return HoldSpaceDuringImport(hub, spacePath,
            $"GitSync: an unattended import is writing '{spacePath}' at the sealed commit {shortSha}",
            TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId, "update", requiresCommitAuthority: false,
            () => ForgetANoOpAttempt(hub, spacePath, concluded => hub.RunActivity(spacePath, ActivityCategory.Import,
                new LogMessage(
                        $"Update {spacePath} to the sealed commit {shortSha}", LogLevel.Information)
                    .WithKey("activity.gitsync.updateToSealedCommit.title",
                        ("space", spacePath), ("sha", shortSha)),
                ctx =>
                {
                    foreach (var line in notice ?? [])
                        ctx.Log(line);
                    ctx.Log(new LogMessage(
                            $"Fetching {shortSha} — the commit this instance's bundles were baked from — "
                            + "from GitHub and importing the deltas…", LogLevel.Information)
                        .WithKey("activity.gitsync.seal.fetching", ("sha", shortSha)));
                    return sync.ReimportAtCommit(spacePath, commitSha, userId, sourceId, ctx.Log, force: false)
                        .Select(r =>
                        {
                            if (r.PrunedPaths.Count > 0)
                                ctx.Log(PrunedLine(r));
                            LogImportOutcome(ctx, r, commitish: shortSha);
                            concluded(r);
                            return Unit.Default;
                        });
                }, onActivityCreated))));
    }

    /// <summary>
    /// <see cref="UpdateToProvenCommitFromGitHub"/> in RECONCILE mode
    /// (<see cref="ImportConflictPolicy.Reconcile"/>): the import re-evaluates the partition against
    /// the tree at <paramref name="commitSha"/> even when the content fingerprint matches a prior
    /// import — for the sealed-publication reconciler, which has measured that the live sources
    /// disagree with the bytes baked from this very commit. Conflict protection stays armed: a
    /// person's edit since the last sync is preserved, an import's own leftovers are not.
    /// </summary>
    /// <param name="hub">The hub to run on.</param>
    /// <param name="spacePath">The Space to reconcile.</param>
    /// <param name="userId">The GitHub identity whose credential authenticates the pull.</param>
    /// <param name="commitSha">The sealed commit. Required.</param>
    /// <param name="onActivityCreated">Receives the activity path as soon as it exists.</param>
    /// <param name="sourceId">The sync source (null = the primary).</param>
    public static IObservable<string> ReconcileAtProvenCommitFromGitHub(
        this IMessageHub hub, string spacePath, string userId, string commitSha,
        Action<string>? onActivityCreated = null, string? sourceId = null)
    {
        if (string.IsNullOrWhiteSpace(commitSha))
            return Observable.Throw<string>(new ArgumentException(
                $"A reconciling GitHub import of '{spacePath}' must name the sealed commit; there is "
                + "no branch-HEAD fallback (MeshWeaver.Plugins#1430).", nameof(commitSha)));

        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        var shortSha = Short(commitSha);
        // 🚨 #3510 — hold the Space's root for the whole import; see HoldSpaceDuringImport.
        return HoldSpaceDuringImport(hub, spacePath,
            $"GitSync: a reconciling import is writing '{spacePath}' at the sealed commit {shortSha}",
            TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId, "update", requiresCommitAuthority: false,
            () => ForgetANoOpAttempt(hub, spacePath, concluded => hub.RunActivity(spacePath, ActivityCategory.Import,
                new LogMessage(
                        $"Reconcile {spacePath} with the sealed commit {shortSha}", LogLevel.Information)
                    .WithKey("activity.gitsync.reconcileAtProvenCommit.title",
                        ("space", spacePath), ("sha", shortSha)),
                ctx =>
                {
                    ctx.Log(new LogMessage(
                            $"Fetching {shortSha} — the commit this instance's bundles were baked from — "
                            + "and reconciling the partition against it…", LogLevel.Information)
                        .WithKey("activity.gitsync.reconcileAtProvenCommit.fetching", ("sha", shortSha)));
                    return sync.ReconcileAtCommit(spacePath, commitSha, userId, sourceId, ctx.Log)
                        .Select(r =>
                        {
                            if (r.PrunedPaths.Count > 0)
                                ctx.Log(PrunedLine(r));
                            LogImportOutcome(ctx, r, commitish: shortSha);
                            concluded(r);
                            return Unit.Default;
                        });
                }, onActivityCreated))));
    }

    /// <summary>How long the best-effort removal of a no-op attempt's activity may take before it is
    /// abandoned with a Warning and the activity stays in the partition.</summary>
    internal static readonly TimeSpan NoOpActivityRemovalBudget = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 🚨 <b>An unattended sync attempt that changed nothing leaves no permanent Activity</b>
    /// (MeshWeaver#8020; <c>Doc/Architecture/GitHubSync</c> → "What an unattended attempt leaves
    /// behind").
    ///
    /// <para>Every unattended import ran as an Activity at <c>{space}/_Activity/{id}</c>, and none was
    /// ever removed — including the ones that found nothing to do. A push to a repository fans out to
    /// every Space that syncs it, and for all but the one or two Spaces whose module moved the answer
    /// is "unchanged": measured on memex-cloud, <c>Hosting/_Activity</c> gained 76 records in 7.6 h
    /// (est. 8–12k since 2026-08-19, none pruned), <c>Essentials/_Activity/833b2845</c> reading
    /// "Re-imported Skipped". The partition grew without bound and blocked the declared retirement of
    /// <c>Plugins/Hosting</c> at the uninstall's 20,000-node verification bound.</para>
    ///
    /// <para><b>The model.</b> The Activity still exists for the life of the run — it is the progress
    /// surface and the cancel handle (<c>Doc/Architecture/ActivityControlPlane</c>). What an attempt
    /// CONCLUDED is recorded on the sync source's own node by the one write path every conclusion
    /// takes (<c>GitHubSyncService.RecordSyncResult</c>): <c>lastSyncAttemptAt</c>,
    /// <c>lastSyncOutcome</c>, <c>lastAttemptedCommitSha</c>, the per-module outcomes. For an attempt
    /// that wrote, pruned, failed, preserved, held or declined nothing (<see cref="IsNoOpAttempt"/>)
    /// that record says everything the Activity could, so the Activity is removed once it has
    /// finished. An attempt with ANY effect or finding keeps its Activity — that is the post-mortem a
    /// person reads, and the one a decline is recorded on (once: the triggers no longer re-attempt a
    /// decline whose condition still holds).</para>
    ///
    /// <para>Only the UNATTENDED surfaces use this. A person's Update, Re-import or Check keeps its
    /// Activity whatever it found: somebody asked, and the answer is theirs to read.</para>
    ///
    /// <para>The removal is best-effort and runs as System (the Activity is a System-owned satellite
    /// of a system-owned Space): a failed delete is logged at Warning and leaves the Activity in
    /// place, exactly as before this change — never a fault of the import, which has concluded.</para>
    /// </summary>
    /// <param name="hub">The hub the activity ran on.</param>
    /// <param name="spacePath">The Space, for the log line.</param>
    /// <param name="run">Starts the activity; the import reports its result through the callback it
    /// is handed, before the activity finishes.</param>
    /// <returns>The activity path, emitted once the activity has finished and, for a no-op, its
    /// removal has ended: removed, or left in place with a Warning when the delete failed or its reply was lost.</returns>
    internal static IObservable<string> ForgetANoOpAttempt(
        IMessageHub hub, string spacePath, Func<Action<StaticRepoImportResult>, IObservable<string>> run)
        => Observable.Defer(() =>
        {
            // Per subscription: written by the import's own Select before the activity finishes,
            // read after RunActivity has emitted — strictly sequential within this one chain.
            StaticRepoImportResult? concluded = null;
            return run(result => concluded = result).SelectMany(activityPath =>
            {
                if (concluded is not { } result || !IsNoOpAttempt(result))
                    return Observable.Return(activityPath);
                var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
                var access = hub.ServiceProvider.GetRequiredService<AccessService>();
                var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
                    ?.CreateLogger("MeshWeaver.GitSync.UnattendedImport");
                return access.RunAsSystem(() => meshService.DeleteNode(activityPath))
                    .Take(1)
                    .DefaultIfEmpty(false)
                    // Bounded (MeshWeaver#8510): the removal is best-effort, so it must not keep the whole
                    // attempt — and the pooled subscription under it — open for hours. Two silo stops
                    // found this chain parked ~4 h after the activity had finished.
                    .Timeout(NoOpActivityRemovalBudget)
                    .Catch((Exception ex) =>
                    {
                        logger?.LogWarning(ex,
                            "[GitSync] {Space}: the attempt changed nothing and is recorded on its sync source, "
                            + "but its activity {Activity} could not be removed — it stays in the partition.",
                            spacePath, activityPath);
                        return Observable.Return(false);
                    })
                    .Select(_ => activityPath);
            });
        });

    /// <summary>
    /// Whether an import attempt changed NOTHING and found nothing a person must read: no node
    /// written or pruned, no write request issued, no failure, no preserved or refused node, no changed
    /// content file, no NodeType held for the first time, no declined module. The fingerprint short-circuit (<c>Skipped</c>) and a module tree
    /// whose every module is unchanged are the usual shapes. Pure.
    /// </summary>
    /// <param name="result">The import's result.</param>
    internal static bool IsNoOpAttempt(StaticRepoImportResult result)
        => !string.Equals(result.Outcome, "Failed", StringComparison.OrdinalIgnoreCase)
           && result.WrittenPaths.IsEmpty
           && result.PrunedPaths.IsEmpty
           && result.WriteRequests == 0
           && result.Failed == 0
           && result.FailedPaths.IsEmpty
           && result.BlockedCreatePaths.IsEmpty
           && result.RefusedContent.IsEmpty
           && !result.PruneRefused
           && result.FoundNothingNew
           && result.BundleHeldNodeTypePaths.IsEmpty
           && result.DeclinedModules.IsEmpty
           && result.UnmetRequirementModules.IsEmpty
           && result.UnverifiedFloorModules.IsEmpty;

    /// <summary>The first 8 characters of a sha — what a human reads in a log line. Anything
    /// shorter than that (a branch name arriving where a sha was expected) is passed through whole,
    /// so the line never silently truncates a ref into an unrecognisable stub.</summary>
    private static string Short(string commitish) =>
        commitish.Length > 8 && commitish.All(char.IsAsciiHexDigit) ? commitish[..8] : commitish;

    /// <summary>Re-import the Space at a chosen commit / branch (mirror to that state) — or, for a
    /// repository whose publication is sealed for this instance, at the SEALED commit
    /// (<see cref="SealedSyncGate.DecideRequestedImport"/>, MeshWeaver#3845 hole 3; the same rule
    /// as <see cref="UpdateToLatestFromGitHub"/>, with the typed commitish in place of the branch).
    /// <paramref name="sourceId"/> selects the sync source (null = the primary).</summary>
    public static IObservable<string> ReimportFromGitHub(
        this IMessageHub hub, string spacePath, string commitish, string userId,
        Action<string>? onActivityCreated = null, string? sourceId = null, bool force = false)
    {
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        // 🚨 #3510 — hold the Space's root for the whole import; see HoldSpaceDuringImport. This is
        // the path the SETTINGS TAB's manual re-import takes (GitHubSyncSettingsTab), and it writes
        // the same tree the unattended imports do; it was missed on the first pass, which is the
        // very defect that section names — a guard whose reach is assumed reads as a guarantee it
        // does not keep.
        //
        // 🚨 #5140 — and authorized like every other trigger: the CLICK authorizes, the SYSTEM
        // executes (TriggerAuthorizedAsSystem). This path used to run its activity and its import
        // under the CALLER, so on a system-owned Space — where no person holds a write grant — it
        // worked only for whoever still held a leftover Admin grant the retraction had missed, and
        // it failed for the platform admin. Choosing the commit a Space is mirrored to is not a mere
        // convergence (any reader may converge to the branch head with `update`), so it takes the
        // commit authority: Update on the Space, or a platform admin.
        return HoldSpaceDuringImport(hub, spacePath,
            $"GitSync: a re-import is writing '{spacePath}' at {commitish}",
            TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId, "reimport", requiresCommitAuthority: true,
            () => hub.RunActivity(spacePath, ActivityCategory.Import,
            new LogMessage($"Re-import {spacePath} at {commitish}", LogLevel.Information)
                .WithKey("activity.gitsync.reimport.title", ("space", spacePath), ("commitish", commitish)),
            ctx =>
            {
                IObservable<Unit> AsAsked()
                {
                    ctx.Log(new LogMessage(
                            $"Fetching {commitish} from GitHub and importing the deltas…", LogLevel.Information)
                        .WithKey("activity.gitsync.reimport.fetching", ("commitish", commitish)));
                    // ctx.Log as the progress sink: files dropped from the import (parse failures)
                    // append an Error line here and flip the terminal status to Failed.
                    return sync.ReimportAtCommit(spacePath, commitish, userId, sourceId, ctx.Log, force).Select(r =>
                    {
                        // 🚨 NAME every pruned node on the user-facing activity (issue #604): a prune
                        // deletes user-visible data, and "pruned N" alone left no record of WHAT.
                        if (r.PrunedPaths.Count > 0)
                            ctx.Log(PrunedLine(r));
                        LogImportOutcome(ctx, r, commitish);
                        return Unit.Default;
                    });
                }

                // 🚨 The typed commitish is ASKED, not granted (#3845 hole 3): the field accepts a
                // branch, so without the seal this was a tip import with a text box in front of it.
                return sync.ReadConfig(spacePath, sourceId).Take(1).SelectMany(config =>
                    NameReadIdentity(ctx, sync, userId, config?.RepositoryUrl).SelectMany(_ =>
                    config?.RepositoryUrl is not { Length: > 0 } || config.Direction == SyncDirection.ExportOnly
                        ? AsAsked()
                        : PlanRequestedImport(hub, config, commitish)
                            .SelectMany(plan => plan switch
                            {
                                { Proceed: false } => Held(ctx, plan),
                                { Redirected: true } => AtSealedCommit(ctx, sync, plan, spacePath, userId, sourceId, force),
                                _ => AsAsked(),
                            })));
            }, onActivityCreated)));
    }

    /// <summary>
    /// One user-facing line for an import outcome.
    ///
    /// <para>🚨 "Skipped" is the one outcome that reports a success on evidence THIS run never
    /// gathered: it means a prior import already recorded this exact content fingerprint, so the
    /// short-circuit fired and the partition was never read. Rendered as
    /// <c>Skipped (0 node(s))</c> it was indistinguishable from "checked, nothing to do" — which is
    /// how a genuinely-behind Space read as up to date (issue #1326). Name the evidence.</para>
    /// </summary>
    private static string DescribeOutcome(StaticRepoImportResult result) =>
        IsSkipped(result)
            ? "Skipped — an earlier FULL import already recorded this exact content at fingerprint "
              + $"{result.Fingerprint} ({result.Partition}/_Activity/import-{result.Fingerprint}), "
              + "so the partition was not re-read"
            : $"{result.Outcome} ({result.Count} node(s))";

    private static bool IsSkipped(StaticRepoImportResult result) =>
        string.Equals(result.Outcome, "Skipped", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 🚨 <b>Issue #4456 — an import that LOST nodes must not render as a green activity.</b>
    ///
    /// <para>Every outcome line here was written at <see cref="LogLevel.Information"/>, whatever the
    /// import actually did. <c>RunActivity</c> derives the activity's <c>maxSeverity</c> and terminal
    /// <c>status</c> from the levels of the lines it collects, so a GitSync import that dropped a
    /// source node reported <c>maxSeverity: Information</c> and <c>status: Succeeded</c> — measured
    /// on memex.systemorph.com, 2026-09-15, on the very import that lost
    /// <c>Hosting/Deployment/Source/SelfUpdateRouting</c>. The outcome word sat in the middle of a
    /// green sentence, the failure count was not in it at all, and nothing anywhere said WHICH node.
    /// Five NodeTypes then parked on that symbol, and the first sign anyone had was a compile error
    /// on a file that is plainly in git.</para>
    ///
    /// <para>So the LEVEL follows the outcome: <c>Failed</c> is an error, any <c>ImportedWith…</c> is
    /// a warning (nodes did not land, creates were blocked, or assets were refused — every one of
    /// them a state the partition is left INCOMPLETE in), and everything else stays
    /// informational.</para>
    /// </summary>
    private static LogLevel LevelFor(StaticRepoImportResult result) =>
        string.Equals(result.Outcome, "Failed", StringComparison.OrdinalIgnoreCase)
            ? LogLevel.Error
            : result.Outcome.StartsWith("ImportedWith", StringComparison.OrdinalIgnoreCase)
                ? LogLevel.Warning
                : LogLevel.Information;

    /// <summary>
    /// 🚨 <b>Issue #4459 / #4456 — the ONE place a sync activity reports an import's outcome.</b>
    /// The nodes that did not land are named FIRST (and at Warning, which is what colours the
    /// activity), then the outcome line. Every call site goes through this rather than logging
    /// <see cref="ImportedLine"/> directly, so a fifth one cannot quietly re-acquire the
    /// green-on-a-partial-import shape the issues were filed on.
    /// </summary>
    private static void LogImportOutcome(
        ActivityContext ctx, StaticRepoImportResult result, string? commitish)
    {
        if (FailedNodesLine(result) is { } failedNodes)
            ctx.Log(failedNodes);
        if (BundleHeldLine(result) is { } bundleHeld)
            ctx.Log(bundleHeld);
        if (ModulesDeclinedLine(result) is { } modulesDeclined)
            ctx.Log(modulesDeclined);
        if (ModulesRequirementUnmetLine(result) is { } requirementUnmet)
            ctx.Log(requirementUnmet);
        if (ModulesFloorUnverifiedLine(result) is { } floorUnverified)
            ctx.Log(floorUnverified);
        ctx.Log(ImportedLine(result,
            result.FittingCommitSha is { Length: > 8 } fitting ? fitting[..8] : result.FittingCommitSha ?? commitish));
    }

    /// <summary>
    /// The modules this import did not write because their sources changed after their platform floor
    /// was last stamped while this instance runs behind a newer platform it knows of
    /// (<c>ModuleSyncDecision.HoldUnverifiedFloors</c>). Named apart from
    /// <see cref="ModulesDeclinedLine"/>: these modules declare no newer floor, they have none stamped
    /// for these sources yet, so the stamp OR the roll releases them. Warning, in the viewer's language,
    /// with the platforms as arguments.
    /// </summary>
    internal static LogMessage? ModulesFloorUnverifiedLine(StaticRepoImportResult result)
    {
        if (result.UnverifiedFloorModules.Count == 0)
            return null;
        var modules = string.Join(", ", result.UnverifiedFloorModules);
        var running = PrebuiltAdoptionPolicy.RunningPlatformVersion ?? "?";
        var available = result.UnverifiedFloorAvailablePlatform ?? "?";
        return new LogMessage(
                $"⛔ {result.UnverifiedFloorModules.Count} module(s) not written — their sources changed after "
                + $"their platform floor was last stamped, and this instance runs {running} while {available} "
                + $"is available: {modules}. Modules not listed here are not held by this; these sync once "
                + "their floor is stamped or this instance's platform is rolled forward.",
                LogLevel.Warning)
            .WithKey("activity.gitsync.modulesFloorUnverified",
                ("count", result.UnverifiedFloorModules.Count), ("running", running),
                ("available", available), ("modules", modules));
    }

    /// <summary>
    /// The modules this import did not write because each declares a platform floor above the
    /// running platform — the one per-module decline of policy <c>module-sync-per-manifest-hash</c>,
    /// named on the activity in the viewer's language. Warning: those modules are deliberately not at
    /// the commit the rest of the Space took, and every sibling module synced.
    /// </summary>
    private static LogMessage? ModulesDeclinedLine(StaticRepoImportResult result)
    {
        if (result.DeclinedModules.Count == 0)
            return null;
        var modules = string.Join(", ", result.DeclinedModules);
        var running = PrebuiltAdoptionPolicy.RunningPlatformVersion ?? "?";
        return new LogMessage(
                $"⛔ {result.DeclinedModules.Count} module(s) not written — each declares a platform newer "
                + $"than the running {running}: {modules}. Modules not listed here are not held by this; these "
                + "sync once this instance's platform is rolled forward.",
                LogLevel.Warning)
            .WithKey("activity.gitsync.modulesDeclined",
                ("count", result.DeclinedModules.Count), ("running", running), ("modules", modules));
    }

    /// <summary>
    /// The modules this import did not write because each requires a newer version of a module this
    /// instance has loaded (an absent dependency is not judged — that module syncs). Named apart from
    /// <see cref="ModulesDeclinedLine"/> because the remedy differs: the dependency must load, the
    /// platform is not behind. It makes no claim about the other modules — on a no-op import nothing
    /// was written at all. Warning, in the viewer's language.
    /// </summary>
    internal static LogMessage? ModulesRequirementUnmetLine(StaticRepoImportResult result)
    {
        if (result.UnmetRequirementModules.Count == 0)
            return null;
        var modules = string.Join(", ", result.UnmetRequirementModules);
        return new LogMessage(
                $"⛔ {result.UnmetRequirementModules.Count} module(s) not written — each requires a newer "
                + $"version of a module this instance has loaded: {modules}. Modules not listed here are not "
                + "held by this; these sync on the import after a satisfying version is loaded.",
                LogLevel.Warning)
            .WithKey("activity.gitsync.modulesRequirementUnmet",
                ("count", result.UnmetRequirementModules.Count), ("modules", modules));
    }

    /// <summary>
    /// 🚨 <b>The NodeTypes whose SOURCES this import held for their bundle</b> (MeshWeaver#3845
    /// hole 4) — named on the activity, in the viewer's language, by every import path at once,
    /// because they all end here.
    ///
    /// <para>Warning, not Information: the Space is deliberately NOT at the commit the rest of it
    /// took, and a reader who is told only "Imported" would draw the opposite conclusion. The
    /// activity's terminal status therefore reads <c>Warning</c>, which is the honest state — nothing
    /// failed, and nothing is complete either.</para>
    /// </summary>
    private static LogMessage? BundleHeldLine(StaticRepoImportResult result)
    {
        if (result.BundleHeldNodeTypePaths.Count == 0)
            return null;
        const int Named = 10;
        var paths = string.Join(", ", result.BundleHeldNodeTypePaths.Take(Named))
            + (result.BundleHeldNodeTypePaths.Count > Named
                ? $", … (+{result.BundleHeldNodeTypePaths.Count - Named} more)"
                : "");
        return new LogMessage(
                $"⏸ {result.BundleHeldNodeTypePaths.Count} NodeType(s) keep the sources their adopted "
                + "build was compiled from — no bundle for this instance's framework identity carries "
                + $"the repository's newer sources yet: {paths}. They advance when one does, or when "
                + "this instance rolls onto a platform that has one.",
                LogLevel.Warning)
            .WithKey("activity.gitsync.bundleHeldTypes",
                ("count", result.BundleHeldNodeTypePaths.Count), ("paths", paths));
    }

    /// <summary>
    /// 🚨 <b>Issue #4459 / #4456 — the sentence that NAMES what did not land.</b> The importer
    /// reports its failures as paths now (<see cref="StaticRepoImportResult.FailedPaths"/>); this is
    /// where an operator reading the sync activity sees them. Bounded, so a pathological source
    /// cannot write an unbounded activity line.
    /// </summary>
    private static LogMessage? FailedNodesLine(StaticRepoImportResult result)
    {
        if (result.FailedPaths.Count == 0)
            return null;
        const int Named = 10;
        var paths = string.Join("; ", result.FailedPaths
                .Take(Named)
                .Select(f => $"{f.NodePath} ({f.Reason})"))
            + (result.FailedPaths.Count > Named
                ? $", … (+{result.FailedPaths.Count - Named} more)"
                : "");
        return new LogMessage(
                $"⚠ {result.FailedPaths.Count} node(s) did NOT land — the mesh does NOT hold this "
                + $"content, so anything referencing them will not compile: {paths}",
                LogLevel.Warning)
            .WithKey("activity.gitsync.failedNodes",
                ("count", result.FailedPaths.Count), ("paths", paths));
    }

    /// <summary>
    /// The terminal import line, keyed so a German viewer reads it in German (#3281). Four keys
    /// rather than a single <c>{outcome}</c> argument over <see cref="DescribeOutcome"/>: the
    /// skipped branch IS a sentence — #1326's evidence-naming wording — and folding it into an
    /// argument would carry that whole English sentence, untranslated, into every language.
    ///
    /// <para><c>result.Outcome</c> itself stays as written: it is the importer's own outcome TOKEN
    /// (<c>Imported</c> / <c>Created</c> / <c>Skipped</c>), the same identifier the marker node and
    /// the import ledger record, so translating it would fork the vocabulary an operator greps.</para>
    /// </summary>
    private static LogMessage ImportedLine(StaticRepoImportResult result, string? commitish)
    {
        var markerPath = $"{result.Partition}/_Activity/import-{result.Fingerprint}";

        if (IsSkipped(result))
            return commitish is null
                ? new LogMessage($"Imported {DescribeOutcome(result)}.", LogLevel.Information)
                    .WithKey("activity.gitsync.import.skipped",
                        ("fingerprint", result.Fingerprint), ("markerPath", markerPath))
                : new LogMessage(
                        $"Re-imported {DescribeOutcome(result)} at {commitish}.", LogLevel.Information)
                    .WithKey("activity.gitsync.reimport.skipped",
                        ("fingerprint", result.Fingerprint), ("markerPath", markerPath),
                        ("commitish", commitish));

        // 🚨 #4459/#4456 — the LEVEL follows the outcome (see LevelFor); the nodes that did not land
        // get their OWN keyed line (see FailedNodesLine), so a German reader gets a German sentence
        // around the paths rather than an English one smuggled in as an argument.
        var level = LevelFor(result);
        return commitish is null
            ? new LogMessage($"Imported {DescribeOutcome(result)}.", level)
                .WithKey("activity.gitsync.import.done",
                    ("outcome", result.Outcome), ("count", result.Count))
            : new LogMessage(
                    $"Re-imported {DescribeOutcome(result)} at {commitish}.", level)
                .WithKey("activity.gitsync.reimport.done",
                    ("outcome", result.Outcome), ("count", result.Count), ("commitish", commitish));
    }

    /// <summary>
    /// The merge outcome line. The refusal carries GitHub's own <c>{detail}</c> — an upstream
    /// sentence no catalog can hold — behind a lead the platform owns and therefore translates.
    /// </summary>
    private static LogMessage MergedLine(int number, GitHubMergeResult result)
    {
        if (!result.Merged)
            return new LogMessage(
                    $"Pull request #{number} was not merged: {result.Message}", LogLevel.Information)
                .WithKey("activity.gitsync.merge.notMerged",
                    ("number", number), ("detail", result.Message));

        if (result.Sha is not { Length: > 0 } sha)
            return new LogMessage($"Pull request #{number} merged.", LogLevel.Information)
                .WithKey("activity.gitsync.merge.merged", ("number", number));

        var shortSha = sha[..Math.Min(8, sha.Length)];
        return new LogMessage($"Pull request #{number} merged ({shortSha}).", LogLevel.Information)
            .WithKey("activity.gitsync.merge.mergedAt", ("number", number), ("sha", shortSha));
    }

    /// <summary>The prune audit line — see the 🚨 at both call sites (issue #604).</summary>
    private static LogMessage PrunedLine(StaticRepoImportResult result) =>
        new LogMessage(
                $"Pruned {result.PrunedPaths.Count} node(s) absent from the repo: "
                + string.Join(", ", result.PrunedPaths),
                LogLevel.Information)
            .WithKey("activity.gitsync.prunedNodes",
                ("count", result.PrunedPaths.Count), ("paths", string.Join(", ", result.PrunedPaths)));

    /// <summary>Create a branch from a base ref on the configured repo. The caller's click authorizes (Update on the Space, or a platform admin) and the activity executes as System, like commit: a synced Space is system-owned, so a caller-identity create of the activity was refused for everyone (#8928).</summary>
    public static IObservable<string> CreateBranchOnGitHub(
        this IMessageHub hub, string spacePath, string newBranch, string baseRef, string userId,
        Action<string>? onActivityCreated = null)
    {
        var pr = hub.ServiceProvider.GetRequiredService<PullRequestService>();
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        return TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId: null, "branch", requiresCommitAuthority: true,
            () => hub.RunActivity(spacePath, ActivityCategory.DataUpdate,
                new LogMessage($"Create branch {newBranch}", LogLevel.Information)
                    .WithKey("activity.gitsync.branch.title", ("branch", newBranch)),
                ctx =>
                {
                    ctx.Log(new LogMessage(
                            $"Creating branch '{newBranch}' from '{baseRef}' on GitHub…", LogLevel.Information)
                        .WithKey("activity.gitsync.branch.creating",
                            ("branch", newBranch), ("baseRef", baseRef)));
                    return pr.CreateBranch(spacePath, newBranch, baseRef, userId).Select(b =>
                    {
                        var sha = b.CommitSha[..Math.Min(8, b.CommitSha.Length)];
                        ctx.Log(new LogMessage($"Branch '{b.Branch}' created at {sha}.", LogLevel.Information)
                            .WithKey("activity.gitsync.branch.created", ("branch", b.Branch), ("sha", sha)));
                        return Unit.Default;
                    });
                }, onActivityCreated));
    }

    /// <summary>Submit (open) the draft pull request at <paramref name="prPath"/> on GitHub. The caller's click authorizes (Update on the Space, or a platform admin) and the activity executes as System, like commit: a synced Space is system-owned, so a caller-identity create of the activity was refused for everyone (#8928).</summary>
    public static IObservable<string> OpenPullRequestOnGitHub(
        this IMessageHub hub, string spacePath, string prPath, string userId,
        Action<string>? onActivityCreated = null)
    {
        var pr = hub.ServiceProvider.GetRequiredService<PullRequestService>();
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        return TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId: null, "pull request", requiresCommitAuthority: true,
            () => hub.RunActivity(spacePath, ActivityCategory.DataUpdate,
                new LogMessage("Open pull request", LogLevel.Information)
                    .WithKey("activity.gitsync.pr.title"),
                ctx =>
                {
                    ctx.Log(new LogMessage("Opening the pull request on GitHub…", LogLevel.Information)
                        .WithKey("activity.gitsync.pr.opening"));
                    return pr.Submit(spacePath, prPath, userId).Select(info =>
                    {
                        ctx.Log(new LogMessage(
                                $"Pull request #{info.Number} opened — {info.Url}", LogLevel.Information)
                            .WithKey("activity.gitsync.pr.opened",
                                ("number", info.Number), ("url", info.Url)));
                        return Unit.Default;
                    });
                }, onActivityCreated));
    }

    /// <summary>
    /// Writes WHO reads the repository on the activity — the person's connected credential, a token
    /// the source declared (by its configuration key), or the GitHub App installation — by name, never
    /// a token (<see cref="GitHubSyncService.ReadIdentityFor"/>, the same decision the read takes).
    /// Without it an import said "Imported" and nothing about its credential, so nobody could show
    /// that a sync ran on the App rather than on a personal access token. A Space with no repository
    /// or one on a git hosting provider (its own identity, <see cref="IGitHostingProvider"/>) writes nothing;
    /// a reading that faults says so at Warning and never stops the sync.
    /// </summary>
    internal static IObservable<Unit> NameReadIdentity(
        ActivityContext ctx, GitHubSyncService sync, string userId, string? repositoryUrl)
    {
        if (repositoryUrl is not { Length: > 0 })
            return Observable.Return(Unit.Default);
        // A hosting provider's source reads with that provider's own instance identity, not a
        // GitHub one: nothing to name here. Resolved on subscribe, so an ambiguous URL faults the
        // reading (logged below at Warning) instead of throwing out of this call.
        return Observable.Defer(() => sync.HostingProviders.For(repositoryUrl) is not null
                ? Observable.Empty<GitHubReadIdentity>()
                : sync.ReadIdentityFor(userId, repositoryUrl).Take(1))
            .Do(identity => ctx.Log(identity.ToLogMessage()))
            .Select(_ => Unit.Default)
            .DefaultIfEmpty(Unit.Default)
            .Catch((Exception _) =>
            {
                ctx.Log(new LogMessage("GitHub identity: could not be read.", LogLevel.Warning)
                    .WithKey("activity.gitsync.identity.unreadable"));
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>Ask GitHub (live) for the configured branch's HEAD + whether the Space is up to date.
    /// <paramref name="sourceId"/> selects the sync source (null = the primary). Informational: any
    /// signed-in caller who can Read the Space may check; the activity executes as System.</summary>
    public static IObservable<string> CheckBranchStateOnGitHub(
        this IMessageHub hub, string spacePath, string userId, Action<string>? onActivityCreated = null,
        string? sourceId = null)
    {
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        return TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId, "check", requiresCommitAuthority: false,
            () => hub.RunActivity(spacePath, ActivityCategory.Unknown,
                new LogMessage($"Check branch of {spacePath}", LogLevel.Information)
                    .WithKey("activity.gitsync.check.title", ("space", spacePath)),
                ctx =>
                {
                    ctx.Log(new LogMessage("Asking GitHub for the branch state…", LogLevel.Information)
                        .WithKey("activity.gitsync.check.asking"));
                    return sync.ReadConfig(spacePath, sourceId).Take(1)
                        .SelectMany(config => NameReadIdentity(ctx, sync, userId, config?.RepositoryUrl))
                        .SelectMany(_ => sync.AskBranchState(spacePath, userId, sourceId)).Select(st =>
                    {
                        var sha = st.HeadCommitSha[..Math.Min(8, st.HeadCommitSha.Length)];
                        ctx.Log(new LogMessage(
                                $"Branch '{st.Branch}' is at {sha} — "
                                + (st.UpToDate
                                    ? "your Space is up to date."
                                    : "your Space is behind (use Update to latest)."),
                                LogLevel.Information)
                            .WithKey(st.UpToDate
                                    ? "activity.gitsync.check.upToDate"
                                    : "activity.gitsync.check.behind",
                                ("branch", st.Branch), ("sha", sha)));
                        return Unit.Default;
                    });
                }, onActivityCreated));
    }

    /// <summary>Sync the configured repo's issues into <c>{space}/_Issue/{number}</c> nodes.
    /// <paramref name="state"/> optionally filters to open/closed (null = all). Like update, it converges
    /// the Space to the repository, so Read on the Space (or a platform admin) authorizes it and the
    /// activity executes as System (#8928).</summary>
    public static IObservable<string> SyncIssuesFromGitHub(
        this IMessageHub hub, string spacePath, string userId, GitHubIssueState? state = null,
        Action<string>? onActivityCreated = null)
    {
        var issues = hub.ServiceProvider.GetRequiredService<IssueService>();
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        return TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId: null, "issues", requiresCommitAuthority: false,
            () => hub.RunActivity(spacePath, ActivityCategory.Import,
                new LogMessage($"Sync issues of {spacePath}", LogLevel.Information)
                    .WithKey("activity.gitsync.issues.title", ("space", spacePath)),
                ctx =>
                {
                    ctx.Log(new LogMessage(
                            "Listing issues on GitHub and mirroring them into the Space…", LogLevel.Information)
                        .WithKey("activity.gitsync.issues.listing"));
                    return issues.SyncIssues(spacePath, userId, state).Select(count =>
                    {
                        ctx.Log(new LogMessage($"Synced {count} issue(s).", LogLevel.Information)
                            .WithKey("activity.gitsync.issues.synced", ("count", count)));
                        return Unit.Default;
                    });
                }, onActivityCreated));
    }

    /// <summary>Merge an open pull request on the configured repo with the given strategy. The caller's click authorizes (Update on the Space, or a platform admin) and the activity executes as System, like commit: a synced Space is system-owned, so a caller-identity create of the activity was refused for everyone (#8928).</summary>
    public static IObservable<string> MergePullRequestOnGitHub(
        this IMessageHub hub, string spacePath, int number, GitHubMergeMethod method, string userId,
        Action<string>? onActivityCreated = null)
    {
        var pr = hub.ServiceProvider.GetRequiredService<PullRequestService>();
        var sync = hub.ServiceProvider.GetRequiredService<GitHubSyncService>();
        return TriggerAuthorizedAsSystem(hub, sync, spacePath, sourceId: null, "merge", requiresCommitAuthority: true,
            () => hub.RunActivity(spacePath, ActivityCategory.DataUpdate,
                new LogMessage($"Merge pull request #{number}", LogLevel.Information)
                    .WithKey("activity.gitsync.merge.title", ("number", number)),
                ctx =>
                {
                    ctx.Log(new LogMessage(
                            $"Merging pull request #{number} ({method}) on GitHub…", LogLevel.Information)
                        // `method` is the GitHubMergeMethod wire identifier (merge / squash / rebase) —
                        // the same token the GitHub API takes, so it rides untranslated by design.
                        .WithKey("activity.gitsync.merge.merging", ("number", number), ("method", method)));
                    return pr.Merge(spacePath, number, method, null, null, userId).Select(r =>
                    {
                        ctx.Log(MergedLine(number, r));
                        return Unit.Default;
                    });
                }, onActivityCreated));
    }
}
