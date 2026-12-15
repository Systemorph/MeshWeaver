---
Name: Code, Diff & Markdown Editors
Category: Documentation
Description: Monaco-backed editing controls — syntax-highlighted code, side-by-side diffs, and the markdown editor — rendered live.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="16 18 22 12 16 6"/><polyline points="8 6 2 12 8 18"/></svg>
---

# Code, Diff & Markdown Editors

Three Monaco-backed controls cover editing and reviewing text content. They complement the
form-generating [Editor](../Editor) (which handles *structured records*): these handle *source
text* — code, markdown, and diffs.

| Control | Purpose |
|---|---|
| `CodeEditorControl` | Syntax-highlighted code editing/viewing |
| `DiffEditorControl` | Side-by-side original-vs-modified comparison |
| `MarkdownEditorControl` | Markdown editing with preview, track changes, and auto-save |

---

# Code Editor

`CodeEditorControl` embeds Monaco with full syntax highlighting. Set `Readonly` for display-only
snippets; leave it editable for authoring surfaces (the mesh's Code nodes use exactly this control).

```csharp --render CodeEditorDemo --show-code
new CodeEditorControl()
    .WithValue(
        "public record Position(string Name, double Amount);\n" +
        "\n" +
        "var totalAssets = positions\n" +
        "    .Where(p => p.Amount > 0)\n" +
        "    .Sum(p => p.Amount);")
    .WithLanguage("csharp")
    .WithReadonly(true)
    .WithLineNumbers(true)
    .WithMinimap(false)
```

Other options: `WithTheme(string)`, `WithWordWrap(bool)`, `WithPlaceholder(string)`,
`WithFirstLineNumber(int)`.

## Line numbers of an excerpt

**An excerpt numbers its lines where they stand in the source.** When a view shows a few lines cut
out of a larger file, such as one method or one call chain, the gutter should count the source's
lines, not the excerpt's. `WithFirstLineNumber(n)` makes the first line show `n` and each line after
it count on from there. Only the displayed numbers change. Diagnostics, selections and the edited
text stay relative to the editor's own content.

```csharp --render CodeEditorExcerptDemo --show-code
new CodeEditorControl()
    .WithValue(
        "var totalAssets = positions\n" +
        "    .Where(p => p.Amount > 0)\n" +
        "    .Sum(p => p.Amount);")
    .WithLanguage("csharp")
    .WithReadonly(true)
    .WithLineNumbers(true)
    .WithFirstLineNumber(104)
    .WithMinimap(false)
```

The gutter shows 104, 105 and 106. A number below 1 is refused (`ArgumentOutOfRangeException`), and
without the option the first line is 1. Cut the excerpt's shared indentation away before you pass
it in, so the code starts at the left margin.

## Height

**A read-only code view needs no height: it fits its content.** The renderer sizes the box from the
editor's own rendered content height, which counts the rows of wrapped lines and the padding. A view
that fits its content grows until it is as tall as the visible window, less the portal's top bar and
a title line, and only a longer text scrolls inside it. That holds for a read-only view with no
height and for `"auto"` on any view, editable included. The cap is the screen rather than a pixel
number, so a large screen shows more code and a small one keeps the rest of the page in reach. It
never drops below 160px (eight rows): in a window shorter than the top bar and title allowance, such
as an embedded frame or a small split pane, the box keeps eight rows and scrolls instead of
collapsing to nothing. In CSS the cap is `max(160px, calc(100vh - 220px))`.

| `WithHeight(…)` | read-only | editable |
|---|---|---|
| not set | fits its content, up to the screen height | fixed default box (300px) |
| `"auto"` | fits its content, up to the screen height | fits its content, growing as the user types up to the screen height |
| a CSS height (`"220px"`, `"100%"`) | that height | that height |

An editor embedded in a page — a code cell, a course exercise — declares `"auto"`. A page that IS the
editor, such as a Code node's Edit page, makes the page a column as tall as the window and gives the
editor `"100%"` with `flex: 1` in its style, so the editor takes whatever the other rows leave free.

Never compute a height from the line count. A line that word-wraps takes a second visual row, and
where it wraps depends on the rendered width and font, which only the editor knows. A 9-line excerpt
whose fifth line wrapped needed 10 rows, and a box sized for 9 hid its last line behind a scroll. And
a fixed cap wastes the screen: code cells sized from the line count stopped at 480px, so a 47-line
exercise showed 24 lines in a scrolling box with the rest of a large screen empty.
Declare a fixed height only when the layout really needs one, such as a pane that fills its parent.

---

# Diff Editor

`DiffEditorControl` renders the classic two-pane diff — the same view the mesh uses for node
version comparisons and tracked-change review.

```csharp --render DiffEditorDemo --show-code
new DiffEditorControl
{
    OriginalLabel = "2024 disclosure",
    ModifiedLabel = "2025 disclosure",
    Language = "markdown",
    Height = "180px",
    OriginalContent =
        "# Funding\n" +
        "The funding ratio stands at 109.8%.\n" +
        "Asset allocation is unchanged.",
    ModifiedContent =
        "# Funding\n" +
        "The funding ratio stands at 112.4%.\n" +
        "Equity allocation increased by 3 percentage points."
}
```

---

# Markdown Editor

`MarkdownEditorControl` is the markdown authoring surface: live preview, comments, and track
changes. Standalone it edits in memory; bound to a node via `WithAutoSave(hubAddress, nodePath)` it
persists every change through the node stream — the standard way to make markdown editing stick.

```csharp --render MarkdownEditorDemo --show-code
new MarkdownEditorControl()
    .WithValue(
        "# Meeting Notes\n\n" +
        "- Reviewed **Q2 results**\n" +
        "- Agreed to increase the *equity* allocation\n" +
        "- Next review: October")
    .WithHeight("260px")
```

> **Persisting edits.** For content that lives on a mesh node, always use
> `WithAutoSave(hubAddress, nodePath)` — the editor then writes through the node stream and every
> other view of the node updates live. Never copy node content into a layout-area data item and
> save it back with a subscription.

---

# See Also

- [Editor](../Editor) — auto-generated forms for structured records
- [Data Binding](../DataBinding) — how node-bound values flow into these controls
