using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Diagnostics;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using MeshWeaver.Compiler;
namespace MeshWeaver.Hosting;

/// <summary>
/// Kicks <see cref="DynamicTypePreWarmer.WarmDynamicTypes"/> once, in the background, after
/// the host has fully started (so the Orleans silo is up and grains can activate).
///
/// <para>Registered via <see cref="PreWarmServiceCollectionExtensions.AddDynamicTypePreWarming"/>
/// — opt-in, portal-only. It is NOT wired into the shared <see cref="MeshHostApplicationBuilder"/>
/// so tests and non-portal hosts never pay for a startup warm-up they don't want.</para>
///
/// <para><b>Never blocks host startup or readiness.</b> <see cref="StartAsync"/> returns
/// immediately; the warm-up is launched from the <c>ApplicationStarted</c> callback and runs
/// on a background Rx subscription. The subscription is torn down on shutdown.</para>
///
/// <para><b>Two halves, one service, and only the second is optional.</b></para>
///
/// <para><b>1. Adoption + reporting — ALWAYS.</b> Every boot seeds the prebuilt bundles
/// (<see cref="ShippedPrebuiltBundles"/>: the image's own <c>prebuilt/</c> and the CI-published
/// identity root) and then PROBES the assembly store, logging what the adoption covered and NAMING
/// every type it did not. These used to sit behind the config gate below, which fused two unrelated
/// decisions: with the sweep off — the default — a deployment adopted NOTHING and went straight to
/// compiling every type lazily, ignoring bundles sitting in its own image.</para>
///
/// <para><b>2. The compiling sweep — OFF by default</b> (<c>PreWarm:DynamicTypes</c>, default
/// <c>false</c>). It enumerates EVERY NodeType across EVERY partition and activates + compiles each
/// dynamic one; on a mesh with many partitions that is a boot-time subscribe/compile storm that
/// starves the hubs (and, multi-silo, the Orleans membership probes — the "I have been told I am
/// dead" restart loop on memex, 2026-07-22). Correctness never needs it: whatever the adoption did
/// not cover compiles on first access via
/// <c>NodeTypeEnrichmentHelpers.WaitForCompileSettled</c> — when a user actually reaches the
/// type, rather than for every type at boot whether anyone wants it or not.</para>
///
/// <para><b>What that costs, measured:</b> ~2 s per type, paid once, by that type's first visitor
/// (2.0–2.1 s across four cold compiles locally; ~2.4 s per type on the fleet). Opt the sweep back
/// in only where that first-visitor latency actually hurts AND the content is not covered by
/// bundles anyway — for authoring a NodeType locally, where there is no CI bake by
/// construction.</para>
///
/// <para>🚨 <b>Readiness - bake at BUILD</b> (owner directive, 2026-11-27). With the sweep off, an
/// armed gate (<c>PreWarm:GateReadiness=true</c>) certifies the ADOPTION of the bundles CI built:
/// <see cref="NodeTypeBakeGateState.ApplyAdoption"/> passes it when every gate-relevant dynamic type
/// arrived as an adopted bundle and refuses it (unproven) when one did not. Gate-on/sweep-off is
/// therefore the normal, measured configuration - never a permanently green gate, and it needs no
/// workaround. An unarmed host is unchanged.</para>
/// </summary>
public sealed class DynamicTypePreWarmerHostedService(
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    ILogger<DynamicTypePreWarmerHostedService> logger) : IHostedService, IDisposable
{
    /// <summary>Config key that opts a deployment into the startup warm-up (default: off).</summary>
    public const string EnabledConfigKey = "PreWarm:DynamicTypes";

    /// <summary>
    /// 🚨 #8440 review — the boot-seeding hold, taken at CONSTRUCTION. The host resolves every
    /// <see cref="IHostedService"/> before it starts any, so this precedes the Orleans silo, the
    /// HTTP server and every activation they admit; the warm-up itself only starts at
    /// <c>ApplicationStarted</c>, and a hold taken there would leave a window in which the compile
    /// watcher judges a type the coming pass will adopt. Released exactly once: when the seeding
    /// stages end (<c>seeded</c>), on an early return of the kick, or on stop/dispose.
    /// </summary>
    private readonly IDisposable _bootSeedingHold =
        services.GetService<NodeTypeAdoptionRegistry>()?.HoldBootSeeding() ?? Disposable.Empty;

    /// <summary>
    /// How many of the costliest NodeTypes the warm-up summary NAMES (issue #1439). Small on
    /// purpose: the point is to identify the compile units worth looking at, not to log a table —
    /// and the per-type lines already carry every type's own cost for anyone who wants the full
    /// distribution. Not configurable; a knob here would be one more thing to get wrong for a
    /// diagnostic whose whole value is that it is always on.
    /// </summary>
    private const int SlowestReported = 5;

    /// <summary>
    /// Config key overriding the per-type warm budget, as a <see cref="TimeSpan"/> string
    /// (e.g. <c>"00:00:30"</c>). Default: <see cref="DynamicTypePreWarmer.DefaultPerTypeBudget"/>.
    /// The budget only bites on types that never settle — a healthy compile is seconds — so this
    /// knob bounds how long a WEDGED type can hold the sweep, per type, without a code change:
    /// on 2026-08-11 (memex-cloud) every remaining compile timed out cross-silo at the full
    /// default 5 minutes and 67 pending types priced the sweep at ~5.5 hours, with no way to
    /// shorten it from the outside.
    /// </summary>
    public const string PerTypeBudgetConfigKey = "PreWarm:PerTypeBudget";

    /// <summary>
    /// Config key overriding the pause between types, as a <see cref="TimeSpan"/> string. When the
    /// key is absent the pacing DIFFERENTIATES by what the pod is doing (the initial-bake vs
    /// usual-compile distinction): a pod whose bake GATES readiness serves nobody while it bakes,
    /// so it sweeps at full speed (<see cref="TimeSpan.Zero"/>); an ungated pod is warming in the
    /// background of live traffic, so it keeps the trickle
    /// (<see cref="DynamicTypePreWarmer.BetweenTypes"/>). Measured 2026-08-11: the 2s trickle was
    /// ~5.4 of a 7-minute sweep whose compiles summed to 51s — on a gated pod that pacing was pure
    /// added rollout time.
    /// </summary>
    public const string BetweenTypesConfigKey = "PreWarm:BetweenTypes";

    /// <summary>
    /// Config key overriding whether the sweep runs as ONE LINKED BATCH BUILD (issue #1207):
    /// batched source discovery + direct compiler drive, no per-type hub activations, no
    /// compile-watcher settles, no cross-silo hops.
    ///
    /// <para>Absent, the mode follows the same initial-bake discriminator as
    /// <see cref="BetweenTypesConfigKey"/>: a pod whose bake GATES readiness batches; an ungated
    /// background warm keeps the activation-driven path. This is the ESCAPE HATCH — set
    /// <c>false</c> to force the activation sweep on a gated pod (measured 18m55s for a 237-type
    /// fleet where the batch takes ~60s), or <c>true</c> to batch an ungated warm-up. See the note
    /// in <c>KickWarmup</c> for why the default was walked back once and what had to be proven
    /// before restoring it.</para>
    /// </summary>
    public const string BatchBakeConfigKey = "PreWarm:BatchBake";

    private IDisposable? _warmSubscription;
    private IDisposable? _startedRegistration;

    /// <summary>
    /// 🚨 The standing catalog watch behind <c>bake-report</c>'s live half (#4632) — held for the
    /// process's life, independent of the sweep and of the bundle seeding (it needs neither: a
    /// stamp the seeding lands is a change event it will see), and disposed with the service. A
    /// discarded subscription would root the hub.
    /// </summary>
    private IDisposable? _liveCensus;

    /// <summary>
    /// The served-build witness offer (#5544): held by the publication gate until this pod is
    /// admitted, written then, discarded if refused. Disposed with the service. SERIAL because a
    /// sweep re-run after a transient store fault (#7066) offers it again — the first offer was
    /// discarded when the fault refused the pod, and its read of the witness may itself have met
    /// the same refusal.
    /// </summary>
    private readonly SerialDisposable _servedWitness = new();

    /// <summary>
    /// One recovery watch per RECORDED REGRESSION (#1214) — each observes its type until it
    /// reaches a usable build on this image and then retracts the regression. They outlive the
    /// sweep by design (the content that tore the compile converges after it), so they are owned
    /// here and disposed with the service; a discarded subscription would root the hub.
    /// Empty on a healthy bake, which is the overwhelmingly common case.
    /// </summary>
    private readonly RecoveryWatchSet _recoveryWatches = new();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // ApplicationStarted fires only after EVERY hosted service (incl. the Orleans silo)
        // has started — so grains can activate. Registering the kick here, rather than doing
        // work in StartAsync, guarantees the silo is up without any ordering assumptions.
        _startedRegistration = lifetime.ApplicationStarted.Register(KickWarmup);
        return Task.CompletedTask;
    }

    private void KickWarmup()
    {
        // The bake barrier consumers sequence on (#1114) — settled at EVERY terminal of this
        // method, including the early no-bake returns, so a waiter never waits on a bake that is
        // not coming. Resolved (not required) for resilience; AddDynamicTypePreWarming registers it.
        var bake = services.GetService<PreWarmCompletion>();

        var mesh = services.GetService<IMessageHub>();
        if (mesh is null)
        {
            logger.LogDebug("DynamicTypePreWarmer: no mesh hub resolved — skipping startup warm-up");
            _bootSeedingHold.Dispose();
            bake?.MarkSettled(PreWarmSettlement.NotApplicable);
            return;
        }

        // 🚨 ADOPTION AND REPORTING ARE UNCONDITIONAL — only COMPILING is config-gated.
        //
        // This check used to stand ABOVE the bundle seeding, which fused two unrelated decisions:
        // "should this host pre-COMPILE its dynamic NodeTypes at boot" and "should this host adopt
        // the assemblies CI already built for it". The chart's default is (and was) DynamicTypes
        // =false, so the overwhelmingly common deployment adopted NOTHING — it went straight to
        // compiling every type lazily, having ignored bundles sitting right there in its own image.
        //
        // Splitting them is what makes "no pre-bake anywhere" a cheap default instead of a
        // regression: every host seeds what CI baked, every host SAYS what that covered, and only
        // the leftover compiles — on first access, when a user actually reaches the type.
        var enabled = services.GetService<IConfiguration>()?[EnabledConfigKey];
        var sweepEnabled = bool.TryParse(enabled, out var isEnabled) && isEnabled;

        // Optional per-type budget override — raw string + TryParse like EnabledConfigKey, so a
        // malformed value degrades to the default rather than faulting the warm-up. Zero/negative
        // is refused for the same reason: a budget that can never elapse into a verdict would turn
        // one wedged type into an eternal sweep.
        TimeSpan? perTypeBudget = null;
        var budgetRaw = services.GetService<IConfiguration>()?[PerTypeBudgetConfigKey];
        if (!string.IsNullOrWhiteSpace(budgetRaw))
        {
            if (TimeSpan.TryParse(budgetRaw, out var parsed) && parsed > TimeSpan.Zero)
                perTypeBudget = parsed;
            else
                logger.LogWarning(
                    "DynamicTypePreWarmer: ignoring invalid {Key}='{Value}' — using the default "
                    + "per-type budget {Default}",
                    PerTypeBudgetConfigKey, budgetRaw, DynamicTypePreWarmer.DefaultPerTypeBudget);
        }

        var startedAt = DateTimeOffset.UtcNow;
        var compiled = 0;
        var alreadyBaked = 0;
        var errored = 0;
        var timedOut = 0;
        var skipped = 0;
        var faulted = 0;
        var contentBroken = 0;

        // 🚨 WHERE THE SWEEP'S TIME WENT, named — the answer #1439 asks for and nothing could give.
        // A sweep reported only its TOTAL, so a bootstrap that ran out of budget said nothing about
        // WHICH compile units were expensive, and the only available response to a type brushing the
        // deadline was to widen it. Keeping the whole per-type list would be an unbounded allocation
        // on a 300-type mesh for a line nobody reads in full, so the summary keeps just the costliest
        // few. Instance-local to this sweep (never static — NoStaticState.md), and taken under the
        // same lock the ranking uses, because outcomes arrive on the warm subscription's thread.
        var slowestLock = new object();
        var slowest = new List<PreWarmOutcome>(SlowestReported + 1);

        // The readiness gate reads this. Resolved (not required) so a host that never called
        // AddNodeTypeBakeGate simply warms without gating — the warmer stays a latency optimisation
        // unless a deployment explicitly opts into making it a rollout gate.
        // 🚨 A GATE NEVER PASSES ON NO EVIDENCE — so it is armed only when something will actually
        // measure. Without the sweep this host compiles nothing at boot and therefore proves
        // nothing about whether its NodeTypes build on this image; MarkRunning there would start a
        // verdict no one ever finishes. It is left NotStarted, the documented fail-OPEN state for a
        // gate with nothing behind it, and the portal already says so at Critical on startup
        // (Memex.Portal.Distributed/Program.cs) so "the gate is on" and "the gate measures
        // something" cannot drift apart silently in an operator's head.
        var gate = services.GetService<NodeTypeBakeGateState>();
        // 🚨 #3478 — the same verdict, gating MESH MEMBERSHIP as well as traffic. Resolved off the
        // MESH hub's provider, not the host root, so it is the very instance the compile-stamp
        // write-backs consult (NodeTypeBatchBake / NodeTypeCompilationHelpers both read
        // `hub.ServiceProvider`). Every phase transition below calls Reconsider(): that is the EDGE
        // the gate's own level-triggered read cannot supply, and it is what releases the stamps a
        // passing sweep held and discards the ones a failing sweep produced.
        var admission = mesh.ServiceProvider.GetService<Mesh.Services.MeshPublicationGate>();
        // 🚨 #4645 — THE OUTCOME CENSUS, off the SAME provider as the admission gate and for
        // the same reason: it must be the instance the bake report was published into, or /health
        // would carry a plan from one object and an outcome from another. This is the only reader
        // of the sweep's verdicts that is neither the readiness gate nor a log line, and it is the
        // only one an operator can reach with `curl` and no credential.
        var census = mesh.ServiceProvider.GetService<NodeTypeBakeReportRegistry>();
        // 🚨 #4632 — THE LIVE HALF, armed here and never again. Everything the two passes below
        // publish is a boot-time reading; this watch keeps reading the catalog for the process's
        // life so a record another replica re-keys to ITS framework after this one booted is on
        // /health within one emission instead of in nobody's list. Unconditional — like the
        // adoption and the report — because it is exactly the deployments that pre-compile nothing
        // (adopt-only, lazy first access) that a mid-roll cross-stamp leaves with no instrument.
        // It does not wait for the seeding: a stamp the seeding lands is a change event it sees.
        if (census is not null)
            // 🚨 The PROCESS start, not this service's — the same boundary the bind-time yield
            // splits on (NodeTypeBuildIdentity.OwnedByANewerGeneration), read off the same
            // registered ProcessBootClock, so a stamp the census reports as since-boot is exactly
            // one the bind path refuses to heal. A mesh that registered no clock keeps the
            // service's own start as before.
            // 🚨 #6183 — WATCHED, not observed once: a transient infrastructure fault (a connection
            // reset mid-read, a connect timeout, the fan-in's stall terminal) RE-OPENS the watch,
            // bounded, instead of ending it for the process's life. Each re-open is RECORDED on the
            // census first, so /health degrades for the gap instead of printing a frozen reading as
            // current; the next reading clears it. A fault of any other class, or the re-open
            // budget spent, reaches the terminal arm below exactly as before.
            _liveCensus = DynamicTypePreWarmer.WatchLiveRecordCensus(
                    mesh, mesh.ServiceProvider.GetService<ProcessBootClock>()?.StartedAtUtc ?? startedAt,
                    (ex, attempt, wait) =>
                    {
                        census.RecordLiveRecordsFault(
                            $"{ex.GetType().Name} interrupted the catalog subscription — re-opening "
                            + $"({attempt}/{StandingWatchRecovery.DefaultMaxConsecutive}) in {wait.TotalSeconds:0}s");
                        logger.LogWarning(ex,
                            "DynamicTypePreWarmer: the live NodeType-record census was interrupted by a "
                            + "TRANSIENT fault — re-opening it ({Attempt}/{Max}) in {Wait}. /health's "
                            + "bake-report degrades until the next reading lands (#6183)",
                            attempt, StandingWatchRecovery.DefaultMaxConsecutive, wait);
                    },
                    logger)
                .Subscribe(
                    census.RecordLiveRecords,
                    ex =>
                    {
                        // The fault is RECORDED, not only logged: log access on this fleet is
                        // break-glass, and a frozen last reading on /health would read as current.
                        // 🚨 The TYPE only, never ex.Message — this reaches a PUBLIC, unauthenticated
                        // body, and a storage fault's message can carry connection, schema or
                        // provider detail. The full exception is in the log line below.
                        census.RecordLiveRecordsFault(
                            $"{ex.GetType().Name} terminated the catalog subscription");
                        logger.LogError(ex,
                            "DynamicTypePreWarmer: the live NodeType-record census FAULTED — /health's "
                            + "bake-report now degrades and says so; a record re-keyed to another "
                            + "framework after this replica booted is no longer being watched for "
                            + "(#4632)");
                    });
        // 🚨 #5544 — the FIRST label only. It used to be the only one, held for the whole sweep, so a
        // pod 30 types into an activation sweep read "enumerating dynamic NodeTypes" for hours; every
        // later step now names itself through MarkProgress (see `progress` below).
        // 🚨 "Bake at build": an ARMED gate over an adopt-only boot is Running too — it gates on the
        // ADOPTION of the CI-built bundles (NodeTypeBakeGateState.ApplyAdoption), so the
        // gate-on/sweep-off combination is a measured gate and no longer a permanently green one.
        // An UNARMED adopt-only host keeps NotStarted exactly as before.
        if (sweepEnabled)
            gate?.MarkRunning("enumerating dynamic NodeTypes");
        else if (gate is { GatesReadiness: true })
            gate.MarkRunning("adopting the prebuilt bundles CI built for this image");
        Action<string>? progress = gate is null ? null : gate.MarkProgress;
        if (gate is { GatesReadiness: true })
            logger.LogInformation(
                "DynamicTypePreWarmer: mesh admission is {Admission} — until this pod's bake "
                + "PASSES, nothing it compiles is stamped onto a shared NodeType record and no "
                + "module-set adoption is recorded. Readiness gates traffic; this gates membership "
                + "(#3478).",
                gate.Admission);
        admission?.Reconsider();

        // 🚨 #5544 — offer the durable "this platform build is admitted here" marker. The
        // publication gate holds it while the bake measures, writes it when this pod is admitted
        // and discards it if the pod is refused, so the marker only ever records a build that
        // SERVED. It is the witness a later restart of this image reads to know it is the image
        // the rollout falls back on, and therefore never refuses itself (ServedBuildWitness).
        // Only where the gate is ARMED: an unarmed host refuses nothing, so there is nothing for
        // the marker to relax, and a dev host or test mesh should not write it.
        void OfferServedWitness()
        {
            if (gate is not { GatesReadiness: true })
                return;
            _servedWitness.Disposable = ServedBuildWitness
                // Read FIRST: a build that has served here relaxes a Faulted sweep too (it has no
                // per-type evidence for the stamp to judge), and the gate re-reads it live.
                .HasServed(mesh, ServedBuildWitness.LivePlatformVersion, logger)
                .Do(served =>
                {
                    if (!served)
                        return;
                    gate.MarkServedBefore();
                    admission?.Reconsider();
                })
                .SelectMany(_ => ServedBuildWitness.Record(mesh, ServedBuildWitness.LivePlatformVersion, logger))
                .Subscribe(
                    _ => { },
                    ex => logger.LogWarning(ex,
                        "DynamicTypePreWarmer: could not record the served-build witness — a later "
                        + "restart of this image will not know it has served, and keeps the bake "
                        + "gate's strict reading (#5544)"));
        }
        OfferServedWitness();

        // Pacing: explicit config wins; otherwise a readiness-GATED pod sweeps at full speed (it
        // serves nobody while it bakes — the initial-bake case) and an ungated pod keeps the
        // serving-friendly trickle. See BetweenTypesConfigKey for the measurement behind this.
        TimeSpan? betweenTypes = gate is { GatesReadiness: true } ? TimeSpan.Zero : null;
        var pacingRaw = services.GetService<IConfiguration>()?[BetweenTypesConfigKey];
        if (!string.IsNullOrWhiteSpace(pacingRaw))
        {
            if (TimeSpan.TryParse(pacingRaw, out var parsedPacing) && parsedPacing >= TimeSpan.Zero)
                betweenTypes = parsedPacing;
            else
                logger.LogWarning(
                    "DynamicTypePreWarmer: ignoring invalid {Key}='{Value}' — using the "
                    + "{Mode} pacing default",
                    BetweenTypesConfigKey, pacingRaw,
                    gate is { GatesReadiness: true } ? "gated (zero)" : "serving (trickle)");
        }

        // Batch mode (issue #1207) follows the SAME initial-bake discriminator as the pacing above:
        // a pod whose bake GATES readiness serves nobody while it bakes, so it runs the sweep as one
        // linked batch build (no per-type hub activations); an ungated pod warming in the background
        // of live traffic keeps the activation-driven path.
        //
        // History, because this default was walked back once and the reason it is safe to restore
        // matters more than the default itself. It first shipped ON and was WRONG AT PRODUCTION
        // SCALE (memex-cloud, ci.2947): 19s sweep, `compiled=4 compileErrors=59 contentBroken=169`
        // of 237, because batched discovery resolved no sources for most types. Two real defects,
        // both now fixed and both pinned by tests: a default query limit truncated the global fetch
        // and `nodeType:Code` could not see Postgres-stored Code nodes at all (#1216/#1220), and
        // `scope:subtree` was silently dropped for a WILDCARD namespace so nested sources were
        // missed (#1232). Discovery also now REFUSES to answer rather than guess — a type that
        // declares sources but resolves none fails the whole batch to the activation path, so a
        // discovery bug can no longer masquerade as the non-gating NoSources content verdict.
        //
        // Verified in production on all three portals (2026-08-11, ci.2982/ci.2990):
        //   memex-cloud  237/237 in 62s (the same fleet took 18m55s on the activation path)
        //   memex        83 already baked + 1 pending in 6.9s
        //   third portal 39/39 in 38s; the follower pod finished in 1.1s off the shared store
        // all with compileErrors=0, timedOut=0, contentBroken=0.
        //
        // The default is what every deployment gets, so it must be the verified path — carrying it
        // as three live `kubectl set env` patches meant a helm upgrade, a new namespace or a fresh
        // deployment silently fell back to the slow path. `PreWarm:BatchBake` returns to being the
        // ESCAPE HATCH (set it false to force the activation sweep), not the enabler.
        var batchBake = gate is { GatesReadiness: true };
        var batchRaw = services.GetService<IConfiguration>()?[BatchBakeConfigKey];
        if (!string.IsNullOrWhiteSpace(batchRaw))
        {
            if (bool.TryParse(batchRaw, out var parsedBatch))
                batchBake = parsedBatch;
            else
                logger.LogWarning(
                    "DynamicTypePreWarmer: ignoring invalid {Key}='{Value}' — using the "
                    + "{Mode} default",
                    BatchBakeConfigKey, batchRaw,
                    batchBake ? "gated (batch)" : "serving (activation-driven)");
        }

        // Build-protocol coordination (Doc/Architecture/BuildCoordination): the Admin/Build claim
        // decides who bakes, chunk nodes record what each part produced, and everyone else
        // completes on the per-fingerprint GO. DEFAULT ON — this is the only coordination there
        // is (the file lease it replaced is deleted), and it was verified on memex-cloud's gated
        // roll 2026-08-13 (claim → 37 chunks → GO → gate green). Execution is the same sweep
        // either way; the key is the ESCAPE HATCH (set false to bake solo, uncoordinated).
        var buildProtocol = true;
        var protocolRaw = services.GetService<IConfiguration>()?[BuildProtocolDriver.EnabledConfigKey];
        if (!string.IsNullOrWhiteSpace(protocolRaw))
        {
            if (bool.TryParse(protocolRaw, out var parsedProtocol))
                buildProtocol = parsedProtocol;
            else
                logger.LogWarning(
                    "DynamicTypePreWarmer: ignoring invalid {Key}='{Value}' — build-protocol "
                    + "coordination stays on (the default)",
                    BuildProtocolDriver.EnabledConfigKey, protocolRaw);
        }

        // 🚨 SEQUENCE THE SWEEP BEHIND THE STATIC REPO IMPORT — it is content this bake must see.
        //
        // The import is kicked fire-and-forget from its own StartAsync (it has to be: subscribing on
        // the startup thread re-enters the hub schedulers and deadlocks), and ApplicationStarted —
        // where this method runs — fires as soon as every StartAsync has RETURNED. So without this
        // wait the sweep's ONE enumeration snapshot (Query(...).Take(1)) can be taken while the
        // import is still landing content, and every NodeType missing from that snapshot is never
        // baked: it compiles on the activation path when a user first opens it.
        //
        // Observed resolving BOTH ways on memex-cloud 2026-08-12 — the 23:02 pod enumerated 237
        // types with the whole statically-served MeshWeaver/… tree absent, its 05:52 successor 279
        // on the same content. Those 42 unbaked types are the "waiting for code" stall.
        //
        // Absent (no static import registered — every test host, non-portal hosts) this is
        // immediate, so the shape is unchanged there. The signal also settles when the import FAILS,
        // so a faulted import delays the bake rather than cancelling it.
        var importSettled = services.GetService<StaticRepoImportSettled>();
        if (importSettled is { IsSettled: false })
            logger.LogInformation(
                "DynamicTypePreWarmer: waiting for the static repo import to settle before "
                + "enumerating — types it has not written yet would be missed by the bake");

        // What the whole sweep COSTS, appended to the summary line that already exists — no new log
        // volume. This is the measurement that turned "the bake must be leaking" into a fact on
        // memex-cloud: the pod sat at 2.5 GB minutes after baking all 279 types, so one linked build
        // for the fleet is cheap and the growth is elsewhere. Keep it, so nobody has to re-derive
        // that from a container gauge. See MemoryDelta.
        var sweepMemory = MemoryDelta.Start();

        // Name the identity the whole sweep keys on, WITH its commit provenance (#1660 WS3): the
        // staleness key is the API-surface hash (stable across internal-only merges), so "which
        // commit built this process" is no longer derivable from the key — the g<sha> stamp is,
        // and this is the one line that ties the two together for an operator reading a roll.
        // 🚨 The key is the platform COMPATIBILITY key (policy platform-backwards-compatibility),
        // stable across every build of one epoch; the per-build surface identity and the platform
        // build are PROVENANCE, named beside it so a roll can still be read.
        logger.LogInformation(
            "DynamicTypePreWarmer: starting background warm-up of dynamic NodeType hubs "
            + "(framework compatibility key {FrameworkIdentity}, platform build {PlatformBuild}, "
            + "build provenance {BuildProvenance}, commit {Provenance})",
            Graph.Configuration.PrebuiltAssemblySeeder.LiveFrameworkMvid,
            Graph.Configuration.PrebuiltAssemblySeeder.LivePlatformVersion ?? "(unknown)",
            MeshWeaver.Compiler.FrameworkBuildIdentity.BuildProvenance,
            MeshWeaver.Compiler.FrameworkBuildIdentity.StampedIdentityOf(
                typeof(MeshWeaver.Compiler.FrameworkBuildIdentity).Assembly) ?? "(unstamped)");
        // A degraded identity resolution (torn/unusable surface manifest → stamp/MVID fallback)
        // is safe — conservative key, everything rebakes under it — but it silently costs the
        // whole CI-bake benefit, so it must be SAID where the identity is announced.
        if (Graph.Configuration.PrebuiltAssemblySeeder.LiveFrameworkIdentityWarning is { } identityWarning)
            logger.LogWarning(
                "DynamicTypePreWarmer: framework identity resolution DEGRADED: {Warning} — "
                + "CI-published bakes will decline against the fallback identity and this pod "
                + "compiles its content itself", identityWarning);
        // Shipped prebuilt bundles seed BEFORE the sweep decides what to build (#1660 WS1): a
        // NodeType whose CI-baked bytes match this image's framework identity is stamped +
        // uploaded to the assembly store here, so the sweep's store probe reports it AlreadyBaked
        // and never compiles it. Two bundle sources, same pipeline: the bundles the IMAGE itself
        // ships (prebuilt/, DirectoryConfigKey), then the CI-PUBLISHED bundle root on shared
        // storage (#1660 WS3, PublishedRootConfigKey — the pod seeds only its own framework
        // identity's subdirectory, which commit-determinism makes equal to what CI baked for this
        // commit). Sequenced AFTER the static repo import for the same reason the sweep is —
        // the nodes the bundles name must exist to be seeded. Neither seeding faults (each
        // degrades to "compile as today", loudly), so this cannot wedge or redden the warm-up.
        var prebuiltDirectory = services.GetService<IConfiguration>()
            ?[ShippedPrebuiltBundles.DirectoryConfigKey];
        var publishedBundleRoot = services.GetService<IConfiguration>()
            ?[ShippedPrebuiltBundles.PublishedRootConfigKey];
        if (importSettled is { IsSettled: false })
            progress?.Invoke("waiting for the static repo import to settle before enumerating");
        // A CLOSED type set (ClosedTypeSet) seeds nothing: the seeders enumerate the NodeType
        // catalog and write adopted builds onto its rows, which is the database input a closed
        // process must not read. The probe/sweep behind this then report the empty set themselves.
        var closedTypeSet = services.IsClosedTypeSet();
        // The cold seeding stages, as a factory: a sweep re-run after a transient store fault runs them
        // AGAIN (#7066 review). The fault refused the pod, and that discarded every publication the
        // first seeding held — including its adoption stamps — while this process's adoption registry
        // kept the adoptions. Re-run, the sweep would overlay those retained adoptions, classify the
        // types as baked, and admit the pod with the shared records still naming the old builds.
        // Seeding again re-offers the stamps, held until the re-run's verdict exactly as at boot.
        // 🚨 THIRD STAGE — every bundle source the deployment DECLARES beyond the two on disk (the
        // plugin catalog's registries: IBootBundleSource). The sweep below judges an untracked
        // module type by whether a bundle names it; a source that is offered only AFTER the bake
        // (the default install, sequenced on PreWarmCompletion) answered "no" for every type it
        // carries, the sweep refused readiness on them, and the publication gate then refused the
        // late adoption because readiness was refused — a deadlock no restart could leave. Offered
        // here, the adoption is held (provisional) or written (admitted) like the two above.
        IObservable<int> SeedBundles() =>
            (closedTypeSet ? Observable.Return(0)
                : ShippedPrebuiltBundles.SeedAll(mesh, prebuiltDirectory, logger))
            .SelectMany(_ => closedTypeSet ? Observable.Return(0)
                : ShippedPrebuiltBundles.SeedPublishedRoot(mesh, publishedBundleRoot, logger))
            .SelectMany(_ => closedTypeSet ? Observable.Return(0)
                : BootBundleSources.SeedAll(mesh, logger));
        // 🚨 #8440 — the boot seeding is HELD on the adoption registry from this service's
        // construction (see _bootSeedingHold) until the three stages above have offered every bundle. The compile
        // watcher's untracked-module gate waits on that hold before it parks anything, so a type a
        // bundle names cannot be parked at Error in the window before its seed starts (measured:
        // Essentials/ActionLink parked 78 ms before the registry pass adopted it, and the park held
        // the whole roll). The hold ends when the stages complete — or fault, or are disposed.
        var seeded = Observable.Using(
            () => _bootSeedingHold,
            _ => (importSettled?.Settled ?? Observable.Return(Unit.Default))
                .Take(1)
                .Do(_ => progress?.Invoke(closedTypeSet
                    ? $"{ClosedTypeSet.ConfigKey}=true — no prebuilt bundle is adopted onto a database NodeType"
                    : "adopting the prebuilt bundles shipped for this framework before enumerating"))
                .SelectMany(_ => SeedBundles())
                .Take(1));

        // 🚨 #7066 — A SWEEP THAT FAULTED ON A TRANSIENT STORE FAULT IS RE-RUN ON THIS POD once the
        // store is reachable again. It used to run exactly once: on 2026-10-22 a ~40 s database
        // restart refused the sweep's Admin/Build write, the gate recorded Faulted, nothing ran the
        // sweep again, and the pod refused readiness for 74 minutes after the database was back —
        // until it was replaced. Under the readiness-only policy nothing restarts a refused pod, so
        // the log's "a restart re-runs the sweep" described no recovery path at all.
        //
        // The re-run is triggered by the platform's one "the store answers again" evidence
        // (StoreReachability: the change feed reconnected, or the store announced a commit) or, for the
        // first few re-runs, a bounded backoff racing it; see StoreRecoveryRerun for why the evidence
        // alone is not enough. Only a fault typed as
        // transient is re-run; a compile error or a query defect still ends the sweep below, named.
        //
        // MeshWeaver#10368 — the same holds for the DEFAULT boot, which compiles nothing and only measures
        // what the bundles covered: its one catalog read had no re-run, so a passing store fault lost the
        // measurement (and an armed gate's readiness) until the next restart. Both boots use this.
        // An UNARMED adopt-only host's gate is left untouched, as everywhere on that path.
        var measuredGate = sweepEnabled || gate is { GatesReadiness: true } ? gate : null;
        var reading = sweepEnabled ? "warm-up sweep" : "prebuilt-bundle adoption reading";
        var rerunPolicy = services.GetService<StoreRecoveryRerunPolicy>() ?? StoreRecoveryRerunPolicy.Default;

        void BeginRerun(int rerun)
        {
            // The summary describes the attempt that FINISHED, not the sum of every attempt.
            Interlocked.Exchange(ref compiled, 0);
            Interlocked.Exchange(ref alreadyBaked, 0);
            Interlocked.Exchange(ref errored, 0);
            Interlocked.Exchange(ref timedOut, 0);
            Interlocked.Exchange(ref skipped, 0);
            Interlocked.Exchange(ref faulted, 0);
            Interlocked.Exchange(ref contentBroken, 0);
            lock (slowestLock)
                slowest.Clear();

            measuredGate?.MarkRerunning(
                $"re-running the {reading} (re-run {rerun}) after a transient store fault — "
                + "the store is reachable again");
            admission?.Reconsider();
            // The first offer was discarded when the fault refused the pod, and its read of the
            // witness may have met the same refusal (a failed read counts as "not served").
            OfferServedWitness();
            logger.LogInformation(
                "DynamicTypePreWarmer: RE-RUNNING the {Reading} (re-run {Rerun}) — the previous "
                + "attempt faulted on a transient store fault and the store is reachable again, so this "
                + "pod measures its NodeTypes now instead of waiting to be replaced (#7066)",
                reading, rerun);
        }

        void OnTransientFault(StoreRecoveryRerunScheduled scheduled)
        {
            // Recorded honestly FIRST: the attempt faulted and verified nothing, so the gate says
            // Faulted (a served image or AllowUnprovenBake is still relaxed by it, exactly as before)
            // — and the detail names the pending re-run, so /health never reads it as final.
            measuredGate?.MarkFaulted(
                $"the {reading} faulted on a TRANSIENT store fault ({scheduled.Fault.GetType().Name}) — "
                + $"NOT final: it re-runs on this pod {scheduled.Trigger}");
            admission?.Reconsider();
            logger.LogWarning(scheduled.Fault,
                "DynamicTypePreWarmer: the {Reading} FAULTED on a TRANSIENT store fault, so this pod "
                + "has not verified its NodeTypes on this image yet{Readiness}. This is NOT final: the "
                + "reading re-runs on this pod {Trigger} (#7066)",
                reading,
                gate is { GatesReadiness: true, ReadinessGranted: false }
                    ? " and refuses readiness until a re-run passes"
                    : string.Empty,
                scheduled.Trigger);
            census?.RecordSettlement("faulted");
            // The bake barrier (#1114) is held while a TIMED re-run is pending — the re-run is about to
            // saturate the compile queue again, which is exactly what the boot flows behind the barrier
            // must not race — and released once only the store's signal can trigger one, so a store
            // that stays away cannot hold those flows for ever. MarkSettled is first-wins.
            if (scheduled.Backoff is null)
                bake?.MarkSettled(PreWarmSettlement.Faulted);
        }

        if (!sweepEnabled)
        {
            // The default path for every deployment: adopt, say what that covered, compile nothing.
            _warmSubscription = seeded
                .SelectMany(_ => StoreRecoveryRerun.RerunOnStoreRecovery(
                    rerun => SweepAttempt(
                        rerun, BeginRerun, SeedBundles,
                        () => DynamicTypePreWarmer.ProbeDynamicTypes(mesh, logger)),
                    StoreRecoveryRerun.EvidenceFor(mesh.ServiceProvider.GetService<IMeshInvalidationFeed>()),
                    rerunPolicy,
                    System.Reactive.Concurrency.Scheduler.Default,
                    OnTransientFault))
                .Subscribe(
                    report =>
                    {
                        ReportAdoption(report, startedAt, sweepMemory, publishedBundleRoot);
                        JudgeAdoption(report, gate, admission, startedAt);
                    },
                    ex =>
                    {
                        // The adoption could not be measured, so it proved nothing: an armed gate
                        // refuses (Faulted - AllowUnprovenBake / a served build relax it), exactly
                        // like a sweep whose stream faulted. An unarmed gate is left untouched.
                        if (gate is { GatesReadiness: true })
                        {
                            gate.MarkFaulted("the prebuilt-bundle adoption could not be measured");
                            admission?.Reconsider();
                        }
                        // The enumeration IS the measurement here. Losing it means the pod cannot
                        // say which types the adoption missed — and the uncovered set is the one
                        // thing this path owes its operator. Lazy compilation still covers
                        // correctness, so this is loud but not fatal.
                        logger.LogError(ex,
                            "DynamicTypePreWarmer: could not enumerate the dynamic NodeTypes, so "
                            + "this boot cannot report which ones the prebuilt bundles covered. "
                            + "Adoption itself already ran; every type still compiles on first "
                            + "access, so the pod stays correct — it just cannot tell you how much "
                            + "of its content arrived pre-built.");
                        // The census first, then the barrier — see the note at the sweep's
                        // terminals: MarkSettled releases readers that can ask /health.
                        census?.RecordSettlement("faulted");
                        bake?.MarkSettled(PreWarmSettlement.Faulted);
                    },
                    // NotApplicable, deliberately: adoption ran but no BAKE did, and completion was
                    // only ever a claim about a sweep. Consumers sequenced behind the barrier (the
                    // default-install pass adopts plugin bundles behind it) still get their signal
                    // once the seeding has landed, and learn that nothing was compiled.
                    () =>
                    {
                        // 🚨 #4645 — the census says the SAME thing in its own words, and says
                        // it BEFORE the barrier is released (readers behind the bake can ask
                        // /health). This path publishes an adopt-only bake report, so without
                        // this the reading would carry a plan and an empty settlement, which is
                        // the sentence reserved for "no sweep reported here". "Nothing was
                        // compiled, on purpose" and "I do not know whether anything was" must not
                        // collapse into one reading — the ambiguity this census exists to refuse.
                        census?.RecordSettlement("not applicable");
                        bake?.MarkSettled(PreWarmSettlement.NotApplicable);
                    });
            return;
        }

        _warmSubscription = seeded
            .SelectMany(_ => StoreRecoveryRerun.RerunOnStoreRecovery(
                rerun => SweepAttempt(
                    rerun,
                    BeginRerun,
                    SeedBundles,
                    () => DynamicTypePreWarmer.WarmDynamicTypes(
                        mesh, logger, perTypeBudget, betweenTypes, batchBake, buildProtocol, progress)),
                StoreRecoveryRerun.EvidenceFor(mesh.ServiceProvider.GetService<IMeshInvalidationFeed>()),
                rerunPolicy,
                System.Reactive.Concurrency.Scheduler.Default,
                OnTransientFault))
            .Subscribe(
                outcome =>
                {
                    // A recorded regression stalls the rollout — so from this moment the gate
                    // WATCHES the type it just condemned. The platform recompiles a failed type by
                    // itself once its sources change (the park registry's source-change auto-retry),
                    // and a type that then builds on this image is no longer evidence against the
                    // image: the regression is retracted and the pod may go Ready without a human.
                    // #1214: a bake that compiled a half-applied plugin update recorded four false
                    // regressions and hung the rollout although the content converged seconds later.
                    //
                    // MarkOutcome returns true only for a DIRECTLY-MEASURED regression. A derived
                    // one (a dependent skipped because its upstream failed) is recorded and still
                    // gates, but is deliberately NOT watched: the sweep skipped it to avoid
                    // activating its hub at all, and one broken upstream would otherwise activate
                    // its whole fan-out and hold it for the pod's lifetime. Those are retracted
                    // through their blocker instead (NodeTypeBakeGateState.RetractRegression).
                    // 🚨 #4645 — the census records the SAME object the gate judges, so the
                    // two can never disagree, and it costs no I/O: the verdict is already here.
                    // The gate decides whether this pod may serve; the census says, on a public
                    // body, WHICH types it cannot serve — including on a pod the gate lets
                    // through, which is exactly the case nobody could see before.
                    census?.RecordOutcome(outcome);
                    var gated = gate?.MarkOutcome(outcome) == true;
                    // 🚨 #3478 — act on the verdict the moment it turns, mid-sweep. The first
                    // regression makes this process Refused, so every stamp it has HELD so far is
                    // discarded here and every later one is refused outright: the types compiled
                    // before the regression was discovered must not reach the mesh either, which
                    // is exactly what "validate before running" means for a sweep whose verdict
                    // arrives at type 50 of 240.
                    admission?.Reconsider();
                    if (gate is not null && gated)
                    {
                        if (outcome.SourcesMovedDuringCompile)
                            logger.LogWarning(
                                "DynamicTypePreWarmer: {TypePath} regressed, but its SOURCES MOVED "
                                + "at or after the compile started — this verdict may describe a "
                                + "half-applied content update (a plugin auto-update or git sync "
                                + "landing mid-bake), not this image. It STANDS until the type is "
                                + "seen to build here, and is retracted automatically when it does.",
                                outcome.TypePath);
                        // One LIVE watch per condemned type: a re-run that re-measures a regression
                        // already being watched adds none, and a type whose watch has ENDED (it saw
                        // a recovery, or faulted) gets a fresh one when it regresses again.
                        _recoveryWatches.Watch(outcome.TypePath, ended =>
                            DynamicTypePreWarmer.WatchForRecovery(mesh, gate, outcome.TypePath, logger, ended));
                    }
                    // Rank by cost before classifying — a type that TIMED OUT is exactly the one
                    // whose duration the summary must name, so this deliberately does not filter on
                    // success.
                    if (outcome.Duration > TimeSpan.Zero)
                        lock (slowestLock)
                        {
                            slowest.Add(outcome);
                            slowest.Sort((a, b) => b.Duration.CompareTo(a.Duration));
                            if (slowest.Count > SlowestReported)
                                slowest.RemoveAt(slowest.Count - 1);
                        }
                    switch (CounterFor(outcome.Status))
                    {
                        case PreWarmCounters.Compiled: Interlocked.Increment(ref compiled); break;
                        case PreWarmCounters.AlreadyBaked: Interlocked.Increment(ref alreadyBaked); break;
                        case PreWarmCounters.Errored: Interlocked.Increment(ref errored); break;
                        case PreWarmCounters.TimedOut: Interlocked.Increment(ref timedOut); break;
                        case PreWarmCounters.Skipped: Interlocked.Increment(ref skipped); break;
                        case PreWarmCounters.ContentBroken: Interlocked.Increment(ref contentBroken); break;
                        default: Interlocked.Increment(ref faulted); break;
                    }
                },
                ex =>
                {
                    // 🚨 A FAULTED SWEEP PROVED NOTHING — and must not be recorded as a bake that
                    // passed. This handler used to call MarkComplete, so a pod that could not
                    // enumerate a single NodeType went Complete → Healthy and took traffic having
                    // verified nothing: the one way a pod could clear a gate that otherwise works.
                    //
                    // The rationale for releasing it read "an un-provable bake must not become an
                    // outage", which is the documented fail-OPEN policy — but that policy is about
                    // the pre-warm being DISABLED (BakePhase.NotStarted: "a configuration mistake
                    // must never black-hole a pod forever"), not about it ERRORING. The same health
                    // check already reports BakePhase.Running — a pod that has verified strictly
                    // MORE than this one — as Unhealthy, so treating a fault as passing was never
                    // the policy; it was an inconsistency inside it. Nothing here changes what
                    // happens when the sweep is switched off.
                    //
                    // Correctness is unaffected either way: lazy compilation still builds every
                    // type on first access. What changes is only whether this pod may CLAIM to have
                    // verified its NodeTypes on this image.
                    // Name the ABSENCE of a verdict apart from a bad one (#1635). Both refuse
                    // readiness — a pod that verified nothing must never claim it did — but an
                    // unreachable coordination node is a startup race that a restart clears,
                    // while a faulted sweep is usually this image. An operator reading the health
                    // payload should not have to decode a bare TimeoutException's target to tell
                    // which of the two they have.
                    gate?.MarkFaulted(
                        BuildProtocolDriver.DescribesUnreachableCoordination(ex)
                            ? "the build coordination node could not be reached, so the sweep "
                              + "never started"
                            : "the warm-up stream faulted before the sweep could finish");
                    // #3478 — a faulted sweep proved nothing, so this process is Refused unless the
                    // operator set AllowUnprovenBake. Either way the held stamps are settled here
                    // rather than left in limbo for the pod's lifetime.
                    admission?.Reconsider();
                    // 🚨 #7066 — only a fault that is NOT a transient store fault reaches here: a
                    // transient one is re-run on this pod (OnTransientFault above) and never ends
                    // the sweep. So this is a defect the same pod would meet again, and it stays a
                    // named, final failure.
                    if (gate is { GatesReadiness: true, Phase: BakePhase.Faulted })
                        logger.LogCritical(ex,
                            "DynamicTypePreWarmer: REFUSING READINESS — the warm-up stream FAULTED, "
                            + "so this pod has NOT verified that its NodeTypes build on this image. "
                            + "A sweep that errored is not a sweep that passed. The fault is not a "
                            + "transient store fault, so this pod does NOT re-run the sweep: the "
                            + "rollout stalls with the previous image still serving until the cause "
                            + "is fixed and the instance is restarted. Lazy compilation still "
                            + "works, so if this deployment must roll forward regardless, set "
                            + "'{Key}'=true — that serves on an UNPROVEN bake and says so in the "
                            + "health payload.",
                            NodeTypeBakeGateExtensions.AllowUnprovenBakeConfigKey);
                    else
                        logger.LogError(ex,
                            "DynamicTypePreWarmer: warm-up stream faulted — this pod verified "
                            + "NOTHING about its NodeTypes (lazy compile still works, so it stays "
                            + "correct). Nothing gates on this state here; the bake is recorded as "
                            + "unproven rather than complete.");
                    // A fault is a terminal too: the sweep is over, the compile queue is no longer
                    // saturated, and whoever sequenced on the bake may proceed (#1114) — now able
                    // to see THAT it was a fault they proceeded past.
                    // 🚨 THE CENSUS IS SET BEFORE THE BARRIER IS RELEASED. MarkSettled publishes the
                    // terminal value to everything sequenced behind the bake, and one of those things
                    // can read /health. Released first, a subscriber could see the barrier settled while
                    // SweepSettlement was still empty and print the false "NO sweep has reported"
                    // reading — the signal a join waits on must be published LAST.
                    census?.RecordSettlement("faulted");
                    bake?.MarkSettled(PreWarmSettlement.Faulted);
                },
                () =>
                {
                    var elapsed = DateTimeOffset.UtcNow - startedAt;
                    string costliest;
                    lock (slowestLock)
                        costliest = slowest.Count == 0
                            ? "(nothing was compiled)"
                            : string.Join(", ", slowest.Select(o => $"{o.TypePath} {o.DescribeCost()}"));
                    logger.LogInformation(
                        "DynamicTypePreWarmer: warm-up complete in {Elapsed} — compiled={Compiled} alreadyBaked={AlreadyBaked} "
                        + "compileErrors={Errored} timedOut={TimedOut} skipped={Skipped} contentBroken={ContentBroken} faulted={Faulted} "
                        + "— costliest: {Costliest} — {Memory}",
                        elapsed,
                        Volatile.Read(ref compiled), Volatile.Read(ref alreadyBaked), Volatile.Read(ref errored),
                        Volatile.Read(ref timedOut), Volatile.Read(ref skipped), Volatile.Read(ref contentBroken),
                        Volatile.Read(ref faulted), costliest, sweepMemory);

                    // MarkComplete keeps a recorded regression red — completion is not absolution.
                    gate?.MarkComplete(
                        $"baked in {elapsed:hh\\:mm\\:ss} — compiled={Volatile.Read(ref compiled)} "
                        + $"alreadyBaked={Volatile.Read(ref alreadyBaked)}");
                    if (gate is not null)
                        LogErrorSummary(gate);
                    // 🚨 #3478 — THE ADMISSION EDGE. A clean sweep makes this process a full
                    // participant, and every compile stamp it held is written HERE, after the
                    // verdict rather than before it. A sweep that ended Regressed or Faulted
                    // discards them instead: the process stays up for diagnosis and its identity
                    // never enters the shared mesh.
                    admission?.Reconsider();
                    if (gate is { GatesReadiness: true } armed && admission is { } published)
                        logger.LogInformation(
                            "DynamicTypePreWarmer: mesh admission is {Admission} after the sweep — "
                            + "{Released} held publication(s) released, {Withheld} withheld "
                            + "({Reason})",
                            armed.Admission, published.ReleasedCount, published.WithheldCount,
                            armed.AdmissionReason);
                    // 🚨 Say ONLY what is actually enforced. The gate STATE is registered
                    // unconditionally, so this branch runs whether or not a readiness probe consumes
                    // it. Claiming a stall that nothing enforces is worse than saying nothing: it was
                    // read as proof the portal was protected while the pod went Ready and served
                    // traffic, and a production outage was diagnosed against it for hours.
                    if (gate is { Phase: BakePhase.Regressed })
                    {
                        var regressions = string.Join(" | ", gate.Regressions.Select(r => $"{r.Key} → {r.Value}"));
                        if (gate.GatesReadiness)
                            logger.LogCritical(
                                "DynamicTypePreWarmer: REFUSING READINESS — {Detail}. The rollout will stall "
                                + "with the previous image still serving. Each of these types is now being "
                                + "WATCHED: if it reaches a usable build on this image (the platform "
                                + "recompiles a failed type once its sources change), its regression is "
                                + "retracted and readiness follows — so a verdict formed against a "
                                + "half-applied content update clears itself. Regressions: {Regressions}",
                                gate.Detail, regressions);
                        else
                            logger.LogCritical(
                                "DynamicTypePreWarmer: GATE NOT ARMED — {Count} NodeType(s) regressed on this "
                                + "image and NOTHING CONSUMES THIS STATE, so nothing is blocked. Startup "
                                + "continues and instances of these types will fail. To make it enforce, run a "
                                + "host that registers the bake readiness check with '{Key}'=true, and give the "
                                + "startupProbe a full cold-bake budget. {Detail}. Regressions: {Regressions}",
                                gate.Regressions.Count, NodeTypeBakeGateExtensions.EnabledConfigKey,
                                gate.Detail, regressions);
                    }

                    // The sweep ran to its end — regressed or not, the compile queue has drained
                    // and per-node hub activations no longer park behind it. Release the boot
                    // flows sequenced on the bake (#1114). On a Regressed+armed pod readiness
                    // stays refused regardless; the default install proceeding is deliberate —
                    // installs repair content, and the broken type is already terminal.
                    // 🚨 THE CENSUS IS SET BEFORE THE BARRIER IS RELEASED. MarkSettled publishes the
                    // terminal value to everything sequenced behind the bake, and one of those things
                    // can read /health. Released first, a subscriber could see the barrier settled while
                    // SweepSettlement was still empty and print the false "NO sweep has reported"
                    // reading — the signal a join waits on must be published LAST.
                    census?.RecordSettlement("completed");
                    bake?.MarkSettled(PreWarmSettlement.Completed);
                });
    }

    /// <summary>
    /// How many uncovered NodeTypes the adopt-only summary NAMES before it truncates. Generous on
    /// purpose — the whole point of the report is that the gap is actionable, and a gap you cannot
    /// see the members of is a gap nobody fixes — but still bounded, because an instance that
    /// adopted nothing at all would otherwise put its entire type list on one line.
    /// </summary>
    private const int UncoveredReported = 25;

    /// <summary>
    /// The adopt-only readiness verdict (see <see cref="NodeTypeBakeGateState.ApplyAdoption"/>). Only an
    /// ARMED gate is touched; the admission edge is taken so held stamps are settled either way.
    /// </summary>
    private void JudgeAdoption(
        NodeTypeBakeReport report,
        NodeTypeBakeGateState? gate,
        MeshPublicationGate? admission,
        DateTimeOffset startedAt)
    {
        if (gate is not { GatesReadiness: true })
            return;
        var proven = gate.ApplyAdoption(report, DateTimeOffset.UtcNow - startedAt);
        admission?.Reconsider();
        if (proven)
            logger.LogInformation(
                "DynamicTypePreWarmer: the bake gate PASSED on adoption - {Detail}", gate.Detail);
        else if (gate.Phase is BakePhase.Complete)
            LogErrorSummary(gate);
        else
            logger.LogCritical(
                "DynamicTypePreWarmer: REFUSING READINESS - {Detail}. This instance bakes at BUILD "
                + "({SweepKey}!=true), so nothing is compiled here: the image's CI bake must deliver "
                + "these types. The rollout stalls with the previous image still serving until the "
                + "bake covers them; '{AllowKey}'=true serves on an UNPROVEN adoption and says so on "
                + "the health payload.",
                gate.Detail, EnabledConfigKey, NodeTypeBakeGateExtensions.AllowUnprovenBakeConfigKey);
    }

    /// <summary>
    /// 🚨 Memex#1155 — the ONE line a pod prints about the NodeTypes it could not build, once, when
    /// its verdict is in: the count and the list, and the fact that the roll proceeds. It replaces
    /// the readiness refusal that used to repeat on every probe and bury the pod's log. Silent when
    /// there is nothing to say, and silent for a strict gate that REFUSES (its own critical line
    /// already says so).
    /// </summary>
    private void LogErrorSummary(NodeTypeBakeGateState gate)
    {
        if (gate.Phase is not BakePhase.Complete)
            return;
        var errors = gate.ErrorTypes;
        if (errors.Count == 0)
            return;
        logger.LogWarning(
            "DynamicTypePreWarmer: {Count} NodeType(s) are at Error on this pod and the roll PROCEEDS "
            + "(readiness is not held for a package's own failure; an earlier loadable build for this "
            + "framework keeps serving, otherwise the type is unavailable with its CompilationError on "
            + "the type record): {Types}",
            errors.Count,
            string.Join(", ", errors.Keys.OrderBy(k => k, StringComparer.Ordinal)));
    }

    /// <summary>
    /// The adopt-only verdict: what the prebuilt bundles COVERED, and — by name — what they did
    /// not. The uncovered types are not broken and they are not compiled here; they build on first
    /// access through the ordinary lazy path. Naming them is the whole contract of this mode:
    /// "adopt, don't compile" must never degrade into "a type silently never works", so the gap is
    /// stated every boot instead of being discovered by a user opening a page.
    /// </summary>
    private void ReportAdoption(
        NodeTypeBakeReport report,
        DateTimeOffset startedAt,
        MemoryDelta memory,
        string? publishedBundleRoot)
    {
        var elapsed = DateTimeOffset.UtcNow - startedAt;
        var uncovered = report.Pending;
        var covered = report.Entries.Count - uncovered.Count;

        logger.LogInformation(
            "DynamicTypePreWarmer: ADOPT-ONLY boot complete in {Elapsed} — adopted={Adopted} "
            + "uncovered={Uncovered} of {Total} dynamic NodeType(s); nothing was compiled at boot "
            + "({Key}!=true). {Summary} — {Memory}",
            elapsed, covered, uncovered.Count, report.Entries.Count, EnabledConfigKey,
            report.Summary, memory);

        if (uncovered.Count == 0)
            return;

        // WARNING, and NAMED. This is the line that makes "we ship pre-compiled modules" a
        // checkable claim rather than a hope: every entry here is a type whose bytes CI did not
        // deliver to this instance, so it is either content with no CI bake by construction
        // (authored locally — expected, and the reason this mode still allows lazy compilation) or
        // a hole in the bake/delivery lane that someone can now go and close.
        // The Detail is the half that says WHY — "record claims <collection>/<path> but the store
        // has no bytes there", "the stamped dependency record no longer validates here". Naming the
        // type without it tells an operator that a gap exists but not which lane to go and look at,
        // which is most of the value of naming it at all.
        var named = string.Join(", ", uncovered
            .Take(UncoveredReported)
            .Select(e => e.Detail is null
                ? $"{e.TypePath} ({e.State})"
                : $"{e.TypePath} ({e.State}: {e.Detail})"));
        if (uncovered.Count > UncoveredReported)
            named += $", …and {uncovered.Count - UncoveredReported} more";

        logger.LogWarning(
            "DynamicTypePreWarmer: {Uncovered} dynamic NodeType(s) were NOT covered by the "
            + "prebuilt bundles and will each pay a Roslyn compile on FIRST ACCESS: {Types}. "
            + "This instance adopts rather than pre-bakes ({Key}!=true), so nothing is compiled at "
            + "boot — these are correct, just not warm. If they should have been covered, the "
            + "bundle source is the thing to check: image bundles at '{ImageKey}' and the "
            + "CI-published root '{Root}' (via '{RootKey}'); an identity mismatch declines every "
            + "bundle wholesale and is reported by ShippedPrebuiltBundles above.",
            uncovered.Count, named, EnabledConfigKey,
            ShippedPrebuiltBundles.DirectoryConfigKey,
            string.IsNullOrWhiteSpace(publishedBundleRoot) ? "(unset)" : publishedBundleRoot,
            ShippedPrebuiltBundles.PublishedRootConfigKey);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _bootSeedingHold.Dispose();
        _startedRegistration?.Dispose();
        _startedRegistration = null;
        _warmSubscription?.Dispose();
        _warmSubscription = null;
        _liveCensus?.Dispose();
        _liveCensus = null;
        _servedWitness.Dispose();
        _recoveryWatches.Dispose();
    }

    /// <summary>
    /// Which summary counter one <see cref="PreWarmStatus"/> belongs to. Pure, and extracted for
    /// ONE reason: an inline <c>switch</c> whose <c>default</c> arm means "a fault" silently
    /// mis-files any member nobody remembered to name, and two of the twelve were mis-filed that
    /// way — <see cref="PreWarmStatus.Retired"/> and <see cref="PreWarmStatus.Removed"/>, both
    /// content verdicts the gate already treats as non-gating, both counted here as crashes
    /// (caught by review on <see href="https://github.com/Systemorph/MeshWeaver/pull/5163">#5163</see>).
    ///
    /// <para>🚨 The gate and this summary must AGREE: an operator reads the summary and a health
    /// payload reads the gate, so two numbers for one fact is how "the warmer faulted N times" gets
    /// investigated instead of the partition that was actually torn down.</para>
    ///
    /// <para>Being a pure function, the exhaustiveness is now ASSERTED — every status but
    /// <see cref="PreWarmStatus.Faulted"/> must map to something other than
    /// <see cref="PreWarmCounters.Faulted"/>, so a future member added without a case here fails a
    /// test instead of quietly inflating the fault count.</para>
    /// </summary>
    /// <param name="status">The outcome's status.</param>
    internal static string CounterFor(PreWarmStatus status) => CounterForStatus(status);

    /// <summary>
    /// 🚨 One attempt of the sweep (#7066). The first attempt (<paramref name="rerun"/> 0) is the sweep
    /// alone — the boot seeding already ran ahead of it. A RE-RUN first marks itself
    /// (<paramref name="beginRerun"/>), then runs the cold seeding stages AGAIN, then the sweep: the
    /// transient fault that refused the pod discarded every publication the first seeding held,
    /// including its adoption stamps, so the re-run must offer them again before the sweep overlays
    /// this process's retained adoptions and calls those types baked.
    /// </summary>
    /// <typeparam name="T">The sweep's emission.</typeparam>
    /// <param name="rerun">The attempt's re-run number, 0 for the first run.</param>
    /// <param name="beginRerun">Marks a re-run (gate, counters, witness, log).</param>
    /// <param name="reseed">The cold seeding stages.</param>
    /// <param name="sweep">The cold sweep.</param>
    internal static IObservable<T> SweepAttempt<T>(
        int rerun, Action<int> beginRerun, Func<IObservable<int>> reseed, Func<IObservable<T>> sweep)
        => rerun == 0
            ? Observable.Defer(sweep)
            : Observable.Defer(() =>
            {
                beginRerun(rerun);
                return reseed().TakeLast(1).DefaultIfEmpty().SelectMany(_ => sweep());
            });

    /// <summary>The <see cref="CounterFor"/> table itself.</summary>
    /// <param name="status">The outcome's status.</param>
    private static string CounterForStatus(PreWarmStatus status) => status switch
    {
        PreWarmStatus.Compiled => PreWarmCounters.Compiled,
        PreWarmStatus.AlreadyBaked => PreWarmCounters.AlreadyBaked,
        PreWarmStatus.CompileError => PreWarmCounters.Errored,
        PreWarmStatus.TimedOut => PreWarmCounters.TimedOut,
        // A type skipped because its upstream failed — or because its upstream was never evaluated
        // — is not a FAULT; it is a deliberate, reported outcome. Counting it as one made the
        // summary read like the warmer had crashed N times when one dependency was broken. (Which
        // of the two it was is not lost: the gate files UpstreamUnevaluated under "not evaluated"
        // and names it in the health payload, while UpstreamFailed gates.)
        PreWarmStatus.UpstreamFailed => PreWarmCounters.Skipped,
        PreWarmStatus.UpstreamUnevaluated => PreWarmCounters.Skipped,
        // Broken by CONTENT, not by this image — the gate files all of these as non-gating; the
        // count keeps them visible here. Retired: the repository withdrew the type's sources.
        // Removed: the definition node, or the partition it lived in, is gone.
        PreWarmStatus.NoSources => PreWarmCounters.ContentBroken,
        PreWarmStatus.DeclaredSourcesMissing => PreWarmCounters.ContentBroken,
        PreWarmStatus.Retired => PreWarmCounters.ContentBroken,
        PreWarmStatus.Removed => PreWarmCounters.ContentBroken,
        PreWarmStatus.UpstreamContentBroken => PreWarmCounters.ContentBroken,
        // Faulted — and any member added without a case above, which the exhaustiveness test
        // refuses rather than leaving to be discovered in an operator summary.
        _ => PreWarmCounters.Faulted,
    };
}

/// <summary>
/// The sweep summary's counter names — <c>const string</c> rather than an enum, per policy
/// <c>open-vocabulary-string-constants</c>: named exactly as the enum members would have been, so
/// every call site reads identically.
/// </summary>
/// <summary>
/// The LIVE recovery watches, one per condemned NodeType (#1214, #7066 review). A sweep re-run
/// re-measures a regression that may already be watched, so a watch is started only when its type
/// has none running; and a watch that has ENDED — it saw its recovery (it watches for exactly one),
/// or it faulted — leaves the set, so a later regression of the same type gets a fresh watch instead
/// of being suppressed for good, which would leave the pod Regressed after the type is repaired.
/// Instance state of one hosted service; disposed with it.
/// </summary>
internal sealed class RecoveryWatchSet : IDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SingleAssignmentDisposable> live =
        new(StringComparer.OrdinalIgnoreCase);
    private int disposed;

    /// <summary>
    /// Starts a watch on <paramref name="typePath"/> unless one is live. <paramref name="start"/> is
    /// given the callback the watch calls when it ends, however it ends.
    /// </summary>
    /// <param name="typePath">The condemned NodeType.</param>
    /// <param name="start">Starts the watch.</param>
    /// <returns><c>true</c> when a watch was started.</returns>
    public bool Watch(string typePath, Func<Action, IDisposable> start)
    {
        if (Volatile.Read(ref disposed) != 0)
            return false;
        var slot = new SingleAssignmentDisposable();
        if (!live.TryAdd(typePath, slot))
            return false;
        // 🚨 Re-checked AFTER the insert (review on #7088): a Dispose that ran between the check above
        // and the insert has already drained the set, so this slot would never be disposed and the
        // watch would outlive the service, rooting the mesh. Any Dispose either ran before this read
        // (seen here) or runs after the insert (and finds the slot in the set) — no window is left.
        if (Volatile.Read(ref disposed) != 0)
        {
            live.TryRemove(new KeyValuePair<string, SingleAssignmentDisposable>(typePath, slot));
            slot.Dispose();
            return false;
        }
        // Removes THIS slot only: a newer watch registered after this one ended is left alone.
        slot.Disposable = start(() => live.TryRemove(
            new KeyValuePair<string, SingleAssignmentDisposable>(typePath, slot)));
        return true;
    }

    /// <summary>Whether a watch on <paramref name="typePath"/> is live.</summary>
    /// <param name="typePath">The NodeType.</param>
    public bool IsWatching(string typePath) => live.ContainsKey(typePath);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        foreach (var watch in live.Values)
            watch.Dispose();
        live.Clear();
    }
}

internal static class PreWarmCounters
{
    /// <summary>Reached a usable compiled build on this sweep.</summary>
    public const string Compiled = nameof(Compiled);

    /// <summary>Not attempted — the assembly store already held this build.</summary>
    public const string AlreadyBaked = nameof(AlreadyBaked);

    /// <summary>An image verdict: the compile settled at Error.</summary>
    public const string Errored = nameof(Errored);

    /// <summary>No verdict — the per-type budget elapsed before the compile settled.</summary>
    public const string TimedOut = nameof(TimedOut);

    /// <summary>Not attempted because an upstream type failed or was never evaluated.</summary>
    public const string Skipped = nameof(Skipped);

    /// <summary>A CONTENT verdict no image caused and no rollout can fix.</summary>
    public const string ContentBroken = nameof(ContentBroken);

    /// <summary>The sweep genuinely faulted on this type.</summary>
    public const string Faulted = nameof(Faulted);
}

/// <summary>Opt-in registration for the dynamic-NodeType startup pre-warm (portal hosts).</summary>
public static class PreWarmServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="DynamicTypePreWarmerHostedService"/> so the pod CAN front-load its
    /// dynamic NodeType compiles at startup (Part 1 of the fresh-pod compile-race hardening).
    /// The warm-up only actually runs when the deployment opts in via
    /// <see cref="DynamicTypePreWarmerHostedService.EnabledConfigKey"/> (default: off — startup
    /// does no mesh-wide enumeration; types compile lazily on first access). Best-effort and
    /// non-blocking — safe to call from any portal host; a no-op if no mesh hub is present.
    /// </summary>
    public static IServiceCollection AddDynamicTypePreWarming(this IServiceCollection services)
    {
        // The bake barrier (#1114): boot flows that write through per-node hubs — the plugin
        // default install foremost — resolve this and sequence themselves after the sweep, so
        // they never race a post-roll recompile storm. Registered HERE, with the pre-warmer,
        // because its absence is itself the signal: a host without the pre-warm has no bake to
        // wait for, and consumers proceed immediately.
        services.TryAddSingleton<PreWarmCompletion>();
        services.AddPrebuiltAssemblyConsumption();
        services.AddHostedService<DynamicTypePreWarmerHostedService>();
        // Behind the same barrier: once the bake has settled, register — without compiling or
        // writing anything — the content type of every already-baked dynamic NodeType this replica
        // has not activated (Systemorph/MeshWeaver.Plugins#2180). Off the readiness path.
        services.AddHostedService<DynamicContentTypeRegistrationHostedService>();
        // Systemorph/MeshWeaver.Plugins#2799 — and a READ never has to wait for that pass: the
        // stream cache's read seams register a built-but-unregistered type on demand (same
        // non-compiling route, one attempt per type) and type the content after it, instead of
        // answering untyped to the boot-time readers that run before the pass can.
        services.TryAddSingleton<ContentTypeOnDemandRegistration>();
        return services;
    }

    /// <summary>
    /// Registers ONLY install/push-time prebuilt-bundle consumption (#1707 slice 3): the
    /// <see cref="IPrebuiltAssemblyConsumer"/> the package installer, the git-push recompile and
    /// the compile watcher resolve when content lands, so a NodeType whose bytes CI already built
    /// is adopted instead of compiled.
    ///
    /// <para>🚨 Separate from <see cref="AddDynamicTypePreWarming"/> because the two answer
    /// different questions and were fused (MeshWeaver#3429). Adoption at INSTALL is what a package
    /// arriving AFTER boot depends on — the boot sweep cannot see types that do not exist yet — but
    /// the only registration that existed also added a hosted service requiring
    /// <c>IHostApplicationLifetime</c>. Any composition without a generic host therefore had NO
    /// consumer, and the installer's <c>GetService</c> then answered null and adopted nothing,
    /// silently. Splitting it lets a host opt into consumption alone; keeping
    /// <c>AddDynamicTypePreWarming</c> a superset means every existing caller is unchanged.</para>
    /// </summary>
    public static IServiceCollection AddPrebuiltAssemblyConsumption(this IServiceCollection services)
    {
        services.TryAddSingleton<IPrebuiltAssemblyConsumer, PrebuiltAssemblyConsumer>();
        return services;
    }
}

/// <summary>
/// The hosting-layer <see cref="IPrebuiltAssemblyConsumer"/>: adoption for a specific type set
/// over the deployment's bundle sources — see <see cref="ShippedPrebuiltBundles.SeedForTypes(IMessageHub, System.Collections.Generic.IReadOnlyCollection{string}, Microsoft.Extensions.Logging.ILogger, string, string)"/>.
/// </summary>
internal sealed class PrebuiltAssemblyConsumer(
    IMessageHub mesh,
    ILogger<PrebuiltAssemblyConsumer> logger) : IPrebuiltAssemblyConsumer
{
    public IObservable<int> SeedForTypes(IReadOnlyCollection<string> typePaths)
        => ShippedPrebuiltBundles.SeedForTypes(mesh, typePaths, logger);

    /// <inheritdoc />
    public IObservable<int> SeedForTypes(IReadOnlyCollection<string> typePaths, Action<string> onOffered)
        => ShippedPrebuiltBundles.SeedForTypes(
            mesh, typePaths, logger, imageDirectory: null, publishedRoot: null,
            onCovered: null, onMatched: onOffered);

    /// <inheritdoc />
    public IObservable<int> SeedForTypes(
        IReadOnlyCollection<string> typePaths, Action<string> onOffered, Action<string> onIncomplete)
        => ShippedPrebuiltBundles.SeedForTypes(
            mesh, typePaths, logger, imageDirectory: null, publishedRoot: null,
            onCovered: null, onMatched: onOffered, onIncomplete: onIncomplete);
}
