using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 Systemorph/MeshWeaver#10142 — an unmet requirement says what ENDS it. A dependency whose install
/// record holds a satisfying version for a newer platform is a wait and logged at Warning; a dependency that is
/// already above the range, or behind with no known reason, stays an Error.
///
/// <para>#10374 — a version an update pass is known to bring in is a wait too: every first wave after a platform
/// roll meets holds that the new platform has just ended.</para>
///
/// <para>The real <see cref="ModuleLandingService"/> lands and proposes, and the hold sentence is the one the
/// platform-floor gate writes (<see cref="PackagePlatformFloorGate.HeldSentence"/>); only the logger and the
/// running platform version are supplied.</para>
/// </summary>
public class AModuleSetRefusalSaysWhatEndsItTest : IDisposable
{
    private const string AiModule = "MeshWeaver.AI";
    private const string Running = "4.0.16787";
    private const string Waiting = "[ModuleSet] WAITING for platform {Platform} — an installed package's requirement is not met, and only what depends on it is held back: {Unmet}";
    private const string Unexplained = "[ModuleSet] an installed package's requirement is NOT met, and only what depends on it is held back: {Unmet}";
    private const string NextPass = "[ModuleSet] WAITING for an update pass — an installed package's requirement is not met, and only what depends on it is held back: {Unmet}";
    private const string ByHand = "[ModuleSet] an installed package's dependency has to be UPDATED BY HAND, its update policy keeps it from updating by itself: {Unmet}";
    private const string Never = "[ModuleSet] an installed package has to be UPDATED: no later dependency build meets its requirement, and it is held back with what depends on it: {Unmet}";

    private readonly string root = Path.Combine(Path.GetTempPath(), "mw-10142-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly RecordingLogger log = new();
    private string running = Running;

    public AModuleSetRefusalSaysWhatEndsItTest() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* a temp directory that outlives the test is harmless */ }
        catch (UnauthorizedAccessException) { /* likewise */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>AI as installed, holding <paramref name="heldVersion"/> for platform 4.0.16798 when one is given.</summary>
    private static PackageManifest Ai(string? heldVersion = null)
    {
        var record = new PackageManifest
        {
            Id = "AI", Name = "AI", Kind = PackageKind.NodeRepo, TargetPartition = "AI", SourceFolder = "AI",
            Version = "4.0.13", ReleasedVersion = "4.0.13", Module = AiModule,
            UpdatePolicy = PackageUpdatePolicy.Auto, AutoUpdate = true,
        };
        return heldVersion is null ? record : record with
        {
            HeldUpdate = PackagePlatformFloorGate.HeldSentence(
                record with { Version = heldVersion, ReleasedVersion = heldVersion },
                PlatformFloor.Evaluate("4.0.16798", Running)),
        };
    }

    private static PackageManifest Notes(string requirement) => new()
    {
        Id = "Notes", Name = "Notes", Kind = PackageKind.NodeRepo, TargetPartition = "Notes", SourceFolder = "Notes",
        Version = "1.0.0", ReleasedVersion = "1.0.0", Requires = [requirement],
    };

    private async Task<ModuleLandingService> Landed()
    {
        var landing = new ModuleLandingService(log, root) { RunningPlatformVersion = () => running };
        await Land(landing, "4.0.13");
        return landing;
    }

    private static Task Land(ModuleLandingService landing, string version) =>
        landing.LandModule(
                AiModule, [(AiModule + ".dll", File.ReadAllBytes(typeof(BundleReader).Assembly.Location))],
                frameworkMvid: null, packagePath: "Plugins/AI", version: version, minMeshVersion: null)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    /// <summary>One wave with an unmet floor. It is proposed without what the floor holds back (#9295).</summary>
    private async Task Wave(ModuleLandingService landing, params PackageManifest[] records)
    {
        await landing.ProposeCheckedModuleSet(records)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        var proposed = ModuleSetStore.Read(root).Proposed;
        Assert.NotNull(proposed);
        proposed.Generations.Keys.Should().Contain(AiModule,
            "whatever ends the hold, the unrelated module is proposed");
    }

    private (LogLevel Level, string Template, string Message)[] Reported() =>
        [.. log.Lines.Where(l => l.Template.StartsWith("[ModuleSet]", StringComparison.Ordinal)
            && !l.Template.StartsWith("[ModuleSet] landing wave complete", StringComparison.Ordinal))];

    [Fact]
    public async Task ADependencyHeldForANewerPlatform_IsAWait_ReportedOnceAtWarning()
    {
        using var landing = await Landed();
        for (var wave = 0; wave < 3; wave++)
            await Wave(landing, Ai("4.12.1"), Notes("AI@^4.12.0"));

        Reported().Select(l => (l.Level, l.Template)).Should().Equal(
            (LogLevel.Warning, Waiting), (LogLevel.Debug, Waiting), (LogLevel.Debug, Waiting));
        Reported()[0].Message.Should().Contain("WAITING for platform 4.0.16798").And.Contain("'AI' 4.12.1 meets it");
    }

    [Fact]
    public async Task AHoldThatDoesNotExplainTheRefusal_LeavesItAnError()
    {
        using var landing = await Landed();
        await Wave(landing, Ai(), Notes("AI@^4.12.0"));            // no hold at all
        await Wave(landing, Ai("4.11.0"), Notes("AI@^4.13.0"));    // the held version would not meet it either
        await Wave(landing, Ai() with { HeldUpdate = NotInstalled("4.14.0") }, Notes("AI@^4.14.0")); // somebody has to install it

        Reported().Select(l => (l.Level, l.Template)).Should().Equal(
            (LogLevel.Error, Unexplained), (LogLevel.Error, Unexplained), (LogLevel.Error, Unexplained));
        Reported()[0].Message.Should().Contain("update 'AI', or uninstall 'Notes'", "a real case names what to do");
        Reported()[2].Message.Should().Contain("'AI' 4.14.0 meets it and needs a package that is not installed here")
            .And.Contain("package 'Extra'").And.Contain("install that package, or uninstall 'Notes'")
            .And.NotContain("is known here", "the held version is known");
    }

    /// <summary>The reported case (#10374): the platform has rolled, and the record still carries the hold the
    /// new platform ends.</summary>
    [Fact]
    public async Task AHoldThePlatformRollHasJustEnded_IsAWaitForTheNextPass_ReportedOnceAtWarning()
    {
        using var landing = await Landed();
        running = "4.0.16798";
        for (var wave = 0; wave < 3; wave++)
            await Wave(landing, Ai("4.14.0"), Notes("AI@^4.14.0"));

        Reported().Select(l => (l.Level, l.Template)).Should().Equal(
            (LogLevel.Warning, NextPass), (LogLevel.Debug, NextPass), (LogLevel.Debug, NextPass));
        Reported()[0].Message.Should().Contain("'AI' 4.14.0 meets it and waited for a platform that runs here now");
    }

    [Fact]
    public async Task AVersionTheRecordHasButTheSetDoesNot_IsAWait()
    {
        using var landing = await Landed();
        await Wave(landing, Ai() with { ReleasedVersion = "4.14.0" }, Notes("AI@^4.14.0")); // its module has not landed yet
        await Wave(landing, Ai() with { HeldUpdate = "held: 4.15.0 — 'AI' is kept by its sync source" }, Notes("AI@^4.15.0"));

        Reported().Select(l => (l.Level, l.Template)).Should().Equal((LogLevel.Warning, NextPass), (LogLevel.Warning, NextPass));
        Reported()[0].Message.Should().Contain("its module has not landed yet");
        Reported()[1].Message.Should().Contain("is kept by its sync source", "the hold's own reason is passed on");
    }

    /// <summary>A record says what is INSTALLED (#10379): on a package a sync source owns the released version can
    /// stay behind while the version moves on, and a hold on a later version says nothing about the installed one.</summary>
    [Fact]
    public async Task TheInstalledVersion_IsReadFromTheWholeRecord_WhateverItHolds()
    {
        using var landing = await Landed();
        await Wave(landing, Ai() with { Version = "4.14.0" }, Notes("AI@^4.14.0"));
        await Wave(landing, Ai() with { Version = "2f1c9ab", ReleasedVersion = "4.15.0", HeldUpdate = NotInstalled("4.16.0") },
            Notes("AI@^4.15.0"));

        Reported().Select(l => (l.Level, l.Template)).Should().Equal((LogLevel.Warning, NextPass), (LogLevel.Warning, NextPass));
        Reported()[0].Message.Should().Contain("'AI' 4.14.0 meets it and is installed");
        Reported()[1].Message.Should().Contain("'AI' 4.15.0 meets it and is installed");
    }

    /// <summary>The same facts are no wait where the dependency does not update by itself.</summary>
    [Fact]
    public async Task ADependencyThatDoesNotUpdateByItself_IsAnError_NamingItsPolicy()
    {
        using var landing = await Landed();
        var manual = Ai("4.14.0") with { UpdatePolicy = PackageUpdatePolicy.None, AutoUpdate = false };
        await Wave(landing, manual, Notes("AI@^4.14.0"));  // nobody can update it before the roll
        running = "4.0.16798";
        await Wave(landing, manual, Notes("AI@^4.14.0"));

        Reported().Select(l => (l.Level, l.Template)).Should().Equal((LogLevel.Warning, Waiting), (LogLevel.Error, ByHand));
        Reported()[0].Message.Should().Contain("its update policy is None): update it after the platform roll");
        Reported()[1].Message.Should().Contain("its update policy is None): update it to a version that meets it");
    }

    /// <summary>The updater holds nothing against a platform it cannot read, so its next pass installs the version.</summary>
    [Fact]
    public async Task AnUnreadablePlatform_LeavesAWaitForTheNextPass()
    {
        using var landing = await Landed();
        running = "";
        await Wave(landing, Ai("4.14.0"), Notes("AI@^4.14.0"));

        Reported().Select(l => (l.Level, l.Template)).Should().Equal((LogLevel.Warning, NextPass));
    }

    /// <summary>No module is held for a package without one, so the activation report has to name it itself.</summary>
    [Fact]
    public async Task TheActivationReportNamesTheRequirement_AndWhatEndsIt_UntilItIsMet()
    {
        using var landing = await Landed();
        ModuleActivationReport Report() => new PendingModuleActivations(root).Read(ImmutableHashSet<string>.Empty);

        await Wave(landing, Ai(), Notes("AI@^4.14.0"));
        var real = Report().UnmetRequirements.Should().ContainSingle().Which;
        (real.Package, real.Requirement, real.LoadedVersion, real.IsWait).Should().Be(("Notes", "AI@^4.14.0", "4.0.13", false));
        Report().Describe().Should().Contain("needs somebody to act").And.Contain("uninstall 'Notes'");

        await Task.Delay(20, TestContext.Current.CancellationToken);
        await Wave(landing, Ai("4.14.0"), Notes("AI@^4.14.0"));
        var wait = Report().UnmetRequirements.Should().ContainSingle().Which;
        (wait.IsWait, wait.Since).Should().Be((true, real.Since), "the same requirement is unmet, so it keeps its start");
        Report().Describe().Should().Contain("waiting since").And.Contain("needs platform ≥ 4.0.16798");

        await Land(landing, "4.14.0");
        Report().UnmetRequirements.Should().BeEmpty("another version landed, whatever the last wave recorded");
        await Wave(landing, Ai() with { ReleasedVersion = "4.14.0" }, Notes("AI@^4.14.0"));
        Report().HasUnmetRequirements.Should().BeFalse();
    }

    private static string NotInstalled(string version) =>
        PackageDependencyFloorGate.HeldSentence(Ai() with { ReleasedVersion = version },
            new UnmetPackageDependency("Extra@^1.0.0", "Extra", "", "") { NotInstalledBecause = "the source does not offer it" });

    [Fact]
    public async Task ADependencyAlreadyAboveTheRange_StaysAnError_AndSaysOnlyTheDependentCanEndIt()
    {
        using var landing = await Landed();
        await Wave(landing, Ai("4.12.1"), Notes("AI@^3.2.0"));

        var line = Reported().Should().ContainSingle().Which;
        (line.Level, line.Template).Should().Be((LogLevel.Error, Never));
        line.Message.Should().Contain("'Notes' itself has to be updated");
    }

    [Fact]
    public async Task ARefusalThatBecomesAWait_IsReportedAgain()
    {
        using var landing = await Landed();
        await Wave(landing, Ai(), Notes("AI@^4.12.0"));
        await Wave(landing, Ai("4.12.1"), Notes("AI@^4.12.0"));

        Reported().Select(l => (l.Level, l.Template)).Should().Equal((LogLevel.Error, Unexplained), (LogLevel.Warning, Waiting));
    }

    [Theory]
    [InlineData("^4.12.0", "4.0.13", false)]
    [InlineData("^3.2.0", "4.0.13", true)]
    [InlineData("~4.0.0", "4.1.0", true)]
    [InlineData("=4.0.0", "4.0.13", true)]
    [InlineData("4.1.0", "4.0.13", false)]
    [InlineData(">=4.1.0", "4.0.13", false)]
    [InlineData(">4.0.13", "4.0.13", false)]
    [InlineData("^4.0.0", "4.0.13", false)]
    [InlineData("", "4.0.13", false)]
    [InlineData("latest", "4.0.13", false)]
    public void OnlyAVersionBeyondTheRange_IsAbove(string range, string version, bool above) =>
        PackageRequirement.IsAbove(range, version).Should().Be(above);

    /// <summary>Records every line with its level, template and rendered message.</summary>
    private sealed class RecordingLogger : ILogger<ModuleLandingService>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Template, string Message)> lines = new();

        public (LogLevel Level, string Template, string Message)[] Lines => [.. lines];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => lines.Enqueue((logLevel,
                (state as System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, object?>>)?
                    .FirstOrDefault(p => p.Key == "{OriginalFormat}").Value as string ?? "",
                formatter(state, exception)));
    }
}
