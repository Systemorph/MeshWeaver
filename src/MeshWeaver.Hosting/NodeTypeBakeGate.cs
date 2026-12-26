using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MeshWeaver.Hosting;

/// <summary>How far this pod's dynamic-NodeType bake has got.</summary>
public enum BakePhase
{
    /// <summary>The sweep has not been started — typically because pre-warming is disabled.</summary>
    NotStarted,
    /// <summary>The sweep is running; some types are not yet built against this framework.</summary>
    Running,
    /// <summary>Every type the sweep touched reached a usable build.</summary>
    Complete,
    /// <summary>
    /// At least one type that WAS working before this image failed to build against it — a
    /// regression. The pod must not take traffic.
    /// </summary>
    Regressed,
    /// <summary>
    /// The sweep ERRORED before it could establish a verdict — the enumeration query threw or timed
    /// out, so this pod has verified NOTHING about whether its NodeTypes build on this image.
    ///
    /// <para>🚨 Deliberately distinct from both <see cref="Complete"/> and <see cref="NotStarted"/>,
    /// because it is neither. It is not Complete: nothing was measured, and completion was only ever
    /// a claim about a sweep that RAN. It is not NotStarted either — that state means the gate is
    /// switched OFF (a configuration mistake, which must never black-hole a pod), whereas this pod
    /// was armed, was measuring, and failed to. Conflating it with Complete is what let a pod that
    /// could not enumerate a single NodeType report Healthy and take traffic.</para>
    ///
    /// <para>The retired pre-run bake Job encoded exactly this rule from the outside — <i>"FINDING
    /// NOTHING IS NOT PASSING … a gate that certifies 'I verified nothing' is worse than no gate,
    /// because the rollout proceeds with a green light nobody earned"</i> — and #1357 retired the
    /// Job without porting it. This phase is that guard, moved to the surviving path. The operator
    /// override is <see cref="NodeTypeBakeGateState.AllowUnprovenBake"/>.</para>
    /// </summary>
    Faulted,
}

/// <summary>
/// This pod's live bake state, written by <see cref="DynamicTypePreWarmerHostedService"/> and read by
/// the host's readiness probe (<c>Memex.Portal.Distributed.NodeTypeBakeHealthCheck</c>).
///
/// <para>Kept as a tiny mutable singleton rather than threaded through the reactive pipeline on
/// purpose: a health check is a synchronous pull from ASP.NET's probe endpoint, and it must never
/// block on, subscribe to, or take a dependency on the mesh — a readiness probe that can hang is a
/// readiness probe that takes the pod out of rotation under load (the /health-as-readiness
/// death-spiral this deployment already fixed once).</para>
/// </summary>
public sealed class NodeTypeBakeGateState : IMeshAdmissionAuthority
{
    private readonly ConcurrentDictionary<string, string> regressions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> unevaluated = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> contentBroken = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> retired = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> retracted = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> withoutBaseline = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> errored = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// For each DERIVED regression (an <c>Upstream*</c> outcome), the upstream that blocked it —
    /// see <see cref="PreWarmOutcome.BlockedBy"/>. Retracting a blocker cascades to these, because
    /// their only evidence was the blocker's verdict. Guarded by <see cref="verdict"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> blockedBy = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Guards the (regressions ↔ phase ↔ detail) invariant across the four writers, so a
    /// retraction that empties the set cannot interleave with a fresh regression and leave the
    /// phase disagreeing with the dictionary.
    ///
    /// <para>Writers only. <see cref="Phase"/> and <see cref="Detail"/> stay lock-free
    /// (<see cref="Volatile"/> / <c>volatile</c>) because the readiness probe reads them
    /// synchronously from ASP.NET's health endpoint — a probe that can block on a lock is a probe
    /// that can take the pod out of rotation under load. Nothing awaits inside the lock; it is a
    /// handful of dictionary operations and a string build.</para>
    /// </summary>
    private readonly object verdict = new();

    private int phase = (int)BakePhase.NotStarted;
    private volatile string detail = "pre-warm not started";

    /// <summary>The message <see cref="MarkComplete"/> was given, or <c>null</c> while the sweep
    /// is still running. Guarded by <see cref="verdict"/>.</summary>
    private string? completedMessage;

    /// <summary>
    /// The message <see cref="MarkFaulted"/> was given, or <c>null</c> if the sweep did not error.
    /// Remembered for the same reason as <see cref="completedMessage"/>: a retraction arriving after
    /// the sweep must land on the terminal the sweep ACTUALLY reached. A faulted sweep whose last
    /// regression is later retracted goes back to <see cref="BakePhase.Faulted"/>, never to
    /// <see cref="BakePhase.Complete"/> — retracting a regression removes one piece of bad news, it
    /// does not retroactively make an errored sweep into a successful one. Guarded by
    /// <see cref="verdict"/>.
    /// </summary>
    private string? faultedMessage;

    /// <summary>
    /// Whether a readiness probe actually CONSUMES this state — i.e. the host registered its
    /// health check. Declared by the host at registration
    /// (<see cref="NodeTypeBakeGateExtensions.AddNodeTypeBakeGate"/>), never re-derived from
    /// configuration here: the host owns the decision, and re-parsing the key would be a second
    /// source of truth that can disagree with the wiring it claims to describe.
    ///
    /// <para>🚨 This exists because the gate silently did nothing for months while the log said
    /// otherwise. The state is registered unconditionally, so a recorded regression used to print
    /// "REFUSING READINESS — the rollout will stall with the previous image still serving" on a pod
    /// that then went Ready and took traffic. An operator reading that line believed they were
    /// protected; a production outage was diagnosed for hours against a log that was describing a
    /// gate nobody had armed. A message that overstates enforcement is worse than no message.</para>
    /// </summary>
    public bool GatesReadiness { get; init; }

    /// <summary>
    /// Operator override: serve even though the bake could not be PROVEN
    /// (<see cref="BakePhase.Faulted"/>). Declared by the host at registration from
    /// <see cref="NodeTypeBakeGateExtensions.AllowUnprovenBakeConfigKey"/>, exactly like
    /// <see cref="GatesReadiness"/>.
    ///
    /// <para>The successor to the retired bake Job's <c>Bake:AllowEmpty</c>, and deliberately
    /// narrower than it. That flag existed because the Job treated a ZERO-type result as failure and
    /// a genuinely empty mesh therefore needed a way to say so. Here emptiness is a legitimate
    /// answer that never gates, so the only condition an operator ever has to override is the one
    /// that means "I could not find out".</para>
    ///
    /// <para>🚨 It does NOT change what is recorded. The phase still reads
    /// <see cref="BakePhase.Faulted"/> and the health payload still says the bake was not proven —
    /// only the readiness VERDICT is relaxed. A flag that rewrote the state would recreate the
    /// original defect one level up, where nothing could see it.</para>
    ///
    /// <para>It can never mask a real regression: a directly-measured
    /// <see cref="BakePhase.Regressed"/> outranks it and keeps gating.</para>
    /// </summary>
    public bool AllowUnprovenBake { get; init; }

    /// <summary>
    /// 🚨 <b>Whether a PER-PACKAGE NodeType failure refuses readiness</b> (Memex#1155, maintainer
    /// 2026-11-28: <i>"we should probably allow the update and error the code which does not
    /// compile"</i>). <c>true</c> is the strict reading this gate always had: one regressed type
    /// puts the pod in <see cref="BakePhase.Regressed"/> and the whole platform roll stalls.
    /// <c>false</c> is the declared policy of a host registration
    /// (<see cref="NodeTypeBakeGateExtensions.PackageFailuresRefuseReadinessConfigKey"/>, default
    /// off): such a type is recorded in <see cref="Errored"/>, stays at <c>CompilationStatus.Error</c>
    /// with its diagnostics or named refusal, and the pod goes Ready.
    ///
    /// <para>What this relaxes is ONLY the verdict about a package's own type (a compile error, an
    /// upstream that failed, a faulted activation, an uncovered adoption). It never touches
    /// <see cref="BakePhase.Faulted"/>: a sweep or adoption that could not run at all is a platform
    /// failure and keeps refusing. The class default is the strict reading, so a unit test that
    /// builds the state directly pins it; the DI registration declares the policy.</para>
    /// </summary>
    public bool PackageFailuresRefuseReadiness { get; init; } = true;

    /// <summary>The current phase.</summary>
    public BakePhase Phase => (BakePhase)Volatile.Read(ref phase);

    /// <summary>Human-readable status for the health payload and the logs.</summary>
    public string Detail => detail;

    /// <summary>
    /// 🚨 <b>THE readiness predicate — ONE table, and every consumer reads THIS one.</b> True when a
    /// readiness probe over this state answers healthy.
    ///
    /// <para>It is stated here, beside the state it judges, for the reason
    /// <c>IsAvailabilityFailure</c> gives in the compiler pipeline: one predicate, several
    /// consumers, and they MUST agree. The host's <c>IHealthCheck</c>
    /// (<c>Memex.Portal.Distributed.NodeTypeBakeHealthCheck</c>) implements exactly this table, and
    /// <see cref="Admission"/> below is DERIVED from it — so "not ready" and "not admitted to the
    /// mesh" cannot drift apart by construction, which is the whole of #3478's directive
    /// (<i>"not ready should NEVER run"</i>).</para>
    ///
    /// <para><see cref="BakePhase.NotStarted"/> is healthy because it means the sweep is switched
    /// OFF — the documented fail-OPEN state, since a configuration mistake must never black-hole a
    /// pod. <see cref="BakePhase.Running"/> is NOT: a pod mid-sweep has not verified its NodeTypes
    /// yet. <see cref="BakePhase.Faulted"/> follows <see cref="AllowUnprovenBake"/>, the operator's
    /// explicit "serve on an unproven bake".</para>
    /// </summary>
    public bool ReadinessGranted => Phase switch
    {
        BakePhase.NotStarted => true,
        BakePhase.Complete => true,
        // #5544: a sweep that errored proved nothing about THIS image, but when this image has
        // already served here it is the image the rollout falls back on. Refusing it can only
        // take the instance down, which is what happened to memex.systemorph.com.
        BakePhase.Faulted => AllowUnprovenBake || ServedBefore,
        _ => false,
    };

    /// <summary>
    /// 🚨 #5544: this process's platform build has already been ADMITTED to this mesh (the durable
    /// <c>ServedBuildWitness</c>), so this pod is a restart of a serving image, not a candidate in a
    /// roll. It relaxes exactly one verdict, a <see cref="BakePhase.Faulted"/> sweep, which has no
    /// per-type evidence to judge. A measured regression never reaches here on such a pod, because
    /// the sweep's own stamp already reads the same witness
    /// (<c>NodeTypeBakeReport.ThisBuildHasServed</c>). Like <see cref="AllowUnprovenBake"/>, it
    /// changes only the verdict, never the recorded phase or detail.
    /// </summary>
    public bool ServedBefore => Volatile.Read(ref servedBefore);

    private bool servedBefore;

    /// <summary>Records that the durable witness says this build has served here. See <see cref="ServedBefore"/>.</summary>
    public void MarkServedBefore() => Volatile.Write(ref servedBefore, true);

    /// <summary>
    /// 🚨 <b>Whether this process may PARTICIPATE in the mesh — issue #3478.</b> Readiness gates
    /// traffic; this gates membership, and the two are the same verdict read at different
    /// strengths.
    ///
    /// <para><b>The invariant, and it is what the maintainer directive reduces to:</b>
    /// <c>Admitted ⟹ <see cref="ReadinessGranted"/></c>. Admission is never more permissive than
    /// readiness. It is deliberately LESS permissive in exactly one place — an armed gate at
    /// <see cref="BakePhase.NotStarted"/>, where readiness is granted (the sweep is switched off as
    /// far as a probe can tell) but this pod has formed no verdict yet, so its publications are
    /// HELD rather than run. That window is the one the incident's pod walked through: its bake
    /// started at <c>ApplicationStarted</c>, minutes after the process began.</para>
    ///
    /// <list type="table">
    /// <listheader><term>Phase (armed)</term><description>Admission</description></listheader>
    /// <item><term><see cref="BakePhase.NotStarted"/></term><description>Provisional — armed, no verdict yet</description></item>
    /// <item><term><see cref="BakePhase.Running"/></term><description>Provisional — still measuring</description></item>
    /// <item><term><see cref="BakePhase.Complete"/></term><description>Admitted</description></item>
    /// <item><term><see cref="BakePhase.Regressed"/></term><description>Refused</description></item>
    /// <item><term><see cref="BakePhase.Faulted"/></term><description>Admitted iff <see cref="AllowUnprovenBake"/>, else Refused</description></item>
    /// </list>
    ///
    /// <para>🚨 <b>Unarmed means unarmed.</b> With <see cref="GatesReadiness"/> false nothing
    /// consumes this state and nothing is enforced, so admission is
    /// <see cref="MeshAdmission.Unarmed"/> and publications pass straight through. Making an
    /// unarmed gate withhold writes would be enforcement nobody opted into, on every dev host and
    /// every test mesh — the exact "registered ≠ armed" confusion this class already exists to
    /// keep honest.</para>
    /// </summary>
    /// <remarks>
    /// 🚨 The NON-TERMINAL phases are tested FIRST, and the order is load-bearing:
    /// <see cref="BakePhase.NotStarted"/> grants readiness, so asking
    /// <see cref="ReadinessGranted"/> first would admit an armed pod that has not measured anything
    /// — the very window the incident's pod published through.
    /// </remarks>
    public MeshAdmission Admission
        => !GatesReadiness ? MeshAdmission.Unarmed
            : Phase is BakePhase.NotStarted or BakePhase.Running ? MeshAdmission.Provisional
            : ReadinessGranted ? MeshAdmission.Admitted
            : MeshAdmission.Refused;

    /// <summary>Why — the bake's own <see cref="Detail"/>, prefixed with the phase.</summary>
    public string AdmissionReason => $"NodeType bake {Phase}: {Detail}";

    /// <summary>Types that regressed on this image, with their compile error.</summary>
    public IReadOnlyDictionary<string, string> Regressions => regressions;

    /// <summary>
    /// Types the sweep could NOT evaluate on this image — a timed-out warm or an upstream that
    /// never built. Visible for diagnosis, but deliberately NOT readiness-blocking: "I don't know"
    /// is not "it broke". See <see cref="MarkOutcome"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Unevaluated => unevaluated;

    /// <summary>
    /// Types broken by CONTENT on this image — their declared source queries match zero Code nodes
    /// (the sources were deleted from the mesh), or an upstream in that state blocks them. Visible
    /// for diagnosis, deliberately NOT readiness-blocking: no image caused it and no rollout can
    /// fix it. See <see cref="PreWarmStatus.NoSources"/> for the incident that mandates this.
    /// </summary>
    public IReadOnlyDictionary<string, string> ContentBroken => contentBroken;

    /// <summary>
    /// Types RETIRED by the repository that owns them — either the definition node no longer
    /// exists (<see cref="PreWarmStatus.Removed"/>: pruned after its instances were migrated,
    /// possibly while this very sweep ran) or it is held only for its remaining instances
    /// (<see cref="PreWarmStatus.Retired"/>: <c>NodeTypeDefinition.PendingRetirement</c>). Visible
    /// for diagnosis, deliberately NOT readiness-blocking: the repository withdrew the type on
    /// purpose, so its compile status is no longer evidence about an image. Measured
    /// 2026-09-08 20:31:12Z on memex.systemorph.com: a type pruned 38 s before its compile was
    /// recorded as <c>CompileError</c> on a "healthy" baseline, refused readiness, and its recovery
    /// watch — subscribed to a node that no longer existed — could never observe a recovery, so
    /// the rollout stalled for good.
    /// </summary>
    public IReadOnlyDictionary<string, string> Retired => retired;

    /// <summary>
    /// Types that failed with NO working build to regress from — either of two independent facts:
    /// the type was already broken on the way in
    /// (<see cref="PreWarmOutcome.WasHealthyBeforeBake"/> is <c>false</c>), or this instance has
    /// never built anything, so any failure during that FIRST bake lands here
    /// (<see cref="PreWarmOutcome.HasRegressionBaseline"/> is <c>false</c>, from
    /// <c>DynamicTypePreWarmer.IsFirstBake</c> — no previous image is serving, so refusing readiness
    /// would protect nobody).
    ///
    /// <para>Holds exactly what WOULD have gated had there been something to regress from: the
    /// no-baseline question is asked after the timeout, content and retirement classifications, so
    /// an outcome that means "no answer" or "the repository dropped it" keeps its own bucket rather
    /// than being reported here as a failure.</para>
    ///
    /// <para>🚨 Exposed because these outcomes used to be dropped on the floor: the gate returned
    /// early and the health payload said nothing, so an instance that could not compile its content
    /// looked indistinguishable from one with nothing to report. They never gate — they are named
    /// so an operator can see WHY a fresh portal is Degraded rather than guessing at the edge's
    /// 503 (fabrikam.example.com, 2026-09-15).</para>
    /// </summary>
    public IReadOnlyDictionary<string, string> WithoutBaseline => withoutBaseline;

    /// <summary>
    /// Types that FAILED on this image while <see cref="PackageFailuresRefuseReadiness"/> is off:
    /// what would have been a regression (or, on an adopt-only boot, an uncovered type) is recorded
    /// here and does not gate. The type's record on the mesh carries <c>CompilationStatus.Error</c>
    /// and its <c>CompilationError</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Errored => errored;

    /// <summary>
    /// Every type this pod could not build: <see cref="Errored"/> plus <see cref="WithoutBaseline"/>
    /// (a failure with no earlier working build to regress from). The ONE list the pod's single
    /// summary line prints. Computed on read, so it is the same under either policy.
    /// </summary>
    public IReadOnlyDictionary<string, string> ErrorTypes
    {
        get
        {
            var all = new Dictionary<string, string>(withoutBaseline, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in errored)
                all[kv.Key] = kv.Value;
            return all;
        }
    }

    /// <summary>
    /// Regressions that were RETRACTED because the type has since been observed reaching a usable
    /// build on this image — see <see cref="RetractRegression"/>. Kept (rather than simply
    /// forgotten) so a rollout that recovered by itself still says so in the health payload: a
    /// silently-vanished regression is indistinguishable from one that never happened.
    /// </summary>
    public IReadOnlyDictionary<string, string> Retracted => retracted;

    /// <summary>The sweep has begun.</summary>
    public void MarkRunning(string message)
    {
        lock (verdict)
        {
            Interlocked.Exchange(ref phase, (int)BakePhase.Running);
            detail = message;
        }
    }

    /// <summary>
    /// 🚨 <b>Name what the running sweep is waiting on RIGHT NOW</b> — #5544. The phase label used
    /// to be set once, before the bundle seeding, and held for the whole sweep: memex's 9260 pod
    /// answered "NodeType bake in progress — enumerating dynamic NodeTypes" for eleven hours and
    /// five restarts while it was in fact 30 types deep into an activation sweep whose every type
    /// waited out a five-minute budget. A readiness message that names the wrong phase sends the
    /// reader to the wrong code; this one says which step, which type and which bound.
    ///
    /// <para>Only while <see cref="BakePhase.Running"/>: a terminal verdict is never overwritten by
    /// progress that arrives after it (a late emission from a sweep that has already settled).</para>
    /// </summary>
    /// <param name="message">What the sweep is doing and waiting on, in one sentence.</param>
    public void MarkProgress(string message)
    {
        lock (verdict)
        {
            if (Phase is BakePhase.Running)
                detail = message;
        }
    }

    /// <summary>
    /// Record one type's outcome. Only a type that was HEALTHY before this image can put the gate
    /// into <see cref="BakePhase.Regressed"/> — a type already sitting at Error before the deploy is
    /// broken in production right now, and blocking every future rollout on it would let one
    /// abandoned NodeType freeze the platform.
    /// </summary>
    /// <returns>
    /// <c>true</c> when this outcome recorded a regression the caller should WATCH FOR RECOVERY —
    /// a DIRECTLY-MEASURED verdict on a type the sweep actually compiled
    /// (<see cref="RetractRegression"/> is what a recovery then calls).
    ///
    /// <para><c>false</c> for every non-gating outcome AND for a DERIVED regression (one carrying
    /// <see cref="PreWarmOutcome.BlockedBy"/>), which is still recorded and still gates but must
    /// NOT be watched: the sweep skipped that type precisely to avoid activating its hub, and
    /// watching it would activate every skipped dependent of one broken upstream and hold them for
    /// the pod's lifetime. A derived regression is retracted through its blocker instead — see the
    /// cascade in <see cref="RetractRegression"/>.</para>
    /// </returns>
    public bool MarkOutcome(PreWarmOutcome outcome)
    {
        // Within one sweep a type is measured once, so an entry already standing for it was made by an
        // attempt a store fault cut short (#7066) and this outcome replaces it. A regression is not in
        // this list: it holds readiness, so only a usable build takes it back (just below).
        foreach (var earlier in new[] { errored, withoutBaseline, unevaluated, contentBroken, retired })
            earlier.TryRemove(outcome.TypePath, out _);

        if (outcome.ReachedUsableBuild)
        {
            // 🚨 #7066 review — a LATER measurement of the same type on the same image. Within one
            // sweep a type is measured once, so a usable outcome for a type that already stands
            // regressed comes from a RE-RUN after a transient store fault. The regression's recovery
            // watch may have died in that outage, and then nothing else would ever retract it: the
            // pod stayed Regressed after the re-run rebuilt the type. This is RetractRegression's own
            // rule (a fresh measurement supersedes an earlier one), applied to the re-run's verdict.
            if (regressions.ContainsKey(outcome.TypePath))
                RetractRegression(outcome.TypePath,
                    $"a later sweep attempt measured it usable on this image ({outcome.Status})");
            return false;
        }

        // 🚨 A TIMEOUT IS NOT A VERDICT. The per-type budget elapsing means the sweep never got an
        // answer — it says nothing about whether the type builds. During a roll the baking pod and
        // the serving pod are two silos, and the sweep's shared-source resolution can time out
        // across that boundary (core #694), so a healthy type times out for reasons that have
        // nothing to do with it.
        //
        // Enabling the gate while timeouts counted as regressions stalled memex-cloud's rollout on
        // 2026-08-02: "7 NodeType(s) regressed on this image", with not a single CS#### diagnostic
        // in the pod log — every one was a SubscribeRequest timeout. The old image kept serving (no
        // outage), but self-update silently stopped advancing, which for an auto-updating fleet is
        // the worse failure.
        //
        // UpstreamUnevaluated is the SAME condition one hop downstream: the sweep never got an
        // answer about this type's upstream, so it has no answer about this type either. Without
        // it the leniency stopped at depth 1 — one timed-out shared source turned every
        // previously-healthy dependent into a gating UpstreamFailed and the 2026-08-02 stall came
        // straight back. "I don't know" has to propagate as "I don't know".
        //
        // Deliberately narrow: only the two no-answer statuses are reclassified. A CompileError is
        // Roslyn's verdict that the type is broken on this image, and an UpstreamFailed — a
        // dependent of a type that genuinely failed to compile — still gates; see
        // UpstreamFailedOnAPreviouslyHealthyType_AlsoGates for why that one is intentional.
        if (outcome.Status is PreWarmStatus.TimedOut or PreWarmStatus.UpstreamUnevaluated)
        {
            unevaluated[outcome.TypePath] = $"{outcome.Status}: {outcome.Detail ?? "(no detail)"}";
            return false;
        }

        // A CONTENT verdict is not an IMAGE verdict. NoSources means the type's declared source
        // queries no longer match anything on the mesh — its sources were deleted out from under
        // it (2026-08-10: four KmuBasics/* types whose course was re-installed under a new id,
        // the type nodes left behind, stalled memex-cloud's self-update across two images). No
        // image can change what a mesh query matches, so no rollout may be held hostage to it —
        // the same deploy-freeze rule as WasHealthyBeforeBake, arriving through content deletion
        // instead of an abandoned Error record. UpstreamContentBroken is the same condition one
        // hop downstream (the depth-1 rule, again).
        if (outcome.Status is PreWarmStatus.NoSources
                              or PreWarmStatus.DeclaredSourcesMissing
                              or PreWarmStatus.UpstreamContentBroken)
        {
            contentBroken[outcome.TypePath] = $"{outcome.Status}: {outcome.Detail ?? "(no detail)"}";
            return false;
        }

        // A RETIREMENT is not a regression either. The repository that owns the type stopped
        // carrying it: the node is gone (Removed — pruned once its instances were migrated, and a
        // sweep that enumerated it seconds earlier then compiles against nothing), or it is held
        // only for instances that have not been retyped yet (Retired). No image did that and no
        // rollout can undo it; gating on it held memex.systemorph.com's rollout on a type whose
        // node no longer existed (2026-09-08 20:31Z), with a recovery watch that could not observe
        // a recovery because there was nothing left to recover. See Retired.
        if (outcome.Status is PreWarmStatus.Retired or PreWarmStatus.Removed)
        {
            retired[outcome.TypePath] = $"{outcome.Status}: {outcome.Detail ?? "(no detail)"}";
            return false;
        }

        // No working build to regress FROM: pre-existing breakage, or the first bake of an instance
        // that has never built anything (DynamicTypePreWarmer.IsFirstBake, carried here as
        // HasRegressionBaseline, because no previous image is serving and refusing readiness would
        // protect nobody). Never gates — but it is RECORDED rather than dropped, because a failure
        // nobody can see is how a fresh portal ends up serving 503 with an empty health payload.
        //
        // 🚨 Classified LAST, after the three "not a verdict" buckets above, and the order is the
        // whole point: on a first bake EVERY outcome arrives with no baseline, so testing this
        // first would file each timeout, content deletion and retirement as "failed" — the one
        // reading that is never true of them. A timeout still means the sweep got no answer and a
        // retirement still means the repository dropped the type, whether or not anything was built
        // here before. This bucket therefore holds exactly what WOULD have gated had there been
        // something to regress from.
        // 🚨 Two independent facts, and either one alone means "nothing to regress from": the type
        // was already broken on the way in, or this instance has never built anything. They are NOT
        // one field — collapsing them made a never-built type report "was not healthy" to this gate
        // while the GO's own copy of the rule read it straight off the entry and said the opposite
        // (#4496). See PreWarmOutcome.HasRegressionBaseline.
        if (!outcome.HasRegressionBaseline || !outcome.WasHealthyBeforeBake)
        {
            withoutBaseline[outcome.TypePath] = $"{outcome.Status}: {outcome.Detail ?? "(no detail)"}";
            return false;
        }

        // 🚨 Memex#1155 — a per-package failure is an ERROR ON THAT TYPE, not a verdict on the image,
        // when the host declared so: record it, never gate. The type's own record carries
        // CompilationStatus.Error + CompilationError (written by the compile, through the admitted
        // publication gate), and an earlier loadable build for this framework keeps serving.
        if (!PackageFailuresRefuseReadiness)
        {
            errored[outcome.TypePath] = $"{outcome.Status}: {outcome.Detail ?? "(no detail)"}";
            return false;
        }

        lock (verdict)
        {
            regressions[outcome.TypePath] = $"{outcome.Status}: {outcome.Detail ?? "(no detail)"}";
            // A fresh verdict supersedes an earlier retraction of the SAME type: if it broke again
            // after recovering, the health payload must say "regressed", not "recovered".
            retracted.TryRemove(outcome.TypePath, out _);
            if (outcome.BlockedBy is { Length: > 0 } blocker)
                blockedBy[outcome.TypePath] = blocker;
            else
                blockedBy.TryRemove(outcome.TypePath, out _);
            Interlocked.Exchange(ref phase, (int)BakePhase.Regressed);
            detail = RegressedDetail();
        }
        return outcome.BlockedBy is null;
    }

    /// <summary>
    /// 🚨 A REGRESSION IS A MEASUREMENT, NOT A LABEL — retract it when the type it names is
    /// afterwards observed reaching a usable build ON THIS IMAGE.
    ///
    /// <para>This is NOT "completion is absolution", which <see cref="MarkComplete"/> still
    /// refuses: the sweep finishing proves nothing about a type that failed during it. This is the
    /// opposite direction — a LATER, BETTER measurement of the SAME type on the SAME image
    /// supersedes an earlier one. A type that compiles here cannot also be evidence that this image
    /// broke it, and the gate exists to stop a bad IMAGE.</para>
    ///
    /// <para><b>The incident this exists for (memex-cloud, 2026-08-11 11:04–11:12 UTC, issue
    /// #1214).</b> A gated pod refused readiness with four <c>Store/*</c> types "regressed" and
    /// CS0117 diagnostics naming <c>Localizer</c> members. Nothing was wrong with the image: the
    /// plugins repo had reverted a branch and the portal's plugin auto-update was applying that
    /// revert WHILE the bake compiled — <c>Store/Plugin/Source/Localizer</c> landed at 11:04:59
    /// (members gone) and its callers at 11:06:57. The bake, running 10:47→11:06, compiled against
    /// the gap between the two writes, so Roslyn's verdict described a source set that existed for
    /// roughly two minutes and never again.</para>
    ///
    /// <para>The platform itself already treats such a failure as provisional:
    /// <c>NodeTypeCompileParkRegistry.ShouldRetryForSourceChange</c> un-parks and recompiles a
    /// failed type the moment its source snapshot changes, so those four types went green seconds
    /// after the content converged. The ONLY thing that stayed broken was this record — latched,
    /// sticky, and never re-read — so the pod never became Ready and the rollout hung until a human
    /// noticed. Making the latch level-triggered on the truth it claims to represent is the fix;
    /// widening a timeout or ignoring CompileErrors would not be.</para>
    ///
    /// <para><b>It cannot launder a real regression.</b> The retraction is driven by the type
    /// reaching a usable build — a genuinely broken type never does, so a real compile error on a
    /// stable source set gates exactly as long as it did before: forever. No timer, no retry, no
    /// budget; the caller merely observes state the platform already publishes.</para>
    /// </summary>
    /// <param name="typePath">The NodeType whose regression is being retracted.</param>
    /// <param name="reason">Why — recorded in <see cref="Retracted"/> and the health payload.</param>
    /// <returns><c>true</c> if a regression was actually held for this type and has now been removed.</returns>
    public bool RetractRegression(string typePath, string reason)
        => Withdraw(typePath, reason, retracted);

    /// <summary>
    /// 🚨 A REGRESSION RECORDED ON A TYPE THAT HAS SINCE BEEN RETIRED IS WITHDRAWN — the counterpart
    /// of <see cref="RetractRegression"/> for the other way a standing verdict loses its basis.
    /// The recovery watch subscribes to the condemned type's node; when that node no longer exists
    /// (the repository pruned the type after its instances were migrated) the watch cannot ever see
    /// a fresh build, and "a watch that cannot observe a recovery must never be read as one" turned
    /// into "a rollout that can never proceed" (memex.systemorph.com, 2026-09-08 20:31:12Z). The
    /// verdict moves to <see cref="Retired"/> — it is not laundered into a recovery — and the
    /// derived verdicts cascade exactly as for a retraction: a dependent skipped because THIS type
    /// failed has no evidence left either.
    ///
    /// <para>It cannot mask a real regression: the caller establishes that the node is ABSENT
    /// (a listing that does not return it), never merely unreadable — an existing node whose read
    /// faults keeps its regression.</para>
    /// </summary>
    /// <param name="typePath">The NodeType whose regression is being withdrawn.</param>
    /// <param name="reason">Why — the evidence that the type was retired.</param>
    /// <returns><c>true</c> if a regression was actually held for this type and has now been moved.</returns>
    public bool RetireRegression(string typePath, string reason)
        => Withdraw(typePath, reason, retired);

    private bool Withdraw(string typePath, string reason, ConcurrentDictionary<string, string> into)
    {
        lock (verdict)
        {
            if (!regressions.TryRemove(typePath, out var was))
                return false;

            into[typePath] = $"{reason} (had been {was})";

            // 🚨 CASCADE THROUGH THE DERIVED VERDICTS. A dependent skipped as UpstreamFailed was
            // never compiled — its regression's ENTIRE evidence is "my upstream failed". With that
            // verdict withdrawn there is nothing left saying this type is broken, so it must be
            // withdrawn too; leaving it would keep the pod out of rotation on a claim whose basis
            // no longer exists. This is the same principle the Upstream* statuses already encode —
            // a derived verdict is only ever as strong as the one it derives from.
            //
            // Transitive (a dependent of a dependent), and terminating: each round removes at least
            // one entry from a finite, shrinking set.
            var cascade = new Queue<string>();
            cascade.Enqueue(typePath);
            while (cascade.Count > 0)
            {
                var blocker = cascade.Dequeue();
                foreach (var dependent in blockedBy
                             .Where(kv => string.Equals(
                                 kv.Value, blocker, StringComparison.OrdinalIgnoreCase))
                             .Select(kv => kv.Key)
                             .ToList())
                {
                    blockedBy.TryRemove(dependent, out _);
                    if (!regressions.TryRemove(dependent, out var derived))
                        continue;
                    retracted[dependent] = $"its blocker {blocker} was retracted (had been {derived})";
                    cascade.Enqueue(dependent);
                }
            }

            if (!regressions.IsEmpty)
            {
                // Still red on other types — only the wording changes.
                detail = RegressedDetail();
                return true;
            }

            // That was the last one. Where the gate lands depends on the terminal the sweep
            // ACTUALLY reached: mid-sweep it goes back to Running (still measuring); after a
            // faulted sweep it goes back to Faulted (the sweep still verified nothing — one fewer
            // regression does not turn an errored sweep into a successful one); after a clean
            // sweep, to the Complete verdict MarkComplete would have produced had this type never
            // failed.
            if (faultedMessage is { } fault)
            {
                Interlocked.Exchange(ref phase, (int)BakePhase.Faulted);
                detail = FaultedDetail(fault);
                return true;
            }

            if (completedMessage is not { } done)
            {
                Interlocked.Exchange(ref phase, (int)BakePhase.Running);
                detail = "the last recorded regression was retracted — sweep still running";
                return true;
            }

            Interlocked.Exchange(ref phase, (int)BakePhase.Complete);
            detail = CompleteDetail(done);
            return true;
        }
    }

    /// <summary>
    /// The sweep finished. A run that recorded a regression STAYS regressed — completion is not
    /// absolution. (What DOES absolve a single type is that type building on this image afterwards
    /// — see <see cref="RetractRegression"/>, which is a fresh measurement rather than an amnesty.)
    /// </summary>
    public void MarkComplete(string message)
    {
        lock (verdict)
        {
            // Remembered so a retraction arriving AFTER the sweep can land on the Complete verdict
            // this call would have produced, instead of leaving the pod stuck mid-sweep forever.
            completedMessage = message;
            // 🚨 #7066 — a sweep that COMPLETED after an earlier attempt faulted (a re-run once the
            // store was reachable again, MarkRerunning) measured what the faulted attempt could
            // not. The fault is superseded, so a retraction arriving later lands on Complete, not
            // back on the stale Faulted.
            faultedMessage = null;

            if (!regressions.IsEmpty)
            {
                detail = RegressedDetail();
                return;
            }

            Interlocked.Exchange(ref phase, (int)BakePhase.Complete);
            detail = CompleteDetail(message);
        }
    }

    /// <summary>
    /// 🚨 THE SWEEP ERRORED — it did not finish, and it did not prove anything. Records
    /// <see cref="BakePhase.Faulted"/>, which a readiness gate treats as NOT ready unless the
    /// operator has set <see cref="AllowUnprovenBake"/>.
    ///
    /// <para>This is the counterpart of <see cref="MarkComplete"/>, and calling THAT one here is
    /// the defect this method exists to remove: an enumeration that threw used to be reported as a
    /// clean, empty completion, so a pod that could not read a single NodeType went Complete →
    /// Healthy and took traffic having verified nothing.</para>
    ///
    /// <para>Note it is strictly WORSE-INFORMED than <see cref="BakePhase.Running"/>, which the
    /// health check already reports Unhealthy. A pod mid-sweep at least knows the sweep is going; a
    /// pod whose sweep errored knows less than that. Giving the better-informed state the worse
    /// verdict was internally inconsistent, not a policy.</para>
    ///
    /// <para>A standing regression WINS — same rule as <see cref="MarkComplete"/>. Both are
    /// non-ready, but "these named types regressed" is the more actionable payload, and a fault
    /// arriving afterwards must not erase evidence the sweep did manage to gather.</para>
    /// </summary>
    public void MarkFaulted(string message)
    {
        lock (verdict)
        {
            faultedMessage = message;

            if (!regressions.IsEmpty)
            {
                detail = RegressedDetail();
                return;
            }

            Interlocked.Exchange(ref phase, (int)BakePhase.Faulted);
            detail = FaultedDetail(message);
        }
    }

    /// <summary>
    /// 🚨 <b>THE ADOPTION VERDICT — "bake at build"</b> (owner directive, 2026-11-27). On an instance
    /// that does not compile at boot (<c>PreWarm:DynamicTypes</c> off — the default), the gate
    /// certifies a different fact than the sweep's: that every dynamic NodeType this image serves
    /// arrived as a bundle CI already built, and was ADOPTED. Compiling is not what is measured, so
    /// nothing is compiled; the report is the probe of the assembly store after the bundles were
    /// seeded.
    ///
    /// <para>The same population and the same exemptions the sweep's gate uses
    /// (<see cref="NodeTypeBakeReport.GateRelevant"/>): a type that was already broken, a first-ever
    /// bake (every type NeverBuilt, so no type has a working build to regress from - see
    /// <see cref="NodeTypeBakeEntry.HadWorkingBuild"/> and <see cref="DynamicTypePreWarmer.IsFirstBake"/>),
    /// and an image that has already served here never hold a roll. What is left is a type a prior image served and
    /// this image's CI did not deliver a build for — and that holds the roll, because lazily
    /// compiling it in production is exactly what the directive retires.</para>
    ///
    /// <para>Recorded as <see cref="BakePhase.Faulted"/> ("unproven"), never <see cref="BakePhase.Regressed"/>:
    /// nothing FAILED to compile, the proof is missing. So the existing operator hatch
    /// (<see cref="AllowUnprovenBake"/>) and the served-build witness (<see cref="ServedBefore"/>) apply
    /// unchanged, and a restart of an image that already served is never refused by it.</para>
    /// </summary>
    /// <param name="report">The adopt-only probe, taken after the bundles were seeded.</param>
    /// <param name="elapsed">How long the adoption took, for the detail line.</param>
    /// <returns><c>true</c> when the adoption proves the bake and the gate is Complete.</returns>
    public bool ApplyAdoption(NodeTypeBakeReport report, TimeSpan elapsed)
    {
        var gating = report.GateRelevant;
        var adopted = report.Entries.Count(e => !e.NeedsBake);
        if (gating.Count == 0)
        {
            MarkComplete(
                $"adopted the prebuilt bundles in {elapsed:hh\\:mm\\:ss} — adopted={adopted} "
                + $"uncovered={report.Pending.Count} of {report.Entries.Count} dynamic NodeType(s), nothing compiled");
            return true;
        }

        const int named = 10;
        var list = string.Join(", ", gating.Take(named).Select(e => $"{e.TypePath} ({e.State})"));
        if (gating.Count > named)
            list += $", …and {gating.Count - named} more";
        if (!PackageFailuresRefuseReadiness)
        {
            // Memex#1155: an uncovered package type does not hold the platform roll. Nothing is
            // compiled on this boot, so no verdict is stamped for it and no adoption stamp is
            // published for a bundle that was never adopted: the type compiles on first access
            // (the lazy path), where the compile watcher stamps Error with the diagnostics or the
            // named refusal when it cannot build.
            foreach (var e in gating)
                errored[e.TypePath] = $"{e.State}: no CI-built bundle adopted on this image";
            MarkComplete(
                $"adopted the prebuilt bundles in {elapsed:hh\\:mm\\:ss} — adopted={adopted} of "
                + $"{report.Entries.Count} dynamic NodeType(s); {gating.Count} not covered by a CI-built "
                + $"bundle on this image, left to Error / lazy build: {list}");
            return false;
        }
        MarkFaulted(
            $"{gating.Count} dynamic NodeType(s) have no CI-built bundle adopted on this image "
            + $"(adopted={adopted} of {report.Entries.Count}): {list}");
        return false;
    }

    /// <summary>
    /// 🚨 <b>The sweep is RE-RUNNING after an attempt that faulted on a transient store fault</b>
    /// (MeshWeaver#7066) — the store is reachable again, so the measurement the faulted attempt could
    /// not make is being made now, on this same pod. Before this, a <see cref="BakePhase.Faulted"/>
    /// sweep was final: nothing ran it again, and under the readiness-only policy nothing replaces a
    /// refused pod, so a 40-second database restart held one pod out of its Service for 74 minutes.
    ///
    /// <para><b>What the phase becomes depends on what the fault ALREADY granted</b>, because a
    /// re-run must never take a pod OUT of rotation that its fault left in it:</para>
    /// <list type="bullet">
    /// <item>A standing regression keeps <see cref="BakePhase.Regressed"/> — it is a measurement the
    /// re-run does not erase; its recovery watch retracts it if the type builds.</item>
    /// <item>A fault that grants readiness anyway (<see cref="AllowUnprovenBake"/>, or this image has
    /// served here — <see cref="ServedBefore"/>) stays <see cref="BakePhase.Faulted"/>, with the
    /// re-run named in the detail, until the re-run reaches its own terminal.</item>
    /// <item>Otherwise the pod is back to <see cref="BakePhase.Running"/>: still not ready (exactly as
    /// before the re-run) and now honestly "measuring" rather than "gave up", so its progress is named
    /// again through <see cref="MarkProgress"/>.</item>
    /// </list>
    ///
    /// <para>The fault is forgotten when the re-run starts, except on a pod the fault let serve: the
    /// re-run is now measuring, so a retraction arriving mid-re-run (a recovery watch, or the re-run
    /// itself measuring a regressed type usable) lands on <see cref="BakePhase.Running"/>, not back on
    /// a <see cref="BakePhase.Faulted"/> that would refuse the pod's publications while it measures. A
    /// pod the fault let serve keeps it, so a retraction there lands on the Faulted verdict that keeps
    /// it in rotation; <see cref="MarkComplete"/> clears it.</para>
    /// </summary>
    /// <param name="message">What is being re-run and why, in one sentence.</param>
    public void MarkRerunning(string message)
    {
        lock (verdict)
        {
            if (Phase is BakePhase.Faulted && ReadinessGranted)
            {
                detail = $"{FaultedDetail(faultedMessage ?? "the previous attempt faulted")} — {message}";
                return;
            }

            faultedMessage = null;
            if (!regressions.IsEmpty)
            {
                detail = RegressedDetail();
                return;
            }

            Interlocked.Exchange(ref phase, (int)BakePhase.Running);
            detail = message;
        }
    }

    /// <summary>
    /// The health payload while at least one regression stands. Names any RETRACTED regression
    /// too: on a pod that is still red, "these other types failed and then rebuilt" is exactly the
    /// signal that tells an operator they are looking at a content race rather than a bad image —
    /// hiding it until the gate happens to go green would withhold it precisely when it is needed.
    /// Caller holds <see cref="verdict"/>.
    /// </summary>
    private string RegressedDetail()
    {
        var head = $"{regressions.Count} NodeType(s) regressed on this image: "
            + string.Join(", ", regressions.Keys.OrderBy(k => k, StringComparer.Ordinal));
        var addenda = new List<string>(3);
        if (!retracted.IsEmpty)
            addenda.Add($"{retracted.Count} further regression(s) retracted after the type rebuilt "
                + "on this image — "
                + string.Join(", ", retracted.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!retired.IsEmpty)
            addenda.Add($"{retired.Count} retired by their repository (not a regression) — "
                + string.Join(", ", retired.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!withoutBaseline.IsEmpty)
            addenda.Add($"{withoutBaseline.Count} failed with no working build to regress from "
                + "(never built, already broken, built only by this or a newer image, or this image has "
                + "already served here) — "
                + string.Join(", ", withoutBaseline.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        return addenda.Count == 0
            ? head
            : $"{head} ({string.Join("; ", addenda)})";
    }

    /// <summary>
    /// The health payload for a sweep that ERRORED. It must never read like a clean result, so it
    /// leads with what is missing — the sweep did not finish — and only then reports the partial
    /// evidence it did collect, which is real and worth naming (a fault at type 200 of 240 still
    /// measured 199 types). Caller holds <see cref="verdict"/>.
    /// </summary>
    private string FaultedDetail(string message)
    {
        var head = $"bake NOT PROVEN — the sweep errored before it could verify this image: {message}";
        var addenda = new List<string>(6);
        if (!errored.IsEmpty)
            addenda.Add($"{errored.Count} at Error on this image (this verdict still refuses readiness) — "
                + string.Join(", ", errored.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!unevaluated.IsEmpty)
            addenda.Add($"{unevaluated.Count} not evaluated — "
                + string.Join(", ", unevaluated.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!contentBroken.IsEmpty)
            addenda.Add($"{contentBroken.Count} content-broken, sources missing — "
                + string.Join(", ", contentBroken.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!retired.IsEmpty)
            addenda.Add($"{retired.Count} retired by their repository (a pending or completed "
                + "retirement, not a regression) — "
                + string.Join(", ", retired.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!withoutBaseline.IsEmpty)
            addenda.Add($"{withoutBaseline.Count} failed with no working build to regress from "
                + "(never built, already broken, built only by this or a newer image, or this image has "
                + "already served here) — "
                + string.Join(", ", withoutBaseline.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!retracted.IsEmpty)
            addenda.Add($"{retracted.Count} regression(s) retracted after the type rebuilt on this "
                + "image — "
                + string.Join(", ", retracted.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        return addenda.Count == 0
            ? head
            : $"{head} ({string.Join("; ", addenda)})";
    }

    /// <summary>
    /// The health payload for a pod that may serve. Ready, but say so honestly: a type we could not
    /// evaluate is not a type we verified, a content-broken type is broken RIGHT NOW even though it
    /// must not stall the rollout, and a retracted regression means this pod DID record damage that
    /// later healed. Surfacing all three is what keeps "non-blocking" from becoming "invisible" — a
    /// silently-swallowed bucket is how a real problem would hide behind this leniency.
    /// Caller holds <see cref="verdict"/>.
    /// </summary>
    private string CompleteDetail(string message)
    {
        var addenda = new List<string>(6);
        if (!errored.IsEmpty)
            addenda.Add($"{errored.Count} at Error on this image, the roll proceeds — "
                + string.Join(", ", errored.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!unevaluated.IsEmpty)
            addenda.Add($"{unevaluated.Count} not evaluated — "
                + string.Join(", ", unevaluated.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!contentBroken.IsEmpty)
            addenda.Add($"{contentBroken.Count} content-broken, sources missing — "
                + string.Join(", ", contentBroken.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!retired.IsEmpty)
            addenda.Add($"{retired.Count} retired by their repository (a pending or completed "
                + "retirement, not a regression) — "
                + string.Join(", ", retired.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!withoutBaseline.IsEmpty)
            addenda.Add($"{withoutBaseline.Count} failed with no working build to regress from "
                + "(never built, already broken, built only by this or a newer image, or this image has "
                + "already served here) — "
                + string.Join(", ", withoutBaseline.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        if (!retracted.IsEmpty)
            addenda.Add($"{retracted.Count} regression(s) retracted after the type rebuilt on this "
                + "image — "
                + string.Join(", ", retracted.Keys.OrderBy(k => k, StringComparer.Ordinal)));
        return addenda.Count == 0
            ? message
            : $"{message} ({string.Join("; ", addenda)})";
    }
}

/// <summary>DI helper for the bake readiness gate.</summary>
///
/// <remarks>
/// Only the STATE lives in the framework. The <c>IHealthCheck</c> that surfaces it (its verdict on
/// <c>/ready</c>, its reading printed on <c>/health</c>) belongs to the host (see <c>Memex.Portal.Distributed.NodeTypeBakeHealthCheck</c>), which already
/// owns its probe wiring — that keeps the health-check package out of the framework's dependency
/// closure and lets a self-host surface the same state however it likes.
/// </remarks>
public static class NodeTypeBakeGateExtensions
{
    /// <summary>Config key a host reads to decide whether to gate readiness. Default: off.</summary>
    public const string EnabledConfigKey = "PreWarm:GateReadiness";

    /// <summary>
    /// The name a host registers the gate's health check under. It is a ROLL GATE (policy
    /// <c>bake-gate-readiness-only</c>): its verdict is read by the readiness probe alone and never
    /// by the startup probe, so a refusal stalls a roll and never kills a container. The portal's
    /// service defaults tag the registration of this name accordingly, whatever tags the host gave
    /// it.
    /// </summary>
    public const string HealthCheckName = "nodetype_bake";

    /// <summary>
    /// Config key declaring that a PER-PACKAGE NodeType failure refuses readiness
    /// (<see cref="NodeTypeBakeGateState.PackageFailuresRefuseReadiness"/>). Default: off (Memex#1155) —
    /// the roll proceeds and the failing types are left at <c>CompilationStatus.Error</c>. Set it
    /// <c>true</c> to restore the strict reading, where one regressed type stalls the roll.
    /// </summary>
    public const string PackageFailuresRefuseReadinessConfigKey = "PreWarm:PackageFailuresRefuseReadiness";

    /// <summary>
    /// Config key for the operator escape hatch: serve even when the bake could not be PROVEN
    /// (<see cref="BakePhase.Faulted"/> — the sweep errored rather than finding nothing). Default:
    /// off, i.e. an unproven bake refuses readiness.
    ///
    /// <para>The successor to the retired bake Job's <c>Bake:AllowEmpty</c>. Reach for it when a
    /// deployment must roll forward despite an environment that cannot answer the enumeration and
    /// you accept lazy compilation instead — never as a way to quiet a recurring fault, which is a
    /// defect to find. It cannot suppress a real regression; see
    /// <see cref="NodeTypeBakeGateState.AllowUnprovenBake"/>.</para>
    /// </summary>
    public const string AllowUnprovenBakeConfigKey = "PreWarm:AllowUnprovenBake";

    /// <summary>
    /// Registers the shared bake state. Safe and cheap to call unconditionally: the pre-warm hosted
    /// service writes to it whether or not anything gates on it, so the diagnostics are always there.
    ///
    /// <para>The gate's verdict is read by READINESS only (policy <c>bake-gate-readiness-only</c>),
    /// so the startup probe's budget no longer has to cover a bake: a baking or refusing pod stays
    /// alive and out of the Service. What must cover a cold bake instead is the rollout's
    /// <c>progressDeadlineSeconds</c> — ~2.4 s per NodeType, strictly sequential (measured
    /// 2026-08-10), ~10 minutes on the largest mesh we run — which the chart derives from
    /// <c>probes.rollGate.bakeSeconds</c> when the gate is armed; see MeshWeaver.Deploy <c>deploy/helm/values.yaml</c>.</para>
    /// </summary>
    /// <param name="gatesReadiness">
    /// Pass <c>true</c> ONLY when the host also registers a readiness check that consumes this state.
    /// It is what makes <see cref="NodeTypeBakeGateState.GatesReadiness"/> honest, and therefore what
    /// decides whether a recorded regression is reported as an enforced stall or as an unenforced
    /// warning. Defaulting to <c>false</c> keeps "registered" and "armed" separate: the diagnostics
    /// are always collected, the enforcement is opt-in, and the log never claims the latter from the
    /// former.
    /// </param>
    /// <param name="allowUnprovenBake">
    /// Operator override from <see cref="AllowUnprovenBakeConfigKey"/>: serve even when the sweep
    /// ERRORED and therefore proved nothing (<see cref="BakePhase.Faulted"/>). Defaults to
    /// <c>false</c> — an unproven bake is not a passed bake. It never relaxes a real regression.
    /// </param>
    public static IServiceCollection AddNodeTypeBakeGate(
        this IServiceCollection services,
        bool gatesReadiness = false,
        bool allowUnprovenBake = false)
    {
        services.AddSingleton(sp => new NodeTypeBakeGateState
        {
            GatesReadiness = gatesReadiness,
            AllowUnprovenBake = allowUnprovenBake,
            // Declared by the host (Memex#1155): absent means a package's failure is an Error on
            // that type and never a refusal. Only an explicit "true" restores the strict gate.
            PackageFailuresRefuseReadiness = string.Equals(
                sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()
                    ?[NodeTypeBakeGateExtensions.PackageFailuresRefuseReadinessConfigKey],
                "true", StringComparison.OrdinalIgnoreCase),
        });
        // 🚨 #3478 — the SAME verdict, now also gating MESH MEMBERSHIP and not merely traffic.
        // Registering the state as an IMeshAdmissionAuthority is what makes a refused pod inert
        // instead of silent-but-active: MeshPublicationGate reads this on every mesh-visible
        // publication, so a pod that fails its bake stamps no NodeType record and records no
        // module-set adoption. The gate itself is registered by AddMeshCatalog and is Unarmed
        // until an authority like this one joins, so a host that never calls this method behaves
        // exactly as it did before.
        services.AddSingleton<IMeshAdmissionAuthority>(
            sp => sp.GetRequiredService<NodeTypeBakeGateState>());
        services.TryAddSingleton(sp => new MeshPublicationGate(
            sp.GetServices<IMeshAdmissionAuthority>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<MeshPublicationGate>>()));
        return services;
    }
}
