namespace MeshWeaver.Layout
{
    /// <summary>
    /// Represents a button control with customizable properties.
    /// </summary>
    /// <remarks>
    /// For more information, visit the 
    /// <a href="https://www.fluentui-blazor.net/button">Fluent UI Blazor Button documentation</a>.
    /// </remarks>
    /// <param name="Data">The data associated with the button control.</param>
    public record ButtonControl(object Data)
        : UiControl<ButtonControl>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion)
    {
        /// <summary>
        /// Gets or initializes the icon displayed at the start of the button.
        /// </summary>
        public object? IconStart { get; init; }

        /// <summary>
        /// Gets or initializes the icon displayed at the end of the button.
        /// </summary>
        public object? IconEnd { get; init; }

        /// <summary>
        /// Gets or initializes the disabled state of the button.
        /// </summary>
        public object? Disabled { get; init; }

        /// <summary>
        /// Gets or sets the appearance of the button.
        /// </summary>
        public object? Appearance { get; set; }


        /// <summary>
        /// Label coming as aria-label on tooltip
        /// </summary>
        public object? Label { get; set; }

        /// <summary>
        /// Navigates to this href when set
        /// </summary>
        public object? NavigateToHref { get; set; }

        /// <summary>Returns a copy with <paramref name="navigateToHref"/> as the navigation target.</summary>
        /// <param name="navigateToHref">The href the button navigates to when clicked.</param>
        /// <returns>A new <see cref="ButtonControl"/> with the updated navigation href.</returns>
        public ButtonControl WithNavigateToHref(object navigateToHref)
            => this with { NavigateToHref = navigateToHref };

        /// <summary>
        /// When true, <see cref="NavigateToHref"/> opens in a NEW browser tab instead of the current
        /// one. The renderer then draws the button as a real link —
        /// <c>&lt;a href="…" target="_blank" rel="noopener"&gt;</c> — so the browser opens the tab
        /// from the viewer's own click and no pop-up blocker refuses it (a tab opened by script after
        /// a server round trip is blocked). <c>rel="noopener"</c> is always set with
        /// <c>target="_blank"</c>, so the opened page gets no handle on the portal's window.
        /// Ignored when <see cref="NavigateToHref"/> is not set. Use it for an external page the
        /// viewer should not leave the portal for — a payment provider's billing page, a document
        /// on another site. See <c>Doc/GUI/ButtonPendingState</c> → "Opening in a new tab".
        /// </summary>
        public object? OpenInNewTab { get; init; }

        /// <summary>
        /// Returns a copy whose <see cref="NavigateToHref"/> opens in a new browser tab
        /// (<see cref="OpenInNewTab"/>).
        /// </summary>
        /// <param name="openInNewTab">True to open in a new tab; false for the current tab (the default).</param>
        /// <returns>A new <see cref="ButtonControl"/> with <see cref="OpenInNewTab"/> set.</returns>
        public ButtonControl WithOpenInNewTab(bool openInNewTab = true)
            => this with { OpenInNewTab = openInNewTab };


        /// <summary>
        /// Where the client navigates the moment the owner ACCEPTS this button's click — i.e. when the
        /// click action is done (its Task or observable completed) — without waiting for any
        /// long-running work that action started. Unlike <see cref="NavigateToHref"/>, which navigates
        /// before anything is sent, this navigates only on the acknowledgement, so a refused click stays
        /// on the page and shows why. Typical use: an Approve button whose action writes the approval and
        /// whose target is the live progress view of the work the approval releases.
        /// See <c>Doc/GUI/ButtonPendingState</c>.
        /// </summary>
        public object? NavigateOnAccepted { get; init; }

        /// <summary>Returns a copy that navigates to <paramref name="href"/> once the click is accepted.</summary>
        /// <param name="href">The href (or a binding to one) to navigate to on acceptance.</param>
        /// <returns>A new <see cref="ButtonControl"/> with <see cref="NavigateOnAccepted"/> set.</returns>
        public ButtonControl WithNavigateOnAccepted(object href)
            => this with { NavigateOnAccepted = href };

        /// <summary>
        /// Sets the aria-label of the button.
        /// </summary>
        /// <param name="label"></param>
        /// <returns></returns>
        public ButtonControl WithLabel(object label)
            => this with { Label = label };
        /// <summary>
        /// Sets the icon displayed at the start of the button.
        /// </summary>
        /// <param name="icon">The icon to display at the start of the button.</param>
        /// <returns>A new <see cref="ButtonControl"/> instance with the specified start icon.</returns>
        public ButtonControl WithIconStart(object icon) => this with { IconStart = icon };

        /// <summary>
        /// Sets the icon displayed at the end of the button.
        /// </summary>
        /// <param name="icon">The icon to display at the end of the button.</param>
        /// <returns>A new <see cref="ButtonControl"/> instance with the specified end icon.</returns>
        public ButtonControl WithIconEnd(object icon) => this with { IconEnd = icon };

        /// <summary>
        /// Sets the disabled state of the button.
        /// </summary>
        /// <param name="disabled">The disabled state to set.</param>
        /// <returns>A new <see cref="ButtonControl"/> instance with the specified disabled state.</returns>
        public ButtonControl WithDisabled(object disabled) => this with { Disabled = disabled };

        /// <summary>
        /// Sets the appearance of the button.
        /// </summary>
        /// <param name="appearance">The appearance to set.</param>
        /// <returns>A new <see cref="ButtonControl"/> instance with the specified appearance.</returns>
        public ButtonControl WithAppearance(object appearance) => this with { Appearance = appearance };

        /// <summary>
        /// The keys that click this button while focus is inside the page and not in a text field —
        /// key names as the browser reports them (<c>KeyboardEvent.key</c>), separated by <c>|</c>
        /// (<c>"Backspace|Delete"</c>). A shortcut is a second way to press the button: it goes
        /// through the same click, busy state and outcome line.
        /// </summary>
        public object? Shortcut { get; init; }

        /// <summary>Sets the keys that click this button (<see cref="Shortcut"/>).</summary>
        /// <param name="keys">Key names separated by <c>|</c>, e.g. <c>"Backspace|Delete"</c>.</param>
        public ButtonControl WithShortcut(string keys) => this with { Shortcut = keys };

        /// <summary>
        /// Where the click's status line, progress bar, Cancel and outcome are shown. Null is
        /// <see cref="ButtonStatusPlacement.Beside"/>. The place belongs to the button, not to the
        /// click: the layout reserves it before the first click.
        /// See <c>Doc/GUI/ButtonPendingState</c> → "Where the status is shown".
        /// </summary>
        public ButtonStatusPlacement? StatusPlacement { get; init; }

        /// <summary>Sets where the click's status and outcome are shown (<see cref="StatusPlacement"/>).</summary>
        /// <param name="placement">Beside the button, or on a line of its own under the button's row.</param>
        /// <returns>A new <see cref="ButtonControl"/> with <see cref="StatusPlacement"/> set.</returns>
        public ButtonControl WithStatusPlacement(ButtonStatusPlacement placement)
            => this with { StatusPlacement = placement };
    }

    /// <summary>Where a button shows what its running click is doing and how it ended.</summary>
    public enum ButtonStatusPlacement
    {
        /// <summary>Next to the button, in its row (the default).</summary>
        Beside,

        /// <summary>On a line of its own under the button's row, so the text never pushes the row's other buttons aside.</summary>
        Below,
    }
}
