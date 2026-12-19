using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;
using RecordState = MeshWeaver.PluginCatalog.InstanceAutoRegistrationService.InstallRecordState;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 MeshWeaver#9457 — the governed-provision hold says "HELD … NOT installed" only for a package
/// that is NOT installed. The default-install ledger records only what the SEED delivered, so a
/// package a governed provision installed (or one installed before the hold existed) has an install
/// record and no ledger entry. Measured on the public instance: two such packages were said held on
/// every boot, 20 times a day each, and an operator read the line as an outstanding provision.
/// </summary>
public class AnInstalledPackageIsNotSaidHeldForProvisionTest
{
    private static Task<List<string>> Run(
        IReadOnlyList<string> candidates, ISet<string> held, IReadOnlyDictionary<string, RecordState> records,
        RecordingLogger logger, List<string>? reads = null) =>
        InstanceAutoRegistrationService.GovernedProvisionHold(
                candidates,
                held.Contains,
                id => id,
                _ => "Plugins",
                id =>
                {
                    reads?.Add(id);
                    return records.TryGetValue(id, out var state)
                        ? Observable.Return(state)
                        : Observable.Throw<RecordState>(new InvalidOperationException("store down"));
                },
                logger)
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

    private static List<string> HeldLines(RecordingLogger logger) => logger.Entries
        .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("NOT installed", StringComparison.Ordinal))
        .Select(e => e.Message)
        .ToList();

    [Fact]
    public async Task AnInstalledHeldPackage_IsDroppedWithoutTheHeldWarning_AnAbsentOneIsSaidHeld()
    {
        var logger = new RecordingLogger();
        var kept = await Run(
            ["Store", "Process", "Parties"],
            new HashSet<string> { "Process", "Parties" },
            new Dictionary<string, RecordState> { ["Process"] = RecordState.Installed, ["Parties"] = RecordState.Absent },
            logger);

        Assert.Equal(["Store"], kept);
        var said = Assert.Single(HeldLines(logger));
        Assert.Contains("HELD Parties", said);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning && e.Message.Contains("Process", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("Process", StringComparison.Ordinal)
                                             && e.Message.Contains("already installed", StringComparison.Ordinal));
    }

    /// <summary>A record that cannot be read is no evidence of an install: held and said, as before.</summary>
    [Fact]
    public async Task AnUnreadableRecord_IsHeldAndSaid()
    {
        var logger = new RecordingLogger();
        var kept = await Run(["Process"], new HashSet<string> { "Process" },
            new Dictionary<string, RecordState>(), logger);

        Assert.Empty(kept);
        Assert.Contains("HELD Process", Assert.Single(HeldLines(logger)));
    }

    /// <summary>Nothing held: nothing is read and nothing is said; the candidates pass in order.</summary>
    [Fact]
    public async Task NoHeldCandidate_ReadsNoRecord()
    {
        var logger = new RecordingLogger();
        var reads = new List<string>();
        var kept = await Run(["B", "A"], new HashSet<string>(), new Dictionary<string, RecordState>(), logger, reads);

        Assert.Equal(["B", "A"], kept);
        Assert.Empty(reads);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void TheLevel_IsDebugOnlyForAnInstalledPackage()
    {
        Assert.Equal(LogLevel.Debug, InstanceAutoRegistrationService.GovernedProvisionHoldLevel(RecordState.Installed));
        Assert.Equal(LogLevel.Warning, InstanceAutoRegistrationService.GovernedProvisionHoldLevel(RecordState.Absent));
        Assert.Equal(LogLevel.Warning, InstanceAutoRegistrationService.GovernedProvisionHoldLevel(RecordState.Unreadable));
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
