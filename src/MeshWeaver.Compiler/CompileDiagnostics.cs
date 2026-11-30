using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Lsp = MeshWeaver.Mesh.Services.LanguageServer;

namespace MeshWeaver.Compiler;

/// <summary>
/// Diagnostics shaping for dynamic NodeType compiles: the flattened failure summary, the
/// structured per-source-file re-derivation, and the source-discovery report. Pure over
/// <see cref="CompilationInputs"/> / Roslyn diagnostics; the scheduling and the write-backs stay
/// with the caller in MeshWeaver.Graph.
/// </summary>
public static class CompileDiagnostics
{
    /// <summary>
    /// Formats a failed Roslyn <c>Emit</c>'s diagnostics into a complete, never-empty error
    /// message — each line carries the diagnostic <c>CS####</c> id, severity, source line and
    /// message. Falls back to Warning-severity diagnostics when there are no Errors, and to an
    /// explanatory sentence when Emit failed with NO diagnostics at all (typically a missing
    /// source file or a configuration lambda referencing a type that was never compiled). The
    /// previous <c>Where(Severity == Error).Select(GetMessage)</c> produced a bare
    /// "Compilation failed for 'X':" whenever the failure carried no Error-severity diagnostic.
    /// </summary>
    internal static string FormatCompileFailure(string nodePath, IEnumerable<Diagnostic> diagnostics)
    {
        var joined = string.Join('\n', diagnostics
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .OrderByDescending(d => d.Severity)
            .Select(d =>
            {
                var loc = d.Location.IsInSource
                    ? $" (line {d.Location.GetLineSpan().StartLinePosition.Line + 1})"
                    : "";
                return $"{d.Id} {d.Severity}{loc}: {d.GetMessage()}";
            }));
        return !string.IsNullOrEmpty(joined)
            ? $"Compilation failed for '{nodePath}':\n{joined}"
            : $"Compilation failed for '{nodePath}': Roslyn emit failed but produced no error/warning "
              + "diagnostics — this usually means a source file was not found, or the configuration "
              + "lambda references a type that was never compiled (see the source-discovery report below).";
    }

    /// <summary>
    /// Sentinel FilePath for the generated skeleton tree — must match the one the LSP uses
    /// so skeleton-internal diagnostics (framework noise the user can't act on) are filtered out.
    /// </summary>
    internal const string SkeletonDiagnosticsPath = "__skeleton__.cs";

    /// <summary>
    /// Sentinel FilePath for the generated <c>global using</c> import scope (#1802) — filtered out
    /// of results for the same reason as the skeleton: generated, and not editable by the user.
    /// </summary>
    internal const string GlobalUsingsDiagnosticsPath = "__global_usings__.cs";

    /// <summary>
    /// Re-derives a failed compile's diagnostics in their structured, per-source-file form by
    /// assembling ONE LSP-style compilation (skeleton tree + one tree per src/test Code node,
    /// each carrying the MeshNode path as its <c>FilePath</c>) — exactly the model
    /// <see cref="SpeculativeCompilation"/> / the language service use, so a diagnostic's
    /// <see cref="Lsp.SourceLocation.SourcePath"/> is the Code node path. This is what lets the
    /// GUI mark each error at its exact line/column in a Monaco editor and link to the source.
    /// Synchronous, CPU-bound — the caller schedules it off the hub.
    /// </summary>
    /// <param name="inputs">The compilation inputs to diagnose.</param>
    /// <param name="ct">Stops the bind when the caller stops waiting — on the CPU lane an abandoned
    /// diagnose must release its slot, not run to the end holding it.</param>
    internal static IReadOnlyList<Lsp.DiagnosticInfo> DiagnoseInputs(CompilationInputs inputs, CancellationToken ct = default)
    {
        var trees = new List<SyntaxTree>(inputs.Sources.Length + 2)
        {
            CSharpSyntaxTree.ParseText(
                Microsoft.CodeAnalysis.Text.SourceText.From(inputs.SkeletonSource),
                inputs.ParseOptions, path: SkeletonDiagnosticsPath),
            // 🚨 The import scope, as `global using`. The per-file trees below give each diagnostic
            // the Code node's path (the whole point here), but a C# `using` is FILE-SCOPED, so
            // without this document the skeleton's preamble covers none of them and this reports
            // errors the emit path does not have — #1802, which put 12 phantom CS0246/CS0308 on a
            // NodeType whose assembly had built and loaded.
            CSharpSyntaxTree.ParseText(
                Microsoft.CodeAnalysis.Text.SourceText.From(inputs.GlobalUsingsSource),
                inputs.ParseOptions, path: GlobalUsingsDiagnosticsPath),
        };
        foreach (var (path, code) in inputs.Sources)
            trees.Add(CSharpSyntaxTree.ParseText(
                Microsoft.CodeAnalysis.Text.SourceText.From(code), inputs.ParseOptions, path: path));

        // Structured failure diagnostics are best-effort: pass no generator candidates so
        // RunSourceGenerators is a no-op here (the authoritative flat summary from the production
        // compile already reflects generation). Avoids loading any generator on every failed compile.
        var compilation = GeneratorPipeline.RunSourceGenerators(
            CSharpCompilation.Create(inputs.AssemblyName, trees, inputs.References, inputs.CompilationOptions),
            Array.Empty<string>(), new SourceGeneratorLedger(), inputs.AssemblyName,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, ct);

        var diags = compilation.GetDiagnostics(ct);
        if (diags.IsDefaultOrEmpty) return Array.Empty<Lsp.DiagnosticInfo>();

        var result = new List<Lsp.DiagnosticInfo>(diags.Length);
        foreach (var d in diags)
        {
            if (d.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning)) continue;
            // Generated-tree diagnostics are framework noise the user can't act on.
            var treePath = d.Location.SourceTree?.FilePath;
            if (treePath == SkeletonDiagnosticsPath || treePath == GlobalUsingsDiagnosticsPath) continue;
            result.Add(ToDiagnosticInfo(d));
        }
        // Errors first, then by file then position — stable order for the GUI.
        return result
            .OrderByDescending(d => d.Severity)
            .ThenBy(d => d.Location?.SourcePath, StringComparer.Ordinal)
            .ThenBy(d => d.Location?.Range.Start.Line ?? 0)
            .ToList();
    }

    internal static Lsp.DiagnosticInfo ToDiagnosticInfo(Diagnostic d)
    {
        Lsp.SourceLocation? location = null;
        if (d.Location.IsInSource && d.Location.SourceTree?.FilePath is { Length: > 0 } path)
        {
            var span = d.Location.GetLineSpan();
            location = new Lsp.SourceLocation(
                path,
                new Lsp.SourceRange(
                    new Lsp.SourcePosition(span.StartLinePosition.Line, span.StartLinePosition.Character),
                    new Lsp.SourcePosition(span.EndLinePosition.Line, span.EndLinePosition.Character)));
        }
        return new Lsp.DiagnosticInfo(d.Id, MapDiagnosticSeverity(d.Severity), d.GetMessage(), location);
    }

    internal static Lsp.DiagnosticSeverity MapDiagnosticSeverity(DiagnosticSeverity s) => s switch
    {
        DiagnosticSeverity.Hidden => Lsp.DiagnosticSeverity.Hidden,
        DiagnosticSeverity.Info => Lsp.DiagnosticSeverity.Info,
        DiagnosticSeverity.Warning => Lsp.DiagnosticSeverity.Warning,
        DiagnosticSeverity.Error => Lsp.DiagnosticSeverity.Error,
        _ => Lsp.DiagnosticSeverity.Info,
    };

    /// <summary>Formats the source-discovery report appended to every compile failure: every
    /// executed query and every matched Code path.</summary>
    internal static string BuildSourceDiscoveryReport(
        IReadOnlyList<string> executedQueries, IReadOnlyList<string> matchedCodePaths)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Executed source queries ({executedQueries.Count}):");
        foreach (var q in executedQueries)
            sb.AppendLine($"  - {q}");
        sb.AppendLine($"Matched Code nodes ({matchedCodePaths.Count}):");
        if (matchedCodePaths.Count == 0)
            sb.AppendLine("  (none) — the configuration lambda cannot reference types because no source files were included. Check that your Source Code nodes exist and that the NodeType's `sources` list points at them.");
        else
            foreach (var p in matchedCodePaths)
                sb.AppendLine($"  - {p}");
        return sb.ToString();
    }

    /// <summary>
    /// How many diagnostic lines of <c>compileError</c> the LOGGED report carries. The complete
    /// set still travels on the exception (printed after the message by the console formatter)
    /// and is written to <c>NodeTypeDefinition.CompilationDiagnostics</c>; this bounds only the
    /// copy that has to survive a fixed-size evidence capture.
    /// </summary>
    internal const int MaxLoggedDiagnosticLines = 12;

    /// <summary>
    /// How many matched Code paths the LOGGED report lists. The full list is in the compile's own
    /// ActivityLog (<c>get @{Type}/_Activity/compile-…</c>), which has no size cap.
    /// </summary>
    internal const int MaxLoggedMatchedPaths = 8;

    /// <summary>
    /// Whether a NodeType's <c>PendingRetirement</c> stamp marks it retired — the same predicate
    /// the bake gate's <c>ClassifyCompileFailure</c> branches on first.
    /// </summary>
    internal static bool IsRetired(string? pendingRetirement) => pendingRetirement is { Length: > 0 };

    /// <summary>
    /// Who owns the SOURCE of a NodeType whose compile failed — the answer the failure report states
    /// and the structured fields carry (owner decision 2026-11-30, after Systemorph/MeshWeaver#8662,
    /// #8658 and #8529 were auto-filed on the core repository).
    /// </summary>
    /// <param name="Kind"><see cref="PackageOwner"/> when the partition root carries a module
    /// version (a <c>Store/Plugin</c> package synced from its repository), otherwise
    /// <see cref="SpaceOwner"/> (mesh-authored source in a user's or client's own space).</param>
    /// <param name="Package">The owning package id — the partition root's id — for a package; null
    /// for a space, so no structured field ever names a space as if it were a package.</param>
    /// <param name="ModuleVersion">The package's module version as the type's record holds it.</param>
    internal readonly record struct CompileFailureOwner(string Kind, string? Package, string? ModuleVersion);

    /// <summary><see cref="CompileFailureOwner.Kind"/> of a versioned package's type.</summary>
    internal const string PackageOwner = "package";

    /// <summary><see cref="CompileFailureOwner.Kind"/> of a type authored in a space's own content.</summary>
    internal const string SpaceOwner = "space";

    /// <summary>
    /// The owner of <paramref name="nodePath"/>'s source. A package is recognised by
    /// <c>NodeTypeDefinition.CurrentModuleVersion</c> — the partition root's <c>content.version</c>,
    /// which only a versioned package root carries and which is null "for a mesh-authored type" —
    /// and its id is the partition root, the first path segment (a package IS its partition).
    /// </summary>
    /// <param name="nodePath">The NodeType whose compile failed.</param>
    /// <param name="currentModuleVersion">The type's <c>CurrentModuleVersion</c>.</param>
    /// <returns>The owner.</returns>
    internal static CompileFailureOwner OwnerOf(string nodePath, string? currentModuleVersion)
    {
        var root = nodePath.Split('/', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return currentModuleVersion is { Length: > 0 } && root is { Length: > 0 }
            ? new CompileFailureOwner(PackageOwner, root, currentModuleVersion)
            : new CompileFailureOwner(SpaceOwner, null, null);
    }

    /// <summary>
    /// 🚨 THE single report of a compile failure — the level AND the text, decided together.
    ///
    /// <para><b>The rule (owner decision 2026-11-30).</b> A compile failure is reported at
    /// <c>Warning</c>, whatever the type. A failed compile means ONE NodeType's <c>Source/</c> did not
    /// compile and that type parks; the compiler itself is not faulty, and the failure belongs to
    /// whoever owns that source — the package's repository for a package type, the space owner for
    /// mesh-authored source — never to the platform. At <c>Error</c> the red-log watcher filed every
    /// such failure as a public issue on the CORE repository (#8662, #8658, #8529), including ones
    /// whose source was a client's own space. The durable, per-type signal is the type's own
    /// <c>CompilationStatus</c> / <c>CompilationError</c> record, and a package's repository already
    /// refuses a NodeType that does not compile at its PR gate.</para>
    ///
    /// <para>No compiled NodeType the funnel sees is platform-shipped code — the platform's own types
    /// are compiled into the image — so there is no case left that is incident-grade for core.</para>
    ///
    /// <para><b>Structured fields.</b> The line is logged inside a scope carrying
    /// <c>NodeTypePath</c>, <c>CompileFailureOwner</c> (<see cref="PackageOwner"/> /
    /// <see cref="SpaceOwner"/>) and, for a package, <c>OwningPackage</c> and
    /// <c>OwningModuleVersion</c>; the text states the owner on its second line, so a reader of the
    /// console line (and the watcher's parser) sees it too.</para>
    ///
    /// <para>A RETIRED type (#5219) still says so on its own line — the retirement's expected
    /// consequence, not a regression.</para>
    /// </summary>
    /// <param name="logger">The compile service's logger.</param>
    /// <param name="exception">The compile failure, attached so the full diagnostics print.</param>
    /// <param name="nodePath">The node whose compile failed.</param>
    /// <param name="pendingRetirement">The owning NodeType's <c>PendingRetirement</c> stamp.</param>
    /// <param name="currentModuleVersion">The NodeType's <c>CurrentModuleVersion</c> — non-null only
    /// for a versioned package's type (see <see cref="OwnerOf"/>).</param>
    /// <param name="executedQueries">Every source query the compile ran.</param>
    /// <param name="matchedCodePaths">Every Code node those queries matched.</param>
    /// <returns>The level the failure was reported at.</returns>
    internal static Microsoft.Extensions.Logging.LogLevel ReportCompileFailure(
        Microsoft.Extensions.Logging.ILogger logger,
        Exception exception,
        string nodePath,
        string? pendingRetirement,
        string? currentModuleVersion,
        IReadOnlyList<string> executedQueries,
        IReadOnlyList<string> matchedCodePaths)
    {
        const Microsoft.Extensions.Logging.LogLevel level = Microsoft.Extensions.Logging.LogLevel.Warning;
        var owner = OwnerOf(nodePath, currentModuleVersion);
        var fields = new Dictionary<string, object?>
        {
            ["NodeTypePath"] = nodePath,
            ["CompileFailureOwner"] = owner.Kind,
        };
        if (owner.Package is { } package)
        {
            fields["OwningPackage"] = package;
            fields["OwningModuleVersion"] = owner.ModuleVersion;
        }
        using (logger.BeginScope<IReadOnlyDictionary<string, object?>>(fields))
            Microsoft.Extensions.Logging.LoggerExtensions.Log(
                logger, level, exception, "{CompileFailure}",
                FormatCompileFailureReport(
                    nodePath, exception.Message, executedQueries, matchedCodePaths, pendingRetirement,
                    owner));
        return level;
    }

    /// <summary>The owner line of a failure report — see <see cref="FormatCompileFailureReport"/>.</summary>
    internal static string OwnerLine(CompileFailureOwner owner) =>
        owner.Package is { } package
            ? $"Owner: package '{package}' (module {owner.ModuleVersion}) — the package's repository owns "
              + "this source; not a platform defect."
            : "Owner: the space that authored this source (its partition root carries no module "
              + "version) — the space owner's to fix; not a platform defect.";

    /// <summary>
    /// 🚨 THE failure report the compile pipeline's single reporting funnel LOGS — and the order of
    /// its sections is the whole point (issue #1840).
    ///
    /// <para><b>What went wrong.</b> The funnel logged
    /// <c>LogError(ex, "Failed to compile assembly for node {NodePath}. {Diagnostics}", path,
    /// sourceDiscoveryReport)</c>. The compiler diagnostics were never discarded — they ride on
    /// <c>CompilationException.Message</c> (pinned by
    /// <c>CompileFailureReportedOnceTest.Failed_emit_throws_the_full_diagnostics_and_logs_nothing</c>)
    /// and the console formatter prints the exception AFTER the message. But the message it printed
    /// first was the source-discovery report, whose length scales with the number of matched Code
    /// nodes — 26 of them for <c>…/Northwind/AnalyticsCatalog</c>, about 2.4 kB. The red-log watcher
    /// keeps <c>LogWatcherOptions.MaxSampleLength</c> (2000) characters of a burst
    /// (<c>BurstAggregator.Truncate</c>), so the evidence attached to the incident ended
    /// <c>…[truncated]</c> partway down the node listing and the exception — the only actionable
    /// part — never made it into the ticket. An operator reading the incident could see 26 file
    /// names and not one compiler error.</para>
    ///
    /// <para><b>The rule this encodes.</b> A failure report is ordered by ACTIONABILITY, because
    /// everything downstream of the logger truncates from the END: the node, then the compiler's
    /// own verdict, then the source-discovery context. The listing that scales with the input is
    /// bounded here and kept in full where nothing truncates it (the ActivityLog and
    /// <c>CompilationDiagnostics</c>), so a big source set can never crowd out the diagnostics
    /// again.</para>
    ///
    /// <para>Pure — no hub, no logger, no I/O — so the ordering invariant is asserted directly.</para>
    /// </summary>
    /// <param name="nodePath">The NodeType whose compile failed.</param>
    /// <param name="compileError">The compiler's verdict — <c>CompilationException.Message</c>,
    /// i.e. the output of <see cref="FormatCompileFailure"/> for a Roslyn failure.</param>
    /// <param name="executedQueries">Every source query the compile ran.</param>
    /// <param name="matchedCodePaths">Every Code node those queries matched.</param>
    /// <param name="pendingRetirement">The owning NodeType's <c>PendingRetirement</c> stamp, if
    /// any — a retired type's report says so on its second line (#5219).</param>
    /// <param name="owner">Who owns the source, when the caller knows — stated on its own line.</param>
    internal static string FormatCompileFailureReport(
        string nodePath,
        string? compileError,
        IReadOnlyList<string> executedQueries,
        IReadOnlyList<string> matchedCodePaths,
        string? pendingRetirement = null,
        CompileFailureOwner? owner = null)
    {
        var sb = new System.Text.StringBuilder();

        // 1. WHAT failed. One short line, so the two facts below always start inside any budget.
        sb.Append("Failed to compile assembly for node '").Append(nodePath).AppendLine("'.");
        // 1b. …and, for a type its repository has RETIRED, that this is the retirement's expected
        //     consequence rather than a regression — the same content verdict the bake gate gives
        //     it (PreWarmStatus.Retired). Short, so the diagnostics below still start inside budget.
        if (IsRetired(pendingRetirement))
            sb.Append("Retired by its repository and held only for its remaining instances (")
                .Append(pendingRetirement)
                .AppendLine("). Expected until those instances are retyped or deleted; not a regression.");
        // 1c. WHO owns the source (owner decision 2026-11-30) — one short line, so the diagnostics
        //     below still start inside any capture budget.
        if (owner is { } o)
            sb.AppendLine(OwnerLine(o));

        // 2. WHY — the compiler's own verdict, FIRST, because it is the only part that says what to
        //    change. Bounded by line count, never by a character cut that could slice a CS id in half.
        sb.AppendLine("--- Compiler diagnostics ---");
        if (string.IsNullOrWhiteSpace(compileError))
            sb.AppendLine("  (the failure carried no message — see the exception below)");
        else
        {
            var lines = compileError.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length && i < MaxLoggedDiagnosticLines; i++)
                sb.AppendLine(lines[i]);
            if (lines.Length > MaxLoggedDiagnosticLines)
                sb.AppendLine(
                    $"  … and {lines.Length - MaxLoggedDiagnosticLines} more diagnostic line(s) — "
                    + "the complete set is on the exception below and in the NodeType's "
                    + "CompilationDiagnostics.");
        }

        // 3. WHERE the compile looked. Queries first (there are a handful and they explain an empty
        //    or surprising source set), then a BOUNDED sample of what they matched.
        sb.AppendLine("--- Source discovery ---");
        sb.AppendLine($"Executed source queries ({executedQueries.Count}):");
        foreach (var q in executedQueries)
            sb.AppendLine($"  - {q}");

        if (matchedCodePaths.Count == 0)
        {
            sb.AppendLine("Matched Code nodes (0):");
            sb.AppendLine(
                "  (none) — the configuration lambda cannot reference types because no source files "
                + "were included. Check that your Source Code nodes exist and that the NodeType's "
                + "`sources` list points at them.");
            return sb.ToString();
        }

        var listed = Math.Min(matchedCodePaths.Count, MaxLoggedMatchedPaths);
        sb.AppendLine(matchedCodePaths.Count > listed
            ? $"Matched Code nodes ({matchedCodePaths.Count}, first {listed} listed):"
            : $"Matched Code nodes ({matchedCodePaths.Count}):");
        for (var i = 0; i < listed; i++)
            sb.AppendLine($"  - {matchedCodePaths[i]}");
        if (matchedCodePaths.Count > listed)
            sb.AppendLine(
                $"  … and {matchedCodePaths.Count - listed} more — the full list is in the compile's "
                + "ActivityLog, which is not size-capped.");
        return sb.ToString();
    }
}
