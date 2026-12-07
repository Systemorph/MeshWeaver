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
        // An explicit first-occurrence dedup: "the first is the default" must not rest on an order
        // Distinct() leaves unspecified.
        var seen = new HashSet<MeshSearchRenderMode>();
        var declared = modes.Where(seen.Add).ToImmutableArray();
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
    /// ones, in declared order, without duplicates. Fewer than two ⇒ empty: no selector. Every
    /// authoring path validates (<see cref="MeshSearchControl.WithViewModes"/>,
    /// <see cref="MeshSearchScopeTab.WithViewModes"/> and both <c>ViewModes</c> initializers), so a
    /// non-switchable entry only reaches this from a foreign or hand-edited payload — skipped here
    /// rather than breaking the page.</summary>
    public static IReadOnlyList<MeshSearchRenderMode> Offered(IReadOnlyList<MeshSearchRenderMode>? declared)
    {
        if (declared is null)
            return [];
        var seen = new HashSet<MeshSearchRenderMode>();
        var offered = declared.Where(m => IsSwitchable(m) && seen.Add(m)).ToArray();
        return offered.Length > 1 ? offered : [];
    }

    /// <summary>The mode in effect: the reader's <paramref name="chosen"/> mode when the selector
    /// offers it; otherwise the default — <paramref name="fallback"/> (the control's own
    /// <see cref="MeshSearchControl.RenderMode"/>, which <see cref="MeshSearchControl.WithViewModes"/>
    /// sets to the first declared mode) when it is offered, else the first offered; with no
    /// selector, <paramref name="fallback"/>. So the default a reader sees and the mode an older
    /// client renders are the same one, even after a later <c>WithRenderMode</c>. A stale choice
    /// (the author dropped that mode) falls back instead of sticking.</summary>
    public static MeshSearchRenderMode Resolve(
        IReadOnlyList<MeshSearchRenderMode>? declared, MeshSearchRenderMode? chosen, MeshSearchRenderMode fallback)
    {
        var offered = Offered(declared);
        if (offered.Count == 0)
            return fallback;
        if (chosen is { } c && offered.Contains(c))
            return c;
        return offered.Contains(fallback) ? fallback : offered[0];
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
    public static MeshSearchRenderMode? Parse(string? stored)
    {
        // By NAME only: Enum.TryParse also reads numeric forms ("7", "0x7", " +7"), which are no
        // stored choice of this client.
        var name = Enum.GetNames<MeshSearchRenderMode>()
            .FirstOrDefault(n => string.Equals(n, stored?.Trim(), StringComparison.OrdinalIgnoreCase));
        return name is not null && Enum.Parse<MeshSearchRenderMode>(name) is var mode && IsSwitchable(mode)
            ? mode
            : null;
    }
}
