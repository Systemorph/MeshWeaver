namespace MeshWeaver.Layout;

/// <summary>
/// Represents a date control.
/// </summary>
/// <remarks>
/// For more information, visit the 
/// <a href="https://www.fluentui-blazor.net/datepicker">Fluent UI Blazor DatePicker documentation</a>.
/// </remarks>
/// <param name="Data">The data associated with the date control.</param>
public record DateControl(object Data)
    : UiControl<DateControl>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion);
/// <summary>
/// Represents an exception control.
/// </summary>
/// <remarks>
/// For more information, visit the 
/// <a href="https://www.fluentui-blazor.net/messagebar">Fluent UI Blazor MessageBar documentation</a>.
/// </remarks>
/// <param name="Message">The exception message.</param>
/// <param name="Type">The type of the exception.</param>
public record ExceptionControl(string Message, string Type)
    : UiControl<ExceptionControl>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion)
{
    /// <summary>
    /// Gets or initializes the stack trace of the exception.
    /// </summary>
    public string? StackTrace { get; init; }
}

/// <summary>
/// Renders a collapsible code sample with syntax highlighting.
/// <paramref name="Data"/> is the code string or object displayed in the expanded view.
/// </summary>
/// <param name="Data">The code content to display.</param>
public record CodeSampleControl(object Data)
    : UiControl<CodeSampleControl>(ModuleSetup.ModuleName, ModuleSetup.ApiVersion);

/// <summary>
/// A boolean checkbox form control bound to <paramref name="Data"/>.
/// </summary>
/// <param name="Data">The bound boolean data value.</param>
public record CheckBoxControl(object Data)
    : FormControlBase<CheckBoxControl>(Data);

/// <summary>
/// A range slider bound to <paramref name="Data"/> — a number the user tunes between
/// <see cref="Min"/> and <see cref="Max"/> in steps of <see cref="Step"/>, decimal steps included
/// (e.g. a factor 0.50–3.00 in steps of 0.01). With <see cref="ShowNumberInput"/> the renderer puts a
/// number input beside the track, bound to the SAME value, so an exact figure can be typed.
/// </summary>
/// <remarks>
/// Like every form control, <paramref name="Data"/> is the bound value or a
/// <c>JsonPointerReference</c>; the renderer writes the chosen number back through that
/// binding as a JSON NUMBER, clamped to the range and snapped to the step. A typed value that is not
/// a number is shown as invalid and never written. See <see cref="SliderAttribute"/> for declaring a
/// slider on a content property.
/// </remarks>
/// <param name="Data">The bound numeric value, or a binding expression resolving to one.</param>
public record SliderControl(object Data)
    : FormControlBase<SliderControl>(Data)
{
    /// <summary>The smallest selectable value.</summary>
    public double Min { get; init; }

    /// <summary>The largest selectable value.</summary>
    public double Max { get; init; } = 100;

    /// <summary>The increment between selectable values; decimals allowed (e.g. 0.01).</summary>
    public double Step { get; init; } = 1;

    /// <summary>.NET numeric format for the shown value (e.g. <c>"0.00"</c>); null shows the number as stored.</summary>
    public string? Format { get; init; }

    /// <summary>Unit shown after the value (e.g. <c>"%"</c> or <c>"×"</c>); null shows none.</summary>
    public string? Unit { get; init; }

    /// <summary>When true the renderer shows a number input beside the track, bound to the same value.</summary>
    public bool ShowNumberInput { get; init; }

    /// <summary>Sets the range and step.</summary>
    public SliderControl WithRange(double min, double max, double step) =>
        this with { Min = min, Max = max, Step = step };

    /// <summary>Sets the shown value's format and unit.</summary>
    public SliderControl WithFormat(string? format, string? unit = null) =>
        this with { Format = format, Unit = unit };

    /// <summary>Shows (or hides) the number input beside the track.</summary>
    public SliderControl WithNumberInput(bool show = true) => this with { ShowNumberInput = show };

    /// <summary>
    /// The value a renderer writes for <paramref name="value"/>: clamped into [<see cref="Min"/>,
    /// <see cref="Max"/>] and snapped to the nearest <see cref="Step"/> counted from <see cref="Min"/>,
    /// with the floating-point noise of the snap rounded away. Pure.
    /// </summary>
    public double Normalize(double value) => SliderValues.Normalize(value, Min, Max, Step);
}

/// <summary>
/// The number rules every slider and number field shares — on the backend and in the renderers'
/// own ports — so a value is clamped, snapped and parsed the same way wherever it is written.
/// </summary>
public static class SliderValues
{
    /// <summary>
    /// <paramref name="value"/> clamped into [<paramref name="min"/>, <paramref name="max"/>] and,
    /// when <paramref name="step"/> is positive, snapped to the nearest step counted from
    /// <paramref name="min"/>. Non-finite input returns <paramref name="min"/>. Pure.
    /// </summary>
    public static double Normalize(double value, double min, double max, double step)
    {
        if (max < min) (min, max) = (max, min);
        if (!double.IsFinite(value)) return min;
        var clamped = Math.Clamp(value, min, max);
        if (step <= 0 || !double.IsFinite(step)) return clamped;
        var snapped = min + Math.Round((clamped - min) / step) * step;
        // Round away the binary noise of the multiplication (0.1 * 3 = 0.30000000000000004) to the
        // step's own number of decimals, then clamp again: snapping up from the last step may pass max.
        var decimals = Math.Min(15, DecimalsOf(step));
        return Math.Clamp(Math.Round(snapped, decimals), min, max);
    }

    /// <summary>
    /// Parses a typed value: invariant culture first, then the viewer's culture (so "1,25" works where
    /// the comma is the decimal separator). Returns null for text that is not a finite number — the
    /// caller shows it as invalid and writes nothing. Pure.
    /// </summary>
    public static double? Parse(string? text, System.Globalization.CultureInfo? culture = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var styles = System.Globalization.NumberStyles.Float;
        if (double.TryParse(text.Trim(), styles, System.Globalization.CultureInfo.InvariantCulture, out var v)
            && double.IsFinite(v))
            return v;
        if (culture is not null && double.TryParse(text.Trim(), styles, culture, out v) && double.IsFinite(v))
            return v;
        return null;
    }

    private static int DecimalsOf(double step)
    {
        var s = step.ToString("0.###############", System.Globalization.CultureInfo.InvariantCulture);
        var dot = s.IndexOf('.');
        return dot < 0 ? 0 : s.Length - dot - 1;
    }
}

/// <summary>
/// Declares a numeric content property as a SLIDER with a number input beside it: the edit form
/// (<c>Edit</c> macro) and the node content editor (<c>MeshNodeContentEditorControl</c>) both render
/// it that way, bound directly to the property. Values are clamped to [<see cref="Min"/>,
/// <see cref="Max"/>] and snapped to <see cref="Step"/>.
/// </summary>
/// <example>
/// <code>
/// [Slider(0.5, 3.0, 0.01, Format = "0.00", Unit = "×")]
/// public double Adjustment { get; init; } = 1.0;
/// </code>
/// </example>
/// <param name="min">The smallest selectable value.</param>
/// <param name="max">The largest selectable value.</param>
/// <param name="step">The increment between selectable values; decimals allowed.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SliderAttribute(double min, double max, double step) : Attribute
{
    /// <summary>The smallest selectable value (the smaller bound, so a reversed pair is read in order).</summary>
    public double Min { get; } = Math.Min(min, max);

    /// <summary>The largest selectable value (the larger bound).</summary>
    public double Max { get; } = Math.Max(min, max);

    /// <summary>The increment between selectable values.</summary>
    public double Step { get; } = step;

    /// <summary>.NET numeric format for the shown value (e.g. <c>"0.00"</c>).</summary>
    public string? Format { get; set; }

    /// <summary>Unit shown after the value (e.g. <c>"%"</c>).</summary>
    public string? Unit { get; set; }
}

