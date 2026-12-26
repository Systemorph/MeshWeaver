using System.Text.RegularExpressions;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// What a resilience (Polly) record tells instance telemetry about itself: the event, the pipeline, its
/// instance and the strategy, and nothing else (<c>Doc/Architecture/InstanceTelemetry</c>).
///
/// <para>Polly logs every caller of the process under ONE category and ONE template, and a timeout event has
/// no exception and no frame. A digest carries the template and never a value, so an instance nobody can read
/// reported "a pipeline timed out" with the pipeline's name missing, and two callers were one finding
/// (MeshWeaver#8990). The four names below are identifiers fixed in code: the pipeline instance is the name
/// the HTTP client was registered under. A name is accepted only in the shape of one, so a host, an address,
/// a path, an e-mail, a URL or a sentence stays a placeholder. The operation key and the result are never read:
/// the first can hold a route, the second an exception's message.</para>
/// </summary>
internal static partial class ResilienceReport
{
    /// <summary>The one category Polly's telemetry logs under.</summary>
    internal const string Category = "Polly";

    private static readonly string[] Names = ["EventName", "PipelineName", "PipelineInstance", "StrategyName"];

    // Letters, digits, '-' and '_', with at least one letter first (after an optional '-': the shared defaults
    // pipeline is called "-standard"). No dot, slash, colon, '@' or blank. "(unnamed)" is the host's own word
    // for the factory's default client.
    [GeneratedRegex(@"\A(?:-?[A-Za-z][A-Za-z0-9_-]{0,79}|\(unnamed\))\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    // A GUID or a hex run that starts with a letter has the shape of a name; Normalize recognises both.
    private static bool IsName(string value) =>
        Name().IsMatch(value) && string.Equals(TelemetryRedaction.Normalize(value), value, StringComparison.Ordinal);

    /// <summary><paramref name="template"/> with each of the four names that has an accepted value put in the
    /// place of its placeholder; any other placeholder stays. Pure.</summary>
    /// <param name="template">The record's message template.</param>
    /// <param name="state">The record's structured state.</param>
    internal static string Named<TState>(string template, TState state)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> properties)
            return template;
        foreach (var (key, value) in properties)
            if (Names.Contains(key, StringComparer.Ordinal) && value is string name && IsName(name))
                template = template.Replace("{" + key + "}", name, StringComparison.Ordinal);
        return template;
    }
}
