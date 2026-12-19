using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Apps;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Reactive.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// The pure halves of the app directory (MeshWeaver.Plugins <c>Store/AppsOnTheInstance</c> §4):
/// reading an app root shape-tolerantly, the built-ins, the warm cache on virtual time, the
/// arrangement carried over from the legacy records, and the band's <c>Home:AppSource</c> switch.
/// </summary>
public class AppDirectoryPureTest
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    private static MeshNode Root(string path, string json, string? category = null) =>
        new(path)
        {
            NodeType = "Markdown",
            Name = path + " app",
            Icon = $"/static/{path}.svg",
            Description = $"{path} does things",
            Category = category,
            Content = JsonDocument.Parse(json).RootElement,
        };

    // ── App roots ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AnAppRoot_IsARootWhoseContentSaysApp()
    {
        var root = AppDirectory.ReadRoot(Root("Crm", """{"app":true,"entryPoint":"Crm/Pipeline"}""", "Business"), Options);
        root.Should().NotBeNull();
        root!.Path.Should().Be("Crm");
        root.Name.Should().Be("Crm app");
        root.Category.Should().Be("Business");
        root.OpenPath.Should().Be("Crm/Pipeline");
        root.ProbePath.Should().Be("Crm/Pipeline", "the probe is the ENTRY POINT — a gated root is everybody's storefront");
    }

    [Theory]
    [InlineData("""{"app":false}""")]
    [InlineData("""{"entryPoint":"X/Y"}""")]
    [InlineData("""{"app":"true"}""")]
    public void ARootWithoutTheAppFlag_IsNoApp(string json)
        => AppDirectory.ReadRoot(Root("X", json), Options).Should().BeNull();

    [Fact]
    public void ANonRoot_IsNoApp_EvenWithTheFlag()
        => AppDirectory.ReadRoot(new MeshNode("Inner", "X")
        {
            NodeType = "Markdown",
            Content = JsonDocument.Parse("""{"app":true}""").RootElement,
        }, Options).Should().BeNull("only a partition ROOT is an app");

    /// <summary>The content is read in whatever shape it arrives — typed content included, read by
    /// its concrete runtime type with a PascalCase property.</summary>
    [Fact]
    public void TypedContent_IsReadToo()
    {
        var node = new MeshNode("Typed") { NodeType = "Markdown", Content = new FakePluginContent(true, "Typed/Home") };
        var root = AppDirectory.ReadRoot(node, Options);
        root.Should().NotBeNull();
        root!.OpenPath.Should().Be("Typed/Home");
    }

    [Fact]
    public void AnAreaEntryPoint_IsProbedAtItsNode()
    {
        var root = AppDirectory.ReadRoot(Root("Approvals", """{"app":true,"entryPoint":"Approvals/Workspace/area/Approvals"}"""), Options)!;
        root.OpenPath.Should().Be("Approvals/Workspace/area/Approvals", "the tile opens the area");
        root.ProbePath.Should().Be("Approvals/Workspace", "but access is decided on the node");
    }

    [Fact]
    public void WithoutAnEntryPoint_TheRootIsBothTargetAndProbe()
    {
        var root = AppDirectory.ReadRoot(Root("Chess", """{"app":true}"""), Options)!;
        root.OpenPath.Should().Be("Chess");
        root.ProbePath.Should().Be("Chess");
    }

    // ── Built-ins ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void EveryViewer_HasSettingsAndInbox_OnlyAnAdminHasAdministration()
    {
        var user = AppDirectory.BuiltIns("alice", isGlobalAdmin: false);
        user.Select(e => e.Id).Should().Equal(AppDirectory.SettingsId, AppDirectory.InboxId);
        user[0].OpenPath.Should().Be($"alice/{MeshNodeLayoutAreas.SettingsArea}");
        user[1].OpenPath.Should().Be($"alice/{InboxLayoutArea.AreaName}", "the same target SeedInboxAppLogonAction seeds");
        user.Should().OnlyContain(e => e.BuiltIn && e.LabelKey != null);

        var admin = AppDirectory.BuiltIns("root", isGlobalAdmin: true);
        admin.Select(e => e.Id).Should().Equal(AppDirectory.SettingsId, AppDirectory.InboxId, AppDirectory.AdminId);
        admin[2].OpenPath.Should().Be(AdminAppNodeType.Path);
        admin[2].LabelKey.Should().Be("adminApp.title");
    }

    [Fact]
    public void TheAdminTile_CarriesTheInstanceName_WhenOneIsConfigured()
    {
        var german = new PersonTile("Max Muster", null, "de");
        var list = AppDirectory.Compose("root", [], isGlobalAdmin: true, german);

        var named = AppDirectory.WithInstanceLabel(list, "  acme-control ");
        var admin = named.Single(e => e.Id == AppDirectory.AdminId);
        admin.Name.Should().Be("acme-control", "an operator with several instances must see which one this is");
        admin.LabelKey.Should().BeNull("a label key would repaint the tile as the catalog's generic label");
        admin.OpenPath.Should().Be(AdminAppNodeType.Path, "only the label changes, never the target");
        named.Where(e => e.Id != AppDirectory.AdminId).Should().Equal(list.Where(e => e.Id != AppDirectory.AdminId),
            "no other tile is touched");

        AppDirectory.WithInstanceLabel(list, null).Should().BeSameAs(list, "no configured name keeps the generic label");
        AppDirectory.WithInstanceLabel(list, "  ").Should().BeSameAs(list);

        // A package app that happens to be rooted at the same id is not the built-in and is never relabelled.
        var notBuiltIn = ImmutableList.Create(new AppDirectoryEntry(AppDirectory.AdminId, "Package app", "a.svg", null, null, "Admin"));
        AppDirectory.WithInstanceLabel(notBuiltIn, "acme-control")[0].Name.Should().Be("Package app");
    }

    [Fact]
    public void ThePersonTile_CarriesTheViewersName_PictureAndASettingsDescription_InTheirLanguage()
    {
        var person = new PersonTile("Roland Bürgi", "data:image/png;base64,AAAA", "de");
        var tile = AppDirectory.BuiltIns("rbuergi", isGlobalAdmin: false, person)[0];
        tile.Id.Should().Be(AppDirectory.SettingsId);
        tile.Name.Should().Be("Roland Bürgi");
        tile.LabelKey.Should().BeNull("a label key would repaint the tile as the catalog's \"Settings\"");
        tile.Icon.Should().Be("data:image/png;base64,AAAA");
        tile.OpenPath.Should().Be($"rbuergi/{MeshNodeLayoutAreas.SettingsArea}");
        tile.Description.Should().Be(LocalizationCatalog.Get(AppDirectory.PersonSettingsDescriptionKey, "de"))
            .And.Contain("Einstellungen");

        var noPicture = AppDirectory.BuiltIns("rbuergi", isGlobalAdmin: false, person with { Icon = null, Locale = null })[0];
        noPicture.Icon.Should().Be(AppDirectory.PersonSettingsIcon, "a person's own settings show a person, never the admin gear");
        var admin = AppDirectory.BuiltIns("rbuergi", isGlobalAdmin: true, person with { Icon = null })
            .Single(e => e.Id == AppDirectory.AdminId);
        admin.Icon.Should().Be(AppDirectory.SettingsIcon);
        noPicture.Icon.Should().NotBe(admin.Icon, "the two settings tiles must be told apart at a glance");
        noPicture.Description.Should().Contain("settings");
    }

    [Fact]
    public void WithoutAName_TheTileStaysThePlainSettings()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        AppDirectory.ReadPerson(null, options).Should().BeNull();
        AppDirectory.ReadPerson(new MeshNode("acme") { NodeType = "Space", Name = "Acme Space" }, options)
            .Should().BeNull("only a USER node names the person tile");
        AppDirectory.PersonQuery("alice").Should().Be($"path:alice nodeType:{UserNodeType.NodeType}");
        AppDirectory.ReadPerson(new MeshNode("carol") { NodeType = "User", Name = "Carol Roe", Icon = "content:me.png" }, options)!
            .Icon.Should().Be(MeshNodeImageHelper.ResolvePictureUrl("content:me.png", "carol"))
            .And.NotStartWith("content:", "the synthetic _Apps row would resolve a relative picture against itself");
        foreach (var glyph in new[] { "Person", "🙂", "<svg xmlns='http://www.w3.org/2000/svg'/>" })
            AppDirectory.ReadPerson(new MeshNode("dave") { NodeType = "User", Name = "Dave Roe", Icon = glyph }, options)!
                .Icon.Should().BeNull($"'{glyph}' is no picture — the tile keeps the settings icon");
        AppDirectory.ReadPerson(new MeshNode("alice") { NodeType = "User", Name = "alice" }, options)
            .Should().BeNull("a name that is just the id says nothing the plain tile does not");
        AppDirectory.ReadPerson(new MeshNode("alice")
        {
            NodeType = "User",
            Name = "alice",
            Content = System.Text.Json.JsonSerializer.SerializeToElement(new { fullName = "Alice Muster", locale = "de" }),
        }, options).Should().Be(new PersonTile("Alice Muster", null, "de"));
        AppDirectory.ReadPerson(new MeshNode("bob") { NodeType = "User", Name = "Bob Roe", Icon = "/pic.png" }, options)
            .Should().Be(new PersonTile("Bob Roe", "/pic.png", null));
        AppDirectory.Compose("alice", [], isGlobalAdmin: false, person: null)[0].LabelKey.Should().Be("common.settings");
    }

    [Fact]
    public void Compose_PutsBuiltInsFirst_AppsByName_AndNeverListsTheAdminRootTwice()
    {
        var roots = new[]
        {
            new AppRoot("Zeta", "Zeta", "z.svg", null, "B", null),
            new AppRoot("Admin", "Admin root", "a.svg", null, null, null),
            new AppRoot("Alpha", "Alpha", "a.svg", null, "A", "Alpha/Go"),
        };
        var list = AppDirectory.Compose("bob", roots, isGlobalAdmin: true);
        list.Select(e => e.Id).Should().Equal("Settings", "Inbox", "Admin", "Alpha", "Zeta");
        list.Single(e => e.Id == "Alpha").OpenPath.Should().Be("Alpha/Go");
    }

    // ── Declared apps ────────────────────────────────────────────────────────────────────────

    // The two declarations the platform ships: the documentation (core) and the Threads fallback
    // the AI engine declares under the id of the package root it stands in for.
    private static readonly DeclaredApp Docs = new("Doc", "Documentation", "doc.svg", "Doc")
    {
        LabelKey = "launcher.documentation",
        LauncherGroup = "",
        ProbePath = "Doc",
    };

    private static readonly DeclaredApp ThreadsFallback = new("AI", "Threads", "ai.svg", "{user}/Chat")
    {
        LabelKey = "menu.threads",
        LauncherGroup = "",
    };

    /// <summary>
    /// #9106: a tile that names itself by catalog key carried the declared ENGLISH name on its row,
    /// and the native launcher grid paints the row's name — a German viewer saw "Docs", not "Doku".
    /// The name is resolved in the viewer's profile language; a package app (no key) and a viewer
    /// with no language keep the declared name. Negative control: before the fix the German Docs
    /// tile was named "Documentation".
    /// </summary>
    [Fact]
    public void ATileWithACatalogKey_IsNamedInTheViewersLanguage()
    {
        var german = new PersonTile("Max Muster", null, "de");
        var roots = new[] { new AppRoot("Chess", "Chess", "k.svg", null, "Games", null) };

        var list = AppDirectory.Compose("max", roots, isGlobalAdmin: true, german, [Docs]);

        list.Single(e => e.Id == "Doc").Name.Should().Be(LocalizationCatalog.Get("launcher.documentation", "de"))
            .And.Be("Doku");
        list.Single(e => e.Id == AppDirectory.InboxId).Name.Should().Be(LocalizationCatalog.Get("inbox.title", "de"))
            .And.NotBe("Inbox");
        list.Single(e => e.Id == AppDirectory.AdminId).Name.Should().Be(LocalizationCatalog.Get("adminApp.title", "de"));
        list.Single(e => e.Id == "Chess").Name.Should().Be("Chess", "a package app declares no key — its own name stands");
        list.Single(e => e.Id == AppDirectory.SettingsId).Name.Should().Be("Max Muster", "the person tile keeps the person's name");
        list.Single(e => e.Id == "Doc").LabelKey.Should().Be("launcher.documentation", "the key still rides for clients that resolve it");

        var noLanguage = AppDirectory.Compose("max", roots, isGlobalAdmin: false, german with { Locale = null }, [Docs]);
        noLanguage.Single(e => e.Id == "Doc").Name.Should().Be("Documentation", "no language: the declared name");
        AppDirectory.LabelIn("Declared", "no.such.catalog.key", "de").Should().Be("Declared");
        // A regional tag resolves to its language; a language the catalog does not ship falls back to
        // the catalog's English — never to the raw key, because only an English-catalog key is resolved.
        AppDirectory.LabelIn("Documentation", "launcher.documentation", "de-CH").Should().Be("Doku");
        AppDirectory.LabelIn("Documentation", "launcher.documentation", "xx")
            .Should().Be(LocalizationCatalog.Get("launcher.documentation", "en")).And.NotBe("launcher.documentation");
    }

    [Fact]
    public void DeclaredApps_AreTilesAmongTheApps_ByName_TopLevel_WithTheViewersOwnTarget()
    {
        var list = AppDirectory.Compose("device-user", [], isGlobalAdmin: true, person: null, [ThreadsFallback, Docs]);

        list.Select(e => e.Id).Should().Equal("Settings", "Inbox", "Admin", "Doc", "AI");
        var docs = list.Single(e => e.Id == "Doc");
        docs.OpenPath.Should().Be("Doc");
        docs.LabelKey.Should().Be("launcher.documentation");
        docs.BuiltIn.Should().BeTrue("a declared app is no package: its row names no plugin");
        docs.Category.Should().Be("", "declared top-level");
        docs.GroupDeclared.Should().BeTrue();
        list.Single(e => e.Id == "AI").OpenPath.Should().Be("device-user/Chat", "{user} is the viewer's own partition");
    }

    [Fact]
    public void AnAppRoot_WinsOverTheDeclaredAppItCovers_ByIdOrByTarget()
    {
        // A portal: the AI package's root is a visible tile — the engine's fallback must not stand beside it.
        var aiRoot = new AppRoot("AI", "Threads", "ai-root.svg", null, "AI & learning", "AI/AiThreads") { LauncherGroup = "" };
        var list = AppDirectory.Compose("alice", [aiRoot], isGlobalAdmin: false, person: null, [ThreadsFallback, Docs]);
        list.Where(e => e.Id == "AI").Should().ContainSingle().Which.OpenPath.Should().Be("AI/AiThreads");
        list.Single(e => e.Id == "AI").BuiltIn.Should().BeFalse("the root's tile, not the fallback");
        list.Select(e => e.Id).Should().Contain("Doc");

        // A root under another id that opens the SAME target covers the declaration too.
        var docsRoot = new AppRoot("Handbook", "Handbook", "h.svg", null, null, "Doc");
        AppDirectory.Compose("alice", [docsRoot], isGlobalAdmin: false, person: null, [Docs])
            .Select(e => e.Id).Should().Equal("Settings", "Inbox", "Handbook");
    }

    [Fact]
    public void ADeclaredApp_NeverDuplicatesABuiltIn_OrItself_AndAnAdminOnlyOneIsForAdmins()
    {
        var inboxAgain = new DeclaredApp("Mail", "Mail", "m.svg", "{user}/Inbox");
        var settingsId = new DeclaredApp(AppDirectory.SettingsId, "Settings", "s.svg", "elsewhere");
        var ops = new DeclaredApp("Ops", "Ops", "o.svg", "Ops") { AdminOnly = true };

        var user = AppDirectory.Compose("alice", [], isGlobalAdmin: false, person: null,
            [inboxAgain, settingsId, Docs, Docs with { Name = "Second Docs" }, ops]);
        user.Select(e => e.Id).Should().Equal("Settings", "Inbox", "Doc");
        user.Single(e => e.Id == "Doc").Name.Should().Be("Documentation", "two declarations of one id keep the first");

        AppDirectory.Compose("alice", [], isGlobalAdmin: true, person: null, [ops])
            .Select(e => e.Id).Should().Contain("Ops");
    }

    [Fact]
    public void TheFirstRegistration_Wins_BeforeTheAdminFilter_SoALaterOpenTwinNeverStandsIn()
    {
        var restricted = new DeclaredApp("Ops", "Ops (admin)", "o.svg", "Ops") { AdminOnly = true };
        var open = new DeclaredApp("Ops", "Ops (everyone)", "o.svg", "Ops/Public");

        AppDirectory.Compose("alice", [], isGlobalAdmin: false, person: null, [restricted, open])
            .Select(e => e.Id).Should().NotContain("Ops", "the first registration is admin-only; its later twin must not replace it");
        AppDirectory.Compose("root", [], isGlobalAdmin: true, person: null, [restricted, open])
            .Single(e => e.Id == "Ops").Name.Should().Be("Ops (admin)");
        AppDirectory.FirstPerId([open, restricted]).Should().Equal(open);
    }

    [Fact]
    public void IdsAndTargets_AreCoveredSeparately_ACrossMatchHidesNothing()
    {
        // A root `Handbook` opening `Doc`, and a declaration `Doc` opening `Doc/Reference`: neither
        // the ids nor the targets match, so both are tiles.
        var handbook = new AppRoot("Handbook", "Handbook", "h.svg", null, null, "Doc");
        var reference = new DeclaredApp("Doc", "Reference", "r.svg", "Doc/Reference");
        AppDirectory.Compose("alice", [handbook], isGlobalAdmin: false, person: null, [reference])
            .Select(e => e.Id).Should().Equal("Settings", "Inbox", "Handbook", "Doc");

        // …and the reverse cross-match: a declaration whose TARGET is another root's id.
        var crm = new AppRoot("Crm", "Crm", "c.svg", null, null, "Crm/Pipeline");
        AppDirectory.Compose("alice", [crm], isGlobalAdmin: false, person: null, [new DeclaredApp("Leads", "Leads", "l.svg", "Crm")])
            .Select(e => e.Id).Should().Contain("Leads");
    }

    [Fact]
    public void ADeclaredApp_ResolvesTheViewerToken_InTargetAndProbe()
    {
        var own = new DeclaredApp("Mine", "Mine", "m.svg", "{user}/Notes/") { ProbePath = "{USER}/Notes" };
        own.OpenPathFor("bob").Should().Be("bob/Notes");
        own.ProbePathFor("bob").Should().Be("bob/Notes");
        ThreadsFallback.ProbePathFor("bob").Should().BeNull("no probe: the viewer's own partition");
    }

    // ── The warm cache, on virtual time ──────────────────────────────────────────────────────

    private sealed class CountingSource
    {
        public int Built;
        public int Subscriptions;
        public int Disposals;
        public BehaviorSubject<ImmutableList<AppDirectoryEntry>> Subject { get; } = new(ImmutableList<AppDirectoryEntry>.Empty);

        public IObservable<ImmutableList<AppDirectoryEntry>> For(string viewer)
        {
            Interlocked.Increment(ref Built);
            return Observable.Create<ImmutableList<AppDirectoryEntry>>(observer =>
            {
                Interlocked.Increment(ref Subscriptions);
                var inner = Subject.Subscribe(observer);
                return () => { Interlocked.Increment(ref Disposals); inner.Dispose(); };
            });
        }
    }

    [Fact]
    public void TheCache_ReusesTheStream_WithinTheWarmWindow_AndDisposesItAfter()
    {
        var scheduler = new TestScheduler();
        var source = new CountingSource();
        using var cache = new AppDirectoryCache(source.For, scheduler, AppDirectoryCache.WarmLifetime);

        var first = cache.ForViewer("alice").Subscribe(_ => { });
        first.Dispose();
        scheduler.AdvanceBy(TimeSpan.FromMinutes(4).Ticks);
        cache.IsWarm("alice").Should().BeTrue("4 minutes after the last subscriber it is still warm");
        source.Disposals.Should().Be(0);

        // Back within the window: the SAME computation, no recompute.
        ImmutableList<AppDirectoryEntry>? painted = null;
        var second = cache.ForViewer("alice").Subscribe(v => painted = v);
        painted.Should().NotBeNull("a warm stream paints at once from its Replay(1)");
        source.Subscriptions.Should().Be(1);
        source.Built.Should().Be(1);
        second.Dispose();

        // The clock SLID: 4 minutes after the second leave is still inside its own window …
        scheduler.AdvanceBy(TimeSpan.FromMinutes(4).Ticks);
        cache.IsWarm("alice").Should().BeTrue("each subscriber resets the clock");
        // … and 5 minutes after it, the computation is gone.
        scheduler.AdvanceBy(TimeSpan.FromMinutes(1).Ticks + 1);
        cache.IsWarm("alice").Should().BeFalse();
        source.Disposals.Should().Be(1, "the upstream is disposed when the warm window lapses");

        // Idle longer than the window: the next subscriber recomputes once.
        using var third = cache.ForViewer("alice").Subscribe(_ => { });
        source.Built.Should().Be(2);
        source.Subscriptions.Should().Be(2);
    }

    [Fact]
    public void TheCache_HoldsTheStream_WhileAnyoneIsSubscribed()
    {
        var scheduler = new TestScheduler();
        var source = new CountingSource();
        using var cache = new AppDirectoryCache(source.For, scheduler, AppDirectoryCache.WarmLifetime);

        using var keeper = cache.ForViewer("alice").Subscribe(_ => { });
        cache.ForViewer("alice").Subscribe(_ => { }).Dispose();
        scheduler.AdvanceBy(TimeSpan.FromHours(1).Ticks);
        cache.IsWarm("alice").Should().BeTrue("a subscriber is still there; the clock only runs when nobody is");
        source.Disposals.Should().Be(0);
    }

    [Fact]
    public void TwoConcurrentFirstSubscribers_ShareOneComputation()
    {
        var scheduler = new TestScheduler();
        var source = new CountingSource();
        using var cache = new AppDirectoryCache(source.For, scheduler, AppDirectoryCache.WarmLifetime);

        // Both subscribe BEFORE the source has produced anything — the first-paint race.
        var seenA = new List<ImmutableList<AppDirectoryEntry>>();
        var seenB = new List<ImmutableList<AppDirectoryEntry>>();
        IDisposable? a = null, b = null;
        Parallel.Invoke(
            () => a = cache.ForViewer("alice").Subscribe(v => { lock (seenA) seenA.Add(v); }),
            () => b = cache.ForViewer("alice").Subscribe(v => { lock (seenB) seenB.Add(v); }));

        source.Built.Should().Be(1, "both first subscribers join one computation");
        source.Subscriptions.Should().Be(1);
        var next = ImmutableList.Create(new AppDirectoryEntry("X", "X", "x.svg", null, null, "X"));
        source.Subject.OnNext(next);
        seenA.Last().Should().BeSameAs(next);
        seenB.Last().Should().BeSameAs(next);
        a!.Dispose();
        b!.Dispose();
    }

    /// <summary>A faulted computation is evicted at once — never replayed to the warm window's
    /// subscribers — and the next subscriber recomputes.</summary>
    [Fact]
    public void AFaultedComputation_IsEvicted_AndTheNextSubscriberRecomputes()
    {
        var built = 0;
        IObservable<ImmutableList<AppDirectoryEntry>> Source(string viewer)
        {
            built++;
            return built == 1
                ? Observable.Throw<ImmutableList<AppDirectoryEntry>>(new InvalidOperationException("roots query failed"))
                : Observable.Return(ImmutableList<AppDirectoryEntry>.Empty).Concat(Observable.Never<ImmutableList<AppDirectoryEntry>>());
        }
        using var cache = new AppDirectoryCache(Source, new TestScheduler(), AppDirectoryCache.WarmLifetime);

        Exception? error = null;
        cache.ForViewer("alice").Subscribe(_ => { }, e => error = e);
        error.Should().NotBeNull();
        cache.IsWarm("alice").Should().BeFalse("a fault is not kept warm");

        ImmutableList<AppDirectoryEntry>? painted = null;
        Exception? second = null;
        using var again = cache.ForViewer("alice").Subscribe(v => painted = v, e => second = e);
        built.Should().Be(2, "the next subscriber builds a fresh computation");
        second.Should().BeNull();
        painted.Should().NotBeNull();
    }

    [Fact]
    public void Viewers_DoNotShareAComputation()
    {
        var source = new CountingSource();
        using var cache = new AppDirectoryCache(source.For, new TestScheduler(), AppDirectoryCache.WarmLifetime);
        using var a = cache.ForViewer("alice").Subscribe(_ => { });
        using var b = cache.ForViewer("bob").Subscribe(_ => { });
        source.Built.Should().Be(2);
    }

    // ── The arrangement ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheSeed_CarriesGroupOrderAndCustomGroup_FromTheLegacyRecords()
    {
        MeshNode Record(string id, string json) => new(id, "alice/_App")
        {
            NodeType = AppNodeType.NodeType,
            Content = JsonDocument.Parse(json).RootElement,
        };
        var arrangement = LauncherArrangementSource.FromLegacyRecords(
        [
            Record("Crm", """{"$type":"App","plugin":"Crm","group":"Work","order":2,"customGroup":true}"""),
            Record("Chess", """{"$type":"App","plugin":"Chess","group":"Games","order":1}"""),
            Record("Inbox", """{"$type":"App","plugin":"","openPath":"alice/Inbox","group":"","order":3}"""),
            Record("Doc", """{"$type":"App","plugin":"Doc"}"""),
        ], Options);

        arrangement.Entries.Keys.OrderBy(k => k).Should().Equal(["Chess", "Crm", "Inbox"], "a never-placed record carries nothing over");
        arrangement.For("Crm").Should().Be(new LauncherEntry { Group = "Work", Order = 2, CustomGroup = true });
        arrangement.For("Chess").Should().Be(new LauncherEntry { Group = "Games", Order = 1, CustomGroup = false });
        arrangement.For("Inbox").Should().Be(new LauncherEntry { Group = "", Order = 3, CustomGroup = false },
            "an area app is keyed by its record id, which is the built-in's id");
    }

    [Fact]
    public void Rows_TakeTheGroupFromTheArrangement_ElseTheCategory()
    {
        var entries = ImmutableList.Create(
            new AppDirectoryEntry("Crm", "CRM", "c.svg", "d", "Business", "Crm/Pipeline"),
            new AppDirectoryEntry("Chess", "Chess", "k.svg", null, "Games", "Chess"));
        var arrangement = new LauncherArrangement().Place("Crm", "Mine", 4);

        var rows = AppDirectoryQueryProvider.Rows("alice", entries, arrangement, Options);

        rows.Select(r => r.Path).Should().Equal("alice/_Apps/Crm", "alice/_Apps/Chess");
        rows.Should().OnlyContain(r => r.NodeType == AppNodeType.NodeType);
        var crm = rows[0].ContentAs<App>(Options)!;
        crm.Group.Should().Be("Mine");
        crm.Order.Should().Be(4);
        crm.Plugin.Should().Be("Crm");
        crm.OpenPath.Should().Be("Crm/Pipeline");
        rows[0].MainNode.Should().Be("Crm/Pipeline", "a tile navigates straight to the entry point");
        rows[1].ContentAs<App>(Options)!.Group.Should().Be("Games", "unplaced → the root's category");
        rows[1].ContentAs<App>(Options)!.Order.Should().Be(0);
    }

    /// <summary>An entry that only carries an ORDER keeps the category (<c>null</c> group); a
    /// deliberately ungrouped tile (<c>""</c>) stays ungrouped.</summary>
    [Fact]
    public void ANullGroup_FallsBackToTheCategory_AnEmptyGroupStaysUngrouped()
    {
        var entries = ImmutableList.Create(
            new AppDirectoryEntry("Crm", "CRM", "c.svg", null, "Business", "Crm"),
            new AppDirectoryEntry("Chess", "Chess", "k.svg", null, "Games", "Chess"));
        var arrangement = new LauncherArrangement
        {
            Entries = ImmutableDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, new[]
            {
                KeyValuePair.Create("Crm", new LauncherEntry { Group = null, Order = 3 }),
                KeyValuePair.Create("Chess", new LauncherEntry { Group = "", Order = 1 }),
            }),
        };
        var rows = AppDirectoryQueryProvider.Rows("alice", entries, arrangement, Options);
        rows[0].ContentAs<App>(Options)!.Group.Should().Be("Business");
        rows[0].ContentAs<App>(Options)!.Order.Should().Be(3);
        rows[1].ContentAs<App>(Options)!.Group.Should().Be("");
        rows[0].ContentAs<App>(Options)!.Source.Should().Be(AppSources.Directory);
    }

    /// <summary>
    /// <c>adminOnly: true</c> makes the tile a GLOBAL ADMIN's only, like Administration (Feedback's
    /// review app): an admin sees it, everyone else does not, and only a literal <c>true</c> opts in.
    /// </summary>
    [Theory]
    [InlineData("""{"app":true,"adminOnly":true}""", true)]
    [InlineData("""{"app":true,"adminOnly":false}""", false)]
    [InlineData("""{"app":true,"adminOnly":"true"}""", false)]
    [InlineData("""{"app":true}""", false)]
    public void AnAppRoot_ReadsAdminOnly_AsALiteralTrue(string json, bool expected)
        => AppDirectory.ReadRoot(Root("Feedback", json), Options)!.AdminOnly.Should().Be(expected);

    [Fact]
    public void AnAdminOnlyApp_IsATileForAGlobalAdmin_AndForNobodyElse()
    {
        var feedback = AppDirectory.ReadRoot(Root("Feedback", """{"app":true,"adminOnly":true}"""), Options)!;
        var crm = AppDirectory.ReadRoot(Root("Crm", """{"app":true}"""), Options)!;

        AppDirectory.Compose("alice", [feedback, crm], isGlobalAdmin: false)
            .Select(e => e.Id).Should().Contain("Crm").And.NotContain("Feedback");
        AppDirectory.Compose("bob", [feedback, crm], isGlobalAdmin: true)
            .Select(e => e.Id).Should().Contain("Crm").And.Contain("Feedback");
    }

    /// <summary>A package declares <c>launcherGroup: ""</c> to sit TOP-LEVEL (the Inbox's shape) and
    /// <c>launcherGroupOrder</c> to sort its group; both are read off the root content, shape-tolerantly.</summary>
    [Fact]
    public void AnAppRoot_DeclaresATopLevelTile_AndAGroupOrder_AsData()
    {
        var threads = AppDirectory.ReadRoot(
            new MeshNode("AI") { Name = "Threads", Category = "AI & learning", Content = System.Text.Json.JsonDocument.Parse(
                """{"app":true,"entryPoint":"AI/AiThreads","launcherGroup":""}""").RootElement.Clone() }, Options)!;
        var crm = AppDirectory.ReadRoot(
            new MeshNode("Crm") { Name = "CRM", Category = "Business", Content = System.Text.Json.JsonDocument.Parse(
                """{"app":true,"launcherGroupOrder":7}""").RootElement.Clone() }, Options)!;

        threads.LauncherGroup.Should().Be("", "an empty group is a real value: top-level, in no folder");
        crm.LauncherGroup.Should().BeNull("not declared → the store category applies");
        crm.LauncherGroupOrder.Should().Be(7);

        var entries = AppDirectory.Compose("alice", [threads, crm], isGlobalAdmin: false);
        entries.Single(e => e.Id == "AI").Category.Should().Be("");
        entries.Single(e => e.Id == "AI").GroupDeclared.Should().BeTrue();
        entries.Single(e => e.Id == "Crm").Category.Should().Be("Business");
        entries.Single(e => e.Id == "Crm").GroupDeclared.Should().BeFalse();
    }

    /// <summary>Settings and Administration share ONE group, sorted last; the Inbox stays top-level.</summary>
    [Fact]
    public void TheSettingsTiles_ShareOneLastGroup_TheInboxStaysTopLevel()
    {
        var entries = AppDirectory.BuiltIns("alice", isGlobalAdmin: true);
        entries.Where(e => e.Id is AppDirectory.SettingsId or AppDirectory.AdminId)
            .Should().OnlyContain(e => e.Category == AppDirectory.SettingsGroup
                                       && e.GroupDeclared && e.GroupOrder == AppDirectory.LastGroupOrder
                                       && e.GroupLabelKey == "common.settings");
        entries.Single(e => e.Id == AppDirectory.InboxId).Category.Should().BeNull();
        entries.Single(e => e.Id == AppDirectory.InboxId).GroupOrder.Should().Be(0);
    }

    /// <summary>A DECLARED group beats the legacy seed's non-custom copy, never the viewer's own choice.</summary>
    [Fact]
    public void ADeclaredGroup_BeatsTheSeedCopy_NeverTheViewersChoice()
    {
        var declared = new AppDirectoryEntry("AI", "Threads", "t.svg", null, "", "AI/AiThreads") { GroupDeclared = true, GroupOrder = 5 };
        var seeded = new LauncherArrangement
        {
            Entries = ImmutableDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, new[]
            {
                KeyValuePair.Create("AI", new LauncherEntry { Group = "AI", Order = 2 }),
            }),
        };
        var seededRow = AppDirectoryQueryProvider.Rows("alice", [declared], seeded, Options)[0].ContentAs<App>(Options)!;
        seededRow.Group.Should().Be("", "the seed's copy of an old category yields to the declared group");
        seededRow.GroupOrder.Should().Be(5);
        var labelled = declared with { GroupLabelKey = "common.settings" };
        AppDirectoryQueryProvider.Rows("alice", [labelled], seeded, Options)[0].ContentAs<App>(Options)!
            .GroupLabelKey.Should().Be("common.settings", "the heading is localized by key; Group stays the identity");

        var chosen = new LauncherArrangement().Place("AI", "Mine", 1);
        var chosenRow = AppDirectoryQueryProvider.Rows("alice", [declared], chosen, Options)[0].ContentAs<App>(Options)!;
        chosenRow.Group.Should().Be("Mine", "a group the viewer chose always wins");
        chosenRow.GroupOrder.Should().Be(0, "the declared sort preference belongs to the declared group");
        AppDirectoryQueryProvider.Rows("alice", [labelled], chosen, Options)[0].ContentAs<App>(Options)!
            .GroupLabelKey.Should().BeNull("a viewer-authored group name is shown as written");
    }

    /// <summary>The snapshot fold behind the provider's unified surface applies EVERY delta kind —
    /// a Removed path leaves the snapshot (the interface's default bridge drops Removed).</summary>
    [Fact]
    public void TheSnapshotFold_AppliesRemovals()
    {
        var parsed = new QueryParser().Parse("namespace:alice/_Apps");
        MeshNode Row(string id) => new(id, "alice/_Apps") { NodeType = AppNodeType.NodeType };
        var folded = new List<ImmutableDictionary<string, MeshNode>>();
        LauncherArrangementSource.Fold(new[]
        {
            new QueryResultChange<MeshNode> { ChangeType = QueryChangeType.Initial, Items = [Row("A"), Row("B")], Query = parsed },
            new QueryResultChange<MeshNode> { ChangeType = QueryChangeType.Removed, Items = [Row("A")], Query = parsed },
        }.ToObservable()).Subscribe(folded.Add);
        folded.Last().Keys.Should().Equal("alice/_Apps/B");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Records", true)]
    [InlineData("directory", true)]
    [InlineData("bogus", false)]
    public void UnknownAppSources_AreReportable(string? value, bool known)
        => HomeAppSource.IsKnown(value).Should().Be(known);

    [Theory]
    [InlineData("alice/_Apps/Crm", true, "alice", "Crm")]
    [InlineData("alice/_Apps/Edu~2FCourses", true, "alice", "Edu/Courses")]
    [InlineData("alice/_Apps/A~7EB", true, "alice", "A~B")]
    [InlineData("alice/_App/Crm", false, "", "")]
    [InlineData("alice/_Apps", false, "", "")]
    [InlineData("alice/_Apps/Crm/x", false, "", "")]
    public void ADirectoryRow_IsRecognisedByItsPath(string path, bool isRow, string owner, string appId)
    {
        LauncherArrangementPaths.TryParseRow(path, out var o, out var a).Should().Be(isRow);
        o.Should().Be(owner);
        a.Should().Be(appId);
    }

    // ── Installed, and not a section of another app ──────────────────────────────────────────

    private static InstallEvidence Evidence(string[] records, string[]? synced = null, string[]? uninstalled = null) =>
        new(Set(records), Set(synced ?? []), Set(uninstalled ?? []));

    // The directory reads every set case-insensitively (RecordIds / PartitionsOf / UninstalledPackages).
    private static ImmutableHashSet<string> Set(string[] ids) => ids.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void ARoot_CarriesItsHostedIn()
    {
        AppDirectory.ReadRoot(Root("Signature", """{"app":true,"hostedIn":"{user}/Settings"}"""), Options)!
            .HostedIn.Should().Be("{user}/Settings");
        AppDirectory.ReadRoot(Root("Crm", """{"app":true}"""), Options)!.HostedIn.Should().BeNull();
    }

    [Theory]
    // record present → installed, whatever else is said
    [InlineData(true, false, false, true)]
    [InlineData(true, true, true, true)]
    // a git-provisioned package writes no record: its sync source is the evidence…
    [InlineData(false, true, false, true)]
    // …until an uninstall request names it (phase 1 removed the record, the data and sync stayed)
    [InlineData(false, true, true, false)]
    // uninstalled with its data retained, never git-provisioned: nothing says installed
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    public void Installed_IsTheRecord_OrAGitSyncNoUninstallNames(bool record, bool synced, bool uninstalled, bool expected)
    {
        var evidence = Evidence(record ? ["Crm"] : [], synced ? ["Crm"] : [], uninstalled ? ["Crm"] : []);
        evidence.IsInstalled("Crm").Should().Be(expected);
        evidence.IsInstalled("crm").Should().Be(expected, "package ids are case-insensitive, like paths");
    }

    /// <summary>
    /// The DEFAULT APPS (Threads = package <c>AI</c>, Examples = package <c>Developer</c>) as their
    /// roots are authored — <c>tier: free</c>, <c>defaultApp</c>, <c>app</c>. Once the package is
    /// installed, they are tiles for ANY viewer beside the built-ins Inbox and Settings, and a plan is
    /// never consulted: the launcher decides on the install record and the viewer's read grant alone
    /// (a free-plan viewer has both for a free, pre-installed package).
    /// </summary>
    [Fact]
    public void TheDefaultApps_AreTilesForAnyViewerOnceInstalled_BesideInboxAndSettings()
    {
        var threads = AppDirectory.ReadRoot(Root("AI",
            """{"app":true,"entryPoint":"AI/AiThreads","tier":"free","preInstalled":true,"defaultApp":true}"""), Options)!;
        var examples = AppDirectory.ReadRoot(Root("Developer",
            """{"app":true,"entryPoint":"Developer/Home","tier":"free","preInstalled":true,"defaultApp":true}"""), Options)!;
        var evidence = Evidence(["AI", "Developer"]);

        AppDirectory.IsTile(threads, evidence).Should().BeTrue();
        AppDirectory.IsTile(examples, evidence).Should().BeTrue();
        AppDirectory.IsTile(threads, Evidence([])).Should().BeFalse("not installed, no tile");

        var list = AppDirectory.Compose("rbuergi", [threads, examples], isGlobalAdmin: false);
        list.Select(e => e.Id).Should().Contain(["Inbox", "Settings", "AI", "Developer"]);
        list.Select(e => e.Id).Should().NotContain("Admin", "a plain viewer has no Administration");
    }

    [Fact]
    public void AnUninstalledApp_IsNoTile_EvenWithItsRootAndAppFlagLeft()
    {
        var parties = AppDirectory.ReadRoot(Root("Parties", """{"app":true}"""), Options)!;
        AppDirectory.IsTile(parties, Evidence(["Crm"])).Should().BeFalse(
            "phase 1 of an uninstall removes the record and keeps the root — the tile must go with the record");
        AppDirectory.IsTile(parties, Evidence(["Parties"])).Should().BeTrue();
    }

    [Theory]
    [InlineData("Developer/Home", false)]
    [InlineData("Games/Home", false)]
    [InlineData("AI/AiThreads", false)]
    // a settings tab of the person app may still belong to an app (Signature)
    [InlineData("{user}/Settings", true)]
    [InlineData("{USER}/settings", true)]
    public void AHostedPackage_IsNoTile_UnlessItsHostIsThePersonApp(string host, bool tile)
    {
        var root = AppDirectory.ReadRoot(Root("Pack", $$"""{"app":true,"hostedIn":"{{host}}"}"""), Options)!;
        AppDirectory.IsTile(root, Evidence(["Pack"])).Should().Be(tile);
    }

    [Fact]
    public void TheEvidence_IsReadOffTheRecordsSyncSourcesAndUninstallRequests()
    {
        AppDirectory.RecordIds([
            new MeshNode("Crm", AppDirectory.InstallRecordsPartition) { NodeType = "Package" },
            new MeshNode("_DefaultInstallLedger", "Elsewhere"),
        ]).OrderBy(x => x, StringComparer.Ordinal).Should().Equal(["Crm"], "only a node IN the records partition is a record");

        // A record whose package installs into ANOTHER partition is keyed by that partition — the root's path.
        AppDirectory.RecordIds([
            new MeshNode("CrmPackage", AppDirectory.InstallRecordsPartition)
            {
                NodeType = "Package",
                Content = JsonDocument.Parse("""{"id":"CrmPackage","targetPartition":"Crm"}""").RootElement,
            },
        ], Options).OrderBy(x => x, StringComparer.Ordinal).Should().Equal(["Crm"]);

        AppDirectory.PartitionsOf([
            MeshNode.FromPath("Reinsurance/_GitSync"),
            MeshNode.FromPath("Manufacturing/_GitSync/main"),
        ]).OrderBy(x => x, StringComparer.Ordinal).Should().Equal("Manufacturing", "Reinsurance");

        AppDirectory.UninstalledPackages([
            new MeshNode("r1", "Admin/_PackageUninstall") { Content = JsonDocument.Parse("""{"package":"Parties","status":"AwaitingConfirmation"}""").RootElement },
            new MeshNode("r2", "Admin/_PackageUninstall") { Content = new System.Text.Json.Nodes.JsonObject { ["Package"] = "DeepSign", ["Status"] = "Done" } },
            new MeshNode("r3", "Admin/_PackageUninstall") { Content = new PackageUninstallRequest { Package = "Crm", Status = PackageUninstallStatus.TearingDown } },
            new MeshNode("r4", "Admin/_PackageUninstall") { Content = JsonDocument.Parse("""{"status":"Done"}""").RootElement },
            // the partitions a completed request recorded count too — roots are keyed by partition
            new MeshNode("r5", "Admin/_PackageUninstall") { Content = JsonDocument.Parse("""{"package":"Pkg","status":"Done","partitions":[{"partition":"PkgSpace"}]}""").RootElement },
        ], Options).OrderBy(x => x, StringComparer.Ordinal).Should().Equal(["Crm", "DeepSign", "Parties", "Pkg", "PkgSpace"], "content is read in whatever shape it arrives");
    }

    [Theory]
    // phase 1 has not removed anything yet…
    [InlineData("Requested")]
    [InlineData("Uninstalling")]
    // …or refused (a git-provisioned package has no record, a shared partition, user data) and removed nothing
    [InlineData("Failed")]
    [InlineData(null)]
    public void ARequestThatDidNotCompletePhaseOne_UninstallsNothing(string? status)
    {
        var json = status is null ? """{"package":"Crm"}""" : $$"""{"package":"Crm","status":"{{status}}"}""";
        var uninstalled = AppDirectory.UninstalledPackages(
            [new MeshNode("r1", "Admin/_PackageUninstall") { Content = JsonDocument.Parse(json).RootElement }], Options);
        uninstalled.Should().BeEmpty("only AwaitingConfirmation, TearingDown and Done say the package is gone");
        new InstallEvidence([], ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "Crm"), uninstalled)
            .IsInstalled("Crm").Should().BeTrue("a refused uninstall leaves a git-provisioned app installed — and its tile");
    }

    [Fact]
    public void TheEvidenceQueries_AreAnchoredOrDeclared_AndComplete()
    {
        var parser = new QueryParser();
        AppDirectory.InstallRecordsQuery.Should().Contain("path:Plugins scope:children nodeType:Package");
        AppDirectory.UninstallRequestsQuery.Should().Contain("namespace:Admin/_PackageUninstall");
        parser.Parse(AppDirectory.SyncSourcesQuery).CrossPartition.Should().BeTrue("sync sources live in every partition");
        foreach (var query in new[] { AppDirectory.InstallRecordsQuery, AppDirectory.SyncSourcesQuery, AppDirectory.UninstallRequestsQuery })
            query.Should().Contain(MeshQueryRequest.CompleteQualifier, "an enumeration — a truncated page would drop an installed app");
    }

    [Fact]
    public void TheRootsQuery_IsTheDeclaredPackageRootShape_WithAnExplicitLimit()
    {
        var parsed = new QueryParser().Parse(AppDirectory.RootsQuery);
        parsed.CrossPartition.Should().BeTrue("a query without partitions:all is refused or incomplete");
        AppDirectory.RootsQuery.Should().Contain("nodeType:(Space OR Store/Plugin)");
        AppDirectory.RootsQuery.Should().Contain(MeshQueryRequest.CompleteQualifier);
        AppDirectory.RootsQuery.Should().Contain("content.app:true");
    }

    [Theory]
    [InlineData("Edu/Courses")]
    [InlineData("A~B")]
    [InlineData("A~2FB")]
    [InlineData("A/~7E/B~")]
    [InlineData("~")]
    [InlineData("Plain")]
    public void AnAppId_RoundTripsThroughItsRowId(string appId)
    {
        var row = LauncherArrangementPaths.RowIdFor(appId);
        row.Should().NotContain("/", "a row id is one path segment");
        LauncherArrangementPaths.AppIdOfRow(row).Should().Be(appId);
    }

    [Fact]
    public void DistinctAppIds_NeverShareARow()
    {
        string[] ids = ["A/B", "A~B", "A~2FB", "A~7EB", "A~~B", "A/~B"];
        ids.Select(LauncherArrangementPaths.RowIdFor).Should().OnlyHaveUniqueItems();
    }

    // ── Home:AppSource ───────────────────────────────────────────────────────────────────────

    /// <summary>With an explicit <c>Records</c> the band's query is EXACTLY what it was.</summary>
    [Theory]
    [InlineData("Records")]
    [InlineData(" records ")]
    public void RecordsSource_KeepsTheBandUnchanged(string? configured)
    {
        HomeAppSource.IsDirectory(configured).Should().BeFalse();
        var band = UserActivityLayoutAreas.BuildAppsBand("alice", null, fromDirectory: HomeAppSource.IsDirectory(configured));
        band.HiddenQuery.Should().Be("path:alice/_App scope:children nodeType:InstalledApp sort:Name-asc");
        band.ScopeTabs![0].Query.Should().Be((string?)band.HiddenQuery);
    }

    /// <summary>The directory is the DEFAULT: absent, empty, Directory and an unknown value all
    /// select it — only an explicit Records keeps the legacy band (MeshWeaver#6448: the
    /// record-driven fleet renders no Home__AppSource, so the image default is what it runs).</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Directory")]
    [InlineData(" directory ")]
    [InlineData("bogus")]
    public void DirectoryIsTheDefault(string? configured)
        => HomeAppSource.IsDirectory(configured).Should().BeTrue();

    [Fact]
    public void DirectorySource_ReadsTheVirtualNamespace_WithoutTheHiddenApps()
    {
        var band = UserActivityLayoutAreas.BuildAppsBand("alice", null, fromDirectory: true);
        band.HiddenQuery.Should().Be("path:alice/_Apps scope:children nodeType:InstalledApp -content.hidden:true sort:Name-asc");
        band.ScopeTabs![0].Query.Should().Be((string?)band.HiddenQuery);
        band.ScopeTabs[0].Sortable.Should().BeTrue("drag and drop stays on: the view routes it to the arrangement");
    }

    /// <summary>The directory band offers a third scope — the apps the viewer hid — so a hidden
    /// tile is always reachable to be shown again; the Records band has no such scope.</summary>
    [Fact]
    public void DirectorySource_OffersTheHiddenScope_RecordsDoesNot()
    {
        var band = UserActivityLayoutAreas.BuildAppsBand("alice", null, fromDirectory: true);
        band.ScopeTabs.Should().HaveCount(2, "apps, hidden — spaces have their own band below");
        var hidden = band.ScopeTabs![1];
        hidden.Label.Should().Be("Hidden");
        hidden.Query.Should().Be("path:alice/_Apps scope:children nodeType:InstalledApp content.hidden:true sort:Name-asc");
        hidden.Sortable.Should().BeFalse("a hidden tile has no place on the grid to drag to");
        hidden.NavigateToMainNode.Should().BeTrue("a hidden app still opens");

        UserActivityLayoutAreas.BuildAppsBand("alice", null, fromDirectory: false)
            .ScopeTabs.Should().HaveCount(1, "the legacy records band offers no Hidden filter");
        UserActivityLayoutAreas.BuildAppsBand("alice", "de", fromDirectory: true)
            .ScopeTabs![1].Label.Should().Be("Ausgeblendet");
    }

    // ── Hide ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AnArrangementWithoutTheFlag_HidesNothing()
    {
        var arrangement = JsonSerializer.Deserialize<LauncherArrangement>(
            """{"entries":{"Crm":{"group":"Mine","order":2,"customGroup":true}}}""", Options)!;
        arrangement.For("Crm")!.Hidden.Should().BeFalse("an arrangement written before the flag existed shows every tile");
        arrangement.IsHidden("Crm").Should().BeFalse();
        arrangement.IsHidden("NeverPlaced").Should().BeFalse();
    }

    [Fact]
    public void Hiding_KeepsThePlacement_AndShowingPutsTheTileBack()
    {
        var placed = new LauncherArrangement().Place("Crm", "Mine", 4);
        var hidden = placed.SetHidden("Crm", true);
        hidden.IsHidden("Crm").Should().BeTrue();
        hidden.For("Crm").Should().Be(new LauncherEntry { Group = "Mine", Order = 4, CustomGroup = true, Hidden = true });

        var shown = hidden.SetHidden("Crm", false);
        shown.For("Crm").Should().Be(placed.For("Crm"), "showing again restores exactly the placement it had");
    }

    [Fact]
    public void HidingAnUnplacedApp_CarriesOnlyTheFlag()
    {
        var hidden = new LauncherArrangement().SetHidden("chess", true);
        hidden.IsHidden("Chess").Should().BeTrue("app ids are case-insensitive, like every placement");
        hidden.For("Chess").Should().Be(new LauncherEntry { Hidden = true },
            "no group (the category still applies), no order, no custom-group claim");
    }

    [Fact]
    public void MovingAHiddenTile_KeepsItHidden()
    {
        var moved = new LauncherArrangement().SetHidden("Crm", true).Place("Crm", "Elsewhere", 1);
        moved.For("Crm").Should().Be(new LauncherEntry { Group = "Elsewhere", Order = 1, CustomGroup = true, Hidden = true });
    }

    [Fact]
    public void Rows_CarryTheHiddenFlag_AndTheQueriesSplitOnIt()
    {
        var entries = ImmutableList.Create(
            new AppDirectoryEntry("Crm", "CRM", "c.svg", null, "Business", "Crm"),
            new AppDirectoryEntry("Chess", "Chess", "k.svg", null, "Games", "Chess"));
        var rows = AppDirectoryQueryProvider.Rows("alice", entries,
            new LauncherArrangement().Place("Crm", "Mine", 2).SetHidden("Crm", true), Options);
        var crm = rows[0].ContentAs<App>(Options)!;
        crm.Hidden.Should().BeTrue();
        crm.Group.Should().Be("Mine", "a hidden tile keeps its place for when it is shown again");
        rows[1].ContentAs<App>(Options)!.Hidden.Should().BeFalse();
        AppDirectoryQueryProvider.Rows("alice", entries, null, Options)
            .Should().OnlyContain(r => !r.ContentAs<App>(Options)!.Hidden, "no arrangement hides nothing");

        // The two band queries, evaluated by the predicate the provider applies.
        var parser = new QueryParser();
        var evaluator = new MeshWeaver.Hosting.Persistence.Query.QueryEvaluator();
        var shown = parser.Parse(UserActivityLayoutAreas.AppsQuery("alice", fromDirectory: true));
        var hiddenOnly = parser.Parse(UserActivityLayoutAreas.HiddenAppsQuery("alice"));
        rows.Where(r => evaluator.Matches(r, shown)).Select(r => r.Id).Should().Equal("Chess");
        rows.Where(r => evaluator.Matches(r, hiddenOnly)).Select(r => r.Id).Should().Equal("Crm");
    }

    [Fact]
    public void SetHidden_RefusesAPathThatIsNoDirectoryRow()
    {
        Exception? error = null;
        using var _ = LauncherArrangementPaths.SetHidden(null!, "alice/_App/Crm", true, Options)
            .Subscribe(_ => { }, e => error = e);
        error.Should().BeOfType<ArgumentException>().Which.Message.Should().Contain("not an app directory row");
    }

    [Fact]
    public void TheProvider_AnswersOnlyTheDirectoryNamespace()
    {
        var parser = new QueryParser();
        AppDirectoryQueryProvider.Target([parser.Parse("path:alice/_Apps scope:children nodeType:InstalledApp")])!
            .Value.Owner.Should().Be("alice");
        AppDirectoryQueryProvider.Target([parser.Parse("namespace:bob/_Apps")])!.Value.Owner.Should().Be("bob");
        AppDirectoryQueryProvider.Target([parser.Parse("path:alice/_App scope:children")]).Should().BeNull();
        AppDirectoryQueryProvider.Target([parser.Parse("path:alice/_Apps")]).Should().BeNull("the namespace node itself is nothing");
        AppDirectoryQueryProvider.Target([parser.Parse("namespace:x/_Apps/deeper")]).Should().BeNull();
    }

    private sealed record FakePluginContent(bool App, string EntryPoint);
}

/// <summary>
/// The app directory on a real mesh with REAL access control (<c>ConfigureMeshBase</c>, no public
/// admin): the visibility matrix (app flag × grant × global admin), a revoke re-emitting on the same
/// live subscription, the arrangement seeded once from the legacy records, and the virtual rows served
/// to the owner only.
/// </summary>
public class AppDirectoryTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Granted = "dir-granted";
    private const string Ungranted = "dir-ungranted";
    private const string Admin = "dir-admin";
    private const string Revoked = "dir-revoked";
    private const string Seeded = "dir-seeded";
    private const string Named = "dir-named";

    /// <summary>A package root's content as a package carries it: its OWN typed record (the Store's
    /// <c>PluginContent</c> in production), with <c>app</c> and <c>entryPoint</c>.</summary>
    public sealed record TestPackageContent
    {
        /// <summary>Whether the package is an app.</summary>
        public bool App { get; init; }
        /// <summary>Where the app opens.</summary>
        public string? EntryPoint { get; init; }
        /// <summary>The host app the package is a section of, when it is one.</summary>
        public string? HostedIn { get; init; }
    }


    // A package-uninstall request as the platform writes it.
    private static MeshNode UninstallRequest(string package, string status) =>
        new($"20261013-{package}", PackageUninstallRequest.Namespace)
        {
            NodeType = PackageUninstallRequest.NodeType,
            State = MeshNodeState.Active,
            Content = new PackageUninstallRequest { Package = package, Status = status },
        };

    // The install record the platform's installer writes for an installed package.
    private static MeshNode InstallRecord(string id) => new(id, AppDirectory.InstallRecordsPartition)
    {
        NodeType = "Package",
        Name = id,
        State = MeshNodeState.Active,
    };

    // A package root as a mirror may index it: a Space whose typed content says app.
    private static MeshNode AppRootNode(string id, bool app, string? hostedIn = null) => new(id)
    {
        NodeType = "Space",
        Name = id,
        Category = "Business",
        State = MeshNodeState.Active,
        Content = new TestPackageContent { App = app, EntryPoint = $"{id}/Home", HostedIn = hostedIn },
    };

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder)
            .ConfigureHub(config => config
                .WithType<TestPackageContent>(nameof(TestPackageContent))
                // The uninstall request's content type, as the PluginCatalog registers it in production —
                // without it the request nodes read as untyped content (the untyped-content CI gate).
                .WithType<PackageUninstallRequest>(nameof(PackageUninstallRequest)))
            .AddMeshNodes(
            AppRootNode("DirApp", app: true),
            InstallRecord("DirApp"),
            InstallRecord("DirNotAnApp"),
            InstallRecord("DirEntryOnly"),
            // Uninstalled with its data retained (phase 1): root and app flag left, no record.
            AppRootNode("DirUninstalled", app: true),
            AssignmentNodeFactory.UserRole(Granted, "Viewer", "DirUninstalled"),
            // A section of another app: installed and readable, still no tile.
            AppRootNode("DirHosted", app: true, hostedIn: "Developer/Home"),
            InstallRecord("DirHosted"),
            AssignmentNodeFactory.UserRole(Granted, "Viewer", "DirHosted"),
            // Provisioned by a git import (no record), then uninstalled: the sync source stays.
            AppRootNode("DirRetired", app: true),
            MeshNode.FromPath("DirRetired/_GitSync") with { NodeType = "GitHubSyncConfig", State = MeshNodeState.Active },
            UninstallRequest("DirRetired", PackageUninstallStatus.AwaitingConfirmation),
            AssignmentNodeFactory.UserRole(Granted, "Viewer", "DirRetired"),
            // Provisioned by a git import, and its uninstall was REFUSED: still installed, still a tile.
            AppRootNode("DirRefused", app: true),
            MeshNode.FromPath("DirRefused/_GitSync") with { NodeType = "GitHubSyncConfig", State = MeshNodeState.Active },
            UninstallRequest("DirRefused", PackageUninstallStatus.Failed),
            AssignmentNodeFactory.UserRole(Granted, "Viewer", "DirRefused"),
            // Provisioned by a git import, its uninstall still in phase 1: installed until it moves on.
            AppRootNode("DirMoving", app: true),
            MeshNode.FromPath("DirMoving/_GitSync") with { NodeType = "GitHubSyncConfig", State = MeshNodeState.Active },
            UninstallRequest("DirMoving", PackageUninstallStatus.Uninstalling),
            // A person with a display name: their Settings tile carries it.
            new MeshNode(Named) { NodeType = "User", Name = "Max Muster", State = MeshNodeState.Active },
            AppRootNode("DirNotAnApp", app: false),
            // Readable ONLY at its entry point: the probe must be the entry point, not the root.
            AppRootNode("DirEntryOnly", app: true),
            AssignmentNodeFactory.UserRole(Granted, "Viewer", "DirEntryOnly/Home"),
            // Granted reads both packages' entry points; only the app flag tells them apart.
            AssignmentNodeFactory.UserRole(Granted, "Viewer", "DirApp"),
            AssignmentNodeFactory.UserRole(Granted, "Viewer", "DirNotAnApp"),
            // The admin is a PLATFORM admin — no data grant on the app.
            AssignmentNodeFactory.UserRole(Admin, "Admin", AdminAppNodeType.Path));

    private AppDirectory Directory => Mesh.ServiceProvider.GetRequiredService<AppDirectory>();

    private async Task<ImmutableList<AppDirectoryEntry>> Settled(
        IObservable<ImmutableList<AppDirectoryEntry>> stream, Func<ImmutableList<AppDirectoryEntry>, bool> until)
        => await stream.Where(until).FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    [Theory(Timeout = 60000)]
    [InlineData(Granted, new[] { "Settings", "Inbox", "DirApp", "DirEntryOnly", "DirRefused" })]
    [InlineData(Ungranted, new[] { "Settings", "Inbox" })]
    [InlineData(Admin, new[] { "Settings", "Inbox", "Admin" })]
    public async Task Visibility_IsAppFlagAndReadOnTheEntryPoint_PlusBuiltIns(string viewer, string[] expected)
    {
        var ct = TestContext.Current.CancellationToken;
        // Wait until the shared roots query has seen every seeded package, then read the FIRST
        // computation over it — never a count that a transient partial list could satisfy.
        await Directory.Roots()
            .Where(roots => roots.Any(r => r.Path == "DirApp") && roots.Any(r => r.Path == "DirEntryOnly")
                            && roots.Any(r => r.Path == "DirRefused"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        // …and the install evidence has seen every seeded record, sync source and request.
        await Directory.Installed()
            .Where(e => e.Records.Contains("DirEntryOnly") && e.Synced.Contains("DirRefused") && e.Uninstalled.Contains("DirRetired"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        var list = await Directory.Compute(viewer).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        list.Select(e => e.Id).Should().Equal(expected);
        list.Should().NotContain(e => e.Id == "DirNotAnApp", "a package without app:true is no tile, whatever the grant");
    }

    /// <summary>
    /// The installed filter on a real mesh: the granted viewer can READ the uninstalled, the hosted
    /// and the git-provisioned-then-uninstalled packages, and gets no tile for any of them — the
    /// tile follows the install evidence, not the leftover root.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task UninstalledAndHostedPackages_GetNoTile_ThoughTheViewerCanReadThem()
    {
        var ct = TestContext.Current.CancellationToken;
        await Directory.Roots()
            .Where(roots => new[] { "DirUninstalled", "DirHosted", "DirRetired" }.All(id => roots.Any(r => r.Path == id)))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        var installed = await Directory.Installed()
            .Where(e => e.Records.Contains("DirHosted") && e.Synced.Contains("DirRetired") && e.Synced.Contains("DirRefused")
                        && e.Uninstalled.Contains("DirRetired"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        installed.IsInstalled("DirUninstalled").Should().BeFalse();
        installed.IsInstalled("DirRetired").Should().BeFalse();
        installed.IsInstalled("DirRefused").Should().BeTrue("a refused uninstall removed nothing");

        var list = await Directory.Compute(Granted).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        list.Select(e => e.Id).Should().NotContain(["DirUninstalled", "DirHosted", "DirRetired"]);
        list.Select(e => e.Id).Should().Contain(["DirApp", "DirRefused"]);
    }

    /// <summary>
    /// the public instance, 2026-12-01: the install evidence is read as SYSTEM whoever
    /// subscribes, and with ONE query — no stream, and so no hub activation, per uninstall request.
    /// A signed-in viewer with no grant under <c>Admin/</c> (the ungranted one) still sees the
    /// git-provisioned package its request uninstalled as uninstalled. Negative control (measured
    /// against the per-node read this replaced): a live read entry was held per request, and this
    /// test is red on it. (On the public instance the same per-node read ran as the signed-in viewer and was
    /// refused with <c>UnauthorizedAccessException</c>; in this harness the viewer's context does not
    /// reach the old code's late per-node subscribe, so that half did not reproduce here. The test
    /// therefore executes the premise instead: the viewer's own read of a request IS refused, so the
    /// evidence it sees can only come from the System query.)
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task ASignedInViewer_ReadsTheUninstallRequestsAsSystem_WithOneQueryAndNoPerNodeRead()
    {
        var ct = TestContext.Current.CancellationToken;
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var viewer = new AccessContext { ObjectId = Ungranted, Name = Ungranted };

        var installed = await access.RunAs(viewer, () => Directory.Installed())
            .Where(e => e.Synced.Contains("DirRetired") && e.Synced.Contains("DirRefused") && e.Records.Contains("DirApp"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        installed.Uninstalled.Should().Contain("DirRetired", "the viewer's pass reads the request under Admin/ as System");
        installed.IsInstalled("DirRetired").Should().BeFalse();
        installed.IsInstalled("DirRefused").Should().BeTrue("a refused uninstall removed nothing");

        var cache = (MeshWeaver.Hosting.MeshNodeStreamCache)Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        foreach (var path in new[] { "DirRetired", "DirRefused" }.Select(p => $"{PackageUninstallRequest.Namespace}/20261013-{p}"))
            cache.IsReadStreamLive(path).Should().BeFalse($"no read entry (and no hub) is held for the request {path}");

        // The premise, executed: the same viewer reading a request node itself is REFUSED — so the
        // evidence above could only have come from a System read. (Last: it opens a read entry.)
        var refused = await access.RunAs(viewer, () => cache.GetStream($"{PackageUninstallRequest.Namespace}/20261013-DirRetired", Mesh.JsonSerializerOptions))
            .Select(_ => (Exception?)null)
            .Catch((Exception ex) => Observable.Return<Exception?>(ex))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        refused.Should().BeOfType<UnauthorizedAccessException>("the viewer has no grant under Admin/");
    }

    /// <summary>
    /// The status is read off the live query, so a request that moves past phase 1 AFTER the
    /// directory is subscribed re-emits the evidence — the query is not a snapshot of the status the
    /// request was created with.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task ARequestMovingPastPhaseOne_ReEmitsTheEvidence_FromTheQuery()
    {
        var ct = TestContext.Current.CancellationToken;
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var viewer = new AccessContext { ObjectId = Ungranted, Name = Ungranted };
        var evidence = new ReplaySubject<InstallEvidence>(1);
        using var subscription = access.RunAs(viewer, () => Directory.Installed()).Subscribe(evidence);

        var before = await evidence.Where(e => e.Synced.Contains("DirMoving"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        before.IsInstalled("DirMoving").Should().BeTrue("phase 1 has not completed yet");

        var path = $"{PackageUninstallRequest.Namespace}/20261013-DirMoving";
        await access.RunAsSystem(() => Mesh.GetWorkspace().GetMeshNodeStream(path)
                .Update(n => n with
                {
                    Content = new PackageUninstallRequest { Package = "DirMoving", Status = PackageUninstallStatus.AwaitingConfirmation },
                })
                .Take(1))
            .Timeout(TestTimeouts.Convergence).Await(ct);

        var after = await evidence.Where(e => e.Uninstalled.Contains("DirMoving"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        after.IsInstalled("DirMoving").Should().BeFalse("phase 1 completed: the tile goes");
    }

    [Fact(Timeout = 60000)]
    public async Task TheSettingsTile_BecomesTheViewersName_OnceTheirNodeIsRead()
    {
        _ = TestContext.Current.CancellationToken; // Settled waits on it
        var list = await Settled(Directory.Compute(Named),
            l => l.Count > 0 && l[0].Name == "Max Muster");
        list[0].Id.Should().Be(AppDirectory.SettingsId);
        list[0].LabelKey.Should().BeNull();
        list[0].Description.Should().NotBeNullOrWhiteSpace();
    }

    [Fact(Timeout = 60000)]
    public async Task AnAbsentOwner_KeepsThePlainSettingsTile()
    {
        var ct = TestContext.Current.CancellationToken;
        const string ghost = "dir-no-such-owner";
        var list = await Directory.Compute(ghost).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        list[0].Id.Should().Be(AppDirectory.SettingsId);
        list[0].LabelKey.Should().Be("common.settings");
    }

    [Fact(Timeout = 60000)]
    public async Task ARevoke_ReEmitsWithoutTheApp_OnTheSameSubscription()
    {
        var ct = TestContext.Current.CancellationToken;
        var mesh = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var seen = new ReplaySubject<ImmutableList<AppDirectoryEntry>>();
        using var subscription = Directory.Compute(Revoked).Subscribe(seen);

        await Settled(seen, l => l.Count == 2 && l.All(e => e.BuiltIn));

        var grant = AssignmentNodeFactory.UserRole(Revoked, "Viewer", "DirApp");
        await access.RunAsSystem(() => mesh.CreateNode(grant)).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        await Settled(seen, l => l.Any(e => e.Id == "DirApp"));

        await access.RunAsSystem(() => mesh.DeleteNode(grant.Path)).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        var after = await Settled(seen.SkipWhile(l => l.All(e => e.Id != "DirApp")), l => l.All(e => e.Id != "DirApp"));
        after.Select(e => e.Id).Should().Equal("Settings", "Inbox");
    }

    [Fact(Timeout = 60000)]
    public async Task TheDirectoryRows_AreServedToTheOwner_AndSeedTheArrangementOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var mesh = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        await CreateUserAsync(Seeded, ct);
        // The owner's self-grant is written after the user exists: wait for it through the _Access
        // LISTING (never a point read of a path that may not exist yet).
        await mesh.Query<MeshNode>(MeshQueryRequest.FromQuery($"namespace:{Seeded}/_Access nodeType:AccessAssignment"))
            .Scan(0, (seen, change) => seen + change.Items.Count(n => n.Id == $"{Seeded}_Access"))
            .Where(seen => seen > 0)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        // A legacy record the viewer arranged.
        await access.RunAsSystem(() => mesh.CreateNode(new MeshNode("Inbox", $"{Seeded}/{AppNodeType.UserNamespace}")
        {
            NodeType = AppNodeType.NodeType,
            Name = "Inbox",
            State = MeshNodeState.Active,
            Content = new App { OpenPath = $"{Seeded}/Inbox", Group = "Mine", Order = 7 },
        })).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        var query = UserActivityLayoutAreas.AppsQuery(Seeded, fromDirectory: true);
        var owner = new AccessContext { ObjectId = Seeded, Name = Seeded };

        // The owner sees the built-ins as rows, the Inbox carrying the seeded arrangement.
        var rows = await Live(access.RunAs(owner, () => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(query))))
            .Where(items => items.Any(r => r.Id == "Inbox" && r.ContentAs<App>(Mesh.JsonSerializerOptions)?.Group == "Mine"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        rows.Select(r => r.Id).Should().Contain(["Settings", "Inbox"]);
        rows.Single(r => r.Id == "Inbox").ContentAs<App>(Mesh.JsonSerializerOptions)!.Order.Should().Be(7);

        var arrangementPath = LauncherArrangementPaths.PathFor(Seeded);
        var arrangement = await Mesh.GetWorkspace().GetMeshNodeStream(arrangementPath)
            .Where(n => n is not null).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        arrangement!.NodeType.Should().Be(LauncherArrangementPaths.NodeType);
        arrangement.ContentAs<LauncherArrangement>(Mesh.JsonSerializerOptions)!.For("Inbox")!.Group.Should().Be("Mine");

        // Written ONCE: the seed succeeded, so this process never attempts it again for the viewer —
        // a second render reads the node and writes nothing.
        var source = Mesh.ServiceProvider.GetRequiredService<LauncherArrangementSource>();
        source.IsSeeded(Seeded).Should().BeTrue();
        var seededVersion = arrangement.Version;
        await Live(access.RunAs(owner, () => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(query))))
            .Where(items => items.Any(r => r.Id == "Inbox"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        (await Mesh.GetWorkspace().GetMeshNodeStream(arrangementPath).Where(n => n is not null)
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct))!
            .Version.Should().Be(seededVersion, "a second render does not write the arrangement again");

        // A rearrangement goes to the arrangement node, never to the virtual row.
        var cache = Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        await access.RunAs(owner, () => LauncherArrangementPaths.Place(
                cache, $"{Seeded}/_Apps/Inbox", "Elsewhere", 2, Mesh.JsonSerializerOptions))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        await Live(access.RunAs(owner, () => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(query))))
            .Where(items => items.Any(r => r.Id == "Inbox" && r.ContentAs<App>(Mesh.JsonSerializerOptions)?.Group == "Elsewhere"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        // The FULL predicate applies, like on any stored namespace: a content filter narrows the rows.
        var narrowed = await Live(access.RunAs(owner, () => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(
                $"namespace:{Seeded}/_Apps content.group:Elsewhere"))))
            .Where(items => items.Count > 0)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        narrowed.Select(r => r.Id).Should().Equal("Inbox");

        // Someone else asking for the owner's directory gets nothing.
        var intruder = new AccessContext { ObjectId = Ungranted, Name = Ungranted };
        var foreign = await access.RunAs(intruder, () => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(query)))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        foreign.Items.Should().BeEmpty("a viewer's directory is served to that viewer only");
    }

    /// <summary>
    /// Hide and show again, end to end: the flag is written onto the OWNER's arrangement node, the
    /// apps scope drops the tile and the Hidden scope lists it, the placement survives, and the
    /// viewer's ACCESS is untouched throughout — the directory (which is the access check) still
    /// lists the app while it is hidden.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task HidingATile_MovesItToTheHiddenScope_AndShowingBringsItBack_WithoutTouchingAccess()
    {
        var ct = TestContext.Current.CancellationToken;
        const string hider = "dir-hider";
        var mesh = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        var cache = Mesh.ServiceProvider.GetRequiredService<IMeshNodeStreamCache>();
        var options = Mesh.JsonSerializerOptions;
        await CreateUserAsync(hider, ct);
        await access.RunAsSystem(() => mesh.CreateNode(AssignmentNodeFactory.UserRole(hider, "Viewer", "DirApp")))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        var owner = new AccessContext { ObjectId = hider, Name = hider };
        IObservable<List<MeshNode>> Rows(string query) =>
            Live(access.RunAs(owner, () => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(query))));
        var shownQuery = UserActivityLayoutAreas.AppsQuery(hider, fromDirectory: true);
        var hiddenQuery = UserActivityLayoutAreas.HiddenAppsQuery(hider);
        var row = $"{hider}/_Apps/DirApp";

        // Visible, and seeded (the rows wait for the arrangement node).
        await Rows(shownQuery).Where(items => items.Any(r => r.Path == row))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        await access.RunAs(owner, () => LauncherArrangementPaths.Place(cache, row, "Mine", 3, options))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        // Hide.
        await access.RunAs(owner, () => LauncherArrangementPaths.SetHidden(cache, row, true, options))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        await Rows(shownQuery).Where(items => items.Count > 0 && items.All(r => r.Path != row))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        var hiddenRows = await Rows(hiddenQuery).Where(items => items.Any(r => r.Path == row))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        hiddenRows.Select(r => r.Path).Should().Equal(row);
        var arrangement = await Mesh.GetWorkspace().GetMeshNodeStream(LauncherArrangementPaths.PathFor(hider))
            .Select(n => n?.ContentAs<LauncherArrangement>(options))
            .Where(a => a?.IsHidden("DirApp") == true)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        arrangement!.For("DirApp")!.Group.Should().Be("Mine", "hiding keeps the placement");

        // Access is untouched: the directory (the access check itself) still lists the app.
        (await Directory.Compute(hider).Where(l => l.Any(e => e.Id == "DirApp"))
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct))
            .Should().Contain(e => e.Id == "DirApp");

        // Show again: back in the apps scope, in its old group, gone from the Hidden scope.
        await access.RunAs(owner, () => LauncherArrangementPaths.SetHidden(cache, row, false, options))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        var back = await Rows(shownQuery).Where(items => items.Any(r => r.Path == row))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        back.Single(r => r.Path == row).ContentAs<App>(options)!.Group.Should().Be("Mine");
        await Rows(hiddenQuery).Where(items => items.All(r => r.Path != row))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
    }

    /// <summary>
    /// The System channel (a process-wide synced query, whose real caller is checked only
    /// downstream) is served SIDE-EFFECT FREE: it gets the rows but never seeds the owner's
    /// arrangement — a foreign viewer must not be able to write into someone's home through it.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task TheSystemChannel_ServesRows_ButNeverWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        const string target = "dir-system-target";
        var mesh = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var access = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        await CreateUserAsync(target, ct);

        var rows = await Live(access.RunAsSystem(() => mesh.Query<MeshNode>(
                MeshQueryRequest.FromQuery(UserActivityLayoutAreas.AppsQuery(target, fromDirectory: true)))))
            .Where(items => items.Any(r => r.Id == AppDirectory.SettingsId))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        rows.Should().NotBeEmpty();

        var source = Mesh.ServiceProvider.GetRequiredService<LauncherArrangementSource>();
        source.IsSeeded(target).Should().BeFalse("the System channel never seeds");
        var settings = await access.RunAsSystem(() => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery(
                LauncherArrangementSource.ArrangementQuery(target))))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        settings.Items.Should().BeEmpty("no arrangement was written for the target");
    }

    /// <summary>The live row set of a query — its Initial folded with every later delta.</summary>
    private static IObservable<List<MeshNode>> Live(IObservable<QueryResultChange<MeshNode>> changes)
        => LauncherArrangementSource.Fold(changes).Select(rows => rows.Values.ToList());

    private async Task CreateUserAsync(string path, CancellationToken ct)
    {
        var mesh = Mesh.ServiceProvider.GetRequiredService<IMeshService>();
        var access = Mesh.ServiceProvider.GetService<AccessService>();
        await access.RunAsSystem(() => mesh.CreateNode(MeshNode.FromPath(path) with
        {
            NodeType = UserNodeType.NodeType,
            Name = path,
            State = MeshNodeState.Active,
            Content = new User { FullName = path },
        })).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
    }
}

/// <summary>
/// Declared apps on a real mesh (<see cref="DeclaredApp"/>, Doc/Architecture/AppsHome → "Declared
/// apps"): a module's declaration is a tile for every viewer who can read its probe, a probe-less
/// one (the viewer's own surface) for everyone, and both arrive with no app root, no install record
/// and no per-user record — the device mesh's Documentation and Threads tiles.
/// </summary>
public class DeclaredAppDirectoryTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Reader = "decl-reader";
    private const string Stranger = "decl-stranger";

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => ConfigureMeshBase(builder)
            .AddMeshNodes(
                new MeshNode("DeclDocs") { NodeType = "Markdown", Name = "Docs", State = MeshNodeState.Active },
                AssignmentNodeFactory.UserRole(Reader, "Viewer", "DeclDocs"))
            .AddDeclaredApp(new DeclaredApp("DeclDocs", "Documentation", "doc.svg", "DeclDocs") { ProbePath = "DeclDocs", LauncherGroup = "" })
            .AddDeclaredApp(new DeclaredApp("DeclThreads", "Threads", "ai.svg", "{user}/Chat") { LauncherGroup = "" });

    private AppDirectory Directory => Mesh.ServiceProvider.GetRequiredService<AppDirectory>();

    [Theory(Timeout = 60000)]
    [InlineData(Reader, new[] { "Settings", "Inbox", "DeclDocs", "DeclThreads" })]
    [InlineData(Stranger, new[] { "Settings", "Inbox", "DeclThreads" })]
    public async Task ADeclaredApp_IsATile_ForEveryViewerWhoCanReadItsProbe(string viewer, string[] expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var list = await Directory.Compute(viewer).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        list.Select(e => e.Id).Should().Equal(expected);
        list.Single(e => e.Id == "DeclThreads").OpenPath.Should().Be($"{viewer}/Chat");
    }

    /// <summary>
    /// A live module replacement reaches a launcher that is ALREADY OPEN: the subscription stays held
    /// across the swap, the declarations are re-read on the module-version signal, and the visibility
    /// checks are switched to the fresh ones — a new target shows, and a new probe the viewer cannot
    /// read removes the tile, without anyone re-subscribing.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task AnOpenLauncher_FollowsALiveModuleReplacement_OfADeclaration()
    {
        var ct = TestContext.Current.CancellationToken;
        var swaps = new Subject<long>();
        var current = ImmutableList.Create(new DeclaredApp("Swapped", "Swapped", "s.svg", "DeclDocs") { ProbePath = "DeclDocs" });
        var directory = new AppDirectory(Mesh, swaps, () => current);
        var seen = new ReplaySubject<ImmutableList<AppDirectoryEntry>>();
        using var subscription = directory.Compute(Reader).Subscribe(seen);

        await seen.Where(l => l.Any(e => e.Id == "Swapped" && e.OpenPath == "DeclDocs"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        // Generation 2: the same declaration opens elsewhere.
        current = [new DeclaredApp("Swapped", "Swapped v2", "s.svg", "DeclDocs/Reference") { ProbePath = "DeclDocs" }];
        swaps.OnNext(2);
        await seen.Where(l => l.Any(e => e.Id == "Swapped" && e.OpenPath == "DeclDocs/Reference" && e.Name == "Swapped v2"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);

        // Generation 3: its probe moves to a node the reader cannot read — the tile leaves.
        current = [new DeclaredApp("Swapped", "Swapped v3", "s.svg", "DeclSecret") { ProbePath = "DeclSecret" }];
        swaps.OnNext(3);
        await seen.SkipWhile(l => l.All(e => e.Id != "Swapped" || e.Name != "Swapped v2"))
            .Where(l => l.All(e => e.Id != "Swapped"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
    }

    /// <summary>
    /// A swap that lands WHILE the initial declarations are being read is not lost: the module-version
    /// signal is a non-replaying subject, so the directory subscribes to it BEFORE the initial read
    /// and re-reads after a signal that arrived mid-read — the last list it emits is generation 2.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task ASwapDuringTheInitialRead_IsNotLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var swaps = new Subject<long>();
        var generation1 = ImmutableList.Create(new DeclaredApp("Raced", "gen 1", "r.svg", "DeclDocs"));
        var generation2 = ImmutableList.Create(new DeclaredApp("Raced", "gen 2", "r.svg", "DeclDocs/Reference"));
        var current = generation1;
        var reads = 0;
        var directory = new AppDirectory(Mesh, swaps, () =>
        {
            var snapshot = current;
            if (Interlocked.Increment(ref reads) == 1)
            {
                // The module is replaced while the FIRST read is in flight.
                current = generation2;
                swaps.OnNext(2);
            }
            return snapshot;
        });

        var seen = new ReplaySubject<ImmutableList<DeclaredApp>>();
        using var subscription = directory.Declarations().Subscribe(seen);
        var last = await seen.Where(l => l.Single().Name == "gen 2")
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        last.Single().OpenPath.Should().Be("DeclDocs/Reference");
        reads.Should().Be(2, "the mid-read signal makes exactly one more read, serialized after the first");
    }

    /// <summary>
    /// First registration wins BEFORE the probe: a first declaration the viewer cannot read is not
    /// replaced by a later declaration of the same id that they can.
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task ADuplicateId_KeepsTheFirstRegistration_EvenWhenOnlyTheSecondIsReadable()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = new AppDirectory(Mesh, Observable.Never<long>(), () =>
        [
            new DeclaredApp("Twin", "Twin (gated)", "t.svg", "DeclDocs") { ProbePath = "DeclDocs" },
            new DeclaredApp("Twin", "Twin (open)", "t.svg", "{user}/Twin"),
        ]);

        var stranger = await directory.Compute(Stranger).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        stranger.Select(e => e.Id).Should().NotContain("Twin", "the first registration is gated for the stranger");

        var reader = await directory.Compute(Reader).Where(l => l.Any(e => e.Id == "Twin"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        reader.Single(e => e.Id == "Twin").Name.Should().Be("Twin (gated)");
    }
}
