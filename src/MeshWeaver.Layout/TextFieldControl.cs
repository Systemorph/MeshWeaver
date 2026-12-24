namespace MeshWeaver.Layout;

/// <summary>
/// Represents a text field control with customizable properties.
/// </summary>
/// <param name="Data">The data associated with the text field control.</param>
public record
    TextFieldControl(object Data)
    : InputFormControlBase<TextFieldControl>(Data)
{

    /// <summary>
    /// Gets or initializes the autocomplete attribute of the text field control.
    /// </summary>
    public object? Autocomplete { get; init; }


    /// <summary>
    /// Sets the autocomplete attribute of the text field control.
    /// </summary>
    /// <param name="autocomplete">The autocomplete attribute to set.</param>
    /// <returns>A new <see cref="TextFieldControl"/> instance with the specified autocomplete attribute.</returns>
    public TextFieldControl WithAutocomplete(object autocomplete) => this with { Autocomplete = autocomplete };

    /// <summary>
    /// When true, renders the field as a masked password input (the characters are hidden as typed).
    /// Use for secret ENTRY (e.g. an API key): the value is never shown back; once saved, display only
    /// a fingerprint, never the key itself.
    /// </summary>
    public bool Password { get; init; }

    /// <summary>Marks the field as a masked password input — see <see cref="Password"/>.</summary>
    public TextFieldControl WithPassword(bool password = true) => this with { Password = password };

    /// <summary>
    /// When true, the field is a colour choice: the renderer shows the colour and opens the browser's own colour
    /// picker. The bound value stays the text it is, a CSS colour <c>#rrggbb</c>. A renderer that does not know the
    /// flag shows the plain text field, so the value stays editable there.
    /// </summary>
    public bool ColorPicker { get; init; }

    /// <summary>Makes the field a colour choice — see <see cref="ColorPicker"/>.</summary>
    /// <param name="colorPicker">False turns the choice off again.</param>
    /// <returns>A new <see cref="TextFieldControl"/> with the flag set.</returns>
    public TextFieldControl WithColorPicker(bool colorPicker = true) => this with { ColorPicker = colorPicker };
}
