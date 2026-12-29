---
Name: Form Input Controls
Category: Documentation
Description: The individual input controls — checkboxes, switches, date pickers, text areas, list selectors, radio groups, and the mesh-node picker — each rendered live.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="6" rx="2"/><rect x="3" y="14" width="18" height="6" rx="2"/><path d="M7 7h.01"/><path d="M7 17h.01"/></svg>
---

# Form Input Controls

Every input control is an immutable record bound to a value. When the [Editor](../Editor) macro
generates a form it *picks these controls for you* based on property types and attributes — but each
control is equally usable on its own inside any container. This page shows each one live.

All input controls derive from `FormControlBase` and share the same fluent surface:

| Method | Purpose |
|---|---|
| `WithLabel(object)` | Field label shown above/beside the input |
| `WithDisabled(object)` | Disable interaction |
| `WithRequired(object)` | Mark as required |
| `WithPlaceholder(object)` | Hint text when empty |

In a real layout area the `Data` argument is usually a `JsonPointerReference` into the area's data
store (see [Data Binding](../DataBinding)); in these standalone demos it is a plain value.

---

# Slider

`SliderControl` binds a number to a range slider — decimal steps included — and, with
`WithNumberInput()`, puts a number input beside the track bound to the same value, so a value can be
slid or typed exactly. The renderer writes a JSON number, clamped to the range and snapped to the step
(`SliderControl.Normalize`); text that is not a number is shown as invalid and not written.

```csharp
Controls.Slider(new JsonPointerReference("factor"), 0.5, 3.0, 0.01)   // bound, with number input
    .WithFormat("0.00", "×")
    .WithLabel("Adjustment");
```

On a content record, declare it with `[Slider(min, max, step)]` (see [Attributes](../Attributes)) and
the Editor macro and the node content editor render it for you.

---

# Checkbox and Switch

`CheckBoxControl` binds a boolean to a classic checkbox; `SwitchControl` is the same boolean as a
toggle, with optional state messages.

```csharp --render InputCheckboxSwitch --show-code
Controls.Stack
    .WithView(Controls.CheckBox(true).WithLabel("Send me release notes"))
    .WithView(Controls.CheckBox(false).WithLabel("Enable experimental features"))
    .WithView(Controls.Switch(true)
        .WithLabel("Live updates")
        .WithCheckedMessage("Streaming")
        .WithUncheckedMessage("Paused"))
```

---

# Colour

`Controls.Text(...).WithColorPicker()` is a text field that shows its colour and opens the browser's colour
picker. The bound value is a CSS colour, `#rrggbb`. Keep a plain text field on the same pointer beside it when
people should be able to type an exact value. A renderer that does not know the flag shows the plain text field.

```csharp --render InputColour --show-code
Controls.Text("#2563eb").WithLabel("Accent").WithColorPicker()
```

---

# Theme Switch

`AppearanceControl` lets the visitor choose how the site looks. On its own it is the whole settings panel (light, dark or system, accent colour, text direction). For a page header, `WithToggleOnly()` draws a single icon button:

```csharp
new AppearanceControl().WithToggleOnly()
```

The button shows a sun while the page is dark and a moon while it is light, and one click shows the opposite of what is on screen, also for a visitor who follows the system setting. The choice is kept in the visitor's browser and shared with every other theme switch of the site, so the area holds no state for it.

---

# Date and Time

`DateTimeControl` renders a date picker bound to a `DateTime` value. The `Editor` macro selects it
automatically for `DateTime` properties.

```csharp --render InputDateTime --show-code
Controls.Stack
    .WithView(Controls.DateTime(DateTime.Today.AddDays(14))
        .WithLabel("Review deadline"))
    .WithView(Controls.DateTime(new DateTime(2026, 1, 1))
        .WithLabel("Effective from"))
```

---

# Text Area

`TextAreaControl` is the multi-line counterpart of `Controls.Text` — use it for notes, descriptions,
and anything longer than a single line.

```csharp --render InputTextArea --show-code
new TextAreaControl(
        "Ordered 25 units on 2026-06-28.\n" +
        "Awaiting delivery confirmation from the supplier.")
    .WithLabel("Order notes")
    .WithRows(4)
```

---

# List Selection: Select, Combobox, Listbox

Three controls cover single-selection from a list of `Option<T>` values. They share the same
`(data, options)` shape and differ only in presentation:

| Control | Presentation | Reach for it when… |
|---|---|---|
| `Controls.Select` | Closed dropdown | The default — compact, familiar |
| `Controls.Combobox` | Dropdown with free-text filtering | The list is long enough to search |
| `Controls.Listbox` | Always-open list | The choice should stay visible |

```csharp --render InputListControls --show-code
var currencies = new[]
{
    new Option<string>("CHF", "Swiss Franc (CHF)"),
    new Option<string>("EUR", "Euro (EUR)"),
    new Option<string>("USD", "US Dollar (USD)"),
    new Option<string>("GBP", "British Pound (GBP)")
};

Controls.Stack
    .WithView(Controls.Select("CHF", currencies).WithLabel("Reporting currency (Select)"))
    .WithView(Controls.Combobox("EUR", currencies).WithLabel("Trade currency (Combobox)"))
    .WithView(Controls.Listbox("USD", currencies).WithLabel("Settlement currency (Listbox)"))
```

---

# Radio Group

`RadioGroupControl` shows every option at once as radio buttons. The third argument is the value
type name (used to type the selection client-side) — `"String"` for string options.

```csharp --render InputRadioGroup --show-code
var riskProfiles = new[]
{
    new Option<string>("Conservative", "Conservative — capital preservation"),
    new Option<string>("Balanced",     "Balanced — mixed growth and income"),
    new Option<string>("Dynamic",      "Dynamic — long-term growth")
};

Controls.RadioGroup("Balanced", riskProfiles, "String")
    .WithLabel("Investment risk profile")
```

---

# Mesh Node Picker

`MeshNodePickerControl` selects a **mesh node** and stores its PATH. Scope the candidate set with
[query syntax](/Doc/DataMesh/QuerySyntax) — here it offers the pages of this documentation area:

```csharp --render InputNodePicker --show-code
Controls.MeshNodePicker("Doc/GUI/DataGrid")
    .WithQueries("namespace:Doc/GUI scope:descendants nodeType:Markdown")
    .WithMaxResults(10)
    .WithLabel("Pick a documentation page")
```

This is the standard control whenever content references other content — never hand-build a select
over node paths.

---

# Signature Pad

`SignaturePadControl` is the hand-drawn signature of a paper contract: a canvas the viewer signs
on with a finger, a pen or the mouse, over a signature line. The bound value is the drawn
signature as a PNG data URL (`data:image/png;base64,…`), empty while nothing has been drawn.
**Done** pushes the image into the bound stream — never each stroke — and **Clear** empties it.
A value that is already set renders as the stored image, so a signature that was given shows
where it was given. Made for a phone or a tablet as much as for a desktop.

```csharp --render InputSignaturePad --show-code
Controls.Stack
    .WithView(Controls.SignaturePad("")
        .WithLabel("Signature")
        .WithPlaceholder("Sign here")
        .WithWidth(480).WithHeight(160)
        .WithPenColor("#1a237e"))
```

| Method | Purpose | Default |
|---|---|---|
| `WithWidth(int)` / `WithHeight(int)` | Drawing size in CSS pixels | 480 × 160 |
| `WithPenColor(string)` | Pen colour (any CSS colour) | `#1a237e` |
| `WithPlaceholder(object)` | The hint under the signature line | localized *Sign here* |
| `WithClearButton(object)` · `WithClearButton()` | Offer the Clear button (bindable, like `WithPenColor`) | `true` |

The two buttons, the hint and the canvas's accessible name are catalog keys (`signaturePad.*`), so a
German reader is handed *Hier unterschreiben*, *Löschen*, *Fertig*.

---

# Image Canvas

`ImageCanvasControl` is a picture the viewer edits by **dragging on it** — a crop region with
handles on its edges and corners, and vector shapes (annotations) drawn, selected, moved and deleted
on the picture. It is a thin overlay, never a second image renderer: the control
draws the picture exactly as given (the server has already rendered it) and, on top, only the crop
frame and its handles. A drag is shown locally while it lasts and commits **once, on release**, as
ordinary field edits of the four bound trims; the server re-renders and the new picture flows back.

The trims are in **model units** — the picture's full extent is `ModelWidth × ModelHeight`
(typically the source image's pixels), whatever size it is drawn at — and each is the amount
removed from that edge. Before writing, a renderer applies `ImageCanvasCrop.Normalize`: trims are
clamped so at least one unit remains, and the edge being dragged stops at the opposite one instead
of pushing it. A corner moves two edges at once and passes both
(`Normalize(ImageCanvasEdge.Top, ImageCanvasEdge.Left)`).

```csharp --render InputImageCanvas --show-code
Controls.Stack
    .WithView(Controls.ImageCanvas(
            "data:image/svg+xml;utf8,<svg xmlns='http://www.w3.org/2000/svg' width='400' height='240'><rect width='400' height='240' fill='%234f46e5'/><circle cx='200' cy='120' r='70' fill='%23facc15'/></svg>",
            "A yellow circle on a blue background")
        .WithModelSize(400, 240)
        .WithCrop(40, 20, 40, 20))
```

| Method | Purpose | Default |
|---|---|---|
| `WithModelSize(width, height)` | The picture's full extent in model units — required for the crop tool | — |
| `WithCrop(left, top, right, bottom)` | Bind the crop tool to the four trims (typically `JsonPointerReference`s into the node) | no crop tool |
| `WithShapes(shapes, tool, newShape?)` | Bind the shape tools: a list of shapes, the active `ImageCanvasTool`, and the template a new shape copies (its colour, stroke…) | no shape tools |
| `WithSelection(selected)` | Bind the selected shape's index in the list, which the renderer writes and follows (-1 = none) | selection stays inside the renderer |
| `WithMaxHeight(object)` | The tallest the picture is drawn (CSS length); its width never exceeds the container | `70vh` |
| `WithAlt(object)` | The picture's accessible name | — |

## Shapes

With `WithShapes` bound, the viewer works on a list of shapes with the active tool. The renderer
still draws no shape itself — they are part of the server-rendered picture; it hit-tests them,
outlines the selected one and shows the gesture in progress. Every finished gesture writes the
**whole list** back once:

| Tool (`ImageCanvasTool`) | Gesture | Result |
|---|---|---|
| `Rectangle`, `Ellipse`, `Line`, `Arrow`, `Highlight`, `Blur` | drag | appends a shape from the press to the release |
| `Text` | click | appends a point shape anchored at the click (the left end of its baseline) |
| `Select` (and any unknown value) | click / drag / keys | selects the topmost shape under the pointer, moves it; arrows nudge it (Shift = 10), Delete removes it, Escape deselects |
| `Select`, on a selected **box** | drag a handle | resizes it by the dragged edges (`ImageCanvasShape.Resize`) |

An element needs only the geometry of `ImageCanvasShape` — `kind, x, y, x2, y2` in model units, plus
`text` and `fontSize` for a text shape, and an optional `keepAspect`. Every other property (colour, stroke width, a `$type`) is
carried through unchanged, so a package keeps its own shape record; a new element copies the
`newShape` template and sets its kind and points. The rules — topmost hit wins, segments hit by
distance and boxes by inside, a move clamped to the picture, a press shorter than
`ImageCanvasShapes.DragThreshold` screen pixels is a click — are `ImageCanvasShapes`, and every
renderer applies them.

**Resizing.** A selected box (any span that is not a `Line` or an `Arrow`) shows handles on its
outline: eight, or only the four corners when the element says `keepAspect: true`. Dragging one
applies `ImageCanvasShape.Resize`. Freely, the dragged edges move with the pointer, stay on the
picture and stop one unit short of the opposite edge. With `keepAspect` the opposite corner stays
fixed and both sides scale by one factor, the pointer's projection onto the box's diagonal, so a
placed picture (a logo on a photo) can be enlarged or shrunk but never stretched. A point (text) or
a segment has no handles.

**The selection.** Bind `WithSelection` to a number and the renderer writes the full-list index of
the selected shape there: on a click that selects or deselects, on drawing (the new shape becomes
selected), on Delete and Escape (-1). It also follows the value, so a page that sets it selects a
shape. The point is the page beside the canvas. The renderer only knows a shape's geometry, so
everything else about it (its colour, its text, its size) is edited by the page, and the page needs
to know WHICH shape: with the index it binds a colour field or a text field to that element of the
list. An index outside the list, or one that points at an entry that is not a shape, means no
selection.

```csharp --render InputImageCanvasShapes --show-code
Controls.Stack
    .WithView(Controls.ImageCanvas(
            "data:image/svg+xml;utf8,<svg xmlns='http://www.w3.org/2000/svg' width='400' height='240'><rect width='400' height='240' fill='%234f46e5'/><rect x='40' y='30' width='150' height='90' fill='none' stroke='%23facc15' stroke-width='4'/></svg>",
            "A blue picture with one yellow box")
        .WithModelSize(400, 240)
        .WithShapes(new[] { new ImageCanvasShape(ImageCanvasTool.Rectangle, 40, 30, 190, 120) },
            ImageCanvasTool.Select))
```

The accessible names of the crop frame and its eight handles are catalog keys (`imageCanvas.*`), so
a German reader hears *Linke Kante des Zuschnitts*. Every value the canvas edits should also be
editable as a number in a form beside it, so keyboard and screen-reader users lose nothing.

---

# See Also

- [Editor](../Editor) — auto-generates a form from a record using these controls
- [Data Binding](../DataBinding) — how `Data` binds two-way through JSON pointers
- [Attributes](../Attributes) — `[UiControl<T>]` and validation annotations that drive control choice
