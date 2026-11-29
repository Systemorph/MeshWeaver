namespace MeshWeaver.Layout;

/// <summary>
/// The TEMPLATE form of the chip bar, breadcrumb and field strip: the same look as
/// <see cref="Controls.ChipBar(System.Collections.Generic.IEnumerable{Chip}, Breadcrumb)"/>,
/// <see cref="Controls.Breadcrumb"/> and <see cref="Controls.FieldStrip"/>, for a layout area that is
/// emitted ONCE and bound to data afterwards (Doc/GUI/DataBinding → "Templates first, data later").
///
/// <para>The data forms resolve everything when the control is built: a blank value is skipped, a
/// tone becomes a style. A template cannot do that, because the values are not known yet. So every
/// text, link, tooltip and style here is an <c>object</c> that takes either a literal or a
/// data-binding pointer, and nothing is read. What the data form decides at build time, the
/// projection feeding the template decides instead and publishes as a style:
/// <list type="bullet">
/// <item>a chip's look — <see cref="ChipStyle.Css"/> of <see cref="ChipStyle.For"/> (or
/// <see cref="Chip.Style"/>);</item>
/// <item>whether a strip field shows, and whether it carries the separator —
/// <see cref="SlotStyles"/>, so a hidden field never leaves a dangling one;</item>
/// <item>a field value's emphasis — <see cref="ValueStyle"/>.</item>
/// </list></para>
///
/// <para>Pure composition over the platform's Stack, Badge and Label controls; no markup.</para>
/// </summary>
public static class ChipBarTemplate
{
    /// <summary>The style that hides a slot the record does not have.</summary>
    public const string Hidden = "display:none;";

    /// <summary>A strip slot after the first shown one: a quiet rule on its left, the template's "·".</summary>
    public const string Separated = "border-left:1px solid var(--neutral-stroke-rest,#e2e8f0);padding-left:8px;";

    /// <summary>A breadcrumb segment after the lead — the thing the card or page is about, in body weight.</summary>
    public const string TitleStyle =
        $"font-size:13px;font-weight:600;text-decoration:none;color:{ThemePalette.Foreground};"
        + "white-space:nowrap;overflow:hidden;text-overflow:ellipsis;max-width:360px;display:inline-block;";

    /// <summary>A linked field value — reads as text, navigates on click.</summary>
    public const string LinkValueStyle = $"font-weight:600;color:{ThemePalette.Foreground};text-decoration:none;";

    /// <summary>Every style here that names a colour — what a theme-awareness guard walks.</summary>
    public static System.Collections.Generic.IReadOnlyList<string> ColouredStyles =>
        [Separated, TitleStyle, LinkValueStyle, ValueStyle(null), ValueStyle(ChipTone.Warning), ValueStyle(ChipTone.Neutral, muted: true)];

    /// <summary>
    /// The style of each strip slot from whether it shows: <see cref="Hidden"/>, the first shown one
    /// plain, every later shown one <see cref="Separated"/>. Pure; the projection publishes one per slot.
    /// </summary>
    /// <param name="shown">Whether each slot shows, in strip order.</param>
    /// <returns>One style per slot.</returns>
    public static System.Collections.Generic.IReadOnlyList<string> SlotStyles(params bool[] shown)
    {
        var styles = new string[shown.Length];
        var first = true;
        for (var i = 0; i < shown.Length; i++)
        {
            styles[i] = !shown[i] ? Hidden : first ? "" : Separated;
            if (shown[i]) first = false;
        }
        return styles;
    }

    /// <summary>
    /// A field VALUE's style: the strip's value style, or — with a <paramref name="tone"/> — bold in
    /// that hue (an overdue date in <see cref="ChipTone.Warning"/>), or <paramref name="muted"/> in the
    /// hint colour. Pure.
    /// </summary>
    /// <param name="tone">A hue (<see cref="ChipTone"/> or a module's own), or null for the plain value.</param>
    /// <param name="muted">Draw in the hint colour (a value not reached yet).</param>
    /// <returns>The inline style.</returns>
    public static string ValueStyle(string? tone, bool muted = false) =>
        muted ? $"font-size:12.5px;color:{ThemePalette.Hint};"
        : tone is null ? ChipBarLayout.FieldValueStyle
        : $"font-size:12.5px;font-weight:700;color:{ThemePalette.Mix(tone, 55, ThemePalette.Foreground)};";

    /// <summary>
    /// One chip: a navigating badge whose whole look is <paramref name="style"/>, its width capped at
    /// <see cref="ChipStyle.MaxWidth"/> with an ellipsis. Every argument is a literal or a pointer.
    /// </summary>
    /// <param name="text">The label.</param>
    /// <param name="href">Where it navigates, or null for a plain pill.</param>
    /// <param name="style">The pill's style — <see cref="ChipStyle.Css"/>, or a pointer to it.</param>
    /// <param name="tooltip">The hover text, or null.</param>
    /// <returns>A <see cref="BadgeControl"/>.</returns>
    public static BadgeControl Chip(object text, object? href, object style, object? tooltip = null)
    {
        var badge = Controls.Badge(text)
            .WithMaxWidth($"{ChipStyle.MaxWidth}px")
            .WithBackgroundColor("transparent")
            .WithColor("inherit")
            with { Style = style };
        if (href is not null)
            badge = badge.WithHref(href);
        return tooltip is null ? badge : badge.WithTooltip(tooltip);
    }

    /// <summary>A bar of chips in order, separated by →. Areas: <c>Chip0</c>, <c>Arrow1</c>, <c>Chip1</c>, … Pure.</summary>
    /// <param name="chips">The chips (<see cref="Chip"/>).</param>
    /// <returns>A horizontal, wrapping <see cref="StackControl"/>.</returns>
    public static StackControl Bar(params UiControl[] chips)
    {
        var bar = Row(7);
        for (var i = 0; i < chips.Length; i++)
        {
            if (i > 0)
                bar = bar.WithView(Controls.Label(ChipBarLayout.ChipSeparator).WithStyle(ChipBarLayout.ArrowStyle), $"Arrow{i}");
            bar = bar.WithView(chips[i], $"Chip{i}");
        }
        return bar;
    }

    /// <summary>One breadcrumb segment of a template.</summary>
    /// <param name="Text">The text, or a pointer.</param>
    /// <param name="Href">Where it navigates, or a pointer; null for plain text.</param>
    /// <param name="Tooltip">The hover text, or a pointer; null for none.</param>
    public sealed record Segment(object Text, object? Href = null, object? Tooltip = null);

    /// <summary>
    /// A breadcrumb — "CEDENT › Programme": the LEAD segment small and uppercase in the hint colour
    /// (<see cref="ChipBarLayout.CrumbStyle"/>), every later one the title of the thing in body weight
    /// (<see cref="TitleStyle"/>), separated by ›. Areas: <c>Crumb0</c>, <c>Sep1</c>, <c>Crumb1</c>, … Pure.
    /// </summary>
    /// <param name="segments">The segments, outermost first.</param>
    /// <returns>A horizontal, wrapping <see cref="StackControl"/>.</returns>
    public static StackControl Trail(params Segment[] segments)
    {
        var trail = Row(4).WithWidth("auto");
        for (var i = 0; i < segments.Length; i++)
        {
            if (i > 0)
                trail = trail.WithView(Controls.Label(ChipBarLayout.CrumbSeparator)
                    .WithStyle(ChipBarLayout.CrumbStyle + $"color:{ThemePalette.Hint};"), $"Sep{i}");
            var s = segments[i];
            trail = trail.WithView(Text(s.Text, s.Href, s.Tooltip,
                i == 0 ? ChipBarLayout.CrumbStyle + $"color:{ThemePalette.Hint};" : TitleStyle), $"Crumb{i}");
        }
        return trail;
    }

    /// <summary>One field of a template strip.</summary>
    /// <param name="Label">The literal label, or null for a value alone.</param>
    /// <param name="Value">The value, or a pointer.</param>
    /// <param name="Href">Where the value navigates, or a pointer; null for plain text.</param>
    /// <param name="Tooltip">The value's hover text, or a pointer.</param>
    /// <param name="SlotStyle">The slot's style — one of <see cref="SlotStyles"/>, or a pointer to it; null always shows.</param>
    /// <param name="ValueStyle">The value's style — <see cref="ValueStyle"/>, or a pointer; null takes the default.</param>
    public sealed record Field(
        string? Label, object Value, object? Href = null, object? Tooltip = null, object? SlotStyle = null, object? ValueStyle = null);

    /// <summary>
    /// A strip of label/value fields on one wrapping line. Each field is its own non-wrapping area
    /// (<c>Field0</c>, <c>Field1</c>, …) holding a <c>Label</c> and a <c>Value</c>, so a wrap never splits
    /// a label from its value; its slot style hides it or separates it. Pure.
    /// </summary>
    /// <param name="fields">The fields, in order.</param>
    /// <returns>A horizontal, wrapping <see cref="StackControl"/>.</returns>
    public static StackControl Strip(params Field[] fields)
    {
        var strip = Row(8);
        for (var i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            var slot = Row(4).WithWidth("auto").WithWrap(false);
            if (f.SlotStyle is not null)
                slot = slot with { Style = f.SlotStyle };
            if (f.Label is { Length: > 0 } label)
                slot = slot.WithView(Controls.Label(label).WithStyle(ChipBarLayout.FieldLabelStyle), "Label");
            slot = slot.WithView(Text(f.Value, f.Href, f.Tooltip,
                f.ValueStyle ?? (f.Href is null ? ChipBarLayout.FieldValueStyle : LinkValueStyle)), "Value");
            strip = strip.WithView(slot, $"Field{i}");
        }
        return strip;
    }

    private static StackControl Row(int gap) =>
        Controls.Stack
            .WithOrientation(Orientation.Horizontal)
            .WithWrap(true)
            .WithHorizontalGap(gap)
            .WithVerticalAlignment(VerticalAlignment.Center);

    // Plain text is a Label; a linked one a transparent navigating badge in the same style. Both carry the tooltip.
    private static UiControl Text(object text, object? href, object? tooltip, object style)
    {
        if (href is null)
        {
            var label = Controls.Label(text) with { Style = style };
            return tooltip is null ? label : label.WithTooltip(tooltip);
        }
        var link = Controls.Badge(text).WithHref(href).WithBackgroundColor("transparent").WithColor("inherit") with { Style = style };
        return tooltip is null ? link : link.WithTooltip(tooltip);
    }
}
