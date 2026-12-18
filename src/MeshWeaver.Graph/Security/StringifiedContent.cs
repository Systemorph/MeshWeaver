using System.Text.Json;
using System.Text.Json.Nodes;

namespace MeshWeaver.Graph.Security;

/// <summary>
/// Recognises node content that is a JSON STRING holding a serialised record:
/// <c>"content": "{\"$type\":\"Acceptance\",…}"</c> instead of <c>"content": {"$type":"Acceptance",…}</c>.
///
/// <para>🚨 <b>The defect</b> (Systemorph/MeshWeaver#9514, #9515). The in-product assistant created a
/// typed node with its content stringified this way. The create answered <c>Created:</c>, the node
/// stored a string where a record belonged, and every reader then saw an empty record — nothing said
/// so. Every content check on the write path reads the content as an OBJECT, so a string skipped all
/// of them.</para>
///
/// <para>A plain string stays legal: markdown-shaped nodes store their body as a string, and so do
/// code cells. Only a string whose trimmed text PARSES as a JSON object, or as an array holding at
/// least one object, is a stringified record — prose, code and a bare list of numbers are not.</para>
/// </summary>
public static class StringifiedContent
{
    /// <summary>
    /// True when <paramref name="content"/> — in any shape node content arrives in (a .NET
    /// <see cref="string"/>, a string <see cref="JsonElement"/>, a string <see cref="JsonValue"/>) —
    /// is a string whose text is a serialised record. Pure.
    /// </summary>
    /// <param name="content">The node's <c>Content</c>.</param>
    public static bool IsStringifiedRecord(object? content)
        => TextOf(content) is { } text && ParsesAsRecord(text);

    /// <summary>
    /// The refusal for a JSON write argument — one node (<c>create</c>), an array of nodes
    /// (<c>update</c>) or a fields object (<c>patch</c>) — or <c>null</c> when no top-level
    /// <c>content</c> member is a stringified record. Unparseable input is not judged here: the
    /// caller's own JSON check owns it. Pure.
    /// </summary>
    /// <param name="operation">The verb being refused, named in the answer.</param>
    /// <param name="json">The verb's JSON argument as the caller sent it.</param>
    public static string? Refusal(string operation, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException)
        {
            return null;
        }

        var items = root is JsonArray array ? array.ToArray() : [root];
        for (var index = 0; index < items.Length; index++)
        {
            if (items[index] is not JsonObject item
                || Member(item, "content") is not JsonValue content
                || !IsStringifiedRecord(content))
                continue;
            var id = Member(item, "id") is JsonValue idValue && idValue.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
            var which = id is not null
                ? $" (node '{id}'" + (items.Length > 1 ? $", item {index + 1} of {items.Length})" : ")")
                : items.Length > 1 ? $" (item {index + 1} of {items.Length})" : "";
            return $"Error: {operation} refused{which} — 'content' was sent as a JSON STRING holding a serialised record. "
                   + "Stored that way the node reads as empty to every consumer. Send 'content' as a JSON OBJECT "
                   + "(\"content\": {\"$type\": \"…\", …}), never as an escaped string. Nothing was written.";
        }
        return null;
    }

    /// <summary>The text of string-shaped content in any of its shapes, else null. Pure.</summary>
    internal static string? TextOf(object? content) => content switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
        JsonValue jv when jv.GetValueKind() == JsonValueKind.String => jv.GetValue<string>(),
        _ => null,
    };

    private static bool ParsesAsRecord(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.IsEmpty || (trimmed[0] != '{' && trimmed[0] != '['))
            return false;
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   || (root.ValueKind == JsonValueKind.Array
                       && root.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonNode? Member(JsonObject item, string name)
    {
        foreach (var (key, value) in item)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value;
        return null;
    }
}
