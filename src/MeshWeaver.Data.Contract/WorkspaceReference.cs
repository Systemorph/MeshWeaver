using System.Text.Json;
using MeshWeaver.Messaging;

namespace MeshWeaver.Data;

/// <summary>
/// Base type for references that describe a subset of workspace data to read or reduce.
/// </summary>
public abstract record WorkspaceReference
{
    /// <summary>
    /// Encodes a value for safe use as ONE reference/URL segment, with VALID percent-escapes: in the
    /// part before any <c>?</c>, <c>%</c> → <c>%25</c>, <c>.</c> → <c>%2E</c>, <c>/</c> → <c>%2F</c>. The
    /// query part, if any, is left as written (its values are unescaped by the reference's own
    /// parameter parsing).
    /// <para>Escaping the slash keeps a path-shaped id (e.g. a source Code node path in a NodeType shell's
    /// <c>{node}/Code/{id}</c> href) a SINGLE segment: with raw slashes the URL resolver's prefix probe
    /// contains segments like <c>Source</c>/<c>Test</c>, which the satellite-table mapping routes to the
    /// <c>code</c> table for the WHOLE probe — the node's ancestors then match nothing and navigation dies
    /// with "Page not found" (Chess/GambitHunt shell links, 2026-07-12). Same principle as the base64url
    /// node-bound DataContext (<c>LayoutAreaReference.MeshNodePrefix</c>): ids must not leak path
    /// segments. <c>%2F</c> is left encoded by the server and by the portal's raw-URI navigation, so it
    /// never becomes a segment before <see cref="Decode"/> runs.</para>
    /// <para>🚨 It used to write <c>%9Z</c> / <c>%9Y</c> — NOT valid percent-escapes. Clicked in-app (client
    /// navigation) they worked, but any PAGE LOAD of such a URL — a reload, a new tab, a pasted or shared
    /// link — was answered HTTP 400 by the server before the portal ever saw it (measured on a client
    /// instance, 2026-11-03: the NodeType side menu's Sources/Tests links,
    /// <c>…/Reinsurance/Acceptance/Code/Reinsurance%9ZAcceptance%9ZSource%9ZAcceptanceReport</c> → 400).
    /// <see cref="Decode"/> still reads that legacy form.</para>
    /// </summary>
    /// <param name="value">The value to encode.</param>
    /// <returns>The encoded value (strings escaped; other values unchanged).</returns>
    public static object Encode(object value)
    {
        if (value is not string s)
            return value;
        var query = s.IndexOf('?');
        var path = query < 0 ? s : s[..query];
        var encoded = path.Replace("%", "%25").Replace(".", "%2E").Replace("/", "%2F");
        // A segment that is all dots — "." or ".." — is a DOT SEGMENT to a browser even percent-encoded
        // (`%2E`, `%2E%2E`), and URL parsing removes it before navigation: the id would never arrive.
        // Such an id gets the sentinel `%3B`, which Encode emits nowhere else (a literal "%3B" in an id
        // is written `%253B`), and DecodeAreaId removes it.
        if (path is "." or "..")
            encoded += DotSegmentSentinel;
        return query < 0 ? encoded : encoded + s[query..];
    }

    /// <summary>The suffix that keeps an all-dots id from being read as a URL dot segment (see <see cref="Encode"/>).</summary>
    internal const string DotSegmentSentinel = "%3B";

    /// <summary>
    /// Reverses <see cref="Encode"/> for a value that came out of a URL, and leaves an internal
    /// <c>DataContext</c> pointer alone.
    /// <para>🚨 Two kinds of string reach this method. The URL entry points (the portal page, the area
    /// page, <c>MeshOperations</c>) hand it an area or id segment that <see cref="Encode"/> wrote. The
    /// view decode hop (<c>DispatchView</c>, <c>BlazorView</c>, the HTML export) hands it a
    /// <c>DataContext</c> — a JSON POINTER (<c>/data/"id"</c>, built by
    /// <c>LayoutAreaReference.GetDataPointer</c> with JSON and JSON-pointer escaping), which no producer
    /// ever passes through <see cref="Encode"/>. Decoding a pointer can only corrupt it:
    /// <c>/data/"literal%2Fid"</c> would become <c>/data/"literal/id"</c> and the binding would fail to
    /// deserialize, and <c>%2E</c> / <c>%25</c> would select a different key. A pointer always starts
    /// with <c>/</c>; an id from a URL segment never does. So a value starting with <c>/</c> is returned
    /// unchanged, and every other value is decoded by <see cref="DecodeAreaId"/>.</para>
    /// </summary>
    /// <param name="value">The value to decode.</param>
    /// <returns>The decoded value (ids unescaped; pointers and non-strings unchanged).</returns>
    public static object Decode(object value) =>
        value is string s && !s.StartsWith('/') ? DecodeAreaId(s) : value;

    /// <summary>
    /// Decodes an area or id segment written by <see cref="Encode"/>. In the part before any
    /// <c>?</c> it reverses exactly the escapes <see cref="Encode"/> writes — <c>%2F</c> → <c>/</c>,
    /// <c>%2E</c> → <c>.</c>, <c>%25</c> → <c>%</c> (hex case-insensitive) — plus the legacy
    /// <c>%9Z</c> / <c>%9Y</c>, AND every other valid percent-escape (UTF-8, so <c>%C3%BC</c> is <c>ü</c>):
    /// a link that passed through a Markdown renderer or a browser arrives re-encoded — measured on a client
    /// instance 2026-11-30, <c>Underwriting~Submission</c> arrived as <c>Underwriting%7ESubmission</c> and the
    /// area answered for the literal text. Lossless on Encode's output, which writes every literal <c>%</c>
    /// as <c>%25</c>. A run of escapes that is not valid UTF-8 is left as written. It works in ONE
    /// left-to-right pass, so an escaped <c>%</c> is never decoded twice. The query part keeps its escapes for the
    /// reference's own parameter parsing; only the legacy escapes are restored there.
    /// </summary>
    /// <param name="id">The segment.</param>
    /// <returns>The decoded segment.</returns>
    public static string DecodeAreaId(string id)
    {
        var query = id.IndexOf('?');
        var path = query < 0 ? id : id[..query];
        if (path.EndsWith(DotSegmentSentinel, StringComparison.OrdinalIgnoreCase)
            && path[..^DotSegmentSentinel.Length].ToUpperInvariant() is "%2E" or "%2E%2E")
            path = path[..^DotSegmentSentinel.Length];
        var decoded = DecodeOwnEscapes(path);
        return query < 0
            ? decoded
            : decoded + id[query..].Replace("%9Z", "/").Replace("%9Y", ".");
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string DecodeOwnEscapes(string path)
    {
        if (path.IndexOf('%') < 0)
            return path;
        var sb = new System.Text.StringBuilder(path.Length);
        // a run of escapes that are not Encode's own (`%7E`, `%20`, `%C3%BC`): its bytes, and the text it was written as
        var bytes = new List<byte>();
        var raw = new System.Text.StringBuilder();
        void Flush()
        {
            if (bytes.Count == 0)
                return;
            try { sb.Append(StrictUtf8.GetString(bytes.ToArray())); }
            catch (System.Text.DecoderFallbackException) { sb.Append(raw); }
            bytes.Clear();
            raw.Clear();
        }
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == '%' && i + 2 < path.Length)
            {
                var code = path.Substring(i + 1, 2).ToUpperInvariant();
                var ch = code switch
                {
                    "2F" or "9Z" => '/',
                    "2E" or "9Y" => '.',
                    "25" => '%',
                    _ => '\0',
                };
                if (ch != '\0')
                {
                    Flush();
                    sb.Append(ch);
                    i += 2;
                    continue;
                }
                if (Uri.IsHexDigit(code[0]) && Uri.IsHexDigit(code[1]))
                {
                    bytes.Add(Convert.ToByte(code, 16));
                    raw.Append(path, i, 3);
                    i += 2;
                    continue;
                }
            }
            Flush();
            sb.Append(path[i]);
        }
        Flush();
        return sb.ToString();
    }

}


// ReSharper disable once UnusedTypeParameter
/// <summary>
/// A workspace reference that reduces to a value of type <typeparamref name="TReference"/>.
/// </summary>
/// <typeparam name="TReference">The type the reference reduces to.</typeparam>
public abstract record WorkspaceReference<TReference> : WorkspaceReference;

/// <summary>
/// Reference resolving to the JSON element at the given JSON pointer.
/// </summary>
/// <param name="Pointer">The JSON pointer (RFC 6901) into the value.</param>
public record JsonPointerReference(string Pointer) : WorkspaceReference<JsonElement>
{
    /// <summary>Returns the JSON pointer string.</summary>
    /// <returns>The pointer.</returns>
    public override string ToString() => Pointer;
}

/// <summary>
/// Reference to a single instance identified by its id.
/// </summary>
/// <param name="Id">The identity of the instance.</param>
public record InstanceReference(object Id) : WorkspaceReference<object>
{
    /// <summary>The JSON pointer locating the instance.</summary>
    public virtual string Pointer => $"/'{Id}'";

    /// <summary>Returns the instance pointer string.</summary>
    /// <returns>The pointer.</returns>
    public override string ToString() => Pointer;
}

/// <summary>
/// Reference to a single entity within a named collection.
/// </summary>
/// <param name="Collection">The collection the entity belongs to.</param>
/// <param name="Id">The identity of the entity.</param>
public record EntityReference(string Collection, object Id) : InstanceReference(Id)
{
    /// <summary>The JSON pointer locating the entity within its collection.</summary>
    public override string Pointer => $"/{Collection}/'{Id}'";

    /// <summary>Returns the entity pointer string.</summary>
    /// <returns>The pointer.</returns>
    public override string ToString() => Pointer;
}

/// <summary>
/// Reference to an entire named collection.
/// </summary>
/// <param name="Name">The collection name.</param>
public record CollectionReference(string Name) : WorkspaceReference<InstanceCollection>
{
    /// <summary>The JSON pointer locating the collection.</summary>
    public string Pointer => $"/{Name}";

    /// <summary>Returns the collection pointer string.</summary>
    /// <returns>The pointer.</returns>
    public override string ToString() => Pointer;
}

/// <summary>
/// Reference combining several entity-store references into one.
/// </summary>
/// <param name="References">The references to aggregate.</param>
public record AggregateWorkspaceReference(params WorkspaceReference<EntityStore>[] References)
    : WorkspaceReference<EntityStore>
{
    // 🚨 See CollectionsReference below for why every collection-bearing reference declares these
    // two by hand (Systemorph/MeshWeaver#3432): a WorkspaceReference is a CACHE KEY, and the
    // compiler-generated equality for an array member is REFERENCE equality, which no cache can hit.
    /// <summary>Determines equality by the aggregated reference sequence.</summary>
    /// <param name="other">The reference to compare against.</param>
    /// <returns>True if the reference sequences are equal; otherwise false.</returns>
    public virtual bool Equals(AggregateWorkspaceReference? other) =>
        other is not null && References.SequenceEqual(other.References);

    /// <summary>Returns a hash code derived from the aggregated references.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode() =>
        References.Aggregate(17, (a, b) => a ^ b.GetHashCode());
}

/// <summary>
/// Reference to a set of named collections, reducing to an <see cref="EntityStore"/> of just those collections.
/// </summary>
/// <param name="Collections">The names of the collections to include.</param>
public record CollectionsReference(params IReadOnlyCollection<string> Collections)
    : WorkspaceReference<EntityStore>
{

    /// <summary>Returns the comma-separated collection names.</summary>
    /// <returns>The collection names joined by commas.</returns>
    public override string ToString() => string.Join(',', Collections);

    /// <summary>Determines equality by collection-name sequence.</summary>
    /// <param name="other">The reference to compare against.</param>
    /// <returns>True if the collection sequences are equal; otherwise false.</returns>
    public virtual bool Equals(CollectionsReference? other) =>
        other != null && Collections.SequenceEqual(other.Collections);

    /// <summary>Returns a hash code derived from the collection names.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode() => Collections.Aggregate(17, (a, b) => a ^ b.GetHashCode());
}

/// <summary>
/// Reference combining several stream identities into a single entity-store stream.
/// </summary>
/// <param name="References">The stream identities to combine.</param>
public record CombinedStreamReference(params StreamIdentity[] References) : WorkspaceReference<EntityStore>
{
    /// <summary>Returns the comma-separated stream identities.</summary>
    /// <returns>The stream identities joined by commas.</returns>
    public override string ToString() =>
        string.Join(", ", References.Select(r => r.ToString()));

    // 🚨 See CollectionsReference above (Systemorph/MeshWeaver#3432). The compiler-generated
    // equality for a `StreamIdentity[]` member is REFERENCE equality, so two value-identical
    // combined references are never Equals — and a WorkspaceReference is a cache key.
    /// <summary>Determines equality by the combined stream-identity sequence.</summary>
    /// <param name="other">The reference to compare against.</param>
    /// <returns>True if the identity sequences are equal; otherwise false.</returns>
    public virtual bool Equals(CombinedStreamReference? other) =>
        other is not null && References.SequenceEqual(other.References);

    /// <summary>Returns a hash code derived from the combined stream identities.</summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode() =>
        References.Aggregate(17, (a, b) => a ^ b.GetHashCode());
}

/// <summary>
/// Identifies a synchronization stream by its owning address and optional partition.
/// </summary>
/// <param name="Owner">The address that owns the stream.</param>
/// <param name="Partition">The partition within the owner, or null for the unpartitioned stream.</param>
public record StreamIdentity(Address Owner, object? Partition) : WorkspaceReference<EntityStore>
{
    /// <summary>Returns the owner, optionally suffixed with the partition.</summary>
    /// <returns>The string representation in the form <c>Owner</c> or <c>Owner:Partition</c>.</returns>
    public override string ToString()
    {
        return Partition == null ? Owner.ToString() : $"{Owner}:{Partition}";

    }
}

/// <summary>
/// A workspace reference scoped to a specific partition.
/// </summary>
public interface IPartitionedWorkspaceReference
{
    /// <summary>The partition the reference is scoped to, or null.</summary>
    object? Partition { get; }
    /// <summary>The inner reference being partitioned.</summary>
    WorkspaceReference Reference { get; }
}

/// <summary>
/// Wraps a reference so it resolves within a specific partition.
/// </summary>
/// <typeparam name="TReduced">The type the inner reference reduces to.</typeparam>
/// <param name="Partition">The partition to scope the reference to, or null.</param>
/// <param name="Reference">The inner reference to resolve within the partition.</param>
public record PartitionedWorkspaceReference<TReduced>(object? Partition, WorkspaceReference<TReduced> Reference)
    : WorkspaceReference<TReduced>, IPartitionedWorkspaceReference
{
    WorkspaceReference IPartitionedWorkspaceReference.Reference => Reference;
}

/// <summary>
/// Unified reference for accessing content via path patterns.
/// Supports multiple path formats:
/// - Data: data:addressType/addressId[/collection[/entityId]]
/// - Content: content:addressType/addressId/collection/path
/// - Area: area:addressType/addressId/areaName[/areaId]
/// </summary>
/// <param name="Path">The unified path to access content</param>
public record UnifiedReference(string Path) : WorkspaceReference<object>
{
    /// <summary>
    /// Optional: number of rows to read (for files like Excel/CSV)
    /// </summary>
    public int? NumberOfRows { get; init; }

    /// <summary>Returns the unified path.</summary>
    /// <returns>The path.</returns>
    public override string ToString() => Path;
}

/// <summary>
/// Reference for the list of UCR prefixes available on a hub.
/// Returned data is a collection of prefix names ("content", "data", "schema", etc.)
/// that have dedicated autocomplete providers registered.
/// Resolved via the prefix/ UCR keyword.
/// </summary>
public record PrefixReference() : WorkspaceReference<object>
{
    /// <summary>Returns the prefix keyword.</summary>
    /// <returns>The literal <c>"prefix"</c>.</returns>
    public override string ToString() => "prefix";
}

/// <summary>
/// Reference to a file in a content collection.
/// Used by the content: prefix handler.
/// </summary>
/// <param name="Collection">The content collection name</param>
/// <param name="Path">The path to the file within the collection</param>
/// <param name="Partition">Optional partition for partitioned collections</param>
public record FileReference(
    string Collection,
    string Path,
    string? Partition = null) : WorkspaceReference<object>
{
    /// <summary>
    /// Optional: number of rows to read (for files like Excel/CSV)
    /// </summary>
    public int? NumberOfRows { get; init; }

    /// <summary>Returns the collection-qualified file path, including the partition if set.</summary>
    /// <returns>The string in the form <c>Collection/Path</c> or <c>Collection@Partition/Path</c>.</returns>
    public override string ToString() =>
        Partition != null
            ? $"{Collection}@{Partition}/{Path}"
            : $"{Collection}/{Path}";
}

/// <summary>
/// Reference for content access with collection and path.
/// Alternative naming for FileReference for semantic clarity.
/// </summary>
/// <param name="Collection">The content collection name</param>
/// <param name="Path">The path within the collection</param>
/// <param name="Partition">Optional partition for partitioned collections</param>
public record ContentWorkspaceReference(
    string Collection,
    string Path,
    string? Partition = null) : WorkspaceReference<object>
{
    /// <summary>
    /// Optional: number of rows to read (for files like Excel/CSV)
    /// </summary>
    public int? NumberOfRows { get; init; }

    /// <summary>Returns the collection-qualified content path, including the partition if set.</summary>
    /// <returns>The string in the form <c>Collection/Path</c> or <c>Collection@Partition/Path</c>.</returns>
    public override string ToString() =>
        Partition != null
            ? $"{Collection}@{Partition}/{Path}"
            : $"{Collection}/{Path}";
}

/// <summary>
/// Reference for data access via a relative path.
/// The path is relative to the current hub and will be resolved by the local path registry.
/// Path interpretation is hub-specific - the registry determines how to resolve it.
/// </summary>
/// <param name="Path">The relative data path (without prefix or address)</param>
public record DataPathReference(string Path) : WorkspaceReference<object>
{
    /// <summary>The relative data path, with any leading <c>data:</c> prefix stripped.</summary>
    public string Path { get; } = Path.StartsWith("data:") ? Path[5..] : Path;
    /// <summary>Returns the path with the <c>data:</c> prefix.</summary>
    /// <returns>The string in the form <c>data:Path</c>.</returns>
    public override string ToString() => $"data:{Path}";
}

/// <summary>
/// Reference for accessing NodeType configuration data.
/// Used by the "type" UnifiedPath handler.
/// The node type is encoded in the hub address, so this reference is just a marker.
/// Resolves to CodeConfiguration from the node's partition.
/// </summary>
public record NodeTypeReference() : WorkspaceReference<object>
{
    /// <summary>Returns the type keyword.</summary>
    /// <returns>The literal <c>"type"</c>.</returns>
    public override string ToString() => "type";
}

/// <summary>
/// Reference for accessing JSON schema for a specific type.
/// Used by the "schema" UnifiedPath handler.
/// Path format: schema[/TypeName]
/// If TypeName is empty/null, returns schema for the hub's default type.
/// </summary>
/// <param name="Type">The type name to get schema for, or null/empty for default type</param>
public record SchemaReference(string? Type = null) : WorkspaceReference<object>
{
    /// <summary>Returns the schema keyword, optionally qualified by the type name.</summary>
    /// <returns>The string <c>"schema"</c> or <c>"schema/Type"</c>.</returns>
    public override string ToString() => string.IsNullOrEmpty(Type) ? "schema" : $"schema/{Type}";
}

/// <summary>
/// Reference for accessing all data types available in a hub.
/// Used by the "model" UnifiedPath handler.
/// Returns type descriptions (name, display name, description) for all registered types.
/// Path format: model
/// </summary>
public record DataModelReference() : WorkspaceReference<object>
{
    /// <summary>Returns the model keyword.</summary>
    /// <returns>The literal <c>"model"</c>.</returns>
    public override string ToString() => "model";
}


