using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using MeshWeaver.Mesh.Services;
using Microsoft.Extensions.Logging;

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
    /// True when <paramref name="proposed"/> re-asserts a stringified record ALREADY STORED as
    /// <paramref name="stored"/>: both are strings and their text is ordinally equal. A node stored
    /// that way before the stringified-record rule existed must stay updatable and movable, so a
    /// write that keeps the same string writes nothing new and is not refused. Pure.
    /// </summary>
    /// <param name="stored">The stored node's <c>Content</c>.</param>
    /// <param name="proposed">The written node's <c>Content</c>, in any shape.</param>
    public static bool ReassertsStored(object? stored, object? proposed)
        => IsStringifiedRecord(stored)
           && TextOf(stored) is { } storedText
           && TextOf(proposed) is { } proposedText
           && string.Equals(storedText, proposedText, StringComparison.Ordinal);

    /// <summary>
    /// What a NodeType's declared content type says about string content — the ONE rule both the
    /// write boundary (<c>ContentSchemaValidator</c>) and the agent/MCP/REST verbs judge by, so the
    /// two layers cannot disagree about a resolved type.
    /// </summary>
    public enum Contract
    {
        /// <summary>
        /// No contract is known for the NodeType here: none given, not yet activated, or a declared
        /// type the hub's serializer options cannot describe. The boundary skips it; the verbs refuse.
        /// </summary>
        Unresolved,
        /// <summary>
        /// The declared content type has an OBJECT, COLLECTION or DICTIONARY contract: a string can
        /// never bind to it (MeshWeaver#9712 — a list or dictionary content type is not string-readable).
        /// </summary>
        Record,
        /// <summary>
        /// The declared content type reads from a string: its contract is a converter-typed value
        /// (<see cref="JsonTypeInfoKind.None"/>) — a string type, or a type with its own converter.
        /// </summary>
        NotRecord,
    }

    /// <summary>The <see cref="Contract"/> of <paramref name="nodeType"/>'s declared content type. Pure.</summary>
    /// <param name="contentTypes">The mesh-wide content-type registry, or null when the host has none.</param>
    /// <param name="options">The serializer options whose type info decides the contract.</param>
    /// <param name="nodeType">The NodeType path, or null.</param>
    /// <param name="declared">The declared content type, when it resolves.</param>
    public static Contract ContractOf(
        IMeshContentTypeRegistry? contentTypes, JsonSerializerOptions options, string? nodeType, out Type? declared)
        => ContractOf(contentTypes, options, nodeType, logger: null, out declared);

    /// <summary>
    /// The <see cref="Contract"/> of <paramref name="nodeType"/>'s declared content type.
    ///
    /// <para>Only a converter-typed contract (<see cref="JsonTypeInfoKind.None"/>) reads from a string.
    /// An object, a collection and a dictionary contract are all <see cref="Contract.Record"/>: a JSON
    /// string can bind to none of them, so a stringified record stored for such a type reads as empty
    /// (MeshWeaver#9712). A declared type the options cannot describe is <see cref="Contract.Unresolved"/>
    /// — its failure says nothing about string-readability — and the failure is logged.</para>
    /// </summary>
    /// <param name="contentTypes">The mesh-wide content-type registry, or null when the host has none.</param>
    /// <param name="options">The serializer options whose type info decides the contract.</param>
    /// <param name="nodeType">The NodeType path, or null.</param>
    /// <param name="logger">Where an unexpected type-info failure is reported; null reports nothing.</param>
    /// <param name="declared">The declared content type, when it resolves.</param>
    public static Contract ContractOf(
        IMeshContentTypeRegistry? contentTypes, JsonSerializerOptions options, string? nodeType, ILogger? logger,
        out Type? declared)
    {
        declared = null;
        if (string.IsNullOrEmpty(nodeType) || contentTypes is null
            || !contentTypes.TryResolveByNodeType(nodeType, out var resolved))
            return Contract.Unresolved;
        declared = resolved;
        try
        {
            return options.GetTypeInfo(resolved).Kind == JsonTypeInfoKind.None ? Contract.NotRecord : Contract.Record;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            logger?.LogWarning(ex,
                "[StringifiedContent] the serializer options cannot describe content type {ContentType} of NodeType "
                + "{NodeType}; its string contract is treated as unresolved (the boundary does not judge it, the verbs refuse a stringified record)",
                resolved.FullName, nodeType);
            return Contract.Unresolved;
        }
    }

    /// <summary>
    /// The refusal for a write verb's parsed JSON argument — one node (<c>create</c>), an array of
    /// nodes (<c>update</c>) or a fields object (<c>patch</c>) — or <c>null</c> when no top-level
    /// <c>content</c> member is a stringified record the item's type cannot take. Judged on the DOM
    /// the verb already built from its repaired input, so the argument is parsed once and a payload
    /// only the repair makes readable is judged too. Pure.
    ///
    /// <para><paramref name="contractOf"/> maps an item's <c>nodeType</c> member (null when absent)
    /// to its <see cref="Contract"/>. A <see cref="Contract.NotRecord"/> type keeps its string — a
    /// code cell whose source is a JSON object stays writable. <see cref="Contract.Record"/> and
    /// <see cref="Contract.Unresolved"/> are refused: the verbs cover a type that is not yet
    /// activated, which the boundary cannot judge.</para>
    /// </summary>
    /// <param name="operation">The verb being refused, named in the answer.</param>
    /// <param name="root">The verb's JSON argument, parsed.</param>
    /// <param name="contractOf">The contract of an item's NodeType.</param>
    public static string? Refusal(string operation, JsonNode? root, Func<string?, Contract> contractOf)
    {
        if (root is null)
            return null;
        var items = root is JsonArray array ? array.ToArray() : [root];
        for (var index = 0; index < items.Length; index++)
        {
            if (items[index] is not JsonObject item
                || Member(item, "content") is not JsonValue content
                || !IsStringifiedRecord(content))
                continue;
            var nodeType = Member(item, "nodeType") is JsonValue typeValue && typeValue.TryGetValue<string>(out var t) && t.Length > 0 ? t : null;
            if (contractOf(nodeType) == Contract.NotRecord)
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

    /// <summary>The nesting depth up to which a stringified record is recognised.</summary>
    internal const int MaxRecordDepth = 1024;

    private static bool ParsesAsRecord(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.IsEmpty || (trimmed[0] != '{' && trimmed[0] != '['))
            return false;
        try
        {
            // A raised depth: a deeply nested record must be RECOGNISED, never fall through the
            // default 64-level limit as "not JSON" and be stored as a string after all.
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = MaxRecordDepth });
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
