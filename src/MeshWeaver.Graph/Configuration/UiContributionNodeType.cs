using System.Collections.Immutable;
using MeshWeaver.Data;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// The <c>UiContribution</c> node type — a MENU ENTRY contributed as mesh DATA (design #1645, the
/// WS7 composition-first lane). A contribution adds an entry to one of the shell's menu contexts
/// (<c>Node</c>, <c>Mesh</c>, <c>Settings</c> — the GLOBAL settings page, <c>NodeSettings</c> —
/// the PER-NODE settings page, <c>TopBar</c>, <c>AI</c>) pointing at a
/// layout AREA the contributing plugin already ships — rendering stays the existing layout
/// pipeline; contributions never introduce a render surface.
///
/// <para><b>The security boundary</b> (the reason <c>MenuPresentationOverlay</c> is cosmetic-only
/// does NOT apply here): visibility is enforced by the COMPILED aggregator against a CLOSED gate
/// vocabulary — <see cref="UiContribution.RequiredPermission"/> is checked against the viewer's
/// LIVE effective permissions, and <see cref="UiContributionGates"/> against the node's shape. A
/// contribution can only ever NARROW its own visibility; it cannot widen anything, and any
/// visibility rule beyond the vocabulary stays in code (a per-NodeType in-mesh delegate or a
/// compiled provider).</para>
/// </summary>
public static class UiContributionNodeType
{
    /// <summary>The NodeType value identifying UI-contribution nodes.</summary>
    public const string NodeType = "UiContribution";

    /// <summary>
    /// True for the built-in type OR a plugin-installed variant whose dynamic identity ends in
    /// <c>/UiContribution</c> — the platform's suffix-aware convention (see
    /// <c>SlideNodeType.Matches</c>).
    /// </summary>
    public static bool Matches(string? nodeType) =>
        nodeType == NodeType
        || nodeType?.EndsWith("/" + NodeType, StringComparison.Ordinal) == true;

    /// <summary>Registers the built-in <c>UiContribution</c> node type on the mesh builder.</summary>
    public static TBuilder AddUiContributionType<TBuilder>(this TBuilder builder) where TBuilder : MeshBuilder
    {
        builder.AddMeshNodes(new MeshNode(NodeType)
        {
            Name = "UI Contribution",
            HubConfiguration = config => config
                .AddMeshDataSource(s => s.WithContentType<UiContribution>()),
        });
        // Platform plumbing, not pickable content — never offered in UCR autocomplete.
        builder.AddAutocompleteExcludedTypes(NodeType);
        builder.WithMeshType(typeof(UiContribution), nameof(UiContribution));
        return builder;
    }
}

/// <summary>
/// The content of a <c>UiContribution</c> node — one contributed menu entry. Immutable; every
/// mutation goes through <c>workspace.GetMeshNodeStream(path).Update(...)</c>.
/// </summary>
public record UiContribution
{
    /// <summary>The <c>Node</c> menu context — per-node operations (the ✏️/🗑️ dropdown).</summary>
    public const string NodeContext = "Node";
    /// <summary>The <c>Mesh</c> menu context — mesh-level operations (Create/Import/Export).</summary>
    public const string MeshContext = "Mesh";
    /// <summary>
    /// The GLOBAL settings tabs context (<c>/_Setting/GlobalSettings/{Id}</c>) — node-independent,
    /// platform-wide tabs. Projects into <c>GlobalSettingsMenuItemDefinition</c>.
    /// </summary>
    public const string SettingsContext = "Settings";

    /// <summary>
    /// The PER-NODE settings tabs context (<c>/{nodePath}/Settings/{Id}</c>) — tabs anchored on
    /// the node whose settings page is open. Projects into <c>SettingsMenuItemDefinition</c>.
    ///
    /// <para><b>Why a SECOND key rather than reusing <see cref="SettingsContext"/>.</b> The two
    /// surfaces are different pages with different definition types, different routes and
    /// different content-builder signatures (the per-node builder receives the anchoring
    /// <see cref="MeshNode"/>; the global one has no node at all). One shared key would make every
    /// contribution appear on BOTH — the seven platform tabs already seeded for the global surface
    /// (What's New, About, Privacy, Invitations, Inbox, Updates, Published) would suddenly list on
    /// every node's settings page, which is a visible regression rather than a migration. Two keys
    /// also make the surfaces independently gateable, which is the property the whole
    /// contribution lane exists for: a plugin decides which page its tab belongs on. A tab that
    /// genuinely belongs on both is two contributions, and says so.</para>
    ///
    /// <para>The per-node lane is additionally the only one that carries
    /// <see cref="UiContribution.Keywords"/> and <see cref="UiContribution.RequiredPermission"/>
    /// through to the rendered tab — the per-node settings page has a search box and a node to
    /// bind permissions to; the global page has neither.</para>
    /// </summary>
    public const string NodeSettingsContext = "NodeSettings";

    /// <summary>
    /// The top-bar MENU-DECLARATION context: a contribution here declares a whole NEW top-bar
    /// dropdown. <see cref="Area"/> names the new menu's context KEY — entries target that key as
    /// their own <see cref="Context"/> — and Label/LabelKey, Icon, Order and Tooltip style the
    /// menu button. The closed gate vocabulary applies to the declaration like any entry (an
    /// <c>AdminOnly</c> menu disappears wholesale for non-admins), and a menu with no visible
    /// entries renders nothing.
    /// </summary>
    public const string TopBarContext = "TopBar";

    /// <summary>
    /// The PROFILE-PAGE context (<c>/{user}/EditProfile</c>): a contribution here adds a SECTION to
    /// every user's profile page — the content-driven twin of the compiled
    /// <c>AddProfileSections</c>, for a module compiled from mesh content (which cannot reach the
    /// User hub's configuration). The section is headed by Label/LabelKey (and Icon), sorted by
    /// <see cref="Order"/> among the contributed sections, gated by
    /// <see cref="RequiredPermission"/> on the USER node and the closed <see cref="Gates"/>, and
    /// its body EMBEDS the layout area <see cref="Area"/> of the hub at <see cref="Address"/>
    /// (unset ⇒ the user node itself) through the platform's <c>LayoutAreaControl</c>, rendered in
    /// the viewer's own context. Projects into <c>ProfileSectionDefinition</c>; see
    /// <c>Doc/GUI/ProfilePage</c>.
    /// </summary>
    public const string ProfileContext = "Profile";

    /// <summary>
    /// The PERSON-APP context (<c>/{user}/Settings/{Id}</c>, <c>PersonApp</c>): a contribution here
    /// adds a TAB to the signed-in person's own settings app — the content-driven twin of the
    /// compiled <c>PersonApp.AddPersonAppTab</c>, for a module compiled from mesh content (which
    /// cannot reach the User hub's configuration). It is the surface an IN-APP EXTENSION uses to
    /// appear inside the person app once the viewer holds it (<c>Doc/Architecture/InAppExtensions</c>):
    /// the tab's body EMBEDS the layout area <see cref="Area"/> of the hub at <see cref="Address"/>
    /// (unset ⇒ the user node itself) through the platform's <c>LayoutAreaControl</c>, exactly like a
    /// <see cref="ProfileContext"/> section, and the address obeys the same partition rule.
    ///
    /// <para>The tab shows ONLY on the viewer's own user root (the person-app predicate) — never on a
    /// Space's, a node's or another person's settings page. The tab id is the contribution node's id,
    /// sorted by <see cref="Order"/> among the person app's tabs (<c>PersonApp.*Order</c> are the
    /// built-in slots), gated by <see cref="RequiredPermission"/> on the user node and the closed
    /// <see cref="Gates"/> — including <see cref="UiContributionGates.RequireAddressAccess"/>, which
    /// hides the tab until the viewer can read the extension it embeds.</para>
    /// </summary>
    public const string PersonAppContext = "PersonApp";

    /// <summary>
    /// The APP-SETTINGS context (<c>AppSettings</c>): a contribution here adds a TAB to the settings
    /// page of ONE host app — the node named by <see cref="Host"/> (<c>/{host}/Settings/{Id}</c>). It
    /// is how an app's own configuration (Threads › Models, Signature › Providers) and an instance
    /// app's section (Administration › Manage apps, <c>Host = "Admin"</c>) are contributed as DATA by
    /// a module compiled from mesh content, which cannot reach the host hub's configuration.
    ///
    /// <para>The tab's body EMBEDS <see cref="Area"/> of the hub at <see cref="Address"/> (unset ⇒ the
    /// host app's own hub) through the platform's <c>LayoutAreaControl</c>, exactly like a
    /// <see cref="PersonAppContext"/> tab, and the address obeys the same partition rule (it must lie
    /// inside the contribution node's own partition). It shows ONLY on the host's settings page —
    /// never on any other node's — and the node-shape gates still narrow it (<c>AdminOnly</c> for an
    /// instance-app section, <c>NodeTypes</c>, …; <see cref="RequiredPermission"/> against the
    /// viewer's permissions on the host node). <see cref="UiContributionGates.RequireAddressAccess"/>
    /// is NOT folded on this lane (only the PersonApp lane probes the address live), so it is inert
    /// here and <c>UiContributionSeedValidation</c> reports it as such; the embedded area still runs
    /// its own access checks.</para>
    /// </summary>
    public const string AppSettingsContext = "AppSettings";

    /// <summary>
    /// The UNIFIED INBOX context (<c>/{user}/Inbox</c>, <c>InboxLayoutArea</c>): a contribution here EMBEDS the layout
    /// area <see cref="Area"/> of the hub at <see cref="Address"/> (unset ⇒ the person's own user node) above the
    /// inbox list, beside its notices, sorted by <see cref="Order"/> — the lane a package uses to put its own way in
    /// on the inbox (the Mail package's Accounts button and its not-connected notes) without the inbox naming it.
    /// The address obeys the partition rule of every embedding context; the node-shape gates are evaluated against
    /// the user node's PATH only (the inbox renders before the node is read), so a gate that needs the node's shape
    /// narrows the entry away, never widens it.
    /// </summary>
    public const string InboxContext = "Inbox";

    /// <summary>
    /// The START-PAGE context (the signed-in person's own home, <c>/</c> → <c>{user}/Activity</c>): a contribution
    /// here EMBEDS the layout area <see cref="Area"/> of the hub at <see cref="Address"/> (unset ⇒ the person's own
    /// user node) as a CARD in the home's <c>@@("area/HomeCards")</c> region. The DEFAULT home no longer embeds that region
    /// (it is the message box and the apps only — policy <c>home-is-apps-and-chat</c>); an authored home body that embeds it shows the cards. It is the lane a package uses
    /// to put ONE timely prompt on the start page (the Learning app's "build your learning path") without the home
    /// naming the package. Same rules as <see cref="InboxContext"/>: the partition rule of every embedding context,
    /// the closed node-shape gates against the user node (a shape gate narrows while the node is unknown), and the
    /// viewer's live permission floor of Read on it — except that a <c>SyncedOnly</c> entry never shows here (the
    /// home's sync state is node data the start page does not wait for, so the lane narrows rather than guesses).
    /// The contributed area decides for itself whether it has anything
    /// to say: rendering an empty control leaves no gap, so a card that is not timely simply shows nothing.
    /// </summary>
    public const string HomeContext = "Home";

    /// <summary>
    /// The APP-TAB context (<c>AppTab</c>): a contribution here adds a TAB to the catalog app (core
    /// <c>CatalogApp</c>, Doc/GUI/CatalogApp) rendered on ONE host node — the node named by
    /// <see cref="Host"/>, e.g. <c>Crm/Portfolio</c> — after the app's own categories, sorted by
    /// <see cref="Order"/>. It is how one package's pages become tabs of ANOTHER package's app without
    /// that app naming it (an underwriting desk's Submissions inside the Client Portfolio).
    ///
    /// <para>The tab id is the contribution node's id, so <c>/{host}/area/{appArea}/{id}</c> deep-links it like
    /// a built-in category; a contributed id that collides with one the app ships is dropped, never
    /// shadowing. The tab's body EMBEDS <see cref="Area"/> of the hub at <see cref="Address"/> (unset ⇒ the
    /// contribution's partition root, as the Store's AppTabs lane reads the same context) through the
    /// platform's <c>LayoutAreaControl</c>, in the viewer's context, and the address obeys the partition rule of every embedding context (it must lie inside the
    /// contribution node's own partition). Gated by <see cref="RequiredPermission"/> on the HOST node
    /// (floored at Read), the closed node-shape <see cref="Gates"/> against the host node, and — live, as
    /// on the <see cref="PersonAppContext"/> lane — <see cref="UiContributionGates.RequireAddressAccess"/>,
    /// which hides the tab until the viewer can read the address it embeds. The shared query bar does not
    /// narrow a contributed tab. Projected by <c>UiContributionProjection.ProjectAppTabs</c>.</para>
    /// </summary>
    public const string AppTabContext = "AppTab";

    /// <summary>
    /// The FILE context (<c>File</c>): a contribution here adds an ACTION to a content FILE — "Edit
    /// picture" on a photo — drawn where the platform shows that file (its own page, the profile
    /// picture). It is how a package that WORKS ON files (an image editor, a PDF signer) is offered on
    /// every file it can handle without the platform naming the package (<c>Doc/GUI/FileActions</c>).
    ///
    /// <para>The entry is a LINK: <see cref="Href"/> is required and may carry the token
    /// <c>{file}</c>, replaced by the file's reference <c>{node}/{collection}/{path}</c>, URL-escaped
    /// (and <c>{node}</c>, the node holding the collection). The resolved href must be portal-internal,
    /// like every contributed href; <see cref="Area"/> is not used. Gated by
    /// <see cref="UiContributionGates.FileExtensions"/> on the file's extension, by
    /// <see cref="RequiredPermission"/> on the node that holds the file (floored at Read — an editor
    /// declares <c>Update</c>), by <c>AdminOnly</c> and <c>ExcludeViewerHome</c>, and — live, as on the
    /// <see cref="PersonAppContext"/> lane — by <see cref="UiContributionGates.RequireAddressAccess"/>,
    /// which shows the action only to a viewer who can read the package at <see cref="Address"/> (inside
    /// the contribution's own partition). A gate that needs the holding node's SHAPE
    /// (<c>ExcludePartitionRoot</c>, <c>SyncedOnly</c>, <c>NodeTypes</c>) hides the entry: the lane does
    /// not read that node, so it narrows. Projected by <c>UiContributionProjection.ProjectFileActions</c>.</para>
    /// </summary>
    public const string FileContext = "File";

    /// <summary>
    /// Which menu the entry contributes to: <c>Node</c>, <c>Mesh</c>, <c>Settings</c> (the GLOBAL
    /// settings page), <c>NodeSettings</c> (the PER-NODE settings page), <c>TopBar</c>, <c>AI</c>,
    /// <c>Profile</c>, <c>PersonApp</c>, <c>AppSettings</c> or <c>AppTab</c> (with <see cref="Host"/>) or any key a
    /// <c>TopBar</c> declaration introduces. Unset ⇒ <c>Node</c>.
    ///
    /// <para>🚨 A context nobody consumes renders NOWHERE — no error, no warning, not even an
    /// area-not-found placeholder. <see cref="UiContributionSeedValidation"/> is the static check
    /// that catches a mistyped or retired context before it ships dark.</para>
    /// </summary>
    public string? Context { get; init; }

    /// <summary>Display text. Prefer <see cref="LabelKey"/> for entries needing translation.</summary>
    public string? Label { get; init; }

    /// <summary>
    /// Localization key for <see cref="Label"/> (resolved against the shared catalog at
    /// aggregation, like every compiled item's <c>LabelKey</c>). One localization story — never a
    /// second mechanism.
    /// </summary>
    public string? LabelKey { get; init; }

    /// <summary>Optional icon — emoji string or SVG URL.</summary>
    public string? Icon { get; init; }

    /// <summary>
    /// The layout AREA the entry opens — an area the contributing plugin ships. The standard
    /// area-not-found placeholder renders if it is missing, exactly like any dangling area link.
    /// </summary>
    public string? Area { get; init; }

    /// <summary>
    /// The hub address whose <see cref="Area"/> an EMBEDDING context renders —
    /// <see cref="ProfileContext"/>, <see cref="PersonAppContext"/> and <see cref="AppSettingsContext"/>, where e.g. <c>Address = "Store"</c>, <c>Area = "MyPlan"</c>
    /// puts the Store's own plan view on every profile page. Unset ⇒ the anchoring node's own hub
    /// (for a profile section, the user node). 🚨 It must lie inside the contribution node's OWN
    /// partition (<c>Store/ProfileSections/x</c> may embed <c>Store</c> or <c>Store/…</c>); any other
    /// address drops the entry, so a contribution can only point viewers at something its author
    /// already controls. Menu contexts and the Settings / NodeSettings tabs ignore it: they open
    /// <see cref="Area"/> on the anchoring node, or navigate to <see cref="Href"/>.
    /// </summary>
    public string? Address { get; init; }

    /// <summary>
    /// The host app an <see cref="AppSettingsContext"/> tab belongs to — the path of the app node
    /// whose settings page carries it (<c>"Admin"</c>, <c>"AI/AiThreads"</c>). Matched
    /// case-insensitively against the settings page's node path; ignored by every other context.
    /// </summary>
    public string? Host { get; init; }

    /// <summary>
    /// Optional explicit navigation URL, overriding the URL derived from <see cref="Area"/> on the
    /// anchoring node — the shape catalog-style entries use (absolute portal paths, search URLs).
    /// Purely navigational: what the URL opens still renders through the ordinary layout pipeline
    /// and its own access gates; the closed gate vocabulary here only NARROWS who sees the link.
    /// </summary>
    public string? Href { get; init; }

    /// <summary>Optional hover tooltip. Prefer <see cref="TooltipKey"/> for translated text.</summary>
    public string? Tooltip { get; init; }

    /// <summary>Localization key for <see cref="Tooltip"/>.</summary>
    public string? TooltipKey { get; init; }

    /// <summary>Sort order within the menu (lower = earlier). Default 100 — after the built-ins.</summary>
    public int Order { get; init; } = 100;

    /// <summary>Optional group header (settings tabs) — entries sharing a group nest under it.</summary>
    public string? Group { get; init; }

    /// <summary>Localization key for <see cref="Group"/>.</summary>
    public string? GroupKey { get; init; }

    /// <summary>Optional icon for the group header; the first non-null in a group wins.</summary>
    public string? GroupIcon { get; init; }

    /// <summary>
    /// Extra SEARCH terms describing the fields/content INSIDE the contributed tab — the data
    /// equivalent of <c>SettingsMenuItemDefinition.Keywords</c>, and the reason a migrating tab
    /// does not silently vanish from settings search. The per-node settings page matches a query
    /// against Label, Group AND these terms, so a viewer finds a setting by what is in it, not
    /// only by the section's name (<c>PartitionSyncAdminLayoutArea</c> ships fifteen: "partitions",
    /// "sync source", "decouple", "delete space", …).
    ///
    /// <para>Consumed by <see cref="NodeSettingsContext"/> and <see cref="AppSettingsContext"/> (both
    /// render on a per-node settings page) — the global settings page has no
    /// search box and <c>GlobalSettingsMenuItemDefinition</c> has no keyword slot; declaring them
    /// on a <see cref="SettingsContext"/> contribution is harmless but inert.</para>
    ///
    /// <para>These are user-VISIBLE search terms: a contribution serving a localized portal
    /// should list the terms of the languages it serves, since there is no per-key translation
    /// lane for a free-text search vocabulary (the same shape the compiled tabs use).</para>
    /// </summary>
    public ImmutableList<string>? Keywords { get; init; }

    /// <summary>
    /// The permission the VIEWER must hold on the node for the entry to appear — enforced by the
    /// compiled aggregator against the live effective-permission stream (never trusted from
    /// data alone). Unset ⇒ <see cref="Permission.Read"/>; contributions can never demand less
    /// than Read.
    /// </summary>
    public Permission RequiredPermission { get; init; } = Permission.Read;

    /// <summary>Node-shape gates further narrowing where the entry appears.</summary>
    public UiContributionGates? Gates { get; init; }
}

/// <summary>
/// The CLOSED node-shape gate vocabulary for <see cref="UiContribution"/> — every gate can only
/// NARROW visibility. Rules beyond this vocabulary belong in code.
///
/// <para>🚨 <b>Gates SUBTRACT; they never SELECT.</b> A contribution declares a FIXED entry — one
/// label, one icon, one area, one destination — and these gates decide only whether it appears. A
/// gate word that chose BETWEEN two presentations would have no safe default when the evidence is
/// missing (a gate has one: do not show), so an entry whose label, icon, area, href or action is a
/// function of state stays compiled, and this record does not grow to express it. The measured list
/// of what falls on each side is <c>Doc/Architecture/MenuContributionBoundary</c>.</para>
/// </summary>
public record UiContributionGates
{
    /// <summary>
    /// Restrict to nodes whose NodeType matches one of these — suffix-aware (<c>"Slide"</c>
    /// matches <c>Publish/Slide</c>), the platform's <c>Matches</c> semantics. Empty/null = every
    /// node type.
    /// </summary>
    public ImmutableList<string>? NodeTypes { get; init; }

    /// <summary>Never on a protected partition root (a user's home) — the same predicate the
    /// built-in Edit/Move/Copy/Delete suppression uses.</summary>
    public bool ExcludePartitionRoot { get; init; }

    /// <summary>Only for platform admins (<c>hub.IsGlobalAdmin()</c> — the ONE admin predicate).</summary>
    public bool AdminOnly { get; init; }

    /// <summary>
    /// Only on nodes still PARTICIPATING in static-repo synchronization — <see
    /// cref="MeshNode.SyncBehavior"/> is <see cref="SyncBehavior.Include"/>. For an entry that is
    /// meaningless once a viewer has claimed a node (<see cref="SyncBehavior.ExcludeThisOnly"/> /
    /// <see cref="SyncBehavior.ExcludeThisAndChildren"/>) — there is nothing left to stop.
    ///
    /// <para>Narrowing only, like every gate here. The INVERSE ("only on claimed nodes") is
    /// deliberately NOT in the vocabulary, and the built-in "Stop / Resume synchronization" toggle
    /// this gate was first sketched for does NOT migrate onto the lane: its label and icon FLIP on
    /// the node's state, and its permission gate is <c>Update</c> OR <c>Sync</c>, which one
    /// <see cref="Permission"/> value checked with <c>HasFlag</c> cannot express. See
    /// <c>Doc/Architecture/MenuContributionBoundary</c>.</para>
    /// </summary>
    public bool SyncedOnly { get; init; }

    /// <summary>
    /// Never on the VIEWER'S OWN home — the node whose path is the viewer's own partition key.
    /// The same predicate <c>PinLayoutArea</c> and <c>PresentationLayoutArea</c> already apply
    /// ("you do not pin yourself to yourself"; "hiding your own home empties the page you are
    /// reading") — for a contributed entry that has no business on the viewer's own home. The
    /// compiled defaults that share the predicate stay compiled
    /// (<c>Doc/Architecture/MenuContributionBoundary</c>).
    ///
    /// <para>Strictly narrower than <see cref="ExcludePartitionRoot"/>, and NOT a replacement for
    /// it: <c>ExcludePartitionRoot</c> suppresses on ANY user's home (so an admin browsing someone
    /// else's home still cannot Delete it from the menu), while this one suppresses only on the
    /// viewer's own. Declare both when both apply.</para>
    /// </summary>
    public bool ExcludeViewerHome { get; init; }

    /// <summary>
    /// Only when the VIEWER can READ the contribution's <see cref="UiContribution.Address"/> — the
    /// hub whose area the entry embeds. This is how an IN-APP EXTENSION appears in its host app only
    /// once the viewer holds it: a Store package is gated (an un-entitled viewer cannot read below
    /// its root), so "may read the embedded address" IS "has acquired the extension", and the answer
    /// follows the viewer's live effective permissions — acquiring the package shows the tab with no
    /// reload, and a revoked grant hides it again. Consumed by the
    /// <see cref="UiContribution.PersonAppContext"/> and <see cref="UiContribution.FileContext"/> lanes; on any other context — a
    /// <see cref="UiContribution.ProfileContext"/> section included, although it embeds an Address too
    /// — the gate is inert, and <c>UiContributionSeedValidation</c> reports that, as it reports the
    /// gate on an entry without an Address (nothing to probe).
    ///
    /// <para>Narrowing only, like every gate here: a failed or pending permission read hides the
    /// entry (missing evidence ⇒ do not show), and the embedded area still runs its own access
    /// checks for the viewer.</para>
    /// </summary>
    public bool RequireAddressAccess { get; init; }

    /// <summary>
    /// Only on files with one of these extensions (with the dot, case-insensitive: <c>[".jpg", ".png"]</c>).
    /// Consumed by the <see cref="UiContribution.FileContext"/> lane; empty/null = every file.
    /// </summary>
    public ImmutableList<string>? FileExtensions { get; init; }
}
