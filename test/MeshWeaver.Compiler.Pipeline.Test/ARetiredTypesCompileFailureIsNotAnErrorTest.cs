using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using MeshWeaver.Fixture;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🔴 <b>A RETIRED type's compile failure is not incident-grade — Systemorph/MeshWeaver#5219.</b>
///
/// <para>When a repository stops carrying a NodeType whose instances still exist, the import HOLDS
/// the type and stamps <c>NodeTypeDefinition.PendingRetirement</c>. Its sources then reference
/// symbols that are gone, so its compile fails by design, and the bake gate classifies that
/// failure as <c>Retired</c>: "not a regression". The compile funnel did not ask the same
/// question. It logged the failure at <c>Error</c> before and regardless of that verdict, so
/// the red-log watcher kept incident <c>0e19a398d30973fc</c> alive. On memex.systemorph.com,
/// <c>Crm/Client</c> failed this way on every pod boot (2,206 occurrences by 2026-10-08) while
/// that instance's own <c>/health</c> read "1 retired by their repository — Crm/Client".</para>
///
/// <para>Since the owner decision of 2026-11-30 EVERY compile failure is reported at <c>Warning</c>
/// (see <c>ACompileFailureIsTheSourceOwnersTest</c>); these tests keep pinning that a retired type's
/// line still says it is retired, and that the bake gate still tells the two apart.</para>
/// </summary>
public class ARetiredTypesCompileFailureIsNotAnErrorTest
{
    /// <summary>The stamp shape <c>NodeTypeInstanceProbe.PendingRetirementOf</c> writes.</summary>
    private const string Stamp =
        "retired by Systemorph/MeshWeaver.Plugins sync at 2026-09-24T16:29:03Z; held for 7 instance(s): "
        + "ExampleRe, SchenkerLabs, …";

    /// <summary>The live failure: the retired type's sources name the types Phase C deleted.</summary>
    private static CompilationException CrmClientFailure() => new(
        "Crm/Client",
        "Compilation failed for 'Crm/Client':\n"
        + "CS0246 Error (line 8073): The type or namespace name 'ClientContent' could not be found\n"
        + "CS0117 Error (line 459): 'CrmQueries' does not contain a definition for 'ClientType'");

    private static readonly ImmutableList<string> Queries = ImmutableList.Create("Crm/Client/Source scope:descendants");
    private static readonly ImmutableList<string> Matched = ImmutableList.Create("Crm/Client/Source/ClientLayoutAreas");

    private static NodeTypeDefinition Definition(string? pendingRetirement) => new()
    {
        PendingRetirement = pendingRetirement,
        LastCompileSucceededAt = DateTimeOffset.Parse("2026-09-15T00:00:00Z"),
        CurrentSourceVersions = ImmutableDictionary<string, long>.Empty
            .Add("Crm/Client/Source/ClientLayoutAreas", 12),
    };

    [Fact]
    public void ARetiredTypesFailure_IsReportedOnce_AtWarning_AndSaysWhy()
    {
        var logger = new RecordingLogger();

        CompileDiagnostics.ReportCompileFailure(
            logger, CrmClientFailure(), "Crm/Client", Stamp, currentModuleVersion: null, Queries, Matched);

        var line = logger.Records.Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning,
            "the repository withdrew this type on purpose and the bake gate already reads its "
            + "failure as Retired, not a regression; at Error the red-log watcher re-ticketed it on "
            + "every pod boot (#5219)");
        line.Message.Should().Contain("Retired by its repository")
            .And.Contain(Stamp, "the line names who retired it and which instances keep it alive")
            .And.Contain("CS0246", "the compiler's verdict is still in the report, not dropped");
    }

    [Fact]
    public void AnUnstampedTypesFailure_IsAlsoAWarning_ButNotCalledRetired()
    {
        var logger = new RecordingLogger();

        CompileDiagnostics.ReportCompileFailure(
            logger, CrmClientFailure(), "Crm/Client", pendingRetirement: null, currentModuleVersion: "4.1.0",
            Queries, Matched);

        var line = logger.Records.Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning,
            "since the owner decision of 2026-11-30 every compile failure is the source owner's, not "
            + "core's: at Error the red-log watcher filed them on the core repository (#8662, #8658, #8529)");
        line.Message.Should().NotContain("Retired by its repository",
            "only a stamped type is called retired; an unstamped failure is a defect in its own source");
    }

    [Theory]
    [InlineData(Stamp, PreWarmStatus.Retired)]
    [InlineData(null, PreWarmStatus.CompileError)]
    [InlineData("", PreWarmStatus.CompileError)]
    public void TheBakeGatesVerdictStillTellsRetiredApart_WhileTheLevelIsWarningForBoth(
        string? stamp, PreWarmStatus expectedVerdict)
    {
        var definition = Definition(stamp);

        DynamicTypePreWarmer.ClassifyCompileFailure(definition, "Crm/Client")
            .Should().Be(expectedVerdict, "the bake gate's classification is unchanged");
        CompileDiagnostics.ReportCompileFailure(
                new RecordingLogger(), CrmClientFailure(), "Crm/Client",
                definition.PendingRetirement, currentModuleVersion: null, Queries, Matched)
            .Should().Be(LogLevel.Warning,
                "the verdict lives on the type's record and in the bake gate; the log line is never "
                + "incident-grade for the platform");
    }

    /// <summary>
    /// 🚨 <b>The compile service reports through <see cref="CompileDiagnostics.ReportCompileFailure"/>
    /// and nothing else.</b> A funnel that went back to a direct <c>LogError</c> would pass every
    /// test above while ticketing retired types again. This guard is what fails if that happens.
    /// </summary>
    [Fact]
    public void TheCompileServiceReportsFailuresOnlyThroughTheClassifyingReporter()
    {
        var src = Path.Combine(RepoPaths.Root, "src");
        var service = File.ReadAllText(
            Path.Combine(src, "MeshWeaver.Compiler.Pipeline", "MeshNodeCompilationService.cs"));

        Regex.Matches(service, @"CompileDiagnostics\.ReportCompileFailure\(").Count.Should().Be(1,
            "the single compile-failure funnel reports through the reporter that picks the level");

        var direct = new Regex(@"Log(Error|Critical|Warning)\([^;]*FormatCompileFailureReport", RegexOptions.Singleline);
        // The reporter's own home is the one site allowed to format AND log the report (and its
        // XML docs quote the old LogError template that it replaced).
        var reporterHome = Path.Combine("MeshWeaver.Compiler", "CompileDiagnostics.cs");
        var offenders = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => Path.GetRelativePath(src, f) != reporterHome)
            .Where(f => direct.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(src, f))
            .ToImmutableList();
        offenders.Should().BeEmpty(
            "logging FormatCompileFailureReport directly fixes the level by hand and skips the "
            + "retirement check (#5219). Offenders: " + string.Join(", ", offenders));
    }

    private sealed class RecordingLogger : ILogger
    {
        private ImmutableList<(LogLevel Level, string Message)> records = ImmutableList<(LogLevel Level, string Message)>.Empty;

        public IReadOnlyList<(LogLevel Level, string Message)> Records => records;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => records = records.Add((logLevel, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
