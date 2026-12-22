---
Name: Mesh Search & Catalogs
Category: Documentation
Description: One URL-driven Search area per node — group by namespace, type, or category, drill down lazily, and embed catalogs anywhere with @@.
Icon: /static/DocContent/GUI/icon.svg
---

Every node exposes a **`Search`** layout area — a configurable catalog of its content. Instead of a
zoo of bespoke "children" / "instances" / "by-type" views, there is **one** area whose shape is
controlled entirely by the URL. Navigate to `‹node›/Search`, or embed it anywhere with `@@`, and
tune it with query parameters.

> The old dedicated `Children` area is now a thin alias of `Search?groupBy=namespace` — both share
> one implementation, so they can never drift. Prefer `Search` in new content.

---

## The Search area

| Reference | What it shows |
|---|---|
| `‹node›/Search` | This node's content catalog (its direct children), as a lazy **namespace tree** |
| `@@/‹node›/area/Search` | The same catalog, embedded inline in any Markdown body |
| `@@("area/Search")` | The catalog of the **current** node (relative self-reference) |

For a `NodeType` node the area instead lists the **instances** of that type; for any other node it
lists the node's own children.

---

## `?groupBy=` — how results are organised

The single most important knob. Append it to the URL (or, for an embedded area, to a standalone
page link):

| `?groupBy=` | Render mode | Result |
|---|---|---|
| `graph` *(default)* · `nav` · `navigator` | Graph navigator | Re-rooting navigation along the graph's edges: ancestors **above** (clickable breadcrumb rail) + the next populated level **below** (nearest real nodes, skipping empty namespace hops) as a card grid. Clicking re-roots and recomputes |
| `namespace` · `ns` · `tree` | Namespace tree | Sub-namespaces become nested, collapsible folders with counts; levels load lazily on expand |
| `type` · `nodeType` | Grouped | One section per **NodeType** (Markdown, Code, Thread, …) |
| `category` · `cat` | Grouped | One section per node **Category** (falls back to NodeType when a node has none) |
| `flat` · `none` · `grid` | Flat | A single grid of thumbnail cards, no grouping |
| `hierarchy` · `hierarchical` | Hierarchical | Parent → child indentation, each root subtree kept in one cell |

The **Search** area defaults to the graph navigator. Unknown or missing values fall back to the graph navigator (for a content catalog)
or a hierarchical list (for a NodeType's instances).

### Graph navigator

The default Search experience navigates the mesh *along its edges*. For the current node it shows:

- **Above** — the real ancestors as a clickable breadcrumb rail (`scope:ancestors`). Empty namespace
  segments are never nodes, so they don't appear.
- **Below** — the current node's subtree (one `scope:descendants` query), split into two groups: the
  real **nodes** at this level as a card grid (a node that *also* groups content gets a "drill in"
  affordance), and the pure **sub-namespaces** below it — path segments that group content but have no
  node of their own — as drill-down links. Empty intermediate namespace segments are skipped, so a
  node at `a/b/node` (where `a`, `a/b` are not nodes) surfaces directly.

Clicking a node card (or its drill affordance) or an ancestor **re-roots** the navigator there
(`/{path}/Search`) and recomputes above + below — "navigate → visualize → navigate"; a secondary
"open ↗" opens the node's own page. A pure sub-namespace has **no node** to open, so clicking it
redirects to the **search control scoped to that namespace** (`/search?ns={namespace}`) instead of
re-rooting into a non-existent node page. Both levels are live `hub.GetQuery(...)` collections (see
[Synced Mesh Node Queries](/Doc/Architecture/SyncedMeshNodeQueries)).

```
/ACME/Search                     → graph navigator rooted at ACME
/ACME/Search?groupBy=tree        → namespace tree of ACME's content
/ACME/Search?groupBy=type        → ACME's content grouped by NodeType
/ACME/Search?groupBy=flat        → a flat card grid
```

---

## `?subtree=` — depth

By default the catalog shows only the node's **direct children**. Set `?subtree=true` (also `1`,
`yes`, `on`) to include the **entire descendant subtree** — useful with `groupBy=type` to answer
"every Story anywhere under this space", or with `groupBy=namespace` to pre-expand the whole tree.

```
/ACME/Search?groupBy=type&subtree=true     → every node under ACME, grouped by type
```

---

## Display options

Every knob of the catalog is URL-driven — there is nothing hard-coded you can't override.
Booleans accept `true`/`1`/`yes`/`on` (anything else, or absence, is the stated default); ints
must be positive.

| Param | Default | Effect |
|---|---|---|
| `?searchBar=` | `true` | Show/hide the search box — `?searchBar=false` for a compact embedded catalog |
| `?emptyMessage=` | `false` | Show the "No items found." message when there are no results |
| `?loading=` | `false` | Show skeleton loading cards while results stream in |
| `?counts=` | `true` | Show the per-section item counts |
| `?collapsible=` | `true` | Allow sections to collapse (`false` keeps everything expanded) |
| `?reactive=` | `true` | Live-update on data changes (moves, renames, new children) without a reload |
| `?pageSize=N` | `50` | Hits per **store-side page** — the catalog asks the store for one page and offers *Load more* for the next. Every catalog pages; none loads an unbounded set. Wins over a type's declared page size |
| `?limit=N` | *(none)* | An extra client-side cap per section (the page is what bounds the list without it) |
| `?maxRows=N` | `3` | Collapsed rows per section before "show more" |
| `?maxColumns=N` | `3` | Grid columns |
| `?title=…` | `Catalog` | Section title shown next to the search bar |
| `?placeholder=…` | `Search…` | Search box placeholder text |

Combine freely with `?groupBy` / `?subtree`:

```
/ACME/Search?groupBy=type&searchBar=false&maxColumns=4&counts=false&title=Contents
```

---

## Drilldown

In **namespace-tree** mode the catalog is lazy: only the direct children of the root are queried up
front, and each sub-namespace folder is queried **on expand** — so a deep space opens instantly and
you pay only for the branches you actually open. Typing in the search box switches to a subtree
search whose hits are regrouped by relative namespace. In the **flat / grouped / hierarchical**
modes, clicking a card navigates to that node (its own `Search` area, one level down).

---

## Embedding a catalog in a page

A page's children are already listed in the **index on the left** (the side rail), so never end a
body with a "children section" that restates it — the Space welcome page ships no catalog. Embed one
only where the **listing is the content**: a log or register, a store or catalog page, a filtered or
grouped view the rail cannot express, or a typed node rendered without the rail. Put it under a
heading that names what it is, inside any Markdown body (a Space body, a Markdown node, an agent
definition):

```markdown
## Reports by type

@@("area/Search?groupBy=type")
```

The `@@` double-at prefix renders the area **inline**; a single `@` would render a link instead.
Absolute (`@@/ACME/area/Search`) and relative (`@@("area/Search")`) forms both work — see the
embed syntax in [Layout Areas](../LayoutAreas).

---

## `Controls.Catalog` — the standard list of nodes

When a page shows ONE set of nodes (the clients, the funds, the partners, an inbox) declare it with
`Controls.Catalog` and nothing else. It is only the search control with the set as its hidden query,
plus the settings every such list should share:

```csharp
Controls.Catalog("Partners",
    "nodeType:Crm/Counterparty scope:subtree content.type:Crm/CounterpartyType/Partner partitions:all",
    itemArea: "Card")
```

- **A search bar and "Load more" — nothing else.** No sort dropdown, no view-options bar. The
  hits come `pageSize` (20) at a time from the STORE, and "Load more" fetches the next page.
- **The query language is typed into the same bar**, and the placeholder teaches it by example
  ("Search partners — e.g. a name, sort:name, sort:lastModified-desc"). The typed text follows the
  hidden query, so a typed `sort:` replaces the default order.
- **The filter carries no `sort:`.** The catalog appends the default order (`CatalogSort`, **Last
  activity** — `sort:subtreeLastModified-desc` — unless you pass another) to EVERY line of a union
  filter (the union is ordered by its first line), and the store orders; there
  is no client-side `WithSortBy` to re-sort the hits behind the reader's back.
- **One hit per row, through the hit's own area** (`itemArea`).
- **Places a reader sees as different are different catalogs.** Clients, partners and suppliers are
  three catalogs over three filters, not one list with a type column.

### The row card plus an action from the hit's own hub

An `itemArea` hands the WHOLE card to the hit's own hub, so a row paints nothing until that hub has
activated and rendered: one hub per hit, before the reader sees a single name. When the card itself is
already in the row (name, description, icon) and only ONE part needs the hit's hub, such as an install
or purchase button decided per viewer, declare that part as an **item action area** instead:

```csharp
Controls.MeshSearch
    .WithHiddenQuery("nodeType:Store/Plugin content.hostedIn:\"AI/AiThreads\" is:main partitions:all sort:name")
    .WithItemActionArea("CoverCta")
```

Each hit renders the default card painted from its row at once, with the named area beneath it,
loaded from the hit's own hub (`MeshNodeCardControl.ActionArea`). The area sits outside the card's
navigation link, because it holds buttons. An `itemArea`, when one is set too, wins: it already owns
the whole card.

### Results that open somewhere else

A result opens its own page, `/{path}`. When the results belong to a browser of their own (a data
model explorer, a review queue), give the link as a template:

```csharp
Controls.MeshSearch
    .WithHiddenQuery("nodeType:NodeType partitions:all")
    .WithRenderMode(MeshSearchRenderMode.List)
    .WithItemHref("/DataModelling/Explorer/Type/{path}")
```

`{path}` is the result's path percent-encoded into one url segment (`Acme/Order` becomes
`Acme%2FOrder`). The List, Table and Icons modes honour it. Only a link within the portal is
accepted: `WithItemHref` throws for a template that starts with anything but a single `/` or has no
`{path}`, and a client ignores such a template that reached it another way. Clients resolve it with
`MeshSearchControl.ResolveItemHref`.

Refine with any `With…` of the control (`WithCreateNodeType`/`WithCreateNamespace` for the "+",
`WithMaxColumns` for a grid). A view that has to COMPUTE something across the set (a total, a KPI)
computes it beside the catalog, never instead of it.

## A type declares its list

A catalog of hundreds of records is no use as cards. A **NodeType declares how its instances are
listed** — once, on the type — and every children catalog that lists them honours it:

```json
"content": {
  "$type": "NodeTypeDefinition",
  "listView": {
    "mode": "Table",
    "columns": [
      { "title": "Model",    "field": "content.model" },
      { "title": "Outcome",  "field": "content.outcome" },
      { "title": "Wall s",   "field": "content.wallSeconds", "format": "N0" },
      { "title": "Finished", "field": "content.finishedAt",  "format": "yyyy-MM-dd HH:mm" }
    ],
    "pageSize": 50,
    "sort": "content.finishedAt-desc"
  }
}
```

| Field | Meaning |
|---|---|
| `mode` | `Cards` (the default — the same as declaring nothing), `List` (one row per instance) or `Table` |
| `columns` | The table's columns — exactly the `MeshSearchColumn`s of [Table mode](#table-mode--columns-and-a-header-that-sorts): a title and the query selector each cell reads |
| `pageSize` | Hits per store-side page for a list of this type; `?pageSize=` in the URL wins |
| `sort` | The default order, a query sort selector applied in the store; a header click replaces it |

Where it applies:

- **Every child of one type.** The `Search` area of a node whose children are ALL of a declaring
  type renders the whole list that way — a page embedding `@@("area/Search")` over benchmark runs
  shows a paged table of runs, not a wall of cards.
- **The type's own catalog.** A NodeType definition's `Search` page (its instances) uses the
  declaration.
- **Grouped by type.** With `?groupBy=type`, each declaring type's **section** renders per its
  declaration while the other sections stay cards — the control carries one
  `MeshSearchTypeView` per declaring type (`MeshSearchControl.TypeViews`).
- **The URL still wins.** An explicit `?groupBy=` chooses the shape over a declaration (the section
  entries still ride along), and an explicit `?pageSize=` beats the declared one.

**How the catalog decides — without reading the children.** An ordinary node's `Search` page is a
template: the breadcrumbs and a `CatalogList` slot with the skeleton loading shape. The slot asks
the store WHICH types the catalog lists — one `select:path,nodeType limit:1` probe per distinct type,
each excluding the types already found (at most eight; past that the listing counts as mixed) — and
reads each found type's DEFINITION for its `listView`. No child's content is read to decide; the list
itself is still a query the GUI runs, and the slot re-renders only when the listed types or their
declarations change. The decision is the pure `MeshNodeLayoutAreas.ApplyTypeViews`.

---

## Table mode — columns and a header that sorts

When a catalog's rows are records a reader compares — submissions with a *received* and an
*offered* date, claims with a status and an amount — render the results as a **table**:
`MeshSearchRenderMode.Table` plus one `MeshSearchColumn` per column. Everything else about the
control stays as it was: the scope tabs, the search box, each scope's hidden query, the *Sort by*
dropdown, paging, and the row click (it opens the result exactly like a `List` row).

```csharp
Controls.MeshSearch
    .WithHiddenQuery("nodeType:Submission namespace:Acme sort:content.lastActivityAt-desc")
    .WithRenderMode(MeshSearchRenderMode.Table)
    .WithColumns(
        new MeshSearchColumn("Submission", "name"),
        new MeshSearchColumn("Received", "content.receivedOn"),
        new MeshSearchColumn("Offered", "content.offeredOn"),
        new MeshSearchColumn("Premium", "content.premium") { Format = "N0" });
```

- **`Field` is a query selector** — a node field (`name`, `nodeType`, `lastModified`) or a content
  path (`content.receivedOn`). The cell reads it exactly the way the store reads it for `sort:` and
  filters, so a column shows the very value it sorts by.
- **Cells are culture-independent.** Dates (typed, or the ISO strings JSON content carries) render
  as `yyyy-MM-dd` in the value's own offset; numbers use the invariant culture; `Format` takes any
  invariant .NET format (`yyyy-MM-dd HH:mm`, `N0`, `P1`). A missing value is an empty cell, a
  boolean is ✓ / ✗, a list is comma-separated.
- **A header click sorts in the STORE.** The first click on a column appends `sort:<field>` to the
  query the view sends, a second click on the same column `sort:<field>-desc`, a third flips it back;
  the header shows ▲ / ▼ (and `aria-sort`). Because the parser keeps the **last** `sort:`, the
  header's order wins over the hidden query's, a Sort-by option's and a typed one, and every filter
  stays. Paging restarts at page one on the new order. The rewrite is the pure
  `MeshSearchColumnSort.Toggle` / `MeshSearchColumnSort.Apply`.
- **Header vs. *Sort by* dropdown — the most recent choice wins.** A header click overrides the
  dropdown's ORDER but keeps the dropdown's result SET (an option such as *Last accessed* changes the
  set, not only the order). Picking a dropdown option clears the header sort, so the option's own
  order applies again. Switching scope tabs keeps the header sort when the new scope still shows
  that column, and clears it otherwise.
- **Columns per scope.** `MeshSearchScopeTab.Columns` replaces the control-level columns while
  that scope is active; a Table with no columns at all shows one *Name* column.
- **`Sortable = false`** on a column whose selector the store cannot order by; its header is then
  plain text.
- **What the columns read is loaded.** A Table needs `Content` for its `content.*` columns and the
  node field behind every other column (`description`, `lastModified`, …), so the view adds them to
  a hidden query whose own `select:` leaves them out (a `select:` without `content` yields nodes
  whose Content is null — the cells would silently stay empty).
- **A cell that holds a node PATH shows that node's NAME** when its column says so:
  `new MeshSearchColumn("Country", "content.country") { ShowsNodeName = true }`. The view collects
  the distinct paths those columns hold on screen, reads their names in ONE query
  (`path:("a" OR "b") scope:exact`), keeps them for the life of the view, and shows the path's last
  segment (`MeshSearchColumn.PathFallbackName` — `Crm/Country/CH` ⇒ `CH`) while the read is out or
  when a path cannot be read. The tooltip carries the same name. Sorting still orders by the stored
  path — the store has no name to sort by.
- **A selector with a hyphen** (`content.policy-id`) sorts ascending as `sort:content.policy-id-asc`:
  the parser reads the text after the last hyphen as the direction.

## A View switch — the reader picks cards or a table

The render mode an author sets is the DEFAULT, not a verdict: a catalog that opens as cards can
also let the reader see the same hits as a table. Declare the presentations the reader may pick —
the first is the default — and the columns the table shows:

```csharp
Controls.Catalog("Clients", "nodeType:Crm/Client is:main", "Card", new CatalogSort("Last activity", "sort:lastModified-desc"), 20)
    .WithViewModes(MeshSearchRenderMode.Flat, MeshSearchRenderMode.Table)
    .WithColumns(
        new MeshSearchColumn("Client", "name"),
        new MeshSearchColumn("Next step", "content.nextStepDate"),
        new MeshSearchColumn("Last activity", "lastModified"));
```

- **A *View* selector** (Cards · List · Grouped · Table) appears in the results header as soon as
  more than one mode is declared — also on a catalog that shows no view-options bar, because the
  switch is the author's offer, not a display option. One mode, or none, renders no selector and
  the control behaves exactly as before.
- **The first mode is the default** and `WithViewModes` sets it as `RenderMode` too, so a client
  that predates the switch renders the default. A later `WithRenderMode` to another OFFERED mode
  makes that one the default — the reader's default and the older client's mode never diverge.
- **Every authoring path validates**: `WithViewModes` on the control or on a scope tab, and the
  `ViewModes` initializers (`with { ViewModes = … }`) — an empty list or a non-switchable mode
  throws where the view is built, never silently shows no selector.
- **The choice is kept per browser**, like the other view-bar choices. A kept choice the author
  has since dropped falls back to the default instead of sticking.
- **Switchable are the presentations of the same result set in place**: `Flat` (cards), `List`,
  `Grouped` and `Table`. The browse surfaces (namespace tree, graph navigator, hierarchy) and the
  icon grid are not.
- **Table keeps the grouping.** A grouped view (`Grouped` + `WithGroupBy`) switched to Table shows
  one table per section, with the same counts — the reader trades cards for rows, not the
  analysis for a flat list.
- **Named group-by choices.** By default the view-options bar's *Group by* offers None, Type,
  Namespace and Category. A control that knows its records declares what is worth grouping by
  instead: `.WithGroupOptions(new MeshSearchGroupOption("Client", "namespace") { ShowsNodeName = true },
  new MeshSearchGroupOption("State", "content.state"))`. The dropdown then offers None plus exactly
  these, by label; each `Property` is a selector read like a column's `Field`, and a
  `ShowsNodeName` option heads each section with the node's name rather than its path. A
  `WithGroupBy` that equals an option's property shows as that option.
- **Per scope.** `MeshSearchScopeTab.ViewModes` replaces the control-level set while that scope is
  active, next to the scope's own `Columns`.
- The resolution is the pure `MeshSearchViewModes` (`Offered`, `Resolve`, `Label`, `Parse`), so
  every client reads a declaration and a kept choice the same way.

## A catalog app — a menu of catalogs with one query bar

When a page holds SEVERAL places a reader perceives as different (clients, partners, the deals,
"reply needed"), declare a **catalog app**: a menu of categories, each delegating to the catalog
above with its hidden queries, and ONE query bar shared by all of them. What the reader types is
appended after every hidden query of the active category and survives switching categories; it can
only narrow (anchoring terms are dropped from it). Full contract, adopters and requirements:
[Catalog App](/Doc/GUI/CatalogApp).

```csharp
new CatalogApp("Portfolio")
    .WithCategory("clients", "Clients", CatalogSearch.Of(clients, itemArea: "Card"))
    .WithCategory("deals", "Deals", CatalogSearch.Of(openDeals, "Open"), CatalogSearch.Of(wonDeals, "Won"))
    .Render(host);
```

---


## Listing containers by last activity

A roster of containers — clients, projects, cases — usually wants the one worked on most recently
first, and a container's own `lastModified` does not say that: the work lands on its descendants,
while the container itself is re-stamped by the platform. Put
[`sort:subtreeLastModified-desc`](/Doc/DataMesh/QuerySyntax) in the **hidden query** — the order
is the newest change anywhere below each hit, read under the viewer's own access, so a viewer's
order never reflects rows they cannot read:

```csharp
new MeshSearchControl()
    .WithHiddenQuery("nodeType:Crm/Counterparty scope:subtree partitions:all sort:subtreeLastModified-desc")
    .WithRenderMode(MeshSearchRenderMode.Flat);
```

The same string works as a `MeshSearchSortOption` query, so "Last activity" can sit in the view's
*Sort by* dropdown beside "Alphabetical":

```csharp
.WithSortOptions(
    new MeshSearchSortOption("Last activity", "nodeType:Crm/Counterparty scope:subtree partitions:all sort:subtreeLastModified-desc"),
    new MeshSearchSortOption("Alphabetical", "nodeType:Crm/Counterparty scope:subtree partitions:all sort:name"))
```

🚨 **Do not use `WithSortBy("subtreeLastModified")`.** `WithSortBy` (the control's `Sorting`) is a
CLIENT-side re-sort by a property of each rendered node, and the subtree key is not a property of
the node — every row would key equal. With no `Sorting` set, the view keeps the order the query
returned whenever the query carries a `sort:`, which is what this needs. The key is computed by
the query engine and costs one read per hit, so it is for container lists: a query matching more
than `MeshOperationOptions.SubtreeSortMaxCandidates` hits (500) fails with an error rather than
paying one read per row of the mesh. Full contract: [Query Syntax](/Doc/DataMesh/QuerySyntax) →
*Sorting containers by last activity*.

---

## How typed words are ranked

When the search box holds words and the query carries no `sort:`, hits are ordered by relevance,
and two kinds of hit always come first (MeshWeaver#7381):

1. **An exact name** — a node whose name (or id) is exactly what was typed, ignoring case.
2. **A Space** — so looking for a Space by its name finds the Space, not the slides and PDFs that
   mention it.

An exactly named Space leads an exactly named page, which leads a Space that only contains the words,
which leads everything else; inside each group the usual relevance order holds. A typed or declared
`sort:` (a catalog's default order included) replaces relevance entirely. The rule is the same on
every backend — see [Query Provider Parity](/Doc/Architecture/QueryProviderParity).

---

## Under the hood

The area is built on the `MeshSearchControl` — a hidden query (always applied) plus a visible query
(the search box) over the mesh, rendered through one of the modes above. `groupBy=namespace` uses a
per-level builder with child-count probes; `groupBy=type`/`category` group the result set by a node
property. The hidden query is just the [Query Syntax](/Doc/DataMesh/QuerySyntax) — e.g.
`namespace:ACME is:main -nodeType:NodeType`, extended with `scope:descendants` when `subtree` is on —
so anything you can express as a query, you can scope a catalog to.

You can declare the control directly in your own layout areas. This one searches the GUI
documentation you are reading — type into the box and the grid filters live:

```csharp --render MeshSearchLive --show-code
new MeshSearchControl()
    .WithTitle("GUI documentation")
    .WithHiddenQuery("namespace:Doc/GUI scope:descendants nodeType:Markdown")
    .WithNamespace("Doc/GUI")
    .WithRenderMode(MeshSearchRenderMode.Flat)
    .WithMaxColumns(3)
    .WithItemLimit(6)
    .WithPlaceholder("Search GUI docs…")
```

For just the autocomplete input — without the result grid — use the lighter `SearchBoxControl`:

```csharp --render SearchBoxLive --show-code
Controls.SearchBox
    .WithPlaceholder("Search the documentation…")
    .WithNamespace("Doc")
    .WithNavigateOnSelect(false)
    .WithMaxSuggestions(8)
```

The search box completes the query language as you type — qualifiers, values, content properties from
the NodeType's schema, node names and semantic matches: see [Query Autocomplete](/Doc/GUI/QueryAutocomplete).

### Picking a suggestion

- **A node suggestion opens the node.** Type `Layout` in the box above and pick *Layout Grid*: the
  browser goes to `/Doc/GUI/LayoutGrid`, the page itself — the box is not rewritten to `path:…`.
- **"Search “…”" looks for the term itself.** It is always in the list while the box holds text, and
  it searches the text as typed, combined with the hidden query (here
  `namespace:Doc/GUI scope:descendants nodeType:Markdown`). It is the first entry while you type a
  word, so Enter on an open list searches; inside a qualifier it is the last, so Enter still completes
  the qualifier.
- **Enter or the Search button** with no suggestion picked searches the typed text the same way.
- A typed `path:` or `namespace:` **narrows** the hidden query, it never replaces it: with the hidden
  `namespace:Doc/GUI nodeType:Markdown`, typing `path:Doc/GUI/LayoutGrid` and pressing Enter finds
  that one page, and `path:Doc/Architecture/Overview` finds nothing, because that page is not in
  `Doc/GUI` ([Two locations in one query](/Doc/DataMesh/QuerySyntax#two-locations-in-one-query)).

A picker (`OnNodeSelected`) and a click-message surface keep inserting `path:` for a node suggestion,
because they answer with the node, not its page.

Back to the [GUI overview](/Doc/GUI).
