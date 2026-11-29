using System.Linq;
using MeshWeaver.Data;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// <see cref="ChipBarTemplate"/> — the chip bar, breadcrumb and field strip for a TEMPLATE. Pins:
/// a pointer passes through untouched (nothing is read at build time); a chip is a navigating badge
/// whose whole look is its style; the bar and trail interleave their separators; a strip field is
/// its own non-wrapping slot whose bound style hides or separates it; and every coloured style is
/// theme-aware.
/// </summary>
public class ChipBarTemplateTest
{
    private static string[] Ids(StackControl stack) => [.. stack.Areas.Select(a => a.Id?.ToString() ?? "")];

    // The child controls are the container's protected Views, in the order of its Areas. Read by
    // reflection because the container exposes no accessor; a rename fails HERE, by name.
    private static object View(StackControl stack, string id)
    {
        var property = typeof(StackControl).GetProperty("Views", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new System.InvalidOperationException("StackControl.Views is gone — point this helper at the container's views");
        var views = property.GetValue(stack) as System.Collections.Immutable.ImmutableList<object?>
            ?? throw new System.InvalidOperationException("StackControl.Views is not an ImmutableList<object?> any more");
        var index = stack.Areas.FindIndex(a => a.Id?.ToString() == id);
        if (index < 0)
            throw new System.InvalidOperationException($"no area '{id}' in [{string.Join(", ", Ids(stack))}]");
        return views[index] ?? throw new System.InvalidOperationException($"area '{id}' holds no view");
    }

    [Fact]
    public void Chip_TakesPointers_AndIsANavigatingBadge()
    {
        var text = new JsonPointerReference("chip/text");
        var href = new JsonPointerReference("chip/href");
        var style = new JsonPointerReference("chip/style");
        var badge = ChipBarTemplate.Chip(text, href, style, "tip");

        badge.Data.Should().Be(text);
        badge.Href.Should().Be(href);
        badge.Style.Should().Be(style);
        badge.Tooltip.Should().Be("tip");
        badge.MaxWidth.Should().Be($"{ChipStyle.MaxWidth}px");
        badge.BackgroundColor.Should().Be("transparent");

        var plain = ChipBarTemplate.Chip("Received", null, ChipStyle.For(ChipTone.Info, ChipEmphasis.Strong).Css);
        plain.Href.Should().BeNull();
        plain.Tooltip.Should().BeNull();
    }

    [Fact]
    public void Bar_InterleavesArrows()
    {
        var bar = ChipBarTemplate.Bar(
            ChipBarTemplate.Chip("a", "/a", "s"), ChipBarTemplate.Chip("b", "/b", "s"), ChipBarTemplate.Chip("c", null, "s"));
        Ids(bar).Should().Equal("Chip0", "Arrow1", "Chip1", "Arrow2", "Chip2");
    }

    [Fact]
    public void Trail_LeadIsACrumb_LaterSegmentsAreTitles()
    {
        var name = new JsonPointerReference("deal/name");
        var trail = ChipBarTemplate.Trail(new("Cedent", "/C"), new(name, new JsonPointerReference("deal/href"), "the deal"));
        Ids(trail).Should().Equal("Crumb0", "Sep1", "Crumb1");

        var lead = (BadgeControl)View(trail, "Crumb0");
        lead.Style.Should().BeOfType<string>().Which.Should().StartWith(ChipBarLayout.CrumbStyle);
        var title = (BadgeControl)View(trail, "Crumb1");
        title.Data.Should().Be(name);
        title.Style.Should().Be(ChipBarTemplate.TitleStyle);

        var unlinked = ChipBarTemplate.Trail(new ChipBarTemplate.Segment("Only", Tooltip: "the whole name"));
        View(unlinked, "Crumb0").Should().BeOfType<LabelControl>().Which.Tooltip.Should().Be("the whole name");
    }

    [Fact]
    public void Strip_EachFieldIsASlot_ItsBoundStyleHidesOrSeparatesIt()
    {
        var slot = new JsonPointerReference("view/brokerSlot");
        var strip = ChipBarTemplate.Strip(
            new("Premium", new JsonPointerReference("view/premium")),
            new("Broker", new JsonPointerReference("view/broker"), new JsonPointerReference("view/brokerHref"), SlotStyle: slot),
            new(null, "New business", SlotStyle: ChipBarTemplate.Hidden));
        Ids(strip).Should().Equal("Field0", "Field1", "Field2");

        var broker = (StackControl)View(strip, "Field1");
        broker.Style.Should().Be(slot);
        Ids(broker).Should().Equal("Label", "Value");
        View(broker, "Value").Should().BeOfType<BadgeControl>();
        ((BadgeControl)View(broker, "Value")).Style.Should().Be(ChipBarTemplate.LinkValueStyle);

        var alone = (StackControl)View(strip, "Field2");
        Ids(alone).Should().Equal("Value");
        alone.Style.Should().Be(ChipBarTemplate.Hidden);
    }

    [Fact]
    public void SlotStyles_HideTheAbsent_SeparateEveryShownSlotButTheFirst()
    {
        ChipBarTemplate.SlotStyles(false, true, true, false, true).Should().Equal(
            ChipBarTemplate.Hidden, "", ChipBarTemplate.Separated, ChipBarTemplate.Hidden, ChipBarTemplate.Separated);
        ChipBarTemplate.SlotStyles().Should().BeEmpty();
    }

    [Fact]
    public void EveryColouredStyle_IsThemeAware()
    {
        foreach (var css in ChipBarTemplate.ColouredStyles)
            ThemePalette.IsThemeAware(css).Should().BeTrue(css);
        ChipBarTemplate.ValueStyle(ChipTone.Warning).Should().Contain("font-weight:700");
        ChipBarTemplate.ValueStyle(null).Should().Be(ChipBarLayout.FieldValueStyle);
    }
}
