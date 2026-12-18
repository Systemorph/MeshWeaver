namespace MeshWeaver.Layout;

/// <summary>
/// Control that surfaces the markdown-to-PDF/DOCX export dialog. Paired with
/// <c>ExportDocumentView</c> in the Blazor layer. Instantiated by
/// <c>ExportDocumentLayoutArea</c> in <c>MeshWeaver.Markdown.Export</c>.
/// </summary>
public record ExportDocumentControl()
    : UiControl<ExportDocumentControl>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion)
{
    /// <summary>Path of the source markdown node.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Display name of the source node (pre-fills the Title field).</summary>
    public string? NodeName { get; init; }

    /// <summary>
    /// Which format the dialog should default to — "pdf" or "docx".
    /// Driven by the area name the menu item navigates to.
    /// </summary>
    public string DefaultFormat { get; init; } = "pdf";

    /// <summary>
    /// Whether the node has descendants (drives the "Include children" toggle visibility).
    /// </summary>
    public bool HasDescendants { get; init; }

    /// <summary>
    /// Whether this export can offer PIXEL fidelity — true only for a Deck on a deployment that
    /// actually has a headless browser. The capability is resolved server-side and travels on the
    /// control, so the dialog never shows a choice that would fail: a portal without a browser
    /// simply doesn't render the fidelity picker.
    /// </summary>
    public bool PixelFidelityAvailable { get; init; }

    /// <summary>
    /// Every format this node's type declares — lower-case ids such as "pdf", "docx", "html" — so
    /// the dialog can offer a FORMAT SWITCH and a second export in another format does not repeat
    /// the whole flow (Plugins#7522). Resolved server-side from the type's export declaration, so
    /// the dialog never offers a format the type cannot export (a slide deck has no DOCX). Null or
    /// empty means "only <see cref="DefaultFormat"/>": the dialog shows no switch, exactly as
    /// before this property existed.
    /// </summary>
    public IReadOnlyList<string>? Formats { get; init; }
}
