using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🚨 MeshWeaver#9463 — a source-fingerprint decline (#2813) is judged ONCE per (type, offered
/// version, producer fingerprint, live fingerprint, held build) on a process. Measured 1,063
/// "DECLINED before writing" Warnings in 24 h on the public instance: every activation of a type
/// re-ran the on-demand adoption pass and re-offered the same bundle to the same live sources.
/// Also pinned: an offer AHEAD of the synced source (Hosting 4.15.23 over a live 4.1, its sync held
/// by a platform floor) is not a stale bake and carries no rebake Warning — it waits for the sync.
/// </summary>
public class ADeclinedOfferIsRememberedUntilSomethingMovesTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string LiveAssemblyPath = "live/RememberedDeclineType.dll";
    private const string LiveMvid = "22ee0000bbbb0000";

    // ── the pure rule ─────────────────────────────────────────────────────────────────────────

    /// <summary>THE MEASURED CASE and its relatives: the offer's series is above the live one.</summary>
    [Theory]
    [InlineData("4.15.23", "4.1")]
    [InlineData("4.2.0", "4.1")]
    [InlineData("5.0.0", "4.9")]
    [InlineData("v4.6.0", "4.5")]
    [InlineData("4.6.0-ci.3", "4.5.9")]
    public void AnOfferInAHigherSeries_IsAheadOfTheSyncedSource(string offered, string current)
        => Assert.True(PrebuiltAssemblySeeder.IsOfferAheadOfSyncedSource(offered, current));

    /// <summary>Negative controls — not decidably ahead, so the stale-bake Warning stays.</summary>
    [Theory]
    [InlineData("4.1.19", "4.1")]            // same series: the live patch is unknown
    [InlineData("4.2.22", "4.2")]            // same series
    [InlineData("4.0.10", "4.13")]           // OLDER offer: a real stale bake
    [InlineData("4.2.0", "4.4.0")]           // older
    [InlineData("221c6c286785ddf2", "4.1")]  // a content hash
    [InlineData("4.15.23", "f5cf2ba0b758304c")]
    [InlineData("4", "3.9")]                 // no series
    [InlineData(null, "4.1")]
    [InlineData("4.2.0", null)]
    public void AnOfferNotDecidablyAhead_IsNotAhead(string? offered, string? current)
        => Assert.False(PrebuiltAssemblySeeder.IsOfferAheadOfSyncedSource(offered, current));

    // ── the real-mesh arm ─────────────────────────────────────────────────────────────────────

    private static MeshNode SourceNode(string typePath) =>
        new("fixture", $"{typePath}/Source")
        {
            NodeType = "Code",
            Name = "fixture",
            State = MeshNodeState.Active,
            Content = new CodeConfiguration
            {
                Language = "csharp",
                Code = "public static class RememberedDeclineFixture { public static int N() => 7; }",
            },
        };

    private static string LiveFingerprintFor(string typePath) =>
        NodeTypeSourceFingerprint.Compute([SourceNode(typePath)], typePath);

    private static ImmutableDictionary<string, long> LiveSnapshotFor(string typePath) =>
        ImmutableDictionary<string, long>.Empty.SetItem(
            SourceNode(typePath).Path, 638_000_000_000_000_000);

    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private IMessageHub SweepHub(string id) =>
        Mesh.GetHostedHub(
            new Address("adoption-sweep", id),
            c => c.AddData().WithGraphTypes(),
            HostedHubCreation.Always)
        ?? throw new InvalidOperationException("HostedHubCreation.Always always yields a hub");

    private static byte[] BundleBytes() =>
        File.ReadAllBytes(typeof(ADeclinedOfferIsRememberedUntilSomethingMovesTest).Assembly.Location);

    /// <summary>A type serving a usable build (no claimed version, so it resolves here) on
    /// established live sources at series 4.1 — the public instance's Hosting shape.</summary>
    private async Task<string> CreateLiveType(string typePath)
    {
        var typeNode = MeshNode.FromPath(typePath) with
        {
            Name = typePath[(typePath.LastIndexOf('/') + 1)..],
            NodeType = MeshNode.NodeTypePath,
            State = MeshNodeState.Active,
            Content = new NodeTypeDefinition
            {
                CompilationStatus = CompilationStatus.Ok,
                LatestAssemblyCollection = "assemblies",
                LatestAssemblyPath = LiveAssemblyPath,
                LatestAssemblyMvid = LiveMvid,
                CompiledFrameworkVersion = NodeTypeCompilationHelpers.FrameworkVersion,
                CurrentSourceFingerprint = LiveFingerprintFor(typePath),
                CurrentSourceVersions = LiveSnapshotFor(typePath),
                CurrentModuleVersion = "4.1",
            },
        };
        await MeshService.CreateNode(typeNode)
            .SelectMany(_ => MeshService.CreateNode(SourceNode(typePath)))
            .Should().Within(20.Seconds()).Emit(cancellationToken: TestContext.Current.CancellationToken);
        var expected = LiveFingerprintFor(typePath);
        await Mesh.GetMeshNodeStream(typePath).Should().Within(20.Seconds())
            .Match(n => n?.Content is NodeTypeDefinition d
                        && string.Equals(d.LatestAssemblyMvid, LiveMvid, StringComparison.Ordinal)
                        && string.Equals(d.CurrentSourceFingerprint, expected, StringComparison.Ordinal),
                            cancellationToken: TestContext.Current.CancellationToken);
        return expected;
    }

    private Task<PrebuiltAssemblySeeder.SeedOutcome> Offer(
        IMessageHub hub, string typePath, string fingerprint, string moduleVersion, ILogger logger)
        => PrebuiltAssemblySeeder.SeedDetailed(
                hub, typePath, BundleBytes(), pdbBytes: null,
                frameworkMvid: PrebuiltAssemblySeeder.LiveFrameworkMvid, logger: logger,
                dependencies: null, sourceFingerprint: fingerprint, moduleVersion: moduleVersion)
            .Should().Within(20.Seconds()).Emit("a decline completes like any other");

    [Fact]
    public async Task TheSameDecline_IsJudgedOnce_AndANewOfferIsJudgedAgain()
    {
        const string typePath = "type/RememberedDeclineType";
        var live = await CreateLiveType(typePath);
        var sweep = SweepHub("remembered");
        var log = new RecordingLogger();

        // FIRST OFFER — the measured shape: 4.15.23 over a live 4.1, fingerprints disagree.
        (await Offer(sweep, typePath, live + "-ahead", "4.15.23", log))
            .Should().Be(PrebuiltAssemblySeeder.SeedOutcome.DeclinedStaleSources);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Information && l.Text.Contains("AHEAD"),
            "an offer above the synced series waits for the sync, said once, without the rebake advice");
        log.Lines.Should().NotContain(l => l.Level >= LogLevel.Warning && l.Text.Contains("DECLINED"),
            "nothing is to be rebaked: the sync, not the bundle, is behind");

        // THE SAME OFFER AGAIN — the next activation's pass. Remembered: Debug only.
        log.Clear();
        (await Offer(sweep, typePath, live + "-ahead", "4.15.23", log))
            .Should().Be(PrebuiltAssemblySeeder.SeedOutcome.DeclinedStaleSources);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Debug && l.Text.Contains("already declined"),
            "the same coordinates are answered from the ledger");
        log.Lines.Should().NotContain(l => l.Level >= LogLevel.Information,
            "a remembered decline is not a new fact (MeshWeaver#9463)");

        // POSITIVE CONTROL — a NEW offer (another bake) is a new fact and is judged again.
        log.Clear();
        (await Offer(sweep, typePath, live + "-other-bake", "4.1.19", log))
            .Should().Be(PrebuiltAssemblySeeder.SeedOutcome.DeclinedStaleSources);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Text.Contains("DECLINED before writing"),
            "a same-series offer whose fingerprint disagrees is a real stale bake and keeps its Warning");
        log.Lines.Should().NotContain(l => l.Text.Contains("already declined"));

        // …and the ledger remembers both by their own keys.
        var ledger = Mesh.ServiceProvider.GetRequiredService<NodeTypeAdoptionRefusalLog>();
        ledger.IsRememberedStaleSourceDecline(
                new StaleSourceDeclineKey(typePath, "4.15.23", live + "-ahead", live, LiveMvid))
            .Should().BeTrue();
        ledger.IsRememberedStaleSourceDecline(
                new StaleSourceDeclineKey(typePath, "4.15.23", live + "-ahead", live + "-moved", LiveMvid))
            .Should().BeFalse("live sources that moved (the sync landed) re-open the judgement");
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Text)> lines = new();
        public (LogLevel Level, string Text)[] Lines => lines.ToArray();
        public void Clear() => lines.Clear();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
