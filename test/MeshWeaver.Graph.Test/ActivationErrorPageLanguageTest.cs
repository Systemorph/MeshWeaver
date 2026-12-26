using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// MeshWeaver#10231: the page shown when an instance cannot activate is in the VIEWER's language,
/// whatever the cause — while compiler output and the wire NACK stay exactly as they were.
/// </summary>
public class ActivationErrorPageLanguageTest(ITestOutputHelper output) : HubTestBase(output)
{
    private const string TypePath = "LanguageSpace/Widget";
    private const string InstancePath = "LanguageSpace/widget-1";
    private const string Diagnostic = "CS0103 Error (line 9): The name 'Chart' does not exist in the current context";

    /// <summary>A lookup that answers: nothing holds the type's path.</summary>
    private sealed class EmptyQueryCore : IMeshQueryCore
    {
        public IObservable<QueryResultChange<T>> Query<T>(MeshQueryRequest request, JsonSerializerOptions options)
            => Observable.Return(new QueryResultChange<T> { ChangeType = QueryChangeType.Initial, Items = [] });
    }

    private async Task<(string Page, string Nack)> Activate(
        string cause, string locale, CancellationToken ct)
    {
        var type = new MeshNode("Widget", "LanguageSpace")
        {
            NodeType = MeshNode.NodeTypePath,
            Content = new NodeTypeDefinition
            {
                CompilationStatus = cause == "undetermined" ? CompilationStatus.Unavailable : CompilationStatus.Error,
                CompilationError = cause == "compile" ? $"Compilation failed for '{TypePath}':\n{Diagnostic}" : null,
            },
        };
        var hub = Mesh.GetHostedHub(new Address("languagemesh", "1"), c => c
            .AddData()
            .WithPostingIdentity(PostingIdentity.System)
            .WithServices(services => services
                .AddSingleton<IMeshNodeStreamCache>(
                    new NodeTypeOccupiedPathActivationTest.TypeNodeStreamCache(Observable.Return(type)))
                .AddSingleton<IMeshQueryCore>(cause == "unregistered"
                    ? new EmptyQueryCore()
                    : new NodeTypeOccupiedPathActivationTest.AnsweringQueryCore(type))));
        var enriched = await NodeTypeEnrichmentHelpers
            .EnrichWithNodeType(hub, new MeshConfiguration(Array.Empty<MeshNode>()),
                compilationService: null, MeshNode.FromPath(InstancePath) with { NodeType = TypePath })
            .Take(1)
            .Should().Within(25.Seconds()).Emit("the activation ends on the error page",
                cancellationToken: ct);
        var nack = enriched.HubConfiguration!(new MessageHubConfiguration(null, new Address("node", "nack")))
            .Get<UnhandledMessageNack>()!.Reason;
        var page = await NodeTypeOccupiedPathActivationTest.RenderPage(Mesh, enriched, locale);
        Output.WriteLine(page);
        return (page, nack);
    }

    /// <summary>A German viewer reads German copy and summary; an English viewer the English ones.</summary>
    [Theory(Timeout = 60000)]
    [InlineData("compile", "de", "Kompilierung von „LanguageSpace/Widget“ fehlgeschlagen", "korrigieren Sie den Code")]
    [InlineData("undetermined", "de", "konnte nicht ermittelt werden", "keine Codeänderung nötig")]
    [InlineData("unregistered", "de", "ist nicht registriert", "korrigieren Sie den Code")]
    [InlineData("compile", "en", "Compilation failed for 'LanguageSpace/Widget'", "Please correct the code")]
    [InlineData("undetermined", "en", "could not be determined", "No code change is needed")]
    [InlineData("unregistered", "en", "is not registered", "Please correct the code")]
    public async Task ThePage_IsInTheViewersLanguage(string cause, string locale, string summary, string action)
    {
        var (page, nack) = await Activate(cause, locale, TestContext.Current.CancellationToken);

        page.Should().Contain(summary).And.Contain(action).And.Contain(TypePath);
        page.Should().Contain(locale == "de"
            ? "Diese Seite kann nicht angezeigt werden" : "This page can't be displayed");
        if (cause == "compile")
            page.Should().Contain($"```text\n{Diagnostic}\n```", "compiler output is never translated");
        if (locale == "de")
            foreach (var english in new[] { "couldn't be built", "Please correct", "No code change", "Compilation failed", "is not registered" })
                page.Should().NotContain(english, "a German viewer must not be shown our English sentences");
        nack.Should().NotContain("nicht", "the NACK is a wire and log text and stays English");
        nack.Should().Contain(TypePath).And.Contain(InstancePath);
    }

    /// <summary>Every cause — a later one included — has its own German copy for all three parts.</summary>
    [Fact]
    public void EveryCause_HasGermanCopy()
    {
        foreach (var cause in Enum.GetValues<NodeTypeEnrichmentHelpers.OverlayCause>())
        {
            var en = NodeTypeEnrichmentHelpers.OverlayCopy(cause);
            var de = NodeTypeEnrichmentHelpers.OverlayCopy(cause, "de");
            de.Intro.Should().NotBe(en.Intro, $"{cause}");
            de.CallToAction.Should().NotBe(en.CallToAction, $"{cause}");
            de.Guidance.Should().NotBe(en.Guidance, $"{cause}");
            foreach (var text in new[] { en.Intro, en.CallToAction, en.Guidance, de.Intro, de.CallToAction, de.Guidance })
                text.Should().NotStartWith("ui.", $"{cause}: a missing key renders as its own name");
        }
    }

    /// <summary>
    /// The English sentences are the NACK's and the log's text, so they are pinned; the German ones
    /// must carry the same facts. These causes need a minute-long wait or a store to reach by route.
    /// </summary>
    [Theory]
    [InlineData("ui.typeLookupTimedOutSummary", "The registration lookup for NodeType '<type>' did not complete within <lookupSeconds>s, and the type did not show up on its own stream within a further <settleSeconds>s.\nInstance '<instance>' is rendering this fallback until the lookup succeeds.")]
    [InlineData("ui.buildNotSettledSummary", "NodeType '<type>' build did not settle within <settleSeconds>s.\nInstance '<instance>' is rendering this fallback until the type's build settles.")]
    [InlineData("ui.enrichmentFaultedSummary", "NodeType '<type>' could not be prepared for instance '<instance>'\n<detail>")]
    [InlineData("ui.typeParkedSummary", "NodeType '<type>' failed to compile and is parked — instance '<instance>' cannot bind to it until the type's source is fixed.\n<detail>")]
    [InlineData("ui.assemblyUnavailableSummary", "The compiled assembly for '<type>' is recorded (collection=<collection>, version=<version>) but could not be resolved in this process's assembly store.")]
    [InlineData("ui.pinnedReleaseUnresolvedSummary", "Pinned release '<release>' for '<type>' could not be resolved.")]
    [InlineData("ui.pinnedReleaseRefusedSummary", "Pinned release '<release>': <detail>")]
    [InlineData("ui.pinnedReleaseMissingSummary", "Pinned release '<release>' assembly not found in store.")]
    [InlineData("ui.frameworkStaleSummary", "Built against a previous framework version")]
    public void EverySummary_KeepsItsEnglishSentence_AndItsFactsInGerman(string key, string english)
    {
        var facts = Regex.Matches(english, "<([a-zA-Z]+)>").Select(m => m.Groups[1].Value).ToArray();
        var summary = KeyedText.Of(key, facts.Select(f => (f, $"<{f}>")).ToArray());

        summary.Render("en").Should().Be(english);
        var german = summary.Render("de");
        german.Should().NotBe(english).And.NotContain("{");
        foreach (var fact in facts)
            german.Should().Contain($"<{fact}>");
    }

    /// <summary>Recorded text we have no key for — here a source-coverage finding above the
    /// compiler's report — is shown as recorded, never half translated.</summary>
    [Fact]
    public void RecordedTextWithoutAKey_IsShownAsRecorded()
    {
        var recorded = $"A declared source query matched nothing\n{Diagnostic}";
        var (error, text) = NodeTypeEnrichmentHelpers.CompileFailureText(
            TypePath, new NodeTypeDefinition { CompilationError = recorded });

        NodeTypeEnrichmentHelpers.BuildCauseMarkdown(
                NodeTypeEnrichmentHelpers.OverlayCause.CompileFailed, error, text, activityPath: null, locale: "de")
            .Should().Contain("**A declared source query matched nothing**")
            .And.Contain(Diagnostic)
            .And.Contain("Diese Seite kann nicht angezeigt werden");
    }
}
