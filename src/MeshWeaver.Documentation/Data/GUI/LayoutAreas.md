---
Name: Layout Areas
Category: Documentation
Description: Named rendering slots on hubs that define what UI each area displays — and how to compose views across node boundaries
Icon: /static/NodeTypeIcons/code.svg
---

Layout areas are **named rendering slots** registered on a message hub. Each area pairs a name with a view function that produces UI controls. When a client requests an area, the hub runs the matching view function and streams the result — live updates included when the view returns an observable.
<svg viewBox="0 0 760 260" xmlns="http://www.w3.org/2000/svg" style="width:100%;max-width:760px;height:auto;display:block;margin:20px auto;" font-family="sans-serif" font-size="13">
  <defs>
    <marker id="arr" markerWidth="8" markerHeight="8" refX="6" refY="3" orient="auto">
      <path d="M0,0 L0,6 L8,3 z" fill="currentColor" fill-opacity=".6"/>
    </marker>
  </defs>
  <rect x="20" y="20" width="200" height="220" rx="10" fill="#1e2a3a" stroke="currentColor" stroke-opacity=".25" stroke-width="1.5"/>
  <text x="120" y="45" text-anchor="middle" fill="currentColor" fill-opacity=".5" font-size="11" font-weight="600" letter-spacing="1">NODE HUB A</text>
  <rect x="40" y="55" width="160" height="38" rx="8" fill="#1e88e5"/>
  <text x="120" y="70" text-anchor="middle" fill="#fff" font-weight="600">Overview</text>
  <text x="120" y="85" text-anchor="middle" fill="#fff" font-size="11" fill-opacity=".85">WithView("Overview", …)</text>
  <rect x="40" y="103" width="160" height="38" rx="8" fill="#26a69a"/>
  <text x="120" y="118" text-anchor="middle" fill="#fff" font-weight="600">Content</text>
  <text x="120" y="133" text-anchor="middle" fill="#fff" font-size="11" fill-opacity=".85">WithView("Content", …)</text>
  <rect x="40" y="151" width="160" height="38" rx="8" fill="#5c6bc0"/>
  <text x="120" y="166" text-anchor="middle" fill="#fff" font-weight="600">Edit</text>
  <text x="120" y="181" text-anchor="middle" fill="#fff" font-size="11" fill-opacity=".85">WithView("Edit", …)</text>
  <rect x="40" y="199" width="160" height="30" rx="8" fill="#e53935" fill-opacity=".85"/>
  <text x="120" y="219" text-anchor="middle" fill="#fff" font-size="11">default → "Content"</text>
  <rect x="280" y="20" width="200" height="220" rx="10" fill="#1e2a3a" stroke="currentColor" stroke-opacity=".25" stroke-width="1.5"/>
  <text x="380" y="45" text-anchor="middle" fill="currentColor" fill-opacity=".5" font-size="11" font-weight="600" letter-spacing="1">NODE HUB B</text>
  <rect x="300" y="55" width="160" height="38" rx="8" fill="#1e88e5"/>
  <text x="380" y="70" text-anchor="middle" fill="#fff" font-weight="600">Overview</text>
  <text x="380" y="85" text-anchor="middle" fill="#fff" font-size="11" fill-opacity=".85">Splitter view</text>
  <rect x="300" y="103" width="160" height="38" rx="8" fill="#26a69a"/>
  <text x="380" y="118" text-anchor="middle" fill="#fff" font-weight="600">Thumbnail</text>
  <text x="380" y="133" text-anchor="middle" fill="#fff" font-size="11" fill-opacity=".85">WithView("Thumbnail", …)</text>
  <rect x="300" y="151" width="160" height="38" rx="8" fill="#f57c00"/>
  <text x="380" y="166" text-anchor="middle" fill="#fff" font-weight="600">LayoutAreaControl</text>
  <text x="380" y="181" text-anchor="middle" fill="#fff" font-size="11" fill-opacity=".85">embeds Hub A area</text>
  <rect x="540" y="70" width="200" height="100" rx="10" fill="#1a2530" stroke="#1e88e5" stroke-opacity=".6" stroke-width="1.5"/>
  <text x="640" y="95" text-anchor="middle" fill="currentColor" fill-opacity=".55" font-size="11" font-weight="600" letter-spacing="1">CLIENT</text>
  <text x="640" y="118" text-anchor="middle" fill="currentColor" fill-opacity=".75" font-size="12">requests area</text>
  <text x="640" y="137" text-anchor="middle" fill="currentColor" fill-opacity=".75" font-size="12">← streams UI controls</text>
  <text x="640" y="155" text-anchor="middle" fill="currentColor" fill-opacity=".75" font-size="12">live-updating</text>
  <line x1="460" y1="160" x2="535" y2="120" stroke="currentColor" stroke-opacity=".45" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="460" y1="75" x2="535" y2="100" stroke="currentColor" stroke-opacity=".45" stroke-width="1.5" marker-end="url(#arr)"/>
  <line x1="200" y1="118" x2="295" y2="165" stroke="#f57c00" stroke-opacity=".8" stroke-width="1.5" stroke-dasharray="5,3" marker-end="url(#arr)"/>
  <text x="238" y="152" text-anchor="middle" fill="#f57c00" fill-opacity=".85" font-size="11">LayoutAreaControl</text>
</svg>
*Layout areas are named slots on each hub; `LayoutAreaControl` composes them across node boundaries by embedding one hub's area inside another.*

# Registering Layout Areas

Add layout areas through the `AddLayout()` pipeline on `MessageHubConfiguration`:

```csharp
public static MessageHubConfiguration AddCodeViews(this MessageHubConfiguration configuration)
    => configuration.AddLayout(layout => layout
        .WithDefaultArea("Content")       // Rendered when no area name is specified
        .WithView("Content", Content)     // Simple read-only view
        .WithView("Overview", Overview)   // Splitter with navigation
        .WithView("Edit", Edit));         // Editor view
```

## Core Registration Methods

| Method | Purpose |
|--------|---------|
| `WithDefaultArea(name)` | Sets which area renders when the caller specifies an empty area name |
| `WithView(name, function)` | Registers a view function for the named area |

## View Function Signatures

A view function receives a `LayoutAreaHost` and `RenderingContext` and returns a control — or an `IObservable<UiControl?>` when the control tree itself must change shape. **A view that shows data is still a static control: a TEMPLATE that binds the data by path** ([Data Binding → Templates first, data later](../DataBinding)). It is on screen at the first render, shows a skeleton where a value has not arrived, and follows every later edit — the GUI resolves the bindings, the hub reads nothing:

```csharp
// A view of the hosting node — a template, bound by PATH. No read on the hub.
public static UiControl Overview(LayoutAreaHost host, RenderingContext ctx)
    => OverviewTemplate(host.Hub.Address.ToString());

public static UiControl OverviewTemplate(string nodePath) =>
    Controls.Stack
        .WithView(Controls.H2(new JsonPointerReference("companyName")) with
        {
            DataContext = LayoutAreaReference.GetMeshNodeDataContext(nodePath)   // the node's content
        })
        .WithView(Controls.Body(new JsonPointerReference("city")) with
        {
            DataContext = LayoutAreaReference.GetMeshNodeDataContext(nodePath)
        });
```

🚨 **Do not** return `host.Workspace.GetMeshNodeStream().Select(node => Controls…)` (or `GetStream<MeshNode>()`, or a query) for a view that only SHOWS data: the page waits for the slowest read, then shows a snapshot built on the hub. The worked samples are the Northwind demo's `Northwind/{Customer,Supplier,Employee,Product}` (MeshWeaver.Plugins, `test/samples/Graph/Data/`) — each with a `Test/` folder whose cases assert the template with `LayoutTemplate.DeferredViews`.

## Reading the Hosting Node's Own Content

This is the single most-reached-for thing in a NodeType's layout area — *"give me my node's content,
typed"* — and the name authors reach for does not exist.

🚨 **`LayoutAreaHost` has no `GetData<T>()`.** Its whole data surface is `GetDataStream<T>(string id)`
/ `UpdateData(string id, …)`, and those address the **layout area's own `/data/{id}` scratch space** —
form values, a filter, a selection — *not* the mesh node the hub is hosting. The two are unrelated
stores that happen to have similar-looking names.

What makes it cost an afternoon is the diagnostic. `host.GetData<MyContent>()` still **binds**, to
the unrelated extension `WorkspaceOperations.GetData<T>(this EntityStore store)`
(`src/MeshWeaver.Data/WorkspaceOperations.cs`), so the compiler does not say *"no such method"* — it
says:

```
CS1929: 'LayoutAreaHost' does not contain a definition for 'GetData' and the best extension method
        overload 'WorkspaceOperations.GetData<MyContent>(EntityStore)' requires a receiver of type
        'MeshWeaver.Data.EntityStore'
```

which reads as *"you passed the wrong receiver"* and sends the reader hunting for an `EntityStore` to
pass. There isn't one to find; the method was never the right one.

**To SHOW a field, do not read the node at all — bind it** (the template above): a
`JsonPointerReference` with `DataContext = LayoutAreaReference.GetMeshNodeDataContext(path)` is
resolved by the GUI through the same node stream, live.

**To COMPUTE something from it, the read is the node stream, and the no-argument overload means
"this hub's own node".** Keep that read in a FEED — a function that builds no control — and bind
its output into a control declared up front with `Template.Bind`, which writes each value to
`/data/{id}`:

```csharp
public static UiControl Employment(LayoutAreaHost host, RenderingContext _)
    => Controls.Stack
        .WithView(Controls.H2("Employment"))
        .WithView(EmploymentFeed(host).Bind(markdown => Controls.Markdown(markdown), "employment"));

// The FEED: reads, computes, builds no control. Errors are logged and shown, never swallowed.
public static IObservable<string> EmploymentFeed(LayoutAreaHost host)
    => host.Workspace.GetMeshNodeStream()                       // no argument = the hosting node
        .Select(node => node.ContentAs<MyContent>(host.Hub.JsonSerializerOptions))
        .Select(content => content is null ? "*No data.*" : Render(content))
        .Catch<string, Exception>(ex => { /* log */ return Observable.Return("*Could not be read.*"); });
```

`samples/Graph/Data/PythonDemo/PrimeReport` (this repository) and the Northwind demo's
`Northwind/Employee` (MeshWeaver.Plugins, `test/samples/Graph/Data/`) are the worked examples.

`host.Workspace.GetMeshNodeStream()` is the read, and `GetMeshNodeStream(path)` reads any *other*
node through the same process-wide `IMeshNodeStreamCache`. Several framework areas still read it
and build their controls out of the values (`ExportLayoutArea`, `MarkdownOverviewLayoutArea`,
`MeshNodeLayoutAreas`, …); they are on the shrink-only inventory `test/LayoutAreaDataBakeSites.allow`
and are being converted — copy the samples, not them.

Three rules travel with it:

- 🚨 **Never cast the content.** `node.Content is MyContent` is a trap-door that yields a **silent
  null** for the three cases that actually occur in a live mesh — untyped JSON from an unresolvable
  `$type`, the as-written `JsonObject` before materialization, and a same-named type from another
  collectible assembly (every NodeType recompile mints one). The view renders empty with no
  exception and nothing to grep. Use `ContentAs<T>(hub.JsonSerializerOptions)` — in a feed; a
  view that only SHOWS a field binds it by pointer and never holds the content at all.
- 🚨 **Never `.Take(1)`** on the stream feeding a view or a feed — it freezes the binding at the
  first emission and the area stops tracking the node.
- **Writing back** is `GetMeshNodeStream(path).Update(current => current with { … })`, the only
  mutation API — and it returns a **cold** observable, so the write does not happen until you
  `.Subscribe(_ => { }, ex => logger.LogWarning(ex, …))`. Do it from a synchronous click handler
  (see the 🚨 note under [Edit View with Save and Cancel](#edit-view-with-save-and-cancel) below);
  never `async ctx =>`.

Any literal a viewer reads — the empty-state text the `??` fallbacks elide above — goes through
`host.Localize("key")` with the key in **both** `strings.en.json` and `strings.de.json`; see
[Cross-Renderer Authoring](../CrossRendererAuthoring).

See [Data Binding](../DataBinding), [CQRS and Content Access](/Doc/Architecture/CqrsAndContentAccess)
and [Requesting Work via stream.Update()](/Doc/Architecture/RequestViaStreamUpdate).

## Navigating Between Areas

Use `LayoutAreaReference` and `ToHref()` to build navigation links between areas on the same hub or across node boundaries:

```csharp
// Navigate to the Edit area of the current hub
var editHref = new LayoutAreaReference("Edit").ToHref(hubAddress);
Controls.Button("Edit").WithNavigateToHref(editHref);

// Navigate to a specific area on a different node
var overviewHref = new LayoutAreaReference("Overview").ToHref(otherNodePath);
new NavLinkControl("View Code", FluentIcons.Code(), overviewHref);
```

# Composing Views Across Hubs with LayoutAreaControl

`LayoutAreaControl` embeds a layout area from one hub inside another hub's view. This is the primary mechanism for composing UI across node boundaries:

```csharp
// Embed the default area of a target hub
new LayoutAreaControl(targetAddress, new LayoutAreaReference(""))

// Embed a specific named area
new LayoutAreaControl(targetAddress, new LayoutAreaReference("Thumbnail"))
```

## How the Default Area Resolves (and Avoids Infinite Recursion)

When the `LayoutAreaReference` has an empty area name, the target hub resolves its **default area** — the one registered via `WithDefaultArea`. This behaviour is the key to safe composition: an `Overview` area can embed a `Content` pane without looping back to itself.

> **Example — Code node Overview Splitter**
>
> The Code node sets `Content` as its default area (a simple markdown code block) and `Overview` as a Splitter. The Splitter's right pane uses `LayoutAreaControl(address, "")`, which resolves to `Content` — not back to `Overview` — so there is no infinite recursion:
>
> ```csharp
> // In AddCodeViews:
> .WithDefaultArea("Content")     // Default = simple code block
> .WithView("Content", Content)   // Simple markdown view
> .WithView("Overview", Overview) // Splitter with code list + embedded Content
>
> // In the Overview Splitter's right pane:
> new LayoutAreaControl(hubAddress, new LayoutAreaReference(""))
> // ^ Resolves to "Content" (the default), NOT "Overview"
> ```

## Embedding an area inside a container control

The two mechanisms in [Combining Layout Areas](../CombiningLayoutAreas) — the `@@` live embed and the `--render` cell — put an area into **markdown flow**. A layout can also emit a `LayoutAreaControl` **directly as a child of a container control**, which is what a page composed of blocks does:

```csharp
Controls.Stack
    .WithView(Controls.Markdown(intro), "Intro")
    .WithView(new LayoutAreaControl(new Address(childPath), new LayoutAreaReference("")), "Cell")
    .WithView(Controls.Markdown(epilogue), "Epilogue");
```

`Controls.Stack` renders a flex box, so the embedded area is a **flex item**. Two sizing contracts follow, and the framework — not the author — selects between them:

| Context | How it is sized |
|---|---|
| **Top-level area** (a routed page, or the side panel) | Fills the available height. Marked with the `fill-area` class. |
| **Embedded area** (anything else) | Sized by its own content, so the blocks around it flow normally. |

An embedded area must never be given a zero flex basis or lose its min-content floor: its box would collapse while its content renders at full height, and the content would paint over the block below it. `LayoutAreaView.razor.css` keeps the fill sizing behind `.fill-area` for exactly this reason.

The example below is that composition, rendered live — the embed takes its natural height and the text beneath it stays clear of it:

```csharp --render EmbeddedAreaInStack --show-code
using MeshWeaver.Layout;
using MeshWeaver.Data;        // LayoutAreaReference
using MeshWeaver.Messaging;   // Address — the kernel pre-imports neither

// Two things this example pins down, both easy to get wrong:
//  • the address must be an Address, not a bare string — the parameter is typed `object`, so a
//    string compiles and then silently renders an empty area;
//  • prefer naming the area. An empty reference resolves to the target's DEFAULT area, as
//    described above — which is whatever that node registered, not necessarily the one you
//    want. Embedding this page's default rendered nothing; "Overview" renders its content.
Controls.Stack
    .WithView(Controls.Markdown("**Above the embed.**"))
    .WithView(new LayoutAreaControl(
        new Address("Doc/GUI/DataGrid"), new LayoutAreaReference("Overview")))
    .WithView(Controls.Markdown("**Below the embed** — this text must not be painted over."))
```

# Principle: Define Layout Areas Close to Their Object

Layout areas belong in the same module as the object they represent. This keeps each node type **self-contained and composable** — a parent never needs to know how a child node renders itself, only which area to link to.

- **Code views** are defined in `CodeLayoutAreas` and registered via `AddCodeViews()` on Code node hubs
- **Markdown views** are defined in `MarkdownLayoutAreas` and registered via `AddMarkdownViews()`
- **NodeType views** are defined in `NodeTypeLayoutAreas` and registered via `AddNodeTypeView()`

```csharp
// In NodeTypeLayoutAreas — the parent just links to the Code node's own area:
var codeHref = new LayoutAreaReference(CodeLayoutAreas.OverviewArea)
    .ToHref(codeNode.Path);
new NavLinkControl(codeNode.Name, icon, codeHref);
```

The Code node handles all of its own display logic. The parent simply points at it.

# Page Width — a node page fills the window

A node page **fills the content pane**; there is no centred column by default. This is the one
wide-window rule shared by every client (MeshWeaver.Plugins#5317, `clients/react/src/theme/layout.ts`,
mirrored in the Blazor `standard-page-layout.css`):

- **The shell owns the gutter**, which grows with the window: 16px below 760px (a phone), 24px from
  760px, 32px from 1280px, 48px from 1920px. The page adds its own 24px inner padding.
- **Reading text keeps its measure**: a rendered markdown's own paragraphs, lists, quotes and headings
  stop at **100ch**, left-aligned beside the navigation.
- **Structure takes the full width**: tables, data grids, code, images, card grids and authored HTML
  blocks are not capped.

`MeshNodeLayoutAreas.GetContainerStyle(host)` is the container every built-in node page (and every
module page that wants the same geometry) applies. A width is **opt-in** — the caller's
`maxWidthOverride`, then the node type's `PageMaxWidth`, then the hub's
`configuration.Set(new PageLayoutOptions { MaxWidth = "960px" })` — and a declared width is a centred
column of that width. Until 2026-11 an undeclared width was a centred 1200px column, which stranded
the page in the middle of a wide window with empty bands on both sides.

# Common Patterns

## Filling the height of the page

A top-level area is given the full height of the page: the area's root control (typically a `Controls.Stack`) is stretched to it, and the page scrolls when the content is taller. The stack does **not** stretch its children: a heading, a form and a button keep their natural height, so short content stays short at the top instead of being spread out.

A child that should take the screen asks for it, and it then shares the stack's height with its siblings:

```csharp
Controls.Stack
    .WithView(Controls.H2("Report"))
    .WithView(Controls.Embed(url, "Report"))   // a framed document: 85vh by default, never a fixed 600px
    .WithView(Controls.Button("Apply"))
```

- A framed document or app (`Controls.Embed`) defaults to `85vh`, so it fits any screen; pass `.WithHeight("...")` for another length.
- Any other control takes the rest of the stack with `.WithHeight("100%")`: the heading and the button keep their space and the control gets what is left.

## Splitter with Nav Menu and Content Pane

A horizontal splitter with a collapsible left navigation and a fluid content area — used by NodeType and Code nodes:

```csharp
Controls.Splitter
    .WithSkin(s => s.WithOrientation(Orientation.Horizontal)
        .WithWidth("100%").WithHeight("calc(100vh - 100px)"))
    .WithView(
        BuildNavMenu(),   // Left: navigation menu
        skin => skin.WithSize("280px").WithCollapsible(true))
    .WithView(
        BuildContent(),   // Right: main content
        skin => skin.WithSize("*"));
```

## Read-Only View with Edit Button

Display content alongside a button that navigates to the Edit area:

```csharp
var editHref = new LayoutAreaReference("Edit").ToHref(hubAddress);

Controls.Stack
    .WithView(Controls.H1(title))
    .WithView(Controls.Button("")
        .WithIconStart(FluentIcons.Edit())
        .WithNavigateToHref(editHref));
```

## Edit View with Save and Cancel

An editor that commits changes and redirects back to the Overview:

```csharp
Controls.Button("Save").WithClickAction(ctx =>
{
    // ... save logic — compose it as an observable and Subscribe; never await here ...
    var viewHref = new LayoutAreaReference("Overview").ToHref(hubAddress);
    ctx.Host.UpdateArea(ctx.Area, new RedirectControl(viewHref));
    return Task.CompletedTask;
});

var cancelHref = new LayoutAreaReference("Overview").ToHref(hubAddress);
Controls.Button("Cancel").WithNavigateToHref(cancelHref);
```

> 🚨 The handler is **synchronous** — `ctx => { …; return Task.CompletedTask; }`, never `async ctx =>`. An async click handler runs its continuation on the wrong scheduler and deadlocks the layout pump under load. Work that needs I/O is composed as an `IObservable<T>` and `.Subscribe(...)`d from inside the handler; the handler itself returns immediately. See [Observables](/Doc/GUI/Observables) and [Asynchronous Calls](/Doc/Architecture/AsynchronousCalls).
>
> The button shows itself pressed until the owner confirms the click. To keep it pressed until a write is CONFIRMED — and to jump to a progress view the moment it is — return the write's observable from `WithReactiveClickAction(ctx => IObservable<Unit>)` (the framework subscribes it) and add `.WithNavigateOnAccepted(href)`. See [Buttons: Pending State & Navigate-on-Accepted](../ButtonPendingState).

## Live Demo

The cell below shows a self-contained layout area composed from a stack of controls — the same building blocks used for every area above:

```csharp --render LayoutAreaDemo --show-code
MeshWeaver.Layout.Controls.Stack
    .WithView(MeshWeaver.Layout.Controls.H4("Layout Area — live render"))
    .WithView(MeshWeaver.Layout.Controls.Markdown(
        $"This area was rendered at **{DateTime.Now:HH:mm:ss}**. " +
        "In a real hub it would update reactively whenever its data changes."))
    .WithView(MeshWeaver.Layout.Controls.Button("Navigate to Edit area"))
```

# Re-rendering an Area: Only the Newest Queued View Renders

A view that re-emits faster than its stream applies renders queues one full render per emission. A queued render of an area is therefore **skipped when a newer render of the same area is already queued behind it** — only the newest view is rendered, at its own position in the queue, and data written with `host.UpdateData` keeps its order around it (MeshWeaver#5532, #8774).

A render is **not** skipped while a caller's read is queued behind it. `host.Update(collection, fn)` runs `fn` on the stream's turn, and `fn` may read any area of the store (`host.GetControl(area)`), so a render queued ahead of `fn` is not skipped for a newer render queued behind `fn` — whichever thread posted it — and `fn` sees the view of every render of that area posted before it — never an area with no view at all once one has been posted (MeshWeaver#9501). A read queued before the area's **first** render still sees no view: nothing has been rendered yet that it could see. The newer render decides, once it is queued, whether a read may sit between it and the render before it; when it cannot tell (a read still being posted), the older render is rendered rather than skipped. Two limits follow: a write that cannot read an area belongs on `host.UpdateData` (or a data feed), which does not count as a read and keeps the flood protection; and a job posted straight on `host.Stream.Update` is not seen by the host and is not covered.

# See Also

- [Adding Controls to a UI](../ContainerControl) — Container types and `WithView`
- [Data Binding](../DataBinding) — How data flows between server and UI
- [Adding Editable Forms](../Editor) — Auto-generated forms from records
- [Observables](../Observables) — Reactive views that update when data changes
- [Slides & Decks](../SlidesAndDecks) — the Slide and Deck node types, with slide order declared externally in the deck
