using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 Systemorph/MeshWeaver#6192 — a STANDING module-set refusal is logged once per change, not on
/// every landing wave.
///
/// <para><b>The measured case (2026-12-19).</b> A replica held on an older platform cannot load the
/// dependency build that newer packages require, so every landing wave refuses the set:
/// <c>[ModuleSet] NOT proposing the landed module set: '{pkg}' requires …@^…</c>. The refusal is
/// correct and stands until the platform rolls — but it was logged at Error on every wave on every
/// replica, at least 2,700 lines a day on one instance's three pods.</para>
///
/// <para><b>The rule pinned here.</b> The first refusal of a fact (dependent, requirement, loaded
/// build, platform) is logged at Error; the same fact on later waves at Debug, and the fault the
/// callers log says it is a repeat (<see cref="ModuleSetRefusedException.Repeat"/>). A NEW fact is
/// logged at Error again, and a refusal that cleared and returns is news again. Hold-backs follow
/// the same rule at Warning. The refusal ITSELF is unchanged: the set is still not proposed.</para>
///
/// <para>Real seams: the real <see cref="ModuleLandingService"/> lands real assembly bytes into a
/// throwaway module root and proposes through <see cref="ModuleLandingService.ProposeCheckedModuleSet"/>;
/// only the logger is a recorder.</para>
/// </summary>
public class AStandingModuleSetRefusalIsLoggedOncePerChangeTest : IDisposable
{
    private const string AiModule = "MeshWeaver.AI";
    private const string OpenAiModule = "MeshWeaver.AI.OpenAI";
    private const string Refused = "[ModuleSet] NOT proposing the landed module set";
    private const string Holding = "[ModuleSet] HOLDING BACK module";

    private readonly string root =
        Path.Combine(Path.GetTempPath(), "mw-6192-once-" + Guid.NewGuid().ToString("N")[..8]);

    private readonly RecordingLogger log = new();

    public AStandingModuleSetRefusalIsLoggedOncePerChangeTest() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* a temp directory that outlives the test is harmless */ }
        catch (UnauthorizedAccessException) { /* likewise */ }
        GC.SuppressFinalize(this);
    }

    private static PackageManifest Ai => new()
    {
        Id = "AI", Name = "AI", Kind = PackageKind.NodeRepo, TargetPartition = "AI", SourceFolder = "AI",
        Version = "4.0.13", ReleasedVersion = "4.0.13", Module = AiModule,
    };

    /// <summary>A content-only dependent: its unmet floor refuses the whole set.</summary>
    private static PackageManifest ContentOnly(string id, string requirement) => new()
    {
        Id = id, Name = id, Kind = PackageKind.NodeRepo, TargetPartition = id, SourceFolder = id,
        Version = "1.11.11", ReleasedVersion = "1.11.11", Requires = [requirement],
    };

    private static PackageManifest OpenAi => new()
    {
        Id = "OpenAI", Name = "OpenAI", Kind = PackageKind.NodeRepo, TargetPartition = "OpenAI",
        SourceFolder = "OpenAI", Version = "4.0.14", ReleasedVersion = "4.0.14", Module = OpenAiModule,
        Requires = ["AI@^4.1.0"],
    };

    private Task Land(ModuleLandingService landing, string module, string package, string version) =>
        landing.LandModule(
                module,
                [(module + ".dll", File.ReadAllBytes(typeof(BundleReader).Assembly.Location))],
                frameworkMvid: null,
                packagePath: "Plugins/" + package,
                version: version,
                minMeshVersion: null,
                staticAssets: [("wwwroot/version.txt", Encoding.UTF8.GetBytes(module + version))])
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    private async Task<ModuleSetRefusedException> Refuse(ModuleLandingService landing, params PackageManifest[] records)
    {
        var act = () => landing.ProposeCheckedModuleSet(records)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return (await act.Should().ThrowAsync<ModuleSetRefusedException>(
            "the refusal itself is correct and must stand — only its logging changes")).Which;
    }

    private int Count(string text, LogLevel level) => log.Lines.Count(l => l.Level == level && l.Message.Contains(text));

    [Fact]
    public async Task AStandingRefusal_IsLoggedAtErrorOnce_AndAtDebugOnEveryLaterWave()
    {
        using var landing = new ModuleLandingService(log, root);
        await Land(landing, AiModule, "AI", "4.0.13");
        var essentials = ContentOnly("Essentials", "AI@^4.12.0");

        var first = await Refuse(landing, Ai, essentials);
        first.Repeat.Should().BeFalse("the first refusal of a fact is news");
        for (var wave = 0; wave < 5; wave++)
            (await Refuse(landing, Ai, essentials)).Repeat.Should().BeTrue("the same fact on a later wave is not news");

        Count(Refused, LogLevel.Error).Should().Be(1, "a standing refusal is reported once, not on every wave");
        Count(Refused, LogLevel.Debug).Should().Be(5, "every later wave still leaves a Debug trace");
        ModuleSetRefusedException.LevelFor(first, LogLevel.Warning).Should().Be(LogLevel.Warning);
        ModuleSetRefusedException.LevelFor(new InvalidOperationException("x"), LogLevel.Warning)
            .Should().Be(LogLevel.Warning, "a fault that is not a refusal keeps the caller's level");
    }

    [Fact]
    public async Task ANewFact_AndARefusalThatClearedAndReturns_AreNewsAgain()
    {
        using var landing = new ModuleLandingService(log, root);
        await Land(landing, AiModule, "AI", "4.0.13");

        await Refuse(landing, Ai, ContentOnly("Essentials", "AI@^4.12.0"));
        // A different requirement is a different fact: reported at Error again.
        (await Refuse(landing, Ai, ContentOnly("Essentials", "AI@^4.13.0"))).Repeat.Should().BeFalse();
        Count(Refused, LogLevel.Error).Should().Be(2, "a changed requirement is news");

        // The refusal clears (a pass that JUDGED Essentials and found its floor met) …
        await landing.ProposeCheckedModuleSet([Ai, ContentOnly("Essentials", "AI@^4.0.0")])
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        // … and returns: news again.
        (await Refuse(landing, Ai, ContentOnly("Essentials", "AI@^4.12.0"))).Repeat.Should().BeFalse();
        Count(Refused, LogLevel.Error).Should().Be(3, "a refusal that cleared and came back is reported again");
    }

    [Fact]
    public async Task TheUncheckedProposal_DoesNotMakeAStandingRefusalNewsAgain()
    {
        using var landing = new ModuleLandingService(log, root);
        await Land(landing, AiModule, "AI", "4.0.13");
        var essentials = ContentOnly("Essentials", "AI@^4.12.0");
        await Refuse(landing, Ai, essentials);

        // A registry publish proposes unchecked: it judges no record and says nothing about the refusal.
        await landing.ProposeModuleSet().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        (await Refuse(landing, Ai, essentials)).Repeat.Should().BeTrue();
        Count(Refused, LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task ALaneThatDidNotJudgeTheDependent_DoesNotMakeItsRefusalNewsAgain()
    {
        // Review of #9765: two lanes judge slightly different record sets. A pass that never judged
        // Essentials (its record absent from that read) proposes clean — and says nothing about
        // whether Essentials' refusal still stands, so the next refusal of it is still a repeat.
        using var landing = new ModuleLandingService(log, root);
        await Land(landing, AiModule, "AI", "4.0.13");
        var essentials = ContentOnly("Essentials", "AI@^4.12.0");
        await Refuse(landing, Ai, essentials);

        for (var wave = 0; wave < 3; wave++)
        {
            await landing.ProposeCheckedModuleSet([Ai]).Timeout(TestTimeouts.Convergence)
                .Await(TestContext.Current.CancellationToken);
            (await Refuse(landing, Ai, essentials)).Repeat.Should().BeTrue(
                "a lane that did not judge Essentials cannot have seen its refusal clear");
        }
        Count(Refused, LogLevel.Error).Should().Be(1, "alternating lanes must not re-arm the Error every other wave");
    }

    [Fact]
    public async Task AStandingHoldBack_IsLoggedAtWarningOnce()
    {
        using var landing = new ModuleLandingService(log, root);
        await Land(landing, AiModule, "AI", "4.0.13");
        await Land(landing, OpenAiModule, "OpenAI", "4.0.14");

        for (var wave = 0; wave < 4; wave++)
            await landing.ProposeCheckedModuleSet([Ai, OpenAi]).Timeout(TestTimeouts.Convergence)
                .Await(TestContext.Current.CancellationToken);

        Count(Holding, LogLevel.Warning).Should().Be(1, "a standing hold-back is reported once");
        Count(Holding, LogLevel.Debug).Should().Be(3);
    }

    /// <summary>Records every line with its level and rendered message.</summary>
    private sealed class RecordingLogger : ILogger<ModuleLandingService>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> lines = new();

        public (LogLevel Level, string Message)[] Lines => [.. lines];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
