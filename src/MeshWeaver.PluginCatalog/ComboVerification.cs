using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// The verdict of one combo verification: candidate image × the module set THIS instance runs.
/// </summary>
public enum ComboVerdictKind
{
    /// <summary>
    /// The combo could not be verified: a module could not be materialised at its recorded ref,
    /// the gate could not run, or it produced no structured evidence. 🚨 Deliberately distinct
    /// from <see cref="Red"/> — "we could not find out" must never read as "the candidate is
    /// broken", nor as "all clear". <see cref="ComboVerification.Caveats"/> names every reason.
    /// </summary>
    NotVerifiable,

    /// <summary>At least one module of the combo does not compile, render, or test green against
    /// the candidate. <see cref="ComboVerification.Modules"/> names every failing module —
    /// breadth-complete, never just the first.</summary>
    Red,

    /// <summary>Every module of the combo was materialised at its recorded ref and compiled,
    /// rendered, and tested green against the candidate image.</summary>
    Green,
}

/// <summary>One module's verification outcome within a <see cref="ComboVerification"/>.</summary>
public enum ModuleVerificationOutcome
{
    /// <summary>The gate never evaluated this module: it was refused or failed at assembly, the
    /// gate did not run, or the gate ran but did not discover it. Its
    /// <see cref="ModuleVerification.Failures"/> say why.</summary>
    NotVerified,

    /// <summary>The gate evaluated this module against the candidate and it failed —
    /// <see cref="ModuleVerification.Failures"/> carries every failing check.</summary>
    Failed,

    /// <summary>The module compiled, rendered, and its Tests area ran green against the
    /// candidate.</summary>
    Passed,
}

/// <summary>
/// One module of a verified combo: the manifest reference (module → resolved ref → content hash,
/// straight off <see cref="ModuleAssembly"/>) plus the gate's outcome for it. This is what lets the
/// verdict name its exact input — "these files, at this commit, hashed to this" — rather than "the
/// module, roughly".
/// </summary>
public sealed record ModuleVerification
{
    /// <summary>The module (mesh partition) this entry describes.</summary>
    public string ModuleId { get; init; } = "";

    /// <summary>The outcome.</summary>
    public ModuleVerificationOutcome Outcome { get; init; }

    /// <summary>The commit the module's fetch resolved to (the assembly manifest's
    /// <see cref="ModuleAssembly.ResolvedCommit"/>); null when it was never materialised.</summary>
    public string? ResolvedCommit { get; init; }

    /// <summary>The deterministic content hash of the materialised file set
    /// (<see cref="ModuleAssembly.ContentHash"/>); null when it was never materialised.</summary>
    public string? ContentHash { get; init; }

    /// <summary>How the materialised tree was pinned — carried through so a verdict on a
    /// <see cref="MaterializationPin.Moving"/> tree can never silently read as reproducible
    /// evidence.</summary>
    public MaterializationPin Pin { get; init; }

    /// <summary>
    /// Every failure recorded for this module — assembly refusals/failures when it never reached
    /// the gate, else the gate's failing checks (install, idempotence, per-NodeType
    /// compile/render/tests) with their diagnostics. Breadth-complete: all of them, never the
    /// first. Empty for <see cref="ModuleVerificationOutcome.Passed"/>.
    /// </summary>
    public ImmutableList<string> Failures { get; init; } = [];

    /// <summary>
    /// The gate's failing checks for this module that its SOURCE REPOSITORY declares as known debt
    /// (<see cref="ModuleAssembly.KnownDebt"/>, MeshWeaver#4413) — reported with their diagnostics,
    /// never counted against the candidate. A module whose every failure is listed here is
    /// <see cref="ModuleVerificationOutcome.Passed"/>; one failure that is not listed keeps it
    /// <see cref="ModuleVerificationOutcome.Failed"/>.
    /// </summary>
    public ImmutableList<string> KnownDebt { get; init; } = [];
}

/// <summary>
/// A module of the combo whose source folder no longer exists, so nothing about it can be
/// verified (<see cref="ComboVerification.RetiredModules"/>).
/// </summary>
public sealed record RetiredModule
{
    /// <summary>The module (mesh partition) this entry describes.</summary>
    public string ModuleId { get; init; } = "";

    /// <summary>The status — <see cref="ModuleAssemblyStatus.Retired"/>, an open-vocabulary
    /// value: a reader that meets one it does not know reports it as stated.</summary>
    public string Status { get; init; } = ModuleAssemblyStatus.Retired;

    /// <summary>The repository the module's folder was looked for in.</summary>
    public string? RepositoryUrl { get; init; }

    /// <summary>The speaking reason: where the folder was looked for and not found.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// The recorded verdict of verifying ONE candidate image against THIS instance's combo — the
/// record the Candidate Release Protocol's item "report the verdict where an admin looks" lands on
/// <c>Admin/UpdatePolicy</c> (<c>UpdatePolicyContent.ComboVerifications</c>). Produced by
/// <see cref="InstanceComboVerifier"/> / <c>mw-combo-verify</c>.
/// </summary>
public sealed record ComboVerification
{
    /// <summary>The candidate's image TAG (e.g. <c>3.0.0-ci.51</c>) — the key the admin surface
    /// joins against the poller's <c>LatestAvailableTag</c>.</summary>
    public string CandidateTag { get; init; } = "";

    /// <summary>The full image reference the gate ran (<c>registry/repo:tag</c>).</summary>
    public string? ImageRef { get; init; }

    /// <summary>The image digest the verification actually ran against. A tag can be re-pushed;
    /// the digest is the identity of what was verified.
    ///
    /// <para>🚨 For a MULTI-ARCH image this is the manifest LIST digest, which names every
    /// architecture — while one gate run executes exactly ONE of them. Read it together with
    /// <see cref="VerifiedPlatform"/>; on its own it claims more than the run tested.</para></summary>
    public string? ImageDigest { get; init; }

    /// <summary>
    /// The docker platform (<c>linux/amd64</c>, <c>linux/arm64</c>) this verdict is ABOUT: for a
    /// <see cref="ComboVerdictKind.Green"/> or <see cref="ComboVerdictKind.Red"/> the architecture
    /// the gate executed, and for a <see cref="ComboVerdictKind.NotVerifiable"/> the one it was
    /// asking for when it could not get an answer. Null when no gate run reached docker at all —
    /// the combo never assembled, or the orchestration faulted.
    ///
    /// <para>🚨 THE VERDICT IS ABOUT THIS ARCHITECTURE AND NO OTHER. The amd64 and arm64 variants
    /// of one image carry genuinely different bytes (they resolve different framework build
    /// identities — see the bake lane in <c>main-cd.yml</c>), so a Green resolved on one says
    /// nothing about the other. Recorded because <see cref="ImageDigest"/> alone cannot express
    /// it: docker reports the manifest LIST digest for both.</para>
    /// </summary>
    public string? VerifiedPlatform { get; init; }

    /// <summary>When the verification ran (UTC).</summary>
    public DateTimeOffset VerifiedAt { get; init; }

    /// <summary>The <see cref="InstanceCombo.ReadAt"/> of the combo snapshot this verdict is
    /// about. A sync landing later moves a ref — the verdict names which read it verified.</summary>
    public DateTimeOffset ComboReadAt { get; init; }

    /// <summary>The verdict.</summary>
    public ComboVerdictKind Verdict { get; init; }

    /// <summary>Every module of the combo with its manifest reference and outcome —
    /// breadth-complete, one entry per module, so one broken module never hides another.</summary>
    public ImmutableList<ModuleVerification> Modules { get; init; } = [];

    /// <summary>
    /// Everything that makes this verdict less than a complete, reproducible statement: the
    /// combo's own caveats (<see cref="InstanceCombo.Caveats"/>), modules pinned to moving refs,
    /// gate-level problems (no structured report, a fatal error). 🚨 A surface rendering this
    /// verdict MUST surface these — a partial answer that reads as a healthy one is the failure
    /// this whole protocol exists to prevent.
    /// </summary>
    public ImmutableList<string> Caveats { get; init; } = [];

    /// <summary>
    /// The modules this instance carries whose source folder has been RETIRED — reported as
    /// <b>retired, not verifiable</b> (<see cref="ModuleAssemblyStatus.Retired"/>), and, under policy
    /// <c>record-served-commit-on-install</c> (MeshWeaver#3848), NOT failing the verification: they are absent from
    /// <see cref="Modules"/>, so they neither turn a verdict Red nor make it NotVerifiable.
    ///
    /// <para>A SEPARATE list rather than a new <see cref="ModuleVerificationOutcome"/> member on
    /// purpose: a portal still running an older image deserializes this verdict when the build
    /// posts it, and an unknown enum member would refuse the whole verdict there, while an unknown
    /// property is simply ignored. Empty on a verdict produced before the decision.</para>
    /// </summary>
    public ImmutableList<RetiredModule> RetiredModules { get; init; } = [];

    /// <summary>The failing modules, for reporting surfaces.</summary>
    [JsonIgnore]
    public ImmutableList<ModuleVerification> FailedModules =>
        [.. Modules.Where(m => m.Outcome == ModuleVerificationOutcome.Failed)];

    /// <summary>Largest text, in characters, one failure or caveat line carries to the instance
    /// (the "cut" note included).</summary>
    public const int MaxLineLength = 2000;

    /// <summary>Most failure lines one module (and most caveats the verdict) carries to the instance.</summary>
    public const int MaxLinesPerList = 100;

    /// <summary>Largest serialized verdict, in characters, that is sent to the landing route.</summary>
    public const int MaxLandedSize = 1_000_000;

    private static readonly (int Lines, int Length)[] BoundTiers =
        [(MaxLinesPerList, MaxLineLength), (20, 500), (5, 200), (1, 120)];

    /// <summary>
    /// This verdict bounded for LANDING (MeshWeaver#4413). The gate's per-check diagnostics are
    /// unbounded text (a Red slot printed 391,424 lines), and the instance's landing route refuses
    /// an oversized body with HTTP 413 — so the verdict that said the candidate was Red was itself
    /// never recorded. Every list is cut to at most <see cref="MaxLinesPerList"/> lines of
    /// <see cref="MaxLineLength"/> characters, and the cut SAYS how much it dropped. Because a combo
    /// with many modules multiplies that, the whole verdict is also held under
    /// <see cref="MaxLandedSize"/>: the per-list limits tighten tier by tier until it fits. Kind,
    /// outcomes and the module set are never touched.
    /// </summary>
    public ComboVerification BoundedForLanding()
    {
        var bounded = this;
        foreach (var (lines, length) in BoundTiers)
        {
            bounded = this with
            {
                Caveats = Bound(Caveats, lines, length),
                Modules = [.. Modules.Select(m => m with
                {
                    Failures = Bound(m.Failures, lines, length),
                    KnownDebt = Bound(m.KnownDebt, lines, length),
                })],
            };
            if (System.Text.Json.JsonSerializer.Serialize(bounded).Length <= MaxLandedSize)
                break;
        }
        return bounded;
    }

    private static ImmutableList<string> Bound(ImmutableList<string> lines, int maxLines, int maxLength)
    {
        var kept = lines.Take(maxLines).Select(l => CutLine(l, maxLength)).ToList();
        if (lines.Count > maxLines)
            kept.Add(CutLine($"… [{lines.Count - maxLines} more line(s) cut to keep the verdict landable]", maxLength));
        return [.. kept];
    }

    private static string CutLine(string line, int maxLength)
    {
        if (line.Length <= maxLength)
            return line;
        var note = $" … [{line.Length} chars, cut]";
        return line[..Math.Max(0, maxLength - note.Length)] + note;
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
//  The gate run — what came back from executing mw-plugin-test inside the image
// ═══════════════════════════════════════════════════════════════════════════════

/// <summary>
/// What one execution of <c>mw-plugin-test</c> inside the candidate image produced. The docker
/// orchestration is a seam (<see cref="InstanceComboVerifier"/> takes a run delegate), so tests
/// exercise the folding with fakes and never need docker.
/// </summary>
public sealed record CandidateGateRun
{
    /// <summary>The tester's exit code; null when the container could not be run at all
    /// (<see cref="Error"/> says why).</summary>
    public int? ExitCode { get; init; }

    /// <summary>The image digest the run resolved (repo digest, else the local image id). For a
    /// multi-arch reference this is the manifest LIST digest — <see cref="Platform"/> is what says
    /// which architecture inside it actually ran.</summary>
    public string? ImageDigest { get; init; }

    /// <summary>
    /// The docker platform every call of this run was PINNED to (<c>linux/amd64</c>) — the
    /// platform ATTEMPTED, not a claim that a container started. It is set on the failure paths
    /// too (a pull denied, a pull that timed out), and deliberately: "could not pull the amd64
    /// bytes" is only legible if the run says which platform it was asking for.
    ///
    /// <para>Null only when the run never reached the docker seam at all — the gate orchestration
    /// itself faulted (<see cref="InstanceComboVerifier"/> folds that into its own
    /// <see cref="Error"/>), or a test handed in a fake that set none.</para>
    /// </summary>
    public string? Platform { get; init; }

    /// <summary>The structured report the tester wrote (<see cref="GateRunReport.FileName"/>),
    /// when it did. Null when the run produced none — an older tester without <c>--report</c>, or
    /// a crash — in which case the verdict is <see cref="ComboVerdictKind.NotVerifiable"/>, never
    /// a guess parsed out of log text.</summary>
    public GateRunReport? Report { get; init; }

    /// <summary>The tail of the run's combined output, for diagnostics.</summary>
    public string LogTail { get; init; } = "";

    /// <summary>An orchestration-level failure (docker missing, pull denied, timeout) — the
    /// container never ran to a verdict.</summary>
    public string? Error { get; init; }
}

/// <summary>Outcome of one gate check in the structured report — the wire twin of the tester's
/// internal <c>CheckOutcome</c>.</summary>
public enum GateRunOutcome
{
    /// <summary>The check passed.</summary>
    Passed,

    /// <summary>
    /// The check produced a NEGATIVE verdict — a compiler diagnostic, an error control, a red
    /// test. A CONTENT failure: the reader fixes the source.
    /// </summary>
    Failed,

    /// <summary>The check does not apply (e.g. the type declares no Tests area).</summary>
    Skipped,

    /// <summary>
    /// NO VERDICT: the check never produced an answer within its budget (a timeout, a wedge). It
    /// fails the run — an unjudged check is not a passing one — but it is NOT a diagnostic, and a
    /// consumer must not report it as one.
    ///
    /// <para>🚨 Appended, never inserted: the members before it keep their ordinals, so a report
    /// written by an older tester still deserializes correctly. Introduced with #2454/#2463, where
    /// a 300s "no terminal compile status" timeout was reported as <see cref="Failed"/> and
    /// annotated as a public-API break on a PR that contained no C# at all.</para>
    /// </summary>
    Inconclusive,

    /// <summary>
    /// The WORK SUCCEEDED and the mesh failed to RECORD it — the run consumed a bake that carries
    /// this type's assembly, so the compile is proven by bytes, and only the mesh-side status
    /// write was lost (a <c>MergeGuard</c> stale/reordered refusal, a hub disposed with the write
    /// in flight). INFRASTRUCTURE, never content.
    /// </summary>
    Unrecorded,
}

/// <summary>
/// The structured report <c>mw-plugin-test --report</c> writes — the wire contract between the
/// tester (which runs INSIDE the candidate image) and the verifier (which runs outside it). Owned
/// here, next to the verdict types that consume it, and referenced by the tester so both sides
/// compile against the same shape; <c>GateRunReportContractTest</c> pins the round-trip.
/// </summary>
public sealed record GateRunReport
{
    /// <summary>The file name the tester writes at the verified root (a plain file — never a
    /// top-level folder, so package discovery cannot mistake it for a module).</summary>
    public const string FileName = "combo-gate-report.json";

    /// <summary>A fatal error outside any single package (discovery, mesh boot); null when the
    /// run reached per-package verdicts.</summary>
    public string? FatalError { get; init; }

    /// <summary>Per-package results, in install order.</summary>
    public ImmutableList<GateRunPackage> Packages { get; init; } = [];
}

/// <summary>One package's (module's) gate results in a <see cref="GateRunReport"/>.</summary>
public sealed record GateRunPackage
{
    /// <summary>The package id — its top-level folder, which for an assembled combo is the
    /// module id.</summary>
    public string Id { get; init; } = "";

    /// <summary>Total nodes the package carried.</summary>
    public int NodeCount { get; init; }

    /// <summary>Install failure detail; null when the install succeeded.</summary>
    public string? InstallError { get; init; }

    /// <summary>
    /// Why a CLOSED image holds this package rather than installing it — the instance's own
    /// standing hold (<see cref="InstanceAutoRegistrationService.StandingTypeSetHold"/>). Null
    /// when the package installed or failed. Not a failure: the verifier reports it as a caveat
    /// naming the module, never as a judged pass (MeshWeaver#4413). Additive on the wire: a
    /// verifier that predates it reads the package as installed with nothing failing.
    /// </summary>
    public string? HeldReason { get; init; }

    /// <summary>Re-install idempotence failure detail; null when the re-install wrote nothing.</summary>
    public string? IdempotenceError { get; init; }

    /// <summary>
    /// Content-asset failure detail: the package's committed <c>content/**</c> binaries were not
    /// published into its root's content collection, or were published and cannot be read back
    /// through the content route. Null when every asset it carries is being served (and when it
    /// carries none). See <c>PackageInstaller.ContentPublication</c> — issue #3424.
    /// </summary>
    public string? ContentError { get; init; }

    /// <summary>Per-NodeType gate results.</summary>
    public ImmutableList<GateRunNodeType> NodeTypes { get; init; } = [];

    /// <summary>True when the install, the idempotence pin, and every NodeType check passed.</summary>
    [JsonIgnore]
    public bool Success =>
        InstallError is null
        && IdempotenceError is null
        && ContentError is null
        && NodeTypes.All(t => t.Success);
}

/// <summary>One NodeType's gate results in a <see cref="GateRunReport"/>.</summary>
public sealed record GateRunNodeType
{
    /// <summary>The NodeType node's mesh path (e.g. <c>Edu/CourseInvite</c>).</summary>
    public string Path { get; init; } = "";

    /// <summary>The terminal compile state's name, when the type had something to compile.</summary>
    public string? CompilationStatus { get; init; }

    /// <summary>The compile check.</summary>
    public GateRunOutcome Compile { get; init; } = GateRunOutcome.Skipped;

    /// <summary>Roslyn diagnostics / error detail when <see cref="Compile"/> failed.</summary>
    public string? CompileDetail { get; init; }

    /// <summary>The default-area render check.</summary>
    public GateRunOutcome Render { get; init; } = GateRunOutcome.Skipped;

    /// <summary>Failure detail when <see cref="Render"/> failed.</summary>
    public string? RenderDetail { get; init; }

    /// <summary>The <c>Tests</c> layout-area execution check.</summary>
    public GateRunOutcome Tests { get; init; } = GateRunOutcome.Skipped;

    /// <summary>The Tests verdict detail (the pass/fail summary, or the red rows).</summary>
    public string? TestsDetail { get; init; }

    /// <summary>
    /// True when no check failed. 🚨 Every non-passing, non-skipped outcome fails — never
    /// <c>!= Failed</c>, which silently admits each member added after
    /// <see cref="GateRunOutcome.Failed"/> and would have made a run that judged NOTHING report as
    /// a clean pass to the combo verifier.
    /// </summary>
    [JsonIgnore]
    public bool Success => !Fails(Compile) && !Fails(Render) && !Fails(Tests);

    /// <summary>Whether <paramref name="outcome"/> fails the run.</summary>
    private static bool Fails(GateRunOutcome outcome) =>
        outcome is GateRunOutcome.Failed
            or GateRunOutcome.Inconclusive
            or GateRunOutcome.Unrecorded;
}
