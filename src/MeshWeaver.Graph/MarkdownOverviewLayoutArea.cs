using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Application.Styles;
using MeshWeaver.Data;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Logging;
using MeshWeaver.Messaging;

namespace MeshWeaver.Graph;

/// <summary>
/// Overview (read-only) layout area for Markdown nodes.
/// Renders a CollaborativeMarkdownControl for the content with annotation support.
/// Uses the standard MeshNodeLayoutAreas action menu and children patterns.
/// </summary>
public static class MarkdownOverviewLayoutArea
{
    /// <summary>
    /// Renders the read-only Overview layout area for a Markdown node, including the
    /// collaborative markdown body, children, approvals, and inline comments.
    /// </summary>
    /// <param name="host">The layout area host rendering the area.</param>
    /// <param name="_">The rendering context for the area.</param>
    /// <returns>An observable stream of the view for the Overview layout area.</returns>
    public static IObservable<UiControl?> Overview(LayoutAreaHost host, RenderingContext _)
    {
        var hubPath = host.Hub.Address.ToString();
        var permissionsStream = host.Hub.GetEffectivePermissions(hubPath);

        // A full-page render shows the node header; an @@ embed carries ?showHeader=false
        // (re-attached client-side from the data-show-header the renderer emits) — suppress the
        // header, comments and side menu. Hidden only when showHeader is explicitly "false".
        var hideHeader = MeshNodeLayoutAreas.IsEmbedded(host);

        // A module that OWNS this page may supply its own menu (a course lists the WHOLE course, not
        // the branch you are in). An @@ embed never gets a side menu, so its providers are not even
        // asked — no query is opened for a page that cannot show the result.
        // Failing that, the nearest page above that supplies an index, then core's default: the tree
        // under the page's index root (ObserveIndex).
        var indexStream = hideHeader
            ? Observable.Return(PageIndex.None)
            : ObserveIndex(host);

        // The node's PARTITION ROOT, for the header icon's package-mark inheritance (#2075 item 2).
        // Starts null and never gates: a page that inherits nothing renders exactly as before.
        var partitionRootStream = host.Workspace.ObservePartitionRoot(host.Hub.Address.Path);

        // The server-rendered body for remote clients (CollaborativeMarkdownControl.Html). A full Markdig
        // parse is CPU work, so it runs on a pooled leaf OFF the hub's scheduler and only when the
        // (path, text) pair actually changed — a permissions/navigation/root emission re-uses the last
        // render instead of re-parsing unchanged markdown inside the combine selector below.
        var pool = host.Hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.Layout)
                   ?? IoPool.Unbounded;
        var renderedStream = host.Workspace.GetMeshNodeStream()
            .Select(n => (Path: n?.Path ?? hubPath, Text: ReadMarkdownContent(n).Text))
            .DistinctUntilChanged()
            .Select(t => string.IsNullOrWhiteSpace(t.Text)
                ? Observable.Return<string?>(null)
                // atomic-blocking-leaf: one Markdig render of text already in memory; no IO, no step boundary
                : pool.InvokeBlocking(_ => (string?)MarkdownViewLogic.Render(t.Text, t.Path, t.Path).Html))
            .Switch();

        return host.Workspace.GetMeshNodeStream()
            .CombineLatest(permissionsStream, indexStream,
                partitionRootStream, renderedStream,
                (node, perms, index, partitionRoot, renderedHtml) =>
            {
                var canComment = perms.HasFlag(Permission.Comment) || perms.HasFlag(Permission.Update);
                var canEdit = perms.HasFlag(Permission.Update);
                var content = (UiControl)BuildOverview(host, node, canComment, canEdit, hideHeader, partitionRoot, renderedHtml);

                // A markdown page in a tree gets the tree's index beside it. Skipped for @@ embeds
                // and when there is nothing to index (no sub-nodes, no siblings). A module's own
                // index wins over the default; the default keeps docs and spaces looking the same
                // on their root page and gives every sub-page the index it used to lose.
                return (UiControl?)(index.HasRail ? BuildWithIndex(host, content, index) : content);
            });
    }

    // Sub-nodes for the side menu, ordered by the node's declared Order (nulls last, per the
    // MeshNode.Order contract) then by name — mirroring the graph navigator and every other child
    // list in the codebase. Every level of DefaultNodeNavigation orders with this. internal for
    // unit testing (InternalsVisibleTo MeshWeaver.Graph.Test).
    internal static List<MeshNode> OrderSubNodes(IEnumerable<MeshNode> children) =>
        children
            .OrderBy(c => c.Order ?? int.MaxValue)
            .ThenBy(c => c.Name ?? c.Id, System.StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Area id of the collapsible left-hand navigation, so consumers and tests can address the menu
    /// without walking anonymous auto-named slots.
    /// </summary>
    public const string NavigationArea = "Navigation";

    /// <summary>
    /// The glyph that used to mark where the reader stands. The rail marks position on the LINK now
    /// (<see cref="NavLinkControl.IsActive"/> — accent bar, background and weight, none of them
    /// colour-only), because prepending a glyph meant rendering that line as bare text, which took
    /// it out of the tree: no icon, no indentation, and visibly detached from the group it belongs
    /// to. Kept as a published constant — consumers pin their own marker against it — and still the
    /// right glyph for any rail that needs a textual one.
    /// </summary>
    public const string CurrentMarker = "▸";

    /// <summary>
    /// Area id of the STANDALONE supplied-navigation menu, registered on every node
    /// (<c>MeshNodeLayoutAreas.AddDefaultLayoutAreas</c>). A page whose layout is NOT the markdown
    /// Overview — a plugin's own lesson area, say — embeds this by name
    /// (<c>new LayoutAreaControl(address, new LayoutAreaReference(SuppliedNavArea))</c>) to get the
    /// SAME whole-course left menu the markdown pages get. Renders null when no provider claims
    /// the page, so embedding it on a non-course page costs an empty area, never an error box.
    /// </summary>
    public const string SuppliedNavArea = "NodeNavigation";

    /// <summary>
    /// The standalone supplied-navigation menu — the nav rail of
    /// <see cref="BuildWithSubNodeNav"/> without the content pane, for layouts that compose their
    /// own page around it. Null (nothing) when no <see cref="INodeNavigationProvider"/> claims the
    /// page: unlike the Overview there is no default-child-list fallback here, because the layouts
    /// that embed this render their own content and only want the course index.
    /// </summary>
    /// <remarks>With <see cref="PageParameter"/> it is the index of ANOTHER page, one whose own type
    /// supplies none: the providers are asked for that page, and when they decline it the menu is
    /// core's default index of that page — its rail shows this area and nothing else.</remarks>
    [System.ComponentModel.Browsable(false)]
    public static IObservable<UiControl?> SuppliedNavigationMenu(LayoutAreaHost host, RenderingContext _)
    {
        var own = host.Hub.Address.ToString();
        var asked = host.Reference.HasParameter(PageParameter)
            ? host.Reference.GetParameterValue(PageParameter)?.Trim('/') : null;
        if (string.IsNullOrEmpty(asked) || string.Equals(asked, own, StringComparison.Ordinal))
            return (SuppliedNavigation(host, own)?.StartWithInline((NodeNavigation?)null)
                    ?? Observable.Return<NodeNavigation?>(null))
                .Select(supplied => Menu(supplied, own, true));
        return (SuppliedNavigation(host, asked) ?? Observable.Return<NodeNavigation?>(null))
            .Select(supplied => supplied is { Entries.Count: > 0 } ? supplied : null)
            // A provider that stays silent counts as declining; its late answer still lands.
            .DegradeIfNoFirstEmission(null,
                failure => host.Hub.ServiceProvider.GetService<ILoggerFactory>()
                    ?.CreateLogger("MeshWeaver.Graph.NodeNavigation")
                    .LogWarning("No index for {Path} yet — showing the default one. {Reason}", asked, failure.Message),
                host.Hub, own, $"the index of {asked}")
            // Declining again is no news: the default index keeps its one subscription.
            .DistinctUntilChanged()
            .Select(supplied => supplied is { Entries.Count: > 0 }
                ? Observable.Return<NodeNavigation?>(supplied)
                : DefaultNodeNavigation.Observe(host, asked))
            .Switch()
            // Non-collapsible, as every index rail: the splitter pane owns resize and collapse.
            .Select(navigation => Menu(navigation, asked, false));

        static UiControl? Menu(NodeNavigation? navigation, string page, bool collapsible)
            => navigation is { Entries.Count: > 0 }
                ? SuppliedNavigationRail.Render(SuppliedNavigationRail.Plan(navigation, page), 240, collapsible,
                    DefaultNodeNavigation.IndexRoot(page))
                : null;
    }

    /// <summary>The parameter of <see cref="SuppliedNavArea"/> that names the page to index.</summary>
    public const string PageParameter = "page";

    /// <summary>The <see cref="SuppliedNavArea"/> reference for <paramref name="page"/>'s index,
    /// carrying the page's own "Load more" and sort choices for a default index. Pure.</summary>
    /// <param name="page">The page being read.</param>
    /// <param name="reference">The reference that page is rendered with.</param>
    internal static LayoutAreaReference IndexReference(string page, LayoutAreaReference reference)
    {
        var parameters = new[] { DefaultNodeNavigation.MoreParameter, DefaultNodeNavigation.SortParameter }
            .Where(reference.HasParameter)
            .Select(name => (Name: name, Value: reference.GetParameterValue(name)))
            .Where(p => !string.IsNullOrEmpty(p.Value))
            .Prepend((Name: PageParameter, Value: page))
            .Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}");
        return new LayoutAreaReference(SuppliedNavArea) { Id = "?" + string.Join("&", parameters) };
    }

    /// <summary>
    /// One folder of the left-hand index, opened on demand (<see cref="SuppliedNavigationRail.FolderArea"/>):
    /// the children of the folder named by the <see cref="SuppliedNavigationRail.FolderParameter"/>
    /// parameter, read with the same bounded level read as the index
    /// (<c>DefaultNodeNavigation.ObserveFolder</c>) and drawn with the same rail lines — a
    /// child that has children of its own is again a group that loads when opened. Renders nothing
    /// without a folder, or before the first rows arrive.
    /// </summary>
    [System.ComponentModel.Browsable(false)]
    public static IObservable<UiControl?> IndexFolder(LayoutAreaHost host, RenderingContext _)
    {
        var folder = host.Reference.GetParameterValue(SuppliedNavigationRail.FolderParameter)?.Trim('/');
        var meshService = host.Hub.ServiceProvider.GetService<IMeshService>();
        if (string.IsNullOrEmpty(folder) || meshService is null)
            return Observable.Return<UiControl?>(null);
        var currentPath = host.Hub.Address.ToString();
        var logger = host.Hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.DefaultNodeNavigation");
        var locale = host.ViewerLocale();
        return DefaultNodeNavigation.ObserveFolder(meshService, folder, currentPath,
                MeshWeaver.Messaging.LocalizationCatalog.Get("common.showAll", locale),
                nodeType => IndexSections.Label(nodeType, locale),
                host.ViewerContext, logger)
            .Select(entries => entries.Count == 0
                ? null
                : (UiControl?)SuppliedNavigationRail.RenderItems(SuppliedNavigationRail.PlanItems(entries, currentPath)));
    }

    /// <summary>
    /// Wraps ANY node page with the left-hand index the markdown pages have: the navigation a module
    /// supplied for the page, else core's lazy default tree (<see cref="DefaultNodeNavigation"/>) —
    /// so typed pages read like documents instead of ending in a list of their children
    /// (policy <c>explorer-navigation</c>). An <c>@@</c> embed
    /// (<c>?showHeader=false</c>) never gets a rail, and the page never waits for the index.
    /// </summary>
    /// <param name="host">The layout-area host rendering the page.</param>
    /// <param name="page">The page itself.</param>
    public static IObservable<UiControl?> WithIndexRail(LayoutAreaHost host, IObservable<UiControl?> page)
    {
        if (MeshNodeLayoutAreas.IsEmbedded(host))
            return page;
        return page.CombineLatest(ObserveIndex(host),
            (content, index) => content is not null && index.HasRail
                ? BuildWithIndex(host, content, index)
                : content);
    }

    /// <summary>
    /// The index of the host's page: what a provider on the page's own type supplies, else what the
    /// nearest page above supplies (<see cref="InheritedNodeNavigation"/>), else core's default tree.
    /// </summary>
    private static IObservable<PageIndex> ObserveIndex(LayoutAreaHost host)
    {
        var defaultIndex = DefaultNodeNavigation.Observe(host);
        return SuppliedNavigation(host, host.Hub.Address.ToString()) is { } supplied
            // Always emit, immediately: the page is combined with this, so a provider that stayed
            // silent would hold the whole page back.
            ? defaultIndex.CombineLatest(supplied.StartWithInline((NodeNavigation?)null),
                (fallback, own) => new PageIndex(own is { Entries.Count: > 0 } ? own : fallback))
            : InheritedNodeNavigation.Observe(host, defaultIndex);
    }

    /// <summary>
    /// Asks each registered <see cref="INodeNavigationProvider"/> for this page's navigation, first
    /// one that claims it wins; null when none has an answer to give. A provider that declines —
    /// synchronously by returning null, or reactively by emitting null / no entries — leaves core's default child list in place, and one
    /// that throws is logged and skipped: a module's navigation is a nicety, the page is not.
    /// </summary>
    private static IObservable<NodeNavigation?>? SuppliedNavigation(LayoutAreaHost host, string page)
    {
        var logger = host.Hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger("MeshWeaver.Graph.NodeNavigation");
        var streams = new List<IObservable<NodeNavigation?>>();
        foreach (var provider in host.Hub.ServiceProvider.GetServices<INodeNavigationProvider>())
        {
            IObservable<NodeNavigation?>? stream;
            try
            {
                stream = provider.GetNavigation(host, page);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Navigation provider {Provider} threw for {Path} — using the default child list",
                    provider.GetType().Name, page);
                continue;
            }
            if (stream is null)
                continue;
            var declined = provider.GetType().Name;
            streams.Add(stream
                .Catch((Exception ex) =>
                {
                    logger?.LogWarning(ex, "Navigation provider {Provider} faulted for {Path} — using the default child list",
                        declined, page);
                    return Observable.Return<NodeNavigation?>(null);
                }));
        }

        return streams.Count switch
        {
            0 => null,
            1 => streams[0],
            // One silent provider must not hold back the others.
            _ => Observable.CombineLatest(streams.Select(s => s.StartWithInline((NodeNavigation?)null)))
                .Select(supplied => supplied.FirstOrDefault(n => n is { Entries.Count: > 0 })),
        };
    }

    /// <summary>
    /// CSS class core stamps on the index pane, so the portal's shell can recognise it: the shell
    /// hosts the pane's collapse toggle in its top bar (beside the logo, the way a browser's sidebar
    /// button sits) and persists the collapsed state across pages. A shell that does not know the
    /// class leaves the splitter bar's own collapse chevron in charge.
    /// </summary>
    public const string NavigationPaneClass = "nav-rail-pane";

    /// <summary>
    /// CSS class of the splitter that holds the index and the page: the portal's
    /// <c>shell-splitter</c> rule gives both panes a definite height and their own scroller, so
    /// the index stays on screen while the page scrolls (MeshWeaver.Plugins#7328).
    /// </summary>
    public const string SplitterClass = "shell-splitter";

    /// <summary>
    /// Wraps the page content with the left-hand index: the navigation a module supplied for this
    /// page when there is one, otherwise core's default tree (<see cref="DefaultNodeNavigation"/>).
    /// Either way the same rail renders it, so a course and a document tree read alike.
    /// </summary>
    internal static UiControl BuildWithSubNodeNav(LayoutAreaHost host, UiControl content, NodeNavigation navigation)
        => BuildWithIndex(host, content, new PageIndex(navigation));

    private static UiControl BuildWithIndex(LayoutAreaHost host, UiControl content, PageIndex index)
    {
        // Rendered by the shared rail, whose shape is pinned by SuppliedNavigationRail's tests.
        // The nav renders NON-collapsible: the Splitter below owns both resize and collapse.
        var page = host.Hub.Address.ToString();
        UiControl nav = index.Supplier is { } supplier
            // Another page's index: that page's hub holds the provider, so it renders the menu.
            ? Controls.LayoutArea(new Address(supplier), IndexReference(page, host.Reference)).WithShowProgress(false)
            : SuppliedNavigationRail.Render(
                SuppliedNavigationRail.Plan(index.Navigation!, page), 240, false,
                // Explorer and search in one place. The box searches the page's SPACE (its first path
                // segment) — never the supplied index's own root, which may be a course inside it.
                DefaultNodeNavigation.IndexRoot(page));

        // A SPLITTER, not a Stack: the divider is a real, draggable resize handle
        // (FluentMultiSplitter, client-side), and its collapse arrow replaces the rail's own toggle.
        // A fixed-width Stack answered "the index is page-wide" but not "let me choose how wide"
        // (user report 2026-08-23).
        //
        // The index and the page SCROLL INDEPENDENTLY (MeshWeaver.Plugins#7328): the splitter
        // fills its container (`shell-splitter` + 100% height, the idiom of the NodeType shell
        // and the course shell, MeshWeaver.Plugins#4730), so each pane gets a definite height and
        // its own scroller (standard-page-layout.css). It used to take its CONTENT height
        // (`height: auto; flex: 1 0 auto`), so the splitter grew to the page's full length, the
        // portal's body scrolled the whole thing, and the index left the screen with the text.
        return Controls.Splitter
            .WithClass(SplitterClass)
            .WithSkin(s => s.WithOrientation(Orientation.Horizontal).WithWidth("100%").WithHeight("100%"))
            // WithId, not WithArea: the addressable area path is {context}/{Id} — PrepareRendering
            // OVERWRITES Area from Id, so naming Area here would leave the pane on an auto id and
            // break every consumer addressing …/Navigation (Copilot on #2098).
            .WithView(nav, x => x.WithId(NavigationArea).WithClass(NavigationPaneClass)
                .AddSkin(new SplitterPaneSkin().WithSize("260px").WithMin("180px").WithMax("480px").WithCollapsible(true)))
            .WithView(
                Controls.Stack.WithStyle("min-width: 0; padding-left: 16px;").WithView(content),
                skin => skin.WithSize("*"));
    }

    // partitionRoot: the node's partition root, when the caller holds it — the header icon inherits
    // its package mark from there (#2075 item 2). Null keeps the NodeType glyph.
    internal static UiControl BuildOverview(
        LayoutAreaHost host, MeshNode? node, bool canComment, bool canEdit, bool hideHeader,
        MeshNode? partitionRoot = null, string? renderedHtml = null)
    {
        var nodePath = node?.Path ?? host.Hub.Address.ToString();
        var read = ReadMarkdownContent(node);

        // Markdown pages render full width, like every node page (GetContainerStyle — the wide-window rule).
        // STRETCH, explicitly (#6036): the markdown body has no width of its own, so under the stack's
        // default start alignment a table wider than the column made the body the table's max-content
        // width and the pane clipped it with no scrollbar. Stretched, the table wraps/scrolls in place.
        var container = Controls.Stack.WithWidth("100%")
            .WithHorizontalAlignment(HorizontalAlignment.Stretch)
            .WithStyle(MeshNodeLayoutAreas.GetContainerStyle(host, maxWidthOverride: "100%"));

        // Standard header with title/icon (skipped for @@ embeds)
        if (!hideHeader)
            container = container.WithView(
                MeshNodeLayoutAreas.BuildHeader(host, node, false, partitionRoot));

        // Read-only markdown content — the CollaborativeMarkdownControl is added as
        // a DIRECT child of `container` so agents and tests can locate it without
        // walking through an intermediate Stack wrapper. An @@ embed (hideHeader) renders the
        // body WITHOUT collaboration UI — commenting happens on the embedded node's own page.
        container = container.WithView(BuildMarkdownReadView(host, nodePath, read, canComment, canEdit, hideAnnotations: hideHeader, renderedHtml));

        // No hardcoded children section: a node page is a markdown space — children (or any other
        // content) are injected INLINE with the @@(query) operator, never auto-listed (that doubled
        // the children on every page that already referenced them).

        // Approvals section — DELEGATED to the Approvals PACKAGE when it is installed. Approvals
        // are node-native now: nothing is registered onto this hub, so the platform cannot ask a
        // configuration marker whether they exist. It asks the mesh instead, through the same
        // bounded index probe the Versions page uses (#737), and the package's own area decides
        // whether THIS document has anything to show. No package ⇒ no section, no cost.
        container = container.WithView(ApprovalsSection(host, nodePath));

        // Signatures section — the same delegation to the e-Signature PACKAGE (DeepSign / Skribble,
        // MeshWeaver.Plugins#1682): its shared desk renders this document's signature block — signed
        // requests as signatures, open ones with their Sign button — and decides whether there is
        // anything to show. Same bounded index probe, same reference-id hand-over. No package ⇒ no
        // section, no cost.
        container = container.WithView(SignaturesSection(host, nodePath));

        // Standard inline comments section (if comments enabled)
        if (!hideHeader && host.Hub.Configuration.HasComments())
        {
            container = container.WithView(MeshNodeLayoutAreas.BuildInlineCommentsSection(host));
        }

        return container;
    }

    /// <summary>The Approvals package's shared desk — the instance that serves every document.</summary>
    internal const string ApprovalDeskPath = "Approvals/Workspace";

    /// <summary>The desk area listing one document's approvals.</summary>
    internal const string ApprovalsArea = "Approvals";

    /// <summary>
    /// The document's approvals, rendered by the Approvals package when that package is on the
    /// mesh — an empty stack otherwise. The document path rides as the layout-area REFERENCE, which
    /// is how one desk instance serves every document.
    /// </summary>
    private static IObservable<UiControl?> ApprovalsSection(LayoutAreaHost host, string nodePath)
        => PluginSurfaceProbe
            .Exists(host.Hub.ServiceProvider.GetService<IMeshService>(), ApprovalDeskPath)
            .Select(installed => installed
                ? (UiControl?)Controls.LayoutArea(ApprovalDeskPath, ApprovalsArea, nodePath)
                    .WithShowProgress(false)
                : Controls.Stack);

    /// <summary>
    /// The e-Signature package's shared desk, in PREFERENCE ORDER — the first one present on the
    /// mesh renders the block.
    ///
    /// <para>🚨 <b>This is a list, not a constant, because the package was RENAMED and the old one
    /// is still installed on live meshes.</b> <c>DeepSign/</c> no longer exists anywhere in
    /// MeshWeaver.Plugins — it became <c>Signature/</c> — yet a single hard-coded
    /// <c>"DeepSign/Workspace"</c> here kept pointing every document page at the retired desk while
    /// the node menu (<c>Signature/RequestSignatureMenu</c>) wrote through the new one. A request
    /// raised from the menu was then invisible in the block on the very page it was raised from,
    /// and nothing errored: the probe found the stale desk node, so the section rendered — just
    /// from the wrong package. Core's own <c>PublicationSealStarvation</c> had already recorded
    /// GitSync reporting <i>"No files found under subdirectory 'DeepSign'"</i>.</para>
    ///
    /// <para>Order matters and legacy comes LAST: a mesh carrying both must render the maintained
    /// package. Drop the legacy entry once no mesh reports <c>DeepSign/Workspace</c>.</para>
    /// </summary>
    internal static readonly ImmutableArray<string> SignatureDeskPaths =
        ["Signature/Workspace", "DeepSign/Workspace"];

    /// <summary>The desk area rendering one document's signature block.</summary>
    internal const string SignatureArea = "Signature";

    /// <summary>
    /// The document's signatures, rendered by the e-Signature package when that package is on the
    /// mesh — an empty stack when the desk node is ABSENT. The document path rides as the
    /// layout-area REFERENCE, exactly as the approvals section hands it over.
    ///
    /// <para>🚨 <b>"Never an area-not-found card" is what this guard aims at and NOT what it
    /// guarantees</b>, and the same is true of the approvals section above. The probe asks the mesh
    /// INDEX whether the desk NODE exists; whether the replica that ends up answering can RENDER its
    /// areas is a different question, and a mid-roll makes the two disagree — the desk's NodeType
    /// assembly can be stamped with a framework identity the serving replica does not run, so its
    /// areas are never registered there while the shared <c>compilationStatus</c> still reads
    /// <c>Ok</c> (Systemorph/MeshWeaver#4632). Measured 2026-09-17: the approvals section put the
    /// framework's diagnostic, and sixty area names, inside a customer letter. The frame itself is
    /// now a localized sentence with the diagnostic folded away, so the failure is survivable where
    /// it lands — but do not read this line as a promise that it cannot land.</para>
    /// </summary>
    private static IObservable<UiControl?> SignaturesSection(LayoutAreaHost host, string nodePath)
    {
        var mesh = host.Hub.ServiceProvider.GetService<IMeshService>();

        // Each probe emits exactly once (true, or false at its 800 ms budget) and completes, so
        // CombineLatest settles inside one budget however many desks are listed — it does not add
        // them up. Preference order is the LIST order, never whichever probe answered first.
        return Observable
            .CombineLatest(SignatureDeskPaths.Select(path => PluginSurfaceProbe.Exists(mesh, path)))
            .Select(present => SignatureBlockFor(present.ToImmutableArray(), nodePath));
    }

    /// <summary>
    /// The whole decision this section makes, as a pure function of the probe answers: the block
    /// delegated to the FIRST desk present in <see cref="SignatureDeskPaths"/> order, or NOTHING
    /// when none is.
    ///
    /// <para>🚨 <b>No package ⇒ no section, not a "no provider is configured" card.</b> An earlier
    /// version rendered such a card on every Markdown page of a mesh without an e-Signature
    /// package; that was reversed: the signature feature appears only where
    /// a signature was explicitly REQUESTED. The package's own block already hides on a document
    /// with no requests, and requesting one is the node menu's <c>Request signature</c> entry,
    /// which the package contributes as data — so a mesh without the package shows neither.</para>
    ///
    /// <para>Separate from <see cref="SignaturesSection"/> on purpose: preference by LIST ORDER
    /// rather than by whichever probe answered first is decided here and is testable here.</para>
    /// </summary>
    /// <param name="present">Each candidate desk's probe answer, in <see cref="SignatureDeskPaths"/> order.</param>
    /// <param name="nodePath">The document whose signatures the desk is to render.</param>
    internal static UiControl SignatureBlockFor(IReadOnlyList<bool> present, string nodePath)
    {
        for (var i = 0; i < SignatureDeskPaths.Length && i < present.Count; i++)
            if (present[i])
                return Controls.LayoutArea(SignatureDeskPaths[i], SignatureArea, nodePath)
                    .WithShowProgress(false);

        return Controls.Stack;
    }

    /// <summary>
    /// Returns the actual markdown body control (a <see cref="CollaborativeMarkdownControl"/>
    /// when there is content, the authoring placeholder when the node is empty, and a DIAGNOSTIC
    /// when its content is present but unreadable) — NOT wrapped in an extra
    /// Stack. The caller is expected to add this directly to its container so consumers
    /// can identify the markdown body via <c>OfType&lt;CollaborativeMarkdownControl&gt;</c>
    /// without skipping a wrapper layer.
    ///
    /// <para>🚨 <b>The empty state and the unreadable state must not be the same view</b> (#4600).
    /// "No content yet. Use the menu to start editing." is an INVITATION, and rendering it over a
    /// document whose bytes are still in the store invites the one action that destroys them: the
    /// reader edits, and the first save replaces the payload nobody could read with whatever they
    /// typed. The unreadable state therefore says what is stored and does not invite anything.</para>
    /// </summary>
    internal static UiControl BuildMarkdownReadView(
        LayoutAreaHost host, string nodePath, MarkdownRead read, bool canComment, bool canEdit, bool hideAnnotations,
        string? renderedHtml = null)
    {
        if (read.State == MarkdownContentState.Present && !string.IsNullOrWhiteSpace(read.Text))
        {
            // Html: the page ARRIVES rendered for remote clients — the same MarkdownViewLogic.Render
            // the render-markdown endpoint runs, produced OFF the hub (see Overview) and passed in;
            // null means "not pre-rendered" and a client falls back to the endpoint.
            return new CollaborativeMarkdownControl()
                .WithValue(read.Text)
                .WithHtml(renderedHtml)
                .WithNodePath(nodePath)
                .WithHubAddress(host.Hub.Address.ToString())
                .WithCanComment(canComment)
                .WithCanEdit(canEdit)
                .WithHideAnnotations(hideAnnotations);
        }

        if (read.State == MarkdownContentState.Unreadable)
        {
            // Warning, not Debug: this is a node whose authored text is in the store and reachable
            // by nobody, and until it is repaired every render of the page is the only place that
            // says so. Bounded by human page views. The read seam logs the SAME node only when its
            // payload carries a `$type` — a discriminator-less one (the measured case) returns from
            // MeshNodeTypeSource.ResolveJsonElementContent before any line is written, so without
            // this there is nothing at all.
            // A LOCAL and an explicit null check, not `factory?.CreateLogger(t).LogWarning(…)`:
            // LogWarning is an EXTENSION method, so whether `?.` short-circuits past it is a
            // question a reader should not have to answer (review on #4626). A host without a
            // logger factory is a minimal test host, and it must render the notice all the same.
            var logger = host.Hub.ServiceProvider.GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(MarkdownOverviewLayoutArea));
            logger?.LogWarning(
                "Markdown node '{Path}' has content that no reader can interpret — stored "
                + "member(s)/kind: {Shape}. The page shows a diagnostic instead of the "
                + "authoring placeholder, because inviting an edit over unreadable content is "
                + "how the stored text gets overwritten. Systemorph/MeshWeaver#4600.",
                nodePath, read.Shape);

            // ONE control, not a Stack of two: the notice has to be legible as a whole, and a
            // consumer (or a test) that asks what this page says must get the sentence rather than
            // two anonymous sub-area references. Same idiom as the unresolved-content-type notice.
            return Controls.Markdown(
                $"**{host.Localize("ui.markdownContentUnreadable")}**\n\n"
                + host.Localize("ui.markdownContentUnreadableHint", read.Shape));
        }

        return Controls.Body(host.Localize("ui.noContentYet"))
            .WithStyle("color: var(--neutral-foreground-hint); font-style: italic;");
    }

    /// <summary>
    /// Renders the Thumbnail layout area — a compact card representation of the Markdown node.
    /// </summary>
    /// <param name="host">The layout area host rendering the area.</param>
    /// <param name="_">The rendering context for the area.</param>
    /// <returns>The view for the Thumbnail layout area.</returns>
    /// <remarks>
    /// A TEMPLATE: the card is declared by path and its view binds the node through
    /// <c>IMeshNodeStreamCache</c>, so the area emits at once instead of waiting on the node's
    /// owning hub (Doc/GUI/DataBinding → "Templates first, data later").
    /// </remarks>
    public static UiControl Thumbnail(LayoutAreaHost host, RenderingContext _)
        => MeshNodeThumbnailControl.ForPath(host.Hub.Address.ToString());

    /// <summary>
    /// How a node's content answered <see cref="ReadMarkdownContent"/>.
    /// </summary>
    public enum MarkdownContentState
    {
        /// <summary>There is no content — the node is genuinely empty and inviting an edit is right.</summary>
        Absent,

        /// <summary>The markdown was read.</summary>
        Present,

        /// <summary>
        /// Content is THERE and nothing here can interpret it — a payload no reader can
        /// materialise. Distinct from <see cref="Absent"/> on purpose: see
        /// <see cref="ReadMarkdownContent"/>.
        /// </summary>
        Unreadable,
    }

    /// <summary>The outcome of reading a node's markdown.</summary>
    /// <param name="State">Absent / Present / Unreadable.</param>
    /// <param name="Text">The markdown, empty unless <paramref name="State"/> is Present.</param>
    /// <param name="Shape">
    /// For <see cref="MarkdownContentState.Unreadable"/>, the actual shape of the stored payload —
    /// the members it carries, or its JSON kind — so a diagnostic and a log line can SAY what is
    /// there instead of the reader guessing. Empty otherwise.
    /// </param>
    public record MarkdownRead(MarkdownContentState State, string Text, string Shape);

    /// <summary>
    /// Reads a node's markdown, distinguishing "there is none" from "there is some and nothing here
    /// can interpret it".
    ///
    /// <para>🚨 <b>Those two were the same answer, and that is the defect</b>
    /// (Systemorph/MeshWeaver#4600). <see cref="GetMarkdownContent"/> returned
    /// <see cref="string.Empty"/> from its final fall-through for every payload shape it does not
    /// recognise, so the caller rendered the authoring placeholder — <i>"No content yet. Use the
    /// menu to start editing."</i> — over a full document, with nothing logged. Measured on a
    /// customer workspace 2026-09-17: a <c>Markdown</c> node whose v1 content was
    /// <c>{"markdown": "# … Company Profile\n…"}</c>, a member <see cref="MarkdownContent"/> does not
    /// declare, rendered as an empty node from birth. A reader who believes that placeholder starts
    /// editing, and the first save overwrites the text that was still there.</para>
    ///
    /// <para><b>Only a raw <see cref="JsonElement"/> can be Unreadable.</b> Typed CLR content that
    /// is not a markdown shape reads as Absent exactly as it always did — this area is registered on
    /// the <c>Markdown</c> NodeType's hub alone, but <see cref="GetMarkdownContent"/> is called from
    /// the version diff and the notebook view for other shapes too, and calling a node's own typed
    /// content "unreadable" would be false. A JsonElement is the shape content has when NOTHING in
    /// the process could type it, which is precisely the claim being made.</para>
    /// </summary>
    /// <param name="node">The node to read; may be null.</param>
    /// <returns>The read outcome.</returns>
    public static MarkdownRead ReadMarkdownContent(MeshNode? node)
    {
        if (node?.Content == null)
            return new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty);

        if (node.Content is MarkdownContent markdownContent)
        {
            // 🚨 A MISSING source over a cached rendering is a document that is there, not an empty
            // one (review on #7097): inviting an edit over it is how the cached document is lost.
            // An explicit "" (a deliberate clear) has a source and stays Absent.
            if (!markdownContent.HasSource)
            {
                if (!string.IsNullOrWhiteSpace(node.PreRenderedHtml))
                    return new MarkdownRead(MarkdownContentState.Unreadable, string.Empty, "preRenderedHtml");
                if (!string.IsNullOrWhiteSpace(markdownContent.PrerenderedHtml))
                    return new MarkdownRead(MarkdownContentState.Unreadable, string.Empty, "prerenderedHtml");
            }
            return Text(markdownContent.Content);
        }

        if (node.Content is string stringContent)
            return Text(stringContent);

        if (node.Content is JsonElement jsonElement)
        {
            var fromJson = FromJson(jsonElement);
            // The same missing-source rule for raw content: an object with no `content` member at
            // all, over a cached rendering on the node, is not an empty document.
            return fromJson.State == MarkdownContentState.Absent
                   && jsonElement.ValueKind == JsonValueKind.Object
                   && !jsonElement.EnumerateObject().Any(p =>
                       string.Equals(p.Name, "content", StringComparison.OrdinalIgnoreCase))
                   && !string.IsNullOrWhiteSpace(node.PreRenderedHtml)
                ? new MarkdownRead(MarkdownContentState.Unreadable, string.Empty, "preRenderedHtml")
                : fromJson;
        }

        // Typed content of some other shape: there is no markdown here, and saying so is honest.
        return new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty);

        static MarkdownRead Text(string? value) =>
            string.IsNullOrEmpty(value)
                ? new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty)
                : new MarkdownRead(MarkdownContentState.Present, value, string.Empty);
    }

    /// <summary>
    /// The JSON names of the members <see cref="MarkdownContent"/> declares BESIDE its body
    /// (camelCase, as every hub serialises them) — immutable, computed once from the record so it
    /// cannot drift from it. <c>content</c> itself is excluded: a non-string <c>content</c> is
    /// unreadable, never a metadata member; so is the extension-data buffer.
    /// </summary>
    private static readonly System.Collections.Immutable.ImmutableHashSet<string> DeclaredMarkdownMembers =
        typeof(MarkdownContent)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.Name != nameof(MarkdownContent.Content)
                        && !p.IsDefined(typeof(System.Text.Json.Serialization.JsonExtensionDataAttribute), true))
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name))
            .ToImmutableHashSet(StringComparer.Ordinal);

    private static MarkdownRead FromJson(JsonElement jsonElement)
    {
        switch (jsonElement.ValueKind)
        {
            case JsonValueKind.String:
                var raw = jsonElement.GetString();
                return string.IsNullOrEmpty(raw)
                    ? new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty)
                    : new MarkdownRead(MarkdownContentState.Present, raw, string.Empty);
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty);
            case JsonValueKind.Object:
                break;
            default:
                // A number, a boolean, an array: content is there and it is not markdown.
                return new MarkdownRead(
                    MarkdownContentState.Unreadable, string.Empty,
                    jsonElement.ValueKind.ToString().ToLowerInvariant());
        }

        if (jsonElement.TryGetProperty("$type", out var typeProperty))
        {
            var typeName = typeProperty.GetString();
            if ((typeName == "MarkdownDocument" || typeName == "MarkdownContent")
                && jsonElement.TryGetProperty("content", out var contentProperty))
                return Content(contentProperty);
        }

        // Fallback: try "content" property without $type check
        if (jsonElement.TryGetProperty("content", out var fallbackContent)
            && fallbackContent.ValueKind == JsonValueKind.String)
            return Content(fallbackContent);

        // Nothing here carries markdown. An object with NO authored member is an empty node; one
        // that carries members is a payload holding something nobody can read — UNLESS
        // MarkdownContent's own contract binds it, which is the one authority on whether a body-less
        // payload is an empty document (#5736, #6639): `{"tags":["x"]}` binds (empty), while a body
        // under an undeclared key, a rendering without its source, or a declared member holding a
        // value of the wrong shape (`"tags":"# text"`, review on #7097) does not, and stays
        // Unreadable naming what is there.
        var authored = jsonElement.EnumerateObject()
            .Select(p => p.Name)
            .Where(n => !n.StartsWith('$'))
            .ToArray();
        if (authored.Length == 0)
            return new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty);
        try
        {
            // 🚨 Classify the BOUND body, never "it bound, so it is empty" (review on #7097): the
            // contract binds case-insensitively, so `{"Content":"# doc"}` — which the exact-case
            // lookups above miss — binds WITH the document.
            var bound = jsonElement.Deserialize<MarkdownContent>(JsonSerializerOptions.Web);
            return bound?.Content is { Length: > 0 } text
                ? new MarkdownRead(MarkdownContentState.Present, text, string.Empty)
                : new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            var undeclared = authored.Where(n => !DeclaredMarkdownMembers.Contains(n)).ToArray();
            var offending = undeclared.Length > 0
                ? undeclared
                : BlamedMember(ex as JsonException) is { } member && authored.Contains(member)
                    ? [member]
                    : authored;
            return new MarkdownRead(
                MarkdownContentState.Unreadable, string.Empty, string.Join(", ", offending));
        }

        // The top-level member a JsonException blames (`$.tags`, `$.tags[0]`, `$['abstract']`), or
        // null for a whole-document failure (`$`).
        static string? BlamedMember(JsonException? ex)
        {
            var path = ex?.Path;
            if (path is null || path.Length < 2 || path[0] != '$')
                return null;
            var rest = path[1..];
            if (rest.StartsWith("['", StringComparison.Ordinal))
            {
                var end = rest.IndexOf("']", StringComparison.Ordinal);
                return end > 2 ? rest[2..end] : null;
            }
            if (rest[0] != '.')
                return null;
            var name = rest[1..];
            var cut = name.IndexOfAny(['.', '[']);
            return cut < 0 ? name : name[..cut];
        }

        // 🚨 A `content` member that is NOT a string is the same defect one level in (review on
        // #4626): mapping it to Absent would put the invitation back over a payload that is there
        // and unreadable — an object, an array, a number under the very member the declaration
        // names. Only a string (or an explicit null / empty string) is an answer about emptiness.
        static MarkdownRead Content(JsonElement value) =>
            value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() is { Length: > 0 } text
                    ? new MarkdownRead(MarkdownContentState.Present, text, string.Empty)
                    : new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty),
                JsonValueKind.Null or JsonValueKind.Undefined =>
                    new MarkdownRead(MarkdownContentState.Absent, string.Empty, string.Empty),
                _ => new MarkdownRead(
                    MarkdownContentState.Unreadable, string.Empty,
                    "content: " + value.ValueKind.ToString().ToLowerInvariant()),
            };
    }

    /// <summary>
    /// Extracts markdown content from a MeshNode, or the empty string when there is none.
    ///
    /// <para>🚨 This answer CANNOT tell an empty node from an unreadable one — both are
    /// <see cref="string.Empty"/> — so a caller that renders an empty state off it renders that
    /// state over a full document (#4600). Callers that only ask "is there prose to show or diff"
    /// are unaffected and keep using this; a caller that tells the USER the node is empty must read
    /// <see cref="ReadMarkdownContent"/> instead.</para>
    /// </summary>
    public static string GetMarkdownContent(MeshNode? node) => ReadMarkdownContent(node).Text;

    /// <summary>
    /// Writes <paramref name="markdown"/> back into <paramref name="node"/>, PRESERVING the content
    /// shape <see cref="GetMarkdownContent"/> reads: a typed <see cref="MarkdownContent"/> keeps its
    /// front-matter metadata (Authors / Tags / Thumbnail / Abstract), a plain string stays a string,
    /// and a <c>JsonElement</c> frame (the shape content arrives in over a query / remote seam) is
    /// materialised first. Replacing the whole content with a fresh <c>MarkdownContent</c> would
    /// silently drop that metadata.
    /// <para>Throws when the node does not hold markdown — a silent no-op reads to the caller as a
    /// lost write.</para>
    /// </summary>
    public static MeshNode WithMarkdownContent(MeshNode node, string markdown, JsonSerializerOptions options)
    {
        switch (node.Content)
        {
            case MarkdownContent typedContent:
                return node with { Content = typedContent with { Content = markdown } };
            case string:
                return node with { Content = markdown };
            case JsonElement { ValueKind: JsonValueKind.String }:
                return node with { Content = markdown };
            case JsonElement { ValueKind: JsonValueKind.Object } element:
            {
                var isMarkdownShaped = element.TryGetProperty("$type", out var typeProperty)
                    ? typeProperty.GetString() is "MarkdownContent" or "MarkdownDocument"
                    : element.TryGetProperty("content", out var probe) && probe.ValueKind == JsonValueKind.String;
                if (isMarkdownShaped && node.ContentAs<MarkdownContent>(options) is { } materialised)
                    return node with { Content = materialised with { Content = markdown } };
                break;
            }
        }

        throw new InvalidOperationException(
            $"'{node.Path}' does not hold markdown content — cannot write markdown to it.");
    }
}
