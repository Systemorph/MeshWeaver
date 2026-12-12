---
Name: Graphical User Interface
Category: Documentation
Description: Build reactive UIs entirely from C# — controls, layout areas, data binding, and observables, with no frontend framework required.
Icon: /static/DocContent/GUI/icon.svg
---

<div style="background: linear-gradient(135deg, #00695c 0%, #00897b 100%); border-radius: 18px; padding: 40px 34px; margin: 4px 0 30px 0; color: #fff;">
  <div style="font-size: 2.1rem; font-weight: 800; letter-spacing: -0.02em; line-height: 1.15;">Graphical User Interface</div>
  <div style="font-size: 1.05rem; opacity: 0.92; margin-top: 10px; max-width: 720px; line-height: 1.55;">
    Build reactive user interfaces entirely in C#. Controls are immutable records, rendered server-side and streamed to the browser — no JavaScript framework, no manual DOM updates.
  </div>
</div>

# How it works

MeshWeaver's UI model has three interlocking ideas. Once they click, building rich interfaces is surprisingly straightforward.

## 1. Controls are immutable records

Every control is a plain C# record. `With*` methods return **new instances** — the original is never mutated:

```csharp --render ImmutableControlsDemo --show-code
var button1 = Controls.Button("Click me");
var button2 = button1.WithId("myButton");  // button1 is unchanged
button2
```

This means control definitions are pure data. You can safely share, copy, and compose them without worrying about side effects. A control doesn't *render* anything until it's placed in a layout area.

## 2. Rendering is declarative and area-based

Instead of describing how to update the DOM, you describe *what* each named area should show. Only the affected area re-renders when its data changes — sibling areas are never disturbed:

```csharp
Controls.Stack
    .WithView(Controls.H1("Dashboard"))                 // Static — rendered once
    .WithView(liveDataStream.Select(d => ShowData(d)))  // Dynamic — updates on each emission
    .WithView(Controls.Button("Refresh"))               // Static — rendered once
```

Container structure is fixed; only observable-backed slots re-render.

## 3. Reactivity comes from `IObservable<T>`

Pass any `IObservable<T>` as a view and the content updates automatically. Subscriptions are created and disposed for you as areas mount and unmount:

```csharp --render LiveCounterDemo --show-code
var counter = Observable.Interval(TimeSpan.FromSeconds(1));

Controls.Stack
    .WithView(counter.Select(n => Controls.Label($"Count: {n}")))
```

No callbacks to wire up. No teardown code to write — the counter below is ticking live.

---

## Live example

```csharp --render GuiOverviewDemo --show-code
Controls.Stack
    .WithView(Controls.H4("MeshWeaver UI — live from the kernel"))
    .WithView(Controls.Markdown($"Rendered at **{DateTime.Now:HH:mm:ss}** — controls are plain C# records."))
    .WithView(Controls.Button("A static button (no action wired here)"))
```

---

## Where to go next

Browse the full set of controls, layout primitives, and data-binding guides:

| Topic | Description |
|---|---|
| [Layout Areas](LayoutAreas) | Named rendering slots — how the hub decides what to show and where |
| [Container Controls](ContainerControl) | Stack, Tabs, Toolbar, Splitter, Layout — composing areas together |
| [Layout Grid](LayoutGrid) | CSS-grid-based two-dimensional layouts |
| [Data Binding](DataBinding) | Two-way reactive binding via JSON Pointers — the contract every backend area must follow |
| [Static vs. Dynamic Views](Observables) | When areas re-render and how to control update frequency |
| [Displaying Times](DisplayTimes) | Stored instants are UTC — render them in the viewer's own zone, and which values must NOT be converted |
| [DataGrid](DataGrid) | Tabular data with sorting, filtering, and row actions |
| [Form Input Controls](InputControls) | Checkboxes, switches, date pickers, list selectors, radio groups, node picker — each rendered live |
| [Badges, Icons & Status](DisplayControls) | Badges, icons, progress bars, spacers, menu items, and card skins |
| [Message Bars & Links](MessageBarAndLink) | Info / success / warning / error banners with an optional action, and inline text links with safe hrefs — never hand-built HTML |
| [Chip Bars, Breadcrumbs & Field Strips](ChipBar) | A journey or workflow as a row of navigating chips, a small uppercase trail of links, and a compact label-value line for cards — theme-aware, built from Stack, Badge and Label |
| [Navigation Menus](Navigation) | NavMenu, NavGroup, NavLink — collapsible side navigation |
| [Code, Diff & Markdown Editors](CodeEditor) | Monaco-backed source editing, diffs, and markdown authoring |
| [Node Cards & Catalogs](NodeCards) | Cards, thumbnails, live node collections, and grouped catalogs |
| [Mesh Search & Catalogs](MeshSearch) | One URL-driven `Search` area per node — group by namespace/type/category, drill down, embed with `@@` |
| [Configurable Home & Space Pages](ConfigurablePages) | Your home / Space Overview is one editable markdown page that embeds regions with `@@` |
| [Editor](Editor) | Auto-generated editable forms from C# records |
| [Attributes](Attributes) | Declarative style, visibility, and validation annotations |
| [Side Panel](SidePanel) | Slide-in panels for detail views and settings |
| [Reactive Dialogs](ReactiveDialogs) | Modal dialogs backed by observable state |
| [Buttons: Pending State & Navigate-on-Accepted](ButtonPendingState) | Every clickable button shows itself pressed until the owner confirms the click — and can jump straight to a progress view on acceptance |
| [Node Menu](NodeMenu) | Context menus on mesh nodes |
| [Profile Page](ProfilePage) | The owner's profile page — picture upload, display name, language, bio — and how modules add sections to it |
| [File Actions](FileActions) | How a package offers an action on content files of the kinds it handles — "Edit picture" on every photo |
| [What's New in the header](WhatsNewHeader) | The ✨ header entry that opens the newest release notes, and the per-user dot that shows until you have opened them |
| [Unreadable Content Is Not Empty Content](UnreadableContentIsNotEmpty) | An empty state is an INVITATION — rendering it over content the view could not interpret is how the stored text gets overwritten |
| [React Frontend](React) | The client-side React frontend — same `UiControl` contract, rendered in the browser over gRPC-web: running it, rendering, theming, chat, testing |
| [Custom Blazor Controls](BlazorCustomControls) | Extend the Blazor portal with your own control — a `UiControl` subclass + a `BlazorView`, registered with `WithView`; ships from core, a pack, or a plugin at runtime |
| [Custom React Controls](ReactCustomControls) | Extend the React renderer with your own control — server-side `$type` + a React registry entry |
