using System.Collections.Immutable;
using System.Reactive.Linq;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Step 3 of the Candidate Release Protocol's instance gate: verify a CANDIDATE image against the
/// combo THIS instance runs, and fold the evidence into one <see cref="ComboVerification"/> verdict.
///
/// <para>Composes the two prior steps and the existing gate: the combo (as
/// <see cref="InstanceComboReader"/> states it) is materialised by
/// <see cref="InstanceComboAssembler"/> into the repo-root layout <c>mw-plugin-test</c> takes, the
/// tester is executed INSIDE the candidate image over that root (the docker orchestration is a
/// seam — a delegate — so the folding is testable without docker), and the outcome lands as a
/// verdict that names its exact input: every module with its resolved ref and content hash.</para>
///
/// <para><b>Failure semantics — the three verdicts.</b> <see cref="ComboVerdictKind.Green"/> means
/// every module materialised at its recorded ref AND compiled, rendered, and tested green against
/// the candidate. <see cref="ComboVerdictKind.Red"/> means the gate ran and at least one module
/// failed — breadth-complete, every failing module named. <see cref="ComboVerdictKind.NotVerifiable"/>
/// means the question could not be answered: a module could not be materialised (a moving ref, a
/// fetch failure, an incomplete combo), the gate could not run, or it produced no structured
/// evidence. 🚨 The three are never conflated — "we could not find out" must not read as either
/// "broken" or "all clear", which is the false-confidence failure this protocol exists to
/// prevent.</para>
///
/// <para>Reactive end to end; cold — <c>Verify</c> runs on Subscribe. See
/// <c>Doc/Architecture/CandidateReleaseProtocol</c>.</para>
/// </summary>
public sealed class InstanceComboVerifier
{
    private readonly InstanceComboAssembler assembler;
    private readonly Func<string, string, IObservable<CandidateGateRun>> runGate;
    private readonly ILogger? logger;

    /// <summary>
    /// Creates a verifier over an assembler and a gate seam.
    /// </summary>
    /// <param name="assembler">Materialises the combo into the work root (its fetch seam carries
    /// the repo access).</param>
    /// <param name="runGate">Executes <c>mw-plugin-test &lt;root&gt; --report …</c> INSIDE the
    /// candidate image: (imageRef, workRoot) → one <see cref="CandidateGateRun"/>. Production
    /// wires the docker orchestration in <c>mw-combo-verify</c>; tests hand in a fake. Expected
    /// failures (pull denied, timeout) are reported via <see cref="CandidateGateRun.Error"/>; an
    /// OnError is folded the same way rather than killing the run.</param>
    /// <param name="logger">Diagnostics.</param>
    public InstanceComboVerifier(
        InstanceComboAssembler assembler,
        Func<string, string, IObservable<CandidateGateRun>> runGate,
        ILogger? logger = null)
    {
        this.assembler = assembler;
        this.runGate = runGate;
        this.logger = logger;
    }

    /// <summary>
    /// Verifies <paramref name="imageRef"/> against <paramref name="combo"/>. Cold — subscribe to
    /// run. Emits one <see cref="ComboVerificationRun"/> (assembly report + gate run + verdict),
    /// then completes; per-module problems are entries, never faults, so the caller always learns
    /// everything that went wrong.
    ///
    /// <para>The gate is executed ONLY when every module materialised with a discoverable root —
    /// a gate over a partial set would read as though it verified the instance, the same refusal
    /// the assembler itself makes for incomplete combos.</para>
    /// </summary>
    /// <param name="combo">The instance's combo, as the reader stated it.</param>
    /// <param name="imageRef">The candidate image reference (<c>registry/repo:tag</c>).</param>
    /// <param name="workRoot">The directory the combo is materialised into and the gate runs
    /// over.</param>
    /// <param name="candidateTag">The candidate TAG the verdict is keyed by; derived from
    /// <paramref name="imageRef"/> when omitted.</param>
    public IObservable<ComboVerificationRun> Verify(
        InstanceCombo combo, string imageRef, string workRoot, string? candidateTag = null) =>
        assembler.Assemble(combo, workRoot)
            .SelectMany(assembly => VerifyAssembled(assembly, imageRef, workRoot, candidateTag));

    /// <summary>
    /// Verifies <paramref name="imageRef"/> over a combo that is ALREADY materialised in
    /// <paramref name="workRoot"/> — the second half of <see cref="Verify"/>, for a caller that
    /// assembled first to decide the verdict before it paid for anything the gate needs (the
    /// candidate images, the composed host, the sealed modules; MeshWeaver#4413, saving R2 of
    /// <c>Doc/Architecture/CiProfile2026-11</c>). Cold — subscribe to run.
    ///
    /// <para>Runs the gate ONLY when <see cref="DecideBeforeGate"/> leaves the question open, so the
    /// verdict is the one <see cref="Verify"/> would have produced over the same assembly.</para>
    /// </summary>
    /// <param name="assembly">The assembly manifest the materialisation in
    /// <paramref name="workRoot"/> wrote.</param>
    /// <param name="imageRef">The candidate image reference (<c>registry/repo:tag</c>).</param>
    /// <param name="workRoot">The directory the combo was materialised into.</param>
    /// <param name="candidateTag">The candidate TAG the verdict is keyed by; derived from
    /// <paramref name="imageRef"/> when omitted.</param>
    public IObservable<ComboVerificationRun> VerifyAssembled(
        ComboAssemblyReport assembly, string imageRef, string workRoot, string? candidateTag = null) =>
        // Cold, like Verify: nothing is decided and no gate is started until Subscribe.
        Observable.Defer(() =>
        {
            var tag = string.IsNullOrWhiteSpace(candidateTag) ? TagOf(imageRef) : candidateTag;
            if (DecideBeforeGate(assembly, imageRef, tag) is { } decided)
            {
                logger?.LogWarning(
                    "[ComboVerify] not running the gate for {Tag}: the combo does not assemble into a "
                    + "gate-runnable root ({Verdict}).", tag, decided.Verdict.Verdict);
                return Observable.Return(decided);
            }
            return runGate(imageRef, workRoot)
                // An unexpected OnError from the orchestration is evidence of nothing about the
                // candidate — fold it as an orchestration error (NotVerifiable), never a crash.
                .Catch((Exception ex) => Observable.Return(new CandidateGateRun
                {
                    Error = $"the gate orchestration faulted: {ex.Message}",
                }))
                .Select(gate => new ComboVerificationRun
                {
                    Assembly = assembly,
                    Gate = gate,
                    Verdict = Fold(tag, imageRef, assembly, gate, ImmutableList<string>.Empty),
                });
        });

    /// <summary>
    /// 🚨 THE UP-FRONT CLASSIFIER — the verdict that is already decided by the assembly alone,
    /// before any gate input exists. Returns the <see cref="ComboVerdictKind.NotVerifiable"/> run
    /// when the combo did not assemble into a root the gate can run over (a whole-run refusal, a
    /// module refused or failed to materialise, a materialised module without an
    /// <c>index.json</c> root, or nothing but retired modules); returns <c>null</c> when the gate
    /// must run, because only the gate can answer.
    ///
    /// <para>Pure: the same fold <see cref="Verify"/> always applied when it skipped the gate, so
    /// deciding it EARLIER changes no verdict. It can never yield <see cref="ComboVerdictKind.Green"/>
    /// or <see cref="ComboVerdictKind.Red"/> — a doomed question is NotVerifiable, and nothing that
    /// did not run the gate may say the candidate passed or failed.</para>
    ///
    /// <para>🚨 A RETIRED module dooms nothing: it is reported and folded out
    /// (<see cref="ComboVerification.RetiredModules"/>), so an instance that carries retired packages
    /// beside materialised ones still reaches the gate. Measured 2026-11-14 (job 132432200108): the
    /// slot that carried six retired packages read NotVerifiable because its GATE RUN exceeded the
    /// budget, not because of them.</para>
    /// </summary>
    /// <param name="assembly">The assembly manifest.</param>
    /// <param name="imageRef">The candidate image reference the verdict names.</param>
    /// <param name="candidateTag">The candidate TAG the verdict is keyed by.</param>
    public static ComboVerificationRun? DecideBeforeGate(
        ComboAssemblyReport assembly, string imageRef, string candidateTag)
    {
        var undiscoverable = assembly.Success
            ? assembly.Modules
                .Where(m => m.Status == ModuleAssemblyStatus.Materialized && !m.DeclaresRoot)
                .Select(m => m.ModuleId).ToImmutableList()
            : ImmutableList<string>.Empty;
        if (assembly.Success && undiscoverable.Count == 0)
            return null;
        return new ComboVerificationRun
        {
            Assembly = assembly,
            Verdict = Fold(candidateTag, imageRef, assembly, gate: null, undiscoverable),
        };
    }

    /// <summary>The tag of an image reference: what follows the last <c>:</c> after the last
    /// <c>/</c>, with any <c>@digest</c> stripped; <c>latest</c> when the ref names none.</summary>
    public static string TagOf(string imageRef)
    {
        var at = imageRef.IndexOf('@');
        var withoutDigest = at >= 0 ? imageRef[..at] : imageRef;
        var colon = withoutDigest.LastIndexOf(':');
        return colon > withoutDigest.LastIndexOf('/') ? withoutDigest[(colon + 1)..] : "latest";
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  Folding — pure, and where every failure-semantics decision lives
    // ══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Folds the assembly report and the gate run into the verdict. Pure and deterministic (up to
    /// <see cref="ComboVerification.VerifiedAt"/>), so the failure semantics are pinned by unit
    /// tests with fakes.
    /// </summary>
    /// <param name="candidateTag">The tag the verdict is keyed by.</param>
    /// <param name="imageRef">The image reference the gate ran (or would have run).</param>
    /// <param name="assembly">The combo assembly's manifest.</param>
    /// <param name="gate">The gate run; null when it was never executed.</param>
    /// <param name="undiscoverable">Materialised modules without an <c>index.json</c> root — the
    /// gate cannot discover them, so it was not run.</param>
    internal static ComboVerification Fold(
        string candidateTag,
        string imageRef,
        ComboAssemblyReport assembly,
        CandidateGateRun? gate,
        ImmutableList<string> undiscoverable)
    {
        var caveats = ImmutableList.CreateBuilder<string>();
        caveats.AddRange(assembly.ComboCaveats);
        foreach (var moving in assembly.Modules.Where(m => m.Pin == MaterializationPin.Moving))
            caveats.Add(
                $"'{moving.ModuleId}' was materialised from a MOVING ref — this verdict is about "
                + "the content the run happened to fetch, and a later run can resolve differently.");
        // A divergence read at a MOVING ref is the sync-past-the-install case. One read at the
        // install record's own commit (ExactCommit) cannot be: the commit does not move, and that
        // entry's own error already names the diagnosis — blaming a later sync would contradict it.
        foreach (var diverged in assembly.Modules.Where(m => m.ModuleVersionMatches == false
                     && m.Pin != MaterializationPin.ExactCommit))
            caveats.Add(
                $"'{diverged.ModuleId}' has diverged from its install record (the space synced past "
                + $"the install: recorded {diverged.RecordedModuleVersion}, fetched "
                + $"{diverged.FetchedModuleVersion}).");

        // 🚨 Retired modules (MeshWeaver#3848, policy `record-served-commit-on-install`) are reported
        // on their own list and folded NOWHERE else: their source folder is gone, so they can be neither
        // verified nor failed — counting them as NotVerified would hold every verdict of an
        // instance that ever installed one at NotVerifiable forever.
        var retired = assembly.RetiredModules
            .Select(m => new RetiredModule
            {
                ModuleId = m.ModuleId,
                Status = m.Status,
                RepositoryUrl = m.RepositoryUrl,
                Reason = m.Error,
            })
            .ToImmutableList();
        var live = assembly with
        {
            Modules = [.. assembly.Modules.Where(m => m.Status != ModuleAssemblyStatus.Retired)],
        };

        var modules = gate?.Report is { FatalError: null } report && gate.Error is null
            ? FoldModulesFromGate(live, report, caveats)
            : FoldModulesWithoutGateEvidence(live, undiscoverable);

        var verdict = DecideVerdict(live, gate, modules, caveats);

        return new ComboVerification
        {
            CandidateTag = candidateTag,
            ImageRef = imageRef,
            ImageDigest = gate?.ImageDigest,
            // 🚨 Carried so a Green can never claim more than it ran. ImageDigest is the manifest
            // LIST digest for a multi-arch ref — it names both architectures while the gate
            // executed one — so the platform is the half that makes the verdict honest.
            VerifiedPlatform = gate?.Platform,
            VerifiedAt = DateTimeOffset.UtcNow,
            ComboReadAt = assembly.ComboReadAt,
            Verdict = verdict,
            Modules = modules,
            Caveats = caveats.ToImmutable(),
            RetiredModules = retired,
        };
    }

    /// <summary>Every module folded against the gate's structured report — the only path that can
    /// yield <see cref="ModuleVerificationOutcome.Passed"/> or
    /// <see cref="ModuleVerificationOutcome.Failed"/>.</summary>
    private static ImmutableList<ModuleVerification> FoldModulesFromGate(
        ComboAssemblyReport assembly, GateRunReport report, ImmutableList<string>.Builder caveats)
    {
        var packages = report.Packages.ToImmutableDictionary(
            p => p.Id, p => p, StringComparer.OrdinalIgnoreCase);

        var modules = assembly.Modules
            .Select(module =>
            {
                var entry = BaseEntry(module);
                if (!packages.TryGetValue(module.ModuleId, out var package))
                    // The gate ran but never saw this module — that is "not verified", never
                    // "passed by omission".
                    return entry with
                    {
                        Outcome = ModuleVerificationOutcome.NotVerified,
                        Failures =
                        [
                            "the gate did not discover this module (its folder produced no "
                            + "package) — nothing about it was verified.",
                        ],
                    };
                // 🚨 A failure the module's source repository DECLARES as known debt is held to that
                // repository's own gate standard (MeshWeaver#4413): reported, not counted. Matched on
                // exact (scope, check), like the tester's ratchet — a failure the list does not
                // name is still a failure, and the debt of one NodeType excuses no other.
                var debt = module.KnownDebt
                    .Select(line => line.Split(' ', 2))
                    .Where(parts => parts.Length == 2)
                    .Select(parts => (Scope: parts[0], Check: parts[1]))
                    .ToImmutableList();
                // A package a CLOSED image holds (MeshWeaver#4413) is what the instance itself
                // does with it — not a failure of the candidate, and named so nobody reads the
                // module as judged.
                if (package.HeldReason is not null)
                    caveats.Add(
                        $"'{module.ModuleId}' is held by this closed image, not installed and not "
                        + $"judged: {package.HeldReason}.");
                var all = FailuresOf(package);
                var tolerated = all.Where(f => debt.Any(d =>
                        string.Equals(d.Scope, f.Scope, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(d.Check, f.Check, StringComparison.OrdinalIgnoreCase)))
                    .ToImmutableList();
                var failures = all.Where(f => !tolerated.Contains(f)).Select(f => f.Line).ToImmutableList();
                if (tolerated.Count > 0)
                    caveats.Add(
                        $"'{module.ModuleId}' has {tolerated.Count} failing check(s) its source "
                        + $"repository declares as known debt in {ComboKnownDebt.FileName} at "
                        + $"{module.ResolvedCommit} ({string.Join(", ", tolerated.Select(f => $"{f.Scope} {f.Check}"))}) "
                        + "— the same failures that repository's own gate tolerates. They are reported "
                        + "on the module and not counted against the candidate.");
                return entry with
                {
                    Outcome = failures.Count == 0
                        ? ModuleVerificationOutcome.Passed
                        : ModuleVerificationOutcome.Failed,
                    Failures = failures,
                    KnownDebt = [.. tolerated.Select(f => f.Line)],
                };
            })
            .ToImmutableList();

        foreach (var error in assembly.Modules.Select(m => m.KnownDebtError).OfType<string>())
            caveats.Add(error);

        // A package the report carries that the assembly never materialised would mean the gate
        // verified content this combo does not name — call it out rather than silently widening.
        var known = assembly.Modules.Select(m => m.ModuleId)
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var extra in report.Packages.Where(p => !known.Contains(p.Id)))
            caveats.Add(
                $"the gate reported package '{extra.Id}', which is not part of this combo's "
                + "assembly manifest — its result is ignored, but the work root was not clean.");

        return modules;
    }

    /// <summary>Every module as NOT VERIFIED — the gate ran without usable evidence, or never
    /// ran. Assembly-level errors ride on their module's entry.</summary>
    private static ImmutableList<ModuleVerification> FoldModulesWithoutGateEvidence(
        ComboAssemblyReport assembly, ImmutableList<string> undiscoverable) =>
        assembly.Modules
            .Select(module => BaseEntry(module) with
            {
                Outcome = ModuleVerificationOutcome.NotVerified,
                Failures = module.Status != ModuleAssemblyStatus.Materialized
                    ? [$"{module.Status}: {module.Error}"]
                    : undiscoverable.Contains(module.ModuleId, StringComparer.OrdinalIgnoreCase)
                        ? [
                            "materialised without an index.json root — mw-plugin-test cannot "
                            + "discover it, so the combo cannot be verified as a whole.",
                          ]
                        : [],
            })
            .ToImmutableList();

    private static ModuleVerification BaseEntry(ModuleAssembly module) => new()
    {
        ModuleId = module.ModuleId,
        ResolvedCommit = module.ResolvedCommit,
        ContentHash = module.ContentHash,
        Pin = module.Pin,
    };

    /// <summary>
    /// The verdict, and the caveats that explain a <see cref="ComboVerdictKind.NotVerifiable"/>
    /// one. Priority: a named module failure is a fact about the candidate and wins (Red) even
    /// when other modules could not be verified; otherwise any gap in the evidence makes the
    /// whole verdict NotVerifiable; only a complete, evidenced pass is Green.
    /// </summary>
    private static ComboVerdictKind DecideVerdict(
        ComboAssemblyReport assembly,
        CandidateGateRun? gate,
        ImmutableList<ModuleVerification> modules,
        ImmutableList<string>.Builder caveats)
    {
        if (gate is null)
        {
            caveats.Add(assembly.FatalError is not null
                ? $"the combo could not be assembled: {assembly.FatalError}"
                : "the gate was not run: the combo did not assemble into a fully verifiable "
                  + "root (the module entries name each reason).");
            return ComboVerdictKind.NotVerifiable;
        }
        if (gate.Error is not null)
        {
            caveats.Add($"the gate could not run: {gate.Error}"
                        + TailNote(gate.LogTail));
            return ComboVerdictKind.NotVerifiable;
        }
        if (gate.Report is null)
        {
            caveats.Add(
                $"the tester produced no structured report (exit {Describe(gate.ExitCode)}) — "
                + "the candidate's mw-plugin-test may predate --report, or it crashed. Nothing "
                + "was verified; a verdict guessed out of log text would be fiction."
                + TailNote(gate.LogTail));
            return ComboVerdictKind.NotVerifiable;
        }
        if (gate.Report.FatalError is not null)
        {
            caveats.Add(
                $"the gate aborted before per-module verdicts: {gate.Report.FatalError}"
                + TailNote(gate.LogTail));
            return ComboVerdictKind.NotVerifiable;
        }

        if (modules.Any(m => m.Outcome == ModuleVerificationOutcome.Failed))
            return ComboVerdictKind.Red;
        if (modules.Count == 0 || modules.Any(m => m.Outcome == ModuleVerificationOutcome.NotVerified))
        {
            if (modules.Count == 0)
                caveats.Add("the assembly names no modules — there is nothing this verdict is about.");
            return ComboVerdictKind.NotVerifiable;
        }
        // 🚨 The tester runs WITHOUT the source repositories' known-debt lists (each repository has
        // its own, and the tester takes one), so tolerated debt makes it exit 1. That exit is
        // explained ONLY when known debt is the report's sole failing signal: here no module has an
        // untolerated failure left (that returned Red above), so the one signal debt cannot account
        // for is a package-level content error, which FailuresOf does not list.
        // And only the tester's checks-failed code (GateReport.ExitCode: 0 or 1) is explained:
        // a kill, a crash or a usage error that still left a report is no evidence of a pass.
        var explainedByDebt = gate.ExitCode == ChecksFailedExitCode
                              && modules.Any(m => m.KnownDebt.Count > 0)
                              && gate.Report.Packages.All(p => p.ContentError is null);
        if (gate.ExitCode != 0 && !explainedByDebt)
        {
            // The report shows all green but the process exited red — the two disagree, and a
            // disagreement is not evidence of a pass.
            caveats.Add(
                $"the tester exited {Describe(gate.ExitCode)} although its report names no "
                + "failure — the run is treated as unverified, not as green.");
            return ComboVerdictKind.NotVerifiable;
        }
        return ComboVerdictKind.Green;
    }

    /// <summary>
    /// The breadth-complete failure lines of one package: install, idempotence, and every failed
    /// per-NodeType check with its diagnostics.
    ///
    /// <para>🚨 Each line says WHICH KIND of not-passing it is. A <see cref="GateRunOutcome"/>
    /// that is <see cref="GateRunOutcome.Inconclusive"/> or <see cref="GateRunOutcome.Unrecorded"/>
    /// must not be rendered as "compile failed" — that is #2454/#2463 reproduced one process
    /// boundary out, in the text a human reads off the combo verdict. And the test must be
    /// <see cref="Fails"/>, not <c>== Failed</c>: an equality test would have DROPPED both new
    /// members from the failure list, so a run that judged nothing would report a package with an
    /// empty failure list beside a non-zero exit code.</para>
    /// </summary>
    private static ImmutableList<GateFailure> FailuresOf(GateRunPackage package)
    {
        var failures = ImmutableList.CreateBuilder<GateFailure>();
        if (package.InstallError is not null)
            failures.Add(new(package.Id, "install", $"install: {package.InstallError}"));
        if (package.IdempotenceError is not null)
            failures.Add(new(package.Id, "idempotence", $"idempotence: {package.IdempotenceError}"));
        foreach (var type in package.NodeTypes)
        {
            if (Fails(type.Compile))
                failures.Add(new(type.Path, "compile", $"{type.Path}: compile {Verb(type.Compile)}"
                             + (type.CompilationStatus is null ? "" : $" ({type.CompilationStatus})")
                             + Detail(type.CompileDetail)));
            if (Fails(type.Render))
                failures.Add(new(type.Path, "render",
                    $"{type.Path}: render {Verb(type.Render)}{Detail(type.RenderDetail)}"));
            if (Fails(type.Tests))
                failures.Add(new(type.Path, "tests",
                    $"{type.Path}: tests {Verb(type.Tests)}{Detail(type.TestsDetail)}"));
        }
        return failures.ToImmutable();
    }

    /// <summary>The exit code mw-plugin-test reports for a run whose checks failed
    /// (<c>GateReport.ExitCode</c>) — the only non-zero exit known debt can explain.</summary>
    private const int ChecksFailedExitCode = 1;

    /// <summary>One failing check: the (scope, check) a known-debt entry names, and its line.</summary>
    private sealed record GateFailure(string Scope, string Check, string Line);

    /// <summary>Whether an outcome fails the run — every state that is neither a pass nor a
    /// deliberate skip.</summary>
    private static bool Fails(GateRunOutcome outcome) =>
        outcome is GateRunOutcome.Failed
            or GateRunOutcome.Inconclusive
            or GateRunOutcome.Unrecorded;

    /// <summary>How the failure line NAMES the outcome — a verdict, a missing verdict, or a lost
    /// record.</summary>
    private static string Verb(GateRunOutcome outcome) => outcome switch
    {
        GateRunOutcome.Inconclusive =>
            "produced NO VERDICT (a timeout or a wedge in the mesh — not a diagnostic)",
        GateRunOutcome.Unrecorded =>
            "SUCCEEDED but the mesh did not record it (infrastructure, not the content)",
        _ => "failed",
    };

    private static string Detail(string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? "" : $" — {detail}";

    private static string TailNote(string logTail) =>
        string.IsNullOrWhiteSpace(logTail) ? "" : $" Log tail:\n{logTail}";

    private static string Describe(int? exitCode) =>
        exitCode?.ToString() ?? "(none)";
}

/// <summary>
/// One verification run's full evidence: the assembly manifest, the gate run (null when it was
/// never executed), and the folded verdict. The verdict is what lands on the instance; the rest is
/// what an operator reads when it is not green.
/// </summary>
public sealed record ComboVerificationRun
{
    /// <summary>The combo assembly's manifest — module → resolved ref → content hash.</summary>
    public required ComboAssemblyReport Assembly { get; init; }

    /// <summary>The gate execution, when it ran.</summary>
    public CandidateGateRun? Gate { get; init; }

    /// <summary>The folded verdict.</summary>
    public required ComboVerification Verdict { get; init; }

    /// <summary>Process exit code for the console boundary: 0 only for
    /// <see cref="ComboVerdictKind.Green"/>.</summary>
    public int ExitCode => Verdict.Verdict == ComboVerdictKind.Green ? 0 : 1;

    /// <summary>Human summary for the console / CI log.</summary>
    public void WriteSummary(TextWriter output)
    {
        output.WriteLine();
        output.WriteLine($"=== mw-combo-verify: {Verdict.CandidateTag} ===");
        if (Verdict.ImageDigest is not null)
            output.WriteLine($"image: {Verdict.ImageRef} @ {Verdict.ImageDigest}"
                             + (Verdict.VerifiedPlatform is null
                                 ? ""
                                 : $" [{Verdict.VerifiedPlatform}]"));
        foreach (var module in Verdict.Modules)
        {
            var mark = module.Outcome switch
            {
                ModuleVerificationOutcome.Passed => "ok ",
                ModuleVerificationOutcome.Failed => "RED",
                _ => "?? ",
            };
            output.WriteLine($"  {mark} {module.ModuleId} [{module.Outcome}"
                             + (module.ResolvedCommit is null ? "" : $" @ {Shorten(module.ResolvedCommit)}")
                             + "]");
            foreach (var failure in module.Failures)
                output.WriteLine($"        {failure.ReplaceLineEndings("\n").Replace("\n", "\n        ")}");
            foreach (var debt in module.KnownDebt)
                output.WriteLine($"        known debt (not counted): "
                                 + FirstLine(debt));
        }
        foreach (var retired in Verdict.RetiredModules)
            output.WriteLine($"  --  {retired.ModuleId} [{retired.Status}] {retired.Reason}");
        foreach (var caveat in Verdict.Caveats)
            output.WriteLine($"  caveat: {caveat}");
        output.WriteLine($"verdict: {Verdict.Verdict} — {Verdict.Modules.Count} module(s), "
                         + $"{Verdict.Modules.Count(m => m.Outcome == ModuleVerificationOutcome.Passed)} passed, "
                         + $"{Verdict.FailedModules.Count} failed, "
                         + $"{Verdict.Modules.Count(m => m.Outcome == ModuleVerificationOutcome.NotVerified)} not verified"
                         + $", {Verdict.RetiredModules.Count} retired (not verifiable, not failing).");
    }

    private static string Shorten(string value) => value.Length > 12 ? value[..12] : value;

    // A known-debt line carries the spec's whole live table; its first line names the check.
    private static string FirstLine(string value) =>
        value.ReplaceLineEndings("\n").Split('\n', 2)[0];
}
