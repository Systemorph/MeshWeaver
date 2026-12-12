using System;
using MeshWeaver.Domain;
using MeshWeaver.Graph.Security;
using MeshWeaver.Layout;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// The PURE projection of <see cref="UiContribution"/> data into menu entries — the compiled
/// enforcement point of the closed gate vocabulary (#1645). Kept side-effect-free (no hub, no
/// streams) so the security-relevant logic is unit-testable the way
/// <c>MenuPresentationOverlay</c> is: the reactive aggregators only COMPOSE the live inputs
/// (viewer permissions, admin stream, node stream) and hand them here.
/// </summary>
internal static class UiContributionProjection
{
    /// <summary>
    /// Projects the catalog into one node/mesh-menu context's entries. Gates, all enforced here:
    /// context match, a non-empty Area, the viewer's effective permission (floored at
    /// <see cref="Permission.Read"/> — an anonymous viewer arrives with
    /// <see cref="Permission.None"/> and gets nothing), and the whole node-shape vocabulary via
    /// <see cref="PassesNodeGates"/> (<c>AdminOnly</c>, <c>ExcludePartitionRoot</c>,
    /// <c>ExcludeViewerHome</c>, <c>SyncedOnly</c>, suffix-aware <c>NodeTypes</c>). An
    /// <see cref="UiContribution.AppSettingsContext"/> entry additionally passes only on its
    /// <see cref="UiContribution.Host"/> (<see cref="IsHost"/>) and links to its area on
    /// <see cref="AppSettingsAddress"/> — the hub its settings tab embeds (#6814).
    /// </summary>
    public static IReadOnlyCollection<NodeMenuItemDefinition> ProjectMenu(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string context,
        string menuPath,
        MeshNode? menuNode,
        Permission perms,
        bool isAdmin,
        string? viewerId = null)
    {
        List<NodeMenuItemDefinition>? items = null;
        foreach (var (node, contribution) in contributions)
        {
            if ((contribution.Context ?? UiContribution.NodeContext) != context)
                continue;
            if (contribution.Area is not { Length: > 0 } area)
                continue;
            // 🚨 An AppSettings entry belongs to ONE host app (#6814): it surfaces only when the
            // anchoring node IS that host — the same rule ProjectNodeSettingsTabs applies — and it
            // opens its area on the declared Address (the module's own hub, inside the
            // contribution's partition), never on whatever node the menu happens to render for.
            // Without this every node in the mesh listed every app's settings, rebased onto itself.
            string? target = null;
            if (contribution.Context == UiContribution.AppSettingsContext)
            {
                if (!IsHost(contribution.Host, menuPath))
                    continue;
                target = AppSettingsAddress(contribution, node.Path, menuPath);
                if (target is null)
                    continue;
            }
            // An AppTab entry belongs to ONE host app as well: as a menu it surfaces only on that host,
            // and it opens the area its tab embeds (the declared Address, else the contribution's partition root — the Store lane's rule).
            if (contribution.Context == UiContribution.AppTabContext)
            {
                if (!IsHost(contribution.Host, menuPath))
                    continue;
                target = AppSettingsAddress(contribution, node.Path, AppTabDefaultAddress(node.Path) ?? menuPath);
                if (target is null)
                    continue;
            }
            var required = RequiredPermissionFloor(contribution);
            if (!perms.HasFlag(required))
                continue;
            if (!PassesNodeGates(contribution.Gates, menuPath, menuNode, isAdmin, viewerId))
                continue;

            (items ??= []).Add(new NodeMenuItemDefinition(
                contribution.Label ?? area,
                area,
                contribution.Icon,
                required,
                contribution.Order,
                // A declared Href wins (catalog-style links), resolved through ResolveHref:
                // the {node} token is substituted with the anchoring node and the result must be
                // portal-INTERNAL, else the entry falls back to the derived area URL — narrowing,
                // never widening (#1645). Otherwise the entry opens its area on the anchoring
                // node, like every built-in node-menu item — or, for an AppSettings entry, on the
                // hub its tab embeds (the declared Address, else the host itself).
                Href: ResolveHref(contribution.Href, menuPath)
                      ?? MeshNodeLayoutAreas.BuildUrl(target ?? menuPath, area),
                Tooltip: contribution.Tooltip)
                { LabelKey = contribution.LabelKey, TooltipKey = contribution.TooltipKey });
        }
        return items ?? (IReadOnlyCollection<NodeMenuItemDefinition>)[];
    }

    /// <summary>
    /// Projects the catalog into the global settings tabs. The settings surface has no node to
    /// bind <see cref="UiContribution.RequiredPermission"/> to; the gates here are "authenticated
    /// viewer" (enforced by the CALLER, which returns an empty stream for anonymous) and
    /// <c>AdminOnly</c>. The tab's content is the contributed layout AREA embedded generically —
    /// contributions never introduce a render surface.
    /// </summary>
    public static IReadOnlyList<GlobalSettingsMenuItemDefinition> ProjectSettingsTabs(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        bool isAdmin)
    {
        var items = new List<GlobalSettingsMenuItemDefinition>();
        foreach (var (node, contribution) in contributions)
        {
            if (contribution.Context != UiContribution.SettingsContext)
                continue;
            if (contribution.Area is not { Length: > 0 } area)
                continue;
            if (contribution.Gates?.AdminOnly == true && !isAdmin)
                continue;
            items.Add(new GlobalSettingsMenuItemDefinition(
                // The node id (= the trailing path segment) keeps the tab's /GlobalSettings/{Id}
                // deep link stable when a compiled tab migrates to a same-named seeded contribution.
                Id: node.Id is { Length: > 0 } id ? id : area,
                Label: contribution.Label ?? area,
                // Embed INTO the pane's stack so the contributed tab inherits the same
                // padding/scroll container every compiled tab renders in.
                ContentBuilder: (h, stack) => stack.WithView(Controls.LayoutArea(h.Hub.Address, area)),
                Group: contribution.Group,
                // Icon.Parse is the platform's TOTAL string→Icon conversion (Fluent name, SVG,
                // URL, emoji→text) — the NavMenu renderer expects Icon objects here.
                GroupIcon: Icon.Parse(contribution.GroupIcon),
                Icon: Icon.Parse(contribution.Icon),
                Order: contribution.Order)
                { LabelKey = contribution.LabelKey, GroupKey = contribution.GroupKey });
        }
        return items;
    }

    /// <summary>
    /// Projects the catalog into the PER-NODE settings tabs
    /// (<c>/{nodePath}/Settings/{Id}</c>) — the lane the global settings surface has had since WS7
    /// slice 2 and this one did not, which is why every remaining compiled tab was stuck
    /// (#3055). Same closed vocabulary, same "narrow only" property; the differences are the ones
    /// the surface itself forces:
    ///
    /// <list type="bullet">
    /// <item><description>It answers a DIFFERENT context key
    /// (<see cref="UiContribution.NodeSettingsContext"/>) — see that constant for why the two
    /// surfaces are not one key.</description></item>
    /// <item><description>🚨 It does NOT filter on the viewer's permission and takes none. It
    /// carries <see cref="UiContribution.RequiredPermission"/> onto the definition and lets
    /// <c>SettingsMenuItemsExtensions.FilterByPermission</c> apply it at the render fold, against
    /// the LATEST permission value. Filtering here would bake a permission SNAPSHOT into a
    /// long-lived provider stream — the #1962 defect, where a chain built on an early
    /// <see cref="Permission.None"/> seed stays subscribed and later re-renders the menu with
    /// every entitled tab silently missing. The floor is still applied (an entry that demands
    /// nothing demands <see cref="Permission.Read"/>), so an anonymous viewer, who reaches the
    /// fold as <see cref="Permission.None"/>, gets nothing.</description></item>
    /// <item><description>It carries <see cref="UiContribution.Keywords"/> through to
    /// <see cref="SettingsMenuItemDefinition.Keywords"/>, so a migrated tab keeps answering the
    /// settings SEARCH box. Without it, migrating a tab removes it from search silently.</description></item>
    /// <item><description>The node-shape gates apply, because unlike the global surface this one
    /// HAS an anchoring node.</description></item>
    /// </list>
    /// </summary>
    /// <param name="contributions">The live catalog slice.</param>
    /// <param name="menuPath">The path of the node whose settings page is being rendered.</param>
    /// <param name="menuNode">That node, or null when it could not be resolved.</param>
    /// <param name="isAdmin">The viewer's live platform-admin answer.</param>
    /// <param name="viewerId">The viewer's own partition key, for <c>ExcludeViewerHome</c>.</param>
    public static IReadOnlyList<SettingsMenuItemDefinition> ProjectNodeSettingsTabs(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string menuPath,
        MeshNode? menuNode,
        bool isAdmin,
        string? viewerId)
    {
        var items = new List<SettingsMenuItemDefinition>();
        foreach (var (node, contribution) in contributions)
        {
            // An AppSettings tab belongs to ONE host app: it joins this page only when the page IS
            // that host. Any other context but NodeSettings is not this lane's.
            var isAppSettings = contribution.Context == UiContribution.AppSettingsContext;
            if (isAppSettings)
            {
                if (!IsHost(contribution.Host, menuPath))
                    continue;
            }
            else if (contribution.Context != UiContribution.NodeSettingsContext)
                continue;
            if (contribution.Area is not { Length: > 0 } area)
                continue;
            if (!PassesNodeGates(contribution.Gates, menuPath, menuNode, isAdmin, viewerId))
                continue;
            // An app-settings tab may embed its module's own hub — inside its partition only.
            string? address = null;
            if (isAppSettings && contribution.Address is { Length: > 0 })
            {
                address = AppSettingsAddress(contribution, node.Path, menuPath);
                if (address is null)
                    continue;
            }

            items.Add(new SettingsMenuItemDefinition(
                // The node id (= the trailing path segment) keeps the tab's /Settings/{Id} deep
                // link stable when a compiled tab migrates to a same-named seeded contribution.
                Id: node.Id is { Length: > 0 } id ? id : area,
                Label: contribution.Label ?? area,
                // Embed INTO the pane's stack so a contributed tab inherits the same
                // padding/scroll container every compiled tab renders in. The node argument is
                // deliberately unused: the area renders on the anchoring node's OWN hub, so it
                // resolves that node the same way every other layout area does.
                ContentBuilder: (h, stack, _) => stack.WithView(Controls.LayoutArea(
                    address is null ? h.Hub.Address : (object)(Address)address, area)),
                Group: contribution.Group,
                // Icon.Parse is the platform's TOTAL string→Icon conversion (Fluent name, SVG,
                // URL, emoji→text) — the NavMenu renderer expects Icon objects here.
                Icon: Icon.Parse(contribution.Icon),
                GroupIcon: Icon.Parse(contribution.GroupIcon),
                Order: contribution.Order,
                RequiredPermission: RequiredPermissionFloor(contribution),
                Keywords: contribution.Keywords)
                { LabelKey = contribution.LabelKey, GroupKey = contribution.GroupKey });
        }
        return items;
    }

    /// <summary>
    /// Projects the catalog's <see cref="UiContribution.InboxContext"/> entries into the areas the unified inbox of the
    /// user at <paramref name="userPath"/> embeds above its list, in <see cref="UiContribution.Order"/>: the closed
    /// node-shape gates against the USER node, the partition rule of every embedding contribution
    /// (<see cref="IsInContributorsPartition"/>) and the permission floor, carried for the live filter
    /// (<see cref="FilterInboxAreas"/>). 🚨 While the node is not known, an entry whose gates need its SHAPE
    /// (<c>ExcludePartitionRoot</c>, <c>SyncedOnly</c>, <c>NodeTypes</c>) is held back — a missing node narrows, never
    /// widens. The id is the contribution's full path, URL-safe, so two packages' <c>Inbox/Status</c> never share a
    /// slot. A null address means the user node's own hub. Pure.
    /// </summary>
    /// <param name="contributions">The catalog snapshot.</param>
    /// <param name="userPath">The inbox's user node.</param>
    /// <param name="userNode">That node, or null while it loads.</param>
    /// <param name="isAdmin">Whether the viewer is a platform admin.</param>
    /// <param name="viewerId">The viewer's id, for the viewer-home gate.</param>
    public static IReadOnlyList<(string Id, string? Address, string Area, int Order, Permission RequiredPermission)> ProjectInboxAreas(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string userPath,
        MeshNode? userNode,
        bool isAdmin,
        string? viewerId)
        => ProjectUserHomeAreas(UiContribution.InboxContext, contributions, userPath, userNode, isAdmin, viewerId);

    /// <summary>
    /// Projects the catalog's <see cref="UiContribution.HomeContext"/> entries into the cards the START PAGE of the
    /// user at <paramref name="userPath"/> embeds under its heading — exactly the rules of
    /// <see cref="ProjectInboxAreas"/> (node-shape gates against the user node, held back while it is unknown; the
    /// partition rule; the permission floor for <see cref="FilterInboxAreas"/>; a URL-safe id per contribution
    /// path). Pure.
    /// </summary>
    /// <param name="contributions">The catalog snapshot.</param>
    /// <param name="userPath">The home's user node.</param>
    /// <param name="userNode">That node, or null while it loads.</param>
    /// <param name="isAdmin">Whether the viewer is a platform admin.</param>
    /// <param name="viewerId">The viewer's id, for the viewer-home gate.</param>
    public static IReadOnlyList<(string Id, string? Address, string Area, int Order, Permission RequiredPermission)> ProjectHomeAreas(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string userPath,
        MeshNode? userNode,
        bool isAdmin,
        string? viewerId)
        // 🚨 A SyncedOnly entry never shows on the start page. The home's sync state is DATA (the user node's
        // SyncBehavior) that the start page does not wait for — the cards are a template — so the lane
        // narrows instead of guessing: a gate it cannot decide hides the entry, never widens it.
        => ProjectUserHomeAreas(UiContribution.HomeContext,
            [.. contributions.Where(c => c.Content.Gates?.SyncedOnly != true)], userPath, userNode, isAdmin, viewerId);

    /// <summary>The shared projection of an EMBEDDING context anchored on a user node (Inbox, Home). Pure.</summary>
    private static IReadOnlyList<(string Id, string? Address, string Area, int Order, Permission RequiredPermission)> ProjectUserHomeAreas(
        string context,
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string userPath,
        MeshNode? userNode,
        bool isAdmin,
        string? viewerId)
    {
        var areas = new List<(string Id, string? Address, string Area, int Order, Permission RequiredPermission)>();
        foreach (var (node, contribution) in contributions)
        {
            if (contribution.Context != context)
                continue;
            if (contribution.Area is not { Length: > 0 } area)
                continue;
            if (userNode is null && NeedsNodeShape(contribution.Gates))
                continue;
            if (!PassesNodeGates(contribution.Gates, userPath, userNode, isAdmin, viewerId))
                continue;
            var address = contribution.Address is { Length: > 0 } declared ? declared.Trim('/') : null;
            if (address is not null && !IsInContributorsPartition(address, node.Path))
                continue;
            var id = System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(node.Path ?? area));
            areas.Add((id, address, area, contribution.Order, RequiredPermissionFloor(contribution)));
        }
        return [.. areas.OrderBy(a => a.Order).ThenBy(a => a.Id, StringComparer.Ordinal)];
    }

    /// <summary>The projected inbox areas the viewer's LIVE permissions on the user node allow (at least Read each). Pure.</summary>
    /// <param name="areas">The projected areas.</param>
    /// <param name="permissions">The viewer's effective permissions on the user node.</param>
    public static IReadOnlyList<(string Id, string? Address, string Area, int Order, Permission RequiredPermission)> FilterInboxAreas(
        IReadOnlyList<(string Id, string? Address, string Area, int Order, Permission RequiredPermission)> areas, Permission permissions)
        => [.. areas.Where(a => permissions.HasFlag(a.RequiredPermission))];

    /// <summary>The projected start-page cards the viewer may see: Read on the user node ALWAYS, plus whatever
    /// the contribution declares on top — a permission set holding the declared mask but not Read (Sync alone,
    /// say) shows nothing. Pure.</summary>
    /// <param name="areas">The projected cards.</param>
    /// <param name="permissions">The viewer's effective permissions on the user node.</param>
    public static IReadOnlyList<(string Id, string? Address, string Area, int Order, Permission RequiredPermission)> FilterHomeAreas(
        IReadOnlyList<(string Id, string? Address, string Area, int Order, Permission RequiredPermission)> areas, Permission permissions)
        => permissions.HasFlag(Permission.Read) ? FilterInboxAreas(areas, permissions) : [];

    /// <summary>One projected <see cref="UiContribution.FileContext"/> entry, before the live gates.</summary>
    /// <param name="Id">URL-safe id from the contribution's path.</param>
    /// <param name="Label">The declared label (the caller localizes <paramref name="LabelKey"/>).</param>
    /// <param name="LabelKey">The declared label key, or null.</param>
    /// <param name="Icon">The declared icon, or null.</param>
    /// <param name="Href">The resolved, portal-internal href.</param>
    /// <param name="Order">The sort order.</param>
    /// <param name="RequiredPermission">The floor on the node that holds the file.</param>
    /// <param name="AccessAddress">The address the viewer must be able to read (RequireAddressAccess), or null.</param>
    public sealed record FileActionEntry(
        string Id, string Label, string? LabelKey, string? Icon, string Href, int Order,
        Permission RequiredPermission, string? AccessAddress);

    /// <summary>The token a File action's <see cref="UiContribution.Href"/> carries for the file's reference.</summary>
    internal const string FileToken = "{file}";

    /// <summary>
    /// The reference a <see cref="FileToken"/> stands for — <c>{node}/{collection}/{path}</c>, slashes
    /// trimmed — the shape the platform's content resolver reads. Pure.
    /// </summary>
    /// <param name="nodePath">The node that holds the collection.</param>
    /// <param name="collection">The collection name.</param>
    /// <param name="filePath">The file's path in the collection.</param>
    public static string FileReference(string nodePath, string collection, string filePath)
        => $"{nodePath.Trim('/')}/{collection.Trim('/')}/{filePath.Trim('/')}";

    /// <summary>
    /// Projects the catalog's <see cref="UiContribution.FileContext"/> entries into the actions offered
    /// on ONE file. Gates, all enforced here: the context, a declared Href that resolves portal-internal
    /// once <c>{file}</c> and <c>{node}</c> are substituted (both URL-escaped), the file's extension
    /// against <see cref="UiContributionGates.FileExtensions"/>, <c>AdminOnly</c> and
    /// <c>ExcludeViewerHome</c> against the holding node's path, and the partition rule on a declared
    /// <see cref="UiContribution.Address"/>. 🚨 A gate that needs the holding node's SHAPE drops the
    /// entry — this lane never reads that node, so missing evidence narrows. The permission floor and the
    /// address probe are carried for the live fold. Pure.
    /// </summary>
    /// <param name="contributions">The catalog snapshot.</param>
    /// <param name="nodePath">The node that holds the collection.</param>
    /// <param name="collection">The collection name.</param>
    /// <param name="filePath">The file's path in the collection.</param>
    /// <param name="isAdmin">Whether the viewer is a platform admin.</param>
    /// <param name="viewerId">The viewer's id, for the viewer-home gate.</param>
    public static IReadOnlyList<FileActionEntry> ProjectFileActions(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string nodePath,
        string collection,
        string filePath,
        bool isAdmin,
        string? viewerId)
    {
        var extension = System.IO.Path.GetExtension(filePath);
        var reference = Uri.EscapeDataString(FileReference(nodePath, collection, filePath));
        var actions = new List<FileActionEntry>();
        foreach (var (node, contribution) in contributions)
        {
            if (contribution.Context != UiContribution.FileContext)
                continue;
            if (contribution.Href is not { Length: > 0 } template)
                continue;
            var gates = contribution.Gates;
            if (gates?.FileExtensions is { Count: > 0 } extensions
                && !extensions.Any(e => string.Equals(NormalizeExtension(e), extension, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (NeedsNodeShape(gates))
                continue;
            if (!PassesNodeGates(gates, nodePath, menuNode: null, isAdmin, viewerId))
                continue;
            var address = contribution.Address is { Length: > 0 } declared ? declared.Trim('/') : null;
            if (address is not null && !IsInContributorsPartition(address, node.Path))
                continue;
            if (gates?.RequireAddressAccess == true && address is null)
                continue;
            var href = ResolveHref(template.Replace(FileToken, reference, StringComparison.Ordinal), nodePath);
            if (href is null)
                continue;
            var id = System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(node.Path ?? template));
            actions.Add(new FileActionEntry(
                id,
                contribution.Label ?? node.Name ?? node.Id ?? template,
                contribution.LabelKey,
                contribution.Icon,
                href,
                contribution.Order,
                RequiredPermissionFloor(contribution),
                gates?.RequireAddressAccess == true ? address : null));
        }
        return [.. actions.OrderBy(a => a.Order).ThenBy(a => a.Id, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The File actions the viewer's LIVE permissions on the holding node allow: none without Read, else
    /// those whose floor the viewer holds. Pure.
    /// </summary>
    /// <param name="actions">The projected actions.</param>
    /// <param name="permissions">The viewer's effective permissions on the node that holds the file.</param>
    public static IReadOnlyList<FileActionEntry> FilterFileActions(IReadOnlyList<FileActionEntry> actions, Permission permissions)
        => permissions.HasFlag(Permission.Read) ? [.. actions.Where(a => permissions.HasFlag(a.RequiredPermission))] : [];

    private static string NormalizeExtension(string extension)
    {
        var trimmed = extension.Trim();
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    /// <summary>Whether <paramref name="gates"/> can only be decided on the anchoring node's SHAPE. Pure.</summary>
    private static bool NeedsNodeShape(UiContributionGates? gates)
        => gates is not null && (gates.ExcludePartitionRoot || gates.SyncedOnly || gates.NodeTypes is { Count: > 0 });

    /// <summary>
    /// Projects the catalog's <see cref="UiContribution.ProfileContext"/> entries into profile-page
    /// sections for the user node at <paramref name="userPath"/>. Same gates as every other
    /// projection (the closed node-shape vocabulary against the USER node; the permission floor of
    /// <see cref="Permission.Read"/>, applied later against the viewer's latest permissions by
    /// <c>ProfileSectionsExtensions.FilterByPermission</c>). The body embeds
    /// <see cref="UiContribution.Area"/> of <see cref="UiContribution.Address"/> — the user node's
    /// own hub when no address is declared — through <see cref="LayoutAreaControl"/>, so the
    /// contributing module renders its own view, in the viewer's context, with its own access
    /// checks. The section id is the contribution node's id (its trailing path segment).
    /// </summary>
    /// <param name="contributions">The catalog snapshot.</param>
    /// <param name="userPath">The user node the profile page edits.</param>
    /// <param name="userNode">That node, for the node-shape gates (null while it loads).</param>
    /// <param name="isAdmin">Whether the viewer is a platform admin.</param>
    /// <param name="viewerId">The viewer's id, for the viewer-home gate.</param>
    public static IReadOnlyList<ProfileSectionDefinition> ProjectProfileSections(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string userPath,
        MeshNode? userNode,
        bool isAdmin,
        string? viewerId)
    {
        var sections = new List<ProfileSectionDefinition>();
        foreach (var (node, contribution) in contributions)
        {
            if (contribution.Context != UiContribution.ProfileContext)
                continue;
            if (contribution.Area is not { Length: > 0 } area)
                continue;
            if (!PassesNodeGates(contribution.Gates, userPath, userNode, isAdmin, viewerId))
                continue;

            var address = contribution.Address is { Length: > 0 } declared ? declared.Trim('/') : null;
            if (address is not null && !IsInContributorsPartition(address, node.Path))
                continue;
            sections.Add(new ProfileSectionDefinition(
                Id: node.Id is { Length: > 0 } id ? id : area,
                Title: contribution.Label ?? area,
                ContentBuilder: (host, _) => Controls.LayoutArea(
                    address is null ? host.Hub.Address : (object)(Address)address, area),
                Order: contribution.Order,
                RequiredPermission: RequiredPermissionFloor(contribution),
                Icon: contribution.Icon is { Length: > 0 } ? Icon.Parse(contribution.Icon) : null)
            { TitleKey = contribution.LabelKey });
        }
        return sections;
    }

    /// <summary>
    /// Projects the catalog's <see cref="UiContribution.PersonAppContext"/> entries into TABS of the
    /// person app for the user node at <paramref name="userPath"/> — the data twin of
    /// <c>PersonApp.AddPersonAppTab</c>, and the surface an in-app extension appears on inside the
    /// person app (<c>Doc/Architecture/InAppExtensions</c>). The caller renders these ONLY on the
    /// viewer's own user root; this projection applies the rest of the vocabulary:
    /// <list type="bullet">
    /// <item><description>the closed node-shape gates against the USER node;</description></item>
    /// <item><description>the partition rule of an embedding contribution
    /// (<see cref="IsInContributorsPartition"/>) — an address outside the contribution's own
    /// partition drops the entry;</description></item>
    /// <item><description>the permission floor, carried onto the definition and applied at the
    /// render fold against the LATEST permissions (never baked in here — #1962).</description></item>
    /// </list>
    /// <see cref="UiContributionGates.RequireAddressAccess"/> needs a LIVE read the pure projection
    /// cannot make, so it is returned as <c>AccessAddress</c> — the path the caller must see the
    /// viewer holding Read on before the tab shows; null when the entry demands no such probe.
    /// </summary>
    /// <param name="contributions">The catalog snapshot.</param>
    /// <param name="userPath">The user node whose person app is being rendered.</param>
    /// <param name="userNode">That node, for the node-shape gates (null while it loads).</param>
    /// <param name="isAdmin">Whether the viewer is a platform admin.</param>
    /// <param name="viewerId">The viewer's id, for the viewer-home gate.</param>
    public static IReadOnlyList<(SettingsMenuItemDefinition Tab, string? AccessAddress)> ProjectPersonAppTabs(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string userPath,
        MeshNode? userNode,
        bool isAdmin,
        string? viewerId)
    {
        var tabs = new List<(SettingsMenuItemDefinition, string?)>();
        foreach (var (node, contribution) in contributions)
        {
            if (contribution.Context != UiContribution.PersonAppContext)
                continue;
            if (contribution.Area is not { Length: > 0 } area)
                continue;
            if (!PassesNodeGates(contribution.Gates, userPath, userNode, isAdmin, viewerId))
                continue;

            var address = contribution.Address is { Length: > 0 } declared ? declared.Trim('/') : null;
            if (address is not null && !IsInContributorsPartition(address, node.Path))
                continue;
            var tab = new SettingsMenuItemDefinition(
                Id: node.Id is { Length: > 0 } id ? id : area,
                Label: contribution.Label ?? area,
                // Embed INTO the pane's stack, like every contributed settings tab; the area renders
                // on the declared hub (the extension's own) in the viewer's context, with its own
                // access checks — or on the user node's hub when no address is declared.
                ContentBuilder: (h, stack, _) => stack.WithView(Controls.LayoutArea(
                    address is null ? h.Hub.Address : (object)(Address)address, area)),
                Group: contribution.Group,
                Icon: Icon.Parse(contribution.Icon),
                GroupIcon: Icon.Parse(contribution.GroupIcon),
                Order: contribution.Order,
                RequiredPermission: RequiredPermissionFloor(contribution),
                Keywords: contribution.Keywords)
                { LabelKey = contribution.LabelKey, GroupKey = contribution.GroupKey };
            tabs.Add((tab, contribution.Gates?.RequireAddressAccess == true ? address : null));
        }
        return tabs;
    }

    /// <summary>
    /// Projects the catalog's <see cref="UiContribution.AppTabContext"/> entries into the tabs the catalog
    /// app on <paramref name="hostPath"/> appends after its own categories. Gates: the context, a non-empty
    /// Area, the entry's <see cref="UiContribution.Host"/> naming this node (<see cref="IsHost"/>), the
    /// closed node-shape vocabulary against the host node (an entry whose gates need the node's shape is
    /// held back while it is unknown — narrowing, never widening), and the partition rule on the embedded
    /// address. The address is the declared <see cref="UiContribution.Address"/>, else the contribution's
    /// partition root (the Store's AppTabs lane, the same context, reads it so). The tab id is the contribution node's id. The permission floor
    /// (<see cref="AppTab.RequiredPermission"/>) and <see cref="UiContributionGates.RequireAddressAccess"/>
    /// (<see cref="AppTab.RequireAddressAccess"/>) are returned for the caller to apply against the
    /// viewer's LIVE answers. Ordered by <see cref="UiContribution.Order"/>, then id. Pure.
    /// </summary>
    /// <param name="contributions">The catalog snapshot.</param>
    /// <param name="hostPath">The node whose catalog app is being rendered.</param>
    /// <param name="hostNode">That node, for the node-shape gates (null while it loads).</param>
    /// <param name="isAdmin">Whether the viewer is a platform admin.</param>
    /// <param name="viewerId">The viewer's id, for the viewer-home gate.</param>
    public static IReadOnlyList<AppTab> ProjectAppTabs(
        IReadOnlyList<(MeshNode Node, UiContribution Content)> contributions,
        string hostPath,
        MeshNode? hostNode,
        bool isAdmin,
        string? viewerId)
    {
        var tabs = new List<AppTab>();
        foreach (var (node, contribution) in contributions)
        {
            if (contribution.Context != UiContribution.AppTabContext)
                continue;
            if (contribution.Area is not { Length: > 0 } area)
                continue;
            if (!IsHost(contribution.Host, hostPath))
                continue;
            if (hostNode is null && NeedsNodeShape(contribution.Gates))
                continue;
            if (!PassesNodeGates(contribution.Gates, hostPath, hostNode, isAdmin, viewerId))
                continue;
            var address = contribution.Address is { Length: > 0 } declared ? declared.Trim('/') : AppTabDefaultAddress(node.Path);
            if (address is not { Length: > 0 } || !IsInContributorsPartition(address, node.Path))
                continue;
            tabs.Add(new AppTab(
                Id: node.Id is { Length: > 0 } id ? id : area,
                Label: contribution.Label ?? area,
                Icon: contribution.Icon,
                Address: address,
                Area: area,
                Order: contribution.Order,
                RequiredPermission: RequiredPermissionFloor(contribution),
                RequireAddressAccess: contribution.Gates?.RequireAddressAccess == true));
        }
        return [.. tabs.OrderBy(t => t.Order).ThenBy(t => t.Id, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The hub an <see cref="UiContribution.AppTabContext"/> entry embeds when it declares no
    /// <see cref="UiContribution.Address"/>: the contribution's PARTITION ROOT (its package), the rule the
    /// Store's own app-tab lane (MeshWeaver.Plugins <c>Store/Core/Source/AppTabs.cs</c>, the Examples app)
    /// applies to the same context — one key, one meaning, whichever renderer reads it. Null for no path. Pure.
    /// </summary>
    /// <param name="contributionPath">The contribution node's path.</param>
    internal static string? AppTabDefaultAddress(string? contributionPath)
        => contributionPath?.Trim('/').Split('/', 2)[0] is { Length: > 0 } partition ? partition : null;

    /// <summary>The projected <see cref="AppTab"/>s the viewer's LIVE permissions on the host node allow:
    /// Read always, plus the mask each tab declares on top. Pure.</summary>
    /// <param name="tabs">The projected tabs.</param>
    /// <param name="permissions">The viewer's effective permissions on the host node.</param>
    public static IReadOnlyList<AppTab> FilterAppTabs(IReadOnlyList<AppTab> tabs, Permission permissions)
        => permissions.HasFlag(Permission.Read) ? [.. tabs.Where(t => permissions.HasFlag(t.RequiredPermission))] : [];

    /// <summary>
    /// True when an <see cref="UiContribution.AppSettingsContext"/> tab's <paramref name="host"/>
    /// names the settings page's node <paramref name="menuPath"/> (slashes trimmed, case-insensitive).
    /// A tab with no host belongs to no page.
    /// </summary>
    internal static bool IsHost(string? host, string menuPath)
        => (host?.Trim().Trim('/') ?? "") is { Length: > 0 } normalized
           && string.Equals(normalized, menuPath.Trim().Trim('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The hub an <see cref="UiContribution.AppSettingsContext"/> tab embeds: its declared
    /// <see cref="UiContribution.Address"/> (trimmed) when that lies inside the contribution's own
    /// partition, <paramref name="hostAddress"/> when none is declared, and null when the declared one
    /// is foreign — the tab is then dropped. Pure; the projection's ContentBuilder renders exactly this.
    /// </summary>
    internal static string? AppSettingsAddress(UiContribution contribution, string? contributionPath, string hostAddress)
    {
        if (contribution.Address is not { Length: > 0 } declared)
            return hostAddress;
        var address = declared.Trim('/');
        return IsInContributorsPartition(address, contributionPath) ? address : null;
    }

    /// <summary>
    /// 🚨 The render-target authorization for an embedding contribution: a contribution may only
    /// embed an address inside ITS OWN partition (the first segment of the contribution node's
    /// path) — <c>Store/ProfileSections/subscription</c> may embed <c>Store</c> or
    /// <c>Store/…</c>, never <c>Acme</c>. The catalog is read as system and a UiContribution is a
    /// creatable node, so without this anyone able to create one anywhere could make every
    /// viewer's profile page render an arbitrary hub's area. Tying the target to the partition the
    /// author could WRITE the contribution into makes the target something that author already
    /// controls. (The embedded area still runs its own access checks for the viewer.)
    /// </summary>
    /// <param name="address">The declared address, trimmed.</param>
    /// <param name="contributionPath">The contribution node's path.</param>
    internal static bool IsInContributorsPartition(string address, string? contributionPath)
    {
        if (string.IsNullOrEmpty(contributionPath) || address.Contains("..", StringComparison.Ordinal))
            return false;
        var partition = contributionPath.Split('/', 2)[0];
        return partition.Length > 0
               && (string.Equals(address, partition, StringComparison.OrdinalIgnoreCase)
                   || address.StartsWith(partition + "/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A contribution can never demand LESS than <see cref="Permission.Read"/> — an entry that
    /// declares nothing still requires Read, which is what makes an anonymous viewer (who arrives
    /// as <see cref="Permission.None"/>) see nothing at all.
    ///
    /// <para>🚨 Consequence for the per-node settings migration: a COMPILED tab registered with
    /// <see cref="Permission.None"/> is chrome every viewer sees
    /// (<c>SettingsMenuItemsExtensions.FilterByPermission</c> passes those unconditionally), and it
    /// cannot be reproduced on this lane — it becomes Read-gated. Same viewers in practice, except
    /// one holding <see cref="Permission.None"/> on the node; a decision to make when migrating
    /// such a tab, not a detail to discover afterwards.</para>
    /// </summary>
    private static Permission RequiredPermissionFloor(UiContribution contribution)
        => contribution.RequiredPermission == Permission.None
            ? Permission.Read
            : contribution.RequiredPermission;

    /// <summary>
    /// The CLOSED node-shape gate vocabulary, evaluated in ONE place so the node menu and the
    /// per-node settings page can never drift on what a gate word means. Every clause
    /// SUBTRACTS: an absent gate set passes.
    /// </summary>
    /// <param name="gates">The declared gates, or null.</param>
    /// <param name="menuPath">The anchoring node's path.</param>
    /// <param name="menuNode">The anchoring node, or null when unresolved.</param>
    /// <param name="isAdmin">The viewer's live platform-admin answer.</param>
    /// <param name="viewerId">The viewer's own partition key, or null when anonymous/unknown.</param>
    private static bool PassesNodeGates(
        UiContributionGates? gates, string menuPath, MeshNode? menuNode, bool isAdmin, string? viewerId)
    {
        if (gates is null)
            return true;
        if (gates.AdminOnly && !isAdmin)
            return false;
        if (gates.ExcludePartitionRoot && PartitionRootDeletionGuard.IsUserPartitionRoot(menuNode))
            return false;
        if (gates.ExcludeViewerHome && IsViewerHome(menuPath, viewerId))
            return false;
        // "Still synced" is the shape the Stop-synchronization action needs; a node the viewer has
        // already claimed (any non-Include SyncBehavior) has nothing left to stop. A node that
        // could not be resolved fails the gate — narrowing, never widening, on missing evidence.
        if (gates.SyncedOnly && menuNode is not { SyncBehavior: SyncBehavior.Include })
            return false;
        if (gates.NodeTypes is { Count: > 0 } nodeTypes
            && !nodeTypes.Any(t => NodeTypeGateMatches(menuNode?.NodeType, t)))
            return false;
        return true;
    }

    /// <summary>
    /// The viewer's OWN home: the anchoring path IS the viewer's partition key. The identical
    /// comparison <c>PinLayoutArea.GetMenuItem</c> and <c>PresentationLayoutArea.GetMenuItem</c>
    /// already make, so the gate word and the compiled defaults it will replace agree by
    /// construction. Never true for an anonymous viewer — there is no home to be on.
    /// </summary>
    internal static bool IsViewerHome(string? menuPath, string? viewerId)
        => !string.IsNullOrEmpty(menuPath)
           && !string.IsNullOrEmpty(viewerId)
           && menuPath.Equals(viewerId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The one token a contributed <c>Href</c> may carry: the path of the node whose menu is being
    /// rendered, substituted URL-escaped.
    ///
    /// <para><b>Why it exists.</b> Without it a data-contributed entry can only open an area on the
    /// anchoring node itself — so a plugin that serves a node-anchored surface from its OWN
    /// workspace (<c>/Plugin/Workspace/Area?doc={node}</c> — the shape Collaboration and Approvals
    /// use, and the only shape available to a node-native package, which cannot register an area
    /// onto another type's hub) had no way to name the current node. That gap is what kept such
    /// features compiled into the platform.</para>
    /// </summary>
    internal const string NodeToken = "{node}";

    /// <summary>
    /// Resolves a declared Href: substitutes <see cref="NodeToken"/>, then applies the
    /// portal-internal gate to the RESULT (never to the template — the check has to see what will
    /// actually be navigated to). Returns null when there is no usable declared href, which is the
    /// caller's signal to derive the area URL instead.
    /// </summary>
    internal static string? ResolveHref(string? href, string menuPath)
    {
        if (href is not { Length: > 0 })
            return null;
        // The token is replaced by a MESH PATH, escaped — so it can never introduce a scheme or a
        // protocol-relative host, and the gate below still judges the final string.
        var resolved = href.Contains(NodeToken, StringComparison.Ordinal)
            ? href.Replace(NodeToken, Uri.EscapeDataString(menuPath ?? ""), StringComparison.Ordinal)
            : href;
        return IsPortalInternalHref(resolved) ? resolved : null;
    }

    /// <summary>
    /// The Href gate: a contributed link must be PORTAL-INTERNAL — a single-slash-rooted path
    /// (<c>/search?…</c>, <c>/Agent/AiAgents</c>). A leading scheme (<c>javascript:</c>,
    /// <c>https:</c>) or a protocol-relative <c>//host</c> cannot pass, because a rooted path can
    /// contain neither. External links stay a COMPILED concern until an explicit allowlist
    /// vocabulary exists.
    /// </summary>
    internal static bool IsPortalInternalHref(string href) =>
        href.Length > 1 && href[0] == '/' && href[1] != '/';

    /// <summary>Suffix-aware node-type gate — the platform's <c>Matches</c> semantics.</summary>
    internal static bool NodeTypeGateMatches(string? nodeType, string gate) =>
        nodeType == gate
        || nodeType?.EndsWith("/" + gate, StringComparison.Ordinal) == true;
}
