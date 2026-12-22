using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// (#9466) A flag-retirement read that misses ONE pass is a Warning; a process whose reads keep failing
/// is an Error. Both hold every install for the pass: the fail-closed answer never changes.
/// </summary>
public class AMissedFlagRetireReadIsNotAnOutageTest
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-22T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Levels : ILogger
    {
        public List<LogLevel> Logged { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Logged.Add(logLevel);
    }

    private readonly Clock clock = new();

    private static (LogLevel? Level, bool HoldsEverything) Pass(FlagRetireReadHealth? health, bool fails)
    {
        var log = new Levels();
        DeclaredDisabledRetirement.RetireState? state = null;
        using (DeclaredDisabledRetirement.RetiringFrom(
                       fails
                           ? Observable.Throw<DeclaredDisabledRetirement.RequestListing>(
                               new QueryProviderStalledException("store", TimeSpan.FromSeconds(15), "path:x", "u"))
                           : Observable.Return(DeclaredDisabledRetirement.RequestListing.Empty), log, health)
                   .Subscribe(s => state = s))
        {
        }
        return (log.Logged.Count == 0 ? null : log.Logged.Single(), state!.Covers("any-install"));
    }

    [Fact]
    public void OneMissedPass_IsAWarning_AndStillHoldsEveryInstall()
        => Pass(new FlagRetireReadHealth(clock), fails: true).Should().Be(((LogLevel?)LogLevel.Warning, true));

    [Fact]
    public void ReadsThatKeepFailing_AreAnError()
    {
        var health = new FlagRetireReadHealth(clock);
        Pass(health, fails: true).Level.Should().Be(LogLevel.Warning);
        clock.Now += FlagRetireReadHealth.EscalateAfter - TimeSpan.FromSeconds(1);
        Pass(health, fails: true).Level.Should().Be(LogLevel.Warning);
        clock.Now += TimeSpan.FromSeconds(1);
        Pass(health, fails: true).Should().Be(((LogLevel?)LogLevel.Error, true));
    }

    [Fact]
    public void AnAnswerEndsTheOutage()
    {
        var health = new FlagRetireReadHealth(clock);
        Pass(health, fails: true);
        clock.Now += FlagRetireReadHealth.EscalateAfter;
        Pass(health, fails: false).Should().Be(((LogLevel?)null, false));
        Pass(health, fails: true).Level.Should().Be(LogLevel.Warning, "the next miss starts a new outage");
    }

    [Fact]
    public void WithoutTheReading_EveryFailureIsAnError()
        => Pass(health: null, fails: true).Should().Be(((LogLevel?)LogLevel.Error, true));
}
