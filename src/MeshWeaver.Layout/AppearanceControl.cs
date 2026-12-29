namespace MeshWeaver.Layout;

/// <summary>
/// The visitor's own choice of theme. As it is, the control draws the whole settings panel: light, dark or
/// system, the accent colour and the text direction. With <see cref="WithToggleOnly"/> it draws one icon
/// button that switches between light and dark, for a page header or a landing page.
/// </summary>
/// <remarks>
/// The choice is stored in the visitor's browser and shared by every theme switch of the site; a layout area
/// can offer the choice but never reads or makes it.
/// </remarks>
public record AppearanceControl()
    : UiControl<AppearanceControl>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion)
{
    /// <summary>
    /// Whether only the light/dark button is drawn: a sun while the page is dark, a moon while it is light.
    /// One click shows the opposite of what is on screen, also for a visitor who follows the system setting.
    /// </summary>
    public bool ToggleOnly { get; init; }

    /// <summary>Draws only the light/dark icon button instead of the whole panel.</summary>
    /// <param name="toggleOnly"><c>false</c> brings the whole panel back.</param>
    /// <returns>A copy of this control with <see cref="ToggleOnly"/> set.</returns>
    public AppearanceControl WithToggleOnly(bool toggleOnly = true) => this with { ToggleOnly = toggleOnly };
}
