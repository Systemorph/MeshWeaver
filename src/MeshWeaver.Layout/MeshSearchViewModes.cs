using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace MeshWeaver.Layout;

/// <summary>
/// The reader-side View switch of a <see cref="MeshSearchControl"/>
/// (<see cref="MeshSearchControl.ViewModes"/>, <see cref="MeshSearchScopeTab.ViewModes"/>): which
/// presentations may be offered, which one is in effect for a reader's choice, and the label each
/// shows. Pure, so every client resolves a choice the same way.
/// </summary>
public static class MeshSearchViewModes
{
    /// <summary>Whether a reader may switch to <paramref name="mode"/>: the presentations that show
    /// the same result set in place — cards, list, grouped sections and the table. The browse
    /// surfaces (namespace tree, graph navigator, hierarchy) and the icon grid are not.</summary>
    public static bool IsSwitchable(MeshSearchRenderMode mode) =>
        mode is MeshSearchRenderMode.Flat or MeshSearchRenderMode.List
            or MeshSearchRenderMode.Grouped or MeshSearchRenderMode.Table;

    /// <summary>A declaration as the control stores it: an immutable snapshot, duplicates dropped,
    /// order kept. Throws on an empty declaration or a mode that is not switchable — a declaration
    /// error is the author's, and surfaces where the view is built.</summary>
    public static ImmutableArray<MeshSearchRenderMode> Validate(IEnumerable<MeshSearchRenderMode> modes)
    {
        var declared = modes.Distinct().ToImmutableArray();
        if (declared.IsEmpty)
            throw new ArgumentException("Declare at least one view mode; the first is the default.", nameof(modes));
        var refused = declared.Where(m => !IsSwitchable(m)).ToArray();
        if (refused.Length > 0)
            throw new ArgumentException(
                $"Not a switchable view mode: {string.Join(", ", refused)}. "
                + "Switchable: Flat, List, Grouped, Table.", nameof(modes));
        return declared;
    }

    /// <summary>The modes the View selector offers for <paramref name="declared"/>: the switchable
    /// ones, in declared order, without duplicates. Fewer than two ⇒ empty: no selector.</summary>
    public static IReadOnlyList<MeshSearchRenderMode> Offered(IReadOnlyList<MeshSearchRenderMode>? declared)
    {
        if (declared is null)
            return [];
        var offered = declared.Where(IsSwitchable).Distinct().ToArray();
        return offered.Length > 1 ? offered : [];
    }

    /// <summary>The mode in effect: the reader's <paramref name="chosen"/> mode when the selector
    /// offers it, otherwise the first offered (the declared default), otherwise
    /// <paramref name="fallback"/> — the control's own <see cref="MeshSearchControl.RenderMode"/>.
    /// A stale choice (the author dropped that mode) therefore falls back instead of sticking.</summary>
    public static MeshSearchRenderMode Resolve(
        IReadOnlyList<MeshSearchRenderMode>? declared, MeshSearchRenderMode? chosen, MeshSearchRenderMode fallback)
    {
        var offered = Offered(declared);
        if (offered.Count == 0)
            return fallback;
        return chosen is { } c && offered.Contains(c) ? c : offered[0];
    }

    /// <summary>The label the View selector shows for <paramref name="mode"/>: <c>Cards</c> for
    /// <see cref="MeshSearchRenderMode.Flat"/>, otherwise the mode's name.</summary>
    public static string Label(MeshSearchRenderMode mode) =>
        mode == MeshSearchRenderMode.Flat ? "Cards" : mode.ToString();

    /// <summary>The localization key of <paramref name="mode"/>'s label in the View selector
    /// (<c>search.view.flat</c>, <c>search.view.table</c>, …); <see cref="Label"/> is the English
    /// text the catalog carries for it.</summary>
    public static string LabelKey(MeshSearchRenderMode mode) =>
        "search.view." + mode.ToString().ToLowerInvariant();

    /// <summary>The localization key of the View selector's own label.</summary>
    public const string SelectorKey = "search.view";

    /// <summary>Reads a stored choice back (the enum member's NAME, as the client keeps it);
    /// anything else — null, empty, an unknown or a non-switchable name — is no choice.</summary>
    public static MeshSearchRenderMode? Parse(string? stored) =>
        Enum.TryParse<MeshSearchRenderMode>(stored, ignoreCase: true, out var mode)
            && !int.TryParse(stored, out _) && IsSwitchable(mode)
            ? mode
            : null;
}
