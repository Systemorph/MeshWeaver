using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using MeshWeaver.Mesh.Security;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>The default install selects only FREE packages</b> (owner, 2026-12-06: "by default,
/// reinsurance, manufacturing, social media, and all this stuff should not be installed" / "only
/// free plugins"). A package reached only through a DEFAULT lane — a whole-source pattern
/// (<c>Plugins/*</c>), the <c>preInstalled</c> baseline, the <c>defaultApp</c> lane — is held when
/// its tier is not free (<see cref="InstanceAutoRegistrationService.HoldsAsNonFreeDefault"/>); a
/// package a declaration names exactly still installs; and the requirement closure still installs
/// what a selected package needs.
/// </summary>
public class OnlyFreePackagesInstallByDefaultTest
{
    private const string Source = "Plugins";

    /// <summary>One listed package and the lane facts the selection reads.</summary>
    private sealed record Candidate(PackageManifest Package, bool DeclaredExactly);

    private static PackageManifest Package(string id, string? tier, bool preInstalled = false, params string[] requires) =>
        new()
        {
            Id = id, Name = id, Source = Source, Tier = tier, PreInstalled = preInstalled,
            Requires = [.. requires],
        };

    /// <summary>The pass as the service runs it: split by the free-tier rule, close over requires,
    /// report what stayed held. Returns the installed ids and the held ids.</summary>
    private static (IReadOnlyList<string> Installed, IReadOnlyList<string> Held) Select(
        IReadOnlyList<Candidate> matched, IReadOnlyList<PackageManifest>? catalog = null, ILogger? logger = null)
    {
        var (selected, held) = InstanceAutoRegistrationService.SplitNonFreeDefaults(
            matched, c => c.Package, c => c.DeclaredExactly);
        var closure = InstanceAutoRegistrationService.DependencyClosure(
            catalog ?? [.. matched.Select(c => c.Package)],
            [.. selected.Select(c => c.Package)]);
        var stillHeld = InstanceAutoRegistrationService.ReportHeldNonFree(
            logger, [.. held.Select(c => c.Package)], closure);
        return (closure.Select(p => p.Id).ToList(), stillHeld);
    }

    [Theory]
    [InlineData("free", true)]
    [InlineData("FREE", true)]
    [InlineData(" free ", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("personal", false)]
    [InlineData("pro", false)]
    [InlineData("dedicated", false)]
    [InlineData("sme", false)]
    [InlineData("enterprise", false)]
    [InlineData("fre", false)]
    public void AFreeTierIsFreeOrNone_AnUnknownTierIsNot(string? tier, bool free) =>
        InstanceAutoRegistrationService.IsFreeTier(tier).Should().Be(free,
            "a missing tier is the platform baseline (the registry's rank 0) and an unknown one fails closed");

    [Fact]
    public void AWildcardCoveredEnterprisePackage_IsNotSelected()
    {
        var (installed, held) = Select([new(Package("Claims", "enterprise"), DeclaredExactly: false)]);

        installed.Should().BeEmpty();
        held.Should().Equal(["Claims"]);
    }

    [Fact]
    public void AWildcardCoveredFreePackage_IsSelected()
    {
        var (installed, held) = Select([
            new(Package("Feedback", "free"), DeclaredExactly: false),
            new(Package("Store", null), DeclaredExactly: false),
        ]);

        installed.Should().Equal(["Feedback", "Store"]);
        held.Should().BeEmpty();
    }

    [Fact]
    public void AnExactlyNamedEnterprisePackage_IsSelected()
    {
        var (installed, held) = Select([new(Package("Claims", "enterprise"), DeclaredExactly: true)]);

        installed.Should().Equal(["Claims"]);
        held.Should().BeEmpty();
    }

    [Fact]
    public void APreInstalledPersonalPackage_IsNotSelectedByDefault()
    {
        var (installed, held) = Select([
            new(Package("Arcade", "personal", preInstalled: true), DeclaredExactly: false),
            new(Package("Explorer", "free", preInstalled: true), DeclaredExactly: false),
        ]);

        installed.Should().Equal(["Explorer"]);
        held.Should().Equal(["Arcade"]);
    }

    [Fact]
    public void AFreePackageRequiringANonFreeOne_StillInstallsItThroughTheClosure()
    {
        var logger = new RecordingLogger();
        var essentials = Package("Basics", "free", preInstalled: true, "Chatter@^4.0.0");
        var chatter = Package("Chatter", "personal", preInstalled: true);
        var (installed, held) = Select([
            new(essentials, DeclaredExactly: false),
            new(chatter, DeclaredExactly: false),
        ], logger: logger);

        installed.Should().Equal(["Basics", "Chatter"]);
        held.Should().BeEmpty("a package a selected one requires is installed, not held");
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Information
                                             && e.Message.Contains("installed anyway")
                                             && e.Message.Contains("Chatter"));
    }

    [Fact]
    public void ARequirementOutsideTheMatchedSet_IsPulledInWhateverItsTier()
    {
        var basics = Package("Basics", "free", requires: "Scoring");
        var scoring = Package("Scoring", "pro");
        var (installed, _) = Select([new(basics, DeclaredExactly: false)], catalog: [basics, scoring]);

        installed.Should().Equal(["Basics", "Scoring"]);
    }

    [Fact]
    public void APlanTierRefusalRow_IsNotHeld_SoThePlanReportStillNamesIt()
    {
        var refused = PackageManifest.FromRefusal(new PlanTierRefusal("Fleet", null, "enterprise", "free"), Source);

        InstanceAutoRegistrationService.HoldsAsNonFreeDefault(refused, declaredExactly: false).Should().BeFalse();
    }

    [Fact]
    public void WhatIsHeld_IsSaidOnceAtInformation_WithIdsAndTiers()
    {
        var logger = new RecordingLogger();
        Select([
            new(Package("Claims", "enterprise"), DeclaredExactly: false),
            new(Package("Posts", "pro"), DeclaredExactly: false),
            new(Package("Feedback", "free"), DeclaredExactly: false),
        ], logger: logger);

        var lines = logger.Entries.Where(e => e.Message.Contains("NOT installed by default")).ToList();
        lines.Should().HaveCount(1);
        lines[0].Level.Should().Be(LogLevel.Information);
        lines[0].Message.Should().Contain("2 non-free package(s)");
        lines[0].Message.Should().Contain("Claims (enterprise), Posts (pro)");
    }

    [Fact]
    public void NothingHeld_SaysNothing()
    {
        var logger = new RecordingLogger();
        Select([new(Package("Feedback", "free"), DeclaredExactly: false)], logger: logger);

        logger.Entries.Should().BeEmpty();
    }

    private sealed class RecordingLogger : ILogger
    {
        private ImmutableList<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries => Volatile.Read(ref entries);

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => Disposable.Empty;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            ImmutableInterlocked.Update(ref entries, (list, e) => list.Add(e), (logLevel, formatter(state, exception)));
    }
}
