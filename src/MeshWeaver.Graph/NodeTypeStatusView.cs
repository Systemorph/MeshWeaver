using MeshWeaver.Data;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;

namespace MeshWeaver.Graph;

/// <summary>
/// The NodeType pages' compile state as DATA — every string the Configuration, Releases and Overview
/// templates show about the type's compile, already decided and localized. The templates bind their
/// controls to pointers into this record at <c>/data/{<see cref="DataId"/>}</c>; nothing in a template
/// reads the node (Doc/GUI/DataBinding → "Templates first, data later").
///
/// <para>🚨 Why a projection and not a field binding: what the page shows is not a FIELD of the
/// definition but a DECISION over several (status × build presence × dirty flag), and the words are
/// the viewer's language. Pure (<see cref="From"/>), so the decisions are tested without a renderer; the
/// stream that feeds it (<see cref="NodeTypeLayoutAreas"/>.<c>StatusProjection</c>) is the only part
/// that touches the node.</para>
/// </summary>
/// <param name="Title">The type's display name, falling back to its id.</param>
/// <param name="StatusBadge">The Configuration pane's one-line compile status.</param>
/// <param name="ReleasesStatusBadge">The Releases pane's one-line compile status (silent on Ok).</param>
/// <param name="ConfigurationCode">The Configuration lambda, or empty.</param>
/// <param name="PendingReleaseNotes">"Pending release notes: …", or empty.</param>
/// <param name="PendingReleaseNotesStyle">Hides the release-notes line when there are none.</param>
/// <param name="LogStyle">The compile-log panel's style — hidden while nothing has been compiled.</param>
/// <param name="LogHeadline">The compile-log panel's headline.</param>
/// <param name="LogHeadlineStyle">The headline's colour.</param>
/// <param name="LogDetail">Markdown under the headline: the error text, or empty.</param>
/// <param name="LogLinks">Markdown links: the latest release and the compile activity log.</param>
/// <param name="PanelStyle">The Overview compile panel's style — hidden for a type with no code.</param>
/// <param name="PanelChip">The Overview compile panel's state chip.</param>
/// <param name="PanelChipStyle">The chip's style.</param>
/// <param name="CompileLabel">The compile button's label.</param>
/// <param name="CompileDisabled">Whether the compile button is disabled (a compile is running).</param>
/// <param name="LatestReleaseLink">Markdown link to the latest release, or empty.</param>
public sealed record NodeTypeStatusView(
    string Title,
    string StatusBadge,
    string ReleasesStatusBadge,
    string ConfigurationCode,
    string PendingReleaseNotes,
    string PendingReleaseNotesStyle,
    string LogStyle,
    string LogHeadline,
    string LogHeadlineStyle,
    string LogDetail,
    string LogLinks,
    string PanelStyle,
    string PanelChip,
    string PanelChipStyle,
    string CompileLabel,
    bool CompileDisabled,
    string LatestReleaseLink)
{
    // 🚨 The delivery-hold members are init properties, NOT primary-constructor parameters: a record's
    // constructor arity is binary surface (scripts/check-record-signatures.py), and widening it would
    // break every assembly compiled against the 17-parameter signature.

    /// <summary>The delivery-hold block's style — hidden unless the record carries a
    /// <see cref="NodeTypeDefinition.DeliveryHoldReason"/>.</summary>
    public string HoldStyle { get; init; } = Hidden;

    /// <summary>The delivery-hold block's headline, or empty.</summary>
    public string HoldHeadline { get; init; } = "";

    /// <summary>Markdown under it: what a hold means, then the recorded reason verbatim (it is data,
    /// written by the mesh), or empty.</summary>
    public string HoldDetail { get; init; } = "";

    /// <summary>Whether the Create Release button is disabled — true only when the viewer was
    /// DENIED <see cref="MeshWeaver.Mesh.Security.Permission.Compile"/> on the type (MeshWeaver#8412).
    /// See <see cref="ForViewer"/>.</summary>
    public bool ReleaseDisabled { get; init; }

    /// <summary>Why the compile and release buttons are disabled for this viewer, or empty when the
    /// viewer may compile (or the check has not answered yet).</summary>
    public string CompileDeniedHint { get; init; } = "";

    /// <summary>The <see cref="CompileDeniedHint"/> line's style — hidden unless the viewer was denied.</summary>
    public string CompileDeniedHintStyle { get; init; } = Hidden;

    /// <summary>The partition a NodeType path lives in — its first segment, or the path itself when it
    /// has none. The ONE derivation behind the compile-denied hint on every page that shows it.</summary>
    /// <param name="nodeTypePath">The type's path.</param>
    internal static string PartitionOf(string nodeTypePath)
        => nodeTypePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? nodeTypePath;

    /// <summary>
    /// Folds the VIEWER's <see cref="MeshWeaver.Mesh.Security.Permission.Compile"/> verdict into the
    /// projection (MeshWeaver#8412): a viewer the release request would refuse is not offered an
    /// enabled compile or release button — both are disabled and the line under them says why. Pure.
    ///
    /// <para>The verdict is the one the release request itself enforces
    /// (<see cref="NodeTypeReleaseExtensions.ObserveCompilePermission"/>), so the button and the
    /// click can never disagree. Only a DENIAL disables: while the check has not answered
    /// (<paramref name="compile"/> is <c>null</c>) or answered no verdict
    /// (<see cref="MeshWeaver.Mesh.Security.PermissionCheckOutcome.IsUndetermined"/>) the buttons stay
    /// as the compile state decides, and a click re-checks and reports that honestly — a degraded
    /// fold must not read as "you may not compile this" (#974).</para>
    /// </summary>
    /// <param name="compile">The viewer's Compile verdict on the type, or <c>null</c> while pending.</param>
    /// <param name="nodeTypePath">The type's path — its first segment names the partition the hint points to.</param>
    /// <param name="locale">The viewer's locale.</param>
    public NodeTypeStatusView ForViewer(
        MeshWeaver.Mesh.Security.PermissionCheckOutcome? compile, string nodeTypePath, string? locale)
    {
        if (compile is null || compile.IsGranted || compile.IsUndetermined)
            return this;
        return this with
        {
            CompileDisabled = true,
            ReleaseDisabled = true,
            CompileDeniedHint = LocalizationCatalog.Get("ui.compileNotPermitted", locale, PartitionOf(nodeTypePath)),
            CompileDeniedHintStyle = "color: var(--neutral-foreground-hint); font-size: 12px;",
        };
    }

    /// <summary>The id under the layout area's <c>/data</c> the projection is published at.</summary>
    public const string DataId = "nodeTypeStatus";

    /// <summary>The DataContext a template's bound controls carry.</summary>
    public static string DataContext => LayoutAreaReference.GetDataPointer(DataId);

    /// <summary>A pointer to <paramref name="member"/> of this record, as it is serialized (camelCase).</summary>
    /// <param name="member">The member name — pass <c>nameof(NodeTypeStatusView.X)</c>.</param>
    public static JsonPointerReference Pointer(string member)
        => new(char.ToLowerInvariant(member[0]) + member[1..]);

    private const string Hidden = "display: none;";
    private const string PanelBase =
        "align-items: center; gap: 12px; padding: 12px 16px; margin: 16px 0; border-radius: 6px; "
        + "border: 1px solid var(--neutral-stroke-rest); ";
    private const string HoldBase =
        "padding: 12px 16px; gap: 8px; margin-bottom: 8px; border-radius: 6px; "
        + "background: var(--warning-fill-rest); border: 1px solid var(--warning-stroke-rest);";
    private const string LogBase =
        "padding: 12px 16px; background: var(--neutral-layer-2); border-radius: 4px; gap: 8px; margin-bottom: 8px;";

    /// <summary>
    /// Decides every word and style the NodeType templates show for <paramref name="node"/>. Pure.
    /// </summary>
    /// <param name="node">The NodeType node, or <c>null</c> while it has not arrived.</param>
    /// <param name="def">Its definition, read with <c>ContentAs</c> by the caller.</param>
    /// <param name="nodeTypePath">The type's path — the title's fallback.</param>
    /// <param name="locale">The viewer's locale.</param>
    public static NodeTypeStatusView From(MeshNode? node, NodeTypeDefinition? def, string nodeTypePath, string? locale)
    {
        string L(string key, params object?[] args) => LocalizationCatalog.Get(key, locale, args);
        var status = def?.CompilationStatus;

        var title = node?.Name is { Length: > 0 } name ? name : nodeTypePath.Split('/').LastOrDefault() ?? nodeTypePath;

        var statusBadge = status switch
        {
            CompilationStatus.Pending or CompilationStatus.Compiling => L("ui.compiling"),
            CompilationStatus.Ok => L("ui.lastCompileOk"),
            CompilationStatus.Error => IsPendingRetirement(def) ? L("ui.pendingRetirement") : L("ui.lastCompileError"),
            CompilationStatus.Unavailable => L("ui.compileStateUnknown"),
            _ => ""
        };
        var releasesBadge = status == CompilationStatus.Ok ? "" : statusBadge;

        var notes = def?.ReleaseNotes;
        var pendingNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        var hasNotes = pendingNotes is not null;

        var (logStyle, logHeadline, logHeadlineStyle, logDetail, logLinks) = CompileLog(def, L, locale);
        var (panelStyle, chip, chipStyle, compileLabel, compileDisabled) = CompilePanel(def, L);
        var (holdStyle, holdHeadline, holdDetail) = DeliveryHold(def, L);

        var latestRelease = def?.LatestReleasePath is { Length: > 0 } release
            ? $"[{release.Split('/').LastOrDefault() ?? release}](/{release})"
            : "";

        return new NodeTypeStatusView(
            Title: title,
            StatusBadge: statusBadge,
            ReleasesStatusBadge: releasesBadge,
            ConfigurationCode: def?.Configuration ?? "",
            PendingReleaseNotes: pendingNotes is null ? "" : L("ui.pendingReleaseNotes", pendingNotes),
            PendingReleaseNotesStyle: hasNotes
                ? "color: var(--neutral-foreground-hint); font-size: 0.9rem; font-style: italic;"
                : Hidden,
            LogStyle: logStyle,
            LogHeadline: logHeadline,
            LogHeadlineStyle: logHeadlineStyle,
            LogDetail: logDetail,
            LogLinks: logLinks,
            PanelStyle: panelStyle,
            PanelChip: chip,
            PanelChipStyle: chipStyle,
            CompileLabel: compileLabel,
            CompileDisabled: compileDisabled,
            LatestReleaseLink: latestRelease)
        {
            HoldStyle = holdStyle,
            HoldHeadline = holdHeadline,
            HoldDetail = holdDetail
        };
    }

    /// <summary>
    /// The delivery-hold block (MeshWeaver#7356): shown for ANY record that carries a
    /// <see cref="NodeTypeDefinition.DeliveryHoldReason"/> — the field is <c>null</c> whenever the
    /// record is not held, so its presence IS the hold, whatever kind settled it (stale-but-serving,
    /// refused, <c>Modules:RequirePrebuilt</c>, or unknown module membership).
    ///
    /// <para>🚨 Keyed on the reason, never on <c>BuildDeliveryHold.IsHeld</c>: that predicate reads
    /// the provenance, and the unknown-membership hold deliberately keeps
    /// <see cref="BuildProvenance.Compiled"/> (#7015 review) — so a page asking <c>IsHeld</c> showed
    /// a plain "Up to date" over a forced release the hold had answered with no build.</para>
    /// </summary>
    private static (string Style, string Headline, string Detail) DeliveryHold(
        NodeTypeDefinition? def, Func<string, object?[], string> L)
    {
        if (def is null || string.IsNullOrWhiteSpace(def.DeliveryHoldReason))
            return (Hidden, "", "");
        // A park for a missing bundle (#10356) keeps the same sentence as its error, and the
        // compile-log panel already shows that one.
        if (def.CompilationStatus == CompilationStatus.Error
            && string.Equals(def.DeliveryHoldReason, def.CompilationError, StringComparison.Ordinal))
            return (Hidden, "", "");
        var reason = def.DeliveryHoldReason;
        var headline = IsPendingRetirement(def) ? L("ui.pendingRetirement", [])
            : def.CompilationStatus == CompilationStatus.Ok
            ? L("ui.deliveryHoldServing", [])
            : L("ui.deliveryHold", []);
        return (HoldBase, headline, L("ui.deliveryHoldBody", []) + "\n\n" + Fenced(reason));
    }

    /// <summary>
    /// The compile-log panel beneath the Configuration header: hidden until a compile has been
    /// requested or recorded; then the running / failed / undetermined / published headline, the
    /// error text, and links to the latest release and the compile activity log.
    /// </summary>
    private static (string Style, string Headline, string HeadlineStyle, string Detail, string Links) CompileLog(
        NodeTypeDefinition? def, Func<string, object?[], string> L, string? locale)
    {
        var hasState = def is not null
            && (def.CompilationStatus is not null
                || !string.IsNullOrEmpty(def.LastCompilationActivityPath)
                || !string.IsNullOrEmpty(def.LatestReleasePath));
        if (def is null || !hasState)
            return (Hidden, "", "", "", "");

        string headline = "", headlineStyle = "", detail = "";
        var links = new List<string>();
        switch (def.CompilationStatus)
        {
            case CompilationStatus.Pending or CompilationStatus.Compiling:
                headline = L("ui.compiling", []);
                headlineStyle = "color: var(--mw-accent-text, var(--accent-foreground-rest)); font-weight: 600;";
                break;
            // #7355 / #6195 review — a platform sentence renders in the VIEWER's language through its
            // keyed form; a Roslyn diagnostic or any unkeyed text renders verbatim.
            case CompilationStatus.Error when def.CompilationError is { Length: > 0 } compileError:
                headline = L(IsPendingRetirement(def) ? "ui.pendingRetirement" : "ui.compileFailed", []);
                headlineStyle = IsPendingRetirement(def)
                    ? "color: var(--warning-foreground); font-weight: 600;"
                    : "color: var(--mw-danger-text, var(--error)); font-weight: 600;";
                detail = Fenced(KeyedTexts.Localize(compileError, def.CompilationErrorText, locale)!);
                break;
            case CompilationStatus.Unavailable:
                // Availability problem, not a compile failure — the text is the "could not
                // determine" message, never Roslyn diagnostics.
                headline = L("ui.compileStateUnknown", []);
                headlineStyle = "color: var(--warning-foreground); font-weight: 600;";
                if (def.CompilationError is { Length: > 0 } unavailableReason)
                    detail = Fenced(KeyedTexts.Localize(unavailableReason, def.CompilationErrorText, locale)!);
                break;
            case CompilationStatus.Ok when !string.IsNullOrEmpty(def.LatestReleasePath):
                headline = L("ui.releasePublished", []);
                headlineStyle = "color: var(--mw-accent-text, var(--accent-foreground-rest)); font-weight: 600;";
                links.Add($"[→ {def.LatestReleasePath}](/{def.LatestReleasePath})");
                break;
        }

        if (!string.IsNullOrEmpty(def.LastCompilationActivityPath))
            links.Add($"[{L("ui.viewCompileLog", [])}](/{def.LastCompilationActivityPath})");

        return (LogBase, headline, headline.Length == 0 ? Hidden : headlineStyle, detail, string.Join("  \n", links));
    }

    /// <summary>
    /// The Overview's compile panel: hidden for a type with no code (it never participates in
    /// compilation); otherwise the state chip and the compile button's label, with the button
    /// disabled while a compile is running.
    /// </summary>
    private static (string Style, string Chip, string ChipStyle, string Label, bool Disabled) CompilePanel(
        NodeTypeDefinition? def, Func<string, object?[], string> L)
    {
        var hasCode = def is not null
            && (!string.IsNullOrWhiteSpace(def.Configuration)
                || !string.IsNullOrWhiteSpace(def.HubConfiguration)
                || (def.CurrentSourceVersions?.Count ?? 0) > 0);
        if (def is null || !hasCode)
            return (Hidden, "", "", L("ui.compile", []), true);

        var status = def.CompilationStatus;
        // "Never compiled" = no assembly metadata persisted. Framework versions are deliberately not
        // compared here (that is HasUsableBuild's concern): a build that exists reads "Up to date"
        // until the status flips Dirty / Error / Compiling.
        var hasBuild = !string.IsNullOrEmpty(def.LatestAssemblyCollection)
            && !string.IsNullOrEmpty(def.LatestAssemblyPath);
        var neverCompiled = !hasBuild
            && status != CompilationStatus.Compiling
            && status != CompilationStatus.Error
            // "Could not determine" is not "never compiled" — claiming the latter hides the real
            // (retryable) cause behind a wrong first build.
            && status != CompilationStatus.Unavailable;

        const string warning = "background: var(--warning-fill-rest); border-color: var(--warning-stroke-rest);";
        if (status == CompilationStatus.Compiling)
            return (PanelBase + "background: var(--neutral-fill-stealth-rest);",
                L("ui.compiling", []), "font-weight: 600;", L("ui.compile", []), true);
        if (IsPendingRetirement(def) && status is (CompilationStatus.Error or CompilationStatus.Ok))
            return (PanelBase + warning, L("ui.pendingRetirement", []),
                "font-weight: 600; color: var(--warning-foreground);", L("ui.recompile", []), false);
        if (status == CompilationStatus.Error)
            return (PanelBase + "background: var(--error-fill-rest); border-color: var(--error-stroke-rest);",
                L("ui.compilationFailed", []), "font-weight: 600; color: var(--error-foreground);",
                L("ui.retryCompile", []), false);
        if (status == CompilationStatus.Unavailable)
            // Undetermined, not failed: the warning tint, never the error tint that reads as
            // "your code is broken".
            return (PanelBase + warning, L("ui.compileStateUnknown", []),
                "font-weight: 600; color: var(--warning-foreground);", L("ui.retryCompile", []), false);
        if (neverCompiled)
            return (PanelBase + warning, L("ui.neverCompiled", []),
                "font-weight: 600; color: var(--warning-foreground);", L("ui.compile", []), false);
        // #7356 — a held record is Ok and may well be dirty, but neither "Up to date" nor "needs
        // compile" is true: a compile request was ANSWERED by the hold. The reason renders in the
        // hold block below the panel.
        if (status == CompilationStatus.Ok && !string.IsNullOrWhiteSpace(def.DeliveryHoldReason))
            return (PanelBase + warning, L("ui.deliveryHoldServing", []),
                "font-weight: 600; color: var(--warning-foreground);", L("ui.recompile", []), false);
        if (def.IsDirty)
            return (PanelBase + warning, L("ui.sourceChanged", []),
                "font-weight: 600; color: var(--warning-foreground);", L("ui.compile", []), false);
        return (PanelBase + "background: var(--neutral-fill-stealth-rest);",
            L("ui.upToDate", []), "font-weight: 600;", L("ui.recompile", []), false);
    }

    /// <summary>Whether the type's source dropped it and it is kept only for its remaining instances
    /// (MeshWeaver#10356): the page says that, never that its code is broken.</summary>
    private static bool IsPendingRetirement(NodeTypeDefinition? def) => def?.PendingRetirement is { Length: > 0 };

    private static string Fenced(string text) => $"```text\n{text}\n```";
}
