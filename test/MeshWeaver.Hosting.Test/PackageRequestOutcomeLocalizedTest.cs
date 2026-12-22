using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using MeshWeaver.Reactive.Assertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// #9116 — an uninstall and a reload request stored <c>ModuleOutcome</c> / <c>Failure</c> as English prose and
/// had no page of their own, so a German viewer read English. Each sentence now carries a keyed form
/// (<see cref="KeyedSentence"/>) beside the English, and each request has a page that renders it in the VIEWER's
/// language. The English stays the wire value; a sentence with no faithful key is shown as stored.
/// </summary>
public class PackageRequestOutcomeLocalizedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder).AddPluginCatalog();

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    /// <summary>End to end: the executor writes the failure, and each viewer's page says it in their language.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AnUninstallThatFailed_ReadsInTheViewersLanguage()
    {
        var ct = TestContext.Current.CancellationToken;
        var ticket = await PackageUninstall.Request(Mesh, new PackageUninstallRequest { Package = "NotHere", Reason = "test", RequestedBy = "someone" })
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var path = ticket.Path ?? throw new InvalidOperationException(ticket.Refusal);
        const string english = "'NotHere' is not an installed package here — no Plugins/NotHere install record; nothing was touched";
        const string german = "'NotHere' ist hier kein installiertes Paket — es gibt keinen Installationseintrag Plugins/NotHere; nichts wurde verändert";

        var request = await Settled<PackageUninstallRequest>(path, r => PackageUninstallStatus.IsTerminal(r.Status), ct);
        request.Failure.Should().Be(english, "the stored English is the wire value and does not change");
        KeyedOutcome.Of(request);

        var de = await Page(path, "de", german, ct);
        de.Should().Contain("Paket-Deinstallation — Fehlgeschlagen");
        de.Should().NotContain(english, "a German viewer does not read the English failure");
        (await Page(path, "en", english, ct)).Should().Contain("Package uninstall — Failed");
    }

    /// <summary>The same for a reload.</summary>
    [Fact(Timeout = 120_000)]
    public async Task AReloadThatFailed_ReadsInTheViewersLanguage()
    {
        var ct = TestContext.Current.CancellationToken;
        var ticket = await ModuleReload.Request(Mesh, new ModuleReloadRequest { Module = "NotHere", Reason = "test", RequestedBy = "someone" })
            .Timeout(TestTimeouts.Convergence).Await(ct);
        var path = ticket.Path ?? throw new InvalidOperationException(ticket.Refusal);

        var request = await Settled<ModuleReloadRequest>(path, r => ModuleReloadStatus.IsTerminal(r.Status), ct);
        Assert.NotNull(request.Failure);
        Assert.NotNull(request.FailureText);
        request.FailureText.ToEnglish().Should().Be(request.Failure);
        var german = request.FailureText.Render("de");
        german.Should().NotBe(request.Failure);

        (await Page(path, "de", german, ct)).Should().Contain("Modul neu laden — Fehlgeschlagen");
        (await Page(path, "en", request.Failure, ct)).Should().Contain("Module reload — Failed");
    }

    /// <summary>What happened to the module is on the page, in the viewer's language; its names stay as they are.</summary>
    [Fact(Timeout = 120_000)]
    public async Task TheModuleOutcome_IsLocalized()
    {
        var ct = TestContext.Current.CancellationToken;
        var outcome = KeyedSentence.Verbatim("MeshWeaver.X:").Then(KeyedSentence.Of("uninstall.module.disabled"))
            .Then(KeyedSentence.Of("uninstall.module.notRetiredLive"), "; ").InBrackets(KeyedSentence.Of("uninstall.module.cannotUnload"))
            .Then(KeyedSentence.Of("uninstall.restart.noPath"), " — ");
        outcome.ToEnglish().Should().Be("MeshWeaver.X: landed generation disabled; not retired live (it cannot be unloaded in place) — "
                                        + "no self-update restart path on this host: it unloads at the next restart");
        var path = await Stored(new PackageUninstallRequest { Package = "X", Reason = "test", ModuleOutcome = outcome.ToEnglish(), ModuleOutcomeText = outcome }, ct);

        await Page(path, "de", "MeshWeaver.X: gelandete Generation deaktiviert; nicht im laufenden Betrieb entladen "
            + "(es lässt sich nicht im laufenden Betrieb entladen) — auf diesem Host gibt es keinen Neustartweg: es wird beim nächsten Neustart entladen", ct);
        await Page(path, "en", outcome.ToEnglish(), ct);
    }

    /// <summary>A record written before the keys, or whose keys name nothing this catalog knows, shows the stored sentence.</summary>
    [Fact(Timeout = 120_000)]
    public async Task ASentenceWithoutAFaithfulKey_IsShownAsStored()
    {
        var ct = TestContext.Current.CancellationToken;
        const string stored = "refused: something an older build said";
        foreach (var keyed in new[] { null, KeyedSentence.Of("uninstall.failure.fromTheFuture"), KeyedSentence.Of("uninstall.failure.noStorage") })
        {
            var path = await Stored(new PackageUninstallRequest { Package = "X", Reason = "test", Failure = stored, FailureText = keyed }, ct);
            await Page(path, "de", stored, ct);
        }
    }

    /// <summary>A re-armed reload has no failure, and no keyed form of the one it had.</summary>
    [Fact]
    public void ARearmedReload_KeepsNoKeyedFailure()
    {
        var why = KeyedSentence.Of("reload.failure.landing", ("message", "boom"));
        var rearmed = ModuleReload.Rearm(new ModuleReloadRequest { Reason = "test", Failure = why.ToEnglish(), FailureText = why }, DateTimeOffset.UnixEpoch);
        rearmed.Failure.Should().BeNull();
        rearmed.FailureText.Should().BeNull();
    }

    private Task<TRequest> Settled<TRequest>(string path, Func<TRequest, bool> settled, CancellationToken ct) where TRequest : class =>
        Access.RunAsSystem(() => Mesh.GetMeshNodeStream(path))
            .Select(n => n.ContentAs<TRequest>(Mesh.JsonSerializerOptions))
            .OfType<TRequest>()
            .Where(settled)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

    private Task<IReadOnlyList<string>> Page(string path, string locale, string expected, CancellationToken ct)
    {
        TestUsers.DevLogin(Mesh, TestUsers.Admin with { Locale = locale });
        return GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(new Address(path), new LayoutAreaReference(MeshNodeLayoutAreas.OverviewArea))
            .Select(change => (IReadOnlyList<string>)Strings(change.Value).ToList())
            .Should().Within(TestTimeouts.Convergence)
            .Match(s => s.Contains(expected), $"the page in '{locale}' says it", ct);
    }

    /// <summary>A finished request as some build stored it — no executor acts on it.</summary>
    private async Task<string> Stored(string nodeType, string ns, object content, CancellationToken ct)
    {
        var id = $"loc-{Guid.NewGuid():N}"[..20];
        await Access.RunAsSystem(() => Mesh.ServiceProvider.GetRequiredService<IMeshService>()
                .CreateNode(new MeshNode(id, ns) { Name = id, NodeType = nodeType, Content = content }))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        return $"{ns}/{id}";
    }

    private Task<string> Stored(PackageUninstallRequest request, CancellationToken ct) => Stored(PackageUninstallRequest.NodeType,
        PackageUninstallRequest.Namespace, request with { Status = PackageUninstallStatus.Failed }, ct);

    private static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString() ?? ""],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        _ => [],
    };
}

/// <summary>
/// What every uninstall request this suite runs is held to (#9116): an outcome sentence never lands without the
/// keyed form that reproduces it, so no executor path writes English only.
/// </summary>
internal static class KeyedOutcome
{
    /// <summary><paramref name="request"/>, once its outcome sentences are checked.</summary>
    public static PackageUninstallRequest Of(PackageUninstallRequest request)
    {
        Check(request.Failure, request.FailureText);
        Check(request.ModuleOutcome, request.ModuleOutcomeText);
        return request;

        static void Check(string? english, KeyedSentence? keyed)
        {
            if (english is null)
                return;
            Assert.NotNull(keyed);
            Assert.Equal(english, keyed.ToEnglish());
            Assert.All(keyed.Parts, p => Assert.NotEqual(p.Text.Key, p.Text.Render("de")));
        }
    }
}
