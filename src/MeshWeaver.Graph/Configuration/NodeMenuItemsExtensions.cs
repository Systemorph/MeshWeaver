using System.Collections.Immutable;
using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Graph.Security;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Extension methods for registering node-type-specific menu item providers.
/// Providers are <b>reactive</b> — each yields an <see cref="IObservable{T}"/> of its complete
/// item set and re-emits whenever its inputs (node content, the viewer's effective permissions)
/// change. Items are organised into named menu contexts — the header renders one dropdown per
/// context.
/// <para>
/// 🚨 Why reactive (and not <c>IAsyncEnumerable</c> + <c>await foreach</c>): the old contract
/// took the <b>first</b> permission snapshot and locked it in (<c>yield break</c>), with no
/// re-render. A runtime <c>AccessAssignment</c> (e.g. granting Editor) only reaches
/// <see cref="MeshWeaver.Mesh.HubPermissionExtensions.GetEffectivePermissions(MeshWeaver.Messaging.IMessageHub, string)"/> on its
/// <c>enriched</c> stream — <i>after</i> the synced query catches up — so a render that beat
/// propagation baked in Viewer-level perms forever (the menu access race behind the flaky
/// <c>Menu_Editor_ShowsCreateItems</c> test). Reactive providers re-emit when perms enrich, the
/// renderer pushes the updated <see cref="MenuControl"/> via <c>host.UpdateArea</c>, and the menu
/// self-corrects. Full reference: <c>Doc/GUI/NodeMenu.md</c>.
/// </para>
/// </summary>
public static class NodeMenuItemsExtensions
{
    /// <summary>Menu context name for per-node operations (Edit, Delete, Versions, …).</summary>
    public const string NodeMenuContext = "Node";

    /// <summary>Menu context name for mesh-level operations (Create, Import, Export subtree).</summary>
    public const string MeshMenuContext = "Mesh";

    /// <summary>Menu context for AI concerns (Threads / Models / Agents / Skills). Injectable like any
    /// other context — register an <see cref="INodeMenuProvider"/> with <c>Context = "AI"</c>, or call
    /// <see cref="AddNodeMenuItems(MessageHubConfiguration, string, NodeMenuItemProvider[])"/> with this
    /// context, to contribute more items (sorted by <see cref="NodeMenuItemDefinition.Order"/>).</summary>
    public const string AiMenuContext = "AI";

    /// <summary>Menu context for a Space's GITHUB actions (Sync now / Update / Re-import / PR),
    /// contributed by an <see cref="INodeMenuProvider"/> that emits only when the Space has a
    /// configured <c>_GitSync</c>. Its own dropdown, separate from the Node menu. (Instance sync
    /// lives in the Node menu as "Synchronizations", not a separate context.)</summary>
    public const string GitHubMenuContext = "GitHub";

    /// <summary>Shared empty slice — providers emit this (never <c>Observable.Empty</c>) when they contribute nothing.</summary>
    private static readonly IReadOnlyCollection<NodeMenuItemDefinition> EmptyItems = [];

    /// <summary>
    /// Registers the menu infrastructure with default menu items.
    /// Registers a predicate-based renderer that subscribes to every provider's reactive stream
    /// and writes the merged, sorted result to $Menu:{context} in the entity store (same pattern as
    /// $Dialog). Built-in items are registered into the "Node" and "Mesh" contexts; the Portal
    /// renders one header dropdown per context.
    /// </summary>
    public static MessageHubConfiguration AddDefaultMeshMenu(this MessageHubConfiguration config)
    {
        if (config.Get<bool>(nameof(AddDefaultMeshMenu)))
            return config;
        config = config.Set(true, nameof(AddDefaultMeshMenu));

        return config
            // MenuPresentation/MenuEntryPresentation are registered so the catalog node round-trips
            // through the type registry — it is authored and edited as ordinary node content.
            .WithTypes(typeof(MenuControl), typeof(NodeMenuItemDefinition),
                typeof(MenuPresentation), typeof(MenuEntryPresentation))
            .AddNodeMenuItems(NodeMenuContext, DefaultNodeMenuProvider)
            .AddNodeMenuItems(MeshMenuContext, DefaultMeshMenuProvider)
            .AddLayout(layout => layout.WithRenderer(_ => true, RenderMenus));
    }

    /// <summary>
    /// Predicate renderer (runs once per area render — see <c>LayoutDefinition.RenderLayoutArea</c>).
    /// For every registered context it subscribes to the merged provider stream and pushes the
    /// resulting <see cref="MenuControl"/> into $Menu:{context} via <c>host.UpdateArea</c> on every
    /// emission, so the menu re-renders live when permissions or node content change. The
    /// subscription is tied to the $Menu area's lifecycle via <c>RegisterForDisposal</c> — same
    /// shape the framework's own reactive <c>RenderArea</c> overloads use.
    /// </summary>
    private static EntityStoreAndUpdates RenderMenus(LayoutAreaHost host, RenderingContext ctx, EntityStore store)
    {
        var logger = host.Hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(NodeMenuItemsExtensions));

        // THE place menu labels are translated. Every provider builds its items with an English
        // Label plus a LabelKey; this host renders for ONE subscriber, whose AccessContext carries
        // their language, so resolving here gives each viewer their own menu without threading a
        // locale through ~20 static provider helpers. Applied AFTER the dedup so the comparison
        // still runs on the stable untranslated form.
        var access = host.Hub.ServiceProvider.GetService<AccessService>();

        // 🚨 Every provider is invoked — and every provider stream SUBSCRIBED — as the VIEWER this
        // area was opened for, never as whoever is ambient on this turn (MeshWeaver.Plugins#2784).
        //
        // This renderer is a predicate renderer: it re-runs on EVERY render of the area, and a
        // render re-runs on an emission of whatever stream the area is bound to (a node stream, a
        // mesh query answering). That emission's turn carries the EMITTER's AccessContext. On a
        // user partition root the Overview's sources answer under the system identity, so the
        // providers' identity reads — GetEffectivePermissions(path), IsGlobalAdmin(), ViewerId(),
        // ViewerScreen() — all resolved `system-security`: measured, the menu was folded from
        // `All | Sync | Compile` and Pin was built for system-security while the viewer was a
        // read-only person. Providers resolve the viewer on entry (and cold streams on Subscribe),
        // both of which happen synchronously inside this scope, so scoping HERE fixes every
        // provider at once — the platform's and every module's — without each one having to know
        // which emission woke it. The host's ViewerContext is the subscribe delivery's identity,
        // captured at construction (the same value the initial render restores). A null capture
        // clears the ambient identity rather than inheriting the emitter's. The scope is closed on
        // this thread before return, so the emitter's own continuation gets its identity back.
        using var viewerScope = access?.SwitchAccessContext(host.ViewerContext);

        foreach (var (context, items) in CollectMenuItemStreamsByContext(host, ctx))
        {
            // Default (unnamed) context lands on "$Menu"; named contexts on "$Menu:{context}".
            var area = context.Length == 0 ? MenuControl.MenuArea : MenuControl.GetMenuArea(context);
            var areaContext = new RenderingContext(area);
            // 🚨 ReplaceDisposable keyed on the WRITTEN area — never the appending
            // RegisterForDisposal, and never one shared key for every context (issue #606).
            //
            // RenderMenus is a GLOBAL predicate renderer (`WithRenderer(_ => true, …)`), so it runs
            // on EVERY area render — and a render re-runs on every emission of the node/permission
            // stream the providers themselves are built on. The appending overload therefore stacked
            // one MORE live GetMeshNodeStream+permissions subscription per re-render, under the
            // constant key "$Menu" which no area teardown ever reaps (DisposeExistingAreas /
            // DisposeChildAreas only remove keys that StartsWith(context.Area), and "$Menu" never
            // starts with "Overview"/"Edit"/…). Every stacked subscription stayed live for the
            // host's whole lifetime, each one holding the node stream + the permission stream (and
            // so pinning a MeshNodeStreamCache entry, which blocks the idle release of that path's
            // upstream sync stream), and each one an additional writer of the SAME $Menu area.
            //
            // Keyed PER CONTEXT (not the shared MenuArea constant): each menu context writes its
            // OWN area, so one live writer per area is exactly right — two live subscriptions
            // writing the same area were racing writers, not a feature. The shared constant would
            // make context B's registration dispose context A's. The key is deliberately NOT the
            // bare area name either: RenderArea registers the rendered UiControls under the area
            // key, and replacing that bucket would dispose the live menu control alongside the
            // stale subscription.
            // The DATA half of the menu: presentation (text / icon / order / grouping / hidden) comes
            // from an editable catalog node, so re-wording or re-grouping an entry is a node edit
            // rather than a build + image + rollout. Seeded with the standard presentation, and
            // fail-safe in both directions — no catalog, an unreadable one, or an entry naming an
            // unknown area all reduce to "render the compiled defaults". Combined (not merged) so a
            // catalog change re-renders the menu live, exactly like a permission change does.
            var catalogStream = MenuPresentationOverlay.CatalogStream(
                host.Workspace, host.Hub.JsonSerializerOptions, context, logger);

            host.ReplaceDisposable(
                $"menu-subscription:{area}",
                items
                    .DistinctUntilChanged(MenuItemsSequenceComparer.Instance)
                    .CombineLatest(catalogStream, (slice, catalog) => (slice, catalog))
                    // 🚨 Dividers are derived LAST, from the finished list — see
                    // WithSectionDividers for why no provider may decide its own.
                    .Select(t => WithSectionDividers(
                    [
                        // 🚨 Normalize runs AFTER the overlay, never before. The overlay is itself a
                        // source of nesting — a catalog entry's `parent` moves an item under another
                        // — so a normalization that ran on the pre-overlay slice would sort and prune
                        // a tree that does not exist yet, and a grouping created purely by DATA would
                        // silently skip both. Running here means one rule for both origins: children
                        // ordered by Order at every depth, and a group left with no surviving children
                        // pruned bottom-up, whether the grouping came from a provider or the catalog.
                        .. Normalize(MenuPresentationOverlay
                                .Apply(t.slice, t.catalog, access.ViewerLocale(),
                                    reason => logger?.LogWarning(
                                        "Menu catalog for context '{Context}': {Reason}", context, reason)))
                            .Select(i => i.Localized(access))
                    ], context))
                    // The catalog is a SECOND emission source, so the pre-overlay dedup above no
                    // longer covers the whole pipeline: a catalog re-publish carrying identical
                    // content would push an equal-but-not-identical MenuControl and re-render every
                    // layout area (the render-storm cascade the Children-by-sequence equality was
                    // added to close). Dedup the FINAL list too — value equality, Children folded in.
                    .DistinctUntilChanged(MeshWeaver.Mesh.MenuItemsSequenceComparer.Instance)
                    .Subscribe(
                        list => host.UpdateArea(areaContext, new MenuControl(list)),
                        ex => logger?.LogWarning(ex, "Menu render failed for context '{Context}'", context)));
        }

        // Areas are populated reactively via UpdateArea; return the store unchanged.
        return new EntityStoreAndUpdates(store, [], host.Stream.StreamId);
    }

    /// <summary>
    /// Default provider for the "Node" menu — per-node operations. Composes the live node +
    /// permission streams (<see cref="GetMenuContext"/>) and re-projects the full item set on every
    /// change, so granting/revoking a role re-renders the menu without a reload.
    /// </summary>
    private static IObservable<IReadOnlyCollection<NodeMenuItemDefinition>> DefaultNodeMenuProvider(
        LayoutAreaHost host, RenderingContext ctx)
        // The viewer's presentation screen (#1803) joins the node + permission streams so the
        // hide/show entry flips the instant the mark is written — the same reason this provider is
        // reactive at all. Resolved ONCE here, outside the projection.
        //
        // 🚨 SEEDED, never awaited. The tile surfaces gate their first paint on the screen because
        // painting early there LEAKS; this menu must not, because the screen decides only WHICH OF
        // TWO LABELS the presentation entry carries (Hide vs Show) for the node the viewer is
        // already looking at. A briefly wrong label is cosmetic; a menu that never renders is not.
        // Without the seed, every node-menu render in the process awaits a subscription to the
        // VIEWER's own User node — a node that need not exist (a test identity, a caller mid-
        // onboarding) — and a CombineLatest whose leg never produces stalls silently and forever,
        // outside any test's methodTimeout. "No such user node" is a defined, screened-safe value
        // (PresentationScreen.Off); it must arrive as a VALUE, not as something to wait for.
    {
        // The PERSON viewing — for Pin, the presentation toggle and the ownership gate of Settings…
        // below. Read ONCE, here on the provider's entry, never inside the projection: the
        // projection runs on whichever thread the node / permission / screen stream emits on, and
        // that thread carries the EMITTER's identity, not the viewer's. RenderMenus invokes every
        // provider inside the host's viewer scope (WithViewerScope), so the ambient read here IS the
        // subscriber the area was opened for (MeshWeaver.Plugins#2784).
        var viewerId = host.Hub.ServiceProvider.GetService<AccessService>().ViewerId();
        return GetMenuContext(host).CombineLatest(
            host.ViewerScreen().Seeded(), (menuCtx, screen) =>
        {
            var (menuPath, _, menuNode, perms) = menuCtx;
            var items = ImmutableList.CreateBuilder<NodeMenuItemDefinition>();

            // The node menu is grouped into sections, each item carrying an emoji so it reads at a
            // glance. The Order encodes the grouping — the aggregator re-sorts every provider's
            // items by Order and derives the dividers from the merged result (SectionBoundaries),
            // so InstanceSync's "Synchronizations" item (Order 36) slots into the middle section on
            // its own without either side knowing about the other.
            //   10-18  edit / organize            ✏️ 🔖 🕶️ ➡️ 📋 🗑️
            //   30-38  content / history / sync    📁 🕘 🔌 (🔄)
            //   45-50  settings / lifecycle        ⚙️ ♻️

            // A USER partition root (the user's home) is NOT a normal editable node: Edit / Move /
            // Copy / Delete on the root would rewrite, relocate, duplicate or WIPE the entire
            // partition (the node-menu-delete-wiped-my-partition incident). Suppress those four on
            // a protected root — the viewer-scoped Pin stays. Delete is additionally hard-blocked
            // server-side by PartitionRootDeletionGuard; this keeps it off the menu in the first place.
            var isProtectedRoot = PartitionRootDeletionGuard.IsUserPartitionRoot(menuNode);

            // ── Group 1: edit / organize ──
            if (!isProtectedRoot)
            {
                var edit = MeshNodeLayoutAreas.GetEditMenuItem(menuPath, perms);
                if (edit != null) items.Add(edit with { Order = 10, Icon = "✏️" });
            }

            var pin = PinLayoutArea.GetMenuItem(menuPath, viewerId);
            if (pin != null) items.Add(pin with { Order = 12, Icon = "🔖" });

            // Display-only, viewer-scoped, and never gated on a permission of the TARGET: marking a
            // node hidden edits the viewer's own profile, not the node.
            var presentation = PresentationLayoutArea.GetMenuItem(menuPath, viewerId, screen);
            if (presentation != null) items.Add(presentation);

            if (!isProtectedRoot)
            {
                var move = MoveLayoutArea.GetMenuItem(menuPath, perms);
                if (move != null) items.Add(move with { Order = 14, Icon = "➡️" });

                var copy = CopyLayoutArea.GetMenuItem(menuPath, perms);
                if (copy != null) items.Add(copy with { Order = 16, Icon = "📋" });

                var delete = DeleteLayoutArea.GetMenuItem(menuPath, perms);
                if (delete != null) items.Add(delete with { Order = 18, Icon = "🗑️" });
            }

            // ── Group 2: content / history / sync ── (InstanceSync adds "Synchronizations" at 36)
            var files = MeshNodeLayoutAreas.GetFilesMenuItem(menuPath, perms);
            if (files != null) items.Add(files with { Order = 30, Icon = "📁" });

            // Read-gated: the underlying record stays reachable for viewers even when the type's
            // Overview is a designed page and Edit is hidden behind Update permission.
            var data = MeshNodeLayoutAreas.GetDataMenuItem(menuPath, perms);
            if (data != null) items.Add(data with { Order = 31, Icon = "🧾" });

            var versions = VersionLayoutArea.GetMenuItem(menuPath, perms);
            if (versions != null) items.Add(versions with { Order = 32, Icon = "🕘" });

            var stopSync = StopSyncLayoutArea.GetMenuItem(menuNode, menuPath, perms);
            if (stopSync != null) items.Add(stopSync with { Order = 34, Icon = "🔌" });

            // ── Group 3: settings / lifecycle ──
            // "Settings…" opens THIS node's settings — its metadata, access, versions (and, on a
            // Space root, the Space's own management). It acts on the node, so it lives in the
            // node's menu; a person's own things are in the person app, the instance's in /Admin.
            // On a person's root it is the person app itself, which opens for its OWNER only
            // (UserNodeType.OwnSettings) — so the entry is gated on ownership, not on Update
            // (which an admin may also hold), and the menu never offers a page that refuses.
            var ownerGatedPerms = isProtectedRoot && !PersonApp.IsOwnRoot(menuPath, viewerId) ? Permission.None : perms;

            // "Share…" — straight to the node's access control, beside Settings… (MeshWeaver#9342).
            // Same ownership gate as Settings… on a person's root: there it opens the person app's
            // Sharing tab (PersonApp aliases AccessControl to it), which opens for its owner only.
            var share = MeshNodeLayoutAreas.GetShareMenuItem(menuPath, ownerGatedPerms);
            if (share != null) items.Add(share with { Icon = "👥" });

            var settings = MeshNodeLayoutAreas.GetSettingsMenuItem(menuPath, ownerGatedPerms);
            if (settings != null) items.Add(settings with { Icon = "⚙️" });

            var recycle = RecycleLayoutArea.GetMenuItem(menuPath, perms);
            if (recycle != null) items.Add(recycle with { Order = 50, Icon = "♻️" });

            // Threads moved to the dedicated top-bar AI menu (AiMenuContext).

            // 🚨 No dividers here. This provider can only see its OWN slice — not the other
            // providers merged with it, and not the MenuPresentation overlay that runs afterwards
            // and can HIDE any of these. A divider decided from a partial view is wrong in both
            // directions, so the aggregator derives them from the final list instead
            // (WithSectionDividers).
            //
            // 🚨 Last: drop the entries whose RENDERER is not on this mesh. Most of the areas above
            // are rendered by the OPTIONAL MeshWeaver.Graph.Views module, not by the platform —
            // see WithoutUnrenderableAreas.
            return (IReadOnlyCollection<NodeMenuItemDefinition>)
                WithoutUnrenderableAreas(host.LayoutDefinition, menuPath, items.ToImmutable());
        });
    }

    /// <summary>
    /// Removes the entries that point at an area THIS hub has no renderer for — the node menu must
    /// never offer an operation the mesh cannot perform (issue #3604).
    ///
    /// <para>Why this is needed at all: the platform assembles the node menu, but most of the
    /// RENDERERS it links to are not the platform's. Delete, Copy, Move, Versions, Pin, Import,
    /// StopSync, Access control and Groups all render from <c>MeshWeaver.Graph.Views</c>, which is
    /// shipped as the optional <c>DefaultViews</c> PACKAGE. On a mesh that does not carry it, every
    /// one of those entries was still offered and every click landed on the layout engine's
    /// diagnostic page — <c>"Area not found — No renderer is registered for area `Delete`"</c>. The
    /// item is the platform's to emit, so the check is the platform's to make.</para>
    ///
    /// <para>🚨 Deliberately narrow. An entry is dropped ONLY when it is an ordinary navigation
    /// (never an <see cref="NodeMenuItemDefinition.IsAction"/> command — Recycle runs in place and
    /// lands on the node's own page — and never a submenu parent), its area is a real area name
    /// (not <c>_separator</c> / <c>_group:</c>), and its <see cref="NodeMenuItemDefinition.Href"/>
    /// is EXACTLY this node's URL for that area. An entry linking anywhere else — Cast's
    /// <c>/RemoteControl/Start/Cast?target=…</c>, a plugin front door, a search URL — names an area
    /// this hub's layout definition was never asked about, so it is left alone.</para>
    ///
    /// <para>🚨 FAILS OPEN — see <see cref="MeshNodeLayoutAreas.CanRenderArea"/>, which owns that
    /// rule and the Overview probe behind it. "The definition is empty / not the one that serves
    /// this node" must never collapse into "this area has no renderer": that direction silently
    /// deletes Delete, Copy and Move from every portal at once.</para>
    /// </summary>
    /// <param name="layout">The layout definition of the hub the menu is being rendered on.</param>
    /// <param name="menuPath">The node path the menu belongs to — the href prefix entries must match.</param>
    /// <param name="items">The assembled entries.</param>
    /// <returns>The entries whose target this hub can actually render.</returns>
    internal static ImmutableList<NodeMenuItemDefinition> WithoutUnrenderableAreas(
        LayoutDefinition? layout, string menuPath, ImmutableList<NodeMenuItemDefinition> items)
        => items.RemoveAll(item => TargetsUnrenderableArea(layout, menuPath, item));

    /// <summary>
    /// True when <paramref name="item"/> is a plain navigation to <paramref name="menuPath"/>'s own
    /// area page and no renderer on <paramref name="layout"/> serves that area. See
    /// <see cref="WithoutUnrenderableAreas"/> for every condition and why each is there.
    /// </summary>
    private static bool TargetsUnrenderableArea(
        LayoutDefinition? layout, string menuPath, NodeMenuItemDefinition item)
        => !item.IsAction
           && !item.IsSubmenuParent
           && item.Area is { Length: > 0 }
           && item.Area[0] != '_'
           && string.Equals(item.Href, MeshNodeLayoutAreas.BuildUrl(menuPath, item.Area),
               StringComparison.Ordinal)
           && !MeshNodeLayoutAreas.CanRenderArea(layout, item.Area);

    /// <summary>
    /// Default provider for the "Mesh" menu — mesh-level operations.
    /// </summary>
    private static IObservable<IReadOnlyCollection<NodeMenuItemDefinition>> DefaultMeshMenuProvider(
        LayoutAreaHost host, RenderingContext ctx)
        => GetMenuContext(host).Select(menuCtx =>
        {
            var (menuPath, _, menuNode, perms) = menuCtx;
            var items = ImmutableList.CreateBuilder<NodeMenuItemDefinition>();

            var create = CreateLayoutArea.GetMenuItem(menuPath, menuNode, perms);
            if (create != null) items.Add(create);

            var import = ImportLayoutArea.GetMenuItem(menuPath, perms);
            if (import != null) items.Add(import);

            var export = ExportLayoutArea.GetMenuItem(menuPath, perms);
            if (export != null) items.Add(export);

            return (IReadOnlyCollection<NodeMenuItemDefinition>)items.ToImmutable();
        });

    /// <summary>
    /// Shared node lookup: resolves the node being viewed, its name, and the user's permissions.
    /// Reads the OWN MeshNode via the canonical <c>MeshNodeReference</c> reducer (per
    /// <c>Doc/Architecture/AsynchronousCalls.md</c> — never <c>GetStream&lt;MeshNode&gt;().FirstOrDefault</c>).
    /// The result is a <b>live</b> stream: it re-emits on node content changes and — via the
    /// <c>CombineLatest</c> with
    /// <see cref="MeshWeaver.Mesh.HubPermissionExtensions.GetEffectivePermissions(MeshWeaver.Messaging.IMessageHub, string)"/> — on
    /// permission changes (the access-race fix).
    ///
    /// <para>🚨 The menu targets the node <b>being viewed</b> (<paramref name="host"/>'s own hub
    /// path), NEVER a satellite's owner. The old code retargeted a satellite's menu to
    /// <c>own.MainNode</c>, so opening the node menu on a thread anchored under a user's home
    /// (<c>MainNode = {user}</c>) and hitting Delete posted
    /// <c>DeleteNodeRequest({user}, Recursive)</c> — deleting the entire partition root, not the
    /// thread (the catastrophic node-menu delete). Every per-node op (Edit/Move/Copy/Delete) now
    /// operates on <c>hubPath</c>: "delete this thread" deletes the thread. A hard guard
    /// (<see cref="MeshWeaver.Graph.Security.PartitionRootDeletionGuard"/>) additionally blocks
    /// deleting a user partition root even if some other caller targets it.</para>
    /// </summary>
    private static IObservable<(string menuPath, string nodeName, MeshNode? menuNode, Permission perms)>
        GetMenuContext(LayoutAreaHost host)
    {
        var hubPath = host.Hub.Address.ToString();

        // Hubs without a MeshDataSource registered (e.g., temporary scratch hubs,
        // hubs in startup before data context init, hubs past Started mid-dispose)
        // don't have the MeshNodeReference reducer — GetMeshNodeStream() throws
        // synchronously in those cases. Catch and emit a "no node" tuple so the
        // menu still renders (header, breadcrumb) without an effective MeshNode.
        var ownNodeStream = host.Workspace.GetMeshNodeStream()
            .Catch<MeshNode, Exception>(_ => Observable.Return<MeshNode>(null!));

        var menuContext = ownNodeStream
            .Select(own => (menuPath: hubPath, nodeName: own?.Name ?? "", menuNode: (MeshNode?)own));

        // 🔒 The node/mesh menu is an AUTHORING surface — it must fail CLOSED when logged out.
        // A logged-out (anonymous / virtual) visitor gets NO menu items, even on a public-read
        // node: they may still READ the content (a separate path), but every menu item is gated on
        // the viewer's effective Permission, and anonymous would otherwise pick up the public-read
        // grant (Read) and surface read-based items (Files, Versions). Force Permission.None for an
        // unauthenticated viewer so the whole menu drops — each item's null-guard already reacts to
        // it. Same anonymous/virtual test as PermissionEvaluator.ResolveUserId.
        var accessService = host.Hub.ServiceProvider.GetService<AccessService>();
        var viewerContext = accessService?.Context ?? accessService?.CircuitContext;
        var isAuthenticated = !string.IsNullOrEmpty(viewerContext?.ObjectId)
                              && viewerContext?.IsVirtual != true;

        var permsStream = isAuthenticated
            ? host.Hub.GetEffectivePermissions(hubPath)
            : Observable.Return(Permission.None);

        return menuContext
            .CombineLatest(permsStream,
                (ctx, perms) => (ctx.menuPath, ctx.nodeName, ctx.menuNode, perms));
    }

    /// <summary>
    /// Registers additional menu item providers for the "Node" menu (per-node operations).
    /// For mesh-level operations use <see cref="AddMeshMenuItems(MessageHubConfiguration, NodeMenuItemProvider[])"/>,
    /// or specify a context explicitly via <see cref="AddNodeMenuItems(MessageHubConfiguration, string, NodeMenuItemProvider[])"/>.
    /// </summary>
    public static MessageHubConfiguration AddNodeMenuItems(
        this MessageHubConfiguration config,
        params NodeMenuItemProvider[] providers)
        => config.AddNodeMenuItems(NodeMenuContext, providers);

    /// <summary>
    /// Registers additional menu item providers for a specific named menu context (e.g., "Node", "Mesh", "SidePanel").
    /// </summary>
    public static MessageHubConfiguration AddNodeMenuItems(
        this MessageHubConfiguration config,
        string menuContext,
        params NodeMenuItemProvider[] providers)
    {
        var existing = config.Get<NodeMenuProviderCollection>(menuContext)
            ?? new NodeMenuProviderCollection([]);
        var updated = existing.AddRange(providers);
        config = config.Set(updated, menuContext);

        // Track the context name so the renderer knows to evaluate it
        var contexts = config.Get<RegisteredMenuContexts>() ?? new(new HashSet<string>());
        config = config.Set(contexts.Add(menuContext));

        return config;
    }

    /// <summary>
    /// Registers additional static menu items for the "Node" menu (per-node operations).
    /// Each definition is wrapped in a trivial provider that always emits it.
    /// </summary>
    public static MessageHubConfiguration AddNodeMenuItems(
        this MessageHubConfiguration config,
        params NodeMenuItemDefinition[] items)
        => config.AddNodeMenuItems(NodeMenuContext, items);

    /// <summary>
    /// Registers additional static menu items for a specific named menu context.
    /// Each definition is wrapped in a trivial provider that always emits it.
    /// </summary>
    public static MessageHubConfiguration AddNodeMenuItems(
        this MessageHubConfiguration config,
        string menuContext,
        params NodeMenuItemDefinition[] items)
    {
        var providers = items.Select(item =>
        {
            IReadOnlyCollection<NodeMenuItemDefinition> single = [item];
            return new NodeMenuItemProvider((_, _) => Observable.Return(single));
        }).ToArray();
        return config.AddNodeMenuItems(menuContext, providers);
    }

    /// <summary>
    /// Registers additional menu item providers for the "Mesh" menu (mesh-level operations like Create, Import, Export).
    /// </summary>
    public static MessageHubConfiguration AddMeshMenuItems(
        this MessageHubConfiguration config,
        params NodeMenuItemProvider[] providers)
        => config.AddNodeMenuItems(MeshMenuContext, providers);

    /// <summary>
    /// Registers additional static menu items for the "Mesh" menu.
    /// </summary>
    public static MessageHubConfiguration AddMeshMenuItems(
        this MessageHubConfiguration config,
        params NodeMenuItemDefinition[] items)
        => config.AddNodeMenuItems(MeshMenuContext, items);

    /// <summary>
    /// Comparer for <see cref="NodeMenuItemDefinition"/> used by the per-context sorted sets.
    /// Primary key: <see cref="NodeMenuItemDefinition.Order"/> (ascending). Tiebreaker: <c>Label</c>
    /// then <c>Area</c> ordinal — both are needed so items with the same Order but different
    /// identity don't collide when the set dedupes on comparer equality.
    /// </summary>
    private static readonly IComparer<NodeMenuItemDefinition> MenuItemComparer =
        Comparer<NodeMenuItemDefinition>.Create((a, b) =>
        {
            var c = a.Order.CompareTo(b.Order);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Label, b.Label);
            if (c != 0) return c;
            return string.CompareOrdinal(a.Area, b.Area);
        });

    /// <summary>
    /// Builds one merged item stream per registered menu context. Within a context, every provider's
    /// reactive stream is combined via <see cref="Observable.CombineLatest{TSource, TResult}(IEnumerable{IObservable{TSource}}, Func{IList{TSource}, TResult})"/>
    /// so the merged set re-emits whenever <i>any</i> provider re-emits (e.g. permissions enrich).
    /// Each provider stream is <c>StartWith(empty)</c>-seeded so <c>CombineLatest</c> fires
    /// immediately instead of stalling on a slow provider, and wrapped so a faulting provider
    /// degrades to empty rather than crashing the whole menu. Items are inserted into an
    /// <see cref="ImmutableSortedSet{T}"/> keyed on <see cref="MenuItemComparer"/> — sorted on every
    /// add, no post-hoc OrderBy. Aggregates two sources:
    /// 1. Legacy delegate-based providers registered via <see cref="AddNodeMenuItems(MessageHubConfiguration, NodeMenuItemProvider[])"/>.
    /// 2. DI-registered <see cref="INodeMenuProvider"/> instances whose <see cref="INodeMenuProvider.Context"/>
    ///    identifies their target bucket — same pattern as <c>IAutocompleteProvider</c>.
    /// </summary>
    internal static IReadOnlyDictionary<string, IObservable<IReadOnlyCollection<NodeMenuItemDefinition>>>
        CollectMenuItemStreamsByContext(LayoutAreaHost host, RenderingContext ctx)
    {
        var config = host.Hub.Configuration;

        // The renderer must write every registered context (even empty ones) so a subscriber on
        // "$Menu:Node" never waits on an area no provider populates.
        var contexts = new HashSet<string> { "" };
        var registered = config.Get<RegisteredMenuContexts>()?.Contexts;
        if (registered != null) contexts.UnionWith(registered);

        var diProviders = host.Hub.ServiceProvider.GetServices<INodeMenuProvider>().ToList();

        // A DI-registered INodeMenuProvider self-registers its Context — so declaring a provider
        // with Context = "Sync" / "GitHub" makes that dropdown render without a separate
        // AddNodeMenuItems seed. The renderer writes the context's slot even when the provider
        // currently emits nothing (integration not configured), so the client can subscribe it.
        foreach (var provider in diProviders)
            if (provider.Context is { Length: > 0 } c)
                contexts.Add(c);

        // Contexts DECLARED BY DATA (design #1645): any context a UiContribution targets, plus
        // every top-bar menu key (a TopBar declaration's Area names a NEW context whose entries
        // arrive as contributions targeting that key). Snapshot at render time — this renderer
        // re-runs on every area render, so a freshly installed plugin's menu appears on the next
        // render; its ENTRIES then flow reactively through the context's contribution stream.
        var contributionCatalog = host.Hub.ServiceProvider.GetService<UiContributionCatalog>();
        if (contributionCatalog is not null)
            foreach (var (_, contribution) in contributionCatalog.Current)
            {
                if (contribution.Context is { Length: > 0 } declared)
                    contexts.Add(declared);
                if (contribution.Context == UiContribution.TopBarContext
                    && contribution.Area is { Length: > 0 } menuKey)
                    contexts.Add(menuKey);
            }

        var result = new Dictionary<string, IObservable<IReadOnlyCollection<NodeMenuItemDefinition>>>(StringComparer.Ordinal);
        foreach (var context in contexts)
        {
            var providerStreams = new List<IObservable<IReadOnlyCollection<NodeMenuItemDefinition>>>();

            // Legacy delegate-based providers — each context has its own provider collection.
            var legacyKey = context.Length == 0 ? null : context;
            var coll = config.Get<NodeMenuProviderCollection>(legacyKey);
            if (coll != null)
                foreach (var provider in coll.Providers)
                    providerStreams.Add(SafeProvider(provider(host, ctx), host, context));

            // DI-registered providers — routed to their declared Context.
            foreach (var provider in diProviders)
                if ((provider.Context ?? "") == context)
                    providerStreams.Add(SafeProvider(provider.GetItems(host, ctx), host, context));

            // Data-contributed entries (UiContribution nodes, design #1645) — the plugin-content
            // lane. Gated HERE, in compiled code, against the viewer's live permission stream and
            // the closed node-shape vocabulary; a contribution can only narrow its visibility.
            providerStreams.Add(SafeProvider(ContributionStream(host, context), host, context));

            result[context] = CombineProviderStreams(providerStreams);
        }
        return result;
    }

    /// <summary>
    /// The DATA-contributed slice of one menu context: every <see cref="UiContribution"/> node in
    /// the shared mesh-scoped catalog whose declared context matches, projected through the CLOSED
    /// gate vocabulary — the viewer's live effective permission (floored at Read; anonymous is
    /// already forced to <see cref="Permission.None"/> by <see cref="GetMenuContext"/>, so the
    /// whole slice fails closed), <c>AdminOnly</c> against the reactive
    /// <c>IsGlobalAdmin</c> stream, <c>ExcludePartitionRoot</c> and <c>ExcludeViewerHome</c>
    /// against the same predicates the built-in suppressions use, <c>SyncedOnly</c> against the
    /// node's <c>SyncBehavior</c>, and suffix-aware <c>NodeTypes</c> matching. Enforcement lives
    /// HERE, in compiled code — a contribution can only ever narrow its own visibility (#1645).
    /// </summary>
    private static IObservable<IReadOnlyCollection<NodeMenuItemDefinition>> ContributionStream(
        LayoutAreaHost host, string context)
    {
        var catalog = host.Hub.ServiceProvider.GetService<UiContributionCatalog>();
        if (catalog is null)
            return Observable.Return(EmptyItems);

        var adminStream = host.Hub.IsGlobalAdmin().StartWithInline(false);
        // The viewer's own partition key, for the ExcludeViewerHome gate. Captured on the render
        // turn — the same rule ViewerId() itself states, and the same value PinLayoutArea and
        // PresentationLayoutArea already read here.
        var viewerId = host.Hub.ServiceProvider.GetService<AccessService>().ViewerId();
        return catalog.Contributions
            .CombineLatest(GetMenuContext(host), adminStream,
                (contributions, menuCtx, isAdmin) => UiContributionProjection.ProjectMenu(
                    contributions, context, menuCtx.menuPath, menuCtx.menuNode, menuCtx.perms,
                    isAdmin, viewerId));
    }

    /// <summary>
    /// Best-effort wrap: a single broken provider must not crash the whole menu. The most common
    /// failure path is a transient throw on disposing/uninitialised hubs. On error we log and
    /// degrade that provider's slice to empty — the rest of the menu still renders.
    /// </summary>
    private static IObservable<IReadOnlyCollection<NodeMenuItemDefinition>> SafeProvider(
        IObservable<IReadOnlyCollection<NodeMenuItemDefinition>> source, LayoutAreaHost host, string context)
        => source.Catch<IReadOnlyCollection<NodeMenuItemDefinition>, Exception>(ex =>
        {
            host.Hub.ServiceProvider.GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(NodeMenuItemsExtensions))
                .LogWarning(ex, "Menu provider for context '{Context}' faulted; items skipped", context);
            return Observable.Return(EmptyItems);
        });

    /// <summary>
    /// Merges the provider streams for one context into a single sorted, deduped item stream.
    /// </summary>
    private static IObservable<IReadOnlyCollection<NodeMenuItemDefinition>> CombineProviderStreams(
        IReadOnlyList<IObservable<IReadOnlyCollection<NodeMenuItemDefinition>>> providerStreams)
    {
        if (providerStreams.Count == 0)
            return Observable.Return(EmptyItems);

        return providerStreams
            .Select(s => s.StartWithInline(EmptyItems))
            .CombineLatest(slices =>
            {
                var builder = ImmutableSortedSet.CreateBuilder(MenuItemComparer);
                foreach (var slice in slices)
                    if (slice != null)
                        foreach (var item in slice)
                            builder.Add(item);
                return (IReadOnlyCollection<NodeMenuItemDefinition>)builder.ToImmutable();
            });
    }

    /// <summary>
    /// Recursively sorts every nested <see cref="NodeMenuItemDefinition.Children"/> list by the same
    /// <see cref="MenuItemComparer"/> the top level uses, and drops grouping parents that have no
    /// surviving children.
    ///
    /// <para><b>Why the server and not each renderer.</b> The top-level merge sorts through an
    /// <see cref="ImmutableSortedSet{T}"/>, but that comparer never looks at <c>Children</c> — so before
    /// this, a submenu came out in whatever order it happened to be appended, and each of the four
    /// renderers would have had to re-sort it identically. Doing it once here means <c>Order</c> means the
    /// same thing at every depth, on every client.</para>
    ///
    /// <para><b>Why AFTER the overlay.</b> Nesting has TWO origins: a provider emitting
    /// <c>Children</c>, and a <c>MenuPresentation</c> catalog entry whose <c>Parent</c> moves an item
    /// under another (<see cref="MenuPresentationOverlay"/>). Normalizing before the overlay would sort
    /// and prune a tree that does not exist yet, and a grouping created purely by DATA would skip both
    /// rules. Running last gives one rule for both origins.</para>
    ///
    /// <para><b>Why empty groups are dropped.</b> Menu items are permission-filtered by the PROVIDER, not
    /// by this renderer (see <see cref="INodeMenuProvider.GetItems"/>) — a provider that gates each child
    /// individually can legitimately end up emitting a parent whose children all vanished for this viewer.
    /// Rendering that would give a submenu that opens onto nothing. Only a pure
    /// <see cref="NodeMenuItemDefinition.IsGroup"/> parent is pruned; a parent with a real navigable
    /// <c>Area</c> of its own survives, because it still has somewhere to go — which is also what keeps
    /// the overlay's documented "a dangling <c>Parent</c> leaves the entry top-level" behaviour intact.
    /// Pruning runs bottom-up, so a group whose only child was itself an emptied group disappears too.</para>
    /// </summary>
    // internal for unit testing (InternalsVisibleTo MeshWeaver.Graph.Test) — the composition with
    // MenuPresentationOverlay.Apply is the part worth pinning, and both halves are internal.
    internal static IReadOnlyCollection<NodeMenuItemDefinition> Normalize(
        IReadOnlyCollection<NodeMenuItemDefinition> items)
    {
        var result = ImmutableList.CreateBuilder<NodeMenuItemDefinition>();
        foreach (var item in items)
        {
            if (!item.HasChildren)
            {
                // A group that never had children (or lost them upstream) has nothing to open.
                if (item.IsGroup)
                    continue;
                result.Add(item);
                continue;
            }

            // OrderBy, not a sorted set: children are a LIST, and two children that compare equal are a
            // provider's business to emit, not ours to silently collapse.
            var children = Normalize([.. item.Children!.OrderBy(c => c, MenuItemComparer)]);
            if (children.Count == 0 && item.IsGroup)
                continue;
            result.Add(item with { Children = [.. children] });
        }
        return result.ToImmutable();
    }

    /// <summary>
    /// The <see cref="NodeMenuItemDefinition.Order"/> boundaries at which a menu context draws a
    /// section divider. The Node menu's three sections — edit/organize (10–18), content/history/sync
    /// (30–38), lifecycle (50) — are the bands every contributor already sorts into, which is how
    /// InstanceSync's "Synchronizations" (Order 36) lands in the middle section without knowing this
    /// table exists. Every other context is flat and declares nothing.
    ///
    /// <para><c>static readonly</c> here is the sanctioned shape: an immutable constant lookup
    /// initialised once and never written at runtime (AGENTS.md → "No static collections").</para>
    /// </summary>
    private static readonly ImmutableDictionary<string, ImmutableArray<int>> SectionBoundaries =
        ImmutableDictionary<string, ImmutableArray<int>>.Empty
            .Add(NodeMenuContext, [20, 40]);

    /// <summary>
    /// Inserts the section dividers into the FINISHED menu — after every provider has been merged,
    /// after the <see cref="MenuPresentationOverlay"/> has had its say, after
    /// <see cref="Normalize"/>.
    ///
    /// <para>🚨 <b>Why no provider may decide its own.</b> A provider sees only the items it emits
    /// itself, and it runs BEFORE two things that change the answer: the merge with every other
    /// provider (the DI-registered ones, the in-mesh per-NodeType delegates, and the data-contributed
    /// <c>UiContribution</c> slice), and the catalog overlay, which can HIDE any entry. So a
    /// provider-decided divider is wrong in both directions, and both are live:</para>
    /// <list type="bullet">
    /// <item><description>An admin hiding the last entry of a section through
    /// <c>Admin/Menu/Node</c> left the divider behind it — a rule with nothing on one side. Hiding
    /// entries is the whole point of the catalog, so this was reachable by design.</description></item>
    /// <item><description>On a viewer's OWN home every compiled section-1 entry is suppressed
    /// (Edit/Move/Copy/Delete by the protected-root rule, Pin and Presentation because you are not
    /// your own bookmark), so the old code emitted no divider at 20 — and a contributed or
    /// DI-provided entry in that band then ran straight into Files with no rule between
    /// them.</description></item>
    /// </list>
    ///
    /// <para>Derivation, once, on the final list: two adjacent entries in DIFFERENT sections get one
    /// divider between them. That is correct for an empty middle band (one divider, never two), it
    /// can never produce a leading or trailing rule (a divider only ever goes BETWEEN two surviving
    /// entries), and it needs no bookkeeping from anyone who contributes an item.</para>
    ///
    /// <para>In a banded context an INCOMING <c>_separator</c> is dropped rather than kept: the
    /// derivation is the single source of truth there, and a provider that still emits one (an
    /// in-mesh delegate this build cannot recompile) must not be able to reintroduce the defect.
    /// A flat context keeps the dividers its providers declare, minus the dangling shapes — never
    /// leading, never doubled, never trailing.</para>
    /// </summary>
    // internal for unit testing (InternalsVisibleTo MeshWeaver.Graph.Test).
    internal static IReadOnlyList<NodeMenuItemDefinition> WithSectionDividers(
        IReadOnlyList<NodeMenuItemDefinition> items, string context)
    {
        var boundaries = SectionBoundaries.TryGetValue(context, out var declared)
            ? declared
            : ImmutableArray<int>.Empty;

        var result = ImmutableList.CreateBuilder<NodeMenuItemDefinition>();
        NodeMenuItemDefinition? previous = null;
        foreach (var item in items)
        {
            if (item.Area == NodeMenuItemDefinition.SeparatorArea)
            {
                if (!boundaries.IsEmpty
                    || previous is null
                    || previous.Area == NodeMenuItemDefinition.SeparatorArea)
                    continue;
                result.Add(item);
                previous = item;
                continue;
            }

            if (previous is not null
                && SectionOf(previous.Order, boundaries) != SectionOf(item.Order, boundaries))
                result.Add(new NodeMenuItemDefinition(
                    "", NodeMenuItemDefinition.SeparatorArea,
                    Order: FirstBoundaryCrossed(previous.Order, item.Order, boundaries)));

            result.Add(item);
            previous = item;
        }

        // A flat context's last declared divider has nothing under it once the entries below it
        // were filtered away.
        if (result.Count > 0 && result[^1].Area == NodeMenuItemDefinition.SeparatorArea)
            result.RemoveAt(result.Count - 1);

        return result.ToImmutable();
    }

    /// <summary>Which section an <see cref="NodeMenuItemDefinition.Order"/> falls in — the count of
    /// boundaries at or below it. Zero for every item in a context that declares none, which is what
    /// makes the derivation a no-op there.</summary>
    private static int SectionOf(int order, ImmutableArray<int> boundaries)
    {
        var section = 0;
        foreach (var boundary in boundaries)
            if (order >= boundary)
                section++;
        return section;
    }

    /// <summary>The first boundary strictly between two orders — the divider's own
    /// <see cref="NodeMenuItemDefinition.Order"/>, so it reads the way the bands are documented even
    /// when a whole section in between is empty.</summary>
    private static int FirstBoundaryCrossed(int previousOrder, int order, ImmutableArray<int> boundaries)
    {
        foreach (var boundary in boundaries)
            if (previousOrder < boundary && order >= boundary)
                return boundary;
        return order;
    }

    /// <summary>
    /// Sequence equality over a menu slice so <c>DistinctUntilChanged</c> suppresses redundant
    /// re-renders when an upstream stream re-emits an identical item set (e.g. the synced
    /// AccessAssignment query re-publishes the same snapshot). <see cref="NodeMenuItemDefinition"/>
    /// is a record (value equality), so <c>SequenceEqual</c> compares item-by-item.
    /// </summary>
    private sealed class MenuItemsSequenceComparer : IEqualityComparer<IReadOnlyCollection<NodeMenuItemDefinition>>
    {
        public static readonly MenuItemsSequenceComparer Instance = new();

        public bool Equals(IReadOnlyCollection<NodeMenuItemDefinition>? x, IReadOnlyCollection<NodeMenuItemDefinition>? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null || x.Count != y.Count) return false;
            return x.SequenceEqual(y);
        }

        public int GetHashCode(IReadOnlyCollection<NodeMenuItemDefinition> obj)
        {
            var hash = new HashCode();
            foreach (var item in obj) hash.Add(item);
            return hash.ToHashCode();
        }
    }
}

/// <summary>
/// Internal holder for accumulated menu item providers, stored via config.Set.
/// </summary>
internal record NodeMenuProviderCollection(IReadOnlyList<NodeMenuItemProvider> Providers)
{
    public NodeMenuProviderCollection AddRange(IEnumerable<NodeMenuItemProvider> newProviders)
        => new(Providers.Concat(newProviders).ToList());
}

/// <summary>
/// Tracks registered named menu contexts so the renderer knows which to evaluate.
/// </summary>
internal record RegisteredMenuContexts(HashSet<string> Contexts)
{
    public RegisteredMenuContexts Add(string context)
        => new(new HashSet<string>(Contexts) { context });
}
