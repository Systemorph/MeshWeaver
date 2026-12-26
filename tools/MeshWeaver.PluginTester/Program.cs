using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using MeshWeaver.PluginCatalog;
using MeshWeaver.PluginTester;

using MeshWeaver.Compiler;
using MeshWeaver.Messaging;
// mw-plugin-test <repo-root> [--compile-timeout <seconds>] [--render-timeout <seconds>]
//                             [--tests-timeout <seconds>]   (a Tests area EXECUTES; default 600)
//                            [--allow <file>] [--report <file>] [--seed <dir>]
//                            [--bake-output <dir>] [--source-sha <sha>] [--module <dll>]...
//
// The MeshWeaver.Plugins PR gate: imports each node-repo package of the checkout into a fresh
// in-process mesh, waits for every NodeType to compile (Roslyn diagnostics on error), renders
// each type's default area, and EXECUTES each type's `Tests` layout area. Exit 0 = all green.
// --allow names a known-debt file (the compile-check.allow ratchet): listed failures are
// tolerated, new failures fail, and an entry whose check now passes is stale and fails.
// --report writes the structured GateRunReport JSON (the combo verifier's wire contract) —
// written for every completed run, red or green, BEFORE the allowlist verdict is applied.
// --bake-output persists the run's compiled assemblies as prebuilt-assembly bundles (one
// <package>.zip per package + framework-mvid.txt) into <dir> — the artifact half of #1660 WS1:
// the same compile that proves the content produces the bytes a consumer loads instead of
// re-compiling. --source-sha records the synced commit in each bundle manifest.
// --seed CONSUMES a bake instead of producing one (#1763): the bundles a `compile` run wrote are
// adopted for every NodeType the gate installs, so what the gate renders and runs `Tests` on is
// the assembly that ships. The directory is read and ADDRESS-CHECKED before the mesh boots, and
// the run goes red if the bake was declared but not consumed — a gate that silently compiled the
// tree itself passes identically to one that consumed the bake, so the shortfall has to be a
// verdict rather than something nobody can observe.
//
// The one Task bridge lives HERE, at the console boundary — everything below Run() is reactive.

// 🚨 THE `compile` VERB — the compiler-driven bake (#1763). It resolves NodeType sources straight
// from the git tree, compiles them with MeshWeaver.Compiler and emits DLL + PDB into the existing
// bundle format. There is NO MeshBuilder, NO AddGraph(), NO content import and NO hub anywhere in
// its path: producing an assembly is a build step, and the mesh's job is to CONSUME a bake.
//
//     mw-compiler compile <checkout-root> --output <dir> [--allow <file>] [--source-sha <sha>]
//
// Everything BELOW this block is the GATE (`mw-plugin-test <root>`), which legitimately stands up a
// mesh because rendering a layout area and executing a `Tests` area are runtime behaviours. The two
// used to be one code path wearing two names, which is how the mesh-driven bake stayed invisible.
//
// 🚨 NOTHING MAY THROW OUT OF `Main` — an escaping exception does not end this process, it SPINS it
// (#1741). Every consumer runs this binary as a container's PID 1 (`docker run … --entrypoint
// /app/mw-plugin-test`). The runtime's unhandled-exception path prints the trace and then calls
// `abort()`, which `raise()`s SIGABRT at the process — but a PID-namespace init with SIG_DFL for
// that signal is `SIGNAL_UNKILLABLE`, so the kernel DISCARDS it (kernel/signal.c,
// `sig_task_ignored`). `raise()` returns, `abort()` falls through to its `ABORT_INSTRUCTION` trap,
// the runtime's own SIGTRAP handler is still installed and returns to the very instruction that
// trapped — and the main thread re-traps forever. Measured 2026-08-17: two containers "Up" for 36
// and 57 minutes at ~100% CPU each, having printed one FileNotFoundException in their first second;
// the same image run with `--init` (so the tool is PID 2) exits 134 immediately.
//
// So every failure below turns into a MESSAGE and an EXIT CODE. This guard is the backstop for the
// ones nobody anticipated — it prints the whole exception, so nothing is hidden, and returns
// non-zero so the container dies instead of burning a CI runner until the job timeout fires and
// reports a "hang" rather than a bad argument. (The consumers ALSO pass `docker run --init` now,
// which covers the crashes a `catch` cannot reach — a stack overflow, an OOM abort, an unhandled
// throw on a background thread.)
try
{
    if (args.Length > 0 && args[0] == "compile")
        return RunCompile(args[1..]);
    if (args.Length > 0 && args[0] == CascadeBuild.Verb)
        return await RunBuild(args[1..]);
    if (args.Length > 0 && args[0] == ProjectBuild.Verb)
        return await RunBuildProject(args[1..]);
    if (args.Length > 0 && args[0] == "framework-identity")
        return RunFrameworkIdentity(args[1..]);
    if (args.Length > 0 && args[0] == ModuleIdentityCheck.Verb)
        return ModuleIdentityCheck.Run(args[1..], Console.Out, Console.Error);
    if (args.Length > 0 && args[0] == "platform-surface")
        return RunPlatformSurface(args[1..]);
    if (args.Length > 0 && args[0] == PlatformLink.Verb)
        return PlatformLink.Run(args[1..]);
    if (args.Length > 0 && args[0] == DependencyReconciliation.Verb)
        return DependencyReconciliation.Run(args[1..], Console.Out, Console.Error);
    return await RunGate(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"mw-plugin-test: FATAL — {ex}");
    return 70; // EX_SOFTWARE: distinct from 0 (green), 1 (gate red) and 2 (bad usage).
}

static async Task<int> RunBuild(string[] args)
{
    // build <repo-root> [<package>… | all] [--module <dll>]… [--out <dir>] [--report <file>]
    //       [--max-parallel <n>] [--case-timeout <s>] [--no-tests] [--source-sha <sha>]
    // The new build process (2026-08-30): compile + run tests per package, as a dependency
    // cascade, from the checkout on disk, against this image's /app — no mesh import anywhere.
    string? root = null;
    var packages = new List<string>();
    var modules = new List<string>();
    string? outDir = null;
    string? reportPath = null;
    string? sourceSha = null;
    string? buildApp = null;
    string? buildSharedFrameworks = null;
    var maxParallel = Math.Max(1, Environment.ProcessorCount);
    var caseTimeout = TimeSpan.FromSeconds(60);
    var runTests = true;
    var buildWarnings = WarningBaseline.ObserveOnly;
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--module" when i + 1 < args.Length:
                modules.Add(args[++i]);
                break;
            // The platform host, as for `compile` — see RunCompile's note and BakeHost.
            case "--app" when i + 1 < args.Length:
                buildApp = args[++i];
                if (!Directory.Exists(buildApp))
                {
                    Console.Error.WriteLine(
                        $"mw-plugin-test build: --app '{Path.GetFullPath(buildApp)}' does not exist.");
                    return 2;
                }
                break;
            case "--shared-frameworks" when i + 1 < args.Length:
                buildSharedFrameworks = args[++i];
                if (!Directory.Exists(buildSharedFrameworks))
                {
                    Console.Error.WriteLine(
                        $"mw-plugin-test build: --shared-frameworks '{Path.GetFullPath(buildSharedFrameworks)}' does not exist.");
                    return 2;
                }
                break;
            case "--out" when i + 1 < args.Length:
                outDir = args[++i];
                break;
            case "--report" when i + 1 < args.Length:
                reportPath = args[++i];
                break;
            case "--source-sha" when i + 1 < args.Length:
                sourceSha = args[++i];
                break;
            case "--max-parallel" when i + 1 < args.Length:
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out maxParallel) || maxParallel < 1)
                {
                    Console.Error.WriteLine("mw-plugin-test build: --max-parallel takes a positive integer");
                    return 2;
                }
                break;
            case "--case-timeout" when i + 1 < args.Length:
                if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) || s <= 0)
                {
                    Console.Error.WriteLine("mw-plugin-test build: --case-timeout takes seconds > 0");
                    return 2;
                }
                caseTimeout = TimeSpan.FromSeconds(s);
                break;
            case "--no-tests":
                runTests = false;
                break;
            // The SAME baseline the `compile` bake reads, for the same two ratchets — the two
            // producers compile the same sources, so they must hold them to the same standard or a
            // repo's debt means two different things depending on which verb ran.
            case "--warning-baseline" when i + 1 < args.Length:
            {
                var buildBaselinePath = args[++i];
                if (!File.Exists(buildBaselinePath))
                {
                    Console.Error.WriteLine(
                        $"mw-plugin-test build: {WarningBaseline.MissingFileMessage(buildBaselinePath)}");
                    return 2;
                }
                try
                {
                    buildWarnings = WarningBaseline.Load(buildBaselinePath);
                }
                catch (FormatException ex)
                {
                    Console.Error.WriteLine(
                        "mw-plugin-test build: --warning-baseline file "
                        + $"'{GateAllowlist.Describe(buildBaselinePath)}' is malformed — {ex.Message}");
                    return 2;
                }
                break;
            }
            case "-h" or "--help":
                Console.WriteLine(BuildUsage());
                return 0;
            case var flag when flag.StartsWith("--", StringComparison.Ordinal):
                Console.Error.WriteLine($"mw-plugin-test build: unknown option {flag}");
                Console.Error.WriteLine(BuildUsage());
                return 2;
            default:
                if (root is null)
                    root = args[i];
                else
                    packages.Add(args[i]);
                break;
        }
    }
    if (root is null)
    {
        Console.Error.WriteLine(BuildUsage());
        return 2;
    }
    if ((buildApp is null) != (buildSharedFrameworks is null))
    {
        Console.Error.WriteLine(
            "mw-plugin-test build: --app and --shared-frameworks go together — the platform host's "
            + "/app AND its <dotnet root>/shared are the reference set.");
        return 2;
    }
    var report = await CascadeBuild.Run(new CascadeBuild.Options
    {
        RepoRoot = root,
        Packages = packages,
        ModuleAssemblyPaths = modules,
        AppDirectory = buildApp,
        SharedFrameworksRoot = buildSharedFrameworks,
        OutputDirectory = outDir,
        ReportPath = reportPath,
        MaxParallel = maxParallel,
        CaseTimeout = caseTimeout,
        RunTests = runTests,
        SourceSha = sourceSha,
        Warnings = buildWarnings,
    }).Await(CancellationToken.None);
    return report.ExitCode;
}

// 🚨 THE `build-project` VERB — compile a .csproj with NO dotnet SDK and NO NuGet restore, against
// the assemblies of the container this process runs in (maintainer, 2026-08-30: "the platform builds
// dll completely without any external dotnet kit or nuget"). The evaluator, the reference set and
// the cascade live in ProjectFile / ContainerReferenceSet / ProjectBuild; this is only the argv.
static async Task<int> RunBuildProject(string[] args)
{
    var parsed = BuildProjectCommandLine.Parse(args, Console.Out, Console.Error);
    if (parsed.Options is null)
        return parsed.ExitCode;
    var projectReport = await ProjectBuild.Run(parsed.Options).Await(CancellationToken.None);
    return projectReport.ExitCode;
}

static string BuildUsage() =>
    "usage: mw-plugin-test build <repo-root> [<package>... | all] [--module <dll>]... [--out <dir>] "
    + "[--report <file>] [--max-parallel <n>] [--case-timeout <s>] [--no-tests] [--source-sha <sha>] "
    + "[--warning-baseline <file>] [--app <dir> --shared-frameworks <dir>]\n"
    + "  Compiles AND tests each selected package (plus its in-repo requirements) as a dependency "
    + "cascade: a package starts when its dependencies are green, is blocked when one is red. "
    + "'all' (default) rebuilds everything. Sources are read from disk; nothing is imported into a mesh. "
    + "--app/--shared-frameworks name the platform host to compile against (see `compile --help`). "
    + "--warning-baseline arms the same two in-mesh warning ratchets the bake applies (see "
    + "`compile --help`); without it the build measures and reports but enforces nothing.";

static int RunCompile(string[] args)
{
    string? compileRoot = null;
    string? outputDirectory = null;
    string? compileSourceSha = null;
    string? compileApp = null;
    string? compileSharedFrameworks = null;
    var compileAllow = GateAllowlist.Empty;
    var compileAllowApplied = false;
    var compileWarnings = WarningBaseline.ObserveOnly;
    var compileDynamic = DynamicEdgeBaseline.ObserveOnly;
    string? compileRepoName = null;
    var compileModules = new List<string>();
    var compileMaxParallel = Math.Max(1, Environment.ProcessorCount);
    string? compileCache = null;
    var compilePrebuilt = new List<string>();
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--output" when i + 1 < args.Length:
                outputDirectory = args[++i];
                break;
            // SEALED bundles to ADOPT per NodeType (MeshWeaver#8504, PrebuiltAdoption): a type whose
            // sealed assembly was compiled from exactly this tree's inputs for this host's identity
            // is taken as sealed instead of compiled. Repeatable. A directory that is not there is
            // SAID and offers nothing — every type compiles, never a different verdict.
            case "--prebuilt" when i + 1 < args.Length:
                compilePrebuilt.Add(args[++i]);
                break;
            // The CROSS-RUN compile cache (Doc/Architecture/NodeTypeCompileCache): a directory that
            // outlives this run. Keyed on each compile's inputs and the reference set's SURFACES, so
            // unchanged content against unchanged APIs compiles nothing. Created if absent; one that
            // cannot be used is printed and every NodeType compiles — never a different verdict.
            case "--compile-cache" when i + 1 < args.Length:
                compileCache = args[++i];
                break;
            // How many NodeTypes compile at once (default: one per core). The output does not
            // depend on it — 1 is the serial bake, kept for measurement and comparison.
            case "--max-parallel" when i + 1 < args.Length:
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out compileMaxParallel)
                    || compileMaxParallel < 1)
                {
                    Console.Error.WriteLine("compile: --max-parallel takes a positive integer");
                    return 2;
                }
                break;
            case "--source-sha" when i + 1 < args.Length:
                compileSourceSha = args[++i];
                break;
            // 🚨 THE PLATFORM HOST (#3022) — the same two flags build-project takes, for the same
            // reason: the reference set is the platform IMAGE's /app and its implementation shared
            // frameworks, not this process's TPA. The bake is ADDRESSED to that host (its identity,
            // its manifest, its MVIDs — see BakeHost), and a host this process cannot honestly bake
            // for is refused by name rather than baked against anyway.
            case "--app" when i + 1 < args.Length:
                compileApp = args[++i];
                if (!Directory.Exists(compileApp))
                {
                    Console.Error.WriteLine(
                        $"compile: --app '{Path.GetFullPath(compileApp)}' does not exist. Pass the "
                        + "platform image's application directory (its /app — the one holding "
                        + $"{FrameworkBuildIdentity.SurfaceManifestFileName} beside its assemblies), "
                        + "extracted or mounted into this container.");
                    return 2;
                }
                break;
            case "--shared-frameworks" when i + 1 < args.Length:
                compileSharedFrameworks = args[++i];
                if (!Directory.Exists(compileSharedFrameworks))
                {
                    Console.Error.WriteLine(
                        $"compile: --shared-frameworks '{Path.GetFullPath(compileSharedFrameworks)}' "
                        + "does not exist. Pass the platform image's <dotnet root>/shared directory.");
                    return 2;
                }
                break;
            // 🚨 THE SAME RATCHET THE GATE READS. Splitting the bake out of the gate must not
            // split the VERDICT: a known-debt compile failure the gate tolerates has to be
            // tolerated here too, or the same ratchet file means two different things depending on
            // which half of the lane is looking at it — and the first legitimate allow entry
            // would break the bake as though the bake had regressed. Only `compile` entries can
            // apply here; render / tests / install / idempotence are runtime checks the bake does
            // not perform, and an entry for one of those is NOT reported stale by this verb
            // (the gate that does perform them owns that judgement).
            case "--allow" when i + 1 < args.Length:
            {
                var compileAllowPath = args[++i];
                if (!File.Exists(compileAllowPath))
                {
                    Console.Error.WriteLine(GateAllowlist.MissingFileMessage(compileAllowPath));
                    return 2;
                }
                try
                {
                    compileAllow = GateAllowlist.Load(compileAllowPath);
                }
                catch (FormatException ex)
                {
                    Console.Error.WriteLine(
                        $"compile: --allow file '{GateAllowlist.Describe(compileAllowPath)}' is "
                        + $"malformed — {ex.Message}");
                    return 2;
                }
                compileAllowApplied = true;
                break;
            }
            // 🚨 THE SAME MODULE SET THE GATE LOADS — and for a stronger reason here. The gate
            // needs a module to ACTIVATE its node types; the bake needs it to COMPILE against,
            // because a module under modules/<name>/ is absent from TRUSTED_PLATFORM_ASSEMBLIES.
            // Omit it and the bake resolves fewer types than the portal that consumes the bundles,
            // then reports the shortfall as content errors (#2563). Repeatable, validated here for
            // the same reason the gate validates it: a bake that quietly ran without a module it
            // was told to load blames the CONTENT for a missing reference.
            case "--module" when i + 1 < args.Length:
            {
                var compileModulePath = Path.GetFullPath(args[++i]);
                if (!File.Exists(compileModulePath))
                {
                    Console.Error.WriteLine(
                        $"compile: --module '{compileModulePath}' does not exist. Pass the module's "
                        + "ENTRY assembly (…/<Name>/<Name>.dll) and make sure it is mounted into "
                        + "the container.");
                    return 2;
                }
                compileModules.Add(compileModulePath);
                break;
            }
            // 🚨 THE WARNING RATCHETS' BASELINE — a SEPARATE file from --allow, deliberately.
            // --allow records a check that FAILS (a NodeType that does not compile); this records
            // a NodeType that compiles and produces warnings, which is a different kind of debt
            // owned by different people. Sharing one file would make a compile failure and a
            // missing doc comment the same line, and the day the doc debt is paid down the ratchet
            // would want that line gone while the compile debt still needs it.
            //
            // Absent = OBSERVE-ONLY: measure, report the inventory, enforce nothing, and PRINT the
            // policy — a repo this change has never run in has no baseline to enforce, and a gate
            // that cannot judge must SAY so rather than look like one that passed. A path that IS
            // given and is not there is a hard refusal (WarningBaseline.MissingFileMessage).
            case "--warning-baseline" when i + 1 < args.Length:
            {
                var baselinePath = args[++i];
                if (!File.Exists(baselinePath))
                {
                    Console.Error.WriteLine(
                        $"compile: {WarningBaseline.MissingFileMessage(baselinePath)}");
                    return 2;
                }
                try
                {
                    compileWarnings = WarningBaseline.Load(baselinePath);
                }
                catch (FormatException ex)
                {
                    Console.Error.WriteLine(
                        "compile: --warning-baseline file "
                        + $"'{GateAllowlist.Describe(baselinePath)}' is malformed — {ex.Message}");
                    return 2;
                }
                break;
            }
            // 🚨 THE DYNAMIC-EDGE RATCHET'S BASELINE (Doc/Architecture/DependencyGraph → The
            // ratchet): reflection bindings into core this tree carries today. Same contract as
            // --warning-baseline — absent is OBSERVE-ONLY and printed by name, a missing path is a
            // refusal, an empty file tolerates nothing.
            case "--dynamic-baseline" when i + 1 < args.Length:
            {
                if (DependencyReconciliation.LoadBaseline(args[++i], Console.Error, "compile") is not { } dynamicBaseline)
                    return 2;
                compileDynamic = dynamicBaseline;
                break;
            }
            // The repository the bake is for — named in the dynamic-edge ratchet's OBSERVE-ONLY line.
            case "--repo-name" when i + 1 < args.Length:
                compileRepoName = args[++i];
                break;
            case "--output" or "--source-sha" or "--allow" or "--module" or "--app"
                or "--shared-frameworks" or "--warning-baseline" or "--dynamic-baseline" or "--repo-name"
                or "--compile-cache" or "--prebuilt":
                Console.Error.WriteLine($"Option '{args[i]}' requires a value.");
                return 2;
            case "--help" or "-h":
                Console.WriteLine(CompileUsage());
                return 0;
            default:
                if (args[i].StartsWith('-') || compileRoot is not null)
                {
                    Console.Error.WriteLine($"Unknown argument '{args[i]}'. Try --help.");
                    return 2;
                }
                compileRoot = args[i];
                break;
        }
    }
    if (outputDirectory is null)
    {
        Console.Error.WriteLine(
            "compile: --output <dir> is required (the directory the bundles are written into).");
        return 2;
    }
    // Both or neither — "which shared frameworks" is never inferred (the running runtime's is the
    // right answer only inside the host's own image), and shared frameworks without a host name
    // nothing to compile against.
    if ((compileApp is null) != (compileSharedFrameworks is null))
    {
        Console.Error.WriteLine(
            "compile: --app and --shared-frameworks go together — the platform host's /app AND its "
            + "<dotnet root>/shared are the reference set; one without the other is a reference set "
            + "nobody can name.");
        return 2;
    }

    compileRoot ??= ".";
    Console.WriteLine(
        $"mw-compiler compile: baking node repos under '{Path.GetFullPath(compileRoot)}' "
        + $"→ '{Path.GetFullPath(outputDirectory)}' (no mesh)");
    var bake = TreeBake.Run(new TreeBake.Options
    {
        RepoRoot = compileRoot,
        OutputDirectory = outputDirectory,
        SourceSha = compileSourceSha,
        AppDirectory = compileApp,
        SharedFrameworksRoot = compileSharedFrameworks,
        // Resolved HERE, at the CLI boundary: TesterModules is the one list the gate reads too, and
        // resolution names MeshBuilder — which MeshFreeBakePathTest forbids anywhere the bake can
        // reach. The bake gets paths; it never meets a mesh type.
        ModuleAssemblyPaths = TesterModules.ResolvedPaths(compileModules),
        Warnings = compileWarnings,
        MaxParallel = compileMaxParallel,
        CompileCacheDirectory = compileCache,
        PrebuiltDirectories = compilePrebuilt,
    });
    if (bake.FatalError is not null)
        Console.Error.WriteLine($"compile: FATAL — {bake.FatalError}");
    var newFailures = 0;
    var knownDebt = 0;
    foreach (var failed in bake.Types.Where(t => !t.Success))
    {
        if (compileAllow.Allows(failed.NodePath, "compile"))
        {
            knownDebt++;
            Console.Error.WriteLine(
                $"compile: RED [known-debt] {failed.NodePath} — {failed.Error}");
            continue;
        }
        newFailures++;
        Console.Error.WriteLine($"compile: RED {failed.NodePath} — {failed.Error}");
    }
    // A STALE entry fails, exactly as it does in the gate: the list may only shrink, and an entry
    // whose type now compiles is a line to delete rather than debt to carry.
    var stale = compileAllow.Entries
        .Where(e => string.Equals(e.Check, "compile", StringComparison.OrdinalIgnoreCase))
        .Where(e => bake.Types.Any(t => t.Success
            && string.Equals(t.NodePath, e.Scope, StringComparison.OrdinalIgnoreCase)))
        .ToList();
    foreach (var entry in stale)
        Console.Error.WriteLine(
            $"compile: STALE allow entry (now compiles — remove it): {entry}");
    Console.WriteLine(
        $"compile: {bake.Types.Count(t => t.Success)}/{bake.Types.Length} NodeType(s) compiled, "
        + $"{bake.Bundles.Length} bundle(s), framework={bake.FrameworkIdentity}"
        + (compileAllowApplied
            ? $" — {knownDebt} known-debt failure(s) allowed, {newFailures} new, "
              + $"{stale.Count} stale allow entr(ies)"
            : string.Empty));
    // 🚨 The WARNING ratchets fold in on BOTH branches. The `--allow` branch recomputes the exit
    // code from scratch rather than reading Report.ExitCode (a known-debt compile failure is
    // tolerated here and not there), so a verdict added to the report and not to this expression
    // would be printed and then discarded — a gate that reports red and exits 0.
    if (!bake.WarningsAccepted)
        Console.Error.WriteLine(
            "compile: RED — the in-mesh warning standard was not met; see the "
            + $"'{WarningReportWriter.Prefix}' lines above for the NEW and STALE entries.");
    // The RECONCILIATION and the DYNAMIC-EDGE RATCHET, read off the edges file this bake just wrote
    // — the same bytes CI uploads. No file while a baseline is armed is RED: a ratchet that could
    // not read its input must not look like one that passed.
    var dependenciesAccepted = true;
    var edgesPath = Path.Combine(outputDirectory, DependencyEdgesFile.FileName);
    if (File.Exists(edgesPath) && DependencyEdgesFile.Deserialize(File.ReadAllText(edgesPath)) is { } edgesDocument)
        dependenciesAccepted = DependencyReconciliation.Apply(
            edgesDocument, compileRoot, outputDirectory, compileDynamic, compileRepoName, Console.Out);
    else if (compileDynamic.Enforced)
    {
        Console.Error.WriteLine(
            $"compile: RED — --dynamic-baseline is armed but '{edgesPath}' was not written (or is of an "
            + "unknown schema), so the dynamic-edge ratchet judged nothing.");
        dependenciesAccepted = false;
    }
    if (!dependenciesAccepted)
        Console.Error.WriteLine(
            "compile: RED — the dynamic-edge ratchet failed; see the "
            + $"'{DynamicEdgeRatchet.Prefix}' lines above for the NEW and STALE entries.");
    if (!compileAllowApplied)
        return bake.ExitCode != 0 ? bake.ExitCode : dependenciesAccepted ? 0 : 1;
    return bake.FatalError is null && newFailures == 0 && stale.Count == 0 && bake.WarningsAccepted
           && dependenciesAccepted
        ? 0
        : 1;
}

static string CompileUsage() =>
    "usage: mw-compiler compile <checkout-root> --output <dir> [--allow <file>] "
    + "[--warning-baseline <file>] [--dynamic-baseline <file>] [--repo-name <owner/repo>] "
    + "[--source-sha <sha>] [--module <dll>]... [--app <dir> --shared-frameworks <dir>] "
    + "[--max-parallel <n>] [--compile-cache <dir>] [--prebuilt <dir>]...\n"
    + "  --prebuilt adopts a SEALED NodeType assembly from the bundles in <dir> instead of compiling "
    + "the type, when it was sealed for this host's framework identity and its source fingerprint, "
    + "definition file and dependency record equal this tree's. Repeatable; refused with an "
    + "enforced --warning-baseline (an adopted type carries no warning measurement).\n"
    + "  --compile-cache reuses NodeType compiles across runs: an entry is keyed on the compile's "
    + "inputs and on the PUBLIC SURFACE of every reference, so unchanged content against unchanged "
    + "APIs compiles nothing, and any surface change recompiles.\n"
    + "  --max-parallel caps how many NodeTypes compile at once (default: one per core); each "
    + "type still waits for the types it is ordered after, and the output is identical at every "
    + "value — 1 is the serial bake.\n"
    + "  --warning-baseline arms the two shrink-only in-mesh warning ratchets against <file>: one "
    + "over the REAL warnings (CS0219, CS1574, …) and a separate one over CS1591 (a missing XML "
    + "doc comment). Lines are '<NodeType path> <diagnostic id>'; an unlisted (type, code) pair "
    + "fails the bake and a listed pair whose type compiled clean is STALE and fails it too, so "
    + "the debt can only shrink. WITHOUT the flag the bake still MEASURES and reports the "
    + "inventory and says, by name, that it enforced nothing.\n"
    + "  --dynamic-baseline arms the shrink-only dynamic-edge ratchet over the bake's reflection "
    + "bindings into core ('<source> <Dynamic|DynamicUnresolved> <target>' lines); the bake always "
    + "writes dependency-report.json beside dependency-edges.json (see `dependency-report --help`).\n"
    + "  Compiles every NodeType of the node repos under <checkout-root> with MeshWeaver.Compiler "
    + "— no mesh — and writes one prebuilt-assembly bundle per package plus framework-mvid.txt. "
    + "--app names the PLATFORM HOST's application directory (a portal image's /app) and "
    + "--shared-frameworks its <dotnet root>/shared: the bake then compiles against THAT host's "
    + "assemblies and implementation frameworks, keys the bundles to THAT host's framework identity "
    + "and computes the dependency records against its manifest — and refuses a host whose compile "
    + "toolchain this process is not running. Without them the host is this process (correct only "
    + "when the process IS the platform).";

// 🚨 THE `framework-identity` VERB — the ADDRESS CHECK (#1814).
//
//     mw-plugin-test framework-identity <app-dir> [--expect <identity>]
//
// Prints the framework build identity a host whose binaries live in <app-dir> resolves, reading
// that directory's meshweaver-surface.manifest and assemblies as FILES — nothing is loaded, so one
// container can answer the question for another image's /app.
//
// The identity is an ADDRESS: a bake publishes its bundles under the identity ITS host resolves and
// a portal only ever looks under the identity IT resolves. Before this verb nothing in the pipeline
// could observe that the two disagree — CD run 32063444385 baked release 3.0.0-rc4.ci.4201 under
// `sda0843abd6db4fc7e37cc3f838079265` while both prod pods asked for
// `s944d7fd0bbf81f4b40b85a7a74296263`, the bundles sat intact on the shared volume under an address
// nobody read, the bake job reported SUCCESS, and the first pod of every deploy recompiled 269
// types (10 m 29 s, +1598 MB working set) as though no bake had ever run. `--expect` turns that
// into a red step: it compares and, on a mismatch, names the canonical assemblies each side's
// manifest is missing — the actual defect in #1814 was eight of them, not a hash that "just
// differs".
//
// 🚨 SAME ARCHITECTURE ONLY. Reference-assembly bytes differ between the amd64 and arm64 legs of one
// multi-arch image, so an image carries two identities; extract both directories for ONE platform
// (CI pins --platform linux/amd64). That per-arch split is the second, independent way to mint an
// address nobody reads: memex.localhost is arm64 while the CI bake publishes linux/amd64.
static int RunFrameworkIdentity(string[] args)
{
    string? appDirectory = null;
    string? expected = null;
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--expect" when i + 1 < args.Length:
                expected = args[++i].Trim();
                break;
            case "--expect":
                Console.Error.WriteLine($"Option '{args[i]}' requires a value.");
                return 2;
            case "--help" or "-h":
                Console.WriteLine(
                    "usage: mw-plugin-test framework-identity <app-dir> [--expect <identity>]");
                return 0;
            default:
                if (args[i].StartsWith('-') || appDirectory is not null)
                {
                    Console.Error.WriteLine($"Unknown argument '{args[i]}'. Try --help.");
                    return 2;
                }
                appDirectory = args[i];
                break;
        }
    }
    if (appDirectory is null)
    {
        Console.Error.WriteLine(
            "framework-identity: <app-dir> is required (the host's application directory — the one "
            + "holding MeshWeaver.Compiler.dll, whose compatibility key is the identity; a container's /app).");
        return 2;
    }

    var full = Path.GetFullPath(appDirectory);
    var (identity, problem) = FrameworkBuildIdentity.ResolveIdentityForDirectory(full);
    if (identity is null)
    {
        // 🚨 Never degrade to a fallback identity here. Two manifest-less directories built from the
        // same commit resolve the SAME fallback, so a comparison over them would report a match
        // having verified nothing — the "verification step that cannot fail" shape.
        Console.Error.WriteLine($"framework-identity: cannot resolve an identity for '{full}' — {problem}");
        return 1;
    }

    Console.WriteLine(identity);
    if (expected is null || expected.Length == 0)
        return 0;
    if (string.Equals(expected, identity, StringComparison.Ordinal))
    {
        Console.Error.WriteLine(
            $"framework-identity: MATCH — '{full}' resolves {identity}, the identity the bake "
            + "published under. Its bundles are addressed to this host.");
        return 0;
    }

    // The identity is the platform COMPATIBILITY KEY now (policy platform-backwards-compatibility),
    // read off the anchor; the surface manifest is provenance and may be absent.
    var manifestPath = Path.Combine(full, FrameworkBuildIdentity.SurfaceManifestFileName);
    var pairs = File.Exists(manifestPath)
        ? FrameworkBuildIdentity.ParseSurfaceManifest(File.ReadAllText(manifestPath))
        : new Dictionary<string, string>(StringComparer.Ordinal);
    var absent = FrameworkBuildIdentity.CanonicalAssembliesAbsentFrom(pairs);
    Console.Error.WriteLine(
        $"framework-identity: MISMATCH — the bake published under '{expected}' but '{full}' "
        + $"resolves '{identity}'. Bundles published under an identity this host never asks for are "
        + "INERT: the pods compile everything at boot exactly as if no bake had run, and nothing "
        + "else in the pipeline reports it (issue #1814).");
    Console.Error.WriteLine(
        absent.Length == 0
            ? "  Both manifests record every canonical content-surface assembly, so the difference is "
              + "in the recorded HASHES — different binaries (a different architecture, or hosts built "
              + "from different commits). Check that both were taken with the same --platform and from "
              + "the same release."
            : "  This host's surface manifest does not record these canonical content-surface "
              + $"assemblies, so each hashes as '{FrameworkBuildIdentity.AbsentMarker}' here while the "
              + "bake host records a real surface hash for it:\n    - "
              + string.Join("\n    - ", absent)
              + "\n  A canonical assembly leaves a host's manifest when it leaves that host's COMPILE "
              + "reference graph (@(ReferencePathWithRefAssemblies)) — e.g. a ProjectReference removed "
              + "in favour of a runtime module lane. Either give this host the compile reference back "
              + "(Private=\"false\" keeps the bits out of its app closure) or remove the assembly from "
              + "FrameworkBuildIdentity.ContentSurfaceAssemblies — never leave the two hosts disagreeing.");
    return 1;
}

// 🚨 THE `platform-surface` VERB (#3651) — the operator's and the pipeline's way to write what a
// platform CARRIES, as the document the release gate reads back.
//
//     mw-plugin-test platform-surface [<app-dir> --shared-frameworks <dir>] [--identity <id>] [--output <file>]
//
// Without <app-dir> the surface is THIS process's (its loaded assemblies plus its application
// directory — what the portal's boot probe measures); with one, it is that directory's files plus
// the named shared frameworks, and --identity names the identity the document is keyed to (the
// value `framework-identity <app-dir>` prints). Every bake writes the same document beside its
// framework-mvid.txt on its own; this verb exists for a bake that predates it, and for reading a
// platform's surface by hand when a gate's advisory names a type nobody expected.
static int RunPlatformSurface(string[] args)
{
    string? appDirectory = null;
    string? sharedFrameworks = null;
    string? identity = null;
    string? output = null;
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--shared-frameworks" when i + 1 < args.Length:
                sharedFrameworks = args[++i];
                break;
            case "--identity" when i + 1 < args.Length:
                identity = args[++i].Trim();
                break;
            case "--output" when i + 1 < args.Length:
                output = args[++i];
                break;
            case "--shared-frameworks" or "--identity" or "--output":
                Console.Error.WriteLine($"Option '{args[i]}' requires a value.");
                return 2;
            case "--help" or "-h":
                Console.WriteLine(
                    "usage: mw-plugin-test platform-surface [<app-dir> --shared-frameworks <dir>] "
                    + "[--identity <id>] [--output <file>]");
                return 0;
            default:
                if (args[i].StartsWith('-') || appDirectory is not null)
                {
                    Console.Error.WriteLine($"Unknown argument '{args[i]}'. Try --help.");
                    return 2;
                }
                appDirectory = args[i];
                break;
        }
    }

    MeshWeaver.Mesh.ModulePlatformSurface surface;
    if (appDirectory is null)
    {
        if (sharedFrameworks is not null)
        {
            Console.Error.WriteLine(
                "platform-surface: --shared-frameworks names another host's frameworks and needs "
                + "that host's <app-dir>; without one the surface is this process's own.");
            return 2;
        }
        identity ??= MeshWeaver.Graph.Configuration.PrebuiltAssemblySeeder.LiveFrameworkMvid;
        surface = MeshWeaver.Mesh.ModulePlatformSurface.OfRunningPlatform(AppContext.BaseDirectory);
    }
    else
    {
        // Both or neither, for the reason `compile` states: which shared frameworks apply is never
        // inferred, and a directory host without them is a surface no portal binds a module to.
        if (sharedFrameworks is null)
        {
            Console.Error.WriteLine(
                "platform-surface: <app-dir> and --shared-frameworks go together — the platform "
                + "host's /app AND its <dotnet root>/shared are what a module binds to there.");
            return 2;
        }
        var full = Path.GetFullPath(appDirectory);
        if (!Directory.Exists(full))
        {
            Console.Error.WriteLine($"platform-surface: '{full}' does not exist.");
            return 2;
        }
        ContainerReferenceSet set;
        try
        {
            set = ContainerReferenceSet.Read(
                full, trustedPlatformAssemblies: string.Empty, sharedFrameworksRoot: sharedFrameworks);
        }
        catch (ContainerReferenceSet.UnreadableContainerException ex)
        {
            Console.Error.WriteLine($"platform-surface: '{full}' is not a readable platform host — {ex.Message}");
            return 1;
        }
        if (identity is null)
        {
            // The document is keyed to the identity the DIRECTORY resolves — the same rule the
            // framework-identity verb applies, and never a fallback (two manifest-less hosts of
            // one commit resolve the same fallback, which would key one surface to two platforms).
            var (resolved, problem) = FrameworkBuildIdentity.ResolveIdentityForDirectory(full);
            if (resolved is null)
            {
                Console.Error.WriteLine(
                    $"platform-surface: cannot resolve an identity for '{full}' — {problem}. Pass "
                    + "--identity explicitly if the document must be written anyway.");
                return 1;
            }
            identity = resolved;
        }
        surface = PublishedHostSurface.Read(full, set.AssemblyPaths);
    }

    var json = surface.ToJson(identity);
    if (output is null)
    {
        Console.Out.Write(json);
        return 0;
    }
    var directory = Path.GetDirectoryName(Path.GetFullPath(output));
    if (!string.IsNullOrEmpty(directory))
        Directory.CreateDirectory(directory);
    File.WriteAllText(output, json);
    Console.Error.WriteLine($"platform-surface: {identity} → {Path.GetFullPath(output)} ({json.Length:N0} bytes)");
    return 0;
}

// The GATE verb (`mw-plugin-test <repo-root>`). A LOCAL FUNCTION rather than bare top-level
// statements so the guard above can wrap it: top-level statements are the body of `Main` itself,
// and anything thrown from them escapes the process (see the #1741 note above).
static async Task<int> RunGate(string[] args)
{
    string? root = null;
    var compileTimeout = TimeSpan.FromMinutes(5);
    var renderTimeout = TimeSpan.FromMinutes(2);
    var testsTimeout = TimeSpan.FromMinutes(10);
    var allowlist = GateAllowlist.Empty;
    var allowApplied = false;
    string? reportPath = null;
    string? bakeOutput = null;
    string? sourceSha = null;
    string? gateApp = null;
    BakeSeed? seed = null;
    GateShard? shard = null;
    var notReached = System.Collections.Immutable.ImmutableHashSet<string>.Empty;
    var externalModules = new List<string>();

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            // 🚨 THE PLATFORM HOST this gate must RUN AS (#3022). A gate consumes a bake through the
            // portal's own adoption code, which reads the PROCESS's manifest, MVIDs and identity —
            // so a gate can only judge the platform's bake when its process IS the platform host
            // (the portal's /app with this CLI laid beside it, compose-gate-host.sh). This flag
            // makes that a checked precondition: the process must resolve the named directory's
            // identity, or the run is refused before a mesh boots (GateHostCheck).
            case "--app" when i + 1 < args.Length:
                gateApp = args[++i];
                if (!Directory.Exists(gateApp))
                {
                    Console.Error.WriteLine(
                        $"mw-plugin-test: --app '{Path.GetFullPath(gateApp)}' does not exist. Pass the "
                        + "platform host's application directory (a portal image's /app).");
                    return 2;
                }
                break;
            case "--compile-timeout" when i + 1 < args.Length:
                compileTimeout = TimeSpan.FromSeconds(
                    double.Parse(args[++i], CultureInfo.InvariantCulture));
                break;
            case "--render-timeout" when i + 1 < args.Length:
                renderTimeout = TimeSpan.FromSeconds(
                    double.Parse(args[++i], CultureInfo.InvariantCulture));
                break;
            // Separate from --render-timeout on purpose: a Tests area EXECUTES its cases, a render
            // does not. See PluginGateRunner.TestsTimeout.
            case "--tests-timeout" when i + 1 < args.Length:
                testsTimeout = TimeSpan.FromSeconds(
                    double.Parse(args[++i], CultureInfo.InvariantCulture));
                break;
            // A ratchet the gate cannot read is a CONFIGURATION error, and it is refused here —
            // before a mesh is built — with the flag, the resolved path and the two honest
            // spellings of "no known debt". See GateAllowlist.MissingFileMessage for why a missing
            // file is NOT silently read as an empty list even though that is the stricter verdict.
            case "--allow" when i + 1 < args.Length:
            {
                var allowPath = args[++i];
                if (!File.Exists(allowPath))
                {
                    Console.Error.WriteLine(GateAllowlist.MissingFileMessage(allowPath));
                    return 2;
                }
                try
                {
                    allowlist = GateAllowlist.Load(allowPath);
                }
                catch (FormatException ex)
                {
                    Console.Error.WriteLine(
                        $"mw-plugin-test: --allow file '{GateAllowlist.Describe(allowPath)}' is "
                        + $"malformed — {ex.Message}");
                    return 2;
                }
                allowApplied = true;
                break;
            }
            case "--report" when i + 1 < args.Length:
                reportPath = args[++i];
                break;
            case "--bake-output" when i + 1 < args.Length:
                bakeOutput = args[++i];
                break;
            // 🚨 THE OTHER HALF OF THE SPLIT (#1763): the gate CONSUMES a bake instead of
            // producing one. Read and address-checked BEFORE the mesh boots — a gate pointed at a
            // bake it cannot consume compiles the tree itself and passes, which is
            // indistinguishable from a gate that consumed it perfectly, so the failure has to be
            // refused here rather than discovered never.
            case "--seed" when i + 1 < args.Length:
            {
                var (readSeed, problem) = BakeSeed.Read(
                    args[++i], MeshWeaver.Graph.Configuration.PrebuiltAssemblySeeder.LiveFrameworkMvid);
                if (problem is not null)
                {
                    Console.Error.WriteLine($"mw-plugin-test: --seed — {problem}");
                    return 2;
                }
                seed = readSeed;
                break;
            }
            case "--source-sha" when i + 1 < args.Length:
                sourceSha = args[++i];
                break;
            // 🚨 ONE SLICE of the discovered packages (`--shard 2/4`, 1-based). The node-repo gate
            // fans out across runners because a single serial pass over ~60 packages — each paying
            // the portal/nodeops tax of MeshWeaver#2543 — ran 17.9-30.4 minutes against a
            // 30-minute cap, and a cap cut reports as `cancelled`, indistinguishable from a real
            // cancellation. Refused HERE, before a mesh boots, for the same reason --seed and
            // --module are: a malformed shard that silently gated everything, or nothing, would
            // look exactly like a shard that did its share.
            case "--shard" when i + 1 < args.Length:
            {
                var (parsed, problem) = GateShard.Parse(args[++i]);
                if (problem is not null)
                {
                    Console.Error.WriteLine($"mw-plugin-test: --shard — {problem}");
                    return 2;
                }
                shard = parsed;
                break;
            }
            // The mounted packages the change does not reach, comma-separated: installed, not gated.
            // An empty name is refused — a list that lost an entry must not read as a shorter list.
            case "--support" when i + 1 < args.Length:
            {
                var names = args[++i].Split(',');
                if (names.Any(string.IsNullOrWhiteSpace))
                {
                    Console.Error.WriteLine($"mw-plugin-test: --support — '{args[i]}' holds an empty package name.");
                    return 2;
                }
                notReached = notReached.Union(names.Select(n => n.Trim()));
                break;
            }
            // 🚨 A module built OUTSIDE this image — the seam that lets a node repo gate content
            // against a module whose source lives in that repo (the platform image cannot build
            // it). Repeatable. Refused HERE, before a mesh exists, for the same reason --seed is:
            // a gate that quietly ran without a module it was told to load would refuse every
            // install needing that module's node types and blame the CONTENT.
            case "--module" when i + 1 < args.Length:
            {
                var modulePath = Path.GetFullPath(args[++i]);
                if (!File.Exists(modulePath))
                {
                    Console.Error.WriteLine(
                        $"mw-plugin-test: --module '{modulePath}' does not exist. Pass the module's "
                        + "ENTRY assembly (…/<Name>/<Name>.dll) and make sure it is mounted into "
                        + "the container.");
                    return 2;
                }
                externalModules.Add(modulePath);
                break;
            }
            // A value-taking option as the LAST argument would otherwise fall through to the default
            // case as "Unknown argument" — a misleading message for a missing value.
            case "--compile-timeout" or "--render-timeout" or "--tests-timeout" or "--allow" or "--report"
                or "--bake-output" or "--seed" or "--source-sha" or "--module" or "--app"
                or "--shard" or "--support":
                Console.Error.WriteLine($"Option '{args[i]}' requires a value. Try --help.");
                return 2;
            // Diagnostic: print the framework build identity this process resolves — the exact value
            // the bake keys bundles to and the seeder gates on (#1660 WS3). One line, `identity=<id>
            // provenance=<g<sha> | (unstamped)>`, then exit 0. Lets CI steps and operators verify
            // "would this build's bake be adoptable by that image?" without standing up a mesh, and
            // is what the surface-identity proof script drives.
            case "--print-framework-identity":
            {
                var provenance = MeshWeaver.Compiler.FrameworkBuildIdentity
                    .StampedIdentityOf(typeof(MeshWeaver.Compiler.FrameworkBuildIdentity).Assembly);
                Console.WriteLine(
                    $"identity={MeshWeaver.Graph.Configuration.PrebuiltAssemblySeeder.LiveFrameworkMvid} "
                    + $"provenance={provenance ?? "(unstamped)"}");
                return 0;
            }
            case "--help" or "-h":
                Console.WriteLine(
                    "usage: mw-plugin-test build <repo-root> [<package>... | all] ...   (see build --help)\n       mw-plugin-test platform-surface [<app-dir> --shared-frameworks <dir>] [--identity <id>] [--output <file>]   (see platform-surface --help)\n       mw-plugin-test <repo-root> [--compile-timeout <s>] [--render-timeout <s>] "
                    + "[--allow <file>] [--report <file>] [--seed <dir>] [--bake-output <dir>] "
                    + "[--source-sha <sha>] [--module <dll>]... [--app <dir>] [--shard <i>/<n>] [--support <package>,…] "
                    + "[--print-framework-identity]\n"
                    + "  --app <dir>: the platform host this gate must RUN AS (a portal image's /app); the "
                    + "run is refused before a mesh boots unless this process resolves that host's "
                    + "framework identity.\n"
                    + "  --shard <i>/<n>: gate only slice i of n of the discovered packages (1-based). The "
                    + "shard also INSTALLS that slice's dependency closure so its installs resolve, but "
                    + "does not gate it — every package is gated exactly once across the fan-out.\n"
                    + "  --support <package>,…: mounted packages the change does not reach. They are installed "
                    + "where a gated package needs them and gated by no shard.");
                return 0;
            default:
                if (args[i].StartsWith('-') || root is not null)
                {
                    Console.Error.WriteLine($"Unknown argument '{args[i]}'. Try --help.");
                    return 2;
                }
                root = args[i];
                break;
        }
    }

    if (gateApp is not null)
    {
        var live = MeshWeaver.Graph.Configuration.PrebuiltAssemblySeeder.LiveFrameworkMvid;
        if (GateHostCheck.Verify(gateApp, live) is { } hostProblem)
        {
            Console.Error.WriteLine($"mw-plugin-test: --app — {hostProblem}");
            return 2;
        }
        Console.WriteLine(
            $"platform host: '{Path.GetFullPath(gateApp)}' — this process resolves its framework "
            + $"identity {live}, so it judges as that host");
    }

    var options = new GateOptions
    {
        RepoRoot = root ?? ".",
        CompileTimeout = compileTimeout,
        RenderTimeout = renderTimeout,
        TestsTimeout = testsTimeout,
        BakeOutputDirectory = bakeOutput,
        SourceSha = sourceSha,
        Seed = seed,
        ExternalModules = externalModules,
        Shard = shard,
        NotReached = notReached,
        // The image's own type-set property (MeshWeaver#9313) — the control image closes it.
        ClosedTypeSet = GateClosedTypeSet.FromProcessEnvironment(),
    };

    Console.WriteLine($"mw-plugin-test: gating node repos under '{Path.GetFullPath(options.RepoRoot)}'");
    // Say which external modules are in play, always — a run that silently loaded none is
    // indistinguishable from one that loaded them, right up until an install is refused.
    foreach (var module in externalModules)
        Console.WriteLine($"external module: {module}");
    if (allowApplied)
        Console.WriteLine($"known-debt allowlist: {allowlist.Entries.Count} entr(ies)");
    // 🚨 ObserveCompletion, never Rx's own observable-to-Task bridge — see the ruling of
    // 2026-08-30 ("no ToTask ever") and ReactiveCompletion's remarks.
    var report = (await PluginGateRunner.Run(options).FirstAsync()
        .ObserveCompletion(ex => Console.Error.WriteLine(
            $"plugin gate faulted AFTER the report was produced — reported, not orphaned: {ex}")))!;
    if (reportPath is not null)
    {
        // Written for EVERY completed run — red, green, or fatal — and before any allowlist verdict:
        // the combo verifier folds the raw evidence itself, and a missing report must only ever mean
        // "the tester never completed", not "the run was red".
        var fullReportPath = Path.GetFullPath(reportPath);
        var reportDir = Path.GetDirectoryName(fullReportPath);
        if (!string.IsNullOrEmpty(reportDir))
            Directory.CreateDirectory(reportDir);
        File.WriteAllText(
            fullReportPath,
            JsonSerializer.Serialize(report.ToRunReport(), InstanceComboAssembler.Json));
        Console.WriteLine($"structured report written to '{fullReportPath}'");
    }
    if (!allowApplied)
    {
        report.WriteSummary(Console.Out);
        return report.ExitCode;
    }
    var verdict = GateVerdict.Evaluate(report, allowlist);
    report.WriteSummary(Console.Out, verdict);
    return report.FatalError is null && verdict.Success ? 0 : 1;
}
