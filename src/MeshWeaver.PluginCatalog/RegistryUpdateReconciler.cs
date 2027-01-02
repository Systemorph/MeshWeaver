using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using MeshWeaver.Data;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.SelfUpdate;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// How a REGISTRY-ONLY installation learns that an installed module changed — by READING the
/// registry's own package feed, which is a fact it can obtain, instead of waiting for a
/// notification that can never reach it (Systemorph/MeshWeaver#1318).
///
/// <para><b>What was broken.</b> The only mechanism that turned "a module changed" into "the
/// instances that installed it find out" was <see cref="PluginUpdateWatcher"/>, which subscribes to
/// a <c>BuildCompletion</c> node at <c>Admin/_Build/{owner}.{repo}</c>. Across the whole tree that
/// node is constructed in exactly ONE place — <c>GitHubWebhookProcessor</c>, handling a GitHub
/// <c>workflow_run</c> webhook. A consumer that installs over HTTP with an instance token holds no
/// GitHub credential, receives no webhooks, and has no catalog node naming a source repo, so the
/// watcher opened zero subscriptions: registered, live, and completely inert. Auto-update was
/// therefore dead end to end on such an installation — <see cref="PackageManifest.AutoUpdate"/> was
/// stamped at install time and nothing ever fired it, which is why a package left at an old version
/// needed a human to click Provision.</para>
///
/// <para><b>Read the witness, do not wait to be told.</b> There is no change feed that could carry
/// the registry's commits here: the <c>PostgreSqlChangeListener</c> feed is live (since #1816) but
/// is scoped to THIS deployment's database, and the registry is a DIFFERENT deployment with a
/// different database, so neither a durable row nor a <c>NOTIFY</c> is shared. What IS
/// shared is the authenticated feed this installation already installs from: <c>GET /api/plugins</c>
/// returns every package's <see cref="PackageManifest.ModuleVersion"/>, the same content identity
/// the install records carry. Comparing the two answers "has anything changed" outright, with no
/// signal, no HMAC, no subscription registry to maintain, and no second wire protocol to keep in
/// step with the first. That is the shape <c>BuildProtocolDriver.FollowGo</c> arrived at for the
/// cross-cluster case (#1440/#1450): end on a fact you can read.</para>
///
/// <para>🚨 <b>Three events and a floor — never "the next boot" (#3650).</b> This service used to
/// run the reconcile ONCE, at boot, on the reasoning that the restart is the fan-out (plugin content
/// and the image ship from the same CI, and a portal rolls onto each image). That bound stopped
/// being honest the day the module lane became eager (rule R3 of
/// <c>Doc/Architecture/ModuleAdoptionPolicy</c>, maintainer 2026-09-07: <i>as soon as a new module
/// version ships, we start using it</i>): a module publish is not an image roll, so "the next boot"
/// could be days away, and a deployment running its previous generation of a module (#3649) had no
/// event at all that would ever re-examine it. The reconcile now runs on:</para>
/// <list type="bullet">
///   <item><b>Boot</b> — one full pass per process start, as before, with its retry budget and its
///   deferral (below).</item>
///   <item><b>A module-published broadcast</b> — the registry POSTs a <see cref="ModulePublished"/>
///   record to this installation's webhook inbox the moment a bundle is published; the inbox is the
///   reconcile ledger node this service owns (<see cref="LedgerPath"/>), so the delivery lands as a
///   durable <c>WebhookEvent</c> and is drained from here for THAT package alone
///   (<see cref="ReconcileModule"/>). A wake-up, never the truth: the drain reads the registry's own
///   index and runs the same decision the boot runs. "Ships" → "used" is minutes.</item>
///   <item><b>The safety net</b> — every <see cref="PluginCatalogOptions.ReconcileSafetyNetInterval"/>
///   (30 min), a full pass against each registry's feed. Not a poll that drives the update: the
///   broadcast does that. It is the bound on how long a lost broadcast can hide — the
///   <c>HomeUrl</c> the registry recorded, the inbox allowlist slot and the ingress between them all
///   fail SILENTLY, and an installation whose broadcast channel is dead is byte-identical to one
///   that is up to date. The same reasoning, and the same shape, as
///   <c>SelfUpdate:SafetyNetCheckInterval</c> (#2494).</item>
/// </list>
/// <para>Every pass — boot, drain, broadcast, safety net — runs on ONE serialized lane
/// (<see cref="OnLane"/>): a landing wave ends by proposing the mesh's module set (#3395), and two
/// waves interleaving would let one propose the other's half-landed mix. A human opening the
/// catalog page still reads the same feed and offers the same Update.</para>
///
/// <para>🚨 <b>A boot read that fails past its budget is DEFERRED, not dropped
/// (Systemorph/MeshWeaver#2888).</b> The 2026-08-31 fix taught the boot read to re-ask a transient
/// answer (503/429/gateway) within a ~26 s budget. That narrowed the failure, and the residual bit
/// the same day: a registry down for longer than the budget left a pod unreconciled for the rest
/// of its life, with one Error line on one pod as the only witness — and the line's own "next
/// chance is a human opening the catalog page" was false, because the catalog page only RENDERS
/// the feed; it never ran the reconcile. Two things change, and neither is a clock:
/// <list type="bullet">
///   <item><b>The skipped reconcile is recorded as PENDING</b> on the node this service owns
///   (<see cref="LedgerPath"/>, a <see cref="RegistryReconcileLedger"/>), and platform admins get
///   ONE <c>Admin</c>-anchored bell notification naming the registry, the attempts and the
///   registry's own last answer — the same surface <see cref="StartupErrorNotifier"/> uses for a
///   degraded boot.</item>
///   <item><b>The next successful feed read drains it.</b> Every registry contact this
///   installation makes goes through <see cref="RegistryPackageSource.ListPackages"/> — a catalog
///   open, an install, the Store's count — and that method hands each successful read back here
///   (<see cref="OnFeedRead"/>). A pending registry then gets the reconcile the boot skipped, from
///   the packages that read already returned: no second read, no timer, no new caller to remember
///   anything.</item>
/// </list></para>
///
/// <para><b>An installation with no registry keeps working.</b> With no registry configured this
/// service resolves no registry source and does nothing at all — the git path stays correct for the
/// registry instance itself, which legitimately reads GitHub and is served by
/// <see cref="PluginUpdateWatcher"/>. The two are complements, not alternatives: the watcher is how
/// the REGISTRY learns from GitHub, this is how a CONSUMER learns from the registry, and both hand
/// the decision to the one <see cref="PackageUpdateReconciler"/> so they can never disagree about
/// what "changed" means or about who opted into an unattended install.</para>
///
/// <para>Sequenced AFTER <see cref="InstanceAutoRegistrationService.Completed"/> — the same
/// ordering idiom <see cref="ModuleDiscoveryService"/> uses, and for the same reason: both write
/// through the same package partitions, and phase 2 of that service is what mints the instance key
/// this one authenticates with. Instance-scoped, so its subscriptions live and die with the mesh.
/// Reactive throughout.</para>
/// </summary>
public sealed class RegistryUpdateReconciler : IHostedService, IDisposable
{
    private readonly IMessageHub hub;
    private readonly ILogger<RegistryUpdateReconciler> logger;
    private readonly CompositeDisposable subscriptions = new();

    /// <summary>The held-NodeType lane's per-package attempts (<see cref="HeldNodeTypeBundleRetry"/>) —
    /// instance state, one per mesh.</summary>
    private readonly HeldNodeTypeBundleRetry heldBundles = new();

    /// <summary>Warns about a registry's undelivered modules once per CHANGE, not once per pass.</summary>
    private readonly UndeliveredWarningGate undeliveredWarnings = new();

    /// <summary>The boot reconcile's end, replayed to whoever asks after the fact.</summary>
    private readonly AsyncSubject<Unit> bootReconciled = new();

    /// <summary>
    /// Completes once the BOOT reconcile pass has finished — succeeded, faulted, or had no registry
    /// to read — and replays that to late subscribers (<c>AsyncSubject</c>), the same shape as
    /// <see cref="InstanceAutoRegistrationService.Completed"/>. The signal an unattended writer of
    /// the same partitions waits on before it writes (the boot repair pass's re-assert,
    /// MeshWeaver#4812 — review on #4985): the boot reconcile can APPLY a moved module hash into a
    /// package's partition, and two unattended passes must not write one partition at once. The
    /// later inbox and safety-net passes run on this service's own serialised lane and are not
    /// covered by it. Never emits on an instance whose hosted service was not started.
    /// </summary>
    public IObservable<Unit> BootReconciled => bootReconciled;

    private void MarkBootReconciled()
    {
        bootReconciled.OnNext(Unit.Default);
        bootReconciled.OnCompleted();
    }

    /// <summary>Id of the ledger node — an underscore-prefixed sibling in the install-records
    /// partition, exactly like <c>_DefaultInstallLedger</c>.</summary>
    public const string LedgerId = "_RegistryReconcileLedger";

    /// <summary>The node this service owns: the per-registry reconcile state, see
    /// <see cref="RegistryReconcileLedger"/>.</summary>
    public const string LedgerPath = PackageInstaller.InstalledPartition + "/" + LedgerId;

    /// <summary>The ledger's own node type — deliberately distinct from <c>Package</c> so it never
    /// appears in installed-package enumerations (the <c>_DefaultInstallLedger</c> lesson).</summary>
    public const string LedgerNodeType = "RegistryReconcileLedger";

    /// <summary>
    /// How many times a transport-level failure of the feed read is re-attempted within the boot
    /// reconcile (see the RetryWhen in <see cref="ReconcileRegistry"/>). Small on purpose: this
    /// bounds a cold pod's startup work, and the retries exist to survive a hiccup, not to wait out
    /// an outage. An outage longer than the budget is DEFERRED (see the type remarks), never waited out.
    /// </summary>
    internal const int FeedReadRetries = 3;

    /// <summary>Exponential-ish backoff between feed-read attempts: 2 s, 6 s, 18 s.</summary>
    private static TimeSpan FeedReadBackoff(int attempt) =>
        TimeSpan.FromSeconds(2 * Math.Pow(3, attempt));

    /// <summary>
    /// What this process knows about each configured registry, keyed by URL — THE state for the
    /// running process; the ledger node is its durable projection. Instance-scoped (never static)
    /// and immutable-swapped, so a claim (<see cref="OnFeedRead"/>) is one compare-and-swap.
    /// </summary>
    private ImmutableDictionary<string, TrackedRegistry> tracked =
        ImmutableDictionary<string, TrackedRegistry>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The ledger write channel: every mark signals it, and the writes run ONE AT A TIME, each
    /// applying the marks queued when it starts to the ledger node's live entry
    /// (<see cref="WriteLedger"/>) — so a drain completing while a boot pass is still recording
    /// another registry can never land an older entry over a newer one. Serialization through Rx,
    /// never a lock (Doc/Architecture/RemovingHandWovenGates).
    /// </summary>
    // Mark(...) is reached from the boot pass AND from a feed read on another thread; the helper
    // serialises those signals and owns the write queue. Coalesced (#7464): one write in flight and
    // at most one owed behind it, because one write applies EVERY queued mark — a burst of marks
    // during a publish wave used to queue one write per mark into the install-records partition's
    // write lane.
    private readonly CoalescedSnapshotWrites ledgerDirty;

    /// <summary>The marks not yet written to the ledger node, oldest first (#7464). Each write
    /// applies them to the node's live entry and removes them once written; a failed write keeps
    /// them for the next one, so no mark is dropped by a failure.</summary>
    private ImmutableList<LedgerMark> pendingMarks = ImmutableList<LedgerMark>.Empty;

    /// <summary>Set once this process has seen the ledger node exist (it is never deleted), so the
    /// existence read happens once per process.</summary>
    private int ledgerExists;

    private static readonly TimeSpan LedgerReadBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LedgerWriteBudget = TimeSpan.FromSeconds(60);

    private sealed record TrackedRegistry(PluginRegistryReference Registry, RegistryReconcileEntry Entry);

    /// <summary>
    /// THE reconcile lane (#3650): every pass that lands modules and proposes the module set —
    /// the boot pass, a deferred drain, a broadcast's single-package reconcile, a safety-net pass
    /// — is enqueued here and runs ONE AT A TIME, in arrival order. A wave ends by proposing the
    /// mesh's module set from the activation record as it stands (#3395); two waves interleaving
    /// would let one of them propose the other's half-landed mix, which is the torn set the
    /// proposal exists to make unreachable. Serialization through Rx (<c>Concat</c>), never a
    /// lock (Doc/Architecture/RemovingHandWovenGates); synchronized because jobs arrive from the
    /// boot thread, the inbox watch and a feed read on a caller's thread.
    /// </summary>
    private readonly ISubject<IObservable<Unit>> lane = Subject.Synchronize(new Subject<IObservable<Unit>>());

    /// <summary>The inbox deliveries this process has already picked up, by path — a delivery is
    /// deleted once drained, and the query re-emits until that delete lands, so the claim is what
    /// keeps a slow delete from draining the same event twice. Instance state, immutable-swapped.</summary>
    private ImmutableHashSet<string> claimedDeliveries = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    /// <summary>Test seam: opens the module-published inbox query. Null in production.</summary>
    internal Func<IObservable<IEnumerable<MeshNode>>>? OpenInboxOverride { get; set; }

    /// <summary>Test seam: how a faulted inbox watch's re-open is scheduled. Null in production,
    /// where the hub watcher's own cadence applies.</summary>
    internal Func<Action, IDisposable>? ScheduleInboxReopen { get; set; }

    /// <summary>Test seam: one safety-net pass. Null in production, where the pass is
    /// <see cref="FullPass"/>.</summary>
    internal Func<IObservable<Unit>>? SafetyNetPassOverride { get; set; }

    /// <summary>Test seam: the scheduler the safety net's interval runs on. Null in production
    /// (the default scheduler).</summary>
    internal IScheduler? SafetyNetScheduler { get; set; }

    /// <summary>Whether this process has picked up the inbox delivery at <paramref name="path"/> — the
    /// observable trace that an emission of the inbox watch was processed.</summary>
    internal bool HasClaimedDelivery(string path) => claimedDeliveries.Contains(path);

    /// <summary>Test seam: drains one inbox delivery. Null in production.</summary>
    internal Func<MeshNode, IObservable<Unit>>? DrainOverride { get; set; }

    /// <summary>The standing inbox watch: <see cref="WatchInbox"/>, re-opened by the hub watcher
    /// after any fault of its query.</summary>
    internal IDisposable SubscribeInboxWatch(PluginCatalogOptions options) =>
        ActivityControlPlaneExtensions.SubscribeHubWatcher(
            hub,
            () => WatchInbox(options).SubscribeOn(TaskPoolScheduler.Default),
            _ => { },
            logger,
            "[RegistryUpdate] module-published inbox watch",
            scheduleReEstablish: ScheduleInboxReopen);

    /// <summary>Creates the service; the ledger write channel and the reconcile lane are live from
    /// construction so a state change is recorded, and a pass runs, whether it arrives from the
    /// boot, from a later feed read, from a broadcast or from the safety net.</summary>
    public RegistryUpdateReconciler(IMessageHub hub, ILogger<RegistryUpdateReconciler> logger)
    {
        this.hub = hub;
        this.logger = logger;
        subscriptions.Add(lane
            .Concat()
            .Subscribe(_ => { }, ex => logger.LogError(ex,
                "[RegistryUpdate] the reconcile lane faulted — no further pass runs in this process; "
                + "installed packages keep their current version until the next boot.")));
        // A ledger write failure must not stop the channel — the NEXT change re-projects the whole
        // state, so nothing is lost but this one snapshot.
        ledgerDirty = new CoalescedSnapshotWrites(
            WriteLedger,
            ex => logger.LogWarning(ex, "[RegistryUpdate] could not write the reconcile ledger at {Path}", LedgerPath),
            ex => logger.LogWarning(ex, "[RegistryUpdate] the reconcile ledger channel faulted"));
        subscriptions.Add(ledgerDirty);
    }

    /// <summary>
    /// Whether a failed feed read is worth re-asking within the boot window.
    ///
    /// <para>🚨 <b>The distinction is the whole point, and it used to be lost.</b> This predicate
    /// was once <c>fault is not InvalidOperationException</c> — reading that type as "a definite
    /// HTTP answer (401/403/404), which will answer the same in two seconds". That was true of the
    /// statuses it named and false of the type: <see cref="RegistryPackageSource"/> threw the SAME
    /// bare <see cref="InvalidOperationException"/> for every non-2xx, so a
    /// <c>503 Instance-key resolution is temporarily unavailable — retry shortly</c> was excluded
    /// by a rule written for permission errors. The one condition a boot retry exists for was the
    /// one condition it skipped, and a transient registry blip left a pod's installed set
    /// unreconciled for the rest of its life — silently, because the portal itself stays up
    /// (Systemorph/MeshWeaver#2836).</para>
    ///
    /// <para>The fix is not a longer budget nor a poll behind it: it is that the status now
    /// survives as data (<see cref="RegistryResponseException.StatusCode"/>), so the policy can ask
    /// what the server actually said instead of inferring it from a CLR type.</para>
    /// </summary>
    internal static bool ShouldRetryFeedRead(Exception fault) =>
        // The ONE classifier (MeshWeaver#6172 review): a transient status or transport fault is
        // re-asked; a decided answer (a non-transient status, a RegistryRefusedException) is not.
        TransientRegistryFailure.IsTransient(fault);

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Start();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 🚨 Disposes this service's OWN subscriptions and nothing else — never the <c>bootReconciled</c>
    /// signal (#5557). The boot repair pass sequences on <see cref="BootReconciled"/>, and a sibling hosted service can subscribe
    /// after this one has stopped (hosted services stop in reverse registration order; an aborted
    /// startup skips <c>StopAsync</c> and disposes the container). A disposed
    /// <see cref="System.Reactive.Subjects.AsyncSubject{T}"/> answers that late subscribe with an
    /// <see cref="ObjectDisposedException"/> the reader then reports as its OWN failure. The one-shot
    /// replay holds no resource, so leaving it readable costs nothing: a late reader sees the value
    /// or waits, and its own owner's teardown ends the wait — the same rule
    /// <c>PreWarmCompletion</c> follows.
    /// </remarks>
    public void Dispose() => subscriptions.Dispose();

    private void Start()
    {
        var options = hub.ServiceProvider.GetService<PluginCatalogOptions>() ?? new PluginCatalogOptions();
        if (options.EffectiveRegistries.Count == 0)
        {
            logger.LogDebug(
                "[RegistryUpdate] no registry configured — nothing to reconcile against. "
                + "A registry instance learns from its own repos through the build watcher instead.");
            // 🚨 …but its OWN line's module set still has to be proposed by a process of that line.
            // Nothing else here closes a wave on this tree: no registry reconcile runs, the default
            // install proposes only after landing a fresh carrier, and a publish served by a replica
            // of ANOTHER line derives this tree's set against its own platform. A registry's first
            // replica of a new line therefore stayed on whatever set it booted with (an empty one,
            // measured on the 3 → 4 roll), its landed modules activated nowhere and its readiness
            // gates refused it for good. The boot closes the wave the shelf already holds — checked
            // and idempotent, so a tree already proposed writes nothing.
            var bootDefaults = hub.ServiceProvider.GetService<InstanceAutoRegistrationService>()?.Completed
                .Take(1).Select(_ => Unit.Default) ?? Observable.Return(Unit.Default);
            subscriptions.Add(bootDefaults
                .ObserveOn(TaskPoolScheduler.Default)
                .SelectMany(_ => OnLane(ProposeOwnTreeAtBoot))
                .SubscribeOn(TaskPoolScheduler.Default)
                .Subscribe(_ => { }, ex =>
                {
                    logger.LogWarning(ex,
                        "[RegistryUpdate] boot: the own-line module-set proposal did not run — the mesh "
                        + "stays on its current set until the next landing wave proposes");
                    MarkBootReconciled();
                }, MarkBootReconciled));
            return;
        }

        var autoRegistration = hub.ServiceProvider.GetService<InstanceAutoRegistrationService>();
        // Ordering on the actual precondition, not a delay: the default install writes the same
        // partitions and mints the instance key this reconcile authenticates with. A host that did
        // not register that service has nothing to be behind.
        var defaultsDone = autoRegistration?.Completed.Take(1).Select(_ => Unit.Default)
            ?? Observable.Return(Unit.Default);

        subscriptions.Add(defaultsDone
            // Hop off whatever thread completed the default install before the reconcile chain runs.
            .ObserveOn(TaskPoolScheduler.Default)
            // 🚨 FIRST close the wave this line's tree already holds, then reconcile. The reconcile
            // proposes only after a whole pass over the registry's packages — each adoption bounded
            // on its own (PerPackageAdoptBudget) — and a pass against a registry that does not yet
            // serve this process's line can outlast a rollout, or fault before it proposes. Measured
            // on the 3 → 4 roll: the plugin registry's first line-4 replica held 40 landed modules on
            // the empty line-4 set for the whole rollout window and its readiness gates refused it.
            // Checked and idempotent: a tree already proposed writes nothing.
            .SelectMany(_ => OnLane(ProposeOwnTreeAtBoot))
            .SelectMany(_ => Reconcile(options))
            .SelectMany(_ => RetryFaultedReloads(options))
            // 🚨 SubscribeOn the thread pool, NOT the host-startup thread — the chain is synchronous
            // up to its first genuinely-async leaf, so subscribing inline would run it ON the
            // startup thread and re-enter the hub schedulers mid-init. Same fix, same reason, as
            // InstanceAutoRegistrationService.
            .SubscribeOn(TaskPoolScheduler.Default)
            .Subscribe(
                _ => { },
                ex =>
                {
                    logger.LogError(ex,
                        "[RegistryUpdate] the boot reconcile failed; installed packages keep their "
                        + "current version and the catalog page still offers a manual Update.");
                    // A faulted pass has still ENDED — nothing further will write from it, so a
                    // writer sequenced behind it must not be parked forever on its failure.
                    MarkBootReconciled();
                },
                MarkBootReconciled));

        // #3650 — the two other events, armed after the same precondition and independent of how
        // the boot pass went: a boot that deferred still has an inbox to drain and a floor to keep.
        //
        // 🚨 The inbox is a STANDING watch: one fault of its query (a provider stall, a dropped
        // connection) used to end it for the life of the process, so broadcasts were drained only at
        // the next boot. The hub watcher re-opens it; the synced-query cache has already evicted the
        // faulted chain, and the claimed set keeps a delivery from being drained twice.
        subscriptions.Add(defaultsDone
            .ObserveOn(TaskPoolScheduler.Default)
            .Subscribe(
                _ => subscriptions.Add(SubscribeInboxWatch(options)),
                ex => logger.LogError(ex,
                    "[RegistryUpdate] the default install's completion signal faulted — the "
                    + "module-published inbox is not watched in this process; each delivery stays in "
                    + "the inbox and is consumed at the next boot.")));
        subscriptions.Add(defaultsDone
            .ObserveOn(TaskPoolScheduler.Default)
            .SelectMany(_ => SafetyNet(options))
            .SubscribeOn(TaskPoolScheduler.Default)
            .Subscribe(
                _ => { },
                // A pass's fault is caught per tick inside SafetyNet; reaching here means the loop
                // itself broke (its timer), which nothing re-arms.
                ex => logger.LogError(ex,
                    "[RegistryUpdate] the safety-net loop faulted — no further scheduled pass "
                    + "runs in this process; broadcasts and the next boot still reconcile.")));
    }

    /// <summary>
    /// Enqueues one reconcile pass on the serialized lane and hands back ITS completion — the
    /// caller observes exactly the pass it asked for (the boot chain, a test), while the lane
    /// keeps every pass from overlapping any other. A pass that faults faults its caller and
    /// never the lane; a pass enqueued during teardown completes at once, having run nothing.
    /// </summary>
    private IObservable<Unit> OnLane(Func<IObservable<Unit>> pass)
    {
        var done = new AsyncSubject<Unit>();
        if (subscriptions.IsDisposed)
        {
            logger.LogDebug("[RegistryUpdate] a reconcile pass was requested during teardown — skipped.");
            done.OnNext(Unit.Default);
            done.OnCompleted();
            return done;
        }
        lane.OnNext(Observable.Defer(pass)
            .DefaultIfEmpty(Unit.Default)
            .LastAsync()
            .Do(_ => { },
                ex => done.OnError(ex),
                () =>
                {
                    done.OnNext(Unit.Default);
                    done.OnCompleted();
                })
            // Reported to the pass's own caller above; the lane itself moves on to the next pass.
            .Catch((Exception _) => Observable.Return(Unit.Default)));
        return done;
    }

    /// <summary>
    /// Reads each configured registry's feed and reconciles this installation's install records
    /// against it. Registries are read SEQUENTIALLY: this runs on a cold starting pod, and an
    /// apply writes a partition's worth of nodes.
    /// </summary>
    private IObservable<Unit> Reconcile(PluginCatalogOptions options)
    {
        if (hub.ServiceProvider.GetService<RegistryTokenResolver>() is null)
            return Observable.Return(Unit.Default);

        return RegistryTokenResolver.WithLegacyTokens(options, options.EffectiveRegistries)
            .Select(registry => ReconcileRegistry(registry, FeedReadBackoff))
            .ToObservable()
            .Concat()
            .DefaultIfEmpty(Unit.Default)
            .LastAsync();
    }

    /// <summary>
    /// The boot reconcile against ONE registry: read its feed within the retry budget, then
    /// reconcile the install records against what it serves. Exhausting the budget records the
    /// registry as pending and notifies admins (see the type remarks) — it never throws, so one
    /// unreachable registry cannot withhold the others. Emits exactly once.
    /// </summary>
    /// <param name="registry">The registry to reconcile against.</param>
    /// <param name="backoff">The pause before re-asking attempt <c>n</c> (0-based) — production
    /// passes <see cref="FeedReadBackoff"/>; a test hands in zero so the exhausted budget is
    /// reached in milliseconds instead of ~26 s.</param>
    internal IObservable<Unit> ReconcileRegistry(PluginRegistryReference registry, Func<int, TimeSpan> backoff)
    {
        var tokenResolver = hub.ServiceProvider.GetService<RegistryTokenResolver>();
        if (tokenResolver is null)
            return Observable.Return(Unit.Default);

        var name = DisplayName(registry);
        var gitRef = EffectiveRef(registry.Ref);
        // Every configured registry appears on the ledger from the moment it is attempted, so an
        // admin can tell "not configured" from "configured, never answered".
        Mark(registry, entry => entry);

        return tokenResolver.ResolveToken(registry)
            .Take(1)
            .SelectMany(token =>
            {
                if (token.Length == 0)
                    logger.LogWarning(
                        "[RegistryUpdate] reading {Url} with NO instance key — only an open dev/e2e "
                        + "registry will answer, so installed packages may not be reconciled.",
                        registry.Url);

                // ONE bundle client for the pass, shared by the source (a content apply lands its
                // module inside InstallOrUpdate) and the module pass below — so the promise-cached
                // bundle index is read once per registry per boot.
                var bundles = PluginBundleClient.WithCredential(hub, registry.Url, tokenResolver.Credential(registry));
                var source = RegistryPackageSource.WithCredential(hub, registry.Url, tokenResolver.Credential(registry), bundles);
                return source.ListPackages(gitRef)
                    // 🚨 The ONE attempt the design allots must actually get a fair chance (#1500).
                    //
                    // This service deliberately has NO poll timer (see the type remarks): the bound
                    // it promises is "a consumer learns on its NEXT BOOT". A single TCP hiccup on a
                    // cold pod silently consumed that one chance — the feed read failed, the Error
                    // was logged, and the installation then stayed unreconciled for the whole life
                    // of the pod, because nothing here ever asks again. That is the defect: not the
                    // timeout's length, but that the boot attempt is unrepeated.
                    //
                    // So this is a bounded retry INSIDE the boot attempt, not a clock. It does not
                    // widen any bound and it adds no background load. What it retries is decided by
                    // ShouldRetryFeedRead — a DEFINITE refusal is not re-asked, because a registry
                    // that refuses this instance's key will refuse it again in two seconds, and
                    // burning the boot window on that would only delay the log line naming it.
                    // Past the budget the read is NOT abandoned either: the exhaustion is typed so
                    // the Catch below can record how many attempts were spent and DEFER (#2888).
                    .RetryWhen(faults => faults
                        .Select((fault, attempt) => (fault, attempt))
                        .SelectMany(f => ShouldRetryFeedRead(f.fault) && f.attempt < FeedReadRetries
                            ? Observable.Timer(backoff(f.attempt)).Select(_ => Unit.Default)
                                .Do(_ => logger.LogWarning(f.fault,
                                    "[RegistryUpdate] reading {Url} failed (attempt {Attempt}/{Total}) — retrying "
                                    + "within the boot budget.",
                                    registry.Url, f.attempt + 1, FeedReadRetries + 1))
                            : Observable.Throw<Unit>(new FeedReadExhaustedException(f.fault, f.attempt + 1))))
                    .Take(1)
                    .SelectMany(packages => OnLane(() => ReconcileFromFeed(
                        registry, name, gitRef, source, bundles, packages, RegistryReconcileEntry.ViaBoot)));
            })
            .Catch((Exception ex) => Defer(registry, name, ex));
    }

    /// <summary>
    /// The module-published inbox (#3650): the live listing of <c>WebhookEvent</c> deliveries under
    /// this service's own ledger node (<see cref="ModulePublished.InboxTarget"/><c>/_Inbox</c>),
    /// each drained once — the registry named in it matched against the configured registries, the
    /// one package it names reconciled on the lane, the delivery deleted. Durable on both ends: a
    /// delivery that lands while this process is down replays into the first emission of the next
    /// boot's watch, so the inbox is at-least-once and the decision behind it idempotent. Never
    /// completes on its own; a fault ends THIS opening, and the caller's hub watcher re-opens it.
    /// </summary>
    internal IObservable<Unit> WatchInbox(PluginCatalogOptions options)
    {
        var meshService = hub.ServiceProvider.GetService<IMeshService>();
        if (meshService is null)
            return Observable.Never<Unit>();
        var access = hub.ServiceProvider.GetService<AccessService>();
        var inbox = $"{ModulePublished.InboxTarget}/{WebhookInbox.InboxContainer}";
        // 🚨 PATH-SCOPED and read as System: the install-records partition is System-owned, and a
        // query with no path reaches only the partitions a caller's RLS grants — a hosted service
        // has no caller. The same lesson as SelfUpdate's build watch (BuildCompletion.WatchQuery).
        var query = $"path:{inbox} scope:children nodeType:{WebhookInbox.NodeType}";
        // 🚨 One opening (InboxDrainWatch): a listing fault ends it at once, and the claims of
        // deliveries it did not finish draining are released, so the re-opened watch drains them
        // instead of skipping them as "already picked up" until the next boot.
        return InboxDrainWatch.Open(
            OpenInboxOverride
                ?? (() => access.RunAsSystem(() => hub.GetQuery($"RegistryUpdate.Inbox:{hub.Address}", query))),
            nodes => nodes
                .Where(node => !string.IsNullOrWhiteSpace(node.Path))
                // Oldest first within one emission: a burst of publishes from one CI wave drains
                // in publish order, so a later version of the same package is examined last.
                .OrderBy(node => node.ContentAs<WebhookEvent>(hub.JsonSerializerOptions)?.ReceivedAt ?? DateTimeOffset.MinValue)
                .Where(node => ImmutableInterlocked.Update(ref claimedDeliveries, set => set.Add(node.Path)))
                .ToArray(),
            released => ImmutableInterlocked.Update(ref claimedDeliveries, set => set.Except(released)),
            node => Observable.Defer(() => DrainOverride?.Invoke(node) ?? DrainDelivery(node, options, meshService, access))
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex,
                        "[RegistryUpdate] draining the module-published delivery {Path} failed — it "
                        + "stays in the inbox and is retried at the next boot. Cause: {Cause}",
                        node.Path, ex.Message);
                    return Observable.Return(Unit.Default);
                }));
    }

    /// <summary>One delivery: parse, match its registry, reconcile that package on the lane, delete.</summary>
    private IObservable<Unit> DrainDelivery(
        MeshNode node, PluginCatalogOptions options, IMeshService meshService, AccessService? access)
    {
        var delivery = node.ContentAs<WebhookEvent>(hub.JsonSerializerOptions);
        var published = ModulePublished.TryParse(delivery?.Body);
        var registry = published is null
            ? null
            : MatchRegistry(RegistryTokenResolver.WithLegacyTokens(options, options.EffectiveRegistries), published);

        IObservable<Unit> reconcile;
        if (published is null)
        {
            logger.LogDebug(
                "[RegistryUpdate] inbox delivery {Path} is not a module-published record — dropped.",
                node.Path);
            reconcile = Observable.Return(Unit.Default);
        }
        else if (registry is null)
        {
            logger.LogInformation(
                "[RegistryUpdate] a module-published broadcast for {Package} arrived from {Registry} "
                + "(also announced as: {Aliases}), which names no configured registry url or alias "
                + "(PluginCatalog:Registries:N:Url / PluginCatalog:Registries:N:Aliases:M, or "
                + "PluginCatalog:RegistryUrl / PluginCatalog:RegistryUrlAliases:M) — dropped.",
                published.Package, published.Registry,
                published.Aliases is { Count: > 0 } aliases ? string.Join(", ", aliases) : "none");
            reconcile = Observable.Return(Unit.Default);
        }
        else
        {
            logger.LogInformation(
                "[RegistryUpdate] {Name} published module '{Module}' of {Package} at {Version} "
                + "(framework {Framework}) — reconciling that package now.",
                DisplayName(registry), published.Module ?? "(unnamed)", published.Package,
                published.Version ?? "(unversioned)", published.FrameworkMvid ?? "(unrecorded)");
            // The module lane, then the HELD-NODETYPE lane for the same package: ReconcileModule
            // visits a package only when it declares a compiled module, and the packages whose
            // NodeTypes wait in a delivery hold are typically NodeType-only — so without this the
            // publication that carries their bake is acknowledged untried, and recovery waits for the
            // safety-net pass (or never comes, where that interval is disabled).
            reconcile = OnLane(() => ReconcileModule(registry, published.Package)
                .LastOrDefaultAsync()
                .SelectMany(_ => RetryHeldNodeTypes(registry, published.Package)));
        }

        // 🚨 ONE replica records the broadcast on the ledger, not every replica (#7464). Every
        // replica's inbox watch sees the same delivery and each reconciles it for its own process,
        // so marking after the reconcile wrote the installation's one ledger node once PER REPLICA
        // within seconds of each other — the cross-replica conflict and stale-write retries this
        // issue counted. The delete's own verdict picks the writer: only the replica whose delete
        // removed the delivery marks (DeleteNode answers false when it was already gone). A delete
        // that FAILED marks too — this replica did reconcile, and the delivery stays for the next boot.
        void MarkBroadcast()
        {
            if (registry is not null && published is not null)
                Mark(registry, entry => entry with
                {
                    LastReconciledAt = DateTimeOffset.UtcNow,
                    LastReconciledVia = RegistryReconcileEntry.ViaBroadcast,
                });
        }

        // The delete is the acknowledgement — after the reconcile, so a process dying mid-pass
        // leaves the delivery for the next boot rather than losing it. A failed delete costs one
        // repeated pass at the next boot (the decision is idempotent), never a lost event.
        return reconcile.SelectMany(_ => access.RunAsSystem(() => meshService.DeleteNode(node.Path))
            .Do(removed =>
            {
                if (removed)
                    MarkBroadcast();
            })
            .Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex,
                    "[RegistryUpdate] could not delete the drained delivery {Path}; it is re-examined "
                    + "at the next boot.", node.Path);
                MarkBroadcast();
                return Observable.Return(Unit.Default);
            }));
    }

    /// <summary>
    /// The safety net (#3650): after each <see cref="PluginCatalogOptions.ReconcileSafetyNetInterval"/>,
    /// one full pass against every configured registry, sequentially, on the lane — then the wait
    /// starts again, so passes never pile up behind a slow one. Off when the interval is zero or
    /// negative, which a deployment that genuinely wants broadcast-only opts into in configuration,
    /// where it is visible. A registry that cannot be read this tick is logged at Warning and read
    /// again next tick; nothing here notifies admins or marks the ledger pending — that is the boot
    /// deferral's job, and the boot's retry budget is what such a registry has already exhausted.
    /// </summary>
    internal IObservable<Unit> SafetyNet(PluginCatalogOptions options)
    {
        if (options.ReconcileSafetyNetInterval <= TimeSpan.Zero)
        {
            logger.LogInformation(
                "[RegistryUpdate] the reconcile safety net is disabled ({Section}:{Key} ≤ 0) — a lost "
                + "module-published broadcast is caught at the next boot only.",
                PluginCatalogOptions.SectionName, nameof(PluginCatalogOptions.ReconcileSafetyNetInterval));
            return Observable.Never<Unit>();
        }
        var pass = SafetyNetPassOverride;
        if (pass is null)
        {
            if (hub.ServiceProvider.GetService<RegistryTokenResolver>() is null)
                return Observable.Never<Unit>();
            pass = () => FullPass(options);
        }
        var scheduler = SafetyNetScheduler ?? DefaultScheduler.Instance;

        // 🚨 The loop is STANDING — `.Repeat()` re-subscribes on COMPLETION only, never on an error —
        // so a tick's fault must end the TICK, not the loop. Each registry's read already catches its
        // own fault, but anything outside that per-registry Catch (the registry list, a synchronous
        // throw while composing a pass, the ledger lane refusing) used to fault the whole chain, and
        // the subscriber's error arm only logged: no further scheduled pass ran in this process until
        // a restart. The pass is caught HERE, logged at Warning, and the next interval runs a fresh
        // one; the cadence is the interval itself, so a fault that persists is re-tried no faster
        // than the safety net ever ran.
        return Observable.Defer(() => Observable.Timer(options.ReconcileSafetyNetInterval, scheduler))
            .SelectMany(_ => Observable.Defer(pass)
                .DefaultIfEmpty(Unit.Default)
                .LastAsync()
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex,
                        "[RegistryUpdate] a safety-net reconcile pass faulted — installed packages keep "
                        + "their current version; the next pass runs in {Interval}.",
                        options.ReconcileSafetyNetInterval);
                    return Observable.Return(Unit.Default);
                }))
            .Repeat();
    }

    /// <summary>One full pass against every configured registry, sequentially, on the lane, then
    /// the faulted-reload re-arm. Shared by the safety net and <see cref="ReconcileNow"/>.</summary>
    private IObservable<Unit> FullPass(PluginCatalogOptions options) =>
        RegistryTokenResolver.WithLegacyTokens(options, options.EffectiveRegistries)
            .Select(SafetyNetReconcile)
            .ToObservable()
            .Concat()
            .DefaultIfEmpty(Unit.Default)
            .LastAsync()
            .SelectMany(_ => RetryFaultedReloads(options));

    /// <summary>
    /// ONE full pass against every configured registry, NOW, on the serialized lane — the same work
    /// a safety-net tick does, for a caller that must not wait half an hour: the test-run preflight
    /// (<see cref="CatalogTestRunPreflight"/>) converges a mesh before it tests it. Completes when
    /// the pass has ended; never faults (a registry that cannot be read is logged and skipped, and
    /// the caller re-reads the records to see what moved).
    /// </summary>
    public IObservable<Unit> ReconcileNow()
    {
        var options = hub.ServiceProvider.GetService<PluginCatalogOptions>() ?? new PluginCatalogOptions();
        return FullPass(options);
    }

    /// <summary>
    /// 🚨 Ends every full reconcile pass (boot, safety net, <see cref="ReconcileNow"/>): re-arms each
    /// module reload that CRASHED (<see cref="ModuleReloadStatus.Faulted"/>) and whose backoff is due
    /// (<see cref="ModuleReload.RetryFaulted"/>). The backoff unit IS this pass's cadence — the
    /// safety-net interval — doubled per attempt, so a retry needs no timer of its own: the pass
    /// that already runs asks. With the safety net off, the boot pass is the retry. After the re-arm,
    /// the owner of every reboot request that looks STALLED past its declared execution window is asked to end it as Failed,
    /// naming the stall (<see cref="InstanceReboot.FailStalled"/>, MeshWeaver#6625). Never faults —
    /// a pass that cannot read the requests re-arms nothing, and the next pass asks again.
    /// </summary>
    private IObservable<Unit> RetryFaultedReloads(PluginCatalogOptions options)
    {
        var unit = options.ReconcileSafetyNetInterval > TimeSpan.Zero ? options.ReconcileSafetyNetInterval : TimeSpan.Zero;
        var now = DateTimeOffset.UtcNow;
        // A reboot whose restart request CRASHED is re-armed on the same pass, with the same backoff
        // (InstanceReboot.RetryFaulted) — a transient failure is never final (#6172).
        return ModuleReload.RetryFaulted(hub, unit, now)
            .Do(paths =>
            {
                if (!paths.IsEmpty)
                    logger.LogInformation("[RegistryUpdate] re-armed {Count} faulted module reload(s): {Paths}",
                        paths.Count, string.Join(", ", paths));
            })
            .SelectMany(_ => InstanceReboot.RetryFaulted(hub, unit, now))
            .Do(paths =>
            {
                if (!paths.IsEmpty)
                    logger.LogInformation("[RegistryUpdate] re-armed {Count} faulted reboot(s): {Paths}",
                        paths.Count, string.Join(", ", paths));
            })
            // A package-uninstall restart whose dispatch FAULTED is retried on the same pass, with the
            // same backoff — by its coordinator, never by repeating any request's phase 1 (#5055). An
            // Interrupted dispatch is final and never retried (a restart is asked at most once).
            .SelectMany(_ => PackageRestartCoordinator.RetryFaulted(hub, unit, now))
            .Do(ids =>
            {
                if (!ids.IsEmpty)
                    logger.LogInformation("[RegistryUpdate] retried {Count} faulted package-uninstall restart(s): {Ids}",
                        ids.Count, string.Join(", ", ids));
            })
            // AFTER the re-arm, so a faulted reboot due for its retry is retried, never ended: a reboot
            // that recorded no progress within its declared execution window is ended as Failed, naming
            // the stall — it never stays open, holding every pod's self-reboot back (MeshWeaver#6625).
            .SelectMany(_ => InstanceReboot.FailStalled(hub,
                (hub.ServiceProvider.GetService<InstanceRebootOptions>() ?? new InstanceRebootOptions()).ExecutionWindow, unit, now))
            .Do(paths =>
            {
                if (!paths.IsEmpty)
                    logger.LogWarning("[RegistryUpdate] asked the owners of {Count} stalled-looking reboot(s) to end them as Failed: {Paths}",
                        paths.Count, string.Join(", ", paths));
            })
            .Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "[RegistryUpdate] faulted module reloads or reboots could not be re-armed this pass — the next pass asks again");
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>One safety-net pass against one registry: read the feed once, reconcile on the lane.</summary>
    private IObservable<Unit> SafetyNetReconcile(PluginRegistryReference registry)
    {
        var tokenResolver = hub.ServiceProvider.GetService<RegistryTokenResolver>();
        if (tokenResolver is null)
            return Observable.Return(Unit.Default);
        var name = DisplayName(registry);
        var gitRef = EffectiveRef(registry.Ref);
        // Captured BEFORE the read: a successful ListPackages reports itself to OnFeedRead, which
        // claims and drains a PENDING boot reconcile from that very read — that drain IS this
        // tick's pass for the registry, and running a second one behind it would be the same work
        // twice.
        var wasPending = tracked.TryGetValue(Key(registry.Url), out var candidate) && candidate.Entry.Pending;

        return tokenResolver.ResolveToken(registry)
            .Take(1)
            .SelectMany(token =>
            {
                var bundles = PluginBundleClient.WithCredential(hub, registry.Url, tokenResolver.Credential(registry));
                var source = RegistryPackageSource.WithCredential(hub, registry.Url, tokenResolver.Credential(registry), bundles);
                return source.ListPackages(gitRef)
                    .Take(1)
                    .SelectMany(packages => wasPending
                        ? Observable.Return(Unit.Default)
                        : OnLane(() => ReconcileFromFeed(
                            registry, name, gitRef, source, bundles, packages,
                            RegistryReconcileEntry.ViaSafetyNet)));
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex,
                    "[RegistryUpdate] the safety-net pass against {Name} ({Url}) failed — installed "
                    + "packages from it keep their current version until the next pass. Cause: {Cause}",
                    name, registry.Url, ex.Message);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>
    /// A successful feed read happened somewhere in this process — the event a deferred reconcile
    /// waits for. Called by <see cref="RegistryPackageSource.ListPackages"/> for EVERY successful
    /// read, whoever subscribed it; a no-op unless <paramref name="registryUrl"/> is a configured
    /// registry whose boot reconcile is pending at the ref the caller read. The pending marker is
    /// CLAIMED with one compare-and-swap, so two catalog opens in the same second drain it once.
    /// The reconcile then runs from <paramref name="packages"/> — the read that just happened —
    /// with no second round-trip, off the caller's thread, and re-marks the registry pending if it
    /// faults, so nothing is ever silently dropped.
    /// </summary>
    internal void OnFeedRead(string registryUrl, string gitRef, IReadOnlyList<PackageManifest> packages)
    {
        // A feed read that lands while this service is tearing down has nothing to drain into: the
        // subscriptions it would register are being disposed (CompositeDisposable.Add throws once
        // disposed), and the read itself must still succeed for ITS caller. Gate on the teardown
        // state — the same shape as every hub watcher — never catch the throw.
        if (subscriptions.IsDisposed)
            return;
        var key = Key(registryUrl);
        if (!tracked.TryGetValue(key, out var candidate) || !candidate.Entry.Pending)
            return;
        var readRef = EffectiveRef(gitRef);
        if (!string.Equals(readRef, EffectiveRef(candidate.Registry.Ref), StringComparison.Ordinal))
        {
            logger.LogDebug(
                "[RegistryUpdate] {Name} answered a feed read at {ReadRef}, but its reconcile is pending at "
                + "{Ref} — leaving it pending.", candidate.Entry.Name, readRef, candidate.Registry.Ref);
            return;
        }
        var tokenResolver = hub.ServiceProvider.GetService<RegistryTokenResolver>();
        if (tokenResolver is null)
            return;

        // The claim: only the writer that swaps the marker out runs the drain.
        var claimed = candidate with { Entry = candidate.Entry with { Pending = false } };
        if (!ImmutableInterlocked.TryUpdate(ref tracked, key, claimed, candidate))
            return;

        var registry = candidate.Registry;
        var name = candidate.Entry.Name;
        logger.LogInformation(
            "[RegistryUpdate] {Name} ({Url}) answered a feed read — running the reconcile this boot "
            + "could not ({Count} package(s) served at {Ref}).",
            name, registry.Url, packages.Count, readRef);

        subscriptions.Add(tokenResolver.ResolveToken(registry)
            .Take(1)
            .SelectMany(token =>
            {
                var bundles = PluginBundleClient.WithCredential(hub, registry.Url, tokenResolver.Credential(registry));
                var source = RegistryPackageSource.WithCredential(hub, registry.Url, tokenResolver.Credential(registry), bundles);
                return OnLane(() => ReconcileFromFeed(
                    registry, name, readRef, source, bundles, packages, RegistryReconcileEntry.ViaFeedRead));
            })
            // Off the reading caller's thread: that is an IO-pool continuation (a catalog render, an
            // install) and the reconcile is a partition's worth of writes.
            .SubscribeOn(TaskPoolScheduler.Default)
            .Subscribe(
                _ => { },
                ex =>
                {
                    logger.LogError(ex,
                        "[RegistryUpdate] the deferred reconcile against {Name} ({Url}) failed — it stays "
                        + "pending and the next successful feed read re-runs it.", name, registry.Url);
                    Mark(registry, entry => entry with
                    {
                        Pending = true,
                        PendingSince = DateTimeOffset.UtcNow,
                        LastFault = ex.Message,
                    });
                }));
    }

    /// <summary>The install origins this instance's configuration mounts, read anew for every pass.</summary>
    internal ImmutableHashSet<string> MountedOrigins() =>
        hub.ServiceProvider.GetService<IConfiguration>() is { } configuration
            ? PackageSources.DeclaredOrigins(configuration)
            : [];

    /// <summary>The reconcile proper — the content lane, then the module lane — followed by the
    /// ledger entry recording that it completed and how it was reached.</summary>
    private IObservable<Unit> ReconcileFromFeed(
        PluginRegistryReference registry,
        string name,
        string gitRef,
        RegistryPackageSource source,
        PluginBundleClient bundles,
        IReadOnlyList<PackageManifest> packages,
        string via)
    {
        logger.LogInformation(
            "[RegistryUpdate] {Name} serves {Count} package(s) at {Ref} — reconciling this installation's "
            + "records against them ({Via}).",
            name, packages.Count, gitRef, via);
        return PackageUpdateReconciler.ReconcileInstalled(
                hub, source, gitRef, packages, $"Served by registry '{name}'", logger,
                mounted: MountedOrigins())
            // The MODULE lane of the same reconcile (#1664): for installed packages that declare a
            // compiled module, consult the registry's bundle index and land what is newer FOR THE
            // RUNNING framework. AFTER the content reconcile, so a content update and its module
            // land in one pass; keyed on the bundle index, NOT the content hash — a bundle rebuilt
            // for a new framework MVID has unchanged content, and this lane is what heals it after
            // an image roll.
            .SelectMany(_ => ReconcileModules(bundles, name, packages))
            // The HELD-NODETYPE lane (HeldNodeTypeBundleRetry): a NodeType whose source landed before
            // its bake is in a delivery hold, and neither lane above re-asks for it — the content
            // lane's identity is the SOURCE hash, which a rebake does not move, and the module lane
            // visits module packages only. Here every pass asks the index again for the packages of
            // held types, and adopts a bundle it has not tried yet. Never faults.
            .SelectMany(_ => heldBundles
                .Run(hub, bundles, registry.Url, name, packages.Select(p => p.Id).ToArray(), logger)
                .Select(_ => Unit.Default))
            // The DELIVERY lane (Plugins#1584): the two lanes above only ever visit packages the
            // registry SERVES, so a package installed here that it does not serve is not "up to
            // date" and not "failed" — it is absent from both loops, and absence said nothing.
            // This is where the absence becomes an answer.
            .SelectMany(_ => UndeliveredModules(name, packages))
            // ONE mark, so the delivery verdict and the completion it belongs to land in the SAME
            // ledger snapshot: a reader can never see a reconcile that just finished carrying the
            // previous pass's verdict.
            .Do(undelivered => Mark(registry, entry => entry with
            {
                Pending = false,
                PendingSince = null,
                LastFault = null,
                LastReconciledAt = DateTimeOffset.UtcNow,
                LastReconciledVia = via,
                UndeliveredModules = undelivered,
                Served = packages.Select(ServedPackage.Of).ToImmutableList(),
                TargetPlatform = TargetSet.Platform(packages.Select(ServedPackage.Of)),
            }))
            .SelectMany(_ => RetryFailedDefaultInstalls(name, via));
    }

    /// <summary>
    /// 🚨 Ends every reconcile that a feed read AFTER boot made possible (the safety-net pass and
    /// <see cref="ReconcileNow"/>, and a drained deferral): re-runs the default install when its last pass left a package
    /// uninstalled (MeshWeaver#5825). The registry has just answered, which is the event that pass
    /// was missing, and this is the lane it writes on — so the repair needs no timer of its own and
    /// no second writer, the same shape as <see cref="RetryFaultedReloads"/>. Not at boot: the boot
    /// reconcile runs straight after the pass that failed, against the same registry state. Never
    /// faults (<see cref="InstanceAutoRegistrationService.RetryFailedDefaults"/>).
    /// </summary>
    private IObservable<Unit> RetryFailedDefaultInstalls(string registryName, string via) =>
        string.Equals(via, RegistryReconcileEntry.ViaBoot, StringComparison.Ordinal)
        || hub.ServiceProvider.GetService<InstanceAutoRegistrationService>() is not { } installer
            ? Observable.Return(Unit.Default)
            : installer.RetryFailedDefaults($"registry '{registryName}' answered a feed read ({via})");

    /// <summary>How long the delivery lane's ONE install-record listing may take. Bounded for the
    /// same reason every other read on this path is: a wedged listing must cost this, never the
    /// reconcile that has already done its work.</summary>
    private static readonly TimeSpan InstallRecordListingBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 🚨 <b>Records which installed modules this registry does NOT deliver (Plugins#1584).</b>
    ///
    /// <para>Measured on memex 2026-09-10: the registry answered its feed with 45 manifests,
    /// <c>Mail</c> was not among them (the package declares <c>tier: personal</c> and the
    /// instance's catalog grant covers the baseline plan), and so the module funnel never
    /// considered it. <c>MeshWeaver.Mail.MicrosoftGraph</c> went on loading an assembly written
    /// eleven days earlier while the package's CONTENT arrived through the instance's own git
    /// source and the install record advanced to 1.5 — "installed, up to date, eleven days old",
    /// with nothing anywhere able to say otherwise. A feature that ships as a module change in
    /// such a package cannot reach the deployment by merge + roll + restart, and nobody could see
    /// why.</para>
    ///
    /// <para><b>Only reached from a FULL feed read</b> — <see cref="ReconcileFromFeed"/>, i.e. the
    /// boot pass, a drained deferral or the safety net. Never from the per-package broadcast lane
    /// (<see cref="ReconcileModule"/>), whose "packages" is the ONE package the registry named: a
    /// delivery verdict computed there would call every other installed module undelivered.</para>
    ///
    /// <para>🚨 <b>An inventory that could not be read is not an empty inventory</b> — the lesson
    /// the Store's own refresh task states in as many words. A listing that fails yields
    /// <c>null</c> (not determined) rather than an empty list, so nothing downstream can read
    /// "I could not look" as "everything is delivered". The lane never faults: a delivery REPORT
    /// that failed must not withhold a reconcile that already landed content and modules.</para>
    /// </summary>
    /// <returns>What this registry does not deliver, or <c>null</c> when the install records could
    /// not be listed. The caller records it on the ledger in the same mark that closes the pass.</returns>
    private IObservable<ImmutableList<UndeliveredModule>?> UndeliveredModules(
        string name,
        IReadOnlyList<PackageManifest> packages)
    {
        var meshService = hub.ServiceProvider.GetService<IMeshService>();
        if (meshService is null)
            return Observable.Return<ImmutableList<UndeliveredModule>?>(null);
        var access = hub.ServiceProvider.GetService<AccessService>();

        // A SET listing is the sanctioned use of Query (CqrsAndContentAccess): no single node's
        // content is read through it, and a stale entry can only under-report — which costs a
        // signal, where over-reporting would print a "not delivered" on a package that is fine.
        var query = $"path:{PackageInstaller.InstalledPartition} scope:children "
            + $"nodeType:{PackageInstaller.PackageNodeType}";
        // RunAsSystem, never Observable.Using (#1790): impersonation is an AsyncLocal store/restore
        // pair, and Observable.Using splits the two across threads — exactly as WriteLedger does.
        return access.RunAsSystem(() => meshService.Query<MeshNode>(MeshQueryRequest.FromQuery(query)))
            .Take(1)
            .Timeout(InstallRecordListingBudget)
            .Select(change => ModuleDelivery.NotOffered(
                change.Items.Select(n => n.ContentAs<PackageManifest>(hub.JsonSerializerOptions)),
                packages))
            .Do(undelivered =>
            {
                if (undelivered.IsEmpty)
                {
                    // Empty set: called only for its side effect of clearing the gate's memory,
                    // so a later return of the condition warns again.
                    undeliveredWarnings.ShouldWarn(name, undelivered);
                    return;
                }
                // ONE line for the whole registry, and only when the set CHANGED: the fact stays
                // true on every pass for as long as the grant does and is already recorded on the
                // ledger, so repeating the Warning each pass was hundreds of identical lines a day.
                if (undeliveredWarnings.ShouldWarn(name, undelivered))
                    logger.LogWarning(
                        "[RegistryUpdate] {Report} Recorded on {Ledger}.",
                        ModuleDelivery.Describe(undelivered, name), LedgerPath);
                else
                    logger.LogDebug(
                        "[RegistryUpdate] {Name} still does not offer {Count} installed module package(s) (unchanged; see {Ledger}).",
                        name, undelivered.Count, LedgerPath);
            })
            .Select(undelivered => (ImmutableList<UndeliveredModule>?)undelivered)
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex,
                    "[RegistryUpdate] could not list this installation's install records, so which "
                    + "of them {Name} does not deliver is NOT DETERMINED this pass — recorded as "
                    + "unknown rather than as none. Cause: {Cause}", name, ex.Message);
                return Observable.Return<ImmutableList<UndeliveredModule>?>(null);
            });
    }

    /// <summary>
    /// 🚨 How loud a DEFERRED boot read is (#9873). The deferral is the designed answer to a feed
    /// the registry could not serve within the boot budget: the reconcile is recorded as PENDING,
    /// admins get one bell, and the next successful feed read drains it — and with the safety net
    /// on (<see cref="PluginCatalogOptions.ReconcileSafetyNetInterval"/>, 30 min by default) that
    /// read is GUARANTEED within one interval, because every safety-net tick reads the feed and
    /// <see cref="OnFeedRead"/> claims the pending marker from it. A failure the process recovers
    /// from by itself on a bounded clock is a Warning; logging it as an Error turned every
    /// one-off registry blip into an instance error signature, a triage item and an issue.
    /// Two cases stay an Error, because nothing bounds them: the safety net OFF (a catalog open or
    /// an install may never come), and a DEFINITE refusal (a 401/403, a non-transient status) —
    /// no later read drains that until a key or a grant is fixed, which is a person's job.
    /// </summary>
    /// <param name="safetyNetInterval">The configured safety-net interval; ≤ 0 means off.</param>
    /// <param name="transient">Whether the last fault is one a later read is expected to clear
    /// (<see cref="ShouldRetryFeedRead"/>).</param>
    internal static LogLevel DeferralLogLevel(TimeSpan safetyNetInterval, bool transient) =>
        transient && safetyNetInterval > TimeSpan.Zero ? LogLevel.Warning : LogLevel.Error;

    /// <summary>What drains a deferred boot reconcile, as the log line states it — the safety-net
    /// bound when it is on, never a promise of a catalog open nobody may make.</summary>
    internal static string DeferralDrain(TimeSpan safetyNetInterval) =>
        safetyNetInterval > TimeSpan.Zero
            ? $"the next successful feed read runs the reconcile — the safety-net pass reads it within {safetyNetInterval}, sooner on a catalog open or an install"
            : "the safety net is disabled, so only the next successful feed read (a catalog open, an install) runs the reconcile";

    /// <summary>
    /// The line a deferred boot read writes. 🚨 A registry that REFUSED the read and one that did not
    /// serve it are different findings with different owners, so they are different lines (#10512):
    /// the refusal used to share the other's sentence and promised "the safety-net pass reads it within
    /// 00:30:00", which for a refused key or a wrong address never helps. Error telemetry carries a
    /// line's template and never its values, so with one template nobody could tell a refusal from a
    /// switched-off safety net without that installation's own log.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="name">The registry's display name.</param>
    /// <param name="url">The registry's address.</param>
    /// <param name="attempts">How many reads were made.</param>
    /// <param name="cause">The last read's fault.</param>
    /// <param name="safetyNetInterval">The configured safety-net interval; ≤ 0 means off.</param>
    internal static void LogDeferral(
        ILogger logger, string name, string url, int attempts, Exception cause, TimeSpan safetyNetInterval)
    {
        if (!ShouldRetryFeedRead(cause))
        {
            logger.LogError(cause,
                "[RegistryUpdate] the registry {Name} ({Url}) REFUSED this installation's read of its package feed "
                + "({Answer}) — installed packages from it are NOT reconciled, and reading again does not change that: "
                + "check the registry's address and this installation's key and grant. Recorded as PENDING on {Ledger}; "
                + "the first feed read the registry accepts runs the reconcile. Platform admins have been notified.",
                name, url,
                cause is RegistryResponseException answered ? $"HTTP {(int)answered.StatusCode}" : cause.Message,
                LedgerPath);
            return;
        }
        logger.Log(DeferralLogLevel(safetyNetInterval, transient: true), cause,
            "[RegistryUpdate] could not read the package feed of {Name} ({Url}) after {Attempts} attempt(s) "
            + "— installed packages from it are NOT reconciled this boot. Recorded as PENDING on {Ledger}; "
            + "{Drain}. Platform admins have been notified.",
            name, url, attempts, LedgerPath, DeferralDrain(safetyNetInterval));
    }

    /// <summary>
    /// The boot read is over and the reconcile did not run: record it as pending on the ledger and
    /// tell platform admins — ONE bell notification anchored under <c>Admin</c> (RLS scopes it to
    /// them), the same surface a degraded boot uses. Emits once; never throws.
    /// </summary>
    private IObservable<Unit> Defer(PluginRegistryReference registry, string name, Exception fault)
    {
        var attempts = fault is FeedReadExhaustedException exhausted ? exhausted.Attempts : 1;
        var cause = fault is FeedReadExhaustedException { InnerException: { } inner } ? inner : fault;
        var safetyNet = (hub.ServiceProvider.GetService<PluginCatalogOptions>() ?? new PluginCatalogOptions())
            .ReconcileSafetyNetInterval;
        LogDeferral(logger, name, registry.Url, attempts, cause, safetyNet);

        Mark(registry, entry => entry with
        {
            Pending = true,
            PendingSince = DateTimeOffset.UtcNow,
            Attempts = attempts,
            LastFault = cause.Message,
        });

        // 🚨 The key and its arguments are PERSISTED; the bell resolves them per viewer. An
        // `access.Localize(...)` here — which is what stood at these two lines — runs on a boot
        // reaction with NO viewer in scope, so it resolved to the system default and baked ENGLISH
        // into a row every German operator then read (#4373).
        var args = ImmutableDictionary<string, object>.Empty
            .Add("name", name)
            .Add("url", registry.Url)
            .Add("attempts", attempts)
            .Add("cause", cause.Message);
        return NotificationService.DispatchLocalizable(
                hub,
                recipient: null,
                mainNodePath: StartupErrorNotifier.AdminPartition,
                title: LocalizableText.Keyed(
                    LocalizationCatalog.GetNamed("notification.plugins.reconcileDeferred.title", Locales.Default, args),
                    "notification.plugins.reconcileDeferred.title",
                    ("name", name)),
                message: LocalizableText.Keyed(
                    LocalizationCatalog.GetNamed("notification.plugins.reconcileDeferred.body", Locales.Default, args),
                    "notification.plugins.reconcileDeferred.body",
                    ("name", name), ("url", registry.Url), ("attempts", attempts), ("cause", cause.Message)),
                type: NotificationType.System,
                targetNodePath: LedgerPath,
                createdBy: "system")
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex,
                    "[RegistryUpdate] raising the admin notification for the deferred reconcile of {Name} failed.",
                    name);
                return Observable.Return(Unit.Default);
            })
            .DefaultIfEmpty(Unit.Default)
            .LastAsync();
    }

    /// <summary>Applies <paramref name="mutate"/> to the registry's entry in this process's state
    /// (creating it on first sight), queues the same mutation for the ledger node, and signals the
    /// ledger channel.</summary>
    internal void Mark(PluginRegistryReference registry, Func<RegistryReconcileEntry, RegistryReconcileEntry> mutate)
    {
        var key = Key(registry.Url);
        ImmutableInterlocked.AddOrUpdate(
            ref tracked,
            key,
            _ => new TrackedRegistry(registry, mutate(SeedEntry(registry))),
            (_, current) => current with { Entry = mutate(current.Entry) });
        if (subscriptions.IsDisposed)
            return;
        // Queued BEFORE the signal: the channel reads its count before it reads this list.
        ImmutableInterlocked.Update(ref pendingMarks,
            marks => marks.Add(new LedgerMark(key, DisplayName(registry), EffectiveRef(registry.Ref), mutate)));
        ledgerDirty.Signal();
    }

    /// <summary>Ledger marks queued and not yet written. Diagnostic and test reading only.</summary>
    internal int PendingLedgerMarks => Volatile.Read(ref pendingMarks).Count;

    private static RegistryReconcileEntry SeedEntry(PluginRegistryReference registry) => new()
    {
        Url = Key(registry.Url),
        Name = DisplayName(registry),
        Ref = EffectiveRef(registry.Ref),
    };

    /// <summary>
    /// Applies the queued marks to the ledger node AS IT STANDS ON ITS OWNER — through the node's
    /// own stream (<c>GetMeshNodeStream(path).Update</c>), written as System (the install-records
    /// partition is System-owned).
    ///
    /// <para>🚨 <b>Never a projection of this process's state (#7464).</b> This used to write a FULL
    /// SNAPSHOT of <see cref="tracked"/> with <c>CreateOrUpdateNode</c>. Every replica of a portal
    /// runs this service and holds its OWN <see cref="tracked"/>, seeded empty at its boot, so every
    /// replica wrote its own whole view over the one node: the last writer's view won the entry, a
    /// booting replica's first mark (the "attempted" mark of <see cref="ReconcileRegistry"/>) put
    /// back a BARE entry — no <c>Served</c>, no <c>UndeliveredModules</c>, no
    /// <c>LastReconciledAt</c> — until its pass ended, and two replicas writing within the mirror's
    /// lag answered each other with a refused <c>updatedAt</c>, a Conflict NACK and a re-applied
    /// snapshot. Now a write carries only what THIS process changed: each mark is re-applied to the
    /// live entry, so a field another replica recorded survives, a mark that changes nothing writes
    /// nothing, and a conflict re-runs the marks against the newer state instead of re-asserting an
    /// older one.</para>
    /// </summary>
    private IObservable<Unit> WriteLedger()
    {
        var marks = Volatile.Read(ref pendingMarks);
        if (marks.IsEmpty)
            return Observable.Return(Unit.Default);
        var meshService = hub.ServiceProvider.GetService<IMeshService>();
        if (meshService is null)
            return Observable.Return(Unit.Default);
        var access = hub.ServiceProvider.GetService<AccessService>();

        return access.RunAsSystem(() => PackageInstaller
                .EnsurePartitionsProvisioned(hub, PackageInstaller.InstalledPartition)
                .SelectMany(_ => Volatile.Read(ref ledgerExists) != 0
                    ? Observable.Return(true)
                    : hub.GetMeshNode(LedgerPath, LedgerReadBudget).Take(1).Select(node => node is not null))
                .SelectMany(exists => exists
                    ? ApplyToLiveLedger(marks)
                    : CreateLedger(meshService, marks)))
            .Do(_ =>
            {
                Volatile.Write(ref ledgerExists, 1);
                // Only this channel removes, one write at a time, and Mark only appends — so the
                // first marks.Count entries are exactly the ones this write applied.
                ImmutableInterlocked.Update(ref pendingMarks, queued => queued.RemoveRange(0, marks.Count));
            });
    }

    private IObservable<Unit> ApplyToLiveLedger(ImmutableList<LedgerMark> marks) =>
        hub.GetMeshNodeStream(LedgerPath)
            .Update(node =>
            {
                var next = RegistryReconcileLedgerMarks.Apply(
                    node.ContentAs<RegistryReconcileLedger>(hub.JsonSerializerOptions), marks, DateTimeOffset.UtcNow,
                    LedgerLiveness());
                // Unchanged ⇒ the same node back, which the stream recognises as a no-op and does
                // not post at all.
                return next is null ? node : node with { Content = next };
            })
            .Take(1)
            .DefaultIfEmpty()
            .Timeout(LedgerWriteBudget)
            .Select(_ => Unit.Default);

    /// <summary>
    /// How far a safety-net pass must move <see cref="RegistryReconcileEntry.LastReconciledAt"/>
    /// before it rewrites the ledger: half the safety-net interval (#7464 — the heartbeat writes of
    /// every replica were what still met at the owner). Half, so a single-replica installation, whose
    /// passes are at least one interval apart, still records every pass; with N replicas the ledger
    /// records about two heartbeats per interval instead of N. Zero (record every move) when the
    /// safety net is off.
    /// </summary>
    private TimeSpan LedgerLiveness() =>
        (hub.ServiceProvider.GetService<PluginCatalogOptions>() ?? new PluginCatalogOptions())
            .ReconcileSafetyNetInterval is var interval && interval > TimeSpan.Zero
            ? interval / 2
            : TimeSpan.Zero;

    /// <summary>The first write on an installation that has no ledger yet (the existence read
    /// answered none).</summary>
    private IObservable<Unit> CreateLedger(IMeshService meshService, ImmutableList<LedgerMark> marks)
    {
        // Satellite(): MainNode = the Plugins partition root, not the ledger's own path (#2383) —
        // bookkeeping that points at itself IS a main node by the catalog's definition and would be
        // listed as partition CONTENT and put in mesh-wide search.
        var node = MeshNode.Satellite(LedgerId, PackageInstaller.InstalledPartition) with
        {
            Name = "Registry reconcile ledger",
            NodeType = LedgerNodeType,
            State = MeshNodeState.Active,
            Content = RegistryReconcileLedgerMarks.Seed(marks, DateTimeOffset.UtcNow),
        };
        // CREATE, never upsert: a read that missed an existing ledger (a budget run out, a replica
        // racing this one to the first write) must not put this replica's entries over it. The
        // create is refused, the marks stay queued, and the next write reads again.
        return meshService.CreateNode(node).Select(_ => Unit.Default);
    }

    internal static string Key(string? url) => (url ?? "").Trim().TrimEnd('/');

    /// <summary>
    /// Whether a broadcast's <see cref="ModulePublished.Registry"/> names a configured registry:
    /// by HOST — a registry announces itself by its public URL, which a consumer may have
    /// configured with a different scheme or a trailing slash — read on both sides through
    /// <see cref="SelfUpdateOptions.HostOf"/>, the platform's ONE registry-host rule (the
    /// self-updater selects its credential with the same reader, #4094). A scheme-default port is
    /// not part of the host; any other port is; a value that names no http(s) host — a bare
    /// non-URL, a <c>mailto:</c>, a URL carrying userinfo — names no registry and matches nothing,
    /// rather than matching a second copy of the same unreadable string. Pure.
    /// </summary>
    internal static bool SameRegistry(string? configured, string? announced) =>
        SelfUpdateOptions.HostOf(configured) is { } a
        && SelfUpdateOptions.HostOf(announced) is { } b
        && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The configured registry a module-published wake-up names, or null to drop it. ONE registry
    /// may answer under several public names, so both sides may say more than one: the consumer's
    /// entry its <see cref="PluginRegistryReference.Url"/> plus its
    /// <see cref="PluginRegistryReference.Aliases"/>, the notice its
    /// <see cref="ModulePublished.Registry"/> plus its <see cref="ModulePublished.Aliases"/>. It
    /// matches when ANY configured name and ANY announced name are <see cref="SameRegistry"/> — the
    /// same host rule as before, applied pairwise, so a value that names no http(s) host matches
    /// nothing. First configured entry wins, in configured order. Before aliases a consumer that
    /// configured one name of a registry dropped every wake-up the registry announced under the
    /// other and waited for the safety net. Pure.
    /// </summary>
    internal static PluginRegistryReference? MatchRegistry(
        IEnumerable<PluginRegistryReference> configured, ModulePublished published)
    {
        var announced = published.AnnouncedNames().ToArray();
        return configured.FirstOrDefault(r =>
            new[] { r.Url }.Concat(r.Aliases ?? [])
                .Any(name => announced.Any(a => SameRegistry(name, a))));
    }

    private static string EffectiveRef(string? gitRef) => string.IsNullOrWhiteSpace(gitRef) ? "HEAD" : gitRef;

    private static string DisplayName(PluginRegistryReference registry) =>
        string.IsNullOrWhiteSpace(registry.Name) ? Key(registry.Url) : registry.Name;

    /// <summary>The feed read spent its whole budget (or met a definite refusal) — carries the last
    /// fault and how many attempts were made, so the deferral can record both.</summary>
    private sealed class FeedReadExhaustedException(Exception cause, int attempts)
        : Exception(cause.Message, cause)
    {
        public int Attempts { get; } = attempts;
    }

    /// <summary>
    /// The most one package's module adopt may take before the reconcile moves on — the point is
    /// that it is FINITE (see the Timeout note below, Plugins#959), and it is DERIVED, never a
    /// second number authored beside the client's own (#4528).
    ///
    /// <para>🚨 The client bounds every stage of a transfer on SILENCE, each stage getting
    /// <see cref="PluginBundleClient.TransferStallBudget"/> — the response start, and every gap
    /// between chunks — and refuses with a <see cref="BundleTransferException"/> that names the
    /// stage. This outer bound exists for what those bounds cannot see: a transfer that keeps
    /// trickling, a landing write that never answers. So it is one stall budget — the longest any
    /// single stage may stay silent — plus a minute for the index read, the decision and the
    /// landing. It therefore always fires AFTER the client's own refusal for a stalled stage, which
    /// is what keeps the cause in the log: the 09-15/16 failures reached this bound first and left
    /// "The operation has timed out" as their only sentence, because the transport pipeline's
    /// retry (three attempts inside a five-minute total) was structurally unable to finish inside
    /// it, and the client itself measured nothing. Neither number was raised; the client's clock
    /// now runs first, and the pipeline's retry of a stall — which could never complete here —
    /// is cancelled by it.</para>
    /// </summary>
    internal static readonly TimeSpan PerPackageAdoptBudget =
        PluginBundleClient.TransferStallBudget + TimeSpan.FromMinutes(1);

    /// <summary>
    /// The module half of the boot reconcile (#1664 Slice C): for each of the registry's packages
    /// that declares a compiled module AND has an install record here, run the one module-update
    /// decision (<see cref="ModuleUpdateDecision"/>) via <see cref="PluginBundleClient.AdoptModule"/>
    /// — which lands a newer bundle for the RUNNING framework MVID through
    /// <see cref="ModuleLandingService"/> and flags <c>PendingRestart</c>, skips an up-to-date one
    /// without a download, and skips a foreign-framework registry silently-with-log (it becomes
    /// relevant after the next image roll).
    ///
    /// <para><b>The policy gate is the PACKAGE's own update policy</b>
    /// (<see cref="PackageManifest.EffectiveUpdatePolicy"/> on its install record): this lane
    /// passes <c>unattended: true</c>, so <c>Auto</c> lands unattended while <c>Notify</c> / <c>None</c>
    /// decline — per package, and independent of the platform's image policy on
    /// <c>Admin/UpdatePolicy</c> (separated 2026-09-14; the former <c>IModuleUpdatePolicy</c> seam
    /// that tied the two together is gone). The content half of the same package follows the
    /// same policy in <see cref="PackageUpdateReconciler"/>, so a package never lands one half
    /// without the other — which is also why the CONTENT half's ownership hold (#4355,
    /// <see cref="PartitionContentOwnership"/>) rides this lane's own decline seam; see
    /// <c>OwnershipDecline</c> — retired by policy <c>packages-auto-update</c>: the module half no
    /// longer waits for the partition's sync.</para>
    ///
    /// <para>Sequential, and failure-tolerant per package — one unreachable bundle must not
    /// withhold the rest, and <see cref="PluginBundleClient.AdoptModule"/> already absorbs its own
    /// failures into a logged zero.</para>
    /// </summary>
    private IObservable<Unit> ReconcileModules(
        PluginBundleClient bundles,
        string registryName,
        IReadOnlyList<PackageManifest> packages)
    {
        var declaring = packages
            .Where(p => !string.IsNullOrWhiteSpace(p.Module))
            .ToArray();
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (declaring.Length == 0 || storage is null)
            return Observable.Return(Unit.Default);

        return declaring
            .Select(pkg =>
            {
                var recordPath = $"{PackageInstaller.InstalledPartition}/{pkg.Id}";
                return storage.Read(recordPath, hub.JsonSerializerOptions)
                    .Take(1)
                    .SelectMany(record => record is null
                        // Not installed here → somebody else's module; nothing to reconcile.
                        ? Observable.Return<LandedModule?>(null)
                        : AdoptOne(bundles, registryName, pkg.Id, pkg.Module!, recordPath,
                            record.ContentAs<PackageManifest>(hub.JsonSerializerOptions),
                            servedListing: () => Observable.Return<PackageManifest?>(pkg)));
            })
            .ToObservable()
            .Concat()
            .ToList()
            // 🚨 #3395 — the wave ENDS here, and ending it is what moves the mesh's module set.
            // Deliberately outside the per-package Concat: proposing after each module would
            // publish every intermediate combination as a set the next boot could adopt, which is
            // the torn half-landed mix the set exists to make unreachable. A wave that dies before
            // this point proposes nothing, so the mesh keeps running the set it was on.
            .SelectMany(landed => ProposeMeshModuleSet().Select(_ => landed))
            // 🚨 policy packages-auto-update — and ending it ACTIVATES what it landed, through the
            // module reload's one activation path (live, else exactly one automatic restart).
            .SelectMany(ActivateLanded);
    }

    /// <summary>
    /// The module lane for ONE package (#3650) — what a <see cref="ModulePublished"/> broadcast
    /// triggers: the same decision and the same landing as the boot's module pass
    /// (<see cref="AdoptOne"/>), for the package the registry named, followed by the module-set
    /// proposal that ends every wave. Reads nothing off the broadcast but the package id: the
    /// install record decides whether the package is installed here and which module it declares,
    /// and the registry's index decides whether anything is newer. A package that is not installed
    /// here, or declares no module, costs one record read and lands nothing.
    /// </summary>
    internal IObservable<Unit> ReconcileModule(PluginRegistryReference registry, string packageId)
    {
        var tokenResolver = hub.ServiceProvider.GetService<RegistryTokenResolver>();
        var storage = hub.ServiceProvider.GetService<IStorageAdapter>();
        if (tokenResolver is null || storage is null || string.IsNullOrWhiteSpace(packageId))
            return Observable.Return(Unit.Default);
        var name = DisplayName(registry);
        var recordPath = $"{PackageInstaller.InstalledPartition}/{packageId}";

        return tokenResolver.ResolveToken(registry)
            .Take(1)
            .SelectMany(token =>
            {
                var bundles = PluginBundleClient.WithCredential(hub, registry.Url, tokenResolver.Credential(registry));
                return storage.Read(recordPath, hub.JsonSerializerOptions)
                    .Take(1)
                    .SelectMany(record =>
                    {
                        if (record is null)
                        {
                            logger.LogDebug(
                                "[RegistryUpdate] {Name} published {Package}, which is not installed here — nothing to reconcile.",
                                name, packageId);
                            return Observable.Return<LandedModule?>(null);
                        }
                        var manifest = record.ContentAs<PackageManifest>(hub.JsonSerializerOptions);
                        var module = manifest?.Module;
                        if (string.IsNullOrWhiteSpace(module))
                        {
                            logger.LogDebug(
                                "[RegistryUpdate] {Name} published {Package}, whose install record here declares no module — nothing to reconcile.",
                                name, packageId);
                            return Observable.Return<LandedModule?>(null);
                        }
                        // 🚨 MeshWeaver#6192 — the served listing carries the requirements the
                        // module lane must judge before it lands a dependent's module. It is a COLD
                        // factory, read only when the adopt's plan LANDS (review on #7736): an
                        // up-to-date or held module costs no catalog request. A listing that cannot
                        // be read yields null, which DECLINES (DependencyDecline); the next pass
                        // reads it again.
                        var source = RegistryPackageSource.WithCredential(hub, registry.Url, tokenResolver.Credential(registry), bundles);
                        IObservable<PackageManifest?> Listing() => source.ListPackages(EffectiveRef(registry.Ref))
                            .Take(1)
                            .Select(packages => packages.FirstOrDefault(p =>
                                string.Equals(p.Id, packageId, StringComparison.Ordinal)))
                            .DefaultIfEmpty(null)
                            .Catch((Exception ex) =>
                            {
                                logger.LogWarning(ex,
                                    "[RegistryUpdate] {Name}: the listing of {Package} could not be read, so its "
                                    + "module is not landed on this pass (its requirements are unjudged). Cause: {Cause}",
                                    name, packageId, ex.Message);
                                return Observable.Return<PackageManifest?>(null);
                            });
                        return AdoptOne(bundles, name, packageId, module, recordPath, manifest, Listing);
                    });
            })
            // The wave of one: ends the same way every wave ends (#3395) — set, then activation.
            .SelectMany(landed => ProposeMeshModuleSet().Select(_ => (IList<LandedModule?>)[landed]))
            .SelectMany(ActivateLanded);
    }

    /// <summary>
    /// The held-NodeType lane (<see cref="HeldNodeTypeBundleRetry"/>) for ONE package — what a
    /// module-published broadcast runs after <see cref="ReconcileModule"/>. Never faults; emits once.
    /// </summary>
    internal IObservable<Unit> RetryHeldNodeTypes(PluginRegistryReference registry, string packageId)
    {
        var tokenResolver = hub.ServiceProvider.GetService<RegistryTokenResolver>();
        if (tokenResolver is null || string.IsNullOrWhiteSpace(packageId))
            return Observable.Return(Unit.Default);
        var name = DisplayName(registry);
        return tokenResolver.ResolveToken(registry)
            .Take(1)
            .SelectMany(token => heldBundles.Run(
                hub, PluginBundleClient.WithCredential(hub, registry.Url, tokenResolver.Credential(registry)), registry.Url, name, [packageId], logger))
            .Select(_ => Unit.Default)
            .LastOrDefaultAsync()
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex,
                    "[RegistryUpdate] {Name}: the held-NodeType lane for {Package} failed — the holds stand; "
                    + "a later pass asks again. Cause: {Cause}", name, packageId, ex.Message);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>
    /// 🚨 The module half of an EXPLICIT reload (<c>Doc/Architecture/ModuleReload</c>): resolve the
    /// newest COMPATIBLE version the configured registries publish for <paramref name="packageId"/>,
    /// land it through the one landing path, and propose the module set — on this service's
    /// serialised lane, so it never interleaves with a boot, broadcast or safety-net wave.
    ///
    /// <para><b>Attended, not unattended.</b> The reload is an authorised request, exactly like a
    /// Provision click, so the package's own update policy does not decline it
    /// (<see cref="PluginBundleClient.AdoptModuleOutcome"/> with <c>unattended: false</c>). The
    /// declared platform FLOOR still holds: a bundle whose <c>minMeshVersion</c> is above the running
    /// platform is not downloaded, the landed generation keeps serving, and the outcome names the
    /// floor and the running version (policy <c>package-min-mesh-version</c>). Neither a seal nor a
    /// green platform build is consulted — compatibility is the floor and the link probe.</para>
    ///
    /// <para>Registries are asked in order and the first that SERVES the package answers, the same
    /// rule <c>ModuleRefresh</c> follows. Never faults: an unreachable registry, a refused bundle and
    /// a refused module-set proposal each come back as <see cref="ModuleAdoptOutcome.Failure"/>.</para>
    /// </summary>
    /// <param name="packageId">The package (<c>Plugins/{packageId}</c>) declaring the module.</param>
    /// <param name="moduleName">The module's entry-assembly name.</param>
    public IObservable<ModuleAdoptOutcome> ReloadModule(string packageId, string moduleName)
    {
        var options = hub.ServiceProvider.GetService<PluginCatalogOptions>() ?? new PluginCatalogOptions();
        var tokenResolver = hub.ServiceProvider.GetService<RegistryTokenResolver>();
        var registries = RegistryTokenResolver.WithLegacyTokens(options, options.EffectiveRegistries);
        if (tokenResolver is null || registries.Count == 0)
            return Observable.Return(new ModuleAdoptOutcome
            {
                Failure = "this installation reads no plugin registry (PluginCatalog:Registries is empty) — "
                          + "there is no published version to resolve",
            });
        var recordPath = $"{PackageInstaller.InstalledPartition}/{packageId}";

        IObservable<ModuleAdoptOutcome> Ask(PluginRegistryReference registry) =>
            Observable.Defer(() => tokenResolver.ResolveToken(registry).Take(1)
                    .SelectMany(token => PluginBundleClient.WithCredential(hub, registry.Url, tokenResolver.Credential(registry))
                        .AdoptModuleOutcome(packageId, moduleName, recordPath, unattended: false))
                    .Timeout(PerPackageAdoptBudget))
                // Per registry, INSIDE the Concat: one registry's failure must not leave the next untried.
                .Catch((Exception ex) => Observable.Return(new ModuleAdoptOutcome
                {
                    Registry = registry.Url,
                    Failure = $"{DisplayName(registry)} could not be asked: {ex.Message}",
                    Transient = true,
                }));

        IObservable<ModuleAdoptOutcome> Resolve() =>
            registries.Select(Ask).ToObservable().Concat()
                .Scan(ImmutableList<ModuleAdoptOutcome>.Empty, (seen, outcome) => seen.Add(outcome))
                .Where(seen => !seen[^1].NotServed || seen.Count == registries.Count)
                .Take(1)
                .Select(seen => seen[^1].NotServed
                    ? seen[^1] with
                    {
                        Failure = $"no configured registry publishes a module bundle for '{packageId}' "
                                  + $"({string.Join(", ", registries.Select(DisplayName))})",
                    }
                    : seen[^1]);

        IObservable<ModuleAdoptOutcome> ProposeSet(ModuleAdoptOutcome outcome)
        {
            var landing = hub.ServiceProvider.GetService<ModuleLandingService>();
            if (outcome.Failure is not null || landing is null)
                return Observable.Return(outcome);
            // 🚨 #3395 — a landing reaches a boot (or a swap) only through the mesh's module set, and
            // the set is checked against what installed packages require (#6067). A refusal here, or a
            // set that holds THIS module back (#9295), means a restart would NOT load what landed, so
            // it is the reload's failure, named.
            return ModuleDependencyFloor.ProposeChecked(hub, landing)
                .DefaultIfEmpty()
                .SelectMany(_ => landing.IsHeldBack(moduleName))
                .Select(held => !held ? outcome : outcome with
                {
                    Failure = $"{moduleName} is held back: it is landed, but the mesh keeps the build it runs until "
                              + "what it requires, or what requires it, fits (the '[ModuleSet] HOLDING BACK' log line names it)",
                    Transient = true,
                })
                .Catch((Exception ex) => Observable.Return(outcome with
                {
                    Failure = $"the module set could not be proposed, so neither a swap nor a restart "
                              + $"would load {moduleName}: {ex.Message}",
                    Transient = true,
                }));
        }

        return Observable.Defer(() =>
        {
            // The pass runs on the lane and hands its answer out through this slot; the lane's own
            // completion (which follows the pass) is what reads it. A pass enqueued during teardown
            // never runs, and says so instead of leaving the caller waiting.
            ModuleAdoptOutcome? answer = null;
            return OnLane(() => Resolve()
                    .SelectMany(ProposeSet)
                    .Do(outcome => Volatile.Write(ref answer, outcome))
                    .Select(_ => Unit.Default))
                .Select(_ => Volatile.Read(ref answer) ?? new ModuleAdoptOutcome
                {
                    Failure = "the reload pass did not run (the reconcile lane is shutting down)",
                    Transient = true,
                })
                .Catch((Exception ex) => Observable.Return(new ModuleAdoptOutcome
                {
                    Failure = $"the reload pass faulted: {ex.Message}",
                    Transient = true,
                }))
                .Take(1);
        });
    }

    /// <summary>
    /// One package's module adopt on the unattended lane — the decision, the download when it
    /// decides Land, the landing — bounded and failure-tolerant, so one package can neither hang
    /// nor fail the packages after it. Shared by the boot pass and the broadcast drain, so the two
    /// cannot differ in what "adopt" means.
    /// </summary>
    /// <param name="bundles">The registry's bundle client.</param>
    /// <param name="registryName">For log copy.</param>
    /// <param name="packageId">The package.</param>
    /// <param name="moduleName">Its declared module.</param>
    /// <param name="recordPath">Its install record.</param>
    /// <param name="record">The install record as read.</param>
    /// <returns>The module and version that LANDED, or null when nothing did.</returns>
    private IObservable<LandedModule?> AdoptOne(
        PluginBundleClient bundles, string registryName, string packageId, string moduleName, string recordPath,
        PackageManifest? record, Func<IObservable<PackageManifest?>> servedListing) =>
        // 🚨 An install a flag is RETIRING never has its module (re-)landed (MeshWeaver.Plugins#5055):
        // a landing after phase 1's tombstone is a FIRST landing and would bring the module back on
        // every replica. The retirement's actual state — the same rule the content lane and the
        // repair consult (DeclaredDisabledRetirement.IsRetiring); a refused retire still lands.
        record is null
            ? AdoptOneUnchecked(bundles, registryName, packageId, moduleName, recordPath, record, servedListing)
            : DeclaredDisabledRetirement.RetiringInstalls(hub, logger).SelectMany(retiring =>
            {
                if (!DeclaredDisabledRetirement.IsRetiring(record, retiring))
                    return AdoptOneUnchecked(bundles, registryName, packageId, moduleName, recordPath, record, servedListing);
                if (retiring.Unreadable is null)
                    logger.LogInformation(
                        "[RegistryUpdate] {Name}: {Package} is being retired by a feature flag declared off, so its module {Module} is not landed.",
                        registryName, packageId, moduleName);
                else
                    logger.LogWarning(
                        "[RegistryUpdate] {Name}: {Package}'s module {Module} is not landed this pass: {Why}.",
                        registryName, packageId, moduleName, retiring.Why);
                return Observable.Return<LandedModule?>(null);
            });

    private IObservable<LandedModule?> AdoptOneUnchecked(
        PluginBundleClient bundles, string registryName, string packageId, string moduleName, string recordPath,
        PackageManifest? record, Func<IObservable<PackageManifest?>> servedListing) =>
        // 🚨 policy packages-auto-update — the module lands on TWO inputs only: a newer version was
        // published, and its declared platform floor is met (the floor is decided inside the adopt,
        // ModuleUpdateDecision). The package's own policy still speaks (an administrator's
        // deliberate None pins it), but NOTHING about the platform's deploy, a seal, a framework
        // identity or the partition's sync source holds it any more. The sync-owned hold that rode
        // this seam (#4355 gate 1b: "its module waits for the same seal its content does") is
        // removed: it made a published, compatible module wait for the platform's seal of the
        // content repo — exactly the dependency the policy rules out. The CONTENT half of a
        // sync-owned partition still has one writer, its sync (PackageUpdateReconciler); only the
        // code no longer waits for it.
        // 🚨 …and the dependency floor (MeshWeaver#6192), decided BEFORE the adopt and never
        // through its policy seam: see AdoptChecked.
        AdoptChecked(hub, bundles, packageId, moduleName, recordPath, PolicyDecline(record), servedListing, logger)
            // 🚨 A HANG is worse than a failure here: the packages run as one sequential Concat,
            // so a single adopt that never answers (a wedged record read, a download that stalls)
            // silently starves EVERY package after it — on memex.systemorph.com the Northwind
            // adopt was never even attempted while earlier packages logged failures
            // (Plugins#959). A bounded wait turns the hang into the loud, caught failure below and
            // the chain proceeds.
            .Timeout(PerPackageAdoptBudget)
            .Select(outcome => outcome is { FilesLanded: > 0 }
                ? new LandedModule(moduleName, outcome.LandedVersion ?? outcome.ServedVersion ?? "")
                : null)
            .Catch((Exception ex) =>
            {
                // The CAUSE goes into the message itself, not only the attached exception:
                // single-line log pipelines (Loki greps) see the template line alone, and
                // "failed" with no reason cost a night of archaeology (Plugins#959).
                logger.LogWarning(ex,
                    "[RegistryUpdate] module reconcile of {Id} against {Name} failed — "
                    + "its landed module is unchanged. Cause: {Cause}",
                    packageId, registryName, ex.Message);
                return Observable.Return<LandedModule?>(null);
            });

    /// <summary>
    /// 🚨 MeshWeaver#6192 — the unattended module adopt, PLANNED first and guarded only when the
    /// plan LANDS (review on #7736): the plan (<see cref="PluginBundleClient.PlanModuleAdoption"/>)
    /// decides without transferring anything; a plan that does not land (up to date, a floor or a
    /// policy hold, nothing served) is answered as decided and runs no dependency guard at all, so
    /// an unchanged module costs nothing more than before. A landing plan — whatever made it one:
    /// a newer version, a first landing, a missing-bytes repair, a same-version rebuild, a fallback
    /// recovery — is checked by <see cref="DependencyDecline"/> and <see cref="BundleBindingDecline"/>
    /// against the EXACT planned bundle, and a decline returns null without executing the plan:
    /// nothing is downloaded or landed. The decline never rides the adopt's policy seam, which
    /// <see cref="ModuleUpdateDecision"/> exempts on several of those paths.
    /// </summary>
    /// <param name="hub">The mesh hub.</param>
    /// <param name="bundles">The pass's bundle client.</param>
    /// <param name="packageId">The package id.</param>
    /// <param name="moduleName">The module's entry-assembly name.</param>
    /// <param name="recordPath">The install record's path.</param>
    /// <param name="policyDecline">The package's own update policy's decline, or null.</param>
    /// <param name="servedListing">A COLD read of the registry's listing of the package (null when
    /// unread) — subscribed only when the plan lands, so a non-landing plan costs no catalog request.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <returns>Cold; the adopt's outcome, or null when a guard declined the landing. Faults
    /// propagate to the caller's catch.</returns>
    internal static IObservable<ModuleAdoptOutcome?> AdoptChecked(
        IMessageHub hub, PluginBundleClient bundles, string packageId, string moduleName, string recordPath,
        string? policyDecline, Func<IObservable<PackageManifest?>> servedListing, ILogger? logger)
    {
        if (hub.ServiceProvider.GetService<ModuleLandingService>() is not { } landing)
            return bundles.AdoptModuleOutcome(packageId, moduleName, recordPath, unattended: true,
                    policyDecline: policyDecline)
                .Select(outcome => (ModuleAdoptOutcome?)outcome);
        // The record's existence is read BEFORE planning (#7974 review): the plan's own reads are
        // part of the window an uninstall can remove the record in.
        return bundles.RecordAtPlan(recordPath).SelectMany(atPlan =>
            bundles.PlanModuleAdoption(packageId, moduleName, unattended: true, policyDecline, landing)
            .SelectMany(plan => !plan.Lands
                ? Observable.Return<ModuleAdoptOutcome?>(plan.Decided)
                : servedListing()
                    .Take(1)
                    .DefaultIfEmpty(null)
                    .SelectMany(served => DependencyDecline(hub, served, logger)
                        .Select(declined => declined ?? BundleBindingDecline(plan.Bundle!, served!)))
                    .SelectMany(declined =>
                    {
                        if (declined is null)
                            return bundles.ExecuteModuleAdoption(plan, packageId, moduleName, recordPath,
                                    recordAtPlan: atPlan.Exists, incarnationAtPlan: atPlan.Incarnation)
                                .Select(outcome => (ModuleAdoptOutcome?)outcome);
                        logger?.LogInformation(
                            "[RegistryUpdate] module '{Module}' of {Id} is NOT landed on this pass: {Reason}",
                            moduleName, packageId, declined);
                        return Observable.Return<ModuleAdoptOutcome?>(null);
                    })));
    }

    /// <summary>
    /// 🚨 Binds the requirements <see cref="DependencyDecline"/> judged to the EXACT bundle the
    /// plan lands (review on #7736): the listing and the bundle index advance independently, so
    /// requirements read off listing N must not authorise bundle N+1, whose floor may be higher.
    /// The bundle's version must equal the listed version, compared as text case-insensitively —
    /// the comparison <c>PluginBundleClient.VersionMislabel</c> applies to the same two labels. A
    /// listing that declares no requirement binds nothing; a mismatch, or a listing with no
    /// version, DECLINES — the next pass, whose listing names the bundle's version, judges it. Pure.
    /// </summary>
    /// <param name="bundle">The bundle the plan lands.</param>
    /// <param name="served">The listing whose requirements were judged.</param>
    /// <returns>The decline, or null.</returns>
    internal static string? BundleBindingDecline(PluginBundleClient.BundleRef bundle, PackageManifest served)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(served);
        if (served.Requires.IsEmpty)
            return null;
        var listed = (served.ReleasedVersion ?? served.Version)?.Trim();
        if (string.IsNullOrEmpty(listed))
            return "the listing names no version, so the requirements it declares cannot be bound to the "
                + "bundle the registry serves (MeshWeaver#6192)";
        return string.Equals(bundle.Version?.Trim(), listed, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"the registry serves module bundle {bundle.Version} while its listing (whose requirements "
              + $"were judged) is {listed}; the requirements of one are never a licence for the other "
              + "(MeshWeaver#6192)";
    }

    /// <summary>
    /// 🚨 MeshWeaver#6192 — the module lane's half of the dependency floor: why a dependent's
    /// module must NOT land, or null when it may. The served listing's requirements are judged the
    /// way the content half judges them (<see cref="PackageDependencyFloorGate.Evaluate"/> — the
    /// loaded reading and the landed activation entry the proposal reads), so the module lane can
    /// never land a dependent build its dependency does not satisfy. Measured on
    /// memex.systemorph.com 2026-10-31: Chat's module 1.8.2 landed beside AI 1.42.3 while Chat's
    /// content update was held for exactly that requirement.
    ///
    /// <para>A listing that could not be read (<paramref name="served"/> null) DECLINES — no reading
    /// is never a licence to land; the next pass reads the listing again.</para>
    /// </summary>
    /// <param name="hub">The mesh hub.</param>
    /// <param name="served">The registry's listing of the package, or null when it could not be read.</param>
    /// <param name="logger">Diagnostics.</param>
    /// <returns>Cold; emits exactly once.</returns>
    internal static IObservable<string?> DependencyDecline(IMessageHub hub, PackageManifest? served, ILogger? logger)
        => served is null
            ? Observable.Return<string?>(
                "the registry's listing of this package could not be read, so its requirements could not "
                + "be judged (MeshWeaver#6192) — the module lands on a pass that reads them")
            : PackageDependencyFloorGate.Evaluate(hub, served, logger)
                .Select(unmet => unmet is null
                    ? null
                    : PackageDependencyFloorGate.HeldSentence(served, unmet) + " (MeshWeaver#6192)");

    /// <summary>One module a wave landed, and the version it landed.</summary>
    /// <param name="Module">The module's entry-assembly name.</param>
    /// <param name="Version">The version that landed.</param>
    internal sealed record LandedModule(string Module, string Version);

    /// <summary>
    /// 🚨 policy <c>packages-auto-update</c>: a wave that LANDED anything files ONE module reload
    /// request for it (<see cref="ModuleReload.Request"/>, <c>Doc/Architecture/ModuleReload</c>), so
    /// an unattended update activates through the same path an explicit reload does — live when
    /// the module can be swapped, otherwise exactly one automatic restart, reported per replica —
    /// instead of waiting for whatever restart happens next. The id is derived from what landed, so
    /// two replicas that land the same set (or a re-run of the same wave) file one request. Never
    /// faults: the landing is done; a request that cannot be filed is a Warning, and the module
    /// still loads at the next restart.
    /// </summary>
    private IObservable<Unit> ActivateLanded(IList<LandedModule?> landed)
    {
        var modules = landed.OfType<LandedModule>()
            .Where(m => m.Module.Length > 0)
            .OrderBy(m => m.Module, StringComparer.OrdinalIgnoreCase)
            .ToImmutableList();
        if (modules.IsEmpty)
            return Observable.Return(Unit.Default);
        var what = string.Join(", ", modules.Select(m => $"{m.Module} {m.Version}"));
        return ModuleReload.Request(hub, new ModuleReloadRequest
            {
                Module = modules.Count == 1 ? modules[0].Module : null,
                Reason = $"auto-update (policy packages-auto-update): landed {what}",
                RequestedBy = "auto-update",
            }, AutoUpdateRequestId(modules))
            .Do(ticket =>
            {
                if (ticket.Accepted)
                    logger.LogInformation("[RegistryUpdate] auto-update landed {What}; activation requested at {Path}", what, ticket.Path);
                else
                    logger.LogWarning("[RegistryUpdate] auto-update landed {What} but its activation could not be requested: {Refusal}", what, ticket.Refusal);
            })
            .Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "[RegistryUpdate] auto-update landed {What} but its activation could not be requested", what);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>The request id for a landed set — stable for the same (module, version) set. Pure.</summary>
    /// <param name="modules">What landed.</param>
    internal static string AutoUpdateRequestId(IEnumerable<LandedModule> modules)
    {
        var key = string.Join(";", modules
            .Select(m => $"{m.Module}@{m.Version}".ToLowerInvariant())
            .OrderBy(k => k, StringComparer.Ordinal));
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16];
        return $"auto-{hash}";
    }

    /// <summary>
    /// Why THIS package's own policy declines an unattended module landing, or null when it is
    /// <see cref="PackageUpdatePolicy.Auto"/>. An unreadable record declines (Notify) — absence of
    /// a readable policy must never read as "land". Pure; pinned in <c>MeshWeaver.PluginCatalog.Test</c>.
    /// </summary>
    internal static string? PolicyDecline(PackageManifest? record)
    {
        var policy = record?.EffectiveUpdatePolicy ?? PackageUpdatePolicy.Notify;
        return policy == PackageUpdatePolicy.Auto
            ? null
            : $"the package's update policy is {policy} — unattended module landing rides the Auto "
              + "policy only; use the catalog's manual Update instead (per-package policy, "
              + "independent of the platform's Admin/UpdatePolicy)";
    }

    /// <summary>
    /// Every boot closes a STUCK BOOTSTRAP of its own line — a recorded set that names no module
    /// while the tree holds modules — before the registry reconcile when there is one, as the whole
    /// boot pass when there is none, and asks for that set's activation when it moved. Any other
    /// state is left to the landing waves. Never faults: a refused proposal leaves the mesh on its
    /// set, logged.
    /// </summary>
    private IObservable<Unit> ProposeOwnTreeAtBoot()
    {
        var landing = hub.ServiceProvider.GetService<ModuleLandingService>();
        if (landing is null)
            return Observable.Return(Unit.Default);
        // 🚨 ONLY the stuck bootstrap: this line's recorded set EXISTS and names no module. That is
        // what a line's first replica leaves when it proposes before anything landed in its tree,
        // and it never moves again on a registry (above). A line with no set yet, or one whose set
        // names modules, is left to its landing waves: a proposal here would read the tree while a
        // wave may still be landing into it and publish the half-landed mix the set exists to make
        // unreachable — and an activation request would swap in modules a wave landed moments ago.
        return landing.ReadPool.InvokeBlocking(ct =>
            {
                ct.ThrowIfCancellationRequested();
                return ModuleSetStore.Read(landing.BaseDirectory).Proposed;
            })
            .SelectMany(current => current is { Generations.Count: 0 }
                ? ProposeOverTheEmptySet(landing)
                : Observable.Return(Unit.Default))
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex,
                    "[RegistryUpdate] boot: this line's module set could not be proposed from the modules "
                    + "its tree holds — the mesh stays on its current set. Cause: {Cause}", ex.Message);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>Proposes over a recorded empty set — checked and idempotent — and asks for the
    /// activation of the set it wrote.</summary>
    private IObservable<Unit> ProposeOverTheEmptySet(ModuleLandingService landing)
        => ModuleDependencyFloor.ProposeChecked(hub, landing)
            .DefaultIfEmpty()
            .SelectMany(set => set is null
                ? Observable.Return(Unit.Default)
                : RequestActivationOf(set));

    /// <summary>Asks for the activation of a set the boot proposed — the one module reload path,
    /// live where possible, otherwise exactly one restart.</summary>
    private IObservable<Unit> RequestActivationOf(ModuleSet set)
    {
        logger.LogInformation(
            "[RegistryUpdate] boot: proposed this line's module set {Sequence} ({Count} module(s)) from the "
            + "modules its tree already held; requesting their activation.",
            set.Sequence, set.Generations.Count);
        return ModuleReload.Request(hub, new ModuleReloadRequest
            {
                Reason = $"boot proposed module set {set.Sequence} from the modules this line's tree already held",
                RequestedBy = "boot",
            }, $"boot-set-{set.Sequence}-{set.Id}")
            .Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "[RegistryUpdate] boot: module set {Sequence} was proposed but its activation "
                    + "could not be requested — it loads at the next restart", set.Sequence);
                return Observable.Return(Unit.Default);
            });
    }

    /// <summary>
    /// Closes the landing wave by proposing the module set the activation record now describes
    /// (#3395). Never fails the reconcile: a proposal that cannot be written leaves the mesh on its
    /// previous set — every replica still agrees with every other one, and the next wave proposes
    /// again — so the loud log is the whole remedy.
    /// </summary>
    private IObservable<Unit> ProposeMeshModuleSet()
    {
        var landing = hub.ServiceProvider.GetService<ModuleLandingService>();
        if (landing is null)
            return Observable.Return(Unit.Default);
        // 🚨 #6067 — CHECKED against what the installed packages require: what an unmet floor concerns
        // is held back and the rest is proposed (#9295). A proposal that faults keeps the mesh on the
        // set it runs.
        return ModuleDependencyFloor.ProposeChecked(hub, landing)
            .Select(_ => Unit.Default)
            .Catch((Exception ex) =>
            {
                logger.Log(ModuleSetRefusedException.LevelFor(ex, LogLevel.Warning), ex,
                    "[RegistryUpdate] the landing wave completed but its module set could not be "
                    + "proposed — the mesh stays on its current set and the next wave proposes "
                    + "again. Cause: {Cause}", ex.Message);
                return Observable.Return(Unit.Default);
            });
    }
}
