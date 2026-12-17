namespace MeshWeaver.Layout;

/// <summary>
/// Represents the skin for a navigation menu with customizable properties.
/// </summary>
public record NavMenuSkin : Skin<NavMenuSkin>
{
    /// <summary>
    /// Gets or initializes the width of the navigation menu.
    /// </summary>
    public object? Width { get; init; } = 250;

    /// <summary>
    /// Gets or initializes the collapsible state of the navigation menu.
    /// </summary>
    public object? Collapsible { get; init; } = true;

    /// <summary>
    /// Sets the collapsible state of the navigation menu.
    /// </summary>
    /// <param name="collapsible">The collapsible state to set.</param>
    /// <returns>A new <see cref="NavMenuSkin"/> instance with the specified collapsible state.</returns>
    public NavMenuSkin WithCollapsible(bool collapsible) => this with { Collapsible = collapsible };

    /// <summary>
    /// Sets the width of the navigation menu.
    /// </summary>
    /// <param name="width">The width to set.</param>
    /// <returns>A new <see cref="NavMenuSkin"/> instance with the specified width.</returns>
    public NavMenuSkin WithWidth(int width) => this with { Width = width };

    /// <summary>
    /// The namespace this menu's SEARCH BOX searches: when set, the menu shows a search box above
    /// its entries and submitting it opens the mesh search scoped to this namespace
    /// (<c>/search?ns={namespace}&amp;q={text}</c>). Null (the default) shows no box.
    /// </summary>
    public string? SearchNamespace { get; init; }

    /// <summary>
    /// Gives the menu a search box that searches <paramref name="ns"/> in the mesh search.
    /// </summary>
    /// <param name="ns">The namespace to search, e.g. the space the index covers.</param>
    /// <returns>A new <see cref="NavMenuSkin"/> with the search box.</returns>
    public NavMenuSkin WithSearchNamespace(string? ns) => this with { SearchNamespace = ns };

    /// <summary>
    /// The sort choices for the menu's top-level entries, shown as a dropdown beside the search box;
    /// choosing one navigates to its <see cref="NavSortOption.Href"/>. Empty (the default) shows none.
    /// </summary>
    public IReadOnlyList<NavSortOption> SortOptions { get; init; } = [];

    /// <summary>Offers <paramref name="options"/> as the sort dropdown of the top-level entries.</summary>
    /// <param name="options">The choices, the active one marked.</param>
    /// <returns>A new <see cref="NavMenuSkin"/> with the sort dropdown.</returns>
    public NavMenuSkin WithSortOptions(IReadOnlyList<NavSortOption> options) => this with { SortOptions = options };

    /// <summary>
    /// Whether the menu's FIRST entry is its title: a renderer that has a header row shows that entry
    /// there, beside the collapse control and above the search box, instead of as the first line of
    /// the list (the index rail's heading link — <c>SuppliedNavigationRail</c>). False (the default)
    /// leaves every entry in the list; a renderer without a header row ignores it.
    /// </summary>
    public bool FirstEntryIsTitle { get; init; }

    /// <summary>Shows the menu's first entry as its title (<see cref="FirstEntryIsTitle"/>).</summary>
    /// <param name="value">Whether the first entry is the title.</param>
    /// <returns>A new <see cref="NavMenuSkin"/> with the flag set.</returns>
    public NavMenuSkin WithFirstEntryIsTitle(bool value = true) => this with { FirstEntryIsTitle = value };

    /// <summary>
    /// Sets whether the menu is expanded.
    /// </summary>
    public object? Expanded { get; init; } = true;

    /// <summary>
    /// Collapse the menu
    /// </summary>
    /// <param name="expanded"></param>
    /// <returns></returns>
    public NavMenuSkin Collapse(bool expanded = false) =>
        this with { Expanded = expanded };
}

/// <summary>
/// Represents a navigation menu control with customizable properties.
/// </summary>
public record NavMenuControl() : ContainerControl<NavMenuControl, NavMenuSkin>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion, new())
{
    /// <summary>
    /// Adds a navigation link to the navigation menu.
    /// </summary>
    /// <param name="title">The title of the navigation link.</param>
    /// <param name="href">The href of the navigation link.</param>
    /// <returns>A new <see cref="NavMenuControl"/> instance with the specified navigation link.</returns>
    public NavMenuControl WithNavLink(object title, object href) =>
        WithView(new NavLinkControl(title, null, href));

    /// <summary>
    /// Adds a navigation link with an icon to the navigation menu.
    /// </summary>
    /// <param name="title">The title of the navigation link.</param>
    /// <param name="href">The href of the navigation link.</param>
    /// <param name="icon">The icon of the navigation link.</param>
    /// <returns>A new <see cref="NavMenuControl"/> instance with the specified navigation link and icon.</returns>
    public NavMenuControl WithNavLink(object title, object href, object icon) =>
        WithView(new NavLinkControl(title, icon, href))
        ;

    /// <summary>
    /// Adds a navigation link control to the navigation menu.
    /// </summary>
    /// <param name="navLink">The navigation link control to add.</param>
    /// <returns>A new <see cref="NavMenuControl"/> instance with the specified navigation link control.</returns>
    public NavMenuControl WithNavLink(NavLinkControl navLink) => WithView(navLink);

    /// <summary>
    /// Adds a navigation group control to the navigation menu.
    /// </summary>
    /// <param name="navGroup">The navigation group control to add.</param>
    /// <returns>A new <see cref="NavMenuControl"/> instance with the specified navigation group control.</returns>
    public NavMenuControl WithNavGroup(NavGroupControl navGroup) =>
        WithView(navGroup);
    /// <summary>
    /// Adds a navigation group constructed from <paramref name="title"/> and configured via <paramref name="config"/>.
    /// </summary>
    /// <param name="title">The group heading text.</param>
    /// <param name="config">A function that configures the new <see cref="NavGroupControl"/> before it is appended.</param>
    /// <returns>A new <see cref="NavMenuControl"/> with the configured group appended.</returns>
    public NavMenuControl WithNavGroup(
        object title,
        Func<NavGroupControl, NavGroupControl> config) =>
        WithNavGroup(config(new NavGroupControl(title)));

    /// <summary>
    /// Collapses or expands the navigation menu by updating its skin.
    /// </summary>
    /// <param name="expanded">Pass <c>false</c> (the default) to collapse; <c>true</c> to expand.</param>
    /// <returns>A new <see cref="NavMenuControl"/> with the updated expanded state.</returns>
    public NavMenuControl Collapse(bool expanded = false)
    => WithSkin(s => s.Collapse(expanded));

}

/// <summary>
/// Common interface for navigation menu items that carry a title, optional icon, and a URL.
/// </summary>
public interface IMenuItem : IUiControl
{
    /// <summary>The display text shown for this menu item.</summary>
    object? Title { get; init; }
    /// <summary>Optional icon identifier shown alongside the item title.</summary>
    object? Icon { get; init; }
    /// <summary>The navigation target URL for this menu item.</summary>
    object? Url { get; init; }
}

/// <summary>
/// A navigation link item that displays a title with an optional icon and navigates to a URL when clicked.
/// </summary>
/// <param name="Title">The display text shown for the link.</param>
/// <param name="Icon">Optional icon identifier shown alongside the title.</param>
/// <param name="Url">The navigation target URL.</param>
public record NavLinkControl(object? Title, object? Icon, object? Url) : UiControl<NavLinkControl>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion), IMenuItem
{
    /// <summary>Returns a copy with <paramref name="title"/> as its display title.</summary>
    /// <param name="title">The new display text.</param>
    /// <returns>A new <see cref="NavLinkControl"/> with the updated title.</returns>
    public NavLinkControl WithTitle(object title) => This with { Title = title };
    /// <summary>Returns a copy with <paramref name="href"/> as its navigation URL.</summary>
    /// <param name="href">The new navigation target URL.</param>
    /// <returns>A new <see cref="NavLinkControl"/> with the updated URL.</returns>
    public NavLinkControl WithHref(object href) => This with { Url = href };

    /// <summary>Returns a copy with <paramref name="icon"/> as its icon.</summary>
    /// <param name="icon">The new icon identifier.</param>
    /// <returns>A new <see cref="NavLinkControl"/> with the updated icon.</returns>
    public NavLinkControl WithIcon(object icon) => This with { Icon = icon };

    /// <summary>
    /// Marks the link as the currently selected menu item. The view adds an
    /// "active" CSS class so users can see where they are.
    /// </summary>
    public object? IsActive { get; init; }

    /// <summary>Returns a copy with <paramref name="isActive"/> as its active state.</summary>
    /// <param name="isActive">The active state value; a truthy value marks this link as selected.</param>
    /// <returns>A new <see cref="NavLinkControl"/> with the updated active state.</returns>
    public NavLinkControl WithIsActive(object isActive) => This with { IsActive = isActive };
}

/// <summary>
/// A collapsible navigation group that contains navigation links and nested sub-groups.
/// </summary>
/// <param name="Title">The heading text displayed for the group.</param>
public record NavGroupControl(object Title) : ContainerControl<NavGroupControl, NavGroupSkin>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion, new(Title))
{
    /// <summary>Adds a navigation link to this group.</summary>
    /// <param name="title">The link title.</param>
    /// <param name="href">The link URL.</param>
    /// <returns>A new <see cref="NavGroupControl"/> with the link appended.</returns>
    public NavGroupControl WithNavLink(object title, object href) =>
        WithView(new NavLinkControl(title, null, href));
    /// <summary>Adds a navigation link with an icon to this group.</summary>
    /// <param name="title">The link title.</param>
    /// <param name="href">The link URL.</param>
    /// <param name="icon">The icon identifier shown beside the link.</param>
    /// <returns>A new <see cref="NavGroupControl"/> with the link appended.</returns>
    public NavGroupControl WithNavLink(object title, object href, object icon) =>
        WithView(new NavLinkControl(title, icon, href));
    /// <summary>Adds a nested navigation group to this group.</summary>
    /// <param name="group">The nested group to append.</param>
    /// <returns>A new <see cref="NavGroupControl"/> with the nested group appended.</returns>
    public NavGroupControl WithGroup(NavGroupControl @group) => WithView(group);
    /// <summary>
    /// Sets the url for the menu item.
    /// </summary>
    /// <param name="url"></param>
    /// <returns></returns>
    public NavGroupControl WithUrl(object url)
        => this.WithSkin(s => s.WithUrl(url));

    /// <summary>
    /// Sets icon for navigation menu.
    /// </summary>
    /// <param name="icon"></param>
    /// <returns></returns>
    public NavGroupControl WithIcon(object icon)
        => this.WithSkin(s => s.WithIcon(icon));
}
/// <summary>
/// Skin that controls the visual appearance of a <see cref="NavGroupControl"/>,
/// including its heading, optional icon, optional URL, and expanded/collapsed state.
/// </summary>
/// <param name="Title">The heading text of the group.</param>
public record NavGroupSkin(object Title) : Skin<NavGroupSkin>
{
    /// <summary>Whether the group is expanded. Defaults to <c>true</c>.</summary>
    public object? Expanded { get; init; } = true;

    /// <summary>Returns a copy with <paramref name="title"/> as its heading text.</summary>
    /// <param name="title">The new heading text.</param>
    /// <returns>A new <see cref="NavGroupSkin"/> with the updated title.</returns>
    public NavGroupSkin WithTitle(object title) => this with { Title = title };

    /// <summary>Returns a copy with <paramref name="url"/> as the URL the group heading links to.</summary>
    /// <param name="url">The new URL.</param>
    /// <returns>A new <see cref="NavGroupSkin"/> with the updated URL.</returns>
    public NavGroupSkin WithUrl(object url) => this with { Url = url };

    /// <summary>Returns a copy with <paramref name="expanded"/> as its expanded state.</summary>
    /// <param name="expanded">The new expanded state value.</param>
    /// <returns>A new <see cref="NavGroupSkin"/> with the updated expanded state.</returns>
    public NavGroupSkin WithExpanded(object expanded) => this with { Expanded = expanded };

    /// <summary>Returns a copy with its expanded state set to <paramref name="expanded"/>; defaults to <c>true</c>.</summary>
    /// <param name="expanded">Pass <c>true</c> to expand the group; <c>false</c> to collapse it.</param>
    /// <returns>A new <see cref="NavGroupSkin"/> with the updated expanded state.</returns>
    public NavGroupSkin Expand(bool expanded = true) => this with { Expanded = expanded };

    /// <summary>Optional URL the group heading itself links to. Null means the heading is not a hyperlink.</summary>
    public object? Url { get; init; }

    /// <summary>
    /// Whether the page the heading links to (<see cref="Url"/>) is where the reader stands. A group
    /// whose heading is a link is its node's ONLY line in a tree, so the heading carries the
    /// position marker a <see cref="NavLinkControl.IsActive"/> link would. Null (the default) and
    /// false both mean not current.
    /// </summary>
    public object? IsActive { get; init; }

    /// <summary>Returns a copy with <paramref name="isActive"/> as the heading's active state.</summary>
    /// <param name="isActive">The active state value; a truthy value marks the heading as the current page.</param>
    /// <returns>A new <see cref="NavGroupSkin"/> with the updated active state.</returns>
    public NavGroupSkin WithIsActive(object isActive) => this with { IsActive = isActive };

    /// <summary>Optional icon identifier shown alongside the group heading.</summary>
    public object? Icon { get; init; }
    /// <summary>Returns a copy with <paramref name="icon"/> as its icon.</summary>
    /// <param name="icon">The new icon identifier.</param>
    /// <returns>A new <see cref="NavGroupSkin"/> with the updated icon.</returns>
    public NavGroupSkin WithIcon(object icon)
        => this with { Icon = icon };

    /// <summary>
    /// The sort choices for the group's entries, shown as a dropdown on its heading; choosing one
    /// navigates to its <see cref="NavSortOption.Href"/>. Empty (the default) shows none.
    /// </summary>
    public IReadOnlyList<NavSortOption> SortOptions { get; init; } = [];

    /// <summary>Offers <paramref name="options"/> as the sort dropdown of the group's entries.</summary>
    /// <param name="options">The choices, the active one marked.</param>
    /// <returns>A new <see cref="NavGroupSkin"/> with the sort dropdown.</returns>
    public NavGroupSkin WithSortOptions(IReadOnlyList<NavSortOption> options) => this with { SortOptions = options };
}

/// <summary>
/// One choice of a navigation sort dropdown: a label, the URL that shows the entries sorted that
/// way, and whether it is the sort in effect. Choosing navigates — the sort lives in the URL, so a
/// sorted index is a link that can be shared and reloaded.
/// </summary>
/// <param name="Label">The text shown for the choice.</param>
/// <param name="Href">The URL that applies it.</param>
/// <param name="IsCurrent">Whether this is the sort in effect.</param>
public record NavSortOption(string Label, string Href, bool IsCurrent);
