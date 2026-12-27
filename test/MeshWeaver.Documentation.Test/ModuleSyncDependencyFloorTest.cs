#pragma warning disable CS1591
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.GitSync;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Documentation.Test;

/// <summary>
/// 🚨 MeshWeaver#6067 follow-up, as data: a package whose declared <c>requires</c> floor the LOADED
/// dependency does not meet is DECLINED on import — its sources neither move nor compile against a
/// build that lacks what they call. Measured 2026-10-04: Hosting 1.56 (<c>AI@^1.21.0</c>) was
/// imported and compiled against the loaded AI 1.20.4, and every thread start threw
/// <c>MissingMethodException</c>.
/// </summary>
public class ModuleSyncDependencyFloorTest
{
    private const string Running = "3.0.0-ci.9930";

    private static readonly ImmutableDictionary<string, LoadedPackageModule> AiAt1204 =
        ImmutableDictionary<string, LoadedPackageModule>.Empty.Add("AI", new("MeshWeaver.AI", "1.20.4"));

    private static ModuleReading Hosting(params string[] requires)
        => new("Hosting", "", "5e0c0ffee5e0c0ff", null) { Requires = [.. requires] };

    private static ImmutableList<ModuleSyncOutcome> Judge(
        ModuleReading reading, IReadOnlyDictionary<string, LoadedPackageModule> loaded,
        IReadOnlyDictionary<string, string>? held = null)
        => ModuleSyncDecision.DeclineUnmetRequirements(
            ModuleSyncDecision.Decide([reading], held, Running, reconcile: false), [reading], loaded);

    /// <summary>THE repro: AI@^1.21.0 against a loaded AI 1.20.4 is declined, naming both.</summary>
    [Fact]
    public void ARequirementTheLoadedDependencyDoesNotMeet_DeclinesTheModule_NamingBothVersions()
    {
        var outcome = Judge(Hosting("Store@^1.0.0", "AI@^1.21.0"), AiAt1204,
            new Dictionary<string, string> { ["Hosting"] = "1d1d1d1d1d1d1d1d" }).Single();

        outcome.Outcome.Should().Be(ModuleSyncOutcomeKind.Declined);
        outcome.UnmetRequirement.Should().Be("AI@^1.21.0");
        outcome.Reason.Should().Contain("AI@^1.21.0").And.Contain("MeshWeaver.AI").And.Contain("1.20.4");
        outcome.HeldVersion.Should().Be("1d1d1d1d1d1d1d1d");
        ModuleSyncDecision.Recorded([outcome])["Hosting"].Should().Be("1d1d1d1d1d1d1d1d",
            "a declined module did not land, so the Space keeps the hash it held — its files stay in the next diff");
    }

    /// <summary>The release: once a satisfying AI is LOADED, the same tree syncs.</summary>
    [Fact]
    public void TheSameTree_Syncs_OnceASatisfyingDependencyIsLoaded()
        => Judge(Hosting("AI@^1.21.0"),
                ImmutableDictionary<string, LoadedPackageModule>.Empty.Add("AI", new("MeshWeaver.AI", "1.21.0")))
            .Single().Outcome.Should().Be(ModuleSyncOutcomeKind.Synced);

    /// <summary>An unknown loaded version, an uninstalled dependency and an unreadable range are not
    /// judged — the module syncs exactly as before this rule.</summary>
    [Theory]
    [InlineData("AI@^1.21.0", "Store")]
    [InlineData("AI@1.x", "AI")]
    [InlineData("AI", "AI")]
    public void WhatCannotBeJudged_Syncs(string requirement, string loadedPackage)
        => Judge(Hosting(requirement),
                ImmutableDictionary<string, LoadedPackageModule>.Empty.Add(loadedPackage, new("M", "1.20.4")))
            .Single().Outcome.Should().Be(ModuleSyncOutcomeKind.Synced);

    /// <summary>A platform-floor decline and an unchanged module pass through untouched.</summary>
    [Fact]
    public void OnlyASyncedOutcomeIsJudged()
    {
        var unchanged = Judge(Hosting("AI@^1.21.0"), AiAt1204,
            new Dictionary<string, string> { ["Hosting"] = "5e0c0ffee5e0c0ff" }).Single();
        unchanged.Outcome.Should().Be(ModuleSyncOutcomeKind.Unchanged);
        unchanged.UnmetRequirement.Should().BeNull();
    }

    /// <summary>The reading parses <c>content.requires</c> off the module root's index.json.</summary>
    [Fact]
    public void Read_ParsesTheDeclaredRequirements()
        => ModuleSyncDecision.Read([
                ("manifest.lock", """{"module":"Hosting","moduleVersion":"5e0c0ffee5e0c0ff"}"""),
                ("index.json", """{"content":{"requires":["Store@^1.0.0","AI@^1.21.0"],"minMeshVersion":"3.0.0-ci.9917"}}"""),
            ])
            .Single().Requires.Should().Equal("Store@^1.0.0", "AI@^1.21.0");

    /// <summary>Non-string and blank entries of <c>requires</c> are dropped, never read as a requirement.</summary>
    [Fact]
    public void Read_DropsNonStringAndBlankRequirements()
        => ModuleSyncDecision.Read([
                ("manifest.lock", """{"module":"Hosting","moduleVersion":"5e0c0ffee5e0c0ff"}"""),
                ("index.json", """{"content":{"requires":[" AI@^1.21.0 ",null,42,"  ",{"x":1}]}}"""),
            ])
            .Single().Requires.Should().Equal("AI@^1.21.0");

    /// <summary>A module with no index.json states no floor and no requirement.</summary>
    [Fact]
    public void Read_WithoutAnIndex_StatesNoFloorAndNoRequirement()
    {
        var reading = ModuleSyncDecision.Read([("manifest.lock", """{"module":"Hosting","moduleVersion":"5e0c0ffee5e0c0ff"}""")]).Single();
        reading.Floor.Should().BeNull();
        reading.Requires.Should().BeEmpty();
    }

    /// <summary>
    /// The loaded dependency is found case-insensitively, as the exact key is. Observed directly
    /// (#6173 review): the decline names the loaded 'AI' module and its version — an ABSENT
    /// dependency is not judged at all and would sync (see <see cref="WhatCannotBeJudged_Syncs"/>),
    /// and the reading states no platform floor, so only the case-insensitive match can produce
    /// this outcome. Its converse: a SATISFYING version under the differently-cased key syncs.
    /// </summary>
    [Fact]
    public void TheLoadedDependency_IsMatchedCaseInsensitively()
    {
        var declined = Judge(Hosting("ai@^1.21.0"), AiAt1204).Single();
        declined.Outcome.Should().Be(ModuleSyncOutcomeKind.Declined);
        declined.UnmetRequirement.Should().Be("ai@^1.21.0");
        declined.Reason.Should().Contain("MeshWeaver.AI").And.Contain("1.20.4");

        Judge(Hosting("ai@^1.21.0"),
                ImmutableDictionary<string, LoadedPackageModule>.Empty.Add("AI", new("MeshWeaver.AI", "1.21.3")))
            .Single().Outcome.Should().Be(ModuleSyncOutcomeKind.Synced);
    }

    /// <summary>
    /// #6111 review: an import held ONLY on an unmet requirement is not a platform-floor decline —
    /// its outcome and its activity line name the dependency, never "rolled forward".
    /// </summary>
    [Fact]
    public void ARequirementHold_IsNotReportedAsAPlatformFloorDecline()
    {
        GitHubSyncService.NoOpOutcome(0, 1).Should().Be(GitHubSyncService.RequirementUnmetOutcome);
        GitHubSyncService.NoOpOutcome(1, 1).Should().Be(GitHubSyncService.DeclinedOutcome);
        GitHubSyncService.NoOpOutcome(0, 0).Should().Be("Skipped");

        var held = new MeshWeaver.Graph.StaticRepoImportResult("Space", "manifest:Hosting=5e0c", GitHubSyncService.RequirementUnmetOutcome)
        {
            UnmetRequirementModules = ["Hosting (requires AI@^1.21.0)"],
        };
        GitHubActivityExtensions.ModulesRequirementUnmetLine(held)?.Message
            .Should().Contain("Hosting (requires AI@^1.21.0)").And.NotContain("rolled forward")
            .And.NotContain("Every other module synced",
                "the line is emitted on the no-op path too, where nothing was written (#6173 review)");
        GitHubActivityExtensions.ModulesRequirementUnmetLine(held with { UnmetRequirementModules = [] }).Should().BeNull();
    }

    private static ImmutableDictionary<string, LoadedPackageModule> Held(string package, string version)
        => ImmutableDictionary<string, LoadedPackageModule>.Empty.Add(package, new("", version) { ContentOnly = true });

    /// <summary>A dependency without a module is judged at the version its package root declares, by the
    /// series rule the load of a NodeType uses (MeshWeaver#9390).</summary>
    [Theory]
    [InlineData("4.2", ModuleSyncOutcomeKind.Declined)]
    [InlineData("4.3", ModuleSyncOutcomeKind.Synced)]
    [InlineData("5.0", ModuleSyncOutcomeKind.Declined)]
    [InlineData("not-a-version", ModuleSyncOutcomeKind.Synced)]
    public void AContentOnlyDependency_IsJudgedAtTheVersionThisMeshHolds(string held, string expected)
    {
        var outcome = Judge(Hosting("Store@^4.3.2"), Held("Store", held)).Single();
        outcome.Outcome.Should().Be(expected);
        if (expected != ModuleSyncOutcomeKind.Declined)
            return;
        outcome.UnmetRequirement.Should().Be("Store@^4.3.2");
        outcome.Reason.Should().Contain("Store@^4.3.2").And.Contain(held);
        ModuleSyncDecision.DeclineCondition(outcome, Running, null, Held("Store", held))
            .Should().Be($"Hosting:requires Store={held}", "the condition moves when the dependency's own import lands");
    }

    /// <summary>A dependency the same tree lands counts at the version it lands; one the tree declines
    /// stays at the version the mesh holds, and takes its dependents with it.</summary>
    [Theory]
    [InlineData(null, ModuleSyncOutcomeKind.Synced)]
    [InlineData("9.0.1", ModuleSyncOutcomeKind.Declined)]
    public void ADependencyInTheSameTree_IsJudgedAtTheVersionItLands(string? dependencyNeeds, string expected)
    {
        // Ordered so that the dependent is judged before the dependency is declined.
        ModuleReading[] tree =
        [
            new("Course", "Course", "cccccccccccccccc", null) { Requires = ["Store@^4.3.0"] },
            new("Store", "Store", "5555555555555555", null)
            {
                DeclaredVersion = "4.3",
                Requires = dependencyNeeds is null ? [] : [$"AI@^{dependencyNeeds}"],
            },
        ];
        var loaded = Held("Store", "4.2").Add("AI", new("MeshWeaver.AI", "1.20.4"));

        var outcomes = ModuleSyncDecision.DeclineUnmetRequirements(
            ModuleSyncDecision.Decide(tree, null, Running, reconcile: false), tree, loaded);

        outcomes.Single(o => o.Module == "Course").Outcome.Should().Be(expected);
        outcomes.Single(o => o.Module == "Store").Outcome.Should().Be(expected);
    }

    /// <summary>The reading parses the version the module root declares.</summary>
    [Fact]
    public void Read_ParsesTheDeclaredVersion()
        => ModuleSyncDecision.Read([
                ("manifest.lock", """{"module":"Hosting","moduleVersion":"5e0c0ffee5e0c0ff"}"""),
                ("index.json", """{"content":{"version":"4.3"}}"""),
            ])
            .Single().DeclaredVersion.Should().Be("4.3");

    /// <summary>What the rule cannot order is not judged, a number too large to be a version part and an
    /// upper-bound range included: null, never a fault and never a decline.</summary>
    [Theory]
    [InlineData("Store@^4.3.2", "4.3", true)]
    [InlineData("Store@4.3.2", "4.4", false)]
    [InlineData("Store@99999999999.1", "4.3", null)]
    [InlineData("Store@^4.3", "99999999999.1", null)]
    [InlineData("Store@<5.0", "4.2", null)]
    [InlineData("Store@<=5.0", "5.0", null)]
    public void WhatTheSeriesRuleCannotOrder_IsNotJudged(string requirement, string held, bool? expected)
        => ContentPackageVersions.Satisfies(requirement, held).Should().Be(expected);

    /// <summary>One root that faults or stays silent costs only its own answer, and an id that names a path
    /// below a root is never read.</summary>
    [Fact]
    public async Task OneUnreadableRoot_LeavesTheOthersJudged()
    {
        var asked = ImmutableList<string>.Empty;
        var unread = ImmutableList<string>.Empty;
        var versions = await ContentPackageVersions.Read(
                id =>
                {
                    asked = asked.Add(id);
                    return id switch
                    {
                        "Faults" => Observable.Throw<MeshNode?>(new InvalidOperationException("unreadable")),
                        "Silent" => Observable.Never<MeshNode?>(),
                        "Absent" => Observable.Return<MeshNode?>(null),
                        _ => Observable.Return<MeshNode?>(new MeshNode(id)
                        {
                            Content = JsonSerializer.SerializeToElement(new { version = "4.3" }),
                        }),
                    };
                },
                JsonSerializerOptions.Default,
                ["Faults", "Silent", "Absent", "Store", "Someone/Private"],
                TimeSpan.FromMilliseconds(200),
                (id, _) => ImmutableInterlocked.Update(ref unread, list => list.Add(id)))
            .FirstAsync().Await(TestContext.Current.CancellationToken);

        versions.Select(v => $"{v.Key}={v.Value}").Should().Equal("Store=4.3");
        unread.OrderBy(id => id, StringComparer.Ordinal).Should().Equal("Faults", "Silent");
        asked.Should().NotContain("Someone/Private");
    }
}
