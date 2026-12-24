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
/// 🚨 <b>A package the deployment configuration NAMES exactly and the default install does not
/// select is an ERROR, judged per entry</b> (<see cref="InstanceAutoRegistrationService.ReportUnselectedOperatorEntries"/>).
///
/// <para>Measured 2026-11-12 on a fleet machine: <c>PluginCatalog:InstallByDefault:0 =
/// Plugins/Hosting</c>, the instance on <c>free</c>, Hosting on tier <c>enterprise</c>. The registry's
/// listing did not carry Hosting at all, and the only line was a Warning that fired only when NO
/// operator pattern matched — so the package carrying the fleet heartbeat never installed for 13
/// days and nobody was told. An Error is what reaches a person: the instance's error digest carries
/// it to the control instance's triage (<see cref="ErrorSignatureCollector"/>).</para>
/// </summary>
public class ANamedDefaultPackageThatDoesNotInstallIsAnErrorTest
{
    private const string Source = "Plugins";

    private static readonly IReadOnlyCollection<string> Sources = [Source];

    private static PluginGrantEntry Entry(string package) => new() { Source = Source, PackageId = package };

    private static PackageManifest Listed(string id) => new() { Id = id, Name = id, Source = Source };

    private static PackageManifest Refused(string id, string tier, string plan) =>
        PackageManifest.FromRefusal(new PlanTierRefusal(id, null, tier, plan), Source);

    [Fact]
    public void AnExactlyNamedPackageMissingFromTheListing_IsOneErrorNamingItAndThePlan()
    {
        var logger = new RecordingLogger();
        // Another default-set package the plan refuses is what tells the pass which plan it is on.
        var catalog = new[] { Listed("Store"), Refused("Billing", "pro", "free") };
        var named = new[] { Entry("Hosting"), Entry("Store") };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, named, catalog, Sources, selectedCount: 2, listingComplete: true);

        reported.Select(e => e.ToString()).Should().Equal(["Plugins/Hosting"]);
        var errors = logger.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        errors.Should().HaveCount(1, "exactly one named entry selects nothing");
        errors[0].Template.Should().Be(InstanceAutoRegistrationService.NamedEntryNotListedTemplate);
        errors[0].Message.Should().Contain("Plugins/Hosting");
        errors[0].Message.Should().Contain("this instance is on plan free");
        errors[0].Message.Should().Contain("Settings > Instance grants");
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning,
            "every pattern here is named exactly; none falls back to the wildcard Warning");
    }

    [Fact]
    public void WithNoRefusalInTheAnswer_ThePlanIsSaidToBeUnknown_AndAFailedListingIsNamed()
    {
        var logger = new RecordingLogger();
        var named = new[] { Entry("Hosting") };

        InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, named, [Listed("Store")], Sources, selectedCount: 1, listingComplete: false);

        var error = logger.Entries.Single(e => e.Level == LogLevel.Error);
        error.Message.Should().Contain(InstanceAutoRegistrationService.PlanUnknown);
        error.Message.Should().Contain("listing complete: False");
    }

    /// <summary>
    /// MeshWeaver#9182: when the named entry's OWN source returned no listing, the pass has no
    /// answer to judge it by. The Error used to say "a declared requirement is NOT installed" for
    /// every entry of the failed source at once — 13 lines in one burst on an instance where every
    /// named package was installed. It is a Warning naming the source, and the entry is not reported.
    /// </summary>
    [Fact]
    public void AnEntryWhoseOwnSourceReturnedNoListing_IsAWarningNamingTheSource_NotAnError()
    {
        var logger = new RecordingLogger();
        var named = new[] { Entry("Hosting"), Entry("Store") };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, named, [], Sources, selectedCount: 0, listingComplete: false,
            failedSources: [Source]);

        reported.Should().BeEmpty("nothing the pass received says the registry does not carry them");
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        warnings.Should().HaveCount(2, "one line per named entry of the failed source");
        warnings.Should().OnlyContain(w => w.Template == InstanceAutoRegistrationService.NamedEntrySourceNotListedTemplate);
        warnings[0].Message.Should().Contain("Plugins/Hosting");
        warnings[0].Message.Should().Contain("its source Plugins returned no listing");
    }

    /// <summary>The suppression is scoped to the failed source: a named entry whose source DID list,
    /// and does not carry it, is still the Error.</summary>
    [Fact]
    public void AnotherSourceFailing_DoesNotSilenceAnEntryWhoseSourceListed()
    {
        var logger = new RecordingLogger();
        var named = new[] { Entry("Hosting"), new PluginGrantEntry { Source = "Education", PackageId = "Course" } };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, named, [Listed("Store")], [Source, "Education"], selectedCount: 1,
            listingComplete: false, failedSources: ["Education"]);

        reported.Select(e => e.ToString()).Should().Equal(["Plugins/Hosting"]);
        logger.Entries.Single(e => e.Level == LogLevel.Error).Template
            .Should().Be(InstanceAutoRegistrationService.NamedEntryNotListedTemplate);
        logger.Entries.Single(e => e.Level == LogLevel.Warning).Message.Should().Contain("Education/Course");
    }

    [Fact]
    public void EveryNamedEntryThatSelectsNothing_IsReported_NotOnlyWhenNoneMatched()
    {
        var logger = new RecordingLogger();
        var named = new[] { Entry("Hosting"), Entry("Store"), Entry("Mail") };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, named, [Listed("Store")], Sources, selectedCount: 1, listingComplete: true);

        reported.Select(e => e.PackageId).Should().Equal(["Hosting", "Mail"]);
        logger.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(2);
    }

    [Fact]
    public void ANamedPackageRefusedByPlanTier_IsAnError()
    {
        var logger = new RecordingLogger();
        var named = new[] { Entry("Hosting") };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, named, [Refused("Hosting", "enterprise", "free")], Sources,
            selectedCount: 1, listingComplete: true);

        reported.Should().HaveCount(1);
        var error = logger.Entries.Single(e => e.Level == LogLevel.Error);
        error.Template.Should().Be(InstanceAutoRegistrationService.NamedEntryRefusedByPlanTemplate);
        error.Message.Should().Contain("Hosting needs plan tier enterprise, this instance is on free");
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public void AWildcardMatchingNothing_IsAWarningOnly()
    {
        var logger = new RecordingLogger();
        var wanted = new[] { Entry(PluginGrantEntry.AllPackages) };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, wanted, wanted, [Listed("Other") with { Source = "Education" }], Sources,
            selectedCount: 8, listingComplete: true);

        reported.Should().BeEmpty();
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Error,
            "a whole-source pattern names nothing — it is no declared requirement");
        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        warning.Message.Should().Contain("matched no packages");
        warning.Message.Should().Contain("Plugins/*");
    }

    [Fact]
    public void ANamedEntryThatIsSelected_RaisesNothing()
    {
        var logger = new RecordingLogger();
        var named = new[] { Entry("Hosting") };
        var wanted = new[] { Entry("Hosting"), Entry(PluginGrantEntry.AllPackages) };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, wanted, [Listed("Hosting"), Listed("Store")], Sources,
            selectedCount: 2, listingComplete: true);

        reported.Should().BeEmpty();
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public void AnEntryNamingAnUnconfiguredSource_IsLeftToTheUnmatchablePatternsError()
    {
        var logger = new RecordingLogger();
        var named = new[] { new PluginGrantEntry { Source = "Elsewhere", PackageId = "Hosting" } };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, named, [Listed("Store")], Sources, selectedCount: 1, listingComplete: true);

        reported.Should().BeEmpty("UnmatchablePatterns already reports it at Error before any listing");
        InstanceAutoRegistrationService.UnmatchablePatterns(named, Sources).Should().HaveCount(1);
    }

    /// <summary>
    /// MeshWeaver.Plugins#7772: the deployment renderer qualifies a bare pre-install id against EVERY
    /// mount (<c>Essentials</c> → <c>Plugins/Essentials</c>, <c>Satellite/Essentials</c>), so the
    /// sources that do not carry it are no unmet requirement once one source lists it. The negative
    /// controls keep the Error where the package really is not offered anywhere, or only refused.
    /// </summary>
    [Fact]
    public void ABareIdQualifiedAgainstEveryMount_IsSatisfiedByTheSourceThatListsIt()
    {
        var sources = new[] { Source, "Satellite", "Tenant" };
        PluginGrantEntry At(string source, string id) => new() { Source = source, PackageId = id };
        var named = new[]
        {
            At(Source, "Essentials"), At("Satellite", "Essentials"), At("Tenant", "Essentials"),
            At(Source, "Hosting"), At("Satellite", "Hosting"),
            At(Source, "Billing"), At("Satellite", "Billing"),
        };
        var catalog = new[] { Listed("Essentials"), Listed("Store"), Refused("Billing", "pro", "free") };

        var logger = new RecordingLogger();
        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, named, named, catalog, sources, selectedCount: 2, listingComplete: true);

        reported.Select(e => e.ToString()).Should().Equal(
            ["Plugins/Hosting", "Satellite/Hosting", "Plugins/Billing", "Satellite/Billing"],
            "Essentials is listed by one of its qualifications; Hosting by none; Billing only refused");
        logger.Entries.Where(e => e.Level == LogLevel.Error).Should().NotContain(
            e => e.Message.Contains("Essentials"), "a qualification the listing carries elsewhere is no unmet requirement");
        logger.Entries.Count(e => e.Template == InstanceAutoRegistrationService.NamedEntryRefusedByPlanTemplate)
            .Should().Be(1, "the refusal is still said for the source that lists it");
    }

    /// <summary>
    /// MeshWeaver#9182: the catalog keeps ONE listing per id, the first source's. An entry naming the same id
    /// from a later source is carried by its registry, so "the listing does not carry that package" was a false
    /// cause. The error names the source that won, which is what the person has to change.
    /// </summary>
    [Fact]
    public void AnEntryShadowedByAnEarlierSource_IsAnErrorNamingThatSource_NotAMissingPackage()
    {
        var logger = new RecordingLogger();
        var second = new PluginGrantEntry { Source = "Second", PackageId = "Hosting" };
        var catalog = new[] { Listed("Hosting") };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, [second], [second], catalog, [Source, "Second"], selectedCount: 0, listingComplete: true,
            listed: [.. catalog, Listed("Hosting") with { Source = "Second" }]);

        reported.Should().Equal([second]);
        var error = logger.Entries.Single(e => e.Level == LogLevel.Error);
        error.Template.Should().Be(InstanceAutoRegistrationService.NamedEntryShadowedTemplate);
        error.Message.Should().Contain("Second/Hosting").And.Contain("source Plugins lists the same id first");
    }

    /// <summary>
    /// MeshWeaver#10071: the entry's own source lists the package as REFUSED while an earlier source's row won
    /// the id. The registry did answer for the named package, so the error is the refusal, not "not listed".
    /// </summary>
    [Fact]
    public void AnEntryItsOwnSourceRefuses_WhileAnEarlierSourceWinsTheId_IsTheRefusalError()
    {
        var logger = new RecordingLogger();
        var second = new PluginGrantEntry { Source = "Second", PackageId = "Hosting" };
        var catalog = new[] { Listed("Hosting") };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, [second], [second], catalog, [Source, "Second"], selectedCount: 0, listingComplete: true,
            listed: [.. catalog, Refused("Hosting", "enterprise", "free") with { Source = "Second" }]);

        reported.Should().Equal([second]);
        var error = logger.Entries.Single(e => e.Level == LogLevel.Error);
        error.Template.Should().Be(InstanceAutoRegistrationService.NamedEntryRefusedButOfferedElsewhereTemplate);
        error.Message.Should().Contain("Second/Hosting").And.Contain("needs plan tier enterprise")
            .And.Contain("Source Plugins lists the same id first");
    }

    /// <summary>
    /// MeshWeaver#10071: the row that won the id is itself REFUSED. "Name the package from that source" would
    /// send the person into the refusal, so the error names the refusal and the order of the sources instead.
    /// </summary>
    [Fact]
    public void AnEntryShadowedByARefusedRow_IsAnErrorNamingThatRefusal_NotTheAdviceToNameIt()
    {
        var logger = new RecordingLogger();
        var second = new PluginGrantEntry { Source = "Second", PackageId = "Hosting" };
        var catalog = new[] { Refused("Hosting", "enterprise", "free") };

        var reported = InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, [second], [second], catalog, [Source, "Second"], selectedCount: 0, listingComplete: true,
            listed: [.. catalog, Listed("Hosting") with { Source = "Second" }]);

        reported.Should().Equal([second]);
        var error = logger.Entries.Single(e => e.Level == LogLevel.Error);
        error.Message.Should().Contain("Second/Hosting").And.Contain("source Plugins lists the same id first")
            .And.Contain("needs plan tier enterprise").And.Contain("on free");
        error.Message.Should().NotContain("Name the package from that source");
    }

    /// <summary>
    /// MeshWeaver#9182: a source that answered and listed NOTHING of its own says something about the grant, not
    /// about one package. It has its own template, because telemetry carries the template and masks the values.
    /// </summary>
    [Fact]
    public void AnEntryWhoseSourceAnsweredWithNothing_IsAnErrorNamingTheGrant()
    {
        var logger = new RecordingLogger();
        var other = new PluginGrantEntry { Source = "Second", PackageId = "Billing" };
        var catalog = new[] { Listed("Store") };

        InstanceAutoRegistrationService.ReportUnselectedOperatorEntries(
            logger, [other, Entry("Hosting")], [other, Entry("Hosting")], catalog, [Source, "Second"],
            selectedCount: 1, listingComplete: true, listed: catalog);

        var errors = logger.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        errors.Select(e => e.Template).Should().Equal(
            [InstanceAutoRegistrationService.NamedEntrySourceListsNothingTemplate, InstanceAutoRegistrationService.NamedEntryNotListedTemplate],
            "a source that lists other packages keeps the missing-package error");
        errors[0].Message.Should().Contain("Second/Billing");
    }

    /// <summary>Captures each record's level, formatted text and structured TEMPLATE — the
    /// template is what the error digest carries to triage, so it is asserted too.</summary>
    private sealed class RecordingLogger : ILogger
    {
        private ImmutableList<(LogLevel Level, string Message, string? Template)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message, string? Template)> Entries => Volatile.Read(ref entries);

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => Disposable.Empty;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var template = (state as IEnumerable<KeyValuePair<string, object?>>)?
                .FirstOrDefault(kv => kv.Key == "{OriginalFormat}").Value as string;
            ImmutableInterlocked.Update(ref entries, (list, e) => list.Add(e),
                (logLevel, formatter(state, exception), template));
        }
    }
}
