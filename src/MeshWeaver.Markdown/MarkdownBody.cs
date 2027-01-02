using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Mesh;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Markdown;

/// <summary>
/// Reads the markdown BODY out of a <see cref="MeshNode"/> — the one place anything on the mesh
/// asks "what text does this node contribute?".
///
/// <para>🚨 It lives here, in compiled framework code, because every caller that needs it is
/// invisible to <c>dotnet build</c>. The export templates are <c>.csx</c> compiled at RUNTIME
/// (#1374/#1381), and the sample Article views are NodeType <c>Source/*.cs</c> stored in mesh nodes
/// and compiled at RUNTIME too — no build and no test type-checks either. Hand-copying the
/// extractor into each is exactly how the defect below survived: it was pasted
/// character-for-character into three sample spaces (ACME, Northwind, Cornerstone) and nothing
/// anywhere could flag the second and third copies (#1383).</para>
///
/// <para><b>The defect.</b> Each copy read the body with a direct type test:</para>
/// <code>
/// if (node.Content is MarkdownContent mc) return mc.Content;   // ❌ trap-door
/// </code>
/// <para>That is correct only when the value already happens to be that CLR type. A node whose
/// content was stored as plain JSON — an import, an MCP <c>create</c>/<c>patch</c> carrying a raw
/// body, a document written before its content type existed — has no <c>$type</c> discriminator for
/// the polymorphic converter to resolve, so it arrives (and STAYS, even on the node's own owning
/// hub) a raw <see cref="JsonElement"/>. The test is simply false, the reader returns nothing, and
/// the article renders as a bare title with no body — no exception, no log line, nothing to grep.
/// <see cref="MeshNodeContentExtensions.ContentAs{T}"/> recovers exactly that shape, and a
/// same-short-named <see cref="MarkdownContent"/> from another dynamic-node build by JSON
/// round-trip.</para>
///
/// <para><b>Why this is a legitimate boundary read and not a routing mistake.</b> The rule's first
/// question is whether the value should have been deserialized closer to where its type IS
/// registered. Here it cannot be: the shape that fails carries <b>no discriminator at all</b>, so no
/// registry can type it — a <c>Markdown</c> node whose content was written as bare JSON is still a
/// <see cref="JsonElement"/> when read from its OWN per-node hub, the very hub that declares
/// <c>WithContentType&lt;MarkdownContent&gt;()</c>. Moving the read would change nothing.</para>
/// </summary>
public static class MarkdownBody
{
    /// <summary>
    /// Renders a node's current authored document for prerendering. Markdown <c>content</c>,
    /// a Space or cover's <c>body</c>, and bare strings all use the interactive view's renderer.
    /// Stored HTML is a fallback only when no source is available: neither HTML cache records
    /// the source or renderer version that produced it. An empty source therefore renders empty,
    /// rather than reviving content the author cleared.
    /// </summary>
    /// <param name="node">The node to render, or null when the requested node does not exist.</param>
    /// <returns>The current HTML, cached HTML for a source-less node, or null for no document.</returns>
    public static string? Render(MeshNode? node)
    {
        if (node is null)
            return null;

        var (markdown, content) = Source(node);
        if (markdown is not null)
            return MarkdownViewLogic.Render(markdown, node.Path, node.Path).Html;

        if (!string.IsNullOrWhiteSpace(node.PreRenderedHtml))
            return node.PreRenderedHtml;
        var cached = StringMember(content, RenderingMember);
        return string.IsNullOrWhiteSpace(cached) ? null : cached;
    }

    private const string RenderingMember = "prerenderedHtml";
    private const string CodeMember = "codeSubmissions";

    /// <summary>
    /// <paramref name="after"/> without a stored rendering that belongs to the text
    /// <paramref name="before"/> had (Systemorph/MeshWeaver#10529). When a write changes the text and
    /// leaves a rendering as it was, that rendering — in the content, and its mirror
    /// <see cref="MeshNode.PreRenderedHtml"/> — is dropped, together with the code list taken from the
    /// same parse; a code list stored without a rendering is dropped likewise. What the write itself brought is kept.
    ///
    /// <para>Dropped, not made anew: every page is rendered from its text (<see cref="Render"/>), so a
    /// new one would cost a parse per keystroke of an autosave and be read by nobody. And dropping is
    /// right whatever else was merged into the text, which a rendering of one writer's version is not.</para>
    /// </summary>
    /// <param name="before">The node the write replaces.</param>
    /// <param name="after">The node the write produced.</param>
    /// <returns><paramref name="after"/> itself when the text is the same or no rendering is stored.</returns>
    public static MeshNode WithoutOutdatedRendering(MeshNode before, MeshNode after)
    {
        var rendering = StoredRendering(after.Content);
        var code = StoredCode(after.Content);
        if ((rendering is null && code is null && after.PreRenderedHtml is null)
            || string.Equals(Source(before).Markdown, Source(after).Markdown, StringComparison.Ordinal))
            return after;
        var isRenewed = rendering is not null
                        && !string.Equals(rendering, StoredRendering(before.Content), StringComparison.Ordinal);
        // A page may store the code list alone; without a rendering it is judged by itself.
        if (!isRenewed && (rendering is not null || (code is not null && StoredCode(before.Content) is { } former && code.SequenceEqual(former))))
            after = after with { Content = WithoutRendering(after.Content) };
        return after.PreRenderedHtml is not null
               && string.Equals(after.PreRenderedHtml, before.PreRenderedHtml, StringComparison.Ordinal)
            ? after with { PreRenderedHtml = isRenewed ? rendering : null }
            : after;
    }

    // Only the shapes a page is stored in: this runs on every commit of every node, so a typed record
    // of another module is never looked into.
    private static string? StoredRendering(object? content) => content switch
    {
        MarkdownContent markdown => markdown.PrerenderedHtml,
        JsonElement or JsonObject => StringMember(content, RenderingMember),
        _ => null,
    };

    // The code of the stored cells, or null without a list. By its text alone: one write can find the page as
    // JSON and leave it typed, or the reverse (#10533), and a list without ids gets new ones on every read.
    private static IReadOnlyList<string?>? StoredCode(object? content) => content switch
    {
        MarkdownContent markdown => markdown.CodeSubmissions?.Select(cell => cell.Code).ToArray(),
        JsonElement { ValueKind: JsonValueKind.Object } json => json.EnumerateObject()
            .Where(member => IsCodeMember(member.Name) && member.Value.ValueKind == JsonValueKind.Array)
            .Select(member => member.Value.EnumerateArray().Select(cell => StringMember(cell, "code")).ToArray())
            .FirstOrDefault(),
        JsonObject json => json.Where(member => IsCodeMember(member.Key)).Select(member => member.Value).OfType<JsonArray>()
            .Select(cells => cells.Select(cell => StringMember(cell, "code")).ToArray())
            .FirstOrDefault(),
        _ => null,
    };

    private static bool IsCodeMember(string name) => name.Equals(CodeMember, StringComparison.OrdinalIgnoreCase);

    private static object? WithoutRendering(object? content)
    {
        switch (content)
        {
            case MarkdownContent markdown:
                return markdown with { PrerenderedHtml = null, CodeSubmissions = null };
            case JsonElement element:
                return JsonSerializer.SerializeToElement(WithoutRendering(JsonObject.Create(element)));
            case JsonObject json:
                var copy = json.DeepClone().AsObject();
                foreach (var member in copy.Select(member => member.Key)
                             .Where(key => key.Equals(RenderingMember, StringComparison.OrdinalIgnoreCase)
                                           || IsCodeMember(key))
                             .ToArray())
                    copy.Remove(member);
                return copy;
            default:
                return content;
        }
    }

    /// <summary>The authored text of a node, or null when it stores none, with the content it was read from
    /// (a Space stored as a serialized string is opened first).</summary>
    private static (string? Markdown, object? Content) Source(MeshNode node)
    {
        var content = node.Content;
        var isSpace = string.Equals(node.NodeType, "Space", StringComparison.OrdinalIgnoreCase);
        if (isSpace)
        {
            var raw = content switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
                JsonValue value when value.TryGetValue<string>(out var text) => text,
                _ => null,
            };
            // The Space view recovers legacy serialized objects before reading body/content.
            // Do not apply that recovery to Markdown: a JSON document can be its authored text.
            if (raw?.TrimStart().StartsWith('{') == true)
            {
                try { content = JsonSerializer.Deserialize<JsonElement>(raw); }
                catch (JsonException) { /* Not a serialized Space; keep the authored text. */ }
            }
        }

        var markdown = content switch
        {
            // A MISSING source (no `content` was stored) is not an empty one: fall through to the
            // cached rendering below. An explicit "" is a deliberate clear and renders empty.
            MarkdownContent markdownContent => markdownContent.HasSource ? markdownContent.Content : null,
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => isSpace
                ? StringMember(content, "body") ?? StringMember(content, "content")
                : StringMember(content, "content") ?? StringMember(content, "body"),
        };
        return (markdown, content);
    }

    private static string? StringMember(object? content, string name) => content switch
    {
        JsonElement { ValueKind: JsonValueKind.Object } json
            when (json.TryGetProperty(name, out var value)
                  || json.TryGetProperty(char.ToUpperInvariant(name[0]) + name[1..], out value))
                 && value.ValueKind == JsonValueKind.String
            => value.GetString(),
        JsonObject json when (json[name] ?? json[char.ToUpperInvariant(name[0]) + name[1..]]) is JsonValue value
                             && value.TryGetValue<string>(out var text)
            => text,
        JsonElement or JsonNode or null => null,
        _ => content.GetType().GetProperty(char.ToUpperInvariant(name[0]) + name[1..])?.GetValue(content) as string,
    };

    /// <summary>
    /// The node's markdown body, or <c>null</c> when it carries none that can be read.
    ///
    /// <para><c>null</c> rather than <c>""</c> so a caller can tell "this node is not
    /// markdown-bodied" (the normal case when walking a subtree of typed content nodes) from "this
    /// node has an empty body", and decide for itself whether the miss is worth a diagnostic —
    /// which is what <c>ExportSource.MarkdownOf</c> does for the one shape that is.</para>
    /// </summary>
    /// <param name="node">The node to read. A null node, or one with no content, yields <c>null</c>.</param>
    /// <param name="options">The reading hub's <c>JsonSerializerOptions</c> — the registry behind
    /// them is what resolves a <c>$type</c>.</param>
    /// <param name="logger">Optional. Pass one when the caller reads a SINGLE known node (a view of
    /// its own node): an unreadable body is then diagnosed instead of silently blank. Leave it null
    /// when walking many nodes of mixed types — <see cref="ObjectAsExtensions.As{T}"/> logs an error
    /// per typed-but-foreign value, which at subtree size is a storm rather than a diagnosis.</param>
    public static string? Of(MeshNode? node, JsonSerializerOptions options, ILogger? logger = null)
    {
        if (node?.Content is null)
            return null;

        // The accessor FIRST: it covers the already-typed value, the degraded JsonElement/JsonNode,
        // and a same-short-named MarkdownContent from another build.
        if (node.ContentAs<MarkdownContent>(options, logger)?.Content is { } markdown)
            return markdown;

        // A body stored as a bare string, either still typed or degraded to a JSON string.
        if (node.Content is string s)
            return s;
        if (node.Content is JsonElement { ValueKind: JsonValueKind.String } je)
            return je.GetString();
        if (node.Content is JsonValue jv && jv.TryGetValue<string>(out var raw))
            return raw;

        return null;
    }
}
