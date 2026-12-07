using System;
using System.Linq;
using Xunit;

namespace MeshWeaver.Layout.Test;

/// <summary>
/// The reader-side View switch (<see cref="MeshSearchControl.ViewModes"/>): an author declares the
/// presentations a reader may pick, the first being the default, and every client resolves the
/// reader's choice through the pure <see cref="MeshSearchViewModes"/>. Absent, nothing changes.
/// </summary>
public class MeshSearchViewModesTest
{
    [Fact]
    public void Undeclared_MeansNoSelector_AndTheControlsOwnMode()
    {
        var control = Controls.MeshSearch.WithRenderMode(MeshSearchRenderMode.Flat);

        Assert.Null(control.ViewModes);
        Assert.Empty(MeshSearchViewModes.Offered(control.ViewModes));
        Assert.Equal(MeshSearchRenderMode.Flat,
            MeshSearchViewModes.Resolve(control.ViewModes, MeshSearchRenderMode.Table, MeshSearchRenderMode.Flat));
    }

    [Fact]
    public void WithViewModes_DeclaresTheChoices_AndTheFirstIsTheRenderMode()
    {
        var control = Controls.MeshSearch
            .WithViewModes(MeshSearchRenderMode.Flat, MeshSearchRenderMode.Table)
            .WithColumns(new MeshSearchColumn("Name", "name"));

        Assert.Equal([MeshSearchRenderMode.Flat, MeshSearchRenderMode.Table], control.ViewModes!.ToArray());
        Assert.Equal(MeshSearchRenderMode.Flat, control.RenderMode);
        Assert.Equal([MeshSearchRenderMode.Flat, MeshSearchRenderMode.Table], MeshSearchViewModes.Offered(control.ViewModes).ToArray());
    }

    [Fact]
    public void WithViewModes_SnapshotsTheCallersArray_AndDropsDuplicates()
    {
        var modes = new[] { MeshSearchRenderMode.Table, MeshSearchRenderMode.List, MeshSearchRenderMode.Table };
        var control = Controls.MeshSearch.WithViewModes(modes);

        modes[0] = MeshSearchRenderMode.Flat;

        Assert.Equal([MeshSearchRenderMode.Table, MeshSearchRenderMode.List], control.ViewModes!.ToArray());
        Assert.Equal(MeshSearchRenderMode.Table, control.RenderMode);
    }

    [Theory]
    [InlineData(MeshSearchRenderMode.NamespaceTree)]
    [InlineData(MeshSearchRenderMode.GraphNavigator)]
    [InlineData(MeshSearchRenderMode.Hierarchical)]
    [InlineData(MeshSearchRenderMode.Icons)]
    public void ABrowseSurface_IsNotSwitchable_AndTheDeclarationFailsLoudly(MeshSearchRenderMode mode)
    {
        Assert.False(MeshSearchViewModes.IsSwitchable(mode));
        Assert.Throws<ArgumentException>(() => Controls.MeshSearch.WithViewModes(MeshSearchRenderMode.Table, mode));
    }

    [Fact]
    public void AnEmptyDeclaration_FailsLoudly() =>
        Assert.Throws<ArgumentException>(() => Controls.MeshSearch.WithViewModes());

    [Fact]
    public void OneMode_OffersNoSelector() =>
        Assert.Empty(MeshSearchViewModes.Offered([MeshSearchRenderMode.Table]));

    [Fact]
    public void TheReadersChoiceWins_WhenOffered()
    {
        MeshSearchRenderMode[] declared = [MeshSearchRenderMode.Flat, MeshSearchRenderMode.Table];

        Assert.Equal(MeshSearchRenderMode.Table,
            MeshSearchViewModes.Resolve(declared, MeshSearchRenderMode.Table, MeshSearchRenderMode.Flat));
        Assert.Equal(MeshSearchRenderMode.Flat,
            MeshSearchViewModes.Resolve(declared, null, MeshSearchRenderMode.Table));
    }

    /// <summary>A choice kept in the browser outlives the declaration it was made against: when the
    /// author drops that mode, the view falls back to the declared default instead of sticking.</summary>
    [Fact]
    public void AStaleChoice_FallsBackToTheDeclaredDefault() =>
        Assert.Equal(MeshSearchRenderMode.Grouped,
            MeshSearchViewModes.Resolve(
                [MeshSearchRenderMode.Grouped, MeshSearchRenderMode.Table], MeshSearchRenderMode.Flat, MeshSearchRenderMode.Flat));

    [Fact]
    public void ScopeTabs_CarryTheirOwnChoices()
    {
        var tab = new MeshSearchScopeTab("Clients", "nodeType:Client")
        {
            ViewModes = [MeshSearchRenderMode.List, MeshSearchRenderMode.Table],
        };

        Assert.Equal([MeshSearchRenderMode.List, MeshSearchRenderMode.Table], MeshSearchViewModes.Offered(tab.ViewModes).ToArray());
    }

    [Theory]
    [InlineData(MeshSearchRenderMode.Flat, "Cards")]
    [InlineData(MeshSearchRenderMode.List, "List")]
    [InlineData(MeshSearchRenderMode.Grouped, "Grouped")]
    [InlineData(MeshSearchRenderMode.Table, "Table")]
    public void EachChoice_HasItsLabel(MeshSearchRenderMode mode, string label) =>
        Assert.Equal(label, MeshSearchViewModes.Label(mode));

    [Theory]
    [InlineData(MeshSearchRenderMode.Flat, "search.view.flat")]
    [InlineData(MeshSearchRenderMode.Table, "search.view.table")]
    public void EachChoice_HasItsLocalizationKey(MeshSearchRenderMode mode, string key) =>
        Assert.Equal(key, MeshSearchViewModes.LabelKey(mode));

    /// <summary>The selector renders through the catalog: every switchable mode's key exists in
    /// both shipped languages, and its English text is the <see cref="MeshSearchViewModes.Label"/>.</summary>
    [Fact]
    public void EverySwitchableMode_HasItsCatalogEntry()
    {
        var switchable = Enum.GetValues<MeshSearchRenderMode>().Where(MeshSearchViewModes.IsSwitchable).ToArray();
        Assert.Equal(4, switchable.Length);
        Assert.Contains(MeshSearchViewModes.SelectorKey, MeshWeaver.Messaging.LocalizationCatalog.KeysFor("de"));
        foreach (var mode in switchable)
        {
            var key = MeshSearchViewModes.LabelKey(mode);
            Assert.Contains(key, MeshWeaver.Messaging.LocalizationCatalog.KeysFor("de"));
            Assert.Equal(MeshSearchViewModes.Label(mode), MeshWeaver.Messaging.LocalizationCatalog.Get(key, "en"));
        }
    }

    [Theory]
    [InlineData("Table", MeshSearchRenderMode.Table)]
    [InlineData("flat", MeshSearchRenderMode.Flat)]
    [InlineData("Icons", null)]
    [InlineData("7", null)]
    [InlineData("nonsense", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void AStoredChoice_ReadsBackOnlyAsASwitchableMode(string? stored, MeshSearchRenderMode? expected) =>
        Assert.Equal(expected, MeshSearchViewModes.Parse(stored));
}
