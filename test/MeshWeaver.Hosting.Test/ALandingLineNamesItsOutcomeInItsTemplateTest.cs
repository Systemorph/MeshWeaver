using System.Collections.Immutable;
using System.Linq;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Plugins#7318: the post-install landing line was logged with the bare template <c>"{Landing}"</c>.
/// Instance error telemetry ships the TEMPLATE, never the line, so every failed landing on a consumer
/// instance arrived as one signature whose digest said nothing. Each outcome now has its own fixed
/// template that names it, and the package and sentence ride as properties.
/// </summary>
public class ALandingLineNamesItsOutcomeInItsTemplateTest
{
    private static InstallCompletenessVerdict Verdict(InstallCompletenessKind kind) =>
        new("Pkg", "Pkg", kind, 3, kind == InstallCompletenessKind.Complete ? 3 : 1,
            kind == InstallCompletenessKind.Incomplete
                ? ImmutableSortedSet.Create("Pkg/a", "Pkg/b")
                : ImmutableSortedSet<string>.Empty,
            "because");

    [Fact]
    public void EveryOutcome_HasFixedText_AndOnlyThePackageAndLandingProperties()
    {
        var verdicts = new[]
        {
            Verdict(InstallCompletenessKind.Complete),
            Verdict(InstallCompletenessKind.Incomplete),
            Verdict(InstallCompletenessKind.TornDown),
            Verdict(InstallCompletenessKind.Undeclared),
            Verdict(InstallCompletenessKind.NotObserved),
            Verdict(InstallCompletenessKind.Complete) with { UnreadableFilePaths = ImmutableSortedSet.Create("Pkg/package.json") },
            Verdict(InstallCompletenessKind.Complete) with { AwaitingParserFilePaths = ImmutableSortedSet.Create("Pkg/Skill/x.md") },
        };
        var templates = verdicts.Select(InstallCompleteness.LandingTemplate).ToList();

        foreach (var template in templates)
        {
            Assert.NotEqual("{Landing}", template);
            Assert.StartsWith("[Landing] {Package} ", template);
            Assert.EndsWith(": {Landing}", template);
            // Exactly the two properties the call site passes — a third would bind to nothing.
            Assert.Equal(2, template.Count(c => c == '{'));
        }
        // Each outcome its own signature: the Undeclared and NotObserved pair share the "not verified" arm.
        Assert.Equal(6, templates.Distinct().Count());
    }

    [Fact]
    public void TheErrorOutcomes_NameWhatWentWrong_InTheTemplateItself()
    {
        Assert.Contains("STILL ABSENT", InstallCompleteness.LandingTemplate(Verdict(InstallCompletenessKind.Incomplete)));
        Assert.Contains("holds none of it", InstallCompleteness.LandingTemplate(Verdict(InstallCompletenessKind.TornDown)));
        // An unreadable file outranks the absence verdict, as it does in DescribeLanding.
        var unreadable = Verdict(InstallCompletenessKind.Incomplete) with { UnreadableFilePaths = ImmutableSortedSet.Create("Pkg/package.json") };
        Assert.Contains("packaging defect", InstallCompleteness.LandingTemplate(unreadable));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, InstallCompleteness.DescribeLanding(unreadable, "v1").Level);
    }
}
