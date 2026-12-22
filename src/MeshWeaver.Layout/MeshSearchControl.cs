using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using MeshWeaver.Layout.Catalog;

namespace MeshWeaver.Layout;

/// <summary>
/// Render mode for MeshSearchControl determining how results are displayed.
/// </summary>
public enum MeshSearchRenderMode
{
    /// <summary>
    /// Flat grid display - all results shown as thumbnail cards.
    /// </summary>
    Flat,

    /// <summary>
    /// One result per row — a vertical list (icon · title · description), ordered by relevance.
    /// The row shows the node's description, falling back to a "create a description" prompt when
    /// none exists. Used by the global search results page.
    /// </summary>
    List,

    /// <summary>
    /// Hierarchical display - tree structure with parent-child indentation.
    /// Each root node and its subtree kept in a single grid cell.
    /// </summary>
    Hierarchical,

    /// <summary>
    /// Grouped by category - results grouped under category headings.
    /// </summary>
    Grouped,

    /// <summary>
    /// Namespace catalog - results organized by their namespace hierarchy.
    /// Sub-namespaces render as nested collapsible sections (with counts);
    /// nodes render as thumbnail cards. Levels load lazily: only the direct
    /// children of the root namespace are queried up front, deeper levels are
    /// queried on folder expand. Typing in the search box switches to a
    /// subtree search whose results are grouped by relative namespace.
    /// </summary>
    NamespaceTree,

    /// <summary>
    /// Re-rooting graph navigator — navigate the mesh along its edges. For the current node
    /// it shows the ancestors <b>above</b> (a clickable breadcrumb rail) and the next populated
    /// level <b>below</b> (the nearest real nodes, skipping empty intermediate namespace
    /// segments) as a card grid. Both come from a single live query each
    /// (<c>scope:ancestors</c> above, <c>scope:nextLevel</c> below). Clicking a card or an
    /// ancestor re-roots the view there and recomputes both — "navigate → visualize → navigate".
    /// </summary>
    GraphNavigator,

    /// <summary>
    /// A phone-home ICON grid: each result renders as a large rounded icon with its name
    /// underneath — the home's Apps look. Rendered entirely from the query row (name/icon are
    /// result columns), so no per-result content read or hub activation happens. Appended last:
    /// enum members serialize by NAME, but the ordinal must stay stable for older rows.
    /// </summary>
    Icons,

    /// <summary>
    /// A TABLE: one row per result, one column per <see cref="MeshSearchColumn"/>
    /// (<see cref="MeshSearchControl.Columns"/>, or the active scope's
    /// <see cref="MeshSearchScopeTab.Columns"/>), each cell read off the node by the column's selector
    /// (<c>name</c>, <c>content.receivedOn</c>). Clicking a header sorts in the STORE: the view appends
    /// <see cref="MeshSearchColumnSort.Term"/> to the query it sends (ascending first, a second click
    /// flips it), and the header shows the active order. Clicking a row opens the result exactly like
    /// a <see cref="List"/> row. Scope tabs, the search box, the per-scope hidden queries and the
    /// Sort-by dropdown keep working; picking a Sort-by option clears the header sort, so the option's
    /// own order applies again. Appended last to keep the ordinals stable.
    /// </summary>
    Table
}

/// <summary>
/// One user-selectable sort choice for the view-options "Sort by" dropdown: a display
/// <paramref name="Label"/> and the full hidden <paramref name="Query"/> applied when the user picks
/// it. Each option is a complete query so an option can change BOTH the ordering AND the result set
/// (e.g. "Last accessed" uses <c>source:accessed</c> — the user's accessed working set, ordered by
/// access recency — while "Last modified" / "Alphabetical" span the full readable set). The FIRST
/// option is the default and should match the control's <see cref="MeshSearchControl.HiddenQuery"/>.
/// </summary>
/// <param name="Label">The label shown in the "Sort by" dropdown.</param>
/// <param name="Query">The full hidden query applied when this option is selected.</param>
public record MeshSearchSortOption(string Label, string Query);

/// <summary>
/// One NAMED choice of the view-options "Group by" dropdown: the <paramref name="Label"/> a reader
/// sees ("Client", "State") and the <paramref name="Property"/> the results are grouped by — a
/// query-language selector, read the way a <see cref="MeshSearchColumn.Field"/> is (<c>namespace</c>,
/// <c>content.state</c>). Declared with <see cref="MeshSearchControl.WithGroupOptions"/>; when a control
/// declares any, the dropdown offers "None" plus exactly these, instead of the generic Type / Namespace /
/// Category choices.
/// </summary>
/// <param name="Label">The dropdown entry. Authored, so it renders as authored.</param>
/// <param name="Property">The selector the sections are formed by, e.g. <c>namespace</c> or <c>content.state</c>.</param>
public record MeshSearchGroupOption(string Label, string Property)
{
    /// <summary>
    /// The grouped value is a NODE PATH (a deal's <c>namespace</c> is its client): each section header
    /// shows that node's name, resolved the same way a <see cref="MeshSearchColumn.ShowsNodeName"/> cell
    /// is. Default false.
    /// </summary>
    public bool ShowsNodeName { get; init; }
}

/// <summary>
/// One SCOPE tab of a search surface — a display <paramref name="Label"/> and the scope's hidden
/// <paramref name="Query"/>, rendered as a tab strip above the search header. Switching scopes
/// swaps only the hidden query (and, when <see cref="SortOptions"/> is set, the sort choices)
/// while the typed search text and the rest of the component state STAY — the scopes deliberately
/// SHARE one search bar, which is what lets a search term follow the user across tabs. The FIRST
/// tab is the initially active scope and should match the control's
/// <see cref="MeshSearchControl.HiddenQuery"/>, which also serves as the fallback for clients
/// that don't render scopes.
/// </summary>
/// <param name="Label">The tab's display text.</param>
/// <param name="Query">The scope's full hidden query.</param>
public record MeshSearchScopeTab(string Label, string Query)
{
    /// <summary>
    /// A count rendered BESIDE this tab's <see cref="Label"/> — supplied by the caller, never
    /// computed here. Null renders no count, which is not the same as <c>0</c>.
    ///
    /// <para>🚨 <b>It is a separate field precisely so a live count is safe.</b> The active scope is
    /// remembered by the tab's LABEL, so a count folded into the label — <c>"Everyone (48)"</c> —
    /// changes the tab's identity the moment the number moves, and the reader is thrown back to the
    /// first tab mid-browse. Keeping the number out of the label is what lets it change under a
    /// reader who is standing on that tab.</para>
    ///
    /// <para>The caller supplies it because only the caller knows what is cheap to count: a tab
    /// whose count costs a second query per render should carry <c>null</c> rather than pay for a
    /// number nobody asked for. This field adds no query of its own.</para>
    /// </summary>
    public int? Count { get; init; }

    /// <summary>
    /// Sort choices that REPLACE the control-level <see cref="MeshSearchControl.SortOptions"/>
    /// while this scope is active (first = this scope's default). Null keeps the control-level set.
    /// </summary>
    public IReadOnlyList<MeshSearchSortOption>? SortOptions { get; init; }

    /// <summary>
    /// Per-item layout area used while this scope is active, REPLACING the control-level
    /// <see cref="MeshSearchControl.ItemArea"/>. Null keeps the control-level one. Prefer a
    /// row-rendered mode (e.g. <see cref="MeshSearchRenderMode.Icons"/>) over an item area where
    /// the row data suffices — an item area activates one hub PER RESULT.
    /// </summary>
    public string? ItemArea { get; init; }

    /// <summary>
    /// Render mode while this scope is active, REPLACING the control-level
    /// <see cref="MeshSearchControl.RenderMode"/> (the enum member's NAME, e.g. <c>"Icons"</c> —
    /// the home's Apps scope renders the phone-home icon grid this way). Null keeps the
    /// control-level mode.
    /// </summary>
    public string? RenderMode { get; init; }

    /// <summary>
    /// When true, clicking a result of this scope navigates to the node's <c>MainNode</c> instead
    /// of its own path — the home's Apps records point at the APP they represent this way, with no
    /// content read. Null keeps the control-level <see cref="MeshSearchControl.NavigateToMainNode"/>.
    /// </summary>
    public bool? NavigateToMainNode { get; init; }

    /// <summary>
    /// When true, the Icons grid of this scope is REARRANGEABLE by drag and drop: a tile's
    /// <c>content.order</c> is its position inside its group and <c>content.group</c> (the
    /// control's group-by property) the section it sits in; dropping a tile rewrites both on the
    /// records themselves through the node stream — per viewer, nowhere else. Null keeps the
    /// control-level <see cref="MeshSearchControl.Sortable"/>.
    /// </summary>
    public bool? Sortable { get; init; }

    /// <summary>
    /// Order this scope's results by when the VIEWER last opened each result's navigation target,
    /// most recent first, with never-opened results keeping the query's own order behind them —
    /// the phone-home rule: what you use most sits where your thumb is. Applied wherever results
    /// are projected, so every render mode honours it, not just the icon grid.
    /// <para>Applied at PAINT, not in the query, and deliberately: <c>source:accessed</c> is an
    /// INNER JOIN on the access log keyed by the result's OWN path, so on the Apps grid it would
    /// both hide every never-opened app AND match nothing (an app record's access is recorded
    /// against the app it points at, never against the record). The view instead reads the
    /// viewer's own <c>_UserActivity</c> satellites — one cheap single-partition query — and uses
    /// them as a SORT KEY. Ordering arrives with that snapshot, after the tiles have painted.</para>
    /// </summary>
    public bool SortByAccess { get; init; }

    /// <summary>
    /// The <see cref="MeshSearchRenderMode.Table"/> columns while this scope is active, REPLACING the
    /// control-level <see cref="MeshSearchControl.Columns"/>. Null keeps the control-level set.
    /// </summary>
    public IReadOnlyList<MeshSearchColumn>? Columns { get; init; }

    /// <summary>
    /// The presentations a reader may switch between while this scope is active, REPLACING the
    /// control-level <see cref="MeshSearchControl.ViewModes"/> (see there). Null keeps the
    /// control-level set. Validated like the control's: an empty declaration or a non-switchable
    /// mode throws where the tab is built.
    /// </summary>
    public IReadOnlyList<MeshSearchRenderMode>? ViewModes
    {
        get;
        init => field = value is null ? null : MeshSearchViewModes.Validate(value);
    }

    /// <summary>Returns a copy whose reader may switch between <paramref name="modes"/> while this
    /// scope is active (see <see cref="ViewModes"/>); the first is the scope's default and becomes its
    /// <see cref="RenderMode"/>.</summary>
    /// <param name="modes">At least one switchable mode (Flat, List, Grouped, Table), default first.</param>
    /// <exception cref="System.ArgumentException">No mode, or a mode that is not switchable.</exception>
    public MeshSearchScopeTab WithViewModes(params MeshSearchRenderMode[] modes)
    {
        var declared = MeshSearchViewModes.Validate(modes);
        return this with { ViewModes = declared, RenderMode = declared[0].ToString() };
    }
}

/// <summary>
/// A control that provides a configurable search with results displayed in a LayoutGrid.
/// Supports hidden query parts (always applied), visible query (user-modifiable),
/// and different render modes (flat, hierarchical, grouped).
/// </summary>
public record MeshSearchControl()
    : UiControl<MeshSearchControl>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion)
{
    /// <summary>
    /// Section title displayed inline with the search bar and create button.
    /// </summary>
    public object? Title { get; init; }

    /// <summary>
    /// The hidden query part that is always applied (e.g., namespace:X scope:descendants).
    /// Not shown to the user but combined with VisibleQuery for search.
    /// </summary>
    public object? HiddenQuery { get; init; }

    /// <summary>
    /// The visible/modifiable query part (search term the user can edit).
    /// This is what appears in the search box.
    /// </summary>
    public object? VisibleQuery { get; init; }

    /// <summary>
    /// Placeholder text for the search box.
    /// </summary>
    public object? Placeholder { get; init; }

    /// <summary>
    /// The namespace for search scope (used for autocomplete).
    /// </summary>
    public object? Namespace { get; init; }

    /// <summary>
    /// The render mode: Flat, Hierarchical, or Grouped.
    /// </summary>
    public object? RenderMode { get; init; }

    /// <summary>
    /// Maximum columns in the grid (default 3).
    /// </summary>
    public object? MaxColumns { get; init; }

    /// <summary>
    /// Minimum width of one result cell in px (default 200). The card grid never shrinks a cell
    /// below this, so lowering it is what makes a COMPACT, many-per-row tile band possible — the
    /// home's Apps dock uses it to fit its icons on one row instead of four giant cards. Clients
    /// that don't know the property keep the default cell size.
    /// </summary>
    public object? MinItemWidth { get; init; }

    /// <summary>
    /// Whether to show the search box (default true).
    /// Set to false to just show results without search input.
    /// </summary>
    public object? ShowSearchBox { get; init; }

    /// <summary>
    /// Whether to show the discreet view-options bar above the results (default false).
    /// When true, a small "Group by" combobox (None / Type / Namespace / Category, or the control's
    /// own <see cref="GroupOptions"/>) and a
    /// display menu (show/hide the search bar and section counts) are rendered. Opt-in so
    /// the many embedded usages of the search control are unaffected. Only meaningful for
    /// the Flat and Grouped render modes.
    /// </summary>
    public object? ShowViewOptions { get; init; }

    /// <summary>
    /// STORE-SIDE paging: the view asks the store for this many hits (<c>Limit</c>), renders a
    /// "Load more" button while the store may hold more, and each click fetches the NEXT page
    /// (<c>Skip</c>) and appends it. Unlike <see cref="SectionConfig.ItemLimit"/> — a client-side
    /// <c>Take</c> over a fully fetched set with a "Show all" link — nothing beyond the loaded pages
    /// is read. Null means no paging.
    /// </summary>
    public int? PageSize { get; init; }

    /// <summary>
    /// Optional user-selectable sort choices for the view-options "Sort by" dropdown (only rendered
    /// when <see cref="ShowViewOptions"/> is on). Each entry carries a full hidden query, so picking
    /// one can change the ordering AND the result set. The FIRST entry is the default and should equal
    /// <see cref="HiddenQuery"/>. Null/empty ⇒ no sort dropdown (unchanged behaviour).
    /// </summary>
    public IReadOnlyList<MeshSearchSortOption>? SortOptions { get; init; }

    /// <summary>
    /// The columns of the <see cref="MeshSearchRenderMode.Table"/> render mode, left to right (see
    /// <see cref="MeshSearchColumn"/>). An active scope's own <see cref="MeshSearchScopeTab.Columns"/>
    /// replace these. Ignored by every other render mode; a Table with no columns shows one Name
    /// column.
    /// </summary>
    public IReadOnlyList<MeshSearchColumn>? Columns { get; init; }

    /// <summary>
    /// The named choices of the view-options "Group by" dropdown (see <see cref="MeshSearchGroupOption"/>),
    /// in order; the dropdown adds "None" in front. Null or empty: the generic choices (Type, Namespace,
    /// Category), as before. A configured <see cref="GroupingConfig.GroupByProperty"/> that equals an
    /// option's <see cref="MeshSearchGroupOption.Property"/> is shown as that option.
    /// </summary>
    public IReadOnlyList<MeshSearchGroupOption>? GroupOptions { get; init; }

    /// <summary>
    /// Per-NodeType presentation of a catalog grouped by type: each entry names a type that DECLARES
    /// its instance list (<c>NodeTypeDefinition.ListView</c>) and how its section renders (see
    /// <see cref="MeshSearchTypeView"/>). Computed by the catalog from the types it actually lists —
    /// never from the results' content. Types without an entry keep the control's own presentation.
    /// Null or empty: every section renders the control's way, as before.
    /// </summary>
    public IReadOnlyList<MeshSearchTypeView>? TypeViews { get; init; }

    /// <summary>
    /// The presentations a READER may switch between — a <i>View</i> selector in the results header
    /// (Cards ⇄ Table, List ⇄ Table, …). The FIRST entry is the default and is what
    /// <see cref="WithViewModes"/> also sets as <see cref="RenderMode"/>; the reader's choice is
    /// kept per browser. Only <see cref="MeshSearchRenderMode.Flat"/>,
    /// <see cref="MeshSearchRenderMode.List"/>, <see cref="MeshSearchRenderMode.Grouped"/> and
    /// <see cref="MeshSearchRenderMode.Table"/> are switchable (see
    /// <see cref="MeshSearchViewModes.IsSwitchable"/>); the Table choice shows the declared
    /// <see cref="Columns"/>, so declare them with it. Fewer than two switchable entries render no
    /// selector. Null (the default): no selector, the control renders in <see cref="RenderMode"/>
    /// exactly as before. An active scope's <see cref="MeshSearchScopeTab.ViewModes"/> replace these.
    /// Validated on every authoring path — the initializer too — so a declaration cannot throw
    /// through <see cref="WithViewModes"/> and be swallowed through <c>with { ViewModes = … }</c>.
    /// </summary>
    public IReadOnlyList<MeshSearchRenderMode>? ViewModes
    {
        get;
        init => field = value is null ? null : MeshSearchViewModes.Validate(value);
    }

    /// <summary>
    /// Scope tabs rendered as a strip above the search header (see
    /// <see cref="MeshSearchScopeTab"/>): switching swaps the hidden query and (optionally) the
    /// sort choices while the typed search text stays — the scopes SHARE one search bar. Null or
    /// a single entry renders no strip. Clients without scope support fall back to
    /// <see cref="HiddenQuery"/>, which should equal the first tab's query.
    /// </summary>
    public IReadOnlyList<MeshSearchScopeTab>? ScopeTabs { get; init; }

    /// <summary>
    /// In a grouped render, order the sections by SIZE (most items first) instead of
    /// alphabetically — the home's content section fans out by node type with the type you have
    /// most of at the top, so the page opens on what you actually work with rather than on
    /// whatever happens to start with "A". Ties fall back to the label, so the order is stable.
    /// </summary>
    public object? GroupByFrequency { get; init; }

    /// <summary>Sets <see cref="GroupByFrequency"/>.</summary>
    public MeshSearchControl WithGroupByFrequency(bool value = true) =>
        This with { GroupByFrequency = value };

    /// <summary>
    /// When true, clicking a result navigates to the node's <c>MainNode</c> instead of its own
    /// path (default false). A per-scope <see cref="MeshSearchScopeTab.NavigateToMainNode"/>
    /// overrides this while its scope is active.
    /// </summary>
    public object? NavigateToMainNode { get; init; }

    /// <summary>
    /// When true, the Icons grid can be REARRANGED by drag and drop (default false): tiles are
    /// ordered by their <c>content.order</c> inside the sections the group-by property forms, and
    /// a drop writes the moved tiles' <c>order</c> (and <c>group</c>) back onto the result nodes
    /// through the node stream. Tiles without an order trail the ordered ones in the grid's own
    /// paint order. A per-scope <see cref="MeshSearchScopeTab.Sortable"/> overrides this.
    /// </summary>
    public object? Sortable { get; init; }

    /// <summary>Sets <see cref="Sortable"/>.</summary>
    public MeshSearchControl WithSortable(bool value = true) => This with { Sortable = value };

    /// <summary>
    /// Whether to exclude the base path node from results (default true).
    /// When true, the node at the namespace path itself is not shown.
    /// </summary>
    public object? ExcludeBasePath { get; init; }

    /// <summary>
    /// Whether nodes under an underscore-prefixed segment RELATIVE to <see cref="Namespace"/>
    /// (<c>_Entitlements</c>, <c>_Access</c>, <c>_Policy</c>, …) are shown. Default FALSE — those
    /// satellites are governance bookkeeping, not content, and a node's Contents catalog listing
    /// them reads as clutter at best and as leaked internals at worst. The filter is
    /// namespace-RELATIVE and only active when <see cref="Namespace"/> anchors the control, so an
    /// unanchored search (the global /search page, the top-bar Thread/Agent searches — whose
    /// results legitimately LIVE under satellites) is untouched.
    /// </summary>
    public object? IncludeHidden { get; init; }

    /// <summary>
    /// Whether results should update live as user types (default true).
    /// When false, search only triggers on Enter.
    /// </summary>
    public object? LiveSearch { get; init; }

    /// <summary>
    /// Configuration for grouping results by a property.
    /// </summary>
    public GroupingConfig? Grouping { get; init; }

    /// <summary>
    /// Configuration for section display (counts, limits, collapsibility).
    /// </summary>
    public SectionConfig? Sections { get; init; }

    /// <summary>
    /// Configuration for sorting results.
    /// </summary>
    public SortConfig? Sorting { get; init; }

    /// <summary>
    /// Configuration for responsive grid layout.
    /// </summary>
    public GridConfig? Grid { get; init; }

    /// <summary>
    /// Whether to use Query for reactive updates (default false).
    /// When true, results automatically update when underlying data changes.
    /// </summary>
    public object? ReactiveMode { get; init; }

    /// <summary>
    /// When set, each search result item is rendered via a LayoutAreaView
    /// pointing to this area name (e.g., "Thumbnail") instead of the default FluentCard.
    /// </summary>
    public object? ItemArea { get; init; }

    /// <summary>
    /// When set, each result renders as the DEFAULT card painted at once from the result row (name,
    /// description, icon) with this area — loaded from the result's OWN hub — beneath it. Use it when
    /// a result needs something only its own hub can decide (an install or purchase button) while
    /// the card itself is already in the row: <see cref="ItemArea"/> instead hands the WHOLE card to
    /// the result's hub, so nothing paints until one hub per result has activated. Ignored when
    /// <see cref="ItemArea"/> is set.
    /// </summary>
    public object? ItemActionArea { get; init; }

    /// <summary>
    /// When true, clicking a card does not navigate to /{path}.
    /// Use this when the card content has interactive elements (buttons, etc.).
    /// </summary>
    public object? DisableNavigation { get; init; }

    /// <summary>
    /// Whether to show the "No items found." message when there are no results (default true).
    /// Set to false to render nothing when the search returns no items.
    /// </summary>
    public object? ShowEmptyMessage { get; init; }

    /// <summary>
    /// Whether to show a loading indicator (skeleton cards) while results are loading (default true).
    /// Set to false for secondary/embedded sections like Children, Comments, etc.
    /// </summary>
    public object? ShowLoadingIndicator { get; init; }

    /// <summary>
    /// Pre-computed grouped search results. When set, the Blazor component
    /// uses these groups directly instead of computing them from lambdas.
    /// This is the serializable output of ProcessResults().
    /// </summary>
    public GroupedSearchResult? PrecomputedGroups { get; init; }

    /// <summary>
    /// When set, a "+" button is shown. Clicking it creates a new transient node
    /// of this type and navigates to the Create area.
    /// </summary>
    public object? CreateNodeType { get; init; }

    /// <summary>
    /// Namespace where new nodes are created. If not set, derived from HiddenQuery's namespace: prefix.
    /// </summary>
    public object? CreateNamespace { get; init; }

    /// <summary>
    /// When set, a "+" button is shown that navigates directly to this URL.
    /// Takes priority over CreateNodeType (no transient node is created).
    /// </summary>
    public object? CreateHref { get; init; }

    /// <summary>
    /// When set, clicking a result posts a ClickMessage to this address
    /// with the clicked node's path, instead of navigating the browser.
    /// The receiving hub handles the message (e.g., side panel navigation).
    /// </summary>
    public object? ClickMessageAddress { get; init; }

    /// <summary>
    /// When set (e.g. <c>"Search"</c>), each result card and each namespace
    /// folder shows a secondary "Drill down" affordance that navigates to
    /// <c>/{path}/{DrillDownArea}</c> — the re-rooted Search/catalog area, so the
    /// user can keep browsing INTO that node's namespace. The PRIMARY click still
    /// opens the node's default page <c>/{path}</c> (empty area — never a hardcoded
    /// "Overview"). When null/unset, no drill-down affordance is rendered and the
    /// catalog behaves exactly as before (opt-in).
    /// </summary>
    public object? DrillDownArea { get; init; }

    /// <summary>
    /// The link each result opens, as a template: <see cref="PathPlaceholder"/> stands for the result's
    /// path, percent-encoded into ONE url segment — e.g. <c>/DataModelling/Explorer/Type/{path}</c> opens
    /// every result inside the explorer instead of on the result's own page. Honoured by the List, Table
    /// and Icons modes. Null keeps today's link, <c>/{path}</c>. Only a link within the portal is accepted
    /// (<see cref="ResolveItemHref"/>), so a search never sends its reader to another site.
    /// </summary>
    public string? ItemHref { get; init; }

    /// <summary>What <see cref="ItemHref"/> writes where the result's encoded path goes.</summary>
    public const string PathPlaceholder = "{path}";

    /// <summary>
    /// The link of the result at <paramref name="path"/> under <paramref name="template"/>, or null when
    /// there is no usable template and the result keeps its own link. Every client resolves through this
    /// one function, because the template arrives over the wire: a template that names another site, or
    /// carries no <see cref="PathPlaceholder"/>, is ignored rather than followed.
    /// </summary>
    /// <param name="template">The control's <see cref="ItemHref"/>.</param>
    /// <param name="path">The path the result opens.</param>
    /// <returns>The link, or null to keep <c>/{path}</c>.</returns>
    public static string? ResolveItemHref(string? template, string path)
        => IsItemHrefTemplate(template)
            ? template.Replace(PathPlaceholder, Uri.EscapeDataString(path), StringComparison.Ordinal)
            : null;

    // "/x" stays in the portal. "//host" and "/\host" are another site, and a browser drops tabs and
    // line breaks from a url before reading it, so "/<tab>/host" is one too.
    private static bool IsItemHrefTemplate([NotNullWhen(true)] string? template)
        => template is ['/', not '/', ..]
           && template.Contains(PathPlaceholder, StringComparison.Ordinal)
           && !template.Any(c => c == '\\' || char.IsControl(c));

    // Basic fluent methods
    /// <summary>Returns a copy with <paramref name="title"/> as its section title.</summary>
    /// <param name="title">The section title displayed inline with the search bar.</param>
    public MeshSearchControl WithTitle(string title) => this with { Title = title };
    /// <summary>Returns a copy with <paramref name="address"/> as the click-message target address.</summary>
    /// <param name="address">The hub address to post a ClickMessage to when a result is clicked.</param>
    public MeshSearchControl WithClickMessageAddress(object address) => this with { ClickMessageAddress = address };
    /// <summary>Returns a copy with <paramref name="query"/> as its hidden (always-applied) query fragment.</summary>
    /// <param name="query">The hidden query fragment, e.g. <c>namespace:X scope:descendants</c>.</param>
    public MeshSearchControl WithHiddenQuery(string query) => this with { HiddenQuery = query };
    /// <summary>Returns a copy with <paramref name="query"/> as its user-visible, editable query.</summary>
    /// <param name="query">The initial value shown in the search box.</param>
    public MeshSearchControl WithVisibleQuery(string query) => this with { VisibleQuery = query };
    /// <summary>Returns a copy with <paramref name="placeholder"/> as the search-box placeholder text.</summary>
    /// <param name="placeholder">The placeholder string displayed when the search box is empty.</param>
    public MeshSearchControl WithPlaceholder(string placeholder) => this with { Placeholder = placeholder };
    /// <summary>Returns a copy with <paramref name="ns"/> as the namespace for search scope and autocomplete.</summary>
    /// <param name="ns">The namespace path.</param>
    public MeshSearchControl WithNamespace(string ns) => this with { Namespace = ns };
    /// <summary>Returns a copy with <paramref name="mode"/> as its render mode.</summary>
    /// <param name="mode">One of Flat, List, Hierarchical, Grouped, NamespaceTree, GraphNavigator, Icons, or Table.</param>
    public MeshSearchControl WithRenderMode(MeshSearchRenderMode mode) => this with { RenderMode = mode };
    /// <summary>Returns a copy with <paramref name="columns"/> as the maximum grid column count.</summary>
    /// <param name="columns">Maximum number of grid columns; default 3.</param>
    public MeshSearchControl WithMaxColumns(int columns) => this with { MaxColumns = columns };

    /// <summary>Sets the minimum width of one result cell in px (see <see cref="MinItemWidth"/>).</summary>
    public MeshSearchControl WithMinItemWidth(int px) => this with { MinItemWidth = px };
    /// <summary>Returns a copy with the search-box visibility set to <paramref name="show"/>.</summary>
    /// <param name="show"><c>false</c> hides the search box, showing only results.</param>
    public MeshSearchControl WithShowSearchBox(bool show) => this with { ShowSearchBox = show };
    /// <summary>Returns a copy with the view-options bar enabled or disabled.</summary>
    /// <param name="show"><c>true</c> renders the Group-by combobox and display-menu above results.</param>
    public MeshSearchControl WithViewOptions(bool show = true) => this with { ShowViewOptions = show };
    /// <summary>Returns a copy with base-path exclusion set to <paramref name="exclude"/>.</summary>
    /// <param name="exclude"><c>true</c> removes the namespace root node from results.</param>
    public MeshSearchControl WithExcludeBasePath(bool exclude) => this with { ExcludeBasePath = exclude };

    /// <summary>Show nodes under underscore-prefixed satellite segments (see <see cref="IncludeHidden"/>).</summary>
    public MeshSearchControl WithIncludeHidden(bool include) => this with { IncludeHidden = include };
    /// <summary>Returns a copy with live-search set to <paramref name="live"/>.</summary>
    /// <param name="live"><c>false</c> restricts search to trigger only on Enter.</param>
    public MeshSearchControl WithLiveSearch(bool live) => this with { LiveSearch = live };

    // Grouping fluent methods
    /// <summary>Returns a copy with results grouped by <paramref name="property"/>.</summary>
    /// <param name="property">The property name (camelCase) to group results by.</param>
    public MeshSearchControl WithGroupBy(string property) =>
        this with { Grouping = (Grouping ?? new GroupingConfig()) with { GroupByProperty = property } };

    // Section fluent methods
    /// <summary>Returns a copy with section item-count display set to <paramref name="showCounts"/>.</summary>
    /// <param name="showCounts"><c>true</c> shows the count of items in each section heading.</param>
    public MeshSearchControl WithSectionCounts(bool showCounts) =>
        this with { Sections = (Sections ?? new SectionConfig()) with { ShowCounts = showCounts } };

    /// <summary>Returns a copy with the per-section item limit set to <paramref name="limit"/>.</summary>
    /// <param name="limit">Maximum items to show per section before truncation.</param>
    public MeshSearchControl WithItemLimit(int limit) =>
        this with { Sections = (Sections ?? new SectionConfig()) with { ItemLimit = limit } };

    /// <summary>Returns a copy with the maximum visible rows per section set to <paramref name="rows"/>.</summary>
    /// <param name="rows">Maximum number of rows displayed per section.</param>
    public MeshSearchControl WithMaxRows(int rows) =>
        this with { Sections = (Sections ?? new SectionConfig()) with { MaxRows = rows } };

    /// <summary>Returns a copy with section collapsibility set to <paramref name="collapsible"/>.</summary>
    /// <param name="collapsible"><c>true</c> renders sections as collapsible accordion panels.</param>
    public MeshSearchControl WithCollapsibleSections(bool collapsible) =>
        this with { Sections = (Sections ?? new SectionConfig()) with { Collapsible = collapsible } };

    /// <summary>Returns a copy with a "Show all" link pointing to <paramref name="href"/> appended to each section.</summary>
    /// <param name="href">The URL for the "Show all" link rendered below a truncated section.</param>
    public MeshSearchControl WithShowAllHref(string href) =>
        this with { Sections = (Sections ?? new SectionConfig()) with { ShowAllHref = href } };

    // Sorting fluent methods
    /// <summary>Returns a copy sorted by <paramref name="property"/>.</summary>
    /// <param name="property">The property name (camelCase) to sort by.</param>
    /// <param name="ascending"><c>true</c> for ascending order; <c>false</c> for descending.</param>
    public MeshSearchControl WithSortBy(string property, bool ascending = true) =>
        this with { Sorting = (Sorting ?? new SortConfig()) with { SortByProperty = property, Ascending = ascending } };

    /// <summary>Returns a copy with a secondary sort by <paramref name="property"/> applied after the primary sort.</summary>
    /// <param name="property">The property name (camelCase) for the secondary sort.</param>
    /// <param name="ascending"><c>true</c> for ascending; <c>false</c> for descending.</param>
    public MeshSearchControl WithThenBy(string property, bool ascending = true) =>
        this with { Sorting = (Sorting ?? new SortConfig()) with { ThenByProperty = property, ThenByAscending = ascending } };

    /// <summary>Returns a copy with the view-options "Sort by" dropdown offering <paramref name="options"/>.</summary>
    /// <param name="options">The user-selectable sort choices; the first is the default and should match <see cref="HiddenQuery"/>.</param>
    public MeshSearchControl WithSortOptions(params MeshSearchSortOption[] options) =>
        this with { SortOptions = options };

    /// <summary>Returns a copy with the <see cref="MeshSearchRenderMode.Table"/> columns set (see <see cref="Columns"/>).</summary>
    /// <param name="columns">The columns, left to right; each names a header title and the selector its cells read.</param>
    public MeshSearchControl WithColumns(params MeshSearchColumn[] columns) =>
        // A snapshot, never the caller's array: replacing an element afterwards must not reach
        // back into a control value that has already been built.
        this with { Columns = System.Collections.Immutable.ImmutableArray.Create(columns) };

    /// <summary>Returns a copy whose "Group by" dropdown offers <paramref name="options"/> (see <see cref="GroupOptions"/>).</summary>
    /// <param name="options">The named group-by choices, in dropdown order.</param>
    public MeshSearchControl WithGroupOptions(params MeshSearchGroupOption[] options) =>
        // A snapshot, never the caller's array (see WithColumns).
        this with { GroupOptions = System.Collections.Immutable.ImmutableArray.Create(options) };

    /// <summary>Returns a copy whose reader may switch between <paramref name="modes"/> (see
    /// <see cref="ViewModes"/>); the first is the default and becomes the <see cref="RenderMode"/>.</summary>
    /// <param name="modes">At least one switchable mode (Flat, List, Grouped, Table), default first.</param>
    /// <exception cref="System.ArgumentException">No mode, or a mode that is not switchable.</exception>
    public MeshSearchControl WithViewModes(params MeshSearchRenderMode[] modes)
    {
        var declared = MeshSearchViewModes.Validate(modes);
        return this with { ViewModes = declared, RenderMode = declared[0] };
    }

    /// <summary>Returns a copy with the per-type section presentations set (see <see cref="TypeViews"/>).</summary>
    /// <param name="views">One entry per NodeType that declares its instance list.</param>
    public MeshSearchControl WithTypeViews(IEnumerable<MeshSearchTypeView> views) =>
        this with { TypeViews = System.Collections.Immutable.ImmutableArray.CreateRange(views) };

    /// <summary>Returns a copy with the scope-tab strip set (see <see cref="ScopeTabs"/>).</summary>
    /// <param name="tabs">The scopes; the first is initially active and should match <see cref="HiddenQuery"/>.</param>
    public MeshSearchControl WithScopeTabs(params MeshSearchScopeTab[] tabs) =>
        this with { ScopeTabs = tabs };

    // Grid fluent methods
    /// <summary>Returns a copy with responsive grid column widths set per breakpoint (MUI grid units, 1–12).</summary>
    /// <param name="xs">Column width on extra-small screens (default 12).</param>
    /// <param name="sm">Column width on small screens (default 6).</param>
    /// <param name="md">Column width on medium screens (default 4).</param>
    /// <param name="lg">Column width on large screens (default 4).</param>
    public MeshSearchControl WithGridBreakpoints(int xs = 12, int sm = 6, int md = 4, int lg = 4) =>
        this with { Grid = new GridConfig { Xs = xs, Sm = sm, Md = md, Lg = lg, Spacing = Grid?.Spacing ?? 2 } };

    /// <summary>Returns a copy with the grid spacing set to <paramref name="spacing"/> (MUI spacing units).</summary>
    /// <param name="spacing">Spacing between grid items; default 2.</param>
    public MeshSearchControl WithGridSpacing(int spacing) =>
        this with { Grid = (Grid ?? new GridConfig()) with { Spacing = spacing } };

    // Show empty message
    /// <summary>Returns a copy with empty-results message display set to <paramref name="show"/>.</summary>
    /// <param name="show"><c>false</c> renders nothing when search returns no items.</param>
    public MeshSearchControl WithShowEmptyMessage(bool show) => this with { ShowEmptyMessage = show };

    // Show loading indicator
    /// <summary>Returns a copy with the skeleton-card loading indicator set to <paramref name="show"/>.</summary>
    /// <param name="show"><c>false</c> suppresses skeleton cards while results load.</param>
    public MeshSearchControl WithShowLoadingIndicator(bool show) => this with { ShowLoadingIndicator = show };

    /// <summary>Returns a copy that pages in the store, <paramref name="pageSize"/> hits at a time,
    /// with a "Load more" button (<see cref="PageSize"/>).</summary>
    /// <param name="pageSize">Hits per page; must be positive.</param>
    public MeshSearchControl WithPageSize(int pageSize) => this with { PageSize = pageSize };

    // Reactive mode
    /// <summary>Returns a copy with reactive live-update mode set to <paramref name="reactive"/>.</summary>
    /// <param name="reactive"><c>true</c> causes results to update automatically when underlying data changes.</param>
    public MeshSearchControl WithReactiveMode(bool reactive) => this with { ReactiveMode = reactive };

    // Item area (render each item via LayoutAreaView)
    /// <summary>Returns a copy where each result card is rendered via a LayoutAreaView pointing to <paramref name="area"/>.</summary>
    /// <param name="area">The area name used to render each result item (e.g. <c>"Thumbnail"</c>).</param>
    public MeshSearchControl WithItemArea(string area) => this with { ItemArea = area };

    // Item action area (row card at once + an area from the item's own hub)
    /// <summary>Returns a copy where each result is the default card painted from its row, followed by
    /// <paramref name="area"/> loaded from the result's own hub. See <see cref="ItemActionArea"/>.</summary>
    /// <param name="area">The area each result's own hub renders beneath its card (e.g. <c>"CoverCta"</c>).</param>
    public MeshSearchControl WithItemActionArea(string area) => this with { ItemActionArea = area };

    // Disable navigation on card click
    /// <summary>Returns a copy with card-click navigation disabled or enabled.</summary>
    /// <param name="disable"><c>true</c> suppresses browser navigation when a card is clicked.</param>
    public MeshSearchControl WithDisableNavigation(bool disable = true) => this with { DisableNavigation = disable };

    // Pre-computed groups
    /// <summary>Returns a copy with pre-computed grouped results that bypass client-side grouping logic.</summary>
    /// <param name="groups">The serializable output of <c>ProcessResults()</c> to use directly.</param>
    public MeshSearchControl WithPrecomputedGroups(GroupedSearchResult groups) => this with { PrecomputedGroups = groups };

    // Create node
    /// <summary>Returns a copy that shows a "+" button creating a transient node of type <paramref name="nodeType"/>.</summary>
    /// <param name="nodeType">The node type identifier for newly created nodes.</param>
    public MeshSearchControl WithCreateNodeType(string nodeType) => this with { CreateNodeType = nodeType };
    /// <summary>Returns a copy with the namespace for new node creation set to <paramref name="ns"/>.</summary>
    /// <param name="ns">The namespace where new nodes are created; defaults to the HiddenQuery namespace.</param>
    public MeshSearchControl WithCreateNamespace(string ns) => this with { CreateNamespace = ns };
    /// <summary>Returns a copy that shows a "+" button navigating directly to <paramref name="href"/> (takes priority over CreateNodeType).</summary>
    /// <param name="href">The URL the "+" button navigates to.</param>
    public MeshSearchControl WithCreateHref(string href) => this with { CreateHref = href };

    // Drill-down: secondary "keep browsing into this namespace" affordance.
    /// <summary>Returns a copy with a secondary drill-down affordance pointing to the <paramref name="area"/> sub-area of each result.</summary>
    /// <param name="area">The area name appended to <c>/{path}/{area}</c> for the drill-down link.</param>
    public MeshSearchControl WithDrillDownArea(string area) => this with { DrillDownArea = area };

    /// <summary>Returns a copy whose results open the link built from <paramref name="template"/> (<see cref="ItemHref"/>).</summary>
    /// <param name="template">A link within the portal holding <see cref="PathPlaceholder"/>, e.g. <c>/DataModelling/Explorer/Type/{path}</c>.</param>
    /// <exception cref="ArgumentException">The template leaves the portal or has no placeholder.</exception>
    public MeshSearchControl WithItemHref(string template)
        => IsItemHrefTemplate(template)
            ? this with { ItemHref = template }
            : throw new ArgumentException(
                $"An item link must start with a single '/' and contain {PathPlaceholder}; '{template}' does not.",
                nameof(template));
}
