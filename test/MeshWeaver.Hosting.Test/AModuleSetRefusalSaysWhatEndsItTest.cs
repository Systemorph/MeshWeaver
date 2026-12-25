using System;
using System.Collections.Concurrent;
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
        await landing.LandModule(
                AiModule, [(AiModule + ".dll", File.ReadAllBytes(typeof(BundleReader).Assembly.Location))],
                frameworkMvid: null, packagePath: "Plugins/AI", version: "4.0.13", minMeshVersion: null)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return landing;
    }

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
        running = "4.0.16798";
        await Wave(landing, Ai("4.14.0"), Notes("AI@^4.14.0"));    // the platform has rolled: the hold is stale

        Reported().Select(l => (l.Level, l.Template)).Should().Equal(
            (LogLevel.Error, Unexplained), (LogLevel.Error, Unexplained), (LogLevel.Error, Unexplained));
    }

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
